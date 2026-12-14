import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import {
  CACHE_FILE_VERSION,
  cacheCoversTurn,
  parseProjectionCache,
  projectionCachePath,
  readProjectionCache,
  sessionCounters,
  turnCounters,
} from '../src/session-cache.mjs';

const CREATED = 1792826945226;
const totals = (uncachedInputTokens = 0, outputTokens = 0, cacheReadTokens = 0, cacheWriteTokens = 0) =>
  ({ uncachedInputTokens, outputTokens, cacheReadTokens, cacheWriteTokens });

function document({
  version = CACHE_FILE_VERSION,
  formatVersion = 4,
  createdAt = CREATED,
  seq = 10,
  token,
  pressure,
  boundary,
  breakdown,
  breakdownVer = 6,
  extraRows = {},
} = {}) {
  const rows = { ...extraRows };
  if (token !== undefined) rows.tokenUsage = { ver: 2, seq, val: { totals: token, last: { turn: 1, step: 1, buckets: token } } };
  if (pressure !== undefined) rows.contextPressure = { ver: 5, seq, val: pressure };
  if (boundary !== undefined) rows.turnBoundary = { ver: 2, seq, val: boundary };
  if (breakdown !== undefined) rows.contextBreakdown = { ver: breakdownVer, seq, val: { breakdown } };
  return JSON.stringify({ version, record: { identity: { formatVersion, createdAt, cwd: 'D:/fake/cwd' }, rows } });
}

const boundaryAt = (lastTurn, openTurnStartSeq = null) =>
  ({ lastTurn, openTurnStartSeq, lastStepBoundary: { kind: 'end', seq: 9 } });
const pressureAt = (pressureTokens, contextWindow = 1000000, projectedTokens = undefined) =>
  ({ surfaceTokens: 100, contextWindow, pressureTokens, ...(projectedTokens === undefined ? {} : { projectedTokens }), sampledSurfaceTokens: 90 });
const breakdownAt = (systemTokens = 600, toolsTokens = 700, messageTokens = 800) =>
  ({ systemTokens, toolsTokens, messageTokens });

test('a current cache document gives totals, pressure and the turn boundary', () => {
  const snapshot = parseProjectionCache(document({
    token: totals(100, 20, 900, 5),
    pressure: pressureAt(1234),
    boundary: boundaryAt(3),
  }));
  assert.deepEqual(snapshot, {
    createdAt: CREATED,
    seq: 10,
    tokenSeq: 10,
    tokenTurn: 1,
    totals: totals(100, 20, 900, 5),
    boundary: { lastTurn: 3, openTurnStartSeq: null, lastStepEnded: true },
    pressure: { window: 1000000, pressureTokens: 1234, projectedTokens: null },
    breakdown: null,
    stats: null,
  });
});

test('the context composition is read when all three parts are non-negative safe integers', () => {
  const snapshot = parseProjectionCache(document({ token: totals(1), breakdown: breakdownAt(687, 8922, 5701) }));
  assert.deepEqual(snapshot.breakdown, { system: 687, tools: 8922, messages: 5701 });
  // A real zero is a real part; only a missing/broken one drops the block.
  assert.deepEqual(parseProjectionCache(document({ token: totals(1), breakdown: breakdownAt(0, 0, 0) })).breakdown,
    { system: 0, tools: 0, messages: 0 });
});

test('a partial or wrongly versioned composition is left out without touching other rows', () => {
  for (const bad of [breakdownAt(-1), breakdownAt(1.5), breakdownAt(Number.MAX_SAFE_INTEGER + 2), breakdownAt('7'), { systemTokens: 1, toolsTokens: 2 }]) {
    const snapshot = parseProjectionCache(document({ token: totals(5, 2, 3), pressure: pressureAt(77), breakdown: bad }));
    assert.equal(snapshot.breakdown, null, JSON.stringify(bad));
    assert.deepEqual(snapshot.totals, totals(5, 2, 3), 'the token row still works');
    assert.equal(snapshot.pressure.pressureTokens, 77);
  }
  const old = parseProjectionCache(document({ token: totals(1), breakdown: breakdownAt(), breakdownVer: 5 }));
  assert.equal(old.breakdown, null);
  assert.deepEqual(old.totals, totals(1));
});

