// Hub-owned, non-secret MCP definitions. Only native command bindings are local.
import { mkdir, open, readFile, rename, unlink, stat } from 'node:fs/promises';
import { randomUUID, createHash } from 'node:crypto';
import path from 'node:path';
import { normalizeExtensions, extensionSecretNames, extensionFault } from './extensions.mjs';

const uuid = value => typeof value === 'string' && value.length === 36 && /^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/i.test(value);
const plain = value => value && typeof value === 'object' && !Array.isArray(value);
const fault = () => extensionFault('SHARED_MCP_INVALID');
export const sharedExtensionId = (id, version) => `shared-mcp-${id.replaceAll('-', '').toLowerCase()}-v${version}`;
export const sharedCacheFile = stateDir => path.join(stateDir, 'shared-mcp-catalog.json');

export function normalizeSharedBindings(value = {}) {
  if (!plain(value) || Object.keys(value).length > 128) throw fault();
  const result = {};
  for (const [id, command] of Object.entries(value)) {
    if (!uuid(id) || typeof command !== 'string' || !command || command.length > 4096 || /[\u0000-\u001f\u007f-\u009f]/.test(command)
      || !command.isWellFormed() || !(path.isAbsolute(command) || path.win32.isAbsolute(command)) || Object.hasOwn(result, id.toLowerCase())) throw fault();
    result[id.toLowerCase()] = command;
  }
  return result;
}

export function normalizeSharedMcp(items = [], { teamId = null, protectedNames = [] } = {}) {
  if (!Array.isArray(items) || items.length > 128) throw fault();
  let selectedTeam = teamId?.toLowerCase() ?? null;
  const seen = new Set();
  const result = items.map(item => {
    if (!plain(item) || Object.keys(item).some(key => !['mcp_id', 'team_id', 'version', 'extension_id', 'display_name', 'description', 'enabled', 'definition_version', 'mcp'].includes(key))
      || !uuid(item.mcp_id) || !uuid(item.team_id) || !Number.isSafeInteger(item.version) || item.version < 1 || item.version > 2147483647
      || (item.enabled !== undefined && typeof item.enabled !== 'boolean')
      || (item.definition_version !== undefined && (typeof item.definition_version !== 'string' || !/^[a-f0-9]{64}$/.test(item.definition_version)))
      || item.extension_id !== sharedExtensionId(item.mcp_id, item.version) || seen.has(item.mcp_id.toLowerCase()) || !plain(item.mcp)) throw fault();
    selectedTeam ??= item.team_id.toLowerCase();
    if (item.team_id.toLowerCase() !== selectedTeam) throw fault();
    seen.add(item.mcp_id.toLowerCase());
    const raw = item.mcp;
    if (Object.keys(raw).some(key => !['transport', 'url', 'command', 'args', 'bearer_token_env', 'headers_env', 'env'].includes(key))) throw fault();
    let mcp;
    if (raw.transport === 'http') {
      if (raw.command != null || (raw.args?.length ?? 0) || Object.keys(raw.env ?? {}).length) throw fault();
      mcp = { transport: 'http', url: raw.url, ...(raw.bearer_token_env ? { bearer_token_env: raw.bearer_token_env } : {}), headers_env: raw.headers_env ?? {} };
    } else if (raw.transport === 'stdio') {
      if (raw.url != null || raw.bearer_token_env != null || Object.keys(raw.headers_env ?? {}).length) throw fault();
      mcp = { transport: 'stdio', command: raw.command ?? null, args: raw.args ?? [], env: raw.env ?? {} };
    } else throw fault();
    const definition = { extension_id: item.extension_id, kind: 'mcp', display_name: item.display_name,
      ...(item.description != null ? { description: item.description } : {}), mcp,
      shared_mcp_id: item.mcp_id.toLowerCase(), shared_team_id: selectedTeam, shared_version: item.version };
    const [normalized] = normalizeExtensions([definition]);
    extensionSecretNames([normalized], protectedNames);
    return { mcp_id: item.mcp_id.toLowerCase(), team_id: selectedTeam, version: item.version,
      extension_id: item.extension_id, display_name: normalized.display_name,
      ...(normalized.description ? { description: normalized.description } : {}),
      ...(item.enabled !== undefined ? { enabled: item.enabled } : {}),
      ...(item.definition_version !== undefined ? { definition_version: item.definition_version } : {}),
      mcp: normalized.mcp };
  });
  return result.sort((a, b) => a.extension_id < b.extension_id ? -1 : a.extension_id > b.extension_id ? 1 : 0);
}

