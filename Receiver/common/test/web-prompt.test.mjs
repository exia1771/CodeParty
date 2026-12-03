import assert from 'node:assert/strict';
import test from 'node:test';
import { directedMessagePrompt } from '../prompts.mjs';

const id = n => '00000000-0000-4000-8000-' + String(n).padStart(12, '0');
const project = { project_id: id(1), name: 'Synthetic', conversation_kind: 'group', user_call_name: 'Tester' };
const binding = { membershipId: id(2), project };
const message = { message_id: id(10), thread_id: id(10), author_name: 'Tester', author_agent_id: null,
  created_at: '2026-12-03T00:00:00Z', body: 'Synthetic hello.', attachments: [] };
const entries = { delegation_retired: true, receiver_work: true, interaction_markdown: true };
const render = (toolHelp, explicitWebCli) => directedMessagePrompt({ binding, project, message, eventId: 'synthetic', persona: null,
  entries, harnessKind: 'deepseek', toolHelp, explicitWebCli });

test('explicit mode removes web from the tool_help guidance', () => {
  assert.match(render(true, false), /web\/browser/);
  const explicit = render(true, true);
  assert.doesNotMatch(explicit, /web\/browser/);
  assert.match(explicit, /browser\/decision/);
});

test('explicit mode replaces the old WEB_RULES names', () => {
  const legacy = render(false, false);
  assert.match(legacy, /web_draft_open/);
  assert.match(legacy, /web_artifact_publish/);
  const explicit = render(false, true);
  assert.doesNotMatch(explicit, /web_draft_open|web_artifact_publish|web_artifact_receive|web_draft_close/);
  assert.match(explicit, /显式 CLI/);
  assert.match(explicit, /普通聊天不查找、不加载、不调用/);
});
