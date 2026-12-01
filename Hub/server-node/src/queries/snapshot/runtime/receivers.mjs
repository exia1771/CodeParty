/**
 * `BuildActiveReceiverTurns` for the snapshot. Reuses the migrated members/receiver projection
 * against the caller's open database, so live/current turn rules stay identical to
 * `GetMembersAsync` while the snapshot adds project/route context and `can_stop`.
 */
import { createProjectQueryService } from '../../projects/index.mjs';
import { compareTimestampsAsc } from '../../projects/schema.mjs';
import {
  compareGuid,
  hasColumn,
  hasTable,
  PROJECT_RUNTIME_COLS,
  readGuid,
  readInt,
  readTimestamp,
  selectColumns,
} from './shared.mjs';

function isActiveMember(db, schema, projectId, agentId) {
  if (!agentId || !hasTable(schema, 'project_members') || !hasTable(schema, 'agents')) return false;
  const member = db
    .prepare('SELECT agent_id FROM project_members WHERE project_id = ? AND agent_id = ? LIMIT 1')
    .get(projectId, agentId);
  if (!member) return false;
  const agent = db.prepare('SELECT archived FROM agents WHERE id = ? LIMIT 1').get(agentId);
  return Boolean(agent) && readInt(agent.archived, 0) === 0;
}

function loadRouteProjects(db, schema, project, principal) {
  const projectId = readGuid(project.id);
  const kind = String(project.conversation_kind ?? 'group');
  if (kind === 'direct' || kind === 'task') return [project];
  if (!hasTable(schema, 'projects')) return [project];

  const hasGroup = hasColumn(schema, 'projects', 'group_project_id');
  const hasArchived = hasColumn(schema, 'projects', 'archived_at');
  let where = hasGroup ? '(id = ? OR group_project_id = ?)' : 'id = ?';
  const params = hasGroup ? [projectId, projectId] : [projectId];
  if (hasArchived) where += ' AND archived_at IS NULL';
  const rows = db
    .prepare(`SELECT ${selectColumns(schema, 'projects', PROJECT_RUNTIME_COLS)} FROM projects WHERE ${where}`)
    .all(...params);

  if (principal?.isAdmin) return rows;
  const agentId = principal?.agentId ?? null;
  return rows.filter((row) => {
    const id = readGuid(row.id);
    if (id === null || typeof principal?.canAccess !== 'function' || !principal.canAccess(id)) return false;
    if (!isActiveMember(db, schema, id, agentId)) return false;
    if (String(row.conversation_kind ?? 'group') === 'task') {
      const groupId = readGuid(row.group_project_id);
      if (groupId === null || !isActiveMember(db, schema, groupId, agentId)) return false;
    }
    return true;
  });
}

function hasTurnControls(receiver) {
  return receiver?.capabilities?.turn_controls?.state === 'supported';
}

/**
 * @param {import('node:sqlite').DatabaseSync} db
 * @param {Record<string, unknown>} project loaded `projects` row
 * @param {number} nowMs
 * @param {object} principal authenticated execution principal
 * @param {Record<string, unknown>} [env] optional platform/hostName/pathExists/localDirectoryMissing
 * @returns {Promise<object[]>}
 */
export async function buildActiveReceiverTurnsInto(db, schema, project, nowMs, principal, env = {}) {
  const projectId = readGuid(project.id);
  if (projectId === null) return [];
  const routes = loadRouteProjects(db, schema, project, principal);

  const service = createProjectQueryService({
    storage: { withRead: (fn) => fn(db) },
    clock: { utcNowMs: () => nowMs },
    platform: env.platform,
    hostName: env.hostName,
    pathExists: env.pathExists,
    localDirectoryMissing: env.localDirectoryMissing,
  });

  const targets = [];
  for (const route of routes) {
    const routeId = readGuid(route.id);
    if (routeId === null) continue;
    const { members } = await service.getMembers(routeId, { principal });
    for (const member of members) {
      const receiver = member.receiver;
      const active = receiver?.active_turn;
      const instance = receiver?.receiver_instance_id;
      const connectorId = member.participation_connector_id;
      if (receiver?.status !== 'live' || !active || !instance || !connectorId) continue;
      const stop = receiver.turn_stop;
      const matchingStop = stop
        && stop.execution_id === active.execution_id
        && stop.action_id === active.action_id
        ? stop
        : null;
      targets.push({
        project_id: routeId,
        project_name: typeof route.name === 'string' ? route.name : '',
        root_task_id: readGuid(route.root_task_id),
        agent_id: readGuid(member.agent_id),
        agent_name: typeof member.name === 'string' ? member.name : '',
        membership_id: readGuid(member.membership_id),
        connector_id: readGuid(connectorId),
        receiver_instance_id: readGuid(instance),
        generation: readInt(member.workspace?.generation, 0),
        active_turn: active,
        turn_stop: matchingStop,
        can_stop: Boolean(principal?.isAdmin) && hasTurnControls(receiver),
      });
    }
  }

  targets.sort((left, right) => {
    const byStart = compareTimestampsAsc(
      readTimestamp(left.active_turn?.started_at),
      readTimestamp(right.active_turn?.started_at),
    );
    if (byStart !== 0) return byStart;
    const byProject = compareGuid(left.project_id, right.project_id);
    if (byProject !== 0) return byProject;
    return compareGuid(left.agent_id, right.agent_id);
  });
  return targets;
}

/** Direct-call wrapper that inspects the membership tables itself. */
export async function buildActiveReceiverTurns(db, project, nowMs, principal, env = {}) {
  return buildActiveReceiverTurnsInto(db, inspectRuntimeSchema(db), project, nowMs, principal, env);
}

function inspectRuntimeSchema(db) {
  const tables = new Set(
    db.prepare("SELECT name FROM sqlite_master WHERE type = 'table'").all().map((row) => row.name),
  );
  const schema = new Map();
  for (const table of ['projects', 'project_members', 'agents']) {
    if (!tables.has(table)) continue;
    schema.set(table, new Set(db.prepare(`PRAGMA table_info("${table}")`).all().map((row) => row.name)));
  }
  return schema;
}
