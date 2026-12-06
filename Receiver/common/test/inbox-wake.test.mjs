// Per-project inbox_wake SSE wakeup: wakes only the target project's existing
// poll flow, coalesces bursts while pulling without parallel reads, never
// advances cursors from wake events, and falls back to polling on legacy Hubs.
import test from 'node:test';
import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { mkdtemp, mkdir, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { createConnector } from '../connector.mjs';
import { CODEX_HARNESS } from '../../codex-app-server/src/connector.mjs';

const P1 = '11111111-1111-4111-8111-111111111111';
const P2 = '22222222-2222-4222-8222-222222222222';
const M1 = '33333333-3333-4333-8333-333333333333';
const M2 = '44444444-4444-4444-8444-444444444444';
const AGENT = '55555555-5555-4555-8555-555555555555';
const CONN = '66666666-6666-4666-8666-666666666666';
const HUB_ID = '77777777-7777-4777-8777-777777777777';
const EVT1 = '88888888-8888-4888-8888-888888888881';
const MSG1 = '99999999-9999-4999-8999-999999999991';
const EVT2 = '88888888-8888-4888-8888-888888888882';
const MSG2 = '99999999-9999-4999-8999-999999999992';
const EVT3 = '88888888-8888-4888-8888-888888888883';
const MSG3 = '99999999-9999-4999-8999-999999999993';
const BR_A = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa';
const BR_B = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb';
const REQ_B = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc';
const REQ_A = 'dddddddd-dddd-4ddd-8ddd-dddddddddddd';

async function until(check, timeoutMs = 4000) {
  const deadline = Date.now() + timeoutMs;
  while (!check()) {
    if (Date.now() > deadline) throw new Error('Synthetic fixture timeout');
    await new Promise(resolve => setTimeout(resolve, 10));
  }
}

class Runtime extends EventEmitter {
  constructor() {
    super();
    this.nextId = 0;
    this.prompts = [];
  }
  async start() { return { name: 'codex-synthetic', version: '0.169.0' }; }
  async open() { return `thread-${++this.nextId}`; }
  async prompt(threadId, _text, { beforeInput }) {
    await beforeInput();
    this.prompts.push(threadId);
    return { status: 'completed', finalAnswer: false };
  }
  getMetadata() { return {}; }
  getPermissionMode() { return null; }
  extensionsSupported() { return false; }
  async close() {}
  async stop() {}
}

class TimingRuntime extends Runtime {
  constructor() {
    super();
    this.held = [];
    this.progressGates = [];
    this.released = false;
  }

  async prompt(threadId, _text, { beforeInput, onInputSubmitted, onTiming } = {}) {
    await beforeInput?.();
    this.prompts.push(threadId);
    onInputSubmitted?.();
    const gate = Promise.withResolvers();
    this.progressGates.push(gate);
    await gate.promise;
    onTiming?.('native-prompt-first-progress', { kind: 'tool', elapsedMs: 0 });
    if (!this.released) await new Promise(resolve => this.held.push(resolve));
    return { status: 'completed', finalAnswer: false };
  }

  progress() { for (const gate of this.progressGates.splice(0)) gate.resolve(); }
  release() {
    this.released = true;
    this.progress();
    for (const resolve of this.held.splice(0)) resolve();
  }
}

async function setup(t, { inboxMs = 60000, workspaceEvents = true, branchSessions = false, turnProgress = false, runtime: suppliedRuntime = null } = {}) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-inbox-wake-'));
  const workspaceDir = path.join(dir, 'workspace');
  await mkdir(workspaceDir);
  const workspaceA = { generation: 0, request_id: null, requested_path: workspaceDir, history_after_event_seq: 0, state: 'pending',
    ...(branchSessions ? { branch_id: BR_A, mode: 'fresh' } : {}) };
  const workspaceB = { generation: 1, request_id: REQ_B, requested_path: workspaceDir, history_after_event_seq: 0, state: 'pending',
    branch_id: BR_B, mode: 'fresh' };
  const workspaceP2 = { generation: 0, request_id: null, requested_path: workspaceDir, history_after_event_seq: 0, state: 'pending',
    ...(branchSessions ? { branch_id: BR_A, mode: 'fresh' } : {}) };
  const runtime = suppliedRuntime ?? new Runtime();
  const projects = [
    { project_id: P1, name: 'P1', conversation_kind: 'direct', membership_id: M1 },
    { project_id: P2, name: 'P2', conversation_kind: 'direct', membership_id: M2 },
  ];
  const inboxes = new Map([[P1, []], [P2, []]]);
  const pullCounts = new Map([[P1, 0], [P2, 0]]);
  const inFlight = new Map([[P1, 0], [P2, 0]]);
  const maxConcurrent = new Map([[P1, 0], [P2, 0]]);
  const eventQueries = [];
  const reports = [];
  const heldPulls = new Set();
  const heldContexts = new Set();
  let holdNextPull = null;
  let holdNextContext = null;

  // Controllable SSE stream queue.
  const frames = [];
  let waitFrame = null;
  let disconnect = false;
  const emitFrame = frame => {
    frames.push(frame);
    const resolve = waitFrame;
    waitFrame = null;
    resolve?.();
  };
  const disconnectEvents = () => {
    disconnect = true;
    const resolve = waitFrame;
    waitFrame = null;
    resolve?.();
  };

  const hub = {
    async loadContractVersion() {},
    async meta() {
      return {
        hub_instance_id: HUB_ID,
        entries: {
          receiver_reports: true,
          receiver_workspaces: true,
          ...(workspaceEvents ? { receiver_workspace_events: true } : {}),
          ...(branchSessions ? { conversation_branches: true, branch_sessions: true, receiver_workspace_intents: true } : {}),
          ...(turnProgress ? { receiver_turn_controls: true, receiver_turn_progress: true } : {}),
          action_outputs: true,
          message_lookup: true,
        },
      };
    },
    async *events(url, query, { signal }) {
      eventQueries.push({ url, query });
      while (!signal.aborted) {
        if (disconnect) { disconnect = false; return; }
        while (frames.length) yield frames.shift();
        await new Promise(resolve => {
          const wake = () => {
            signal.removeEventListener('abort', wake);
            resolve();
          };
          waitFrame = wake;
          signal.addEventListener('abort', wake, { once: true });
        });
      }
    },
    async get(url, query = {}) {
      if (url === '/api/v1/projects') return { projects: projects.map(({ membership_id: _, ...p }) => p) };
      if (url === '/api/v1/receiver-workspaces') {
        return {
          connector_id: CONN,
          receiver_instance_id: query.receiver_instance_id,
          workspaces: [
            { project_id: P1, membership_id: M1, branch_id: BR_A, workspace: workspaceA },
            { project_id: P1, membership_id: M1, branch_id: BR_B, workspace: workspaceB },
            { project_id: P2, membership_id: M2, branch_id: BR_A, workspace: workspaceP2 },
          ],
        };
      }
      for (const project of projects) {
        if (url === `/api/v1/projects/${project.project_id}/members`) {
          return { members: [{ membership_id: project.membership_id,
            ...(branchSessions ? { workspace: project.project_id === P1 ? workspaceA : workspaceP2 } : {}) }] };
        }
        if (url === `/api/v1/projects/${project.project_id}/participation/context`) {
          if (holdNextContext) {
            const gate = holdNextContext;
            holdNextContext = null;
            gate.entered = true;
            await gate.release.promise;
            heldContexts.delete(gate);
          }
          const workspace = project.project_id === P1
            ? (query.branch_id === BR_B ? workspaceB : workspaceA)
            : workspaceP2;
          return {
            project: { project_id: project.project_id, name: project.name, conversation_kind: project.conversation_kind },
            membership_id: project.membership_id, agent_id: AGENT, connector_id: CONN,
            context_version: '1', permissions: ['messages.send'], workspace,
          };
        }
        if (url === `/api/v1/projects/${project.project_id}/snapshot`) return { event_cursor: 0 };
        if (url === `/api/v1/projects/${project.project_id}/inbox`) {
          pullCounts.set(project.project_id, pullCounts.get(project.project_id) + 1);
          const active = inFlight.get(project.project_id) + 1;
          inFlight.set(project.project_id, active);
          maxConcurrent.set(project.project_id, Math.max(maxConcurrent.get(project.project_id), active));
          try {
            if (holdNextPull && holdNextPull.projectId === project.project_id) {
              const gate = holdNextPull;
              holdNextPull = null;
              gate.entered = true;
              await gate.release.promise;
              heldPulls.delete(gate);
            }
            const items = inboxes.get(project.project_id).filter(item => item.event_seq > (query.after ?? 0));
            return { items };
          } finally {
            inFlight.set(project.project_id, inFlight.get(project.project_id) - 1);
          }
        }
        if (url.startsWith(`/api/v1/projects/${project.project_id}/messages/`)) {
          return { message_id: url.split('/').at(-1), body: 'Synthetic wake input', kind: 'text', author_agent_id: null };
        }
        if (url.startsWith(`/api/v1/projects/${project.project_id}/actions/`)) {
          return { items: [] };
        }
      }
      throw new Error(`Unexpected synthetic GET: ${url}`);
    },
    async command(_projectId, operation, payload) {
      if (operation === 'receivers.report') reports.push(structuredClone(payload));
      return { data: {} };
    },
  };

  const connector = await createConnector({
    config: {
      harness: CODEX_HARNESS,
      hub: { baseUrl: 'http://synthetic.invalid', token: 'synthetic' },
      stateDir: path.join(dir, 'state'),
      codex: { executable: 'codex', home: path.join(dir, 'home'), workspace: workspaceDir },
      poll: { inboxMs, discoveryMs: 60000, backoffMs: [1], promptTimeoutMs: 500, permissionTimeoutMs: 500 },
    },
    hub,
    runtime,
    log: { info() {}, warn() {}, error() {} },
  });
  t.after(async () => {
    for (const gate of heldPulls) gate.release.resolve();
    for (const gate of heldContexts) gate.release.resolve();
    await connector.stop();
    await rm(dir, { recursive: true, force: true });
  });
  const settled = route => Boolean(route && !route.busy && (inboxMs <= 100 || route.pollDelay === inboxMs));
  await until(() => pullCounts.get(P1) >= 1 && pullCounts.get(P2) >= 1
    && settled(connector.routes.get(P1)) && settled(connector.routes.get(P2))
    && (!branchSessions || (connector.routes.get(`${P1}:${BR_B}`)?.workspace?.receipt?.state === 'ready'
      && settled(connector.routes.get(`${P1}:${BR_B}`)))));
  if (workspaceEvents) await until(() => eventQueries.length >= 1);

  return {
    connector, runtime, inboxes, pullCounts, maxConcurrent, eventQueries, reports, emitFrame, disconnectEvents,
    workspaceSnapshot({ generation = 0, request = null, includeB = true } = {}) {
      const workspace = generation === 0 ? workspaceA
        : { ...workspaceA, generation, request_id: request, state: 'pending' };
      return {
        connector_id: CONN, receiver_instance_id: connector.instanceId,
        workspaces: [
          { project_id: P1, membership_id: M1, branch_id: BR_A, workspace },
          ...(includeB ? [{ project_id: P1, membership_id: M1, branch_id: BR_B, workspace: workspaceB }] : []),
          { project_id: P2, membership_id: M2, branch_id: BR_A, workspace: workspaceP2 },
        ],
      };
    },
    holdPull(projectId) {
      const gate = { projectId, entered: false, release: Promise.withResolvers() };
      heldPulls.add(gate);
      holdNextPull = gate;
      return gate;
    },
    holdContext() {
      const gate = { entered: false, release: Promise.withResolvers() };
      heldContexts.add(gate);
      holdNextContext = gate;
      return gate;
    },
  };
}

