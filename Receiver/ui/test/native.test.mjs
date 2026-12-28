import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, readFile, realpath, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createActions, parseDescribe } from '../server.mjs';
import { followVersion } from '../../common/native-harness.mjs';
import * as settingsUi from '../app/src/lib/settings.ts';
import { catalogFor } from '../app/src/lib/native-model-catalog.ts';

test('native effort limits apply per model and provider without silently overwriting legacy data', () => {
  const form = settingsUi.settingsToForm({ section: 'codex', model: 'alpha', reasoning_effort: 'old',
    models: [{ model_id: 'alpha', reasoning_efforts: ['old', 'low'] },
      { model_id: 'alpha', provider: 'other', reasoning_efforts: ['old'] },
      { model_id: 'beta', reasoning_efforts: ['low'] },
      { model_id: 'missing', reasoning_efforts: ['legacy'] }] });
  const native = settingsUi.modelEfforts([
    { model_id: 'alpha', reasoning_efforts: ['low', 'high'] },
    { model_id: 'alpha', provider: 'other', reasoning_efforts: ['old'] },
    { model_id: 'beta', reasoning_efforts: [] },
  ], false);
  assert.equal(settingsUi.supportedSettings(form, null), form);
  const clean = settingsUi.supportedSettings(form, native);
  assert.equal(clean.effort, null);
  assert.equal(form.effort, 'old');
  assert.deepEqual(clean.models.map(row => row.efforts), [['low'], ['old'], [], ['legacy']]);
  assert.deepEqual(settingsUi.settingsProblems(clean), []);
  assert.equal(settingsUi.supportedSettings(clean, native), clean);
});

test('only Codex accepts boolean concurrent summaries in the JSON and table editors', () => {
  for (const enabled of [true, false]) {
    const json = JSON.stringify({ concurrent_reasoning_summaries: enabled });
    const { form } = settingsUi.jsonToSettingsForm(json, 'codex');
    assert.equal(form.concurrentReasoningSummaries, enabled);
    assert.equal(JSON.parse(settingsUi.settingsToJson(form)).concurrent_reasoning_summaries, enabled);
    assert.ok(settingsUi.jsonToSettingsForm(json, 'dsh').error);
  }
  assert.ok(settingsUi.jsonToSettingsForm('{"concurrent_reasoning_summaries":"false"}', 'codex').error);
});

test('DSH imports share pending work and retain only successful effort choices for the same instance and source', async () => {
  const draft = {};
  const target = { target: 'dsh-acp', mainPid: 1, nativeFollow: { version: 'a' } };
  let calls = 0;
  const open = () => catalogFor(draft, target, true, async () => ({
    ok: ++calls !== 2, models: [{ model_id: 'alpha', reasoning_efforts: ['', 'high'] }],
  }));
  const catalog = open();
  assert.equal(calls, 0);
  const first = catalog.readCatalog();
  assert.equal(open().readCatalog(), first);
  await first;
  const key = settingsUi.modelImportKey({ model_id: 'alpha' }, true);
  assert.deepEqual(open().efforts.value.get(key), ['', 'high']);
  assert.equal((await open().readCatalog()).ok, false);
  assert.deepEqual(open().efforts.value.get(key), ['', 'high']);
  assert.equal(catalogFor({}, target, true).efforts.value, undefined);
  const previous = open().readCatalog();
  target.nativeFollow.version = 'b';
  const next = open();
  await previous;
  assert.equal(next.efforts.value, undefined);
  target.mainPid++;
  assert.notEqual(open(), next);
  assert.equal(calls, 3);
});

test('saving a subset before import keeps the previous choices available for the same program', () => {
  const draft = {};
  const model = { model_id: 'alpha', reasoning_efforts: ['low', 'high'] };
  const target = { target: 'codex-app-server', executable: '/synthetic/bin/a', settings: { models: [model] } };
  const key = settingsUi.modelImportKey(model, false);
  catalogFor(draft, target, false);
  model.reasoning_efforts = ['high'];
  assert.deepEqual(catalogFor(draft, target, false).saved.get(key), ['low', 'high']);
  target.executable = '/synthetic/bin/b';
  assert.deepEqual(catalogFor(draft, target, false).saved.get(key), ['high']);
});

