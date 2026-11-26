import { test } from 'node:test';
import assert from 'node:assert/strict';
import { PermissionBridge } from '../src/permission.mjs';
import { OperationApproval } from '../../common/operation-approval.mjs';

const project = { project_id: 'p1', name: '群' };
const binding = { membershipId: 'm1', agentId: 'a1' };

function frame(overrides = {}) {
  return {
    jsonrpc: '2.0',
    id: 7,
    method: 'session/request_permission',
    params: {
      sessionId: 's1',
      toolCall: { toolCallId: 'call-1' },
      options: [
        { optionId: 'allow-once', name: 'Allow once', kind: 'allow_once' },
        { optionId: 'reject-once', name: 'Reject', kind: 'reject_once' },
      ],
      ...overrides,
    },
  };
}

function fakeHub({ decision = 'approve', state = 'answered', createError = null, approvalOptionId = null } = {}) {
  const commands = [];
  return {
    commands,
    async command(projectId, operation, payload, key) {
      if (createError) throw createError;
      commands.push({ projectId, operation, payload, key });
      return { data: { interaction_id: 'i1' } };
    },
    async get(path) {
      assert.match(path, /\/interactions\/i1$/);
      return { interaction_id: 'i1', state, response: state === 'answered' ? { decision, approval_option_id: approvalOptionId } : null };
    },
  };
}

test('an approve answer selects the native allow-once option', async () => {
  const hub = fakeHub({ decision: 'approve' });
  const answers = [];
  const bridge = new PermissionBridge({ hub, log: () => {}, pollMs: 1, instanceId: 'inst' });
  const result = await bridge.handle(frame(), answer => { answers.push(answer); return true; }, { project, binding, toolTitle: 'bash' });
  assert.equal(result, 'applied');
  assert.deepEqual(answers, [{ outcome: { outcome: 'selected', optionId: 'allow-once' } }]);
  const delivery = hub.commands.findLast(command => command.operation === 'interactions.delivery');
  assert.equal(delivery.payload.state, 'applied');
  assert.equal(hub.commands[0].operation, 'interactions.create');
  assert.equal(hub.commands[0].payload.kind, 'tool_approval');
  assert.match(hub.commands[0].payload.native_ref, /^acp:call-1$/);
  assert.equal(hub.commands[0].payload.action.tool, 'bash');
  assert.equal(hub.commands[0].key, 'dsh-perm-' + hub.commands[0].payload.action.fingerprint);
});

test('a reject answer selects reject-once and never allow-once', async () => {
  const hub = fakeHub({ decision: 'reject' });
  const answers = [];
  const bridge = new PermissionBridge({ hub, log: () => {}, pollMs: 1, instanceId: 'inst' });
  const result = await bridge.handle(frame(), answer => { answers.push(answer); return true; }, { project, binding, toolTitle: 'bash' });
  assert.equal(result, 'applied');
  assert.deepEqual(answers, [{ outcome: { outcome: 'selected', optionId: 'reject-once' } }]);
  const delivery = hub.commands.findLast(command => command.operation === 'interactions.delivery');
  assert.equal(delivery.payload.state, 'applied');
});

test('closed or expired cards answer cancelled, not allow', async () => {
  const hub = fakeHub({ state: 'expired' });
  const answers = [];
  const bridge = new PermissionBridge({ hub, log: () => {}, pollMs: 1 });
  const result = await bridge.handle(frame(), answer => { answers.push(answer); return true; }, { project, binding, toolTitle: 'bash' });
  assert.equal(result, 'unknown');
  assert.deepEqual(answers, [{ outcome: { outcome: 'cancelled' } }]);
});

test('a hidden card creation failure is reported unsupported and cancelled', async () => {
  const error = Object.assign(new Error('forbidden'), { status: 403, code: 'PERMISSION_DENIED' });
  const hub = fakeHub({ createError: error });
  const answers = [];
  const bridge = new PermissionBridge({ hub, log: () => {}, pollMs: 1 });
  const result = await bridge.handle(frame(), answer => { answers.push(answer); return true; }, { project, binding, toolTitle: 'bash' });
  assert.equal(result, 'unsupported');
  assert.deepEqual(answers, [{ outcome: { outcome: 'cancelled' } }]);
});

