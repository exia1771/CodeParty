// Per-route runtime facts collected from ACP updates, and the `runtime` block of the
// receiver report built from them (Hub acp-participation §15.1, validated against
// runtime-report.schema.json). Unknown stays null, never 0; token usage is not carried
// by ACP, so it is reported as unsupported instead of being estimated.
const MODEL_CONFIG_ID = 'model';
const REASONING_CONFIG_ID = 'reasoning_effort';
const CONFIG_SOURCE = 'acp.config_options';
const USAGE_SOURCE = 'acp.usage_update';
// Phase 2 tools: counts come straight from ACP tool_call frames, timing is measured by
// the receiver, so the total is an estimate rather than a native number.
const TOOL_CALL_SOURCE = 'acp.tool_call';
const TOOL_TIMING_SOURCE = 'receiver.tool_timing';
// Source tags for values read out of DSH's own projection cache. Stable names, no paths.
export const CACHE_SESSION_SOURCE = 'dsh.session_projcache.tokenUsage.totals';
export const CACHE_TURN_SOURCE = 'dsh.session_projcache.tokenUsage.turn';
export const CACHE_CONTEXT_SOURCE = 'dsh.session_projcache.contextPressure';
export const CACHE_BREAKDOWN_SOURCE = 'dsh.session_projcache.contextBreakdown';

/** ACP `stopReason` → the Hub's coarse `turn.outcome`; anything else is unknown. */
const TURN_OUTCOMES = new Map([
  ['end_turn', 'completed'],
  ['max_tokens', 'max_tokens'],
  ['cancelled', 'cancelled'],
  ['refusal', 'blocked'],
]);
export function turnOutcome(stopReason) {
  return TURN_OUTCOMES.get(stopReason) ?? 'unknown';
}

/** Hub caps for one turn's thoughts (acp-participation §15.2): 64 KiB of UTF-8, 100000 chunks. */
export const THOUGHT_LIMIT_BYTES = 64 * 1024;
export const THOUGHT_CHUNK_LIMIT = 100000;
// What the Hub's char.IsControl check rejects, minus the line breaks and tab it allows.
const DISALLOWED_CONTROLS = /[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F-\u009F]/g;

function findOptionName(options, value) {
  for (const option of options ?? []) {
    if (Array.isArray(option?.options)) {
      const nested = findOptionName(option.options, value);
      if (nested !== null) return nested;
    } else if (option?.value === value) {
      return typeof option.name === 'string' && option.name.length > 0 ? option.name : null;
    }
  }
  return null;
}

/**
 * Model and reasoning effort from `configOptions` (session/new, session/resume or
 * config_option_update). DSH encodes the model value as JSON.stringify([provider, model]).
 * An empty reasoning value is DSH's "provider default"; the schema wants a non-empty
 * effort_raw, so that choice is reported by the name DSH gives it, or as unknown.
 * Missing options stay undefined so a partial update does not erase an earlier one.
 */
export function parseConfigOptions(configOptions) {
  const result = {};
  if (!Array.isArray(configOptions)) return result;
  for (const option of configOptions) {
    if (option?.id === MODEL_CONFIG_ID && typeof option.currentValue === 'string') {
      let provider = null;
      let id = null;
      try {
        const parsed = JSON.parse(option.currentValue);
        if (Array.isArray(parsed) && typeof parsed[1] === 'string') {
          provider = typeof parsed[0] === 'string' ? parsed[0] : null;
          id = parsed[1];
        }
      } catch { /* not the DSH encoding */ }
      if (id === null) id = option.currentValue;
      result.model = id ? { provider, id, displayName: findOptionName(option.options, option.currentValue) ?? id } : null;
    }
    if (option?.id === REASONING_CONFIG_ID && typeof option.currentValue === 'string') {
      const effortRaw = option.currentValue || findOptionName(option.options, option.currentValue);
      result.reasoning = { effortRaw: effortRaw || null };
    }
  }
  // DSH only lists a reasoning option when the model supports one.
  if (result.model && result.reasoning === undefined) result.reasoning = null;
  return result;
}

export class RouteRuntime {
  model = undefined;
  reasoning = undefined;
  context = null;
  turn = null;
  // Token counters from the native projection cache: the latest turn and the whole
  // native session. Both are plain { input, output, cached } or null.
  turnUsage = null;
  sessionUsage = null;
  turnCostUsage = null;
  sessionCostUsage = null;
  // One model call's pure decode sample; null between calls and after the turn completes.
  callThroughput = null;
  // Native context composition ({ system, tools, messages }) or null when the cache
  // could not give all three parts. Only sent under the v2 switch.
  contextBreakdown = null;
  observedAt = null;

