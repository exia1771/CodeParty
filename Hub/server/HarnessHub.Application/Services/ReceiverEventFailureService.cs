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

/// <summary>Independent failure channel, which can describe a stale session without rebinding it.</summary>
public sealed class ReceiverEventFailureService(IDataSessionFactory sessions, IPrincipalAccessor accessor,
    IConnectorAuthenticator authenticator, IClock clock, IEventNotifier notifier) : IReceiverEventFailureService
{
    public async Task<ReceiverEventFailureView> ReportAsync(Guid projectId, ReportReceiverEventFailureCommand command,
        CancellationToken cancellationToken = default)
    {
        var now = clock.UtcNow;
        if (command.MembershipId == Guid.Empty || command.ReceiverInstanceId == Guid.Empty || command.EventId == Guid.Empty ||
            command.Generation < 0 || command.Attempts is < 1 or > 100000 || command.ErrorCode != ReceiverErrorCodes.ParticipationStale ||
            command.FailedAt == default || command.FailedAt > now.AddMinutes(5))
            throw Fail.Validation("A valid terminal participation_stale event failure is required.");
        var principal = await authenticator.RevalidateAsync(accessor.Current, cancellationToken);
        if (principal.IsAdmin || principal.AgentId is null || principal.ConnectorId is null)
            throw Fail.Forbidden("Only the selected receiver connector may report an event failure.");
        if (!principal.CanAccess(projectId)) throw Fail.NotFound("Project");
        await using var session = await sessions.BeginWriteAsync(cancellationToken);
        var context = new CommandContext(session, principal, projectId, now, Guid.NewGuid(), "req-" + Guid.NewGuid().ToString("N"));
        ProjectMembership.RequireActorMember(context, projectId);
        var project = session.Query<Project>().SingleOrDefault(item => item.Id == projectId && item.ArchivedAt == null) ?? throw Fail.NotFound("Project");
        var member = session.Query<ProjectMember>().SingleOrDefault(item => item.ProjectId == projectId && item.MembershipId == command.MembershipId && item.AgentId == principal.AgentId)
            ?? throw new BusinessException(BusinessErrorCodes.ParticipationStale, "The failure belongs to an old membership.");
        var connectorId = principal.ConnectorId.Value;
        var lease = session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
        if (member.ParticipationConnectorId != connectorId || lease?.IsHeldBy(command.ReceiverInstanceId, now) != true)
            throw new BusinessException(BusinessErrorCodes.ParticipationStale, "The selected receiver instance has changed.");
        var (source, branchId) = ReceiverEventFailures.Source(session, project, member, connectorId, command.EventId);
        if (command.BranchId is { } named && named != branchId) throw Fail.Validation("The failure branch must match the source delivery.", "branch_id");
        var route = BranchSessions.Find(session, member, project, branchId);
        if (route is not null && command.Generation > route.SessionGeneration)
            throw Fail.Validation("The failed generation cannot be newer than the route.", "generation");
        var row = session.Query<ReceiverEventFailure>().SingleOrDefault(item => item.ProjectId == projectId && item.MembershipId == member.MembershipId &&
            item.ConnectorId == connectorId && item.EventId == source.EventId);
        if (row is null)
        {
            row = ReceiverEventFailure.Create(projectId, member.MembershipId, connectorId, command.ReceiverInstanceId, source.EventId,
                branchId, command.Generation, command.ErrorCode, command.Attempts, command.FailedAt);
            session.Add(row);
            context.Emit("receiver.event_failed", row.FailureId, null, new
            { failure_id = row.FailureId, membership_id = member.MembershipId, event_id = row.EventId, branch_id = row.BranchId, error_code = row.ErrorCode });
        }
        // A replacement process may retry a durable report whose response was lost.
        // It proves its current lease above but never rewrites the original instance.
        else if (row.Generation != command.Generation || row.ErrorCode != command.ErrorCode)
            throw Fail.InvalidTransition("The original terminal event failure cannot be replaced.");
        var cursor = await context.FlushEventsAsync(cancellationToken);
        var view = ReceiverEventFailures.View(session, row, now, admin: false);
        await session.SaveChangesAsync(cancellationToken);
        await session.CommitAsync(cancellationToken);
        if (cursor > 0) notifier.Notify(projectId, cursor);
        return view;
    }
}
