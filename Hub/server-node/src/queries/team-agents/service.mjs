/**
 * Read-only query service for `IAdminService.GetTeamAgentsAsync(Guid)`, backed by `withRead`.
 * Mirrors `AdminService.GetTeamAgentsAsync` while keeping graceful fallbacks for historical SQLite schemas.
 */
import { BUSINESS_ERROR_CODES, BusinessError, Fail } from '../../contracts/errors.mjs';
import {
  compareTimestampsAsc,
  EMPTY_GUID,
  hasColumn,
  hasTable,
  inspectProjectQuerySchema,
  parseTimestampMs,
  readBool,
  readGuid,
  readTimestamp,
  selectColumns,
  sqlPlaceholders,
  tryParseGuid,
} from '../projects/schema.mjs';
import {
  toAgentAdminView,
  toLifetimeCostView,
  toQuotaView,
} from './views.mjs';

const ID_CHUNK_SIZE = 500;

const TEAM_COLS = [
  ['id', 'NULL'],
];

const AGENT_COLS = [
  ['id', 'NULL'],
  ['team_id', 'NULL'],
  ['name', "''"],
  ['role', "''"],
  ['responsibilities', "''"],
  ['avatar_ref', 'NULL'],
  ['permissions_json', "'[]'"],
  ['archived', '0'],
  ['show_thoughts', '1'],
  ['version', '1'],
];

const CONNECTOR_COLS = [
  ['id', 'NULL'],
  ['agent_id', 'NULL'],
  ['revoked_at', 'NULL'],
  ['last_seen_at', 'NULL'],
  ['harness_name', 'NULL'],
];

const LEASE_COLS = [
  ['connector_id', 'NULL'],
  ['lease_expires_at', 'NULL'],
];

function resolveClockNowMs(clock) {
  if (!clock) return Date.now();
  if (typeof clock.utcNowMs === 'function') return clock.utcNowMs();
  if (typeof clock.nowMs === 'function') return clock.nowMs();
  if (typeof clock.utcNow === 'function') {
    const ms = parseTimestampMs(clock.utcNow());
    if (ms !== null) return ms;
  }
  return Date.now();
}

function requireValidPrincipal(explicitPrincipal, principalAccessor) {
  const principal = explicitPrincipal !== undefined ? explicitPrincipal : (principalAccessor?.current ?? null);
  if (!principal || typeof principal !== 'object' || typeof principal.isAdmin !== 'boolean' || typeof principal.canAccess !== 'function') {
    throw new BusinessError(BUSINESS_ERROR_CODES.Unauthenticated, 'An authenticated principal is required.');
  }
  return principal;
}

function requireDesktopAdmin(principal) {
  if (!principal.isAdmin) {
    throw Fail.forbidden('Administration is available only inside the desktop host.');
  }
}

function requireGuidInput(value, entityName) {
  const normalized = tryParseGuid(value);
  if (!normalized || normalized === EMPTY_GUID) {
    throw Fail.notFound(entityName);
  }
  return normalized;
}

function forEachIdChunk(ids, callback) {
  for (let start = 0; start < ids.length; start += ID_CHUNK_SIZE) {
    const chunk = ids.slice(start, start + ID_CHUNK_SIZE);
    if (chunk.length > 0) {
      callback(chunk);
    }
  }
}

function loadBranchCloneIds(db, schema, teamId) {
  const cloneIds = new Set();
  if (!hasTable(schema, 'friend_clones')) {
    return cloneIds;
  }
  const rows = db
    .prepare('SELECT agent_id FROM friend_clones WHERE team_id = ?')
    .all(teamId);
  for (const row of rows) {
    const agentId = readGuid(row.agent_id);
    if (agentId) {
      cloneIds.add(agentId);
    }
  }
  return cloneIds;
}

function loadConnectorPresenceByAgent(db, schema, agentIds) {
  const presenceByAgent = new Map();
  if (agentIds.length === 0 || !hasTable(schema, 'connectors')) {
    return presenceByAgent;
  }

  const revokedClause = hasColumn(schema, 'connectors', 'revoked_at') ? ' AND revoked_at IS NULL' : '';
  const connectorSelect = selectColumns(schema, 'connectors', CONNECTOR_COLS);

  forEachIdChunk(agentIds, (chunk) => {
    const rows = db
      .prepare(
        `SELECT ${connectorSelect} FROM connectors `
        + `WHERE agent_id IN (${sqlPlaceholders(chunk.length)})${revokedClause}`,
      )
      .all(...chunk);

    for (const row of rows) {
      const aid = readGuid(row.agent_id);
      if (!aid) continue;
      const entry = presenceByAgent.get(aid) ?? { activeCount: 0, lastSeenAt: null };
      entry.activeCount += 1;
      const seen = readTimestamp(row.last_seen_at);
      if (seen !== null && (entry.lastSeenAt === null || compareTimestampsAsc(seen, entry.lastSeenAt) > 0)) {
        entry.lastSeenAt = seen;
      }
      presenceByAgent.set(aid, entry);
    }
  });

  return presenceByAgent;
}

