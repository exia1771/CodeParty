using HarnessHub.Client.ViewModels.KeyVault;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.KeyVault;
using HarnessHub.Contracts.Queries;

namespace HarnessHub.Client.Data;

/// <summary>Maps the shared Key Vault contract into the settings view seam; secrets remain write-only.</summary>
internal sealed class GatewayKeyVaultSource(ServiceGateway gateway, Func<Task<Guid?>> resolveTeam) : IKeyVaultSource
{
    public object ScopeIdentity => gateway;
    public long Generation => gateway.Generation;
    public bool IsSupported => gateway.SupportsKeyVault;

    public async Task<KeyVaultSnapshot> GetAsync(CancellationToken cancellationToken)
    {
        var catalogTask = gateway.AdminAsync(admin => admin.GetKeyVaultCatalogAsync(cancellationToken));
        var usageTask = gateway.AdminAsync(admin => admin.GetKeyVaultUsageHistoryAsync(new KeyVaultAuditQuery(), cancellationToken));
        var auditTask = gateway.AdminAsync(admin => admin.GetKeyVaultAuditLogsAsync(new KeyVaultAuditQuery(), cancellationToken));
        await Task.WhenAll(catalogTask, usageTask, auditTask);

        var catalog = await catalogTask;
        var usage = await usageTask;
        var audit = await auditTask;
        IReadOnlyList<KeyVaultFriendItem> friends;
        try
        {
            friends = await LoadFriendsAsync(cancellationToken);
        }
        catch (Exception)
        {
            // Friend lookup needs a team context; never hide the credential catalog because it failed.
            friends = [];
        }

        // 网站账号有自己的目录页；仅在服务声明该分类时从“其他凭据”投影中排除，旧版条目原样保留。
        var visibleEntries = gateway.SupportsKeyVaultWebsiteAccounts
            ? catalog.Entries.Where(entry => entry.Category != KeyVaultEntryCategories.WebsiteAccount)
            : catalog.Entries;

        return new KeyVaultSnapshot(
            true,
            null,
            catalog.Consumers.Select(consumer => new KeyVaultConsumerItem(
                consumer.ConsumerKey,
                consumer.DisplayName,
                consumer.SupportedKinds)).ToArray(),
            friends,
            visibleEntries.Select(MapEntry).ToArray(),
            catalog.ActiveSessions.Select(MapUsage).ToArray(),
            usage.Items.Select(MapUsage).ToArray(),
            audit.Items.Select(MapAudit).ToArray(),
            usage.NextCursor,
            audit.NextCursor);
    }

    public async Task<KeyVaultHistoryPage<KeyVaultUsageItem>> GetUsageAsync(string? cursor, CancellationToken cancellationToken)
    {
        var page = await gateway.AdminAsync(admin => admin.GetKeyVaultUsageHistoryAsync(new KeyVaultAuditQuery
        {
            Cursor = cursor
        }, cancellationToken));
        return new KeyVaultHistoryPage<KeyVaultUsageItem>(page.Items.Select(MapUsage).ToArray(), page.NextCursor);
    }

    public async Task<KeyVaultHistoryPage<KeyVaultAuditItem>> GetAuditAsync(string? cursor, CancellationToken cancellationToken)
    {
        var page = await gateway.AdminAsync(admin => admin.GetKeyVaultAuditLogsAsync(new KeyVaultAuditQuery
        {
            Cursor = cursor
        }, cancellationToken));
        return new KeyVaultHistoryPage<KeyVaultAuditItem>(page.Items.Select(MapAudit).ToArray(), page.NextCursor);
    }

