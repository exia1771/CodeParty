import { test } from 'node:test';
import assert from 'node:assert/strict';
import { acpResumeError, BRANCH_SESSION_LIMIT, branchesEnabled, branchReceipt, branchSessionsOf, codexResumeError,
  confirmedWorkspaceReceipt, lostSessionReceipt, matchingBranchReceipt, nativeHistoryFields, reportedReceipt, resumeCandidate,
  sameReceiptGeneration, withBranchSession, workspaceBranch } from '../branch-sessions.mjs';

const A = '00000000-0000-4000-8000-00000000000a';
const B = '00000000-0000-4000-8000-00000000000b';
const ready = { generation: 2, request_id: 'r', state: 'ready', actual_path: '/w' };

test('branches need both Hub switches and a well-formed bound branch', () => {
  assert.equal(branchesEnabled({ conversation_branches: true }), false);
  assert.equal(branchesEnabled({ conversation_branches: true, receiver_workspaces: true }), true);
  assert.equal(workspaceBranch({ generation: 3 }), null);
  assert.equal(workspaceBranch({ generation: 3, branch_id: 'not-a-uuid', session_mode: 'resume' }), null);
  assert.deepEqual(workspaceBranch({ generation: 0, branch_id: A, session_mode: null }), { branchId: A, mode: null });
  assert.deepEqual(workspaceBranch({ generation: 4, branch_id: A, session_mode: 'resume' }), { branchId: A, mode: 'resume' });
  // A requested generation without a mode never resumes.
  assert.deepEqual(workspaceBranch({ generation: 4, branch_id: A }), { branchId: A, mode: 'fresh' });
});

test('the branch map is per route, bounded and keeps history marks of the same session', () => {
  const route = { membershipId: 'm', connectorId: 'c' };
  assert.deepEqual(branchSessionsOf({ ...route, branchSessions: { [A]: { sessionId: 's' } } }, { membershipId: 'other', connectorId: 'c' }), {});
  let map = withBranchSession({}, A, { sessionId: 's1', actualPath: '/w', noHistory: true });
  map = withBranchSession(map, A, { sessionId: 's1', actualPath: '/w', sessionApproval: true });
  assert.equal(map[A].noHistory, true);
  assert.equal(map[A].sessionApproval, true);
  map = withBranchSession(map, A, { sessionId: 's2', actualPath: '/w' });
  assert.equal(map[A].noHistory, undefined);
  assert.equal(withBranchSession(map, A, null)[A], undefined);
  let large = {};
  for (let index = 0; index <= BRANCH_SESSION_LIMIT; index++) {
    large[`b${index}`] = { sessionId: `s${index}`, updatedAt: new Date(Date.UTC(2026, 0, 1, 0, 0, index)).toISOString() };
  }
  large = withBranchSession(large, B, { sessionId: 'newest', actualPath: '/w' });
  assert.equal(Object.keys(large).length, BRANCH_SESSION_LIMIT);
  assert.equal(large[B].sessionId, 'newest');
  assert.equal(large.b0, undefined);
});

test('resume candidates report the most specific reason and never guess', () => {
  assert.deepEqual(resumeCandidate(undefined, { actualPath: '/w' }), { sessionId: null, error: 'no_native_session' });
  assert.equal(resumeCandidate({ sessionId: 's', actualPath: '/w', noHistory: true }, { actualPath: '/w' }).error, 'no_native_session');
  assert.equal(resumeCandidate({ sessionId: 's', actualPath: '/old' }, { actualPath: '/w' }).error, 'workspace_changed');
  assert.equal(resumeCandidate({ sessionId: 's', actualPath: '/w', sessionApproval: true }, { actualPath: '/w' }).error, 'unsupported');
  assert.equal(resumeCandidate({ sessionId: 's', actualPath: '/w' }, { actualPath: '/w', canResume: false }).error, 'unsupported');
  assert.deepEqual(resumeCandidate({ sessionId: 's', actualPath: '/w' }, { actualPath: '/w' }), { sessionId: 's', error: null });
  assert.equal(acpResumeError({ code: -32002 }), 'not_found');
  assert.equal(acpResumeError({ code: -32601 }), 'unsupported');
  assert.equal(acpResumeError({ code: 'TIMEOUT' }), 'native_rejected');
  assert.equal(codexResumeError({ code: 'CODEX_REQUEST_FAILED', notFound: true }), 'not_found');
  assert.equal(codexResumeError({ code: 'CODEX_UNSUPPORTED', requestRejected: true }), 'unsupported');
  assert.equal(codexResumeError({ code: 'CODEX_REQUEST_FAILED', requestRejected: true }), 'native_rejected');
});

