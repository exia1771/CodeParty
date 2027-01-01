using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.KeyVault;
using HarnessHub.Contracts.Queries;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public Task<KeyVaultCatalogView> GetKeyVaultCatalogAsync(CancellationToken cancellationToken = default)
        => keyVault.GetCatalogAsync(cancellationToken);

    public Task<IReadOnlyList<KeyVaultUsernameView>> GetKeyVaultUsernamesAsync(string category, CancellationToken cancellationToken = default)
        => keyVault.GetAdminUsernamesAsync(category, cancellationToken);

    public Task<KeyVaultEntryView> GetKeyVaultEntryAsync(Guid entryId, CancellationToken cancellationToken = default)
        => keyVault.GetAdminEntryAsync(entryId, cancellationToken);

    public Task<CommandResult<KeyVaultEntryView>> CreateKeyVaultEntryAsync(CreateKeyVaultEntryCommand command,
        CommandOptions options, CancellationToken cancellationToken = default)
        => keyVault.CreateAdminEntryAsync(command, options, cancellationToken);

    public Task<CommandResult<KeyVaultEntryView>> UpdateKeyVaultEntryAsync(Guid entryId,
        UpdateKeyVaultEntryCommand command, CommandOptions options, CancellationToken cancellationToken = default)
        => keyVault.UpdateAdminEntryAsync(entryId, command, options, cancellationToken);

    public Task<CommandResult<KeyVaultEntryView>> ApproveKeyVaultEntryAsync(Guid entryId,
        ApproveKeyVaultEntryCommand command, CommandOptions options, CancellationToken cancellationToken = default)
        => keyVault.ApproveEntryAsync(entryId, command, options, cancellationToken);

    public Task<CommandResult<KeyVaultEntryView>> RotateKeyVaultEntryAsync(Guid entryId,
        RotateKeyVaultEntryCommand command, CommandOptions options, CancellationToken cancellationToken = default)
        => keyVault.RotateEntryAsync(entryId, command, options, cancellationToken);

    public Task<CommandResult<KeyVaultEntryView>> RevokeKeyVaultEntryAsync(Guid entryId,
        RevokeKeyVaultEntryCommand command, CommandOptions options, CancellationToken cancellationToken = default)
        => keyVault.RevokeAdminEntryAsync(entryId, command, options, cancellationToken);

    public Task<CommandResult<OkResult>> DeleteKeyVaultEntryAsync(Guid entryId,
        DeleteKeyVaultEntryCommand command, CommandOptions options, CancellationToken cancellationToken = default)
        => keyVault.DeleteAdminEntryAsync(entryId, command, options, cancellationToken);

    public Task<CommandResult<KeyVaultEntryView>> SaveKeyVaultGrantAsync(Guid entryId,
        SaveKeyVaultGrantCommand command, CommandOptions options, CancellationToken cancellationToken = default)
        => keyVault.SaveGrantAsync(entryId, command, options, cancellationToken);

    public Task<CommandResult<KeyVaultEntryView>> RevokeKeyVaultGrantAsync(Guid entryId, Guid grantId,
        RevokeKeyVaultGrantCommand command, CommandOptions options, CancellationToken cancellationToken = default)
        => keyVault.RevokeGrantAsync(entryId, grantId, command, options, cancellationToken);

    public Task<CommandResult<KeyVaultUsageRecordView>> RevokeKeyVaultLeaseAsync(Guid usageId,
        RevokeKeyVaultLeaseCommand command, CommandOptions options, CancellationToken cancellationToken = default)
        => keyVault.RevokeLeaseAsync(usageId, command, options, cancellationToken);

    public Task<PageResult<KeyVaultUsageRecordView>> GetKeyVaultUsageHistoryAsync(KeyVaultAuditQuery query,
        CancellationToken cancellationToken = default)
        => keyVault.GetUsageHistoryAsync(query, cancellationToken);

    public Task<PageResult<KeyVaultAccessLogView>> GetKeyVaultAuditLogsAsync(KeyVaultAuditQuery query,
        CancellationToken cancellationToken = default)
        => keyVault.GetAuditLogsAsync(query, cancellationToken);
}
