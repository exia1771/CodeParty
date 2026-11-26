using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts;

public interface IReceiverCostService
{
    Task<ReceiverCostSyncResult> SyncAsync(ReceiverCostSync command, CancellationToken cancellationToken = default);
}
