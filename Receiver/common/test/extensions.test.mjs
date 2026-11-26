import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, mkdir, writeFile, readFile, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { normalizeExtensions, publicExtensionEntries, extensionCatalog, extensionConfigVersion, loadExtensionDefinitions, saveExtensions, extensionSecretNames } from '../extensions.mjs';
import { ExtensionControl, failedExtensionReceipt } from '../extension-control.mjs';

const definition = { extension_id: 'fixture.docs', kind: 'mcp', display_name: '固定示例',
  mcp: { transport: 'http', url: 'https://example.invalid/mcp', bearer_token_env: 'FIXTURE_TOKEN', headers_env: { 'X-Key': 'FIXTURE_KEY' } } };

test('extension catalog reveals only metadata and a reference-only definition digest', async () => {
  const loaded = await loadExtensionDefinitions([definition]);
  const entries = publicExtensionEntries(loaded);
  assert.deepEqual(Object.keys(entries[0]).sort(), ['definition_version', 'display_name', 'extension_id', 'kind']);
  assert.match(entries[0].definition_version, /^[a-f0-9]{64}$/);
  const first = extensionCatalog(loaded, true);
  assert.notEqual(first.version, extensionCatalog(loaded, false).version);
  assert.notEqual(first.version, extensionCatalog(await loadExtensionDefinitions([{ ...definition, mcp: { ...definition.mcp, bearer_token_env: 'OTHER_TOKEN' } }]), true).version);
  assert.equal(JSON.stringify(first).includes('FIXTURE_TOKEN'), false);
  assert.equal(JSON.stringify(first).includes('example.invalid'), false);
  assert.equal(extensionCatalog([...loaded].reverse(), true).version, first.version);
});

test('invalid definitions and plaintext credential slots fail without reflecting their source', () => {
  for (const update of [
    { extension_id: 'Hub' }, { extension_id: 'harnesshub' }, { extension_id: 'bad\n' }, { display_name: '\ud800' },
    { definition_version: 'a'.repeat(64) + '\n' },
    { mcp: { transport: 'http', url: 'https://user:SYNTHETIC_SECRET@example.invalid/mcp' } },
    { mcp: { transport: 'http', url: 'https://example.invalid/mcp?token=SYNTHETIC_SECRET' } },
    { mcp: { ...definition.mcp, token: 'SYNTHETIC_SECRET' } },
    { mcp: { ...definition.mcp, bearer_token_env: 'SYNTHETIC SECRET' } },
    { mcp: { ...definition.mcp, bearer_token_env: 'FIXTURE_TOKEN\n' } },
    { mcp: { ...definition.mcp, headers_env: { 'X-Key\n': 'FIXTURE_TOKEN' } } },
    { mcp: { ...definition.mcp, bearer_token_env: 'HARNESSHUB_TOKEN' } },
    { mcp: { ...definition.mcp, bearer_token_env: 'PATH' } },
  ]) assert.throws(() => normalizeExtensions([{ ...definition, ...update }]), error => error.code === 'EXTENSIONS_INVALID' && !error.message.includes('SYNTHETIC_SECRET'));
  assert.throws(() => normalizeExtensions([definition, definition]), { code: 'EXTENSIONS_INVALID' });
});

test('extension secrets only include registered reference names and cannot reuse protected Hub credentials', () => {
  assert.deepEqual(extensionSecretNames([definition]), ['FIXTURE_KEY', 'FIXTURE_TOKEN']);
  assert.throws(() => extensionSecretNames([definition], ['FIXTURE_TOKEN']), { code: 'EXTENSIONS_INVALID' });
});

test('Skill IO paths belong to the receiver platform and can never silently resolve to the current directory', () => {
  const definition = value => ({ extension_id: 'fixed-skill', kind: 'skill', display_name: 'Fixed', skill: { path: value } });
  assert.throws(() => normalizeExtensions([definition('relative/SKILL.md')]), { code: 'EXTENSIONS_INVALID' });
  if (process.platform !== 'win32') assert.throws(() => normalizeExtensions([definition('C:\\fixture\\SKILL.md')]), { code: 'EXTENSIONS_INVALID' });
});

