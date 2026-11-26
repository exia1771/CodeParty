using System.Text.Json.Nodes;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public async Task<IReadOnlyList<ReceiverEventFailureView>> GetReceiverEventFailuresAsync(Guid projectId, Guid? branchId,
        CancellationToken cancellationToken = default)
    {
        if (!accessor.Current.IsAdmin) throw Fail.Forbidden("Only the desktop can read receiver event failures.");
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        if (!session.Query<Project>().Any(item => item.Id == projectId && item.ArchivedAt == null)) throw Fail.NotFound("Project");
        // Include terminal redeliveries so every view can retire its local failure card deterministically.
        return session.Query<ReceiverEventFailure>().Where(item => item.ProjectId == projectId && (branchId == null || item.BranchId == branchId))
            .OrderByDescending(item => item.FailedAt).Take(100).ToList()
            .Select(row => ReceiverEventFailures.View(session, row, clock.UtcNow, admin: true)).ToArray();
    }

    public Task<CommandResult<ReceiverEventFailureView>> RetryReceiverEventAsync(Guid projectId, RetryReceiverEventCommand command,
        CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.receivers.retry_event", projectId, options, command, context =>
        {
            var failure = Failure(context, command.FailureId);
            if (failure.RetryEventId is not null) return Task.FromResult(ReceiverEventFailures.View(context.Session, failure, context.Now, true));
            var view = ReceiverEventFailures.View(context.Session, failure, context.Now, true);
            if (!view.CanRetry) throw Fail.InvalidTransition("This event cannot be redelivered: " + view.CannotRetryReason);
            var (member, _, _) = ReceiverTurnControls.RequireIdentity(context, failure.MembershipId,
                command.ExpectedConnectorId, command.ExpectedReceiverInstanceId, command.ExpectedGeneration, failure.BranchId);
            var project = context.Session.Query<Project>().Single(item => item.Id == projectId);
            var (source, _) = ReceiverEventFailures.Source(context.Session, project, member, failure.ConnectorId, failure.EventId);
            var payload = JsonNode.Parse(source.PayloadJson)!.AsObject();
            payload["retry_of_event_id"] = source.EventId;
            payload["failure_id"] = failure.FailureId;
            payload["branch_id"] = failure.BranchId;
            var retry = context.Emit(source.Type, source.EntityId, source.EntityVersion, payload);
            context.NotifyAmbient(retry, member.AgentId, member.MembershipId, command.ExpectedConnectorId);
            // RequireIdentity already proved it is open; this must never activate or reopen a session.
            context.DeliverInBranch(retry, project, failure.BranchId, activate: false);
            failure.Retried(retry.EventId, context.Now);
            context.Emit("receiver.event_retry_requested", failure.FailureId, null,
                new { failure_id = failure.FailureId, membership_id = member.MembershipId, event_id = failure.EventId,
                    retry_event_id = retry.EventId, branch_id = failure.BranchId });
            return Task.FromResult(ReceiverEventFailures.View(context.Session, failure, context.Now, true));
        }, cancellationToken: cancellationToken, authorize: context =>
        {
            context.RequireAdmin();
            if (command.FailureId == Guid.Empty || command.ExpectedConnectorId == Guid.Empty || command.ExpectedReceiverInstanceId == Guid.Empty || command.ExpectedGeneration < 0)
                throw Fail.Validation("The event retry requires the current receiver session identity.");
            var failure = Failure(context, command.FailureId);
            _ = ReceiverTurnControls.RequireIdentity(context, failure.MembershipId, command.ExpectedConnectorId,
                command.ExpectedReceiverInstanceId, command.ExpectedGeneration, failure.BranchId);
            return Task.CompletedTask;
        });

    private static ReceiverEventFailure Failure(CommandContext context, Guid failureId) =>
        context.Session.Query<ReceiverEventFailure>().SingleOrDefault(item => item.ProjectId == context.ProjectId && item.FailureId == failureId)
        ?? throw Fail.NotFound("Receiver event failure");
}
