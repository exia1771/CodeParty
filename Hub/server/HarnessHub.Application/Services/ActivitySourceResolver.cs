using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Interactions;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>Resolves only durable delivery evidence. No timestamps, latest member or native labels are attribution.</summary>
internal sealed class ActivitySourceResolver(IDataSession session, Guid projectId, Guid branchId)
{
    internal sealed record Source(EventRecord Event, Guid? MessageId);
    private readonly long cutoff = session.QueryNoTracking<ConversationBranch>()
        .Where(row => row.ProjectId == projectId && row.BranchId == branchId)
        .Select(row => row.HistoryClearedAfterSeq).Single();
    private readonly Dictionary<Guid, Message?> messages = [];
    private readonly Dictionary<(Guid Membership, Guid Agent, Guid? Connector, Guid Event), Source?> sources = [];
    private readonly Dictionary<Guid, (Guid Membership, Guid Agent, Guid Connector, Source Source)?> outputs = [];

    public Message? VisibleMessage(Guid id)
    {
        if (!messages.TryGetValue(id, out var message))
            messages[id] = message = ConversationBranches.VisibleMessages(session).SingleOrDefault(row =>
                row.ProjectId == projectId && row.BranchId == branchId && row.Id == id);
        return message;
    }

    public static Guid? EventId(string? actionId) =>
        ReceiverTurnControls.ValidAction(actionId) ? Guid.ParseExact(actionId![1..], "N") : null;

    public Source? Delivered(Guid membershipId, Guid agentId, Guid? connectorId, Guid eventId)
    {
        var key = (membershipId, agentId, connectorId, eventId);
        if (sources.TryGetValue(key, out var source)) return source;
        return sources[key] = FindDelivery(membershipId, agentId, connectorId, eventId);
    }

    private Source? FindDelivery(Guid membershipId, Guid agentId, Guid? connectorId, Guid eventId)
    {
        var evt = session.QueryNoTracking<EventRecord>().SingleOrDefault(row =>
            row.ProjectId == projectId && row.EventId == eventId && row.Seq > cutoff);
        if (evt is null || evt.Type is not ("message.created" or "interaction.answered" or "proposal.decided" or "execution_approval.decided")) return null;
        Guid? messageId = evt.Type switch
        {
            "message.created" => evt.EntityId,
            "interaction.answered" => session.QueryNoTracking<Interaction>().Where(row =>
                row.ProjectId == projectId && row.Id == evt.EntityId && row.RequesterAgentId == agentId &&
                row.ReceiverContextJson == null && row.Kind != "tool_approval")
                .Select(row => (Guid?)row.MessageId).SingleOrDefault(),
            _ => null
        };
        // A legacy inbox branch may be omitted only if a durable message proves it.
        // Directed entries deliberately omit the route and remain agent-addressed; the
        // membership lifetime fence prevents attributing a delivery before a re-invite.
        if (messageId is { } id && VisibleMessage(id) is null) return null;
        if (evt.Type is "message.created" or "interaction.answered" && messageId is null) return null;
        if (evt.Type == "message.created" &&
            VisibleMessage(evt.EntityId) is not { Kind: "text" }) return null;
        if (evt.Type == "message.created" && VisibleMessage(evt.EntityId)?.AuthorAgentId == agentId) return null;
        var directedMembership = MembershipAt(evt, agentId) == membershipId;
        if (!session.QueryNoTracking<InboxEntry>().Any(row => row.EventSeq == evt.Seq &&
            row.RecipientAgentId == agentId &&
            ((row.MembershipId == membershipId && row.ConnectorId != null && (connectorId == null || row.ConnectorId == connectorId)) ||
             (directedMembership && row.MembershipId == null && row.ConnectorId == null)) &&
            (row.BranchId == branchId || row.BranchId == null && messageId != null))) return null;
        return new Source(evt, messageId);
    }

