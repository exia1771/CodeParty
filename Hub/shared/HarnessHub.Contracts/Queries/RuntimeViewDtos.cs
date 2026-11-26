using System.Text.Json.Serialization;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Telemetry;

namespace HarnessHub.Contracts.Queries;

public sealed record UsageMetricSummary
{
    [JsonPropertyName("value")]
    public long? Value { get; init; }

    [JsonPropertyName("quality")]
    public required string Quality { get; init; }

    [JsonPropertyName("completeness")]
    public required string Completeness { get; init; }
}

public sealed record UsageCostSummary
{
    [JsonPropertyName("currency")]
    public required string Currency { get; init; }

    [JsonPropertyName("amount")]
    public string? Amount { get; init; }

    [JsonPropertyName("quality")]
    public required string Quality { get; init; }

    [JsonPropertyName("completeness")]
    public required string Completeness { get; init; }
}

/// <summary>Backend aggregation of reported telemetry. Null means unknown, never zero.</summary>
public sealed record UsageSummaryView
{
    [JsonPropertyName("input_tokens")]
    public required UsageMetricSummary InputTokens { get; init; }

    [JsonPropertyName("output_tokens")]
    public required UsageMetricSummary OutputTokens { get; init; }

    [JsonPropertyName("total_tokens")]
    public required UsageMetricSummary TotalTokens { get; init; }

    [JsonPropertyName("cost_by_currency")]
    public required IReadOnlyList<UsageCostSummary> CostByCurrency { get; init; }

    /// <summary>Context is a per-node instantaneous window and is never summed.</summary>
    [JsonPropertyName("context")]
    public string? Context { get; init; }

    [JsonPropertyName("scope")]
    public required string Scope { get; init; }

    [JsonPropertyName("scope_id")]
    public Guid? ScopeId { get; init; }

    [JsonPropertyName("as_of")]
    public DateTimeOffset? AsOf { get; init; }
}

public static class UsageScopes
{
    public const string Project = "project";
    public const string Task = "task";
    public const string Run = "run";
    public const string Agent = "agent";
}

public sealed record TelemetryNodeView
{
    [JsonPropertyName("span_id")]
    public required Guid SpanId { get; init; }

    [JsonPropertyName("parent_span_id")]
    public Guid? ParentSpanId { get; init; }

    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("label")]
    public required string Label { get; init; }

    [JsonPropertyName("external_reference")]
    public string? ExternalReference { get; init; }

    [JsonPropertyName("latest_seq")]
    public required long LatestSeq { get; init; }

    [JsonPropertyName("received_at")]
    public DateTimeOffset? ReceivedAt { get; init; }

    [JsonPropertyName("freshness")]
    public required string Freshness { get; init; }

    [JsonPropertyName("quality")]
    public required string Quality { get; init; }

    [JsonPropertyName("children_visibility")]
    public required string ChildrenVisibility { get; init; }

    [JsonPropertyName("over_limit")]
    public bool OverLimit { get; init; }

    [JsonPropertyName("latest")]
    public RuntimeReport? Latest { get; init; }

    [JsonPropertyName("children")]
    public required IReadOnlyList<TelemetryNodeView> Children { get; init; }
}

public sealed record RunTreeView
{
    [JsonPropertyName("run_id")]
    public required Guid RunId { get; init; }

    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }

    [JsonPropertyName("attempt_number")]
    public required int AttemptNumber { get; init; }

    [JsonPropertyName("execution_state")]
    public required string ExecutionState { get; init; }

    [JsonPropertyName("started_at")]
    public DateTimeOffset? StartedAt { get; init; }

    [JsonPropertyName("ended_at")]
    public DateTimeOffset? EndedAt { get; init; }

    [JsonPropertyName("root")]
    public TelemetryNodeView? Root { get; init; }
}

public sealed record MemberRunStatusView
{
    [JsonPropertyName("run_id")]
    public required Guid RunId { get; init; }

    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("task_title")]
    public required string TaskTitle { get; init; }

    [JsonPropertyName("execution_state")]
    public required string ExecutionState { get; init; }

    [JsonPropertyName("freshness")]
    public required string Freshness { get; init; }

    [JsonPropertyName("received_at")]
    public DateTimeOffset? ReceivedAt { get; init; }

    [JsonPropertyName("quality")]
    public required string Quality { get; init; }

    [JsonPropertyName("children_visibility")]
    public required string ChildrenVisibility { get; init; }

    [JsonPropertyName("over_limit")]
    public bool OverLimit { get; init; }

    [JsonPropertyName("latest")]
    public RuntimeReport? Latest { get; init; }
}

public sealed record MemberStatusView
{
    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }

    [JsonPropertyName("active_run_count")]
    public required int ActiveRunCount { get; init; }

    [JsonPropertyName("runs")]
    public required IReadOnlyList<MemberRunStatusView> Runs { get; init; }
}

/// <summary>Consistent first-screen data read inside one short transaction.</summary>
public sealed record ProjectSnapshotView
{
    [JsonPropertyName("active_receiver_turns")]
    public IReadOnlyList<HarnessHub.Contracts.Receivers.ReceiverTurnTargetView> ActiveReceiverTurns { get; init; } = [];

    [JsonPropertyName("project")]
    public required ProjectView Project { get; init; }

    [JsonPropertyName("members")]
    public required IReadOnlyList<MemberView> Members { get; init; }

    [JsonPropertyName("recent_messages")]
    public required IReadOnlyList<MessageView> RecentMessages { get; init; }

    [JsonPropertyName("tasks")]
    public required IReadOnlyList<TaskSummaryView> Tasks { get; init; }

    [JsonPropertyName("active_runs")]
    public required IReadOnlyList<RunTreeView> ActiveRuns { get; init; }

    [JsonPropertyName("usage")]
    public required UsageSummaryView Usage { get; init; }

    [JsonPropertyName("event_cursor")]
    public required long EventCursor { get; init; }

    [JsonPropertyName("generated_at")]
    public required DateTimeOffset GeneratedAt { get; init; }
}
