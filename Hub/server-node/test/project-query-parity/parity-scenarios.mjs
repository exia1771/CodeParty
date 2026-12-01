/**
 * Synthetic SQLite scenario builders for C# <-> Node project/member/team query parity.
 */
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { DatabaseSync } from 'node:sqlite';

import { DESKTOP_PROTOCOL } from '../../src/contracts/constants.mjs';
import { applyMigrations } from '../../src/storage/migrations/index.mjs';
import { WorkerStorageRuntime } from '../../src/storage/runtime/index.mjs';
import {
  EMPTY_GUID,
  seedAgent,
  seedConnector,
  seedConversationBranch,
  seedExecutionSpanAndReport,
  seedMessage,
  seedProject as baseSeedProject,
  seedProjectMember,
  seedRun,
  seedTask,
  seedTeam,
  seedTeamRole,
} from '../project-queries/helpers.mjs';
import { createIsolatedStorageOptions } from './parity-harness.mjs';

function seedProject(db, options = {}) {
  return baseSeedProject(db, { active_branch_id: EMPTY_GUID, ...options });
}

export function buildValidReceiverReportState({
  membershipId,
  installationId = crypto.randomUUID(),
  receiverInstanceId = crypto.randomUUID(),
  instanceStartedAt = '2026-02-01T09:40:00.000Z',
  seq = 1,
  ttlSeconds = 120,
  session = 'ready',
  activity = 'idle',
  activitySince = '2026-02-01T09:58:00.000Z',
  waitingInteractionIds = [],
  includeWaitingIds = true,
  queue = { queued: 0, in_flight: 0, waiting_user: 0, failed: 0, unknown: 0 },
  workspace = null,
  activeTurn = undefined,
  steeredInput = undefined,
  lastReceivedEventSeq = null,
  lastHandledEventSeq = null,
  lastOutcome = null,
  error = null,
  runtime = null,
  capabilities = {
    chat: { state: 'supported', reason: null },
    turn_controls: { state: 'supported' },
  },
  receiver = {
    implementation: 'harnesshub-test',
    implementation_version: '1.0.0',
    profile_id: 'codex',
    profile_version: '1',
    agent_name: 'Codex',
    agent_version: '0.1.0',
    transport: 'stdio',
    protocol_version: '1',
  },
} = {}) {
  const payload = {
    membership_id: membershipId,
    installation_id: installationId,
    receiver_instance_id: receiverInstanceId,
    instance_started_at: instanceStartedAt,
    seq,
    ttl_seconds: ttlSeconds,
    receiver,
    capabilities,
    session,
    activity,
    activity_since: activitySince,
    queue,
    last_received_event_seq: lastReceivedEventSeq,
    last_handled_event_seq: lastHandledEventSeq,
    last_outcome: lastOutcome,
    error,
    workspace,
    runtime,
  };
  if (includeWaitingIds) payload.waiting_interaction_ids = waitingInteractionIds;
  if (activeTurn !== undefined) payload.active_turn = activeTurn;
  if (steeredInput !== undefined) payload.steered_input = steeredInput;
  return payload;
}

export function buildValidRuntimeReport({
  reportId = crypto.randomUUID(),
  runId,
  spanId,
  seq = 1,
  observedAt = '2026-02-01T10:01:30.000Z',
  usageGroupId = 'ug-1',
  usedTokens = 500,
  windowTokens = 10000,
  inputQuality = 'reported',
  childrenVisibility = 'partial',
  costAmount = '0.01',
  costCurrency = 'USD',
} = {}) {
  return {
    contract_version: '1.0',
    report_id: reportId,
    run_id: runId,
    span_id: spanId,
    seq,
    observed_at: observedAt,
    usage_group_id: usageGroupId,
    model: {
      provider: 'openai',
      id: 'gpt-5',
      display_name: 'GPT-5',
      basis: 'effective',
      source: 'native',
    },
    reasoning: {
      effort_raw: 'high',
      basis: 'effective',
      source: 'native',
    },
    activity: {
      state: 'working',
      summary: 'Executing parity check',
    },
    context: {
      used_tokens: { value: usedTokens, quality: 'reported', source: 'native' },
      window_tokens: { value: windowTokens, quality: 'reported', source: 'native' },
      basis: 'exact_window',
      compaction_count: 0,
      public_summary: null,
    },
    usage: {
      coverage: 'self',
      input_tokens: { value: 100, quality: inputQuality, source: 'native' },
      output_tokens: { value: 50, quality: 'reported', source: 'native' },
      cached_input_tokens: { value: 10, quality: 'reported', source: 'native' },
      reasoning_output_tokens: { value: 5, quality: 'reported', source: 'native' },
    },
    cost: {
      amount: costAmount,
      currency: costCurrency,
      quality: 'estimated',
      coverage: 'self',
      basis: 'configured',
      source: 'native',
    },
    children_visibility: childrenVisibility,
  };
}

function seedAccessToken(db, connectorId, plaintextToken) {
  const digest = crypto.createHash('sha256').update(plaintextToken, 'utf8').digest('hex');
  db.prepare(
    'INSERT INTO access_tokens (id, connector_id, token_digest, expires_at, revoked_at) VALUES (?, ?, ?, NULL, NULL)',
  ).run(crypto.randomUUID(), connectorId, digest);
}

const ALL_CAPABILITY_HEADERS = Object.freeze({
  [DESKTOP_PROTOCOL.headers.receiverGroupWorkflows]: DESKTOP_PROTOCOL.version,
  [DESKTOP_PROTOCOL.headers.conversationFeatures]: DESKTOP_PROTOCOL.version,
  [DESKTOP_PROTOCOL.headers.receiverDisplayMetadata]: DESKTOP_PROTOCOL.version,
});

