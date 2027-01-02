using System.Reflection;
using System.Text.Json;

namespace HarnessHub.Contracts.Desktop;

/// <summary>Versioned desktop administration channel, separate from Connector HTTP and MCP.</summary>
public static class DesktopProtocol
{
    public const string Path = "/desktop/v1";
    public const string Version = "1";
    public const string VersionHeader = "X-HarnessHub-Desktop-Version";
    public const string SessionHeader = "X-HarnessHub-Desktop-Session";
    public const string ClientIdHeader = "X-HarnessHub-Client-Id";
    public const string ModelServiceTiersHeader = "X-HarnessHub-Model-Service-Tiers";
    public const string NewConversationServiceTierHeader = "X-HarnessHub-New-Conversation-Service-Tier";
    public const string NativeModelDefaultsHeader = "X-HarnessHub-Native-Model-Defaults";
    public const string ReceiverModelCatalogRefreshHeader = "X-HarnessHub-Receiver-Model-Catalog-Refresh";
    public const string ReceiverModelSettingsIntentReadHeader = "X-HarnessHub-Receiver-Model-Settings-Intent-Read";
    public const string BackgroundTaskHistoryHeader = "X-HarnessHub-Background-Task-History";
    public const string BackgroundTaskHistoryVersion = "1";
    public const string BackgroundTaskDetailsHeader = "X-HarnessHub-Background-Task-Details";
    public const string BackgroundTaskTargetsHeader = "X-HarnessHub-Background-Task-Targets";
    public const string RouteModelSessionHeader = "X-HarnessHub-Route-Model-Session";
    public const string RouteModelAppliedHeader = "X-HarnessHub-Route-Model-Applied";
    public const string ConversationFeaturesHeader = "X-HarnessHub-Conversation-Features";
    public const string BranchWorkspaceHeader = "X-HarnessHub-Branch-Workspace";
    public const string ConversationReceiverWorkspacesHeader = "X-HarnessHub-Conversation-Receiver-Workspaces";
    public const string ReceiverGroupWorkflowsHeader = "X-HarnessHub-Receiver-Group-Workflows";
    public const string ReceiverDirectoryV2Header = "X-HarnessHub-Receiver-Directory-V2";
    public const string BrowserPreviewsHeader = "X-HarnessHub-Browser-Previews";
    public const string BrowserPreviewStreamHeader = "X-HarnessHub-Browser-Preview-Stream";
    public const string BrowserPreviewInteractiveHeader = "X-HarnessHub-Browser-Interactive";
    public const string BrowserPreviewTabsHeader = "X-HarnessHub-Browser-Tabs";
    public const string BrowserPreviewStreamSubprotocol = "harnesshub.browser-frame.v1";
    public const string UnifiedExtensionsHeader = "X-HarnessHub-Unified-Extensions";
    public const string BuiltinExtensionMentionsHeader = "X-HarnessHub-Builtin-Extensions";
    public const string ToolHelpHeader = "X-HarnessHub-Tool-Help";
    public const string ModelMcpSurfaceHeader = "X-HarnessHub-Model-Mcp";
    public const string UpdatesHeader = "X-HarnessHub-Updates";
    public const string ReceiverDisplayMetadataHeader = "X-HarnessHub-Receiver-Display-Metadata";
    public const string DecisionRuleTargetsHeader = "X-HarnessHub-Decision-Rule-Targets";
    public const string DecisionRuleMultiTargetsHeader = "X-HarnessHub-Decision-Rule-Multi-Targets";
    public const string KeyVaultHeader = "X-HarnessHub-Key-Vault";
    public const string KeyVaultUsernamesHeader = "X-HarnessHub-Key-Vault-Usernames";
    public const string KeyVaultWebsiteAccountsHeader = "X-HarnessHub-Key-Vault-Website-Accounts";
    public const string KeyVaultDeviceBindingsHeader = "X-HarnessHub-Key-Vault-Device-Bindings";
    public const string FriendDefaultConnectorHeader = "X-HarnessHub-Friend-Default-Connector";
    public const string ReceiverTurnProgressHeader = "X-HarnessHub-Receiver-Turn-Progress";
    public const string CacheUsageHeader = "X-HarnessHub-Cache-Usage";
    public const string RequestUsageHeader = "X-HarnessHub-Request-Usage";
    public const string TimelineActivitiesHeader = "X-HarnessHub-Timeline-Activities";
    public const string FlatMessageTimelineHeader = "X-HarnessHub-Flat-Message-Timeline";
    public const string ActivityAttributionsHeader = "X-HarnessHub-Activity-Attributions";
    public const string BranchUsageHeader = "X-HarnessHub-Branch-Usage";
    public const string MemberTurnHistoryHeader = "X-HarnessHub-Member-Turn-History";
    public const string MemberTurnSnapshotsHeader = "X-HarnessHub-Member-Turn-Snapshots";
    public const string ChatActivitySnapshotsHeader = "X-HarnessHub-Chat-Activity-Snapshots";
    public const string ChatActivitySnapshotContextHeader = "X-HarnessHub-Chat-Activity-Snapshot-Context";
    public const string ChatDisplayAnchorHeader = "X-HarnessHub-Chat-Display-Anchor";
    public const string ChatDisplayAnchorsHeader = "X-HarnessHub-Chat-Display-Anchors";
    public const string NativePrewarmHeader = "X-HarnessHub-Native-Prewarm";
    public const string MemorySettingsHeader = "X-HarnessHub-Memory-Settings";
    public const string SideQuestionStartHeader = "X-HarnessHub-Side-Question-Start";
    public const string NewBranchStartHeader = "X-HarnessHub-New-Branch-Start";
    public const string DeferredGroupBranchHeader = "X-HarnessHub-Deferred-Group-Branch";
    public const string NewBranchModelsHeader = "X-HarnessHub-New-Branch-Models";
    public const string UpdatesVersion = "1";
    public const string ModelServiceTiersVersion = "1";

