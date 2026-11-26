using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

/// <summary>Authenticated, connector-scoped cumulative session snapshots, independent of active projects.</summary>
public sealed record ReceiverCostSync
{
    [JsonPropertyName("receiver_instance_id")]
    public required Guid ReceiverInstanceId { get; init; }

    [JsonPropertyName("scopes")]
    public required IReadOnlyList<ReceiverCostScope> Scopes { get; init; }
}

public sealed record ReceiverCostScope
{
    [JsonPropertyName("scope_id")]
    public required string ScopeId { get; init; }

    [JsonPropertyName("revision")]
    public required long Revision { get; init; }

    [JsonPropertyName("estimate")]
    public required ReceiverCostEstimate Estimate { get; init; }
}

public sealed record ReceiverCostSyncResult
{
    /// <summary>Authenticated identity probe; receivers must scope pending snapshots to this connector.</summary>
    [JsonPropertyName("connector_id")]
    public required Guid ConnectorId { get; init; }

    [JsonPropertyName("accepted")]
    public required IReadOnlyList<ReceiverCostAcknowledgement> Accepted { get; init; }
}

public sealed record ReceiverCostAcknowledgement
{
    [JsonPropertyName("scope_id")]
    public required string ScopeId { get; init; }

    [JsonPropertyName("revision")]
    public required long Revision { get; init; }
}

/// <summary>Desktop-only total over all recorded scopes/connectors belonging to one stable friend ID.</summary>
public sealed record AgentLifetimeCostView
{
    [JsonPropertyName("estimate")]
    public required ReceiverCostEstimate Estimate { get; init; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; init; }

    [JsonPropertyName("is_frozen")]
    public bool IsFrozen { get; init; }
}
