import { AsyncLocalStorage } from 'node:async_hooks';
import { BUSINESS_ERROR_CODES, BusinessError } from '../contracts/errors.mjs';
import {
  formatUtcTimestamp,
  parseUtcTimestamp,
  parseUtcTimestampToTicks,
} from '../contracts/json.mjs';
import { sha256Hex } from '../crypto/secrets.mjs';
import { normalizeGuidD } from '../tenant/data-directory.mjs';

export const PRINCIPAL_KIND = Object.freeze({
  UserAdmin: 'UserAdmin',
  Connector: 'Connector',
  ReceiverCredential: 'ReceiverCredential',
});

const LAST_SEEN_WRITE_INTERVAL_MS = 60_000;

function normalizeGuidSet(values) {
  const out = new Set();
  if (!values) return out;
  for (const item of values) {
    const normalized = normalizeGuidD(item);
    if (normalized) out.add(normalized);
  }
  return out;
}

function normalizePermissionSet(values) {
  const out = new Set();
  if (!values) return out;
  for (const item of values) {
    if (typeof item === 'string' && item.length > 0) {
      out.add(item);
    }
  }
  return out;
}

function parseJsonStringArray(raw) {
  if (typeof raw !== 'string' || raw.length === 0) {
    return [];
  }
  const parsed = JSON.parse(raw);
  return Array.isArray(parsed) ? parsed : [];
}

/**
 * Create an immutable authenticated principal matching `HarnessHub.Application.Security.ExecutionPrincipal`.
 *
 * @param {{
 *   principalId: string,
 *   kind: 'UserAdmin' | 'Connector' | 'ReceiverCredential',
 *   teamId?: string | null,
 *   agentId?: string | null,
 *   connectorId?: string | null,
 *   tokenId?: string | null,
 *   allowedProjectIds?: Iterable<string>,
 *   permissions?: Iterable<string>,
 * }} fields
 */
export function createExecutionPrincipal(fields) {
  if (!fields || typeof fields.principalId !== 'string' || fields.principalId.trim().length === 0) {
    throw new Error('ExecutionPrincipal requires a non-empty principalId.');
  }
  const kind = fields.kind;
  const isAdmin = kind === PRINCIPAL_KIND.UserAdmin;
  const allowedProjectIds = normalizeGuidSet(fields.allowedProjectIds);
  const permissions = normalizePermissionSet(fields.permissions);

  return Object.freeze({
    principalId: fields.principalId,
    kind,
    teamId: fields.teamId ? normalizeGuidD(fields.teamId) : null,
    agentId: fields.agentId ? normalizeGuidD(fields.agentId) : null,
    connectorId: fields.connectorId ? normalizeGuidD(fields.connectorId) : null,
    tokenId: fields.tokenId ? normalizeGuidD(fields.tokenId) : null,
    allowedProjectIds,
    permissions,
    get isAdmin() {
      return isAdmin;
    },
    canAccess(projectId) {
      if (isAdmin) return true;
      const normalized = normalizeGuidD(projectId);
      return Boolean(normalized && allowedProjectIds.has(normalized));
    },
    hasPermission(permission) {
      if (isAdmin) return true;
      return typeof permission === 'string' && permissions.has(permission);
    },
  });
}

/**
 * Create the local administrator principal (`PrincipalKind.UserAdmin`).
 * @param {{ principalId?: string, teamId?: string | null }} [options]
 */
export function createAdminPrincipal(options = {}) {
  return createExecutionPrincipal({
    principalId: options.principalId ?? 'local-user',
    kind: PRINCIPAL_KIND.UserAdmin,
    teamId: options.teamId ?? null,
    allowedProjectIds: [],
    permissions: [],
  });
}

/**
 * Create a receiver discovery principal (`PrincipalKind.ReceiverCredential`).
 * Holds no project allowlist or permissions.
 * @param {string} principalId
 */
export function createReceiverCredentialPrincipal(principalId) {
  return createExecutionPrincipal({
    principalId,
    kind: PRINCIPAL_KIND.ReceiverCredential,
    allowedProjectIds: [],
    permissions: [],
  });
}

/**
 * Async-safe principal accessor analogous to `IPrincipalAccessor`, safe under concurrent requests.
 * Callers can either pass `principal` explicitly per command or bind one via `run(principal, fn)`.
 */
export function createPrincipalAccessor(defaultPrincipal = null) {
  const storage = new AsyncLocalStorage();
  return Object.freeze({
    get current() {
      return storage.getStore() ?? defaultPrincipal;
    },
    run(principal, fn) {
      return storage.run(principal, fn);
    },
  });
}

