using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts;

public interface IReceiverResourceService
{
    Task<ReceiverResourceResult> BrowseAsync(Guid projectId, ReceiverResourceQuery query, CancellationToken cancellationToken = default);
    Task<ReceiverResourceSyncResult> SyncAsync(Guid projectId, ReceiverResourceSync command, CancellationToken cancellationToken = default);
}
