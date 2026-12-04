// Isolated environment construction for MiniMax Code (mcode) child processes.
import { mkdir, chmod, link, unlink, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { validateMinimaxHome } from '../config.mjs';

function isSelfIsolatedEnv(env, resolved) {
  return Boolean(env && typeof env === 'object'
    && env.MINIMAX_DATA_DIR === resolved
    && env.HOME === resolved
    && env.USERPROFILE === resolved
    && env.XDG_DATA_HOME === path.join(resolved, '.xdg-data')
    && env.XDG_CONFIG_HOME === path.join(resolved, '.xdg-config'));
}

/** Validates minimax.home against user/host environment without false-failing self-isolated mcode env objects. */
export function validateSafeMinimaxHome(home, environment = process.env) {
  const preResolved = path.resolve(String(home ?? ''));
  if (isSelfIsolatedEnv(environment, preResolved)) {
    const stripped = { ...environment };
    delete stripped.MINIMAX_DATA_DIR;
    delete stripped.HOME;
    delete stripped.USERPROFILE;
    delete stripped.XDG_DATA_HOME;
    delete stripped.XDG_CONFIG_HOME;
    return validateMinimaxHome(preResolved, { ...process.env, ...stripped });
  }
  return validateMinimaxHome(home, environment);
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
    if (/^HARNESSHUB_/i.test(key) || scrubSet.has(key.toUpperCase())) {
      delete env[key];
    }
  }
  delete env.MAVIS_DATA_DIR;
  delete env.MCODE_PROVIDER_API_KEY;
  delete env.MINIMAX_API_KEY;
  if (!includeApiKey && apiKeyEnv) delete env[apiKeyEnv];
  if (region === null || region === undefined) delete env.MAVIS_REGION;
  else env.MAVIS_REGION = region === 'global' ? 'en' : region;

  const canForwardKey = includeApiKey
    && apiKeyEnv
    && !/^HARNESSHUB_/i.test(apiKeyEnv)
    && !scrubSet.has(apiKeyEnv.toUpperCase());
  if (canForwardKey && typeof baseEnv[apiKeyEnv] === 'string' && baseEnv[apiKeyEnv].trim()) {
    env.MINIMAX_API_KEY = baseEnv[apiKeyEnv].trim();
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

  return env;
}
