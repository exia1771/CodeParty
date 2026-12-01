/**
 * Read-only `QueryService.GetMessagesAsync` / `ReadBranchMessages` slice.
 *
 * Reads the project's current active branch, the flattened thread root plus its replies, and a
 * `before` keyset page ordered like C# (`created_at` desc then `Guid.CompareTo` desc, reversed to
 * ascending). Cleared branch history, deleted branches, task-conversation scopes, attachments,
 * reply stats, author names and desktop history cards are resolved from the same SQLite read.
 */
import { BusinessError, BUSINESS_ERROR_CODES, Fail } from '../../contracts/errors.mjs';
import { encodeCursor, tryDecodeCursor } from '../../contracts/json.mjs';
import { isActiveRunState, isTerminalTaskState } from '../projects/schema.mjs';
import { resolveStaleReason, toInteractionView } from './cards.mjs';
import {
  EMPTY_GUID,
  compareGuidD,
  hasColumn,
  hasTable,
  inspectMessageQuerySchema,
  parseTimestampMs,
  readGuid,
  readInt,
  readTimestamp,
  selectColumns,
  sqlPlaceholders,
  tryParseGuid,
} from './schema.mjs';
import { toMessageView } from './views.mjs';

const DEFAULT_PAGE_SIZE = 50;
const MAX_PAGE_SIZE = 100;

const PROJECT_COLS = [
  ['id', 'NULL'],
  ['team_id', 'NULL'],
  ['conversation_kind', "'group'"],
  ['group_project_id', 'NULL'],
  ['active_branch_id', 'NULL'],
  ['branch_revision', '0'],
  ['archived_at', 'NULL'],
];

const MESSAGE_COLS = [
  ['id', 'NULL'],
  ['project_id', 'NULL'],
  ['author_principal_id', "''"],
  ['author_agent_id', 'NULL'],
  ['author_connector_name', 'NULL'],
  ['parent_message_id', 'NULL'],
  ['reply_to_message_id', 'NULL'],
  ['task_id', 'NULL'],
  ['kind', "'text'"],
  ['body', "''"],
  ['interaction_id', 'NULL'],
  ['proposal_id', 'NULL'],
  ['execution_approval_id', 'NULL'],
  ['mentions_json', "'[]'"],
  ['client_message_id', 'NULL'],
  ['created_at', 'NULL'],
  ['branch_id', 'NULL'],
  ['context_branch_ids_json', 'NULL'],
  ['extension_mentions_json', 'NULL'],
];

const ATTACHMENT_COLS = [
  ['id', 'NULL'],
  ['message_id', 'NULL'],
  ['kind', "'file'"],
  ['name', "''"],
  ['media_type', "''"],
  ['byte_size', '0'],
  ['width', 'NULL'],
  ['height', 'NULL'],
  ['storage_ref', "''"],
  ['ordinal', '0'],
];

const INTERACTION_COLS = [
  ['id', 'NULL'],
  ['project_id', 'NULL'],
  ['message_id', 'NULL'],
  ['requester_agent_id', 'NULL'],
  ['requester_connector_id', 'NULL'],
  ['membership_id', 'NULL'],
  ['kind', "'text'"],
  ['title', "''"],
  ['body', 'NULL'],
  ['body_format', "'plain'"],
  ['options_json', "'[]'"],
  ['min_selections', 'NULL'],
  ['max_selections', 'NULL'],
  ['allow_text', '0'],
  ['action_json', 'NULL'],
  ['acceptance_json', 'NULL'],
  ['steps_json', 'NULL'],
  ['approval_options_json', "'[]'"],
  ['receiver_context_json', 'NULL'],
  ['task_id', 'NULL'],
  ['run_id', 'NULL'],
  ['state', "'pending'"],
  ['close_reason', 'NULL'],
  ['close_detail', 'NULL'],
  ['version', '1'],
  ['created_at', 'NULL'],
  ['expires_at', 'NULL'],
  ['closed_at', 'NULL'],
  ['response_decision', 'NULL'],
  ['response_approval_option_id', 'NULL'],
  ['response_option_ids_json', "'[]'"],
  ['response_step_answers_json', 'NULL'],
  ['response_text', 'NULL'],
  ['answered_by', 'NULL'],
  ['answered_at', 'NULL'],
  ['delivery_state', 'NULL'],
  ['delivery_detail', 'NULL'],
  ['delivery_updated_at', 'NULL'],
];

