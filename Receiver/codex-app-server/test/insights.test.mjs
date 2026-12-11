import { test } from 'node:test';
import assert from 'node:assert/strict';
import { RouteInsights } from '../src/insights.mjs';

const counters = (inputTokens, outputTokens, cachedInputTokens = 0, reasoningOutputTokens = 0) =>
  ({ inputTokens, outputTokens, cachedInputTokens, reasoningOutputTokens });
const usage = (insights, total, options = {}) => insights.setUsage({ turnId: options.turnId ?? 'native-turn',
  tokenUsage: { total, last: options.last ?? counters(1, 1), modelContextWindow: options.window ?? 200000 } });

test('cache writes are separately gated and a known fresh session can price its first native turn', () => {
  const insights = new RouteInsights({ freshSession: true });
  insights.startTurn();
  usage(insights, { ...counters(1000, 20, 900), cacheWriteInputTokens: 5 });
  insights.endTurn();
  assert.deepEqual(insights.costCounters(), { input: 1000, output: 20, cached: 900, written: 5 });
  assert.equal(insights.block({ sessionUsage: true }).session_usage.cache_write_input_tokens, undefined);
  assert.equal(insights.block({ sessionUsage: true, costEstimates: true }).session_usage.cache_write_input_tokens.value, 5);
  insights.startTurn();
  usage(insights, { ...counters(2000, 40, 1800), cacheWriteInputTokens: 10 });
  assert.equal(insights.block().usage.cache_write_input_tokens, undefined);
  assert.equal(insights.block({ costEstimates: true }).usage.cache_write_input_tokens.value, 5);
});

test('usage ledger sample carries the actual model and a fresh first turn delta from zero', () => {
  const insights = new RouteInsights({ freshSession: true });
  insights.setMetadata({ model: 'synthetic-model', modelProvider: 'synthetic', reasoningEffort: 'high' });
  insights.startTurn();
  insights.beginNativeTurn({ turnId: 'native-turn' });
  usage(insights, { ...counters(1000, 20, 900, 5), cacheWriteInputTokens: 7 });
  const sample = insights.usageLedgerSample();
  assert.equal(sample.nativeTurnId, 'native-turn');
  assert.deepEqual(sample.model, { provider: 'synthetic', model_id: 'synthetic-model' });
  assert.deepEqual(sample.counters, { input: 1000, output: 20, cached: 900, reasoning: 5, written: 7 });
  assert.deepEqual(sample.costCounters, { input: 1000, output: 20, cached: 900, written: 7 });
  assert.equal(sample.costModelId, 'synthetic-model');
  assert.equal(sample.costModelChanged, false);
  assert.equal(sample.source, 'codex.thread_token_usage.total_delta');
  assert.ok(sample.occurredAt);
  insights.endTurn();
  assert.equal(insights.usageLedgerSample().occurredAt, insights.block().turn.ended_at,
    'after a completed turn the sample uses its native end time');
});

test('usage ledger sample is the per-turn delta, never the cumulative thread total', () => {
  const insights = new RouteInsights();
  insights.setMetadata({ model: 'synthetic-model' });
  insights.startTurn();
  usage(insights, counters(1000, 20, 900, 5));
  insights.endTurn();
  insights.startTurn();
  usage(insights, counters(1300, 50, 1150, 10));
  assert.deepEqual(insights.usageLedgerSample().counters,
    { input: 300, output: 30, cached: 250, reasoning: 5, written: null });
});

test('usage ledger sample keeps an unknown model and an unknown baseline instead of fabricating counters', () => {
  const insights = new RouteInsights();
  insights.startTurn();
  usage(insights, counters(1000, 20));
  const sample = insights.usageLedgerSample();
  assert.equal(sample.model, null);
  assert.deepEqual(sample.counters, { input: null, output: null, cached: null, reasoning: null, written: null });
  assert.equal(sample.costModelId, null);
  assert.equal(sample.costModelChanged, false);
});

test('resumed history has no invented baseline and invalid cache write subsets become unknown', () => {
  const insights = new RouteInsights();
  insights.startTurn();
  usage(insights, { ...counters(1000, 20, 900), cacheWriteInputTokens: 101 });
  assert.deepEqual(insights.costCounters(), { input: null, output: null, cached: null, written: null });
  assert.equal(insights.block({ sessionUsage: true, costEstimates: true }).session_usage.cache_write_input_tokens.value, null);
  insights.endTurn();
  insights.startTurn();
  insights.endTurn();
  assert.deepEqual(insights.costCounters(), { input: null, output: null, cached: null, written: null }, 'a missing new sample cannot manufacture zero usage');
});

