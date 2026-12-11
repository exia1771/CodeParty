using System.Text.Json;
using System.Threading.Channels;
using System.Buffers.Binary;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Membership;
using HarnessHub.Application.Security;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;

namespace HarnessHub.Application.Services;

public sealed record BrowserPreviewStreamHello
{
    public required string Type { get; init; }
    public int Protocol { get; init; }
    public Guid MembershipId { get; init; }
    public Guid ReceiverInstanceId { get; init; }
    public long Generation { get; init; }
    public Guid? WorkspaceRequestId { get; init; }
    public Guid? BranchId { get; init; }
    public Guid PreviewId { get; init; }
    public IReadOnlyList<string>? Capabilities { get; init; }
    public int? MaxFrameBytes { get; init; }
    public uint LastFrameSeq { get; init; }
    public BrowserPreviewStreamActual? Actual { get; init; }
}

public enum BrowserPreviewFrameAcceptStatus
{
    Accepted,
    IgnoredOutOfOrder,
    InvalidFormat,
    InvalidImage,
    StaleSession
}

public sealed class BrowserPreviewPublisherSession : IDisposable
{
    internal const int DefaultInputChannelCapacity = 64;
    private int pendingInputs;

    internal BrowserPreviewPublisherSession(
        Guid streamId,
        Guid projectId,
        Guid previewId,
        Guid membershipId,
        Guid connectorId,
        Guid actorId,
        Guid tokenId,
        Guid receiverInstanceId,
        long generation,
        Guid? workspaceRequestId,
        Guid branchId,
        int maxPayloadBytes,
        ExecutionPrincipal principal,
        string welcomeJson,
        int inputChannelCapacity = DefaultInputChannelCapacity)
    {
        StreamId = streamId;
        ProjectId = projectId;
        PreviewId = previewId;
        MembershipId = membershipId;
        ConnectorId = connectorId;
        ActorId = actorId;
        TokenId = tokenId;
        ReceiverInstanceId = receiverInstanceId;
        Generation = generation;
        WorkspaceRequestId = workspaceRequestId;
        BranchId = branchId;
        MaxPayloadBytes = maxPayloadBytes;
        Principal = principal;
        WelcomeJson = welcomeJson;
        OutboundControls = Channel.CreateBounded<string>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
        OutboundInputs = Channel.CreateBounded<string>(new BoundedChannelOptions(Math.Max(1, inputChannelCapacity))
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
    }

    public Guid StreamId { get; }
    public Guid ProjectId { get; }
    public Guid PreviewId { get; }
    public int MaxPayloadBytes { get; }
    public int MaxBinaryMessageBytes => BrowserPreviewStreamProtocol.HeaderSize + MaxPayloadBytes;
    internal Guid MembershipId { get; }
    internal Guid ConnectorId { get; }
    internal Guid ActorId { get; }
    internal Guid TokenId { get; }
    internal Guid ReceiverInstanceId { get; }
    internal long Generation { get; }
    internal Guid? WorkspaceRequestId { get; }
    internal Guid BranchId { get; }
    internal ExecutionPrincipal Principal { get; }
    public string WelcomeJson { get; }
    public ChannelReader<string> OutboundControlReader => OutboundControls.Reader;
    public ChannelReader<string> OutboundInputReader => OutboundInputs.Reader;
    internal Channel<string> OutboundControls { get; }
    internal Channel<string> OutboundInputs { get; }
    public CancellationToken ReplacedToken => replacedCts.Token;
    private readonly CancellationTokenSource replacedCts = new();

    internal bool TryEnqueueInput(string json)
    {
        if (!OutboundInputs.Writer.TryWrite(json))
            return false;
        Interlocked.Increment(ref pendingInputs);
        return true;
    }

    public void OnInputDequeued()
    {
        if (Interlocked.Decrement(ref pendingInputs) < 0)
            Interlocked.Exchange(ref pendingInputs, 0);
    }

    internal void SignalReplaced()
    {
        try { replacedCts.Cancel(); } catch (ObjectDisposedException) { }
        OutboundControls.Writer.TryComplete();
        OutboundInputs.Writer.TryComplete();
    }

    public void Dispose()
    {
        OutboundControls.Writer.TryComplete();
        OutboundInputs.Writer.TryComplete();
        replacedCts.Dispose();
    }
}

public sealed class BrowserPreviewDesktopSubscription : IDisposable
{
    internal BrowserPreviewDesktopSubscription(
        Guid subscriberId,
        Guid projectId,
        Guid branchId,
        Guid previewId,
        bool supportsInteractive,
        bool supportsTabs = false)
    {
        SubscriberId = subscriberId;
        ProjectId = projectId;
        BranchId = branchId;
        PreviewId = previewId;
        SupportsInteractive = supportsInteractive;
        SupportsTabs = supportsInteractive && supportsTabs;
        Frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        Controls = Channel.CreateBounded<string>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
        InputAcks = Channel.CreateBounded<string>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
    }

    public Guid SubscriberId { get; }
    public Guid ProjectId { get; }
    public Guid BranchId { get; }
    public Guid PreviewId { get; }
    public bool SupportsInteractive { get; }
    public bool SupportsTabs { get; }
    public bool IsPaused { get; internal set; }
    public ChannelReader<byte[]> FrameReader => Frames.Reader;
    public ChannelReader<string> ControlReader => Controls.Reader;
    public ChannelReader<string> InputAckReader => InputAcks.Reader;
    internal Channel<byte[]> Frames { get; }
    internal Channel<string> Controls { get; }
    internal Channel<string> InputAcks { get; }

    internal void Complete(string? finalControlJson = null)
    {
        if (finalControlJson is not null) Controls.Writer.TryWrite(finalControlJson);
        Frames.Writer.TryComplete();
        Controls.Writer.TryComplete();
        InputAcks.Writer.TryComplete();
    }

    public void Dispose()
    {
        Frames.Writer.TryComplete();
        Controls.Writer.TryComplete();
        InputAcks.Writer.TryComplete();
    }
}

public sealed partial class BrowserPreviewService
{
    private sealed record PendingTabAction(Guid SubscriberId, uint Epoch);
    public async Task<BrowserPreviewStreamState?> UpdateStreamSettingsAsync(
        Guid projectId,
        Guid branchId,
        Guid previewId,
        BrowserPreviewStreamSettingsRequest settings,
        CancellationToken cancellationToken = default)
    {
        if (!accessor.Current.IsAdmin) throw Fail.Forbidden("Only the desktop user may adjust browser preview stream settings.");
        if (previewId == Guid.Empty || !BrowserPreviewStreamProtocol.TryValidateSettings(settings))
            throw Fail.Validation("Invalid browser preview stream settings.");
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        RequireBranch(session, projectId, branchId);
        var now = clock.UtcNow;
        PreviewSlot? item;
        lock (gate)
        {
            Prune(now);
            frames.TryGetValue(previewId, out item);
        }
        if (item is null || item.Closed || item.ProjectId != projectId || item.View.BranchId != branchId ||
            item.View.Kind != "browser" || !IsCurrent(session, item, now))
            return null;
        return ApplyRequestedSettings(projectId, branchId, previewId, settings);
    }

    public BrowserPreviewStreamState? ApplyRequestedSettings(
        Guid projectId,
        Guid branchId,
        Guid previewId,
        BrowserPreviewStreamSettingsRequest settings)
    {
        if (!BrowserPreviewStreamProtocol.TryValidateSettings(settings))
            throw Fail.Validation("Invalid browser preview stream settings.");
        var now = clock.UtcNow;
        lock (gate)
        {
            if (!frames.TryGetValue(previewId, out var slot) || slot.Closed ||
                slot.ProjectId != projectId || slot.View.BranchId != branchId || slot.View.Kind != "browser")
                return null;
            if (!slot.StreamCapable)
                throw new BusinessException(BusinessErrorCodes.UnsupportedCapability,
                    "This browser preview is using legacy snapshots and does not support live stream settings.");
            if (settings.Quality == BrowserPreviewStreamQuality.Original && !slot.SupportsOriginalQuality)
                throw new BusinessException(BusinessErrorCodes.UnsupportedCapability,
                    "Original lossless quality is not supported by this browser preview receiver.");
            var next = new BrowserPreviewStreamSettings
            {
                Revision = slot.RequestedSettings.Revision + 1,
                Fps = settings.Fps,
                Height = settings.Height,
                Quality = settings.Quality
            };
            slot.RequestedSettings = next;
            _ = SyncPublisherSettingsLocked(slot, now);
            BroadcastStateLocked(slot, now);
            return BuildStreamStateLocked(slot, subscriber: null, now);
        }
    }

    public Task<BrowserPreviewPublisherSession> AttachPublisherAsync(
        Guid projectId,
        ExecutionPrincipal currentPrincipal,
        BrowserPreviewStreamHello hello,
        CancellationToken cancellationToken = default) =>
        AttachPublisherAsync(projectId, currentPrincipal, hello, BrowserPreviewPublisherSession.DefaultInputChannelCapacity, cancellationToken);

