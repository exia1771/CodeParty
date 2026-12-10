using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts;

public interface IReceiverMemoryService
{
    Task<ReceiverMemoryResult> ListAsync(Guid projectId, ReceiverMemoryQuery query, CancellationToken cancellationToken = default);
    Task<ReceiverMemoryResult> ReadAsync(Guid projectId, ReceiverMemoryQuery query, CancellationToken cancellationToken = default);
    Task<ReceiverMemorySyncResult> SyncAsync(Guid projectId, ReceiverMemorySync command, CancellationToken cancellationToken = default);
}
