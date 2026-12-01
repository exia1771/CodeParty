/**
 * Read-only query service for `IAdminService.GetTeamConnectorsAsync(Guid)`, backed by `withRead`.
 * Mirrors `AdminService.GetTeamConnectorsAsync`, `ConversationReceivers`, and `ReceiverEndpointProfiles`
 * with graceful fallbacks for historical SQLite schemas.
 */
import { BUSINESS_ERROR_CODES, BusinessError, Fail } from '../../contracts/errors.mjs';
import {
  EMPTY_GUID,
  hasColumn,
  hasTable,
  parseTimestampMs,
  readGuid,
  selectColumns,
  sqlPlaceholders,
  tryParseGuid,
} from '../projects/schema.mjs';
import { toConnectorView } from './views.mjs';

const ID_CHUNK_SIZE = 500;

const TEAM_CONNECTOR_TABLES = Object.freeze([
  'teams',
  'agents',
  'connectors',
  'friend_clones',
  'access_tokens',
  'receiver_leases',
  'receiver_endpoints',
]);

function inspectTeamConnectorsSchema(db) {
  const existing = new Set(
    db.prepare("SELECT name FROM sqlite_master WHERE type = 'table'").all().map((row) => row.name),
  );
  const schema = new Map();
  for (const table of TEAM_CONNECTOR_TABLES) {
    if (!existing.has(table)) continue;
    const cols = db.prepare(`PRAGMA table_info("${table}")`).all().map((row) => row.name);
    schema.set(table, new Set(cols));
  }
  return schema;
}

const TEAM_COLS = [
  ['id', 'NULL'],
];

const CONNECTOR_COLS = [
  ['id', 'NULL'],
  ['agent_id', 'NULL'],
  ['project_allowlist_json', "'[]'"],
  ['entry_type', "''"],
  ['capabilities_json', "'[]'"],
  ['harness_name', 'NULL'],
  ['harness_version', 'NULL'],
  ['display_name', 'NULL'],
  ['local_workspace_root', 'NULL'],
  ['last_seen_at', 'NULL'],
  ['revoked_at', 'NULL'],
];

const LEASE_COLS = [
  ['connector_id', 'NULL'],
  ['installation_id', 'NULL'],
  ['receiver_instance_id', 'NULL'],
  ['lease_expires_at', 'NULL'],
];

