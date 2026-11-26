using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Sessions;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    /// <summary>session-tasks.md §6: one branch's current tasks and task history, current first then newest started.</summary>
    public async Task<SessionTaskListView> GetSessionTasksAsync(Guid projectId, Guid? branchId, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        LoadLiveProject(session, projectId);
        var targetBranchId = branchId ??
            session.QueryNoTracking<Project>().Where(item => item.Id == projectId).Select(item => item.ActiveBranchId).Single();
        RequireBranch(session, projectId, targetBranchId);

        var rows = session.QueryNoTracking<SessionTaskRecord>()
            .Where(item => item.ProjectId == projectId && item.BranchId == targetBranchId).ToList();
        if (rows.Count == 0)
            return new SessionTaskListView { ProjectId = projectId, BranchId = targetBranchId, Items = Array.Empty<SessionTaskView>() };
        cancellationToken.ThrowIfCancellationRequested();

        var membershipIds = rows.Select(item => item.MembershipId).Distinct().ToArray();
        var agentByMembership = session.QueryNoTracking<ProjectMember>()
            .Where(item => item.ProjectId == projectId && membershipIds.Contains(item.MembershipId))
            .Select(item => new { item.MembershipId, item.AgentId }).ToList()
            .ToDictionary(item => item.MembershipId, item => item.AgentId);
        var agentIds = agentByMembership.Values.Distinct().ToArray();
        var names = session.QueryNoTracking<Agent>().Where(item => agentIds.Contains(item.Id))
            .Select(item => new { item.Id, item.Name }).ToList().ToDictionary(item => item.Id, item => item.Name);
        var sessionKeys = CurrentSessionKeys(session, projectId, [targetBranchId]);

        var items = new List<SessionTaskView>(rows.Count);
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!agentByMembership.TryGetValue(row.MembershipId, out var agentId) || !names.TryGetValue(agentId, out var name)) continue;
            var plan = SessionTasks.ReadPlan(row.PlanJson);
            var previous = row.SessionKey.Length > 0 &&
                (!sessionKeys.TryGetValue((row.MembershipId, row.BranchId), out var key) ||
                 !string.Equals(key, row.SessionKey, StringComparison.Ordinal));
            items.Add(new SessionTaskView
            {
                AgentId = agentId, AgentName = name, MembershipId = row.MembershipId, BranchId = row.BranchId, TaskId = row.TaskId,
                Title = row.Title, Origin = row.Origin, Status = row.Status, Summary = row.Summary,
                Scope = SessionTasks.ReadScope(row.ScopeJson), StartedAt = row.StartedAt, EndedAt = row.EndedAt, UpdatedAt = row.UpdatedAt,
                StepsTotal = plan is { Plan.Count: > 0 } ? plan.Plan.Count : null,
                StepsCompleted = plan is { Plan.Count: > 0 } ? plan.Plan.Count(entry => entry.Status == ReceiverWorkPlanStatuses.Completed) : null,
                Plan = plan, PreviousSession = previous
            });
        }

        return new SessionTaskListView
        {
            ProjectId = projectId,
            BranchId = targetBranchId,
            Items = items
                .OrderByDescending(item => item.Status == SessionTaskStatuses.Active)
                .ThenByDescending(item => item.StartedAt)
                .ThenByDescending(item => item.UpdatedAt)
                .ThenBy(item => item.TaskId)
                .ToArray()
        };
    }
}
