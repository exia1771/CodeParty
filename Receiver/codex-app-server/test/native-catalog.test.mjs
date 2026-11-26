import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { catalogModels, listCodexModels } from '../src/native/catalog.mjs';
import { normalizeNativeModels } from '../../common/native-harness.mjs';

const fixture = fileURLToPath(new URL('./fixtures/fake-codex.mjs', import.meta.url));

test('Codex catalog entries map to the shared model shape; hidden models stay, flagged', () => {
  const models = catalogModels([
    { model: 'gpt-fixed', displayName: 'Fixed', isDefault: true, supportedReasoningEfforts: [{ reasoningEffort: 'low' }, { reasoningEffort: 'high' }] },
    { model: 'gpt-hidden', hidden: true, supportedReasoningEfforts: [] },
    { model: 'gpt-plain' },
    null,
  ]);
  assert.deepEqual(models, [
    { model_id: 'gpt-fixed', display_name: 'Fixed', provider: null, reasoning_efforts: ['low', 'high'], current: true },
    { model_id: 'gpt-hidden', display_name: 'gpt-hidden', provider: null, reasoning_efforts: [], hidden: true },
    { model_id: 'gpt-plain', display_name: 'gpt-plain', provider: null, reasoning_efforts: [] },
  ]);
  assert.equal(normalizeNativeModels({ models }).models[1].hidden, true, 'the flag survives normalization');
});

test('listing reads model speeds and the new-thread default without opening a thread', async t => {
  const dir = await mkdtemp(join(tmpdir(), 'hh-codex-catalog-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const audit = join(dir, 'audit.jsonl');
  const result = await listCodexModels({ executable: process.execPath, home: join(dir, 'home'), workspace: join(dir, 'workspace') },
    { hubUrl: 'http://127.0.0.1:65500', runtimeOptions: { args: [fixture, 'settings-speed-catalog', audit] } });
  assert.deepEqual(normalizeNativeModels(result), {
    service_tier: 'ultrafast',
    models: [{ model_id: 'synthetic-model', display_name: 'synthetic-model', provider: null, reasoning_efforts: ['medium', 'high'],
      service_tiers: ['fast', 'ultrafast'], default_service_tier: 'default' }],
  });
  const methods = (await readFile(audit, 'utf8')).trim().split('\n').map(line => JSON.parse(line).method);
  assert.ok(methods.includes('model/list'));
  assert.ok(methods.includes('config/read'));
  assert.equal(methods.some(method => /^thread\/|^turn\//.test(method ?? '')), false);
});
