/**
 * Read-only `QueryService.GetSnapshotAsync(Guid)` implementation executed inside
 * a single `storage.withRead` SQLite transaction and delegating runtime sections
 * (`active_runs`, `usage`, `active_receiver_turns`) to `./runtime/index.mjs` or
 * an injected `runtimeBuilder`.
 */
import fs from 'node:fs';
import os from 'node:os';

import { formatUtcTimestamp } from '../../contracts/json.mjs';
import {
  TEAM_COLS,
  buildMembersForProject,
  countActiveTaskConversations,
  loadProjectRow,
  loadVisibleTaskProjects,
  requireValidPrincipal,
  resolveClockNowMs,
} from '../projects/index.mjs';
import {
  EMPTY_GUID,
  exactInteger,
  hasColumn,
  hasTable,
  inspectSnapshotSchema,
  readGuid,
  readInt,
  readTimestamp,
  selectColumns,
  sqlPlaceholders,
} from './schema.mjs';
import {
  toMessageView,
  toProjectSnapshotView,
  toProjectView,
  toTaskSummaryView,
} from './views.mjs';

const RECENT_MESSAGES_LIMIT = 50;
const ID_CHUNK_SIZE = 500;
const RUNTIME_ENTRY_URL = new URL('./runtime/index.mjs', import.meta.url);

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

const TASK_COLS = [
  ['id', 'NULL'],
  ['project_id', 'NULL'],
  ['parent_task_id', 'NULL'],
  ['root_task_id', 'NULL'],
  ['title', "''"],
  ['description', 'NULL'],
  ['archived_at', 'NULL'],
  ['owner_agent_id', 'NULL'],
  ['state', "'pending'"],
  ['version', '1'],
  ['blocking_reason', 'NULL'],
  ['current_artifact_id', 'NULL'],
  ['created_at', 'NULL'],
];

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

function loadProjectView(db, schema, principal, projectRow, visibleTaskProjects, nowMs) {
  const projectId = readGuid(projectRow.id);
  const teamId = readGuid(projectRow.team_id);

  let userCallName = null;
  if (teamId !== null && hasTable(schema, 'teams')) {
    const teamRow = db
      .prepare(`SELECT ${selectColumns(schema, 'teams', TEAM_COLS)} FROM teams WHERE id = ? LIMIT 1`)
      .get(teamId);
    userCallName = teamRow?.user_call_name ?? null;
  }

  let messageCount = 0;
  if (hasTable(schema, 'messages')) {
    const row = db
      .prepare('SELECT COUNT(*) AS cnt FROM messages WHERE project_id = ?')
      .get(projectId);
    messageCount = readInt(row?.cnt, 0);
  }

  let activeBranchOrdinal = null;
  const activeBranchId = readGuid(projectRow.active_branch_id);
  if (activeBranchId !== null && hasTable(schema, 'conversation_branches')) {
    const branchRow = db
      .prepare('SELECT ordinal FROM conversation_branches WHERE branch_id = ? LIMIT 1')
      .get(activeBranchId);
    if (branchRow) {
      activeBranchOrdinal = readInt(branchRow.ordinal, 0);
    }
  }

  return toProjectView(projectRow, {
    userCallName,
    messageCount,
    activeTaskConversationCount: countActiveTaskConversations(
      db,
      schema,
      principal,
      projectId,
      nowMs,
      visibleTaskProjects,
    ),
    isAdmin: principal.isAdmin,
    activeBranchOrdinal,
  });
}

