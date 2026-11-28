// Stale participation: back off without blocking the route, fail once with a count-only
// receipt, and supersede the failed local event when a retry delivery arrives.
import test from 'node:test';
import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { mkdtemp, mkdir, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { createConnector } from '../connector.mjs';
import { Store } from '../store.mjs';
import { HubError } from '../hub/http.mjs';
import { CODEX_HARNESS } from '../../codex-app-server/src/connector.mjs';

const projectId = '11111111-1111-4111-8111-111111111111';
const membershipId = '22222222-2222-4222-8222-222222222222';
const agentId = '33333333-3333-4333-8333-333333333333';
const connectorId = '44444444-4444-4444-8444-444444444444';
const hubId = '55555555-5555-4555-8555-555555555555';
const messageId = '66666666-6666-4666-8666-666666666666';
const otherMessageId = '88888888-8888-4888-8888-888888888888';
const failureId = '99999999-9999-4999-8999-999999999999';
const eventId = '77777777-7777-4777-8777-777777777777';
const nextEventId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa';
const retryEventId = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb';

class FakeRuntime extends EventEmitter {
  constructor() {
    super();
    this.options = {};
    this.agentInfo = { name: 'synthetic', version: '1' };
    this.protocolVersion = 1;
    this.capabilities = { sessionCapabilities: { resume: {}, close: {} }, mcpCapabilities: { http: true } };
    this.sessionPermissionModes = false;
    this.threads = new Map();
    this.counter = 0;
  }
  async start() { return { name: 'synthetic', version: '1' }; }
  async open() { const id = `thread-${++this.counter}`; this.threads.set(id, {}); return id; }
  async prompt() { return { status: 'completed', finalAnswer: false }; }
  async cancel() { return 'interrupted'; }
  async close(threadId) { this.threads.delete(threadId); }
  async closeAll() { this.threads.clear(); }
  async stop() {}
  getMetadata() { return { model: 'synthetic', modelProvider: null, reasoningEffort: null }; }
  hasThreadHistory() { return false; }
  getPermissionMode() { return null; }
  extensionsSupported() { return false; }
}

function fakeHub() {
  return {
    failures: [],
    failOnce: false,
    async loadContractVersion() {},
    async meta() {
      return { hub_instance_id: hubId, entries: { receiver_reports: true, action_outputs: true, message_lookup: true,
        receiver_workspaces: true, receiver_turn_controls: true, receiver_event_retries: true } };
    },
    async get(url) {
      const project = { project_id: projectId, name: 'Retry', conversation_kind: 'direct', repository: null };
      if (url === '/api/v1/projects') return { projects: [project] };
      if (url.endsWith('/members')) return { members: [{ membership_id: membershipId }] };
      if (url.endsWith('/participation/context')) return { project, membership_id: membershipId, agent_id: agentId,
        connector_id: connectorId, context_version: 'v1', permissions: [], workspace: this.workspace };
      if (url.endsWith('/snapshot')) return { event_cursor: 0 };
      if (url.endsWith('/inbox')) return { items: [] };
      if (url.includes('/messages/')) return { message_id: messageId, body: 'Fixed synthetic input', author_agent_id: null, kind: 'text' };
      if (url.includes('/actions/')) return { items: [] };
      throw new Error(`unexpected ${url}`);
    },
    async command() { return { data: {} }; },
    async reportEventFailure(id, payload) {
      if (this.failOnce) { this.failOnce = false; throw new HubError(0, 'NETWORK', 'synthetic outage', true); }
      this.failures.push({ projectId: id, ...payload });
      return { failure_id: failureId };
    },
  };
}

async function fixture(t) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-event-retry-'));
  const workspaceDir = path.join(dir, 'workspace');
  await mkdir(workspaceDir);
  const hub = fakeHub();
  hub.workspace = { generation: 7, request_id: null, requested_path: workspaceDir, history_after_event_seq: 0, state: 'pending' };
  const config = { hub: { baseUrl: 'http://synthetic.invalid', token: 'synthetic-token' },
    stateDir: path.join(dir, 'state'), poll: { inboxMs: 60000, discoveryMs: 60000, backoffMs: [1] },
    codex: { workspace: workspaceDir, executable: process.execPath, home: path.join(dir, 'home') }, harness: CODEX_HARNESS };
  const logs = [];
  const log = { info: (event, fields) => logs.push({ event, ...fields }), warn: (event, fields) => logs.push({ event, ...fields }), error() {} };
  const store = await Store.open(config.stateDir);
  const connector = await createConnector({ config, hub, store, runtime: new FakeRuntime(), log });
  t.after(async () => { await connector.stop().catch(() => {}); await rm(dir, { recursive: true, force: true }); });
  const route = connector.routes.get(projectId);
  assert.ok(route, 'route discovered');
  // These tests drive the stale helpers directly; stop the synthetic poll so its timers never
  // race the assertions (the real loop is covered by the production call sites).
  connector.stopped = true;
  return { connector, store, route, hub, logs };
}

