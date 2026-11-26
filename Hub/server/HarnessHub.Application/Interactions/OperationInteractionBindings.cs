using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Services;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Interactions;

/// <summary>A desktop-selected grant for one delivered input, never a native session grant.</summary>
internal static class OperationInteractionBindings
{
    internal const int MaxSteps = 256;
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    public static InteractionOperationContext? Read(Interaction card) => card.OperationContextJson is null ? null
        : JsonSerializer.Deserialize<InteractionOperationContext>(card.OperationContextJson, HarnessJson.Options);

    public static Dictionary<string, string> Actions(Interaction card) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(card.OperationActionsJson, HarnessJson.Options) ?? [];

    public static void ValidateShape(InteractionOperationContext? operation)
    {
        if (operation is null || operation.OperationId == Guid.Empty || operation.SourceEventId == Guid.Empty)
            throw Fail.Validation("operation_context requires nonempty operation_id and source_event_id.", "operation_context");
    }

    public static bool SourceAvailable(IDataSession session, Guid projectId, Guid agentId, Guid membershipId,
        InteractionOperationContext operation, bool allowAcknowledged = false, Guid? expectedBranchId = null)
    {
        var member = session.QueryNoTracking<ProjectMember>().SingleOrDefault(item => item.ProjectId == projectId && item.AgentId == agentId);
        var source = session.QueryNoTracking<EventRecord>().SingleOrDefault(item => item.ProjectId == projectId && item.EventId == operation.SourceEventId);
        if (member is null || member.MembershipId != membershipId || source is null) return false;
        var inbox = session.QueryNoTracking<InboxEntry>().SingleOrDefault(item => item.EventSeq == source.Seq && item.RecipientAgentId == agentId);
        if (inbox is null || (!allowAcknowledged && inbox.AcknowledgedAt is not null)) return false;
        // branch-sessions.md §8: the cutoff is that of the source event's branch session.
        var project = session.QueryNoTracking<Project>().SingleOrDefault(item => item.Id == projectId && item.ArchivedAt == null);
        if (project is null) return false;
        // Interaction answer inbox entries intentionally omit branch_id. Resolve
        // them through their card message rather than borrowing the base cutoff.
        var branchId = inbox.BranchId ?? (source.Type switch
        {
            "message.created" => session.QueryNoTracking<Message>().Where(item => item.ProjectId == projectId && item.Id == source.EntityId)
                .Select(item => (Guid?)item.BranchId).SingleOrDefault(),
            "interaction.answered" => (from card in session.QueryNoTracking<Interaction>()
                                       join message in session.QueryNoTracking<Message>() on card.MessageId equals message.Id
                                       where card.ProjectId == projectId && card.Id == source.EntityId
                                       select (Guid?)message.BranchId).SingleOrDefault(),
            _ => BranchSessions.BaseBranch(member, project)
        });
        if (branchId is null || expectedBranchId is { } expected && branchId != expected) return false;
        var route = BranchSessions.Find(session, member, project, branchId);
        if (route is null || !BranchSessions.IsOpen(route) ||
            (route.SessionGeneration > 0 && source.Seq <= route.HistoryAfterEventSeq)) return false;
        if ((inbox.MembershipId is not null || inbox.ConnectorId is not null) &&
            (inbox.MembershipId != member.MembershipId || inbox.ConnectorId != member.ParticipationConnectorId)) return false;
        // Only real delivered input/decisions start operations. Card creation/approval lifecycle events
        // cannot become inputs to a new native approval loop.
        return source.Type switch
        {
            "message.created" => session.QueryNoTracking<Message>().Any(item => item.ProjectId == projectId && item.Id == source.EntityId && item.Kind == "text" && item.AuthorAgentId != agentId),
            "proposal.decided" or "execution_approval.decided" => true,
            "interaction.answered" => session.QueryNoTracking<Interaction>().Any(item => item.ProjectId == projectId && item.Id == source.EntityId &&
                item.ReceiverContextJson == null && item.Kind != "tool_approval"),
            _ => false
        };
    }

    public static void RequireSource(CommandContext context, Guid membershipId, InteractionOperationContext operation)
    {
        ValidateShape(operation);
        if (context.ProjectId is not { } projectId || context.Principal.AgentId is not { } agentId ||
            !SourceAvailable(context.Session, projectId, agentId, membershipId, operation, expectedBranchId: context.Branch)) throw NativeInteractionBindings.Stale();
    }