function loadRecentMessages(db, schema, projectRow) {
  if (!hasTable(schema, 'messages')) return [];
  const projectId = readGuid(projectRow.id);
  const activeBranchId = readGuid(projectRow.active_branch_id);
  const hasBranchColumn = hasColumn(schema, 'messages', 'branch_id');
  if (activeBranchId === null || (activeBranchId === EMPTY_GUID && !hasBranchColumn)) {
    return [];
  }

  const visible = visibleMessagesPredicate(schema);
  const where = ['m.project_id = ?'];
  const params = [projectId];
  if (hasBranchColumn) {
    where.push('m.branch_id = ?');
    params.push(activeBranchId);
  }
  where.push('m.parent_message_id IS NULL', visible);

  const rows = db
    .prepare(
      `SELECT ${selectColumns(schema, 'messages', MESSAGE_COLS, 'm')} FROM messages m `
      + `WHERE ${where.join(' AND ')} ORDER BY m.created_at DESC, m.id DESC LIMIT ?`,
    )
    .all(...params, RECENT_MESSAGES_LIMIT);
  if (rows.length === 0) return [];
  rows.reverse();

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
  if (rows.some((row) => readGuid(row.author_agent_id) === null) && hasTable(schema, 'projects') && hasTable(schema, 'teams')) {
    const callRow = db
      .prepare('SELECT t.user_call_name FROM projects p JOIN teams t ON p.team_id = t.id WHERE p.id = ? LIMIT 1')
      .get(projectId);
    userCallNames.set(projectId, callRow?.user_call_name ?? null);
  }

  const rootIds = rows.map((row) => readGuid(row.id)).filter((id) => id !== null);
  const replyStats = new Map();
  if (rootIds.length > 0) {
    const replyRows = db
      .prepare(
        `SELECT m.parent_message_id, COUNT(*) AS reply_count, MAX(m.created_at) AS last_reply_at `
        + `FROM messages m WHERE m.parent_message_id IN (${sqlPlaceholders(rootIds.length)}) `
        + `AND ${visible} GROUP BY m.parent_message_id`,
      )
      .all(...rootIds);
    for (const row of replyRows) {
      const rootId = readGuid(row.parent_message_id);
      if (rootId !== null) {
        replyStats.set(rootId, {
          count: readInt(row.reply_count, 0),
          lastReplyAt: readTimestamp(row.last_reply_at),
        });
      }
    }
  }

  const attachments = new Map();
  if (rootIds.length > 0 && hasTable(schema, 'message_attachments')) {
    const statement = db.prepare(
      `SELECT ${selectColumns(schema, 'message_attachments', ATTACHMENT_COLS)} FROM message_attachments `
      + `WHERE message_id IN (${sqlPlaceholders(rootIds.length)}) ORDER BY ordinal ASC`,
    );
    statement.setReadBigInts?.(true);
    for (const row of statement.all(...rootIds)) {
      const msgId = readGuid(row.message_id);
      if (msgId === null) continue;
      let list = attachments.get(msgId);
      if (list === undefined) {
        list = [];
        attachments.set(msgId, list);
      }
      list.push(row);
    }
  }

  return rows.map((row) => {
    const messageId = readGuid(row.id);
    const authorAgentId = readGuid(row.author_agent_id);
    const authorName = authorAgentId !== null
      ? (agentNames.get(authorAgentId) ?? null)
      : (userCallNames.get(projectId) ?? null);
    const reply = messageId !== null ? replyStats.get(messageId) : undefined;
    return toMessageView(row, {
      authorName,
      replyCount: reply?.count ?? 0,
      lastReplyAt: reply?.lastReplyAt ?? null,
      attachments: messageId !== null ? (attachments.get(messageId) ?? []) : [],
      hasBranchColumn,
    });
  });
}

