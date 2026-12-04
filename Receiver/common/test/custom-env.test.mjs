import assert from 'node:assert/strict';
import { execFile, spawn } from 'node:child_process';
import { chmod, mkdir, mkdtemp, readFile, rm, stat, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';
import {
  CUSTOM_ENV_DATA_FILE,
  CUSTOM_ENV_META_FILE,
  EMPTY_CUSTOM_ENV_VERSION,
  customEnvPaths,
  globalCustomEnvConfigFile,
  globalCustomEnvConfigFileForInstance,
  isReservedCustomEnvName,
  readCustomEnvState,
  readEffectiveCustomEnv,
  readRuntimeCustomEnv,
  saveCustomEnv,
  validateCustomEnvInput,
} from '../custom-env.mjs';
import { collectSecretValues, secretRedactor } from '../secret-redaction.mjs';
import { loadConfig as loadCodexConfig } from '../../codex-app-server/src/config.mjs';
import { childEnv as codexChildEnv } from '../../codex-app-server/src/native/runtime.mjs';
import { loadConfig as loadClaudeConfig } from '../../claude-code/src/config.mjs';
import { NativeRuntime as ClaudeNativeRuntime } from '../../claude-code/src/native/runtime.mjs';
import { loadConfig as loadAntigravityConfig } from '../../antigravity/src/config.mjs';
import { NativeRuntime as AntigravityNativeRuntime } from '../../antigravity/src/native/runtime.mjs';
import { loadConfig as loadDshConfig } from '../../dsh-acp/src/config.mjs';
import {
  instanceEnvironment,
  integrationsOf,
  receiverEnvironment,
  scopedValue,
  stateDirectory,
  targetInstance,
  tokenName,
  writeEnvironment,
  writeJson,
} from '../../scripts/windows-service-config.mjs';

const execFileAsync = promisify(execFile);
const REPO = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const SERVICE_ENV_SH = path.join(REPO, 'scripts', 'service-env.sh');

test('custom-env storage handles legacy missing files, plain/secret CRUD, opaque non-secret CAS versions, secret preservation, and cleanup', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-custom-env-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const configFile = path.join(dir, 'config.json');
  await writeFile(configFile, JSON.stringify({ hub: { base_url: 'http://127.0.0.1:5617' } }) + '\n', { mode: 0o600 });

  // 1. Legacy compatibility: missing custom-env files produce clean empty state.
  const initial = await readCustomEnvState(configFile);
  assert.deepEqual(initial.entries, []);
  assert.equal(initial.invalid, false);
  assert.equal(initial.version, EMPTY_CUSTOM_ENV_VERSION);
  const initialRuntime = await readRuntimeCustomEnv(configFile);
  assert.deepEqual(initialRuntime, { values: {}, names: [], secretNames: [], secretValues: [] });

  // 2. Save plain + secret values (including shell metacharacters stored literally).
  const secretValue = 'syn-secret-$HOME-"quoted"-\'single\'-987654';
  const saved = await saveCustomEnv(configFile, initial.version, {
    entries: [
      { name: 'CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC', secret: false, value: '1' },
      { name: 'SYNTHETIC_CUSTOM_HEADER', secret: true, value: secretValue },
    ],
  });
  assert.equal(saved.entries.length, 2);
  assert.notEqual(saved.version, EMPTY_CUSTOM_ENV_VERSION);
  assert.match(saved.version, /^[a-f0-9]{64}$/);
  assert.deepEqual(saved.entries[0], {
    name: 'CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC',
    secret: false,
    value: '1',
    hasValue: true,
  });
  // Secret value MUST never appear in returned state or custom-env.json!
  assert.deepEqual(saved.entries[1], {
    name: 'SYNTHETIC_CUSTOM_HEADER',
    secret: true,
    value: null,
    hasValue: true,
  });
  const metaText = await readFile(path.join(dir, CUSTOM_ENV_META_FILE), 'utf8');
  assert.equal(metaText.includes(secretValue), false, 'custom-env.json must never contain secret plaintext');
  const parsedMeta = JSON.parse(metaText);
  assert.equal(parsedMeta.version, 2);
  assert.equal(parsedMeta.revision, saved.version);
  const dataText = await readFile(path.join(dir, CUSTOM_ENV_DATA_FILE), 'utf8');
  assert.equal(dataText.includes(`# code-party-custom-env-revision=${saved.version}`), true);
  assert.equal(dataText.includes('# code-party-custom-env-secrets=SYNTHETIC_CUSTOM_HEADER'), true);
  assert.equal(dataText.includes(`SYNTHETIC_CUSTOM_HEADER=${secretValue}`), true);

  // 3. Stale CAS version is rejected with SETTINGS_CONFLICT (409).
  await assert.rejects(
    () => saveCustomEnv(configFile, initial.version, { entries: [] }),
    error => error.code === 'SETTINGS_CONFLICT' && error.status === 409,
  );

  // 4. Editing plain value while keeping untouched secret preserves secret without exposing it.
  const updated = await saveCustomEnv(configFile, saved.version, {
    entries: [
      { name: 'CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC', secret: false, value: '0' },
      { name: 'SYNTHETIC_CUSTOM_HEADER', secret: true, keep: true },
    ],
  });
  assert.equal(updated.entries[0].value, '0');
  assert.equal(updated.entries[1].value, null);
  const runtimeAfterKeep = await readRuntimeCustomEnv(configFile);
  assert.equal(runtimeAfterKeep.values.CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC, '0');
  assert.equal(runtimeAfterKeep.values.SYNTHETIC_CUSTOM_HEADER, secretValue);
  assert.deepEqual(runtimeAfterKeep.secretNames, ['SYNTHETIC_CUSTOM_HEADER']);
  assert.deepEqual(runtimeAfterKeep.secretValues, [secretValue]);

  // 5. Converting secret -> plain with keep: true is strictly forbidden!
  await assert.rejects(
    () => saveCustomEnv(configFile, updated.version, {
      entries: [{ name: 'SYNTHETIC_CUSTOM_HEADER', secret: false, keep: true }],
    }),
    error => error.code === 'CONFIG_INVALID' && !error.message.includes(secretValue),
  );

  // 6. Converting plain -> secret with keep: true strips plaintext from custom-env.json.
  const promoted = await saveCustomEnv(configFile, updated.version, {
    entries: [
      { name: 'CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC', secret: true, keep: true },
      { name: 'SYNTHETIC_CUSTOM_HEADER', secret: true, value: 'rotated-secret-value-222222' },
    ],
  });
  assert.notEqual(promoted.version, updated.version, 'rotating a secret must advance opaque CAS revision');
  assert.equal(promoted.entries[0].value, null);
  assert.equal((await readFile(path.join(dir, CUSTOM_ENV_META_FILE), 'utf8')).includes('rotated-secret-value-222222'), false);

  // 7. Opaque CAS version is strictly independent of secret content (identical content => distinct random revision).
  const cleared = await saveCustomEnv(configFile, promoted.version, { entries: [] });
  assert.deepEqual(cleared.entries, []);
  assert.equal(cleared.version, EMPTY_CUSTOM_ENV_VERSION);
  await assert.rejects(() => stat(path.join(dir, CUSTOM_ENV_META_FILE)), { code: 'ENOENT' });
  await assert.rejects(() => stat(path.join(dir, CUSTOM_ENV_DATA_FILE)), { code: 'ENOENT' });

  const firstSave = await saveCustomEnv(configFile, cleared.version, {
    entries: [{ name: 'SYNTHETIC_OPAQUE', secret: true, value: 'identical-secret-123456' }],
  });
  const secondClear = await saveCustomEnv(configFile, firstSave.version, { entries: [] });
  const secondSave = await saveCustomEnv(configFile, secondClear.version, {
    entries: [{ name: 'SYNTHETIC_OPAQUE', secret: true, value: 'identical-secret-123456' }],
  });
  assert.notEqual(firstSave.version, secondSave.version, 'CAS version must be random opaque, never a deterministic digest of secret content');
});

