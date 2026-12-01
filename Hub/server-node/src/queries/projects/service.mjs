/**
 * Read-only query service for teams, projects (live, archived, DM, task scopes),
 * project/branch members, and member execution status, backed by `withRead`.
 */
import fs from 'node:fs';
import os from 'node:os';

import { BUSINESS_ERROR_CODES, BusinessError, Fail } from '../../contracts/errors.mjs';
import {
  compareOrdinal,
  compareTimestampsAsc,
  EMPTY_GUID,
  guidToN,
  hasColumn,
  hasTable,
  inspectProjectQuerySchema,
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
  tryParseGuid,
} from './schema.mjs';
import {
  computeRuntimeSessionKey,
  hasCurrentRouteBinding,
  isRouteSessionOpen,
  isValidReceiverReportState,
  resolveActiveTurn,
  resolveRouteBaseBranchId,
  toHistoricalRuntimeView,
  toLifetimeCostView,
  toMemberStatusView,
  toMemberView,
  toProjectView,
  toQuotaView,
  toReceiverStatusView,
  toTeamView,
  toTurnStopView,
  toWorkspaceView,
} from './views.mjs';

export const TEAM_COLS = [
  ['id', 'NULL'],
  ['name', "''"],
  ['created_at', 'NULL'],
  ['user_call_name', 'NULL'],
];

export const PROJECT_COLS = [
  ['id', 'NULL'],
  ['team_id', 'NULL'],
  ['name', "''"],
  ['conversation_kind', "'group'"],
  ['direct_agent_id', 'NULL'],
  ['group_project_id', 'NULL'],
  ['root_task_id', 'NULL'],
  ['task_description', 'NULL'],
  ['task_history', 'NULL'],
  ['task_directory_unavailable', '0'],
  ['task_archived_at', 'NULL'],
  ['repository', 'NULL'],
  ['default_branch', 'NULL'],
  ['avatar_ref', 'NULL'],
  ['dispatch_paused', '0'],
  ['notify_unmentioned_members', '0'],
  ['idle_close_minutes', '30'],
  ['execution_approval', "'not_required'"],
  ['review_policy', "'flexible'"],
  ['allow_harness_acceptance_requests', '1'],
  ['switch_harness_on_branch_view', '0'],
  ['receivers_locked', '0'],
  ['version', '1'],
  ['created_at', 'NULL'],
  ['pinned_at', 'NULL'],
  ['hidden_at', 'NULL'],
  ['archived_at', 'NULL'],
  ['active_branch_id', 'NULL'],
  ['branch_revision', '0'],
];