function isTokenUsable(accessTokenRow, nowTicks) {
  if (!accessTokenRow || accessTokenRow.revoked_at !== null) {
    return false;
  }
  if (accessTokenRow.expires_at === null) {
    return true;
  }
  return parseUtcTimestampToTicks(accessTokenRow.expires_at) > nowTicks;
}

function isLastSeenStale(lastSeenAt, nowMs) {
  if (lastSeenAt === null || lastSeenAt === undefined) {
    return true;
  }
  return nowMs - parseUtcTimestamp(lastSeenAt) >= LAST_SEEN_WRITE_INTERVAL_MS;
}

function buildConnectorPrincipal(db, agentRow, connectorRow, tokenRow) {
  const allowlist = Array.from(normalizeGuidSet(parseJsonStringArray(connectorRow.project_allowlist_json)));
  const excluded = new Set();

  if (allowlist.length > 0) {
    const placeholders = allowlist.map(() => '?').join(', ');
    const archivedRows = db
      .prepare(`SELECT id FROM projects WHERE id IN (${placeholders}) AND archived_at IS NOT NULL;`)
      .all(...allowlist);
    for (const row of archivedRows) {
      const id = normalizeGuidD(row.id);
      if (id) excluded.add(id);
    }

    // A task conversation scope cannot outlive its parent group's authorization
    // (`ConnectorAuthenticator.cs:170-183`).
    const taskScopes = db
      .prepare(`SELECT id, group_project_id FROM projects WHERE id IN (${placeholders}) AND group_project_id IS NOT NULL;`)
      .all(...allowlist);
    if (taskScopes.length > 0) {
      const allowSet = new Set(allowlist);
      const parentIds = Array.from(normalizeGuidSet(taskScopes.map((s) => s.group_project_id)));
      const liveParents = new Set();
      const memberParents = new Set();
      if (parentIds.length > 0) {
        const parentPlaceholders = parentIds.map(() => '?').join(', ');
        const liveRows = db
          .prepare(`SELECT id FROM projects WHERE id IN (${parentPlaceholders}) AND archived_at IS NULL;`)
          .all(...parentIds);
        for (const r of liveRows) {
          const id = normalizeGuidD(r.id);
          if (id) liveParents.add(id);
        }
        const memberRows = db
          .prepare(
            `SELECT project_id FROM project_members WHERE agent_id = ? AND project_id IN (${parentPlaceholders});`,
          )
          .all(agentRow.id, ...parentIds);
        for (const r of memberRows) {
          const id = normalizeGuidD(r.project_id);
          if (id) memberParents.add(id);
        }
      }

      for (const scope of taskScopes) {
        const scopeId = normalizeGuidD(scope.id);
        const parentId = normalizeGuidD(scope.group_project_id);
        if (
          scopeId &&
          (!parentId || !allowSet.has(parentId) || !liveParents.has(parentId) || !memberParents.has(parentId))
        ) {
          excluded.add(scopeId);
        }
      }
    }
  }

  return createExecutionPrincipal({
    principalId: normalizeGuidD(connectorRow.id) ?? String(connectorRow.id),
    kind: PRINCIPAL_KIND.Connector,
    teamId: agentRow.team_id,
    agentId: agentRow.id,
    connectorId: connectorRow.id,
    tokenId: tokenRow.id,
    allowedProjectIds: allowlist.filter((id) => !excluded.has(id)),
    permissions: parseJsonStringArray(agentRow.permissions_json),
  });
}

function loadAndVerifyConnector(db, { digest = null, tokenId = null, connectorId = null }, nowMs) {
  const nowTicks = parseUtcTimestampToTicks(formatUtcTimestamp(nowMs));

  const accessToken = digest !== null
    ? db.prepare('SELECT id, connector_id, token_digest, expires_at, revoked_at FROM access_tokens WHERE token_digest = ?;').get(digest)
    : db.prepare('SELECT id, connector_id, token_digest, expires_at, revoked_at FROM access_tokens WHERE id = ?;').get(tokenId);

  if (digest !== null && !accessToken) {
    throw new BusinessError(BUSINESS_ERROR_CODES.Unauthenticated, 'The bearer token is not recognized.');
  }
  if (!accessToken || !isTokenUsable(accessToken, nowTicks)) {
    throw new BusinessError(BUSINESS_ERROR_CODES.TokenRevoked, 'The access token is revoked or expired.');
  }
  if (connectorId !== null && normalizeGuidD(accessToken.connector_id) !== normalizeGuidD(connectorId)) {
    throw new BusinessError(BUSINESS_ERROR_CODES.TokenRevoked, 'The access token is revoked or expired.');
  }

  const connector = db
    .prepare('SELECT id, agent_id, project_allowlist_json, last_seen_at, revoked_at FROM connectors WHERE id = ?;')
    .get(accessToken.connector_id);
  if (!connector || connector.revoked_at !== null) {
    throw new BusinessError(BUSINESS_ERROR_CODES.TokenRevoked, 'The connector is revoked.');
  }

  const agent = db
    .prepare('SELECT id, team_id, permissions_json, archived FROM agents WHERE id = ?;')
    .get(connector.agent_id);
  if (!agent || agent.archived !== 0) {
    throw new BusinessError(BUSINESS_ERROR_CODES.TokenRevoked, 'The member is archived.');
  }

  return {
    principal: buildConnectorPrincipal(db, agent, connector, accessToken),
    connector,
  };
}

