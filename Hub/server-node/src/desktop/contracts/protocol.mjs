/**
 * Desktop protocol constants and opt-in header mapping mirrored from
 * `DesktopProtocol.cs`, `DesktopMessageReceipts.cs`, `AttachmentUploads.cs` and
 * `DesktopEndpointExtensions.cs` at commit 99b367e.
 *
 * Mapping data only: no request parsing, authentication, routing or response mutation.
 */
import {
  ATTACHMENT_UPLOAD_CONSTANTS,
  CONTRACT_VERSION,
  DESKTOP_CONSTANTS,
  MESSAGE_RECEIPT_CONSTANTS,
} from './constants.mjs';
import { deepFreeze } from './freeze.mjs';

export {
  ATTACHMENT_UPLOAD_CONSTANTS,
  CONTRACT_VERSION,
  DESKTOP_CONSTANTS,
  MESSAGE_RECEIPT_CONSTANTS,
};

export const DESKTOP_PROTOCOL = deepFreeze({
  path: DESKTOP_CONSTANTS.Path,
  version: DESKTOP_CONSTANTS.Version,
  contractVersion: CONTRACT_VERSION,
  versionHeader: DESKTOP_CONSTANTS.VersionHeader,
  sessionHeader: DESKTOP_CONSTANTS.SessionHeader,
  clientIdHeader: DESKTOP_CONSTANTS.ClientIdHeader,
  rpcPathTemplate: `${DESKTOP_CONSTANTS.Path}/rpc/{service}`,
  browserPreviewStreamSubprotocol: DESKTOP_CONSTANTS.BrowserPreviewStreamSubprotocol,
});

/** Wire envelope for `POST /desktop/v1/rpc/{service}`; descriptors only. */
export const DESKTOP_RPC_ENVELOPE = deepFreeze({
  pathTemplate: `${DESKTOP_CONSTANTS.Path}/rpc/{service}`,
  requestFields: ['method', 'arguments'],
  methodFormat: 'Name(ClrType,ClrType,...)',
  argumentOrder: 'CLR parameter order with CancellationToken excluded',
});

function coreHeader(id, header, options) {
  return {
    id,
    group: 'desktop',
    header,
    headerConstant: options.headerConstant,
    version: options.version ?? null,
    versionConstant: options.versionConstant ?? null,
    requirement: options.requirement,
    format: options.format ?? 'opaque',
    requiredForPaths: options.requiredForPaths ?? [],
    requiredForMethods: options.requiredForMethods ?? [],
    failureCode: options.failureCode ?? null,
    transportRequirements: options.transportRequirements ?? null,
    failureCodes: options.failureCodes ?? null,
  };
}

/** Headers every desktop request uses for protocol version, session presence and client identity. */
export const CORE_HEADERS = deepFreeze([
  coreHeader('protocol_version', DESKTOP_CONSTANTS.VersionHeader, {
    headerConstant: 'VersionHeader',
    version: DESKTOP_CONSTANTS.Version,
    versionConstant: 'Version',
    requirement: 'required',
    failureCode: 'UNSUPPORTED_CONTRACT_VERSION',
  }),
  coreHeader('session', DESKTOP_CONSTANTS.SessionHeader, {
    headerConstant: 'SessionHeader',
    requirement: 'optional',
    format: 'uuid',
    requiredForPaths: [
      'POST /desktop/v1/session/renew',
      'DELETE /desktop/v1/session',
    ],
    requiredForMethods: [
      'admin:SetForegroundBranchesAsync(System.Guid,System.Collections.Generic.IReadOnlyList`1[System.Guid])',
    ],
  }),
  coreHeader('client_id', DESKTOP_CONSTANTS.ClientIdHeader, {
    headerConstant: 'ClientIdHeader',
    requirement: 'contextual',
    format: 'uuid',
    // The direct test transport is lenient; real deployments authenticate with a stable
    // installation identity. Enrollment is the one route that may omit the header, but a
    // supplied header must match the body's client_id.
    transportRequirements: {
      directTestTransport: 'optional',
      multiTenantGateway: 'required',
      directWorker: 'required_matching_worker',
      enrollment: 'optional_when_omitted_must_match_when_present',
    },
    failureCodes: {
      missingInGateway: 'DESKTOP_UNAUTHORIZED',
      invalidInGateway: 'DESKTOP_UNAUTHORIZED',
      malformedInEnrollment: 'DESKTOP_UNAUTHORIZED',
      mismatchInEnrollment: 'FORBIDDEN',
    },
  }),
]);

