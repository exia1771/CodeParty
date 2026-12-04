// Per-instance custom environment variables (plain & secret) for Receiver instances.
//
// Storage model & protection boundary:
// - custom-env.json (0600): metadata + plain values + opaque random 64-hex `revision`;
//   secret entries NEVER store plaintext values here.
// - custom-env.env  (0600): plaintext runtime KEY=value file loaded at process launch by
//   service-env.sh (Linux/WSL2) and windows-service-config.mjs (Windows SCM) BEFORE
//   product credential/token/secret/proxy files.
// - IMPORTANT: Unlike a Key Vault, custom-env.env is a local plaintext runtime file whose
//   confidentiality relies solely on OS filesystem permissions (POSIX 0600 on Linux/WSL2;
//   per-instance directory NTFS ACLs on native Windows, verified independently on Windows).
//
// Consistency & security invariants:
// 1. Both files carry the exact same opaque random 64-hex `revision` (`randomBytes(32)`),
//    completely independent of secret contents (no deterministic hash of secrets is ever
//    exposed as a CAS version).
// 2. custom-env.env also carries `# code-party-custom-env-revision=<rev>` and
//    `# code-party-custom-env-secrets=<names>` headers in the same atomic rename().
// 3. Readers verify that BOTH files exist (or both are absent for legacy/empty instances),
//    are regular non-symlink files, share the exact same `revision`, and agree on every key
//    and secret classification. Any mismatch/corruption FAILS CLOSED:
//    - readCustomEnvState (UI) exposes ZERO values (`entries: [], invalid: true`) with an
//      opaque stat-only CAS version so the user can overwrite cleanly.
//    - readRuntimeCustomEnv (startup/adapters) throws CONFIG_INVALID instead of silently
//      degrading a secret variable to plain or dropping redaction. Declared model/extension keys
//      are allowed here; saveCustomEnv forces them to secret metadata.
// 4. Write lock (`custom-env.json.lock`) records owner PID + timestamp + token and safely
//    recovers stale/dead-PID locks left behind by a crashed writer.

import { createHash, randomBytes, randomUUID } from 'node:crypto';
import { lstat, mkdir, open, readFile, rename, unlink } from 'node:fs/promises';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { msg } from './locale.mjs';

export const CUSTOM_ENV_META_FILE = 'custom-env.json';
export const CUSTOM_ENV_DATA_FILE = 'custom-env.env';
// Shared/global environment lives beside the receiver credential (`console.json` etc.), not in an
// instance config directory. The anchor file name is only used to derive that directory.
export const GLOBAL_CUSTOM_ENV_CONFIG_FILE = 'receiver.json';
export const RESTART_REQUIRED_FILE = 'restart-required.json';
export const CUSTOM_ENV_LIMIT = 64;
export const CUSTOM_ENV_NAME_MAX = 128;
export const CUSTOM_ENV_VALUE_MAX = 8192;
export const EMPTY_CUSTOM_ENV_VERSION = '0'.repeat(64);
export const DEFAULT_LOCK_STALE_MS = 30_000;

const REVISION_HEADER = '# code-party-custom-env-revision=';
const SECRETS_HEADER = '# code-party-custom-env-secrets=';
const ENV_NAME_PATTERN = /^[A-Za-z_][A-Za-z0-9_]{0,127}$/;
const CONTROL_CHARS = /[\u0000-\u001f\u007f]/;
const HEX_VERSION = /^[a-f0-9]{64}$/;
const CONSISTENCY_RETRY_ATTEMPTS = 3;
const CONSISTENCY_RETRY_DELAY_MS = 20;

const RESERVED_PREFIXES = ['HARNESSHUB_', 'LD_', 'DYLD_'];

export const PROXY_ENV_NAMES = new Set([
  'HTTP_PROXY',
  'HTTPS_PROXY',
  'ALL_PROXY',
  'NO_PROXY',
  'NODE_USE_ENV_PROXY',
]);