function loadTaskSummaries(db, schema, projectId, visibleTaskProjects) {
  if (!hasTable(schema, 'tasks')) return [];

  const taskSelect = selectColumns(schema, 'tasks', TASK_COLS);
  const childScopeIds = [...visibleTaskProjects.keys()].filter((id) => id !== projectId);
  let rows;
  if (childScopeIds.length === 0) {
    rows = db
      .prepare(`SELECT ${taskSelect} FROM tasks WHERE project_id = ? ORDER BY created_at ASC, id ASC`)
      .all(projectId);
  } else if (childScopeIds.length <= ID_CHUNK_SIZE) {
    rows = db
      .prepare(
        `SELECT ${taskSelect} FROM tasks `
        + `WHERE project_id = ? OR (project_id IN (${sqlPlaceholders(childScopeIds.length)}) AND parent_task_id IS NULL) `
        + 'ORDER BY created_at ASC, id ASC',
      )
      .all(projectId, ...childScopeIds);
  } else {
    rows = db.prepare(`SELECT ${taskSelect} FROM tasks WHERE project_id = ?`).all(projectId);
    for (let i = 0; i < childScopeIds.length; i += ID_CHUNK_SIZE) {
      const chunk = childScopeIds.slice(i, i + ID_CHUNK_SIZE);
      rows.push(
        ...db
          .prepare(`SELECT ${taskSelect} FROM tasks WHERE project_id IN (${sqlPlaceholders(chunk.length)}) AND parent_task_id IS NULL`)
          .all(...chunk),
      );
    }
    rows.sort((left, right) => {
      const leftAt = left.created_at ?? '';
      const rightAt = right.created_at ?? '';
      if (leftAt !== rightAt) return leftAt < rightAt ? -1 : 1;
      const leftId = left.id ?? '';
      const rightId = right.id ?? '';
      return leftId < rightId ? -1 : leftId > rightId ? 1 : 0;
    });
  }

  if (rows.length === 0) return [];

  const ownerNames = new Map();
  const ownerIds = [...new Set(rows.map((row) => readGuid(row.owner_agent_id)).filter((id) => id !== null))];
  if (ownerIds.length > 0 && hasTable(schema, 'agents')) {
    for (let i = 0; i < ownerIds.length; i += ID_CHUNK_SIZE) {
      const chunk = ownerIds.slice(i, i + ID_CHUNK_SIZE);
      const agentRows = db
        .prepare(`SELECT id, name FROM agents WHERE id IN (${sqlPlaceholders(chunk.length)})`)
        .all(...chunk);
      for (const agent of agentRows) {
        const aid = readGuid(agent.id);
        if (aid !== null) ownerNames.set(aid, agent.name ?? '');
      }
    }
  }

  return rows.map((row) => {
    const ownerAgentId = readGuid(row.owner_agent_id);
    const taskProjectId = readGuid(row.project_id);
    return toTaskSummaryView(row, {
      ownerName: ownerAgentId !== null ? (ownerNames.get(ownerAgentId) ?? null) : null,
      taskProject: taskProjectId !== null ? (visibleTaskProjects.get(taskProjectId) ?? null) : null,
    });
  });
}

function loadEventCursor(db, schema, projectId) {
  if (!hasTable(schema, 'events')) return 0;
  const stmt = db.prepare('SELECT MAX(seq) AS max_seq FROM events WHERE project_id = ?');
  stmt.setReadBigInts?.(true);
  const row = stmt.get(projectId);
  return exactInteger(row?.max_seq ?? 0);
}

/**
 * Create the read-only `queries/GetSnapshotAsync(Guid)` service backed by `withRead`.
 *
 * @param {{
 *   storage: { withRead: Function },
 *   clock?: { utcNowMs?: () => number, nowMs?: () => number, utcNow?: () => string | Date } | null,
 *   options?: { telemetryStaleSeconds?: number, telemetryUnavailableSeconds?: number },
 *   telemetry?: { telemetryStaleSeconds?: number, telemetryUnavailableSeconds?: number } | null,
 *   principalAccessor?: { current: object | null } | null,
 *   platform?: string,
 *   hostName?: string,
 *   pathExists?: (p: string) => boolean,
 *   localDirectoryMissing?: ((db: unknown, projectRow: object) => boolean) | null,
 *   runtimeBuilder?: ((db: unknown, context: object) => {
 *     active_runs?: unknown[],
 *     usage?: object,
 *     active_receiver_turns?: unknown[],
 *   } | Promise<{
 *     active_runs?: unknown[],
 *     usage?: object,
 *     active_receiver_turns?: unknown[],
 *   }>) | null,
 * }} config
 */
