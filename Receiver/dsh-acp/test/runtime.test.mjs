import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  CACHE_BREAKDOWN_SOURCE, CACHE_CONTEXT_SOURCE, CACHE_SESSION_SOURCE, CACHE_TURN_SOURCE,
  contextBasis, parseConfigOptions, RouteRuntime, runtimeBlock, toolsBlock, ThoughtBuffer, THOUGHT_CHUNK_LIMIT, THOUGHT_LIMIT_BYTES, truncateUtf8, turnOutcome,
} from '../src/runtime.mjs';

const modelValue = JSON.stringify(['deepseek', 'deepseek-v4']);
const configOptions = (effort = '') => [
  {
    id: 'model', category: 'model', type: 'select', currentValue: modelValue,
    options: [{ group: 'deepseek', name: 'DeepSeek', options: [{ value: modelValue, name: 'DeepSeek V4' }] }],
  },
  {
    id: 'reasoning_effort', category: 'thought_level', type: 'select', currentValue: effort,
    options: [{ value: '', name: 'Provider default' }, { value: 'high', name: 'High' }],
  },
];

test('config options give the configured model and reasoning effort', () => {
  const parsed = parseConfigOptions(configOptions('high'));
  assert.deepEqual(parsed.model, { provider: 'deepseek', id: 'deepseek-v4', displayName: 'DeepSeek V4' });
  assert.deepEqual(parsed.reasoning, { effortRaw: 'high' });
  // The empty value is DSH's "provider default": the schema needs a non-empty effort_raw,
  // so it goes out under DSH's own name for it.
  assert.deepEqual(parseConfigOptions(configOptions('')).reasoning, { effortRaw: 'Provider default' });
});

test('a provider default without a name is unknown, never an empty effort_raw', () => {
  const unnamed = configOptions('');
  unnamed[1] = { ...unnamed[1], options: [{ value: 'high', name: 'High' }] };
  const runtime = new RouteRuntime();
  runtime.applyConfigOptions(unnamed);
  assert.deepEqual(runtimeBlock(runtime).reasoning, { effort_raw: null, basis: 'unknown', source: null });
});

test('a model without a reasoning option reports reasoning as unsupported', () => {
  const runtime = new RouteRuntime();
  runtime.applyConfigOptions([configOptions()[0]]);
  const block = runtimeBlock(runtime);
  assert.deepEqual(block.reasoning, { effort_raw: null, basis: 'unsupported', source: 'acp.config_options' });
  assert.equal(block.model.basis, 'configured');
});

test('the latest usage and config update overwrite earlier ones', () => {
  const runtime = new RouteRuntime();
  runtime.applyConfigOptions(configOptions(''));
  runtime.applyUsage({ used: 1000, size: 128000 });
  runtime.applyUsage({ used: 1500, size: 128000 });
  runtime.applyConfigOptions(configOptions('high'));
  const block = runtimeBlock(runtime);
  assert.deepEqual(block.context.used_tokens, { value: 1500, quality: 'estimated', source: 'acp.usage_update' });
  assert.deepEqual(block.context.window_tokens, { value: 128000, quality: 'reported', source: 'acp.usage_update' });
  // Estimated usage is never an exact window: the Hub answers that with 422.
  assert.equal(block.context.basis, 'estimated_window');
  assert.equal(block.reasoning.effort_raw, 'high');
  assert.equal(block.reasoning.basis, 'configured');
});

test('token usage is unsupported, never zero, and the turn is response time', () => {
  const runtime = new RouteRuntime();
  const started = new Date('2026-10-24T01:00:00.000Z');
  const ended = new Date('2026-10-24T01:00:12.345Z');
  runtime.recordTurn(started, ended, 12345.4);
  const block = runtimeBlock(runtime);
  assert.equal(block.usage.coverage, 'unsupported');
  for (const key of ['input_tokens', 'output_tokens', 'cached_input_tokens', 'reasoning_output_tokens']) {
    assert.deepEqual(block.usage[key], { value: null, quality: 'unsupported', source: null });
  }
  assert.deepEqual(block.turn, { started_at: started.toISOString(), ended_at: ended.toISOString(), duration_ms: 12345 });
  assert.equal(block.model.basis, 'unknown');
  assert.equal(block.context.used_tokens.quality, 'unknown');
  assert.equal(block.context.used_tokens.value, null);
});