test('torn writes, missing/corrupt metadata, and secret-classification mismatches fail closed without exposing values or downgrading secrets', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-custom-env-corrupt-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const configFile = path.join(dir, 'config.json');
  await writeFile(configFile, JSON.stringify({ hub: { base_url: 'http://127.0.0.1:5617' } }) + '\n', { mode: 0o600 });
  const { metaFile, dataFile } = customEnvPaths(configFile);

  const init = await readCustomEnvState(configFile);
  const v1 = await saveCustomEnv(configFile, init.version, {
    entries: [{ name: 'MIGRATING_VAR', secret: false, value: 'old-plain-value' }],
  });
  const metaV1 = await readFile(metaFile, 'utf8');
  const dataV1 = await readFile(dataFile, 'utf8');

  // Transition plain -> secret with a new secret value.
  const secretNew = 'brand-new-secret-999888';
  const v2 = await saveCustomEnv(configFile, v1.version, {
    entries: [{ name: 'MIGRATING_VAR', secret: true, value: secretNew }],
  });
  const metaV2 = await readFile(metaFile, 'utf8');
  const dataV2 = await readFile(dataFile, 'utf8');

  // Case A: Simulated torn crash — old meta (secret:false, R1) paired with new data (secretNew, R2).
  // MUST NEVER expose secretNew as plain to UI and MUST fail closed on runtime startup!
  await writeFile(metaFile, metaV1, { mode: 0o600 });
  await writeFile(dataFile, dataV2, { mode: 0o600 });
  const tornUiA = await readCustomEnvState(configFile);
  assert.equal(tornUiA.invalid, true);
  assert.deepEqual(tornUiA.entries, []);
  assert.equal(JSON.stringify(tornUiA).includes(secretNew), false);
  await assert.rejects(() => readRuntimeCustomEnv(configFile), error => error.code === 'CONFIG_INVALID');

  // Case B: Reverse torn crash — new meta (secret:true, R2) paired with old data (R1).
  await writeFile(metaFile, metaV2, { mode: 0o600 });
  await writeFile(dataFile, dataV1, { mode: 0o600 });
  const tornUiB = await readCustomEnvState(configFile);
  assert.equal(tornUiB.invalid, true);
  assert.deepEqual(tornUiB.entries, []);
  await assert.rejects(() => readRuntimeCustomEnv(configFile), error => error.code === 'CONFIG_INVALID');

  // Case C: Missing metadata file while custom-env.env remains on disk (must NOT silently load as plain!).
  await rm(metaFile, { force: true });
  await writeFile(dataFile, dataV2, { mode: 0o600 });
  const missingMetaUi = await readCustomEnvState(configFile);
  assert.equal(missingMetaUi.invalid, true);
  assert.deepEqual(missingMetaUi.entries, []);
  await assert.rejects(() => readRuntimeCustomEnv(configFile), error => error.code === 'CONFIG_INVALID');

  // Case D: Tampered secret header mismatch inside custom-env.env (meta says secret, env header cleared).
  await writeFile(metaFile, metaV2, { mode: 0o600 });
  await writeFile(dataFile, dataV2.replace('# code-party-custom-env-secrets=MIGRATING_VAR', '# code-party-custom-env-secrets='), { mode: 0o600 });
  const headerMismatchUi = await readCustomEnvState(configFile);
  assert.equal(headerMismatchUi.invalid, true);
  assert.deepEqual(headerMismatchUi.entries, []);
  await assert.rejects(() => readRuntimeCustomEnv(configFile), error => error.code === 'CONFIG_INVALID');

  // Case E: Recovery from invalid state rejects keep: true, but succeeds when supplying fresh explicit values.
  await assert.rejects(
    () => saveCustomEnv(configFile, headerMismatchUi.version, {
      entries: [{ name: 'MIGRATING_VAR', secret: true, keep: true }],
    }),
    error => error.code === 'CONFIG_INVALID',
  );
  const recovered = await saveCustomEnv(configFile, headerMismatchUi.version, {
    entries: [{ name: 'MIGRATING_VAR', secret: true, value: 'recovered-secret-555555' }],
  });
  assert.equal(recovered.invalid, false);
  assert.equal(recovered.entries.length, 1);
  assert.equal(recovered.entries[0].value, null);
  const rt = await readRuntimeCustomEnv(configFile);
  assert.deepEqual(rt.secretValues, ['recovered-secret-555555']);
});

