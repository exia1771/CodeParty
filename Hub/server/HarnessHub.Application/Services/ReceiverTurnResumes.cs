using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Interactions;
using HarnessHub.Application.Membership;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>A continuation is a new directed input, never a revival of a stopped action or session.</summary>
internal static class ReceiverTurnResumes
{
    internal sealed record Eligibility(bool Allowed, string Code, string Message, Guid? TaskId = null);
    public static string MessageKey(Guid requestId) => "resume-stop:" + requestId.ToString("N");

    public static Message? Existing(IDataSession session, ReceiverTurnStop stop)
    {
        var key = MessageKey(stop.RequestId);
        // This also deduplicates separate desktop administrator identities in the same DB.
        // Connectors cannot impersonate a desktop-authored (author_agent_id null) message.
        return session.QueryNoTracking<Message>().Where(message => message.ProjectId == stop.ProjectId &&
            message.AuthorAgentId == null && message.ClientMessageId == key).OrderBy(message => message.CreatedAt).FirstOrDefault();
    }

    public static Eligibility Check(IDataSession session, ReceiverTurnStop stop, DateTimeOffset now)
    {
        static Eligibility Deny(string message, string code = BusinessErrorCodes.InvalidTransition) => new(false, code, message);
        if (stop.State != "interrupted") return Deny("Only a confirmed interrupted turn can be continued.");
        var project = session.QueryNoTracking<Project>().SingleOrDefault(row => row.Id == stop.ProjectId && row.ArchivedAt == null);
        if (project is null) return Deny("The conversation is no longer available.", BusinessErrorCodes.NotFound);
        if (project.TaskArchivedAt is not null || project.TaskDirectoryUnavailable)
            return Deny("The delegation is archived or its directory is unavailable.");
        var member = session.QueryNoTracking<ProjectMember>().SingleOrDefault(row => row.ProjectId == stop.ProjectId && row.MembershipId == stop.MembershipId);
        var connector = session.QueryNoTracking<Connector>().SingleOrDefault(row => row.Id == stop.ConnectorId && row.RevokedAt == null);
        var lease = session.QueryNoTracking<ReceiverLease>().SingleOrDefault(row => row.ConnectorId == stop.ConnectorId);
        if (member is null || member.ParticipationConnectorId != stop.ConnectorId ||
            connector?.CanAccess(stop.ProjectId) != true || connector.AgentId != member.AgentId ||
            !ProjectMembership.IsActiveMember(session, stop.ProjectId, member.AgentId) || lease?.IsHeldBy(stop.ReceiverInstanceId, now) != true)
            return Deny("The selected receiver or session generation has changed.", BusinessErrorCodes.ParticipationStale);
        var route = BranchSessions.Find(session, member, project, stop.BranchId);
        if (route is null || !BranchSessions.IsOpen(route) || route.SessionGeneration != stop.Generation ||
            route is BranchSession branchRow && branchRow.ConnectorId != stop.ConnectorId)
            return Deny("The selected receiver or session generation has changed.", BusinessErrorCodes.ParticipationStale);
        var branchId = BranchSessions.BranchOf(route, project);
        if (project.GroupProjectId is { } parentId && (!connector.CanAccess(parentId) ||
            !ProjectMembership.IsActiveMember(session, parentId, member.AgentId) ||
            !session.QueryNoTracking<Project>().Any(row => row.Id == parentId && row.ArchivedAt == null)))
            return Deny("The delegation's group is no longer available to this receiver.", BusinessErrorCodes.ParticipationStale);
        var latest = ReceiverTurnControls.Latest(session, member, route, stop.BranchId, stop.ReceiverInstanceId);
        if (latest?.RequestId != stop.RequestId) return Deny("A newer turn-stop request has replaced this one.", BusinessErrorCodes.ParticipationStale);
        var report = session.QueryNoTracking<ReceiverReport>().SingleOrDefault(row => row.ProjectId == stop.ProjectId && row.MembershipId == stop.MembershipId);
        if (report is null || report.StoppedAt is not null || report.ConnectorId != stop.ConnectorId || report.ReceiverInstanceId != stop.ReceiverInstanceId)
            return Deny("The selected receiver is not currently available.", BusinessErrorCodes.ParticipationStale);
        var state = BranchSessionProjections.Read(session, project, member, route, now);
        if (state is null || state.Session != ReceiverSessionStates.Ready || state.Activity != ReceiverActivities.Idle || state.ActiveTurn is not null ||
            state.Queue.Queued != 0 || state.Queue.InFlight != 0 || state.Queue.WaitingUser != 0)
            return Deny("The receiver has active or queued work; this old turn cannot be continued.", BusinessErrorCodes.ResourceBusy);
        var workspace = WorkspaceBindings.Receipt(route);
        if (workspace?.State == "failed" || (route.SessionGeneration > 0 &&
            (workspace?.State != "ready" || workspace.Generation != route.SessionGeneration || workspace.RequestId != route.SessionRequestId)))
            return Deny("The receiver workspace is not ready.");
        if (project.IsTaskConversation && TaskConversations.LocalDirectoryMissing(session, project))
            return Deny("The delegation directory is unavailable.");

        var sourceId = Guid.ParseExact(stop.ActionId[1..], "N");
        var source = session.QueryNoTracking<EventRecord>().SingleOrDefault(row => row.ProjectId == stop.ProjectId && row.EventId == sourceId);
        if (source is null) return Deny("The original turn input is no longer available.", BusinessErrorCodes.ParticipationStale);
        // Acknowledged deliveries count too: once later real input arrived, an old pause
        // must never become resumable again merely because the receiver is idle later.
        var deliveries = from inbox in session.QueryNoTracking<InboxEntry>()
                         join evt in session.QueryNoTracking<EventRecord>() on inbox.EventSeq equals evt.Seq
                         where evt.ProjectId == stop.ProjectId && evt.Seq > source.Seq && inbox.RecipientAgentId == member.AgentId &&
                               ((inbox.MembershipId == null && inbox.ConnectorId == null) ||
                                (inbox.MembershipId == member.MembershipId && inbox.ConnectorId == stop.ConnectorId))
                         select evt;
        // Untagged legacy business inputs belong to the base session. Messages and
        // card answers have their own durable message branch even when the inbox item omits it.
        if (stop.BranchId is null && deliveries.Any(evt => evt.Type == "proposal.decided" || evt.Type == "execution_approval.decided"))
            return Deny("New input has already reached this receiver.", BusinessErrorCodes.ResourceBusy);
        var messageIds = deliveries.Where(evt => evt.Type == "message.created").Select(evt => evt.EntityId);
        if (session.QueryNoTracking<Message>().Any(message => message.ProjectId == stop.ProjectId && messageIds.Contains(message.Id) &&
            message.BranchId == branchId && message.Kind == "text" && message.AuthorAgentId != member.AgentId))
            return Deny("New input has already reached this receiver.", BusinessErrorCodes.ResourceBusy);
        var interactionIds = deliveries.Where(evt => evt.Type == "interaction.answered").Select(evt => evt.EntityId);
        if ((from card in session.QueryNoTracking<Interaction>()
             join message in session.QueryNoTracking<Message>() on card.MessageId equals message.Id
             where card.ProjectId == stop.ProjectId && interactionIds.Contains(card.Id) && message.BranchId == branchId &&
                 card.ReceiverContextJson == null && card.Kind != InteractionKinds.ToolApproval
             select card.Id).Any())
            return Deny("A new answer has already reached this receiver.", BusinessErrorCodes.ResourceBusy);
        if (state.LastOutcome is { ActionId: { } action } outcome && outcome.At > stop.RequestedAt && action != stop.ActionId &&
            OperationInteractionBindings.SourceAvailable(session, stop.ProjectId, member.AgentId, member.MembershipId,
                new InteractionOperationContext { OperationId = Guid.NewGuid(), SourceEventId = outcome.EventId }, allowAcknowledged: true) &&
            SourceInBranch(session, stop.ProjectId, outcome.EventId, branchId, stop.BranchId is null))
            return Deny("Another input has already been processed after this turn.", BusinessErrorCodes.ResourceBusy);

        var taskId = SourceTaskId(session, source) ?? (project.IsTaskConversation ? project.RootTaskId : null);
        if (taskId is { } taskReference)
        {
            var task = session.QueryNoTracking<TaskItem>().SingleOrDefault(row => row.Id == taskReference && row.ProjectId == stop.ProjectId);
            var root = task is null ? null : session.QueryNoTracking<TaskItem>().SingleOrDefault(row => row.Id == task.RootTaskId && row.ProjectId == stop.ProjectId);
            if (task is null || root is null) return Deny("The original delegation has moved or is no longer available.", BusinessErrorCodes.ParticipationStale);
            if (task.ArchivedAt is not null || root.ArchivedAt is not null ||
                task.State is TaskState.Completed or TaskState.Canceled or TaskState.Failed ||
                root.State is TaskState.Completed or TaskState.Canceled or TaskState.Failed)
                return Deny("The original delegation has ended or been archived.");
        }
        return new(true, string.Empty, string.Empty, taskId);
    }

