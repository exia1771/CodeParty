import os from 'node:os';
import path from 'node:path';
import { HARNESS_LANGUAGE, normalizeLanguage } from '../contracts/errors.mjs';

const LOOPBACK_HOSTS = new Set(['127.0.0.1', 'localhost', '::1', '[::1]']);

/**
 * Extract `--flag value` from argv, matching `ServerSettings.Argument`.
 * Throws if the flag is provided without a value or followed immediately by another `--` flag.
 * @param {string[]} args
 * @param {string} key
 * @returns {string | null}
 */
export function readCliArgument(args, key) {
  const index = args.indexOf(key);
  if (index < 0) return null;
  if (index + 1 >= args.length || args[index + 1].startsWith('--')) {
    throw new Error(`A value is required for ${key}.`);
  }
  return args[index + 1];
}

/**
 * Strip `--lang <val>` or `--lang=<val>` from argv and resolve CLI locale (`zh-CN` | `en`).
 * Mirrors `ServiceText.InitializeCliLanguage`.
 * @param {string[]} args
 * @param {NodeJS.ProcessEnv} [env]
 * @returns {{ remainingArgs: string[], language: 'zh-CN' | 'en' }}
 */
export function resolveCliLanguage(args, env = process.env) {
  const remainingArgs = [];
  let explicitLang = null;

  for (let i = 0; i < args.length; i += 1) {
    if (args[i] === '--lang' && i + 1 < args.length) {
      explicitLang = args[++i];
      continue;
    }
    if (args[i].startsWith('--lang=')) {
      explicitLang = args[i].slice('--lang='.length);
      continue;
    }
    remainingArgs.push(args[i]);
  }

  return {
    remainingArgs,
    language: resolveLocaleValue(explicitLang, env),
  };
}

function resolveLocaleValue(explicitValue, env) {
  const norm = normalizeLanguage(explicitValue);
  if (norm) return norm;
  if (
    typeof explicitValue === 'string' &&
    explicitValue.trim().length > 0 &&
    !['auto', 'system'].includes(explicitValue.trim().toLowerCase())
  ) {
    return HARNESS_LANGUAGE.en;
  }

  for (const key of ['HARNESSHUB_LANG', 'LC_ALL', 'LC_MESSAGES', 'LANG']) {
    const raw = env[key];
    if (typeof raw !== 'string' || raw.trim().length === 0) continue;
    const envNorm = normalizeLanguage(raw);
    if (envNorm) return envNorm;
    if (!['auto', 'system'].includes(raw.trim().toLowerCase())) {
      return HARNESS_LANGUAGE.en;
    }
  }

  const intlLocale = Intl.DateTimeFormat().resolvedOptions().locale;
  return normalizeLanguage(intlLocale) ?? HARNESS_LANGUAGE.en;
}

/**
 * Resolve default platform Hub data directory matching `HarnessHubServerOptions.ResolveDataDirectory`.
 * @param {string | null | undefined} explicitDirectory
 * @param {{ platform?: NodeJS.Platform, env?: NodeJS.ProcessEnv }} [runtime]
 * @returns {string}
 */
export function resolveDataDirectory(explicitDirectory, runtime = {}) {
  if (typeof explicitDirectory === 'string' && explicitDirectory.trim().length > 0) {
    return path.resolve(explicitDirectory.trim());
  }

  const platform = runtime.platform ?? process.platform;
  const env = runtime.env ?? process.env;

  if (platform === 'win32') {
    const localAppData = env.LOCALAPPDATA?.trim()
      || (env.USERPROFILE?.trim() ? path.join(env.USERPROFILE.trim(), 'AppData', 'Local') : null);
    if (localAppData) return path.join(localAppData, 'HarnessHub');
  } else {
    const xdgData = env.XDG_DATA_HOME?.trim();
    if (xdgData) return path.join(xdgData, 'HarnessHub');
    const home = env.HOME?.trim() || os.homedir();
    if (home) return path.join(home, '.local', 'share', 'HarnessHub');
  }

  return path.join(os.tmpdir(), 'HarnessHub');
}

