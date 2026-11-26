import { test } from 'node:test';
import assert from 'node:assert/strict';
import { nativeModelValue, parseNativeModelValue, providerCatalogModels } from '../src/model-provider.mjs';

test('only the exact DSH [provider, model] value is split into a provider', () => {
  assert.deepEqual(parseNativeModelValue('["deepseek-official","deepseek-v4"]'), { provider: 'deepseek-official', model_id: 'deepseek-v4' });
  assert.deepEqual(parseNativeModelValue('["提供方","模型"]'), { provider: '提供方', model_id: '模型' });
  for (const value of ['deepseek-v4', '["provider"]', '["provider","model","extra"]', '[ "provider", "model" ]',
    '["","model"]', '["provider",""]', '["provider"," "]', '["provider\\n","model"]', '["provider",7]', null, 7]) {
    assert.equal(parseNativeModelValue(value), null, String(value));
  }
  assert.equal(nativeModelValue('deepseek-official', 'deepseek-v4'), '["deepseek-official","deepseek-v4"]');
  assert.equal(nativeModelValue(null, 'plain'), 'plain');
});

test('the catalog split leaves non-DSH opaque values untouched', () => {
  const models = [
    { model_id: '["alpha","shared"]', reasoning_efforts: ['high'] },
    { model_id: 'plain-model', reasoning_efforts: [] },
  ];
  const split = providerCatalogModels(models);
  assert.deepEqual(split, [
    { provider: 'alpha', model_id: 'shared', reasoning_efforts: ['high'] },
    { model_id: 'plain-model', reasoning_efforts: [] },
  ]);
  assert.equal(split[1], models[1]);
  assert.deepEqual(providerCatalogModels([]), []);
});