test('empty state is absent and real metadata is configured rather than effective', () => {
  const insights = new RouteInsights();
  assert.equal(insights.block(), null);
  insights.setMetadata({ model: ' model-a ', modelProvider: 'openai', reasoningEffort: 'high', hidden: 'SYNTHETIC_PRIVATE' });
  const block = insights.block();
  assert.deepEqual(block.model, { provider: 'openai', id: 'model-a', display_name: 'model-a', basis: 'configured', source: 'codex.thread' });
  assert.deepEqual(block.reasoning, { effort_raw: 'high', basis: 'configured', source: 'codex.thread' });
  assert.equal(JSON.stringify(block).includes('SYNTHETIC_PRIVATE'), false);
  assert.equal(block.usage, undefined);
});

test('partial metadata preserves other fields and invalid or explicit null data becomes unknown', () => {
  const insights = new RouteInsights();
  insights.setMetadata({ model: 'model-a', modelProvider: 'openai', reasoningEffort: 'high' });
  insights.setMetadata({ model: 'model-b' });
  assert.equal(insights.block().reasoning.effort_raw, 'high');
  insights.setMetadata({ model: 'x'.repeat(201), modelProvider: '\u0000provider', reasoningEffort: null });
  const block = insights.block();
  assert.equal(block.model.basis, 'unknown');
  assert.equal(block.model.provider, null);
  assert.equal(block.reasoning.effort_raw, null);
  assert.equal(block.reasoning.basis, 'unknown');
});

test('runtime provider retains valid spaces but respects its older 100-character schema limit', () => {
  const insights = new RouteInsights();
  insights.setMetadata({ model: 'model-a', modelProvider: ' custom ' });
  assert.equal(insights.block().model.provider, ' custom ');
  insights.setMetadata({ modelProvider: 'p'.repeat(100) });
  assert.equal(insights.block().model.provider.length, 100);
  insights.setMetadata({ modelProvider: 'p'.repeat(101) });
  assert.equal(insights.block().model.provider, null);
  insights.setMetadata({ modelProvider: 'p'.repeat(128) });
  assert.equal(insights.block().model.provider, null);
});

test('missing metadata and usage never invent zero or unsupported reasoning', () => {
  const insights = new RouteInsights();
  insights.startTurn();
  const block = insights.block();
  assert.equal(block.model.id, null);
  assert.equal(block.reasoning.basis, 'unknown');
  assert.equal(block.context.used_tokens.value, null);
  assert.equal(block.context.window_tokens.value, null);
  assert.equal(block.context.basis, 'unknown');
  assert.equal(block.turn, null);
  assert.equal(block.usage, undefined);
  assert.equal(block.usage?.input_tokens.value, undefined);
});

test('first turn without a baseline omits turn usage but can report native session totals', () => {
  const insights = new RouteInsights();
  insights.startTurn();
  usage(insights, counters(1500, 300, 500, 200));
  const block = insights.block();
  assert.equal(block.usage, undefined);
  assert.equal(insights.block({ sessionUsage: true }).session_usage.input_tokens.value, 1500);
  assert.equal(block.context.window_tokens.value, 200000);
  assert.equal(block.context.window_tokens.quality, 'reported');
  assert.equal(block.context.used_tokens.value, null);
  assert.equal(block.context.basis, 'unknown');
});

test('active context follows the latest native total independently of cumulative usage', () => {
  const insights = new RouteInsights();
  insights.startTurn();
  usage(insights, counters(500_000, 3_000), { last: { totalTokens: 145_000 } });
  assert.deepEqual(insights.block().context.used_tokens, {
    value: 145_000, quality: 'estimated', source: 'codex.thread_token_usage.last_total_tokens',
  });
  assert.equal(insights.block().context.basis, 'estimated_window');
  // A compaction can shrink current context even as lifetime usage grows.
  usage(insights, counters(550_000, 3_500), { last: { totalTokens: 35_000 } });
  assert.equal(insights.block().context.used_tokens.value, 35_000);
  assert.equal(insights.block({ sessionUsage: true }).session_usage.input_tokens.value, 550_000);
  usage(insights, counters(550_000, 3_500), { last: { totalTokens: -1 } });
  assert.equal(insights.block().context.used_tokens.value, null);
  assert.equal(insights.block().context.basis, 'unknown');
});

