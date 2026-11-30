/**
 * Worker-side desktop worker composition: mount the fixed desktop HTTP adapter on the storage
 * worker host and derive probe metadata from real contract constants, storage readiness and the
 * worker-bound tenant identity.
 *
 * Only capabilities this slice actually serves are advertised. It does not create business
 * handlers, MCP/event routes or fake probe data.
 */
import { BUSINESS_LIMITS, CONTRACT_INFO } from '../../contracts/constants.mjs';
import { BusinessError, BUSINESS_ERROR_CODES } from '../../contracts/errors.mjs';
import { normalizeGuidD } from '../../tenant/index.mjs';
import { DESKTOP_CONSTANTS } from '../contracts/index.mjs';
import {
  createDesktopHttpAdapter,
  createDesktopSessionRegistry,
} from '../http/index.mjs';

// Complete `MetaEntriesView` field set from `IMetaQuery.cs`; all are false unless this worker
// actually serves the corresponding capability.
const CAPABILITY_FIELDS = Object.freeze([
  'updates',
  'delegation_retired',
  'receiver_workspace_resources',
  'receiver_browser_previews',
  'receiver_browser_preview_stream',
  'receiver_web_drafts',
  'receiver_shared_mcp',
  'receiver_extensions',
  'unified_extensions',
  'message_extension_mentions',
  'tool_help',
  'model_mcp_surface',
  'task_acceptance_cards',
  'interaction_markdown',
  'receiver_model_settings',
  'receiver_route_model_overrides',
  'receiver_branch_model_overrides',
  'receiver_model_service_tiers',
  'receiver_native_model_defaults',
  'conversation_branches',
  'interaction_operation_approvals',
  'interaction_approval_scopes',
  'receiver_workspaces',
  'conversation_receiver_routing',
  'receiver_worktrees',
  'receiver_work_file_worktrees',
  'receiver_workspace_intents',
  'receiver_workspace_events',
  'task_conversations',
  'receiver_turn_controls',
  'receiver_event_retries',
  'receiver_work',
  'receiver_work_unplanned_activity',
  'session_permission_modes',
  'branch_permission_settings',
  'branch_permission_unified',
  'turn_steering',
  'receiver_background_tasks',
  'receiver_background_task_history',
  'receiver_background_task_details',
  'receiver_background_task_targets',
  'branch_sessions',
  'session_tasks',
  'http',
  'mcp',
  'a2a',
  'event_stream',
  'receiver_reports',
  'message_lookup',
  'action_outputs',
  'receiver_discovery',
  'receiver_runtime',
  'receiver_session_usage',
  'receiver_runtime_v2',
  'receiver_output_throughput',
  'receiver_output_throughput_checkpoints',
  'receiver_output_throughput_call',
  'receiver_cost_estimates',
  'receiver_lifetime_costs',
  'receiver_usage_ledger',
  'receiver_endpoint_profiles',
  'receiver_directory_verify',
  'receiver_directory_absolute',
  'receiver_endpoint_wait',
  'friend_clones',
  'interaction_forms',
  'receiver_model_providers',
  'receiver_quotas',
  'receiver_thoughts',
  'receiver_upstream_errors',
  'message_attachments',
  'attachment_staging',
  'receiver_message_attachments',
  'receiver_display_metadata',
  'key_vault',
  'key_vault_website_accounts',
  'live_permission_modes',
]);

// `delegation_retired` is a product-semantics marker, not a callable capability. `http` means
// only this desktop worker's HTTPS transport; it does not claim the full business HTTP API.
const IMPLEMENTED_CAPABILITIES = new Set(['delegation_retired', 'http']);

/** Frozen capability map exposed for tests/diagnostics. */
export const DESKTOP_WORKER_CAPABILITIES = Object.freeze(
  Object.fromEntries(CAPABILITY_FIELDS.map((field) => [field, IMPLEMENTED_CAPABILITIES.has(field)])),
);

function timestamp(now) {
  const value = now();
  const date = value instanceof Date ? value : new Date(value);
  if (Number.isNaN(date.getTime())) throw new TypeError('now() must return a valid time.');
  return date.toISOString();
}

