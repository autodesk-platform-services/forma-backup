import test from 'node:test';
import assert from 'node:assert/strict';
import { ApsClient, validateSignedDownloadUrl } from '../src/aps.mjs';

function fixture(handler) {
  const calls = [];
  const waits = [];
  const client = new ApsClient({ getAccessToken: async () => 'private-access-token',
    fetchImpl: async (url, init) => { calls.push({ url, init }); return handler(url, init, calls.length); },
    sleepImpl: async (ms, signal) => { if (signal?.aborted) throw new DOMException('Cancelled', 'AbortError'); waits.push(ms); } });
  return { client, calls, waits };
}

test('hubs pagination collects regional warnings and sends bearer only to APS', async () => {
  const f = fixture((_url, _init, count) => Response.json(count === 1
    ? { data: [{ id: 'b.hub', attributes: { name: 'Live Hub', region: 'US' } }],
      meta: { errors: [{ detail: 'No access to another region.' }] },
      links: { next: { href: 'https://developer.api.autodesk.com/project/v1/hubs?page[number]=2' } } }
    : { data: [{ id: 'b.hub2', attributes: { name: 'Second Hub' } }] }));
  assert.deepEqual(await f.client.listHubs(), [{ id: 'b.hub', name: 'Live Hub', region: 'US' }, { id: 'b.hub2', name: 'Second Hub', region: null }]);
  assert.deepEqual(f.client.warnings, ['No access to another region.']);
  assert.equal(f.calls.length, 2);
  for (const { url, init } of f.calls) {
    assert.equal(new URL(url).origin, 'https://developer.api.autodesk.com');
    assert.equal(init.headers.Authorization, 'Bearer private-access-token');
    assert.equal(init.credentials, 'omit');
    assert.equal(init.redirect, 'error');
  }
});

test('pagination rejects external origin, path changes, credentials, and loops', async () => {
  for (const href of ['https://attacker.example/project/v1/hubs', 'https://developer.api.autodesk.com/data/v1/projects',
    'https://user:pass@developer.api.autodesk.com/project/v1/hubs', '/project/v1/hubs']) {
    const f = fixture(() => Response.json({ data: [], links: { next: { href } } }));
    await assert.rejects(f.client.listHubs(), /unsafe pagination|repeating/);
    assert.equal(f.calls.length, 1);
  }
});

test('project and top folder IDs are encoded as single path segments', async () => {
  const f = fixture(() => Response.json({ data: [{ id: 'id-1', attributes: { name: 'Name' } }] }));
  assert.deepEqual(await f.client.listProjects('b.hub'), [{ id: 'id-1', name: 'Name', hubId: 'b.hub' }]);
  assert.deepEqual(await f.client.listTopFolders('b.hub', 'b.project/unsafe'), [{ id: 'id-1', name: 'Name' }]);
  assert.match(f.calls[1].url, /b\.project%2Funsafe\/topFolders$/);
  await assert.rejects(f.client.listProjects('..'), /resource ID/);
});

test('folder contents joins included current version by ID and preserves unsupported entries', async () => {
  const f = fixture(() => Response.json({ data: [
    { type: 'folders', id: 'folder-1', attributes: { name: 'Drawings' } },
    { type: 'items', id: 'item-1', attributes: { displayName: 'Drawing.pdf' }, relationships: { tip: { data: { id: 'version-1' } } } },
    { type: 'items', id: 'item-2', attributes: { displayName: 'Unavailable.rvt' }, relationships: { tip: { data: { id: 'version-2' } } } }
  ], included: [
    { type: 'versions', id: 'version-1', attributes: { name: 'Drawing.pdf', versionNumber: 7, storageSize: 123, lastModifiedTime: '2026-10-15T12:00:00Z' }, relationships: { storage: { data: { id: 'urn:adsk.objects:os.object:wip.eu/file.pdf' } } } },
    { type: 'versions', id: 'version-2', attributes: { name: 'Unavailable.rvt' } }
  ] }));
  const result = await f.client.listFolderContents('b.project', 'urn:folder');
  assert.deepEqual(result.folders, [{ id: 'folder-1', name: 'Drawings' }]);
  assert.deepEqual(result.items[0], { id: 'item-1', name: 'Drawing.pdf', versionId: 'version-1', version: 7, size: 123,
    modifiedAt: '2026-10-15T12:00:00Z', storageId: 'urn:adsk.objects:os.object:wip.eu/file.pdf' });
  assert.equal(result.items[1].size, null);
  assert.equal(result.items[1].storageId, null);
  assert.match(result.items[1].unsupportedReason, /did not expose/);
  assert.equal(f.calls.length, 1);
});

test('missing included version is fetched through item tip endpoint', async () => {
  const f = fixture((_url, _init, count) => Response.json(count === 1
    ? { data: [{ type: 'items', id: 'urn:item?x=1', attributes: { displayName: 'Real file.txt' } }] }
    : { data: { type: 'versions', id: 'tip-1', attributes: { versionNumber: 1, storageSize: 0, extension: { data: { storageUrn: 'urn:adsk.objects:os.object:wip.dm.prod/content' } } } } }));
  const { items } = await f.client.listFolderContents('b.project', 'folder');
  assert.equal(items[0].size, 0);
  assert.equal(items[0].versionId, 'tip-1');
  assert.match(f.calls[1].url, /items\/urn%3Aitem%3Fx%3D1\/tip$/);
});