export const SYSTEM_AND_SECURITY_RESERVED_NAMES = new Set([
  // OS / shell / process environment
  'PATH', 'PATHEXT', 'SYSTEMROOT', 'SYSTEMDRIVE', 'COMSPEC', 'WINDIR',
  'TEMP', 'TMP', 'TMPDIR', 'HOME', 'USERPROFILE', 'HOMEPATH', 'HOMEDRIVE',
  'APPDATA', 'LOCALAPPDATA', 'PROGRAMFILES', 'PROGRAMFILES(X86)',
  'USERNAME', 'USERDOMAIN', 'USER', 'LOGNAME', 'SHELL', 'PWD', 'OLDPWD', 'SHLVL',
  'IFS', 'ENV', 'BASH_ENV', 'PROMPT_COMMAND', 'CDPATH', 'SHELLOPTS', 'BASHOPTS',
  'GLOBIGNORE', 'FPATH', 'ZDOTDIR',
  'SUDO_ASKPASS', 'SUDO_USER', 'SUDO_UID', 'SUDO_GID', 'SUDO_COMMAND',
  'WSLENV', 'WSL_INTEROP', 'WSL_DISTRO_NAME',
  'XDG_CONFIG_HOME', 'XDG_DATA_HOME', 'XDG_STATE_HOME', 'XDG_CACHE_HOME', 'XDG_RUNTIME_DIR',
  'DISPLAY', 'WAYLAND_DISPLAY', 'DBUS_SESSION_BUS_ADDRESS', 'SSH_AUTH_SOCK',
  'LANG', 'LC_ALL', 'LC_MESSAGES', 'LANGUAGE',
  'NUMBER_OF_PROCESSORS', 'PROCESSOR_ARCHITECTURE',
  // Runtime / loader / TLS trust injection
  'NODE_OPTIONS', 'NODE_PATH', 'NODE_REDIRECT_WARNINGS',
  'NODE_EXTRA_CA_CERTS', 'NODE_USE_SYSTEM_CA', 'SSL_CERT_FILE', 'SSL_CERT_DIR',
  'OPENSSL_CONF', 'OPENSSL_ENGINES', 'OPENSSL_MODULES',
  'PYTHONSTARTUP', 'PYTHONPATH', 'RUBYOPT', 'PERL5OPT', 'PERL5LIB',
  'JAVA_TOOL_OPTIONS', '_JAVA_OPTIONS',
  'DOTNET_STARTUP_HOOKS', 'CORECLR_PROFILER', 'CORECLR_PROFILER_PATH',
  'COR_PROFILER', 'COR_PROFILER_PATH',
  'GCONV_PATH', 'LOCPATH', 'HOSTALIASES', 'RES_OPTIONS', 'MALLOC_CHECK_',
  // Harness isolation & receiver-managed identity
  'CODEX_HOME', 'CODEX_BIN', 'CODEX_INTERNAL_ORIGINATOR_OVERRIDE',
  'CLAUDE_CONFIG_DIR', 'CLAUDE_BIN', 'CLAUDE_CODE_OAUTH_TOKEN',
  'CLAUDE_CODE_ENTRYPOINT', 'CLAUDE_AGENT_SDK_CLIENT_APP',
  'CLAUDE_CODE_ENTRYPOINT_ON_REQUESTS', 'DISABLE_AUTOUPDATER',
  'DSH_HOME', 'DSH_BIN', 'DSH_BUNDLED_SKILL_DIR', 'DSH_STDOUT_GUARD_TAGS',
  'ANTIGRAVITY_BIN', 'ANTIGRAVITY_GEMINI_DIR', 'ANTIGRAVITY_APP_DATA_DIR',
  'ANTIGRAVITY_CONFIG_REL_DIR', 'AGY_ACCOUNT',
]);

function fault(code, message, status = 400) {
  return Object.assign(new Error(message), { code, status });
}

function generateOpaqueRevision() {
  let revision = randomBytes(32).toString('hex');
  while (revision === EMPTY_CUSTOM_ENV_VERSION) {
    revision = randomBytes(32).toString('hex');
  }
  return revision;
}

/**
 * Opaque CAS version for corrupted/mismatched files derived ONLY from filesystem stat metadata
 * (never from file contents or secrets) so UI can safely overwrite broken files without leaking
 * any digest of secret values.
 */
function opaqueInvalidVersion(metaStat, dataStat) {
  const metadata = {
    invalid: true,
    meta: metaStat ? [Math.trunc(metaStat.mtimeMs), metaStat.size, metaStat.isSymbolicLink()] : null,
    data: dataStat ? [Math.trunc(dataStat.mtimeMs), dataStat.size, dataStat.isSymbolicLink()] : null,
  };
  return createHash('sha256').update(JSON.stringify(metadata)).digest('hex');
}

export function customEnvPaths(configFile) {
  const dir = path.dirname(path.resolve(configFile));
  return {
    configDir: dir,
    metaFile: path.join(dir, CUSTOM_ENV_META_FILE),
    dataFile: path.join(dir, CUSTOM_ENV_DATA_FILE),
    lockFile: path.join(dir, `${CUSTOM_ENV_META_FILE}.lock`),
  };
}

export function isValidCustomEnvName(name) {
  return typeof name === 'string' && ENV_NAME_PATTERN.test(name);
}

/**
 * Returns a concise localized reason if `name` is forbidden as a custom env var, or null if allowed.
 */
