using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Attachments;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed class MetaQuery : IMetaQuery
{
    private readonly HarnessHubServerOptions options;
    private readonly IClock clock;
    private readonly IStorageInitializer storage;

    public MetaQuery(HarnessHubServerOptions options, IClock clock, IStorageInitializer storage)
    {
        this.options = options;
        this.clock = clock;
        this.storage = storage;
    }

    public MetaView GetMeta()
    {
        return new MetaView
        {
            ProductName = ContractInfo.ProductName,
            ApplicationVersion = ContractInfo.ApplicationVersion,
            ContractVersion = ContractInfo.Version,
            HubInstanceId = storage.HubInstanceId,
            ServerTime = clock.UtcNow,
            Entries = new MetaEntriesView
            {
                Http = true,
                // MCP is mapped only when enabled; A2A is not implemented and is not advertised.
                Mcp = options.McpEnabled,
                ToolHelp = options.McpEnabled,
                ModelMcpSurface = options.McpEnabled,
                A2a = false,
                EventStream = true,
                // docs/contracts/acp-participation.md §11; served by this build.
                ReceiverReports = true,
                ReceiverWorkspaces = true,
                ConversationReceiverRouting = true,
                ConversationReceiverWorkspaces = true,
                ReceiverWorkspaceIntents = true,
                ReceiverWorkspaceEvents = true,
                ReceiverNativePrewarm = true,
                ReceiverWorkspaceResources = true,
                ReceiverBrowserPreviews = true,
                ReceiverBrowserPreviewStream = true,
                ReceiverBrowserInteractive = true,
                ReceiverWebDrafts = true,
                TaskConversations = false,
                DelegationRetired = true,
                ReceiverTurnControls = true,
                ReceiverEventRetries = true,
                TurnSteering = true,
                ReceiverWork = true,
                ReceiverWorkUnplannedActivity = true,
                SessionPermissionModes = true,
                LivePermissionModes = true,
                BranchPermissionSettings = true,
                BranchPermissionUnified = true,
                // receiver-background-tasks.md §2: snapshots may carry background_tasks.
                ReceiverBackgroundTasks = true,
                ReceiverBackgroundTaskHistory = true,
                ReceiverBackgroundTaskDetails = true,
                ReceiverBackgroundTaskTargets = true,
                // session-tasks.md §2.
                SessionTasks = true,
                // branch-sessions.md §2.
                BranchSessions = true,
                SideQuestions = true,
                SideQuestionStart = true,
                NewBranchStart = true,
                DeferredGroupBranch = true,
                NewBranchModels = true,
                ReceiverModelSettings = true,
                ReceiverModelSettingsIntentRead = true,
                // receiver-route-model-settings.md §3 and conversation-branches.md §2.
                ReceiverRouteModelOverrides = true,
                ReceiverBranchModelOverrides = true,
                ReceiverModelServiceTiers = true,
                ReceiverNativeModelDefaults = true,
                ReceiverWorktrees = true,
                ReceiverWorkFileWorktrees = true,
                ConversationBranches = true,
                ReceiverExtensions = true,
                ReceiverSharedMcp = false,
                UnifiedExtensions = true,
                MessageExtensionMentions = true,
                BuiltinExtensionMentions = true,
                InteractionApprovalScopes = true,
                InteractionOperationApprovals = true,
                TaskAcceptanceCards = false,
                InteractionMarkdown = true,
                MessageLookup = true,
                ActionOutputs = true,
                // docs/contracts/receiver-discovery.md §3.
                ReceiverDiscovery = true,
                // acp-participation §15.
                ReceiverRuntime = true,
                // receiver-runtime-metrics Phase 1: session_usage is accepted inside runtime.
                ReceiverSessionUsage = true,
                // receiver-runtime-metrics Phase 2: context.breakdown, turn.outcome and tools.
                ReceiverRuntimeV2 = true,
                // receiver-output-throughput.md: one completed sample's tokens and elapsed time.
                ReceiverOutputThroughput = true,
                ReceiverOutputThroughputCheckpoints = true,
                ReceiverOutputThroughputCall = true,
                ReceiverCostEstimates = true,
                ReceiverLifetimeCosts = true,
                ReceiverUsageLedger = true,
                ReceiverRequestUsage = true,
                TimelineActivities = true,
                FlatMessageTimeline = true,
                ActivityAttributions = true,
                BranchUsage = true,
                MemberTurnHistory = true,
                MemberTurnSnapshots = true,
                ChatActivitySnapshots = true,
                ChatActivitySnapshotContext = true,
                UsageCacheHits = true,
                ReceiverMemorySettings = true,
                ReceiverEndpointProfiles = true,
                ReceiverDirectoryVerify = true,
                ReceiverDirectoryAbsolute = true,
                ReceiverEndpointWait = true,
                FriendClones = true,
                FriendCloneReconnect = true,
                InteractionForms = true,
                ReceiverQuotas = true,
                ReceiverModelProviders = true,
                ReceiverThoughts = true,
                // acp-participation §4.9: a Harness retrying its own model service.
                ReceiverUpstreamErrors = true,
                // acp-participation §16: images and files on messages.send.
                MessageAttachments = true,
                AttachmentStaging = true,
                ReceiverMessageAttachments = true,
                ReceiverDisplayMetadata = true,
                KeyVault = true,
                KeyVaultWebsiteAccounts = true,
                KeyVaultDeviceBindings = true,
                FriendDefaultConnector = true,
                ReceiverTurnProgress = true
            },
            Limits = new MetaLimits
            {
                PageDefault = options.PageSizeEffective,
                PageMax = BusinessLimits.MaxPageSize,
                TeamMembers = BusinessLimits.TeamMembers,
                ActiveRunsPerProject = BusinessLimits.ActiveRunsPerProject,
                RootTaskDescendants = BusinessLimits.RootTaskDescendants,
                SpanDepth = BusinessLimits.SpanDepth,
                SpansPerRun = BusinessLimits.SpansPerRun,
                CommandBodyBytes = BusinessLimits.CommandBodyBytes,
                AttachmentBytes = BusinessLimits.MaxAttachmentBytes,
                InlineAttachmentBytes = BusinessLimits.MaxInlineAttachmentBytes,
                AttachmentsPerMessage = BusinessLimits.MaxAttachmentsPerMessage,
                StagedAttachmentsPerMessage = BusinessLimits.MaxAttachmentsPerMessage,
                StagedAttachmentBytes = BusinessLimits.MaxAttachmentBytes,
                StagedTotalBytes = AttachmentUploadService.MaxTotalBytes,
                AttachmentUploadTtlSeconds = AttachmentUploadService.TtlSeconds,
                ContextBranchesPerMessage = Contracts.Branches.ConversationBranchLimits.ContextBranchesPerMessage,
                BranchContextChars = Contracts.Branches.ConversationBranchLimits.BranchContextChars
            },
            UiCapabilities = [DecisionContract.Capability, DecisionContract.RuleTargetsCapability,
                DecisionContract.RuleMultiTargetsCapability, DecisionContract.ProviderDeleteCapability],
            ProtocolSupport = new[] { "http/business-1.0", "receiver-report/1" }
                .Concat(options.McpEnabled
                    ? options.McpProtocolVersions.Select(version => $"mcp/{version}").Append("mcp-attachment-content/1")
                    : Array.Empty<string>())
                .ToArray()
        };
    }
}