test('inbox_wake subscribes with inbox_wake=true, wakes only the target project immediately, and never advances cursors directly', async t => {
  const f = await setup(t, { inboxMs: 60000, workspaceEvents: true });
  assert.equal(f.eventQueries[0].url, '/api/v1/receiver-workspaces/events');
  assert.equal(f.eventQueries[0].query.inbox_wake, 'true');

  const p1Before = f.pullCounts.get(P1);
  const p2Before = f.pullCounts.get(P2);

  // An inbox_wake with no inbox items triggers a pull for P1 only and leaves cursor at 0.
  f.emitFrame({ event: 'inbox_wake', data: JSON.stringify({ project_id: P1 }) });
  await until(() => f.pullCounts.get(P1) === p1Before + 1 && !f.connector.routes.get(P1).busy);
  assert.equal(f.pullCounts.get(P2), p2Before, 'unrelated project P2 must not be woken');
  assert.equal(f.connector.store.cursor(P1), 0, 'inbox_wake alone must never advance cursor');

  // Now enqueue a real inbox event on P1 and wake P1: delivered immediately despite 60s inboxMs.
  f.inboxes.get(P1).push({
    event_id: EVT1, event_seq: 1, event_type: 'message.created', entity_id: MSG1,
    payload: JSON.stringify({ message_id: MSG1 }),
  });
  f.emitFrame({ event: 'inbox_wake', data: JSON.stringify({ project_id: P1 }) });
  await until(() => f.connector.store.event(EVT1)?.state === 'completed' && !f.connector.routes.get(P1).busy);
  assert.equal(f.connector.store.cursor(P1), 1);
  assert.equal(f.pullCounts.get(P2), p2Before, 'P2 still stays untouched');
  assert.equal(f.maxConcurrent.get(P1), 1);
});

