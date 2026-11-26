using System.Text.Json;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

internal static class ReceiverTurnSteering
{
    public static bool IsRequested(EventRecord? source)
    {
        if (source is null) return false;
        using var payload = JsonDocument.Parse(source.PayloadJson);
        return payload.RootElement.TryGetProperty("steer_active_turn", out var flag) && flag.ValueKind == JsonValueKind.True;
    }

    public static void ValidateReceipt(CommandContext context, ProjectMember member, IRouteSession route, Guid branchId,
        ReceiverSteeredInput? receipt, string field)
    {
        if (receipt is null) return;
        if (receipt.EventId == Guid.Empty || receipt.MessageId == Guid.Empty ||
            receipt.ReceivedAt == default || receipt.ReceivedAt > context.Now.AddMinutes(5))
            throw Fail.Validation("A steering receipt requires a valid event, message and timestamp.", field);

        var source = context.Session.QueryNoTracking<EventRecord>().SingleOrDefault(item => item.ProjectId == member.ProjectId &&
            item.EventId == receipt.EventId && item.Type == "message.created" && item.EntityId == receipt.MessageId);
        if (!BranchSessions.IsOpen(route) || source is null || source.Seq <= route.HistoryAfterEventSeq || !IsRequested(source) ||
            !context.Session.QueryNoTracking<InboxEntry>().Any(row => row.EventSeq == source.Seq && row.RecipientAgentId == member.AgentId &&
                row.BranchId == branchId && row.MembershipId == null && row.ConnectorId == null) ||
            !context.Session.QueryNoTracking<Message>().Any(message => message.Id == receipt.MessageId && message.ProjectId == member.ProjectId &&
                message.BranchId == branchId && message.AuthorAgentId != member.AgentId && message.Kind == "text"))
            throw new BusinessException(BusinessErrorCodes.ParticipationStale, "The steered input was not directed to this session.");
    }
}
