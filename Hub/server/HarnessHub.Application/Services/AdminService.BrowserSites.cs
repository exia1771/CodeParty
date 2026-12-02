using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public async Task<BrowserSiteAuthorizationSetView> GetBrowserSitesAsync(
        Guid projectId,
        Guid membershipId,
        Guid? branchId = null,
        CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        if (projectId == Guid.Empty) throw Fail.Validation("project_id is required.", "project_id");
        if (membershipId == Guid.Empty) throw Fail.Validation("membership_id is required.", "membership_id");
        if (branchId == Guid.Empty) throw Fail.Validation("branch_id must identify a branch.", "branch_id");

        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var (_, member, targetBranchId, route) = LoadBrowserSiteTarget(session, projectId, membershipId, branchId);
        return BrowserSitePolicies.ToView(projectId, member.MembershipId, targetBranchId, route);
    }

    public Task<CommandResult<BrowserSiteAuthorizationSetView>> SetBrowserSitesAsync(
        Guid projectId,
        SetBrowserSitesCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.browser_sites.set", projectId, options, command, context =>
        {
            context.RequireAdmin();
            if (projectId == Guid.Empty) throw Fail.Validation("project_id is required.", "project_id");
            if (command is null || command.MembershipId == Guid.Empty)
                throw Fail.Validation("membership_id is required.", "membership_id");
            if (command.BranchId == Guid.Empty)
                throw Fail.Validation("branch_id must identify a branch.", "branch_id");
            if (command.ExpectedRevision < 0)
                throw Fail.Validation("expected_revision must be nonnegative.", "expected_revision");

            var (project, member, targetBranchId, existingRoute) =
                LoadBrowserSiteTarget(context.Session, projectId, command.MembershipId, command.BranchId);

            var currentRevision = existingRoute?.BrowserSitesRevision ?? 0L;
            if (command.ExpectedRevision != currentRevision)
            {
                throw new BusinessException(BusinessErrorCodes.VersionConflict,
                    "已授权站点配置已更新，请刷新后重试。",
                    new Dictionary<string, object?> { ["latest_version"] = currentRevision });
            }

            var normalized = BrowserSitePolicies.NormalizeAndValidateSites(command.Sites, serverOptions.AllowLoopbackBrowserOrigins);
            var route = existingRoute;
            if (route is null)
            {
                if (member.ScopeBranchId is not null || !BranchSessions.CanDeliver(context.Session, member, project, targetBranchId))
                {
                    throw new BusinessException(BusinessErrorCodes.UnsupportedCapability,
                        "The selected receiver does not support branch-scoped browser site policies.");
                }

                var branchSession = BranchSession.Create(
                    projectId,
                    member.AgentId,
                    member.MembershipId,
                    targetBranchId,
                    member.ParticipationConnectorId!.Value,
                    context.Now);
                context.Session.Add(branchSession);
                route = branchSession;
            }

            route.ConfigureBrowserSites(BrowserSitePolicies.Serialize(normalized));
            return Task.FromResult(BrowserSitePolicies.ToView(projectId, member.MembershipId, targetBranchId, route));
        }, cancellationToken: cancellationToken);

    private static (Project Project, ProjectMember Member, Guid TargetBranchId, IRouteSession? Route) LoadBrowserSiteTarget(
        IDataSession session,
        Guid projectId,
        Guid membershipId,
        Guid? branchId)
    {
        var project = session.Query<Project>().SingleOrDefault(item => item.Id == projectId && item.ArchivedAt == null)
            ?? throw Fail.NotFound("Conversation");
        var member = session.Query<ProjectMember>().SingleOrDefault(item => item.ProjectId == projectId && item.MembershipId == membershipId)
            ?? throw Fail.NotFound("Membership");
        var targetBranchId = branchId ?? BranchSessions.BaseBranch(member, project);
        if (!session.QueryNoTracking<ConversationBranch>().Any(item => item.ProjectId == projectId && item.BranchId == targetBranchId && item.DeletedAt == null))
            throw Fail.NotFound("Branch");
        if (member.ScopeBranchId is { } scopedBranch && targetBranchId != scopedBranch)
            throw Fail.InvalidTransition("This member is restricted to its clone branch.");
        var route = BranchSessions.Find(session, member, project, targetBranchId);
        return (project, member, targetBranchId, route);
    }
}
