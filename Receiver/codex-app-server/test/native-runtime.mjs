import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { setTimeout as delay } from 'node:timers/promises';
import { NativeRuntime, upstreamTurnFailure } from '../src/native/runtime.mjs';
import { startPromptTiming } from '../../common/prompt-timing.mjs';

const fixture = fileURLToPath(new URL('./fixtures/fake-codex.mjs', import.meta.url));
async function setup(t, mode = 'normal', options = {}) {
  const dir = await mkdtemp(join(tmpdir(), 'hh-codex-native-'));
  const audit = join(dir, 'audit.jsonl');
  const logs = [];
  const runtime = new NativeRuntime({ executable: process.execPath,
    args: [fixture, mode, audit], home: join(dir, 'home'), workspace: join(dir, 'workspace'),
    token: 'synthetic-secret', hubUrl: 'http://127.0.0.1:65500', log: (...values) => logs.push(values), ...options });
  t.after(async () => {
    await runtime.stop().catch(() => {});
    await rm(dir, { recursive: true, force: true });
  });
  return { runtime, logs, events: async () => (await readFile(audit, 'utf8')).trim().split('\n').map(JSON.parse) };
}

test('native initialize, MCP environment configuration, prompt and resume', async t => {
  const { runtime, logs, events } = await setup(t);
  assert.deepEqual(await runtime.start(), { name: 'Codex', version: '0.135.0' });
  const id = await runtime.open();
  assert.equal(id, 'synthetic-thread');
  assert.deepEqual(await runtime.prompt(id, 'synthetic prompt'), { status: 'completed' });
  await runtime.close(id);
  await runtime.open({ savedThreadId: id });
  await runtime.close(id);
  await runtime.stop();
  const audit = await events();
  assert.deepEqual(audit[0], { argvSafe: true, homeDedicated: true, tokenPresent: true });
  assert.ok(audit.some(event => event.mcpConfigured && event.configSafe && event.sandbox === 'read-only' && event.approvalsReviewer === 'user'));
  assert.ok(audit.some(event => event.hubToolsApproved), 'Hub tools must not wait for an approval nobody can give');
  assert.ok(audit.some(event => event.channelInstructions), 'the thread can publish both messages and public cards');
  assert.ok(audit.some(event => event.method === 'thread/resume'));
  assert.deepEqual(logs, []);
});

for (const mode of ['native-default-config', 'native-default-catalog']) {
  test(`native model default is read before opening a thread (${mode})`, async t => {
    const { runtime, events } = await setup(t, mode);
    await runtime.start();
    assert.deepEqual(await runtime.readNativeModelDefault(),
      { model: 'synthetic-model', modelProvider: 'synthetic', reasoningEffort: mode.endsWith('config') ? 'high' : 'medium' });
    assert.equal((await events()).some(item => item.method === 'thread/start' || item.method === 'turn/start'), false);
  });
}

test('context limits are sent as native app-server overrides only when configured', async t => {
  const configured = await setup(t, 'context-limits', { contextWindowTokens: 872_000, autoCompactTokenLimit: 750_000 });
  await configured.runtime.start();
  assert.deepEqual((await configured.events())[1].contextOverrides, [
    'model_context_window=872000', 'model_auto_compact_token_limit=750000',
  ]);
  const inherited = await setup(t, 'context-limits');
  await inherited.runtime.start();
  assert.deepEqual((await inherited.events())[1].contextOverrides, []);
});

test('context follows model and provider on start, history switch and resume', async t => {
  const { runtime } = await setup(t, 'settings-0172', {
    model: 'synthetic-model', contextWindowTokens: 500_000, autoCompactTokenLimit: 450_000,
    models: [
      { model_id: 'synthetic-model', context_window_tokens: 400_000, auto_compact_token_limit: 350_000 },
      { model_id: 'synthetic-other', context_window_tokens: 800_000, auto_compact_token_limit: null },
      { provider: 'custom', model_id: 'synthetic-other', context_window_tokens: 900_000 },
    ],
  });
  const calls = [];
  const request = runtime._request.bind(runtime);
  runtime._request = (method, params, ...rest) => {
    if (['thread/start', 'thread/fork', 'thread/resume'].includes(method)) {
      calls.push([method, params.config.model_context_window, params.config.model_auto_compact_token_limit]);
    }
    return request(method, params, ...rest);
  };
  await runtime.start();
  const id = await runtime.open();
  await runtime.prompt(id, 'fixed synthetic input');
  const next = await runtime.reconfigure(id, { model: 'synthetic-other', reasoningEffort: 'high' });
  assert.notEqual(next, id);
  assert.equal(await runtime.reconfigure(next, { model: 'synthetic-other', reasoningEffort: 'medium' }), next);
  await runtime.close(next);
  await runtime.open({ savedThreadId: id, settings: { model: 'synthetic-other', modelProvider: 'custom' } });
  assert.deepEqual(calls, [
    ['thread/start', 400_000, 350_000],
    ['thread/fork', 800_000, undefined],
    ['thread/resume', 900_000, 450_000],
  ]);
});

test('reopening a managed Codex session cannot confirm Standard speed before applying its context limits', async t => {
  const { runtime } = await setup(t, 'settings-speed-route-empty', {
    model: 'synthetic-local', reasoningEffort: 'high', defaultSpeed: 'default',
    models: ['synthetic-local', 'synthetic-model'].map(model_id => ({
      model_id, context_window_tokens: 500_000, auto_compact_token_limit: 450_000,
    })),
  });
  const requests = [];
  const request = runtime._request.bind(runtime);
  runtime._request = (method, params, ...rest) => {
    if (method === 'thread/start') requests.push([params.config.model_context_window, params.config.model_auto_compact_token_limit]);
    return request(method, params, ...rest);
  };
  await runtime.start();
  // The workspace opens on native defaults before the Hub's saved selection is applied.
  const initial = await runtime.open({ settings: { model: null, reasoningEffort: null } });
  const target = { model: 'synthetic-model', reasoningEffort: 'medium', serviceTier: 'default' };
  assert.equal(runtime.getMetadata(initial).model, target.model);
  assert.equal(runtime.trySetTurnSpeed(initial, target), false);
  const ready = await runtime.reconfigure(initial, target);
  assert.notEqual(ready, initial);
  assert.deepEqual(requests, [[undefined, undefined], [500_000, 450_000]]);
  assert.equal(runtime.trySetTurnSpeed(ready, { ...target, serviceTier: 'fast' }), true);
});

test('a resumed Codex session with only a different compaction limit keeps its history and inherited speed', async t => {
  const { runtime } = await setup(t, 'settings-speed-route', {
    contextWindowTokens: 500_000,
    models: [{ model_id: 'synthetic-model', auto_compact_token_limit: 450_000 }],
  });
  await runtime.start();
  const id = await runtime.open({ savedThreadId: 'synthetic-thread', settings: { model: null, reasoningEffort: null } });
  const target = { model: 'synthetic-model', reasoningEffort: 'medium' };
  assert.equal(runtime.trySetTurnSpeed(id, { ...target, serviceTier: 'fast' }), false);
  const next = await runtime.reconfigure(id, target);
  assert.notEqual(next, id);
  assert.equal(runtime.hasThreadHistory(next), true);
  assert.deepEqual(runtime.threads.get(next).context, { model_context_window: 500_000, model_auto_compact_token_limit: 450_000 });
  assert.equal(runtime.threads.get(next).explicitServiceTier, null);
});

test('a slow prompt logs each waiting stage accurately and ignores non-progress notifications', async t => {
  const { runtime } = await setup(t, 'hold');
  await runtime.start();
  const threadId = await runtime.open();
  const sendRequest = runtime._request.bind(runtime);
  const releaseStart = Promise.withResolvers();
  runtime._request = (method, ...args) => method === 'turn/start'
    ? releaseStart.promise.then(() => sendRequest(method, ...args)) : sendRequest(method, ...args);
  t.mock.timers.enable({ apis: ['setTimeout'] });

  for (const stage of ['turn_start_ack', 'first_progress']) {
    const events = [];
    const accepted = Promise.withResolvers();
    const result = runtime.prompt(threadId, 'synthetic prompt', { onTiming(event, fields) {
      events.push({ event, ...fields });
      if (event === 'native-prompt-accepted') accepted.resolve();
    } });
    if (stage === 'first_progress') {
      await accepted.promise;
      const turnId = runtime.steerTarget(threadId);
      runtime._notification('item/agentMessage/delta', { threadId, turnId: 'stale-turn', delta: 'PRIVATE_STALE_REPLY' });
      runtime._notification('item/started', { threadId, turnId, item: { type: 'userMessage', id: 'user' } });
      runtime._notification('thread/tokenUsage/updated', { threadId, turnId, tokenUsage: { last: { outputTokens: 0 } } });
      runtime._notification('item/agentMessage/delta', { threadId, turnId, delta: '' });
      assert.equal(events.some(event => event.event === 'native-prompt-first-progress'), false,
        'empty agent delta is not meaningful E5');
    }
    t.mock.timers.tick(14_999);
    assert.equal(events.some(event => event.event === 'native-prompt-waiting'), false);
    t.mock.timers.tick(1);
    assert.equal(events.at(-1).event, 'native-prompt-waiting');
    assert.equal(events.at(-1).stage, stage);
    releaseStart.resolve();
    await accepted.promise;
    assert.equal(await runtime.cancel(threadId), 'interrupted');
    assert.deepEqual(await result, { status: 'interrupted' });
    t.mock.timers.tick(15_000);
    assert.equal(events.filter(event => event.event === 'native-prompt-waiting').length, 1);
    assert.equal(events.some(event => event.event === 'native-prompt-first-progress'), false);
    assert.equal(events.at(-1).event, 'native-prompt-ended');
    assert.equal(events.at(-1).progressSeen, false);
  }
  t.mock.timers.reset();
});

test('Codex default speed is a per-turn override for new and resumed threads', async t => {
  const { runtime, events } = await setup(t, 'settings-speed-catalog', { defaultSpeed: 'priority' });
  await runtime.start();
  const id = await runtime.open();
  assert.equal(runtime.canUseConfiguredPrices(id), false);
  await runtime.prompt(id, 'synthetic first turn');
  await runtime.close(id);
  assert.equal(await runtime.open({ savedThreadId: id }), id);
  await runtime.prompt(id, 'synthetic resumed turn');
  assert.deepEqual((await events()).filter(item => 'persistentSpeed' in item), [
    { submittedSpeed: 'fast', persistentSpeed: false }, { submittedSpeed: 'fast', persistentSpeed: false },
  ]);
});

test('Codex sends Standard for an unsupported preferred speed and keeps inherit distinct from Standard', async t => {
  for (const [mode, defaultSpeed, submittedSpeed, standardPrice] of [
    ['settings-speed-unavailable', 'fast', 'default', true],
    ['settings-speed-catalog', 'default', 'default', true],
    ['settings-speed-catalog', null, undefined, false],
  ]) {
    const { runtime, logs, events } = await setup(t, mode, { defaultSpeed });
    await runtime.start();
    const id = await runtime.open();
    await runtime.prompt(id, 'synthetic turn');
    const receipt = (await events()).find(item => 'persistentSpeed' in item);
    assert.equal(receipt.submittedSpeed, submittedSpeed);
    assert.equal(receipt.persistentSpeed, false);
    assert.equal(runtime.canUseConfiguredPrices(id), standardPrice);
    assert.equal(logs.some(([event]) => event === 'codex-speed-fallback'), mode === 'settings-speed-unavailable');
  }
  const legacy = await setup(t, 'normal', { defaultSpeed: 'default' });
  await assert.rejects(legacy.runtime.start(), { code: 'CODEX_UNSUPPORTED' });
  assert.equal((await legacy.events()).some(item => item.method === 'turn/start'), false);
});

test('default and speed discovery share model/list until the native account changes', async t => {
  const { runtime, events } = await setup(t, 'settings-speed-route');
  await runtime.start();
  const lists = async () => (await events()).filter(item => item.method === 'model/list').length;
  const read = () => Promise.all([runtime.readNativeModelDefault(), runtime.readModelServiceTiers()]);
  await read();
  await read();
  assert.equal(await lists(), 1);
  runtime._notification('account/updated', {});
  await read();
  assert.equal(await lists(), 2);
});

test('Codex confirms route speed readback and keeps Standard distinct from inherited settings', async t => {
  const { runtime, events } = await setup(t, 'settings-speed-route');
  await runtime.start();
  const catalog = await runtime.readModelServiceTiers();
  assert.equal(catalog.speed_billing, 'chatgpt');
  assert.deepEqual(catalog.models[0].service_tiers, ['fast', 'ultrafast']);
  assert.doesNotMatch(JSON.stringify(catalog), /private@example|planType/);
  const settings = { model: 'synthetic-model', reasoningEffort: 'high' };
  const id = await runtime.open({ settings: { ...settings, serviceTier: 'fast' } });
  assert.equal(runtime.canUseConfiguredPrices(id), false);
  await runtime.prompt(id, 'synthetic fast turn');
  assert.equal(await runtime.reconfigure(id, { ...settings, serviceTier: 'ultrafast' }), id);
  assert.equal(runtime.canUseConfiguredPrices(id), false);
  await runtime.prompt(id, 'synthetic ultrafast turn');
  assert.equal(await runtime.reconfigure(id, { ...settings, serviceTier: 'default' }), id);
  assert.equal(runtime.canUseConfiguredPrices(id), true);
  await runtime.prompt(id, 'synthetic standard turn');
  assert.equal(await runtime.reconfigure(id, settings), id);
  assert.equal(runtime.canUseConfiguredPrices(id), true);
  await runtime.prompt(id, 'synthetic inherited turn');
  const audit = await events();
  assert.deepEqual(audit.filter(item => 'openedSpeed' in item).map(item => item.openedSpeed),
    ['priority', 'ultrafast', 'default', null]);
  assert.deepEqual(audit.filter(item => 'persistentSpeed' in item).map(item => item.submittedSpeed),
    ['priority', 'ultrafast', 'default', undefined]);
  assert.equal(audit.some(item => item.persistentSpeed), false);
});

test('speed-only changes during a Codex turn affect only subsequent starts on the same thread', async t => {
  const { runtime, events } = await setup(t, 'settings-speed-route-hold');
  await runtime.start();
  const settings = { model: 'synthetic-model', reasoningEffort: 'high' };
  const id = await runtime.open({ settings: { ...settings, serviceTier: 'fast' } });
  const run = async change => {
    const started = new Promise(resolve => runtime.once('native-turn-started', resolve));
    const turn = runtime.prompt(id, 'synthetic');
    await started;
    try { change(); }
    finally { await runtime._request('synthetic/complete', {}); await turn; }
  };
  await run(() => {
    for (const other of [{ model: 'other' }, { modelProvider: 'custom' }, { reasoningEffort: 'medium' }])
      assert.equal(runtime.trySetTurnSpeed(id, { ...settings, ...other, serviceTier: 'default' }), false);
    assert.equal(runtime.trySetTurnSpeed(id, { ...settings, serviceTier: 'ultrafast' }), true);
    assert.equal(runtime.trySetTurnSpeed(id, { ...settings, serviceTier: 'default' }), true);
    assert.equal(runtime.canUseConfiguredPrices(id), true);
  });
  await run(() => assert.equal(runtime.trySetTurnSpeed(id, { ...settings, serviceTier: 'fast' }), true));
  await run(() => assert.equal(runtime.trySetTurnSpeed(id, settings), true));
  await run(() => {});
  const audit = await events();
  assert.deepEqual(audit.filter(item => 'persistentSpeed' in item).map(item => item.submittedSpeed),
    ['priority', 'default', 'priority', 'default']);
  assert.deepEqual(audit.filter(item => item.method?.startsWith('thread/')).map(item => item.method), ['thread/start']);
  assert.ok(!audit.some(item => item.method === 'turn/interrupt' || item.persistentSpeed));
});