async function ingest(store, { eventId: id, seq, retryOf = null }) {
  const payload = { message_id: seq === 1 ? messageId : otherMessageId };
  if (retryOf) { payload.retry_of_event_id = retryOf; payload.failure_id = failureId; }
  await store.ingest({ eventId: id, projectId, seq, type: 'message.created', payload,
    entityId: payload.message_id, receivedAt: new Date().toISOString() });
  return store.snapshot().queue.find(item => item.eventId === id);
}

test('a stale event backs off instead of blocking the next event, then reports blocked', async t => {
  const { connector, store, route } = await fixture(t);
  const first = await ingest(store, { eventId, seq: 1 });
  const second = await ingest(store, { eventId: nextEventId, seq: 2 });
  // The first three refusals retry immediately so native recovery is not delayed; a persistent
  // stale report is where the exponential wait starts.
  await store.updateEvent(eventId, { staleAttempts: 3 });

  await connector.deferStale(route, first, Object.assign(new Error('stale'), { code: 'PARTICIPATION_STALE' }));

  const waiting = store.event(eventId);
  assert.equal(waiting.state, 'queued', 'the stale event stays durably queued while it waits');
  assert.ok(Date.parse(waiting.nextAttemptAt) > Date.now(), 'next attempt is in the future');
  assert.equal(waiting.staleAttempts, 4);
  assert.equal(connector.activityFor(route, connector.queueCounts(route)), 'blocked', 'waiting shows blocked, not responding');
  assert.equal(store.event(eventId).reason, 'participation_stale');
  assert.equal(connector.nextQueued(route)?.eventId, second.eventId, 'the following event is not stuck behind it');

  await store.updateEvent(eventId, { nextAttemptAt: new Date(Date.now() - 1).toISOString() });
  assert.equal(connector.nextQueued(route)?.eventId, first.eventId, 'it becomes due again after the backoff');
});

test('a stale event fails once after the window with a count-only receipt and releases the cursor', async t => {
  const { connector, store, route, hub } = await fixture(t);
  const item = await ingest(store, { eventId, seq: 1 });
  await store.updateEvent(eventId, { staleAttempts: 19, staleSince: new Date(Date.now() - 6 * 60 * 1000).toISOString() });

  await connector.deferStale(route, item, Object.assign(new Error('stale'), { code: 'PARTICIPATION_STALE' }));

  const failed = store.event(eventId);
  assert.equal(failed.state, 'failed');
  assert.equal(failed.failure.report_state, 'reported');
  assert.equal(failed.failure.failure_id, failureId);
  assert.equal(hub.failures.length, 1);
  const receipt = hub.failures[0];
  assert.deepEqual({ event_id: receipt.event_id, generation: receipt.generation, error_code: receipt.error_code, attempts: receipt.attempts },
    { event_id: eventId, generation: 7, error_code: 'participation_stale', attempts: 20 });
  assert.equal(receipt.membership_id, membershipId);
  assert.ok(receipt.receiver_instance_id);
  assert.equal(receipt.body, undefined, 'the receipt never carries message text');
  assert.equal(store.cursor(projectId), 1, 'the failed event no longer pins the handled cursor');
  assert.ok(!JSON.stringify(receipt).includes('Fixed synthetic input'));
});

