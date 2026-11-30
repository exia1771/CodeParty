/**
 * Schema inspection, primitive normalization, comparison, and fixed-point
 * arithmetic helpers shared across project/member/team read queries.
 */
import { formatUtcTimestamp, parseUtcTimestamp, parseUtcTimestampToTicks } from '../../contracts/json.mjs';

export const EMPTY_GUID = '00000000-0000-0000-0000-000000000000';

const GUID_BRACED_RE = /^[{(]?([0-9a-fA-F]{32}|[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})[)}]?$/;
const SCALE_10_12 = 1_000_000_000_000n;
const SIGNED_DECIMAL_RE = /^(-)?([0-9]+)(?:\.([0-9]+))?$/;

const ALLOWLISTED_TABLES = Object.freeze([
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
  'tasks',
  'runs',
  'execution_spans',
  'telemetry_reports',
  'events',
  'inbox',
  'interactions',
]);

const RUN_STATE_WIRE = Object.freeze({
  accepted: 'accepted',
  running: 'running',
  cancelrequested: 'cancel_requested',
  cancel_requested: 'cancel_requested',
  succeeded: 'succeeded',
  failed: 'failed',
  interrupted: 'interrupted',
  unknown: 'unknown',
});

const ACTIVE_RUN_WIRE_STATES = new Set(['accepted', 'running', 'cancel_requested', 'unknown']);
const FINAL_RUN_WIRE_STATES = new Set(['succeeded', 'failed', 'interrupted']);

const TASK_STATE_WIRE = Object.freeze({
  pending: 'pending',
  ready: 'ready',
  running: 'running',
  waiting: 'waiting',
  inreview: 'in_review',
  in_review: 'in_review',
  blocked: 'blocked',
  completed: 'completed',
  failed: 'failed',
  canceled: 'canceled',
});

const TERMINAL_TASK_WIRE_STATES = new Set(['completed', 'canceled', 'failed']);

const SPAN_KIND_WIRE = Object.freeze({
  root: 'root',
  subagent: 'sub_agent',
  sub_agent: 'sub_agent',
});

/**
 * Inspect table and column availability inside a single read transaction so
 * both current (Migration 055) and older SQLite schemas can be queried cleanly.
 *
 * @param {import('node:sqlite').DatabaseSync} db
 * @returns {Map<string, Set<string>>}
 */
export function inspectProjectQuerySchema(db) {
  const existing = new Set(
    db.prepare("SELECT name FROM sqlite_master WHERE type = 'table'").all().map((row) => row.name),
  );
  const schema = new Map();
  for (const table of ALLOWLISTED_TABLES) {
    if (!existing.has(table)) continue;
    const cols = db.prepare(`PRAGMA table_info("${table}")`).all().map((row) => row.name);
    schema.set(table, new Set(cols));
  }
  return schema;
}

/**
 * Check whether an allowlisted table exists in the inspected schema.
 *
 * @param {Map<string, Set<string>>} schema
 * @param {string} table
 * @returns {boolean}
 */
export function hasTable(schema, table) {
  return schema.has(table);
}

/**
 * Check whether a specific column exists on a table in the inspected schema.
 *
 * @param {Map<string, Set<string>>} schema
 * @param {string} table
 * @param {string} column
 * @returns {boolean}
 */
export function hasColumn(schema, table, column) {
  return schema.get(table)?.has(column) === true;
}

/**
 * Build a column projection list substituting SQL fallback expressions when a
 * column is absent on an older un-migrated SQLite schema.
 *
 * @param {Map<string, Set<string>>} schema
 * @param {string} table
 * @param {Array<[string, string]>} specs Pairs of `[columnName, fallbackSqlExpr]`.
 * @param {string} [alias]
 * @returns {string}
 */
export function selectColumns(schema, table, specs, alias = '') {
  const cols = schema.get(table);
  const prefix = alias ? `${alias}.` : '';
  return specs
    .map(([column, fallback]) => (cols?.has(column) ? `${prefix}${column}` : `${fallback} AS ${column}`))
    .join(', ');
}

/**
 * Build SQL placeholders `(?, ?, ...)` for a non-empty parameter list.
 *
 * @param {number} count
 * @returns {string}
 */
export function sqlPlaceholders(count) {
  return Array(count).fill('?').join(', ');
}

/**
 * Parse a GUID string (D/N/B/P formats) into lowercase hyphenated `D` form.
 * Returns `null` for nullish, empty, or malformed values.
 *
 * @param {unknown} value
 * @returns {string | null}
 */
