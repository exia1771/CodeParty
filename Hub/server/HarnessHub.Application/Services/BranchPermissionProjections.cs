using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

internal static class BranchPermissionProjections
{
    public static BranchPermissionSettingsView Read(IDataSession session, Project project, ConversationBranch branch, DateTimeOffset now)
    {
        var overrides = session.Query<BranchPermissionOverride>().Where(item => item.BranchId == branch.BranchId).ToList().ToDictionary(item => item.MembershipId, item => item.PermissionMode);
        var views = new List<BranchMemberPermissionSettingView>();
        foreach (var member in session.Query<ProjectMember>()
            .Where(item => item.ProjectId == project.Id && (item.ScopeBranchId == null || item.ScopeBranchId == branch.BranchId))
            .ToList())
        {
            var agent = session.Query<Agent>().SingleOrDefault(item => item.Id == member.AgentId && !item.Archived);
            if (agent is null) continue;
            var selected = overrides.GetValueOrDefault(member.MembershipId);
            var effective = selected ?? branch.DefaultPermissionMode ?? ReceiverPermissionModes.WorkspaceWrite;
            var route = BranchSessions.Find(session, member, project, branch.BranchId);
            var workspace = route is null ? null : WorkspaceBindings.ToView(session, member, route, project);
            var report = BranchPermissionPolicies.Report(session, member);
            var lease = member.ParticipationConnectorId is { } connector ? session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connector) : null;
            var online = report is not null && report.StoppedAt is null && lease?.IsHeldBy(report.ReceiverInstanceId, now) == true;
            var capabilityReport = ReceiverTurnControls.Read(report);
            var capabilities = capabilityReport?.Capabilities;
            var supportsSession = BranchPermissionPolicies.Supports(capabilityReport, ReceiverCapabilityKeys.SessionPermissionModes);
            var supportsLive = BranchPermissionPolicies.Supports(capabilityReport, ReceiverCapabilityKeys.LivePermissionModes);
            var receipt = route is null ? null : WorkspaceBindings.Receipt(route);
            var native = route is null || !BranchSessions.IsOpen(route) ? null : BranchSessionProjections.Read(session, project, member, route, now);
            var ready = native?.Session == ReceiverSessionStates.Ready && receipt?.State == "ready" && receipt.Generation == route!.SessionGeneration && receipt.RequestId == route.SessionRequestId;
            string display; string? reason;
            if (member.ParticipationConnectorId is null) { display = "unavailable"; reason = "no_connector"; }
            else if (capabilities is null) { display = "unavailable"; reason = "capability_unreported"; }
            else if (!supportsSession && !supportsLive) { display = "unavailable"; reason = "session_permissions_unsupported"; }
            else if (route is null || !BranchSessions.IsOpen(route))
            {
                if (!supportsSession) { display = "unavailable"; reason = "session_permissions_unsupported"; }
                else { display = "next_session"; reason = route is null ? "session_not_opened" : "session_closed"; }
            }
            else if (!online) { display = "pending"; reason = "receiver_offline"; }
            else if (!ready) { display = "pending"; reason = "session_not_ready"; }
            else if ((route.PermissionMode is null || route.PermissionMode == effective) &&
                (workspace!.PermissionRevision == 0 && receipt!.PermissionMode == effective || workspace!.PermissionRevision > 0 && workspace.PermissionChange is { State: "applied" } applied && applied.Revision == workspace.PermissionRevision && applied.PermissionMode == effective))
                { display = "applied"; reason = null; }
            else if (!supportsLive) { display = "next_session"; reason = "live_permissions_unsupported"; }
            else if (route.PermissionMode is not null && route.PermissionMode != effective) { display = "pending"; reason = "permission_unconfirmed"; }
            else if (workspace!.PermissionChange is { State: "applying" or "deferred" or "failed" } change) { display = change.State; reason = change.ErrorCode; }
            else { display = "pending"; reason = "permission_unconfirmed"; }
            views.Add(new BranchMemberPermissionSettingView
            {
                MembershipId = member.MembershipId, AgentId = member.AgentId, AgentName = agent.Name, OverridePermissionMode = selected,
                EffectivePermissionMode = effective, FollowsSession = selected is null, HasNativeSession = route is not null && BranchSessions.IsOpen(route), IsOnline = online,
                LiveChangeAvailable = online && ready && supportsLive, State = display, ReasonCode = reason, Workspace = workspace
            });
        }
        return new BranchPermissionSettingsView
        {
            BranchId = branch.BranchId, DefaultPermissionMode = branch.DefaultPermissionMode ?? ReceiverPermissionModes.WorkspaceWrite,
            Version = branch.PermissionSettingsVersion, FollowerCount = views.Count(item => item.FollowsSession), OverrideCount = views.Count(item => !item.FollowsSession),
            UnavailableCount = views.Count(item => item.State == "unavailable"), Members = views.OrderBy(item => item.AgentName, StringComparer.Ordinal).ThenBy(item => item.AgentId).ToArray()
        };
    }
}