test('slow branch snapshot application does not delay inbox_wake delivery', async t => {
  const f = await setup(t, { inboxMs: 60000, workspaceEvents: true, branchSessions: true });
  const before = f.pullCounts.get(P1);
  const routeA = f.connector.routes.get(P1);
  const routeB = f.connector.routes.get(`${P1}:${BR_B}`);

  // A workspace snapshot re-reads participation context for every open branch. Hold
  // the first read so the snapshot stays in flight while a wake arrives behind it.
  const gate = f.holdContext();
  f.emitFrame({ event: 'workspace_intents', data: JSON.stringify(f.workspaceSnapshot()) });
  await until(() => gate.entered);

  f.inboxes.get(P1).push({
    event_id: EVT1, event_seq: 1, event_type: 'message.created', entity_id: MSG1, branch_id: BR_A,
    payload: JSON.stringify({ message_id: MSG1 }),
  });
  f.emitFrame({ event: 'inbox_wake', data: JSON.stringify({ project_id: P1 }) });
  await until(() => f.pullCounts.get(P1) === before + 1
    && f.connector.store.event(EVT1)?.state === 'completed'
    && !routeA.busy, 2000);
  assert.equal(f.connector.store.cursor(P1), 1);

  gate.release.resolve();
  await until(() => !routeA.busy && (!routeB || !routeB.busy), 4000);
});