test('Codex restart with an omitted route speed clears a managed native tier and preserves unmanaged preferences', async t => {
  const stateDir = await mkdtemp(join(tmpdir(), 'hh-codex-managed-speed-'));
  t.after(() => rm(stateDir, { recursive: true, force: true }));
  const prior = await setup(t, 'settings-speed-route-inherited', { stateDir });
  await prior.runtime.start();
  const id = await prior.runtime.open({ savedThreadId: 'synthetic-thread' });
  assert.equal(prior.runtime.canUseConfiguredPrices(id), false);
  await prior.runtime.close(id);
  await prior.runtime.open({ savedThreadId: id,
    settings: { model: 'synthetic-model', reasoningEffort: 'high', serviceTier: 'fast' } });
  assert.deepEqual((await prior.events()).filter(event => 'openedSpeed' in event)
    .map(event => [event.explicitOpenSpeed, event.openedSpeed]), [[false, null], [true, 'priority']]);
  await prior.runtime.prompt(id, 'synthetic old route turn');
  await prior.runtime.stop();

  for (let restart = 0; restart < 2; restart++) {
    const current = await setup(t, 'settings-speed-route-inherited', { stateDir });
    await current.runtime.start();
    assert.equal(await current.runtime.open({ savedThreadId: id }), id);
    assert.equal(current.runtime.canUseConfiguredPrices(id), true);
    assert.deepEqual((await current.events()).filter(event => 'openedSpeed' in event)
      .map(event => [event.explicitOpenSpeed, event.openedSpeed]), [[true, null]]);
    await current.runtime.stop();
  }
});

test('Codex exposes only selectable speeds permitted by the native account and workspace', async t => {
  for (const [mode, expected] of [
    ['settings-speed-route-unknown', null],
    ['settings-speed-route-plus', ['fast']],
    ['settings-speed-route-no-ultrafast', ['fast']],
    ['settings-speed-route-hidden', null],
  ]) {
    const { runtime, events } = await setup(t, mode);
    await runtime.start();
    const catalog = await runtime.readModelServiceTiers();
    assert.deepEqual(catalog?.models[0]?.service_tiers ?? null, expected);
    await assert.rejects(runtime.open({
      settings: { model: 'synthetic-model', reasoningEffort: 'high', serviceTier: 'ultrafast' },
    }), { code: 'RUNTIME_SETTINGS_UNSUPPORTED' });
    assert.equal((await events()).some(item => item.method === 'thread/start'), false);
  }
});

test('Codex explicit speed rejects an unsupported model, provider, version, managed policy or native readback', async t => {
  const settings = { model: 'synthetic-model', reasoningEffort: 'high', serviceTier: 'fast' };
  const api = await setup(t, 'settings-speed-route-api');
  await api.runtime.start();
  assert.equal((await api.runtime.readModelServiceTiers()).speed_billing, 'api');
  await assert.rejects(api.runtime.open({ settings: { ...settings, modelProvider: 'custom' } }), { code: 'RUNTIME_SETTINGS_UNSUPPORTED' });
  await assert.rejects(api.runtime.open({ settings: { ...settings, modelProvider: 'openai', model: 'not-in-catalog' } }),
    { code: 'RUNTIME_SETTINGS_UNSUPPORTED' });
  for (const mode of ['settings-speed-route-legacy', 'settings-speed-route-managed', 'settings-speed-route-rejected']) {
    const fixture = await setup(t, mode);
    await fixture.runtime.start();
    await assert.rejects(fixture.runtime.open({ settings }), {
      code: mode.endsWith('rejected') ? 'RUNTIME_SETTINGS_UNCONFIRMED' : 'RUNTIME_SETTINGS_UNSUPPORTED',
    });
    assert.equal(fixture.runtime.getMetadata('synthetic-thread'), null);
    assert.equal((await fixture.events()).some(item => item.method === 'turn/start'), false);
  }
});

test('Codex account catalog withdrawal fences an explicit speed before the next native input', async t => {
  const { runtime, events } = await setup(t, 'settings-speed-route');
  await runtime.start();
  const id = await runtime.open({ settings: { model: 'synthetic-model', reasoningEffort: 'high', serviceTier: 'fast' } });
  await runtime._request('synthetic/speed-withdrawal', {});
  await assert.rejects(runtime.prompt(id, 'synthetic after withdrawal'), {
    code: 'RUNTIME_SETTINGS_UNSUPPORTED', nativeInputNotSubmitted: true,
  });
  assert.equal((await events()).some(item => item.method === 'turn/start'), false);
});

test('native provider switches and resumes only after the full tuple is confirmed', async t => {
  const { runtime, events } = await setup(t, 'settings-provider');
  await runtime.start();
  const settings = { model: 'synthetic-model', modelProvider: 'synthetic-provider', reasoningEffort: 'high' };
  const thread = await runtime.open({ settings });
  assert.equal(runtime.getMetadata(thread).modelProvider, 'synthetic-provider');
  await runtime.prompt(thread, 'SYNTHETIC_PROMPT');
  await runtime.reconfigure(thread, settings);
  assert.ok((await events()).filter(item => 'providerConfigured' in item).every(item => item.providerConfigured));
  assert.ok(!(await events()).some(item => item.method === 'model/list'), 'the startup provider catalog cannot validate another provider');
  const rejected = await setup(t, 'settings-ignore-provider');
  await rejected.runtime.start();
  await assert.rejects(rejected.runtime.open({ settings }), { code: 'CODEX_UNSUPPORTED' });
  assert.equal(rejected.runtime.getMetadata('synthetic-thread'), null);
});

test('provider changes fork owned idle history and clearing provider explicitly restores the startup provider', async t => {
  const { runtime, events } = await setup(t, 'settings-provider');
  await runtime.start();
  const settings = { model: 'synthetic-model', reasoningEffort: 'high' };
  const original = await runtime.open({ settings });
  await runtime.prompt(original, 'SYNTHETIC_PROMPT');
  const changed = await runtime.reconfigure(original, { ...settings, modelProvider: 'synthetic-provider' });
  assert.equal(changed, 'synthetic-fork-1');
  assert.equal(runtime.getMetadata(changed).modelProvider, 'synthetic-provider');
  const cleared = await runtime.reconfigure(changed, settings);
  assert.equal(cleared, 'synthetic-fork-2');
  assert.equal(runtime.getMetadata(cleared).modelProvider, 'synthetic');
  const requests = await events();
  assert.equal(requests.filter(item => item.method === 'thread/fork').length, 2);
  assert.ok(!requests.some(item => item.method === 'thread/resume'));
  assert.deepEqual(requests.filter(item => 'requestedProvider' in item).map(item => item.requestedProvider),
    ['synthetic', 'synthetic-provider', 'synthetic']);
  assert.ok(!runtime.threads.has(original));
  assert.ok(runtime.threads.get(cleared).hasHistory);
  const spaced = await setup(t, 'settings-provider');
  await spaced.runtime.start();
  const id = await spaced.runtime.open({ settings: { ...settings, modelProvider: ' custom ' } });
  assert.equal(spaced.runtime.getMetadata(id).modelProvider, ' custom ');
  await spaced.runtime.close(id);
  const long = await spaced.runtime.open({ settings: { ...settings, modelProvider: 'p'.repeat(128) } });
  assert.equal(spaced.runtime.getMetadata(long).modelProvider.length, 128);
});

test('native fork rejection preserves the original thread and does not open a fresh empty one', async t => {
  const { runtime, events } = await setup(t, 'settings-fork-rejected');
  await runtime.start();
  const id = await runtime.open({ settings: { model: 'synthetic-model', reasoningEffort: 'high' } });
  await runtime.prompt(id, 'SYNTHETIC_PROMPT');
  await assert.rejects(runtime.reconfigure(id, { model: 'synthetic-model', reasoningEffort: 'high', modelProvider: 'other' }));
  assert.ok(runtime.threads.has(id));
  assert.equal(runtime.getMetadata(id).modelProvider, 'synthetic');
  assert.equal((await events()).filter(item => item.method === 'thread/start').length, 1);
});

test('a null configured provider is attested by a fresh provider-less thread and restored after explicit selection', async t => {
  const { runtime, events } = await setup(t, 'settings-config-null');
  await runtime.start();
  assert.equal(runtime.defaultModelProvider, null);
  const settings = { model: 'synthetic-model', reasoningEffort: 'high' };
  const original = await runtime.open({ settings });
  assert.equal(runtime.defaultModelProvider, 'synthetic');
  assert.equal(runtime.getMetadata(original).modelProvider, 'synthetic');
  await runtime.prompt(original, 'SYNTHETIC_PROMPT');
  const other = await runtime.reconfigure(original, { ...settings, modelProvider: 'other-provider' });
  assert.equal(runtime.getMetadata(other).modelProvider, 'other-provider');
  assert.equal(runtime.defaultModelProvider, 'synthetic');
  const restored = await runtime.reconfigure(other, settings);
  assert.equal(runtime.getMetadata(restored).modelProvider, 'synthetic');
  assert.deepEqual((await events()).filter(item => 'modelConfigured' in item).map(item => item.requestedProvider ?? null),
    [null, 'other-provider', 'synthetic']);
});

test('resumed, forked and explicitly selected providers cannot attest a null startup default', async t => {
  const settings = { model: 'synthetic-model', reasoningEffort: 'high' };
  for (const operation of [
    { savedThreadId: 'saved-thread', settings },
    { forkThreadId: 'saved-thread', settings },
    { settings: { ...settings, modelProvider: 'other-provider' } },
  ]) {
    const { runtime } = await setup(t, 'settings-config-null');
    await runtime.start();
    const id = await runtime.open(operation);
    assert.ok(runtime.getMetadata(id).modelProvider);
    assert.equal(runtime.defaultModelProvider, null);
  }
});

test('restart on explicitly selected history probes the true default without prompting or replacing history', async t => {
  const { runtime, events } = await setup(t, 'settings-config-null');
  await runtime.start();
  const settings = { model: 'synthetic-model', reasoningEffort: 'high' };
  const original = await runtime.open({ savedThreadId: 'saved-other-thread', settings: { ...settings, modelProvider: 'other-provider' } });
  assert.equal(runtime.defaultModelProvider, null);
  const restored = await runtime.reconfigure(original, settings);
  assert.equal(restored, 'synthetic-fork-1');
  assert.equal(runtime.getMetadata(restored).modelProvider, 'synthetic');
  assert.equal(runtime.defaultModelProvider, 'synthetic');
  assert.ok(!runtime.threads.has('synthetic-thread'), 'metadata probe was closed');
  assert.ok(runtime.hasThreadHistory(restored));
  const requests = await events();
  assert.equal(requests.filter(item => item.method === 'turn/start').length, 0);
  assert.equal(requests.filter(item => item.method === 'thread/start').length, 1);
  assert.equal(requests.filter(item => item.method === 'thread/fork').length, 1);
  assert.deepEqual(requests.filter(item => 'modelConfigured' in item).map(item => item.requestedProvider ?? null),
    ['other-provider', null, 'synthetic']);
});

for (const failure of ['rejected', 'unconfirmed']) {
  test(`an ${failure} native default probe cannot guess a provider or replace the resumed history`, async t => {
    const { runtime, events } = await setup(t, `settings-config-null-probe-${failure}`);
    await runtime.start();
    const settings = { model: 'synthetic-model', reasoningEffort: 'high' };
    const original = await runtime.open({ savedThreadId: 'saved-other-thread', settings: { ...settings, modelProvider: 'other-provider' } });
    await assert.rejects(runtime.reconfigure(original, settings));
    assert.equal(runtime.defaultModelProvider, null);
    assert.equal(runtime.getMetadata(original).modelProvider, 'other-provider');
    assert.equal(runtime.threads.size, 1, 'only the original resumed thread remains');
    assert.ok(!(await events()).some(item => ['thread/fork', 'turn/start'].includes(item.method)));
  });
}

test('account quota reads map the complete snapshot and account notifications only mark it dirty', async t => {
  const { runtime, logs } = await setup(t, 'quota');
  let changes = 0;
  runtime.on('quota-changed', () => changes++);
  const changed = new Promise(resolve => runtime.once('quota-changed', resolve));
  await runtime.start();
  const snapshot = await runtime.readQuotaSnapshot();
  await changed;
  assert.deepEqual(snapshot.meters.map(item => item.remaining), ['37', '82', '12.50']);
  assert.ok(!JSON.stringify(snapshot).includes('synthetic-secret'));
  assert.ok(changes > 0);
  assert.deepEqual(logs, []);
  const apiKey = await setup(t);
  await apiKey.runtime.start();
  assert.equal(await apiKey.runtime.readQuotaSnapshot(), null);
  assert.ok(!(await apiKey.events()).some(item => item.method === 'account/rateLimits/read'));
});

for (const [mode, code] of [['unavailable', 'unavailable'],
  ['unauthorized', 'unauthorized'], ['rate-limited', 'rate_limited']]) {
  test(`native quota error ${mode} exposes only a safe contract code`, async t => {
    const { runtime } = await setup(t, `quota-${mode}`);
    await runtime.start();
    await assert.rejects(runtime.readQuotaSnapshot(), error => error.code === code && !error.message.includes('synthetic-secret'));
  });
}

test('a native version without quota support clears its previous source', async t => {
  const { runtime } = await setup(t, 'quota-unsupported');
  await runtime.start();
  assert.equal(await runtime.readQuotaSnapshot(), null);
});

test('summary preference reaches new and resumed Codex threads without changing older CLIs', async t => {
  for (const [mode, preference, expected] of [['desktop', undefined, false], ['desktop', true, true],
    ['desktop', false, false], ['normal', true, undefined]]) {
    const { runtime, events } = await setup(t, mode, { concurrentReasoningSummaries: preference, multiAgent: true });
    await runtime.start();
    const id = await runtime.open();
    await runtime.close(id);
    await runtime.open({ savedThreadId: id });
    await runtime.close(id);
    const requests = (await events()).filter(event => 'multiAgent' in event);
    assert.deepEqual(requests.map(event => event.concurrentSummaries), [expected, expected]);
    assert.ok(requests.every(event => event.multiAgent && event.mcpConfigured));
  }
});

test('multi_agent turns on Codex sub-agents for started and resumed threads only when configured', async t => {
  const on = await setup(t, 'normal', { multiAgent: true });
  await on.runtime.start();
  const id = await on.runtime.open();
  await on.runtime.close(id);
  await on.runtime.open({ savedThreadId: id });
  await on.runtime.close(id);
  const configured = (await on.events()).filter(event => 'multiAgent' in event);
  assert.ok(configured.length >= 2 && configured.every(event => event.multiAgent === true && event.mcpConfigured));
  const off = await setup(t);
  await off.runtime.start();
  await off.runtime.close(await off.runtime.open());
  assert.ok((await off.events()).filter(event => 'multiAgent' in event).every(event => event.multiAgent === false));
});

// 2026-11-07: Codex 0.152+ offers update_plan only when enabled; without it the Hub never gets a task list from Codex.
test('update_plan is enabled for started and resumed threads so Codex can report its task list', async t => {
  const fixture = await setup(t);
  await fixture.runtime.start();
  const id = await fixture.runtime.open();
  await fixture.runtime.close(id);
  await fixture.runtime.open({ savedThreadId: id });
  await fixture.runtime.close(id);
  const configured = (await fixture.events()).filter(event => 'updatePlan' in event);
  assert.ok(configured.length >= 2 && configured.every(event => event.updatePlan === true && event.mcpConfigured));
});

