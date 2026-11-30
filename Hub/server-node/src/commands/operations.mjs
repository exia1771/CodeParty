import { BUSINESS_LIMITS } from '../contracts/constants.mjs';
import { BUSINESS_ERROR_CODES, BusinessError, Fail } from '../contracts/errors.mjs';
import { normalizeGuidD } from '../tenant/data-directory.mjs';

/**
 * Command operation names aligned with `HarnessHub.Contracts.Commands.CommandOperations`
 * and internal command identifiers in `CommandExecutor.cs`.
 */
export const COMMAND_OPERATIONS = Object.freeze({
  MessagesSend: 'messages.send',
  TasksCreate: 'tasks.create',
  TasksClaim: 'tasks.claim',
  TasksDelegate: 'tasks.delegate',
  RunsStarted: 'runs.started',
  RunsFinish: 'runs.finish',
  RunsMarkUnknown: 'runs.mark_unknown',
  ResourcesRelease: 'resources.release',
  TasksWait: 'tasks.wait',
  TasksAnswer: 'tasks.answer',
  HandoffsPropose: 'handoffs.propose',
  HandoffsResolve: 'handoffs.resolve',
  ArtifactsSubmit: 'artifacts.submit',
  TasksAdoptResult: 'tasks.adopt_result',
  ReviewsRequest: 'reviews.request',
  ReviewsSubmit: 'reviews.submit',
  TasksComplete: 'tasks.complete',
  TasksCancel: 'tasks.cancel',
  TasksRetry: 'tasks.retry',
  InboxAck: 'inbox.ack',
  ConnectionsHeartbeat: 'connections.heartbeat',
  ParticipationReceipt: 'participation.receipt',
  InteractionsCreate: 'interactions.create',
  InteractionsRespond: 'interactions.respond',
  InteractionsWithdraw: 'interactions.withdraw',
  InteractionsDelivery: 'interactions.delivery',
  InteractionsApprovalUse: 'interactions.approval_use',
  InteractionsApprovalFinish: 'interactions.approval_finish',
  InteractionsApprovalRevoke: 'interactions.approval_revoke',
  ProposalsCreate: 'proposals.create',
  ProposalsRevise: 'proposals.revise',
  ProposalsWithdraw: 'proposals.withdraw',
  ProposalsDecide: 'proposals.decide',
  ExecutionsRequest: 'executions.request',
  ExecutionsWithdraw: 'executions.withdraw',
  ExecutionsDecide: 'executions.decide',
  ReceiversReport: 'receivers.report',
  ReceiversThoughts: 'receivers.thoughts',
  ReceiversRenew: 'receivers.renew',
  ReceiversRelease: 'receivers.release',
  SessionTasksSet: 'session_tasks.set',
  SpansCreate: 'spans.create',
  TelemetryReport: 'telemetry.report',
  AdminProjectsArchive: 'admin.projects.archive',
  AdminProjectsRestore: 'admin.projects.restore',
  AdminProjectsPin: 'admin.projects.pin',
  AdminProjectsHide: 'admin.projects.hide',
});

/**
 * Required connector permission per command operation (`CommandExecutor.OperationPermissions`).
 */
export const OPERATION_PERMISSIONS = Object.freeze({
  [COMMAND_OPERATIONS.MessagesSend]: 'messages.send',
  [COMMAND_OPERATIONS.InteractionsCreate]: 'messages.send',
  [COMMAND_OPERATIONS.TasksCreate]: 'tasks.create',
  [COMMAND_OPERATIONS.TasksDelegate]: 'tasks.delegate',
  [COMMAND_OPERATIONS.TasksClaim]: 'runs.execute',
  [COMMAND_OPERATIONS.ReviewsSubmit]: 'reviews.submit',
  [COMMAND_OPERATIONS.ProposalsCreate]: 'tasks.create',
  [COMMAND_OPERATIONS.ProposalsRevise]: 'tasks.create',
  [COMMAND_OPERATIONS.ExecutionsRequest]: 'runs.execute',
  [COMMAND_OPERATIONS.SpansCreate]: 'runs.execute',
  [COMMAND_OPERATIONS.TelemetryReport]: 'runs.execute',
});

/**
 * Operations permitted against archived projects (`CommandExecutor.ArchiveOperations`).
 */
export const ARCHIVE_OPERATIONS = new Set([
  COMMAND_OPERATIONS.AdminProjectsArchive,
  COMMAND_OPERATIONS.AdminProjectsRestore,
]);

/**
 * Operations allowed in a direct conversation (`CommandExecutor.DirectConversationOperations`).
 */
