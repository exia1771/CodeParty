import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, readFile, readdir, rm, writeFile, stat } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createHash } from 'node:crypto';
import { configuredSettings, saveSettings, settingsVersion, validateSettings, normalizeModels, catalogOf } from '../runtime-settings.mjs';

test('provider catalogs use the v2 byte-length encoding and pair identity while null preserves v1', () => {
  const hash = text => createHash('sha256').update(text, 'utf8').digest('hex');
  assert.equal(catalogOf([{ provider: null, model_id: 'm', reasoning_efforts: ['high'] }]).version,
    hash('receiver-model-settings-v1\n1:1:m1:4:high'));
  const models = [{ provider: '乙', model_id: 'm', reasoning_efforts: ['high'] },
    { provider: 'a', model_id: 'm', reasoning_efforts: [] }, { model_id: 'm', reasoning_efforts: [] }];
  assert.equal(catalogOf(models).version, hash('receiver-model-settings-v2\n3:0:1:m0:1:a1:m0:3:乙1:m1:4:high'));
  assert.equal(catalogOf(models).version, catalogOf([...models].reverse()).version);
  assert.equal(normalizeModels([{ provider: null, model_id: 'm', reasoning_efforts: [] }])[0].provider, undefined);
  assert.throws(() => normalizeModels([...models, models[0]]));
  for (const provider of ['', ' ', 'x\n', '\ud800', 'x'.repeat(129), 1]) {
    assert.throws(() => normalizeModels([{ provider, model_id: 'm', reasoning_efforts: [] }]));
  }
});

test('native speed catalog uses the Hub v3 encoding and keeps the old hash without native speeds', () => {
  const models = [{ model_id: 'fixed-model', reasoning_efforts: ['high', 'low'] },
    { model_id: 'other-model', reasoning_efforts: [] }];
  const available = { provider: 'openai', speed_billing: 'chatgpt', models: [
    { model_id: 'fixed-model', service_tiers: ['ultrafast', 'fast', 'ultrafast', 'future'], default_service_tier: 'default' },
  ] };
  const expectedBytes = 'receiver-model-settings-v3\n7:chatgpt2:0:11:fixed-model2:4:high3:low2:4:fast9:ultrafast7:default0:11:other-model0:0:0:';
  assert.deepEqual(catalogOf(models, available), {
    version: createHash('sha256').update(expectedBytes, 'utf8').digest('hex'),
    speed_billing: 'chatgpt',
    models: [{ ...models[0], service_tiers: ['fast', 'ultrafast'], default_service_tier: 'default' }, models[1]],
  });
  assert.deepEqual(catalogOf(models, { ...available, models: [] }), catalogOf(models));
  const customProvider = [{ ...models[0], provider: 'custom' }];
  assert.deepEqual(catalogOf(customProvider, available), catalogOf(customProvider));
});

test('per-model limits are local, validated by adapter and versioned separately from the Hub catalog', () => {
  const model = { provider: 'p', model_id: 'm', reasoning_efforts: ['high'] };
  const row = { ...model, context_window_tokens: 400_000, auto_compact_token_limit: null };
  const config = { codex: {}, models: [row] };
  assert.deepEqual(configuredSettings(config, 'codex').models, [row]);
  assert.notEqual(settingsVersion(config, 'codex'), settingsVersion({ codex: {}, models: [model] }, 'codex'));
  assert.deepEqual(catalogOf([row]), catalogOf([model]));
  assert.throws(() => configuredSettings({ minimax: {}, models: [row] }, 'minimax'), { status: 400 });
  assert.throws(() => normalizeModels([{ ...model, context_window_tokens: 10 }], 'dsh'));
  for (const limit of [0, -2, '100', 1.5, Number.MAX_SAFE_INTEGER + 1]) {
    assert.throws(() => normalizeModels([{ ...row, context_window_tokens: limit }], 'codex'));
  }
});

