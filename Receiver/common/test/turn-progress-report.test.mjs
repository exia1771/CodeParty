import test from 'node:test';
import assert from 'node:assert/strict';
import { Connector } from '../connector.mjs';

function fixture({ progress = true } = {}) {
  const route = { threadId: 'thread-1', binding: { workspace: { generation: 2, branch_id: 'branch-1', request_id: 'request-1' } } };
  const execution = { executionId: 'execution-1', actionId: 'eaction', generation: 2, branchId: 'branch-1', requestId: 'request-1', startedAt: '2026-12-05T12:00:00.000Z' };
  const control = { enabled: true, active: new Map([[route, execution]]),
    describe: () => {
      const current = control.active.get(route);
      return current ? { execution_id: current.executionId, action_id: current.actionId, started_at: current.startedAt } : null;
    },
    current: (key, current) => control.active.get(key) === current };
  const reports = [];
  const connector = Object.assign(Object.create(Connector.prototype), { turnProgressReports: progress, turnControls: control,
    current: () => true, leaseValid: () => true, report: async key => { reports.push(key); return true; },
    track: promise => { return promise; }, handleFailure() {} });
  return { route, execution, control, connector, reports };
}

test('native progress is recorded once for the current active turn and gated by meta', async t => {
  const { route, execution, connector, reports } = fixture();
  connector.noteNativeProgress(route, execution, 'thread-1', 2, 'eaction', 'native-prompt-first-progress', { kind: 'tool' });
  assert.match(execution.nativeProgressAt, /^\d{4}-\d{2}-\d{2}T/);
  const first = execution.nativeProgressAt;
  connector.noteNativeProgress(route, execution, 'thread-1', 2, 'eaction', 'native-prompt-first-progress', { kind: 'reply' });
  assert.equal(execution.nativeProgressAt, first, 'same turn keeps the first E5 timestamp');
  assert.equal(reports.length, 1, 'only the first E5 publishes a report');
  assert.equal(connector.activeTurnFor(route).native_progress_at, first);
  const replacement = { executionId: 'execution-2', actionId: 'eaction-2', startedAt: '2026-12-05T12:00:01.000Z' };
  connector.turnControls.active.set(route, replacement);
  assert.equal(connector.activeTurnFor(route)?.native_progress_at, undefined, 'a replacement turn cannot inherit old progress');

  connector.turnProgressReports = false;
  assert.equal(connector.activeTurnFor(route).native_progress_at, undefined, 'old Hub never receives the field');
  t.diagnostic(`first=${first}`);
});

test('usage, wrong generation, stale execution and non-current route do not record progress', () => {
  const { route, execution, control, connector } = fixture();
  connector.noteNativeProgress(route, execution, 'thread-1', 2, 'eaction', 'native-prompt-first-progress', { kind: 'usage' });
  assert.equal(execution.nativeProgressAt, undefined);
  connector.noteNativeProgress(route, execution, 'thread-1', 1, 'eaction', 'native-prompt-first-progress', { kind: 'tool' });
  assert.equal(execution.nativeProgressAt, undefined);
  connector.noteNativeProgress(route, execution, 'thread-1', 2, 'eaction', 'native-prompt-accepted', {});
  assert.equal(execution.nativeProgressAt, undefined);
  control.active.delete(route);
  connector.noteNativeProgress(route, execution, 'thread-1', 2, 'eaction', 'native-prompt-first-progress', { kind: 'tool' });
  assert.equal(execution.nativeProgressAt, undefined);

  control.active.set(route, execution);
  connector.leaseValid = () => false;
  connector.noteNativeProgress(route, execution, 'thread-1', 2, 'eaction', 'native-prompt-first-progress', { kind: 'tool' });
  assert.equal(execution.nativeProgressAt, undefined);
  connector.leaseValid = () => true;
  for (const bad of [
    { branchId: 'other-branch' }, { requestId: 'other-request' }, { actionId: 'eother' },
  ]) {
    const saved = { ...execution };
    Object.assign(execution, bad);
    connector.noteNativeProgress(route, execution, 'thread-1', 2, 'eaction', 'native-prompt-first-progress', { kind: 'tool' });
    assert.equal(execution.nativeProgressAt, undefined, JSON.stringify(bad));
    Object.assign(execution, saved);
  }
});
