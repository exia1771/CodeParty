// Reads the token counters DSH keeps in its own projection cache
// (<dsh.home>/storages/session_projcache/sessions/<sessionId>.json). ACP carries no
// prompt token counts, only context occupancy, so this is the only native source for
// per-turn and per-session usage (Hub task 2026_10_24_DshRuntimeInventory).
//
// The cache is a DSH-internal format: every version is checked, only the token,
// context and composition rows are read by key, and nothing from the file — text, title,
// cwd — is kept, logged or returned. A missing file, an unknown version, a bad row or an
// unreadable document all mean "no snapshot" (the caller then leaves the value out
// instead of guessing or reporting 0).
import { readFile } from 'node:fs/promises';
import path from 'node:path';

export const CACHE_FILE_VERSION = 7;
export const IDENTITY_FORMAT_VERSION = 4;
// DSH 0.3.0-rc.2 bumped both context projections, retaining the numeric fields below.
const ROW_VERSIONS = { tokenUsage: [2], contextPressure: [5, 6], turnBoundary: [2], contextBreakdown: [6, 7], sessionStats: [1] };

const TOKEN_KEYS = ['uncachedInputTokens', 'outputTokens', 'cacheReadTokens', 'cacheWriteTokens'];
// Native context composition. The Hub's Phase 2 breakdown is three estimated counters;
// each part must be a non-negative safe integer or the whole row is unusable.
const BREAKDOWN_KEYS = ['systemTokens', 'toolsTokens', 'messageTokens'];
// DSH's sessionStats unit: whole-session counters. Only the decode pair is used for the
// per-model-call sample; every field is checked so a foreign row version is never trusted.
const STATS_COUNTS = ['turns', 'steps', 'ttftSteps', 'decodeTokens'];
const STATS_MILLISECONDS = ['llmMs', 'toolMs', 'ttftMs', 'decodeMs'];

const isCount = value => Number.isSafeInteger(value) && value >= 0;

/** Where DSH writes one session's projection cache. */
export function projectionCachePath(home, sessionId) {
  return path.join(home, 'storages', 'session_projcache', 'sessions', `${sessionId}.json`);
}

function rowOf(rows, name) {
  const row = rows?.[name];
  if (!row || !ROW_VERSIONS[name].includes(row.ver) || !isCount(row.seq)) return null;
  if (!row.val || typeof row.val !== 'object' || Array.isArray(row.val)) return null;
  return row;
}

/** The four buckets as native counts, or null if any is missing or not a safe count. */
function totalsOf(value) {
  if (!value || typeof value !== 'object') return null;
  if (!TOKEN_KEYS.every(key => isCount(value[key]))) return null;
  return {
    uncachedInputTokens: value.uncachedInputTokens,
    outputTokens: value.outputTokens,
    cacheReadTokens: value.cacheReadTokens,
    cacheWriteTokens: value.cacheWriteTokens,
  };
}

function statsOf(row) {
  if (!row) return null;
  const value = row.val;
  if (typeof value !== 'object' || Array.isArray(value)) return null;
  if (!STATS_COUNTS.every(key => isCount(value[key]))) return null;
  if (!STATS_MILLISECONDS.every(key => Number.isFinite(value[key]) && value[key] >= 0)) return null;
  return {
    turns: value.turns,
    steps: value.steps,
    ttftSteps: value.ttftSteps,
    decodeTokens: value.decodeTokens,
    decodeMs: value.decodeMs,
  };
}

function boundaryOf(row) {
  if (!row) return null;
  const value = row.val;
  const open = value.openTurnStartSeq;
  if (!isCount(value.lastTurn)) return null;
  if (open !== null && !isCount(open)) return null;
  return {
    lastTurn: value.lastTurn,
    openTurnStartSeq: open,
    lastStepEnded: value.lastStepBoundary?.kind === 'end',
  };
}

function pressureOf(row) {
  if (!row) return null;
  const value = row.val;
  if (!isCount(value.contextWindow) || value.contextWindow <= 0) return null;
  return {
    window: value.contextWindow,
    pressureTokens: isCount(value.pressureTokens) ? value.pressureTokens : null,
    projectedTokens: isCount(value.projectedTokens) ? value.projectedTokens : null,
  };
}

/**
 * The native token composition, or null when any part is missing or not a safe count.
 * The three parts are one block: a partial breakdown would look like real data for the
 * missing part, so it is left out as a whole (Hub shows "not provided").
 */
function breakdownOf(row) {
  if (!row) return null;
  const value = row.val?.breakdown;
  if (!value || typeof value !== 'object' || Array.isArray(value)) return null;
  if (!BREAKDOWN_KEYS.every(key => isCount(value[key]))) return null;
  return {
    system: value.systemTokens,
    tools: value.toolsTokens,
    messages: value.messageTokens,
  };
}

/**
 * One parsed cache document, reduced to the fields the receiver reports. Returns null
 * when the document is not a cache this receiver understands or holds nothing usable.
 */