export function reservedCustomEnvReason(name, declaredSecrets = []) {
  if (!isValidCustomEnvName(name)) {
    return msg(
      '环境变量名只能使用字母、数字和下划线，且不能以数字开头（最多 128 个字符）。',
      'Environment variable names may only contain letters, digits, and underscores, cannot start with a digit, and are limited to 128 characters.',
    );
  }
  const upper = name.toUpperCase();
  if (PROXY_ENV_NAMES.has(upper)) {
    return msg(
      `代理环境变量 ${name} 由本页「代理」统一管理，请勿在自定义环境变量中覆盖。`,
      `Proxy variable ${name} is managed under Proxy on this tab and cannot be overridden here.`,
    );
  }
  if (RESERVED_PREFIXES.some(prefix => upper.startsWith(prefix)) || SYSTEM_AND_SECURITY_RESERVED_NAMES.has(upper)) {
    return msg(
      `${name} 是产品或系统保留的环境变量，禁止通过自定义环境变量覆盖。`,
      `${name} is a product or system reserved environment variable and cannot be overridden.`,
    );
  }
  return null;
}

export function isReservedCustomEnvName(name, declaredSecrets = []) {
  return reservedCustomEnvReason(name, declaredSecrets) !== null;
}

/**
 * Parse custom-env.env including its revision & secret-name headers.
 * Fails closed (`malformed: true`) on unexpected lines or duplicate keys.
 */
export function parseCustomEnvData(text) {
  const values = {};
  let revision = null;
  let secretNames = null;
  let malformed = false;
  if (typeof text !== 'string') {
    return { revision: null, secretNames: null, values, malformed: true };
  }
  const seen = new Set();
  for (const rawLine of text.split(/\r?\n/)) {
    if (rawLine === '') continue;
    if (rawLine.startsWith(REVISION_HEADER)) {
      const value = rawLine.slice(REVISION_HEADER.length);
      if (revision !== null || !HEX_VERSION.test(value)) {
        malformed = true;
      } else {
        revision = value;
      }
      continue;
    }
    if (rawLine.startsWith(SECRETS_HEADER)) {
      const raw = rawLine.slice(SECRETS_HEADER.length);
      if (secretNames !== null) {
        malformed = true;
        continue;
      }
      const list = raw === '' ? [] : raw.split(',');
      if (list.some(name => !isValidCustomEnvName(name))) {
        malformed = true;
      } else {
        secretNames = list;
      }
      continue;
    }
    const match = /^([A-Za-z_][A-Za-z0-9_]{0,127})=([^\u0000-\u001f\u007f]+)$/.exec(rawLine);
    if (!match) {
      malformed = true;
      continue;
    }
    const upper = match[1].toUpperCase();
    if (seen.has(upper)) {
      malformed = true;
      continue;
    }
    seen.add(upper);
    values[match[1]] = match[2];
  }
  return { revision, secretNames, values, malformed };
}

async function readRegularFileWithStat(file) {
  let info;
  try {
    info = await lstat(file);
  } catch (error) {
    if (error.code === 'ENOENT') return { exists: false, invalidType: false, stat: null, text: null };
    throw error;
  }
  if (info.isSymbolicLink() || !info.isFile()) {
    return { exists: true, invalidType: true, stat: info, text: null };
  }
  const text = await readFile(file, 'utf8');
  return { exists: true, invalidType: false, stat: info, text };
}

async function writePrivateAtomic(file, content) {
  await mkdir(path.dirname(file), { recursive: true, mode: 0o700 });
  const temp = `${file}.${randomUUID()}.tmp`;
  try {
    const handle = await open(temp, 'wx', 0o600);
    try {
      await handle.writeFile(content, 'utf8');
      await handle.sync();
    } finally {
      await handle.close();
    }
    await rename(temp, file);
  } finally {
    await unlink(temp).catch(() => {});
  }
}

async function removeIfExists(file) {
  await unlink(file).catch(error => {
    if (error.code !== 'ENOENT') throw error;
  });
}

function lockOwnerState(pid) {
  if (!Number.isInteger(pid) || pid <= 0) return 'unknown';
  if (pid === process.pid) return 'alive';
  try {
    process.kill(pid, 0);
    return 'alive';
  } catch (error) {
    if (error?.code === 'ESRCH') return 'dead';
    if (error?.code === 'EPERM') return 'alive';
    return 'unknown';
  }
}

