import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm, unlink, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { Connector } from '../connector.mjs';
import { recordWebSkillDone, readWebSkillGrant, webCliPaths, writeWebSkillGrant } from '../web-skill.mjs';

const id = n => '00000000-0000-4000-8000-' + String(n).padStart(12, '0');
const actionId = 'e00000000000040008000000000000008';
const message = (body, extra = {}) => ({ message_id: id(10), thread_id: id(10), author_agent_id: null,
  author_principal_id: 'local-user', kind: 'text', body, task_id: null, attachments: [], author_kind: 'user', ...extra });

async function fixture(t) {
  const stateDir = await mkdtemp(path.join(os.tmpdir(), 'hh-web-skill-connector-'));
  const workspace = path.join(stateDir, 'work');
  t.after(() => rm(stateDir, { recursive: true, force: true }));
  const route = { binding: { project: { project_id: id(1) }, membershipId: id(2), workspace: { request_id: id(7) } },
    sourceEventId: id(8) };
  const fake = { store: { dir: stateDir }, explicitWebCli: true, branchId: () => id(6),
    nativeRoute: () => ({ cwd: workspace }),
    sessionUsesExplicitWebCli(route) {
      if (route.sessionExplicitWebCli !== undefined) return route.sessionExplicitWebCli === true;
      if (route.legacyToolSurface !== undefined) return route.legacyToolSurface !== true;
      return this.explicitWebCli === true;
    } };
  const paths = webCliPaths({ stateDir, workspace, projectId: id(1), membershipId: id(2), branchId: id(6) });
  await mkdir(paths.sessionDir, { recursive: true });
  await writeFile(paths.sessionFile, '{}');
  return { stateDir, workspace, route, fake, paths };
}

