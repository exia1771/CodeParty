using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

/// <summary>
/// Background tasks (docs/contracts/receiver-background-tasks.md): work a harness started on its own
/// that keeps running outside the current turn — sub-agents (helpers) and background commands.
/// Receiver-described, desktop-only display data riding on the receivers.work sync; it needs no user
/// approval, grants nothing, and is never returned to any harness over HTTP / MCP.
/// </summary>
public static class ReceiverBackgroundTaskLimits
{
    /// <summary>Most tasks in one snapshot; the receiver keeps running ones first, then the most recently updated.</summary>
    public const int MaxTasks = 50;
    public const int MaxIdLength = 256;
    public const int MaxTitleLength = 300;
    public const int MaxDetailLength = 4000;
    public const int MaxAgentLabelLength = 200;
    public const int MaxModelLength = 200;
    public const int MaxLatestActivityLength = 300;
    public const int MaxResultLength = 8000;
    public const int MaxOperationFieldLength = 128;
    public const int MaxOperationSummaryLength = 240;
    public const int MaxOperationFiles = 8;
    public const long MaxOperationDurationMs = 31_536_000_000;
    /// <summary>Latest distinct tool operations kept per helper and allowed per reported task.</summary>
    public const int RetainedOperationsPerTask = 256;
    /// <summary>Server-side history kept per (conversation, friend, branch); the oldest records beyond it are pruned.</summary>
    public const int RetainedPerRoute = 200;
    /// <summary>Most hits one background-task search returns (newest started first).</summary>
    public const int MaxSearchHits = 100;
}

public static class ReceiverBackgroundTaskKinds
{
    /// <summary>A helper agent the harness spawned (Codex collab spawnAgent / sub-agent thread, DSH subagent).</summary>
    public const string Subagent = "subagent";
    /// <summary>A shell command left running in the background (DSH run_in_background / promoted job).</summary>
    public const string Command = "command";
    /// <summary>Any other detached native job.</summary>
    public const string Other = "other";
}

/// <summary>
/// One background task as the receiver last observed it. Status values are <see cref="ReceiverWorkItemStatuses"/>.
/// Text fields are redacted by the receiver with the same secret rules as receivers.work.
/// </summary>
public sealed record ReceiverBackgroundTask
{
    /// <summary>Native id (Codex agent thread id, DSH subagent / job id); unique within one snapshot.</summary>
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    /// <summary><see cref="ReceiverBackgroundTaskKinds"/>.</summary>
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    /// <summary>Short native label (DSH description, first line of the prompt / command).</summary>
    [JsonPropertyName("title")]
    public string? Title { get; init; }