test('concurrent saves maintain consistency and crashed stale write locks recover automatically', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-custom-env-lock-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const configFile = path.join(dir, 'config.json');
  await writeFile(configFile, JSON.stringify({ hub: { base_url: 'http://127.0.0.1:5617' } }) + '\n', { mode: 0o600 });
  const { lockFile } = customEnvPaths(configFile);

  const initial = await readCustomEnvState(configFile);

  // 1. Live concurrent writers on same baseline: exactly one wins, the other gets 409 SETTINGS_CONFLICT,
  //    and the resulting files stay 100% version-consistent.
  const outcomes = await Promise.allSettled([
    saveCustomEnv(configFile, initial.version, { entries: [{ name: 'CONCURRENT_A', secret: false, value: '1' }] }),
    saveCustomEnv(configFile, initial.version, { entries: [{ name: 'CONCURRENT_B', secret: true, value: 'secret-b-123456' }] }),
  ]);
  const fulfilled = outcomes.filter(item => item.status === 'fulfilled');
  const rejected = outcomes.filter(item => item.status === 'rejected');
  assert.equal(fulfilled.length, 1);
  assert.equal(rejected.length, 1);
  assert.equal(rejected[0].reason.code, 'SETTINGS_CONFLICT');
  assert.equal(rejected[0].reason.status, 409);

  const afterRace = await readCustomEnvState(configFile);
  assert.equal(afterRace.invalid, false);
  assert.equal(afterRace.entries.length, 1);
  const runtimeAfterRace = await readRuntimeCustomEnv(configFile);
  assert.equal(runtimeAfterRace.names.length, 1);

  // 2. Active lock owned by a live PID is NEVER stolen, even if its timestamp is older than lockStaleMs!
  await writeFile(lockFile, JSON.stringify({ pid: process.pid, created_at: Date.now() - 120_000, token: 'live-owner-old' }) + '\n', { mode: 0o600 });
  await assert.rejects(
    () => saveCustomEnv(configFile, afterRace.version, { entries: [] }, { lockStaleMs: 5_000 }),
    error => error.code === 'SETTINGS_CONFLICT' && error.status === 409,
  );
  await rm(lockFile, { force: true });

  // 3. Orphaned lock left behind by a crashed/dead PID (ESRCH) is automatically reclaimed.
  await writeFile(lockFile, JSON.stringify({ pid: 999999999, created_at: Date.now(), token: 'dead-owner' }) + '\n', { mode: 0o600 });
  const afterDeadLock = await saveCustomEnv(configFile, afterRace.version, {
    entries: [{ name: 'RECOVERED_AFTER_CRASH', secret: false, value: 'yes' }],
  });
  assert.equal(afterDeadLock.invalid, false);
  assert.equal(afterDeadLock.entries[0].name, 'RECOVERED_AFTER_CRASH');

  // 4. Truncated/unparsable lock (e.g. crash right after open('wx') before writeFile):
  //    fresh lock still conflicts (409), while expired unparsable lock recovers safely.
  await writeFile(lockFile, '', { mode: 0o600 });
  await assert.rejects(
    () => saveCustomEnv(configFile, afterDeadLock.version, { entries: [] }, { lockStaleMs: 60_000 }),
    error => error.code === 'SETTINGS_CONFLICT' && error.status === 409,
  );
  const afterTruncatedStale = await saveCustomEnv(configFile, afterDeadLock.version, {
    entries: [{ name: 'RECOVERED_AFTER_TRUNCATED_LOCK', secret: false, value: 'ok' }],
  }, { lockStaleMs: 0 });
  assert.equal(afterTruncatedStale.invalid, false);
  assert.equal(afterTruncatedStale.entries[0].name, 'RECOVERED_AFTER_TRUNCATED_LOCK');
});

test('custom-env blocks reserved product/system/proxy names but allows a declared key to be edited once and never echoes values', () => {
  for (const reserved of [
    'HARNESSHUB_TOKEN',
    'harnesshub_receiver_credential',
    'PATH',
    'path',
    'HOME',
    'LD_PRELOAD',
    'DYLD_INSERT_LIBRARIES',
    'NODE_OPTIONS',
    'HTTP_PROXY',
    'https_proxy',
    'CODEX_HOME',
    'CLAUDE_CONFIG_DIR',
    'DSH_HOME',
    'WSLENV',
    'SUDO_ASKPASS',
  ]) {
    assert.equal(isReservedCustomEnvName(reserved), true, `${reserved} must be reserved`);
    assert.throws(
      () => validateCustomEnvInput({ entries: [{ name: reserved, secret: true, value: 'secret-never-echo-999' }] }),
      error => error.code === 'CONFIG_INVALID' && !error.message.includes('secret-never-echo-999'),
    );
  }

  const allowedKey = validateCustomEnvInput(
    { entries: [{ name: 'DEEPSEEK_API_KEY', secret: true, value: 'sk-never-echo-123456' }] },
    { declaredSecrets: ['DEEPSEEK_API_KEY'] },
  );
  assert.equal(allowedKey.length, 1);
  assert.equal(allowedKey[0].name, 'DEEPSEEK_API_KEY');
  assert.throws(
    () => validateCustomEnvInput(
      { entries: [{ name: 'DEEPSEEK_API_KEY', secret: false, value: 'sk-never-echo-123456' }] },
      { declaredSecrets: ['DEEPSEEK_API_KEY'] },
    ),
    error => error.code === 'CONFIG_INVALID' && !error.message.includes('sk-never-echo-123456'),
  );

  assert.throws(
    () => validateCustomEnvInput({
      entries: [
        { name: 'MY_FLAG', secret: false, value: '1' },
        { name: 'my_flag', secret: false, value: '2' },
      ],
    }),
    error => error.code === 'CONFIG_INVALID',
  );
  assert.throws(
    () => validateCustomEnvInput({
      entries: [{ name: 'MY_SECRET', secret: true, value: 'line1\nline2-secret-value' }],
    }),
    error => error.code === 'CONFIG_INVALID' && !error.message.includes('line2-secret-value'),
  );

  const ok = validateCustomEnvInput({
    entries: [
      { name: 'CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC', secret: false, value: '1' },
      { name: 'DO_NOT_TRACK', secret: false, value: '1' },
      { name: 'OTEL_SDK_DISABLED', secret: false, value: 'true' },
    ],
  });
  assert.equal(ok.length, 3);
});