export async function createCoreProjectsScenario(rootTempDir) {
  const dataDir = path.join(rootTempDir, 'scenario-core');
  fs.mkdirSync(dataDir, { recursive: true });
  const nowIso = '2026-02-01T10:00:00.000Z';

  const runtime = new WorkerStorageRuntime({
    dataDir,
    tenantId: crypto.randomUUID(),
    ...createIsolatedStorageOptions(),
  });
  await runtime.start();

  const ids = await runtime.withWrite((db) => {
    // Seed Team Later BEFORE Team First to prove ordering is by created_at ASC, not insert order.
    const teamB = seedTeam(db, {
      name: 'Team Later',
      created_at: '2026-01-02T00:00:00.000Z',
      user_call_name: 'Bob',
    });
    const teamA = seedTeam(db, {
      name: 'Team First',
      created_at: '2026-01-01T00:00:00.000Z',
      user_call_name: null,
    });

    const agentA = seedAgent(db, { team_id: teamA, name: 'Alice' });
    const agentB = seedAgent(db, { team_id: teamA, name: 'Bob', archived: 1 });
    const agentC = seedAgent(db, { team_id: teamA, name: 'Carol' });
    const agentOther = seedAgent(db, { team_id: teamB, name: 'Other' });

    const connA1Token = 'hhc.parity.conna1.' + 'a'.repeat(32);
    const connA1 = seedConnector(db, {
      agent_id: agentA,
      project_allowlist: [],
      last_seen_at: nowIso,
    });
    seedAccessToken(db, connA1, connA1Token);

    const connA2 = seedConnector(db, {
      agent_id: agentA,
      project_allowlist: [],
      last_seen_at: nowIso,
    });
    const connB = seedConnector(db, {
      agent_id: agentB,
      project_allowlist: [],
      last_seen_at: nowIso,
    });

    // 1. Live unlocked group with custom flags, branch ordinal 1, 2 messages across 2 branches
    const g1 = seedProject(db, {
      team_id: teamA,
      name: 'Group One',
      repository: '/repos/one',
      default_branch: 'develop',
      avatar_ref: 'avatar:11111111111111111111111111111111.png',
      dispatch_paused: 1,
      version: 3,
      created_at: '2026-01-01T00:00:01.000Z',
      execution_approval: 'required',
      review_policy: 'independent',
      pinned_at: '2026-01-05T00:00:00.000Z',
      hidden_at: '2026-01-06T00:00:00.000Z',
      notify_unmentioned_members: 1,
      allow_harness_acceptance_requests: 0,
      switch_harness_on_branch_view: 1,
      idle_close_minutes: 15,
      branch_revision: 1,
    });
    const b1 = seedConversationBranch(db, { project_id: g1, ordinal: 1 });
    const b1Alt = seedConversationBranch(db, { project_id: g1, ordinal: 2 });
    db.prepare('UPDATE projects SET active_branch_id = ? WHERE id = ?').run(b1, g1);
    seedProjectMember(db, { project_id: g1, agent_id: agentA, participation_connector_id: connA1 });
    seedProjectMember(db, { project_id: g1, agent_id: agentC });
    seedMessage(db, { project_id: g1, branch_id: b1, body: 'm1' });
    seedMessage(db, { project_id: g1, branch_id: b1Alt, body: 'm2' });

    // 2. Locked group with active_branch ordinal 2 & task_history (redacted for connector)
    const gLocked = seedProject(db, {
      team_id: teamA,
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

    // 3. Direct conversation with EMPTY_GUID branch_id and branch_revision = 0
    const dm = seedProject(db, {
      team_id: teamA,
      name: 'Alice DM',
      conversation_kind: 'direct',
      direct_agent_id: agentA,
      created_at: '2026-01-01T00:00:03.000Z',
      active_branch_id: EMPTY_GUID,
      branch_revision: 0,
    });
    seedProjectMember(db, { project_id: dm, agent_id: agentA, participation_connector_id: connA1 });

    // 4. Task conversation under g1 with live responding turn (no stop) -> counts toward active_task_conversation_count
    const rootTaskScopeLive = seedTask(db, { project_id: g1, title: 'Delegated Root Live', state: 'Running' });
    const taskScopeLive = seedProject(db, {
      team_id: teamA,
      name: 'Task Scope Live',
      conversation_kind: 'task',
      group_project_id: g1,
      root_task_id: rootTaskScopeLive,
      task_description: 'Delegated work description',
      task_history: 'Ordinal 1 task history',
      task_directory_unavailable: 1,
      created_at: '2026-01-01T00:00:04.000Z',
      branch_revision: 1,
    });
    const tb1 = seedConversationBranch(db, { project_id: taskScopeLive, ordinal: 1 });
    db.prepare('UPDATE projects SET active_branch_id = ? WHERE id = ?').run(tb1, taskScopeLive);
    const reqLiveId = crypto.randomUUID();
    const taskMemberMid = seedProjectMember(db, {
      project_id: taskScopeLive,
      agent_id: agentA,
      participation_connector_id: connA1,
      session_generation: 1,
      session_request_id: reqLiveId,
    });
    const instLiveId = crypto.randomUUID();
    const liveInstallId = crypto.randomUUID();
    db.prepare(
      'INSERT INTO receiver_leases (connector_id, installation_id, receiver_instance_id, instance_started_at, max_seq, lease_expires_at, updated_at) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?)',
    ).run(connA1, liveInstallId, instLiveId, '2026-02-01T09:50:00.000Z', 1, '2026-02-01T10:05:00.000Z', '2026-02-01T09:59:00.000Z');
    const liveExecId = crypto.randomUUID();
    const liveActionId = `e${crypto.randomUUID().replaceAll('-', '')}`;
    db.prepare(
      'INSERT INTO receiver_reports (id, project_id, agent_id, membership_id, connector_id, installation_id, receiver_instance_id, instance_started_at, seq, session, activity, state_json, reported_at, expires_at) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(
      crypto.randomUUID(),
      taskScopeLive,
      agentA,
      taskMemberMid,
      connA1,
      liveInstallId,
      instLiveId,
      '2026-02-01T09:50:00.000Z',
      1,
      'ready',
      'responding',
      JSON.stringify(buildValidReceiverReportState({
        membershipId: taskMemberMid,
        installationId: liveInstallId,
        receiverInstanceId: instLiveId,
        seq: 1,
        session: 'ready',
        activity: 'responding',
        queue: { queued: 0, in_flight: 1, waiting_user: 0, failed: 0, unknown: 0 },
        workspace: {
          generation: 1,
          request_id: reqLiveId,
          state: 'ready',
          actual_path: '/repos/one',
          host_name: 'parity-host',
          path_kind: 'posix',
          branch_id: tb1,
          native_history: 'new',
        },
        activeTurn: {
          execution_id: liveExecId,
          action_id: liveActionId,
          started_at: '2026-02-01T09:59:30.000Z',
        },
      })),
      '2026-02-01T09:59:30.000Z',
      '2026-02-01T10:05:00.000Z',
    );

    // 5. Task conversation under g1 with active turn BUT matching interrupted turn_stop -> must NOT count
    const rootTaskScopeStopped = seedTask(db, { project_id: g1, title: 'Delegated Root Stopped', state: 'Running' });
    const taskScopeStopped = seedProject(db, {
      team_id: teamA,
      name: 'Task Scope Stopped',
      conversation_kind: 'task',
      group_project_id: g1,
      root_task_id: rootTaskScopeStopped,
      created_at: '2026-01-01T00:00:04.500Z',
      branch_revision: 1,
    });
    const tbStopped = seedConversationBranch(db, { project_id: taskScopeStopped, ordinal: 2 });
    db.prepare('UPDATE projects SET active_branch_id = ? WHERE id = ?').run(tbStopped, taskScopeStopped);
    const reqStoppedId = crypto.randomUUID();
    const stoppedMid = seedProjectMember(db, {
      project_id: taskScopeStopped,
      agent_id: agentA,
      participation_connector_id: connA1,
      session_generation: 1,
      session_request_id: reqStoppedId,
    });
    const stopExecId = crypto.randomUUID();
    const stopActionId = `e${crypto.randomUUID().replaceAll('-', '')}`;
    db.prepare(
      'INSERT INTO receiver_reports (id, project_id, agent_id, membership_id, connector_id, installation_id, receiver_instance_id, instance_started_at, seq, session, activity, state_json, reported_at, expires_at) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(
      crypto.randomUUID(),
      taskScopeStopped,
      agentA,
      stoppedMid,
      connA1,
      liveInstallId,
      instLiveId,
      '2026-02-01T09:50:00.000Z',
      2,
      'ready',
      'responding',
      JSON.stringify(buildValidReceiverReportState({
        membershipId: stoppedMid,
        installationId: liveInstallId,
        receiverInstanceId: instLiveId,
        seq: 2,
        session: 'ready',
        activity: 'responding',
        queue: { queued: 0, in_flight: 1, waiting_user: 0, failed: 0, unknown: 0 },
        workspace: {
          generation: 1,
          request_id: reqStoppedId,
          state: 'ready',
          actual_path: '/repos/one',
          host_name: 'parity-host',
          path_kind: 'posix',
          branch_id: tbStopped,
          native_history: 'new',
        },
        activeTurn: {
          execution_id: stopExecId,
          action_id: stopActionId,
          started_at: '2026-02-01T09:59:35.000Z',
        },
      })),
      '2026-02-01T09:59:35.000Z',
      '2026-02-01T10:05:00.000Z',
    );
    db.prepare(
      'INSERT INTO receiver_turn_stops (request_id, project_id, membership_id, connector_id, receiver_instance_id, generation, execution_id, action_id, state, requested_at, completed_at, branch_id) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(
      crypto.randomUUID(),
      taskScopeStopped,
      stoppedMid,
      connA1,
      instLiveId,
      1,
      stopExecId,
      stopActionId,
      'interrupted',
      '2026-02-01T09:59:40.000Z',
      '2026-02-01T09:59:45.000Z',
      null,
    );

    // 6. Direct running root + child running run (counts as 1), plus Accepted / Completed / Archived roots (must NOT count)
    const rootRunTask = seedTask(db, { project_id: g1, title: 'Executing Root', state: 'Running' });
    const childRunTask = seedTask(db, {
      project_id: g1,
      parent_task_id: rootRunTask,
      root_task_id: rootRunTask,
      title: 'Executing Child',
      state: 'Running',
    });
    seedRun(db, { task_id: rootRunTask, agent_id: agentA, reporter_connector_id: connA1, execution_state: 'Running' });
    seedRun(db, { task_id: childRunTask, agent_id: agentC, reporter_connector_id: connA1, execution_state: 'Running' });

    const idleRoot = seedTask(db, { project_id: g1, title: 'Accepted Only', state: 'Ready' });
    seedRun(db, { task_id: idleRoot, agent_id: agentA, reporter_connector_id: connA1, execution_state: 'Accepted' });

    const completedRoot = seedTask(db, { project_id: g1, title: 'Completed Root', state: 'Completed' });
    seedRun(db, { task_id: completedRoot, agent_id: agentA, reporter_connector_id: connA1, execution_state: 'Running' });

    const archivedRoot = seedTask(db, {
      project_id: g1,
      title: 'Archived Root',
      state: 'Running',
      archived_at: '2026-01-12T00:00:00.000Z',
    });
    seedRun(db, { task_id: archivedRoot, agent_id: agentA, reporter_connector_id: connA1, execution_state: 'Running' });

    // Task-archived task conversation -> excluded from active count
    const archTaskRoot = seedTask(db, { project_id: g1, title: 'Task Archived Scope Root', state: 'Running' });
    const archivedTaskScope = seedProject(db, {
      team_id: teamA,
      name: 'Archived Task Scope',
      conversation_kind: 'task',
      group_project_id: g1,
      root_task_id: archTaskRoot,
      task_archived_at: '2026-01-20T00:00:00.000Z',
      created_at: '2026-01-01T00:00:04.700Z',
    });
    seedRun(db, { task_id: archTaskRoot, agent_id: agentA, reporter_connector_id: connA1, execution_state: 'Running' });
    seedProjectMember(db, { project_id: archivedTaskScope, agent_id: agentA, participation_connector_id: connA1 });

    // 7. Archived projects for GetArchivedProjectsAsync (including same archived_at tie-break!)
    const archOld = seedProject(db, {
      team_id: teamA,
      name: 'Arch Oldest',
      created_at: '2026-01-01T00:00:00.500Z',
      archived_at: '2026-01-15T00:00:00.000Z',
      receivers_locked: 1,
    });
    seedProjectMember(db, { project_id: archOld, agent_id: agentA });
    seedMessage(db, { project_id: archOld, branch_id: EMPTY_GUID, body: 'archived msg' });

    const archTieEarlierCreated = seedProject(db, {
      team_id: teamA,
      name: 'Arch Tie Earlier Created',
      created_at: '2026-01-01T00:00:01.000Z',
      archived_at: '2026-01-20T00:00:00.000Z',
    });
    const archTieLaterCreated = seedProject(db, {
      team_id: teamA,
      name: 'Arch Tie Later Created',
      created_at: '2026-01-02T00:00:01.000Z',
      archived_at: '2026-01-20T00:00:00.000Z',
    });
    const archTeamB = seedProject(db, {
      team_id: teamB,
      name: 'Arch Team B',
      created_at: '2026-01-03T00:00:00.000Z',
      archived_at: '2026-01-25T00:00:00.000Z',
    });

    // 8. Orphan task scope under archived parent group -> must NOT appear even for admin with includeTaskConversations=true
    const orphanTask = seedProject(db, {
      team_id: teamA,
      name: 'Orphan Task Scope',
      conversation_kind: 'task',
      group_project_id: archOld,
      root_task_id: seedTask(db, { project_id: archOld, title: 'Archived Parent Task' }),
      created_at: '2026-01-01T00:00:05.000Z',
    });
    seedProjectMember(db, { project_id: orphanTask, agent_id: agentA, participation_connector_id: connA1 });

    // 9. Archived agentB in gForB + taskForB -> connB sees gForB, cannot see taskForB
    const gForB = seedProject(db, { team_id: teamA, name: 'Bob Only', created_at: '2026-01-01T00:00:06.000Z' });
    seedProjectMember(db, { project_id: gForB, agent_id: agentB });
    const rootForB = seedTask(db, { project_id: gForB, title: 'Bob Root', state: 'Running' });
    seedRun(db, { task_id: rootForB, agent_id: agentB, reporter_connector_id: connB, execution_state: 'Running' });
    const taskForB = seedProject(db, {
      team_id: teamA,
      name: 'Bob Task Scope',
      conversation_kind: 'task',
      group_project_id: gForB,
      root_task_id: rootForB,
      created_at: '2026-01-01T00:00:07.000Z',
    });
    seedProjectMember(db, { project_id: taskForB, agent_id: agentB });

    // 10. Team B live project (ensures admin sees both teams' projects, connector sees only allowlisted)
    const gTeamB = seedProject(db, { team_id: teamB, name: 'Team B Group', created_at: '2026-01-02T00:00:00.000Z' });
    seedProjectMember(db, { project_id: gTeamB, agent_id: agentOther });

    const allowA1 = [g1, gLocked, dm, taskScopeLive, taskScopeStopped, archivedTaskScope, orphanTask, archOld];
    db.prepare('UPDATE connectors SET project_allowlist_json = ? WHERE id = ?').run(JSON.stringify(allowA1), connA1);
    db.prepare('UPDATE connectors SET project_allowlist_json = ? WHERE id = ?').run(JSON.stringify([g1]), connA2);
    db.prepare('UPDATE connectors SET project_allowlist_json = ? WHERE id = ?').run(JSON.stringify([gForB, taskForB]), connB);

    return {
      teamA,
      teamB,
      agentA,
      agentB,
      agentC,
      connA1,
      connA1Token,
      connA2,
      connB,
      g1,
      gLocked,
      dm,
      taskScopeLive,
      taskScopeStopped,
      archivedTaskScope,
      archOld,
      archTieEarlierCreated,
      archTieLaterCreated,
      archTeamB,
      orphanTask,
      gForB,
      taskForB,
      allowA1,
    };
  });

  await runtime.close();

  const conn1Principal = {
    kind: 'connector',
    principal_id: ids.connA1,
    team_id: ids.teamA,
    agent_id: ids.agentA,
    connector_id: ids.connA1,
    allowed_project_ids: ids.allowA1,
    permissions: ['messages.send'],
  };
  const conn2Principal = {
    kind: 'connector',
    principal_id: ids.connA2,
    team_id: ids.teamA,
    agent_id: ids.agentA,
    connector_id: ids.connA2,
    allowed_project_ids: [ids.g1],
    permissions: ['messages.send'],
  };
  const connBPrincipal = {
    kind: 'connector',
    principal_id: ids.connB,
    team_id: ids.teamA,
    agent_id: ids.agentB,
    connector_id: ids.connB,
    allowed_project_ids: [ids.gForB, ids.taskForB],
    permissions: ['messages.send'],
  };
  const receiverCredPrincipal = {
    kind: 'receiver_credential',
    principal_id: 'cred-1',
    team_id: ids.teamA,
  };

  return {
    id: 'scenario-core',
    db_path: path.join(dataDir, 'harnesshub.db'),
    now_iso: nowIso,
    admin_principal_id: 'desktop-admin',
    initialize_csharp_db: false,
    calls: [
      // GetTeamsAsync
      { id: 'teams.admin.service', mode: 'service_call', service: 'admin', method: 'GetTeamsAsync()', arguments: [], principal: { kind: 'admin' } },
      { id: 'teams.admin.desktop_rpc', mode: 'desktop_rpc', service: 'admin', method: 'GetTeamsAsync()', arguments: [], headers: ALL_CAPABILITY_HEADERS },
      { id: 'teams.connector.forbidden', mode: 'service_call', service: 'admin', method: 'GetTeamsAsync()', arguments: [], principal: conn1Principal },
      { id: 'teams.receiver_cred.forbidden', mode: 'service_call', service: 'admin', method: 'GetTeamsAsync()', arguments: [], principal: receiverCredPrincipal },

      // GetArchivedProjectsAsync
      { id: 'archived.teamA.service', mode: 'service_call', service: 'admin', method: 'GetArchivedProjectsAsync(System.Guid)', arguments: [ids.teamA], principal: { kind: 'admin' } },
      { id: 'archived.teamB.service', mode: 'service_call', service: 'admin', method: 'GetArchivedProjectsAsync(System.Guid)', arguments: [ids.teamB], principal: { kind: 'admin' } },
      { id: 'archived.desktop_rpc.legacy', mode: 'desktop_rpc', service: 'admin', method: 'GetArchivedProjectsAsync(System.Guid)', arguments: [ids.teamA], headers: {} },
      { id: 'archived.desktop_rpc.modern', mode: 'desktop_rpc', service: 'admin', method: 'GetArchivedProjectsAsync(System.Guid)', arguments: [ids.teamA], headers: ALL_CAPABILITY_HEADERS },
      { id: 'archived.missing_team.404', mode: 'service_call', service: 'admin', method: 'GetArchivedProjectsAsync(System.Guid)', arguments: [crypto.randomUUID()], principal: { kind: 'admin' } },
      { id: 'archived.empty_guid.404', mode: 'service_call', service: 'admin', method: 'GetArchivedProjectsAsync(System.Guid)', arguments: [EMPTY_GUID], principal: { kind: 'admin' } },
      { id: 'archived.connector.403', mode: 'service_call', service: 'admin', method: 'GetArchivedProjectsAsync(System.Guid)', arguments: [ids.teamA], principal: conn1Principal },

      // GetProjectsAsync
      { id: 'projects.admin.no_tasks.service', mode: 'service_call', service: 'queries', method: 'GetProjectsAsync(System.Boolean)', arguments: [false], principal: { kind: 'admin' } },
      { id: 'projects.admin.with_tasks.service', mode: 'service_call', service: 'queries', method: 'GetProjectsAsync(System.Boolean)', arguments: [true], principal: { kind: 'admin' } },
      { id: 'projects.desktop_rpc.legacy', mode: 'desktop_rpc', service: 'queries', method: 'GetProjectsAsync(System.Boolean)', arguments: [true], headers: {} },
      { id: 'projects.desktop_rpc.modern', mode: 'desktop_rpc', service: 'queries', method: 'GetProjectsAsync(System.Boolean)', arguments: [true], headers: ALL_CAPABILITY_HEADERS },
      { id: 'projects.connA1.with_tasks', mode: 'service_call', service: 'queries', method: 'GetProjectsAsync(System.Boolean)', arguments: [true], principal: conn1Principal },
      { id: 'projects.connA1.http_api', mode: 'api_http', service: 'queries', method: 'GetProjectsAsync(System.Boolean)', arguments: [true], principal: conn1Principal, bearer_token: ids.connA1Token, path: '/api/v1/projects?include_task_conversations=true' },
      { id: 'projects.connA2.no_tasks', mode: 'service_call', service: 'queries', method: 'GetProjectsAsync(System.Boolean)', arguments: [false], principal: conn2Principal },
      { id: 'projects.connB.archived_agent', mode: 'service_call', service: 'queries', method: 'GetProjectsAsync(System.Boolean)', arguments: [true], principal: connBPrincipal },
      { id: 'projects.receiver_cred.empty', mode: 'service_call', service: 'queries', method: 'GetProjectsAsync(System.Boolean)', arguments: [true], principal: receiverCredPrincipal },
    ],
  };
}

export async function createMembersAndStatusScenario(rootTempDir) {
  const dataDir = path.join(rootTempDir, 'scenario-members');
  fs.mkdirSync(dataDir, { recursive: true });
  const nowIso = '2026-02-01T10:02:00.000Z';

  const runtime = new WorkerStorageRuntime({
    dataDir,
    tenantId: crypto.randomUUID(),
    ...createIsolatedStorageOptions(),
  });
  await runtime.start();

  const ids = await runtime.withWrite((db) => {
    const teamId = seedTeam(db, { name: 'Parity Team' });
    const otherTeamId = seedTeam(db, { name: 'Foreign Team' });
    seedTeamRole(db, { team_id: teamId, role_key: 'dev', display_name: 'Developer' });

    // Test exact .NET StringComparer.Ordinal ordering: 'A' < 'Zed' < '_under' < 'a' < 'alice' < 'zeta-clone'
    const agentUpperA = seedAgent(db, { team_id: teamId, name: 'A', role: '' });
    const agentZed = seedAgent(db, { team_id: teamId, name: 'Zed', role: 'missing-role', archived: 1 });
    const agentUnder = seedAgent(db, { team_id: teamId, name: '_under', role: 'dev' });
    const agentLowerA = seedAgent(db, { team_id: teamId, name: 'a', role: 'dev' });
    const agentAlice = seedAgent(db, { team_id: teamId, name: 'alice', role: 'dev', show_thoughts: 0 });
    const agentClone = seedAgent(db, { team_id: teamId, name: 'zeta-clone', role: '' });
    const agentForeign = seedAgent(db, { team_id: otherTeamId, name: 'Foreigner', role: '' });

    const connAliceToken = 'hhc.parity.alice.' + 'b'.repeat(32);
    const connAlice = seedConnector(db, {
      agent_id: agentAlice,
      harness_name: 'codex',
      last_seen_at: nowIso,
    });
    seedAccessToken(db, connAlice, connAliceToken);

    const connAliceSecond = seedConnector(db, {
      agent_id: agentAlice,
      harness_name: 'claude',
      last_seen_at: '2026-02-01T09:59:00.000Z',
    });
    const connAliceRevoked = seedConnector(db, {
      agent_id: agentAlice,
      harness_name: 'legacy',
      last_seen_at: '2026-02-01T10:01:59.000Z',
      revoked_at: '2026-02-01T10:01:59.000Z',
    });
    const connZed = seedConnector(db, { agent_id: agentZed, last_seen_at: null });
    const connUnder = seedConnector(db, { agent_id: agentUnder, harness_name: 'gemini', last_seen_at: '2026-02-01T10:00:00.000Z' });
    const connLowerA = seedConnector(db, { agent_id: agentLowerA, harness_name: 'codex', last_seen_at: '2026-02-01T09:00:00.000Z' });

    const projId = seedProject(db, {
      team_id: teamId,
      name: 'Engineering',
      repository: '/workspace/eng',
      created_at: '2026-01-01T00:00:00.000Z',
      branch_revision: 2,
    });
    const branchMain = seedConversationBranch(db, { project_id: projId, ordinal: 1 });
    const branchAlt = seedConversationBranch(db, { project_id: projId, ordinal: 2 });
    const branchDeleted = seedConversationBranch(db, {
      project_id: projId,
      ordinal: 3,
      deleted_at: '2026-01-10T00:00:00.000Z',
    });
    db.prepare('UPDATE projects SET active_branch_id = ? WHERE id = ?').run(branchMain, projId);

    const archivedProjId = seedProject(db, {
      team_id: teamId,
      name: 'Archived Engineering',
      archived_at: '2026-01-15T00:00:00.000Z',
      created_at: '2026-01-01T00:00:00.000Z',
    });

    db.prepare('UPDATE connectors SET project_allowlist_json = ? WHERE id IN (?, ?, ?, ?)').run(
      JSON.stringify([projId]),
      connAlice,
      connAliceSecond,
      connUnder,
      connLowerA,
    );

    // 1. Alice: gen 3, valid receipt with worktree + permission_change + C# ReceiverExtensionSelection with definition_versions
    const reqAlice = crypto.randomUUID();
    const aliceInstallId = crypto.randomUUID();
    const aliceInstId = crypto.randomUUID();
    const aliceReceipt = {
      permission_change: { revision: 2, state: 'applied', permission_mode: 'full_access', error_code: null },
      worktree: { path: '/workspace/eng', branch: 'main', head: 'a'.repeat(40) },
      permission_mode: 'full_access',
      extensions: {
        catalog_version: 'c'.repeat(64),
        extension_ids: ['mcp.git'],
        state: 'applied',
        error_code: null,
      },
      generation: 3,
      request_id: reqAlice,
      state: 'ready',
      actual_path: '/workspace/eng/wt-a',
      host_name: 'dev-host',
      path_kind: 'posix',
      wsl_distro: null,
      error_code: null,
      branch_id: branchMain,
      native_history: 'resumed',
    };
    const midAlice = seedProjectMember(db, {
      project_id: projId,
      agent_id: agentAlice,
      participation_connector_id: connAlice,
      session_generation: 3,
      session_request_id: reqAlice,
      session_mode: 'resume',
      requested_workspace: '/workspace/eng/wt-a',
      permission_mode: 'full_access',
      permission_revision: 2,
      workspace_receipt_json: JSON.stringify(aliceReceipt),
      extension_selection_json: JSON.stringify({
        catalog_version: 'c'.repeat(64),
        extension_ids: ['mcp.git'],
        definition_versions: { 'mcp.git': 'd'.repeat(64) },
      }),
    });

    // 2. _under: gen 1, pending permission_revision=1 with NO permission_change in receipt, extension_selection WITHOUT definition_versions
    const reqUnder = crypto.randomUUID();
    const underInstallId = crypto.randomUUID();
    const underInstId = crypto.randomUUID();
    const underReceipt = {
      generation: 1,
      request_id: reqUnder,
      state: 'ready',
      actual_path: '/workspace/eng',
      host_name: 'dev-host',
      path_kind: 'posix',
      wsl_distro: null,
      error_code: null,
      branch_id: branchMain,
      native_history: 'new',
    };
    const midUnder = seedProjectMember(db, {
      project_id: projId,
      agent_id: agentUnder,
      participation_connector_id: connUnder,
      session_generation: 1,
      session_request_id: reqUnder,
      session_mode: null,
      permission_mode: null,
      permission_revision: 1,
      workspace_receipt_json: JSON.stringify(underReceipt),
      extension_selection_json: JSON.stringify({
        catalog_version: 'e'.repeat(64),
        extension_ids: [],
      }),
    });

    // 3. a (lowercase): gen 0, expired report with minimal valid state (omits waiting_interaction_ids and last_outcome.action_id)
    const midLowerA = seedProjectMember(db, {
      project_id: projId,
      agent_id: agentLowerA,
      participation_connector_id: connLowerA,
      receiver_routing_revision: 5,
    });

    // 4. A (uppercase): no participation connector, no cost scopes
    seedProjectMember(db, { project_id: projId, agent_id: agentUpperA });

    // 5. Zed (archived): stopped report + frozen cost + quota ignored
    const midZed = seedProjectMember(db, { project_id: projId, agent_id: agentZed, participation_connector_id: connZed });

    // 6. zeta-clone: branchAlt clone with start_detail = null + foreign team member excluded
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
      null,
      '2026-02-01T11:00:00.000Z',
    );
    // Foreign team agent in project_members must be excluded by team_id == project.TeamId!
    seedProjectMember(db, { project_id: projId, agent_id: agentForeign });

    // Participation receipts: older vs newer on Alice
    db.prepare(
      'INSERT INTO participation_receipts (id, project_id, agent_id, membership_id, connector_id, context_version, state, detail, updated_at) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(crypto.randomUUID(), projId, agentAlice, midAlice, connAliceSecond, 'v1', 'stale', null, '2026-02-01T08:00:00.000Z');
    db.prepare(
      'INSERT INTO participation_receipts (id, project_id, agent_id, membership_id, connector_id, context_version, state, detail, updated_at) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(crypto.randomUUID(), projId, agentAlice, midAlice, connAlice, 'v2', 'applied', null, '2026-02-01T09:30:00.000Z');

    // Lifetime costs: exact 10^12 BigInt arithmetic beyond MAX_SAFE_INTEGER + Ordinal currency sort ("10" < "2" < "CNY" < "USD")
    db.prepare('INSERT INTO receiver_cost_scopes (connector_id, scope_id, agent_id, revision, estimate_json, updated_at) VALUES (?, ?, ?, ?, ?, ?)').run(
      connAlice,
      '1'.repeat(64),
      agentAlice,
      1,
      JSON.stringify({
        amounts: [
          { currency: 'USD', amount: '0.000000000001' },
          { currency: 'CNY', amount: '2.5000' },
          { currency: '2', amount: '2.20' },
          { currency: '10', amount: '1.10' },
        ],
        quality: 'estimated',
        completeness: 'partial',
        source: 'receiver.configured_prices',
        model_id: null,
        pricing_version: null,
      }),
      '2026-02-01T09:10:00.000Z',
    );
    db.prepare('INSERT INTO receiver_cost_scopes (connector_id, scope_id, agent_id, revision, estimate_json, updated_at) VALUES (?, ?, ?, ?, ?, ?)').run(
      connAliceSecond,
      '2'.repeat(64),
      agentAlice,
      2,
      JSON.stringify({
        amounts: [
          { currency: 'USD', amount: '0.999999999999' },
          { currency: 'CNY', amount: '0.5000' },
        ],
        quality: 'estimated',
        completeness: 'partial',
        source: 'receiver.configured_prices',
        model_id: null,
        pricing_version: null,
      }),
      '2026-02-01T09:20:00.000Z',
    );
    db.prepare('INSERT INTO receiver_cost_scopes (connector_id, scope_id, agent_id, revision, estimate_json, updated_at) VALUES (?, ?, ?, ?, ?, ?)').run(
      connAliceRevoked,
      '3'.repeat(64),
      agentAlice,
      1,
      JSON.stringify({
        amounts: [{ currency: 'USD', amount: '123456789012345678.000000000000' }],
        quality: 'estimated',
        completeness: 'partial',
        source: 'receiver.configured_prices',
        model_id: null,
        pricing_version: null,
      }),
      '2026-02-01T09:25:00.000Z',
    );
    // Zed (archived): frozen cost
    db.prepare('INSERT INTO receiver_cost_scopes (connector_id, scope_id, agent_id, revision, estimate_json, updated_at) VALUES (?, ?, ?, ?, ?, ?)').run(
      connZed,
      '4'.repeat(64),
      agentZed,
      1,
      JSON.stringify({
        amounts: [{ currency: 'USD', amount: '5.0000' }],
        quality: 'estimated',
        completeness: 'partial',
        source: 'receiver.configured_prices',
        model_id: null,
        pricing_version: null,
      }),
      '2026-02-01T08:00:00.000Z',
    );
    // LowerA: scope with empty amounts -> quality/completeness unknown, updated_at preserved
    db.prepare('INSERT INTO receiver_cost_scopes (connector_id, scope_id, agent_id, revision, estimate_json, updated_at) VALUES (?, ?, ?, ?, ?, ?)').run(
      connLowerA,
      '5'.repeat(64),
      agentLowerA,
      1,
      JSON.stringify({
        amounts: [],
        quality: 'unknown',
        completeness: 'unknown',
        source: 'receiver.configured_prices',
        model_id: null,
        pricing_version: null,
      }),
      '2026-02-01T08:30:00.000Z',
    );

    // Quotas: Alice has 2 non-revoked sources (newer connAliceSecond offline vs older connAlice live) + 1 revoked excluded
    db.prepare('INSERT INTO receiver_quota_states (connector_id, agent_id, observed_at, snapshot_json, received_at) VALUES (?, ?, ?, ?, ?)').run(
      connAlice,
      agentAlice,
      '2026-02-01T09:50:00.000Z',
      JSON.stringify({
        observed_at: '2026-02-01T09:50:00.000Z',
        plan: 'Pro',
        stale_after_seconds: 900,
        meters: [{
          id: 'five-hr',
          label: '5 小时',
          kind: 'window',
          unit: 'percent',
          remaining: '75',
          window_seconds: 18000,
          level: 'normal',
          quality: 'reported',
          observed_at: '2026-02-01T09:49:00.000Z',
          label_key: 'five_hours',
          label_subject: 'GPT-5',
        }],
      }),
      '2026-02-01T09:51:00.000Z',
    );
    db.prepare('INSERT INTO receiver_quota_states (connector_id, agent_id, observed_at, snapshot_json, received_at) VALUES (?, ?, ?, ?, ?)').run(
      connAliceSecond,
      agentAlice,
      '2026-02-01T09:55:00.000Z',
      JSON.stringify({
        observed_at: '2026-02-01T09:55:00.000Z',
        meters: [{
          id: 'usd-bal',
          label: 'Balance',
          kind: 'balance',
          unit: 'currency',
          currency: 'USD',
          remaining: '12.50',
          limit: '100',
          quality: 'estimated',
        }],
        error: { code: 'rate_limited', at: '2026-02-01T09:54:00.000Z' },
      }),
      '2026-02-01T09:56:00.000Z',
    );
    db.prepare('INSERT INTO receiver_quota_states (connector_id, agent_id, observed_at, snapshot_json, received_at) VALUES (?, ?, ?, ?, ?)').run(
      connAliceRevoked,
      agentAlice,
      '2026-02-01T09:59:00.000Z',
      JSON.stringify({ observed_at: '2026-02-01T09:59:00.000Z', meters: [] }),
      '2026-02-01T10:00:00.000Z',
    );
    // Archived Zed quota -> must return { sources: [] }
    db.prepare('INSERT INTO receiver_quota_states (connector_id, agent_id, observed_at, snapshot_json, received_at) VALUES (?, ?, ?, ?, ?)').run(
      connZed,
      agentZed,
      '2026-02-01T08:00:00.000Z',
      JSON.stringify({ observed_at: '2026-02-01T08:00:00.000Z', meters: [] }),
      '2026-02-01T08:01:00.000Z',
    );

    // Leases & Reports & TurnStops & HistoricalRuntime
    db.prepare(
      'INSERT INTO receiver_leases (connector_id, installation_id, receiver_instance_id, instance_started_at, max_seq, lease_expires_at, updated_at) VALUES (?, ?, ?, ?, ?, ?, ?)',
    ).run(connAlice, aliceInstallId, aliceInstId, '2026-02-01T09:40:00.000Z', 2, '2026-02-01T10:05:00.000Z', '2026-02-01T10:01:00.000Z');
    db.prepare(
      'INSERT INTO receiver_leases (connector_id, installation_id, receiver_instance_id, instance_started_at, max_seq, lease_expires_at, updated_at) VALUES (?, ?, ?, ?, ?, ?, ?)',
    ).run(connUnder, underInstallId, underInstId, '2026-02-01T09:40:00.000Z', 1, '2026-02-01T10:05:00.000Z', '2026-02-01T10:01:00.000Z');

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

    const aliceActionId = `e${sourceEvtId.replaceAll('-', '')}`;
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
      aliceInstId,
      '2026-02-01T09:40:00.000Z',
      2,
      'ready',
      'idle',
      JSON.stringify(buildValidReceiverReportState({
        membershipId: midAlice,
        installationId: aliceInstallId,
        receiverInstanceId: aliceInstId,
        seq: 2,
        session: 'ready',
        activity: 'idle',
        workspace: aliceReceipt,
        steeredInput: {
          event_id: sourceEvtId,
          message_id: msgId,
          received_at: '2026-02-01T09:57:00.000Z',
        },
        lastReceivedEventSeq: seqRow.seq,
        lastHandledEventSeq: seqRow.seq,
      })),
      '2026-02-01T09:58:00.000Z',
      '2026-02-01T10:05:00.000Z',
      JSON.stringify({
        observed_at: '2026-02-01T09:58:00.000Z',
        model: { provider: 'openai', id: 'gpt-5', display_name: 'GPT-5', basis: 'effective', source: 'native' },
      }),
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
      aliceInstId,
      3,
      crypto.randomUUID(),
      aliceActionId,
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
      reqAlice.replaceAll('-', ''),
      '2026-02-01T09:58:00.000Z',
      JSON.stringify({
        observed_at: '2026-02-01T09:58:00.000Z',
        reasoning: { effort_raw: 'high', basis: 'effective', source: 'native' },
      }),
    );

    // _under: active_turn + turn_stop (can_resume = false because state=requested) + omitted waiting_interaction_ids in state_json
    const underExecId = crypto.randomUUID();
    const underActionId = `e${crypto.randomUUID().replaceAll('-', '')}`;
    db.prepare(
      'INSERT INTO receiver_reports (id, project_id, agent_id, membership_id, connector_id, installation_id, receiver_instance_id, instance_started_at, seq, session, activity, state_json, reported_at, expires_at) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(
      crypto.randomUUID(),
      projId,
      agentUnder,
      midUnder,
      connUnder,
      underInstallId,
      underInstId,
      '2026-02-01T09:40:00.000Z',
      1,
      'ready',
      'waiting_user',
      JSON.stringify(buildValidReceiverReportState({
        membershipId: midUnder,
        installationId: underInstallId,
        receiverInstanceId: underInstId,
        seq: 1,
        session: 'ready',
        activity: 'waiting_user',
        includeWaitingIds: false,
        queue: { queued: 0, in_flight: 1, waiting_user: 1, failed: 0, unknown: 0 },
        workspace: underReceipt,
        activeTurn: {
          execution_id: underExecId,
          action_id: underActionId,
          started_at: '2026-02-01T10:01:00.000Z',
        },
        lastOutcome: {
          event_id: sourceEvtId,
          outcome: 'unknown',
          at: '2026-02-01T09:56:00.000Z',
        },
        error: {
          code: 'agent_upstream_unavailable',
          at: '2026-02-01T10:00:30.000Z',
        },
        receiver: {
          implementation: 'harnesshub-test',
          implementation_version: '1.0.0',
          profile_version: '1',
          transport: 'stdio',
        },
      })),
      '2026-02-01T10:01:00.000Z',
      '2026-02-01T10:05:00.000Z',
    );
    db.prepare(
      'INSERT INTO receiver_turn_stops (request_id, project_id, membership_id, connector_id, receiver_instance_id, generation, execution_id, action_id, state, requested_at, completed_at, branch_id) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(
      crypto.randomUUID(),
      projId,
      midUnder,
      connUnder,
      underInstId,
      1,
      underExecId,
      underActionId,
      'requested',
      '2026-02-01T10:01:30.000Z',
      null,
      null,
    );

    // LowerA: gen 0 expired report + legacy-5 runtime snapshot
    db.prepare(
      'INSERT INTO receiver_reports (id, project_id, agent_id, membership_id, connector_id, installation_id, receiver_instance_id, instance_started_at, seq, session, activity, state_json, reported_at, expires_at) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(
      crypto.randomUUID(),
      projId,
      agentLowerA,
      midLowerA,
      connLowerA,
      crypto.randomUUID(),
      crypto.randomUUID(),
      '2026-02-01T08:00:00.000Z',
      1,
      'ready',
      'idle',
      JSON.stringify(buildValidReceiverReportState({
        membershipId: midLowerA,
        session: 'ready',
        activity: 'idle',
      })),
      '2026-02-01T08:01:00.000Z',
      '2026-02-01T08:05:00.000Z',
    );
    db.prepare(
      'INSERT INTO receiver_runtime_snapshots (project_id, membership_id, branch_id, connector_id, generation, session_key, observed_at, runtime_json) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(
      projId,
      midLowerA,
      branchMain,
      connLowerA,
      0,
      'legacy-5',
      '2026-02-01T08:01:00.000Z',
      JSON.stringify({ observed_at: '2026-02-01T08:01:00.000Z' }),
    );

    // Zed: stopped report
    db.prepare(
      'INSERT INTO receiver_reports (id, project_id, agent_id, membership_id, connector_id, installation_id, receiver_instance_id, instance_started_at, seq, session, activity, state_json, reported_at, expires_at, stopped_at) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(
      crypto.randomUUID(),
      projId,
      agentZed,
      midZed,
      connZed,
      crypto.randomUUID(),
      crypto.randomUUID(),
      '2026-02-01T08:00:00.000Z',
      1,
      'closed',
      'idle',
      JSON.stringify({}),
      '2026-02-01T08:01:00.000Z',
      '2026-02-01T10:05:00.000Z',
      '2026-02-01T08:10:00.000Z',
    );

    // Active & finished runs for Alice (for active_run_count AND GetMemberStatusAsync!)
    // nowIso = 2026-02-01T10:02:00.000Z -> stale threshold = 30s (10:01:30), unavail = 90s (10:00:30)
    const tNull = seedTask(db, { project_id: projId, title: 'Null Started Run' });
    const tSubOnly = seedTask(db, { project_id: projId, title: 'SubAgent Span Only' });
    const tUnavail = seedTask(db, { project_id: projId, title: 'Boundary 91s Unavail' });
    const tStale90 = seedTask(db, { project_id: projId, title: 'Boundary 90s Stale' });
    const tStale31 = seedTask(db, { project_id: projId, title: 'Boundary 31s Stale' });
    const tCur30 = seedTask(db, { project_id: projId, title: 'Boundary 30s Current' });
    const tSpanFallback = seedTask(db, { project_id: projId, title: 'Span Fallback No TelemetryRow' });
    const tDone = seedTask(db, { project_id: projId, title: 'Succeeded Run Excluded' });

    seedRun(db, { task_id: tNull, agent_id: agentAlice, reporter_connector_id: connAlice, execution_state: 'Unknown', started_at: null });
    const rSubOnly = seedRun(db, { task_id: tSubOnly, agent_id: agentAlice, reporter_connector_id: connAlice, execution_state: 'Running', started_at: '2026-02-01T09:57:00.000Z' });
    const rUnavail = seedRun(db, { task_id: tUnavail, agent_id: agentAlice, reporter_connector_id: connAlice, execution_state: 'Accepted', started_at: '2026-02-01T09:58:00.000Z' });
    const rStale90 = seedRun(db, { task_id: tStale90, agent_id: agentAlice, reporter_connector_id: connAlice, execution_state: 'Running', started_at: '2026-02-01T09:58:30.000Z' });
    const rStale31 = seedRun(db, { task_id: tStale31, agent_id: agentAlice, reporter_connector_id: connAlice, execution_state: 'Running', started_at: '2026-02-01T09:59:00.000Z' });
    const rCur30 = seedRun(db, { task_id: tCur30, agent_id: agentAlice, reporter_connector_id: connAlice, execution_state: 'CancelRequested', started_at: '2026-02-01T10:00:00.000Z' });
    const rFallback = seedRun(db, { task_id: tSpanFallback, agent_id: agentAlice, reporter_connector_id: connAlice, execution_state: 'Running', started_at: '2026-02-01T10:00:30.000Z' });
    seedRun(db, { task_id: tDone, agent_id: agentAlice, reporter_connector_id: connAlice, execution_state: 'Succeeded', started_at: '2026-02-01T09:00:00.000Z' });

    seedExecutionSpanAndReport(db, {
      run_id: rSubOnly,
      kind: 'SubAgent',
      report: null,
      includeTelemetryRow: false,
    });
    const spanUnavail = crypto.randomUUID();
    seedExecutionSpanAndReport(db, {
      run_id: rUnavail,
      span_id: spanUnavail,
      report: buildValidRuntimeReport({ runId: rUnavail, spanId: spanUnavail, usedTokens: 100, windowTokens: 10000 }),
      received_at: '2026-02-01T10:00:29.000Z', // age = 91s -> unavailable
    });
    const spanStale90 = crypto.randomUUID();
    seedExecutionSpanAndReport(db, {
      run_id: rStale90,
      span_id: spanStale90,
      report: buildValidRuntimeReport({ runId: rStale90, spanId: spanStale90, usedTokens: 10000, windowTokens: 10000 }), // equal -> not over limit
      received_at: '2026-02-01T10:00:30.000Z', // age = 90s -> stale
    });
    const spanStale31 = crypto.randomUUID();
    seedExecutionSpanAndReport(db, {
      run_id: rStale31,
      span_id: spanStale31,
      report: buildValidRuntimeReport({ runId: rStale31, spanId: spanStale31, inputQuality: 'estimated', childrenVisibility: 'complete' }),
      received_at: '2026-02-01T10:01:29.000Z', // age = 31s -> stale
    });
    const spanCur30 = crypto.randomUUID();
    seedExecutionSpanAndReport(db, {
      run_id: rCur30,
      span_id: spanCur30,
      report: buildValidRuntimeReport({ runId: rCur30, spanId: spanCur30, usedTokens: 12000, windowTokens: 10000 }), // over_limit = true
      received_at: '2026-02-01T10:01:30.000Z', // age = 30s -> current
    });
    const spanFallback = crypto.randomUUID();
    seedExecutionSpanAndReport(db, {
      run_id: rFallback,
      span_id: spanFallback,
      report: buildValidRuntimeReport({ runId: rFallback, spanId: spanFallback, usedTokens: 500, windowTokens: 0 }), // window 0 -> not over_limit
      includeTelemetryRow: false, // received_at null -> freshness unknown
    });

    return {
      teamId,
      projId,
      archivedProjId,
      branchMain,
      branchAlt,
      branchDeleted,
      agentAlice,
      agentZed,
      agentForeign,
      connAlice,
      connAliceToken,
      connAliceSecond,
    };
  });

  await runtime.close();

  const connSecondPrincipal = {
    kind: 'connector',
    principal_id: ids.connAliceSecond,
    team_id: ids.teamId,
    agent_id: ids.agentAlice,
    connector_id: ids.connAliceSecond,
    allowed_project_ids: [ids.projId],
    permissions: ['messages.send'],
  };
  const connAlicePrincipal = {
    kind: 'connector',
    principal_id: ids.connAlice,
    team_id: ids.teamId,
    agent_id: ids.agentAlice,
    connector_id: ids.connAlice,
    allowed_project_ids: [ids.projId],
    permissions: ['messages.send'],
  };
  const connNoAllowlist = {
    kind: 'connector',
    principal_id: ids.connAliceSecond,
    team_id: ids.teamId,
    agent_id: ids.agentAlice,
    connector_id: ids.connAliceSecond,
    allowed_project_ids: [],
    permissions: ['messages.send'],
  };

  return {
    id: 'scenario-members',
    db_path: path.join(dataDir, 'harnesshub.db'),
    now_iso: nowIso,
    admin_principal_id: 'desktop-admin',
    initialize_csharp_db: false,
    calls: [
      // GetMembersAsync: Admin + Desktop RPC capability combinations + Connectors
      { id: 'members.admin.service', mode: 'service_call', service: 'queries', method: 'GetMembersAsync(System.Guid)', arguments: [ids.projId], principal: { kind: 'admin' } },
      { id: 'members.desktop_rpc.legacy', mode: 'desktop_rpc', service: 'queries', method: 'GetMembersAsync(System.Guid)', arguments: [ids.projId], headers: {} },
      {
        id: 'members.desktop_rpc.workflows_only',
        mode: 'desktop_rpc',
        service: 'queries',
        method: 'GetMembersAsync(System.Guid)',
        arguments: [ids.projId],
        headers: { [DESKTOP_PROTOCOL.headers.receiverGroupWorkflows]: DESKTOP_PROTOCOL.version },
      },
      {
        id: 'members.desktop_rpc.conv_only',
        mode: 'desktop_rpc',
        service: 'queries',
        method: 'GetMembersAsync(System.Guid)',
        arguments: [ids.projId],
        headers: { [DESKTOP_PROTOCOL.headers.conversationFeatures]: DESKTOP_PROTOCOL.version },
      },
      {
        id: 'members.desktop_rpc.display_only',
        mode: 'desktop_rpc',
        service: 'queries',
        method: 'GetMembersAsync(System.Guid)',
        arguments: [ids.projId],
        headers: { [DESKTOP_PROTOCOL.headers.receiverDisplayMetadata]: DESKTOP_PROTOCOL.version },
      },
      { id: 'members.desktop_rpc.modern', mode: 'desktop_rpc', service: 'queries', method: 'GetMembersAsync(System.Guid)', arguments: [ids.projId], headers: ALL_CAPABILITY_HEADERS },
      { id: 'members.conn_selected', mode: 'service_call', service: 'queries', method: 'GetMembersAsync(System.Guid)', arguments: [ids.projId], principal: connAlicePrincipal },
      { id: 'members.conn_selected.http_api', mode: 'api_http', service: 'queries', method: 'GetMembersAsync(System.Guid)', arguments: [ids.projId], principal: connAlicePrincipal, bearer_token: ids.connAliceToken, path: `/api/v1/projects/${ids.projId}/members` },
      { id: 'members.conn_other', mode: 'service_call', service: 'queries', method: 'GetMembersAsync(System.Guid)', arguments: [ids.projId], principal: connSecondPrincipal },
      { id: 'members.conn_not_allowlisted.404', mode: 'service_call', service: 'queries', method: 'GetMembersAsync(System.Guid)', arguments: [ids.projId], principal: connNoAllowlist },
      { id: 'members.archived_project.404', mode: 'service_call', service: 'queries', method: 'GetMembersAsync(System.Guid)', arguments: [ids.archivedProjId], principal: { kind: 'admin' } },

      // GetBranchMembersAsync
      { id: 'branch_members.main', mode: 'service_call', service: 'queries', method: 'GetBranchMembersAsync(System.Guid,System.Guid)', arguments: [ids.projId, ids.branchMain], principal: { kind: 'admin' } },
      { id: 'branch_members.alt', mode: 'service_call', service: 'queries', method: 'GetBranchMembersAsync(System.Guid,System.Guid)', arguments: [ids.projId, ids.branchAlt], principal: { kind: 'admin' } },
      { id: 'branch_members.alt.desktop_legacy', mode: 'desktop_rpc', service: 'queries', method: 'GetBranchMembersAsync(System.Guid,System.Guid)', arguments: [ids.projId, ids.branchAlt], headers: {} },
      { id: 'branch_members.deleted.404', mode: 'service_call', service: 'queries', method: 'GetBranchMembersAsync(System.Guid,System.Guid)', arguments: [ids.projId, ids.branchDeleted], principal: { kind: 'admin' } },

      // GetMemberStatusAsync
      { id: 'status.alice.admin', mode: 'service_call', service: 'queries', method: 'GetMemberStatusAsync(System.Guid,System.Guid)', arguments: [ids.projId, ids.agentAlice], principal: { kind: 'admin' } },
      { id: 'status.alice.desktop_rpc', mode: 'desktop_rpc', service: 'queries', method: 'GetMemberStatusAsync(System.Guid,System.Guid)', arguments: [ids.projId, ids.agentAlice], headers: ALL_CAPABILITY_HEADERS },
      { id: 'status.alice.connector', mode: 'service_call', service: 'queries', method: 'GetMemberStatusAsync(System.Guid,System.Guid)', arguments: [ids.projId, ids.agentAlice], principal: connAlicePrincipal },
      { id: 'status.alice.http_api', mode: 'api_http', service: 'queries', method: 'GetMemberStatusAsync(System.Guid,System.Guid)', arguments: [ids.projId, ids.agentAlice], principal: connAlicePrincipal, bearer_token: ids.connAliceToken, path: `/api/v1/projects/${ids.projId}/members/${ids.agentAlice}/status` },
      { id: 'status.zed_archived_empty', mode: 'service_call', service: 'queries', method: 'GetMemberStatusAsync(System.Guid,System.Guid)', arguments: [ids.projId, ids.agentZed], principal: { kind: 'admin' } },
      { id: 'status.foreign_agent.404', mode: 'service_call', service: 'queries', method: 'GetMemberStatusAsync(System.Guid,System.Guid)', arguments: [ids.projId, ids.agentForeign], principal: { kind: 'admin' } },
      { id: 'status.missing_agent.404', mode: 'service_call', service: 'queries', method: 'GetMemberStatusAsync(System.Guid,System.Guid)', arguments: [ids.projId, crypto.randomUUID()], principal: { kind: 'admin' } },
      { id: 'status.unallowlisted_conn.404', mode: 'service_call', service: 'queries', method: 'GetMemberStatusAsync(System.Guid,System.Guid)', arguments: [ids.projId, ids.agentAlice], principal: connNoAllowlist },
    ],
  };
}

export function createCsharpInitializedSeededScenario(rootTempDir, initViaCsharpFn) {
  const dataDir = path.join(rootTempDir, 'scenario-csharp-init');
  fs.mkdirSync(dataDir, { recursive: true });
  const dbPath = path.join(dataDir, 'harnesshub.db');
  const nowIso = '2026-02-01T12:00:00.000Z';

  // First let C# StorageInitializer initialize & migrate an empty DB
  initViaCsharpFn({ id: 'init-only', db_path: dbPath, now_iso: nowIso, initialize_csharp_db: true, calls: [] });

  // Then seed synthetic data into that C#-created SQLite file
  const db = new DatabaseSync(dbPath);
  let seeded;
  try {
    db.exec('PRAGMA foreign_keys = ON;');
    const teamId = seedTeam(db, { name: 'C# Created Team', user_call_name: 'Exia' });
    const agentId = seedAgent(db, { team_id: teamId, name: 'NodeReader' });
    const connId = seedConnector(db, { agent_id: agentId, last_seen_at: nowIso });
    const projId = seedProject(db, { team_id: teamId, name: 'Cross Engine Group' });
    const branchId = seedConversationBranch(db, { project_id: projId, ordinal: 1 });
    db.prepare('UPDATE projects SET active_branch_id = ?, branch_revision = 1 WHERE id = ?').run(branchId, projId);
    seedProjectMember(db, { project_id: projId, agent_id: agentId, participation_connector_id: connId });
    db.prepare('INSERT INTO receiver_cost_scopes (connector_id, scope_id, agent_id, revision, estimate_json, updated_at) VALUES (?, ?, ?, ?, ?, ?)').run(
      connId,
      'f'.repeat(64),
      agentId,
      1,
      JSON.stringify({
        amounts: [{ currency: 'USD', amount: '0.100000000000' }],
        quality: 'estimated',
        completeness: 'partial',
        source: 'receiver.configured_prices',
        model_id: null,
        pricing_version: null,
      }),
      nowIso,
    );
    seeded = { teamId, projId, agentId };
  } finally {
    db.close();
  }

  return {
    id: 'scenario-csharp-init',
    db_path: dbPath,
    now_iso: nowIso,
    admin_principal_id: 'desktop-admin',
    initialize_csharp_db: false,
    calls: [
      { id: 'cs_init.teams', mode: 'desktop_rpc', service: 'admin', method: 'GetTeamsAsync()', arguments: [], headers: ALL_CAPABILITY_HEADERS },
      { id: 'cs_init.projects', mode: 'desktop_rpc', service: 'queries', method: 'GetProjectsAsync(System.Boolean)', arguments: [false], headers: ALL_CAPABILITY_HEADERS },
      { id: 'cs_init.members', mode: 'desktop_rpc', service: 'queries', method: 'GetMembersAsync(System.Guid)', arguments: [seeded.projId], headers: ALL_CAPABILITY_HEADERS },
      { id: 'cs_init.status', mode: 'desktop_rpc', service: 'queries', method: 'GetMemberStatusAsync(System.Guid,System.Guid)', arguments: [seeded.projId, seeded.agentId], headers: ALL_CAPABILITY_HEADERS },
      { id: 'cs_init.archived', mode: 'desktop_rpc', service: 'admin', method: 'GetArchivedProjectsAsync(System.Guid)', arguments: [seeded.teamId], headers: ALL_CAPABILITY_HEADERS },
    ],
  };
}

export async function createHistoricalUpgradedScenario(rootTempDir) {
  const dataDir = path.join(rootTempDir, 'scenario-hist-upgraded');
  fs.mkdirSync(dataDir, { recursive: true });
  const dbPath = path.join(dataDir, 'harnesshub.db');
  const nowIso = '2026-02-01T12:00:00.000Z';

  // Create at checkpoint 011 (AddTeamRoles), then upgrade via Node WorkerStorageRuntime, then compare C# vs Node
  const rawDb = new DatabaseSync(dbPath);
  let seeded;
  try {
    rawDb.exec('PRAGMA foreign_keys = ON;');
    applyMigrations(rawDb, { targetMigrationId: '20261024053558_AddTeamRoles' });
    const tid = crypto.randomUUID();
    rawDb.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?)').run(tid, 'Hist Team', '2026-01-01T00:00:00.000Z');
    rawDb.prepare('INSERT INTO team_roles (team_id, role_key, created_at, display_name, prompt, permission_preset, built_in, updated_at, version) VALUES (?, ?, ?, ?, ?, ?, 0, ?, 1)')
      .run(tid, 'reviewer', '2026-01-01T00:00:00.000Z', 'Reviewer', 'Review carefully', 'standard', '2026-01-01T00:00:00.000Z');
    const aid = crypto.randomUUID();
    rawDb.prepare('INSERT INTO agents (id, team_id, name, role, responsibilities, permissions_json, archived, version) VALUES (?, ?, ?, ?, ?, ?, 0, 1)')
      .run(aid, tid, 'Hist Reviewer', 'reviewer', 'Review', '["reviews.submit"]');
    const pid = crypto.randomUUID();
    rawDb.prepare('INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at, conversation_kind, execution_approval, review_policy) VALUES (?, ?, ?, 0, 1, ?, ?, ?, ?)')
      .run(pid, tid, 'Hist Project', '2026-01-02T00:00:00.000Z', 'group', 'not_required', 'independent');
    rawDb.prepare('INSERT INTO project_members (project_id, agent_id, joined_at, added_by_principal_id) VALUES (?, ?, ?, ?)')
      .run(pid, aid, '2026-01-02T00:00:00.000Z', 'local-user');
    seeded = { tid, pid, aid };
  } finally {
    rawDb.close();
  }

  // Upgrade via Node WorkerStorageRuntime (to Migration 055 + backfill)
  const runtime = new WorkerStorageRuntime({
    dataDir,
    tenantId: crypto.randomUUID(),
    ...createIsolatedStorageOptions({ backupBeforeUpgrade: false }),
  });
  await runtime.start();
  await runtime.close();

  return {
    id: 'scenario-hist-upgraded',
    db_path: dbPath,
    now_iso: nowIso,
    admin_principal_id: 'desktop-admin',
    initialize_csharp_db: false,
    calls: [
      { id: 'hist_up.teams', mode: 'desktop_rpc', service: 'admin', method: 'GetTeamsAsync()', arguments: [], headers: ALL_CAPABILITY_HEADERS },
      { id: 'hist_up.projects', mode: 'desktop_rpc', service: 'queries', method: 'GetProjectsAsync(System.Boolean)', arguments: [false], headers: ALL_CAPABILITY_HEADERS },
      { id: 'hist_up.members', mode: 'desktop_rpc', service: 'queries', method: 'GetMembersAsync(System.Guid)', arguments: [seeded.pid], headers: ALL_CAPABILITY_HEADERS },
      { id: 'hist_up.status', mode: 'desktop_rpc', service: 'queries', method: 'GetMemberStatusAsync(System.Guid,System.Guid)', arguments: [seeded.pid, seeded.aid], headers: ALL_CAPABILITY_HEADERS },
      { id: 'hist_up.archived', mode: 'desktop_rpc', service: 'admin', method: 'GetArchivedProjectsAsync(System.Guid)', arguments: [seeded.tid], headers: ALL_CAPABILITY_HEADERS },
    ],
  };
}

export async function createEdgeCasesScenario(rootTempDir) {
  const dataDir = path.join(rootTempDir, 'scenario-edge-cases');
  fs.mkdirSync(dataDir, { recursive: true });
  const nowIso = '2026-02-01T10:02:00.000Z';

  const runtime = new WorkerStorageRuntime({
    dataDir,
    tenantId: crypto.randomUUID(),
    ...createIsolatedStorageOptions(),
  });
  await runtime.start();

  const ids = await runtime.withWrite((db) => {
    const teamId = seedTeam(db, { name: 'Edge Team' });
    const emptyTeamId = seedTeam(db, { name: 'Empty Archived Team', created_at: '2026-01-03T00:00:00.000Z' });

    const aResumeMsg = seedAgent(db, { team_id: teamId, name: '01_ResumeWithMsg' });
    const aWsMismatch = seedAgent(db, { team_id: teamId, name: '02_StateWsMismatch' });
    const aInboxMsg = seedAgent(db, { team_id: teamId, name: '03_NewerInboxMsg' });
    const aOutcomeTz = seedAgent(db, { team_id: teamId, name: '04_OutcomeTzRuntime' });
    const aTermTask = seedAgent(db, { team_id: teamId, name: '05_TerminalTaskStop' });
    const aCorrupt = seedAgent(db, { team_id: teamId, name: '06_CorruptReportWithStop' });
    const aUrlPath = seedAgent(db, { team_id: teamId, name: '07_UrlRepoPath' });
    const aSender = seedAgent(db, { team_id: teamId, name: '08_Sender' });
    const aPartialState = seedAgent(db, { team_id: teamId, name: '09_PartialStateNoEnvelope' });

    const lockedProj = seedProject(db, {
      team_id: teamId,
      name: 'Locked Group',
      repository: 'https://example.com/org/locked.git',
      receivers_locked: 1,
      created_at: '2026-01-01T00:00:00.000Z',
    });
    const branchLocked = seedConversationBranch(db, { project_id: lockedProj, ordinal: 1 });
    db.prepare('UPDATE projects SET active_branch_id = ?, branch_revision = 1 WHERE id = ?').run(branchLocked, lockedProj);

    const urlUnlockedProj = seedProject(db, {
      team_id: teamId,
      name: 'Url Unlocked Group',
      repository: 'https://example.com/org/unlocked.git',
      receivers_locked: 0,
      created_at: '2026-01-02T00:00:00.000Z',
    });
    const branchUrl = seedConversationBranch(db, { project_id: urlUnlockedProj, ordinal: 1 });
    db.prepare('UPDATE projects SET active_branch_id = ?, branch_revision = 1 WHERE id = ?').run(branchUrl, urlUnlockedProj);

    const makeConn = (agentId) => seedConnector(db, {
      agent_id: agentId,
      project_allowlist: [lockedProj, urlUnlockedProj],
      last_seen_at: '2026-02-01T10:01:00.000Z',
    });
    const cResumeMsg = makeConn(aResumeMsg);
    const cWsMismatch = makeConn(aWsMismatch);
    const cInboxMsg = makeConn(aInboxMsg);
    const cOutcomeTz = makeConn(aOutcomeTz);
    const cTermTask = makeConn(aTermTask);
    const cCorrupt = makeConn(aCorrupt);
    const cSender = makeConn(aSender);
    const cPartialState = makeConn(aPartialState);

    const helperSetupStop = ({
      agentId,
      connId,
      generation = 1,
      sessionReqId = crypto.randomUUID(),
      sessionWorkspaceOverride = null,
      initialReceiverWorkspace = null,
      reportWorkspaceOverride = null,
      corruptReport = false,
      lastOutcome = null,
      stopTaskId = null,
      stopAt = '2026-02-01T09:57:00.000Z',
      runtimeJson = null,
      customStateJson = null,
    }) => {
      const reqId = generation > 0 ? sessionReqId : null;
      const receipt = {
        generation,
        request_id: reqId,
        state: 'ready',
        actual_path: '/srv/edge',
        host_name: 'edge-host',
        path_kind: 'posix',
        wsl_distro: null,
        error_code: null,
        branch_id: branchLocked,
        native_history: 'new',
      };
      const mid = seedProjectMember(db, {
        project_id: lockedProj,
        agent_id: agentId,
        participation_connector_id: connId,
        session_generation: generation,
        session_request_id: reqId,
        session_mode: generation > 0 ? 'fresh' : null,
        requested_workspace: '/srv/edge',
        initial_receiver_workspace: initialReceiverWorkspace,
        session_workspace_override: sessionWorkspaceOverride,
        workspace_receipt_json: JSON.stringify(receipt),
      });
      const installId = crypto.randomUUID();
      const instId = crypto.randomUUID();
      db.prepare(
        'INSERT INTO receiver_leases (connector_id, installation_id, receiver_instance_id, instance_started_at, max_seq, lease_expires_at, updated_at) VALUES (?, ?, ?, ?, ?, ?, ?)',
      ).run(connId, installId, instId, '2026-02-01T09:40:00.000Z', 1, '2026-02-01T10:05:00.000Z', '2026-02-01T10:01:00.000Z');

      const srcMsg = seedMessage(db, {
        project_id: lockedProj,
        branch_id: branchLocked,
        task_id: stopTaskId,
        author_agent_id: aSender,
        body: 'Prompt for stop',
      });
      const srcEvt = crypto.randomUUID();
      db.prepare('INSERT INTO events (event_id, project_id, type, entity_id, entity_version, payload_json, created_at) VALUES (?, ?, ?, ?, ?, ?, ?)').run(
        srcEvt,
        lockedProj,
        'message.created',
        srcMsg,
        1,
        '{}',
        '2026-02-01T09:45:00.000Z',
      );
      const srcSeq = db.prepare('SELECT seq FROM events WHERE event_id = ?').get(srcEvt).seq;
      db.prepare('INSERT INTO inbox (id, recipient_agent_id, event_seq, branch_id, membership_id, connector_id) VALUES (?, ?, ?, ?, ?, ?)').run(
        crypto.randomUUID(),
        agentId,
        srcSeq,
        branchLocked,
        mid,
        connId,
      );

      const actionId = `e${srcEvt.replaceAll('-', '')}`;
      const stopReqId = crypto.randomUUID();
      db.prepare(
        'INSERT INTO receiver_turn_stops (request_id, project_id, membership_id, connector_id, receiver_instance_id, generation, execution_id, action_id, state, requested_at, completed_at, branch_id) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(stopReqId, lockedProj, mid, connId, instId, generation, crypto.randomUUID(), actionId, 'interrupted', stopAt, '2026-02-01T09:57:05.000Z', null);

      const stateJson = corruptReport
        ? '{corrupt-json'
        : customStateJson !== null
          ? customStateJson
          : JSON.stringify(buildValidReceiverReportState({
              membershipId: mid,
              installationId: installId,
              receiverInstanceId: instId,
              workspace: reportWorkspaceOverride ?? receipt,
              lastOutcome,
            }));
      db.prepare(
        'INSERT INTO receiver_reports (id, project_id, agent_id, membership_id, connector_id, installation_id, receiver_instance_id, instance_started_at, seq, session, activity, state_json, reported_at, expires_at, runtime_json, runtime_observed_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(
        crypto.randomUUID(),
        lockedProj,
        agentId,
        mid,
        connId,
        installId,
        instId,
        '2026-02-01T09:40:00.000Z',
        1,
        'ready',
        'idle',
        stateJson,
        '2026-02-01T09:58:00.000Z',
        '2026-02-01T10:05:00.000Z',
        runtimeJson,
        runtimeJson ? '2026-02-01T09:58:00.000Z' : null,
      );

      return { mid, stopReqId, srcSeq, instId };
    };

    seedProjectMember(db, { project_id: lockedProj, agent_id: aSender, participation_connector_id: cSender });

    // 01: existing desktop-authored resume message -> can_resume: false, resume_message_id populated + session_workspace_override
    const r01 = helperSetupStop({
      agentId: aResumeMsg,
      connId: cResumeMsg,
      generation: 0,
      initialReceiverWorkspace: '/srv/locked-init',
      sessionWorkspaceOverride: '/srv/override',
    });
    seedMessage(db, {
      project_id: lockedProj,
      branch_id: branchLocked,
      author_agent_id: null,
      body: 'Continue interrupted turn',
      client_message_id: `resume-stop:${r01.stopReqId.replaceAll('-', '')}`,
      created_at: '2026-02-01T09:58:00.000Z',
    });

    // 02: state.workspace generation mismatch (receipt gen 2 matches member, report workspace gen 1 mismatches!)
    const req02 = crypto.randomUUID();
    helperSetupStop({
      agentId: aWsMismatch,
      connId: cWsMismatch,
      generation: 2,
      sessionReqId: req02,
      reportWorkspaceOverride: {
        generation: 1,
        request_id: crypto.randomUUID(),
        state: 'ready',
        actual_path: '/srv/edge',
        host_name: 'edge-host',
        path_kind: 'posix',
        wsl_distro: null,
        error_code: null,
        branch_id: branchLocked,
        native_history: 'new',
      },
    });

    // 03: newer inbox delivery on same branch -> can_resume: false
    helperSetupStop({ agentId: aInboxMsg, connId: cInboxMsg });
    const newerMsgId = seedMessage(db, {
      project_id: lockedProj,
      branch_id: branchLocked,
      author_agent_id: aSender,
      body: 'Follow-up input arrived',
      created_at: '2026-02-01T09:58:00.000Z',
    });
    const newerEvtId = crypto.randomUUID();
    db.prepare('INSERT INTO events (event_id, project_id, type, entity_id, entity_version, payload_json, created_at) VALUES (?, ?, ?, ?, ?, ?, ?)').run(
      newerEvtId,
      lockedProj,
      'message.created',
      newerMsgId,
      1,
      '{}',
      '2026-02-01T09:58:00.000Z',
    );
    const newerSeq = db.prepare('SELECT seq FROM events WHERE event_id = ?').get(newerEvtId).seq;
    db.prepare('INSERT INTO inbox (id, recipient_agent_id, event_seq, branch_id) VALUES (?, ?, ?, ?)').run(
      crypto.randomUUID(),
      aInboxMsg,
      newerSeq,
      branchLocked,
    );

    // 04: earlier seq outcome event with newer outcome.At (+08:00) + non-UTC runtime & quota + RuntimeReport extensions & SubAgent+Root spans
    const outcomeMsgId = seedMessage(db, {
      project_id: lockedProj,
      branch_id: branchLocked,
      author_agent_id: aSender,
      body: 'Earlier message answered later',
      created_at: '2026-02-01T09:40:00.000Z',
    });
    const outcomeEvtId = crypto.randomUUID();
    db.prepare('INSERT INTO events (event_id, project_id, type, entity_id, entity_version, payload_json, created_at) VALUES (?, ?, ?, ?, ?, ?, ?)').run(
      outcomeEvtId,
      lockedProj,
      'message.created',
      outcomeMsgId,
      1,
      '{}',
      '2026-02-01T09:40:00.000Z',
    );
    const outcomeSeq = db.prepare('SELECT seq FROM events WHERE event_id = ?').get(outcomeEvtId).seq;
    const outcomeRuntime = JSON.stringify({
      observed_at: '2026-02-01T17:58:00+08:00',
      turn: {
        started_at: '2026-02-01T17:57:00+08:00',
        ended_at: '2026-02-01T17:58:00+08:00',
        duration_ms: 60000,
      },
      tools: {
        calls: { value: 2, quality: 'reported', source: 'native' },
        failed: { value: 0, quality: 'reported', source: 'native' },
        total_ms: { value: 1200, quality: 'reported', source: 'native' },
        active: { kind: 'shell', since: '2026-02-01T17:58:00+08:00' },
        last: { kind: 'file_read', status: 'completed' },
      },
    });
    const r04 = helperSetupStop({
      agentId: aOutcomeTz,
      connId: cOutcomeTz,
      lastOutcome: {
        event_id: outcomeEvtId,
        action_id: `e${outcomeEvtId.replaceAll('-', '')}`,
        outcome: 'completed',
        at: '2026-02-01T18:00:00+08:00',
      },
      runtimeJson: outcomeRuntime,
    });
    db.prepare('INSERT INTO inbox (id, recipient_agent_id, event_seq, branch_id, membership_id, connector_id) VALUES (?, ?, ?, ?, ?, ?)').run(
      crypto.randomUUID(),
      aOutcomeTz,
      outcomeSeq,
      branchLocked,
      r04.mid,
      cOutcomeTz,
    );
    db.prepare('INSERT INTO receiver_quota_states (connector_id, agent_id, observed_at, snapshot_json, received_at) VALUES (?, ?, ?, ?, ?)').run(
      cOutcomeTz,
      aOutcomeTz,
      '2026-02-01T09:50:00.000Z',
      JSON.stringify({
        observed_at: '2026-02-01T17:50:00+08:00',
        meters: [{
          id: 'tz-win',
          label: 'Window TZ',
          kind: 'window',
          unit: 'percent',
          remaining: '50',
          resets_at: '2026-02-01T20:00:00+08:00',
          observed_at: '2026-02-01T17:49:00+08:00',
          quality: 'reported',
        }],
      }),
      '2026-02-01T09:51:00.000Z',
    );
    const task04 = seedTask(db, { project_id: lockedProj, title: 'TZ + Extensions Run' });
    const run04 = seedRun(db, {
      task_id: task04,
      agent_id: aOutcomeTz,
      reporter_connector_id: cOutcomeTz,
      execution_state: 'Running',
      started_at: '2026-02-01T10:00:00.000Z',
    });
    const rootSpan04 = crypto.randomUUID();
    const report04 = {
      ...buildValidRuntimeReport({
        runId: run04,
        spanId: rootSpan04,
        observedAt: '2026-02-01T18:01:30+08:00',
      }),
      extensions: { custom_tag: 'edge', nested_count: 3 },
    };
    seedExecutionSpanAndReport(db, {
      run_id: run04,
      span_id: rootSpan04,
      kind: 'Root',
      report: report04,
      received_at: '2026-02-01T10:01:31.000Z',
    });
    seedExecutionSpanAndReport(db, {
      run_id: run04,
      parent_span_id: rootSpan04,
      kind: 'SubAgent',
      report: null,
      includeTelemetryRow: false,
    });

    // 05: terminal (Canceled) task -> can_resume: false
    const canceledTaskId = seedTask(db, {
      project_id: lockedProj,
      title: 'Canceled Task',
      state: 'Canceled',
    });
    helperSetupStop({
      agentId: aTermTask,
      connId: cTermTask,
      stopTaskId: canceledTaskId,
    });

    // 06: corrupt state_json with active live lease + interrupted turn_stop
    helperSetupStop({
      agentId: aCorrupt,
      connId: cCorrupt,
      corruptReport: true,
    });

    // 09: incomplete legacy state_json missing required ReceiverReportCommand properties -> both C# and Node return minimal view + can_resume: false + no steered_input
    const req09 = crypto.randomUUID();
    helperSetupStop({
      agentId: aPartialState,
      connId: cPartialState,
      generation: 1,
      sessionReqId: req09,
      customStateJson: JSON.stringify({
        session: 'ready',
        activity: 'idle',
        activity_since: '2026-02-01T09:58:00.000Z',
        waiting_interaction_ids: [],
        queue: { queued: 0, in_flight: 0, waiting_user: 0, failed: 0, unknown: 0 },
        workspace: {
          generation: 1,
          request_id: req09,
          state: 'ready',
          actual_path: '/srv/edge',
          host_name: 'edge-host',
          path_kind: 'posix',
          wsl_distro: null,
          error_code: null,
          branch_id: branchLocked,
          native_history: 'new',
        },
        active_turn: {
          execution_id: crypto.randomUUID(),
          action_id: `e${crypto.randomUUID().replaceAll('-', '')}`,
          started_at: '2026-02-01T09:59:30.000Z',
        },
        steered_input: {
          event_id: outcomeEvtId,
          message_id: outcomeMsgId,
          received_at: '2026-02-01T09:57:00.000Z',
        },
      }),
    });

    // 07: initial_receiver_workspace when receivers_locked = 1 and gen = 0 without override, PLUS URL repo in unlocked project -> requested_path: null
    seedProjectMember(db, {
      project_id: lockedProj,
      agent_id: aUrlPath,
      participation_connector_id: cSender,
      session_generation: 0,
      session_request_id: null,
      initial_receiver_workspace: '/srv/locked-init',
    });
    seedProjectMember(db, {
      project_id: urlUnlockedProj,
      agent_id: aUrlPath,
      participation_connector_id: cSender,
      session_generation: 0,
      session_request_id: null,
      initial_receiver_workspace: '/srv/ignored-when-unlocked',
    });

    return { teamId, emptyTeamId, lockedProj, urlUnlockedProj, aOutcomeTz, aCorrupt, cCorrupt, aSender, cSender };
  });

  await runtime.close();

  const connCorruptPrincipal = {
    kind: 'connector',
    principal_id: ids.cCorrupt,
    team_id: ids.teamId,
    agent_id: ids.aCorrupt,
    connector_id: ids.cCorrupt,
    allowed_project_ids: [ids.lockedProj, ids.urlUnlockedProj],
    permissions: ['messages.send'],
  };
  const connOtherPrincipal = {
    kind: 'connector',
    principal_id: ids.cSender,
    team_id: ids.teamId,
    agent_id: ids.aSender,
    connector_id: ids.cSender,
    allowed_project_ids: [ids.lockedProj, ids.urlUnlockedProj],
    permissions: ['messages.send'],
  };

  return {
    id: 'scenario-edge-cases',
    db_path: path.join(dataDir, 'harnesshub.db'),
    now_iso: nowIso,
    admin_principal_id: 'desktop-admin',
    initialize_csharp_db: false,
    calls: [
      { id: 'edge.members.locked_admin', mode: 'service_call', service: 'queries', method: 'GetMembersAsync(System.Guid)', arguments: [ids.lockedProj], principal: { kind: 'admin' } },
      { id: 'edge.members.locked_desktop_modern', mode: 'desktop_rpc', service: 'queries', method: 'GetMembersAsync(System.Guid)', arguments: [ids.lockedProj], headers: ALL_CAPABILITY_HEADERS },
      { id: 'edge.members.corrupt_self_conn', mode: 'service_call', service: 'queries', method: 'GetMembersAsync(System.Guid)', arguments: [ids.lockedProj], principal: connCorruptPrincipal },
      { id: 'edge.members.other_conn', mode: 'service_call', service: 'queries', method: 'GetMembersAsync(System.Guid)', arguments: [ids.lockedProj], principal: connOtherPrincipal },
      { id: 'edge.members.url_unlocked', mode: 'service_call', service: 'queries', method: 'GetMembersAsync(System.Guid)', arguments: [ids.urlUnlockedProj], principal: { kind: 'admin' } },
      { id: 'edge.status.tz_extensions', mode: 'service_call', service: 'queries', method: 'GetMemberStatusAsync(System.Guid,System.Guid)', arguments: [ids.lockedProj, ids.aOutcomeTz], principal: { kind: 'admin' } },
      { id: 'edge.archived.empty_team', mode: 'service_call', service: 'admin', method: 'GetArchivedProjectsAsync(System.Guid)', arguments: [ids.emptyTeamId], principal: { kind: 'admin' } },
    ],
  };
}

export async function createLegacyRowControlScenario(rootTempDir) {
  const dataDir = path.join(rootTempDir, 'scenario-legacy-rows');
  fs.mkdirSync(dataDir, { recursive: true });
  const nowIso = '2026-02-01T10:02:00.000Z';

  const runtime = new WorkerStorageRuntime({
    dataDir,
    tenantId: crypto.randomUUID(),
    ...createIsolatedStorageOptions(),
  });
  await runtime.start();

  const ids = await runtime.withWrite((db) => {
    const teamId = seedTeam(db, { name: 'Legacy Row Control Team' });
    const agentAlice = seedAgent(db, { team_id: teamId, name: 'alice' });
    const agentForeign = seedAgent(db, { team_id: teamId, name: 'bob' });
    const connAlice = seedConnector(db, { agent_id: agentAlice, last_seen_at: nowIso });
    const connForeign = seedConnector(db, { agent_id: agentForeign, last_seen_at: nowIso });

    const projRev = seedProject(db, { team_id: teamId, name: 'Legacy Ext Revision' });
    const branchRev = seedConversationBranch(db, { project_id: projRev, ordinal: 1 });
    db.prepare('UPDATE projects SET active_branch_id = ?, branch_revision = 1 WHERE id = ?').run(branchRev, projRev);

    const projUpdated = seedProject(db, { team_id: teamId, name: 'Legacy Ext UpdatedAt' });
    const branchUpdated = seedConversationBranch(db, { project_id: projUpdated, ordinal: 1 });
    db.prepare('UPDATE projects SET active_branch_id = ?, branch_revision = 1 WHERE id = ?').run(branchUpdated, projUpdated);

    const projMissingInstall = seedProject(db, { team_id: teamId, name: 'Missing Installation Id' });
    const branchMissingInstall = seedConversationBranch(db, { project_id: projMissingInstall, ordinal: 1 });
    db.prepare('UPDATE projects SET active_branch_id = ?, branch_revision = 1 WHERE id = ?').run(branchMissingInstall, projMissingInstall);

    db.prepare('UPDATE connectors SET project_allowlist_json = ? WHERE id IN (?, ?)').run(
      JSON.stringify([projRev, projUpdated, projMissingInstall]),
      connAlice,
      connForeign,
    );

    // 1. Legacy extra `revision: 4` on extension_selection_json (other fields valid)
    seedProjectMember(db, {
      project_id: projRev,
      agent_id: agentAlice,
      participation_connector_id: connAlice,
      extension_selection_json: JSON.stringify({
        revision: 4,
        catalog_version: 'c'.repeat(64),
        extension_ids: ['mcp.git'],
        definition_versions: { 'mcp.git': 'd'.repeat(64) },
      }),
    });
    seedProjectMember(db, { project_id: projRev, agent_id: agentForeign, participation_connector_id: null });

    // 2. Legacy extra `updated_at` on extension_selection_json (no `revision`)
    seedProjectMember(db, {
      project_id: projUpdated,
      agent_id: agentAlice,
      participation_connector_id: connAlice,
      extension_selection_json: JSON.stringify({
        catalog_version: 'e'.repeat(64),
        extension_ids: ['mcp.git'],
        updated_at: '2026-02-01T09:00:00.000Z',
      }),
    });

    // 3. Valid `extension_selection_json` with `definition_versions`, plus `state_json` missing only `installation_id`
    const reqMissing = crypto.randomUUID();
    const installMissing = crypto.randomUUID();
    const instMissing = crypto.randomUUID();
    const midMissing = seedProjectMember(db, {
      project_id: projMissingInstall,
      agent_id: agentAlice,
      participation_connector_id: connAlice,
      session_generation: 1,
      session_request_id: reqMissing,
      session_mode: 'resume',
      extension_selection_json: JSON.stringify({
        catalog_version: 'f'.repeat(64),
        extension_ids: ['mcp.git'],
        definition_versions: { 'mcp.git': '1'.repeat(64) },
      }),
    });
    db.prepare(
      'INSERT INTO receiver_leases (connector_id, installation_id, receiver_instance_id, instance_started_at, max_seq, lease_expires_at, updated_at) VALUES (?, ?, ?, ?, ?, ?, ?)',
    ).run(connAlice, installMissing, instMissing, '2026-02-01T09:40:00.000Z', 1, '2026-02-01T10:05:00.000Z', '2026-02-01T10:01:00.000Z');
    const missingInstallState = buildValidReceiverReportState({
      membershipId: midMissing,
      installationId: installMissing,
      receiverInstanceId: instMissing,
      session: 'ready',
      activity: 'idle',
    });
    delete missingInstallState.installation_id;
    db.prepare(
      'INSERT INTO receiver_reports (id, project_id, agent_id, membership_id, connector_id, installation_id, receiver_instance_id, instance_started_at, seq, session, activity, state_json, reported_at, expires_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(
      crypto.randomUUID(),
      projMissingInstall,
      agentAlice,
      midMissing,
      connAlice,
      installMissing,
      instMissing,
      '2026-02-01T09:40:00.000Z',
      1,
      'ready',
      'idle',
      JSON.stringify(missingInstallState),
      '2026-02-01T09:58:00.000Z',
      '2026-02-01T10:05:00.000Z',
    );
    db.prepare(
      'INSERT INTO receiver_turn_stops (request_id, project_id, membership_id, connector_id, receiver_instance_id, generation, execution_id, action_id, state, requested_at, completed_at, branch_id) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(
      crypto.randomUUID(),
      projMissingInstall,
      midMissing,
      connAlice,
      instMissing,
      1,
      crypto.randomUUID(),
      `e${crypto.randomUUID().replaceAll('-', '')}`,
      'interrupted',
      '2026-02-01T09:57:00.000Z',
      '2026-02-01T09:57:05.000Z',
      null,
    );

    return { teamId, agentForeign, connForeign, projRev, branchRev, projUpdated, projMissingInstall };
  });

  await runtime.close();

  const foreignConnPrincipal = {
    kind: 'connector',
    principal_id: ids.connForeign,
    team_id: ids.teamId,
    agent_id: ids.agentForeign,
    connector_id: ids.connForeign,
    allowed_project_ids: [ids.projRev],
    permissions: ['messages.send'],
  };

  return {
    id: 'scenario-legacy-rows',
    db_path: path.join(dataDir, 'harnesshub.db'),
    now_iso: nowIso,
    admin_principal_id: 'desktop-admin',
    initialize_csharp_db: false,
    meta: { projRev: ids.projRev },
    calls: [
      { id: 'legacy.ext_revision.desktop_modern', mode: 'desktop_rpc', service: 'queries', method: 'GetMembersAsync(System.Guid)', arguments: [ids.projRev], headers: ALL_CAPABILITY_HEADERS },
      { id: 'legacy.ext_revision.branch_desktop', mode: 'desktop_rpc', service: 'queries', method: 'GetBranchMembersAsync(System.Guid,System.Guid)', arguments: [ids.projRev, ids.branchRev], headers: ALL_CAPABILITY_HEADERS },
      { id: 'legacy.ext_revision.foreign_conn_ok', mode: 'service_call', service: 'queries', method: 'GetMembersAsync(System.Guid)', arguments: [ids.projRev], principal: foreignConnPrincipal },
      { id: 'legacy.ext_updated_at.desktop_modern', mode: 'desktop_rpc', service: 'queries', method: 'GetMembersAsync(System.Guid)', arguments: [ids.projUpdated], headers: ALL_CAPABILITY_HEADERS },
      { id: 'legacy.missing_installation_id.service', mode: 'service_call', service: 'queries', method: 'GetMembersAsync(System.Guid)', arguments: [ids.projMissingInstall], principal: { kind: 'admin' } },
      { id: 'legacy.missing_installation_id.desktop_modern', mode: 'desktop_rpc', service: 'queries', method: 'GetMembersAsync(System.Guid)', arguments: [ids.projMissingInstall], headers: ALL_CAPABILITY_HEADERS },
    ],
  };
}
