import test from 'node:test';
import assert from 'node:assert/strict';
import { isolatedProposalDecision, taskConversationAllowed, taskProjectsQuery } from '../task-conversations.mjs';

const ids = Array.from({ length: 3 }, (_, n) => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`);
const entries = { task_conversations: true, receiver_workspaces: true };
const project = { project_id: ids[0], group_project_id: ids[1], root_task_id: ids[2], conversation_kind: 'task', repository: '/synthetic/task' };

test('task discovery requires opt-in and verified workspace support without altering old Hub queries', () => {
  for (const disabled of [undefined, {}, { task_conversations: true }, { receiver_workspaces: true }]) {
    assert.equal(taskProjectsQuery(disabled), undefined);
    assert.equal(taskConversationAllowed(project, disabled), false);
  }
  assert.deepEqual(taskProjectsQuery(entries), { include_task_conversations: true });
  assert.equal(taskConversationAllowed(project, entries), true);
  assert.equal(taskConversationAllowed({ conversation_kind: 'group' }, {}), true);
});

test('task discovery refuses archived, unavailable, malformed and unfixed contexts', () => {
  for (const patch of [{ task_archived_at: '2026-11-01T00:00:00Z' }, { task_directory_unavailable: true },
    { group_project_id: ids[0] }, { root_task_id: null }, { group_project_id: null }, { repository: '' }]) {
    assert.equal(taskConversationAllowed({ ...project, ...patch }, entries), false);
  }
  assert.equal(taskConversationAllowed(project, entries, null), false);
  assert.equal(taskConversationAllowed(project, entries, { requested_path: '/other' }), false);
  assert.equal(taskConversationAllowed(project, entries, { requested_path: project.repository }), true);
});

test('retired delegation excludes legacy task conversations even if an old capability is still present', () => {
  const retired = { ...entries, delegation_retired: true };
  assert.equal(taskProjectsQuery(retired), undefined);
  assert.equal(taskConversationAllowed(project, retired), false);
  assert.equal(taskConversationAllowed({ conversation_kind: 'group' }, retired), true);
});

test('confirmed isolated proposals are never executed on the parent group native session', () => {
  const group = { project_id: ids[1], conversation_kind: 'group' };
  const proposal = { state: 'confirmed', task_id: ids[2], conversation_project_id: ids[0] };
  assert.equal(isolatedProposalDecision(proposal, group, entries), true);
  assert.equal(isolatedProposalDecision(proposal, group, {}), false);
  assert.equal(isolatedProposalDecision({ ...proposal, state: 'declined' }, group, entries), false);
  assert.equal(isolatedProposalDecision({ ...proposal, conversation_project_id: null }, group, entries), false);
  assert.equal(isolatedProposalDecision({ ...proposal, conversation_project_id: group.project_id }, group, entries), false);
});
