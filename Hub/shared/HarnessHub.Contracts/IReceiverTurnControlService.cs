using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts;

public interface IReceiverTurnControlService
{
    Task<ReceiverTurnControlSyncResult> SyncAsync(Guid projectId, ReceiverTurnControlSyncCommand command, CancellationToken cancellationToken = default);
}
