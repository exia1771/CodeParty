using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Admin;

/// <summary>A team role: display name, prompt for Harnesses and an explicit permission list (docs/contracts/team-roles.md).</summary>
public sealed record TeamRoleView
{
    /// <summary>A server-generated custom-… key. The empty string is the built-in "no role" state and is never a row.</summary>
    [JsonPropertyName("role_key")]
    public required string RoleKey { get; init; }

    [JsonPropertyName("display_name")]
    public required string DisplayName { get; init; }

    /// <summary>Sent to the friends' Harnesses in their participation context; empty when unset.</summary>
    [JsonPropertyName("prompt")]
    public required string Prompt { get; init; }

    /// <summary>The role's explicit permissions, ordinal-sorted; may be empty for a no-permission role.</summary>
    [JsonPropertyName("permissions")]
    public required IReadOnlyList<string> Permissions { get; init; }

    /// <summary>Non-archived friends that currently have this role.</summary>
    [JsonPropertyName("agent_count")]
    public required int AgentCount { get; init; }

    /// <summary>All friends that currently have this role, including archived ones; permission updates touch these too.</summary>
    [JsonPropertyName("holder_count")]
    public required int HolderCount { get; init; }

    /// <summary>Bumped on every name, prompt or permission change; Harnesses compare it to notice a new prompt.</summary>
    [JsonPropertyName("version")]
    public required int Version { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("updated_at")]
    public required DateTimeOffset UpdatedAt { get; init; }
}

public sealed record TeamRolesResult
{
    /// <summary>Custom roles by creation time. A team starts with no roles; "" (无) is not a row.</summary>
    [JsonPropertyName("roles")]
    public required IReadOnlyList<TeamRoleView> Roles { get; init; }
}

public sealed record CreateTeamRoleCommand
{
    /// <summary>1–16 characters, unique in the team.</summary>
    [JsonPropertyName("display_name")]
    public required string DisplayName { get; init; }

    /// <summary>Up to 4000 characters; may be empty.</summary>
    [JsonPropertyName("prompt")]
    public required string Prompt { get; init; }

    /// <summary>
    /// Required explicit permission list; may be empty for a role that grants nothing. Only
    /// <see cref="Security.PermissionNames.Active"/> keys are accepted, without duplicates.
    /// </summary>
    [JsonPropertyName("permissions")]
    public required IReadOnlyList<string> Permissions { get; init; }
}

/// <summary>Changes a role's name, prompt or permissions. Supplying permissions synchronizes its current holders.</summary>
public sealed record UpdateTeamRoleCommand
{
    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    /// <summary>Omit to keep.</summary>
    [JsonPropertyName("display_name")]
    public string? DisplayName { get; init; }

    /// <summary>Omit to keep; empty string clears.</summary>
    [JsonPropertyName("prompt")]
    public string? Prompt { get; init; }

    /// <summary>
    /// Omit to keep. When supplied, every friend (including archived ones) whose role is this key
    /// gets the new list and a version bump in the same transaction.
    /// </summary>
    [JsonPropertyName("permissions")]
    public IReadOnlyList<string>? Permissions { get; init; }
}