test('legacy plain declared keys are redacted and instance names override global names case-insensitively', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-effective-edge-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const globalFile = globalCustomEnvConfigFile(root);
  const instanceFile = path.join(root, 'dsh-acp', 'config', 'config.json');
  await saveCustomEnv(instanceFile, EMPTY_CUSTOM_ENV_VERSION, {
    entries: [{ name: 'LEGACY_KEY', secret: false, value: 'legacy-plain-value' }, { name: 'mixed_case', secret: false, value: 'instance-wins' }],
  });
  await saveCustomEnv(globalFile, EMPTY_CUSTOM_ENV_VERSION, {
    entries: [{ name: 'MIXED_CASE', secret: false, value: 'global-loses' }],
  });
  const effective = await readEffectiveCustomEnv({
    instanceConfigFile: instanceFile,
    globalConfigFile: globalFile,
    declaredSecrets: ['LEGACY_KEY'],
    sensitiveNames: ['LEGACY_KEY'],
  });
  assert.equal(effective.secretNames.includes('LEGACY_KEY'), true);
  assert.equal(effective.secretValues.includes('legacy-plain-value'), true);
  assert.equal(effective.values.mixed_case, 'instance-wins');
  assert.equal(effective.values.MIXED_CASE, undefined);
  assert.deepEqual(effective.names.filter(name => name.toUpperCase() === 'MIXED_CASE'), ['mixed_case']);
});

test('the shared set-secret CLI stores declared keys as secret custom-env entries and removes the legacy copy', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-set-secret-cli-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const configFile = path.join(dir, 'config.json');
  await writeFile(configFile, JSON.stringify({ hub: { base_url: 'http://127.0.0.1:5617' }, dsh: { api_key_env: 'DEEPSEEK_API_KEY' } }));
  await writeFile(path.join(dir, 'secrets.env'), 'DEEPSEEK_API_KEY=legacy-key\n', { mode: 0o600 });
  const cli = fileURLToPath(new URL('../custom-env-cli.mjs', import.meta.url));
  const run = input => new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [cli, 'set-secret', configFile, 'DEEPSEEK_API_KEY'], {
      env: { PATH: process.env.PATH, HOME: dir },
    });
    let err = '';
    child.stderr.on('data', chunk => { err += chunk; });
    child.on('error', reject);
    child.on('close', code => code === 0 ? resolve() : reject(new Error(err || `exit ${code}`)));
    child.stdin.end(input);
  });
  await run('new-key');
  const meta = JSON.parse(await readFile(path.join(dir, 'custom-env.json'), 'utf8'));
  assert.deepEqual(meta.entries, [{ name: 'DEEPSEEK_API_KEY', secret: true }]);
  assert.match(await readFile(path.join(dir, 'custom-env.env'), 'utf8'), /DEEPSEEK_API_KEY=new-key/);
  assert.doesNotMatch(await readFile(path.join(dir, 'secrets.env'), 'utf8'), /DEEPSEEK_API_KEY/);
  await run('\n');
  const empty = JSON.parse(await readFile(path.join(dir, 'custom-env.json'), 'utf8').catch(() => '{"entries":[]}'));
  assert.deepEqual(empty.entries, []);
  assert.doesNotMatch(await readFile(path.join(dir, 'secrets.env'), 'utf8'), /DEEPSEEK_API_KEY/);
});

test('receiver-wide environment is a shared default, instance entries override it, and key-like names never cross integrations', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-global-env-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const globalFile = globalCustomEnvConfigFile(root);
  const dshFile = path.join(root, 'dsh-acp', 'config', 'config.json');
  const agyFile = path.join(root, 'antigravity', 'config', 'config.json');
  const codexFile = path.join(root, 'codex-app-server', 'config', 'config.json');

  await saveCustomEnv(globalFile, EMPTY_CUSTOM_ENV_VERSION, {
    entries: [
      { name: 'SHARED_PLAIN', secret: false, value: 'global-value' },
      { name: 'DEEPSEEK_API_KEY', secret: true, value: 'global-dsh-only' },
      { name: 'GEMINI_API_KEY', secret: true, value: 'global-agy-only' },
    ],
  });
  await saveCustomEnv(dshFile, EMPTY_CUSTOM_ENV_VERSION, {
    entries: [
      { name: 'SHARED_PLAIN', secret: false, value: 'instance-value' },
      { name: 'DEEPSEEK_API_KEY', secret: true, value: 'instance-dsh-key' },
    ],
  });

  const dsh = await readEffectiveCustomEnv({ instanceConfigFile: dshFile, globalConfigFile: globalFile, declaredSecrets: ['DEEPSEEK_API_KEY'] });
  assert.equal(dsh.values.SHARED_PLAIN, 'instance-value');
  assert.equal(dsh.values.DEEPSEEK_API_KEY, 'instance-dsh-key');
  assert.equal(dsh.values.GEMINI_API_KEY, undefined, 'another integration key must not leak into DSH');
  assert.deepEqual([...dsh.secretValues].sort(), ['global-dsh-only', 'instance-dsh-key']);

  const agy = await readEffectiveCustomEnv({ instanceConfigFile: agyFile, globalConfigFile: globalFile, declaredSecrets: ['GEMINI_API_KEY'] });
  assert.equal(agy.values.SHARED_PLAIN, 'global-value');
  assert.equal(agy.values.GEMINI_API_KEY, 'global-agy-only');
  assert.equal(agy.values.DEEPSEEK_API_KEY, undefined);

  const codex = await readEffectiveCustomEnv({ instanceConfigFile: codexFile, globalConfigFile: globalFile, declaredSecrets: [] });
  assert.equal(codex.values.SHARED_PLAIN, 'global-value');
  assert.equal(codex.values.DEEPSEEK_API_KEY, undefined);
  assert.equal(codex.values.GEMINI_API_KEY, undefined);
});

