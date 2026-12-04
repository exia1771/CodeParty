// Connector configuration. Secrets never live in the file: it only names the
// environment variables that carry the Hub token or receiver credential and the
// DeepSeek API key.
import { readFile } from 'node:fs/promises';
import path from 'node:path';
import { normalizeModels } from '../../common/runtime-settings.mjs';
import { normalizePrices } from '../../common/cost-estimates.mjs';
import { loadExtensionDefinitions, extensionSecretNames } from '../../common/extensions.mjs';
import { normalizeSharedBindings } from '../../common/shared-mcp.mjs';
import { normalizeFollow } from '../../common/native-harness.mjs';
import { requireManagedHubScope } from '../../common/hub-auth-scope.mjs';
import { normalizeConfiguredBrowseRoots } from '../../common/endpoint-profile.mjs';
import { globalCustomEnvConfigFileForInstance, readEffectiveCustomEnv } from '../../common/custom-env.mjs';

const POLL_DEFAULTS = { inbox_ms: 2000, discovery_ms: 10000, backoff_ms: [1000, 2000, 5000, 10000, 30000] };

function fail(message) {
  const error = new Error(message);
  error.code = 'CONFIG_INVALID';
  throw error;
}

function absolute(value, field) {
  if (typeof value !== 'string' || value.length === 0) fail(`${field} must be a non-empty string.`);
  const expanded = value.startsWith('~/') ? path.join(process.env.HOME ?? '', value.slice(2)) : value;
  if (!path.isAbsolute(expanded)) fail(`${field} must be an absolute path.`);
  return path.normalize(expanded);
}

/**
 * Quota balance endpoint (receiver-quotas). HTTPS only, except an explicit loopback HTTP
 * origin for tests; credentials, query and fragment would leak the API key or change the
 * meaning of the request, so they are rejected.
 */
function balanceEndpoint(value, field) {
  if (value === undefined || value === null) return 'https://api.deepseek.com/user/balance';
  if (typeof value !== 'string') fail(`${field} must be an absolute URL.`);
  let url;
  try { url = new URL(value); } catch { fail(`${field} must be an absolute URL.`); }
  const loopback = ['127.0.0.1', 'localhost', '::1', '[::1]'].includes(url.hostname);
  if (url.protocol !== 'https:' && !(url.protocol === 'http:' && loopback)) fail(`${field} must use HTTPS (loopback HTTP is allowed for tests).`);
  if (url.username || url.password || url.search || url.hash) fail(`${field} must not carry credentials, a query or a fragment.`);
  return url.href;
}

function envRef(value, field, { required }) {
  if (value === undefined || value === null) {
    if (required) fail(`${field} must name an environment variable; no secret belongs in this file.`);
    return null;
  }
  if (typeof value !== 'string' || !/^[A-Za-z_][A-Za-z0-9_]*$/.test(value)) fail(`${field} must be an environment variable name.`);
  return value;
}

function positive(value, field, fallback) {
  if (value === undefined) return fallback;
  if (!Number.isInteger(value) || value <= 0) fail(`${field} must be a positive integer.`);
  return value;
}

function nativeSetting(value, field, max, allowEmpty = false) {
  if (value === undefined || value === null) return null;
  if (typeof value !== 'string' || value.length > max || (!allowEmpty && !value.trim())
      || /[\u0000-\u001f\u007f-\u009f]/.test(value) || !value.isWellFormed()) {
    fail(`${field} must be a bounded native option value or null.`);
  }
  return value;
}

/**
 * The DSH launch settings and state directory, without the Hub or credential checks, so the native
 * adapter (src/native-cli.mjs) can start DSH exactly as the connector does. With `native_follow` the
 * followed DSH setup supplies keys from its own store, so the model key variable may be unset.
 */

function attachmentRoots(value) {
  if (value === undefined) return [];
  if (!Array.isArray(value) || value.length > 32) fail('attachment_read_roots must be an array of at most 32 absolute paths.');
  const result = [];
  for (const [index, item] of value.entries()) {
    if (typeof item !== 'string' || !item.trim() || /[\u0000-\u001f\u007f]/.test(item)) {
      fail(`attachment_read_roots[${index}] must be a non-empty absolute path.`);
    }
    if (!path.isAbsolute(item) && !path.win32.isAbsolute(item)) fail(`attachment_read_roots[${index}] must be absolute.`);
    const normalized = path.normalize(item);
    if (!result.includes(normalized)) result.push(normalized);
  }
  return result;
}

