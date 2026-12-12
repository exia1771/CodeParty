import { test } from 'node:test';
import assert from 'node:assert/strict';
import { RouteInsights } from '../src/insights.mjs';

const options = { outputThroughput: true, outputThroughputCheckpoints: true };
const totals = outputTokens => ({ inputTokens: 1000 + outputTokens, outputTokens,
  cachedInputTokens: 0, reasoningOutputTokens: 0 });
const usage = (insights, output, extra = {}) => insights.setUsage({ turnId: 't',
  tokenUsage: { total: totals(output) }, ...extra });
const item = (insights, itemId, phase, extra = {}) => insights.setItem({ turnId: 't', itemId,
  phase, kind: 'shell', status: phase === 'completed' ? 'completed' : 'running', ...extra });

function setup(t, constructorOptions) {
  let now = 1000;
  t.mock.method(performance, 'now', () => now);
  const insights = new RouteInsights(constructorOptions);
  usage(insights, 100); // previous observed cumulative baseline
  insights.startTurn();
  insights.beginNativeTurn({ turnId: 't' });
  return { insights, tick: value => { now = value; } };
}

test('each changed model usage snapshot publishes a fresh sample before the turn ends', t => {
  const { insights: i, tick } = setup(t);
  tick(2000); usage(i, 300);
  const first = i.block(options).output_throughput;
  assert.equal(i.block(options).turn, null);
  assert.equal(first.timing_basis, 'turn_elapsed');
  assert.equal(first.scope, 'turn');
  assert.equal(first.output_tokens.value, 200);
  assert.equal(first.elapsed_ms.value, 1000);
  assert.equal(first.elapsed_ms.quality, 'estimated');
  assert.equal(i.block({ outputThroughput: true }).output_throughput, undefined);
  assert.equal(i.block({ outputThroughputCheckpoints: true }).output_throughput, undefined);

  item(i, 'a', 'started');
  tick(9000); item(i, 'a', 'completed', { durationMs: 7000 });
  assert.deepEqual(i.block(options).output_throughput, first, 'a command does not refresh model throughput');
  tick(10000); usage(i, 600);
  const second = i.block(options).output_throughput;
  assert.notEqual(second.sample_id, first.sample_id);
  assert.equal(second.output_tokens.value, 500);
  assert.equal(second.elapsed_ms.value, 9000);
  tick(12000); i.endTurn();
  const final = i.block(options).output_throughput;
  assert.equal(final.timing_basis, 'turn_wall');
  assert.equal(final.elapsed_ms.value, 11000);
  assert.equal(final.output_tokens.value, 500);
  assert.notEqual(final.sample_id, second.sample_id);
  i.startTurn();
  assert.equal(i.block(options).output_throughput, undefined);
});

test('duplicate usage retains the sample id, and callers cannot mutate it', t => {
  const { insights: i, tick } = setup(t);
  tick(2000); usage(i, 300);
  const first = i.block(options).output_throughput;
  first.output_tokens.value = 999;
  tick(5000); usage(i, 300);
  assert.equal(i.block(options).output_throughput.sample_id, first.sample_id);
  assert.equal(i.block(options).output_throughput.output_tokens.value, 200);
  assert.equal(i.block(options).output_throughput.elapsed_ms.value, 1000);
});

test('tool gaps and foreign turns cannot erase or replace a model checkpoint', t => {
  const { insights: i, tick } = setup(t);
  tick(3000); usage(i, 300);
  const first = i.block(options).output_throughput;
  item(i, 'missing', 'completed');
  usage(i, 999, { turnId: 'other' });
  assert.deepEqual(i.block(options).output_throughput, first);
  i.invalidateMetrics({ turnId: 't' });
  assert.deepEqual(i.block(options).output_throughput, first);
  tick(4000); usage(i, 400);
  assert.equal(i.block(options).output_throughput.output_tokens.value, 300);
});

test('missing baseline, malformed timestamps and zero elapsed cannot manufacture checkpoints', t => {
  const { insights: i, tick } = setup(t);
  usage(i, 200);
  assert.equal(i.block(options).output_throughput, undefined);
  tick(4000); usage(i, 300, { receivedTick: 5000 });
  assert.equal(i.block(options).output_throughput, undefined);
  const fresh = new RouteInsights({ freshSession: true });
  fresh.startTurn(); fresh.beginNativeTurn({ turnId: 't' });
  tick(6000); usage(fresh, 100);
  assert.equal(fresh.block(options).output_throughput, undefined);
});

test('a confirmed empty native thread can estimate its first turn without changing the ledger', t => {
  let now = 100;
  t.mock.method(performance, 'now', () => now);
  const i = new RouteInsights({ freshSession: true });
  i.startTurn();
  i.beginNativeTurn({ turnId: 't' });
  now += 250;
  usage(i, 25, { fromSessionStart: true });
  const block = i.block({ ...options, sessionUsage: true });
  assert.equal(block.output_throughput.output_tokens.value, 25);
  assert.equal(block.output_throughput.elapsed_ms.value, 250);
  assert.equal(block.output_throughput.elapsed_ms.quality, 'estimated');
  assert.equal(block.session_usage.output_tokens.value, 25);
  assert.equal(block.usage, undefined);
  assert.equal(i.usageLedgerSample().counters.output, 25);
});

test('a genuine zero is sampled using the usage arrival time', t => {
  const { insights: i, tick } = setup(t);
  tick(2000);
  i.setUsage({ turnId: 't', tokenUsage: { total: { ...totals(100), inputTokens: 5000 } }, receivedTick: 1500 });
  assert.equal(i.block(options).output_throughput.output_tokens.value, 0);
  assert.equal(i.block(options).output_throughput.elapsed_ms.value, 500);
});

test('unsupported and SDK API timings do not publish turn-elapsed checkpoints', t => {
  for (const throughputTiming of ['unsupported', 'api_elapsed']) {
    const { insights: i, tick } = setup(t, { throughputTiming });
    tick(2000); usage(i, 300);
    assert.equal(i.block(options).output_throughput, undefined);
  }
});
