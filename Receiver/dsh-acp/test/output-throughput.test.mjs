import { test } from 'node:test';
import assert from 'node:assert/strict';
import { RouteRuntime, runtimeBlock } from '../src/runtime.mjs';
import { DshInsights } from '../src/native/runtime.mjs';

test('DSH output throughput is a completed turn wall from the same turn counters', () => {
  const runtime = new RouteRuntime();
  runtime.applyTurnUsage({ input: 100, output: 1200, cached: 0 });
  runtime.recordTurn(new Date(Date.now() - 4000), new Date(), 4000, 'completed', 'turn-opaque-1');
  assert.equal(runtimeBlock(runtime, {}).output_throughput, undefined, 'the block was sent without the Hub switch');
  const sample = runtimeBlock(runtime, { outputThroughput: true }).output_throughput;
  assert.equal(sample.sample_id, 'turn-opaque-1');
  assert.equal(sample.timing_basis, 'turn_wall');
  assert.equal(sample.scope, 'turn');
  assert.equal(sample.token_basis, 'main_loop_output');
  assert.deepEqual(sample.output_tokens, { value: 1200, quality: 'reported', source: 'dsh.session_projcache.tokenUsage.turn' });
  assert.deepEqual(sample.elapsed_ms, { value: 4000, quality: 'reported', source: 'receiver.turn_wall' });
});

test('DSH output throughput keeps a real zero, omits a zero denominator and clears with the session', () => {
  const runtime = new RouteRuntime();
  runtime.applyTurnUsage({ input: 100, output: 0, cached: 0 });
  runtime.recordTurn(new Date(Date.now() - 1000), new Date(), 1000, 'completed', 'zero');
  assert.equal(runtimeBlock(runtime, { outputThroughput: true }).output_throughput.output_tokens.value, 0,
    'a real zero output count was hidden');

  runtime.recordTurn(new Date(Date.now() - 0), new Date(), 0, 'completed', 'zero-ms');
  assert.equal(runtimeBlock(runtime, { outputThroughput: true }).output_throughput, undefined,
    'a zero denominator produced a sample');

  runtime.resetSession();
  assert.equal(runtimeBlock(runtime, { outputThroughput: true }).output_throughput, undefined,
    'a new native session kept the previous turn sample');
});


test('a new DSH turn clears the previous sample and an explicit null turn usage stays unknown', t => {
  let now = 1000;
  t.mock.method(performance, 'now', () => now);
  const insights = new DshInsights();
  insights.startTurn();
  insights.beginNativeTurn({ turnId: 'native-first' });
  insights.setUsage({ turnUsage: { input: 100, output: 1200, cached: 0 } });
  now = 2000;
  insights.endTurn({ sampleId: 'first' });
  assert.equal(insights.block({ outputThroughput: true }).output_throughput.output_tokens.value, 1200);
  assert.equal(insights.usageLedgerSample().nativeTurnId, 'native-first');

  insights.startTurn();
  assert.equal(insights.usageLedgerSample().nativeTurnId, null);
  assert.equal(insights.block({ outputThroughput: true }).output_throughput, undefined,
    'the previous turn sample leaked into the new turn');

  insights.setUsage({ turnUsage: null });
  now = 3000;
  insights.endTurn({ sampleId: 'second' });
  assert.equal(insights.block({ outputThroughput: true }).output_throughput, undefined,
    'an explicit null turn usage did not clear the old counters');
});

test('DSH keeps valid live samples until new output and clears them at turn or session boundaries', t => {
  let now = 1000;
  t.mock.method(performance, 'now', () => now);
  const insights = new DshInsights();
  const speed = () => insights.block({ outputThroughput: true, outputThroughputCall: true,
    outputThroughputCheckpoints: true }).output_throughput;
  const callSample = {
    sample_id: 'decode-1', timing_basis: 'decode', scope: 'call', token_basis: 'main_loop_output',
    output_tokens: { value: 60, quality: 'reported', source: 'dsh.session_stats.decode_tokens' },
    elapsed_ms: { value: 500, quality: 'reported', source: 'dsh.session_stats.decode_ms' },
  };
  insights.startTurn();
  now = 2000;
  insights.setUsage({ callSample, liveOutput: 60 });
  now = 3000;
  insights.setUsage({ callSample: null, liveOutput: 60 });
  assert.deepEqual(speed(), callSample);
  insights.setUsage({ callSample: null, liveOutput: 120 });
  const checkpoint = speed();
  assert.equal(checkpoint.timing_basis, 'turn_elapsed');
  assert.equal(checkpoint.elapsed_ms.value, 2000);
  now = 4000;
  for (const liveOutput of [120, null, 90]) {
    insights.setUsage({ callSample: null, liveOutput });
    assert.deepEqual(speed(), checkpoint);
  }
  assert.equal(insights.usageLedgerSample().outputThroughput, null);
  insights.endTurn();
  assert.equal(speed(), undefined);
  insights.startTurn();
  now = 5000;
  insights.setUsage({ callSample, liveOutput: 60 });
  insights.startTurn();
  assert.equal(speed(), undefined);
  now = 6000;
  insights.setUsage({ callSample, liveOutput: 60 });
  insights.resetSession();
  assert.equal(speed(), undefined);
});