test('a sub-agent approval is reviewed on its route thread while the route turn runs, and cancelled otherwise', () => {
  const runtime = new NativeRuntime({ executable: process.execPath, home: join(tmpdir(), 'synthetic-dedicated-home'),
    workspace: tmpdir(), token: 'synthetic-secret', hubUrl: 'http://127.0.0.1:65500', log: () => {} });
  const turn = { id: 'route-turn', terminal: false };
  runtime.threads.set('route-thread', { active: turn, closing: false });
  runtime.children.set('helper-thread', 'route-thread');
  runtime.children.set('nested-helper', 'helper-thread');
  const frames = [], requests = [];
  runtime._send = frame => frames.push(frame);
  runtime.on('approval', request => requests.push(request));
  for (const [id, threadId] of [['helper-request', 'helper-thread'], ['nested-request', 'nested-helper']]) {
    runtime._serverRequest({ id, method: 'item/commandExecution/requestApproval',
      params: { threadId, turnId: 'helper-turn', command: 'synthetic command', availableDecisions: ['accept', 'decline', 'cancel'] } });
  }
  assert.deepEqual(requests.map(request => [request.threadId, request.turnId, request.helperThreadId]),
    [['route-thread', 'route-turn', 'helper-thread'], ['route-thread', 'route-turn', 'nested-helper']]);
  assert.ok(requests.every(request => request.isCurrent()));
  assert.equal(requests[0].respond('accept'), true);
  assert.deepEqual(frames, [{ id: 'helper-request', result: { decision: 'accept' } }]);
  turn.terminal = true;
  assert.equal(requests[1].isCurrent(), false);
  assert.equal(requests[1].respond('accept'), false, 'a helper cannot be approved after the route turn ended');
  frames.length = 0;
  runtime._serverRequest({ id: 'stranger-request', method: 'item/commandExecution/requestApproval',
    params: { threadId: 'unknown-thread', turnId: 'other-turn', command: 'synthetic command' } });
  assert.deepEqual(frames, [{ id: 'stranger-request', result: { decision: 'cancel' } }], 'a thread that is no helper of a route is still refused');
});

test('native start and resume both use the selected per-session cwd', async t => {
  const { runtime, events } = await setup(t, 'workspace-cwd');
  await runtime.start();
  const cwd = join(runtime.options.workspace, 'per-thread-workspace');
  const id = await runtime.open({ cwd });
  await runtime.close(id);
  await runtime.open({ savedThreadId: id, cwd });
  await runtime.close(id);
  await assert.rejects(runtime.open({ cwd: 'relative-workspace' }), { code: 'CODEX_UNSUPPORTED' });
  assert.deepEqual((await events()).filter(event => 'requestedWorkspace' in event),
    [{ requestedWorkspace: true }, { requestedWorkspace: true }]);
});

test('workspace and full access pin distinct native policies through start, resume and every turn', async t => {
  const { runtime, events } = await setup(t, 'permission-native');
  await runtime.start();
  const workspace = await runtime.open({ permissionMode: 'workspace_write' });
  assert.equal(runtime.getPermissionMode(workspace), 'workspace_write');
  assert.deepEqual(await runtime.prompt(workspace, 'synthetic workspace command'), { status: 'completed' });
  await runtime.close(workspace);
  assert.equal(await runtime.open({ savedThreadId: workspace, permissionMode: 'workspace_write' }), workspace);
  assert.equal(await runtime.reconfigure(workspace, { model: null, reasoningEffort: null }), workspace);
  assert.equal(runtime.getPermissionMode(workspace), 'workspace_write');
  await runtime.close(workspace);
  const fork = await runtime.open({ forkThreadId: workspace, permissionMode: 'workspace_write' });
  assert.equal(runtime.getNativePermissionStatus(fork).actual, 'auto_review');
  await runtime.close(fork);
  const full = await runtime.open({ permissionMode: 'full_access' });
  assert.equal(runtime.getPermissionMode(full), 'full_access');
  assert.deepEqual(await runtime.prompt(full, 'synthetic full access command'), { status: 'completed' });
  const audit = await events();
  const opens = audit.filter(item => item.permissionSandbox);
  assert.deepEqual(opens.map(item => [item.permissionSandbox, item.permissionApproval, item.permissionReviewer]), [
    ['workspace-write', 'on-request', 'auto_review'], ['workspace-write', 'on-request', 'auto_review'],
    ['workspace-write', 'on-request', 'auto_review'], ['workspace-write', 'on-request', 'auto_review'],
    ['danger-full-access', 'never', 'user'],
  ]);
  assert.ok(opens.slice(0, 3).every(item => item.configuredWindowsPreserved));
  assert.deepEqual(opens[0].permissionConfig,
    { writable_roots: [], network_access: false, exclude_tmpdir_env_var: true, exclude_slash_tmp: true });
  assert.deepEqual(audit.filter(item => item.turnPermissionSandbox), [
    { turnPermissionApproval: 'on-request', turnPermissionReviewer: 'auto_review', turnPermissionSandbox: { type: 'workspaceWrite', writableRoots: [],
      networkAccess: false, excludeTmpdirEnvVar: true, excludeSlashTmp: true }, turnWorkspace: true },
    { turnPermissionApproval: 'never', turnPermissionReviewer: 'user', turnPermissionSandbox: { type: 'dangerFullAccess' }, turnWorkspace: true },
  ]);
});

test('native workspace permission cannot be confirmed with an additional writable root', async t => {
  const { runtime, events } = await setup(t, 'permission-extra-root');
  await runtime.start();
  await assert.rejects(runtime.open({ permissionMode: 'workspace_write' }), { code: 'PERMISSION_MODE_UNCONFIRMED' });
  assert.equal(runtime.getPermissionMode('synthetic-thread'), null);
  await assert.rejects(runtime.prompt('synthetic-thread', 'must never submit'), { code: 'CODEX_UNSUPPORTED' });
  assert.ok((await events()).some(item => item.method === 'thread/unsubscribe'));
});

test('missing or mismatched reviewers never confirm either permission profile', async t => {
  for (const mode of ['permission-reviewer-missing', 'permission-reviewer-wrong']) {
    for (const permissionMode of ['workspace_write', 'full_access']) {
      const { runtime, events } = await setup(t, mode);
      await runtime.start();
      await assert.rejects(runtime.open({ permissionMode }), { code: 'PERMISSION_MODE_UNCONFIRMED' });
      assert.equal(runtime.getPermissionMode('synthetic-thread'), null);
      assert.equal(runtime.getNativePermissionStatus('synthetic-thread'), null);
      const audit = await events();
      assert.equal(audit.filter(item => item.method === 'thread/start').length, 1);
      assert.equal(audit.some(item => item.method === 'turn/start'), false);
      assert.equal(audit.some(item => item.method === 'thread/unsubscribe'), true);
    }
  }
});

test('the legacy guardian reviewer is equivalent only in readback, not sent as the requested mode', async t => {
  const { runtime, events } = await setup(t, 'permission-reviewer-legacy');
  await runtime.start();
  const id = await runtime.open({ permissionMode: 'workspace_write' });
  assert.deepEqual(runtime.getNativePermissionStatus(id), {
    requested: 'auto_review', actual: 'auto_review', confirmed: true, source: 'thread/start',
  });
  await runtime.prompt(id, 'synthetic command');
  assert.ok((await events()).filter(item => item.permissionSandbox).every(item => item.permissionReviewer === 'auto_review'));
  assert.ok((await events()).filter(item => item.turnPermissionSandbox).every(item => item.turnPermissionReviewer === 'auto_review'));
});

test('resume must independently confirm reviewer instead of inheriting a prior successful open', async t => {
  const { runtime, events } = await setup(t, 'permission-resume-reviewer-missing');
  await runtime.start();
  const id = await runtime.open({ permissionMode: 'workspace_write' });
  await runtime.close(id);
  await assert.rejects(runtime.open({ savedThreadId: id, permissionMode: 'workspace_write' }), { code: 'PERMISSION_MODE_UNCONFIRMED' });
  assert.equal(runtime.getPermissionMode(id), null);
  assert.equal((await events()).filter(item => item.method === 'thread/resume').length, 1);
});

test('managed permission constraints cannot be weakened or retried as another reviewer', async t => {
  for (const mode of ['permission-requirements-reviewer', 'permission-requirements-policy', 'permission-requirements-sandbox']) {
    const { runtime, events } = await setup(t, mode);
    await runtime.start();
    await assert.rejects(runtime.open({ permissionMode: 'workspace_write' }), {
      code: 'PERMISSION_MODE_UNCONFIRMED', nativeStage: 'permissions_prepare',
    });
    const audit = await events();
    assert.equal(audit.filter(item => item.method === 'configRequirements/read').length, 1);
    assert.equal(audit.some(item => item.method === 'thread/start'), false);
  }
  const legacy = await setup(t, 'permission-requirements-legacy');
  await legacy.runtime.start();
  const id = await legacy.runtime.open({ permissionMode: 'workspace_write' });
  assert.equal(legacy.runtime.getNativePermissionStatus(id).confirmed, true);
});

test('an older requirements endpoint still needs native readback, and a native rejection is never resubmitted', async t => {
  const old = await setup(t, 'permission-requirements-unsupported');
  await old.runtime.start();
  const id = await old.runtime.open({ permissionMode: 'workspace_write' });
  assert.equal(old.runtime.getNativePermissionStatus(id).actual, 'auto_review');
  assert.equal((await old.events()).filter(item => item.method === 'configRequirements/read').length, 1);
  const rejected = await setup(t, 'permission-server-reject');
  await rejected.runtime.start();
  await assert.rejects(rejected.runtime.open({ permissionMode: 'workspace_write' }), { code: 'CODEX_REQUEST_FAILED' });
  assert.equal((await rejected.events()).filter(item => item.method === 'thread/start').length, 1);
  assert.equal((await rejected.events()).some(item => item.method === 'turn/start'), false);
});

test('thread settings invalidate reviewer or sandbox drift before another input can run', async t => {
  const { runtime, events } = await setup(t, 'permission-native');
  await runtime.start();
  const id = await runtime.open({ permissionMode: 'workspace_write' });
  await runtime._request('synthetic/permission-settings', { threadId: 'synthetic-helper', reviewer: 'user' });
  assert.equal(runtime.getNativePermissionStatus(id).confirmed, true, 'another thread cannot alter the root permission state');
  await runtime._request('synthetic/permission-settings', { threadId: id, reviewer: 'user' });
  assert.deepEqual(runtime.getNativePermissionStatus(id), {
    requested: 'auto_review', actual: 'user', confirmed: false, source: 'thread/settings/updated',
  });
  assert.equal(runtime.getPermissionMode(id), null);
  let submitted = false;
  await assert.rejects(runtime.prompt(id, 'must not submit', { onInputSubmitted: () => { submitted = true; } }), {
    code: 'PERMISSION_MODE_UNCONFIRMED', nativeInputNotSubmitted: true,
  });
  assert.equal(submitted, false);
  assert.equal((await events()).some(item => item.method === 'turn/start'), false);
  await runtime._request('synthetic/permission-settings', { threadId: id, reviewer: 'guardian_subagent' });
  assert.equal(runtime.getPermissionMode(id), 'workspace_write');
  await runtime.prompt(id, 'synthetic verified command');
  await runtime._request('synthetic/permission-settings', { threadId: id, reviewer: 'auto_review', widen: true });
  assert.equal(runtime.getPermissionMode(id), null, 'matching reviewer alone cannot hide a widened sandbox');
  assert.deepEqual((await events()).filter(item => 'experimentalApi' in item), [{ experimentalApi: true }]);
});

test('idle permission changes preserve the native thread and synchronize attachment scope after readback', async t => {
  const { runtime, events } = await setup(t, 'permission-native');
  runtime.options.stateDir = join(runtime.options.home, 'state');
  await runtime.start();
  const id = await runtime.open({ permissionMode: 'workspace_write' });
  const applied = [];
  runtime.on('permission-mode-applied', event => applied.push(event));
  assert.deepEqual(await runtime.setPermissionMode(id, 'full_access'), { state: 'applied', permissionMode: 'full_access' });
  const state = runtime.threads.get(id).attachmentPermissionState;
  assert.equal(JSON.parse(await readFile(state, 'utf8')).permission_mode, 'full_access');
  assert.deepEqual(await runtime.setPermissionMode(id, 'workspace_write'), { state: 'applied', permissionMode: 'workspace_write' });
  assert.equal(JSON.parse(await readFile(state, 'utf8')).permission_mode, 'workspace_write');
  assert.deepEqual(applied.map(event => [event.threadId, event.permissionMode]), [[id, 'full_access'], [id, 'workspace_write']]);
  const audit = await events();
  assert.deepEqual(audit.filter(event => 'experimentalApi' in event), [{ experimentalApi: true }]);
  assert.equal(audit.filter(event => event.method === 'initialize').length, 1);
  assert.equal(audit.some(event => event.method === 'turn/settings/update'), false);
  assert.equal(audit.filter(event => event.method === 'thread/start').length, 1);
  assert.equal(audit.some(event => ['thread/resume', 'thread/unsubscribe', 'turn/interrupt'].includes(event.method)), false);
});

test('busy permission changes apply only at the next turn boundary and revoke full attachment access immediately', async t => {
  const { runtime, events } = await setup(t, 'permission-live-hold');
  runtime.options.stateDir = join(runtime.options.home, 'state');
  await runtime.start();
  const id = await runtime.open({ permissionMode: 'full_access' });
  const started = new Promise(resolve => runtime.once('native-turn-started', resolve));
  const main = runtime.prompt(id, 'synthetic held turn');
  await started;
  const state = runtime.threads.get(id).attachmentPermissionState;
  const applied = new Promise(resolve => runtime.once('permission-mode-applied', resolve));
  assert.deepEqual(await runtime.setPermissionMode(id, 'workspace_write'), { state: 'deferred', permissionMode: 'full_access' });
  assert.equal(runtime.getPermissionMode(id), 'full_access');
  assert.equal(runtime.threads.get(id).active.permissionMode, 'full_access', 'the old turn retains its captured policy');
  assert.equal(JSON.parse(await readFile(state, 'utf8')).permission_mode, 'workspace_write');
  await runtime._request('synthetic/complete', {});
  await main;
  assert.deepEqual(await applied, { threadId: id, permissionMode: 'workspace_write' });
  const nextStarted = new Promise(resolve => runtime.once('native-turn-started', resolve));
  const next = runtime.prompt(id, 'synthetic next turn');
  await nextStarted;
  await runtime._request('synthetic/complete', {});
  await next;
  const audit = await events();
  assert.deepEqual(audit.filter(event => event.turnPermissionReviewer).map(event => event.turnPermissionReviewer), ['user', 'auto_review']);
  assert.equal(audit.some(event => event.method === 'turn/interrupt'), false);
});

