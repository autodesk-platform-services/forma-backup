import { createHash, randomUUID } from 'node:crypto';
import { resolve, join, sep } from 'node:path';
import { ApsClient } from '../web/src/aps.mjs';
import { scanProjects, backupToDirectory } from '../web/src/backup.mjs';
import { createDirectoryHandle } from './fs-adapter.mjs';
import { validateSchedule, dueOccurrence } from './scheduler.mjs';
import { HttpError, resourceId, createServiceTokenProvider } from './auth.mjs';

const STATE_NAME = 'worker-state.json';
const ACTIVE = new Set(['queued', 'running']);
function cleanName(value) {
  if (typeof value !== 'string' || !value.trim() || value.length > 100 || /[\u0000-\u001f\u007f]/.test(value)) throw new HttpError(400, 'Enter a job name between 1 and 100 characters.');
  return value.trim();
}
function boolean(value, fallback = false) {
  if (value === undefined) return fallback;
  if (typeof value !== 'boolean') throw new HttpError(400, 'Job flags must be true or false.');
  return value;
}
function validSchedule(value) {
  try { return validateSchedule(value); } catch (error) { throw new HttpError(400, error.message); }
}
export function validateJob(input, config) {
  if (!input || typeof input !== 'object' || Array.isArray(input)) throw new HttpError(400, 'A job definition is required.');
  const allowed = new Set(['name', 'hubId', 'projectIds', 'allProjects', 'mode', 'retention', 'forceFull', 'removeObsolete', 'schedule', 'enabled']);
  if (Object.keys(input).some(key => !allowed.has(key))) throw new HttpError(400, 'The job contains an unsupported setting.');
  if (input.hubId !== config.hubId) throw new HttpError(403, 'This worker is restricted to its configured Autodesk hub.');
  if (!Array.isArray(input.projectIds) || input.projectIds.length > 1000) throw new HttpError(400, 'Select project IDs or explicitly choose all accessible projects.');
  const projectIds = [...new Set(input.projectIds.map(resourceId))];
  const allProjects = boolean(input.allProjects);
  if ((!allProjects && !projectIds.length) || (allProjects && projectIds.length)) throw new HttpError(400, 'Choose individual projects or all projects, but not both.');
  if (config.allowedProjectIds.length && projectIds.some(id => !config.allowedProjectIds.includes(id))) throw new HttpError(403, 'A selected project is outside this worker\'s configured project scope.');
  if (!['sync', 'versioned'].includes(input.mode)) throw new HttpError(400, 'Choose sync or versioned mode.');
  const retention = input.retention ?? null;
  if (retention !== null && (!Number.isInteger(retention) || retention < 1 || retention > 1000)) throw new HttpError(400, 'Retention must be null (keep all) or a number from 1 to 1000.');
  return { name: cleanName(input.name), hubId: config.hubId, projectIds, allProjects, mode: input.mode, retention, forceFull: boolean(input.forceFull), removeObsolete: boolean(input.removeObsolete), enabled: boolean(input.enabled, true), schedule: validSchedule(input.schedule) };
}

