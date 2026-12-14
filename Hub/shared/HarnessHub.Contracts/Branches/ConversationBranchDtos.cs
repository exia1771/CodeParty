using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Branches;

/// <summary>Fixed limits of conversation branches (conversation-branches.md §2/§7). Meta limits mirror the ones receivers need.</summary>
public static class ConversationBranchLimits
{
    public const int BranchesPerConversation = 200;
    public const int TitleMaxLength = 60;
    public const int AutoTitleMaxLength = 40;
    public const int ContextBranchesPerMessage = 3;

    /// <summary>Total UTF-16 budget of all referenced transcripts of one message, split evenly between them.</summary>
    public const int BranchContextChars = 32_000;

    public const int BranchContextMessages = 200;
}

/// <summary>How a not-yet-applied session generation must open the native session (conversation-branches.md §5).</summary>
public static class BranchSessionModes
{
    /// <summary>Start a new native session for the bound branch (new branch, per-member reset).</summary>
    public const string Fresh = "fresh";

    /// <summary>Reopen this route's native session of the bound branch when the receiver still has one.</summary>
    public const string Resume = "resume";
}

/// <summary>Receipt value: what actually happened to the native history of the bound branch.</summary>
public static class BranchNativeHistories
{
    /// <summary>A new native session was started as requested (fresh mode or generation 0 without a saved session).</summary>
    public const string New = "new";

    /// <summary>The route's earlier native session of this branch was reopened and confirmed by the native protocol.</summary>
    public const string Resumed = "resumed";

    /// <summary>Resume was requested but a new native session was started instead; resume_error_code says why.</summary>
    public const string NotResumed = "not_resumed";
}

public static class BranchResumeErrorCodes
{
    /// <summary>This installation never had (or no longer persists) a durable native session for this route and branch.</summary>
    public const string NoNativeSession = "no_native_session";

    /// <summary>The native side reports the saved session/thread does not exist any more.</summary>
    public const string NotFound = "not_found";

    /// <summary>The native harness or receiver policy cannot reopen sessions (no resume capability, approval-scoped thread, ...).</summary>
    public const string Unsupported = "unsupported";

    /// <summary>The saved session was created in a different actual directory than the current one.</summary>
    public const string WorkspaceChanged = "workspace_changed";

    /// <summary>The native resume call failed or could not be confirmed.</summary>
    public const string NativeRejected = "native_rejected";
}

