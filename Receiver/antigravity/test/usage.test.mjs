import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { FakeAcpPeer } from './fake-peer.mjs';
import { RouteInsights } from '../../codex-app-server/src/insights.mjs';

const nativeUsage = (inputTokens = 1000, cachedReadTokens = 700) => ({ inputTokens: inputTokens - cachedReadTokens - 100, outputTokens: 100,
  cachedReadTokens, cachedWriteTokens: 100, thoughtTokens: 20, totalTokens: inputTokens + 100 });
const context = (peer, id, used = 1234, size = 10000) => peer.sendUpdate(id,
  { sessionUpdate: 'usage_update', used, size });
const counter = (block, key) => block.session_usage?.[key]?.value ?? null;

async function setup(t, onPrompt) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-usage-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const peer = new FakeAcpPeer({ onPrompt });
  const runtime = new NativeRuntime({ home: path.join(dir, 'home'), workspace: dir, peer });
  t.after(() => runtime.stop());
  const views = new Map();
  const view = id => {
    if (!views.has(id)) views.set(id, new RouteInsights({ source: 'antigravity', freshSession: !runtime.wasResumed(id) }));
    return views.get(id);
  };
  runtime.on('usage', event => view(event.threadId).setUsage(event));
  runtime.on('native-turn-started', event => view(event.threadId).beginNativeTurn(event));
  runtime.on('native-turn-completed', event => view(event.threadId).finishNativeTurn(event));
  await runtime.start();
  const id = await runtime.open({ cwd: dir });
  const block = thread => view(thread).block({ sessionUsage: true, runtimeV2: true, costEstimates: true });
  return { peer, runtime, id, view, block, async run(thread = id) {
    view(thread).startTurn();
    await runtime.prompt(thread, 'synthetic usage test');
    view(thread).endTurn();
    return block(thread);
  } };
}

test('context survives final native usage and real cache/thought/write fields reach RouteInsights', async t => {
  const f = await setup(t, async (peer, { sessionId }) => {
    context(peer, sessionId);
    return { stopReason: 'end_turn', usage: nativeUsage() };
  });
  const block = await f.run();
  assert.equal(block.context.used_tokens.value, 1234);
  assert.equal(block.context.window_tokens.value, 10000);
  assert.equal(counter(block, 'input_tokens'), 1000);
  assert.equal(counter(block, 'output_tokens'), 100);
  assert.equal(counter(block, 'cached_input_tokens'), 700);
  assert.equal(counter(block, 'reasoning_output_tokens'), 20);
  assert.equal(counter(block, 'cache_write_input_tokens'), 100);
  assert.equal(counter(block, 'cached_input_tokens') / counter(block, 'input_tokens'), 0.7);
  assert.notEqual(block.context.used_tokens.value, 1100, 'turn total is not current context');

  // Standard context-only notifications can arrive with no active prompt; do not clear totals.
  context(f.peer, f.id, 1500, 12000);
  const later = f.block(f.id);
  assert.equal(later.context.used_tokens.value, 1500);
  assert.equal(later.context.window_tokens.value, 12000);
  assert.deepEqual(later.session_usage, block.session_usage);
});

test('real agy exclusive input buckets normalize high, full and zero cache hits', async t => {
  for (const cached of [700, 1000, 0]) {
    const f = await setup(t, async () => ({ stopReason: 'end_turn', usage: {
      inputTokens: 1000 - cached, outputTokens: 120, cachedReadTokens: cached,
      cachedWriteTokens: 0, thoughtTokens: 20, totalTokens: 1120,
    } }));
    const block = await f.run();
    assert.equal(counter(block, 'input_tokens'), 1000);
    assert.equal(counter(block, 'cached_input_tokens'), cached);
    assert.equal(block.usage.input_tokens.value, 1000);
    assert.equal(block.usage.cached_input_tokens.value, cached);
  }
});

test('native input buckets must be complete, safe and consistent with the reported total', async t => {
  for (const invalid of [
    { inputTokens: -1 }, { cachedWriteTokens: undefined }, { totalTokens: 1119 },
    { totalTokens: -1 }, { inputTokens: Number.MAX_SAFE_INTEGER },
  ]) {
    const f = await setup(t, async () => ({ stopReason: 'end_turn', usage: {
      inputTokens: 300, outputTokens: 120, cachedReadTokens: 700,
      cachedWriteTokens: 0, thoughtTokens: 20, totalTokens: 1120, ...invalid,
    } }));
    const block = await f.run();
    assert.equal(counter(block, 'input_tokens'), null);
    assert.equal(block.usage.input_tokens.value, null);
  }
});

