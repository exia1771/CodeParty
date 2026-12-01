/**
 * `InteractionView` projection for the desktop message history-card envelope, aligned with
 * `InteractionRules.ToView` and `InteractionRules.StaleReason` for the DB-backed fields.
 *
 * Deliberately out of scope for this read slice (returned as null rather than guessed):
 * native-session `approval_session_state`, `operation` state and `native_ref`. Node has no native
 * approval control channel yet; those fields require bindings this slice does not read.
 */
import {
  readBool,
  readGuid,
  readInt,
  readNullableInt,
  readTimestamp,
  safeParseJson,
} from './schema.mjs';

function parseArray(raw) {
  const parsed = typeof raw === 'string' ? safeParseJson(raw) : raw;
  return Array.isArray(parsed) ? parsed : [];
}

function parseObjectOrNull(raw) {
  const parsed = typeof raw === 'string' ? safeParseJson(raw) : raw;
  return parsed !== null && typeof parsed === 'object' && !Array.isArray(parsed) ? parsed : null;
}

function acceptanceView(raw) {
  const binding = parseObjectOrNull(raw);
  return binding !== null && binding.view !== null && typeof binding.view === 'object' ? binding.view : null;
}

/**
 * @param {Record<string, unknown>} row
 * @param {{
 *   nowMs: number,
 *   stale?: { reason: string, detail: string | null } | null,
 *   isAdmin?: boolean,
 *   operation?: object | null,
 * }} options
 * @returns {object}
 */
export function toInteractionView(row, { stale = null, isAdmin = true, operation = null } = {}) {
  const kind = typeof row.kind === 'string' ? row.kind : 'text';
  const answered = row.state === 'answered';
  const view = {};

  // C# `steps` is `[JsonIgnore(WhenWritingNull)]`; only multi-step cards carry the array.
  if (kind === 'multi_step') {
    view.steps = parseArray(row.steps_json);
  }
  view.body_format = typeof row.body_format === 'string' && row.body_format.length > 0 ? row.body_format : 'plain';
  view.acceptance = acceptanceView(row.acceptance_json);
  view.operation = operation;
  view.approval_options = parseArray(row.approval_options_json);
  view.receiver_context = isAdmin ? parseObjectOrNull(row.receiver_context_json) : null;
  view.approval_session_state = null;
  view.interaction_id = readGuid(row.id);
  view.project_id = readGuid(row.project_id);
  view.message_id = readGuid(row.message_id);
  view.requester_agent_id = readGuid(row.requester_agent_id);
  view.requester_connector_id = readGuid(row.requester_connector_id);
  view.kind = kind;
  view.title = typeof row.title === 'string' ? row.title : '';
  view.body = typeof row.body === 'string' ? row.body : null;
  view.options = parseArray(row.options_json);
  view.min_selections = readNullableInt(row.min_selections);
  view.max_selections = readNullableInt(row.max_selections);
  view.allow_text = readBool(row.allow_text, false);
  view.action = parseObjectOrNull(row.action_json);
  view.task_id = readGuid(row.task_id);
  view.run_id = readGuid(row.run_id);
  view.state = stale === null ? row.state : 'closed';
  view.close_reason = stale === null ? (row.close_reason ?? null) : stale.reason;
  view.close_detail = stale === null ? (row.close_detail ?? null) : stale.detail;
  view.version = readInt(row.version, 1);
  view.created_at = readTimestamp(row.created_at);
  view.expires_at = readTimestamp(row.expires_at);
  view.closed_at = readTimestamp(row.closed_at);
  if (answered && isAdmin) {
    const response = {
      option_ids: parseStringArray(row.response_option_ids_json),
    };
    // C# `step_answers` is omitted unless the card is multi-step.
    if (kind === 'multi_step') {
      response.step_answers = parseArray(row.response_step_answers_json);
    }
    response.approval_option_id = typeof row.response_approval_option_id === 'string'
      ? row.response_approval_option_id
      : null;
    response.decision = typeof row.response_decision === 'string' ? row.response_decision : null;
    response.text = typeof row.response_text === 'string' ? row.response_text : null;
    response.answered_by = typeof row.answered_by === 'string' && row.answered_by.length > 0
      ? row.answered_by
      : 'local_user';
    response.answered_at = readTimestamp(row.answered_at) ?? readTimestamp(row.created_at);
    view.response = orderResponse(response);
  } else {
    view.response = null;
  }
  view.delivery_state = row.delivery_state ?? null;
  view.delivery_detail = row.delivery_detail ?? null;
  view.delivery_updated_at = readTimestamp(row.delivery_updated_at);
  // Only the requesting connector receives the native reference; the desktop user never does.
  view.native_ref = null;
  return view;
}

/**
 * Parse the raw option-id JSON array (option ids are opaque strings, not GUIDs).
 * @param {unknown} raw
 */
function parseStringArray(raw) {
  const parsed = typeof raw === 'string' ? safeParseJson(raw) : raw;
  if (!Array.isArray(parsed)) return [];
  return parsed.filter((item) => typeof item === 'string');
}

/** Keep the C# InteractionResponseView property order for readable diffs/tests. */
function orderResponse(response) {
  const ordered = {};
  if (Object.hasOwn(response, 'step_answers')) ordered.step_answers = response.step_answers;
  ordered.approval_option_id = response.approval_option_id;
  ordered.decision = response.decision;
  ordered.option_ids = response.option_ids;
  ordered.text = response.text;
  ordered.answered_by = response.answered_by;
  ordered.answered_at = response.answered_at;
  return ordered;
}

/**
 * Basic read-time stale evaluation matching C# `InteractionRules.StaleReason` for cards without
 * native bindings or operation contexts. The service supplies the requester/task/run lookups.
 *
 * @param {{
 *   state: string,
 *   expiresAtMs: number | null,
 *   requesterCurrent: boolean,
 *   taskTerminal: boolean | null,
 *   runActive: boolean | null,
 *   nowMs: number,
 * }} facts
 * @returns {{ reason: string, detail: string | null } | null}
 */
export function resolveStaleReason({
  state,
  expiresAtMs,
  requesterCurrent,
  taskTerminal,
  runActive,
  nowMs,
}) {
  if (state !== 'pending') return null;
  if (expiresAtMs !== null && nowMs >= expiresAtMs) return { reason: 'expired', detail: null };
  if (!requesterCurrent) return { reason: 'requester_left', detail: null };
  if (taskTerminal === true) return { reason: 'task_closed', detail: null };
  if (runActive === false) return { reason: 'run_ended', detail: null };
  return null;
}
