using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

internal static class ConversationReceivers
{
    internal readonly record struct Match(Connector? Connector, string? Reason);

    public static string? ValidateLocalRoot(string? value)
    {
        var path = CommandValidation.OptionalText(value, "local_workspace_root", 500)?.Trim();
        if (string.IsNullOrEmpty(path)) return null;
        WorkspaceBindings.ValidateRequestedPath(path, "local_workspace_root");
        return NormalizeWindowsPath(path) ?? throw Fail.Validation(
            "Choose an absolute Windows directory for this receiver.", "local_workspace_root");
    }

    // The Hub can run on Linux. Parse the enrolled desktop's path independently of the server OS.
    private static string? NormalizeWindowsPath(string path)
    {
        var value = path.Replace('/', '\\');
        var drive = value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] == '\\';
        var unc = value.StartsWith("\\\\", StringComparison.Ordinal);
        if (!drive && !unc) return null;
        var parts = value[(drive ? 3 : 2)..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (unc && parts.Length < 2 || parts.Any(part => part[^1] is '.' or ' ' ||
                part.Any(character => char.IsControl(character) || character is '<' or '>' or ':' or '"' or '|' or '?' or '*')))
            return null;
        return (drive ? char.ToUpperInvariant(value[0]) + ":\\" : "\\\\") + string.Join('\\', parts);
    }

    public static IReadOnlySet<Guid> OnlineConnectors(IDataSession session, Guid[] ids, DateTimeOffset now) =>
        session.QueryNoTracking<ReceiverLease>().Where(lease => ids.Contains(lease.ConnectorId)).ToList()
            .Where(lease => lease.LeaseExpiresAt > now).Select(lease => lease.ConnectorId).ToHashSet();

    public static ConnectorView ViewConnector(Connector connector, string? agentName, int activeTokenCount, bool online) => new()
    {
        ConnectorId = connector.Id,
        AgentId = connector.AgentId,
        AgentName = agentName,
        EntryType = connector.EntryType,
        ProjectAllowlist = connector.ProjectAllowlist.ToArray(),
        Capabilities = connector.Capabilities.ToArray(),
        RevokedAt = connector.RevokedAt,
        LastSeenAt = connector.LastSeenAt,
        ActiveTokenCount = activeTokenCount,
        HarnessName = connector.HarnessName,
        HarnessVersion = connector.HarnessVersion,
        DisplayName = connector.DisplayName,
        LocalWorkspaceRoot = connector.LocalWorkspaceRoot,
        IsReceiverOnline = connector.IsActive && online
    };

    public static List<Connector> Candidates(IDataSession session, Guid agentId) => session.Query<Connector>()
        .Where(connector => connector.AgentId == agentId && connector.RevokedAt == null).ToList();

    public static Match Resolve(Project project, ConversationBranch branch, IReadOnlyList<Connector> candidates, IReadOnlySet<Guid> online)
        => ResolveFolder(branch.WorkspacePath ?? project.Repository, candidates, online);

    private static Match ResolveFolder(string? folder, IReadOnlyList<Connector> candidates, IReadOnlySet<Guid> online)
    {
        if (string.IsNullOrWhiteSpace(folder) || !WorkspaceBindings.IsAbsolutePath(folder)) return new(null, "workspace_required");
        var path = NormalizeWindowsPath(folder);
        if (path is null) return new(null, "no_match");

        var matching = candidates.Where(connector => connector.LocalWorkspaceRoot is { } root &&
            (string.Equals(path, root, StringComparison.OrdinalIgnoreCase) ||
             path.StartsWith(root.EndsWith('\\') ? root : root + '\\', StringComparison.OrdinalIgnoreCase))).ToArray();
        if (matching.Length == 0) return new(null, "no_match");
        var live = matching.Where(item => online.Contains(item.Id)).Take(2).ToArray();
        return live.Length switch
        {
            0 => new(null, "offline"),
            1 => new(live[0], null),
            _ => new(null, "ambiguous")
        };
    }

    internal static Guid? NewBranchConnector(IDataSession session, Project project, ProjectMember member, DateTimeOffset now)
    {
        if (project.ReceiversLocked || !member.ReceiverRoutingAutomatic) return member.ParticipationConnectorId;
        var candidates = Candidates(session, member.AgentId);
        return ResolveFolder(project.Repository, candidates,
            OnlineConnectors(session, candidates.Select(item => item.Id).ToArray(), now)).Connector?.Id;
    }

