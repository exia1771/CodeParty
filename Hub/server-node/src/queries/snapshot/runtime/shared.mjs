/**
 * Shared readers for the snapshot runtime aggregates (`active_runs`, `usage`,
 * `active_receiver_turns`). Mirrors `QueryService.Runtime.cs`/`TelemetryFreshness` field shapes
 * without opening a transaction: callers pass the snapshot's already-open `DatabaseSync`.
 */
import { RawJsonNumber, parseContractJsonRaw } from '../../../contracts/json.mjs';
import {
  hasColumn,
  hasTable,
  readGuid,
  readInt,
  readTimestamp,
  safeParseJson,
  selectColumns,
  toWireRunState,
  toWireSpanKind,
} from '../../projects/schema.mjs';

export const ACTIVE_RUN_LIMIT = 16;
export const DEFAULT_TELEMETRY = Object.freeze({ staleSeconds: 30, unavailableSeconds: 90 });

export const RUN_COLS = [
  ['id', 'NULL'],
  ['task_id', 'NULL'],
  ['agent_id', 'NULL'],
  ['attempt_number', '0'],
  ['execution_state', "'Unknown'"],
  ['started_at', 'NULL'],
  ['ended_at', 'NULL'],
];

export const SPAN_COLS = [
  ['id', 'NULL'],
  ['run_id', 'NULL'],
  ['parent_span_id', 'NULL'],
  ['kind', "'SubAgent'"],
  ['label', "''"],
  ['external_reference', 'NULL'],
  ['latest_seq', '0'],
  ['latest_report_json', 'NULL'],
  ['created_at', 'NULL'],
];

export const PROJECT_RUNTIME_COLS = [
  ['id', 'NULL'],
  ['name', "''"],
  ['team_id', 'NULL'],
  ['conversation_kind', "'group'"],
  ['group_project_id', 'NULL'],
  ['root_task_id', 'NULL'],
  ['active_branch_id', 'NULL'],
  ['archived_at', 'NULL'],
  ['task_archived_at', 'NULL'],
  ['branch_revision', '0'],
];

const ACTIVE_RUN_STATES = new Set(['accepted', 'running', 'cancel_requested', 'unknown']);
const FINAL_RUN_STATES = new Set(['succeeded', 'failed', 'interrupted']);

export function isActiveRunState(value) {
  return ACTIVE_RUN_STATES.has(toWireRunState(value));
}

export function isFinalRunState(value) {
  return FINAL_RUN_STATES.has(toWireRunState(value));
}

/** Compare GUID `D` strings exactly like .NET `Guid.CompareTo` (component order, not text). */
export function compareGuid(left, right) {
  const parts = (value) => {
    const hex = String(value ?? '').replaceAll('-', '').toLowerCase();
    if (!/^[0-9a-f]{32}$/.test(hex)) return null;
    const signed = (number, bits) => (number >= 2 ** (bits - 1) ? number - 2 ** bits : number);
    return {
      a: signed(Number.parseInt(hex.slice(0, 8), 16), 32),
      b: signed(Number.parseInt(hex.slice(8, 12), 16), 16),
      c: signed(Number.parseInt(hex.slice(12, 16), 16), 16),
      bytes: Array.from({ length: 8 }, (_, index) => Number.parseInt(hex.slice(16 + index * 2, 18 + index * 2), 16)),
    };
  };
  const leftParts = parts(left);
  const rightParts = parts(right);
  if (leftParts === null || rightParts === null) return 0;
  for (const key of ['a', 'b', 'c']) {
    if (leftParts[key] !== rightParts[key]) return leftParts[key] < rightParts[key] ? -1 : 1;
  }
  for (let index = 0; index < 8; index += 1) {
    if (leftParts.bytes[index] !== rightParts.bytes[index]) {
      return leftParts.bytes[index] < rightParts.bytes[index] ? -1 : 1;
    }
  }
  return 0;
}

export function wireQuality(value) {
  if (typeof value !== 'string') return 'unknown';
  const lower = value.trim().toLowerCase();
  return ['reported', 'estimated', 'configured', 'unknown', 'unsupported', 'not_applicable'].includes(lower)
    ? lower
    : 'unknown';
}

