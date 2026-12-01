/**
 * Wire DTO projection and Desktop RPC capability shaping for `admin/GetTeamConnectorsAsync`.
 * Matches `HarnessHub.Contracts.Admin.ConnectorView`, `ConversationReceivers.ViewConnector`,
 * `ReceiverEndpointProfiles.Decorate`, and `DesktopEndpointExtensions` (`ReceiverGroupWorkflows`).
 */
import {
  parseTimestampMs,
  readGuid,
  readInt,
  readStringArrayJson,
  readTimestamp,
  safeParseJson,
} from '../projects/schema.mjs';

const LEGACY_PRESENCE_MS = 90_000;

const RECEIVER_GROUP_WORKFLOW_CONNECTOR_FIELDS = Object.freeze([
  'receiver_pending',
  'can_invite',
  'receiver_default_workspace',
  'receiver_path_kind',
  'receiver_browse_roots',
  'receiver_device_fingerprint',
]);

function readGuidArrayJson(raw) {
  const parsed = Array.isArray(raw) ? raw : safeParseJson(raw);
  if (!Array.isArray(parsed)) return [];
  const out = [];
  for (const item of parsed) {
    const id = readGuid(item);
    if (id !== null) out.push(id);
  }
  return out;
}

/**
 * Determine whether a `receiver_endpoints` row is paired to the connector's active lease.
 * Matches `ReceiverEndpointProfiles.IsReady`.
 *
 * @param {Record<string, unknown> | null | undefined} endpointRow
 * @param {Record<string, unknown> | null | undefined} leaseRow
 * @param {number} nowMs
 * @returns {boolean}
 */
export function isEndpointReady(endpointRow, leaseRow, nowMs) {
  if (!endpointRow || !leaseRow) return false;
  const endpointInstall = readGuid(endpointRow.installation_id);
  const endpointInstance = readGuid(endpointRow.receiver_instance_id);
  if (endpointInstall === null || endpointInstance === null) return false;

  const leaseInstall = readGuid(leaseRow.installation_id);
  const leaseInstance = readGuid(leaseRow.receiver_instance_id);
  const leaseExpiresMs = parseTimestampMs(leaseRow.lease_expires_at);
  return (
    leaseInstall === endpointInstall
    && leaseInstance === endpointInstance
    && leaseExpiresMs !== null
    && nowMs < leaseExpiresMs
  );
}

/**
 * Determine whether a connector can accept new invitations (`can_invite`), matching
 * `ReceiverEndpointProfiles.IsAvailable`.
 *
 * @param {{
 *   isActive: boolean,
 *   activeTokenCount: number,
 *   lastSeenAtRaw: unknown,
 *   endpointRow: Record<string, unknown> | null | undefined,
 *   leaseRow: Record<string, unknown> | null | undefined,
 *   nowMs: number,
 * }} params
 * @returns {boolean}
 */
export function isConnectorAvailable({
  isActive,
  activeTokenCount,
  lastSeenAtRaw,
  endpointRow,
  leaseRow,
  nowMs,
}) {
  if (!isActive || activeTokenCount <= 0) return false;
  if (endpointRow) {
    return isEndpointReady(endpointRow, leaseRow, nowMs);
  }
  if (leaseRow) {
    const leaseExpiresMs = parseTimestampMs(leaseRow.lease_expires_at);
    return leaseExpiresMs !== null && leaseExpiresMs > nowMs;
  }
  const lastSeenMs = parseTimestampMs(lastSeenAtRaw);
  return lastSeenMs !== null && lastSeenMs > nowMs - LEGACY_PRESENCE_MS;
}

/**
 * Project a `connectors` SQLite row + preloaded lease / endpoint / token count
 * into `HarnessHub.Contracts.Admin.ConnectorView`.
 *
 * @param {{
 *   connectorRow: Record<string, unknown>,
 *   agentName?: string | null,
 *   activeTokenCount?: number,
 *   leaseRow?: Record<string, unknown> | null,
 *   endpointRow?: Record<string, unknown> | null,
 *   nowMs: number,
 * }} params
 * @returns {Record<string, unknown>}
 */
export function toConnectorView({
  connectorRow,
  agentName = null,
  activeTokenCount = 0,
  leaseRow = null,
  endpointRow = null,
  nowMs,
}) {
  const revokedAt = readTimestamp(connectorRow.revoked_at);
  const isActive = revokedAt === null;
  const leaseExpiresMs = leaseRow ? parseTimestampMs(leaseRow.lease_expires_at) : null;
  const legacyOnline = isActive && leaseExpiresMs !== null && leaseExpiresMs > nowMs;
  const isReceiverOnline = endpointRow
    ? isActive && isEndpointReady(endpointRow, leaseRow, nowMs)
    : legacyOnline;
  const tokens = readInt(activeTokenCount, 0);

  return {
    connector_id: readGuid(connectorRow.id),
    agent_id: readGuid(connectorRow.agent_id),
    entry_type: typeof connectorRow.entry_type === 'string' ? connectorRow.entry_type : '',
    project_allowlist: readGuidArrayJson(connectorRow.project_allowlist_json),
    capabilities: readStringArrayJson(connectorRow.capabilities_json),
    revoked_at: revokedAt,
    last_seen_at: readTimestamp(connectorRow.last_seen_at),
    active_token_count: tokens,
    agent_name: typeof agentName === 'string' ? agentName : null,
    harness_name: connectorRow.harness_name ?? null,
    harness_version: connectorRow.harness_version ?? null,
    display_name: connectorRow.display_name ?? endpointRow?.display_name ?? null,
    local_workspace_root: connectorRow.local_workspace_root ?? null,
    is_receiver_online: isReceiverOnline,
    receiver_pending: endpointRow !== null && endpointRow !== undefined && readGuid(endpointRow.installation_id) === null,
    can_invite: isConnectorAvailable({
      isActive,
      activeTokenCount: tokens,
      lastSeenAtRaw: connectorRow.last_seen_at,
      endpointRow,
      leaseRow,
      nowMs,
    }),
    receiver_default_workspace: endpointRow?.default_workspace ?? null,
    receiver_path_kind: endpointRow?.path_kind ?? null,
    receiver_browse_roots: endpointRow ? readStringArrayJson(endpointRow.browse_roots_json) : [],
    receiver_device_fingerprint: endpointRow?.device_fingerprint ?? null,
  };
}

/**
 * Project `ConnectorsResult` for Desktop RPC capability negotiation.
 * Matches `DesktopEndpointExtensions.ReceiverGroupWorkflowFields`.
 *
 * @param {{ connectors: Array<Record<string, unknown>> }} result
 * @param {Record<string, unknown>} [capabilities]
 * @returns {{ connectors: Array<Record<string, unknown>> }}
 */
export function projectDesktopConnectorsResult(result, capabilities = {}) {
  if (capabilities?.receiver_group_workflows === true) {
    return result;
  }

  return {
    connectors: result.connectors.map((connector) => {
      const copy = { ...connector };
      for (const field of RECEIVER_GROUP_WORKFLOW_CONNECTOR_FIELDS) {
        delete copy[field];
      }
      return copy;
    }),
  };
}