test('a pending workspace generation change permits ingest but not submission in the old generation', async t => {
  const f = await setup(t, { inboxMs: 60000, workspaceEvents: true, branchSessions: true });
  const routeA = f.connector.routes.get(P1);
  const oldThread = routeA.threadId;

  const gate = f.holdContext();
  f.emitFrame({ event: 'workspace_intents', data: JSON.stringify(f.workspaceSnapshot({ generation: 1, request: REQ_A })) });
  await until(() => gate.entered);

  f.inboxes.get(P1).push({
    event_id: EVT1, event_seq: 1, event_type: 'message.created', entity_id: MSG1, branch_id: BR_A,
    payload: JSON.stringify({ message_id: MSG1 }),
  });
  f.emitFrame({ event: 'inbox_wake', data: JSON.stringify({ project_id: P1 }) });
  await until(() => f.connector.store.event(EVT1) != null);
  await new Promise(resolve => setTimeout(resolve, 120));
  assert.equal(f.runtime.prompts.includes(oldThread), false, 'the old generation must not receive the event while control is pending');

  gate.release.resolve();
  await until(() => f.connector.store.event(EVT1)?.state === 'completed', 4000);
  assert.equal(f.runtime.prompts.includes(oldThread), false);
});

test('a wake for a branch being closed is ingested but never submitted on the closing route', async t => {
  const f = await setup(t, { inboxMs: 60000, workspaceEvents: true, branchSessions: true });
  const routeB = f.connector.routes.get(`${P1}:${BR_B}`);
  const closedThread = routeB.threadId;

  const gate = f.holdContext();
  f.emitFrame({ event: 'workspace_intents', data: JSON.stringify(f.workspaceSnapshot({ includeB: false })) });
  await until(() => gate.entered);

  f.inboxes.get(P1).push({
    event_id: EVT1, event_seq: 1, event_type: 'message.created', entity_id: MSG1, branch_id: BR_B,
    payload: JSON.stringify({ message_id: MSG1 }),
  });
  f.emitFrame({ event: 'inbox_wake', data: JSON.stringify({ project_id: P1 }) });
  await until(() => f.connector.store.event(EVT1) != null);
  await new Promise(resolve => setTimeout(resolve, 120));
  assert.equal(f.runtime.prompts.includes(closedThread), false, 'the closing branch must not receive the event while control is pending');

  gate.release.resolve();
  await until(() => routeB.suspended === true || routeB.closed === true, 4000);
  await new Promise(resolve => setTimeout(resolve, 80));
  assert.equal(f.runtime.prompts.includes(closedThread), false);
});