export function dshSection(raw, environment = process.env) {
  const dsh = raw.dsh ?? fail('dsh is required.');
  const executable = absolute(dsh.executable, 'dsh.executable');
  const home = absolute(dsh.home, 'dsh.home');
  const workspace = dsh.workspace === undefined ? path.join(home, 'workspace') : absolute(dsh.workspace, 'dsh.workspace');
  const profile = dsh.profile ?? 'acp';
  if (typeof profile !== 'string' || !/^[a-z0-9-]+$/.test(profile)) fail('dsh.profile must be a simple profile name.');
  const model = nativeSetting(dsh.model, 'dsh.model', 512);
  const reasoningEffort = nativeSetting(dsh.reasoning_effort, 'dsh.reasoning_effort', 128, true);
  // The Hub no longer keeps model keys (receiver-discovery §6): the receiver holds its own.
  const apiKeySource = dsh.api_key_source ?? 'env';
  if (apiKeySource === 'hub') {
    fail('dsh.api_key_source "hub" is no longer supported: set it to "env" and store the key with scripts/service.sh dsh-acp secret.');
  }
  if (apiKeySource !== 'env') fail('dsh.api_key_source must be "env".');
  const apiKeyEnv = envRef(dsh.api_key_env ?? 'DEEPSEEK_API_KEY', 'dsh.api_key_env', { required: true });
  let follow;
  try { follow = normalizeFollow(raw.native_follow); } catch { fail('native_follow must be null or { "home": <absolute path>, "profile": <profile name> }.'); }
  if (!environment[apiKeyEnv] && !follow) {
    const error = new Error(
      `未配置 ${apiKeyEnv}，也未启用跟随本机 DSH 配置。请在接收端的「环境变量」或「密钥」中填写 ${apiKeyEnv}，或启用跟随本机配置。`,
    );
    error.code = 'AUTH_MISSING';
    error.detail = `No ${apiKeyEnv} in the launch environment and native_follow is off. Set ${apiKeyEnv} under Environment Variables or Keys, or enable following the local DSH setup.`;
    throw error;
  }
  const extraEnv = dsh.extra_env ?? {};
  if (typeof extraEnv !== 'object' || Array.isArray(extraEnv)) fail('dsh.extra_env must be an object.');
  for (const [key, value] of Object.entries(extraEnv)) {
    if (typeof value !== 'string') fail(`dsh.extra_env.${key} must be a string.`);
  }

  const stateDir = absolute(raw.state_dir ?? path.join(home, 'connector-state'), 'state_dir');
  const attachmentReadRoots = attachmentRoots(raw.attachment_read_roots);
  return {
    stateDir,
    dsh: {
      executable,
      home,
      workspace,
      profile,
      model,
      reasoningEffort,
      apiKeyEnv,
      apiKeyOptional: Boolean(follow),
      follow,
      followDir: stateDir,
      extraEnv,
      attachmentReadRoots,
      guard: dsh.stdout_guard ?? 'tagged',
      guardTags: dsh.guard_tags ?? ['[llm-deepseek-account]'],
    },
  };
}

