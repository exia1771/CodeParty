import { test } from 'node:test';
import assert from 'node:assert/strict';
import { chmod, mkdir, mkdtemp, readFile, rm, stat, symlink, utimes, writeFile } from 'node:fs/promises';
import { execFile, execFileSync } from 'node:child_process';
import { PassThrough } from 'node:stream';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { loadConfig, configSummary, validateMinimaxHome } from '../src/config.mjs';
import { MINIMAX_HARNESS } from '../src/harness.mjs';
import { buildMcodeEnv, ensureIsolatedHome, validateSafeMinimaxHome } from '../src/native/environment.mjs';
import {
  MINIMAX_LOGIN_METHODS,
  clearApiKeyConfigYaml,
  clearIsolatedAuth,
  confirmMinimaxLogin,
  hasGlobalMinimaxApiKey,
  minimaxApiKeyEnvName,
  minimaxApplyApiKeyAuth,
  minimaxLoginArgs,
  minimaxLoginFiles,
  minimaxLoginFilesSnapshot,
  minimaxLoginStatus,
  minimaxLogout,
  minimaxLogoutArgs,
  readMinimaxAuthState,
  resolveActiveOAuthRegion,
  runSignInCli,
  verifyAuthReady,
  writeEnvRefConfigYaml,
} from '../src/native/sign-in.mjs';
import { CHANNEL_INSTRUCTIONS, NativeRuntime } from '../src/native/runtime.mjs';
import { runNativeModelsCli } from '../src/native-cli.mjs';
import { FakeMinimaxPeer } from './fake-peer.mjs';

function validConfig(home, stateDir, extra = {}) {
  return {
    hub: { base_url: 'https://127.0.0.1:7443', token_env: 'HUB_TEST_TOKEN', ...extra.hub },
    minimax: {
      executable: 'mcode',
      home,
      workspace: path.join(path.dirname(home), 'workspace'),
      api_key_env: 'MINIMAX_API_KEY',
      ...extra.minimax,
    },
    state_dir: stateDir,
    models: [],
    prices: [],
    poll: { inbox_ms: 2000, discovery_ms: 10000, backoff_ms: [1000, 2000] },
  };
}

test('loadConfig validates isolated home and keeps secrets out of summary', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-cfg-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const dedicatedHome = path.join(dir, 'isolated-home');
  const file = path.join(dir, 'config.json');
  await writeFile(file, JSON.stringify(validConfig(dedicatedHome, path.join(dir, 'state'))));

  const env = { HOME: path.join(dir, 'user-home'), HUB_TEST_TOKEN: 'secret-token-xyz', MINIMAX_API_KEY: 'sk-minimax-secret' };
  const cfg = await loadConfig(file, env);
  assert.equal(cfg.hub.mode, 'token');
  assert.equal(cfg.minimax.home, dedicatedHome);
  assert.equal(cfg.minimax.apiKeyEnv, 'MINIMAX_API_KEY');
  assert.equal(cfg.minimax.contextWindowTokens, 1_000_000);

  const prev = process.env.MINIMAX_API_KEY;
  process.env.MINIMAX_API_KEY = 'sk-minimax-secret';
  try {
    const summary = JSON.stringify(configSummary(cfg));
    assert.equal(summary.includes('sk-minimax-secret'), false);
    assert.equal(summary.includes('secret-token-xyz'), false);
  } finally {
    if (prev === undefined) delete process.env.MINIMAX_API_KEY;
    else process.env.MINIMAX_API_KEY = prev;
  }
});

test('validateMinimaxHome rejects user home, ~/.minimax*, ~/.mavis*, and inherited MINIMAX/MAVIS env dirs', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-home-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const userHome = path.join(dir, 'alice');
  const baseEnv = { HOME: userHome, USERPROFILE: userHome };

  for (const bad of [
    userHome,
    path.join(userHome, '.minimax'),
    path.join(userHome, '.minimax-dev'),
    path.join(userHome, '.mavis'),
    path.join(userHome, '.mavis-cn'),
  ]) {
    assert.throws(() => validateMinimaxHome(bad, baseEnv), err => err.code === 'MINIMAX_HOME_UNSAFE');
  }

  assert.throws(
    () => validateMinimaxHome(path.join(dir, 'shared-mavis/sub'), { ...baseEnv, MAVIS_DATA_DIR: path.join(dir, 'shared-mavis') }),
    err => err.code === 'MINIMAX_HOME_UNSAFE',
  );
  assert.throws(
    () => validateMinimaxHome(path.join(dir, 'shared-mm/sub'), { ...baseEnv, MINIMAX_DATA_DIR: path.join(dir, 'shared-mm') }),
    err => err.code === 'MINIMAX_HOME_UNSAFE',
  );
});

test('loadConfig rejects missing credentials and relative executable paths', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-badcfg-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const file = path.join(dir, 'config.json');
  await writeFile(file, JSON.stringify(validConfig(path.join(dir, 'home'), path.join(dir, 'state'))));

  await assert.rejects(
    loadConfig(file, { HOME: dir }),
    err => err.code === 'AUTH_MISSING',
  );

  await writeFile(file, JSON.stringify(validConfig(path.join(dir, 'home'), path.join(dir, 'state'), {
    minimax: { executable: './relative/mcode' },
  })));
  await assert.rejects(
    loadConfig(file, { HOME: dir, HUB_TEST_TOKEN: 'tok' }),
    err => err.code === 'CONFIG_INVALID',
  );
});

