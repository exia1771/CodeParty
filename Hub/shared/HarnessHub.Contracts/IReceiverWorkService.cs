using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts;

/// <summary>receivers.work sync (docs/contracts/receiver-work.md); HTTP only, never MCP.</summary>
public interface IReceiverWorkService
{
    Task<ReceiverWorkSyncResult> SyncAsync(Guid projectId, ReceiverWorkSyncCommand command, CancellationToken cancellationToken = default);
}