  #touch() {
    this.observedAt = new Date();
  }

  /** Records that something observable changed without changing a stored value. */
  markObserved() {
    this.#touch();
  }

  applyConfigOptions(configOptions) {
    const parsed = parseConfigOptions(configOptions);
    if (parsed.model !== undefined) this.model = parsed.model;
    if (parsed.reasoning !== undefined) this.reasoning = parsed.reasoning;
    if (parsed.model !== undefined || parsed.reasoning !== undefined) this.#touch();
  }

  applyUsage(update) {
    const used = Number.isInteger(update?.used) && update.used >= 0 ? update.used : null;
    const size = Number.isInteger(update?.size) && update.size >= 1 ? update.size : null;
    if (used === null && size === null) return;
    this.context = { used, size, quality: 'estimated', source: USAGE_SOURCE };
    this.#touch();
  }

  /**
   * Context occupancy from the projection cache. The provider-reported pressure tokens
   * are reported as exact; projected tokens carry later estimated content and stay
   * estimated. Without a usable provider number the ACP estimate stays in place.
   */
  applyPressure(pressure) {
    if (!pressure) return;
    if (pressure.pressureTokens !== null && pressure.pressureTokens !== undefined) {
      this.context = { used: pressure.pressureTokens, size: pressure.window, quality: 'reported', source: CACHE_CONTEXT_SOURCE };
    } else if (pressure.projectedTokens !== null && pressure.projectedTokens !== undefined) {
      this.context = { used: pressure.projectedTokens, size: pressure.window, quality: 'estimated', source: CACHE_CONTEXT_SOURCE };
    } else {
      return;
    }
    this.#touch();
  }

  applyTurnUsage(counters) {
    // `null` is an explicit "this turn's counters could not be attributed"; it must clear
    // the previous turn's numbers, not leave them in place. `undefined` means not reported.
    if (counters === undefined) return;
    this.turnUsage = counters ?? null;
    if (!counters) this.turnCostUsage = null;
    this.#touch();
  }

  applySessionUsage(counters) {
    if (!counters) return;
    this.sessionUsage = counters;
    this.#touch();
  }

  /** The native context composition; a partial or unreadable row is left out as a whole. */
  applyContextBreakdown(breakdown) {
    if (!breakdown) return;
    this.contextBreakdown = breakdown;
    this.#touch();
  }

  /** A turn whose usage could not be attributed must not keep the previous turn's numbers. */
  clearTurnUsage() {
    this.turnCostUsage = null;
    this.callThroughput = null;
    if (this.turnUsage === null) return;
    this.turnUsage = null;
    this.#touch();
  }

  /** One model call's decode sample; cleared when the call or turn is replaced. */
  applyCallThroughput(sample) {
    this.callThroughput = sample ?? null;
    this.#touch();
  }

  /**
   * A new native session starts from zero: its session totals, last turn, context and
   * composition are not the previous session's. Model and reasoning are re-read from
   * configOptions.
   */
  resetSession() {
    this.turnCostUsage = null;
    this.sessionCostUsage = null;
    this.sessionUsage = null;
    this.turnUsage = null;
    this.contextBreakdown = null;
    this.context = null;
    this.turn = null;
    this.callThroughput = null;
  }

  /** A new turn starts with no completed sample and no previous turn's counters. */
  beginTurn() {
    this.turn = null;
    this.turnUsage = null;
    this.turnCostUsage = null;
    this.callThroughput = null;
    this.#touch();
  }

  recordTurn(startedAt, endedAt, durationMs, outcome = 'unknown', sampleId = null) {
    this.turn = { startedAt, endedAt, durationMs: Math.max(0, Math.round(durationMs)), outcome, sampleId };
    this.callThroughput = null;
    this.#touch();
  }

  get empty() {
    return this.observedAt === null;
  }
}

const unsupportedCounter = () => ({ value: null, quality: 'unsupported', source: null });
const unknownCounter = () => ({ value: null, quality: 'unknown', source: null });

/**
 * Native token counters as the Hub's usage shape. Input is the sum of the uncached,
 * cache-read and cache-write buckets; the cache-read part is also the cached input, so
 * it is never added to `input` a second time. Reasoning tokens are not in the
 * projection cache, so they stay unknown rather than 0.
 */
function countersUsage(counters, source) {
  return {
    coverage: 'self',
    input_tokens: { value: counters.input, quality: 'reported', source },
    output_tokens: { value: counters.output, quality: 'reported', source },
    cached_input_tokens: { value: counters.cached, quality: 'reported', source },
    reasoning_output_tokens: unknownCounter(),
  };
}

