using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts;

/// <summary>
/// Connector-authenticated quota sync (docs/contracts/receiver-quotas.md §3), served at POST /api/v1/receiver-quotas/sync
/// behind meta.entries.receiver_quotas.
/// </summary>
public interface IReceiverQuotaService
{
    Task<ReceiverQuotaSyncResult> SyncAsync(ReceiverQuotaSync command, CancellationToken cancellationToken = default);
}