/**
 * Determine whether a parsed URL hostname refers to loopback (`127.0.0.1`, `localhost`, `::1`, or `127.*`).
 * @param {URL} url
 * @returns {boolean}
 */
export function isLoopbackHostname(url) {
  const host = url.hostname.toLowerCase();
  if (LOOPBACK_HOSTS.has(host)) return true;
  if (/^127\.(?:\d{1,3})\.(?:\d{1,3})\.(?:\d{1,3})$/.test(host)) {
    const octets = host.split('.').map(Number);
    return octets.every((n) => n >= 0 && n <= 255);
  }
  return false;
}

/**
 * Parse gateway / worker CLI flags & environment variables matching `ServerSettings.Parse`.
 * @param {string[]} args
 * @param {{ env?: NodeJS.ProcessEnv, platform?: NodeJS.Platform }} [runtime]
 */
export function parseServerSettings(args, runtime = {}) {
  const env = runtime.env ?? process.env;
  const platform = runtime.platform ?? process.platform;

  const rawDir = readCliArgument(args, '--data-dir') ?? env.HARNESSHUB_DATA_DIR ?? null;
  const hasExplicitDataDirectory = typeof rawDir === 'string' && rawDir.trim().length > 0;
  const dataDirectory = resolveDataDirectory(rawDir, { platform, env });

  const rawUrl = readCliArgument(args, '--urls')
    ?? env.HARNESSHUB_SERVER_URL
    ?? 'http://127.0.0.1:5617';

  let parsedUrl;
  try {
    parsedUrl = new URL(rawUrl);
  } catch {
    throw new Error('Configure one absolute HTTP(S) listener URL.');
  }

  if (
    (parsedUrl.protocol !== 'http:' && parsedUrl.protocol !== 'https:') ||
    parsedUrl.username !== '' ||
    parsedUrl.password !== '' ||
    parsedUrl.pathname !== '/' ||
    parsedUrl.search !== '' ||
    parsedUrl.hash !== ''
  ) {
    throw new Error('Configure one absolute HTTP(S) listener URL.');
  }

  if (parsedUrl.protocol === 'http:' && !isLoopbackHostname(parsedUrl)) {
    throw new Error('Non-loopback listeners require HTTPS and a configured server certificate.');
  }

  const tokenFile = path.resolve(
    readCliArgument(args, '--desktop-token-file')
      ?? env.HARNESSHUB_DESKTOP_TOKEN_FILE
      ?? path.join(dataDirectory, 'desktop-access-token'),
  );

  const rawDecisionKeyFile = readCliArgument(args, '--decision-secret-key-file')
    ?? env.HARNESSHUB_DECISION_SECRET_KEY_FILE
    ?? null;
  const decisionSecretKeyFile = rawDecisionKeyFile && rawDecisionKeyFile.trim().length > 0
    ? rawDecisionKeyFile.trim()
    : null;

  const rawKeyVaultFile = readCliArgument(args, '--key-vault-secret-key-file')
    ?? env.HARNESSHUB_KEY_VAULT_SECRET_KEY_FILE
    ?? null;
  const keyVaultSecretKeyFile = rawKeyVaultFile && rawKeyVaultFile.trim().length > 0
    ? rawKeyVaultFile.trim()
    : null;

  const rawHosts = readCliArgument(args, '--allowed-hosts')
    ?? env.HARNESSHUB_ALLOWED_HOSTS
    ?? `127.0.0.1;localhost;[::1];${parsedUrl.hostname}`;

  const seenHosts = new Set();
  const allowedHosts = [];
  for (const part of rawHosts.split(';')) {
    const trimmed = part.trim();
    if (!trimmed) continue;
    const lower = trimmed.toLowerCase();
    if (!seenHosts.has(lower)) {
      seenHosts.add(lower);
      allowedHosts.push(trimmed);
    }
  }

  return Object.freeze({
    serverUrl: rawUrl.replace(/\/+$/, ''),
    dataDirectory,
    tokenFile,
    allowedHosts,
    hasExplicitDataDirectory,
    decisionSecretKeyFile,
    keyVaultSecretKeyFile,
    isWorker: args.includes('--tenant-worker'),
  });
}

