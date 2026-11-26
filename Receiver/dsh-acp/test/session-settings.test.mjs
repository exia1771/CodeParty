import test from 'node:test';
import assert from 'node:assert/strict';
import { applySessionSettings } from '../src/session-settings.mjs';

const model = (value = 'before') => ({ id: 'model', type: 'select', currentValue: value,
  options: [{ group: 'synthetic', options: ['before', 'after'].map(value => ({ value, name: value })) }] });
const effort = (value = '', values = ['', 'low']) => ({ id: 'reasoning_effort', type: 'select', currentValue: value,
  options: values.map(value => ({ value, name: value || 'Default' })) });
const errorCode = code => error => error.code === code && error.message === code;

test('inherit does not need configOptions or call a native setter', async () => {
  assert.equal(await applySessionSettings({ request() { assert.fail(); } }, 's', null, { model: null, reasoningEffort: null }), null);
});

test('model is set before effort and effort is checked against the updated model enumeration', async () => {
  const calls = [];
  const peer = { async request(method, params) {
    calls.push([method, params]);
    return { configOptions: [model('after'), effort(params.configId === 'model' ? '' : 'high', ['', 'high'])] };
  } };
  const result = await applySessionSettings(peer, 'resumed-session', [model(), effort()], { model: 'after', reasoningEffort: 'high' });
  assert.deepEqual(calls, [
    ['session/set_config_option', { sessionId: 'resumed-session', configId: 'model', value: 'after' }],
    ['session/set_config_option', { sessionId: 'resumed-session', configId: 'reasoning_effort', value: 'high' }],
  ]);
  assert.equal(result[1].currentValue, 'high');
});

test('explicit empty effort is sent even when native current value is already the default', async () => {
  let calls = 0;
  await applySessionSettings({ async request(method, params) {
    calls++;
    assert.equal(params.value, '');
    return { configOptions: [effort()] };
  } }, 's', [effort()], { reasoningEffort: '' });
  assert.equal(calls, 1);
});

test('live effort change skips the configured model and still checks it in the native reply', async () => {
  const calls = [];
  const peer = { async request(_method, params) {
    calls.push(params.configId);
    return { configOptions: [model('after'), effort('low')] };
  } };
  const settings = { model: 'after', reasoningEffort: 'low' };
  await applySessionSettings(peer, 's', [model('after'), effort()], settings, { skipUnchanged: true });
  assert.deepEqual(calls, ['reasoning_effort']);
  await assert.rejects(applySessionSettings({ async request() { return { configOptions: [model(), effort('low')] }; } },
    's', [model('after'), effort()], settings, { skipUnchanged: true }), errorCode('RUNTIME_SETTINGS_UNCONFIRMED'));
});

for (const [name, options, code] of [
  ['absent selectors', null, 'RUNTIME_SETTINGS_UNSUPPORTED'],
  ['missing requested selector', [effort()], 'RUNTIME_SETTINGS_UNSUPPORTED'],
  ['unoffered desired value', [model('before')], 'RUNTIME_SETTINGS_INVALID'],
  ['duplicate selector IDs', [model(), model()], 'RUNTIME_SETTINGS_UNCONFIRMED'],
  ['unknown selector type', [{ ...model(), type: 'text' }], 'RUNTIME_SETTINGS_UNCONFIRMED'],
  ['current outside enumeration', [{ ...model(), currentValue: 'missing' }], 'RUNTIME_SETTINGS_UNCONFIRMED'],
  ['mixed groups and values', [{ ...model(), options: [...model().options, { value: 'flat' }] }], 'RUNTIME_SETTINGS_UNCONFIRMED'],
  ['duplicate value IDs', [{ ...model(), options: [{ value: 'before' }, { value: 'before' }] }], 'RUNTIME_SETTINGS_UNCONFIRMED'],
]) test(`rejects ${name} before any native application`, async () => {
  await assert.rejects(applySessionSettings({ request() { assert.fail(); } }, 's', options,
    { model: name === 'unoffered desired value' ? 'missing' : 'after' }), errorCode(code));
});

for (const [name, response] of [
  ['missing response', undefined], ['missing selectors', {}],
  ['clamped model', { configOptions: [model()] }], ['omitted model', { configOptions: [effort()] }],
]) test(`does not confirm ${name}`, async () => {
  await assert.rejects(applySessionSettings({ async request() { return response; } }, 's', [model()], { model: 'after' }),
    error => ['RUNTIME_SETTINGS_UNSUPPORTED', 'RUNTIME_SETTINGS_UNCONFIRMED'].includes(error.code));
});

