import test from 'node:test';
import assert from 'node:assert/strict';
import { generateKeyPairSync, verify } from 'node:crypto';
import { readConfig, createOperatorVerifier, createServiceTokenProvider } from '../auth.mjs';

const env = { APS_AUTH_MODE: 'client-credentials', APS_CLIENT_ID: 'test-app', APS_CLIENT_SECRET: 'test-secret', WORKER_HUB_ID: 'b.hub', WORKER_ALLOWED_USER_IDS: 'operator', WORKER_ALLOWED_ORIGINS: 'https://ui.example' };

test('configuration requires explicit operators/origins and SSA keys without fallback', () => {
  assert.equal(readConfig(env).authMode, 'client-credentials');
  assert.throws(() => readConfig({ ...env, WORKER_ALLOWED_USER_IDS: '' }), /required/);
  for (const origin of ['*', 'http://untrusted.example', 'https://ui.example/path', 'https://ui.example/']) assert.throws(() => readConfig({ ...env, WORKER_ALLOWED_ORIGINS: origin }));
  assert.throws(() => readConfig({ ...env, APS_AUTH_MODE: 'ssa' }), /SSA_SERVICE_ACCOUNT_ID/);
  assert.throws(() => readConfig({ ...env, WORKER_HUB_ID: '../other' }), /invalid/);
});

test('operator verification uses only fixed Autodesk profile endpoint and caches hashed tokens', async () => {
  const requests = [];
  let clock = 100000;
  const verifyOperator = createOperatorVerifier(readConfig(env), { now: () => clock, fetchImpl: async (url, options) => { requests.push({ url, options }); return Response.json({ userId: 'operator' }); } });
  assert.equal(await verifyOperator('Bearer test-token'), 'operator');
  assert.equal(await verifyOperator('Bearer test-token'), 'operator');
  assert.equal(requests.length, 1);
  assert.equal(requests[0].url, 'https://developer.api.autodesk.com/userprofile/v1/users/@me');
  assert.equal(requests[0].options.redirect, 'error');
  clock += 60001;
  await verifyOperator('Bearer test-token');
  assert.equal(requests.length, 2);
  await assert.rejects(verifyOperator('Basic test-token'), { status: 401 });
  const denied = createOperatorVerifier(readConfig(env), { fetchImpl: async () => Response.json({ userId: 'stranger' }) });
  await assert.rejects(denied('Bearer token'), { status: 403 });
});

test('SSA token assertion is RS256-signed and token refreshes are shared', async () => {
  const pair = generateKeyPairSync('rsa', { modulusLength: 2048 });
  const config = { ...readConfig(env), authMode: 'ssa', serviceAccountId: 'service-account', keyId: 'registered-key', privateKeyFile: '/test/key.pem' };
  let calls = 0;
  let assertion;
  const getToken = createServiceTokenProvider(config, { now: () => 1000000, readKey: async () => pair.privateKey.export({ type: 'pkcs8', format: 'pem' }), fetchImpl: async (url, options) => {
    calls++;
    assert.equal(url, 'https://developer.api.autodesk.com/authentication/v2/token');
    assert.equal(options.body.get('grant_type'), 'urn:ietf:params:oauth:grant-type:jwt-bearer');
    assertion = options.body.get('assertion');
    return Response.json({ access_token: 'service-token', expires_in: 3600 });
  } });
  assert.deepEqual(await Promise.all([getToken(), getToken(), getToken()]), ['service-token', 'service-token', 'service-token']);
  assert.equal(calls, 1);
  const [header, payload, signature] = assertion.split('.');
  assert.deepEqual(JSON.parse(Buffer.from(header, 'base64url')), { alg: 'RS256', typ: 'JWT', kid: 'registered-key' });
  const claims = JSON.parse(Buffer.from(payload, 'base64url'));
  assert.equal(claims.iss, config.clientId);
  assert.equal(claims.sub, config.serviceAccountId);
  assert.equal(claims.exp - claims.iat, 300);
  assert.deepEqual(claims.scope, ['data:read']);
  assert.equal(verify('RSA-SHA256', Buffer.from(`${header}.${payload}`), pair.publicKey, Buffer.from(signature, 'base64url')), true);
});

test('SSA rejection never retries with client credentials', async () => {
  const pair = generateKeyPairSync('rsa', { modulusLength: 2048 });
  let calls = 0;
  const getToken = createServiceTokenProvider({ ...readConfig(env), authMode: 'ssa', serviceAccountId: 'ssa', keyId: 'key', privateKeyFile: '/key' }, { readKey: async () => pair.privateKey.export({ type: 'pkcs8', format: 'pem' }), fetchImpl: async (_url, options) => { calls++; assert.equal(options.body.get('grant_type'), 'urn:ietf:params:oauth:grant-type:jwt-bearer'); return new Response('', { status: 401 }); } });
  await assert.rejects(getToken(), /configured ssa/);
  assert.equal(calls, 1);
});