export function sharedDefinitions(items, bindings = {}, { windowsNative = false, protectedNames = [], enabledOnly = false } = {}) {
  const normalizedBindings = normalizeSharedBindings(bindings);
  return normalizeSharedMcp(items, { protectedNames })
    .filter(item => !enabledOnly || item.enabled !== false)
    .map(item => {
    let mcp = item.mcp;
    if (mcp.transport === 'stdio') {
      const requested = normalizedBindings[item.mcp_id] ?? mcp.command;
      const usable = typeof requested === 'string' && (windowsNative
        ? path.win32.isAbsolute(requested) || /^\/mnt\/[a-z]\//i.test(requested)
        : path.isAbsolute(requested));
      mcp = { ...mcp, command: usable ? requested : null };
    }
    return { extension_id: item.extension_id, kind: 'mcp', display_name: item.display_name,
      ...(item.description ? { description: item.description } : {}), mcp,
      shared_mcp_id: item.mcp_id, shared_team_id: item.team_id, shared_version: item.version };
  });
}

export function stateDirOf(config) {
  const value = config?.state_dir ?? (config?.codex?.home ? path.join(config.codex.home, 'connector-state')
    : config?.dsh?.home ? path.join(config.dsh.home, 'connector-state')
      : config?.claude?.home ? path.join(config.claude.home, 'connector-state') : null);
  return typeof value === 'string' && path.isAbsolute(value) ? value : null;
}
const hubUrlOf = config => {
  try { const url = new URL(config.hub?.base_url); return url.origin + (url.pathname === '/' ? '' : url.pathname.replace(/\/$/, '')); }
  catch { return null; }
};
export async function readSharedMcpAuthStamp({ stateDir, configFile = null, authReferences = null }) {
  let config = null;
  if (!authReferences && configFile) try { config = JSON.parse(await readFile(configFile, 'utf8')); } catch { return null; }
  const tokenEnv = authReferences ? authReferences.tokenEnv : config?.hub?.token_env === null ? null : config?.hub?.token_env ?? 'HARNESSHUB_TOKEN';
  const credentialEnv = authReferences ? authReferences.credentialEnv : config?.hub?.credential_env === null ? null : config?.hub?.credential_env ?? 'HARNESSHUB_RECEIVER_CREDENTIAL';
  const manual = configFile ? path.join(path.dirname(configFile), 'token.env') : null;
  const manualNames = manual && tokenEnv ? await readFile(manual, 'utf8').then(value => value.split('\n')
    .map(line => line.match(/^([A-Za-z_][A-Za-z0-9_]*)=.+/)?.[1]).filter(Boolean), () => []) : [];
  const files = [manualNames.includes(tokenEnv) ? manual : null, path.join(stateDir, 'access-token')];
  for (const file of files.filter(Boolean)) {
    const info = await stat(file).catch(() => null);
    if (info?.isFile()) return { token_env: tokenEnv, credential_env: credentialEnv,
      source: file === manual ? 'manual-token' : 'generated-token', file: path.basename(file), modified_ms: info.mtimeMs, size: info.size };
  }
  return null;
}

