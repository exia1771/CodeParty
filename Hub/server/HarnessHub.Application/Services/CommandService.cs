using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Membership;
using HarnessHub.Contracts;
using HarnessHub.Application.Telemetry;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class CommandService : ICommandService
{
    private readonly CommandExecutor executor;
    private readonly IRuntimeReportValidator validator;
    private readonly TelemetryRateLimiter rateLimiter;
    private readonly IAttachmentStore attachmentStore;

    public CommandService(
        CommandExecutor executor,
        IRuntimeReportValidator validator,
        TelemetryRateLimiter rateLimiter,
        IAttachmentStore attachmentStore)
    {
        this.executor = executor;
        this.validator = validator;
        this.rateLimiter = rateLimiter;
        this.attachmentStore = attachmentStore;
    }

    private static Project LoadProject(CommandContext context)
    {
        var project = context.Session.Query<Project>().SingleOrDefault(p => p.Id == context.ProjectId && p.ArchivedAt == null);
        return project ?? throw Fail.NotFound("Project");
    }

    private static TaskItem LoadTask(IDataSession session, Guid projectId, Guid taskId)
    {
        return session.Query<TaskItem>().SingleOrDefault(t => t.Id == taskId && t.ProjectId == projectId)
            ?? throw Fail.NotFound("Task");
    }

    private static Run LoadRunById(IDataSession session, Guid projectId, Guid runId)
    {
        var run = session.Query<Run>().SingleOrDefault(item => item.Id == runId)
            ?? throw Fail.NotFound("Run");
        _ = session.Query<TaskItem>().SingleOrDefault(task => task.Id == run.TaskId && task.ProjectId == projectId)
            ?? throw Fail.NotFound("Task");
        return run;
    }

    private static Run LoadRun(IDataSession session, Guid projectId, Guid taskId, Guid runId)
    {
        var run = session.Query<Run>().SingleOrDefault(r => r.Id == runId && r.TaskId == taskId);
        if (run is null)
        {
            throw Fail.NotFound("Run");
        }

        _ = session.Query<TaskItem>().SingleOrDefault(t => t.Id == taskId && t.ProjectId == projectId)
            ?? throw Fail.NotFound("Task");
        return run;
    }

    private static Agent LoadAgent(IDataSession session, Guid teamId, Guid agentId)
    {
        return session.Query<Agent>().SingleOrDefault(a => a.Id == agentId && a.TeamId == teamId)
            ?? throw Fail.NotFound("Member");
    }

    private static void EnsureVersion(TaskItem task, int expected)
    {
        if (task.Version != expected)
        {
            throw Fail.VersionConflict(expected, task.Version, DomainEnumText.ToWire(task.State));
        }
    }

    private static bool AgentHasProjectAccess(IDataSession session, Guid agentId, Guid projectId)
    {
        var connectors = session.Query<Connector>()
            .Where(c => c.AgentId == agentId && c.RevokedAt == null)
            .ToList();
        return connectors.Any(c => c.ProjectAllowlist.Contains(projectId));
    }

    private static void EnsureAgentProjectAccess(
        IDataSession session,
        Project project,
        Guid agentId,
        string field = "target_agent_id")
    {
        var agent = LoadAgent(session, project.TeamId, agentId);
        if (agent.Archived)
        {
            throw Fail.Validation("The target member is archived.", field);
        }

        if (!AgentHasProjectAccess(session, agentId, project.Id))
        {
            throw Fail.Validation("The target member has no access to this project.", field);
        }
    }

    private static void EnsureParticipationRoute(
        CommandContext context,
        Guid projectId,
        Guid? membershipId)
    {
        if (context.Principal.IsAdmin || context.Principal.AgentId is null)
        {
            return;
        }

        var member = context.Session.Query<ProjectMember>()
            .SingleOrDefault(item =>
                item.ProjectId == projectId &&
                item.AgentId == context.Principal.AgentId.Value);
        if (member?.ParticipationConnectorId is null)
        {
            return;
        }

        if (membershipId != member.MembershipId)
        {
            throw new BusinessException(
                BusinessErrorCodes.ParticipationStale,
                "The membership generation is no longer current.");
        }

        if (context.Principal.ConnectorId != member.ParticipationConnectorId)
        {
            throw Fail.Forbidden("Only the selected participation connector may publish this result.");
        }
    }

    private static bool HasTaskParticipation(Agent agent) =>
        agent.Permissions.Any(permission => permission is
            "runs.execute" or "tasks.create" or "tasks.delegate" or "tasks.control" or "tasks.finalize");

    /// <summary>
    /// A task owner / delegate / handoff target must be able to do task work or coordinate it.
    /// A chat-and-review-only member must not receive ownership by assignment or handoff.
    /// </summary>
    private static void EnsureTaskOwnerCandidate(
        IDataSession session,
        Project project,
        Guid agentId,
        string field)
    {
        ProjectMembership.EnsureTargetMember(session, project.Id, agentId, field);
        EnsureAgentProjectAccess(session, project, agentId, field);
        var agent = LoadAgent(session, project.TeamId, agentId);
        if (!HasTaskParticipation(agent))
        {
            throw Fail.Validation(
                "The target member has no execution or task-coordination permission.",
                field);
        }
    }

    /// <summary>Structured waits release a task, so the target must be able to act on execution state.</summary>
    private static void EnsureStructuredReplyTarget(
        IDataSession session,
        Project project,
        Guid agentId,
        string field)
    {
        ProjectMembership.EnsureTargetMember(session, project.Id, agentId, field);
        EnsureAgentProjectAccess(session, project, agentId, field);
        var agent = LoadAgent(session, project.TeamId, agentId);
        if (!agent.Permissions.Contains("runs.execute", StringComparer.Ordinal) &&
            !agent.Permissions.Contains("tasks.control", StringComparer.Ordinal))
        {
            throw Fail.Validation(
                "The target member cannot answer a structured wait; use an ordinary message for planning input.",
                field);
        }
    }

    private static void EnsureAgentPermission(
        IDataSession session,
        Project project,
        Guid agentId,
        string permission,
        string field)
    {
        ProjectMembership.EnsureTargetMember(session, project.Id, agentId, field);
        EnsureAgentProjectAccess(session, project, agentId, field);
        var agent = LoadAgent(session, project.TeamId, agentId);
        if (!agent.Permissions.Contains(permission, StringComparer.Ordinal))
        {
            throw Fail.Validation(
                $"The target member lacks {permission}.",
                field);
        }
    }

    private static Task AuthorizeTaskOwnerOrPermission(
        CommandContext context,
        Guid projectId,
        Guid taskId,
        string permission,
        string message)
    {
        var task = LoadTask(context.Session, projectId, taskId);
        context.RequireTaskOwnerOrPermission(task, permission, message);
        return Task.CompletedTask;
    }

    private static Task AuthorizeTaskOwner(CommandContext context, Guid projectId, Guid taskId)
    {
        var task = LoadTask(context.Session, projectId, taskId);
        context.RequireOwnerOrAdmin(task);
        return Task.CompletedTask;
    }

    private static Task AuthorizeTaskOwnerCandidate(
        CommandContext context,
        Guid projectId,
        Guid agentId,
        string field)
    {
        var project = LoadProject(context);
        EnsureTaskOwnerCandidate(context.Session, project, agentId, field);
        return Task.CompletedTask;
    }

    private static Task AuthorizeStructuredReply(
        CommandContext context,
        Guid projectId,
        Guid agentId,
        string field)
    {
        var project = LoadProject(context);
        EnsureStructuredReplyTarget(context.Session, project, agentId, field);
        return Task.CompletedTask;
    }

    private static Task AuthorizeReviewer(
        CommandContext context,
        Guid projectId,
        Guid reviewerAgentId)
    {
        var project = LoadProject(context);
        EnsureAgentPermission(
            context.Session,
            project,
            reviewerAgentId,
            "reviews.submit",
            "reviewer_agent_id");
        return Task.CompletedTask;
    }

    private static bool HasActiveRun(IDataSession session, Guid taskId)
    {
        return session.Query<Run>().Any(r =>
            r.TaskId == taskId &&
            (r.ExecutionState == RunState.Accepted ||
             r.ExecutionState == RunState.Running ||
             r.ExecutionState == RunState.CancelRequested ||
             r.ExecutionState == RunState.Unknown));
    }

    private static bool HasOutstandingRun(IDataSession session, Guid taskId)
    {
        return HasActiveRun(session, taskId);
    }

    private static void ReleaseRunClaims(IDataSession session, Guid runId)
    {
        var claims = session.Query<ResourceClaim>().Where(c => c.RunId == runId).ToList();
        foreach (var claim in claims)
        {
            session.Remove(claim);
        }
    }

    private static bool DependenciesCompleted(IDataSession session, Guid taskId)
    {
        var dependencyIds = session.Query<TaskDependency>()
            .Where(d => d.TaskId == taskId)
            .Select(d => d.DependsOnId)
            .ToList();

        if (dependencyIds.Count == 0)
        {
            return true;
        }

        return session.Query<TaskItem>()
            .Where(t => dependencyIds.Contains(t.Id))
            .All(t => t.State == TaskState.Completed);
    }

    private static bool DependencyUnavailable(IDataSession session, Guid taskId)
    {
        var dependencyIds = session.Query<TaskDependency>()
            .Where(d => d.TaskId == taskId)
            .Select(d => d.DependsOnId)
            .ToList();

        if (dependencyIds.Count == 0)
        {
            return false;
        }

        return session.Query<TaskItem>()
            .Where(t => dependencyIds.Contains(t.Id))
            .Any(t => t.State == TaskState.Failed || t.State == TaskState.Canceled);
    }

    private static TaskState EvaluateInitialState(IDataSession session, Guid taskId, IReadOnlyList<Guid> dependencyIds)
    {
        if (dependencyIds.Count == 0)
        {
            return TaskState.Ready;
        }

        var states = session.Query<TaskItem>()
            .Where(t => dependencyIds.Contains(t.Id))
            .Select(t => t.State)
            .ToList();

        if (states.Any(s => s is TaskState.Failed or TaskState.Canceled))
        {
            return TaskState.Blocked;
        }

        return states.All(s => s == TaskState.Completed) ? TaskState.Ready : TaskState.Pending;
    }

    private static IReadOnlyList<Guid> CollectDescendants(IDataSession session, Guid projectId, Guid rootTaskId)
    {
        var all = session.Query<TaskItem>()
            .Where(t => t.ProjectId == projectId)
            .Select(t => new { t.Id, t.ParentTaskId })
            .ToList();

        var result = new List<Guid>();
        var queue = new Queue<Guid>();
        queue.Enqueue(rootTaskId);
        var seen = new HashSet<Guid> { rootTaskId };

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var child in all.Where(t => t.ParentTaskId == current))
            {
                if (seen.Add(child.Id))
                {
                    result.Add(child.Id);
                    queue.Enqueue(child.Id);
                }
            }
        }

        return result;
    }

    private static bool IsDescendant(IDataSession session, Guid projectId, Guid ancestorTaskId, Guid candidateTaskId)
    {
        if (ancestorTaskId == candidateTaskId)
        {
            return false;
        }

        var current = session.Query<TaskItem>().SingleOrDefault(t => t.Id == candidateTaskId && t.ProjectId == projectId);
        var guard = 0;
        while (current?.ParentTaskId is not null && guard++ < BusinessLimits.RootTaskDescendants)
        {
            if (current.ParentTaskId == ancestorTaskId)
            {
                return true;
            }

            current = session.Query<TaskItem>().SingleOrDefault(t => t.Id == current.ParentTaskId.Value);
        }

        return false;
    }
}
