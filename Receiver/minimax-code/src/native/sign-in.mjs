// Non-secret authentication status & isolated config.yaml helper for MiniMax Code.
// Never stores plaintext API keys inside config.yaml or prints secret values.
import { execFile } from 'node:child_process';
import { chmod, mkdir, readFile, rm, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { globalCustomEnvConfigFileForInstance, readEffectiveCustomEnv } from '../../../common/custom-env.mjs';
import { msg } from '../../../common/locale.mjs';
import { minimaxSection } from '../config.mjs';
import { buildMcodeEnv } from './environment.mjs';

const SAFE_ENV_VAR = /^\$\{([A-Za-z_][A-Za-z0-9_]*)\}$/;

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

/** Reads non-secret auth state from isolated home directory without inspecting token values. */
export async function readMinimaxAuthState(home, environment = process.env) {
  const resolved = path.resolve(home);
  const configPath = path.join(resolved, 'config.yaml');
  const configYaml = await readFile(configPath, 'utf8').catch(() => '');
  const modelSource = parseScalarYaml(configYaml, 'minimaxModelSource');
  const configuredApiKey = parseMinimaxApiSectionKey(configYaml);
  const envVarMatch = configuredApiKey ? SAFE_ENV_VAR.exec(configuredApiKey) : null;
  const apiKeyEnvName = envVarMatch ? envVarMatch[1] : null;
  const envKeyPresent = Boolean(apiKeyEnvName && typeof environment[apiKeyEnvName] === 'string' && environment[apiKeyEnvName].trim());
  const inlineKeyPresent = Boolean(configuredApiKey && !envVarMatch);

  const oauthRegions = [];
  for (const region of ['cn', 'en']) {
    const authStateFile = path.join(resolved, 'auth', 'prod', region, 'mcode-public', 'auth-state.json');
    try {
      const parsed = JSON.parse(await readFile(authStateFile, 'utf8'));
      if (parsed?.status === 'authenticated') oauthRegions.push(region);
    } catch { /* absent or malformed */ }
  }

  return {
    modelSource,
    apiKeyEnvName,
    envKeyPresent,
    inlineKeyPresent,
    oauthRegions,
  };
}

/** Runs `mcode provider list --json` cleanly inside the isolated environment (timeout bounded). */
export function probeProviderList({ executable, env, runCommand = null, timeoutMs = 8000 }) {
  if (typeof runCommand === 'function') return runCommand(executable, ['provider', 'list', '--json'], { env, timeoutMs });
  return new Promise(resolve => {
    const command = process.platform === 'win32' && /\.(cmd|bat)$/i.test(executable)
      ? { file: process.env.ComSpec || 'cmd.exe', args: ['/d', '/c', executable, 'provider', 'list', '--json'] }
      : /\.(js|mjs|cjs)$/i.test(executable)
        ? { file: process.execPath, args: [executable, 'provider', 'list', '--json'] }
        : { file: executable, args: ['provider', 'list', '--json'] };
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
export async function verifyAuthReady({ home, env, apiKeyEnv = 'MINIMAX_API_KEY', region = null, executable = null, probeProviders = null } = {}) {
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
    throw Object.assign(
      new Error(`Missing ${state.apiKeyEnvName ?? apiKeyEnv ?? 'MINIMAX_API_KEY'} for isolated MiniMax API key auth.`),
      { code: 'MINIMAX_AUTH_REQUIRED' },
    );
  }

  // Match OAuth region if pinned.
  const targetRegion = region === 'global' ? 'en' : region;
  if (state.oauthRegions.length > 0 && (!targetRegion || state.oauthRegions.includes(targetRegion))) {
    return { ready: true, method: `oauth:${targetRegion ?? state.oauthRegions[0]}`, state };
  }

  if (directEnvKey) {
    return { ready: true, method: 'api_key_env', state };
  }

  // Fallback check via `mcode provider list --json` for BYOK/custom providers in config.yaml.
  const providerList = probeProviders !== undefined
    ? probeProviders
    : executable
      ? await probeProviderList({ executable, env })
      : null;
  const activeByok = activeProviderFromList(providerList);
  if (activeByok) {
    return { ready: true, method: `provider:${activeByok}`, state };
  }

  throw Object.assign(
    new Error('MiniMax Code is not signed in. Run `mcode login` or configure MINIMAX_API_KEY.'),
    { code: 'MINIMAX_AUTH_REQUIRED' },
  );
}

/**
 * Writes non-secret env-ref config.yaml (`apiKey: "${MINIMAX_API_KEY}"`) without storing the key on disk.
 */
export async function writeEnvRefConfigYaml(home, apiKeyVar = 'MINIMAX_API_KEY') {
  if (!/^[A-Za-z_][A-Za-z0-9_]*$/.test(apiKeyVar)) throw new Error('Invalid API key env var name.');
  const resolved = path.resolve(home);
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

export async function clearApiKeyConfigYaml(home) {
  const file = path.join(path.resolve(home), 'config.yaml');
  const existing = await readFile(file, 'utf8').catch(() => null);
  if (existing === null) return;
  const next = existing
    .replace(/^minimaxModelSource:\s*minimax_api_key\s*(?:\r?\n)?/m, '')
    .replace(/^minimax_api:\s*(?:\r?\n[ \t]+[^\n]*)*(?:\r?\n)?/m, '');
  await writeFile(file, next, { mode: 0o600 });
  await chmod(file, 0o600).catch(() => {});
}

export async function clearIsolatedAuth(home) {
  await clearApiKeyConfigYaml(home);
  await rm(path.join(path.resolve(home), 'auth'), { recursive: true, force: true });
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const [action, configFile] = process.argv.slice(2);
  if (!action || !configFile) process.exit(2);
  const raw = JSON.parse(await readFile(configFile, 'utf8'));
  const keyName = raw?.minimax?.api_key_env ?? 'MINIMAX_API_KEY';
  const customEnv = await readEffectiveCustomEnv({
    instanceConfigFile: configFile,
    globalConfigFile: globalCustomEnvConfigFileForInstance(configFile, process.env),
    declaredSecrets: keyName ? [keyName] : [],
    sensitiveNames: keyName ? [keyName] : ['MINIMAX_API_KEY'],
    env: process.env,
  });
  const mergedEnv = { ...process.env, ...(customEnv.values ?? {}) };
  const { minimax } = minimaxSection(raw, mergedEnv);
  if (action === 'write-env-ref') {
    await writeEnvRefConfigYaml(minimax.home, minimax.apiKeyEnv ?? 'MINIMAX_API_KEY');
    process.exit(0);
  }
  if (action === 'clear-api-key-mode') {
    await clearApiKeyConfigYaml(minimax.home);
    process.exit(0);
  }
  if (action === 'clear-auth') {
    await clearIsolatedAuth(minimax.home);
    process.exit(0);
  }
  if (action === 'status') {
    const env = buildMcodeEnv({
      home: minimax.home,
      baseEnv: mergedEnv,
      region: minimax.region,
      apiKeyEnv: minimax.apiKeyEnv,
    });
    try {
      const readiness = await verifyAuthReady({
        home: minimax.home,
        env,
        apiKeyEnv: minimax.apiKeyEnv,
        region: minimax.region,
        executable: minimax.executable,
      });
      if (readiness.method === 'oauth:cn') process.stdout.write(msg('MiniMax 中国版账号\n', 'MiniMax CN account\n'));
      else if (readiness.method === 'oauth:en') process.stdout.write(msg('MiniMax Global 账号\n', 'MiniMax Global account\n'));
      else if (readiness.method.startsWith('api_key')) process.stdout.write('API Key\n');
      else process.stdout.write(`${readiness.method}\n`);
      process.exit(0);
    } catch {
      process.stdout.write(msg('未登录\n', 'Not signed in\n'));
      process.exit(1);
    }
  }
  process.exit(2);
}