    // Only these contracts can cross this boundary. Neither implementation type names nor
    // arbitrary CLR methods are accepted from the wire.
    public static IReadOnlyDictionary<string, Type> Services { get; } = new Dictionary<string, Type>(StringComparer.Ordinal)
    {
        ["admin"] = typeof(IAdminService),
        ["queries"] = typeof(IQueryService),
        ["commands"] = typeof(ICommandService),
        ["meta"] = typeof(IMetaQuery),
        ["application"] = typeof(IApplicationInfoQuery),
        ["resources"] = typeof(IReceiverResourceService),
        ["memory"] = typeof(IReceiverMemoryService)
    };

    public static string MethodKey(MethodInfo method) => method.Name + "(" + string.Join(",",
        method.GetParameters().Where(p => p.ParameterType != typeof(CancellationToken))
            .Select(p => p.ParameterType.ToString())) + ")";

    public static bool IsDesktopMethod(MethodInfo method)
    {
        if (method.DeclaringType == typeof(IAdminService))
            return method.Name is not (nameof(IAdminService.SweepBranchSessionsAsync) or
                nameof(IAdminService.CloseBranchSessionsForRestartAsync) or
                // Retired delegation mutations have no current desktop caller. Historical reads and internal
                // legacy-data maintenance remain available; this RPC boundary must not restart that workflow.
                nameof(IAdminService.OpenTaskConversationAsync) or nameof(IAdminService.ArchiveTaskConversationAsync) or
                nameof(IAdminService.RestoreTaskConversationAsync) or nameof(IAdminService.MarkTaskDirectoryUnavailableAsync));
        if (method.DeclaringType == typeof(IReceiverMemoryService))
            return method.Name is nameof(IReceiverMemoryService.GetSettingsAsync) or nameof(IReceiverMemoryService.UpdateSettingsAsync);
        if (method.DeclaringType == typeof(IReceiverResourceService))
            return method.Name == nameof(IReceiverResourceService.BrowseAsync);
        if (method.DeclaringType == typeof(ICommandService))
            return method.Name is nameof(ICommandService.SendMessageAsync)
                or nameof(ICommandService.RespondInteractionAsync)
                or nameof(ICommandService.RevokeInteractionApprovalAsync);
        return method.DeclaringType is { } type && Services.Values.Contains(type);
    }
}

public sealed record DesktopCall
{
    public required string Method { get; init; }
    public required IReadOnlyList<JsonElement> Arguments { get; init; }
}

public sealed record DesktopProbeResult(MetaView Meta, ApplicationInfo ApplicationInfo)
{
    public Guid? TenantId { get; init; }
}

public sealed record DesktopAvatarResult(string AvatarRef);

public sealed record DesktopTenantContext(Guid TenantId);

public sealed record TenantEnrollmentRequest
{
    public required Guid ClientId { get; init; }
    public required string ClientName { get; init; }
    public required string EnrollmentKey { get; init; }
}

public sealed record TenantEnrollmentResult
{
    public required Guid TenantId { get; init; }
    public required Guid ClientId { get; init; }
    public required string AccessToken { get; init; }
    public required string Name { get; init; }
}

public static class TenantProtocol
{
    public const string DesktopPrefix = "hht";
    public const string ConnectorPrefix = "hhc";
    public const string EnrollmentPath = DesktopProtocol.Path + "/tenants/enroll";

    public static bool TryReadTenantId(string? token, string prefix, out Guid tenantId)
    {
        tenantId = Guid.Empty;
        if (token is null || token.Length > 512) return false;
        var parts = token.Split('.');
        return parts.Length == 3 && parts[0] == prefix &&
            Guid.TryParseExact(parts[1], "N", out tenantId) && tenantId != Guid.Empty &&
            parts[2].Length >= 32 && parts[2].All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');
    }
}