async function tryReclaimStaleLock(lockFile, { lockStaleMs = DEFAULT_LOCK_STALE_MS, now = () => Date.now() } = {}) {
  let info;
  try {
    info = await lstat(lockFile);
  } catch (error) {
    return error.code === 'ENOENT';
  }
  if (info.isSymbolicLink() || !info.isFile()) {
    await removeIfExists(lockFile).catch(() => {});
    return true;
  }
  const raw = await readFile(lockFile, 'utf8').catch(() => '');
  let record = null;
  try { record = JSON.parse(raw); } catch { /* truncated crash lock without metadata */ }

  const owner = lockOwnerState(record?.pid);
  // NEVER reclaim a lock whose owning process is confirmed alive, regardless of age.
  if (owner === 'alive') return false;

  const createdAt = Number.isFinite(Number(record?.created_at)) ? Number(record.created_at) : info.mtimeMs;
  const ageMs = now() - createdAt;
  // Reclaim immediately when the recorded owner PID is provably dead (ESRCH).
  // For an unparsable/empty lock (e.g., crash between open('wx') and writeFile),
  // wait until lockStaleMs elapses so a live writer finishing its header is never raced.
  if (owner === 'unknown' && ageMs < lockStaleMs) return false;

  // Verify the lock file inode/mtime still matches the inspected record before unlinking so we
  // never remove a fresh lock created by another writer in the meantime.
  const verifyStat = await lstat(lockFile).catch(() => null);
  if (!verifyStat || verifyStat.ino !== info.ino || verifyStat.mtimeMs !== info.mtimeMs) return false;
  await removeIfExists(lockFile).catch(() => {});
  return true;
}

async function acquireLock(lockFile, { lockStaleMs = DEFAULT_LOCK_STALE_MS, now = () => Date.now() } = {}) {
  const token = randomUUID();
  const payload = JSON.stringify({ pid: process.pid, created_at: now(), token }) + '\n';
  for (let attempt = 0; attempt < 2; attempt += 1) {
    try {
      const handle = await open(lockFile, 'wx', 0o600);
      try {
        await handle.writeFile(payload, 'utf8');
        await handle.sync();
      } finally {
        await handle.close();
      }
      return {
        release: async () => {
          const current = await readFile(lockFile, 'utf8').catch(() => '');
          if (current.includes(token)) await removeIfExists(lockFile).catch(() => {});
        },
      };
    } catch (error) {
      if (error.code !== 'EEXIST') throw error;
      if (attempt === 0 && await tryReclaimStaleLock(lockFile, { lockStaleMs, now })) continue;
      throw fault('SETTINGS_CONFLICT', msg('环境变量正在保存，请重试。', 'Custom environment variables are being saved; try again.'), 409);
    }
  }
  throw fault('SETTINGS_CONFLICT', msg('环境变量正在保存，请重试。', 'Custom environment variables are being saved; try again.'), 409);
}

/**
 * Strictly validate a (custom-env.json, custom-env.env) pair.
 * Never returns partial or unverified values when files disagree or are corrupted.
 */
function inspectConsistentPair(metaRead, dataRead) {
  if (!metaRead.exists && !dataRead.exists) {
    return {
      ok: true,
      empty: true,
      revision: EMPTY_CUSTOM_ENV_VERSION,
      entries: [],
      dataValues: {},
      secretNames: [],
      state: { entries: [], version: EMPTY_CUSTOM_ENV_VERSION, invalid: false },
    };
  }
  const fail = reason => ({
    ok: false,
    empty: false,
    reason,
    revision: opaqueInvalidVersion(metaRead.stat, dataRead.stat),
    entries: [],
    dataValues: {},
    secretNames: [],
    state: { entries: [], version: opaqueInvalidVersion(metaRead.stat, dataRead.stat), invalid: true },
  });

  if (metaRead.invalidType || dataRead.invalidType || !metaRead.exists || !dataRead.exists) {
    return fail('missing_or_invalid_file');
  }

  let parsedMeta;
  try {
    parsedMeta = JSON.parse(metaRead.text);
  } catch {
    return fail('meta_json_corrupt');
  }
  if (
    !parsedMeta
    || typeof parsedMeta !== 'object'
    || Array.isArray(parsedMeta)
    || parsedMeta.version !== 2
    || typeof parsedMeta.revision !== 'string'
    || !HEX_VERSION.test(parsedMeta.revision)
    || parsedMeta.revision === EMPTY_CUSTOM_ENV_VERSION
    || !Array.isArray(parsedMeta.entries)
    || parsedMeta.entries.length === 0
    || parsedMeta.entries.length > CUSTOM_ENV_LIMIT
  ) {
    return fail('meta_schema_invalid');
  }

  const parsedData = parseCustomEnvData(dataRead.text);
  if (parsedData.malformed || !parsedData.revision || parsedData.revision !== parsedMeta.revision || !Array.isArray(parsedData.secretNames)) {
    return fail('revision_or_data_mismatch');
  }

  const seen = new Set();
  const entries = [];
  const metaSecretNames = [];
  for (const item of parsedMeta.entries) {
    if (!item || typeof item !== 'object' || Array.isArray(item) || typeof item.name !== 'string' || typeof item.secret !== 'boolean') {
      return fail('meta_entry_invalid');
    }
    const name = item.name;
    const upper = name.toUpperCase();
    if (!isValidCustomEnvName(name) || seen.has(upper)) {
      return fail('meta_entry_name_invalid');
    }
    seen.add(upper);

    if (!Object.hasOwn(parsedData.values, name)) {
      return fail('data_entry_missing');
    }
    const actualValue = parsedData.values[name];
    if (typeof actualValue !== 'string' || actualValue.length === 0 || actualValue.length > CUSTOM_ENV_VALUE_MAX || CONTROL_CHARS.test(actualValue)) {
      return fail('data_value_invalid');
    }

    if (item.secret) {
      if (Object.hasOwn(item, 'value')) return fail('secret_value_in_meta');
      metaSecretNames.push(name);
      entries.push({ name, secret: true, value: null, hasValue: true });
    } else {
      if (typeof item.value !== 'string' || item.value !== actualValue) {
        return fail('plain_value_mismatch');
      }
      entries.push({ name, secret: false, value: actualValue, hasValue: true });
    }
  }

  // Exact key-set equality: custom-env.env may NOT contain any undeclared keys.
  if (Object.keys(parsedData.values).length !== entries.length) {
    return fail('undeclared_data_key');
  }

  // Exact secret classification equality between custom-env.json and custom-env.env header.
  const sortedMetaSecrets = [...metaSecretNames].sort();
  const sortedDataSecrets = [...parsedData.secretNames].sort();
  if (sortedMetaSecrets.length !== sortedDataSecrets.length
    || sortedMetaSecrets.some((name, index) => name !== sortedDataSecrets[index])) {
    return fail('secret_classification_mismatch');
  }

  return {
    ok: true,
    empty: false,
    revision: parsedMeta.revision,
    entries,
    dataValues: parsedData.values,
    secretNames: metaSecretNames,
    state: { entries, version: parsedMeta.revision, invalid: false },
  };
}