test('usage is the cumulative difference between samples within one turn, without adding last', () => {
  const insights = new RouteInsights();
  usage(insights, counters(1000, 100, 400, 20)); // previously observed thread total
  insights.startTurn();
  usage(insights, counters(1300, 130, 500, 30), { last: counters(999999, 999999) });
  usage(insights, counters(1700, 180, 600, 40), { last: counters(999999, 999999) });
  insights.endTurn();
  const block = insights.block();
  assert.equal(block.usage.input_tokens.value, 700);
  assert.equal(block.usage.output_tokens.value, 80);
  assert.equal(block.usage.cached_input_tokens.value, 200);
  assert.equal(block.usage.reasoning_output_tokens.value, 20);
  assert.ok(block.turn.duration_ms >= 0);
  assert.ok(Date.parse(block.turn.ended_at) >= Date.parse(block.turn.started_at));
});

test('repeated cumulative snapshots do not count twice or mutate the report signature', () => {
  const insights = new RouteInsights();
  usage(insights, counters(1000, 100));
  insights.startTurn();
  usage(insights, counters(1300, 120));
  const before = insights.block();
  usage(insights, counters(1300, 120));
  assert.deepEqual(insights.block(), before);
  assert.equal(before.usage.input_tokens.value, 300);
});

test('later actions use the last thread total and reset only their own usage', () => {
  const insights = new RouteInsights();
  usage(insights, counters(1000, 100));
  insights.startTurn();
  usage(insights, counters(1300, 120));
  insights.endTurn();
  insights.startTurn();
  assert.equal(insights.block().usage, undefined);
  usage(insights, counters(1500, 160));
  assert.equal(insights.block().usage.input_tokens.value, 200);
  assert.equal(insights.block().usage.output_tokens.value, 40);
  assert.equal(insights.block().context.window_tokens.value, 200000);
});

test('regressed, missing and malformed counters stay unknown while valid fields survive', () => {
  const insights = new RouteInsights();
  usage(insights, counters(1000, 100, 200, 20));
  insights.startTurn();
  usage(insights, { inputTokens: 900, outputTokens: 110, cachedInputTokens: '300', reasoningOutputTokens: -1 });
  const block = insights.block();
  assert.equal(block.usage.input_tokens.value, null);
  assert.equal(block.usage.output_tokens.value, 10);
  assert.equal(block.usage.cached_input_tokens.value, null);
  assert.equal(block.usage.reasoning_output_tokens.value, null);
});

test('counter values are safe integers and windows must be positive', () => {
  const insights = new RouteInsights();
  usage(insights, counters(1000, 100));
  insights.startTurn();
  for (const invalid of [-1, 1.5, '1200', Infinity, Number.MAX_SAFE_INTEGER + 1]) {
    usage(insights, { inputTokens: invalid }, { window: invalid });
    assert.equal(insights.block().usage, undefined);
    assert.equal(insights.block().context.window_tokens.value, null);
  }
  usage(insights, counters(1000, 100), { window: 0 });
  assert.equal(insights.block().context.window_tokens.value, null);
  assert.equal(insights.block().usage.input_tokens.value, 0);
  assert.equal(insights.block().usage.input_tokens.quality, 'reported');
});

test('invalid subset deltas become unknown instead of violating Hub report validation', () => {
  const insights = new RouteInsights();
  usage(insights, counters(1000, 100, 200, 20));
  insights.startTurn();
  usage(insights, counters(1100, 110, 500, 50));
  const block = insights.block();
  assert.equal(block.usage.input_tokens.value, 100);
  assert.equal(block.usage.output_tokens.value, 10);
  assert.equal(block.usage.cached_input_tokens.value, null);
  assert.equal(block.usage.reasoning_output_tokens.value, null);
});

test('returned blocks cannot mutate stored metadata, counters or response timing', () => {
  const insights = new RouteInsights();
  usage(insights, counters(1000, 100));
  insights.setMetadata({ model: 'model-a' });
  insights.startTurn();
  usage(insights, counters(1300, 120));
  insights.endTurn();
  const block = insights.block();
  block.model.id = 'mutated';
  block.usage.input_tokens.value = 999;
  block.turn.duration_ms = 999;
  const again = insights.block();
  assert.equal(again.model.id, 'model-a');
  assert.equal(again.usage.input_tokens.value, 300);
  assert.notEqual(again.turn.duration_ms, 999);
});

test('unknown usage fields and inactive samples never retain private protocol data', () => {
  const insights = new RouteInsights();
  insights.setUsage({ turnId: 'native-turn', tokenUsage: { modelContextWindow: 200000, total: { inputTokens: 42, text: 'SYNTHETIC_PRIVATE' }, prompt: 'SYNTHETIC_PRIVATE' } });
  const block = insights.block();
  assert.equal(block.usage, undefined);
  assert.equal(JSON.stringify(block).includes('SYNTHETIC_PRIVATE'), false);
  const before = insights.block();
  insights.setUsage({ tokenUsage: { total: counters(99, 99) } });
  assert.deepEqual(insights.block(), before);
});