    public async Task SaveEntryAsync(KeyVaultEntryDraft draft, Guid? entryId, int expectedVersion, CancellationToken cancellationToken)
    {
        var credentials = BuildCredentials(draft);
        var options = Options("entry-save");
        if (entryId is { } id)
        {
            await gateway.AdminAsync(admin => admin.UpdateKeyVaultEntryAsync(id, new UpdateKeyVaultEntryCommand
            {
                ExpectedVersion = expectedVersion,
                DisplayName = draft.DisplayName,
                AccountLabel = draft.AccountLabel,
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
            Kind = draft.Kind,
            Description = draft.Description,
            AllowedPurposes = draft.Purposes,
            Credentials = credentials ?? throw new InvalidOperationException("A new credential requires a secret.")
        }, options, cancellationToken));
    }

    public async Task ApproveEntryAsync(Guid entryId, int expectedVersion, CancellationToken cancellationToken) =>
        await gateway.AdminAsync(admin => admin.ApproveKeyVaultEntryAsync(entryId, new ApproveKeyVaultEntryCommand
        {
            ExpectedVersion = expectedVersion
        }, Options("entry-approve"), cancellationToken));

    public async Task RevokeEntryAsync(Guid entryId, int expectedVersion, string? reason, CancellationToken cancellationToken) =>
        await gateway.AdminAsync(admin => admin.RevokeKeyVaultEntryAsync(entryId, new RevokeKeyVaultEntryCommand
        {
            ExpectedVersion = expectedVersion,
            Reason = reason
        }, Options("entry-revoke"), cancellationToken));

    public async Task RotateEntryAsync(Guid entryId, int expectedVersion, int expectedSecretVersion, KeyVaultEntryDraft draft, CancellationToken cancellationToken) =>
        await gateway.AdminAsync(admin => admin.RotateKeyVaultEntryAsync(entryId, new RotateKeyVaultEntryCommand
        {
            ExpectedVersion = expectedVersion,
            ExpectedSecretVersion = expectedSecretVersion,
            Credentials = BuildCredentials(draft) ?? throw new InvalidOperationException("Rotation requires a new secret."),
            Note = draft.Description
        }, Options("entry-rotate"), cancellationToken));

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
        }, Options("grant-save"), cancellationToken));

    public async Task RevokeGrantAsync(Guid entryId, Guid grantId, int expectedVersion, CancellationToken cancellationToken) =>
        await gateway.AdminAsync(admin => admin.RevokeKeyVaultGrantAsync(entryId, grantId, new RevokeKeyVaultGrantCommand
        {
            ExpectedVersion = expectedVersion,
            Reason = "user_revoked"
        }, Options("grant-revoke"), cancellationToken));

    public async Task RevokeLeaseAsync(Guid usageId, CancellationToken cancellationToken) =>
        await gateway.AdminAsync(admin => admin.RevokeKeyVaultLeaseAsync(usageId, new RevokeKeyVaultLeaseCommand
        {
            Reason = "user_stopped"
        }, Options("lease-revoke"), cancellationToken));

    private async Task<IReadOnlyList<KeyVaultFriendItem>> LoadFriendsAsync(CancellationToken cancellationToken)
    {
        var team = await resolveTeam();
        if (team is not { } teamId) return [];
        var members = await gateway.QueryAsync((queries, token) => queries.GetMembersAsync(teamId, token), cancellationToken);
        return members.Members
            .Where(member => member.AgentId != Guid.Empty && !member.Archived)
            .Select(member => new KeyVaultFriendItem(member.AgentId, member.Name))
            .ToArray();
    }

    private static KeyVaultCredentialsDraft? BuildCredentials(KeyVaultEntryDraft draft)
    {
        if (!draft.ReplaceSecret) return null;
        return draft.Kind switch
        {
            KeyVaultCredentialKinds.Token => new KeyVaultCredentialsDraft
            {
                Token = Replace(draft.Token)
            },
            KeyVaultCredentialKinds.ApiKey => new KeyVaultCredentialsDraft
            {
                ApiKey = Replace(draft.ApiKey)
            },
            KeyVaultCredentialKinds.UsernamePassword => new KeyVaultCredentialsDraft
            {
                Username = Replace(draft.Username),
                Password = Replace(draft.Password)
            },
            _ => throw new InvalidOperationException("Unsupported Key Vault credential kind.")
        };
    }

    private static KeyVaultSecretEdit Replace(string? value) => new()
    {
        Action = KeyVaultSecretActions.Replace,
        Value = value
    };

    private static CommandOptions Options(string prefix) => new()
    {
        IdempotencyKey = $"key-vault-{prefix}-{Guid.NewGuid():N}"
    };

    private static KeyVaultEntryItem MapEntry(KeyVaultEntryView entry) => new(
        entry.EntryId,
        entry.Version,
        entry.SecretVersion,
        entry.DisplayName,
        entry.AccountLabel,
        entry.Kind,
        entry.Status,
        entry.OwnerKind,
        entry.OwnerDisplayName,
        entry.Description,
        entry.AllowedPurposes,
        entry.HasSecret,
        entry.HasUsername,
        entry.HasPassword,
        entry.SecretHint,
        entry.Consumable,
        entry.ConsumptionStatus,
        entry.ActiveLeaseCount,
        entry.Grants.Select(MapGrant).ToArray(),
        entry.UpdatedAt,
        entry.RotatedAt,
        entry.RevokedAt);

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

    private static KeyVaultAuditItem MapAudit(KeyVaultAccessLogView audit) => new(
        audit.AuditId,
        audit.EntryId,
        audit.EntryDisplayNameSnapshot,
        audit.Action,
        audit.ActorDisplayNameSnapshot,
        audit.TargetDisplayNameSnapshot,
        audit.FixedSummary,
        audit.SanitizedNote,
        audit.Status,
        audit.OccurredAt);
}