async function readConsistentPair(configFile, { retries = CONSISTENCY_RETRY_ATTEMPTS } = {}) {
  const { metaFile, dataFile } = customEnvPaths(configFile);
  let inspected;
  for (let attempt = 0; attempt < Math.max(1, retries); attempt += 1) {
    const [metaRead, dataRead] = await Promise.all([
      readRegularFileWithStat(metaFile),
      readRegularFileWithStat(dataFile),
    ]);
    inspected = inspectConsistentPair(metaRead, dataRead);
    if (inspected.ok) return { inspected, metaRead, dataRead };
    if (attempt + 1 < retries) await delay(CONSISTENCY_RETRY_DELAY_MS);
  }
  return { inspected, metaRead: null, dataRead: null };
}

/**
 * Pure projection helper for unit tests and inspection.
 * Returns invalid state with ZERO exposed values whenever files disagree or are corrupt.
 */
export function buildCustomEnvState(metaText, dataText) {
  const metaRead = metaText === null || metaText === undefined
    ? { exists: false, invalidType: false, stat: null, text: null }
    : { exists: true, invalidType: false, stat: { mtimeMs: 0, size: metaText.length, isSymbolicLink: () => false }, text: metaText };
  const dataRead = dataText === null || dataText === undefined
    ? { exists: false, invalidType: false, stat: null, text: null }
    : { exists: true, invalidType: false, stat: { mtimeMs: 0, size: dataText.length, isSymbolicLink: () => false }, text: dataText };
  return inspectConsistentPair(metaRead, dataRead).state;
}

/**
 * Read safe custom environment state for UI/CLI display.
 * Secret entries ALWAYS return `value: null`. Inconsistent/corrupt files expose ZERO values.
 */
export async function readCustomEnvState(configFile, { declaredSecrets = [] } = {}) {
  const { inspected } = await readConsistentPair(configFile);
  const state = inspected.state;
  if (state.invalid || state.entries.length === 0) return state;
  const declared = new Set(
    (declaredSecrets ?? [])
      .filter(name => typeof name === 'string' && name.trim())
      .map(name => name.trim().toUpperCase()),
  );
  if (declared.size === 0) return state;
  return {
    ...state,
    entries: state.entries.map(entry => (declared.has(entry.name.toUpperCase())
      ? { name: entry.name, secret: true, value: null, hasValue: entry.hasValue }
      : entry)),
  };
}

/**
 * Load effective custom environment variables and secret values for runtime launch,
 * Windows SCM supervision, WSLENV forwarding, CloneSupervisor passthrough, and secret redaction.
 *
 * FAIL-CLOSED: If custom-env files exist in an inconsistent, corrupted, or missing-metadata state,
 * throws CONFIG_INVALID rather than silently downgrading secrets into plain variables.
 */