export class WorkerService {
  static async create(config, options = {}) {
    const statePath = resolve(config.dataDir);
    const backupPath = resolve(config.backupRoot);
    if (statePath === backupPath || statePath.startsWith(`${backupPath}${sep}`) || backupPath.startsWith(`${statePath}${sep}`)) throw new Error('Worker state and backup storage must use separate, non-overlapping directories.');
    const service = new WorkerService(config, options);
    service.dataDirectory = await service.directoryFactory(config.dataDir, { create: true });
    try {
      const handle = await service.dataDirectory.getFileHandle(STATE_NAME);
      service.state = JSON.parse(await (await handle.getFile()).text());
      if (service.state.schemaVersion !== 1 || !Array.isArray(service.state.jobs) || !Array.isArray(service.state.runs)) throw new Error('Unsupported worker state.');
      for (const job of service.state.jobs) {
        validateJob(Object.fromEntries(['name', 'hubId', 'projectIds', 'allProjects', 'mode', 'retention', 'forceFull', 'removeObsolete', 'enabled', 'schedule'].map(key => [key, job[key]])), config);
        if (!/^[0-9a-f-]{36}$/i.test(job.id)) throw new Error('Invalid persisted job ID.');
      }
    } catch (error) {
      if (error.name !== 'NotFoundError') throw error;
    }
    for (const run of service.state.runs) {
      if (run.status === 'running') Object.assign(run, { status: 'interrupted', endedAt: service.isoNow(), message: 'The worker restarted during this run. Prior complete backups were retained; run the job again.' });
    }
    await service.persist();
    return service;
  }
  constructor(config, { directoryFactory = createDirectoryHandle, apiFactory, backupRunner = backupToDirectory, scanner = scanProjects, now = () => new Date(), fetchImpl = globalThis.fetch } = {}) {
    this.config = config;
    this.directoryFactory = directoryFactory;
    this.backupRunner = backupRunner;
    this.scanner = scanner;
    this.now = now;
    const getAccessToken = createServiceTokenProvider(config, { fetchImpl });
    this.apiFactory = apiFactory || (() => new ApsClient({ getAccessToken, fetchImpl }));
    this.state = { schemaVersion: 1, jobs: [], runs: [] };
    this.mutations = Promise.resolve();
    this.pumpPromise = null;
    this.progress = new Map();
    this.stopping = false;
  }
  isoNow() { return this.now().toISOString(); }
  mutate(fn) {
    const task = this.mutations.then(fn);
    this.mutations = task.catch(() => {});
    return task;
  }
  async persist() {
    const writable = await (await this.dataDirectory.getFileHandle(STATE_NAME, { create: true })).createWritable();
    try { await writable.write(JSON.stringify(this.state, null, 2)); await writable.close(); }
    catch (error) { await writable.abort().catch(() => {}); throw error; }
  }
  status() {
    return { hubId: this.config.hubId, authMode: this.config.authMode, storageLabel: this.config.storageLabel, running: this.state.runs.some(run => run.status === 'running'), queued: this.state.runs.filter(run => run.status === 'queued').length, allowedProjectIds: [...this.config.allowedProjectIds] };
  }
  jobs() { return structuredClone(this.state.jobs); }
  runs() { return this.state.runs.slice(-100).reverse().map(run => ({ ...structuredClone(run), ...(this.progress.has(run.id) ? { progress: this.progress.get(run.id) } : {}) })); }
  async createJob(input, operatorId) {
    const definition = validateJob(input, this.config);
    return this.mutate(async () => {
      if (this.state.jobs.length >= 500) throw new HttpError(400, 'This worker already has 500 jobs.');
      const job = { ...definition, id: randomUUID(), createdAt: this.isoNow(), updatedAt: this.isoNow(), createdBy: operatorId, lastOccurrence: null };
      this.state.jobs.push(job);
      try { await this.persist(); }
      catch (error) { this.state.jobs.splice(this.state.jobs.indexOf(job), 1); throw error; }
      return structuredClone(job);
    });
  }
  async patchJob(id, patch) {
    if (!patch || typeof patch !== 'object' || Array.isArray(patch) || Object.keys(patch).some(key => !['name', 'enabled', 'schedule'].includes(key))) throw new HttpError(400, 'Only name, enabled, and schedule can be updated.');
    const update = {};
    if ('name' in patch) update.name = cleanName(patch.name);
    if ('enabled' in patch) update.enabled = boolean(patch.enabled);
    if ('schedule' in patch) update.schedule = validSchedule(patch.schedule);
    return this.mutate(async () => {
      const job = this.state.jobs.find(job => job.id === id);
      if (!job) throw new HttpError(404, 'Job not found.');
      const before = structuredClone(job);
      Object.assign(job, update, { updatedAt: this.isoNow() });
      try { await this.persist(); }
      catch (error) { Object.assign(job, before); throw error; }
      return structuredClone(job);
    });
  }
  enqueue(job, trigger, extra = {}) {
    if (this.state.runs.some(run => run.jobId === job.id && ACTIVE.has(run.status))) throw new HttpError(409, 'This job is already queued or running.');
    const run = { id: randomUUID(), jobId: job.id, jobName: job.name, trigger, status: 'queued', queuedAt: this.isoNow(), ...extra };
    this.state.runs.push(run);
    // Bound history, always retaining queued/running entries.
    if (this.state.runs.length > 1000) this.state.runs = this.state.runs.filter((item, index, all) => ACTIVE.has(item.status) || index >= all.length - 1000);
    return run;
  }
  async runJob(id, operatorId) {
    const run = await this.mutate(async () => {
      const job = this.state.jobs.find(job => job.id === id);
      if (!job) throw new HttpError(404, 'Job not found.');
      const previousRuns = [...this.state.runs];
      const run = this.enqueue(job, 'manual', { requestedBy: operatorId });
      try { await this.persist(); }
      catch (error) { this.state.runs = previousRuns; throw error; }
      return structuredClone(run);
    });
    this.pump();
    return run;
  }
  async tick() {
    if (this.stopping) return;
    await this.mutate(async () => {
      let changed = false;
      const previousRuns = [...this.state.runs];
      const previousOccurrences = new Map(this.state.jobs.map(job => [job.id, job.lastOccurrence]));
      for (const job of this.state.jobs) {
        if (!job.enabled || this.state.runs.some(run => run.jobId === job.id && ACTIVE.has(run.status))) continue;
        const occurrence = dueOccurrence(job.schedule, { now: this.now(), lastOccurrence: job.lastOccurrence, createdAt: job.createdAt });
        if (!occurrence) continue;
        if (this.state.runs.some(run => run.jobId === job.id && run.occurrenceKey === occurrence.key)) continue;
        this.enqueue(job, 'schedule', { occurrenceKey: occurrence.key, scheduledAt: occurrence.scheduledAt });
        job.lastOccurrence = occurrence.key;
        changed = true;
      }
      if (changed) {
        try { await this.persist(); }
        catch (error) {
          this.state.runs = previousRuns;
          for (const job of this.state.jobs) job.lastOccurrence = previousOccurrences.get(job.id);
          throw error;
        }
      }
    });
    this.pump();
  }
  pump() {
    if (this.pumpPromise || this.stopping) return this.pumpPromise;
    let failed = false;
    this.pumpPromise = this.processQueue().catch(error => {
      failed = true;
      throw error;
    }).finally(() => {
      this.pumpPromise = null;
      // A storage failure retries on the next scheduler tick, not in a hot loop.
      if (!failed && !this.stopping && this.state.runs.some(run => run.status === 'queued')) this.pump();
    });
    // HTTP callers enqueue work without inheriting asynchronous failures.
    this.pumpPromise.catch(() => {});
    return this.pumpPromise;
  }
  async processQueue() {
    while (!this.stopping) {
      const run = await this.mutate(async () => {
        const run = this.state.runs.find(run => run.status === 'queued');
        if (!run) return null;
        const previousStartedAt = run.startedAt;
        run.status = 'running';
        run.startedAt = this.isoNow();
        try { await this.persist(); }
        catch (error) {
          run.status = 'queued';
          if (previousStartedAt === undefined) delete run.startedAt;
          else run.startedAt = previousStartedAt;
          throw error;
        }
        return run;
      });
      if (!run) return;
      const job = structuredClone(this.state.jobs.find(job => job.id === run.jobId));
      let result;
      this.activeController = new AbortController();
      if (this.stopping) this.activeController.abort();
      try { result = await this.execute(job, run, this.activeController.signal); }
      catch (error) { result = { status: 'error', message: error.message || 'The backup could not complete.' }; }
      if (this.activeController.signal.aborted) result = { ...result, status: 'interrupted', message: 'The worker stopped during this run. Run the job again to continue safely.' };
      this.activeController = null;
      await this.mutate(async () => {
        Object.assign(run, result, { endedAt: this.isoNow() });
        this.progress.delete(run.id);
        await this.persist();
      });
    }
  }
  async execute(job, run, signal) {
    if (!job) throw new Error('The persisted job no longer exists.');
    const api = this.apiFactory();
    const available = await api.listProjects(this.config.hubId, { signal });
    const allowed = this.config.allowedProjectIds.length ? available.filter(project => this.config.allowedProjectIds.includes(project.id)) : available;
    const projects = job.allProjects ? allowed : job.projectIds.map(id => allowed.find(project => project.id === id));
    if (!projects.length || projects.some(project => !project)) throw new Error('One or more configured projects are inaccessible to the worker integration. No backup or cleanup was performed.');
    const onProgress = event => this.progress.set(run.id, { phase: event.phase, kind: event.kind, message: String(event.message || '').slice(0, 500), completed: event.completed, total: event.total });
    const plan = await this.scanner(api, this.config.hubId, projects, { onProgress, signal });
    const hubFolder = createHash('sha256').update(this.config.hubId).digest('hex').slice(0, 16);
    const directory = await this.directoryFactory(join(this.config.backupRoot, hubFolder, job.id), { create: true });
    const result = await this.backupRunner({ api, plan, directory, identity: { hubId: this.config.hubId, userId: `service:${this.config.serviceAccountId || this.config.clientId}`, clientId: this.config.clientId }, mode: job.mode, retention: job.retention, forceFull: job.forceFull, removeObsolete: job.removeObsolete, onProgress, signal });
    const { downloaded, unchanged, copied, removed, bytesDownloaded, bytesReused, complete, errors, warnings } = result;
    return { status: complete ? 'complete' : 'partial', message: complete ? 'Backup complete.' : 'Backup incomplete. Review the errors before relying on this run.', stats: { downloaded, unchanged, copied, removed, bytesDownloaded, bytesReused }, destination: `${hubFolder}/${job.id}/${result.destinationName}`, errors, warnings };
  }
  start() {
    this.timer = setInterval(() => this.tick().catch(() => { /* Persisted state remains available; the next tick retries. */ }), 30000);
    this.timer.unref?.();
    this.tick().catch(() => {});
  }
  async stop() {
    this.stopping = true;
    clearInterval(this.timer);
    this.activeController?.abort();
    await this.pumpPromise;
    await this.mutations;
  }
}