test('saved settings preserve null inheritance and DSH explicit provider default', () => {
  assert.deepEqual(configuredSettings({ codex: {} }, 'codex'), { model: null, reasoning_effort: null });
  // Claude Code (claude section): Codex-like limits; unset = Claude's own default, never the literal alias.
  assert.deepEqual(configuredSettings({ claude: { model: 'sonnet', reasoning_effort: 'high' } }, 'claude'), { model: 'sonnet', reasoning_effort: 'high' });
  assert.throws(() => validateSettings({ model: 'default', reasoning_effort: null }, 'claude'), { status: 400 });
  assert.throws(() => validateSettings({ model: null, reasoning_effort: '' }, 'claude'), { status: 400 });
  assert.deepEqual(validateSettings({ model: '["provider","model"]', reasoning_effort: '' }, 'dsh'),
    { model: '["provider","model"]', reasoning_effort: '' });
  // MiniMax Code: same long model ids as DSH, but no explicit empty reasoning effort.
  assert.deepEqual(validateSettings({ model: 'm:minimax:M2:v:high', reasoning_effort: 'high' }, 'minimax'),
    { model: 'm:minimax:M2:v:high', reasoning_effort: 'high' });
  assert.equal(validateSettings({ model: 'x'.repeat(512), reasoning_effort: null }, 'minimax').model.length, 512);
  assert.throws(() => validateSettings({ model: 'x'.repeat(513), reasoning_effort: null }, 'minimax'), { status: 400 });
  assert.throws(() => validateSettings({ model: null, reasoning_effort: '' }, 'minimax'), { status: 400 });
  for (const values of [null, [], { model: null }, { model: '', reasoning_effort: null },
    { model: 'x', reasoning_effort: '' }, { model: 'x', reasoning_effort: 'high\n' },
    { model: 'x', reasoning_effort: 'high', api_key: 'fixed-fake-key' }, { model: {}, reasoning_effort: null }]) {
    assert.throws(() => validateSettings(values, 'codex'), { status: 400 });
  }
  assert.throws(() => validateSettings({ model: null, reasoning_effort: null }, 'other'), { status: 400 });
});

test('MiniMax context window is an instance setting protected by the model settings version', async t => {
  const directory = await mkdtemp(path.join(tmpdir(), 'runtime-context-window-'));
  t.after(() => rm(directory, { recursive: true, force: true }));
  const file = path.join(directory, 'config.json');
  const original = { minimax: { executable: 'mcode' } };
  await writeFile(file, JSON.stringify(original));
  const defaults = { model: null, reasoning_effort: null };
  const version = settingsVersion(original, 'minimax');
  await saveSettings(file, 'minimax', { ...defaults, context_window_tokens: 400_000 }, version);
  const saved = JSON.parse(await readFile(file, 'utf8'));
  assert.equal(configuredSettings(saved, 'minimax').context_window_tokens, 400_000);
  await assert.rejects(saveSettings(file, 'minimax', { ...defaults, context_window_tokens: null }, version), { status: 409 });
  await saveSettings(file, 'minimax', { ...defaults, context_window_tokens: null });
  assert.equal(configuredSettings(JSON.parse(await readFile(file, 'utf8')), 'minimax').context_window_tokens, null);
  assert.throws(() => validateSettings({ ...defaults, context_window_tokens: 1_000_000 }, 'antigravity'), { status: 400 });
  assert.throws(() => validateSettings({ ...defaults, auto_compact_token_limit: 300_000 }, 'minimax'), { status: 400 });
  assert.throws(() => validateSettings({ ...defaults, context_window_tokens: 0 }, 'minimax'), { status: 400 });
});

test('Codex context window and compaction threshold are saved and versioned independently', async t => {
  const directory = await mkdtemp(path.join(tmpdir(), 'runtime-codex-context-'));
  t.after(() => rm(directory, { recursive: true, force: true }));
  const file = path.join(directory, 'config.json');
  const codex = { model: null, reasoning_effort: null, context_window_tokens: 872_000, auto_compact_token_limit: 750_000 };
  await writeFile(file, JSON.stringify({ codex: {} }));
  await saveSettings(file, 'codex', codex, settingsVersion({ codex: {} }, 'codex'));
  const saved = JSON.parse(await readFile(file, 'utf8'));
  assert.deepEqual(configuredSettings(saved, 'codex'), codex);
  const version = settingsVersion(saved, 'codex');
  for (const key of ['context_window_tokens', 'auto_compact_token_limit']) {
    assert.notEqual(settingsVersion({ codex: { ...codex, [key]: null } }, 'codex'), version);
    assert.throws(() => validateSettings({ ...codex, [key]: 1.5 }, 'codex'), { status: 400 });
  }
  const inherited = { ...codex, context_window_tokens: null, auto_compact_token_limit: null };
  await saveSettings(file, 'codex', inherited, version);
  assert.deepEqual(configuredSettings(JSON.parse(await readFile(file, 'utf8')), 'codex'), inherited);
});