const unsupportedUsage = () => ({
  coverage: 'unsupported',
  input_tokens: unsupportedCounter(),
  output_tokens: unsupportedCounter(),
  cached_input_tokens: unsupportedCounter(),
  reasoning_output_tokens: unsupportedCounter(),
});

/**
 * The Hub rejects the whole report (422 on runtime.context.basis) when exact_window is
 * claimed for anything but native used and window values: estimated usage is an
 * estimated window, and a missing or partial pair is unknown.
 */
export function contextBasis(usedQuality, windowQuality) {
  if (usedQuality === 'reported' && windowQuality === 'reported') return 'exact_window';
  if ([usedQuality, windowQuality].includes('estimated')) return 'estimated_window';
  return 'unknown';
}

/**
 * The `tools` block from one turn's activity (Phase 2). Counts are native ACP facts;
 * the total duration is the receiver's own measurement, so it stays `estimated`. Only
 * coarse kind / status / timing leave this process: no tool name, title, parameters,
 * command or result is ever part of the shape.
 */
export function toolsBlock(tools) {
  if (!tools) return null;
  return {
    calls: { value: tools.calls, quality: 'reported', source: TOOL_CALL_SOURCE },
    failed: { value: tools.failed, quality: 'reported', source: TOOL_CALL_SOURCE },
    total_ms: { value: tools.totalMs, quality: 'estimated', source: TOOL_TIMING_SOURCE },
    active: tools.active ? { kind: tools.active.kind, since: tools.active.since.toISOString() } : null,
    last: tools.last
      ? { kind: tools.last.kind, status: tools.last.status, duration_ms: tools.last.durationMs }
      : null,
  };
}

/**
 * The `runtime` block for one route (Hub RuntimeInsights Q1 (A), and the Phase 1
 * session_usage extension). Field shapes follow `runtime-report.schema.json`; `turn` is
 * the wall-clock response time of the last turn, not thinking time.
 *
 * `session_usage` is only included when the caller passes `sessionUsage` (the Hub's
 * `entries.receiver_session_usage` switch is on) and the native cache gave totals.
 *
 * The `usage` key is optional in the Hub contract. With the new switch on, a turn whose
 * counters could not be attributed (first turn, cache lag, bad JSON, negative difference)
 * leaves the key out instead of claiming `unsupported`: "not provided this time" is not
 * the same statement as "the native side never provides usage". An older Hub, which
 * cannot tell the two apart, still gets the `unsupported` block.
 *
 * `runtimeV2` is the Hub's Phase 2 switch (`entries.receiver_runtime_v2`). Only then may
 * `context.breakdown`, `turn.outcome` and `tools` appear; an older Hub rejects them as
 * unknown fields.
 */
