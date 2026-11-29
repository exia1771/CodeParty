using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.KeyVault;

namespace HarnessHub.Contracts;

/// <summary>Friend/Connector-scoped Key Vault metadata and entry submission contract (never returns raw secrets).</summary>
public interface IKeyVaultService
{
    Task<KeyVaultFriendCatalogView> ListVisibleEntriesAsync(Guid? projectId = null, Guid? branchId = null, CancellationToken cancellationToken = default);
    Task<KeyVaultFriendCatalogView> ListVisibleEntriesAsync(
        Guid? projectId,
        Guid? branchId,
        string? category,
        string? siteDomain,
        string? siteOrigin,
        CancellationToken cancellationToken = default) =>
        ListVisibleEntriesAsync(projectId, branchId, cancellationToken);
    Task<KeyVaultEntryView> GetVisibleEntryAsync(Guid entryId, Guid? projectId = null, Guid? branchId = null, CancellationToken cancellationToken = default);
    Task<CommandResult<KeyVaultEntryView>> CreateFriendEntryAsync(CreateKeyVaultEntryCommand command, CommandOptions options, CancellationToken cancellationToken = default);
    Task<CommandResult<KeyVaultEntryView>> UpdateFriendEntryMetadataAsync(Guid entryId, UpdateKeyVaultEntryMetadataCommand command, CommandOptions options, CancellationToken cancellationToken = default);
    Task<CommandResult<KeyVaultEntryView>> RevokeOwnPendingEntryAsync(Guid entryId, RevokeKeyVaultEntryCommand command, CommandOptions options, CancellationToken cancellationToken = default);
}
