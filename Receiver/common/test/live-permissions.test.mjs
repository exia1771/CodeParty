import test from 'node:test';
import assert from 'node:assert/strict';
import { LivePermissionControl } from '../live-permissions.mjs';
import { sameWorkspace, workspaceIntent } from '../workspace.mjs';

function fixture() {
  const control = new LivePermissionControl(), route = {};
  let target = { generation: 7, requestId: 'fixed-session', revision: 1, mode: 'full_access' };
  let actual = 'workspace_write', thread = 'same-native-thread', current = true, busy = false;
  let invalidations = 0;
  const receipts = [], calls = [];
  const options = {
    target: () => target, actual: () => actual, threadId: () => thread, current: () => current, busy: () => busy,
    invalidate: () => { invalidations++; }, changed: async () => receipts.push(control.receipt(route)),
    apply: async (id, mode) => { calls.push([id, mode]); actual = mode; return { state: 'applied', permissionMode: mode }; },
  };
  return { control, route, options, receipts, calls, run: () => control.ensure(route, options),
    setTarget: value => { target = { ...target, ...value }; }, setActual: value => { actual = value; },
    setBusy: value => { busy = value; }, setCurrent: value => { current = value; },
    setThread: value => { thread = value; }, get invalidations() { return invalidations; } };
}

test('a live permission revision changes only policy, independently of workspace/session identity', async () => {
  const f = fixture();
  assert.equal(await f.run(), true);
  assert.deepEqual(f.calls, [['same-native-thread', 'full_access']]);
  assert.deepEqual(f.control.receipt(f.route), { revision: 1, state: 'applied', permission_mode: 'full_access', error_code: null });
  await f.run();
  assert.equal(f.calls.length, 1);
  assert.equal(f.invalidations, 1, 'one revision revokes old approval grants once');
  const saved = { workspaceGeneration: 7, workspaceRequestId: 'fixed-session', workspaceRequestedPath: null,
    workspacePermissionMode: 'workspace_write' };
  assert.equal(sameWorkspace(saved, { generation: 7, requestId: 'fixed-session', requestedPath: null,
    permissionMode: 'full_access', permissionRevision: 1 }), true, 'policy update must not trigger session recreation');
  assert.equal(sameWorkspace(saved, { generation: 8, requestId: 'new-session', requestedPath: null,
    permissionMode: 'full_access', permissionRevision: 1 }), false, 'the actual session-generation fence is retained');
  assert.equal(sameWorkspace(saved, { generation: 7, requestId: 'fixed-session', requestedPath: null,
    permissionMode: 'full_access' }), false, 'legacy mode changes retain the old strict behavior');
});

test('busy native deferral keeps the actual old mode until an independently confirmed boundary', async () => {
  const f = fixture(); f.setBusy(true);
  let count = 0;
  f.options.apply = async () => { count++; return { state: 'deferred', permissionMode: 'workspace_write' }; };
  assert.equal(await f.run(), false);
  assert.equal(f.control.receipt(f.route).state, 'deferred');
  assert.equal(f.control.receipt(f.route).permission_mode, 'workspace_write');
  await f.run(); assert.equal(count, 1, 'busy polling cannot repeat the same native update');
  f.setActual('full_access');
  assert.equal(await f.run(), true);
  assert.equal(f.control.receipt(f.route).state, 'applied');
});

test('an ACK with no native mode confirmation is failed and is never automatically retried', async () => {
  const f = fixture(); let count = 0;
  f.options.apply = async () => { count++; return { state: 'applied', permissionMode: 'full_access' }; };
  assert.equal(await f.run(), false); await f.run();
  assert.equal(count, 1);
  assert.deepEqual(f.control.receipt(f.route), { revision: 1, state: 'failed', permission_mode: 'workspace_write', error_code: 'native_unconfirmed' });
  f.setTarget({ revision: 2, mode: 'workspace_write' });
  f.options.apply = async () => ({ state: 'applied', permissionMode: 'workspace_write' });
  assert.equal(await f.run(), true, 'a distinct user intent can recover without replacing the session');
});