test('buildMcodeEnv isolates directories, clears MAVIS vars, disables telemetry, and forwards only configured apiKeyEnv', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-env-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const isolated = await ensureIsolatedHome(path.join(dir, 'mm-home'));
  assert.equal(isolated, path.resolve(dir, 'mm-home'));

  const env = buildMcodeEnv({
    home: isolated,
    region: 'global',
    apiKeyEnv: 'CUSTOM_MINIMAX_KEY',
    baseEnv: {
      PATH: '/usr/bin',
      HOME: '/home/realuser',
      MAVIS_DATA_DIR: '/home/realuser/.mavis',
      MCODE_PROVIDER_API_KEY: 'must-be-cleared',
      MINIMAX_API_KEY: 'ambient-user-key-ignored',
      CUSTOM_MINIMAX_KEY: 'instance-key-123',
    },
  });

  assert.equal(env.MINIMAX_DATA_DIR, isolated);
  assert.equal(env.HOME, isolated);
  assert.equal(env.USERPROFILE, isolated);
  assert.equal(env.MAVIS_DATA_DIR, undefined);
  assert.equal(env.MCODE_PROVIDER_API_KEY, undefined);
  assert.equal(env.MCODE_DISABLE_TELEMETRY, '1');
  assert.equal(env.DO_NOT_TRACK, '1');
  assert.equal(env.MAVIS_REGION, 'en');
  assert.equal(env.MINIMAX_API_KEY, 'instance-key-123');
});

test('mcode uses the receiver-private Node compile cache only for JS launchers with no user setting', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-compile-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const home = path.join(dir, 'home');
  const stateDir = path.join(dir, 'state');
  const executable = path.join(dir, 'cli.js');
  const baseEnv = { HOME: path.join(dir, 'profile') };
  const build = overrides => buildMcodeEnv({ home, stateDir, executable, baseEnv, ...overrides }).NODE_COMPILE_CACHE;
  assert.equal(build(), path.join(stateDir, 'node-compile-cache'));
  assert.equal(baseEnv.NODE_COMPILE_CACHE, undefined);
  assert.equal(build({ baseEnv: { ...baseEnv, NODE_COMPILE_CACHE: 'custom' } }), 'custom');
  assert.equal(build({ baseEnv: { ...baseEnv, NODE_DISABLE_COMPILE_CACHE: '1' } }), undefined);
  assert.equal(build({ stateDir: null }), undefined);
  assert.equal(build({ executable: path.join(dir, 'mcode.exe') }), undefined);
  if (process.platform !== 'win32') {
    const link = path.join(dir, 'mcode');
    await writeFile(executable, '', { mode: 0o700 });
    await symlink(executable, link);
    assert.equal(build({ executable: link }), path.join(stateDir, 'node-compile-cache'));
    const lookup = PATH => build({ executable: 'mcode', baseEnv: { ...baseEnv, PATH } });
    assert.equal(lookup(dir), path.join(stateDir, 'node-compile-cache'));
    const native = path.join(dir, 'native');
    await mkdir(native);
    await writeFile(path.join(native, 'mcode'), '', { mode: 0o700 });
    assert.equal(lookup([native, dir].join(path.delimiter)), undefined);
  }
});

test('sign-in writes env-ref config.yaml without plaintext secret and accurately gates readiness', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-signin-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const home = path.join(dir, 'mm-home');

  await writeEnvRefConfigYaml(home, 'MINIMAX_API_KEY');
  const yaml = await readFile(path.join(home, 'config.yaml'), 'utf8');
  assert.match(yaml, /minimaxModelSource:\s*minimax_api_key/);
  assert.match(yaml, /apiKey:\s*"\$\{MINIMAX_API_KEY\}"/);
  if (process.platform !== 'win32') {
    const info = await stat(path.join(home, 'config.yaml'));
    assert.equal(info.mode & 0o777, 0o600);
  }

  // Missing env key must fail MINIMAX_AUTH_REQUIRED even when session/new succeeds.
  await assert.rejects(
    verifyAuthReady({ home, env: {}, apiKeyEnv: 'MINIMAX_API_KEY', probeProviders: null }),
    err => err.code === 'MINIMAX_AUTH_REQUIRED',
  );

  // With env key present, preflight succeeds cleanly.
  const okKey = await verifyAuthReady({ home, env: { MINIMAX_API_KEY: 'sk-live' }, apiKeyEnv: 'MINIMAX_API_KEY', probeProviders: null });
  assert.equal(okKey.method, 'api_key');

  // Switch to isolated OAuth region state.
  await clearApiKeyConfigYaml(home);
  const authDir = path.join(home, 'auth', 'prod', 'cn', 'mcode-public');
  await mkdir(authDir, { recursive: true });
  await writeFile(path.join(authDir, 'auth-state.json'), JSON.stringify({ status: 'authenticated' }));
  const state = await readMinimaxAuthState(home, {});
  assert.deepEqual(state.oauthRegions, ['cn']);
  const okOauth = await verifyAuthReady({ home, env: {}, region: 'cn', probeProviders: null });
  assert.equal(okOauth.method, 'oauth:cn');

  // Mismatched pinned region fails until logged into that region or fallback provider.
  await assert.rejects(
    verifyAuthReady({ home, env: {}, region: 'en', probeProviders: null }),
    err => err.code === 'MINIMAX_AUTH_REQUIRED',
  );

  assert.equal(/membership_id|branch_id|HARNESSHUB_TOKEN|MINIMAX_API_KEY|sk-|[0-9a-f]{8}-[0-9a-f]{4}/i.test(CHANNEL_INSTRUCTIONS.replace(/membership_id/g, '')), false);

  // Custom BYOK provider reported by `mcode provider list --json` { providers: [...] } schema.
  await clearIsolatedAuth(home);
  const okByok = await verifyAuthReady({
    home,
    env: {},
    probeProviders: {
      minimaxModelSource: 'custom',
      providers: [{ providerId: 'openrouter', active: true, enabled: true, hasApiKey: true }],
    },
  });
  assert.equal(okByok.method, 'provider:openrouter');
});

test('service.conf passes bash syntax and declares expected integration metadata', {
  skip: process.platform === 'win32' ? 'service.conf bash test applies to POSIX platforms only' : false,
}, () => {
  const confPath = fileURLToPath(new URL('../service.conf', import.meta.url));
  const out = execFileSync('bash', ['-c', `
    set -e
    source "$1"
    printf '%s|%s|%s|%s|%s|%s\\n' \
      "$INTEGRATION_SERVICE" "$INTEGRATION_SETTINGS_SECTION" "$INTEGRATION_LOGIN" \
      "$INTEGRATION_SECRETS" "$INTEGRATION_NATIVE" "$INTEGRATION_NO_RESTART"
  `, 'bash', confPath], { encoding: 'utf8' });
  assert.equal(out.trim(), 'harnesshub-minimax-code|minimax|cn global api_key||models|3 4 5');
});

