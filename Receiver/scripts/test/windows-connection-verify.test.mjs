// Windows-side verification for the connection settings and program resolution. This file is
// Windows-only because scripts/windows-service.mjs refuses to run elsewhere; invoke it with the
// Windows Node binary from the verification worktree.
import test from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { integrationsOf, manager, targetInstance } from '../windows-service-config.mjs';
import { connectionSettings } from '../../common/connection-settings.mjs';

const TOKEN = 'hhc.11111111-1111-4111-8111-111111111111.synthetic';
const NEXT_TOKEN = 'hhc.22222222-2222-4222-8222-222222222222.synthetic';

async function fixture(t) {
  const directory = await mkdtemp(path.join(tmpdir(), 'windows-connection-verify-'));
  t.after(() => rm(directory, { recursive: true, force: true }));
  const integration = (await integrationsOf()).find(item => item.name === 'codex-app-server');
  const instance = targetInstance(directory, [integration], 'codex-app-server@win');
  const program = path.join(directory, 'codex.mjs');
  await writeFile(program, '// synthetic Harness entry\n');
  await mkdir(instance.configDir, { recursive: true });
  await writeFile(instance.unitFile, '{}\n');
  const config = {
    hub: { base_url: 'https://first.invalid', token_env: 'HARNESSHUB_TOKEN', credential_env: 'HARNESSHUB_RECEIVER_CREDENTIAL' },
    codex: { executable: program, home: path.join(directory, 'home'), workspace: path.join(directory, 'work'),
      model: 'synthetic-model', reasoning_effort: 'high', sandbox: 'read-only' },
    state_dir: path.join(directory, 'state'),
    models: [{ provider: 'synthetic', model_id: 'synthetic-model' }],
  };
  await writeFile(instance.configFile, JSON.stringify(config, null, 2) + '\n');
  await writeFile(instance.tokenFile,
    `HARNESSHUB_TOKEN=old-synthetic-token\nHARNESSHUB_MANAGED_HUB_URL=https://first.invalid\n`);
  return { directory, integration, instance, program, config };
}

function managerCommand(directory, args, input = '') {
  return new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [manager, '--root', directory, ...args], {
      env: { ...process.env, HUB_URL: 'https://first.invalid' }, windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'],
    });
    let output = '';
    child.stdout.on('data', chunk => { output += chunk; });
    child.stderr.on('data', chunk => { output += chunk; });
    child.on('error', reject);
    child.on('close', code => resolve({ code, output: output.trim() }));
    child.stdin.on('error', () => {});
    child.stdin.end(input);
  });
}

test('Windows connection save keeps the same-Hub token and changes only the connection fields', { skip: process.platform !== 'win32' }, async t => {
  const f = await fixture(t);
  const first = connectionSettings(f.config, 'codex').version;
  const same = await managerCommand(f.directory, ['codex-app-server@win', 'connection', 'set', first],
    JSON.stringify({ hubUrl: 'https://first.invalid', executable: f.program }));
  assert.equal(same.code, 0, same.output);
  let config = JSON.parse(await readFile(f.instance.configFile, 'utf8'));
  let token = await readFile(f.instance.tokenFile, 'utf8');
  assert.match(token, /HARNESSHUB_TOKEN=old-synthetic-token/);
  assert.equal(config.codex.workspace, f.config.codex.workspace);
  assert.equal(config.codex.home, f.config.codex.home);
  assert.equal(config.codex.model, 'synthetic-model');
  assert.equal(config.codex.reasoning_effort, 'high');
  assert.deepEqual(config.models, f.config.models);
  assert.equal(config.state_dir, f.config.state_dir);

  const second = connectionSettings(config, 'codex').version;
  const changed = await managerCommand(f.directory, ['codex-app-server@win', 'connection', 'set', second],
    JSON.stringify({ hubUrl: 'https://second.invalid', executable: f.program, token: NEXT_TOKEN }));
  assert.equal(changed.code, 0, changed.output);
  config = JSON.parse(await readFile(f.instance.configFile, 'utf8'));
  token = await readFile(f.instance.tokenFile, 'utf8');
  assert.equal(config.hub.base_url, 'https://second.invalid');
  assert.notEqual(config.state_dir, f.config.state_dir);
  assert.match(token, new RegExp(`HARNESSHUB_TOKEN=${NEXT_TOKEN.replaceAll('.', '\\.')}`));
  assert.match(token, /HARNESSHUB_MANAGED_HUB_URL=https:\/\/second\.invalid/);
  assert.equal(config.codex.workspace, f.config.codex.workspace);
  assert.equal(config.codex.model, 'synthetic-model');

  const third = connectionSettings(config, 'codex').version;
  const before = await readFile(f.instance.configFile, 'utf8');
  const rejected = await managerCommand(f.directory, ['codex-app-server@win', 'connection', 'set', third],
    JSON.stringify({ hubUrl: 'https://third.invalid', executable: f.program }));
  assert.notEqual(rejected.code, 0);
  assert.match(rejected.output, /Token/);
  assert.equal(await readFile(f.instance.configFile, 'utf8'), before);
});

test('Windows resolve-program follows an npm shim to its declared package entry', { skip: process.platform !== 'win32' }, async t => {
  const f = await fixture(t);
  const packageDir = path.join(f.directory, 'node_modules', '@synthetic', 'codex');
  const entry = path.join(packageDir, 'cli.mjs');
  await mkdir(packageDir, { recursive: true });
  await writeFile(entry, '// package entry\n');
  await writeFile(path.join(packageDir, 'package.json'), JSON.stringify({ name: '@synthetic/codex', bin: { codex: 'cli.mjs' } }));
  const shim = path.join(f.directory, 'codex.cmd');
  await writeFile(shim, 'SET dp0=%~dp0\r\n"%_prog%" "%dp0%\\node_modules\\@synthetic\\codex\\cli.mjs" %*\r\n');

  const fromShim = await managerCommand(f.directory, ['codex-app-server', 'resolve-program', shim]);
  assert.equal(fromShim.code, 0, fromShim.output);
  assert.equal(fromShim.output.toLowerCase(), entry.toLowerCase());

  const fromDirectory = await managerCommand(f.directory, ['codex-app-server', 'resolve-program', f.directory]);
  assert.equal(fromDirectory.code, 0, fromDirectory.output);
  assert.equal(fromDirectory.output.toLowerCase(), entry.toLowerCase());

  await writeFile(shim, '@rem This is not an npm shim.\r\n');
  const unrecognized = await managerCommand(f.directory, ['codex-app-server', 'resolve-program', shim]);
  assert.notEqual(unrecognized.code, 0, unrecognized.output);
});