test('atomic save modifies only settings, limits permissions, and invalid input leaves the original intact', async () => {
  const directory = await mkdtemp(path.join(tmpdir(), 'runtime-settings-'));
  const file = path.join(directory, 'config.json');
  const original = { hub: { token_env: 'FIXED_TOKEN_ENV' }, codex: { home: '/fixed/home', model: null }, experimental: { note: 'fixed test' } };
  await writeFile(file, JSON.stringify(original), { mode: 0o644 });
  await saveSettings(file, 'codex', { model: 'fixed-model', reasoning_effort: 'high' });
  const saved = JSON.parse(await readFile(file, 'utf8'));
  assert.deepEqual(saved, { ...original, codex: { ...original.codex, model: 'fixed-model', reasoning_effort: 'high' } });
  if (process.platform !== 'win32') assert.equal((await stat(file)).mode & 0o777, 0o600);
  const before = await readFile(file, 'utf8');
  await assert.rejects(saveSettings(file, 'codex', { model: null, reasoning_effort: 'bad\n' }));
  assert.equal(await readFile(file, 'utf8'), before);
  await assert.rejects(saveSettings(file, 'dsh', { model: null, reasoning_effort: null }));
  assert.equal(await readFile(file, 'utf8'), before);
  assert.deepEqual(await readdir(directory), ['config.json']);
});

test('multiple models retain per-model effort choices and have a stable cross-language catalog hash', () => {
  const models = [{ model_id: 'test-模型', reasoning_efforts: ['high', '', 'medium'] }, { model_id: 'test-a', reasoning_efforts: [] }];
  assert.deepEqual(normalizeModels(models), [{ model_id: 'test-a', reasoning_efforts: [] }, { model_id: 'test-模型', reasoning_efforts: ['', 'high', 'medium'] }]);
  assert.equal(catalogOf(models).version, catalogOf([...models].reverse().map(model => ({ ...model, reasoning_efforts: [...model.reasoning_efforts].reverse() }))).version);
  assert.notEqual(catalogOf(models).version, catalogOf(models.slice(0, 1)).version);
  for (const invalidModels of [null, [{ model_id: 'x', reasoning_efforts: ['high', 'high'] }],
    [{ model_id: 'x', reasoning_efforts: [] }, { model_id: 'x', reasoning_efforts: ['high'] }],
    [{ model_id: 'x', reasoning_efforts: ['bad\n'] }], [{ model_id: '\ud800', reasoning_efforts: [] }],
    [{ model_id: 'x', reasoning_efforts: [], secret: 'synthetic' }]]) assert.throws(() => normalizeModels(invalidModels));
});

test('saving a model directory keeps initial defaults separate and legacy saves preserve the directory', async () => {
  const directory = await mkdtemp(path.join(tmpdir(), 'model-catalog-'));
  const file = path.join(directory, 'config.json');
  await writeFile(file, JSON.stringify({ codex: { model: 'default-model', reasoning_effort: 'low' }, hub: { token_env: 'FAKE_TOKEN' } }));
  const models = [{ model_id: 'model-b', reasoning_efforts: ['high'] }, { model_id: 'model-a', reasoning_efforts: ['high', 'medium'] }];
  await saveSettings(file, 'codex', { model: 'default-model', reasoning_effort: 'low', models });
  const saved = JSON.parse(await readFile(file, 'utf8'));
  assert.deepEqual(saved.models, normalizeModels(models));
  assert.equal(saved.codex.models, undefined);
  await saveSettings(file, 'codex', { model: 'other-default', reasoning_effort: null });
  assert.deepEqual(JSON.parse(await readFile(file, 'utf8')).models, saved.models);
  assert.deepEqual(configuredSettings(saved, 'codex').models, saved.models);
});

test('settings CAS rejects a stale editor without changing the saved directory or leaving lock files', async () => {
  const directory = await mkdtemp(path.join(tmpdir(), 'model-settings-cas-'));
  const file = path.join(directory, 'config.json');
  const original = { codex: { model: 'default', reasoning_effort: null }, hub: { token_env: 'FIXED_ENV' } };
  await writeFile(file, JSON.stringify(original));
  const version = settingsVersion(original, 'codex');
  assert.equal(version, settingsVersion({ ...original, hub: { token_env: 'OTHER_ENV' }, models: [] }, 'codex'));
  await saveSettings(file, 'codex', { model: 'new-default', reasoning_effort: 'high', models: [{ model_id: 'new-model', reasoning_efforts: [] }] }, version);
  const changed = await readFile(file, 'utf8');
  await assert.rejects(saveSettings(file, 'codex', { model: 'old-draft', reasoning_effort: null, models: [] }, version), { status: 409 });
  assert.equal(await readFile(file, 'utf8'), changed);
  assert.deepEqual(await readdir(directory), ['config.json']);
  // Legacy non-CAS clients remain supported and preserve an omitted directory.
  await saveSettings(file, 'codex', { model: 'legacy', reasoning_effort: null });
  assert.deepEqual(JSON.parse(await readFile(file, 'utf8')).models, [{ model_id: 'new-model', reasoning_efforts: [] }]);
});

