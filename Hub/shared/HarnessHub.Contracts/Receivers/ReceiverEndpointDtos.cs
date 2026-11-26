using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

public sealed record ReceiverEndpointProfile
{
    [JsonPropertyName("display_name")]
    public required string DisplayName { get; init; }

    [JsonPropertyName("default_workspace")]
    public required string DefaultWorkspace { get; init; }

    [JsonPropertyName("path_kind")]
    public required string PathKind { get; init; }

    [JsonPropertyName("browse_roots")]
    public required IReadOnlyList<string> BrowseRoots { get; init; }

    [JsonPropertyName("device_fingerprint")]
    public string? DeviceFingerprint { get; init; }

    [JsonPropertyName("supports_directory_verify")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsDirectoryVerify { get; init; }

    [JsonPropertyName("supports_absolute_browse")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsAbsoluteBrowse { get; init; }
}

public sealed record ReceiverEndpointSync
{
    [JsonPropertyName("installation_id")]
    public required Guid InstallationId { get; init; }

    [JsonPropertyName("receiver_instance_id")]
    public required Guid ReceiverInstanceId { get; init; }

    [JsonPropertyName("profile")]
    public required ReceiverEndpointProfile Profile { get; init; }

    [JsonPropertyName("receipt")]
    public ReceiverDirectoryReceipt? Receipt { get; init; }

    [JsonPropertyName("verify_receipt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverDirectoryVerifyReceipt? VerifyReceipt { get; init; }

    [JsonPropertyName("wait_ms")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int WaitMs { get; init; }
}

public sealed record ReceiverEndpointSyncResult
{
    [JsonPropertyName("request")]
    public ReceiverDirectoryRequest? Request { get; init; }

    [JsonPropertyName("verify_request")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverDirectoryVerifyRequest? VerifyRequest { get; init; }
}

public sealed record ReceiverDirectoryQuery
{
    [JsonPropertyName("root")]
    public required string Root { get; init; }

    [JsonPropertyName("relative_path")]
    public string RelativePath { get; init; } = string.Empty;

    [JsonPropertyName("absolute_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AbsolutePath { get; init; }
}

public sealed record ReceiverDirectoryRequest
{
    [JsonPropertyName("request_id")]
    public required Guid RequestId { get; init; }

    [JsonPropertyName("root")]
    public required string Root { get; init; }

    [JsonPropertyName("relative_path")]
    public required string RelativePath { get; init; }

    [JsonPropertyName("expires_at")]
    public required DateTimeOffset ExpiresAt { get; init; }

    [JsonPropertyName("absolute_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AbsolutePath { get; init; }
}

public sealed record ReceiverDirectoryEntry
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("relative_path")]
    public required string RelativePath { get; init; }
}

public sealed record ReceiverDirectoryReceipt
{
    [JsonPropertyName("request_id")]
    public required Guid RequestId { get; init; }

    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("entries")]
    public IReadOnlyList<ReceiverDirectoryEntry> Entries { get; init; } = Array.Empty<ReceiverDirectoryEntry>();

    [JsonPropertyName("truncated")]
    public bool Truncated { get; init; }

    [JsonPropertyName("error_code")]
    public string? ErrorCode { get; init; }

    [JsonPropertyName("canonical_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CanonicalPath { get; init; }
}

public sealed record ReceiverDirectoryView
{
    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("entries")]
    public IReadOnlyList<ReceiverDirectoryEntry> Entries { get; init; } = Array.Empty<ReceiverDirectoryEntry>();

    [JsonPropertyName("truncated")]
    public bool Truncated { get; init; }

    [JsonPropertyName("error_code")]
    public string? ErrorCode { get; init; }

    [JsonPropertyName("canonical_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CanonicalPath { get; init; }
}

public sealed record ReceiverDirectoryVerifyQuery
{
    [JsonPropertyName("path")]
    public required string Path { get; init; }

    [JsonPropertyName("expected_browse_roots")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ExpectedBrowseRoots { get; init; }

    [JsonPropertyName("expected_receiver_instance_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ExpectedReceiverInstanceId { get; init; }
}

public sealed record ReceiverDirectoryVerifyRequest
{
    [JsonPropertyName("request_id")]
    public required Guid RequestId { get; init; }

    [JsonPropertyName("path")]
    public required string Path { get; init; }

    [JsonPropertyName("expires_at")]
    public required DateTimeOffset ExpiresAt { get; init; }
}

public sealed record ReceiverDirectoryVerifyReceipt
{
    [JsonPropertyName("request_id")]
    public required Guid RequestId { get; init; }

    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("canonical_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CanonicalPath { get; init; }

    [JsonPropertyName("path_kind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PathKind { get; init; }

    [JsonPropertyName("in_browse_roots")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InBrowseRoots { get; init; }

    [JsonPropertyName("error_code")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorCode { get; init; }
}

public sealed record ReceiverDirectoryVerifyView
{
    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("canonical_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CanonicalPath { get; init; }

    [JsonPropertyName("path_kind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PathKind { get; init; }

    [JsonPropertyName("in_browse_roots")]
    public bool InBrowseRoots { get; init; }

    [JsonPropertyName("browse_roots")]
    public IReadOnlyList<string> BrowseRoots { get; init; } = Array.Empty<string>();

    [JsonPropertyName("receiver_instance_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ReceiverInstanceId { get; init; }

    [JsonPropertyName("error_code")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorCode { get; init; }
}

public sealed record ReceiverHistoricalRuntime
{
    [JsonPropertyName("runtime")]
    public required ReceiverRuntime Runtime { get; init; }

    [JsonPropertyName("observed_at")]
    public required DateTimeOffset ObservedAt { get; init; }

    [JsonPropertyName("generation")]
    public required long Generation { get; init; }
}
