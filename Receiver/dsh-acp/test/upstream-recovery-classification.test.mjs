import { test } from 'node:test';
import assert from 'node:assert/strict';
import { recoverableTurnFailure, upstreamRetryDelay } from '../src/upstream-recovery.mjs';

const before = { sessionId: 'same', cursor: 100, turn: 3 };
const failure = { sessionId: 'same', cursor: 110, seq: 109, turn: 4, code: 'SERVER', status: 503 };

test('only a newly ended native model failure in this session can authorize recovery', () => {
  assert.equal(recoverableTurnFailure(before, failure, 'same'), true);
  for (const changed of [null, { ...failure, sessionId: 'other' }, { ...failure, seq: 100 },
    { ...failure, seq: 111 }, { ...failure, turn: 3 }, { ...failure, code: 'UNKNOWN' },
    { ...failure, status: 401 }, { ...failure, status: 403 }, { ...failure, status: 400 },
    { ...failure, status: 501 }, { ...failure, seq: 109.5 }]) {
    assert.equal(recoverableTurnFailure(before, changed, 'same'), false);
  }
  assert.equal(recoverableTurnFailure(null, failure, 'same'), false);
  assert.equal(recoverableTurnFailure({ ...before, sessionId: 'other' }, failure, 'same'), false);
  assert.equal(recoverableTurnFailure({ ...before, turn: null }, failure, 'same'), true);
  for (const code of ['TRANSPORT', 'STREAM_CLOSED', 'TIMEOUT', 'RATE_LIMIT', 'EMPTY_RESPONSE'])
    assert.equal(recoverableTurnFailure(before, { ...failure, code, status: null }, 'same'), true);
});

test('retry delays back off and remain capped through a prolonged outage', () => {
  assert.deepEqual([1, 2, 3, 4, 5, 10, 100000].map(upstreamRetryDelay), [5000, 10000, 20000, 40000, 60000, 60000, 60000]);
});
