using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts;

/// <summary>Authenticated receiver control channel; never a model/MCP tool.</summary>
public interface IReceiverModelSettingsService
{
    Task<ReceiverModelSettingsIntentView> ReadIntentAsync(Guid receiverInstanceId, bool supportsBranchOverrides,
        bool supportsServiceTiers, CancellationToken cancellationToken = default);
    Task<ReceiverModelSettingsView> SyncAsync(ReceiverModelSettingsSync command, CancellationToken cancellationToken = default);
}