    internal async Task<BrowserPreviewPublisherSession> AttachPublisherAsync(
        Guid projectId,
        ExecutionPrincipal currentPrincipal,
        BrowserPreviewStreamHello hello,
        int inputChannelCapacity,
        CancellationToken cancellationToken = default)
    {
        var principal = await authenticator.RevalidateAsync(currentPrincipal, cancellationToken);
        if (principal.Kind != PrincipalKind.Connector || principal.ConnectorId is not { } connectorId ||
            principal.AgentId is not { } actorId || principal.TokenId is not { } tokenId)
            throw Fail.Forbidden("Only the selected receiver may publish a browser preview stream.");
        if (!principal.CanAccess(projectId)) throw Fail.NotFound("Project");
        ValidateHello(hello);

        var branchId = await ValidatePublisherRouteAsync(
            projectId, principal, connectorId, actorId, tokenId,
            hello.MembershipId, hello.ReceiverInstanceId, hello.Generation, hello.WorkspaceRequestId, hello.BranchId,
            cancellationToken);

        var now = clock.UtcNow;
        lock (gate)
        {
            Prune(now);
            if (!frames.TryGetValue(hello.PreviewId, out var slot))
                throw Fail.NotFound("Browser preview");
            if (slot.Closed || slot.View.Kind != "browser" ||
                slot.ProjectId != projectId || slot.ConnectorId != connectorId || slot.AccessTokenId != tokenId ||
                slot.ReceiverInstanceId != hello.ReceiverInstanceId || slot.Generation != hello.Generation ||
                slot.View.BranchId != branchId || slot.View.MembershipId != hello.MembershipId ||
                slot.WorkspaceRequestId != hello.WorkspaceRequestId)
                throw Stale();

            var caps = (hello.Capabilities ?? [])
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .ToHashSet(StringComparer.Ordinal);
            var supportsControl = caps.Contains(BrowserPreviewStreamProtocol.CapabilityControlV1);
            var supportsOriginal = caps.Contains(BrowserPreviewStreamProtocol.CapabilityQualityOriginalV1);
            var supportsLayoutViewport = caps.Contains(BrowserPreviewStreamProtocol.CapabilityLayoutViewportV1);
            var supportsNavigationNotice = supportsControl && caps.Contains(BrowserPreviewStreamProtocol.CapabilityNavigationNoticeV1);
            var supportsTabs = supportsControl && slot.View.SiteOrigin is not null && caps.Contains(BrowserPreviewStreamProtocol.CapabilityTabsV1);
            if (slot.SupportsTabs && !supportsTabs)
                throw Fail.Validation("A tabbed preview cannot reconnect without its negotiated tab capability.");
            var negotiatedMaxFrameBytes = supportsOriginal
                ? (hello.MaxFrameBytes is > 0
                    ? Math.Clamp(hello.MaxFrameBytes.Value, MaxFrameBytes, BrowserPreviewStreamProtocol.MaxLargePayloadBytes)
                    : BrowserPreviewStreamProtocol.MaxLargePayloadBytes)
                : MaxFrameBytes;

            var streamId = Guid.NewGuid();
            var previousPublisher = slot.Publisher;
            slot.StreamCapable = true;
            slot.ControlCapable = supportsControl;
            slot.SupportsOriginalQuality = supportsOriginal;
            slot.SupportsLayoutViewport = supportsLayoutViewport;
            slot.SupportsNavigationNotice = supportsNavigationNotice;
            slot.SupportsTabs = supportsTabs;
            slot.TabsReady = false;
            CancelPendingTabLocked(slot, "publisher_replaced");
            if (supportsTabs) ClearTabFramesLocked(slot);
            slot.NegotiatedMaxFrameBytes = negotiatedMaxFrameBytes;
            slot.ActiveStreamId = streamId;
            slot.LastAliveAt = now;
            if (!supportsOriginal && slot.RequestedSettings.Quality == BrowserPreviewStreamQuality.Original)
            {
                slot.RequestedSettings = slot.RequestedSettings with
                {
                    Revision = slot.RequestedSettings.Revision + 1,
                    Quality = BrowserPreviewStreamQuality.Sharp
                };
            }
            if (slot.ControlController == BrowserPreviewControllers.User)
            {
                slot.ControlRevision++;
                slot.ControlController = BrowserPreviewControllers.Agent;
                slot.AppliedControlController = BrowserPreviewControllers.Agent;
                slot.AppliedControlRevision = slot.ControlRevision;
                slot.ControlOwnerSubscriberId = null;
                slot.ControlReason = "publisher_replaced";
                ResetTakeoverInputTrackingLocked(slot);
            }
            else
            {
                slot.AppliedControlController = slot.ControlController;
                slot.AppliedControlRevision = slot.ControlRevision;
            }
            if (hello.Actual is not null && ValidateActual(hello.Actual, allowViewport: false) && slot.AppliedSettings is null)
                slot.AppliedSettings = hello.Actual;
            // HTTP/List consumers have no page epoch; only an opted-in desktop WS can
            // take control of a tabbed preview, once its current tabs_state arrives.
            slot.View = slot.View with { StreamCapable = true, StreamConnected = true, ControlCapable = supportsControl && !supportsTabs };

            var negotiatedCaps = new List<string>(5)
            {
                BrowserPreviewStreamProtocol.CapabilityFrameStreamV1,
                BrowserPreviewStreamProtocol.CapabilitySettingsV1
            };
            if (supportsControl) negotiatedCaps.Add(BrowserPreviewStreamProtocol.CapabilityControlV1);
            if (supportsOriginal) negotiatedCaps.Add(BrowserPreviewStreamProtocol.CapabilityQualityOriginalV1);
            if (supportsLayoutViewport) negotiatedCaps.Add(BrowserPreviewStreamProtocol.CapabilityLayoutViewportV1);
            if (supportsNavigationNotice) negotiatedCaps.Add(BrowserPreviewStreamProtocol.CapabilityNavigationNoticeV1);
            if (supportsTabs) negotiatedCaps.Add(BrowserPreviewStreamProtocol.CapabilityTabsV1);

            var viewerCount = ActiveViewerCountLocked(slot, now);
            slot.LastNotifiedViewerCount = viewerCount;

            var (effectiveSettings, effectiveSettingsMaxBytes, downgradeReason, effectiveMaxBytes) = ComputeEffectiveSettingsLocked(slot, now);
            slot.DowngradeReason = downgradeReason;
            slot.EffectiveMaxFrameBytes = effectiveMaxBytes;
            slot.OutboundSettingsRevision = Math.Max(slot.OutboundSettingsRevision, effectiveSettings.Revision);
            var welcomeSettings = effectiveSettings with { Revision = slot.OutboundSettingsRevision };
            slot.LastPushedSettings = new EffectiveSettingsSnapshot(
                welcomeSettings.Fps, welcomeSettings.Height, welcomeSettings.Quality, effectiveSettingsMaxBytes);

            var welcomeJson = JsonSerializer.Serialize(new
            {
                type = "welcome",
                stream_id = streamId,
                viewer_count = viewerCount,
                max_frame_bytes = negotiatedMaxFrameBytes,
                capabilities = negotiatedCaps,
                settings = welcomeSettings,
                control = BuildControlStateLocked(slot, subscriberId: null)
            }, HarnessJson.Options);

            var publisher = new BrowserPreviewPublisherSession(
                streamId, projectId, hello.PreviewId, hello.MembershipId, connectorId, actorId, tokenId,
                hello.ReceiverInstanceId, hello.Generation, hello.WorkspaceRequestId, branchId,
                negotiatedMaxFrameBytes, principal, welcomeJson, inputChannelCapacity);
            slot.Publisher = publisher;
            if (downgradeReason is not null && supportsOriginal && effectiveSettingsMaxBytes is { } capBytes)
            {
                publisher.OutboundControls.Writer.TryWrite(SerializeSettingsMessage(welcomeSettings, capBytes));
            }
            previousPublisher?.SignalReplaced();
            BroadcastStateLocked(slot, now);
            return publisher;
        }
    }

