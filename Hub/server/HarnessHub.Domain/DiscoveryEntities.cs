namespace HarnessHub.Domain;

/// <summary>Limits and states from docs/contracts/receiver-discovery.md §2–§5.</summary>
public static class ReceiverDiscoveryRules
{
    public const string Pending = "pending";
    public const string Accepted = "accepted";
    public const string Dismissed = "dismissed";

    /// <summary>Plaintext prefix of a receiver credential; it only helps a person tell the two kinds apart.</summary>
    public const string CredentialPrefix = "hhr_";

    public const int MaxLabelLength = 64;
    public const int MaxActiveCredentialsPerTeam = 16;

    /// <summary>pending + dismissed records a team may hold before announce returns RATE_LIMITED.</summary>
    public const int MaxOpenDiscoveriesPerTeam = 64;

    public const int MaxNameLength = 64;
    public const int MaxVersionLength = 64;
    public const int MaxHostLength = 128;
    public const int MaxEntryTypeLength = 32;
    public const int MaxCapabilities = 32;
    public const int MaxCapabilityLength = 64;
    public const int MaxDigestLength = 128;

    public const string DefaultEntryType = "acp";

    public const int PendingPollMilliseconds = 5000;
    public const int DismissedPollMilliseconds = 60000;
}

/// <summary>
/// A team credential a receiver uses only to announce itself. Only the SHA-256 digest of the
/// plaintext is stored; it never authenticates any other endpoint.
/// </summary>
public sealed class ReceiverCredential
{
    private ReceiverCredential()
    {
    }

    public Guid Id { get; private set; }

    public Guid TeamId { get; private set; }

    public string Label { get; private set; } = string.Empty;

    public string TokenDigest { get; private set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? LastUsedAt { get; private set; }

    public DateTimeOffset? RevokedAt { get; private set; }

    public bool IsActive => RevokedAt is null;

    public static ReceiverCredential Create(Guid id, Guid teamId, string label, string tokenDigest, DateTimeOffset at) => new()
    {
        Id = id,
        TeamId = teamId,
        Label = label,
        TokenDigest = tokenDigest,
        CreatedAt = at
    };

    public void MarkUsed(DateTimeOffset at)
    {
        LastUsedAt = at;
    }

    public void Revoke(DateTimeOffset at)
    {
        RevokedAt ??= at;
    }
}

/// <summary>What a receiver said about itself in its latest announce, already validated.</summary>
public sealed record ReceiverAnnouncement(
    string HarnessName,
    string? HarnessVersion,
    string? ReceiverName,
    string? ReceiverVersion,
    string? Host,
    string? SuggestedName,
    string EntryType,
    IReadOnlyList<string> Capabilities,
    string ProposedTokenDigest);

/// <summary>
/// One receiver installation seen through one credential. Pending / dismissed records carry the
/// latest self-report; an accepted record remembers the friend and connector it became.
/// </summary>
public sealed class DiscoveredReceiver
{
    private DiscoveredReceiver()
    {
    }

    public Guid Id { get; private set; }

    public Guid TeamId { get; private set; }

    public Guid CredentialId { get; private set; }

    public Guid InstallationId { get; private set; }

    public string Status { get; private set; } = ReceiverDiscoveryRules.Pending;

    public string HarnessName { get; private set; } = string.Empty;

    public string? HarnessVersion { get; private set; }

    public string? ReceiverName { get; private set; }

    public string? ReceiverVersion { get; private set; }

    public string? Host { get; private set; }

    public string? SuggestedName { get; private set; }

    public string EntryType { get; private set; } = ReceiverDiscoveryRules.DefaultEntryType;

    public List<string> Capabilities { get; private set; } = new();

    /// <summary>Digest of the latest proposed access token; the plaintext is never stored.</summary>
    public string ProposedTokenDigest { get; private set; } = string.Empty;

    public DateTimeOffset FirstSeenAt { get; private set; }

    public DateTimeOffset LastSeenAt { get; private set; }

    public Guid? AgentId { get; private set; }

    public Guid? ConnectorId { get; private set; }

    public bool IsOpen => Status is ReceiverDiscoveryRules.Pending or ReceiverDiscoveryRules.Dismissed;

    public static DiscoveredReceiver Create(
        Guid id,
        Guid teamId,
        Guid credentialId,
        Guid installationId,
        ReceiverAnnouncement announcement,
        DateTimeOffset at)
    {
        var record = new DiscoveredReceiver
        {
            Id = id,
            TeamId = teamId,
            CredentialId = credentialId,
            InstallationId = installationId,
            Status = ReceiverDiscoveryRules.Pending,
            FirstSeenAt = at
        };
        record.Refresh(announcement, at);
        return record;
    }

    /// <summary>Takes the latest self-report and proposed token digest; the status is unchanged.</summary>
    public void Refresh(ReceiverAnnouncement announcement, DateTimeOffset at)
    {
        HarnessName = announcement.HarnessName;
        HarnessVersion = announcement.HarnessVersion;
        ReceiverName = announcement.ReceiverName;
        ReceiverVersion = announcement.ReceiverVersion;
        Host = announcement.Host;
        SuggestedName = announcement.SuggestedName;
        EntryType = announcement.EntryType;
        Capabilities = announcement.Capabilities.ToList();
        ProposedTokenDigest = announcement.ProposedTokenDigest;
        LastSeenAt = at;
    }

    public void Seen(DateTimeOffset at)
    {
        LastSeenAt = at;
    }

    public void Accept(Guid agentId, Guid connectorId)
    {
        Status = ReceiverDiscoveryRules.Accepted;
        AgentId = agentId;
        ConnectorId = connectorId;
    }

    public void Dismiss()
    {
        Status = ReceiverDiscoveryRules.Dismissed;
    }

    /// <summary>The friend was deleted or its connector revoked: the receiver is a candidate again.</summary>
    public void Reopen(ReceiverAnnouncement announcement, DateTimeOffset at)
    {
        Status = ReceiverDiscoveryRules.Pending;
        AgentId = null;
        ConnectorId = null;
        Refresh(announcement, at);
    }
}
