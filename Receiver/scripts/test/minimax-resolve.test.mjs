import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createRuntimeController } from '../runtime-control.mjs';
import { initializeInstanceConfig, resolveSharedPaths, targetInstance } from '../runtime-config.mjs';
import { candidates as windowsCandidates, resolveExecutable as windowsResolve } from '../windows-service-config.mjs';

async function officialFixture(root) {
  const install = path.join(root, '.minimax-code');
  const packageRoot = path.join(install, 'releases', '0.8.2', 'lib', 'node_modules', '@minimax-ai', 'code');
  await mkdir(packageRoot, { recursive: true });
  await mkdir(path.join(install, 'bin'), { recursive: true });
  await writeFile(path.join(packageRoot, 'package.json'), JSON.stringify({ name: '@minimax-ai/code', bin: { mcode: 'cli.js' } }));
  await writeFile(path.join(packageRoot, 'cli.js'), 'console.log("0.8.2")\n');
  await writeFile(path.join(install, 'current'), '0.8.2\n');
  await writeFile(path.join(install, 'bin', 'mcode'), '#!/bin/sh\n', { mode: 0o700 });
  return { install, cli: path.join(packageRoot, 'cli.js') };
}

test('install and modify-program entries accept the official install directory', async t => {
  const root = await mkdtemp(path.join(tmpdir(), 'hh-mcode-resolve-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const { install, cli } = await officialFixture(root);
  const shared = resolveSharedPaths(process.env, { root: path.join(root, 'receiver') });
  const instance = targetInstance(shared, 'minimax-code@resolve');
  const { config } = await initializeInstanceConfig(shared, instance, {
    hubUrl: 'http://127.0.0.1:1', bin: install, env: { ...process.env, PATH: '' }, lang: 'en',
  });
  assert.equal(config.minimax.executable, cli);

  const ctrl = createRuntimeController({ shared, env: { ...process.env, PATH: '' } });
  assert.equal(await ctrl.resolveProgram('minimax-code', install), cli);
  assert.equal(await ctrl.resolveProgram('minimax-code', path.join(install, 'bin', 'mcode')), cli);
});

test('Windows manager never accepts an unresolved configured path as validated', async t => {
  const root = await mkdtemp(path.join(tmpdir(), 'hh-mcode-win-resolve-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const { install, cli } = await officialFixture(root);

  // An absent Codex desktop executable used to pass through the provider fallback.
  await assert.rejects(
    () => windowsResolve({ name: 'codex-app-server', program: 'codex', section: 'codex' }, path.join(root, 'missing', 'codex.exe')),
    error => error.code === 'CONFIG_INVALID',
  );

  // An empty installation directory must not invent a launcher candidate.
  const empty = path.join(root, 'empty-minimax');
  await mkdir(empty, { recursive: true });
  await assert.rejects(
    () => windowsResolve({ name: 'minimax-code', program: 'mcode', section: 'minimax' }, empty),
    error => error.code === 'CONFIG_INVALID',
  );
  const env = { PATH: '', USERPROFILE: path.join(root, 'user'), MCODE_INSTALL_DIR: empty };
  assert.deepEqual(await windowsCandidates({ name: 'minimax-code', program: 'mcode', section: 'minimax' }, env), []);

  // A real official launcher still resolves through the provider.
  assert.equal(await windowsResolve({ name: 'minimax-code', program: 'mcode', section: 'minimax' }, path.join(install, 'bin', 'mcode')), cli);
});
