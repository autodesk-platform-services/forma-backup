import test from 'node:test';
import assert from 'node:assert/strict';
import { webcrypto } from 'node:crypto';
import { AuthClient, AUTH_SCOPES, PKCE_STORAGE_KEY } from '../src/auth.mjs';

function fixture(fetchImpl = async () => Response.json({ access_token: 'access-1', refresh_token: 'refresh-1', token_type: 'Bearer', expires_in: 3600 })) {
  const values = new Map();
  const writes = [];
  const storage = { getItem: key => values.get(key) ?? null,
    setItem: (key, value) => { writes.push({ key, value }); values.set(key, value); }, removeItem: key => values.delete(key) };
  const location = { href: 'https://backup.example.test/', assign(url) { this.assigned = url; } };
  const history = { replaceState(_state, _title, value) { this.cleaned = value; } };
  let time = 1_700_000_000_000;
  const options = { clientId: 'public-client-id', redirectUri: 'https://backup.example.test/callback',
    fetchImpl, storage, cryptoImpl: webcrypto, locationImpl: location, historyImpl: history, now: () => time };
  const auth = new AuthClient(options);
  return { auth, options, values, writes, location, history, advance: ms => { time += ms; } };
}

async function callback(f) {
  await f.auth.login();
  const { state } = JSON.parse(f.values.get(PKCE_STORAGE_KEY));
  f.location.href = `https://backup.example.test/callback?code=authorization-code&state=${state}`;
  return f.auth.initialize();
}

test('PKCE login uses S256, cryptographic verifier/state and only read scopes', async () => {
  const f = fixture();
  await f.auth.login();
  const url = new URL(f.location.assigned);
  const transaction = JSON.parse(f.values.get(PKCE_STORAGE_KEY));
  assert.equal(url.origin + url.pathname, 'https://developer.api.autodesk.com/authentication/v2/authorize');
  assert.equal(url.searchParams.get('code_challenge_method'), 'S256');
  assert.equal(url.searchParams.get('scope'), AUTH_SCOPES.join(' '));
  assert.equal(url.searchParams.get('state'), transaction.state);
  assert.match(transaction.verifier, /^[A-Za-z0-9_-]{43}$/);
  const challenge = Buffer.from(await webcrypto.subtle.digest('SHA-256', new TextEncoder().encode(transaction.verifier))).toString('base64url');
  assert.equal(url.searchParams.get('code_challenge'), challenge);
  assert.equal(url.searchParams.has('client_secret'), false);
});

test('callback cleans authorization code before exchange and persists no tokens', async () => {
  let f;
  const calls = [];
  f = fixture(async (url, init) => {
    assert.equal(f.history.cleaned, '/callback');
    assert.equal(f.values.has(PKCE_STORAGE_KEY), false);
    calls.push({ url, init });
    return Response.json({ access_token: 'sensitive-access', refresh_token: 'sensitive-refresh', token_type: 'Bearer', expires_in: 3600 });
  });
  assert.equal(await callback(f), true);
  assert.equal(f.auth.authenticated, true);
  assert.equal(await f.auth.getAccessToken(), 'sensitive-access');
  const form = new URLSearchParams(calls[0].init.body);
  assert.equal(form.get('client_id'), 'public-client-id');
  assert.equal(form.get('grant_type'), 'authorization_code');
  assert.equal(form.has('client_secret'), false);
  assert.equal(calls[0].init.credentials, 'omit');
  assert.equal(calls[0].init.redirect, 'error');
  assert.equal(f.writes.length, 1);
  assert.equal(JSON.stringify(f.writes).includes('sensitive'), false);
  assert.equal(f.values.size, 0);
  const reloaded = new AuthClient(f.options);
  f.location.href = 'https://backup.example.test/';
  assert.equal(await reloaded.initialize(), false);
});

test('invalid state consumes transaction and cannot exchange a code', async () => {
  let calls = 0;
  const f = fixture(async () => { calls++; throw new Error('must not fetch'); });
  await f.auth.login();
  f.location.href = 'https://backup.example.test/callback?code=abc&state=wrong';
  await assert.rejects(f.auth.initialize(), /could not be verified/);
  assert.equal(calls, 0);
  assert.equal(f.values.size, 0);
  assert.equal(f.history.cleaned, '/callback');
});

