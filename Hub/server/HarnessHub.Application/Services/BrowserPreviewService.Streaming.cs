using System.Text.Json;
using System.Threading.Channels;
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
        ExecutionPrincipal principal,
        string welcomeJson)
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
        Principal = principal;
        WelcomeJson = welcomeJson;
        OutboundControls = Channel.CreateBounded<string>(new BoundedChannelOptions(32)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
    }

    public Guid StreamId { get; }
    public Guid ProjectId { get; }
    public Guid PreviewId { get; }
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
    internal Channel<string> OutboundControls { get; }
    public CancellationToken ReplacedToken => replacedCts.Token;
    private readonly CancellationTokenSource replacedCts = new();

    internal void SignalReplaced()
    {
        try { replacedCts.Cancel(); } catch (ObjectDisposedException) { }
        OutboundControls.Writer.TryComplete();
    }

    public void Dispose()
    {
        OutboundControls.Writer.TryComplete();
        replacedCts.Dispose();
    }
}

public sealed class BrowserPreviewDesktopSubscription : IDisposable
{
    internal BrowserPreviewDesktopSubscription(Guid subscriberId, Guid projectId, Guid branchId, Guid previewId)
    {
        SubscriberId = subscriberId;
        ProjectId = projectId;
        BranchId = branchId;
        PreviewId = previewId;
        Frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        Controls = Channel.CreateBounded<string>(new BoundedChannelOptions(32)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
    }

    public Guid SubscriberId { get; }
    public Guid ProjectId { get; }
    public Guid BranchId { get; }
    public Guid PreviewId { get; }
    public bool IsPaused { get; internal set; }
    public ChannelReader<byte[]> FrameReader => Frames.Reader;
    public ChannelReader<string> ControlReader => Controls.Reader;
    internal Channel<byte[]> Frames { get; }
    internal Channel<string> Controls { get; }

    internal void Complete(string? finalControlJson = null)
    {
        if (finalControlJson is not null) Controls.Writer.TryWrite(finalControlJson);
        Frames.Writer.TryComplete();
        Controls.Writer.TryComplete();
    }

    public void Dispose()
    {
        Frames.Writer.TryComplete();
        Controls.Writer.TryComplete();
    }
}

public sealed partial class BrowserPreviewService
{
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
        lock (gate)
        {
            if (!frames.TryGetValue(previewId, out var slot) || slot.Closed ||
                slot.ProjectId != projectId || slot.View.BranchId != branchId || slot.View.Kind != "browser")
                return null;
            if (!slot.StreamCapable)
                throw new BusinessException(BusinessErrorCodes.UnsupportedCapability,
                    "This browser preview is using legacy snapshots and does not support live stream settings.");
            var next = new BrowserPreviewStreamSettings
            {
                Revision = slot.RequestedSettings.Revision + 1,
                Fps = settings.Fps,
                Height = settings.Height,
                Quality = settings.Quality
            };
            slot.RequestedSettings = next;
            slot.Publisher?.OutboundControls.Writer.TryWrite(SerializeSettingsMessage(next));
            BroadcastStateLocked(slot);
            return BuildStreamStateLocked(slot);
        }
    }

