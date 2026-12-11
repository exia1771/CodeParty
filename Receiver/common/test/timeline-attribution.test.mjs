import test from 'node:test';
import assert from 'node:assert/strict';
import { WorkLog, WorkSync, timelineTurnKey } from '../work-log.mjs';
import { Connector } from '../connector.mjs';
import { HubClient } from '../hub/http.mjs';
import { workItem as claudeWorkItem } from '../../claude-code/src/native/runtime.mjs';

const log = (enabled = true) => {
  const work = new WorkLog({ timelineActivities: enabled, unplannedActivity: true, now: () => 1_000 });
  work.ensureSession('synthetic-session');
  return work;
};
const key = (work, turn) => timelineTurnKey(work.sessionKey, turn);
const plan = status => [{ text: 'Synthetic plan', status }];
const rows = work => work.timelinePayload(work.snapshot()).timeline_attribution ?? [];

test('turn hashing is scoped, stable, and rejects missing/invalid identity', () => {
  const work = log();
  const a = key(work, 'native-turn-a');
  assert.match(a, /^[a-f0-9]{64}$/);
  assert.equal(a, key(work, 'native-turn-a'));
  assert.notEqual(a, key(work, 'native-turn-b'));
  assert.notEqual(a, timelineTurnKey('another-session', 'native-turn-a'));
  for (const value of [undefined, '', 'bad\nturn', 'a'.repeat(257)]) assert.equal(key(work, value), null);
});

test('canonical connector work projects only proven turn and exact native Skill call', () => {
  const work = log(), route = { threadId: 'synthetic-thread' };
  const connector = { workFor: () => work, workSync: { changed() {} } };
  const emit = (data) => Connector.prototype.applyWork.call(connector, route, { threadId: route.threadId, ...data });
  emit({ turnId: 'native-turn-a', type: 'plan', plan: plan('in_progress') });
  emit({ turnId: 'native-turn-a', type: 'item', phase: 'started', item: claudeWorkItem('native-skill', 'Skill', { skill: 'synthetic-private-skill', args: 'private-input' }) });
  emit({ turnId: 'native-turn-a', type: 'item', phase: 'completed', item: claudeWorkItem('native-skill', 'Skill', {}, 'completed') });
  emit({ turnId: 'native-turn-a', type: 'item', phase: 'completed', item: claudeWorkItem('lookalike', 'Skill_other', {}, 'completed') });
  emit({ type: 'item', phase: 'started', item: { id: 'missing-turn', kind: 'tool', title: 'Skill', status: 'running' } });
  emit({ turnId: 'native-turn-a', type: 'item', phase: 'completed', item: { id: 'thought', kind: 'thought', text: 'private reasoning', status: 'completed' } });
  // Live generic generation is a WorkLog display item only, not an executed tool.
  work.item('generating', { kind: 'tool', title: 'Preparing call', systemLabel: 'tool_preparation' }, 1_000);
  const payload = work.timelinePayload(work.snapshot());
  const turn = key(work, 'native-turn-a');
  assert.equal(payload.timeline_plan_turn_key, turn);
  assert.deepEqual(payload.timeline_attribution, [
    { item_id: 'native-skill', turn_key: turn, skill: true },
    { item_id: 'lookalike', turn_key: turn },
  ]);
  assert.doesNotMatch(JSON.stringify(payload), /native-turn-a|private|Generating|Preparing call|reasoning/);
  assert.equal(Object.hasOwn(work.snapshot().steps[0].items[0], 'skill'), false);
});

