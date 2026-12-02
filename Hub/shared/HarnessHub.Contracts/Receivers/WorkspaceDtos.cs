using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

public static class ReceiverPermissionModes
{
    public const string WorkspaceWrite = "workspace_write";
    public const string FullAccess = "full_access";
}

/// <summary>Desktop-only permission intent. Updates an open native session or presets the next opening of a closed session; never reopens it.</summary>
public sealed record RequestReceiverPermissionModeCommand
{
    [JsonPropertyName("membership_id")] public required Guid MembershipId { get; init; }
    [JsonPropertyName("branch_id")] public required Guid BranchId { get; init; }
    [JsonPropertyName("permission_mode")] public required string PermissionMode { get; init; }
    [JsonPropertyName("expected_generation")] public required long ExpectedGeneration { get; init; }
    [JsonPropertyName("expected_request_id")] public Guid? ExpectedRequestId { get; init; }
    [JsonPropertyName("expected_connector_id")] public required Guid ExpectedConnectorId { get; init; }
    [JsonPropertyName("expected_receiver_instance_id")] public required Guid ExpectedReceiverInstanceId { get; init; }
    [JsonPropertyName("expected_permission_revision")] public required long ExpectedPermissionRevision { get; init; }
}

/// <summary>Permission application state, independent from workspace readiness. pending is desktop projection only.</summary>
public sealed record ReceiverPermissionChange
{
    [JsonPropertyName("revision")] public required long Revision { get; init; }
    [JsonPropertyName("state")] public required string State { get; init; }
    [JsonPropertyName("permission_mode")] public string? PermissionMode { get; init; }
    [JsonPropertyName("error_code")] public string? ErrorCode { get; init; }
}