test('a composition row counts towards the snapshot sequence', () => {
  const snapshot = parseProjectionCache(document({ token: totals(1), seq: 10, breakdown: breakdownAt() }));
  assert.equal(snapshot.seq, 10);
  const later = parseProjectionCache(JSON.stringify({
    version: CACHE_FILE_VERSION,
    record: {
      identity: { formatVersion: 4, createdAt: CREATED },
      rows: { contextBreakdown: { ver: 6, seq: 21, val: { breakdown: breakdownAt() } } },
    },
  }));
  assert.equal(later.seq, 21);
  assert.deepEqual(later.breakdown, { system: 600, tools: 700, messages: 800 });
});

test('a cache document of another version or identity format is not trusted', () => {
  assert.equal(parseProjectionCache(document({ version: CACHE_FILE_VERSION + 1, token: totals(1) })), null);
  assert.equal(parseProjectionCache(document({ formatVersion: 3, token: totals(1) })), null);
  assert.equal(parseProjectionCache('not json'), null);
  assert.equal(parseProjectionCache(document()), null, 'nothing usable');
});

test('DSH 0.3 context projections retain the three counts and pressure, unknown revisions stay absent', () => {
  const snapshot = ver => parseProjectionCache(document({ token: totals(1),
    breakdown: breakdownAt(), breakdownVer: ver + 1,
    extraRows: { contextPressure: { ver, seq: 10, val: pressureAt(55) } } }));
  assert.deepEqual(snapshot(6).breakdown, { system: 600, tools: 700, messages: 800 });
  assert.equal(snapshot(6).pressure.pressureTokens, 55);
  assert.equal(snapshot(7).breakdown, null);
  assert.equal(snapshot(7).pressure, null);
});

test('only rows of the expected version are read', () => {
  const token = { ver: 99, seq: 10, val: { totals: totals(1) } };
  const snapshot = parseProjectionCache(document({ pressure: pressureAt(50), extraRows: { tokenUsage: token } }));
  assert.equal(snapshot.totals, null);
  assert.equal(snapshot.tokenSeq, null);
  assert.equal(snapshot.tokenTurn, null);
  assert.deepEqual(snapshot.pressure, { window: 1000000, pressureTokens: 50, projectedTokens: null });
});

test('a token row without a usable last.turn still gives totals but no turn proof', () => {
  const token = { ver: 2, seq: 10, val: { totals: totals(7) } };
  const snapshot = parseProjectionCache(document({ boundary: boundaryAt(3), extraRows: { tokenUsage: token } }));
  assert.deepEqual(snapshot.totals, totals(7));
  assert.equal(snapshot.tokenSeq, 10);
  assert.equal(snapshot.tokenTurn, null);
});

test('counts must be non-negative safe integers', () => {
  for (const bad of [-1, 1.5, Number.MAX_SAFE_INTEGER + 2, '7', null]) {
    const snapshot = parseProjectionCache(document({ token: { ...totals(1), cacheReadTokens: bad }, pressure: pressureAt(10) }));
    assert.equal(snapshot.totals, null, `cacheReadTokens=${String(bad)}`);
  }
  // A pressure row without a usable window is ignored as a whole.
  assert.equal(parseProjectionCache(document({ token: totals(1), pressure: pressureAt(10, 0) })).pressure, null);
});

test('projected tokens are read when the provider pressure is absent', () => {
  const snapshot = parseProjectionCache(document({ token: totals(1), pressure: pressureAt(undefined, 64000, 4321) }));
  assert.deepEqual(snapshot.pressure, { window: 64000, pressureTokens: null, projectedTokens: 4321 });
});

test('reads the cache file for one session and returns null for missing or broken files', async () => {
  const home = await mkdtemp(path.join(tmpdir(), 'dsh-cache-'));
  const sessionId = '11111111-1111-4111-8111-111111111111';
  const file = projectionCachePath(home, sessionId);
  assert.equal(await readProjectionCache(home, sessionId), null);
  await mkdir(path.dirname(file), { recursive: true });
  await writeFile(file, document({ token: totals(5, 2, 3), pressure: pressureAt(77) }));
  assert.deepEqual((await readProjectionCache(home, sessionId)).totals, totals(5, 2, 3));
  await writeFile(file, '{ broken');
  assert.equal(await readProjectionCache(home, sessionId), null);
  assert.equal(await readProjectionCache(home, '..\\..\\etc\\passwd'), null);
  assert.equal(await readProjectionCache(home, '../../etc/passwd'), null);
  assert.equal(await readProjectionCache(home, ''), null);
});

