import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { fileURLToPath } from 'node:url';
import os from 'node:os';
import path from 'node:path';
import { ExtensionControl } from '../extension-control.mjs';
import { OnDemandExtensionManager } from '../on-demand-extensions.mjs';
import { localExtensionMentionId } from '../extensions.mjs';
import { discoverNativeExtensions } from '../native-extensions.mjs';

const mcpDefinition = {
  extension_id: 'local-mcp', kind: 'mcp', display_name: 'Local MCP',
  mcp: { transport: 'stdio', command: '/bin/true', args: [], env: {} },
};

async function localSkill(t) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hhx-local-extension-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  await mkdir(path.join(dir, 'skill'));
  await writeFile(path.join(dir, 'skill', 'SKILL.md'), '# Local Skill\n');
  return { extension_id: 'local-skill', kind: 'skill', display_name: 'Local Skill',
    skill: { path: path.join(dir, 'skill', 'SKILL.md') } };
}

test('local definitions hydrate a catalog version and are addressable by the deterministic mention id', async t => {
  const skill = await localSkill(t);
  const control = new ExtensionControl([skill, mcpDefinition]);
  control.configure(true, 'scope-1', true, false, true);
  await control.hydrateLocalDefinitions();

  const catalog = control.catalog;
  assert.equal(catalog.entries.length, 2);
  assert.ok(catalog.entries.every(entry => /^[a-f0-9]{64}$/.test(entry.definition_version)));

  const metadata = control.enabledCatalogMetadata();
  const localSkillEntry = metadata.find(item => item.extension_id === 'local-skill');
  assert.equal(localSkillEntry.id, localExtensionMentionId('skill', 'local-skill'));
  assert.equal(localSkillEntry.local, true);
  assert.equal(localSkillEntry.version, 1);

  const resolved = control.resolveUnifiedTarget('skill', localSkillEntry.id,
    { version: 1, definitionVersion: localSkillEntry.definition_version });
  assert.equal(resolved.ok, true);
  assert.equal(resolved.local, true);
  assert.equal(resolved.item.extension_id, 'local-skill');

  const wrongDigest = control.resolveUnifiedTarget('skill', localSkillEntry.id,
    { version: 1, definitionVersion: '0'.repeat(64) });
  assert.equal(wrongDigest.ok, false);
  assert.equal(wrongDigest.code, 'version_mismatch');
});

test('local mentions stay unavailable under the old shared-MCP Hub semantics', async t => {
  const skill = await localSkill(t);
  const control = new ExtensionControl([skill]);
  control.configure(true, 'scope-1', true, true, true);
  await control.hydrateLocalDefinitions();
  const id = localExtensionMentionId('skill', 'local-skill');
  const result = control.resolveUnifiedTarget('skill', id, { version: 1,
    definitionVersion: control.catalog.entries[0].definition_version });
  assert.equal(result.ok, false);
  assert.equal(result.code, 'unavailable');
});

test('an explicit @local MCP is mounted natively and the applied intent pins its definition version', async t => {
  const skill = await localSkill(t);
  const control = new ExtensionControl([mcpDefinition]);
  control.configure(true, 'scope-1', true, false, true);
  await control.hydrateLocalDefinitions();
  const version = control.catalog.entries[0].definition_version;
  const id = localExtensionMentionId('mcp', 'local-mcp');
  const manager = new OnDemandExtensionManager({ extensions: control, stateDir: null, env: () => ({}) });
  let applied = null;
  const prep = await manager.prepareForMessage({
    threadId: 'thread-1',
    mentions: [{ kind: 'mcp', id, version: 1, definition_version: version }],
    hub: {}, instanceId: 'instance', hubInstanceId: 'hub', connectorId: 'connector',
    nativeSupported: true,
    applyNativeSelection: async selection => { applied = selection; return 'thread-1'; },
  });
  assert.equal(prep.ok, true);
  assert.equal(prep.results[0].status, 'registered');
  assert.deepEqual(applied.intent.extension_ids, ['local-mcp']);
  assert.equal(applied.intent.definition_versions['local-mcp'], version);
  assert.equal(applied.mountedEntries[0].extension_id, 'local-mcp');
  assert.ok(skill.extension_id, 'fixture sanity');
});