export function wireChildrenVisibility(value) {
  if (typeof value !== 'string') return 'unknown';
  const lower = value.trim().toLowerCase();
  return lower === 'complete' || lower === 'partial' ? lower : 'unknown';
}

export function wireCoverage(value) {
  return typeof value === 'string' && value.trim().toLowerCase() === 'subtree' ? 'subtree' : 'self';
}

export function isKnownQuality(quality) {
  return quality === 'reported' || quality === 'estimated';
}

export function computeFreshness(runState, receivedAt, nowMs, telemetry = DEFAULT_TELEMETRY) {
  if (isFinalRunState(runState)) return 'final';
  const receivedMs = typeof receivedAt === 'number' ? receivedAt : Date.parse(receivedAt ?? '');
  if (!Number.isFinite(receivedMs)) return 'unknown';
  const staleSeconds = Math.max(
    1,
    readInt(
      telemetry?.staleSeconds ?? telemetry?.telemetryStaleSeconds,
      DEFAULT_TELEMETRY.staleSeconds,
    ),
  );
  const unavailableSeconds = Math.max(
    1,
    readInt(
      telemetry?.unavailableSeconds ?? telemetry?.telemetryUnavailableSeconds,
      DEFAULT_TELEMETRY.unavailableSeconds,
    ),
  );
  const ageMs = nowMs - receivedMs;
  if (ageMs <= staleSeconds * 1000) return 'current';
  if (ageMs <= unavailableSeconds * 1000) return 'stale';
  return 'unavailable';
}

/** Convert JSON/raw/bigint counters to BigInt, preserving Int64 beyond IEEE-754 exactness. */
export function toBigInt(value) {
  if (typeof value === 'bigint') return value;
  if (value instanceof RawJsonNumber) {
    return /^-?\d+$/.test(value.lexeme) ? BigInt(value.lexeme) : null;
  }
  if (typeof value === 'number') {
    return Number.isSafeInteger(value) ? BigInt(value) : null;
  }
  if (typeof value === 'string' && /^-?\d+$/.test(value.trim())) {
    try {
      return BigInt(value.trim());
    } catch {
      return null;
    }
  }
  return null;
}

/** Emit a JSON integer as a Number when exact, otherwise an exact raw token. */
export function exactJsonInteger(value) {
  if (value === null || value === undefined) return null;
  const asNumber = Number(value);
  return Number.isSafeInteger(asNumber) && BigInt(asNumber) === value
    ? asNumber
    : new RawJsonNumber(value.toString());
}

function nullableString(value) {
  return typeof value === 'string' ? value : null;
}

function normalizeCounter(raw) {
  return {
    value: exactJsonInteger(toBigInt(raw?.value)),
    quality: wireQuality(raw?.quality),
    source: nullableString(raw?.source),
  };
}