test('captured native completion excludes later Hub queries and malformed timestamps fall back safely', t => {
  let tick = 100;
  t.mock.method(performance, 'now', () => tick);
  const insights = new RouteInsights();
  insights.startTurn();
  const endedAt = new Date();
  tick = 200; // The Hub output query finished well after native completion.
  insights.endTurn({ endedAt, endedTick: 125 });
  assert.equal(insights.block().turn.ended_at, endedAt.toISOString());
  assert.equal(insights.block().turn.duration_ms, 25);
  insights.startTurn();
  tick = 210;
  insights.endTurn({ endedAt: new Date(NaN), endedTick: Infinity });
  assert.equal(insights.block().turn.duration_ms, 10);
  assert.ok(Number.isFinite(Date.parse(insights.block().turn.ended_at)));
});

test('session totals and turn deltas remain separate and capability options are independent', () => {
  const insights = new RouteInsights();
  usage(insights, counters(1000, 100, 300, 20));
  insights.startTurn();
  insights.beginNativeTurn({ turnId: 'next' });
  usage(insights, counters(1200, 140, 350, 30), { turnId: 'next' });
  insights.endTurn({ outcome: 'completed' });
  const base = insights.block();
  assert.equal(base.session_usage, undefined);
  assert.equal(base.tools, undefined);
  assert.equal(base.turn.outcome, undefined);
  const session = insights.block({ sessionUsage: true });
  assert.equal(session.session_usage.input_tokens.value, 1200);
  assert.equal(session.session_usage.reasoning_output_tokens.value, 30);
  assert.equal(session.usage.input_tokens.value, 200);
  const v2 = insights.block({ runtimeV2: true });
  assert.equal(v2.session_usage, undefined);
  assert.equal(v2.tools.calls.value, 0);
  assert.equal(v2.turn.outcome, 'completed');
  session.session_usage.input_tokens.value = 9999;
  assert.equal(insights.block({ sessionUsage: true }).session_usage.input_tokens.value, 1200);
});

test('malformed session subsets become unknown, genuine zero is reported, new session has no stale totals', () => {
  const insights = new RouteInsights();
  usage(insights, counters(5, 2, 7, 3));
  const block = insights.block({ sessionUsage: true });
  assert.equal(block.session_usage.input_tokens.value, 5);
  assert.equal(block.session_usage.cached_input_tokens.value, null);
  assert.equal(block.session_usage.reasoning_output_tokens.value, null);
  usage(insights, counters(0, 0));
  assert.equal(insights.block({ sessionUsage: true }).session_usage.input_tokens.value, 0);
  const fresh = new RouteInsights({ freshSession: true });
  fresh.startTurn();
  assert.equal(fresh.block({ sessionUsage: true }).session_usage, undefined);
  assert.equal(fresh.block().context.compaction_count, 0);
});

test('tool lifecycle deduplicates IDs, sums parallel durations and excludes private fields', () => {
  const insights = new RouteInsights();
  insights.startTurn();
  insights.beginNativeTurn({ turnId: 't1' });
  const event = (itemId, phase, fields = {}) => insights.setItem({ turnId: 't1', itemId, phase, kind: 'shell', ...fields });
  event('a', 'started', { command: 'PRIVATE_SENTINEL' });
  event('a', 'started');
  event('b', 'started', { kind: 'hub' });
  const active = insights.block({ runtimeV2: true });
  assert.equal(active.tools.calls.value, 2);
  assert.equal(active.tools.active.kind, 'hub');
  assert.ok(Date.parse(active.tools.active.since) <= Date.parse(active.observed_at));
  event('a', 'completed', { status: 'failed', durationMs: 12 });
  event('a', 'completed', { status: 'failed', durationMs: 999 });
  event('b', 'completed', { kind: 'hub', status: 'completed', durationMs: 8, result: 'PRIVATE_SENTINEL' });
  insights.finishNativeTurn({ turnId: 't1', status: 'completed' });
  insights.endTurn();
  const result = insights.block({ runtimeV2: true });
  assert.equal(result.tools.calls.value, 2);
  assert.equal(result.tools.failed.value, 1);
  assert.equal(result.tools.total_ms.value, 20);
  assert.equal(result.tools.total_ms.quality, 'reported');
  assert.equal(result.tools.active, null);
  assert.deepEqual(result.tools.last, { kind: 'hub', status: 'completed', duration_ms: 8 });
  assert.equal(JSON.stringify(result).includes('PRIVATE_SENTINEL'), false);
});