test('an explicit @local Skill is mounted without fetching a Hub bundle', async t => {
  const skill = await localSkill(t);
  const control = new ExtensionControl([skill]);
  control.configure(true, 'scope-1', true, false, true);
  await control.hydrateLocalDefinitions();
  const version = control.catalog.entries[0].definition_version;
  const id = localExtensionMentionId('skill', 'local-skill');
  const manager = new OnDemandExtensionManager({ extensions: control, stateDir: null, env: () => ({}) });
  let applied = null;
  const prep = await manager.prepareForMessage({
    threadId: 'thread-1',
    mentions: [{ kind: 'skill', id, version: 1, definition_version: version }],
    hub: { get: async () => { throw new Error('the Hub must not be asked for a local Skill'); } },
    instanceId: 'instance', hubInstanceId: 'hub', connectorId: 'connector', stateDir: null,
    nativeSupported: true,
    applyNativeSelection: async selection => { applied = selection; return 'thread-1'; },
  });
  assert.equal(prep.ok, true);
  assert.equal(prep.results[0].status, 'registered');
  assert.equal(prep.results[0].mode, 'native');
  assert.deepEqual(applied.intent.extension_ids, ['local-skill']);
  assert.equal(applied.intent.definition_versions['local-skill'], version);
});


test('native discovery reports followed skills and safe MCPs without leaking secret values', async t => {
  const home = await mkdtemp(path.join(os.tmpdir(), 'hhx-native-home-'));
  t.after(() => rm(home, { recursive: true, force: true }));
  await mkdir(path.join(home, 'skills', 'demo'), { recursive: true });
  await writeFile(path.join(home, 'skills', 'demo', 'SKILL.md'), '# Demo\n');
  await writeFile(path.join(home, '.claude.json'), JSON.stringify({ mcpServers: {
    safe: { type: 'http', url: 'https://example.com/mcp' },
    secret: { type: 'http', url: 'https://example.com/secret', headers: { Authorization: 'Bearer top-secret' } },
  } }));

  const result = await discoverNativeExtensions({ config: { native_follow: { home } } });
  const skill = result.definitions.find(item => item.kind === 'skill');
  assert.equal(skill.display_name, 'demo');
  assert.equal(skill.skill.path, path.join(home, 'skills', 'demo', 'SKILL.md'));

  const mcp = result.definitions.find(item => item.kind === 'mcp');
  assert.equal(mcp.mcp.transport, 'http');
  assert.equal(mcp.mcp.url, 'https://example.com/mcp');
  assert.match(mcp.extension_id, /^native-claude-mcp-[a-f0-9]{16}$/);
  assert.ok(result.skipped.some(item => item.name === 'secret'));
  assert.ok(!JSON.stringify(result).includes('top-secret'), 'literal credentials never appear in discovery');
  assert.ok(!JSON.stringify(result).includes('Bearer'));
});


test('the extensions CLI discovers a followed Skill and imports it explicitly', async t => {
  const run = promisify(execFile);
  const home = await mkdtemp(path.join(os.tmpdir(), 'hhx-native-cli-'));
  t.after(() => rm(home, { recursive: true, force: true }));
  await mkdir(path.join(home, 'skills', 'cli-demo'), { recursive: true });
  await writeFile(path.join(home, 'skills', 'cli-demo', 'SKILL.md'), '# CLI Demo\n');
  const configFile = path.join(home, 'config.json');
  await writeFile(configFile, JSON.stringify({ native_follow: { home }, extensions: [] }, null, 2) + '\n');
  const cli = fileURLToPath(new URL('../extensions-cli.mjs', import.meta.url));

  const discovered = JSON.parse((await run(process.execPath, [cli, 'discover', configFile])).stdout);
  const skill = discovered.definitions.find(item => item.kind === 'skill');
  assert.equal(skill.display_name, 'cli-demo');

  const shown = JSON.parse((await run(process.execPath, [cli, 'show', configFile])).stdout);
  const imported = JSON.parse((await run(process.execPath, [cli, 'import', configFile, shown.version,
    JSON.stringify([skill.extension_id])])).stdout);
  assert.deepEqual(imported.imported, [skill.extension_id]);

  const after = JSON.parse((await run(process.execPath, [cli, 'show', configFile])).stdout);
  assert.equal(after.definitions.length, 1);
  assert.equal(after.definitions[0].skill.path, path.join(home, 'skills', 'cli-demo', 'SKILL.md'));
  assert.match(after.definitions[0].definition_version, /^[a-f0-9]{64}$/);
});
