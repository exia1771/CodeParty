// Connector configuration loader for the MiniMax Code ACP receiver.
// Secrets never live in config.json; only env var names are referenced.
import { lstatSync, realpathSync } from 'node:fs';
import { readFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { normalizePrices } from '../../common/cost-estimates.mjs';
import { globalCustomEnvConfigFileForInstance, readEffectiveCustomEnv } from '../../common/custom-env.mjs';
import { normalizeConfiguredBrowseRoots } from '../../common/endpoint-profile.mjs';
import { extensionSecretNames, loadExtensionDefinitions } from '../../common/extensions.mjs';
import { requireManagedHubScope } from '../../common/hub-auth-scope.mjs';
import { normalizeModels } from '../../common/runtime-settings.mjs';
import { collectSecretValues, secretRedactor } from '../../common/secret-redaction.mjs';
import { normalizeSharedBindings } from '../../common/shared-mcp.mjs';

const POLL_DEFAULTS = Object.freeze({
  inbox_ms: 2000,
  discovery_ms: 10000,
  backoff_ms: [1000, 2000, 5000, 10000, 30000],
  permission_timeout_ms: 600000,
  message_lookup_pages: 20,
});
const SAFE_ENV_NAME = /^[A-Za-z_][A-Za-z0-9_]*$/;
const CONTROL = /[\u0000-\u001f\u007f-\u009f]/;
const NATIVE_DEFAULT_DIRS = ['.minimax', '.mavis'];

function fail(message, code = 'CONFIG_INVALID') {
  return Object.assign(new Error(message), { code });
}

function normCase(value) {
  const normalized = path.normalize(path.resolve(value));
  return process.platform === 'win32' ? normalized.toLowerCase() : normalized;
}

export function isSubpathOrEqual(candidate, parent) {
  const target = normCase(candidate);
  const root = normCase(parent);
  const rel = path.relative(root, target);
  return rel === '' || (!rel.startsWith('..') && !path.isAbsolute(rel));
}

export function envGet(environment, key) {
  if (!environment || typeof environment !== 'object') return undefined;
  if (Object.hasOwn(environment, key)) return environment[key];
  if (process.platform !== 'win32') return undefined;
  const upper = key.toUpperCase();
  for (const [k, v] of Object.entries(environment)) {
    if (k.toUpperCase() === upper) return v;
  }
  return undefined;
}

export function osRealUserHome() {
  try {
    return os.userInfo()?.homedir || null;
  } catch {
    return null;
  }
}

export function resolveUserPath(value, environment = process.env) {
  if (typeof value !== 'string' || !value.trim() || CONTROL.test(value) || !value.isWellFormed()) {
    throw fail('Path setting must be a non-empty string.');
  }
  const homeDir = envGet(environment, 'HOME') || envGet(environment, 'USERPROFILE') || os.homedir();
  const expanded = value === '~'
    ? homeDir
    : value.startsWith('~/') || value.startsWith('~\\')
      ? path.join(homeDir, value.slice(2))
      : value;
  if (!path.isAbsolute(expanded) && !path.win32.isAbsolute(expanded)) {
    throw fail(`Path "${value}" must be absolute or start with ~/.`);
  }
  return path.normalize(expanded);
}

export function resolveRealPath(targetPath) {
  let cursor = path.resolve(targetPath);
  const tail = [];
  while (true) {
    try {
      lstatSync(cursor);
      const realBase = realpathSync(cursor);
      return tail.length ? path.join(realBase, ...tail.reverse()) : realBase;
    } catch {
      const parent = path.dirname(cursor);
      if (parent === cursor) return path.resolve(targetPath);
      tail.push(path.basename(cursor));
      cursor = parent;
    }
  }
}

function isProtectedUserNativeSegment(segment) {
  const lower = String(segment || '').toLowerCase();
  return NATIVE_DEFAULT_DIRS.some(prefix => lower === prefix || lower.startsWith(`${prefix}-`));
}

/** Reject any path whose lexical or real identity overlaps user home, ~/.minimax*, ~/.mavis*, or inherited data roots. */
export function validateMinimaxHome(homePath, environment = process.env, { checkOsHomedir = true } = {}) {
  const resolved = resolveUserPath(homePath, environment);
  const realResolved = resolveRealPath(resolved);
  const candidateTargets = [...new Set([resolved, realResolved])];

  const userHomeInputs = [
    envGet(environment, 'HOME'),
    envGet(environment, 'USERPROFILE'),
    ...(checkOsHomedir ? [os.homedir()] : []),
    osRealUserHome(),
  ].filter(Boolean);
  const userHomes = [...new Set(userHomeInputs.flatMap(raw => {
    const lex = path.resolve(raw);
    return [lex, resolveRealPath(lex)];
  }))];

  for (const userHome of userHomes) {
    for (const candidate of candidateTargets) {
      if (normCase(candidate) === normCase(userHome)) {
        throw fail('minimax.home must be dedicated to this receiver and must not equal user home.', 'MINIMAX_HOME_UNSAFE');
      }
      const rel = path.relative(normCase(userHome), normCase(candidate));
      if (rel && !rel.startsWith('..') && !path.isAbsolute(rel)) {
        const firstSeg = rel.split(path.sep)[0];
        if (isProtectedUserNativeSegment(firstSeg)) {
          throw fail('minimax.home must not point to user ~/.minimax* or ~/.mavis* directories.', 'MINIMAX_HOME_UNSAFE');
        }
      }
    }
  }

  for (const envVar of ['MINIMAX_DATA_DIR', 'MAVIS_DATA_DIR']) {
    const inherited = envGet(environment, envVar);
    if (typeof inherited !== 'string' || !inherited.trim()) continue;
    const inheritedLex = path.resolve(inherited);
    const inheritedTargets = [...new Set([inheritedLex, resolveRealPath(inheritedLex)])];
    for (const inh of inheritedTargets) {
      for (const candidate of candidateTargets) {
        if (isSubpathOrEqual(candidate, inh)) {
          throw fail(`minimax.home must not overlap inherited ${envVar}.`, 'MINIMAX_HOME_UNSAFE');
        }
      }
    }
  }
  return resolved;
}

export function normalizeRegion(value) {
  if (value === undefined || value === null || value === '') return null;
  if (value === 'cn') return 'cn';
  if (value === 'en' || value === 'global') return 'en';
  throw fail('minimax.region must be "cn", "en", "global", or null.');
}

function envRef(value, field, { required = false } = {}) {
  if (value === undefined || value === null) {
    if (required) throw fail(`${field} must name an environment variable.`);
    return null;
  }
  if (typeof value !== 'string' || !SAFE_ENV_NAME.test(value)) {
    throw fail(`${field} must be a valid environment variable name.`);
  }
  return value;
}

function nativeSetting(value, field, max, allowEmpty = false) {
  if (value === undefined || value === null) return null;
  if (typeof value !== 'string' || value.length > max || (!allowEmpty && !value.trim())
    || CONTROL.test(value) || !value.isWellFormed()) {
    throw fail(`${field} must be a bounded string or null.`);
  }
  return value;
}

function positiveInt(value, field, fallback) {
  if (value === undefined) return fallback;
  if (!Number.isInteger(value) || value <= 0) throw fail(`${field} must be a positive integer.`);
  return value;
}

function normalizeExecutable(value) {
  if (value === undefined || value === null) return 'mcode';
  if (typeof value !== 'string' || !value.trim() || value.length > 512 || CONTROL.test(value) || !value.isWellFormed()) {
    throw fail('minimax.executable must be a valid command name or absolute path.');
  }
  const trimmed = value.trim();
  if (trimmed.startsWith('~/') || trimmed.startsWith('~\\')) return resolveUserPath(trimmed);
  if (trimmed.includes('/') || trimmed.includes('\\')) {
    if (!path.isAbsolute(trimmed) && !path.win32.isAbsolute(trimmed)) {
      throw fail('minimax.executable with path separators must be an absolute path.');
    }
    return path.normalize(trimmed);
  }
  return trimmed;
}

function attachmentRoots(value) {
  if (value === undefined) return [];
  if (!Array.isArray(value) || value.length > 32) throw fail('attachment_read_roots must have at most 32 paths.');
  const result = [];
  for (const [index, item] of value.entries()) {
    const resolved = resolveUserPath(item);
    if (!path.isAbsolute(resolved) && !path.win32.isAbsolute(resolved)) {
      throw fail(`attachment_read_roots[${index}] must be absolute.`);
    }
    if (!result.includes(resolved)) result.push(resolved);
  }
  return result;
}

export const DEFAULT_CONTEXT_WINDOW_TOKENS = 1_000_000;

export function minimaxSection(raw, environment = process.env) {
  const section = raw.minimax;
  if (!section || typeof section !== 'object' || Array.isArray(section)) throw fail('minimax section is required.');
  const executable = normalizeExecutable(section.executable);
  if (!section.home) throw fail('minimax.home is required.');
  const home = validateMinimaxHome(section.home, environment);
  const workspace = section.workspace === undefined || section.workspace === null
    ? path.join(home, 'workspace')
    : resolveUserPath(section.workspace, environment);
  const region = normalizeRegion(section.region);
  const apiKeyEnv = envRef(section.api_key_env === undefined ? 'MINIMAX_API_KEY' : section.api_key_env, 'minimax.api_key_env');
  const model = nativeSetting(section.model, 'minimax.model', 512);
  const reasoningEffort = nativeSetting(section.reasoning_effort, 'minimax.reasoning_effort', 64, false);
  const { context_window_tokens: contextWindowTokens = DEFAULT_CONTEXT_WINDOW_TOKENS } = section;
  if (contextWindowTokens !== null && (!Number.isSafeInteger(contextWindowTokens) || contextWindowTokens <= 0)) {
    throw fail('minimax.context_window_tokens must be a positive integer or null.');
  }
  const stateDir = raw.state_dir ? resolveUserPath(raw.state_dir, environment) : path.join(home, 'connector-state');
  const attachmentReadRoots = attachmentRoots(raw.attachment_read_roots);
  return {
    stateDir,
    minimax: {
      executable,
      home,
      workspace,
      region,
      apiKeyEnv,
      model,
      reasoningEffort,
      contextWindowTokens,
      attachmentReadRoots,
    },
  };
}

export async function loadConfig(file, environment = process.env, { cloneSourceConfig = null, requireAuth = true } = {}) {
  let raw;
  try {
    raw = JSON.parse(await readFile(file, 'utf8'));
  } catch (error) {
    const redactor = secretRedactor(collectSecretValues({ envs: [environment] }));
    throw fail(`Cannot read ${file}: ${redactor(String(error?.message ?? 'Invalid configuration'))}`);
  }
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) throw fail('Configuration root must be a JSON object.');

  let experimental = null;
  if (raw.experimental !== undefined && raw.experimental !== null) {
    const value = raw.experimental;
    if (typeof value !== 'object' || Array.isArray(value)
      || Object.keys(value).some(key => !['note', 'accepted_at'].includes(key))) {
      throw fail('experimental must contain note and accepted_at only.');
    }
    experimental = {
      note: nativeSetting(value.note, 'experimental.note', 500),
      acceptedAt: nativeSetting(value.accepted_at, 'experimental.accepted_at', 64),
    };
  }

  let models = [];
  let prices = [];
  let extensions = [];
  let sharedMcpBindings = {};
  try { sharedMcpBindings = normalizeSharedBindings(raw.shared_mcp_bindings ?? {}); } catch { throw fail('shared_mcp_bindings is invalid.'); }
  try {
    extensions = await loadExtensionDefinitions(raw.extensions ?? [], { localOnly: true });
    extensionSecretNames(extensions, [raw.hub?.token_env, raw.hub?.credential_env]);
  } catch { throw fail('extensions contains invalid definitions.'); }
  try { models = normalizeModels(raw.models ?? [], 'minimax'); } catch { throw fail('models contains invalid model choices.'); }
  try { prices = normalizePrices(raw.prices ?? []); } catch { throw fail('prices contains invalid model prices.'); }

  const hub = raw.hub;
  if (!hub || typeof hub !== 'object' || Array.isArray(hub)) throw fail('hub is required.');
  const baseUrl = hub.base_url;
  if (!baseUrl) throw fail('hub.base_url is required.');
  let parsed;
  try { parsed = new URL(baseUrl); } catch { throw fail('hub.base_url must be an absolute URL.'); }
  if (!['http:', 'https:'].includes(parsed.protocol)) throw fail('hub.base_url must use http or https.');
  if (parsed.search || parsed.hash) throw fail('hub.base_url must not contain query or fragment.');
  requireManagedHubScope(baseUrl, environment);

  const tokenEnv = envRef(hub.token_env === undefined ? 'HARNESSHUB_TOKEN' : hub.token_env, 'hub.token_env');
  const credentialEnv = envRef(hub.credential_env === undefined ? 'HARNESSHUB_RECEIVER_CREDENTIAL' : hub.credential_env, 'hub.credential_env');
  const token = tokenEnv && environment[tokenEnv] ? environment[tokenEnv] : null;
  const credential = !token && credentialEnv && environment[credentialEnv] ? environment[credentialEnv] : null;
  const suggestedName = hub.suggested_name ?? null;
  if (suggestedName !== null && (typeof suggestedName !== 'string' || !suggestedName.trim() || suggestedName.trim().length > 64)) {
    throw fail('hub.suggested_name must be a non-empty string of at most 64 characters.');
  }
  let browseRoots = [];
  try { browseRoots = normalizeConfiguredBrowseRoots(hub.browse_roots); } catch (error) { throw fail(error.message); }

  const { stateDir, minimax } = minimaxSection(raw, environment);

  const poll = raw.poll ?? {};
  if (typeof poll !== 'object' || Array.isArray(poll)) throw fail('poll must be an object.');
  const backoff = poll.backoff_ms ?? POLL_DEFAULTS.backoff_ms;
  if (!Array.isArray(backoff) || backoff.length === 0 || !backoff.every(value => Number.isInteger(value) && value > 0)) {
    throw fail('poll.backoff_ms must be a non-empty array of positive integers.');
  }

  if (requireAuth && !token && !credential) {
    throw fail(`Neither ${tokenEnv} nor ${credentialEnv} is set in this environment.`, 'AUTH_MISSING');
  }

  const declaredSecrets = [
    ...(tokenEnv ? [tokenEnv] : []),
    ...(credentialEnv ? [credentialEnv] : []),
    ...(minimax.apiKeyEnv ? [minimax.apiKeyEnv] : []),
    ...extensionSecretNames(extensions, [tokenEnv, credentialEnv].filter(Boolean)),
  ];
  const customEnv = await readEffectiveCustomEnv({
    instanceConfigFile: cloneSourceConfig ?? file,
    globalConfigFile: globalCustomEnvConfigFileForInstance(cloneSourceConfig ?? file, environment),
    declaredSecrets,
    sensitiveNames: minimax.apiKeyEnv ? [minimax.apiKeyEnv] : ['MINIMAX_API_KEY'],
    env: environment,
  });

  const normalizedBaseUrl = parsed.origin + (parsed.pathname === '/' ? '' : parsed.pathname.replace(/\/$/, ''));
  return {
    configFile: path.resolve(file),
    experimental,
    models,
    prices,
    extensions,
    sharedMcpBindings,
    customEnv,
    hub: {
      baseUrl: normalizedBaseUrl,
      mode: token ? 'token' : 'discovery',
      token,
      tokenEnv,
      credential,
      credentialEnv,
      suggestedName: suggestedName?.trim() ?? null,
      browseRoots,
    },
    minimax: customEnv.secretValues.length ? { ...minimax, customSecretValues: customEnv.secretValues } : minimax,
    stateDir,
    poll: {
      inboxMs: positiveInt(poll.inbox_ms, 'poll.inbox_ms', POLL_DEFAULTS.inbox_ms),
      discoveryMs: positiveInt(poll.discovery_ms, 'poll.discovery_ms', POLL_DEFAULTS.discovery_ms),
      backoffMs: backoff,
      promptTimeoutMs: null,
      permissionTimeoutMs: positiveInt(poll.permission_timeout_ms, 'poll.permission_timeout_ms', POLL_DEFAULTS.permission_timeout_ms),
      messageLookupPages: positiveInt(poll.message_lookup_pages, 'poll.message_lookup_pages', POLL_DEFAULTS.message_lookup_pages),
    },
  };
}

export function configSummary(config) {
  const apiKeyEnv = config?.minimax?.apiKeyEnv ?? null;
  return {
    hubBaseUrl: config?.hub?.baseUrl ?? null,
    mode: config?.hub?.mode ?? null,
    executable: config?.minimax?.executable ?? null,
    home: config?.minimax?.home ?? null,
    workspace: config?.minimax?.workspace ?? null,
    region: config?.minimax?.region ?? null,
    apiKeyEnv,
    apiKeyPresent: Boolean(apiKeyEnv && process.env[apiKeyEnv]),
  };
}
