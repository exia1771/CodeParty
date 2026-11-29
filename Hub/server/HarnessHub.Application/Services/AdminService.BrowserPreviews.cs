using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public Task<IReadOnlyList<BrowserPreviewView>> ListBrowserPreviewsAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken = default) =>
        browserPreviews.ListAsync(projectId, branchId, cancellationToken);

    public Task<BrowserPreviewFrameView?> ReadBrowserPreviewAsync(Guid projectId, Guid branchId, Guid previewId, long afterSequence, CancellationToken cancellationToken = default) =>
        browserPreviews.ReadAsync(projectId, branchId, previewId, afterSequence, cancellationToken);

    public Task<BrowserPreviewStreamState?> UpdateBrowserPreviewStreamSettingsAsync(Guid projectId, Guid branchId, Guid previewId, BrowserPreviewStreamSettingsRequest settings, CancellationToken cancellationToken = default) =>
        browserPreviews.UpdateStreamSettingsAsync(projectId, branchId, previewId, settings, cancellationToken);
}