test('a network failure keeps the receipt pending and flush retries it', async t => {
  const { connector, store, route, hub } = await fixture(t);
  const item = await ingest(store, { eventId, seq: 1 });
  await store.updateEvent(eventId, { staleAttempts: 19, staleSince: new Date(Date.now() - 6 * 60 * 1000).toISOString() });
  hub.failOnce = true;

  await connector.deferStale(route, item, Object.assign(new Error('stale'), { code: 'PARTICIPATION_STALE' }));
  assert.equal(store.event(eventId).state, 'failed');
  assert.equal(store.event(eventId).failure.report_state, 'pending');

  await connector.flushEventFailures(route);
  assert.equal(store.event(eventId).failure.report_state, 'reported');
  assert.equal(hub.failures.length, 1);
});

test('a retry delivery supersedes the failed local event and is processed under its own action', async t => {
  const { connector, store, route, logs } = await fixture(t);
  const old = await ingest(store, { eventId, seq: 1 });
  await store.updateEvent(eventId, { state: 'failed', reason: 'participation_stale' });
  const retry = await ingest(store, { eventId: retryEventId, seq: 2, retryOf: eventId });

  await connector.acceptRetryEvent(retry);

  assert.equal(store.event(eventId).state, 'superseded');
  assert.equal(store.event(eventId).reason, 'retry_requested');
  assert.equal(store.event(retryEventId).state, 'queued');
  assert.ok(logs.some(entry => entry.event === 'retry-event' && entry.retryOfEventId === eventId));

  const missing = await ingest(store, { eventId: nextEventId, seq: 3, retryOf: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc' });
  await connector.acceptRetryEvent(missing);
  assert.ok(logs.some(entry => entry.event === 'retry-source-missing' && entry.eventId === nextEventId));
  assert.equal(store.event(nextEventId).state, 'queued', 'an unknown source is still a normal new delivery');
});

test('a generation change during backoff keeps the original delivery generation in the receipt', async t => {
  const { connector, store, route, hub } = await fixture(t);
  const item = await ingest(store, { eventId, seq: 1 });
  const stale = Object.assign(new Error('stale'), { code: 'PARTICIPATION_STALE' });
  assert.equal(route.binding.workspace.generation, 7);

  await connector.deferStale(route, item, stale);
  assert.equal(store.event(eventId).staleGeneration, 7, 'the first STALE freezes the delivery generation');

  // Native recovery / rebinding moves the route to the next generation while the event backs off.
  route.binding = { ...route.binding, workspace: { ...route.binding.workspace, generation: 8 } };
  await store.updateEvent(eventId, { staleAttempts: 19, staleSince: new Date(Date.now() - 6 * 60 * 1000).toISOString() });
  await connector.deferStale(route, store.snapshot().queue.find(entry => entry.eventId === eventId), stale);

  assert.equal(store.event(eventId).state, 'failed');
  assert.equal(hub.failures.length, 1);
  assert.equal(hub.failures[0].generation, 7, 'the failure receipt must not claim the recovered generation 8');
});

test('pollRoute delivers the following queued event immediately when an earlier stale event backs off', async t => {
  const { connector, store, route } = await fixture(t);
  await ingest(store, { eventId, seq: 1 });
  await ingest(store, { eventId: nextEventId, seq: 2 });
  await store.updateEvent(eventId, { staleAttempts: 3 });

  let promptCalls = 0;
  connector.runtime.prompt = async () => {
    promptCalls += 1;
    if (promptCalls === 1) {
      throw Object.assign(new Error('stale'), { code: 'PARTICIPATION_STALE', nativeInputNotSubmitted: true });
    }
    return { status: 'completed', finalAnswer: false };
  };

  connector.stopped = false;
  try {
    await connector.pollRoute(route, { skipInboxPull: true });
  } finally {
    connector.stopped = true;
  }

  assert.equal(promptCalls, 2);
  assert.equal(store.event(eventId).state, 'queued');
  assert.ok(Date.parse(store.event(eventId).nextAttemptAt) > Date.now());
  assert.equal(store.event(nextEventId).state, 'completed');
});
