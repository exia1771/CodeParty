using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public async Task<BranchPermissionSettingsView> GetBranchPermissionSettingsAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken = default)
    {
        if (!accessor.Current.IsAdmin) throw Fail.Forbidden("Only the desktop may read branch permission settings.");
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var project = session.Query<Project>().SingleOrDefault(item => item.Id == projectId && item.ArchivedAt == null) ?? throw Fail.NotFound("Project");
        var branch = session.Query<ConversationBranch>().SingleOrDefault(item => item.ProjectId == projectId && item.BranchId == branchId && item.DeletedAt == null) ?? throw Fail.NotFound("Branch");
        return BranchPermissionProjections.Read(session, project, branch, clock.UtcNow);
    }

    public Task<CommandResult<BranchPermissionSettingsView>> SetBranchPermissionDefaultAsync(Guid projectId, SetBranchPermissionDefaultCommand command,
        CommandOptions options, CancellationToken cancellationToken = default) => executor.ExecuteAdminAsync("admin.branches.permission_default", projectId, options, command, async context =>
        {
            var (project, branch) = PermissionBranch(context, command.BranchId, command.ExpectedVersion);
            BranchPermissionPolicies.ValidateMode(command.PermissionMode);
            branch.SetDefaultPermissionMode(command.PermissionMode);
            if (command.ResetMemberOverrides)
            {
                foreach (var memberOverride in context.Session.Query<BranchPermissionOverride>()
                    .Where(item => item.ProjectId == projectId && item.BranchId == branch.BranchId).ToList())
                    context.Session.Remove(memberOverride);
                // Reconciliation queries must see the cleared overrides inside this
                // transaction; the command executor alone commits the whole change.
                await context.Session.SaveChangesAsync(cancellationToken);
            }
            BranchPermissionPolicies.ReconcileBranch(context, project, branch, followersOnly: !command.ResetMemberOverrides, retryFailed: true);
            BranchPermissionPolicies.Changed(context, branch);
            return BranchPermissionProjections.Read(context.Session, project, branch, context.Now);
        }, cancellationToken: cancellationToken, authorize: context => { context.RequireAdmin(); return Task.CompletedTask; });

    public Task<CommandResult<BranchPermissionSettingsView>> SetBranchMemberPermissionOverrideAsync(Guid projectId, SetBranchMemberPermissionOverrideCommand command,
        CommandOptions options, CancellationToken cancellationToken = default) => executor.ExecuteAdminAsync("admin.branches.permission_override", projectId, options, command, async context =>
        {
            var (project, branch) = PermissionBranch(context, command.BranchId, command.ExpectedVersion);
            BranchPermissionPolicies.ValidateMode(command.PermissionMode, allowFollow: true);
            if (command.MembershipId == Guid.Empty || !context.Session.Query<ProjectMember>().Any(item =>
                item.ProjectId == projectId && item.MembershipId == command.MembershipId &&
                (item.ScopeBranchId == null || item.ScopeBranchId == branch.BranchId))) throw Fail.NotFound("Membership");
            BranchPermissionPolicies.SetOverride(context, branch, command.MembershipId, command.PermissionMode);
            await context.Session.SaveChangesAsync(cancellationToken);
            BranchPermissionPolicies.ReconcileBranch(context, project, branch, membershipId: command.MembershipId, retryFailed: true);
            BranchPermissionPolicies.Changed(context, branch);
            return BranchPermissionProjections.Read(context.Session, project, branch, context.Now);
        }, cancellationToken: cancellationToken, authorize: context => { context.RequireAdmin(); return Task.CompletedTask; });

    private static (Project Project, ConversationBranch Branch) PermissionBranch(CommandContext context, Guid branchId, long version)
    {
        context.RequireAdmin();
        if (branchId == Guid.Empty || version < 0) throw Fail.Validation("A current branch and nonnegative policy version are required.");
        var project = context.Session.Query<Project>().SingleOrDefault(item => item.Id == context.ProjectId && item.ArchivedAt == null) ?? throw Fail.NotFound("Project");
        var branch = context.Session.Query<ConversationBranch>().SingleOrDefault(item => item.ProjectId == project.Id && item.BranchId == branchId && item.DeletedAt == null) ?? throw Fail.NotFound("Branch");
        if (branch.PermissionSettingsVersion != version) throw new BusinessException(BusinessErrorCodes.VersionConflict, "The branch permission settings changed; refresh before saving.");
        return (project, branch);
    }
}