test('invalid stored defaults can be repaired with their own version while concurrent CAS writers cannot both win', async () => {
  const directory = await mkdtemp(path.join(tmpdir(), 'model-settings-repair-'));
  const file = path.join(directory, 'config.json');
  const original = { dsh: { model: {}, reasoning_effort: null }, models: 'invalid' };
  await writeFile(file, JSON.stringify(original));
  const settings = { model: null, reasoning_effort: '', models: [] };
  const version = settingsVersion(original, 'dsh');
  const results = await Promise.allSettled([saveSettings(file, 'dsh', settings, version), saveSettings(file, 'dsh', settings, version)]);
  assert.equal(results.filter(item => item.status === 'fulfilled').length, 1);
  assert.equal(results.find(item => item.status === 'rejected').reason.status, 409);
  assert.deepEqual(configuredSettings(JSON.parse(await readFile(file, 'utf8')), 'dsh'), settings);
  assert.deepEqual(await readdir(directory), ['config.json']);
});

test('largest allowed Unicode directory stays below the 256 KiB transport limit', () => {
  const models = Array.from({ length: 32 }, (_, index) => ({ model_id: `${String(index).padStart(2, '0')}${'模'.repeat(510)}`,
    reasoning_efforts: Array.from({ length: 16 }, (_, level) => `${String(level).padStart(2, '0')}${'级'.repeat(62)}`) }));
  const settings = validateSettings({ model: null, reasoning_effort: null, models }, 'codex');
  const size = Buffer.byteLength(JSON.stringify(settings));
  assert.ok(size > 64 * 1024 && size < 256 * 1024);
  assert.throws(() => normalizeModels([...models, models[0]]));
  assert.throws(() => normalizeModels([{ model_id: 'm', reasoning_efforts: Array.from({ length: 17 }, (_, i) => String(i)) }]));
});

const pricesForSettings = [{ model_id: 'fixed-model', currency: 'USD', input_per_million: '1.250000',
  output_per_million: '2', cache_read_per_million: '0', cache_write_per_million: null }];

test('Codex summary preference persists, changes the settings version and survives older editors', async t => {
  const directory = await mkdtemp(path.join(tmpdir(), 'codex-summary-settings-'));
  t.after(() => rm(directory, { recursive: true, force: true }));
  const file = path.join(directory, 'config.json');
  const defaults = { model: null, reasoning_effort: null };
  let config = { codex: defaults };
  await writeFile(file, JSON.stringify(config));
  for (const enabled of [true, false]) {
    const version = settingsVersion(config, 'codex');
    await saveSettings(file, 'codex', { ...defaults, concurrent_reasoning_summaries: enabled }, version);
    await saveSettings(file, 'codex', defaults);
    config = JSON.parse(await readFile(file, 'utf8'));
    assert.notEqual(settingsVersion(config, 'codex'), version);
    assert.equal(configuredSettings(config, 'codex').concurrent_reasoning_summaries, enabled);
  }
  assert.throws(() => validateSettings({ ...defaults, concurrent_reasoning_summaries: null }, 'codex'), { status: 400 });
  assert.throws(() => validateSettings({ ...defaults, concurrent_reasoning_summaries: true }, 'claude'), { status: 400 });
});

