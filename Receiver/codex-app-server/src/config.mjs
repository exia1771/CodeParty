// File configuration contains environment variable names, never credential values.
import { existsSync } from 'node:fs';
import { readdir, readFile, realpath, stat } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { normalizeModels } from '../../common/runtime-settings.mjs';
import { normalizePrices } from '../../common/cost-estimates.mjs';
import { validServiceTier } from '../../common/native-harness.mjs';
import { loadExtensionDefinitions, extensionSecretNames } from '../../common/extensions.mjs';
import { normalizeSharedBindings } from '../../common/shared-mcp.mjs';
import { requireManagedHubScope } from '../../common/hub-auth-scope.mjs';
import { resolveFollowedHome } from '../../common/native-home.mjs';
import { normalizeConfiguredBrowseRoots } from '../../common/endpoint-profile.mjs';
import { globalCustomEnvConfigFileForInstance, readEffectiveCustomEnv } from '../../common/custom-env.mjs';

function fail(message) { throw Object.assign(new Error(message), { code: 'CONFIG_INVALID' }); }
function object(value, field) {
  if (!value || typeof value !== 'object' || Array.isArray(value)) fail(`${field} must be an object.`);
  return value;
}
function keys(value, allowed, field) {
  if (Object.keys(value).some(key => !allowed.includes(key))) fail(`${field} contains an unsupported field.`);
}
function absolute(value, field) {
  if (typeof value !== 'string' || !value || value.includes('\0') || !path.isAbsolute(value)) fail(`${field} must be an absolute path.`);
  return path.normalize(value);
}
function envRef(value, field) {
  if (value === null) return null;
  if (typeof value !== 'string' || !/^[A-Za-z_][A-Za-z0-9_]*$/.test(value)) fail(`${field} must name an environment variable.`);
  return value;
}
function positive(value, field, fallback) {
  if (value === undefined) return fallback;
  if (!Number.isSafeInteger(value) || value <= 0) fail(`${field} must be a positive integer.`);
  return value;
}
function optionalText(value, field, max) {
  if (value === undefined || value === null) return null;
  if (typeof value !== 'string' || !value.trim() || value.trim().length > max || /[\u0000-\u001f\u007f]/.test(value)) fail(`${field} is invalid.`);
  return value.trim();
}
/** WSL running a Windows codex.exe: its paths must be Windows paths on a Windows drive. */
function windowsPath(value, field) {
  const match = /^\/mnt\/([a-z])(\/.*)?$/i.exec(value);
  if (!match) fail(`${field} must be on a Windows drive (/mnt/<drive>/...) when codex.executable is a Windows codex.exe.`);
  return `${match[1].toUpperCase()}:${(match[2] ?? '/').replaceAll('/', '\\')}`;
}
/**
 * WSL, judged by the kernel rather than by WSL_DISTRO_NAME / WSL_INTEROP: a systemd user service
 * has neither variable, yet can run Windows programs (checked 2026-10-24).
 */
export function detectWsl(environment = process.env) {
  if (process.platform !== 'linux') return false;
  if (environment.WSL_DISTRO_NAME || environment.WSL_INTEROP) return true;
  return existsSync('/proc/sys/fs/binfmt_misc/WSLInterop') || /microsoft/i.test(os.release());
}
export function isWindowsExecutable(executable, wsl = detectWsl()) {
  return process.platform === 'linux' && /\.exe$/i.test(executable) && wsl;
}
function experimentalNote(value) {
  if (value === undefined) return null;
  object(value, 'experimental');
  keys(value, ['note', 'accepted_at'], 'experimental');
  return { note: optionalText(value.note, 'experimental.note', 500), acceptedAt: optionalText(value.accepted_at, 'experimental.accepted_at', 64) };
}
/**
 * The Windows desktop app keeps each Codex build in OpenAI/Codex/bin/<hash>/ and may remove the old
 * one after an update. A configured path that is gone there means "the desktop app's codex": use
 * the newest build next to it instead of failing.
 */
export async function desktopExecutable(executable) {
  if (await stat(executable).then(() => true, () => false)) return { executable, moved: false };
  const match = /^(.*\/OpenAI\/Codex\/bin)\/[^/]+\/codex\.exe$/i.exec(executable.split(path.sep).join('/'));
  if (!match) return { executable, moved: false };
  const builds = [];
  for (const entry of await readdir(match[1], { withFileTypes: true }).catch(() => [])) {
    if (!entry.isDirectory()) continue;
    const candidate = path.join(match[1], entry.name, 'codex.exe');
    const info = await stat(candidate).catch(() => null);
    if (info) builds.push({ candidate, time: info.mtimeMs });
  }
  builds.sort((a, b) => b.time - a.time);
  return builds.length ? { executable: builds[0].candidate, moved: true } : { executable, moved: false };
}
async function canonical(directory) {
  const resolved = await realpath(directory).catch(() => path.resolve(directory));
  return process.platform === 'win32' ? resolved.toLowerCase() : resolved;
}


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

