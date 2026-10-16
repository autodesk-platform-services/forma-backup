import test from 'node:test';
import assert from 'node:assert/strict';
import { createRelayHandler } from '../api/aps.mjs';

const TOKEN = 'synthetic.access.token.0123456789';
const jsonResponse = (body, init = {}) => new Response(JSON.stringify(body), {
  ...init, headers: { 'content-type': 'application/json', ...init.headers },
});

async function request(path = '/project/v1/hubs', options = {}) {
  const calls = [];
  const handler = createRelayHandler({ fetchImpl: async (...args) => {
    calls.push(args);
    return options.fetchImpl ? options.fetchImpl(...args) : jsonResponse({ data: [] });
  } });
  const req = {
    method: options.method || 'GET',
    url: options.url || `/api/aps?path=${encodeURIComponent(path)}`,
    headers: { host: 'forma.example', authorization: `Bearer ${TOKEN}`, ...options.headers },
  };
  const res = {
    headers: {}, statusCode: 200, writableEnded: false,
    setHeader(name, value) { this.headers[name.toLowerCase()] = value; },
    end(body) { this.body = body; this.writableEnded = true; },
  };
  await handler(req, res);
  return { ...res, json: JSON.parse(res.body), calls };
}

test('relays only permitted metadata endpoints to fixed APS origin', async () => {
  const paths = [
    '/userinfo', '/userprofile/v1/users/@me', '/project/v1/hubs',
    '/project/v1/hubs/b.hub/projects', '/project/v1/hubs/b.hub/projects/b.project/topFolders',
    '/data/v1/projects/b.project/folders/urn%3Aadsk.wipprod%3Afs.folder%3Aco.123/contents',
    '/data/v1/projects/b.project/items/urn%3Aadsk.wipprod%3Adm.lineage%3A123/tip',
    '/data/v1/projects/b.project/versions/urn%3Aadsk.wipprod%3Afs.file%3Avf.123%3Fversion%3D1',
    '/oss/v2/buckets/bucket/objects/folder%2Fdrawing.pdf/signeds3download',
  ];
  for (const path of paths) {
    const result = await request(path);
    assert.equal(result.statusCode, 200, path);
    assert.equal(result.calls.length, 1);
    assert.equal(result.calls[0][0], `https://developer.api.autodesk.com${path}`);
    assert.equal(result.calls[0][1].headers.Authorization, `Bearer ${TOKEN}`);
    assert.equal(result.calls[0][1].redirect, 'error');
    assert.equal(result.calls[0][1].method, 'GET');
    assert.ok(result.calls[0][1].signal instanceof AbortSignal);
  }
});

test('rejects SSRF, traversal, fragments, unsupported endpoints and ambiguous paths', async () => {
  const paths = [
    'https://attacker.example/project/v1/hubs', '//attacker.example/project/v1/hubs',
    '/project/v1/hubs#fragment', '/project/v1/hubs\\projects', '/project/v1/hubs\n',
    '/project/v1/hubs/../projects', '/project/v1/hubs/%2e%2e/projects',
    '/project/v1/hubs/%252e%252e/projects', '/project/v1/hubs/hub%2F..%2Fprivate/projects',
    '/project/v1/hubs/hub%255c..%255cprivate/projects', '/project/v1/hubs/hub%00/projects',
    '/authentication/v2/token', '/oss/v2/buckets/bucket/objects/object',
    '/project/v1/hubs/hub/projects/project', '/project/v1/hubs/', '/userinfo/extra',
  ];
  for (const path of paths) {
    const result = await request(path);
    assert.equal(result.statusCode, 400, path);
    assert.equal(result.calls.length, 0, path);
  }
});

test('allows bounded pagination/filter and signed URL metadata query parameters', async () => {
  for (const path of [
    '/project/v1/hubs/hub/projects?page[number]=2&page[limit]=100&filter[extension.type]=projects:autodesk.core:Project',
    '/oss/v2/buckets/bucket/objects/object/signeds3download?minutesExpiration=5&useCdn=true',
    '/oss/v2/buckets/bucket/objects/object/signeds3download?public-resource-fallback=true',
  ]) assert.equal((await request(path)).statusCode, 200, path);
});

