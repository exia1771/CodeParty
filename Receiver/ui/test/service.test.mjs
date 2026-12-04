// The real scripts/service.sh against a stand-in codex, in temporary directories: sign-in, proxy and
// the experimental confirmation. Nothing here installs a unit or touches the user's own config.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, readFile, rm, stat, symlink, writeFile } from 'node:fs/promises';
import { existsSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { runService } from '../server.mjs';
import { currentLang, isZh, msg } from '../../common/locale.mjs';
import { receiverCredentialPattern } from '../../common/receiver-credential.mjs';
import { writeSharedMcpCache, sharedExtensionId } from '../../common/shared-mcp.mjs';

// Records which proxy it saw, signs in by writing auth.json into CODEX_HOME.
const FAKE_CODEX = `#!/usr/bin/env node
const fs = require('node:fs');
const path = require('node:path');
const home = process.env.CODEX_HOME;
const auth = path.join(home, 'auth.json');
const args = process.argv.slice(2).join(' ');
fs.writeFileSync(path.join(home, 'seen-proxy'), process.env.HTTPS_PROXY ?? 'none');
if (args === '--version') { console.log('codex-cli 9.9.9'); process.exit(0); }
if (args === 'login status') {
  if (!fs.existsSync(auth)) { console.log('Not logged in'); process.exit(1); }
  console.log(fs.readFileSync(auth, 'utf8').includes('api') ? 'Logged in using an API key - sk-proj-abcdefgh1234' : 'Logged in using ChatGPT');
  process.exit(0);
}
if (args === 'login --device-auth') {
  console.log('Open \\u001b[94mhttps://auth.openai.com/codex/device\\u001b[0m and enter \\u001b[94mABCD-12345\\u001b[0m');
  fs.writeFileSync(auth, '{"mode":"chatgpt"}');
  process.exit(0);
}
if (args === 'login --with-api-key') {
  const key = fs.readFileSync(0, 'utf8').trim();
  if (!key) { console.log('No API key provided via stdin.'); process.exit(1); }
  fs.writeFileSync(auth, '{"mode":"api"}');
  process.exit(0);
}
if (args === 'logout') { fs.rmSync(auth, { force: true }); process.exit(0); }
process.exit(2);
`;

async function setup() {
  const dir = await mkdtemp(path.join(tmpdir(), 'service-sh-'));
  const codex = path.join(dir, 'codex');
  await writeFile(codex, FAKE_CODEX, { mode: 0o755 });
  const env = {
    PATH: `${path.dirname(process.execPath)}:/usr/bin:/bin`,
    HOME: dir,
    CONFIG_DIR: path.join(dir, 'config'),
    DATA_DIR: path.join(dir, 'data'),
    SERVICE_NAME: 'hh-test-codex',
    CREDENTIAL_FILE: path.join(dir, 'credential.env'),
    CODEX_BIN: codex,
    // The caller's own proxy must not leak into the sign-in.
    HTTPS_PROXY: 'http://inherited.invalid:1',
    // Signing in before install writes the configuration, which accepts the experimental note.
    ACCEPT_EXPERIMENTAL: '1',
    HARNESSHUB_LANG: currentLang(),
  };
  const sh = (args, input = '') => runService(['codex-app-server@t', ...args], input, { env, timeoutMs: 30000 });
  return { dir, env, sh, home: path.join(dir, 'data', 'codex-home') };
}

test('credential dialog and native manager accept both Hub formats and reject incomplete tokens', async t => {
  const root = await mkdtemp(path.join(tmpdir(), 'receiver-credential-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const file = path.join(root, 'receiver-credential.env');
  const env = { ...process.env, HARNESSHUB_RECEIVER_HOME: root, CREDENTIAL_FILE: file, HUB_URL: 'https://hub.invalid' };
  const tenantToken = 'hhc.' + 'a'.repeat(32) + '.' + 'b'.repeat(64);
  const routed = 'hhr_' + tenantToken;
  for (const credential of ['hhr_' + 'x'.repeat(43), routed]) {
    assert.ok(receiverCredentialPattern.test(credential));
    const result = await runService(['credential'], `  ${credential}  \n`, { env });
    assert.ok(result.ok, result.output);
    assert.ok(!result.output.includes(credential));
    const contents = await readFile(file, 'utf8');
    assert.ok(contents.includes(`HARNESSHUB_RECEIVER_CREDENTIAL=${credential}\n`));
  }
  const saved = await readFile(file, 'utf8');
  for (const credential of [tenantToken, routed.slice(0, -1), routed + '0', routed.replace('.', ' ')]) {
    assert.ok(!receiverCredentialPattern.test(credential));
    const result = await runService(['credential'], credential + '\n', { env });
    assert.ok(!result.ok);
    assert.ok(!result.output.includes(credential));
    assert.equal(await readFile(file, 'utf8'), saved);
  }
});

test('Linux DSH candidates find the executable on PATH and honor DSH_BIN', { skip: process.platform === 'win32' }, async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'dsh-candidates-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const dsh = path.join(dir, 'dsh');
  const override = path.join(dir, 'alternate dsh');
  for (const file of [dsh, override]) await writeFile(file, '#!/bin/sh\n', { mode: 0o755 });
  for (const selected of ['', override]) {
    const env = { ...process.env, PATH: dir + ':' + process.env.PATH, DSH_BIN: selected };
    const result = await runService(['dsh-acp', 'candidates'], '', { env });
    assert.ok(result.ok, result.output);
    assert.equal(result.output.split('\t')[0], selected || dsh);
  }
});

test('Codex rejects a DSH npm entry even through a codex symlink', { skip: process.platform === 'win32' }, async t => {
  const { dir, sh } = await setup();
  t.after(() => rm(dir, { recursive: true, force: true }));
  const pkg = path.join(dir, 'node_modules', '@deepseek-ai', 'dsh', 'lib');
  await mkdir(pkg, { recursive: true });
  const entry = path.join(pkg, 'bin.js');
  await writeFile(entry, '#!/bin/sh\nexit 0\n', { mode: 0o755 });
  const bin = path.join(dir, 'bin');
  await mkdir(bin);
  await symlink(entry, path.join(bin, 'codex'));
  for (const candidate of [entry, path.join(bin, 'codex'), bin]) {
    const result = await sh(['resolve-program', candidate]);
    assert.equal(result.ok, false);
    assert.match(result.output, /DeepSeek Harness.*codex-app-server/);
  }
  assert.ok((await sh(['resolve-program', path.join(dir, 'codex')])).ok);
});

test('an experimental install without the confirmation stops before anything is written', async () => {
  const { env } = await setup();
  const { ACCEPT_EXPERIMENTAL, ...unconfirmed } = env;
  const result = await runService(['codex-app-server@t', 'install'], '', { env: unconfirmed, timeoutMs: 30000 });
  assert.equal(result.ok, false);
  assert.match(result.output, isZh() ? /实验性接入/ : /experimental integration/i);
  assert.match(result.output, /--accept-experimental/);
  assert.equal(existsSync(path.join(env.CONFIG_DIR, 'config.json')), false);
});

test('settings command saves only model fields and does not invoke Harness or systemd', async () => {
  const { sh, env } = await setup();
  assert.equal((await sh(['login', 'device'])).ok, true);
  const file = path.join(env.CONFIG_DIR, 'config.json');
  const original = JSON.parse(await readFile(file, 'utf8'));
  const shown = JSON.parse((await sh(['settings', 'show'])).output);
  assert.deepEqual({ model: shown.model, reasoning_effort: shown.reasoning_effort }, { model: null, reasoning_effort: null });
  assert.match(shown.version, /^[a-f0-9]{64}$/);
  const result = await sh(['settings', 'set'], JSON.stringify({ model: 'fixed-model', reasoning_effort: 'high' }));
  assert.equal(result.ok, true, result.output);
  assert.match(result.output, isZh() ? /默认设置和价格在空闲重启后生效/ : /Defaults and prices take effect after an idle restart/);
  const saved = JSON.parse(await readFile(file, 'utf8'));
  assert.deepEqual(saved, { ...original, codex: { ...original.codex, model: 'fixed-model', reasoning_effort: 'high' } });
  assert.equal((await sh(['settings', 'set'], '{bad-json')).ok, false);
  assert.deepEqual(JSON.parse(await readFile(file, 'utf8')), saved);
});

test('registered extension secrets use stdin and private local storage, reject withdrawal and never reveal values', async () => {
  const { sh, env } = await setup();
  assert.equal((await sh(['login', 'device'])).ok, true);
  const file = path.join(env.CONFIG_DIR, 'config.json');
  const config = JSON.parse(await readFile(file, 'utf8'));
  config.extensions = [{ extension_id: 'fixed', kind: 'mcp', display_name: 'Fixed', mcp: {
    transport: 'http', url: 'https://example.invalid/mcp', bearer_token_env: 'FIXTURE_MCP_KEY' } }];
  await writeFile(file, JSON.stringify(config));
  const result = await sh(['secret', 'FIXTURE_MCP_KEY'], 'SYNTHETIC_EXTENSION_SECRET\n');
  assert.equal(result.ok, true, result.output);
  assert.equal(result.output.includes('SYNTHETIC_EXTENSION_SECRET'), false);
  const secretFile = path.join(env.CONFIG_DIR, 'custom-env.env');
  assert.equal(await readFile(secretFile, 'utf8').then(text => text.split('\n').filter(line => line && !line.startsWith('#')).join('\n')), 'FIXTURE_MCP_KEY=SYNTHETIC_EXTENSION_SECRET');
  assert.equal((await stat(secretFile)).mode & 0o777, 0o600);
  const secretMeta = JSON.parse(await readFile(path.join(env.CONFIG_DIR, 'custom-env.json'), 'utf8'));
  assert.deepEqual(secretMeta.entries, [{ name: 'FIXTURE_MCP_KEY', secret: true }]);
  assert.equal((await sh(['secret', 'UNREGISTERED_KEY'], 'SYNTHETIC_EXTENSION_SECRET\n')).ok, false);
  assert.equal((await sh(['secret', 'HARNESSHUB_TOKEN'], 'SYNTHETIC_EXTENSION_SECRET\n')).ok, false);
  config.extensions = [];
  await writeFile(file, JSON.stringify(config));
  assert.equal((await sh(['secret', 'FIXTURE_MCP_KEY'], 'SYNTHETIC_EXTENSION_SECRET\n')).ok, false);
  assert.match(await readFile(secretFile, 'utf8'), /FIXTURE_MCP_KEY=SYNTHETIC_EXTENSION_SECRET/);
});

test('Hub-shared HTTP credentials need no local MCP registration and remain private to the receiver', async () => {
  const { sh, env } = await setup();
  assert.equal((await sh(['login', 'device'])).ok, true);
  const file = path.join(env.CONFIG_DIR, 'config.json');
  const config = JSON.parse(await readFile(file, 'utf8'));
  const ids = Array.from({ length: 4 }, (_, index) => `00000000-0000-4000-8000-${String(index + 1).padStart(12, '0')}`);
  const [hubId, connectorId, mcpId, teamId] = ids;
  const { mkdir } = await import('node:fs/promises');
  await mkdir(config.state_dir, { recursive: true });
  await writeFile(path.join(env.CONFIG_DIR, 'token.env'), 'HARNESSHUB_TOKEN=SYNTHETIC_HUB_AUTH\n');
  await writeFile(path.join(config.state_dir, 'state.json'), JSON.stringify({ hubInstanceId: hubId, bindings: { fixed: { connectorId } } }));
  await writeSharedMcpCache({ stateDir: config.state_dir, hubUrl: config.hub.base_url, hubInstanceId: hubId, connectorId, configFile: file,
    sharedMcp: [{ mcp_id: mcpId, team_id: teamId, version: 1, extension_id: sharedExtensionId(mcpId, 1), display_name: 'Shared fixture',
      mcp: { transport: 'http', url: 'https://example.invalid/mcp', bearer_token_env: 'FIXTURE_SHARED_KEY', args: [], env: {}, headers_env: {} } }] });
  assert.equal(config.extensions, undefined);
  const saved = await sh(['secret', 'FIXTURE_SHARED_KEY'], 'SYNTHETIC_SHARED_SECRET\n');
  assert.equal(saved.ok, true, saved.output);
  assert.equal(saved.output.includes('SYNTHETIC_SHARED_SECRET'), false);
  assert.match(await readFile(path.join(env.CONFIG_DIR, 'custom-env.env'), 'utf8'), /FIXTURE_SHARED_KEY=SYNTHETIC_SHARED_SECRET/);
  assert.equal((await stat(path.join(env.CONFIG_DIR, 'custom-env.env'))).mode & 0o777, 0o600);
  const updated = JSON.parse(await readFile(file, 'utf8'));
  updated.hub.base_url = 'http://127.0.0.1:45618';
  await writeFile(file, JSON.stringify(updated));
  assert.equal((await sh(['secret', 'FIXTURE_SHARED_KEY'], 'SYNTHETIC_SHARED_SECRET\n')).ok, false);
});

test('settings CLI carries CAS versions and saves a full Unicode directory without invoking the Harness', async () => {
  const { sh, env } = await setup();
  assert.equal((await sh(['login', 'device'])).ok, true);
  const original = JSON.parse((await sh(['settings', 'show'])).output);
  const settings = { model: null, reasoning_effort: null, models: Array.from({ length: 32 }, (_, index) => ({
    model_id: `${String(index).padStart(2, '0')}${'模'.repeat(510)}`,
    reasoning_efforts: Array.from({ length: 16 }, (_, level) => `${String(level).padStart(2, '0')}${'级'.repeat(62)}`) })) };
  assert.ok(Buffer.byteLength(JSON.stringify(settings)) > 64 * 1024);
  const saved = await sh(['settings', 'set', original.version], JSON.stringify(settings));
  assert.equal(saved.ok, true, saved.output);
  const file = path.join(env.CONFIG_DIR, 'config.json');
  const before = await readFile(file, 'utf8');
  const stale = await sh(['settings', 'set', original.version], JSON.stringify({ model: 'stale', reasoning_effort: null, models: [] }));
  assert.equal(stale.ok, false);
  assert.match(stale.output, isZh() ? /别处更新|重新载入/ : /changed elsewhere|reload saved configuration/);
  assert.equal(await readFile(file, 'utf8'), before);
});

test('signing in before install asks for the experimental confirmation too', async () => {
  const { env } = await setup();
  const { ACCEPT_EXPERIMENTAL, ...unconfirmed } = env;
  const result = await runService(['codex-app-server@t', 'login', 'device'], '', { env: unconfirmed, timeoutMs: 30000 });
  assert.equal(result.ok, false);
  assert.match(result.output, isZh() ? /实验性接入/ : /experimental integration/i);
  assert.equal(existsSync(path.join(env.CONFIG_DIR, 'config.json')), false);
});

test('sign-in writes the configuration first, uses only the instance proxy and reports no key', async () => {
  const { sh, env, home } = await setup();
  assert.equal((await sh(['login-status'])).output, msg('signed_out\t还没有配置', 'signed_out\tNot configured'));

  const device = await sh(['login', 'device']);
  assert.equal(device.ok, true, device.output);
  assert.match(device.output, /https:\/\/auth\.openai\.com\/codex\/device/);
  assert.match(device.output, isZh() ? /未设置代理/ : /no proxy configured/i);
  assert.equal(await readFile(path.join(home, 'seen-proxy'), 'utf8'), 'none', 'the inherited proxy was dropped');

  const config = JSON.parse(await readFile(path.join(env.CONFIG_DIR, 'config.json'), 'utf8'));
  assert.equal(config.codex.executable, env.CODEX_BIN);
  assert.equal(config.codex.home, home);
  assert.match(config.experimental.note, isZh() ? /实验性/ : /experimental/i);
  assert.ok(config.experimental.accepted_at);
  assert.match(await readFile(path.join(home, 'config.toml'), 'utf8'), /cli_auth_credentials_store = "file"/);
  assert.equal((await sh(['login-status'])).output, msg('signed_in\tChatGPT 账号', 'signed_in\tChatGPT account'));

  assert.equal((await sh(['login', 'api_key'], 'sk-proj-abcdefgh1234\n')).ok, true);
  const status = (await sh(['login-status'])).output;
  assert.equal(status, 'signed_in\tAPI Key');
  assert.equal(status.includes('abcdefgh'), false);

  assert.equal((await sh(['logout'])).ok, true);
  assert.equal((await sh(['login-status'])).output.split('\t')[0], 'signed_out');
  assert.equal((await sh(['login', 'password'])).ok, false, 'only declared methods');
});

test('the proxy file is private, masked when shown, bypasses the Hub and reaches the sign-in', async () => {
  const { sh, env, home } = await setup();
  const set = await sh(['proxy', 'set'], 'http://user:secret@127.0.0.1:7890\ncorp.internal\n');
  assert.equal(set.ok, true, set.output);
  assert.equal(set.output.includes('secret'), false);
  const file = path.join(env.CONFIG_DIR, 'proxy.env');
  assert.equal((await stat(file)).mode & 0o777, 0o600);
  const text = await readFile(file, 'utf8');
  assert.match(text, /^HTTPS_PROXY=http:\/\/user:secret@127\.0\.0\.1:7890$/m);
  assert.match(text, /^NO_PROXY=127\.0\.0\.1,localhost,::1,corp\.internal$/m);
  assert.match(text, /^NODE_USE_ENV_PROXY=1$/m);
  const shown = await sh(['proxy', 'show']);
  assert.match(shown.output, /http:\/\/\*\*\*@127\.0\.0\.1:7890/);
  assert.equal(shown.output.includes('user'), false, 'the whole user-info is hidden');
  assert.equal(shown.output.includes('secret'), false);

  await sh(['login', 'device']);
  assert.equal(await readFile(path.join(home, 'seen-proxy'), 'utf8'), 'http://user:secret@127.0.0.1:7890');

  // Whitespace pasted along is dropped; anything systemd or a shell would reinterpret is refused.
  for (const bad of ['ftp://x:1', 'http://a;b:1', 'http://x:1/$(id)', 'http://"x":1', 'http://x`id`:1']) {
    assert.equal((await sh(['proxy', 'set'], `${bad}\n`)).ok, false, bad);
  }
  const token = await sh(['proxy', 'set'], 'http://tok3n@127.0.0.1:7890\n');
  assert.equal(token.ok, true);
  assert.equal(token.output.includes('tok3n'), false, 'a bare token is masked too');
  assert.equal((await sh(['proxy', 'set'], 'socks5h://127.0.0.1:1080\n')).ok, true);
  assert.doesNotMatch(await readFile(file, 'utf8'), /NODE_USE_ENV_PROXY/, 'Node only proxies http(s)');
  assert.equal((await sh(['proxy', 'clear'])).ok, true);
  assert.equal(existsSync(file), false);
});

test('describe lists the sign-in methods, the executable variable and the experimental note', async () => {
  const { env } = await setup();
  const described = await runService(['describe'], '', { env, timeoutMs: 30000 });
  const line = described.output.split('\n').find(item => item.startsWith('integration\tcodex-app-server\t'));
  const fields = line.split('\t');
  assert.equal(fields[4], 'device browser api_key');
  assert.equal(fields[5], 'CODEX_BIN');
  assert.match(fields[6], isZh() ? /实验性/ : /experimental/i);
});

test('an existing config.toml keeps its tables; the credential store line goes first', async () => {
  const { sh, env, home } = await setup();
  const { mkdir } = await import('node:fs/promises');
  await mkdir(home, { recursive: true });
  await writeFile(path.join(home, 'config.toml'), '[features]\nweb_search = true');
  assert.equal((await sh(['login', 'device'])).ok, true);
  const text = await readFile(path.join(home, 'config.toml'), 'utf8');
  assert.equal(text, 'cli_auth_credentials_store = "file"\n[features]\nweb_search = true');
  assert.ok(existsSync(path.join(env.CONFIG_DIR, 'config.json')));
});

test('saving a proxy says whether anything answers on its port', async () => {
  const { sh } = await setup();
  const net = await import('node:net');
  const server = net.createServer(socket => socket.end());
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const { port } = server.address();
  try {
    assert.match((await sh(['proxy', 'set'], `http://127.0.0.1:${port}\n`)).output, isZh() ? new RegExp(`代理 127\\.0\\.0\\.1:${port} 可以连上`) : new RegExp(`Proxy 127\\.0\\.0\\.1:${port} is reachable`));
  } finally {
    server.close();
  }
  // The same port, now closed: still saved, with a warning.
  const closed = await sh(['proxy', 'set'], `http://user:pw@127.0.0.1:${port}\n`);
  assert.equal(closed.ok, true);
  assert.match(closed.output, isZh() ? /连不上代理 127\.0\.0\.1:\d+/ : /Could not connect to proxy 127\.0\.0\.1:\d+/);
  assert.equal(closed.output.includes('pw'), false);
});

test('the generic follow and native-models commands keep CAS, never restart and fail in plain words', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'service-native-'));
  const env = {
    PATH: `${path.dirname(process.execPath)}:/usr/bin:/bin`, HOME: dir, CONFIG_DIR: path.join(dir, 'config'),
    DATA_DIR: path.join(dir, 'data'), SERVICE_NAME: 'hh-test-dsh-native', CREDENTIAL_FILE: path.join(dir, 'credential.env'), HARNESSHUB_LANG: currentLang(),
  };
  await mkdir(env.CONFIG_DIR, { recursive: true });
  const configFile = path.join(env.CONFIG_DIR, 'config.json');
  await writeFile(configFile, JSON.stringify({ hub: { base_url: 'http://127.0.0.1:5617' }, models: [{ model_id: 'kept', reasoning_efforts: [] }],
    dsh: { executable: path.join(dir, 'no-such-dsh'), home: env.DATA_DIR, api_key_env: 'DEEPSEEK_API_KEY' } }));
  const sh = (args, input = '') => runService(['dsh-acp@t', ...args], input, { env, timeoutMs: 30000 });

  const first = await sh(['follow', 'show']);
  assert.equal(first.ok, true, first.output);
  const shown = JSON.parse(first.output);
  assert.equal(shown.saved.follow, null);
  assert.equal(shown.detected.failed, true, 'a DSH that cannot be read leaves detection empty, not the command failed');
  const stale = await sh(['follow', 'set', 'b'.repeat(64)], '{"home":"/home/u/.dsh","profile":"web"}\n');
  assert.equal(stale.ok, false);
  assert.match(stale.output, isZh() ? /已在别处更新/ : /changed elsewhere/i);
  const saved = await sh(['follow', 'set', shown.saved.version], '{"home":"/home/u/.dsh","profile":"web"}\n');
  assert.equal(saved.ok, true, saved.output);
  assert.match(saved.output, isZh() ? /重启接收端后生效/ : /Restart the receiver to apply/);
  const config = JSON.parse(await readFile(configFile, 'utf8'));
  assert.deepEqual(config.native_follow, { home: '/home/u/.dsh', profile: 'web' });
  assert.equal(config.models[0].model_id, 'kept');
  const again = JSON.parse((await sh(['follow', 'show'])).output);
  assert.deepEqual(again.saved.follow, { home: '/home/u/.dsh', profile: 'web' });
  assert.equal((await sh(['follow', 'set', again.saved.version], 'null\n')).ok, true);
  assert.equal(Object.hasOwn(JSON.parse(await readFile(configFile, 'utf8')), 'native_follow'), false);

  const listed = await sh(['native-models']);
  assert.equal(listed.ok, false);
  assert.doesNotMatch(listed.output, /at .*\.mjs:\d+/, 'no stack traces reach the page');
  const unsupported = await runService(['antigravity@t', 'follow', 'show'], '', { env, timeoutMs: 30000 });
  assert.equal(unsupported.ok, false);
  assert.match(unsupported.output, isZh() ? /不支持跟随本机配置/ : /does not support following a local setup/);
});

