using System.Text.Json;
using System.Text.RegularExpressions;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

internal static class ReceiverTurnControls
{
    private static readonly Regex ActionPattern = new("^e[0-9a-f]{32}$", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions StoredOptions = new(HarnessJson.Options)
    { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip };
    private static readonly HashSet<string> FencedWrites = new(StringComparer.Ordinal)
    {
        CommandOperations.MessagesSend, CommandOperations.TasksCreate, CommandOperations.TasksDelegate,
        CommandOperations.TasksClaim, CommandOperations.RunsStarted, CommandOperations.TasksComplete,
        CommandOperations.TasksCancel, CommandOperations.TasksRetry, CommandOperations.TasksWait,
        CommandOperations.TasksAnswer, CommandOperations.HandoffsPropose, CommandOperations.HandoffsResolve,
        CommandOperations.ArtifactsSubmit, CommandOperations.TasksAdoptResult, CommandOperations.ReviewsRequest,
        CommandOperations.ReviewsSubmit, CommandOperations.InteractionsCreate, CommandOperations.InteractionsApprovalUse,
        CommandOperations.ProposalsCreate, CommandOperations.ProposalsRevise, CommandOperations.ExecutionsRequest
    };

    public static bool ValidAction(string? actionId) => actionId is not null && ActionPattern.IsMatch(actionId);

    public static ReceiverReportCommand? Read(ReceiverReport? report)
    {
        if (report is null) return null;
        try { return JsonSerializer.Deserialize<ReceiverReportCommand>(report.StateJson, StoredOptions); }
        catch (JsonException) { return null; }
    }

    public static ReceiverActiveTurn? Active(ProjectMember member, ReceiverReport? report, ReceiverLease? lease, DateTimeOffset now)
    {
        if (!BranchSessions.IsOpen(member) || report is null || report.StoppedAt is not null || report.MembershipId != member.MembershipId ||
            report.ConnectorId != member.ParticipationConnectorId || lease?.IsHeldBy(report.ReceiverInstanceId, now) != true) return null;
        var state = Read(report);
        if (state?.ActiveTurn is not { } active || state.Activity is not (ReceiverActivities.Responding or ReceiverActivities.WaitingUser)) return null;
        if (member.SessionGeneration > 0 && (state.Workspace?.Generation != member.SessionGeneration ||
            state.Workspace.RequestId != member.SessionRequestId)) return null;
        return active;
    }

    public static bool CanStop(ReceiverReport? report) => Read(report)?.Capabilities.TryGetValue(ReceiverCapabilityKeys.TurnControls,
        out var control) == true && control.State == ReceiverCapabilityStates.Supported;

    public static ReceiverTurnStopView View(ReceiverTurnStop row) => new()
    {
        RequestId = row.RequestId, MembershipId = row.MembershipId, ConnectorId = row.ConnectorId,
        ReceiverInstanceId = row.ReceiverInstanceId, Generation = row.Generation, ExecutionId = row.ExecutionId,
        ActionId = row.ActionId, State = row.State, RequestedAt = row.RequestedAt, CompletedAt = row.CompletedAt, ErrorCode = row.ErrorCode,
        BranchId = row.BranchId
    };

    public static ReceiverTurnStop? Latest(IDataSession session, ProjectMember member, Guid receiverInstanceId, Guid? executionId = null) =>
        Latest(session, member, member, null, receiverInstanceId, executionId);

    /// <summary>branch-sessions.md §8: the latest stop request of one route session (<paramref name="branchId"/> null = base session).</summary>
    public static ReceiverTurnStop? Latest(IDataSession session, ProjectMember member, IRouteSession route, Guid? branchId,
        Guid receiverInstanceId, Guid? executionId = null)
    {
        var query = session.QueryNoTracking<ReceiverTurnStop>().Where(row => row.ProjectId == member.ProjectId &&
            row.MembershipId == member.MembershipId && row.ConnectorId == member.ParticipationConnectorId &&
            row.ReceiverInstanceId == receiverInstanceId && row.Generation == route.SessionGeneration && row.BranchId == branchId);
        if (executionId is { } execution) query = query.Where(row => row.ExecutionId == execution);
        return query.OrderByDescending(row => row.Id).FirstOrDefault();
    }

    public static void ValidateActive(CommandContext context, ProjectMember member, ReceiverReportCommand report) =>
        ValidateActive(context, member, member, null, report.ActiveTurn, report.Activity, report.Queue, "active_turn");

    /// <summary>branch-sessions.md §7: an active turn is a delivered action of that route session, after its cutoff.</summary>
    public static void ValidateActive(CommandContext context, ProjectMember member, IRouteSession route, Guid? branchId,
        ReceiverActiveTurn? turn, string activity, ReceiverQueueCounts? queue, string field)
    {
        if (turn is not { } active) return; // Older receivers remain compatible.
        if (!BranchSessions.IsOpen(route))
            throw new BusinessException(BusinessErrorCodes.ParticipationStale, "The session is closed.");
        if (active.ExecutionId == Guid.Empty || !ValidAction(active.ActionId) || active.StartedAt == default || active.StartedAt > context.Now.AddMinutes(5) ||
            (active.NativeProgressAt is { } progressAt && (progressAt == default || progressAt > context.Now.AddMinutes(5))))
            throw Fail.Validation("active_turn has an invalid execution identity or timestamp.", field);
        if (activity is not (ReceiverActivities.Responding or ReceiverActivities.WaitingUser) || queue is not { InFlight: > 0 })
            throw Fail.Validation("active_turn requires current in-flight work.", field);
        var eventId = Guid.ParseExact(active.ActionId[1..], "N");
        var source = context.Session.Query<EventRecord>().SingleOrDefault(row => row.ProjectId == member.ProjectId && row.EventId == eventId);
        var delivered = source is not null && context.Session.Query<InboxEntry>().Any(row =>
            row.EventSeq == source.Seq && row.RecipientAgentId == member.AgentId &&
            (branchId == null || row.BranchId == branchId) &&
            ((row.MembershipId == null && row.ConnectorId == null) || (row.MembershipId == member.MembershipId && row.ConnectorId == member.ParticipationConnectorId)));
        if (source is null || source.Seq <= route.HistoryAfterEventSeq || !delivered)
            throw new BusinessException(BusinessErrorCodes.ParticipationStale, "The active turn is not a current delivered action for this route.");
    }

    /// <summary>First observed E5 timestamp on a turn is monotonic for that turn identity in the same live session generation.</summary>
    internal static ReceiverActiveTurn? PreserveFirstProgress(ReceiverActiveTurn? previous, ReceiverActiveTurn? incoming, bool sameSession)
    {
        if (!sameSession || previous?.NativeProgressAt is not { } existing || incoming is null)
            return incoming;
        if (incoming.ExecutionId != previous.ExecutionId || !string.Equals(incoming.ActionId, previous.ActionId, StringComparison.Ordinal))
            return incoming;
        return incoming.NativeProgressAt == existing
            ? incoming
            : incoming with { NativeProgressAt = existing };
    }

    /// <summary>A stop request for this action exists. Action ids are source events, unique to one route session.</summary>
    public static bool IsStopped(IDataSession session, Guid projectId, Guid membershipId, Guid connectorId, long generation, string actionId) =>
        session.Query<ReceiverTurnStop>().Any(row => row.ProjectId == projectId && row.MembershipId == membershipId &&
            row.ConnectorId == connectorId && row.ActionId == actionId && (row.Generation == generation || row.BranchId != null));

    /// <summary>The latest report element stored for a branch session (branch-sessions.md §7).</summary>
    public static ReceiverBranchSessionReport? ReadBranch(BranchSession row)
    {
        if (row.ReportJson is null) return null;
        try { return JsonSerializer.Deserialize<ReceiverBranchSessionReport>(row.ReportJson, StoredOptions); }
        catch (JsonException) { return null; }
    }

    /// <summary>branch-sessions.md §8: the active turn of a branch session, from its latest report element on a live route report.</summary>
    public static ReceiverActiveTurn? ActiveIn(ProjectMember member, BranchSession row, ReceiverReport? report, ReceiverLease? lease, DateTimeOffset now)
    {
        if (!row.IsOpen || row.ReportJson is null || report is null || report.StoppedAt is not null || report.ConnectorId != member.ParticipationConnectorId ||
            row.ReportInstanceId != report.ReceiverInstanceId || lease?.IsHeldBy(report.ReceiverInstanceId, now) != true) return null;
        ReceiverBranchSessionReport? state;
        try { state = JsonSerializer.Deserialize<ReceiverBranchSessionReport>(row.ReportJson, StoredOptions); }
        catch (JsonException) { return null; }
        if (state?.ActiveTurn is not { } active || state.Activity is not (ReceiverActivities.Responding or ReceiverActivities.WaitingUser)) return null;
        var receipt = WorkspaceBindings.Receipt(row);
        if (receipt?.Generation != row.SessionGeneration || receipt.RequestId != row.SessionRequestId) return null;
        return active;
    }

    public static void FenceOutput(CommandContext context, string operation, string key, object payload)
    {
        if (context.Principal.IsAdmin || context.ProjectId is null || !FencedWrites.Contains(operation)) return;
        var parts = key.Split(':');
        var member = context.Session.Query<ProjectMember>().SingleOrDefault(row => row.ProjectId == context.ProjectId &&
            row.AgentId == context.Principal.AgentId && row.ParticipationConnectorId == context.Principal.ConnectorId);
        if (member is null) return;
        var generation = member.SessionGeneration;
        string? actionId = parts.Length == 3 && parts[0] == "act" && ValidAction(parts[1]) ? parts[1] : null;
        if (payload is CreateInteractionCommand { OperationContext: { } created }) actionId = ReceiverKeys.ActionId(created.SourceEventId);
        if (payload is UseInteractionApprovalCommand { OperationContext: { } used }) actionId = ReceiverKeys.ActionId(used.SourceEventId);
        if (payload is CreateInteractionCommand { ReceiverContext: { } native })
        {
            var project = context.Session.Query<Project>().SingleOrDefault(row => row.Id == member.ProjectId);
            var route = project is null ? null : BranchSessions.Find(context.Session, member, project, native.BranchId);
            if (route is null || route.SessionGeneration != native.SessionGeneration || route.SessionRequestId != native.SessionRequestId)
                return; // The native fence immediately following this one rejects the stale identity.
            generation = route.SessionGeneration;
            // Single-step native approvals have no operation source ID. Infer the
            // action only from their own live branch report, not the base report.
            if (actionId is null && project is not null &&
                BranchSessionProjections.Read(context.Session, project, member, route, context.Now) is { } state &&
                state.InstanceId == native.ReceiverInstanceId)
                actionId = state.ActiveTurn?.ActionId;
        }
        if (actionId is not null && IsStopped(context.Session, member.ProjectId, member.MembershipId,
            member.ParticipationConnectorId!.Value, generation, actionId))
            throw new BusinessException(BusinessErrorCodes.ParticipationStale, "This action has a turn-stop request; further business outputs are no longer accepted.");
    }

    public static ProjectMember RequireIdentity(CommandContext context, Guid membershipId, Guid connectorId, Guid instanceId, long generation) =>
        RequireIdentity(context, membershipId, connectorId, instanceId, generation, null).Member;

    /// <summary>
    /// branch-sessions.md §8: the identity of one route session. <paramref name="branchId"/> null (or the base branch) is the
    /// base session; any other branch must be an open branch session with that generation.
    /// </summary>
    public static (ProjectMember Member, IRouteSession Route, Guid BranchId) RequireIdentity(CommandContext context, Guid membershipId,
        Guid connectorId, Guid instanceId, long generation, Guid? branchId)
    {
        var member = context.Session.Query<ProjectMember>().SingleOrDefault(row => row.ProjectId == context.ProjectId && row.MembershipId == membershipId)
            ?? throw Fail.NotFound("Membership");
        var project = context.Session.Query<Project>().Single(row => row.Id == member.ProjectId);
        var resolvedBranch = branchId ?? BranchSessions.BaseBranch(member, project);
        IRouteSession? route = BranchSessions.Find(context.Session, member, project, resolvedBranch);
        if (route is null || !BranchSessions.IsOpen(route))
            throw new BusinessException(BusinessErrorCodes.ParticipationStale, "The selected receiver, instance or session generation has changed.");
        var lease = context.Session.Query<ReceiverLease>().SingleOrDefault(row => row.ConnectorId == connectorId);
        if (member.ParticipationConnectorId != connectorId || route.SessionGeneration != generation ||
            lease?.IsHeldBy(instanceId, context.Now) != true ||
            !context.Session.Query<Connector>().Any(row => row.Id == connectorId && row.RevokedAt == null) ||
            !context.Session.Query<Agent>().Any(row => row.Id == member.AgentId && !row.Archived))
            throw new BusinessException(BusinessErrorCodes.ParticipationStale, "The selected receiver, instance or session generation has changed.");
        return (member, route, resolvedBranch);
    }
}
