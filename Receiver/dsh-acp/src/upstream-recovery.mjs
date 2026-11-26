// Only receiver-owned native metadata can authorize a retry. RPC -32603 by itself
// says nothing about whether the failure came from the model or the local runtime.
const NETWORK_CODES = new Set(['TRANSPORT', 'STREAM_CLOSED', 'TIMEOUT', 'RATE_LIMIT', 'EMPTY_RESPONSE']);
const RETRY_STATUSES = new Set([429, 500, 502, 503, 504]);

export function recoverableTurnFailure(before, after, sessionId) {
  if (!before || !after || before.sessionId !== sessionId || after.sessionId !== sessionId
    || !Number.isSafeInteger(before.cursor) || !Number.isSafeInteger(after.cursor)
    || !Number.isSafeInteger(after.seq) || after.seq <= before.cursor || after.seq > after.cursor
    || !Number.isSafeInteger(after.turn) || after.turn <= (before.turn ?? -1)) return false;
  return NETWORK_CODES.has(after.code) || after.code === 'SERVER' && RETRY_STATUSES.has(after.status);
}

export { upstreamRetryDelay, UPSTREAM_RECOVERY_PROMPT } from '../../common/upstream-recovery.mjs';
