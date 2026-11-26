import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, writeFile, readFile, rm } from 'node:fs/promises';
import path from 'node:path';
import os from 'node:os';
import { ExtensionControl } from '../extension-control.mjs';
import { extensionCatalog, loadExtensionDefinitions, selectExtensions, saveExtensions, extensionConfigVersion } from '../extensions.mjs';
import { normalizeSharedMcp, sharedDefinitions, sharedExtensionId, writeSharedMcpCache, readSharedMcpCache,
  combinedSecretNames, normalizeSharedBindings, sharedBindingsVersion, saveSharedBindings } from '../shared-mcp.mjs';

const ids = Array.from({ length: 7 }, (_, index) => `00000000-0000-4000-8000-${String(index + 1).padStart(12, '0')}`);
const [mcpId, teamId, hubId, connectorId, instanceId, otherId] = ids;
const http = (version = 1) => ({ mcp_id: mcpId, team_id: teamId, version, extension_id: sharedExtensionId(mcpId, version),
  display_name: 'Fixed shared docs', description: 'Fixed synthetic definition', mcp: { transport: 'http',
    url: 'https://example.invalid/mcp', command: null, args: [], bearer_token_env: 'FIXTURE_SHARED_TOKEN', headers_env: {}, env: {} } });
const stdio = () => ({ ...http(), mcp: { transport: 'stdio', url: null, command: null, args: ['--stdio'], bearer_token_env: null, headers_env: {}, env: { FIXTURE_KEY: 'FIXTURE_KEY' } } });

test('shared definitions normalize native DTO null fields and stable versioned identities without local re-registration', async () => {
  const [normalized] = normalizeSharedMcp([http()]);
  assert.equal(normalized.extension_id, sharedExtensionId(mcpId, 1));
  assert.equal(normalized.mcp.url, 'https://example.invalid/mcp');
  assert.equal(Object.hasOwn(normalized.mcp, 'command'), false);
  const definitions = await loadExtensionDefinitions(sharedDefinitions([http()]));
  assert.equal(extensionCatalog(definitions, true).entries[0].extension_id, http().extension_id);
  assert.equal(JSON.stringify(extensionCatalog(definitions, true)).includes('FIXTURE_SHARED_TOKEN'), false);
  for (const bad of [{ ...http(), extension_id: 'shared-mcp-wrong-v1' }, { ...http(), team_id: 'wrong' },
    { ...http(), mcp: { ...http().mcp, bearer_token_env: 'HARNESSHUB_TOKEN' } }]) {
    assert.throws(() => normalizeSharedMcp([bad]));
  }
  assert.throws(() => normalizeSharedMcp([http(), { ...http(), mcp_id: otherId, team_id: otherId, extension_id: sharedExtensionId(otherId, 1) }]));
  assert.throws(() => normalizeSharedMcp([http()], { protectedNames: ['FIXTURE_SHARED_TOKEN'] }));
});

test('portable stdio can be listed unbound, and a stable per-ID local binding changes its definition revision', async () => {
  const unbound = sharedDefinitions([stdio()]);
  assert.equal(unbound[0].mcp.command, null);
  const firstCommand = path.join(os.tmpdir(), 'fixture-mcp-one');
  const secondCommand = path.join(os.tmpdir(), 'fixture-mcp-two');
  const first = await loadExtensionDefinitions(sharedDefinitions([stdio()], { [mcpId]: firstCommand }));
  const second = await loadExtensionDefinitions(sharedDefinitions([stdio()], { [mcpId]: secondCommand }));
  assert.equal(first[0].extension_id, second[0].extension_id);
  assert.notEqual(first[0].definition_version, second[0].definition_version);
  assert.throws(() => normalizeSharedBindings({ [mcpId]: 'relative-command' }));
  if (process.platform !== 'win32') assert.equal(sharedDefinitions([{ ...stdio(), mcp: { ...stdio().mcp, command: 'C:\\fixture\\server.exe' } }])[0].mcp.command, null);
});