    public static ReceiverTurnStopView View(IDataSession session, ReceiverTurnStop stop, DateTimeOffset now, bool isAdmin)
    {
        var result = ReceiverTurnControls.View(stop);
        if (!isAdmin || stop.State != "interrupted") return result;
        var existing = Existing(session, stop);
        return result with { ResumeMessageId = existing?.Id, CanResume = existing is null && Check(session, stop, now).Allowed };
    }

    private static Guid? SourceTaskId(IDataSession session, EventRecord source)
    {
        if (source.Type == "message.created")
            return session.QueryNoTracking<Message>().Where(message => message.Id == source.EntityId && message.ProjectId == source.ProjectId)
                .Select(message => message.TaskId).SingleOrDefault();
        if (source.Type == "interaction.answered")
            return session.QueryNoTracking<Interaction>().Where(card => card.Id == source.EntityId && card.ProjectId == source.ProjectId)
                .Select(card => card.TaskId).SingleOrDefault();
        using var document = JsonDocument.Parse(source.PayloadJson);
        return document.RootElement.TryGetProperty("task_id", out var task) && task.ValueKind == JsonValueKind.String && task.TryGetGuid(out var taskId) ? taskId : null;
    }

    private static bool SourceInBranch(IDataSession session, Guid projectId, Guid eventId, Guid branchId, bool isBase)
    {
        var source = session.QueryNoTracking<EventRecord>().SingleOrDefault(item => item.ProjectId == projectId && item.EventId == eventId);
        if (source is null) return false;
        if (source.Type == "message.created") return session.QueryNoTracking<Message>().Any(item => item.ProjectId == projectId &&
            item.Id == source.EntityId && item.BranchId == branchId);
        if (source.Type == "interaction.answered") return (from card in session.QueryNoTracking<Interaction>()
            join message in session.QueryNoTracking<Message>() on card.MessageId equals message.Id
            where card.ProjectId == projectId && card.Id == source.EntityId && message.BranchId == branchId select card.Id).Any();
        return isBase;
    }
}
