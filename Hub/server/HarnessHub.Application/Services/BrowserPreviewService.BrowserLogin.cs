using System.Text.Json;
using HarnessHub.Application.KeyVault;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;

namespace HarnessHub.Application.Services;

public sealed record BrowserPreviewLoginPrepared
{
    public required Guid UsageId { get; init; }
    public required Guid PreviewId { get; init; }
    public bool Ready { get; init; }
    public long PageGeneration { get; init; }
    public int ControlRevision { get; init; }
    public string? Controller { get; init; }
    public string? DocumentOrigin { get; init; }
    public string? FormOrigin { get; init; }
    public bool HasPasswordField { get; init; }
    public bool HasCrossOriginIframe { get; init; }
    public string? Reason { get; init; }
}

public sealed record BrowserPreviewLoginResult
{
    public required Guid UsageId { get; init; }
    public required Guid PreviewId { get; init; }
    public required string Status { get; init; }
    public string? OutcomeCode { get; init; }
    public string? ActualOrigin { get; init; }
}

public sealed record BrowserLoginPrepareAttempt
{
    public bool Enqueued { get; init; }
    public string? FailureCode { get; init; }
    public Guid? StreamId { get; init; }
    public int ControlRevision { get; init; }
    public BrowserPreviewLoginPrepared? Response { get; init; }
}

public sealed partial class BrowserPreviewService
{
    private sealed class PendingPrepareEntry(
        Guid previewId,
        Guid streamId,
        TaskCompletionSource<BrowserPreviewLoginPrepared> waiter)
    {
        public Guid PreviewId { get; } = previewId;
        public Guid StreamId { get; } = streamId;
        public TaskCompletionSource<BrowserPreviewLoginPrepared> Waiter { get; } = waiter;
    }

    private sealed class PendingResultEntry(
        Guid previewId,
        Guid streamId,
        TaskCompletionSource<BrowserPreviewLoginResult> waiter)
    {
        public Guid PreviewId { get; } = previewId;
        public Guid StreamId { get; } = streamId;
        public TaskCompletionSource<BrowserPreviewLoginResult> Waiter { get; } = waiter;
    }

    private readonly Dictionary<Guid, PendingPrepareEntry> pendingLoginPrepares = [];
    private readonly Dictionary<Guid, PendingResultEntry> pendingLoginResults = [];

    internal bool TryValidatePreviewForBrowserLogin(
        Guid projectId,
        Guid branchId,
        Guid previewId,
        Guid membershipId,
        Guid connectorId,
        Guid tokenId,
        Guid receiverInstanceId,
        long generation,
        string siteOrigin,
        Guid? expectedStreamId,
        int? expectedControlRevision,
        out string? failureCode,
        out Guid streamId,
        out int controlRevision)
    {
        lock (gate)
        {
            return TryValidatePreviewForBrowserLoginLocked(
                projectId,
                branchId,
                previewId,
                membershipId,
                connectorId,
                tokenId,
                receiverInstanceId,
                generation,
                siteOrigin,
                expectedStreamId,
                expectedControlRevision,
                out failureCode,
                out streamId,
                out controlRevision,
                out _);
        }
    }

