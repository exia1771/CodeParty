using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts;

public interface IBrowserPreviewService
{
    Task<BrowserPreviewReportResult> ReportAsync(Guid projectId, BrowserPreviewReport report, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<BrowserPreviewView>> ListAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken = default);
    Task<BrowserPreviewFrameView?> ReadAsync(Guid projectId, Guid branchId, Guid previewId, long afterSequence, CancellationToken cancellationToken = default);
    Task<BrowserPreviewStreamState?> UpdateStreamSettingsAsync(Guid projectId, Guid branchId, Guid previewId, BrowserPreviewStreamSettingsRequest settings, CancellationToken cancellationToken = default);
    Task<BrowserSiteAuthorizationSetView> GetBrowserSitesForReceiverAsync(Guid projectId, Guid membershipId, Guid receiverInstanceId, Guid? branchId = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Browser site authorizations are unavailable.");
}