test('burst inbox_wake events while pulling coalesce into one follow-up pull without parallel inbox reads', async t => {
  const f = await setup(t, { inboxMs: 60000, workspaceEvents: true });
  const p1Before = f.pullCounts.get(P1);

  const gate = f.holdPull(P1);
  f.emitFrame({ event: 'inbox_wake', data: JSON.stringify({ project_id: P1 }) });
  await until(() => gate.entered);

  // Deliver a new message and fire 4 wake events while the first pull is still in flight.
  f.inboxes.get(P1).push({
    event_id: EVT2, event_seq: 2, event_type: 'message.created', entity_id: MSG2,
    payload: JSON.stringify({ message_id: MSG2 }),
  });
  for (let i = 0; i < 4; i++) {
    f.emitFrame({ event: 'inbox_wake', data: JSON.stringify({ project_id: P1 }) });
  }
  await new Promise(resolve => setTimeout(resolve, 40));
  assert.equal(f.pullCounts.get(P1), p1Before + 1, 'no parallel inbox pull may start while one is in flight');
  assert.equal(f.maxConcurrent.get(P1), 1);

  gate.release.resolve();
  await until(() => f.connector.store.event(EVT2)?.state === 'completed');
  await until(() => !f.connector.routes.get(P1).busy);
  await new Promise(resolve => setTimeout(resolve, 40));

  assert.equal(f.pullCounts.get(P1), p1Before + 2, 'burst wakes during an in-flight pull coalesce into exactly one follow-up pull');
  assert.equal(f.maxConcurrent.get(P1), 1);
});

test('SSE disconnect falls back to inbox polling and reconnects without duplicate delivery', async t => {
  const f = await setup(t, { inboxMs: 40, workspaceEvents: true });
  const route = f.connector.routes.get(P1);
  f.disconnectEvents();
  f.inboxes.get(P1).push({
    event_id: EVT1, event_seq: 1, event_type: 'message.created', entity_id: MSG1,
    payload: JSON.stringify({ message_id: MSG1 }),
  });

  // The stream is down, so only the inboxMs poll can deliver this event before the
  // subscription's first reconnect backoff (1000ms) elapses.
  await until(() => f.connector.store.event(EVT1)?.state === 'completed' && !route.busy, 900);
  assert.equal(f.eventQueries.length, 1, 'delivery must not wait for the SSE reconnect');
  assert.equal(f.connector.store.cursor(P1), 1);

  await until(() => f.eventQueries.length >= 2, 3000);
  f.emitFrame({ event: 'inbox_wake', data: JSON.stringify({ project_id: P1 }) });
  await new Promise(resolve => setTimeout(resolve, 80));
  assert.equal(f.connector.store.cursor(P1), 1);
  assert.equal(f.runtime.prompts.length, 1, 'a replayed wake must not submit the same event twice');
});

