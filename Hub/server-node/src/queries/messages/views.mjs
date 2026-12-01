/**
 * `MessageView` / `MessageAttachmentView` projections aligned with
 * `Hub/shared/HarnessHub.Contracts/Queries/QueryDtos.cs` and `Projections.ToView(Message)`.
 */
import { RawJsonNumber } from '../../contracts/json.mjs';
import {
  EMPTY_GUID,
  readGuid,
  readGuidArray,
  readNullableInt,
  readTimestamp,
  safeParseJson,
} from './schema.mjs';

/**
 * Keep `long` byte sizes exact. Values beyond IEEE-754's safe integer range become raw JSON
 * numeric tokens so the desktop writer can emit C#'s exact decimal literal instead of rounding.
 * @param {unknown} value
 * @returns {number | RawJsonNumber}
 */
function exactInteger(value) {
  if (typeof value === 'bigint') {
    const numeric = Number(value);
    return Number.isSafeInteger(numeric) && BigInt(numeric) === value
      ? numeric
      : new RawJsonNumber(value.toString());
  }
  if (typeof value === 'number' && Number.isSafeInteger(value)) return value;
  if (typeof value === 'string' && /^-?\d+$/.test(value)) return new RawJsonNumber(value);
  return 0;
}

/**
 * @param {Record<string, unknown>} row
 * @returns {object}
 */
export function toAttachmentView(row) {
  return {
    attachment_id: readGuid(row.id),
    kind: typeof row.kind === 'string' ? row.kind : 'file',
    name: typeof row.name === 'string' ? row.name : '',
    media_type: typeof row.media_type === 'string' ? row.media_type : '',
    byte_size: exactInteger(row.byte_size),
    width: readNullableInt(row.width),
    height: readNullableInt(row.height),
    storage_ref: typeof row.storage_ref === 'string' ? row.storage_ref : '',
  };
}

function readExtensionMentions(raw) {
  if (typeof raw !== 'string' || raw.length === 0) return null;
  const parsed = safeParseJson(raw);
  return Array.isArray(parsed) ? parsed : null;
}

/**
 * @param {Record<string, unknown>} row
 * @param {{
 *   authorName?: string | null,
 *   replyCount?: number,
 *   lastReplyAt?: string | null,
 *   attachments?: Record<string, unknown>[],
 *   hasBranchColumn?: boolean,
 * }} [context]
 * @returns {object}
 */
export function toMessageView(row, {
  authorName = null,
  replyCount = 0,
  lastReplyAt = null,
  attachments = [],
  hasBranchColumn = true,
} = {}) {
  const messageId = readGuid(row.id);
  const parentMessageId = readGuid(row.parent_message_id);
  const view = {
    message_id: messageId,
    project_id: readGuid(row.project_id),
    parent_message_id: parentMessageId,
    reply_to_message_id: readGuid(row.reply_to_message_id),
    // ParentMessageId is the flattened thread root; a top-level message is its own thread.
    thread_id: parentMessageId ?? messageId,
    task_id: readGuid(row.task_id),
    author_principal_id: typeof row.author_principal_id === 'string' ? row.author_principal_id : '',
    author_agent_id: readGuid(row.author_agent_id),
  };
  if (typeof row.author_connector_name === 'string' && row.author_connector_name.length > 0) {
    view.author_connector_name = row.author_connector_name;
  }
  view.author_name = authorName ?? null;
  view.kind = typeof row.kind === 'string' && row.kind.length > 0 ? row.kind : 'text';
  view.body = typeof row.body === 'string' ? row.body : '';
  view.interaction_id = readGuid(row.interaction_id);
  view.proposal_id = readGuid(row.proposal_id);
  view.execution_approval_id = readGuid(row.execution_approval_id);
  view.mentions = readGuidArray(row.mentions_json);
  view.reply_count = replyCount;
  view.last_reply_at = lastReplyAt;
  view.attachments = attachments.map(toAttachmentView);
  view.created_at = readTimestamp(row.created_at);
  if (hasBranchColumn) {
    // Domain `Message.BranchId` is a non-nullable Guid; legacy rows persist '' and serialize as
    // Guid.Empty rather than being omitted (only the DTO property is nullable).
    view.branch_id = readGuid(row.branch_id) ?? EMPTY_GUID;
  }
  const contextBranchIds = readGuidArray(row.context_branch_ids_json);
  if (contextBranchIds.length > 0) {
    view.context_branch_ids = contextBranchIds;
  }
  const extensionMentions = readExtensionMentions(row.extension_mentions_json);
  if (extensionMentions !== null) {
    view.extension_mentions = extensionMentions;
  }
  return view;
}