test('rejects arbitrary query parameters, duplicates and excessive values', async () => {
  const paths = [
    '/project/v1/hubs?url=https://attacker.example',
    '/project/v1/hubs?page[number]=1&page[number]=2',
    '/project/v1/hubs?minutesExpiration=5',
    '/project/v1/hubs?filter[name]=' + 'a'.repeat(2049),
    '/project/v1/hubs?page[a]=1&page[b]=2&page[c]=3&page[d]=4&page[e]=5&page[f]=6',
    '/oss/v2/buckets/bucket/objects/object/signeds3download?minutesExpiration=0',
    '/oss/v2/buckets/bucket/objects/object/signeds3download?minutesExpiration=61',
    '/oss/v2/buckets/bucket/objects/object/signeds3download?useCdn=anything',
    '/oss/v2/buckets/bucket/objects/object/signeds3download?filter[type]=file',
    '/oss/v2/buckets/bucket/objects/object/signeds3download?public-resource-fallback=https://attacker.example',
  ];
  for (const path of paths) {
    const result = await request(path);
    assert.equal(result.statusCode, 400, path);
    assert.equal(result.calls.length, 0);
  }
  assert.equal((await request('', { url: '/api/aps?path=%2Fuserinfo&path=%2Fproject%2Fv1%2Fhubs' })).statusCode, 400);
  assert.equal((await request('', { url: '/api/aps?path=%2Fuserinfo&target=other' })).statusCode, 400);
});

test('rejects mutating and preflight methods without upstream access', async () => {
  for (const method of ['POST', 'PUT', 'PATCH', 'DELETE', 'OPTIONS', 'HEAD']) {
    const result = await request('/project/v1/hubs', { method });
    assert.equal(result.statusCode, 405);
    assert.equal(result.headers.allow, 'GET');
    assert.equal(result.calls.length, 0);
  }
});

test('rejects absent, malformed and oversized bearer credentials', async () => {
  for (const authorization of ['', 'Basic abc', 'Bearer short', `Bearer ${TOKEN}\n`, `Bearer ${'a'.repeat(8193)}`, ['Bearer token']]) {
    const result = await request('/userinfo', { headers: { authorization } });
    assert.equal(result.statusCode, 401);
    assert.equal(result.json.error, 'AUTH_REQUIRED');
    assert.equal(result.calls.length, 0);
  }
});

test('enforces same origin without trusting forwarded host headers', async () => {
  for (const origin of ['https://attacker.example', 'null', 'https://forma.example.evil', 'http://forma.example', 'https://forma.example/path']) {
    const result = await request('/userinfo', { headers: { origin, 'x-forwarded-host': 'attacker.example' } });
    assert.equal(result.statusCode, 403, origin);
    assert.equal(result.calls.length, 0);
  }
  assert.equal((await request('/userinfo', { headers: { origin: 'https://forma.example' } })).statusCode, 200);
  assert.equal((await request('/userinfo', { headers: { host: 'localhost:3000', origin: 'http://localhost:3000' } })).statusCode, 200);
});

test('does not cache credentials or expose cross origin access', async () => {
  const result = await request();
  assert.equal(result.headers['cache-control'], 'no-store');
  assert.equal(result.headers.vary, 'Authorization');
  assert.equal(result.headers['x-content-type-options'], 'nosniff');
  assert.equal(result.headers['access-control-allow-origin'], undefined);
  assert.equal(result.headers['set-cookie'], undefined);
  assert.equal(result.body.includes(TOKEN), false);
});