test('an unobserved permission ACK fails closed and a rejected change never reopens the thread', async t => {
  const missing = await setup(t, 'permission-live-ack');
  await missing.runtime.start();
  const id = await missing.runtime.open({ permissionMode: 'workspace_write' });
  await assert.rejects(missing.runtime.setPermissionMode(id, 'full_access'), {
    code: 'PERMISSION_MODE_UNCONFIRMED', actualPermissionMode: null,
  });
  assert.equal(missing.runtime.getPermissionMode(id), null, 'an ACK cannot preserve a stale claim about effective permissions');
  assert.equal((await missing.events()).filter(event => event.method === 'thread/settings/update').length, 1);
  const rejected = await setup(t, 'permission-live-reject');
  rejected.runtime.options.stateDir = join(rejected.runtime.options.home, 'state');
  await rejected.runtime.start();
  const full = await rejected.runtime.open({ permissionMode: 'full_access' });
  await assert.rejects(rejected.runtime.setPermissionMode(full, 'workspace_write'), {
    code: 'PERMISSION_MODE_UNCONFIRMED', actualPermissionMode: 'full_access',
  });
  assert.equal(JSON.parse(await readFile(rejected.runtime.threads.get(full).attachmentPermissionState, 'utf8')).permission_mode, 'workspace_write');
  const audit = await rejected.events();
  assert.equal(audit.filter(event => event.method === 'thread/start').length, 1);
  assert.equal(audit.some(event => ['thread/resume', 'thread/unsubscribe', 'turn/interrupt'].includes(event.method)), false);
});

test('a newer busy permission intent supersedes a staged full-access upgrade', async t => {
  const { runtime } = await setup(t, 'permission-live-hold');
  runtime.options.stateDir = join(runtime.options.home, 'state');
  await runtime.start();
  const id = await runtime.open({ permissionMode: 'workspace_write' });
  const started = new Promise(resolve => runtime.once('native-turn-started', resolve));
  const main = runtime.prompt(id, 'synthetic held turn');
  await started;
  assert.equal((await runtime.setPermissionMode(id, 'full_access')).state, 'deferred');
  assert.equal((await runtime.setPermissionMode(id, 'workspace_write')).state, 'deferred');
  const observed = [];
  const applied = new Promise(resolve => runtime.once('permission-mode-applied', resolve));
  runtime.on('permission-mode-applied', event => observed.push(event.permissionMode));
  await runtime._request('synthetic/complete', {});
  await main; await applied;
  assert.deepEqual(observed, ['workspace_write']);
  assert.equal(JSON.parse(await readFile(runtime.threads.get(id).attachmentPermissionState, 'utf8')).permission_mode, 'workspace_write');
});

test('a new permission intent fences a deferred boundary completion already in flight', async t => {
  const { runtime } = await setup(t, 'permission-live-hold');
  runtime.options.stateDir = join(runtime.options.home, 'state');
  await runtime.start();
  const id = await runtime.open({ permissionMode: 'workspace_write' });
  const started = new Promise(resolve => runtime.once('native-turn-started', resolve));
  const main = runtime.prompt(id, 'synthetic held turn');
  await started;
  await runtime.setPermissionMode(id, 'full_access');
  let entered, release;
  const reached = new Promise(resolve => { entered = resolve; });
  const held = new Promise(resolve => { release = resolve; });
  const commit = runtime._commitPermissionMode.bind(runtime);
  runtime._commitPermissionMode = async (...args) => {
    if (args[2].mode === 'full_access') { entered(); await held; }
    return commit(...args);
  };
  const applied = [], failed = [];
  runtime.on('permission-mode-applied', event => applied.push(event.permissionMode));
  runtime.on('permission-mode-failed', event => failed.push(event));
  await runtime._request('synthetic/complete', {});
  await reached;
  const latest = runtime.setPermissionMode(id, 'workspace_write');
  release();
  await main;
  assert.deepEqual(await latest, { state: 'applied', permissionMode: 'workspace_write' });
  assert.deepEqual(applied, ['workspace_write']);
  assert.deepEqual(failed, [], 'a stale boundary failure cannot replace the latest request');
  assert.equal(JSON.parse(await readFile(runtime.threads.get(id).attachmentPermissionState, 'utf8')).permission_mode, 'workspace_write');
});

test('a deferred attachment commit failure reports its requested mode and blocks the next input', async t => {
  const { runtime, events } = await setup(t, 'permission-live-hold');
  runtime.options.stateDir = join(runtime.options.home, 'state');
  await runtime.start();
  const id = await runtime.open({ permissionMode: 'workspace_write' });
  const started = new Promise(resolve => runtime.once('native-turn-started', resolve));
  const main = runtime.prompt(id, 'synthetic held turn');
  await started;
  await runtime.setPermissionMode(id, 'full_access');
  const failed = new Promise(resolve => runtime.once('permission-mode-failed', resolve));
  runtime.threads.get(id).attachmentPermissionState = join(runtime.options.home, 'missing-directory', 'mode.json');
  await runtime._request('synthetic/complete', {});
  await main;
  assert.deepEqual(await failed, { threadId: id, requestedPermissionMode: 'full_access', permissionMode: null,
    code: 'PERMISSION_MODE_UNCONFIRMED' });
  await assert.rejects(runtime.prompt(id, 'must not submit'), { code: 'PERMISSION_MODE_UNCONFIRMED', nativeInputNotSubmitted: true });
  assert.equal((await events()).filter(event => event.method === 'turn/start').length, 1);
});

test('a full-first Windows thread prepares sandbox capability without changing its initial full policy', async t => {
  const { runtime, events } = await setup(t, 'permission-live-windows');
  await runtime.start();
  runtime.options.windows = { workspace: 'C:\\synthetic\\workspace' };
  const id = await runtime.open({ permissionMode: 'full_access' });
  const opened = (await events()).find(event => event.permissionSandbox);
  assert.equal(opened.permissionSandbox, 'danger-full-access');
  assert.equal(opened.permissionApproval, 'never');
  assert.equal(opened.configuredWindowsSandbox, 'unelevated');
  assert.deepEqual(await runtime.setPermissionMode(id, 'workspace_write'), { state: 'applied', permissionMode: 'workspace_write' });
  assert.equal(runtime.getNativePermissionStatus(id).actual, 'auto_review');
});

test('configured model and effort are confirmed on create and resume and pinned on every turn', async t => {
  const { runtime, events } = await setup(t, 'settings', { model: 'synthetic-model', reasoningEffort: 'high' });
  const metadata = [];
  runtime.on('metadata', value => metadata.push(value));
  await runtime.start();
  const id = await runtime.open();
  await runtime.prompt(id, 'synthetic first');
  await runtime.prompt(id, 'synthetic second');
  await runtime.close(id);
  await runtime.open({ savedThreadId: id });
  await runtime.prompt(id, 'synthetic resumed');
  assert.equal(metadata.length, 2);
  assert.ok(metadata.every(value => value.model === 'synthetic-model' && value.reasoningEffort === 'high'));
  const audit = await events();
  assert.equal(audit.filter(value => value.modelConfigured && value.effortConfigured).length, 2);
  assert.equal(audit.filter(value => value.turnModelConfigured && value.turnEffortConfigured).length, 3);
});

test('an effort-only setting validates the actual inherited thread model', async t => {
  const { runtime, events } = await setup(t, 'settings', { reasoningEffort: 'high' });
  await runtime.start();
  const id = await runtime.open();
  await runtime.prompt(id, 'synthetic inherited model');
  assert.equal(runtime.getMetadata(id).model, 'synthetic-model');
  assert.ok((await events()).some(value => value.turnEffortConfigured && !value.turnModelConfigured));
});

test('model-only configuration preserves the native effort default', async t => {
  const { runtime, events } = await setup(t, 'settings', { model: 'synthetic-model' });
  await runtime.start();
  const id = await runtime.open();
  assert.equal(runtime.getMetadata(id).reasoningEffort, 'medium');
  await runtime.prompt(id, 'synthetic inherited effort');
  assert.ok((await events()).some(value => value.turnModelConfigured && !value.turnEffortConfigured));
});

test('native model catalog pagination is followed before validating selection', async t => {
  const { runtime, events } = await setup(t, 'settings-paged', { model: 'synthetic-model', reasoningEffort: 'high' });
  await runtime.start();
  await runtime.open();
  assert.equal((await events()).filter(value => value.method === 'model/list').length, 2);
});

for (const [mode, options] of [
  ['settings', { model: 'unavailable-model' }],
  ['settings', { model: 'synthetic-model', reasoningEffort: 'unavailable-effort' }],
  ['settings-catalog-loop', { model: 'synthetic-model' }],
  ['settings-catalog-invalid', { model: 'synthetic-model' }],
]) {
  test(`unavailable or invalid native catalog blocks thread creation (${mode}, ${JSON.stringify(options)})`, async t => {
    const { runtime, events } = await setup(t, mode, options);
    await runtime.start();
    await assert.rejects(runtime.open(), { code: 'CODEX_UNSUPPORTED' });
    assert.equal((await events()).some(value => value.method === 'thread/start'), false);
    assert.equal(runtime.metadata.size, 0);
  });
}

for (const mode of ['settings-ignore-model', 'settings-ignore-effort', 'settings-active', 'settings-inherited-unavailable']) {
  test(`unconfirmed native settings fail closed and publish no metadata (${mode})`, async t => {
    const { runtime, events } = await setup(t, mode,
      mode === 'settings-inherited-unavailable' ? { reasoningEffort: 'high' } : { model: 'synthetic-model', reasoningEffort: 'high' });
    const seen = [];
    runtime.on('metadata', value => seen.push(value));
    await runtime.start();
    await assert.rejects(runtime.open(), { code: 'CODEX_UNSUPPORTED' });
    assert.deepEqual(seen, []);
    assert.equal(runtime.metadata.size, 0);
    assert.equal(runtime.ready, false);
    await assert.rejects(runtime.prompt('synthetic-thread', 'synthetic blocked'), { code: 'CODEX_UNSUPPORTED' });
    assert.equal((await events()).some(value => value.method === 'turn/start'), false);
  });
}

test('resume must confirm new effort; stale native metadata cannot report ready', async t => {
  const { runtime } = await setup(t, 'settings-resume-ignore', { model: 'synthetic-model', reasoningEffort: 'high' });
  await runtime.start();
  const id = await runtime.open();
  await runtime.close(id);
  await assert.rejects(runtime.open({ savedThreadId: id }), { code: 'CODEX_UNSUPPORTED' });
  assert.equal(runtime.getMetadata(id), null);
  assert.equal(runtime.ready, false);
});

test('a native settings rejection never emits configured metadata or starts a turn', async t => {
  const { runtime, events } = await setup(t, 'settings-reject', { model: 'synthetic-model', reasoningEffort: 'high' });
  await runtime.start();
  await assert.rejects(runtime.open(), { code: 'CODEX_REQUEST_FAILED', nativeStage: 'thread_start', nativeMethod: 'thread/start' });
  assert.equal(runtime.metadata.size, 0);
  assert.equal((await events()).some(value => value.method === 'turn/start'), false);
});

test('completion before turn/start response does not lose completion or poison next turn', async t => {
  const { runtime } = await setup(t, 'early');
  const seen = [];
  const items = [];
  runtime.on('metric-item', event => items.push(event));
  runtime.on('native-turn-started', event => seen.push(['started', event]));
  runtime.on('native-turn-completed', event => seen.push(['completed', event]));
  await runtime.start();
  const id = await runtime.open();
  assert.deepEqual(await runtime.prompt(id, 'synthetic first'), { status: 'completed' });
  assert.deepEqual(await runtime.prompt(id, 'synthetic second'), { status: 'completed' });
  assert.deepEqual(seen, [
    ['started', { threadId: id, turnId: 'synthetic-turn' }],
    ['completed', { threadId: id, turnId: 'synthetic-turn', status: 'completed' }],
    ['started', { threadId: id, turnId: 'synthetic-turn-2' }],
    ['completed', { threadId: id, turnId: 'synthetic-turn-2', status: 'completed' }],
  ]);
  assert.deepEqual(items, [], 'items after an early terminal notification stay discarded');
});

test('native metrics expose only owned safe item projections and suppress duplicate or late events', async t => {
  const { runtime, logs } = await setup(t, 'metrics');
  const items = [], turns = [], usage = [], models = [], order = [];
  runtime.on('metric-item', event => items.push(event));
  runtime.on('native-turn-started', event => { turns.push(['started', event]); order.push('started'); });
  runtime.on('native-turn-completed', event => turns.push(['completed', event]));
  runtime.on('model-rerouted', event => { models.push(event); order.push('model'); });
  runtime.on('usage', event => usage.push(event));
  await runtime.start();
  const id = await runtime.open();
  for (const expectedTurnId of ['synthetic-turn', 'synthetic-turn-2']) {
    assert.deepEqual(await runtime.prompt(id, 'synthetic metrics'), { status: 'completed' });
    const current = items.filter(item => item.turnId === expectedTurnId);
    assert.equal(current.length, 11, 'one shell start/completion plus nine distinct terminal items');
    assert.ok(current.every(item => item.threadId === id));
    assert.deepEqual(current.map(item => [item.itemId, item.phase, item.kind, item.status, item.durationMs, item.compaction]), [
      ['shell', 'started', 'shell', 'running', null, false],
      ['shell', 'completed', 'shell', 'completed', 17, false],
      ['file', 'completed', 'file_write', 'cancelled', null, false],
      ['hub', 'completed', 'hub', 'failed', 0, false],
      ['mcp', 'completed', 'other', 'completed', null, false],
      ['dynamic', 'completed', 'other', 'completed', null, false],
      ['delegate', 'completed', 'delegate', 'cancelled', null, false],
      ['web', 'completed', 'network', 'completed', null, false],
      ['image', 'completed', 'file_read', 'completed', null, false],
      ['compact', 'completed', null, 'completed', null, true],
      ['unexpected-status', 'completed', 'other', 'unknown', null, false],
    ]);
    for (const item of current) {
      assert.deepEqual(Object.keys(item).sort(),
        ['compaction', 'durationMs', 'itemId', 'kind', 'phase', 'receivedAt', 'receivedTick', 'status', 'threadId', 'turnId']);
      assert.ok(Number.isFinite(Date.parse(item.receivedAt)));
      assert.ok(Number.isFinite(item.receivedTick) && item.receivedTick >= 0);
    }
  }
  assert.deepEqual(turns.map(([phase, event]) => [phase, event.turnId]), [
    ['started', 'synthetic-turn'], ['completed', 'synthetic-turn'],
    ['started', 'synthetic-turn-2'], ['completed', 'synthetic-turn-2'],
  ]);
  assert.deepEqual(usage, [], 'late usage of another turn cannot affect the owned turn');
  assert.deepEqual(models, [
    { threadId: id, turnId: 'synthetic-turn', model: 'actual-model' },
    { threadId: id, turnId: 'synthetic-turn-2', model: 'actual-model' },
  ]);
  assert.deepEqual(order, ['started', 'model', 'started', 'model']);
  assert.doesNotMatch(JSON.stringify({ items, turns, models, logs }), /synthetic-secret|arguments|command|result|text|old-unowned|foreign|fromModel|reason/);
  assert.deepEqual(logs, []);
});

test('early metrics have a 20000-event bound and emit one gap only after confirming the owned turn', async t => {
  const { runtime } = await setup(t);
  const turn = runtime._turn();
  runtime.threads.set('synthetic-thread', { active: turn, closing: null });
  const seen = [];
  for (const name of ['native-turn-started', 'metric-item', 'metric-gap', 'native-turn-completed']) {
    runtime.on(name, event => seen.push([name, event]));
  }
  const params = { threadId: 'synthetic-thread', turnId: 'synthetic-turn',
    item: { id: 'synthetic-item', type: 'commandExecution' } };
  for (let index = 0; index < 20_000; index++) runtime._metricItem('started', params);
  assert.equal(turn.earlyMetrics.length, 20_000);
  assert.equal(turn.metricsDisabled, false);
  runtime._metricItem('started', params);
  assert.equal(turn.earlyMetrics.length, 0);
  assert.equal(turn.metricItems.size, 0);
  assert.equal(turn.metricsDisabled, true);
  assert.deepEqual(seen, [], 'an unconfirmed ID cannot leave the adapter in a gap event');
  runtime._beginNativeTurn('synthetic-thread', turn, 'synthetic-turn');
  runtime._metricItem('completed', params);
  runtime._complete('synthetic-thread', { id: 'synthetic-turn', status: 'completed' });
  assert.deepEqual(await turn.done.promise, { status: 'completed' });
  assert.deepEqual(seen, [
    ['native-turn-started', { threadId: 'synthetic-thread', turnId: 'synthetic-turn' }],
    ['metric-gap', { threadId: 'synthetic-thread', turnId: 'synthetic-turn' }],
    ['native-turn-completed', { threadId: 'synthetic-thread', turnId: 'synthetic-turn', status: 'completed' }],
  ]);
});

