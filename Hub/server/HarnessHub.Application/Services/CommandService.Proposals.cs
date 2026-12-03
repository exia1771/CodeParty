using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.FreeCollaboration;
using HarnessHub.Application.Membership;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Security;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>
/// Task proposals: a friend drafts, only the local user's card decision turns one into a task
/// (docs/contracts/free-collaboration.md §3).
/// </summary>
public sealed partial class CommandService
{
    public Task<CommandResult<ProposalView>> CreateProposalAsync(
        Guid projectId,
        CreateProposalCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.ProposalsCreate,
            projectId,
            options,
            command,
            context =>
            {
                var (agentId, _) = RequireConnector(context, "Only a connected Harness can propose a task.");
                var project = LoadProject(context);
                EnsureParticipationRoute(context, projectId, command.MembershipId);
                var (title, description, acceptance) = FreeCollaborationRules.ValidateProposalContent(
                    command.Title,
                    command.Description,
                    command.Acceptance);
                if (command.SuggestedExecutorAgentId is { } executorId)
                {
                    EnsureTaskOwnerCandidate(context.Session, project, executorId, "suggested_executor_agent_id");
                }

                var proposalId = Guid.NewGuid();
                var message = Message.CreateProposalCard(
                    Guid.NewGuid(),
                    projectId,
                    context.Principal.PrincipalId,
                    agentId,
                    proposalId,
                    $"{title}\n（这是一张委托提案卡片，请在新版客户端里同意或不同意；聊天回复不算同意。）",
                    context.Now);
                ConversationBranches.Place(context, project, message);
                context.Session.Add(message);

                var proposal = TaskProposal.Create(
                    proposalId,
                    projectId,
                    message.Id,
                    agentId,
                    context.Principal.PrincipalId,
                    title,
                    description,
                    acceptance,
                    command.SuggestedExecutorAgentId,
                    context.Now);
                context.Session.Add(proposal);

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
                        proposal_id = proposal.Id,
                        branch_id = message.BranchId
                    });
                context.Emit(
                    "proposal.created",
                    proposal.Id,
                    proposal.Version,
                    new
                    {
                        proposal_id = proposal.Id,
                        message_id = message.Id,
                        proposer_agent_id = proposal.ProposerAgentId,
                        suggested_executor_agent_id = proposal.SuggestedExecutorAgentId,
                        state = proposal.State,
                        revision = proposal.Revision
                    });

