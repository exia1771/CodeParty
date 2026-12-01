/**
 * Parity tests for S2.5 project, member, branch-member, member-status, and admin
 * team/archived-project read queries running over real SQLite & `WorkerStorageRuntime`.
 */
import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import test from 'node:test';

import {
  createAdminPrincipal,
  createExecutionPrincipal,
  createPrincipalAccessor,
  createReceiverCredentialPrincipal,
  PRINCIPAL_KIND,
} from '../../src/commands/principal.mjs';
import { BUSINESS_ERROR_CODES, BusinessError } from '../../src/contracts/errors.mjs';
import { createProjectQueryService } from '../../src/queries/projects/index.mjs';
import { TenantRuntimeError } from '../../src/tenant/errors.mjs';
import {
  EMPTY_GUID,
  seedAgent,
  seedConnector,
  seedConversationBranch,
  seedExecutionSpanAndReport,
  seedMessage,
  seedProject,
  seedProjectMember,
  seedRun,
  seedTask,
  seedTeam,
  seedTeamRole,
  withStorageRuntime,
} from './helpers.mjs';

const ADMIN = createAdminPrincipal({ principalId: 'desktop-admin' });

function makeConnectorPrincipal(agentId, connectorId, allowedProjectIds) {
  return createExecutionPrincipal({
    kind: PRINCIPAL_KIND.Connector,
    principalId: connectorId,
    agentId,
    connectorId,
    allowedProjectIds,
  });
}

test('WorkerStorageRuntime withRead executes zero writes, enforces AbortSignal, and never calls withWrite', async () => {
  await withStorageRuntime(async ({ runtime }) => {
    const teamId = await runtime.withWrite((db) => seedTeam(db, { name: 'ReadOnly Team' }));

    let writeCalls = 0;
    const readOnlyRuntime = {
      withRead: (fn, opts) => runtime.withRead(fn, opts),
      withWrite() {
        writeCalls += 1;
        throw new Error('withWrite must never be called by read queries');
      },
    };

    const queries = createProjectQueryService({ storage: readOnlyRuntime });
    const result = await queries.getTeams({ principal: ADMIN });
    assert.equal(writeCalls, 0);
    assert.equal(result.teams.length, 1);
    assert.equal(result.teams[0].team_id, teamId);

    const aborted = new AbortController();
    aborted.abort();
    await assert.rejects(
      () => queries.getTeams({ principal: ADMIN, signal: aborted.signal }),
      (err) => err.name === 'AbortError',
    );
  });
});