test('one model call publishes a scope=call decode sample and is replaced by the next call or the turn wall', () => {
  const runtime = new RouteRuntime();
  const first = {
    sample_id: 'call-opaque-1', timing_basis: 'decode', scope: 'call', token_basis: 'main_loop_output',
    output_tokens: { value: 120, quality: 'reported', source: 'dsh.session_stats.decode_tokens' },
    elapsed_ms: { value: 600, quality: 'reported', source: 'dsh.session_stats.decode_ms' },
  };
  runtime.applyCallThroughput(first);
  assert.equal(runtimeBlock(runtime, { outputThroughput: true }).output_throughput, undefined,
    'a call sample was sent without the call-scope switch');
  assert.equal(runtimeBlock(runtime, { outputThroughput: true, outputThroughputCall: true }).output_throughput.sample_id,
    'call-opaque-1');

  const second = { ...first, sample_id: 'call-opaque-2', output_tokens: { ...first.output_tokens, value: 80 } };
  runtime.applyCallThroughput(second);
  assert.equal(runtimeBlock(runtime, { outputThroughput: true, outputThroughputCall: true }).output_throughput.sample_id,
    'call-opaque-2', 'a later model call did not replace the previous call sample');

  runtime.applyTurnUsage({ input: 100, output: 200, cached: 0 });
  runtime.recordTurn(new Date(Date.now() - 4000), new Date(), 4000, 'completed', 'turn-opaque');
  const final = runtimeBlock(runtime, { outputThroughput: true, outputThroughputCall: true }).output_throughput;
  assert.equal(final.timing_basis, 'turn_wall', 'the final turn wall did not replace the call sample');
  assert.equal(final.scope, 'turn');
});

test('sessionStats parse and delta keep the decode pair within one native generation', async () => {
  const { parseProjectionCache, statsDelta } = await import('../src/session-cache.mjs');
  const doc = {
    version: 7,
    record: {
      identity: { formatVersion: 4, createdAt: 123 },
      rows: {
        tokenUsage: { ver: 2, seq: 4, val: { totals: { uncachedInputTokens: 10, outputTokens: 20, cacheReadTokens: 0, cacheWriteTokens: 0 }, last: { turn: 1, step: 1 } } },
        turnBoundary: { ver: 2, seq: 5, val: { lastTurn: 1, openTurnStartSeq: null, lastStepBoundary: { kind: 'end' } } },
        sessionStats: { ver: 1, seq: 6, val: { turns: 1, steps: 2, llmMs: 900, toolMs: 100, ttftMs: 200, ttftSteps: 2, decodeMs: 500, decodeTokens: 120 } },
      },
    },
  };
  const parsed = parseProjectionCache(JSON.stringify(doc));
  assert.deepEqual(parsed.stats, { turns: 1, steps: 2, ttftSteps: 2, decodeTokens: 120, decodeMs: 500 });

  const before = { createdAt: 123, stats: { ttftSteps: 2, decodeTokens: 120, decodeMs: 500 } };
  const after = { createdAt: 123, stats: { ttftSteps: 3, decodeTokens: 200, decodeMs: 900 } };
  assert.deepEqual(statsDelta(before, after), { tokens: 80, ms: 400 });
  assert.equal(statsDelta(before, { ...after, stats: { ...after.stats, ttftSteps: 4 } }), null, 'two calls are not one decode sample');
  assert.equal(statsDelta(before, { ...after, createdAt: 124 }), null, 'a different session generation was mixed');
  assert.equal(statsDelta(before, { ...after, stats: { ...after.stats, decodeTokens: 100 } }), null, 'backwards tokens were accepted');
  assert.equal(statsDelta(before, { ...after, stats: { ...after.stats, decodeMs: 500 } }), null, 'a zero decode span was accepted');

  const foreign = structuredClone(doc);
  foreign.record.rows.sessionStats.ver = 2;
  assert.equal(parseProjectionCache(JSON.stringify(foreign)).stats, null, 'a foreign sessionStats version was trusted');
});
