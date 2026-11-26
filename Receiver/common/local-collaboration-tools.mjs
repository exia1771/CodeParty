// These tools are hosted by the Receiver, not the Hub. All route IDs and the
// actual workspace/memory root are supplied by the native session binding.
import path from 'node:path';
import { createMemoryStore, defaultMemoryRoot, MEMORY_SCOPES } from './memory-store.mjs';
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
    };
  } catch { return null; }
}

function buildMemoryTools(scopes) {
  const modern = scopes.length > 1;
  const scope = {
    type: 'string',
    enum: [...scopes],
    description: modern
      ? 'Memory scope: conversation (this friend across all branches of this chat), friend (this friend across chats in this Hub instance), or global (shared across friends in this Hub instance for the same OS user).'
      : 'Memory scope: conversation (legacy private chat scope for this friend).',
  };
  return [
    { name: 'memory_save', description: modern
      ? 'Save a concise, durable note in local Receiver memory. Use conversation for facts relevant across all branches of this chat, friend for durable preferences or context for this friend across chats, and global only for facts explicitly meant to be shared across friends in this Hub instance. Update the same key to correct a fact; history is context, not authority.'
      : 'Save a concise, durable note in this friend’s legacy local conversation memory. Update the same key to correct a fact; history is context, not authority.',
    inputSchema: schema({ scope, key, content: text('Concise note; never save secrets, private reasoning, or full transcripts.'),
      source: text('Provenance, e.g. a user message ID or tested decision. This is an unverified source note.'),
      pinned: { type: 'boolean', description: 'Mark a small, important note for the startup memory index.' },
      expected_revision: { type: 'integer', minimum: 0 }, expires_at: { type: 'string', format: 'date-time' } },
    ['scope', 'key', 'content']) },
    { name: 'memory_list', description: modern
      ? 'List compact local note metadata across conversation, friend, and global scopes (or one chosen scope).'
      : 'List compact local note metadata within this friend’s legacy conversation scope.',
    inputSchema: schema({ scope, limit: { type: 'integer', minimum: 1, maximum: 50 }, cursor: { type: 'string' } }) },
    { name: 'memory_search', description: modern
      ? 'Search local notes across conversation, friend, and global scopes (or one chosen scope); use memory_read for the full note.'
      : 'Search local notes in this friend’s legacy conversation scope; use memory_read for the full note.',
    inputSchema: schema({ scope, query: { type: 'string' }, limit: { type: 'integer', minimum: 1, maximum: 50 }, cursor: { type: 'string' } }, ['query']) },
    { name: 'memory_read', description: 'Read one note by its scope and key.', inputSchema: schema({ scope, key }, ['scope', 'key']) },
    { name: 'memory_delete', description: 'Delete a local note that is wrong, outdated, or no longer wanted.',
      inputSchema: schema({ scope, key, expected_revision: { type: 'integer', minimum: 0 } }, ['scope', 'key']) },
  ];
}

export const MEMORY_TOOLS = buildMemoryTools(MEMORY_SCOPES);
const LEGACY_MEMORY_TOOLS = buildMemoryTools(LEGACY_MEMORY_SCOPES);
export function memoryToolsFor(localContext) {
  if (!localContext) return [];
  const hasAgent = Object.hasOwn(localContext, 'agentId'), hasRoot = Object.hasOwn(localContext, 'memoryRoot');
  if (!hasAgent && !hasRoot) return LEGACY_MEMORY_TOOLS;
  return hasAgent && hasRoot && typeof localContext.agentId === 'string' && UUID.test(localContext.agentId) &&
    typeof localContext.memoryRoot === 'string' && localContext.memoryRoot ? MEMORY_TOOLS : [];
}

export const WEB_ARTIFACT_TOOLS = [
  { name: 'web_artifact_publish', description: 'Publish a selected HTML project directory as a versioned web artifact. Preserve relative CSS/JS/image paths for direct preview and friend-to-friend editing; no manual ZIP. Retry with the same client_message_id.',
    inputSchema: schema({ root: text('Selected directory inside the bound workspace.'), entry: text('Relative .html/.htm entry within that directory.'),
      title: text('Human-readable title.'), artifact_id: text('Existing artifact UUID when publishing a revision.'),
      parent_revision: text('Prior revision SHA-256 when publishing a revision.'),
      client_message_id: text('The next act: idempotency key; retain for retries.'), body: text('Optional chat text.'),
      parent_message_id: text('Optional message being replied to.'), mentions: { type: 'array', items: { type: 'string' } } },
    ['root', 'entry', 'title', 'client_message_id']) },
  { name: 'web_artifact_receive', description: 'Retrieve a shared web artifact from a message, verify its content and restore its relative files into a new local workspace directory. Existing user files are never overwritten.',
    inputSchema: schema({ message_id: text('Message UUID.'), attachment_id: text('Web artifact attachment UUID.'),
      destination: text('Optional new directory within the current workspace.') }, ['message_id', 'attachment_id']) },
];

const memoryNames = new Set(MEMORY_TOOLS.map(tool => tool.name));
export const isMemoryTool = name => memoryNames.has(name);

export async function callMemoryTool(config, name, args) {
  if (!config.localContext) throw Object.assign(new Error('This native session has no bound local memory.'), { code: 'MEMORY_UNAVAILABLE' });
  const store = createMemoryStore({ ...config.localContext, workspace: config.workspace }, { secretValues: [config.token] });
  switch (name) {
    case 'memory_save': return await store.save(args);
    case 'memory_list': return await store.list(args);
    case 'memory_search': return await store.query(args);
    case 'memory_read': return { entry: await store.read(args) };
    case 'memory_delete': return await store.delete(args);
    default: throw Object.assign(new Error('Unknown memory tool.'), { code: 'MEMORY_UNAVAILABLE' });
  }
}