    public async Task<bool> RevalidatePublisherAsync(BrowserPreviewPublisherSession publisher, CancellationToken cancellationToken = default)
    {
        try
        {
            var principal = await authenticator.RevalidateAsync(publisher.Principal, cancellationToken);
            if (principal.Kind != PrincipalKind.Connector || principal.ConnectorId != publisher.ConnectorId ||
                principal.AgentId != publisher.ActorId || principal.TokenId != publisher.TokenId ||
                !principal.CanAccess(publisher.ProjectId))
                return false;
            await ValidatePublisherRouteAsync(
                publisher.ProjectId, principal, publisher.ConnectorId, publisher.ActorId, publisher.TokenId,
                publisher.MembershipId, publisher.ReceiverInstanceId, publisher.Generation,
                publisher.WorkspaceRequestId, publisher.BranchId, cancellationToken);
            var now = clock.UtcNow;
            lock (gate)
            {
                if (!frames.TryGetValue(publisher.PreviewId, out var slot) || slot.Closed ||
                    slot.ActiveStreamId != publisher.StreamId)
                    return false;
                slot.LastAliveAt = now;
                var viewerChanged = SyncPublisherViewerCountLocked(slot, now);
                var settingsChanged = SyncPublisherSettingsLocked(slot, now);
                if (viewerChanged || settingsChanged) BroadcastStateLocked(slot, now);
                return true;
            }
        }
        catch (BusinessException)
        {
            return false;
        }
    }

    public BrowserPreviewFrameAcceptStatus AcceptPublisherFrame(BrowserPreviewPublisherSession publisher, ReadOnlySpan<byte> packet)
    {
        if (!BrowserPreviewStreamProtocol.TryParseFrame(packet, publisher.MaxPayloadBytes, out var header, out var payload))
            return BrowserPreviewFrameAcceptStatus.InvalidFormat;
        var mediaType = header.MediaType;
        if (mediaType is null || !ValidateImageBytes(payload, mediaType, header.Width, header.Height, publisher.MaxPayloadBytes))
            return BrowserPreviewFrameAcceptStatus.InvalidImage;

        var now = clock.UtcNow;
        lock (gate)
        {
            if (!frames.TryGetValue(publisher.PreviewId, out var slot) || slot.Closed ||
                slot.ActiveStreamId != publisher.StreamId)
                return BrowserPreviewFrameAcceptStatus.StaleSession;
            if (header.FrameSequence == 0 || header.FrameSequence <= slot.LastAcceptedFrameSeq)
                return BrowserPreviewFrameAcceptStatus.IgnoredOutOfOrder;
            if (slot.SupportsTabs && (!slot.TabsReady || slot.TabsState?.Epoch != header.Reserved))
                return BrowserPreviewFrameAcceptStatus.IgnoredOutOfOrder;
            if (!slot.SupportsTabs && header.Reserved != 0)
                return BrowserPreviewFrameAcceptStatus.InvalidFormat;

            var copy = packet.ToArray();
            var dimensionsChanged = slot.View.Width != header.Width || slot.View.Height != header.Height;
            slot.LastAcceptedFrameSeq = header.FrameSequence;
            slot.ReadSequence++;
            slot.LatestPacket = copy;
            slot.FrameType = mediaType;
            slot.FrameBytes = null;
            slot.LastAliveAt = now;
            if (payload.Length <= MaxFrameBytes)
            {
                RecordBoundedFrameLocked(slot, mediaType, payload.ToArray(), header.Width, header.Height);
            }
            var settingsChanged = SyncPublisherSettingsLocked(slot, now);
            slot.View = slot.View with
            {
                Sequence = slot.ReadSequence,
                Width = header.Width,
                Height = header.Height,
                UpdatedAt = now,
                StreamCapable = true,
                StreamConnected = true,
                ControlCapable = slot.ControlCapable && !slot.SupportsTabs
            };
            BroadcastFrameLocked(slot, copy);
            if (dimensionsChanged || settingsChanged) BroadcastStateLocked(slot, now);
            return BrowserPreviewFrameAcceptStatus.Accepted;
        }
    }

    public bool AcceptPublisherTabsState(BrowserPreviewPublisherSession publisher, BrowserPreviewTabsState state)
    {
        if (!BrowserPreviewStreamProtocol.TryValidateTabsState(state) ||
            !BrowserSitePolicies.TryNormalizeSiteOrigin(state.SiteOrigin, serverOptions.AllowLoopbackBrowserOrigins, out var origin) ||
            !BrowserSitePolicies.TryNormalizeExternalEntry(state.Entry, serverOptions.AllowLoopbackBrowserOrigins, out var entryOrigin) ||
            !string.Equals(origin, entryOrigin, StringComparison.Ordinal)) return false;
        var now = clock.UtcNow;
        lock (gate)
        {
            if (!frames.TryGetValue(publisher.PreviewId, out var slot) || slot.Closed ||
                slot.ActiveStreamId != publisher.StreamId || !slot.SupportsTabs) return false;
            var previous = slot.TabsState;
            if (previous is not null && state.Epoch < previous.Epoch) return true;
            if (previous is not null && state.Epoch == previous.Epoch &&
                (state.ActiveTabId != previous.ActiveTabId || !string.Equals(previous.SiteOrigin, origin, StringComparison.Ordinal) ||
                    !state.Tabs.Select(tab => tab.TabId).SequenceEqual(previous.Tabs.Select(tab => tab.TabId))))
                return false;

            var changedEpoch = previous?.Epoch != state.Epoch || !slot.TabsReady;
            slot.TabsState = state with { SiteOrigin = origin! };
            slot.TabsReady = true;
            slot.LastAliveAt = now;
            slot.View = slot.View with
            {
                Entry = state.Entry, SiteOrigin = origin, UpdatedAt = now,
                Sequence = ++slot.ReadSequence
            };
            if (changedEpoch)
            {
                ClearTabFramesLocked(slot);
                slot.View = slot.View with { Width = 0, Height = 0 };
                CancelPendingBrowserLoginsLocked(slot.View.PreviewId, "tab_changed");
                if (slot.ControlController == BrowserPreviewControllers.User &&
                    (slot.ControlOwnerSubscriberId is not { } ownerId ||
                        !slot.Subscribers.TryGetValue(ownerId, out var owner) || !owner.SupportsTabs))
                {
                    ReleaseControlLocked(slot, "tab_changed");
                }
                else
                {
                    // The same modern owner may continue, but only after Receiver
                    // confirms a new revision. Old queued/acknowledged inputs cannot
                    // consume sequence numbers belonging to the newly selected page.
                    slot.ControlRevision++;
                    slot.ControlReason = "tab_changed";
                    ResetTakeoverInputTrackingLocked(slot);
                    if (!publisher.OutboundControls.Writer.TryWrite(SerializeControlCommand(
                        slot.ControlController, slot.ControlRevision, slot.ControlReason)))
                    {
                        // No successful handoff without native confirmation. A fresh
                        // connection must reset local held inputs and re-announce tabs.
                        publisher.SignalReplaced();
                    }
                }
            }
            BroadcastTabsStateLocked(slot);
            BroadcastStateLocked(slot, now);
            return true;
        }
    }

    public bool AcceptPublisherTabActionAck(BrowserPreviewPublisherSession publisher, BrowserPreviewTabActionAck ack)
    {
        if (ack is null || ack.Type != "tab_action_ack" || ack.Epoch == 0) return false;
        lock (gate)
        {
            if (!frames.TryGetValue(publisher.PreviewId, out var slot) || slot.Closed ||
                slot.ActiveStreamId != publisher.StreamId || !slot.SupportsTabs) return false;
            if (slot.PendingTab is not { } pending || pending.Epoch != ack.Epoch) return true;
            slot.PendingTab = null;
            if (slot.ControlOwnerSubscriberId == pending.SubscriberId &&
                slot.Subscribers.TryGetValue(pending.SubscriberId, out var owner))
                SendTabActionAck(owner, ack.Epoch, ack.Accepted, SanitizeControlCode(ack.Reason));
            return true;
        }
    }

    public bool AcceptPublisherApplied(BrowserPreviewPublisherSession publisher, int revision, BrowserPreviewStreamActual actual)
    {
        if (revision < 0 || actual is null) return false;
        var now = clock.UtcNow;
        lock (gate)
        {
            if (!frames.TryGetValue(publisher.PreviewId, out var slot) || slot.Closed ||
                slot.ActiveStreamId != publisher.StreamId)
                return false;
            if (!ValidateActual(actual, slot.SupportsLayoutViewport)) return false;
            slot.LastAliveAt = now;
            if (revision >= slot.AppliedRevision)
            {
                slot.AppliedRevision = revision;
                slot.AppliedSettings = actual;
                BroadcastStateLocked(slot, now);
            }
            return true;
        }
    }

