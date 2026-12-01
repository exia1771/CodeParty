/**
 * C# parity tests for the snapshot runtime aggregates:
 * `BuildActiveRuns` (+ run tree/telemetry), project-scope `BuildUsage`, and
 * `BuildActiveReceiverTurns`, all against one already-open SQLite read.
 */
import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import test from 'node:test';
import { DatabaseSync } from 'node:sqlite';

import { createAdminPrincipal } from '../../src/commands/principal.mjs';
import { RawJsonNumber } from '../../src/contracts/json.mjs';
import {
  buildActiveRuns,
  buildProjectUsage,
  buildSnapshotRuntime,
} from '../../src/queries/snapshot/runtime/index.mjs';
import {
  seedAgent,
  seedConnector,
  seedConversationBranch,
  seedExecutionSpanAndReport,
  seedProject,
  seedProjectMember,
  seedRun,
  seedTask,
  seedTeam,
  withStorageRuntime,
} from '../project-queries/helpers.mjs';

const NOW_MS = Date.parse('2026-02-01T10:00:00.000Z');
const ADMIN = createAdminPrincipal({ principalId: 'local-user' });

function runtimeReport({
  runId,
  spanId,
  input,
  output,
  inputQuality = 'reported',
  outputQuality = 'reported',
  costAmount,
  costCurrency = 'USD',
  costQuality = 'reported',
  used = 1000,
  window = 2000,
  childrenVisibility = 'complete',
}) {
  return {
    contract_version: '1.0',
    report_id: crypto.randomUUID(),
    run_id: runId,
    span_id: spanId,
    seq: 1,
    observed_at: '2026-02-01T09:59:30.000Z',
    usage_group_id: 'synthetic',
    model: { basis: 'effective' },
    reasoning: { basis: 'effective' },
    activity: { state: 'working' },
    context: {
      used_tokens: { value: used, quality: 'reported' },
      window_tokens: { value: window, quality: 'reported' },
      basis: 'exact_window',
    },
    usage: {
      coverage: 'self',
      input_tokens: { value: input, quality: inputQuality },
      output_tokens: { value: output, quality: outputQuality },
      cached_input_tokens: { value: 0, quality: 'reported' },
      reasoning_output_tokens: { value: 0, quality: 'reported' },
    },
    cost: { amount: costAmount, currency: costCurrency, quality: costQuality, coverage: 'self' },
    children_visibility: childrenVisibility,
  };
}

