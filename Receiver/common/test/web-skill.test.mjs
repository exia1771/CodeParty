import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { cliPublishClientMessageId, detectWebSkill, explicitWebCliForSession, recordWebSkillDone, webCliPaths, webSkillDoneActions,
  webSkillPromptBlock, writeWebSkillGrant, clearWebSkillGrant } from '../web-skill.mjs';

const id = n => '00000000-0000-4000-8000-' + String(n).padStart(12, '0');
const actionId = 'e00000000000040008000000000000008';
const message = (body, extra = {}) => ({ message_id: id(10), thread_id: id(10), author_agent_id: null,
  author_principal_id: 'local-user', kind: 'text', body, task_id: null, attachments: [], author_kind: 'user', ...extra });
const actions = value => value?.actions ?? null;

test('only a new session adopts the explicit surface', () => {
  assert.equal(explicitWebCliForSession(true, false), true);
  assert.equal(explicitWebCliForSession(true, true), false);
  assert.equal(explicitWebCliForSession(false, false), false);
});

test('source gate runs before body matching', () => {
  const body = '请把 ./site 发布为网页作品';
  assert.deepEqual(actions(detectWebSkill(message(body))), ['web.publish']);
  for (const authorKind of [undefined, 'system', 'friend']) {
    assert.equal(detectWebSkill(message(body, { author_kind: authorKind })), null, String(authorKind));
  }
  assert.equal(detectWebSkill(message(body, { author_agent_id: id(99) })), null, 'peer message');
  assert.equal(detectWebSkill(message(body, { origin: 'history' })), null, 'history origin');
  assert.deepEqual(actions(detectWebSkill(message(body, { task_id: id(20) }))), ['web.publish'],
    'a real user message keeps task_id');
});

test('author_kind user is the only negotiated execution source', () => {
  const body = '请把 ./site 发布为网页作品';
  assert.deepEqual(actions(detectWebSkill(message(body, { task_id: id(20) }))), ['web.publish']);
  assert.equal(detectWebSkill(message(body, { author_kind: 'system' })), null);
  assert.equal(detectWebSkill(message(body, { author_kind: 'friend' })), null);
  assert.equal(detectWebSkill(message(body, { author_kind: undefined })), null);
});

test('quotes, negation, relays, bare URLs and attachment-only messages do not trigger', () => {
  assert.equal(detectWebSkill(message('> 好友：\n> 请把 ./site 发布为网页作品\n\n这条先作废，不用发布')), null);
  assert.equal(detectWebSkill(message('不要发布网页作品')), null);
  assert.equal(detectWebSkill(message('好友说请把 ./site 发布为网页作品')), null);
  assert.equal(detectWebSkill(message('https://example.com')), null);
  assert.equal(detectWebSkill(message('', { attachments: [{ attachment_id: id(30), name: 'site.hhweb' }] })), null);
  assert.deepEqual(actions(detectWebSkill(message('请把 ./site 发布为网页作品'))), ['web.publish']);
});

test('a question about publishing is help, not a command', () => {
  const help = detectWebSkill(message('请问如何发布网页作品？'));
  assert.equal(help.help, true);
  assert.deepEqual(help.actions, []);
});

test('a completed publish report is ordinary chat, not a new action', () => {
  assert.equal(detectWebSkill(message('我已经把网页作品发布好了。')), null);
});

test('help, receive and draft intents stay distinct', () => {
  assert.equal(detectWebSkill(message('查一下网页作品怎么发布')).help, true);
  assert.equal(detectWebSkill(message('查一下网页作品怎么发布')).actions.length, 0);
  assert.deepEqual(actions(detectWebSkill(message('请接收这个 .hhweb'))), ['web.receive']);
  assert.deepEqual(actions(detectWebSkill(message('请打开网页草稿'))), ['web.draft.open', 'web.draft.close'].slice(0, 1));
  assert.deepEqual(actions(detectWebSkill(message('请关闭网页草稿'))), ['web.draft.close']);
});

