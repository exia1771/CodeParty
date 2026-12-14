import { randomUUID } from 'node:crypto';
import { turnCheckpoint } from '../../common/prompt-timing.mjs';

// Per-route Codex facts for Hub acp-participation §15.1. Nothing here stores
// prompts, response text, reasoning text, credentials, or native protocol frames.
const CONFIG_SOURCE = 'codex.thread';
const USAGE_SOURCE = 'codex.thread_token_usage.total_delta';
const CONTEXT_SOURCE = 'codex.thread_token_usage.last_total_tokens';
const WINDOW_SOURCE = 'codex.thread_token_usage.model_context_window';
const SESSION_SOURCE = 'codex.thread_token_usage.total';
const TOOL_SOURCE = 'codex.item_lifecycle';
const TOOL_TIMING_SOURCE = 'receiver.tool_timing';
const COUNTERS = {
  input_tokens: 'inputTokens', output_tokens: 'outputTokens',
  cached_input_tokens: 'cachedInputTokens', reasoning_output_tokens: 'reasoningOutputTokens',
  cache_write_input_tokens: 'cacheWriteInputTokens',
};

function text(value, max, preserve = false) {
  return typeof value === 'string' && value.trim().length > 0 && (preserve ? value.length : value.trim().length) <= max
    && !/[\u0000-\u001f\u007f-\u009f]/.test(value) && value.isWellFormed() ? preserve ? value : value.trim() : null;
}

function count(value, minimum = 0) {
  return Number.isSafeInteger(value) && value >= minimum ? value : null;
}

const unknownCounter = () => ({ value: null, quality: 'unknown', source: null });
const reportedCounter = (value, source = USAGE_SOURCE) => ({ value, quality: 'reported', source });
const hasCounter = usage => Object.keys(COUNTERS).some(key => usage[key]?.value != null);
const kinds = new Set(['shell', 'file_read', 'file_write', 'search', 'network', 'hub', 'delegate', 'other', 'unknown']);
const outcomes = { completed: 'completed', interrupted: 'cancelled', failed: 'error' };

function usageBlock(values, source, cacheWrite = false) {
  const result = { coverage: 'self' };
  for (const [field, key] of Object.entries(COUNTERS)) {
    if (field === 'cache_write_input_tokens' && !cacheWrite) continue;
    result[field] = values?.[key] == null ? unknownCounter() : reportedCounter(values[key], source);
  }
  for (const [subset, whole] of [['cached_input_tokens', 'input_tokens'], ['reasoning_output_tokens', 'output_tokens']]) {
    if (result[subset].value != null && result[whole].value != null && result[subset].value > result[whole].value) result[subset] = unknownCounter();
  }
  if (cacheWrite && result.cache_write_input_tokens.value != null && result.input_tokens.value != null
    && (result.cache_write_input_tokens.value > result.input_tokens.value
      || result.cached_input_tokens.value != null && result.cache_write_input_tokens.value > result.input_tokens.value - result.cached_input_tokens.value)) {
    result.cache_write_input_tokens = unknownCounter();
  }
  return hasCounter(result) ? result : null;
}

/**
 * One instance belongs to one native thread. `total` is an absolute thread
 * snapshot; `last` is not added to it. Each native prompt captures a baseline;
 * a reminder prompt starts a separate turn. Without a baseline, usage is absent.
 */
export class RouteInsights {
  #metadata = { model: null, modelProvider: null, reasoningEffort: null };
  #latest = null;
  #contextUsed = null;
  #contextBreakdown = null;
  #window = null;
  #baseline = null;
  #usage = null;
  #directUsage = undefined;
  #active = false;
  #observedAt = null;
  #startedAt = null;
  #startedTick = null;
  #turn = null;
  #nativeTurnId = null;
  #tools = null;
  #outcome = 'unknown';
  #compactions = null;
  #effectiveModel = null;
  #freshCostSession = false;
  #costBaseline = null;
  #costUsageObserved = false;
  #source = 'codex';
  #sampleId = null;
  #durationApiMs = null;
  #resultOutputTokens = null;
  #throughputTokenBasis = 'model_output_total';
  #throughputTiming = 'turn_wall';
  #throughputTurnTokens = 'usage_delta';
  #turnOutputTokens = null;
  #checkpoint = null;
  #preview = null;

