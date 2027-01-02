using System.Text.Json;
using System.Text.RegularExpressions;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Mapping;
using HarnessHub.Application.Security;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>Message lookup, action outputs and the receiver projection (docs/contracts/acp-participation.md §6–§8).</summary>
public sealed partial class QueryService
{
    private const int MaxActionOutputs = 50;
    private static readonly Regex ActionIdFormat = new("^e[0-9a-f]{32}$", RegexOptions.CultureInvariant);

    /// <summary>Stored report state outlives DTO changes; read it leniently and fall back to the coarse view.</summary>
    private static readonly JsonSerializerOptions StoredStateOptions = new(HarnessJson.Options)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip
    };

    public async Task<MessageView> GetMessageAsync(
        Guid projectId,
        Guid messageId,
        CancellationToken cancellationToken = default)
    {
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = LoadProject(session, projectId);

        var message = ConversationBranches.VisibleMessages(session)
            .SingleOrDefault(item => item.Id == messageId && item.ProjectId == projectId)
            ?? throw Fail.NotFound("Message");

        var authorName = AuthorNames.Load(session, new[] { message }).Of(message);
        var (replyCount, lastReplyAt) = ReplyStatsOf(LoadReplyStats(session, new[] { message }), message);
        var attachments = LoadAttachments(session, new[] { message });
        var cards = LoadHistoryCards(session, projectId, new[] { message });
        return Projections.ToView(
            message,
            authorName,
            replyCount,
            lastReplyAt,
            AttachmentsOf(attachments, message)) with { DesktopInteraction = cards.GetValueOrDefault(message.Id) };
    }

    public async Task<PageResult<MessageView>> GetMessagesByIdsAsync(
        Guid projectId,
        IReadOnlyList<Guid> messageIds,
        CancellationToken cancellationToken = default)
    {
        if (!accessor.Current.IsAdmin)
            throw Fail.Forbidden("Only the desktop user may batch-read messages by id.");

        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = LoadProject(session, projectId);
        var eventCursor = ProjectEventCursor(session, projectId);
        var ids = (messageIds ?? [])
            .Where(id => id != Guid.Empty)
            .Distinct()
            .Take(MaxActionOutputs)
            .ToArray();
        if (ids.Length == 0)
            return new PageResult<MessageView> { Items = Array.Empty<MessageView>(), EventCursor = eventCursor };

        var rows = ConversationBranches.VisibleMessages(session)
            .Where(item => item.ProjectId == projectId && ids.Contains(item.Id))
            .OrderBy(item => item.CreatedAt)
            .ThenBy(item => item.Id)
            .ToList();
        if (rows.Count == 0)
            return new PageResult<MessageView> { Items = Array.Empty<MessageView>(), EventCursor = eventCursor };

        var names = AuthorNames.Load(session, rows);
        var replyStats = LoadReplyStats(session, rows);
        var attachments = LoadAttachments(session, rows);
        var rootRows = rows.Where(item => item.ParentMessageId == null).ToList();
        var cards = rootRows.Count > 0 ? LoadHistoryCards(session, projectId, rootRows) : null;

        return new PageResult<MessageView>
        {
            Items = rows.Select(m =>
            {
                var (replyCount, lastReplyAt) = ReplyStatsOf(replyStats, m);
                return Projections.ToView(
                    m,
                    names.Of(m),
                    replyCount,
                    lastReplyAt,
                    AttachmentsOf(attachments, m)) with { DesktopInteraction = cards?.GetValueOrDefault(m.Id) };
            }).ToArray(),
            EventCursor = eventCursor
        };
    }

    public async Task<ActionOutputsView> GetActionOutputsAsync(
        Guid projectId,
        string actionId,
        CancellationToken cancellationToken = default)
    {
        if (actionId is null || !ActionIdFormat.IsMatch(actionId))
        {
            throw Fail.Validation("action_id must be 'e' followed by 32 lowercase hex digits.", "action_id");
        }

        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = LoadProject(session, projectId);

        var principal = accessor.Current;
        if (principal.IsAdmin || principal.ConnectorId is null)
        {
            return new ActionOutputsView { ActionId = actionId, Items = Array.Empty<ActionOutputView>() };
        }

        // Range over the (principal_id, idempotency_key) index: ';' is the character after ':'.
        var from = ReceiverKeys.ActionPrefix + actionId + ":";
        var to = ReceiverKeys.ActionPrefix + actionId + ";";
        var principalId = principal.PrincipalId;
        var rows = session.QueryNoTracking<CommandRecord>()
            .Where(record =>
                record.PrincipalId == principalId &&
                string.Compare(record.IdempotencyKey, from) >= 0 &&
                string.Compare(record.IdempotencyKey, to) < 0 &&
                record.ProjectId == projectId &&
                record.EntityKind != null &&
                record.EntityId != null)
            .ToList();

        // One entry per (operation, object): a client_message_id retry under a new key points at the same message.
        var items = rows
            .Select(record => (Record: record, N: ActionOutputs.OutputIndex(record.IdempotencyKey, from)))
            .Where(item => item.N is not null)
            .OrderBy(item => item.N)
            .DistinctBy(item => (item.Record.Operation, item.Record.EntityKind, item.Record.EntityId))
            .Take(MaxActionOutputs)
            .Select(item => new ActionOutputView
            {
                IdempotencyKey = item.Record.IdempotencyKey,
                Operation = item.Record.Operation,
                EntityKind = item.Record.EntityKind!,
                EntityId = item.Record.EntityId!.Value,
                CountsAsReply = ActionOutputs.CountsAsReply(item.Record.Operation),
                CreatedAt = item.Record.CreatedAt
            })
            .ToArray();

        return new ActionOutputsView { ActionId = actionId, Items = items };
    }

    /// <summary>
    /// Attaches each member's receiver report. Only the report of the currently selected connector
    /// counts (revocation has already marked it stopped); the admin and that connector see it all,
    /// other connectors see the coarse state.
    /// </summary>
    private IReadOnlyList<MemberView> AttachReceivers(
        IDataSession session,
        Guid projectId,
        IReadOnlyList<MemberView> members)
    {
        var principal = accessor.Current;
        var scope = session.QueryNoTracking<Project>().Single(project => project.Id == projectId);
        if (principal.IsAdmin)
        {
            var totals = AgentLifetimeCosts.Load(session, members.Select(member => member.AgentId).ToArray());
            var quotas = AgentQuotas.Load(session, members.Select(member => member.AgentId).ToArray(), clock.UtcNow);
            members = members.Select(member => member with { LifetimeCost = totals.GetValueOrDefault(member.AgentId), Quota = quotas.GetValueOrDefault(member.AgentId) }).ToArray();
        }
        var routes = session.QueryNoTracking<ProjectMember>().Where(member => member.ProjectId == projectId).ToDictionary(member => member.MembershipId);
        var snapshots = principal.IsAdmin ? ReceiverRuntimeSnapshots.Load(session, scope,
            routes.Values.Select(route => (route, (IRouteSession)route))) : null;
        members = members.Select(member => routes.TryGetValue(member.MembershipId, out var route) &&
            route.ParticipationConnectorId is not null && (principal.IsAdmin || principal.ConnectorId == route.ParticipationConnectorId)
                ? member with
                {
                    // A receiver can discover the group before the first branch exists. An empty branch ID is not a base session.
                    Workspace = principal.IsAdmin || scope.HasActiveBranch ? WorkspaceBindings.ToView(session, route, scope) : null,
                    HistoricalRuntime = snapshots is null ? null
                        : ReceiverRuntimeSnapshots.Read(route, route, BranchSessions.BaseBranch(route, scope), snapshots)
                }
                : member).ToArray();
        var selected = members
            .Where(member => member.ParticipationConnectorId is not null)
            .ToDictionary(member => member.MembershipId, member => member.ParticipationConnectorId!.Value);
        if (selected.Count == 0)
        {
            return members;
        }

        var membershipIds = selected.Keys.ToArray();
        var reports = session.QueryNoTracking<ReceiverReport>()
            .Where(report => report.ProjectId == projectId && membershipIds.Contains(report.MembershipId))
            .ToList()
            .Where(report => selected[report.MembershipId] == report.ConnectorId)
            .ToDictionary(report => report.MembershipId);
        if (reports.Count == 0)
        {
            return members;
        }

        var connectorIds = reports.Values.Select(report => report.ConnectorId).Distinct().ToArray();
        var leases = session.QueryNoTracking<ReceiverLease>()
            .Where(lease => connectorIds.Contains(lease.ConnectorId))
            .ToDictionary(lease => lease.ConnectorId);

        var now = clock.UtcNow;
        return members
            .Select(member =>
            {
                if (!reports.TryGetValue(member.MembershipId, out var report)) return member;
                var lease = leases.GetValueOrDefault(report.ConnectorId);
                var receiver = ToReceiverView(report, lease, principal, routes[member.MembershipId], now);
                if (principal.IsAdmin || principal.ConnectorId == report.ConnectorId)
                    receiver = receiver with
                    {
                        ActiveTurn = ReceiverTurnControls.Active(routes[member.MembershipId], report, lease, now),
                        TurnStop = report.StoppedAt is null && lease?.IsHeldBy(report.ReceiverInstanceId, now) == true
                            ? ReceiverTurnControls.Latest(session, routes[member.MembershipId], report.ReceiverInstanceId) is { } stop
                                ? ReceiverTurnResumes.View(session, stop, now, principal.IsAdmin) : null
                            : null
                    };
                return member with { Receiver = receiver };
            })
            .ToArray();
    }

    private static ReceiverStatusView ToReceiverView(
        ReceiverReport report,
        ReceiverLease? lease,
        ExecutionPrincipal principal,
        ProjectMember route,
        DateTimeOffset now)
    {
        var holdsLease = lease is not null && lease.ReceiverInstanceId == report.ReceiverInstanceId;
        var expiresAt = holdsLease ? lease!.LeaseExpiresAt : report.ExpiresAt;
        var status = report.StoppedAt is not null
            ? ReceiverStatuses.Stopped
            : holdsLease && now < expiresAt
                ? ReceiverStatuses.Live
                : ReceiverStatuses.Expired;

        if (!principal.IsAdmin && principal.ConnectorId != report.ConnectorId)
        {
            return new ReceiverStatusView { Status = status, Session = report.Session, Activity = report.Activity };
        }

        ReceiverReportCommand? state;
        try
        {
            state = JsonSerializer.Deserialize<ReceiverReportCommand>(report.StateJson, StoredStateOptions);
        }
        catch (JsonException)
        {
            state = null;
        }

        if (state is null)
        {
            return new ReceiverStatusView { Status = status, Session = report.Session, Activity = report.Activity };
        }

        return new ReceiverStatusView
        {
            Status = status,
            InstallationId = report.InstallationId,
            ReceiverInstanceId = report.ReceiverInstanceId,
            InstanceStartedAt = report.InstanceStartedAt,
            ReportedAt = report.ReportedAt,
            ExpiresAt = expiresAt,
            StoppedAt = report.StoppedAt,
            Receiver = state.Receiver,
            Capabilities = state.Capabilities,
            Session = report.Session,
            Activity = report.Activity,
            ActivitySince = state.ActivitySince,
            WaitingInteractionIds = state.WaitingInteractionIds,
            Queue = state.Queue,
            LastReceivedEventSeq = state.LastReceivedEventSeq,
            LastHandledEventSeq = state.LastHandledEventSeq,
            LastOutcome = state.LastOutcome,
            Error = state.Error,
            SteeredInput = principal.IsAdmin && status == ReceiverStatuses.Live && BranchSessions.IsOpen(route) &&
                (route.SessionGeneration == 0 || state.Workspace?.Generation == route.SessionGeneration &&
                    state.Workspace.RequestId == route.SessionRequestId) ? state.SteeredInput : null,
            Runtime = ReceiverRuntimeSnapshots.ReadRuntime(report.RuntimeJson),
            Workspace = state.Workspace
        };
    }
}