export async function readRuntimeCustomEnv(configFile, { declaredSecrets = [], env = null } = {}) {
  if (typeof configFile !== 'string' || !configFile) {
    return { values: {}, names: [], secretNames: [], secretValues: [] };
  }
  const { inspected } = await readConsistentPair(configFile);
  if (!inspected.ok) {
    throw fault(
      'CONFIG_INVALID',
      msg(
        '实例自定义环境变量配置文件损坏或版本不一致，已拒绝启动以避免敏感值降级；请在管理页重新保存或清理后重启。',
        'Instance custom environment files are corrupted or out of sync; startup refused to avoid degrading secret protection. Re-save or clear them in the management UI.',
      ),
    );
  }
  if (inspected.empty) {
    return { values: {}, names: [], secretNames: [], secretValues: [] };
  }

  const values = {};
  const secretNames = [];
  const secretValues = [];
  const declared = new Set(
    (declaredSecrets ?? [])
      .filter(name => typeof name === 'string' && name.trim())
      .map(name => name.trim().toUpperCase()),
  );

  for (const entry of inspected.entries) {
    // Product/system/proxy names stay reserved even for hand-edited legacy files. Declared model
    // and extension keys are not reserved and are handled as secrets below.
    if (isReservedCustomEnvName(entry.name, [])) continue;
    const actual = inspected.dataValues[entry.name];
    values[entry.name] = actual;
    if (entry.secret || declared.has(entry.name.toUpperCase())) {
      secretNames.push(entry.name);
      const live = typeof env?.[entry.name] === 'string' && env[entry.name].length > 0
        ? env[entry.name]
        : actual;
      if (typeof live === 'string' && live.length > 0) secretValues.push(live);
    }
  }

  return {
    values,
    names: Object.keys(values),
    secretNames,
    secretValues: [...new Set(secretValues)],
  };
}

/** Anchor config path for the receiver-wide custom environment files. */
export function globalCustomEnvConfigFile(sharedConfigDir) {
  return path.join(sharedConfigDir, GLOBAL_CUSTOM_ENV_CONFIG_FILE);
}

/**
 * Locate the receiver-wide anchor from any instance config path. Layouts are
 * <shared>/<target>/config/config.json (storage root) or <shared>/<slug>/config.json (XDG).
 * An explicit HARNESSHUB_RECEIVER_HOME always wins.
 */
export function globalCustomEnvConfigFileForInstance(instanceConfigFile, env = process.env) {
  if (env?.HARNESSHUB_RECEIVER_HOME) {
    return path.join(path.resolve(env.HARNESSHUB_RECEIVER_HOME), GLOBAL_CUSTOM_ENV_CONFIG_FILE);
  }
  const configDir = path.dirname(path.resolve(instanceConfigFile));
  if (path.basename(configDir) === 'config') {
    return path.join(path.dirname(path.dirname(configDir)), GLOBAL_CUSTOM_ENV_CONFIG_FILE);
  }
  return path.join(path.dirname(configDir), 'harnesshub', GLOBAL_CUSTOM_ENV_CONFIG_FILE);
}

const emptyCustomEnv = () => ({ values: {}, names: [], secretNames: [], secretValues: [] });

/**
 * Merge the receiver-wide environment (defaults) with one instance's environment (override).
 *
 * Precedence, lowest to highest: receiver-wide custom env, instance custom env. Product credential
 * files, token, proxy and reserved names are applied by the caller on top. A receiver-wide secret
 * is only exported to an instance that declares that name as its own secret; a global plain value
 * whose name is a declared secret is also limited to declaring instances, so a shared page cannot
 * accidentally hand a model key to an unrelated receiver.
 */
export async function readEffectiveCustomEnv({
  instanceConfigFile,
  globalConfigFile = null,
  declaredSecrets = [],
  sensitiveNames = [],
  env = null,
} = {}) {
  if (typeof instanceConfigFile !== 'string' || !instanceConfigFile) return emptyCustomEnv();
  const declared = [...new Set((declaredSecrets ?? []).filter(name => typeof name === 'string' && name.trim()))];
  const local = await readRuntimeCustomEnv(instanceConfigFile, { env, declaredSecrets: declared });
  if (!globalConfigFile) return local;

  const shared = await readRuntimeCustomEnv(globalConfigFile, { env: null, declaredSecrets: declared });
  if (shared.names.length === 0) return local;

  const allowed = new Set(declared.map(name => name.trim().toUpperCase()));
  const sensitive = new Set(
    [...declared, ...(sensitiveNames ?? [])]
      .filter(name => typeof name === 'string' && name.trim())
      .map(name => name.trim().toUpperCase()),
  );
  const sharedSecrets = new Set(shared.secretNames.map(name => name.toUpperCase()));
  const localSecrets = new Set(local.secretNames.map(name => name.toUpperCase()));
  const byUpper = new Map();
  const secretUpper = new Set();

  for (const name of shared.names) {
    const upper = name.toUpperCase();
    // Receiver-wide defaults apply to everyone, except names that belong to a specific receiver's
    // key set: those reach only an instance that declares the name (and thereby owns it). The
    // suffix check keeps a plainly-typed key from leaking to another integration.
    const keyLike = /(?:^|_)(?:API_?KEY|TOKEN|SECRET|PASSWORD|CREDENTIAL)$/i.test(name);
    if ((sharedSecrets.has(upper) || sensitive.has(upper) || keyLike) && !allowed.has(upper)) continue;
    byUpper.set(upper, { name, value: shared.values[name] });
    if (sharedSecrets.has(upper)) secretUpper.add(upper);
  }

  // Windows environment names are case-insensitive. Merge by canonical name so an instance
  // `foo` really overrides a global `FOO` instead of exporting both.
  for (const name of local.names) {
    const upper = name.toUpperCase();
    byUpper.set(upper, { name, value: local.values[name] });
    if (localSecrets.has(upper)) secretUpper.add(upper);
    else secretUpper.delete(upper);
  }

  const values = {};
  const names = [];
  const secretNames = [];
  for (const [upper, item] of byUpper) {
    values[item.name] = item.value;
    names.push(item.name);
    if (secretUpper.has(upper)) secretNames.push(item.name);
  }

  const secretValues = [];
  for (const name of shared.names) {
    const upper = name.toUpperCase();
    if (byUpper.has(upper) && sharedSecrets.has(upper)) secretValues.push(shared.values[name]);
  }
  for (const value of local.secretValues) secretValues.push(value);

  return { values, names, secretNames, secretValues: [...new Set(secretValues)] };
}