test('Windows instanceEnvironment and receiverEnvironment apply saved custom env, enforce precedence, reject corrupted files, and drop deleted vars', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-win-env-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const integrations = await integrationsOf();
  const instance = targetInstance(root, integrations, 'dsh-acp@envtest');
  const hubUrl = 'http://127.0.0.1:5617';
  const config = {
    hub: { base_url: hubUrl, token_env: tokenName, credential_env: 'HARNESSHUB_RECEIVER_CREDENTIAL' },
    dsh: { executable: process.execPath, home: path.join(instance.dataDir, 'dsh-home'), workspace: path.join(instance.dataDir, 'workspace'), api_key_env: 'DEEPSEEK_API_KEY' },
    state_dir: stateDirectory(instance, hubUrl),
  };
  await writeJson(instance.configFile, config);
  await writeEnvironment(instance.tokenFile, scopedValue(tokenName, 'real-hub-token-001', hubUrl));
  await writeEnvironment(instance.secretsFile, { DEEPSEEK_API_KEY: 'real-deepseek-key-001' });
  await writeEnvironment(instance.proxyFile, { HTTPS_PROXY: 'http://127.0.0.1:7890', NO_PROXY: '127.0.0.1,localhost' });

  const initial = await readCustomEnvState(instance.configFile);
  const saved = await saveCustomEnv(instance.configFile, initial.version, {
    entries: [
      { name: 'DO_NOT_TRACK', secret: false, value: '1' },
      { name: 'SYNTHETIC_INTERNAL_HEADER', secret: true, value: 'hdr-win-secret-777777' },
    ],
  }, { declaredSecrets: ['DEEPSEEK_API_KEY'] });

  await saveCustomEnv(globalCustomEnvConfigFile(root), EMPTY_CUSTOM_ENV_VERSION, {
    entries: [
      { name: 'GLOBAL_DEFAULT_ONLY', secret: false, value: 'from-global' },
      { name: 'DEEPSEEK_API_KEY', secret: true, value: 'global-shadow-key' },
    ],
  });

  const baseEnv = { PATH: '/safe/system/path', USERPROFILE: 'C:\\Users\\Test' };
  const instEnv = await instanceEnvironment(instance, config, baseEnv);
  assert.equal(instEnv.GLOBAL_DEFAULT_ONLY, 'from-global');
  assert.equal(instEnv.DEEPSEEK_API_KEY, 'real-deepseek-key-001', 'instance secret still wins over the shared default');
  assert.equal(instEnv.DO_NOT_TRACK, '1');
  assert.equal(instEnv.SYNTHETIC_INTERNAL_HEADER, 'hdr-win-secret-777777');
  assert.equal(instEnv.PATH, '/safe/system/path');
  assert.equal(instEnv.HTTPS_PROXY, 'http://127.0.0.1:7890');
  assert.equal(instEnv.DEEPSEEK_API_KEY, 'real-deepseek-key-001');

  const recvEnv = await receiverEnvironment(instance, config, baseEnv);
  assert.equal(recvEnv.HARNESSHUB_TOKEN, 'real-hub-token-001');
  assert.equal(recvEnv.DO_NOT_TRACK, '1');
  assert.equal(recvEnv.SYNTHETIC_INTERNAL_HEADER, 'hdr-win-secret-777777');

  // If someone manually tampers with custom-env.env (breaking consistency with custom-env.json),
  // receiverEnvironment MUST fail closed with CONFIG_INVALID!
  const originalData = await readFile(instance.customEnvDataFile, 'utf8');
  await writeFile(instance.customEnvDataFile, originalData + 'HARNESSHUB_TOKEN=hijacked-token\n', { mode: 0o600 });
  await assert.rejects(() => receiverEnvironment(instance, config, baseEnv), error => error.code === 'CONFIG_INVALID');
  await writeFile(instance.customEnvDataFile, originalData, { mode: 0o600 });

  // Deleting custom env var ensures next launch no longer has it.
  await saveCustomEnv(instance.configFile, saved.version, {
    entries: [{ name: 'DO_NOT_TRACK', secret: false, value: '1' }],
  }, { declaredSecrets: ['DEEPSEEK_API_KEY'] });
  const afterDelete = await receiverEnvironment(instance, config, baseEnv);
  assert.equal(afterDelete.DO_NOT_TRACK, '1');
  assert.equal(afterDelete.SYNTHETIC_INTERNAL_HEADER, undefined);
});