function seedRuntimeFixture(db) {
  const teamId = seedTeam(db, { name: 'Runtime Team', user_call_name: 'Captain' });
  const agentId = seedAgent(db, { team_id: teamId, name: 'Alice' });
  const connectorId = seedConnector(db, { agent_id: agentId });
  const projectId = seedProject(db, { team_id: teamId, name: 'Runtime Group' });
  const branchId = seedConversationBranch(db, { project_id: projectId, ordinal: 1 });
  db.prepare('UPDATE projects SET active_branch_id = ? WHERE id = ?').run(branchId, projectId);

  const requestId = crypto.randomUUID();
  const membershipId = seedProjectMember(db, {
    project_id: projectId,
    agent_id: agentId,
    participation_connector_id: connectorId,
    session_generation: 1,
    session_request_id: requestId,
  });

  // Active run with a root + child telemetry tree.
  const activeTask = seedTask(db, {
    project_id: projectId,
    title: 'Active task',
    owner_agent_id: agentId,
    state: 'Running',
  });
  const activeRun = seedRun(db, {
    task_id: activeTask,
    agent_id: agentId,
    reporter_connector_id: connectorId,
    execution_state: 'Running',
    started_at: '2026-02-01T09:50:00.000Z',
  });
  const rootSpan = crypto.randomUUID();
  const childSpan = crypto.randomUUID();
  seedExecutionSpanAndReport(db, {
    run_id: activeRun,
    span_id: rootSpan,
    kind: 'Root',
    label: 'Main Turn',
    report: runtimeReport({
      runId: activeRun,
      spanId: rootSpan,
      input: 100,
      output: 40,
      costAmount: '0.0015',
      used: 3000,
      window: 2000,
    }),
    received_at: '2026-02-01T09:59:30.000Z',
  });
  seedExecutionSpanAndReport(db, {
    run_id: activeRun,
    span_id: childSpan,
    parent_span_id: rootSpan,
    kind: 'SubAgent',
    label: 'Child',
    report: runtimeReport({
      runId: activeRun,
      spanId: childSpan,
      input: 50,
      output: 10,
      inputQuality: 'estimated',
      costAmount: '0.0005',
      costQuality: 'estimated',
    }),
    received_at: '2026-02-01T09:59:31.000Z',
  });

  // Second active run without spans must stay in active_runs and make usage partial.
  const emptyTask = seedTask(db, { project_id: projectId, title: 'Empty active task', state: 'Running' });
  seedRun(db, {
    task_id: emptyTask,
    agent_id: agentId,
    reporter_connector_id: connectorId,
    execution_state: 'Running',
    started_at: '2026-02-01T09:55:00.000Z',
  });

  // Terminal run still contributes to project usage.
  const doneTask = seedTask(db, { project_id: projectId, title: 'Done task', state: 'Completed' });
  const doneRun = seedRun(db, {
    task_id: doneTask,
    agent_id: agentId,
    reporter_connector_id: connectorId,
    execution_state: 'Succeeded',
    started_at: '2026-02-01T09:40:00.000Z',
    ended_at: '2026-02-01T09:58:00.000Z',
  });
  const doneSpan = crypto.randomUUID();
  seedExecutionSpanAndReport(db, {
    run_id: doneRun,
    span_id: doneSpan,
    kind: 'Root',
    label: 'Done',
    report: runtimeReport({
      runId: doneRun,
      spanId: doneSpan,
      input: 25,
      output: 5,
      costAmount: '0.00025',
      costCurrency: 'EUR',
    }),
    received_at: '2026-02-01T09:58:00.000Z',
  });

  const receiverInstanceId = crypto.randomUUID();
  const installationId = crypto.randomUUID();
  db.prepare(
    'INSERT INTO receiver_leases (connector_id, installation_id, receiver_instance_id, instance_started_at, max_seq, lease_expires_at, updated_at) '
    + 'VALUES (?, ?, ?, ?, ?, ?, ?)',
  ).run(
    connectorId,
    installationId,
    receiverInstanceId,
    '2026-02-01T09:50:00.000Z',
    7,
    '2026-02-01T10:05:00.000Z',
    '2026-02-01T09:59:40.000Z',
  );
  const executionId = crypto.randomUUID();
  const actionId = `e${crypto.randomUUID().replaceAll('-', '')}`;
  const stopRequestId = crypto.randomUUID();
  db.prepare(
    'INSERT INTO receiver_turn_stops (request_id, project_id, membership_id, connector_id, receiver_instance_id, '
    + 'generation, execution_id, action_id, state, requested_at, completed_at, branch_id) '
    + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(
    stopRequestId,
    projectId,
    membershipId,
    connectorId,
    receiverInstanceId,
    1,
    executionId,
    actionId,
    'interrupted',
    '2026-02-01T09:59:36.000Z',
    '2026-02-01T09:59:40.000Z',
    null,
  );
  db.prepare(
    'INSERT INTO receiver_reports (id, project_id, agent_id, membership_id, connector_id, installation_id, '
    + 'receiver_instance_id, instance_started_at, seq, session, activity, state_json, reported_at, expires_at) '
    + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(
    crypto.randomUUID(),
    projectId,
    agentId,
    membershipId,
    connectorId,
    installationId,
    receiverInstanceId,
    '2026-02-01T09:50:00.000Z',
    7,
    'ready',
    'responding',
    JSON.stringify({
      membership_id: membershipId,
      installation_id: installationId,
      receiver_instance_id: receiverInstanceId,
      instance_started_at: '2026-02-01T09:50:00.000Z',
      seq: 7,
      ttl_seconds: 300,
      receiver: {
        implementation: 'harnesshub-test',
        implementation_version: '1.0.0',
        profile_version: '1',
        transport: 'stdio',
      },
      capabilities: { turn_controls: { state: 'supported' } },
      session: 'ready',
      activity: 'responding',
      activity_since: '2026-02-01T09:59:30.000Z',
      queue: { queued: 0, in_flight: 1, waiting_user: 0, failed: 0, unknown: 0 },
      workspace: { generation: 1, request_id: requestId, state: 'ready' },
      active_turn: {
        execution_id: executionId,
        action_id: actionId,
        started_at: '2026-02-01T09:59:35.000Z',
      },
    }),
    '2026-02-01T09:59:40.000Z',
    '2026-02-01T10:05:00.000Z',
  );

  return {
    teamId,
    agentId,
    connectorId,
    projectId,
    branchId,
    membershipId,
    activeRun,
    activeTask,
    emptyTask,
    doneRun,
    doneTask,
    receiverInstanceId,
    executionId,
    actionId,
    requestId,
    stopRequestId,
  };
}

test('buildSnapshotRuntime aggregates non-empty active runs, usage, and active receiver turns', async () => {
  await withStorageRuntime(async ({ runtime }) => {
    const seeded = await runtime.withWrite((db) => seedRuntimeFixture(db));

    const snapshot = await runtime.withRead((db) => {
      const project = db.prepare('SELECT * FROM projects WHERE id = ?').get(seeded.projectId);
      return buildSnapshotRuntime(db, { project, nowMs: NOW_MS, principal: ADMIN });
    });

    assert.equal(snapshot.active_runs.length, 2);
    const [first, second] = snapshot.active_runs;
    assert.equal(first.run_id, seeded.activeRun);
    assert.equal(first.task_id, seeded.activeTask);
    assert.equal(first.execution_state, 'running');
    assert.equal(first.root.kind, 'root');
    assert.equal(first.root.freshness, 'current');
    assert.equal(first.root.quality, 'reported');
    assert.equal(first.root.children_visibility, 'complete');
    assert.equal(first.root.over_limit, true);
    assert.equal(first.root.children.length, 1);
    assert.equal(first.root.children[0].kind, 'sub_agent');
    assert.equal(first.root.children[0].quality, 'estimated');
    assert.deepEqual(Object.keys(first.root.latest), [
      'contract_version', 'report_id', 'run_id', 'span_id', 'seq', 'observed_at', 'usage_group_id',
      'model', 'reasoning', 'activity', 'context', 'usage', 'cost', 'children_visibility',
    ]);
    assert.deepEqual(first.root.latest.model, {
      provider: null, id: null, display_name: null, basis: 'effective', source: null,
    });
    assert.deepEqual(first.root.latest.reasoning, { effort_raw: null, basis: 'effective', source: null });
    assert.deepEqual(first.root.latest.activity, { state: 'working', summary: null });
    assert.deepEqual(first.root.latest.context, {
      used_tokens: { value: 3000, quality: 'reported', source: null },
      window_tokens: { value: 2000, quality: 'reported', source: null },
      basis: 'exact_window',
      compaction_count: null,
      public_summary: null,
    });
    assert.deepEqual(first.root.latest.usage.input_tokens, { value: 100, quality: 'reported', source: null });
    assert.deepEqual(first.root.latest.cost, {
      amount: '0.0015', currency: 'USD', quality: 'reported', coverage: 'self', basis: null, source: null,
    });
    assert.equal(Object.hasOwn(first.root.latest, 'extensions'), false);
    assert.equal(second.root, null);
    assert.equal(second.run_id !== first.run_id, true);

    assert.equal(snapshot.usage.scope, 'project');
    assert.equal(snapshot.usage.scope_id, seeded.projectId);
    assert.deepEqual(snapshot.usage.input_tokens, { value: 175, quality: 'estimated', completeness: 'partial' });
    assert.deepEqual(snapshot.usage.output_tokens, { value: 55, quality: 'reported', completeness: 'partial' });
    assert.deepEqual(snapshot.usage.total_tokens, { value: 230, quality: 'estimated', completeness: 'partial' });
    assert.deepEqual(snapshot.usage.cost_by_currency, [
      { currency: 'EUR', amount: '0.00025', quality: 'reported', completeness: 'partial' },
      { currency: 'USD', amount: '0.002', quality: 'estimated', completeness: 'partial' },
    ]);
    assert.equal(snapshot.usage.as_of, '2026-02-01T09:59:31.000Z');
    assert.equal(snapshot.usage.context, null);

    assert.equal(snapshot.active_receiver_turns.length, 1);
    const target = snapshot.active_receiver_turns[0];
    assert.equal(target.project_id, seeded.projectId);
    assert.equal(target.project_name, 'Runtime Group');
    assert.equal(target.agent_id, seeded.agentId);
    assert.equal(target.agent_name, 'Alice');
    assert.equal(target.membership_id, seeded.membershipId);
    assert.equal(target.connector_id, seeded.connectorId);
    assert.equal(target.receiver_instance_id, seeded.receiverInstanceId);
    assert.equal(target.generation, 1);
    assert.equal(target.active_turn.execution_id, seeded.executionId);
    assert.equal(target.active_turn.action_id, seeded.actionId);
    assert.equal(target.active_turn.started_at, '2026-02-01T09:59:35.000Z');
    assert.equal(target.turn_stop.request_id, seeded.stopRequestId);
    assert.equal(target.turn_stop.state, 'interrupted');
    assert.equal(target.turn_stop.execution_id, seeded.executionId);
    assert.equal(target.turn_stop.action_id, seeded.actionId);
    assert.equal(target.can_stop, true);
  });
});

test('int64 runtime counters stay exact in latest and project usage totals', async () => {
  await withStorageRuntime(async ({ runtime }) => {
    const seeded = await runtime.withWrite((db) => {
      const teamId = seedTeam(db, { name: 'Int64 Team' });
      const agentId = seedAgent(db, { team_id: teamId, name: 'Int64 Agent' });
      const connectorId = seedConnector(db, { agent_id: agentId });
      const projectId = seedProject(db, { team_id: teamId, name: 'Int64 Group' });
      const branchId = seedConversationBranch(db, { project_id: projectId, ordinal: 1 });
      db.prepare('UPDATE projects SET active_branch_id = ? WHERE id = ?').run(branchId, projectId);
      seedProjectMember(db, { project_id: projectId, agent_id: agentId, participation_connector_id: connectorId });
      const taskId = seedTask(db, { project_id: projectId, title: 'Int64 task', state: 'Running' });
      const runId = seedRun(db, {
        task_id: taskId,
        agent_id: agentId,
        reporter_connector_id: connectorId,
        execution_state: 'Running',
        started_at: '2026-02-01T09:50:00.000Z',
      });
      const spanId = crypto.randomUUID();
      seedExecutionSpanAndReport(db, {
        run_id: runId,
        span_id: spanId,
        kind: 'Root',
        report: runtimeReport({
          runId,
          spanId,
          input: new RawJsonNumber('9007199254740993'),
          output: 130,
          costAmount: '0.001',
        }),
        received_at: '2026-02-01T09:59:30.000Z',
      });
      return { projectId };
    });

    const snapshot = await runtime.withRead((db) => {
      const project = db.prepare('SELECT * FROM projects WHERE id = ?').get(seeded.projectId);
      return buildSnapshotRuntime(db, { project, nowMs: NOW_MS, principal: ADMIN });
    });

    const latestValue = snapshot.active_runs[0].root.latest.usage.input_tokens.value;
    assert.equal(latestValue instanceof RawJsonNumber, true);
    assert.equal(latestValue.lexeme, '9007199254740993');
    assert.equal(JSON.stringify(latestValue), '9007199254740993');

    assert.equal(snapshot.usage.input_tokens.value instanceof RawJsonNumber, true);
    assert.equal(snapshot.usage.input_tokens.value.lexeme, '9007199254740993');
    assert.equal(snapshot.usage.output_tokens.value, 130);
    assert.equal(snapshot.usage.total_tokens.value instanceof RawJsonNumber, true);
    assert.equal(snapshot.usage.total_tokens.value.lexeme, '9007199254741123');
  });
});

test('buildActiveRuns/buildProjectUsage accept the same open db and expose C#-shaped outputs', async () => {
  await withStorageRuntime(async ({ runtime }) => {
    const seeded = await runtime.withWrite((db) => seedRuntimeFixture(db));
    await runtime.withRead((db) => {
      const runs = buildActiveRuns(db, seeded.projectId, NOW_MS);
      assert.equal(runs.length, 2);
      assert.equal(runs[0].root.children_visibility, 'complete');
      const usage = buildProjectUsage(db, seeded.projectId, NOW_MS);
      assert.equal(usage.input_tokens.value, 175);
      assert.equal(usage.cost_by_currency.length, 2);
    });
  });
});

test('buildActiveRuns accepts both telemetry threshold namings', async () => {
  await withStorageRuntime(async ({ runtime }) => {
    const seeded = await runtime.withWrite((db) => {
      const teamId = seedTeam(db, { name: 'Freshness Team' });
      const agentId = seedAgent(db, { team_id: teamId, name: 'Freshness Agent' });
      const connectorId = seedConnector(db, { agent_id: agentId });
      const projectId = seedProject(db, { team_id: teamId, name: 'Freshness Group' });
      const branchId = seedConversationBranch(db, { project_id: projectId, ordinal: 1 });
      db.prepare('UPDATE projects SET active_branch_id = ? WHERE id = ?').run(branchId, projectId);
      const taskId = seedTask(db, { project_id: projectId, title: 'Freshness task', state: 'Running' });
      const runId = seedRun(db, {
        task_id: taskId,
        agent_id: agentId,
        reporter_connector_id: connectorId,
        execution_state: 'Running',
        started_at: '2026-02-01T09:50:00.000Z',
      });
      const spanId = crypto.randomUUID();
      // Age is 40s at NOW_MS: default stale threshold (30s) => stale.
      seedExecutionSpanAndReport(db, {
        run_id: runId,
        span_id: spanId,
        kind: 'Root',
        report: runtimeReport({ runId, spanId, input: 1, output: 1, costAmount: '0.001' }),
        received_at: '2026-02-01T09:59:20.000Z',
      });
      return { projectId };
    });

    await runtime.withRead((db) => {
      const camel = buildActiveRuns(db, seeded.projectId, NOW_MS, {
        telemetryStaleSeconds: 45,
        telemetryUnavailableSeconds: 120,
      });
      assert.equal(camel[0].root.freshness, 'current');
      const short = buildActiveRuns(db, seeded.projectId, NOW_MS, {
        staleSeconds: 45,
        unavailableSeconds: 120,
      });
      assert.equal(short[0].root.freshness, 'current');
      const defaults = buildActiveRuns(db, seeded.projectId, NOW_MS);
      assert.equal(defaults[0].root.freshness, 'stale');
    });
  });
});

test('buildSnapshotRuntime degrades old/partial schemas to empty runs, unknown usage, and no receivers', async () => {
  const db = new DatabaseSync(':memory:');
  try {
    db.exec('CREATE TABLE projects (id TEXT NOT NULL PRIMARY KEY)');
    const projectId = crypto.randomUUID();
    db.prepare('INSERT INTO projects (id) VALUES (?)').run(projectId);
    const project = db.prepare('SELECT * FROM projects WHERE id = ?').get(projectId);

    const snapshot = await buildSnapshotRuntime(db, { project, nowMs: NOW_MS, principal: ADMIN });
    assert.deepEqual(snapshot.active_runs, []);
    assert.deepEqual(snapshot.active_receiver_turns, []);
    assert.deepEqual(snapshot.usage, {
      input_tokens: { value: null, quality: 'unknown', completeness: 'unknown' },
      output_tokens: { value: null, quality: 'unknown', completeness: 'unknown' },
      total_tokens: { value: null, quality: 'unknown', completeness: 'unknown' },
      cost_by_currency: [],
      context: null,
      scope: 'project',
      scope_id: projectId,
      as_of: null,
    });
  } finally {
    db.close();
  }
});
