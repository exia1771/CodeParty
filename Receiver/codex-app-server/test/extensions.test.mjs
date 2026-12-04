import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, mkdir, writeFile, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { CodexExtensions } from '../src/native/extensions.mjs';
import { loadExtensionDefinitions, nativeExtensionName } from '../../common/extensions.mjs';
import { NativeRuntime } from '../src/native/runtime.mjs';

async function fixture(t) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-codex-extension-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const selected = path.join(root, 'selected', 'SKILL.md');
  await mkdir(path.dirname(selected));
  await writeFile(selected, 'Fixed synthetic Skill.');
  const definitions = await loadExtensionDefinitions([
    { extension_id: 'chosen-skill', kind: 'skill', display_name: 'Chosen Skill', skill: { path: selected } },
    { extension_id: 'chosen-mcp', kind: 'mcp', display_name: 'Chosen MCP', mcp: { transport: 'http', url: 'https://example.invalid/mcp' } },
  ]);
  const native = new CodexExtensions(definitions);
  const rpc = {
    skills: [{ path: selected, name: 'chosen-skill', enabled: true }, { path: path.join(root, 'unselected', 'SKILL.md'), name: 'other-skill', enabled: true }],
    status: [{ name: 'harnesshub', tools: { fixture_tool: {} } }, { name: 'harnesshub_local', tools: { attachments_send: {}, attachments_cache: {} } }, { name: nativeExtensionName('chosen-mcp'), tools: { selected_tool: {} } }, { name: 'ambient', tools: {} }],
    calls: [],
    async request(method, params) {
      this.calls.push({ method, params });
      if (method === 'skills/extraRoots/set') return {};
      if (method === 'skills/list') return { data: [{ skills: this.skills, errors: [] }] };
      if (method === 'config/read') return { config: { mcp_servers: { ambient: { url: 'https://unused.invalid' }, harnesshub: {} } } };
      if (method === 'mcpServerStatus/list') return { data: this.status, nextCursor: null };
      throw new Error('Unexpected fixture request');
    },
  };
  return { root, selected, definitions, native, rpc, request: rpc.request.bind(rpc), intent: { catalog_version: native.catalog.version, extension_ids: ['chosen-skill', 'chosen-mcp'] } };
}

test('managed thread explicitly disables ambient MCP and every unselected Skill and confirms Hub tools', async t => {
  const f = await fixture(t);
  const state = await f.native.prepare(f.request, f.root, f.intent, '0.166.0-alpha.5.1');
  assert.equal(state.config.mcp_servers.ambient.enabled, false);
  assert.equal(state.config.mcp_servers[nativeExtensionName('chosen-mcp')].required, true);
  assert.equal(state.config.skills.config.find(item => item.path === f.selected).enabled, true);
  assert.equal(state.config.skills.config.find(item => item.path !== f.selected).enabled, false);
  assert.equal((await f.native.verify(f.request, 'fixture-thread', state)).state, 'applied');
  f.rpc.status[0].tools = {};
  await assert.rejects(f.native.verify(f.request, 'fixture-thread', state), { code: 'EXTENSIONS_UNCONFIRMED' });
});

test('extra native tools, new automatically discovered skills and changed bundle resources invalidate readiness', async t => {
  const f = await fixture(t);
  const state = await f.native.prepare(f.request, f.root, f.intent, '0.166.0-alpha.5.1');
  f.rpc.status.find(item => item.name === 'ambient').tools = { unauthorized: {} };
  await assert.rejects(f.native.verify(f.request, 'fixture-thread', state), { code: 'EXTENSIONS_UNCONFIRMED' });
  f.rpc.status.find(item => item.name === 'ambient').tools = {};
  f.rpc.skills.push({ path: path.join(f.root, 'late', 'SKILL.md'), name: 'late' });
  await assert.rejects(f.native.verify(f.request, 'fixture-thread', state), { code: 'EXTENSIONS_CHANGED' });
  f.rpc.skills.pop();
  await writeFile(path.join(path.dirname(f.selected), 'resource.txt'), 'Changed synthetic resource.');
  await assert.rejects(f.native.verify(f.request, 'fixture-thread', state), { code: 'EXTENSIONS_CATALOG_CHANGED' });
});

test('unknown native versions, missing selections and failed Skill inventory never return applied', async t => {
  const f = await fixture(t);
  await assert.rejects(f.native.prepare(f.request, f.root, f.intent, 'synthetic-unknown'), { code: 'EXTENSIONS_UNSUPPORTED' });
  await assert.rejects(f.native.prepare(f.request, f.root, { ...f.intent, extension_ids: ['missing'] }, '0.166.0-alpha.5.1'), { code: 'EXTENSIONS_CATALOG_CHANGED' });
  f.rpc.skills = [];
  await assert.rejects(f.native.prepare(f.request, f.root, f.intent, '0.166.0-alpha.5.1'), { code: 'EXTENSIONS_UNAVAILABLE' });
});

