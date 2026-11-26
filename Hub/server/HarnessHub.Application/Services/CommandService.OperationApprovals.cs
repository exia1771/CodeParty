using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Interactions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class CommandService
{
    public Task<CommandResult<InteractionView>> UseInteractionApprovalAsync(Guid projectId,
        UseInteractionApprovalCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAsync(CommandOperations.InteractionsApprovalUse, projectId, options, command, context =>
        {
            var card = LoadInteraction(context, projectId, command.InteractionId);
            // FenceControl already validates the current identity, chosen scope, source and lifetime
            // before any replay. The write transaction serializes this authorization ledger.
            if (OperationInteractionBindings.Record(card, OperationInteractionBindings.ValidateAction(command.Action)))
                EmitOperation(context, card);
            return Task.FromResult(OperationView(context, card));
        }, cancellationToken: cancellationToken,
        authorize: context => RequireRequester(context, projectId, command.InteractionId));

    public Task<CommandResult<InteractionView>> FinishInteractionApprovalAsync(Guid projectId,
        FinishInteractionApprovalCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAsync(CommandOperations.InteractionsApprovalFinish, projectId, options, command, context =>
        {
            var card = LoadInteraction(context, projectId, command.InteractionId);
            // Terminal records are immutable; a late completed receipt cannot revive a revoked grant.
            if (card.OperationState is "pending" or "active" or "not_granted")
            {
                card.SetOperationState(command.State);
                EmitOperation(context, card);
            }
            return Task.FromResult(OperationView(context, card));
        }, cancellationToken: cancellationToken,
        authorize: context => RequireRequester(context, projectId, command.InteractionId));

    public Task<CommandResult<InteractionView>> RevokeInteractionApprovalAsync(Guid projectId,
        RevokeInteractionApprovalCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAsync(CommandOperations.InteractionsApprovalRevoke, projectId, options, command, context =>
        {
            context.RequireAdmin();
            var card = LoadInteraction(context, projectId, command.InteractionId);
            RequireVersion(card, command.ExpectedVersion);
            if (card.OperationState != "active") throw Fail.InvalidTransition("Only an active operation approval can be revoked.");
            card.SetOperationState("revoked");
            EmitOperation(context, card);
            return Task.FromResult(OperationView(context, card));
        }, cancellationToken: cancellationToken, authorize: context =>
        {
            context.RequireAdmin();
            return Task.CompletedTask;
        });

    private static InteractionView OperationView(CommandContext context, Interaction card) => InteractionRules.ToView(card,
        InteractionRules.StaleReason(context.Session, card, context.Now), true, !context.Principal.IsAdmin,
        NativeInteractionBindings.SessionState(context.Session, card, context.Now), OperationInteractionBindings.ToView(context.Session, card, context.Now));

    private static void EmitOperation(CommandContext context, Interaction card) => context.Emit("interaction.operation", card.Id, card.Version,
        new { interaction_id = card.Id, operation_state = card.OperationState, approved_steps = OperationInteractionBindings.Actions(card).Count });
}
