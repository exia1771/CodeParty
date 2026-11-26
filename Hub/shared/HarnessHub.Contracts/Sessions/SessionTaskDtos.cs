using System.Text.Json.Serialization;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts.Sessions;

/// <summary>
/// Session tasks (docs/contracts/session-tasks.md): the "one thing" a harness is doing in one session
/// (conversation × member × branch), declared by the harness or inferred by the Hub from its plan.
/// Not a delegation Task/Run; no events, tokens or costs. Reads are desktop-only.
/// </summary>
public static class SessionTaskLimits
{
    public const int MaxTitleLength = 300;
    public const int MaxSummaryLength = 500;
    public const int MaxScopeEntries = 20;
    public const int MaxScopeEntryLength = 256;
    /// <summary>Tasks kept per (project, membership, branch); the earliest-ended go first.</summary>
    public const int RetainedPerRoute = 100;
    /// <summary>Newest activity items kept per step in a task's plan snapshot.</summary>
    public const int MaxItemsPerStep = 20;
}

public static class SessionTaskStatuses
{
    /// <summary>The session's current task; at most one per session.</summary>
    public const string Active = "active";
    public const string Completed = "completed";
    public const string Abandoned = "abandoned";
    /// <summary>Ended because another task started.</summary>
    public const string Replaced = "replaced";
    /// <summary>Ended because the native session was replaced or reset.</summary>
    public const string Interrupted = "interrupted";
}

public static class SessionTaskOrigins
{
    /// <summary>The harness declared it through session_tasks.set.</summary>
    public const string Declared = "declared";
    /// <summary>The Hub inferred it from plan changes; an observation, never presented as a harness statement.</summary>
    public const string Inferred = "inferred";
}

/// <summary>Payload of session_tasks.set (HTTP command / MCP session_tasks_set).</summary>
public sealed record SetSessionTaskCommand
{
    /// <summary>active (default), completed or abandoned.</summary>
    [JsonPropertyName("status")]
    public string? Status { get; init; }

    /// <summary>Required for active; optional when ending the current task.</summary>
    [JsonPropertyName("title")]
    public string? Title { get; init; }

    [JsonPropertyName("summary")]
    public string? Summary { get; init; }

    /// <summary>Modules or paths the task touches; stored for later duplicate-work hints.</summary>
    [JsonPropertyName("scope")]
    public IReadOnlyList<string>? Scope { get; init; }
}

public sealed record SessionTaskSetResult
{
    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("origin")]
    public required string Origin { get; init; }

    /// <summary>The task this call ended as replaced, if any.</summary>
    [JsonPropertyName("replaced_task_id")]
    public Guid? ReplacedTaskId { get; init; }
}

/// <summary>The plan a task last carried, kept for history (thought text is never stored).</summary>
public sealed record SessionTaskPlanSnapshot
{
    [JsonPropertyName("plan")]
    public required IReadOnlyList<ReceiverWorkPlanEntry> Plan { get; init; }

    [JsonPropertyName("steps")]
    public required IReadOnlyList<ReceiverWorkStep> Steps { get; init; }

    [JsonPropertyName("plan_updated_at")]
    public DateTimeOffset? PlanUpdatedAt { get; init; }
}

/// <summary>One task of one friend's session, desktop only.</summary>
public sealed record SessionTaskView
{
    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }

    [JsonPropertyName("agent_name")]
    public required string AgentName { get; init; }

    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }

    [JsonPropertyName("branch_id")]
    public required Guid BranchId { get; init; }

    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    /// <summary><see cref="SessionTaskOrigins"/>.</summary>
    [JsonPropertyName("origin")]
    public required string Origin { get; init; }

    /// <summary><see cref="SessionTaskStatuses"/>.</summary>
    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("summary")]
    public string? Summary { get; init; }

    [JsonPropertyName("scope")]
    public IReadOnlyList<string> Scope { get; init; } = Array.Empty<string>();

    [JsonPropertyName("started_at")]
    public required DateTimeOffset StartedAt { get; init; }

    [JsonPropertyName("ended_at")]
    public DateTimeOffset? EndedAt { get; init; }

    [JsonPropertyName("updated_at")]
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>From the task's last plan; null when it never had one (not 0).</summary>
    [JsonPropertyName("steps_total")]
    public int? StepsTotal { get; init; }

    [JsonPropertyName("steps_completed")]
    public int? StepsCompleted { get; init; }

    /// <summary>Null when the task never carried a plan.</summary>
    [JsonPropertyName("plan")]
    public SessionTaskPlanSnapshot? Plan { get; init; }

    /// <summary>True when the task belongs to an earlier native session than the route's current one in this branch.</summary>
    [JsonPropertyName("previous_session")]
    public required bool PreviousSession { get; init; }
}

public sealed record SessionTaskListView
{
    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    [JsonPropertyName("branch_id")]
    public required Guid BranchId { get; init; }

    /// <summary>Current tasks first, then newest started first.</summary>
    [JsonPropertyName("items")]
    public required IReadOnlyList<SessionTaskView> Items { get; init; }
}