test('no guessed identity across item reuse, session reset, disabled capability or restore', () => {
  const work = log(), a = key(work, 'turn-a'), b = key(work, 'turn-b');
  work.setPlan(plan('in_progress'), 10, a);
  work.item('reused', { kind: 'tool', status: 'running' }, 11, { turnKey: a });
  work.item('unknown', { kind: 'command' }, 12, { turnKey: null });
  work.item('unknown', { kind: 'command', status: 'completed' }, 13, { turnKey: a });
  work.item('reused', { kind: 'tool', status: 'completed' }, 14, { turnKey: b });
  assert.deepEqual(rows(work), []);
  // An unchanged plan observation in a new turn does not claim that turn changed it.
  assert.equal(work.setPlan(plan('in_progress'), 15, b), false);
  assert.equal(work.timelinePayload(work.snapshot()).timeline_plan_turn_key, a);
  assert.equal(work.setPlan([], 16, b), true);
  assert.equal(work.timelinePayload(work.snapshot()).timeline_plan_turn_key, b);
  assert.equal(work.snapshot().plan_updated_at, new Date(16).toISOString());
  work.setPlan(plan('completed'), 17); // no proven turn for this actual change
  assert.equal(work.timelinePayload(work.snapshot()).timeline_plan_turn_key, undefined);
  work.item('proven', { kind: 'tool' }, 17, { turnKey: a });
  assert.equal(rows(work).length, 1);
  const state = work.persisted();
  assert.doesNotMatch(JSON.stringify(state), /timeline|turn_key/);
  const restored = log();
  assert.equal(restored.restore(state), true);
  restored.item('proven', { kind: 'tool', status: 'completed' }, 18, { turnKey: a });
  assert.deepEqual(restored.timelinePayload(restored.snapshot()), {});
  work.timelineActivities = false;
  assert.deepEqual(work.timelinePayload(work.snapshot()), {});
  work.timelineActivities = true;
  assert.deepEqual(work.timelinePayload(work.snapshot()), {});
  work.ensureSession('another-session');
  assert.deepEqual(work.timelinePayload(work.snapshot()), {});
});

test('only IDs present in the current clipped snapshot can be attributed; at most 256', () => {
  const work = log();
  const a = key(work, 'turn-a');
  for (let group = 0; group < 4; group++) {
    work.setPlan(Array.from({ length: 4 }, (_, i) => ({ text: `Step ${i}`, status: i === group ? 'in_progress' : i < group ? 'completed' : 'pending' })), group * 200 + 1, a);
    for (let i = 0; i < 84; i++) work.item(`item-${group}-${i}`, { kind: 'tool', status: 'completed' }, group * 200 + i + 2, { turnKey: a });
  }
  const snapshot = work.snapshot(), payload = work.timelinePayload(snapshot);
  const sentIds = new Set(snapshot.steps.flatMap(step => step.items.map(item => item.id)));
  assert.equal(sentIds.size, 320);
  assert.equal(payload.timeline_attribution.length, 256);
  assert.ok(payload.timeline_attribution.every(row => sentIds.has(row.item_id)));
  assert.ok(!sentIds.has('item-0-0'));
  assert.ok(Buffer.byteLength(JSON.stringify({ snapshot, ...payload })) < 1024 * 1024);
  work.setPlan([{ text: 'Replacement plan', status: 'in_progress' }], 999); // dropped old steps and unproven plan
  assert.deepEqual(work.timelinePayload(work.snapshot()), {});
});

async function sendWork(work) {
  let body, callback;
  const sync = new WorkSync({ hub: { async post(_url, value) { body = value; return { accepted: true }; } },
    instanceId: 'receiver', now: () => 0, timers: { setTimeout(fn) { callback = fn; return 1; }, clearTimeout() {} } });
  sync.configure(true);
  sync.track('route', work, () => ({ projectId: 'project', membershipId: 'member', generation: 2 }));
  sync.changed('route', { urgent: true });
  callback();
  await sync.settle();
  return body;
}

test('negotiated sync adds only optional envelope metadata; older meta keeps the old shape', async () => {
  const old = log(false), current = log(true);
  for (const work of [old, current]) {
    const turnKey = key(work, 'native-turn');
    work.setPlan(plan('pending'), 1, turnKey);
    work.item('tool-1', { kind: 'tool', status: 'completed' }, 2, { turnKey });
  }
  const legacy = await sendWork(old), newer = await sendWork(current);
  assert.deepEqual(Object.keys(legacy).sort(), ['generation', 'membership_id', 'receiver_instance_id', 'revision', 'session_key', 'snapshot']);
  assert.deepEqual(newer.snapshot, legacy.snapshot);
  assert.deepEqual(newer.timeline_attribution, [{ item_id: 'tool-1', turn_key: key(current, 'native-turn') }]);
  assert.equal(newer.timeline_plan_turn_key, key(current, 'native-turn'));
});

test('Hub meta request opts into timeline activity attribution', async () => {
  const original = globalThis.fetch;
  let captured;
  globalThis.fetch = async (_url, init) => {
    captured = init.headers;
    return new Response(JSON.stringify({ data: { entries: { timeline_activities: true } } }), { status: 200 });
  };
  try {
    const meta = await new HubClient({ baseUrl: 'http://synthetic.invalid', token: 'synthetic' }).meta();
    assert.equal(captured['X-HarnessHub-Timeline-Activities'], '1');
    assert.equal(meta.entries.timeline_activities, true);
  } finally { globalThis.fetch = original; }
});