    public bool AcceptPublisherStats(BrowserPreviewPublisherSession publisher, BrowserPreviewStreamStats stats)
    {
        if (stats is null) return false;
        var now = clock.UtcNow;
        lock (gate)
        {
            if (!frames.TryGetValue(publisher.PreviewId, out var slot) || slot.Closed ||
                slot.ActiveStreamId != publisher.StreamId)
                return false;
            if (!ValidateStats(stats, slot.SupportsLayoutViewport)) return false;
            slot.LastAliveAt = now;
            slot.LatestStats = stats;
            var viewerChanged = SyncPublisherViewerCountLocked(slot, now);
            var settingsChanged = SyncPublisherSettingsLocked(slot, now);
            if (viewerChanged || settingsChanged) BroadcastStateLocked(slot, now);
            var interactiveJson = JsonSerializer.Serialize(new { type = "stats", stats }, HarnessJson.Options);
            string? legacyJson = null;
            foreach (var sub in slot.Subscribers.Values)
            {
                if (sub.SupportsInteractive)
                {
                    sub.Controls.Writer.TryWrite(interactiveJson);
                }
                else
                {
                    legacyJson ??= JsonSerializer.Serialize(new { type = "stats", stats = SanitizeStatsForLegacy(stats) }, HarnessJson.Options);
                    sub.Controls.Writer.TryWrite(legacyJson);
                }
            }
            return true;
        }
    }

    public bool AcceptPublisherNavigationNotice(BrowserPreviewPublisherSession publisher, string? reason)
    {
        if (reason is not ("navigation_blocked" or "popup_blocked")) return false;
        lock (gate)
        {
            if (!frames.TryGetValue(publisher.PreviewId, out var slot) || slot.Closed ||
                slot.ActiveStreamId != publisher.StreamId || !slot.SupportsNavigationNotice)
                return false;
            if (slot.ControlController == BrowserPreviewControllers.User &&
                slot.AppliedControlController == BrowserPreviewControllers.User && slot.AppliedControlRevision == slot.ControlRevision &&
                slot.ControlOwnerSubscriberId is { } ownerId && slot.Subscribers.TryGetValue(ownerId, out var owner))
                owner.Controls.Writer.TryWrite(JsonSerializer.Serialize(new { type = "navigation_notice", reason }, HarnessJson.Options));
            return true;
        }
    }

    public bool AcceptPublisherControlState(
        BrowserPreviewPublisherSession publisher,
        string controller,
        int revision,
        bool applied,
        string? reason)
    {
        if (!BrowserPreviewControllers.IsValid(controller) || revision < 0) return false;
        var safeReason = SanitizeControlCode(reason);
        var now = clock.UtcNow;
        lock (gate)
        {
            if (!frames.TryGetValue(publisher.PreviewId, out var slot) || slot.Closed ||
                slot.ActiveStreamId != publisher.StreamId)
                return false;
            slot.LastAliveAt = now;
            if (revision < slot.AppliedControlRevision || revision > slot.ControlRevision)
                return true;
            if (slot.SupportsTabs && revision != slot.ControlRevision)
                return true;

            if (!applied)
            {
                if (controller == BrowserPreviewControllers.User && slot.ControlController == BrowserPreviewControllers.User)
                {
                    ReleaseControlLocked(slot, safeReason ?? "receiver_rejected");
                }
                else if (controller == BrowserPreviewControllers.Agent)
                {
                    CancelPendingTabLocked(slot, safeReason ?? "receiver_rejected");
                    slot.ControlController = BrowserPreviewControllers.Agent;
                    slot.ControlOwnerSubscriberId = null;
                    slot.AppliedControlController = BrowserPreviewControllers.Agent;
                    slot.AppliedControlRevision = revision;
                    slot.ControlReason = safeReason ?? "receiver_rejected";
                    ResetTakeoverInputTrackingLocked(slot);
                }
            }
            else
            {
                slot.AppliedControlController = controller;
                slot.AppliedControlRevision = revision;
                if (controller == BrowserPreviewControllers.Agent && slot.ControlController == BrowserPreviewControllers.User)
                {
                    CancelPendingTabLocked(slot, safeReason ?? "receiver_released");
                    slot.ControlController = BrowserPreviewControllers.Agent;
                    slot.ControlOwnerSubscriberId = null;
                    slot.ControlReason = safeReason ?? "receiver_released";
                    ResetTakeoverInputTrackingLocked(slot);
                }
            }
            BroadcastStateLocked(slot, now);
            return true;
        }
    }

    public bool AcceptPublisherInputAck(BrowserPreviewPublisherSession publisher, BrowserPreviewInputAck ack)
    {
        if (ack is null || ack.ControlRevision < 0 || ack.InputSeq < 1) return false;
        var safeReason = SanitizeControlCode(ack.Reason);
        var now = clock.UtcNow;
        lock (gate)
        {
            if (!frames.TryGetValue(publisher.PreviewId, out var slot) || slot.Closed ||
                slot.ActiveStreamId != publisher.StreamId)
                return false;
            slot.LastAliveAt = now;
            if (slot.ControlController == BrowserPreviewControllers.User &&
                slot.ControlOwnerSubscriberId is { } ownerId &&
                slot.Subscribers.TryGetValue(ownerId, out var ownerSub) &&
                ownerSub.SupportsInteractive &&
                ack.ControlRevision == slot.ControlRevision &&
                slot.InFlightInputSeq == ack.InputSeq)
            {
                var settled = new BrowserPreviewInputAck
                {
                    ControlRevision = ack.ControlRevision,
                    InputSeq = ack.InputSeq,
                    Accepted = ack.Accepted,
                    Reason = safeReason
                };
                slot.InFlightInputSeq = null;
                slot.LastCompletedInputAck = settled;
                slot.NextExpectedInputSeq = checked(ack.InputSeq + 1);
                ownerSub.InputAcks.Writer.TryWrite(SerializeInputAck(settled.ControlRevision, settled.InputSeq, settled.Accepted, settled.Reason));

                if (!settled.Accepted &&
                    settled.Reason is "sequence_gap" or "input_pending" or "not_in_control" or "stale_revision")
                {
                    ReleaseControlLocked(slot, settled.Reason);
                    BroadcastStateLocked(slot, now);
                }
            }
            return true;
        }
    }

    public void TouchPublisherAlive(BrowserPreviewPublisherSession publisher)
    {
        var now = clock.UtcNow;
        lock (gate)
        {
            if (frames.TryGetValue(publisher.PreviewId, out var slot) && !slot.Closed &&
                slot.ActiveStreamId == publisher.StreamId)
            {
                slot.LastAliveAt = now;
                var viewerChanged = SyncPublisherViewerCountLocked(slot, now);
                var settingsChanged = SyncPublisherSettingsLocked(slot, now);
                if (viewerChanged || settingsChanged) BroadcastStateLocked(slot, now);
            }
        }
    }

    public void DetachPublisher(BrowserPreviewPublisherSession publisher)
    {
        var now = clock.UtcNow;
        lock (gate)
        {
            if (!frames.TryGetValue(publisher.PreviewId, out var slot) ||
                slot.ActiveStreamId != publisher.StreamId)
                return;
            slot.ActiveStreamId = null;
            slot.Publisher = null;
            slot.TabsReady = false;
            CancelPendingTabLocked(slot, "publisher_disconnected");
            slot.LastPushedSettings = null;
            slot.DowngradeReason = null;
            slot.EffectiveMaxFrameBytes = null;
            slot.BoundedFrameWaiter?.TrySetResult(false);
            slot.BoundedFrameWaiter = null;
            if (slot.ControlController == BrowserPreviewControllers.User)
            {
                slot.ControlRevision++;
                slot.ControlController = BrowserPreviewControllers.Agent;
                slot.AppliedControlController = BrowserPreviewControllers.Agent;
                slot.AppliedControlRevision = slot.ControlRevision;
                slot.ControlOwnerSubscriberId = null;
                slot.ControlReason = "publisher_disconnected";
                ResetTakeoverInputTrackingLocked(slot);
            }
            slot.View = slot.View with { StreamConnected = false };
            CancelPendingBrowserLoginsLocked(publisher.PreviewId, "publisher_disconnected");
            if (!slot.Closed) BroadcastStateLocked(slot, now);
        }
    }

    public async Task<BrowserPreviewDesktopSubscription> SubscribeDesktopAsync(
        Guid projectId,
        Guid branchId,
        Guid previewId,
        CancellationToken cancellationToken = default) =>
        await SubscribeDesktopAsync(projectId, branchId, previewId, supportsInteractive: false, cancellationToken);

    public async Task<BrowserPreviewDesktopSubscription> SubscribeDesktopAsync(
        Guid projectId,
        Guid branchId,
        Guid previewId,
        bool supportsInteractive,
        CancellationToken cancellationToken = default) =>
        await SubscribeDesktopAsync(projectId, branchId, previewId, supportsInteractive, supportsTabs: false, cancellationToken);