/**
 * Validate a custom-env save request payload before invoking service CLI.
 * Never echoes any secret value in error messages.
 */
export function validateCustomEnvInput(input, { declaredSecrets = [] } = {}) {
  if (!input || typeof input !== 'object' || Array.isArray(input) || !Array.isArray(input.entries)) {
    throw fault('CONFIG_INVALID', msg('自定义环境变量格式无效。', 'Invalid custom environment variables payload.'));
  }
  if (input.entries.length > CUSTOM_ENV_LIMIT) {
    throw fault('CONFIG_INVALID', msg(
      `自定义环境变量最多支持 ${CUSTOM_ENV_LIMIT} 项。`,
      `At most ${CUSTOM_ENV_LIMIT} custom environment variables are supported.`,
    ));
  }
  const declared = new Set(
    (declaredSecrets ?? [])
      .filter(name => typeof name === 'string' && name.trim())
      .map(name => name.trim().toUpperCase()),
  );
  const seen = new Set();
  const normalized = [];
  for (const item of input.entries) {
    if (!item || typeof item !== 'object' || Array.isArray(item)) {
      throw fault('CONFIG_INVALID', msg('环境变量条目格式无效。', 'Invalid environment variable entry.'));
    }
    if (typeof item.name !== 'string') {
      throw fault('CONFIG_INVALID', msg('环境变量名必须是文本。', 'Environment variable name must be text.'));
    }
    const name = item.name.trim();
    if (name !== item.name || !isValidCustomEnvName(name)) {
      throw fault('CONFIG_INVALID', msg(
        '环境变量名只能使用字母、数字和下划线，不能包含空白或以数字开头（最多 128 个字符）。',
        'Environment variable names may only contain letters, digits, and underscores without whitespace, cannot start with a digit, and are limited to 128 characters.',
      ));
    }
    const upper = name.toUpperCase();
    if (seen.has(upper)) {
      throw fault('CONFIG_INVALID', msg(
        `环境变量 ${name} 重复（不区分大小写）。`,
        `Duplicate environment variable name (case-insensitive): ${name}.`,
      ));
    }
    const reason = reservedCustomEnvReason(name, declaredSecrets);
    if (reason) throw fault('CONFIG_INVALID', reason);
    seen.add(upper);

    // A declared model/extension key is always sensitive metadata. Reject a plain value instead of
    // storing it in custom-env.json, where the UI would echo it.
    if (declared.has(upper) && item.secret !== true) {
      throw fault('CONFIG_INVALID', msg(
        `${name} 是已声明的密钥，必须按敏感值保存。`,
        `${name} is a declared key and must be stored as a secret.`,
      ));
    }
    if (typeof item.secret !== 'boolean') {
      throw fault('CONFIG_INVALID', msg(`${name} 必须明确区分普通值或敏感值。`, `${name} must specify plain or secret mode.`));
    }
    const keep = item.keep === true;
    if (keep) {
      normalized.push({ name, secret: item.secret, keep: true });
      continue;
    }
    if (typeof item.value !== 'string' || item.value.length === 0) {
      throw fault('CONFIG_INVALID', msg(`环境变量 ${name} 的值不能为空。`, `Environment variable ${name} cannot be empty.`));
    }
    if (item.value.length > CUSTOM_ENV_VALUE_MAX || CONTROL_CHARS.test(item.value)) {
      throw fault('CONFIG_INVALID', msg(
        `环境变量 ${name} 的值不能包含换行或控制字符，且长度不能超过 ${CUSTOM_ENV_VALUE_MAX} 字符。`,
        `Environment variable ${name} cannot contain newlines or control characters and must be at most ${CUSTOM_ENV_VALUE_MAX} characters.`,
      ));
    }
    normalized.push({ name, secret: item.secret, keep: false, value: item.value });
  }
  return normalized;
}