    public async Task<BrowserPreviewPublisherSession> AttachPublisherAsync(
        Guid projectId,
        ExecutionPrincipal currentPrincipal,
        BrowserPreviewStreamHello hello,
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

            var streamId = Guid.NewGuid();
            var previousPublisher = slot.Publisher;
            slot.StreamCapable = true;
            slot.ActiveStreamId = streamId;
            slot.LastAliveAt = now;
            if (hello.Actual is not null && ValidateActual(hello.Actual) && slot.AppliedSettings is null)
                slot.AppliedSettings = hello.Actual;
            slot.View = slot.View with { StreamCapable = true, StreamConnected = true };

            var viewerCount = ActiveViewerCountLocked(slot, now);
            slot.LastNotifiedViewerCount = viewerCount;
            var welcomeJson = JsonSerializer.Serialize(new
            {
                type = "welcome",
                stream_id = streamId,
                viewer_count = viewerCount,
                settings = slot.RequestedSettings
            }, HarnessJson.Options);

            var publisher = new BrowserPreviewPublisherSession(
                streamId, projectId, hello.PreviewId, hello.MembershipId, connectorId, actorId, tokenId,
                hello.ReceiverInstanceId, hello.Generation, hello.WorkspaceRequestId, branchId, principal, welcomeJson);
            slot.Publisher = publisher;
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
                SyncPublisherViewerCountLocked(slot, now);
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
        if (!BrowserPreviewStreamProtocol.TryParseFrame(packet, out var header, out var payload))
            return BrowserPreviewFrameAcceptStatus.InvalidFormat;
        var mediaType = header.MediaType;
        if (mediaType is null || !ValidateImageBytes(payload, mediaType, header.Width, header.Height))
            return BrowserPreviewFrameAcceptStatus.InvalidImage;

        var now = clock.UtcNow;
        lock (gate)
        {
            if (!frames.TryGetValue(publisher.PreviewId, out var slot) || slot.Closed ||
                slot.ActiveStreamId != publisher.StreamId)
                return BrowserPreviewFrameAcceptStatus.StaleSession;
            if (header.FrameSequence == 0 || header.FrameSequence <= slot.LastAcceptedFrameSeq)
                return BrowserPreviewFrameAcceptStatus.IgnoredOutOfOrder;

            var copy = packet.ToArray();
            var dimensionsChanged = slot.View.Width != header.Width || slot.View.Height != header.Height;
            slot.LastAcceptedFrameSeq = header.FrameSequence;
            slot.ReadSequence++;
            slot.LatestPacket = copy;
            slot.FrameType = mediaType;
            slot.FrameBytes = null;
            slot.LastAliveAt = now;
            slot.View = slot.View with
            {
                Sequence = slot.ReadSequence,
                Width = header.Width,
                Height = header.Height,
                UpdatedAt = now,
                StreamCapable = true,
                StreamConnected = true
            };
            BroadcastFrameLocked(slot, copy);
            if (dimensionsChanged) BroadcastStateLocked(slot, now);
            return BrowserPreviewFrameAcceptStatus.Accepted;
        }
    }

    public bool AcceptPublisherApplied(BrowserPreviewPublisherSession publisher, int revision, BrowserPreviewStreamActual actual)
    {
        if (revision < 0 || !ValidateActual(actual)) return false;
        var now = clock.UtcNow;
        lock (gate)
        {
            if (!frames.TryGetValue(publisher.PreviewId, out var slot) || slot.Closed ||
                slot.ActiveStreamId != publisher.StreamId)
                return false;
            slot.LastAliveAt = now;
            if (revision >= slot.AppliedRevision)
            {
                slot.AppliedRevision = revision;
                slot.AppliedSettings = actual;
                BroadcastStateLocked(slot);
            }
            return true;
        }
    }

