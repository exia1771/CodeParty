using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>
/// Branch sessions (docs/contracts/branch-sessions.md): a route's base session is its member row (bound to
/// its clone scope, its persisted session branch, or the primary branch); sessions in other branches are <see cref="BranchSession"/> rows.
/// Only routes whose selected receiver declares <c>branch_sessions</c> get rows; everything else keeps the
/// single-branch behaviour of conversation-branches.md.
/// </summary>
internal static class BranchSessions
{
    private static readonly JsonSerializerOptions StoredOptions = new(HarnessJson.Options)
    { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip };

    /// <summary>The branch the route's base session (member row) is bound to.</summary>
    public static Guid BaseBranch(ProjectMember member, Project project) => BranchOf(member, project);

    /// <summary>
    /// The session of a route in one branch: the member row when the branch is its base branch, otherwise the
    /// branch session row (null when the route never had one there).
    /// </summary>
    public static IRouteSession? Find(IDataSession session, ProjectMember member, Project project, Guid? branchId)
    {
        if (branchId is null || branchId == BaseBranch(member, project)) return member;
        if (!BranchScope.Includes(session, member, branchId.Value, project)) return null;
        return session.Query<BranchSession>().SingleOrDefault(item => item.ProjectId == member.ProjectId &&
            item.MembershipId == member.MembershipId && item.BranchId == branchId);
    }

    /// <summary>Every open branch-session row of a route (the base session is not included).</summary>
    public static List<BranchSession> OpenRows(IDataSession session, ProjectMember member) =>
        session.Query<BranchSession>().Where(item => item.ProjectId == member.ProjectId && item.MembershipId == member.MembershipId &&
            item.SessionClosedAt == null).ToList();

    public static bool IsOpen(IRouteSession route) => route.SessionClosedAt is null && HasCurrentBinding(route);

    // A clone previously moved with the primary branch must open a new generation in its own branch.
    public static bool HasCurrentBinding(IRouteSession route) =>
        route is not ProjectMember { ScopeBranchId: { } scope, SessionBranchId: { } stored } || scope == stored;

    /// <summary>The bound branch of any route session.</summary>
    public static Guid BranchOf(IRouteSession route, Project project) => BranchOf(route, project.ActiveBranchId);

    public static Guid BranchOf(IRouteSession route, Guid primaryBranchId) =>
        (route as ProjectMember)?.ScopeBranchId ?? route.SessionBranchId ?? primaryBranchId;

    public static bool CanDeliver(IDataSession session, ProjectMember member, Project project, Guid branchId) =>
        branchId == BaseBranch(member, project) || (BranchScope.Includes(session, member, branchId, project) && Supports(session, member));

    /// <summary>§2: the selected receiver's latest report declares branch_sessions (and the two capabilities it needs).</summary>
    public static bool Supports(IDataSession session, ProjectMember member)
    {
        if (member.ParticipationConnectorId is not { } connectorId) return false;
        var report = session.Query<ReceiverReport>().SingleOrDefault(item => item.ProjectId == member.ProjectId &&
            item.MembershipId == member.MembershipId && item.ConnectorId == connectorId);
        if (report is null) return false;
        ReceiverReportCommand? state;
        try { state = JsonSerializer.Deserialize<ReceiverReportCommand>(report.StateJson, StoredOptions); }
        catch (JsonException) { return false; }
        return state is not null && Supported(state.Capabilities, ReceiverCapabilityKeys.BranchSessions) &&
            Supported(state.Capabilities, ReceiverCapabilityKeys.WorkspaceSessions) &&
            Supported(state.Capabilities, ReceiverCapabilityKeys.ConversationBranches);
    }

    private static bool Supported(IReadOnlyDictionary<string, ReceiverCapability> capabilities, string key) =>
        capabilities.TryGetValue(key, out var capability) && capability?.State == ReceiverCapabilityStates.Supported;