test('an implementation without one-time allow is unsupported', async () => {
  const hub = fakeHub();
  const answers = [];
  const bridge = new PermissionBridge({ hub, log: () => {}, pollMs: 1 });
  const result = await bridge.handle(
    frame({ options: [{ optionId: 'always', name: 'Always', kind: 'allow_always' }] }),
    answer => answers.push(answer),
    { project, binding, toolTitle: 'bash' },
  );
  assert.equal(result, 'unsupported');
  assert.deepEqual(answers, [{ outcome: { outcome: 'cancelled' } }]);
  assert.equal(hub.commands.length, 0);
});

test('new Hub control context fences a nonzero generation and reports each delivery with a distinct key', async () => {
  const hub = fakeHub();
  const receiverContext = { receiver_instance_id: '00000000-0000-4000-8000-000000000001',
    session_generation: 2, session_request_id: '00000000-0000-4000-8000-000000000002', native_session_ref: 's1' };
  const bridge = new PermissionBridge({ hub, log: () => {}, instanceId: receiverContext.receiver_instance_id });
  assert.equal(await bridge.handle(frame(), () => true, { project, binding, receiverContext }), 'applied');
  const created = hub.commands[0];
  assert.deepEqual(created.payload.receiver_context, receiverContext);
  assert.match(created.key, /^rcv:00000000-0000-4000-8000-000000000001:dsh-perm-/);
  assert.equal(created.payload.approval_options, undefined, 'DSH never infers a native session scope');
  const deliveries = hub.commands.filter(item => item.operation === 'interactions.delivery');
  assert.deepEqual(deliveries.map(item => item.payload.state), ['received', 'applied']);
  assert.notEqual(deliveries[0].key, deliveries[1].key);
  for (const item of deliveries) assert.deepEqual(item.payload.receiver_context, receiverContext);
});

test('native action parameters and the received tool projection change the fingerprint without disclosing them', async () => {
  const fingerprints = [];
  for (const [rawInput, toolFingerprint] of [['SYNTHETIC_ARGUMENT_A', 'tool-a'], ['SYNTHETIC_ARGUMENT_B', 'tool-a'], ['SYNTHETIC_ARGUMENT_B', 'tool-b']]) {
    const hub = fakeHub();
    const bridge = new PermissionBridge({ hub, log: () => {}, instanceId: 'fixed-instance' });
    await bridge.handle(frame({ toolCall: { toolCallId: 'call-1', rawInput } }), () => true,
      { project, binding, toolFingerprint });
    fingerprints.push(hub.commands[0].payload.action.fingerprint);
    assert.equal(JSON.stringify(hub.commands).includes(rawInput), false);
  }
  assert.equal(new Set(fingerprints).size, 3);
});

test('unoffered session choice is cancelled rather than silently downgraded to once', async () => {
  const hub = fakeHub({ approvalOptionId: 'native-session' });
  const answers = [];
  const bridge = new PermissionBridge({ hub, log: () => {} });
  assert.equal(await bridge.handle(frame(), result => { answers.push(result); return true; }, { project, binding }), 'unknown');
  assert.deepEqual(answers, [{ outcome: { outcome: 'cancelled' } }]);
  assert.equal(hub.commands.at(-1).payload.state, 'unknown');
});

test('lease or generation change while receiving a decision cannot approve the old RPC', async () => {
  const hub = fakeHub();
  let current = true;
  const command = hub.command;
  hub.command = async (...args) => {
    const result = await command(...args);
    if (args[1] === 'interactions.delivery') current = false;
    return result;
  };
  const answers = [];
  const bridge = new PermissionBridge({ hub, log: () => {} });
  assert.equal(await bridge.handle(frame(), result => { answers.push(result); return true; },
    { project, binding, isCurrent: () => current }), 'unknown');
  assert.deepEqual(answers, [{ outcome: { outcome: 'cancelled' } }]);
});

test('a rejected delivery fence cancels the native request even before local discovery sees the new generation', async () => {
  const hub = fakeHub();
  const command = hub.command;
  hub.command = async (...args) => {
    if (args[1] === 'interactions.delivery' && args[2].state === 'received') {
      throw Object.assign(new Error('SYNTHETIC_STALE'), { code: 'PARTICIPATION_STALE' });
    }
    return command(...args);
  };
  const answers = [];
  const bridge = new PermissionBridge({ hub, log: () => {} });
  assert.equal(await bridge.handle(frame(), result => { answers.push(result); return true; }, { project, binding }), 'unknown');
  assert.deepEqual(answers, [{ outcome: { outcome: 'cancelled' } }]);
});