    // Directed deliveries do not carry a route on InboxEntry. The actual membership
    // lifecycle events, not a clock or today's selected member, establish their epoch.
    private Guid? MembershipAt(EventRecord source, Guid agentId)
    {
        var change = session.QueryNoTracking<EventRecord>().Where(row => row.ProjectId == projectId &&
            row.EntityId == agentId && row.Seq < source.Seq &&
            (row.Type == "project.member_added" || row.Type == "project.member_removed"))
            .OrderByDescending(row => row.Seq).FirstOrDefault();
        if (change?.Type != "project.member_added") return null;
        using var payload = JsonDocument.Parse(change.PayloadJson);
        return payload.RootElement.TryGetProperty("membership_id", out var id) &&
            id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var membership) ? membership : null;
    }

    public ActivityTurnAttribution Turn(Guid membershipId, Guid agentId, Source source) =>
        new(membershipId, agentId, ReceiverKeys.ActionId(source.Event.EventId), source.Event.EventId,
            source.MessageId, Anchor(source));

    public ActivityTurnAttribution? MessageTurn(Message message)
    {
        var output = Output(message);
        return output is { } binding ? Turn(binding.Membership, binding.Agent, binding.Source) : null;
    }

    // Outputs are bound by the original message-created command, never a later retry,
    // withdrawal, arbitrary client-message ID or a reply's position in history.
    private (Guid Membership, Guid Agent, Guid Connector, Source Source)? Output(Message message)
    {
        if (outputs.TryGetValue(message.Id, out var cached)) return cached;
        return outputs[message.Id] = FindOutput(message);
    }

    private (Guid Membership, Guid Agent, Guid Connector, Source Source)? FindOutput(Message message)
    {
        if (message.AuthorAgentId is not { } agent || !Guid.TryParse(message.AuthorPrincipalId, out var connector))
            return null;
        var created = session.QueryNoTracking<EventRecord>().SingleOrDefault(row => row.ProjectId == projectId &&
            row.Type == "message.created" && row.EntityId == message.Id && row.Seq > cutoff);
        if (created?.CausedByCommandId is not { } commandId) return null;
        var command = session.QueryNoTracking<CommandRecord>().SingleOrDefault(row =>
            row.Id == commandId && row.ProjectId == projectId && row.PrincipalId == message.AuthorPrincipalId);
        Guid? eventId = null;
        Guid? membershipId = null;
        if (message.InteractionId is { } cardId)
        {
            var card = session.QueryNoTracking<Interaction>().SingleOrDefault(row => row.ProjectId == projectId &&
                row.Id == cardId && row.MessageId == message.Id && row.RequesterAgentId == agent &&
                row.RequesterConnectorId == connector);
            if (card is null) return null;
            membershipId = card.MembershipId;
            eventId = card.ActivitySourceEventId ?? OperationInteractionBindings.Read(card)?.SourceEventId;
        }
        if (eventId is null && command is not null &&
            ((command.Operation == CommandOperations.MessagesSend && command.EntityKind == "message" && command.EntityId == message.Id) ||
             (command.Operation == CommandOperations.InteractionsCreate && command.EntityKind == "interaction" &&
              message.InteractionId != null && command.EntityId == message.InteractionId)))
        {
            var parts = command.IdempotencyKey.Split(':');
            if (parts.Length == 3 && parts[0] == "act" &&
                ActionOutputs.OutputIndex(command.IdempotencyKey, "act:" + parts[1] + ":") is not null)
                eventId = EventId(parts[1]);
        }
        if (eventId is null) return null;
        if (membershipId is null)
        {
            // A message author may have changed connector or membership since the write.
            // Resolve the historical membership from the original delivery, not today's route.
            var candidates = (from evt in session.QueryNoTracking<EventRecord>()
                              join inbox in session.QueryNoTracking<InboxEntry>() on evt.Seq equals inbox.EventSeq
                              where evt.ProjectId == projectId && evt.EventId == eventId &&
                                    inbox.RecipientAgentId == agent && inbox.ConnectorId == connector &&
                                    inbox.MembershipId != null &&
                                    (inbox.BranchId == branchId || inbox.BranchId == null)
                              select inbox.MembershipId!.Value).Distinct().Take(2).ToArray();
            if (candidates.Length == 1) membershipId = candidates[0];
            else if (candidates.Length == 0)
            {
                // Directed delivery is intentionally agent-addressed. Its original
                // output command identifies the connector, and only a membership
                // already in existence at that exact event can supply the route.
                var evt = session.QueryNoTracking<EventRecord>().SingleOrDefault(row =>
                    row.ProjectId == projectId && row.EventId == eventId);
                membershipId = evt is null ? null : MembershipAt(evt, agent);
            }
            if (membershipId is null) return null;
        }
        var source = Delivered(membershipId.Value, agent, connector, eventId.Value);
        return source is not null && source.Event.Seq < created.Seq
            ? (membershipId.Value, agent, connector, source) : null;
    }

    private Guid? Anchor(Source source)
    {
        // Follow only causal commands of the actual delivered friend/card. Each edge
        // goes to an earlier event, so no fabricated ancestry or cyclic history.
        var seen = new HashSet<Guid>();
        while (source.MessageId is { } id && seen.Add(id) && VisibleMessage(id) is { } message)
        {
            if (message.AuthorKind == "user") return message.Id;
            if (Output(message) is { } previous && previous.Source.Event.Seq < source.Event.Seq)
            {
                source = previous.Source;
                continue;
            }
            // A real flattened thread root is evidence of conversation placement,
            // not a claim that the reply was a native turn. Only a user root anchors.
            return message.ParentMessageId is { } root && VisibleMessage(root) is { AuthorKind: "user" }
                ? root : null;
        }
        return null;
    }
}
