using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

public static class ReceiverLaunchStates
{
    public const string Pending = "pending";
    public const string Starting = "starting";
    public const string Ready = "ready";
    public const string Failed = "failed";
}

/// <summary>A trusted launcher on the source receiver host claims a branch clone launch.</summary>
public sealed record ReceiverLaunchIntent
{
    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    [JsonPropertyName("branch_id")]
    public required Guid BranchId { get; init; }

    [JsonPropertyName("source_agent_id")]
    public required Guid SourceAgentId { get; init; }

    [JsonPropertyName("source_membership_id")]
    public required Guid SourceMembershipId { get; init; }

    [JsonPropertyName("clone_membership_id")]
    public required Guid CloneMembershipId { get; init; }

    [JsonPropertyName("workspace")]
    public string? Workspace { get; init; }

    [JsonPropertyName("host_key")]
    public string? HostKey { get; init; }

    [JsonPropertyName("user_requested")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool UserRequested { get; init; }

    [JsonPropertyName("expires_at")]
    public DateTimeOffset? ExpiresAt { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }
}

public sealed record ReceiverLaunchClaim
{
    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }

    /// <summary>Legacy single-id form; new launchers send both explicit ids.</summary>
    [JsonPropertyName("receiver_instance_id")]
    public Guid? ReceiverInstanceId { get; init; }

    [JsonPropertyName("source_receiver_instance_id")]
    public Guid? SourceReceiverInstanceId { get; init; }

    [JsonPropertyName("clone_receiver_instance_id")]
    public Guid? CloneReceiverInstanceId { get; init; }

    [JsonPropertyName("host_key")]
    public string? HostKey { get; init; }
}

public sealed record ReceiverLaunchClaimResult
{
    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }

    [JsonPropertyName("connector_id")]
    public required Guid ConnectorId { get; init; }

    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }

    [JsonPropertyName("branch_id")]
    public required Guid BranchId { get; init; }

    [JsonPropertyName("workspace")]
    public string? Workspace { get; init; }

    /// <summary>One-time clone Connector token; delivered only to the claiming launcher.</summary>
    [JsonPropertyName("access_token")]
    public required string AccessToken { get; init; }

    [JsonPropertyName("expires_at")]
    public DateTimeOffset ExpiresAt { get; init; }
}

public sealed record ReceiverLaunchStateReport
{
    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }

    [JsonPropertyName("receiver_instance_id")]
    public required Guid ReceiverInstanceId { get; init; }

    /// <summary>starting, ready or failed.</summary>
    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("detail")]
    public string? Detail { get; init; }
}