export function runtimeBlock(runtime, { sessionUsage = false, runtimeV2 = false, tools = null, costEstimates = false, outputThroughput = false, outputThroughputCall = false } = {}) {
  if (!runtime || runtime.empty) return null;
  const model = runtime.model
    ? { provider: runtime.model.provider, id: runtime.model.id, display_name: runtime.model.displayName, basis: 'configured', source: CONFIG_SOURCE }
    : { provider: null, id: null, display_name: null, basis: 'unknown', source: null };
  const reasoning = runtime.reasoning?.effortRaw
    ? { effort_raw: runtime.reasoning.effortRaw, basis: 'configured', source: CONFIG_SOURCE }
    : runtime.reasoning === null
      ? { effort_raw: null, basis: 'unsupported', source: CONFIG_SOURCE }
      : { effort_raw: null, basis: 'unknown', source: null };
  const ctx = runtime.context;
  // DSH's token meter adds a fixed-heuristic estimate on top of the last provider usage
  // (or estimates everything when there is none), and ACP does not say which: estimated.
  // The projection cache's pressure tokens are provider-reported and keep that quality.
  const usedTokens = ctx?.used != null
    ? { value: ctx.used, quality: ctx.quality ?? 'estimated', source: ctx.source ?? USAGE_SOURCE }
    : unknownCounter();
  const windowTokens = ctx?.size != null
    ? { value: ctx.size, quality: 'reported', source: ctx.source ?? USAGE_SOURCE }
    : unknownCounter();
  const context = {
    used_tokens: usedTokens,
    window_tokens: windowTokens,
    basis: contextBasis(usedTokens.quality, windowTokens.quality),
    compaction_count: null,
    public_summary: null,
  };
  // Phase 2 composition is heuristic: every part is estimated, and the key is omitted
  // (not null) when the native cache did not give all three parts.
  if (runtimeV2 && runtime.contextBreakdown) {
    const parts = runtime.contextBreakdown;
    context.breakdown = {
      system_tokens: { value: parts.system, quality: 'estimated', source: CACHE_BREAKDOWN_SOURCE },
      tools_tokens: { value: parts.tools, quality: 'estimated', source: CACHE_BREAKDOWN_SOURCE },
      message_tokens: { value: parts.messages, quality: 'estimated', source: CACHE_BREAKDOWN_SOURCE },
    };
  }
  // Omitted (not null) when this turn cannot be attributed: the Hub reads a missing
  // usage block as "not provided", while `unsupported` says the native side never has it.
  const usage = runtime.turnUsage
    ? countersUsage(runtime.turnUsage, CACHE_TURN_SOURCE)
    : sessionUsage ? null : unsupportedUsage();
  const turn = runtime.turn
    ? {
        started_at: runtime.turn.startedAt.toISOString(),
        ended_at: runtime.turn.endedAt.toISOString(),
        duration_ms: runtime.turn.durationMs,
        ...(runtimeV2 ? { outcome: runtime.turn.outcome ?? 'unknown' } : {}),
      }
    : null;
  const block = { model, reasoning, context, ...(usage ? { usage } : {}), turn, observed_at: runtime.observedAt.toISOString() };
  if (runtimeV2 && tools) block.tools = toolsBlock(tools);
  if (sessionUsage && runtime.sessionUsage) block.session_usage = countersUsage(runtime.sessionUsage, CACHE_SESSION_SOURCE);
  if (costEstimates && block.usage && runtime.turnCostUsage) block.usage.cache_write_input_tokens =
    { value: runtime.turnCostUsage.written, quality: 'reported', source: CACHE_TURN_SOURCE };
  if (costEstimates && block.session_usage && runtime.sessionCostUsage) block.session_usage.cache_write_input_tokens =
    { value: runtime.sessionCostUsage.written, quality: 'reported', source: CACHE_SESSION_SOURCE };
  // One completed turn's token delta and the receiver's whole-turn clock. The shared connector
  // closes this turn only after the native prompt and cache settlement return, so the reported
  // wall includes the settlement wait; it is still a turn wall, not decode.
  if (outputThroughput && outputThroughputCall && runtime.callThroughput) {
    block.output_throughput = runtime.callThroughput;
  } else if (outputThroughput && runtime.turn?.sampleId && runtime.turnUsage
    && Number.isSafeInteger(runtime.turnUsage.output) && runtime.turnUsage.output >= 0
    && Number.isSafeInteger(runtime.turn.durationMs) && runtime.turn.durationMs > 0) {
    block.output_throughput = {
      sample_id: runtime.turn.sampleId,
      timing_basis: 'turn_wall',
      scope: 'turn',
      token_basis: 'main_loop_output',
      output_tokens: { value: runtime.turnUsage.output, quality: 'reported', source: CACHE_TURN_SOURCE },
      elapsed_ms: { value: runtime.turn.durationMs, quality: 'reported', source: 'receiver.turn_wall' },
    };
  }
  return block;
}

/** Cuts `text` to at most `limit` UTF-8 bytes without splitting a character. */
export function truncateUtf8(text, limit) {
  const bytes = Buffer.from(text, 'utf8');
  if (bytes.length <= limit) return { text, truncated: false };
  let end = limit;
  while (end > 0 && (bytes[end] & 0xc0) === 0x80) end -= 1;
  return { text: bytes.subarray(0, end).toString('utf8'), truncated: true };
}

/**
 * One turn's `agent_thought_chunk` text, in order. It lives only in memory until it is
 * submitted; nothing here logs or persists it. Collection stops at the Hub limit so a
 * runaway turn cannot grow memory without bound.
 */
export class ThoughtBuffer {
  #parts = [];
  #bytes = 0;
  #overflow = false;
  chunkCount = 0;

  append(text) {
    if (typeof text !== 'string' || text.length === 0) return;
    this.chunkCount += 1;
    if (this.#overflow) return;
    this.#parts.push(text);
    this.#bytes += Buffer.byteLength(text, 'utf8');
    if (this.#bytes > THOUGHT_LIMIT_BYTES) this.#overflow = true;
  }

  /**
   * The text as the Hub accepts it: unpaired surrogates become U+FFFD and control
   * characters other than line breaks and tabs are removed, otherwise the Hub refuses the
   * whole turn (422). Empty text is not submitted.
   */
  take(limit = THOUGHT_LIMIT_BYTES) {
    const cleaned = this.#parts.join('').toWellFormed().replace(DISALLOWED_CONTROLS, '');
    const { text, truncated } = truncateUtf8(cleaned, limit);
    this.#parts = [];
    this.#bytes = 0;
    return { text, chunk_count: Math.min(this.chunkCount, THOUGHT_CHUNK_LIMIT), truncated: truncated || this.#overflow };
  }
}