test('receiver tool timing is estimated and unfinished tools are never left active or marked completed', t => {
  let tick = 100;
  t.mock.method(performance, 'now', () => tick);
  const insights = new RouteInsights();
  insights.startTurn(); insights.beginNativeTurn({ turnId: 't' });
  insights.setItem({ turnId: 't', itemId: 'a', phase: 'started', kind: 'file_write' });
  tick = 110;
  insights.setItem({ turnId: 't', itemId: 'a', phase: 'completed', kind: 'file_write', status: 'cancelled' });
  assert.equal(insights.block({ runtimeV2: true }).tools.total_ms.quality, 'estimated');
  assert.equal(insights.block({ runtimeV2: true }).tools.total_ms.value, 10);
  insights.setItem({ turnId: 't', itemId: 'b', phase: 'started', kind: 'other' });
  insights.finishNativeTurn({ turnId: 't', status: 'interrupted' });
  insights.endTurn();
  const result = insights.block({ runtimeV2: true });
  assert.equal(result.turn.outcome, 'cancelled');
  assert.equal(result.tools.active, null);
  assert.equal(result.tools.failed.quality, 'unknown');
  assert.equal(result.tools.total_ms.value, null);
  assert.equal(result.tools.last.status, 'unknown');
  assert.equal(result.tools.last.duration_ms, null);
});

test('compaction counts are session-scoped only for fresh threads and ignore other rounds', () => {
  for (const freshSession of [false, true]) {
    const insights = new RouteInsights({ freshSession });
    insights.startTurn(); insights.beginNativeTurn({ turnId: 't' });
    const compact = { turnId: 't', itemId: 'c', phase: 'completed', compaction: true };
    insights.setItem({ ...compact, phase: 'started' });
    insights.setItem(compact); insights.setItem(compact);
    insights.setItem({ ...compact, turnId: 'stale', itemId: 'other' });
    assert.equal(insights.block().context.compaction_count, freshSession ? 1 : null);
    insights.endTurn(); insights.startTurn(); insights.beginNativeTurn({ turnId: 't2' });
    assert.equal(insights.block().context.compaction_count, freshSession ? 1 : null);
    assert.equal(insights.block({ runtimeV2: true }).tools.calls.value, 0);
    assert.equal(insights.block().turn, null);
  }
});

test('a reminder is a new turn and stale turn usage cannot overwrite its counters', () => {
  const insights = new RouteInsights();
  usage(insights, counters(1000, 100));
  insights.startTurn(); insights.beginNativeTurn({ turnId: 'first' });
  usage(insights, counters(1300, 130), { turnId: 'first' });
  insights.endTurn({ outcome: 'completed' });
  insights.startTurn(); insights.beginNativeTurn({ turnId: 'reminder' });
  usage(insights, counters(1400, 150), { turnId: 'reminder' });
  const before = insights.block({ sessionUsage: true });
  usage(insights, counters(9999, 999), { turnId: 'first' });
  assert.deepEqual(insights.block({ sessionUsage: true }), before);
  insights.endTurn({ outcome: 'error' });
  assert.equal(insights.block().usage.input_tokens.value, 100);
  assert.equal(insights.block({ sessionUsage: true }).session_usage.input_tokens.value, 1400);
  assert.equal(insights.block({ runtimeV2: true }).turn.outcome, 'error');
});

