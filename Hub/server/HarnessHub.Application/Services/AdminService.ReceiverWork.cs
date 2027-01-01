using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    /// <summary>receiver-work.md §5: desktop only; current=false marks a last-known snapshot of a route that has since moved on.</summary>
    public async Task<ReceiverWorkListView> GetReceiverWorkAsync(Guid projectId, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        LoadLiveProject(session, projectId);
        // conversation-branches.md §8: only the active branch's rows; other branches keep theirs for a later switch back.
        var activeBranchId = session.QueryNoTracking<Project>().Where(item => item.Id == projectId).Select(item => item.ActiveBranchId).Single();
        return ReadReceiverWork(session, projectId, activeBranchId);
    }

    /// <summary>receiver-background-tasks.md §5: the same view for one non-deleted branch (e.g. the one the desktop is browsing).</summary>
    public async Task<ReceiverWorkListView> GetBranchReceiverWorkAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        LoadLiveProject(session, projectId);
        RequireBranch(session, projectId, branchId);
        return ReadReceiverWork(session, projectId, branchId);
    }

    /// <summary>receiver-background-tasks.md §5: one branch's recorded tasks; live running first, then newest started first.</summary>
    public async Task<BackgroundTaskListView> GetBackgroundTasksAsync(Guid projectId, Guid? branchId, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        LoadLiveProject(session, projectId);
        var targetBranchId = branchId ??
            session.QueryNoTracking<Project>().Where(item => item.Id == projectId).Select(item => item.ActiveBranchId).Single();
        RequireBranch(session, projectId, targetBranchId);

        var rows = session.QueryNoTracking<ReceiverBackgroundTaskRecord>()
            .Where(item => item.ProjectId == projectId && item.BranchId == targetBranchId).ToList();
        if (rows.Count == 0)
            return new BackgroundTaskListView { ProjectId = projectId, BranchId = targetBranchId, Items = Array.Empty<BackgroundTaskView>() };
        cancellationToken.ThrowIfCancellationRequested();
        var routes = RouteLiveness.Load(session, projectId, rows.Select(item => item.MembershipId),
            rows.Select(item => item.ConnectorId), [targetBranchId], clock.UtcNow);
        var sessionKeys = CurrentSessionKeys(session, projectId, [targetBranchId]);

        var items = new List<BackgroundTaskView>(rows.Count);
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (routes.AgentOf(row.MembershipId) is not { } agent) continue;
            var task = ReceiverWorkRules.ReadTask(row.TaskJson);
            if (task is null) continue;
            items.Add(new BackgroundTaskView
            {
                AgentId = agent.Id, AgentName = agent.Name, MembershipId = row.MembershipId, BranchId = row.BranchId,
                SessionKey = row.SessionKey, ReceivedAt = row.ReceivedAt, Live = IsLive(routes, sessionKeys, row),
                Task = task with { Operations = null }
            });
        }

        return new BackgroundTaskListView
        {
            ProjectId = projectId,
            BranchId = targetBranchId,
            Items = items
                .OrderByDescending(item => item.Live && item.Task.Status == ReceiverWorkItemStatuses.Running)
                .ThenByDescending(item => item.Task.StartedAt)
                .ThenByDescending(item => item.Task.UpdatedAt)
                .ThenBy(item => item.MembershipId)
                .ThenBy(item => item.Task.Id, StringComparer.Ordinal)
                .ToArray()
        };
    }

    public async Task<BackgroundTaskHistoryView> GetBackgroundTaskHistoryAsync(Guid projectId, Guid branchId, Guid membershipId,
        string sessionKey, string taskId, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        LoadLiveProject(session, projectId);
        RequireBranch(session, projectId, branchId);
        var row = session.QueryNoTracking<ReceiverBackgroundTaskRecord>()
            .SingleOrDefault(item => item.ProjectId == projectId && item.BranchId == branchId &&
                item.MembershipId == membershipId && item.SessionKey == sessionKey && item.TaskId == taskId &&
                item.Kind == ReceiverBackgroundTaskKinds.Subagent);
        if (row is null || ReceiverWorkRules.ReadTask(row.TaskJson) is not { } task)
            throw Fail.NotFound("Background helper");
        return new BackgroundTaskHistoryView { Operations = task.Operations };
    }

    /// <summary>
    /// receiver-background-tasks.md §6: every non-deleted branch; the first field (title → detail → result →
    /// latest_activity → agent_label) containing the query; newest started first, at most 100 hits.
    /// </summary>
    public async Task<BackgroundTaskSearchResult> SearchBackgroundTasksAsync(Guid projectId, string query, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        SearchText.ValidateQuery(query);
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        LoadLiveProject(session, projectId);
        var branchIds = session.QueryNoTracking<ConversationBranch>()
            .Where(item => item.ProjectId == projectId && item.DeletedAt == null).Select(item => item.BranchId).ToArray();
        var normalized = SearchText.FoldAscii(query);

        // task_json escapes text, so matching happens on the deserialized fields; rows stream newest first and
        // reading stops as soon as one hit beyond the limit proves the result is truncated.
        var hits = new List<(ReceiverBackgroundTaskRecord Row, ReceiverBackgroundTask Task, string Field, string Text)>();
        var truncated = false;
        foreach (var row in session.QueryNoTracking<ReceiverBackgroundTaskRecord>()
                     .Where(item => item.ProjectId == projectId && branchIds.Contains(item.BranchId))
                     .OrderByDescending(item => item.StartedAt).ThenByDescending(item => item.Id).AsEnumerable())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var task = ReceiverWorkRules.ReadTask(row.TaskJson);
            if (task is null || FirstMatch(task, normalized) is not { } match) continue;
            if (hits.Count == ReceiverBackgroundTaskLimits.MaxSearchHits) { truncated = true; break; }
            hits.Add((row, task, match.Field, match.Text));
        }
        if (hits.Count == 0) return new BackgroundTaskSearchResult { Items = Array.Empty<BackgroundTaskSearchHitView>(), Truncated = truncated };

        cancellationToken.ThrowIfCancellationRequested();
        var hitBranchIds = hits.Select(item => item.Row.BranchId).Distinct().ToArray();
        var routes = RouteLiveness.Load(session, projectId, hits.Select(item => item.Row.MembershipId),
            hits.Select(item => item.Row.ConnectorId), hitBranchIds, clock.UtcNow);
        var sessionKeys = CurrentSessionKeys(session, projectId, hitBranchIds);
        var items = new List<BackgroundTaskSearchHitView>(hits.Count);
        foreach (var (row, task, field, text) in hits)
        {
            if (routes.AgentOf(row.MembershipId) is not { } agent) continue;
            var (excerpt, start) = SearchText.Excerpt(text, normalized);
            items.Add(new BackgroundTaskSearchHitView
            {
                AgentId = agent.Id, AgentName = agent.Name, MembershipId = row.MembershipId, BranchId = row.BranchId,
                SessionKey = row.SessionKey, TaskId = task.Id, Kind = task.Kind, Title = task.Title, Status = task.Status,
                Live = IsLive(routes, sessionKeys, row), StartedAt = task.StartedAt, Field = field, Excerpt = excerpt,
                MatchStart = start, MatchLength = query.Length
            });
        }
        return new BackgroundTaskSearchResult { Items = items, Truncated = truncated };
    }

    private static (string Field, string Text)? FirstMatch(ReceiverBackgroundTask task, string normalized)
    {
        foreach (var (field, text) in new[]
        {
            (BackgroundTaskSearchFields.Title, task.Title), (BackgroundTaskSearchFields.Detail, task.Detail),
            (BackgroundTaskSearchFields.Result, task.Result), (BackgroundTaskSearchFields.LatestActivity, task.LatestActivity),
            (BackgroundTaskSearchFields.AgentLabel, task.AgentLabel)
        })
            if (SearchText.Contains(text, normalized)) return (field, text!);
        return null;
    }

    private ReceiverWorkListView ReadReceiverWork(IDataSession session, Guid projectId, Guid branchId)
    {
        var rows = session.QueryNoTracking<ReceiverWorkState>()
            .Where(item => item.ProjectId == projectId && item.BranchId == branchId).ToList();
        if (rows.Count == 0) return new ReceiverWorkListView { ProjectId = projectId, Items = Array.Empty<ReceiverWorkView>() };

        var routes = RouteLiveness.Load(session, projectId, rows.Select(item => item.MembershipId),
            rows.Select(item => item.ConnectorId), [branchId], clock.UtcNow);
        var items = new List<ReceiverWorkView>(rows.Count);
        foreach (var row in rows)
        {
            if (routes.AgentOf(row.MembershipId) is not { } agent) continue;
            var snapshot = ReceiverWorkRules.Read(row.SnapshotJson);
            if (snapshot is null) continue;
            items.Add(new ReceiverWorkView
            {
                AgentId = agent.Id, AgentName = agent.Name, MembershipId = row.MembershipId, SessionKey = row.SessionKey,
                Revision = row.Revision, ReceivedAt = row.ReceivedAt,
                Current = routes.IsCurrent(row.MembershipId, row.BranchId, row.ConnectorId, row.ReceiverInstanceId, row.Generation),
                Snapshot = snapshot, BranchId = row.BranchId
            });
        }

        return new ReceiverWorkListView
        {
            ProjectId = projectId,
            Items = items.OrderBy(item => item.AgentName, StringComparer.CurrentCulture).ThenBy(item => item.MembershipId).ToArray()
        };
    }

    private static ConversationBranch RequireBranch(IDataSession session, Guid projectId, Guid branchId) =>
        session.QueryNoTracking<ConversationBranch>()
            .SingleOrDefault(item => item.ProjectId == projectId && item.BranchId == branchId && item.DeletedAt == null)
            ?? throw Fail.NotFound("Branch");

    /// <summary>The session_key of each route's current receiver_work row per branch.</summary>
    private static Dictionary<(Guid MembershipId, Guid BranchId), string> CurrentSessionKeys(IDataSession session, Guid projectId,
        IReadOnlyCollection<Guid> branchIds) =>
        session.QueryNoTracking<ReceiverWorkState>()
            .Where(item => item.ProjectId == projectId && branchIds.Contains(item.BranchId))
            .Select(item => new { item.MembershipId, item.BranchId, item.SessionKey }).ToList()
            .ToDictionary(item => (item.MembershipId, item.BranchId), item => item.SessionKey);

    /// <summary>§5 live: the reporting stream is still the route's current one, and so is its native session.</summary>
    private static bool IsLive(RouteLiveness routes, Dictionary<(Guid MembershipId, Guid BranchId), string> sessionKeys,
        ReceiverBackgroundTaskRecord row) =>
        routes.IsCurrent(row.MembershipId, row.BranchId, row.ConnectorId, row.ReceiverInstanceId, row.Generation) &&
        sessionKeys.TryGetValue((row.MembershipId, row.BranchId), out var key) && string.Equals(key, row.SessionKey, StringComparison.Ordinal);

    /// <summary>
    /// Whether a stored stream (connector, receiver instance, generation) is still a route's current one: the selected
    /// connector, not revoked, the friend not archived, the workspace generation unchanged, the lease held by that
    /// instance, and no stopped or foreign report (receiver-work.md §5 current).
    /// </summary>
    private sealed class RouteLiveness
    {
        private Dictionary<Guid, ProjectMember> members = new();
        private Dictionary<Guid, Agent> agents = new();
        private Dictionary<Guid, ReceiverLease> leases = new();
        private HashSet<Guid> liveConnectors = new();
        private Dictionary<Guid, ReceiverReport> reports = new();
        private Dictionary<(Guid MembershipId, Guid BranchId), BranchSession> branches = new();
        private Guid primaryBranchId;
        private DateTimeOffset now;

        public static RouteLiveness Load(IDataSession session, Guid projectId, IEnumerable<Guid> membershipIds,
            IEnumerable<Guid> connectorIds, IReadOnlyCollection<Guid> branchIds, DateTimeOffset now)
        {
            var membershipList = membershipIds.Distinct().ToArray();
            var connectorList = connectorIds.Distinct().ToArray();
            var result = new RouteLiveness { now = now };
            result.members = session.QueryNoTracking<ProjectMember>()
                .Where(item => item.ProjectId == projectId && membershipList.Contains(item.MembershipId))
                .ToDictionary(item => item.MembershipId);
            result.primaryBranchId = session.QueryNoTracking<Project>().Where(item => item.Id == projectId)
                .Select(item => item.ActiveBranchId).Single();
            result.branches = BranchScope.Sessions(session, session.QueryNoTracking<BranchSession>()).Where(item => item.ProjectId == projectId &&
                    membershipList.Contains(item.MembershipId) && branchIds.Contains(item.BranchId))
                .ToDictionary(item => (item.MembershipId, item.BranchId));
            var agentIds = result.members.Values.Select(item => item.AgentId).Distinct().ToArray();
            result.agents = session.QueryNoTracking<Agent>().Where(item => agentIds.Contains(item.Id)).ToDictionary(item => item.Id);
            result.leases = session.QueryNoTracking<ReceiverLease>().Where(item => connectorList.Contains(item.ConnectorId))
                .ToDictionary(item => item.ConnectorId);
            result.liveConnectors = session.QueryNoTracking<Connector>()
                .Where(item => connectorList.Contains(item.Id) && item.RevokedAt == null).Select(item => item.Id).ToHashSet();
            result.reports = session.QueryNoTracking<ReceiverReport>()
                .Where(item => item.ProjectId == projectId && membershipList.Contains(item.MembershipId))
                .ToDictionary(item => item.MembershipId);
            return result;
        }

        public Agent? AgentOf(Guid membershipId) =>
            members.TryGetValue(membershipId, out var member) && agents.TryGetValue(member.AgentId, out var agent) ? agent : null;

        public bool IsCurrent(Guid membershipId, Guid branchId, Guid connectorId, Guid receiverInstanceId, long generation)
        {
            if (!members.TryGetValue(membershipId, out var member) || !agents.TryGetValue(member.AgentId, out var agent)) return false;
            IRouteSession? route = BranchSessions.BranchOf(member, primaryBranchId) == branchId
                ? member
                : branches.GetValueOrDefault((membershipId, branchId));
            if (route is null || !BranchSessions.IsOpen(route) || route.SessionGeneration != generation) return false;
            if (route is BranchSession extra && extra.ConnectorId != connectorId) return false;
            var report = reports.GetValueOrDefault(membershipId);
            return member.ParticipationConnectorId == connectorId &&
                liveConnectors.Contains(connectorId) && !agent.Archived &&
                leases.GetValueOrDefault(connectorId)?.IsHeldBy(receiverInstanceId, now) == true &&
                (report is null || (report.StoppedAt is null && report.ConnectorId == connectorId &&
                                    report.ReceiverInstanceId == receiverInstanceId));
        }
    }
}
