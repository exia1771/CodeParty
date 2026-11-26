// Conversation branches (Hub docs/contracts/conversation-branches.md, meta entry
// `conversation_branches`). Every session generation is bound to a branch and to a mode
// (fresh / resume); the receiver keeps, per route, branch_id → native session identity in its
// private state and reports honestly what happened to the branch's native history.
//
// Only identifiers and the actual path the session was created in are kept: never messages,
// thoughts, prompts or credentials. Nothing here is written into the workspace's
// `.harness/.../session.json` (its 8-key format stays unchanged, conversation-branches §10.1).

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
/** One entry per branch; a conversation has at most 200 branches (conversation-branches §2). */
export const BRANCH_SESSION_LIMIT = 200;
export const RESUME_ERROR_CODES = new Set(['no_native_session', 'not_found', 'unsupported', 'workspace_changed', 'native_rejected']);
const RECEIPT_KEYS = ['branch_id', 'native_history', 'resume_error_code', 'transcript_seeded'];

/** Branch-bound generations exist only on a Hub that declares both switches; an old Hub never sees a new field. */
export function branchesEnabled(entries) {
  return entries?.conversation_branches === true && entries?.receiver_workspaces === true;
}

/**
 * The branch the current generation is bound to: `{ branchId, mode }` with mode fresh / resume
 * (null for generation 0), or null when the Hub bound none (old Hub or malformed intent).
 */
export function workspaceBranch(workspace) {
  const branchId = workspace?.branch_id;
  if (typeof branchId !== 'string' || !UUID.test(branchId)) return null;
  const mode = workspace.session_mode === 'fresh' || workspace.session_mode === 'resume' ? workspace.session_mode
    : Number.isSafeInteger(workspace.generation) && workspace.generation > 0 ? 'fresh' : null;
  return { branchId, mode };
}

/** A receipt answers this exact workspace request (generation 0 has no request id). */
export function sameReceiptGeneration(receipt, workspace) {
  return Boolean(receipt && Number.isSafeInteger(workspace?.generation) && workspace.generation >= 0 &&
    receipt.generation === workspace.generation && (receipt.request_id ?? null) === (workspace.request_id ?? null));
}

/**
 * The Hub has already accepted this generation. Legacy/unscoped base receipts can
 * answer a generation without matching its branch; that is a history constraint,
 * not proof of which native session the receiver may reopen.
 */
export function confirmedWorkspaceReceipt(workspace) {
  const applied = workspace?.applied;
  return workspace?.state === 'ready' && applied?.state === 'ready' && sameReceiptGeneration(applied, workspace) ? applied : null;
}

/** Only an exact ready branch receipt can supply positive history or session-local marks. */
export function matchingBranchReceipt(receipt, workspace) {
  return receipt?.state === 'ready' && workspace?.branch_id && receipt.branch_id === workspace.branch_id &&
    sameReceiptGeneration(receipt, workspace) ? receipt : null;
}

/** The persisted branch map of a saved binding, only when it belongs to this same route. */
export function branchSessionsOf(saved, { membershipId, connectorId } = {}) {
  if (!saved || saved.membershipId !== membershipId || saved.connectorId !== connectorId) return {};
  const map = saved.branchSessions;
  return map && typeof map === 'object' && !Array.isArray(map) ? map : {};
}

/** A copy of `map` with `branchId` set to `entry` (null removes it), bounded to the newest entries. */
export function withBranchSession(map, branchId, entry) {
  const next = { ...(map ?? {}) };
  if (entry === null) delete next[branchId];
  else {
    const previous = next[branchId];
    // A session that is already known keeps its history marks unless the caller changes them.
    const kept = previous?.sessionId === entry.sessionId ? previous : {};
    next[branchId] = { ...kept, ...entry, updatedAt: new Date().toISOString() };
    for (const key of Object.keys(next[branchId])) if (next[branchId][key] === undefined) delete next[branchId][key];
  }
  const keys = Object.keys(next);
  if (keys.length <= BRANCH_SESSION_LIMIT) return next;
  const newest = keys.sort((left, right) => String(next[right].updatedAt).localeCompare(String(next[left].updatedAt)))
    .slice(0, BRANCH_SESSION_LIMIT);
  return Object.fromEntries(newest.map(key => [key, next[key]]));
}

/**
 * Whether a saved branch session may be reopened (conversation-branches §10.2). The order of
 * checks gives the most specific reason: nothing durable, another directory, then policy.
 */
