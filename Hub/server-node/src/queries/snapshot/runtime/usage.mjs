/**
 * Project-scope usage aggregation matching `UsageAggregation.cs` for `GetSnapshotAsync`
 * (`scope = "project"`, `scope_id = projectId`, `activeOnly = false`).
 */
import { parseScaledAmount12, formatScaledAmount12 } from '../../projects/schema.mjs';
import {
  exactJsonInteger,
  hasTable,
  isKnownQuality,
  loadLatestReports,
  loadRunRows,
  loadRunSpans,
  parseRuntimeReport,
  readGuid,
  readTimestamp,
  wireChildrenVisibility,
  wireCoverage,
  wireQuality,
  toBigInt,
} from './shared.mjs';

const COST_AMOUNT_RE = /^(0|[1-9][0-9]{0,11})(\.[0-9]{1,9})?$/;

function counter(value, quality) {
  return {
    value: toBigInt(value),
    quality: wireQuality(quality),
  };
}

function fromReport(report, children) {
  if (report === null) {
    return {
      inputTokens: counter(null, 'unknown'),
      outputTokens: counter(null, 'unknown'),
      cachedInputTokens: counter(null, 'unknown'),
      reasoningOutputTokens: counter(null, 'unknown'),
      cost: null,
      coverage: 'self',
      childrenVisibility: 'unknown',
      children,
    };
  }
  return {
    inputTokens: counter(report.usage?.input_tokens?.value, report.usage?.input_tokens?.quality),
    outputTokens: counter(report.usage?.output_tokens?.value, report.usage?.output_tokens?.quality),
    cachedInputTokens: counter(report.usage?.cached_input_tokens?.value, report.usage?.cached_input_tokens?.quality),
    reasoningOutputTokens: counter(
      report.usage?.reasoning_output_tokens?.value,
      report.usage?.reasoning_output_tokens?.quality,
    ),
    cost: {
      amount: typeof report.cost?.amount === 'string' ? report.cost.amount : null,
      currency: typeof report.cost?.currency === 'string' ? report.cost.currency : null,
      quality: wireQuality(report.cost?.quality),
      coverage: wireCoverage(report.cost?.coverage),
      childrenVisibility: wireChildrenVisibility(report.children_visibility),
      children: children.map((child) => child.cost),
    },
    coverage: wireCoverage(report.usage?.coverage),
    childrenVisibility: wireChildrenVisibility(report.children_visibility),
    children,
  };
}

/** Build the `UsageNode` tree for one run; returns `{ node, asOf }`. */
function buildUsageNode(db, schema, runId) {
  const spans = loadRunSpans(db, schema, runId);
  if (spans.length === 0) return { node: null, asOf: null };
  const latest = loadLatestReports(db, schema, runId);
  let asOf = null;

  function build(span) {
    const spanId = readGuid(span.id);
    const row = spanId === null ? undefined : latest.get(spanId);
    if (row !== undefined) {
      const received = readTimestamp(row.received_at);
      if (received !== null && (asOf === null || received > asOf)) asOf = received;
    }
    const report = parseRuntimeReport(row?.report_json) ?? parseRuntimeReport(span.latest_report_json);
    const children = spans
      .filter((child) => readGuid(child.parent_span_id) === spanId)
      .map((child) => build(child));
    return fromReport(report, children);
  }

  const rootSpan = spans.find((span) => String(span.kind ?? '').trim().toLowerCase() === 'root');
  return { node: rootSpan === undefined ? null : build(rootSpan), asOf };
}

function unknownMetric() {
  return { value: null, quality: 'unknown', completeness: 'unknown' };
}

function aggregateMetric(node) {
  if (node.coverage === 'subtree') {
    return isKnownQuality(node.quality) && node.value !== null
      ? { value: node.value, quality: node.quality, completeness: 'complete' }
      : unknownMetric();
  }

  const known = isKnownQuality(node.quality) && node.value !== null;
  let sum = known ? node.value : 0n;
  let anyKnown = known;
  let anyEstimated = node.quality === 'estimated';
  let complete = known && node.childrenVisibility === 'complete';

  for (const child of node.children) {
    const result = aggregateMetric(child);
    if (result.value !== null) {
      sum += result.value;
      anyKnown = true;
    }
    if (result.quality === 'estimated') anyEstimated = true;
    if (result.completeness !== 'complete') complete = false;
  }

  return anyKnown
    ? { value: sum, quality: anyEstimated ? 'estimated' : 'reported', completeness: complete ? 'complete' : 'partial' }
    : unknownMetric();
}

