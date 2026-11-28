import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, mkdir, readFile, writeFile, readdir, rm, unlink } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { DshExtensions, sessionExtensionHome, supportsDshExtensions } from '../src/acp/extensions.mjs';
import { verifyDshNativeCompatibility } from '../src/acp/compatibility.mjs';
import { loadExtensionDefinitions, extensionCatalog, nativeExtensionName } from '../../common/extensions.mjs';
import { LOCAL_SERVER_NAME } from '../../common/local-attachments.mjs';

async function setup(t, selected = ['skill-a', 'mcp-a']) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-dsh-extensions-unit-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const paths = [];
  for (const name of ['a', 'b']) {
    const file = path.join(root, 'sources', name, 'SKILL.md');
    await mkdir(path.dirname(file), { recursive: true });
    await writeFile(file, `---\nname: fixture-${name}\ndescription: Synthetic.\n---\nSynthetic fixture.`); paths.push(file);
  }
  const definitions = await loadExtensionDefinitions([
    ...paths.map((file, index) => ({ extension_id: `skill-${index ? 'b' : 'a'}`, kind: 'skill', display_name: 'Synthetic skill', skill: { path: file } })),
    { extension_id: 'mcp-a', kind: 'mcp', display_name: 'Synthetic MCP', mcp: { transport: 'http', url: 'http://127.0.0.1:1/mcp', headers_env: { 'X-Fixture': 'HH_FIXTURE_KEY' } } },
  ]);
  const catalog = extensionCatalog(definitions, true);
  const intent = { catalog_version: catalog.version, extension_ids: selected,
    definition_versions: Object.fromEntries(catalog.entries.filter(entry => selected.includes(entry.extension_id)).map(entry => [entry.extension_id, entry.definition_version])) };
  const control = new DshExtensions(definitions);
  const options = { intent, stateDir: path.join(root, 'state'), route: { hub: 'synthetic', project: 'synthetic', generation: 1 },
    config: { home: path.join(root, 'original-home') }, version: '0.2.1-rc.2', cwd: root, environment: { HH_FIXTURE_KEY: 'SYNTHETIC_PRIVATE' } };
  const state = await control.prepare(options);
  const inventory = { complete: true, skills: state.skills.map(file => ({ name: 'fixture-a', path: file, provider: 'filesystem' })),
    servers: ['HarnessHub', ...state.servers.map(server => server.name)], tools: ['mcp__HarnessHub__fixture_tool', ...state.servers.map(server => `mcp__${server.name}__fixture_tool`)] };
  const process = { async inventory() { return structuredClone(inventory); } };
  return { root, paths, definitions, catalog, control, options, state, inventory, process };
}
const linuxOnly = { skip: process.platform !== 'linux' ? 'DSH native profile baseline is Linux/WSL only.' : false };

test('branch resume locates its original native home across generations without reading history', linuxOnly, async t => {
  const h = await setup(t);
  const sessionId = '00000000-0000-4000-8000-000000000001';
  const nativeDir = path.join(h.state.home, 'sessions', '--synthetic-project--', sessionId);
  await mkdir(nativeDir, { recursive: true });
  await writeFile(path.join(nativeDir, 'v1.jsonl'), 'Intentionally not parseable: history must not be read.');
  const next = { ...h.options, route: { ...h.options.route, generation: 3 } };
  const restored = await h.control.prepare({ ...next, resumeSessionId: sessionId });
  assert.equal(restored.home, h.state.home);
  assert.deepEqual(restored.skills, h.state.skills);
  assert.notEqual((await h.control.prepare(next)).home, h.state.home, 'fresh generations keep separate extension state');
  assert.equal(await sessionExtensionHome(h.options.stateDir, '../escape'), null);
  const duplicate = path.join(h.options.stateDir, 'extension-sessions', 'f'.repeat(64), 'sessions', '--other--', sessionId);
  await mkdir(duplicate, { recursive: true });
  await assert.rejects(sessionExtensionHome(h.options.stateDir, sessionId), { code: 'EXTENSIONS_UNCONFIRMED' });
});

