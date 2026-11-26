using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

/// <summary>Desktop-only read intent, fenced to the selected confirmed workspace.</summary>
public sealed record ReceiverResourceQuery
{
    [JsonPropertyName("membership_id")] public required Guid MembershipId { get; init; }
    [JsonPropertyName("connector_id")] public required Guid ConnectorId { get; init; }
    [JsonPropertyName("receiver_instance_id")] public required Guid ReceiverInstanceId { get; init; }
    [JsonPropertyName("generation")] public required long Generation { get; init; }
    [JsonPropertyName("workspace_request_id")] public Guid? WorkspaceRequestId { get; init; }
    /// <summary>list or read. Paths use forward slashes, relative to the confirmed root.</summary>
    [JsonPropertyName("operation")] public required string Operation { get; init; }
    [JsonPropertyName("relative_path")] public string RelativePath { get; init; } = "";
}

public sealed record ReceiverResourceRequest
{
    [JsonPropertyName("request_id")] public required Guid RequestId { get; init; }
    [JsonPropertyName("membership_id")] public required Guid MembershipId { get; init; }
    [JsonPropertyName("receiver_instance_id")] public required Guid ReceiverInstanceId { get; init; }
    [JsonPropertyName("generation")] public required long Generation { get; init; }
    [JsonPropertyName("workspace_request_id")] public Guid? WorkspaceRequestId { get; init; }
    [JsonPropertyName("actual_path")] public required string ActualPath { get; init; }
    [JsonPropertyName("operation")] public required string Operation { get; init; }
    [JsonPropertyName("relative_path")] public required string RelativePath { get; init; }
    [JsonPropertyName("expires_at")] public required DateTimeOffset ExpiresAt { get; init; }
}

public sealed record ReceiverResourceEntry
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("relative_path")] public required string RelativePath { get; init; }
    [JsonPropertyName("is_directory")] public required bool IsDirectory { get; init; }
    [JsonPropertyName("size_bytes")] public long? SizeBytes { get; init; }
}

/// <summary>Transient desktop response; never persisted as chat, telemetry or MCP output.</summary>
public sealed record ReceiverResourceResult
{
    [JsonPropertyName("request_id")] public required Guid RequestId { get; init; }
    [JsonPropertyName("state")] public required string State { get; init; }
    /// <summary>unavailable, invalid_path, forbidden, too_large, stale or unsupported.</summary>
    [JsonPropertyName("error_code")] public string? ErrorCode { get; init; }
    [JsonPropertyName("entries")] public IReadOnlyList<ReceiverResourceEntry>? Entries { get; init; }
    [JsonPropertyName("content_base64")] public string? ContentBase64 { get; init; }
    [JsonPropertyName("truncated")] public bool Truncated { get; init; }
}

public sealed record ReceiverResourceSync
{
    [JsonPropertyName("membership_id")] public required Guid MembershipId { get; init; }
    [JsonPropertyName("receiver_instance_id")] public required Guid ReceiverInstanceId { get; init; }
    [JsonPropertyName("generation")] public required long Generation { get; init; }
    [JsonPropertyName("workspace_request_id")] public Guid? WorkspaceRequestId { get; init; }
    [JsonPropertyName("receipt")] public ReceiverResourceResult? Receipt { get; init; }
}

public sealed record ReceiverResourceSyncResult
{
    [JsonPropertyName("request")] public ReceiverResourceRequest? Request { get; init; }
}
