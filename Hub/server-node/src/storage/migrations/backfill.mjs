import crypto from 'node:crypto';
import { MIGRATION_ERROR_CODES, MigrationError } from './errors.mjs';

export const AUTO_TITLE_MAX_LENGTH = 40;
export const EMPTY_GUID = '00000000-0000-0000-0000-000000000000';

const WHITESPACE_OR_CONTROL_RE = /^[\p{White_Space}\p{Cc}]$/u;

/**
 * Format a Date into EF Core `UtcTimestampConverter` wire format (`yyyy-MM-dd'T'HH:mm:ss.fff'Z'`).
 * @param {Date} [date]
 * @returns {string}
 */
export function formatUtcTimestamp(date = new Date()) {
  if (!(date instanceof Date) || Number.isNaN(date.getTime())) {
    throw new RangeError('Expected a valid Date instance.');
  }
  return date.toISOString();
}

/**
 * Derive an automatic branch title matching `ConversationBranch.DeriveAutoTitle`:
 * first non-blank `\n`-delimited line with whitespace/control runs collapsed to single ASCII spaces,
 * truncated to at most 40 UTF-16 code units without splitting a surrogate pair.
 * @param {string | null | undefined} body
 * @returns {string | null}
 */
export function deriveAutoTitle(body) {
  if (typeof body !== 'string' || body.length === 0) return null;

  for (const rawLine of body.split('\n')) {
    let out = '';
    let pendingSpace = false;

    for (let i = 0; i < rawLine.length; i += 1) {
      const ch = rawLine[i];
      if (WHITESPACE_OR_CONTROL_RE.test(ch)) {
        pendingSpace = out.length > 0;
        continue;
      }
      if (pendingSpace) {
        out += ' ';
        pendingSpace = false;
      }
      out += ch;
    }

    if (out.length === 0) continue;
    if (out.length <= AUTO_TITLE_MAX_LENGTH) return out;

    let end = AUTO_TITLE_MAX_LENGTH;
    const lastUnit = out.charCodeAt(end - 1);
    if (lastUnit >= 0xd800 && lastUnit <= 0xdbff) {
      end -= 1;
    }
    return out.slice(0, end);
  }

  return null;
}

function hasTable(db, tableName) {
  const row = db
    .prepare("SELECT 1 AS found FROM sqlite_master WHERE type = 'table' AND name = ? LIMIT 1;")
    .get(tableName);
  return row !== undefined;
}

/**
 * Replace any empty/zero UUID `membership_id` rows with unique lowercase v4 UUIDs.
 * Mirrors `StorageInitializer` lines 121-132.
 * @param {import('node:sqlite').DatabaseSync} db
 * @returns {number} Number of rows updated.
 */
export function backfillLegacyMemberships(db) {
  if (!hasTable(db, 'project_members')) return 0;
  const cols = db.prepare('PRAGMA table_info("project_members");').all();
  if (!cols.some((col) => col.name === 'membership_id')) return 0;

  const legacyRows = db
    .prepare(
      'SELECT "project_id", "agent_id" FROM "project_members" WHERE "membership_id" = ? OR "membership_id" = \'\';',
    )
    .all(EMPTY_GUID);
  if (legacyRows.length === 0) return 0;

  const updateStmt = db.prepare(
    'UPDATE "project_members" SET "membership_id" = ? WHERE "project_id" = ? AND "agent_id" = ?;',
  );
  for (const row of legacyRows) {
    updateStmt.run(crypto.randomUUID(), row.project_id, row.agent_id);
  }
  return legacyRows.length;
}

/**
 * Backfill `auto_title` on initial branches (`ordinal = 1`, live, untitled, non-empty)
 * using the first qualifying top-level `text` message.
 * Mirrors `StorageInitializer` lines 134-156 (`conversation-branches.md §12`).
 * @param {import('node:sqlite').DatabaseSync} db
 * @returns {number} Number of branches updated.
 */
export function backfillConversationBranchAutoTitles(db) {
  if (!hasTable(db, 'conversation_branches') || !hasTable(db, 'messages')) return 0;
  const branchCols = new Set(
    db.prepare('PRAGMA table_info("conversation_branches");').all().map((col) => col.name),
  );
  if (!branchCols.has('deleted_at') || !branchCols.has('auto_title')) return 0;

  const untitled = db
    .prepare(
      `SELECT "branch_id"
       FROM "conversation_branches"
       WHERE "deleted_at" IS NULL
         AND "ordinal" = 1
         AND "auto_title" IS NULL
         AND "message_count" > 0;`,
    )
    .all();
  if (untitled.length === 0) return 0;

  const selectBodies = db.prepare(
    `SELECT "body"
     FROM "messages"
     WHERE "branch_id" = ?
       AND "parent_message_id" IS NULL
       AND "kind" = 'text'
     ORDER BY "created_at" ASC, "id" ASC
     LIMIT 50;`,
  );
  const updateTitle = db.prepare(
    'UPDATE "conversation_branches" SET "auto_title" = ? WHERE "branch_id" = ?;',
  );

  let updated = 0;
  for (const branch of untitled) {
    const messages = selectBodies.all(branch.branch_id);
    for (const message of messages) {
      const title = deriveAutoTitle(message.body);
      if (title !== null) {
        updateTitle.run(title, branch.branch_id);
        updated += 1;
        break;
      }
    }
  }
  return updated;
}

/**
 * Ensure the singleton `hub_instance` row exists without overwriting an existing `instance_id`.
 * Mirrors `StorageInitializer` lines 158-168.
 * @param {import('node:sqlite').DatabaseSync} db
 * @param {{ now?: Date }} [options]
 * @returns {{ instanceId: string | null, created: boolean }}
 */
export function ensureHubInstance(db, options = {}) {
  if (!hasTable(db, 'hub_instance')) {
    return { instanceId: null, created: false };
  }

  const rows = db.prepare('SELECT "id", "instance_id" FROM "hub_instance";').all();
  if (rows.length > 1) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.InconsistentHubInstance,
      `Expected at most 1 row in hub_instance, found ${rows.length}.`,
      { details: { rowCount: rows.length } },
    );
  }

  if (rows.length === 1) {
    return { instanceId: String(rows[0].instance_id), created: false };
  }

  const instanceId = crypto.randomUUID();
  const createdAt = formatUtcTimestamp(options.now ?? new Date());
  db.prepare(
    'INSERT INTO "hub_instance" ("id", "instance_id", "created_at") VALUES (1, ?, ?);',
  ).run(instanceId, createdAt);

  return { instanceId, created: true };
}

/**
 * Run all post-migration data backfills matching `StorageInitializer.InitializeCoreAsync`.
 * @param {import('node:sqlite').DatabaseSync} db
 * @param {{ now?: Date }} [options]
 * @returns {{
 *   updatedMemberships: number,
 *   updatedBranchTitles: number,
 *   hubInstanceId: string | null,
 *   hubInstanceCreated: boolean,
 * }}
 */
export function applyStorageBackfills(db, options = {}) {
  const updatedMemberships = backfillLegacyMemberships(db);
  const updatedBranchTitles = backfillConversationBranchAutoTitles(db);
  const { instanceId, created } = ensureHubInstance(db, options);

  return {
    updatedMemberships,
    updatedBranchTitles,
    hubInstanceId: instanceId,
    hubInstanceCreated: created,
  };
}
