/**
 * Wire DTO projection and Desktop RPC capability shaping for `admin/GetTeamAgentsAsync`.
 * Matches `HarnessHub.Contracts.Admin.AgentAdminView`, `AdminService.ToAdminView`,
 * and `DesktopEndpointExtensions` (`X-HarnessHub-Receiver-Display-Metadata`).
 */
import {
  readBool,
  readGuid,
  readInt,
  readStringArrayJson,
} from '../projects/schema.mjs';
import {
  toLifetimeCostView,
  toQuotaView,
} from '../projects/views.mjs';

function isPlainObject(value) {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

/**
 * Map an `agents` SQLite row and preloaded extras into `AgentAdminView`.
 *
 * @param {{
 *   agentRow: Record<string, unknown>,
 *   fallbackTeamId?: string | null,
 *   activeConnectorCount?: number,
 *   connectorLastSeenAt?: string | null,
 *   roleDisplayName?: string | null,
 *   lifetimeCost?: Record<string, unknown> | null,
 *   quota?: { sources: Array<Record<string, unknown>> } | null,
 * }} params
 * @returns {Record<string, unknown>}
 */
export function toAgentAdminView({
  agentRow,
  fallbackTeamId = null,
  activeConnectorCount = 0,
  connectorLastSeenAt = null,
  roleDisplayName = null,
  lifetimeCost = null,
  quota = null,
}) {
  const archived = readBool(agentRow.archived, false);
  const resolvedLifetimeCost = lifetimeCost
    ? { ...lifetimeCost, is_frozen: archived }
    : toLifetimeCostView(archived, []);
  const resolvedQuota = archived || !quota
    ? { sources: [] }
    : quota;

  return {
    lifetime_cost: resolvedLifetimeCost,
    quota: resolvedQuota,
    agent_id: readGuid(agentRow.id),
    team_id: readGuid(agentRow.team_id, fallbackTeamId),
    name: typeof agentRow.name === 'string' ? agentRow.name : '',
    role: typeof agentRow.role === 'string' ? agentRow.role : '',
    responsibilities: typeof agentRow.responsibilities === 'string' ? agentRow.responsibilities : '',
    avatar_ref: agentRow.avatar_ref ?? null,
    permissions: readStringArrayJson(agentRow.permissions_json),
    archived,
    version: readInt(agentRow.version, 1),
    connector_last_seen_at: connectorLastSeenAt ?? null,
    active_connector_count: activeConnectorCount ?? 0,
    role_display_name: roleDisplayName ?? null,
    show_thoughts: readBool(agentRow.show_thoughts, true),
  };
}

function projectQuotaMetersWithoutDisplayMetadata(quota) {
  if (!isPlainObject(quota) || !Array.isArray(quota.sources) || quota.sources.length === 0) {
    return quota;
  }

  let changed = false;
  const sources = quota.sources.map((source) => {
    const meters = source?.snapshot?.meters;
    if (!Array.isArray(meters) || meters.length === 0) return source;

    let sourceChanged = false;
    const nextMeters = meters.map((meter) => {
      if (!isPlainObject(meter) || (!Object.hasOwn(meter, 'label_key') && !Object.hasOwn(meter, 'label_subject'))) {
        return meter;
      }
      sourceChanged = true;
      const copy = { ...meter };
      delete copy.label_key;
      delete copy.label_subject;
      return copy;
    });

    if (!sourceChanged) return source;
    changed = true;
    return {
      ...source,
      snapshot: {
        ...source.snapshot,
        meters: nextMeters,
      },
    };
  });

  return changed ? { ...quota, sources } : quota;
}

/**
 * Project `AgentsResult` for Desktop RPC capability negotiation.
 * Mirrors `ApiResults.OmitReceiverDisplayMetadata` in `DesktopEndpointExtensions`.
 *
 * @param {{ agents: Array<Record<string, unknown>> }} result
 * @param {Record<string, unknown>} [capabilities]
 * @returns {{ agents: Array<Record<string, unknown>> }}
 */
export function projectDesktopAgentsResult(result, capabilities = {}) {
  if (capabilities?.receiver_display_metadata === true) {
    return result;
  }

  return {
    agents: result.agents.map((agent) => {
      const projectedQuota = projectQuotaMetersWithoutDisplayMetadata(agent.quota);
      if (projectedQuota === agent.quota) {
        return agent;
      }
      return {
        ...agent,
        quota: projectedQuota,
      };
    }),
  };
}

export { toLifetimeCostView, toQuotaView };