test('with the token Phase 1 switch on, an unattributed turn omits usage instead of claiming unsupported', () => {
  const runtime = new RouteRuntime();
  runtime.recordTurn(new Date('2026-10-24T01:00:00.000Z'), new Date('2026-10-24T01:00:01.000Z'), 1000);
  const block = runtimeBlock(runtime, { sessionUsage: true });
  assert.equal(Object.hasOwn(block, 'usage'), false, 'a missing key means "not provided this time"');
  // An older Hub cannot tell that apart from "never provided", so it keeps the statement.
  assert.equal(runtimeBlock(runtime, { sessionUsage: false }).usage.coverage, 'unsupported');
  runtime.applyTurnUsage({ input: 600, output: 15, cached: 500 });
  assert.equal(runtimeBlock(runtime, { sessionUsage: true }).usage.coverage, 'self');
});

test('nothing collected means no runtime block', () => {
  assert.equal(runtimeBlock(new RouteRuntime()), null);
  assert.equal(runtimeBlock(undefined), null);
});

test('thought text is joined in order and cut at the byte limit on a character boundary', () => {
  const buffer = new ThoughtBuffer();
  buffer.append('甲乙');
  buffer.append('');
  buffer.append('丙');
  assert.deepEqual(buffer.take(), { text: '甲乙丙', chunk_count: 2, truncated: false });

  // Each of these characters is 3 bytes; a 7-byte cut keeps two whole ones.
  assert.deepEqual(truncateUtf8('甲乙丙', 7), { text: '甲乙', truncated: true });

  const big = new ThoughtBuffer();
  big.append('x'.repeat(THOUGHT_LIMIT_BYTES));
  big.append('y'.repeat(10));
  big.append('z');
  const taken = big.take();
  assert.equal(Buffer.byteLength(taken.text), THOUGHT_LIMIT_BYTES);
  assert.equal(taken.truncated, true);
  assert.equal(taken.chunk_count, 3);
});

test('context basis is exact only for native used and window values', () => {
  assert.equal(contextBasis('reported', 'reported'), 'exact_window');
  assert.equal(contextBasis('estimated', 'reported'), 'estimated_window');
  assert.equal(contextBasis('reported', 'estimated'), 'estimated_window');
  assert.equal(contextBasis('unknown', 'reported'), 'unknown');
  assert.equal(contextBasis('unknown', 'unknown'), 'unknown');
  const windowOnly = new RouteRuntime();
  windowOnly.applyUsage({ size: 128000 });
  assert.equal(runtimeBlock(windowOnly).context.basis, 'unknown');
  const turnOnly = new RouteRuntime();
  turnOnly.recordTurn(new Date(), new Date(), 1);
  assert.equal(runtimeBlock(turnOnly).context.basis, 'unknown');
});

test('thought text drops what the Hub would refuse and keeps line breaks and tabs', () => {
  const buffer = new ThoughtBuffer();
  buffer.append('a\u0000b\u001bc\u0085d');
  buffer.append('\n\t\r e\ud800f');
  const taken = buffer.take();
  assert.equal(taken.text, 'abcd\n\t\r e\ufffdf');
  assert.equal(taken.truncated, false);

  const controlsOnly = new ThoughtBuffer();
  controlsOnly.append('\u0001\u0002');
  assert.equal(controlsOnly.take().text, '');

  const many = new ThoughtBuffer();
  for (let index = 0; index < THOUGHT_CHUNK_LIMIT + 5; index += 1) many.append('x');
  assert.equal(many.take().chunk_count, THOUGHT_CHUNK_LIMIT);
});

test('session_usage only goes out when the caller enables it and the cache gave totals', () => {
  const runtime = new RouteRuntime();
  runtime.recordTurn(new Date('2026-10-24T01:00:00.000Z'), new Date('2026-10-24T01:00:01.000Z'), 1000);
  runtime.applySessionUsage({ input: 1005, output: 20, cached: 900 });
  const block = runtimeBlock(runtime, { sessionUsage: true });
  assert.deepEqual(block.session_usage, {
    coverage: 'self',
    input_tokens: { value: 1005, quality: 'reported', source: CACHE_SESSION_SOURCE },
    output_tokens: { value: 20, quality: 'reported', source: CACHE_SESSION_SOURCE },
    cached_input_tokens: { value: 900, quality: 'reported', source: CACHE_SESSION_SOURCE },
    reasoning_output_tokens: { value: null, quality: 'unknown', source: null },
  });
  assert.equal(runtimeBlock(runtime).session_usage, undefined, 'an older Hub must not see the new field');
  assert.equal(runtimeBlock(new RouteRuntime(), { sessionUsage: true })?.session_usage, undefined);
});