const describe = (native = 'follow models') => [
  'hub\thttp://127.0.0.1:5617',
  'credential\t/home/u/.config/harnesshub/receiver-credential.env',
  'systemd\tyes',
  `integration\tdsh-acp\tDSH\tDEEPSEEK_API_KEY\t\t\t\t${native}`,
  'target\tdsh-acp\tharnesshub-dsh-connector\t/tmp/hh-none\t/tmp/hh-none-data\t/tmp/hh-none.service',
  `integration\tcodex-app-server\tCodex\t\tdevice\tCODEX_BIN\texperimental\tmodels`,
  'target\tcodex-app-server\tharnesshub-codex\t/tmp/hh-none-c\t/tmp/hh-none-c-data\t/tmp/hh-none-c.service',
  '',
].join('\n');

function fake(outputs = {}, native) {
  const calls = [];
  return {
    calls,
    run: async (args, input, options) => {
      calls.push({ args, input, timeoutMs: options?.timeoutMs });
      if (args[0] === 'describe') return { ok: true, code: 0, output: describe(native) };
      const key = args.slice(1).join(' ');
      return outputs[key] ?? { ok: true, code: 0, output: `ok ${key}` };
    },
  };
}

test('describe carries each integration\'s native capabilities; older describe lines have none', () => {
  const state = parseDescribe(describe());
  assert.deepEqual(state.integrations.map(item => [item.name, item.native]), [['dsh-acp', ['follow', 'models']], ['codex-app-server', ['models']]]);
  assert.deepEqual(parseDescribe('integration\tdsh-acp\tDSH\tDEEPSEEK_API_KEY\n').integrations[0].native, []);
});

test('native model listing and follow detection go through service.sh and only for declared capabilities', async () => {
  const models = { models: [{ model_id: '["opencode-go","m1"]', display_name: 'M1', provider: 'opencode-go', reasoning_efforts: ['', 'high'] }] };
  const shown = { saved: { follow: null, invalid: false, version: 'a'.repeat(64) }, detected: { sources: [] } };
  const recorder = fake({ 'native-models': { ok: true, code: 0, output: JSON.stringify(models) }, 'follow show': { ok: true, code: 0, output: JSON.stringify(shown) } });
  const actions = createActions({ run: recorder.run });
  assert.deepEqual(await actions.nativeModels('dsh-acp'), { ok: true, ...models });
  assert.ok(recorder.calls.find(call => call.args[1] === 'native-models').timeoutMs >= 60000, 'listing starts the Harness: allow it time');
  assert.deepEqual(await actions.nativeFollowInfo('dsh-acp'), { ok: true, ...shown });
  await assert.rejects(actions.nativeFollowInfo('codex-app-server'), { status: 400 });
  const failing = createActions({ run: fake({ 'native-models': { ok: false, code: 1, output: '这个实例的 Codex 还没有登录' } }).run });
  assert.deepEqual(await failing.nativeModels('codex-app-server'), { ok: false, output: '这个实例的 Codex 还没有登录' });
  const garbled = createActions({ run: fake({ 'native-models': { ok: true, code: 0, output: 'not json' } }).run });
  assert.equal((await garbled.nativeModels('dsh-acp')).ok, false);
  const none = createActions({ run: fake({}, '').run });
  await assert.rejects(none.nativeModels('dsh-acp'), { status: 400 });
});