test('service-env.sh loads consistent custom-env pair literally, blocks reserved overrides, and exits 5 on corrupt/mismatched files', async t => {
  if (process.platform === 'win32') { t.skip('POSIX service-env.sh check'); return; }
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-svce-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const configFile = path.join(dir, 'config.json');
  const credFile = path.join(dir, 'credential.env');
  const tokenFile = path.join(dir, 'token.env');
  const secretsFile = path.join(dir, 'secrets.env');
  const proxyFile = path.join(dir, 'proxy.env');
  const { metaFile, dataFile } = customEnvPaths(configFile);

  await writeFile(configFile, '{}\n', { mode: 0o600 });
  await writeFile(tokenFile, 'HARNESSHUB_TOKEN=real-token-123\nHARNESSHUB_MANAGED_HUB_URL=http://127.0.0.1:5617\n', { mode: 0o600 });
  await writeFile(secretsFile, 'DEEPSEEK_API_KEY=real-key-456\n', { mode: 0o600 });
  await writeFile(proxyFile, 'HTTPS_PROXY=http://127.0.0.1:7890\n', { mode: 0o600 });

  const tricky = 'a b $HOME "q" \'s\' * =1';
  const init = await readCustomEnvState(configFile);
  await saveCustomEnv(configFile, init.version, {
    entries: [
      { name: 'SYNTHETIC_PLAIN', secret: false, value: 'hello' },
      { name: 'SYNTHETIC_TRICKY', secret: true, value: tricky },
    ],
  });

  // 1. Consistent pair loads literally without shell expansion while product files remain intact.
  const runEnv = () => execFileAsync('/bin/bash', [
    SERVICE_ENV_SH, credFile, tokenFile, secretsFile, proxyFile,
    process.execPath, '-e',
    'process.stdout.write(JSON.stringify({ plain: process.env.SYNTHETIC_PLAIN, tricky: process.env.SYNTHETIC_TRICKY, token: process.env.HARNESSHUB_TOKEN, proxy: process.env.HTTPS_PROXY, key: process.env.DEEPSEEK_API_KEY, preload: process.env.LD_PRELOAD ?? null, path: process.env.PATH }))',
  ], { env: { PATH: `${path.dirname(process.execPath)}:/usr/bin:/bin`, HOME: dir } });

  const { stdout } = await runEnv();
  const seen = JSON.parse(stdout);
  assert.equal(seen.plain, 'hello');
  assert.equal(seen.tricky, tricky, 'special characters must be exported literally without shell expansion');
  assert.equal(seen.token, 'real-token-123');
  assert.equal(seen.proxy, 'http://127.0.0.1:7890');
  assert.equal(seen.key, 'real-key-456');
  assert.equal(seen.preload, null);

  // 2. Direct launch MUST fail closed (exit 5, never spawn child) when key-set, plain value,
  //    or secret classification disagrees with custom-env.json EVEN IF revision matches!
  const validData = await readFile(dataFile, 'utf8');
  const validMeta = await readFile(metaFile, 'utf8');
  const childMarker = path.join(dir, 'child-ran');
  const runGuarded = () => execFileAsync('/bin/bash', [
    SERVICE_ENV_SH, credFile, tokenFile, secretsFile, proxyFile,
    process.execPath, '-e',
    `require('node:fs').writeFileSync(${JSON.stringify(childMarker)}, 'ran')`,
  ], { env: { PATH: `${path.dirname(process.execPath)}:/usr/bin:/bin`, HOME: dir } });

  // 2a. Undeclared extra key injected into custom-env.env (revision matches).
  await writeFile(dataFile, validData + 'UNDECLARED_EXTRA=1\n', { mode: 0o600 });
  await assert.rejects(() => runGuarded(), error => error.code === 5 && error.stderr.includes('CONFIG_INVALID'));
  await assert.rejects(() => stat(childMarker), { code: 'ENOENT' });

  // 2b. Secret classification header tampered (revision matches, header still present but missing secret name).
  await writeFile(dataFile, validData.replace('# code-party-custom-env-secrets=SYNTHETIC_TRICKY', '# code-party-custom-env-secrets='), { mode: 0o600 });
  await assert.rejects(() => runGuarded(), error => error.code === 5 && error.stderr.includes('CONFIG_INVALID'));
  await assert.rejects(() => stat(childMarker), { code: 'ENOENT' });

  // 2c. Plain value tampered in custom-env.env so it disagrees with custom-env.json (revision matches).
  await writeFile(dataFile, validData.replace('SYNTHETIC_PLAIN=hello', 'SYNTHETIC_PLAIN=tampered'), { mode: 0o600 });
  await assert.rejects(() => runGuarded(), error => error.code === 5 && error.stderr.includes('CONFIG_INVALID'));
  await assert.rejects(() => stat(childMarker), { code: 'ENOENT' });

  // 2d. Revision mismatch or missing custom-env.json MUST also fail closed with exit code 5!
  await writeFile(dataFile, validData.replace(/revision=[a-f0-9]{64}/, 'revision=' + 'f'.repeat(64)), { mode: 0o600 });
  await assert.rejects(() => runGuarded(), error => error.code === 5 && error.stderr.includes('CONFIG_INVALID'));
  await assert.rejects(() => stat(childMarker), { code: 'ENOENT' });

  await rm(metaFile, { force: true });
  await writeFile(dataFile, validData, { mode: 0o600 });
  await assert.rejects(() => runGuarded(), error => error.code === 5 && error.stderr.includes('CONFIG_INVALID'));
  await assert.rejects(() => stat(childMarker), { code: 'ENOENT' });

  // 2e. Restore consistent pair with a reserved key manually mirrored in both files -> service-env.sh
  //     still refuses reserved overrides and lets product files win.
  const metaObj = JSON.parse(validMeta);
  metaObj.entries.push({ name: 'LD_PRELOAD', secret: false, value: '/evil.so' });
  await writeFile(metaFile, JSON.stringify(metaObj, null, 2) + '\n', { mode: 0o600 });
  await writeFile(dataFile, validData + 'LD_PRELOAD=/evil.so\n', { mode: 0o600 });
  const seenReserved = JSON.parse((await runEnv()).stdout);
  assert.equal(seenReserved.preload, null);
  assert.equal(seenReserved.token, 'real-token-123');
  assert.equal(seenReserved.proxy, 'http://127.0.0.1:7890');
});

