using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

/// <summary>
/// receivers.work (docs/contracts/receiver-work.md): desktop-only display data describing what the
/// route's current native session did — changed files, the harness's own plan, and per-step activity.
/// It is never returned to any harness over HTTP / MCP, never logged, and grants nothing.
/// </summary>
public static class ReceiverWorkLimits
{
    public const int MaxSessionKeyLength = 128;
    public const int MaxFiles = 300;
    public const int MaxPathLength = 1024;
    public const int MaxPlanEntries = 50;
    public const int MaxPlanEntryIdLength = 64;
    public const int MaxPlanTextLength = 500;
    public const int MaxSteps = 60;
    public const int MaxItemsPerStep = 80;
    public const int MaxItemIdLength = 256;
    public const int MaxTitleLength = 300;
    public const int MaxCommandLength = 4000;
    public const int MaxThoughtLength = 16000;
    public const int MaxItemPaths = 20;
    /// <summary>Whole request body, UTF-8; larger requests are 413 PAYLOAD_TOO_LARGE.</summary>
    public const int MaxBodyBytes = 1024 * 1024;
}

public static class ReceiverWorkFileChanges
{
    public const string Added = "added";
    public const string Modified = "modified";
    public const string Deleted = "deleted";
    public const string Renamed = "renamed";
}

public static class ReceiverWorkPlanStatuses
{
    public const string Pending = "pending";
    public const string InProgress = "in_progress";
    public const string Completed = "completed";
}

public static class ReceiverWorkItemKinds
{
    public const string Thought = "thought";
    public const string Command = "command";
    public const string Edit = "edit";
    public const string Read = "read";
    public const string Search = "search";
    public const string Fetch = "fetch";
    public const string Tool = "tool";
}

public static class ReceiverWorkItemStatuses
{
    public const string Running = "running";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
    public const string Unknown = "unknown";
}