test('10000 distinct metric items are bounded without failing or interrupting the model turn', async t => {
  const { runtime } = await setup(t);
  const turn = runtime._turn();
  runtime.threads.set('synthetic-thread', { active: turn, closing: null });
  const gaps = [];
  let items = 0;
  runtime.on('metric-gap', event => gaps.push(event));
  runtime.on('metric-item', () => items++);
  runtime._beginNativeTurn('synthetic-thread', turn, 'synthetic-turn');
  const params = itemId => ({ threadId: 'synthetic-thread', turnId: 'synthetic-turn',
    item: { id: itemId, type: 'commandExecution', status: 'completed' } });
  for (let index = 0; index < 10_000; index++) runtime._metricItem('completed', params(`item-${index}`));
  assert.equal(turn.metricItems.size, 10_000);
  assert.equal(turn.metricsDisabled, false);
  runtime._metricItem('completed', params('item-overflow'));
  runtime._metricItem('started', params('later-item'));
  assert.equal(turn.metricItems.size, 0);
  assert.equal(turn.metricsDisabled, true);
  assert.equal(items, 10_000);
  assert.deepEqual(gaps, [{ threadId: 'synthetic-thread', turnId: 'synthetic-turn' }]);
  runtime._complete('synthetic-thread', { id: 'synthetic-turn', status: 'completed' });
  assert.deepEqual(await turn.done.promise, { status: 'completed' });
  assert.equal(runtime.failure, null);
});

test('unconfirmed model reroutes retain at most eight safe candidates and publish only the confirmed latest value', async t => {
  const { runtime } = await setup(t);
  const turn = runtime._turn();
  runtime.threads.set('synthetic-thread', { active: turn, closing: null });
  const seen = [];
  runtime.on('model-rerouted', event => seen.push(event));
  for (let index = 0; index < 9; index++) runtime._modelRerouted({
    threadId: 'synthetic-thread', turnId: `turn-${index}`, toModel: 'safe-model',
    fromModel: 'synthetic-secret', reason: 'synthetic-secret',
  });
  assert.equal(turn.earlyReroutes.size, 8);
  runtime._modelRerouted({ threadId: 'synthetic-thread', turnId: 'turn-0', toModel: 'latest-model' });
  assert.deepEqual(seen, []);
  runtime._beginNativeTurn('synthetic-thread', turn, 'turn-0');
  assert.equal(turn.earlyReroutes.size, 0);
  assert.deepEqual(seen, [{ threadId: 'synthetic-thread', turnId: 'turn-0', model: 'latest-model' }]);
  runtime._complete('synthetic-thread', { id: 'turn-0', status: 'completed' });
  assert.deepEqual(await turn.done.promise, { status: 'completed' });
});

test('unaccounted tool items invalidate only the owned turn and ordinary display items do not', async t => {
  const { runtime } = await setup(t);
  const gaps = [];
  runtime.on('metric-gap', event => gaps.push(event));
  for (const type of ['sleep', 'imageGeneration', 'functionCallOutput']) {
    const turn = runtime._turn();
    runtime.threads.set('synthetic-thread', { active: turn, closing: null });
    const params = (itemType, turnId = 'synthetic-turn') => ({ threadId: 'synthetic-thread', turnId,
      item: { id: `item-${itemType}`, type: itemType, text: 'synthetic-secret', output: 'synthetic-secret' } });
    runtime._metricItem('completed', params(type, 'unowned-turn'));
    runtime._beginNativeTurn('synthetic-thread', turn, 'synthetic-turn');
    assert.equal(turn.metricsDisabled, false, 'a queued foreign turn cannot invalidate this prompt');
    for (const displayType of ['userMessage', 'agentMessage', 'plan', 'reasoning', 'enteredReviewMode', 'exitedReviewMode', 'subAgentActivity']) {
      runtime._metricItem('completed', params(displayType));
    }
    assert.equal(turn.metricsDisabled, false);
    const before = gaps.length;
    runtime._metricItem('completed', params(type));
    runtime._metricItem('completed', params(type));
    assert.equal(turn.metricsDisabled, true);
    assert.equal(gaps.length, before + 1);
    runtime._complete('synthetic-thread', { id: 'synthetic-turn', status: 'completed' });
    assert.deepEqual(await turn.done.promise, { status: 'completed' });
  }
  assert.deepEqual(gaps, Array.from({ length: 3 }, () => ({ threadId: 'synthetic-thread', turnId: 'synthetic-turn' })));
  assert.doesNotMatch(JSON.stringify(gaps), /synthetic-secret|text|output/);
});

test('close waits for actual turn terminal before unsubscribing', async t => {
  const { runtime, events } = await setup(t, 'hold');
  await runtime.start();
  const id = await runtime.open();
  const result = runtime.prompt(id, 'synthetic hold');
  await runtime.close(id);
  assert.deepEqual(await result, { status: 'interrupted' });
  const audit = await events();
  const terminal = audit.findIndex(event => event.terminal);
  const unsubscribe = audit.findIndex(event => event.method === 'thread/unsubscribe');
  assert.ok(terminal !== -1 && unsubscribe > terminal);
  assert.ok(audit.find(event => event.unsubscribedAfterTerminal));
});

for (const mode of ['steer-accepted', 'steer-images', 'steer-unsupported', 'steer-ended', 'steer-uncertain']) {
  test(`native ${mode} stays pinned to the original owned turn`, async t => {
    const { runtime, events } = await setup(t, mode);
    await runtime.start();
    const thread = await runtime.open();
    assert.equal(runtime.steerTarget(thread), null);
    const started = Promise.withResolvers();
    runtime.once('native-turn-started', started.resolve);
    const turn = runtime.prompt(thread, 'synthetic original prompt');
    const { turnId } = await started.promise;
    assert.equal(runtime.steerTarget(thread), turnId);
    assert.equal(await runtime.steer(thread, 'wrong-turn', 'not submitted'), false);
    if (mode === 'steer-uncertain') {
      await assert.rejects(runtime.steer(thread, turnId, 'synthetic steer'), { code: 'STEER_UNCONFIRMED' });
    } else {
      const options = mode === 'steer-images' ? { images: [
        { mediaType: 'image/png', bytes: Buffer.from('iVBORw0KGgo=', 'base64') },
        { mediaType: 'application/octet-stream', bytes: Buffer.from('synthetic') },
      ] } : undefined;
      assert.equal(runtime.acceptsSteeringImages, true);
      assert.equal(await runtime.steer(thread, turnId, 'synthetic steer', options), ['steer-accepted', 'steer-images'].includes(mode));
    }
    assert.equal(runtime.steerTarget(thread), mode === 'steer-unsupported' ? null : turnId);
    assert.equal(await runtime.cancel(thread), 'interrupted');
    await turn;
    assert.equal(runtime.steerTarget(thread), null);
    const audit = await events();
    assert.equal(audit.filter(item => item.method === 'turn/start').length, 1);
    assert.deepEqual(audit.filter(item => 'steerMatched' in item), [{ steerMatched: true }]);
  });
}

test('native execution ignores legacy total deadlines and manual interruption preserves the thread', async t => {
  const { runtime, events } = await setup(t, 'hold');
  await runtime.start();
  const id = await runtime.open();
  let settled = false;
  const result = runtime.prompt(id, 'synthetic unlimited turn', { timeoutMs: 10 }).then(value => { settled = true; return value; });
  await delay(90);
  assert.equal(settled, false);
  assert.equal((await events()).some(event => event.method === 'turn/interrupt'), false);
  assert.equal(await runtime.cancel(id), 'interrupted');
  assert.deepEqual(await result, { status: 'interrupted' });
  assert.equal(runtime.threads.has(id), true);
  assert.equal((await events()).some(event => event.method === 'thread/unsubscribe'), false);
  await runtime.close(id);
  assert.ok((await events()).some(event => event.terminal));
});

test('a native turn that finishes before its delayed start confirmation is already finished, not interrupted', async t => {
  const { runtime, events } = await setup(t, 'early');
  await runtime.start();
  const id = await runtime.open();
  const result = runtime.prompt(id, 'synthetic early completion');
  const stop = runtime.cancel(id);
  assert.deepEqual(await result, { status: 'completed' });
  assert.equal(await stop, 'already_finished');
  assert.equal((await events()).some(event => event.method === 'turn/interrupt'), false);
});

test('natural completion during an interrupt roundtrip is acknowledged truthfully and cannot stop a successor', async t => {
  const { runtime, events } = await setup(t, 'finish-during-interrupt');
  await runtime.start();
  const id = await runtime.open();
  const first = runtime.prompt(id, 'synthetic first completion race');
  const stop = runtime.cancel(id);
  assert.deepEqual(await first, { status: 'completed' });
  let nextFinished = false;
  const next = runtime.prompt(id, 'synthetic successor').then(result => { nextFinished = true; return result; });
  assert.equal(await stop, 'already_finished');
  assert.equal(nextFinished, false);
  assert.equal((await events()).filter(event => event.method === 'turn/interrupt').length, 1);
  assert.equal(await runtime.cancel(id), 'already_finished');
  assert.deepEqual(await next, { status: 'completed' });
});

for (const decision of ['accept', 'decline', 'cancel']) {
  test(`approval ${decision} uses original request ID, rejects persistent decisions and redacts review`, async t => {
    const { runtime, logs, events } = await setup(t, 'approval-command');
    runtime.on('approval', approval => {
      assert.equal(approval.id, 'approval-42');
      assert.equal(approval.kind, 'command');
      assert.equal(approval.review.summary, 'echo [redacted]');
      assert.match(approval.review.fingerprint, /^[a-f0-9]{64}$/);
      assert.equal(approval.respond('acceptForSession'), false);
      assert.equal(approval.respond({ acceptWithExecpolicyAmendment: {} }), false);
      assert.equal(approval.respond(decision), true);
      assert.equal(approval.respond('accept'), false);
    });
    await runtime.start();
    const id = await runtime.open();
    assert.deepEqual(await runtime.prompt(id, 'synthetic approval'), { status: decision === 'cancel' ? 'interrupted' : 'completed' });
    const audit = await events();
    assert.ok(audit.some(event => event.responseId === 'approval-42' && event.decision === decision));
    assert.ok(audit.some(event => event.responseId === 'unsupported' && event.errorCode === -32601));
    assert.deepEqual(logs, []);
  });
}

for (const mode of ['approval-session-explicit', 'approval-session-baseline']) {
  test(`${mode}: native session approval is returned only to the offered original request`, async t => {
    const { runtime, events } = await setup(t, mode);
    runtime.on('approval', approval => {
      assert.ok(approval.decisions.includes('acceptForSession'));
      assert.equal(approval.respond({ acceptWithExecpolicyAmendment: { execpolicy_amendment: ['synthetic'] } }), false);
      assert.equal(approval.respond('acceptForSession'), true);
      assert.equal(approval.respond('acceptForSession'), false);
    });
    await runtime.start();
    const id = await runtime.open();
    assert.deepEqual(await runtime.prompt(id, 'synthetic request'), { status: 'completed' });
    assert.ok((await events()).some(event => event.responseId === 'approval-42' && event.decision === 'acceptForSession'));
  });
}

for (const mode of ['approval-session-future', 'approval-session-not-offered']) {
  test(`${mode}: absent or narrowed session capability never expands the available decision set`, async t => {
    const { runtime } = await setup(t, mode);
    runtime.on('approval', approval => {
      assert.equal(approval.decisions.includes('acceptForSession'), false);
      assert.equal(approval.respond('acceptForSession'), false);
      assert.equal(approval.respond('accept'), true);
    });
    await runtime.start();
    const id = await runtime.open();
    assert.deepEqual(await runtime.prompt(id, 'synthetic request'), { status: 'completed' });
  });
}

for (const mode of ['approval-file', 'approval-inline']) {
  test(`${mode} cannot offer blind or unsafe approval`, async t => {
    const { runtime } = await setup(t, mode);
    let approvals = 0;
    runtime.on('approval', approval => {
      approvals++;
      assert.equal(approval.review, null);
      assert.equal(approval.reviewUnavailable, mode === 'approval-file' ? 'file_change' : 'inline_credentials');
      assert.equal(approval.respond('decline'), true);
    });
    await runtime.start();
    const id = await runtime.open();
    assert.deepEqual(await runtime.prompt(id, 'synthetic request'), { status: 'completed' });
    assert.equal(approvals, 1);
  });
}

test('approval without a handler is cancelled', async t => {
  const { runtime } = await setup(t, 'approval-command');
  await runtime.start();
  const id = await runtime.open();
  assert.deepEqual(await runtime.prompt(id, 'synthetic request'), { status: 'interrupted' });
});

test('native approval retains its original turn identity through a delayed Hub authorization', () => {
  for (const changed of ['terminal', 'turn', 'thread', 'closing']) {
    const runtime = new NativeRuntime({ executable: process.execPath, home: join(tmpdir(), 'synthetic-dedicated-home'),
      workspace: tmpdir(), token: 'synthetic-secret', hubUrl: 'http://127.0.0.1:65500', log: () => {} });
    const turn = { id: 'synthetic-turn', terminal: false };
    const thread = { active: turn, closing: false };
    runtime.threads.set('synthetic-thread', thread);
    const frames = [];
    runtime._send = frame => frames.push(frame);
    let request;
    runtime.on('approval', value => { request = value; });
    runtime._serverRequest({ id: 'synthetic-request', method: 'item/commandExecution/requestApproval',
      params: { threadId: 'synthetic-thread', turnId: 'synthetic-turn', command: 'synthetic command', availableDecisions: ['accept', 'cancel'] } });
    assert.equal(request.isCurrent(), true);
    if (changed === 'terminal') turn.terminal = true;
    if (changed === 'turn') thread.active = { id: 'replacement-turn', terminal: false };
    if (changed === 'thread') runtime.threads.set('synthetic-thread', { active: turn });
    if (changed === 'closing') thread.closing = true;
    assert.equal(request.isCurrent(), false);
    assert.equal(request.respond('accept'), false);
    assert.equal(frames.length, 0, 'stale native accept never reaches the transport');
    assert.equal(request.respond('cancel'), true);
    assert.deepEqual(frames, [{ id: 'synthetic-request', result: { decision: 'cancel' } }]);
  }
});