test('native per-turn snapshots survive unknown history without inventing session totals', () => {
  const insights = new RouteInsights({ source: 'antigravity' });
  insights.startTurn(); insights.beginNativeTurn({ turnId: 'current' });
  const emit = (turnId, turnUsage) => insights.setUsage({ turnId, turnUsage,
    tokenUsage: { total: { inputTokens: null, outputTokens: null }, last: { totalTokens: 1500 } } });
  emit('current', { inputTokens: 1000, outputTokens: 120, cachedInputTokens: 700, private: 'SYNTHETIC_PRIVATE' });
  let block = insights.block({ sessionUsage: true });
  assert.equal(block.session_usage, undefined);
  assert.equal(block.usage.input_tokens.value, 1000);
  assert.equal(block.usage.cached_input_tokens.value, 700);
  assert.equal(block.usage.input_tokens.source, 'antigravity.session_prompt.usage');
  assert.ok(!JSON.stringify(block).includes('SYNTHETIC_PRIVATE'));
  const before = structuredClone(block);
  emit('foreign', { inputTokens: 9999, cachedInputTokens: 9999 });
  assert.deepEqual(insights.block({ sessionUsage: true }), before);
  emit('current', { inputTokens: 2000, outputTokens: 200, cachedInputTokens: 0 });
  assert.equal(insights.block().usage.input_tokens.value, 2000, 'replace progress; never add snapshots');
  insights.finishNativeTurn({ turnId: 'current', status: 'completed' });
  insights.setUsage({ turnId: 'current', tokenUsage: { total: { inputTokens: null }, last: { totalTokens: 1800 } } });
  assert.equal(insights.block().usage.input_tokens.value, 2000, 'late context-only notification cannot clear direct usage');
  assert.equal(insights.block().context.used_tokens.value, 1800);
  insights.endTurn();
  emit('current', { inputTokens: 9999, cachedInputTokens: 9999 });
  assert.equal(insights.block().usage.input_tokens.value, 2000, 'inactive direct snapshots cannot alter completed usage');
  insights.startTurn(); insights.beginNativeTurn({ turnId: 'next' });
  emit('next', {});
  assert.equal(insights.block().usage, undefined, 'new turn cannot inherit old counters');
  insights.setUsage({ turnId: 'next', tokenUsage: { total: { inputTokens: 500 }, last: { totalTokens: 2000 } } });
  assert.equal(insights.block().usage, undefined, 'explicit unknown direct usage cannot be replaced by context-only totals');
  emit('next', { inputTokens: 100, outputTokens: 1, cachedInputTokens: 101, reasoningOutputTokens: 2 });
  block = insights.block();
  assert.equal(block.usage.cached_input_tokens.value, null);
  assert.equal(block.usage.reasoning_output_tokens.value, null);
});

test('missing tool starts and explicit event gaps suppress incomplete tool and session counts', () => {
  const insights = new RouteInsights({ freshSession: true });
  insights.startTurn(); insights.beginNativeTurn({ turnId: 't' });
  insights.setItem({ turnId: 't', itemId: 'missing', phase: 'completed', kind: 'shell', status: 'completed', durationMs: 5 });
  assert.equal(insights.block({ runtimeV2: true }).tools, undefined);
  insights.invalidateMetrics({ turnId: 't' });
  assert.equal(insights.block().context.compaction_count, null);
  insights.endTurn(); insights.startTurn(); insights.beginNativeTurn({ turnId: 'next' });
  assert.equal(insights.block().context.compaction_count, null);
  assert.equal(insights.block({ runtimeV2: true }).tools.calls.value, 0);
});

test('only an explicit native reroute is effective and it expires at the next prompt', () => {
  const insights = new RouteInsights();
  insights.setMetadata({ model: 'configured', modelProvider: 'synthetic' });
  insights.startTurn(); insights.beginNativeTurn({ turnId: 't' });
  insights.setRoutedModel({ turnId: 'stale', model: 'wrong' });
  assert.equal(insights.block().model.basis, 'configured');
  insights.setRoutedModel({ turnId: 't', model: 'resolved-model' });
  assert.deepEqual(insights.block().model, { provider: null, id: 'resolved-model', display_name: 'resolved-model', basis: 'effective', source: 'codex.model_rerouted' });
  insights.endTurn(); insights.startTurn();
  assert.equal(insights.block().model.id, 'configured');
  assert.equal(insights.block().model.basis, 'configured');
});

test('buffered lifecycle notifications preserve receiver arrival timing rather than replay timing', t => {
  t.mock.method(performance, 'now', () => 1000);
  const insights = new RouteInsights();
  insights.startTurn(); insights.beginNativeTurn({ turnId: 't' });
  const since = new Date(Date.now() - 1000).toISOString();
  insights.setItem({ turnId: 't', itemId: 'a', phase: 'started', kind: 'shell', receivedAt: since, receivedTick: 100 });
  assert.equal(insights.block({ runtimeV2: true }).tools.active.since, since);
  insights.setItem({ turnId: 't', itemId: 'a', phase: 'completed', kind: 'shell', status: 'completed', receivedTick: 145 });
  assert.equal(insights.block({ runtimeV2: true }).tools.total_ms.value, 45);
  assert.equal(insights.block({ runtimeV2: true }).tools.total_ms.quality, 'estimated');
});