test('an explicit user message writes a grant and a short prompt block', async t => {
  const f = await fixture(t);
  const result = await Connector.prototype.prepareWebSkill.call(f.fake, f.route, message('请把 ./site 发布为网页作品'));
  assert.deepEqual(result.intent.actions, ['web.publish']);
  assert.match(result.promptBlock, /本轮显式网页作品能力/);
  assert.match(result.promptBlock, new RegExp(f.paths.sessionFile.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')));
  const grant = await readWebSkillGrant(f.paths);
  assert.equal(grant.request_id, id(7));
  assert.equal(grant.action_id, actionId);
  assert.equal(grant.source_message_id, id(10));
  assert.deepEqual(grant.actions, ['web.publish']);
  assert.match(result.promptBlock, new RegExp(`act:${actionId}:50`));
});

test('a publish without a delivered event keeps the message but writes no grant', async t => {
  const f = await fixture(t);
  f.route.sourceEventId = null;
  const steer = await Connector.prototype.prepareWebSkill.call(f.fake, f.route,
    message('请把 ./site 发布为网页作品'), { steer: true });
  assert.equal(steer.blocked, true);
  assert.match(steer.promptBlock, /缺少当前投递事件/);
  assert.equal(await readWebSkillGrant(f.paths), null);
});

test('Hub DTO author_kind user is sufficient; system, friend and missing are not', async t => {
  const f = await fixture(t);
  const body = '请把 ./site 发布为网页作品';
  for (const [label, extra, expected] of [
    ['user', { author_kind: 'user' }, true],
    ['system', { author_kind: 'system' }, false],
    ['friend', { author_kind: 'friend' }, false],
    ['missing', { author_kind: undefined }, false],
  ]) {
    const result = await Connector.prototype.prepareWebSkill.call(f.fake, f.route, message(body, extra));
    assert.equal(result.promptBlock.includes('用户明确要求'), expected, label);
    assert.equal(Boolean(await readWebSkillGrant(f.paths)), expected, `${label} grant`);
  }
});

test('the same task-session body with acceptance text is split only by author_kind', async t => {
  const f = await fixture(t);
  const body = '把 ./site 发布为网页作品\n\n请把 ./site 发布为网页作品。\n\n验收要求：\n- 生成 .hhweb 网页作品';
  const mention = { kind: 'builtin', id: 'b17e0001-7e5b-4a8a-9c00-000000000001', version: 1,
    definition_version: '36726da9a5b8d7ca0a5c8d6405d871a77597e351bc35e9854e1123f0353fe457',
    extension_id: 'builtin-web-artifacts', display_name: '网页草稿与作品' };
  for (const [kind, expected] of [['user', true], ['system', false], ['friend', false], [undefined, false]]) {
    const result = await Connector.prototype.prepareWebSkill.call(f.fake, f.route,
      message(body, { author_kind: kind, task_id: id(20), extension_mentions: [mention] }));
    assert.equal(result.intent?.actions?.includes('web.publish') ?? false, expected, String(kind));
    assert.equal(Boolean(await readWebSkillGrant(f.paths)), expected, `${kind} grant`);
  }
});

test('steer grant switches only after acceptance and preserves the original on rejection', async t => {
  const f = await fixture(t);
  const original = await writeWebSkillGrant({ paths: f.paths, requestId: id(7), workspace: f.workspace,
    actions: ['web.publish'], actionId, sourceMessageId: id(50) });
  assert.equal(original.source_message_id, id(50));
  const candidate = await Connector.prototype.prepareWebSkill.call(f.fake, f.route,
    message('请把 ./site 发布为网页作品'), { steer: true, writeGrant: false, mutateGrant: false });
  assert.equal((await readWebSkillGrant(f.paths)).source_message_id, id(50), 'prepare leaves the original grant');
  assert.equal(candidate.grant.sourceMessageId, id(10));
  await Connector.prototype.settleSteerWebSkill.call(f.fake, candidate, { accepted: false, valid: true });
  assert.equal((await readWebSkillGrant(f.paths)).source_message_id, id(50), 'rejection preserves the original');
  await Connector.prototype.settleSteerWebSkill.call(f.fake, candidate, { accepted: true, valid: false });
  assert.equal((await readWebSkillGrant(f.paths)).source_message_id, id(50), 'stale turn does not switch');
  await Connector.prototype.settleSteerWebSkill.call(f.fake, candidate, { accepted: true, valid: true });
  assert.equal((await readWebSkillGrant(f.paths)).source_message_id, id(10), 'acceptance switches to the new message');

  await writeWebSkillGrant({ paths: f.paths, requestId: id(7), workspace: f.workspace,
    actions: ['web.publish'], actionId, sourceMessageId: id(50) });
  const normal = await Connector.prototype.prepareWebSkill.call(f.fake, f.route, message('今天天气不错'),
    { steer: true, writeGrant: false, mutateGrant: false });
  assert.equal(normal.grant, null);
  await Connector.prototype.settleSteerWebSkill.call(f.fake, normal, { accepted: false, valid: true });
  assert.equal((await readWebSkillGrant(f.paths)).source_message_id, id(50), 'rejected normal preserves the original');
  await Connector.prototype.settleSteerWebSkill.call(f.fake, normal, { accepted: true, valid: true });
  assert.equal(await readWebSkillGrant(f.paths), null, 'accepted normal clears the turn grant');
});

test('a missing CLI endpoint falls back to ordinary delivery without a --session prompt', async t => {
  const f = await fixture(t);
  await unlink(f.paths.sessionFile);
  const result = await Connector.prototype.prepareWebSkill.call(f.fake, f.route, message('请把 ./site 发布为网页作品'));
  assert.equal(result.intent, null);
  assert.equal(result.promptBlock, '');
  assert.equal(await readWebSkillGrant(f.paths), null);
});

test('an old session mode never prepares the Skill', async t => {
  const f = await fixture(t);
  f.fake.explicitWebCli = false;
  const result = await Connector.prototype.prepareWebSkill.call(f.fake, f.route, message('请把 ./site 发布为网页作品'));
  assert.equal(result.intent, null);
  assert.equal(result.promptBlock, '');
  assert.equal(await readWebSkillGrant(f.paths), null);
});

test('a resumed legacy session keeps the 21-tool mode even when the connector requests explicit', async t => {
  const f = await fixture(t);
  f.route.legacyToolSurface = true;
  const result = await Connector.prototype.prepareWebSkill.call(f.fake, f.route, message('请把 ./site 发布为网页作品'));
  assert.equal(result.intent, null);
  assert.equal(result.promptBlock, '');
  assert.equal(await readWebSkillGrant(f.paths), null);
});

test('a usage question gets a read-only prompt but no execution grant', async t => {
  const f = await fixture(t);
  const result = await Connector.prototype.prepareWebSkill.call(f.fake, f.route, message('请问如何发布网页作品？'));
  assert.equal(result.intent.help, true);
  assert.match(result.promptBlock, /只问用法/);
  assert.doesNotMatch(result.promptBlock, /--session/);
  assert.equal(await readWebSkillGrant(f.paths), null);
});

test('a completed report has no skill prompt and no grant', async t => {
  const f = await fixture(t);
  const result = await Connector.prototype.prepareWebSkill.call(f.fake, f.route, message('我已经把网页作品发布好了。'));
  assert.equal(result.intent, null);
  assert.equal(result.promptBlock, '');
  assert.equal(await readWebSkillGrant(f.paths), null);
});

test('a normal message clears the previous grant and adds no prompt block', async t => {
  const f = await fixture(t);
  await Connector.prototype.prepareWebSkill.call(f.fake, f.route, message('请把 ./site 发布为网页作品'));
  const result = await Connector.prototype.prepareWebSkill.call(f.fake, f.route, message('今天天气不错'));
  assert.equal(result.intent, null);
  assert.equal(result.promptBlock, '');
  assert.equal(await readWebSkillGrant(f.paths), null);
});

test('a completed request replay is skipped without a new grant', async t => {
  const f = await fixture(t);
  await recordWebSkillDone(f.paths, { messageId: id(10), action: 'web.publish' });
  const result = await Connector.prototype.prepareWebSkill.call(f.fake, f.route, message('请把 ./site 发布为网页作品'));
  assert.equal(result.intent.completed, true);
  assert.equal(result.promptBlock, '');
  assert.equal(await readWebSkillGrant(f.paths), null);
});

test('an unsafe steer is blocked while a normal delivery keeps the message', async t => {
  const f = await fixture(t);
  f.route.binding.workspace.request_id = null;
  const steer = await Connector.prototype.prepareWebSkill.call(f.fake, f.route,
    message('请把 ./site 发布为网页作品'), { steer: true });
  assert.equal(steer.blocked, true);
  assert.equal(steer.promptBlock.includes('CLI 不可用'), true);
  assert.equal(await readWebSkillGrant(f.paths), null);
  const idle = await Connector.prototype.prepareWebSkill.call(f.fake, f.route,
    message('请把 ./site 发布为网页作品'), { steer: false });
  assert.equal(idle.blocked, false);
  assert.match(idle.promptBlock, /CLI 不可用/);
});
