using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

internal static class BranchPermissionPolicies
{
    private static IQueryable<T> Set<T>(IDataSession session, bool noTracking) where T : class =>
        noTracking ? session.QueryNoTracking<T>() : session.Query<T>();

    public static string? SelectedMode(IDataSession session, Guid branchId, Guid membershipId) =>
        SelectedMode(session, branchId, membershipId, noTracking: false);

    private static string? SelectedMode(IDataSession session, Guid branchId, Guid membershipId, bool noTracking)
    {
        var memberOverride = Set<BranchPermissionOverride>(session, noTracking)
            .SingleOrDefault(item => item.BranchId == branchId && item.MembershipId == membershipId);
        return memberOverride?.PermissionMode ?? Set<ConversationBranch>(session, noTracking)
            .SingleOrDefault(item => item.BranchId == branchId)?.DefaultPermissionMode;
    }

    private static BranchPermissionOverride? Override(IDataSession session, Guid branchId, Guid membershipId, bool noTracking) =>
        Set<BranchPermissionOverride>(session, noTracking)
            .SingleOrDefault(item => item.BranchId == branchId && item.MembershipId == membershipId);

    internal static ReceiverReport? Report(IDataSession session, ProjectMember member, bool noTracking = false) =>
        member.ParticipationConnectorId is not { } connector ? null : Set<ReceiverReport>(session, noTracking)
            .SingleOrDefault(item => item.ProjectId == member.ProjectId && item.MembershipId == member.MembershipId && item.ConnectorId == connector);

    internal static bool Supports(ReceiverReportCommand? report, string capability) =>
        report?.Capabilities.TryGetValue(capability, out var value) == true && value.State == ReceiverCapabilityStates.Supported;

    /// <summary>A common preference is durable even when this receiver cannot select it on session creation.</summary>
    public static string? SessionMode(IDataSession session, Guid branchId, ProjectMember member)
    {
        // Retain the existing explicitly selected per-member API behaviour. Common
        // selections clear those overrides and use capability-filtered inheritance.
        if (Override(session, branchId, member.MembershipId, noTracking: false) is { } memberOverride) return memberOverride.PermissionMode;
        return Supports(ReceiverTurnControls.Read(Report(session, member)), ReceiverCapabilityKeys.SessionPermissionModes)
            ? SelectedMode(session, branchId, member.MembershipId) : null;
    }

    public static bool PreserveSessionMode(IDataSession session, Guid branchId, ProjectMember member) =>
        Override(session, branchId, member.MembershipId, noTracking: false) is not null ||
        Supports(ReceiverTurnControls.Read(Report(session, member)), ReceiverCapabilityKeys.SessionPermissionModes);

    private static bool CanApplyCommonMode(IDataSession session, IRouteSession route, ReceiverReport? currentReport, bool noTracking, ProjectMember? resolvedMember = null)
    {
        var member = route as ProjectMember ?? resolvedMember ?? Set<ProjectMember>(session, noTracking).Single(item => item.MembershipId == route.MembershipId);
        var report = currentReport ?? Report(session, member, noTracking);
        var state = ReceiverTurnControls.Read(report);
        var supportsSession = Supports(state, ReceiverCapabilityKeys.SessionPermissionModes);
        if (!BranchSessions.IsOpen(route)) return supportsSession;
        if (!Supports(state, ReceiverCapabilityKeys.LivePermissionModes)) return false;
        if (supportsSession) return true;
        // A live-only controller may update a ready existing native session, but
        // must not receive a creation-time mode while it is still starting.
        var receipt = WorkspaceBindings.Receipt(route);
        if (receipt is not { State: "ready" } || receipt.Generation != route.SessionGeneration || receipt.RequestId != route.SessionRequestId) return false;
        return route is BranchSession branch
            ? branch.ReportInstanceId == report?.ReceiverInstanceId && ReceiverTurnControls.ReadBranch(branch)?.Session == ReceiverSessionStates.Ready
            : state?.Session == ReceiverSessionStates.Ready;
    }

    public static bool NeedsReconcile(IDataSession session, IRouteSession route, Guid branchId, bool retryFailed = false, ReceiverReport? currentReport = null) =>
        ComputeReconcileMode(session, route, branchId, retryFailed, currentReport, noTracking: true) is not null;

    public static bool Reconcile(IDataSession session, IRouteSession route, Guid branchId, bool retryFailed = false, ReceiverReport? currentReport = null) =>
        ReconcileCore(session, route, branchId, retryFailed, currentReport, resolvedMember: null, branches: null, overrides: null);

    private static bool ReconcileCore(
        IDataSession session,
        IRouteSession route,
        Guid branchId,
        bool retryFailed,
        ReceiverReport? currentReport,
        ProjectMember? resolvedMember,
        IReadOnlyDictionary<Guid, ConversationBranch>? branches,
        IReadOnlyDictionary<Guid, BranchPermissionOverride>? overrides)
    {
        if (ComputeReconcileMode(session, route, branchId, retryFailed, currentReport, noTracking: false, resolvedMember, branches, overrides) is not { } effective)
            return false;
        route.RequestPermissionMode(effective);
        return true;
    }