test('WSL install starts receiver-owned and follow remains an explicit choice', async t => {
  const { dir, env } = await setup();
  env.TEST_MANAGER = fileURLToPath(new URL('../../scripts/service.sh', import.meta.url));
  env.TEST_UNITS = path.join(dir, 'units');
  env.HARNESSHUB_RECEIVER_CONSOLE_ALLOW_WORKTREE = '1';
  await mkdir(env.TEST_UNITS);
  const script = path.join(dir, 'test-system.sh');
  await writeFile(script, '#!/usr/bin/env bash\nsource "$TEST_MANAGER" help >/dev/null\nUNIT_DIR="$TEST_UNITS"\nadmin() { "$@"; }\nrun_target "$@"\n');
  const sh = (args, input = '') => runService(['codex-app-server@t', ...args], input, { env, script });
  t.after(() => rm(dir, { recursive: true, force: true }));
  const hostTools = path.join(dir, 'host-tools');
  const nativeHome = path.join(dir, '.codex');
  await Promise.all([hostTools, nativeHome].map(directory => mkdir(directory)));
  await writeFile(path.join(hostTools, 'systemctl'), '#!/bin/sh\nexit 0\n', { mode: 0o755 });
  const nativeConfig = path.join(nativeHome, 'config.toml');
  const original = 'model = "already-configured-model"\n';
  await writeFile(nativeConfig, original);
  env.PATH = `${hostTools}:${env.PATH}`;
  const legacy = path.join(dir, '.config', 'systemd', 'user', env.SERVICE_NAME + '.service');
  await mkdir(path.dirname(legacy), { recursive: true });
  await writeFile(legacy, '# Written by Code Party Receiver bin/service.sh for codex-app-server@t; reinstall instead of editing.\n');
  assert.equal((await sh(['token'], 'synthetic-local-token\n')).ok, true);
  const net = await import('node:net');
  env.UI_PORT = String(await new Promise((resolve, reject) => {
    const probe = net.createServer();
    probe.once('error', reject).listen(0, '127.0.0.1', () => {
      const { port } = probe.address();
      probe.close(() => resolve(port));
    });
  }));
  const installed = await sh(['install', '--accept-experimental']);
  assert.equal(installed.ok, true, installed.output);
  assert.equal(existsSync(legacy), false);
  assert.equal(existsSync(legacy + '.migrated'), true);
  assert.equal(existsSync(path.join(env.TEST_UNITS, env.SERVICE_NAME + '.service')), true);
  const consoleUnit = path.join(env.TEST_UNITS, 'harnesshub-receiver-console.service');
  assert.equal(existsSync(consoleUnit), true, 'install also registers the shared management console');
  assert.match(await readFile(consoleUnit, 'utf8'), /--no-open/);
  assert.match(await readFile(consoleUnit, 'utf8'), /User=\d+/);
  const file = path.join(env.CONFIG_DIR, 'config.json');
  const config = JSON.parse(await readFile(file, 'utf8'));
  assert.equal(Object.hasOwn(config, 'native_follow'), false);
  assert.notEqual(config.codex.home, nativeHome);
  assert.equal(await readFile(nativeConfig, 'utf8'), original);

  const follow = JSON.parse((await sh(['follow', 'show'])).output);
  assert.equal(follow.saved.follow, null);
  assert.equal(follow.detected.sources[0]?.home, nativeHome);
  const saved = await sh(['follow', 'set', follow.saved.version],
    JSON.stringify({ home: nativeHome, profile: null }) + '\n');
  assert.equal(saved.ok, true, saved.output);
  const followed = JSON.parse(await readFile(file, 'utf8'));
  assert.deepEqual(followed.native_follow, { home: nativeHome, profile: null });
  assert.notEqual(followed.codex.home, nativeHome);
  assert.equal((await sh(['login-status'])).output, msg('none\t跟随本机配置', 'none\tFollow native setup'));

  await writeFile(legacy, '# Written by HarnessHub-Receivers bin/service.sh for codex-app-server@other; reinstall instead of editing.\n');
  const conflict = await sh(['install', '--accept-experimental']);
  assert.equal(conflict.ok, false);
  assert.match(conflict.output, isZh() ? /旧用户目录中存在其他同名服务/ : /Another unit with the same name/);
  assert.equal(existsSync(legacy), true);

  const oldUnit = '# Written by HarnessHub-Receivers bin/service.sh for codex-app-server@t; reinstall instead of editing.\n';
  await writeFile(legacy, oldUnit);
  const reinstalled = await sh(['install', '--accept-experimental']);
  assert.equal(reinstalled.ok, true, reinstalled.output);
  assert.equal(existsSync(legacy), false);
  assert.equal(await readFile(legacy + '.migrated', 'utf8'), oldUnit);
  assert.deepEqual(JSON.parse(await readFile(file, 'utf8')).native_follow, { home: nativeHome, profile: null });
  const current = JSON.parse((await sh(['follow', 'show'])).output);
  assert.equal((await sh(['follow', 'set', current.saved.version], 'null\n')).ok, true);
  assert.equal(Object.hasOwn(JSON.parse(await readFile(file, 'utf8')), 'native_follow'), false);
});