test('network, additional permissions and root grants cannot inherit a command operation approval', () => {
  const runtime = new NativeRuntime({ executable: process.execPath, home: join(tmpdir(), 'synthetic-dedicated-home'),
    workspace: tmpdir(), token: 'synthetic-secret', hubUrl: 'http://127.0.0.1:65500', log: () => {} });
  const thread = { active: { id: 'synthetic-turn', terminal: false }, closing: false };
  runtime.threads.set('synthetic-thread', thread);
  const frames = [], requests = [];
  runtime._send = frame => frames.push(frame);
  runtime.on('approval', request => { requests.push(request); request.respond('decline'); });
  for (const extra of [{ networkApprovalContext: { host: 'synthetic.invalid' } }, { additionalPermissions: { fileSystem: { write: ['/synthetic'] } } }, { grantRoot: '/synthetic' }]) {
    runtime._serverRequest({ id: `synthetic-request-${frames.length}`, method: 'item/commandExecution/requestApproval',
      params: { threadId: 'synthetic-thread', turnId: 'synthetic-turn', command: 'synthetic command', ...extra } });
  }
  assert.equal(requests.length, 3);
  assert.ok(requests.every(request => request.review === null));
  assert.deepEqual(requests.map(request => request.reviewUnavailable), ['network', 'additional_permissions', 'grant_root']);
  assert.ok(frames.every(frame => frame.result.decision === 'decline'));
});

for (const mode of ['noise', 'acp', 'eof', 'truncated', 'error']) {
  test(`${mode}: fail initialization and never expose raw error/stdout`, async t => {
    const { runtime, logs } = await setup(t, mode);
    await assert.rejects(runtime.start(), error => {
      assert.doesNotMatch(error.message, /synthetic-secret|prompt reasoning|synthetic diagnostic/);
      assert.equal(error.code, mode === 'eof' ? 'PEER_CLOSED' : mode === 'error' ? 'CODEX_REQUEST_FAILED' : 'PROTOCOL_MISMATCH');
      return true;
    });
    assert.deepEqual(logs, []);
  });
}

test('unexpected EOF rejects a pending turn', async t => {
  const { runtime } = await setup(t, 'turn-eof');
  await runtime.start();
  const id = await runtime.open();
  await assert.rejects(runtime.prompt(id, 'synthetic disconnect'), /Codex/);
  await assert.rejects(runtime.close(id), /Codex/);
});

test('cancellation transport failure is not reported as success', async t => {
  const { runtime } = await setup(t, 'cancel-eof');
  await runtime.start();
  const id = await runtime.open();
  const result = runtime.prompt(id, 'synthetic hold');
  result.catch(() => {});
  await assert.rejects(runtime.close(id), /Codex/);
  await assert.rejects(result, /Codex/);
  await assert.rejects(runtime.stop(), /Codex/);
});

test('unsubscribe failure surfaces from close and stop', async t => {
  const { runtime } = await setup(t, 'unsubscribe-fail');
  await runtime.start();
  const id = await runtime.open();
  await assert.rejects(runtime.close(id), { code: 'CLEANUP_FAILED' });
  await assert.rejects(runtime.stop(), { code: 'CLEANUP_FAILED' });
});

test('desktop userAgent has the server version', async t => {
  const { runtime } = await setup(t, 'desktop');
  assert.deepEqual(await runtime.start(), { name: 'Codex', version: '0.163.0-alpha.11.2' });
});

test('a userAgent that leads with the client name still gives the Codex version', async t => {
  const { runtime, events } = await setup(t, 'client-agent');
  assert.deepEqual(await runtime.start(), { name: 'Codex', version: '0.164.0-alpha.11.1' });
  assert.ok((await events()).some(event => event.nativeOriginator && event.integrationTitle),
    'native usage attribution keeps the HarnessHub integration title');
});

test('authentication errors have a stable code without exposing server text', async t => {
  const { runtime } = await setup(t, 'auth');
  await runtime.start();
  await assert.rejects(runtime.open(), error => error.code === 'CODEX_AUTH_REQUIRED' && !error.message.includes('synthetic-secret'));
});

test('rejected turn/start leaves an idle closable thread and marks the input unsubmitted before turn creation', async t => {
  const { runtime } = await setup(t, 'turn-error');
  await runtime.start();
  const id = await runtime.open();
  await assert.rejects(runtime.prompt(id, 'synthetic failed request'), error => {
    assert.equal(error.code, 'CODEX_REQUEST_FAILED');
    assert.equal(error.requestRejected, true);
    assert.equal(error.nativeInputNotSubmitted, true);
    assert.notEqual(error.nativeTurnStarted, true);
    return true;
  });
  await runtime.close(id);
});

test('timed-out turn/start keeps delivery uncertain without marking nativeInputNotSubmitted', async t => {
  const { runtime } = await setup(t);
  await runtime.start();
  const id = await runtime.open();
  const originalRequest = runtime._request.bind(runtime);
  runtime._request = (method, params, timeoutMs) => method === 'turn/start'
    ? Promise.reject(Object.assign(new Error('synthetic turn/start timeout'), { code: 'TIMEOUT' }))
    : originalRequest(method, params, timeoutMs);
  await assert.rejects(runtime.prompt(id, 'synthetic timed-out start'), error => {
    assert.equal(error.code, 'TIMEOUT');
    assert.notEqual(error.requestRejected, true);
    assert.notEqual(error.nativeInputNotSubmitted, true);
    return true;
  });
  assert.ok(runtime.threads.get(id)?.active, 'timed-out turn/start keeps the thread busy as an uncertain orphan turn');
  runtime._notification('turn/started', { threadId: id, turn: { id: 'synthetic-late-timeout', status: 'inProgress' } });
  runtime._notification('turn/completed', { threadId: id, turn: { id: 'synthetic-late-timeout', status: 'completed' } });
  await runtime.close(id);
});

test('late response to a timed-out request is swallowed without killing shared runtime', async t => {
  const { runtime } = await setup(t);
  await runtime.start();
  await assert.rejects(runtime._request('synthetic/delay', {}, 10), { code: 'TIMEOUT' });
  await delay(100);
  const id = await runtime.open();
  assert.deepEqual(await runtime.prompt(id, 'synthetic after timeout'), { status: 'completed' });
  await runtime.close(id);
  assert.equal(runtime.failure, null);
  assert.equal(runtime.expiredRequests.size, 0);
});

test('an unsolicited response still fails the transport', async t => {
  const { runtime } = await setup(t);
  await runtime.start();
  await assert.rejects(runtime._request('synthetic/unknown-response', {}), { code: 'PROTOCOL_MISMATCH' });
});

test('startup requires dedicated account authentication without refreshing or opening a thread', async t => {
  const { runtime, logs, events } = await setup(t, 'auth-start');
  await assert.rejects(runtime.start(), { code: 'CODEX_AUTH_REQUIRED' });
  await runtime.stop();
  const audit = await events();
  assert.ok(audit.some(item => item.method === 'account/read'));
  assert.ok(audit.some(item => item.refreshDisabled));
  assert.equal(audit.some(item => item.method === 'thread/start' || item.method === 'turn/start'), false);
  assert.deepEqual(logs, []);
});

test('failed turn auth is a private AUTH_REQUIRED error; unrelated failed turns retain failed status', async t => {
  for (const mode of ['auth-turn', 'failed-turn']) {
    const { runtime, logs } = await setup(t, mode);
    const completed = [];
    runtime.on('native-turn-completed', event => completed.push(event));
    await runtime.start();
    const id = await runtime.open();
    if (mode === 'auth-turn') {
      await assert.rejects(runtime.prompt(id, 'synthetic auth failure'), error =>
        error.code === 'CODEX_AUTH_REQUIRED' && !error.message.includes('synthetic-secret'));
    } else assert.deepEqual(await runtime.prompt(id, 'synthetic model failure'), { status: 'failed' });
    assert.deepEqual(completed, [{ threadId: id, turnId: 'synthetic-turn', status: 'failed' }]);
    await runtime.close(id);
    await runtime.stop();
    assert.deepEqual(logs, []);
  }
});

test('a followed custom provider uses native authentication while an ordinary signed-out profile still requires login', async t => {
  const external = await setup(t, 'followed-custom', { followNative: true });
  await mkdir(external.runtime.options.home);
  await external.runtime.start();
  assert.equal(await external.runtime.readQuotaSnapshot(), null);
  const thread = await external.runtime.open();
  assert.equal(external.runtime.getMetadata(thread).modelProvider, 'synthetic');
  await external.runtime.stop();
  const audit = await external.events();
  assert.ok(audit.some(item => item.method === 'config/read'));
  assert.ok(!audit.some(item => item.method === 'account/read'));
  assert.ok(audit.some(item => item.sandbox === 'read-only' && item.approvalsReviewer === 'user'));

  const ordinary = await setup(t, 'auth-start', { followNative: true });
  await mkdir(ordinary.runtime.options.home);
  await assert.rejects(ordinary.runtime.start(), { code: 'CODEX_AUTH_REQUIRED' });
  const ordinaryAudit = await ordinary.events();
  assert.ok(ordinaryAudit.some(item => item.method === 'account/read'));
  assert.ok(ordinaryAudit.some(item => item.refreshDisabled === true));
});

test('a Windows codex.exe gets its home, token and proxy through WSLENV', async () => {
  const { childEnv } = await import('../src/native/runtime.mjs');
  const base = { PATH: '/usr/bin', WSLENV: 'USERPROFILE/p', HTTPS_PROXY: 'http://127.0.0.1:7890', NO_PROXY: '127.0.0.1' };
  const options = { home: '/mnt/d/h', token: 'synthetic-secret', windows: { home: 'D:\\h', workspace: 'D:\\w' } };
  const env = childEnv(options, base);
  assert.equal(env.CODEX_HOME, '/mnt/d/h');
  assert.equal(env.HARNESSHUB_CODEX_TOKEN, 'synthetic-secret');
  assert.equal(env.HARNESSHUB_LOCAL_TOKEN, 'synthetic-secret');
  assert.equal(env.WSLENV, 'USERPROFILE/p:CODEX_HOME/p:HARNESSHUB_CODEX_TOKEN:HARNESSHUB_BASE_URL:HARNESSHUB_LOCAL_TOKEN:HARNESSHUB_CACHE_DIR:HTTPS_PROXY:NO_PROXY');
  assert.equal(childEnv({ ...options, windows: null }, base).WSLENV, 'USERPROFILE/p', 'a Linux codex needs no WSLENV');
  const parent = { ...base, CODEX_INTERNAL_ORIGINATOR_OVERRIDE: 'synthetic-parent' };
  for (const windows of [null, options.windows]) {
    assert.equal(childEnv({ ...options, windows }, parent).CODEX_INTERNAL_ORIGINATOR_OVERRIDE, undefined);
  }
  assert.equal(parent.CODEX_INTERNAL_ORIGINATOR_OVERRIDE, 'synthetic-parent');
  const referenced = childEnv({ ...options, extensionEnvNames: ['FIXTURE_MCP_TOKEN', 'FIXTURE_MCP_HEADER'] },
    { ...base, FIXTURE_MCP_TOKEN: 'fixed synthetic value', FIXTURE_MCP_HEADER: 'another fixed value' });
  assert.ok(referenced.WSLENV.endsWith(':FIXTURE_MCP_TOKEN:FIXTURE_MCP_HEADER'));
  assert.equal(referenced.FIXTURE_MCP_TOKEN, 'fixed synthetic value');
  assert.equal(referenced.WSLENV.includes('fixed synthetic value'), false);
});

test('turn errors leave only their category; repeated categories are reported again by the caller', async t => {
  const { errorKind } = await import('../src/native/runtime.mjs');
  assert.equal(errorKind({ httpConnectionFailed: { httpStatusCode: null } }), 'network');
  assert.equal(errorKind({ responseStreamDisconnected: {} }), 'network');
  assert.equal(errorKind('usageLimitExceeded'), 'limited');
  assert.equal(errorKind('unauthorized'), 'auth');
  assert.equal(errorKind(null), 'other');
  const { runtime } = await setup(t, 'retrying');
  const seen = [];
  runtime.on('turn-error', event => seen.push(event));
  await runtime.start();
  const id = await runtime.open();
  assert.deepEqual(await runtime.prompt(id, 'synthetic prompt'), { status: 'completed' });
  assert.deepEqual(seen.map(event => [event.willRetry, event.kind]), [[true, 'network'], [true, 'network'], [true, 'limited']]);
  assert.ok(!JSON.stringify(seen).includes('synthetic-secret'), 'the upstream message never leaves the runtime');
});

test('turn-recovered emits only after genuine post-retry upstream progress and never on persistent failure', async t => {
  const recovered = [];
  const { runtime: okRuntime } = await setup(t, 'retrying-recovered');
  okRuntime.on('turn-recovered', event => recovered.push(event));
  await okRuntime.start();
  const okId = await okRuntime.open();
  assert.deepEqual(await okRuntime.prompt(okId, 'synthetic prompt'), { status: 'completed' });
  assert.deepEqual(recovered.map(event => event.kind), ['reasoning', 'usage']);
  await okRuntime.stop();

  const failedRecovered = [];
  const { runtime: failRuntime } = await setup(t, 'retrying-persistent');
  failRuntime.on('turn-recovered', event => failedRecovered.push(event));
  await failRuntime.start();
  const failId = await failRuntime.open();
  const outcome = await failRuntime.prompt(failId, 'synthetic prompt');
  assert.equal(outcome.status, 'failed');
  assert.equal(outcome.upstreamFailure?.code, 'responseStreamDisconnected');
  assert.deepEqual(failedRecovered, [], 'persistent disconnect must never emit turn-recovered');
  await failRuntime.stop();
});

test('a refused native request is named, not silent', async t => {
  const { runtime, events } = await setup(t, 'elicit');
  const refused = [];
  runtime.on('unsupported-request', event => refused.push(event));
  await runtime.start();
  const id = await runtime.open();
  await runtime.prompt(id, 'synthetic prompt');
  assert.deepEqual(refused, [{ method: 'mcpServer/elicitation/request' }]);
  assert.ok((await events()).some(event => event.responseId === 'elicit-1' && event.errorCode === -32601));
});

test('a turn reports whether it ended with a final answer, never the text', async t => {
  for (const [mode, expected] of [['final-answer', { status: 'completed', finalAnswer: true }], ['commentary-only', { status: 'completed' }]]) {
    const { runtime } = await setup(t, mode);
    await runtime.start();
    const id = await runtime.open();
    assert.deepEqual(await runtime.prompt(id, 'synthetic prompt'), expected, mode);
    await runtime.stop();
  }
});

test('thread metadata is available after open and refreshed after resume without raw response fields', async t => {
  const { runtime, logs } = await setup(t, 'metadata');
  const seen = [];
  runtime.on('metadata', event => seen.push(event));
  await runtime.start();
  const id = await runtime.open();
  assert.deepEqual(runtime.getMetadata(id), { model: 'synthetic-model', modelProvider: 'synthetic', reasoningEffort: 'medium' });
  const copy = runtime.getMetadata(id);
  copy.model = 'local mutation';
  assert.equal(runtime.getMetadata(id).model, 'synthetic-model');
  await runtime.close(id);
  assert.equal(runtime.getMetadata(id), null);
  await runtime.open({ savedThreadId: id });
  assert.equal(runtime.getMetadata(id).reasoningEffort, 'high');
  assert.equal(seen.length, 2);
  assert.deepEqual(Object.keys(seen[0]).sort(), ['model', 'modelProvider', 'reasoningEffort', 'threadId']);
  assert.deepEqual(logs, []);
});