export function tryParseGuid(value) {
  if (typeof value !== 'string') return null;
  const trimmed = value.trim();
  if (trimmed.length === 0) return null;
  if (trimmed.startsWith('(') !== trimmed.endsWith(')') || trimmed.startsWith('{') !== trimmed.endsWith('}')) {
    return null;
  }
  const match = GUID_BRACED_RE.exec(trimmed);
  if (!match) return null;
  const hex = match[1].replaceAll('-', '').toLowerCase();
  if (hex.length !== 32) return null;
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

/**
 * Parse a stored SQLite GUID column, returning lowercase `D` or `fallback`.
 *
 * @param {unknown} value
 * @param {string | null} [fallback]
 * @returns {string | null}
 */
export function readGuid(value, fallback = null) {
  return tryParseGuid(value) ?? fallback;
}

/**
 * Convert a GUID to compact 32-hex `N` form matching C# `Guid.ToString("N")`.
 *
 * @param {string | null | undefined} guid
 * @returns {string | null}
 */
export function guidToN(guid) {
  const parsed = tryParseGuid(guid);
  return parsed ? parsed.replaceAll('-', '') : null;
}

/**
 * Format a SQLite stored timestamp to millisecond-precision UTC ISO `...fffZ`
 * matching `UtcTimestampConverter`, returning `null` if null or unparseable.
 *
 * @param {unknown} value
 * @returns {string | null}
 */
export function readTimestamp(value) {
  if (value === null || value === undefined || value === '') return null;
  if (value instanceof Date) {
    return Number.isNaN(value.getTime()) ? null : formatUtcTimestamp(value);
  }
  if (typeof value !== 'string') return null;
  try {
    return formatUtcTimestamp(parseUtcTimestampToTicks(value));
  } catch {
    return null;
  }
}

/**
 * Parse a timestamp into UTC epoch milliseconds (floored to ms matching .NET ticks),
 * or `null` when absent/invalid.
 *
 * @param {unknown} value
 * @returns {number | null}
 */
export function parseTimestampMs(value) {
  if (value === null || value === undefined || value === '') return null;
  if (typeof value === 'number') return Number.isFinite(value) ? value : null;
  if (value instanceof Date) return Number.isNaN(value.getTime()) ? null : value.getTime();
  if (typeof value !== 'string') return null;
  try {
    return parseUtcTimestamp(value);
  } catch {
    const ms = Date.parse(value);
    return Number.isFinite(ms) ? ms : null;
  }
}

/**
 * Compare two UTC timestamps chronologically (exact sub-ms tick precision when strings).
 *
 * @param {string | null | undefined} left
 * @param {string | null | undefined} right
 * @returns {number}
 */
export function compareTimestampsAsc(left, right) {
  if (left == null && right == null) return 0;
  if (left == null) return -1;
  if (right == null) return 1;
  try {
    const a = parseUtcTimestampToTicks(left);
    const b = parseUtcTimestampToTicks(right);
    if (a < b) return -1;
    if (a > b) return 1;
    return 0;
  } catch {
    return compareOrdinal(String(left), String(right));
  }
}

/**
 * Compare two strings by UTF-16 code units matching .NET `StringComparer.Ordinal`.
 *
 * @param {string | null | undefined} left
 * @param {string | null | undefined} right
 * @returns {number}
 */
export function compareOrdinal(left, right) {
  const a = left ?? '';
  const b = right ?? '';
  if (a < b) return -1;
  if (a > b) return 1;
  return 0;
}

/**
 * Parse JSON leniently like C# stored state deserializers (`null` on invalid JSON).
 *
 * @param {unknown} raw
 * @returns {unknown | null}
 */
export function safeParseJson(raw) {
  if (typeof raw !== 'string' || raw.trim().length === 0) return null;
  try {
    return JSON.parse(raw);
  } catch {
    return null;
  }
}

/**
 * Parse a JSON array of strings safely.
 *
 * @param {unknown} raw
 * @returns {string[]}
 */
export function readStringArrayJson(raw) {
  const parsed = Array.isArray(raw) ? raw : safeParseJson(raw);
  if (!Array.isArray(parsed)) return [];
  return parsed.filter((item) => typeof item === 'string');
}

/**
 * Convert SQLite boolean (`0`/`1`/boolean) to JS boolean.
 *
 * @param {unknown} value
 * @param {boolean} [fallback]
 * @returns {boolean}
 */
export function readBool(value, fallback = false) {
  if (value === null || value === undefined) return fallback;
  if (typeof value === 'boolean') return value;
  if (typeof value === 'number') return value !== 0;
  if (typeof value === 'string') {
    const lowered = value.trim().toLowerCase();
    if (lowered === '1' || lowered === 'true') return true;
    if (lowered === '0' || lowered === 'false') return false;
  }
  return fallback;
}

/**
 * Convert SQLite integer column safely.
 *
 * @param {unknown} value
 * @param {number} [fallback]
 * @returns {number}
 */
export function readInt(value, fallback = 0) {
  if (typeof value === 'number' && Number.isSafeInteger(value)) return value;
  if (typeof value === 'bigint') return Number(value);
  if (typeof value === 'string' && value.trim().length > 0) {
    const n = Number(value);
    if (Number.isSafeInteger(n)) return n;
  }
  return fallback;
}

/**
 * Normalize SQLite stored or wire RunState string to wire snake_case.
 *
 * @param {unknown} value
 * @returns {string}
 */
export function toWireRunState(value) {
  if (typeof value !== 'string') return 'unknown';
  return RUN_STATE_WIRE[value.trim().toLowerCase()] ?? 'unknown';
}

/**
 * Return whether a wire/stored RunState represents an active execution.
 *
 * @param {unknown} value
 * @returns {boolean}
 */
export function isActiveRunState(value) {
  return ACTIVE_RUN_WIRE_STATES.has(toWireRunState(value));
}

/**
 * Return whether a wire/stored RunState is terminal (`final` telemetry freshness).
 *
 * @param {unknown} value
 * @returns {boolean}
 */
export function isFinalRunState(value) {
  return FINAL_RUN_WIRE_STATES.has(toWireRunState(value));
}

/**
 * Normalize SQLite stored or wire TaskState string to wire snake_case.
 *
 * @param {unknown} value
 * @returns {string}
 */
export function toWireTaskState(value) {
  if (typeof value !== 'string') return 'pending';
  return TASK_STATE_WIRE[value.trim().toLowerCase()] ?? 'pending';
}

/**
 * Return whether a TaskState is terminal (`Completed`, `Canceled`, `Failed`).
 *
 * @param {unknown} value
 * @returns {boolean}
 */
export function isTerminalTaskState(value) {
  return TERMINAL_TASK_WIRE_STATES.has(toWireTaskState(value));
}

/**
 * Normalize SQLite stored SpanKind string to wire snake_case (`root` / `sub_agent`).
 *
 * @param {unknown} value
 * @returns {string}
 */
export function toWireSpanKind(value) {
  if (typeof value !== 'string') return 'sub_agent';
  return SPAN_KIND_WIRE[value.trim().toLowerCase()] ?? 'sub_agent';
}

/**
 * Parse a decimal amount string with up to 12 fractional digits into fixed-point
 * BigInt units (`10^12`), matching `AgentLifetimeCosts.Units` in C#.
 *
 * @param {string} text
 * @returns {bigint}
 */
export function parseScaledAmount12(text) {
  if (typeof text !== 'string') throw new TypeError('Amount must be a decimal string.');
  const match = SIGNED_DECIMAL_RE.exec(text.trim());
  if (!match) throw new RangeError(`Invalid cost amount: ${text}`);
  const sign = match[1] ? -1n : 1n;
  const whole = BigInt(match[2]);
  const fracRaw = match[3] ?? '';
  if (fracRaw.length > 12) {
    throw new RangeError(`Cost amount exceeds 12 fractional digits: ${text}`);
  }
  const frac = fracRaw.length === 0 ? 0n : BigInt(fracRaw.padEnd(12, '0'));
  return sign * (whole * SCALE_10_12 + frac);
}

/**
 * Format fixed-point `10^12` BigInt units back to canonical decimal string without
 * trailing fractional zeros, matching `AgentLifetimeCosts.Format`.
 *
 * @param {bigint} units
 * @returns {string}
 */
export function formatScaledAmount12(units) {
  const negative = units < 0n;
  const abs = negative ? -units : units;
  const whole = abs / SCALE_10_12;
  const remainder = abs % SCALE_10_12;
  const prefix = negative ? '-' : '';
  if (remainder === 0n) return `${prefix}${whole}`;
  const fraction = remainder.toString().padStart(12, '0').replace(/0+$/, '');
  return `${prefix}${whole}.${fraction}`;
}