test('Codex speed import refreshes selected rows and requires separate confirmation before saving a default', async () => {
  const model_id = 'fixed-model';
  const speeds = { model_id, service_tiers: ['fast', 'ultrafast'], default_service_tier: 'default' };
  const offered = { service_tier: 'ultrafast', models: [{ ...speeds, provider: null, display_name: 'Fixed', reasoning_efforts: ['high'] }] };
  const { run } = fake({ 'native-models': { ok: true, code: 0, output: JSON.stringify(offered) } });
  const received = await createActions({ run }).nativeModels('codex-app-server');
  const saved = { section: 'codex', model: null, reasoning_effort: null, service_tier: 'fast',
    models: [{ model_id, reasoning_efforts: ['low'] }] };
  const form = settingsUi.settingsToForm(saved);
  const selected = [settingsUi.modelImportKey(received.models[0], false)];
  const imported = settingsUi.mergeImported(form, received.models, { selected, overwrite: false, removeMissing: false, serviceTier: received.service_tier });
  assert.equal(imported.added, 0);
  assert.equal(imported.speedsUpdated, 1);
  assert.deepEqual(imported.form.importedSpeed, { tier: 'ultrafast', confirmed: false });
  const unchecked = settingsUi.formToSettings(imported.form);
  assert.equal(unchecked.service_tier, 'fast');
  assert.deepEqual(unchecked.models, saved.models);
  assert.deepEqual(unchecked.model_speeds, [speeds]);
  const confirmed = { ...imported.form, importedSpeed: { ...imported.form.importedSpeed, confirmed: true } };
  assert.equal(settingsUi.formToSettings(confirmed).service_tier, 'ultrafast');
  const reopened = settingsUi.jsonToSettingsForm(settingsUi.settingsToJson(confirmed), 'codex').form;
  assert.deepEqual(settingsUi.formToSettings(reopened), settingsUi.formToSettings(confirmed));
  const legacy = settingsUi.mergeImported(reopened, [{ ...received.models[0], service_tiers: undefined }], {
    selected, overwrite: true, removeMissing: false,
  });
  assert.deepEqual(settingsUi.formToSettings(legacy.form).model_speeds, [speeds]);
  const edited = { ...reopened, models: [{ ...reopened.models[0], model_id: 'other-model' }] };
  assert.deepEqual(settingsUi.formToSettings(edited).model_speeds, []);
  assert.deepEqual(settingsUi.codexSpeedOptions(edited), ['default']);
  assert.deepEqual(settingsUi.codexSpeedOptions(reopened), ['default', 'fast', 'ultrafast']);
  assert.equal(Object.hasOwn(unchecked, 'default_speed'), false, 'import confirmation must not enable paid speed');
  const selectedSpeed = { ...reopened, defaultSpeed: 'fast' };
  assert.equal(settingsUi.formToSettings(selectedSpeed).default_speed, 'fast');
  assert.equal(settingsUi.jsonToSettingsForm(settingsUi.settingsToJson(selectedSpeed), 'codex').form.defaultSpeed, 'fast');
});

test('imported Hydrogen xhigh (Extra) remains visible and savable when updating an existing model', () => {
  const model_id = 'gemini-4-hydrogen';
  const form = settingsUi.settingsToForm({ section: 'antigravity', model: null, reasoning_effort: null,
    version: 'a'.repeat(64), models: [{ model_id, reasoning_efforts: ['low', 'medium', 'high'] }], prices: [] });
  const offered = [{ model_id, display_name: 'Hydrogen', provider: null, reasoning_efforts: ['low', 'medium', 'high', 'xhigh'] }];
  const imported = settingsUi.mergeImported(form, offered, {
    selected: [settingsUi.modelImportKey(offered[0], form.dsh)], overwrite: true, removeMissing: false,
  });
  assert.equal(imported.updated, 1);
  assert.deepEqual(settingsUi.modelEfforts(offered, false).get(settingsUi.modelImportKey(offered[0], false)), offered[0].reasoning_efforts);
  assert.ok(imported.form.models[0].efforts.includes('xhigh'));
  assert.deepEqual(settingsUi.settingsProblems(imported.form), []);
  assert.deepEqual(settingsUi.formToSettings(imported.form).models[0].reasoning_efforts, offered[0].reasoning_efforts);
});

test('saving a follow choice sends the normalized value with its version on stdin', async () => {
  const recorder = fake();
  const actions = createActions({ run: recorder.run });
  const version = followVersion({});
  await actions.nativeFollow({ target: 'dsh-acp', follow: { home: '/home/u/.dsh', profile: 'web' }, expectedVersion: version });
  const call = recorder.calls.at(-1);
  assert.deepEqual(call.args, ['dsh-acp', 'follow', 'set', version]);
  assert.deepEqual(JSON.parse(call.input), { home: '/home/u/.dsh', profile: 'web' });
  await actions.nativeFollow({ target: 'dsh-acp', follow: null, expectedVersion: version });
  assert.equal(recorder.calls.at(-1).input, 'null\n');
  await assert.rejects(actions.nativeFollow({ target: 'dsh-acp', follow: { home: 'relative' }, expectedVersion: version }), { status: 400 });
  await assert.rejects(actions.nativeFollow({ target: 'dsh-acp', follow: null, expectedVersion: 'stale\n' }), { status: 400 });
  await assert.rejects(actions.nativeFollow({ target: 'codex-app-server', follow: null, expectedVersion: version }), { status: 400 });
});