export const DIRECT_CONVERSATION_OPERATIONS = new Set([
  COMMAND_OPERATIONS.AdminProjectsArchive,
  COMMAND_OPERATIONS.AdminProjectsRestore,
  COMMAND_OPERATIONS.AdminProjectsPin,
  COMMAND_OPERATIONS.AdminProjectsHide,
  'admin.receivers.request_session',
  'admin.receivers.request_extensions',
  'admin.receivers.stop_turn',
  'admin.receivers.resume_turn',
  'admin.receivers.retry_event',
  'admin.receivers.permission_mode',
  'admin.branches.permission_default',
  'admin.branches.permission_override',
  'admin.branches.create',
  'admin.branches.switch',
  'admin.branches.rename',
  'admin.branches.delete',
  'admin.branches.update_settings',
  'admin.branches.reopen_sessions',
  'admin.conversation_receiver.set',
  'admin.receivers.route_model_override',
  'admin.friend_clones.create',
  COMMAND_OPERATIONS.MessagesSend,
  COMMAND_OPERATIONS.InboxAck,
  COMMAND_OPERATIONS.ParticipationReceipt,
  COMMAND_OPERATIONS.InteractionsCreate,
  COMMAND_OPERATIONS.InteractionsRespond,
  COMMAND_OPERATIONS.InteractionsWithdraw,
  COMMAND_OPERATIONS.InteractionsDelivery,
  COMMAND_OPERATIONS.InteractionsApprovalUse,
  COMMAND_OPERATIONS.InteractionsApprovalFinish,
  COMMAND_OPERATIONS.InteractionsApprovalRevoke,
  COMMAND_OPERATIONS.ReceiversReport,
  COMMAND_OPERATIONS.ReceiversThoughts,
  COMMAND_OPERATIONS.SessionTasksSet,
]);

const RETIRED_OPERATION_PREFIXES = Object.freeze([
  'tasks.',
  'proposals.',
  'executions.',
  'handoffs.',
  'artifacts.',
  'reviews.',
]);

const WITHDRAWAL_OPERATIONS = new Set([
  COMMAND_OPERATIONS.InteractionsWithdraw,
  COMMAND_OPERATIONS.ProposalsWithdraw,
  COMMAND_OPERATIONS.ExecutionsWithdraw,
]);

const RECEIVER_WAKE_EVENT_TYPES = new Set([
  'receiver.session_requested',
  'receiver.session_closed',
  'receiver.permission_mode_requested',
  'conversation.branch_changed',
]);

export const MAX_ACTION_OUTPUT_INDEX = 50;

/**
 * Enforce retired delegation capability checks (`DelegationRetirement.RequireSupportedOperation`).
 * @param {string} operation
 */
export function requireSupportedCommandOperation(operation) {
  if (typeof operation !== 'string' || operation.length === 0) {
    throw Fail.validation('operation is required.', 'operation');
  }
  for (const prefix of RETIRED_OPERATION_PREFIXES) {
    if (operation.startsWith(prefix)) {
      throw new BusinessError(
        BUSINESS_ERROR_CODES.UnsupportedCapability,
        'Delegation workflows are no longer supported.',
      );
    }
  }
}

/**
 * Enforce retired delegation interaction kinds (`DelegationRetirement.RequireSupportedInteraction`).
 * Public callers (`interactions.create`) reject `kind === 'task_acceptance'` with `422 UNSUPPORTED_CAPABILITY`.
 * @param {string} operation
 * @param {unknown} payload
 */
export function requireSupportedPublicCommandRequest(operation, payload) {
  requireSupportedCommandOperation(operation);
  if (
    operation === COMMAND_OPERATIONS.InteractionsCreate &&
    payload &&
    typeof payload === 'object' &&
    payload.kind === 'task_acceptance'
  ) {
    throw new BusinessError(
      BUSINESS_ERROR_CODES.UnsupportedCapability,
      'Delegation workflows are no longer supported.',
    );
  }
}

/**
 * Validate `idempotency_key` matching `CommandValidation.IdempotencyKey`:
 * 1..128 visible ASCII characters (`0x21..0x7E`, no whitespace or control characters).
 * @param {unknown} key
 * @returns {string}
 */
export function validateIdempotencyKey(key) {
  if (typeof key !== 'string' || key.length === 0 || key.length > BUSINESS_LIMITS.maxIdempotencyKeyLength) {
    throw Fail.validation(
      `idempotency_key must be 1-${BUSINESS_LIMITS.maxIdempotencyKeyLength} visible ASCII characters.`,
      'idempotency_key',
    );
  }
  for (let i = 0; i < key.length; i += 1) {
    const code = key.charCodeAt(i);
    if (code < 0x21 || code > 0x7e) {
      throw Fail.validation(
        `idempotency_key must be 1-${BUSINESS_LIMITS.maxIdempotencyKeyLength} visible ASCII characters.`,
        'idempotency_key',
      );
    }
  }
  return key;
}