test('native-cli.mjs models validates args and outputs normalized models JSON without secrets', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-nativecli-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const file = path.join(dir, 'config.json');
  await writeFile(file, JSON.stringify(validConfig(path.join(dir, 'home'), path.join(dir, 'state'))));

  assert.equal(await runNativeModelsCli(['unknown', file]), 2);
  assert.equal(await runNativeModelsCli(['--lang', 'bad', 'models', file]), 2);

  const chunks = [];
  const origWrite = process.stdout.write.bind(process.stdout);
  process.stdout.write = chunk => { chunks.push(String(chunk)); return true; };
  let code;
  try {
    code = await runNativeModelsCli(['models', file], { runtimeOptions: { peer: new FakeMinimaxPeer() } });
  } finally {
    process.stdout.write = origWrite;
  }
  assert.equal(code, 0);
  const parsed = JSON.parse(chunks.join(''));
  assert.ok(parsed.models.some(m => m.model_id === 'MiniMax-M2.7'));
});

test('sign-in B-contract helpers: login args, preference status, confirmation, logout, and global key detection', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-bcontract-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const home = path.join(dir, 'mm-home');
  await ensureIsolatedHome(home);

  assert.deepEqual(MINIMAX_LOGIN_METHODS, ['cn', 'global', 'api_key']);
  assert.deepEqual(minimaxLoginArgs('cn'), ['login', '--region', 'cn']);
  assert.deepEqual(minimaxLoginArgs('global', { noBrowser: true }), ['login', '--region', 'global', '--no-browser']);
  assert.throws(() => minimaxLoginArgs('api_key'), err => err.code === 'INVALID_ARGUMENT');
  assert.deepEqual(minimaxLogoutArgs('global'), ['logout', '--region', 'global']);
  assert.deepEqual(minimaxLogoutArgs('cn'), ['logout', '--region', 'cn']);
  assert.deepEqual(minimaxLogoutArgs(), ['logout']);

  assert.equal(minimaxApiKeyEnvName({ minimax: { api_key_env: 'CUSTOM_KEY' } }), 'CUSTOM_KEY');
  assert.equal(minimaxApiKeyEnvName({}), 'MINIMAX_API_KEY');
  assert.equal(hasGlobalMinimaxApiKey([{ name: 'MINIMAX_API_KEY' }], 'CUSTOM_KEY'), true);
  assert.equal(hasGlobalMinimaxApiKey([{ name: 'CUSTOM_KEY' }], 'CUSTOM_KEY'), true);
  assert.equal(hasGlobalMinimaxApiKey([{ name: 'OTHER_KEY' }], 'CUSTOM_KEY'), false);

  const strippedEnv = buildMcodeEnv({
    home,
    region: 'cn',
    apiKeyEnv: 'CUSTOM_KEY',
    includeApiKey: false,
    baseEnv: { CUSTOM_KEY: 'secret-val', MINIMAX_API_KEY: 'ambient-val' },
  });
  assert.equal(strippedEnv.CUSTOM_KEY, undefined);
  assert.equal(strippedEnv.MINIMAX_API_KEY, undefined);
  assert.equal(strippedEnv.MINIMAX_DATA_DIR, path.resolve(home));

  // Initially signed out.
  assert.deepEqual(await minimaxLoginStatus({ home, env: {}, lang: 'en' }), {
    state: 'signed_out', method: null, region: null, label: '',
  });

  // Stale unchanged auth file must fail LOGIN_UNCONFIRMED and preserve existing api_key config.
  await writeFile(path.join(home, 'config.yaml'), 'customKeep: true\nminimaxModelSource: minimax_api_key\nminimax_api:\n  apiKey: "${MINIMAX_API_KEY}"\n');
  const cnAuthFile = path.join(home, 'auth', 'prod', 'cn', 'mcode-public', 'auth-state.json');
  await mkdir(path.dirname(cnAuthFile), { recursive: true });
  await writeFile(cnAuthFile, JSON.stringify({ status: 'authenticated' }));
  const oldTime = new Date(Date.now() - 500);
  await utimes(cnAuthFile, oldTime, oldTime);
  const beforeStale = await minimaxLoginFilesSnapshot(home, {});
  await assert.rejects(
    () => confirmMinimaxLogin({ home, env: {}, method: 'cn', before: beforeStale, lang: 'en' }),
    err => err.code === 'LOGIN_UNCONFIRMED',
  );
  assert.match(await readFile(path.join(home, 'config.yaml'), 'utf8'), /minimax_api_key/);

  // Fresh write confirms OAuth and retires `minimax_api_key` block while keeping unrelated YAML fields.
  const enAuthFile = path.join(home, 'auth', 'prod', 'en', 'mcode-public', 'auth-state.json');
  await mkdir(path.dirname(enAuthFile), { recursive: true });
  await writeFile(enAuthFile, JSON.stringify({ status: 'authenticated', generation: 2 }));
  await mkdir(path.join(home, 'preferences'), { recursive: true });
  await writeFile(path.join(home, 'preferences', 'mcode-region.json'), JSON.stringify({ version: 1, regions: { prod: 'en' } }));
  const confirmed = await confirmMinimaxLogin({ home, env: {}, method: 'global', before: beforeStale, lang: 'zh-CN' });
  assert.equal(confirmed.confirmed, true);
  assert.equal(confirmed.region, 'en');
  const yamlAfterOAuth = await readFile(path.join(home, 'config.yaml'), 'utf8');
  assert.equal(/minimax_api_key/.test(yamlAfterOAuth), false);
  assert.match(yamlAfterOAuth, /customKeep:\s*true/);

  // Preferred region 'en' takes precedence over 'cn' when region isn't pinned.
  assert.deepEqual(await minimaxLoginStatus({ home, env: {}, lang: 'zh-CN' }), {
    state: 'signed_in', method: 'global', region: 'en', label: 'MiniMax 账号（国际区）',
  });
  assert.deepEqual(await minimaxLoginStatus({ home, env: {}, region: 'cn', lang: 'en' }), {
    state: 'signed_in', method: 'cn', region: 'cn', label: 'MiniMax account (CN)',
  });

  // `minimaxApplyApiKeyAuth` clears OAuth state + region pref and writes env-ref config.yaml.
  await minimaxApplyApiKeyAuth(home, 'MINIMAX_API_KEY');
  const afterApiKeyState = await readMinimaxAuthState(home, { MINIMAX_API_KEY: 'sk-synth' });
  assert.deepEqual(afterApiKeyState.oauthRegions, []);
  assert.equal(afterApiKeyState.preferredRegion, null);
  assert.equal((await minimaxLoginStatus({ home, env: { MINIMAX_API_KEY: 'sk-synth' }, lang: 'en' })).method, 'api_key');

  // Re-add OAuth to test `minimaxLogout`: invokes per-region logout cleanly and tolerates offline exit.
  await mkdir(path.dirname(cnAuthFile), { recursive: true });
  await writeFile(cnAuthFile, JSON.stringify({ status: 'authenticated' }));
  const logoutCalls = [];
  const loggedOut = await minimaxLogout({
    home,
    executable: '/fake/mcode',
    env: { MINIMAX_API_KEY: 'stale-secret-must-not-leak' },
    runCommand: async (exe, args, opts) => {
      logoutCalls.push({ exe, args, env: opts.env });
      throw new Error('offline');
    },
  });
  assert.equal(loggedOut.state, 'signed_out');
  assert.equal(logoutCalls.length, 1);
  assert.deepEqual(logoutCalls[0].args, ['logout', '--region', 'cn']);
  assert.equal(logoutCalls[0].env.MINIMAX_API_KEY, undefined);
  assert.equal(minimaxLoginFiles(home).length >= 7, true);

  // Unremovable ambient/global key passed as `checkEnv` triggers LOGOUT_UNCONFIRMED.
  await assert.rejects(
    () => minimaxLogout({ home, env: {}, checkEnv: { MINIMAX_API_KEY: 'still-there-globally' }, lang: 'en' }),
    err => err.code === 'LOGOUT_UNCONFIRMED',
  );
});

