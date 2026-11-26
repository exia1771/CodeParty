using System.Buffers.Binary;
using System.Text;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Attachments;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Membership;
using HarnessHub.Application.Security;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>Bounded, transient desktop observation of an actual Receiver-owned browser.
/// Frames and draft source never enter SQLite, event logs, chat, or a Harness query tool.</summary>
public sealed class BrowserPreviewService(IDataSessionFactory sessions, IPrincipalAccessor accessor,
    IConnectorAuthenticator authenticator, IClock clock) : IBrowserPreviewService
{
    public const int MaxFrameBytes = 768 * 1024;
    public const int MaxSourceTextBytes = 64 * 1024;
    // 1 MiB frame base64 plus 64 KiB of source (up to six bytes per
    // JSON-escaped source byte) and bounded metadata.
    public const int MaxReportBodyBytes = 1536 * 1024;
    private const int MaxPreviews = 64;
    private const int MaxPerRoute = 4;
    private const int MaxClosedTombstones = 128;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    private static readonly Encoding SourceEncoding = new UTF8Encoding(false, true);
    private readonly object gate = new();
    private readonly Dictionary<Guid, StoredFrame> frames = [];

    private sealed record StoredFrame(Guid ProjectId, Guid ConnectorId, Guid AccessTokenId, Guid ReceiverInstanceId,
        long Generation, Guid? WorkspaceRequestId, bool Closed, BrowserPreviewView View, string? FrameType, string? FrameBase64,
        string? SourceText, bool SourceTruncated);

    public async Task<BrowserPreviewReportResult> ReportAsync(Guid projectId, BrowserPreviewReport report,
        CancellationToken cancellationToken = default)
    {
        var principal = await authenticator.RevalidateAsync(accessor.Current, cancellationToken);
        if (principal.Kind != PrincipalKind.Connector || principal.ConnectorId is not { } connectorId ||
            principal.AgentId is not { } actorId || principal.TokenId is not { } tokenId)
            throw Fail.Forbidden("Only the selected receiver may report a browser preview.");
        if (!principal.CanAccess(projectId)) throw Fail.NotFound("Project");
        Validate(report);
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
                if (previous.Closed || report.Sequence <= previous.View.Sequence)
                    return new BrowserPreviewReportResult(false, previous.View.Sequence);
            }
            else if (report.State == "open")
            {
                // A replaced generation/instance/credential no longer owns one
                // of this route's live slots. A different still-authorized token
                // may have its own preview, but cannot update another token's ID.
                foreach (var key in frames.Where(pair => !pair.Value.Closed && pair.Value.ProjectId == projectId &&
                    pair.Value.View.BranchId == branchId && pair.Value.View.MembershipId == member.MembershipId &&
                    (pair.Value.ConnectorId != connectorId || pair.Value.ReceiverInstanceId != report.ReceiverInstanceId ||
                     pair.Value.Generation != report.Generation || pair.Value.WorkspaceRequestId != report.WorkspaceRequestId ||
                     !TokenUsable(session, pair.Value.ConnectorId, pair.Value.AccessTokenId, now)))
                    .Select(pair => pair.Key).ToArray()) frames.Remove(key);
                // Only the (uncommon) capacity path scans unrelated frames against
                // current database state. Normal frame updates stay bounded/O(1).
                if (frames.Values.Count(item => !item.Closed) >= MaxPreviews)
                    foreach (var key in frames.Where(pair => !pair.Value.Closed && !IsCurrent(session, pair.Value, now))
                        .Select(pair => pair.Key).ToArray()) frames.Remove(key);
                if (frames.Values.Count(item => !item.Closed) >= MaxPreviews || frames.Values.Count(item => !item.Closed &&
                    item.ProjectId == projectId && item.View.BranchId == branchId && item.View.MembershipId == member.MembershipId) >= MaxPerRoute)
                    throw new BusinessException(BusinessErrorCodes.ResourceBusy, "Too many live browser previews.");
            }

            var view = new BrowserPreviewView
            {
                PreviewId = report.PreviewId, MembershipId = member.MembershipId, AgentId = member.AgentId,
                Kind = report.Kind, AgentName = agentName, BranchId = branchId, Sequence = report.Sequence, Title = report.Title,
                // A source-only draft replaces, rather than silently retaining,
                // the old rendered frame. Its list projection has no dimensions.
                Entry = report.Entry, Width = report.Width ?? (report.State == "closed" ? previous?.View.Width : null) ?? 0,
                Height = report.Height ?? (report.State == "closed" ? previous?.View.Height : null) ?? 0,
                Action = report.Action, UpdatedAt = now
            };
            frames[report.PreviewId] = new(projectId, connectorId, tokenId, report.ReceiverInstanceId,
                report.Generation, report.WorkspaceRequestId, report.State == "closed", view, report.FrameType, report.FrameBase64,
                report.SourceText, report.SourceTruncated);
            // A close may arrive before a delayed/lost first open. Retain a
            // terminal tombstone even then; it contains no frame and never
            // consumes a live slot. Bound this independent metadata cache too.
            if (report.State == "closed")
                foreach (var key in frames.Where(pair => pair.Value.Closed && pair.Key != report.PreviewId)
                    .OrderByDescending(pair => pair.Value.View.UpdatedAt).Skip(MaxClosedTombstones - 1)
                    .Select(pair => pair.Key).ToArray()) frames.Remove(key);
            return new BrowserPreviewReportResult(true, view.Sequence);
        }
    }

    public async Task<IReadOnlyList<BrowserPreviewView>> ListAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken = default)
    {
        if (!accessor.Current.IsAdmin) throw Fail.Forbidden("Only the desktop user may view browser previews.");
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        RequireBranch(session, projectId, branchId);
        StoredFrame[] snapshot;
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
        StoredFrame? item;
        var now = clock.UtcNow;
        lock (gate)
        {
            Prune(now);
            frames.TryGetValue(previewId, out item);
        }
        if (item is null || item.Closed || item.ProjectId != projectId || item.View.BranchId != branchId || !IsCurrent(session, item, now)) return null;
        var newer = item.View.Sequence > afterSequence;
        return new BrowserPreviewFrameView(item.View, newer ? item.FrameType : null, newer ? item.FrameBase64 : null)
        {
            SourceText = newer ? item.SourceText : null,
            SourceTruncated = newer && item.SourceTruncated
        };
    }

    private bool IsCurrent(IDataSession session, StoredFrame item, DateTimeOffset now)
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
        foreach (var key in frames.Where(pair => now - pair.Value.View.UpdatedAt >= Lifetime).Select(pair => pair.Key).ToArray()) frames.Remove(key);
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

    private static void Validate(BrowserPreviewReport report)
    {
        if (report is null || report.PreviewId == Guid.Empty || report.MembershipId == Guid.Empty || report.ReceiverInstanceId == Guid.Empty ||
            report.Generation < 0 || report.Sequence <= 0 || report.BranchId == Guid.Empty || report.WorkspaceRequestId == Guid.Empty ||
            report.State is not ("open" or "closed") || report.Kind is not ("browser" or "web-draft") ||
            string.IsNullOrWhiteSpace(report.Title) || report.Title.Length > 160 || report.Title.Any(char.IsControl) ||
            !ReceiverResourceService.ValidPath(report.Entry) || report.Entry.Length > 240 ||
            !(report.Entry.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || report.Entry.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)) ||
            report.Action is not ("open" or "reload" or "click" or "fill" or "scroll" or "snapshot" or "idle" or "close"))
            throw Fail.Validation("Invalid browser preview report.");
        if (report.State == "closed")
        {
            var minimum = report.Kind == "web-draft" ? 0 : 1;
            if (report.FrameBase64 is not null || report.FrameType is not null || report.Action != "close" ||
                report.SourceText is not null || report.SourceTruncated ||
                report.Width is { } width && (width < minimum || width > 1920) ||
                report.Height is { } height && (height < minimum || height > 1080))
                throw Fail.Validation("A closed preview has no frame or source text.");
            return;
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
            return;
        }
        if (report.Width is null or < 1 or > 1920 || report.Height is null or < 1 or > 1080 ||
            report.FrameType is not ("image/jpeg" or "image/png") || string.IsNullOrEmpty(report.FrameBase64) ||
            report.FrameBase64.Length > ((MaxFrameBytes + 2) / 3) * 4)
            throw Fail.Validation("Invalid bounded browser preview frame.");
        var bytes = new byte[Math.Min(MaxFrameBytes, ((report.FrameBase64.Length + 3) / 4) * 3)];
        if (!Convert.TryFromBase64String(report.FrameBase64, bytes, out var written) || written == 0 ||
            ImageSniffer.Inspect(bytes.AsSpan(0, written)) is not { } image || image.MediaType != report.FrameType ||
            image.Width != report.Width || image.Height != report.Height || !CompleteImageEnvelope(bytes.AsSpan(0, written), image.MediaType))
            throw Fail.Validation("The browser frame bytes and declared dimensions do not match.");
    }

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
