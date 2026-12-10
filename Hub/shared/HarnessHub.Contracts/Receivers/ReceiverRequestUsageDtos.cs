using System.Text.Json.Serialization;
using HarnessHub.Contracts.Telemetry;

namespace HarnessHub.Contracts.Receivers;

public sealed record ReceiverRequestUsageSync
{
    [JsonPropertyName("receiver_instance_id")]
    public required Guid ReceiverInstanceId { get; init; }
    [JsonPropertyName("entries")]
    public required IReadOnlyList<ReceiverRequestUsageEntry> Entries { get; init; }
}

/// <summary>One observed native model request/response, not a turn or cumulative session sample.</summary>
public sealed record ReceiverRequestUsageEntry
{
    [JsonPropertyName("request_id")]
    public required string RequestId { get; init; }
    [JsonPropertyName("entry_id")]
    public required string EntryId { get; init; }
    [JsonPropertyName("request_key")]
    public required string RequestKey { get; init; }
    [JsonPropertyName("revision")]
    public required long Revision { get; init; }
    [JsonPropertyName("source")]
    public required string Source { get; init; }
    [JsonPropertyName("model")]
    public ReceiverUsageModel? Model { get; init; }
    [JsonPropertyName("started_at")]
    public DateTimeOffset? StartedAt { get; init; }
    [JsonPropertyName("occurred_at")]
    public DateTimeOffset? OccurredAt { get; init; }
    [JsonPropertyName("observed_at")]
    public required DateTimeOffset ObservedAt { get; init; }
    [JsonPropertyName("status")]
    public string Status { get; init; } = "unknown";
    [JsonPropertyName("usage")]
    public required ReceiverRuntimeUsage Usage { get; init; }
    [JsonPropertyName("duration_ms")]
    public CounterValue? DurationMs { get; init; }
    [JsonPropertyName("ttft_ms")]
    public CounterValue? TtftMs { get; init; }
    [JsonPropertyName("http_status")]
    public CounterValue? HttpStatus { get; init; }
    [JsonPropertyName("cost")]
    public ReceiverCostEstimate? Cost { get; init; }
}

public sealed record ReceiverRequestUsageSyncResult
{
    [JsonPropertyName("connector_id")]
    public required Guid ConnectorId { get; init; }
    [JsonPropertyName("accepted")]
    public required IReadOnlyList<ReceiverRequestUsageAcknowledgement> Accepted { get; init; }
}

public sealed record ReceiverRequestUsageAcknowledgement
{
    [JsonPropertyName("request_id")]
    public required string RequestId { get; init; }
    [JsonPropertyName("revision")]
    public required long Revision { get; init; }
}