function negotiation(id, group, headerConstant, versionConstant, options = {}) {
  const constants = {
    desktop: DESKTOP_CONSTANTS,
    receipts: MESSAGE_RECEIPT_CONSTANTS,
    attachments: ATTACHMENT_UPLOAD_CONSTANTS,
  }[group];
  if (constants === undefined) throw new Error(`Unknown constant group '${group}'.`);

  const header = constants[headerConstant];
  const version = constants[versionConstant];
  if (typeof header !== 'string' || typeof version !== 'string') {
    throw new Error(`Missing ${group}.${headerConstant} or ${group}.${versionConstant}.`);
  }

  return {
    id,
    group,
    header,
    headerConstant,
    version,
    versionConstant,
    metaEntries: options.metaEntries ?? [],
    responseTrims: options.responseTrims ?? [],
    requires: options.requires ?? [],
    behavior: options.behavior ?? null,
    limits: options.limits ?? [],
    versionProperty: options.versionProperty ?? null,
    note: options.note ?? null,
  };
}

/**
 * Every opt-in header outside the three core headers. `metaEntries` are the JSON capability
 * fields `DesktopMeta` clears when the header is absent; `responseTrims` name the response
 * projection suppressed when absent. The table is data for a future Node transport.
 */
export const NEGOTIATED_HEADERS = deepFreeze([
  negotiation('receiver_model_service_tiers', 'desktop', 'ModelServiceTiersHeader', 'ModelServiceTiersVersion', {
    metaEntries: ['receiver_model_service_tiers'],
    responseTrims: ['receiver_model_settings.service_tiers', 'route_model_settings.service_tiers'],
  }),
  negotiation('receiver_native_model_defaults', 'desktop', 'NativeModelDefaultsHeader', 'Version', {
    metaEntries: ['receiver_native_model_defaults'],
    responseTrims: ['receiver_model_settings.native_default', 'route_model_settings.native_default'],
  }),
  negotiation('receiver_background_task_history', 'desktop', 'BackgroundTaskHistoryHeader', 'BackgroundTaskHistoryVersion', {
    metaEntries: ['receiver_background_task_history'],
  }),
  negotiation('receiver_background_task_details', 'desktop', 'BackgroundTaskDetailsHeader', 'Version', {
    metaEntries: ['receiver_background_task_details'],
    responseTrims: ['background_task_history.operation_details'],
  }),
  negotiation('receiver_background_task_targets', 'desktop', 'BackgroundTaskTargetsHeader', 'Version', {
    metaEntries: ['receiver_background_task_targets'],
    responseTrims: ['background_task_history.operation_targets'],
  }),
  negotiation('route_model_session', 'desktop', 'RouteModelSessionHeader', 'Version', {
    responseTrims: ['route_model_settings.session_flags'],
  }),
  negotiation('route_model_applied', 'desktop', 'RouteModelAppliedHeader', 'Version', {
    responseTrims: ['route_model_settings.applied_receipt'],
  }),
  negotiation('conversation_features', 'desktop', 'ConversationFeaturesHeader', 'Version', {
    metaEntries: ['friend_clones', 'interaction_forms', 'receiver_usage_ledger'],
    responseTrims: ['conversation_features.members', 'conversation_features.interactions'],
  }),
  negotiation('branch_workspace', 'desktop', 'BranchWorkspaceHeader', 'Version', {
    responseTrims: ['conversation_branches.workspace'],
  }),
  negotiation('receiver_group_workflows', 'desktop', 'ReceiverGroupWorkflowsHeader', 'Version', {
    responseTrims: [
      'receiver_group_workflow_fields',
    ],
  }),
  negotiation('receiver_directory_v2', 'desktop', 'ReceiverDirectoryV2Header', 'Version', {
    metaEntries: ['receiver_directory_absolute', 'receiver_endpoint_wait'],
  }),
  negotiation('browser_previews', 'desktop', 'BrowserPreviewsHeader', 'Version', {
    metaEntries: ['receiver_browser_previews', 'receiver_web_drafts'],
  }),
  negotiation('browser_preview_stream', 'desktop', 'BrowserPreviewStreamHeader', 'Version', {
    metaEntries: ['receiver_browser_preview_stream'],
    responseTrims: ['browser_preview_stream.flags'],
  }),
  negotiation('unified_extensions', 'desktop', 'UnifiedExtensionsHeader', 'Version', {
    metaEntries: ['unified_extensions', 'message_extension_mentions'],
    responseTrims: ['shared_mcp.enabled_and_version', 'messages.extension_mentions'],
  }),
  negotiation('tool_help', 'desktop', 'ToolHelpHeader', 'Version', {
    metaEntries: ['tool_help'],
  }),
  negotiation('model_mcp_surface', 'desktop', 'ModelMcpSurfaceHeader', 'Version', {
    metaEntries: ['model_mcp_surface'],
  }),
  negotiation('updates', 'desktop', 'UpdatesHeader', 'UpdatesVersion', {
    metaEntries: ['updates'],
  }),
  negotiation('receiver_display_metadata', 'desktop', 'ReceiverDisplayMetadataHeader', 'Version', {
    metaEntries: ['receiver_display_metadata'],
    responseTrims: ['receiver_display_metadata'],
  }),
  negotiation('decision_rule_targets', 'desktop', 'DecisionRuleTargetsHeader', 'Version', {
    responseTrims: ['decision_rules.target_text_and_agent_state'],
  }),
  negotiation('key_vault', 'desktop', 'KeyVaultHeader', 'Version', {
    metaEntries: ['key_vault'],
  }),
  negotiation('key_vault_website_accounts', 'desktop', 'KeyVaultWebsiteAccountsHeader', 'Version', {
    metaEntries: ['key_vault_website_accounts'],
    responseTrims: ['key_vault.website_accounts'],
  }),
  negotiation('message_receipts', 'receipts', 'Header', 'Version', {
    behavior: 'wraps_message_reads',
    versionProperty: MESSAGE_RECEIPT_CONSTANTS.VersionProperty,
    note: 'Wraps MessageView and PageResult<MessageView> responses with desktop_receipt_version.',
  }),
  negotiation('history_cards', 'receipts', 'HistoryCardsHeader', 'Version', {
    requires: ['message_receipts'],
    behavior: 'adds_history_cards',
    note: 'Only adds history_cards for PageResult<MessageView> responses that also opt into receipts.',
  }),
  negotiation('attachment_staging', 'attachments', 'Header', 'Version', {
    metaEntries: ['attachment_staging'],
    limits: [
      'staged_attachments_per_message',
      'staged_attachment_bytes',
      'staged_total_bytes',
      'attachment_upload_ttl_seconds',
    ],
  }),
]);

