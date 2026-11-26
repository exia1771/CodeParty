using HarnessHub.Application.Commands;
using HarnessHub.Application.Membership;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Security;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class CommandService
{
    public Task<CommandResult<TaskStateResult>> CompleteTaskAsync(
        Guid projectId,
        CompleteTaskCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.TasksComplete,
            projectId,
            options,
            command,
            context => Task.FromResult(CompleteTaskInContext(context, projectId, command)),
            cancellationToken: cancellationToken,
            authorize: context => AuthorizeTaskOwnerOrPermission(
                context,
                projectId,
                command.TaskId,
                PermissionNames.TasksFinalize,
                "Only the task owner with task participation, a member with tasks.finalize, or the administrator may complete."));
    }

    private static TaskStateResult CompleteTaskInContext(CommandContext context, Guid projectId, CompleteTaskCommand command)
    {
        var project = LoadProject(context);
        var task = LoadTask(context.Session, projectId, command.TaskId);
        EnsureVersion(task, command.ExpectedVersion);

        context.RequireTaskOwnerOrPermission(
            task,
            PermissionNames.TasksFinalize,
            "Only the task owner with task participation, a member with tasks.finalize, or the administrator may complete.");

        if (TaskStateRules.IsTerminal(task.State))
        {
            throw Fail.InvalidTransition("The task is already terminal.");
        }

        if (!command.AcceptanceConfirmed)
        {
            throw Fail.Validation("acceptance_confirmed must be true.", "acceptance_confirmed");
        }

        var artifactId = command.ArtifactId ?? task.CurrentArtifactId;
        if (artifactId is null || task.CurrentArtifactId != artifactId)
        {
            throw Fail.InvalidTransition("The completion must reference the task's current artifact.");
        }

        var overrideRequested = !string.IsNullOrWhiteSpace(command.OverrideReason);
        if (overrideRequested && !context.Principal.IsAdmin)
        {
            throw Fail.Forbidden("Only the local administrator may override checks or review requirements.");
        }

        var children = context.Session.Query<TaskItem>()
            .Where(t => t.ParentTaskId == task.Id)
            .Select(t => t.State)
            .ToList();
        if (children.Any(s => s != TaskState.Completed))
        {
            throw Fail.InvalidTransition("All child tasks must be completed.");
        }

        if (!DependenciesCompleted(context.Session, task.Id))
        {
            throw Fail.InvalidTransition("All dependencies must be completed.");
        }

        if (context.Session.Query<TaskWait>().Any(w => w.TaskId == task.Id && w.Status == WaitStatus.Pending))
        {
            throw Fail.InvalidTransition("Unanswered questions still block completion.");
        }

        if (HasOutstandingRun(context.Session, task.Id))
        {
            throw new BusinessException(
                BusinessErrorCodes.ActiveRunExists,
                "A run is still active or has an unverified outcome.");
        }

        var artifact = context.Session.Query<Artifact>()
            .SingleOrDefault(a => a.Id == artifactId.Value)
            ?? throw Fail.NotFound("Artifact");

        if (artifact.TaskId != task.Id)
        {
            var artifactTask = context.Session.Query<TaskItem>()
                .SingleOrDefault(t => t.Id == artifact.TaskId);
            if (artifactTask is null ||
                artifactTask.State != TaskState.Completed ||
                !IsDescendant(context.Session, projectId, task.Id, artifact.TaskId))
            {
                throw Fail.InvalidTransition("The artifact does not belong to this task or a completed descendant.");
            }
        }

        // Review policy applies only to the legacy Harness completion path. A desktop
        // user's acceptance is sufficient regardless of the group's historical policy.
        var flexible = project.ReviewPolicy == ReviewPolicies.Flexible;
        var userAcceptance = context.Principal.IsAdmin;
        string completionBasis;
        if (overrideRequested)
        {
            completionBasis = CompletionBasis.Override;
        }
        else
        {
            foreach (var check in task.RequiredChecks)
            {
                if (!EvidenceRules.IsSatisfied(check, artifact))
                {
                    throw Fail.InvalidTransition($"Required check {check.CheckId} is not satisfied.");
                }
            }

            // A request_changes on this artifact outweighs earlier approvals of it: only
            // approvals submitted after the latest request_changes count.
            var verdicts = context.Session.Query<Review>()
                .Where(r =>
                    r.TaskId == task.Id &&
                    r.ArtifactId == artifact.Id &&
                    (r.State == ReviewState.Approved || r.State == ReviewState.ChangesRequested))
                .ToList();
            var lastChangesRequested = verdicts
                .Where(r => r.State == ReviewState.ChangesRequested)
                .Select(r => r.SubmittedAt)
                .Max();
            var approvals = verdicts
                .Where(r => r.State == ReviewState.Approved &&
                            (lastChangesRequested is null || r.SubmittedAt > lastChangesRequested))
                .ToList();

            if (userAcceptance)
            {
                completionBasis = CompletionBasis.UserAcceptance;
            }
            else if (approvals.Any(r => !r.SelfReview))
            {
                completionBasis = CompletionBasis.Review;
            }
            else if (!flexible)
            {
                throw Fail.InvalidTransition(
                    "This group needs an approved review by someone other than the artifact author for the current artifact.");
            }
            else if (approvals.Count > 0)
            {
                completionBasis = CompletionBasis.SelfReview;
            }
            else
            {
                throw Fail.InvalidTransition(
                    "An approved review of the current artifact (a self-review counts) or the local user's acceptance is required.");
            }
        }

        if (task.State == TaskState.Ready)
        {
            var artifactTask = context.Session.Query<TaskItem>()
                .SingleOrDefault(t => t.Id == artifact.TaskId);
            var adoptedFromDescendant =
                artifact.TaskId != task.Id &&
                artifactTask is not null &&
                artifactTask.State == TaskState.Completed &&
                IsDescendant(context.Session, projectId, task.Id, artifact.TaskId);
            var acceptedOwnResult = userAcceptance && artifact.TaskId == task.Id;

            if (!adoptedFromDescendant && !acceptedOwnResult)
            {
                throw Fail.InvalidTransition(
                    "Only an in-review task, a task that adopted a completed descendant result, or the local user's acceptance can complete.");
            }
        }
        else if (task.State != TaskState.InReview)
        {
            throw Fail.InvalidTransition("The task must be in review before completion.");
        }

        // Completion settles the task: undecided reviews and execution requests no longer apply.
        var pendingReviews = context.Session.Query<Review>()
            .Where(r => r.TaskId == task.Id && r.State == ReviewState.Pending)
            .ToList();
        foreach (var pending in pendingReviews)
        {
            pending.Supersede();
        }

        task.Complete();
        CloseExecutionApprovals(context, new[] { task.Id });

        context.Emit(
            "task.completed",
            task.Id,
            task.Version,
            new
            {
                task_id = task.Id,
                artifact_id = artifact.Id,
                override_used = overrideRequested,
                override_reason = command.OverrideReason,
                completion_basis = completionBasis
            },
            task.OwnerAgentId is null ? Array.Empty<Guid>() : new[] { task.OwnerAgentId.Value });

        return new TaskStateResult
        {
            TaskId = task.Id,
            State = DomainEnumText.ToWire(task.State),
            Version = task.Version
        };
    }

    public Task<CommandResult<TaskStateResult>> CancelTaskAsync(
        Guid projectId,
        CancelTaskCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.TasksCancel,
            projectId,
            options,
            command,
            context =>
            {
                var task = LoadTask(context.Session, projectId, command.TaskId);
                EnsureVersion(task, command.ExpectedVersion);

                context.RequireTaskOwnerOrPermission(
                    task,
                    PermissionNames.TasksControl,
                    "Only the task owner with task participation, a member with tasks.control, or the administrator may cancel.");

                if (TaskStateRules.IsTerminal(task.State))
                {
                    throw Fail.InvalidTransition("The task is already terminal.");
                }

                CommandValidation.Text(command.Reason, "reason", 1, 2000);

                var affected = new List<Guid> { task.Id };
                affected.AddRange(CollectDescendants(context.Session, projectId, task.Id));

                var tasks = context.Session.Query<TaskItem>()
                    .Where(t => affected.Contains(t.Id))
                    .ToList();

                var canceled = new List<Guid>();
                foreach (var item in tasks)
                {
                    if (TaskStateRules.IsTerminal(item.State))
                    {
                        continue;
                    }

                    item.Cancel();
                    canceled.Add(item.Id);

                    var waits = context.Session.Query<TaskWait>()
                        .Where(w => w.TaskId == item.Id && w.Status == WaitStatus.Pending)
                        .ToList();
                    foreach (var wait in waits)
                    {
                        wait.Cancel();
                    }

                    var handoffs = context.Session.Query<Handoff>()
                        .Where(h => h.TaskId == item.Id && h.State == HandoffState.Pending)
                        .ToList();
                    foreach (var handoff in handoffs)
                    {
                        handoff.Resolve(HandoffState.Canceled, context.Now);
                    }
                }

                CloseExecutionApprovals(context, canceled);

                var recipients = tasks
                    .Where(t => t.OwnerAgentId is not null)
                    .Select(t => t.OwnerAgentId!.Value)
                    .Distinct()
                    .ToArray();

                context.Emit(
                    "task.canceled",
                    task.Id,
                    task.Version,
                    new
                    {
                        task_id = task.Id,
                        reason = command.Reason,
                        affected_task_ids = canceled
                    },
                    recipients);

                return Task.FromResult(new TaskStateResult
                {
                    TaskId = task.Id,
                    State = DomainEnumText.ToWire(task.State),
                    Version = task.Version
                });
            },
            cancellationToken: cancellationToken,
            authorize: context => AuthorizeTaskOwnerOrPermission(
                context,
                projectId,
                command.TaskId,
                PermissionNames.TasksControl,
                "Only the task owner with task participation, a member with tasks.control, or the administrator may cancel."));
    }

    public Task<CommandResult<TaskStateResult>> RetryTaskAsync(
        Guid projectId,
        RetryTaskCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.TasksRetry,
            projectId,
            options,
            command,
            context =>
            {
                ProjectMembership.RequireActorMember(context, projectId);
                var task = LoadTask(context.Session, projectId, command.TaskId);
                EnsureVersion(task, command.ExpectedVersion);

                context.RequireTaskOwnerOrPermission(
                    task,
                    PermissionNames.TasksControl,
                    "Only the task owner with task participation, a member with tasks.control, or the administrator may retry.");

                if (!TaskStateRules.CanRetry(task.State))
                {
                    throw Fail.InvalidTransition("Only a failed or blocked task can be retried.");
                }

                if (HasActiveRun(context.Session, task.Id))
                {
                    throw new BusinessException(
                        BusinessErrorCodes.ActiveRunExists,
                        "A task with an active run cannot be retried.");
                }

                var hasClaims = context.Session.Query<ResourceClaim>().Any(c =>
                    context.Session.Query<Run>().Any(r => r.Id == c.RunId && r.TaskId == task.Id));
                if (hasClaims)
                {
                    throw new BusinessException(
                        BusinessErrorCodes.ResourceBusy,
                        "Execution resources are still claimed by the previous attempt.");
                }

                CommandValidation.Text(command.Reason, "reason", 1, 2000);
                var nextState = DependenciesCompleted(context.Session, task.Id) ? TaskState.Ready : TaskState.Pending;
                task.Retry(nextState);

                context.Emit(
                    "task.retried",
                    task.Id,
                    task.Version,
                    new
                    {
                        task_id = task.Id,
                        reason = command.Reason,
                        state = DomainEnumText.ToWire(task.State)
                    });

                return Task.FromResult(new TaskStateResult
                {
                    TaskId = task.Id,
                    State = DomainEnumText.ToWire(task.State),
                    Version = task.Version
                });
            },
            cancellationToken: cancellationToken,
            authorize: context => AuthorizeTaskOwnerOrPermission(
                context,
                projectId,
                command.TaskId,
                PermissionNames.TasksControl,
                "Only the task owner with task participation, a member with tasks.control, or the administrator may retry."));
    }

    public Task<CommandResult<InboxAckResult>> AcknowledgeInboxAsync(
        Guid projectId,
        AcknowledgeInboxCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.InboxAck,
            projectId,
            options,
            command,
            context =>
            {
                ProjectMembership.RequireActorMember(context, projectId);
                if (context.Principal.IsAdmin || context.Principal.AgentId is null)
                {
                    return Task.FromResult(new InboxAckResult
                    {
                        ThroughEventCursor = command.ThroughEventCursor,
                        AcknowledgedCount = 0
                    });
                }

                if (command.ThroughEventCursor < 0)
                {
                    throw Fail.Validation("through_event_cursor must be non-negative.", "through_event_cursor");
                }

                var agentId = context.Principal.AgentId.Value;
                var membership = context.Session.Query<ProjectMember>().Single(member =>
                    member.ProjectId == projectId && member.AgentId == agentId);
                var membershipId = membership.MembershipId;
                var selectedConnectorId = membership.ParticipationConnectorId;
                var entries = (
                    from inbox in context.Session.Query<InboxEntry>()
                    join evt in context.Session.Query<EventRecord>() on inbox.EventSeq equals evt.Seq
                    where inbox.RecipientAgentId == agentId &&
                          inbox.EventSeq <= command.ThroughEventCursor &&
                          evt.ProjectId == projectId &&
                          inbox.AcknowledgedAt == null &&
                          ((inbox.MembershipId == null && inbox.ConnectorId == null) ||
                           (inbox.MembershipId == membershipId && inbox.ConnectorId == selectedConnectorId &&
                            inbox.ConnectorId == context.Principal.ConnectorId))
                    select inbox).ToList();

                foreach (var entry in entries)
                {
                    entry.Acknowledge(context.Now);
                }

                return Task.FromResult(new InboxAckResult
                {
                    ThroughEventCursor = command.ThroughEventCursor,
                    AcknowledgedCount = entries.Count
                });
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<HeartbeatResult>> HeartbeatAsync(
        HeartbeatCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteGlobalAsync(
            CommandOperations.ConnectionsHeartbeat,
            options,
            command,
            context =>
            {
                if (context.Principal.IsAdmin || context.Principal.ConnectorId is null)
                {
                    throw Fail.Forbidden("Heartbeats are only accepted from authenticated connectors.");
                }

                var connector = context.Session.Query<Connector>()
                    .SingleOrDefault(c => c.Id == context.Principal.ConnectorId.Value)
                    ?? throw Fail.NotFound("Connector");

                connector.Touch(context.Now);
                CommandValidation.OptionalText(command.Activity, "activity", 200);

                return Task.FromResult(new HeartbeatResult
                {
                    ServerTime = context.Now,
                    ConnectorId = connector.Id
                });
            },
            cancellationToken: cancellationToken);
    }
}