test('timed out pending cards are withdrawn with the original receiver context and waiting clears on failure', async () => {
  const hub = fakeHub({ state: 'pending' });
  const receiverContext = { receiver_instance_id: '00000000-0000-4000-8000-000000000001',
    session_generation: 1, session_request_id: '00000000-0000-4000-8000-000000000002', native_session_ref: 's1' };
  const waiting = [], answers = [];
  const bridge = new PermissionBridge({ hub, log: () => {}, timeoutMs: 0,
    instanceId: receiverContext.receiver_instance_id, onWaiting: (...args) => waiting.push(args) });
  assert.equal(await bridge.handle(frame(), result => { answers.push(result); return true; }, { project, binding, receiverContext }), 'unknown');
  assert.deepEqual(answers, [{ outcome: { outcome: 'cancelled' } }]);
  const withdrawn = hub.commands.find(item => item.operation === 'interactions.withdraw');
  assert.deepEqual(withdrawn.payload.receiver_context, receiverContext);
  assert.match(withdrawn.key, /^rcv:[0-9a-f-]{36}:withdraw:/);
  assert.deepEqual(waiting, [['p1', 'i1'], ['p1', null]]);
});

const instanceId = '00000000-0000-4000-8000-000000000001';
const sourceEventId = '00000000-0000-4000-8000-000000000003';
const receiverContext = { receiver_instance_id: instanceId, session_generation: 2,
  session_request_id: '00000000-0000-4000-8000-000000000002', native_session_ref: 's1' };
const review = index => ({ tool: 'command', summary: `Fixed synthetic command ${index}`, scope: '/fixed/synthetic',
  parameters_summary: null, fingerprint: 'a'.repeat(64) });

function operationFixture({ selected = 'operation', decision = 'approve', onUse, supported = true, onCommand } = {}) {
  const commands = [], cards = new Map(), answers = [], waiting = [];
  let current = true;
  const hub = {
    async command(projectId, operation, payload, key) {
      commands.push({ projectId, operation, payload, key });
      await onCommand?.(operation, payload);
      if (operation === 'interactions.create') {
        const id = `00000000-0000-4000-8000-${String(cards.size + 10).padStart(12, '0')}`;
        cards.set(id, payload);
        return { data: { interaction_id: id } };
      }
      if (operation === 'interactions.approval_use') {
        const state = await onUse?.(fixture, payload);
        return { data: { operation: state ?? { ...payload.operation_context, state: 'active' } } };
      }
      return { data: {} };
    },
    async get(path) {
      const id = path.split('/').at(-1);
      assert.ok(cards.has(id));
      return { interaction_id: id, state: 'answered', response: { decision, approval_option_id: selected } };
    },
  };
  const operation = supported ? new OperationApproval({ hub, projectId: project.project_id, instanceId, receiverContext, sourceEventId }) : null;
  const bridge = new PermissionBridge({ hub, log: () => {}, instanceId, pollMs: 1,
    onWaiting: (...args) => waiting.push(args) });
  const fixture = { commands, answers, waiting, operation, hub,
    setCurrent(value) { current = value; },
    async step(index, override = {}, written = true) {
      const request = frame({ toolCall: { toolCallId: `call-${index}`, rawInput: { command: `Fixed command ${index}` } },
        options: [{ optionId: `actual-allow-${index}`, kind: 'allow_once' }, { optionId: `actual-reject-${index}`, kind: 'reject_once' },
          { optionId: `never-always-${index}`, kind: 'allow_always' }] });
      request.id = index;
      return bridge.handle(request, answer => { answers.push({ index, ...answer }); return written; },
        { project, binding, toolTitle: 'bash', toolFingerprint: `fixed-tool-${index}`, receiverContext,
          operation, review: review(index), isCurrent: () => current, ...override });
    },
  };
  return fixture;
}

