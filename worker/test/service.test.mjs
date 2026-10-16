import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, realpath, rm, readFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { Readable } from 'node:stream';
import { WorkerService, validateJob } from '../service.mjs';
import { createWorkerHandler } from '../server.mjs';
import { readConfig, HttpError } from '../auth.mjs';

const base = readConfig({ APS_AUTH_MODE: 'client-credentials', APS_CLIENT_ID: 'test-app', APS_CLIENT_SECRET: 'test-secret', WORKER_HUB_ID: 'b.hub', WORKER_ALLOWED_USER_IDS: 'operator', WORKER_ALLOWED_ORIGINS: 'https://ui.example' });
const definition = (overrides = {}) => ({ name: 'Nightly files', hubId: 'b.hub', projectIds: ['b.project'], allProjects: false, mode: 'sync', retention: null, forceFull: false, removeObsolete: false, schedule: { cadence: 'daily', time: '02:00', timeZone: 'America/New_York' }, ...overrides });
const result = { complete: true, downloaded: 1, unchanged: 0, copied: 0, removed: 0, bytesDownloaded: 5, bytesReused: 0, errors: [], warnings: [], destinationName: 'sync' };
async function setup(t, options = {}) {
  const root = await mkdtemp(join(await realpath(tmpdir()), 'forma-worker-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const config = { ...base, dataDir: join(root, 'data'), backupRoot: join(root, 'backups') };
  const service = await WorkerService.create(config, {
    apiFactory: () => ({ async listProjects() { return [{ id: 'b.project', name: 'Project' }]; } }),
    scanner: async (_api, hubId, projects) => ({ hubId, projects, files: [], folders: [], errors: [], warnings: [] }),
    backupRunner: async () => result,
    ...options,
  });
  t.after(() => service.stop());
  return { root, config, service };
}

test('job validation fixes hub/project scope and rejects paths and destructive defaults', () => {
  const job = validateJob(definition(), base);
  assert.equal(job.allProjects, false);
  assert.equal(job.removeObsolete, false);
  assert.equal(job.retention, null);
  for (const change of [{ hubId: 'b.other' }, { projectIds: ['../../etc'] }, { projectIds: [] }, { allProjects: true }, { retention: 0 }, { destination: '/etc' }, { removeObsolete: 'yes' }]) assert.throws(() => validateJob(definition(change), base));
  assert.throws(() => validateJob(definition(), { ...base, allowedProjectIds: ['b.other'] }), /project scope/);
});

test('jobs execute serially and duplicate manual runs return 409', async t => {
  let release;
  let active = 0;
  let maxActive = 0;
  let calls = 0;
  const gate = new Promise(resolve => { release = resolve; });
  const { service } = await setup(t, { backupRunner: async () => { calls++; active++; maxActive = Math.max(maxActive, active); await gate; active--; return result; } });
  const first = await service.createJob(definition(), 'operator');
  const second = await service.createJob(definition({ name: 'Other backup' }), 'operator');
  await service.runJob(first.id, 'operator');
  await assert.rejects(service.runJob(first.id, 'operator'), { status: 409 });
  await service.runJob(second.id, 'operator');
  release();
  await service.pump();
  assert.equal(calls, 2);
  assert.equal(maxActive, 1);
  assert.deepEqual(service.runs().map(run => run.status), ['complete', 'complete']);
});

test('restart records interrupted runs and resumes queued work', async t => {
  const { service, config } = await setup(t);
  const first = await service.createJob(definition(), 'operator');
  const second = await service.createJob(definition({ name: 'Queued backup' }), 'operator');
  service.state.runs.push({ id: 'run1', jobId: first.id, status: 'running', queuedAt: '2026-01-01T00:00:00Z' }, { id: 'run2', jobId: second.id, status: 'queued', queuedAt: '2026-01-01T00:01:00Z' });
  await service.persist();
  const restarted = await WorkerService.create(config, { apiFactory: () => ({ async listProjects() { return [{ id: 'b.project', name: 'Project' }]; } }), scanner: async () => ({}), backupRunner: async () => result });
  t.after(() => restarted.stop());
  assert.equal(restarted.state.runs[0].status, 'interrupted');
  await restarted.pump();
  assert.equal(restarted.state.runs[1].status, 'complete');
});

test('schedule occurrence is persisted before processing and deduplicates after restart', async t => {
  let now = new Date('2026-01-01T00:00:00Z');
  const { service, config } = await setup(t, { now: () => now });
  await service.createJob(definition(), 'operator');
  now = new Date('2026-01-02T07:01:00Z');
  await service.tick();
  await service.pump();
  assert.equal(service.state.runs.length, 1);
  assert.equal(service.state.runs[0].trigger, 'schedule');
  assert.ok(service.state.jobs[0].lastOccurrence);
  const restarted = await WorkerService.create(config, { now: () => now });
  t.after(() => restarted.stop());
  await restarted.tick();
  await restarted.pump();
  assert.equal(restarted.state.runs.length, 1);
});

test('inaccessible requested projects fail before backup destination writes', async t => {
  let backupCalls = 0;
  const { service } = await setup(t, { backupRunner: async () => { backupCalls++; return result; } });
  const job = await service.createJob(definition({ projectIds: ['b.inaccessible'] }), 'operator');
  await service.runJob(job.id, 'operator');
  await service.pump();
  assert.equal(service.runs()[0].status, 'error');
  assert.equal(backupCalls, 0);
});

test('job state never contains access tokens and option patches cannot change scope', async t => {
  const { service, root } = await setup(t);
  const job = await service.createJob(definition(), 'operator');
  await assert.rejects(service.patchJob(job.id, { projectIds: ['b.other'] }), { status: 400 });
  await service.patchJob(job.id, { enabled: false, name: 'Paused' });
  const state = await readFile(join(root, 'data', 'worker-state.json'), 'utf8');
  assert.equal(state.includes('test-secret'), false);
  assert.equal(service.jobs()[0].enabled, false);
});

test('HTTP API checks origin, operator auth, JSON limits and manual-run contract', async t => {
  const { service, config } = await setup(t);
  const handler = createWorkerHandler(config, service, { verifyOperator: async auth => { if (auth !== 'Bearer approved') throw new HttpError(401, 'Not signed in'); return 'operator'; } });
  // Exercise the real HTTP handler without opening a listening socket.
  const dispatch = async (path, options = {}) => {
    const request = Readable.from(options.body ? [Buffer.from(options.body)] : []);
    Object.assign(request, { url: path, method: options.method || 'GET', headers: Object.fromEntries(Object.entries(options.headers || {}).map(([key, value]) => [key.toLowerCase(), value])) });
    const result = { status: 0, headers: new Headers() };
    const response = { setHeader(key, value) { result.headers.set(key, value); }, writeHead(status, values = {}) { result.status = status; for (const [key, value] of Object.entries(values)) result.headers.set(key, value); }, end(body = '') { result.body = body; } };
    await handler(request, response);
    result.json = async () => JSON.parse(result.body);
    return result;
  };
  const headers = { Origin: 'https://ui.example', Authorization: 'Bearer approved', 'Content-Type': 'application/json' };
  assert.equal((await dispatch('/health')).status, 200);
  assert.equal((await dispatch('/api/worker/status')).status, 403);
  assert.equal((await dispatch('/api/worker/status', { headers: { Origin: 'https://ui.example' } })).status, 401);
  const preflight = await dispatch('/api/worker/jobs', { method: 'OPTIONS', headers: { Origin: 'https://ui.example' } });
  assert.equal(preflight.status, 204);
  assert.equal(preflight.headers.get('access-control-allow-origin'), 'https://ui.example');
  const created = await dispatch('/api/worker/jobs', { method: 'POST', headers, body: JSON.stringify(definition()) });
  assert.equal(created.status, 201);
  const { job } = await created.json();
  const queued = await dispatch(`/api/worker/jobs/${job.id}/run`, { method: 'POST', headers, body: '{}' });
  assert.equal(queued.status, 202);
  const oversized = await dispatch('/api/worker/jobs', { method: 'POST', headers, body: JSON.stringify({ junk: 'x'.repeat(66000) }) });
  assert.equal(oversized.status, 413);
  const status = await (await dispatch('/api/worker/status', { headers })).json();
  assert.equal(status.hubId, config.hubId);
  assert.equal('clientSecret' in status, false);
  await service.pump();
});

test('a transient claim persistence failure leaves the run queued for the next tick', async t => {
  let executions = 0;
  const { service } = await setup(t, { backupRunner: async () => { executions++; return result; } });
  const job = await service.createJob(definition(), 'operator');
  const run = service.enqueue(job, 'manual');
  await service.persist();
  const persist = service.persist.bind(service);
  let failOnce = true;
  service.persist = async () => {
    if (failOnce) { failOnce = false; throw new Error('Temporary disk failure'); }
    return persist();
  };
  await assert.rejects(service.pump(), /Temporary disk failure/);
  assert.equal(run.status, 'queued');
  assert.equal(executions, 0);
  await service.tick();
  await service.pump();
  assert.equal(run.status, 'complete');
  assert.equal(executions, 1);
});

test('failed enqueue persistence rolls back occurrence and queued run', async t => {
  let now = new Date('2026-01-01T00:00:00Z');
  const { service } = await setup(t, { now: () => now });
  const job = await service.createJob(definition(), 'operator');
  const persist = service.persist.bind(service);
  service.persist = async () => { throw new Error('Disk unavailable'); };
  now = new Date('2026-01-02T07:01:00Z');
  await assert.rejects(service.tick(), /Disk unavailable/);
  assert.equal(service.state.runs.length, 0);
  assert.equal(service.state.jobs[0].lastOccurrence, null);
  service.persist = persist;
  await service.tick();
  await service.pump();
  assert.equal(service.state.runs.length, 1);
  assert.equal(service.state.runs[0].status, 'complete');
  assert.equal(service.state.runs[0].jobId, job.id);
});

test('graceful worker stop aborts an active transfer and marks it interrupted', async t => {
  let started;
  const transferStarted = new Promise(resolve => { started = resolve; });
  const { service } = await setup(t, { backupRunner: async ({ signal }) => {
    started();
    await new Promise((resolve, reject) => { signal.addEventListener('abort', () => reject(signal.reason), { once: true }); });
    return result;
  } });
  const job = await service.createJob(definition(), 'operator');
  await service.runJob(job.id, 'operator');
  await transferStarted;
  await service.stop();
  assert.equal(service.runs()[0].status, 'interrupted');
});

test('state and backup directories cannot overlap', async t => {
  const { config } = await setup(t);
  await assert.rejects(WorkerService.create({ ...config, backupRoot: join(config.dataDir, 'nested') }), /non-overlapping/);
  await assert.rejects(WorkerService.create({ ...config, dataDir: join(config.backupRoot, 'nested') }), /non-overlapping/);
});
