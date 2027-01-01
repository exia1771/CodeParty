using HarnessHub.Client.ViewModels.KeyVault;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.KeyVault;

namespace HarnessHub.Client.Data;

/// <summary>Shared Key Vault contract mapping between general and website-account gateway seams.</summary>
internal static class KeyVaultGatewayMapper
{
    // Usernames are a separate opt-in read for the currently displayed settings category.
    // Do not attach them to a shared catalog or reuse them across rotations or connections.
    public static async Task<Dictionary<Guid, string>> LoadUsernamesAsync(
        ServiceGateway gateway, long generation, IEnumerable<KeyVaultEntryView> entries,
        string category, CancellationToken cancellationToken)
    {
        if (!gateway.SupportsKeyVaultUsernames) return [];
        var versions = entries.Where(e => e.Kind == KeyVaultCredentialKinds.UsernamePassword && e.HasUsername && e.Category == category)
            .ToDictionary(e => e.EntryId, e => e.SecretVersion);
        if (versions.Count == 0) return [];

        IReadOnlyList<KeyVaultUsernameView> names;
        try
        {
            names = await gateway.AdminAsync(generation, cancellationToken,
                admin => admin.GetKeyVaultUsernamesAsync(category, cancellationToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException && gateway.Generation == generation)
        {
            // Keep the catalog usable with its existing masked hints when this optional read fails.
            return [];
        }

        return names.Where(n => versions.TryGetValue(n.EntryId, out var version) && version == n.SecretVersion
                && !string.IsNullOrWhiteSpace(n.Username))
            .ToDictionary(n => n.EntryId, n => n.Username);
    }

    public static KeyVaultGrantItem MapGrant(KeyVaultGrantView grant) => new(
        grant.GrantId,
        grant.EntryId,
        grant.Version,
        grant.AgentId,
        grant.AgentDisplayName,
        grant.ScopeKind,
        grant.ProjectId,
        grant.ProjectName,
        grant.BranchId,
        grant.AllowedPurposes,
        grant.ConsumerKey,
        grant.Note,
        grant.Status,
        grant.ExpiresAt,
        grant.CreatedAt,
        grant.SiteOrigin,
        grant.DeviceBindings.Select(MapGrantDevice).ToArray());

    public static KeyVaultUsageItem MapUsage(KeyVaultUsageRecordView usage) => new(
        usage.UsageId,
        usage.EntryId,
        usage.EntryDisplayName,
        usage.Kind,
        usage.AgentDisplayName,
        usage.ConsumerKey,
        usage.Purpose,
        usage.Status,
        usage.OutcomeCode,
        usage.IsActiveSession,
        usage.StartedAt,
        usage.CompletedAt,
        usage.SiteOrigin,
        usage.SiteDomain,
        usage.ProjectName,
        usage.BranchId,
        usage.Note,
        usage.DeviceConnectorId,
        usage.DeviceInstallationId,
        usage.DeviceDisplayName);

    public static KeyVaultAuditItem MapAudit(KeyVaultAccessLogView audit) => new(
        audit.AuditId,
        audit.EntryId,
        audit.EntryDisplayNameSnapshot,
        audit.Action,
        audit.ActorDisplayNameSnapshot,
        audit.TargetDisplayNameSnapshot,
        audit.FixedSummary,
        audit.SanitizedNote,
        audit.Status,
        audit.OccurredAt,
        audit.SiteOriginSnapshot,
        audit.SiteDomainSnapshot,
        audit.DeviceConnectorId,
        audit.DeviceInstallationId,
        audit.DeviceDisplayName);

    // Discovery uses the Harness profile ID as EntryType, while manual pairing uses "receiver".
    // A server-projected endpoint identity, not the entry type or host fingerprint, proves pairing.
    public static bool IsReceiverDeviceCandidate(ConnectorView connector) =>
        connector.ConnectorId != Guid.Empty &&
        (connector.ReceiverInstallationId is { } installationId && installationId != Guid.Empty ||
         connector.ReceiverPending || string.Equals(connector.EntryType, "receiver", StringComparison.OrdinalIgnoreCase));

    public static KeyVaultDeviceChoiceItem MapDeviceChoice(ConnectorView connector)
    {
        var metadata = ConnectorContractFields.Read(connector);
        var name = ConnectorContractFields.ShortLabel(connector, metadata);
        var pathKind = ConnectorContractFields.PathKindLabel(metadata.ReceiverPathKind);
        return new KeyVaultDeviceChoiceItem(
            connector.ConnectorId,
            connector.AgentId,
            name,
            connector.ReceiverInstallationId,
            pathKind,
            metadata.IsReceiverOnline,
            metadata.ReceiverPending,
            connector.RevokedAt is not null);
    }

    public static SaveKeyVaultGrantCommand CreateSaveGrantCommand(
        Guid? grantId,
        int expectedVersion,
        KeyVaultGrantDraft draft,
        bool supportsDeviceBindings) => new()
        {
            GrantId = grantId,
            ExpectedVersion = grantId is null ? null : expectedVersion,
            AgentId = draft.AgentId,
            ScopeKind = draft.ScopeKind,
            ProjectId = draft.ProjectId,
            BranchId = draft.BranchId,
            AllowedPurposes = draft.Purposes,
            ConsumerKey = draft.ConsumerKey,
            SiteOrigin = draft.SiteOrigin,
            AllowedReceiverConnectorIds = supportsDeviceBindings ? draft.AllowedReceiverConnectorIds : null,
            Note = draft.Note,
            ExpiresAt = draft.ExpiresAt
        };

    public static async Task<IReadOnlyList<KeyVaultFriendItem>> LoadFriendsAsync(
        ServiceGateway gateway,
        Func<Task<Guid?>> resolveTeam,
        CancellationToken cancellationToken)
    {
        var team = await resolveTeam();
        if (team is not { } teamId) return [];
        var agents = await gateway.AdminAsync(admin => admin.GetTeamAgentsAsync(teamId, cancellationToken));
        return agents.Agents
            .Where(agent => agent.AgentId != Guid.Empty && !agent.Archived)
            .Select(agent => new KeyVaultFriendItem(agent.AgentId, agent.Name))
            .ToArray();
    }

    public static CommandOptions Options(string prefix) => new()
    {
        IdempotencyKey = $"key-vault-{prefix}-{Guid.NewGuid():N}"
    };

    private static KeyVaultGrantDeviceItem MapGrantDevice(KeyVaultGrantDeviceView device) => new(
        device.ConnectorId,
        device.InstallationId,
        device.DisplayName);
}
