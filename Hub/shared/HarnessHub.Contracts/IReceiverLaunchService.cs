using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts;

public interface IReceiverLaunchService
{
    Task<IReadOnlyList<ReceiverLaunchIntent>> PendingAsync(CancellationToken cancellationToken = default);
    Task<ReceiverLaunchClaimResult> ClaimAsync(ReceiverLaunchClaim command, CancellationToken cancellationToken = default);
    Task ReportStateAsync(ReceiverLaunchStateReport report, CancellationToken cancellationToken = default);
}