test('sign-in.mjs CLI supports --json, --lang, fake-CLI login confirmation, and mapped exit codes', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-signcli-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const home = path.join(dir, 'mm-home');
  await ensureIsolatedHome(home);
  const cfgFile = path.join(dir, 'config.json');
  const fakeMcode = path.join(dir, 'fake-mcode.mjs');
  await writeFile(fakeMcode, `#!/usr/bin/env node
import fs from 'node:fs';
import path from 'node:path';
const args = process.argv.slice(2);
if (args[0] === 'login') {
  const region = args.includes('global') ? 'en' : 'cn';
  if (process.env.FAKE_BEHAVIOR === 'noop') process.exit(0);
  if (process.env.FAKE_BEHAVIOR === 'fail') { process.stderr.write('boom\\n'); process.exit(1); }
  const dir = path.join(process.env.MINIMAX_DATA_DIR, 'auth', 'prod', region, 'mcode-public');
  fs.mkdirSync(dir, { recursive: true });
  fs.writeFileSync(path.join(dir, 'auth-state.json'), JSON.stringify({ status: 'authenticated' }));
  process.stdout.write('Open: https://example.test/auth\\n');
  process.exit(0);
}
if (args[0] === 'logout') process.exit(0);
if (args[0] === 'acp') {
  fs.writeFileSync(path.join(process.env.MINIMAX_DATA_DIR, 'acp-env-check.json'), JSON.stringify({
    hasMinimaxApiKey: Object.hasOwn(process.env, 'MINIMAX_API_KEY'),
    region: process.env.MAVIS_REGION ?? null,
  }));
  process.stdin.setEncoding('utf8');
  let buf = '';
  process.stdin.on('data', chunk => {
    buf += chunk;
    const lines = buf.split(/\\r?\\n/);
    buf = lines.pop() ?? '';
    for (const line of lines) {
      if (!line.trim()) continue;
      const msg = JSON.parse(line);
      if (msg.method === 'initialize') {
        process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { protocolVersion: 1, agentCapabilities: { mcpCapabilities: { http: true } } } }) + '\\n');
      } else if (msg.method === 'session/new') {
        process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 's1', models: { currentModelId: 'MiniMax-M2.7', availableModels: [] }, modes: { currentModeId: 'default', availableModes: [{ id: 'default' }] } } }) + '\\n');
      } else if (msg.id !== undefined) {
        process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: {} }) + '\\n');
      }
    }
  });
} else {
  process.exit(0);
}
`, { mode: 0o700 });

  await writeFile(cfgFile, JSON.stringify(validConfig(home, path.join(dir, 'state'), {
    minimax: { executable: fakeMcode },
  })));

  const captureCli = async (argv, extraEnv = {}) => {
    const out = [];
    const err = [];
    const stdout = new PassThrough();
    const stderr = new PassThrough();
    stdout.on('data', chunk => out.push(String(chunk)));
    stderr.on('data', chunk => err.push(String(chunk)));
    const code = await runSignInCli(argv, {
      env: { PATH: process.env.PATH, HOME: dir, ...extraEnv },
      stdout,
      stderr,
    });
    return { code, stdout: out.join(''), stderr: err.join('') };
  };

  assert.equal((await captureCli(['bad-action', cfgFile])).code, 2);
  assert.equal((await captureCli(['--lang', 'bad', 'status', cfgFile])).code, 2);
  assert.equal((await captureCli(['status', path.join(dir, 'missing.json')])).code, 5);

  const sOut = await captureCli(['--json', 'status', cfgFile]);
  assert.equal(sOut.code, 1);
  assert.deepEqual(JSON.parse(sOut.stdout), { state: 'signed_out', method: null, region: null, label: '' });

  // Noop fake CLI exits 4 (`LOGIN_UNCONFIRMED`).
  const noopRes = await captureCli(['--json', '--lang', 'en', 'login', 'cn', cfgFile], { FAKE_BEHAVIOR: 'noop' });
  assert.equal(noopRes.code, 4);
  assert.equal(JSON.parse(noopRes.stdout).code, 'LOGIN_UNCONFIRMED');

  // Failed fake CLI exits 1 (`LOGIN_FAILED`).
  const failRes = await captureCli(['login', 'cn', cfgFile], { FAKE_BEHAVIOR: 'fail' });
  assert.equal(failRes.code, 1);

  // Set api_key mode first, then switch cleanly to `global` via CLI `login`.
  assert.equal((await captureCli(['write-env-ref', cfgFile])).code, 0);
  const okLogin = await captureCli(['--json', '--no-browser', 'login', 'global', cfgFile]);
  assert.equal(okLogin.code, 0);
  assert.deepEqual(JSON.parse(okLogin.stdout), { ok: true, method: 'global', region: 'en' });

  const sInEn = await captureCli(['--json', '--lang', 'en', 'status', cfgFile]);
  assert.equal(sInEn.code, 0);
  assert.deepEqual(JSON.parse(sInEn.stdout), {
    state: 'signed_in', method: 'global', region: 'en', label: 'MiniMax account (Global)',
  });

  const sInPlainZh = await captureCli(['--lang', 'zh-CN', 'status', cfgFile]);
  assert.equal(sInPlainZh.code, 0);
  assert.equal(sInPlainZh.stdout.trim(), 'MiniMax 账号（国际区）');

  // Assert runtime launched in Global ('en') without stale API key.
  const runtime = new NativeRuntime({
    executable: fakeMcode,
    home,
    workspace: path.join(dir, 'ws'),
    apiKeyEnv: 'MINIMAX_API_KEY',
    customEnvValues: { MINIMAX_API_KEY: 'stale-instance-secret' },
  });
  await runtime.start();
  await runtime.stop();
  const seenEnv = JSON.parse(await readFile(path.join(home, 'acp-env-check.json'), 'utf8'));
  assert.equal(seenEnv.hasMinimaxApiKey, false);
  assert.equal(seenEnv.region, 'en');

  assert.equal((await captureCli(['--json', 'logout', cfgFile])).code, 0);
  assert.equal((await captureCli(['status', cfgFile])).code, 1);
});

