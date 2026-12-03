using HarnessHub.Application.Errors;
using HarnessHub.Application.Commands;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public Task<CommandResult<SendMessageResult>> ResumeReceiverTurnAsync(Guid projectId,
        ResumeReceiverTurnCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.receivers.resume_turn", projectId, options, command, context =>
        {
            context.RequireAdmin();
            var stop = LoadResumeStop(context, command.StopRequestId);
            var (member, _, stopBranch) = ReceiverTurnControls.RequireIdentity(context, stop.MembershipId, stop.ConnectorId,
                stop.ReceiverInstanceId, stop.Generation, stop.BranchId);
            var existing = ReceiverTurnResumes.Existing(context.Session, stop);
            if (existing is not null) return Task.FromResult(MessageResult(existing));
            var eligibility = ReceiverTurnResumes.Check(context.Session, stop, context.Now);
            if (!eligibility.Allowed) throw new BusinessException(eligibility.Code, eligibility.Message);
            var message = Message.Create(Guid.NewGuid(), projectId, context.Principal.PrincipalId, null, null, null,
                eligibility.TaskId, "继续刚才暂停的工作。", [member.AgentId], ReceiverTurnResumes.MessageKey(stop.RequestId), context.Now,
                authorKind: Contracts.Queries.MessageAuthorKinds.System);
            // branch-sessions.md §8: the continuation goes to the branch of the stopped turn's session.
            var project = context.Session.Query<Project>().Single(item => item.Id == projectId);
            context.Branch = stopBranch;
            ConversationBranches.Place(context, project, message);
            context.Session.Add(message);
            var created = context.Emit("message.created", message.Id, null, new
            {
                message_id = message.Id, thread_id = message.Id, task_id = message.TaskId,
                author_principal_id = message.AuthorPrincipalId, author_agent_id = message.AuthorAgentId,
                author_kind = Mapping.MessageOrigins.Of(message), branch_id = message.BranchId
            });
            // Pin this direct input to the original route, without any ambient group recipients.
            context.NotifyAmbient(created, member.AgentId, member.MembershipId, stop.ConnectorId);
            context.DeliverInBranch(created, project, stopBranch);
            context.Emit("receiver.turn_resume_requested", stop.RequestId, null,
                new { request_id = stop.RequestId, membership_id = member.MembershipId, message_id = message.Id });
            return Task.FromResult(MessageResult(message));
        }, cancellationToken: cancellationToken, authorize: context =>
        {
            context.RequireAdmin();
            if (command.StopRequestId == Guid.Empty) throw Fail.Validation("A stop request is required.", "stop_request_id");
            var stop = LoadResumeStop(context, command.StopRequestId);
            _ = ReceiverTurnControls.RequireIdentity(context, stop.MembershipId, stop.ConnectorId, stop.ReceiverInstanceId, stop.Generation, stop.BranchId);
            return Task.CompletedTask;
        });

    private static ReceiverTurnStop LoadResumeStop(CommandContext context, Guid requestId) =>
        context.Session.Query<ReceiverTurnStop>().SingleOrDefault(stop => stop.ProjectId == context.ProjectId && stop.RequestId == requestId)
        ?? throw Fail.NotFound("Turn stop request");

    private static SendMessageResult MessageResult(Message message) => new()
    { MessageId = message.Id, ThreadId = message.ParentMessageId ?? message.Id, CreatedAt = message.CreatedAt };

    public Task<CommandResult<ReceiverTurnStopView>> RequestReceiverTurnStopAsync(Guid projectId,
        RequestReceiverTurnStopCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.receivers.stop_turn", projectId, options, command, context =>
        {
            context.RequireAdmin();
            var (member, route, branchId) = ReceiverTurnControls.RequireIdentity(context, command.MembershipId, command.ExpectedConnectorId,
                command.ExpectedReceiverInstanceId, command.ExpectedGeneration, command.BranchId);
            var report = context.Session.Query<ReceiverReport>().SingleOrDefault(row => row.ProjectId == projectId && row.MembershipId == member.MembershipId);
            var lease = context.Session.Query<ReceiverLease>().SingleOrDefault(row => row.ConnectorId == command.ExpectedConnectorId);
            // branch-sessions.md §8: a branch session's turn comes from its own report element.
            var branchRow = route as BranchSession;
            Guid? stopBranch = branchRow is null ? null : branchId;
            var active = branchRow is null
                ? ReceiverTurnControls.Active(member, report, lease, context.Now)
                : ReceiverTurnControls.ActiveIn(member, branchRow, report, lease, context.Now);
            if (active?.ExecutionId != command.ExpectedExecutionId || active.ActionId != command.ExpectedActionId)
                throw new BusinessException(BusinessErrorCodes.ParticipationStale, "The requested native turn is no longer active.");
            if (!ReceiverTurnControls.CanStop(report))
                throw new BusinessException(BusinessErrorCodes.UnsupportedCapability, "The selected receiver does not support stopping the current turn.");
            var previous = ReceiverTurnControls.Latest(context.Session, member, route, stopBranch, command.ExpectedReceiverInstanceId, active.ExecutionId);
            if (previous is not null && previous.State != "failed") return Task.FromResult(ReceiverTurnControls.View(previous));
            var request = ReceiverTurnStop.Create(projectId, member.MembershipId, command.ExpectedConnectorId,
                command.ExpectedReceiverInstanceId, route.SessionGeneration, active.ExecutionId, active.ActionId, context.Now, stopBranch);
            context.Session.Add(request);
            var waitingIds = branchRow is null
                ? ReceiverTurnControls.Read(report)?.WaitingInteractionIds.ToArray() ?? []
                : ReceiverTurnControls.ReadBranch(branchRow)?.WaitingInteractionIds.ToArray() ?? [];
            foreach (var card in context.Session.Query<Interaction>().Where(row => row.ProjectId == projectId && row.RequesterConnectorId == command.ExpectedConnectorId &&
                waitingIds.Contains(row.Id) && row.State == "pending").ToList())
            {
                card.Close("withdrawn", null, context.Now);
                context.Emit("interaction.closed", card.Id, card.Version,
                    new { interaction_id = card.Id, state = card.State, close_reason = card.CloseReason });
            }
            context.Emit("receiver.turn_stop_requested", request.RequestId, null,
                new { request_id = request.RequestId, membership_id = member.MembershipId, state = request.State });
            return Task.FromResult(ReceiverTurnControls.View(request));
        }, cancellationToken: cancellationToken, authorize: context =>
        {
            context.RequireAdmin();
            if (command.MembershipId == Guid.Empty || command.ExpectedConnectorId == Guid.Empty || command.ExpectedReceiverInstanceId == Guid.Empty ||
                command.ExpectedGeneration < 0 || command.ExpectedExecutionId == Guid.Empty || !ReceiverTurnControls.ValidAction(command.ExpectedActionId))
                throw Fail.Validation("A stop request requires the exact active receiver turn identity.");
            _ = ReceiverTurnControls.RequireIdentity(context, command.MembershipId, command.ExpectedConnectorId,
                command.ExpectedReceiverInstanceId, command.ExpectedGeneration, command.BranchId);
            return Task.CompletedTask;
        });
}
