import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdtemp, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { Connector } from '../connector.mjs';
import { timelineTurnKey, workSessionKey, WorkLog } from '../work-log.mjs';
import {
  UsageLedger, UsageSync, usageCounters, usageEntryId, usageSessionKey, usageTurnKey, usageWireEntry,
} from '../usage-ledger.mjs';

const hubInstanceId = 'hub-a';
const connectorId = '66666666-6666-4666-8666-666666666666';
const otherConnectorId = '88888888-8888-4888-8888-888888888888';
const owner = { hubInstanceId, connectorId };
const projectId = '11111111-1111-4111-8111-111111111111';
const membershipId = '33333333-3333-4333-8333-333333333333';
const branchId = '77777777-7777-4777-8777-777777777777';
const sourceEventId = '55555555-5555-4555-8555-555555555555';
const sourceMessageId = '99999999-9999-4999-8999-999999999999';
const sha256 = value => createHash('sha256').update(value).digest('hex');

async function setup(t) {
  const dir = await mkdtemp(path.join(tmpdir(), 'receiver-usage-ledger-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  return { dir, ledger: await UsageLedger.open(dir) };
}

function record(ledger, overrides = {}) {
  return ledger.recordTurn({
    hubInstanceId, connectorId, projectId, membershipId, branchId: null,
    nativeSessionId: 'native-session-1', nativeTurnId: 'native-turn-1',
    sourceEventId, sourceMessageId,
    model: { provider: 'deepseek', model_id: 'deepseek-v4' },
    usage: usageCounters({ input: 1000, output: 20, cached: 900, reasoning: null, written: 5 }),
    cost: null,
    occurredAt: new Date('2026-11-20T10:00:00.000Z'),
    observedAt: new Date('2026-11-20T10:00:01.000Z'),
    ...overrides,
  });
}

test('one completed turn stores the Hub wire shape and the required entry id relation', async t => {
  const { ledger } = await setup(t);
  const { entry, duplicate } = await record(ledger);
  assert.equal(duplicate, false);
  assert.match(entry.session_key, /^[a-f0-9]{64}$/);
  assert.match(entry.turn_key, /^[a-f0-9]{64}$/);
  assert.match(entry.entry_id, /^[a-f0-9]{64}$/);
  assert.equal(entry.entry_id, sha256(`${entry.session_key}:${entry.turn_key}`));
  assert.equal(entry.entry_id, usageEntryId(entry.session_key, entry.turn_key));
  assert.equal(usageSessionKey({ hubInstanceId, connectorId, projectId, membershipId, branchId: null,
    nativeSessionId: 'native-session-1' }), entry.session_key);
  assert.equal(usageTurnKey({ sessionKey: entry.session_key, nativeTurnId: 'native-turn-1' }), entry.turn_key);

  const wire = usageWireEntry(entry);
  assert.deepEqual(Object.keys(wire).sort(), ['branch_id', 'cost', 'entry_id', 'membership_id', 'model',
    'observed_at', 'occurred_at', 'project_id', 'session_key', 'source_event_id', 'turn_key', 'usage'].sort());
  assert.equal(wire.source_event_id, sourceEventId);
  assert.equal(wire.source_message_id, undefined);
  assert.equal(wire.model.provider, 'deepseek');
  assert.equal(wire.model.model_id, 'deepseek-v4');
  assert.equal(wire.usage.coverage, 'self');
  assert.equal(wire.usage.input_tokens.value, 1000);
  assert.equal(wire.usage.output_tokens.value, 20);
  assert.equal(wire.usage.cached_input_tokens.value, 900);
  assert.equal(wire.usage.cache_write_input_tokens.value, 5);
  assert.equal(wire.usage.reasoning_output_tokens.value, null);
  assert.equal(wire.occurred_at, '2026-11-20T10:00:00.000Z');
  assert.equal(wire.observed_at, '2026-11-20T10:00:01.000Z');
  assert.equal(wire.cost, null);
  // The Hub id is kept only locally and never enters the wire or the file.
  assert.equal(entry.source_message_id, sourceMessageId);
  const stored = await readFile(ledger.file, 'utf8');
  assert.ok(!stored.includes('native-session-1'));
  assert.ok(!stored.includes('native-turn-1'));
  // The source message id is Hub-side attribution kept locally; it is never in the wire body.
  assert.ok(stored.includes(sourceMessageId));
});

test('snapshot source proof is retained locally but only sent to capable Hubs', async t => {
  const { dir, ledger } = await setup(t);
  const { entry } = await record(ledger, { activitySourceConfirmed: true });
  assert.equal(usageWireEntry(entry).activity_source_confirmed, undefined);
  const restarted = await UsageLedger.open(dir);
  const [pending] = await restarted.pending(owner);
  assert.equal(usageWireEntry(pending, { activitySnapshots: true }).activity_source_confirmed, true);
  const { entry: unproved } = await record(restarted, { nativeTurnId: 'unproved' });
  assert.equal(usageWireEntry(unproved, { activitySnapshots: true }).activity_source_confirmed, undefined);
});

test('connector confirms history only for exact native sample and accepted source binding', async t => {
  const { ledger } = await setup(t);
  const connector = {
    usageSync: { enabled: true, activitySnapshots: true, ...owner },
    usageLedger: ledger, costLedger: { prices: [] }, branchId: () => undefined,
  };
  const threadId = 'native-session-1';
  const source = { item: { eventId: sourceEventId, payload: { branch_id: branchId } } };
  let nativeTurnId = 'exact';
  const route = {
    threadId, binding: { project: { project_id: projectId }, membershipId,
      workspace: { branch_id: branchId, generation: 1 } },
    currentSource: source,
    nativeSources: new Map([['exact', { source, threadId, branchId, generation: 1, activitySourceEventId: sourceEventId }],
      ['mismatch', { source, threadId, branchId, generation: 1, activitySourceEventId: sourceEventId }]]),
    insights: { usageLedgerSample: () => ({ nativeTurnId, counters: { input: 10, output: 5 } }) },
  };
  await Connector.prototype.recordUsageTurn.call(connector, route, { threadId, turnId: 'exact' });
  await Connector.prototype.recordUsageTurn.call(connector, route, { threadId, turnId: 'mismatch' });
  nativeTurnId = 'fallback';
  await Connector.prototype.recordUsageTurn.call(connector, route, { threadId, turnId: 'fallback' });
  const pending = await ledger.pending(owner);
  assert.equal(pending.length, 3);
  assert.equal(pending.filter(entry => entry.activity_source_confirmed === true).length, 1);
  assert.equal(pending.find(entry => entry.activity_source_confirmed === true).turn_key,
    usageTurnKey({ sessionKey: pending[0].session_key, nativeTurnId: 'exact' }));
});

test('native snapshots stay separate within an action and the queued wire respects Hub downgrade', async t => {
  const { dir, ledger } = await setup(t);
  const connector = {
    usageSync: { enabled: true, activitySnapshots: true, memberTurnSnapshots: true, ...owner },
    usageLedger: ledger, costLedger: { prices: [] }, branchId: () => branchId,
  };
  const threadId = 'synthetic-thread';
  const session = workSessionKey(projectId, threadId);
  const work = new WorkLog({ timelineActivities: true, activityAttributions: true, backgroundTasks: true });
  work.ensureSession(session);
  work.task('helper-id', { kind: 'subagent', agentLabel: '/root/test', title: 'synthetic private title' });
  work.bindBackgroundSource('helper-id', sourceEventId, timelineTurnKey(session, 'a'));
  const source = { item: { eventId: sourceEventId, payload: { branch_id: branchId } } };
  const origin = { source, threadId, branchId, generation: 1, activitySourceEventId: sourceEventId };
  const route = { threadId, work, binding: { project: { project_id: projectId }, membershipId,
    workspace: { branch_id: branchId, generation: 1 } }, currentSource: source,
    nativeSources: new Map([['a', { ...origin, receivedEventIds: new Set([sourceEventId]) }], ['b', origin]]) };
  for (const turnId of ['a', 'b', 'unknown']) {
    route.insights = { usageLedgerSample: () => ({ nativeTurnId: turnId, counters: { input: 10, output: 5 } }) };
    await Connector.prototype.recordUsageTurn.call(connector, route, { threadId, turnId });
  }
  const entries = await (await UsageLedger.open(dir)).pending(owner);
  const wire = entries.map(row => usageWireEntry(row, connector.usageSync));
  assert.deepEqual(wire[0].turn_snapshot, { timeline_turn_key: timelineTurnKey(session, 'a'),
    received_event_ids: [sourceEventId], subagent_count: 1, subagent_labels: ['/root/test'] });
  assert.deepEqual(wire[1].turn_snapshot, { timeline_turn_key: timelineTurnKey(session, 'b') });
  assert.equal(wire[2].turn_snapshot, undefined);
  assert.doesNotMatch(JSON.stringify(wire), /synthetic-thread|helper-id|synthetic private title/);
  assert.equal(usageWireEntry(entries[0], { activitySnapshots: true }).turn_snapshot, undefined);
  assert.equal(usageWireEntry(entries[0], { memberTurnSnapshots: true }).turn_snapshot, undefined);
});

test('performance fields are optional on the wire and keep a valid zero-throughput sample', async t => {
  const { ledger } = await setup(t);
  const { entry } = await record(ledger, { turnDurationMs: 0,
    outputThroughput: { sample_id: 'sample-1', timing_basis: 'turn_wall', scope: 'turn',
      token_basis: 'main_loop_output', output_tokens: { value: 0, quality: 'reported', source: 'native' },
      elapsed_ms: { value: 0, quality: 'reported', source: 'receiver.turn_wall' } } });
  const wire = usageWireEntry(entry);
  assert.equal(wire.turn_duration_ms, 0);
  assert.deepEqual(wire.output_throughput.output_tokens, { value: 0, quality: 'reported', source: 'native' });
  assert.equal(wire.output_throughput.elapsed_ms.value, 0);
});

test('replaying the same native turn does not duplicate it, and a restart keeps pending entries', async t => {
  const { dir, ledger } = await setup(t);
  const first = await record(ledger);
  const again = await record(ledger);
  assert.equal(again.duplicate, true);
  assert.equal(again.entry.entry_id, first.entry.entry_id);
  assert.equal(await ledger.count(owner), 1);

  const restarted = await UsageLedger.open(dir);
  const pending = await restarted.pending(owner);
  assert.equal(pending.length, 1);
  assert.equal(pending[0].entry_id, first.entry.entry_id);
  assert.equal(pending[0].occurred_at, '2026-11-20T10:00:00.000Z');
});

test('a harness without native turn ids uses a persisted monotonic per-session sequence', async t => {
  const { dir, ledger } = await setup(t);
  const one = await record(ledger, { nativeTurnId: null });
  const two = await record(ledger, { nativeTurnId: null });
  assert.notEqual(one.entry.turn_key, two.entry.turn_key);
  assert.notEqual(one.entry.entry_id, two.entry.entry_id);
  assert.equal((await ledger.snapshot()).sessions[one.entry.session_key].nextTurnSequence, 2);
  const restarted = await UsageLedger.open(dir);
  const three = await record(restarted, { nativeTurnId: null });
  assert.notEqual(three.entry.turn_key, two.entry.turn_key);
  assert.equal((await restarted.snapshot()).sessions[one.entry.session_key].nextTurnSequence, 3);
  assert.equal(await restarted.count(owner), 3);
});

test('ACK removes only acknowledged ids and a duplicate ACK is a no-op', async t => {
  const { dir, ledger } = await setup(t);
  const one = await record(ledger, { nativeTurnId: 'turn-a' });
  const two = await record(ledger, { nativeTurnId: 'turn-b' });
  assert.equal(await ledger.acknowledge(owner, [one.entry.entry_id, 'not-an-entry', one.entry.entry_id]), 1);
  assert.deepEqual((await ledger.pending(owner)).map(entry => entry.entry_id), [two.entry.entry_id]);
  assert.equal(await ledger.acknowledge(owner, [one.entry.entry_id]), 0);
  // A restarted process still sees exactly the unacknowledged entry.
  const restarted = await UsageLedger.open(dir);
  assert.deepEqual((await restarted.pending(owner)).map(entry => entry.entry_id), [two.entry.entry_id]);
});

test('occurred_at null and a null provider with a known model id are preserved', async t => {
  const { ledger } = await setup(t);
  const { entry } = await record(ledger, {
    occurredAt: null,
    model: { provider: null, model_id: 'rerouted-model' },
    branchId,
  });
  const wire = usageWireEntry(entry);
  assert.equal(wire.occurred_at, null);
  assert.equal(wire.model.provider, null);
  assert.equal(wire.model.model_id, 'rerouted-model');
  assert.equal(wire.branch_id, branchId);
});

test('completed turns retain the original delivery branch and fall back to the route branch', async t => {
  const { ledger } = await setup(t);
  const { entry: legacy } = await record(ledger, { nativeTurnId: 'already-recorded' });
  const workspaceBranch = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa';
  const connector = {
    usageSync: { enabled: true, ...owner },
    usageLedger: ledger,
    costLedger: { prices: [] },
    branchId: () => undefined, // The primary route omits branch_id from receiver reports.
  };
  const threadId = 'native-session-1';
  const route = {
    threadId,
    binding: { project: { project_id: projectId }, membershipId, workspace: { branch_id: workspaceBranch } },
    currentSource: { item: { payload: { branch_id: workspaceBranch } } },
    nativeSources: new Map([['delivered', { source: { item: { eventId: sourceEventId, payload: { branch_id: branchId } } } }]]),
    insights: { usageLedgerSample: () => ({ counters: { input: 10, output: 5 } }) },
  };
  await Connector.prototype.recordUsageTurn.call(connector, route, { threadId, turnId: 'delivered' });
  await Connector.prototype.recordUsageTurn.call(connector, route, { threadId, turnId: 'already-recorded' });
  route.currentSource = null;
  await Connector.prototype.recordUsageTurn.call(connector, route, { threadId, turnId: 'workspace-branch' });
  route.binding.workspace = null;
  route.binding.scopeBranchId = branchId;
  await Connector.prototype.recordUsageTurn.call(connector, route, { threadId, turnId: 'clone-branch' });
  route.extraBranch = true;
  route.binding.workspace = { branch_id: workspaceBranch };
  await Connector.prototype.recordUsageTurn.call(connector, route, { threadId, turnId: 'clone-side-question' });
  const pending = await ledger.pending(owner);
  assert.deepEqual(pending.map(entry => usageWireEntry(entry).branch_id), [null, branchId, workspaceBranch, branchId, workspaceBranch]);
  assert.equal(pending[0].entry_id, legacy.entry_id);
  assert.equal(pending[1].source_event_id, sourceEventId);
});

test('a turn with usable counters but no known model is kept for the Hub unknown-model bucket', async t => {
  const { ledger } = await setup(t);
  const { entry } = await record(ledger, { nativeTurnId: 'turn-unknown-model', model: null });
  const wire = usageWireEntry(entry);
  assert.equal(wire.model, null);
  assert.equal(wire.usage.input_tokens.value, 1000);
  assert.equal(wire.cost, null);
  assert.equal((await ledger.pending(owner)).length, 1);
});

test('a reliable per-turn price snapshot is optional and cost stays null otherwise', async t => {
  const { ledger } = await setup(t);
  const { entry } = await record(ledger, {
    nativeTurnId: 'turn-cost',
    cost: { amounts: [{ currency: 'USD', amount: '0.01' }], quality: 'estimated', completeness: 'complete',
      source: 'receiver.configured_prices', model_id: 'deepseek-v4', pricing_version: 'a'.repeat(64) },
  });
  assert.deepEqual(usageWireEntry(entry).cost, {
    amounts: [{ currency: 'USD', amount: '0.01' }], quality: 'estimated', completeness: 'complete',
    source: 'receiver.configured_prices', model_id: 'deepseek-v4', pricing_version: 'a'.repeat(64),
  });
  const { entry: noCost } = await record(ledger, { nativeTurnId: 'turn-no-cost' });
  assert.equal(usageWireEntry(noCost).cost, null);
});

test('sync sends at most 64 entries, acknowledges only the accepted ids and drains both batches', async t => {
  const { ledger } = await setup(t);
  for (let index = 0; index < 65; index++) await record(ledger, { nativeTurnId: `turn-${index}` });
  const posts = [];
  const hub = { post: async (url, body) => {
    assert.equal(url, '/api/v1/receiver-usage/sync');
    posts.push(structuredClone(body));
    return { connector_id: connectorId, accepted: body.entries.map(entry => ({ entry_id: entry.entry_id })) };
  } };
  const sync = new UsageSync(ledger);
  sync.configure(true, hubInstanceId, 'receiver-instance');
  await sync.sync({ hub, renew: async () => true });
  assert.deepEqual(posts.map(post => post.entries.length), [0, 64, 1]);
  assert.deepEqual(posts[0], { receiver_instance_id: 'receiver-instance', entries: [] });
  assert.ok(posts.every(post => post.receiver_instance_id === 'receiver-instance'));
  assert.equal(await ledger.count(owner), 0);
});

test('a partial ACK leaves the rest pending and a disabled gate makes no request or renew', async t => {
  const { ledger } = await setup(t);
  await record(ledger, { nativeTurnId: 'turn-a' });
  await record(ledger, { nativeTurnId: 'turn-b' });
  const posts = [];
  const hub = { post: async (url, body) => {
    posts.push(structuredClone(body));
    return { connector_id: connectorId, accepted: body.entries.length ? [{ entry_id: body.entries[0].entry_id }] : [] };
  } };
  const sync = new UsageSync(ledger);
  sync.configure(true, hubInstanceId, 'receiver-instance');
  let renewals = 0;
  await sync.sync({ hub, renew: async () => { renewals++; return true; } });
  assert.equal(renewals, 2, 'one renew for the connector probe and one for the batch');
  assert.deepEqual(posts.map(post => post.entries.length), [0, 2]);
  assert.equal(await ledger.count(owner), 1);

  sync.configure(false, hubInstanceId, 'receiver-instance');
  await sync.sync({ hub, renew: async () => { throw new Error('must not renew'); } });
  assert.equal(posts.length, 2);
});

test('a failed batch is retained and its backoff delays the next attempt', async t => {
  const { ledger } = await setup(t);
  await record(ledger);
  let now = 1000;
  const posts = [];
  const hub = { post: async (url, body) => { posts.push(body); throw new Error('synthetic failure'); } };
  const sync = new UsageSync(ledger, { now: () => now });
  sync.configure(true, hubInstanceId, 'receiver-instance');
  await assert.rejects(sync.sync({ hub, renew: async () => true }));
  assert.equal(await ledger.count(owner), 1);
  await sync.sync({ hub, renew: async () => true });
  assert.equal(posts.length, 1, 'no request before the backoff deadline');
  now += 1000;
  await assert.rejects(sync.sync({ hub, renew: async () => true }));
  assert.equal(posts.length, 2);
});

test('pending entries and ACKs are scoped to one Hub connector, so credentials never cross-replay', async t => {
  const { dir, ledger } = await setup(t);
  const first = await record(ledger, { nativeTurnId: 'turn-a', connectorId });
  const second = await record(ledger, { nativeTurnId: 'turn-b', connectorId: otherConnectorId });
  const posts = [];
  let authenticated = otherConnectorId;
  const hub = { post: async (url, body) => {
    posts.push(structuredClone(body));
    const accepted = body.entries.map(entry => ({ entry_id: entry.entry_id }));
    return { connector_id: authenticated, accepted };
  } };
  const sync = new UsageSync(ledger);
  sync.configure(true, hubInstanceId, 'instance-a');
  await sync.sync({ hub, renew: async () => true });
  assert.deepEqual(posts.map(post => post.entries.length), [0, 1]);
  assert.equal(posts[1].entries[0].entry_id, second.entry.entry_id);
  assert.equal(await ledger.count(owner), 1);
  assert.equal(await ledger.count({ hubInstanceId, connectorId: otherConnectorId }), 0);
  // An ACK from another connector cannot remove the first connector's row.
  assert.equal(await ledger.acknowledge({ hubInstanceId, connectorId: otherConnectorId }, [first.entry.entry_id]), 0);
  assert.deepEqual((await ledger.pending(owner)).map(entry => entry.entry_id), [first.entry.entry_id]);

  authenticated = connectorId;
  const restarted = await UsageLedger.open(dir);
  const next = new UsageSync(restarted);
  next.configure(true, hubInstanceId, 'instance-b');
  await next.sync({ hub, renew: async () => true });
  assert.deepEqual(posts.slice(-2).map(post => post.entries.length), [0, 1]);
  assert.equal(posts.at(-1).entries[0].entry_id, first.entry.entry_id);
  assert.equal(await restarted.count(owner), 0);
  assert.equal(await restarted.count({ hubInstanceId, connectorId: otherConnectorId }), 0);
});

test('a restarted sync worker replays a failed pending entry exactly once and never resurrects it', async t => {
  const { dir, ledger } = await setup(t);
  const { entry } = await record(ledger);
  const attempts = [];
  const failing = { post: async (url, body) => { attempts.push(body); throw new Error('offline'); } };
  const first = new UsageSync(ledger);
  first.configure(true, hubInstanceId, 'instance-a');
  await assert.rejects(first.sync({ hub: failing, renew: async () => true }));

  const restarted = await UsageLedger.open(dir);
  const sync = new UsageSync(restarted);
  sync.configure(true, hubInstanceId, 'instance-b');
  const accepted = [];
  const hub = { post: async (url, body) => {
    accepted.push(...body.entries.map(item => item.entry_id));
    return { connector_id: connectorId, accepted: body.entries.map(item => ({ entry_id: item.entry_id })) };
  } };
  await sync.sync({ hub, renew: async () => true });
  await sync.sync({ hub, renew: async () => true });
  assert.deepEqual(accepted, [entry.entry_id]);
  assert.equal(await restarted.count(owner), 0);
  const afterRestart = await UsageLedger.open(dir);
  assert.equal(await afterRestart.count(owner), 0);
});