test('legacy Hub without inbox_wake events continues polling on inboxMs and delivers normally', async t => {
  const f = await setup(t, { inboxMs: 30, workspaceEvents: false });
  assert.equal(f.eventQueries.length, 0);
  f.inboxes.get(P1).push({
    event_id: EVT1, event_seq: 1, event_type: 'message.created', entity_id: MSG1,
    payload: JSON.stringify({ message_id: MSG1 }),
  });
  await until(() => f.connector.store.event(EVT1)?.state === 'completed' && !f.connector.routes.get(P1).busy);
  assert.equal(f.connector.store.cursor(P1), 1);
});

test('multi-branch project shares one inbox GET per wake, coalesces burst wakes into one trailing pull, and keeps legacy polling fallback', async t => {
  const f = await setup(t, { inboxMs: 60000, workspaceEvents: true, branchSessions: true });
  const routeA = f.connector.routes.get(P1);
  const routeB = f.connector.routes.get(`${P1}:${BR_B}`);
  assert.ok(routeA?.threadId && routeB?.threadId && routeA.threadId !== routeB.threadId, 'two active branches must be open');

  const p1Before = f.pullCounts.get(P1);
  const p2Before = f.pullCounts.get(P2);

  // One wake delivers persisted items to BOTH active branches with a single inbox GET.
  f.inboxes.get(P1).push(
    { event_id: EVT1, event_seq: 1, event_type: 'message.created', entity_id: MSG1, branch_id: BR_A, payload: JSON.stringify({ message_id: MSG1 }) },
    { event_id: EVT2, event_seq: 2, event_type: 'message.created', entity_id: MSG2, branch_id: BR_B, payload: JSON.stringify({ message_id: MSG2 }) },
  );
  f.emitFrame({ event: 'inbox_wake', data: JSON.stringify({ project_id: P1 }) });
  await until(() => f.connector.store.event(EVT1)?.state === 'completed'
    && f.connector.store.event(EVT2)?.state === 'completed'
    && !routeA.busy && !routeB.busy && !f.connector.projectWakes.has(P1));
  await new Promise(resolve => setTimeout(resolve, 40));

  assert.equal(f.pullCounts.get(P1), p1Before + 1, 'two active branches must share exactly one inbox GET for a project wake');
  assert.equal(f.pullCounts.get(P2), p2Before, 'unrelated project P2 must remain untouched');
  assert.equal(f.connector.store.cursor(P1), 2);
  assert.deepEqual(new Set(f.runtime.prompts), new Set([routeA.threadId, routeB.threadId]));
  assert.equal(f.maxConcurrent.get(P1), 1);

  // Burst wakes during an in-flight project wake pull coalesce into exactly one trailing GET across both branches.
  const gate = f.holdPull(P1);
  f.emitFrame({ event: 'inbox_wake', data: JSON.stringify({ project_id: P1 }) });
  await until(() => gate.entered);

  f.inboxes.get(P1).push(
    { event_id: EVT3, event_seq: 3, event_type: 'message.created', entity_id: MSG3, branch_id: BR_B, payload: JSON.stringify({ message_id: MSG3 }) },
  );
  for (let i = 0; i < 4; i++) {
    f.emitFrame({ event: 'inbox_wake', data: JSON.stringify({ project_id: P1 }) });
  }
  await new Promise(resolve => setTimeout(resolve, 40));
  assert.equal(f.pullCounts.get(P1), p1Before + 2, 'no parallel GET while the shared wake pull is in flight');

  gate.release.resolve();
  await until(() => f.connector.store.event(EVT3)?.state === 'completed'
    && !routeA.busy && !routeB.busy && !f.connector.projectWakes.has(P1));
  await new Promise(resolve => setTimeout(resolve, 40));

  assert.equal(f.pullCounts.get(P1), p1Before + 3, 'in-flight pull + coalesced trailing pull must total exactly 2 GETs across both branches');
  assert.equal(f.connector.store.cursor(P1), 3);
  assert.equal(f.maxConcurrent.get(P1), 1);

  // Legacy Hub fallback with two active branches (no SSE events) still polls on inboxMs and delivers both branches.
  const legacy = await setup(t, { inboxMs: 30, workspaceEvents: false, branchSessions: true });
  legacy.inboxes.get(P1).push(
    { event_id: EVT1, event_seq: 1, event_type: 'message.created', entity_id: MSG1, branch_id: BR_A, payload: JSON.stringify({ message_id: MSG1 }) },
    { event_id: EVT2, event_seq: 2, event_type: 'message.created', entity_id: MSG2, branch_id: BR_B, payload: JSON.stringify({ message_id: MSG2 }) },
  );
  await until(() => legacy.connector.store.event(EVT1)?.state === 'completed'
    && legacy.connector.store.event(EVT2)?.state === 'completed'
    && legacy.connector.store.cursor(P1) === 2);
  assert.equal(legacy.connector.store.cursor(P1), 2);
});