    public static string EffectiveState(IDataSession session, Interaction card, DateTimeOffset now)
    {
        if (Read(card) is { } source && NativeInteractionBindings.Read(card) is { } native &&
            ReceiverTurnControls.IsStopped(session, card.ProjectId, card.MembershipId, card.RequesterConnectorId,
                native.SessionGeneration, HarnessHub.Contracts.Receivers.ReceiverKeys.ActionId(source.SourceEventId))) return "cancelled";
        var state = card.OperationState ?? "not_granted";
        if (state == "pending")
        {
            if (now >= card.ExpiresAt || card.CloseReason == InteractionCloseReasons.Expired) return "expired";
            if (card.State == "closed") return card.CloseReason is "withdrawn" or "superseded" ? "cancelled" : "unavailable";
            if (card.State != "pending" || NativeInteractionBindings.SessionState(session, card, now) != "current") return "unavailable";
            var pendingOperation = Read(card);
            if (pendingOperation is null || !SourceAvailable(session, card.ProjectId, card.RequesterAgentId, card.MembershipId,
                pendingOperation, expectedBranchId: NativeInteractionBindings.BranchOf(session, card))) return "unavailable";
            if (card.TaskId is { } taskId)
            {
                var task = session.QueryNoTracking<TaskItem>().SingleOrDefault(item => item.Id == taskId);
                if (task is null || TaskStateRules.IsTerminal(task.State)) return "unavailable";
            }
            if (card.RunId is { } runId)
            {
                var run = session.QueryNoTracking<Run>().SingleOrDefault(item => item.Id == runId);
                if (run is null || !RunStateRules.IsActive(run.ExecutionState)) return "unavailable";
            }
            return "pending";
        }
        if (state != "active") return state;
        if (card.AnsweredAt is null || now >= card.AnsweredAt.Value.Add(Lifetime)) return "expired";
        if (NativeInteractionBindings.SessionState(session, card, now) != "current") return "unavailable";
        var operation = Read(card);
        if (operation is null) return "unavailable";
        var branch = NativeInteractionBindings.BranchOf(session, card);
        if (!SourceAvailable(session, card.ProjectId, card.RequesterAgentId, card.MembershipId, operation, expectedBranchId: branch))
            return SourceAvailable(session, card.ProjectId, card.RequesterAgentId, card.MembershipId, operation, true, branch) ? "completed" : "unavailable";
        return "active";
    }

    public static InteractionOperationView? ToView(IDataSession session, Interaction card, DateTimeOffset now) => Read(card) is { } operation
        ? new InteractionOperationView
        {
            OperationId = operation.OperationId, SourceEventId = operation.SourceEventId,
            State = EffectiveState(session, card, now), ApprovedSteps = Actions(card).Count,
            ExpiresAt = card.AnsweredAt?.Add(Lifetime)
        } : null;

    /// <summary>Called before idempotency lookup; a saved success is not a reusable capability.</summary>
    public static void RequireBound(CommandContext context, Interaction card, InteractionOperationContext operation, bool use)
    {
        ValidateShape(operation);
        if (Read(card) != operation) throw NativeInteractionBindings.Stale();
        if (!use) return; // Finishing can report after source acknowledgement, and cannot create authority.
        var chosen = InteractionRules.ReadApprovalOptions(card).SingleOrDefault(option => option.OptionId == card.ResponseApprovalOptionId);
        if (card.State != "answered" || card.ResponseDecision != "approve" || chosen?.Scope != "operation" ||
            EffectiveState(context.Session, card, context.Now) != "active")
            throw Fail.InvalidTransition("This operation approval is not active.");
    }

    public static InteractionAction ValidateAction(InteractionAction action)
    {
        var validated = InteractionRules.ValidateAction(InteractionKinds.ToolApproval, action)!;
        if (validated.Tool != "command") throw Fail.Validation("Operation approval only authorizes command requests.", "action.tool");
        return validated;
    }

    public static bool Record(Interaction card, InteractionAction action)
    {
        var actions = Actions(card);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(action, HarnessJson.Options))));
        if (actions.TryGetValue(action.Fingerprint, out var existing))
        {
            if (existing != hash) throw Fail.IdempotencyConflict();
            return false;
        }
        if (actions.Count >= MaxSteps) throw Fail.InvalidTransition("The operation approval has reached its 256 step limit.");
        actions.Add(action.Fingerprint, hash);
        card.RecordOperationActions(JsonSerializer.Serialize(actions, HarnessJson.Options));
        return true;
    }
}
