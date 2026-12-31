using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

/// <summary>Where a route's effective model selection comes from (receiver-route-model-settings.md §2).</summary>
public static class RouteModelSources
{
    /// <summary>The route's own override.</summary>
    public const string Override = "override";

    /// <summary>The friend's connector-level desired selection.</summary>
    public const string Connector = "connector";

    /// <summary>Neither is set; the receiver's native default applies.</summary>
    public const string NativeDefault = "native_default";
}

public static class ModelServiceTiers
{
    public const string Standard = "default";
    public const string Fast = "fast";
    public const string Ultrafast = "ultrafast";
}

/// <summary>
/// One route's (project + membership) override intent as the receiver sync returns it. Null model_id means
/// the route was cleared and inherits the connector-level desired selection again.
/// </summary>
public sealed record RouteModelOverrideView
{
    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }

    [JsonPropertyName("branch_id")]
    public Guid? BranchId { get; init; }

    /// <summary>Route revision; every set or clear increments it. 0 = never overridden (not listed in syncs).</summary>
    [JsonPropertyName("revision")]
    public required long Revision { get; init; }

    /// <summary>Optional provider paired with model_id (receiver-model-settings.md §Provider); null when the harness has none.</summary>
    [JsonPropertyName("provider")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Provider { get; init; }

    [JsonPropertyName("model_id")]
    public string? ModelId { get; init; }

    [JsonPropertyName("reasoning_effort")]
    public string? ReasoningEffort { get; init; }

    [JsonPropertyName("service_tier")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ServiceTier { get; init; }
}

/// <summary>Receiver receipt for one route's effective selection.</summary>
public sealed record RouteModelReceipt
{
    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }

    [JsonPropertyName("branch_id")]
    public Guid? BranchId { get; init; }

    [JsonPropertyName("session_generation")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SessionGeneration { get; init; }

    /// <summary>The route revision the receiver applied (0 when the route was never overridden).</summary>
    [JsonPropertyName("route_revision")]
    public required long RouteRevision { get; init; }

    /// <summary>
    /// The connector-level desired revision applied while the route inherits; null while an override is in force
    /// or when the connector has no desired selection.
    /// </summary>
    [JsonPropertyName("connector_revision")]
    public long? ConnectorRevision { get; init; }

    /// <summary>pending, deferred, applying, applied or failed (same values as the connector-level receipt).</summary>
    [JsonPropertyName("state")]
    public required string State { get; init; }

    /// <summary>The effective model actually targeted; null only for the native default.</summary>
    /// <summary>Optional provider paired with model_id (receiver-model-settings.md §Provider); null when the harness has none.</summary>
    [JsonPropertyName("provider")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Provider { get; init; }

    [JsonPropertyName("model_id")]
    public string? ModelId { get; init; }

    [JsonPropertyName("reasoning_effort")]
    public string? ReasoningEffort { get; init; }

    [JsonPropertyName("service_tier")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ServiceTier { get; init; }

    /// <summary>unsupported, native_rejected, unconfirmed, catalog_changed or unavailable; only with failed.</summary>
    [JsonPropertyName("error_code")]
    public string? ErrorCode { get; init; }
}

public sealed record RouteModelEffectiveSelection
{
    /// <summary>override, connector or native_default.</summary>
    [JsonPropertyName("source")]
    public required string Source { get; init; }

    /// <summary>Optional provider paired with model_id (receiver-model-settings.md §Provider); null when the harness has none.</summary>
    [JsonPropertyName("provider")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Provider { get; init; }

    [JsonPropertyName("model_id")]
    public string? ModelId { get; init; }

    [JsonPropertyName("reasoning_effort")]
    public string? ReasoningEffort { get; init; }

    [JsonPropertyName("service_tier")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ServiceTier { get; init; }
}

/// <summary>Desktop-only view for the composer model picker of one conversation route.</summary>
public sealed record RouteModelSettingsView
{
    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }

    [JsonPropertyName("branch_id")]
    public Guid? BranchId { get; init; }

    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }

    /// <summary>The route's selected participation connector; null when automatic participation is off.</summary>
    [JsonPropertyName("connector_id")]
    public Guid? ConnectorId { get; init; }

    /// <summary>True when the connector's current receiver instance declared supports_route_overrides.</summary>
    [JsonPropertyName("supported")]
    public required bool Supported { get; init; }

    [JsonPropertyName("online")]
    public required bool Online { get; init; }
    /// <summary>False when the branch has no active session for this friend.</summary>
    [JsonPropertyName("session_active")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SessionActive { get; init; }
    /// <summary>Whether the selected receiver reports outstanding work on any live route.</summary>
    [JsonPropertyName("receiver_busy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ReceiverBusy { get; init; }

    /// <summary>The connector's catalog (the picker's choices); null when the receiver never provided one.</summary>
    [JsonPropertyName("catalog")]
    public ReceiverModelCatalog? Catalog { get; init; }

    [JsonPropertyName("catalog_fresh")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CatalogFresh { get; init; }

    /// <summary>The friend-level desired selection the route falls back to.</summary>
    [JsonPropertyName("connector_desired")]
    public ReceiverModelSelection? ConnectorDesired { get; init; }

    /// <summary>Current route revision; the compare-and-set token for the next request.</summary>
    [JsonPropertyName("route_revision")]
    public required long RouteRevision { get; init; }

    /// <summary>The route's override; null when the route inherits.</summary>
    [JsonPropertyName("override")]
    public RouteModelOverrideView? Override { get; init; }

    [JsonPropertyName("effective")]
    public required RouteModelEffectiveSelection Effective { get; init; }

    /// <summary>The latest receipt that matches the current effective intent; null while none matches (show pending).</summary>
    [JsonPropertyName("receipt")]
    public RouteModelReceipt? Receipt { get; init; }

    /// <summary>The last confirmed applied receipt for the current active session, preserved while another switch is deferred or pending.</summary>
    [JsonPropertyName("applied_receipt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RouteModelReceipt? AppliedReceipt { get; init; }
}

/// <summary>Desktop only. A null model_id clears the override and the route inherits the friend-level selection.</summary>
public sealed record RequestRouteModelOverrideCommand
{
    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }

    [JsonPropertyName("branch_id")]
    public Guid? BranchId { get; init; }

    [JsonPropertyName("expected_connector_id")]
    public required Guid ExpectedConnectorId { get; init; }

    [JsonPropertyName("expected_catalog_version")]
    public required string ExpectedCatalogVersion { get; init; }

    [JsonPropertyName("expected_route_revision")]
    public required long ExpectedRouteRevision { get; init; }

    /// <summary>Optional provider paired with model_id (receiver-model-settings.md §Provider); null when the harness has none.</summary>
    [JsonPropertyName("provider")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Provider { get; init; }

    [JsonPropertyName("model_id")]
    public string? ModelId { get; init; }

    [JsonPropertyName("reasoning_effort")]
    public string? ReasoningEffort { get; init; }

    /// <summary>Explicit model speed. Null inherits the receiver's default speed for the model.</summary>
    [JsonPropertyName("service_tier")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ServiceTier { get; init; }
}
