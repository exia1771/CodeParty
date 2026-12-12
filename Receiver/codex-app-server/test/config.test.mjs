import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { mkdir, mkdtemp, readFile, rm, symlink, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { promisify } from 'node:util';
import { fileURLToPath } from 'node:url';
import { desktopExecutable, isWindowsExecutable, loadConfig } from '../src/config.mjs';

const run = promisify(execFile);
const TOKEN = { HARNESSHUB_TOKEN: 'synthetic-token' };
async function fixture(t, change = () => {}) {
  const dir = await mkdtemp(path.join(tmpdir(), 'codex-config-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const raw = { hub: { base_url: 'http://127.0.0.1:5617/' }, codex: { executable: process.execPath, home: path.join(dir, 'home'), workspace: path.join(dir, 'workspace') } };
  change(raw, dir);
  const file = path.join(dir, 'config.json');
  await writeFile(file, JSON.stringify(raw));
  return { dir, raw, file };
}

test('token mode uses safe defaults and does not require or inspect a model API key', async t => {
  const { file, dir } = await fixture(t);
  const config = await loadConfig(file, TOKEN);
  assert.equal(config.hub.mode, 'token');
  assert.equal(config.hub.token, TOKEN.HARNESSHUB_TOKEN);
  assert.equal(config.hub.credential, null);
  assert.equal(config.hub.baseUrl, 'http://127.0.0.1:5617');
  assert.deepEqual(config.codex, { executable: process.execPath, home: path.join(dir, 'home'), workspace: path.join(dir, 'workspace'), model: null, reasoningEffort: null, sandbox: 'read-only', approvalPolicy: 'on-request', windows: null, multiAgent: true, concurrentReasoningSummaries: false, attachmentReadRoots: [] });
  assert.equal(config.experimental, null);
  assert.equal(config.stateDir, path.join(dir, 'home', 'connector-state'));
  assert.equal(config.poll.promptTimeoutMs, null);
});

test('legacy prompt_timeout_ms is accepted but cannot impose an execution deadline', async t => {
  const { file } = await fixture(t, raw => { raw.poll = { prompt_timeout_ms: 1 }; });
  assert.equal((await loadConfig(file, TOKEN)).poll.promptTimeoutMs, null);
});

test('following chooses the native home and startup defaults while keeping receiver state and permissions private', async t => {
  const { file, dir, raw } = await fixture(t, (value, directory) => {
    value.native_follow = { home: path.join(directory, 'existing-codex'), profile: null };
    Object.assign(value.codex, { model: 'old-receiver-model', reasoning_effort: 'high', default_speed: 'fast' });
  });
  const profile = raw.native_follow.home;
  await mkdir(profile);
  const toml = path.join(profile, 'config.toml');
  await writeFile(toml, 'model = "configured-native-model"\n');
  const followed = await loadConfig(file, TOKEN);
  assert.equal(followed.codex.home, profile);
  assert.equal(followed.codex.followNative, true);
  assert.equal(followed.codex.model, null);
  assert.equal(followed.codex.reasoningEffort, null);
  assert.equal(followed.codex.defaultSpeed, undefined);
  assert.equal(followed.codex.sandbox, 'read-only');
  assert.equal(followed.codex.approvalPolicy, 'on-request');
  assert.equal(followed.stateDir, path.join(dir, 'home', 'connector-state'));
  assert.equal(await readFile(toml, 'utf8'), 'model = "configured-native-model"\n');

  await writeFile(file, JSON.stringify({ ...raw, native_follow: null }));
  const independent = await loadConfig(file, TOKEN);
  assert.equal(independent.stateDir, followed.stateDir);
  assert.equal(independent.codex.home, raw.codex.home);
  assert.equal(independent.codex.model, 'old-receiver-model');
  assert.equal(independent.codex.defaultSpeed, 'fast');
});

test('an unreadable or receiver-owned followed configuration does not silently fall back', async t => {
  const { file, raw, dir } = await fixture(t);
  await mkdir(raw.codex.home);
  for (const home of [path.join(dir, 'missing'), raw.codex.home]) {
    await writeFile(file, JSON.stringify({ ...raw, native_follow: { home, profile: null } }));
    await assert.rejects(loadConfig(file, TOKEN), { code: 'CONFIG_INVALID' });
  }
});

test('native adapter detects an existing Codex profile by files without reading its credential', async t => {
  const { file, dir } = await fixture(t);
  const profile = path.join(dir, 'external-profile');
  await mkdir(profile);
  await writeFile(path.join(profile, 'auth.json'), 'synthetic-profile-credential\n');
  const entry = fileURLToPath(new URL('../src/native-cli.mjs', import.meta.url));
  const response = await run(process.execPath, [entry, 'detect', file], { env: { ...process.env, CODEX_HOME: profile }, windowsHide: true });
  assert.ok(!response.stdout.includes('synthetic-profile-credential'));
  assert.deepEqual(JSON.parse(response.stdout), {
    sources: [{ home: profile, profile: null, label: profile, providers: [], credentials: 'unknown' }],
  });
});

test('Codex activates only an explicit default speed and retains import-only compatibility', async t => {
  const { file } = await fixture(t, raw => {
    raw.codex.service_tier = 'fast';
    raw.codex.model_speeds = [{ model_id: 'fixed-model', service_tiers: ['fast'], default_service_tier: null }];
    raw.models = [{ model_id: 'fixed-model', reasoning_efforts: ['high'] }];
  });
  const imported = await loadConfig(file, TOKEN);
  assert.deepEqual(imported.models, [{ model_id: 'fixed-model', reasoning_efforts: ['high'] }]);
  assert.equal(imported.codex.defaultSpeed, undefined);
  const selected = await fixture(t, raw => { raw.codex.default_speed = 'ultrafast'; });
  assert.equal((await loadConfig(selected.file, TOKEN)).codex.defaultSpeed, 'ultrafast');
  const malformed = await fixture(t, raw => { raw.codex.default_speed = ['fast']; });
  await assert.rejects(loadConfig(malformed.file, TOKEN), { code: 'CONFIG_INVALID' });
});

test('Codex loads explicit context limits and accepts null for native defaults', async t => {
  const { file, raw } = await fixture(t, value => {
    value.codex.context_window_tokens = 872_000;
    value.codex.auto_compact_token_limit = 750_000;
  });
  const configured = await loadConfig(file, TOKEN);
  assert.equal(configured.codex.contextWindowTokens, 872_000);
  assert.equal(configured.codex.autoCompactTokenLimit, 750_000);
  raw.codex.context_window_tokens = null;
  raw.codex.auto_compact_token_limit = null;
  await writeFile(file, JSON.stringify(raw));
  const inherited = await loadConfig(file, TOKEN);
  assert.equal(inherited.codex.contextWindowTokens, undefined);
  assert.equal(inherited.codex.autoCompactTokenLimit, undefined);
  raw.codex.auto_compact_token_limit = '750000';
  await writeFile(file, JSON.stringify(raw));
  await assert.rejects(loadConfig(file, TOKEN), { code: 'CONFIG_INVALID' });
});

test('token wins over discovery credential', async t => {
  const { file } = await fixture(t);
  const config = await loadConfig(file, { ...TOKEN, HARNESSHUB_RECEIVER_CREDENTIAL: 'synthetic-credential' });
  assert.equal(config.hub.mode, 'token');
  assert.equal(config.hub.credential, null);
});

test('named credentials select discovery mode and normalize the suggested name', async t => {
  const { file } = await fixture(t, raw => { raw.hub = { ...raw.hub, token_env: null, credential_env: 'TEST_CREDENTIAL', suggested_name: '  Codex Friend  ' }; });
  const config = await loadConfig(file, { TEST_CREDENTIAL: 'synthetic-credential' });
  assert.equal(config.hub.mode, 'discovery');
  assert.equal(config.hub.credential, 'synthetic-credential');
  assert.equal(config.hub.suggestedName, 'Codex Friend');
});

test('missing Hub credentials report AUTH_MISSING', async t => {
  const { file } = await fixture(t);
  await assert.rejects(() => loadConfig(file, {}), { code: 'AUTH_MISSING' });
});

for (const [name, change] of [
  ['plaintext Hub token', raw => { raw.hub.token = 'synthetic-secret'; }],
  ['plaintext model key', raw => { raw.codex.api_key = 'synthetic-secret'; }],
  ['extra environment', raw => { raw.codex.extra_env = { API_KEY: 'synthetic-secret' }; }],
  ['URL password', raw => { raw.hub.base_url = 'https://user:synthetic-secret@example.invalid'; }],
  ['URL query', raw => { raw.hub.base_url += '?token=synthetic-secret'; }],
  ['non HTTP URL', raw => { raw.hub.base_url = 'file:///tmp'; }],
  ['bad environment name', raw => { raw.hub.token_env = 'synthetic-secret!'; }],
  ['relative executable', raw => { raw.codex.executable = 'codex'; }],
  ['relative home', raw => { raw.codex.home = 'home'; }],
  ['missing workspace', raw => { delete raw.codex.workspace; }],
  ['write sandbox', raw => { raw.codex.sandbox = 'workspace-write'; }],
  ['unrestricted sandbox', raw => { raw.codex.sandbox = 'danger-full-access'; }],
  ['auto approval policy', raw => { raw.codex.approval_policy = 'never'; }],
  ['invalid polling', raw => { raw.poll = { inbox_ms: 0 }; }],
  ['empty backoff', raw => { raw.poll = { backoff_ms: [] }; }],
  ['invalid name', raw => { raw.hub.suggested_name = 'x'.repeat(65); }],
  ['empty reasoning effort', raw => { raw.codex.reasoning_effort = ''; }],
  ['non-text reasoning effort', raw => { raw.codex.reasoning_effort = 3; }],
  ['long reasoning effort', raw => { raw.codex.reasoning_effort = 'x'.repeat(65); }],
  ['control characters in reasoning effort', raw => { raw.codex.reasoning_effort = 'high\n'; }],
  ['non-boolean multi_agent', raw => { raw.codex.multi_agent = 'yes'; }],
  ['non-boolean concurrent summaries', raw => { raw.codex.concurrent_reasoning_summaries = 'false'; }],
]) {
  test(`rejects ${name} before checking auth and never reflects configuration values`, async t => {
    const { file } = await fixture(t, change);
    await assert.rejects(() => loadConfig(file, {}), error => error.code === 'CONFIG_INVALID' && !error.message.includes('synthetic-secret'));
  });
}

test('Codex concurrent summaries are opt-in per receiver', async t => {
  const { file } = await fixture(t, raw => { raw.codex.concurrent_reasoning_summaries = true; });
  assert.equal((await loadConfig(file, TOKEN)).codex.concurrentReasoningSummaries, true);
});

test('codex.multi_agent defaults on and can be turned off (user 2026-11-07: [features] multi_agent = true)', async t => {
  assert.equal((await loadConfig((await fixture(t)).file, TOKEN)).codex.multiAgent, true);
  const off = await fixture(t, raw => { raw.codex.multi_agent = false; });
  assert.equal((await loadConfig(off.file, TOKEN)).codex.multiAgent, false);
});

test('model and reasoning effort normalize separately; null inherits native defaults', async t => {
  const configured = await fixture(t, raw => { raw.codex.model = ' synthetic-model '; raw.codex.reasoning_effort = ' future-native-effort '; });
  const config = await loadConfig(configured.file, TOKEN);
  assert.equal(config.codex.model, 'synthetic-model');
  assert.equal(config.codex.reasoningEffort, 'future-native-effort', 'model-specific choices are checked against the native catalog');
  const inherited = await fixture(t, raw => { raw.codex.reasoning_effort = null; });
  assert.equal((await loadConfig(inherited.file, TOKEN)).codex.reasoningEffort, null);
});

test('the default Codex home is refused instead of attaching existing user auth', async t => {
  const { file, dir } = await fixture(t, (raw, dir) => { raw.codex.home = path.join(dir, '.codex'); });
  await assert.rejects(() => loadConfig(file, { ...TOKEN, HOME: dir, USERPROFILE: dir }), { code: 'CONFIG_INVALID' });
});

test('an inherited custom CODEX_HOME is also refused', async t => {
  const { file, raw } = await fixture(t);
  await assert.rejects(() => loadConfig(file, { ...TOKEN, CODEX_HOME: raw.codex.home }), { code: 'CONFIG_INVALID' });
});

test('a symlink or junction to the existing Codex home cannot bypass isolation', async t => {
  const { file, dir, raw } = await fixture(t);
  const existingHome = path.join(dir, 'existing-home');
  await mkdir(existingHome);
  await symlink(existingHome, raw.codex.home, process.platform === 'win32' ? 'junction' : 'dir');
  await assert.rejects(() => loadConfig(file, { ...TOKEN, CODEX_HOME: existingHome }), { code: 'CONFIG_INVALID' });
});

test('malformed JSON errors contain no source text', async t => {
  const { file } = await fixture(t);
  await writeFile(file, '{"secret":"synthetic-secret" invalid');
  await assert.rejects(() => loadConfig(file, {}), error => error.code === 'CONFIG_INVALID' && !error.message.includes('synthetic-secret'));
});

test('CLI exits 5 with a coded diagnostic and keeps malformed source private', async t => {
  const { file } = await fixture(t);
  await writeFile(file, '{"secret":"synthetic-secret" invalid');
  await assert.rejects(() => run(process.execPath, [fileURLToPath(new URL('../src/connector-cli.mjs', import.meta.url)), '--config', file], { windowsHide: true }), error => {
    assert.equal(error.code, 5);
    assert.equal(error.stdout, '');
    assert.equal(error.stderr.includes('synthetic-secret'), false);
    assert.equal(JSON.parse(error.stderr).code, 'CONFIG_INVALID');
    return true;
  });
});

test('CLI missing Hub credentials exits 3 without trying Codex login', async t => {
  const { file } = await fixture(t, raw => { raw.hub.token_env = 'SYNTHETIC_UNSET_TOKEN'; raw.hub.credential_env = 'SYNTHETIC_UNSET_CREDENTIAL'; });
  await assert.rejects(() => run(process.execPath, [fileURLToPath(new URL('../src/connector-cli.mjs', import.meta.url)), '--config', file], { windowsHide: true }), error => {
    assert.equal(error.code, 3);
    assert.equal(JSON.parse(error.stderr).code, 'AUTH_MISSING');
    return true;
  });
});

// A systemd user service has no WSL_* variables: WSL is detected from the kernel instead.
const WSL = { ...TOKEN };
const WINDOWS_EXE = '/mnt/c/Users/someone/AppData/Local/OpenAI/Codex/bin/abc123/codex.exe';

test('a Windows codex.exe under WSL gets Windows paths for its dedicated home and workspace', { skip: process.platform !== 'linux' }, async t => {
  const { file } = await fixture(t, raw => {
    raw.codex = { executable: WINDOWS_EXE, home: '/mnt/d/HarnessHub/codex-win/codex-home', workspace: '/mnt/d/HarnessHub/codex-win/workspace' };
  });
  const config = await loadConfig(file, WSL, { wsl: true });
  assert.deepEqual(config.codex.windows, { home: 'D:\\HarnessHub\\codex-win\\codex-home', workspace: 'D:\\HarnessHub\\codex-win\\workspace' });
  assert.equal(isWindowsExecutable(WINDOWS_EXE, false), false, 'outside WSL a .exe is not translated');
  // Outside WSL a codex.exe would run untranslated against the user's own home: refuse it.
  await assert.rejects(() => loadConfig(file, WSL, { wsl: false }), error => error.code === 'CONFIG_INVALID' && /only runs under WSL/.test(error.message));
});

test('a Windows codex.exe needs its home on a Windows drive and never the desktop app home', { skip: process.platform !== 'linux' }, async t => {
  const onLinux = await fixture(t, raw => { raw.codex.executable = WINDOWS_EXE; raw.codex.workspace = '/mnt/d/w'; });
  await assert.rejects(() => loadConfig(onLinux.file, WSL, { wsl: true }), error => error.code === 'CONFIG_INVALID' && /Windows drive/.test(error.message));
  const desktop = await fixture(t, raw => { raw.codex = { executable: WINDOWS_EXE, home: '/mnt/c/Users/someone/.codex', workspace: '/mnt/d/w' }; });
  await assert.rejects(() => loadConfig(desktop.file, WSL, { wsl: true }), error => error.code === 'CONFIG_INVALID' && /dedicated/.test(error.message));
});

test('an experimental note in the configuration is accepted and returned', async t => {
  const { file } = await fixture(t, raw => { raw.experimental = { note: 'app-server is experimental', accepted_at: '2026-10-24T00:00:00Z' }; });
  const config = await loadConfig(file, TOKEN);
  assert.deepEqual(config.experimental, { note: 'app-server is experimental', acceptedAt: '2026-10-24T00:00:00Z' });
  const bad = await fixture(t, raw => { raw.experimental = { note: 'x', extra: true }; });
  await assert.rejects(() => loadConfig(bad.file, TOKEN), { code: 'CONFIG_INVALID' });
});

test('a desktop build directory removed by an update falls back to the newest build next to it', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'codex-desktop-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const bin = path.join(dir, 'OpenAI', 'Codex', 'bin');
  for (const [name, age] of [['old111', 2000], ['new222', 0]]) {
    await mkdir(path.join(bin, name), { recursive: true });
    await writeFile(path.join(bin, name, 'codex.exe'), '');
    const when = new Date(Date.now() - age * 1000);
    const { utimes } = await import('node:fs/promises');
    await utimes(path.join(bin, name, 'codex.exe'), when, when);
  }
  assert.deepEqual(await desktopExecutable(path.join(bin, 'old111', 'codex.exe')), { executable: path.join(bin, 'old111', 'codex.exe'), moved: false });
  assert.deepEqual(await desktopExecutable(path.join(bin, 'gone333', 'codex.exe')), { executable: path.join(bin, 'new222', 'codex.exe'), moved: true });
  assert.deepEqual(await desktopExecutable('/usr/local/bin/missing-codex'), { executable: '/usr/local/bin/missing-codex', moved: false });
});

test('WSL is recognised without WSL_* variables, as under a systemd user service', async () => {
  const { detectWsl } = await import('../src/config.mjs');
  const { existsSync } = await import('node:fs');
  const os = await import('node:os');
  const kernelSaysWsl = existsSync('/proc/sys/fs/binfmt_misc/WSLInterop') || /microsoft/i.test(os.release());
  assert.equal(detectWsl({}), process.platform === 'linux' && kernelSaysWsl);
  if (process.platform === 'linux') assert.equal(detectWsl({ WSL_INTEROP: '/run/WSL/1_interop' }), true);
});


test('Codex loads per-model prices independently from allowed model choices and rejects malformed prices', async t => {
  const price = { model_id: 'synthetic-priced-model', currency: 'USD', input_per_million: '1.250000', output_per_million: '2', cache_read_per_million: '0', cache_write_per_million: null };
  const { file } = await fixture(t, raw => { raw.prices = [price]; });
  const config = await loadConfig(file, TOKEN);
  assert.deepEqual(config.models, []);
  assert.deepEqual(config.prices, [{ ...price, input_per_million: '1.25' }]);
  const invalid = await fixture(t, raw => { raw.prices = [{ ...price, output_per_million: 'synthetic-private' }]; });
  await assert.rejects(loadConfig(invalid.file, TOKEN), error => error.code === 'CONFIG_INVALID' && !error.message.includes('synthetic-private'));
});

test('attachment_read_roots is normalized for the Codex runtime and relative roots are refused', async t => {
  const { file, dir } = await fixture(t, (raw, root) => { raw.attachment_read_roots = [path.join(root, 'extra'), path.join(root, 'extra')]; });
  assert.deepEqual((await loadConfig(file, TOKEN)).codex.attachmentReadRoots, [path.join(dir, 'extra')]);
  const bad = await fixture(t, raw => { raw.attachment_read_roots = ['relative/root']; });
  await assert.rejects(loadConfig(bad.file, TOKEN), { code: 'CONFIG_INVALID' });
});
