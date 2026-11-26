using HarnessHub.Application.Commands;
using HarnessHub.Application.Membership;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Security;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class CommandService
{
    public Task<CommandResult<CreateTaskResult>> CreateTaskAsync(
        Guid projectId,
        CreateTaskCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.TasksCreate,
            projectId,
            options,
            command,
            context =>
            {
                context.RequirePermission(PermissionNames.TasksCreate);
                var project = LoadProject(context);
                ProjectMembership.RequireActorMember(context, projectId);

                // A new root task may only come from a proposal the local user confirmed
                // (docs/contracts/free-collaboration.md §3). Existing root tasks stay readable and
                // controllable, and children still go through this path with a parent.
                if (command.ParentTaskId is null)
                {
                    throw Application.Errors.Fail.ProposalRequired();
                }

                var title = CommandValidation.Text(command.Title, "title", 1, BusinessLimits.MaxTitleLength);
                var description = CommandValidation.Text(command.Description, "description", 0, BusinessLimits.MaxBodyLength);
                var acceptance = CommandValidation.Acceptance(command.Acceptance);
                var checks = CommandValidation.RequiredChecks(command.RequiredChecks);

                TaskItem? parent = null;
                if (command.ParentTaskId is not null)
                {
                    parent = LoadTask(context.Session, projectId, command.ParentTaskId.Value);
                    if (command.ExpectedParentVersion is null)
                    {
                        throw Application.Errors.Fail.Validation(
                            "expected_parent_version is required when creating a child task.",
                            "expected_parent_version");
                    }

                    EnsureVersion(parent, command.ExpectedParentVersion.Value);
                }
                else if (command.ExpectedParentVersion is not null)
                {
                    throw Application.Errors.Fail.Validation(
                        "expected_parent_version is only valid with parent_task_id.",
                        "expected_parent_version");
                }

                if (command.OwnerAgentId is not null)
                {
                    EnsureTaskOwnerCandidate(
                        context.Session,
                        project,
                        command.OwnerAgentId.Value,
                        "owner_agent_id");
                }

                var dependencyIds = (command.Dependencies ?? Array.Empty<Guid>()).Distinct().ToArray();
                if (dependencyIds.Length > 100)
                {
                    throw Application.Errors.Fail.Validation("dependencies must contain at most 100 tasks.", "dependencies");
                }

                foreach (var dependencyId in dependencyIds)
                {
                    _ = context.Session.Query<TaskItem>()
                        .SingleOrDefault(t => t.Id == dependencyId && t.ProjectId == projectId)
                        ?? throw Application.Errors.Fail.NotFound("Dependency task");
                }

                var taskId = Guid.NewGuid();
                var rootTaskId = parent?.RootTaskId ?? taskId;

                var rootCount = context.Session.Query<TaskItem>().Count(t => t.RootTaskId == rootTaskId);
                if (rootCount >= BusinessLimits.RootTaskDescendants)
                {
                    throw Application.Errors.Fail.Validation(
                        $"A root task may not exceed {BusinessLimits.RootTaskDescendants} descendants.",
                        "parent_task_id");
                }

                var state = EvaluateInitialState(context.Session, taskId, dependencyIds);
                var task = TaskItem.Create(
                    taskId,
                    projectId,
                    parent?.Id,
                    rootTaskId,
                    title,
                    description,
                    acceptance,
                    command.OwnerAgentId,
                    state,
                    checks,
                    context.Principal.PrincipalId,
                    context.Now);

                context.Session.Add(task);
                foreach (var dependencyId in dependencyIds)
                {
                    context.Session.Add(TaskDependency.Create(taskId, dependencyId));
                }

                parent?.Touch();

                context.Emit(
                    "task.created",
                    task.Id,
                    task.Version,
                    new
                    {
                        task_id = task.Id,
                        project_id = projectId,
                        parent_task_id = task.ParentTaskId,
                        root_task_id = task.RootTaskId,
                        title = task.Title,
                        state = DomainEnumText.ToWire(task.State),
                        owner_agent_id = task.OwnerAgentId
                    },
                    task.OwnerAgentId is null ? Array.Empty<Guid>() : new[] { task.OwnerAgentId.Value });

                return Task.FromResult(new CreateTaskResult
                {
                    TaskId = task.Id,
                    RootTaskId = task.RootTaskId,
                    State = DomainEnumText.ToWire(task.State),
                    Version = task.Version
                });
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                ProjectMembership.RequireActorMember(context, projectId);
                return command.OwnerAgentId is { } owner
                    ? AuthorizeTaskOwnerCandidate(context, projectId, owner, "owner_agent_id")
                    : Task.CompletedTask;
            });
    }

    public Task<CommandResult<CreateTaskResult>> DelegateTaskAsync(
        Guid projectId,
        DelegateTaskCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.TasksDelegate,
            projectId,
            options,
            command,
            context =>
            {
                context.RequirePermission(PermissionNames.TasksDelegate);
                var project = LoadProject(context);
                ProjectMembership.RequireActorMember(context, projectId);
                var parent = LoadTask(context.Session, projectId, command.TaskId);
                EnsureVersion(parent, command.ExpectedVersion);
                context.RequireOwnerOrAdmin(parent);
                EnsureTaskOwnerCandidate(
                    context.Session,
                    project,
                    command.TargetAgentId,
                    "target_agent_id");

                var title = CommandValidation.Text(command.Title, "title", 1, BusinessLimits.MaxTitleLength);
                var description = CommandValidation.Text(command.Description, "description", 0, BusinessLimits.MaxBodyLength);
                var acceptance = CommandValidation.Acceptance(command.Acceptance);

                var taskId = Guid.NewGuid();
                var rootTaskId = parent.RootTaskId;
                if (context.Session.Query<TaskItem>().Count(t => t.RootTaskId == rootTaskId) >= BusinessLimits.RootTaskDescendants)
                {
                    throw Application.Errors.Fail.Validation(
                        $"A root task may not exceed {BusinessLimits.RootTaskDescendants} descendants.",
                        "task_id");
                }

                var child = TaskItem.Create(
                    taskId,
                    projectId,
                    parent.Id,
                    rootTaskId,
                    title,
                    description,
                    acceptance,
                    command.TargetAgentId,
                    TaskState.Ready,
                    Array.Empty<TaskCheckDefinition>(),
                    context.Principal.PrincipalId,
                    context.Now);

                context.Session.Add(child);
                parent.Touch();

                context.Emit(
                    "task.created",
                    child.Id,
                    child.Version,
                    new
                    {
                        task_id = child.Id,
                        project_id = projectId,
                        parent_task_id = child.ParentTaskId,
                        root_task_id = child.RootTaskId,
                        title = child.Title,
                        state = DomainEnumText.ToWire(child.State),
                        owner_agent_id = child.OwnerAgentId,
                        delegated_by_agent_id = context.Principal.AgentId
                    },
                    child.OwnerAgentId is null ? Array.Empty<Guid>() : new[] { child.OwnerAgentId.Value });

                return Task.FromResult(new CreateTaskResult
                {
                    TaskId = child.Id,
                    RootTaskId = child.RootTaskId,
                    State = DomainEnumText.ToWire(child.State),
                    Version = child.Version
                });
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                ProjectMembership.RequireActorMember(context, projectId);
                var parent = LoadTask(context.Session, projectId, command.TaskId);
                context.RequireOwnerOrAdmin(parent);
                return AuthorizeTaskOwnerCandidate(context, projectId, command.TargetAgentId, "target_agent_id");
            });
    }
}