test('Skill resources are included in the immutable definition revision', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-extension-definition-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  await mkdir(path.join(root, 'references'));
  await writeFile(path.join(root, 'SKILL.md'), 'Fixed synthetic skill.');
  await writeFile(path.join(root, 'references', 'sample.txt'), 'fixed resource one');
  const definitions = [{ extension_id: 'fixture.skill', kind: 'skill', display_name: 'Skill', skill: { path: path.join(root, 'SKILL.md') } }];
  const first = await loadExtensionDefinitions(definitions);
  await writeFile(path.join(root, 'references', 'sample.txt'), 'fixed resource two');
  const second = await loadExtensionDefinitions(definitions);
  assert.notEqual(first[0].definition_version, second[0].definition_version);
  assert.notEqual(extensionCatalog(first, true).version, extensionCatalog(second, true).version);
});

test('extension CAS save preserves model and credential references and rejects stale writers', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-extension-save-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const file = path.join(root, 'config.json');
  await writeFile(file, JSON.stringify({ hub: { token_env: 'FIXTURE_HUB_TOKEN' }, codex: { model: 'fixed' }, models: [{ fixed: true }] }));
  const version = extensionConfigVersion([]);
  await saveExtensions(file, [definition], version);
  await assert.rejects(saveExtensions(file, [], version), { code: 'EXTENSIONS_CONFLICT', status: 409 });
  const saved = JSON.parse(await readFile(file, 'utf8'));
  assert.deepEqual(saved.hub, { token_env: 'FIXTURE_HUB_TOKEN' });
  assert.equal(saved.codex.model, 'fixed');
  assert.deepEqual(saved.models, [{ fixed: true }]);
  assert.equal(saved.extensions.length, 1);
});

test('extension sync gates old Hubs and fences stale acknowledgements; failed selection is not claimed actual', async () => {
  const control = new ExtensionControl(await loadExtensionDefinitions([definition]));
  const requests = [];
  const hub = { post: async (url, body) => { requests.push({ url, body }); return { receiver_instance_id: body.receiver_instance_id,
    connector_id: '00000000-0000-4000-8000-000000000001', catalog: body.catalog, online: true }; } };
  const options = { hub, instanceId: '00000000-0000-4000-8000-000000000002', renew: async () => true };
  await control.sync(options);
  assert.equal(requests.length, 0);
  control.configure(true, 'fixed-hub', true);
  await control.sync(options);
  assert.equal(control.synced, true);
  assert.equal(requests[0].body.catalog.exclusive_selection, true);
  hub.post = async (url, body) => { control.configure(true, 'replaced-hub', true); return { receiver_instance_id: body.receiver_instance_id,
    connector_id: '00000000-0000-4000-8000-000000000001', catalog: body.catalog, online: true }; };
  await assert.rejects(control.sync(options), { code: 'EXTENSIONS_UNCONFIRMED' });
  assert.equal(control.synced, false);
  const failed = failedExtensionReceipt({ catalog_version: 'a'.repeat(64), extension_ids: ['fixture.docs'] }, { code: 'EXTENSIONS_UNSUPPORTED' });
  assert.deepEqual(failed.extension_ids, ['fixture.docs']);
  assert.equal(failed.state, 'failed');
});

test('Claude Code credentials can never be borrowed as extension references', async () => {
  const { normalizeExtensions } = await import('../extensions.mjs');
  for (const name of ['HARNESSHUB_CLAUDE_TOKEN', 'CLAUDE_CONFIG_DIR', 'CLAUDE_CODE_OAUTH_TOKEN']) {
    assert.throws(() => normalizeExtensions([{ extension_id: 'x', kind: 'mcp', display_name: 'X',
      mcp: { transport: 'http', url: 'https://example.invalid/mcp', bearer_token_env: name, headers_env: {} } }]), { code: 'EXTENSIONS_INVALID' });
  }
});