    public async Task<BrowserPreviewDesktopSubscription> SubscribeDesktopAsync(
        Guid projectId,
        Guid branchId,
        Guid previewId,
        bool supportsInteractive,
        bool supportsTabs,
        CancellationToken cancellationToken = default)
    {
        if (!accessor.Current.IsAdmin) throw Fail.Forbidden("Only the desktop user may subscribe to browser previews.");
        if (previewId == Guid.Empty) throw Fail.Validation("A preview ID is required.");
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        RequireBranch(session, projectId, branchId);
        var now = clock.UtcNow;
        PreviewSlot? slot;
        lock (gate)
        {
            Prune(now);
            frames.TryGetValue(previewId, out slot);
        }
        if (slot is null || slot.Closed || slot.ProjectId != projectId || slot.View.BranchId != branchId ||
            slot.View.Kind != "browser" || !IsCurrent(session, slot, now))
            throw Fail.NotFound("Browser preview");

        lock (gate)
        {
            if (!frames.TryGetValue(previewId, out var current) || current.Closed ||
                current.ProjectId != projectId || current.View.BranchId != branchId || current.View.Kind != "browser")
                throw Fail.NotFound("Browser preview");
            var sub = new BrowserPreviewDesktopSubscription(Guid.NewGuid(), projectId, branchId, previewId, supportsInteractive, supportsTabs);
            current.Subscribers[sub.SubscriberId] = sub;
            var changed = SyncPublisherViewerCountLocked(current, now);
            var settingsChanged = SyncPublisherSettingsLocked(current, now);
            if (sub.SupportsTabs && current.TabsReady && current.TabsState is { } initialTabs)
                sub.Controls.Writer.TryWrite(JsonSerializer.Serialize(initialTabs, HarnessJson.Options));
            sub.Controls.Writer.TryWrite(SerializeStateMessageLocked(current, sub, now));
            var initialPacket = EnsureLatestPacketLocked(current);
            if (initialPacket is not null)
            {
                if (sub.SupportsInteractive || initialPacket.Length <= BrowserPreviewStreamProtocol.MaxBinaryMessageBytes)
                {
                    sub.Frames.Writer.TryWrite(ProjectFrameForSubscriber(current, sub, initialPacket));
                }
                else if (BuildBoundedFallbackPacketLocked(current) is { } boundedInitial)
                {
                    sub.Frames.Writer.TryWrite(ProjectFrameForSubscriber(current, sub, boundedInitial));
                }
            }
            if ((changed || settingsChanged) && current.Subscribers.Count > 1)
            {
                foreach (var other in current.Subscribers.Values)
                {
                    if (other.SubscriberId != sub.SubscriberId)
                        other.Controls.Writer.TryWrite(SerializeStateMessageLocked(current, other, now));
                }
            }
            return sub;
        }
    }

    public void SetSubscriberPaused(BrowserPreviewDesktopSubscription subscription, bool paused)
    {
        var now = clock.UtcNow;
        lock (gate)
        {
            if (!frames.TryGetValue(subscription.PreviewId, out var slot) || slot.Closed ||
                !slot.Subscribers.ContainsKey(subscription.SubscriberId))
                return;
            if (subscription.IsPaused == paused) return;
            subscription.IsPaused = paused;
            var viewerChanged = SyncPublisherViewerCountLocked(slot, now);
            var settingsChanged = SyncPublisherSettingsLocked(slot, now);
            if (viewerChanged || settingsChanged)
            {
                BroadcastStateLocked(slot, now);
            }
            if (!paused)
            {
                var latest = EnsureLatestPacketLocked(slot);
                if (latest is not null &&
                    (subscription.SupportsInteractive || latest.Length <= BrowserPreviewStreamProtocol.MaxBinaryMessageBytes))
                    subscription.Frames.Writer.TryWrite(ProjectFrameForSubscriber(slot, subscription, latest));
            }
        }
    }

    public void NotifySubscriberError(BrowserPreviewDesktopSubscription subscription, string code, string message)
    {
        if (!subscription.SupportsInteractive) return;
        var errorJson = JsonSerializer.Serialize(new
        {
            type = "error",
            code,
            message
        }, HarnessJson.Options);
        subscription.Controls.Writer.TryWrite(errorJson);
    }

    public void RequestControl(BrowserPreviewDesktopSubscription subscription, string action)
    {
        if (!subscription.SupportsInteractive)
        {
            subscription.Controls.Writer.TryWrite(SerializeControlRejected("unsupported_capability", new BrowserPreviewControlState()));
            return;
        }
        if (!BrowserPreviewControlActions.IsValid(action)) return;

        var now = clock.UtcNow;
        lock (gate)
        {
            if (!frames.TryGetValue(subscription.PreviewId, out var slot) || slot.Closed ||
                slot.ProjectId != subscription.ProjectId || slot.View.BranchId != subscription.BranchId ||
                slot.View.Kind != "browser" || !slot.Subscribers.ContainsKey(subscription.SubscriberId))
                return;

            if (!CanControlSlot(slot, subscription))
            {
                subscription.Controls.Writer.TryWrite(SerializeControlRejected("unsupported_capability", BuildControlStateLocked(slot, subscription.SubscriberId)));
                return;
            }
            if (slot.Publisher is null)
            {
                subscription.Controls.Writer.TryWrite(SerializeControlRejected("publisher_disconnected", BuildControlStateLocked(slot, subscription.SubscriberId)));
                return;
            }

            if (action == BrowserPreviewControlActions.Acquire)
            {
                if (slot.ControlController == BrowserPreviewControllers.User)
                {
                    if (slot.ControlOwnerSubscriberId == subscription.SubscriberId)
                    {
                        subscription.Controls.Writer.TryWrite(SerializeStateMessageLocked(slot, subscription, now));
                        return;
                    }
                    subscription.Controls.Writer.TryWrite(SerializeControlRejected("already_controlled", BuildControlStateLocked(slot, subscription.SubscriberId)));
                    return;
                }

                slot.ControlRevision++;
                slot.ControlController = BrowserPreviewControllers.User;
                slot.ControlOwnerSubscriberId = subscription.SubscriberId;
                slot.ControlReason = "user_takeover";
                ResetTakeoverInputTrackingLocked(slot);
                if (!slot.Publisher.OutboundControls.Writer.TryWrite(
                    SerializeControlCommand(slot.ControlController, slot.ControlRevision, slot.ControlReason)))
                {
                    slot.ControlController = BrowserPreviewControllers.Agent;
                    slot.ControlOwnerSubscriberId = null;
                    slot.ControlReason = "throttled";
                    subscription.Controls.Writer.TryWrite(SerializeControlRejected("throttled", BuildControlStateLocked(slot, subscription.SubscriberId)));
                }
                BroadcastStateLocked(slot, now);
            }
            else
            {
                if (slot.ControlController != BrowserPreviewControllers.User)
                {
                    subscription.Controls.Writer.TryWrite(SerializeStateMessageLocked(slot, subscription, now));
                    return;
                }
                if (slot.ControlOwnerSubscriberId != subscription.SubscriberId)
                {
                    subscription.Controls.Writer.TryWrite(SerializeControlRejected("not_controller", BuildControlStateLocked(slot, subscription.SubscriberId)));
                    return;
                }

                ReleaseControlLocked(slot, "user_released");
                BroadcastStateLocked(slot, now);
            }
        }
    }

