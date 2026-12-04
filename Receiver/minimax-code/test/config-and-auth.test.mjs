import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, readFile, rm, stat, writeFile } from 'node:fs/promises';
import { execFileSync } from 'node:child_process';
import os from 'node:os';
import path from 'node:path';
import { loadConfig, configSummary, validateMinimaxHome } from '../src/config.mjs';
import { buildMcodeEnv, ensureIsolatedHome } from '../src/native/environment.mjs';
import { clearApiKeyConfigYaml, clearIsolatedAuth, readMinimaxAuthState, verifyAuthReady, writeEnvRefConfigYaml } from '../src/native/sign-in.mjs';
import { CHANNEL_INSTRUCTIONS } from '../src/native/runtime.mjs';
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

  // Missing env key must fail AUTH_REQUIRED even though session/new in mcode doesn't catch it!
  await assert.rejects(
    verifyAuthReady({ home, env: {}, apiKeyEnv: 'MINIMAX_API_KEY', probeProviders: null }),
    err => err.code === 'AUTH_REQUIRED',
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
    err => err.code === 'AUTH_REQUIRED',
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

test('service.conf passes bash syntax and declares expected integration metadata', () => {
  const confPath = new URL('../service.conf', import.meta.url).pathname;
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