    public bool AcceptPublisherStats(BrowserPreviewPublisherSession publisher, BrowserPreviewStreamStats stats)
    {
        if (!ValidateStats(stats)) return false;
        var now = clock.UtcNow;
        lock (gate)
        {
            if (!frames.TryGetValue(publisher.PreviewId, out var slot) || slot.Closed ||
                slot.ActiveStreamId != publisher.StreamId)
                return false;
            slot.LastAliveAt = now;
            slot.LatestStats = stats;
            SyncPublisherViewerCountLocked(slot, now);
            var json = JsonSerializer.Serialize(new { type = "stats", stats }, HarnessJson.Options);
            BroadcastControlLocked(slot, json);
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
                SyncPublisherViewerCountLocked(slot, now);
            }
        }
    }

    public void DetachPublisher(BrowserPreviewPublisherSession publisher)
    {
        lock (gate)
        {
            if (!frames.TryGetValue(publisher.PreviewId, out var slot) ||
                slot.ActiveStreamId != publisher.StreamId)
                return;
            slot.ActiveStreamId = null;
            slot.Publisher = null;
            slot.View = slot.View with { StreamConnected = false };
            if (!slot.Closed) BroadcastStateLocked(slot);
        }
    }

    public async Task<BrowserPreviewDesktopSubscription> SubscribeDesktopAsync(
        Guid projectId,
        Guid branchId,
        Guid previewId,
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
            var sub = new BrowserPreviewDesktopSubscription(Guid.NewGuid(), projectId, branchId, previewId);
            current.Subscribers[sub.SubscriberId] = sub;
            var changed = SyncPublisherViewerCountLocked(current, now);
            var stateJson = SerializeStateMessageLocked(current, now);
            sub.Controls.Writer.TryWrite(stateJson);
            var initialPacket = EnsureLatestPacketLocked(current);
            if (initialPacket is not null) sub.Frames.Writer.TryWrite(initialPacket);
            if (changed && current.Subscribers.Count > 1)
            {
                foreach (var other in current.Subscribers.Values)
                {
                    if (other.SubscriberId != sub.SubscriberId) other.Controls.Writer.TryWrite(stateJson);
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
            if (SyncPublisherViewerCountLocked(slot, now))
            {
                BroadcastStateLocked(slot, now);
            }
            if (!paused)
            {
                var latest = EnsureLatestPacketLocked(slot);
                if (latest is not null) subscription.Frames.Writer.TryWrite(latest);
            }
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
            SyncPublisherViewerCountLocked(slot, now);
            if (!slot.Closed && slot.Subscribers.Count > 0) BroadcastStateLocked(slot, now);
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
            hello.Generation < 0 || hello.BranchId == Guid.Empty || hello.WorkspaceRequestId == Guid.Empty)
            throw Fail.Validation("Invalid browser preview stream hello.");
        if (hello.Actual is not null && !ValidateActual(hello.Actual))
            throw Fail.Validation("Invalid initial browser preview stream settings.");
    }

    private static bool ValidateActual(BrowserPreviewStreamActual actual) =>
        double.IsFinite(actual.Fps) && actual.Fps is >= 0 and <= 120 &&
        actual.Width is >= 1 and <= BrowserPreviewStreamProtocol.MaxWidth &&
        actual.Height is >= 1 and <= BrowserPreviewStreamProtocol.MaxHeight &&
        BrowserPreviewStreamQuality.IsValid(actual.Quality);

    private static bool ValidateStats(BrowserPreviewStreamStats stats) =>
        double.IsFinite(stats.ActualFps) && stats.ActualFps is >= 0 and <= 120 &&
        stats.Width is >= 0 and <= BrowserPreviewStreamProtocol.MaxWidth &&
        stats.Height is >= 0 and <= BrowserPreviewStreamProtocol.MaxHeight &&
        BrowserPreviewStreamQuality.IsValid(stats.Quality) &&
        stats.JpegQuality is >= 0 and <= 100 &&
        stats.Dropped >= 0 && stats.BufferedBytes >= 0;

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

    private static string SerializeSettingsMessage(BrowserPreviewStreamSettings settings) =>
        JsonSerializer.Serialize(new
        {
            type = "settings",
            revision = settings.Revision,
            fps = settings.Fps,
            height = settings.Height,
            quality = settings.Quality
        }, HarnessJson.Options);

    private BrowserPreviewStreamState BuildStreamStateLocked(PreviewSlot slot, DateTimeOffset? now = null) => new()
    {
        Capable = slot.StreamCapable,
        Connected = slot.Publisher is not null,
        ViewerCount = ActiveViewerCountLocked(slot, now ?? clock.UtcNow),
        Requested = slot.RequestedSettings,
        Applied = slot.AppliedSettings,
        AppliedRevision = slot.AppliedRevision,
        Stats = slot.LatestStats
    };

    private string SerializeStateMessageLocked(PreviewSlot slot, DateTimeOffset? now = null) =>
        JsonSerializer.Serialize(new
        {
            type = "state",
            preview = slot.View,
            stream = BuildStreamStateLocked(slot, now)
        }, HarnessJson.Options);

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
                (ushort)slot.View.Height),
            slot.FrameBytes);
        return slot.LatestPacket;
    }

    private void BroadcastStateLocked(PreviewSlot slot, DateTimeOffset? now = null)
    {
        if (slot.Subscribers.Count == 0) return;
        BroadcastControlLocked(slot, SerializeStateMessageLocked(slot, now));
    }

    private static void BroadcastControlLocked(PreviewSlot slot, string json)
    {
        foreach (var sub in slot.Subscribers.Values) sub.Controls.Writer.TryWrite(json);
    }

    private static void BroadcastFrameLocked(PreviewSlot slot, byte[] packet)
    {
        foreach (var sub in slot.Subscribers.Values)
        {
            if (!sub.IsPaused) sub.Frames.Writer.TryWrite(packet);
        }
    }

    private static void CloseStreamParticipantsLocked(PreviewSlot slot)
    {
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
