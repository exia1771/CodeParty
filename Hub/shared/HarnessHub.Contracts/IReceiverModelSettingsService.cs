using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts;

/// <summary>Authenticated receiver control channel; never a model/MCP tool.</summary>
public interface IReceiverModelSettingsService
{
    Task<ReceiverModelSettingsView> SyncAsync(ReceiverModelSettingsSync command, CancellationToken cancellationToken = default);
}