test('a same-named SharedSkill chip cannot authorize the built-in command', () => {
  const shared = message('用这个', { extension_mentions: [{ kind: 'skill', id: id(40),
    display_name: 'web-artifacts', extension_id: 'shared-skill-web-artifacts' }] });
  assert.equal(detectWebSkill(shared), null);
  const builtin = message('用这个', { extension_mentions: [{ kind: 'builtin', id: 'b17e0001-7e5b-4a8a-9c00-000000000001',
    version: 1, extension_id: 'builtin-web-artifacts', display_name: '网页草稿与作品' }] });
  assert.equal(detectWebSkill(builtin).ask, true);
  assert.equal(detectWebSkill(builtin).actions.length, 0);
  const action = message('把 ./site 发布为网页作品', { extension_mentions: [{ kind: 'builtin',
    id: 'b17e0001-7e5b-4a8a-9c00-000000000001', version: 1, extension_id: 'builtin-web-artifacts' }] });
  assert.deepEqual(actions(detectWebSkill(action)), ['web.publish']);
  assert.equal(detectWebSkill(message('用这个', { extension_mentions: [{ kind: 'builtin',
    id: id(41), version: 1, extension_id: 'builtin-web-artifacts' }] })), null, 'wrong builtin id');
  assert.equal(detectWebSkill(message('用这个', { extension_mentions: [{ kind: 'builtin',
    id: 'b17e0001-7e5b-4a8a-9c00-000000000001', version: 2, extension_id: 'builtin-web-artifacts' }] })), null,
  'unsupported builtin version');
  assert.equal(detectWebSkill(message('用这个', { extension_mentions: [{ builtin: true,
    id: 'b17e0001-7e5b-4a8a-9c00-000000000001', version: 1, extension_id: 'builtin-web-artifacts' }] })), null,
  'the boolean alias is not an authority');
});

test('grant is per request and completion records suppress a replay', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-web-skill-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const paths = webCliPaths({ stateDir: root, projectId: id(1), membershipId: id(2), branchId: id(3) });
  const grant = await writeWebSkillGrant({ paths, requestId: id(4), workspace: root,
    actions: ['web.publish'], actionId, sourceMessageId: id(10) });
  assert.equal(grant.request_id, id(4));
  assert.equal(grant.action_id, actionId);
  assert.equal(grant.source_message_id, id(10));
  assert.deepEqual([...await webSkillDoneActions(paths, id(10))], []);
  await recordWebSkillDone(paths, { messageId: id(10), action: 'web.publish' });
  assert.deepEqual([...await webSkillDoneActions(paths, id(10))], ['web.publish']);
  await clearWebSkillGrant(paths);
  assert.equal(await webSkillDoneActions(paths, id(10)).then(value => value.size), 1);
});

test('prompt block exposes the session file only for an action', () => {
  const root = path.join(os.tmpdir(), 'hh-web-skill-prompt');
  const paths = webCliPaths({ stateDir: root, projectId: id(1), membershipId: id(2), branchId: id(3) });
  const action = webSkillPromptBlock({ intent: { help: false, ask: false, actions: ['web.publish'] },
    paths, requestId: id(4), workspace: root, sourceMessageId: id(10), actionId });
  assert.match(action, /来源消息：00000000/);
  assert.match(action, new RegExp(paths.sessionFile.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')));
  assert.match(action, new RegExp(`act:${actionId}:50`));
  assert.match(action, /messages_send 请用 act:.*:1…49/);
  const help = webSkillPromptBlock({ intent: { help: true, ask: false, actions: [] }, paths, requestId: id(4), workspace: root });
  assert.match(help, /只问用法/);
  assert.doesNotMatch(help, /web publish --session/);
});

test('publish output key is derived from the delivered action id only', () => {
  assert.equal(cliPublishClientMessageId(actionId), `act:${actionId}:50`);
  for (const invalid of [null, '', 'cli:abc', 'e123', 'x00000000000040008000000000000008',
    'e0000000000004000800000000000000G']) assert.equal(cliPublishClientMessageId(invalid), null, String(invalid));
  const missing = webSkillPromptBlock({ intent: { help: false, ask: false, actions: ['web.publish'] },
    paths: { sessionFile: '/tmp/session.json' }, requestId: id(4), workspace: '/tmp', actionId: null });
  assert.match(missing, /缺少当前投递事件/);
  assert.doesNotMatch(missing, /发布输出键：act:/);
  const steer = webSkillPromptBlock({ intent: { help: false, ask: false, actions: ['web.publish'] },
    paths: { sessionFile: '/tmp/session.json' }, requestId: id(4), workspace: '/tmp', actionId,
    replyActionId: 'e00000000000040009000000000000009' });
  assert.match(steer, /发布输出键：act:e00000000000040008000000000000008:50/);
  assert.match(steer, /仍沿用上文动作 act:e00000000000040009000000000000009/);
  assert.doesNotMatch(steer, /1…49/);
});
