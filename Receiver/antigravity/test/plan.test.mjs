import { test } from 'node:test';
import assert from 'node:assert/strict';
import path from 'node:path';
import os from 'node:os';
import { AntigravityPlan } from '../src/native/plan.mjs';

const home = path.join(os.tmpdir(), 'synthetic-agy-home');
const threadId = '11111111-2222-3333-4444-555555555555';
const taskPath = path.join(home, '.gemini', 'antigravity-cli', 'brain', threadId, 'task.md');
const call = { kind: 'edit', rawInput: { TargetFile: taskPath, Content: '- [x] Requested only' } };
const completed = (newText, target = taskPath) => ({ sessionUpdate: 'tool_call_update', status: 'completed',
  content: [{ type: 'diff', path: target, newText }] });
const create = options => new AntigravityPlan({ home, threadId, ...options });

test('completed native task artifact diffs project complete ordered plans and subsequent status changes', () => {
  const plan = create();
  const first = '# Tasks\n- [/] Inspect\n- [ ] Edit\n  - [x] Existing child\n';
  assert.deepEqual(plan.apply(call, 'completed', completed(first)), [
    { text: 'Inspect', status: 'in_progress' }, { text: 'Edit', status: 'pending' },
    { text: 'Existing child', status: 'completed' },
  ]);
  assert.equal(plan.apply(call, 'completed', completed(first)), null);
  const second = '- [x] Inspect\n+ [/] Edit\n* [X] Existing child';
  assert.deepEqual(plan.apply(call, 'completed', completed(second)), [
    { text: 'Inspect', status: 'completed' }, { text: 'Edit', status: 'in_progress' },
    { text: 'Existing child', status: 'completed' },
  ]);
  assert.equal(plan.apply(call, 'completed', completed(second + '\n')), null);
});

test('requests, previews, prose and non-success statuses cannot modify a plan', () => {
  const plan = create();
  const update = completed('- [x] Saved');
  for (const status of ['running', 'failed', 'cancelled']) assert.equal(plan.apply(call, status, update), null);
  for (const status of ['in_progress', 'failed', 'cancelled', undefined]) {
    assert.equal(plan.apply(call, 'completed', { ...update, status }), null);
  }
  assert.equal(plan.apply({ ...call, diffs: update.content }, 'completed', { status: 'completed' }), null);
  assert.equal(plan.apply(call, 'completed', { status: 'completed', rawOutput: '- [x] Prose',
    content: [{ type: 'text', text: '- [x] Prose' }] }), null);
  assert.equal(plan.apply(call, 'completed', completed(undefined)), null);
  assert.deepEqual(plan.apply(call, 'completed', update), [{ text: 'Saved', status: 'completed' }]);
});

test('only the exact current thread artifact is accepted and MCP/shell wrappers are rejected', () => {
  const plan = create();
  for (const target of ['task.md', path.join(home, 'task.md'),
    path.join(home, '.gemini', 'antigravity-cli', 'brain', 'other-thread', 'task.md'),
    taskPath + '.backup', path.join(home, 'workspace', 'task.md')]) {
    assert.equal(plan.apply(call, 'completed', completed('- [x] Fake', target)), null);
  }
  for (const kind of ['execute', 'read', 'delete', 'move', 'other']) {
    assert.equal(plan.apply({ ...call, kind }, 'completed', completed('- [x] Fake')), null);
  }
  for (const field of ['ServerName', 'ToolName', 'serverName', 'toolName', 'command', 'cmd', 'CommandLine']) {
    assert.equal(plan.apply({ ...call, rawInput: { ...call.rawInput, [field]: '' } }, 'completed', completed('- [x] Fake')), null);
  }
  const duplicate = completed('- [x] Ambiguous');
  duplicate.content.push({ ...duplicate.content[0], newText: '- [ ] Different' });
  assert.equal(plan.apply(call, 'completed', duplicate), null);
  assert.equal(create({ threadId: '../other' }).apply(call, 'completed', completed('- [x] Fake')), null);
  assert.equal(create({ home: 'relative' }).apply(call, 'completed', completed('- [x] Fake')), null);
});

test('fenced examples are ignored and numbered/nested checklist entries remain ordered', () => {
  const text = '# Tasks\n```md\n- [x] Example\n```\n1. [/] First\n   - [ ] Child\n    ~~~~\n- [x] Example two\n~~~\n- [x] Still an example\n    ~~~~\n2) [X] Last';
  assert.deepEqual(create().apply(call, 'completed', completed(text)), [
    { text: 'First', status: 'in_progress' }, { text: 'Child', status: 'pending' }, { text: 'Last', status: 'completed' },
  ]);
});

test('invalid, oversized or incomplete snapshots preserve the prior plan', () => {
  const plan = create();
  const original = '- [/] Keep';
  plan.apply(call, 'completed', completed(original));
  for (const text of ['# Tasks', '- [z] Invalid', '- [x] ', '- [ ]', '- [x] Good\n```\n- [ ] Partial',
    '- [x] ' + 'a'.repeat(501), Array.from({ length: 51 }, (_, i) => '- [ ] Task ' + i).join('\n'),
    'a'.repeat(64 * 1024 + 1), '界'.repeat(22000), '- [ ] Bad\u0000task', '- [ ] Bad\ud800']) {
    assert.equal(plan.apply(call, 'completed', completed(text)), null);
  }
  assert.equal(plan.apply(call, 'completed', completed(original)), null);
  assert.deepEqual(plan.apply(call, 'completed', completed('- [x] Keep')), [{ text: 'Keep', status: 'completed' }]);
});

test('trusted empty snapshots clear once and thread state/redaction remain independent', () => {
  const a = create({ redact: text => text.replace('SECRET', '[redacted]') });
  const b = create();
  assert.deepEqual(a.apply(call, 'completed', completed('- [ ] SECRET')), [{ text: '[redacted]', status: 'pending' }]);
  assert.deepEqual(b.apply(call, 'completed', completed('- [ ] SECRET')), [{ text: 'SECRET', status: 'pending' }]);
  assert.deepEqual(a.apply(call, 'completed', completed(' \n\t')), []);
  assert.equal(a.apply(call, 'completed', completed('')), null);
  assert.equal(b.apply(call, 'completed', completed('- [ ] SECRET')), null);
});
