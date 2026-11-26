using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Services;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Interactions;

/// <summary>Fences native permission RPCs without treating them as model-authored action outputs.</summary>
internal static class NativeInteractionBindings
{
    public static InteractionReceiverContext? Read(Interaction interaction) => interaction.ReceiverContextJson is null
        ? null : JsonSerializer.Deserialize<InteractionReceiverContext>(interaction.ReceiverContextJson, HarnessJson.Options);

    /// <summary>The owning session branch of a bound card, independent of its historical message placement.</summary>
    public static Guid? BranchOf(IDataSession session, Interaction interaction)
    {
        if (Read(interaction) is not { } receiver) return null;
        if (receiver.BranchId is { } branchId) return branchId;
        var member = session.QueryNoTracking<ProjectMember>().SingleOrDefault(item => item.ProjectId == interaction.ProjectId && item.MembershipId == interaction.MembershipId);
        var project = session.QueryNoTracking<Project>().SingleOrDefault(item => item.Id == interaction.ProjectId);
        return member is null || project is null ? null : BranchSessions.BaseBranch(member, project);
    }

    public static InteractionReceiverContext ValidateShape(InteractionReceiverContext receiver)
    {
        if (receiver.ReceiverInstanceId == Guid.Empty || receiver.BranchId == Guid.Empty || receiver.SessionGeneration < 0 || receiver.SessionRequestId == Guid.Empty ||
            (receiver.SessionGeneration == 0) != (receiver.SessionRequestId is null))
            throw Fail.Validation("receiver_context must identify a receiver instance and native session generation.", "receiver_context");
        CommandValidation.VisibleAscii(receiver.NativeSessionRef, "receiver_context.native_session_ref", InteractionRules.MaxNativeRef);
        return receiver;
    }

    public static string SessionState(IDataSession session, Guid projectId, Guid agentId, Guid connectorId,
        Guid membershipId, InteractionReceiverContext receiver, DateTimeOffset now)
    {
        var member = session.QueryNoTracking<ProjectMember>().SingleOrDefault(item => item.ProjectId == projectId && item.AgentId == agentId);
        var agent = session.QueryNoTracking<Agent>().SingleOrDefault(item => item.Id == agentId);
        // branch-sessions.md §8: the generation belongs to the named branch session (omitted = base session).
        var project = session.QueryNoTracking<Project>().SingleOrDefault(item => item.Id == projectId && item.ArchivedAt == null);
        var branchId = member is null || project is null ? (Guid?)null
            : receiver.BranchId ?? BranchSessions.BaseBranch(member, project);
        IRouteSession? route = member is null || project is null ? null : BranchSessions.Find(session, member, project, branchId);
        if (route is not null && (!BranchSessions.IsOpen(route) || !session.QueryNoTracking<ConversationBranch>()
                .Any(item => item.ProjectId == projectId && item.BranchId == branchId && item.DeletedAt == null))) route = null;
        if (member is null || route is null || member.MembershipId != membershipId || member.ParticipationConnectorId != connectorId ||
            route.SessionGeneration != receiver.SessionGeneration || route.SessionRequestId != receiver.SessionRequestId ||
            agent is null || agent.Archived) return "ended";
        var connector = session.QueryNoTracking<Connector>().SingleOrDefault(item => item.Id == connectorId);
        if (!agent.HasPermission("runs.execute") || connector?.CanAccess(projectId) != true) return "unavailable";
        var lease = session.QueryNoTracking<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
        var report = session.QueryNoTracking<ReceiverReport>().SingleOrDefault(item => item.ProjectId == projectId && item.MembershipId == membershipId);
        var receipt = WorkspaceBindings.Receipt(route);
        if (lease?.IsHeldBy(receiver.ReceiverInstanceId, now) != true || report is null || report.StoppedAt is not null ||
            report.ConnectorId != connectorId || report.ReceiverInstanceId != receiver.ReceiverInstanceId ||
            receipt?.State != "ready" || receipt.Generation != receiver.SessionGeneration || receipt.RequestId != receiver.SessionRequestId)
            return "unavailable";
        return "current";
    }

    public static string? SessionState(IDataSession session, Interaction interaction, DateTimeOffset now) =>
        Read(interaction) is { } receiver ? SessionState(session, interaction.ProjectId, interaction.RequesterAgentId,
            interaction.RequesterConnectorId, interaction.MembershipId, receiver, now) : null;

