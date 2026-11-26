using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts;

public interface IReceiverEndpointService
{
    Task<ReceiverEndpointSyncResult> SyncAsync(ReceiverEndpointSync command, CancellationToken cancellationToken = default);

    Task<ReceiverDirectoryView> BrowseAsync(Guid connectorId, ReceiverDirectoryQuery query, CancellationToken cancellationToken = default);

    Task<ReceiverDirectoryVerifyView> VerifyAsync(Guid connectorId, ReceiverDirectoryVerifyQuery query, CancellationToken cancellationToken = default);
}
