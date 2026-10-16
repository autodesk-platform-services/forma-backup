import { createServer } from 'node:http';
import { pathToFileURL } from 'node:url';
import { readConfig, createOperatorVerifier, HttpError } from './auth.mjs';
import { WorkerService } from './service.mjs';

async function readBody(request) {
  if (!/^application\/json(?:\s*;|$)/i.test(request.headers['content-type'] || '')) throw new HttpError(415, 'Use application/json for job requests.');
  let length = 0;
  const chunks = [];
  for await (const chunk of request) {
    length += chunk.length;
    if (length > 65536) throw new HttpError(413, 'The request body exceeds 64 KB.');
    chunks.push(chunk);
  }
  try { return JSON.parse(Buffer.concat(chunks).toString('utf8')); }
  catch { throw new HttpError(400, 'The request body must be valid JSON.'); }
}
function reply(response, status, body) {
  response.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8', 'Cache-Control': 'no-store', 'X-Content-Type-Options': 'nosniff', 'Referrer-Policy': 'no-referrer' });
  response.end(JSON.stringify(body));
}
export function createWorkerHandler(config, service, { verifyOperator = createOperatorVerifier(config) } = {}) {
  return async (request, response) => {
    try {
      const url = new URL(request.url, 'http://worker.invalid');
      if (request.method === 'GET' && url.pathname === '/health') return reply(response, 200, { status: 'ok' });
      const origin = request.headers.origin;
      if (typeof origin !== 'string' || !config.allowedOrigins.includes(origin)) throw new HttpError(403, 'This browser origin is not allowed to control the worker.');
      response.setHeader('Access-Control-Allow-Origin', origin);
      response.setHeader('Vary', 'Origin');
      if (request.method === 'OPTIONS') {
        response.setHeader('Access-Control-Allow-Methods', 'GET, POST, PATCH, OPTIONS');
        response.setHeader('Access-Control-Allow-Headers', 'Authorization, Content-Type');
        response.setHeader('Access-Control-Max-Age', '600');
        response.writeHead(204); response.end(); return;
      }
      if (request.headers.cookie) throw new HttpError(400, 'Cookie authentication is not supported.');
      const userId = await verifyOperator(request.headers.authorization);
      const path = url.pathname;
      if (request.method === 'GET' && path === '/api/worker/status') return reply(response, 200, service.status());
      if (request.method === 'GET' && path === '/api/worker/jobs') return reply(response, 200, { jobs: service.jobs() });
      if (request.method === 'GET' && path === '/api/worker/runs') return reply(response, 200, { runs: service.runs() });
      if (request.method === 'POST' && path === '/api/worker/jobs') return reply(response, 201, { job: await service.createJob(await readBody(request), userId) });
      const match = /^\/api\/worker\/jobs\/([0-9a-f-]{36})(\/run)?$/i.exec(path);
      if (match && request.method === 'PATCH' && !match[2]) return reply(response, 200, { job: await service.patchJob(match[1], await readBody(request)) });
      if (match && request.method === 'POST' && match[2]) {
        // The manual-run body is deliberately empty; options come from the stored job.
        const input = await readBody(request);
        if (!input || typeof input !== 'object' || Array.isArray(input) || Object.keys(input).length) throw new HttpError(400, 'Manual runs use the stored job settings; send an empty JSON object.');
        return reply(response, 202, { run: await service.runJob(match[1], userId) });
      }
      throw new HttpError(404, 'Worker endpoint not found.');
    } catch (error) {
      reply(response, error instanceof HttpError ? error.status : 500, { error: error instanceof HttpError ? error.message : 'The worker could not complete this request. Check its configuration and storage permissions.' });
    }
  };
}
export function createWorkerServer(config, service, options) {
  return createServer(createWorkerHandler(config, service, options));
}
export async function startWorker(config = readConfig()) {
  const service = await WorkerService.create(config);
  const server = createWorkerServer(config, service);
  server.requestTimeout = 30000;
  server.headersTimeout = 15000;
  await new Promise((resolve, reject) => { server.once('error', reject); server.listen(config.port, config.host, resolve); });
  service.start();
  console.info(`Forma Backup worker listening on port ${config.port}.`);
  for (const signal of ['SIGINT', 'SIGTERM']) process.once(signal, () => {
    server.close();
    service.stop().then(() => process.exit(0)).catch(() => process.exit(1));
  });
  return { service, server };
}
if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  startWorker().catch(error => { console.error(`Forma Backup worker could not start: ${error.message}`); process.exitCode = 1; });
}
