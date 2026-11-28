import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, mkdir, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { msg, runWithLang } from '../../common/locale.mjs';
import { fakeSdk, result } from './fake-sdk.mjs';

const tick = () => new Promise(resolve => setImmediate(resolve));

/** Runs one turn whose native side asks canUseTool for each request; answers come from `decide`. */
async function ask(requests, decide = () => 'accept', { before = null } = {}) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'claude-approval-'));
  const workspace = path.join(root, 'ws');
  const answers = [];
  const sdk = fakeSdk({ onInput: async q => {
    for (const [name, input, options = {}] of requests(workspace)) answers.push(await q.options.canUseTool(name, input, { toolUseID: `t${answers.length}`, ...options }));
    q.emit(result());
  } });
  const runtime = new NativeRuntime({ home: path.join(root, 'home'), workspace, token: 'hub-secret-token', hubUrl: 'http://127.0.0.1:5617/', log: () => {}, sdk });
  await runtime.start();
  const id = await runtime.open();
  await mkdir(path.join(workspace, 'src'), { recursive: true });
  await before?.(workspace);
  const seen = [];
  runtime.on('approval', approval => { seen.push(approval); const answer = decide(approval, workspace); if (answer) approval.respond(answer); });
  await runtime.prompt(id, 'go');
  return { seen, answers, workspace };
}

test('Edit and new-file Write get a file_change card with the whole change; overwrites, notebooks and secrets are refused', async () => {
  process.env.PROBE_API_KEY = 'sk-probe-secret-value-123';
  try {
    const { seen, answers, workspace } = await ask(ws => [
      ['Edit', { file_path: path.join(ws, 'src/app.ts'), old_string: 'const port = 3000;\n', new_string: 'const port = Number(process.env.PORT\n  ?? 3000);\n' }],
      ['Edit', { file_path: '/etc/hosts', old_string: 'a', new_string: 'b', replace_all: true }],
      ['Write', { file_path: path.join(ws, 'src/new.ts'), content: 'export {};\n' }],
      ['Write', { file_path: path.join(ws, 'src/old.ts'), content: 'replaced' }],
      ['Edit', { file_path: path.join(ws, 'src/env.ts'), old_string: 'x', new_string: 'const key = "sk-probe-secret-value-123";' }],
      ['Edit', { file_path: path.join(ws, 'src/big.ts'), old_string: 'x', new_string: 'y'.repeat(4100) }],
    ], approval => (approval.review ? 'accept' : approval.respond('accept') === false && 'decline'), { before: ws => writeFile(path.join(ws, 'src/old.ts'), 'old') });
    const cards = seen.map(approval => [approval.kind, approval.review?.summary ?? null, approval.review?.scope ?? null,
      approval.review?.parametersSummary ?? null, approval.reviewUnavailable ?? null, approval.decisions.includes('acceptForSession')]);
    assert.deepEqual(cards, [
      ['file_change', msg(`编辑 ${path.join('src', 'app.ts')}（-1 +2 行）`, `Edit ${path.join('src', 'app.ts')} (-1 +2 lines)`), path.join(workspace, 'src/app.ts'), '-const port = 3000;\n+const port = Number(process.env.PORT\n+  ?? 3000);', null, false],
      ['file_change', msg('编辑 /etc/hosts（-1 +1 行，全部匹配处都替换）', 'Edit /etc/hosts (-1 +1 lines, replace all)'), msg('/etc/hosts（工作目录外）', '/etc/hosts (outside workspace)'), '-a\n+b', null, false],
      ['file_change', msg(`新建 ${path.join('src', 'new.ts')}（+1 行）`, `Create ${path.join('src', 'new.ts')} (+1 lines)`), path.join(workspace, 'src/new.ts'), '+export {};', null, false],
      ['file_change', null, null, null, 'file_overwrite', false],
      ['file_change', null, null, null, 'inline_credentials', false],
      ['file_change', null, null, null, 'diff_too_long', false],
    ]);
    assert.match(seen[0].review.fingerprint, /^[a-f0-9]{64}$/);
    assert.ok(!JSON.stringify(seen.map(item => item.review)).includes('sk-probe'));
    assert.deepEqual(answers.map(answer => answer.behavior), ['allow', 'allow', 'allow', 'deny', 'deny', 'deny'],
      'an accept for a request without a reviewed projection is refused by the runtime itself');
  } finally { delete process.env.PROBE_API_KEY; }
});

