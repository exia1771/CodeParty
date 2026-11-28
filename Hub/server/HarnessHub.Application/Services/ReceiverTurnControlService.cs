using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Events;
using HarnessHub.Application.Membership;
using HarnessHub.Application.Security;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>A control channel independent of inbox processing and the current native prompt.</summary>
public sealed class ReceiverTurnControlService(IDataSessionFactory sessions, IPrincipalAccessor accessor,
    IConnectorAuthenticator authenticator, IClock clock, IEventNotifier notifier) : IReceiverTurnControlService
{
    public async Task<ReceiverTurnControlSyncResult> SyncAsync(Guid projectId, ReceiverTurnControlSyncCommand command,
        CancellationToken cancellationToken = default)
    {
        if (command.ReceiverInstanceId == Guid.Empty || command.MembershipId == Guid.Empty || command.Generation < 0 ||
            ((command.ExecutionId is null) != (command.ActionId is null)) ||
            (command.ExecutionId is not null && (command.ExecutionId == Guid.Empty || !ReceiverTurnControls.ValidAction(command.ActionId))))
            throw Fail.Validation("Turn control synchronization requires a valid current route and optional complete turn identity.");
        var principal = await authenticator.RevalidateAsync(accessor.Current, cancellationToken);
        if (principal.IsAdmin || principal.ConnectorId is null || principal.AgentId is null)
            throw Fail.Forbidden("Only the selected receiver connector may synchronize turn controls.");
        if (!principal.CanAccess(projectId)) throw Fail.NotFound("Project");
        var isWrite = command.Receipt is not null;
        await using var session = isWrite
            ? await sessions.BeginWriteAsync(cancellationToken)
            : await sessions.BeginReadAsync(cancellationToken);
        var context = new CommandContext(session, principal, projectId, clock.UtcNow, Guid.NewGuid(), "req-" + Guid.NewGuid().ToString("N"));
        ProjectMembership.RequireActorMember(context, projectId);
        // branch-sessions.md §8: stops are scoped to one route session; base-session rows keep branch_id null.
        var (member, route, resolvedBranch) = ReceiverTurnControls.RequireIdentity(context, command.MembershipId, principal.ConnectorId.Value,
            command.ReceiverInstanceId, command.Generation, command.BranchId);
        Guid? stopBranch = route is BranchSession ? resolvedBranch : null;
        if (member.AgentId != principal.AgentId) throw Fail.Forbidden("The turn-control route belongs to another member.");
        var project = session.Query<Project>().SingleOrDefault(row => row.Id == projectId && row.ArchivedAt == null)
            ?? throw Fail.NotFound("Project");

        if (command.Receipt is { } receipt)
        {
            if (receipt.RequestId == Guid.Empty || receipt.ExecutionId == Guid.Empty || !ReceiverTurnControls.ValidAction(receipt.ActionId) ||
                receipt.State is not ("interrupted" or "already_finished" or "failed") ||
                (receipt.State == "failed" ? receipt.ErrorCode is not ("interrupt_unconfirmed" or "control_unavailable") : receipt.ErrorCode is not null))
                throw Fail.Validation("The stop receipt has an invalid identity, state or error code.", "receipt");
            var row = session.Query<ReceiverTurnStop>().SingleOrDefault(item => item.RequestId == receipt.RequestId && item.ProjectId == projectId &&
                item.MembershipId == member.MembershipId && item.ConnectorId == principal.ConnectorId &&
                item.ReceiverInstanceId == command.ReceiverInstanceId && item.Generation == command.Generation && item.BranchId == stopBranch)
                ?? throw Fail.NotFound("Turn stop request");
            if (row.ExecutionId != receipt.ExecutionId || row.ActionId != receipt.ActionId)
                throw new BusinessException(BusinessErrorCodes.ParticipationStale, "The stop receipt belongs to another prompt attempt.");
            if (row.State == "requested")
            {
                row.Complete(receipt.State, receipt.ErrorCode, context.Now);
                Changed(context, row);
            }
            else if (row.State != receipt.State || row.ErrorCode != receipt.ErrorCode)
                throw Fail.InvalidTransition("A terminal turn-stop receipt cannot be replaced.");
        }

        var pending = session.Query<ReceiverTurnStop>().Where(row => row.ProjectId == projectId && row.MembershipId == member.MembershipId &&
            row.ConnectorId == principal.ConnectorId && row.ReceiverInstanceId == command.ReceiverInstanceId && row.Generation == command.Generation && row.BranchId == stopBranch &&
            row.State == "requested").OrderByDescending(row => row.Id).ToList();
        // A delayed poll is not proof that a different turn has ended. Only an exact
        // receipt changes state. Return an older request for explicit already_finished
        // acknowledgement when needed; the receiver must compare its actual local turn
        // at response-processing time before touching any native cancellation API.
        var current = pending.FirstOrDefault(request => request.State == "requested" &&
            request.ExecutionId == command.ExecutionId && request.ActionId == command.ActionId) ??
            pending.Where(request => request.State == "requested").OrderBy(request => request.Id).FirstOrDefault();
        if (isWrite)
        {
            if (context.Events.Count > 0 && project.GroupProjectId is { } parentId)
                context.EmitFor(parentId, "receiver.turn_stop_updated", project.Id, null,
                    new { conversation_project_id = project.Id, membership_id = member.MembershipId });
            var cursor = await context.FlushEventsAsync(cancellationToken);
            await session.SaveChangesAsync(cancellationToken);
            await session.CommitAsync(cancellationToken);
            foreach (var changedProject in context.Events.Select(row => row.ProjectId).Distinct()) notifier.Notify(changedProject, cursor);
        }
        return new ReceiverTurnControlSyncResult { StopRequest = current is null ? null : ReceiverTurnControls.View(current) };
    }

    private static void Changed(CommandContext context, ReceiverTurnStop row) => context.Emit("receiver.turn_stop_updated", row.RequestId,
        null, new { request_id = row.RequestId, membership_id = row.MembershipId, state = row.State });
}
