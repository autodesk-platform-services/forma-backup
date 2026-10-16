import test from 'node:test';
import assert from 'node:assert/strict';
import { cp, mkdtemp, readFile, readdir, realpath, rm, stat } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { dirname, join, relative, resolve, sep } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';

const execFileAsync = promisify(execFile);
const source = fileURLToPath(new URL('../', import.meta.url));
const PUBLIC = {
  APS_CLIENT_ID: 'public-test-client-12345678',
  APS_CALLBACK_URL: 'https://forma-backup.example/callback',
  BACKUP_WORKER_URL: 'https://backup-worker.example:8443',
};
const SECRET_CANARY = 'BUILD_TEST_SECRET_CANARY_MUST_NEVER_BE_PUBLISHED_42';

async function fixture(t) {
  const temp = await mkdtemp(join(await realpath(tmpdir()), 'forma-web-build-'));
  const root = join(temp, 'web');
  t.after(() => rm(temp, { recursive: true, force: true }));
  // Only web is copied; worker credentials and repository-local configuration
  // never enter the fixture. Each test owns its build output.
  await cp(source, root, { recursive: true, filter: path => !relative(source, path).split(sep).some(part => ['dist', 'node_modules', '.env', '.env.local'].includes(part)) });
  return {
    root,
    dist: join(root, 'dist'),
    async build(overrides = {}) {
      return execFileAsync(process.execPath, [join(root, 'scripts', 'build.mjs')], {
        cwd: root,
        env: { ...process.env, ...PUBLIC, APS_CLIENT_SECRET: SECRET_CANARY, SSA_PRIVATE_KEY: SECRET_CANARY, SSA_PRIVATE_KEY_FILE: SECRET_CANARY, APS_ACCESS_TOKEN: SECRET_CANARY, APS_REFRESH_TOKEN: SECRET_CANARY, ...overrides },
        timeout: 15000,
      });
    },
  };
}
async function outputFiles(directory) {
  const result = [];
  for (const entry of await readdir(directory, { withFileTypes: true })) {
    const path = join(directory, entry.name);
    if (entry.isDirectory()) result.push(...await outputFiles(path));
    else result.push(path);
  }
  return result;
}

test('production build resolves HTML assets and every relative module import', async t => {
  const { dist, build } = await fixture(t);
  await build();
  const html = await readFile(join(dist, 'index.html'), 'utf8');
  assert.equal(html.includes('<!--APP_CSP-->'), false);
  assert.match(html, /Content-Security-Policy/);
  const moduleScripts = [...html.matchAll(/<script\b[^>]*>/g)];
  assert.ok(moduleScripts.length >= 1);
  for (const [script] of moduleScripts) {
    assert.match(script, /type="module"/);
    assert.match(script, /src="\.\//);
  }
  for (const [, asset] of html.matchAll(/(?:src|href)="(\.\/[^"#?]+)"/g)) {
    assert.equal((await stat(resolve(dist, asset))).isFile(), true, `HTML asset exists: ${asset}`);
  }
  for (const file of (await outputFiles(dist)).filter(path => path.endsWith('.mjs'))) {
    const code = await readFile(file, 'utf8');
    for (const [, specifier] of code.matchAll(/(?:from\s*|import\s*)['"](\.[^'"]+)['"]/g)) {
      const imported = resolve(dirname(file), specifier);
      assert.equal(imported.startsWith(`${dist}${sep}`), true, `Module import stays in dist: ${specifier}`);
      assert.equal((await stat(imported)).isFile(), true, `Module import resolves: ${specifier}`);
    }
  }
});

test('only public client, callback and worker configuration is exported; secret canaries never ship', async t => {
  const { dist, build } = await fixture(t);
  await build();
  const { default: config } = await import(pathToFileURL(join(dist, 'config.mjs')).href);
  assert.deepEqual(config, { clientId: PUBLIC.APS_CLIENT_ID, callbackUrl: PUBLIC.APS_CALLBACK_URL, workerUrl: PUBLIC.BACKUP_WORKER_URL });
  assert.deepEqual(Object.keys(config).sort(), ['callbackUrl', 'clientId', 'workerUrl']);
  assert.equal(Object.isFrozen(config), true);
  for (const file of await outputFiles(dist)) assert.equal((await readFile(file, 'utf8')).includes(SECRET_CANARY), false, `No secret canary in ${relative(dist, file)}`);
});

test('worker CSP permits its exact origin and sequential rebuild clears removed public settings', async t => {
  const { dist, build } = await fixture(t);
  await build({ BACKUP_WORKER_URL: `${PUBLIC.BACKUP_WORKER_URL}/` });
  const html = await readFile(join(dist, 'index.html'), 'utf8');
  const csp = /Content-Security-Policy" content="([^"]+)"/.exec(html)?.[1];
  assert.ok(csp);
  const connect = /(?:^|;)\s*connect-src ([^;]+)/.exec(csp)?.[1].split(/\s+/);
  assert.ok(connect.includes(PUBLIC.BACKUP_WORKER_URL));
  assert.equal(connect.includes('https://*.example'), false);
  assert.equal(connect.includes('*'), false);
  assert.equal(csp.includes("'unsafe-inline'"), false);
  await build({ APS_CLIENT_ID: '', APS_CALLBACK_URL: '', BACKUP_WORKER_URL: '' });
  const rebuiltHtml = await readFile(join(dist, 'index.html'), 'utf8');
  assert.equal(rebuiltHtml.includes(PUBLIC.BACKUP_WORKER_URL), false);
  const { default: config } = await import(`${pathToFileURL(join(dist, 'config.mjs')).href}?rebuilt=1`);
  assert.deepEqual(config, { clientId: '', callbackUrl: '', workerUrl: '' });
});

test('unsafe callback and worker URLs fail the production build', async t => {
  const { build } = await fixture(t);
  const invalid = [
    'javascript:alert(1)',
    'http://untrusted.example/callback',
    'https://username:password@backup.example/',
    'https://backup.example/?token=private',
    'https://backup.example/#fragment',
  ];
  for (const name of ['APS_CALLBACK_URL', 'BACKUP_WORKER_URL']) {
    for (const value of invalid) await assert.rejects(build({ [name]: value }), error => error.code === 1 && error.stderr.includes(name), `${name} rejects ${value}`);
  }
  await assert.rejects(build({ APS_CLIENT_ID: '<script>unsafe</script>' }), error => error.code === 1 && error.stderr.includes('APS_CLIENT_ID'));
});

test('local HTTP development callback and worker endpoints remain supported', async t => {
  const { dist, build } = await fixture(t);
  await build({ APS_CALLBACK_URL: 'http://localhost:4173/', BACKUP_WORKER_URL: 'http://127.0.0.1:8080/' });
  const { default: config } = await import(pathToFileURL(join(dist, 'config.mjs')).href);
  assert.equal(config.callbackUrl, 'http://localhost:4173/');
  assert.equal(config.workerUrl, 'http://127.0.0.1:8080');
});
