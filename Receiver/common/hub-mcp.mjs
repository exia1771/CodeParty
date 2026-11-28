/**
 * Shared Phase B Hub MCP surface contract helpers.
 *
 * The Hub keeps full legacy `/mcp` (26 tools) and exposes a reduced model-facing
 * `/mcp/model` surface (17 tools) when opted in via `X-HarnessHub-Model-Mcp: 1`
 * and advertised by `meta.entries.model_mcp_surface === true`.
 *
 * Receiver always derives the MCP endpoint from the trusted Hub HTTP base URL
 * with fixed constant paths and never mutates the HTTP/API base URL or accepts
 * arbitrary redirect URLs from Hub metadata.
 */
export const HUB_MCP_LEGACY_PATH = '/mcp';
export const HUB_MCP_MODEL_PATH = '/mcp/model';
export const HUB_MCP_MODEL_HEADER = 'X-HarnessHub-Model-Mcp';

/** Exact frozen v1 allowlist exposed on Hub `/mcp/model` (sorted). */
export const MODEL_MCP_ALLOWLIST = Object.freeze([
  'attachments_get',
  'decision_evaluate',
  'decision_route',
  'friends_clone',
  'friends_clone_preview',
  'interactions_create',
  'interactions_get',
  'interactions_list',
  'interactions_withdraw',
  'messages_branch_context',
  'messages_get',
  'messages_send',
  'participation_context',
  'projects_list',
  'session_tasks_set',
  'team_list_members',
  'tool_help',
]);

const MODEL_MCP_ALLOWLIST_SET = new Set(MODEL_MCP_ALLOWLIST);

export function modelMcpSurfaceEnabled(entries) {
  return entries?.model_mcp_surface === true;
}

export function hubMcpSurfaceFromEntries(entries) {
  return modelMcpSurfaceEnabled(entries) ? 'model' : 'legacy';
}

export function hubMcpPath(surfaceOrEntries) {
  if (surfaceOrEntries === 'model') return HUB_MCP_MODEL_PATH;
  if (surfaceOrEntries === 'legacy' || surfaceOrEntries == null) return HUB_MCP_LEGACY_PATH;
  return modelMcpSurfaceEnabled(surfaceOrEntries) ? HUB_MCP_MODEL_PATH : HUB_MCP_LEGACY_PATH;
}

export function resolveHubMcpUrl(baseUrl, surfaceOrEntries = 'legacy') {
  if (typeof baseUrl !== 'string' || !baseUrl.trim()) {
    throw new TypeError('baseUrl must be a non-empty string');
  }
  return `${baseUrl.replace(/\/+$/, '')}${hubMcpPath(surfaceOrEntries)}`;
}

/**
 * Extract a bare tool name strictly owned by `serverName`.
 * When `allowBare` is true (server-scoped rows like Codex `mcpServerStatus/list`),
 * unqualified names without an `mcp__` prefix are accepted; any foreign `mcp__other__`
 * prefix is rejected.
 */
export function ownedToolBareName(value, serverName, { allowBare = false } = {}) {
  if (typeof value !== 'string' || !value || typeof serverName !== 'string' || !serverName) return null;
  const prefix = `mcp__${serverName}__`;
  if (value.length > prefix.length && value.slice(0, prefix.length).toLowerCase() === prefix.toLowerCase()) {
    return value.slice(prefix.length);
  }
  if (allowBare && !value.toLowerCase().startsWith('mcp__')) return value;
  return null;
}

/** Exact set equality against the frozen v1 `/mcp/model` 17-tool allowlist. */
export function matchesModelMcpAllowlist(bareNames) {
  if (!Array.isArray(bareNames)) return false;
  const seen = new Set();
  for (const name of bareNames) {
    if (typeof name !== 'string' || !MODEL_MCP_ALLOWLIST_SET.has(name)) return false;
    seen.add(name);
  }
  return seen.size === MODEL_MCP_ALLOWLIST.length;
}

/**
 * Verify one Codex `mcpServerStatus/list` server row confirms the full v1 model surface:
 * exact server name, real connected status, and exact 17-tool allowlist (no stale 26-tool list).
 */
export function codexServerMatchesModelSurface(server, serverName = 'harnesshub') {
  if (!server || typeof server.name !== 'string' || typeof serverName !== 'string') return false;
  if (server.name.toLowerCase() !== serverName.toLowerCase()) return false;
  const lifecycle = server.runtimeStatus ?? server.status;
  if (lifecycle !== 'connected') return false;
  let rawNames;
  if (Array.isArray(server.tools)) {
    rawNames = server.tools.map(tool => (typeof tool === 'string' ? tool : tool?.name));
  } else if (server.tools && typeof server.tools === 'object') {
    rawNames = Object.keys(server.tools);
  } else {
    return false;
  }
  const bareNames = [];
  for (const raw of rawNames) {
    const bare = ownedToolBareName(raw, server.name, { allowBare: true });
    if (!bare) return false;
    bareNames.push(bare);
  }
  return matchesModelMcpAllowlist(bareNames);
}

/**
 * Verify a DSH `process.inventory` snapshot confirms the full v1 model surface:
 * `complete === true`, connected matching `HarnessHub` server, and exact 17-tool allowlist
 * among `mcp__<server>__*` tools (ignoring `harnesshub_local` and user MCP extensions).
 */
export function dshInventoryMatchesModelSurface(inventory, serverName = 'HarnessHub') {
  if (inventory?.complete !== true || !Array.isArray(inventory.servers) || !Array.isArray(inventory.tools)) {
    return false;
  }
  if (typeof serverName !== 'string' || !serverName) return false;
  const matched = inventory.servers.find(item => String(typeof item === 'string' ? item : item?.name ?? '')
    .toLowerCase() === serverName.toLowerCase());
  if (!matched) return false;
  if (typeof matched === 'object' && matched.status !== undefined && matched.status !== 'connected') {
    return false;
  }
  const matchedName = typeof matched === 'string' ? matched : matched.name;
  const hubBareNames = [];
  for (const entry of inventory.tools) {
    const raw = typeof entry === 'string' ? entry : entry?.name;
    const bare = ownedToolBareName(raw, matchedName, { allowBare: false });
    if (bare) hubBareNames.push(bare);
  }
  return matchesModelMcpAllowlist(hubBareNames);
}