test('same-turn progress and final snapshots replace each other instead of being added twice', async t => {
  const f = await setup(t, async (peer, { sessionId }) => {
    context(peer, sessionId);
    peer.sendUpdate(sessionId, { sessionUpdate: 'usage_update', usage: nativeUsage(500, 300) });
    peer.sendUpdate(sessionId, { sessionUpdate: 'usage_update', usage: nativeUsage(800, 500) });
    peer.sendUpdate(sessionId, { sessionUpdate: 'usage_update', usage: nativeUsage(800, 500) });
    return { stopReason: 'end_turn', usage: nativeUsage(1200, 900) };
  });
  let block = await f.run();
  assert.equal(counter(block, 'input_tokens'), 1200);
  assert.equal(counter(block, 'cached_input_tokens'), 900);
  f.peer.onPrompt = async () => ({ stopReason: 'end_turn', usage: nativeUsage(800, 400) });
  block = await f.run();
  assert.equal(counter(block, 'input_tokens'), 2000);
  assert.equal(counter(block, 'cached_input_tokens'), 1300);
  assert.equal(block.usage.input_tokens.value, 800);
  assert.equal(block.usage.cached_input_tokens.value, 400);
  assert.equal(block.context.used_tokens.value, 1234, 'token-only turn retains the last observed context');
});

test('missing cache remains unknown across subsequent turns; explicit zero and legacy aliases remain valid', async t => {
  const missing = await setup(t, async () => ({ stopReason: 'end_turn', usage: { inputTokens: 1000, outputTokens: 100 } }));
  assert.equal(counter(await missing.run(), 'cached_input_tokens'), null);
  missing.peer.onPrompt = async () => ({ stopReason: 'end_turn', usage: nativeUsage() });
  let block = await missing.run();
  assert.equal(counter(block, 'input_tokens'), 2000);
  assert.equal(counter(block, 'cached_input_tokens'), null, 'an earlier cache gap cannot be filled with zero');
  assert.equal(counter(block, 'reasoning_output_tokens'), null);
  assert.equal(counter(block, 'cache_write_input_tokens'), null);

  const zero = await setup(t, async () => ({ stopReason: 'end_turn', usage: {
    input_tokens: 1000, output_tokens: 10, cached_input_tokens: 0, reasoning_output_tokens: 0, cache_write_input_tokens: 0 } }));
  block = await zero.run();
  assert.equal(counter(block, 'cached_input_tokens'), 0);
  assert.equal(counter(block, 'reasoning_output_tokens'), 0);
  assert.equal(counter(block, 'cache_write_input_tokens'), 0);
  assert.equal(block.context.used_tokens.value, null, 'input tokens cannot substitute for context');
});

test('missing input/output and a turn with no usage are accounting gaps, not fabricated zero contributions', async t => {
  const f = await setup(t, async () => ({ stopReason: 'end_turn', usage: { cachedReadTokens: 0 } }));
  let block = await f.run();
  assert.equal(counter(block, 'input_tokens'), null);
  assert.equal(counter(block, 'output_tokens'), null);
  f.peer.onPrompt = async (peer, { sessionId }) => {
    context(peer, sessionId, 50, 1000);
    return { stopReason: 'end_turn', usage: nativeUsage() };
  };
  block = await f.run();
  assert.equal(counter(block, 'input_tokens'), null);
  assert.equal(block.context.used_tokens.value, 50);

  const gap = await setup(t, async (peer, { sessionId }) => {
    context(peer, sessionId);
    return { stopReason: 'end_turn', usage: nativeUsage() };
  });
  await gap.run();
  gap.peer.onPrompt = async (peer, { sessionId }) => {
    context(peer, sessionId, 2000, 10000);
    return { stopReason: 'end_turn' };
  };
  block = await gap.run();
  assert.equal(counter(block, 'cached_input_tokens'), null);
  assert.equal(counter(block, 'input_tokens'), null);
  assert.equal(block.context.used_tokens.value, 2000);
});

test('negative, malformed, inconsistent and overflowing native counters stay unknown', async t => {
  for (const value of [-1, '700', NaN, Infinity, Number.MAX_SAFE_INTEGER + 1]) {
    const f = await setup(t, async () => ({ stopReason: 'end_turn', usage: { ...nativeUsage(), cachedReadTokens: value } }));
    assert.equal(counter(await f.run(), 'cached_input_tokens'), null);
  }
  const subsets = await setup(t, async () => ({ stopReason: 'end_turn', usage: {
    input_tokens: 100, output_tokens: 10, cached_input_tokens: 101, cache_write_input_tokens: 101, reasoning_output_tokens: 11 } }));
  let block = await subsets.run();
  for (const field of ['cached_input_tokens', 'cache_write_input_tokens', 'reasoning_output_tokens']) assert.equal(counter(block, field), null);

  const overflow = await setup(t, async () => ({ stopReason: 'end_turn', usage: nativeUsage(Number.MAX_SAFE_INTEGER, 0) }));
  await overflow.run();
  overflow.peer.onPrompt = async () => ({ stopReason: 'end_turn', usage: { inputTokens: 1, outputTokens: 0, cachedReadTokens: 0 } });
  block = await overflow.run();
  assert.equal(counter(block, 'input_tokens'), null);
  assert.equal(counter(block, 'cached_input_tokens'), 0);
});