/**
 * Atomically persist custom-env.json and custom-env.env (0600) sharing one fresh random
 * opaque revision, under a crash-recoverable exclusive lock with CAS version checking.
 */
export async function saveCustomEnv(configFile, expectedVersion, input, {
  declaredSecrets = [],
  lockStaleMs = DEFAULT_LOCK_STALE_MS,
  now = () => Date.now(),
} = {}) {
  if (typeof expectedVersion !== 'string' || !HEX_VERSION.test(expectedVersion)) {
    throw fault('CONFIG_INVALID', msg(
      '环境变量配置版本无效，请重新载入后保存。',
      'Invalid custom environment version; reload before saving.',
    ));
  }
  const requested = validateCustomEnvInput(input, { declaredSecrets });
  const { configDir, metaFile, dataFile, lockFile } = customEnvPaths(configFile);
  await mkdir(configDir, { recursive: true, mode: 0o700 });
  const lock = await acquireLock(lockFile, { lockStaleMs, now });
  try {
    const [existingMetaRead, existingDataRead] = await Promise.all([
      readRegularFileWithStat(metaFile),
      readRegularFileWithStat(dataFile),
    ]);
    const current = inspectConsistentPair(existingMetaRead, existingDataRead);
    if (current.state.version !== expectedVersion) {
      throw fault('SETTINGS_CONFLICT', msg(
        '环境变量已在别处修改，请重新载入后保存。',
        'Custom environment variables changed elsewhere; reload before saving.',
      ), 409);
    }

    const existingByName = new Map(current.entries.map(entry => [entry.name, entry]));
    const resolved = [];
    for (const item of requested) {
      if (!item.keep) {
        resolved.push({ name: item.name, secret: item.secret, value: item.value });
        continue;
      }
      if (!current.ok) {
        throw fault('CONFIG_INVALID', msg(
          `当前配置文件已损坏，无法保留 ${item.name} 的原值，请重新输入新值。`,
          `Existing configuration is corrupted; enter a new value for ${item.name} instead of keeping it.`,
        ));
      }
      const prev = existingByName.get(item.name);
      const prevValue = prev ? current.dataValues[prev.name] : null;
      if (!prev || typeof prevValue !== 'string' || prevValue.length === 0) {
        throw fault('CONFIG_INVALID', msg(
          `环境变量 ${item.name} 没有已保存的值，请填写新值。`,
          `Environment variable ${item.name} has no saved value; enter a value.`,
        ));
      }
      // Never allow converting a stored secret back into plaintext without an explicit new value.
      if (prev.secret && !item.secret) {
        throw fault('CONFIG_INVALID', msg(
          `将敏感变量 ${item.name} 改为普通值时，必须输入新值（不会直接暴露原敏感值）。`,
          `Changing secret variable ${item.name} to plain requires entering a new value (existing secret values are never revealed).`,
        ));
      }
      resolved.push({ name: item.name, secret: item.secret, value: prevValue });
    }

    if (resolved.length === 0) {
      await removeIfExists(dataFile);
      await removeIfExists(metaFile);
      return buildCustomEnvState(null, null);
    }

    const nextRevision = generateOpaqueRevision();
    const secretNamesList = resolved.filter(entry => entry.secret).map(entry => entry.name);
    const nextMeta = {
      version: 2,
      revision: nextRevision,
      entries: resolved.map(entry => (entry.secret
        ? { name: entry.name, secret: true }
        : { name: entry.name, secret: false, value: entry.value })),
    };
    const nextMetaText = JSON.stringify(nextMeta, null, 2) + '\n';
    const nextDataText = [
      `${REVISION_HEADER}${nextRevision}`,
      `${SECRETS_HEADER}${secretNamesList.join(',')}`,
      ...resolved.map(entry => `${entry.name}=${entry.value}`),
    ].join('\n') + '\n';

    // Write custom-env.json (new classification & revision) FIRST, then custom-env.env
    // (new values & matching revision). Even if a reader or crash lands in between:
    // 1. Metadata already marks any plain->secret transition as secret before the new secret hits disk.
    // 2. Revision mismatch causes all readers to fail closed (UI exposes zero values; runtime refuses start).
    await writePrivateAtomic(metaFile, nextMetaText);
    try {
      await writePrivateAtomic(dataFile, nextDataText);
    } catch (error) {
      if (existingMetaRead.exists && !existingMetaRead.invalidType && existingMetaRead.text !== null) {
        await writePrivateAtomic(metaFile, existingMetaRead.text).catch(() => {});
      } else {
        await removeIfExists(metaFile).catch(() => {});
      }
      throw error;
    }
    return buildCustomEnvState(nextMetaText, nextDataText);
  } finally {
    await lock.release();
  }
}