    /// <summary>
    /// §4.2 send-to-activate for one route and branch, inside the caller's write transaction. Returns the open session,
    /// or null when the route cannot run that branch (unsupported receiver outside its base branch). An already open
    /// session only records activity. A (re)opened one gets a new generation whose cutoff precedes the triggering event.
    /// </summary>
    public static IRouteSession? Activate(CommandContext context, ProjectMember member, Project project, Guid branchId)
    {
        if (member.ParticipationConnectorId is not { } connectorId) return null;
        if (!CanDeliver(context.Session, member, project, branchId)) return null;

        IRouteSession? route = Find(context.Session, member, project, branchId);
        var branchWorkspace = WorkspaceBindings.DesiredMemberPath(context.Session, member, project, branchId, route);
        if (route is not null && IsOpen(route) &&
            (route is not ProjectMember baseRoute ||
                string.Equals(baseRoute.SessionWorkspaceOverride ?? WorkspaceBindings.DesiredPath(baseRoute, project), branchWorkspace, StringComparison.Ordinal)))
        {
            BranchPermissionPolicies.Reconcile(context.Session, route, branchId);
            route.TouchSession(context.Now);
            return route;
        }

        BranchSession? row = null;
        if (route is null)
        {
            row = BranchSession.Create(member.ProjectId, member.AgentId, member.MembershipId, branchId, connectorId, context.Now);
            context.Session.Add(row);
            route = row;
        }
        else if (route is BranchSession existing)
        {
            existing.Reconnect(connectorId);
            row = existing;
        }

        // A route that ran this branch before resumes it; a first session there starts fresh.
        var mode = HasCurrentBinding(route) && route.SessionGeneration > 0 && string.Equals(
            (route as ProjectMember)?.SessionWorkspaceOverride ?? WorkspaceBindings.DesiredPath(route, project),
            branchWorkspace, StringComparison.Ordinal)
            ? BranchSessionModes.Resume : BranchSessionModes.Fresh;
        var cutoff = context.Session.Query<EventRecord>().Where(item => item.ProjectId == member.ProjectId)
            .Select(item => (long?)item.Seq).Max() ?? 0;
        var requestedBase = WorkspaceBindings.DesiredPath(member, project);
        var branchOverride = WorkspaceBindings.BranchOverridePath(context.Session, member, project, branchId);
        route.RequestSession(Guid.NewGuid(), requestedBase, cutoff, branchId, mode,
            BranchPermissionPolicies.SessionMode(context.Session, branchId, member),
            preservePermissionMode: BranchPermissionPolicies.PreserveSessionMode(context.Session, branchId, member),
            branchWorkspace: branchOverride);
        route.TouchSession(context.Now);
        EmitRequested(context, member, route, branchId);
        return route;
    }

    /// <summary>§6.3: closes one route session and tells the receiver (no inbox recipients).</summary>
    public static void Close(CommandContext context, ProjectMember member, IRouteSession route, Guid branchId, string reason,
        IDictionary<ReceiverRuntimeSnapshots.SnapshotEntryKey, ReceiverRuntimeSnapshot>? snapshots = null)
    {
        if (!IsOpen(route)) return;
        // Older hubs kept the runtime on the scoped branch row. Preserve it before closing clears live state.
        if (reason != RouteSessionCloseReasons.BranchDeleted && route is BranchSession row &&
            ReceiverRuntimeSnapshots.ReadRuntime(row.RuntimeJson) is { } runtime)
            ReceiverRuntimeSnapshots.Record(context.Session, member, row, branchId, runtime, snapshots);
        route.CloseSession(reason, context.Now);
        context.EmitFor(member.ProjectId, "receiver.session_closed", member.AgentId, null, new
        {
            membership_id = member.MembershipId,
            branch_id = branchId,
            generation = route.SessionGeneration,
            reason
        });
    }

    /// <summary>§2 downgrade and connector change: every non-base session of the route closes.</summary>
    public static void CloseRows(CommandContext context, ProjectMember member, string reason,
        IReadOnlyList<BranchSession>? openRows = null,
        IDictionary<ReceiverRuntimeSnapshots.SnapshotEntryKey, ReceiverRuntimeSnapshot>? snapshots = null)
    {
        foreach (var row in openRows ?? OpenRows(context.Session, member)) Close(context, member, row, row.BranchId, reason, snapshots);
    }

    public static void EmitRequested(CommandContext context, ProjectMember member, IRouteSession route, Guid branchId) =>
        context.EmitFor(member.ProjectId, "receiver.session_requested", member.AgentId, null, new
        {
            membership_id = member.MembershipId,
            generation = route.SessionGeneration,
            branch_id = branchId,
            session_mode = route.SessionMode
        });
}
