using System.Text.Json.Serialization;
using HarnessHub.Contracts.Admin;

namespace HarnessHub.Contracts.Receivers;

/// <summary>Discovery record states (docs/contracts/receiver-discovery.md §3).</summary>
public static class DiscoveryStatuses
{
    public const string Pending = "pending";
    public const string Accepted = "accepted";
    public const string Dismissed = "dismissed";
}

/// <summary>Body of POST /api/v1/receivers/announce, sent with a receiver credential (§3).</summary>
public sealed record ReceiverAnnounceCommand
{
    [JsonPropertyName("installation_id")]
    public required Guid InstallationId { get; init; }

    /// <summary>The access token the receiver generated for itself; the Hub keeps only its digest.</summary>
    [JsonPropertyName("proposed_token")]
    public required string ProposedToken { get; init; }

    [JsonPropertyName("harness")]
    public required AnnouncedSoftware Harness { get; init; }

    [JsonPropertyName("receiver")]
    public AnnouncedSoftware? Receiver { get; init; }

    [JsonPropertyName("host")]
    public string? Host { get; init; }

    [JsonPropertyName("suggested_name")]
    public string? SuggestedName { get; init; }

    /// <summary>Defaults to "acp".</summary>
    [JsonPropertyName("entry_type")]
    public string? EntryType { get; init; }

    [JsonPropertyName("capabilities")]
    public IReadOnlyList<string>? Capabilities { get; init; }
}

public sealed record AnnouncedSoftware
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("version")]
    public string? Version { get; init; }
}

public sealed record ReceiverAnnounceResult
{
    [JsonPropertyName("discovery_id")]
    public required Guid DiscoveryId { get; init; }

    /// <summary>One of <see cref="DiscoveryStatuses"/>.</summary>
    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("agent_id")]
    public Guid? AgentId { get; init; }

    [JsonPropertyName("connector_id")]
    public Guid? ConnectorId { get; init; }

    /// <summary>Suggested wait before the next announce; null once accepted.</summary>
    [JsonPropertyName("poll_after_ms")]
    public int? PollAfterMs { get; init; }
}

public sealed record IssueReceiverCredentialCommand
{
    [JsonPropertyName("label")]
    public required string Label { get; init; }
}

public sealed record ReceiverCredentialView
{
    [JsonPropertyName("credential_id")]
    public required Guid CredentialId { get; init; }

    [JsonPropertyName("team_id")]
    public required Guid TeamId { get; init; }

    [JsonPropertyName("label")]
    public required string Label { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("last_used_at")]
    public DateTimeOffset? LastUsedAt { get; init; }

    [JsonPropertyName("revoked_at")]
    public DateTimeOffset? RevokedAt { get; init; }
}

/// <summary>
/// The plaintext credential is returned only for the first successful issue; a replay of the
/// same idempotency key returns <see cref="Token"/> = null.
/// </summary>
public sealed record IssueReceiverCredentialResult
{
    [JsonPropertyName("credential")]
    public required ReceiverCredentialView Credential { get; init; }

    [JsonPropertyName("token")]
    public string? Token { get; init; }
}

public sealed record ReceiverCredentialsResult
{
    [JsonPropertyName("credentials")]
    public required IReadOnlyList<ReceiverCredentialView> Credentials { get; init; }
}

/// <summary>One receiver that announced itself; never carries a token or digest (§4).</summary>
public sealed record DiscoveredReceiverView
{
    [JsonPropertyName("discovery_id")]
    public required Guid DiscoveryId { get; init; }

    [JsonPropertyName("credential_id")]
    public required Guid CredentialId { get; init; }

    [JsonPropertyName("credential_label")]
    public required string CredentialLabel { get; init; }

    [JsonPropertyName("installation_id")]
    public required Guid InstallationId { get; init; }

    /// <summary>pending or dismissed; accepted records are not listed.</summary>
    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("harness_name")]
    public required string HarnessName { get; init; }

    [JsonPropertyName("harness_version")]
    public string? HarnessVersion { get; init; }

    [JsonPropertyName("receiver_name")]
    public string? ReceiverName { get; init; }

    [JsonPropertyName("receiver_version")]
    public string? ReceiverVersion { get; init; }

    [JsonPropertyName("host")]
    public string? Host { get; init; }

    [JsonPropertyName("suggested_name")]
    public string? SuggestedName { get; init; }

    [JsonPropertyName("entry_type")]
    public required string EntryType { get; init; }

    [JsonPropertyName("capabilities")]
    public required IReadOnlyList<string> Capabilities { get; init; }

    [JsonPropertyName("first_seen_at")]
    public required DateTimeOffset FirstSeenAt { get; init; }

    [JsonPropertyName("last_seen_at")]
    public required DateTimeOffset LastSeenAt { get; init; }
}

public sealed record DiscoveredReceiversResult
{
    [JsonPropertyName("receivers")]
    public required IReadOnlyList<DiscoveredReceiverView> Receivers { get; init; }
}

public sealed record AcceptDiscoveredReceiverCommand
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>A team role key, or null/empty for 无角色 (base permissions only).</summary>
    [JsonPropertyName("role")]
    public string? Role { get; init; }

    [JsonPropertyName("avatar_ref")]
    public string? AvatarRef { get; init; }
}

public sealed record AcceptDiscoveredReceiverResult
{
    [JsonPropertyName("agent")]
    public required AgentAdminView Agent { get; init; }

    [JsonPropertyName("connector")]
    public required ConnectorView Connector { get; init; }
}
