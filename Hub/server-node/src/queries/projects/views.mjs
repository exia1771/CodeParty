/**
 * Exact DTO mappers and Desktop capability projections aligned with
 * `HarnessHub.Contracts` (`HarnessJson` DefaultIgnoreCondition.Never +
 * property-level WhenWritingNull / WhenWritingDefault) and `Projections.cs`.
 */
import { Fail } from '../../contracts/errors.mjs';
import {
  compareOrdinal,
  compareTimestampsAsc,
  EMPTY_GUID,
  formatScaledAmount12,
  guidToN,
  isFinalRunState,
  parseScaledAmount12,
  parseTimestampMs,
  readBool,
  readGuid,
  readInt,
  readStringArrayJson,
  readTimestamp,
  safeParseJson,
  toWireRunState,
  toWireSpanKind,
} from './schema.mjs';

function isPlainObject(value) {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

function isAbsoluteWorkspacePath(path) {
  if (typeof path !== 'string' || path.length === 0) return false;
  if (path.startsWith('/') || path.startsWith('\\\\')) return true;
  if (path.length >= 3 && /^[A-Za-z]$/.test(path[0]) && path[1] === ':' && (path[2] === '\\' || path[2] === '/')) {
    return true;
  }
  return false;
}

/**
 * Map a `teams` row to `TeamView`.
 *
 * @param {Record<string, unknown>} row
 * @returns {Record<string, unknown>}
 */
export function toTeamView(row) {
  return {
    team_id: readGuid(row.id),
    name: row.name,
    created_at: readTimestamp(row.created_at),
    user_call_name: row.user_call_name ?? null,
  };
}

/**
 * Map a `projects` row to `ProjectView`, honoring `[JsonIgnore]` attributes and
 * non-admin connector redactions (`repository` when locked, non-primary `task_history`).
 *
 * @param {Record<string, unknown>} row
 * @param {{
 *   userCallName?: string | null,
 *   messageCount?: number | null,
 *   activeTaskConversationCount?: number,
 *   isAdmin?: boolean,
 *   activeBranchOrdinal?: number | null,
 * }} [context]
 * @returns {Record<string, unknown>}
 */
export function toProjectView(
  row,
  {
    userCallName = null,
    messageCount = 0,
    activeTaskConversationCount = 0,
    isAdmin = true,
    activeBranchOrdinal = null,
  } = {},
) {
  const receiversLocked = readBool(row.receivers_locked, false);
  const rawBranch = readGuid(row.active_branch_id);
  const branchRevision = readInt(row.branch_revision, 0);
  const conversationKind = typeof row.conversation_kind === 'string' && row.conversation_kind.length > 0
    ? row.conversation_kind
    : 'group';

  let repository = row.repository ?? null;
  let taskHistory = row.task_history ?? null;
  if (!isAdmin) {
    if (receiversLocked) repository = null;
    if (taskHistory !== null && activeBranchOrdinal !== 1) taskHistory = null;
  }

  const view = {};
  if (receiversLocked) {
    view.receivers_locked = true;
  }

  view.message_count = messageCount;
  view.switch_harness_on_branch_view = readBool(row.switch_harness_on_branch_view, false);
  view.allow_harness_acceptance_requests = readBool(row.allow_harness_acceptance_requests, true);
  view.active_task_conversation_count = activeTaskConversationCount;
  view.group_project_id = readGuid(row.group_project_id);
  view.root_task_id = readGuid(row.root_task_id);
  view.task_description = row.task_description ?? null;
  view.task_history = taskHistory;
  view.task_directory_unavailable = readBool(row.task_directory_unavailable, false);
  view.task_archived_at = readTimestamp(row.task_archived_at);
  view.notify_unmentioned_members = readBool(row.notify_unmentioned_members, false);
  view.idle_close_minutes = readInt(row.idle_close_minutes, 30);
  view.project_id = readGuid(row.id);
  view.team_id = readGuid(row.team_id);
  view.name = row.name;
  view.user_call_name = userCallName ?? null;
  view.conversation_kind = conversationKind;
  view.direct_agent_id = readGuid(row.direct_agent_id);
  view.repository = repository;
  view.default_branch = row.default_branch ?? null;
  view.avatar_ref = row.avatar_ref ?? null;
  view.dispatch_paused = readBool(row.dispatch_paused, false);
  view.execution_approval = typeof row.execution_approval === 'string' && row.execution_approval.length > 0
    ? row.execution_approval
    : 'not_required';
  view.review_policy = typeof row.review_policy === 'string' && row.review_policy.length > 0
    ? row.review_policy
    : 'flexible';
  view.version = readInt(row.version, 1);
  view.created_at = readTimestamp(row.created_at);
  view.pinned_at = readTimestamp(row.pinned_at);
  view.hidden_at = readTimestamp(row.hidden_at);
  view.archived_at = readTimestamp(row.archived_at);

  if (rawBranch !== null) {
    view.active_branch_id = rawBranch;
  }
  if (branchRevision !== 0) {
    view.branch_revision = branchRevision;
  }

  return view;
}

/**
 * Determine whether a base route (`ProjectMember`) still binds its clone scope branch.
 * Matches `BranchSessions.HasCurrentBinding`.
 *
 * @param {Record<string, unknown>} memberRow
 * @returns {boolean}
 */
export function hasCurrentRouteBinding(memberRow) {
  const scopeBranch = readGuid(memberRow.scope_branch_id);
  const storedBranch = readGuid(memberRow.session_branch_id);
  return !(scopeBranch !== null && storedBranch !== null && scopeBranch !== storedBranch);
}

/**
 * Determine whether a base route session is open (`session_closed_at IS NULL && HasCurrentBinding`).
 *
 * @param {Record<string, unknown>} memberRow
 * @returns {boolean}
 */
export function isRouteSessionOpen(memberRow) {
  return readTimestamp(memberRow.session_closed_at) === null && hasCurrentRouteBinding(memberRow);
}

/**
 * Resolve `BranchSessions.BaseBranch(member, project)`.
 *
 * @param {Record<string, unknown>} memberRow
 * @param {Record<string, unknown>} projectRow
 * @returns {string | null}
 */
export function resolveRouteBaseBranchId(memberRow, projectRow) {
  return readGuid(memberRow.scope_branch_id)
    ?? readGuid(memberRow.session_branch_id)
    ?? readGuid(projectRow.active_branch_id);
}

const EXTENSION_SELECTION_ALLOWED_KEYS = new Set([
  'definition_versions',
  'catalog_version',
  'extension_ids',
]);

/**
 * Normalize stored `ReceiverExtensionSelection` JSON for `WorkspaceView.extensions`.
 * Mirrors C# `ReceiverModelSettingsRules.Read<ReceiverExtensionSelection>` (`HarnessJson.Options`
 * with `UnmappedMemberHandling.Disallow`) and Desktop RPC `422 VALIDATION_ERROR` mapping.
 *
 * @param {unknown} rawJson
 * @returns {Record<string, unknown> | null}
 */
function normalizeExtensionSelection(rawJson) {
  if (rawJson === null || rawJson === undefined) return null;

  let parsed = rawJson;
  if (typeof rawJson === 'string') {
    try {
      parsed = JSON.parse(rawJson);
    } catch {
      throw Fail.validation('The request body is not valid contract JSON.');
    }
  }
  if (parsed === null) return null;
  if (!isPlainObject(parsed)) {
    throw Fail.validation('The request body is not valid contract JSON.');
  }

  for (const key of Object.keys(parsed)) {
    if (!EXTENSION_SELECTION_ALLOWED_KEYS.has(key)) {
      throw Fail.validation('The request body is not valid contract JSON.');
    }
  }

  if (typeof parsed.catalog_version !== 'string' || !Array.isArray(parsed.extension_ids)) {
    throw Fail.validation('The request body is not valid contract JSON.');
  }
  const extensionIds = [];
  for (const id of parsed.extension_ids) {
    if (typeof id !== 'string') {
      throw Fail.validation('The request body is not valid contract JSON.');
    }
    extensionIds.push(id);
  }

  const view = {};
  if (Object.hasOwn(parsed, 'definition_versions') && parsed.definition_versions !== null) {
    if (!isPlainObject(parsed.definition_versions)) {
      throw Fail.validation('The request body is not valid contract JSON.');
    }
    const definitionVersions = {};
    for (const [key, value] of Object.entries(parsed.definition_versions)) {
      if (typeof value !== 'string') {
        throw Fail.validation('The request body is not valid contract JSON.');
      }
      definitionVersions[key] = value;
    }
    view.definition_versions = definitionVersions;
  }

  view.catalog_version = parsed.catalog_version;
  view.extension_ids = extensionIds;
  return view;
}

/**
 * Normalize `ReceiverExtensionReport` inside `ReceiverWorkspaceReport.extensions`.
 *
 * @param {Record<string, unknown>} extensions
 * @returns {Record<string, unknown>}
 */
function normalizeExtensionReport(extensions) {
  return {
    catalog_version: typeof extensions.catalog_version === 'string' ? extensions.catalog_version : '',
    extension_ids: Array.isArray(extensions.extension_ids)
      ? extensions.extension_ids.filter((id) => typeof id === 'string')
      : [],
    state: typeof extensions.state === 'string' ? extensions.state : '',
    error_code: typeof extensions.error_code === 'string' ? extensions.error_code : null,
  };
}

/**
 * Normalize a stored `ReceiverWorkspaceReport` (`workspace_receipt_json` or `state.workspace`).
 *
 * @param {unknown} raw
 * @returns {Record<string, unknown> | null}
 */
export function normalizeWorkspaceReport(raw) {
  const receipt = isPlainObject(raw) ? raw : safeParseJson(raw);
  if (!isPlainObject(receipt) || typeof receipt.state !== 'string') return null;

  const view = {};
  if (isPlainObject(receipt.permission_change)) {
    view.permission_change = normalizePermissionChange(receipt.permission_change);
  }
  if (isPlainObject(receipt.worktree)) {
    view.worktree = {
      path: typeof receipt.worktree.path === 'string' ? receipt.worktree.path : '',
      branch: receipt.worktree.branch ?? null,
      head: receipt.worktree.head ?? null,
    };
  }
  if (typeof receipt.permission_mode === 'string') {
    view.permission_mode = receipt.permission_mode;
  }
  if (isPlainObject(receipt.extensions)) {
    view.extensions = normalizeExtensionReport(receipt.extensions);
  }

  view.generation = readInt(receipt.generation, 0);
  view.request_id = readGuid(receipt.request_id);
  view.state = receipt.state;
  view.actual_path = receipt.actual_path ?? null;
  view.host_name = receipt.host_name ?? null;
  view.path_kind = receipt.path_kind ?? null;
  view.wsl_distro = receipt.wsl_distro ?? null;
  view.error_code = receipt.error_code ?? null;

  const branchId = readGuid(receipt.branch_id);
  if (branchId !== null) view.branch_id = branchId;
  if (typeof receipt.native_history === 'string') view.native_history = receipt.native_history;
  if (typeof receipt.resume_error_code === 'string') view.resume_error_code = receipt.resume_error_code;
  if (typeof receipt.transcript_seeded === 'boolean') view.transcript_seeded = receipt.transcript_seeded;

  return view;
}

function normalizePermissionChange(change) {
  return {
    revision: readInt(change.revision, 0),
    state: typeof change.state === 'string' ? change.state : 'pending',
    permission_mode: typeof change.permission_mode === 'string' ? change.permission_mode : null,
    error_code: typeof change.error_code === 'string' ? change.error_code : null,
  };
}

/**
 * Project desired workspace intent and receipt into `ReceiverWorkspaceView`.
 * Matches `WorkspaceBindings.ToView`.
 *
 * @param {Record<string, unknown>} memberRow
 * @param {Record<string, unknown>} projectRow
 * @returns {Record<string, unknown>}
 */
export function toWorkspaceView(memberRow, projectRow) {
  const generation = readInt(memberRow.session_generation, 0);
  const requestId = readGuid(memberRow.session_request_id);
  const branchId = resolveRouteBaseBranchId(memberRow, projectRow);
  const scopeBranchId = readGuid(memberRow.scope_branch_id);
  const receipt = normalizeWorkspaceReport(memberRow.workspace_receipt_json);

  const desiredPath = requestId !== null
    ? (memberRow.requested_workspace ?? null)
    : readBool(projectRow.receivers_locked, false)
      ? (memberRow.initial_receiver_workspace ?? null)
      : (isAbsoluteWorkspacePath(projectRow.repository) ? projectRow.repository : null);

  const requestedPath = memberRow.session_workspace_override ?? desiredPath ?? null;
  const permissionRevision = readInt(memberRow.permission_revision, 0);
  const permissionMode = typeof memberRow.permission_mode === 'string' && memberRow.permission_mode.length > 0
    ? memberRow.permission_mode
    : null;

  const matches = hasCurrentRouteBinding(memberRow)
    && receipt !== null
    && receipt.generation === generation
    && receipt.request_id === requestId
    && (scopeBranchId === null || receipt.branch_id === undefined || receipt.branch_id === branchId);

  const view = {
    permission_revision: permissionRevision,
  };

  if (permissionRevision !== 0) {
    const receiptChange = isPlainObject(receipt?.permission_change) ? receipt.permission_change : null;
    if (receiptChange && receiptChange.revision === permissionRevision) {
      view.permission_change = receiptChange;
    } else {
      view.permission_change = {
        revision: permissionRevision,
        state: 'pending',
        permission_mode: typeof receipt?.permission_mode === 'string' ? receipt.permission_mode : null,
        error_code: null,
      };
    }
  }

  view.permission_mode = permissionMode ?? 'workspace_write';
  if (permissionMode !== null) {
    view.permission_mode_explicit = true;
  }

  const extensions = normalizeExtensionSelection(memberRow.extension_selection_json);
  if (extensions !== null) {
    view.extensions = extensions;
  }

  view.generation = generation;
  view.request_id = requestId;
  view.requested_path = requestedPath;
  view.history_after_event_seq = readInt(memberRow.history_after_event_seq, 0);
  view.state = matches ? receipt.state : 'pending';
  view.applied = matches ? receipt : null;

  if (branchId !== null) {
    view.branch_id = branchId;
  }
  if (generation !== 0) {
    view.session_mode = typeof memberRow.session_mode === 'string' && memberRow.session_mode.length > 0
      ? memberRow.session_mode
      : 'fresh';
  }

  return view;
}

/**
 * Compute cumulative lifetime cost across `receiver_cost_scopes` using exact
 * fixed-point `10^12` arithmetic matching `AgentLifetimeCosts.Load`.
 *
 * @param {boolean} isArchived
 * @param {Array<Record<string, unknown>>} scopeRows
 * @returns {Record<string, unknown>}
 */
export function toLifetimeCostView(isArchived, scopeRows) {
  const sums = new Map();
  let latestUpdatedAt = null;

  for (const row of scopeRows) {
    const updatedAt = readTimestamp(row.updated_at);
    if (updatedAt !== null && (latestUpdatedAt === null || compareTimestampsAsc(updatedAt, latestUpdatedAt) > 0)) {
      latestUpdatedAt = updatedAt;
    }
    const estimate = safeParseJson(row.estimate_json);
    if (!isPlainObject(estimate) || !Array.isArray(estimate.amounts)) continue;
    for (const item of estimate.amounts) {
      if (!isPlainObject(item) || typeof item.currency !== 'string' || typeof item.amount !== 'string') continue;
      const units = parseScaledAmount12(item.amount);
      sums.set(item.currency, (sums.get(item.currency) ?? 0n) + units);
    }
  }

  const amounts = [...sums.entries()]
    .sort(([left], [right]) => compareOrdinal(left, right))
    .map(([currency, units]) => ({
      currency,
      amount: formatScaledAmount12(units),
    }));

  const hasKnown = amounts.length > 0;
  return {
    estimate: {
      amounts,
      quality: hasKnown ? 'estimated' : 'unknown',
      completeness: hasKnown ? 'partial' : 'unknown',
      source: 'receiver.configured_prices',
      model_id: null,
      pricing_version: null,
    },
    updated_at: scopeRows.length === 0 ? null : latestUpdatedAt,
    is_frozen: isArchived,
  };
}

function normalizeQuotaMeter(meter) {
  if (!isPlainObject(meter)) return meter;
  const view = {
    id: meter.id,
    label: meter.label,
    kind: meter.kind,
    unit: meter.unit,
  };
  if (meter.currency != null) view.currency = meter.currency;
  if (meter.unit_label != null) view.unit_label = meter.unit_label;
  view.remaining = meter.remaining ?? null;
  if (meter.limit != null) view.limit = meter.limit;
  const resetsAt = readTimestamp(meter.resets_at);
  if (resetsAt !== null) view.resets_at = resetsAt;
  if (meter.window_seconds != null) view.window_seconds = readInt(meter.window_seconds);
  if (meter.level != null) view.level = meter.level;
  view.quality = meter.quality;
  const observedAt = readTimestamp(meter.observed_at);
  if (observedAt !== null) view.observed_at = observedAt;
  if (meter.label_key != null) view.label_key = meter.label_key;
  if (meter.label_subject != null) view.label_subject = meter.label_subject;
  return view;
}

function normalizeQuotaSnapshot(raw) {
  const parsed = isPlainObject(raw) ? raw : safeParseJson(raw);
  if (!isPlainObject(parsed)) return null;
  const view = {
    observed_at: readTimestamp(parsed.observed_at),
  };
  if (parsed.plan != null) view.plan = parsed.plan;
  if (parsed.stale_after_seconds != null) view.stale_after_seconds = readInt(parsed.stale_after_seconds);
  view.meters = Array.isArray(parsed.meters) ? parsed.meters.map(normalizeQuotaMeter) : [];
  if (isPlainObject(parsed.error)) {
    view.error = {
      code: parsed.error.code,
      at: readTimestamp(parsed.error.at),
    };
  }
  return view;
}

/**
 * Project non-revoked quota sync rows into `AgentQuotaView`, newest first.
 * Archived agents always receive `{ sources: [] }`.
 *
 * @param {boolean} isArchived
 * @param {Array<{ row: Record<string, unknown>, harnessName: string | null }>} quotaRows
 * @param {Map<string, Record<string, unknown>>} leasesByConnector
 * @param {number} nowMs
 * @returns {{ sources: Array<Record<string, unknown>> }}
 */
export function toQuotaView(isArchived, quotaRows, leasesByConnector, nowMs) {
  if (isArchived || quotaRows.length === 0) {
    return { sources: [] };
  }

  const ordered = [...quotaRows].sort(
    (a, b) => compareTimestampsAsc(readTimestamp(b.row.received_at), readTimestamp(a.row.received_at)),
  );
  const sources = [];
  for (const { row, harnessName } of ordered) {
    const connectorId = readGuid(row.connector_id);
    const snapshot = normalizeQuotaSnapshot(row.snapshot_json);
    if (!connectorId || !snapshot) continue;
    const lease = leasesByConnector.get(connectorId);
    const expiresMs = lease ? parseTimestampMs(lease.lease_expires_at) : null;
    sources.push({
      connector_id: connectorId,
      harness_name: harnessName ?? null,
      live: expiresMs !== null && nowMs < expiresMs,
      received_at: readTimestamp(row.received_at),
      snapshot,
    });
  }
  return { sources };
}

/**
 * Compute runtime session key matching `ReceiverRuntimeSnapshots.Scope`.
 *
 * @param {Record<string, unknown>} memberRow
 * @returns {string | null}
 */
export function computeRuntimeSessionKey(memberRow) {
  if (!readGuid(memberRow.participation_connector_id) || memberRow.session_close_reason === 'branch_deleted') {
    return null;
  }
  const generation = readInt(memberRow.session_generation, 0);
  if (generation === 0) {
    return `legacy-${readInt(memberRow.receiver_routing_revision, 0)}`;
  }
  return guidToN(memberRow.session_request_id);
}

/**
 * Build a minimal `ReceiverRuntime` object preserving normalized timestamps while
 * keeping C# `DefaultIgnoreCondition.Never` shape inside the parsed runtime payload.
 *
 * @param {unknown} raw
 * @returns {Record<string, unknown> | null}
 */
export function parseReceiverRuntime(raw) {
  const parsed = isPlainObject(raw) ? raw : safeParseJson(raw);
  if (!isPlainObject(parsed)) return null;
  const observedAt = readTimestamp(parsed.observed_at);
  const turn = isPlainObject(parsed.turn)
    ? {
        started_at: readTimestamp(parsed.turn.started_at) ?? parsed.turn.started_at ?? null,
        ended_at: readTimestamp(parsed.turn.ended_at) ?? parsed.turn.ended_at ?? null,
        duration_ms: parsed.turn.duration_ms ?? 0,
        outcome: typeof parsed.turn.outcome === 'string' ? parsed.turn.outcome : null,
      }
    : null;
  const tools = isPlainObject(parsed.tools)
    ? {
        calls: parsed.tools.calls ?? null,
        failed: parsed.tools.failed ?? null,
        total_ms: parsed.tools.total_ms ?? null,
        active: isPlainObject(parsed.tools.active)
          ? {
              kind: parsed.tools.active.kind,
              since: readTimestamp(parsed.tools.active.since) ?? parsed.tools.active.since ?? null,
            }
          : null,
        last: isPlainObject(parsed.tools.last)
          ? {
              kind: parsed.tools.last.kind,
              status: parsed.tools.last.status,
              duration_ms: parsed.tools.last.duration_ms ?? null,
            }
          : null,
      }
    : null;
  const runtime = {
    model: parsed.model ?? null,
    reasoning: parsed.reasoning ?? null,
    context: parsed.context ?? null,
    usage: parsed.usage ?? null,
    session_usage: parsed.session_usage ?? null,
    cost_estimates: parsed.cost_estimates ?? null,
    tools,
    turn,
    output_throughput: parsed.output_throughput ?? null,
    observed_at: observedAt ?? parsed.observed_at ?? null,
  };
  return runtime;
}

/**
 * Map a `receiver_runtime_snapshots` row into `ReceiverHistoricalRuntime`.
 *
 * @param {Record<string, unknown> | null | undefined} snapshotRow
 * @param {number} generation
 * @returns {Record<string, unknown> | null}
 */
export function toHistoricalRuntimeView(snapshotRow, generation) {
  if (!snapshotRow) return null;
  const runtime = parseReceiverRuntime(snapshotRow.runtime_json);
  if (!runtime) return null;
  return {
    runtime,
    observed_at: readTimestamp(snapshotRow.observed_at),
    generation,
  };
}

/**
 * Map a `receiver_turn_stops` row into `ReceiverTurnStopView`.
 *
 * @param {Record<string, unknown>} stopRow
 * @param {{ canResume?: boolean, resumeMessageId?: string | null }} [resumeState]
 * @returns {Record<string, unknown>}
 */
export function toTurnStopView(stopRow, { canResume = false, resumeMessageId = null } = {}) {
  const view = {
    request_id: readGuid(stopRow.request_id),
    membership_id: readGuid(stopRow.membership_id),
    connector_id: readGuid(stopRow.connector_id),
    receiver_instance_id: readGuid(stopRow.receiver_instance_id),
    generation: readInt(stopRow.generation, 0),
    execution_id: readGuid(stopRow.execution_id),
    action_id: stopRow.action_id,
    state: stopRow.state,
    requested_at: readTimestamp(stopRow.requested_at),
    completed_at: readTimestamp(stopRow.completed_at),
    error_code: stopRow.error_code ?? null,
  };
  const branchId = readGuid(stopRow.branch_id);
  if (branchId !== null) {
    view.branch_id = branchId;
  }
  view.can_resume = canResume;
  if (resumeMessageId !== null) {
    view.resume_message_id = resumeMessageId;
  }
  return view;
}

/**
 * Check whether the route currently has a valid active turn reported on `state`.
 * Mirrors `ReceiverTurnControls.Active`.
 *
 * @param {Record<string, unknown>} memberRow
 * @param {Record<string, unknown>} reportRow
 * @param {Record<string, unknown> | null | undefined} leaseRow
 * @param {Record<string, unknown> | null} parsedState
 * @param {number} nowMs
 * @returns {Record<string, unknown> | null}
 */
export function resolveActiveTurn(memberRow, reportRow, leaseRow, parsedState, nowMs) {
  if (!isRouteSessionOpen(memberRow) || !reportRow || readTimestamp(reportRow.stopped_at) !== null) {
    return null;
  }
  const reportMembership = readGuid(reportRow.membership_id);
  const memberMembership = readGuid(memberRow.membership_id, EMPTY_GUID);
  const reportConnector = readGuid(reportRow.connector_id);
  const selectedConnector = readGuid(memberRow.participation_connector_id);
  const reportInstance = readGuid(reportRow.receiver_instance_id);
  const leaseInstance = readGuid(leaseRow?.receiver_instance_id);
  const leaseExpiresMs = parseTimestampMs(leaseRow?.lease_expires_at);

  if (
    reportMembership !== memberMembership
    || reportConnector !== selectedConnector
    || !leaseRow
    || !reportInstance
    || leaseInstance !== reportInstance
    || leaseExpiresMs === null
    || nowMs >= leaseExpiresMs
  ) {
    return null;
  }

  if (!isValidReceiverReportState(parsedState) || !isPlainObject(parsedState.active_turn)) return null;
  if (
    readGuid(parsedState.active_turn.execution_id) === null
    || typeof parsedState.active_turn.action_id !== 'string'
    || parseTimestampMs(parsedState.active_turn.started_at) === null
  ) {
    return null;
  }
  if (parsedState.activity !== 'responding' && parsedState.activity !== 'waiting_user') return null;

  const generation = readInt(memberRow.session_generation, 0);
  if (generation > 0) {
    const reportedGen = parsedState.workspace ? readInt(parsedState.workspace.generation, -1) : -1;
    const reportedReq = parsedState.workspace ? readGuid(parsedState.workspace.request_id) : null;
    if (reportedGen !== generation || reportedReq !== readGuid(memberRow.session_request_id)) {
      return null;
    }
  }

  return {
    execution_id: readGuid(parsedState.active_turn.execution_id),
    action_id: parsedState.active_turn.action_id,
    started_at: readTimestamp(parsedState.active_turn.started_at),
  };
}

/**
 * Check whether parsed `receiver_reports.state_json` satisfies C# `ReceiverReportCommand` required properties.
 * Mirrors `JsonSerializer.Deserialize<ReceiverReportCommand>(report.StateJson, StoredStateOptions)` in `QueryService.Receivers.cs` and `ReceiverTurnControls.Read`.
 *
 * @param {unknown} state
 * @returns {boolean}
 */
export function isValidReceiverReportState(state) {
  if (!isPlainObject(state)) return false;
  if (
    readGuid(state.membership_id) === null
    || readGuid(state.installation_id) === null
    || readGuid(state.receiver_instance_id) === null
    || parseTimestampMs(state.instance_started_at) === null
    || typeof state.seq !== 'number'
    || !Number.isInteger(state.seq)
    || typeof state.ttl_seconds !== 'number'
    || !Number.isInteger(state.ttl_seconds)
  ) {
    return false;
  }

  const receiver = state.receiver;
  if (
    !isPlainObject(receiver)
    || !Object.hasOwn(receiver, 'implementation')
    || !Object.hasOwn(receiver, 'implementation_version')
    || !Object.hasOwn(receiver, 'profile_version')
    || !Object.hasOwn(receiver, 'transport')
  ) {
    return false;
  }

  if (!isPlainObject(state.capabilities)) return false;
  for (const cap of Object.values(state.capabilities)) {
    if (!isPlainObject(cap) || !Object.hasOwn(cap, 'state')) {
      return false;
    }
  }

  if (
    typeof state.session !== 'string'
    || typeof state.activity !== 'string'
    || parseTimestampMs(state.activity_since) === null
  ) {
    return false;
  }

  const q = state.queue;
  if (
    !isPlainObject(q)
    || typeof q.queued !== 'number' || !Number.isInteger(q.queued)
    || typeof q.in_flight !== 'number' || !Number.isInteger(q.in_flight)
    || typeof q.waiting_user !== 'number' || !Number.isInteger(q.waiting_user)
    || typeof q.failed !== 'number' || !Number.isInteger(q.failed)
    || typeof q.unknown !== 'number' || !Number.isInteger(q.unknown)
  ) {
    return false;
  }

  return true;
}

function normalizeReceiverIdentity(raw) {
  if (!isPlainObject(raw)) return null;
  return {
    implementation: typeof raw.implementation === 'string' ? raw.implementation : '',
    implementation_version: typeof raw.implementation_version === 'string' ? raw.implementation_version : '',
    profile_id: typeof raw.profile_id === 'string' ? raw.profile_id : null,
    profile_version: typeof raw.profile_version === 'string' ? raw.profile_version : '',
    agent_name: typeof raw.agent_name === 'string' ? raw.agent_name : null,
    agent_version: typeof raw.agent_version === 'string' ? raw.agent_version : null,
    transport: typeof raw.transport === 'string' ? raw.transport : '',
    protocol_version: typeof raw.protocol_version === 'string' ? raw.protocol_version : null,
  };
}

function normalizeReceiverCapabilities(raw) {
  if (!isPlainObject(raw)) return null;
  const result = {};
  for (const [key, value] of Object.entries(raw)) {
    if (!isPlainObject(value)) continue;
    result[key] = {
      state: typeof value.state === 'string' ? value.state : '',
      reason: typeof value.reason === 'string' ? value.reason : null,
    };
  }
  return result;
}

function buildMinimalReceiverStatusView(status, reportRow, { turnStop = null } = {}) {
  return {
    active_turn: null,
    turn_stop: turnStop,
    workspace: null,
    status,
    installation_id: null,
    receiver_instance_id: null,
    instance_started_at: null,
    reported_at: null,
    expires_at: null,
    stopped_at: null,
    receiver: null,
    capabilities: null,
    session: reportRow.session,
    activity: reportRow.activity,
    activity_since: null,
    waiting_interaction_ids: null,
    queue: null,
    last_received_event_seq: null,
    last_handled_event_seq: null,
    last_outcome: null,
    error: null,
    runtime: null,
  };
}

/**
 * Project a `receiver_reports` row + lease + turn stop into `ReceiverStatusView`.
 * Matches `QueryService.Receivers.cs:159-235`.
 *
 * @param {{
 *   reportRow: Record<string, unknown>,
 *   leaseRow: Record<string, unknown> | null | undefined,
 *   memberRow: Record<string, unknown>,
 *   principal: { isAdmin: boolean, connectorId: string | null },
 *   nowMs: number,
 *   turnStopView?: Record<string, unknown> | null,
 * }} params
 * @returns {Record<string, unknown>}
 */
export function toReceiverStatusView({
  reportRow,
  leaseRow,
  memberRow,
  principal,
  nowMs,
  turnStopView = null,
}) {
  const reportInstance = readGuid(reportRow.receiver_instance_id);
  const leaseInstance = readGuid(leaseRow?.receiver_instance_id);
  const holdsLease = Boolean(leaseRow && reportInstance && leaseInstance === reportInstance);
  const expiresAtRaw = holdsLease ? leaseRow.lease_expires_at : reportRow.expires_at;
  const expiresMs = parseTimestampMs(expiresAtRaw);
  const stoppedAt = readTimestamp(reportRow.stopped_at);
  const status = stoppedAt !== null
    ? 'stopped'
    : holdsLease && expiresMs !== null && nowMs < expiresMs
      ? 'live'
      : 'expired';

  const reportConnector = readGuid(reportRow.connector_id);
  const canSeeFull = principal.isAdmin || (principal.connectorId !== null && principal.connectorId === reportConnector);
  if (!canSeeFull) {
    return buildMinimalReceiverStatusView(status, reportRow);
  }

  const state = safeParseJson(reportRow.state_json);
  if (!isValidReceiverReportState(state)) {
    return buildMinimalReceiverStatusView(status, reportRow, { turnStop: turnStopView });
  }

  const workspace = state.workspace ? normalizeWorkspaceReport(state.workspace) : null;
  const activeTurn = resolveActiveTurn(memberRow, reportRow, leaseRow, state, nowMs);
  const generation = readInt(memberRow.session_generation, 0);
  const requestId = readGuid(memberRow.session_request_id);
  const canShowSteered = principal.isAdmin
    && status === 'live'
    && isRouteSessionOpen(memberRow)
    && (generation === 0 || (workspace !== null && workspace.generation === generation && workspace.request_id === requestId))
    && isPlainObject(state.steered_input);

  const view = {};
  if (canShowSteered) {
    view.steered_input = {
      event_id: readGuid(state.steered_input.event_id),
      message_id: readGuid(state.steered_input.message_id),
      received_at: readTimestamp(state.steered_input.received_at),
    };
  }

  view.active_turn = activeTurn;
  view.turn_stop = turnStopView;
  view.workspace = workspace;
  view.status = status;
  view.installation_id = readGuid(reportRow.installation_id);
  view.receiver_instance_id = reportInstance;
  view.instance_started_at = readTimestamp(reportRow.instance_started_at);
  view.reported_at = readTimestamp(reportRow.reported_at);
  view.expires_at = readTimestamp(expiresAtRaw);
  view.stopped_at = stoppedAt;
  view.receiver = normalizeReceiverIdentity(state.receiver);
  view.capabilities = normalizeReceiverCapabilities(state.capabilities);
  view.session = reportRow.session;
  view.activity = reportRow.activity;
  view.activity_since = readTimestamp(state.activity_since);
  view.waiting_interaction_ids = Array.isArray(state.waiting_interaction_ids)
    ? state.waiting_interaction_ids.map((id) => readGuid(id)).filter((id) => id !== null)
    : state.waiting_interaction_ids === null
      ? null
      : [];
  view.queue = isPlainObject(state.queue)
    ? {
        queued: readInt(state.queue.queued, 0),
        in_flight: readInt(state.queue.in_flight, 0),
        waiting_user: readInt(state.queue.waiting_user, 0),
        failed: readInt(state.queue.failed, 0),
        unknown: readInt(state.queue.unknown, 0),
      }
    : null;
  view.last_received_event_seq = state.last_received_event_seq ?? null;
  view.last_handled_event_seq = state.last_handled_event_seq ?? null;
  view.last_outcome = isPlainObject(state.last_outcome)
    ? {
        event_id: readGuid(state.last_outcome.event_id),
        action_id: typeof state.last_outcome.action_id === 'string' ? state.last_outcome.action_id : null,
        outcome: typeof state.last_outcome.outcome === 'string' ? state.last_outcome.outcome : '',
        at: readTimestamp(state.last_outcome.at),
      }
    : null;
  view.error = isPlainObject(state.error)
    ? {
        code: state.error.code,
        at: readTimestamp(state.error.at),
      }
    : null;
  view.runtime = parseReceiverRuntime(reportRow.runtime_json);

  return view;
}

/**
 * Assemble one complete `MemberView` from base DB rows and enrichments.
 *
 * @param {Record<string, unknown>} args
 * @returns {Record<string, unknown>}
 */
export function toMemberView({
  memberRow,
  agentRow,
  activeRunCount,
  receiptRow = null,
  activeConnectorCount = 0,
  connectorLastSeenAt = null,
  roleDisplayName = null,
  workspace = null,
  receiver = null,
  historicalRuntime = null,
  cloneRow = null,
  lifetimeCost = null,
  quota = null,
}) {
  const view = {};

  if (historicalRuntime !== null) {
    view.historical_runtime = historicalRuntime;
  }
  if (cloneRow) {
    const scopeBranch = readGuid(cloneRow.branch_id);
    const sourceAgent = readGuid(cloneRow.source_agent_id);
    if (scopeBranch !== null) view.scope_branch_id = scopeBranch;
    if (sourceAgent !== null) view.source_agent_id = sourceAgent;
    if (cloneRow.start_state != null) view.clone_start_state = cloneRow.start_state;
    if (cloneRow.start_detail != null) view.clone_start_detail = cloneRow.start_detail;
  }

  view.lifetime_cost = lifetimeCost;
  view.quota = quota;
  view.workspace = workspace;
  view.agent_id = readGuid(agentRow.id);
  view.membership_id = readGuid(memberRow.membership_id, EMPTY_GUID);
  view.participation_connector_id = readGuid(memberRow.participation_connector_id);
  view.participation_state = receiptRow?.state ?? null;
  view.participation_context_version = receiptRow?.context_version ?? null;
  view.participation_updated_at = readTimestamp(receiptRow?.updated_at);
  view.receiver = receiver;
  view.name = agentRow.name;
  view.role = agentRow.role ?? '';
  view.responsibilities = agentRow.responsibilities ?? '';
  view.avatar_ref = agentRow.avatar_ref ?? null;
  view.permissions = readStringArrayJson(agentRow.permissions_json);
  view.archived = readBool(agentRow.archived, false);
  view.version = readInt(agentRow.version, 1);
  view.active_run_count = activeRunCount;
  view.joined_at = readTimestamp(memberRow.joined_at);
  view.added_by_principal_id = memberRow.added_by_principal_id ?? null;
  view.connector_last_seen_at = readTimestamp(connectorLastSeenAt);
  view.active_connector_count = activeConnectorCount;
  view.role_display_name = roleDisplayName ?? null;
  view.show_thoughts = readBool(agentRow.show_thoughts, true);

  return view;
}

/**
 * Compute telemetry freshness matching `TelemetryFreshness.Compute`.
 *
 * @param {string} runState
 * @param {string | null} receivedAt
 * @param {number} nowMs
 * @param {{ telemetryStaleSeconds?: number, telemetryUnavailableSeconds?: number }} [options]
 * @returns {'current' | 'stale' | 'unavailable' | 'final' | 'unknown'}
 */
export function computeTelemetryFreshness(runState, receivedAt, nowMs, options = {}) {
  if (isFinalRunState(runState)) return 'final';
  const receivedMs = parseTimestampMs(receivedAt);
  if (receivedMs === null) return 'unknown';

  const staleSeconds = Math.max(1, readInt(options.telemetryStaleSeconds, 30));
  const unavailableSeconds = Math.max(1, readInt(options.telemetryUnavailableSeconds, 90));
  const ageMs = nowMs - receivedMs;
  if (ageMs <= staleSeconds * 1000) return 'current';
  if (ageMs <= unavailableSeconds * 1000) return 'stale';
  return 'unavailable';
}

function wireChildrenVisibility(value) {
  if (typeof value !== 'string') return 'unknown';
  const lower = value.trim().toLowerCase();
  if (lower === 'complete') return 'complete';
  if (lower === 'partial') return 'partial';
  return 'unknown';
}

function wireMetricQuality(value) {
  if (typeof value !== 'string') return 'unknown';
  const lower = value.trim().toLowerCase();
  if (lower === 'reported' || lower === 'estimated' || lower === 'unknown') return lower;
  return 'unknown';
}

function isReportOverLimit(report) {
  if (!isPlainObject(report) || !isPlainObject(report.context)) return false;
  const used = report.context.used_tokens?.value;
  const windowTokens = report.context.window_tokens?.value;
  if (typeof used !== 'number' || typeof windowTokens !== 'number' || windowTokens <= 0) {
    return false;
  }
  return used > windowTokens;
}

/**
 * Map active runs and root telemetry nodes into `MemberStatusView`.
 * Matches `QueryService.Runtime.cs:64-118` and `BuildRunTree`.
 *
 * @param {string} agentId
 * @param {Array<{ runRow: Record<string, unknown>, taskTitle: string, spans: Array<Record<string, unknown>>, latestReports: Map<string, Record<string, unknown>> }>} activeRuns
 * @param {number} nowMs
 * @param {{ telemetryStaleSeconds?: number, telemetryUnavailableSeconds?: number }} [options]
 * @returns {Record<string, unknown>}
 */
export function toMemberStatusView(agentId, activeRuns, nowMs, options = {}) {
  const runs = activeRuns.map(({ runRow, taskTitle, spans, latestReports }) => {
    const rootSpan = spans.find((span) => toWireSpanKind(span.kind) === 'root') ?? null;
    let rootFreshness = 'unknown';
    let rootReceivedAt = null;
    let rootQuality = 'unknown';
    let rootChildrenVisibility = 'unknown';
    let rootOverLimit = false;
    let rootLatest = null;

    if (rootSpan) {
      const spanId = readGuid(rootSpan.id);
      const latestRow = spanId ? latestReports.get(spanId) : null;
      const report = safeParseJson(latestRow?.report_json) ?? safeParseJson(rootSpan.latest_report_json);
      const parsedReport = isPlainObject(report) ? report : null;

      rootReceivedAt = readTimestamp(latestRow?.received_at) ?? null;
      rootFreshness = computeTelemetryFreshness(runRow.execution_state, rootReceivedAt, nowMs, options);
      rootQuality = parsedReport === null ? 'unknown' : wireMetricQuality(parsedReport.usage?.input_tokens?.quality);
      rootChildrenVisibility = parsedReport === null ? 'unknown' : wireChildrenVisibility(parsedReport.children_visibility);
      rootOverLimit = isReportOverLimit(parsedReport);
      rootLatest = parsedReport === null
        ? null
        : {
            ...parsedReport,
            ...(parsedReport.report_id !== undefined ? { report_id: readGuid(parsedReport.report_id) ?? parsedReport.report_id } : {}),
            ...(parsedReport.run_id !== undefined ? { run_id: readGuid(parsedReport.run_id) ?? parsedReport.run_id } : {}),
            ...(parsedReport.span_id !== undefined ? { span_id: readGuid(parsedReport.span_id) ?? parsedReport.span_id } : {}),
            ...(parsedReport.observed_at !== undefined ? { observed_at: readTimestamp(parsedReport.observed_at) ?? parsedReport.observed_at } : {}),
          };
    }

    return {
      run_id: readGuid(runRow.id),
      task_id: readGuid(runRow.task_id),
      task_title: taskTitle ?? '',
      execution_state: toWireRunState(runRow.execution_state),
      freshness: rootFreshness,
      received_at: rootReceivedAt,
      quality: rootQuality,
      children_visibility: rootChildrenVisibility,
      over_limit: rootOverLimit,
      latest: rootLatest,
    };
  });

  return {
    agent_id: agentId,
    active_run_count: runs.length,
    runs,
  };
}

/**
 * Project `ProjectsResult` for Desktop RPC capability negotiation.
 * Matches `DesktopEndpointExtensions` (`ReceiverGroupWorkflows`).
 *
 * @param {{ projects: Array<Record<string, unknown>> }} result
 * @param {Record<string, unknown>} [capabilities]
 * @returns {{ projects: Array<Record<string, unknown>> }}
 */
export function projectDesktopProjectsResult(result, capabilities = {}) {
  if (capabilities?.receiver_group_workflows === true) {
    return result;
  }
  return {
    projects: result.projects.map((project) => {
      if (!Object.hasOwn(project, 'receivers_locked')) return project;
      const copy = { ...project };
      delete copy.receivers_locked;
      return copy;
    }),
  };
}

function projectQuotaMetersWithoutDisplayMetadata(quota) {
  if (!isPlainObject(quota) || !Array.isArray(quota.sources) || quota.sources.length === 0) {
    return quota;
  }
  let changed = false;
  const sources = quota.sources.map((source) => {
    const meters = source?.snapshot?.meters;
    if (!Array.isArray(meters) || meters.length === 0) return source;
    let sourceChanged = false;
    const nextMeters = meters.map((meter) => {
      if (!isPlainObject(meter) || (!Object.hasOwn(meter, 'label_key') && !Object.hasOwn(meter, 'label_subject'))) {
        return meter;
      }
      sourceChanged = true;
      const copy = { ...meter };
      delete copy.label_key;
      delete copy.label_subject;
      return copy;
    });
    if (!sourceChanged) return source;
    changed = true;
    return {
      ...source,
      snapshot: {
        ...source.snapshot,
        meters: nextMeters,
      },
    };
  });
  return changed ? { ...quota, sources } : quota;
}

/**
 * Project `MembersResult` for Desktop RPC capability negotiation.
 * Matches `DesktopEndpointExtensions` (`ReceiverGroupWorkflows`,
 * `ConversationFeatures`, `ReceiverDisplayMetadata`).
 *
 * @param {{ members: Array<Record<string, unknown>> }} result
 * @param {Record<string, unknown>} [capabilities]
 * @returns {{ members: Array<Record<string, unknown>> }}
 */
export function projectDesktopMembersResult(result, capabilities = {}) {
  const allowWorkflows = capabilities?.receiver_group_workflows === true;
  const allowConversationFeatures = capabilities?.conversation_features === true;
  const allowDisplayMetadata = capabilities?.receiver_display_metadata === true;

  if (allowWorkflows && allowConversationFeatures && allowDisplayMetadata) {
    return result;
  }

  return {
    members: result.members.map((member) => {
      const copy = { ...member };
      if (!allowWorkflows) {
        delete copy.historical_runtime;
      }
      if (!allowConversationFeatures) {
        delete copy.scope_branch_id;
        delete copy.source_agent_id;
        delete copy.clone_start_state;
        delete copy.clone_start_detail;
      }
      if (!allowDisplayMetadata && copy.quota !== null && copy.quota !== undefined) {
        copy.quota = projectQuotaMetersWithoutDisplayMetadata(copy.quota);
      }
      return copy;
    }),
  };
}
