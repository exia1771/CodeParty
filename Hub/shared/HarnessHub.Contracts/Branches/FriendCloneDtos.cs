using System.Text.Json.Serialization;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts.Branches;

public abstract record FriendCloneSource
{
    [JsonPropertyName("source_membership_id")]
    public required Guid SourceMembershipId { get; init; }

    [JsonPropertyName("branch_id")]
    public required Guid BranchId { get; init; }

    [JsonPropertyName("expected_branch_revision")]
    public required long ExpectedBranchRevision { get; init; }
}

public sealed record FriendClonePreviewQuery : FriendCloneSource;

public sealed record FriendClonePreviewView
{
    [JsonPropertyName("source_agent_id")]
    public required Guid SourceAgentId { get; init; }

    [JsonPropertyName("source_name")]
    public required string SourceName { get; init; }

    [JsonPropertyName("default_name")]
    public required string DefaultName { get; init; }

    [JsonPropertyName("role")]
    public required string Role { get; init; }

    [JsonPropertyName("role_display_name")]
    public string? RoleDisplayName { get; init; }

    [JsonPropertyName("role_prompt")]
    public string? RolePrompt { get; init; }

    [JsonPropertyName("agent_preferences")]
    public string? AgentPreferences { get; init; }

    [JsonPropertyName("effective_prompt")]
    public string? EffectivePrompt { get; init; }

    [JsonPropertyName("prompt_override_allowed")]
    public bool PromptOverrideAllowed { get; init; }

    [JsonPropertyName("permissions")]
    public IReadOnlyList<string> Permissions { get; init; } = [];

    [JsonPropertyName("show_thoughts")]
    public bool ShowThoughts { get; init; }

    [JsonPropertyName("avatar_ref")]
    public string? AvatarRef { get; init; }

    [JsonPropertyName("model")]
    public RouteModelEffectiveSelection? Model { get; init; }

    [JsonPropertyName("name_available")]
    public bool NameAvailable { get; init; }

    [JsonPropertyName("warnings")]
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

public sealed record CreateFriendCloneCommand : FriendCloneSource
{
    /// <summary>The calling membership when a Receiver starts the clone. Omitted for desktop.</summary>
    [JsonPropertyName("membership_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? MembershipId { get; init; }

    /// <summary>Omitted chooses the next available default name in this branch.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    /// <summary>Omitted inherits source friend preferences. Empty clears them.</summary>
    [JsonPropertyName("prompt")]
    public string? Prompt { get; init; }

    /// <summary>Omitted inherits the source friend's role. Empty string explicitly creates the clone with 无角色.</summary>
    [JsonPropertyName("role")]
    public string? Role { get; init; }

    [JsonPropertyName("model")]
    public FriendCloneModel? Model { get; init; }
}

public sealed record FriendCloneModel
{
    [JsonPropertyName("provider")]
    public string? Provider { get; init; }

    [JsonPropertyName("model_id")]
    public required string ModelId { get; init; }

    [JsonPropertyName("reasoning_effort")]
    public string? ReasoningEffort { get; init; }

    [JsonPropertyName("service_tier")]
    public string? ServiceTier { get; init; }
}

public static class FriendCloneStartStates
{
    public const string Pending = "pending";
    public const string Starting = "starting";
    public const string Ready = "ready";
    public const string Failed = "failed";
}

/// <summary>Public identity and launch state. Receiver credentials use a separate channel.</summary>
public sealed record FriendCloneResult
{
    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }

    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }

    [JsonPropertyName("connector_id")]
    public required Guid ConnectorId { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("scope_branch_id")]
    public required Guid ScopeBranchId { get; init; }

    [JsonPropertyName("source_agent_id")]
    public required Guid SourceAgentId { get; init; }

    [JsonPropertyName("start_state")]
    public required string StartState { get; init; }

    [JsonPropertyName("start_detail")]
    public string? StartDetail { get; init; }
}