    public static Match Resolve(CommandContext context, Project project, ProjectMember member, ConversationBranch branch)
    {
        var candidates = Candidates(context.Session, member.AgentId);
        return Resolve(project, branch, candidates, OnlineConnectors(context.Session, candidates.Select(item => item.Id).ToArray(), context.Now));
    }

    public static void PrepareDelivery(CommandContext context, Project project, ConversationBranch branch, IReadOnlyCollection<Guid> recipients)
    {
        if (project.ReceiversLocked || recipients.Count == 0) return;
        var members = context.Session.Query<ProjectMember>().Where(member => member.ProjectId == project.Id &&
            recipients.Contains(member.AgentId)).ToList();
        foreach (var member in members)
        {
            if (member.ReceiverRoutingAutomatic)
            {
                var prev = member.ParticipationConnectorId;
                var match = Resolve(context, project, member, branch);
                if (match.Connector is null) throw Unmatched(member, match.Reason!);
                if (UseConnector(context, project, member, match.Connector, branch.BranchId, branch))
                    EmitChanged(context, member, prev);
                if (branch.BranchId != BranchSessions.BaseBranch(member, project) && !BranchSessions.Supports(context.Session, member))
                    throw new BusinessException(BusinessErrorCodes.ResourceBusy, "接收端尚未确认支持此分支。请等接收端就绪后再发送。");
                continue;
            }

            MemberConnectorWorkspaces.RequireBranchDeliveryReady(context.Session, project, member, branch);
        }
    }

    public static BusinessException Unmatched(ProjectMember member, string reason) => new(
        BusinessErrorCodes.ParticipationConflict, reason switch
        {
            "offline" => "能访问此文件夹的接收端当前离线。",
            "ambiguous" => "多个接收端能访问此文件夹，请在会话中指定一个。",
            "workspace_required" => "请先给此会话选择文件夹，或手动指定接收端。",
            _ => "此文件夹没有匹配的接收端。请检查好友的本机工作目录设置。"
        }, new Dictionary<string, object?> { ["membership_id"] = member.MembershipId, ["reason"] = reason });

    public static bool UseConnector(
        CommandContext context,
        Project project,
        ProjectMember member,
        Connector? next,
        Guid branchId,
        ConversationBranch? branch = null,
        bool allowFailedQueued = false)
    {
        if (member.ParticipationConnectorId == next?.Id) return false;
        RequireUnlocked(project);

        var allRows = context.Session.Query<BranchSession>()
            .Where(item => item.ProjectId == project.Id && item.MembershipId == member.MembershipId)
            .ToList();
        var rows = allRows.Where(item => item.SessionClosedAt == null).ToList();
        var previous = member.ParticipationConnectorId;
        if (previous is { } previousId)
        {
            RequireIdle(context, member, previousId, rows, allowFailedQueued);
            var activeBranch = branch ?? context.Session.Query<ConversationBranch>()
                .SingleOrDefault(item => item.ProjectId == project.Id && item.BranchId == branchId && item.DeletedAt == null);
            MemberConnectorWorkspaces.RememberCurrent(context.Session, project, member, activeBranch, context.Now);
            var baseBranch = BranchSessions.BaseBranch(member, project);
            BranchSessions.Close(context, member, member, baseBranch, RouteSessionCloseReasons.ConnectorChanged);
            foreach (var row in rows) BranchSessions.Close(context, member, row, row.BranchId, RouteSessionCloseReasons.ConnectorChanged);
            var report = context.Session.Query<ReceiverReport>().SingleOrDefault(item => item.ProjectId == project.Id &&
                item.MembershipId == member.MembershipId && item.ConnectorId == previousId);
            if (report is not null && report.StoppedAt is null) CommandService.StopReceiverReports(context, [report]);
            context.Session.Query<Connector>().SingleOrDefault(item => item.Id == previousId)?.RemoveProject(project.Id);
        }

        foreach (var row in allRows)
            row.ResetForConnectorChange(next?.Id, RouteSessionCloseReasons.ConnectorChanged, context.Now);

        member.SelectParticipationConnector(next?.Id);
        member.PinSessionBranch(branchId);
        // A changed endpoint starts a fresh native session on the next delivery. The input cutoff then
        // excludes old deliveries, and old connector credentials lose access before the new input exists.
        member.CloseSession(RouteSessionCloseReasons.ConnectorChanged, context.Now);
        project.TouchVersion();
        next?.AddProject(project.Id);
        return true;
    }