function isInsideDirectory(candidatePath, directoryPath, platform = process.platform) {
  const normCandidate = path.resolve(candidatePath).replace(/[\\/]+$/, '');
  const normDir = path.resolve(directoryPath).replace(/[\\/]+$/, '');
  const a = platform === 'win32' ? normCandidate.toLowerCase() : normCandidate;
  const b = platform === 'win32' ? normDir.toLowerCase() : normDir;
  return a === b || a.startsWith(b + path.sep);
}

function requireDataDirectoryParent(dataDirectory) {
  const resolved = path.resolve(dataDirectory);
  const parsed = path.parse(resolved);
  const parent = path.dirname(resolved);
  if (resolved === parsed.root || !parent || parent === resolved) {
    throw new Error('Secret protection keys require a tenant data directory with a parent directory.');
  }
  return resolved;
}

function resolveSiblingKeyPath(dataDirectory, explicitFile, defaultFolderName, label, platform = process.platform) {
  const resolvedDataDir = requireDataDirectoryParent(dataDirectory);
  if (explicitFile && explicitFile.trim().length > 0) {
    const explicitPath = path.resolve(explicitFile.trim());
    if (isInsideDirectory(explicitPath, resolvedDataDir, platform)) {
      throw new Error(`${label} must be stored outside the tenant data directory.`);
    }
    return explicitPath;
  }

  const parent = path.dirname(resolvedDataDir);
  const dirName = path.basename(resolvedDataDir) || 'harnesshub';
  const candidate = path.join(parent, defaultFolderName, `${dirName}.key`);
  if (isInsideDirectory(candidate, resolvedDataDir, platform)) {
    throw new Error(`${label} must be stored outside the tenant data directory.`);
  }
  return candidate;
}

/**
 * Resolve Decision credential protection key path (never inside `dataDirectory`).
 * Mirrors `HarnessHubServerOptions.ResolveDecisionSecretKeyPath`.
 * @param {string} dataDirectory
 * @param {string | null | undefined} explicitDecisionKeyFile
 * @param {NodeJS.Platform} [platform]
 * @returns {string}
 */
export function resolveDecisionSecretKeyPath(dataDirectory, explicitDecisionKeyFile, platform = process.platform) {
  return resolveSiblingKeyPath(
    dataDirectory,
    explicitDecisionKeyFile,
    'harnesshub-decision-keys',
    'The Decision credential key',
    platform,
  );
}

/**
 * Resolve Key Vault protection key path (never inside `dataDirectory` and never overlapping Decision keys).
 * Mirrors `HarnessHubServerOptions.ResolveKeyVaultSecretKeyPath`.
 * @param {string} dataDirectory
 * @param {string | null | undefined} explicitKeyVaultKeyFile
 * @param {string | null | undefined} explicitDecisionKeyFile
 * @param {NodeJS.Platform} [platform]
 * @returns {string}
 */
export function resolveKeyVaultSecretKeyPath(
  dataDirectory,
  explicitKeyVaultKeyFile,
  explicitDecisionKeyFile,
  platform = process.platform,
) {
  const resolvedDataDir = requireDataDirectoryParent(dataDirectory);
  const keyVaultPath = resolveSiblingKeyPath(
    resolvedDataDir,
    explicitKeyVaultKeyFile,
    'harnesshub-key-vault-keys',
    'The Key Vault protection key',
    platform,
  );

  const parent = path.dirname(resolvedDataDir);
  const defaultDecisionDir = path.join(parent, 'harnesshub-decision-keys');
  if (isInsideDirectory(keyVaultPath, defaultDecisionDir, platform)) {
    throw new Error('The Key Vault protection key must be separate from Decision credential keys.');
  }

  if (explicitDecisionKeyFile && explicitDecisionKeyFile.trim().length > 0) {
    const decisionPath = path.resolve(explicitDecisionKeyFile.trim());
    if (
      isInsideDirectory(keyVaultPath, decisionPath, platform) ||
      isInsideDirectory(decisionPath, keyVaultPath, platform)
    ) {
      throw new Error('The Key Vault protection key must not share a file with Decision credentials.');
    }
  }

  return keyVaultPath;
}
