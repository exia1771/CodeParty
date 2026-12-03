using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

/// <summary>One relative file inside a Hub-managed Skill bundle (must include SKILL.md).</summary>
public sealed record SharedSkillFileInput
{
    /// <summary>Relative POSIX path inside the skill folder, e.g. SKILL.md or references/guide.md.</summary>
    [JsonPropertyName("path")] public required string Path { get; init; }
    [JsonPropertyName("content_base64")] public required string ContentBase64 { get; init; }
}

public sealed record SharedSkillFileView
{
    [JsonPropertyName("path")] public required string Path { get; init; }
    [JsonPropertyName("content_base64")] public required string ContentBase64 { get; init; }
    [JsonPropertyName("byte_size")] public required int ByteSize { get; init; }
    [JsonPropertyName("sha256")] public required string Sha256 { get; init; }
}

/// <summary>Lightweight team-shared Skill metadata; never carries full file bodies during catalog sync.</summary>
public sealed record SharedSkillView
{
    [JsonPropertyName("skill_id")] public required Guid SkillId { get; init; }
    [JsonPropertyName("team_id")] public required Guid TeamId { get; init; }
    [JsonPropertyName("version")] public required int Version { get; init; }
    /// <summary>Versioned identity: shared-skill-{skillId:N}-v{version}.</summary>
    [JsonPropertyName("extension_id")] public required string ExtensionId { get; init; }
    /// <summary>Lowercase SHA-256 digest of the canonical Skill bundle; stable across enable/disable toggles.</summary>
    [JsonPropertyName("definition_version")] public required string DefinitionVersion { get; init; }
    [JsonPropertyName("display_name")] public required string DisplayName { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("enabled")] public required bool Enabled { get; init; }
    [JsonPropertyName("file_count")] public required int FileCount { get; init; }
    [JsonPropertyName("total_bytes")] public required int TotalBytes { get; init; }
    [JsonPropertyName("created_at")] public required DateTimeOffset CreatedAt { get; init; }
    [JsonPropertyName("updated_at")] public required DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>Full Hub-managed Skill bundle returned for Desktop editing or Receiver on-demand fetch.</summary>
public sealed record SharedSkillDetailView
{
    [JsonPropertyName("skill")] public required SharedSkillView Skill { get; init; }
    [JsonPropertyName("files")] public required IReadOnlyList<SharedSkillFileView> Files { get; init; }
}

public sealed record SharedSkillCatalogView
{
    [JsonPropertyName("team_id")] public required Guid TeamId { get; init; }
    [JsonPropertyName("entries")] public required IReadOnlyList<SharedSkillView> Entries { get; init; }
}

public sealed record CreateSharedSkillCommand
{
    [JsonPropertyName("display_name")] public required string DisplayName { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("enabled")] public bool Enabled { get; init; } = true;
    [JsonPropertyName("files")] public required IReadOnlyList<SharedSkillFileInput> Files { get; init; }
}

public sealed record UpdateSharedSkillCommand
{
    [JsonPropertyName("expected_version")] public required int ExpectedVersion { get; init; }
    [JsonPropertyName("display_name")] public required string DisplayName { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("files")] public required IReadOnlyList<SharedSkillFileInput> Files { get; init; }
}

public sealed record SetSharedSkillEnabledCommand
{
    [JsonPropertyName("expected_version")] public required int ExpectedVersion { get; init; }
    [JsonPropertyName("enabled")] public required bool Enabled { get; init; }
}

public sealed record DeleteSharedSkillCommand
{
    [JsonPropertyName("expected_version")] public required int ExpectedVersion { get; init; }
}

/// <summary>Structured @extension reference sent on a chat message; never wakes friends.</summary>
public sealed record MessageExtensionMentionInput
{
    /// <summary>"mcp", "skill", or "builtin".</summary>
    [JsonPropertyName("kind")] public required string Kind { get; init; }
    /// <summary>Stable mcp_id, skill_id, or built-in capability id.</summary>
    [JsonPropertyName("id")] public required Guid Id { get; init; }
    [JsonPropertyName("version")] public required int Version { get; init; }
    [JsonPropertyName("definition_version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DefinitionVersion { get; init; }
}

/// <summary>Server-normalized immutable snapshot of one @extension reference stored on a message.</summary>
public sealed record MessageExtensionMentionView
{
    /// <summary>"mcp", "skill", or "builtin".</summary>
    [JsonPropertyName("kind")] public required string Kind { get; init; }
    /// <summary>Stable mcp_id, skill_id, or built-in capability id.</summary>
    [JsonPropertyName("id")] public required Guid Id { get; init; }
    [JsonPropertyName("version")] public required int Version { get; init; }
    [JsonPropertyName("definition_version")] public required string DefinitionVersion { get; init; }
    [JsonPropertyName("extension_id")] public required string ExtensionId { get; init; }
    [JsonPropertyName("display_name")] public required string DisplayName { get; init; }
}