    public static void RequireUnlocked(Project project)
    {
        if (project.ReceiversLocked)
            throw Fail.InvalidTransition("这个群聊的接收端在选定后锁定。");
    }

    public static void EmitChanged(CommandContext context, ProjectMember member, Guid? previousConnectorId = null) =>
        context.EmitFor(member.ProjectId, "membership.receiver_changed", member.AgentId, null, new
        {
            membership_id = member.MembershipId,
            connector_id = member.ParticipationConnectorId,
            previous_connector_id = previousConnectorId,
            automatic = member.ReceiverRoutingAutomatic
        });

    private static void RequireIdle(
        CommandContext context,
        ProjectMember member,
        Guid connectorId,
        IReadOnlyList<BranchSession> branches,
        bool allowFailedQueued)
    {
        var session = context.Session;
        var activeRuns = from run in session.Query<Run>()
            join task in session.Query<TaskItem>() on run.TaskId equals task.Id
            where task.ProjectId == member.ProjectId && run.AgentId == member.AgentId
            select run.ExecutionState;
        if (activeRuns.ToList().Any(RunStateRules.IsActive))
            throw new BusinessException(BusinessErrorCodes.ActiveRunExists, "请先结束该好友在此会话中的执行。");

        var pendingCards = session.Query<Interaction>().Where(item => item.ProjectId == member.ProjectId &&
            item.MembershipId == member.MembershipId && item.RequesterConnectorId == connectorId && item.State == "pending").ToList();
        if (pendingCards.Any(item => item.ExpiresAt > context.Now))
            throw new BusinessException(BusinessErrorCodes.ResourceBusy, "请先处理该接收端待确认的卡片。");

        var report = session.Query<ReceiverReport>().SingleOrDefault(item => item.ProjectId == member.ProjectId &&
            item.MembershipId == member.MembershipId && item.ConnectorId == connectorId);
        var lease = session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
        if (report is null || report.StoppedAt is not null || lease?.IsHeldBy(report.ReceiverInstanceId, context.Now) != true) return;

        var state = ReceiverTurnControls.Read(report);
        var background = session.Query<ReceiverBackgroundTaskRecord>().Any(item => item.ProjectId == member.ProjectId &&
            item.MembershipId == member.MembershipId && item.ConnectorId == connectorId &&
            item.ReceiverInstanceId == report.ReceiverInstanceId && item.Status == ReceiverWorkItemStatuses.Running);
        if (state is null ||
            IsRouteBusy(member, state.Activity, state.Queue, state.ActiveTurn, state.Session, state.Workspace, allowFailedQueued) ||
            background ||
            branches.Any(row => ReceiverTurnControls.ReadBranch(row) is { } branch &&
                IsRouteBusy(row, branch.Activity, branch.Queue, branch.ActiveTurn, branch.Session, branch.Workspace, allowFailedQueued)))
            throw new BusinessException(BusinessErrorCodes.ResourceBusy, "请等当前接收端空闲后再切换。");
    }

    private static bool IsRouteBusy(
        IRouteSession route,
        string activity,
        ReceiverQueueCounts queue,
        ReceiverActiveTurn? turn,
        string sessionState,
        ReceiverWorkspaceReport? reportedWorkspace,
        bool allowFailedQueued)
    {
        if (turn is not null ||
            activity is ReceiverActivities.Responding or ReceiverActivities.WaitingUser ||
            queue.InFlight > 0 ||
            queue.WaitingUser > 0)
            return true;

        if (activity != ReceiverActivities.Queued && queue.Queued <= 0)
            return false;

        if (!allowFailedQueued || sessionState != ReceiverSessionStates.Failed)
            return true;

        return !IsVerifiedFailedWorkspace(route, reportedWorkspace);
    }

    private static bool IsVerifiedFailedWorkspace(IRouteSession route, ReceiverWorkspaceReport? reportedWorkspace)
    {
        if (route.SessionGeneration <= 0 || route.SessionRequestId is not { } requestId)
            return false;
        if (reportedWorkspace is not { State: "failed" } ||
            reportedWorkspace.Generation != route.SessionGeneration ||
            reportedWorkspace.RequestId != requestId)
            return false;
        var receipt = WorkspaceBindings.Receipt(route);
        return receipt is { State: "failed" } &&
            receipt.Generation == route.SessionGeneration &&
            receipt.RequestId == requestId;
    }
}