export function createSnapshotQueryService({
  storage,
  clock = null,
  options = {},
  telemetry = undefined,
  principalAccessor = null,
  platform = process.platform,
  hostName = os.hostname(),
  pathExists = (p) => fs.existsSync(p),
  localDirectoryMissing = null,
  runtimeBuilder = null,
  runtimeModuleUrl = RUNTIME_ENTRY_URL,
} = {}) {
  if (!storage || typeof storage.withRead !== 'function') {
    throw new TypeError('SnapshotQueryService requires storage with withRead(fn, options).');
  }
  if (runtimeBuilder !== null && runtimeBuilder !== undefined && typeof runtimeBuilder !== 'function') {
    throw new TypeError('runtimeBuilder must be a function or null.');
  }

  const telemetryOptions = telemetry ?? options ?? {};
  const env = Object.freeze({ platform, hostName, pathExists, localDirectoryMissing });
  let cachedRuntimeBuilder = null;

  async function resolveRuntimeBuilder() {
    if (typeof runtimeBuilder === 'function') return runtimeBuilder;
    if (cachedRuntimeBuilder !== null) return cachedRuntimeBuilder;

    const targetUrl = runtimeModuleUrl instanceof URL
      ? runtimeModuleUrl
      : new URL(String(runtimeModuleUrl), import.meta.url);
    if (!fs.existsSync(targetUrl)) {
      throw new Error(`Snapshot runtime module is missing at ${targetUrl.pathname}.`);
    }
    const mod = await import(targetUrl.href);
    if (typeof mod?.buildSnapshotRuntime !== 'function') {
      throw new TypeError(`Snapshot runtime module ${targetUrl.pathname} must export buildSnapshotRuntime.`);
    }
    cachedRuntimeBuilder = mod.buildSnapshotRuntime;
    return cachedRuntimeBuilder;
  }

  return Object.freeze({
    /**
     * Read `ProjectSnapshotView` inside a single SQLite read transaction.
     *
     * @param {string} projectId
     * @param {{ principal?: unknown, signal?: AbortSignal }} [callOptions]
     * @returns {Promise<Record<string, unknown>>}
     */
    async getSnapshot(projectId, { principal = undefined, signal = undefined } = {}) {
      const current = requireValidPrincipal(principal, principalAccessor);
      const activeRuntimeBuilder = await resolveRuntimeBuilder();

      return storage.withRead(async (db) => {
        const schema = inspectSnapshotSchema(db);
        const nowMs = resolveClockNowMs(clock);
        const projectRow = loadProjectRow(db, schema, current, projectId);
        const projectKey = readGuid(projectRow.id);

        const visibleTaskProjects = loadVisibleTaskProjects(db, schema, current, projectKey);
        const project = loadProjectView(db, schema, current, projectRow, visibleTaskProjects, nowMs);
        const { members } = buildMembersForProject(db, schema, current, projectRow, nowMs, env);
        const tasks = loadTaskSummaries(db, schema, projectKey, visibleTaskProjects);
        const recentMessages = loadRecentMessages(db, schema, projectRow);
        const eventCursor = loadEventCursor(db, schema, projectKey);

        const normalizedProject = {
          ...projectRow,
          id: projectKey,
          team_id: readGuid(projectRow.team_id),
          direct_agent_id: readGuid(projectRow.direct_agent_id),
          group_project_id: readGuid(projectRow.group_project_id),
          root_task_id: readGuid(projectRow.root_task_id),
          active_branch_id: readGuid(projectRow.active_branch_id),
        };
        const runtime = await activeRuntimeBuilder(db, {
          project: normalizedProject,
          nowMs,
          principal: current,
          telemetry: telemetryOptions,
          env,
        });
        if (
          runtime === null
          || typeof runtime !== 'object'
          || !Array.isArray(runtime.active_runs)
          || runtime.usage === null
          || typeof runtime.usage !== 'object'
          || !Array.isArray(runtime.active_receiver_turns)
        ) {
          throw new TypeError('Snapshot runtime must return { active_runs, usage, active_receiver_turns }.');
        }

        return toProjectSnapshotView({
          activeReceiverTurns: runtime.active_receiver_turns,
          project,
          members,
          recentMessages,
          tasks,
          activeRuns: runtime.active_runs,
          usage: runtime.usage,
          eventCursor,
          generatedAt: formatUtcTimestamp(nowMs),
        });
      }, { signal });
    },
  });
}
