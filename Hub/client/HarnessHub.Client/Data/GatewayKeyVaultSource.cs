using HarnessHub.Client.ViewModels.KeyVault;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.KeyVault;
using HarnessHub.Contracts.Queries;

namespace HarnessHub.Client.Data;

/// <summary>Maps the shared Key Vault contract into the settings view seam; passwords, tokens and API keys remain write-only.</summary>
internal sealed class GatewayKeyVaultSource(ServiceGateway gateway, Func<Task<Guid?>> resolveTeam) : IKeyVaultSource
{
    public object ScopeIdentity => gateway;
    public long Generation => gateway.Generation;
    public bool SupportsUsernames => gateway.SupportsKeyVaultUsernames;
    public bool IsSupported => gateway.SupportsKeyVault;

    public async Task<KeyVaultSnapshot> GetAsync(CancellationToken cancellationToken)
    {
        var generation = gateway.Generation;
        var catalogTask = gateway.AdminAsync(admin => admin.GetKeyVaultCatalogAsync(cancellationToken));
        var usageTask = gateway.AdminAsync(admin => admin.GetKeyVaultUsageHistoryAsync(new KeyVaultAuditQuery(), cancellationToken));
        var auditTask = gateway.AdminAsync(admin => admin.GetKeyVaultAuditLogsAsync(new KeyVaultAuditQuery(), cancellationToken));
        await Task.WhenAll(catalogTask, usageTask, auditTask);

        var catalog = await catalogTask;
        var usernames = await KeyVaultGatewayMapper.LoadUsernamesAsync(gateway, generation, catalog.Entries,
            KeyVaultEntryCategories.General, cancellationToken);
        var usage = await usageTask;
        var audit = await auditTask;
        IReadOnlyList<KeyVaultFriendItem> friends;
        try
        {
            friends = await KeyVaultGatewayMapper.LoadFriendsAsync(gateway, resolveTeam, cancellationToken);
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
            visibleEntries.Select(entry => MapEntry(entry, usernames.GetValueOrDefault(entry.EntryId))).ToArray(),
            catalog.ActiveSessions.Select(KeyVaultGatewayMapper.MapUsage).ToArray(),
            usage.Items.Select(KeyVaultGatewayMapper.MapUsage).ToArray(),
            audit.Items.Select(KeyVaultGatewayMapper.MapAudit).ToArray(),
            usage.NextCursor,
            audit.NextCursor);
    }

    public async Task<KeyVaultHistoryPage<KeyVaultUsageItem>> GetUsageAsync(string? cursor, CancellationToken cancellationToken)
    {
        var page = await gateway.AdminAsync(admin => admin.GetKeyVaultUsageHistoryAsync(new KeyVaultAuditQuery
        {
            Cursor = cursor
        }, cancellationToken));
        return new KeyVaultHistoryPage<KeyVaultUsageItem>(page.Items.Select(KeyVaultGatewayMapper.MapUsage).ToArray(), page.NextCursor);
    }

    public async Task<KeyVaultHistoryPage<KeyVaultAuditItem>> GetAuditAsync(string? cursor, CancellationToken cancellationToken)
    {
        var page = await gateway.AdminAsync(admin => admin.GetKeyVaultAuditLogsAsync(new KeyVaultAuditQuery
        {
            Cursor = cursor
        }, cancellationToken));
        return new KeyVaultHistoryPage<KeyVaultAuditItem>(page.Items.Select(KeyVaultGatewayMapper.MapAudit).ToArray(), page.NextCursor);
    }

    public async Task SaveEntryAsync(KeyVaultEntryDraft draft, Guid? entryId, int expectedVersion, CancellationToken cancellationToken)
    {
        var credentials = BuildCredentials(draft);
        var options = KeyVaultGatewayMapper.Options("entry-save");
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
        }, KeyVaultGatewayMapper.Options("entry-approve"), cancellationToken));

    public async Task RevokeEntryAsync(Guid entryId, int expectedVersion, string? reason, CancellationToken cancellationToken) =>
        await gateway.AdminAsync(admin => admin.RevokeKeyVaultEntryAsync(entryId, new RevokeKeyVaultEntryCommand
        {
            ExpectedVersion = expectedVersion,
            Reason = reason
        }, KeyVaultGatewayMapper.Options("entry-revoke"), cancellationToken));

    public async Task RotateEntryAsync(Guid entryId, int expectedVersion, int expectedSecretVersion, KeyVaultEntryDraft draft, CancellationToken cancellationToken) =>
        await gateway.AdminAsync(admin => admin.RotateKeyVaultEntryAsync(entryId, new RotateKeyVaultEntryCommand
        {
            ExpectedVersion = expectedVersion,
            ExpectedSecretVersion = expectedSecretVersion,
            Credentials = BuildCredentials(draft) ?? throw new InvalidOperationException("Rotation requires a new secret."),
            Note = draft.Description
        }, KeyVaultGatewayMapper.Options("entry-rotate"), cancellationToken));

    public async Task SaveGrantAsync(Guid entryId, Guid? grantId, int expectedVersion, KeyVaultGrantDraft draft, CancellationToken cancellationToken) =>
        await gateway.AdminAsync(admin => admin.SaveKeyVaultGrantAsync(
            entryId,
            KeyVaultGatewayMapper.CreateSaveGrantCommand(grantId, expectedVersion, draft, gateway.SupportsKeyVaultDeviceBindings),
            KeyVaultGatewayMapper.Options("grant-save"),
            cancellationToken));

    public async Task RevokeGrantAsync(Guid entryId, Guid grantId, int expectedVersion, CancellationToken cancellationToken) =>
        await gateway.AdminAsync(admin => admin.RevokeKeyVaultGrantAsync(entryId, grantId, new RevokeKeyVaultGrantCommand
        {
            ExpectedVersion = expectedVersion,
            Reason = "user_revoked"
        }, KeyVaultGatewayMapper.Options("grant-revoke"), cancellationToken));

    public async Task RevokeLeaseAsync(Guid usageId, CancellationToken cancellationToken) =>
        await gateway.AdminAsync(admin => admin.RevokeKeyVaultLeaseAsync(usageId, new RevokeKeyVaultLeaseCommand
        {
            Reason = "user_stopped"
        }, KeyVaultGatewayMapper.Options("lease-revoke"), cancellationToken));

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

    private static KeyVaultEntryItem MapEntry(KeyVaultEntryView entry, string? username) => new(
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
        entry.Grants.Select(KeyVaultGatewayMapper.MapGrant).ToArray(),
        entry.UpdatedAt,
        entry.RotatedAt,
        entry.RevokedAt,
        entry.UsernameHint) { Username = username };
}
