using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts;

/// <summary>Connector-authenticated storage for completed native turn usage.</summary>
public interface IReceiverUsageService
{
    Task<ReceiverRequestUsageSyncResult> SyncRequestsAsync(ReceiverRequestUsageSync command, CancellationToken cancellationToken = default);
    Task<ReceiverUsageSyncResult> SyncAsync(ReceiverUsageSync command, CancellationToken cancellationToken = default);
}
