import { test } from 'node:test';
import assert from 'node:assert/strict';
import { restartRequiredFor } from '../runtime-config.mjs';

test('a save immediately after start is pending, and a later process start clears it', () => {
  const restart = { at: 1_000, reason: 'extension' };
  assert.equal(restartRequiredFor(restart, new Date(900).toISOString(), 'active'), true);
  assert.equal(restartRequiredFor(restart, new Date(1_000).toISOString(), 'active'), false);
  assert.equal(restartRequiredFor(restart, new Date(2_000).toISOString(), 'active'), false);
  assert.equal(restartRequiredFor(restart, new Date(2_000).toISOString(), 'inactive'), false);
  assert.equal(restartRequiredFor(null, new Date(2_000).toISOString(), 'active'), false);
  assert.equal(restartRequiredFor(restart, null, 'activating'), true, 'unknown start time must not hide a pending marker');
});