test('modern DSH releases are eligible for the controlled profile on Linux', () => {
  assert.equal(supportsDshExtensions('future'), false);
  assert.equal(supportsDshExtensions('0.1.1-rc.2'), false);
  assert.equal(supportsDshExtensions('0.2.1-rc.2'), process.platform === 'linux');
  for (const version of ['0.2.2-rc.5', '0.2.2-rc.6', '0.2.3-alpha.1', '1.0.0']) {
    assert.equal(supportsDshExtensions(version), process.platform === 'linux');
  }
});
test('an incompatible launcher fails the controlled startup check before opening a real route', linuxOnly, async () => {
  await assert.rejects(verifyDshNativeCompatibility(process.execPath, '0.2.3'), {
    code: 'DSH_NATIVE_COMPATIBILITY_UNCONFIRMED',
    message: 'DSH 0.2.3 did not pass the controlled ACP check (initialize).',
  });
});
test('controlled profile stages only selected skill roots and no secret values', linuxOnly, async t => {
  const h = await setup(t);
  const patch = JSON.parse(await readFile(path.join(h.state.home, 'profiles/harnesshub/cordis.patch.yml'), 'utf8'));
  assert.equal(patch[0].config.includeDefaultRoots, false);
  assert.equal(patch[0].config.watch, false);
  assert.deepEqual(await readdir(patch[0].config.customSkillDirs[0]), [nativeExtensionName('skill-a')]);
  assert.equal(JSON.stringify(patch).includes('SYNTHETIC_PRIVATE'), false);
  assert.equal(JSON.stringify(h.state.servers).includes('SYNTHETIC_PRIVATE'), true);
  assert.equal((await h.control.verify(h.process, 'synthetic-session', h.state, h.options.intent)).state, 'applied');
});
test('selected definitions use identity rather than incoming ID order', linuxOnly, async t => {
  const h = await setup(t, ['skill-a', 'mcp-a']);
  await h.control.checkSelected([...h.state.selected].reverse());
});
test('unselected skill edits leave an applied route usable; selected edits block', linuxOnly, async t => {
  const h = await setup(t);
  await writeFile(h.paths[1], 'Synthetic unselected change');
  await h.control.verify(h.process, 'synthetic-session', h.state, h.options.intent);
  await writeFile(h.paths[0], 'Synthetic selected change');
  await assert.rejects(h.control.verify(h.process, 'synthetic-session', h.state, h.options.intent), { code: 'EXTENSIONS_CATALOG_CHANGED' });
});
test('same-generation resume reuses immutable staged files and rejects a different selection', linuxOnly, async t => {
  const h = await setup(t);
  const again = await h.control.prepare(h.options);
  assert.deepEqual(again.skills, h.state.skills);
  await assert.rejects(h.control.prepare({ ...h.options, intent: { ...h.options.intent, extension_ids: [], definition_versions: {} } }), { code: 'EXTENSIONS_CATALOG_CHANGED' });
  await writeFile(h.state.skills[0], 'Synthetic staged mutation');
  await assert.rejects(h.control.prepare(h.options), { code: 'EXTENSIONS_CATALOG_CHANGED' });
  await assert.rejects(h.control.verify(h.process, 'synthetic-session', h.state), { code: 'EXTENSIONS_CATALOG_CHANGED' });
});

test('repeated route preparation preserves official Auto selection without adding a second reviewer in overlays', linuxOnly, async t => {
  const h = await setup(t, []);
  for (let attempt = 0; attempt < 2; attempt++) {
    const current = await h.control.prepare(h.options);
    const profile = path.join(current.home, 'profiles', current.profile);
    const manifest = JSON.parse(await readFile(path.join(profile, 'package.json'), 'utf8'));
    assert.deepEqual(manifest.dsh.profile.bundles,
      ['@deepseek-ai/dsh-base', '@deepseek-ai/dsh-acp-app', '@deepseek-ai/dsh-experimental-auto-review']);
    const patch = JSON.parse(await readFile(path.join(profile, 'cordis.patch.yml'), 'utf8'));
    assert.equal(JSON.stringify(patch).includes('auto-review'), false);
  }
});
test('inventory requires exact MCP and skill sets plus live Hub tools', linuxOnly, async t => {
  const h = await setup(t);
  for (const changed of [
    { complete: false }, { servers: ['HarnessHub', 'unexpected'] }, { skills: [] }, { tools: [] },
    { tools: ['mcp__HarnessHub__fixture_tool', 'mcp__unexpected__tool'] },
    { skills: [...h.inventory.skills, ...h.inventory.skills] },
  ]) {
    await assert.rejects(h.control.verify({ inventory: async () => ({ ...h.inventory, ...changed }) }, 'synthetic-session', h.state), { code: 'EXTENSIONS_UNCONFIRMED' });
  }
  await h.control.verify(h.process, 'synthetic-session', h.state);
  h.inventory.tools.push(`mcp__${nativeExtensionName('mcp-a')}__new_tool`);
  await assert.rejects(h.control.verify(h.process, 'synthetic-session', h.state), { code: 'EXTENSIONS_CHANGED' });
});
test('empty selection retains only the Hub and validates an empty actual skill catalog', linuxOnly, async t => {
  const h = await setup(t, []);
  assert.deepEqual(h.state.servers, []); assert.deepEqual(h.state.skills, []);
  assert.deepEqual(await h.control.verify(h.process, 'synthetic-session', h.state, h.options.intent), {
    catalog_version: h.catalog.version, extension_ids: [], state: 'applied' });
});

