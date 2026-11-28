// Adapter verification draft for real Codex app-server 0.172 extension behavior.
// Run (no model, no Hub, no real credentials):
//   env -u OPENAI_API_KEY -u CODEX_API_KEY CODEX_BIN=/abs/path/to/codex node --test codex-app-server/test/probes/extension-0172-compatibility.test.mjs
//
// Covers:
//   1. same-history thread: MCP enable -> disable -> restore, same thread id, status/tools evidence
//   2. empty-history thread: resume is rejected; a new thread with the target extension registers;
//      an existing historical thread is not replaced
//   3. selected Skill roots: only selected root visible; two threads with different roots still share
//      one global extraRoots list (global visibility limitation)
//   4. final NativeRuntime adapter: empty selection, real MCP/Skill registration,
//      verified historical resume with disabled extensions and preserved thread id
import test from 'node:test';
import assert from 'node:assert/strict';
import { createCodexFixture } from './extension-0172-fixture.mjs';
import { loadExtensionDefinitions, nativeExtensionName } from '../../../common/extensions.mjs';

const enabled = Boolean(process.env.CODEX_BIN);
const maybe = enabled ? test : test.skip;
const slim = row => row ? { name: row.name, status: row.runtimeStatus, tools: Object.keys(row.tools ?? {}) } : null;
const skillNames = list => (list?.data?.[0]?.skills ?? []).map(item => item.name).filter(name => name.startsWith('probe-'));

async function captureResumeParams(f, threadId) {
  let base = null;
  const original = f.runtime._request.bind(f.runtime);
  f.runtime._request = async (method, params, timeout) => {
    if (method === 'thread/resume' && !base) base = structuredClone(params);
    return original(method, params, timeout);
  };
  try {
    const resumed = await f.runtime.open({ savedThreadId: threadId });
    assert.equal(resumed, threadId);
  } finally {
    f.runtime._request = original;
    await f.runtime.close(threadId);
  }
  assert.ok(base, 'adapter must send thread/resume params');
  return base;
}

maybe('same-history thread keeps its id across MCP enable -> disable -> restore', async t => {
  const f = await createCodexFixture(t);
  const skillA = await f.skill('probe-a');
  const started = await f.req('thread/start', { cwd: f.workspace, config: f.config(true, [{ path: skillA, enabled: true }]) });
  const id = started.thread.id;
  assert.equal((await f.waitRow(id, 'probe_mcp', row => row.runtimeStatus === 'connected')).runtimeStatus, 'connected');
  await f.req('thread/inject_items', { threadId: id, items: [
    { type: 'message', role: 'user', content: [{ type: 'input_text', text: 'Synthetic history for resume.' }] },
  ] });
  await f.req('thread/unsubscribe', { threadId: id });
  const base = await captureResumeParams(f, id);

  const disabled = await f.req('thread/resume', { ...base, config: f.config(false) });
  assert.equal(disabled.thread.id, id, 'resume must not replace the thread id');
  assert.deepEqual(slim(await f.waitRow(id, 'probe_mcp', row => row.runtimeStatus === 'disabled')), { name: 'probe_mcp', status: 'disabled', tools: [] });
  await f.req('thread/unsubscribe', { threadId: id });

  const restored = await f.req('thread/resume', { ...base, config: f.config(true) });
  assert.equal(restored.thread.id, id, 'restore must keep the same thread id');
  assert.deepEqual(slim(await f.waitRow(id, 'probe_mcp', row => row.runtimeStatus === 'connected')),
    { name: 'probe_mcp', status: 'connected', tools: ['probe_tool'] });
  await f.req('thread/unsubscribe', { threadId: id });
});

maybe('empty-history resume is rejected; a fresh target thread registers without replacing history', async t => {
  const f = await createCodexFixture(t);
  const skillA = await f.skill('probe-a');
  const history = await f.req('thread/start', { cwd: f.workspace, config: f.config(true, [{ path: skillA, enabled: true }]) });
  const historyId = history.thread.id;
  await f.req('thread/inject_items', { threadId: historyId, items: [
    { type: 'message', role: 'user', content: [{ type: 'input_text', text: 'Historical thread must survive.' }] },
  ] });
  await f.req('thread/unsubscribe', { threadId: historyId });
  const base = await captureResumeParams(f, historyId);
  const resumedHistory = await f.req('thread/resume', { ...base, config: f.config(true) });
  assert.equal(resumedHistory.thread.id, historyId, 'historical thread keeps its id');
  await f.req('thread/unsubscribe', { threadId: historyId });

  const empty = await f.req('thread/start', { cwd: f.workspace, config: f.config(true) });
  const emptyId = empty.thread.id;
  await f.req('thread/unsubscribe', { threadId: emptyId });
  await assert.rejects(f.req('thread/resume', { ...base, threadId: emptyId, config: f.config(true) }),
    error => ['CODEX_REQUEST_FAILED', 'TIMEOUT'].includes(error.code),
    'an empty thread must not resume as if it had history');

  const fresh = await f.req('thread/start', { cwd: f.workspace, config: f.config(true, [{ path: skillA, enabled: true }]) });
  assert.notEqual(fresh.thread.id, emptyId);
  assert.notEqual(fresh.thread.id, historyId, 'a fresh target session must not silently replace the historical thread');
  assert.deepEqual(slim(await f.waitRow(fresh.thread.id, 'probe_mcp', row => row.runtimeStatus === 'connected')),
    { name: 'probe_mcp', status: 'connected', tools: ['probe_tool'] });
  await f.req('thread/unsubscribe', { threadId: fresh.thread.id });

  // The historical thread can still be resumed with its own id after the fresh session.
  const again = await f.req('thread/resume', { ...base, config: f.config(true) });
  assert.equal(again.thread.id, historyId);
  await f.req('thread/unsubscribe', { threadId: historyId });
});

