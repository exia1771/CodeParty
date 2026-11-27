// Independent verification for the Hub connection settings: the page API, the WSL manager wiring
// and the shared save helper. The implementation lives in scripts/service.sh, ui/server.mjs and
// common/connection-settings*.mjs; this file only adds tests and fixtures.
import test from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { chmod, mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { request as httpRequest } from 'node:http';
import { fileURLToPath } from 'node:url';
import { createActions, createServer, runService } from '../server.mjs';
import { accessToken, connectionSettings, validateConnectionUpdate } from '../../common/connection-settings.mjs';

const repo = fileURLToPath(new URL('../..', import.meta.url));
const cliPath = path.join(repo, 'common', 'connection-settings-cli.mjs');
const servicePath = path.join(repo, 'scripts', 'service.sh');
const TOKEN = 'hhc.11111111-1111-4111-8111-111111111111.synthetic';
const NEXT_TOKEN = 'hhc.22222222-2222-4222-8222-222222222222.synthetic';

const DESCRIBE = [
  'hub\thttps://first.invalid',
  'credential\t/tmp/verify-credential.env',
  'systemd\tyes',
  'integration\tcodex-app-server\tSynthetic Codex receiver\t\tdevice api_key\tCODEX_BIN\t\t',
  'target\tcodex-app-server@win\tharnesshub-codex-app-server-win\t/tmp/verify-config\t/tmp/verify-data\t/tmp/verify.service',
  '',
].join('\n');

async function temp(t) {
  const directory = await mkdtemp(path.join(tmpdir(), 'connection-verify-'));
  t.after(() => rm(directory, { recursive: true, force: true }));
  return directory;
}

function apiRecorder() {
  const calls = [];
  const run = async (args, input = '', options = {}) => {
    calls.push({ args, input, env: options.env ?? {} });
    if (args[0] === 'describe') return { ok: true, code: 0, output: DESCRIBE };
    if (args[1] === 'candidates') return { ok: true, code: 0, output: '' };
    if (args[1] === 'resolve-program') return { ok: true, code: 0, output: 'C:\\Tools\\codex.exe' };
    return { ok: true, code: 0, output: '完成。' };
  };
  return { calls, actions: createActions({ env: {}, run }) };
}

test('token validation accepts the new hhc. style and rejects unsafe values', () => {
  assert.equal(accessToken(` ${TOKEN} `), TOKEN);
  assert.throws(() => accessToken('bad token'), /Token/);
  assert.throws(() => accessToken('line\nbreak'), /Token/);
});

test('connection validation requires a token only when the Hub address changes', () => {
  const config = {
    hub: { base_url: 'https://first.invalid', token_env: 'HARNESSHUB_TOKEN' },
    codex: { executable: '/opt/codex', workspace: '/work', model: 'synthetic-model' },
  };
  const version = connectionSettings(config, 'codex').version;

  assert.equal(validateConnectionUpdate(config, 'codex', version, {
    hubUrl: 'https://first.invalid', executable: '/opt/codex' }).token, null);
  assert.throws(() => validateConnectionUpdate(config, 'codex', version, {
    hubUrl: 'https://second.invalid', executable: '/opt/codex' }), /Token/);
  assert.equal(validateConnectionUpdate(config, 'codex', version, {
    hubUrl: 'https://second.invalid', executable: '/opt/codex', token: TOKEN }).token, TOKEN);
  assert.throws(() => validateConnectionUpdate(config, 'codex', version, {
    hubUrl: 'https://second.invalid?x=1', executable: '/opt/codex', token: TOKEN }), /Hub/);
  assert.throws(() => validateConnectionUpdate(config, 'codex', version, {
    hubUrl: 'https://user:pass@second.invalid', executable: '/opt/codex', token: TOKEN }), /Hub/);
});

test('the page connection action calls connection set with the exact stdin JSON', async () => {
  const { calls, actions } = apiRecorder();
  const version = 'a'.repeat(64);
  const result = await actions.connection({
    target: 'codex-app-server@win', expectedVersion: version,
    hubUrl: 'https://second.invalid', executable: 'C:\\Tools\\codex.exe', token: TOKEN,
  });
  assert.equal(result.ok, true);
  const call = calls.find(item => item.args[0] === 'codex-app-server@win' && item.args[1] === 'connection');
  assert.deepEqual(call.args, ['codex-app-server@win', 'connection', 'set', version]);
  assert.deepEqual(JSON.parse(call.input), {
    hubUrl: 'https://second.invalid', executable: 'C:\\Tools\\codex.exe', token: TOKEN,
  });

  await assert.rejects(actions.connection({ target: 'codex-app-server@win', expectedVersion: 'stale',
    hubUrl: 'https://second.invalid', executable: 'C:\\Tools\\codex.exe', token: TOKEN }), { status: 400 });
  await assert.rejects(actions.connection({ target: 'codex-app-server@missing', expectedVersion: version,
    hubUrl: 'https://second.invalid', executable: 'C:\\Tools\\codex.exe', token: TOKEN }), { status: 400 });
});

test('POST /api/connection reaches the handler with the page token', async t => {
  const { calls, actions } = apiRecorder();
  const { server, token } = createServer({ port: 0, actions, state: async () => ({}) });
  await new Promise((resolve, reject) => { server.once('error', reject); server.listen(0, '127.0.0.1', resolve); });
  t.after(() => new Promise(resolve => server.close(resolve)));
  const port = server.address().port;
  const version = 'b'.repeat(64);
  const body = JSON.stringify({ target: 'codex-app-server@win', expectedVersion: version,
    hubUrl: 'https://second.invalid', executable: 'C:\\Tools\\codex.exe', token: TOKEN });
  const answer = await new Promise((resolve, reject) => {
    const request = httpRequest({ host: '127.0.0.1', port, path: '/api/connection', method: 'POST',
      headers: { Host: '127.0.0.1:0', 'X-UI-Token': token, 'Content-Type': 'application/json',
        'Content-Length': Buffer.byteLength(body) } }, response => {
      let text = '';
      response.on('data', chunk => { text += chunk; });
      response.on('end', () => resolve({ status: response.statusCode, body: text }));
    });
    request.on('error', reject);
    request.end(body);
  });
  assert.equal(answer.status, 200, answer.body);
  assert.equal(JSON.parse(answer.body).ok, true);
  const call = calls.find(item => item.args[0] === 'codex-app-server@win' && item.args[1] === 'connection');
  assert.deepEqual(call.args, ['codex-app-server@win', 'connection', 'set', version]);
});

test('new-instance install carries the Hub address, resolved program and token to both steps', async () => {
  const { calls, actions } = apiRecorder();
  const result = await actions.install({
    integration: 'codex-app-server', instance: 'win', hubUrl: 'https://second.invalid',
    bin: 'C:\\Tools', token: TOKEN,
  });
  assert.equal(result.ok, true);
  const resolve = calls.find(item => item.args[0] === 'codex-app-server' && item.args[1] === 'resolve-program');
  assert.deepEqual(resolve.args, ['codex-app-server', 'resolve-program', 'C:\\Tools']);
  const token = calls.find(item => item.args[0] === 'codex-app-server@win' && item.args[1] === 'token');
  const install = calls.find(item => item.args[0] === 'codex-app-server@win' && item.args[1] === 'install');
  assert.equal(token.input, TOKEN + '\n');
  assert.equal(install.input, '');
  for (const call of [token, install]) {
    assert.equal(call.env.HUB_URL, 'https://second.invalid');
    assert.equal(call.env.CODEX_BIN, 'C:\\Tools\\codex.exe');
  }
  assert.equal(calls.some(item => item.args[1] === 'restart'), false,
    'installing a new target should not restart an older instance');

  await assert.rejects(actions.install({ integration: 'codex-app-server', instance: 'other',
    hubUrl: 'https://third.invalid', bin: 'C:\\Tools' }), { status: 400 });
});

test('the WSL connection command preserves credentials for the same Hub and replaces them for a new Hub', { skip: process.platform === 'win32' }, async t => {
  const directory = await temp(t);
  const fixture = await connectionFixture(directory);
  const expected = connectionSettings(fixture.config, 'codex').version;

  const same = await runService(['codex-app-server@verify', 'connection', 'set', expected],
    JSON.stringify({ hubUrl: 'https://first.invalid', executable: fixture.programDirectory }),
    { env: fixture.env, script: fixture.script, timeoutMs: 30000 });
  assert.equal(same.ok, true, same.output);
  let config = JSON.parse(await readFile(fixture.configFile, 'utf8'));
  let token = await readFile(fixture.tokenFile, 'utf8');
  assert.equal(config.codex.executable, fixture.program);
  assert.match(token, /HARNESSHUB_TOKEN=old-synthetic-token/);
  assert.equal(config.codex.workspace, fixture.config.codex.workspace);
  assert.equal(config.codex.model, 'synthetic-model');
  assert.deepEqual(config.models, fixture.config.models);

  const changedVersion = connectionSettings(config, 'codex').version;
  const changed = await runService(['codex-app-server@verify', 'connection', 'set', changedVersion],
    JSON.stringify({ hubUrl: 'https://second.invalid', executable: fixture.programDirectory, token: NEXT_TOKEN }),
    { env: fixture.env, script: fixture.script, timeoutMs: 30000 });
  assert.equal(changed.ok, true, changed.output);
  config = JSON.parse(await readFile(fixture.configFile, 'utf8'));
  token = await readFile(fixture.tokenFile, 'utf8');
  assert.equal(config.hub.base_url, 'https://second.invalid');
  assert.notEqual(config.state_dir, fixture.config.state_dir);
  assert.match(token, new RegExp(`HARNESSHUB_TOKEN=${NEXT_TOKEN.replaceAll('.', '\\.')}`));
  assert.match(token, /HARNESSHUB_MANAGED_HUB_URL=https:\/\/second\.invalid/);
  assert.equal(config.codex.workspace, fixture.config.codex.workspace);
  assert.equal(config.codex.model, 'synthetic-model');
  assert.deepEqual(config.models, fixture.config.models);

  const before = await readFile(fixture.configFile, 'utf8');
  const rejectedVersion = connectionSettings(config, 'codex').version;
  const rejected = await runService(['codex-app-server@verify', 'connection', 'set', rejectedVersion],
    JSON.stringify({ hubUrl: 'https://third.invalid', executable: fixture.programDirectory }),
    { env: fixture.env, script: fixture.script, timeoutMs: 30000 });
  assert.equal(rejected.ok, false);
  assert.match(rejected.output, /Token/);
  assert.equal(await readFile(fixture.configFile, 'utf8'), before);
});

test('saving the same Hub attaches the managed address to a legacy token file', { skip: process.platform === 'win32' }, async t => {
  const directory = await temp(t);
  const fixture = await connectionFixture(directory);
  await writeFile(fixture.tokenFile, 'HARNESSHUB_TOKEN=old-synthetic-token\n', { mode: 0o600 });
  const version = connectionSettings(fixture.config, 'codex').version;

  const result = await runService(['codex-app-server@verify', 'connection', 'set', version],
    JSON.stringify({ hubUrl: 'https://first.invalid', executable: fixture.program }),
    { env: fixture.env, script: fixture.script, timeoutMs: 30000 });
  assert.equal(result.ok, true, result.output);
  const token = await readFile(fixture.tokenFile, 'utf8');
  assert.match(token, /HARNESSHUB_MANAGED_HUB_URL=https:\/\/first\.invalid(?:\n|$)/,
    'a retained legacy token needs the current Hub scope before the receiver can use it');
});

test('same Hub address with a trailing slash keeps the credential scope valid', { skip: process.platform === 'win32' }, async t => {
  const directory = await temp(t);
  const fixture = await connectionFixture(directory);
  const legacy = { ...fixture.config, hub: { ...fixture.config.hub, base_url: 'https://first.invalid/' } };
  await writeFile(fixture.configFile, JSON.stringify(legacy, null, 2) + '\n');
  await writeFile(fixture.tokenFile,
    'HARNESSHUB_TOKEN=old-synthetic-token\nHARNESSHUB_MANAGED_HUB_URL=https://first.invalid/\n', { mode: 0o600 });
  const version = connectionSettings(legacy, 'codex').version;

  const result = await runService(['codex-app-server@verify', 'connection', 'set', version],
    JSON.stringify({ hubUrl: 'https://first.invalid', executable: fixture.program }),
    { env: fixture.env, script: fixture.script, timeoutMs: 30000 });
  assert.equal(result.ok, true, result.output);
  const token = await readFile(fixture.tokenFile, 'utf8');
  assert.match(token, /HARNESSHUB_MANAGED_HUB_URL=https:\/\/first\.invalid(?:\n|$)/,
    'the retained credential must be rescoped to the normalized Hub address');
});

async function connectionFixture(directory) {
  const programDirectory = path.join(directory, 'programs');
  const program = path.join(programDirectory, 'codex');
  await mkdir(programDirectory, { recursive: true });
  await writeFile(program, '#!/bin/sh\nexit 0\n', { mode: 0o755 });
  await chmod(program, 0o755);
  const configFile = path.join(directory, 'config', 'config.json');
  const tokenFile = path.join(directory, 'config', 'token.env');
  await mkdir(path.dirname(configFile), { recursive: true });
  const config = {
    hub: { base_url: 'https://first.invalid', token_env: 'HARNESSHUB_TOKEN', credential_env: 'HARNESSHUB_RECEIVER_CREDENTIAL' },
    codex: { executable: program, home: path.join(directory, 'home'), workspace: path.join(directory, 'work'),
      model: 'synthetic-model', reasoning_effort: 'high', sandbox: 'read-only' },
    state_dir: path.join(directory, 'state'),
    models: [{ provider: 'synthetic', model_id: 'synthetic-model' }],
  };
  await writeFile(configFile, JSON.stringify(config, null, 2) + '\n');
  await writeFile(tokenFile, 'HARNESSHUB_TOKEN=old-synthetic-token\nHARNESSHUB_MANAGED_HUB_URL=https://first.invalid\n', { mode: 0o600 });
  const unitFile = path.join(directory, 'units', 'harnesshub-codex-app-server-verify.service');
  await mkdir(path.dirname(unitFile), { recursive: true });
  await writeFile(unitFile, '# Code Party Receiver uid=' + process.getuid() + ' target=codex-app-server@verify\n');
  const script = path.join(directory, 'unit-fixture.sh');
  await writeFile(script, '#!/usr/bin/env bash\nsource "$TEST_MANAGER" help >/dev/null\nUNIT_DIR="$TEST_UNITS"\nrun_target "$@"\n');
  const env = {
    HOME: path.join(directory, 'home'),
    CONFIG_DIR: path.dirname(configFile),
    DATA_DIR: path.join(directory, 'data'),
    SERVICE_NAME: 'harnesshub-codex-app-server-verify',
    RUNTIME_BIN: process.execPath,
    CODEX_BIN: program,
    HUB_URL: 'https://first.invalid',
    TEST_MANAGER: servicePath, TEST_UNITS: path.dirname(unitFile),
  };
  return { directory, programDirectory, program, config, configFile, tokenFile, env, script };
}