test('runtime metadata and usage expose only safe strings and non-negative safe integer counters', async t => {
  const { runtime, logs } = await setup(t, 'metadata-private');
  const seen = [];
  runtime.on('usage', event => seen.push(event));
  await runtime.start();
  const id = await runtime.open();
  assert.deepEqual(runtime.getMetadata(id), { model: null, modelProvider: null, reasoningEffort: null });
  await runtime.prompt(id, 'synthetic usage collection');
  assert.equal(seen.length, 1);
  assert.equal(seen[0].fromSessionStart, true);
  await runtime.prompt(id, 'second usage collection');
  assert.equal(seen[1].fromSessionStart, false);
  assert.deepEqual(seen[0].tokenUsage.last, { inputTokens: 120, outputTokens: 12, cachedInputTokens: 20,
    cacheWriteInputTokens: null, reasoningOutputTokens: 3, totalTokens: 132 });
  assert.equal(seen[0].tokenUsage.total.reasoningOutputTokens, null);
  assert.equal(seen[0].tokenUsage.total.totalTokens, null);
  assert.equal(seen[0].tokenUsage.total.cacheWriteInputTokens, null);
  assert.equal(seen[0].tokenUsage.modelContextWindow, 128000);
  assert.equal(JSON.stringify(seen).includes('synthetic-secret'), false);
  assert.equal(JSON.stringify(seen).includes('privateText'), false);
  assert.deepEqual(logs, []);
});

for (const mode of ['exit-zero', 'exit-143', 'exit-sigterm']) {
  test(`${mode}: already-exited child stop returns 0 without another unsubscribe RPC`, async t => {
    const { runtime, events } = await setup(t, mode);
    await runtime.start();
    await runtime.open();
    if (mode === 'exit-sigterm') runtime.child.kill('SIGTERM');
    else await runtime._request('synthetic/exit', {});
    await runtime.exited.promise;
    assert.equal(await runtime.stop(), 0);
    assert.equal(await runtime.stop(), 0);
    assert.equal((await events()).some(event => event.method === 'thread/unsubscribe'), false);
  });
}

test('a signal exit racing unsubscribe is graceful only after the real child exit is confirmed', async t => {
  const { runtime } = await setup(t, 'exit-during-close');
  await runtime.start();
  const id = await runtime.open();
  assert.equal(await runtime.close(id), 0);
  assert.equal(runtime.exitStatus.resolved, true);
  assert.equal(runtime.exitStatus.code, 143);
  assert.equal(await runtime.stop(), 0);
});

for (const mode of ['exit-bad', 'exit-sigkill']) {
  test(`${mode}: an unexpected child exit remains a cleanup failure`, async t => {
    const { runtime } = await setup(t, mode);
    await runtime.start();
    await runtime.open();
    await runtime._request('synthetic/exit', {});
    await runtime.exited.promise;
    await assert.rejects(runtime.stop(), { code: 'CLEANUP_FAILED' });
  });
}

test('an unexpected unsubscribe status stays a cleanup failure even after a clean child exit', async t => {
  const { runtime } = await setup(t, 'unsubscribe-unexpected');
  await runtime.start();
  const id = await runtime.open();
  await assert.rejects(runtime.close(id), { code: 'CLEANUP_FAILED' });
  await runtime._request('synthetic/exit', {});
  await runtime.exited.promise;
  await assert.rejects(runtime.stop(), { code: 'CLEANUP_FAILED' });
});

test('a Hub-selected thread owns its model settings even when another route changes the defaults', async t => {
  const { runtime, events } = await setup(t, 'settings');
  await runtime.start();
  const id = await runtime.open({ settings: { model: 'synthetic-model', reasoningEffort: 'high' } });
  runtime.options.model = 'other-route-default';
  runtime.options.reasoningEffort = 'medium';
  await runtime.prompt(id, 'fixed synthetic input');
  assert.ok((await events()).some(item => item.turnModelConfigured === true && item.turnEffortConfigured === true));
  await runtime.close(id);
  await runtime.open({ savedThreadId: id, settings: { model: 'synthetic-model', reasoningEffort: 'medium' } });
  assert.equal(runtime.getMetadata(id).reasoningEffort, 'medium');
});

test('a Hub setting acknowledgement mismatch does not terminate unrelated native threads', async t => {
  const { runtime } = await setup(t, 'settings-ignore-effort');
  await runtime.start();
  await assert.rejects(runtime.open({ settings: { model: 'synthetic-model', reasoningEffort: 'high' } }), { code: 'CODEX_UNSUPPORTED' });
  assert.equal(runtime.failure, null);
  assert.equal(runtime.ready, true);
  const id = await runtime.open({ settings: { model: 'synthetic-model', reasoningEffort: 'medium' } });
  assert.equal(runtime.getMetadata(id).reasoningEffort, 'medium');
});

test('a provably empty thread is replaced without trying to resume an unpersisted rollout', async t => {
  const { runtime, events } = await setup(t, 'settings-empty-thread');
  await runtime.start();
  const original = await runtime.open({ settings: { model: 'synthetic-model', reasoningEffort: 'medium' } });
  const replacement = await runtime.reconfigure(original, { model: 'synthetic-model', reasoningEffort: 'high' });
  assert.notEqual(replacement, original);
  assert.equal(runtime.threads.has(original), false);
  assert.equal(runtime.getMetadata(replacement).reasoningEffort, 'high');
  assert.equal((await events()).some(item => item.method === 'thread/resume'), false);
});

test('submitted native input makes a thread history-bearing and reconfiguration preserves its identity', async t => {
  const { runtime, events } = await setup(t, 'settings');
  await runtime.start();
  const id = await runtime.open({ settings: { model: 'synthetic-model', reasoningEffort: 'high' } });
  await runtime.prompt(id, 'fixed synthetic input');
  const resumed = await runtime.reconfigure(id, { model: 'synthetic-model', reasoningEffort: 'medium' });
  assert.equal(resumed, id);
  assert.ok((await events()).some(item => item.method === 'thread/resume'));
  assert.equal(runtime.getMetadata(id).reasoningEffort, 'medium');
});

test('opt-in live activity crosses the JSONL process boundary before completion without private output', async t => {
  const { runtime, logs } = await setup(t, 'live-work');
  runtime.configureLiveActivity({ enabled: true, showThoughts: () => true });
  await runtime.start();
  const id = await runtime.open(), work = [];
  let sawEarly = false;
  runtime.on('work', event => {
    work.push(event);
    if (event.type === 'live' && event.event.type === 'update' && event.event.text === 'Synthetic live ')
      sawEarly = runtime.threads.get(id).active?.terminal === false;
  });
  const result = await runtime.prompt(id, 'Synthetic prompt.');
  assert.equal(sawEarly, true);
  assert.equal(result.status, 'completed');
  assert.equal(result.finalAnswer, true, 'native final-answer detection is unchanged');
  const live = work.filter(event => event.type === 'live').map(event => event.event);
  assert.ok(live.every((event, index) => event.sequence === index + 1));
  assert.ok(live.some(event => event.type === 'complete' && event.text === 'Synthetic canonical summary.'));
  assert.ok(live.some(event => event.type === 'pulse' && event.activity_id === 'stream-command'));
  assert.deepEqual([live.at(-1).type, live.at(-1).status], ['end', 'completed']);
  assert.ok(!work.some(event => event.type === 'item' && event.item.kind === 'thought'), 'legacy thought projection does not duplicate live activity');
  assert.ok(work.some(event => event.type === 'item' && event.item.kind === 'command'), 'execution details keep their existing projection');
  assert.ok(!JSON.stringify(work).includes('PRIVATE_'));
  assert.deepEqual(logs, []);
});

test('work events project plans and items of the owned turn only, without output, arguments or raw reasoning', async t => {
  const { runtime, logs } = await setup(t, 'work');
  await runtime.start();
  const id = await runtime.open();
  const work = [];
  runtime.on('work', event => work.push(event));
  // The fixture fetches a page after its Hub send and then answers: that answer may be unpublished.
  assert.deepEqual(await runtime.prompt(id, 'synthetic prompt'), { status: 'completed', finalAnswer: true, answeredAfterSend: true });
  const text = JSON.stringify(work);
  assert.ok(!text.includes('synthetic-secret'), 'output, arguments, results, explanations and raw reasoning stay in Codex');
  assert.ok(work.every(event => event.threadId === id && event.turnId === 'synthetic-turn'));
  assert.deepEqual(work.map(event => event.type === 'plan' ? `plan:${event.plan.map(step => step.status).join(',')}` : `${event.phase}:${event.item.id}`), [
    'plan:in_progress,pending', 'started:cmd', 'completed:cmd', 'completed:think', 'plan:completed,in_progress',
    'completed:patch', 'completed:hub', 'completed:web',
  ]);
  assert.deepEqual(work[0].plan.map(step => step.text), ['Inspect', 'Patch']);
  assert.deepEqual(work[2].item, { id: 'cmd', status: 'failed', kind: 'command', command: 'git status', durationMs: 42, exitCode: 1, paths: ['src/a.js'] });
  assert.equal(work[2].at, 1500);
  assert.equal(work[1].at, 1000);
  assert.deepEqual(work[3].item, { id: 'think', status: 'completed', kind: 'thought', text: 'FAKE-SUMMARY one\n\ntwo' });
  assert.deepEqual(work[5].item.changes, [
    { path: 'src/a.js', change: 'modified', lines: { added: 2, removed: 1 } },
    { path: 'new.txt', change: 'added', lines: { added: 2, removed: 0 } },
    { path: 'renamed.txt', previousPath: 'old.txt', change: 'renamed', lines: { added: 0, removed: 0 } },
  ]);
  assert.deepEqual([work[6].item.kind, work[6].item.title, work[6].item.durationMs], ['tool', 'harnesshub.messages_send', 7]);
  assert.deepEqual([work[7].item.kind, work[7].item.title], ['fetch', 'https://example.invalid/page']);
  assert.deepEqual(logs, []);
});

test('background events project collab sub-agents, their own thread activity and subAgentActivity, outside the route work', async t => {
  const { runtime, logs } = await setup(t, 'background');
  await runtime.start();
  const id = await runtime.open();
  const work = [], background = [], completed = [];
  runtime.on('work', event => work.push(event));
  runtime.on('background', event => background.push(event));
  runtime.on('native-turn-completed', event => completed.push(event));
  assert.deepEqual(await runtime.prompt(id, 'synthetic prompt'), { status: 'completed', finalAnswer: true });
  await delay(40);
  assert.ok(background.every(event => event.threadId === id), 'every helper belongs to the route thread');
  assert.ok(background.some(event => event.id === 'helper-a' && event.turnId === 'synthetic-turn'), 'only the explicit spawn carries the parent native turn');
  assert.ok(background.filter(event => event.task.operation).every(event => !event.turnId));
  assert.ok(!background.some(event => event.id === 'stranger-child'), 'threads of unknown parents are ignored');
  assert.ok(background.filter(event => event.task.operation).every(event => Number.isFinite(Date.parse(event.task.operation.at))));
  const commandEvents = background.filter(event => event.task.operation?.id === 'c1');
  assert.deepEqual(commandEvents.map(event => event.task.operation), [
    { id: 'c1', tool: 'commandExecution', at: commandEvents[0].task.operation.at, summary: 'Shell command', status: 'running' },
    { id: 'c1', tool: 'commandExecution', at: commandEvents[0].task.operation.at,
      summary: 'Shell command \u00b7 Read \u00d72, Search \u00d71, List files \u00d71', status: 'completed', duration_ms: 42, exit_code: 0,
      files: [{ path: '/workspace/nested/src/input.js', kind: 'read' }] },
  ]);
  const fileOperation = background.find(event => event.task.operation?.id === 'c3').task.operation;
  assert.deepEqual(fileOperation, { id: 'c3', tool: 'fileChange', at: fileOperation.at,
    summary: 'File change \u00b7 2 files', status: 'completed', files: [
      { path: 'src/one.js', kind: 'added', added_lines: 1, removed_lines: 0 },
      { path: 'src/two.js', kind: 'added', added_lines: 1, removed_lines: 0 },
    ] });
  assert.equal(background.find(event => event.task.operation?.id === 'c2').task.operation.message_id,
    '12345678-1234-1234-1234-123456789abc');
  assert.ok(!JSON.stringify(background).includes('PRIVATE_HELPER_'));
  assert.deepEqual(background.map(({ id: taskId, task: { operation, ...task } }) => [taskId, operation
    ? { ...task, operation: { id: operation.id, tool: operation.tool } } : task]), [
    ['helper-a', { kind: 'subagent' }],
    ['helper-a', { kind: 'subagent', title: 'FAKE-PROMPT inspect the parser', detail: 'FAKE-PROMPT inspect the parser\nsecond line',
      model: 'fake-mini', status: 'running', reopen: true, result: undefined }],
    ['helper-a', { kind: 'subagent', status: 'running', reopen: true }],
    ['helper-a', { kind: 'subagent', operation: { id: 'c1', tool: 'commandExecution' }, latestActivity: 'git status' }],
    ['helper-a', { kind: 'subagent', operation: { id: 'c1', tool: 'commandExecution' } }],
    ['helper-a', { kind: 'subagent', operation: { id: 'c2', tool: 'harnesshub.messages_send' }, latestActivity: 'harnesshub.messages_send' }],
    ['helper-a', { kind: 'subagent', operation: { id: 'c3', tool: 'fileChange' }, latestActivity: 'edit src/one.js' }],
    ['helper-a', { kind: 'subagent', agentLabel: '/root/helper_a', model: 'fake-mini', status: 'running', reopen: true }],
    ['helper-a', { kind: 'subagent', status: 'completed', reopen: false, result: 'FAKE-ANSWER done' }],
    ['helper-b', { kind: 'subagent', status: 'failed', reopen: false, result: 'FAKE-ERROR' }],
    ['helper-a', { kind: 'subagent', status: 'cancelled', reopen: false, result: undefined }],
    ['helper-c', { kind: 'subagent', agentLabel: '/root/helper_c', model: undefined, status: 'running', reopen: true }],
  ]);
  // The route's own work is unchanged: the collab calls stay tool items, nothing from the helper thread.
  assert.ok(work.every(event => event.threadId === id && event.turnId === 'synthetic-turn'));
  assert.deepEqual(work.map(event => `${event.phase}:${event.item.id}:${event.item.kind}:${event.item.title ?? ''}`), [
    'started:spawn-1:tool:spawnAgent', 'completed:spawn-1:tool:spawnAgent', 'completed:wait-1:tool:wait',
  ]);
  assert.equal(completed.length, 1, 'the helper turn did not end the route turn');
  assert.deepEqual(logs, []);
});

test('a resume of a thread Codex has no rollout for is classified not found, keeps the runtime and leaks no native text', async t => {
  const { runtime, logs } = await setup(t, 'resume-missing');
  await runtime.start();
  const error = await runtime.open({ savedThreadId: 'synthetic-gone' }).catch(caught => caught);
  assert.deepEqual([error.code, error.requestRejected, error.notFound], ['CODEX_REQUEST_FAILED', true, true]);
  assert.equal(String(error.message).includes('synthetic-secret'), false);
  assert.equal(runtime.ready, true, 'a refused resume does not end the native process');
  assert.equal(await runtime.open(), 'synthetic-thread');
  assert.equal(JSON.stringify(logs).includes('synthetic-secret'), false);
});

function detachedRuntime() {
  return new NativeRuntime({ executable: process.execPath, home: join(tmpdir(), 'synthetic-dedicated-home'),
    workspace: tmpdir(), token: 'synthetic-secret', hubUrl: 'http://127.0.0.1:65500', log: () => {} });
}

