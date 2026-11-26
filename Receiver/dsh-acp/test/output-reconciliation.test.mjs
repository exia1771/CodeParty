import { test } from 'node:test';
import assert from 'node:assert/strict';
import { settleActionOutputs } from '../src/hub/messages.mjs';

test('output reconciliation retries only the GET and preserves its result', async () => {
  let calls = 0;
  const retries = [];
  const expected = { items: [{ counts_as_reply: true }] };
  const hub = { async get(route, query, { signal }) {
    assert.equal(route, '/api/v1/projects/project/actions/action/outputs');
    assert.equal(query, undefined);
    assert.equal(signal.aborted, false);
    if (++calls < 3) throw Object.assign(new Error('synthetic'), { code: 'NETWORK', retryable: true });
    return expected;
  } };
  assert.equal(await settleActionOutputs(hub, 'project', 'action', {
    isCurrent: () => true, retryDelay: () => 1, onRetry: (_error, attempt) => retries.push(attempt),
  }), expected);
  assert.equal(calls, 3);
  assert.deepEqual(retries, [1, 2]);
});

test('output reconciliation aborts an in-flight read on stop or identity change', async () => {
  let current = true, calls = 0, aborted = false;
  const hub = { get(_route, _query, { signal }) {
    calls++;
    return new Promise((_resolve, reject) => signal.addEventListener('abort', () => {
      aborted = true;
      reject(Object.assign(new Error('synthetic'), { code: 'REQUEST_CANCELLED' }));
    }, { once: true }));
  } };
  const pending = settleActionOutputs(hub, 'p', 'a', { isCurrent: () => current });
  current = false;
  assert.equal(await pending, null);
  assert.equal(aborted, true);
  assert.equal(calls, 1);
});

test('output reconciliation does not accept a late result for a replaced identity', async () => {
  let current = true;
  const hub = { async get() { current = false; return { items: [] }; } };
  assert.equal(await settleActionOutputs(hub, 'p', 'a', { isCurrent: () => current }), null);
});

test('output reconciliation does not retry authentication and permanent failures', async () => {
  for (const status of [401, 403, 404, 422]) {
    let calls = 0;
    const failure = Object.assign(new Error('synthetic'), { status, retryable: false });
    const hub = { async get() { calls++; throw failure; } };
    await assert.rejects(settleActionOutputs(hub, 'p', 'a', { isCurrent: () => true }), error => error === failure);
    assert.equal(calls, 1);
  }
});