function workerLimits(commandBodyBytes) {
  return {
    page_default: BUSINESS_LIMITS.defaultPageSize,
    page_max: BUSINESS_LIMITS.maxPageSize,
    team_members: BUSINESS_LIMITS.teamMembers,
    active_runs_per_project: BUSINESS_LIMITS.activeRunsPerProject,
    root_task_descendants: BUSINESS_LIMITS.rootTaskDescendants,
    span_depth: BUSINESS_LIMITS.spanDepth,
    spans_per_run: BUSINESS_LIMITS.spansPerRun,
    command_body_bytes: commandBodyBytes,
    // No attachment or branch endpoints are mounted on this worker.
    attachment_bytes: 0,
    inline_attachment_bytes: 0,
    attachments_per_message: 0,
    staged_attachments_per_message: 0,
    staged_attachment_bytes: 0,
    staged_total_bytes: 0,
    attachment_upload_ttl_seconds: 0,
    context_branches_per_message: 0,
    branch_context_chars: 0,
  };
}

/**
 * Build the real worker `MetaView`. Calls storage readiness for the instance id and fails if the
 * tenant storage is not ready, rather than advertising a fake probe.
 *
 * @param {{ storage: { getReadiness: (options?: { probe?: boolean }) => Promise<object> }, now?: () => number | Date, maxBodyBytes?: number }} options
 */
export async function buildWorkerMeta({ storage, now = Date.now, maxBodyBytes = BUSINESS_LIMITS.commandBodyBytes }) {
  if (storage === null || typeof storage !== 'object' || typeof storage.getReadiness !== 'function') {
    throw new TypeError('A tenant storage runtime is required for the desktop probe.');
  }
  if (!Number.isSafeInteger(maxBodyBytes) || maxBodyBytes <= 0) {
    throw new TypeError('maxBodyBytes must be a positive integer.');
  }
  const readiness = await storage.getReadiness({ probe: true });
  if (!readiness || readiness.ready !== true) {
    throw new BusinessError(
      BUSINESS_ERROR_CODES.InternalError,
      'The tenant storage is not ready for a desktop probe.',
    );
  }
  const hubInstanceId = normalizeGuidD(readiness.hub_instance_id);
  if (hubInstanceId === null) {
    throw new BusinessError(
      BUSINESS_ERROR_CODES.InternalError,
      'The tenant storage readiness did not provide a valid hub instance id.',
    );
  }

  return {
    product_name: CONTRACT_INFO.productName,
    application_version: CONTRACT_INFO.applicationVersion,
    contract_version: CONTRACT_INFO.version,
    hub_instance_id: hubInstanceId,
    server_time: timestamp(now),
    entries: DESKTOP_WORKER_CAPABILITIES,
    limits: workerLimits(maxBodyBytes),
    ui_capabilities: [],
    protocol_support: [],
  };
}

/** Build the real `ApplicationInfo` for this worker build. */
export function buildWorkerApplicationInfo() {
  return {
    product_name: CONTRACT_INFO.productName,
    contract_version: CONTRACT_INFO.version,
  };
}

/**
 * Create the `startStorageWorkerHost` onRequest hook. The worker host has already authenticated
 * the distribution key and bound tenant/client ids; this hook mounts only `/desktop/v1` and never
 * derives identity from request headers.
 *
 * @param {{
 *   dispatcher: { dispatchRaw: Function },
 *   sessions?: ReturnType<typeof createDesktopSessionRegistry>,
 *   maxBodyBytes?: number,
 *   now?: () => number | Date,
 * }} options
 */
export function createDesktopWorkerOnRequest({
  dispatcher,
  sessions = createDesktopSessionRegistry(),
  maxBodyBytes,
  now = Date.now,
} = {}) {
  if (dispatcher === null || typeof dispatcher !== 'object' || typeof dispatcher.dispatchRaw !== 'function') {
    throw new TypeError('A fixed desktop RPC dispatcher is required.');
  }

  return async function onRequest(request, response, workerContext) {
    const pathname = (request.url ?? '/').split('?', 1)[0];
    if (pathname !== DESKTOP_CONSTANTS.Path && !pathname.startsWith(`${DESKTOP_CONSTANTS.Path}/`)) {
      return false;
    }

    // `updates` is the one meta capability the generic desktop projection force-enables when
    // negotiated. This worker has no update/event endpoint, so ignore that opt-in rather than
    // advertising a capability it cannot serve.
    delete request.headers[DESKTOP_CONSTANTS.UpdatesHeader.toLowerCase()];

    const identity = {
      tenantId: workerContext?.tenantId,
      clientId: workerContext?.clientId,
    };
    const storage = workerContext?.storage;
    const adapter = createDesktopHttpAdapter({
      dispatcher,
      sessions,
      ...(maxBodyBytes === undefined ? {} : { maxBodyBytes }),
      authorize: () => identity,
      getMeta: () => buildWorkerMeta({ storage, now, maxBodyBytes }),
      getApplicationInfo: () => buildWorkerApplicationInfo(),
    });
    await adapter.handleRequest(request, response);
    return true;
  };
}

export { CAPABILITY_FIELDS };
