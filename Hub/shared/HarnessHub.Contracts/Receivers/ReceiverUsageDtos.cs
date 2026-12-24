using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

/// <summary>Bounded evidence captured at native completion. No message bodies or native IDs.</summary>
public sealed record ReceiverTurnSnapshot
{
    public required string TimelineTurnKey { get; init; }
    public IReadOnlyList<Guid>? ReceivedEventIds { get; init; }
    public int? SubagentCount { get; init; }
    public IReadOnlyList<string>? SubagentLabels { get; init; }
}

public sealed record ReceiverUsageSync
{
    [JsonPropertyName("receiver_instance_id")]
    public required Guid ReceiverInstanceId { get; init; }

    [JsonPropertyName("entries")]
    public required IReadOnlyList<ReceiverUsageEntry> Entries { get; init; }
}

/// <summary>One finished native turn. Identifiers derived from native keys are opaque SHA-256 hex strings.</summary>
public sealed record ReceiverUsageEntry
{
    [JsonPropertyName("entry_id")]
    public required string EntryId { get; init; }

    [JsonPropertyName("session_key")]
    public required string SessionKey { get; init; }

    [JsonPropertyName("turn_key")]
    public required string TurnKey { get; init; }

    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }

    [JsonPropertyName("branch_id")]
    public Guid? BranchId { get; init; }

    /// <summary>Hub inbox event that triggered this turn, when available to the connector.</summary>
    [JsonPropertyName("source_event_id")]
    public Guid? SourceEventId { get; init; }

    /// <summary>Receiver directly confirmed this completed native turn's source identity; optional display evidence, not accounting.</summary>
    [JsonPropertyName("activity_source_confirmed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ActivitySourceConfirmed { get; init; }

    [JsonPropertyName("turn_snapshot")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverTurnSnapshot? TurnSnapshot { get; init; }

    /// <summary>Observed native completion time. Null denotes unknown date attribution.</summary>
    [JsonPropertyName("occurred_at")]
    public DateTimeOffset? OccurredAt { get; init; }

    [JsonPropertyName("model")]
    public ReceiverUsageModel? Model { get; init; }

    [JsonPropertyName("usage")]
    public required ReceiverRuntimeUsage Usage { get; init; }

    /// <summary>Wall-clock duration of this completed turn, including waits and tools.</summary>
    [JsonPropertyName("turn_duration_ms")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? TurnDurationMs { get; init; }

    /// <summary>Paired throughput counters for this complete turn. Partial checkpoints and session totals are excluded.</summary>
    [JsonPropertyName("output_throughput")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverOutputThroughput? OutputThroughput { get; init; }

    [JsonPropertyName("cost")]
    public ReceiverCostEstimate? Cost { get; init; }

    [JsonPropertyName("observed_at")]
    public required DateTimeOffset ObservedAt { get; init; }
}

public sealed record ReceiverUsageModel
{
    [JsonPropertyName("provider")]
    public string? Provider { get; init; }

    [JsonPropertyName("model_id")]
    public required string ModelId { get; init; }
}

public sealed record ReceiverUsageSyncResult
{
    [JsonPropertyName("connector_id")]
    public required Guid ConnectorId { get; init; }

    [JsonPropertyName("accepted")]
    public required IReadOnlyList<ReceiverUsageAcknowledgement> Accepted { get; init; }
}

public sealed record ReceiverUsageAcknowledgement
{
    [JsonPropertyName("entry_id")]
    public required string EntryId { get; init; }
}
