using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Attachments;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Membership;
using HarnessHub.Application.Security;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>Bounded, transient desktop observation of an actual Receiver-owned browser.
/// Frames and draft source never enter SQLite, event logs, chat, or a Harness query tool.</summary>
public sealed partial class BrowserPreviewService(IDataSessionFactory sessions, IPrincipalAccessor accessor,
    IConnectorAuthenticator authenticator, IClock clock, HarnessHubServerOptions serverOptions) : IBrowserPreviewService
{
    public const int MaxFrameBytes = BrowserPreviewStreamProtocol.MaxPayloadBytes;
    public const int MaxSourceTextBytes = 64 * 1024;
    // 1 MiB frame base64 plus 64 KiB of source (up to six bytes per
    // JSON-escaped source byte) and bounded metadata.
    public const int MaxReportBodyBytes = 1536 * 1024;
    private const int MaxPreviews = 64;
    private const int MaxPerRoute = 4;
    private const int MaxClosedTombstones = 128;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan LegacyObserverLease = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LegacyBoundedWaitTimeout = TimeSpan.FromMilliseconds(750);
    private static readonly Encoding SourceEncoding = new UTF8Encoding(false, true);
    private readonly object gate = new();
    private readonly Dictionary<Guid, PreviewSlot> frames = [];

    private readonly record struct EffectiveSettingsSnapshot(int Fps, int Height, string Quality, int? MaxFrameBytes);

    private sealed class PreviewSlot
    {
        public required Guid ProjectId { get; init; }
        public required Guid ConnectorId { get; init; }
        public required Guid AccessTokenId { get; init; }
        public required Guid ReceiverInstanceId { get; init; }
        public required long Generation { get; init; }
        public required Guid? WorkspaceRequestId { get; init; }
        public bool Closed { get; set; }
        public long ReportSequence { get; set; }
        public long ReadSequence { get; set; }
        public required BrowserPreviewView View { get; set; }
        public string? FrameType { get; set; }
        public byte[]? FrameBytes { get; set; }
        public string? SourceText { get; set; }
        public bool SourceTruncated { get; set; }
        public DateTimeOffset LastAliveAt { get; set; }
        public DateTimeOffset? LegacyObserverUntil { get; set; }
        public int LastNotifiedViewerCount { get; set; }

        // Live streaming state (only populated for kind == "browser").
        public bool StreamCapable { get; set; }
        public Guid? ActiveStreamId { get; set; }
        public BrowserPreviewPublisherSession? Publisher { get; set; }
        public uint LastAcceptedFrameSeq { get; set; }
        public byte[]? LatestPacket { get; set; }
        public BrowserPreviewStreamSettings RequestedSettings { get; set; } = new();
        public BrowserPreviewStreamActual? AppliedSettings { get; set; }
        public int AppliedRevision { get; set; }
        public int OutboundSettingsRevision { get; set; } = 1;
        public EffectiveSettingsSnapshot? LastPushedSettings { get; set; }
        public string? DowngradeReason { get; set; }
        public int? EffectiveMaxFrameBytes { get; set; }
        public BrowserPreviewStreamStats? LatestStats { get; set; }
        public Dictionary<Guid, BrowserPreviewDesktopSubscription> Subscribers { get; } = [];

        // Last <=768 KiB frame cache & waiter for legacy HTTP/WS fallback.
        public string? LastBoundedFrameType { get; set; }
        public byte[]? LastBoundedFrameBytes { get; set; }
        public int LastBoundedWidth { get; set; }
        public int LastBoundedHeight { get; set; }
        public TaskCompletionSource<bool>? BoundedFrameWaiter { get; set; }

        // Interactive control & negotiated frame ceiling (kind == "browser").
        public bool ControlCapable { get; set; }
        public bool SupportsOriginalQuality { get; set; }
        public bool SupportsLayoutViewport { get; set; }
        public bool SupportsNavigationNotice { get; set; }
        public bool SupportsTabs { get; set; }
        public bool TabsReady { get; set; }
        public BrowserPreviewTabsState? TabsState { get; set; }
        public PendingTabAction? PendingTab { get; set; }
        public int NegotiatedMaxFrameBytes { get; set; } = BrowserPreviewStreamProtocol.MaxPayloadBytes;
        public string ControlController { get; set; } = BrowserPreviewControllers.Agent;
        public string AppliedControlController { get; set; } = BrowserPreviewControllers.Agent;
        public int ControlRevision { get; set; }
        public int AppliedControlRevision { get; set; }
        public Guid? ControlOwnerSubscriberId { get; set; }
        public string? ControlReason { get; set; }

        // Option A per-takeover input sequence tracking.
        public long NextExpectedInputSeq { get; set; } = 1;
        public long? InFlightInputSeq { get; set; }
        public BrowserPreviewInputAck? LastCompletedInputAck { get; set; }
    }

    public async Task<BrowserPreviewReportResult> ReportAsync(Guid projectId, BrowserPreviewReport report,
        CancellationToken cancellationToken = default)
    {
        var principal = await authenticator.RevalidateAsync(accessor.Current, cancellationToken);
        if (principal.Kind != PrincipalKind.Connector || principal.ConnectorId is not { } connectorId ||
            principal.AgentId is not { } actorId || principal.TokenId is not { } tokenId)
            throw Fail.Forbidden("Only the selected receiver may report a browser preview.");
        if (!principal.CanAccess(projectId)) throw Fail.NotFound("Project");
        var (decodedFrame, normalizedSiteOrigin) = Validate(report, serverOptions.AllowLoopbackBrowserOrigins);
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var now = clock.UtcNow;
        // Recheck the credential/grant in the same read snapshot as the route. A
        // revocation between authentication and this snapshot must not admit a frame.
        if (!TokenUsable(session, connectorId, tokenId, now))
            throw new BusinessException(BusinessErrorCodes.TokenRevoked, "The preview credential is no longer usable.");
        if (!HasProjectGrant(session, projectId, connectorId, actorId)) throw Fail.NotFound("Project");
        var context = new CommandContext(session, principal, projectId, now, Guid.NewGuid(), "browser-preview");
        ProjectMembership.RequireActorMember(context, projectId);
        var (member, route, branchId) = ReceiverTurnControls.RequireIdentity(context, report.MembershipId, connectorId,
            report.ReceiverInstanceId, report.Generation, report.BranchId);
        if (member.AgentId != actorId) throw Fail.Forbidden("The preview belongs to another member.");
        RequireWorkspace(session, member, route, connectorId, report.ReceiverInstanceId, report.Generation, report.WorkspaceRequestId, branchId);
        RequireBranch(session, projectId, branchId);
        var agentName = session.QueryNoTracking<Agent>().Where(item => item.Id == member.AgentId).Select(item => item.Name).Single();
        lock (gate)
        {
            Prune(now);
            frames.TryGetValue(report.PreviewId, out var previous);
            if (previous is not null)
            {
                if (previous.ProjectId != projectId || previous.ConnectorId != connectorId || previous.AccessTokenId != tokenId ||
                    previous.ReceiverInstanceId != report.ReceiverInstanceId ||
                    previous.Generation != report.Generation || previous.View.BranchId != branchId || previous.View.MembershipId != member.MembershipId ||
                    previous.WorkspaceRequestId != report.WorkspaceRequestId || previous.View.Kind != report.Kind)
                    throw Stale();
                if (previous.Closed || report.Sequence <= previous.ReportSequence)
                    return new BrowserPreviewReportResult(false, previous.ReportSequence);
                // HTTP reports and the live WebSocket are independent transports. A
                // delayed snapshot must never replace a newer active page's image/origin.
                if (report.State == "open" && previous.SupportsTabs &&
                    (previous.TabsState is not { } tabs || report.TabEpoch != tabs.Epoch ||
                        !string.Equals(tabs.SiteOrigin, normalizedSiteOrigin, StringComparison.Ordinal)))
                    throw Fail.Validation("The browser snapshot does not match the current tab epoch.", "tab_epoch");
                if (!previous.SupportsTabs && report.TabEpoch is not null)
                    throw Fail.Validation("Browser preview tabs were not negotiated.", "tab_epoch");
            }
            else if (report.State == "open")
            {
                if (report.TabEpoch is not null)
                    throw Fail.Validation("Browser preview tabs must be negotiated after opening.", "tab_epoch");
                // A replaced generation/instance/credential no longer owns one
                // of this route's live slots. A different still-authorized token
                // may have its own preview, but cannot update another token's ID.
                foreach (var key in frames.Where(pair => !pair.Value.Closed && pair.Value.ProjectId == projectId &&
                    pair.Value.View.BranchId == branchId && pair.Value.View.MembershipId == member.MembershipId &&
                    (pair.Value.ConnectorId != connectorId || pair.Value.ReceiverInstanceId != report.ReceiverInstanceId ||
                     pair.Value.Generation != report.Generation || pair.Value.WorkspaceRequestId != report.WorkspaceRequestId ||
                     !TokenUsable(session, pair.Value.ConnectorId, pair.Value.AccessTokenId, now)))
                    .Select(pair => pair.Key).ToArray()) RemoveSlotLocked(key);
                // Only the (uncommon) capacity path scans unrelated frames against
                // current database state. Normal frame updates stay bounded/O(1).
                if (frames.Values.Count(item => !item.Closed) >= MaxPreviews)
                    foreach (var key in frames.Where(pair => !pair.Value.Closed && !IsCurrent(session, pair.Value, now))
                        .Select(pair => pair.Key).ToArray()) RemoveSlotLocked(key);
                if (frames.Values.Count(item => !item.Closed) >= MaxPreviews || frames.Values.Count(item => !item.Closed &&
                    item.ProjectId == projectId && item.View.BranchId == branchId && item.View.MembershipId == member.MembershipId) >= MaxPerRoute)
                    throw new BusinessException(BusinessErrorCodes.ResourceBusy, "Too many live browser previews.");
            }

            var closing = report.State == "closed";
            var streamCapable = !closing && previous?.StreamCapable == true;
            var streamConnected = !closing && previous?.Publisher is not null;
            var controlCapable = !closing && previous is { ControlCapable: true, SupportsTabs: false };
            var nextReadSequence = previous is null
                ? report.Sequence
                : Math.Max(previous.ReadSequence + 1, report.Sequence);
            var view = new BrowserPreviewView
            {
                PreviewId = report.PreviewId, MembershipId = member.MembershipId, AgentId = member.AgentId,
                Kind = report.Kind, AgentName = agentName, BranchId = branchId, Sequence = nextReadSequence, Title = report.Title,
                // A source-only draft replaces, rather than silently retaining,
                // the old rendered frame. Its list projection has no dimensions.
                Entry = previous?.TabsState?.Entry ?? report.Entry, SiteOrigin = previous?.TabsState?.SiteOrigin ?? normalizedSiteOrigin,
                Width = report.Width ?? (closing ? previous?.View.Width : null) ?? 0,
                Height = report.Height ?? (closing ? previous?.View.Height : null) ?? 0,
                Action = report.Action, UpdatedAt = now,
                StreamCapable = streamCapable,
                StreamConnected = streamConnected,
                ControlCapable = controlCapable
            };

            PreviewSlot slot;
            if (previous is not null)
            {
                slot = previous;
                slot.Closed = closing;
                slot.ReportSequence = report.Sequence;
                slot.ReadSequence = nextReadSequence;
                slot.View = view;
                slot.FrameType = report.FrameType;
                slot.FrameBytes = decodedFrame;
                slot.SourceText = report.SourceText;
                slot.SourceTruncated = report.SourceTruncated;
                slot.LastAliveAt = now;
            }
            else
            {
                slot = new PreviewSlot
                {
                    ProjectId = projectId,
                    ConnectorId = connectorId,
                    AccessTokenId = tokenId,
                    ReceiverInstanceId = report.ReceiverInstanceId,
                    Generation = report.Generation,
                    WorkspaceRequestId = report.WorkspaceRequestId,
                    Closed = closing,
                    ReportSequence = report.Sequence,
                    ReadSequence = nextReadSequence,
                    View = view,
                    FrameType = report.FrameType,
                    FrameBytes = decodedFrame,
                    SourceText = report.SourceText,
                    SourceTruncated = report.SourceTruncated,
                    LastAliveAt = now
                };
                frames[report.PreviewId] = slot;
            }

            if (closing)
            {
                slot.LatestPacket = null;
                slot.LastBoundedFrameBytes = null;
                slot.LastBoundedFrameType = null;
                slot.BoundedFrameWaiter?.TrySetResult(false);
                slot.BoundedFrameWaiter = null;
                CloseStreamParticipantsLocked(slot);
                // A close may arrive before a delayed/lost first open. Retain a
                // terminal tombstone even then; it contains no frame and never
                // consumes a live slot. Bound this independent metadata cache too.
                foreach (var key in frames.Where(pair => pair.Value.Closed && pair.Key != report.PreviewId)
                    .OrderByDescending(pair => pair.Value.View.UpdatedAt).Skip(MaxClosedTombstones - 1)
                    .Select(pair => pair.Key).ToArray()) frames.Remove(key);
            }
            else if (slot.View.Kind == "browser" && decodedFrame is not null)
            {
                RecordBoundedFrameLocked(slot, report.FrameType!, decodedFrame, view.Width, view.Height);
                var encoding = BrowserPreviewStreamProtocol.EncodingForMediaType(report.FrameType);
                if (encoding != 0)
                {
                    var packet = BrowserPreviewStreamProtocol.BuildPacket(
                        new BrowserPreviewFrameHeader(
                            BrowserPreviewStreamProtocol.ProtocolVersion,
                            encoding,
                            BrowserPreviewStreamProtocol.FlagActionKeyframe,
                            0,
                            0,
                            0,
                            (ushort)view.Width,
                            (ushort)view.Height,
                            slot.TabsState?.Epoch ?? 0),
                        decodedFrame);
                    if (slot.Publisher is null)
                    {
                        slot.LatestPacket = packet;
                    }
                    if (slot.Subscribers.Count > 0)
                    {
                        BroadcastStateLocked(slot);
                        if (slot.Publisher is null)
                        {
                            BroadcastFrameLocked(slot, packet);
                        }
                    }
                }
            }

            return new BrowserPreviewReportResult(true, report.Sequence);
        }
    }

    public async Task<IReadOnlyList<BrowserPreviewView>> ListAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken = default)
    {
        if (!accessor.Current.IsAdmin) throw Fail.Forbidden("Only the desktop user may view browser previews.");
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        RequireBranch(session, projectId, branchId);
        PreviewSlot[] snapshot;
        var now = clock.UtcNow;
        lock (gate)
        {
            Prune(now);
            snapshot = frames.Values.Where(item => !item.Closed && item.ProjectId == projectId && item.View.BranchId == branchId).ToArray();
        }
        return snapshot.Where(item => IsCurrent(session, item, now)).Select(item => item.View)
            .OrderByDescending(item => item.UpdatedAt).ToArray();
    }

    public async Task<BrowserPreviewFrameView?> ReadAsync(Guid projectId, Guid branchId, Guid previewId, long afterSequence,
        CancellationToken cancellationToken = default)
    {
        if (!accessor.Current.IsAdmin) throw Fail.Forbidden("Only the desktop user may view browser previews.");
        if (previewId == Guid.Empty || afterSequence < 0) throw Fail.Validation("A preview ID and nonnegative sequence are required.");
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        RequireBranch(session, projectId, branchId);
        PreviewSlot? item;
        var now = clock.UtcNow;
        lock (gate)
        {
            Prune(now);
            frames.TryGetValue(previewId, out item);
            if (item is null || item.Closed || item.ProjectId != projectId || item.View.BranchId != branchId)
                return null;
        }
        if (!IsCurrent(session, item, now)) return null;

        TaskCompletionSource<bool>? boundedWaiter = null;
        if (item.View.Kind == "browser")
        {
            lock (gate)
            {
                if (frames.TryGetValue(previewId, out var current) && !current.Closed &&
                    current.ProjectId == projectId && current.View.BranchId == branchId && current.View.Kind == "browser")
                {
                    current.LegacyObserverUntil = now + LegacyObserverLease;
                    var viewerChanged = SyncPublisherViewerCountLocked(current, now);
                    var settingsChanged = SyncPublisherSettingsLocked(current, now);
                    if ((viewerChanged || settingsChanged) && current.Subscribers.Count > 0)
                        BroadcastStateLocked(current, now);
                    var currentFrameLen = current.FrameBytes?.Length
                        ?? (current.LatestPacket is { Length: > BrowserPreviewStreamProtocol.HeaderSize } pkt
                            ? pkt.Length - BrowserPreviewStreamProtocol.HeaderSize
                            : 0);
                    if (current.View.Sequence > afterSequence &&
                        current.Publisher is not null &&
                        currentFrameLen > MaxFrameBytes)
                    {
                        boundedWaiter = current.BoundedFrameWaiter ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                }
            }
        }

        if (boundedWaiter is not null)
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waitCts.CancelAfter(LegacyBoundedWaitTimeout);
            try { await boundedWaiter.Task.WaitAsync(waitCts.Token); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        }

        BrowserPreviewView? view = null;
        string? frameType = null;
        byte[]? frameBytes = null;
        string? sourceText = null;
        var sourceTruncated = false;
        lock (gate)
        {
            if (!frames.TryGetValue(previewId, out var current) || current.Closed ||
                current.ProjectId != projectId || current.View.BranchId != branchId)
                return null;
            view = current.View;
            sourceText = current.SourceText;
            sourceTruncated = current.SourceTruncated;
            var liveBytes = current.FrameBytes ?? (current.LatestPacket is { Length: > BrowserPreviewStreamProtocol.HeaderSize } packet
                ? packet[BrowserPreviewStreamProtocol.HeaderSize..]
                : null);
            if (current.View.Kind == "browser")
            {
                if (liveBytes is { Length: > 0 and <= MaxFrameBytes })
                {
                    frameType = current.FrameType;
                    frameBytes = liveBytes;
                }
                else if (current.LastBoundedFrameBytes is { Length: > 0 and <= MaxFrameBytes } fallback)
                {
                    view = current.View with
                    {
                        Width = current.LastBoundedWidth > 0 ? current.LastBoundedWidth : current.View.Width,
                        Height = current.LastBoundedHeight > 0 ? current.LastBoundedHeight : current.View.Height
                    };
                    frameType = current.LastBoundedFrameType;
                    frameBytes = fallback;
                }
            }
            else
            {
                frameType = current.FrameType;
                frameBytes = liveBytes;
            }
        }

        var newer = view.Sequence > afterSequence;
        return new BrowserPreviewFrameView(view, newer ? frameType : null, newer && frameBytes is not null ? Convert.ToBase64String(frameBytes) : null)
        {
            SourceText = newer ? sourceText : null,
            SourceTruncated = newer && sourceTruncated
        };
    }

    public async Task<BrowserSiteAuthorizationSetView> GetBrowserSitesForReceiverAsync(
        Guid projectId,
        Guid membershipId,
        Guid receiverInstanceId,
        Guid? branchId = null,
        CancellationToken cancellationToken = default)
    {
        var principal = await authenticator.RevalidateAsync(accessor.Current, cancellationToken);
        if (principal.Kind != PrincipalKind.Connector || principal.ConnectorId is not { } connectorId ||
            principal.AgentId is not { } actorId || principal.TokenId is not { } tokenId)
            throw Fail.Forbidden("Only the selected receiver may read approved browser sites.");
        if (!principal.CanAccess(projectId)) throw Fail.NotFound("Project");
        if (membershipId == Guid.Empty) throw Fail.Validation("membership_id is required.", "membership_id");
        if (receiverInstanceId == Guid.Empty) throw Fail.Validation("receiver_instance_id is required.", "receiver_instance_id");
        if (branchId == Guid.Empty) throw Fail.Validation("branch_id must identify a branch.", "branch_id");

        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var now = clock.UtcNow;
        if (!TokenUsable(session, connectorId, tokenId, now))
            throw new BusinessException(BusinessErrorCodes.TokenRevoked, "The receiver credential is no longer usable.");
        if (!HasProjectGrant(session, projectId, connectorId, actorId)) throw Fail.NotFound("Project");
        var lease = session.QueryNoTracking<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
        if (lease?.IsHeldBy(receiverInstanceId, now) != true)
            throw new BusinessException(BusinessErrorCodes.ReceiverConflict, "Approved browser sites require the current live receiver lease.");

        var project = session.QueryNoTracking<Project>().SingleOrDefault(item => item.Id == projectId && item.ArchivedAt == null)
            ?? throw Fail.NotFound("Project");
        var member = session.QueryNoTracking<ProjectMember>().SingleOrDefault(item => item.ProjectId == projectId && item.MembershipId == membershipId)
            ?? throw Fail.NotFound("Membership");
        if (member.AgentId != actorId || member.ParticipationConnectorId != connectorId)
            throw Fail.Forbidden("The membership route does not belong to this receiver.");
        var targetBranchId = branchId ?? BranchSessions.BaseBranch(member, project);
        RequireBranch(session, projectId, targetBranchId);
        var route = BranchSessions.Find(session, member, project, targetBranchId);
        return BrowserSitePolicies.ToView(projectId, member.MembershipId, targetBranchId, route);
    }

    private bool IsCurrent(IDataSession session, PreviewSlot item, DateTimeOffset now)
    {
        try
        {
            var context = new CommandContext(session, accessor.Current, item.ProjectId, now, Guid.NewGuid(), "browser-preview-read");
            var (member, route, _) = ReceiverTurnControls.RequireIdentity(context, item.View.MembershipId, item.ConnectorId,
                item.ReceiverInstanceId, item.Generation, item.View.BranchId);
            RequireWorkspace(session, member, route, item.ConnectorId, item.ReceiverInstanceId, item.Generation, item.WorkspaceRequestId, item.View.BranchId);
            RequireBranch(session, item.ProjectId, item.View.BranchId);
            return TokenUsable(session, item.ConnectorId, item.AccessTokenId, now) &&
                HasProjectGrant(session, item.ProjectId, item.ConnectorId, item.View.AgentId);
        }
        catch (BusinessException) { return false; }
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var key in frames.Where(pair => now - pair.Value.LastAliveAt >= Lifetime).Select(pair => pair.Key).ToArray())
            RemoveSlotLocked(key);
    }

    private void RemoveSlotLocked(Guid previewId)
    {
        if (!frames.Remove(previewId, out var slot)) return;
        slot.Closed = true;
        slot.LatestPacket = null;
        slot.FrameBytes = null;
        slot.LastBoundedFrameBytes = null;
        slot.LastBoundedFrameType = null;
        slot.BoundedFrameWaiter?.TrySetResult(false);
        slot.BoundedFrameWaiter = null;
        CloseStreamParticipantsLocked(slot);
    }

    private static void RequireBranch(IDataSession session, Guid projectId, Guid branchId)
    {
        if (!session.QueryNoTracking<Project>().Any(item => item.Id == projectId && item.ArchivedAt == null)) throw Fail.NotFound("Project");
        if (!session.QueryNoTracking<ConversationBranch>().Any(item => item.ProjectId == projectId && item.BranchId == branchId && item.DeletedAt == null))
            throw Fail.NotFound("Conversation branch");
    }

    private static bool TokenUsable(IDataSession session, Guid connectorId, Guid tokenId, DateTimeOffset now) =>
        session.QueryNoTracking<AccessToken>().SingleOrDefault(token => token.Id == tokenId && token.ConnectorId == connectorId)?.IsUsable(now) == true;

    private static bool HasProjectGrant(IDataSession session, Guid projectId, Guid connectorId, Guid agentId)
    {
        var connector = session.QueryNoTracking<Connector>().SingleOrDefault(item => item.Id == connectorId);
        if (connector is null || connector.AgentId != agentId || !connector.CanAccess(projectId)) return false;
        var project = session.QueryNoTracking<Project>().SingleOrDefault(item => item.Id == projectId);
        if (project is null || project.ArchivedAt is not null) return false;
        // Match ConnectorAuthenticator's effective scope for historical task
        // conversations as well as ordinary/private project allowlists.
        return project.GroupProjectId is not { } parent || connector.CanAccess(parent) &&
            session.QueryNoTracking<Project>().Any(item => item.Id == parent && item.ArchivedAt == null) &&
            ProjectMembership.IsMember(session, parent, agentId);
    }

    private static void RequireWorkspace(IDataSession session, ProjectMember member, IRouteSession route,
        Guid connectorId, Guid instanceId, long generation, Guid? requestId, Guid branchId)
    {
        if (route.SessionGeneration != generation || route.SessionRequestId != requestId ||
            WorkspaceBindings.Receipt(route) is not { State: "ready" } receipt || receipt.Generation != generation || receipt.RequestId != requestId ||
            receipt.ActualPath is null || receipt.BranchId is { } reportedBranch && reportedBranch != branchId)
            throw Stale();
        // The durable receipt alone is insufficient after a replacement instance
        // renews its lease or the local native session closes. Require the latest
        // actual ready report for this exact route (not the base session of a
        // concurrently running independent branch).
        var report = session.QueryNoTracking<ReceiverReport>().SingleOrDefault(item =>
            item.ProjectId == member.ProjectId && item.MembershipId == member.MembershipId);
        if (report is null || report.ConnectorId != connectorId || report.ReceiverInstanceId != instanceId || report.StoppedAt is not null)
            throw Stale();
        var aggregate = ReceiverTurnControls.Read(report);
        string? nativeState;
        ReceiverWorkspaceReport? current;
        if (route is BranchSession branch)
        {
            if (branch.ConnectorId != connectorId || branch.ReportInstanceId != instanceId || branch.ReportedAt != report.ReportedAt) throw Stale();
            // The branch row deliberately strips Workspace from ReportJson; its
            // matching aggregate element retains the validated current receipt.
            var branchReport = ReceiverTurnControls.ReadBranch(branch);
            if (branchReport is null || branchReport.Generation != generation || branchReport.RequestId != requestId) throw Stale();
            var element = aggregate?.BranchSessions?.SingleOrDefault(item => item.BranchId == branchId &&
                item.Generation == generation && item.RequestId == requestId);
            nativeState = element?.Session;
            current = element?.Workspace;
        }
        else
        {
            nativeState = aggregate?.Session;
            current = aggregate?.Workspace;
        }
        if (nativeState != ReceiverSessionStates.Ready || current is not { State: "ready" } || current.Generation != generation ||
            current.RequestId != requestId || current.ActualPath != receipt.ActualPath ||
            current.BranchId is { } currentBranch && currentBranch != branchId) throw Stale();
    }

    private static BusinessException Stale() => new(BusinessErrorCodes.ParticipationStale, "The browser preview route is no longer current.");

    private static (byte[]? Frame, string? SiteOrigin) Validate(BrowserPreviewReport report, bool allowLoopbackOrigins)
    {
        if (report is null || report.PreviewId == Guid.Empty || report.MembershipId == Guid.Empty || report.ReceiverInstanceId == Guid.Empty ||
            report.Generation < 0 || report.Sequence <= 0 || report.BranchId == Guid.Empty || report.WorkspaceRequestId == Guid.Empty ||
            report.State is not ("open" or "closed") || report.Kind is not ("browser" or "web-draft") ||
            string.IsNullOrWhiteSpace(report.Title) || report.Title.Length > 160 || report.Title.Any(char.IsControl) ||
            !IsValidReportAction(report.Action))
            throw Fail.Validation("Invalid browser preview report.");
        if (report.TabEpoch == 0 || (report.TabEpoch is not null && (report.Kind != "browser" || report.State != "open")))
            throw Fail.Validation("Only open tabbed browser previews may carry a positive tab epoch.", "tab_epoch");

        string? normalizedSiteOrigin = null;
        if (report.Kind == "web-draft")
        {
            if (report.SiteOrigin is not null || !IsValidLocalEntryPath(report.Entry))
                throw Fail.Validation("Invalid web draft preview entry.");
        }
        else
        {
            if (IsValidLocalEntryPath(report.Entry))
            {
                if (report.SiteOrigin is not null)
                    throw Fail.Validation("site_origin is only allowed for external site previews.", "site_origin");
            }
            else if (BrowserSitePolicies.TryNormalizeExternalEntry(report.Entry, allowLoopbackOrigins, out var entryOrigin))
            {
                if (report.SiteOrigin is not null)
                {
                    if (!BrowserSitePolicies.TryNormalizeSiteOrigin(report.SiteOrigin, allowLoopbackOrigins, out var declaredOrigin) ||
                        !string.Equals(declaredOrigin, entryOrigin, StringComparison.Ordinal))
                        throw Fail.Validation("site_origin must match the external entry origin.", "site_origin");
                }
                normalizedSiteOrigin = entryOrigin;
            }
            else
            {
                throw Fail.Validation("Invalid browser preview entry.");
            }
        }

        if (report.State == "closed")
        {
            var minimum = report.Kind == "web-draft" ? 0 : 1;
            if (report.FrameBase64 is not null || report.FrameType is not null || report.Action != "close" ||
                report.SourceText is not null || report.SourceTruncated ||
                report.Width is { } width && (width < minimum || width > 1920) ||
                report.Height is { } height && (height < minimum || height > 1080))
                throw Fail.Validation("A closed preview has no frame or source text.");
            return (null, normalizedSiteOrigin);
        }
        if (report.Action == "close") throw Fail.Validation("An open preview cannot report close.");
        if (report.Kind == "browser" && (report.SourceText is not null || report.SourceTruncated) ||
            report.SourceText is null && report.SourceTruncated)
            throw Fail.Validation("Only an open web draft may carry source text and its truncation marker.");
        if (report.SourceText is { } source)
        {
            // A string's UTF-16 length alone is not its wire/storage budget.
            // Reject malformed Unicode rather than counting replacement bytes.
            try
            {
                if (source.Length > MaxSourceTextBytes || SourceEncoding.GetByteCount(source) > MaxSourceTextBytes)
                    throw Fail.Validation("Web draft source exceeds the UTF-8 byte limit.", "source_text");
            }
            catch (EncoderFallbackException) { throw Fail.Validation("Web draft source must be valid UTF-8 text.", "source_text"); }
        }
        if (report.Kind == "web-draft" && report.FrameType is null && report.FrameBase64 is null)
        {
            if (report.SourceText is null || report.Width.GetValueOrDefault() != 0 || report.Height.GetValueOrDefault() != 0)
                throw Fail.Validation("A source-only web draft requires source text and no frame dimensions.");
            return (null, normalizedSiteOrigin);
        }
        if (report.Width is null or < 1 or > 1920 || report.Height is null or < 1 or > 1080 ||
            report.FrameType is not ("image/jpeg" or "image/png") || string.IsNullOrEmpty(report.FrameBase64) ||
            report.FrameBase64.Length > ((MaxFrameBytes + 2) / 3) * 4)
            throw Fail.Validation("Invalid bounded browser preview frame.");
        var bytes = new byte[Math.Min(MaxFrameBytes, ((report.FrameBase64.Length + 3) / 4) * 3)];
        if (!Convert.TryFromBase64String(report.FrameBase64, bytes, out var written) || written == 0 ||
            !ValidateImageBytes(bytes.AsSpan(0, written), report.FrameType, report.Width.Value, report.Height.Value))
            throw Fail.Validation("The browser frame bytes and declared dimensions do not match.");
        return (written == bytes.Length ? bytes : bytes.AsSpan(0, written).ToArray(), normalizedSiteOrigin);
    }

    private static bool IsValidReportAction(string action) => action is
        "open" or "reload" or "click" or "fill" or "scroll" or "snapshot" or "idle" or "close" or
        "navigate" or "back" or "forward" or "hover" or "type" or "press" or "select" or "drag" or "wait" or
        "control_acquired" or "control_released";

    private static bool IsValidLocalEntryPath(string? entry) =>
        ReceiverResourceService.ValidPath(entry) &&
        entry is { Length: <= 240 } &&
        (entry.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || entry.EndsWith(".htm", StringComparison.OrdinalIgnoreCase));

    private static bool ValidateImageBytes(ReadOnlySpan<byte> bytes, string mediaType, int width, int height, int maxBytes = MaxFrameBytes) =>
        bytes.Length > 0 && bytes.Length <= maxBytes &&
        ImageSniffer.Inspect(bytes) is { } image &&
        image.MediaType == mediaType &&
        image.Width == width &&
        image.Height == height &&
        CompleteImageEnvelope(bytes, image.MediaType);

    /// <summary>Bounded framing validation, not a full image decode. Reject a
    /// header-only/truncated image before it reaches the desktop decoder.</summary>
    private static bool CompleteImageEnvelope(ReadOnlySpan<byte> bytes, string mediaType)
    {
        if (mediaType == "image/png")
        {
            var position = 8;
            var hasData = false;
            while (position <= bytes.Length - 12)
            {
                var length = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(position, 4));
                if (length > bytes.Length - position - 12) return false;
                var type = bytes.Slice(position + 4, 4);
                if (position == 8 && (!type.SequenceEqual("IHDR"u8) || length != 13)) return false;
                if (type.SequenceEqual("IDAT"u8) && length > 0) hasData = true;
                position += (int)length + 12;
                if (type.SequenceEqual("IEND"u8)) return length == 0 && hasData && position == bytes.Length;
            }
            return false;
        }

        if (mediaType != "image/jpeg" || bytes.Length < 6 || bytes[^2] != 0xFF || bytes[^1] != 0xD9) return false;
        var offset = 2;
        while (offset < bytes.Length - 2)
        {
            if (bytes[offset++] != 0xFF) return false;
            while (offset < bytes.Length && bytes[offset] == 0xFF) offset++;
            if (offset >= bytes.Length - 2) return false;
            var marker = bytes[offset++];
            if (marker == 0x01 || marker is >= 0xD0 and <= 0xD7) continue;
            if (marker is 0x00 or 0xD8 or 0xD9 || offset + 2 > bytes.Length - 2) return false;
            var length = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset, 2));
            if (length < 2 || length > bytes.Length - offset - 2) return false;
            offset += length;
            if (marker == 0xDA) return offset < bytes.Length - 2; // At least one byte of scan data before EOI.
        }
        return false;
    }
}