test('Codex speed imports round-trip locally and omitted speed defaults survive CAS saves', async t => {
  const directory = await mkdtemp(path.join(tmpdir(), 'codex-speed-settings-'));
  t.after(() => rm(directory, { recursive: true, force: true }));
  const file = path.join(directory, 'config.json');
  const defaults = { model: null, reasoning_effort: null };
  const models = [{ model_id: 'fixed-model', reasoning_efforts: ['high'] }];
  const model_speeds = [{ model_id: 'fixed-model', service_tiers: ['fast', 'ultrafast'], default_service_tier: 'default' }];
  const initial = { codex: { ...defaults, service_tier: 'fast' }, models, prices: pricesForSettings };
  await writeFile(file, JSON.stringify(initial));
  const version = settingsVersion(initial, 'codex');
  await saveSettings(file, 'codex', { ...defaults, model_speeds }, version);
  const saved = JSON.parse(await readFile(file, 'utf8'));
  assert.deepEqual(saved, { ...initial, codex: { ...initial.codex, model_speeds } });
  assert.deepEqual(configuredSettings(saved, 'codex').model_speeds, model_speeds);
  assert.equal(catalogOf(saved.models).version, catalogOf(initial.models).version);
  assert.equal(settingsVersion(saved, 'codex'), settingsVersion({ ...saved, codex: { ...saved.codex, model_speeds: [
    { ...model_speeds[0], service_tiers: ['ultrafast', 'fast'] },
  ] } }, 'codex'));
  await assert.rejects(saveSettings(file, 'codex', { ...defaults, service_tier: 'ultrafast' }, version), { status: 409 });
  await saveSettings(file, 'codex', { ...defaults, service_tier: null, default_speed: 'fast' }, settingsVersion(saved, 'codex'));
  const confirmed = configuredSettings(JSON.parse(await readFile(file, 'utf8')), 'codex');
  assert.equal(confirmed.service_tier, null);
  assert.equal(confirmed.default_speed, 'fast');
  assert.deepEqual(confirmed.model_speeds, model_speeds);
  await saveSettings(file, 'codex', { ...defaults, service_tier: 'ultrafast' });
  assert.equal(configuredSettings(JSON.parse(await readFile(file, 'utf8')), 'codex').default_speed, 'fast');
  assert.throws(() => validateSettings({ ...defaults, model_speeds }, 'dsh'), { status: 400 });
  assert.throws(() => validateSettings({ ...defaults, service_tier: 'fast\n' }, 'codex'), { status: 400 });
});

test('per-model prices save atomically, stay outside model defaults and survive legacy settings saves', async () => {
  const directory = await mkdtemp(path.join(tmpdir(), 'runtime-price-settings-'));
  const file = path.join(directory, 'config.json');
  const original = { codex: { model: null, reasoning_effort: null }, models: [{ model_id: 'fixed-model', reasoning_efforts: [] }], hub: { token_env: 'FIXED_ENV' } };
  await writeFile(file, JSON.stringify(original));
  const previous = settingsVersion(original, 'codex');
  const modelVersion = catalogOf(original.models).version;
  const savedSettings = await saveSettings(file, 'codex', { model: null, reasoning_effort: null, prices: pricesForSettings }, previous);
  const saved = JSON.parse(await readFile(file, 'utf8'));
  assert.equal(saved.prices[0].input_per_million, '1.25');
  assert.equal(saved.prices[0].cache_read_per_million, '0', 'explicit free and unknown remain distinct');
  assert.equal(saved.prices[0].cache_write_per_million, null);
  assert.equal(saved.codex.prices, undefined);
  assert.deepEqual(configuredSettings(saved, 'codex').prices, savedSettings.prices);
  assert.equal(catalogOf(saved.models).version, modelVersion, 'prices must not change the Hub model catalog version');
  const changed = await readFile(file, 'utf8');
  await assert.rejects(saveSettings(file, 'codex', { model: null, reasoning_effort: null, prices: [] }, previous), { status: 409 });
  assert.equal(await readFile(file, 'utf8'), changed);
  await saveSettings(file, 'codex', { model: 'legacy', reasoning_effort: null });
  assert.deepEqual(JSON.parse(await readFile(file, 'utf8')).prices, saved.prices);
  assert.deepEqual(await readdir(directory), ['config.json']);
});

test('prices are validated before saving and price-only changes invalidate an old editor', () => {
  const initial = { dsh: {}, prices: pricesForSettings };
  const changed = { ...initial, prices: [{ ...pricesForSettings[0], output_per_million: '3' }] };
  assert.notEqual(settingsVersion(initial, 'dsh'), settingsVersion(changed, 'dsh'));
  assert.equal(settingsVersion(initial, 'dsh'), settingsVersion({ ...initial, prices: [{ ...pricesForSettings[0], input_per_million: '1.25' }] }, 'dsh'));
  for (const bad of ['1e6', '-1', '0.0000001', 2, '', '1000000000000000000']) {
    assert.throws(() => validateSettings({ model: null, reasoning_effort: null,
      prices: [{ ...pricesForSettings[0], output_per_million: bad }] }, 'codex'), { status: 400 });
  }
  assert.throws(() => validateSettings({ model: null, reasoning_effort: null, prices: [...pricesForSettings, ...pricesForSettings] }, 'codex'), { status: 400 });
  assert.throws(() => validateSettings({ model: null, reasoning_effort: null, prices: [{ ...pricesForSettings[0], currency: 'usd' }] }, 'codex'), { status: 400 });
});