function resolveClockNowMs(clock) {
  if (!clock) return Date.now();
  if (typeof clock.utcNowMs === 'function') return clock.utcNowMs();
  if (typeof clock.nowMs === 'function') return clock.nowMs();
  if (typeof clock.utcNow === 'function') {
    const parsed = parseTimestampMs(clock.utcNow());
    if (parsed !== null) return parsed;
  }
  return Date.now();
}

function requireValidPrincipal(principal) {
  if (!principal
    || typeof principal !== 'object'
    || typeof principal.isAdmin !== 'boolean'
    || typeof principal.canAccess !== 'function') {
    throw new BusinessError(BUSINESS_ERROR_CODES.Unauthenticated, 'An authenticated principal is required.');
  }
  return principal;
}

function requireGuidInput(value, entityName) {
  const normalized = tryParseGuid(value);
  if (normalized === null || normalized === EMPTY_GUID) {
    throw Fail.notFound(entityName);
  }
  return normalized;
}

function isActiveMember(db, schema, projectId, agentId) {
  if (!agentId || !hasTable(schema, 'project_members') || !hasTable(schema, 'agents')) return false;
  const member = db
    .prepare('SELECT agent_id FROM project_members WHERE project_id = ? AND agent_id = ? LIMIT 1')
    .get(projectId, agentId);
  if (!member) return false;
  const agent = db.prepare('SELECT archived FROM agents WHERE id = ? LIMIT 1').get(agentId);
  return Boolean(agent) && readInt(agent.archived, 0) === 0;
}

function isMember(db, schema, projectId, agentId) {
  if (!agentId || !hasTable(schema, 'project_members')) return false;
  return Boolean(
    db.prepare('SELECT 1 AS found FROM project_members WHERE project_id = ? AND agent_id = ? LIMIT 1')
      .get(projectId, agentId),
  );
}

/**
 * Authorize and load a live (non-archived) project row matching `QueryService.LoadProject`.
 */
function loadProjectRow(db, schema, principal, projectId) {
  const normalizedId = requireGuidInput(projectId, 'Project');
  if (!principal.canAccess(normalizedId) || !hasTable(schema, 'projects')) {
    throw Fail.notFound('Project');
  }
  const project = db
    .prepare(`SELECT ${selectColumns(schema, 'projects', PROJECT_COLS)} FROM projects WHERE id = ? LIMIT 1`)
    .get(normalizedId);
  if (!project || readTimestamp(project.archived_at) !== null) {
    throw Fail.notFound('Project');
  }

  if (project.conversation_kind === 'task') {
    const groupId = readGuid(project.group_project_id);
    const archivedSelect = hasColumn(schema, 'projects', 'archived_at') ? 'archived_at' : 'NULL AS archived_at';
    const parentGroup = groupId
      ? db.prepare(`SELECT id, ${archivedSelect} FROM projects WHERE id = ? LIMIT 1`).get(groupId)
      : null;
    if (!parentGroup || readTimestamp(parentGroup.archived_at) !== null) {
      throw Fail.notFound('Project');
    }
    if (!principal.isAdmin && !isActiveMember(db, schema, groupId, principal.agentId)) {
      throw Fail.notFound('Project');
    }
  }

  if (!principal.isAdmin && !isMember(db, schema, normalizedId, principal.agentId)) {
    throw Fail.notFound('Project');
  }
  return project;
}

/**
 * `ConversationBranches.VisibleMessages`: a deleted branch hides its timeline, and a cleared
 * branch hides messages whose `message.created` event is not newer than the clear cutoff. Legacy
 * messages without a branch row stay visible.
 */
function visibleMessagesPredicate(schema) {
  if (!hasTable(schema, 'conversation_branches') || !hasColumn(schema, 'messages', 'branch_id')) {
    return '1 = 1';
  }
  const deleted = hasColumn(schema, 'conversation_branches', 'deleted_at')
    ? 'b.deleted_at IS NOT NULL'
    : '0';
  const cleared = hasColumn(schema, 'conversation_branches', 'history_cleared_after_seq')
    && hasTable(schema, 'events')
    ? `(b.history_cleared_after_seq > 0 AND NOT EXISTS (
        SELECT 1 FROM events e
        WHERE e.project_id = m.project_id
          AND e.entity_id = m.id
          AND e.type = 'message.created'
          AND e.seq > b.history_cleared_after_seq
      ))`
    : '0';
  return `NOT EXISTS (
    SELECT 1 FROM conversation_branches b
    WHERE b.branch_id = m.branch_id
      AND b.project_id = m.project_id
      AND (${deleted} OR ${cleared})
  )`;
}