test('output throughput is one completed turn_wall sample from the same turn and is gated by the Hub switch', t => {
  let now = 1000;
  t.mock.method(performance, 'now', () => now);
  const insights = new RouteInsights();
  usage(insights, counters(1000, 100)); // previously observed thread total, the turn baseline
  insights.startTurn();
  usage(insights, counters(2000, 1300)); // this turn: 1200 output tokens
  now = 5000;
  insights.endTurn();
  assert.equal(insights.block().output_throughput, undefined, 'the block was sent without the Hub switch');
  const sample = insights.block({ outputThroughput: true }).output_throughput;
  assert.equal(sample.timing_basis, 'turn_wall');
  assert.equal(sample.scope, 'turn');
  assert.equal(sample.token_basis, 'model_output_total');
  assert.equal(sample.output_tokens.value, 1200);
  assert.equal(sample.output_tokens.source, 'codex.thread_token_usage.total_delta');
  assert.ok(sample.elapsed_ms.value > 0);
  assert.equal(sample.elapsed_ms.quality, 'reported');
  assert.equal(sample.elapsed_ms.source, 'receiver.turn_wall');
  assert.equal(sample.sample_id, insights.block({ outputThroughput: true }).output_throughput.sample_id,
    'the same completed sample must keep its opaque id');
  insights.startTurn();
  assert.equal(insights.block({ outputThroughput: true }).output_throughput, undefined,
    'a new turn must not keep the previous sample as current');
});

test('Claude-shaped api_elapsed uses the SDK result duration and main-loop output, never the turn clock', () => {
  const insights = new RouteInsights({ source: 'claude', throughputTokenBasis: 'main_loop_output', throughputTiming: 'api_elapsed' });
  usage(insights, counters(1000, 100));
  insights.startTurn();
  insights.beginNativeTurn({ turnId: 'native-turn' });
  insights.setUsage({ turnId: 'native-turn', durationApiMs: 4000, resultOutputTokens: 1200,
    tokenUsage: { total: counters(2000, 1300), last: counters(1, 1) } });
  insights.endTurn();
  const sample = insights.block({ outputThroughput: true }).output_throughput;
  assert.equal(sample.timing_basis, 'api_elapsed');
  assert.equal(sample.scope, 'turn');
  assert.equal(sample.token_basis, 'main_loop_output');
  assert.equal(sample.output_tokens.value, 1200);
  assert.equal(sample.output_tokens.source, 'claude.sdk.result.usage.output_tokens');
  assert.equal(sample.elapsed_ms.value, 4000);
  assert.equal(sample.elapsed_ms.source, 'claude.sdk.result.duration_api_ms');

  insights.startTurn();
  insights.setUsage({ turnId: 'native-turn', resultOutputTokens: 1200,
    tokenUsage: { total: counters(2100, 1400), last: counters(1, 1) } });
  insights.endTurn();
  assert.equal(insights.block({ outputThroughput: true }).output_throughput, undefined,
    'api_elapsed was claimed without a reported API duration');
});

test('a late or foreign usage event cannot change a completed api_elapsed sample', t => {
  let now = 1000;
  t.mock.method(performance, 'now', () => now);
  const insights = new RouteInsights({ source: 'claude', throughputTokenBasis: 'main_loop_output', throughputTiming: 'api_elapsed' });
  usage(insights, counters(1000, 100));
  insights.startTurn();
  insights.beginNativeTurn({ turnId: 'current' });
  insights.setUsage({ turnId: 'current', durationApiMs: 4000, resultOutputTokens: 1200,
    tokenUsage: { total: counters(2000, 1300), last: counters(1, 1) } });
  now = 5000;
  insights.endTurn();
  const before = insights.block({ outputThroughput: true }).output_throughput;
  assert.equal(before.output_tokens.value, 1200);
  assert.equal(before.elapsed_ms.value, 4000);

  insights.setUsage({ turnId: 'current', durationApiMs: 9999, resultOutputTokens: 100,
    tokenUsage: { total: counters(2000, 1300), last: counters(1, 1) } });
  assert.deepEqual(insights.block({ outputThroughput: true }).output_throughput, before,
    'a late event changed the completed sample');

  insights.startTurn();
  insights.beginNativeTurn({ turnId: 'next' });
  insights.setUsage({ turnId: 'old', durationApiMs: 9999, resultOutputTokens: 100,
    tokenUsage: { total: counters(3000, 1400), last: counters(1, 1) } });
  assert.equal(insights.block({ outputThroughput: true }).output_throughput, undefined,
    'a foreign event created a sample for the new turn');
});