function isPlainObject(value) {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

/**
 * Project a stored report into the exact C# `RuntimeReport` DTO shape. `HarnessJson.Options`
 * uses `DefaultIgnoreCondition.Never`, so nullable properties are explicitly present as null;
 * only `extensions` is omitted when null. Malformed reports are unknown (null), matching
 * `QueryService.Runtime.cs:ParseReport`.
 */
function normalizeRuntimeReport(raw) {
  if (!isPlainObject(raw)) return null;
  if (
    typeof raw.contract_version !== 'string'
    || typeof raw.report_id !== 'string'
    || typeof raw.run_id !== 'string'
    || typeof raw.span_id !== 'string'
    || typeof raw.observed_at !== 'string'
    || typeof raw.usage_group_id !== 'string'
    || typeof raw.children_visibility !== 'string'
    || toBigInt(raw.seq) === null
    || !isPlainObject(raw.model)
    || typeof raw.model.basis !== 'string'
    || !isPlainObject(raw.reasoning)
    || typeof raw.reasoning.basis !== 'string'
    || !isPlainObject(raw.activity)
    || typeof raw.activity.state !== 'string'
    || !isPlainObject(raw.context)
    || typeof raw.context.basis !== 'string'
    || !isPlainObject(raw.context.used_tokens)
    || !isPlainObject(raw.context.window_tokens)
    || !isPlainObject(raw.usage)
    || typeof raw.usage.coverage !== 'string'
    || !isPlainObject(raw.usage.input_tokens)
    || !isPlainObject(raw.usage.output_tokens)
    || !isPlainObject(raw.usage.cached_input_tokens)
    || !isPlainObject(raw.usage.reasoning_output_tokens)
    || !isPlainObject(raw.cost)
    || typeof raw.cost.quality !== 'string'
    || typeof raw.cost.coverage !== 'string'
  ) {
    return null;
  }

  const report = {
    contract_version: raw.contract_version,
    report_id: raw.report_id,
    run_id: raw.run_id,
    span_id: raw.span_id,
    seq: exactJsonInteger(toBigInt(raw.seq)),
    observed_at: raw.observed_at,
    usage_group_id: raw.usage_group_id,
    model: {
      provider: nullableString(raw.model.provider),
      id: nullableString(raw.model.id),
      display_name: nullableString(raw.model.display_name),
      basis: raw.model.basis,
      source: nullableString(raw.model.source),
    },
    reasoning: {
      effort_raw: nullableString(raw.reasoning.effort_raw),
      basis: raw.reasoning.basis,
      source: nullableString(raw.reasoning.source),
    },
    activity: {
      state: raw.activity.state,
      summary: nullableString(raw.activity.summary),
    },
    context: {
      used_tokens: normalizeCounter(raw.context.used_tokens),
      window_tokens: normalizeCounter(raw.context.window_tokens),
      basis: raw.context.basis,
      compaction_count: exactJsonInteger(toBigInt(raw.context.compaction_count)),
      public_summary: nullableString(raw.context.public_summary),
    },
    usage: {
      coverage: wireCoverage(raw.usage.coverage),
      input_tokens: normalizeCounter(raw.usage.input_tokens),
      output_tokens: normalizeCounter(raw.usage.output_tokens),
      cached_input_tokens: normalizeCounter(raw.usage.cached_input_tokens),
      reasoning_output_tokens: normalizeCounter(raw.usage.reasoning_output_tokens),
    },
    cost: {
      amount: nullableString(raw.cost.amount),
      currency: nullableString(raw.cost.currency),
      quality: wireQuality(raw.cost.quality),
      coverage: wireCoverage(raw.cost.coverage),
      basis: nullableString(raw.cost.basis),
      source: nullableString(raw.cost.source),
    },
    children_visibility: wireChildrenVisibility(raw.children_visibility),
  };
  if (isPlainObject(raw.extensions)) report.extensions = raw.extensions;
  return report;
}

/** Parse a stored runtime report; malformed/partial reports are unknown, never a throw. */
export function parseRuntimeReport(raw) {
  if (typeof raw === 'string') {
    try {
      return normalizeRuntimeReport(parseContractJsonRaw(raw, {
        preserveRawNumbers: true,
        rejectDuplicateKeys: false,
      }));
    } catch {
      return null;
    }
  }
  return normalizeRuntimeReport(raw);
}

export function isReportOverLimit(report) {
  const used = toBigInt(report?.context?.used_tokens?.value);
  const windowTokens = toBigInt(report?.context?.window_tokens?.value);
  return used !== null && windowTokens !== null && windowTokens > 0n && used > windowTokens;
}

export function loadRunRows(db, schema, projectId) {
  if (!hasTable(schema, 'runs') || !hasTable(schema, 'tasks')) return [];
  return db
    .prepare(
      `SELECT ${selectColumns(schema, 'runs', RUN_COLS, 'r')} FROM runs r `
      + `JOIN tasks t ON r.task_id = t.id WHERE t.project_id = ?`,
    )
    .all(projectId);
}

export function loadRunSpans(db, schema, runId) {
  if (!hasTable(schema, 'execution_spans')) return [];
  return db
    .prepare(
      `SELECT ${selectColumns(schema, 'execution_spans', SPAN_COLS)} FROM execution_spans `
      + 'WHERE run_id = ? ORDER BY created_at ASC, id ASC',
    )
    .all(runId);
}

/** `LoadLatestReports`: only rows whose `seq` equals the span's `latest_seq`, newest receipt first. */
export function loadLatestReports(db, schema, runId) {
  const map = new Map();
  if (!hasTable(schema, 'telemetry_reports') || !hasTable(schema, 'execution_spans')) return map;
  const rows = db
    .prepare(
      'SELECT tr.span_id, tr.report_json, tr.received_at FROM telemetry_reports tr '
      + 'JOIN execution_spans es ON tr.span_id = es.id '
      + 'WHERE es.run_id = ? AND tr.seq = es.latest_seq ORDER BY tr.received_at DESC',
    )
    .all(runId);
  for (const row of rows) {
    const spanId = readGuid(row.span_id);
    if (spanId !== null && !map.has(spanId)) {
      map.set(spanId, row);
    }
  }
  return map;
}

function buildNode(db, schema, runState, spans, latest, span, nowMs, telemetry) {
  const spanId = readGuid(span.id);
  const row = spanId !== null ? latest.get(spanId) : undefined;
  const report = parseRuntimeReport(row?.report_json) ?? parseRuntimeReport(span.latest_report_json);
  const receivedAt = readTimestamp(row?.received_at);
  const children = spans
    .filter((candidate) => readGuid(candidate.parent_span_id) === spanId)
    .map((child) => buildNode(db, schema, runState, spans, latest, child, nowMs, telemetry));
  return {
    span_id: spanId,
    parent_span_id: readGuid(span.parent_span_id),
    kind: toWireSpanKind(span.kind),
    label: typeof span.label === 'string' ? span.label : '',
    external_reference: span.external_reference ?? null,
    latest_seq: readInt(span.latest_seq, 0),
    received_at: receivedAt,
    freshness: computeFreshness(runState, receivedAt, nowMs, telemetry),
    quality: report === null ? 'unknown' : wireQuality(report.usage?.input_tokens?.quality),
    children_visibility: report === null ? 'unknown' : wireChildrenVisibility(report.children_visibility),
    over_limit: report === null ? false : isReportOverLimit(report),
    latest: report,
    children,
  };
}

export function buildRunTree(db, schema, run, nowMs, telemetry = DEFAULT_TELEMETRY) {
  const runId = readGuid(run.id);
  const spans = runId === null ? [] : loadRunSpans(db, schema, runId);
  const latest = runId === null ? new Map() : loadLatestReports(db, schema, runId);
  const runState = toWireRunState(run.execution_state);
  const rootSpan = spans.find((span) => String(span.kind ?? '').trim().toLowerCase() === 'root');
  const root = rootSpan === undefined
    ? null
    : buildNode(db, schema, runState, spans, latest, rootSpan, nowMs, telemetry);
  return {
    run_id: runId,
    task_id: readGuid(run.task_id),
    agent_id: readGuid(run.agent_id),
    attempt_number: readInt(run.attempt_number, 0),
    execution_state: runState,
    started_at: readTimestamp(run.started_at),
    ended_at: readTimestamp(run.ended_at),
    root,
  };
}

export function buildActiveRunsInto(db, schema, projectId, nowMs, telemetry = DEFAULT_TELEMETRY) {
  if (!hasTable(schema, 'runs') || !hasTable(schema, 'tasks')) return [];
  const runs = loadRunRows(db, schema, projectId)
    .filter((run) => isActiveRunState(run.execution_state))
    .sort((left, right) => {
      const leftAt = readTimestamp(left.started_at) ?? '';
      const rightAt = readTimestamp(right.started_at) ?? '';
      if (leftAt !== rightAt) return leftAt < rightAt ? -1 : 1;
      return compareGuid(left.id, right.id);
    })
    .slice(0, ACTIVE_RUN_LIMIT);
  return runs.map((run) => buildRunTree(db, schema, run, nowMs, telemetry));
}

export { hasColumn, hasTable, readGuid, readInt, readTimestamp, safeParseJson, selectColumns };
