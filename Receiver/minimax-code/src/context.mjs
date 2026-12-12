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

/** Read only the context counters from the Receiver-owned MiniMax runtime SQLite store. */
export async function readContextSnapshot(home, sessionId, startedAt) {
  let database;
  try {
    database = await openRuntimeDatabase(home);
    if (!database) return null;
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
  } finally {
    database?.close();
  }
}

export class MiniMaxInsights extends RouteInsights {
  #breakdown = null;
  #configuredWindow = null;
  #contextSource = null;

  setMetadata(data) {
    super.setMetadata(data);
    if (data) this.#configuredWindow = count(data.contextWindow);
  }

  setUsage(data = {}) {
    super.setUsage(data);
    if (data.context) {
      this.#breakdown = data.context.breakdown;
      this.#contextSource = data.context.source;
    }
  }

  block(options = {}) {
    const block = super.block(options);
    if (!block) return null;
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