/// <summary>Current selected routes of one live receiver, including pending and failed workspace generations.</summary>
public sealed record ReceiverWorkspaceIntentsView
{
    [JsonPropertyName("connector_id")] public required Guid ConnectorId { get; init; }
    [JsonPropertyName("receiver_instance_id")] public required Guid ReceiverInstanceId { get; init; }
    [JsonPropertyName("workspaces")] public required IReadOnlyList<ReceiverWorkspaceIntentView> Workspaces { get; init; }
    [JsonPropertyName("model_settings_version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ModelSettingsVersion { get; init; }

    [JsonPropertyName("model_catalog_refresh_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ModelCatalogRefreshId { get; init; }
}

public sealed record ReceiverWorkspaceIntentView
{
    [JsonPropertyName("project_id")] public required Guid ProjectId { get; init; }
    [JsonPropertyName("membership_id")] public required Guid MembershipId { get; init; }
    [JsonPropertyName("workspace")] public required ReceiverWorkspaceView Workspace { get; init; }

    [JsonPropertyName("browser_sites")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BrowserSiteAuthorizationSetView? BrowserSites { get; init; }
}

/// <summary>Desktop intent for one membership's base session, or an explicitly fenced branch session.</summary>
public sealed record RequestReceiverSessionCommand
{
    [JsonPropertyName("permission_mode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PermissionMode { get; init; }

    /// <summary>CB-C2: omitted means the base session; a branch requires expected_generation.</summary>
    [JsonPropertyName("branch_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? BranchId { get; init; }

    /// <summary>Optional compare-and-set for the selected session's request identity.</summary>
    [JsonPropertyName("expected_request_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ExpectedRequestId { get; init; }

    /// <summary>Optional compare-and-set for an approval card's session reset.</summary>
    [JsonPropertyName("expected_generation")]
    public long? ExpectedGeneration { get; init; }

    /// <summary>For approval resets, atomically fence a receiver replacement in the same generation.</summary>
    [JsonPropertyName("expected_receiver_instance_id")]
    public Guid? ExpectedReceiverInstanceId { get; init; }

    [JsonPropertyName("expected_connector_id")]
    public Guid? ExpectedConnectorId { get; init; }
    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }

    /// <summary>False keeps the current desired directory. True + null uses the receiver default.</summary>
    [JsonPropertyName("change_workspace")]
    public bool ChangeWorkspace { get; init; }

    [JsonPropertyName("requested_path")]
    public string? RequestedPath { get; init; }

    /// <summary>
    /// conversation-branches.md §5.4 / branch-sessions.md: true reopens the selected session's native history
    /// instead of starting a fresh context. Omitted = fresh. Omitted branch_id selects the base session.
    /// </summary>
    [JsonPropertyName("resume_branch_session")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ResumeBranchSession { get; init; }
}

/// <summary>Durable desired binding; returned only to the desktop and selected connector.</summary>
public sealed record ReceiverWorkspaceView
{
    [JsonPropertyName("permission_revision")] public long PermissionRevision { get; init; }
    [JsonPropertyName("permission_change")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverPermissionChange? PermissionChange { get; init; }
    [JsonPropertyName("permission_mode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PermissionMode { get; init; }

    [JsonPropertyName("permission_mode_explicit")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PermissionModeExplicit { get; init; }

    [JsonPropertyName("extensions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverExtensionSelection? Extensions { get; init; }
    [JsonPropertyName("generation")]
    public required long Generation { get; init; }

    [JsonPropertyName("request_id")]
    public Guid? RequestId { get; init; }

    [JsonPropertyName("requested_path")]
    public string? RequestedPath { get; init; }

    /// <summary>Older inbox events must not automatically enter the new native context.</summary>
    [JsonPropertyName("history_after_event_seq")]
    public required long HistoryAfterEventSeq { get; init; }

    /// <summary>pending, ready or failed. Success requires a matching receiver receipt.</summary>
    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("applied")]
    public ReceiverWorkspaceReport? Applied { get; init; }

    /// <summary>conversation-branches.md §5: the branch this generation's native session belongs to.</summary>
    [JsonPropertyName("branch_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? BranchId { get; init; }

    /// <summary>fresh or resume for a requested generation; null for generation 0.</summary>
    [JsonPropertyName("session_mode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SessionMode { get; init; }
}

/// <summary>Receiver receipt. Carries directory metadata only, never native history or secrets.</summary>
public sealed record ReceiverWorkspaceReport
{
    [JsonPropertyName("permission_change")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverPermissionChange? PermissionChange { get; init; }
    /// <summary>Git worktree containing the actual workspace, when detected by the receiver.</summary>
    [JsonPropertyName("worktree")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverWorktreeView? Worktree { get; init; }
    /// <summary>Effective native permission mode, only after it is confirmed.</summary>
    [JsonPropertyName("permission_mode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PermissionMode { get; init; }

    [JsonPropertyName("extensions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverExtensionReport? Extensions { get; init; }
    [JsonPropertyName("generation")]
    public required long Generation { get; init; }

    [JsonPropertyName("request_id")]
    public Guid? RequestId { get; init; }

    /// <summary>ready or failed.</summary>
    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("actual_path")]
    public string? ActualPath { get; init; }

    /// <summary>Machine name. Desktop browsing requires a matching local machine identity.</summary>
    [JsonPropertyName("host_name")]
    public string? HostName { get; init; }

    /// <summary>windows, wsl or posix.</summary>
    [JsonPropertyName("path_kind")]
    public string? PathKind { get; init; }

    [JsonPropertyName("wsl_distro")]
    public string? WslDistro { get; init; }

    /// <summary>directory_unavailable, invalid_path, state_conflict, native_start_failed, busy or unsupported.</summary>
    [JsonPropertyName("error_code")]
    public string? ErrorCode { get; init; }

    /// <summary>
    /// conversation-branches.md §5.3: only when meta.entries.conversation_branches is true; omitted fields keep
    /// old receivers' report hashes. Echoes the intent's branch_id.
    /// </summary>
    [JsonPropertyName("branch_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? BranchId { get; init; }

    /// <summary>new, resumed or not_resumed; required with branch_id on ready, absent on failed.</summary>
    [JsonPropertyName("native_history")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NativeHistory { get; init; }

    /// <summary>Only with not_resumed: no_native_session, not_found, unsupported, workspace_changed or native_rejected.</summary>
    [JsonPropertyName("resume_error_code")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResumeErrorCode { get; init; }

    /// <summary>Only with not_resumed: the receiver put the branch's bounded Hub transcript into the new session's first input.</summary>
    [JsonPropertyName("transcript_seeded")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? TranscriptSeeded { get; init; }
}

public sealed record ReceiverWorktreeView
{
    [JsonPropertyName("path")]
    public required string Path { get; init; }

    [JsonPropertyName("branch")]
    public string? Branch { get; init; }

    [JsonPropertyName("head")]
    public string? Head { get; init; }
}