test('service-env.sh loads receiver-wide defaults even when the instance has no custom env files', async t => {
  if (process.platform === 'win32') { t.skip('POSIX service-env.sh check'); return; }
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-global-svce-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const configDir = path.join(root, 'dsh-acp', 'config');
  await mkdir(configDir, { recursive: true });
  await writeFile(path.join(configDir, 'config.json'), JSON.stringify({
    hub: { base_url: 'http://127.0.0.1:5617' }, dsh: { api_key_env: 'DEEPSEEK_API_KEY' },
  }));
  await saveCustomEnv(globalCustomEnvConfigFile(root), EMPTY_CUSTOM_ENV_VERSION, {
    entries: [
      { name: 'GLOBAL_FROM_SHARED', secret: false, value: 'shared-plain' },
      { name: 'DEEPSEEK_API_KEY', secret: true, value: 'shared-dsh-key' },
    ],
  });
  const { stdout } = await execFileAsync('/bin/bash', [
    SERVICE_ENV_SH, path.join(root, 'cred'), path.join(root, 'token'), path.join(configDir, 'config.json'), path.join(root, 'proxy'),
    process.execPath, '-e', 'process.stdout.write(JSON.stringify({plain:process.env.GLOBAL_FROM_SHARED,key:process.env.DEEPSEEK_API_KEY}))',
  ], { env: { PATH: `${path.dirname(process.execPath)}:/usr/bin:/bin`, HOME: root } });
  assert.deepEqual(JSON.parse(stdout), { plain: 'shared-plain', key: 'shared-dsh-key' });
});

test('service-env.sh and service.sh consume one verified snapshot without TOCTOU drift under concurrent saves', async t => {
  if (process.platform === 'win32') { t.skip('POSIX service-env.sh/service.sh concurrency check'); return; }
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-svce-race-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const configFile = path.join(dir, 'config.json');
  const credFile = path.join(dir, 'credential.env');
  const tokenFile = path.join(dir, 'token.env');
  const secretsFile = path.join(dir, 'secrets.env');
  const proxyFile = path.join(dir, 'proxy.env');
  const serviceSh = path.join(REPO, 'scripts', 'service.sh');

  await writeFile(configFile, JSON.stringify({ hub: { base_url: 'http://127.0.0.1:5617' } }) + '\n', { mode: 0o600 });
  await writeFile(tokenFile, 'HARNESSHUB_TOKEN=real-token-race\nHARNESSHUB_MANAGED_HUB_URL=http://127.0.0.1:5617\n', { mode: 0o600 });

  let version = (await readCustomEnvState(configFile)).version;
  version = (await saveCustomEnv(configFile, version, {
    entries: [
      { name: 'RACE_GEN', secret: false, value: 'gen-0' },
      { name: 'RACE_PAIR', secret: true, value: 'pair-gen-0' },
    ],
  })).version;

  // Verify static contract: neither service-env.sh nor service.sh use_custom_env reads custom-env.env directly.
  const serviceEnvSrc = await readFile(SERVICE_ENV_SH, 'utf8');
  assert.equal(serviceEnvSrc.includes('< "$custom_env_file"'), false, 'service-env.sh must consume the verified export stream, not re-read custom-env.env');
  const serviceShSrc = await readFile(serviceSh, 'utf8');
  assert.equal(serviceShSrc.includes('< "$CUSTOM_ENV_DATA_FILE"'), false, 'service.sh must consume the verified export stream, not re-read CUSTOM_ENV_DATA_FILE');

  // Run rapid concurrent saves (alternating plain/secret values & generations) while launching
  // service-env.sh repeatedly in parallel; EVERY launch must either observe a strictly matching
  // (RACE_GEN, RACE_PAIR) pair from the same snapshot or fail closed with exit 5 (never mixed!).
  let stopWriter = false;
  let writerRounds = 0;
  const writer = (async () => {
    for (let round = 1; round <= 20 && !stopWriter; round += 1) {
      const tag = `gen-${round}`;
      const next = await saveCustomEnv(configFile, version, {
        entries: [
          { name: 'RACE_GEN', secret: false, value: tag },
          { name: 'RACE_PAIR', secret: round % 2 === 0, value: `pair-${tag}` },
        ],
      });
      version = next.version;
      writerRounds = round;
    }
  })();

  const launchOnce = async () => {
    try {
      const { stdout } = await execFileAsync('/bin/bash', [
        SERVICE_ENV_SH, credFile, tokenFile, secretsFile, proxyFile,
        process.execPath, '-e',
        'process.stdout.write(JSON.stringify({ gen: process.env.RACE_GEN ?? null, pair: process.env.RACE_PAIR ?? null, token: process.env.HARNESSHUB_TOKEN ?? null }))',
      ], { env: { PATH: `${path.dirname(process.execPath)}:/usr/bin:/bin`, HOME: dir } });
      return { ok: true, data: JSON.parse(stdout) };
    } catch (error) {
      return { ok: false, code: error.code, stderr: error.stderr ?? '' };
    }
  };

  const results = [];
  for (let i = 0; i < 12; i += 1) {
    results.push(await launchOnce());
  }
  stopWriter = true;
  await writer;

  assert.ok(writerRounds >= 1, 'writer must complete at least one concurrent update');
  let succeeded = 0;
  for (const res of results) {
    if (res.ok) {
      succeeded += 1;
      assert.equal(res.data.token, 'real-token-race');
      assert.ok(typeof res.data.gen === 'string' && res.data.gen.startsWith('gen-'));
      assert.equal(res.data.pair, `pair-${res.data.gen}`, 'launched process must never observe mixed-revision RACE_GEN and RACE_PAIR');
    } else {
      assert.equal(res.code, 5, `concurrent torn read must fail closed with exit 5, got ${res.code}`);
      assert.match(res.stderr, /CONFIG_INVALID/);
    }
  }
  assert.ok(succeeded >= 1, 'at least one concurrent launch must succeed with a consistent snapshot');
});

