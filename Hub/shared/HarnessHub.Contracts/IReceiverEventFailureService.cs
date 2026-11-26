using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts;

public interface IReceiverEventFailureService
{
    Task<ReceiverEventFailureView> ReportAsync(Guid projectId, ReportReceiverEventFailureCommand command, CancellationToken cancellationToken = default);
}