test('input is uncached plus cache read plus cache write; cached is the cache read part', () => {
  assert.deepEqual(sessionCounters(totals(100, 20, 900, 5)), { input: 1005, output: 20, cached: 900 });
  assert.deepEqual(sessionCounters(totals()), { input: 0, output: 0, cached: 0 });
  assert.equal(sessionCounters(null), null);
  assert.equal(sessionCounters({ ...totals(1), cacheReadTokens: undefined }), null);
  assert.equal(sessionCounters(totals(Number.MAX_SAFE_INTEGER, 0, Number.MAX_SAFE_INTEGER)), null, 'sum overflow');
});

test('a turn is the difference of two snapshots of the same session', () => {
  const before = { createdAt: CREATED, totals: totals(100, 20, 900) };
  const after = { createdAt: CREATED, totals: totals(140, 35, 1500) };
  assert.deepEqual(turnCounters(before, after), { input: 40 + 600, output: 15, cached: 600 });
  // A real zero needs the caller to have confirmed the turn boundary; the diff itself is 0.
  assert.deepEqual(turnCounters(before, { ...before }), { input: 0, output: 0, cached: 0 });
  // A bucket that went backwards, or a missing snapshot, cannot be this turn.
  assert.equal(turnCounters(after, before), null);
  assert.equal(turnCounters({ createdAt: CREATED, totals: null }, after), null);
  assert.equal(turnCounters(before, { createdAt: CREATED, totals: totals(Number.MAX_SAFE_INTEGER, 0, Number.MAX_SAFE_INTEGER) }), null);
});

test('the turn is only covered once the cache advanced, closed the turn and moved lastTurn', () => {
  const before = { createdAt: CREATED, seq: 10, tokenSeq: 10, tokenTurn: 3, boundary: { lastTurn: 3, openTurnStartSeq: null } };
  const after = { createdAt: CREATED, seq: 11, tokenSeq: 11, tokenTurn: 4, boundary: { lastTurn: 4, openTurnStartSeq: null } };
  assert.equal(cacheCoversTurn(before, after), true);
  assert.equal(cacheCoversTurn(before, { ...after, seq: 10 }), false, 'cache did not advance');
  assert.equal(cacheCoversTurn(before, { ...after, boundary: { lastTurn: 3, openTurnStartSeq: null } }), false, 'same turn');
  assert.equal(cacheCoversTurn(before, { ...after, boundary: { lastTurn: 4, openTurnStartSeq: 20 } }), false, 'turn still open');
  assert.equal(cacheCoversTurn(before, { ...after, createdAt: CREATED + 1 }), false, 'another native session');
  assert.equal(cacheCoversTurn({ ...before, boundary: null }, after), false, 'no baseline boundary');
  assert.equal(cacheCoversTurn(null, after), false);
});

test('the token row itself must prove the turn, so a lagging row cannot fake a zero', () => {
  const before = { createdAt: CREATED, seq: 10, tokenSeq: 10, tokenTurn: 3, boundary: { lastTurn: 3, openTurnStartSeq: null } };
  // The boundary moved on but the token row still holds the previous turn's totals.
  const after = { createdAt: CREATED, seq: 12, tokenSeq: 10, tokenTurn: 3, boundary: { lastTurn: 4, openTurnStartSeq: null } };
  assert.equal(cacheCoversTurn(before, after), false, 'a stale token row cannot prove this turn');
  // A row that did not move but already names this turn is still proof.
  assert.equal(cacheCoversTurn(before, { ...after, tokenTurn: 4 }), true);
  // Without any token row information there is no proof at all.
  assert.equal(cacheCoversTurn(before, { ...after, tokenSeq: null, tokenTurn: null }), false);
  // A baseline that never saw a token row accepts any token row sequence.
  const noBaselineRow = { ...before, tokenSeq: null, tokenTurn: null };
  assert.equal(cacheCoversTurn(noBaselineRow, { ...after, tokenSeq: 0, tokenTurn: null }), true);
});
