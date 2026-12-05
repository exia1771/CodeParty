using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Mapping;
using HarnessHub.Application.Membership;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class QueryService
{
    public async Task<PageResult<MessageView>> GetTaskMessagesAsync(Guid groupProjectId, Guid taskId,
        string? before, CancellationToken cancellationToken = default)
    {
        if (!accessor.Current.IsAdmin) throw Fail.Forbidden("Task history is available only on the desktop.");
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = LoadProject(session, groupProjectId);
        var projects = VisibleTaskProjects(session, groupProjectId);
        var projectIds = projects.Keys.ToArray();
        var root = session.QueryNoTracking<TaskItem>().SingleOrDefault(task => task.Id == taskId && projectIds.Contains(task.ProjectId))
            ?? throw Fail.NotFound("Task");
        var taskIds = session.QueryNoTracking<TaskItem>().Where(task => task.RootTaskId == root.RootTaskId).Select(task => task.Id).ToArray();
        var query = ConversationBranches.VisibleMessages(session).Where(message => message.TaskId != null && taskIds.Contains(message.TaskId.Value) &&
            (message.ProjectId == groupProjectId || message.ProjectId == root.ProjectId));
        var creations = from message in query
            join created in session.QueryNoTracking<EventRecord>() on message.Id equals created.EntityId
            where created.Type == "message.created" && created.ProjectId == message.ProjectId
            select new CreationRow { Message = message, Seq = created.Seq };
        var maximum = creations.Select(row => (long?)row.Seq).Max() ?? 0;
        var state = before is null ? null : ReadHistoryCursor(before);
        if (state is not null && (state.Kind != "task" || state.Project != groupProjectId || state.Target != taskId ||
            state.Root != root.RootTaskId || state.QueryHash is not null || state.Direction != "older" || state.Upper > maximum))
            throw InvalidHistoryCursor();
        var upper = state?.Upper ?? maximum;
        var scoped = creations.Where(row => row.Seq <= upper);
        if (state is not null)
        {
            if (!scoped.Any(row => row.Seq == state.Boundary)) throw InvalidHistoryCursor();
            scoped = scoped.Where(row => row.Seq < state.Boundary);
        }
        var pageSize = options.PageSizeEffective;
        var creationRows = scoped.OrderByDescending(row => row.Seq).Take(pageSize + 1).ToList();
        var hasMore = creationRows.Count > pageSize;
        if (hasMore) creationRows.RemoveAt(creationRows.Count - 1);
        var next = hasMore ? WriteHistoryCursor(new HistoryCursor(1, "task", groupProjectId, null, taskId,
            root.RootTaskId, upper, creationRows[^1].Seq, "older")) : null;
        var rows = creationRows.Select(row => row.Message).ToList();
        rows.Reverse();
        var names = AuthorNames.Load(session, rows);
        var attachments = LoadAttachments(session, rows);
        var stats = LoadReplyStats(session, rows);
        return new PageResult<MessageView>
        {
            Items = rows.Select(message =>
            {
                var (count, last) = ReplyStatsOf(stats, message);
                return Projections.ToView(message, names.Of(message),
                    count, last, AttachmentsOf(attachments, message));
            }).ToArray(),
            NextCursor = next
        };
    }

    private Dictionary<Guid, Project> VisibleTaskProjects(IDataSession session, Guid projectId)
    {
        var principal = accessor.Current;
        return session.QueryNoTracking<Project>().Where(project =>
                (project.Id == projectId || project.GroupProjectId == projectId) && project.ArchivedAt == null)
            .ToList().Where(project => principal.IsAdmin || (principal.CanAccess(project.Id) &&
                ProjectMembership.IsActiveMember(session, project.Id, principal.AgentId!.Value) &&
                (!project.IsTaskConversation || ProjectMembership.IsActiveMember(session, project.GroupProjectId!.Value, principal.AgentId.Value))))
            .ToDictionary(project => project.Id);
    }

    private int CountActiveTaskConversations(
        IDataSession session,
        Guid projectId,
        IReadOnlyDictionary<Guid, Project>? visibleProjects = null)
    {
        var projects = visibleProjects ?? VisibleTaskProjects(session, projectId);
        var activeProjectIds = projects.Values.Where(project => project.TaskArchivedAt == null).Select(project => project.Id).ToArray();
        var roots = session.QueryNoTracking<TaskItem>().Where(task => activeProjectIds.Contains(task.ProjectId) &&
            task.ParentTaskId == null && task.ArchivedAt == null && task.State != TaskState.Completed &&
            task.State != TaskState.Canceled && task.State != TaskState.Failed);
        // Accepted, unknown and cancellation-requested rows are not evidence that work
        // is executing. Multiple child runs still represent one executing delegation.
        var executing = (from run in session.QueryNoTracking<Run>()
                         join task in session.QueryNoTracking<TaskItem>() on run.TaskId equals task.Id
                         join root in roots on task.RootTaskId equals root.Id
                         where run.ExecutionState == RunState.Running && activeProjectIds.Contains(task.ProjectId)
                         select root.Id).Distinct().ToHashSet();

        // Harnesses can do genuine work without claiming a business Run. Only a task
        // scope identifies that native turn's root; ordinary group chat cannot imply one.
        var scopes = projects.Values.Where(project => project.IsTaskConversation && project.TaskArchivedAt == null && project.RootTaskId != null).ToArray();
        var scopeRootIds = scopes.Select(scope => scope.RootTaskId!.Value).ToArray();
        var eligibleRoots = roots.Where(root => scopeRootIds.Contains(root.Id)).Select(root => root.Id).ToHashSet();
        var scopeIds = scopes.Where(scope => eligibleRoots.Contains(scope.RootTaskId!.Value)).Select(scope => scope.Id).ToArray();
        if (scopeIds.Length == 0) return executing.Count;
        var scopeRoots = scopes.ToDictionary(scope => scope.Id, scope => scope.RootTaskId!.Value);
        var members = session.QueryNoTracking<ProjectMember>().Where(member => scopeIds.Contains(member.ProjectId)).ToDictionary(member => member.MembershipId);
        var reports = session.QueryNoTracking<ReceiverReport>().Where(report => scopeIds.Contains(report.ProjectId) &&
            report.StoppedAt == null && report.Activity == ReceiverActivities.Responding).ToList();
        var connectorIds = reports.Select(report => report.ConnectorId).Distinct().ToArray();
        var leases = session.QueryNoTracking<ReceiverLease>().Where(lease => connectorIds.Contains(lease.ConnectorId)).ToDictionary(lease => lease.ConnectorId);
        var now = clock.UtcNow;
        foreach (var report in reports)
        {
            if (!members.TryGetValue(report.MembershipId, out var member) || member.ProjectId != report.ProjectId ||
                ReceiverTurnControls.Active(member, report, leases.GetValueOrDefault(report.ConnectorId), now) is not { } active) continue;
            var stop = ReceiverTurnControls.Latest(session, member, report.ReceiverInstanceId, active.ExecutionId);
            if (stop is { State: "interrupted" or "already_finished" } && stop.ActionId == active.ActionId) continue;
            executing.Add(scopeRoots[report.ProjectId]);
        }
        return executing.Count;
    }

    private static TaskSummaryView ToTaskSummary(TaskItem task, string? ownerName, IReadOnlyDictionary<Guid, Project> projects)
    {
        var project = projects.GetValueOrDefault(task.ProjectId);
        return Projections.ToSummary(task, ownerName) with
        {
            ConversationProjectId = project?.IsTaskConversation == true ? project.Id : null,
            ArchivedAt = task.ArchivedAt ?? project?.TaskArchivedAt
        };
    }
}