  /** `source`: the native's prefix for the `codex.*` source labels (another Harness reusing this connector). */
  /** `throughputTurnTokens`: the turn_wall numerator — 'usage_delta' (this turn's share of the
   * native totals) or 'result' (the native's own per-turn output count, `turnOutputTokens`). */
  constructor({ freshSession = false, source = 'codex', throughputTokenBasis = 'model_output_total', throughputTiming = 'turn_wall',
    throughputTurnTokens = 'usage_delta' } = {}) {
    if (typeof source === 'string' && /^[a-z][a-z0-9_-]{0,31}$/.test(source)) this.#source = source;
    if (typeof throughputTokenBasis === 'string') this.#throughputTokenBasis = throughputTokenBasis;
    if (throughputTiming === 'turn_wall' || throughputTiming === 'api_elapsed' || throughputTiming === 'unsupported') this.#throughputTiming = throughputTiming;
    if (throughputTurnTokens === 'result') this.#throughputTurnTokens = throughputTurnTokens;
    // A resumed thread has an unobserved history; never report a partial session
    // count as its complete compaction count. No native history is read here.
    if (freshSession) this.#compactions = new Set();
    this.#freshCostSession = freshSession;
  }

  #touch() { this.#observedAt = new Date().toISOString(); }

  #src(label) { return this.#source === 'codex' ? label : label.replace(/^codex\./, `${this.#source}.`); }