test('follow info and a successful save expose the target state and mark restart only after writing', async t => {
  const configDir = await mkdtemp(path.join(tmpdir(), 'native-follow-'));
  t.after(() => rm(configDir, { recursive: true, force: true }));
  const version = 'b'.repeat(64);
  const shown = {
    saved: { follow: { home: configDir, profile: null }, invalid: false, version },
    detected: { sources: [{ home: configDir, profile: null, label: configDir, providers: ['opencode-go'], credentials: 'ok' }] },
  };
  const outputs = {
    'follow show': { ok: true, code: 0, output: JSON.stringify(shown) },
    ['follow set ' + version]: { ok: true, code: 0, output: '' },
  };
  const calls = [];
  const run = async (args, input, options) => {
    calls.push({ args, input, timeoutMs: options?.timeoutMs });
    if (args[0] === 'describe') {
      return { ok: true, code: 0, output: [
        'hub\thttp://127.0.0.1:5617',
        'systemd\tyes',
        'integration\tdsh-acp\tDSH\tDEEPSEEK_API_KEY\t\t\t\tfollow',
        `target\tdsh-acp\tharnesshub-dsh-connector\t${configDir}\t${configDir}-data\t${configDir}.service`,
        'integration\tcodex-app-server\tCodex\t\tdevice\tCODEX_BIN\texperimental\tmodels',
        `target\tcodex-app-server\tharnesshub-codex\t${configDir}-c\t${configDir}-c-data\t${configDir}-c.service`,
        '',
      ].join('\n') };
    }
    const key = args.slice(1).join(' ');
    return outputs[key] ?? { ok: true, code: 0, output: '' };
  };
  const actions = createActions({ run });

  assert.deepEqual(await actions.nativeFollowInfo('dsh-acp'), { ok: true, ...shown });
  assert.equal(calls.at(-1).args.join(' '), 'dsh-acp follow show');

  outputs['follow show'] = { ok: false, code: 1, output: 'synthetic scan failure' };
  assert.deepEqual(await actions.nativeFollowInfo('dsh-acp'), { ok: false, output: 'synthetic scan failure' });
  outputs['follow show'] = { ok: true, code: 0, output: 'not json' };
  assert.match((await actions.nativeFollowInfo('dsh-acp')).output, /无效|Invalid/);

  const marker = path.join(configDir, 'restart-required.json');
  const saved = await actions.nativeFollow({ target: 'dsh-acp', follow: { home: configDir, profile: null }, expectedVersion: version });
  assert.equal(saved.ok, true, saved.output);
  assert.deepEqual(calls.at(-1).args, ['dsh-acp', 'follow', 'set', version]);
  assert.deepEqual(JSON.parse(calls.at(-1).input), { home: configDir, profile: null });
  assert.equal(JSON.parse(await readFile(marker, 'utf8')).reason, 'follow');

  await rm(marker);
  outputs['follow set ' + version] = { ok: false, code: 1, output: 'synthetic version conflict' };
  assert.deepEqual(await actions.nativeFollow({ target: 'dsh-acp', follow: null, expectedVersion: version }),
    { ok: false, output: 'synthetic version conflict' });
  await assert.rejects(readFile(marker), { code: 'ENOENT' });

  await assert.rejects(actions.nativeFollowInfo('codex-app-server'), { status: 400 });
});

