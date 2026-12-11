using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

/// <summary>The three local memory scopes a user may enable independently.</summary>
public sealed record ReceiverMemoryScopeSettings
{
    [JsonPropertyName("conversation")] public required bool Conversation { get; init; }
    [JsonPropertyName("friend")] public required bool Friend { get; init; }
    [JsonPropertyName("global")] public required bool Global { get; init; }
}

/// <summary>
/// Switch state only. A Receiver owns this value; the Hub never stores note keys,
/// sources, bodies, task information or filesystem paths here.
/// </summary>
public sealed record ReceiverMemorySettingsState
{
    [JsonPropertyName("revision")] public required long Revision { get; init; }
    [JsonPropertyName("enabled")] public required bool Enabled { get; init; }
    [JsonPropertyName("scopes")] public required ReceiverMemoryScopeSettings Scopes { get; init; }

    [JsonIgnore]
    public bool AllowsConversation => Enabled && Scopes.Conversation;
    [JsonIgnore]
    public bool AllowsFriend => Enabled && Scopes.Friend;
    [JsonIgnore]
    public bool AllowsGlobal => Enabled && Scopes.Global;

    [JsonIgnore]
    public bool HasAnyScope => AllowsConversation || AllowsFriend || AllowsGlobal;
}

/// <summary>Current settings as answered by one live Receiver.</summary>
public sealed record ReceiverMemorySettingsView
{
    [JsonPropertyName("connector_id")] public required Guid ConnectorId { get; init; }
    [JsonPropertyName("receiver_instance_id")] public required Guid ReceiverInstanceId { get; init; }
    [JsonPropertyName("state")] public required string State { get; init; }
    [JsonPropertyName("error_code")] public string? ErrorCode { get; init; }
    [JsonPropertyName("settings")] public ReceiverMemorySettingsState? Settings { get; init; }
}

/// <summary>User intent. The expected revision prevents a stale desktop form from overwriting newer switches.</summary>
public sealed record ReceiverMemorySettingsUpdate
{
    [JsonPropertyName("expected_revision")] public required long ExpectedRevision { get; init; }
    [JsonPropertyName("enabled")] public required bool Enabled { get; init; }
    [JsonPropertyName("scopes")] public required ReceiverMemoryScopeSettings Scopes { get; init; }
}

/// <summary>Short-lived request offered only to the current receiver instance.</summary>
public sealed record ReceiverMemorySettingsRequest
{
    [JsonPropertyName("request_id")] public required Guid RequestId { get; init; }
    [JsonPropertyName("receiver_instance_id")] public required Guid ReceiverInstanceId { get; init; }
    [JsonPropertyName("operation")] public required string Operation { get; init; }
    [JsonPropertyName("expected_revision")] public required long ExpectedRevision { get; init; }
    [JsonPropertyName("enabled")] public required bool Enabled { get; init; }
    [JsonPropertyName("scopes")] public required ReceiverMemoryScopeSettings Scopes { get; init; }
    [JsonPropertyName("expires_at")] public required DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>A receiver-side persisted result. A ready receipt must carry the new settings.</summary>
public sealed record ReceiverMemorySettingsReceipt
{
    [JsonPropertyName("request_id")] public required Guid RequestId { get; init; }
    [JsonPropertyName("state")] public required string State { get; init; }
    [JsonPropertyName("error_code")] public string? ErrorCode { get; init; }
    [JsonPropertyName("settings")] public ReceiverMemorySettingsState? Settings { get; init; }
}

/// <summary>Regular connector poll: current switches, optional read error, and/or an applied receipt.</summary>
public sealed record ReceiverMemorySettingsSync
{
    [JsonPropertyName("receiver_instance_id")] public required Guid ReceiverInstanceId { get; init; }
    [JsonPropertyName("state")] public ReceiverMemorySettingsState? State { get; init; }
    [JsonPropertyName("error_code")] public string? ErrorCode { get; init; }
    [JsonPropertyName("receipt")] public ReceiverMemorySettingsReceipt? Receipt { get; init; }
}

public sealed record ReceiverMemorySettingsSyncResult
{
    [JsonPropertyName("request")] public ReceiverMemorySettingsRequest? Request { get; init; }
}