test('expired PKCE transaction and altered client ID are rejected', async () => {
  for (const change of [f => f.advance(601000), f => {
    const tx = JSON.parse(f.values.get(PKCE_STORAGE_KEY));
    tx.clientId = 'another-client';
    f.values.set(PKCE_STORAGE_KEY, JSON.stringify(tx));
  }]) {
    const f = fixture();
    await f.auth.login();
    const { state } = JSON.parse(f.values.get(PKCE_STORAGE_KEY));
    change(f);
    f.location.href = `https://backup.example.test/callback?code=abc&state=${state}`;
    await assert.rejects(f.auth.initialize(), /expired or could not be verified/);
  }
});

test('duplicate OAuth parameters and different callback path fail closed', async () => {
  for (const path of ['/callback?code=abc&code=def', '/wrong?code=abc']) {
    const f = fixture();
    await f.auth.login();
    const { state } = JSON.parse(f.values.get(PKCE_STORAGE_KEY));
    f.location.href = `https://backup.example.test${path}&state=${state}`;
    await assert.rejects(f.auth.initialize(), /could not be verified/);
  }
});

test('user denied consent reports an error without exchanging a token', async () => {
  const f = fixture();
  await f.auth.login();
  const { state } = JSON.parse(f.values.get(PKCE_STORAGE_KEY));
  f.location.href = `https://backup.example.test/callback?error=access_denied&state=${state}`;
  await assert.rejects(f.auth.initialize(), /access was not granted/);
  assert.equal(f.auth.authenticated, false);
});

test('concurrent token requests use one refresh and rotate refresh token', async () => {
  const forms = [];
  const f = fixture(async (_url, init) => {
    const form = new URLSearchParams(init.body);
    forms.push(form);
    return Response.json({ access_token: `access-${forms.length}`, refresh_token: `refresh-${forms.length}`, expires_in: 3600 });
  });
  await callback(f);
  f.advance(3550000);
  const values = await Promise.all([f.auth.getAccessToken(), f.auth.getAccessToken(), f.auth.getAccessToken()]);
  assert.deepEqual(values, ['access-2', 'access-2', 'access-2']);
  assert.equal(forms.length, 2);
  assert.equal(forms[1].get('refresh_token'), 'refresh-1');
  assert.equal(forms[1].has('client_secret'), false);
  f.advance(3550000);
  await f.auth.getAccessToken();
  assert.equal(forms[2].get('refresh_token'), 'refresh-2');
  assert.equal(f.values.size, 0);
});

test('aborting one caller does not cancel a shared refresh for other callers', async () => {
  let complete;
  let count = 0;
  const f = fixture(async () => {
    if (++count === 1) return Response.json({ access_token: 'access', refresh_token: 'refresh', expires_in: 3600 });
    return new Promise(resolve => { complete = resolve; });
  });
  await callback(f);
  f.advance(3550000);
  const controller = new AbortController();
  const first = f.auth.getAccessToken({ signal: controller.signal });
  const second = f.auth.getAccessToken();
  controller.abort();
  await assert.rejects(first, { name: 'AbortError' });
  complete(Response.json({ access_token: 'refreshed', refresh_token: 'new-refresh', expires_in: 3600 }));
  assert.equal(await second, 'refreshed');
  assert.equal(count, 2);
});

test('logout invalidates an outstanding refresh and clears local auth state', async () => {
  let complete;
  let count = 0;
  const f = fixture(async () => {
    if (++count === 1) return Response.json({ access_token: 'access', refresh_token: 'refresh', expires_in: 3600 });
    return new Promise(resolve => { complete = resolve; });
  });
  await callback(f);
  f.advance(3550000);
  const pending = f.auth.getAccessToken();
  f.auth.logout();
  complete(Response.json({ access_token: 'must-not-restore', refresh_token: 'new', expires_in: 3600 }));
  await assert.rejects(pending, /signed out/);
  assert.equal(f.auth.authenticated, false);
  await assert.rejects(f.auth.getAccessToken(), /Sign in/);
});

test('token exchange errors and invalid token payload do not authenticate', async () => {
  for (const response of [new Response('', { status: 400 }), Response.json({ access_token: 'bad', expires_in: 0 })]) {
    const f = fixture(async () => response);
    await assert.rejects(callback(f), /authentication failed|invalid token response/);
    assert.equal(f.auth.authenticated, false);
    assert.equal(f.values.size, 0);
  }
});

test('callback permits HTTPS and loopback HTTP only', () => {
  const f = fixture();
  for (const redirectUri of ['http://remote.example/callback', 'https://user:pass@backup.example/callback', 'https://backup.example/callback#bad']) {
    assert.throws(() => new AuthClient({ ...f.options, redirectUri }), /callback/);
  }
  assert.doesNotThrow(() => new AuthClient({ ...f.options, redirectUri: 'http://localhost:4173/callback' }));
});
