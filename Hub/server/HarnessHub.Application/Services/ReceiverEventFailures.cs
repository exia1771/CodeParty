using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

internal static class ReceiverEventFailures
{
    public static (EventRecord Event, Guid BranchId) Source(IDataSession session, Project project, ProjectMember member,
        Guid connectorId, Guid eventId)
    {
        var source = session.Query<EventRecord>().SingleOrDefault(item => item.ProjectId == project.Id && item.EventId == eventId)
            ?? throw Fail.NotFound("Source event");
        if (source.CreatedAt < member.JoinedAt) throw Fail.NotFound("Source delivery");
        var delivery = session.Query<InboxEntry>().SingleOrDefault(item => item.EventSeq == source.Seq && item.RecipientAgentId == member.AgentId &&
            (item.MembershipId == null || item.MembershipId == member.MembershipId) &&
            (item.ConnectorId == null || item.ConnectorId == connectorId)) ?? throw Fail.NotFound("Source delivery");
        var payload = JsonSerializer.Deserialize<JsonElement>(source.PayloadJson, HarnessJson.Options);
        Guid? interactionBranch = null;
        if (source.Type == "interaction.answered")
        {
            var card = session.Query<Interaction>().SingleOrDefault(item => item.ProjectId == project.Id && item.Id == source.EntityId);
            interactionBranch = card is null ? null : session.Query<Message>().Where(item => item.Id == card.MessageId).Select(item => (Guid?)item.BranchId).SingleOrDefault();
        }
        var branch = delivery.BranchId ?? interactionBranch ?? (payload.TryGetProperty("branch_id", out var value) && value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var id)
            ? id : BranchSessions.BaseBranch(member, project));
        return (source, branch);
    }

    public static ReceiverEventFailureView View(IDataSession session, ReceiverEventFailure failure, DateTimeOffset now, bool admin)
    {
        var member = session.Query<ProjectMember>().SingleOrDefault(item => item.ProjectId == failure.ProjectId && item.MembershipId == failure.MembershipId);
        var agent = member is null ? null : session.Query<Agent>().SingleOrDefault(item => item.Id == member.AgentId);
        var project = session.Query<Project>().Single(item => item.Id == failure.ProjectId);
        var route = member is null ? null : BranchSessions.Find(session, member, project, failure.BranchId);
        var lease = member?.ParticipationConnectorId is not { } connector ? null : session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connector);
        var reason = Reason(session, failure, project, member, route, lease, now);
        return new ReceiverEventFailureView
        {
            FailureId = failure.FailureId, MembershipId = failure.MembershipId, AgentId = member?.AgentId ?? Guid.Empty,
            AgentName = agent?.Name ?? Localization.ServerText.DepartedFriend(), EventId = failure.EventId, BranchId = failure.BranchId,
            Generation = failure.Generation, ErrorCode = failure.ErrorCode, Attempts = failure.Attempts, FailedAt = failure.FailedAt,
            RetryEventId = failure.RetryEventId, CanRetry = admin && reason is null, CannotRetryReason = reason,
            ExpectedConnectorId = member?.ParticipationConnectorId ?? failure.ConnectorId,
            ExpectedReceiverInstanceId = lease?.ReceiverInstanceId, ExpectedGeneration = route?.SessionGeneration ?? 0
        };
    }

    private static string? Reason(IDataSession session, ReceiverEventFailure failure, Project project, ProjectMember? member,
        IRouteSession? route, ReceiverLease? lease, DateTimeOffset now)
    {
        if (failure.RetryEventId is not null) return "already_retried";
        if (project.IsArchived || member?.ParticipationConnectorId != failure.ConnectorId ||
            !session.Query<Agent>().Any(item => item.Id == member.AgentId && !item.Archived) ||
            !session.Query<Connector>().Any(item => item.Id == failure.ConnectorId && item.RevokedAt == null)) return "route_changed";
        if (route is null || !BranchSessions.IsOpen(route)) return "session_closed";
        if (route.SessionGeneration > 0 && WorkspaceBindings.Receipt(route) is not { State: "ready" })
            return "session_not_ready";
        if (route.SessionGeneration > 0 && (WorkspaceBindings.Receipt(route)?.Generation != route.SessionGeneration ||
            WorkspaceBindings.Receipt(route)?.RequestId != route.SessionRequestId)) return "session_not_ready";
        if (!session.Query<ConversationBranch>().Any(item => item.ProjectId == project.Id && item.BranchId == failure.BranchId && item.DeletedAt == null)) return "branch_deleted";
        if (lease is null || !lease.IsHeldBy(lease.ReceiverInstanceId, now)) return "receiver_offline";
        var (source, branch) = Source(session, project, member, failure.ConnectorId, failure.EventId);
        if (branch != failure.BranchId) return "branch_changed";
        var actionPrefix = "act:" + ReceiverKeys.ActionId(source.EventId) + ":";
        if (session.Query<CommandRecord>().Any(item => item.ProjectId == project.Id && item.IdempotencyKey.StartsWith(actionPrefix)))
            return "already_submitted";
        if (source.Type == "message.created")
            return session.Query<Message>().Any(item => item.ProjectId == project.Id && item.Id == source.EntityId && item.BranchId == branch)
                ? null : "source_unavailable";
        if (source.Type != "interaction.answered") return "unsupported_event";
        // An old approval must never become authorization for a different native operation or session.
        var card = session.Query<Interaction>().SingleOrDefault(item => item.ProjectId == project.Id && item.Id == source.EntityId);
        if (card?.DeliveryState == "applied") return "already_submitted";
        if (card is null || card.State != "answered" || card.RequesterConnectorId != failure.ConnectorId ||
            card.MembershipId != failure.MembershipId || card.ReceiverContextJson is not null || card.OperationContextJson is not null ||
            card.ActionJson is not null || card.AcceptanceJson is not null || card.Kind is not ("text" or "single_choice" or "multi_choice" or "confirm")) return "new_question_required";
        if (route.SessionGeneration != failure.Generation || lease.ReceiverInstanceId != failure.ReceiverInstanceId)
            return "session_changed";
        return null;
    }
}
