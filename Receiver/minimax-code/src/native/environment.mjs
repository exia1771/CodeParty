// Isolated environment construction for MiniMax Code (mcode) child processes.
import { mkdir, chmod, link, unlink, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { configureNodeCompileCache } from '../../../common/native-command.mjs';
import { envGet, resolveRealPath, validateMinimaxHome } from '../config.mjs';

const SELF_ISOLATED_KEYS = new Set([
  'MINIMAX_DATA_DIR',
  'HOME',
  'USERPROFILE',
  'XDG_DATA_HOME',
  'XDG_CONFIG_HOME',
]);

const MANAGED_ENV_UPPER = new Set([
  ...SELF_ISOLATED_KEYS,
  'APPDATA',
  'LOCALAPPDATA',
  'MCODE_DISABLE_TELEMETRY',
  'DO_NOT_TRACK',
  'MAVIS_REGION',
  'MAVIS_DATA_DIR',
  'MCODE_PROVIDER_API_KEY',
  'MINIMAX_API_KEY',
]);

function sameNormalizedPath(a, b) {
  if (!a || !b) return false;
  const norm = value => {
    const res = path.normalize(path.resolve(String(value)));
    return process.platform === 'win32' ? res.toLowerCase() : res;
  };
  return norm(a) === norm(b) || norm(resolveRealPath(a)) === norm(resolveRealPath(b));
}

function isSelfIsolatedEnv(env, resolved) {
  if (!env || typeof env !== 'object') return false;
  return envGet(env, 'MCODE_DISABLE_TELEMETRY') === '1'
    && sameNormalizedPath(envGet(env, 'MINIMAX_DATA_DIR'), resolved)
    && sameNormalizedPath(envGet(env, 'HOME'), resolved)
    && sameNormalizedPath(envGet(env, 'USERPROFILE'), resolved)
    && sameNormalizedPath(envGet(env, 'XDG_DATA_HOME'), path.join(resolved, '.xdg-data'))
    && sameNormalizedPath(envGet(env, 'XDG_CONFIG_HOME'), path.join(resolved, '.xdg-config'));
}

function stripSelfIsolatedKeys(env) {
  const out = {};
  for (const [k, v] of Object.entries(env ?? {})) {
    if (!SELF_ISOLATED_KEYS.has(k.toUpperCase())) out[k] = v;
  }
  return out;
}

/** Validates minimax.home against real OS/host environment, allowing child supervisors running inside a buildMcodeEnv environment. */
export function validateSafeMinimaxHome(home, environment = process.env) {
  const preResolved = path.resolve(String(home ?? ''));
  const envIsIsolated = isSelfIsolatedEnv(environment, preResolved);
  const procIsIsolated = isSelfIsolatedEnv(process.env, preResolved);
  const checkOsHomedir = !procIsIsolated;

  if (envIsIsolated) {
    const stripped = stripSelfIsolatedKeys(environment);
    const hostEnv = procIsIsolated
      ? stripped
      : { ...process.env, ...stripped };
    return validateMinimaxHome(preResolved, hostEnv, { checkOsHomedir });
  }
  return validateMinimaxHome(home, environment, { checkOsHomedir });
}

/**
 * Ensures dedicated MINIMAX_DATA_DIR subdirectories exist and support hard links
 * (verified requirement in @minimax-ai/code@0.8.2 startup).
 */
export async function ensureIsolatedHome(home, environment = process.env) {
  const resolved = validateSafeMinimaxHome(home, environment);
  const dirs = [
    resolved,
    path.join(resolved, '.xdg-data'),
    path.join(resolved, '.xdg-config'),
    path.join(resolved, '.appdata'),
    path.join(resolved, '.localappdata'),
  ];
  for (const dir of dirs) {
    await mkdir(dir, { recursive: true, mode: 0o700 });
    await chmod(dir, 0o700).catch(() => {});
  }
  validateSafeMinimaxHome(resolved, environment);
  const probeSrc = path.join(resolved, `.hardlink-probe-${process.pid}-${Date.now()}`);
  const probeDst = `${probeSrc}.link`;
  try {
    await writeFile(probeSrc, 'ok', { mode: 0o600 });
    await link(probeSrc, probeDst);
  } catch (error) {
    throw Object.assign(
      new Error(`Isolated minimax.home must support hard links (${error.code ?? error.message}).`),
      { code: 'HOME_HARDLINK_UNSUPPORTED' },
    );
  } finally {
    await unlink(probeDst).catch(() => {});
    await unlink(probeSrc).catch(() => {});
  }
  return resolved;
}

/**
 * Builds the isolated environment passed to `mcode`. Prevents leakage into user
 * ~/.minimax / ~/.mavis dirs, clears MAVIS vars, MCODE_PROVIDER_API_KEY, HARNESSHUB_*
 * and configured Hub credential vars, and forwards only configured apiKeyEnv.
 */
export function buildMcodeEnv({
  home,
  baseEnv = process.env,
  executable = null,
  stateDir = null,
  region = null,
  apiKeyEnv = 'MINIMAX_API_KEY',
  includeApiKey = true,
  scrubEnv = [],
  extraEnv = {},
} = {}) {
  const resolved = validateSafeMinimaxHome(home, baseEnv);
  const env = { ...baseEnv };
  const scrubSet = new Set(
    (Array.isArray(scrubEnv) ? scrubEnv : [])
      .filter(name => typeof name === 'string' && name.trim())
      .map(name => name.trim().toUpperCase()),
  );
  for (const key of Object.keys(env)) {
    const upper = key.toUpperCase();
    if (/^HARNESSHUB_/i.test(key) || scrubSet.has(upper) || MANAGED_ENV_UPPER.has(upper)) {
      delete env[key];
    }
  }
  if (!includeApiKey && apiKeyEnv) {
    const targetUpper = apiKeyEnv.toUpperCase();
    for (const key of Object.keys(env)) {
      if (key === apiKeyEnv || (process.platform === 'win32' && key.toUpperCase() === targetUpper)) {
        delete env[key];
      }
    }
  }
  if (region === null || region === undefined) delete env.MAVIS_REGION;
  else env.MAVIS_REGION = region === 'global' ? 'en' : region;

  const canForwardKey = includeApiKey
    && apiKeyEnv
    && !/^HARNESSHUB_/i.test(apiKeyEnv)
    && !scrubSet.has(apiKeyEnv.toUpperCase());
  const rawApiKey = canForwardKey ? envGet(baseEnv, apiKeyEnv) : undefined;
  if (typeof rawApiKey === 'string' && rawApiKey.trim()) {
    env.MINIMAX_API_KEY = rawApiKey.trim();
  }

  Object.assign(env, {
    MINIMAX_DATA_DIR: resolved,
    HOME: resolved,
    USERPROFILE: resolved,
    XDG_DATA_HOME: path.join(resolved, '.xdg-data'),
    XDG_CONFIG_HOME: path.join(resolved, '.xdg-config'),
    APPDATA: path.join(resolved, '.appdata'),
    LOCALAPPDATA: path.join(resolved, '.localappdata'),
    MCODE_DISABLE_TELEMETRY: '1',
    DO_NOT_TRACK: '1',
  }, extraEnv);

  configureNodeCompileCache(env, executable, stateDir);
  return env;
}