test('signed URL request parses storage URN and never requests bytes with bearer', async () => {
  const signed = 'https://bucket.s3.eu-west-1.amazonaws.com/file?X-Amz-Signature=short-lived';
  const f = fixture(() => Response.json({ status: 'complete', url: signed, size: 500, sha1: 'A'.repeat(40) }));
  assert.deepEqual(await f.client.getDownloadUrl('urn:adsk.objects:os.object:wip.eu/subfolder/file name.rvt'),
    { url: signed, size: 500, sha1: 'a'.repeat(40) });
  assert.equal(f.calls.length, 1);
  assert.match(f.calls[0].url, /\/buckets\/wip\.eu\/objects\/subfolder%2Ffile%20name\.rvt\/signeds3download\?public-resource-fallback=true$/);
  assert.equal(new URL(f.calls[0].url).host, 'developer.api.autodesk.com');
});

test('signed URL host validation blocks SSRF and unsafe schemes', () => {
  for (const url of ['http://bucket.s3.amazonaws.com/file', 'https://127.0.0.1/file', 'https://localhost/file',
    'https://attacker.example/file', 'https://amazonaws.com.attacker.example/file', 'https://user:pass@bucket.s3.amazonaws.com/file',
    'https://bucket.s3.amazonaws.com:8443/file', 'file:///tmp/file', 'https://cloudfront.net/file']) {
    assert.throws(() => validateSignedDownloadUrl(url), /unsupported download host|valid signed download URL/);
  }
  assert.equal(validateSignedDownloadUrl('https://d123.cloudfront.net/content?sig=abc'), 'https://d123.cloudfront.net/content?sig=abc');
});

test('malformed storage addresses and incomplete assembly fail visibly', async () => {
  const f = fixture(() => Response.json({ status: 'chunked', urls: [] }));
  await assert.rejects(f.client.getDownloadUrl('https://attacker.example/anything'), /object-storage address/);
  assert.equal(f.calls.length, 0);
  await assert.rejects(f.client.getDownloadUrl('urn:adsk.objects:os.object:wip.dm.prod/file'), /still assembling/);
});

test('429 and 503 retries honor bounded Retry-After', async () => {
  const f = fixture((_url, _init, count) => count < 3
    ? new Response('', { status: count === 1 ? 429 : 503, headers: { 'Retry-After': '0.01' } })
    : Response.json({ data: [] }));
  assert.deepEqual(await f.client.listHubs(), []);
  assert.equal(f.calls.length, 3);
  assert.deepEqual(f.waits, [10, 10]);
  const long = fixture(() => new Response('', { status: 429, headers: { 'Retry-After': '120' } }));
  await assert.rejects(long.client.listHubs(), /wait before retrying/);
  assert.equal(long.calls.length, 1);
});

test('retries terminate, permission errors do not retry, and aborted requests stop', async () => {
  const f = fixture(() => new Response('', { status: 503 }));
  await assert.rejects(f.client.listHubs(), /503/);
  assert.equal(f.calls.length, 4);
  for (const status of [401, 403]) {
    const denied = fixture(() => new Response('', { status }));
    await assert.rejects(denied.client.listHubs(), /sign in again|denied access/);
    assert.equal(denied.calls.length, 1);
  }
  const controller = new AbortController();
  controller.abort();
  const stopped = fixture(() => { throw new Error('must not fetch'); });
  await assert.rejects(stopped.client.listHubs({ signal: controller.signal }), { name: 'AbortError' });
  assert.equal(stopped.calls.length, 0);
});

test('relay mode sends only an encoded relative API path to the same origin', async () => {
  const calls = [];
  const client = new ApsClient({ getAccessToken: async () => 'token', transport: 'relay',
    fetchImpl: async (url, init) => { calls.push({ url, init }); return Response.json({ data: [] }); } });
  await client.listProjects('b.real-hub');
  const url = new URL(calls[0].url, 'https://backup.example.test');
  assert.equal(url.origin, 'https://backup.example.test');
  assert.equal(url.pathname, '/api/aps');
  assert.equal(url.searchParams.get('path'), '/project/v1/hubs/b.real-hub/projects');
  assert.equal(calls[0].init.headers.Authorization, 'Bearer token');
});

test('profile response is normalized for the live account header', async () => {
  const f = fixture(() => Response.json({ userId: 'real-user', firstName: 'Ada', lastName: 'Lovelace', emailId: 'ada@example.test' }));
  assert.deepEqual(await f.client.getProfile(), { id: 'real-user', name: 'Ada Lovelace', email: 'ada@example.test', avatarUrl: null });
  assert.match(f.calls[0].url, /\/userprofile\/v1\/users\/@me$/);
});
