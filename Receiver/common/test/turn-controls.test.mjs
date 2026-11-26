import test from 'node:test';
import assert from 'node:assert/strict';
import { TurnControls } from '../turn-controls.mjs';

const route = { key: 'route', projectId: 'scope', membershipId: 'membership', generation: 2 };
const actionId = 'e00000000000040008000000000000001';
function fixture(cancel = async () => 'interrupted') {
  const control = new TurnControls();
  control.configure(true);
  const active = control.begin(route.key, { actionId, generation: 2 }, cancel);
  const request = { request_id: 'stop-request', membership_id: route.membershipId, receiver_instance_id: 'instance',
    generation: 2, execution_id: active.executionId, action_id: actionId, state: 'requested' };
  const calls = [];
  const hub = { post: async (url, body) => { calls.push({ url, body }); return { stop_request: body.receipt ? null : request }; } };
  const sync = () => control.sync({ hub, instanceId: 'instance', routes: [route] });
  return { control, active, request, calls, hub, sync };
}

test('turn stop waits for native confirmation and reports only that exact input attempt', async () => {
  let confirm;
  const f = fixture(async () => new Promise(resolve => { confirm = resolve; }));
  const pending = f.sync();
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(f.active.stopRequested, true);
  assert.equal(f.calls.some(call => call.body.receipt), false);
  confirm('interrupted');
  await pending;
  assert.deepEqual(f.calls.at(-1).body.receipt, { request_id: 'stop-request', execution_id: f.active.executionId,
    action_id: actionId, state: 'interrupted' });
  assert.deepEqual(f.control.describe(route.key), { execution_id: f.active.executionId, action_id: actionId, started_at: f.active.startedAt });
});

test('a stale stop request cannot cancel a replacement turn or another membership generation', async () => {
  for (const stale of ['execution', 'membership', 'generation', 'instance']) {
    let cancelled = 0;
    const f = fixture(async () => { cancelled++; return 'interrupted'; });
    if (stale === 'execution') f.request.execution_id = 'previous-execution';
    if (stale === 'membership') f.request.membership_id = 'previous-membership';
    if (stale === 'generation') f.request.generation = 1;
    if (stale === 'instance') f.request.receiver_instance_id = 'previous-instance';
    await f.sync();
    assert.equal(cancelled, 0);
    assert.equal(f.active.stopRequested, false);
    assert.equal(f.calls.at(-1).body.receipt?.state, stale === 'execution' ? 'already_finished' : undefined);
  }
});

test('interruption failure remains failed, and a failed receipt upload is retried without repeating native control', async () => {
  let cancelled = 0;
  const f = fixture(async () => { cancelled++; throw new Error('private native text'); });
  const post = f.hub.post;
  let failedUpload = false;
  f.hub.post = async (url, body) => {
    if (body.receipt && !failedUpload) { failedUpload = true; throw new Error('network'); }
    return post(url, body);
  };
  await assert.rejects(f.sync());
  assert.equal(f.control.receipts.size, 1);
  await f.sync();
  assert.equal(cancelled, 1);
  assert.equal(f.calls.at(-1).body.receipt.state, 'failed');
  assert.equal(f.calls.at(-1).body.receipt.error_code, 'interrupt_unconfirmed');
  assert.equal(JSON.stringify(f.calls).includes('private native text'), false);
});

test('disabled controls do not publish extensions or call unsupported endpoints', async () => {
  const f = fixture();
  f.control.configure(false);
  await f.sync();
  assert.equal(f.calls.length, 0);
  assert.equal(f.control.describe(route.key), null);
});

test('branch stops and failed receipt uploads remain scoped to each session of a project', async () => {
  const control = new TurnControls();
  control.configure(true);
  const routes = ['a', 'b'].map(branchId => ({ ...route, key: `route:${branchId}`, branchId }));
  const cancelled = [];
  const executions = routes.map(current => control.begin(current.key, { actionId, generation: 2 }, async () => {
    cancelled.push(current.branchId); return 'interrupted';
  }));
  const posts = [];
  let failUpload = true;
  const hub = { async post(_url, body) {
    posts.push(structuredClone(body));
    if (body.receipt) {
      if (failUpload) throw new Error('offline');
      return {};
    }
    const index = routes.findIndex(current => current.branchId === body.branch_id);
    return { stop_request: { request_id: `stop:${body.branch_id}`, receiver_instance_id: 'instance',
      membership_id: route.membershipId, generation: 2, branch_id: body.branch_id,
      execution_id: executions[index].executionId, action_id: actionId, state: 'requested' } };
  } };
  await Promise.allSettled(routes.map(current => control.syncRoute(hub, 'instance', current)));
  assert.equal(control.receipts.size, 2);
  assert.deepEqual(cancelled.sort(), ['a', 'b']);
  failUpload = false;
  await control.sync({ hub, instanceId: 'instance', routes });
  assert.equal(control.receipts.size, 0);
  assert.equal(cancelled.length, 2);
  for (const body of posts.filter(body => body.receipt)) assert.equal(body.receipt.request_id, `stop:${body.branch_id}`);
});

test('a stop response from another branch cannot interrupt the current branch', async () => {
  const f = fixture(() => assert.fail('cross-branch stop'));
  f.request.branch_id = 'other';
  await f.control.sync({ hub: f.hub, instanceId: 'instance', routes: [{ ...route, branchId: 'current' }] });
  assert.equal(f.active.stopRequested, false);
  assert.equal(f.calls.length, 1);
});

test('a delayed sync response uses the current native owner, preserving both old and new stop requests', async () => {
  for (const requested of ['old', 'new']) {
    const f = fixture();
    let deliver;
    const receipts = [];
    f.hub.post = async (_url, body) => {
      if (body.receipt) { receipts.push(body.receipt); return { stop_request: null }; }
      return new Promise(resolve => { deliver = resolve; });
    };
    const pending = f.sync();
    await new Promise(resolve => setImmediate(resolve));
    f.control.complete(route.key, f.active);
    let cancelledNew = 0;
    const next = f.control.begin(route.key, { actionId: actionId + 'next', generation: 2 }, async () => {
      cancelledNew++; return 'interrupted';
    });
    const target = requested === 'old' ? f.active : next;
    deliver({ stop_request: { ...f.request, execution_id: target.executionId, action_id: target.actionId } });
    await pending;
    assert.equal(cancelledNew, requested === 'new' ? 1 : 0);
    assert.equal(receipts[0].execution_id, target.executionId);
    assert.equal(receipts[0].state, requested === 'new' ? 'interrupted' : 'already_finished');
  }
});
