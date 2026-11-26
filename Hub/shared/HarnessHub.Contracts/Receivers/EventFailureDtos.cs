using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

/// <summary>Terminal failure before native submission. No input or native error text is accepted.</summary>
public sealed record ReportReceiverEventFailureCommand
{
    [JsonPropertyName("membership_id")] public required Guid MembershipId { get; init; }
    [JsonPropertyName("receiver_instance_id")] public required Guid ReceiverInstanceId { get; init; }
    [JsonPropertyName("event_id")] public required Guid EventId { get; init; }
    [JsonPropertyName("generation")] public required long Generation { get; init; }
    [JsonPropertyName("branch_id")] public Guid? BranchId { get; init; }
    [JsonPropertyName("error_code")] public required string ErrorCode { get; init; }
    [JsonPropertyName("attempts")] public required int Attempts { get; init; }
    [JsonPropertyName("failed_at")] public required DateTimeOffset FailedAt { get; init; }
}

public sealed record RetryReceiverEventCommand
{
    [JsonPropertyName("failure_id")] public required Guid FailureId { get; init; }
    [JsonPropertyName("expected_connector_id")] public required Guid ExpectedConnectorId { get; init; }
    [JsonPropertyName("expected_receiver_instance_id")] public required Guid ExpectedReceiverInstanceId { get; init; }
    [JsonPropertyName("expected_generation")] public required long ExpectedGeneration { get; init; }
}

public sealed record ReceiverEventFailureView
{
    [JsonPropertyName("failure_id")] public required Guid FailureId { get; init; }
    [JsonPropertyName("membership_id")] public required Guid MembershipId { get; init; }
    [JsonPropertyName("agent_id")] public required Guid AgentId { get; init; }
    [JsonPropertyName("agent_name")] public required string AgentName { get; init; }
    [JsonPropertyName("event_id")] public required Guid EventId { get; init; }
    [JsonPropertyName("branch_id")] public required Guid BranchId { get; init; }
    [JsonPropertyName("generation")] public required long Generation { get; init; }
    [JsonPropertyName("error_code")] public required string ErrorCode { get; init; }
    [JsonPropertyName("attempts")] public required int Attempts { get; init; }
    [JsonPropertyName("failed_at")] public required DateTimeOffset FailedAt { get; init; }
    [JsonPropertyName("retry_event_id")] public Guid? RetryEventId { get; init; }
    [JsonPropertyName("can_retry")] public bool CanRetry { get; init; }
    [JsonPropertyName("cannot_retry_reason")] public string? CannotRetryReason { get; init; }
    [JsonPropertyName("expected_connector_id")] public required Guid ExpectedConnectorId { get; init; }
    [JsonPropertyName("expected_receiver_instance_id")] public Guid? ExpectedReceiverInstanceId { get; init; }
    [JsonPropertyName("expected_generation")] public long ExpectedGeneration { get; init; }
}