test('receiver attachment MCP passes exact inventory checks for empty and selected extensions', linuxOnly, async t => {
  for (const selected of [[], ['skill-a', 'mcp-a']]) {
    const h = await setup(t, selected);
    const builtins = ['HarnessHub', LOCAL_SERVER_NAME];
    h.inventory.servers.push(LOCAL_SERVER_NAME);
    h.inventory.tools.push(`mcp__${LOCAL_SERVER_NAME}__attachments_cache`);
    // This inventory was rejected when verification only knew the Hub built-in.
    await assert.rejects(h.control.verify(h.process, 'synthetic-session', h.state, h.options.intent),
      { code: 'EXTENSIONS_UNCONFIRMED' });
    assert.equal((await h.control.verify(h.process, 'synthetic-session', h.state, h.options.intent, builtins)).state, 'applied');
    for (const changed of [
      { servers: h.inventory.servers.filter(name => name !== LOCAL_SERVER_NAME) },
      { servers: [...h.inventory.servers, 'unexpected'] },
      { tools: [...h.inventory.tools, 'mcp__unexpected__tool'] },
    ]) {
      await assert.rejects(h.control.verify({ inventory: async () => ({ ...h.inventory, ...changed }) },
        'synthetic-session', h.state, h.options.intent, builtins), { code: 'EXTENSIONS_UNCONFIRMED' });
    }
  }
});
test('deleted instance settings and native credentials remove the route copies on resume', linuxOnly, async t => {
  const h = await setup(t, []);
  await mkdir(h.options.config.home);
  for (const file of ['settings.yaml', '.credentials.yaml']) await writeFile(path.join(h.options.config.home, file), 'SYNTHETIC_PRIVATE');
  await h.control.prepare(h.options);
  for (const file of ['settings.yaml', '.credentials.yaml']) {
    assert.equal(await readFile(path.join(h.state.home, file), 'utf8'), 'SYNTHETIC_PRIVATE');
    await unlink(path.join(h.options.config.home, file));
  }
  await h.control.prepare(h.options);
  for (const file of ['settings.yaml', '.credentials.yaml']) await assert.rejects(readFile(path.join(h.state.home, file)), { code: 'ENOENT' });
});

test('dynamic on-demand mode allows updating mounted extensions in the same DSH_HOME on resume while legacy mode keeps rejecting', linuxOnly, async t => {
  const h = await setup(t, []);
  const skillAVersion = h.catalog.entries.find(e => e.extension_id === 'skill-a').definition_version;
  const withSkillIntent = { catalog_version: h.catalog.version, extension_ids: ['skill-a'], definition_versions: { 'skill-a': skillAVersion } };
  const emptyIntent = { catalog_version: h.catalog.version, extension_ids: [], definition_versions: {} };
  const emptyState = await h.control.prepare({ ...h.options, intent: emptyIntent, allowDynamicExtensions: true });
  assert.deepEqual(emptyState.skills, []);
  // Legacy mode without allowDynamicExtensions still rejects changed selection in same home
  await assert.rejects(h.control.prepare({
    ...h.options,
    intent: withSkillIntent,
    allowDynamicExtensions: false,
  }), { code: 'EXTENSIONS_CATALOG_CHANGED' });
  // Unified dynamic mode cleanly updates skillRoot and extensions.json in the same home
  const mounted = await h.control.prepare({
    ...h.options,
    intent: withSkillIntent,
    allowDynamicExtensions: true,
  });
  assert.equal(mounted.home, emptyState.home);
  assert.equal(mounted.skills.length, 1);
  // Disabling back to empty also succeeds atomically
  const cleared = await h.control.prepare({
    ...h.options,
    intent: emptyIntent,
    allowDynamicExtensions: true,
  });
  assert.equal(cleared.home, emptyState.home);
  assert.deepEqual(cleared.skills, []);
});
