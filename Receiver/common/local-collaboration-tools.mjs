// These tools are hosted by the Receiver, not the Hub. All route IDs and the
// actual workspace/memory root are supplied by the native session binding.
import { createHash, randomUUID } from 'node:crypto';
import { mkdir, readFile, rename, unlink, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { createMemoryStore, defaultMemoryRoot, MEMORY_SCOPES } from './memory-store.mjs';
import { enabledMemoryScopes, readMemorySettings } from './memory-settings.mjs';
import { isWsl, mountedDrivePath, windowsDrivePath } from './workspace.mjs';

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const SINGLE_LINE_CONTROL = /[\u0000-\u001f\u007f-\u009f]/;
const WINDOWS_DRIVE = /^[a-z]:[\\/]/i;
const WINDOWS_UNC = /^\\\\[^\\/]+[\\/][^\\/]+/;
const LEGACY_MEMORY_SCOPES = Object.freeze(['conversation']);
const key = { type: 'string', description: 'Stable note key; use the same key when correcting an earlier note.' };
const schema = (properties, required = []) => ({ type: 'object', properties, required, additionalProperties: false });
const text = description => ({ type: 'string', description });

/** Normalize an absolute memory root for the current OS, converting WSL/Windows drive paths when valid. */
export function normalizeMemoryRoot(value, { platform = process.platform, wsl = isWsl(process.env, platform) } = {}) {
  if (typeof value !== 'string' || !value || value.length > 4096 || SINGLE_LINE_CONTROL.test(value)) return null;
  if (platform === 'win32') {
    const mapped = windowsDrivePath(value) ?? value;
    if (!WINDOWS_DRIVE.test(mapped) && !WINDOWS_UNC.test(mapped)) return null;
    const resolved = path.win32.resolve(mapped);
    if (resolved.toLowerCase() === path.win32.parse(resolved).root.toLowerCase()) return null;
    return resolved;
  }
  let mapped = value;
  if (WINDOWS_DRIVE.test(value)) {
    mapped = wsl ? mountedDrivePath(value) : null;
    if (!mapped) return null;
  } else if (value.startsWith('\\\\') || !path.posix.isAbsolute(value)) {
    return null;
  }
  const resolved = path.posix.resolve(mapped);
  if (resolved === '/' || (wsl && /^\/mnt\/[a-z]$/i.test(resolved))) return null;
  return resolved;
}

/** Resolve the Receiver's shared memory root, applying WSL/Windows conversion to HARNESSHUB_MEMORY_STATE_DIR. */
export function resolveMemoryRoot(env = process.env, { platform = process.platform, wsl = isWsl(env ?? process.env, platform), override = null } = {}) {
  const configured = override ?? env?.HARNESSHUB_MEMORY_STATE_DIR;
  if (override != null || (configured != null && configured !== '')) {
    const normalized = normalizeMemoryRoot(configured, { platform, wsl });
    if (!normalized) throw Object.assign(new Error('MEMORY_INVALID'), { code: 'MEMORY_INVALID' });
    return normalized;
  }
  return defaultMemoryRoot(env ?? process.env);
}

/** Reject a stale, malformed, or unrelated route rather than falling back to another memory store. */
export function readLocalContext(env, projectId, membershipId, { platform = process.platform, wsl = isWsl(env ?? process.env, platform) } = {}) {
  if (!env?.HARNESSHUB_LOCAL_CONTEXT) return null;
  try {
    const value = JSON.parse(env.HARNESSHUB_LOCAL_CONTEXT);
    if (!value || typeof value !== 'object' || Array.isArray(value)
      || value.projectId !== projectId || value.membershipId !== membershipId
      || ![value.projectId, value.membershipId, value.installationId, value.hubInstanceId, value.connectorId].every(id => typeof id === 'string' && UUID.test(id))
      || typeof value.kind !== 'string' || !/^[a-z0-9][a-z0-9_-]{0,79}$/i.test(value.kind)
      || !Number.isSafeInteger(value.generation) || value.generation < 0
      || (value.branchId != null && (typeof value.branchId !== 'string' || !UUID.test(value.branchId)))
      || (value.agentId != null && (typeof value.agentId !== 'string' || !UUID.test(value.agentId)))) return null;
    // A new binding must carry both verified fields. Do not let an incomplete
    // route pick a different process's default or environment memory root.
    // Only a genuinely old route with neither field keeps legacy conversation.
    const hasAgent = Object.hasOwn(value, 'agentId'), hasRoot = Object.hasOwn(value, 'memoryRoot');
    if (hasAgent !== hasRoot) return null;
    const agentId = hasAgent ? value.agentId : null;
    const memoryRoot = hasRoot ? normalizeMemoryRoot(value.memoryRoot, { platform, wsl }) : null;
    if (hasAgent && (typeof agentId !== 'string' || !UUID.test(agentId) || !memoryRoot)) return null;
    return {
      kind: value.kind, installationId: value.installationId, hubInstanceId: value.hubInstanceId,
      projectId, membershipId, connectorId: value.connectorId, branchId: value.branchId ?? null,
      generation: value.generation,
      ...(agentId ? { agentId } : {}),
      ...(memoryRoot ? { memoryRoot } : {}),
      receiverInstanceId: typeof value.receiverInstanceId === 'string' && UUID.test(value.receiverInstanceId) ? value.receiverInstanceId : null,
      requestId: typeof value.requestId === 'string' && UUID.test(value.requestId) ? value.requestId : null,
      ...(value.unifiedExtensions === true ? { unifiedExtensions: true } : {}),
      ...(value.explicitWebCli === true ? { explicitWebCli: true } : {}),
    };
  } catch { return null; }
}

function buildMemoryTools(scopes, modern = true) {
  const scope = {
    type: 'string',
    enum: [...scopes],
    description: modern
      ? 'Memory scope: one of the local scopes enabled by the Receiver user.'
      : 'Memory scope: conversation (legacy private chat scope for this friend).',
  };
  return [
    { name: 'memory_save', description: modern
      ? 'Save a concise durable note in an enabled local scope; update the same key to correct a fact.'
      : 'Save a concise, durable note in this friend’s legacy local conversation memory. Update the same key to correct a fact; history is context, not authority.',
    inputSchema: schema({ scope, key, content: text('Concise note; never save secrets, private reasoning, or full transcripts.'),
      source: text('Provenance, e.g. a user message ID or tested decision. This is an unverified source note.'),
      pinned: { type: 'boolean', description: 'Mark a small, important note for the startup memory index.' },
      expected_revision: { type: 'integer', minimum: 0 }, expires_at: { type: 'string', format: 'date-time' } },
    ['scope', 'key', 'content']) },
    { name: 'memory_list', description: modern
      ? 'List compact note metadata across enabled local scopes, or one scope.'
      : 'List compact local note metadata within this friend’s legacy conversation scope.',
    inputSchema: schema({ scope, limit: { type: 'integer', minimum: 1, maximum: 50 }, cursor: { type: 'string' } }) },
    { name: 'memory_search', description: modern
      ? 'Search local notes by enabled scope; use memory_read for the full note.'
      : 'Search local notes in this friend’s legacy conversation scope; use memory_read for the full note.',
    inputSchema: schema({ scope, query: { type: 'string' }, limit: { type: 'integer', minimum: 1, maximum: 50 }, cursor: { type: 'string' } }, ['query']) },
    { name: 'memory_read', description: 'Read one note by its scope and key.', inputSchema: schema({ scope, key }, ['scope', 'key']) },
    { name: 'memory_delete', description: 'Delete a local note that is wrong, outdated, or no longer wanted.',
      inputSchema: schema({ scope, key, expected_revision: { type: 'integer', minimum: 0 } }, ['scope', 'key']) },
  ];
}

export const MEMORY_TOOLS = buildMemoryTools(MEMORY_SCOPES);
const LEGACY_MEMORY_TOOLS = buildMemoryTools(LEGACY_MEMORY_SCOPES, false);
/** The user's switches decide whether these definitions exist at all and which scopes they can name. */
export function memoryToolsFor(localContext, settings) {
  if (!localContext) return [];
  const hasAgent = Object.hasOwn(localContext, 'agentId'), hasRoot = Object.hasOwn(localContext, 'memoryRoot');
  if (hasAgent !== hasRoot) return [];
  if (!hasAgent) return enabledMemoryScopes(settings).includes('conversation') ? LEGACY_MEMORY_TOOLS : [];
  if (typeof localContext.agentId !== 'string' || !UUID.test(localContext.agentId)
    || typeof localContext.memoryRoot !== 'string' || !localContext.memoryRoot) return [];
  const enabled = enabledMemoryScopes(settings);
  return enabled.length ? buildMemoryTools(enabled) : [];
}

export const WEB_ARTIFACT_TOOLS = [
  { name: 'web_artifact_publish', description: 'Publish a selected HTML project as a versioned web artifact; preserves relative files, no ZIP. Retry with the same client_message_id.',
    inputSchema: schema({ root: text('Selected directory inside the bound workspace.'), entry: text('Relative .html/.htm entry within that directory.'),
      title: text('Human-readable title.'), artifact_id: text('Existing artifact UUID when publishing a revision.'),
      parent_revision: text('Prior revision SHA-256 when publishing a revision.'),
      client_message_id: text('The next act: idempotency key; retain for retries.'), body: text('Optional chat text.'),
      parent_message_id: text('Optional message being replied to.'), mentions: { type: 'array', items: { type: 'string' } } },
    ['root', 'entry', 'title', 'client_message_id']) },
  { name: 'web_artifact_receive', description: 'Restore a shared web artifact into a new local directory; never overwrites existing files.',
    inputSchema: schema({ message_id: text('Message UUID.'), attachment_id: text('Web artifact attachment UUID.'),
      destination: text('Optional new directory within the current workspace.') }, ['message_id', 'attachment_id']) },
];

const memoryNames = new Set(MEMORY_TOOLS.map(tool => tool.name));
export const isMemoryTool = name => memoryNames.has(name);

const SHA256_HEX = /^[a-f0-9]{64}$/;

export const EXTENSION_ACTIVATION_TOOLS = [
  {
    name: 'extension_activate',
    description: 'Request Receiver-owned activation of an enabled Hub MCP or Skill at the safe turn boundary; pure control plane, no proxying or secrets. Pass the exact definition_version and end the turn so activation is verified first.',
    inputSchema: schema({
      kind: { type: 'string', enum: ['mcp', 'skill'], description: 'Extension kind from the available catalog metadata.' },
      id: text('Extension UUID from the available catalog metadata.'),
      definition_version: text('Required 64-hex definition_version digest from the available catalog metadata to pin exact definition identity.'),
      reason: text('Optional short reason for requesting activation.'),
    }, ['kind', 'id', 'definition_version']),
  },
];

export const isExtensionActivationTool = name => name === 'extension_activate';

export function extensionActivationPath(stateDir, { projectId, membershipId, branchId = null }) {
  const key = createHash('sha256').update(`${projectId ?? ''}\n${membershipId ?? ''}\n${branchId ?? ''}`).digest('hex').slice(0, 32);
  return path.join(stateDir, 'extension-activations', `${key}.json`);
}

export function extensionTurnStampPath(stateDir, { projectId, membershipId, branchId = null }) {
  const key = createHash('sha256').update(`${projectId ?? ''}\n${membershipId ?? ''}\n${branchId ?? ''}`).digest('hex').slice(0, 32);
  return path.join(stateDir, 'extension-activations', `turn-${key}.json`);
}

/** Records trusted active-turn binding (generation + source actionId + optional catalogVersions snapshot) before submitting a native prompt. */
export async function writeExtensionTurnStamp(stateDir, { projectId, membershipId, branchId = null, generation = 0, actionId, catalogVersions = null }) {
  if (!stateDir || !projectId || !membershipId || !actionId) return;
  const target = extensionTurnStampPath(stateDir, { projectId, membershipId, branchId });
  await mkdir(path.dirname(target), { recursive: true, mode: 0o700 });
  const temp = `${target}.${randomUUID()}.tmp`;
  await writeFile(temp, JSON.stringify({
    projectId,
    membershipId,
    branchId: branchId ?? null,
    generation,
    actionId,
    ...(catalogVersions && typeof catalogVersions === 'object' ? { catalogVersions } : {}),
    started_at: new Date().toISOString(),
  }), { mode: 0o600 });
  await rename(temp, target);
}

export async function clearExtensionTurnStamp(stateDir, { projectId, membershipId, branchId = null }) {
  if (!stateDir || !projectId || !membershipId) return;
  await unlink(extensionTurnStampPath(stateDir, { projectId, membershipId, branchId })).catch(() => {});
}

export async function recordExtensionActivationRequest(config, args = {}) {
  const local = config?.localContext;
  if (!local || local.unifiedExtensions !== true || !config?.stateDir) {
    throw Object.assign(new Error('Unified on-demand extension activation is unavailable in this session.'), { code: 'EXTENSION_ACTIVATION_UNAVAILABLE' });
  }
  const kind = args?.kind;
  const id = typeof args?.id === 'string' ? args.id.trim().toLowerCase() : '';
  const defVersion = typeof args?.definition_version === 'string' ? args.definition_version.trim().toLowerCase() : '';
  if ((kind !== 'mcp' && kind !== 'skill') || !UUID.test(id) || !SHA256_HEX.test(defVersion)) {
    throw Object.assign(new Error('Extension activation requires kind ("mcp" or "skill"), a valid UUID id, and the 64-hex definition_version from catalog metadata.'), { code: 'EXTENSION_ACTIVATION_INVALID' });
  }
  let turnStamp = null;
  try {
    const parsedStamp = JSON.parse(await readFile(extensionTurnStampPath(config.stateDir, local), 'utf8'));
    if (parsedStamp?.projectId === local.projectId && parsedStamp?.membershipId === local.membershipId
      && (parsedStamp?.branchId ?? null) === (local.branchId ?? null)
      && parsedStamp?.generation === local.generation && typeof parsedStamp?.actionId === 'string' && parsedStamp.actionId) {
      turnStamp = parsedStamp;
    }
  } catch { /* handled below as unavailable */ }
  if (!turnStamp) {
    throw Object.assign(new Error('No valid active managed turn is bound for this route; cannot queue on-demand extension activation.'), { code: 'EXTENSION_ACTIVATION_UNAVAILABLE' });
  }
  if (turnStamp.catalogVersions && typeof turnStamp.catalogVersions === 'object') {
    const expected = turnStamp.catalogVersions[`${kind}:${id}`];
    if (typeof expected !== 'string' || expected !== defVersion) {
      throw Object.assign(new Error('Requested extension definition_version does not match the active turn catalog snapshot.'), { code: 'EXTENSION_ACTIVATION_STALE' });
    }
  }
  const target = extensionActivationPath(config.stateDir, local);
  await mkdir(path.dirname(target), { recursive: true, mode: 0o700 });
  let existing = [];
  try {
    const parsed = JSON.parse(await readFile(target, 'utf8'));
    if (parsed?.generation === local.generation && parsed?.actionId === turnStamp.actionId
      && Array.isArray(parsed?.requests)) {
      existing = parsed.requests;
    }
  } catch { /* ignore missing or corrupt file */ }
  const deduped = existing.filter(item => !(item?.kind === kind && item?.id === id)).slice(-7);
  deduped.push({
    kind,
    id,
    definition_version: defVersion,
    requested_at: new Date().toISOString(),
  });
  const temp = `${target}.${randomUUID()}.tmp`;
  await writeFile(temp, JSON.stringify({
    projectId: local.projectId,
    membershipId: local.membershipId,
    branchId: local.branchId ?? null,
    generation: local.generation,
    actionId: turnStamp.actionId,
    requests: deduped,
  }), { mode: 0o600 });
  await rename(temp, target);
  return {
    ok: true,
    status: 'queued_for_turn_boundary',
    kind,
    id,
    definition_version: defVersion,
    message: '已登记按需激活请求。请结束当前回合（不要重复已执行的外部操作或过早发送最终结论），接收端会在安全回合边界校验并挂载后自动续跑一次。',
  };
}

export async function consumeExtensionActivationRequests(stateDir, { projectId, membershipId, branchId = null, generation = null, actionId = null }) {
  if (!stateDir || !projectId || !membershipId) return [];
  const target = extensionActivationPath(stateDir, { projectId, membershipId, branchId });
  let raw;
  try { raw = await readFile(target, 'utf8'); }
  catch { return []; }
  await unlink(target).catch(() => {});
  try {
    const parsed = JSON.parse(raw);
    if (parsed?.projectId !== projectId || parsed?.membershipId !== membershipId || (parsed?.branchId ?? null) !== (branchId ?? null)) return [];
    if (generation !== null && parsed?.generation !== generation) return [];
    if (actionId !== null && parsed?.actionId !== actionId) return [];
    if (!Array.isArray(parsed.requests)) return [];
    return parsed.requests.filter(item => (item?.kind === 'mcp' || item?.kind === 'skill')
      && typeof item?.id === 'string' && UUID.test(item.id)
      && typeof item?.definition_version === 'string' && SHA256_HEX.test(item.definition_version))
      .map(item => ({
        kind: item.kind,
        id: item.id.toLowerCase(),
        definition_version: item.definition_version,
      }));
  } catch { return []; }
}

export async function callMemoryTool(config, name, args) {
  if (!config.localContext) throw Object.assign(new Error('This native session has no bound local memory.'), { code: 'MEMORY_UNAVAILABLE' });
  const disabled = () => Object.assign(new Error('Local memory is disabled by the Receiver user.'), { code: 'MEMORY_DISABLED' });
  let settings;
  try {
    settings = await readMemorySettings({ stateDir: config.stateDir, hubInstanceId: config.localContext.hubInstanceId });
  } catch { throw disabled(); }
  const enabled = enabledMemoryScopes(settings);
  const hasAgent = Object.hasOwn(config.localContext, 'agentId'), hasRoot = Object.hasOwn(config.localContext, 'memoryRoot');
  const scopes = hasAgent && hasRoot ? enabled : enabled.filter(scope => scope === 'conversation');
  if (!scopes.length) throw disabled();
  // An unknown/retired scope is a validation error; a known scope the user turned
  // off is a permission error. A legacy binding can only name conversation.
  if (args?.scope !== undefined && MEMORY_SCOPES.includes(args.scope) && !scopes.includes(args.scope)) {
    if (!hasAgent && !hasRoot) throw Object.assign(new Error('MEMORY_INVALID'), { code: 'MEMORY_INVALID' });
    throw disabled();
  }
  const store = createMemoryStore({ ...config.localContext, workspace: config.workspace, stateDir: config.stateDir },
    { scopes, secretValues: [config.token] });
  switch (name) {
    case 'memory_save': return await store.save(args);
    case 'memory_list': return await store.list(args);
    case 'memory_search': return await store.query(args);
    case 'memory_read': return { entry: await store.read(args) };
    case 'memory_delete': return await store.delete(args);
    default: throw Object.assign(new Error('Unknown memory tool.'), { code: 'MEMORY_UNAVAILABLE' });
  }
}
