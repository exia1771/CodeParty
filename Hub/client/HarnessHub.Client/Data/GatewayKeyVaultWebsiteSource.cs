using HarnessHub.Client.ViewModels.KeyVault;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.KeyVault;
using HarnessHub.Contracts.Queries;

namespace HarnessHub.Client.Data;

/// <summary>Maps shared website-account catalog into the settings view seam.</summary>
internal sealed class GatewayKeyVaultWebsiteSource(ServiceGateway gateway, Func<Task<Guid?>> resolveTeam) : IKeyVaultWebsiteSource
{
    public bool IsSupported => gateway.SupportsKeyVaultWebsiteAccounts;
    public bool SupportsDeviceBindings => gateway.SupportsKeyVaultDeviceBindings;
    public long Generation => gateway.Generation;
    public object ScopeIdentity => gateway;

    public async Task<IReadOnlyList<KeyVaultWebsiteGroup>> GetAsync(CancellationToken cancellationToken)
    {
        var catalog = await gateway.AdminAsync(admin => admin.GetKeyVaultCatalogAsync(cancellationToken));
        return catalog.WebsiteDomains
            .Select(group => new KeyVaultWebsiteGroup(
                group.SiteDomain,
                group.Origins,
                group.EntryIds
                    .Select(id => catalog.Entries.FirstOrDefault(entry => entry.EntryId == id))
                    .Where(entry => entry is { Category: KeyVaultEntryCategories.WebsiteAccount })
                    .Select(entry => new KeyVaultWebsiteAccount(
                        entry!.EntryId,
                        entry.AccountLabel ?? entry.DisplayName,
                        entry.UsernameHint,
                        entry.SiteOrigin ?? string.Empty,
                        entry.Status,
                        entry.HasPassword,
                        entry.Grants.Count(grant => grant.Status == KeyVaultGrantStatuses.Active),
                        entry.LastUsedAt,
                        entry.Version,
                        entry.SecretVersion,
                        entry.Description,
                        entry.AllowedPurposes,
                        entry.Grants.Select(KeyVaultGatewayMapper.MapGrant).ToArray()))
                    .ToArray()))
            .ToArray();
    }

    public async Task SaveAccountAsync(KeyVaultWebsiteAccountDraft draft, CancellationToken cancellationToken)
    {
        var credentials = BuildCredentials(draft);
        var options = KeyVaultGatewayMapper.Options("website-save");
        if (draft.EntryId is { } entryId)
        {
            await gateway.AdminAsync(admin => admin.UpdateKeyVaultEntryAsync(entryId, new UpdateKeyVaultEntryCommand
            {
                ExpectedVersion = draft.ExpectedVersion,
                DisplayName = draft.DisplayName,
                AccountLabel = draft.AccountLabel,
                SiteDomain = DomainOf(draft.SiteOrigin),
                SiteOrigin = draft.SiteOrigin,
                Description = draft.Description,
                AllowedPurposes = draft.Purposes,
                Credentials = credentials
            }, options, cancellationToken));
            return;
        }

        await gateway.AdminAsync(admin => admin.CreateKeyVaultEntryAsync(new CreateKeyVaultEntryCommand
        {
            DisplayName = draft.DisplayName,
            AccountLabel = draft.AccountLabel,
            Kind = KeyVaultCredentialKinds.UsernamePassword,
            Category = KeyVaultEntryCategories.WebsiteAccount,
            SiteDomain = DomainOf(draft.SiteOrigin),
            SiteOrigin = draft.SiteOrigin,
            Description = draft.Description,
            AllowedPurposes = draft.Purposes,
            Credentials = credentials ?? throw new InvalidOperationException("A new website account requires credentials.")
        }, options, cancellationToken));
    }

    public async Task ApproveAccountAsync(Guid entryId, int expectedVersion, CancellationToken cancellationToken) =>
        await gateway.AdminAsync(admin => admin.ApproveKeyVaultEntryAsync(entryId, new ApproveKeyVaultEntryCommand
        {
            ExpectedVersion = expectedVersion
        }, KeyVaultGatewayMapper.Options("website-approve"), cancellationToken));