test('a settled turn reports its own counters instead of unsupported', () => {
  const runtime = new RouteRuntime();
  runtime.applyTurnUsage({ input: 600, output: 15, cached: 500 });
  const block = runtimeBlock(runtime);
  assert.equal(block.usage.coverage, 'self');
  assert.deepEqual(block.usage.input_tokens, { value: 600, quality: 'reported', source: CACHE_TURN_SOURCE });
  assert.deepEqual(block.usage.cached_input_tokens, { value: 500, quality: 'reported', source: CACHE_TURN_SOURCE });
  assert.deepEqual(block.usage.reasoning_output_tokens, { value: null, quality: 'unknown', source: null });
  runtime.clearTurnUsage();
  assert.equal(runtimeBlock(runtime).usage.coverage, 'unsupported', 'an unattributable turn must not keep the previous numbers');
});

test('provider pressure makes the context exact; projected tokens stay estimated', () => {
  const exact = new RouteRuntime();
  exact.applyPressure({ pressureTokens: 1234, projectedTokens: 4321, window: 1000000 });
  const exactBlock = runtimeBlock(exact);
  assert.deepEqual(exactBlock.context.used_tokens, { value: 1234, quality: 'reported', source: CACHE_CONTEXT_SOURCE });
  assert.deepEqual(exactBlock.context.window_tokens, { value: 1000000, quality: 'reported', source: CACHE_CONTEXT_SOURCE });
  assert.equal(exactBlock.context.basis, 'exact_window');

  const projected = new RouteRuntime();
  projected.applyPressure({ pressureTokens: null, projectedTokens: 4321, window: 1000000 });
  const projectedBlock = runtimeBlock(projected);
  assert.equal(projectedBlock.context.used_tokens.quality, 'estimated');
  assert.equal(projectedBlock.context.basis, 'estimated_window');

  // A later ACP usage_update is the newer observation and wins.
  exact.applyUsage({ used: 500, size: 1000000 });
  assert.deepEqual(runtimeBlock(exact).context.used_tokens, { value: 500, quality: 'estimated', source: 'acp.usage_update' });
});

test('a new native session resets totals, last turn and occupancy but keeps the configured model', () => {
  const runtime = new RouteRuntime();
  runtime.applyConfigOptions(configOptions('high'));
  runtime.applySessionUsage({ input: 10, output: 2, cached: 8 });
  runtime.applyTurnUsage({ input: 1, output: 1, cached: 0 });
  runtime.applyUsage({ used: 900, size: 128000 });
  runtime.applyContextBreakdown({ system: 1, tools: 2, messages: 3 });
  runtime.recordTurn(new Date(), new Date(), 10);
  runtime.resetSession();
  const block = runtimeBlock(runtime, { sessionUsage: true, runtimeV2: true });
  assert.equal(block.session_usage, undefined);
  assert.equal(block.usage, undefined, 'the new Hub gets no usage key for an unattributed turn');
  assert.equal(block.turn, null);
  assert.equal(block.context.breakdown, undefined, 'the previous session composition does not carry over');
  assert.equal(block.context.used_tokens.value, null);
  assert.equal(block.context.used_tokens.quality, 'unknown');
  assert.equal(block.context.basis, 'unknown');
  assert.equal(block.model.id, 'deepseek-v4');
  assert.equal(block.reasoning.effort_raw, 'high');
});

test('stop reasons map to the Hub turn outcomes, and anything else is unknown', () => {
  assert.equal(turnOutcome('end_turn'), 'completed');
  assert.equal(turnOutcome('max_tokens'), 'max_tokens');
  assert.equal(turnOutcome('cancelled'), 'cancelled');
  assert.equal(turnOutcome('refusal'), 'blocked');
  assert.equal(turnOutcome('something_new'), 'unknown');
  assert.equal(turnOutcome(undefined), 'unknown');
});

