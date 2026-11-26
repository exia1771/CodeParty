import { test } from 'node:test';
import assert from 'node:assert/strict';
import { reportStatusAction } from '../src/connector.mjs';

const conflict = code => Object.assign(new Error(code), { status: 409, code });

test('stale report retries, lease conflict freezes, membership change refreshes', () => {
  assert.equal(reportStatusAction(conflict('STALE_REPORT')), 'retry');
  assert.equal(reportStatusAction(conflict('RECEIVER_CONFLICT')), 'freeze');
  assert.equal(reportStatusAction(conflict('PARTICIPATION_STALE')), 'refresh');
});

test('unknown 409s never freeze the route forever', () => {
  assert.equal(reportStatusAction(conflict('SOMETHING_ELSE')), 'refresh');
  assert.equal(reportStatusAction(Object.assign(new Error('x'), { status: 409 })), 'refresh');
});

test('non-409 errors are not classified as conflicts', () => {
  assert.equal(reportStatusAction(Object.assign(new Error('x'), { status: 500 })), 'throw');
  assert.equal(reportStatusAction(null), 'throw');
});