test('receipt history follows the intent: fresh is new, resume is resumed or not_resumed with a code', () => {
  const fresh = { branchId: A, mode: 'fresh' }, resume = { branchId: A, mode: 'resume' }, initial = { branchId: A, mode: null };
  assert.deepEqual(nativeHistoryFields(fresh, { resumed: false }), { native_history: 'new' });
  assert.deepEqual(nativeHistoryFields(resume, { resumed: true }), { native_history: 'resumed' });
  assert.deepEqual(nativeHistoryFields(resume, { resumed: false, error: 'not_found' }), { native_history: 'not_resumed', resume_error_code: 'not_found' });
  assert.deepEqual(nativeHistoryFields(resume, { resumed: false }), { native_history: 'not_resumed', resume_error_code: 'no_native_session' });
  assert.deepEqual(nativeHistoryFields(initial, { resumed: true }), { native_history: 'resumed' });
  assert.deepEqual(nativeHistoryFields(initial, {}), { native_history: 'new' });
  // A restart keeps the earlier answer only when the same session came back.
  assert.deepEqual(nativeHistoryFields(resume, { restart: true, resumed: true,
    previous: { native_history: 'not_resumed', resume_error_code: 'not_found' } }), { native_history: 'not_resumed', resume_error_code: 'not_found' });
  assert.deepEqual(nativeHistoryFields(fresh, { restart: true, resumed: false, error: 'native_rejected' }),
    { native_history: 'not_resumed', resume_error_code: 'native_rejected' });
  // A local binding written before an accepted fresh report is not itself a
  // confirmation. The actual first answer still has to acknowledge fresh/new.
  assert.deepEqual(nativeHistoryFields(fresh, { restart: true, resumed: false, error: 'not_found', firstAnswer: true }),
    { native_history: 'new' });
  const failed = branchReceipt({ ...ready, state: 'failed', error_code: 'busy' }, resume, { native_history: 'resumed' });
  assert.equal(failed.branch_id, A);
  assert.equal('native_history' in failed, false);
});

test('a Hub confirmation answers only the exact ready generation and request, independently of branch history evidence', () => {
  const applied = { ...ready, branch_id: A, native_history: 'new' };
  const workspace = { ...ready, branch_id: A, session_mode: 'fresh', applied };
  assert.equal(confirmedWorkspaceReceipt(workspace), applied);
  assert.equal(matchingBranchReceipt(applied, workspace), applied);
  for (const stale of [
    { ...applied, generation: 1 }, { ...applied, request_id: 'another-request' },
    { ...applied, request_id: null }, { ...applied, state: 'failed' },
  ]) {
    assert.equal(confirmedWorkspaceReceipt({ ...workspace, applied: stale }), null);
    assert.equal(matchingBranchReceipt(stale, workspace), null);
  }
  assert.equal(confirmedWorkspaceReceipt({ ...workspace, state: 'pending' }), null);
  assert.equal(confirmedWorkspaceReceipt({ ...workspace, state: 'failed' }), null);
  assert.equal(confirmedWorkspaceReceipt({ ...workspace, applied: null }), null);
  for (const foreign of [{ ...applied, branch_id: B }, { ...ready }]) {
    // The unscoped base Hub may have answered with another branch or no branch fields.
    assert.equal(confirmedWorkspaceReceipt({ ...workspace, applied: foreign }), foreign);
    assert.equal(matchingBranchReceipt(foreign, workspace), null);
  }
  assert.equal(sameReceiptGeneration({ generation: 0, request_id: null }, { generation: 0 }), true);
  assert.equal(sameReceiptGeneration({ generation: 0 }, { generation: 1, request_id: 'r' }), false);
});