test('api_elapsed is not published from a partial or zero SDK pair', t => {
  let now = 1000;
  t.mock.method(performance, 'now', () => now);
  const insights = new RouteInsights({ source: 'claude', throughputTokenBasis: 'main_loop_output', throughputTiming: 'api_elapsed' });
  usage(insights, counters(1000, 100));
  insights.startTurn();
  insights.beginNativeTurn({ turnId: 't1' });
  insights.setUsage({ turnId: 't1', durationApiMs: 4000,
    tokenUsage: { total: counters(2000, 1300), last: counters(1, 1) } });
  now = 5000;
  insights.endTurn();
  assert.equal(insights.block({ outputThroughput: true }).output_throughput, undefined,
    'a duration without its token pair produced a sample');

  insights.startTurn();
  insights.beginNativeTurn({ turnId: 't2' });
  insights.setUsage({ turnId: 't2', durationApiMs: 0, resultOutputTokens: 1200,
    tokenUsage: { total: counters(2100, 1400), last: counters(1, 1) } });
  now = 6000;
  insights.endTurn();
  assert.equal(insights.block({ outputThroughput: true }).output_throughput, undefined,
    'a zero API duration produced a sample');
});

test('throughputTiming unsupported publishes no sample', () => {
  const insights = new RouteInsights({ throughputTiming: 'unsupported' });
  usage(insights, counters(1000, 100));
  insights.startTurn();
  usage(insights, counters(2000, 1300));
  insights.endTurn();
  assert.equal(insights.block({ outputThroughput: true }).output_throughput, undefined);
});

test('turn_wall with result tokens uses the native per-turn output over the whole-turn clock', t => {
  let now = 1000;
  t.mock.method(performance, 'now', () => now);
  const insights = new RouteInsights({ source: 'claude', throughputTokenBasis: 'main_loop_output',
    throughputTiming: 'turn_wall', throughputTurnTokens: 'result' });
  usage(insights, counters(1000, 100));
  insights.startTurn();
  insights.beginNativeTurn({ turnId: 'current' });
  // The cumulative delta (5000) includes usage this turn does not own; the result count is used.
  insights.setUsage({ turnId: 'current', durationApiMs: 3000, resultOutputTokens: 1200, turnOutputTokens: 1200,
    tokenUsage: { total: counters(2000, 5100), last: counters(1, 1) } });
  insights.setItem({ turnId: 'current', itemId: 'tool', phase: 'started', kind: 'command' });
  now = 3000;
  insights.setItem({ turnId: 'current', itemId: 'tool', phase: 'completed', kind: 'command', status: 'completed' });
  assert.equal(insights.block({ outputThroughput: true, outputThroughputCheckpoints: true }).output_throughput, undefined,
    'a totals-delta checkpoint was published for a result numerator');
  now = 5000;
  insights.endTurn();
  const sample = insights.block({ outputThroughput: true }).output_throughput;
  assert.equal(sample.timing_basis, 'turn_wall');
  assert.equal(sample.scope, 'turn');
  assert.equal(sample.token_basis, 'main_loop_output');
  assert.deepEqual(sample.output_tokens, { value: 1200, quality: 'reported', source: 'claude.sdk.result.usage.output_tokens' });
  assert.deepEqual(sample.elapsed_ms, { value: 4000, quality: 'reported', source: 'receiver.turn_wall' });

  insights.setUsage({ turnId: 'current', turnOutputTokens: 9, tokenUsage: { total: counters(2000, 5100), last: counters(1, 1) } });
  assert.deepEqual(insights.block({ outputThroughput: true }).output_throughput, sample, 'a late event changed the completed sample');

  insights.startTurn();
  insights.beginNativeTurn({ turnId: 'next' });
  insights.setUsage({ turnId: 'old', turnOutputTokens: 50, tokenUsage: { total: counters(3000, 5200), last: counters(1, 1) } });
  now = 6000;
  insights.endTurn();
  assert.equal(insights.block({ outputThroughput: true }).output_throughput, undefined,
    'a foreign event or a missing result count produced a sample');

  insights.startTurn();
  insights.beginNativeTurn({ turnId: 'third' });
  insights.setUsage({ turnId: 'third', turnOutputTokens: 300, tokenUsage: { total: counters(3100, 5500), last: counters(1, 1) } });
  insights.setUsage({ turnId: 'third', turnOutputTokens: null, tokenUsage: { total: counters(3200, 5600), last: counters(1, 1) } });
  now = 7000;
  insights.endTurn();
  assert.equal(insights.block({ outputThroughput: true }).output_throughput, undefined,
    'an unknown result count still produced a sample');

  insights.startTurn();
  insights.beginNativeTurn({ turnId: 'zero' });
  insights.setUsage({ turnId: 'zero', turnOutputTokens: 0, tokenUsage: { total: counters(3200, 5600), last: counters(1, 1) } });
  now = 8000;
  insights.endTurn();
  assert.equal(insights.block({ outputThroughput: true }).output_throughput.output_tokens.value, 0, 'a real zero is a sample');
});
