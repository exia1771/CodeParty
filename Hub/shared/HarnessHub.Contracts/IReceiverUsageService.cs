using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts;

/// <summary>Connector-authenticated storage for completed native turn usage.</summary>
public interface IReceiverUsageService
{
    Task<ReceiverUsageSyncResult> SyncAsync(ReceiverUsageSync command, CancellationToken cancellationToken = default);
}