export function parseProjectionCache(text) {
  let document;
  try {
    document = JSON.parse(text);
  } catch {
    return null;
  }
  if (!document || document.version !== CACHE_FILE_VERSION) return null;
  const record = document.record;
  if (!record || typeof record !== 'object') return null;
  const identity = record.identity;
  if (!identity || identity.formatVersion !== IDENTITY_FORMAT_VERSION) return null;
  // createdAt identifies the native session generation without exposing its id or cwd.
  if (!isCount(identity.createdAt)) return null;
  const rows = record.rows;
  if (!rows || typeof rows !== 'object' || Array.isArray(rows)) return null;

  const tokenRow = rowOf(rows, 'tokenUsage');
  const boundaryRow = rowOf(rows, 'turnBoundary');
  const pressureRow = rowOf(rows, 'contextPressure');
  const breakdownRow = rowOf(rows, 'contextBreakdown');
  const statsRow = rowOf(rows, 'sessionStats');
  const seq = Math.max(
    tokenRow?.seq ?? -1,
    boundaryRow?.seq ?? -1,
    pressureRow?.seq ?? -1,
    breakdownRow?.seq ?? -1,
    statsRow?.seq ?? -1,
  );
  if (seq < 0) return null;
  // The token row also has to prove the turn on its own: its sequence must move, or its
  // last.turn must already name the turn the boundary row closed (see cacheCoversTurn).
  const tokenTurn = isCount(tokenRow?.val?.last?.turn) ? tokenRow.val.last.turn : null;
  return {
    createdAt: identity.createdAt,
    seq,
    tokenSeq: tokenRow?.seq ?? null,
    tokenTurn,
    totals: tokenRow ? totalsOf(tokenRow.val.totals) : null,
    boundary: boundaryOf(boundaryRow),
    pressure: pressureOf(pressureRow),
    breakdown: breakdownOf(breakdownRow),
    stats: statsOf(statsRow),
  };
}

/** Reads one session's projection cache; any failure is just "no snapshot". */
export async function readProjectionCache(home, sessionId) {
  if (typeof home !== 'string' || home.length === 0) return null;
  // The id comes from the native side; keep it a single path segment anyway.
  if (typeof sessionId !== 'string' || !/^[A-Za-z0-9][A-Za-z0-9._-]*$/.test(sessionId)) return null;
  try {
    return parseProjectionCache(await readFile(projectionCachePath(home, sessionId), 'utf8'));
  } catch {
    return null;
  }
}

/** Session totals → the three counters the Hub's `usage` shape carries. */
export function sessionCounters(totals) {
  if (!totals) return null;
  const input = totals.uncachedInputTokens + totals.cacheReadTokens + totals.cacheWriteTokens;
  if (!Number.isSafeInteger(input)) return null;
  return { input, output: totals.outputTokens, cached: totals.cacheReadTokens };
}

/**
 * The difference between two snapshots of the same session, as this turn's counters.
 * Null when the cache cannot support that reading: no totals on either side, a bucket
 * that went backwards, or a sum that leaves the safe-integer range. A real zero is
 * reported as zero only after the caller has confirmed the turn boundary advanced.
 */
export function turnCounters(before, after) {
  if (!before?.totals || !after?.totals) return null;
  const diff = {};
  for (const key of TOKEN_KEYS) {
    const value = after.totals[key] - before.totals[key];
    if (!Number.isSafeInteger(value) || value < 0) return null;
    diff[key] = value;
  }
  return sessionCounters(diff);
}

/**
 * The decode-token and decode-time growth between two sessionStats snapshots from the same
 * native session. Null when the pair cannot prove one model call (different generation,
 * missing rows, tokens not a count, backwards or non-positive time). Callers publish this as
 * scope=call, never as a turn average.
 */
export function statsDelta(before, after) {
  if (!before?.stats || !after?.stats || before.createdAt !== after.createdAt) return null;
  // DSH advances ttftSteps with the decode pair on assistant/message.
  // The separate steps count can still be waiting for step/end.
  if (after.stats.ttftSteps - before.stats.ttftSteps !== 1) return null;
  if (!Number.isSafeInteger(before.stats.decodeTokens) || !Number.isSafeInteger(after.stats.decodeTokens)) return null;
  if (!Number.isFinite(before.stats.decodeMs) || !Number.isFinite(after.stats.decodeMs)) return null;
  const tokens = after.stats.decodeTokens - before.stats.decodeTokens;
  const ms = after.stats.decodeMs - before.stats.decodeMs;
  if (!isCount(tokens) || !Number.isFinite(ms) || ms <= 0) return null;
  return { tokens, ms };
}

/** RC2 keeps the native write bucket separately; the legacy counters stay unchanged. */
export function costCounters(totals) {
  const counters = sessionCounters(totals);
  return counters ? { ...counters, written: totals.cacheWriteTokens } : null;
}

export function turnCostCounters(before, after) {
  if (!before?.totals || !after?.totals || before.createdAt !== after.createdAt) return null;
  const diff = {};
  for (const key of TOKEN_KEYS) {
    const value = after.totals[key] - before.totals[key];
    if (!isCount(value)) return null;
    diff[key] = value;
  }
  return costCounters(diff);
}

/**
 * Whether the after snapshot is proof that the turn the baseline was taken for has
 * been written: same native session, the cache advanced, the turn boundary moved on,
 * no turn is still open, and the tokenUsage row itself moved on. The last check matters
 * because the boundary row can advance while the token row still holds the previous
 * turn's totals: the difference would then be a fake zero. A token row whose last.turn
 * already names this turn is accepted even when its sequence did not move, but a missing
 * token row never proves anything.
 */
export function cacheCoversTurn(before, after) {
  if (!before || !after) return false;
  if (before.createdAt !== after.createdAt) return false;
  if (!Number.isSafeInteger(before.seq) || !Number.isSafeInteger(after.seq) || after.seq <= before.seq) return false;
  if (!before.boundary || !after.boundary) return false;
  if (before.boundary.openTurnStartSeq !== null) return false;
  if (after.boundary.openTurnStartSeq !== null) return false;
  if (!(after.boundary.lastTurn > before.boundary.lastTurn)) return false;
  const tokenSeqAdvanced = Number.isSafeInteger(after.tokenSeq) && after.tokenSeq > (before.tokenSeq ?? -1);
  const tokenReachedTurn = Number.isSafeInteger(after.tokenTurn) && after.tokenTurn === after.boundary.lastTurn;
  return tokenSeqAdvanced || tokenReachedTurn;
}