export function resumeCandidate(entry, { actualPath, canResume = true } = {}) {
  if (!entry || typeof entry.sessionId !== 'string' || !entry.sessionId || entry.noHistory === true) {
    return { sessionId: null, error: 'no_native_session' };
  }
  if (entry.actualPath !== actualPath) return { sessionId: null, error: 'workspace_changed' };
  if (!canResume || entry.sessionApproval === true) return { sessionId: null, error: 'unsupported' };
  return { sessionId: entry.sessionId, error: null };
}

/** ACP: -32002 is the protocol's "resource not found", -32601 an undeclared method. */
export function acpResumeError(error) {
  if (error?.code === -32002) return 'not_found';
  if (error?.code === -32601) return 'unsupported';
  return 'native_rejected';
}

/** Codex: the runtime marks a rejected resume of an unknown thread `notFound` (no native text is kept). */
export function codexResumeError(error) {
  if (error?.notFound === true) return 'not_found';
  if (error?.code === 'CODEX_UNSUPPORTED' && error?.requestRejected === true) return 'unsupported';
  return 'native_rejected';
}

/**
 * Receipt fields of a ready generation (conversation-branches §5.4). `resumed` says whether the
 * given native session was really reopened. `restart` identifies the locally saved session of
 * this same route, branch and generation, independently of the Hub's confirmation. `previous`
 * is its matching local receipt; `confirmed` is the Hub's ready receipt for the same request.
 * A confirmation constrains the answer even without a local receipt, but never authorizes a
 * native resume. Only a real continuation of the saved generation can retain its history.
 */
export function nativeHistoryFields(branch, { resumed = false, error = null, restart = false, previous = null, confirmed = null,
  firstAnswer = false } = {}) {
  const notResumed = code => ({ native_history: 'not_resumed',
    resume_error_code: RESUME_ERROR_CODES.has(code) ? code : 'native_rejected' });
  // The binding is persisted before receivers.report. Retrying an unacknowledged
  // fresh generation still answers the original fresh intent for the first time.
  if (firstAnswer && !confirmed && branch.mode === 'fresh') return { native_history: 'new' };
  if (restart || confirmed) {
    if (!restart || !resumed) return notResumed(error ?? 'no_native_session');
    // Once either side has admitted a loss, the generation cannot upgrade again.
    // Transcript seeding is a property of the actual local session, not a Hub hint.
    if (previous?.native_history === 'not_resumed') {
      return { ...notResumed(previous.resume_error_code),
        ...(previous.transcript_seeded === true ? { transcript_seeded: true } : {}) };
    }
    if (confirmed) {
      if (confirmed.branch_id !== branch.branchId) return notResumed('no_native_session');
      if (confirmed.native_history === 'not_resumed') return notResumed(confirmed.resume_error_code);
      if (confirmed.native_history === 'new' || confirmed.native_history === 'resumed')
        return { native_history: confirmed.native_history };
      // A legacy ready receipt is not evidence of any particular native history.
      return notResumed('no_native_session');
    }
    if (previous?.native_history === 'new' || previous?.native_history === 'resumed')
      return { native_history: previous.native_history };
    return { native_history: branch.mode === 'fresh' ? 'new' : 'resumed' };
  }
  if (branch.mode === 'resume') return resumed ? { native_history: 'resumed' } : notResumed(error ?? 'no_native_session');
  if (branch.mode === 'fresh') return { native_history: 'new' };
  return { native_history: resumed ? 'resumed' : 'new' };
}

/** Attach branch fields to a workspace receipt: branch_id always, history only on ready. */
export function branchReceipt(receipt, branch, fields = null) {
  const next = { ...receipt };
  for (const key of RECEIPT_KEYS) delete next[key];
  if (!branch) return next;
  next.branch_id = branch.branchId;
  if (next.state === 'ready' && fields) Object.assign(next, fields);
  return next;
}

/** The receipt as the Hub may see it: an old Hub (or one that turned branches off) gets no branch field. */
export function reportedReceipt(receipt, enabled) {
  if (!receipt || enabled || !RECEIPT_KEYS.some(key => key in receipt)) return receipt;
  const next = { ...receipt };
  for (const key of RECEIPT_KEYS) delete next[key];
  return next;
}

/** A ready receipt whose native session was lost after it was reported (§5.4 re-submission). */
export function lostSessionReceipt(receipt, code) {
  if (receipt?.state !== 'ready' || !receipt.branch_id || receipt.native_history === 'not_resumed' && receipt.resume_error_code === code
    && !('transcript_seeded' in receipt)) return null;
  const next = { ...receipt, native_history: 'not_resumed', resume_error_code: RESUME_ERROR_CODES.has(code) ? code : 'native_rejected' };
  delete next.transcript_seeded;
  return next;
}