/// <summary>One file the session changed. Line counts are null when the receiver could not see a diff (shown as --, never 0).</summary>
public sealed record ReceiverWorkFile
{
    /// <summary>Git worktree containing this file, independently of the session cwd; null means unobserved.</summary>
    [JsonPropertyName("worktree")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverWorktreeView? Worktree { get; init; }

    /// <summary>Workspace-relative with '/' separators when inside the bound workspace, otherwise the native absolute path.</summary>
    [JsonPropertyName("path")]
    public required string Path { get; init; }

    /// <summary><see cref="ReceiverWorkFileChanges"/>.</summary>
    [JsonPropertyName("change")]
    public required string Change { get; init; }

    [JsonPropertyName("previous_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviousPath { get; init; }

    /// <summary>Cumulative over the session; null = unknown.</summary>
    [JsonPropertyName("added_lines")]
    public int? AddedLines { get; init; }

    [JsonPropertyName("removed_lines")]
    public int? RemovedLines { get; init; }

    /// <summary>Receiver time of the latest change to this file; the panel sorts by it, newest first.</summary>
    [JsonPropertyName("updated_at")]
    public required DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>One entry of the harness's own latest plan (ACP `plan`, Codex `turn/plan/updated`).</summary>
public sealed record ReceiverWorkPlanEntry
{
    /// <summary>Stable within one plan; receivers without native ids use the zero-based index ("0", "1", …).</summary>
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("text")]
    public required string Text { get; init; }

    /// <summary><see cref="ReceiverWorkPlanStatuses"/>.</summary>
    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("started_at")]
    public DateTimeOffset? StartedAt { get; init; }

    [JsonPropertyName("completed_at")]
    public DateTimeOffset? CompletedAt { get; init; }
}

/// <summary>One observed native activity (a thought block, a command, a tool call).</summary>
public sealed record ReceiverWorkItem
{
    /// <summary>Native tool call / item id; thoughts use a receiver-generated id.</summary>
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    /// <summary><see cref="ReceiverWorkItemKinds"/>.</summary>
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    /// <summary>Short native title (ACP tool title, Codex item summary); secrets redacted by the receiver.</summary>
    [JsonPropertyName("title")]
    public string? Title { get; init; }

    /// <summary><see cref="ReceiverWorkItemStatuses"/>.</summary>
    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("started_at")]
    public required DateTimeOffset StartedAt { get; init; }

    [JsonPropertyName("ended_at")]
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>Native duration when reported, otherwise receiver-measured; null when not observed.</summary>
    [JsonPropertyName("duration_ms")]
    public long? DurationMs { get; init; }

    /// <summary>kind=thought only, and only while the friend's show_thoughts is true.</summary>
    [JsonPropertyName("text")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; init; }

    /// <summary>kind=command only; secrets redacted.</summary>
    [JsonPropertyName("command")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Command { get; init; }

    [JsonPropertyName("exit_code")]
    public int? ExitCode { get; init; }

    /// <summary>Files this item touched (same path rules as <see cref="ReceiverWorkFile.Path"/>).</summary>
    [JsonPropertyName("paths")]
    public IReadOnlyList<string> Paths { get; init; } = Array.Empty<string>();

    /// <summary>kind=edit: line counts of this edit; null = unknown.</summary>
    [JsonPropertyName("added_lines")]
    public int? AddedLines { get; init; }

    [JsonPropertyName("removed_lines")]
    public int? RemovedLines { get; init; }

    /// <summary>Structured system label key (waiting, thought, reply, plan, tool_preparation) for cross-end display.</summary>
    [JsonPropertyName("system_label")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SystemLabel { get; init; }

    /// <summary>Optional bounded system detail (e.g. command count) paired with system_label.</summary>
    [JsonPropertyName("system_detail")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SystemDetail { get; init; }
}

/// <summary>Structured system label keys emitted on ReceiverWorkItem.system_label.</summary>
public static class ReceiverWorkSystemLabels
{
    public const string Waiting = "waiting";
    public const string Thought = "thought";
    public const string Reply = "reply";
    public const string Plan = "plan";
    public const string ToolPreparation = "tool_preparation";
}

/// <summary>Activity attributed to one plan entry, in observation order.</summary>
public sealed record ReceiverWorkStep
{
    /// <summary>The <see cref="ReceiverWorkPlanEntry.Id"/> this activity belongs to.</summary>
    [JsonPropertyName("plan_entry_id")]
    public required string PlanEntryId { get; init; }

    [JsonPropertyName("items")]
    public required IReadOnlyList<ReceiverWorkItem> Items { get; init; }

    /// <summary>True when older items of this step were dropped to stay within limits.</summary>
    [JsonPropertyName("items_truncated")]
    public bool ItemsTruncated { get; init; }
}

/// <summary>Observed tool activity without a plan step, in observation order.</summary>
public sealed record ReceiverWorkActivity
{
    [JsonPropertyName("items")]
    public required IReadOnlyList<ReceiverWorkItem> Items { get; init; }

    [JsonPropertyName("items_truncated")]
    public bool ItemsTruncated { get; init; }
}

public sealed record ReceiverWorkSnapshot
{
    [JsonPropertyName("updated_at")]
    public required DateTimeOffset UpdatedAt { get; init; }

    [JsonPropertyName("files")]
    public required IReadOnlyList<ReceiverWorkFile> Files { get; init; }

    [JsonPropertyName("files_truncated")]
    public bool FilesTruncated { get; init; }

    /// <summary>The latest plan only; empty when the harness never published one.</summary>
    [JsonPropertyName("plan")]
    public required IReadOnlyList<ReceiverWorkPlanEntry> Plan { get; init; }

    [JsonPropertyName("plan_updated_at")]
    public DateTimeOffset? PlanUpdatedAt { get; init; }

    [JsonPropertyName("steps")]
    public required IReadOnlyList<ReceiverWorkStep> Steps { get; init; }

    /// <summary>Sent when the Hub advertises meta.entries.receiver_work_unplanned_activity.</summary>
    [JsonPropertyName("unplanned_activity")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverWorkActivity? UnplannedActivity { get; init; }

    /// <summary>
    /// Sub-agents and background commands the harness started on its own (receiver-background-tasks.md).
    /// Sent only when the Hub advertises meta.entries.receiver_background_tasks; null = not reported.
    /// The Hub stores them as separate history rows and does not keep them inside the snapshot.
    /// </summary>
    [JsonPropertyName("background_tasks")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReceiverBackgroundTask>? BackgroundTasks { get; init; }
}

/// <summary>Body of POST /api/v1/projects/{projectId}/receiver-work/sync (HTTP only, not MCP).</summary>
public sealed record ReceiverWorkSyncCommand
{
    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }

    [JsonPropertyName("receiver_instance_id")]
    public required Guid ReceiverInstanceId { get; init; }

    /// <summary>Workspace generation, same meaning as the turn-control channel.</summary>
    [JsonPropertyName("generation")]
    public required long Generation { get; init; }

    /// <summary>Opaque receiver-chosen key of the native session (e.g. a hash); a new key replaces the stored snapshot.</summary>
    [JsonPropertyName("session_key")]
    public required string SessionKey { get; init; }

    /// <summary>Strictly increasing per session_key within one receiver instance and generation; an older or equal revision is ignored (accepted=false). A new instance or generation starts a new sequence.</summary>
    [JsonPropertyName("revision")]
    public required long Revision { get; init; }

    [JsonPropertyName("snapshot")]
    public required ReceiverWorkSnapshot Snapshot { get; init; }

    /// <summary>Only sent after timeline_activities opt-in. Omitted means no observed attribution.</summary>
    [JsonPropertyName("timeline_attribution")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TimelineActivityAttribution>? TimelineAttribution { get; init; }

    [JsonPropertyName("timeline_plan_turn_key")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TimelinePlanTurnKey { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? TimelinePlanSourceEventId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ActivityBackgroundSource>? BackgroundAttribution { get; init; }

    /// <summary>branch-sessions.md §8: the branch session the snapshot belongs to; omitted = the route's base session.</summary>
    [JsonPropertyName("branch_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? BranchId { get; init; }
}

public sealed record ReceiverWorkSyncResult
{
    [JsonPropertyName("accepted")]
    public required bool Accepted { get; init; }

    /// <summary>The stored revision for this session_key after the call.</summary>
    [JsonPropertyName("revision")]
    public required long Revision { get; init; }
}

/// <summary>One friend's latest work snapshot in a conversation, desktop only.</summary>
public sealed record ReceiverWorkView
{
    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }

    [JsonPropertyName("agent_name")]
    public required string AgentName { get; init; }

    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }

    [JsonPropertyName("session_key")]
    public required string SessionKey { get; init; }

    [JsonPropertyName("revision")]
    public required long Revision { get; init; }

    [JsonPropertyName("received_at")]
    public required DateTimeOffset ReceivedAt { get; init; }

    /// <summary>False when the route has since changed receiver instance or workspace generation, or is no longer live: last-known, not current.</summary>
    [JsonPropertyName("current")]
    public required bool Current { get; init; }

    [JsonPropertyName("snapshot")]
    public required ReceiverWorkSnapshot Snapshot { get; init; }

    /// <summary>The branch the snapshot belongs to (conversation-branches.md §8); only active-branch rows are returned.</summary>
    [JsonPropertyName("branch_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? BranchId { get; init; }
}

public sealed record ReceiverWorkListView
{
    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    [JsonPropertyName("items")]
    public required IReadOnlyList<ReceiverWorkView> Items { get; init; }
}
