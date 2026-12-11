using System.Text.Json;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Interactions;
using HarnessHub.Application.Membership;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Security;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class CommandService
{
    public Task<CommandResult<InteractionView>> CreateInteractionAsync(
        Guid projectId,
        CreateInteractionCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.InteractionsCreate,
            projectId,
            options,
            command,
            context =>
            {
                var (agentId, connectorId) = RequireConnector(context, "Only a connected Harness can raise an interaction.");
                var kind = command.Kind;
                if (!InteractionRules.Kinds.Contains(kind))
                {
                    throw Fail.Validation("Unknown interaction kind.", "kind");
                }

                var project = LoadProject(context);
                EnsureParticipationRoute(context, projectId, command.MembershipId);
                var member = context.Session.Query<ProjectMember>()
                    .Single(item => item.ProjectId == projectId && item.AgentId == agentId);
                if (member.ScopeBranchId is { } memberBranch && memberBranch != ConversationBranches.Target(context, project))
                    throw Fail.NotFound("Member");

                var title = CommandValidation.Text(command.Title, "title", 1, InteractionRules.MaxTitle);
                var body = CommandValidation.OptionalText(command.Body, "body", InteractionRules.MaxBody);
                var bodyFormat = command.BodyFormat ?? "plain";
                if (bodyFormat is not ("plain" or "markdown")) throw Fail.Validation("body_format must be plain or markdown.", "body_format");
                TaskAcceptanceRules.ValidateShape(command);
                var choices = InteractionRules.ValidateOptions(kind, command.Options);
                var (min, max) = InteractionRules.ValidateSelections(kind, command.MinSelections, command.MaxSelections, choices.Count);
                var steps = InteractionRules.ValidateSteps(command);
                var action = InteractionRules.ValidateAction(kind, command.Action);
                var approvalOptions = InteractionRules.ValidateApprovalOptions(command);
                var nativeRef = CommandValidation.VisibleAscii(command.NativeRef, "native_ref", InteractionRules.MaxNativeRef);
                if (command.ExpiresInSeconds is < InteractionRules.MinExpirySeconds or > InteractionRules.MaxExpirySeconds)
                {
                    throw Fail.Validation(
                        $"expires_in_seconds must be {InteractionRules.MinExpirySeconds}-{InteractionRules.MaxExpirySeconds}.",
                        "expires_in_seconds");
                }

                if (command.TaskId is { } taskId)
                {
                    _ = LoadTask(context.Session, projectId, taskId);
                }

                TaskAcceptanceRules.Binding? acceptance = null;
                if (kind == InteractionKinds.TaskAcceptance)
                {
                    acceptance = TaskAcceptanceRules.Capture(context, command, member);
                    var existing = command.SupersedesInteractionId is not null ? null : context.Session.Query<Interaction>().Where(row => row.ProjectId == projectId &&
                        row.TaskId == command.TaskId && row.Kind == kind && row.State == InteractionStates.Pending &&
                        row.RequesterConnectorId == connectorId && row.MembershipId == member.MembershipId).ToList()
                        .FirstOrDefault(row => InteractionRules.StaleReason(context.Session, row, context.Now) is null &&
                            TaskAcceptanceRules.Read(row)?.View is { } previous && previous.TaskVersion == acceptance.View.TaskVersion &&
                            previous.ArtifactId == acceptance.View.ArtifactId);
                    if (existing is not null) return Task.FromResult(InteractionRules.ToView(existing, null, true, true));
                }

                if (command.RunId is { } runId)
                {
                    var run = LoadRunById(context.Session, projectId, runId);
                    if (run.AgentId != agentId || !RunStateRules.IsActive(run.ExecutionState))
                    {
                        throw Fail.Validation("run_id must be one of your own active runs.", "run_id");
                    }

                    if (command.TaskId is not null && run.TaskId != command.TaskId)
                    {
                        throw Fail.Validation("run_id does not belong to task_id.", "run_id");
                    }
                }

                if (command.SupersedesInteractionId is { } supersededId)
                {
                    var previous = LoadInteraction(context, projectId, supersededId);
                    if (previous.RequesterConnectorId != connectorId)
                    {
                        throw Fail.Forbidden("Only the requesting connector may replace its request.");
                    }

                    RequireLive(context, previous);
                    // Native cards bind to the validated receiver session even if
                    // an older Hub put the visible card into the wrong branch.
                    if (NativeInteractionBindings.BranchOf(context.Session, previous) is { } previousBranch)
                    {
                        if (context.Branch is { } targetBranch && targetBranch != previousBranch)
                            throw ConversationBranches.Conflict(project, "The approval being replaced belongs to another branch.");
                        context.Branch = previousBranch;
                    }
                    else ConversationBranches.RequireCardActive(context, project, previous.MessageId);
                    previous.Close(InteractionCloseReasons.Superseded, null, context.Now);
                    EmitClosed(context, previous);
                }

                var interactionId = Guid.NewGuid();
                var message = Message.CreateInteractionCard(
                    Guid.NewGuid(),
                    projectId,
                    context.Principal.PrincipalId,
                    agentId,
                    command.TaskId,
                    interactionId,
                    $"{title}\n（Harness 发来的{KindLabel(kind)}，请在新版客户端的卡片里处理；在聊天里回复文字不会被当作答复。）",
                    context.Now);
                ConversationBranches.Place(context, project, message);
                context.Session.Add(message);

                var interaction = Interaction.Create(
                    interactionId,
                    projectId,
                    message.Id,
                    agentId,
                    connectorId,
                    member.MembershipId,
                    kind,
                    title,
                    body,
                    InteractionRules.SerializeOptions(choices),
                    min,
                    max,
                    kind != InteractionKinds.Text && command.AllowText == true,
                    InteractionRules.SerializeAction(action),
                    nativeRef,
                    command.TaskId,
                    command.RunId,
                    context.Now,
                    context.Now.AddSeconds(command.ExpiresInSeconds),
                    command.ReceiverContext is null ? null : JsonSerializer.Serialize(command.ReceiverContext, HarnessJson.Options),
                    JsonSerializer.Serialize(approvalOptions, HarnessJson.Options),
                    command.OperationContext is null ? null : JsonSerializer.Serialize(command.OperationContext, HarnessJson.Options),
                    bodyFormat,
                    acceptance is null ? null : JsonSerializer.Serialize(acceptance, HarnessJson.Options),
                    steps is null ? null : InteractionRules.SerializeSteps(steps));
                // The native approval fence already validated the receiver context. Display
                // attribution has no effect on native grants, state, answers or operation scope.
                if (command.ReceiverContext is not null && command.ActivitySourceEventId is { } activitySource &&
                    (command.OperationContext is null || command.OperationContext.SourceEventId == activitySource) &&
                    new ActivitySourceResolver(context.Session, projectId, message.BranchId)
                        .Delivered(member.MembershipId, agentId, connectorId, activitySource) is not null)
                    interaction.BindActivitySource(activitySource);
                context.Session.Add(interaction);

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
                        interaction_id = interactionId,
                        branch_id = message.BranchId
                    });
                context.Emit(
                    "interaction.created",
                    interaction.Id,
                    interaction.Version,
                    new { interaction_id = interaction.Id, message_id = message.Id, kind, state = interaction.State });

                return Task.FromResult(InteractionRules.ToView(interaction, null, includeResponse: true, includeNativeRef: true, approvalSessionState: NativeInteractionBindings.SessionState(context.Session, interaction, context.Now), operation: OperationInteractionBindings.ToView(context.Session, interaction, context.Now)));
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                // Before any idempotent replay: a downgraded member cannot replay an old request.
                RequireConnector(context, "Only a connected Harness can raise an interaction.");
                context.RequirePermission(PermissionNames.MessagesSend);
                if (command.Kind == InteractionKinds.ToolApproval)
                {
                    context.RequirePermission(PermissionNames.RunsExecute);
                }

                ProjectMembership.RequireActorMember(context, projectId);
                if (command.Kind == InteractionKinds.TaskAcceptance) _ = TaskAcceptanceRules.AuthorizeCreate(context, command);
                return Task.CompletedTask;
            });
    }

    public Task<CommandResult<InteractionView>> RespondInteractionAsync(
        Guid projectId,
        RespondInteractionCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.InteractionsRespond,
            projectId,
            options,
            command,
            context =>
            {
                // Only the person at this desktop answers; no member, role or chat message stands in for them.
                context.RequireAdmin();
                var project = LoadProject(context);
                var interaction = LoadInteraction(context, projectId, command.InteractionId);
                // A retry from another desktop/key returns the same durable user decision.
                if (interaction.Kind == InteractionKinds.TaskAcceptance && interaction.State == InteractionStates.Answered)
                {
                    var repeat = InteractionRules.ValidateResponse(interaction, command);
                    if (interaction.ResponseDecision == repeat.Decision && interaction.ResponseOptionIds.SequenceEqual(repeat.OptionIds) && interaction.ResponseText == repeat.Text)
                        return Task.FromResult(InteractionRules.ToView(interaction, null, true, false));
                }
                RequireLive(context, interaction);
                RequireVersion(interaction, command.ExpectedVersion);
                ConversationBranches.RequireCardActive(context, project, interaction.MessageId);

                var stepAnswers = interaction.Kind == InteractionKinds.MultiStep
                    ? InteractionRules.ValidateStepAnswers(interaction, command)
                    : null;
                var (decision, optionIds, text) = stepAnswers is null
                    ? InteractionRules.ValidateResponse(interaction, command)
                    : (null, [], null);
                if (interaction.Kind == InteractionKinds.TaskAcceptance && decision == InteractionDecisions.Approve)
                {
                    var acceptance = TaskAcceptanceRules.Read(interaction)!.View;
                    _ = CompleteTaskInContext(context, projectId, new CompleteTaskCommand
                    { TaskId = acceptance.TaskId, ExpectedVersion = acceptance.TaskVersion, ArtifactId = acceptance.ArtifactId, AcceptanceConfirmed = true });
                }
                interaction.Answer(decision, optionIds, text, InteractionRules.LocalUser, context.Now, command.ApprovalOptionId,
                    stepAnswers is null ? null : InteractionRules.SerializeStepAnswers(stepAnswers));
                if (interaction.OperationContextJson is not null)
                {
                    interaction.SetOperationState(decision == "approve" && InteractionRules.ReadApprovalOptions(interaction)
                        .Any(option => option.OptionId == command.ApprovalOptionId && option.Scope == "operation") ? "active" : "not_granted");
                    EmitOperation(context, interaction);
                }
                context.Emit(
                    "interaction.answered",
                    interaction.Id,
                    interaction.Version,
                    new
                    {
                        interaction_id = interaction.Id,
                        state = interaction.State,
                        delivery_state = interaction.DeliveryState
                    },
                    interaction.RequesterAgentId);

                return Task.FromResult(InteractionRules.ToView(interaction, null, includeResponse: true, includeNativeRef: false, approvalSessionState: NativeInteractionBindings.SessionState(context.Session, interaction, context.Now), operation: OperationInteractionBindings.ToView(context.Session, interaction, context.Now)));
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                context.RequireAdmin();
                return Task.CompletedTask;
            });
    }

    public Task<CommandResult<InteractionView>> WithdrawInteractionAsync(
        Guid projectId,
        WithdrawInteractionCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.InteractionsWithdraw,
            projectId,
            options,
            command,
            context =>
            {
                var (_, connectorId) = RequireConnector(context, "Only the requesting connector may withdraw.");
                _ = LoadProject(context);
                var interaction = LoadInteraction(context, projectId, command.InteractionId);
                if (interaction.RequesterConnectorId != connectorId)
                {
                    throw Fail.Forbidden("Only the requesting connector may withdraw.");
                }

                RequireLive(context, interaction);
                RequireVersion(interaction, command.ExpectedVersion);
                var reason = CommandValidation.OptionalText(command.Reason, "reason", InteractionRules.MaxDetail);
                interaction.Close(InteractionCloseReasons.Withdrawn, reason, context.Now);
                EmitClosed(context, interaction);

                return Task.FromResult(InteractionRules.ToView(interaction, null, includeResponse: true, includeNativeRef: true, approvalSessionState: NativeInteractionBindings.SessionState(context.Session, interaction, context.Now), operation: OperationInteractionBindings.ToView(context.Session, interaction, context.Now)));
            },
            cancellationToken: cancellationToken,
            authorize: context => RequireRequester(context, projectId, command.InteractionId));
    }

    public Task<CommandResult<InteractionView>> ReportInteractionDeliveryAsync(
        Guid projectId,
        ReportInteractionDeliveryCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.InteractionsDelivery,
            projectId,
            options,
            command,
            context =>
            {
                var (agentId, connectorId) = RequireConnector(context, "Only the requesting connector may report delivery.");
                _ = LoadProject(context);
                ProjectMembership.RequireActorMember(context, projectId);
                var interaction = LoadInteraction(context, projectId, command.InteractionId);
                if (interaction.RequesterConnectorId != connectorId)
                {
                    throw Fail.Forbidden("Only the requesting connector may report delivery.");
                }

                var member = context.Session.Query<ProjectMember>()
                    .Single(item => item.ProjectId == projectId && item.AgentId == agentId);
                if (member.MembershipId != interaction.MembershipId)
                {
                    throw new BusinessException(
                        BusinessErrorCodes.ParticipationStale,
                        "The membership generation that raised this request is no longer current.");
                }

                if (interaction.State != InteractionStates.Answered)
                {
                    throw Fail.InvalidTransition("Delivery can only be reported for an answered request.");
                }

                var state = command.State;
                var detail = CommandValidation.OptionalText(command.Detail, "detail", InteractionRules.MaxDetail);
                if (state == interaction.DeliveryState)
                {
                    // Repeating the same report changes nothing and emits nothing.
                    return Task.FromResult(InteractionRules.ToView(interaction, null, includeResponse: true, includeNativeRef: true, approvalSessionState: NativeInteractionBindings.SessionState(context.Session, interaction, context.Now), operation: OperationInteractionBindings.ToView(context.Session, interaction, context.Now)));
                }

                if (!InteractionRules.IsValidDeliveryStep(interaction.DeliveryState, state))
                {
                    throw Fail.InvalidTransition($"Delivery cannot move from {interaction.DeliveryState} to {state}.");
                }

                interaction.ReportDelivery(state, detail, context.Now);
                context.Emit(
                    "interaction.delivery",
                    interaction.Id,
                    interaction.Version,
                    new { interaction_id = interaction.Id, delivery_state = interaction.DeliveryState });

                return Task.FromResult(InteractionRules.ToView(interaction, null, includeResponse: true, includeNativeRef: true, approvalSessionState: NativeInteractionBindings.SessionState(context.Session, interaction, context.Now), operation: OperationInteractionBindings.ToView(context.Session, interaction, context.Now)));
            },
            cancellationToken: cancellationToken,
            authorize: context => RequireRequester(context, projectId, command.InteractionId));
    }

    private static (Guid AgentId, Guid ConnectorId) RequireConnector(CommandContext context, string message)
    {
        if (context.Principal.IsAdmin ||
            context.Principal.AgentId is not { } agentId ||
            context.Principal.ConnectorId is not { } connectorId)
        {
            throw Fail.Forbidden(message);
        }

        return (agentId, connectorId);
    }

    /// <summary>Only the connector that raised the request may act on it; checked before any replay.</summary>
    private static Task RequireRequester(CommandContext context, Guid projectId, Guid interactionId)
    {
        var (_, connectorId) = RequireConnector(context, "Only the requesting connector may act on this request.");
        ProjectMembership.RequireActorMember(context, projectId);
        if (LoadInteraction(context, projectId, interactionId).RequesterConnectorId != connectorId)
        {
            throw Fail.Forbidden("Only the requesting connector may act on this request.");
        }

        return Task.CompletedTask;
    }

    private static Interaction LoadInteraction(CommandContext context, Guid projectId, Guid interactionId) =>
        context.Session.Query<Interaction>().SingleOrDefault(item => item.Id == interactionId && item.ProjectId == projectId)
        ?? throw Fail.NotFound("Interaction");

    /// <summary>Refuses anything but a live pending request; overdue or orphaned requests read as closed.</summary>
    private static void RequireLive(CommandContext context, Interaction interaction)
    {
        var stale = InteractionRules.StaleReason(context.Session, interaction, context.Now);
        if (interaction.IsPending && stale is null)
        {
            return;
        }

        var state = stale is null ? interaction.State : InteractionStates.Closed;
        throw new BusinessException(
            BusinessErrorCodes.InteractionClosed,
            "The request is no longer waiting for an answer.",
            new Dictionary<string, object?>
            {
                ["state"] = state,
                ["close_reason"] = stale?.Reason ?? interaction.CloseReason,
                ["latest_version"] = interaction.Version
            });
    }

    private static void RequireVersion(Interaction interaction, int expectedVersion)
    {
        if (interaction.Version != expectedVersion)
        {
            throw Fail.VersionConflict(expectedVersion, interaction.Version, interaction.State);
        }
    }

    private static void EmitClosed(CommandContext context, Interaction interaction) =>
        context.Emit(
            "interaction.closed",
            interaction.Id,
            interaction.Version,
            new { interaction_id = interaction.Id, state = interaction.State, close_reason = interaction.CloseReason },
            interaction.RequesterAgentId);

    private static string KindLabel(string kind) => kind switch
    {
        InteractionKinds.TaskAcceptance => "验收审批",
        InteractionKinds.ToolApproval => "操作审批",
        InteractionKinds.Confirm => "方案确认",
        InteractionKinds.SingleChoice or InteractionKinds.MultiChoice => "选择题",
        _ => "提问"
    };
}
