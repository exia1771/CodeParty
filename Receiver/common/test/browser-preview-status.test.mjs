import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { browserPreviewStatus } from '../browser-preview.mjs';

function withFixture(fn) {
  const root = mkdtempSync(path.join(tmpdir(), 'receiver-playwright-'));
  try { return fn(root); }
  finally { rmSync(root, { recursive: true, force: true }); }
}

function fakeEngine(root, version) {
  const packageRoot = path.join(root, 'node_modules', 'playwright-core');
  mkdirSync(packageRoot, { recursive: true });
  writeFileSync(path.join(packageRoot, 'package.json'), JSON.stringify({ name: 'playwright-core', version }));
  const entry = path.join(packageRoot, 'index.js');
  writeFileSync(entry, '');
  return { resolve: () => entry };
}

test('reports a missing preview engine instead of throwing', () => {
  const status = browserPreviewStatus({ resolve() { throw new Error('missing'); } }, { expectedVersion: '1.65.1' });
  assert.equal(status.available, false);
  assert.equal(status.code, 'PLAYWRIGHT_MISSING');
  assert.match(status.reason, /1\.65\.1/);
});

test('reports a resolved pinned engine', () => withFixture(root => {
  const status = browserPreviewStatus(fakeEngine(root, '1.65.1'), { expectedVersion: '1.65.1' });
  assert.equal(status.available, true);
  assert.equal(status.code, null);
  assert.equal(status.installedVersion, '1.65.1');
  assert.ok(path.isAbsolute(status.modulePath));
}));

test('reports a version mismatch with the pinned install command', () => withFixture(root => {
  const status = browserPreviewStatus(fakeEngine(root, '1.64.0'), { expectedVersion: '1.65.1' });
  assert.equal(status.available, false);
  assert.equal(status.code, 'VERSION_MISMATCH');
  assert.match(status.reason, /1\.65\.1/);
}));

test('the default probe never throws and reflects the real install state', () => {
  const status = browserPreviewStatus();
  assert.equal(typeof status.available, 'boolean');
  assert.ok('modulePath' in status);
  assert.ok('expectedVersion' in status);
  if (status.available) assert.ok(path.isAbsolute(status.modulePath));
  else assert.equal(typeof status.reason, 'string');
});
