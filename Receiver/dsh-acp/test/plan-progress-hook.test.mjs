import { test } from 'node:test';
import assert from 'node:assert/strict';
import { PlanProgressTracker, PLAN_PROGRESS_TOOL_THRESHOLD } from '../src/acp/plan-progress.mjs';
import { createPlanProgressHook } from '../src/acp/plan-progress-hook.mjs';

function deferred() {
  let resolve;
  const promise = new Promise(done => { resolve = done; });
  return { promise, resolve };
}

function fixture({ armed = true } = {}) {
  const session = { id: 'synthetic-session' };
  const agent = { session, status: 'running' };
  const agents = new Map([[session.id, agent]]);
  const arms = new WeakMap();
  if (armed) arms.set(session, { token: 'synthetic-arm', agent });
  const controller = new AbortController();
  const tracker = new PlanProgressTracker();
  let seq = 0;
  const observe = (type, data) => tracker.observe(session, { type, data, seq: ++seq });
  const makeDue = turn => {
    observe('turn/start', { turn });
    observe('todo/write', { todos: [{ content: 'Synthetic first step', status: 'in_progress' },
      { content: 'Synthetic second step', status: 'pending' }] });
    for (let i = 0; i < PLAN_PROGRESS_TOOL_THRESHOLD; i++) observe('tool/result', { turn });
  };
  makeDue(1);
  const counts = { consumed: 0, factory: 0, created: 0, next: 0 };
  const consume = tracker.consume.bind(tracker);
  tracker.consume = (...args) => { counts.consumed++; return consume(...args); };
  const createMessage = input => { counts.created++; return { ...input, role: 'user', id: 'synthetic-reminder' }; };
  const decision = { kind: 'enter', startsRequestSeries: true, messages: [{ id: 'synthetic-source' }] };
  const payload = { agent, signal: controller.signal, turn: 1 };
  const hook = getCreateMessage => createPlanProgressHook({ agents, arms, tracker,
    getCreateMessage: async () => { counts.factory++; return getCreateMessage ? getCreateMessage() : createMessage; } });
  return { session, agent, agents, arms, controller, tracker, observe, makeDue, counts, createMessage, decision, payload, hook };
}

test('a current armed decision gets one recorded reminder without changing the source or decision flags', async () => {
  const f = fixture();
  const result = await f.hook()(f.payload, async () => { f.counts.next++; return f.decision; });
  assert.equal(result.startsRequestSeries, true);
  assert.deepEqual(f.decision.messages, [{ id: 'synthetic-source' }]);
  assert.equal(result.messages[0], f.decision.messages[0]);
  assert.equal(result.messages.length, 2);
  assert.equal(result.messages[1].source.kind, 'harnesshub-plan-progress');
  assert.equal(result.messages[1].role, 'user');
  assert.equal(f.counts.next, 1);
  assert.equal(f.counts.consumed, 1);
  assert.equal(f.tracker.peek(f.session, 1), null);
});

test('an unarmed entry delegates but cannot adopt an arm created during next', async () => {
  for (const armDuringNext of [false, true]) {
    const f = fixture({ armed: false });
    const result = await f.hook()(f.payload, async () => {
      f.counts.next++;
      if (armDuringNext) f.arms.set(f.session, { token: 'late-arm', agent: f.agent });
      return f.decision;
    });
    assert.equal(result, f.decision);
    assert.deepEqual(f.counts, { consumed: 0, factory: 0, created: 0, next: 1 });
  }
});

test('a restored or replaced Agent cannot adopt another owner\'s arm on the same Session', async () => {
  const f = fixture();
  const replacement = { session: f.session, status: 'running' };
  f.agents.set(f.session.id, replacement);
  const result = await f.hook()({ ...f.payload, agent: replacement }, async () => f.decision);
  assert.equal(result, f.decision);
  assert.equal(f.counts.consumed, 0);
  assert.equal(f.counts.factory, 0);
});

const changes = {
  disarm: f => f.arms.delete(f.session),
  'replace arm': f => f.arms.set(f.session, { token: 'replacement-arm', agent: f.agent }),
  'replace registry Agent': f => f.agents.set(f.session.id, { session: f.session, status: 'running' }),
  'replace Session': f => { f.agent.session = { id: f.session.id }; },
  'cancel signal': f => f.controller.abort(),
  'leave running state': f => { f.agent.status = 'idle'; },
  'end turn': f => f.observe('turn/end', { turn: 1 }),
  'start another turn': f => f.makeDue(2),
  'change plan': f => f.observe('todo/write', { todos: [{ content: 'Synthetic first step', status: 'completed' },
    { content: 'Synthetic second step', status: 'in_progress' }] }),
};

for (const stage of ['next', 'message factory']) {
  for (const [name, change] of Object.entries(changes)) {
    test(`${name} during ${stage} cannot add a stale reminder or spend its budget`, async () => {
      const f = fixture();
      const entered = deferred(), release = deferred();
      const getCreateMessage = async () => {
        if (stage === 'message factory') { entered.resolve(); await release.promise; }
        return f.createMessage;
      };
      const next = async () => {
        f.counts.next++;
        if (stage === 'next') { entered.resolve(); await release.promise; }
        return f.decision;
      };
      const pending = f.hook(getCreateMessage)(f.payload, next);
      await entered.promise;
      change(f);
      release.resolve();
      assert.equal(await pending, f.decision);
      assert.equal(f.counts.next, 1);
      assert.equal(f.counts.consumed, 0);
      assert.equal(f.counts.created, 0);
      assert.equal(f.counts.factory, stage === 'next' ? 0 : 1);
    });
  }
}

test('a rejected decision or unavailable native message factory consumes nothing', async () => {
  const f = fixture();
  const rejected = { kind: 'reject' };
  assert.equal(await f.hook()(f.payload, async () => rejected), rejected);
  assert.equal(f.counts.factory, 0);
  assert.equal(await f.hook(async () => null)(f.payload, async () => f.decision), f.decision);
  assert.equal(f.counts.consumed, 0);
  assert.equal(f.counts.created, 0);
  assert.ok(f.tracker.peek(f.session, 1));
});

test('cancellation before entry still delegates and leaves the plan untouched', async () => {
  const f = fixture();
  f.controller.abort();
  const result = await f.hook()(f.payload, async () => { f.counts.next++; return f.decision; });
  assert.equal(result, f.decision);
  assert.deepEqual(f.counts, { consumed: 0, factory: 0, created: 0, next: 1 });
});