const MEMBER_COLS = [
  ['project_id', 'NULL'],
  ['agent_id', 'NULL'],
  ['joined_at', 'NULL'],
  ['added_by_principal_id', 'NULL'],
  ['membership_id', `'${EMPTY_GUID}'`],
  ['participation_connector_id', 'NULL'],
  ['history_after_event_seq', '0'],
  ['requested_workspace', 'NULL'],
  ['initial_receiver_workspace', 'NULL'],
  ['session_workspace_override', 'NULL'],
  ['permission_mode', 'NULL'],
  ['permission_revision', '0'],
  ['receiver_routing_automatic', '0'],
  ['receiver_routing_revision', '0'],
  ['scope_branch_id', 'NULL'],
  ['session_branch_id', 'NULL'],
  ['session_generation', '0'],
  ['session_request_id', 'NULL'],
  ['session_mode', 'NULL'],
  ['session_activity_at', 'NULL'],
  ['session_closed_at', 'NULL'],
  ['session_close_reason', 'NULL'],
  ['workspace_receipt_json', 'NULL'],
  ['extension_selection_json', 'NULL'],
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

const REPORT_COLS = [
  ['id', 'NULL'],
  ['project_id', 'NULL'],
  ['agent_id', 'NULL'],
  ['membership_id', `'${EMPTY_GUID}'`],
  ['connector_id', 'NULL'],
  ['installation_id', 'NULL'],
  ['receiver_instance_id', 'NULL'],
  ['instance_started_at', 'NULL'],
  ['reported_at', 'NULL'],
  ['expires_at', 'NULL'],
  ['stopped_at', 'NULL'],
  ['session', "'none'"],
  ['activity', "'idle'"],
  ['state_json', 'NULL'],
  ['runtime_json', 'NULL'],
];

const LEASE_COLS = [
  ['connector_id', 'NULL'],
  ['receiver_instance_id', 'NULL'],
  ['lease_expires_at', 'NULL'],
];

const TURN_STOP_COLS = [
  ['id', '0'],
  ['request_id', 'NULL'],
  ['project_id', 'NULL'],
  ['membership_id', `'${EMPTY_GUID}'`],
  ['connector_id', 'NULL'],
  ['receiver_instance_id', 'NULL'],
  ['generation', '0'],
  ['execution_id', 'NULL'],
  ['action_id', 'NULL'],
  ['state', "'requested'"],
  ['requested_at', 'NULL'],
  ['completed_at', 'NULL'],
  ['error_code', 'NULL'],
  ['branch_id', 'NULL'],
];

export function resolveClockNowMs(clock) {
  if (!clock) return Date.now();
  if (typeof clock.utcNowMs === 'function') return clock.utcNowMs();
  if (typeof clock.nowMs === 'function') return clock.nowMs();
  if (typeof clock.utcNow === 'function') {
    const ms = parseTimestampMs(clock.utcNow());
    if (ms !== null) return ms;
  }
  return Date.now();
}

export function requireValidPrincipal(explicitPrincipal, principalAccessor) {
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

export function requireGuidInput(value, entityName) {
  const normalized = tryParseGuid(value);
  if (!normalized || normalized === EMPTY_GUID) {
    throw Fail.notFound(entityName);
  }
  return normalized;
}

function loadTeamsMap(db, schema) {
  if (!hasTable(schema, 'teams')) return [];
  return db
    .prepare(`SELECT ${selectColumns(schema, 'teams', TEAM_COLS)} FROM teams ORDER BY created_at ASC`)
    .all();
}

function loadUserCallNamesMap(db, schema) {
  const map = new Map();
  for (const team of loadTeamsMap(db, schema)) {
    const id = readGuid(team.id);
    if (id) map.set(id, team.user_call_name ?? null);
  }
  return map;
}

function loadMessageCountsByProject(db, schema, projectIds) {
  const counts = new Map();
  if (projectIds.length === 0 || !hasTable(schema, 'messages')) return counts;
  const rows = db
    .prepare(`SELECT project_id, COUNT(*) AS cnt FROM messages WHERE project_id IN (${sqlPlaceholders(projectIds.length)}) GROUP BY project_id`)
    .all(...projectIds);
  for (const row of rows) {
    const id = readGuid(row.project_id);
    if (id) counts.set(id, readInt(row.cnt, 0));
  }
  return counts;
}

function loadActiveBranchOrdinals(db, schema, branchIds) {
  const ordinals = new Map();
  if (branchIds.length === 0 || !hasTable(schema, 'conversation_branches')) return ordinals;
  const rows = db
    .prepare(`SELECT branch_id, ordinal FROM conversation_branches WHERE branch_id IN (${sqlPlaceholders(branchIds.length)})`)
    .all(...branchIds);
  for (const row of rows) {
    const id = readGuid(row.branch_id);
    if (id) ordinals.set(id, readInt(row.ordinal, 0));
  }
  return ordinals;
}

function loadAgentMapByIds(db, schema, agentIds, teamId = null) {
  const map = new Map();
  if (agentIds.length === 0 || !hasTable(schema, 'agents')) return map;
  const whereTeam = teamId !== null ? ' AND team_id = ?' : '';
  const params = teamId !== null ? [...agentIds, teamId] : agentIds;
  const rows = db
    .prepare(`SELECT ${selectColumns(schema, 'agents', AGENT_COLS)} FROM agents WHERE id IN (${sqlPlaceholders(agentIds.length)})${whereTeam}`)
    .all(...params);
  for (const row of rows) {
    const id = readGuid(row.id);
    if (id) map.set(id, row);
  }
  return map;
}

function isActiveMemberInDb(db, schema, projectId, agentId) {
  if (!agentId || !hasTable(schema, 'project_members') || !hasTable(schema, 'agents')) return false;
  const member = db
    .prepare('SELECT agent_id FROM project_members WHERE project_id = ? AND agent_id = ? LIMIT 1')
    .get(projectId, agentId);
  if (!member) return false;
  const agent = db.prepare('SELECT archived FROM agents WHERE id = ? LIMIT 1').get(agentId);
  return Boolean(agent) && !readBool(agent.archived, false);
}

function isMemberInDb(db, schema, projectId, agentId) {
  if (!agentId || !hasTable(schema, 'project_members')) return false;
  const row = db
    .prepare('SELECT 1 AS found FROM project_members WHERE project_id = ? AND agent_id = ? LIMIT 1')
    .get(projectId, agentId);
  return Boolean(row);
}

/**
 * Authorize and load a live (non-archived) project row matching `QueryService.LoadProject`.
 */
export function loadProjectRow(db, schema, principal, projectId) {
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
    const archSelect = hasColumn(schema, 'projects', 'archived_at') ? 'archived_at' : 'NULL AS archived_at';
    const parentGroup = groupId
      ? db.prepare(`SELECT id, ${archSelect} FROM projects WHERE id = ? LIMIT 1`).get(groupId)
      : null;
    if (!parentGroup || readTimestamp(parentGroup.archived_at) !== null) {
      throw Fail.notFound('Project');
    }
    if (!principal.isAdmin && !isActiveMemberInDb(db, schema, groupId, principal.agentId)) {
      throw Fail.notFound('Project');
    }
  }

  if (!principal.isAdmin && !isMemberInDb(db, schema, normalizedId, principal.agentId)) {
    throw Fail.notFound('Project');
  }

  return project;
}

/**
 * Resolve visible projects for task scoping and active delegation counts
 * matching `QueryService.TaskConversations.VisibleTaskProjects`.
 */
export function loadVisibleTaskProjects(db, schema, principal, projectId) {
  const visibleMap = new Map();
  if (!hasTable(schema, 'projects')) return visibleMap;

  const hasGroupCol = hasColumn(schema, 'projects', 'group_project_id');
  const hasArchCol = hasColumn(schema, 'projects', 'archived_at');
  const whereScope = hasGroupCol ? '(id = ? OR group_project_id = ?)' : 'id = ?';
  const scopeParams = hasGroupCol ? [projectId, projectId] : [projectId];
  const archClause = hasArchCol ? ' AND archived_at IS NULL' : '';
  const candidateProjects = db
    .prepare(`SELECT ${selectColumns(schema, 'projects', PROJECT_COLS)} FROM projects WHERE ${whereScope}${archClause}`)
    .all(...scopeParams);

  for (const proj of candidateProjects) {
    const pid = readGuid(proj.id);
    if (!pid) continue;
    if (!principal.isAdmin) {
      if (!principal.agentId || !principal.canAccess(pid)) continue;
      if (!isActiveMemberInDb(db, schema, pid, principal.agentId)) continue;
      if (proj.conversation_kind === 'task') {
        const gid = readGuid(proj.group_project_id);
        if (!gid || !isActiveMemberInDb(db, schema, gid, principal.agentId)) continue;
      }
    }
    visibleMap.set(pid, proj);
  }
  return visibleMap;
}

/**
 * Count distinct active task delegations (`ActiveTaskConversationCount`) for one project
 * matching `QueryService.TaskConversations.CountActiveTaskConversations`.
 */
export function countActiveTaskConversations(db, schema, principal, projectId, nowMs, preloadedVisibleProjects = null) {
  if (!hasTable(schema, 'tasks')) return 0;

  const visibleProjectsMap = preloadedVisibleProjects ?? loadVisibleTaskProjects(db, schema, principal, projectId);
  const activeTaskProjects = [...visibleProjectsMap.values()].filter((proj) => readTimestamp(proj.task_archived_at) === null);
  const activeProjectIds = activeTaskProjects.map((proj) => readGuid(proj.id)).filter((id) => id !== null);
  if (activeProjectIds.length === 0) return 0;

  const taskRows = db
    .prepare(
      `SELECT id, project_id, parent_task_id, root_task_id, state, ${hasColumn(schema, 'tasks', 'archived_at') ? 'archived_at' : 'NULL AS archived_at'} `
      + `FROM tasks WHERE project_id IN (${sqlPlaceholders(activeProjectIds.length)})`,
    )
    .all(...activeProjectIds);

  const nonTerminalRootIds = new Set();
  const rootByTaskId = new Map();
  for (const task of taskRows) {
    const id = readGuid(task.id);
    const rootId = readGuid(task.root_task_id);
    if (!id || !rootId) continue;
    rootByTaskId.set(id, { rootId, projectId: readGuid(task.project_id) });
    if (
      readGuid(task.parent_task_id) === null
      && readTimestamp(task.archived_at) === null
      && !isTerminalTaskState(task.state)
    ) {
      nonTerminalRootIds.add(id);
    }
  }
  if (nonTerminalRootIds.size === 0) return 0;

  const executingRootIds = new Set();
  if (hasTable(schema, 'runs')) {
    const taskIds = [...rootByTaskId.keys()];
    if (taskIds.length > 0) {
      const runRows = db
        .prepare(`SELECT task_id, execution_state FROM runs WHERE task_id IN (${sqlPlaceholders(taskIds.length)})`)
        .all(...taskIds);
      for (const run of runRows) {
        if (String(run.execution_state ?? '').trim().toLowerCase() !== 'running') continue;
        const info = rootByTaskId.get(readGuid(run.task_id));
        if (info && nonTerminalRootIds.has(info.rootId)) {
          executingRootIds.add(info.rootId);
        }
      }
    }
  }

  const eligibleScopes = activeTaskProjects.filter((proj) => {
    if (proj.conversation_kind !== 'task') return false;
    const rootId = readGuid(proj.root_task_id);
    return rootId !== null && nonTerminalRootIds.has(rootId);
  });
  if (eligibleScopes.length === 0 || !hasTable(schema, 'receiver_reports') || !hasTable(schema, 'project_members')) {
    return executingRootIds.size;
  }

  const scopeRootByProject = new Map();
  for (const scope of eligibleScopes) {
    const sid = readGuid(scope.id);
    const rid = readGuid(scope.root_task_id);
    if (sid && rid) scopeRootByProject.set(sid, rid);
  }
  const scopeIds = [...scopeRootByProject.keys()];
  const stoppedClause = hasColumn(schema, 'receiver_reports', 'stopped_at') ? ' AND stopped_at IS NULL' : '';
  const reportRows = db
    .prepare(
      `SELECT ${selectColumns(schema, 'receiver_reports', REPORT_COLS)} FROM receiver_reports `
      + `WHERE project_id IN (${sqlPlaceholders(scopeIds.length)})${stoppedClause} AND activity = 'responding'`,
    )
    .all(...scopeIds);
  if (reportRows.length === 0) return executingRootIds.size;

  const memberRows = db
    .prepare(`SELECT ${selectColumns(schema, 'project_members', MEMBER_COLS)} FROM project_members WHERE project_id IN (${sqlPlaceholders(scopeIds.length)})`)
    .all(...scopeIds);
  const memberByKey = new Map();
  for (const row of memberRows) {
    const pid = readGuid(row.project_id);
    const mid = readGuid(row.membership_id, EMPTY_GUID);
    memberByKey.set(`${pid}:${mid}`, row);
  }

  const connectorIds = [...new Set(reportRows.map((r) => readGuid(r.connector_id)).filter((id) => id !== null))];
  const leases = loadLeasesByConnector(db, schema, connectorIds);

  for (const report of reportRows) {
    const pid = readGuid(report.project_id);
    const mid = readGuid(report.membership_id, EMPTY_GUID);
    const member = memberByKey.get(`${pid}:${mid}`);
    if (!member) continue;
    const cid = readGuid(report.connector_id);
    const active = resolveActiveTurn(member, report, cid ? leases.get(cid) : null, safeParseJson(report.state_json), nowMs);
    if (!active) continue;
    const stop = loadLatestTurnStop(db, schema, member, readGuid(report.receiver_instance_id), active.execution_id);
    if (stop && (stop.state === 'interrupted' || stop.state === 'already_finished') && stop.action_id === active.action_id) {
      continue;
    }
    const rootId = scopeRootByProject.get(pid);
    if (rootId) executingRootIds.add(rootId);
  }

  return executingRootIds.size;
}

function loadLeasesByConnector(db, schema, connectorIds) {
  const leases = new Map();
  if (connectorIds.length === 0 || !hasTable(schema, 'receiver_leases')) return leases;
  const rows = db
    .prepare(`SELECT ${selectColumns(schema, 'receiver_leases', LEASE_COLS)} FROM receiver_leases WHERE connector_id IN (${sqlPlaceholders(connectorIds.length)})`)
    .all(...connectorIds);
  for (const row of rows) {
    const cid = readGuid(row.connector_id);
    if (cid) leases.set(cid, row);
  }
  return leases;
}

function loadLatestTurnStop(db, schema, memberRow, receiverInstanceId, executionId = null) {
  if (!hasTable(schema, 'receiver_turn_stops')) return null;
  const projectId = readGuid(memberRow.project_id);
  const membershipId = readGuid(memberRow.membership_id, EMPTY_GUID);
  const connectorId = readGuid(memberRow.participation_connector_id);
  const generation = readInt(memberRow.session_generation, 0);
  if (!projectId || !connectorId || !receiverInstanceId) return null;

  const hasBranch = hasColumn(schema, 'receiver_turn_stops', 'branch_id');
  const execClause = executionId ? ' AND execution_id = ?' : '';
  const branchClause = hasBranch ? ' AND branch_id IS NULL' : '';
  const params = executionId
    ? [projectId, membershipId, connectorId, receiverInstanceId, generation, executionId]
    : [projectId, membershipId, connectorId, receiverInstanceId, generation];

  return db
    .prepare(
      `SELECT ${selectColumns(schema, 'receiver_turn_stops', TURN_STOP_COLS)} FROM receiver_turn_stops `
      + `WHERE project_id = ? AND membership_id = ? AND connector_id = ? AND receiver_instance_id = ? AND generation = ?${branchClause}${execClause} `
      + 'ORDER BY id DESC LIMIT 1',
    )
    .get(...params) ?? null;
}

function checkLocalDirectoryMissing(db, schema, projectRow, env) {
  if (typeof env.localDirectoryMissing === 'function') {
    return env.localDirectoryMissing(db, projectRow);
  }
  const repository = projectRow.repository;
  if (typeof repository !== 'string' || repository.length <= 2) return false;
  if (env.platform !== 'win32') return false;
  const isWinPath = (/^[A-Za-z]:[\\/]/.test(repository)) || repository.startsWith('\\\\');
  if (!isWinPath) return false;

  const memberRows = db
    .prepare(`SELECT ${selectColumns(schema, 'project_members', MEMBER_COLS)} FROM project_members WHERE project_id = ?`)
    .all(readGuid(projectRow.id));

  const isLocalWindows = (receiptJson) => {
    const receipt = safeParseJson(receiptJson);
    return receipt
      && receipt.state === 'ready'
      && receipt.path_kind === 'windows'
      && typeof receipt.host_name === 'string'
      && receipt.host_name.toLowerCase() === env.hostName.toLowerCase();
  };

  let provenLocal = memberRows.some((row) => isLocalWindows(row.workspace_receipt_json));
  const groupProjectId = readGuid(projectRow.group_project_id);
  if (!provenLocal && groupProjectId) {
    const parentRows = db
      .prepare(`SELECT ${selectColumns(schema, 'project_members', MEMBER_COLS)} FROM project_members WHERE project_id = ?`)
      .all(groupProjectId);
    provenLocal = memberRows.some((route) => parentRows.some((parent) => (
      readGuid(parent.agent_id) === readGuid(route.agent_id)
      && readGuid(parent.participation_connector_id) === readGuid(route.participation_connector_id)
      && isLocalWindows(parent.workspace_receipt_json)
    )));
  }
  if (!provenLocal) return false;
  return !env.pathExists(repository);
}

function findExistingResumeMessage(db, schema, stopRow) {
  if (!hasTable(schema, 'messages')) return null;
  const requestIdN = guidToN(stopRow.request_id);
  if (!requestIdN) return null;
  const hasClientMessageId = hasColumn(schema, 'messages', 'client_message_id');
  if (!hasClientMessageId) return null;
  const key = `resume-stop:${requestIdN}`;
  const row = db
    .prepare(
      'SELECT id FROM messages WHERE project_id = ? AND author_agent_id IS NULL AND client_message_id = ? ORDER BY created_at ASC LIMIT 1',
    )
    .get(readGuid(stopRow.project_id), key);
  return row ? readGuid(row.id) : null;
}

function sourceEventInBranch(db, schema, projectId, eventId, branchId, isBase) {
  if (!hasTable(schema, 'events')) return false;
  const source = db
    .prepare('SELECT type, entity_id FROM events WHERE project_id = ? AND event_id = ? LIMIT 1')
    .get(projectId, eventId);
  if (!source) return false;
  if (source.type === 'message.created' && hasTable(schema, 'messages')) {
    const hasBranch = hasColumn(schema, 'messages', 'branch_id');
    const row = db
      .prepare(`SELECT 1 AS found FROM messages WHERE project_id = ? AND id = ?${hasBranch ? ' AND branch_id = ?' : ''} LIMIT 1`)
      .get(...(hasBranch ? [projectId, readGuid(source.entity_id), branchId] : [projectId, readGuid(source.entity_id)]));
    return Boolean(row);
  }
  if (source.type === 'interaction.answered' && hasTable(schema, 'interactions') && hasTable(schema, 'messages')) {
    const hasBranch = hasColumn(schema, 'messages', 'branch_id');
    const row = db
      .prepare(
        `SELECT 1 AS found FROM interactions i JOIN messages m ON i.message_id = m.id `
        + `WHERE i.project_id = ? AND i.id = ?${hasBranch ? ' AND m.branch_id = ?' : ''} LIMIT 1`,
      )
      .get(...(hasBranch ? [projectId, readGuid(source.entity_id), branchId] : [projectId, readGuid(source.entity_id)]));
    return Boolean(row);
  }
  return isBase;
}

function isInteractionSourceAvailable(db, schema, projectRow, memberRow, sourceEventId) {
  if (!hasTable(schema, 'events') || !hasTable(schema, 'inbox')) return false;
  const projectId = readGuid(projectRow.id);
  const agentId = readGuid(memberRow.agent_id);
  const source = db
    .prepare('SELECT seq, type, entity_id FROM events WHERE project_id = ? AND event_id = ? LIMIT 1')
    .get(projectId, sourceEventId);
  if (!source) return false;
  const inbox = db
    .prepare(
      `SELECT ${selectColumns(schema, 'inbox', [['membership_id', 'NULL'], ['connector_id', 'NULL'], ['branch_id', 'NULL']])} `
      + 'FROM inbox WHERE event_seq = ? AND recipient_agent_id = ? LIMIT 1',
    )
    .get(source.seq, agentId);
  if (!inbox) return false;

  const baseBranchId = resolveRouteBaseBranchId(memberRow, projectRow);
  let branchId = readGuid(inbox.branch_id);
  if (!branchId) {
    if (source.type === 'message.created' && hasTable(schema, 'messages') && hasColumn(schema, 'messages', 'branch_id')) {
      const msg = db.prepare('SELECT branch_id FROM messages WHERE project_id = ? AND id = ? LIMIT 1').get(projectId, readGuid(source.entity_id));
      branchId = readGuid(msg?.branch_id);
    } else if (source.type === 'interaction.answered' && hasTable(schema, 'interactions') && hasTable(schema, 'messages') && hasColumn(schema, 'messages', 'branch_id')) {
      const card = db
        .prepare('SELECT m.branch_id FROM interactions i JOIN messages m ON i.message_id = m.id WHERE i.project_id = ? AND i.id = ? LIMIT 1')
        .get(projectId, readGuid(source.entity_id));
      branchId = readGuid(card?.branch_id);
    } else {
      branchId = baseBranchId;
    }
  }
  if (!branchId || branchId !== baseBranchId) return false;
  if (!isRouteSessionOpen(memberRow)) return false;
  if (readInt(memberRow.session_generation, 0) > 0 && readInt(source.seq, 0) <= readInt(memberRow.history_after_event_seq, 0)) {
    return false;
  }

  const inboxMid = readGuid(inbox.membership_id);
  const inboxCid = readGuid(inbox.connector_id);
  if ((inboxMid !== null || inboxCid !== null)
    && (inboxMid !== readGuid(memberRow.membership_id, EMPTY_GUID) || inboxCid !== readGuid(memberRow.participation_connector_id))) {
    return false;
  }

  if (source.type === 'message.created' && hasTable(schema, 'messages')) {
    const msg = db.prepare('SELECT kind, author_agent_id FROM messages WHERE project_id = ? AND id = ? LIMIT 1').get(projectId, readGuid(source.entity_id));
    return Boolean(msg) && msg.kind === 'text' && readGuid(msg.author_agent_id) !== agentId;
  }
  if (source.type === 'proposal.decided' || source.type === 'execution_approval.decided') return true;
  if (source.type === 'interaction.answered' && hasTable(schema, 'interactions')) {
    const hasReceiverCtx = hasColumn(schema, 'interactions', 'receiver_context_json');
    const card = db
      .prepare(`SELECT kind, ${hasReceiverCtx ? 'receiver_context_json' : 'NULL AS receiver_context_json'} FROM interactions WHERE project_id = ? AND id = ? LIMIT 1`)
      .get(projectId, readGuid(source.entity_id));
    return Boolean(card) && card.receiver_context_json == null && card.kind !== 'tool_approval';
  }
  return false;
}

function canResumeInterruptedTurn(db, schema, stopRow, projectRow, memberRow, reportRow, leaseRow, state, nowMs, env) {
  if (!stopRow || stopRow.state !== 'interrupted') return false;
  if (readTimestamp(projectRow.archived_at) !== null) return false;
  if (readTimestamp(projectRow.task_archived_at) !== null || readBool(projectRow.task_directory_unavailable, false)) return false;

  const stopProjectId = readGuid(stopRow.project_id);
  const stopConnectorId = readGuid(stopRow.connector_id);
  const stopInstanceId = readGuid(stopRow.receiver_instance_id);
  const connector = hasTable(schema, 'connectors') && stopConnectorId
    ? db.prepare('SELECT id, agent_id, project_allowlist_json, revoked_at FROM connectors WHERE id = ? LIMIT 1').get(stopConnectorId)
    : null;
  if (!connector || readTimestamp(connector.revoked_at) !== null) return false;

  const allowlist = new Set((safeParseJson(connector.project_allowlist_json) ?? []).map((id) => readGuid(id)).filter((id) => id !== null));
  const leaseExpiresMs = parseTimestampMs(leaseRow?.lease_expires_at);
  const leaseHeld = Boolean(leaseRow && stopInstanceId && readGuid(leaseRow.receiver_instance_id) === stopInstanceId && leaseExpiresMs !== null && nowMs < leaseExpiresMs);
  if (
    readGuid(memberRow.participation_connector_id) !== stopConnectorId
    || !allowlist.has(stopProjectId)
    || readGuid(connector.agent_id) !== readGuid(memberRow.agent_id)
    || !isActiveMemberInDb(db, schema, stopProjectId, readGuid(memberRow.agent_id))
    || !leaseHeld
  ) {
    return false;
  }

  if (!isRouteSessionOpen(memberRow) || readInt(memberRow.session_generation, 0) !== readInt(stopRow.generation, 0)) {
    return false;
  }

  const branchId = resolveRouteBaseBranchId(memberRow, projectRow);
  const groupId = readGuid(projectRow.group_project_id);
  if (groupId) {
    const archSelect = hasColumn(schema, 'projects', 'archived_at') ? 'archived_at' : 'NULL AS archived_at';
    const parentGroup = db.prepare(`SELECT ${archSelect} FROM projects WHERE id = ? LIMIT 1`).get(groupId);
    if (!allowlist.has(groupId) || !isActiveMemberInDb(db, schema, groupId, readGuid(memberRow.agent_id)) || !parentGroup || readTimestamp(parentGroup.archived_at) !== null) {
      return false;
    }
  }

  const latestStop = loadLatestTurnStop(db, schema, memberRow, stopInstanceId);
  if (readGuid(latestStop?.request_id) !== readGuid(stopRow.request_id)) return false;

  if (!reportRow || readTimestamp(reportRow.stopped_at) !== null || readGuid(reportRow.connector_id) !== stopConnectorId || readGuid(reportRow.receiver_instance_id) !== stopInstanceId) {
    return false;
  }
  if (!isValidReceiverReportState(state) || reportRow.session !== 'ready' || reportRow.activity !== 'idle') return false;
  const scopeBranchId = readGuid(memberRow.scope_branch_id);
  const reportWorkspace = state.workspace && typeof state.workspace === 'object' && !Array.isArray(state.workspace)
    ? state.workspace
    : null;
  const reportedBranch = readGuid(reportWorkspace?.branch_id);
  if (scopeBranchId !== null && reportedBranch !== null && reportedBranch !== scopeBranchId) {
    return false;
  }
  const generation = readInt(memberRow.session_generation, 0);
  if (generation > 0 && (
    readInt(reportWorkspace?.generation, -1) !== generation
    || readGuid(reportWorkspace?.request_id) !== readGuid(memberRow.session_request_id)
  )) {
    return false;
  }
  if (resolveActiveTurn(memberRow, reportRow, leaseRow, state, nowMs) !== null) return false;
  const q = state.queue;
  if (!q || readInt(q.queued, -1) !== 0 || readInt(q.in_flight, -1) !== 0 || readInt(q.waiting_user, -1) !== 0) {
    return false;
  }

  const workspaceReceipt = safeParseJson(memberRow.workspace_receipt_json);
  if (workspaceReceipt?.state === 'failed') return false;
  if (generation > 0 && (
    workspaceReceipt?.state !== 'ready'
    || readInt(workspaceReceipt?.generation, -1) !== generation
    || readGuid(workspaceReceipt?.request_id) !== readGuid(memberRow.session_request_id)
  )) {
    return false;
  }

  if (projectRow.conversation_kind === 'task' && checkLocalDirectoryMissing(db, schema, projectRow, env)) {
    return false;
  }

  if (typeof stopRow.action_id !== 'string' || !/^e[0-9a-f]{32}$/i.test(stopRow.action_id)) return false;
  const sourceEventId = tryParseGuid(stopRow.action_id.slice(1));
  if (!sourceEventId || !hasTable(schema, 'events')) return false;
  const source = db.prepare('SELECT seq, type, entity_id, payload_json FROM events WHERE project_id = ? AND event_id = ? LIMIT 1').get(stopProjectId, sourceEventId);
  if (!source) return false;

  if (hasTable(schema, 'inbox')) {
    const memberMembershipId = readGuid(memberRow.membership_id, EMPTY_GUID);
    const hasScopedInbox = hasColumn(schema, 'inbox', 'membership_id') && hasColumn(schema, 'inbox', 'connector_id');
    const inboxScopeClause = hasScopedInbox
      ? 'AND ((i.membership_id IS NULL AND i.connector_id IS NULL) OR (i.membership_id = ? AND i.connector_id = ?))'
      : '';
    const inboxParams = hasScopedInbox
      ? [stopProjectId, readInt(source.seq, 0), readGuid(memberRow.agent_id), memberMembershipId, stopConnectorId]
      : [stopProjectId, readInt(source.seq, 0), readGuid(memberRow.agent_id)];
    const deliveries = db
      .prepare(
        `SELECT e.type, e.entity_id FROM inbox i JOIN events e ON i.event_seq = e.seq `
        + `WHERE e.project_id = ? AND e.seq > ? AND i.recipient_agent_id = ? ${inboxScopeClause}`,
      )
      .all(...inboxParams);

    if (readGuid(stopRow.branch_id) === null && deliveries.some((d) => d.type === 'proposal.decided' || d.type === 'execution_approval.decided')) {
      return false;
    }

    const msgIds = deliveries.filter((d) => d.type === 'message.created').map((d) => readGuid(d.entity_id)).filter((id) => id !== null);
    if (msgIds.length > 0 && hasTable(schema, 'messages')) {
      const hasBranch = hasColumn(schema, 'messages', 'branch_id');
      const rows = db
        .prepare(`SELECT kind, author_agent_id, ${hasBranch ? 'branch_id' : 'NULL AS branch_id'} FROM messages WHERE project_id = ? AND id IN (${sqlPlaceholders(msgIds.length)})`)
        .all(stopProjectId, ...msgIds);
      if (rows.some((m) => (!hasBranch || readGuid(m.branch_id) === branchId) && m.kind === 'text' && readGuid(m.author_agent_id) !== readGuid(memberRow.agent_id))) {
        return false;
      }
    }

    const cardIds = deliveries.filter((d) => d.type === 'interaction.answered').map((d) => readGuid(d.entity_id)).filter((id) => id !== null);
    if (cardIds.length > 0 && hasTable(schema, 'interactions') && hasTable(schema, 'messages')) {
      const hasBranch = hasColumn(schema, 'messages', 'branch_id');
      const hasCtx = hasColumn(schema, 'interactions', 'receiver_context_json');
      const rows = db
        .prepare(
          `SELECT i.kind, ${hasCtx ? 'i.receiver_context_json' : 'NULL AS receiver_context_json'}, ${hasBranch ? 'm.branch_id' : 'NULL AS branch_id'} `
          + `FROM interactions i JOIN messages m ON i.message_id = m.id WHERE i.project_id = ? AND i.id IN (${sqlPlaceholders(cardIds.length)})`,
        )
        .all(stopProjectId, ...cardIds);
      if (rows.some((c) => (!hasBranch || readGuid(c.branch_id) === branchId) && c.receiver_context_json == null && c.kind !== 'tool_approval')) {
        return false;
      }
    }
  }

  if (state.last_outcome && typeof state.last_outcome.action_id === 'string') {
    const outcomeAt = readTimestamp(state.last_outcome.at);
    const stopAt = readTimestamp(stopRow.requested_at);
    const outcomeEventId = readGuid(state.last_outcome.event_id);
    if (
      outcomeAt
      && stopAt
      && compareTimestampsAsc(outcomeAt, stopAt) > 0
      && state.last_outcome.action_id !== stopRow.action_id
      && outcomeEventId
      && isInteractionSourceAvailable(db, schema, projectRow, memberRow, outcomeEventId)
      && sourceEventInBranch(db, schema, stopProjectId, outcomeEventId, branchId, true)
    ) {
      return false;
    }
  }

  let taskId = null;
  if (source.type === 'message.created' && hasTable(schema, 'messages')) {
    taskId = readGuid(db.prepare('SELECT task_id FROM messages WHERE id = ? AND project_id = ? LIMIT 1').get(readGuid(source.entity_id), stopProjectId)?.task_id);
  } else if (source.type === 'interaction.answered' && hasTable(schema, 'interactions')) {
    taskId = readGuid(db.prepare('SELECT task_id FROM interactions WHERE id = ? AND project_id = ? LIMIT 1').get(readGuid(source.entity_id), stopProjectId)?.task_id);
  } else {
    taskId = readGuid(safeParseJson(source.payload_json)?.task_id);
  }
  taskId ??= projectRow.conversation_kind === 'task' ? readGuid(projectRow.root_task_id) : null;

  if (taskId && hasTable(schema, 'tasks')) {
    const hasTaskArch = hasColumn(schema, 'tasks', 'archived_at');
    const task = db
      .prepare(`SELECT root_task_id, state, ${hasTaskArch ? 'archived_at' : 'NULL AS archived_at'} FROM tasks WHERE id = ? AND project_id = ? LIMIT 1`)
      .get(taskId, stopProjectId);
    const rootId = readGuid(task?.root_task_id);
    const root = rootId
      ? db.prepare(`SELECT state, ${hasTaskArch ? 'archived_at' : 'NULL AS archived_at'} FROM tasks WHERE id = ? AND project_id = ? LIMIT 1`).get(rootId, stopProjectId)
      : null;
    if (!task || !root) return false;
    if (
      readTimestamp(task.archived_at) !== null
      || readTimestamp(root.archived_at) !== null
      || isTerminalTaskState(task.state)
      || isTerminalTaskState(root.state)
    ) {
      return false;
    }
  }

  return true;
}

export function buildMembersForProject(db, schema, principal, projectRow, nowMs, env) {
  const projectId = readGuid(projectRow.id);
  const teamId = readGuid(projectRow.team_id);

  if (!hasTable(schema, 'project_members')) {
    return { members: [] };
  }
  const memberships = db
    .prepare(`SELECT ${selectColumns(schema, 'project_members', MEMBER_COLS)} FROM project_members WHERE project_id = ?`)
    .all(projectId);
  if (memberships.length === 0) {
    return { members: [] };
  }

  const agentIds = [...new Set(memberships.map((m) => readGuid(m.agent_id)).filter((id) => id !== null))];
  const agents = loadAgentMapByIds(db, schema, agentIds, teamId);
  const filteredMemberships = memberships.filter((m) => agents.has(readGuid(m.agent_id)));
  if (filteredMemberships.length === 0) {
    return { members: [] };
  }

  const validAgentIds = [...agents.keys()];

  const receiptsByAgent = new Map();
  if (hasTable(schema, 'participation_receipts')) {
    const rows = db
      .prepare(
        `SELECT agent_id, state, context_version, updated_at FROM participation_receipts `
        + `WHERE project_id = ? AND agent_id IN (${sqlPlaceholders(validAgentIds.length)}) ORDER BY updated_at DESC`,
      )
      .all(projectId, ...validAgentIds);
    for (const row of rows) {
      const aid = readGuid(row.agent_id);
      if (aid && !receiptsByAgent.has(aid)) receiptsByAgent.set(aid, row);
    }
  }

  const activeRunCounts = new Map();
  if (hasTable(schema, 'runs') && hasTable(schema, 'tasks')) {
    const rows = db
      .prepare('SELECT r.agent_id, r.execution_state FROM runs r JOIN tasks t ON r.task_id = t.id WHERE t.project_id = ?')
      .all(projectId);
    for (const row of rows) {
      if (!isActiveRunState(row.execution_state)) continue;
      const aid = readGuid(row.agent_id);
      if (aid) activeRunCounts.set(aid, (activeRunCounts.get(aid) ?? 0) + 1);
    }
  }

  const presenceByAgent = new Map();
  if (hasTable(schema, 'connectors')) {
    const revokedClause = hasColumn(schema, 'connectors', 'revoked_at') ? ' AND revoked_at IS NULL' : '';
    const connRows = db
      .prepare(
        `SELECT ${selectColumns(schema, 'connectors', CONNECTOR_COLS)} FROM connectors `
        + `WHERE agent_id IN (${sqlPlaceholders(validAgentIds.length)})${revokedClause}`,
      )
      .all(...validAgentIds);
    for (const row of connRows) {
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
  }

  const roleNames = new Map();
  if (teamId && hasTable(schema, 'team_roles')) {
    const roles = db
      .prepare('SELECT role_key, display_name FROM team_roles WHERE team_id = ?')
      .all(teamId);
    for (const role of roles) {
      if (typeof role.role_key === 'string') {
        roleNames.set(role.role_key, role.display_name ?? null);
      }
    }
  }

  const lifetimeCosts = new Map();
  const quotas = new Map();
  if (principal.isAdmin) {
    const scopesByAgent = new Map();
    if (hasTable(schema, 'receiver_cost_scopes')) {
      const costRows = db
        .prepare(`SELECT agent_id, estimate_json, updated_at FROM receiver_cost_scopes WHERE agent_id IN (${sqlPlaceholders(validAgentIds.length)})`)
        .all(...validAgentIds);
      for (const row of costRows) {
        const aid = readGuid(row.agent_id);
        if (!aid) continue;
        const list = scopesByAgent.get(aid) ?? [];
        list.push(row);
        scopesByAgent.set(aid, list);
      }
    }
    for (const aid of validAgentIds) {
      const archived = readBool(agents.get(aid)?.archived, false);
      lifetimeCosts.set(aid, toLifetimeCostView(archived, scopesByAgent.get(aid) ?? []));
    }

    const quotaByAgent = new Map();
    const quotaConnectorIds = [];
    if (hasTable(schema, 'receiver_quota_states') && hasTable(schema, 'connectors')) {
      const qRows = db
        .prepare(
          `SELECT q.connector_id, q.agent_id, q.received_at, q.snapshot_json, `
          + `${hasColumn(schema, 'connectors', 'harness_name') ? 'c.harness_name' : 'NULL AS harness_name'} `
          + `FROM receiver_quota_states q JOIN connectors c ON q.connector_id = c.id `
          + `WHERE q.agent_id IN (${sqlPlaceholders(validAgentIds.length)}) AND c.revoked_at IS NULL`,
        )
        .all(...validAgentIds);
      for (const row of qRows) {
        const aid = readGuid(row.agent_id);
        const cid = readGuid(row.connector_id);
        if (!aid || !cid) continue;
        quotaConnectorIds.push(cid);
        const list = quotaByAgent.get(aid) ?? [];
        list.push({ row, harnessName: row.harness_name ?? null });
        quotaByAgent.set(aid, list);
      }
    }
    const quotaLeases = loadLeasesByConnector(db, schema, [...new Set(quotaConnectorIds)]);
    for (const aid of validAgentIds) {
      const archived = readBool(agents.get(aid)?.archived, false);
      quotas.set(aid, toQuotaView(archived, quotaByAgent.get(aid) ?? [], quotaLeases, nowMs));
    }
  }

  const snapshotByScopeKey = new Map();
  if (principal.isAdmin && hasTable(schema, 'receiver_runtime_snapshots')) {
    const keys = [];
    for (const member of filteredMemberships) {
      const sk = computeRuntimeSessionKey(member);
      if (sk !== null) keys.push(sk);
    }
    const distinctKeys = [...new Set(keys)];
    if (distinctKeys.length > 0) {
      const snapRows = db
        .prepare(
          `SELECT membership_id, branch_id, connector_id, generation, session_key, observed_at, runtime_json `
          + `FROM receiver_runtime_snapshots WHERE project_id = ? AND session_key IN (${sqlPlaceholders(distinctKeys.length)})`,
        )
        .all(projectId, ...distinctKeys);
      for (const row of snapRows) {
        const mapKey = [
          readGuid(row.membership_id, EMPTY_GUID),
          readGuid(row.branch_id) ?? EMPTY_GUID,
          readGuid(row.connector_id),
          readInt(row.generation, 0),
          row.session_key,
        ].join(':');
        snapshotByScopeKey.set(mapKey, row);
      }
    }
  }

  const selectedConnectorByMemberKey = new Map();
  const membershipIds = [];
  for (const member of filteredMemberships) {
    const cid = readGuid(member.participation_connector_id);
    if (!cid) continue;
    const mid = readGuid(member.membership_id, EMPTY_GUID);
    selectedConnectorByMemberKey.set(mid, cid);
    membershipIds.push(mid);
  }

  const reportByMemberId = new Map();
  if (membershipIds.length > 0 && hasTable(schema, 'receiver_reports')) {
    const distinctMids = [...new Set(membershipIds)];
    const reportRows = db
      .prepare(
        `SELECT ${selectColumns(schema, 'receiver_reports', REPORT_COLS)} FROM receiver_reports `
        + `WHERE project_id = ? AND membership_id IN (${sqlPlaceholders(distinctMids.length)})`,
      )
      .all(projectId, ...distinctMids);
    for (const report of reportRows) {
      const mid = readGuid(report.membership_id, EMPTY_GUID);
      const cid = readGuid(report.connector_id);
      if (selectedConnectorByMemberKey.get(mid) === cid) {
        reportByMemberId.set(mid, report);
      }
    }
  }

  const reportLeaseIds = [...new Set([...reportByMemberId.values()].map((r) => readGuid(r.connector_id)).filter((id) => id !== null))];
  const reportLeases = loadLeasesByConnector(db, schema, reportLeaseIds);

  const clonesByAgent = new Map();
  if (hasTable(schema, 'friend_clones')) {
    const cloneRows = db
      .prepare(
        `SELECT agent_id, branch_id, source_agent_id, start_state, start_detail `
        + `FROM friend_clones WHERE agent_id IN (${sqlPlaceholders(validAgentIds.length)})`,
      )
      .all(...validAgentIds);
    for (const row of cloneRows) {
      const aid = readGuid(row.agent_id);
      if (aid) clonesByAgent.set(aid, row);
    }
  }

  const members = filteredMemberships.map((member) => {
    const aid = readGuid(member.agent_id);
    const agent = agents.get(aid);
    const mid = readGuid(member.membership_id, EMPTY_GUID);
    const selectedConnectorId = readGuid(member.participation_connector_id);
    const canSeeWorkspace = selectedConnectorId !== null
      && (principal.isAdmin || principal.connectorId === selectedConnectorId);

    const workspace = canSeeWorkspace ? toWorkspaceView(member, projectRow) : null;

    let historicalRuntime = null;
    if (principal.isAdmin && selectedConnectorId !== null) {
      const sessionKey = computeRuntimeSessionKey(member);
      const branchId = resolveRouteBaseBranchId(member, projectRow) ?? EMPTY_GUID;
      if (sessionKey !== null) {
        const snapKey = [mid, branchId, selectedConnectorId, readInt(member.session_generation, 0), sessionKey].join(':');
        historicalRuntime = toHistoricalRuntimeView(snapshotByScopeKey.get(snapKey), readInt(member.session_generation, 0));
      }
    }

    let receiver = null;
    const reportRow = reportByMemberId.get(mid);
    if (reportRow) {
      const rCid = readGuid(reportRow.connector_id);
      const leaseRow = rCid ? reportLeases.get(rCid) : null;
      const reportInstance = readGuid(reportRow.receiver_instance_id);
      const leaseExpiresMs = parseTimestampMs(leaseRow?.lease_expires_at);
      const holdsLease = Boolean(leaseRow && reportInstance && readGuid(leaseRow.receiver_instance_id) === reportInstance && leaseExpiresMs !== null && nowMs < leaseExpiresMs);

      let turnStopView = null;
      if (
        (principal.isAdmin || principal.connectorId === rCid)
        && readTimestamp(reportRow.stopped_at) === null
        && holdsLease
      ) {
        const latestStop = loadLatestTurnStop(db, schema, member, reportInstance);
        if (latestStop) {
          if (principal.isAdmin && latestStop.state === 'interrupted') {
            const existingMsgId = findExistingResumeMessage(db, schema, latestStop);
            const canResume = existingMsgId === null && canResumeInterruptedTurn(
              db,
              schema,
              latestStop,
              projectRow,
              member,
              reportRow,
              leaseRow,
              safeParseJson(reportRow.state_json),
              nowMs,
              env,
            );
            turnStopView = toTurnStopView(latestStop, { canResume, resumeMessageId: existingMsgId });
          } else {
            turnStopView = toTurnStopView(latestStop);
          }
        }
      }

      receiver = toReceiverStatusView({
        reportRow,
        leaseRow,
        memberRow: member,
        principal,
        nowMs,
        turnStopView,
      });
    }

    const presence = presenceByAgent.get(aid) ?? { activeCount: 0, lastSeenAt: null };
    return toMemberView({
      memberRow: member,
      agentRow: agent,
      activeRunCount: activeRunCounts.get(aid) ?? 0,
      receiptRow: receiptsByAgent.get(aid) ?? null,
      activeConnectorCount: presence.activeCount,
      connectorLastSeenAt: presence.lastSeenAt,
      roleDisplayName: typeof agent.role === 'string' && agent.role.length > 0 ? (roleNames.get(agent.role) ?? null) : null,
      workspace,
      receiver,
      historicalRuntime,
      cloneRow: clonesByAgent.get(aid) ?? null,
      lifetimeCost: principal.isAdmin ? (lifetimeCosts.get(aid) ?? null) : null,
      quota: principal.isAdmin ? (quotas.get(aid) ?? null) : null,
    });
  });

  members.sort((a, b) => compareOrdinal(a.name, b.name));
  return { members };
}

/**
 * Create the read-only Project/Member/Team query service backed by `withRead`.
 *
 * @param {{
 *   storage: { withRead: Function },
 *   clock?: { utcNowMs?: () => number, nowMs?: () => number, utcNow?: () => string | Date },
 *   options?: { telemetryStaleSeconds?: number, telemetryUnavailableSeconds?: number },
 *   principalAccessor?: { current: object | null },
 *   platform?: string,
 *   hostName?: string,
 *   pathExists?: (p: string) => boolean,
 *   localDirectoryMissing?: (db: unknown, projectRow: Record<string, unknown>) => boolean,
 * }} config
 */
export function createProjectQueryService({
  storage,
  clock = null,
  options = {},
  principalAccessor = null,
  platform = process.platform,
  hostName = os.hostname(),
  pathExists = (p) => fs.existsSync(p),
  localDirectoryMissing = null,
} = {}) {
  if (!storage || typeof storage.withRead !== 'function') {
    throw new TypeError('ProjectQueryService requires storage with withRead(fn, options).');
  }
  const env = Object.freeze({ platform, hostName, pathExists, localDirectoryMissing });

  async function runRead(fn, signal) {
    return storage.withRead((db) => fn(db, inspectProjectQuerySchema(db), resolveClockNowMs(clock)), { signal });
  }

  return Object.freeze({
    async getProjects({ includeTaskConversations = false, principal = undefined, signal = undefined } = {}) {
      const current = requireValidPrincipal(principal, principalAccessor);
      const includeTasks = Boolean(includeTaskConversations);

      return runRead((db, schema, nowMs) => {
        if (!hasTable(schema, 'projects')) return { projects: [] };
        const projSelect = selectColumns(schema, 'projects', PROJECT_COLS);
        const hasArchCol = hasColumn(schema, 'projects', 'archived_at');
        const archWhere = hasArchCol ? ' WHERE archived_at IS NULL' : '';
        const archAnd = hasArchCol ? ' AND archived_at IS NULL' : '';

        let projectRows = [];
        if (current.isAdmin) {
          projectRows = db
            .prepare(`SELECT ${projSelect} FROM projects${archWhere} ORDER BY created_at ASC`)
            .all();
        } else if (current.agentId && hasTable(schema, 'project_members')) {
          const memberPids = db
            .prepare('SELECT DISTINCT project_id FROM project_members WHERE agent_id = ?')
            .all(current.agentId)
            .map((r) => readGuid(r.project_id))
            .filter((id) => id !== null && current.canAccess(id));
          if (memberPids.length > 0) {
            projectRows = db
              .prepare(
                `SELECT ${projSelect} FROM projects WHERE id IN (${sqlPlaceholders(memberPids.length)})${archAnd} ORDER BY created_at ASC`,
              )
              .all(...memberPids);
          }
        }

        if (projectRows.length === 0) return { projects: [] };

        const liveGroupRows = db.prepare(`SELECT id FROM projects${archWhere}`).all();
        const liveGroupIds = new Set(liveGroupRows.map((g) => readGuid(g.id)).filter((id) => id !== null));

        const visible = projectRows.filter((proj) => {
          const isTask = proj.conversation_kind === 'task';
          if (!includeTasks && isTask) return false;
          if (!isTask) return true;
          const groupId = readGuid(proj.group_project_id);
          if (!groupId || !liveGroupIds.has(groupId)) return false;
          return current.isAdmin || isActiveMemberInDb(db, schema, groupId, current.agentId);
        });

        visible.sort((a, b) => compareTimestampsAsc(readTimestamp(a.created_at), readTimestamp(b.created_at)));

        const projectIds = visible.map((p) => readGuid(p.id)).filter((id) => id !== null);
        const userCallNames = loadUserCallNamesMap(db, schema);
        const messageCounts = loadMessageCountsByProject(db, schema, projectIds);
        const branchIds = [...new Set(visible.map((p) => readGuid(p.active_branch_id)).filter((id) => id !== null))];
        const branchOrdinals = loadActiveBranchOrdinals(db, schema, branchIds);

        return {
          projects: visible.map((proj) => {
            const pid = readGuid(proj.id);
            const tid = readGuid(proj.team_id);
            const activeBranchId = readGuid(proj.active_branch_id);
            return toProjectView(proj, {
              userCallName: tid ? (userCallNames.get(tid) ?? null) : null,
              messageCount: pid ? (messageCounts.get(pid) ?? 0) : 0,
              activeTaskConversationCount: pid ? countActiveTaskConversations(db, schema, current, pid, nowMs) : 0,
              isAdmin: current.isAdmin,
              activeBranchOrdinal: activeBranchId ? (branchOrdinals.get(activeBranchId) ?? null) : null,
            });
          }),
        };
      }, signal);
    },

    async getMembers(projectId, { principal = undefined, signal = undefined } = {}) {
      const current = requireValidPrincipal(principal, principalAccessor);
      return runRead((db, schema, nowMs) => {
        const projectRow = loadProjectRow(db, schema, current, projectId);
        return buildMembersForProject(db, schema, current, projectRow, nowMs, env);
      }, signal);
    },

    async getBranchMembers(projectId, branchId, { principal = undefined, signal = undefined } = {}) {
      const current = requireValidPrincipal(principal, principalAccessor);
      return runRead((db, schema, nowMs) => {
        const projectRow = loadProjectRow(db, schema, current, projectId);
        const normalizedBranchId = requireGuidInput(branchId, 'Conversation branch');
        if (!hasTable(schema, 'conversation_branches')) {
          throw Fail.notFound('Conversation branch');
        }
        const deletedClause = hasColumn(schema, 'conversation_branches', 'deleted_at') ? ' AND deleted_at IS NULL' : '';
        const branchRow = db
          .prepare(`SELECT branch_id FROM conversation_branches WHERE project_id = ? AND branch_id = ?${deletedClause} LIMIT 1`)
          .get(readGuid(projectRow.id), normalizedBranchId);
        if (!branchRow) {
          throw Fail.notFound('Conversation branch');
        }
        const result = buildMembersForProject(db, schema, current, projectRow, nowMs, env);
        return {
          members: result.members.filter((m) => m.scope_branch_id == null || m.scope_branch_id === normalizedBranchId),
        };
      }, signal);
    },

    async getMemberStatus(projectId, agentId, { principal = undefined, signal = undefined } = {}) {
      const current = requireValidPrincipal(principal, principalAccessor);
      return runRead((db, schema, nowMs) => {
        const projectRow = loadProjectRow(db, schema, current, projectId);
        const normalizedProjectId = readGuid(projectRow.id);
        const normalizedAgentId = requireGuidInput(agentId, 'Member');
        const teamId = readGuid(projectRow.team_id);

        if (!hasTable(schema, 'agents')) throw Fail.notFound('Member');
        const agentRow = db
          .prepare('SELECT id FROM agents WHERE id = ? AND team_id = ? LIMIT 1')
          .get(normalizedAgentId, teamId);
        if (!agentRow) throw Fail.notFound('Member');

        if (!hasTable(schema, 'runs') || !hasTable(schema, 'tasks')) {
          return { agent_id: normalizedAgentId, active_run_count: 0, runs: [] };
        }

        const runRows = db
          .prepare(
            'SELECT r.id, r.task_id, r.agent_id, r.execution_state, r.started_at, t.title AS task_title '
            + 'FROM runs r JOIN tasks t ON r.task_id = t.id '
            + 'WHERE t.project_id = ? AND r.agent_id = ? ORDER BY r.started_at ASC',
          )
          .all(normalizedProjectId, normalizedAgentId)
          .filter((row) => isActiveRunState(row.execution_state));

        runRows.sort((a, b) => compareTimestampsAsc(readTimestamp(a.started_at), readTimestamp(b.started_at)));

        const hasSpans = hasTable(schema, 'execution_spans');
        const hasReports = hasTable(schema, 'telemetry_reports');

        const activeRuns = runRows.map((runRow) => {
          const runId = readGuid(runRow.id);
          const spans = hasSpans && runId
            ? db
                .prepare(
                  `SELECT ${selectColumns(schema, 'execution_spans', [
                    ['id', 'NULL'],
                    ['run_id', 'NULL'],
                    ['parent_span_id', 'NULL'],
                    ['kind', "'SubAgent'"],
                    ['label', "''"],
                    ['external_reference', 'NULL'],
                    ['latest_seq', '0'],
                    ['latest_report_json', 'NULL'],
                    ['created_at', 'NULL'],
                  ])} FROM execution_spans WHERE run_id = ?`,
                )
                .all(runId)
            : [];

          const latestReports = new Map();
          if (hasReports && hasSpans && runId && spans.length > 0) {
            const reportRows = db
              .prepare(
                'SELECT tr.span_id, tr.report_json, tr.received_at '
                + 'FROM telemetry_reports tr JOIN execution_spans es ON tr.span_id = es.id '
                + 'WHERE es.run_id = ? AND tr.seq = es.latest_seq ORDER BY tr.received_at DESC',
              )
              .all(runId);
            for (const rep of reportRows) {
              const sid = readGuid(rep.span_id);
              if (sid && !latestReports.has(sid)) latestReports.set(sid, rep);
            }
          }

          return {
            runRow,
            taskTitle: runRow.task_title ?? '',
            spans,
            latestReports,
          };
        });

        return toMemberStatusView(normalizedAgentId, activeRuns, nowMs, options);
      }, signal);
    },

    async getTeams({ principal = undefined, signal = undefined } = {}) {
      const current = requireValidPrincipal(principal, principalAccessor);
      requireDesktopAdmin(current);

      return runRead((db, schema) => {
        const rows = loadTeamsMap(db, schema);
        rows.sort((a, b) => compareTimestampsAsc(readTimestamp(a.created_at), readTimestamp(b.created_at)));
        return {
          teams: rows.map(toTeamView),
        };
      }, signal);
    },

    async getArchivedProjects(teamId, { principal = undefined, signal = undefined } = {}) {
      const current = requireValidPrincipal(principal, principalAccessor);
      requireDesktopAdmin(current);

      return runRead((db, schema) => {
        const normalizedTeamId = requireGuidInput(teamId, 'Team');
        if (!hasTable(schema, 'teams')) throw Fail.notFound('Team');
        const teamRow = db
          .prepare(`SELECT ${selectColumns(schema, 'teams', TEAM_COLS)} FROM teams WHERE id = ? LIMIT 1`)
          .get(normalizedTeamId);
        if (!teamRow) throw Fail.notFound('Team');

        if (!hasTable(schema, 'projects') || !hasColumn(schema, 'projects', 'archived_at')) {
          return { projects: [] };
        }

        const projectRows = db
          .prepare(
            `SELECT ${selectColumns(schema, 'projects', PROJECT_COLS)} FROM projects `
            + 'WHERE team_id = ? AND archived_at IS NOT NULL ORDER BY archived_at DESC, created_at DESC',
          )
          .all(normalizedTeamId);

        projectRows.sort((a, b) => {
          const archCmp = compareTimestampsAsc(readTimestamp(b.archived_at), readTimestamp(a.archived_at));
          if (archCmp !== 0) return archCmp;
          return compareTimestampsAsc(readTimestamp(b.created_at), readTimestamp(a.created_at));
        });

        const projectIds = projectRows.map((p) => readGuid(p.id)).filter((id) => id !== null);
        const messageCounts = loadMessageCountsByProject(db, schema, projectIds);
        const userCallName = teamRow.user_call_name ?? null;

        return {
          projects: projectRows.map((proj) => {
            const pid = readGuid(proj.id);
            return toProjectView(proj, {
              userCallName,
              messageCount: pid ? (messageCounts.get(pid) ?? 0) : 0,
              activeTaskConversationCount: 0,
              isAdmin: true,
              activeBranchOrdinal: null,
            });
          }),
        };
      }, signal);
    },
  });
}