    public async Task RevokeAccountAsync(Guid entryId, int expectedVersion, CancellationToken cancellationToken) =>
        await gateway.AdminAsync(admin => admin.RevokeKeyVaultEntryAsync(entryId, new RevokeKeyVaultEntryCommand
        {
            ExpectedVersion = expectedVersion,
            Reason = "user_revoked"
        }, KeyVaultGatewayMapper.Options("website-revoke"), cancellationToken));

    public Task<IReadOnlyList<KeyVaultFriendItem>> GetFriendsAsync(CancellationToken cancellationToken) =>
        KeyVaultGatewayMapper.LoadFriendsAsync(gateway, resolveTeam, cancellationToken);

    public async Task<IReadOnlyList<KeyVaultDeviceChoiceItem>> GetDevicesAsync(CancellationToken cancellationToken)
    {
        if (!gateway.SupportsKeyVaultDeviceBindings) return [];
        var team = await resolveTeam();
        if (team is not { } teamId) return [];
        var connectors = await gateway.AdminAsync(admin => admin.GetTeamConnectorsAsync(teamId, cancellationToken));
        return connectors.Connectors
            .Where(connector => connector.ConnectorId != Guid.Empty
                && string.Equals(connector.EntryType, "receiver", StringComparison.OrdinalIgnoreCase))
            .Select(KeyVaultGatewayMapper.MapDeviceChoice)
            .ToArray();
    }

    public async Task SaveGrantAsync(Guid entryId, Guid? grantId, int expectedVersion, KeyVaultGrantDraft draft, CancellationToken cancellationToken) =>
        await gateway.AdminAsync(admin => admin.SaveKeyVaultGrantAsync(
            entryId,
            KeyVaultGatewayMapper.CreateSaveGrantCommand(grantId, expectedVersion, draft, gateway.SupportsKeyVaultDeviceBindings),
            KeyVaultGatewayMapper.Options("website-grant-save"),
            cancellationToken));

    public async Task RevokeGrantAsync(Guid entryId, Guid grantId, int expectedVersion, CancellationToken cancellationToken) =>
        await gateway.AdminAsync(admin => admin.RevokeKeyVaultGrantAsync(entryId, grantId, new RevokeKeyVaultGrantCommand
        {
            ExpectedVersion = expectedVersion,
            Reason = "user_revoked"
        }, KeyVaultGatewayMapper.Options("website-grant-revoke"), cancellationToken));

    public async Task<KeyVaultHistoryPage<KeyVaultUsageItem>> GetUsageAsync(string siteOrigin, Guid? entryId, string? cursor, CancellationToken cancellationToken)
    {
        var page = await gateway.AdminAsync(admin => admin.GetKeyVaultUsageHistoryAsync(new KeyVaultAuditQuery
        {
            SiteOrigin = siteOrigin,
            EntryId = entryId,
            Cursor = cursor
        }, cancellationToken));
        return new KeyVaultHistoryPage<KeyVaultUsageItem>(page.Items.Select(KeyVaultGatewayMapper.MapUsage).ToArray(), page.NextCursor);
    }

    private static string DomainOf(string origin) =>
        KeyVaultWebsiteOrigin.TryNormalize(origin, out _, out var domain)
            ? domain
            : throw new InvalidOperationException("Website origin must be a normalized HTTPS origin.");

    private static KeyVaultCredentialsDraft? BuildCredentials(KeyVaultWebsiteAccountDraft draft)
    {
        if (!draft.ReplaceSecret) return null;
        return new KeyVaultCredentialsDraft
        {
            Username = new KeyVaultSecretEdit { Action = KeyVaultSecretActions.Replace, Value = draft.Username },
            Password = new KeyVaultSecretEdit { Action = KeyVaultSecretActions.Replace, Value = draft.Password }
        };
    }
}
