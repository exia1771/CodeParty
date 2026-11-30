import assert from 'node:assert/strict';
import test from 'node:test';

import {
  DEFAULT_SESSION_LEASE_MS,
  createDesktopSessionRegistry,
  parseDesktopSessionId,
} from '../../src/desktop/http/index.mjs';

const SESSION = '11111111-1111-1111-1111-111111111111';

test('session identifiers are canonical UUIDs and invalid values are validation errors', () => {
  assert.equal(parseDesktopSessionId(undefined), null);
  assert.equal(parseDesktopSessionId(null), null);
  assert.equal(parseDesktopSessionId(SESSION.toUpperCase()), SESSION);
  // C# RequireSession uses Guid.TryParse, not the JSON Guid converter: whitespace and N/B/P work.
  for (const value of [
    `  ${SESSION}  `,
    SESSION.replaceAll('-', ''),
    `{${SESSION}}`,
    `(${SESSION})`,
  ]) {
    assert.equal(parseDesktopSessionId(value), SESSION);
  }
  for (const value of [
    '',
    'not-a-session',
    '11111111-1111-1111-1111-11111111111',
    '00000000-0000-0000-0000-000000000000',
  ]) {
    assert.throws(
      () => parseDesktopSessionId(value),
      (error) => error.code === 'VALIDATION_ERROR' && error.details === null,
    );
  }
});

test('session presence touches, renews, releases and expires with the C# lease', () => {
  assert.equal(DEFAULT_SESSION_LEASE_MS, 45_000);
  let now = 1_000;
  const sessions = createDesktopSessionRegistry({ now: () => now });

  sessions.touch(SESSION);
  assert.equal(sessions.isActive(SESSION), true);
  now += 44_999;
  assert.equal(sessions.isActive(SESSION), true);
  sessions.renew(SESSION);
  now += 44_999;
  assert.equal(sessions.isActive(SESSION), true);
  now += 1;
  assert.equal(sessions.isActive(SESSION), false);
  assert.equal(sessions.size(), 0);

  sessions.touch(SESSION);
  sessions.release(SESSION);
  assert.equal(sessions.isActive(SESSION), false);
  sessions.touch(SESSION);
  now += 45_000;
  assert.equal(sessions.size(), 0);
});

test('session registry rejects invalid lease configuration', () => {
  assert.throws(() => createDesktopSessionRegistry({ leaseMs: 0 }), TypeError);
  assert.throws(() => createDesktopSessionRegistry({ leaseMs: 1.5 }), TypeError);
  assert.throws(() => createDesktopSessionRegistry({ now: 'not-a-function' }), TypeError);
});
