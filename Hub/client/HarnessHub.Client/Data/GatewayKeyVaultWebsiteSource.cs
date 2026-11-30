using HarnessHub.Client.ViewModels.KeyVault;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.KeyVault;
using HarnessHub.Contracts.Queries;

namespace HarnessHub.Client.Data;

/// <summary>Maps shared website-account catalog into the settings view seam.</summary>
internal sealed class GatewayKeyVaultWebsiteSource(ServiceGateway gateway, Func<Task<Guid?>> resolveTeam) : IKeyVaultWebsiteSource
{
    public bool IsSupported => gateway.SupportsKeyVaultWebsiteAccounts;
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
                        entry.Grants.Select(MapGrant).ToArray()))
                    .ToArray()))
            .ToArray();
    }

    public async Task SaveAccountAsync(KeyVaultWebsiteAccountDraft draft, CancellationToken cancellationToken)
    {
        var credentials = BuildCredentials(draft);
        var options = Options("website-save");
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
        }, Options("website-approve"), cancellationToken));

    public async Task RevokeAccountAsync(Guid entryId, int expectedVersion, CancellationToken cancellationToken) =>
        await gateway.AdminAsync(admin => admin.RevokeKeyVaultEntryAsync(entryId, new RevokeKeyVaultEntryCommand
        {
            ExpectedVersion = expectedVersion,
            Reason = "user_revoked"
        }, Options("website-revoke"), cancellationToken));

    public async Task<IReadOnlyList<KeyVaultFriendItem>> GetFriendsAsync(CancellationToken cancellationToken)
    {
        var team = await resolveTeam();
        if (team is not { } teamId) return [];
        var members = await gateway.QueryAsync((queries, token) => queries.GetMembersAsync(teamId, token), cancellationToken);
        return members.Members
            .Where(member => member.AgentId != Guid.Empty && !member.Archived)
            .Select(member => new KeyVaultFriendItem(member.AgentId, member.Name))
            .ToArray();
    }

    public async Task SaveGrantAsync(Guid entryId, Guid? grantId, int expectedVersion, KeyVaultGrantDraft draft, CancellationToken cancellationToken) =>
        await gateway.AdminAsync(admin => admin.SaveKeyVaultGrantAsync(entryId, new SaveKeyVaultGrantCommand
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
            Note = draft.Note,
            ExpiresAt = draft.ExpiresAt
        }, Options("website-grant-save"), cancellationToken));

    public async Task RevokeGrantAsync(Guid entryId, Guid grantId, int expectedVersion, CancellationToken cancellationToken) =>
        await gateway.AdminAsync(admin => admin.RevokeKeyVaultGrantAsync(entryId, grantId, new RevokeKeyVaultGrantCommand
        {
            ExpectedVersion = expectedVersion,
            Reason = "user_revoked"
        }, Options("website-grant-revoke"), cancellationToken));

    public async Task<KeyVaultHistoryPage<KeyVaultUsageItem>> GetUsageAsync(string siteOrigin, Guid? entryId, string? cursor, CancellationToken cancellationToken)
    {
        var page = await gateway.AdminAsync(admin => admin.GetKeyVaultUsageHistoryAsync(new KeyVaultAuditQuery
        {
            SiteOrigin = siteOrigin,
            EntryId = entryId,
            Cursor = cursor
        }, cancellationToken));
        return new KeyVaultHistoryPage<KeyVaultUsageItem>(page.Items.Select(MapUsage).ToArray(), page.NextCursor);
    }

    private static KeyVaultUsageItem MapUsage(KeyVaultUsageRecordView usage) => new(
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
        usage.Note);

    private static KeyVaultGrantItem MapGrant(KeyVaultGrantView grant) => new(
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
        grant.SiteOrigin);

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

    private static CommandOptions Options(string prefix) => new()
    {
        IdempotencyKey = $"key-vault-{prefix}-{Guid.NewGuid():N}"
    };
}