for (const parallel of [false, true]) test(`ten ${parallel ? 'concurrent' : 'sequential'} command RPCs share one card and authorize each original allow_once`, async () => {
  const f = operationFixture();
  const results = parallel ? await Promise.all(Array.from({ length: 10 }, (_, index) => f.step(index))) : [];
  if (!parallel) for (let index = 0; index < 10; index++) results.push(await f.step(index));
  assert.deepEqual(results, Array(10).fill('applied'));
  const creates = f.commands.filter(item => item.operation === 'interactions.create');
  const uses = f.commands.filter(item => item.operation === 'interactions.approval_use');
  assert.equal(creates.length, 1);
  assert.equal(uses.length, 10);
  assert.equal(new Set(uses.map(item => item.payload.action.fingerprint)).size, 10);
  assert.deepEqual(creates[0].payload.action, uses[0].payload.action, 'create and first Use audit different native actions');
  assert.deepEqual(creates[0].payload.operation_context, f.operation.context);
  assert.equal(creates[0].payload.approval_options[0].scope, 'operation');
  assert.equal(creates[0].payload.action.summary, review(0).summary);
  assert.equal(creates[0].payload.action.scope, review(0).scope);
  assert.notEqual(creates[0].payload.action.fingerprint, review(0).fingerprint, 'adapter fingerprint did not bind the native RPC');
  assert.deepEqual(f.answers.map(({ index, outcome }) => outcome), Array.from({ length: 10 }, (_, index) => ({ outcome: 'selected', optionId: `actual-allow-${index}` })));
  assert.deepEqual(f.commands.filter(item => item.operation === 'interactions.delivery').map(item => item.payload.state), ['received', 'applied']);
  assert.deepEqual(f.waiting, [['p1', uses[0].payload.interaction_id], ['p1', null]]);
});

for (const [decision, selected] of [['reject', null], ['approve', 'unknown-choice']]) test(`${decision}/${selected} blocks queued requests without creating more cards`, async () => {
  const f = operationFixture({ decision, selected });
  await Promise.all([f.step(1), f.step(2), f.step(3)]);
  assert.equal(f.commands.filter(item => item.operation === 'interactions.create').length, 1);
  assert.equal(f.commands.filter(item => item.operation === 'interactions.approval_use').length, 0);
  assert.equal(f.operation.blocked, true);
  assert.deepEqual(f.answers.map(item => item.outcome), decision === 'reject'
    ? [{ outcome: 'selected', optionId: 'actual-reject-1' }, { outcome: 'cancelled' }, { outcome: 'cancelled' }]
    : Array(3).fill({ outcome: 'cancelled' }));
});

for (const state of ['revoked', 'expired', 'unavailable', 'unknown']) test(`Use ${state} fails closed and never falls back to more cards`, async () => {
  const f = operationFixture({ onUse: (_, payload) => ({ ...payload.operation_context, state }) });
  await Promise.all([f.step(1), f.step(2), f.step(3)]);
  assert.equal(f.commands.filter(item => item.operation === 'interactions.create').length, 1);
  assert.equal(f.commands.filter(item => item.operation === 'interactions.approval_use').length, 1);
  assert.deepEqual(f.answers.map(item => item.outcome), Array(3).fill({ outcome: 'cancelled' }));
  assert.deepEqual(f.commands.filter(item => item.operation === 'interactions.delivery').map(item => item.payload.state), ['received', 'unknown']);
});

test('a failed later Use cancels every waiter instead of recreating an approval card', async () => {
  let uses = 0;
  const f = operationFixture({ onUse: () => { if (++uses === 2) throw Object.assign(new Error('Fixed network failure'), { code: 'NETWORK' }); } });
  await Promise.all([f.step(1), f.step(2), f.step(3)]);
  assert.equal(f.commands.filter(item => item.operation === 'interactions.create').length, 1);
  assert.equal(uses, 2);
  assert.deepEqual(f.answers.map(item => item.outcome), [{ outcome: 'selected', optionId: 'actual-allow-1' }, { outcome: 'cancelled' }, { outcome: 'cancelled' }]);
});

for (const field of ['operation_id', 'source_event_id']) test(`a Use response for another ${field} cannot approve the native RPC`, async () => {
  const f = operationFixture({ onUse: (_, payload) => ({ ...payload.operation_context, [field]: '00000000-0000-4000-8000-999999999999', state: 'active' }) });
  assert.equal(await f.step(1), 'unknown');
  assert.deepEqual(f.answers[0].outcome, { outcome: 'cancelled' });
});

for (const field of ['receiver_instance_id', 'session_generation', 'session_request_id', 'native_session_ref']) test(`mismatched ${field} never offers or uses an operation grant`, async () => {
  const f = operationFixture();
  assert.equal(await f.step(1, { receiverContext: { ...receiverContext, [field]: field === 'session_generation' ? 3 : 'foreign-context' } }), 'unknown');
  assert.equal(f.commands.length, 0);
  assert.deepEqual(f.answers[0].outcome, { outcome: 'cancelled' });
});

for (const phase of ['received', 'use']) test(`lease/turn invalidation during ${phase} prevents the old native allow`, async () => {
  let f;
  f = operationFixture({ onCommand: operation => { if (phase === 'received' && operation === 'interactions.delivery') f.setCurrent(false); },
    onUse: () => { if (phase === 'use') f.setCurrent(false); } });
  assert.equal(await f.step(1), 'unknown');
  assert.deepEqual(f.answers[0].outcome, { outcome: 'cancelled' });
  assert.equal(f.operation.blocked, true);
});