    public void ForwardDesktopInput(BrowserPreviewDesktopSubscription subscription, BrowserPreviewInputCommand? input)
    {
        if (!subscription.SupportsInteractive || !BrowserPreviewStreamProtocol.TryValidateInput(input))
        {
            if (input is { InputSeq: >= 1 })
                subscription.InputAcks.Writer.TryWrite(SerializeInputAck(Math.Max(0, input.ControlRevision), input.InputSeq, accepted: false, "invalid_input"));
            return;
        }

        var now = clock.UtcNow;
        lock (gate)
        {
            if (!frames.TryGetValue(subscription.PreviewId, out var slot) || slot.Closed ||
                slot.ProjectId != subscription.ProjectId || slot.View.BranchId != subscription.BranchId ||
                slot.View.Kind != "browser" || !slot.Subscribers.ContainsKey(subscription.SubscriberId))
                return;

            if (!CanControlSlot(slot, subscription))
            {
                subscription.InputAcks.Writer.TryWrite(SerializeInputAck(input.ControlRevision, input.InputSeq, accepted: false, "unsupported_capability"));
                return;
            }
            if (slot.Publisher is null)
            {
                subscription.InputAcks.Writer.TryWrite(SerializeInputAck(input.ControlRevision, input.InputSeq, accepted: false, "publisher_disconnected"));
                return;
            }
            if (slot.ControlController != BrowserPreviewControllers.User ||
                slot.ControlOwnerSubscriberId != subscription.SubscriberId)
            {
                subscription.InputAcks.Writer.TryWrite(SerializeInputAck(input.ControlRevision, input.InputSeq, accepted: false, "not_in_control"));
                return;
            }
            if (input.ControlRevision != slot.ControlRevision)
            {
                var reason = input.ControlRevision < slot.ControlRevision ? "stale_revision" : "invalid_input";
                subscription.InputAcks.Writer.TryWrite(SerializeInputAck(input.ControlRevision, input.InputSeq, accepted: false, reason));
                return;
            }
            if (slot.AppliedControlController != BrowserPreviewControllers.User ||
                slot.AppliedControlRevision != slot.ControlRevision)
            {
                subscription.InputAcks.Writer.TryWrite(SerializeInputAck(input.ControlRevision, input.InputSeq, accepted: false, "control_pending"));
                return;
            }
            if ((slot.SupportsTabs && (slot.TabsState is not { } tabs || input.Epoch != tabs.Epoch || input.TabId != tabs.ActiveTabId)) ||
                (!slot.SupportsTabs && input.Epoch is not null))
            {
                subscription.InputAcks.Writer.TryWrite(SerializeInputAck(input.ControlRevision, input.InputSeq, accepted: false, "stale_tab"));
                return;
            }
            if (slot.PendingTab is not null)
            {
                subscription.InputAcks.Writer.TryWrite(SerializeInputAck(input.ControlRevision, input.InputSeq, accepted: false, "tab_pending"));
                return;
            }

            if (slot.InFlightInputSeq is null &&
                slot.LastCompletedInputAck is { } lastAck &&
                lastAck.ControlRevision == slot.ControlRevision &&
                input.InputSeq == lastAck.InputSeq)
            {
                subscription.InputAcks.Writer.TryWrite(SerializeInputAck(lastAck.ControlRevision, lastAck.InputSeq, lastAck.Accepted, lastAck.Reason));
                return;
            }
            if (slot.InFlightInputSeq is not null)
            {
                subscription.InputAcks.Writer.TryWrite(SerializeInputAck(input.ControlRevision, input.InputSeq, accepted: false, "input_pending"));
                ReleaseControlLocked(slot, "input_pending");
                BroadcastStateLocked(slot, now);
                return;
            }
            if (input.InputSeq != slot.NextExpectedInputSeq)
            {
                subscription.InputAcks.Writer.TryWrite(SerializeInputAck(input.ControlRevision, input.InputSeq, accepted: false, "sequence_gap"));
                ReleaseControlLocked(slot, "sequence_gap");
                BroadcastStateLocked(slot, now);
                return;
            }

            var json = SerializeInputMessage(input);
            if (!slot.Publisher.TryEnqueueInput(json))
            {
                subscription.InputAcks.Writer.TryWrite(SerializeInputAck(input.ControlRevision, input.InputSeq, accepted: false, "throttled"));
                ReleaseControlLocked(slot, "throttled");
                BroadcastStateLocked(slot, now);
                return;
            }

            slot.InFlightInputSeq = input.InputSeq;
        }
    }

    public void RequestTabAction(BrowserPreviewDesktopSubscription subscription, BrowserPreviewTabActionCommand? command)
    {
        if (!BrowserPreviewStreamProtocol.TryValidateTabAction(command)) return;
        lock (gate)
        {
            if (!frames.TryGetValue(subscription.PreviewId, out var slot) || slot.Closed ||
                slot.ProjectId != subscription.ProjectId || slot.View.BranchId != subscription.BranchId ||
                !slot.Subscribers.ContainsKey(subscription.SubscriberId)) return;
            string? reason = null;
            if (!subscription.SupportsTabs || !slot.SupportsTabs || !CanControlSlot(slot, subscription)) reason = "unsupported_capability";
            else if (slot.Publisher is null) reason = "publisher_disconnected";
            else if (slot.ControlController != BrowserPreviewControllers.User || slot.ControlOwnerSubscriberId != subscription.SubscriberId)
                reason = "not_in_control";
            else if (command.ControlRevision != slot.ControlRevision) reason = "stale_revision";
            else if (slot.AppliedControlController != BrowserPreviewControllers.User || slot.AppliedControlRevision != slot.ControlRevision)
                reason = "control_pending";
            else if (slot.TabsState is not { } tabs || command.Epoch != tabs.Epoch || !tabs.Tabs.Any(tab => tab.TabId == command.TabId))
                reason = "stale_tab";
            else if (command.Action == "close" && tabs.Tabs.Count == 1) reason = "last_tab";
            else if (slot.PendingTab is not null || slot.InFlightInputSeq is not null) reason = "tab_pending";
            else if (!slot.Publisher.OutboundControls.Writer.TryWrite(JsonSerializer.Serialize(command, HarnessJson.Options))) reason = "throttled";
            else
            {
                slot.PendingTab = new PendingTabAction(subscription.SubscriberId, command.Epoch);
                return;
            }
            SendTabActionAck(subscription, command.Epoch, false, reason);
        }
    }

    public async Task<bool> RevalidateSubscriberAsync(BrowserPreviewDesktopSubscription subscription, CancellationToken cancellationToken = default)
    {
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var now = clock.UtcNow;
        PreviewSlot? slot;
        lock (gate)
        {
            Prune(now);
            frames.TryGetValue(subscription.PreviewId, out slot);
        }
        if (slot is null || slot.Closed || slot.ProjectId != subscription.ProjectId ||
            slot.View.BranchId != subscription.BranchId || slot.View.Kind != "browser")
            return false;
        return IsCurrent(session, slot, now);
    }

    public void UnsubscribeDesktop(BrowserPreviewDesktopSubscription subscription)
    {
        var now = clock.UtcNow;
        lock (gate)
        {
            if (!frames.TryGetValue(subscription.PreviewId, out var slot) ||
                !slot.Subscribers.Remove(subscription.SubscriberId))
                return;
            var released = false;
            if (slot.ControlController == BrowserPreviewControllers.User &&
                slot.ControlOwnerSubscriberId == subscription.SubscriberId)
            {
                ReleaseControlLocked(slot, "subscriber_disconnected");
                released = true;
            }
            var viewerChanged = SyncPublisherViewerCountLocked(slot, now);
            var settingsChanged = SyncPublisherSettingsLocked(slot, now);
            if (!slot.Closed && slot.Subscribers.Count > 0 && (released || viewerChanged || settingsChanged))
                BroadcastStateLocked(slot, now);
        }
    }

    private async Task<Guid> ValidatePublisherRouteAsync(
        Guid projectId,
        ExecutionPrincipal principal,
        Guid connectorId,
        Guid actorId,
        Guid tokenId,
        Guid membershipId,
        Guid receiverInstanceId,
        long generation,
        Guid? workspaceRequestId,
        Guid? branchIdInput,
        CancellationToken cancellationToken)
    {
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var now = clock.UtcNow;
        if (!TokenUsable(session, connectorId, tokenId, now))
            throw new BusinessException(BusinessErrorCodes.TokenRevoked, "The preview credential is no longer usable.");
        if (!HasProjectGrant(session, projectId, connectorId, actorId)) throw Fail.NotFound("Project");
        var context = new CommandContext(session, principal, projectId, now, Guid.NewGuid(), "browser-preview-stream");
        ProjectMembership.RequireActorMember(context, projectId);
        var (member, route, branchId) = ReceiverTurnControls.RequireIdentity(context, membershipId, connectorId,
            receiverInstanceId, generation, branchIdInput);
        if (member.AgentId != actorId) throw Fail.Forbidden("The preview belongs to another member.");
        RequireWorkspace(session, member, route, connectorId, receiverInstanceId, generation, workspaceRequestId, branchId);
        RequireBranch(session, projectId, branchId);
        return branchId;
    }

    private static void ValidateHello(BrowserPreviewStreamHello hello)
    {
        if (hello is null || hello.Type != "hello" || hello.Protocol != BrowserPreviewStreamProtocol.ProtocolVersion ||
            hello.PreviewId == Guid.Empty || hello.MembershipId == Guid.Empty || hello.ReceiverInstanceId == Guid.Empty ||
            hello.Generation < 0 || hello.BranchId == Guid.Empty || hello.WorkspaceRequestId == Guid.Empty ||
            hello.MaxFrameBytes is <= 0)
            throw Fail.Validation("Invalid browser preview stream hello.");
        if (hello.Actual is not null && !ValidateActual(hello.Actual, allowViewport: false))
            throw Fail.Validation("Invalid initial browser preview stream settings.");
    }

    private static bool ValidateActual(BrowserPreviewStreamActual actual, bool allowViewport) =>
        double.IsFinite(actual.Fps) && actual.Fps is >= 0 and <= 120 &&
        actual.Width is >= 1 and <= BrowserPreviewStreamProtocol.MaxWidth &&
        actual.Height is >= 1 and <= BrowserPreviewStreamProtocol.MaxHeight &&
        BrowserPreviewStreamQuality.IsValid(actual.Quality) &&
        BrowserPreviewStreamProtocol.IsValidEncoding(actual.Encoding) &&
        (actual.Viewport is null || (allowViewport && BrowserPreviewStreamProtocol.TryValidateViewport(actual.Viewport)));