test('review acceptance: re-login CN unchanged rejects without clearing auth, CN->Global selects Global on status & next launch, and clearApiKeyConfigYaml errors propagate', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-switch-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const home = path.join(dir, 'mm-home');
  await ensureIsolatedHome(home);
  const cfgFile = path.join(dir, 'config.json');
  const fakeMcode = path.join(dir, 'fake-switch.mjs');
  await writeFile(fakeMcode, `#!/usr/bin/env node
import fs from 'node:fs';
import path from 'node:path';
const args = process.argv.slice(2);
if (args[0] === 'login') {
  if (process.env.FAKE_BEHAVIOR === 'noop') process.exit(0);
  const region = args.includes('global') ? 'en' : 'cn';
  const authDir = path.join(process.env.MINIMAX_DATA_DIR, 'auth', 'prod', region, 'mcode-public');
  fs.mkdirSync(authDir, { recursive: true });
  fs.writeFileSync(path.join(authDir, 'auth-state.json'), JSON.stringify({ status: 'authenticated', region }));
  process.exit(0);
}
if (args[0] === 'logout') process.exit(0);
if (args[0] === 'acp') {
  fs.writeFileSync(path.join(process.env.MINIMAX_DATA_DIR, 'next-boot.json'), JSON.stringify({
    region: process.env.MAVIS_REGION ?? null,
    hasApiKey: Object.hasOwn(process.env, 'MINIMAX_API_KEY'),
  }));
  process.stdin.setEncoding('utf8');
  let buf = '';
  process.stdin.on('data', chunk => {
    buf += chunk;
    const lines = buf.split(/\\r?\\n/);
    buf = lines.pop() ?? '';
    for (const line of lines) {
      if (!line.trim()) continue;
      const m = JSON.parse(line);
      if (m.method === 'initialize') {
        process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: m.id, result: { protocolVersion: 1, agentCapabilities: { mcpCapabilities: { http: true } } } }) + '\\n');
      } else if (m.method === 'session/new') {
        process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: m.id, result: { sessionId: 's1', models: { currentModelId: 'MiniMax-M2.7', availableModels: [] }, modes: { currentModeId: 'default', availableModes: [{ id: 'default' }] } } }) + '\\n');
      } else if (m.id !== undefined) {
        process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: m.id, result: {} }) + '\\n');
      }
    }
  });
} else {
  process.exit(0);
}
`, { mode: 0o700 });

  await writeFile(cfgFile, JSON.stringify(validConfig(home, path.join(dir, 'state'), {
    minimax: { executable: fakeMcode, region: null },
  })));

  const captureCli = async (argv, extraEnv = {}) => {
    const out = [];
    const err = [];
    const stdout = new PassThrough();
    const stderr = new PassThrough();
    stdout.on('data', chunk => out.push(String(chunk)));
    stderr.on('data', chunk => err.push(String(chunk)));
    const code = await runSignInCli(argv, {
      env: { PATH: process.env.PATH, HOME: dir, ...extraEnv },
      stdout,
      stderr,
    });
    return { code, stdout: out.join(''), stderr: err.join('') };
  };

  // Scenario (1): Sign into CN cleanly, age file slightly, then re-run CN login with noop exit 0.
  assert.equal((await captureCli(['--json', 'login', 'cn', cfgFile])).code, 0);
  const cnAuthFile = path.join(home, 'auth', 'prod', 'cn', 'mcode-public', 'auth-state.json');
  const prefFile = path.join(home, 'preferences', 'mcode-region.json');
  const past = new Date(Date.now() - 500);
  await utimes(cnAuthFile, past, past);
  await utimes(prefFile, past, past);

  const reLoginNoop = await captureCli(['--json', '--lang', 'en', 'login', 'cn', cfgFile], { FAKE_BEHAVIOR: 'noop' });
  assert.equal(reLoginNoop.code, 4);
  assert.equal(JSON.parse(reLoginNoop.stdout).code, 'LOGIN_UNCONFIRMED');
  assert.equal((await readMinimaxAuthState(home, {})).oauthRegions.includes('cn'), true);

  // Even if `mcode-region.json` still has stale 'cn' and a newer `en` auth-state.json is written directly,
  // `readMinimaxAuthState`, `verifyAuthReady`, and `minimaxLoginStatus` must select Global (`en`).
  const enAuthFile = path.join(home, 'auth', 'prod', 'en', 'mcode-public', 'auth-state.json');
  await mkdir(path.dirname(enAuthFile), { recursive: true });
  await writeFile(enAuthFile, JSON.stringify({ status: 'authenticated' }));
  const stateBeforeSync = await readMinimaxAuthState(home, {});
  assert.deepEqual(stateBeforeSync.oauthRegions, ['cn', 'en']);
  assert.equal(resolveActiveOAuthRegion(stateBeforeSync, null), 'en');
  assert.equal((await verifyAuthReady({ home, env: {}, region: null })).method, 'oauth:en');
  assert.equal((await minimaxLoginStatus({ home, env: {}, region: null, lang: 'en' })).method, 'global');

  // Scenario (2): Clear and perform real CLI `cn` -> `global` login flow where both region files coexist.
  await clearIsolatedAuth(home);
  assert.equal((await captureCli(['--json', 'login', 'cn', cfgFile])).code, 0);
  await utimes(cnAuthFile, past, past);
  await utimes(prefFile, past, past);
  assert.equal((await captureCli(['--json', 'login', 'global', cfgFile])).code, 0);

  const coexistState = await readMinimaxAuthState(home, {});
  assert.deepEqual(coexistState.oauthRegions, ['cn', 'en']);
  assert.equal(coexistState.preferredRegion, 'en');
  const finalStatus = await captureCli(['--json', '--lang', 'zh-CN', 'status', cfgFile]);
  assert.equal(finalStatus.code, 0);
  assert.equal(JSON.parse(finalStatus.stdout).method, 'global');

  // Next NativeRuntime boot with `region: null` must launch with `MAVIS_REGION='en'` (Global), not CN.
  const runtime = new NativeRuntime({
    executable: fakeMcode,
    home,
    workspace: path.join(dir, 'ws'),
    apiKeyEnv: 'MINIMAX_API_KEY',
  });
  await runtime.start();
  await runtime.stop();
  const boot = JSON.parse(await readFile(path.join(home, 'next-boot.json'), 'utf8'));
  assert.equal(boot.region, 'en');
  assert.equal(boot.hasApiKey, false);

  // Error propagation: non-ENOENT error on `clearApiKeyConfigYaml` must never be swallowed.
  const brokenHome = path.join(dir, 'broken-home');
  await ensureIsolatedHome(brokenHome);
  await mkdir(path.join(brokenHome, 'config.yaml'), { recursive: true });
  await assert.rejects(() => clearApiKeyConfigYaml(brokenHome), err => err.code === 'EISDIR');

  if (process.platform !== 'win32' && process.getuid?.() !== 0) {
    await writeEnvRefConfigYaml(home, 'MINIMAX_API_KEY');
    const cfgYaml = path.join(home, 'config.yaml');
    await chmod(cfgYaml, 0o444);
    t.after(() => chmod(cfgYaml, 0o600).catch(() => {}));
    const unwritable = await captureCli(['--json', 'login', 'cn', cfgFile]);
    assert.notEqual(unwritable.code, 0);
    assert.equal(JSON.parse(unwritable.stdout).ok, false);
    await chmod(cfgYaml, 0o600);
  }
});