export async function writeSharedMcpCache({ stateDir, hubUrl, hubInstanceId, connectorId, sharedMcp, configFile = null, authStamp = undefined }) {
  if (!path.isAbsolute(stateDir ?? '') || !uuid(hubInstanceId) || !uuid(connectorId)) throw fault();
  const shared = normalizeSharedMcp(sharedMcp);
  const envelope = { schema_version: 1, hub_url: hubUrl, hub_instance_id: hubInstanceId, connector_id: connectorId,
    shared_mcp: shared, auth_stamp: authStamp === undefined ? await readSharedMcpAuthStamp({ stateDir, configFile }) : authStamp };
  await mkdir(stateDir, { recursive: true, mode: 0o700 });
  const file = sharedCacheFile(stateDir), temporary = `${file}.${randomUUID()}.tmp`;
  try {
    const handle = await open(temporary, 'wx', 0o600);
    try { await handle.writeFile(JSON.stringify(envelope) + '\n'); await handle.sync(); } finally { await handle.close(); }
    await rename(temporary, file);
  } finally { await unlink(temporary).catch(() => {}); }
}

export async function readSharedMcpCache(config, { configFile = null, hubInstanceId = null, connectorId = null } = {}) {
  const stateDir = stateDirOf(config), hubUrl = hubUrlOf(config);
  if (!stateDir || !hubUrl) return [];
  try {
    const [cache, state] = await Promise.all([readFile(sharedCacheFile(stateDir), 'utf8').then(JSON.parse), readFile(path.join(stateDir, 'state.json'), 'utf8').then(JSON.parse)]);
    const currentHub = hubInstanceId ?? state.hubInstanceId;
    if (cache.schema_version !== 1 || cache.hub_url !== hubUrl || cache.hub_instance_id !== currentHub || !uuid(cache.connector_id)
      || connectorId && cache.connector_id !== connectorId || !cache.auth_stamp
      || JSON.stringify(cache.auth_stamp) !== JSON.stringify(await readSharedMcpAuthStamp({ stateDir, configFile }))) return [];
    const known = Object.values(state.bindings ?? {}).map(binding => binding.connectorId).filter(Boolean);
    if (known.length && !known.includes(cache.connector_id)) return [];
    return normalizeSharedMcp(cache.shared_mcp, { protectedNames: [config.hub?.token_env, config.hub?.credential_env] });
  } catch { return []; }
}

export const sharedBindingsVersion = value => createHash('sha256').update(JSON.stringify(Object.fromEntries(
  Object.entries(normalizeSharedBindings(value)).sort(([a], [b]) => a < b ? -1 : a > b ? 1 : 0)))).digest('hex');

export async function saveSharedBindings(file, bindings, expectedVersion) {
  const normalized = normalizeSharedBindings(bindings);
  if (typeof expectedVersion !== 'string' || expectedVersion.length !== 64 || !/^[a-f0-9]{64}$/.test(expectedVersion)) throw fault();
  const lockFile = `${file}.settings.lock`, temporary = `${file}.${randomUUID()}.tmp`;
  let lock;
  try { lock = await open(lockFile, 'wx', 0o600); }
  catch (error) { throw Object.assign(extensionFault(error.code === 'EEXIST' ? 'EXTENSIONS_CONFLICT' : 'EXTENSIONS_SAVE_FAILED'), { status: error.code === 'EEXIST' ? 409 : 400 }); }
  try {
    const config = JSON.parse(await readFile(file, 'utf8'));
    if (sharedBindingsVersion(config.shared_mcp_bindings ?? {}) !== expectedVersion) throw Object.assign(extensionFault('EXTENSIONS_CONFLICT'), { status: 409 });
    config.shared_mcp_bindings = normalized;
    const handle = await open(temporary, 'wx', 0o600);
    try { await handle.writeFile(JSON.stringify(config, null, 2) + '\n'); await handle.sync(); } finally { await handle.close(); }
    await rename(temporary, file);
  } finally { await unlink(temporary).catch(() => {}); await lock.close(); await unlink(lockFile).catch(() => {}); }
}

export async function combinedSecretNames(config, { configFile = null } = {}) {
  const shared = await readSharedMcpCache(config, { configFile });
  const definitions = sharedDefinitions(shared, config.shared_mcp_bindings ?? {}, {
    windowsNative: process.platform === 'win32' || /\.exe$/i.test(config.codex?.executable ?? '') });
  return extensionSecretNames([...(config.extensions ?? []), ...definitions], [config.hub?.token_env, config.hub?.credential_env]);
}