    private static bool ValidateStats(BrowserPreviewStreamStats stats, bool allowViewport) =>
        double.IsFinite(stats.ActualFps) && stats.ActualFps is >= 0 and <= 120 &&
        stats.Width is >= 0 and <= BrowserPreviewStreamProtocol.MaxWidth &&
        stats.Height is >= 0 and <= BrowserPreviewStreamProtocol.MaxHeight &&
        BrowserPreviewStreamQuality.IsValid(stats.Quality) &&
        BrowserPreviewStreamProtocol.IsValidEncoding(stats.Encoding) &&
        (stats.Viewport is null || (allowViewport && BrowserPreviewStreamProtocol.TryValidateViewport(stats.Viewport))) &&
        stats.JpegQuality is >= 0 and <= 100 &&
        stats.Dropped >= 0 && stats.BufferedBytes >= 0;

    private static bool HasLegacyViewerLocked(PreviewSlot slot, DateTimeOffset now)
    {
        if (slot.LegacyObserverUntil is { } until && until <= now)
            slot.LegacyObserverUntil = null;
        return slot.Subscribers.Values.Any(sub => !sub.SupportsInteractive) || slot.LegacyObserverUntil is not null;
    }

    private static (BrowserPreviewStreamSettings Settings, int? MaxFrameBytes, string? DowngradeReason, int? EffectiveMaxBytes) ComputeEffectiveSettingsLocked(
        PreviewSlot slot,
        DateTimeOffset now)
    {
        var requested = slot.RequestedSettings;
        var hasLegacy = HasLegacyViewerLocked(slot, now);
        if (!slot.SupportsOriginalQuality)
        {
            var safeQuality = requested.Quality == BrowserPreviewStreamQuality.Original
                ? BrowserPreviewStreamQuality.Sharp
                : requested.Quality;
            return (requested with { Quality = safeQuality }, null, null, null);
        }

        var maxBytes = hasLegacy ? BrowserPreviewStreamProtocol.MaxPayloadBytes : slot.NegotiatedMaxFrameBytes;
        if (requested.Quality == BrowserPreviewStreamQuality.Original && hasLegacy)
        {
            var downgraded = requested with { Quality = BrowserPreviewStreamQuality.Sharp };
            return (downgraded, BrowserPreviewStreamProtocol.MaxPayloadBytes, "legacy_viewer", BrowserPreviewStreamProtocol.MaxPayloadBytes);
        }

        return (requested, maxBytes, null, maxBytes);
    }

    private static bool SyncPublisherSettingsLocked(PreviewSlot slot, DateTimeOffset now)
    {
        var (effective, maxFrameBytes, downgradeReason, effectiveMaxBytes) = ComputeEffectiveSettingsLocked(slot, now);
        var metaChanged = !string.Equals(slot.DowngradeReason, downgradeReason, StringComparison.Ordinal) ||
            slot.EffectiveMaxFrameBytes != effectiveMaxBytes;
        slot.DowngradeReason = downgradeReason;
        slot.EffectiveMaxFrameBytes = effectiveMaxBytes;

        var snapshot = new EffectiveSettingsSnapshot(effective.Fps, effective.Height, effective.Quality, maxFrameBytes);
        if (slot.Publisher is null) return metaChanged;
        if (slot.LastPushedSettings == snapshot) return metaChanged;

        slot.LastPushedSettings = snapshot;
        slot.OutboundSettingsRevision = Math.Max(slot.OutboundSettingsRevision + 1, effective.Revision);
        var outbound = effective with { Revision = slot.OutboundSettingsRevision };
        slot.Publisher.OutboundControls.Writer.TryWrite(SerializeSettingsMessage(outbound, maxFrameBytes));
        return true;
    }

    private static void RecordBoundedFrameLocked(PreviewSlot slot, string mediaType, byte[] frameBytes, int width, int height)
    {
        if (frameBytes.Length == 0 || frameBytes.Length > MaxFrameBytes) return;
        slot.LastBoundedFrameType = mediaType;
        slot.LastBoundedFrameBytes = frameBytes;
        slot.LastBoundedWidth = width;
        slot.LastBoundedHeight = height;
        var waiter = slot.BoundedFrameWaiter;
        slot.BoundedFrameWaiter = null;
        waiter?.TrySetResult(true);
    }

    private static byte[]? BuildBoundedFallbackPacketLocked(PreviewSlot slot)
    {
        if (slot.LastBoundedFrameBytes is not { Length: > 0 and <= MaxFrameBytes } bytes) return null;
        var encoding = BrowserPreviewStreamProtocol.EncodingForMediaType(slot.LastBoundedFrameType);
        if (encoding == 0 || slot.LastBoundedWidth <= 0 || slot.LastBoundedHeight <= 0) return null;
        return BrowserPreviewStreamProtocol.BuildPacket(
            new BrowserPreviewFrameHeader(
                BrowserPreviewStreamProtocol.ProtocolVersion,
                encoding,
                BrowserPreviewStreamProtocol.FlagActionKeyframe,
                0,
                slot.LastAcceptedFrameSeq,
                0,
                (ushort)slot.LastBoundedWidth,
                (ushort)slot.LastBoundedHeight,
                slot.TabsState?.Epoch ?? 0),
            bytes);
    }

    private static void ResetTakeoverInputTrackingLocked(PreviewSlot slot)
    {
        slot.NextExpectedInputSeq = 1;
        slot.InFlightInputSeq = null;
        slot.LastCompletedInputAck = null;
    }

    private static bool CanControlSlot(PreviewSlot slot, BrowserPreviewDesktopSubscription? subscriber) =>
        slot.ControlCapable && (!slot.SupportsTabs || (subscriber?.SupportsTabs == true && slot.TabsReady));

    private static void ClearTabFramesLocked(PreviewSlot slot)
    {
        slot.LatestPacket = null;
        slot.FrameBytes = null;
        slot.FrameType = null;
        slot.LastBoundedFrameBytes = null;
        slot.LastBoundedFrameType = null;
        slot.LastBoundedWidth = 0;
        slot.LastBoundedHeight = 0;
        slot.BoundedFrameWaiter?.TrySetResult(false);
        slot.BoundedFrameWaiter = null;
        slot.LatestStats = null;
        if (slot.AppliedSettings is { } applied) slot.AppliedSettings = applied with { Viewport = null };
    }

    private static void SendTabActionAck(BrowserPreviewDesktopSubscription subscriber, uint epoch, bool accepted, string? reason) =>
        subscriber.Controls.Writer.TryWrite(JsonSerializer.Serialize(new BrowserPreviewTabActionAck(accepted, epoch) { Reason = reason }, HarnessJson.Options));

    private static void CancelPendingTabLocked(PreviewSlot slot, string reason)
    {
        if (slot.PendingTab is not { } pending) return;
        slot.PendingTab = null;
        if (slot.Subscribers.TryGetValue(pending.SubscriberId, out var owner))
            SendTabActionAck(owner, pending.Epoch, false, reason);
    }

    private static void BroadcastTabsStateLocked(PreviewSlot slot)
    {
        if (slot.TabsState is not { } tabs) return;
        var json = JsonSerializer.Serialize(tabs, HarnessJson.Options);
        foreach (var sub in slot.Subscribers.Values.Where(item => item.SupportsTabs).ToArray())
        {
            if (sub.Controls.Writer.TryWrite(json)) continue;
            // Never silently lose page identity while continuing to offer input.
            slot.Subscribers.Remove(sub.SubscriberId);
            if (slot.ControlOwnerSubscriberId == sub.SubscriberId)
                ReleaseControlLocked(slot, "throttled");
            sub.Complete();
        }
    }

    private static int ActiveViewerCountLocked(PreviewSlot slot, DateTimeOffset now)
    {
        var wsCount = slot.Subscribers.Values.Count(sub => !sub.IsPaused);
        var legacyActive = slot.LegacyObserverUntil is { } until && until > now;
        if (!legacyActive) slot.LegacyObserverUntil = null;
        return wsCount + (legacyActive ? 1 : 0);
    }

    private static bool SyncPublisherViewerCountLocked(PreviewSlot slot, DateTimeOffset now)
    {
        var count = ActiveViewerCountLocked(slot, now);
        if (count == slot.LastNotifiedViewerCount) return false;
        slot.LastNotifiedViewerCount = count;
        NotifyPublisherViewerCountLocked(slot, count);
        return true;
    }

    private static void NotifyPublisherViewerCountLocked(PreviewSlot slot, int count)
    {
        if (slot.Publisher is null) return;
        var json = JsonSerializer.Serialize(new { type = "viewers", count }, HarnessJson.Options);
        slot.Publisher.OutboundControls.Writer.TryWrite(json);
    }

    private static string SerializeSettingsMessage(BrowserPreviewStreamSettings settings, int? maxFrameBytes = null) =>
        JsonSerializer.Serialize(new OutboundSettingsEnvelope
        {
            Type = "settings",
            Revision = settings.Revision,
            Fps = settings.Fps,
            Height = settings.Height,
            Quality = settings.Quality,
            MaxFrameBytes = maxFrameBytes
        }, HarnessJson.Options);

