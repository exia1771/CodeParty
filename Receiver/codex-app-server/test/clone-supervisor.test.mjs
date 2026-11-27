import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm, unlink, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { loadConfig } from '../src/config.mjs';
import { CODEX_HARNESS } from '../src/connector.mjs';

test('Codex plans an independent clone from the current connector and its selected native profile', async t => {
  const directory = await mkdtemp(path.join(tmpdir(), 'hh-codex-clone-'));
  t.after(() => rm(directory, { recursive: true, force: true }));
  const selectedHome = path.join(directory, 'followed-home');
  const stateDir = path.join(directory, 'receiver-state');
  const configFile = path.join(directory, 'receiver.json');
  await mkdir(selectedHome);
  await writeFile(path.join(selectedHome, 'auth.json'), '{}');
  await writeFile(path.join(selectedHome, 'config.toml'), '');
  await mkdir(path.join(selectedHome, 'sessions'));
  await writeFile(path.join(selectedHome, 'history.jsonl'), '');
  await writeFile(configFile, JSON.stringify({
    hub: {
      base_url: 'http://127.0.0.1:5617', token_env: 'CUSTOM_HUB_BEARER', credential_env: 'CUSTOM_DISCOVERY_CREDENTIAL',
    },
    codex: { executable: process.execPath, home: path.join(directory, 'dedicated-home'), workspace: directory },
    native_follow: { home: selectedHome, profile: null },
    state_dir: stateDir,
  }));

  const discoveryCredential = 'synthetic-discovery-only';
  const sourceToken = 'synthetic-active-connector';
  const instanceId = '6cbdbce8-c387-42ad-a282-37310697e71a';
  const config = await loadConfig(configFile, { CUSTOM_DISCOVERY_CREDENTIAL: discoveryCredential });
  assert.equal(config.hub.mode, 'discovery');
  assert.equal(await CODEX_HARNESS.createCloneSupervisor({ config, instanceId }), null);
  config.hub.token = sourceToken;

  const supervisor = await CODEX_HARNESS.createCloneSupervisor({ config, instanceId });
  assert.ok(supervisor.token === sourceToken);
  assert.deepEqual(supervisor.config.hub, {
    base_url: 'http://127.0.0.1:5617', token_env: 'CUSTOM_HUB_BEARER', credential_env: 'CUSTOM_DISCOVERY_CREDENTIAL',
  });
  assert.equal(supervisor.config.source_receiver_instance_id, instanceId);
  assert.equal(supervisor.config.state_dir, path.join(stateDir, 'clone-supervisor'));
  const launch = supervisor.config.launch;
  assert.equal(launch.command, process.execPath);
  assert.deepEqual(launch.args, [fileURLToPath(new URL('../src/connector-cli.mjs', import.meta.url)), '--config', '{config}']);
  assert.equal(launch.config_template, configFile);
  assert.equal(launch.copy_home_from, selectedHome);
  assert.deepEqual(launch.copy_home_files, ['auth.json', 'config.toml']);
  assert.deepEqual(launch.passthrough_env, ['HTTP_PROXY', 'HTTPS_PROXY', 'ALL_PROXY', 'NO_PROXY',
    'http_proxy', 'https_proxy', 'all_proxy', 'no_proxy', 'NODE_USE_ENV_PROXY',
    'HARNESSHUB_MEMORY_STATE_DIR', 'XDG_STATE_HOME', 'LOCALAPPDATA']);
  const serialized = JSON.stringify(supervisor.config);
  assert.ok(!serialized.includes(sourceToken) && !serialized.includes(discoveryCredential));

  await unlink(path.join(selectedHome, 'auth.json'));
  await unlink(path.join(selectedHome, 'config.toml'));
  await mkdir(path.join(selectedHome, 'config.toml'));
  const withoutLoginFiles = await CODEX_HARNESS.createCloneSupervisor({ config, instanceId });
  assert.deepEqual(withoutLoginFiles.config.launch.copy_home_files, []);
});
