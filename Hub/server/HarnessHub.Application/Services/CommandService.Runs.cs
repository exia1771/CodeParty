using HarnessHub.Application.Commands;
using HarnessHub.Application.Membership;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Security;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class CommandService
{
    public Task<CommandResult<ClaimTaskResult>> ClaimTaskAsync(
        Guid projectId,
        ClaimTaskCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.TasksClaim,
            projectId,
            options,
            command,
            context =>
            {
                context.RequirePermission(PermissionNames.RunsExecute);
                if (context.Principal.IsAdmin || context.Principal.AgentId is null)
                {
                    throw Fail.Forbidden("Only an authenticated member connector can claim a task.");
                }

                var project = LoadProject(context);
                ProjectMembership.RequireActorMember(context, projectId);
                var task = LoadTask(context.Session, projectId, command.TaskId);
                EnsureVersion(task, command.ExpectedVersion);

                if (project.DispatchPaused)
                {
                    throw Fail.TaskNotClaimable("Dispatch is paused for this project.");
                }

                if (task.State != TaskState.Ready)
                {
                    throw Fail.TaskNotClaimable("The task is not in the ready state.");
                }

                if (task.OwnerAgentId is not null && task.OwnerAgentId != context.Principal.AgentId)
                {
                    throw Fail.TaskNotClaimable("The task is assigned to another member.");
                }

                if (HasActiveRun(context.Session, task.Id))
                {
                    throw Fail.TaskNotClaimable("The task already has an active run.");
                }

                if (!DependenciesCompleted(context.Session, task.Id))
                {
                    throw Fail.TaskNotClaimable("Task dependencies are not completed.");
                }

                if (context.Session.Query<TaskWait>().Any(w => w.TaskId == task.Id && w.Status == WaitStatus.Pending))
                {
                    throw Fail.TaskNotClaimable("The task still has unanswered questions.");
                }

                var activeRunCount = (
                    from activeRun in context.Session.Query<Run>()
                    join t in context.Session.Query<TaskItem>() on activeRun.TaskId equals t.Id
                    where t.ProjectId == projectId &&
                          (activeRun.ExecutionState == RunState.Accepted ||
                           activeRun.ExecutionState == RunState.Running ||
                           activeRun.ExecutionState == RunState.CancelRequested ||
                           activeRun.ExecutionState == RunState.Unknown)
                    select activeRun.Id).Count();

                if (activeRunCount >= BusinessLimits.ActiveRunsPerProject)
                {
                    throw Fail.TaskNotClaimable(
                        $"The project already has {BusinessLimits.ActiveRunsPerProject} active runs.");
                }

                string? resourceId = null;
                if (!string.IsNullOrWhiteSpace(command.ResourceId))
                {
                    resourceId = CommandValidation.VisibleAscii(command.ResourceId, "resource_id", 128);
                    if (context.Session.Query<ResourceClaim>().Any(c => c.ProjectId == projectId && c.ResourceId == resourceId))
                    {
                        throw new BusinessException(BusinessErrorCodes.ResourceBusy, "The resource is already claimed.");
                    }
                }

                // Last: every other reason not to claim is reported before asking for an approval.
                EnsureExecutionApproved(context, project, task, context.Principal.AgentId.Value);

                var attemptNumber = context.Session.Query<Run>()
                    .Where(r => r.TaskId == task.Id)
                    .Select(r => (int?)r.AttemptNumber)
                    .Max() ?? 0;

                var runId = Guid.NewGuid();
                var baseArtifactId = task.CurrentArtifactId;
                var run = Run.Create(
                    runId,
                    task.Id,
                    context.Principal.AgentId.Value,
                    context.Principal.ConnectorId!.Value,
                    attemptNumber + 1,
                    resourceId,
                    baseArtifactId,
                    startedAt: null);

                context.Session.Add(run);
                if (resourceId is not null)
                {
                    context.Session.Add(ResourceClaim.Create(projectId, resourceId, runId, context.Now));
                }

                task.Claim(context.Principal.AgentId.Value);

                context.Emit(
                    "task.claimed",
                    task.Id,
                    task.Version,
                    new
                    {
                        task_id = task.Id,
                        run_id = run.Id,
                        agent_id = run.AgentId,
                        attempt_number = run.AttemptNumber,
                        resource_id = run.ResourceId
                    });

                return Task.FromResult(new ClaimTaskResult
                {
                    TaskId = task.Id,
                    RunId = run.Id,
                    TaskState = DomainEnumText.ToWire(task.State),
                    Version = task.Version
                });
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<RunStateResult>> StartRunAsync(
        Guid projectId,
        StartRunCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.RunsStarted,
            projectId,
            options,
            command,
            context =>
            {
                var task = LoadTask(context.Session, projectId, command.TaskId);
                EnsureVersion(task, command.ExpectedVersion);
                var run = LoadRun(context.Session, projectId, command.TaskId, command.RunId);

                if (task.State == TaskState.Canceled)
                {
                    throw Fail.InvalidTransition("A canceled task cannot start a run.");
                }

                if (context.Principal.IsAdmin ||
                    context.Principal.ConnectorId is null ||
                    run.ReporterConnectorId != context.Principal.ConnectorId)
                {
                    throw Fail.Forbidden("Only the run's reporting connector may report execution start.");
                }

                if (!RunStateRules.CanStart(run.ExecutionState))
                {
                    throw Fail.InvalidTransition("Only an accepted run can be started.");
                }

                run.Start(context.Now);
                context.Emit(
                    "run.started",
                    run.Id,
                    null,
                    new
                    {
                        run_id = run.Id,
                        task_id = run.TaskId,
                        agent_id = run.AgentId
                    });

                return Task.FromResult(new RunStateResult
                {
                    RunId = run.Id,
                    RunState = DomainEnumText.ToWire(run.ExecutionState),
                    TaskState = DomainEnumText.ToWire(task.State),
                    Version = task.Version
                });
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<RunStateResult>> FinishRunAsync(
        Guid projectId,
        FinishRunCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.RunsFinish,
            projectId,
            options,
            command,
            context =>
            {
                var task = LoadTask(context.Session, projectId, command.TaskId);
                EnsureVersion(task, command.ExpectedVersion);
                var run = LoadRun(context.Session, projectId, command.TaskId, command.RunId);

                if (context.Principal.IsAdmin ||
                    context.Principal.ConnectorId is null ||
                    run.ReporterConnectorId != context.Principal.ConnectorId)
                {
                    throw Fail.Forbidden("Only the run's reporting connector may report the outcome.");
                }

                if (!RunStateRules.CanFinish(run.ExecutionState))
                {
                    throw Fail.InvalidTransition("The run has already ended.");
                }

                var publicSummary = CommandValidation.OptionalText(command.PublicSummary, "public_summary", 2000);
                var outcome = command.Outcome;
                if (outcome is not ("succeeded" or "failed" or "interrupted"))
                {
                    throw Fail.Validation("outcome must be succeeded, failed or interrupted.", "outcome");
                }

                var state = outcome switch
                {
                    "succeeded" => RunState.Succeeded,
                    "failed" => RunState.Failed,
                    _ => RunState.Interrupted
                };

                run.Finish(state, publicSummary, context.Now, ConfirmationSource.Harness);
                ReleaseRunClaims(context.Session, run.Id);

                if (task.State != TaskState.Canceled)
                {
                    if (state == RunState.Succeeded)
                    {
                        task.Block("awaiting_artifact");
                    }
                    else if (state == RunState.Failed)
                    {
                        task.Fail();
                    }
                    else
                    {
                        task.Block("run_interrupted");
                    }
                }

                context.Emit(
                    "run.finished",
                    run.Id,
                    null,
                    new
                    {
                        run_id = run.Id,
                        task_id = run.TaskId,
                        outcome,
                        task_state = DomainEnumText.ToWire(task.State),
                        task_version = task.Version
                    },
                    task.OwnerAgentId is null ? Array.Empty<Guid>() : new[] { task.OwnerAgentId.Value });

                return Task.FromResult(new RunStateResult
                {
                    RunId = run.Id,
                    RunState = DomainEnumText.ToWire(run.ExecutionState),
                    TaskState = DomainEnumText.ToWire(task.State),
                    Version = task.Version
                });
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<RunStateResult>> MarkRunUnknownAsync(
        Guid projectId,
        MarkRunUnknownCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.RunsMarkUnknown,
            projectId,
            options,
            command,
            context =>
            {
                context.RequireAdmin();
                var task = LoadTask(context.Session, projectId, command.TaskId);
                EnsureVersion(task, command.ExpectedVersion);
                var run = LoadRun(context.Session, projectId, command.TaskId, command.RunId);

                if (!RunStateRules.CanMarkUnknown(run.ExecutionState))
                {
                    throw Fail.InvalidTransition("Only an active run can be marked unknown.");
                }

                CommandValidation.Text(command.Reason, "reason", 1, 2000);
                run.MarkUnknown();
                if (task.State != TaskState.Canceled)
                {
                    task.Block("run_outcome_unknown");
                }

                context.Emit(
                    "run.unknown",
                    run.Id,
                    null,
                    new { run_id = run.Id, task_id = run.TaskId, reason = command.Reason });

                return Task.FromResult(new RunStateResult
                {
                    RunId = run.Id,
                    RunState = DomainEnumText.ToWire(run.ExecutionState),
                    TaskState = DomainEnumText.ToWire(task.State),
                    Version = task.Version
                });
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<RunStateResult>> ReleaseResourcesAsync(
        Guid projectId,
        ReleaseResourcesCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.ResourcesRelease,
            projectId,
            options,
            command,
            context =>
            {
                context.RequireAdmin();
                var task = LoadTask(context.Session, projectId, command.TaskId);
                EnsureVersion(task, command.ExpectedVersion);
                var run = LoadRun(context.Session, projectId, command.TaskId, command.RunId);

                if (run.ExecutionState != RunState.Unknown)
                {
                    throw Fail.InvalidTransition(
                        "Only an unknown run can be released after the user confirms the execution ended.");
                }

                var evidence = CommandValidation.Text(command.Evidence, "evidence", 1, 2000);
                ReleaseRunClaims(context.Session, run.Id);
                run.InterruptByUser(context.Now);

                if (task.State != TaskState.Canceled)
                {
                    task.Block("resources_released");
                }

                context.Emit(
                    "run.interrupted",
                    run.Id,
                    null,
                    new
                    {
                        run_id = run.Id,
                        task_id = run.TaskId,
                        confirmation_source = "user",
                        evidence
                    });

                return Task.FromResult(new RunStateResult
                {
                    RunId = run.Id,
                    RunState = DomainEnumText.ToWire(run.ExecutionState),
                    TaskState = DomainEnumText.ToWire(task.State),
                    Version = task.Version
                });
            },
            cancellationToken: cancellationToken);
    }
}