    private sealed record OutboundSettingsEnvelope
    {
        public required string Type { get; init; }
        public int Revision { get; init; }
        public int Fps { get; init; }
        public int Height { get; init; }
        public required string Quality { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public int? MaxFrameBytes { get; init; }
    }

    private static string SerializeControlCommand(string controller, int revision, string? reason) =>
        JsonSerializer.Serialize(new
        {
            type = "control",
            controller,
            revision,
            reason
        }, HarnessJson.Options);

    private static string SerializeControlRejected(string reason, BrowserPreviewControlState control) =>
        JsonSerializer.Serialize(new
        {
            type = "control_rejected",
            reason,
            control
        }, HarnessJson.Options);

    private static string SerializeInputMessage(BrowserPreviewInputCommand input) =>
        BrowserPreviewStreamProtocol.SerializeInput(input);

    private static string SerializeInputAck(int controlRevision, long inputSeq, bool accepted, string? reason) =>
        JsonSerializer.Serialize(new
        {
            type = "input_ack",
            control_revision = controlRevision,
            input_seq = inputSeq,
            accepted,
            reason
        }, HarnessJson.Options);

    private static string? SanitizeControlCode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= 64 && !trimmed.Any(char.IsControl) ? trimmed : null;
    }

    private static void ReleaseControlLocked(PreviewSlot slot, string reason)
    {
        CancelPendingTabLocked(slot, reason);
        slot.ControlRevision++;
        slot.ControlController = BrowserPreviewControllers.Agent;
        slot.ControlOwnerSubscriberId = null;
        slot.ControlReason = reason;
        ResetTakeoverInputTrackingLocked(slot);
        if (slot.Publisher is { } publisher)
        {
            publisher.OutboundControls.Writer.TryWrite(
                SerializeControlCommand(BrowserPreviewControllers.Agent, slot.ControlRevision, reason));
        }
        else
        {
            slot.AppliedControlController = BrowserPreviewControllers.Agent;
            slot.AppliedControlRevision = slot.ControlRevision;
        }
    }

    private static BrowserPreviewControlState BuildControlStateLocked(PreviewSlot slot, Guid? subscriberId) => new()
    {
        Controller = slot.ControlController,
        AppliedController = slot.AppliedControlController,
        Revision = slot.ControlRevision,
        AppliedRevision = slot.AppliedControlRevision,
        OwnedBySelf = subscriberId is { } id && slot.ControlController == BrowserPreviewControllers.User && slot.ControlOwnerSubscriberId == id,
        Reason = slot.ControlReason
    };

    private static BrowserPreviewStreamStats SanitizeStatsForLegacy(BrowserPreviewStreamStats stats) => stats with
    {
        Quality = stats.Quality == BrowserPreviewStreamQuality.Original ? BrowserPreviewStreamQuality.Sharp : stats.Quality,
        Encoding = null,
        Viewport = null
    };

    private static BrowserPreviewStreamActual? SanitizeActualForLegacy(BrowserPreviewStreamActual? actual) => actual is null ? null : actual with
    {
        Quality = actual.Quality == BrowserPreviewStreamQuality.Original ? BrowserPreviewStreamQuality.Sharp : actual.Quality,
        Encoding = null,
        Viewport = null
    };

    private BrowserPreviewStreamState BuildStreamStateLocked(
        PreviewSlot slot,
        BrowserPreviewDesktopSubscription? subscriber = null,
        DateTimeOffset? now = null)
    {
        var interactive = subscriber is null || subscriber.SupportsInteractive;
        if (!interactive)
        {
            return new BrowserPreviewStreamState
            {
                Capable = slot.StreamCapable,
                Connected = slot.Publisher is not null,
                ViewerCount = ActiveViewerCountLocked(slot, now ?? clock.UtcNow),
                Requested = slot.RequestedSettings.Quality == BrowserPreviewStreamQuality.Original
                    ? slot.RequestedSettings with { Quality = BrowserPreviewStreamQuality.Sharp }
                    : slot.RequestedSettings,
                Applied = SanitizeActualForLegacy(slot.AppliedSettings),
                AppliedRevision = slot.AppliedRevision,
                Stats = slot.LatestStats is { } legacyStats ? SanitizeStatsForLegacy(legacyStats) : null
            };
        }

        return new BrowserPreviewStreamState
        {
            Capable = slot.StreamCapable,
            Connected = slot.Publisher is not null,
            ViewerCount = ActiveViewerCountLocked(slot, now ?? clock.UtcNow),
            Requested = slot.RequestedSettings,
            Applied = slot.AppliedSettings,
            AppliedRevision = slot.AppliedRevision,
            Stats = slot.LatestStats,
            ControlCapable = CanControlSlot(slot, subscriber),
            MaxFrameBytes = slot.NegotiatedMaxFrameBytes,
            SupportedQualities = slot.SupportsOriginalQuality
                ? BrowserPreviewStreamProtocol.InteractiveQualities
                : BrowserPreviewStreamProtocol.LegacyQualities,
            Control = BuildControlStateLocked(slot, subscriber?.SubscriberId),
            DowngradeReason = slot.DowngradeReason,
            EffectiveMaxFrameBytes = slot.EffectiveMaxFrameBytes
        };
    }

    private string SerializeStateMessageLocked(
        PreviewSlot slot,
        BrowserPreviewDesktopSubscription? subscriber,
        DateTimeOffset? now = null)
    {
        var interactive = subscriber is null || subscriber.SupportsInteractive;
        var preview = interactive
            ? slot.View with { ControlCapable = CanControlSlot(slot, subscriber) }
            : slot.View with { SiteOrigin = null, ControlCapable = false };
        return JsonSerializer.Serialize(new
        {
            type = "state",
            preview,
            stream = BuildStreamStateLocked(slot, subscriber, now)
        }, HarnessJson.Options);
    }

    private static byte[]? EnsureLatestPacketLocked(PreviewSlot slot)
    {
        if (slot.LatestPacket is not null) return slot.LatestPacket;
        if (slot.FrameBytes is null) return null;
        var encoding = BrowserPreviewStreamProtocol.EncodingForMediaType(slot.FrameType);
        if (encoding == 0 || slot.View.Width <= 0 || slot.View.Height <= 0) return null;
        slot.LatestPacket = BrowserPreviewStreamProtocol.BuildPacket(
            new BrowserPreviewFrameHeader(
                BrowserPreviewStreamProtocol.ProtocolVersion,
                encoding,
                BrowserPreviewStreamProtocol.FlagActionKeyframe,
                0,
                0,
                0,
                (ushort)slot.View.Width,
                (ushort)slot.View.Height,
                slot.TabsState?.Epoch ?? 0),
            slot.FrameBytes);
        return slot.LatestPacket;
    }

    private void BroadcastStateLocked(PreviewSlot slot, DateTimeOffset? now = null)
    {
        if (slot.Subscribers.Count == 0) return;
        foreach (var sub in slot.Subscribers.Values)
            sub.Controls.Writer.TryWrite(SerializeStateMessageLocked(slot, sub, now));
    }

    private static void BroadcastFrameLocked(PreviewSlot slot, byte[] packet)
    {
        byte[]? legacyPacket = null;
        foreach (var sub in slot.Subscribers.Values)
        {
            if (sub.IsPaused) continue;
            if (!sub.SupportsInteractive && packet.Length > BrowserPreviewStreamProtocol.MaxBinaryMessageBytes) continue;
            sub.Frames.Writer.TryWrite(slot.SupportsTabs && !sub.SupportsTabs
                ? legacyPacket ??= ProjectFrameForSubscriber(slot, sub, packet) : packet);
        }
    }

    private static byte[] ProjectFrameForSubscriber(PreviewSlot slot, BrowserPreviewDesktopSubscription subscriber, byte[] packet)
    {
        if (!slot.SupportsTabs || subscriber.SupportsTabs) return packet;
        var copy = packet.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan(20, 4), 0);
        return copy;
    }

    private void CloseStreamParticipantsLocked(PreviewSlot slot)
    {
        CancelPendingBrowserLoginsLocked(slot.View.PreviewId, "preview_closed");
        CancelPendingTabLocked(slot, "preview_closed");
        if (slot.ControlController == BrowserPreviewControllers.User)
            ReleaseControlLocked(slot, "preview_closed");

        var publisher = slot.Publisher;
        slot.Publisher = null;
        slot.ActiveStreamId = null;
        publisher?.SignalReplaced();

        if (slot.Subscribers.Count == 0) return;
        var closedJson = JsonSerializer.Serialize(new { type = "closed", preview_id = slot.View.PreviewId }, HarnessJson.Options);
        foreach (var sub in slot.Subscribers.Values) sub.Complete(closedJson);
        slot.Subscribers.Clear();
    }
}