                return Task.FromResult(FreeCollaborationRules.ToView(context.Session, proposal));
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                // Before any idempotent replay: a downgraded or removed member cannot replay old success.
                RequireConnector(context, "Only a connected Harness can propose a task.");
                context.RequirePermission(PermissionNames.TasksCreate);
                ProjectMembership.RequireActorMember(context, projectId);
                return Task.CompletedTask;
            });
    }

    public Task<CommandResult<ProposalView>> ReviseProposalAsync(
        Guid projectId,
        ReviseProposalCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.ProposalsRevise,
            projectId,
            options,
            command,
            context =>
            {
                var project = LoadProject(context);
                EnsureParticipationRoute(context, projectId, command.MembershipId);
                var proposal = LoadProposal(context, projectId, command.ProposalId);
                RequireProposalVersion(proposal, command.ExpectedVersion);
                RequirePendingProposal(proposal);

                var (title, description, acceptance) = FreeCollaborationRules.ValidateProposalContent(
                    command.Title,
                    command.Description,
                    command.Acceptance);
                if (command.SuggestedExecutorAgentId is { } executorId)
                {
                    EnsureTaskOwnerCandidate(context.Session, project, executorId, "suggested_executor_agent_id");
                }

                proposal.Revise(title, description, acceptance, command.SuggestedExecutorAgentId, context.Now);
                context.Emit(
                    "proposal.revised",
                    proposal.Id,
                    proposal.Version,
                    new
                    {
                        proposal_id = proposal.Id,
                        message_id = proposal.MessageId,
                        suggested_executor_agent_id = proposal.SuggestedExecutorAgentId,
                        state = proposal.State,
                        revision = proposal.Revision
                    });

                return Task.FromResult(FreeCollaborationRules.ToView(context.Session, proposal));
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                context.RequirePermission(PermissionNames.TasksCreate);
                return RequireProposer(context, projectId, command.ProposalId);
            });
    }

    public Task<CommandResult<ProposalView>> WithdrawProposalAsync(
        Guid projectId,
        WithdrawProposalCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.ProposalsWithdraw,
            projectId,
            options,
            command,
            context =>
            {
                _ = LoadProject(context);
                var proposal = LoadProposal(context, projectId, command.ProposalId);
                RequireProposalVersion(proposal, command.ExpectedVersion);
                RequirePendingProposal(proposal);
                var reason = CommandValidation.OptionalText(command.Reason, "reason", FreeCollaborationRules.MaxNote);

                proposal.Withdraw(reason, context.Now);
                context.Emit(
                    "proposal.withdrawn",
                    proposal.Id,
                    proposal.Version,
                    new { proposal_id = proposal.Id, message_id = proposal.MessageId, state = proposal.State });

                return Task.FromResult(FreeCollaborationRules.ToView(context.Session, proposal));
            },
            cancellationToken: cancellationToken,
            authorize: context => RequireProposer(context, projectId, command.ProposalId));
    }

    public Task<CommandResult<ProposalView>> DecideProposalAsync(
        Guid projectId,
        DecideProposalCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.ProposalsDecide,
            projectId,
            options,
            command,
            context =>
            {
                // Only the person at this desktop decides; no member, role or chat reply stands in for them.
                context.RequireAdmin();
                var project = LoadProject(context);
                var proposal = LoadProposal(context, projectId, command.ProposalId);
                RequireProposalVersion(proposal, command.ExpectedVersion);
                RequirePendingProposal(proposal);
                ConversationBranches.RequireCardActive(context, project, proposal.MessageId);
                var note = CommandValidation.OptionalText(command.Note, "note", FreeCollaborationRules.MaxNote);

                if (command.Decision == ProposalDecisions.Decline)
                {
                    proposal.Decline(note, context.Now);
                    EmitProposalDecided(context, proposal);
                    return Task.FromResult(FreeCollaborationRules.ToView(context.Session, proposal));
                }

                if (command.Decision != ProposalDecisions.Confirm)
                {
                    throw Fail.Validation("decision must be confirm or decline.", "decision");
                }

                var executorId = proposal.SuggestedExecutorAgentId;
                if (command.ApproveExecution &&
                    (project.ExecutionApproval != ExecutionApprovalPolicies.Required || executorId is null))
                {
                    throw Fail.Validation(
                        "approve_execution needs a group that requires execution approval and a suggested executor.",
                        "approve_execution");
                }

                // A proposal from someone who has since left the group cannot become their task.
                if (!ProjectMembership.IsActiveMember(context.Session, projectId, proposal.ProposerAgentId))
                {
                    throw Fail.InvalidTransition("The proposer is no longer in this group; the proposal can only be declined.");
                }

                // Eligibility may have changed since the proposal was written; the proposal stays pending on failure.
                if (executorId is not null)
                {
                    EnsureTaskOwnerCandidate(context.Session, project, executorId.Value, "suggested_executor_agent_id");
                }

                // Same bar as executions.decide: an approval the executor could never use is not granted.
                if (command.ApproveExecution &&
                    context.Session.Query<Agent>().SingleOrDefault(a => a.Id == executorId!.Value)?.HasPermission(PermissionNames.RunsExecute) != true)
                {
                    throw Fail.Validation(
                        "The suggested executor lacks runs.execute, so execution cannot be approved with this proposal.",
                        "approve_execution");
                }

                var taskId = Guid.NewGuid();
                var scope = command.WorkspacePath is null ? null : TaskConversations.Create(context, project,
                    taskId, proposal.Title, proposal.Description, command.WorkspacePath, executorId, proposal.ProposerAgentId);
                var taskProjectId = scope?.Id ?? projectId;
                var task = TaskItem.Create(
                    taskId,
                    taskProjectId,
                    null,
                    taskId,
                    proposal.Title,
                    proposal.Description,
                    proposal.Acceptance,
                    executorId,
                    TaskState.Ready,
                    Array.Empty<TaskCheckDefinition>(),
                    proposal.ProposerPrincipalId,
                    context.Now);
                context.Session.Add(task);
                if (scope is not null)
                {
                    var available = context.Events.Where(evt => evt.ProjectId == scope.Id && evt.Type == "project.member_added")
                        .Select(evt => evt.EntityId).ToArray();
                    var recipient = executorId ?? (available.Contains(proposal.ProposerAgentId) ? proposal.ProposerAgentId : available[0]);
                    var body = $"{proposal.Title}\n\n{proposal.Description}\n\n验收要求：\n" +
                        string.Join("\n", proposal.Acceptance.Select(text => $"- {text}"));
                    var seed = Message.Create(Guid.NewGuid(), scope.Id, context.Principal.PrincipalId, null,
                        null, null, task.Id, body, [recipient], $"task-introduction:{task.Id:N}", context.Now,
                        authorKind: Contracts.Queries.MessageAuthorKinds.System);
                    // conversation-branches.md §11: the delegation's initial message belongs to its first branch.
                    ConversationBranches.Place(context, scope, seed);
                    context.Session.Add(seed);
                    context.EmitFor(scope.Id, "message.created", seed.Id, null, new
                    {
                        message_id = seed.Id, thread_id = seed.Id, task_id = task.Id,
                        author_principal_id = seed.AuthorPrincipalId, author_agent_id = seed.AuthorAgentId,
                        author_kind = Mapping.MessageOrigins.Of(seed), branch_id = seed.BranchId
                    }, recipient);
                }
                context.EmitFor(
                    taskProjectId,
                    "task.created",
                    task.Id,
                    task.Version,
                    new
                    {
                        task_id = task.Id,
                        project_id = taskProjectId,
                        parent_task_id = task.ParentTaskId,
                        root_task_id = task.RootTaskId,
                        title = task.Title,
                        state = DomainEnumText.ToWire(task.State),
                        owner_agent_id = task.OwnerAgentId,
                        proposal_id = proposal.Id
                    },
                    task.OwnerAgentId is null ? Array.Empty<Guid>() : new[] { task.OwnerAgentId.Value });

                ExecutionApproval? approval = null;
                if (command.ApproveExecution)
                {
                    approval = ExecutionApproval.CreateFromProposal(
                        Guid.NewGuid(),
                        taskProjectId,
                        task.Id,
                        executorId!.Value,
                        note,
                        context.Now);
                    context.Session.Add(approval);
                    EmitExecutionDecided(context, approval);
                }

                proposal.Confirm(task.Id, approval?.Id, note, context.Now);
                EmitProposalDecided(context, proposal);

                return Task.FromResult(FreeCollaborationRules.ToView(context.Session, proposal) with { ConversationProjectId = scope?.Id });
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                context.RequireAdmin();
                return Task.CompletedTask;
            });
    }

    private static void EmitProposalDecided(CommandContext context, TaskProposal proposal)
    {
        var scopeId = proposal.TaskId is { } taskId
            ? context.Events.FirstOrDefault(evt => evt.Type == "task.created" && evt.EntityId == taskId)?.ProjectId
            : null;
        if (scopeId == proposal.ProjectId) scopeId = null;
        context.Emit(
            "proposal.decided",
            proposal.Id,
            proposal.Version,
            new
            {
                proposal_id = proposal.Id,
                message_id = proposal.MessageId,
                state = proposal.State,
                task_id = proposal.TaskId,
                conversation_project_id = scopeId,
                execution_approval_id = proposal.ExecutionApprovalId
            },
            scopeId is null ? [proposal.ProposerAgentId] : []);
    }

    /// <summary>Only the proposing friend (any of its authenticated connectors) may change its proposal.</summary>
    private static Task RequireProposer(CommandContext context, Guid projectId, Guid proposalId)
    {
        var (agentId, _) = RequireConnector(context, "Only the proposing member may change this proposal.");
        ProjectMembership.RequireActorMember(context, projectId);
        if (LoadProposal(context, projectId, proposalId).ProposerAgentId != agentId)
        {
            throw Fail.Forbidden("Only the proposing member may change this proposal.");
        }

        return Task.CompletedTask;
    }

    private static TaskProposal LoadProposal(CommandContext context, Guid projectId, Guid proposalId) =>
        context.Session.Query<TaskProposal>().SingleOrDefault(item => item.Id == proposalId && item.ProjectId == projectId)
        ?? throw Fail.NotFound("Proposal");

    private static void RequireProposalVersion(TaskProposal proposal, int expectedVersion)
    {
        if (proposal.Version != expectedVersion)
        {
            throw Fail.VersionConflict(expectedVersion, proposal.Version, proposal.State);
        }
    }

    private static void RequirePendingProposal(TaskProposal proposal)
    {
        if (!proposal.IsPending)
        {
            throw Fail.InvalidTransition($"The proposal is already {proposal.State}.");
        }
    }
}
