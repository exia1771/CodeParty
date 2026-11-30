/**
 * Hub MCP surface definitions mirrored from `HarnessHub.Transports/Mcp/HarnessHubMcpSurfaces.cs`
 * at commit 4d5588c. Only metadata lives here; authentication, routing, transport and business
 * handlers are deliberately absent.
 */

export const MCP_LEGACY_PATH = '/mcp';
export const MCP_MODEL_PATH = '/mcp/model';

/** Explicit model-facing allowlist for `/mcp/model`, in documented contract order. */
export const MODEL_ALLOWLIST = Object.freeze([
  'projects_list',
  'participation_context',
  'team_list_members',
  'messages_send',
  'messages_get',
  'attachments_get',
  'messages_branch_context',
  'interactions_create',
  'interactions_get',
  'interactions_list',
  'interactions_withdraw',
  'friends_clone_preview',
  'friends_clone',
  'session_tasks_set',
  'decision_evaluate',
  'decision_route',
  'tool_help',
]);

/** Receiver-owned control/telemetry tools kept on `/mcp` and removed from `/mcp/model`. */
export const MACHINE_CONTROL_TOOLS = Object.freeze([
  'participation_receipt',
  'inbox_read',
  'inbox_ack',
  'interactions_report_delivery',
  'connections_heartbeat',
  'runs_started',
  'runs_finish',
  'spans_create',
  'telemetry_report',
]);

/**
 * Mirrors `HarnessHubMcpSurfaces.IsModelSurface`: the model surface is exactly `/mcp/model`,
 * an optional trailing slash, or the same path with different casing. Deeper subpaths and
 * `/mcp/modelxxx` are not the model surface.
 */
export function isModelSurface(path) {
  if (typeof path !== 'string') {
    return false;
  }

  const pathname = path.split(/[?#]/, 1)[0].toLowerCase();
  return pathname === MCP_MODEL_PATH || pathname === `${MCP_MODEL_PATH}/`;
}