function loadAuthorNames(db, schema, rows) {
  const agentNames = new Map();
  const agentIds = [...new Set(rows.map((row) => readGuid(row.author_agent_id)).filter((id) => id !== null))];
  if (agentIds.length > 0 && hasTable(schema, 'agents')) {
    const agentRows = db
      .prepare(`SELECT id, name FROM agents WHERE id IN (${sqlPlaceholders(agentIds.length)})`)
      .all(...agentIds);
    for (const row of agentRows) {
      const id = readGuid(row.id);
      if (id !== null) agentNames.set(id, row.name ?? '');
    }
  }

  const userCallNames = new Map();
  const userProjectIds = [...new Set(
    rows.filter((row) => readGuid(row.author_agent_id) === null)
      .map((row) => readGuid(row.project_id))
      .filter((id) => id !== null),
  )];
  if (userProjectIds.length > 0 && hasTable(schema, 'projects') && hasTable(schema, 'teams')) {
    const callNameRows = db
      .prepare(
        `SELECT p.id, t.user_call_name FROM projects p JOIN teams t ON p.team_id = t.id `
        + `WHERE p.id IN (${sqlPlaceholders(userProjectIds.length)})`,
      )
      .all(...userProjectIds);
    for (const row of callNameRows) {
      const id = readGuid(row.id);
      if (id !== null) userCallNames.set(id, row.user_call_name ?? null);
    }
  }

  return (row) => {
    const authorAgentId = readGuid(row.author_agent_id);
    if (authorAgentId !== null) return agentNames.get(authorAgentId) ?? null;
    const projectId = readGuid(row.project_id);
    return projectId !== null ? (userCallNames.get(projectId) ?? null) : null;
  };
}

function loadReplyStats(db, schema, rows) {
  const rootIds = rows
    .filter((row) => readGuid(row.parent_message_id) === null)
    .map((row) => readGuid(row.id))
    .filter((id) => id !== null);
  const stats = new Map();
  if (rootIds.length === 0) return stats;
  const replyRows = db
    .prepare(
      `SELECT m.parent_message_id, COUNT(*) AS reply_count, MAX(m.created_at) AS last_reply_at `
      + `FROM messages m WHERE m.parent_message_id IN (${sqlPlaceholders(rootIds.length)}) `
      + `AND ${visibleMessagesPredicate(schema)} GROUP BY m.parent_message_id`,
    )
    .all(...rootIds);
  for (const row of replyRows) {
    const rootId = readGuid(row.parent_message_id);
    if (rootId !== null) {
      stats.set(rootId, {
        count: readInt(row.reply_count, 0),
        lastReplyAt: readTimestamp(row.last_reply_at),
      });
    }
  }
  return stats;
}

function loadAttachments(db, schema, rows) {
  const byMessage = new Map();
  if (!hasTable(schema, 'message_attachments')) return byMessage;
  const messageIds = rows.map((row) => readGuid(row.id)).filter((id) => id !== null);
  if (messageIds.length === 0) return byMessage;
  const statement = db.prepare(
    `SELECT ${selectColumns(schema, 'message_attachments', ATTACHMENT_COLS)} FROM message_attachments `
    + `WHERE message_id IN (${sqlPlaceholders(messageIds.length)}) ORDER BY ordinal ASC`,
  );
  // C# `long` byte sizes can exceed Number.MAX_SAFE_INTEGER; node:sqlite otherwise throws
  // ERR_OUT_OF_RANGE while materializing the row. Read this statement's integers as BigInt and
  // convert small ones back in the view projection.
  statement.setReadBigInts?.(true);
  const attachmentRows = statement.all(...messageIds);
  for (const row of attachmentRows) {
    const messageId = readGuid(row.message_id);
    if (messageId === null) continue;
    const list = byMessage.get(messageId) ?? [];
    list.push(row);
    byMessage.set(messageId, list);
  }
  return byMessage;
}

function requesterStillCurrent(db, schema, interaction) {
  const projectId = readGuid(interaction.project_id);
  const agentId = readGuid(interaction.requester_agent_id);
  const membershipId = readGuid(interaction.membership_id);
  if (projectId === null || agentId === null || membershipId === null) return false;
  if (!hasTable(schema, 'project_members') || !hasTable(schema, 'agents')) return false;
  const member = db
    .prepare('SELECT membership_id FROM project_members WHERE project_id = ? AND agent_id = ? LIMIT 1')
    .get(projectId, agentId);
  if (!member || readGuid(member.membership_id) !== membershipId) return false;
  const agent = db.prepare('SELECT archived FROM agents WHERE id = ? LIMIT 1').get(agentId);
  return Boolean(agent) && readInt(agent.archived, 0) === 0;
}