test('turn.outcome only goes out under the v2 switch', () => {
  const runtime = new RouteRuntime();
  runtime.recordTurn(new Date('2026-10-24T01:00:00.000Z'), new Date('2026-10-24T01:00:01.000Z'), 1000, turnOutcome('max_tokens'));
  assert.deepEqual(runtimeBlock(runtime, { runtimeV2: true }).turn.outcome, 'max_tokens');
  assert.equal(Object.hasOwn(runtimeBlock(runtime).turn, 'outcome'), false, 'an older Hub must not see the new field');
  // A prompt that threw or timed out is reported as a finished turn with outcome error.
  runtime.recordTurn(new Date('2026-10-24T01:00:02.000Z'), new Date('2026-10-24T01:00:03.000Z'), 1000, 'error');
  assert.equal(runtimeBlock(runtime, { runtimeV2: true }).turn.outcome, 'error');
});

test('context.breakdown is three estimated counters under the v2 switch', () => {
  const runtime = new RouteRuntime();
  runtime.applyContextBreakdown({ system: 687, tools: 8922, messages: 5701 });
  const block = runtimeBlock(runtime, { runtimeV2: true });
  assert.deepEqual(block.context.breakdown, {
    system_tokens: { value: 687, quality: 'estimated', source: CACHE_BREAKDOWN_SOURCE },
    tools_tokens: { value: 8922, quality: 'estimated', source: CACHE_BREAKDOWN_SOURCE },
    message_tokens: { value: 5701, quality: 'estimated', source: CACHE_BREAKDOWN_SOURCE },
  });
  assert.deepEqual(Object.keys(block.context.breakdown).sort(), ['message_tokens', 'system_tokens', 'tools_tokens']);
  // Omitted, not null, when the cache did not give it; and never shown to an older Hub.
  assert.equal(Object.hasOwn(runtimeBlock(runtime).context, 'breakdown'), false);
  const without = new RouteRuntime();
  without.applyUsage({ used: 100, size: 1000 });
  assert.equal(Object.hasOwn(runtimeBlock(without, { runtimeV2: true }).context, 'breakdown'), false);
});

test('the tools block carries counters, active and last and nothing else', () => {
  const since = new Date('2026-10-24T01:00:05.000Z');
  const block = toolsBlock({
    calls: 3,
    failed: 1,
    totalMs: 1200,
    active: { kind: 'shell', since },
    last: { kind: 'file_read', status: 'completed', durationMs: 800 },
  });
  assert.deepEqual(block, {
    calls: { value: 3, quality: 'reported', source: 'acp.tool_call' },
    failed: { value: 1, quality: 'reported', source: 'acp.tool_call' },
    total_ms: { value: 1200, quality: 'estimated', source: 'receiver.tool_timing' },
    active: { kind: 'shell', since: since.toISOString() },
    last: { kind: 'file_read', status: 'completed', duration_ms: 800 },
  });
  assert.deepEqual(Object.keys(block).sort(), ['active', 'calls', 'failed', 'last', 'total_ms']);
  // "Nothing running" and "no tool this turn" are real nulls, and an unknown duration is
  // null rather than a made-up 0.
  assert.deepEqual(toolsBlock({ calls: 0, failed: 0, totalMs: 0, active: null, last: null }), {
    calls: { value: 0, quality: 'reported', source: 'acp.tool_call' },
    failed: { value: 0, quality: 'reported', source: 'acp.tool_call' },
    total_ms: { value: 0, quality: 'estimated', source: 'receiver.tool_timing' },
    active: null,
    last: null,
  });
  assert.equal(toolsBlock({ calls: 1, failed: 0, totalMs: 0, active: null, last: { kind: 'unknown', status: 'unknown', durationMs: null } }).last.duration_ms, null);
});

test('the tools block is only attached under the v2 switch', () => {
  const runtime = new RouteRuntime();
  runtime.recordTurn(new Date('2026-10-24T01:00:00.000Z'), new Date('2026-10-24T01:00:01.000Z'), 1000, 'completed');
  const tools = { calls: 1, failed: 0, totalMs: 10, active: null, last: { kind: 'shell', status: 'completed', durationMs: 10 } };
  assert.equal(Object.hasOwn(runtimeBlock(runtime, { tools }), 'tools'), false);
  assert.deepEqual(runtimeBlock(runtime, { runtimeV2: true, tools }).tools.last, { kind: 'shell', status: 'completed', duration_ms: 10 });
  assert.equal(Object.hasOwn(runtimeBlock(runtime, { runtimeV2: true }), 'tools'), false);
});
