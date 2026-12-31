using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

public sealed record ReceiverModelOption
{
    /// <summary>Optional provider; the model identity is (provider, model_id). Null when the harness has none (receiver-model-settings.md §Provider).</summary>
    [JsonPropertyName("provider")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Provider { get; init; }
    [JsonPropertyName("model_id")] public required string ModelId { get; init; }
    [JsonPropertyName("reasoning_efforts")] public required IReadOnlyList<string> ReasoningEfforts { get; init; }
    /// <summary>Additional speeds reported by the native model catalog.</summary>
    [JsonPropertyName("service_tiers")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<string>? ServiceTiers { get; init; }
    [JsonPropertyName("default_service_tier")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DefaultServiceTier { get; init; }
}

public sealed record ReceiverModelCatalog
{
    [JsonPropertyName("version")] public required string Version { get; init; }
    [JsonPropertyName("models")] public required IReadOnlyList<ReceiverModelOption> Models { get; init; }
    /// <summary>The native authentication type used for speed pricing: chatgpt or api.</summary>
    [JsonPropertyName("speed_billing")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SpeedBilling { get; init; }
    /// <summary>Last explicitly observed receiver default; independent of route overrides and the selectable catalog version.</summary>
    [JsonPropertyName("native_default")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ReceiverNativeModelDefault? NativeDefault { get; init; }
}

public sealed record ReceiverNativeModelDefault
{
    [JsonPropertyName("provider")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Provider { get; init; }
    [JsonPropertyName("model_id")] public required string ModelId { get; init; }
    [JsonPropertyName("reasoning_effort")] public string? ReasoningEffort { get; init; }
}

public sealed record ReceiverModelSelection
{
    [JsonPropertyName("revision")] public required long Revision { get; init; }
    /// <summary>Optional provider; the model identity is (provider, model_id). Null when the harness has none (receiver-model-settings.md §Provider).</summary>
    [JsonPropertyName("provider")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Provider { get; init; }
    [JsonPropertyName("model_id")] public required string ModelId { get; init; }
    [JsonPropertyName("reasoning_effort")] public string? ReasoningEffort { get; init; }
}

public sealed record ReceiverModelReceipt
{
    [JsonPropertyName("revision")] public required long Revision { get; init; }
    [JsonPropertyName("state")] public required string State { get; init; }
    /// <summary>Optional provider; the model identity is (provider, model_id). Null when the harness has none (receiver-model-settings.md §Provider).</summary>
    [JsonPropertyName("provider")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Provider { get; init; }
    [JsonPropertyName("model_id")] public required string ModelId { get; init; }
    [JsonPropertyName("reasoning_effort")] public string? ReasoningEffort { get; init; }
    [JsonPropertyName("pending_routes")] public int PendingRoutes { get; init; }
    [JsonPropertyName("applied_routes")] public int AppliedRoutes { get; init; }
    [JsonPropertyName("error_code")] public string? ErrorCode { get; init; }
}

public sealed record ReceiverModelSettingsSync
{
    [JsonPropertyName("receiver_instance_id")] public required Guid ReceiverInstanceId { get; init; }
    /// <summary>Omit when the Hub supports intent reads and the saved catalog should be preserved.</summary>
    [JsonPropertyName("catalog")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ReceiverModelCatalog? Catalog { get; init; }
    /// <summary>New native-default evidence when synchronizing without a catalog.</summary>
    [JsonPropertyName("native_default")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ReceiverNativeModelDefault? NativeDefault { get; init; }
    [JsonPropertyName("receipt")] public ReceiverModelReceipt? Receipt { get; init; }
    /// <summary>receiver-route-model-settings.md §3: only sent when meta.entries.receiver_route_model_overrides is true; omitted keeps old request hashes.</summary>
    [JsonPropertyName("supports_route_overrides")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? SupportsRouteOverrides { get; init; }
    /// <summary>Present only when the Hub advertises receiver_branch_model_overrides; old receivers omit it.</summary>
    [JsonPropertyName("supports_branch_overrides")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? SupportsBranchOverrides { get; init; }
    /// <summary>Present when the receiver understands service tiers in branch-route overrides and receipts.</summary>
    [JsonPropertyName("supports_service_tiers")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? SupportsServiceTiers { get; init; }
    /// <summary>Changed per-route receipts, at most 200 per sync; requires supports_route_overrides=true.</summary>
    [JsonPropertyName("route_receipts")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<RouteModelReceipt>? RouteReceipts { get; init; }
    [JsonPropertyName("catalog_refresh")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ReceiverModelCatalogRefreshReceipt? CatalogRefresh { get; init; }
}

public sealed record ReceiverModelCatalogRefreshReceipt
{
    [JsonPropertyName("request_id")] public required Guid RequestId { get; init; }
    [JsonPropertyName("success")] public required bool Success { get; init; }
}

public sealed record ReceiverModelSettingsIntentView
{
    [JsonPropertyName("connector_id")] public required Guid ConnectorId { get; init; }
    [JsonPropertyName("receiver_instance_id")] public required Guid ReceiverInstanceId { get; init; }
    [JsonPropertyName("revision")] public long Revision { get; init; }
    [JsonPropertyName("desired")] public ReceiverModelSelection? Desired { get; init; }
    [JsonPropertyName("route_overrides")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<RouteModelOverrideView>? RouteOverrides { get; init; }
}

public sealed record ReceiverModelSettingsView
{
    [JsonPropertyName("catalog_fresh")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool CatalogFresh { get; init; }
    [JsonPropertyName("connector_id")] public required Guid ConnectorId { get; init; }
    [JsonPropertyName("receiver_instance_id")] public Guid? ReceiverInstanceId { get; init; }
    [JsonPropertyName("catalog")] public ReceiverModelCatalog? Catalog { get; init; }
    [JsonPropertyName("revision")] public long Revision { get; init; }
    [JsonPropertyName("desired")] public ReceiverModelSelection? Desired { get; init; }
    [JsonPropertyName("receipt")] public ReceiverModelReceipt? Receipt { get; init; }
    [JsonPropertyName("online")] public bool Online { get; init; }
    /// <summary>Desktop only. A revision (including zero) allows editing the speed for future conversations.</summary>
    [JsonPropertyName("new_conversation_service_tier_revision")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? NewConversationServiceTierRevision { get; init; }
    [JsonPropertyName("new_conversation_service_tier")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? NewConversationServiceTier { get; init; }
    /// <summary>Every route of this connector with route revision &gt; 0; only for an instance that declared supports_route_overrides.</summary>
    [JsonPropertyName("route_overrides")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<RouteModelOverrideView>? RouteOverrides { get; init; }
}

public sealed record RequestReceiverModelSettingsCommand
{
    [JsonPropertyName("expected_catalog_version")] public required string ExpectedCatalogVersion { get; init; }
    [JsonPropertyName("expected_revision")] public required long ExpectedRevision { get; init; }
    /// <summary>Optional provider; the model identity is (provider, model_id). Null when the harness has none (receiver-model-settings.md §Provider).</summary>
    [JsonPropertyName("provider")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Provider { get; init; }
    /// <summary>Send null to change only the new-conversation speed and preserve the connector's model intent and receipt.</summary>
    [JsonPropertyName("model_id")] public required string? ModelId { get; init; }
    [JsonPropertyName("reasoning_effort")] public string? ReasoningEffort { get; init; }
    /// <summary>Omit to leave speed unchanged. When supplied, a null tier restores the native default.</summary>
    [JsonPropertyName("expected_new_conversation_service_tier_revision")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? ExpectedNewConversationServiceTierRevision { get; init; }
    [JsonPropertyName("new_conversation_service_tier")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? NewConversationServiceTier { get; init; }
}
