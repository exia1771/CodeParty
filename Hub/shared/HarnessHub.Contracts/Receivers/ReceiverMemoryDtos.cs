using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

/// <summary>Desktop-only, bound to a trusted live membership route; never accepts a local filesystem path.</summary>
public sealed record ReceiverMemoryQuery
{
    [JsonPropertyName("membership_id")] public required Guid MembershipId { get; init; }
    [JsonPropertyName("connector_id")] public required Guid ConnectorId { get; init; }
    [JsonPropertyName("receiver_instance_id")] public required Guid ReceiverInstanceId { get; init; }
    [JsonPropertyName("generation")] public required long Generation { get; init; }
    [JsonPropertyName("workspace_request_id")] public Guid? WorkspaceRequestId { get; init; }
    [JsonPropertyName("scope")] public required string Scope { get; init; }
    /// <summary>Null for listing; required for an explicit View of one listed entry.</summary>
    [JsonPropertyName("key")] public string? Key { get; init; }
    [JsonPropertyName("expected_revision")] public long? ExpectedRevision { get; init; }
    /// <summary>Opaque store identity from the list result; required for View.</summary>
    [JsonPropertyName("root_id")] public string? RootId { get; init; }
}

/// <summary>One short-lived desktop request offered only to its current receiver route.</summary>
public sealed record ReceiverMemoryRequest
{
    [JsonPropertyName("request_id")] public required Guid RequestId { get; init; }
    [JsonPropertyName("membership_id")] public required Guid MembershipId { get; init; }
    [JsonPropertyName("receiver_instance_id")] public required Guid ReceiverInstanceId { get; init; }
    [JsonPropertyName("generation")] public required long Generation { get; init; }
    [JsonPropertyName("workspace_request_id")] public Guid? WorkspaceRequestId { get; init; }
    [JsonPropertyName("operation")] public required string Operation { get; init; }
    [JsonPropertyName("scope")] public required string Scope { get; init; }
    [JsonPropertyName("key")] public string? Key { get; init; }
    [JsonPropertyName("expected_revision")] public long? ExpectedRevision { get; init; }
    [JsonPropertyName("root_id")] public string? RootId { get; init; }
    [JsonPropertyName("expires_at")] public required DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>Only directory metadata, not the agent-supplied source label or note body.</summary>
public sealed record ReceiverMemoryEntry
{
    [JsonPropertyName("key")] public required string Key { get; init; }
    [JsonPropertyName("revision")] public required long Revision { get; init; }
    [JsonPropertyName("updated_at")] public required DateTimeOffset UpdatedAt { get; init; }
    /// <summary>Presentation hint only. The Receiver still checks its current local policy on every View.</summary>
    [JsonPropertyName("can_view")] public required bool CanView { get; init; }
}

/// <summary>Transient, requester-only result. List has only metadata. Read has exactly one matching body.</summary>
public sealed record ReceiverMemoryResult
{
    [JsonPropertyName("request_id")] public required Guid RequestId { get; init; }
    [JsonPropertyName("state")] public required string State { get; init; }
    [JsonPropertyName("error_code")] public string? ErrorCode { get; init; }
    [JsonPropertyName("scope")] public string? Scope { get; init; }
    [JsonPropertyName("root_id")] public string? RootId { get; init; }
    [JsonPropertyName("entries")] public IReadOnlyList<ReceiverMemoryEntry>? Entries { get; init; }
    [JsonPropertyName("key")] public string? Key { get; init; }
    [JsonPropertyName("revision")] public long? Revision { get; init; }
    [JsonPropertyName("content")] public string? Content { get; init; }
    /// <summary>Present only in a directory receipt; true if an unmigrated or unreadable legacy source is omitted.</summary>
    [JsonPropertyName("partial")] public bool? Partial { get; init; }
}

/// <summary>Regular polling has an empty receipt; note data is sent only for a pending user request.</summary>
public sealed record ReceiverMemorySync
{
    [JsonPropertyName("membership_id")] public required Guid MembershipId { get; init; }
    [JsonPropertyName("receiver_instance_id")] public required Guid ReceiverInstanceId { get; init; }
    [JsonPropertyName("generation")] public required long Generation { get; init; }
    [JsonPropertyName("workspace_request_id")] public Guid? WorkspaceRequestId { get; init; }
    [JsonPropertyName("receipt")] public ReceiverMemoryResult? Receipt { get; init; }
}

public sealed record ReceiverMemorySyncResult
{
    [JsonPropertyName("request")] public ReceiverMemoryRequest? Request { get; init; }
}