// Dependencies must point at an earlier entry so effective capabilities resolve in one pass.
{
  const seen = new Set();
  for (const entry of NEGOTIATED_HEADERS) {
    for (const requirement of entry.requires) {
      if (!seen.has(requirement)) {
        throw new Error(`Negotiation '${entry.id}' requires '${requirement}' before it is declared.`);
      }
    }
    seen.add(entry.id);
  }
}

function readHeader(headers, name) {
  if (headers == null || typeof headers !== 'object') return null;
  if (typeof headers.get === 'function') {
    const value = headers.get(name);
    return value === null ? null : String(value);
  }
  const direct = headers[name];
  if (direct !== undefined) return String(direct);
  const lower = name.toLowerCase();
  for (const [key, value] of Object.entries(headers)) {
    if (key.toLowerCase() === lower) return String(value);
  }
  return null;
}

/**
 * Pure header-to-capability mapping. It reports raw opt-in declarations separately from the
 * capabilities that would actually take effect, so callers cannot mistake an ignored header for
 * an enabled feature.
 *
 * Effective rules mirror the C# boundary:
 * - an unsupported/missing `X-HarnessHub-Desktop-Version` rejects the request, so nothing is
 *   effective even when opt-in headers are present;
 * - `history_cards` is only effective when `message_receipts` is also declared and effective.
 *
 * It does not authenticate, route or execute calls.
 */
export function negotiateDesktopHeaders(headers = {}) {
  const version = readHeader(headers, DESKTOP_CONSTANTS.VersionHeader);
  const versionSupported = version === DESKTOP_CONSTANTS.Version;
  const declaredCapabilities = {};
  for (const entry of NEGOTIATED_HEADERS) {
    declaredCapabilities[entry.id] = readHeader(headers, entry.header) === entry.version;
  }

  const effectiveCapabilities = {};
  for (const entry of NEGOTIATED_HEADERS) {
    effectiveCapabilities[entry.id] =
      versionSupported &&
      declaredCapabilities[entry.id] === true &&
      entry.requires.every((requirement) => effectiveCapabilities[requirement] === true);
  }

  const clientId = readHeader(headers, DESKTOP_CONSTANTS.ClientIdHeader);
  return deepFreeze({
    protocolVersion: version,
    versionSupported,
    sessionId: readHeader(headers, DESKTOP_CONSTANTS.SessionHeader),
    clientId,
    clientIdPresent: clientId !== null,
    declaredCapabilities,
    effectiveCapabilities,
  });
}
