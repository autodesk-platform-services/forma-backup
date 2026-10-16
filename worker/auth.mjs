import { createHash, createPrivateKey, sign } from 'node:crypto';
import { readFile } from 'node:fs/promises';

const APS = 'https://developer.api.autodesk.com';
export class HttpError extends Error {
  constructor(status, message) { super(message); this.status = status; }
}
function required(env, name) {
  const value = env[name]?.trim();
  if (!value) throw new Error(`${name} is required.`);
  return value;
}
function list(value) { return [...new Set(String(value || '').split(',').map(item => item.trim()).filter(Boolean))]; }
export function resourceId(value) {
  if (typeof value !== 'string' || !/^[A-Za-z0-9][A-Za-z0-9._:-]{0,255}$/.test(value) || value.includes('..')) throw new HttpError(400, 'An Autodesk hub or project ID is invalid.');
  return value;
}
export function readConfig(env = process.env) {
  const authMode = env.APS_AUTH_MODE || 'ssa';
  if (!['ssa', 'client-credentials'].includes(authMode)) throw new Error('APS_AUTH_MODE must be ssa or client-credentials.');
  const origins = list(required(env, 'WORKER_ALLOWED_ORIGINS')).map(value => {
    const url = new URL(value);
    if (url.origin !== value || url.username || url.password || (url.protocol !== 'https:' && !(url.protocol === 'http:' && ['localhost', '127.0.0.1', '[::1]'].includes(url.hostname)))) throw new Error('WORKER_ALLOWED_ORIGINS must contain exact HTTPS origins (or local HTTP origins).');
    return url.origin;
  });
  const config = {
    hubId: resourceId(required(env, 'WORKER_HUB_ID')),
    allowedProjectIds: list(env.WORKER_PROJECT_IDS).map(resourceId),
    allowedUserIds: list(required(env, 'WORKER_ALLOWED_USER_IDS')),
    allowedOrigins: origins,
    authMode,
    clientId: required(env, 'APS_CLIENT_ID'),
    clientSecret: required(env, 'APS_CLIENT_SECRET'),
    dataDir: env.WORKER_DATA_DIR || '/data',
    backupRoot: env.BACKUP_ROOT || '/backups',
    storageLabel: (env.WORKER_STORAGE_LABEL || 'Server backup storage').slice(0, 120),
    port: Number(env.PORT || 8080),
    host: env.HOST || '0.0.0.0',
  };
  if (!config.allowedUserIds.length || !config.allowedOrigins.length) throw new Error('At least one operator and browser origin must be allowed.');
  if (!Number.isInteger(config.port) || config.port < 1 || config.port > 65535) throw new Error('PORT must be a valid TCP port.');
  if (authMode === 'ssa') {
    config.serviceAccountId = required(env, 'SSA_SERVICE_ACCOUNT_ID');
    config.keyId = required(env, 'SSA_KEY_ID');
    config.privateKeyFile = required(env, 'SSA_PRIVATE_KEY_FILE');
  }
  return config;
}

/** Human operator verification: user tokens are never persisted or logged. */
export function createOperatorVerifier(config, { fetchImpl = globalThis.fetch, now = () => Date.now() } = {}) {
  const cache = new Map();
  return async authorization => {
    const match = typeof authorization === 'string' && /^Bearer ([A-Za-z0-9._~+\/-]+=*)$/i.exec(authorization);
    if (!match || match[1].length > 16384) throw new HttpError(401, 'An Autodesk sign-in token is required.');
    const token = match[1];
    const key = createHash('sha256').update(token).digest('hex');
    const cached = cache.get(key);
    if (cached && cached.until > now()) return cached.userId;
    let response;
    try {
      response = await fetchImpl(`${APS}/userprofile/v1/users/@me`, { headers: { Authorization: `Bearer ${token}`, Accept: 'application/json' }, redirect: 'error', signal: AbortSignal.timeout(15000) });
    } catch { throw new HttpError(401, 'Autodesk could not verify this sign-in. Please sign in again.'); }
    if (!response.ok) throw new HttpError(401, 'Autodesk could not verify this sign-in. Please sign in again.');
    let profile;
    try { profile = await response.json(); } catch { throw new HttpError(401, 'Autodesk returned an invalid user profile.'); }
    const userId = profile.userId || profile.userid || profile.id;
    if (typeof userId !== 'string' || !config.allowedUserIds.includes(userId)) throw new HttpError(403, 'This Autodesk account is not an authorized worker operator.');
    if (cache.size >= 256) cache.delete(cache.keys().next().value);
    cache.set(key, { userId, until: now() + 60000 });
    return userId;
  };
}

/** Service credentials stay in this process; no silent switch between auth modes. */
export function createServiceTokenProvider(config, { fetchImpl = globalThis.fetch, now = () => Date.now(), readKey = readFile } = {}) {
  let cached;
  let refreshing;
  return async () => {
    if (cached && cached.until > now() + 60000) return cached.token;
    if (refreshing) return refreshing;
    refreshing = (async () => {
      const body = new URLSearchParams();
      if (config.authMode === 'ssa') {
        const encoded = object => Buffer.from(JSON.stringify(object)).toString('base64url');
        const timestamp = Math.floor(now() / 1000);
        const header = encoded({ alg: 'RS256', typ: 'JWT', kid: config.keyId });
        const claims = encoded({ iss: config.clientId, sub: config.serviceAccountId, aud: `${APS}/authentication/v2/token`, iat: timestamp, exp: timestamp + 300, scope: ['data:read'] });
        let signature;
        try { signature = sign('RSA-SHA256', Buffer.from(`${header}.${claims}`), createPrivateKey(await readKey(config.privateKeyFile))).toString('base64url'); }
        catch { throw new Error('The worker could not read or sign with its SSA private key.'); }
        body.set('grant_type', 'urn:ietf:params:oauth:grant-type:jwt-bearer');
        body.set('assertion', `${header}.${claims}.${signature}`);
      } else {
        body.set('grant_type', 'client_credentials');
        body.set('scope', 'data:read');
      }
      let response;
      try {
        response = await fetchImpl(`${APS}/authentication/v2/token`, { method: 'POST', redirect: 'error', headers: { Authorization: `Basic ${Buffer.from(`${config.clientId}:${config.clientSecret}`).toString('base64')}`, 'Content-Type': 'application/x-www-form-urlencoded' }, body, signal: AbortSignal.timeout(30000) });
      } catch { throw new Error('The worker could not reach Autodesk authentication.'); }
      if (!response.ok) throw new Error(`Autodesk rejected the configured ${config.authMode} worker credentials (HTTP ${response.status}).`);
      const payload = await response.json();
      if (typeof payload.access_token !== 'string' || !Number.isFinite(payload.expires_in) || payload.expires_in <= 0) throw new Error('Autodesk returned an invalid service token.');
      cached = { token: payload.access_token, until: now() + payload.expires_in * 1000 };
      return cached.token;
    })();
    try { return await refreshing; } finally { refreshing = null; }
  };
}
