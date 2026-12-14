import { realpath } from 'node:fs/promises';
import path from 'node:path';

const UUID = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;
const SOURCE = 'antigravity.gen_metadata.token_breakdown';
// agy 1.5.29 top-level TokenBreakdown groups. Children are already counted in their parents.
const buckets = {
  1: 'system_tokens',   // System prompt
  2: 'tools_tokens',    // Built-in tool definitions
  3: 'system_tokens',   // Rules
  4: 'tools_tokens',    // MCP tool definitions
  5: 'system_tokens',   // Skills
  6: 'system_tokens',   // Subagent definitions
  7: 'message_tokens',  // Messages in the request, including prior tool interactions
  8: 'system_tokens',   // Legacy workflows
  9: 'system_tokens',   // Plugins
  10: 'system_tokens',  // Workflows
};

// Walk a single protobuf message. Length-delimited fields remain views of the original
// bytes. Only the path to the numerical groups below is traversed, never text or steps.
function* fields(bytes) {
  let pos = 0;
  function varint() {
    let value = 0;
    for (let i = 0; i < 10 && pos < bytes.length; i++) {
      const byte = bytes[pos++];
      value += (byte & 127) * 2 ** (7 * i);
      if (byte < 128) return value;
    }
    throw new Error('Invalid varint');
  }
  while (pos < bytes.length) {
    const tag = varint();
    if (!Number.isSafeInteger(tag) || tag < 8 || tag > 0xffffffff) throw new Error('Invalid field');
    const wire = tag % 8, id = Math.floor(tag / 8);
    if (wire === 0) { yield [id, varint()]; continue; }
    const length = wire === 2 ? varint() : wire === 1 ? 8 : wire === 5 ? 4 : -1;
    if (length < 0 || length > bytes.length - pos) throw new Error('Invalid field length');
    if (wire === 2) yield [id, bytes.subarray(pos, pos + length)];
    pos += length;
  }
}

function decodeBreakdown(bytes) {
  // Generation -> chat -> chat start -> context window metadata -> token breakdown.
  for (const field of [1, 9, 10, 3]) {
    let child;
    for (const [id, value] of fields(bytes)) if (id === field && value instanceof Uint8Array) { child = value; break; }
    if (!child) return null;
    bytes = child;
  }
  const totals = new Map();
  const seen = new Set();
  for (const [id, group] of fields(bytes)) {
    if (id !== 1) continue;
    let type = 0, tokens = 0; // Omitted proto3 scalars default to zero within a present group.
    for (const [field, value] of fields(group)) {
      if (field === 2) type = value;
      if (field === 4) tokens = value;
    }
    if (!Number.isInteger(type) || !Number.isSafeInteger(tokens) || tokens < 0 || tokens > 0x7fffffff) return null;
    const key = buckets[type];
    if (!key) continue; // Unspecified and new group types stay unattributed.
    seen.add(type);
    totals.set(key, (totals.get(key) ?? 0) + tokens);
  }
  // A chat-only record can exist when instructions and tool accounting are unavailable.
  if (![1, 2, 7].every(type => seen.has(type))) return null;
  return Object.fromEntries([...totals].map(([key, value]) => [key, { value, quality: 'estimated', source: SOURCE }]));
}

// agy 1.5.30 ChatModel -> ModelUsageStats. Compacted generations retain these
// counters even though only the latest generation retains the breakdown.
function generationUsage(bytes) {
  for (const field of [1, 4]) {
    let child;
    for (const [id, value] of fields(bytes)) if (id === field) { child = value; break; }
    if (!(child instanceof Uint8Array)) return null;
    bytes = child;
  }
  const counts = new Map();
  for (const [id, value] of fields(bytes)) {
    if (![2, 3, 4, 5, 9].includes(id)) continue;
    if (!Number.isSafeInteger(value) || value < 0 || counts.has(id)) return null;
    counts.set(id, value);
  }
  const outputTokens = counts.get(3);
  if (!outputTokens) return null;
  // Input, cache write and cache read are disjoint proto3 counters.
  const cacheWriteInputTokens = counts.get(4) ?? 0, cachedInputTokens = counts.get(5) ?? 0;
  const inputTokens = (counts.get(2) ?? 0) + cacheWriteInputTokens + cachedInputTokens;
  const reasoningOutputTokens = counts.get(9) ?? 0;
  const total = inputTokens > 0 && reasoningOutputTokens <= outputTokens
    ? { inputTokens, outputTokens, cachedInputTokens, cacheWriteInputTokens, reasoningOutputTokens } : null;
  return { outputTokens, total };
}

export function addGenerationTotals(base, next) {
  if (!base || !next) return null;
  const result = {};
  for (const key of Object.keys(next)) {
    if (base[key] == null || !Number.isSafeInteger(base[key] + next[key])) return null;
    result[key] = base[key] + next[key];
  }
  return result;
}

export async function readGenerationProgress(home, sessionId, afterIndex, latestOnly = false) {
  if (!path.isAbsolute(home ?? '') || !UUID.test(sessionId) || afterIndex === null) return null;
  let db;
  try {
    const root = await realpath(home);
    const file = path.join(root, '.gemini', 'antigravity-cli', 'conversations', sessionId + '.db');
    try {
      if (path.relative(file, await realpath(file)) !== '') return null;
    } catch (error) {
      return error.code === 'ENOENT' && afterIndex === undefined ? -1 : null;
    }
    const { DatabaseSync } = await import('node:sqlite');
    db = new DatabaseSync(file, { readOnly: true });
    if (afterIndex === undefined) {
      return db.prepare('SELECT idx FROM gen_metadata ORDER BY idx DESC LIMIT 1').get()?.idx ?? -1;
    }
    const rows = db.prepare(`SELECT idx, CASE WHEN length(data) <= 16777216 THEN data END AS data
      FROM gen_metadata WHERE idx > ? ORDER BY idx DESC`).iterate(afterIndex);
    let latest, output = 0, expected;
    let total = { inputTokens: 0, outputTokens: 0, cachedInputTokens: 0, cacheWriteInputTokens: 0, reasoningOutputTokens: 0 };
    for (const { idx, data } of rows) {
      if (!latest) {
        latest = { index: idx, breakdown: data ? decodeBreakdown(data) : null };
        if (latestOnly) return latest;
        expected = idx;
      }
      const usage = data && generationUsage(data);
      if (idx !== expected || !usage) return { ...latest, output: null, total: null };
      expected--;
      output += usage.outputTokens;
      total = addGenerationTotals(total, usage.total);
    }
    if (!latest) return null;
    if (expected !== afterIndex || !Number.isSafeInteger(output)) return { ...latest, output: null, total: null };
    return { ...latest, output, total };
  } catch {
    // Missing/busy databases, changed schemas and malformed records leave normal ACP usage intact.
    return null;
  } finally {
    db?.close();
  }
}

export async function readContextGeneration(home, sessionId, afterIndex) {
  const result = await readGenerationProgress(home, sessionId, afterIndex, true);
  return afterIndex === undefined ? result : result?.breakdown ?? null;
}