export async function loadConfig(file, environment = process.env, { wsl = detectWsl(environment) } = {}) {
  let raw;
  try { raw = JSON.parse(await readFile(file, 'utf8')); }
  catch { fail('Cannot read a valid JSON configuration.'); }
  object(raw, 'configuration');
  keys(raw, ['hub', 'codex', 'state_dir', 'poll', 'experimental', 'models', 'prices', 'extensions', 'shared_mcp_bindings',
    'attachment_read_roots', 'native_follow'], 'configuration');
  let sharedMcpBindings;
  try { sharedMcpBindings = normalizeSharedBindings(raw.shared_mcp_bindings ?? {}); } catch { fail('shared_mcp_bindings contains invalid local commands.'); }
  let extensions;
  try { extensions = await loadExtensionDefinitions(raw.extensions ?? [], { localOnly: true });
    extensionSecretNames(extensions, [raw.hub?.token_env, raw.hub?.credential_env]); } catch { fail('extensions contains invalid or unavailable definitions.'); }
  let models;
  try { models = normalizeModels(raw.models ?? [], 'codex'); } catch { fail('models contains invalid model choices.'); }
  const experimental = experimentalNote(raw.experimental);
  const attachmentReadRoots = attachmentRoots(raw.attachment_read_roots);
  let prices;
  try { prices = normalizePrices(raw.prices ?? []); } catch { fail('prices contains invalid model prices.'); }

  const hub = object(raw.hub, 'hub');
  keys(hub, ['base_url', 'token_env', 'credential_env', 'suggested_name', 'browse_roots'], 'hub');
  let parsed;
  try { parsed = new URL(hub.base_url); } catch { fail('hub.base_url must be an absolute URL.'); }
  if (!['http:', 'https:'].includes(parsed.protocol) || parsed.username || parsed.password || parsed.search || parsed.hash) fail('hub.base_url must be HTTP(S) without credentials, query or fragment.');
  requireManagedHubScope(hub.base_url, environment);
  const tokenEnv = envRef(hub.token_env === undefined ? 'HARNESSHUB_TOKEN' : hub.token_env, 'hub.token_env');
  const credentialEnv = envRef(hub.credential_env === undefined ? 'HARNESSHUB_RECEIVER_CREDENTIAL' : hub.credential_env, 'hub.credential_env');
  const token = tokenEnv ? environment[tokenEnv] || null : null;
  const credential = !token && credentialEnv ? environment[credentialEnv] || null : null;
  const suggestedName = optionalText(hub.suggested_name, 'hub.suggested_name', 64);
  let browseRoots;
  try { browseRoots = normalizeConfiguredBrowseRoots(hub.browse_roots); } catch (error) { fail(error.message); }
  const codex = object(raw.codex, 'codex');
  keys(codex, ['executable', 'home', 'workspace', 'model', 'reasoning_effort', 'sandbox', 'approval_policy', 'multi_agent',
    'service_tier', 'model_speeds', 'default_speed', 'concurrent_reasoning_summaries', 'context_window_tokens', 'auto_compact_token_limit'], 'codex');
  const located = await desktopExecutable(absolute(codex.executable, 'codex.executable'));
  const executable = located.executable;
  const privateHome = absolute(codex.home, 'codex.home');
  // The receiver's private home stays separate even when the user elects to follow a profile.
  const defaultHome = path.resolve(environment.HOME || environment.USERPROFILE || os.homedir(), '.codex');
  const currentHomes = [defaultHome, environment.CODEX_HOME].filter(value => typeof value === 'string' && value);
  const dedicatedHome = await canonical(privateHome);
  for (const currentHome of currentHomes) {
    if (dedicatedHome === await canonical(currentHome)) fail('codex.home must be a dedicated directory, separate from the current Codex home.');
  }
  // The Windows desktop app signs in under C:\Users\<name>\.codex; that home is the user's own.
  if (/^\/mnt\/[a-z]\/users\/[^/]+\/\.codex\/?$/i.test(dedicatedHome)) fail('codex.home must be a dedicated directory, separate from the current Codex home.');
  const workspace = absolute(codex.workspace, 'codex.workspace');
  // Fail closed: an untranslated codex.exe would ignore CODEX_HOME and use the user's own sign-in.
  if (process.platform === 'linux' && /\.exe$/i.test(executable) && !wsl) fail('codex.executable is a Windows codex.exe, which only runs under WSL.');
  const followedHome = await resolveFollowedHome(raw, 'codex');
  const home = followedHome ?? privateHome;
  const windows = isWindowsExecutable(executable, wsl)
    ? { home: windowsPath(home, followedHome ? 'native_follow.home' : 'codex.home'), workspace: windowsPath(workspace, 'codex.workspace') }
    : null;
  const model = optionalText(codex.model, 'codex.model', 128);
  // Available efforts belong to the selected model's native catalog, not a fixed receiver list.
  const reasoningEffort = optionalText(codex.reasoning_effort, 'codex.reasoning_effort', 64);
  const defaultSpeed = codex.default_speed ?? null;
  if (defaultSpeed !== null && !validServiceTier(defaultSpeed)) fail('codex.default_speed must be a valid service tier or null.');
  const contextWindowTokens = positive(codex.context_window_tokens ?? undefined, 'codex.context_window_tokens', null);
  const autoCompactTokenLimit = positive(codex.auto_compact_token_limit ?? undefined, 'codex.auto_compact_token_limit', null);
  // Codex sub-agents (`[features] multi_agent = true`, user 2026-11-07): on by default so long work can use helpers.
  if (codex.multi_agent !== undefined && typeof codex.multi_agent !== 'boolean') fail('codex.multi_agent must be true or false.');
  const multiAgent = codex.multi_agent ?? true;
  if (codex.concurrent_reasoning_summaries !== undefined && typeof codex.concurrent_reasoning_summaries !== 'boolean')
    fail('codex.concurrent_reasoning_summaries must be true or false.');
  if (codex.sandbox !== undefined && codex.sandbox !== 'read-only') fail('This prototype only supports codex.sandbox read-only.');
  if (codex.approval_policy !== undefined && codex.approval_policy !== 'on-request') fail('codex.approval_policy must be on-request.');
  const stateDir = absolute(raw.state_dir ?? path.join(privateHome, 'connector-state'), 'state_dir');
  const poll = object(raw.poll ?? {}, 'poll');
  keys(poll, ['inbox_ms', 'discovery_ms', 'backoff_ms', 'prompt_timeout_ms', 'permission_timeout_ms'], 'poll');
  const backoffMs = poll.backoff_ms ?? [1000, 2000, 5000, 10000, 30000];
  if (!Array.isArray(backoffMs) || !backoffMs.length || !backoffMs.every(value => Number.isSafeInteger(value) && value > 0)) fail('poll.backoff_ms must be a non-empty array of positive integers.');
  const normalizedPoll = {
    inboxMs: positive(poll.inbox_ms, 'poll.inbox_ms', 2000),
    discoveryMs: positive(poll.discovery_ms, 'poll.discovery_ms', 10000),
    backoffMs,
    // Accepted for configuration compatibility, but never limits native turns.
    promptTimeoutMs: null,
    permissionTimeoutMs: positive(poll.permission_timeout_ms, 'poll.permission_timeout_ms', 600000),
  };
  if (!token && !credential) throw Object.assign(new Error('A Hub access token or receiver credential environment variable is required.'), { code: 'AUTH_MISSING' });
  const customEnv = await readEffectiveCustomEnv({
    instanceConfigFile: file,
    globalConfigFile: globalCustomEnvConfigFileForInstance(file, environment),
    declaredSecrets: [tokenEnv, credentialEnv, ...extensionSecretNames(extensions, [tokenEnv, credentialEnv])],
    sensitiveNames: ['OPENAI_API_KEY'],
    env: environment,
  });
  return {
    hub: { baseUrl: parsed.origin + parsed.pathname.replace(/\/$/, ''), mode: token ? 'token' : 'discovery', token, tokenEnv, credential, credentialEnv, suggestedName, browseRoots },
    codex: { executable, home, workspace, model: followedHome ? null : model, reasoningEffort: followedHome ? null : reasoningEffort,
      sandbox: 'read-only', approvalPolicy: 'on-request', windows, multiAgent, attachmentReadRoots,
      concurrentReasoningSummaries: codex.concurrent_reasoning_summaries ?? false,
      ...(contextWindowTokens !== null ? { contextWindowTokens } : {}),
      ...(autoCompactTokenLimit !== null ? { autoCompactTokenLimit } : {}),
      ...(customEnv.names.length ? { customEnvNames: customEnv.names } : {}),
      ...(customEnv.secretValues.length ? { secretValues: customEnv.secretValues } : {}),
      ...(followedHome ? { followNative: true } : defaultSpeed !== null ? { defaultSpeed } : {}) },
    customEnv,
    executableMoved: located.moved,
    privateHome,
    stateDir,
    poll: normalizedPoll,
    experimental,
    models,
    extensions,
    sharedMcpBindings,
    prices,
    configFile: path.resolve(file),
  };
}
