import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { ExtensionControl } from '../extension-control.mjs';
import { OnDemandExtensionManager } from '../on-demand-extensions.mjs';
import { localExtensionMentionId } from '../extensions.mjs';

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