maybe('selected Skill roots are global: one root at a time, but two threads share the list', async t => {
  const f = await createCodexFixture(t);
  const { mkdir, writeFile } = await import('node:fs/promises');
  const path = await import('node:path');
  const aRoot = path.join(f.root, 'roots-a'), bRoot = path.join(f.root, 'roots-b');
  for (const [root, name] of [[aRoot, 'probe-a'], [bRoot, 'probe-b']]) {
    await mkdir(path.join(root, name), { recursive: true });
    await writeFile(path.join(root, name, 'SKILL.md'), `---\nname: ${name}\ndescription: Synthetic.\n---\nSynthetic.\n`);
  }
  const list = async () => skillNames(await f.req('skills/list', { cwds: [f.workspace], forceReload: true }));

  await f.req('skills/extraRoots/set', { extraRoots: [aRoot] });
  assert.deepEqual(await list(), ['probe-a']);
  await f.req('skills/extraRoots/set', { extraRoots: [bRoot] });
  assert.deepEqual(await list(), ['probe-b']);
  await f.req('skills/extraRoots/set', { extraRoots: [aRoot, bRoot] });
  assert.deepEqual((await list()).sort(), ['probe-a', 'probe-b']);

  const threadA = await f.req('thread/start', { cwd: f.workspace, config: f.config(true,
    [{ path: path.join(aRoot, 'probe-a', 'SKILL.md'), enabled: true },
      { path: path.join(bRoot, 'probe-b', 'SKILL.md'), enabled: false }]) });
  const threadB = await f.req('thread/start', { cwd: f.workspace, config: f.config(true,
    [{ path: path.join(aRoot, 'probe-a', 'SKILL.md'), enabled: false },
      { path: path.join(bRoot, 'probe-b', 'SKILL.md'), enabled: true }]) });
  assert.deepEqual((await list()).sort(), ['probe-a', 'probe-b'],
    'skills/list is global; two threads cannot hide the other root');
  await f.req('skills/extraRoots/set', { extraRoots: [aRoot] });
  assert.deepEqual(await list(), ['probe-a'],
    'switching global roots hides B from inventory even while threadB exists');
  for (const threadId of [threadA.thread.id, threadB.thread.id]) {
    await f.req('thread/unsubscribe', { threadId }).catch(() => {});
  }
});

maybe('unified adapter confirms actual registration and unloads selected extensions on historical resume', async t => {
  const f = await createCodexFixture(t);
  assert.equal(f.runtime.extensionsSupported(), true, 'managed adapter must support this installed native version');
  const skill = await f.skill('probe-managed');
  const definitions = await loadExtensionDefinitions([
    { extension_id: 'probe-managed-mcp', kind: 'mcp', display_name: 'Synthetic MCP', mcp: { transport: 'http', url: f.url } },
    { extension_id: 'probe-managed-skill', kind: 'skill', display_name: 'Synthetic Skill', skill: { path: skill } },
  ]);
  const mcpName = nativeExtensionName('probe-managed-mcp');
  const intent = ids => ({ catalog_version: f.runtime.extensions.catalog.version, extension_ids: ids,
    definition_versions: Object.fromEntries(f.runtime.extensions.catalog.entries.filter(entry => ids.includes(entry.extension_id))
      .map(entry => [entry.extension_id, entry.definition_version])) });
  const empty = await f.runtime.open({ extensions: intent([]), allowDynamicExtensions: true });
  assert.equal(f.runtime.hasThreadHistory(empty), false);
  assert.deepEqual(f.runtime.getExtensionsReceipt(empty).extension_ids, []);
  assert.ok(!(await f.statusOf(empty)).some(row => row.name === mcpName), 'empty selection must not register user MCP');
  await f.runtime.close(empty);

  f.runtime.updateExtensions(definitions);
  const selected = definitions.map(entry => entry.extension_id);
  const id = await f.runtime.open({ extensions: intent(selected), allowDynamicExtensions: true });
  assert.notEqual(id, empty);
  assert.deepEqual(f.runtime.getExtensionsReceipt(id), { catalog_version: f.runtime.extensions.catalog.version,
    extension_ids: [...selected].sort(), state: 'applied' });
  assert.deepEqual(slim(await f.waitRow(id, mcpName, row => row.runtimeStatus === 'connected')),
    { name: mcpName, status: 'connected', tools: ['probe_tool'] });
  assert.ok(skillNames(await f.req('skills/list', { cwds: [f.workspace], forceReload: true })).includes('probe-managed'));
  await f.req('thread/inject_items', { threadId: id, items: [
    { type: 'message', role: 'user', content: [{ type: 'input_text', text: 'Synthetic adapter history.' }] },
  ] });
  await f.runtime.close(id);
  f.runtime.updateExtensions([]);
  const resumed = await f.runtime.open({ savedThreadId: id, extensions: intent([]), allowDynamicExtensions: true });
  assert.equal(resumed, id, 'unloading must preserve the historical native thread');
  assert.equal(f.runtime.getExtensionsReceipt(resumed).state, 'applied');
  assert.deepEqual(f.runtime.getExtensionsReceipt(resumed).extension_ids, []);
  assert.ok(!(await f.statusOf(resumed)).some(row => row.name === mcpName && Object.keys(row.tools ?? {}).length > 0));
  assert.ok(!skillNames(await f.req('skills/list', { cwds: [f.workspace], forceReload: true })).includes('probe-managed'));
  await f.runtime.close(resumed);
});