test('native setting errors cannot expose native text', async () => {
  await assert.rejects(applySessionSettings({ async request() { throw new Error('SYNTHETIC_PRIVATE'); } },
    's', [model()], { model: 'after' }), errorCode('RUNTIME_SETTINGS_FAILED'));
});

test('effort application cannot silently revert an explicitly requested model', async () => {
  await assert.rejects(applySessionSettings({ async request(method, params) {
    return { configOptions: [model(params.configId === 'model' ? 'after' : 'before'), effort('low')] };
  } }, 's', [model(), effort()], { model: 'after', reasoningEffort: 'low' }), errorCode('RUNTIME_SETTINGS_UNCONFIRMED'));
});

test('a model without reasoning does not inherit an unverified explicit effort', async () => {
  let calls = 0;
  await assert.rejects(applySessionSettings({ async request() { calls++; return { configOptions: [model('after')] }; } },
    's', [model(), effort()], { model: 'after', reasoningEffort: 'low' }), errorCode('RUNTIME_SETTINGS_UNSUPPORTED'));
  assert.equal(calls, 1);
});

const nativeModels = (values, currentValue = values[0]) => ({ id: 'model', type: 'select', currentValue,
  options: values.map(value => ({ value, name: value })) });

test('provider/model JSON whitespace from CLI configuration resolves to the native value ID', async () => {
  const native = '["deepseek-official","deepseek-flash"]';
  const calls = [];
  await applySessionSettings({ async request(method, params) {
    calls.push(params);
    return { configOptions: [nativeModels([native]), effort(params.configId === 'model' ? '' : 'high', ['', 'high'])] };
  } }, 's', [nativeModels([native]), effort()], {
    model: '["deepseek-official", "deepseek-flash"]', reasoningEffort: 'high',
  });
  assert.deepEqual(calls.map(call => [call.configId, call.value]), [['model', native], ['reasoning_effort', 'high']]);
});

test('equivalent JSON uses the offered original spelling rather than a synthesized value', async () => {
  const native = ' [ "provider", "model" ] ';
  await applySessionSettings({ async request(_method, params) {
    assert.equal(params.value, native);
    return { configOptions: [nativeModels([native])] };
  } }, 's', [nativeModels([native])], { model: '["pro\\u0076ider","model"]' });
});

test('exact native value IDs take precedence over equivalent JSON alternatives', async () => {
  const native = '["provider","model"]', alternate = '["provider", "model"]';
  await applySessionSettings({ async request(_method, params) {
    assert.equal(params.value, alternate);
    return { configOptions: [nativeModels([native, alternate], alternate)] };
  } }, 's', [nativeModels([native, alternate])], { model: alternate });
});

test('ambiguous equivalent JSON alternatives are not guessed', async () => {
  await assert.rejects(applySessionSettings({ request() { assert.fail(); } }, 's',
    [nativeModels(['["provider","model"]', '["provider", "model"]'])],
    { model: ' [ "provider", "model" ] ' }), errorCode('RUNTIME_SETTINGS_UNCONFIRMED'));
});

for (const requested of ['["provider", "other"]', '["other", "model"]', '["provider","model","extra"]',
  '["provider",1]', '{"provider":"provider","model":"model"}', ' model ', 'MODEL', '[invalid']) {
  test(`does not reinterpret an unoffered model ${requested}`, async () => {
    await assert.rejects(applySessionSettings({ request() { assert.fail(); } }, 's',
      [nativeModels(['["provider","model"]', 'model'])], { model: requested }), errorCode('RUNTIME_SETTINGS_INVALID'));
  });
}

test('equivalent JSON spelling does not normalize reasoning effort IDs', async () => {
  await assert.rejects(applySessionSettings({ request() { assert.fail(); } }, 's',
    [effort('["provider","model"]', ['["provider","model"]'])],
    { reasoningEffort: '["provider", "model"]' }), errorCode('RUNTIME_SETTINGS_INVALID'));
});

test('a normalized model selection still verifies the native response', async () => {
  await assert.rejects(applySessionSettings({ async request() {
    return { configOptions: [nativeModels(['["provider","before"]', '["provider","after"]'])] };
  } }, 's', [nativeModels(['["provider","before"]', '["provider","after"]'])],
    { model: '["provider", "after"]' }), errorCode('RUNTIME_SETTINGS_UNCONFIRMED'));
});
