import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { listAntigravityModels } from '../src/native/catalog.mjs';
import { normalizeNativeModels } from '../../common/native-harness.mjs';
import { FakeAcpPeer, defaultConfigOptions } from './fake-peer.mjs';

const hydrogen = 'gemini-4-hydrogen';
// agy 1.5.9 labels the xhigh value "Extra"; it rejects the literal value "extra".
const levels = ['low', 'medium', 'high', 'xhigh'];
const availableModels = [
  ...[...levels].reverse().map(level => ({ modelId: `${hydrogen}-${level}`, name: `Hydrogen (${level})` })),
  { modelId: 'gemini-3.1-pro-high', name: 'Pro (high)' },
  { modelId: 'gemini-3.1-pro-low', name: 'Pro (low)' },
];

function hydrogenConfig(model = 'gemini-3.1-pro', effort = 'low') {
  const options = defaultConfigOptions(model, effort);
  options.find(option => option.id === 'model').options = [
    { value: hydrogen, name: 'Hydrogen' }, { value: 'gemini-3.1-pro', name: 'Pro' },
  ];
  options.find(option => option.id === 'thought_level').options = (model === hydrogen ? levels : ['low', 'high'])
    .map(value => ({ value, name: value === 'xhigh' ? 'Extra' : value }));
  return options;
}

function hydrogenPeer() {
  const peer = new FakeAcpPeer({ configOptionsFactory: hydrogenConfig });
  const request = peer.request.bind(peer);
  peer.request = async (method, params) => {
    const result = await request(method, params);
    if (method === 'session/new') result.models.availableModels = availableModels;
    if (method === 'session/set_config_option' && params.configId === 'model') {
      const session = peer.sessions.get(params.sessionId);
      const effort = session.configOptions.find(option => option.id === 'thought_level').currentValue;
      session.configOptions = hydrogenConfig(params.value, effort);
      result.configOptions = structuredClone(session.configOptions);
    }
    return result;
  };
  return peer;
}

test('native model import retains Hydrogen xhigh (Extra) without adding it to other models', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-extra-catalog-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const peer = hydrogenPeer();
  const result = await listAntigravityModels({ home: dir, workspace: dir }, { runtimeOptions: { peer } });
  const { models } = normalizeNativeModels(result);
  assert.deepEqual(models.find(model => model.model_id === hydrogen).reasoning_efforts, levels);
  assert.deepEqual(models.find(model => model.model_id === 'gemini-3.1-pro').reasoning_efforts, ['low', 'high']);
  assert.equal(peer.closed, true);
  assert.equal(peer.requests.some(request => request.method === 'session/prompt'), false);
});

test('legacy catalog folds xhigh variants into their base model without config options', () => {
  const runtime = new NativeRuntime({});
  runtime.catalog = [...availableModels, { modelId: 'xhigh-only-xhigh', name: 'Extra only' }];
  const models = runtime.modelCatalog();
  assert.deepEqual(models.map(model => model.model_id), [hydrogen, 'gemini-3.1-pro', 'xhigh-only']);
  assert.deepEqual(models[0].reasoning_efforts, levels);
  assert.deepEqual(models[1].reasoning_efforts, ['low', 'high']);
  assert.deepEqual(models[2].reasoning_efforts, ['xhigh']);
});

test('Hydrogen can be selected with xhigh (Extra) and reconfigured while literal extra is rejected', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-extra-settings-'));
  const peer = hydrogenPeer();
  const runtime = new NativeRuntime({ home: dir, workspace: dir, peer });
  t.after(async () => { await runtime.stop(); await rm(dir, { recursive: true, force: true }); });
  await runtime.start();
  const initialDefault = runtime.readNativeModelDefault();
  assert.equal(initialDefault.model, 'gemini-3.1-pro');
  assert.equal(initialDefault.reasoningEffort, 'low');
  const id = await runtime.open({ cwd: dir, settings: { model: hydrogen, reasoningEffort: 'xhigh' } });
  assert.equal(runtime.threads.get(id).settings.model, hydrogen);
  assert.equal(runtime.threads.get(id).settings.reasoningEffort, 'xhigh');
  assert.deepEqual(runtime.readNativeModelDefault(), initialDefault, 'route selection must not replace the default');
  await runtime.reconfigure(id, { reasoningEffort: 'high' });
  await runtime.reconfigure(id, { reasoningEffort: 'xhigh' });
  assert.equal(runtime.threads.get(id).settings.reasoningEffort, 'xhigh');
  await assert.rejects(runtime.reconfigure(id, { reasoningEffort: 'extra' }), { code: 'ANTIGRAVITY_UNSUPPORTED' });
  await assert.rejects(runtime.reconfigure(id, { reasoningEffort: 'unavailable' }), { code: 'ANTIGRAVITY_UNSUPPORTED' });
});