    private static string? ComputeReconcileMode(
        IDataSession session,
        IRouteSession route,
        Guid branchId,
        bool retryFailed,
        ReceiverReport? currentReport,
        bool noTracking,
        ProjectMember? resolvedMember = null,
        IReadOnlyDictionary<Guid, ConversationBranch>? branches = null,
        IReadOnlyDictionary<Guid, BranchPermissionOverride>? overrides = null)
    {
        var memberOverride = overrides is not null
            ? overrides.GetValueOrDefault(branchId)
            : Override(session, branchId, route.MembershipId, noTracking);
        if (memberOverride is null && !CanApplyCommonMode(session, route, currentReport, noTracking, resolvedMember)) return null;
        var defaultMode = branches is not null
            ? branches.GetValueOrDefault(branchId)?.DefaultPermissionMode
            : Set<ConversationBranch>(session, noTracking).SingleOrDefault(item => item.BranchId == branchId)?.DefaultPermissionMode;
        var selected = memberOverride?.PermissionMode ?? defaultMode;
        var effective = selected ?? ReceiverPermissionModes.WorkspaceWrite;
        // Preserve the untouched implicit baseline. Clearing a full-access override,
        // however, must explicitly request the inherited workspace_write mode.
        var retry = retryFailed && WorkspaceBindings.Receipt(route)?.PermissionChange is { State: "failed" } failed && failed.Revision == route.PermissionRevision;
        if (!retry && (route.PermissionMode == effective || selected is null && route.PermissionMode is null)) return null;
        return effective;
    }

    public static void ReconcileBase(IDataSession session, ProjectMember member)
    {
        var project = session.Query<Project>().SingleOrDefault(item => item.Id == member.ProjectId);
        if (project is not null) Reconcile(session, member, BranchSessions.BaseBranch(member, project));
    }

    public static void ReconcileMemberAfterReport(
        CommandContext context,
        ProjectMember member,
        ReceiverReport report,
        Project? project = null,
        IReadOnlyList<BranchSession>? branchSessions = null)
    {
        project ??= context.Session.Query<Project>().Single(item => item.Id == member.ProjectId);
        var branches = context.Session.QueryNoTracking<ConversationBranch>()
            .Where(item => item.ProjectId == member.ProjectId)
            .ToDictionary(item => item.BranchId);
        var overrides = context.Session.QueryNoTracking<BranchPermissionOverride>()
            .Where(item => item.MembershipId == member.MembershipId)
            .ToDictionary(item => item.BranchId);

        ReconcileAndNotify(context, member, member, BranchSessions.BaseBranch(member, project),
            currentReport: report, branches: branches, overrides: overrides);

        var routes = branchSessions is not null
            ? branchSessions.Where(item => item.ConnectorId == member.ParticipationConnectorId).OrderBy(item => item.Id).ToList()
            : context.Session.Query<BranchSession>().Where(item => item.ProjectId == member.ProjectId &&
                item.MembershipId == member.MembershipId && item.ConnectorId == member.ParticipationConnectorId).ToList();
        foreach (var route in routes)
        {
            if (branches.TryGetValue(route.BranchId, out var branch) && branch.DeletedAt == null)
            {
                ReconcileAndNotify(context, member, route, route.BranchId,
                    currentReport: report, branches: branches, overrides: overrides);
            }
        }
    }

    private static void ReconcileAndNotify(
        CommandContext context,
        ProjectMember member,
        IRouteSession route,
        Guid branchId,
        bool retryFailed = false,
        ReceiverReport? currentReport = null,
        IReadOnlyDictionary<Guid, ConversationBranch>? branches = null,
        IReadOnlyDictionary<Guid, BranchPermissionOverride>? overrides = null)
    {
        if (ReconcileCore(context.Session, route, branchId, retryFailed, currentReport, member, branches, overrides))
            context.Emit("receiver.permission_mode_requested", member.AgentId, null, new
            { membership_id = member.MembershipId, branch_id = branchId, generation = route.SessionGeneration, permission_revision = route.PermissionRevision });
    }

    public static void SetOverride(CommandContext context, ConversationBranch branch, Guid membershipId, string? mode)
    {
        var row = context.Session.Query<BranchPermissionOverride>().SingleOrDefault(item => item.BranchId == branch.BranchId && item.MembershipId == membershipId);
        if (mode is null)
        {
            if (row is not null) context.Session.Remove(row);
        }
        else if (row is null) context.Session.Add(BranchPermissionOverride.Create(branch.ProjectId, branch.BranchId, membershipId, mode));
        else row.SetMode(mode);
        branch.TouchPermissionSettings();
    }

    public static void ValidateMode(string? mode, bool allowFollow = false)
    {
        if (allowFollow && mode is null) return;
        if (mode is not (ReceiverPermissionModes.WorkspaceWrite or ReceiverPermissionModes.FullAccess))
            throw Fail.Validation("Choose workspace_write, full_access, or follow the session where allowed.", "permission_mode");
    }

    public static void Changed(CommandContext context, ConversationBranch branch) =>
        context.Emit("conversation.permission_settings_changed", branch.BranchId, null,
            new { branch_id = branch.BranchId, version = branch.PermissionSettingsVersion });

    public static void ReconcileBranch(CommandContext context, Project project, ConversationBranch branch, Guid? membershipId = null, bool followersOnly = false, bool retryFailed = false)
    {
        foreach (var member in context.Session.Query<ProjectMember>()
            .Where(item => item.ProjectId == project.Id && (item.ScopeBranchId == null || item.ScopeBranchId == branch.BranchId))
            .ToList())
        {
            if (membershipId is not null && member.MembershipId != membershipId) continue;
            if (followersOnly && context.Session.Query<BranchPermissionOverride>().Any(item => item.BranchId == branch.BranchId && item.MembershipId == member.MembershipId)) continue;
            var route = BranchSessions.Find(context.Session, member, project, branch.BranchId);
            if (route is not null) ReconcileAndNotify(context, member, route, branch.BranchId, retryFailed);
        }
    }
}