export async function loadConfig(file, environment = process.env, { cloneSourceConfig = null } = {}) {
  let raw;
  try {
    raw = JSON.parse(await readFile(file, 'utf8'));
  } catch (error) {
    fail(`Cannot read ${file}: ${error.message}`);
  }
  if (raw === null || typeof raw !== 'object' || Array.isArray(raw)) fail('The configuration root must be an object.');
  let experimental = null;
  if (raw.experimental !== undefined) {
    const value = raw.experimental;
    if (!value || typeof value !== 'object' || Array.isArray(value)
      || Object.keys(value).some(key => !['note', 'accepted_at'].includes(key))) fail('experimental must contain note and accepted_at metadata only.');
    experimental = { note: nativeSetting(value.note, 'experimental.note', 500),
      acceptedAt: nativeSetting(value.accepted_at, 'experimental.accepted_at', 64) };
  }
  let extensions;
  let sharedMcpBindings;
  try { sharedMcpBindings = normalizeSharedBindings(raw.shared_mcp_bindings ?? {}); } catch { fail('shared_mcp_bindings contains invalid local commands.'); }
  try { extensions = await loadExtensionDefinitions(raw.extensions ?? [], { localOnly: true });
    extensionSecretNames(extensions, [raw.hub?.token_env, raw.hub?.credential_env]); } catch { fail('extensions contains invalid or unavailable definitions.'); }
  let models;
  try { models = normalizeModels(raw.models ?? []); } catch { fail('models contains invalid model choices.'); }

  let prices;
  try { prices = normalizePrices(raw.prices ?? []); } catch { fail('prices contains invalid model prices.'); }

  const hub = raw.hub ?? fail('hub is required.');
  const baseUrl = hub.base_url ?? fail('hub.base_url is required.');
  let parsed;
  try {
    parsed = new URL(baseUrl);
  } catch {
    fail('hub.base_url must be an absolute URL.');
  }
  if (!['http:', 'https:'].includes(parsed.protocol)) fail('hub.base_url must be http or https.');
  if (parsed.search || parsed.hash) fail('hub.base_url must not carry a query or fragment.');
  requireManagedHubScope(baseUrl, environment);
  // An access token means the friend already exists; otherwise the team's receiver credential
  // announces this installation until someone adds it as a friend (receiver-discovery §3).
  const tokenEnv = envRef(hub.token_env ?? 'HARNESSHUB_TOKEN', 'hub.token_env', { required: false });
  const credentialEnv = envRef(hub.credential_env ?? 'HARNESSHUB_RECEIVER_CREDENTIAL', 'hub.credential_env', { required: false });
  const token = environment[tokenEnv] || null;
  const credential = token ? null : environment[credentialEnv] || null;
  const suggestedName = hub.suggested_name ?? null;
  let browseRoots;
  try { browseRoots = normalizeConfiguredBrowseRoots(hub.browse_roots); } catch (error) { fail(error.message); }
  if (suggestedName !== null && (typeof suggestedName !== 'string' || suggestedName.trim().length === 0 || suggestedName.trim().length > 64)) {
    fail('hub.suggested_name must be a string of 1-64 characters.');
  }

  const { dsh: dshLaunch, stateDir } = dshSection(raw, environment);

  const quotas = raw.quotas ?? {};
  if (typeof quotas !== 'object' || Array.isArray(quotas)) fail('quotas must be an object.');
  const balanceUrl = balanceEndpoint(quotas.balance_url, 'quotas.balance_url');
  const staleAfterSeconds = quotas.stale_after_seconds === undefined ? 900 : quotas.stale_after_seconds;
  if (!Number.isInteger(staleAfterSeconds) || staleAfterSeconds < 60 || staleAfterSeconds > 86400) {
    fail('quotas.stale_after_seconds must be an integer from 60 to 86400.');
  }
  const quotaEnabled = quotas.enabled === undefined ? true : quotas.enabled;
  if (typeof quotaEnabled !== 'boolean') fail('quotas.enabled must be a boolean.');
  const poll = raw.poll ?? {};
  if (typeof poll !== 'object' || Array.isArray(poll)) fail('poll must be an object.');
  const backoff = poll.backoff_ms ?? POLL_DEFAULTS.backoff_ms;
  if (!Array.isArray(backoff) || backoff.length === 0 || !backoff.every(value => Number.isInteger(value) && value > 0)) {
    fail('poll.backoff_ms must be a non-empty array of positive integers.');
  }

  // Checked last so that a broken file reports CONFIG_INVALID rather than a missing credential.
  if (!token && !credential) {
    const error = new Error(`Neither ${tokenEnv} (access token) nor ${credentialEnv} (receiver credential) is set in this environment.`);
    error.code = 'AUTH_MISSING';
    throw error;
  }

  // The clone inherits the instance's environment and uses the same secret metadata for redaction.
  const customEnv = await readEffectiveCustomEnv({
    instanceConfigFile: cloneSourceConfig ?? file,
    globalConfigFile: globalCustomEnvConfigFileForInstance(cloneSourceConfig ?? file, environment),
    declaredSecrets: [tokenEnv, credentialEnv, dshLaunch.apiKeyEnv, ...extensionSecretNames(extensions, [tokenEnv, credentialEnv])],
    sensitiveNames: [dshLaunch.apiKeyEnv],
    env: environment,
  });

  return {
    experimental,
    models,
    extensions,
    sharedMcpBindings,
    prices,
    quotas: { enabled: quotaEnabled, balanceUrl, staleAfterSeconds },
    configFile: path.resolve(file),
    customEnv,
    hub: {
      baseUrl: parsed.origin + (parsed.pathname === '/' ? '' : parsed.pathname.replace(/\/$/, '')),
      mode: token ? 'token' : 'discovery',
      token,
      tokenEnv,
      credential,
      credentialEnv,
      suggestedName: suggestedName?.trim() ?? null,
      browseRoots,
    },
    dsh: customEnv.secretValues.length ? { ...dshLaunch, customSecretValues: customEnv.secretValues } : dshLaunch,
    stateDir,
    poll: {
      inboxMs: positive(poll.inbox_ms, 'poll.inbox_ms', POLL_DEFAULTS.inbox_ms),
      discoveryMs: positive(poll.discovery_ms, 'poll.discovery_ms', POLL_DEFAULTS.discovery_ms),
      backoffMs: backoff,
      // Legacy prompt_timeout_ms is ignored: thinking/execution has no deadline.
      promptTimeoutMs: null,
      permissionTimeoutMs: positive(poll.permission_timeout_ms, 'poll.permission_timeout_ms', 600000),
      messageLookupPages: positive(poll.message_lookup_pages, 'poll.message_lookup_pages', 20),
    },
  };
}
