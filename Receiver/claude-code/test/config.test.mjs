import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { loadConfig } from '../src/config.mjs';
import { CLAUDE_HARNESS } from '../src/harness.mjs';

async function configFile(claude, extra = {}) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'claude-config-'));
  const file = path.join(dir, 'config.json');
  await writeFile(file, JSON.stringify({ hub: { base_url: 'http://127.0.0.1:5617', token_env: 'HH_T', credential_env: 'HH_C' },
    claude: { home: path.join(dir, 'home'), workspace: path.join(dir, 'ws'), ...claude }, ...extra }));
  return { file, dir };
}

test('a minimal configuration uses the bundled binary, a dedicated home and scrubs the Hub variables', async () => {
  const { file, dir } = await configFile({});
  const config = await loadConfig(file, { HOME: os.homedir(), HH_T: 'token-value' });
  assert.equal(config.harness, CLAUDE_HARNESS);
  assert.equal(config.hub.mode, 'token');
  assert.deepEqual(config.claude, { executable: null, home: path.join(dir, 'home'), workspace: path.join(dir, 'ws'),
    model: null, reasoningEffort: null, sandboxAutoAllow: false, workspaceApprovalMode: 'auto',
    windows: null, attachmentReadRoots: [], scrubEnv: ['HH_T', 'HH_C'] });
  assert.equal(config.stateDir, path.join(dir, 'home', 'connector-state'));
  assert.ok(!JSON.stringify(config.claude).includes('token-value'));
});

test('discovery mode, and a missing Hub credential exits as AUTH_MISSING', async () => {
  const { file } = await configFile({});
  assert.equal((await loadConfig(file, { HOME: os.homedir(), HH_C: 'hhr_x' })).hub.mode, 'discovery');
  await assert.rejects(loadConfig(file, { HOME: os.homedir() }), { code: 'AUTH_MISSING' });
});

test('native sandbox auto-allow is an explicit boolean opt-in', async () => {
  const environment = { HOME: os.homedir(), HH_T: 't' };
  const { file } = await configFile({ sandbox_auto_allow: true });
  assert.equal((await loadConfig(file, environment)).claude.sandboxAutoAllow, true);
  for (const value of [null, 'true', 1, {}, []]) {
    const bad = await configFile({ sandbox_auto_allow: value });
    await assert.rejects(loadConfig(bad.file, environment), { code: 'CONFIG_INVALID' });
  }
});

test('workspace approval configuration defaults to auto and keeps legacy values readable', async () => {
  const environment = { HOME: os.homedir(), HH_T: 't' };
  const manual = await configFile({ workspace_approval_mode: 'acceptEdits' });
  assert.equal((await loadConfig(manual.file, environment)).claude.workspaceApprovalMode, 'acceptEdits');
  for (const value of ['bypassPermissions', 'default', '', false, {}, null]) {
    const bad = await configFile({ workspace_approval_mode: value });
    await assert.rejects(loadConfig(bad.file, environment), { code: 'CONFIG_INVALID' });
  }
});

test('the user\'s own Claude Code configuration, Windows binaries, the default alias and unknown fields are refused', async () => {
  const environment = { HOME: os.homedir(), HH_T: 't' };
  for (const claude of [{ home: path.join(os.homedir(), '.claude') }, { executable: '/mnt/c/Users/me/claude.exe' },
    { executable: 'claude' }, { model: 'default' }, { sandbox: 'none' }]) {
    const { file } = await configFile(claude);
    await assert.rejects(loadConfig(file, environment), { code: 'CONFIG_INVALID' }, JSON.stringify(claude));
  }
  const { file } = await configFile({}, { codex: {} });
  await assert.rejects(loadConfig(file, environment), { code: 'CONFIG_INVALID' });
});

test('attachment_read_roots is normalized, de-duplicated and must be absolute', async () => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'claude-roots-'));
  const { file } = await configFile({}, { attachment_read_roots: [path.join(root, 'extra'), path.join(root, 'extra')] });
  const config = await loadConfig(file, { HOME: os.homedir(), HH_T: 't' });
  assert.deepEqual(config.claude.attachmentReadRoots, [path.join(root, 'extra')]);
  const bad = await configFile({}, { attachment_read_roots: ['relative/root'] });
  await assert.rejects(loadConfig(bad.file, { HOME: os.homedir(), HH_T: 't' }), { code: 'CONFIG_INVALID' });
});

test('following a Claude profile leaves receiver state private and defers model settings to Claude', async t => {
  const home = await mkdtemp(path.join(os.tmpdir(), 'claude-local-profile-'));
  t.after(() => rm(home, { recursive: true, force: true }));
  const nativeFollow = { home, profile: null };
  await writeFile(path.join(home, 'settings.json'), JSON.stringify({ env: { ANTHROPIC_AUTH_TOKEN: 'synthetic-native-credential' } }));
  const { file, dir } = await configFile({ model: 'sonnet', reasoning_effort: 'high' }, { native_follow: nativeFollow });
  t.after(() => rm(dir, { recursive: true, force: true }));
  const environment = { HOME: os.homedir(), HH_T: 'test-token' };
  const config = await loadConfig(file, environment);
  assert.equal(config.claude.followedHome, home);
  assert.equal(config.claude.home, path.join(dir, 'home'));
  assert.equal(config.stateDir, path.join(dir, 'home', 'connector-state'));
  assert.equal(config.claude.model, null);
  assert.equal(config.claude.reasoningEffort, null);
  assert.equal(JSON.stringify(config).includes('synthetic-native-credential'), false);

  const nested = await configFile({}, { native_follow: nativeFollow, state_dir: path.join(home, 'receiver-state') });
  t.after(() => rm(nested.dir, { recursive: true, force: true }));
  await assert.rejects(loadConfig(nested.file, environment), { code: 'CONFIG_INVALID' });
});
