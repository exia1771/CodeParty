using System.Text.Json.Serialization;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts.Queries;

/// <summary>How a Project is used: an ordinary group, or the local user's direct conversation with one friend.</summary>
public static class ConversationKinds
{
    public const string Group = "group";
    public const string Direct = "direct";
    public const string Task = "task";
}

public sealed record PageResult<T>
{
    [JsonPropertyName("items")]
    public required IReadOnlyList<T> Items { get; init; }

    [JsonPropertyName("next_cursor")]
    public string? NextCursor { get; init; }

    /// <summary>Event cursor captured in the same read transaction on opt-in desktop responses; omitted from wire business DTOs.</summary>
    [JsonIgnore]
    public long? EventCursor { get; init; }
}

public sealed record ProjectView
{
    [JsonPropertyName("receivers_locked")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceiversLocked { get; init; }

    /// <summary>Public messages and cards across every branch; null only for responses from older servers.</summary>
    [JsonPropertyName("message_count")]
    public int? MessageCount { get; init; }

    [JsonPropertyName("switch_harness_on_branch_view")]
    public bool SwitchHarnessOnBranchView { get; init; }

    [JsonPropertyName("allow_harness_acceptance_requests")]
    public bool AllowHarnessAcceptanceRequests { get; init; } = true;

    /// <summary>Distinct nonterminal, nonarchived root delegations with current running/native execution evidence; excludes merely ready tasks.</summary>
    [JsonPropertyName("active_task_conversation_count")]
    public int ActiveTaskConversationCount { get; init; }

    [JsonPropertyName("group_project_id")]
    public Guid? GroupProjectId { get; init; }

    [JsonPropertyName("root_task_id")]
    public Guid? RootTaskId { get; init; }

    [JsonPropertyName("task_description")]
    public string? TaskDescription { get; init; }

    /// <summary>Explicitly imported task-only public history, bounded by the service; no thoughts or unrelated group messages.</summary>
    [JsonPropertyName("task_history")]
    public string? TaskHistory { get; init; }

    [JsonPropertyName("task_directory_unavailable")]
    public bool TaskDirectoryUnavailable { get; init; }

    [JsonPropertyName("task_archived_at")]
    public DateTimeOffset? TaskArchivedAt { get; init; }

    /// <summary>Deprecated compatibility alias for the primary branch's setting. Absent means false.</summary>
    [JsonPropertyName("notify_unmentioned_members")]
    public bool NotifyUnmentionedMembers { get; init; }

    /// <summary>branch-sessions.md §6.3: minutes before an idle background branch session closes (5–30); older responses omit it (30).</summary>
    [JsonPropertyName("idle_close_minutes")]
    public int IdleCloseMinutes { get; init; } = 30;

    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    [JsonPropertyName("team_id")]
    public required Guid TeamId { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>How friends address the local user ("@name"), from the project's team; null when unset or from older Hubs.</summary>
    [JsonPropertyName("user_call_name")]
    public string? UserCallName { get; init; }

    /// <summary>group or direct; older rows and unsupplied values read as group.</summary>
    [JsonPropertyName("conversation_kind")]
    public string ConversationKind { get; init; } = ConversationKinds.Group;

    /// <summary>The fixed friend of a direct conversation; null for a group.</summary>
    [JsonPropertyName("direct_agent_id")]
    public Guid? DirectAgentId { get; init; }

    [JsonPropertyName("repository")]
    public string? Repository { get; init; }

    [JsonPropertyName("default_branch")]
    public string? DefaultBranch { get; init; }

    /// <summary>Custom group avatar; null means the client draws the montage of member avatars (or the name placeholder).</summary>
    [JsonPropertyName("avatar_ref")]
    public string? AvatarRef { get; init; }

    [JsonPropertyName("dispatch_paused")]
    public required bool DispatchPaused { get; init; }

    /// <summary>not_required or required; see docs/contracts/free-collaboration.md §2.</summary>
    [JsonPropertyName("execution_approval")]
    public string ExecutionApproval { get; init; } = Collaboration.ExecutionApprovalPolicies.NotRequired;

    /// <summary>Legacy review workflow metadata; does not restrict the local user's explicit acceptance.</summary>
    [JsonPropertyName("review_policy")]
    public string ReviewPolicy { get; init; } = Collaboration.ReviewPolicies.Flexible;

    [JsonPropertyName("version")]
    public required int Version { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>When the desktop user pinned the conversation; null when not pinned.</summary>
    [JsonPropertyName("pinned_at")]
    public DateTimeOffset? PinnedAt { get; init; }

    /// <summary>
    /// When the desktop user removed the entry from the 会话 list; null when shown. The entry comes back
    /// on its own once the conversation has activity newer than this. The conversation itself is untouched.
    /// </summary>
    [JsonPropertyName("hidden_at")]
    public DateTimeOffset? HiddenAt { get; init; }

    /// <summary>When the group was deleted (archived); null for a live conversation.</summary>
    [JsonPropertyName("archived_at")]
    public DateTimeOffset? ArchivedAt { get; init; }

    /// <summary>The primary branch. Zero when all branches were deleted, omitted by a Hub without branches.</summary>
    [JsonPropertyName("active_branch_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ActiveBranchId { get; init; }

    /// <summary>Create/switch compare-and-set token; 0 (omitted) from a Hub without branches.</summary>
    [JsonPropertyName("branch_revision")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long BranchRevision { get; init; }
}

public sealed record MemberView
{
    /// <summary>Desktop branch projection of an earlier reported session. Independent of receiver presence.</summary>
    [JsonPropertyName("historical_runtime")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverHistoricalRuntime? HistoricalRuntime { get; init; }

    [JsonPropertyName("scope_branch_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ScopeBranchId { get; init; }

    [JsonPropertyName("source_agent_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SourceAgentId { get; init; }

    [JsonPropertyName("clone_start_state")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CloneStartState { get; init; }

    [JsonPropertyName("clone_start_detail")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CloneStartDetail { get; init; }

    /// <summary>Desktop only; absent for connector queries. Independent of this project's usage.</summary>
    [JsonPropertyName("lifetime_cost")]
    public AgentLifetimeCostView? LifetimeCost { get; init; }

    /// <summary>Desktop only (receiver-quotas.md §4); null from older Hubs or connector queries, never "no quota".</summary>
    [JsonPropertyName("quota")]
    public AgentQuotaView? Quota { get; init; }
    [JsonPropertyName("workspace")]
    public HarnessHub.Contracts.Receivers.ReceiverWorkspaceView? Workspace { get; init; }
    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }

    /// <summary>Stable membership generation; empty for pre-migration rows.</summary>
    [JsonPropertyName("membership_id")]
    public Guid MembershipId { get; init; }

    /// <summary>Selected automatic-participation connector, or null when not enabled.</summary>
    [JsonPropertyName("participation_connector_id")]
    public Guid? ParticipationConnectorId { get; init; }

    [JsonPropertyName("participation_state")]
    public string? ParticipationState { get; init; }

    [JsonPropertyName("participation_context_version")]
    public string? ParticipationContextVersion { get; init; }

    [JsonPropertyName("participation_updated_at")]
    public DateTimeOffset? ParticipationUpdatedAt { get; init; }

    /// <summary>Automatic receiver report for the selected connector; null when none was ever accepted.</summary>
    [JsonPropertyName("receiver")]
    public ReceiverStatusView? Receiver { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("role")]
    public required string Role { get; init; }

    [JsonPropertyName("responsibilities")]
    public required string Responsibilities { get; init; }

    [JsonPropertyName("avatar_ref")]
    public string? AvatarRef { get; init; }

    [JsonPropertyName("permissions")]
    public required IReadOnlyList<string> Permissions { get; init; }

    [JsonPropertyName("archived")]
    public required bool Archived { get; init; }

    [JsonPropertyName("version")]
    public required int Version { get; init; }

    [JsonPropertyName("active_run_count")]
    public required int ActiveRunCount { get; init; }

    [JsonPropertyName("joined_at")]
    public DateTimeOffset? JoinedAt { get; init; }

    [JsonPropertyName("added_by_principal_id")]
    public string? AddedByPrincipalId { get; init; }

    /// <summary>Latest authenticated request (or receiver report) across the friend's non-revoked connectors; null when never seen.</summary>
    [JsonPropertyName("connector_last_seen_at")]
    public DateTimeOffset? ConnectorLastSeenAt { get; init; }

    /// <summary>Non-revoked connectors of the friend; 0 means not connected at all.</summary>
    [JsonPropertyName("active_connector_count")]
    public int ActiveConnectorCount { get; init; }

    /// <summary>The team role's current display name; null when the key is no longer defined.</summary>
    [JsonPropertyName("role_display_name")]
    public string? RoleDisplayName { get; init; }

    /// <summary>The friend's 显示思考过程 switch (default on).</summary>
    [JsonPropertyName("show_thoughts")]
    public bool ShowThoughts { get; init; } = true;
}

public static class MessageAuthorKinds
{
    public const string User = "user";
    public const string Friend = "friend";
    public const string System = "system";
}

public sealed record MessageView
{
    /// <summary>Desktop receipt identity, populated in-process or by the opt-in desktop envelope; never added to business JSON.</summary>
    [JsonIgnore]
    public string? ClientMessageId { get; init; }

    /// <summary>Card state carried by the opt-in desktop history envelope, outside business JSON.</summary>
    [JsonIgnore]
    public InteractionView? DesktopInteraction { get; init; }

    [JsonPropertyName("message_id")]
    public required Guid MessageId { get; init; }

    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    [JsonPropertyName("parent_message_id")]
    public Guid? ParentMessageId { get; init; }

    /// <summary>The message actually replied to (a reply or its thread root); null for a new top-level message.</summary>
    [JsonPropertyName("reply_to_message_id")]
    public Guid? ReplyToMessageId { get; init; }

    [JsonPropertyName("thread_id")]
    public required Guid ThreadId { get; init; }

    [JsonPropertyName("task_id")]
    public Guid? TaskId { get; init; }

    [JsonPropertyName("author_principal_id")]
    public required string AuthorPrincipalId { get; init; }

    [JsonPropertyName("author_agent_id")]
    public Guid? AuthorAgentId { get; init; }

    /// <summary>Server-classified message origin: "user", "friend", or "system" (omitted on older Desktop connections).</summary>
    [JsonPropertyName("author_kind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AuthorKind { get; init; }

    [JsonPropertyName("author_connector_name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AuthorConnectorName { get; init; }

    /// <summary>The friend's name; for a user-authored message (no author_agent_id) the team's user_call_name, null when unset.</summary>
    [JsonPropertyName("author_name")]
    public string? AuthorName { get; init; }

    /// <summary>text, or interaction for a Harness question / approval card.</summary>
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("body")]
    public required string Body { get; init; }

    /// <summary>Set when kind is interaction; read the card with GetInteractionAsync.</summary>
    [JsonPropertyName("interaction_id")]
    public Guid? InteractionId { get; init; }

    /// <summary>Set when kind is proposal; read the card with GetProposalAsync.</summary>
    [JsonPropertyName("proposal_id")]
    public Guid? ProposalId { get; init; }

    /// <summary>Set when kind is execution_approval; read the card with GetExecutionApprovalAsync.</summary>
    [JsonPropertyName("execution_approval_id")]
    public Guid? ExecutionApprovalId { get; init; }

    [JsonPropertyName("mentions")]
    public required IReadOnlyList<Guid> Mentions { get; init; }

    /// <summary>Exact replies under this thread root; 0 for replies and for threads with no answers.</summary>
    [JsonPropertyName("reply_count")]
    public int ReplyCount { get; init; }

    /// <summary>Newest reply time, or null when the thread has no replies.</summary>
    [JsonPropertyName("last_reply_at")]
    public DateTimeOffset? LastReplyAt { get; init; }

    /// <summary>Images and files sent with the message, in order; empty for a plain text message.</summary>
    [JsonPropertyName("attachments")]
    public IReadOnlyList<MessageAttachmentView> Attachments { get; init; } = [];

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>conversation-branches.md §3: assigned by the server to the active branch at write time.</summary>
    [JsonPropertyName("branch_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? BranchId { get; init; }

    /// <summary>@branch references of the desktop user's message; read their transcript with GetMessageBranchContextAsync.</summary>
    [JsonPropertyName("context_branch_ids")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Guid>? ContextBranchIds { get; init; }

    /// <summary>Server-normalized immutable @mcp / @skill snapshots referenced by this message.</summary>
    [JsonPropertyName("extension_mentions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<HarnessHub.Contracts.Receivers.MessageExtensionMentionView>? ExtensionMentions { get; init; }
}

/// <summary>
/// Metadata of a stored attachment (acp-participation §16). The bytes live in the Hub's data
/// directory under <see cref="StorageRef"/>; the authenticated desktop protocol downloads them into a client cache.
/// </summary>
public sealed record MessageAttachmentView
{
    [JsonPropertyName("attachment_id")]
    public required Guid AttachmentId { get; init; }

    /// <summary>"image" or "file".</summary>
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("media_type")]
    public required string MediaType { get; init; }

    [JsonPropertyName("byte_size")]
    public required long ByteSize { get; init; }

    /// <summary>Pixel size when it could be read from the image header; null otherwise.</summary>
    [JsonPropertyName("width")]
    public int? Width { get; init; }

    [JsonPropertyName("height")]
    public int? Height { get; init; }

    /// <summary>"attachments/&lt;sha256&gt;.&lt;ext&gt;", relative to the data directory; content-addressed.</summary>
    [JsonPropertyName("storage_ref")]
    public required string StorageRef { get; init; }
}

public sealed record TaskSummaryView
{
    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("conversation_project_id")]
    public Guid? ConversationProjectId { get; init; }

    [JsonPropertyName("archived_at")]
    public DateTimeOffset? ArchivedAt { get; init; }

    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    [JsonPropertyName("parent_task_id")]
    public Guid? ParentTaskId { get; init; }

    [JsonPropertyName("root_task_id")]
    public required Guid RootTaskId { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("owner_agent_id")]
    public Guid? OwnerAgentId { get; init; }

    [JsonPropertyName("owner_name")]
    public string? OwnerName { get; init; }

    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("version")]
    public required int Version { get; init; }

    [JsonPropertyName("blocking_reason")]
    public string? BlockingReason { get; init; }

    [JsonPropertyName("current_artifact_id")]
    public Guid? CurrentArtifactId { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }
}

public sealed record RunView
{
    [JsonPropertyName("run_id")]
    public required Guid RunId { get; init; }

    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }

    [JsonPropertyName("reporter_connector_id")]
    public required Guid ReporterConnectorId { get; init; }

    [JsonPropertyName("attempt_number")]
    public required int AttemptNumber { get; init; }

    [JsonPropertyName("execution_state")]
    public required string ExecutionState { get; init; }

    [JsonPropertyName("external_reference")]
    public string? ExternalReference { get; init; }

    [JsonPropertyName("resource_id")]
    public string? ResourceId { get; init; }

    [JsonPropertyName("base_artifact_id")]
    public Guid? BaseArtifactId { get; init; }

    [JsonPropertyName("confirmation_source")]
    public string? ConfirmationSource { get; init; }

    [JsonPropertyName("started_at")]
    public DateTimeOffset? StartedAt { get; init; }

    [JsonPropertyName("ended_at")]
    public DateTimeOffset? EndedAt { get; init; }
}

public sealed record ArtifactView
{
    [JsonPropertyName("artifact_id")]
    public required Guid ArtifactId { get; init; }

    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("run_id")]
    public required Guid RunId { get; init; }

    [JsonPropertyName("base_revision")]
    public required string BaseRevision { get; init; }

    [JsonPropertyName("revision_digest")]
    public required string RevisionDigest { get; init; }

    [JsonPropertyName("repository")]
    public string? Repository { get; init; }

    [JsonPropertyName("location")]
    public required string Location { get; init; }

    [JsonPropertyName("evidence")]
    public required IReadOnlyList<ArtifactEvidence> Evidence { get; init; }

    /// <summary>What was done and how it was checked; null when the executor sent no report.</summary>
    [JsonPropertyName("summary")]
    public string? Summary { get; init; }

    /// <summary>Unfinished items / known gaps the executor reported; empty when none were reported.</summary>
    [JsonPropertyName("open_items")]
    public IReadOnlyList<string> OpenItems { get; init; } = [];

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }
}

public sealed record ReviewView
{
    [JsonPropertyName("review_id")]
    public required Guid ReviewId { get; init; }

    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("artifact_id")]
    public required Guid ArtifactId { get; init; }

    [JsonPropertyName("reviewer_agent_id")]
    public required Guid ReviewerAgentId { get; init; }

    /// <summary>True when the reviewer is the artifact's author (自查); never shown as an independent review.</summary>
    [JsonPropertyName("self_review")]
    public bool SelfReview { get; init; }

    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("verdict")]
    public string? Verdict { get; init; }

    [JsonPropertyName("findings")]
    public required IReadOnlyList<ReviewFinding> Findings { get; init; }

    [JsonPropertyName("version")]
    public required int Version { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("submitted_at")]
    public DateTimeOffset? SubmittedAt { get; init; }
}

public sealed record TaskWaitView
{
    [JsonPropertyName("wait_id")]
    public required Guid WaitId { get; init; }

    [JsonPropertyName("question")]
    public required string Question { get; init; }

    [JsonPropertyName("target_agent_id")]
    public required Guid TargetAgentId { get; init; }

    [JsonPropertyName("answer")]
    public string? Answer { get; init; }

    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("answered_at")]
    public DateTimeOffset? AnsweredAt { get; init; }
}

public sealed record HandoffView
{
    [JsonPropertyName("handoff_id")]
    public required Guid HandoffId { get; init; }

    [JsonPropertyName("task_id")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("from_agent_id")]
    public required Guid FromAgentId { get; init; }

    [JsonPropertyName("to_agent_id")]
    public required Guid ToAgentId { get; init; }

    [JsonPropertyName("context")]
    public required string Context { get; init; }

    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("version")]
    public required int Version { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("resolved_at")]
    public DateTimeOffset? ResolvedAt { get; init; }
}

public sealed record TaskDetailView
{
    [JsonPropertyName("task")]
    public required TaskSummaryView Task { get; init; }

    [JsonPropertyName("description")]
    public required string Description { get; init; }

    [JsonPropertyName("acceptance")]
    public required IReadOnlyList<AcceptanceCriterion> Acceptance { get; init; }

    [JsonPropertyName("required_checks")]
    public required IReadOnlyList<RequiredCheck> RequiredChecks { get; init; }

    [JsonPropertyName("dependencies")]
    public required IReadOnlyList<Guid> Dependencies { get; init; }

    [JsonPropertyName("children")]
    public required IReadOnlyList<TaskSummaryView> Children { get; init; }

    [JsonPropertyName("runs")]
    public required IReadOnlyList<RunView> Runs { get; init; }

    [JsonPropertyName("artifacts")]
    public required IReadOnlyList<ArtifactView> Artifacts { get; init; }

    [JsonPropertyName("reviews")]
    public required IReadOnlyList<ReviewView> Reviews { get; init; }

    [JsonPropertyName("waits")]
    public required IReadOnlyList<TaskWaitView> Waits { get; init; }

    [JsonPropertyName("handoffs")]
    public required IReadOnlyList<HandoffView> Handoffs { get; init; }

    /// <summary>Every execution approval for this task, newest first.</summary>
    [JsonPropertyName("execution_approvals")]
    public IReadOnlyList<Collaboration.ExecutionApprovalView> ExecutionApprovals { get; init; } = [];
}

public sealed record InboxItemView
{
    [JsonPropertyName("event_seq")]
    public required long EventSeq { get; init; }

    [JsonPropertyName("event_id")]
    public required Guid EventId { get; init; }

    [JsonPropertyName("event_type")]
    public required string EventType { get; init; }

    [JsonPropertyName("entity_id")]
    public required Guid EntityId { get; init; }

    [JsonPropertyName("payload")]
    public required string PayloadJson { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("acknowledged_at")]
    public DateTimeOffset? AcknowledgedAt { get; init; }

    /// <summary>branch-sessions.md §4.4: the branch session this item belongs to; omitted for legacy items (= the route's base session).</summary>
    [JsonPropertyName("branch_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? BranchId { get; init; }
}

public sealed record MembersResult
{
    [JsonPropertyName("members")]
    public required IReadOnlyList<MemberView> Members { get; init; }
}

public sealed record ProjectsResult
{
    [JsonPropertyName("projects")]
    public required IReadOnlyList<ProjectView> Projects { get; init; }
}


/// <summary>The role a Harness should play, as the participation context carries it.</summary>
public sealed record ParticipationRoleView
{
    [JsonPropertyName("key")]
    public required string Key { get; init; }

    [JsonPropertyName("display_name")]
    public required string DisplayName { get; init; }

    [JsonPropertyName("prompt")]
    public required string Prompt { get; init; }

    /// <summary>The team role's version; a change means the name or prompt changed.</summary>
    [JsonPropertyName("version")]
    public required int Version { get; init; }
}

public sealed record ParticipationContextView
{
    [JsonPropertyName("workspace")]
    public HarnessHub.Contracts.Receivers.ReceiverWorkspaceView? Workspace { get; init; }
    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }

    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }

    [JsonPropertyName("connector_id")]
    public required Guid ConnectorId { get; init; }

    /// <summary>The friend's current display name.</summary>
    [JsonPropertyName("agent_name")]
    public string? AgentName { get; init; }

    /// <summary>
    /// The friend's role with its prompt (team-roles §4); apply before <see cref="AgentPreferences"/>.
    /// Null only for a role key the team no longer defines.
    /// </summary>
    [JsonPropertyName("role")]
    public ParticipationRoleView? Role { get; init; }

    /// <summary>
    /// The friend's extra prompt (扩充提示词, stored as responsibilities): guidance for this friend only,
    /// after the role prompt; not authority.
    /// </summary>
    [JsonPropertyName("agent_preferences")]
    public string? AgentPreferences { get; init; }

    /// <summary>Friend profile version; re-read preferences when it changes.</summary>
    [JsonPropertyName("agent_version")]
    public int? AgentVersion { get; init; }

    [JsonPropertyName("project")]
    public required ProjectView Project { get; init; }

    [JsonPropertyName("permissions")]
    public required IReadOnlyList<string> Permissions { get; init; }

    [JsonPropertyName("context_version")]
    public required string ContextVersion { get; init; }

    [JsonPropertyName("generated_at")]
    public required DateTimeOffset GeneratedAt { get; init; }

    [JsonPropertyName("messages")]
    public required IReadOnlyList<MessageView> Messages { get; init; }

    [JsonPropertyName("tasks")]
    public required IReadOnlyList<TaskSummaryView> Tasks { get; init; }

    [JsonPropertyName("reviews")]
    public required IReadOnlyList<ReviewView> Reviews { get; init; }

    [JsonPropertyName("truncated")]
    public required bool Truncated { get; init; }

    [JsonPropertyName("material_gaps")]
    public required IReadOnlyList<string> MaterialGaps { get; init; }

    /// <summary>The friend's 显示思考过程 switch; send receivers.thoughts only when true (§15.2).</summary>
    [JsonPropertyName("show_thoughts")]
    public bool ShowThoughts { get; init; }

    /// <summary>conversation-branches.md §4: the active branch; messages above belong to it only.</summary>
    [JsonPropertyName("branch")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HarnessHub.Contracts.Branches.ParticipationBranchView? Branch { get; init; }
}

public sealed record ParticipationReceiptView
{
    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }

    [JsonPropertyName("connector_id")]
    public required Guid ConnectorId { get; init; }

    [JsonPropertyName("context_version")]
    public required string ContextVersion { get; init; }

    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("detail")]
    public string? Detail { get; init; }

    [JsonPropertyName("updated_at")]
    public required DateTimeOffset UpdatedAt { get; init; }
}
