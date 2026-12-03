using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.FreeCollaboration;
using HarnessHub.Application.Membership;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Security;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>
/// Execution approvals: in a group that requires them, an executor needs the local user's
/// approval for (task, executor) before claiming (docs/contracts/free-collaboration.md §4).
/// </summary>
public sealed partial class CommandService
{
    public Task<CommandResult<ExecutionApprovalView>> RequestExecutionAsync(
        Guid projectId,
        RequestExecutionCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.ExecutionsRequest,
            projectId,
            options,
            command,
            context =>
            {
                var (agentId, _) = RequireConnector(context, "Only a connected Harness can ask to execute.");
                var project = LoadProject(context);
                EnsureParticipationRoute(context, projectId, command.MembershipId);
                if (project.ExecutionApproval != ExecutionApprovalPolicies.Required)
                {
                    throw Fail.InvalidTransition("This group does not require execution approval; claim the task directly.");
                }

                var task = LoadTask(context.Session, projectId, command.TaskId);
                if (TaskStateRules.IsTerminal(task.State))
                {
                    throw Fail.InvalidTransition("The task has already ended.");
                }

                if (task.State == TaskState.Running || HasActiveRun(context.Session, task.Id))
                {
                    throw Fail.InvalidTransition("The task is already running.");
                }

                if (task.OwnerAgentId is not null && task.OwnerAgentId != agentId)
                {
                    throw Fail.InvalidTransition("The task is assigned to another member.");
                }

                var note = CommandValidation.OptionalText(command.Note, "note", FreeCollaborationRules.MaxNote);

                // An approved or still pending request is reused: no second card, no second decision.
                var existing = context.Session.Query<ExecutionApproval>()
                    .Where(item =>
                        item.TaskId == task.Id &&
                        item.ExecutorAgentId == agentId &&
                        (item.State == ExecutionApprovalStates.Approved || item.State == ExecutionApprovalStates.Pending))
                    .ToList()
                    .OrderBy(item => item.State == ExecutionApprovalStates.Approved ? 0 : 1)
                    .ThenByDescending(item => item.CreatedAt)
                    .FirstOrDefault();
                if (existing is not null)
                {
                    return Task.FromResult(FreeCollaborationRules.ToView(context.Session, existing));
                }

                var approvalId = Guid.NewGuid();
                var message = Message.CreateExecutionApprovalCard(
                    Guid.NewGuid(),
                    projectId,
                    context.Principal.PrincipalId,
                    agentId,
                    task.Id,
                    approvalId,
                    $"{task.Title}\n（这是一张执行授权申请卡片，请在新版客户端里批准或拒绝；聊天回复不算批准。）",
                    context.Now);
                ConversationBranches.Place(context, project, message);
                context.Session.Add(message);

                var approval = ExecutionApproval.CreateRequest(
                    approvalId,
                    projectId,
                    task.Id,
                    agentId,
                    message.Id,
                    note,
                    context.Now);
                context.Session.Add(approval);

                context.Emit(
                    "message.created",
                    message.Id,
                    null,
                    new
                    {
                        message_id = message.Id,
                        thread_id = message.Id,
                        task_id = message.TaskId,
                        author_principal_id = message.AuthorPrincipalId,
                        author_agent_id = message.AuthorAgentId,
                        author_kind = Mapping.MessageOrigins.Of(message),
                        execution_approval_id = approval.Id,
                        branch_id = message.BranchId
                    });
                context.Emit(
                    "execution_approval.requested",
                    approval.Id,
                    approval.Version,
                    new
                    {
                        approval_id = approval.Id,
                        task_id = approval.TaskId,
                        executor_agent_id = approval.ExecutorAgentId,
                        message_id = message.Id,
                        state = approval.State
                    });

                return Task.FromResult(FreeCollaborationRules.ToView(context.Session, approval));
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                RequireConnector(context, "Only a connected Harness can ask to execute.");
                context.RequirePermission(PermissionNames.RunsExecute);
                ProjectMembership.RequireActorMember(context, projectId);
                return Task.CompletedTask;
            });
    }

    public Task<CommandResult<ExecutionApprovalView>> WithdrawExecutionRequestAsync(
        Guid projectId,
        WithdrawExecutionRequestCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.ExecutionsWithdraw,
            projectId,
            options,
            command,
            context =>
            {
                _ = LoadProject(context);
                var approval = LoadExecutionApproval(context, projectId, command.ApprovalId);
                RequireApprovalVersion(approval, command.ExpectedVersion);
                RequirePendingApproval(approval);
                var reason = CommandValidation.OptionalText(command.Reason, "reason", FreeCollaborationRules.MaxNote);

                approval.Withdraw(reason, context.Now);
                context.Emit(
                    "execution_approval.withdrawn",
                    approval.Id,
                    approval.Version,
                    new { approval_id = approval.Id, task_id = approval.TaskId, state = approval.State });

                return Task.FromResult(FreeCollaborationRules.ToView(context.Session, approval));
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                var (agentId, _) = RequireConnector(context, "Only the requesting member may withdraw.");
                ProjectMembership.RequireActorMember(context, projectId);
                if (LoadExecutionApproval(context, projectId, command.ApprovalId).RequestedByAgentId != agentId)
                {
                    throw Fail.Forbidden("Only the requesting member may withdraw.");
                }

                return Task.CompletedTask;
            });
    }

    public Task<CommandResult<ExecutionApprovalView>> DecideExecutionAsync(
        Guid projectId,
        DecideExecutionCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.ExecutionsDecide,
            projectId,
            options,
            command,
            context =>
            {
                // Only the person at this desktop decides; no member, role or chat reply stands in for them.
                context.RequireAdmin();
                var project = LoadProject(context);
                var approval = LoadExecutionApproval(context, projectId, command.ApprovalId);
                RequireApprovalVersion(approval, command.ExpectedVersion);
                RequirePendingApproval(approval);
                if (approval.MessageId is { } cardMessageId)
                    ConversationBranches.RequireCardActive(context, project, cardMessageId);
                var note = CommandValidation.OptionalText(command.Note, "note", FreeCollaborationRules.MaxNote);
                if (command.Decision is not (ExecutionApprovalDecisions.Approve or ExecutionApprovalDecisions.Reject))
                {
                    throw Fail.Validation("decision must be approve or reject.", "decision");
                }

                var task = LoadTask(context.Session, projectId, approval.TaskId);
                if (TaskStateRules.IsTerminal(task.State))
                {
                    throw Fail.InvalidTransition("The task has already ended.");
                }

                if (command.Decision == ExecutionApprovalDecisions.Approve)
                {
                    EnsureTaskOwnerCandidate(context.Session, project, approval.ExecutorAgentId, "executor_agent_id");
                    EnsureAgentPermission(
                        context.Session,
                        project,
                        approval.ExecutorAgentId,
                        PermissionNames.RunsExecute,
                        "executor_agent_id");
                    approval.Approve(note, context.Now);
                }
                else
                {
                    approval.Reject(note, context.Now);
                }

                EmitExecutionDecided(context, approval);
                return Task.FromResult(FreeCollaborationRules.ToView(context.Session, approval));
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                context.RequireAdmin();
                return Task.CompletedTask;
            });
    }

    /// <summary>
    /// The claim gate of a group that requires approval: the claimant needs an approved approval
    /// for this task. Approvals stay valid across policy switches, so only the current policy matters.
    /// </summary>
    private static void EnsureExecutionApproved(CommandContext context, Project project, TaskItem task, Guid agentId)
    {
        if (project.ExecutionApproval != ExecutionApprovalPolicies.Required)
        {
            return;
        }

        var approvals = context.Session.Query<ExecutionApproval>()
            .Where(item => item.TaskId == task.Id && item.ExecutorAgentId == agentId)
            .ToList();
        if (approvals.Any(item => item.State == ExecutionApprovalStates.Approved))
        {
            return;
        }

        var latest = approvals.OrderByDescending(item => item.CreatedAt).FirstOrDefault();
        var visible = latest?.State is ExecutionApprovalStates.Pending or ExecutionApprovalStates.Rejected ? latest : null;
        throw new BusinessException(
            BusinessErrorCodes.ExecutionApprovalRequired,
            "This group requires the local user's execution approval before the task can be claimed.",
            new Dictionary<string, object?>
            {
                ["task_id"] = task.Id,
                ["approval_state"] = visible?.State ?? "none",
                ["approval_id"] = visible?.Id
            });
    }

    /// <summary>Undecided requests of ended tasks are closed in the same transaction.</summary>
    private static void CloseExecutionApprovals(CommandContext context, IReadOnlyCollection<Guid> taskIds)
    {
        if (taskIds.Count == 0)
        {
            return;
        }

        var ids = taskIds.ToList();
        var pending = context.Session.Query<ExecutionApproval>()
            .Where(item => ids.Contains(item.TaskId) && item.State == ExecutionApprovalStates.Pending)
            .ToList();
        foreach (var approval in pending)
        {
            approval.Close(context.Now);
            context.Emit(
                "execution_approval.closed",
                approval.Id,
                approval.Version,
                new { approval_id = approval.Id, task_id = approval.TaskId, state = approval.State },
                approval.ExecutorAgentId);
        }
    }

    private static void EmitExecutionDecided(CommandContext context, ExecutionApproval approval) =>
        context.EmitFor(
            approval.ProjectId,
            "execution_approval.decided",
            approval.Id,
            approval.Version,
            new
            {
                approval_id = approval.Id,
                task_id = approval.TaskId,
                executor_agent_id = approval.ExecutorAgentId,
                source = approval.Source,
                state = approval.State
            },
            approval.ExecutorAgentId);

    private static ExecutionApproval LoadExecutionApproval(CommandContext context, Guid projectId, Guid approvalId) =>
        context.Session.Query<ExecutionApproval>().SingleOrDefault(item => item.Id == approvalId && item.ProjectId == projectId)
        ?? throw Fail.NotFound("Execution approval");

    private static void RequireApprovalVersion(ExecutionApproval approval, int expectedVersion)
    {
        if (approval.Version != expectedVersion)
        {
            throw Fail.VersionConflict(expectedVersion, approval.Version, approval.State);
        }
    }

    private static void RequirePendingApproval(ExecutionApproval approval)
    {
        if (!approval.IsPending)
        {
            throw Fail.InvalidTransition($"The execution request is already {approval.State}.");
        }
    }
}
