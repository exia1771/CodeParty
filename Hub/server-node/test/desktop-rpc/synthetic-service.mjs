/**
 * Reusable synthetic desktop service handlers for `node:test` wiring.
 *
 * These handlers are test doubles only. They show the handler contract and exercise primitive
 * binding/response projections; they are not migrated business services.
 */
import {
  createBinderRegistry,
  createDesktopRpcDispatcher,
} from '../../src/desktop/rpc/index.mjs';

const MESSAGE_ID = '11111111-1111-1111-1111-111111111111';
const PROJECT_ID = '22222222-2222-2222-2222-222222222222';
const PAGE_MESSAGE_ID = '33333333-3333-3333-3333-333333333333';

function metaView() {
  return {
    product_name: 'Code Party',
    entries: {
      updates: true,
      receiver_model_service_tiers: true,
      receiver_native_model_defaults: true,
      receiver_background_task_history: true,
      receiver_background_task_details: true,
      receiver_background_task_targets: true,
      friend_clones: true,
      interaction_forms: true,
      receiver_usage_ledger: true,
      receiver_directory_absolute: true,
      receiver_endpoint_wait: true,
      receiver_browser_previews: true,
      receiver_web_drafts: true,
      receiver_display_metadata: true,
      receiver_browser_preview_stream: true,
      unified_extensions: true,
      message_extension_mentions: true,
      tool_help: true,
      model_mcp_surface: true,
      receiver_display_metadata: true,
      key_vault: true,
      key_vault_website_accounts: true,
      attachment_staging: true,
    },
    limits: {
      staged_attachments_per_message: 4,
      staged_attachment_bytes: 1024,
      staged_total_bytes: 2048,
      attachment_upload_ttl_seconds: 3600,
      page_max: 50,
    },
  };
}

/**
 * Build a dispatcher with deterministic synthetic handlers and a call log.
 *
 * @param {{ extraHandlers?: object[], binders?: object }} [options]
 */
export function createSyntheticDesktopHarness({ extraHandlers = [], binders = createBinderRegistry() } = {}) {
  const calls = [];

  const handlers = [
    {
      service: 'queries',
      methodKey: 'GetProjectsAsync(System.Boolean)',
      handle(args, context) {
        calls.push({ method: 'GetProjectsAsync', args, context });
        return {
          projects: [],
          include_task_conversations: args[1],
          request_id: context.requestId,
        };
      },
    },
    {
      service: 'queries',
      methodKey: 'GetMessageAsync(System.Guid,System.Guid)',
      response: 'message',
      handle(args) {
        calls.push({ method: 'GetMessageAsync', args });
        return {
          data: { message_id: args[1], body: 'synthetic message' },
          clientMessageIds: { [args[1]]: 'client-synthetic' },
        };
      },
    },
    {
      service: 'queries',
      methodKey: 'GetMessagesAsync(System.Guid,System.String,System.Nullable`1[System.Guid])',
      response: 'message_page',
      handle(args) {
        calls.push({ method: 'GetMessagesAsync', args });
        const data = { items: [{ message_id: PAGE_MESSAGE_ID, body: 'synthetic page message' }] };
        return {
          data,
          clientMessageIds: { [PAGE_MESSAGE_ID]: 'client-page' },
          historyCards: { [PAGE_MESSAGE_ID]: { card: 'synthetic' } },
        };
      },
    },
    {
      service: 'queries',
      methodKey: 'GetInboxAsync(System.Guid,System.Int64)',
      handle(args) {
        calls.push({ method: 'GetInboxAsync', args });
        return { after: args[1] };
      },
    },
    {
      service: 'meta',
      methodKey: 'GetMeta()',
      response: 'meta',
      handle() {
        calls.push({ method: 'GetMeta', args: [] });
        return metaView();
      },
    },
    {
      service: 'admin',
      methodKey: 'SetForegroundBranchesAsync(System.Guid,System.Collections.Generic.IReadOnlyList`1[System.Guid])',
      handle(args) {
        calls.push({ method: 'SetForegroundBranchesAsync', args });
      },
    },
  ];

  const dispatcher = createDesktopRpcDispatcher({
    handlers: [...handlers, ...extraHandlers],
    binders,
  });

  return { dispatcher, calls, binders, metaView, ids: { MESSAGE_ID, PROJECT_ID, PAGE_MESSAGE_ID } };
}

export const SYNTHETIC_IDS = Object.freeze({ MESSAGE_ID, PROJECT_ID, PAGE_MESSAGE_ID });
