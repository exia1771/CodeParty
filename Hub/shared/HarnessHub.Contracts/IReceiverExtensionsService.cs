using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts;

/// <summary>Authenticated receiver control channel; not a model tool.</summary>
public interface IReceiverExtensionsService
{
    Task<ReceiverExtensionsView> SyncAsync(ReceiverExtensionsSync command, CancellationToken cancellationToken = default);
    Task<SharedSkillDetailView> GetSharedSkillBundleAsync(Guid skillId, int version, Guid receiverInstanceId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Unified Skill bundle download is unavailable.");
}

/// <summary>Authenticated receiver channel for pending local Skill add requests; not a model tool.</summary>
public interface IReceiverSkillRequestService
{
    Task<ReceiverSkillRequestsView> GetPendingAsync(Guid receiverInstanceId, CancellationToken cancellationToken = default);
    Task<ReceiverSkillRequestView> ReportAsync(ReceiverSkillRequestReport report, CancellationToken cancellationToken = default);
}
