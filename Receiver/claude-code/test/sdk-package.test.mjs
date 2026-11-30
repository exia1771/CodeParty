import test from 'node:test';
import assert from 'node:assert/strict';
import { existsSync, mkdirSync, mkdtempSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { claudeSdkStatus, findInstalledPackage, resolveClaudeNative, resolveClaudeSdk } from '../src/sdk-package.mjs';

const SDK = '@anthropic-ai/claude-agent-sdk';
const NATIVE = '@anthropic-ai/claude-agent-sdk-linux-x64';

function write(root, relative, body = '') {
  const file = path.join(root, ...relative.split('/'));
  mkdirSync(path.dirname(file), { recursive: true });
  writeFileSync(file, body);
  return file;
}

function manifest(root, name, version, extra = {}) {
  return write(root, `node_modules/${name}/package.json`, JSON.stringify({ name, version, ...extra }));
}

function withFixture(fn) {
  const root = mkdtempSync(path.join(tmpdir(), 'claude-sdk-'));
  try { return fn(root); }
  finally { rmSync(root, { recursive: true, force: true }); }
}

test('resolves a hoisted SDK and its native executable', () => withFixture(root => {
  manifest(root, SDK, '0.3.319', { claudeCodeVersion: '2.1.0' });
  manifest(root, NATIVE, '0.3.319');
  const executable = write(root, `node_modules/${NATIVE}/claude`, '#!/bin/sh\n');

  const found = resolveClaudeSdk({ starts: [root] });
  assert.equal(found.root, realpathSync(path.join(root, 'node_modules', SDK)));
  assert.equal(found.version, '0.3.319');
  assert.equal(found.claudeCodeVersion, '2.1.0');

  const native = resolveClaudeNative({ starts: [root], platform: 'linux', arch: 'x64', glibc: true });
  assert.equal(native.path, realpathSync(executable));

  const status = claudeSdkStatus({ starts: [root], platform: 'linux', arch: 'x64', glibc: true, expectedVersion: '0.3.319' });
  assert.equal(status.available, true);
  assert.equal(status.code, null);
  assert.equal(status.nativeExecutable, realpathSync(executable));
}));

test('resolves a native package nested under the SDK', () => withFixture(root => {
  manifest(root, SDK, '0.3.319');
  write(root, `node_modules/${SDK}/node_modules/${NATIVE}/package.json`,
    JSON.stringify({ name: NATIVE, version: '0.3.319' }));
  const executable = write(root, `node_modules/${SDK}/node_modules/${NATIVE}/claude`, '#!/bin/sh\n');
  const native = resolveClaudeNative({ starts: [root], platform: 'linux', arch: 'x64', glibc: true });
  assert.equal(native.path, realpathSync(executable));
}));

test('reports a version mismatch as unavailable with the pinned install command', () => withFixture(root => {
  manifest(root, SDK, '0.3.318', { claudeCodeVersion: '2.0.0' });
  const status = claudeSdkStatus({ starts: [root], platform: 'linux', arch: 'x64', glibc: true, expectedVersion: '0.3.319' });
  assert.equal(status.available, false);
  assert.equal(status.code, 'VERSION_MISMATCH');
  assert.equal(status.version, '0.3.318');
  assert.match(status.reason, /0\.3\.319/);
}));

test('reports a missing SDK without throwing', () => withFixture(root => {
  const status = claudeSdkStatus({ starts: [root], platform: 'linux', arch: 'x64', glibc: true, expectedVersion: '0.3.319' });
  assert.equal(status.available, false);
  assert.equal(status.code, 'SDK_MISSING');
  assert.match(status.reason, /npm install -g/);
  assert.equal(resolveClaudeSdk({ starts: [root] }), null);
}));

test('requires the Linux native component', () => withFixture(root => {
  manifest(root, SDK, '0.3.319');
  const status = claudeSdkStatus({ starts: [root], platform: 'linux', arch: 'x64', glibc: true, expectedVersion: '0.3.319' });
  assert.equal(status.available, false);
  assert.equal(status.code, 'NATIVE_MISSING');
  assert.equal(resolveClaudeNative({ starts: [root], platform: 'win32', arch: 'x64' }), null);
}));

test('ignores a directory whose manifest belongs to another package', () => withFixture(root => {
  const wrong = path.join(root, 'node_modules', SDK);
  mkdirSync(wrong, { recursive: true });
  assert.equal(existsSync(path.join(wrong, 'package.json')), false);
  writeFileSync(path.join(wrong, 'package.json'), JSON.stringify({ name: '@anthropic-ai/other', version: '0.3.319' }));
  assert.equal(findInstalledPackage(SDK, [root]), null);
}));
