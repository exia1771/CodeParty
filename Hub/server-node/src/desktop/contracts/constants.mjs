/**
 * Frozen desktop protocol constants reflected from the real C# contracts at commit
 * 99b367e. Names mirror the C# const fields; do not hand-edit values.
 */
import { deepFreeze } from './freeze.mjs';

export const CONTRACT_VERSION = "1.0";

export const DESKTOP_CONSTANTS = deepFreeze({
  "BackgroundTaskDetailsHeader": "X-HarnessHub-Background-Task-Details",
  "BackgroundTaskHistoryHeader": "X-HarnessHub-Background-Task-History",
  "BackgroundTaskHistoryVersion": "1",
  "BackgroundTaskTargetsHeader": "X-HarnessHub-Background-Task-Targets",
  "BranchWorkspaceHeader": "X-HarnessHub-Branch-Workspace",
  "BrowserPreviewStreamHeader": "X-HarnessHub-Browser-Preview-Stream",
  "BrowserPreviewStreamSubprotocol": "harnesshub.browser-frame.v1",
  "BrowserPreviewsHeader": "X-HarnessHub-Browser-Previews",
  "ClientIdHeader": "X-HarnessHub-Client-Id",
  "ConversationFeaturesHeader": "X-HarnessHub-Conversation-Features",
  "DecisionRuleTargetsHeader": "X-HarnessHub-Decision-Rule-Targets",
  "KeyVaultHeader": "X-HarnessHub-Key-Vault",
  "KeyVaultWebsiteAccountsHeader": "X-HarnessHub-Key-Vault-Website-Accounts",
  "ModelMcpSurfaceHeader": "X-HarnessHub-Model-Mcp",
  "ModelServiceTiersHeader": "X-HarnessHub-Model-Service-Tiers",
  "ModelServiceTiersVersion": "1",
  "NativeModelDefaultsHeader": "X-HarnessHub-Native-Model-Defaults",
  "Path": "/desktop/v1",
  "ReceiverDirectoryV2Header": "X-HarnessHub-Receiver-Directory-V2",
  "ReceiverDisplayMetadataHeader": "X-HarnessHub-Receiver-Display-Metadata",
  "ReceiverGroupWorkflowsHeader": "X-HarnessHub-Receiver-Group-Workflows",
  "RouteModelAppliedHeader": "X-HarnessHub-Route-Model-Applied",
  "RouteModelSessionHeader": "X-HarnessHub-Route-Model-Session",
  "SessionHeader": "X-HarnessHub-Desktop-Session",
  "ToolHelpHeader": "X-HarnessHub-Tool-Help",
  "UnifiedExtensionsHeader": "X-HarnessHub-Unified-Extensions",
  "UpdatesHeader": "X-HarnessHub-Updates",
  "UpdatesVersion": "1",
  "Version": "1",
  "VersionHeader": "X-HarnessHub-Desktop-Version"
});

export const MESSAGE_RECEIPT_CONSTANTS = deepFreeze({
  "Header": "X-HarnessHub-Message-Receipts",
  "HistoryCardsHeader": "X-HarnessHub-History-Cards",
  "Version": "1",
  "VersionProperty": "desktop_receipt_version"
});

export const ATTACHMENT_UPLOAD_CONSTANTS = deepFreeze({
  "Header": "X-HarnessHub-Attachment-Staging",
  "Version": "1"
});
