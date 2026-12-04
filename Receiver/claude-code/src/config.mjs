// File configuration contains environment variable names, never credential values.
// Same layout as the Codex receiver's configuration, with a `claude` section instead of `codex`.
import { readFile, realpath } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { normalizeModels } from '../../common/runtime-settings.mjs';
import { normalizePrices } from '../../common/cost-estimates.mjs';
import { loadExtensionDefinitions, extensionSecretNames } from '../../common/extensions.mjs';
import { normalizeSharedBindings } from '../../common/shared-mcp.mjs';
import { requireManagedHubScope } from '../../common/hub-auth-scope.mjs';
import { resolveFollowedHome } from '../../common/native-home.mjs';
import { normalizeConfiguredBrowseRoots } from '../../common/endpoint-profile.mjs';
import { globalCustomEnvConfigFileForInstance, readEffectiveCustomEnv } from '../../common/custom-env.mjs';
import { CLAUDE_HARNESS } from './harness.mjs';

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
function experimentalNote(value) {
  if (value === undefined) return null;
  object(value, 'experimental');
  keys(value, ['note', 'accepted_at'], 'experimental');
  return { note: optionalText(value.note, 'experimental.note', 500), acceptedAt: optionalText(value.accepted_at, 'experimental.accepted_at', 64) };
}
async function canonical(directory) {
  const resolved = path.resolve(directory);
  try { return await realpath(resolved); }
  catch (error) {
    const parent = path.dirname(resolved);
    return error.code === 'ENOENT' && parent !== resolved
      ? path.join(await canonical(parent), path.basename(resolved)) : resolved;
  }
}

function inside(root, candidate) {
  const relative = path.relative(root, candidate);
  return relative === '' || (!path.isAbsolute(relative) && relative !== '..' && !relative.startsWith(`..${path.sep}`));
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

export async function loadConfig(file, environment = process.env) {
  let raw;
  try { raw = JSON.parse(await readFile(file, 'utf8')); }
  catch { fail('Cannot read a valid JSON configuration.'); }
  object(raw, 'configuration');
  keys(raw, ['hub', 'claude', 'state_dir', 'poll', 'experimental', 'models', 'prices', 'extensions', 'shared_mcp_bindings', 'attachment_read_roots', 'native_follow'], 'configuration');
  let sharedMcpBindings;
  try { sharedMcpBindings = normalizeSharedBindings(raw.shared_mcp_bindings ?? {}); } catch { fail('shared_mcp_bindings contains invalid local commands.'); }
  let extensions;
  try { extensions = await loadExtensionDefinitions(raw.extensions ?? [], { localOnly: true });
    extensionSecretNames(extensions, [raw.hub?.token_env, raw.hub?.credential_env]); } catch { fail('extensions contains invalid or unavailable definitions.'); }
  let models;
  try { models = normalizeModels(raw.models ?? []); } catch { fail('models contains invalid model choices.'); }
  let prices;
  try { prices = normalizePrices(raw.prices ?? []); } catch { fail('prices contains invalid model prices.'); }
  const experimental = experimentalNote(raw.experimental);
  const attachmentReadRoots = attachmentRoots(raw.attachment_read_roots);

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

  const claude = object(raw.claude, 'claude');
  keys(claude, ['executable', 'home', 'workspace', 'model', 'reasoning_effort', 'sandbox_auto_allow', 'workspace_approval_mode'], 'claude');
  // Backward-compatible input only: the Hub permission button now owns the
  // strategy. NativeRuntime diagnoses and ignores a legacy acceptEdits override.
  const workspaceApprovalMode = claude.workspace_approval_mode === undefined ? 'auto' : claude.workspace_approval_mode;
  if (!['auto', 'acceptEdits'].includes(workspaceApprovalMode)) {
    fail('claude.workspace_approval_mode must be auto or acceptEdits.');
  }
  if (claude.sandbox_auto_allow !== undefined && typeof claude.sandbox_auto_allow !== 'boolean') {
    fail('claude.sandbox_auto_allow must be a boolean.');
  }
  const sandboxAutoAllow = claude.sandbox_auto_allow ?? false;
  // null: the Claude Code binary the Agent SDK bundles; otherwise an absolute path to a claude binary.
  const executable = claude.executable === undefined || claude.executable === null ? null : absolute(claude.executable, 'claude.executable');
  if (executable && /\.exe$/i.test(executable)) fail('claude.executable must be a Linux claude binary; a Windows claude.exe is not supported.');
  const home = absolute(claude.home, 'claude.home');
  const followedHome = await resolveFollowedHome(raw, 'claude');
  // The receiver's private home remains separate even when Claude is launched with a local profile.
  const userHome = environment.HOME || os.homedir();
  const currentHomes = [path.join(userHome, '.claude'), userHome, environment.CLAUDE_CONFIG_DIR].filter(value => typeof value === 'string' && value);
  const dedicatedHome = await canonical(home);
  for (const current of currentHomes) {
    if (dedicatedHome === await canonical(current)) fail('claude.home must be a dedicated directory, separate from the current Claude Code configuration.');
  }
  const workspace = absolute(claude.workspace, 'claude.workspace');
  const model = optionalText(claude.model, 'claude.model', 128);
  if (model === 'default') fail('claude.model: leave it null for Claude Code\'s default model.');
  const reasoningEffort = optionalText(claude.reasoning_effort, 'claude.reasoning_effort', 64);
  const stateDir = absolute(raw.state_dir ?? path.join(home, 'connector-state'), 'state_dir');
  if (followedHome) {
    const local = await canonical(followedHome);
    if (inside(local, dedicatedHome) || inside(local, await canonical(stateDir))) {
      fail('The receiver home and state directory must be outside the followed Claude Code configuration.');
    }
  }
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
    sensitiveNames: ['ANTHROPIC_API_KEY', 'CLAUDE_CODE_OAUTH_TOKEN'],
    env: environment,
  });
  return {
    harness: CLAUDE_HARNESS,
    hub: { baseUrl: parsed.origin + parsed.pathname.replace(/\/$/, ''), mode: token ? 'token' : 'discovery', token, tokenEnv, credential, credentialEnv, suggestedName, browseRoots },
    // scrubEnv: the receiver's own Hub secrets are never passed to Claude Code (whose shell the model drives).
    claude: { executable, home, workspace, model: followedHome ? null : model, reasoningEffort: followedHome ? null : reasoningEffort,
      sandboxAutoAllow, workspaceApprovalMode, windows: null, attachmentReadRoots,
      ...(customEnv.names.length ? { customEnvNames: customEnv.names } : {}),
      ...(customEnv.secretValues.length ? { secretValues: customEnv.secretValues } : {}),
      scrubEnv: [tokenEnv, credentialEnv].filter(Boolean), ...(followedHome ? { followedHome } : {}) },
    customEnv,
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
