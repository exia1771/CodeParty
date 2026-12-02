using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>Current session state, fenced by the route's latest aggregate report and live lease.</summary>
internal static class BranchSessionProjections
{
    internal sealed record State(Guid InstanceId, DateTimeOffset ReportedAt, string Session, string Activity,
        DateTimeOffset ActivitySince, ReceiverQueueCounts Queue, ReceiverActiveTurn? ActiveTurn,
        IReadOnlyList<Guid> WaitingInteractionIds, ReceiverOutcome? LastOutcome, ReceiverError? Error, ReceiverSteeredInput? SteeredInput);

    public static State? Read(IDataSession session, Project project, ProjectMember member, IRouteSession route, DateTimeOffset now)
    {
        if (!BranchSessions.IsOpen(route) || member.ParticipationConnectorId is not { } connector) return null;
        var report = session.QueryNoTracking<ReceiverReport>().SingleOrDefault(item => item.ProjectId == project.Id &&
            item.MembershipId == member.MembershipId && item.ConnectorId == connector);
        var lease = session.QueryNoTracking<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connector);
        return Read(member, route, report, lease, ReceiverTurnControls.Read(report), now);
    }

    private static State? Read(ProjectMember member, IRouteSession route, ReceiverReport? report, ReceiverLease? lease,
        ReceiverReportCommand? aggregate, DateTimeOffset now)
    {
        if (!BranchSessions.IsOpen(route) || member.ParticipationConnectorId is not { } connector || report?.ConnectorId != connector) return null;
        if (report is null || report.StoppedAt is not null || lease?.IsHeldBy(report.ReceiverInstanceId, now) != true) return null;
        if (aggregate is null) return null;
        if (route is BranchSession row)
        {
            if (member.ScopeBranchId is not null) return null;
            // A missing or ignored element in a newer aggregate report cannot keep an old branch looking idle or busy.
            var element = aggregate.BranchSessions?.SingleOrDefault(item => item.BranchId == row.BranchId &&
                item.Generation == row.SessionGeneration && item.RequestId == row.SessionRequestId);
            var stored = ReceiverTurnControls.ReadBranch(row);
            if (row.ConnectorId != connector || row.ReportInstanceId != report.ReceiverInstanceId ||
                row.ReportedAt != report.ReportedAt || stored is null || element is null ||
                stored.Generation != row.SessionGeneration || stored.RequestId != row.SessionRequestId) return null;
            return new State(report.ReceiverInstanceId, report.ReportedAt, element.Session, element.Activity,
                element.ActivitySince, element.Queue, ReceiverTurnControls.ActiveIn(member, row, report, lease, now),
                element.WaitingInteractionIds, element.LastOutcome, element.Error, element.SteeredInput);
        }
        if (member.ScopeBranchId is { } scope && aggregate.Workspace?.BranchId is { } reportedBranch && reportedBranch != scope)
            return null;
        if (route.SessionGeneration > 0 && (aggregate.Workspace?.Generation != route.SessionGeneration ||
            aggregate.Workspace.RequestId != route.SessionRequestId)) return null;
        return new State(report.ReceiverInstanceId, report.ReportedAt, aggregate.Session, aggregate.Activity,
            aggregate.ActivitySince, aggregate.Queue, ReceiverTurnControls.Active(member, report, lease, now),
            aggregate.WaitingInteractionIds, aggregate.LastOutcome, aggregate.Error, aggregate.SteeredInput);
    }

    public static IQueryable<ReceiverBackgroundTaskRecord> CurrentRunningBackgroundTasks(IDataSession session) =>
        from task in session.QueryNoTracking<ReceiverBackgroundTaskRecord>()
        join work in session.QueryNoTracking<ReceiverWorkState>()
            on new { task.ProjectId, task.MembershipId, task.BranchId, task.ConnectorId, task.ReceiverInstanceId, task.Generation, task.SessionKey }
            equals new { work.ProjectId, work.MembershipId, work.BranchId, work.ConnectorId, work.ReceiverInstanceId, work.Generation, work.SessionKey }
        where task.Status == ReceiverWorkItemStatuses.Running
        select task;

    public static bool BackgroundRunning(IDataSession session, Project project, ProjectMember member, IRouteSession route, State state)
    {
        var branchId = BranchSessions.BranchOf(route, project);
        return CurrentRunningBackgroundTasks(session).Any(item => item.ProjectId == project.Id &&
            item.MembershipId == member.MembershipId && item.BranchId == branchId && item.ConnectorId == member.ParticipationConnectorId &&
            item.ReceiverInstanceId == state.InstanceId && item.Generation == route.SessionGeneration);
    }

    public static bool HasModelSwitchWork(IDataSession session, Guid connectorId, ReceiverLease? lease,
        ReceiverModelSelection? desired, DateTimeOffset now)
    {
        if (lease is null || !lease.IsHeldBy(lease.ReceiverInstanceId, now)) return false;
        var routes = (from member in session.QueryNoTracking<ProjectMember>()
                      join project in session.QueryNoTracking<Project>() on member.ProjectId equals project.Id
                      join report in session.QueryNoTracking<ReceiverReport>() on member.MembershipId equals report.MembershipId
                      where member.ParticipationConnectorId == connectorId && project.ArchivedAt == null &&
                          report.ConnectorId == connectorId && report.ReceiverInstanceId == lease.ReceiverInstanceId &&
                          report.StoppedAt == null
                      select new { Member = member, Project = project, Report = report }).ToArray();
        var branchRows = session.QueryNoTracking<BranchSession>()
            .Where(row => row.ConnectorId == connectorId && row.SessionClosedAt == null)
            .ToLookup(row => row.MembershipId);
        HashSet<(Guid ProjectId, Guid MembershipId, Guid BranchId, long Generation)>? background = null;
        foreach (var item in routes)
        {
            var aggregate = ReceiverTurnControls.Read(item.Report);
            if (HasWork(item.Member) || branchRows[item.Member.MembershipId].Any(HasWork)) return true;

            bool HasWork(IRouteSession route)
            {
                var state = Read(item.Member, route, item.Report, lease, aggregate, now);
                if (state is null) return false;
                if (state.ActiveTurn is not null || state.Activity is ReceiverActivities.Responding or ReceiverActivities.WaitingUser ||
                    state.Queue is { InFlight: > 0 } or { WaitingUser: > 0 } || state.WaitingInteractionIds.Count > 0)
                    return true;
                if (state.Activity == ReceiverActivities.Queued || state.Queue is { Queued: > 0 })
                {
                    var failed = state.Session == ReceiverSessionStates.Failed ||
                        WorkspaceBindings.Receipt(route) is { State: "failed" } workspace &&
                            workspace.Generation == route.SessionGeneration && workspace.RequestId == route.SessionRequestId ||
                        RouteModelSettingsRules.HasFailedReceipt(session, item.Member, BranchSessions.BranchOf(route, item.Project),
                            state.InstanceId, route.SessionGeneration, desired);
                    if (!failed) return true;
                }
                background ??= CurrentRunningBackgroundTasks(session)
                    .Where(task => task.ConnectorId == connectorId && task.ReceiverInstanceId == lease.ReceiverInstanceId)
                    .Select(task => new { task.ProjectId, task.MembershipId, task.BranchId, task.Generation })
                    .AsEnumerable().Select(task => (task.ProjectId, task.MembershipId, task.BranchId, task.Generation)).ToHashSet();
                return background.Contains((item.Project.Id, item.Member.MembershipId,
                    BranchSessions.BranchOf(route, item.Project), route.SessionGeneration));
            }
        }
        return false;
    }

    public static bool Idle(IDataSession session, Project project, ProjectMember member, IRouteSession route, State? state,
        bool? hasBackground = null, bool? hasPending = null)
    {
        if (state is null || state.Session != ReceiverSessionStates.Ready || state.Activity != ReceiverActivities.Idle ||
            state.ActiveTurn is not null || state.Queue is not { Queued: 0, InFlight: 0, WaitingUser: 0, Failed: 0, Unknown: 0 } ||
            state.WaitingInteractionIds.Count > 0 || (hasBackground ?? BackgroundRunning(session, project, member, route, state))) return false;
        var receipt = WorkspaceBindings.Receipt(route);
        if (route.SessionGeneration > 0 && (receipt is not { State: "ready" } || receipt.Generation != route.SessionGeneration ||
            receipt.RequestId != route.SessionRequestId)) return false;
        var branchId = BranchSessions.BranchOf(route, project);
        return !(hasPending ?? (from card in session.QueryNoTracking<Interaction>()
                 join message in session.QueryNoTracking<Message>() on card.MessageId equals message.Id
                 where card.ProjectId == project.Id && card.MembershipId == member.MembershipId &&
                     card.RequesterConnectorId == member.ParticipationConnectorId && card.State == "pending" && message.BranchId == branchId
                 select card.Id).Any());
    }

    public static DateTimeOffset? IdleDeadline(IDataSession session, Project project, ProjectMember member, IRouteSession route,
        State? state, DateTimeOffset now, bool? supportsBranches = null, bool? isIdle = null)
    {
        var branchId = BranchSessions.BranchOf(route, project);
        if (route.SessionGeneration == 0 || !(supportsBranches ?? BranchSessions.Supports(session, member)) ||
            BranchPresence.IsForeground(project.Id, branchId) || !(isIdle ?? Idle(session, project, member, route, state))) return null;
        var since = route.SessionActivityAt ?? state!.ActivitySince;
        if (state!.ActivitySince > since) since = state.ActivitySince;
        if (BranchPresence.BackgroundSince(project.Id, branchId) is { } background && background > since) since = background;
        return since.AddMinutes(project.IdleCloseMinutes);
    }

    public static BranchSessionListView List(IDataSession session, Project project, DateTimeOffset now, bool includeDesktopDetails = false)
    {
        var members = session.QueryNoTracking<ProjectMember>().Where(item => item.ProjectId == project.Id && item.ParticipationConnectorId != null).ToList();
        var agentIds = members.Select(item => item.AgentId).ToArray();
        var names = session.QueryNoTracking<Agent>().Where(item => agentIds.Contains(item.Id) && !item.Archived)
            .Select(item => new { item.Id, item.Name }).ToList().ToDictionary(item => item.Id, item => item.Name);
        var rows = session.QueryNoTracking<BranchSession>().Where(item => item.ProjectId == project.Id).ToList()
            .ToLookup(item => item.MembershipId);
        var snapshots = includeDesktopDetails ? ReceiverRuntimeSnapshots.Load(session, project,
            members.SelectMany(member => rows[member.MembershipId].Cast<IRouteSession>().Prepend(member).Select(route => (member, route)))) : null;
        var reports = session.QueryNoTracking<ReceiverReport>().Where(item => item.ProjectId == project.Id).ToList()
            .ToDictionary(item => item.MembershipId);
        var states = reports.ToDictionary(item => item.Key, item => ReceiverTurnControls.Read(item.Value));
        var connectorIds = members.Select(item => item.ParticipationConnectorId!.Value).Distinct().ToArray();
        var leases = session.QueryNoTracking<ReceiverLease>().Where(item => connectorIds.Contains(item.ConnectorId))
            .ToDictionary(item => item.ConnectorId);
        var background = CurrentRunningBackgroundTasks(session).Where(item => item.ProjectId == project.Id).ToList();
        var pending = (from card in session.QueryNoTracking<Interaction>()
                       join message in session.QueryNoTracking<Message>() on card.MessageId equals message.Id
                       where card.ProjectId == project.Id && card.State == "pending"
                       select new { card.MembershipId, card.RequesterConnectorId, message.BranchId }).ToList()
            .Select(item => (item.MembershipId, item.RequesterConnectorId, item.BranchId)).ToHashSet();
        var stops = session.QueryNoTracking<ReceiverTurnStop>().Where(item => item.ProjectId == project.Id).ToList()
            .ToLookup(item => item.MembershipId);
        var items = new List<BranchSessionView>();
        var unsupported = new List<Guid>();
        foreach (var member in members.Where(item => names.ContainsKey(item.AgentId)))
        {
            var report = reports.GetValueOrDefault(member.MembershipId);
            var aggregate = states.GetValueOrDefault(member.MembershipId);
            var lease = leases.GetValueOrDefault(member.ParticipationConnectorId!.Value);
            bool Supported(string key) => aggregate?.Capabilities.TryGetValue(key, out var capability) == true && capability.State == ReceiverCapabilityStates.Supported;
            var supports = report?.ConnectorId == member.ParticipationConnectorId && Supported(ReceiverCapabilityKeys.BranchSessions) &&
                Supported(ReceiverCapabilityKeys.ConversationBranches) && Supported(ReceiverCapabilityKeys.WorkspaceSessions);
            if (!supports && member.ScopeBranchId is null) unsupported.Add(member.MembershipId);
            items.Add(View(session, project, member, member, true, names[member.AgentId], now, report, lease, aggregate, supports, includeDesktopDetails, snapshots, background, pending, stops[member.MembershipId]));
            if (member.ScopeBranchId is not null) continue;
            // A capability downgrade can move the base identity onto a historical
            // branch row. Keep that row's history, but expose the authoritative base only.
            foreach (var row in rows[member.MembershipId].Where(item => item.BranchId != BranchSessions.BaseBranch(member, project)))
                items.Add(View(session, project, member, row, false, names[member.AgentId], now, report, lease, aggregate, supports, includeDesktopDetails, snapshots, background, pending, stops[member.MembershipId]));
        }
        return new BranchSessionListView { ProjectId = project.Id, UnsupportedMembershipIds = unsupported,
            Items = items.OrderBy(item => item.BranchId).ThenBy(item => item.AgentName, StringComparer.CurrentCulture).ToArray() };
    }

    private static BranchSessionView View(IDataSession session, Project project, ProjectMember member, IRouteSession route,
        bool isBase, string name, DateTimeOffset now, ReceiverReport? report, ReceiverLease? lease, ReceiverReportCommand? aggregate, bool supportsBranches, bool includeDesktopDetails,
        IReadOnlyDictionary<ReceiverRuntimeSnapshots.Key, ReceiverRuntimeSnapshot>? snapshots,
        IReadOnlyList<ReceiverBackgroundTaskRecord> background, IReadOnlySet<(Guid, Guid, Guid)> pending, IEnumerable<ReceiverTurnStop> stops)
    {
        var branch = BranchSessions.BranchOf(route, project);
        var state = Read(member, route, report, lease, aggregate, now);
        var stop = state is null ? null : stops.Where(item => item.ConnectorId == member.ParticipationConnectorId &&
            item.ReceiverInstanceId == state.InstanceId && item.Generation == route.SessionGeneration && item.BranchId == (isBase ? null : (Guid?)branch))
            .OrderByDescending(item => item.Id).FirstOrDefault();
        var hasBackground = state is not null && background.Any(item => item.MembershipId == member.MembershipId && item.BranchId == branch &&
            item.ConnectorId == member.ParticipationConnectorId && item.ReceiverInstanceId == state.InstanceId && item.Generation == route.SessionGeneration);
        var idle = Idle(session, project, member, route, state, hasBackground,
            pending.Contains((member.MembershipId, member.ParticipationConnectorId!.Value, branch)));
        var modelUnavailable = includeDesktopDetails && state is
            { Activity: ReceiverActivities.Queued, ActiveTurn: null,
                Queue: { Queued: > 0, InFlight: 0, WaitingUser: 0 }, WaitingInteractionIds.Count: 0 } &&
            RouteModelSettingsRules.View(session, member, branch, now, includeReceiverBusy: false) is
            { Online: true, Receipt.State: "failed" };
        return new BranchSessionView
        {
            BranchId = branch, AgentId = member.AgentId, AgentName = name, MembershipId = member.MembershipId, IsBase = isBase,
            State = BranchSessions.IsOpen(route) ? "open" : "closed", CloseReason = route.SessionCloseReason,
            Workspace = WorkspaceBindings.ToView(session, member, route, project),
            Foreground = BranchPresence.IsForeground(project.Id, branch), IdleDeadlineAt = IdleDeadline(session, project, member, route, state, now, supportsBranches, idle),
            ConnectorId = member.ParticipationConnectorId, ReceiverInstanceId = state?.InstanceId,
            Session = state?.Session, Activity = modelUnavailable ? ReceiverActivities.Blocked : state?.Activity,
            ActivitySince = state?.ActivitySince, Queue = state?.Queue,
            ActiveTurn = state?.ActiveTurn, WaitingInteractionIds = state?.WaitingInteractionIds, ReportedAt = state?.ReportedAt,
            LastOutcome = includeDesktopDetails ? state?.LastOutcome : null,
            Error = modelUnavailable ? new ReceiverError { Code = BranchSessionView.ModelUnavailableErrorCode, At = state!.ActivitySince }
                : includeDesktopDetails ? state?.Error : null,
            SteeredInput = includeDesktopDetails ? state?.SteeredInput : null,
            Runtime = includeDesktopDetails && state is not null
                ? ReceiverRuntimeSnapshots.ReadRuntime(route is BranchSession row ? row.RuntimeJson : report?.RuntimeJson) : null,
            HistoricalRuntime = snapshots is null ? null : ReceiverRuntimeSnapshots.Read(member, route, branch, snapshots),
            TurnStop = stop is null ? null : ReceiverTurnResumes.View(session, stop, now, isAdmin: true)
        };
    }

    public static BranchSessionSummaryView Summary(BranchSessionListView list, Guid branch, IReadOnlyList<ReceiverBackgroundTaskRecord> background)
    {
        var here = list.Items.Where(item => item.BranchId == branch).ToList();
        var open = here.Where(item => item.State == "open").ToList();
        var running = open.Where(item => item.Workspace.State != "failed" && (item.Activity is ReceiverActivities.Responding or ReceiverActivities.WaitingUser or ReceiverActivities.Queued ||
            item.ActiveTurn is not null || item.Queue is { } queue && (queue.Queued > 0 || queue.InFlight > 0 || queue.WaitingUser > 0)))
            .Select(item => item.MembershipId).ToHashSet();
        foreach (var item in open.Where(item => item.ReceiverInstanceId is not null && item.Workspace.State != "failed"))
        {
            if (background.Any(task => task.BranchId == branch &&
                task.MembershipId == item.MembershipId && task.ConnectorId == item.ConnectorId && task.ReceiverInstanceId == item.ReceiverInstanceId &&
                task.Generation == item.Workspace.Generation && task.Status == ReceiverWorkItemStatuses.Running)) running.Add(item.MembershipId);
        }
        var unsupported = list.UnsupportedMembershipIds.Count(id => list.Items.Any(item => item.MembershipId == id && item.IsBase && item.BranchId != branch));
        return new BranchSessionSummaryView { OpenMembers = open.Select(item => item.MembershipId).Distinct().Count(), RunningMembers = running.Count,
            IdleDeadlineAt = open.Select(item => item.IdleDeadlineAt).Min(), UnsupportedMembers = unsupported };
    }
}