for (const variant of ['once', 'old-hub', 'no-review']) test(`${variant} remains single-step and never grants an operation`, async () => {
  const f = operationFixture({ selected: null, supported: variant !== 'old-hub' });
  for (let index = 1; index <= 3; index++) assert.equal(await f.step(index, variant === 'no-review' ? { review: null } : {}), 'applied');
  const creates = f.commands.filter(item => item.operation === 'interactions.create');
  assert.equal(creates.length, 3);
  assert.equal(f.commands.filter(item => item.operation === 'interactions.approval_use').length, 0);
  if (variant !== 'once') for (const item of creates) {
    assert.equal(item.payload.approval_options, undefined);
    assert.equal(item.payload.operation_context, undefined);
  }
  assert.deepEqual(f.answers.map(item => item.outcome.optionId), ['actual-allow-1', 'actual-allow-2', 'actual-allow-3']);
});

test('an unreviewed request cannot borrow an existing command grant and blocks later waiters', async () => {
  const f = operationFixture();
  assert.equal(await f.step(1), 'applied');
  assert.equal(await f.step(2, { review: null }), 'unknown');
  assert.equal(await f.step(3), 'unknown');
  assert.equal(f.commands.filter(item => item.operation === 'interactions.create').length, 1);
  assert.equal(f.commands.filter(item => item.operation === 'interactions.approval_use').length, 1);
  assert.deepEqual(f.answers.slice(1).map(item => item.outcome), [{ outcome: 'cancelled' }, { outcome: 'cancelled' }]);
});

test('an unsuccessful original RPC write reports unknown and blocks rather than claiming execution success', async () => {
  const f = operationFixture();
  assert.equal(await f.step(1, {}, false), 'unknown');
  assert.equal(f.answers.length, 1, 'original native RPC was answered more than once');
  assert.equal(f.operation.blocked, true);
  assert.equal(f.commands.at(-1).payload.state, 'unknown');
});

test('closing an operation while its card waits cancels the original RPC once and drains the queue', async () => {
  const commands = [], answers = [];
  let cardRead;
  const read = new Promise(resolve => { cardRead = resolve; });
  const hub = {
    async command(projectId, operation, payload) {
      commands.push({ operation, payload });
      return { data: { interaction_id: '00000000-0000-4000-8000-000000000010' } };
    },
    async get() { cardRead(); return { state: 'pending', version: 1 }; },
  };
  const operation = new OperationApproval({ hub, projectId: project.project_id, instanceId, receiverContext, sourceEventId });
  const bridge = new PermissionBridge({ hub, log: () => {}, instanceId, pollMs: 1 });
  const pending = bridge.handle(frame(), result => { answers.push(result); return true; },
    { project, binding, receiverContext, operation, review: review(1), isCurrent: () => true });
  await read;
  await operation.close('cancelled');
  assert.equal(await pending, 'unknown');
  assert.deepEqual(answers, [{ outcome: { outcome: 'cancelled' } }]);
  assert.ok(commands.some(item => item.operation === 'interactions.withdraw'));
  assert.equal(commands.some(item => item.operation === 'interactions.approval_use'), false);
});


test('CB2 background timeout rejects the original native request in its branch without delivery on a closed card', async () => {
  const hub = fakeHub();
  hub.get = async () => ({ state: 'closed', close_reason: 'expired', close_detail: 'background_timeout' });
  const waiting = [], answers = [];
  const bridge = new PermissionBridge({ hub, log: () => {}, instanceId: 'inst', onWaiting: (...args) => waiting.push(args) });
  const receiverContext = { receiver_instance_id: 'inst', session_generation: 2, session_request_id: 'request-b',
    native_session_ref: 'native-b', branch_id: 'branch-b' };
  const result = await bridge.handle(frame(), answer => { answers.push(answer); return true; },
    { project, binding, routeKey: 'p1:branch-b', receiverContext });
  assert.equal(result, 'applied');
  assert.deepEqual(answers, [{ outcome: { outcome: 'selected', optionId: 'reject-once' } }]);
  assert.deepEqual(waiting, [['p1:branch-b', 'i1'], ['p1:branch-b', null]]);
  assert.deepEqual(hub.commands[0].payload.receiver_context, receiverContext);
  assert.equal(hub.commands.some(command => command.operation === 'interactions.delivery'), false);
});
