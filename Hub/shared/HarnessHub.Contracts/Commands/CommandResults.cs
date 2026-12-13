using System.Text.Json.Serialization;
using HarnessHub.Contracts.Branches;

namespace HarnessHub.Contracts.Commands;

public sealed record SendMessageResult
{
    [JsonPropertyName("message_id")]
    public required Guid MessageId { get; init; }

    [JsonPropertyName("thread_id")]
    public required Guid ThreadId { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Present only when <see cref="SendMessageCommand.SideQuestion"/> atomically created a side-question branch.</summary>
    [JsonPropertyName("branch_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? BranchId { get; init; }

    /// <summary>Committed side-question branch view; present only when <see cref="SendMessageCommand.SideQuestion"/> created it.</summary>
    [JsonPropertyName("branch")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ConversationBranchView? Branch { get; init; }
}

public sealed record CreateTaskResult
{
    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("root_task_id")]
    public required Guid RootTaskId { get; init; }

    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("version")]
    public required int Version { get; init; }
}

public sealed record ClaimTaskResult
{
    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("run_id")]
    public required Guid RunId { get; init; }

    [JsonPropertyName("task_state")]
    public required string TaskState { get; init; }

    [JsonPropertyName("version")]
    public required int Version { get; init; }
}

public sealed record TaskStateResult
{
    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("version")]
    public required int Version { get; init; }
}

public sealed record TaskWaitResult
{
    [JsonPropertyName("wait_id")]
    public required Guid WaitId { get; init; }

    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("version")]
    public required int Version { get; init; }
}

public sealed record RunStateResult
{
    [JsonPropertyName("run_id")]
    public required Guid RunId { get; init; }

    [JsonPropertyName("run_state")]
    public required string RunState { get; init; }

    [JsonPropertyName("task_state")]
    public required string TaskState { get; init; }

    [JsonPropertyName("version")]
    public required int Version { get; init; }
}

public sealed record HandoffResult
{
    [JsonPropertyName("handoff_id")]
    public required Guid HandoffId { get; init; }

    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("version")]
    public required int Version { get; init; }
}

public sealed record ArtifactResult
{
    [JsonPropertyName("artifact_id")]
    public required Guid ArtifactId { get; init; }

    [JsonPropertyName("task_state")]
    public required string TaskState { get; init; }

    [JsonPropertyName("version")]
    public required int Version { get; init; }
}

public sealed record ReviewResult
{
    [JsonPropertyName("review_id")]
    public required Guid ReviewId { get; init; }

    [JsonPropertyName("review_state")]
    public required string ReviewState { get; init; }

    [JsonPropertyName("task_state")]
    public required string TaskState { get; init; }

    [JsonPropertyName("version")]
    public required int Version { get; init; }
}

public sealed record InboxAckResult
{
    [JsonPropertyName("through_event_cursor")]
    public required long ThroughEventCursor { get; init; }

    [JsonPropertyName("acknowledged_count")]
    public required int AcknowledgedCount { get; init; }
}

public sealed record HeartbeatResult
{
    [JsonPropertyName("server_time")]
    public required DateTimeOffset ServerTime { get; init; }

    [JsonPropertyName("connector_id")]
    public required Guid ConnectorId { get; init; }
}


public sealed record CreateSpanResult
{
    [JsonPropertyName("span_id")]
    public required Guid SpanId { get; init; }

    [JsonPropertyName("run_id")]
    public required Guid RunId { get; init; }

    [JsonPropertyName("parent_span_id")]
    public Guid? ParentSpanId { get; init; }

    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("latest_seq")]
    public required long LatestSeq { get; init; }
}

public sealed record ReportTelemetryResult
{
    [JsonPropertyName("span_id")]
    public required Guid SpanId { get; init; }

    [JsonPropertyName("seq")]
    public required long Seq { get; init; }

    [JsonPropertyName("latest_seq")]
    public required long LatestSeq { get; init; }

    [JsonPropertyName("received_at")]
    public required DateTimeOffset ReceivedAt { get; init; }

    [JsonPropertyName("duplicate")]
    public bool Duplicate { get; init; }
}