test('isolation and redaction: realpath alias checks protect user dirs & all sign-in helpers, Hub/Receiver creds are scrubbed from child env, and startup/RPC errors stay redacted', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-sec-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const userHome = path.join(dir, 'alice');
  const nativeDotMinimax = path.join(userHome, '.minimax');
  const nativeDotMavis = path.join(userHome, '.mavis-cn');
  const inheritedRoot = path.join(dir, 'inherited-data');
  await mkdir(nativeDotMinimax, { recursive: true });
  await mkdir(nativeDotMavis, { recursive: true });
  await mkdir(inheritedRoot, { recursive: true });
  await writeFile(path.join(nativeDotMinimax, 'keep.txt'), 'precious');

  const linkType = process.platform === 'win32' ? 'junction' : 'dir';
  const aliasToDotMinimax = path.join(dir, 'alias-minimax');
  const aliasToUserHome = path.join(dir, 'alias-userhome');
  const aliasToInherited = path.join(dir, 'alias-inherited');
  await symlink(nativeDotMinimax, aliasToDotMinimax, linkType);
  await symlink(userHome, aliasToUserHome, linkType);
  await symlink(inheritedRoot, aliasToInherited, linkType);

  const mockEnv = {
    HOME: userHome,
    USERPROFILE: userHome,
    MINIMAX_DATA_DIR: inheritedRoot,
    MAVIS_DATA_DIR: inheritedRoot,
  };

  for (const unsafe of [
    path.join(nativeDotMinimax, 'nested'),
    path.join(nativeDotMavis, 'nested'),
    aliasToDotMinimax,
    path.join(aliasToDotMinimax, 'nested'),
    path.join(aliasToUserHome, '.minimax'),
    path.join(aliasToInherited, 'instance-a'),
  ]) {
    assert.throws(() => validateMinimaxHome(unsafe, mockEnv), err => err.code === 'MINIMAX_HOME_UNSAFE');
    await assert.rejects(() => ensureIsolatedHome(unsafe, mockEnv), err => err.code === 'MINIMAX_HOME_UNSAFE');
    await assert.rejects(() => readMinimaxAuthState(unsafe, mockEnv), err => err.code === 'MINIMAX_HOME_UNSAFE');
    await assert.rejects(() => minimaxLoginStatus({ home: unsafe, env: mockEnv }), err => err.code === 'MINIMAX_HOME_UNSAFE');
    await assert.rejects(() => writeEnvRefConfigYaml(unsafe, 'MINIMAX_API_KEY', mockEnv), err => err.code === 'MINIMAX_HOME_UNSAFE');
    await assert.rejects(() => clearIsolatedAuth(unsafe, mockEnv), err => err.code === 'MINIMAX_HOME_UNSAFE');
    await assert.rejects(() => minimaxLogout({ home: unsafe, env: mockEnv }), err => err.code === 'MINIMAX_HOME_UNSAFE');
    assert.throws(() => buildMcodeEnv({ home: unsafe, baseEnv: mockEnv }), err => err.code === 'MINIMAX_HOME_UNSAFE');
  }
  // Original native user data remains completely untouched.
  assert.equal(await readFile(path.join(nativeDotMinimax, 'keep.txt'), 'utf8'), 'precious');

  // Subprocess env scrubbing: strip HARNESSHUB_* and custom Hub token_env / credential_env.
  const safeHome = path.join(dir, 'isolated-home');
  await ensureIsolatedHome(safeHome, mockEnv);
  const ws = path.join(dir, 'ws');
  await mkdir(ws, { recursive: true });
  const cfgFile = path.join(dir, 'config.json');
  const fakeCli = path.join(dir, 'inspect-child.mjs');
  await writeFile(fakeCli, `#!/usr/bin/env node
import fs from 'node:fs';
import path from 'node:path';
const args = process.argv.slice(2);
if (args[0] === 'acp') {
  fs.writeFileSync(path.join(process.env.MINIMAX_DATA_DIR, 'child-env.json'), JSON.stringify({
    keys: Object.keys(process.env).filter(k => /HARNESSHUB|HUB_AUTH|REC_CRED|MINIMAX|API_KEY/i.test(k)),
    hasMinimaxKey: process.env.MINIMAX_API_KEY === 'sk-model-live-9876',
  }));
  process.stdin.setEncoding('utf8');
  let buf = '';
  process.stdin.on('data', chunk => {
    buf += chunk;
    const lines = buf.split(/\\r?\\n/);
    buf = lines.pop() ?? '';
    for (const line of lines) {
      if (!line.trim()) continue;
      const m = JSON.parse(line);
      if (m.method === 'initialize') {
        process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: m.id, result: { protocolVersion: 1, agentCapabilities: { mcpCapabilities: { http: true } } } }) + '\\n');
      } else if (m.method === 'session/new') {
        process.stderr.write('stderr leak test CUSTOM_AUTH_SECRET_999 sk-model-live-9876\\n');
        process.stdout.write(JSON.stringify({
          jsonrpc: '2.0', id: m.id,
          error: { code: -32603, message: 'rpc failed with CUSTOM_AUTH_SECRET_999 and hub-secret-555' },
        }) + '\\n');
      }
    }
  });
}
`, { mode: 0o700 });

  await writeFile(cfgFile, JSON.stringify({
    hub: { base_url: 'http://127.0.0.1:7443', token_env: 'MY_HUB_AUTH', credential_env: 'MY_REC_CRED' },
    minimax: { executable: fakeCli, home: safeHome, workspace: ws, api_key_env: 'INSTANCE_MM_KEY' },
    state_dir: path.join(dir, 'state'),
    models: [],
    prices: [],
    poll: { inbox_ms: 2000, discovery_ms: 10000, backoff_ms: [1000, 2000] },
  }));

  const envForCfg = {
    HOME: userHome,
    USERPROFILE: userHome,
    MY_HUB_AUTH: 'CUSTOM_AUTH_SECRET_999',
    MY_REC_CRED: 'rec-cred-secret-777',
    HARNESSHUB_TOKEN: 'hub-secret-555',
    HARNESSHUB_CONTROL_TOKEN: 'ctrl-secret-444',
    HARNESSHUB_MEMORY_STATE_DIR: '/tmp/mem-secret',
    INSTANCE_MM_KEY: 'sk-model-live-9876',
  };
  const loaded = await loadConfig(cfgFile, envForCfg);
  const rtOpts = MINIMAX_HARNESS.runtimeOptions(loaded);
  assert.deepEqual(rtOpts.scrubEnv, ['MY_HUB_AUTH', 'MY_REC_CRED']);

  const directEnv = buildMcodeEnv({
    home: safeHome,
    baseEnv: envForCfg,
    apiKeyEnv: 'INSTANCE_MM_KEY',
    scrubEnv: rtOpts.scrubEnv,
  });
  for (const forbidden of ['MY_HUB_AUTH', 'MY_REC_CRED', 'HARNESSHUB_TOKEN', 'HARNESSHUB_CONTROL_TOKEN', 'HARNESSHUB_MEMORY_STATE_DIR']) {
    assert.equal(directEnv[forbidden], undefined);
  }
  assert.equal(directEnv.MINIMAX_API_KEY, 'sk-model-live-9876');

  // Save/inject into process.env temporarily to ensure `runtime.start()` also strips them & redacts RPC/stderr.
  const prevSaved = {};
  for (const [k, v] of Object.entries(envForCfg)) {
    prevSaved[k] = process.env[k];
    process.env[k] = v;
  }
  t.after(() => {
    for (const [k, v] of Object.entries(prevSaved)) {
      if (v === undefined) delete process.env[k];
      else process.env[k] = v;
    }
  });

  await writeEnvRefConfigYaml(safeHome, 'INSTANCE_MM_KEY', envForCfg);
  const runtime = new NativeRuntime({
    ...loaded.minimax,
    ...rtOpts,
    token: loaded.hub.token,
    hubUrl: loaded.hub.baseUrl,
    stateDir: loaded.stateDir,
    writeMcpConfig: false,
    log: () => {},
  });
  await assert.rejects(() => runtime.start(), err => (
    !err.message.includes('CUSTOM_AUTH_SECRET_999')
    && !err.message.includes('hub-secret-555')
    && err.message.includes('[REDACTED]')
  ));
  await runtime.stop();

  const childSeen = JSON.parse(await readFile(path.join(safeHome, 'child-env.json'), 'utf8'));
  assert.equal(childSeen.hasMinimaxKey, true);
  assert.equal(childSeen.keys.some(k => /HARNESSHUB|MY_HUB_AUTH|MY_REC_CRED/i.test(k)), false);

  // connector-cli startup error & loadConfig parse error must redact secrets in stderr/logs.
  const badCfg = path.join(dir, 'corrupt.json');
  await writeFile(badCfg, '{ invalid secret=CUSTOM_AUTH_SECRET_999 tok=sk-live-secret-12345');
  const cliPath = fileURLToPath(new URL('../src/connector-cli.mjs', import.meta.url));
  const cliOut = await new Promise(resolve => {
    execFile(process.execPath, [cliPath, '--config', badCfg], {
      env: { ...process.env, CUSTOM_SECRET_ENV: 'CUSTOM_AUTH_SECRET_999', HARNESSHUB_TOKEN: 'hub-secret-555' },
      timeout: 8000,
    }, (err, stdout, stderr) => resolve({ code: err?.code ?? 0, stdout: String(stdout), stderr: String(stderr) }));
  });
  assert.equal(cliOut.code, 5);
  assert.equal(cliOut.stderr.includes('CUSTOM_AUTH_SECRET_999'), false);
  assert.equal(cliOut.stderr.includes('sk-live-secret-12345'), false);
  assert.equal(cliOut.stderr.includes('hub-secret-555'), false);
});

