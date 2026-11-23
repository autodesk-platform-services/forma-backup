import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, readdirSync, existsSync } from 'node:fs';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const root = new URL('../', import.meta.url);
const read = path => readFileSync(new URL(path, root), 'utf8');

test('repository-root configuration publishes only the static synthetic demo', () => {
  const config = JSON.parse(read('vercel.json'));
  const pkg = JSON.parse(read('package.json'));
  assert.equal(config.framework, null);
  assert.equal(config.outputDirectory, 'demo/dist');
  assert.equal(config.buildCommand, 'npm run build');
  assert.equal(config.functions, undefined);
  assert.equal(config.rewrites, undefined);
  assert.equal(config.env, undefined);
  assert.equal(config.build?.env, undefined);
  assert.equal(pkg.scripts.build, 'node demo/scripts/build.mjs');
  assert.deepEqual(pkg.dependencies ?? {}, {});
  assert.equal(existsSync(new URL('api/', root)), false);
});

test('build ignores service credentials and emits an anonymous, network-blocked artifact', () => {
  const canary = 'DEMO_BUILD_SECRET_CANARY_MUST_NOT_SHIP';
  execFileSync(process.execPath, [fileURLToPath(new URL('demo/scripts/build.mjs', root))], {
    env: { ...process.env, APS_CLIENT_ID: canary, APS_CLIENT_SECRET: canary, FORMA_BACKUP_CLIENT_SECRET: canary, SSA_PRIVATE_KEY: canary }
  });
  assert.deepEqual(readdirSync(new URL('demo/dist/', root)), ['index.html']);
  const html = read('demo/dist/index.html');
  assert.equal(html.includes(canary), false);
  assert.equal(html, read('demo/index.html'));
  assert.match(html, /No Autodesk account needed/);
  assert.match(html, /Synthetic sandbox/);
  assert.match(html, /connect-src 'none'/);
  assert.doesNotMatch(html, /\bid=["']sign-in["']/);
  assert.doesNotMatch(html, /\bfetch\s*\(|XMLHttpRequest|WebSocket|EventSource|sendBeacon/);
});