    /// <summary>The prompt given to a sub-agent or the command line of a background command.</summary>
    [JsonPropertyName("detail")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Detail { get; init; }

    /// <summary>Native helper name / path / preset when the harness reports one (e.g. Codex agentPath).</summary>
    [JsonPropertyName("agent_label")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AgentLabel { get; init; }

    /// <summary>Model the harness requested or resolved for a sub-agent; null when not reported.</summary>
    [JsonPropertyName("model")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; init; }

    /// <summary><see cref="ReceiverWorkItemStatuses"/>.</summary>
    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("started_at")]
    public required DateTimeOffset StartedAt { get; init; }

    [JsonPropertyName("ended_at")]
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>Native or receiver-measured duration; null when not observed.</summary>
    [JsonPropertyName("duration_ms")]
    public long? DurationMs { get; init; }

    /// <summary>Receiver time of the latest observed change of this task.</summary>
    [JsonPropertyName("updated_at")]
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>kind=command only, when the native side reported it.</summary>
    [JsonPropertyName("exit_code")]
    public int? ExitCode { get; init; }

    /// <summary>Native activities observed inside the task (sub-agent tool calls); null when not observable — never shown as 0.</summary>
    [JsonPropertyName("activity_count")]
    public int? ActivityCount { get; init; }

    /// <summary>Title of the latest observed activity inside the task.</summary>
    [JsonPropertyName("latest_activity")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LatestActivity { get; init; }

    /// <summary>Final answer / status message / output tail the harness reported; the receiver keeps the end when it is too long.</summary>
    [JsonPropertyName("result")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Result { get; init; }

    [JsonPropertyName("result_truncated")]
    public bool ResultTruncated { get; init; }

    /// <summary>Optional native tool observations, only on a subagent. Omission preserves stored history.</summary>
    [JsonPropertyName("operations")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReceiverBackgroundTaskOperation>? Operations { get; init; }

    /// <summary>Optional structured key for system-generated task titles.</summary>
    [JsonPropertyName("title_key")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TitleKey { get; init; }

    /// <summary>Optional structured key for system-generated latest activity text.</summary>
    [JsonPropertyName("latest_activity_key")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LatestActivityKey { get; init; }

    /// <summary>Optional structured key for system-generated terminal result summaries.</summary>
    [JsonPropertyName("result_key")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResultKey { get; init; }
}

/// <summary>One tool action observed by the receiver, without arguments, prompts or results.</summary>
public sealed record ReceiverBackgroundTaskOperation
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("tool")]
    public required string Tool { get; init; }

    [JsonPropertyName("at")]
    public required DateTimeOffset At { get; init; }

    /// <summary>Bounded display label without native arguments, prompts, queries or output.</summary>
    [JsonPropertyName("summary")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Summary { get; init; }

    [JsonPropertyName("status")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Status { get; init; }

    [JsonPropertyName("duration_ms")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? DurationMs { get; init; }

    [JsonPropertyName("exit_code")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ExitCode { get; init; }

    [JsonPropertyName("files")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReceiverBackgroundTaskOperationFile>? Files { get; init; }

    /// <summary>ID from a successful Hub messages_send receipt.</summary>
    [JsonPropertyName("message_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? MessageId { get; init; }
}

/// <summary>A file target supplied by the receiver's native tool event.</summary>
public sealed record ReceiverBackgroundTaskOperationFile
{
    [JsonPropertyName("path")]
    public required string Path { get; init; }

    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("previous_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviousPath { get; init; }

    [JsonPropertyName("added_lines")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AddedLines { get; init; }

    [JsonPropertyName("removed_lines")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RemovedLines { get; init; }
}

/// <summary>The retained operation history of one stored helper, desktop only.</summary>
public sealed record BackgroundTaskHistoryView
{
    /// <summary>Oldest to newest within the retained window. Null means the receiver has never sent history.</summary>
    [JsonPropertyName("operations")]
    public required IReadOnlyList<ReceiverBackgroundTaskOperation>? Operations { get; init; }
}

/// <summary>One stored background task of a friend in a conversation branch, desktop only.</summary>
public sealed record BackgroundTaskView
{
    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }

    [JsonPropertyName("agent_name")]
    public required string AgentName { get; init; }

    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }

    [JsonPropertyName("branch_id")]
    public required Guid BranchId { get; init; }

    /// <summary>The native session the task was observed in (receivers.work session_key).</summary>
    [JsonPropertyName("session_key")]
    public required string SessionKey { get; init; }

    /// <summary>Hub time of the last sync that carried this task.</summary>
    [JsonPropertyName("received_at")]
    public required DateTimeOffset ReceivedAt { get; init; }

    /// <summary>
    /// True only while the reporting receiver instance, workspace generation and native session are still the
    /// route's current, live ones. False = last-known record: a "running" status is no longer confirmed.
    /// </summary>
    [JsonPropertyName("live")]
    public required bool Live { get; init; }

    [JsonPropertyName("task")]
    public required ReceiverBackgroundTask Task { get; init; }
}

public sealed record BackgroundTaskListView
{
    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    /// <summary>The branch whose tasks are listed (the requested one, or the active branch).</summary>
    [JsonPropertyName("branch_id")]
    public required Guid BranchId { get; init; }

    /// <summary>Live running first, then newest started first.</summary>
    [JsonPropertyName("items")]
    public required IReadOnlyList<BackgroundTaskView> Items { get; init; }
}

public static class BackgroundTaskSearchFields
{
    public const string Title = "title";
    public const string Detail = "detail";
    public const string Result = "result";
    public const string LatestActivity = "latest_activity";
    public const string AgentLabel = "agent_label";
}

/// <summary>One background task whose text contains the query; excerpt rules match MessageSearchHitView.</summary>
public sealed record BackgroundTaskSearchHitView
{
    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }

    [JsonPropertyName("agent_name")]
    public required string AgentName { get; init; }

    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }

    [JsonPropertyName("branch_id")]
    public required Guid BranchId { get; init; }

    [JsonPropertyName("session_key")]
    public required string SessionKey { get; init; }

    [JsonPropertyName("task_id")]
    public required string TaskId { get; init; }

    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("title")]
    public string? Title { get; init; }

    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("live")]
    public required bool Live { get; init; }

    [JsonPropertyName("started_at")]
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary><see cref="BackgroundTaskSearchFields"/>: the first field (title, detail, result, latest_activity, agent_label) that contains the query.</summary>
    [JsonPropertyName("field")]
    public required string Field { get; init; }

    /// <summary>At most 320 UTF-16 units around the first match; plain text, never re-interpreted as markup.</summary>
    [JsonPropertyName("excerpt")]
    public required string Excerpt { get; init; }

    [JsonPropertyName("match_start")]
    public required int MatchStart { get; init; }

    [JsonPropertyName("match_length")]
    public required int MatchLength { get; init; }
}

public sealed record BackgroundTaskSearchResult
{
    /// <summary>Newest started first, at most <see cref="ReceiverBackgroundTaskLimits.MaxSearchHits"/>.</summary>
    [JsonPropertyName("items")]
    public required IReadOnlyList<BackgroundTaskSearchHitView> Items { get; init; }

    /// <summary>True when more records matched than were returned.</summary>
    [JsonPropertyName("truncated")]
    public bool Truncated { get; init; }
}
