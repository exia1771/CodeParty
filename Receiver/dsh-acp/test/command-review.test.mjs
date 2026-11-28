import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, mkdir, writeFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { currentLang } from '../../common/locale.mjs';
import { commandReview, knownDshInstallation } from '../src/command-review.mjs';

const context = { installationVersion: '0.2.1-rc.2', agentInfo: { name: 'deepseek-harness-acp', version: '0.0.1' }, cwd: '/fixed/work' };
const update = { sessionUpdate: 'tool_call', title: 'bash', kind: 'other', rawInput: { description: 'Fixed synthetic command', command: 'printf FIXED_STEP', workdir: '/fixed/work' } };
const review = patch => commandReview({ ...context, update: { ...update, ...patch } });

test('complete known command schema produces a command action with real directory and stable hash', () => {
  const action = review();
  assert.equal(action.tool, 'command');
  assert.equal(action.summary, 'bash: printf FIXED_STEP');
  assert.match(action.scope, /\/fixed\/work/);
  assert.equal(action.parameters_summary, null);
  assert.match(action.fingerprint, /^[a-f0-9]{64}$/);
  assert.equal(review().fingerprint, action.fingerprint);
  assert.notEqual(review({ rawInput: { ...update.rawInput, workdir: '/fixed/sub' } }).fingerprint, action.fingerprint);
  assert.notEqual(review({ rawInput: { ...update.rawInput, timeoutMs: 1000 } }).fingerprint, action.fingerprint);
});

test('known pwsh and explicit workspace-write show the exact mode and reason', () => {
  const action = review({ title: 'pwsh', rawInput: { ...update.rawInput, sandbox_permissions: 'workspace-write', justification: 'Write fixed generated output' } });
  assert.equal(action.tool, 'command');
  assert.match(action.summary, /^pwsh: /);
  assert.match(action.scope, /workspace-write/);
  assert.match(action.scope, /Write fixed generated output/);
});

test('a native cwd change cannot make an omitted or relative workdir reviewable', () => {
  for (const cwd of ['/fixed/work', '/changed/native/cwd']) for (const title of ['bash', 'pwsh']) {
    for (const workdir of [undefined, '.', 'sub', '../other'])
      assert.equal(commandReview({ ...context, cwd, update: { ...update, title, rawInput: { ...update.rawInput, workdir } } }), null);
    assert.match(commandReview({ ...context, cwd, update: { ...update, title } }).scope,
      currentLang() === 'zh-CN' ? /原生声明工作目录：\/fixed\/work/ : /declared working dir: \/fixed\/work/);
  }
});

for (const [name, patch] of Object.entries({
  missingCommand: { rawInput: { description: 'Fixed description' } },
  missingDescription: { rawInput: { command: 'printf FIXED' } },
  unknownTool: { title: 'shell' }, fakeExecuteKind: { kind: 'execute' },
  unknownArgument: { rawInput: { ...update.rawInput, permissions: {} } },
  background: { rawInput: { ...update.rawInput, run_in_background: true } },
  unlimited: { rawInput: { ...update.rawInput, sandbox_permissions: 'danger-full-access', justification: 'Fixed reason' } },
  unknownMode: { rawInput: { ...update.rawInput, sandbox_permissions: 'require_escalated', justification: 'Fixed reason' } },
  missingReason: { rawInput: { ...update.rawInput, sandbox_permissions: 'workspace-write' } },
  ambiguousReason: { rawInput: { ...update.rawInput, justification: 'Fixed reason' } },
  secret: { rawInput: { ...update.rawInput, command: 'printf API_KEY=FIXED_PRIVATE' } },
  secretDescription: { rawInput: { ...update.rawInput, description: 'Use password FIXED_PRIVATE' } },
  dynamicWorkdir: { rawInput: { ...update.rawInput, workdir: '$HOME' } },
  badTimeout: { rawInput: { ...update.rawInput, timeoutMs: -1 } },
  outputUpdate: { sessionUpdate: 'tool_call_update' },
})) test(`unknown or unsafe projection is not aggregatable: ${name}`, () => assert.equal(review(patch), null));

test('handshake version is distinct from CLI version and both are required', () => {
  assert.equal(commandReview({ ...context, installationVersion: null, update }), null);
  assert.equal(commandReview({ ...context, installationVersion: '0.2.2', update }), null);
  assert.equal(commandReview({ ...context, installationVersion: '0.2.2-rc.6', update }), null);
  assert.equal(commandReview({ ...context, agentInfo: { name: 'deepseek-harness-acp', version: '0.2.1-rc.2' }, update }), null);
  assert.equal(commandReview({ ...context, agentInfo: { name: 'synthetic', version: '0.0.1' }, update }), null);
});

test('known token and key literal values never enter a projected command or scope', () => {
  for (const value of ['FIXED_OPAQUE_TOKEN', 'FIXED_OPAQUE_MODEL_VALUE']) {
    for (const field of ['command', 'description', 'workdir', 'justification']) {
      const rawInput = { ...update.rawInput, [field]: field === 'command' ? `printf '${value}'` : value };
      assert.equal(commandReview({ ...context, update: { ...update, rawInput }, secrets: [value] }), null);
    }
    assert.equal(commandReview({ ...context, update, cwd: '/fixed/' + value, secrets: [value] }), null);
  }
});

test('known installation metadata is read only at the real executable package boundary', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'dsh-command-schema-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  await mkdir(path.join(dir, 'lib'));
  const executable = path.join(dir, 'lib', 'bin.mjs');
  await writeFile(executable, '// fixed fixture');
  await writeFile(path.join(dir, 'package.json'), JSON.stringify({ name: '@deepseek-ai/dsh', version: '0.2.1-rc.2' }));
  assert.equal(await knownDshInstallation(executable), '0.2.1-rc.2');
  await writeFile(path.join(dir, 'package.json'), JSON.stringify({ name: '@deepseek-ai/dsh', version: '0.2.2-rc.5' }));
  assert.equal(await knownDshInstallation(executable), '0.2.2-rc.5');
  await writeFile(path.join(dir, 'lib', 'package.json'), JSON.stringify({ name: 'unknown', version: '0.2.1-rc.2' }));
  assert.equal(await knownDshInstallation(executable), null);
});
