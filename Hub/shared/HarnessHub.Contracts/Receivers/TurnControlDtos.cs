using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

public sealed record ReceiverActiveTurn
{
    [JsonPropertyName("execution_id")]
    public required Guid ExecutionId { get; init; }

    [JsonPropertyName("action_id")]
    public required string ActionId { get; init; }

    [JsonPropertyName("started_at")]
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>First observed E5 meaningful native work progress timestamp; omitted when unconfirmed or on legacy peers.</summary>
    [JsonPropertyName("native_progress_at")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? NativeProgressAt { get; init; }
}

public sealed record RequestReceiverTurnStopCommand
{
    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }
    [JsonPropertyName("expected_connector_id")]
    public required Guid ExpectedConnectorId { get; init; }
    [JsonPropertyName("expected_receiver_instance_id")]
    public required Guid ExpectedReceiverInstanceId { get; init; }
    [JsonPropertyName("expected_generation")]
    public required long ExpectedGeneration { get; init; }
    [JsonPropertyName("expected_execution_id")]
    public required Guid ExpectedExecutionId { get; init; }
    [JsonPropertyName("expected_action_id")]
    public required string ExpectedActionId { get; init; }
    /// <summary>branch-sessions.md §8: the branch session of the turn; omitted = the route's base session.</summary>
    [JsonPropertyName("branch_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? BranchId { get; init; }
}

public sealed record ReceiverTurnStopView
{
    [JsonPropertyName("request_id")]
    public required Guid RequestId { get; init; }
    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }
    [JsonPropertyName("connector_id")]
    public required Guid ConnectorId { get; init; }
    [JsonPropertyName("receiver_instance_id")]
    public required Guid ReceiverInstanceId { get; init; }
    [JsonPropertyName("generation")]
    public required long Generation { get; init; }
    [JsonPropertyName("execution_id")]
    public required Guid ExecutionId { get; init; }
    [JsonPropertyName("action_id")]
    public required string ActionId { get; init; }
    /// <summary>requested, interrupted, already_finished or failed. Only a receiver receipt confirms interruption.</summary>
    [JsonPropertyName("state")]
    public required string State { get; init; }
    [JsonPropertyName("requested_at")]
    public required DateTimeOffset RequestedAt { get; init; }
    [JsonPropertyName("completed_at")]
    public DateTimeOffset? CompletedAt { get; init; }
    [JsonPropertyName("error_code")]
    public string? ErrorCode { get; init; }

    /// <summary>branch-sessions.md §8: the branch session of the stopped turn; null = the route's base session.</summary>
    [JsonPropertyName("branch_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? BranchId { get; init; }

    /// <summary>Desktop read-time authorization to continue the latest confirmed interrupted input.</summary>
    [JsonPropertyName("can_resume")]
    public bool CanResume { get; init; }

    /// <summary>The single durable directed continuation message; this does not prove native execution started.</summary>
    [JsonPropertyName("resume_message_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ResumeMessageId { get; init; }
}

public sealed record ResumeReceiverTurnCommand
{
    [JsonPropertyName("stop_request_id")]
    public required Guid StopRequestId { get; init; }
}

public sealed record ReceiverTurnStopReceipt
{
    [JsonPropertyName("request_id")]
    public required Guid RequestId { get; init; }
    [JsonPropertyName("execution_id")]
    public required Guid ExecutionId { get; init; }
    [JsonPropertyName("action_id")]
    public required string ActionId { get; init; }
    [JsonPropertyName("state")]
    public required string State { get; init; }
    [JsonPropertyName("error_code")]
    public string? ErrorCode { get; init; }
}

public sealed record ReceiverTurnControlSyncCommand
{
    /// <summary>branch-sessions.md §8: the branch session being synchronized; omitted = the route's base session.</summary>
    [JsonPropertyName("branch_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? BranchId { get; init; }
    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }
    [JsonPropertyName("receiver_instance_id")]
    public required Guid ReceiverInstanceId { get; init; }
    [JsonPropertyName("generation")]
    public required long Generation { get; init; }
    [JsonPropertyName("execution_id")]
    public Guid? ExecutionId { get; init; }
    [JsonPropertyName("action_id")]
    public string? ActionId { get; init; }
    [JsonPropertyName("receipt")]
    public ReceiverTurnStopReceipt? Receipt { get; init; }
}

public sealed record ReceiverTurnControlSyncResult
{
    [JsonPropertyName("stop_request")]
    public ReceiverTurnStopView? StopRequest { get; init; }
}

/// <summary>Separate display/control projection; never replaces a different route's workspace, runtime or costs.</summary>
public sealed record ReceiverTurnTargetView
{
    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }
    [JsonPropertyName("project_name")]
    public required string ProjectName { get; init; }
    [JsonPropertyName("root_task_id")]
    public Guid? RootTaskId { get; init; }
    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }
    [JsonPropertyName("agent_name")]
    public required string AgentName { get; init; }
    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }
    [JsonPropertyName("connector_id")]
    public required Guid ConnectorId { get; init; }
    [JsonPropertyName("receiver_instance_id")]
    public required Guid ReceiverInstanceId { get; init; }
    [JsonPropertyName("generation")]
    public required long Generation { get; init; }
    [JsonPropertyName("active_turn")]
    public required ReceiverActiveTurn ActiveTurn { get; init; }
    [JsonPropertyName("turn_stop")]
    public ReceiverTurnStopView? TurnStop { get; init; }
    [JsonPropertyName("can_stop")]
    public bool CanStop { get; init; }
}