test('returns useful expired-session errors and never forwards raw upstream errors', async () => {
  const result = await request('/userinfo', { fetchImpl: async () => jsonResponse({ access_token: TOKEN, stack: 'private upstream diagnostic' }, { status: 401 }) });
  assert.equal(result.statusCode, 401);
  assert.equal(result.json.error, 'APS_AUTH_EXPIRED');
  assert.match(result.json.message, /Sign in again/);
  assert.equal(result.body.includes(TOKEN), false);
  assert.equal(result.body.includes('private upstream diagnostic'), false);
});

test('propagates upstream failure status and sanitizes Retry-After', async () => {
  const limited = await request('/userinfo', { fetchImpl: async () => jsonResponse({}, { status: 429, headers: { 'retry-after': '12' } }) });
  assert.equal(limited.statusCode, 429);
  assert.equal(limited.headers['retry-after'], '12');
  assert.equal(limited.json.error, 'APS_RATE_LIMITED');
  const invalid = await request('/userinfo', { fetchImpl: async () => jsonResponse({}, { status: 503, headers: { 'retry-after': 'https://attacker.example' } }) });
  assert.equal(invalid.statusCode, 503);
  assert.equal(invalid.headers['retry-after'], undefined);
});

test('rejects non-JSON responses, invalid JSON, redirects and network failures', async () => {
  for (const fetchImpl of [
    async () => new Response('<html>private</html>', { headers: { 'content-type': 'text/html' } }),
    async () => new Response('invalid', { headers: { 'content-type': 'application/json' } }),
    async () => { throw new Error(`Redirect secret ${TOKEN}`); },
  ]) {
    const result = await request('/userinfo', { fetchImpl });
    assert.equal(result.statusCode, 502);
    assert.equal(result.body.includes('private'), false);
    assert.equal(result.body.includes(TOKEN), false);
  }
});

test('caps declared and streamed response sizes', async () => {
  const declared = await request('/userinfo', { fetchImpl: async () => jsonResponse({}, { headers: { 'content-length': String(8 * 1024 * 1024 + 1) } }) });
  assert.equal(declared.statusCode, 502);
  assert.equal(declared.json.error, 'APS_RESPONSE_TOO_LARGE');
  let cancelled = false;
  const oversized = new ReadableStream({
    start(controller) { controller.enqueue(new Uint8Array(8 * 1024 * 1024 + 1)); },
    cancel() { cancelled = true; },
  });
  const streamed = await request('/userinfo', { fetchImpl: async () => new Response(oversized, { headers: { 'content-type': 'application/json' } }) });
  assert.equal(streamed.statusCode, 502);
  assert.equal(streamed.json.error, 'APS_RESPONSE_TOO_LARGE');
  assert.equal(cancelled, true);
});

test('returns signed-download metadata without fetching the signed storage URL', async () => {
  const signedUrl = 'https://storage.example/synthetic?signature=temporary';
  const result = await request('/oss/v2/buckets/bucket/objects/object/signeds3download', { fetchImpl: async () => jsonResponse({ url: signedUrl, status: 'complete' }) });
  assert.equal(result.json.url, signedUrl);
  assert.equal(result.calls.length, 1);
  assert.equal(new URL(result.calls[0][0]).origin, 'https://developer.api.autodesk.com');
});

test('removes accidentally echoed credentials from successful upstream JSON', async () => {
  const result = await request('/userinfo', { fetchImpl: async () => jsonResponse({ name: 'Example', access_token: TOKEN, nested: { authorization: `Bearer ${TOKEN}`, note: `echo: ${TOKEN}` } }) });
  assert.deepEqual(result.json, { name: 'Example', nested: { note: 'echo: [redacted]' } });
});

test('aborts an APS request that exceeds the 25-second bound', async (context) => {
  context.mock.timers.enable({ apis: ['setTimeout'] });
  let upstreamSignal;
  const pending = request('/userinfo', { fetchImpl: async (_url, options) => {
    upstreamSignal = options.signal;
    return new Promise(() => {});
  } });
  context.mock.timers.tick(25_000);
  const result = await pending;
  assert.equal(result.statusCode, 504);
  assert.equal(result.json.error, 'APS_TIMEOUT');
  assert.equal(upstreamSignal.aborted, true);
});