function loadTeamRoleDisplayNames(db, schema, teamId) {
  const roleNames = new Map();
  if (!hasTable(schema, 'team_roles')) {
    return roleNames;
  }
  const rows = db
    .prepare('SELECT role_key, display_name FROM team_roles WHERE team_id = ?')
    .all(teamId);
  for (const row of rows) {
    if (typeof row.role_key === 'string') {
      roleNames.set(row.role_key, row.display_name ?? null);
    }
  }
  return roleNames;
}

function loadLifetimeCostsByAgent(db, schema, agentIds, archivedByAgent) {
  const scopesByAgent = new Map();
  if (agentIds.length > 0 && hasTable(schema, 'receiver_cost_scopes')) {
    forEachIdChunk(agentIds, (chunk) => {
      const rows = db
        .prepare(
          `SELECT agent_id, estimate_json, updated_at FROM receiver_cost_scopes `
          + `WHERE agent_id IN (${sqlPlaceholders(chunk.length)})`,
        )
        .all(...chunk);

      for (const row of rows) {
        const aid = readGuid(row.agent_id);
        if (!aid) continue;
        const list = scopesByAgent.get(aid) ?? [];
        list.push(row);
        scopesByAgent.set(aid, list);
      }
    });
  }

  const lifetimeCosts = new Map();
  for (const aid of agentIds) {
    const archived = archivedByAgent.get(aid) ?? false;
    lifetimeCosts.set(aid, toLifetimeCostView(archived, scopesByAgent.get(aid) ?? []));
  }
  return lifetimeCosts;
}

function loadLeasesByConnector(db, schema, connectorIds) {
  const leases = new Map();
  if (connectorIds.length === 0 || !hasTable(schema, 'receiver_leases')) {
    return leases;
  }

  const leaseSelect = selectColumns(schema, 'receiver_leases', LEASE_COLS);
  forEachIdChunk(connectorIds, (chunk) => {
    const rows = db
      .prepare(`SELECT ${leaseSelect} FROM receiver_leases WHERE connector_id IN (${sqlPlaceholders(chunk.length)})`)
      .all(...chunk);
    for (const row of rows) {
      const cid = readGuid(row.connector_id);
      if (cid) {
        leases.set(cid, row);
      }
    }
  });

  return leases;
}

function loadQuotasByAgent(db, schema, agentIds, archivedByAgent, nowMs) {
  const quotas = new Map();
  const activeAgentIds = agentIds.filter((aid) => !archivedByAgent.get(aid));

  const quotaRowsByAgent = new Map();
  const connectorIds = new Set();
  if (activeAgentIds.length > 0 && hasTable(schema, 'receiver_quota_states') && hasTable(schema, 'connectors')) {
    const harnessExpr = hasColumn(schema, 'connectors', 'harness_name')
      ? 'c.harness_name'
      : 'NULL AS harness_name';
    const revokedClause = hasColumn(schema, 'connectors', 'revoked_at')
      ? ' AND c.revoked_at IS NULL'
      : '';

    forEachIdChunk(activeAgentIds, (chunk) => {
      const rows = db
        .prepare(
          `SELECT q.connector_id, q.agent_id, q.received_at, q.snapshot_json, ${harnessExpr} `
          + `FROM receiver_quota_states q JOIN connectors c ON q.connector_id = c.id `
          + `WHERE q.agent_id IN (${sqlPlaceholders(chunk.length)})${revokedClause}`,
        )
        .all(...chunk);

      for (const row of rows) {
        const aid = readGuid(row.agent_id);
        const cid = readGuid(row.connector_id);
        if (!aid || !cid) continue;
        connectorIds.add(cid);
        const list = quotaRowsByAgent.get(aid) ?? [];
        list.push({ row, harnessName: row.harness_name ?? null });
        quotaRowsByAgent.set(aid, list);
      }
    });
  }

  const leases = loadLeasesByConnector(db, schema, [...connectorIds]);
  for (const aid of agentIds) {
    const archived = archivedByAgent.get(aid) ?? false;
    quotas.set(aid, toQuotaView(archived, quotaRowsByAgent.get(aid) ?? [], leases, nowMs));
  }
  return quotas;
}

