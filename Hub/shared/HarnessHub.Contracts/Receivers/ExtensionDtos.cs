using System.Text.Json.Serialization;
using HarnessHub.Contracts.Serialization;

namespace HarnessHub.Contracts.Receivers;

/// <summary>Public metadata only. Definitions, local paths and secrets remain at the receiver.</summary>
public sealed record ReceiverExtensionOption
{
    [JsonPropertyName("extension_id")] public required string ExtensionId { get; init; }
    [JsonPropertyName("kind")] public required string Kind { get; init; }
    /// <summary>Digest of the local definition or Skill snapshot; no secret values.</summary>
    [JsonPropertyName("definition_version")] public required string DefinitionVersion { get; init; }
    [JsonPropertyName("display_name")] public required string DisplayName { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
}

public sealed record ReceiverExtensionCatalog
{
    [JsonPropertyName("version")] public required string Version { get; init; }
    [JsonPropertyName("entries")] public required IReadOnlyList<ReceiverExtensionOption> Entries { get; init; }
    /// <summary>True only when the receiver can enforce and verify an exclusive MCP and Skill selection.</summary>
    [JsonPropertyName("exclusive_selection")] public bool ExclusiveSelection { get; init; }
}

public sealed record ReceiverExtensionSelection
{
    /// <summary>Selected-definition snapshot. Unrelated catalog edits do not invalidate a running session.</summary>
    [JsonPropertyName("definition_versions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(ExactStringMapConverter))]
    public IReadOnlyDictionary<string, string>? DefinitionVersions { get; init; }
    [JsonPropertyName("catalog_version")] public required string CatalogVersion { get; init; }
    [JsonPropertyName("extension_ids")] public required IReadOnlyList<string> ExtensionIds { get; init; }
}

/// <summary>Matching native evidence; the outer workspace receipt binds generation and request id.</summary>
public sealed record ReceiverExtensionReport
{
    [JsonPropertyName("catalog_version")] public required string CatalogVersion { get; init; }
    [JsonPropertyName("extension_ids")] public required IReadOnlyList<string> ExtensionIds { get; init; }
    [JsonPropertyName("state")] public required string State { get; init; }
    [JsonPropertyName("error_code")] public string? ErrorCode { get; init; }
}

public sealed record ReceiverExtensionsSync
{
    [JsonPropertyName("include_shared_mcp")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IncludeSharedMcp { get; init; }
    /// <summary>Opt-in for unified Hub-managed MCP/Skill metadata and on-demand mode.</summary>
    [JsonPropertyName("include_unified_extensions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IncludeUnifiedExtensions { get; init; }
    [JsonPropertyName("receiver_instance_id")] public required Guid ReceiverInstanceId { get; init; }
    [JsonPropertyName("catalog")] public required ReceiverExtensionCatalog Catalog { get; init; }
    /// <summary>True when this receiver consumes Hub Skill add requests and reports results.</summary>
    [JsonPropertyName("skill_requests_supported")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SkillRequestsSupported { get; init; }
}

public sealed record ReceiverExtensionsView
{
    /// <summary>Private receiver control data, included only after explicit capability opt-in.</summary>
    [JsonPropertyName("shared_mcp")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SharedMcpView>? SharedMcp { get; init; }
    /// <summary>Lightweight Hub-managed Skill metadata, included only when include_unified_extensions is true.</summary>
    [JsonPropertyName("shared_skills")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SharedSkillView>? SharedSkills { get; init; }
    [JsonPropertyName("connector_id")] public required Guid ConnectorId { get; init; }
    [JsonPropertyName("receiver_instance_id")] public Guid? ReceiverInstanceId { get; init; }
    [JsonPropertyName("catalog")] public ReceiverExtensionCatalog? Catalog { get; init; }
    [JsonPropertyName("online")] public bool Online { get; init; }
    /// <summary>True only when the receiver advertises a Skill request consumer; online alone is not support.</summary>
    [JsonPropertyName("skill_requests_supported")] public bool SkillRequestsSupported { get; init; }
}

public sealed record RequestReceiverExtensionsCommand
{
    [JsonPropertyName("membership_id")] public required Guid MembershipId { get; init; }
    [JsonPropertyName("expected_generation")] public required long ExpectedGeneration { get; init; }
    [JsonPropertyName("expected_connector_id")] public required Guid ExpectedConnectorId { get; init; }
    [JsonPropertyName("expected_receiver_instance_id")] public required Guid ExpectedReceiverInstanceId { get; init; }
    [JsonPropertyName("expected_catalog_version")] public required string ExpectedCatalogVersion { get; init; }
    [JsonPropertyName("extension_ids")] public required IReadOnlyList<string> ExtensionIds { get; init; }
}

/// <summary>Fixed status values of a Hub-side request to add one local SKILL.md at a receiver.</summary>
public static class ReceiverSkillRequestStatuses
{
    /// <summary>The Hub stored the request; no receiver has reported back yet.</summary>
    public const string Pending = "pending";
    /// <summary>A receiver reported that it saved the file. This is still not proof it is in the catalog.</summary>
    public const string Saved = "saved";
    public const string Failed = "failed";
    /// <summary>The receiver cannot add skills at that path (or does not support the request).</summary>
    public const string Unsupported = "unsupported";
}

/// <summary>
/// One request to add a SKILL.md on a specific receiver machine. The Hub only queues it:
/// <see cref="ReceiverSkillRequestStatuses.Pending"/> means no receiver report exists.
/// </summary>
public sealed record ReceiverSkillRequestView
{
    [JsonPropertyName("request_id")] public required Guid RequestId { get; init; }
    [JsonPropertyName("connector_id")] public required Guid ConnectorId { get; init; }
    /// <summary>Absolute path on the receiver machine, ending in SKILL.md.</summary>
    [JsonPropertyName("path")] public required string Path { get; init; }
    [JsonPropertyName("display_name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayName { get; init; }
    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }
    [JsonPropertyName("status")] public required string Status { get; init; }
    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }
    [JsonPropertyName("created_at")] public required DateTimeOffset CreatedAt { get; init; }
    [JsonPropertyName("updated_at")] public required DateTimeOffset UpdatedAt { get; init; }
}

public sealed record ReceiverSkillRequestsView
{
    [JsonPropertyName("connector_id")] public required Guid ConnectorId { get; init; }
    [JsonPropertyName("requests")] public required IReadOnlyList<ReceiverSkillRequestView> Requests { get; init; }
}

public sealed record AddReceiverSkillCommand
{
    [JsonPropertyName("path")] public required string Path { get; init; }
    [JsonPropertyName("display_name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayName { get; init; }
    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }
}

/// <summary>
/// A receiver's result for one queued Skill request. Only saved / failed / unsupported are
/// accepted; the Hub never invents a result when no receiver reports one.
/// </summary>
public sealed record ReceiverSkillRequestReport
{
    [JsonPropertyName("receiver_instance_id")] public required Guid ReceiverInstanceId { get; init; }
    [JsonPropertyName("request_id")] public required Guid RequestId { get; init; }
    [JsonPropertyName("status")] public required string Status { get; init; }
    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }
}
