using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Membership;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class CommandService
{
    public Task<CommandResult<ParticipationReceiptView>> RecordParticipationReceiptAsync(
        Guid projectId,
        ParticipationReceiptCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            CommandOperations.ParticipationReceipt,
            projectId,
            options,
            command,
            context =>
            {
                if (context.Principal.IsAdmin ||
                    context.Principal.AgentId is null ||
                    context.Principal.ConnectorId is null)
                {
                    throw Fail.Forbidden("Only an authenticated connector can report participation.");
                }

                var project = LoadProject(context);
                ProjectMembership.RequireActorMember(context, projectId);
                var member = context.Session.Query<ProjectMember>()
                    .SingleOrDefault(item =>
                        item.ProjectId == projectId &&
                        item.AgentId == context.Principal.AgentId.Value)
                    ?? throw Fail.NotFound("Membership");
                if (member.MembershipId != command.MembershipId)
                {
                    throw new BusinessException(
                        BusinessErrorCodes.ParticipationStale,
                        "The membership generation is no longer current.");
                }

                if (member.ParticipationConnectorId is null ||
                    member.ParticipationConnectorId != context.Principal.ConnectorId)
                {
                    throw Fail.Forbidden("Only the selected participation connector may report this receipt.");
                }

                var contextVersion = CommandValidation.VisibleAscii(
                    command.ContextVersion,
                    "context_version",
                    128);
                var state = command.State.Trim().ToLowerInvariant();
                if (state is not ("loaded" or "waiting" or "blocked"))
                {
                    throw Fail.Validation("state must be loaded, waiting or blocked.", "state");
                }

                var detail = CommandValidation.OptionalText(command.Detail, "detail", 2000);
                var eventCursor = context.Session.Query<EventRecord>()
                    .Where(record => record.ProjectId == projectId)
                    .Select(record => (long?)record.Seq)
                    .Max() ?? 0;
                var currentVersion = ConversationBranches.ContextVersion(project, eventCursor);
                if (!string.Equals(contextVersion, currentVersion, StringComparison.Ordinal))
                {
                    throw new BusinessException(
                        BusinessErrorCodes.ParticipationStale,
                        "The context version is no longer current. Reload the context and retry the receipt.");
                }

                var existing = context.Session.Query<ParticipationReceipt>()
                    .SingleOrDefault(item =>
                        item.ProjectId == projectId &&
                        item.MembershipId == member.MembershipId &&
                        item.ConnectorId == context.Principal.ConnectorId.Value);

                if (existing is not null &&
                    existing.ContextVersion == contextVersion &&
                    existing.State == state &&
                    existing.Detail == detail)
                {
                    return Task.FromResult(ToView(existing));
                }

                if (existing is null)
                {
                    existing = ParticipationReceipt.Create(
                        Guid.NewGuid(),
                        projectId,
                        member.AgentId,
                        member.MembershipId,
                        context.Principal.ConnectorId.Value,
                        contextVersion,
                        state,
                        detail,
                        context.Now);
                    context.Session.Add(existing);
                }
                else
                {
                    existing.Update(contextVersion, state, detail, context.Now);
                }

                context.Emit(
                    "participation.receipt",
                    member.AgentId,
                    null,
                    new
                    {
                        membership_id = member.MembershipId,
                        connector_id = existing.ConnectorId,
                        context_version = existing.ContextVersion,
                        state = existing.State
                    },
                    member.AgentId);

                return Task.FromResult(ToView(existing));
            },
            cancellationToken: cancellationToken);
    }

    private static ParticipationReceiptView ToView(ParticipationReceipt receipt) => new()
    {
        MembershipId = receipt.MembershipId,
        ConnectorId = receipt.ConnectorId,
        ContextVersion = receipt.ContextVersion,
        State = receipt.State,
        Detail = receipt.Detail,
        UpdatedAt = receipt.UpdatedAt
    };
}
