/**
 * Schema inspection and primitive helpers for the message read slice.
 *
 * `inspectProjectQuerySchema` does not allowlist `message_attachments`, so this module keeps its
 * own narrow allowlist while reusing the shared GUID/timestamp/JSON readers from the project
 * queries slice.
 */
import {
  EMPTY_GUID,
  hasColumn,
  hasTable,
  parseTimestampMs,
  readBool,
  readGuid,
  readInt,
  readTimestamp,
  safeParseJson,
  selectColumns,
  sqlPlaceholders,
  tryParseGuid,
} from '../projects/schema.mjs';

export {
  EMPTY_GUID,
  hasColumn,
  hasTable,
  parseTimestampMs,
  readBool,
  readGuid,
  readInt,
  readTimestamp,
  safeParseJson,
  selectColumns,
  sqlPlaceholders,
  tryParseGuid,
};

const MESSAGE_TABLES = Object.freeze([
  'messages',
  'conversation_branches',
  'events',
  'projects',
  'project_members',
  'agents',
  'teams',
  'message_attachments',
  'interactions',
  'tasks',
  'runs',
]);

/**
 * Inspect the tables/columns this slice reads inside one read transaction.
 * @param {import('node:sqlite').DatabaseSync} db
 * @returns {Map<string, Set<string>>}
 */
export function inspectMessageQuerySchema(db) {
  const existing = new Set(
    db.prepare("SELECT name FROM sqlite_master WHERE type = 'table'").all().map((row) => row.name),
  );
  const schema = new Map();
  for (const table of MESSAGE_TABLES) {
    if (!existing.has(table)) continue;
    const cols = db.prepare(`PRAGMA table_info("${table}")`).all().map((row) => row.name);
    schema.set(table, new Set(cols));
  }
  return schema;
}

function guidParts(guid) {
  const normalized = tryParseGuid(guid);
  if (normalized === null) return null;
  const hex = normalized.replaceAll('-', '');
  const signedInt32 = (value) => (value >= 0x80000000 ? value - 0x100000000 : value);
  const signedInt16 = (value) => (value >= 0x8000 ? value - 0x10000 : value);
  return {
    a: signedInt32(Number.parseInt(hex.slice(0, 8), 16)),
    b: signedInt16(Number.parseInt(hex.slice(8, 12), 16)),
    c: signedInt16(Number.parseInt(hex.slice(12, 16), 16)),
    bytes: Array.from({ length: 8 }, (_, index) => Number.parseInt(hex.slice(16 + index * 2, 18 + index * 2), 16)),
  };
}

/**
 * Compare two GUID `D` strings exactly like .NET `Guid.CompareTo`: signed Int32/Int16 components
 * first, then the remaining eight bytes unsigned. Returns -1/0/1.
 *
 * @param {string} left
 * @param {string} right
 */
export function compareGuidD(left, right) {
  const a = guidParts(left);
  const b = guidParts(right);
  if (a === null || b === null) return 0;
  if (a.a !== b.a) return a.a < b.a ? -1 : 1;
  if (a.b !== b.b) return a.b < b.b ? -1 : 1;
  if (a.c !== b.c) return a.c < b.c ? -1 : 1;
  for (let index = 0; index < a.bytes.length; index += 1) {
    if (a.bytes[index] !== b.bytes[index]) return a.bytes[index] < b.bytes[index] ? -1 : 1;
  }
  return 0;
}

/**
 * Parse a JSON array of GUIDs, dropping malformed entries.
 * @param {unknown} raw
 * @returns {string[]}
 */
export function readGuidArray(raw) {
  const parsed = typeof raw === 'string' ? safeParseJson(raw) : raw;
  if (!Array.isArray(parsed)) return [];
  const out = [];
  for (const item of parsed) {
    const guid = tryParseGuid(item);
    if (guid !== null) out.push(guid);
  }
  return out;
}

/**
 * Read a nullable integer column without collapsing `null` to a default.
 * @param {unknown} value
 * @returns {number | null}
 */
export function readNullableInt(value) {
  if (value === null || value === undefined || value === '') return null;
  const parsed = Number(value);
  return Number.isSafeInteger(parsed) ? parsed : null;
}
