using HarnessHub.Application.Commands;
using HarnessHub.Application.Membership;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class CommandService
{
    public Task<CommandResult<TaskWaitResult>> WaitTaskAsync(
        Guid projectId,
        WaitTaskCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.TasksWait,
            projectId,
            options,
            command,
            context =>
            {
                var project = LoadProject(context);
                ProjectMembership.RequireActorMember(context, projectId);
                var task = LoadTask(context.Session, projectId, command.TaskId);
                EnsureVersion(task, command.ExpectedVersion);
                context.RequireOwnerOrAdmin(task);
                EnsureStructuredReplyTarget(
                    context.Session,
                    project,
                    command.TargetAgentId,
                    "target_agent_id");

                if (!TaskStateRules.CanWait(task.State))
                {
                    throw Fail.InvalidTransition("Questions can only be attached to a running or waiting task.");
                }

                var question = CommandValidation.Text(command.Question, "question", 1, 2000);
                var wait = TaskWait.Create(Guid.NewGuid(), task.Id, question, command.TargetAgentId, context.Now);
                context.Session.Add(wait);
                task.SetWaiting();

                context.Emit(
                    "wait.created",
                    wait.Id,
                    null,
                    new { wait_id = wait.Id, task_id = task.Id, question, target_agent_id = wait.TargetAgentId },
                    wait.TargetAgentId);

                return Task.FromResult(new TaskWaitResult
                {
                    WaitId = wait.Id,
                    State = DomainEnumText.ToWire(wait.Status),
                    Version = task.Version
                });
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                var task = LoadTask(context.Session, projectId, command.TaskId);
                context.RequireOwnerOrAdmin(task);
                return AuthorizeStructuredReply(context, projectId, command.TargetAgentId, "target_agent_id");
            });
    }

    public Task<CommandResult<TaskWaitResult>> AnswerTaskAsync(
        Guid projectId,
        AnswerTaskCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.TasksAnswer,
            projectId,
            options,
            command,
            context =>
            {
                var task = LoadTask(context.Session, projectId, command.TaskId);
                EnsureVersion(task, command.ExpectedVersion);
                var wait = context.Session.Query<TaskWait>()
                    .SingleOrDefault(w => w.Id == command.WaitId && w.TaskId == task.Id)
                    ?? throw Fail.NotFound("Question");

                if (!context.Principal.IsAdmin)
                {
                    EnsureStructuredReplyTarget(
                        context.Session,
                        LoadProject(context),
                        wait.TargetAgentId,
                        "wait_id");
                }

                if (!context.Principal.IsAdmin &&
                    (context.Principal.AgentId is null || wait.TargetAgentId != context.Principal.AgentId))
                {
                    throw Fail.Forbidden("Only the targeted member or the local administrator may answer.");
                }

                if (wait.Status != WaitStatus.Pending)
                {
                    throw Fail.InvalidTransition("The question has already been answered or canceled.");
                }

                var answer = CommandValidation.Text(command.Answer, "answer", 1, 4000);
                wait.RecordAnswer(answer, context.Now);

                var stillPending = context.Session.Query<TaskWait>()
                    .Any(w => w.TaskId == task.Id && w.Status == WaitStatus.Pending && w.Id != wait.Id);

                if (!stillPending)
                {
                    task.Resume(HasActiveRun(context.Session, task.Id));
                }

                context.Emit(
                    "wait.answered",
                    wait.Id,
                    null,
                    new { wait_id = wait.Id, task_id = task.Id, answer },
                    task.OwnerAgentId is null ? Array.Empty<Guid>() : new[] { task.OwnerAgentId.Value });

                return Task.FromResult(new TaskWaitResult
                {
                    WaitId = wait.Id,
                    State = DomainEnumText.ToWire(wait.Status),
                    Version = task.Version
                });
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                if (context.Principal.IsAdmin)
                {
                    return Task.CompletedTask;
                }

                var wait = context.Session.Query<TaskWait>()
                    .SingleOrDefault(w => w.Id == command.WaitId)
                    ?? throw Fail.NotFound("Question");
                return AuthorizeStructuredReply(context, projectId, wait.TargetAgentId, "wait_id");
            });
    }

    public Task<CommandResult<HandoffResult>> ProposeHandoffAsync(
        Guid projectId,
        ProposeHandoffCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.HandoffsPropose,
            projectId,
            options,
            command,
            context =>
            {
                var project = LoadProject(context);
                ProjectMembership.RequireActorMember(context, projectId);
                var task = LoadTask(context.Session, projectId, command.TaskId);
                EnsureVersion(task, command.ExpectedVersion);
                context.RequireOwnerOrAdmin(task);

                if (task.State is not (TaskState.Ready or TaskState.Blocked))
                {
                    throw Fail.InvalidTransition("A handoff can only be proposed for a ready or blocked task.");
                }

                if (context.Session.Query<Handoff>().Any(h => h.TaskId == task.Id && h.State == HandoffState.Pending))
                {
                    throw Fail.InvalidTransition("A pending handoff already exists for this task.");
                }

                EnsureTaskOwnerCandidate(
                    context.Session,
                    project,
                    command.TargetAgentId,
                    "target_agent_id");
                var fromAgent = task.OwnerAgentId ?? context.Principal.AgentId ?? Guid.Empty;
                if (fromAgent == Guid.Empty || fromAgent == command.TargetAgentId)
                {
                    throw Fail.Validation("The handoff target must be a different member.", "target_agent_id");
                }

                var handoffContext = CommandValidation.Text(command.Context, "context", 1, 4000);
                var handoff = Handoff.Create(
                    Guid.NewGuid(),
                    task.Id,
                    fromAgent,
                    command.TargetAgentId,
                    handoffContext,
                    context.Now);

                context.Session.Add(handoff);
                context.Emit(
                    "handoff.proposed",
                    handoff.Id,
                    handoff.Version,
                    new
                    {
                        handoff_id = handoff.Id,
                        task_id = task.Id,
                        from_agent_id = handoff.FromAgentId,
                        to_agent_id = handoff.ToAgentId
                    },
                    handoff.ToAgentId);

                return Task.FromResult(new HandoffResult
                {
                    HandoffId = handoff.Id,
                    State = DomainEnumText.ToWire(handoff.State),
                    Version = handoff.Version
                });
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                ProjectMembership.RequireActorMember(context, projectId);
                var task = LoadTask(context.Session, projectId, command.TaskId);
                context.RequireOwnerOrAdmin(task);
                return AuthorizeTaskOwnerCandidate(context, projectId, command.TargetAgentId, "target_agent_id");
            });
    }

    public Task<CommandResult<HandoffResult>> ResolveHandoffAsync(
        Guid projectId,
        ResolveHandoffCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.HandoffsResolve,
            projectId,
            options,
            command,
            context =>
            {
                var handoff = context.Session.Query<Handoff>()
                    .SingleOrDefault(h => h.Id == command.HandoffId)
                    ?? throw Fail.NotFound("Handoff");

                var task = LoadTask(context.Session, projectId, handoff.TaskId);
                EnsureVersion(task, command.ExpectedTaskVersion);

                if (handoff.Version != command.ExpectedHandoffVersion)
                {
                    throw Fail.VersionConflict(
                        command.ExpectedHandoffVersion,
                        handoff.Version,
                        DomainEnumText.ToWire(handoff.State));
                }

                ProjectMembership.EnsureTargetMember(
                    context.Session,
                    projectId,
                    handoff.ToAgentId,
                    "handoff_id");

                if (!context.Principal.IsAdmin &&
                    (context.Principal.AgentId is null || handoff.ToAgentId != context.Principal.AgentId))
                {
                    throw Fail.Forbidden("Only the handoff target or the local administrator may resolve it.");
                }

                if (handoff.State != HandoffState.Pending)
                {
                    throw Fail.InvalidTransition("The handoff has already been resolved.");
                }

                if (command.Decision == "accept")
                {
                    EnsureTaskOwnerCandidate(
                        context.Session,
                        LoadProject(context),
                        handoff.ToAgentId,
                        "handoff_id");

                    if (HasActiveRun(context.Session, task.Id))
                    {
                        throw new BusinessException(
                            BusinessErrorCodes.ActiveRunExists,
                            "The previous owner still has an active run.");
                    }

                    if (context.Session.Query<ResourceClaim>().Any(c =>
                            c.ProjectId == projectId &&
                            context.Session.Query<Run>().Any(r => r.Id == c.RunId && r.TaskId == task.Id)))
                    {
                        throw new BusinessException(
                            BusinessErrorCodes.ResourceBusy,
                            "The task still holds execution resources.");
                    }

                    if (task.State is not (TaskState.Ready or TaskState.Blocked))
                    {
                        throw Fail.InvalidTransition("Only a ready or blocked task can be handed off.");
                    }

                    var previousOwner = task.OwnerAgentId;
                    task.TransferOwnership(handoff.ToAgentId);
                    handoff.Resolve(HandoffState.Accepted, context.Now);

                    context.Emit(
                        "handoff.resolved",
                        handoff.Id,
                        handoff.Version,
                        new
                        {
                            handoff_id = handoff.Id,
                            task_id = task.Id,
                            decision = "accept",
                            owner_agent_id = task.OwnerAgentId,
                            task_version = task.Version
                        },
                        previousOwner is null ? Array.Empty<Guid>() : new[] { previousOwner.Value });
                }
                else if (command.Decision == "reject")
                {
                    handoff.Resolve(HandoffState.Rejected, context.Now);
                    context.Emit(
                        "handoff.resolved",
                        handoff.Id,
                        handoff.Version,
                        new { handoff_id = handoff.Id, task_id = task.Id, decision = "reject" },
                        handoff.FromAgentId);
                }
                else
                {
                    throw Fail.Validation("decision must be accept or reject.", "decision");
                }

                return Task.FromResult(new HandoffResult
                {
                    HandoffId = handoff.Id,
                    State = DomainEnumText.ToWire(handoff.State),
                    Version = handoff.Version
                });
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                if (command.Decision != "accept")
                {
                    return Task.CompletedTask;
                }

                var handoff = context.Session.Query<Handoff>()
                    .SingleOrDefault(h => h.Id == command.HandoffId)
                    ?? throw Fail.NotFound("Handoff");
                return AuthorizeTaskOwnerCandidate(context, projectId, handoff.ToAgentId, "handoff_id");
            });
    }
}
