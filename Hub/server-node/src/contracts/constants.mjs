/**
 * Shared Hub wire constants aligned with `Hub/shared/HarnessHub.Contracts` and `Hub/server/HarnessHub.Domain`.
 */

export const CONTRACT_INFO = Object.freeze({
  version: '1.0',
  productName: 'Code Party',
  legacyProductName: 'The Dialogues To Come',
  applicationVersion: '0.2.0',
});

export const BUSINESS_LIMITS = Object.freeze({
  maxTitleLength: 200,
  maxNameLength: 80,
  maxBodyLength: 32_000,
  maxAcceptanceItems: 20,
  maxIdempotencyKeyLength: 128,
  maxClientMessageIdLength: 128,
  defaultPageSize: 50,
  maxPageSize: 100,
  teamMembers: 16,
  activeRunsPerProject: 16,
  rootTaskDescendants: 500,
  spanDepth: 8,
  spansPerRun: 128,
  commandBodyBytes: 64 * 1024 * 1024,
  telemetryReportBytes: 32 * 1024,
  maxAttachmentBytes: 10 * 1024 * 1024,
  maxInlineAttachmentBytes: 10 * 1024 * 1024,
  maxAttachmentsPerMessage: 12,
  maxAttachmentNameLength: 200,
  defaultMcpAttachmentBytes: 5 * 1024 * 1024,
  maxMcpAttachmentTotalBytes: 10 * 1024 * 1024,
});

export const DESKTOP_PROTOCOL = Object.freeze({
  path: '/desktop/v1',
  version: '1',
  headers: Object.freeze({
    version: 'X-HarnessHub-Desktop-Version',
    session: 'X-HarnessHub-Desktop-Session',
    clientId: 'X-HarnessHub-Client-Id',
    messageReceipts: 'X-HarnessHub-Message-Receipts',
    historyCards: 'X-HarnessHub-History-Cards',
    attachmentStaging: 'X-HarnessHub-Attachment-Staging',
    modelServiceTiers: 'X-HarnessHub-Model-Service-Tiers',
    nativeModelDefaults: 'X-HarnessHub-Native-Model-Defaults',
    backgroundTaskHistory: 'X-HarnessHub-Background-Task-History',
    backgroundTaskDetails: 'X-HarnessHub-Background-Task-Details',
    backgroundTaskTargets: 'X-HarnessHub-Background-Task-Targets',
    routeModelSession: 'X-HarnessHub-Route-Model-Session',
    routeModelApplied: 'X-HarnessHub-Route-Model-Applied',
    conversationFeatures: 'X-HarnessHub-Conversation-Features',
    branchWorkspace: 'X-HarnessHub-Branch-Workspace',
    receiverGroupWorkflows: 'X-HarnessHub-Receiver-Group-Workflows',
    receiverDirectoryV2: 'X-HarnessHub-Receiver-Directory-V2',
    browserPreviews: 'X-HarnessHub-Browser-Previews',
    browserPreviewStream: 'X-HarnessHub-Browser-Preview-Stream',
    unifiedExtensions: 'X-HarnessHub-Unified-Extensions',
    toolHelp: 'X-HarnessHub-Tool-Help',
    modelMcpSurface: 'X-HarnessHub-Model-Mcp',
    updates: 'X-HarnessHub-Updates',
    receiverDisplayMetadata: 'X-HarnessHub-Receiver-Display-Metadata',
    decisionRuleTargets: 'X-HarnessHub-Decision-Rule-Targets',
    keyVault: 'X-HarnessHub-Key-Vault',
    keyVaultWebsiteAccounts: 'X-HarnessHub-Key-Vault-Website-Accounts',
  }),
  browserPreviewStreamSubprotocol: 'harnesshub.browser-frame.v1',
});

export const TENANT_PROTOCOL = Object.freeze({
  desktopPrefix: 'hht',
  connectorPrefix: 'hhc',
  receiverPrefix: 'hhr_',
  workerHeader: 'X-HarnessHub-Worker-Key',
  workerKeyEnv: 'HARNESSHUB_WORKER_KEY',
  workerCertificateEnv: 'HARNESSHUB_WORKER_CERTIFICATE',
  maxTenants: 32,
  enrollmentPath: '/desktop/v1/tenants/enroll',
});
