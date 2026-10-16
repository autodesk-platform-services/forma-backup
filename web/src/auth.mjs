const AUTHORIZE_URL = 'https://developer.api.autodesk.com/authentication/v2/authorize';
const TOKEN_URL = 'https://developer.api.autodesk.com/authentication/v2/token';
export const AUTH_SCOPES = Object.freeze(['data:read', 'user-profile:read']);
export const PKCE_STORAGE_KEY = 'forma-backup.oauth.pkce.v1';
const MAX_LOGIN_AGE = 10 * 60 * 1000;

function abortError() { return new DOMException('The operation was cancelled.', 'AbortError'); }

function abortable(promise, signal) {
  if (!signal) return promise;
  if (signal.aborted) return Promise.reject(abortError());
  return new Promise((resolve, reject) => {
    const onAbort = () => { cleanup(); reject(abortError()); };
    const cleanup = () => signal.removeEventListener('abort', onAbort);
    signal.addEventListener('abort', onAbort, { once: true });
    promise.then(value => { cleanup(); resolve(value); }, error => { cleanup(); reject(error); });
  });
}

function base64url(bytes) {
  return btoa(String.fromCharCode(...bytes)).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

function callbackUrl(value) {
  const url = new URL(value);
  const loopback = ['localhost', '127.0.0.1', '[::1]'].includes(url.hostname);
  if ((url.protocol !== 'https:' && !(url.protocol === 'http:' && loopback)) || url.username || url.password || url.hash || url.search) {
    throw new Error('The Autodesk callback must be an HTTPS URL without credentials, query, or fragment (localhost HTTP is supported).');
  }
  return url.href;
}

/** Public-client OAuth: only the short-lived PKCE transaction is persisted. */
export class AuthClient {
  constructor({ clientId, redirectUri, fetchImpl = globalThis.fetch, storage = globalThis.sessionStorage,
    cryptoImpl = globalThis.crypto, locationImpl = globalThis.location,
    historyImpl = globalThis.history, now = Date.now } = {}) {
    if (typeof clientId !== 'string' || !/^[A-Za-z0-9_-]{8,256}$/.test(clientId)) throw new Error('Configure an APS public-client application ID before signing in.');
    this.clientId = clientId;
    this.redirectUri = callbackUrl(redirectUri);
    this.fetch = fetchImpl;
    this.storage = storage;
    this.crypto = cryptoImpl;
    this.location = locationImpl;
    this.history = historyImpl;
    this.now = now;
    this._tokens = null;
    this._refresh = null;
    this._initialize = null;
    this._generation = 0;
  }

  get authenticated() { return !!this._tokens && (this._tokens.expiresAt > this.now() || !!this._tokens.refreshToken); }

  async login() {
    if (new URL(this.location.href).origin !== new URL(this.redirectUri).origin) throw new Error('Open the configured application origin before signing in.');
    const random = () => base64url(this.crypto.getRandomValues(new Uint8Array(32)));
    const verifier = random();
    const state = random();
    const challenge = base64url(new Uint8Array(await this.crypto.subtle.digest('SHA-256', new TextEncoder().encode(verifier))));
    this.storage.setItem(PKCE_STORAGE_KEY, JSON.stringify({ verifier, state, clientId: this.clientId, redirectUri: this.redirectUri, createdAt: this.now() }));
    const url = new URL(AUTHORIZE_URL);
    for (const [key, value] of Object.entries({ response_type: 'code', client_id: this.clientId,
      redirect_uri: this.redirectUri, scope: AUTH_SCOPES.join(' '), state,
      code_challenge: challenge, code_challenge_method: 'S256' })) url.searchParams.set(key, value);
    this.location.assign(url.href);
    return url.href;
  }

  initialize() {
    if (!this._initialize) this._initialize = this._handleCallback();
    return this._initialize;
  }

  async _handleCallback() {
    const current = new URL(this.location.href);
    const callback = current.searchParams.has('code') || current.searchParams.has('error');
    if (!callback) return this.authenticated;
    const code = current.searchParams.get('code');
    const state = current.searchParams.get('state');
    const error = current.searchParams.get('error');
    const duplicate = ['code', 'state', 'error'].some(key => current.searchParams.getAll(key).length > 1);
    const raw = this.storage.getItem(PKCE_STORAGE_KEY);
    this.storage.removeItem(PKCE_STORAGE_KEY);
    for (const key of ['code', 'state', 'error', 'error_description', 'error_uri', 'session_state']) current.searchParams.delete(key);
    this.history.replaceState(null, '', `${current.pathname}${current.search}${current.hash}`);
    this._tokens = null;
    let transaction;
    try { transaction = raw ? JSON.parse(raw) : null; } catch { /* Invalid transaction fails below. */ }
    const expected = new URL(this.redirectUri);
    if (duplicate || !transaction || !state || state !== transaction.state ||
        transaction.clientId !== this.clientId || transaction.redirectUri !== this.redirectUri ||
        current.origin !== expected.origin || current.pathname !== expected.pathname ||
        !Number.isFinite(transaction.createdAt) || this.now() - transaction.createdAt > MAX_LOGIN_AGE ||
        transaction.createdAt > this.now() || typeof transaction.verifier !== 'string' ||
        !/^[A-Za-z0-9_-]{43,128}$/.test(transaction.verifier)) {
      throw new Error('The Autodesk sign-in request expired or could not be verified. Please sign in again.');
    }
    if (error) throw new Error(error === 'access_denied' ? 'Autodesk access was not granted. You can sign in again when ready.' : 'Autodesk could not complete sign-in. Please try again.');
    if (!code || code.length > 4096) throw new Error('Autodesk did not return a valid authorization code.');
    const generation = this._generation;
    const tokens = await this._exchange({ grant_type: 'authorization_code', code, code_verifier: transaction.verifier, redirect_uri: this.redirectUri });
    if (generation !== this._generation) throw new Error('Sign-in was cancelled.');
    this._tokens = tokens;
    return true;
  }

  logout() {
    this._generation++;
    this._tokens = null;
    this._refresh = null;
    this.storage.removeItem(PKCE_STORAGE_KEY);
  }

  async getAccessToken({ signal } = {}) {
    if (signal?.aborted) throw abortError();
    if (!this._tokens) throw new Error('Sign in with Autodesk to access live project files.');
    if (this._tokens.expiresAt > this.now() + 60000) return this._tokens.accessToken;
    if (!this._tokens.refreshToken) {
      this.logout();
      throw new Error('Your Autodesk session expired. Please sign in again.');
    }
    if (!this._refresh) {
      const generation = this._generation;
      const refreshToken = this._tokens.refreshToken;
      const operation = this._exchange({ grant_type: 'refresh_token', refresh_token: refreshToken, scope: AUTH_SCOPES.join(' ') })
        .then(tokens => {
          if (generation !== this._generation) throw new Error('Your Autodesk session was signed out.');
          this._tokens = { ...tokens, refreshToken: tokens.refreshToken || refreshToken };
          return tokens.accessToken;
        }).catch(error => {
          if (generation === this._generation) this._tokens = null;
          throw error;
        }).finally(() => { if (this._refresh === operation) this._refresh = null; });
      this._refresh = operation;
    }
    return abortable(this._refresh, signal);
  }

  async _exchange(fields) {
    const response = await this.fetch(TOKEN_URL, { method: 'POST',
      headers: { 'Content-Type': 'application/x-www-form-urlencoded', Accept: 'application/json' },
      body: new URLSearchParams({ ...fields, client_id: this.clientId }).toString(),
      credentials: 'omit', cache: 'no-store', referrerPolicy: 'no-referrer', redirect: 'error' });
    if (!response.ok) throw new Error(`Autodesk authentication failed (${response.status}). Check the public-client app type and registered callback, then sign in again.`);
    const payload = await response.json();
    if (typeof payload.access_token !== 'string' || !payload.access_token ||
        (payload.token_type && payload.token_type.toLowerCase() !== 'bearer') ||
        !Number.isFinite(Number(payload.expires_in)) || Number(payload.expires_in) <= 0) {
      throw new Error('Autodesk returned an invalid token response. Please sign in again.');
    }
    return { accessToken: payload.access_token, refreshToken: typeof payload.refresh_token === 'string' ? payload.refresh_token : null,
      expiresAt: this.now() + Number(payload.expires_in) * 1000 };
  }
}
