using System.Text.Json.Serialization;
using HarnessHub.Contracts.Serialization;

namespace HarnessHub.Contracts.Receivers;

/// <summary>Team-shared connection definition. Credentials are receiver environment references.</summary>
public sealed record McpConfiguration
{
    [JsonPropertyName("transport")] public required string Transport { get; init; }
    [JsonPropertyName("url")] public string? Url { get; init; }
    /// <summary>Optional default program. A receiver may bind a local absolute path.</summary>
    [JsonPropertyName("command")] public string? Command { get; init; }
    [JsonPropertyName("args")] public IReadOnlyList<string> Args { get; init; } = [];
    [JsonPropertyName("bearer_token_env")] public string? BearerTokenEnv { get; init; }
    /// <summary>HTTP header name to receiver environment variable name; never literal values.</summary>
    [JsonPropertyName("headers_env"), JsonConverter(typeof(ExactStringMapConverter))]
    public IReadOnlyDictionary<string, string> HeadersEnv { get; init; } = new Dictionary<string, string>();
    /// <summary>Child environment variable name to receiver source variable name.</summary>
    [JsonPropertyName("env"), JsonConverter(typeof(ExactStringMapConverter))]
    public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>();
}

public sealed record SharedMcpView
{
    [JsonPropertyName("mcp_id")] public required Guid McpId { get; init; }
    [JsonPropertyName("team_id")] public required Guid TeamId { get; init; }
    [JsonPropertyName("version")] public required int Version { get; init; }
    /// <summary>Versioned identity is identical for every receiver in the team.</summary>
    [JsonPropertyName("extension_id")] public required string ExtensionId { get; init; }
    [JsonPropertyName("display_name")] public required string DisplayName { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    /// <summary>Omitted for legacy clients/receivers without unified_extensions opt-in.</summary>
    [JsonPropertyName("enabled")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Enabled { get; init; }
    /// <summary>Lowercase SHA-256 digest of the normalized MCP definition; stable across enable/disable toggles.</summary>
    [JsonPropertyName("definition_version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DefinitionVersion { get; init; }
    [JsonIgnore] public bool IsEnabled => Enabled ?? true;
    [JsonPropertyName("mcp")] public required McpConfiguration Mcp { get; init; }
}

public sealed record SharedMcpCatalogView
{
    [JsonPropertyName("team_id")] public required Guid TeamId { get; init; }
    [JsonPropertyName("entries")] public required IReadOnlyList<SharedMcpView> Entries { get; init; }
}

public sealed record CreateSharedMcpCommand
{
    [JsonPropertyName("display_name")] public required string DisplayName { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("enabled")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Enabled { get; init; }
    [JsonPropertyName("mcp")] public required McpConfiguration Mcp { get; init; }
}

public sealed record UpdateSharedMcpCommand
{
    [JsonPropertyName("expected_version")] public required int ExpectedVersion { get; init; }
    [JsonPropertyName("display_name")] public required string DisplayName { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("mcp")] public required McpConfiguration Mcp { get; init; }
}

public sealed record SetSharedMcpEnabledCommand
{
    [JsonPropertyName("expected_version")] public required int ExpectedVersion { get; init; }
    [JsonPropertyName("enabled")] public required bool Enabled { get; init; }
}

public sealed record DeleteSharedMcpCommand
{
    [JsonPropertyName("expected_version")] public required int ExpectedVersion { get; init; }
}