test('antigravity sign-in supports Google OAuth and API key without requiring GEMINI_API_KEY at install', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'service-agy-'));
  const agy = path.join(dir, 'agy');
  const fakeAgy = `#!/usr/bin/env node
const fs = require('node:fs');
const path = require('node:path');
const args = process.argv.slice(2);
if (args[0] === '--version') { console.log('1.5.4'); process.exit(0); }
const geminiIdx = args.indexOf('--gemini-dir');
const appIdx = args.indexOf('--app-data-dir');
const geminiDir = geminiIdx !== -1 ? args[geminiIdx + 1] : path.join(process.env.HOME, '.gemini');
const appDir = appIdx !== -1 ? args[appIdx + 1] : 'antigravity-cli';
const tokenFile = path.join(geminiDir, appDir, 'antigravity-oauth-token');
fs.mkdirSync(path.dirname(tokenFile), { recursive: true });
fs.writeFileSync(path.join(geminiDir, 'seen-env'), JSON.stringify({
  proxy: process.env.HTTPS_PROXY ?? 'none',
  geminiKey: process.env.GEMINI_API_KEY ?? 'unset',
}));
if (args.includes('--login')) {
  console.log('Open this link in a browser to log in with Google:\\n\\n  https://accounts.google.com/o/oauth2/auth?client_id=test\\n\\nThen paste the authorization code, or the full URL of the page you land on, and press Enter:');
  const code = fs.readFileSync(0, 'utf8').trim();
  if (!code) process.exit(1);
  fs.writeFileSync(tokenFile, JSON.stringify({ access_token: 'tok-from-' + code.slice(0, 8) }), { mode: 0o600 });
  console.log('Logged in.');
  process.exit(0);
}
process.exit(2);
`;
  await writeFile(agy, fakeAgy, { mode: 0o755 });
  const env = {
    PATH: `${path.dirname(process.execPath)}:/usr/bin:/bin`,
    HOME: dir,
    CONFIG_DIR: path.join(dir, 'config'),
    DATA_DIR: path.join(dir, 'data'),
    SERVICE_NAME: 'hh-test-antigravity',
    CREDENTIAL_FILE: path.join(dir, 'credential.env'),
    ANTIGRAVITY_BIN: agy,
    HTTPS_PROXY: 'http://inherited.invalid:1',
    GEMINI_API_KEY: 'inherited-key-should-not-leak',
    ACCEPT_EXPERIMENTAL: '1',
    HARNESSHUB_LANG: currentLang(),
  };
  const sh = (args, input = '') => runService(['antigravity@t', ...args], input, { env, timeoutMs: 30000 });
  const home = path.join(dir, 'data', 'antigravity-home');

  const described = await runService(['describe'], '', { env, timeoutMs: 30000 });
  const line = described.output.split('\n').find(item => item.startsWith('integration\tantigravity\t'));
  const fields = line.split('\t');
  assert.equal(fields[3], '', 'antigravity does not require mandatory INTEGRATION_SECRETS');
  assert.equal(fields[4], 'google api_key');
  assert.equal(fields[5], 'ANTIGRAVITY_BIN');

  assert.equal((await sh(['login-status'])).output, msg('signed_out\t还没有配置', 'signed_out\tNot configured'));

  // 1. Google OAuth login via stdin redirect URL
  const google = await sh(['login', 'google'], 'https://antigravity.google/oauth-callback?code=4/0AeanTestCode&scope=openid\n');
  assert.equal(google.ok, true, google.output);
  assert.match(google.output, /https:\/\/accounts\.google\.com\/o\/oauth2\/auth/);
  const seenEnv = JSON.parse(await readFile(path.join(home, '.gemini', 'seen-env'), 'utf8'));
  assert.deepEqual(seenEnv, { proxy: 'none', geminiKey: 'unset' });
  assert.equal((await sh(['login-status'])).output, msg('signed_in\tGoogle 账号', 'signed_in\tGoogle account'));

  // 2. Switching to API key login stores GEMINI_API_KEY and clears the OAuth token
  const apiKeyLogin = await sh(['login', 'api_key'], 'AIzaSySyntheticTestKey123456\n');
  assert.equal(apiKeyLogin.ok, true, apiKeyLogin.output);
  assert.equal(apiKeyLogin.output.includes('AIzaSySyntheticTestKey123456'), false);
  const statusAfterKey = (await sh(['login-status'])).output;
  assert.equal(statusAfterKey, 'signed_in\tGemini API Key');
  assert.equal(existsSync(path.join(home, '.gemini', 'antigravity-cli', 'antigravity-oauth-token')), false);

  // 3. Switching back to Google OAuth removes GEMINI_API_KEY from secrets.env
  const googleAgain = await sh(['login', 'google'], '4/0AeanAuthCodeOnly\n');
  assert.equal(googleAgain.ok, true, googleAgain.output);
  assert.equal((await sh(['login-status'])).output, msg('signed_in\tGoogle 账号', 'signed_in\tGoogle account'));
  const envText = await readFile(path.join(env.CONFIG_DIR, 'custom-env.env'), 'utf8').catch(() => '');
  assert.doesNotMatch(envText, /^GEMINI_API_KEY=/m);
  assert.doesNotMatch(await readFile(path.join(env.CONFIG_DIR, 'secrets.env'), 'utf8').catch(() => ''), /^GEMINI_API_KEY=/m);

  // 4. Logout clears credentials and reports signed_out
  const loggedOut = await sh(['logout']);
  assert.equal(loggedOut.ok, true, loggedOut.output);
  assert.equal((await sh(['login-status'])).output, msg('signed_out\t未登录', 'signed_out\tNot signed in'));
});