test('quick A to B to A changes are serialized and stale results cannot confirm the later revision', async () => {
  const f = fixture();
  let release;
  const gate = new Promise(resolve => { release = resolve; });
  f.options.apply = async (id, mode) => {
    f.calls.push([id, mode]);
    if (f.calls.length === 1) await gate;
    f.setActual(mode);
    return { state: 'applied', permissionMode: mode };
  };
  const first = f.run();
  while (!f.calls.length) await new Promise(resolve => setImmediate(resolve));
  f.setTarget({ revision: 2, mode: 'workspace_write' }); const second = f.run();
  f.setTarget({ revision: 3, mode: 'full_access' }); const third = f.run();
  release(); await Promise.all([first, second, third]);
  assert.equal(f.control.receipt(f.route).revision, 3);
  assert.equal(f.control.receipt(f.route).state, 'applied');
  assert.equal(f.receipts.some(value => value.revision === 1 && value.state === 'applied'), false);
  assert.equal(f.calls.at(-1)[1], 'full_access');
});

test('a replaced route cannot persist a delayed result and another branch stays independent', async () => {
  const f = fixture();
  f.options.apply = async () => { f.setCurrent(false); return { state: 'applied', permissionMode: 'full_access' }; };
  assert.equal(await f.run(), false);
  assert.equal(f.receipts.some(value => value.state === 'applied'), false);
  const other = fixture(); assert.equal(await other.run(), true);
  assert.equal(f.control.receipt(other.route), null);
});

test('an explicitly unknown native readback cannot be replaced with a cached full-access value', async () => {
  const f = fixture(); f.setActual('full_access'); f.setTarget({ mode: 'workspace_write' });
  f.options.apply = async () => { throw Object.assign(new Error('Fixed native failure'),
    { code: 'PERMISSION_MODE_UNCONFIRMED', actualPermissionMode: null }); };
  assert.equal(await f.run(), false);
  assert.equal(f.control.receipt(f.route).permission_mode, null);
});

test('native permission drift blocks input without silently restoring a wider cached intent', async () => {
  const f = fixture(); await f.run();
  f.setActual('workspace_write');
  assert.equal(await f.run(), false);
  assert.equal(f.calls.length, 1, 'an old full-access intent cannot be replayed to undo a later native restriction');
  assert.equal(f.control.receipt(f.route).state, 'failed');
  assert.equal(f.control.receipt(f.route).permission_mode, 'workspace_write');
});

test('a delayed applying report cannot resurrect an old full-access intent after a newer downgrade is confirmed', async () => {
  const f = fixture();
  let release;
  const gate = new Promise(resolve => { release = resolve; });
  const changed = f.options.changed;
  f.options.changed = async () => {
    const receipt = f.control.receipt(f.route);
    await changed();
    if (receipt.revision === 1 && receipt.state === 'applying') await gate;
  };
  const old = f.run();
  f.setTarget({ revision: 2, mode: 'workspace_write' });
  assert.equal(await f.run(), true);
  release(); await old;
  assert.deepEqual(f.calls, [['same-native-thread', 'workspace_write']], 'a stale request never reaches native policy');
});

test('invalid permission revisions are rejected without becoming a session restart', () => {
  for (const revision of [-1, 1.5, '1']) assert.throws(() => workspaceIntent({ project: {}, workspace: {
    generation: 0, history_after_event_seq: 0, permission_mode: 'workspace_write', permission_revision: revision,
  } }), { code: 'WORKSPACE_STATE_CONFLICT' });
});

test('a replacement session cannot inherit the previous generation full-access receipt', async () => {
  const f = fixture(); await f.run();
  assert.equal(f.control.receipt(f.route, { threadId: 'new-thread', generation: 8, requestId: 'new-session' }), null);
  f.setThread('new-thread'); f.setActual('workspace_write');
  f.setTarget({ generation: 8, requestId: 'new-session', revision: 0, mode: 'workspace_write' });
  assert.equal(await f.run(), true);
  assert.equal(f.control.receipt(f.route), null);
});