test('missing principal fails closed with 401 and closed runtime surfaces TenantRuntimeError', async () => {
  await withStorageRuntime(async ({ runtime }) => {
    const accessor = createPrincipalAccessor(null);
    const queries = createProjectQueryService({ storage: runtime, principalAccessor: accessor });

    await assert.rejects(
      () => queries.getProjects(),
      (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.Unauthenticated && err.httpStatus === 401,
    );
    await assert.rejects(
      () => queries.getTeams(),
      (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.Unauthenticated && err.httpStatus === 401,
    );

    const receiverCred = createReceiverCredentialPrincipal('cred-1');
    const projRes = await queries.getProjects({ principal: receiverCred });
    assert.deepEqual(projRes, { projects: [] });
    await assert.rejects(
      () => queries.getTeams({ principal: receiverCred }),
      (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.Forbidden && err.httpStatus === 403,
    );

    await runtime.close();
    await assert.rejects(
      () => queries.getTeams({ principal: ADMIN }),
      (err) => err instanceof TenantRuntimeError && err.statusCode === 503,
    );
  });
});

test('GetProjectsAsync aligns with C# archive, DM isolation, task-conversation scope, redaction, exact DTO keys, and active task count', async () => {
  await withStorageRuntime(async ({ runtime }) => {
    const nowMs = Date.parse('2026-02-01T10:00:00.000Z');
    const seeded = await runtime.withWrite((db) => {
      const teamId = seedTeam(db, { name: 'Alpha', user_call_name: 'Captain' });
      const agentA = seedAgent(db, { team_id: teamId, name: 'Alice' });
      const agentB = seedAgent(db, { team_id: teamId, name: 'Bob', archived: 1 });
      const connA1 = seedConnector(db, { agent_id: agentA, project_allowlist: [] });
      const connA2 = seedConnector(db, { agent_id: agentA, project_allowlist: [] });

      // 1. Live unlocked group with branch ordinal = 1 and 2 messages.
      const g1 = seedProject(db, {
        team_id: teamId,
        name: 'Group One',
        repository: '/repos/one',
        created_at: '2026-01-01T00:00:01.000Z',
        branch_revision: 1,
      });
      const b1 = seedConversationBranch(db, { project_id: g1, ordinal: 1 });
      db.prepare('UPDATE projects SET active_branch_id = ? WHERE id = ?').run(b1, g1);
      seedProjectMember(db, { project_id: g1, agent_id: agentA, participation_connector_id: connA1 });
      seedMessage(db, { project_id: g1, branch_id: b1, body: 'm1' });
      seedMessage(db, { project_id: g1, branch_id: b1, body: 'm2' });

      // 2. Locked group with active_branch ordinal = 2 and deleted branch EMPTY_GUID project.
      const gLocked = seedProject(db, {
        team_id: teamId,
        name: 'Locked Group',
        repository: '/secret/local/repo',
        created_at: '2026-01-01T00:00:02.000Z',
        receivers_locked: 1,
        task_history: 'Trimmed task summary',
        branch_revision: 2,
      });
      const bLocked2 = seedConversationBranch(db, { project_id: gLocked, ordinal: 2 });
      db.prepare('UPDATE projects SET active_branch_id = ? WHERE id = ?').run(bLocked2, gLocked);
      seedProjectMember(db, { project_id: gLocked, agent_id: agentA, participation_connector_id: connA1 });

      // 3. Direct conversation isolated to connA1 (connA2 has allowlist exclusion).
      const dm = seedProject(db, {
        team_id: teamId,
        name: 'Alice DM',
        conversation_kind: 'direct',
        direct_agent_id: agentA,
        created_at: '2026-01-01T00:00:03.000Z',
        active_branch_id: EMPTY_GUID,
      });
      seedProjectMember(db, { project_id: dm, agent_id: agentA, participation_connector_id: connA1 });

      // 4. Archived project (hidden from GetProjectsAsync even for admin).
      const archivedProj = seedProject(db, {
        team_id: teamId,
        name: 'Old Group',
        created_at: '2026-01-01T00:00:00.500Z',
        archived_at: '2026-01-15T00:00:00.000Z',
      });
      seedProjectMember(db, { project_id: archivedProj, agent_id: agentA });

      // 5. Task conversation under g1 with live active turn evidence (responding without stop)
      // plus another root task in g1 that has a Running run -> active_task_conversation_count = 2.
      const rootTaskScope = seedTask(db, { project_id: g1, title: 'Delegated Root', state: 'Running' });
      const taskScope = seedProject(db, {
        team_id: teamId,
        name: 'Task Scope',
        conversation_kind: 'task',
        group_project_id: g1,
        root_task_id: rootTaskScope,
        task_history: 'Ordinal 1 task history',
        created_at: '2026-01-01T00:00:04.000Z',
      });
      const tb1 = seedConversationBranch(db, { project_id: taskScope, ordinal: 1 });
      db.prepare('UPDATE projects SET active_branch_id = ?, branch_revision = 1 WHERE id = ?').run(tb1, taskScope);
      const taskMemberMid = seedProjectMember(db, {
        project_id: taskScope,
        agent_id: agentA,
        participation_connector_id: connA1,
        session_generation: 1,
        session_request_id: 'aaaa1111-1111-4111-8111-111111111111',
      });
      const instId = crypto.randomUUID();
      const taskInstallId = crypto.randomUUID();
      db.prepare(
        'INSERT INTO receiver_leases (connector_id, installation_id, receiver_instance_id, instance_started_at, max_seq, lease_expires_at, updated_at) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?)',
      ).run(connA1, taskInstallId, instId, '2026-02-01T09:50:00.000Z', 1, '2026-02-01T10:05:00.000Z', '2026-02-01T09:59:00.000Z');
      db.prepare(
        'INSERT INTO receiver_reports (id, project_id, agent_id, membership_id, connector_id, installation_id, receiver_instance_id, instance_started_at, seq, session, activity, state_json, reported_at, expires_at) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(
        crypto.randomUUID(),
        taskScope,
        agentA,
        taskMemberMid,
        connA1,
        taskInstallId,
        instId,
        '2026-02-01T09:50:00.000Z',
        1,
        'ready',
        'responding',
        JSON.stringify({
          membership_id: taskMemberMid,
          installation_id: taskInstallId,
          receiver_instance_id: instId,
          instance_started_at: '2026-02-01T09:50:00.000Z',
          seq: 1,
          ttl_seconds: 300,
          receiver: {
            implementation: 'harnesshub-test',
            implementation_version: '1.0.0',
            profile_version: '1',
            transport: 'stdio',
          },
          capabilities: {
            chat: { state: 'supported' },
          },
          session: 'ready',
          activity: 'responding',
          activity_since: '2026-02-01T09:59:30.000Z',
          queue: { queued: 0, in_flight: 1, waiting_user: 0, failed: 0, unknown: 0 },
          workspace: { generation: 1, request_id: 'aaaa1111-1111-4111-8111-111111111111', state: 'ready' },
          active_turn: {
            execution_id: crypto.randomUUID(),
            action_id: `e${crypto.randomUUID().replaceAll('-', '')}`,
            started_at: '2026-02-01T09:59:30.000Z',
          },
        }),
        '2026-02-01T09:59:30.000Z',
        '2026-02-01T10:05:00.000Z',
      );

      // Second live root task directly in g1 with Running run; third Ready task with no running evidence must NOT count.
      const rootRunTask = seedTask(db, { project_id: g1, title: 'Executing Run', state: 'Running' });
      seedRun(db, { task_id: rootRunTask, agent_id: agentA, reporter_connector_id: connA1, execution_state: 'Running' });
      const idleRoot = seedTask(db, { project_id: g1, title: 'Ready Only', state: 'Ready' });
      seedRun(db, { task_id: idleRoot, agent_id: agentA, reporter_connector_id: connA1, execution_state: 'Accepted' });

      // 6. Task conversation whose parent group is archived -> must NOT appear even with includeTaskConversations=true.
      const orphanTask = seedProject(db, {
        team_id: teamId,
        name: 'Orphan Task Scope',
        conversation_kind: 'task',
        group_project_id: archivedProj,
        root_task_id: seedTask(db, { project_id: archivedProj, title: 'Archived Parent Task' }),
        created_at: '2026-01-01T00:00:05.000Z',
      });
      seedProjectMember(db, { project_id: orphanTask, agent_id: agentA, participation_connector_id: connA1 });

      // Task conversation belonging to archived agentB -> hidden for connector unless admin (Wait: if group membership is non-archived for A, visible; let's test B excluded).
      const gForB = seedProject(db, { team_id: teamId, name: 'Bob Only', created_at: '2026-01-01T00:00:06.000Z' });
      seedProjectMember(db, { project_id: gForB, agent_id: agentB });
      const taskForB = seedProject(db, {
        team_id: teamId,
        name: 'Bob Task Scope',
        conversation_kind: 'task',
        group_project_id: gForB,
        root_task_id: seedTask(db, { project_id: gForB, title: 'Bob Root' }),
        created_at: '2026-01-01T00:00:07.000Z',
      });
      seedProjectMember(db, { project_id: taskForB, agent_id: agentB });

      return { teamId, agentA, agentB, connA1, connA2, g1, gLocked, dm, archivedProj, taskScope, orphanTask, gForB, taskForB };
    });

    const queries = createProjectQueryService({
      storage: runtime,
      clock: { utcNowMs: () => nowMs },
    });

    // Admin without task conversations
    const adminBase = await queries.getProjects({ includeTaskConversations: false, principal: ADMIN });
    assert.deepEqual(
      adminBase.projects.map((p) => p.project_id),
      [seeded.g1, seeded.gLocked, seeded.dm, seeded.gForB],
    );
    const p1 = adminBase.projects.find((p) => p.project_id === seeded.g1);
    assert.equal(p1.user_call_name, 'Captain');
    assert.equal(p1.message_count, 2);
    assert.equal(p1.active_task_conversation_count, 2);
    assert.equal(Object.hasOwn(p1, 'receivers_locked'), false);
    assert.equal(p1.archived_at, null);

    const pLocked = adminBase.projects.find((p) => p.project_id === seeded.gLocked);
    assert.equal(pLocked.receivers_locked, true);
    assert.equal(pLocked.repository, '/secret/local/repo');
    assert.equal(pLocked.task_history, 'Trimmed task summary');

    const pDm = adminBase.projects.find((p) => p.project_id === seeded.dm);
    assert.equal(pDm.conversation_kind, 'direct');
    assert.equal(pDm.direct_agent_id, seeded.agentA);
    assert.equal(pDm.active_branch_id, EMPTY_GUID);
    assert.equal(Object.hasOwn(pDm, 'branch_revision'), false);

    // Admin with task conversations: excludes orphanTask (archived parent), includes taskScope & taskForB
    const adminWithTasks = await queries.getProjects({ includeTaskConversations: true, principal: ADMIN });
    assert.deepEqual(
      adminWithTasks.projects.map((p) => p.project_id),
      [seeded.g1, seeded.gLocked, seeded.dm, seeded.taskScope, seeded.gForB, seeded.taskForB],
    );

    // Connector A1 sees g1, gLocked (repository nulled, non-ordinal-1 task_history nulled), dm, taskScope (ordinal-1 task_history preserved)
    const conn1Principal = makeConnectorPrincipal(seeded.agentA, seeded.connA1, [
      seeded.g1, seeded.gLocked, seeded.dm, seeded.taskScope, seeded.orphanTask, seeded.archivedProj,
    ]);
    const conn1Projects = await queries.getProjects({ includeTaskConversations: true, principal: conn1Principal });
    assert.deepEqual(
      conn1Projects.projects.map((p) => p.project_id),
      [seeded.g1, seeded.gLocked, seeded.dm, seeded.taskScope],
    );
    const connLocked = conn1Projects.projects.find((p) => p.project_id === seeded.gLocked);
    assert.equal(connLocked.repository, null);
    assert.equal(connLocked.task_history, null);
    const connTask = conn1Projects.projects.find((p) => p.project_id === seeded.taskScope);
    assert.equal(connTask.task_history, 'Ordinal 1 task history');

    // Connector A2 (without dm in allowlist) does not see DM
    const conn2Principal = makeConnectorPrincipal(seeded.agentA, seeded.connA2, [seeded.g1]);
    const conn2Projects = await queries.getProjects({ principal: conn2Principal });
    assert.deepEqual(conn2Projects.projects.map((p) => p.project_id), [seeded.g1]);

    // Archived agentB cannot see taskForB even if allowlisted because IsActiveMember(group, agentB) is false
    const connBPrincipal = makeConnectorPrincipal(seeded.agentB, crypto.randomUUID(), [seeded.gForB, seeded.taskForB]);
    const connBProjects = await queries.getProjects({ includeTaskConversations: true, principal: connBPrincipal });
    assert.deepEqual(connBProjects.projects.map((p) => p.project_id), [seeded.gForB]);
  });
});

test('GetMembersAsync and GetBranchMembersAsync match Ordinal sorting, presence, 10^12 lifetime cost, quota, workspace, receiver redaction, clones, and turn-stop resume', async () => {
  await withStorageRuntime(async ({ runtime }) => {
    const nowMs = Date.parse('2026-02-01T10:00:00.000Z');
    const data = await runtime.withWrite((db) => {
      const teamId = seedTeam(db, { name: 'Parity Team' });
      seedTeamRole(db, { team_id: teamId, role_key: 'dev', display_name: 'Developer' });

      // Deliberate case ordering for .NET StringComparer.Ordinal ('Zed' < 'alice' < 'zeta')
      const agentAlice = seedAgent(db, { team_id: teamId, name: 'alice', role: 'dev', show_thoughts: 0 });
      const agentZed = seedAgent(db, { team_id: teamId, name: 'Zed', role: 'missing-role', archived: 1 });
      const agentClone = seedAgent(db, { team_id: teamId, name: 'zeta-clone', role: '' });

      const connAlice = seedConnector(db, {
        agent_id: agentAlice,
        harness_name: 'codex',
        last_seen_at: '2026-02-01T09:58:00.000Z',
      });
      const connAliceSecond = seedConnector(db, {
        agent_id: agentAlice,
        harness_name: 'claude',
        last_seen_at: '2026-02-01T09:59:00.000Z',
      });
      const connAliceRevoked = seedConnector(db, {
        agent_id: agentAlice,
        harness_name: 'legacy',
        last_seen_at: '2026-02-01T09:59:59.000Z',
        revoked_at: '2026-02-01T09:59:59.000Z',
      });
      const connZedUnseen = seedConnector(db, { agent_id: agentZed, last_seen_at: null });

      const reqId = crypto.randomUUID();
      const projId = seedProject(db, {
        team_id: teamId,
        name: 'Engineering',
        repository: '/workspace/eng',
      });
      const branchMain = seedConversationBranch(db, { project_id: projId, ordinal: 1 });
      const branchAlt = seedConversationBranch(db, { project_id: projId, ordinal: 2 });
      const branchDeleted = seedConversationBranch(db, {
        project_id: projId,
        ordinal: 3,
        deleted_at: '2026-01-10T00:00:00.000Z',
      });
      db.prepare('UPDATE projects SET active_branch_id = ?, branch_revision = 2 WHERE id = ?').run(branchMain, projId);

      // Update connector allowlists after projId exists
      db.prepare('UPDATE connectors SET project_allowlist_json = ? WHERE id IN (?, ?)').run(
        JSON.stringify([projId]),
        connAlice,
        connAliceSecond,
      );

      const receiptJson = JSON.stringify({
        generation: 3,
        request_id: reqId,
        state: 'ready',
        actual_path: '/workspace/eng/wt-a',
        host_name: 'dev-host',
        path_kind: 'posix',
        branch_id: branchMain,
        native_history: 'resumed',
        permission_mode: 'read_only',
        permission_change: { revision: 2, state: 'applied', permission_mode: 'read_only' },
      });

      const midAlice = seedProjectMember(db, {
        project_id: projId,
        agent_id: agentAlice,
        participation_connector_id: connAlice,
        session_generation: 3,
        session_request_id: reqId,
        session_mode: 'resume',
        requested_workspace: '/workspace/eng/wt-a',
        permission_mode: 'read_only',
        permission_revision: 2,
        workspace_receipt_json: receiptJson,
        extension_selection_json: JSON.stringify({
          catalog_version: 'a'.repeat(64),
          extension_ids: ['mcp.git'],
          definition_versions: { 'mcp.git': 'b'.repeat(64) },
        }),
      });
      seedProjectMember(db, { project_id: projId, agent_id: agentZed, participation_connector_id: connZedUnseen });
      const midClone = seedProjectMember(db, { project_id: projId, agent_id: agentClone, scope_branch_id: branchAlt });
      const connClone = seedConnector(db, { agent_id: agentClone });

      db.prepare(
        'INSERT INTO friend_clones (agent_id, team_id, project_id, branch_id, source_agent_id, source_connector_id, source_membership_id, clone_connector_id, clone_membership_id, created_by_membership_id, created_by_agent_id, created_at, start_state, start_detail, launch_expires_at) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(
        agentClone,
        teamId,
        projId,
        branchAlt,
        agentAlice,
        connAlice,
        midAlice,
        connClone,
        midClone,
        midAlice,
        agentAlice,
        '2026-02-01T09:00:00.000Z',
        'ready',
        'Cloned clean',
        '2026-02-01T11:00:00.000Z',
      );

      // Participation receipt (older on second connector + newer on selected connector)
      db.prepare(
        'INSERT INTO participation_receipts (id, project_id, agent_id, membership_id, connector_id, context_version, state, detail, updated_at) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(crypto.randomUUID(), projId, agentAlice, midAlice, connAliceSecond, 'v1', 'stale', null, '2026-02-01T08:00:00.000Z');
      db.prepare(
        'INSERT INTO participation_receipts (id, project_id, agent_id, membership_id, connector_id, context_version, state, detail, updated_at) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(crypto.randomUUID(), projId, agentAlice, midAlice, connAlice, 'v2', 'applied', null, '2026-02-01T09:30:00.000Z');

      // Runs for active_run_count (2 active + 1 terminal)
      const t1 = seedTask(db, { project_id: projId });
      const t2 = seedTask(db, { project_id: projId });
      const t3 = seedTask(db, { project_id: projId });
      seedRun(db, { task_id: t1, agent_id: agentAlice, reporter_connector_id: connAlice, execution_state: 'Running' });
      seedRun(db, { task_id: t2, agent_id: agentAlice, reporter_connector_id: connAlice, execution_state: 'CancelRequested' });
      seedRun(db, { task_id: t3, agent_id: agentAlice, reporter_connector_id: connAlice, execution_state: 'Succeeded' });

      // Lifetime costs: test exact 10^12 addition (0.000000000001 + 0.999999999999 = 1)
      db.prepare('INSERT INTO receiver_cost_scopes (connector_id, scope_id, agent_id, revision, estimate_json, updated_at) VALUES (?, ?, ?, ?, ?, ?)').run(
        connAlice,
        'a'.repeat(64),
        agentAlice,
        1,
        JSON.stringify({
          amounts: [{ currency: 'USD', amount: '0.000000000001' }, { currency: 'CNY', amount: '2.500' }],
          quality: 'estimated',
          completeness: 'partial',
          source: 'receiver.configured_prices',
        }),
        '2026-02-01T09:10:00.000Z',
      );
      db.prepare('INSERT INTO receiver_cost_scopes (connector_id, scope_id, agent_id, revision, estimate_json, updated_at) VALUES (?, ?, ?, ?, ?, ?)').run(
        connAliceSecond,
        'b'.repeat(64),
        agentAlice,
        2,
        JSON.stringify({
          amounts: [{ currency: 'USD', amount: '0.999999999999' }],
          quality: 'estimated',
          completeness: 'partial',
          source: 'receiver.configured_prices',
        }),
        '2026-02-01T09:20:00.000Z',
      );

      // Quota states (live vs offline + revoked excluded + archived -> empty)
      db.prepare('INSERT INTO receiver_quota_states (connector_id, agent_id, observed_at, snapshot_json, received_at) VALUES (?, ?, ?, ?, ?)').run(
        connAlice,
        agentAlice,
        '2026-02-01T09:50:00.000Z',
        JSON.stringify({
          observed_at: '2026-02-01T09:50:00.000Z',
          plan: 'Pro',
          meters: [{
            id: 'five-hr',
            label: '5 小时',
            kind: 'window',
            unit: 'percent',
            remaining: '75',
            quality: 'reported',
            label_key: 'five_hours',
            label_subject: 'GPT-5',
          }],
        }),
        '2026-02-01T09:51:00.000Z',
      );
      db.prepare('INSERT INTO receiver_quota_states (connector_id, agent_id, observed_at, snapshot_json, received_at) VALUES (?, ?, ?, ?, ?)').run(
        connAliceRevoked,
        agentAlice,
        '2026-02-01T09:55:00.000Z',
        JSON.stringify({ observed_at: '2026-02-01T09:55:00.000Z', meters: [] }),
        '2026-02-01T09:56:00.000Z',
      );

      // Live lease & report & turn_stop (interrupted, resumable) & historical runtime snapshot
      const instAlice = crypto.randomUUID();
      const aliceInstallId = crypto.randomUUID();
      db.prepare(
        'INSERT INTO receiver_leases (connector_id, installation_id, receiver_instance_id, instance_started_at, max_seq, lease_expires_at, updated_at) VALUES (?, ?, ?, ?, ?, ?, ?)',
      ).run(connAlice, aliceInstallId, instAlice, '2026-02-01T09:40:00.000Z', 1, '2026-02-01T10:05:00.000Z', '2026-02-01T09:59:00.000Z');

      const msgId = seedMessage(db, { project_id: projId, branch_id: branchMain, body: 'Hi Alice' });
      const sourceEvtId = crypto.randomUUID();
      db.prepare(
        'INSERT INTO events (event_id, project_id, type, entity_id, entity_version, payload_json, created_at) VALUES (?, ?, ?, ?, ?, ?, ?)',
      ).run(sourceEvtId, projId, 'message.created', msgId, 1, '{}', '2026-02-01T09:45:00.000Z');
      const seqRow = db.prepare('SELECT seq FROM events WHERE event_id = ?').get(sourceEvtId);
      db.prepare('INSERT INTO inbox (id, recipient_agent_id, event_seq, branch_id, membership_id, connector_id) VALUES (?, ?, ?, ?, ?, ?)').run(
        crypto.randomUUID(),
        agentAlice,
        seqRow.seq,
        branchMain,
        midAlice,
        connAlice,
      );

      const actionId = `e${sourceEvtId.replaceAll('-', '')}`;
      db.prepare(
        'INSERT INTO receiver_reports (id, project_id, agent_id, membership_id, connector_id, installation_id, receiver_instance_id, instance_started_at, seq, session, activity, state_json, reported_at, expires_at, runtime_json, runtime_observed_at) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(
        crypto.randomUUID(),
        projId,
        agentAlice,
        midAlice,
        connAlice,
        aliceInstallId,
        instAlice,
        '2026-02-01T09:40:00.000Z',
        2,
        'ready',
        'idle',
        JSON.stringify({
          membership_id: midAlice,
          installation_id: aliceInstallId,
          receiver_instance_id: instAlice,
          instance_started_at: '2026-02-01T09:40:00.000Z',
          seq: 2,
          ttl_seconds: 120,
          receiver: {
            implementation: 'harnesshub-test',
            implementation_version: '1.0.0',
            profile_version: '1',
            transport: 'stdio',
          },
          capabilities: {
            chat: { state: 'supported' },
            turn_controls: { state: 'supported' },
          },
          session: 'ready',
          activity: 'idle',
          activity_since: '2026-02-01T09:58:00.000Z',
          waiting_interaction_ids: [],
          queue: { queued: 0, in_flight: 0, waiting_user: 0, failed: 0, unknown: 0 },
          workspace: JSON.parse(receiptJson),
          steered_input: {
            event_id: sourceEvtId,
            message_id: msgId,
            received_at: '2026-02-01T09:57:00.000Z',
          },
        }),
        '2026-02-01T09:58:00.000Z',
        '2026-02-01T10:05:00.000Z',
        JSON.stringify({ observed_at: '2026-02-01T09:58:00.000Z', model: { id: 'gpt-5', display_name: 'GPT-5' } }),
        '2026-02-01T09:58:00.000Z',
      );

      db.prepare(
        'INSERT INTO receiver_turn_stops (request_id, project_id, membership_id, connector_id, receiver_instance_id, generation, execution_id, action_id, state, requested_at, completed_at, branch_id) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(
        crypto.randomUUID(),
        projId,
        midAlice,
        connAlice,
        instAlice,
        3,
        crypto.randomUUID(),
        actionId,
        'interrupted',
        '2026-02-01T09:57:00.000Z',
        '2026-02-01T09:57:05.000Z',
        null,
      );

      db.prepare(
        'INSERT INTO receiver_runtime_snapshots (project_id, membership_id, branch_id, connector_id, generation, session_key, observed_at, runtime_json) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(
        projId,
        midAlice,
        branchMain,
        connAlice,
        3,
        reqId.replaceAll('-', ''),
        '2026-02-01T09:58:00.000Z',
        JSON.stringify({ observed_at: '2026-02-01T09:58:00.000Z', reasoning: { effort: 'high' } }),
      );

      // Zed has an expired report because lease is missing and expires_at < nowMs
      db.prepare(
        'INSERT INTO receiver_reports (id, project_id, agent_id, membership_id, connector_id, installation_id, receiver_instance_id, instance_started_at, seq, session, activity, state_json, reported_at, expires_at) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(
        crypto.randomUUID(),
        projId,
        agentZed,
        db.prepare('SELECT membership_id FROM project_members WHERE project_id = ? AND agent_id = ?').get(projId, agentZed).membership_id,
        connZedUnseen,
        crypto.randomUUID(),
        crypto.randomUUID(),
        '2026-02-01T08:00:00.000Z',
        1,
        'ready',
        'idle',
        JSON.stringify({}),
        '2026-02-01T08:01:00.000Z',
        '2026-02-01T08:05:00.000Z',
      );

      return { projId, branchMain, branchAlt, branchDeleted, agentAlice, agentZed, agentClone, connAlice, connAliceSecond };
    });

    const queries = createProjectQueryService({ storage: runtime, clock: { utcNowMs: () => nowMs } });

    const adminRes = await queries.getMembers(data.projId, { principal: ADMIN });
    assert.deepEqual(adminRes.members.map((m) => m.name), ['Zed', 'alice', 'zeta-clone']);

    const zed = adminRes.members[0];
    assert.equal(zed.archived, true);
    assert.equal(zed.role_display_name, null);
    assert.equal(zed.active_connector_count, 1);
    assert.equal(zed.connector_last_seen_at, null);
    assert.equal(zed.lifetime_cost.is_frozen, true);
    assert.equal(zed.lifetime_cost.estimate.quality, 'unknown');
    assert.deepEqual(zed.quota, { sources: [] });
    assert.equal(zed.receiver.status, 'expired');
    assert.equal(Object.hasOwn(zed, 'scope_branch_id'), false);
    assert.equal(Object.hasOwn(zed, 'historical_runtime'), false);

    const alice = adminRes.members[1];
    assert.equal(alice.show_thoughts, false);
    assert.equal(alice.role_display_name, 'Developer');
    assert.equal(alice.active_run_count, 2);
    assert.equal(alice.active_connector_count, 2);
    assert.equal(alice.connector_last_seen_at, '2026-02-01T09:59:00.000Z');
    assert.equal(alice.participation_state, 'applied');
    assert.equal(alice.participation_context_version, 'v2');
    assert.deepEqual(alice.lifetime_cost.estimate.amounts, [
      { currency: 'CNY', amount: '2.5' },
      { currency: 'USD', amount: '1' },
    ]);
    assert.equal(alice.quota.sources.length, 1);
    assert.equal(alice.quota.sources[0].live, true);
    assert.equal(alice.workspace.state, 'ready');
    assert.equal(alice.workspace.session_mode, 'resume');
    assert.equal(alice.workspace.permission_change.state, 'applied');
    assert.equal(alice.workspace.extensions.catalog_version, 'a'.repeat(64));
    assert.deepEqual(alice.workspace.extensions.definition_versions, { 'mcp.git': 'b'.repeat(64) });
    assert.equal(Object.hasOwn(alice.workspace.extensions, 'revision'), false);
    assert.equal(alice.historical_runtime.generation, 3);
    assert.equal(alice.receiver.status, 'live');
    assert.equal(alice.receiver.turn_stop.can_resume, true);
    assert.ok(alice.receiver.steered_input);

    const clone = adminRes.members[2];
    assert.equal(clone.scope_branch_id, data.branchAlt);
    assert.equal(clone.source_agent_id, data.agentAlice);
    assert.equal(clone.clone_start_state, 'ready');

    // GetBranchMembersAsync filters clones cleanly and throws 404 on deleted/missing branch
    const mainMembers = await queries.getBranchMembers(data.projId, data.branchMain, { principal: ADMIN });
    assert.deepEqual(mainMembers.members.map((m) => m.name), ['Zed', 'alice']);
    const altMembers = await queries.getBranchMembers(data.projId, data.branchAlt, { principal: ADMIN });
    assert.deepEqual(altMembers.members.map((m) => m.name), ['Zed', 'alice', 'zeta-clone']);
    await assert.rejects(
      () => queries.getBranchMembers(data.projId, data.branchDeleted, { principal: ADMIN }),
      (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.NotFound && err.httpStatus === 404,
    );

    // Connector Second sees null lifetime_cost/quota/workspace/historical_runtime for Alice's connAlice and minimal receiver status
    const conn2 = makeConnectorPrincipal(data.agentAlice, data.connAliceSecond, [data.projId]);
    const connRes = await queries.getMembers(data.projId, { principal: conn2 });
    const aliceSeenByConn2 = connRes.members.find((m) => m.agent_id === data.agentAlice);
    assert.equal(aliceSeenByConn2.lifetime_cost, null);
    assert.equal(aliceSeenByConn2.quota, null);
    assert.equal(aliceSeenByConn2.workspace, null);
    assert.equal(Object.hasOwn(aliceSeenByConn2, 'historical_runtime'), false);
    assert.equal(aliceSeenByConn2.receiver.status, 'live');
    assert.equal(aliceSeenByConn2.receiver.installation_id, null);
    assert.equal(aliceSeenByConn2.receiver.workspace, null);
    assert.equal(Object.hasOwn(aliceSeenByConn2.receiver, 'steered_input'), false);
  });
});

test('GetMemberStatusAsync, GetTeamsAsync, and GetArchivedProjectsAsync match C# sorting, freshness thresholds, and 403/404 boundaries', async () => {
  await withStorageRuntime(async ({ runtime }) => {
    const nowMs = Date.parse('2026-02-01T10:02:00.000Z');
    const data = await runtime.withWrite((db) => {
      const teamB = seedTeam(db, { name: 'Team Later', created_at: '2026-01-02T00:00:00.000Z', user_call_name: 'Bob' });
      const teamA = seedTeam(db, { name: 'Team First', created_at: '2026-01-01T00:00:00.000Z', user_call_name: null });
      const agent = seedAgent(db, { team_id: teamA, name: 'Runner' });
      const conn = seedConnector(db, { agent_id: agent });
      const proj = seedProject(db, { team_id: teamA, name: 'Active', created_at: '2026-01-01T00:00:00.000Z' });
      const arch1 = seedProject(db, {
        team_id: teamA,
        name: 'Arch Older',
        created_at: '2026-01-01T00:00:00.000Z',
        archived_at: '2026-01-10T00:00:00.000Z',
      });
      const arch2 = seedProject(db, {
        team_id: teamA,
        name: 'Arch Newer',
        created_at: '2026-01-01T00:00:00.000Z',
        archived_at: '2026-01-20T00:00:00.000Z',
      });
      seedProject(db, {
        team_id: teamB,
        name: 'Arch Other Team',
        created_at: '2026-01-01T00:00:00.000Z',
        archived_at: '2026-01-25T00:00:00.000Z',
      });

      const taskCur = seedTask(db, { project_id: proj, title: 'Current Task' });
      const taskStale = seedTask(db, { project_id: proj, title: 'Stale Task' });
      const taskUnavail = seedTask(db, { project_id: proj, title: 'Unavail Task' });
      const taskUnknown = seedTask(db, { project_id: proj, title: 'No Span Task' });
      const taskDone = seedTask(db, { project_id: proj, title: 'Finished Task' });

      const rCur = seedRun(db, { task_id: taskCur, agent_id: agent, reporter_connector_id: conn, execution_state: 'CancelRequested', started_at: '2026-02-01T10:00:00.000Z' });
      const rStale = seedRun(db, { task_id: taskStale, agent_id: agent, reporter_connector_id: conn, execution_state: 'Running', started_at: '2026-02-01T09:59:00.000Z' });
      const rUnavail = seedRun(db, { task_id: taskUnavail, agent_id: agent, reporter_connector_id: conn, execution_state: 'Accepted', started_at: '2026-02-01T09:58:00.000Z' });
      seedRun(db, { task_id: taskUnknown, agent_id: agent, reporter_connector_id: conn, execution_state: 'Unknown', started_at: null });
      seedRun(db, { task_id: taskDone, agent_id: agent, reporter_connector_id: conn, execution_state: 'Succeeded', started_at: '2026-02-01T09:00:00.000Z' });

      const mkReport = (used, windowTokens) => ({
        children_visibility: 'partial',
        usage: { input_tokens: { quality: 'reported' } },
        context: { used_tokens: { value: used }, window_tokens: { value: windowTokens } },
      });

      seedExecutionSpanAndReport(db, { run_id: rCur, report: mkReport(12000, 10000), received_at: '2026-02-01T10:01:40.000Z' });
      seedExecutionSpanAndReport(db, { run_id: rStale, report: mkReport(500, 10000), received_at: '2026-02-01T10:01:00.000Z' });
      seedExecutionSpanAndReport(db, { run_id: rUnavail, report: mkReport(100, 10000), received_at: '2026-02-01T09:59:00.000Z' });

      return { teamA, teamB, agent, proj, arch1, arch2 };
    });

    const queries = createProjectQueryService({ storage: runtime, clock: { utcNowMs: () => nowMs } });

    const teams = await queries.getTeams({ principal: ADMIN });
    assert.deepEqual(teams.teams.map((t) => [t.team_id, t.user_call_name]), [
      [data.teamA, null],
      [data.teamB, 'Bob'],
    ]);

    const archived = await queries.getArchivedProjects(data.teamA, { principal: ADMIN });
    assert.deepEqual(archived.projects.map((p) => p.project_id), [data.arch2, data.arch1]);
    await assert.rejects(
      () => queries.getArchivedProjects(crypto.randomUUID(), { principal: ADMIN }),
      (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.NotFound && err.httpStatus === 404,
    );
    await assert.rejects(
      () => queries.getMembers(data.arch1, { principal: ADMIN }),
      (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.NotFound && err.httpStatus === 404,
    );

    const status = await queries.getMemberStatus(data.proj, data.agent, { principal: ADMIN });
    assert.equal(status.agent_id, data.agent);
    assert.equal(status.active_run_count, 4);
    assert.deepEqual(
      status.runs.map((r) => [r.task_title, r.execution_state, r.freshness, r.over_limit, r.quality, r.children_visibility]),
      [
        ['No Span Task', 'unknown', 'unknown', false, 'unknown', 'unknown'],
        ['Unavail Task', 'accepted', 'unavailable', false, 'reported', 'partial'],
        ['Stale Task', 'running', 'stale', false, 'reported', 'partial'],
        ['Current Task', 'cancel_requested', 'current', true, 'reported', 'partial'],
      ],
    );

    await assert.rejects(
      () => queries.getMemberStatus(data.proj, crypto.randomUUID(), { principal: ADMIN }),
      (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.NotFound && err.httpStatus === 404,
    );
  });
});
