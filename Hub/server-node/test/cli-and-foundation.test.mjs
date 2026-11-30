import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

const rootDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const cliPath = path.join(rootDir, 'src', 'cli.mjs');

function runCli(args, envOverrides = {}) {
  return spawnSync(process.execPath, [cliPath, ...args], {
    cwd: rootDir,
    encoding: 'utf8',
    env: {
      ...process.env,
      ...envOverrides,
    },
  });
}

test('CLI handles --help in English and Chinese without creating runtime data', () => {
  const tempDir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-cli-test-'));
  try {
    const enResult = runCli(['--lang=en', '--help', '--data-dir', path.join(tempDir, 'never-created')]);
    assert.equal(enResult.status, 0);
    assert.match(enResult.stdout, /Usage: codeparty-hub-server/);
    assert.match(enResult.stdout, /S2\.1 standalone engineering foundation/);
    assert.equal(fs.existsSync(path.join(tempDir, 'never-created')), false);

    const zhResult = runCli(['--lang', 'zh-CN', '--help']);
    assert.equal(zhResult.status, 0);
    assert.match(zhResult.stdout, /用法：codeparty-hub-server/);
  } finally {
    fs.rmSync(tempDir, { recursive: true, force: true });
  }
});

test('CLI refuses --bootstrap-demo and default runtime launch cleanly at S2.1', () => {
  const tempDir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-cli-refuse-'));
  try {
    const dataDir = path.join(tempDir, 'hub-data');
    const demoResult = runCli(['--lang=en', '--bootstrap-demo', '--data-dir', dataDir]);
    assert.equal(demoResult.status, 1);
    assert.match(demoResult.stderr, /Demo data cannot be initialized/);
    assert.equal(fs.existsSync(dataDir), false);

    const launchResult = runCli(['--lang=en', '--data-dir', dataDir]);
    assert.equal(launchResult.status, 2);
    assert.match(launchResult.stderr, /S2\.1 engineering foundation stage/);
    assert.equal(fs.existsSync(path.join(dataDir, 'harnesshub.db')), false);

    const badArgResult = runCli(['--urls', '--data-dir', dataDir]);
    assert.notEqual(badArgResult.status, 0);
    assert.match(badArgResult.stderr, /A value is required for --urls/);
  } finally {
    fs.rmSync(tempDir, { recursive: true, force: true });
  }
});
