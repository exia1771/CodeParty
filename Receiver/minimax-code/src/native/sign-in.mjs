// Non-secret authentication status, login confirmation, logout, and isolated
// config.yaml helper for MiniMax Code. Shared by B-side runtime-control /
// windows-service and service.conf; never stores or prints plaintext secrets.
import { createHash } from 'node:crypto';
import { execFile, spawn } from 'node:child_process';
import { chmod, mkdir, readFile, rm, stat, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { globalCustomEnvConfigFileForInstance, readEffectiveCustomEnv } from '../../../common/custom-env.mjs';
import { msg, parseCliLangArgs, runWithLang } from '../../../common/locale.mjs';
import { collectSecretValues, secretRedactor } from '../../../common/secret-redaction.mjs';
import { minimaxSection, normalizeRegion } from '../config.mjs';
import { buildMcodeEnv, ensureIsolatedHome, validateSafeMinimaxHome } from './environment.mjs';
import { spawnCommand } from './peer.mjs';

export { buildMcodeEnv as minimaxEnvironment, ensureIsolatedHome as ensureMinimaxHome, validateSafeMinimaxHome } from './environment.mjs';

export const MINIMAX_LOGIN_METHODS = Object.freeze(['cn', 'global', 'api_key']);

const SAFE_ENV_VAR = /^\$\{([A-Za-z_][A-Za-z0-9_]*)\}$/;
const DEFAULT_CLI_TIMEOUT_MS = 8000;

function minimaxError(code, message) {
  return Object.assign(new Error(message), { code });
}

export function minimaxApiKeyEnvName(config) {
  const raw = config?.minimax?.api_key_env;
  return typeof raw === 'string' && raw.trim() ? raw.trim() : 'MINIMAX_API_KEY';
}

export function hasGlobalMinimaxApiKey(entries = [], apiKeyEnv = 'MINIMAX_API_KEY') {
  return (entries ?? []).some(entry => entry?.name === apiKeyEnv || entry?.name === 'MINIMAX_API_KEY');
}

export function minimaxLoginArgs(method, { noBrowser = false } = {}) {
  if (method !== 'cn' && method !== 'global') {
    throw minimaxError('INVALID_ARGUMENT', `Unsupported interactive MiniMax login method: ${method}`);
  }
  return noBrowser ? ['login', '--region', method, '--no-browser'] : ['login', '--region', method];
}

export function minimaxLogoutArgs(region = null) {
  const normalized = normalizeRegion(region);
  if (!normalized) return ['logout'];
  return ['logout', '--region', normalized === 'en' ? 'global' : 'cn'];
}

export function minimaxLoginFiles(home, { region = null, env = process.env } = {}) {
  const resolved = validateSafeMinimaxHome(home, env);
  const normalized = normalizeRegion(region);
  const regions = normalized ? [normalized] : ['cn', 'en'];
  const files = [];
  for (const r of regions) {
    files.push(
      path.join(resolved, 'auth', 'prod', r, 'mcode-public', 'auth-state.json'),
      path.join(resolved, 'auth', 'prod', r, 'mcode-public', 'auth.json'),
    );
  }
  if (!normalized) {
    files.push(
      path.join(resolved, 'auth', 'auth-state.json'),
      path.join(resolved, 'auth', 'auth.json'),
      path.join(resolved, 'auth', 'credentials.enc'),
      path.join(resolved, 'preferences', 'mcode-region.json'),
    );
  }
  return files;
}

function parseScalarYaml(content, key) {
  const match = new RegExp(`^${key}:\\s*([^\\n#]+)`, 'm').exec(content);
  if (!match) return null;
  return match[1].trim().replace(/^['"]|['"]$/g, '');
}

function parseMinimaxApiSectionKey(content) {
  const blockMatch = /^minimax_api:\s*(?:#[^\n]*)?\n((?:[ \t]+[^\n]*\n?)*)/m.exec(content);
  if (!blockMatch) return null;
  const keyMatch = /^[ \t]+apiKey:\s*([^\n#]+)/m.exec(blockMatch[1]);
  if (!keyMatch) return null;
  return keyMatch[1].trim().replace(/^['"]|['"]$/g, '');
}

async function readPreferredRegion(resolvedHome) {
  const prefFile = path.join(resolvedHome, 'preferences', 'mcode-region.json');
  try {
    const [info, raw] = await Promise.all([
      stat(prefFile, { bigint: true }),
      readFile(prefFile, 'utf8'),
    ]);
    const parsed = JSON.parse(raw);
    const prod = parsed?.version === 1 ? parsed?.regions?.prod : null;
    if (prod === 'cn' || prod === 'en') {
      return { region: prod, mtimeNs: info?.mtimeNs ?? 0n };
    }
    return { region: null, mtimeNs: 0n };
  } catch {
    return { region: null, mtimeNs: 0n };
  }
}

async function writePreferredRegion(resolvedHome, targetRegion) {
  const prefDir = path.join(resolvedHome, 'preferences');
  const prefFile = path.join(prefDir, 'mcode-region.json');
  await mkdir(prefDir, { recursive: true, mode: 0o700 });
  let existingRegions = {};
  try {
    const parsed = JSON.parse(await readFile(prefFile, 'utf8'));
    if (parsed?.version === 1 && parsed?.regions && typeof parsed.regions === 'object') {
      existingRegions = Object.fromEntries(
        Object.entries(parsed.regions).filter(([envName, reg]) => (
          ['dev', 'test', 'staging', 'prod'].includes(envName) && (reg === 'cn' || reg === 'en')
        )),
      );
    }
  } catch (error) {
    if (error?.code !== 'ENOENT' && !(error instanceof SyntaxError)) throw error;
  }
  const payload = {
    version: 1,
    regions: { ...existingRegions, prod: targetRegion },
    updatedAtMs: Date.now(),
  };
  await writeFile(prefFile, `${JSON.stringify(payload, null, 2)}\n`, { mode: 0o600 });
  await chmod(prefFile, 0o600).catch(() => {});
  return prefFile;
}

function isNonSecretJsonFile(filePath) {
  const base = path.basename(filePath);
  return base === 'auth-state.json' || base === 'mcode-region.json';
}

export async function minimaxLoginFilesSnapshot(home, environment = process.env) {
  const resolved = validateSafeMinimaxHome(home, environment);
  const paths = minimaxLoginFiles(resolved, { env: environment });
  const files = await Promise.all(paths.map(async file => {
    const info = await stat(file, { bigint: true }).catch(() => null);
    if (!info?.isFile() || info.size <= 0n) {
      return { file, exists: false, mtimeNs: '0', mtimeMs: 0, size: 0, digest: null };
    }
    let digest = null;
    if (isNonSecretJsonFile(file)) {
      const content = await readFile(file).catch(() => null);
      if (content) digest = createHash('sha256').update(content).digest('hex');
    }
    return {
      file,
      exists: true,
      mtimeNs: info.mtimeNs.toString(),
      mtimeMs: Number(info.mtimeMs),
      size: Number(info.size),
      digest,
    };
  }));
  return {
    state: await readMinimaxAuthState(resolved, environment),
    files,
  };
}

/** Reads non-secret auth state from isolated home directory without inspecting token values. */
export async function readMinimaxAuthState(home, environment = process.env) {
  const resolved = validateSafeMinimaxHome(home, environment);
  const configPath = path.join(resolved, 'config.yaml');
  const configYaml = await readFile(configPath, 'utf8').catch(() => '');
  const hasConfigYaml = configYaml.trim().length > 0;
  const modelSource = parseScalarYaml(configYaml, 'minimaxModelSource');
  const configuredApiKey = parseMinimaxApiSectionKey(configYaml);
  const envVarMatch = configuredApiKey ? SAFE_ENV_VAR.exec(configuredApiKey) : null;
  const apiKeyEnvName = envVarMatch ? envVarMatch[1] : null;
  const envKeyPresent = Boolean(apiKeyEnvName && typeof environment[apiKeyEnvName] === 'string' && environment[apiKeyEnvName].trim());
  const inlineKeyPresent = Boolean(configuredApiKey && !envVarMatch);

  const oauthRegions = [];
  let latestOAuthRegion = null;
  let latestOAuthMtimeNs = -1n;
  for (const region of ['cn', 'en']) {
    const authStateFile = path.join(resolved, 'auth', 'prod', region, 'mcode-public', 'auth-state.json');
    try {
      const [info, raw] = await Promise.all([
        stat(authStateFile, { bigint: true }),
        readFile(authStateFile, 'utf8'),
      ]);
      const parsed = JSON.parse(raw);
      if (parsed?.status === 'authenticated') {
        oauthRegions.push(region);
        const mtimeNs = info?.mtimeNs ?? 0n;
        if (mtimeNs > latestOAuthMtimeNs) {
          latestOAuthMtimeNs = mtimeNs;
          latestOAuthRegion = region;
        }
      }
    } catch { /* absent or malformed */ }
  }

  const pref = await readPreferredRegion(resolved);
  // Prefer `mcode-region.json` unless a newer OAuth `auth-state.json` was written without updating it.
  const preferredRegion = (pref.region && oauthRegions.includes(pref.region) && pref.mtimeNs >= latestOAuthMtimeNs)
    ? pref.region
    : (latestOAuthRegion ?? pref.region);

  return {
    hasConfigYaml,
    modelSource,
    apiKeyEnvName,
    envKeyPresent,
    inlineKeyPresent,
    oauthRegions,
    preferredRegion,
  };
}

export function resolveActiveOAuthRegion(state, pinnedRegion = null) {
  const targetRegion = normalizeRegion(pinnedRegion);
  if (!state?.oauthRegions?.length) return null;
  if (targetRegion) return state.oauthRegions.includes(targetRegion) ? targetRegion : null;
  return state.preferredRegion && state.oauthRegions.includes(state.preferredRegion)
    ? state.preferredRegion
    : state.oauthRegions[0];
}

/** Runs `mcode provider list --json` cleanly inside the isolated environment (timeout bounded). */
export function probeProviderList({ executable, env, runCommand = null, timeoutMs = DEFAULT_CLI_TIMEOUT_MS }) {
  if (typeof runCommand === 'function') return runCommand(executable, ['provider', 'list', '--json'], { env, timeoutMs });
  return new Promise(resolve => {
    const command = spawnCommand(executable, ['provider', 'list', '--json']);
    execFile(command.file, command.args, { env, timeout: timeoutMs, windowsHide: true, maxBuffer: 512 * 1024 }, (error, stdout) => {
      if (error) return resolve(null);
      try { resolve(JSON.parse(String(stdout))); }
      catch { resolve(null); }
    });
  });
}

function activeProviderFromList(payload) {
  const providers = Array.isArray(payload) ? payload : payload?.providers;
  if (!Array.isArray(providers)) return null;
  for (const item of providers) {
    if (!item || typeof item !== 'object') continue;
    if (item.active === true || item.selected === true || item.enabled === true) {
      if (item.hasApiKey === true || item.apiKeyConfigured === true || item.authenticated === true) {
        return String(item.providerId ?? item.id ?? item.name ?? 'custom');
      }
    }
  }
  return null;
}

/**
 * Verifies credentials exist in the isolated instance before runtime prompt failure.
 * Because `session/new` succeeds even when `${MINIMAX_API_KEY}` is unset, preflight check
 * prevents false readiness at startup.
 */
export async function verifyAuthReady({
  home,
  env,
  apiKeyEnv = 'MINIMAX_API_KEY',
  region = null,
  executable = null,
  probeProviders = undefined,
} = {}) {
  const state = await readMinimaxAuthState(home, env);
  const directEnvKey = Boolean(
    (apiKeyEnv && typeof env?.[apiKeyEnv] === 'string' && env[apiKeyEnv].trim())
    || (typeof env?.MINIMAX_API_KEY === 'string' && env.MINIMAX_API_KEY.trim()),
  );

  // If `config.yaml` explicitly uses env-ref API key mode, require that variable to be present.
  if (state.modelSource === 'minimax_api_key' || state.apiKeyEnvName) {
    if (state.envKeyPresent || directEnvKey || state.inlineKeyPresent) {
      return { ready: true, method: 'api_key', state };
    }
    throw minimaxError(
      'MINIMAX_AUTH_REQUIRED',
      `Missing ${state.apiKeyEnvName ?? apiKeyEnv ?? 'MINIMAX_API_KEY'} for isolated MiniMax API key auth.`,
    );
  }

  // Match OAuth region if pinned; otherwise prefer `mcode-region.json` / latest authenticated region.
  const activeRegion = resolveActiveOAuthRegion(state, region);
  if (activeRegion) {
    return { ready: true, method: `oauth:${activeRegion}`, state };
  }

  if (directEnvKey) {
    return { ready: true, method: 'api_key_env', state };
  }

  // Fallback check via `mcode provider list --json` when custom providers may live in config.yaml.
  const providerList = probeProviders !== undefined
    ? probeProviders
    : state.hasConfigYaml && executable
      ? await probeProviderList({ executable, env })
      : null;
  const activeByok = activeProviderFromList(providerList);
  if (activeByok) {
    return { ready: true, method: `provider:${activeByok}`, state };
  }

  throw minimaxError(
    'MINIMAX_AUTH_REQUIRED',
    'MiniMax Code is not signed in. Run `mcode login` or configure MINIMAX_API_KEY.',
  );
}

/**
 * Returns non-throwing normalized login status aligned with `verifyAuthReady`.
 */
export async function minimaxLoginStatus({
  home,
  env = process.env,
  region = null,
  apiKeyEnv = 'MINIMAX_API_KEY',
  executable = null,
  probeProviders = undefined,
  lang = null,
} = {}) {
  try {
    const ready = await verifyAuthReady({ home, env, apiKeyEnv, region, executable, probeProviders });
    if (ready.method === 'api_key' || ready.method === 'api_key_env') {
      return {
        state: 'signed_in',
        method: 'api_key',
        region: normalizeRegion(region) ?? ready.state.preferredRegion ?? null,
        label: 'MiniMax API Key',
      };
    }
    if (ready.method === 'oauth:cn') {
      return {
        state: 'signed_in',
        method: 'cn',
        region: 'cn',
        label: msg('MiniMax 账号（中国区）', 'MiniMax account (CN)', lang),
      };
    }
    if (ready.method === 'oauth:en') {
      return {
        state: 'signed_in',
        method: 'global',
        region: 'en',
        label: msg('MiniMax 账号（国际区）', 'MiniMax account (Global)', lang),
      };
    }
    if (ready.method.startsWith('provider:')) {
      const providerId = ready.method.slice('provider:'.length);
      return {
        state: 'signed_in',
        method: ready.method,
        region: null,
        label: msg(`自定义 Provider（${providerId}）`, `Custom provider (${providerId})`, lang),
      };
    }
    return { state: 'signed_in', method: ready.method, region: null, label: ready.method };
  } catch (error) {
    if (error?.code === 'MINIMAX_AUTH_REQUIRED') {
      return { state: 'signed_out', method: null, region: null, label: '' };
    }
    throw error;
  }
}

/**
 * Writes non-secret env-ref config.yaml (`apiKey: "${MINIMAX_API_KEY}"`) without storing the key on disk.
 */
export async function writeEnvRefConfigYaml(home, apiKeyVar = 'MINIMAX_API_KEY', environment = process.env) {
  if (!/^[A-Za-z_][A-Za-z0-9_]*$/.test(apiKeyVar)) throw minimaxError('INVALID_ARGUMENT', 'Invalid API key env var name.');
  const resolved = validateSafeMinimaxHome(home, environment);
  await mkdir(resolved, { recursive: true, mode: 0o700 });
  const file = path.join(resolved, 'config.yaml');
  const existing = await readFile(file, 'utf8').catch(() => '');
  let next = existing
    .replace(/^minimaxModelSource:.*(?:\r?\n)?/m, '')
    .replace(/^minimax_api:\s*(?:\r?\n[ \t]+[^\n]*)*(?:\r?\n)?/m, '')
    .trimEnd();
  if (next) next += '\n';
  next += `minimaxModelSource: minimax_api_key\nminimax_api:\n  apiKey: "\${${apiKeyVar}}"\n`;
  await writeFile(file, next, { mode: 0o600 });
  await chmod(file, 0o600).catch(() => {});
  return file;
}

export async function clearApiKeyConfigYaml(home, environment = process.env) {
  const file = path.join(validateSafeMinimaxHome(home, environment), 'config.yaml');
  let existing;
  try {
    existing = await readFile(file, 'utf8');
  } catch (error) {
    if (error?.code === 'ENOENT') return;
    throw error;
  }
  const next = existing
    .replace(/^minimaxModelSource:\s*minimax_api_key\s*(?:\r?\n)?/m, '')
    .replace(/^minimax_api:\s*(?:\r?\n[ \t]+[^\n]*)*(?:\r?\n)?/m, '');
  if (next === existing) return;
  await writeFile(file, next, { mode: 0o600 });
  await chmod(file, 0o600).catch(() => {});
}

export async function clearIsolatedOAuth(home, environment = process.env) {
  const resolved = validateSafeMinimaxHome(home, environment);
  await rm(path.join(resolved, 'auth'), { recursive: true, force: true });
  await rm(path.join(resolved, 'preferences', 'mcode-region.json'), { force: true });
}

export async function clearIsolatedAuth(home, environment = process.env) {
  const resolved = validateSafeMinimaxHome(home, environment);
  await clearApiKeyConfigYaml(resolved, environment);
  await clearIsolatedOAuth(resolved, environment);
}

/**
 * Switches isolated home into non-secret env-ref API key mode and removes conflicting OAuth state.
 */
export async function minimaxApplyApiKeyAuth(home, apiKeyVar = 'MINIMAX_API_KEY', environment = process.env) {
  const resolved = validateSafeMinimaxHome(home, environment);
  await clearIsolatedOAuth(resolved, environment);
  const configYamlPath = await writeEnvRefConfigYaml(resolved, apiKeyVar, environment);
  return { method: 'api_key', apiKeyEnv: apiKeyVar, configYamlPath };
}

/**
 * Verifies interactive OAuth sign-in wrote a fresh authenticated state before retiring `api_key` mode.
 */
export async function confirmMinimaxLogin({
  home,
  env = process.env,
  method,
  before = null,
  clearApiKeyConfig = true,
  lang = null,
} = {}) {
  if (method !== 'cn' && method !== 'global') {
    throw minimaxError('INVALID_ARGUMENT', `Unsupported interactive MiniMax login method: ${method}`);
  }
  const resolved = validateSafeMinimaxHome(home, env);
  const targetRegion = normalizeRegion(method);
  const after = await minimaxLoginFilesSnapshot(resolved, env);
  const regionFiles = new Set(minimaxLoginFiles(resolved, { region: targetRegion, env }));
  const prevByFile = new Map((before?.files ?? []).map(entry => [entry.file, entry]));

  const hasAuthState = after.state.oauthRegions.includes(targetRegion);
  const changed = before === null
    ? hasAuthState
    : after.files.some(entry => {
        if (!regionFiles.has(entry.file) || !entry.exists || entry.size <= 0) return false;
        const prev = prevByFile.get(entry.file);
        return !prev?.exists
          || entry.mtimeNs !== prev.mtimeNs
          || entry.size !== prev.size
          || (entry.digest !== null && entry.digest !== prev.digest);
      });

  if (!hasAuthState || !changed) {
    throw minimaxError(
      'LOGIN_UNCONFIRMED',
      msg(
        '登录命令已返回，但未确认写入新凭据；旧授权已保留，请重试或检查 MiniMax Code 登录状态。',
        'The sign-in command returned but a newly written credential could not be confirmed; the previous authorization was kept. Retry or check MiniMax Code sign-in status.',
        lang,
      ),
    );
  }

  if (clearApiKeyConfig) await clearApiKeyConfigYaml(resolved, env);
  await writePreferredRegion(resolved, targetRegion);
  const refreshedState = await readMinimaxAuthState(resolved, env);
  return { confirmed: true, method, region: targetRegion, state: refreshedState };
}

function runBestEffortLogoutCommand(executable, args, { env, timeoutMs = DEFAULT_CLI_TIMEOUT_MS, runCommand = null }) {
  if (typeof runCommand === 'function') {
    return Promise.resolve(runCommand(executable, args, { env, timeoutMs })).catch(() => null);
  }
  const command = spawnCommand(executable, args);
  return new Promise(resolve => {
    execFile(command.file, command.args, { env, timeout: timeoutMs, windowsHide: true, maxBuffer: 64 * 1024 }, () => resolve(null));
  });
}

/**
 * Signs out of MiniMax Code (best-effort remote revoke per active OAuth region,
 * local auth cleanup, and post-clear verification).
 */
export async function minimaxLogout({
  home,
  executable = null,
  env = process.env,
  region = null,
  apiKeyEnv = 'MINIMAX_API_KEY',
  runCommand = null,
  checkEnv = null,
  lang = null,
} = {}) {
  const resolved = validateSafeMinimaxHome(home, env);
  const before = await readMinimaxAuthState(resolved, env);
  if (executable && before.oauthRegions.length > 0) {
    for (const r of before.oauthRegions) {
      const regionEnv = buildMcodeEnv({ home: resolved, baseEnv: env, region: r, apiKeyEnv, includeApiKey: false });
      await runBestEffortLogoutCommand(executable, minimaxLogoutArgs(r), { env: regionEnv, runCommand });
    }
  }

  try {
    await clearIsolatedAuth(resolved, env);
  } catch (error) {
    throw minimaxError('LOGOUT_FAILED', error?.message ?? 'Failed to clear isolated MiniMax auth.');
  }

  const verifyEnv = checkEnv ?? buildMcodeEnv({ home: resolved, baseEnv: env, region, apiKeyEnv, includeApiKey: false });
  const after = await readMinimaxAuthState(resolved, verifyEnv);
  const status = await minimaxLoginStatus({ home: resolved, env: verifyEnv, region, apiKeyEnv, executable, lang });
  if (after.oauthRegions.length > 0 || after.inlineKeyPresent || after.modelSource === 'minimax_api_key' || status.state !== 'signed_out') {
    throw minimaxError(
      'LOGOUT_UNCONFIRMED',
      msg(
        '退出命令已返回，但 MiniMax Code 仍显示已登录；未确认退出。',
        'The sign-out command returned but MiniMax Code still reports signed in; sign-out is unconfirmed.',
        lang,
      ),
    );
  }
  return { ok: true, state: 'signed_out', clearedRegions: before.oauthRegions };
}

function parseSignInFlags(args) {
  let asJson = false;
  let noBrowser = false;
  const positionals = [];
  for (const arg of args) {
    if (arg === '--json') asJson = true;
    else if (arg === '--no-browser') noBrowser = true;
    else if (arg.startsWith('-')) return { invalidFlag: arg };
    else positionals.push(arg);
  }
  return { invalidFlag: null, asJson, noBrowser, positionals };
}

function spawnStreamingCommand(executable, args, { env, stdout, stderr, runCommand = null }) {
  if (typeof runCommand === 'function') {
    return Promise.resolve(runCommand(executable, args, { env, stdout, stderr }));
  }
  const command = spawnCommand(executable, args);
  return new Promise(resolve => {
    const child = spawn(command.file, command.args, {
      env,
      stdio: ['pipe', 'pipe', 'pipe'],
      windowsHide: false,
    });
    const forwardTerm = signal => {
      try { child.kill(signal); } catch { /* already gone */ }
    };
    process.on('SIGTERM', forwardTerm);
    process.on('SIGINT', forwardTerm);
    child.stdout?.on('data', chunk => stdout.write(chunk));
    child.stderr?.on('data', chunk => stderr.write(chunk));
    child.on('error', error => {
      process.off('SIGTERM', forwardTerm);
      process.off('SIGINT', forwardTerm);
      resolve({ code: 1, error });
    });
    child.on('close', (code, signal) => {
      process.off('SIGTERM', forwardTerm);
      process.off('SIGINT', forwardTerm);
      resolve({ code: typeof code === 'number' ? code : (signal ? 1 : 0) });
    });
  });
}

function exitCodeForError(code) {
  if (code === 'INVALID_ARGUMENT') return 2;
  if (code === 'LOGIN_UNCONFIRMED') return 4;
  if (code === 'CONFIG_INVALID' || code === 'MINIMAX_HOME_UNSAFE' || code === 'HOME_HARDLINK_UNSUPPORTED') return 5;
  return 1;
}

export async function runSignInCli(argv = process.argv.slice(2), {
  env = process.env,
  runCommand = null,
  stdout = process.stdout,
  stderr = process.stderr,
} = {}) {
  const parsedLang = parseCliLangArgs(argv, env);
  return runWithLang(parsedLang.lang, async () => {
    if (parsedLang.invalid !== null) {
      stderr.write(msg(
        `--lang 参数无效：${parsedLang.invalid}（支持 auto、zh-CN、en）。\n`,
        `Invalid --lang value: ${parsedLang.invalid} (supported: auto, zh-CN, en).\n`,
      ));
      return 2;
    }

    const parsed = parseSignInFlags(parsedLang.args);
    if (parsed.invalidFlag) {
      stderr.write(msg(`未知选项：${parsed.invalidFlag}\n`, `Unknown option: ${parsed.invalidFlag}\n`));
      return 2;
    }

    const [action, arg1, arg2] = parsed.positionals;
    const isLogin = action === 'login';
    const method = isLogin ? arg1 : null;
    const configFile = isLogin ? arg2 : arg1;
    const extraArg = isLogin ? parsed.positionals[3] : arg2;
    if (!action || !configFile || extraArg !== undefined || (isLogin && method !== 'cn' && method !== 'global')) {
      stderr.write(msg(
        '用法：sign-in.mjs [--lang auto|zh-CN|en] [--json] [--no-browser] <status|logout|write-env-ref|clear-api-key-mode|clear-auth> <config.json> | login <cn|global> <config.json>\n',
        'Usage: sign-in.mjs [--lang auto|zh-CN|en] [--json] [--no-browser] <status|logout|write-env-ref|clear-api-key-mode|clear-auth> <config.json> | login <cn|global> <config.json>\n',
      ));
      return 2;
    }

    if (!['status', 'logout', 'write-env-ref', 'clear-api-key-mode', 'clear-auth', 'login'].includes(action)) {
      stderr.write(msg(`未知认证子命令：${action}\n`, `Unknown auth action: ${action}\n`));
      return 2;
    }

    let redactor = secretRedactor(collectSecretValues({ envs: [env] }));
    try {
      let raw;
      try {
        raw = JSON.parse(await readFile(configFile, 'utf8'));
      } catch {
        throw minimaxError('CONFIG_INVALID', msg('接收端配置无法读取或 JSON 无效。', 'Receiver configuration is unreadable or invalid JSON.'));
      }
      const keyName = minimaxApiKeyEnvName(raw);
      const scrubEnv = [raw?.hub?.token_env, raw?.hub?.credential_env]
        .filter(name => typeof name === 'string' && name.trim());
      const customEnv = await readEffectiveCustomEnv({
        instanceConfigFile: configFile,
        globalConfigFile: globalCustomEnvConfigFileForInstance(configFile, env),
        declaredSecrets: [...scrubEnv, keyName],
        sensitiveNames: [...scrubEnv, keyName, 'MINIMAX_API_KEY'],
        env,
      });
      const mergedEnv = { ...env, ...(customEnv.values ?? {}) };
      redactor = secretRedactor(collectSecretValues({
        values: scrubEnv.map(name => mergedEnv[name]),
        envs: [mergedEnv],
      }));
      const { minimax } = minimaxSection(raw, mergedEnv);

      if (action === 'write-env-ref') {
        const applied = await minimaxApplyApiKeyAuth(minimax.home, minimax.apiKeyEnv ?? keyName, mergedEnv);
        if (parsed.asJson) stdout.write(`${JSON.stringify({ ok: true, ...applied })}\n`);
        return 0;
      }

      if (action === 'clear-api-key-mode') {
        await clearApiKeyConfigYaml(minimax.home, mergedEnv);
        if (parsed.asJson) stdout.write(`${JSON.stringify({ ok: true })}\n`);
        return 0;
      }

      if (action === 'clear-auth') {
        await clearIsolatedAuth(minimax.home, mergedEnv);
        if (parsed.asJson) stdout.write(`${JSON.stringify({ ok: true, state: 'signed_out' })}\n`);
        return 0;
      }

      if (action === 'logout') {
        const res = await minimaxLogout({
          home: minimax.home,
          executable: minimax.executable,
          env: mergedEnv,
          region: minimax.region,
          apiKeyEnv: minimax.apiKeyEnv ?? keyName,
          runCommand,
          checkEnv: buildMcodeEnv({
            home: minimax.home,
            baseEnv: env,
            region: minimax.region,
            apiKeyEnv: minimax.apiKeyEnv ?? keyName,
            includeApiKey: false,
            scrubEnv,
          }),
        });
        if (parsed.asJson) stdout.write(`${JSON.stringify(res)}\n`);
        return 0;
      }

      if (action === 'login') {
        await ensureIsolatedHome(minimax.home, mergedEnv);
        const loginEnv = buildMcodeEnv({
          home: minimax.home,
          baseEnv: mergedEnv,
          region: method,
          apiKeyEnv: minimax.apiKeyEnv ?? keyName,
          includeApiKey: false,
          scrubEnv,
        });
        const before = await minimaxLoginFilesSnapshot(minimax.home, loginEnv);
        const execResult = await spawnStreamingCommand(
          minimax.executable,
          minimaxLoginArgs(method, { noBrowser: parsed.noBrowser }),
          { env: loginEnv, stdout: parsed.asJson ? stderr : stdout, stderr, runCommand },
        );
        const childCode = typeof execResult === 'number' ? execResult : (execResult?.code ?? 1);
        if (childCode !== 0) {
          throw minimaxError('LOGIN_FAILED', msg('MiniMax Code 登录失败。', 'MiniMax Code sign-in failed.'));
        }
        const confirmed = await confirmMinimaxLogin({
          home: minimax.home,
          env: loginEnv,
          method,
          before,
        });
        if (parsed.asJson) stdout.write(`${JSON.stringify({ ok: true, method, region: confirmed.region })}\n`);
        return 0;
      }

      const mcodeEnv = buildMcodeEnv({
        home: minimax.home,
        baseEnv: mergedEnv,
        region: minimax.region,
        apiKeyEnv: minimax.apiKeyEnv,
        scrubEnv,
      });
      const status = await minimaxLoginStatus({
        home: minimax.home,
        env: mcodeEnv,
        region: minimax.region,
        apiKeyEnv: minimax.apiKeyEnv,
        executable: minimax.executable,
      });
      if (parsed.asJson) {
        stdout.write(`${JSON.stringify(status)}\n`);
      } else {
        stdout.write(`${status.state === 'signed_in' ? status.label : msg('未登录', 'Not signed in')}\n`);
      }
      return status.state === 'signed_in' ? 0 : 1;
    } catch (error) {
      const code = error?.code ?? (error instanceof SyntaxError ? 'CONFIG_INVALID' : 'AUTH_ERROR');
      const message = redactor(error?.message ?? String(error));
      if (parsed.asJson) {
        stdout.write(`${JSON.stringify({ ok: false, code, error: message })}\n`);
      }
      stderr.write(`${message}\n`);
      return exitCodeForError(code);
    }
  });
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  process.exitCode = await runSignInCli(process.argv.slice(2));
}