test('manual native config paths are validated on the Receiver host, persisted per instance, and stay unselected', async t => {
  const root = await mkdtemp(path.join(tmpdir(), 'hh-manual-native-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const receiver = path.join(root, 'receiver');
  const other = path.join(root, 'other-receiver');
  const claudeReceiver = path.join(root, 'claude-receiver');
  const claudeNative = path.join(root, 'claude-setup');
  const native = path.join(root, 'native setup');
  const empty = path.join(root, 'empty');
  const dedicated = path.join(root, 'dedicated');
  for (const dir of [receiver, other, claudeReceiver, claudeNative, native, empty, dedicated]) await mkdir(dir);
  const config = JSON.stringify({ codex: { home: dedicated }, models: [{ model_id: 'unchanged' }] });
  for (const dir of [receiver, other]) await writeFile(path.join(dir, 'config.json'), config);
  await writeFile(path.join(claudeReceiver, 'config.json'), JSON.stringify({ claude: { home: dedicated } }));
  const claudeFile = path.join(claudeNative, 'settings.json');
  await writeFile(claudeFile, '{}');
  const file = path.join(native, 'config.toml');
  await writeFile(file, 'model = "synthetic-model"\n');
  await writeFile(path.join(native, 'other.txt'), 'not a native config');
  await writeFile(path.join(dedicated, 'config.toml'), 'model = "dedicated"\n');
  const shown = { saved: { follow: null, version: followVersion({}) }, detected: { sources: [] } };
  const run = async args => ({ ok: true, code: 0, output: args[0] === 'describe' ? [
    'integration\tcodex-app-server\tCodex\t\tdevice\tCODEX_BIN\t\tfollow models',
    `target\tcodex-app-server\tsvc\t${receiver}\t${root}\t`,
    `target\tcodex-app-server@other\tsvc2\t${other}\t${root}\t`,
    'integration\tclaude-code\tClaude\t\tapi_key\t\t\tfollow models',
    `target\tclaude-code\tsvc4\t${claudeReceiver}\t${root}\t`,
    'integration\tdsh-acp\tDSH\t\t\t\t\tfollow models',
    `target\tdsh-acp\tsvc3\t${other}\t${root}\t`,
  ].join('\n') : JSON.stringify(shown) });
  const actions = createActions({ run });
  const target = 'codex-app-server';
  for (const invalid of ['relative/config.toml', empty, path.join(native, 'missing.toml'), path.join(native, 'other.txt'), dedicated]) {
    await assert.rejects(actions.nativeFollowAddSource({ target, path: invalid }), { status: 400 });
  }
  await assert.rejects(actions.nativeFollowAddSource({ target: 'dsh-acp', path: file }), { status: 400 });
  assert.deepEqual((await actions.nativeFollowInfo(target)).detected.sources, []);
  const added = await actions.nativeFollowAddSource({ target, path: file });
  assert.equal(added.ok, true);
  assert.deepEqual(added.source, { home: await realpath(native), profile: null, label: await realpath(native), providers: [], credentials: 'unknown' });
  assert.equal(await readFile(path.join(receiver, 'config.json'), 'utf8'), config, 'adding a candidate must not alter active follow settings');
  await actions.nativeFollowAddSource({ target, path: native });
  const reopened = createActions({ run });
  assert.deepEqual((await reopened.nativeFollowInfo(target)).detected.sources, [added.source]);
  assert.deepEqual((await reopened.nativeFollowInfo('codex-app-server@other')).detected.sources, []);
  await assert.rejects(actions.nativeFollowAddSource({ target: 'claude-code', path: file }), { status: 400 });
  const claude = await actions.nativeFollowAddSource({ target: 'claude-code', path: claudeFile });
  assert.equal(claude.source.home, await realpath(claudeNative));
  assert.deepEqual((await reopened.nativeFollowInfo('claude-code')).detected.sources, [claude.source]);
  await rm(file);
  assert.deepEqual((await reopened.nativeFollowInfo(target)).detected.sources, [], 'removed config file is no longer offered');
});

test('importing offered models adds new rows, optionally refreshes levels and drops models the Harness lacks', () => {
  const form = settingsUi.settingsToForm({ section: 'dsh', model: null, reasoning_effort: null, version: 'a'.repeat(64),
    models: [{ model_id: 'kept', reasoning_efforts: ['low'] }, { model_id: 'stale-free', reasoning_efforts: ['high'] }], prices: [] });
  const offered = [
    { model_id: 'kept', display_name: 'Kept', provider: 'p', reasoning_efforts: ['', 'high'] },
    { model_id: 'new-one', display_name: 'New', provider: 'p', reasoning_efforts: [] },
  ];
  assert.deepEqual(settingsUi.missingFromNative(form, offered), ['stale-free']);
  const plain = settingsUi.mergeImported(form, offered, { selected: ['kept', 'new-one', 'not-offered'], overwrite: false, removeMissing: false });
  assert.deepEqual([plain.added, plain.updated, plain.removed], [1, 0, 0]);
  assert.deepEqual(plain.form.models.map(row => [row.model_id, row.efforts, row.noEffort]), [['kept', ['low'], false], ['stale-free', ['high'], false], ['new-one', [], true]]);
  const full = settingsUi.mergeImported(form, offered, { selected: ['kept'], overwrite: true, removeMissing: true });
  assert.deepEqual([full.added, full.updated, full.removed], [0, 1, 1]);
  assert.deepEqual(full.form.models.map(row => [row.model_id, row.efforts]), [['kept', ['', 'high']]]);
  assert.deepEqual(settingsUi.settingsProblems(full.form), [], 'an import yields a savable catalog');
  const same = settingsUi.mergeImported(full.form, offered, { selected: ['kept'], overwrite: true, removeMissing: false });
  assert.equal(same.updated, 0, 'levels that already match are not an update');
  assert.deepEqual(settingsUi.missingFromNative(form, [...offered, { model_id: 'stale-free', display_name: 'x', provider: null, reasoning_efforts: [], hidden: true }]), [],
    'a hidden but offered model is never proposed for removal');
  const crowded = { ...form, models: Array.from({ length: settingsUi.MAX_MODELS }, (_, index) => ({ ...form.models[0], key: `k${index}`, model_id: `m${index}` })) };
  assert.equal(settingsUi.mergeImported(crowded, offered, { selected: ['new-one'], overwrite: false, removeMissing: false }).skipped, 1);
});

test('Codex imports distinguish providers for selection, addition, effort replacement and removal', () => {
  const form = settingsUi.settingsToForm({ section: 'codex', model: null, reasoning_effort: null,
    models: [{ provider: 'alpha', model_id: 'same', reasoning_efforts: ['low'] },
      { provider: 'beta', model_id: 'same', reasoning_efforts: ['medium'] },
      { model_id: 'same', reasoning_efforts: [] }] });
  const offered = [
    { provider: 'alpha', model_id: 'same', display_name: 'A', reasoning_efforts: ['high'] },
    { provider: null, model_id: 'same', display_name: 'Default', reasoning_efforts: ['low'] },
    { provider: 'gamma', model_id: 'same', display_name: 'G', reasoning_efforts: [] },
  ];
  const key = model => settingsUi.modelImportKey(model, false);
  assert.equal(new Set([...offered, ...form.models].map(key)).size, 4);
  assert.deepEqual(settingsUi.missingFromNative(form, offered), ['beta · same']);
  const updated = settingsUi.mergeImported(form, offered, {
    selected: [key(offered[0]), key(offered[2])], overwrite: true, removeMissing: false,
  });
  assert.deepEqual([updated.added, updated.updated, updated.removed], [1, 1, 0]);
  assert.deepEqual(settingsUi.formToSettings(updated.form).models, [
    { provider: 'alpha', model_id: 'same', reasoning_efforts: ['high'] },
    { provider: 'beta', model_id: 'same', reasoning_efforts: ['medium'] },
    { model_id: 'same', reasoning_efforts: [] }, { provider: 'gamma', model_id: 'same', reasoning_efforts: [] },
  ]);
  const removed = settingsUi.mergeImported(form, offered, { selected: [], overwrite: false, removeMissing: true });
  assert.equal(removed.removed, 1);
  assert.deepEqual(removed.form.models.map(row => row.provider), ['alpha', '']);
  assert.deepEqual(settingsUi.missingFromNative(form, [...offered,
    { provider: 'beta', model_id: 'same', display_name: 'B', reasoning_efforts: [], hidden: true }]), []);
  // The currently available Codex listing has no provider; it must not refresh an explicit provider's row.
  const defaults = settingsUi.mergeImported(form, [offered[1]], { selected: [key(offered[1])], overwrite: true, removeMissing: false });
  assert.deepEqual(defaults.form.models.map(row => row.efforts), [['low'], ['medium'], ['low']]);
  assert.equal(defaults.updated, 1);
});

test('DSH imports retain their original provider-encoded IDs without adding separate provider fields', () => {
  const model = { provider: 'native-provider', model_id: '["native-provider","same"]', display_name: 'Same', reasoning_efforts: ['', 'high'] };
  const form = settingsUi.settingsToForm({ section: 'dsh', model: null, reasoning_effort: null, models: [] });
  assert.equal(settingsUi.modelImportKey(model, true), model.model_id);
  const imported = settingsUi.mergeImported(form, [model], { selected: [model.model_id], overwrite: false, removeMissing: false });
  assert.deepEqual(settingsUi.formToSettings(imported.form).models, [{ model_id: model.model_id, reasoning_efforts: ['', 'high'] }]);
  assert.deepEqual(settingsUi.missingFromNative(imported.form, [model]), []);
});