test('selection snapshots tolerate unrelated catalog changes and reject selected updates, withdrawals or binding changes', async () => {
  const first = await loadExtensionDefinitions(sharedDefinitions([http()]));
  const originalCatalog = extensionCatalog(first, true);
  const snapshot = { catalog_version: originalCatalog.version, extension_ids: [http().extension_id],
    definition_versions: { [http().extension_id]: first[0].definition_version } };
  const extra = { ...http(), mcp_id: otherId, extension_id: sharedExtensionId(otherId, 1) };
  const second = await loadExtensionDefinitions(sharedDefinitions([http(), extra]));
  assert.equal(selectExtensions(second, snapshot, extensionCatalog(second, true).version).length, 1);
  assert.throws(() => selectExtensions(second, { ...snapshot, definition_versions: undefined }, extensionCatalog(second, true).version), { code: 'EXTENSIONS_CATALOG_CHANGED' });
  const updated = await loadExtensionDefinitions(sharedDefinitions([http(2)]));
  assert.throws(() => selectExtensions(updated, snapshot, extensionCatalog(updated, true).version), { code: 'EXTENSIONS_CATALOG_CHANGED' });
  assert.throws(() => selectExtensions([], snapshot, extensionCatalog([], true).version), { code: 'EXTENSIONS_CATALOG_CHANGED' });
  assert.deepEqual(selectExtensions(second, { catalog_version: originalCatalog.version, extension_ids: [], definition_versions: {} }, extensionCatalog(second, true).version), []);
  assert.throws(() => selectExtensions(first, { ...snapshot, definition_versions: { ...snapshot.definition_versions, extra: 'a'.repeat(64) } }, originalCatalog.version), { code: 'EXTENSIONS_CATALOG_CHANGED' });
});

test('sync opts in, fetches the team library and re-publishes the merged catalog before becoming synced', async () => {
  const calls = [], changed = [];
  const control = new ExtensionControl([], { onChange: definitions => changed.push(definitions) });
  control.configure(true, hubId, true, true);
  const hub = { post: async (url, body) => {
    calls.push(structuredClone(body));
    return { connector_id: connectorId, receiver_instance_id: instanceId, catalog: body.catalog, online: true, shared_mcp: [http()] };
  } };
  await control.sync({ hub, instanceId, renew: async () => true });
  assert.equal(calls.length, 2);
  assert.equal(calls[0].include_shared_mcp, true);
  assert.equal(calls[0].catalog.entries.length, 0);
  assert.equal(calls[1].catalog.entries[0].extension_id, http().extension_id);
  assert.equal(control.synced, true);
  assert.ok(changed.at(-1).some(entry => entry.shared_mcp_id === mcpId));
  control.configure(true, otherId, true, false);
  assert.equal(control.definitions.length, 0);
  calls.length = 0;
  await control.sync({ hub: { post: async (url, body) => { calls.push(body); return { connector_id: otherId,
    receiver_instance_id: instanceId, catalog: body.catalog, online: true }; } }, instanceId, renew: async () => true });
  assert.equal(calls[0].include_shared_mcp, undefined);
  assert.equal(control.catalog.entries.length, 0);
});

async function cacheFixture(t) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-shared-cache-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const stateDir = path.join(root, 'state'), configFile = path.join(root, 'config.json');
  await mkdir(stateDir);
  const config = { hub: { base_url: 'http://127.0.0.1:45617', token_env: 'FIXTURE_HUB_AUTH' }, codex: {}, state_dir: stateDir };
  await writeFile(configFile, JSON.stringify(config));
  await writeFile(path.join(root, 'token.env'), 'FIXTURE_HUB_AUTH=SYNTHETIC_HUB_AUTH\n');
  await writeFile(path.join(stateDir, 'state.json'), JSON.stringify({ hubInstanceId: hubId, bindings: { fixed: { connectorId } } }));
  await writeSharedMcpCache({ stateDir, hubUrl: config.hub.base_url, hubInstanceId: hubId, connectorId, sharedMcp: [http()], configFile });
  return { root, stateDir, configFile, config };
}

test('non-secret shared cache fences Hub URL, instance, connector and installed authentication changes', async t => {
  const f = await cacheFixture(t);
  assert.equal((await readSharedMcpCache(f.config, { configFile: f.configFile })).length, 1);
  assert.deepEqual(await combinedSecretNames(f.config, { configFile: f.configFile }), ['FIXTURE_SHARED_TOKEN']);
  assert.deepEqual(await readSharedMcpCache({ ...f.config, hub: { ...f.config.hub, base_url: 'http://127.0.0.1:45618' } }, { configFile: f.configFile }), []);
  assert.deepEqual(await readSharedMcpCache(f.config, { configFile: f.configFile, hubInstanceId: otherId }), []);
  assert.deepEqual(await readSharedMcpCache(f.config, { configFile: f.configFile, connectorId: otherId }), []);
  const cached = await readFile(path.join(f.stateDir, 'shared-mcp-catalog.json'), 'utf8');
  assert.equal(cached.includes('SYNTHETIC_HUB_AUTH'), false);
  await writeFile(path.join(f.root, 'token.env'), 'FIXTURE_HUB_AUTH=SYNTHETIC_ROTATED_HUB_AUTH\n');
  assert.deepEqual(await combinedSecretNames(f.config, { configFile: f.configFile }), []);
});

