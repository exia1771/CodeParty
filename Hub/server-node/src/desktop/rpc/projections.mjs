/**
 * Protocol-level response projections driven by effective negotiated capabilities.
 *
 * Only projections that can be expressed without business DTO definitions are provided:
 * - `meta`: clears `MetaEntriesView` capability fields and attachment-staging limits;
 * - `message` / `message_page`: applies the opt-in desktop message-receipt wrapper.
 *
 * Other C# response trims (branch workspaces, model settings, background task detail, receiver
 * group workflow fields, decision rules, key vault website fields, ...) are not guessed here.
 * A migrated handler must supply an explicit `project` function or remain unwired.
 */
import { MESSAGE_RECEIPT_CONSTANTS } from '../contracts/index.mjs';

const META_FIELDS_BY_CAPABILITY = Object.freeze({
  receiver_model_service_tiers: ['receiver_model_service_tiers'],
  receiver_native_model_defaults: ['receiver_native_model_defaults'],
  receiver_background_task_history: ['receiver_background_task_history'],
  receiver_background_task_details: ['receiver_background_task_details'],
  receiver_background_task_targets: ['receiver_background_task_targets'],
  conversation_features: ['friend_clones', 'interaction_forms', 'receiver_usage_ledger'],
  receiver_directory_v2: ['receiver_directory_absolute', 'receiver_endpoint_wait'],
  browser_previews: ['receiver_browser_previews', 'receiver_web_drafts'],
  browser_preview_stream: ['receiver_browser_preview_stream'],
  unified_extensions: ['unified_extensions', 'message_extension_mentions'],
  tool_help: ['tool_help'],
  model_mcp_surface: ['model_mcp_surface'],
  receiver_display_metadata: ['receiver_display_metadata'],
  key_vault: ['key_vault'],
  key_vault_website_accounts: ['key_vault_website_accounts'],
  attachment_staging: ['attachment_staging'],
});

const ATTACHMENT_LIMITS = Object.freeze([
  'staged_attachments_per_message',
  'staged_attachment_bytes',
  'staged_total_bytes',
  'attachment_upload_ttl_seconds',
]);

/**
 * Apply `DesktopMeta`-equivalent capability clearing to a synthetic or real `MetaView` plain
 * object. Capability values are the effective values from `negotiateDesktopHeaders`.
 */
export function projectMetaCapabilities(result, capabilities = {}) {
  if (result === null || typeof result !== 'object' || Array.isArray(result)) {
    throw new TypeError('projectMetaCapabilities requires a meta object.');
  }

  const projected = { ...result };
  if (projected.entries !== null && typeof projected.entries === 'object' && !Array.isArray(projected.entries)) {
    projected.entries = { ...projected.entries };
    // C# DesktopMeta only sets updates=true when the header is effective; otherwise the business
    // baseline value is preserved (it is not treated as an ordinary disabled capability).
    if (capabilities.updates === true) projected.entries.updates = true;
    for (const [capability, fields] of Object.entries(META_FIELDS_BY_CAPABILITY)) {
      if (capabilities[capability] === true) continue;
      for (const field of fields) {
        if (Object.hasOwn(projected.entries, field)) projected.entries[field] = false;
      }
    }
  }

  if (projected.limits !== null && typeof projected.limits === 'object' && !Array.isArray(projected.limits)) {
    projected.limits = { ...projected.limits };
    if (capabilities.attachment_staging !== true) {
      for (const field of ATTACHMENT_LIMITS) {
        if (Object.hasOwn(projected.limits, field)) projected.limits[field] = 0;
      }
    }
  }

  return projected;
}

/**
 * Apply the optional desktop message-receipt wrapper.
 *
 * `result` is a handler-owned projection input:
 * `{ data, clientMessageIds?, historyCards? }`. `message` never includes history cards;
 * `message_page` includes them only when both receipt capabilities are effective.
 */
export function projectMessageReceipts(result, { capabilities = {}, kind = 'message' } = {}) {
  if (result === null || typeof result !== 'object' || Array.isArray(result)) {
    throw new TypeError('projectMessageReceipts requires a result object.');
  }
  if (!Object.hasOwn(result, 'data')) {
    throw new TypeError('projectMessageReceipts requires a data property.');
  }
  if (kind !== 'message' && kind !== 'message_page') {
    throw new TypeError("kind must be 'message' or 'message_page'.");
  }

  if (capabilities.message_receipts !== true) {
    return result.data;
  }

  const body = {
    [MESSAGE_RECEIPT_CONSTANTS.VersionProperty]: MESSAGE_RECEIPT_CONSTANTS.Version,
    data: result.data,
    client_message_ids: result.clientMessageIds ?? {},
  };
  // C# includes history cards without conversation_features but strips member/step fields.
  // This slice does not implement that InteractionView projection, so it omits the cards rather
  // than leaking fields the old client would not receive.
  if (
    kind === 'message_page' &&
    capabilities.history_cards === true &&
    capabilities.conversation_features === true &&
    result.historyCards !== undefined &&
    result.historyCards !== null
  ) {
    body.history_cards = result.historyCards;
  }
  return body;
}

export const RESPONSE_PROJECTIONS = Object.freeze({
  meta: (result, context) => projectMetaCapabilities(result, context.capabilities),
  message: (result, context) => projectMessageReceipts(result, { ...context, kind: 'message' }),
  message_page: (result, context) => projectMessageReceipts(result, { ...context, kind: 'message_page' }),
});
