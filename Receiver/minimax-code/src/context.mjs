import { randomUUID } from 'node:crypto';
import { realpath } from 'node:fs/promises';
import path from 'node:path';
import { RouteInsights } from '../../codex-app-server/src/insights.mjs';

const count = value => Number.isSafeInteger(value) && value >= 0 ? value : null;
const STORAGE_SOURCE = 'minimax-code.runtime_context_snapshot';
const COMPONENT_FIELDS = new Map([
  ['SYSTEM_PROMPT', 'system_tokens'],
  ['TOOLS', 'tools_tokens'],
  ['MESSAGES', 'message_tokens'],
]);

/** The instance owns this path. Never follow a database link outside its home. */
export async function openRuntimeDatabase(home) {
  if (!home) return null;
  const file = await realpath(path.join(home, 'v2', 'sqlite', 'runtime-state.sqlite'));
  const relative = path.relative(home, file);
  if (!relative || relative === '..' || relative.startsWith(`..${path.sep}`) || path.isAbsolute(relative)) return null;
  const { DatabaseSync } = await import('node:sqlite');
  return new DatabaseSync(file, { readOnly: true });
}

/** MiniMax persists one disjoint usage row per model call, including during a prompt. */
function sessionTotals(database, sessionId) {
  try {
    const row = database.prepare(`
      SELECT SUM(input_tokens + cache_read_tokens + cache_write_tokens) AS inputTokens,
             SUM(cache_read_tokens) AS cachedInputTokens, SUM(cache_write_tokens) AS cacheWriteInputTokens,
             SUM(output_tokens) AS outputTokens, SUM(reasoning_tokens) AS reasoningOutputTokens
      FROM local_runtime_token_usage WHERE session_id = ?
    `).get(sessionId);
    return Object.values(row).every(value => count(value) !== null) ? { ...row } : null;
  } catch {
    // Older stores may only have the message context snapshot.
    return null;
  }
}

function latestCall(database, sessionId, startedAt) {
  try {
    // Skip in-progress rows without usage. Once a call reports usage, both
    // counts and timing must come from that same row.
    const row = database.prepare(`
      SELECT id, json_extract(data_json, '$.usage.output_tokens') AS tokens,
             json_extract(data_json, '$.usage.decode_duration_ms') AS elapsed,
             json_extract(data_json, '$.usage.request_duration_ms') AS request
      FROM (
        SELECT id, created_at_ms, data_json FROM local_runtime_message_rows
        WHERE session_id = ? AND role = 'assistant' ORDER BY id DESC LIMIT 16
      ) WHERE created_at_ms >= ? AND json_valid(data_json) AND json_type(data_json, '$.usage') = 'object'
      ORDER BY id DESC LIMIT 1
    `).get(sessionId, startedAt);
    if (!row || count(row.tokens) === null || !count(row.elapsed)) return null;
    // Match mcode 0.8.8's rejection of buffered bursts above 1000 tok/s
    // when decoding accounts for less than 10% of the request.
    if (row.elapsed < row.request * 0.1 && row.tokens > row.elapsed) return null;
    return { rowId: row.id, tokens: row.tokens, elapsed: row.elapsed };
  } catch {
    return null;
  }
}

export async function readRuntimeSnapshot(home, sessionId, startedAt = 0, { includeTotals = true, includeCall = false } = {}) {
  let database;
  try {
    database = await openRuntimeDatabase(home);
    if (!database) return null;
    const totals = includeTotals ? sessionTotals(database, sessionId) : null;
    const context = contextSnapshot(database, sessionId, startedAt);
    const call = includeCall ? latestCall(database, sessionId, startedAt) : null;
    return totals || context || includeCall ? { totals, context, call } : null;
  } catch {
    return null;
  } finally {
    database?.close();
  }
}

function contextSnapshot(database, sessionId, startedAt) {
  try {
    // Some MiniMax versions persist this field while the ACP context read and notification omit it.
    // Use assistant rows from this turn and select the context value only, never the message body.
    const row = database.prepare(`
      WITH recent AS (
        SELECT id, created_at_ms, data_json FROM local_runtime_message_rows
        WHERE session_id = ? AND role = 'assistant'
        ORDER BY id DESC LIMIT 16
      ), snapshots AS (
        SELECT id, CASE WHEN json_valid(data_json) THEN COALESCE(
          json_extract(data_json, '$.context_usage'), json_extract(data_json, '$.contextUsage')
        ) END AS snapshot FROM recent WHERE created_at_ms >= ?
      )
      SELECT snapshot FROM snapshots WHERE snapshot IS NOT NULL ORDER BY id DESC LIMIT 1
    `).get(sessionId, startedAt);
    if (!row) return null;
    const snapshot = JSON.parse(row.snapshot);
    const used = count(snapshot?.used_tokens ?? snapshot?.usedTokens);
    const size = count(snapshot?.context_window_tokens ?? snapshot?.contextWindowTokens);
    if (used === null || size === null || size === 0) return null;
    const breakdown = {};
    for (const component of Array.isArray(snapshot.components) ? snapshot.components : []) {
      const field = COMPONENT_FIELDS.get(component?.kind);
      const tokens = count(component?.tokens);
      if (field && tokens !== null) breakdown[field] = tokens;
    }
    return { used, size, breakdown, source: STORAGE_SOURCE };
  } catch {
    // Other native versions and busy/unavailable databases still use the ACP notification.
    return null;
  }
}

export class MiniMaxInsights extends RouteInsights {
  #breakdown = null;
  #configuredWindow = null;
  #contextSource = null;
  #call = null;

  endTurn(options) {
    this.#call = null;
    super.endTurn(options);
  }

  setMetadata(data) {
    super.setMetadata(data);
    if (data) this.#configuredWindow = count(data.contextWindow);
    if (data?.usageSnapshot) this.setUsage(data.usageSnapshot);
  }

  setUsage(data = {}) {
    super.setUsage(data);
    if (data.decodeCall !== undefined) {
      const call = data.decodeCall;
      this.#call = call && {
        sample_id: randomUUID(), timing_basis: 'decode', scope: 'call', token_basis: 'main_loop_output',
        output_tokens: { value: call.tokens, quality: 'reported', source: 'minimax-code.usage.output_tokens' },
        elapsed_ms: { value: call.elapsed, quality: 'reported', source: 'minimax-code.usage.decode_duration_ms' },
      };
    }
    if (data.context) {
      this.#breakdown = data.context.breakdown;
      this.#contextSource = data.context.source;
    }
  }

  block(options = {}) {
    const block = super.block(options);
    if (!block) return null;
    if (options.outputThroughput && options.outputThroughputCall && this.#call) block.output_throughput = this.#call;
    const context = block.context;
    if (context.used_tokens.value !== null && this.#contextSource) context.used_tokens.source = this.#contextSource;
    if (context.window_tokens.value !== null && this.#contextSource) context.window_tokens.source = this.#contextSource;
    if (context.window_tokens.value === null && this.#configuredWindow > 0) {
      context.window_tokens = { value: this.#configuredWindow, quality: 'reported', source: 'minimax-code.model.context_limit' };
      if (context.used_tokens.value !== null) context.basis = 'estimated_window';
    }
    if (options.runtimeV2 && this.#breakdown && Object.keys(this.#breakdown).length) {
      context.breakdown = Object.fromEntries([...COMPONENT_FIELDS.values()].map(key => [key,
        Object.hasOwn(this.#breakdown, key)
          ? { value: this.#breakdown[key], quality: 'estimated', source: STORAGE_SOURCE }
          : { value: null, quality: 'unknown', source: null },
      ]));
    }
    return block;
  }
}