test('GUI supervisor child running inside buildMcodeEnv validates & mutates its own isolated home while still rejecting real OS user home and ~/.minimax*', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-sup-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const safeHome = path.join(dir, 'mm-home');
  const hostUser = path.join(dir, 'host-alice');
  await mkdir(hostUser, { recursive: true });
  await ensureIsolatedHome(safeHome, { HOME: hostUser, USERPROFILE: hostUser });
  await writeEnvRefConfigYaml(safeHome, 'MINIMAX_API_KEY', { HOME: hostUser, USERPROFILE: hostUser });

  // Mixed-case duplicate host env keys must be normalized without duplicates.
  const childEnv = buildMcodeEnv({
    home: safeHome,
    baseEnv: {
      PATH: process.env.PATH,
      Home: hostUser,
      UserProfile: hostUser,
      Mavis_Data_Dir: path.join(dir, 'mavis'),
      INSTANCE_KEY: 'sk-case-test',
    },
    apiKeyEnv: 'INSTANCE_KEY',
  });
  assert.equal(childEnv.Home, undefined);
  assert.equal(childEnv.UserProfile, undefined);
  assert.equal(childEnv.HOME, path.resolve(safeHome));
  assert.equal(childEnv.USERPROFILE, path.resolve(safeHome));

  const signInUrl = pathToFileURL(fileURLToPath(new URL('../src/native/sign-in.mjs', import.meta.url))).href;
  const supScript = path.join(dir, 'supervisor-child.mjs');
  await writeFile(supScript, `
import assert from 'node:assert/strict';
import { mkdir, readFile, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { readMinimaxAuthState, verifyAuthReady, clearApiKeyConfigYaml } from ${JSON.stringify(signInUrl)};

const home = process.env.TARGET_HOME;
const before = await readMinimaxAuthState(home, process.env);
assert.deepEqual(before.oauthRegions, []);

const authFile = path.join(home, 'auth', 'prod', 'cn', 'mcode-public', 'auth-state.json');
await mkdir(path.dirname(authFile), { recursive: true });
await writeFile(authFile, JSON.stringify({ status: 'authenticated' }));

const after = await readMinimaxAuthState(home, process.env);
assert.deepEqual(after.oauthRegions, ['cn']);
assert.equal((await verifyAuthReady({ home, env: process.env })).method, 'api_key');

await clearApiKeyConfigYaml(home);
const yamlAfter = await readFile(path.join(home, 'config.yaml'), 'utf8').catch(() => '');
assert.equal(yamlAfter.includes('minimax_api_key'), false);
const ready = await verifyAuthReady({ home, env: process.env });
assert.equal(ready.method, 'oauth:cn');

const realOsHome = os.userInfo()?.homedir;
if (realOsHome) {
  await assert.rejects(
    () => readMinimaxAuthState(path.join(realOsHome, '.minimax'), process.env),
    err => err.code === 'MINIMAX_HOME_UNSAFE',
  );
  await assert.rejects(
    () => readMinimaxAuthState(realOsHome, process.env),
    err => err.code === 'MINIMAX_HOME_UNSAFE',
  );
}
process.stdout.write('SUPERVISOR_OK\\n');
`);

  const supOut = await new Promise((resolve, reject) => {
    execFile(process.execPath, [supScript], {
      env: { ...childEnv, TARGET_HOME: safeHome },
      timeout: 8000,
    }, (err, stdout, stderr) => {
      if (err) reject(new Error(`supervisor failed (${err.code}): ${stderr}\n${stdout}`));
      else resolve(String(stdout));
    });
  });
  assert.equal(supOut.trim(), 'SUPERVISOR_OK');

  const realOsHome = os.userInfo()?.homedir;
  if (realOsHome) {
    const forgedDotMinimax = path.join(realOsHome, '.minimax');
    const forgedEnv = {
      MINIMAX_DATA_DIR: forgedDotMinimax,
      HOME: forgedDotMinimax,
      USERPROFILE: forgedDotMinimax,
      XDG_DATA_HOME: path.join(forgedDotMinimax, '.xdg-data'),
      XDG_CONFIG_HOME: path.join(forgedDotMinimax, '.xdg-config'),
      MCODE_DISABLE_TELEMETRY: '1',
    };
    assert.throws(() => validateSafeMinimaxHome(forgedDotMinimax, forgedEnv), err => err.code === 'MINIMAX_HOME_UNSAFE');
  }
});