test('empty imports are an actual empty extension configuration while retaining the transport Hub', async t => {
  const f = await fixture(t);
  const state = await f.native.prepare(f.request, f.root, { ...f.intent, extension_ids: [] }, '0.166.0-alpha.5.1');
  assert.ok(state.config.skills.config.every(item => !item.enabled));
  assert.equal(state.config.features.apps, false, 'ChatGPT built-in Apps must not bypass the empty selection');
  assert.ok(Object.values(state.config.mcp_servers).every(item => !item.enabled));
  assert.deepEqual(state.names, ['harnesshub', 'harnesshub_local']);
  f.rpc.status = [f.rpc.status[0], f.rpc.status[1], { name: 'ambient', tools: {} }];
  assert.deepEqual((await f.native.verify(f.request, 'empty-thread', state)).extension_ids, []);
});

test('thread snapshots ignore unselected library edits and mark selected preflight failures as never submitted', async t => {
  const f = await fixture(t);
  const intent = { ...f.intent, definition_versions: Object.fromEntries(f.native.catalog.entries.map(item => [item.extension_id, item.definition_version])) };
  const state = await f.native.prepare(f.request, f.root, intent, '0.166.0-alpha.5.1');
  const runtime = new NativeRuntime({ executable: process.execPath, home: path.join(f.root, 'native-home'), workspace: f.root,
    token: 'SYNTHETIC_TOKEN', hubUrl: 'http://127.0.0.1:1', extensions: f.definitions });
  runtime.ready = true;
  runtime._request = f.request;
  runtime.threads.set('fixed-thread', { active: null, closing: null, extensionState: state, extensionManager: f.native });
  const extra = { extension_id: 'unselected-new', kind: 'mcp', display_name: 'Fixed extra', mcp: { transport: 'http', url: 'https://extra.invalid/mcp' } };
  runtime.updateExtensions(await loadExtensionDefinitions([...f.definitions, extra]));
  const receipt = await runtime.verifyExtensions('fixed-thread');
  assert.equal(receipt.state, 'applied');
  assert.equal(receipt.catalog_version, intent.catalog_version);
  assert.equal(Object.hasOwn(receipt, 'definition_versions'), false);
  const changed = f.definitions.map(item => item.kind === 'mcp' ? { ...item, mcp: { ...item.mcp, url: 'https://changed.invalid/mcp' } } : item);
  runtime.updateExtensions(await loadExtensionDefinitions(changed));
  let submitted = false;
  await assert.rejects(runtime.prompt('fixed-thread', 'Synthetic input must not be sent.', { onInputSubmitted: () => { submitted = true; } }),
    error => error.code === 'EXTENSIONS_CATALOG_CHANGED' && error.nativeInputNotSubmitted === true);
  assert.equal(submitted, false);
  assert.equal(f.rpc.calls.some(call => call.method === 'turn/start'), false);
  assert.equal(runtime.threads.get('fixed-thread').active, null);
});

test('shared stdio without a usable local command is unavailable before native thread creation', async t => {
  const f = await fixture(t);
  const { sharedDefinitions, sharedExtensionId } = await import('../../common/shared-mcp.mjs');
  const id = '00000000-0000-4000-8000-000000000001', team = '00000000-0000-4000-8000-000000000002';
  const definitions = await loadExtensionDefinitions(sharedDefinitions([{ mcp_id: id, team_id: team, version: 1,
    extension_id: sharedExtensionId(id, 1), display_name: 'Unbound synthetic stdio', mcp: { transport: 'stdio', command: null, args: [], env: {} } }]));
  const native = new CodexExtensions(definitions);
  await assert.rejects(native.prepare(f.request, f.root, { catalog_version: native.catalog.version,
    extension_ids: [definitions[0].extension_id] }, '0.166.0-alpha.5.1'), { code: 'EXTENSIONS_UNAVAILABLE' });
  assert.equal(f.rpc.calls.some(call => call.method === 'thread/start'), false);
});

test('extraRoots only exposes selected skill roots and clears them on empty selection', async t => {
  const f = await fixture(t);
  await f.native.prepare(f.request, f.root, { ...f.intent, extension_ids: [] }, '0.166.0-alpha.5.1');
  const firstCall = f.rpc.calls.find(call => call.method === 'skills/extraRoots/set');
  assert.deepEqual(firstCall.params.extraRoots, []);
  await f.native.prepare(f.request, f.root, { ...f.intent, extension_ids: ['chosen-skill'] }, '0.166.0-alpha.5.1');
  const secondCall = f.rpc.calls.filter(call => call.method === 'skills/extraRoots/set').at(-1);
  assert.deepEqual(secondCall.params.extraRoots, [f.root]);
});