test('all 4 harness adapters load custom env metadata, forward WSLENV for Codex, and redact custom secrets without keyword names', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-adapters-env-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const work = path.join(dir, 'workspace');
  const fakeExe = path.join(dir, 'fake-bin');
  await mkdir(work, { recursive: true });
  await writeFile(fakeExe, '#!/bin/sh\nexit 0\n', { mode: 0o755 });
  await chmod(fakeExe, 0o755).catch(() => {});

  const secretVal = 'opaque-custom-val-99887766';
  const cfgDir = path.join(dir, 'cfg');
  await mkdir(cfgDir, { recursive: true });
  const baseConfigPath = path.join(cfgDir, 'config.json');
  const state = await readCustomEnvState(baseConfigPath);
  await saveCustomEnv(baseConfigPath, state.version, {
    entries: [
      { name: 'CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC', secret: false, value: '1' },
      { name: 'SYNTHETIC_OPAQUE_HEADER', secret: true, value: secretVal },
    ],
  });
  await saveCustomEnv(globalCustomEnvConfigFileForInstance(baseConfigPath), EMPTY_CUSTOM_ENV_VERSION, {
    entries: [
      { name: 'GLOBAL_FORWARDED', secret: false, value: 'global-yes' },
      { name: 'DEEPSEEK_API_KEY', secret: true, value: 'global-dsh-key' },
    ],
  });

  const env = {
    HOME: path.join(dir, 'user-home'),
    HARNESSHUB_TOKEN: 'hub-tok-123456',
    DEEPSEEK_API_KEY: 'dsh-key-123456',
    CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC: '1',
    SYNTHETIC_OPAQUE_HEADER: secretVal,
    GLOBAL_FORWARDED: 'global-yes',
  };

  // 1. Codex
  await writeFile(baseConfigPath, JSON.stringify({
    hub: { base_url: 'http://127.0.0.1:5617' },
    codex: { executable: fakeExe, home: path.join(dir, 'codex-home'), workspace: work },
    state_dir: path.join(dir, 'state-codex'),
  }));
  const codexCfg = await loadCodexConfig(baseConfigPath, env);
  assert.deepEqual(codexCfg.customEnv.names, ['GLOBAL_FORWARDED', 'CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC', 'SYNTHETIC_OPAQUE_HEADER']);
  assert.equal(codexCfg.customEnv.names.includes('DEEPSEEK_API_KEY'), false, 'another integration key must not reach Codex');
  assert.deepEqual(codexCfg.customEnv.secretValues, [secretVal]);
  const wslChild = codexChildEnv({
    ...codexCfg.codex,
    token: 'hub-tok-123456',
    hubUrl: 'http://127.0.0.1:5617',
    cacheDir: path.join(dir, 'cache'),
    windows: { home: 'C:\\codex-home', workspace: 'C:\\work' },
  }, env);
  assert.match(wslChild.WSLENV, /\bCLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC\b/);
  assert.match(wslChild.WSLENV, /\bSYNTHETIC_OPAQUE_HEADER\b/);
  assert.match(wslChild.WSLENV, /\bGLOBAL_FORWARDED\b/);

  // 2. Claude Code
  await writeFile(baseConfigPath, JSON.stringify({
    hub: { base_url: 'http://127.0.0.1:5617' },
    claude: { executable: null, home: path.join(dir, 'claude-home'), workspace: work },
    state_dir: path.join(dir, 'state-claude'),
  }));
  const claudeCfg = await loadClaudeConfig(baseConfigPath, env);
  assert.deepEqual(claudeCfg.customEnv.secretValues, [secretVal]);
  const prevTraffic = process.env.CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC;
  const prevHeader = process.env.SYNTHETIC_OPAQUE_HEADER;
  process.env.CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC = '1';
  process.env.SYNTHETIC_OPAQUE_HEADER = secretVal;
  try {
    const claudeRuntime = new ClaudeNativeRuntime({ ...claudeCfg.claude, token: 'hub-tok-123456', hubUrl: 'http://127.0.0.1:5617', cacheDir: path.join(dir, 'cache') });
    const cEnv = claudeRuntime._childEnv();
    assert.equal(cEnv.CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC, '1');
    assert.equal(cEnv.SYNTHETIC_OPAQUE_HEADER, secretVal);
    assert.equal(cEnv.HARNESSHUB_TOKEN, undefined);
  } finally {
    if (prevTraffic === undefined) delete process.env.CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC;
    else process.env.CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC = prevTraffic;
    if (prevHeader === undefined) delete process.env.SYNTHETIC_OPAQUE_HEADER;
    else process.env.SYNTHETIC_OPAQUE_HEADER = prevHeader;
  }

  // 3. Antigravity
  await writeFile(baseConfigPath, JSON.stringify({
    hub: { base_url: 'http://127.0.0.1:5617' },
    antigravity: { executable: fakeExe, home: path.join(dir, 'agy-home'), workspace: work },
    state_dir: path.join(dir, 'state-agy'),
  }));
  const agyCfg = await loadAntigravityConfig(baseConfigPath, env);
  assert.deepEqual(agyCfg.customEnv.secretValues, [secretVal]);
  const agyRuntime = new AntigravityNativeRuntime({ ...agyCfg.antigravity, token: 'hub-tok-123456', hubUrl: 'http://127.0.0.1:5617' });
  assert.ok(agyRuntime._secretValues().includes(secretVal));
  assert.equal(agyRuntime.redact(`header=${secretVal}`), 'header=[REDACTED]');

  // 4. DSH ACP
  await writeFile(baseConfigPath, JSON.stringify({
    hub: { base_url: 'http://127.0.0.1:5617' },
    dsh: { executable: fakeExe, home: path.join(dir, 'dsh-home'), workspace: work },
    state_dir: path.join(dir, 'state-dsh'),
  }));
  const dshCfg = await loadDshConfig(baseConfigPath, env);
  assert.ok(dshCfg.dsh.customSecretValues.includes(secretVal));
  assert.ok(dshCfg.dsh.customSecretValues.includes('global-dsh-key'), 'the declared DSH key may come from the receiver-wide environment');
  const redact = secretRedactor(collectSecretValues({ values: dshCfg.dsh.customSecretValues, envs: [env] }));
  assert.equal(redact(`curl -H "X-Test: ${secretVal}"`), 'curl -H "X-Test: [REDACTED]"');
});