/**
 * Create the read-only team-agents query service backed by `withRead`.
 *
 * @param {{
 *   storage: { withRead: Function },
 *   clock?: { utcNowMs?: () => number, nowMs?: () => number, utcNow?: () => string | Date } | null,
 *   principalAccessor?: { current: object | null } | null,
 * }} config
 */
export function createTeamAgentsQueryService({
  storage,
  clock = null,
  principalAccessor = null,
} = {}) {
  if (!storage || typeof storage.withRead !== 'function') {
    throw new TypeError('TeamAgentsQueryService requires storage with withRead(fn, options).');
  }

  async function runRead(fn, signal) {
    return storage.withRead((db) => fn(db, inspectProjectQuerySchema(db), resolveClockNowMs(clock)), { signal });
  }

  return Object.freeze({
    async getTeamAgents(teamId, { principal = undefined, signal = undefined } = {}) {
      const current = requireValidPrincipal(principal, principalAccessor);
      requireDesktopAdmin(current);

      return runRead((db, schema, nowMs) => {
        const normalizedTeamId = requireGuidInput(teamId, 'Team');
        if (!hasTable(schema, 'teams')) {
          throw Fail.notFound('Team');
        }
        const teamRow = db
          .prepare(`SELECT ${selectColumns(schema, 'teams', TEAM_COLS)} FROM teams WHERE id = ? LIMIT 1`)
          .get(normalizedTeamId);
        if (!teamRow) {
          throw Fail.notFound('Team');
        }

        if (!hasTable(schema, 'agents')) {
          return { agents: [] };
        }

        const branchCloneIds = loadBranchCloneIds(db, schema, normalizedTeamId);
        const orderClause = hasColumn(schema, 'agents', 'name') ? ' ORDER BY name COLLATE BINARY ASC' : '';
        const rawAgents = db
          .prepare(`SELECT ${selectColumns(schema, 'agents', AGENT_COLS)} FROM agents WHERE team_id = ?${orderClause}`)
          .all(normalizedTeamId);

        const visibleAgents = [];
        for (const agentRow of rawAgents) {
          const aid = readGuid(agentRow.id);
          if (!aid || branchCloneIds.has(aid)) continue;
          visibleAgents.push({ aid, agentRow });
        }

        if (visibleAgents.length === 0) {
          return { agents: [] };
        }

        // EF Core translates `.OrderBy(agent => agent.Name)` to SQLite `BINARY` (UTF-8 byte order),
        // which differs from UTF-16 code units when comparing BMP (e.g. U+FF21) vs supplementary (e.g. U+1F600).
        visibleAgents.sort((left, right) => Buffer.compare(
          Buffer.from(typeof left.agentRow.name === 'string' ? left.agentRow.name : '', 'utf8'),
          Buffer.from(typeof right.agentRow.name === 'string' ? right.agentRow.name : '', 'utf8'),
        ));

        const agentIds = visibleAgents.map((item) => item.aid);
        const archivedByAgent = new Map(
          visibleAgents.map(({ aid, agentRow }) => [aid, readBool(agentRow.archived, false)]),
        );

        const presenceByAgent = loadConnectorPresenceByAgent(db, schema, agentIds);
        const roleNames = loadTeamRoleDisplayNames(db, schema, normalizedTeamId);
        const lifetimeCosts = loadLifetimeCostsByAgent(db, schema, agentIds, archivedByAgent);
        const quotas = loadQuotasByAgent(db, schema, agentIds, archivedByAgent, nowMs);

        return {
          agents: visibleAgents.map(({ aid, agentRow }) => {
            const presence = presenceByAgent.get(aid) ?? { activeCount: 0, lastSeenAt: null };
            const roleKey = typeof agentRow.role === 'string' ? agentRow.role : null;
            return toAgentAdminView({
              agentRow,
              fallbackTeamId: normalizedTeamId,
              activeConnectorCount: presence.activeCount,
              connectorLastSeenAt: presence.lastSeenAt,
              roleDisplayName: roleKey !== null ? (roleNames.get(roleKey) ?? null) : null,
              lifetimeCost: lifetimeCosts.get(aid) ?? null,
              quota: quotas.get(aid) ?? null,
            });
          }),
        };
      }, signal);
    },
  });
}
