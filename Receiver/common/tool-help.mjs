/**
 * Strict ownership test for the read-only Hub help tool. A bare tool name is only
 * accepted when the caller already scoped it to one server (Codex status rows).
 * Global inventories must provide the full `mcp__<server>__<tool>` name.
 */
export function ownsToolName(value, serverName, toolName, { allowBare = false } = {}) {
  if (typeof value !== 'string' || typeof serverName !== 'string' || typeof toolName !== 'string') return false;
  if (allowBare && value === toolName) return true;
  const prefix = `mcp__${serverName}__`;
  if (value.length <= prefix.length || value.slice(0, prefix.length).toLowerCase() !== prefix.toLowerCase()) return false;
  return value.slice(prefix.length) === toolName;
}


/** DSH's inventory is global; only a fully-qualified tool on the harnesshub server counts. */
export function dshInventoryHasTool(inventory, serverName, toolName) {
  if (inventory?.complete !== true || !Array.isArray(inventory.servers) || !Array.isArray(inventory.tools)) return false;
  if (typeof serverName !== 'string' || typeof toolName !== 'string') return false;
  const server = inventory.servers.find(item => String(typeof item === 'string' ? item : item?.name ?? '')
    .toLowerCase() === serverName.toLowerCase());
  if (!server || (typeof server === 'object' && server.status !== undefined && server.status !== 'connected')) return false;
  return inventory.tools.some(name => ownsToolName(typeof name === 'string' ? name : name?.name, serverName, toolName));
}