const ENDPOINT_COLS = [
  ['connector_id', 'NULL'],
  ['installation_id', 'NULL'],
  ['receiver_instance_id', 'NULL'],
  ['display_name', 'NULL'],
  ['default_workspace', 'NULL'],
  ['path_kind', 'NULL'],
  ['device_fingerprint', 'NULL'],
  ['browse_roots_json', "'[]'"],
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

function compareUtf8Binary(left, right) {
  return Buffer.compare(Buffer.from(left, 'utf8'), Buffer.from(right, 'utf8'));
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

function loadActiveTokenCounts(db, schema, connectorIds, nowMs) {
  const counts = new Map();
  if (connectorIds.length === 0 || !hasTable(schema, 'access_tokens')) {
    return counts;
  }

  const revokedClause = hasColumn(schema, 'access_tokens', 'revoked_at') ? ' AND revoked_at IS NULL' : '';
  const expiresCol = hasColumn(schema, 'access_tokens', 'expires_at') ? 'expires_at' : 'NULL AS expires_at';

  forEachIdChunk(connectorIds, (chunk) => {
    const rows = db
      .prepare(
        `SELECT connector_id, ${expiresCol} FROM access_tokens `
        + `WHERE connector_id IN (${sqlPlaceholders(chunk.length)})${revokedClause}`,
      )
      .all(...chunk);

    for (const row of rows) {
      const cid = readGuid(row.connector_id);
      if (!cid) continue;
      if (row.expires_at !== null && row.expires_at !== undefined) {
        const expiresMs = parseTimestampMs(row.expires_at);
        if (expiresMs === null || expiresMs <= nowMs) continue;
      }
      counts.set(cid, (counts.get(cid) ?? 0) + 1);
    }
  });

  return counts;
}

function loadMapByConnector(db, schema, tableName, cols, connectorIds) {
  const map = new Map();
  if (connectorIds.length === 0 || !hasTable(schema, tableName)) {
    return map;
  }

  const colSelect = selectColumns(schema, tableName, cols);
  forEachIdChunk(connectorIds, (chunk) => {
    const rows = db
      .prepare(`SELECT ${colSelect} FROM ${tableName} WHERE connector_id IN (${sqlPlaceholders(chunk.length)})`)
      .all(...chunk);
    for (const row of rows) {
      const cid = readGuid(row.connector_id);
      if (cid) {
        map.set(cid, row);
      }
    }
  });

  return map;
}

/**
 * Create the read-only team-connectors query service backed by `withRead`.
 *
 * @param {{
 *   storage: { withRead: Function },
 *   clock?: { utcNowMs?: () => number, nowMs?: () => number, utcNow?: () => string | Date } | null,
 *   principalAccessor?: { current: object | null } | null,
 * }} config
 */
export function createTeamConnectorsQueryService({
  storage,
  clock = null,
  principalAccessor = null,
} = {}) {
  if (!storage || typeof storage.withRead !== 'function') {
    throw new TypeError('TeamConnectorsQueryService requires storage with withRead(fn, options).');
  }

  async function runRead(fn, signal) {
    return storage.withRead((db) => fn(db, inspectTeamConnectorsSchema(db), resolveClockNowMs(clock)), { signal });
  }

  return Object.freeze({
    async getTeamConnectors(teamId, { principal = undefined, signal = undefined } = {}) {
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

        if (!hasTable(schema, 'connectors') || !hasTable(schema, 'agents')) {
          return { connectors: [] };
        }

        const branchCloneIds = loadBranchCloneIds(db, schema, normalizedTeamId);
        const agentNameExpr = hasColumn(schema, 'agents', 'name') ? 'a.name AS agent_name' : "'' AS agent_name";
        const orderClauses = [];
        if (hasColumn(schema, 'agents', 'name')) orderClauses.push('a.name COLLATE BINARY ASC');
        if (hasColumn(schema, 'connectors', 'entry_type')) orderClauses.push('c.entry_type COLLATE BINARY ASC');
        const orderSql = orderClauses.length > 0 ? ` ORDER BY ${orderClauses.join(', ')}` : '';

        const rawRows = db
          .prepare(
            `SELECT ${selectColumns(schema, 'connectors', CONNECTOR_COLS, 'c')}, ${agentNameExpr} `
            + `FROM connectors c JOIN agents a ON c.agent_id = a.id `
            + `WHERE a.team_id = ?${orderSql}`,
          )
          .all(normalizedTeamId);

        const visibleRows = [];
        for (const row of rawRows) {
          const aid = readGuid(row.agent_id);
          const cid = readGuid(row.id);
          if (!aid || !cid || branchCloneIds.has(aid)) continue;
          visibleRows.push({ cid, row });
        }

        if (visibleRows.length === 0) {
          return { connectors: [] };
        }

        // EF Core translates `orderby agent.Name, connector.EntryType` to SQLite BINARY (UTF-8 bytes).
        visibleRows.sort((left, right) => {
          const nameCmp = compareUtf8Binary(
            typeof left.row.agent_name === 'string' ? left.row.agent_name : '',
            typeof right.row.agent_name === 'string' ? right.row.agent_name : '',
          );
          if (nameCmp !== 0) return nameCmp;
          return compareUtf8Binary(
            typeof left.row.entry_type === 'string' ? left.row.entry_type : '',
            typeof right.row.entry_type === 'string' ? right.row.entry_type : '',
          );
        });

        const connectorIds = visibleRows.map((item) => item.cid);
        const activeTokenCounts = loadActiveTokenCounts(db, schema, connectorIds, nowMs);
        const leasesByConnector = loadMapByConnector(db, schema, 'receiver_leases', LEASE_COLS, connectorIds);
        const endpointsByConnector = loadMapByConnector(db, schema, 'receiver_endpoints', ENDPOINT_COLS, connectorIds);

        return {
          connectors: visibleRows.map(({ cid, row }) => toConnectorView({
            connectorRow: row,
            agentName: typeof row.agent_name === 'string' ? row.agent_name : null,
            activeTokenCount: activeTokenCounts.get(cid) ?? 0,
            leaseRow: leasesByConnector.get(cid) ?? null,
            endpointRow: endpointsByConnector.get(cid) ?? null,
            nowMs,
          })),
        };
      }, signal);
    },
  });
}