    public static void RequireCurrent(CommandContext context, Guid projectId, Guid membershipId, InteractionReceiverContext receiver)
    {
        ValidateShape(receiver);
        if (context.Principal.IsAdmin || context.Principal.AgentId is not { } agentId || context.Principal.ConnectorId is not { } connectorId)
            throw Fail.Forbidden("Only a selected receiver may use the native approval control channel.");
        context.RequirePermission("runs.execute");
        if (SessionState(context.Session, projectId, agentId, connectorId, membershipId, receiver, context.Now) != "current") throw Stale();
        var member = context.Session.Query<ProjectMember>().Single(item => item.ProjectId == projectId && item.AgentId == agentId);
        var project = context.Session.Query<Project>().Single(item => item.Id == projectId);
        var branchId = receiver.BranchId ?? BranchSessions.BaseBranch(member, project);
        if (context.Branch is { } target && target != branchId)
            throw new BusinessException(BusinessErrorCodes.BranchConflict, "The native approval belongs to another branch.");
        // Native control keys bypass the model-output source fence. Bind their
        // validated session here so card placement does not default to primary.
        context.Branch = branchId;
    }

    /// <summary>Runs before idempotent replay, so old receiver instances cannot replay a prior success.</summary>
    public static bool FenceControl(CommandContext context, string operation, string key, object payload)
    {
        if (context.ProjectId is not { } projectId) return false;
        InteractionReceiverContext? receiver;
        Interaction? interaction = null;
        Guid membershipId;
        switch (payload)
        {
            case CreateInteractionCommand create when operation == CommandOperations.InteractionsCreate:
                receiver = create.ReceiverContext;
                if (create.OperationContext is not null && receiver is null)
                    throw Fail.Validation("operation_context requires receiver_context.", "operation_context");
                if (receiver is null) return false;
                if (create.Kind != InteractionKinds.ToolApproval) throw Fail.Validation("receiver_context is only allowed for tool_approval.", "receiver_context");
                membershipId = create.MembershipId ?? throw Fail.Validation("Native approvals require membership_id.", "membership_id");
                break;
            case WithdrawInteractionCommand withdraw when operation == CommandOperations.InteractionsWithdraw:
                interaction = Load(context, projectId, withdraw.InteractionId);
                receiver = withdraw.ReceiverContext;
                membershipId = interaction.MembershipId;
                break;
            case UseInteractionApprovalCommand use when operation == CommandOperations.InteractionsApprovalUse:
                interaction = Load(context, projectId, use.InteractionId);
                receiver = use.ReceiverContext;
                membershipId = interaction.MembershipId;
                OperationInteractionBindings.ValidateAction(use.Action);
                break;
            case FinishInteractionApprovalCommand finish when operation == CommandOperations.InteractionsApprovalFinish:
                interaction = Load(context, projectId, finish.InteractionId);
                receiver = finish.ReceiverContext;
                membershipId = interaction.MembershipId;
                if (finish.State is not ("completed" or "cancelled" or "failed"))
                    throw Fail.Validation("state must be completed, cancelled or failed.", "state");
                break;
            case ReportInteractionDeliveryCommand delivery when operation == CommandOperations.InteractionsDelivery:
                interaction = Load(context, projectId, delivery.InteractionId);
                receiver = delivery.ReceiverContext;
                membershipId = interaction.MembershipId;
                break;
            default: return false;
        }
        if (interaction is not null)
        {
            if (context.Principal.ConnectorId != interaction.RequesterConnectorId) throw Fail.Forbidden("Only the requesting connector may change this interaction.");
            var stored = Read(interaction);
            if (stored is null && receiver is null && payload is not (UseInteractionApprovalCommand or FinishInteractionApprovalCommand)) return false;
            if (stored is null || receiver is null || receiver != stored) throw Stale();
        }
        if (receiver is null) return false;
        RequireCurrent(context, projectId, membershipId, receiver);
        if (payload is CreateInteractionCommand { OperationContext: { } createdOperation })
            OperationInteractionBindings.RequireSource(context, membershipId, createdOperation);
        if (payload is UseInteractionApprovalCommand useApproval)
            OperationInteractionBindings.RequireBound(context, interaction!, useApproval.OperationContext, true);
        if (payload is FinishInteractionApprovalCommand finishApproval)
            OperationInteractionBindings.RequireBound(context, interaction!, finishApproval.OperationContext, false);
        var parts = key.Split(':');
        if (parts.Length < 3 || parts[0] != "rcv" ||
            (!Guid.TryParseExact(parts[1], "D", out var instanceId) && !Guid.TryParseExact(parts[1], "N", out instanceId)) ||
            instanceId != receiver.ReceiverInstanceId || string.IsNullOrEmpty(parts[2]))
            throw Fail.Validation("Native approval keys must use rcv:<receiver_instance_id>:<operation-key>.", "idempotency_key");
        return true;
    }

    private static Interaction Load(CommandContext context, Guid projectId, Guid id) => context.Session.Query<Interaction>()
        .SingleOrDefault(item => item.ProjectId == projectId && item.Id == id) ?? throw Fail.NotFound("Interaction");

    internal static BusinessException Stale() => new(BusinessErrorCodes.ParticipationStale, "The native approval receiver or session generation is no longer current.");
}