test('terminal Codex upstream classification uses schema enums and safe HTTP allowlists only', () => {
  for (const code of ['rateLimitExceeded', 'serverOverloaded', 'flexUnavailable', 'internalServerError'])
    assert.deepEqual(upstreamTurnFailure(code), { code, httpStatusCode: null });
  for (const code of ['httpConnectionFailed', 'responseStreamConnectionFailed', 'responseStreamDisconnected']) {
    for (const httpStatusCode of [null, 500, 502, 503, 504])
      assert.deepEqual(upstreamTurnFailure({ [code]: { httpStatusCode, message: 'SYNTHETIC_PRIVATE' } }), { code, httpStatusCode });
    for (const httpStatusCode of [400, 401, 403, 429, 501, '503', -1])
      assert.equal(upstreamTurnFailure({ [code]: { httpStatusCode } }), null);
  }
  assert.deepEqual(upstreamTurnFailure({ responseTooManyFailedAttempts: { httpStatusCode: 503 } }),
    { code: 'responseTooManyFailedAttempts', httpStatusCode: 503 });
  for (const info of ['usageLimitExceeded', 'sessionBudgetExceeded', 'contextWindowExceeded', 'unauthorized',
    'sandboxError', 'other', 'SYNTHETIC_PRIVATE', null, [],
    { responseTooManyFailedAttempts: { httpStatusCode: null } },
    { responseStreamDisconnected: { httpStatusCode: null }, unauthorized: {} },
    { responseStreamDisconnected: 'SYNTHETIC_PRIVATE' }]) assert.equal(upstreamTurnFailure(info), null);
});

test('failed terminal results expose safe upstream metadata, preserving ordinary failed and completed shapes', async () => {
  for (const [status, info, expected] of [
    ['failed', { responseStreamDisconnected: { httpStatusCode: 503 } },
      { status: 'failed', upstreamFailure: { code: 'responseStreamDisconnected', httpStatusCode: 503 } }],
    ['failed', 'usageLimitExceeded', { status: 'failed' }],
    ['failed', 'other', { status: 'failed' }],
    ['interrupted', 'serverOverloaded', { status: 'interrupted' }],
    ['completed', 'serverOverloaded', { status: 'completed' }],
  ]) {
    const runtime = detachedRuntime(), turn = runtime._turn('terminal-turn');
    runtime.threads.set('terminal-thread', { active: turn, closing: null });
    runtime._notification('turn/completed', { threadId: 'terminal-thread', turn: { id: turn.id, status,
      error: { codexErrorInfo: info, message: 'SYNTHETIC_PRIVATE' } } });
    const result = await turn.done.promise;
    assert.deepEqual(result, expected);
    assert.ok(!JSON.stringify(result).includes('SYNTHETIC_PRIVATE'));
  }
});

test('terminal upstream metadata survives completion before the start response without retaining private error text', async () => {
  const runtime = detachedRuntime();
  runtime.ready = true;
  runtime.threads.set('early-thread', { active: null, closing: null });
  let next = 0;
  runtime._request = async () => {
    const id = `early-turn-${++next}`;
    runtime._notification('turn/completed', { threadId: 'early-thread', turn: { id, status: 'failed',
      error: { codexErrorInfo: { httpConnectionFailed: { httpStatusCode: 500 } }, message: 'SYNTHETIC_PRIVATE' } } });
    assert.ok(!JSON.stringify([...runtime.threads.get('early-thread').active.early.values()]).includes('SYNTHETIC_PRIVATE'));
    return { turn: { id, status: 'inProgress' } };
  };
  for (let i = 0; i < 2; i++) assert.deepEqual(await runtime.prompt('early-thread', 'SYNTHETIC_INPUT'),
    { status: 'failed', upstreamFailure: { code: 'httpConnectionFailed', httpStatusCode: 500 } });
  assert.equal(runtime.threads.get('early-thread').active, null);
});

test('error notification metadata is scoped to its exact confirmed terminal turn and cannot leak to its successor', async () => {
  const runtime = detachedRuntime(), thread = { active: runtime._turn('owned'), closing: null };
  runtime.threads.set('scoped-thread', thread);
  const error = (turnId, info, willRetry = false) => runtime._notification('error', { threadId: 'scoped-thread', turnId, willRetry,
    error: { codexErrorInfo: info, message: 'SYNTHETIC_PRIVATE' } });
  const complete = (id, terminalError = null) => runtime._notification('turn/completed', { threadId: 'scoped-thread',
    turn: { id, status: 'failed', error: terminalError } });
  error('other-turn', 'serverOverloaded');
  complete('owned');
  assert.deepEqual(await thread.active.done.promise, { status: 'failed' });
  thread.active = runtime._turn('next');
  error('owned', 'serverOverloaded');
  error('next', 'serverOverloaded', true);
  complete('next');
  assert.deepEqual(await thread.active.done.promise, { status: 'failed' });
  thread.active = runtime._turn('matching');
  error('matching', { responseStreamDisconnected: { httpStatusCode: null } });
  complete('matching');
  assert.deepEqual(await thread.active.done.promise, { status: 'failed',
    upstreamFailure: { code: 'responseStreamDisconnected', httpStatusCode: null } });
  thread.active = runtime._turn('explicit-fatal');
  error('explicit-fatal', 'serverOverloaded');
  complete('explicit-fatal', { codexErrorInfo: 'usageLimitExceeded', message: 'SYNTHETIC_PRIVATE' });
  assert.deepEqual(await thread.active.done.promise, { status: 'failed' });
});

test('early nonretry error notifications wait for turn ownership and retain only safe metadata', async () => {
  const runtime = detachedRuntime();
  runtime.ready = true;
  runtime.threads.set('early-thread', { active: null, closing: null });
  const seen = [];
  runtime.on('turn-error', event => seen.push(event));
  runtime._request = async () => {
    for (const turnId of ['foreign', 'owned']) runtime._notification('error', { threadId: 'early-thread', turnId, willRetry: false,
      error: { codexErrorInfo: 'serverOverloaded', message: 'SYNTHETIC_PRIVATE' } });
    assert.deepEqual(seen, []);
    runtime._notification('turn/completed', { threadId: 'early-thread', turn: { id: 'owned', status: 'failed', error: null } });
    return { turn: { id: 'owned', status: 'inProgress' } };
  };
  assert.deepEqual(await runtime.prompt('early-thread', 'SYNTHETIC_INPUT'), { status: 'failed',
    upstreamFailure: { code: 'serverOverloaded', httpStatusCode: null } });
  assert.deepEqual(seen, [{ threadId: 'early-thread', willRetry: false, kind: 'limited' }]);
});

test('long Codex resume and fork omit the history payload and preserve thread identity and history', async t => {
  const { runtime, events } = await setup(t, 'paged-long');
  await runtime.start();
  const id = await runtime.open();
  await runtime.close(id);
  assert.equal(await runtime.open({ savedThreadId: id }), id);
  const fork = await runtime.open({ forkThreadId: id });
  assert.notEqual(fork, id);
  assert.equal(runtime.hasThreadHistory(id), true);
  assert.equal(runtime.hasThreadHistory(fork), true);
  assert.deepEqual((await events()).filter(event => event.opening), [
    { opening: 'thread/start' },
    { opening: 'thread/resume', excludeTurns: true, initialTurnsPage: { limit: 1, sortDirection: 'desc', itemsView: 'notLoaded' } },
    { opening: 'thread/fork', excludeTurns: true },
  ]);
  assert.equal((await runtime.prompt(id, 'synthetic follow-up')).status, 'completed');
});

test('paged resume tracks the in-progress turn until completion', async t => {
  const { runtime } = await setup(t, 'paged-active');
  await runtime.start();
  const id = await runtime.open({ savedThreadId: 'synthetic-thread' });
  assert.equal(runtime.threads.get(id).active.id, 'synthetic-turn');
  await assert.rejects(runtime.prompt(id, 'synthetic blocked'), { code: 'CODEX_UNSUPPORTED' });
  await runtime._request('synthetic/complete', {});
  assert.equal(runtime.threads.get(id).active, null);
});

test('an unidentified active resume is detached without dropping other Codex threads', async t => {
  const { runtime, events } = await setup(t, 'paged-missing');
  await runtime.start();
  const sibling = await runtime.open();
  await assert.rejects(runtime.open({ savedThreadId: 'unidentified-active' }), { code: 'RUNTIME_SETTINGS_UNCONFIRMED' });
  assert.deepEqual([...runtime.threads.keys()], [sibling]);
  assert.ok((await events()).some(event => event.method === 'thread/unsubscribe'));
  assert.equal((await runtime.prompt(sibling, 'synthetic follow-up')).status, 'completed');
});

test('legacy Codex resume and fork keep their existing parameter shape', async t => {
  const { runtime, events } = await setup(t, 'legacy-history');
  await runtime.start();
  const id = await runtime.open({ savedThreadId: 'synthetic-thread' });
  await runtime.open({ forkThreadId: id });
  assert.deepEqual((await events()).filter(event => event.opening),
    [{ opening: 'thread/resume' }, { opening: 'thread/fork' }]);
});

test('a resumed in-progress turn frees its thread when it completes', () => {
  const runtime = detachedRuntime();
  const thread = { active: runtime._turn('synthetic-resumed', false), closing: null };
  runtime.threads.set('synthetic-thread', thread);
  runtime._notification('turn/completed', { threadId: 'synthetic-thread', turn: { id: 'synthetic-other', status: 'completed' } });
  assert.ok(thread.active, 'another turn id does not finish it');
  runtime._notification('turn/completed', { threadId: 'synthetic-thread', turn: { id: 'synthetic-resumed', status: 'completed' } });
  assert.equal(thread.active, null);
});

test('a turn whose start timed out adopts the turn Codex reports and is freed on its completion', () => {
  const runtime = detachedRuntime();
  const orphan = runtime._turn();
  orphan.owned = false;
  const thread = { active: orphan, closing: null };
  runtime.threads.set('synthetic-thread', thread);
  runtime._notification('turn/started', { threadId: 'synthetic-thread', turn: { id: 'synthetic-late', status: 'inProgress' } });
  assert.equal(orphan.id, 'synthetic-late');
  runtime._notification('turn/completed', { threadId: 'synthetic-thread', turn: { id: 'synthetic-late', status: 'completed' } });
  assert.equal(thread.active, null);
});

test('a turn reports work and an answer after its last Hub send, never the text', async () => {
  for (const [sequence, expected] of [
    [['send', 'work', 'answer'], true],
    [['work', 'send', 'answer'], false],
    [['send', 'answer'], false],
    [['work', 'answer'], false],
  ]) {
    const runtime = detachedRuntime();
    const turn = runtime._turn('synthetic-turn');
    runtime.threads.set('synthetic-thread', { active: turn, closing: null });
    const items = {
      send: { id: 'send', type: 'mcpToolCall', server: 'harnesshub', tool: 'messages_send', status: 'completed' },
      work: { id: 'work', type: 'commandExecution', status: 'completed' },
      answer: { id: 'answer', type: 'agentMessage', text: 'FAKE_ANSWER', phase: 'final_answer' },
    };
    for (const name of sequence) runtime._notification('item/completed', { threadId: 'synthetic-thread', turnId: 'synthetic-turn', item: items[name] });
    runtime._notification('turn/completed', { threadId: 'synthetic-thread', turn: { id: 'synthetic-turn', status: 'completed' } });
    const result = await turn.done.promise;
    assert.equal(result.answeredAfterSend === true, expected, sequence.join(','));
    assert.doesNotMatch(JSON.stringify(result), /FAKE_ANSWER/);
  }
});

test('0.172 changes model and effort in place instead of resuming stale settings', async t => {
  const { runtime, events } = await setup(t, 'settings-0172');
  await runtime.start();
  const id = await runtime.open({ settings: { model: 'synthetic-model', reasoningEffort: 'medium' } });
  await runtime.prompt(id, 'fixed synthetic input');
  const same = await runtime.reconfigure(id, { model: 'synthetic-other', reasoningEffort: 'high' });
  assert.equal(same, id);
  assert.equal(runtime.getMetadata(id).model, 'synthetic-other');
  assert.equal(runtime.getMetadata(id).reasoningEffort, 'high');
  const audit = await events();
  assert.ok(audit.some(item => item.method === 'thread/settings/update'));
  assert.equal(audit.some(item => item.method === 'thread/resume'), false);
});

test('0.172 in-place settings keeps the thread for a model/effort change with a default provider', async t => {
  const { runtime, events } = await setup(t, 'settings-0172');
  await runtime.start();
  const id = await runtime.open({ settings: { model: 'synthetic-model', reasoningEffort: 'medium' } });
  await runtime.prompt(id, 'fixed synthetic input');
  assert.equal(await runtime.reconfigure(id, { model: 'synthetic-other', reasoningEffort: null }), id);
  assert.equal(runtime.getMetadata(id).model, 'synthetic-other');
  const audit = await events();
  assert.equal(audit.filter(item => item.method === 'thread/settings/update').length, 1);
  assert.equal(audit.some(item => item.method === 'thread/resume' || item.method === 'thread/fork'), false);
});

test('0.172 clears an explicit provider by forking instead of keeping it in place', async t => {
  const { runtime, events } = await setup(t, 'settings-0172');
  await runtime.start();
  const id = await runtime.open({ settings: { model: 'synthetic-model', reasoningEffort: 'high',
    modelProvider: 'synthetic-provider' } });
  await runtime.prompt(id, 'fixed synthetic input');
  const moved = await runtime.reconfigure(id, { model: 'synthetic-model', reasoningEffort: 'high' });
  assert.notEqual(moved, id);
  const audit = await events();
  assert.equal(audit.some(item => item.method === 'thread/settings/update'), false);
  assert.ok(audit.some(item => item.method === 'thread/fork'));
});

test('0.172 surfaces a settings/update rejection and a readback mismatch instead of resuming the old model', async t => {
  for (const mode of ['settings-0172-reject', 'settings-0172-ignore']) {
    const { runtime, events } = await setup(t, mode);
    await runtime.start();
    const id = await runtime.open({ settings: { model: 'synthetic-model', reasoningEffort: 'medium' } });
    await runtime.prompt(id, 'fixed synthetic input');
    await assert.rejects(runtime.reconfigure(id, { model: 'synthetic-other', reasoningEffort: 'high' }),
      error => ['CODEX_REQUEST_FAILED', 'CODEX_UNSUPPORTED'].includes(error.code), mode);
    assert.equal((await events()).some(item => item.method === 'thread/resume'), false, mode);
  }
});

test('empty and incomplete Codex frames do not consume the first E5', async () => {
  const runtime = new NativeRuntime({ executable: process.execPath, home: tmpdir(), workspace: tmpdir(),
    token: 'synthetic-secret', hubUrl: 'http://127.0.0.1:65500' });
  const events = [];
  const timing = startPromptTiming((event, fields) => events.push({ event, ...fields }));
  const turn = { owned: true, terminal: false, id: 'synthetic-turn', early: new Map(), timing };
  runtime.threads.set('synthetic-thread', { active: turn });
  const emit = (method, params) => runtime._notification(method, { threadId: 'synthetic-thread', turnId: turn.id, ...params });
  emit('item/agentMessage/delta', { delta: '' });
  emit('item/reasoning/summaryTextDelta', { delta: '' });
  emit('item/reasoning/textDelta', { delta: '' });
  emit('item/completed', { item: { type: 'reasoning', summary: [], content: [] } });
  emit('item/started', { item: { type: 'commandExecution' } });
  runtime._observePromptProgress('thread/tokenUsage/updated', { threadId: 'synthetic-thread', turnId: turn.id,
    tokenUsage: { last: { outputTokens: 5 } } });
  assert.equal(events.some(event => event.event === 'native-prompt-first-progress'), false);
  emit('item/agentMessage/delta', { delta: 'synthetic reply' });
  assert.deepEqual(events.filter(event => event.event === 'native-prompt-first-progress').map(event => event.kind), ['reply']);
  emit('item/agentMessage/delta', { delta: '' });
  assert.equal(events.filter(event => event.event === 'native-prompt-first-progress').length, 1);
  timing.close();
});
