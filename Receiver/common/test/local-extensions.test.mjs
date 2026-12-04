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
import { loadExtensionDefinitions, localExtensionMentionId, normalizeExtensions } from '../extensions.mjs';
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

  const result = await discoverNativeExtensions({ config: { harness: { kind: 'claude-code' }, native_follow: { home } } });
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


test('the extensions CLI discovers, imports, refreshes, and removes a followed Skill', async t => {
  const run = promisify(execFile);
  const home = await mkdtemp(path.join(os.tmpdir(), 'hhx-native-cli-'));
  t.after(() => rm(home, { recursive: true, force: true }));
  await mkdir(path.join(home, 'skills', 'cli-demo'), { recursive: true });
  await writeFile(path.join(home, 'skills', 'cli-demo', 'SKILL.md'), '# CLI Demo\n');
  const configFile = path.join(home, 'config.json');
  await writeFile(configFile, JSON.stringify({ harness: { kind: 'claude-code' }, native_follow: { home }, extensions: [] }, null, 2) + '\n');
  const cli = fileURLToPath(new URL('../extensions-cli.mjs', import.meta.url));
  const discover = async () => JSON.parse((await run(process.execPath, [cli, 'discover', configFile])).stdout);
  const show = async () => JSON.parse((await run(process.execPath, [cli, 'show', configFile])).stdout);
  const importIds = async (ids, removeMissing = false) => JSON.parse((await run(process.execPath,
    [cli, 'import', configFile, (await show()).version, JSON.stringify({ ids, remove_missing: removeMissing })])).stdout);

  const skill = (await discover()).definitions.find(item => item.kind === 'skill');
  assert.equal(skill.display_name, 'cli-demo');
  assert.deepEqual((await importIds([skill.extension_id])).added, [skill.extension_id]);
  assert.deepEqual((await importIds([skill.extension_id])).unchanged, [skill.extension_id]);

  await writeFile(path.join(home, 'skills', 'cli-demo', 'SKILL.md'), '# CLI Demo changed\n');
  assert.deepEqual((await importIds([skill.extension_id])).updated, [skill.extension_id]);

  await rm(path.join(home, 'skills', 'cli-demo'), { recursive: true, force: true });
  assert.deepEqual((await importIds([skill.extension_id], true)).removed, [skill.extension_id]);
  assert.equal((await show()).definitions.length, 0);
});

test('Skill input accepts a directory, versions nested resources, keeps old file paths, and rejects missing files', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hhx-skill-dir-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const skillDir = path.join(root, 'demo');
  await mkdir(path.join(skillDir, 'scripts'), { recursive: true });
  await writeFile(path.join(skillDir, 'SKILL.md'), '# Demo\n');
  await writeFile(path.join(skillDir, 'scripts', 'run.sh'), 'echo one\n');

  const [fromDirectory] = normalizeExtensions([{ extension_id: 'dir-skill', kind: 'skill', display_name: 'Demo',
    skill: { path: skillDir } }]);
  assert.equal(fromDirectory.skill.path, path.join(skillDir, 'SKILL.md'));
  const [oldFile] = normalizeExtensions([{ extension_id: 'file-skill', kind: 'skill', display_name: 'Demo',
    skill: { path: path.join(skillDir, 'SKILL.md') } }]);
  assert.equal(oldFile.skill.path, path.join(skillDir, 'SKILL.md'));

  const [before] = await loadExtensionDefinitions([fromDirectory]);
  assert.match(before.definition_version, /^[a-f0-9]{64}$/);
  await writeFile(path.join(skillDir, 'scripts', 'run.sh'), 'echo two\n');
  const [after] = await loadExtensionDefinitions([fromDirectory]);
  assert.notEqual(after.definition_version, before.definition_version, 'nested resource edits change the digest');

  const missing = { ...fromDirectory, skill: { path: path.join(root, 'missing', 'SKILL.md') } };
  await assert.rejects(() => loadExtensionDefinitions([missing]), { code: 'EXTENSIONS_UNAVAILABLE' });
});

test('Codex discovery reads the controllable mcp list and never forwards literal values', async t => {
  const home = await mkdtemp(path.join(os.tmpdir(), 'hhx-codex-home-'));
  t.after(() => rm(home, { recursive: true, force: true }));
  await mkdir(path.join(home, 'skills', 'codex-skill'), { recursive: true });
  await writeFile(path.join(home, 'skills', 'codex-skill', 'SKILL.md'), '# Codex Skill\n');
  const fake = path.join(home, 'fake-codex');
  const payload = [
    { name: 'stdio-safe', enabled: true, transport: { type: 'stdio', command: '/bin/echo', args: ['hi'],
      env: {}, env_vars: ['API_TOKEN'] } },
    { name: 'stdio-literal', enabled: true, transport: { type: 'stdio', command: '/bin/echo', args: [],
      env: { API_TOKEN: 'literal-secret-value' }, env_vars: [] } },
    { name: 'http-safe', enabled: true, transport: { type: 'streamable_http', url: 'https://example.com/mcp',
      bearer_token_env_var: 'MCP_TOKEN', http_headers: null, env_http_headers: { 'X-Api-Key': 'API_KEY' } } },
  ];
  await writeFile(fake, `#!/bin/sh\nprintf '%s' '${JSON.stringify(payload)}'\n`, { mode: 0o700 });
  const result = await discoverNativeExtensions({ config: { harness: { kind: 'codex-app-server' },
    native_follow: { home }, codex: { executable: fake } } });
  assert.equal(result.source, 'codex');
  assert.ok(result.definitions.some(item => item.kind === 'skill' && item.extension_id.startsWith('native-skill-')));
  const stdio = result.definitions.find(item => item.display_name === 'stdio-safe');
  assert.equal(stdio.mcp.transport, 'stdio');
  assert.deepEqual(stdio.mcp.env, { API_TOKEN: 'API_TOKEN' });
  assert.equal(result.definitions.some(item => item.display_name === 'stdio-literal'), false);
  const http = result.definitions.find(item => item.display_name === 'http-safe');
  assert.equal(http.mcp.bearer_token_env, 'MCP_TOKEN');
  assert.deepEqual(http.mcp.headers_env, { 'X-Api-Key': 'API_KEY' });
  assert.ok(result.skipped.some(item => item.name === 'stdio-literal'));
  assert.ok(!JSON.stringify(result).includes('literal-secret-value'), 'literal secrets never leave the native config');
});