test('a restored session does not invent historical totals, while current context remains observable', async t => {
  const f = await setup(t, async (peer, { sessionId }) => {
    context(peer, sessionId, 2000, 20000);
    return { stopReason: 'end_turn', usage: nativeUsage() };
  });
  await f.runtime.close(f.id, { keepNative: true });
  const restored = await f.runtime.open({ savedThreadId: f.id });
  assert.equal(f.runtime.wasResumed(restored), true);
  const block = await f.run(restored);
  assert.equal(block.context.used_tokens.value, 2000);
  assert.equal(block.context.window_tokens.value, 20000);
  assert.equal(counter(block, 'input_tokens'), null);
  assert.equal(counter(block, 'cached_input_tokens'), null);
  assert.equal(block.usage.input_tokens.value, 1000);
  assert.equal(block.usage.cached_input_tokens.value, 700);
  assert.equal(block.usage.input_tokens.source, 'antigravity.session_prompt.usage');
});

test('resumed ACP progress refreshes context and turn speed without promoting turn cache hits to session totals', async t => {
  const options = { sessionUsage: true, outputThroughput: true, outputThroughputCheckpoints: true };
  let live, duplicate, latest;
  const f = await setup(t, async (peer, { sessionId }) => {
    await new Promise(resolve => setTimeout(resolve, 8));
    const send = outputTokens => peer.sendUpdate(sessionId, { sessionUpdate: 'usage_update', used: 3200, size: 64000,
      usage: { ...nativeUsage(), outputTokens, totalTokens: 1000 + outputTokens } });
    send(40);
    live = f.view(sessionId).block(options);
    send(40);
    duplicate = f.view(sessionId).block(options);
    send(60);
    latest = f.view(sessionId).block(options);
    return { stopReason: 'end_turn', usage: nativeUsage() };
  });
  await f.runtime.close(f.id, { keepNative: true });
  const restored = await f.runtime.open({ savedThreadId: f.id });
  const updates = [];
  f.runtime.on('usage', e => updates.push(e));
  await f.run(restored);
  assert.equal(updates[0].runtimeRefresh, true);
  assert.equal(live.context.used_tokens.value, 3200);
  assert.equal(live.session_usage, undefined);
  assert.equal(live.usage.cached_input_tokens.value, 700);
  assert.equal(live.output_throughput.timing_basis, 'turn_elapsed');
  assert.equal(live.output_throughput.output_tokens.value, 40);
  assert.deepEqual(duplicate.output_throughput, live.output_throughput);
  assert.equal(latest.output_throughput.output_tokens.value, 60);
  assert.equal(f.view(restored).block(options).output_throughput.timing_basis, 'turn_wall');
});

test('different native sessions cannot inherit each other\'s context or cache counters', async t => {
  const f = await setup(t, async (peer, { sessionId }) => {
    context(peer, sessionId, 5000, 20000);
    return { stopReason: 'end_turn', usage: nativeUsage() };
  });
  const first = await f.run();
  f.peer.onPrompt = async () => ({ stopReason: 'end_turn', usage: nativeUsage(500, 0) });
  const other = await f.runtime.open();
  const second = await f.run(other);
  assert.equal(second.context.used_tokens.value, null);
  assert.equal(second.context.window_tokens.value, null);
  assert.equal(counter(second, 'cached_input_tokens'), 0);
  assert.equal(counter(second, 'input_tokens'), 500);
  assert.deepEqual(f.block(f.id).session_usage, first.session_usage);
  assert.equal(f.block(f.id).context.used_tokens.value, 5000);
});

test('a failed prompt invalidates incomplete accounting but preserves observed context', async t => {
  const f = await setup(t, async (peer, { sessionId }) => {
    context(peer, sessionId);
    return { stopReason: 'end_turn', usage: nativeUsage() };
  });
  await f.run();
  f.peer.onPrompt = async () => { throw new Error('synthetic request failure'); };
  await assert.rejects(f.run(), { code: 'ANTIGRAVITY_REQUEST_FAILED' });
  const block = f.block(f.id);
  assert.equal(counter(block, 'input_tokens'), null);
  assert.equal(counter(block, 'cached_input_tokens'), null);
  assert.equal(block.context.used_tokens.value, 1234);
  assert.equal(block.usage, undefined, 'failed prompt must clear earlier direct usage');
});

test('cancellation without final usage invalidates even an earlier progress snapshot', async t => {
  const f = await setup(t, async (peer, { sessionId }) => {
    context(peer, sessionId);
    peer.sendUpdate(sessionId, { sessionUpdate: 'usage_update', usage: nativeUsage() });
    return { stopReason: 'cancelled' };
  });
  let block = await f.run();
  assert.equal(counter(block, 'input_tokens'), null);
  assert.equal(counter(block, 'cached_input_tokens'), null);
  assert.equal(block.context.used_tokens.value, 1234);
  assert.equal(block.usage, undefined, 'cancelled prompt must clear incomplete progress');
  f.peer.onPrompt = async () => ({ stopReason: 'end_turn', usage: nativeUsage() });
  block = await f.run();
  assert.equal(counter(block, 'input_tokens'), null);
  assert.equal(counter(block, 'cached_input_tokens'), null);
  assert.equal(block.usage.input_tokens.value, 1000, 'next complete turn remains independently observable');
});