test('a token selector change in the same untouched env file rejects the previous connector cache', async t => {
  const f = await cacheFixture(t);
  const authFile = path.join(f.root, 'token.env');
  await writeFile(authFile, 'FIXTURE_HUB_AUTH=SYNTHETIC_A\nFIXTURE_OTHER_AUTH=SYNTHETIC_B\n');
  await writeSharedMcpCache({ stateDir: f.stateDir, hubUrl: f.config.hub.base_url, hubInstanceId: hubId, connectorId,
    sharedMcp: [http()], configFile: f.configFile });
  assert.equal((await readSharedMcpCache(f.config, { configFile: f.configFile })).length, 1);
  const updated = { ...f.config, hub: { ...f.config.hub, token_env: 'FIXTURE_OTHER_AUTH' } };
  await writeFile(f.configFile, JSON.stringify(updated));
  assert.deepEqual(await readSharedMcpCache(updated, { configFile: f.configFile }), []);
  assert.deepEqual(await combinedSecretNames(updated, { configFile: f.configFile }), []);
});

test('an active connector never re-labels its cache after the on-disk authentication source changes', async t => {
  const f = await cacheFixture(t);
  const control = new ExtensionControl([], { stateDir: f.stateDir, configFile: f.configFile, hubUrl: f.config.hub.base_url,
    authReferences: { tokenEnv: 'FIXTURE_HUB_AUTH', credentialEnv: 'HARNESSHUB_RECEIVER_CREDENTIAL' } });
  control.configure(true, hubId, true, true);
  const options = { instanceId, renew: async () => true, hub: { post: async (url, body) => ({ receiver_instance_id: instanceId,
    connector_id: connectorId, catalog: body.catalog, online: true, shared_mcp: [http()] }) } };
  await control.sync(options);
  assert.equal((await readSharedMcpCache(f.config, { configFile: f.configFile })).length, 1);
  await writeFile(path.join(f.root, 'token.env'), 'FIXTURE_HUB_AUTH=SYNTHETIC_REPLACED_AUTH\n');
  await control.sync(options);
  assert.deepEqual(await readSharedMcpCache(f.config, { configFile: f.configFile }), []);
  control.configure(true, hubId, true, false);
  await control.sync({ ...options, hub: { post: async (url, body) => ({ receiver_instance_id: instanceId,
    connector_id: connectorId, catalog: body.catalog, online: true }) } });
  assert.deepEqual(await readSharedMcpCache(f.config, { configFile: f.configFile }), []);
});

test('one local custom Hub credential conflict excludes only that shared definition on that receiver', async () => {
  const safe = { ...http(), mcp_id: otherId, extension_id: sharedExtensionId(otherId, 1), mcp: { ...http().mcp, bearer_token_env: 'FIXTURE_SAFE_KEY' } };
  const control = new ExtensionControl([], { protectedNames: ['FIXTURE_SHARED_TOKEN'] });
  control.configure(true, hubId, true, true);
  await control.sync({ instanceId, renew: async () => true, hub: { post: async (url, body) => ({ receiver_instance_id: instanceId,
    connector_id: connectorId, catalog: body.catalog, online: true, shared_mcp: [http(), safe] }) } });
  assert.deepEqual(control.catalog.entries.map(item => item.extension_id), [safe.extension_id]);
  assert.equal(control.synced, true);
});

test('local command binding CAS preserves shared library ownership and unrelated configuration', async t => {
  const f = await cacheFixture(t);
  const command = path.join(f.root, 'fixture-server');
  await saveSharedBindings(f.configFile, { [mcpId]: command }, sharedBindingsVersion({}));
  const saved = JSON.parse(await readFile(f.configFile, 'utf8'));
  assert.deepEqual(saved.hub, f.config.hub);
  assert.deepEqual(saved.shared_mcp_bindings, { [mcpId]: command });
  assert.equal(saved.extensions, undefined);
  await assert.rejects(saveSharedBindings(f.configFile, {}, sharedBindingsVersion({})), { status: 409 });
  await assert.rejects(saveExtensions(f.configFile, sharedDefinitions([http()]), extensionConfigVersion([])), { code: 'EXTENSIONS_INVALID' });
});

test('the receiver state directory follows each harness section, Claude Code included', async () => {
  const { stateDirOf } = await import('../shared-mcp.mjs');
  assert.equal(stateDirOf({ claude: { home: '/srv/claude-home' } }), path.join('/srv/claude-home', 'connector-state'));
  assert.equal(stateDirOf({ codex: { home: '/srv/codex' } }), path.join('/srv/codex', 'connector-state'));
  assert.equal(stateDirOf({ state_dir: '/srv/explicit', claude: { home: '/srv/claude-home' } }), '/srv/explicit');
});