  setMetadata(data) {
    if (!data || typeof data !== 'object') return;
    if (data.usageSnapshot && !this.#active) this.setUsage(data.usageSnapshot);
    let changed = false;
    // runtime-report's provider limit predates the model catalog's 128-character
    // identity. Preserve the native identity for switching, but omit it here if >100.
    for (const [key, max] of Object.entries({ model: 200, modelProvider: 100, reasoningEffort: 64 })) {
      if (data[key] === undefined) continue;
      const value = text(data[key], max, key === 'modelProvider');
      if (this.#metadata[key] !== value) {
        this.#metadata[key] = value;
        this.#contextBreakdown = null;
        changed = true;
      }
    }
    if (changed) this.#touch();
  }

  startTurn() {
    this.#contextBreakdown = null;
    this.#baseline = this.#latest && { ...this.#latest };
    this.#costBaseline = this.#latest && { ...this.#latest };
    if (!this.#costBaseline && this.#freshCostSession) this.#costBaseline = Object.fromEntries(Object.values(COUNTERS).map(key => [key, 0]));
    this.#freshCostSession = false;
    this.#costUsageObserved = false;
    this.#usage = null;
    this.#directUsage = undefined;
    this.#active = true;
    this.#startedAt = new Date();
    this.#startedTick = performance.now();
    this.#turn = null;
    this.#nativeTurnId = null;
    this.#tools = null;
    this.#outcome = 'unknown';
    this.#effectiveModel = null;
    this.#sampleId = randomUUID();
    this.#durationApiMs = null;
    this.#resultOutputTokens = null;
    this.#turnOutputTokens = null;
    this.#checkpoint = null;
    this.#preview = null;
    this.#touch();
  }

  setUsage({ turnId, tokenUsage, turnUsage, contextBreakdown, durationApiMs, resultOutputTokens, turnOutputTokens,
    receivedTick, fromSessionStart = false, preview, generationProgress } = {}) {
    if (!text(turnId, 200)) return;
    // Ownership first: a late or foreign usage event must never touch this turn's sample.
    // The SDK result pair is accepted atomically, and only while the turn is still active,
    // so a completed sample keeps the exact id, tokens and duration it was published with.
    if (this.#active && this.#nativeTurnId && turnId !== this.#nativeTurnId) return;
    const ownsTurn = this.#active && this.#nativeTurnId === turnId;
    if (generationProgress && ownsTurn) {
      this.#contextBreakdown = generationProgress.breakdown;
      // Only the card sees provisional session counters. A completed ACP result
      // replaces them and remains the sole source for turn usage and cost.
      this.#preview = generationProgress.sessionTotal
        ? { total: generationProgress.sessionTotal, used: this.#contextUsed, generation: true } : null;
      if (generationProgress.liveOutput !== undefined)
        this.#checkpoint = turnCheckpoint(this.#startedTick, generationProgress.liveOutput, this.#throughputTokenBasis, receivedTick);
      this.#touch();
      return;
    }
    if (!tokenUsage || typeof tokenUsage !== 'object') return;
    const total = tokenUsage.total;
    const next = total && typeof total === 'object'
      ? Object.fromEntries(Object.values(COUNTERS).map(key => [key, count(total[key])]))
      : null;
    const nextContextUsed = count(tokenUsage.last?.totalTokens);
    // Main-loop progress can precede the authoritative result. Keep it out of
    // the completed-turn ledger and the baseline used for billing.
    if (preview) {
      if (!ownsTurn) return;
      this.#preview = { total: next, used: nextContextUsed };
      this.#checkpoint = turnCheckpoint(this.#startedTick, preview.output, this.#throughputTokenBasis, receivedTick);
      this.#touch();
      return;
    }
    if (this.#preview?.generation && ownsTurn && !turnUsage) this.#preview.used = nextContextUsed;
    else this.#preview = null;
    if (ownsTurn
      && Number.isSafeInteger(durationApiMs) && durationApiMs > 0
      && Number.isSafeInteger(resultOutputTokens) && resultOutputTokens >= 0) {
      this.#durationApiMs = durationApiMs;
      this.#resultOutputTokens = resultOutputTokens;
    }
    // The native's running per-turn output total: the latest value replaces the earlier one,
    // and an explicit null (one native result without a count) makes the sample unknown.
    if (ownsTurn && turnOutputTokens !== undefined) {
      this.#turnOutputTokens = Number.isSafeInteger(turnOutputTokens) && turnOutputTokens >= 0 ? turnOutputTokens : null;
    }
    const nextWindow = count(tokenUsage.modelContextWindow, 1);
    let changed = false;
    const totalsChanged = JSON.stringify(next) !== JSON.stringify(this.#latest);
    if (totalsChanged) {
      this.#latest = next;
      changed = true;
    }
    if (this.#contextUsed !== nextContextUsed) {
      this.#contextUsed = nextContextUsed;
      this.#contextBreakdown = null;
      changed = true;
    }
    if (Object.hasOwn(tokenUsage, 'modelContextWindow') && this.#window !== nextWindow) {
      this.#window = nextWindow;
      this.#contextBreakdown = null;
      changed = true;
    }
    if (ownsTurn && contextBreakdown) {
      this.#contextBreakdown = contextBreakdown;
      changed = true;
    }
    if (this.#active) {
      this.#costUsageObserved = true;
      const delta = Object.fromEntries(Object.values(COUNTERS).map(key => {
        const baseline = this.#baseline?.[key], current = next?.[key];
        return [key, baseline != null && current != null && current >= baseline ? current - baseline : null];
      }));
      // A native can report this prompt's counters even when restored session
      // history is unknown. Never promote these counters to session totals.
      const previousDirect = this.#directUsage;
      if (ownsTurn && turnUsage !== undefined) {
        this.#directUsage = Object.fromEntries(Object.values(COUNTERS).map(key => [key, count(turnUsage?.[key])]));
      }
      // Context-only updates may arrive after the native prompt finishes but
      // before the connector ends its turn. Keep the direct snapshot until an
      // explicit replacement (including an unknown snapshot) or the next turn.
      const direct = this.#directUsage !== undefined;
      const usage = usageBlock(direct ? this.#directUsage : delta, this.#src(direct ? 'codex.session_prompt.usage' : USAGE_SOURCE), true);
      if (JSON.stringify(this.#usage) !== JSON.stringify(usage)) { this.#usage = usage; changed = true; }
      // A resumed session can have an explicit turn count but no session baseline.
      const directChanged = direct && JSON.stringify(previousDirect) !== JSON.stringify(this.#directUsage);
      if (ownsTurn && (directChanged || totalsChanged) && this.#throughputTurnTokens === 'usage_delta') {
        const output = usage?.output_tokens ?? (fromSessionStart && !direct && next?.outputTokens != null
          ? reportedCounter(next.outputTokens, this.#src(SESSION_SOURCE)) : null);
        this.#checkpoint = turnCheckpoint(this.#startedTick, output, this.#throughputTokenBasis, receivedTick);
      }
    }
    if (changed) this.#touch();
  }

  beginNativeTurn({ turnId } = {}) {
    if (!this.#active || !text(turnId, 200) || this.#nativeTurnId === turnId) return;
    if (this.#nativeTurnId !== null) return;
    this.#nativeTurnId = turnId;
    this.#tools = new Map();
    this.#touch();
  }

  setItem({ turnId, itemId, phase, kind, status, durationMs, compaction = false, receivedAt, receivedTick } = {}) {
    if (!this.#active || turnId !== this.#nativeTurnId || !text(itemId, 200)
      || !['started', 'completed'].includes(phase)) return;
    if (compaction) {
      if (phase === 'completed' && this.#compactions) {
        if (this.#compactions.has(`${turnId}:${itemId}`)) return;
        if (this.#compactions.size >= 10000) this.#compactions = null;
        else this.#compactions.add(`${turnId}:${itemId}`);
        this.#touch();
      }
      return;
    }
    if (!this.#tools || !kinds.has(kind)) return;
    if (this.#tools.size >= 10000 && !this.#tools.has(itemId)) {
      this.#tools = null; this.#touch(); return;
    }
    let tool = this.#tools.get(itemId);
    if (tool?.completed || (phase === 'started' && tool)) return;
    // A completion without its start means this turn was not fully observed.
    if (!tool && phase === 'completed') {
      this.#tools = null; this.#touch(); return;
    }
    const tickNow = performance.now();
    const tick = Number.isFinite(receivedTick) && receivedTick >= 0 && receivedTick <= tickNow ? receivedTick : tickNow;
    const at = Date.parse(receivedAt);
    if (!tool) {
      tool = { kind, startedAt: new Date(Number.isFinite(at) && at <= Date.now() ? at : Date.now()),
        tick, completed: false, duration: null, quality: 'unknown', status: 'running' };
      this.#tools.set(itemId, tool);
    }
    if (phase === 'completed') {
      tool.completed = true;
      tool.status = ['completed', 'failed', 'cancelled'].includes(status) ? status : 'unknown';
      if (count(durationMs) !== null) { tool.duration = durationMs; tool.quality = 'reported'; }
      else if (tool.tick !== null && tick >= tool.tick) { tool.duration = Math.round(tick - tool.tick); tool.quality = 'estimated'; }
      tool.completedAt = tick;
    }
    this.#touch();
  }

  finishNativeTurn({ turnId, status } = {}) {
    if (!this.#active || turnId !== this.#nativeTurnId) return;
    this.#outcome = outcomes[status] ?? 'unknown';
    this.#closeTools();
    this.#touch();
  }

  invalidateMetrics({ turnId } = {}) {
    if (turnId !== this.#nativeTurnId) return;
    this.#tools = null;
    this.#compactions = null;
    this.#touch();
  }

  setRoutedModel({ turnId, model } = {}) {
    if (!this.#active || turnId !== this.#nativeTurnId) return;
    const value = text(model, 200);
    if (!value || value === this.#effectiveModel) return;
    this.#effectiveModel = value;
    this.#touch();
  }

  /**
   * The latest completed sample, or a negotiated model-response checkpoint. Checkpoints
   * freeze the usage count with its original arrival clock.
   * api_elapsed uses the SDK's own per-turn API duration and the
   * result usage (main loop only); turn_wall uses the receiver's whole-turn clock and the token
   * delta of the same turn (or, with throughputTurnTokens 'result', the native's own per-turn
   * output count). The two bases are never mixed and decode is never claimed.
   */
  #throughputBlock(checkpoints) {
    if (!this.#sampleId || this.#throughputTiming === 'unsupported') return null;
    if (!this.#turn) return checkpoints && this.#throughputTiming === 'turn_wall' && this.#checkpoint
      ? structuredClone(this.#checkpoint) : null;
    if (this.#throughputTiming === 'api_elapsed') {
      if (!Number.isSafeInteger(this.#durationApiMs) || this.#durationApiMs <= 0
        || !Number.isSafeInteger(this.#resultOutputTokens) || this.#resultOutputTokens < 0) return null;
      return {
        sample_id: this.#sampleId,
        timing_basis: 'api_elapsed',
        scope: 'turn',
        token_basis: this.#throughputTokenBasis,
        output_tokens: { value: this.#resultOutputTokens, quality: 'reported',
          source: this.#src('codex.sdk.result.usage.output_tokens') },
        elapsed_ms: { value: this.#durationApiMs, quality: 'reported',
          source: this.#src('codex.sdk.result.duration_api_ms') },
      };
    }
    const fallbackOutput = this.costCounters?.().output;
    const tokens = this.#throughputTurnTokens === 'result'
      ? this.#turnOutputTokens === null ? null
        : { value: this.#turnOutputTokens, quality: 'reported', source: this.#src('codex.sdk.result.usage.output_tokens') }
      : this.#usage?.output_tokens ?? (Number.isSafeInteger(fallbackOutput) && fallbackOutput >= 0
        ? { value: fallbackOutput, quality: 'reported', source: this.#src('codex.sdk.result.usage.output_tokens') } : null);
    if (!tokens || tokens.value == null || !Number.isSafeInteger(this.#turn.duration_ms) || this.#turn.duration_ms <= 0) return null;
    return {
      sample_id: this.#sampleId,
      timing_basis: 'turn_wall',
      scope: 'turn',
      token_basis: this.#throughputTokenBasis,
      output_tokens: { ...tokens },
      elapsed_ms: { value: this.#turn.duration_ms, quality: 'reported', source: 'receiver.turn_wall' },
    };
  }

  #closeTools() {
    for (const tool of this.#tools?.values() ?? []) {
      if (!tool.completed) { tool.completed = true; tool.status = 'unknown'; tool.completedAt = performance.now(); }
    }
  }

  #toolsBlock() {
    if (!this.#tools) return null;
    const tools = [...this.#tools.values()];
    const active = tools.filter(tool => !tool.completed).at(-1);
    const last = tools.filter(tool => tool.completed).sort((a, b) => a.completedAt - b.completedAt).at(-1);
    const durationsKnown = tools.every(tool => tool.completed && tool.duration !== null);
    const total = tools.reduce((sum, tool) => sum + (tool.duration ?? 0), 0);
    const quality = tools.some(tool => tool.quality === 'estimated') ? 'estimated' : 'reported';
    return {
      calls: reportedCounter(tools.length, this.#src(TOOL_SOURCE)),
      failed: tools.some(tool => tool.completed && tool.status === 'unknown') ? unknownCounter()
        : reportedCounter(tools.filter(tool => tool.status === 'failed').length, this.#src(TOOL_SOURCE)),
      total_ms: durationsKnown && Number.isSafeInteger(total) ? { value: total, quality, source: quality === 'estimated' ? TOOL_TIMING_SOURCE : this.#src(TOOL_SOURCE) } : unknownCounter(),
      active: active ? { kind: active.kind, since: active.startedAt.toISOString() } : null,
      last: last ? { kind: last.kind, status: last.status, duration_ms: last.duration } : null,
    };
  }

  endTurn({ endedAt, endedTick, outcome } = {}) {
    if (!this.#active) return;
    this.#preview = null;
    const now = new Date();
    const nowTick = performance.now();
    const captured = endedAt instanceof Date && Number.isFinite(endedAt.getTime()) && endedAt <= now ? endedAt : now;
    const ended = captured < this.#startedAt ? this.#startedAt : captured;
    const tick = Number.isFinite(endedTick) && endedTick >= this.#startedTick && endedTick <= nowTick ? endedTick : nowTick;
    this.#turn = { started_at: this.#startedAt.toISOString(), ended_at: ended.toISOString(),
      duration_ms: Math.max(0, Math.round(tick - this.#startedTick)) };
    this.#active = false;
    if (outcome) this.#outcome = outcome;
    this.#closeTools();
    this.#touch();
  }

  get costModelId() { return this.#metadata.model; }

  get costModelChanged() { return this.#effectiveModel !== null; }

  costCounters() {
    const diff = key => this.#costUsageObserved && this.#costBaseline?.[key] != null && this.#latest?.[key] != null && this.#latest[key] >= this.#costBaseline[key]
      ? this.#latest[key] - this.#costBaseline[key] : null;
    return { input: diff('inputTokens'), output: diff('outputTokens'), cached: diff('cachedInputTokens'), written: diff('cacheWriteInputTokens') };
  }

  /**
   * The durable usage ledger's completed-turn sample. `model` is the turn's actual native
   * identity (a reroute keeps only its id and has no provider), or null when unknown so the
   * Hub can still count the turn. Counters are the settled per-turn delta, never the thread
   * cumulative total: a fresh session's first total is a delta from zero, while a resumed
   * session without a baseline stays unknown rather than inventing numbers. The shared
   * connector supplies the source event id and completion time.
   */
  usageLedgerSample() {
    const model = this.#effectiveModel
      ? { provider: null, model_id: this.#effectiveModel }
      : this.#metadata.model
        ? { provider: this.#metadata.modelProvider ?? null, model_id: this.#metadata.model }
        : null;
    const delta = key => this.#costUsageObserved && this.#costBaseline?.[key] != null
      && this.#latest?.[key] != null && this.#latest[key] >= this.#costBaseline[key]
      ? this.#latest[key] - this.#costBaseline[key] : null;
    // Reuse the same subset validation as the report: a malformed native delta becomes
    // unknown, never an invalid cached/reasoning/cache-write counter sent to the Hub.
    const settled = this.#usage ?? usageBlock({
      inputTokens: delta('inputTokens'), outputTokens: delta('outputTokens'), cachedInputTokens: delta('cachedInputTokens'),
      reasoningOutputTokens: delta('reasoningOutputTokens'), cacheWriteInputTokens: delta('cacheWriteInputTokens'),
    }, this.#src(USAGE_SOURCE), true);
    const counters = {
      input: settled?.input_tokens?.value ?? null,
      output: settled?.output_tokens?.value ?? null,
      cached: settled?.cached_input_tokens?.value ?? null,
      reasoning: settled?.reasoning_output_tokens?.value ?? null,
      written: settled?.cache_write_input_tokens?.value ?? null,
    };
    const throughput = this.#throughputBlock(false) ?? (this.#sampleId && this.#turn
      && Number.isSafeInteger(this.#turn.duration_ms) && this.#turn.duration_ms > 0
      && Number.isSafeInteger(counters?.output) && counters.output >= 0
      ? { sample_id: this.#sampleId, timing_basis: 'turn_wall', scope: 'turn',
          token_basis: this.#throughputTokenBasis,
          output_tokens: { value: counters.output, quality: 'reported', source: this.#src('codex.sdk.result.usage.output_tokens') },
          elapsed_ms: { value: this.#turn.duration_ms, quality: 'reported', source: 'receiver.turn_wall' } }
      : null);
    return {
      model,
      nativeTurnId: this.#nativeTurnId,
      occurredAt: this.#turn?.ended_at ?? (this.#active ? new Date().toISOString() : null),
      turnDurationMs: this.#turn?.duration_ms ?? null,
      outputThroughput: throughput,
      counters,
      costCounters: this.costCounters(),
      costModelId: this.#metadata.model,
      costModelChanged: this.#effectiveModel !== null,
      source: this.#src(USAGE_SOURCE),
    };
  }

  block({ sessionUsage = false, runtimeV2 = false, costEstimates = false, outputThroughput = false,
    outputThroughputCheckpoints = false } = {}) {
    if (!this.#observedAt) return null;
    const { model, modelProvider, reasoningEffort } = this.#metadata;
    const used = this.#preview ? this.#preview.used : this.#contextUsed;
    const block = {
      model: this.#effectiveModel ? { provider: null, id: this.#effectiveModel, display_name: this.#effectiveModel, basis: 'effective', source: this.#src('codex.model_rerouted') }
        : model ? { provider: modelProvider, id: model, display_name: model, basis: 'configured', source: this.#src(CONFIG_SOURCE) }
        : { provider: null, id: null, display_name: null, basis: 'unknown', source: null },
      reasoning: reasoningEffort ? { effort_raw: reasoningEffort, basis: 'configured', source: this.#src(CONFIG_SOURCE) }
        : { effort_raw: null, basis: 'unknown', source: null },
      context: {
        // Codex's status line uses last.totalTokens as active context. The
        // notification does not distinguish provider usage from a local estimate.
        used_tokens: used === null ? unknownCounter()
          : { value: used, quality: 'estimated', source: this.#src(CONTEXT_SOURCE) },
        window_tokens: this.#window === null ? unknownCounter()
          : { value: this.#window, quality: 'reported', source: this.#src(WINDOW_SOURCE) },
        basis: used !== null && this.#window !== null ? 'estimated_window' : 'unknown',
        compaction_count: this.#compactions?.size ?? null, public_summary: null,
        ...(runtimeV2 && this.#contextBreakdown ? { breakdown: structuredClone(this.#contextBreakdown) } : {}),
      },
      ...(this.#usage ? { usage: Object.fromEntries(Object.entries(structuredClone(this.#usage))
        .filter(([key]) => costEstimates || key !== 'cache_write_input_tokens')) } : {}),
      turn: this.#turn && { ...this.#turn, ...(runtimeV2 ? { outcome: this.#outcome } : {}) },
      observed_at: this.#observedAt,
    };
    const session = sessionUsage ? usageBlock(this.#preview ? this.#preview.total : this.#latest, this.#src(SESSION_SOURCE), costEstimates) : null;
    if (session) block.session_usage = session;
    const tools = runtimeV2 ? this.#toolsBlock() : null;
    if (tools) block.tools = tools;
    const throughput = outputThroughput ? this.#throughputBlock(outputThroughputCheckpoints) : null;
    if (throughput) block.output_throughput = throughput;
    return block;
  }
}