function taskTerminal(db, schema, taskId) {
  if (taskId === null) return null;
  if (!hasTable(schema, 'tasks')) return true;
  const row = db.prepare('SELECT state FROM tasks WHERE id = ? LIMIT 1').get(taskId);
  return !row || isTerminalTaskState(row.state);
}

function runActive(db, schema, runId) {
  if (runId === null) return null;
  if (!hasTable(schema, 'runs')) return false;
  const row = db.prepare('SELECT execution_state FROM runs WHERE id = ? LIMIT 1').get(runId);
  return Boolean(row) && isActiveRunState(row.execution_state);
}

/**
 * `LoadHistoryCards`: only the desktop admin gets card state, only for top-level timeline reads.
 */
function loadHistoryCards(db, schema, projectId, rows, nowMs) {
  if (!hasTable(schema, 'interactions')) return {};
  const interactionIds = [...new Set(
    rows.filter((row) => row.kind === 'interaction' && readGuid(row.interaction_id) !== null)
      .map((row) => readGuid(row.interaction_id)),
  )];
  if (interactionIds.length === 0) return {};

  const cards = {};
  const cardRows = db
    .prepare(
      `SELECT ${selectColumns(schema, 'interactions', INTERACTION_COLS)} FROM interactions `
      + `WHERE project_id = ? AND id IN (${sqlPlaceholders(interactionIds.length)})`,
    )
    .all(projectId, ...interactionIds);
  for (const card of cardRows) {
    const messageId = readGuid(card.message_id);
    if (messageId === null) continue;
    const stale = resolveStaleReason({
      state: card.state,
      expiresAtMs: parseTimestampMs(card.expires_at),
      requesterCurrent: card.state === 'pending' ? requesterStillCurrent(db, schema, card) : true,
      taskTerminal: card.state === 'pending' ? taskTerminal(db, schema, readGuid(card.task_id)) : null,
      runActive: card.state === 'pending' ? runActive(db, schema, readGuid(card.run_id)) : null,
      nowMs,
    });
    cards[messageId] = toInteractionView(card, { stale, isAdmin: true });
  }
  return cards;
}

/**
 * Create the read-only message query service backed by `withRead`.
 *
 * @param {{
 *   storage: { withRead: Function },
 *   clock?: { utcNowMs?: () => number, nowMs?: () => number, utcNow?: () => string | Date },
 *   pageSize?: number,
 * }} config
 */