/// <summary>Public branch metadata; visible to the desktop and to every connector that can read the conversation.</summary>
public sealed record ConversationBranchView
{
    [JsonPropertyName("branch_id")]
    public required Guid BranchId { get; init; }

    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    [JsonPropertyName("side_question_source_branch_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SideQuestionSourceBranchId { get; init; }

    [JsonPropertyName("side_question_source_message_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SideQuestionSourceMessageId { get; init; }

    [JsonPropertyName("is_side_question")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsSideQuestion { get; init; }

    [JsonPropertyName("side_question_recipient_agent_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SideQuestionRecipientAgentId { get; init; }

    /// <summary>Desktop-only explicit folder override. Null inherits the project or receiver workspace.</summary>
    [JsonPropertyName("workspace_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkspacePath { get; init; }

    /// <summary>True after the first public record, including after history is cleared. Null on older servers.</summary>
    [JsonPropertyName("workspace_folder_locked")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? WorkspaceFolderLocked { get; init; }

    /// <summary>1 for the initial branch (all pre-migration messages), then creation order. Never reused.</summary>
    [JsonPropertyName("ordinal")]
    public required int Ordinal { get; init; }

    /// <summary>Effective title: the user's title, else the auto title, else "会话 {ordinal}".</summary>
    [JsonPropertyName("title")]
    public required string Title { get; init; }

    /// <summary>True when <see cref="Title"/> is the user's explicit title.</summary>
    [JsonPropertyName("title_is_custom")]
    public bool TitleIsCustom { get; init; }

    [JsonPropertyName("is_active")]
    public required bool IsActive { get; init; }

    /// <summary>Public messages in the branch, replies and cards included.</summary>
    [JsonPropertyName("message_count")]
    public required int MessageCount { get; init; }

    /// <summary>Last clear boundary for this branch's public timeline.</summary>
    [JsonPropertyName("history_cleared_after_seq")]
    public long HistoryClearedAfterSeq { get; init; }

    /// <summary>All members' cumulative native input plus output tokens, or null if any member is unknown.</summary>
    [JsonPropertyName("estimated_tokens")]
    public long? EstimatedTokens { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Latest of the newest message time and the last time the branch was activated.</summary>
    [JsonPropertyName("last_active_at")]
    public required DateTimeOffset LastActiveAt { get; init; }

    /// <summary>Per-branch version for metadata compare-and-set.</summary>
    [JsonPropertyName("version")]
    public required int Version { get; init; }

    /// <summary>Whether this branch notifies eligible unmentioned friends of user messages.</summary>
    [JsonPropertyName("notify_unmentioned_members")]
    public bool NotifyUnmentionedMembers { get; init; }

    /// <summary>CB-C2 §5: counts and earliest idle deadline, without native report details.</summary>
    [JsonPropertyName("session_summary")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BranchSessionSummaryView? SessionSummary { get; init; }

    /// <summary>Desktop-only single-line summary of the branch's latest visible message or trace activity. Null on older servers or non-admin reads.</summary>
    [JsonPropertyName("latest_trace_summary")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LatestTraceSummary { get; init; }
}

public sealed record BranchSessionSummaryView
{
    [JsonPropertyName("open_members")]
    public required int OpenMembers { get; init; }

    /// <summary>Live sessions with active, queued, waiting-user or background work; unknown reports do not count.</summary>
    [JsonPropertyName("running_members")]
    public required int RunningMembers { get; init; }

    [JsonPropertyName("idle_deadline_at")]
    public DateTimeOffset? IdleDeadlineAt { get; init; }

    /// <summary>Selected receivers which cannot participate in this branch because it is not their base branch.</summary>
    [JsonPropertyName("unsupported_members")]
    public required int UnsupportedMembers { get; init; }
}

public sealed record ConversationBranchesView
{
    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    /// <summary>Guid.Empty when no live branch exists.</summary>
    [JsonPropertyName("active_branch_id")]
    public required Guid ActiveBranchId { get; init; }

    /// <summary>Incremented by every create or switch; the compare-and-set token for the next one.</summary>
    [JsonPropertyName("branch_revision")]
    public required long BranchRevision { get; init; }

    /// <summary>Most recently active first; the active branch is always first.</summary>
    [JsonPropertyName("branches")]
    public required IReadOnlyList<ConversationBranchView> Branches { get; init; }
}

/// <summary>Desktop-only atomic side-question creation metadata carried on the first message (conversation-branches.md §5).</summary>
public sealed record StartSideQuestionInput
{
    /// <summary>Live non-deleted source branch in the same project.</summary>
    [JsonPropertyName("source_branch_id")]
    public required Guid SourceBranchId { get; init; }

    /// <summary>
    /// Optional visible public message anchor in <see cref="SourceBranchId"/> (clicked message or latest message at click time).
    /// Omitted when the source branch had no visible public messages at click time.
    /// </summary>
    [JsonPropertyName("source_message_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SourceMessageId { get; init; }

    /// <summary>
    /// Locked target friend. Required in group conversations; optional (or equal to direct_agent_id) in direct conversations.
    /// </summary>
    [JsonPropertyName("recipient_agent_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? RecipientAgentId { get; init; }
}

/// <summary>Desktop only. Creates an empty branch; CreateOnly keeps the current conversation active.</summary>
public sealed record CreateConversationBranchCommand
{
    [JsonPropertyName("expected_branch_revision")]
    public required long ExpectedBranchRevision { get; init; }

    [JsonPropertyName("expected_active_branch_id")]
    public required Guid ExpectedActiveBranchId { get; init; }

    /// <summary>Creates an inactive branch without requesting receiver sessions. Omitted preserves legacy create-and-switch.</summary>
    [JsonPropertyName("create_only")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CreateOnly { get; init; }

    [JsonPropertyName("side_question_source_branch_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SideQuestionSourceBranchId { get; init; }

    [JsonPropertyName("side_question_source_message_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SideQuestionSourceMessageId { get; init; }

    /// <summary>Optional custom title; omitted means automatic.</summary>
    [JsonPropertyName("title")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; init; }
}

/// <summary>Desktop only. Makes an existing branch active for every member.</summary>
public sealed record SwitchConversationBranchCommand
{
    [JsonPropertyName("expected_branch_revision")]
    public required long ExpectedBranchRevision { get; init; }

    [JsonPropertyName("expected_active_branch_id")]
    public required Guid ExpectedActiveBranchId { get; init; }

    [JsonPropertyName("branch_id")]
    public required Guid BranchId { get; init; }
}

/// <summary>Desktop only. Deletes a branch; deleting the active branch selects another or creates an empty one.</summary>
public sealed record DeleteConversationBranchCommand
{
    [JsonPropertyName("expected_branch_revision")]
    public required long ExpectedBranchRevision { get; init; }

    [JsonPropertyName("expected_active_branch_id")]
    public required Guid ExpectedActiveBranchId { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }
}

/// <summary>Desktop only. Null title returns the branch to its automatic title.</summary>
public sealed record RenameConversationBranchCommand
{
    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("title")]
    public string? Title { get; init; }
}

/// <summary>Desktop only. Updates optional message delivery and workspace settings for the named branch.</summary>
public sealed record UpdateConversationBranchSettingsCommand
{
    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("notify_unmentioned_members")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? NotifyUnmentionedMembers { get; init; }

    /// <summary>Omitted leaves the workspace unchanged. An empty string restores the inherited workspace.</summary>
    [JsonPropertyName("workspace_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkspacePath { get; init; }
}

/// <summary>The active branch as the participation context carries it.</summary>
public sealed record ParticipationBranchView
{
    [JsonPropertyName("branch_id")]
    public required Guid BranchId { get; init; }

    [JsonPropertyName("ordinal")]
    public required int Ordinal { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("branch_revision")]
    public required long BranchRevision { get; init; }
}

/// <summary>Bounded public transcript of the branches one message references (conversation-branches.md §7).</summary>
public sealed record MessageBranchContextView
{
    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    [JsonPropertyName("message_id")]
    public required Guid MessageId { get; init; }

    /// <summary>In the order of the message's context_branch_ids.</summary>
    [JsonPropertyName("items")]
    public required IReadOnlyList<BranchContextItemView> Items { get; init; }
}

public sealed record BranchContextItemView
{
    [JsonPropertyName("branch_id")]
    public required Guid BranchId { get; init; }

    /// <summary>Title at read time; informational only.</summary>
    [JsonPropertyName("title")]
    public required string Title { get; init; }

    /// <summary>Canonical rendering (§7.3); receivers put it verbatim inside the fenced reference block.</summary>
    [JsonPropertyName("transcript")]
    public required string Transcript { get; init; }

    /// <summary>Public messages of the branch created before the referencing message.</summary>
    [JsonPropertyName("message_count")]
    public required int MessageCount { get; init; }

    [JsonPropertyName("included_message_count")]
    public required int IncludedMessageCount { get; init; }

    /// <summary>True when older messages were omitted or the newest one was cut to its tail.</summary>
    [JsonPropertyName("truncated")]
    public required bool Truncated { get; init; }
}
