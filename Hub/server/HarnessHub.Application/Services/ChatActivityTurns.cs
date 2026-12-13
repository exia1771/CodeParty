using System.Text.Json;
using HarnessHub.Application.Commands;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>Persist only observations from accepted, authenticated route reports, separately from the live state.</summary>
internal static class ChatActivityTurns
{
    public const int RetainedPerRoute = 2000;

    // The original columns always hold the latest receipt, including on upgraded databases.
    internal static List<ChatActivityDisplayAnchor> DisplayAnchors(ChatActivityTurnRecord row)
    {
        var anchors = row.PreviousDisplayAnchorsJson is { } json
            ? JsonSerializer.Deserialize<List<ChatActivityDisplayAnchor>>(json, HarnessJson.Options)! : [];
        if (row.DisplayAnchorMessageId is { } id && row.DisplayAnchorReceivedAt is { } received)
            anchors.Add(new(id, received));
        return anchors;
    }

    private static void RecordDisplayAnchor(ChatActivityTurnRecord row, ReceiverSteeredInput receipt, DateTimeOffset now)
    {
        var anchors = DisplayAnchors(row);
        if (anchors.Any(anchor => anchor.MessageId == receipt.MessageId)) return;
        // A delayed receipt can fill in a boundary without moving the live bubble back.
        var index = anchors.FindIndex(anchor => anchor.ReceivedAt > receipt.ReceivedAt);
        anchors.Insert(index < 0 ? anchors.Count : index, new(receipt.MessageId, receipt.ReceivedAt));
        var latest = anchors[^1];
        anchors.RemoveAt(anchors.Count - 1);
        row.ObserveDisplayAnchors(latest.MessageId, latest.ReceivedAt,
            anchors.Count == 0 ? null : JsonSerializer.Serialize(anchors, HarnessJson.Options), now);
    }

    public static void Observe(CommandContext context, ProjectMember member, IRouteSession route,
        Guid branchId, Guid connectorId, ReceiverActiveTurn? active, ReceiverOutcome? outcome, ReceiverRuntime? runtime,
        ReceiverSteeredInput? steeredInput)
    {
        if (!BranchSessions.IsOpen(route) || branchId == Guid.Empty) return;
        var activeEvent = ActivitySourceResolver.EventId(active?.ActionId);
        // A skipped input is not an observed execution. Failed/unknown can annotate an
        // already observed attempt but alone do not prove that native work ever started.
        Guid? outcomeEvent = null;
        if (outcome is { } reported && reported.EventId != Guid.Empty &&
            (reported.ActionId is null || reported.ActionId == ReceiverKeys.ActionId(reported.EventId)) &&
            reported.At != default && reported.At <= context.Now.AddMinutes(5) &&
            reported.Outcome != ReceiverOutcomes.Skipped)
            outcomeEvent = reported.EventId;
        if (activeEvent is null && outcomeEvent is null) return;
        var scope = context.Session.Query<ChatActivityTurnRecord>().Where(row =>
            row.ProjectId == member.ProjectId && row.BranchId == branchId && row.MembershipId == member.MembershipId);
        var eventIds = new[] { activeEvent, outcomeEvent }.OfType<Guid>().Distinct().ToArray();
        var existing = scope.Where(row => eventIds.Contains(row.SourceEventId)).ToDictionary(row => row.SourceEventId);
        var added = 0;
        ActivitySourceResolver? resolver = null;
        foreach (var eventId in eventIds)
        {
            var execution = activeEvent == eventId ? active : null;
            var result = outcomeEvent == eventId ? outcome : null;
            existing.TryGetValue(eventId, out var row);
            if (row is null && execution is null && result?.Outcome is not (ReceiverOutcomes.Replied or ReceiverOutcomes.NoPublicReply))
                continue;
            // Repeated heartbeat/outcome reports are not new durable action observations.
            var executionChanged = execution is not null && (row is null || row.LastExecutionId != execution.ExecutionId ||
                row.NativeProgressAt is null && execution.NativeProgressAt is not null);
            var outcomeChanged = result is not null && (row?.LastOutcomeAt is null ||
                result.At.ToUnixTimeMilliseconds() > row.LastOutcomeAt.Value.ToUnixTimeMilliseconds());
            // A runtime report describes the route at its observation time. Record context only while
            // the same report identifies the active execution of this action.
            var contextChanged = execution is not null && runtime?.Context is not null
                && runtime.ObservedAt >= execution.StartedAt
                && (row?.ContextObservedAt is not { } previous || runtime.ObservedAt > previous);
            // Both report paths have validated this receipt. Never apply it to a
            // previous outcome in the same report or to a subsequent execution.
            var displayChanged = execution is not null && steeredInput is not null
                && steeredInput.ReceivedAt >= execution.StartedAt
                && row?.DisplayAnchorMessageId != steeredInput.MessageId;
            if (!executionChanged && !outcomeChanged && !contextChanged && !displayChanged) continue;
            // Validate delivery and branch visibility, even for an outcome-only report.
            // No implicit source from the current user/message, clock or an inbox entry alone.
            resolver ??= new ActivitySourceResolver(context.Session, member.ProjectId, branchId);
            var source = resolver.Delivered(member.MembershipId, member.AgentId, connectorId, eventId);
            if (source is null || source.Event.Seq <= route.HistoryAfterEventSeq) continue;
            if (row is null)
            {
                row = ChatActivityTurnRecord.Create(member.ProjectId, branchId, member.MembershipId,
                    member.AgentId, connectorId, eventId, context.Now);
                context.Session.Add(row);
                added++;
            }
            if (execution is not null)
                row.ObserveExecution(execution.ExecutionId, execution.StartedAt, execution.NativeProgressAt, context.Now);
            if (displayChanged && steeredInput is { } receipt
                && resolver.Delivered(member.MembershipId, member.AgentId, connectorId, receipt.EventId) is { } input
                && input.Event.Seq > source.Event.Seq && input.MessageId == receipt.MessageId
                && resolver.VisibleMessage(receipt.MessageId) is { AuthorKind: "user" })
                RecordDisplayAnchor(row, receipt, context.Now);
            if (result is not null) row.ObserveOutcome(result.Outcome, result.At, context.Now);
            if (contextChanged && runtime is { Context: { } observedContext })
                row.ObserveContext(JsonSerializer.Serialize(observedContext with { PublicSummary = null }, HarnessJson.Options),
                    runtime.ObservedAt, context.Now);
        }
        if (added == 0) return;
        var excess = scope.Count() + added - RetainedPerRoute;
        if (excess > 0)
            foreach (var stale in scope.OrderBy(row => row.Id).Take(excess).ToList()) context.Session.Remove(stale);
    }
}