test('Codex 0.172.0 is admitted while unknown versions stay rejected, and dynamic mode preserves multi-thread extraRoots union', async t => {
  const f = await fixture(t);
  assert.equal(f.native.supported('0.172.0'), true);
  assert.equal(f.native.supported('0.173.0'), false);

  const rootB = await mkdtemp(path.join(os.tmpdir(), 'hh-codex-ext-b-'));
  t.after(() => rm(rootB, { recursive: true, force: true }));
  const skillB = path.join(rootB, 'second', 'SKILL.md');
  await mkdir(path.dirname(skillB));
  await writeFile(skillB, 'Second synthetic Skill.');
  const unionDefs = await loadExtensionDefinitions([
    ...f.definitions,
    { extension_id: 'second-skill', kind: 'skill', display_name: 'Second Skill', skill: { path: skillB } },
  ]);
  const dynamicExt = new CodexExtensions(unionDefs);
  f.rpc.skills = [
    { path: f.selected, name: 'chosen-skill', enabled: true },
    { path: skillB, name: 'second-skill', enabled: true },
  ];
  const versionOf = id => dynamicExt.catalog.entries.find(e => e.extension_id === id).definition_version;
  const stateA = await dynamicExt.prepare(f.request, f.root, {
    catalog_version: dynamicExt.catalog.version,
    extension_ids: ['chosen-skill'],
    definition_versions: { 'chosen-skill': versionOf('chosen-skill') },
  }, '0.172.0', { allowDynamicExtensions: true });
  const rootsCallA = f.rpc.calls.filter(call => call.method === 'skills/extraRoots/set').at(-1);
  // An unselected Skill never adds its root; only mounted threads extend the global list.
  assert.deepEqual(rootsCallA.params.extraRoots, [f.root]);
  assert.equal(stateA.config.skills.config.find(s => s.path === f.selected).enabled, true);
  assert.equal(stateA.config.skills.config.find(s => s.path === skillB).enabled, false);

  dynamicExt.noteMounted('thread-a', stateA.selectedSkillPaths);
  const stateB = await dynamicExt.prepare(f.request, f.root, {
    catalog_version: dynamicExt.catalog.version,
    extension_ids: ['second-skill'],
    definition_versions: { 'second-skill': versionOf('second-skill') },
  }, '0.172.0', { allowDynamicExtensions: true, mountedSkillPaths: dynamicExt.mountedSkillPathsExcept('thread-b') });
  const rootsCallB = f.rpc.calls.filter(call => call.method === 'skills/extraRoots/set').at(-1);
  assert.deepEqual(rootsCallB.params.extraRoots, [f.root, rootB].sort());
  assert.equal(stateB.config.skills.config.find(s => s.path === skillB).enabled, true);
  // Another thread adding a third root to global skills/list does not invalidate Thread A's verify as long as chosen-skill stays present
  f.rpc.status = [f.rpc.status[0], f.rpc.status[1], { name: 'ambient', tools: {} }];
  f.rpc.skills.push({ path: path.join(rootB, 'third', 'SKILL.md'), name: 'third-skill', enabled: true });
  assert.equal((await dynamicExt.verify(f.request, 'thread-a', stateA)).state, 'applied');
  // Removing Thread A's own selected skill DOES fail with EXTENSIONS_CHANGED
  f.rpc.skills = f.rpc.skills.filter(s => s.path !== f.selected);
  await assert.rejects(dynamicExt.verify(f.request, 'thread-a', stateA), { code: 'EXTENSIONS_CHANGED' });
});

test('mount tracking survives manager rebuilds and stays shared across threads', async t => {
  const f = await fixture(t);
  const versionOf = native => id => native.catalog.entries.find(entry => entry.extension_id === id).definition_version;
  const shared = new Map();
  const first = new CodexExtensions(f.definitions, false, shared);
  const versionA = versionOf(first);
  const stateA = await first.prepare(f.request, f.root, {
    catalog_version: first.catalog.version,
    extension_ids: ['chosen-skill'],
    definition_versions: { 'chosen-skill': versionA('chosen-skill') },
  }, '0.172.0', { allowDynamicExtensions: true });
  first.noteMounted('thread-a', stateA.selectedSkillPaths);
  assert.equal(shared.get('thread-a').size, 1);

  // A later turn rebuilds the manager for another thread; the runtime-owned map must survive.
  const second = new CodexExtensions(f.definitions, false, shared);
  const versionB = versionOf(second);
  const stateB = await second.prepare(f.request, f.root, {
    catalog_version: second.catalog.version,
    extension_ids: ['chosen-mcp'],
    definition_versions: { 'chosen-mcp': versionB('chosen-mcp') },
  }, '0.172.0', { allowDynamicExtensions: true,
    mountedSkillPaths: second.mountedSkillPathsExcept('thread-b') });
  const rootsCall = f.rpc.calls.filter(call => call.method === 'skills/extraRoots/set').at(-1);
  assert.deepEqual(rootsCall.params.extraRoots, [f.root], 'another thread MCP selection keeps thread-a Skill root');
  assert.equal(stateB.config.skills.config.find(item => item.path === f.selected).enabled, false);

  second.forgetMounted('thread-a');
  assert.deepEqual(second.mountedSkillPathsExcept('thread-b'), []);
  assert.deepEqual(first.mountedSkillPathsExcept('thread-b'), [], 'close through the rebuilt manager clears the shared map');
});