/**
 * Database-backed connector token authentication & per-command revalidation matching
 * `HarnessHub.Application.Services.ConnectorAuthenticator`.
 */
export class ConnectorAuthenticator {
  #storage;
  #clock;
  #hashToken;

  /**
   * @param {{ withRead: Function, withWrite: Function }} storage
   * @param {{ clock?: () => Date | number, hashToken?: (token: string) => string }} [options]
   */
  constructor(storage, options = {}) {
    if (!storage || typeof storage.withRead !== 'function' || typeof storage.withWrite !== 'function') {
      throw new Error('ConnectorAuthenticator requires a storage session manager or runtime with withRead/withWrite.');
    }
    this.#storage = storage;
    this.#clock = options.clock ?? (() => new Date());
    this.#hashToken = options.hashToken ?? sha256Hex;
  }

  /**
   * Authenticate a plaintext bearer token and perform 60s-throttled advisory `last_seen_at` refresh.
   * @param {string} token
   * @param {{ signal?: AbortSignal }} [options]
   */
  async authenticate(token, options = {}) {
    if (typeof token !== 'string' || token.trim().length === 0 || token.length > 512) {
      throw new BusinessError(BUSINESS_ERROR_CODES.Unauthenticated, 'A bearer token is required.');
    }
    const digest = this.#hashToken(token);
    const nowValue = this.#clock();
    const nowIso = formatUtcTimestamp(nowValue);
    const nowMs = parseUtcTimestamp(nowIso);

    const { principal, connector } = await this.#storage.withRead(
      (db) => loadAndVerifyConnector(db, { digest }, nowMs),
      { signal: options.signal },
    );

    if (isLastSeenStale(connector.last_seen_at, nowMs)) {
      await this.#touchLastSeen(connector.id, nowMs, nowIso, options.signal);
    }

    return principal;
  }

  /**
   * Reload persisted token, connector, agent, and effective project allowlist before idempotency replay
   * or command execution so a revoked/downgraded connector cannot replay prior success.
   * @param {ReturnType<typeof createExecutionPrincipal>} principal
   * @param {{ signal?: AbortSignal }} [options]
   */
  async revalidate(principal, options = {}) {
    if (!principal) {
      throw new BusinessError(BUSINESS_ERROR_CODES.Unauthenticated, 'An authenticated principal is required.');
    }
    if (principal.isAdmin) {
      return principal;
    }
    if (!principal.tokenId || !principal.connectorId) {
      throw new BusinessError(BUSINESS_ERROR_CODES.Unauthenticated, 'The connector principal is incomplete.');
    }

    const nowIso = formatUtcTimestamp(this.#clock());
    const nowMs = parseUtcTimestamp(nowIso);

    return this.#storage.withRead(
      (db) => {
        const { principal: refreshed } = loadAndVerifyConnector(
          db,
          { tokenId: principal.tokenId, connectorId: principal.connectorId },
          nowMs,
        );
        return refreshed;
      },
      { signal: options.signal },
    );
  }

  async #touchLastSeen(connectorId, nowMs, nowIso, signal) {
    try {
      await this.#storage.withWrite(
        (db) => {
          const row = db
            .prepare('SELECT id, last_seen_at, revoked_at FROM connectors WHERE id = ?;')
            .get(connectorId);
          if (!row || row.revoked_at !== null || !isLastSeenStale(row.last_seen_at, nowMs)) {
            return;
          }
          db.prepare('UPDATE connectors SET last_seen_at = ? WHERE id = ?;').run(nowIso, connectorId);
        },
        { signal },
      );
    } catch (error) {
      if (error instanceof BusinessError && error.code === BUSINESS_ERROR_CODES.StorageBusy) {
        // Advisory refresh only; skipped on transient storage contention (ConnectorAuthenticator.cs:116).
        return;
      }
      throw error;
    }
  }
}
