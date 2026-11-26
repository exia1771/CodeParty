import { test } from 'node:test';
import assert from 'node:assert/strict';
import { api, RequestTimeout } from '../app/src/api.ts';
import { snapshotGate, waitForFresh } from '../app/src/lib/refresh.ts';

test('a slow background snapshot is not replaced by each new poll; explicit refresh invalidates it', () => {
  const gate = snapshotGate();
  assert.equal(gate.canPoll(), true);
  const slow = gate.begin();
  assert.equal(gate.canPoll(), false);
  assert.equal(gate.current(slow), true);
  gate.invalidate();
  assert.equal(gate.current(slow), false);
  const fresh = gate.begin();
  gate.finish();
  assert.equal(gate.canPoll(), false);
  assert.equal(gate.current(fresh), true);
  gate.finish();
  assert.equal(gate.canPoll(), true);
});

test('maintenance predicates never get stale state after a failed refresh', async () => {
  let attempts = 0;
  const result = await waitForFresh(async timeout => {
    assert.ok(timeout > 0 && timeout <= 150);
    return ++attempts === 2;
  }, () => {
    assert.equal(attempts, 2);
    return true;
  }, 150, 1);
  assert.equal(result, true);
});

test('a pending refresh cannot indefinitely extend the total maintenance deadline', async () => {
  let called = false;
  const result = await waitForFresh(() => new Promise(() => {}), () => {
    called = true;
    return true;
  }, 15, 1);
  assert.equal(result, false);
  assert.equal(called, false);
});

test('browser API bounds both pending transport and response body without assuming write failure', async t => {
  const original = globalThis.fetch;
  t.after(() => { globalThis.fetch = original; });
  let signal;
  globalThis.fetch = (_path, init) => { signal = init.signal; return new Promise(() => {}); };
  await assert.rejects(api('/api/test', {}, 15), RequestTimeout);
  assert.equal(signal.aborted, true);
  globalThis.fetch = (_path, init) => {
    signal = init.signal;
    return Promise.resolve({ ok: true, headers: new Headers({ 'content-type': 'application/json' }),
      json: () => new Promise(() => {}) });
  };
  await assert.rejects(api('/api/state', undefined, 15), RequestTimeout);
  assert.equal(signal.aborted, true);
});

test('API retains confirmed pre-submission evidence on HTTP error', async t => {
  const original = globalThis.fetch;
  t.after(() => { globalThis.fetch = original; });
  globalThis.fetch = async () => new Response(JSON.stringify({ ok: false, job_submitted: false, code: 'BLOCKED', output: '拒绝' }),
    { status: 409, headers: { 'content-type': 'application/json' } });
  assert.deepEqual(await api('/api/test', {}, 100), { ok: false, job_submitted: false, code: 'BLOCKED', output: '拒绝' });
});