test('real connector prompt/report path publishes top and branch E5 only when meta allows it', async t => {
  const event = (eventId, seq, branchId, messageId) => ({ event_id: eventId, event_seq: seq, event_type: 'message.created',
    entity_id: messageId, branch_id: branchId, payload: JSON.stringify({ message_id: messageId }), acknowledged_at: null });
  for (const turnProgress of [true, false]) {
    const runtime = new TimingRuntime();
    const f = await setup(t, { branchSessions: true, turnProgress, runtime });
    const baseEvent = event('88888888-8888-4888-8888-888888888881', 1, BR_A, MSG1);
    const branchEvent = event('88888888-8888-4888-8888-888888888882', 2, BR_B, MSG2);
    try {
      f.inboxes.get(P1).push(baseEvent, branchEvent);
      f.emitFrame({ event: 'inbox_wake', data: JSON.stringify({ project_id: P1 }) });
      await until(() => f.runtime.prompts.length === 2, 8000);
      await until(() => turnProgress
        ? f.reports.some(report => report.active_turn)
        : f.reports.length > 0, 8000);
      if (turnProgress) {
        const before = f.reports.flatMap(report => report.active_turn ? [report.active_turn] : []);
        assert.ok(before.length > 0 && before.every(turn => turn.native_progress_at === undefined),
          'first evidence is absent before E5');
        runtime.progress();
        await until(() => f.reports.some(report => report.active_turn?.native_progress_at
          || (report.branch_sessions ?? []).some(branch => branch.active_turn?.native_progress_at)), 8000);
        const top = f.reports.flatMap(report => report.active_turn ? [report.active_turn] : []);
        const branches = f.reports.flatMap(report => (report.branch_sessions ?? []).flatMap(branch => branch.active_turn ? [branch.active_turn] : []));
        assert.ok(top.some(turn => turn.native_progress_at && turn.action_id.endsWith('81')), 'base top-level report must carry its own E5');
        assert.ok(branches.some(turn => turn.native_progress_at && turn.action_id.endsWith('82')), 'extra branch report must carry its own E5');
      } else {
        runtime.progress();
        const top = f.reports.flatMap(report => report.active_turn ? [report.active_turn] : []);
        const branches = f.reports.flatMap(report => (report.branch_sessions ?? []).flatMap(branch => branch.active_turn ? [branch.active_turn] : []));
        assert.equal(top.some(turn => turn.native_progress_at), false, 'old Hub must not receive the field');
        assert.equal(branches.some(turn => turn.native_progress_at), false, 'old Hub branches must not receive the field');
      }
    } finally { runtime.release(); }
  }
});