test('same-generation confirmation constrains local history without granting native session continuation', () => {
  const fresh = { branchId: A, mode: 'fresh' }, resume = { branchId: A, mode: 'resume' };
  const hubNew = { ...ready, branch_id: A, native_history: 'new' };
  const hubResumed = { ...ready, branch_id: A, native_history: 'resumed' };
  const hubLost = { ...ready, branch_id: A, native_history: 'not_resumed', resume_error_code: 'not_found', transcript_seeded: true };
  const localLost = { ...ready, branch_id: A, native_history: 'not_resumed', resume_error_code: 'unsupported', transcript_seeded: true };
  // Resuming the saved session of this generation retains the authoritative answer,
  // even with no local receipt or a lagging, more optimistic receipt.
  for (const previous of [null, hubNew, hubResumed]) {
    assert.deepEqual(nativeHistoryFields(fresh, { restart: true, resumed: true, previous, confirmed: hubLost }),
      { native_history: 'not_resumed', resume_error_code: 'not_found' }); // Hub seeding is not local proof.
  }
  assert.deepEqual(nativeHistoryFields(fresh, { restart: true, resumed: true, previous: hubResumed, confirmed: hubNew }),
    { native_history: 'new' });
  assert.deepEqual(nativeHistoryFields(resume, { restart: true, resumed: true, confirmed: hubResumed }),
    { native_history: 'resumed' });
  // A previously admitted loss is sticky; its seeding is kept only on the actual same session.
  assert.deepEqual(nativeHistoryFields(fresh, { restart: true, resumed: true, previous: localLost, confirmed: hubNew }),
    { native_history: 'not_resumed', resume_error_code: 'unsupported', transcript_seeded: true });
  assert.deepEqual(nativeHistoryFields(fresh, { restart: true, resumed: false, error: 'workspace_changed', previous: localLost, confirmed: hubLost }),
    { native_history: 'not_resumed', resume_error_code: 'workspace_changed' });
  assert.deepEqual(nativeHistoryFields(fresh, { restart: true, resumed: false, error: 'not_found', firstAnswer: true, confirmed: hubNew }),
    { native_history: 'not_resumed', resume_error_code: 'not_found' });
  for (const confirmed of [hubNew, hubResumed, hubLost]) {
    assert.deepEqual(nativeHistoryFields(fresh, { confirmed }), { native_history: 'not_resumed', resume_error_code: 'no_native_session' });
    assert.deepEqual(nativeHistoryFields(resume, { resumed: true, confirmed }),
      { native_history: 'not_resumed', resume_error_code: 'no_native_session' }, 'a prior branch session is not this confirmed generation');
  }
  for (const confirmed of [{ ...hubNew, branch_id: B }, { ...ready }, { ...ready, branch_id: A }]) {
    assert.deepEqual(nativeHistoryFields(fresh, { restart: true, resumed: true, previous: hubNew, confirmed }),
      { native_history: 'not_resumed', resume_error_code: 'no_native_session' });
  }
  // Cross-request/generation receipts cannot change the initial intent's semantics.
  for (const applied of [{ ...hubLost, request_id: 'old-request' }, { ...hubLost, generation: 1 }]) {
    const workspace = { ...ready, branch_id: A, applied };
    assert.deepEqual(nativeHistoryFields(fresh, { previous: matchingBranchReceipt(applied, workspace), confirmed: confirmedWorkspaceReceipt(workspace) }),
      { native_history: 'new' });
    assert.deepEqual(nativeHistoryFields(resume, { resumed: true, confirmed: confirmedWorkspaceReceipt(workspace) }),
      { native_history: 'resumed' });
  }
});

test('an old Hub never receives branch fields and a lost session re-submits not_resumed', () => {
  const receipt = branchReceipt(ready, { branchId: A, mode: 'fresh' }, { native_history: 'new' });
  assert.deepEqual(reportedReceipt(receipt, false), ready);
  assert.equal(reportedReceipt(receipt, true), receipt);
  const lost = lostSessionReceipt(receipt, 'not_found');
  assert.equal(lost.native_history, 'not_resumed');
  assert.equal(lost.resume_error_code, 'not_found');
  assert.equal(lost.generation, 2);
  assert.equal(lostSessionReceipt(lost, 'not_found'), null);
  assert.deepEqual(lostSessionReceipt({ ...lost, transcript_seeded: true }, 'not_found'), lost,
    'replacing a session clears its seeding mark even if its history loss reason is unchanged');
  assert.equal(lostSessionReceipt(ready, 'not_found'), null);
});
