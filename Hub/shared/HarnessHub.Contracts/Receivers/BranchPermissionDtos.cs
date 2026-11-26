using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

public sealed record SetBranchPermissionDefaultCommand
{
    [JsonPropertyName("branch_id")] public required Guid BranchId { get; init; }
    [JsonPropertyName("permission_mode")] public required string PermissionMode { get; init; }
    [JsonPropertyName("expected_version")] public required long ExpectedVersion { get; init; }
    /// <summary>Explicit unified selection clears this branch's member overrides in the same transaction.</summary>
    [JsonPropertyName("reset_member_overrides")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ResetMemberOverrides { get; init; }
}

/// <summary>Null permission_mode clears the member override and follows the branch default.</summary>
public sealed record SetBranchMemberPermissionOverrideCommand
{
    [JsonPropertyName("branch_id")] public required Guid BranchId { get; init; }
    [JsonPropertyName("membership_id")] public required Guid MembershipId { get; init; }
    [JsonPropertyName("permission_mode")] public string? PermissionMode { get; init; }
    [JsonPropertyName("expected_version")] public required long ExpectedVersion { get; init; }
}

public static class BranchPermissionStates
{
    public const string Applied = "applied";
    public const string Pending = "pending";
    public const string Applying = "applying";
    public const string Deferred = "deferred";
    public const string Failed = "failed";
    public const string NextSession = "next_session";
    public const string Unavailable = "unavailable";
}

public sealed record BranchMemberPermissionSettingView
{
    [JsonPropertyName("membership_id")] public required Guid MembershipId { get; init; }
    [JsonPropertyName("agent_id")] public required Guid AgentId { get; init; }
    [JsonPropertyName("agent_name")] public required string AgentName { get; init; }
    [JsonPropertyName("override_permission_mode")] public string? OverridePermissionMode { get; init; }
    [JsonPropertyName("effective_permission_mode")] public required string EffectivePermissionMode { get; init; }
    [JsonPropertyName("follows_session")] public bool FollowsSession { get; init; }
    /// <summary>An open session route exists, including starting/offline/unready; this never asserts native readiness.</summary>
    [JsonPropertyName("has_native_session")] public bool HasNativeSession { get; init; }
    [JsonPropertyName("is_online")] public bool IsOnline { get; init; }
    [JsonPropertyName("live_change_available")] public bool LiveChangeAvailable { get; init; }
    [JsonPropertyName("state")] public required string State { get; init; }
    [JsonPropertyName("reason_code")] public string? ReasonCode { get; init; }
    [JsonPropertyName("workspace")] public ReceiverWorkspaceView? Workspace { get; init; }
}

public sealed record BranchPermissionSettingsView
{
    [JsonPropertyName("branch_id")] public required Guid BranchId { get; init; }
    [JsonPropertyName("default_permission_mode")] public required string DefaultPermissionMode { get; init; }
    [JsonPropertyName("version")] public required long Version { get; init; }
    [JsonPropertyName("follower_count")] public required int FollowerCount { get; init; }
    [JsonPropertyName("override_count")] public required int OverrideCount { get; init; }
    [JsonPropertyName("unavailable_count")] public required int UnavailableCount { get; init; }
    [JsonPropertyName("members")] public required IReadOnlyList<BranchMemberPermissionSettingView> Members { get; init; }
}
