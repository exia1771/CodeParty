using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts;

/// <summary>
/// Desktop-only Memory switch control. List/read of note directories or bodies is
/// retired; the Receiver keeps notes and isolation locally.
/// </summary>
public interface IReceiverMemoryService
{
    Task<ReceiverMemorySettingsView> GetSettingsAsync(Guid connectorId, Guid receiverInstanceId,
        CancellationToken cancellationToken = default);

    Task<ReceiverMemorySettingsView> UpdateSettingsAsync(Guid connectorId, Guid receiverInstanceId,
        ReceiverMemorySettingsUpdate update, CancellationToken cancellationToken = default);

    /// <summary>Connector-authenticated poll; never exposed on the desktop channel.</summary>
    Task<ReceiverMemorySettingsSyncResult> SyncSettingsAsync(ReceiverMemorySettingsSync command,
        CancellationToken cancellationToken = default);
}