export function createMessageQueryService({ storage, clock = null, pageSize = DEFAULT_PAGE_SIZE } = {}) {
  if (!storage || typeof storage.withRead !== 'function') {
    throw new TypeError('MessageQueryService requires storage with withRead(fn, options).');
  }
  if (!Number.isInteger(pageSize) || pageSize < 1 || pageSize > MAX_PAGE_SIZE) {
    throw new RangeError(`pageSize must be an integer in 1..${MAX_PAGE_SIZE}.`);
  }

  return Object.freeze({
    /**
     * @param {string} projectId
     * @param {{
     *   before?: string | null,
     *   threadId?: string | null,
     *   principal?: object,
     *   signal?: AbortSignal,
     * }} [options]
     * @returns {Promise<{
     *   items: object[],
     *   nextCursor: string | null,
     *   clientMessageIds: Record<string, string>,
     *   historyCards: Record<string, object> | null,
     * }>}
     */
    async getMessages(projectId, {
      before = null,
      threadId = null,
      principal = undefined,
      signal = undefined,
    } = {}) {
      const current = requireValidPrincipal(principal);
      return storage.withRead((db) => {
        const schema = inspectMessageQuerySchema(db);
        const nowMs = resolveClockNowMs(clock);
        const project = loadProjectRow(db, schema, current, projectId);
        const projectKey = readGuid(project.id);
        const branchId = readGuid(project.active_branch_id);
        const empty = {
          items: [],
          nextCursor: null,
          clientMessageIds: {},
          historyCards: null,
        };
        if (branchId === null || branchId === EMPTY_GUID) return empty;

        let beforeAt = null;
        let beforeId = null;
        if (typeof before === 'string' && before.trim().length > 0) {
          const decoded = tryDecodeCursor(before);
          if (decoded === null) {
            throw new BusinessError(
              BUSINESS_ERROR_CODES.InvalidCursor,
              'before is not a valid message cursor.',
            );
          }
          if (decoded.branchId !== null && decoded.branchId !== branchId) {
            throw branchConflict(project, branchId);
          }
          beforeAt = decoded.utcTimestamp;
          beforeId = decoded.id;
        }

        const visible = visibleMessagesPredicate(schema);
        const hasBranchColumn = hasColumn(schema, 'messages', 'branch_id');
        let requestedThread = null;
        if (threadId !== null && threadId !== undefined) {
          requestedThread = tryParseGuid(threadId);
          if (requestedThread === null) {
            throw Fail.validation('thread_id is not a valid message identifier.', 'thread_id');
          }
        }

        if (requestedThread !== null) {
          const threadRow = db
            .prepare(
              `SELECT m.branch_id FROM messages m WHERE m.project_id = ? AND m.id = ? AND ${visible} LIMIT 1`,
            )
            .get(projectKey, requestedThread);
          const owner = threadRow
            ? (readGuid(threadRow.branch_id) ?? (hasBranchColumn ? EMPTY_GUID : null))
            : null;
          if (owner !== null && owner !== branchId) {
            throw branchConflict(project, branchId, 'The thread belongs to another branch.');
          }
        }

        const where = ['m.project_id = ?'];
        const params = [projectKey];
        if (hasBranchColumn) {
          where.push('m.branch_id = ?');
          params.push(branchId);
        }
        if (requestedThread === null) {
          where.push('m.parent_message_id IS NULL');
        } else {
          where.push('(m.id = ? OR m.parent_message_id = ?)');
          params.push(requestedThread, requestedThread);
        }
        where.push(visible);

        const baseSql = `SELECT ${selectColumns(schema, 'messages', MESSAGE_COLS, 'm')} FROM messages m WHERE ${where.join(' AND ')}`;
        let rows;
        if (beforeAt === null) {
          rows = db
            .prepare(`${baseSql} ORDER BY m.created_at DESC, m.id DESC LIMIT ?`)
            .all(...params, pageSize + 1);
        } else {
          const older = db
            .prepare(`${baseSql} AND m.created_at < ? ORDER BY m.created_at DESC, m.id DESC LIMIT ?`)
            .all(...params, beforeAt, pageSize + 1);
          const ties = db
            .prepare(`${baseSql} AND m.created_at = ?`)
            .all(...params, beforeAt)
            .filter((row) => {
              const rowId = readGuid(row.id);
              return rowId !== null && compareGuidD(rowId, beforeId) < 0;
            })
            .sort((left, right) => compareGuidD(readGuid(right.id), readGuid(left.id)));
          rows = older.concat(ties).sort(compareMessageDesc);
        }

        // C# merges same-millisecond ties first and only then applies Take(pageSize + 1);
        // truncating before the merge would return up to pageSize + ties rows on the next page.
        rows = rows.slice(0, pageSize + 1);
        const hasMore = rows.length > pageSize;
        if (hasMore) rows.pop();
        rows.reverse();

        const authorNameOf = loadAuthorNames(db, schema, rows);
        const replyStats = loadReplyStats(db, schema, rows);
        const attachments = loadAttachments(db, schema, rows);
        const historyCards = current.isAdmin && requestedThread === null
          ? loadHistoryCards(db, schema, projectKey, rows, nowMs)
          : null;
        const clientMessageIds = {};

        const items = rows.map((row) => {
          const messageId = readGuid(row.id);
          const reply = messageId !== null ? replyStats.get(messageId) : undefined;
          const clientMessageId = typeof row.client_message_id === 'string' && row.client_message_id.length > 0
            ? row.client_message_id
            : null;
          if (messageId !== null && clientMessageId !== null) {
            clientMessageIds[messageId] = clientMessageId;
          }
          return toMessageView(row, {
            authorName: authorNameOf(row),
            replyCount: reply?.count ?? 0,
            lastReplyAt: reply?.lastReplyAt ?? null,
            attachments: messageId !== null ? (attachments.get(messageId) ?? []) : [],
            hasBranchColumn,
          });
        });

        return {
          items,
          nextCursor: hasMore && rows.length > 0
            ? encodeCursor(rows[0].created_at, readGuid(rows[0].id), branchId)
            : null,
          clientMessageIds,
          historyCards,
        };
      }, { signal });
    },
  });
}

function compareMessageDesc(left, right) {
  const leftAt = readTimestamp(left.created_at);
  const rightAt = readTimestamp(right.created_at);
  if (leftAt !== rightAt) {
    if (leftAt === null) return 1;
    if (rightAt === null) return -1;
    return leftAt < rightAt ? 1 : -1;
  }
  return compareGuidD(readGuid(right.id), readGuid(left.id));
}

function branchConflict(project, branchId, message = 'The cursor belongs to another branch; read from the start.') {
  return new BusinessError(BUSINESS_ERROR_CODES.BranchConflict, message, {
    details: {
      active_branch_id: branchId,
      branch_revision: readInt(project.branch_revision, 0),
    },
  });
}
