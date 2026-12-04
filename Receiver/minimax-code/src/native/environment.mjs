// Isolated environment construction for MiniMax Code (mcode) child processes.
import { mkdir, chmod, link, unlink, writeFile } from 'node:fs/promises';
import path from 'node:path';

/**
 * Ensures dedicated MINIMAX_DATA_DIR subdirectories exist and support hard links
 * (verified requirement in @minimax-ai/code@0.8.2 startup).
 */
export async function ensureIsolatedHome(home) {
  const resolved = path.resolve(home);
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
 * ~/.minimax / ~/.mavis dirs, clears MAVIS_DATA_DIR & MCODE_PROVIDER_API_KEY, and
 * only exposes MINIMAX_API_KEY from the configured env var reference.
 */
export function buildMcodeEnv({ home, baseEnv = process.env, region = null, apiKeyEnv = 'MINIMAX_API_KEY', includeApiKey = true, extraEnv = {} } = {}) {
  const resolved = path.resolve(home);
  const env = { ...baseEnv };
  delete env.MAVIS_DATA_DIR;
  delete env.MCODE_PROVIDER_API_KEY;
  delete env.MINIMAX_API_KEY;
  if (!includeApiKey && apiKeyEnv) delete env[apiKeyEnv];
  if (region === null || region === undefined) delete env.MAVIS_REGION;
  else env.MAVIS_REGION = region === 'global' ? 'en' : region;

  if (includeApiKey && apiKeyEnv && typeof baseEnv[apiKeyEnv] === 'string' && baseEnv[apiKeyEnv].trim()) {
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