function combineMetrics(metrics) {
  if (metrics.length === 0) return unknownMetric();
  let sum = 0n;
  let anyKnown = false;
  let anyEstimated = false;
  let complete = true;
  for (const metric of metrics) {
    if (metric.value === null) {
      complete = false;
      continue;
    }
    sum += metric.value;
    anyKnown = true;
    if (metric.quality === 'estimated') anyEstimated = true;
    if (metric.completeness !== 'complete') complete = false;
  }
  return anyKnown
    ? { value: sum, quality: anyEstimated ? 'estimated' : 'reported', completeness: complete ? 'complete' : 'partial' }
    : unknownMetric();
}

function combineTotal(input, output) {
  if (input.value === null || output.value === null) return unknownMetric();
  const quality = input.quality === 'estimated' || output.quality === 'estimated' ? 'estimated' : 'reported';
  const complete = input.completeness === 'complete' && output.completeness === 'complete';
  return { value: input.value + output.value, quality, completeness: complete ? 'complete' : 'partial' };
}

function projectMetric(node, pick) {
  const value = pick(node);
  return {
    value: value.value,
    quality: value.quality,
    coverage: node.coverage,
    childrenVisibility: node.childrenVisibility,
    children: node.children.map((child) => projectMetric(child, pick)),
  };
}

function collectCost(node, known, state) {
  if (node === null) {
    state.partial = true;
    return;
  }
  if (node.coverage === 'subtree') {
    addCost(node, known, state);
    return;
  }
  addCost(node, known, state);
  if (node.childrenVisibility !== 'complete') state.partial = true;
  for (const child of node.children) collectCost(child, known, state);
}

function addCost(node, known, state) {
  if (
    isKnownQuality(node.quality)
    && typeof node.amount === 'string'
    && typeof node.currency === 'string'
    && COST_AMOUNT_RE.test(node.amount)
  ) {
    known.push({ currency: node.currency, amount: parseScaledAmount12(node.amount), quality: node.quality });
    return;
  }
  state.partial = true;
}

function aggregateCost(roots) {
  const known = [];
  const state = { partial: false };
  for (const root of roots) collectCost(root, known, state);
  const groups = new Map();
  for (const item of known) {
    const group = groups.get(item.currency) ?? { amount: 0n, estimated: false };
    group.amount += item.amount;
    if (item.quality === 'estimated') group.estimated = true;
    groups.set(item.currency, group);
  }
  return [...groups.entries()]
    .sort(([left], [right]) => (left < right ? -1 : left > right ? 1 : 0))
    .map(([currency, group]) => ({
      currency,
      amount: formatScaledAmount12(group.amount),
      quality: group.estimated ? 'estimated' : 'reported',
      completeness: state.partial ? 'partial' : 'complete',
    }));
}

function metricView(metric) {
  return {
    value: exactJsonInteger(metric.value),
    quality: metric.quality,
    completeness: metric.completeness,
  };
}

export function emptyProjectUsage(projectId) {
  return {
    input_tokens: metricView(unknownMetric()),
    output_tokens: metricView(unknownMetric()),
    total_tokens: metricView(unknownMetric()),
    cost_by_currency: [],
    context: null,
    scope: 'project',
    scope_id: projectId,
    as_of: null,
  };
}

function toSummary(aggregate, projectId, asOf) {
  return {
    input_tokens: metricView(aggregate.input),
    output_tokens: metricView(aggregate.output),
    total_tokens: metricView(aggregate.total),
    cost_by_currency: aggregate.costs,
    context: null,
    scope: 'project',
    scope_id: projectId,
    as_of: asOf,
  };
}

export function buildProjectUsageInto(db, schema, projectId) {
  if (!hasTable(schema, 'runs') || !hasTable(schema, 'tasks')) return emptyProjectUsage(projectId);

  const runs = loadRunRows(db, schema, projectId);
  const roots = [];
  let asOf = null;
  for (const run of runs) {
    const runId = readGuid(run.id);
    const { node, asOf: receivedAt } = buildUsageNode(db, schema, runId);
    // A run without spans contributes an unknown entry instead of disappearing from the total.
    roots.push(node ?? fromReport(null, []));
    if (receivedAt !== null && (asOf === null || receivedAt > asOf)) asOf = receivedAt;
  }

  const input = combineMetrics(roots.map((root) => aggregateMetric(projectMetric(root, (node) => node.inputTokens))));
  const output = combineMetrics(roots.map((root) => aggregateMetric(projectMetric(root, (node) => node.outputTokens))));
  const cached = combineMetrics(roots.map((root) => aggregateMetric(projectMetric(root, (node) => node.cachedInputTokens))));
  const reasoning = combineMetrics(
    roots.map((root) => aggregateMetric(projectMetric(root, (node) => node.reasoningOutputTokens))),
  );
  const total = combineTotal(input, output);
  const costs = aggregateCost(roots.map((root) => root.cost));

  return toSummary({ input, output, cached, reasoning, total, costs }, projectId, asOf);
}
