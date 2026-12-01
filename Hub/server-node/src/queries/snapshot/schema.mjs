/**
 * Schema inspection, normalization, and validation helpers for the
 * `queries/GetSnapshotAsync` read slice, shared across projects, members,
 * tasks, recent branch messages, and event cursors inside one read transaction.
 */
import { BUSINESS_ERROR_CODES, BusinessError, Fail } from '../../contracts/errors.mjs';
import { RawJsonNumber } from '../../contracts/json.mjs';
import {
  compareGuidD,
  inspectMessageQuerySchema,
  readGuidArray,
  readNullableInt,
} from '../messages/schema.mjs';
import {
  EMPTY_GUID,
  compareOrdinal,
  compareTimestampsAsc,
  guidToN,
  hasColumn,
  hasTable,
  isActiveRunState,
  isTerminalTaskState,
  parseTimestampMs,
  readBool,
  readGuid,
  readInt,
  readTimestamp,
  safeParseJson,
  selectColumns,
  sqlPlaceholders,
  toWireTaskState,
  tryParseGuid,
} from '../projects/schema.mjs';

export {
  EMPTY_GUID,
  compareGuidD,
  compareOrdinal,
  compareTimestampsAsc,
  guidToN,
  hasColumn,
  hasTable,
  isActiveRunState,
  isTerminalTaskState,
  parseTimestampMs,
  readBool,
  readGuid,
  readGuidArray,
  readInt,
  readNullableInt,
  readTimestamp,
  safeParseJson,
  selectColumns,
  sqlPlaceholders,
  toWireTaskState,
  tryParseGuid,
};

const SNAPSHOT_TABLES = Object.freeze([
  'teams',
  'team_roles',
  'projects',
  'project_members',
  'agents',
  'connectors',
  'participation_receipts',
  'friend_clones',
  'conversation_branches',
  'receiver_reports',
  'receiver_leases',
  'receiver_turn_stops',
  'receiver_runtime_snapshots',
  'receiver_cost_scopes',
  'receiver_quota_states',
  'messages',
  'message_attachments',
  'tasks',
  'runs',
  'execution_spans',
  'telemetry_reports',
  'events',
  'inbox',
  'interactions',
]);

/**
 * Inspect table and column availability across every table used by
 * `GetSnapshotAsync` inside a single read transaction so both current
 * (Migration 055+) and historical SQLite schemas can be queried cleanly.
 *
 * @param {import('node:sqlite').DatabaseSync} db
 * @returns {Map<string, Set<string>>}
 */
export function inspectSnapshotSchema(db) {
  const existing = new Set(
    db.prepare("SELECT name FROM sqlite_master WHERE type = 'table'").all().map((row) => row.name),
  );
  const schema = new Map();
  for (const table of SNAPSHOT_TABLES) {
    if (!existing.has(table)) continue;
    const cols = db.prepare(`PRAGMA table_info("${table}")`).all().map((row) => row.name);
    schema.set(table, new Set(cols));
  }
  return schema;
}

/**
 * Resolve UTC epoch milliseconds from a fixed or live Hub clock.
 *
 * @param {{ utcNowMs?: () => number, nowMs?: () => number, utcNow?: () => string | Date } | null | undefined} clock
 * @returns {number}
 */
export function resolveClockNowMs(clock) {
  if (!clock) return Date.now();
  if (typeof clock.utcNowMs === 'function') return clock.utcNowMs();
  if (typeof clock.nowMs === 'function') return clock.nowMs();
  if (typeof clock.utcNow === 'function') {
    const parsed = parseTimestampMs(clock.utcNow());
    if (parsed !== null) return parsed;
  }
  return Date.now();
}

/**
 * Validate the current caller principal matching Hub query authorization.
 *
 * @param {unknown} explicitPrincipal
 * @param {{ current?: unknown } | null | undefined} [principalAccessor]
 * @returns {object}
 */
export function requireValidPrincipal(explicitPrincipal, principalAccessor = null) {
  const principal = explicitPrincipal !== undefined ? explicitPrincipal : (principalAccessor?.current ?? null);
  if (
    !principal
    || typeof principal !== 'object'
    || typeof principal.isAdmin !== 'boolean'
    || typeof principal.canAccess !== 'function'
  ) {
    throw new BusinessError(BUSINESS_ERROR_CODES.Unauthenticated, 'An authenticated principal is required.');
  }
  return principal;
}

/**
 * Validate a non-empty GUID query parameter matching `LoadProject` 404 semantics.
 *
 * @param {unknown} value
 * @param {string} entityName
 * @returns {string}
 */
export function requireGuidInput(value, entityName) {
  const normalized = tryParseGuid(value);
  if (normalized === null || normalized === EMPTY_GUID) {
    throw Fail.notFound(entityName);
  }
  return normalized;
}

/**
 * Preserve exact `Int64` integers (e.g. `events.seq` cursors and attachment byte sizes)
 * across IEEE-754 bounds using `RawJsonNumber`.
 *
 * @param {unknown} value
 * @returns {number | RawJsonNumber}
 */
export function exactInteger(value) {
  if (value instanceof RawJsonNumber) return value;
  if (typeof value === 'bigint') {
    const numeric = Number(value);
    return Number.isSafeInteger(numeric) && BigInt(numeric) === value
      ? numeric
      : new RawJsonNumber(value.toString());
  }
  if (typeof value === 'number' && Number.isSafeInteger(value)) return value;
  if (typeof value === 'string' && /^-?\d+$/.test(value)) {
    const asBigInt = BigInt(value);
    const numeric = Number(asBigInt);
    return Number.isSafeInteger(numeric) && BigInt(numeric) === asBigInt
      ? numeric
      : new RawJsonNumber(value);
  }
  return 0;
}

export { inspectMessageQuerySchema };