/**
 * Parse canonical `act:{action_id}:{n}` output index (1..50, no leading zeros) matching
 * `ActionOutputs.OutputIndex`. Returns `null` for non-matching keys.
 * @param {string} key
 * @param {string} prefix
 * @returns {number | null}
 */
export function parseActionOutputIndex(key, prefix) {
  if (typeof key !== 'string' || typeof prefix !== 'string' || !key.startsWith(prefix)) {
    return null;
  }
  const suffix = key.slice(prefix.length);
  if (!/^[1-9]\d?$/.test(suffix)) {
    return null;
  }
  const n = Number.parseInt(suffix, 10);
  if (n < 1 || n > MAX_ACTION_OUTPUT_INDEX || String(n) !== suffix) {
    return null;
  }
  return n;
}

/**
 * Determine whether an action counts as a public reply (`ActionOutputs.CountsAsReply`).
 * @param {string} operation
 * @returns {boolean}
 */
export function countsAsActionReply(operation) {
  return !WITHDRAWAL_OPERATIONS.has(operation);
}

/**
 * Map a committed command output to `(entity_kind, entity_id)` for `commands` persistence,
 * matching `ActionOutputs.Describe` (`Hub/server/HarnessHub.Application/Commands/ActionOutputs.cs`).
 * @param {string} operation
 * @param {unknown} data
 * @returns {{ kind: string, id: string } | null}
 */
export function describeActionOutput(operation, data) {
  if (!data || typeof data !== 'object') {
    return null;
  }
  const obj = /** @type {Record<string, unknown>} */ (data);
  let spec = null;

  switch (operation) {
    case COMMAND_OPERATIONS.MessagesSend:
      spec = { kind: 'message', field: 'message_id' };
      break;
    case COMMAND_OPERATIONS.TasksCreate:
    case COMMAND_OPERATIONS.TasksDelegate:
    case COMMAND_OPERATIONS.TasksClaim:
    case COMMAND_OPERATIONS.TasksComplete:
    case COMMAND_OPERATIONS.TasksCancel:
    case COMMAND_OPERATIONS.TasksRetry:
      spec = { kind: 'task', field: 'task_id' };
      break;
    case COMMAND_OPERATIONS.TasksWait:
    case COMMAND_OPERATIONS.TasksAnswer:
      spec = { kind: 'task_wait', field: 'wait_id' };
      break;
    case COMMAND_OPERATIONS.HandoffsPropose:
    case COMMAND_OPERATIONS.HandoffsResolve:
      spec = { kind: 'handoff', field: 'handoff_id' };
      break;
    case COMMAND_OPERATIONS.ArtifactsSubmit:
    case COMMAND_OPERATIONS.TasksAdoptResult:
      spec = { kind: 'artifact', field: 'artifact_id' };
      break;
    case COMMAND_OPERATIONS.ReviewsRequest:
    case COMMAND_OPERATIONS.ReviewsSubmit:
      spec = { kind: 'review', field: 'review_id' };
      break;
    case COMMAND_OPERATIONS.InteractionsCreate:
    case COMMAND_OPERATIONS.InteractionsWithdraw:
      spec = { kind: 'interaction', field: 'interaction_id' };
      break;
    case COMMAND_OPERATIONS.ProposalsCreate:
    case COMMAND_OPERATIONS.ProposalsRevise:
    case COMMAND_OPERATIONS.ProposalsWithdraw:
      spec = { kind: 'proposal', field: 'proposal_id' };
      break;
    case COMMAND_OPERATIONS.ExecutionsRequest:
    case COMMAND_OPERATIONS.ExecutionsWithdraw:
      spec = { kind: 'execution_approval', field: 'approval_id' };
      break;
    default:
      return null;
  }

  const normalizedId = normalizeGuidD(obj[spec.field]);
  if (!normalizedId) {
    return null;
  }
  return { kind: spec.kind, id: normalizedId };
}

/**
 * Determine whether post-commit notifications should wake `EventNotifier.ReceiverWorkspaceChannel`
 * (`CommandExecutor.cs:356-359`).
 * @param {string} operation
 * @param {ReadonlyArray<{ type: string }>} events
 * @returns {boolean}
 */
export function shouldWakeReceiverWorkspaceChannel(operation, events) {
  if (operation.startsWith('admin.') || operation === COMMAND_OPERATIONS.ReceiversRelease) {
    return true;
  }
  return events.some(
    (event) =>
      RECEIVER_WAKE_EVENT_TYPES.has(event.type) ||
      event.type.startsWith('project.member_'),
  );
}