test('service.sh honors explicit --lang and POSIX locale fallback', async () => {
  const { env } = await setup();
  const baseEnv = { ...env, HARNESSHUB_LANG: '', LC_ALL: '', LC_MESSAGES: '', LANGUAGE: '', LANG: 'zh_CN.UTF-8' };
  const enFlag = await runService(['--lang', 'en', 'codex-app-server', 'login-status'], '', { env: baseEnv, timeoutMs: 30000 });
  assert.equal(enFlag.output, 'signed_out\tNot configured');
  const posixEn = await runService(['codex-app-server', 'login-status'], '', { env: { ...baseEnv, LC_ALL: 'C.UTF-8' }, timeoutMs: 30000 });
  assert.equal(posixEn.output, 'signed_out\tNot configured');
  const zhFlag = await runService(['--lang=zh-CN', 'codex-app-server', 'login-status'], '', { env: { ...baseEnv, LC_ALL: 'C.UTF-8' }, timeoutMs: 30000 });
  assert.equal(zhFlag.output, 'signed_out\t还没有配置');
});

test('service.sh env show/set persists plain and secret vars, applies on launch, blocks reserved names, and cleans up on purge', async () => {
  const { dir, env } = await setup();
  const sh = (args, input = '') => runService(['codex-app-server@env', ...args], input, { env, timeoutMs: 30000 });
  // Ensure instance config exists without touching systemd.
  await writeFile(path.join(env.CONFIG_DIR, 'config.json'), JSON.stringify({
    hub: { base_url: 'http://127.0.0.1:5617', token_env: 'HARNESSHUB_TOKEN', credential_env: 'HARNESSHUB_RECEIVER_CREDENTIAL' },
    codex: { executable: path.join(dir, 'fake-codex'), home: path.join(dir, 'data', 'codex-home'), workspace: path.join(dir, 'data', 'workspace') },
    state_dir: path.join(dir, 'data', 'connector-state'),
  }) + '\n', { mode: 0o600 }).catch(async () => {
    await mkdir(env.CONFIG_DIR, { recursive: true });
    await writeFile(path.join(env.CONFIG_DIR, 'config.json'), JSON.stringify({
      hub: { base_url: 'http://127.0.0.1:5617', token_env: 'HARNESSHUB_TOKEN', credential_env: 'HARNESSHUB_RECEIVER_CREDENTIAL' },
      codex: { executable: path.join(dir, 'fake-codex'), home: path.join(dir, 'data', 'codex-home'), workspace: path.join(dir, 'data', 'workspace') },
      state_dir: path.join(dir, 'data', 'connector-state'),
    }) + '\n', { mode: 0o600 });
  });

  // 1. Initial show returns empty state and CAS version.
  const initialRes = await sh(['env', 'show']);
  assert.equal(initialRes.ok, true, initialRes.output);
  const initial = JSON.parse(initialRes.output);
  assert.deepEqual(initial.entries, []);
  assert.match(initial.version, /^[a-f0-9]{64}$/);

  // 2. Reject reserved variable without echoing secret value.
  const rejected = await sh(['env', 'set', initial.version], JSON.stringify({
    entries: [{ name: 'HARNESSHUB_TOKEN', secret: true, value: 'secret-rejected-111111' }],
  }) + '\n');
  assert.equal(rejected.ok, false);
  assert.equal(rejected.output.includes('secret-rejected-111111'), false);

  // 3. Save plain + secret vars via stdin; CLI output never echoes secret value.
  const secretValue = 'service-sh-secret-value-987654';
  const savedRes = await sh(['env', 'set', initial.version], JSON.stringify({
    entries: [
      { name: 'DO_NOT_TRACK', secret: false, value: '1' },
      { name: 'SYNTHETIC_API_HEADER', secret: true, value: secretValue },
    ],
  }) + '\n');
  assert.equal(savedRes.ok, true, savedRes.output);
  assert.equal(savedRes.output.includes(secretValue), false);

  const afterSave = JSON.parse((await sh(['env', 'show'])).output);
  assert.equal(afterSave.entries.length, 2);
  assert.equal(afterSave.entries[0].value, '1');
  assert.equal(afterSave.entries[1].secret, true);
  assert.equal(afterSave.entries[1].value, null);
  assert.equal(afterSave.entries[1].hasValue, true);

  // 4. Uninstall without --purge keeps custom-env files; uninstall --purge removes them.
  const keepUninstall = await sh(['uninstall']);
  assert.equal(keepUninstall.ok, true, keepUninstall.output);
  assert.equal(existsSync(path.join(env.CONFIG_DIR, 'custom-env.json')), true);
  assert.equal(existsSync(path.join(env.CONFIG_DIR, 'custom-env.env')), true);

  const purgeUninstall = await sh(['uninstall', '--purge']);
  assert.equal(purgeUninstall.ok, true, purgeUninstall.output);
  assert.equal(existsSync(path.join(env.CONFIG_DIR, 'custom-env.json')), false);
  assert.equal(existsSync(path.join(env.CONFIG_DIR, 'custom-env.env')), false);
});