    internal async Task<BrowserLoginPrepareAttempt> PrepareBrowserLoginAsync(
        Guid usageId,
        Guid projectId,
        Guid branchId,
        Guid previewId,
        Guid membershipId,
        Guid connectorId,
        Guid tokenId,
        Guid receiverInstanceId,
        long generation,
        string siteOrigin,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        BrowserPreviewPublisherSession? publisher;
        Guid streamId;
        int controlRevision;
        TaskCompletionSource<BrowserPreviewLoginPrepared> waiter;
        var now = clock.UtcNow;

        lock (gate)
        {
            if (!TryValidatePreviewForBrowserLoginLocked(
                    projectId,
                    branchId,
                    previewId,
                    membershipId,
                    connectorId,
                    tokenId,
                    receiverInstanceId,
                    generation,
                    siteOrigin,
                    expectedStreamId: null,
                    expectedControlRevision: null,
                    out var failureCode,
                    out streamId,
                    out controlRevision,
                    out publisher))
            {
                return new BrowserLoginPrepareAttempt { FailureCode = failureCode };
            }

            waiter = new TaskCompletionSource<BrowserPreviewLoginPrepared>(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingLoginPrepares[usageId] = new PendingPrepareEntry(previewId, streamId, waiter);

            var payload = JsonSerializer.Serialize(new
            {
                type = "browser_login_prepare",
                usage_id = usageId,
                preview_id = previewId,
                site_origin = siteOrigin,
                control_revision = controlRevision,
                expires_at = expiresAt
            }, HarnessJson.Options);

            if (!publisher!.OutboundControls.Writer.TryWrite(payload))
            {
                pendingLoginPrepares.Remove(usageId);
                return new BrowserLoginPrepareAttempt { FailureCode = "throttled" };
            }
        }

        try
        {
            var remaining = expiresAt - now;
            var timeout = remaining > TimeSpan.FromSeconds(15)
                ? TimeSpan.FromSeconds(15)
                : (remaining < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : remaining);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, publisher.ReplacedToken);
            linkedCts.CancelAfter(timeout);

            var response = await waiter.Task.WaitAsync(linkedCts.Token);
            return new BrowserLoginPrepareAttempt
            {
                Enqueued = true,
                StreamId = streamId,
                ControlRevision = controlRevision,
                Response = response
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var reason = publisher.ReplacedToken.IsCancellationRequested ? "publisher_disconnected" : "prepare_timeout";
            return new BrowserLoginPrepareAttempt
            {
                Enqueued = true,
                StreamId = streamId,
                ControlRevision = controlRevision,
                FailureCode = reason
            };
        }
        finally
        {
            lock (gate)
            {
                pendingLoginPrepares.Remove(usageId);
            }
        }
    }

    internal async Task<BrowserPreviewLoginResult> SubmitBrowserLoginAsync(
        Guid usageId,
        Guid projectId,
        Guid branchId,
        Guid previewId,
        Guid membershipId,
        Guid connectorId,
        Guid tokenId,
        Guid receiverInstanceId,
        long generation,
        string siteOrigin,
        Guid expectedStreamId,
        int expectedControlRevision,
        long expectedPageGeneration,
        KeyVaultResolvedSecret secret,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        BrowserPreviewPublisherSession? publisher;
        TaskCompletionSource<BrowserPreviewLoginResult> waiter;
        var now = clock.UtcNow;

        lock (gate)
        {
            if (!TryValidatePreviewForBrowserLoginLocked(
                    projectId,
                    branchId,
                    previewId,
                    membershipId,
                    connectorId,
                    tokenId,
                    receiverInstanceId,
                    generation,
                    siteOrigin,
                    expectedStreamId,
                    expectedControlRevision,
                    out var failureCode,
                    out _,
                    out _,
                    out publisher))
            {
                return new BrowserPreviewLoginResult
                {
                    UsageId = usageId,
                    PreviewId = previewId,
                    Status = "failed",
                    OutcomeCode = failureCode
                };
            }

            waiter = new TaskCompletionSource<BrowserPreviewLoginResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingLoginResults[usageId] = new PendingResultEntry(previewId, expectedStreamId, waiter);

            var payload = JsonSerializer.Serialize(new
            {
                type = "login_request",
                usage_id = usageId,
                preview_id = previewId,
                site_origin = siteOrigin,
                document_origin_expected = siteOrigin,
                form_origin_expected = siteOrigin,
                page_generation_expected = expectedPageGeneration,
                control_revision_expected = expectedControlRevision,
                username = new string(secret.Username),
                secret = new string(secret.Password),
                expires_at = expiresAt
            }, HarnessJson.Options);

            if (!publisher!.OutboundControls.Writer.TryWrite(payload))
            {
                pendingLoginResults.Remove(usageId);
                return new BrowserPreviewLoginResult
                {
                    UsageId = usageId,
                    PreviewId = previewId,
                    Status = "failed",
                    OutcomeCode = "throttled"
                };
            }
        }

        try
        {
            var remaining = expiresAt - now;
            var timeout = remaining > TimeSpan.FromSeconds(30)
                ? TimeSpan.FromSeconds(30)
                : (remaining < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : remaining);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, publisher.ReplacedToken);
            linkedCts.CancelAfter(timeout);
            return await waiter.Task.WaitAsync(linkedCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var reason = publisher.ReplacedToken.IsCancellationRequested ? "publisher_disconnected" : "login_timeout";
            return new BrowserPreviewLoginResult
            {
                UsageId = usageId,
                PreviewId = previewId,
                Status = "failed",
                OutcomeCode = reason
            };
        }
        finally
        {
            lock (gate)
            {
                pendingLoginResults.Remove(usageId);
            }
        }
    }

    public bool AcceptPublisherBrowserLoginPrepared(BrowserPreviewPublisherSession publisher, BrowserPreviewLoginPrepared receipt)
    {
        if (receipt is null || receipt.UsageId == Guid.Empty || receipt.PreviewId != publisher.PreviewId)
            return false;

        var safeReason = SanitizeControlCode(receipt.Reason);
        var sanitized = receipt with { Reason = safeReason };
        lock (gate)
        {
            if (pendingLoginPrepares.TryGetValue(receipt.UsageId, out var pending) &&
                pending.PreviewId == publisher.PreviewId &&
                pending.StreamId == publisher.StreamId)
            {
                pending.Waiter.TrySetResult(sanitized);
            }
        }
        return true;
    }

    public bool AcceptPublisherBrowserLoginResult(BrowserPreviewPublisherSession publisher, BrowserPreviewLoginResult receipt)
    {
        if (receipt is null || receipt.UsageId == Guid.Empty || receipt.PreviewId != publisher.PreviewId ||
            string.IsNullOrWhiteSpace(receipt.Status))
            return false;

        var safeStatus = SanitizeControlCode(receipt.Status) ?? "failed";
        var safeOutcome = SanitizeControlCode(receipt.OutcomeCode);
        var sanitized = receipt with { Status = safeStatus, OutcomeCode = safeOutcome };
        lock (gate)
        {
            if (pendingLoginResults.TryGetValue(receipt.UsageId, out var pending) &&
                pending.PreviewId == publisher.PreviewId &&
                pending.StreamId == publisher.StreamId)
            {
                pending.Waiter.TrySetResult(sanitized);
            }
        }
        return true;
    }

    private bool TryValidatePreviewForBrowserLoginLocked(
        Guid projectId,
        Guid branchId,
        Guid previewId,
        Guid membershipId,
        Guid connectorId,
        Guid tokenId,
        Guid receiverInstanceId,
        long generation,
        string siteOrigin,
        Guid? expectedStreamId,
        int? expectedControlRevision,
        out string? failureCode,
        out Guid streamId,
        out int controlRevision,
        out BrowserPreviewPublisherSession? publisher)
    {
        failureCode = null;
        streamId = Guid.Empty;
        controlRevision = 0;
        publisher = null;

        if (!frames.TryGetValue(previewId, out var slot) || slot.Closed ||
            slot.ProjectId != projectId ||
            slot.View.BranchId != branchId ||
            slot.View.MembershipId != membershipId ||
            slot.ConnectorId != connectorId ||
            slot.AccessTokenId != tokenId ||
            slot.ReceiverInstanceId != receiverInstanceId ||
            slot.Generation != generation)
        {
            failureCode = "preview_not_active";
            return false;
        }

        if (slot.View.Kind != "browser")
        {
            failureCode = "preview_kind_unsupported";
            return false;
        }

        if (string.IsNullOrEmpty(slot.View.SiteOrigin) ||
            !string.Equals(slot.View.SiteOrigin, siteOrigin, StringComparison.Ordinal))
        {
            failureCode = "site_origin_mismatch";
            return false;
        }

        if (slot.Publisher is null || slot.ActiveStreamId is not { } activeStreamId)
        {
            failureCode = "publisher_disconnected";
            return false;
        }

        if (expectedStreamId is { } expectedStream && activeStreamId != expectedStream)
        {
            failureCode = "publisher_replaced";
            return false;
        }

        if (slot.ControlController != BrowserPreviewControllers.Agent ||
            slot.AppliedControlController != BrowserPreviewControllers.Agent)
        {
            failureCode = "control_takeover_active";
            return false;
        }
        if (slot.SupportsTabs && (!slot.TabsReady || slot.AppliedControlRevision != slot.ControlRevision))
        {
            failureCode = "tab_changed";
            return false;
        }

        if (expectedControlRevision is { } expectedRev && slot.ControlRevision != expectedRev)
        {
            failureCode = "stale_control_revision";
            return false;
        }

        publisher = slot.Publisher;
        streamId = activeStreamId;
        controlRevision = slot.ControlRevision;
        return true;
    }

    private void CancelPendingBrowserLoginsLocked(Guid previewId, string reasonCode)
    {
        foreach (var (usageId, entry) in pendingLoginPrepares.Where(kv => kv.Value.PreviewId == previewId).ToArray())
        {
            pendingLoginPrepares.Remove(usageId);
            entry.Waiter.TrySetResult(new BrowserPreviewLoginPrepared
            {
                UsageId = usageId,
                PreviewId = previewId,
                Ready = false,
                Reason = reasonCode
            });
        }

        foreach (var (usageId, entry) in pendingLoginResults.Where(kv => kv.Value.PreviewId == previewId).ToArray())
        {
            pendingLoginResults.Remove(usageId);
            entry.Waiter.TrySetResult(new BrowserPreviewLoginResult
            {
                UsageId = usageId,
                PreviewId = previewId,
                Status = "failed",
                OutcomeCode = reasonCode
            });
        }
    }
}