test('an explicit native ask rule requires a one-time decision and keeps its text private', async () => {
  const { seen, answers } = await ask(() => [
    ['Bash', { command: 'npm test' }, { matchedAskRule: {
      source: 'userSettings', toolName: 'Bash', ruleContent: 'PRIVATE_ASK_RULE_NOT_FOR_HUB',
    } }],
  ], approval => {
    assert.equal(approval.forcePrompt, true);
    assert.equal(approval.decisions.includes('acceptForSession'), false);
    assert.equal(approval.respond('acceptForSession'), false, 'a cached native rule cannot override the explicit ask');
    return 'accept';
  });
  assert.equal(answers[0].behavior, 'allow');
  assert.equal(answers[0].updatedPermissions, undefined);
  assert.equal(seen[0].review.sessionRule, undefined);
  assert.equal(JSON.stringify(seen).includes('PRIVATE_ASK_RULE_NOT_FOR_HUB'), false);
});

test('a file that appears after a new-file approval is not overwritten under it', async () => {
  const { answers } = await ask(ws => [['Write', { file_path: path.join(ws, 'src/race.ts'), content: 'new' }]], (approval, ws) => {
    writeFile(path.join(ws, 'src/race.ts'), 'someone else').then(() => approval.respond('accept'));
    return null;
  });
  assert.equal(answers[0].behavior, 'deny');
  assert.match(answers[0].message, /不会覆盖/);
});

test('session scope: an exact Bash rule held by this Claude process, offered only where it is no broader than the request', async () => {
  const { seen, answers } = await ask(() => [
    ['Bash', { command: 'npm test' }],
    ['Bash', { command: 'ls *.md' }],
    ['Bash', { command: 'echo a\necho b' }],
    ['Bash', { command: 'git status' }, { suppressAlwaysAllowRule: true }],
    ['Bash', { command: `echo ${'x'.repeat(900)}` }],
    ['Bash', { command: 'sleep 4 && touch done' }],
    ['Bash', { command: 'git log | head' }],
    ['Bash', { command: 'echo $(id) > out' }],
  ], approval => (approval.decisions.includes('acceptForSession') ? 'acceptForSession' : 'accept'));
  assert.deepEqual(seen.map(approval => approval.decisions.includes('acceptForSession')), [true, false, false, false, false, false, false, false]);
  assert.equal(seen[0].review.sessionScope, msg(
    '本会话内再次运行完全相同的命令 Bash(npm test) 时不再询问；它出现在复合命令（&&、;）里时，其余部分照常审批。这条规则不区分工作目录；命令有任何不同、新开会话或接收端重启都会重新询问。',
    'Skip future prompts in this session only for the exact command Bash(npm test); inside compound commands (&&, ;), other parts still ask. Applies regardless of working directory; any command change, new session, or receiver restart will prompt again.',
  ));
  assert.deepEqual(answers[0], { behavior: 'allow', updatedInput: { command: 'npm test' }, decisionClassification: 'user_temporary',
    updatedPermissions: [{ type: 'addRules', rules: [{ toolName: 'Bash', ruleContent: 'npm test' }], behavior: 'allow', destination: 'session' }] });
  assert.deepEqual(answers[1], { behavior: 'allow', updatedInput: { command: 'ls *.md' } }, 'a one-time answer carries no rule');
  await tick();
});
