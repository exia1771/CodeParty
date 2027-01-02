using System.Text.Json.Serialization;
using HarnessHub.Contracts.Queries;

namespace HarnessHub.Contracts.Admin;

public sealed record CreateTeamCommand
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }
}

public sealed record CreateProjectCommand
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("repository")]
    public string? Repository { get; init; }

    [JsonPropertyName("default_branch")]
    public string? DefaultBranch { get; init; }

    /// <summary>
    /// Omitted (null) preserves the legacy behavior of adding every non-archived team member.
    /// An explicit empty array creates a user-only group. Explicit ids select friends.
    /// </summary>
    [JsonPropertyName("member_agent_ids")]
    public IReadOnlyList<Guid>? MemberAgentIds { get; init; }
}

/// <summary>
/// Opens (or reuses) the local user's one direct conversation with a friend. Omitting the
/// connector opens existing history without granting a new connector; supplying one grants
/// only that connector and selects it for direct routing.
/// </summary>
public sealed record OpenDirectConversationCommand
{
    [JsonPropertyName("connector_id")]
    public Guid? ConnectorId { get; init; }

    [JsonPropertyName("workspace_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkspacePath { get; init; }

    [JsonPropertyName("use_default_workspace")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? UseDefaultWorkspace { get; init; }
}

public sealed record CreateAgentCommand
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>A team role key, or null/empty for 无角色 (team-roles §2).</summary>
    [JsonPropertyName("role")]
    public string? Role { get; init; }

    [JsonPropertyName("responsibilities")]
    public required string Responsibilities { get; init; }

    [JsonPropertyName("avatar_ref")]
    public string? AvatarRef { get; init; }

    /// <summary>Explicit permission strings; omit to use the role's list, or the base list for no role.</summary>
    [JsonPropertyName("permissions")]
    public IReadOnlyList<string>? Permissions { get; init; }
}

public sealed record UpdateProjectCommand
{
    /// <summary>Group preference: browsing a branch also activates its Harness sessions. Omit to keep.</summary>
    [JsonPropertyName("switch_harness_on_branch_view")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SwitchHarnessOnBranchView { get; init; }

    /// <summary>Omit to keep; allows Harness-authored acceptance cards, never automatic approval.</summary>
    [JsonPropertyName("allow_harness_acceptance_requests")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AllowHarnessAcceptanceRequests { get; init; }

    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    /// <summary>Deprecated compatibility alias for the primary branch's setting. Omit to keep.</summary>
    [JsonPropertyName("notify_unmentioned_members")]
    public bool? NotifyUnmentionedMembers { get; init; }

    /// <summary>branch-sessions.md §6.3: 5–30 minutes; groups only. Omitted keeps the current value.</summary>
    [JsonPropertyName("idle_close_minutes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? IdleCloseMinutes { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("repository")]
    public string? Repository { get; init; }

    [JsonPropertyName("default_branch")]
    public string? DefaultBranch { get; init; }

    /// <summary>
    /// The group's custom avatar (<c>avatar:&lt;32 hex&gt;.png</c>). Omit to keep the current picture;
    /// send an empty string to clear it and fall back to the friends montage. Ordinary groups only:
    /// direct conversations always show the friend and task conversations no longer exist.
    /// </summary>
    [JsonPropertyName("avatar_ref")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AvatarRef { get; init; }

    /// <summary>Omit to keep; not_required or required. Not available for direct conversations.</summary>
    [JsonPropertyName("execution_approval")]
    public string? ExecutionApproval { get; init; }

    /// <summary>Omit to keep; flexible or independent. Not available for direct conversations.</summary>
    [JsonPropertyName("review_policy")]
    public string? ReviewPolicy { get; init; }
}

public sealed record AddProjectMembersCommand
{
    [JsonPropertyName("agent_ids")]
    public required IReadOnlyList<Guid> AgentIds { get; init; }
}

public sealed record InviteMemberSelection
{
    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }

    [JsonPropertyName("connector_id")]
    public required Guid ConnectorId { get; init; }

    [JsonPropertyName("workspace_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkspacePath { get; init; }
}

public sealed record InviteProjectMembersCommand
{
    [JsonPropertyName("members")]
    public required IReadOnlyList<InviteMemberSelection> Members { get; init; }
}

public sealed record CreateProjectWithInvitesCommand
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("repository")]
    public string? Repository { get; init; }

    [JsonPropertyName("default_branch")]
    public string? DefaultBranch { get; init; }

    [JsonPropertyName("members")]
    public IReadOnlyList<InviteMemberSelection>? Members { get; init; }

    [JsonPropertyName("lock_receivers")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LockReceivers { get; init; }

    [JsonPropertyName("defer_initial_branch")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DeferInitialBranch { get; init; }
}

public sealed record SetAgentProjectAccessCommand
{
    [JsonPropertyName("granted")]
    public required bool Granted { get; init; }
}

public sealed record UpdateAgentCommand
{
    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("permissions")]
    public IReadOnlyList<string>? Permissions { get; init; }

    [JsonPropertyName("archived")]
    public bool? Archived { get; init; }

    /// <summary>Omit to keep the current display name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    /// <summary>Omit to keep the current role; empty string clears it to 无角色.</summary>
    [JsonPropertyName("role")]
    public string? Role { get; init; }

    /// <summary>Omit to keep the current responsibilities; an empty string clears them.</summary>
    [JsonPropertyName("responsibilities")]
    public string? Responsibilities { get; init; }

    /// <summary>Omit to keep the current avatar reference; an empty string clears it.</summary>
    [JsonPropertyName("avatar_ref")]
    public string? AvatarRef { get; init; }

    /// <summary>Omit to keep; false stops accepting receivers.thoughts for this friend (stored ones stay until cleared).</summary>
    [JsonPropertyName("show_thoughts")]
    public bool? ShowThoughts { get; init; }

    /// <summary>Omit to keep the friend's default receiver; <see cref="Guid.Empty"/> clears it.</summary>
    [JsonPropertyName("default_connector_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? DefaultConnectorId { get; init; }
}

public sealed record CreateConnectorCommand
{
    [JsonPropertyName("entry_type")]
    public required string EntryType { get; init; }

    [JsonPropertyName("capabilities")]
    public IReadOnlyList<string>? Capabilities { get; init; }

    [JsonPropertyName("project_allowlist")]
    public required IReadOnlyList<Guid> ProjectAllowlist { get; init; }

    [JsonPropertyName("harness_name")]
    public string? HarnessName { get; init; }

    [JsonPropertyName("harness_version")]
    public string? HarnessVersion { get; init; }

    [JsonPropertyName("display_name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayName { get; init; }

    /// <summary>Directory on the enrolled desktop that this receiver is configured to access.</summary>
    [JsonPropertyName("local_workspace_root")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LocalWorkspaceRoot { get; init; }
}

public sealed record IssueAccessTokenCommand
{
    /// <summary>RFC 3339 UTC expiry; omit for no expiry.</summary>
    [JsonPropertyName("expires_at")]
    public DateTimeOffset? ExpiresAt { get; init; }
}

public sealed record SetDispatchPausedCommand
{
    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("paused")]
    public required bool Paused { get; init; }
}

/// <summary>Archives a group or direct conversation (docs/contracts/conversation-archive.md).</summary>
public sealed record ArchiveProjectCommand
{
    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }
}

/// <summary>Pins or unpins a conversation in the desktop list; does not change the project version.</summary>
public sealed record SetProjectPinnedCommand
{
    [JsonPropertyName("pinned")]
    public required bool Pinned { get; init; }
}

/// <summary>Removes the entry from (or puts it back into) the desktop 会话 list; hiding also unpins. Does not change the project version.</summary>
public sealed record SetProjectHiddenCommand
{
    [JsonPropertyName("hidden")]
    public required bool Hidden { get; init; }
}

public sealed record TeamView
{
    [JsonPropertyName("team_id")]
    public required Guid TeamId { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>How friends address the local user; null when unset. Older Hubs omit it.</summary>
    [JsonPropertyName("user_call_name")]
    public string? UserCallName { get; init; }
}

/// <summary>
/// Sets how friends address the local user ("好友怎么称呼你"). The name is trimmed; null, empty or whitespace
/// clears it. At most 24 characters, without '@', line breaks or control characters (VALIDATION_ERROR, field call_name).
/// </summary>
public sealed record UpdateUserCallNameCommand
{
    [JsonPropertyName("call_name")]
    public string? CallName { get; init; }
}

public sealed record UserCallNameView
{
    [JsonPropertyName("team_id")]
    public required Guid TeamId { get; init; }

    /// <summary>The stored (normalized) name; null when unset.</summary>
    [JsonPropertyName("call_name")]
    public string? CallName { get; init; }
}

public sealed record AgentAdminView
{
    [JsonPropertyName("lifetime_cost")]
    public HarnessHub.Contracts.Receivers.AgentLifetimeCostView? LifetimeCost { get; init; }

    /// <summary>Remaining quota per connector (receiver-quotas.md §4); null from older Hubs.</summary>
    [JsonPropertyName("quota")]
    public HarnessHub.Contracts.Receivers.AgentQuotaView? Quota { get; init; }
    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }

    [JsonPropertyName("team_id")]
    public required Guid TeamId { get; init; }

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

    /// <summary>The friend's default receiver connector id, when configured.</summary>
    [JsonPropertyName("default_connector_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? DefaultConnectorId { get; init; }
}

public sealed record ConnectorView
{
    [JsonPropertyName("connector_id")]
    public required Guid ConnectorId { get; init; }

    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }

    [JsonPropertyName("entry_type")]
    public required string EntryType { get; init; }

    [JsonPropertyName("project_allowlist")]
    public required IReadOnlyList<Guid> ProjectAllowlist { get; init; }

    [JsonPropertyName("capabilities")]
    public required IReadOnlyList<string> Capabilities { get; init; }

    [JsonPropertyName("revoked_at")]
    public DateTimeOffset? RevokedAt { get; init; }

    [JsonPropertyName("last_seen_at")]
    public DateTimeOffset? LastSeenAt { get; init; }

    [JsonPropertyName("active_token_count")]
    public int ActiveTokenCount { get; init; }

    [JsonPropertyName("agent_name")]
    public string? AgentName { get; init; }

    [JsonPropertyName("harness_name")]
    public string? HarnessName { get; init; }

    [JsonPropertyName("harness_version")]
    public string? HarnessVersion { get; init; }

    [JsonPropertyName("display_name")]
    public string? DisplayName { get; init; }

    [JsonPropertyName("local_workspace_root")]
    public string? LocalWorkspaceRoot { get; init; }

    [JsonPropertyName("is_receiver_online")]
    public bool? IsReceiverOnline { get; init; }

    [JsonPropertyName("receiver_pending")]
    public bool ReceiverPending { get; init; }

    [JsonPropertyName("can_invite")]
    public bool? CanInvite { get; init; }

    [JsonPropertyName("receiver_default_workspace")]
    public string? ReceiverDefaultWorkspace { get; init; }

    [JsonPropertyName("receiver_path_kind")]
    public string? ReceiverPathKind { get; init; }

    [JsonPropertyName("receiver_browse_roots")]
    public IReadOnlyList<string> ReceiverBrowseRoots { get; init; } = Array.Empty<string>();

    [JsonPropertyName("receiver_device_fingerprint")]
    public string? ReceiverDeviceFingerprint { get; init; }

    [JsonPropertyName("receiver_installation_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ReceiverInstallationId { get; init; }
}

/// <summary>
/// The plaintext token is returned only for the first successful creation. A replay of the
/// same idempotency key returns <see cref="Token"/> = null instead of persisting the secret.
/// </summary>
public sealed record IssueAccessTokenResult
{
    [JsonPropertyName("access_token_id")]
    public required Guid AccessTokenId { get; init; }

    [JsonPropertyName("token")]
    public string? Token { get; init; }

    [JsonPropertyName("expires_at")]
    public DateTimeOffset? ExpiresAt { get; init; }
}

public sealed record OkResult
{
    [JsonPropertyName("ok")]
    public required bool Ok { get; init; }
}


public sealed record TeamsResult
{
    [JsonPropertyName("teams")]
    public required IReadOnlyList<TeamView> Teams { get; init; }
}

public sealed record AgentsResult
{
    [JsonPropertyName("agents")]
    public required IReadOnlyList<AgentAdminView> Agents { get; init; }
}

public sealed record ProjectMembersResult
{
    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    [JsonPropertyName("members")]
    public required IReadOnlyList<MemberView> Members { get; init; }
}

public sealed record ConnectorsResult
{
    [JsonPropertyName("connectors")]
    public required IReadOnlyList<ConnectorView> Connectors { get; init; }
}
