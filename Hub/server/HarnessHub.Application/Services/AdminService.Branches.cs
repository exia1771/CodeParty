using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;
using HarnessHub.Application.Validation;

namespace HarnessHub.Application.Services;

/// <summary>Desktop-only branch create / switch / rename (docs/contracts/conversation-branches.md §5–§6).</summary>
public sealed partial class AdminService
{
    public Task<CommandResult<ConversationBranchesView>> CreateConversationBranchAsync(Guid projectId,
        CreateConversationBranchCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.branches.create", projectId, options, command, async context =>
        {
            context.RequireAdmin();
            var project = LoadBranchProject(context, projectId);
            var title = ConversationBranches.ValidateTitle(command.Title);
            RequireBranchRevision(project, command.ExpectedBranchRevision, command.ExpectedActiveBranchId);
            if (command.SideQuestionSourceBranchId is not null || command.SideQuestionSourceMessageId is not null)
                throw Fail.InvalidTransition("创建旁问请直接随首条消息提交，不再创建空旁问分支。");
            var branch = ConversationBranch.Create(Guid.NewGuid(), projectId, ConversationBranches.NextOrdinal(context.Session, projectId),
                title, context.Principal.PrincipalId, context.Now);
            if (!command.CreateOnly && project.HasActiveBranch) RequireRoutesCanFollow(context, project, branch);
            context.Session.Add(branch);
            if (command.CreateOnly) EmitBranchUpdated(context, branch);
            if (command.CreateOnly && project.HasActiveBranch)
            {
                // Preparing a branch never changes the active conversation or asks a receiver to follow.
                await context.Session.SaveChangesAsync(cancellationToken);
                return ConversationBranches.ListView(context.Session, project, context.Now);
            }
            return await ActivateBranchAsync(context, project, branch, created: true, cancellationToken);
        }, cancellationToken: cancellationToken);

    public Task<CommandResult<ConversationBranchesView>> SwitchConversationBranchAsync(Guid projectId,
        SwitchConversationBranchCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.branches.switch", projectId, options, command, async context =>
        {
            context.RequireAdmin();
            var project = LoadBranchProject(context, projectId);
            RequireBranchRevision(project, command.ExpectedBranchRevision, command.ExpectedActiveBranchId);
            var branch = context.Session.Query<ConversationBranch>()
                .SingleOrDefault(item => item.BranchId == command.BranchId && item.ProjectId == projectId && item.DeletedAt == null)
                ?? throw Fail.NotFound("Branch");
            if (branch.BranchId == project.ActiveBranchId)
                throw Fail.InvalidTransition("The branch is already active.");
            RequireRoutesCanFollow(context, project, branch);
            branch.Activate(context.Now);
            return await ActivateBranchAsync(context, project, branch, created: false, cancellationToken);
        }, cancellationToken: cancellationToken);

    public Task<CommandResult<ConversationBranchView>> RenameConversationBranchAsync(Guid projectId, Guid branchId,
        RenameConversationBranchCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.branches.rename", projectId, options, new { branch_id = branchId, command }, context =>
        {
            context.RequireAdmin();
            var project = LoadBranchProject(context, projectId);
            var title = ConversationBranches.ValidateTitle(command.Title);
            var branch = context.Session.Query<ConversationBranch>()
                .SingleOrDefault(item => item.BranchId == branchId && item.ProjectId == projectId && item.DeletedAt == null)
                ?? throw Fail.NotFound("Branch");
            if (command.ExpectedVersion != branch.Version)
                throw new BusinessException(BusinessErrorCodes.BranchConflict, "The branch changed since it was read; refresh before renaming.",
                    new Dictionary<string, object?>
                    {
                        ["active_branch_id"] = project.ActiveBranchId,
                        ["branch_revision"] = project.BranchRevision,
                        ["latest_version"] = branch.Version
                    });
            branch.Rename(title);
            // Title only: no revision change and no new session generation (§6).
            EmitBranchUpdated(context, branch);
            return Task.FromResult(ConversationBranches.View(context.Session, project, branch));
        }, cancellationToken: cancellationToken);

    public Task<CommandResult<ConversationBranchView>> UpdateConversationBranchSettingsAsync(Guid projectId, Guid branchId,
        UpdateConversationBranchSettingsCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.branches.update_settings", projectId, options, new { branch_id = branchId, command }, context =>
        {
            context.RequireAdmin();
            var project = LoadBranchProject(context, projectId);
            if (project.IsDirect && command.NotifyUnmentionedMembers is not null)
                throw Fail.InvalidTransition("A direct conversation has no group message settings.");
            var branch = context.Session.Query<ConversationBranch>()
                .SingleOrDefault(item => item.BranchId == branchId && item.ProjectId == projectId && item.DeletedAt == null)
                ?? throw Fail.NotFound("Branch");
            if (command.ExpectedVersion != branch.Version)
                throw new BusinessException(BusinessErrorCodes.BranchConflict, "The branch changed since it was read; refresh before changing its settings.",
                    new Dictionary<string, object?> { ["active_branch_id"] = project.ActiveBranchId,
                        ["branch_revision"] = project.BranchRevision, ["latest_version"] = branch.Version });

            var workspaceChanged = command.WorkspacePath is { } path && ChangeBranchWorkspace(context, project, branch, path);
            var notificationChanged = command.NotifyUnmentionedMembers is { } notify && branch.SetNotifyUnmentionedMembers(notify);
            if (workspaceChanged || notificationChanged) EmitBranchUpdated(context, branch);
            if (notificationChanged && branch.BranchId == project.ActiveBranchId)
            {
                project.UpdateDetails(null, null, null, notifyUnmentionedMembers: branch.NotifyUnmentionedMembers);
                EmitProjectUpdated(context, project);
            }
            return Task.FromResult(ConversationBranches.View(context.Session, project, branch));
        }, cancellationToken: cancellationToken);

    private static bool ChangeBranchWorkspace(CommandContext context, Project project, ConversationBranch branch, string requestedPath)
    {
        if (project.IsTaskConversation)
            throw Fail.InvalidTransition("The delegation directory is fixed and cannot be changed.");
        var path = CommandValidation.OptionalText(requestedPath, "workspace_path", 500);
        path = string.IsNullOrWhiteSpace(path) ? null : path;
        if (string.Equals(path, branch.WorkspacePath, StringComparison.Ordinal)) return false;
        WorkspaceBindings.ValidateRequestedPath(path, "workspace_path");
        if (path is not null && !WorkspaceBindings.IsAbsolutePath(path))
            throw Fail.Validation("The workspace path must be absolute.", "workspace_path");
        if (branch.LastMessageAt is not null)
            throw new BusinessException(BusinessErrorCodes.FolderLocked, "已有聊天记录，文件夹已锁定");

        var openRoutes = AutomaticRoutes(context, project)
            .Select(member => (Member: member, Route: BranchSessions.Find(context.Session, member, project, branch.BranchId)))
            .Where(item => item.Route is not null && BranchSessions.IsOpen(item.Route))
            .ToList();
        foreach (var (member, route) in openRoutes)
        {
            if (route is BranchSession extra) RequireBranchCanRequest(context, member, extra, allowOffline: true);
            else WorkspaceBindings.RequireCanRequest(context, member, allowOffline: true);
        }
        branch.SetWorkspacePath(path);
        if (project.IsDirect && !project.ReceiversLocked && !project.IsTaskConversation && path is not null)
        {
            foreach (var member in AutomaticRoutes(context, project))
            {
                if (member.ParticipationConnectorId is not { } directConnectorId) continue;
                var connector = context.Session.Query<Connector>()
                    .SingleOrDefault(item => item.Id == directConnectorId && item.RevokedAt == null);
                var endpoint = connector is null ? null : ReceiverEndpointProfiles.Find(context.Session, directConnectorId);
                var compatible = connector is not null && (endpoint is null
                    ? WorkspaceBindings.IsAbsolutePath(path) &&
                      (connector.LocalWorkspaceRoot is null || WorkspaceBindings.MatchesEndpointRoots(path, connector, null))
                    : WorkspaceBindings.MatchesPathKind(path, endpoint.PathKind) &&
                      WorkspaceBindings.MatchesEndpointRoots(path, connector, endpoint));
                if (compatible)
                    MemberConnectorWorkspaces.Upsert(context.Session, member, directConnectorId, branch.BranchId, path, context.Now);
            }
        }
        foreach (var (member, route) in openRoutes)
        {
            if (member.ReceiverRoutingAutomatic &&
                ConversationReceivers.Resolve(context, project, member, branch).Connector?.Id != member.ParticipationConnectorId)
            {
                BranchSessions.Close(context, member, route!, branch.BranchId, RouteSessionCloseReasons.ConnectorChanged);
                continue;
            }
            var inheritedPath = WorkspaceBindings.DesiredPath(member, project);
            var branchOverride = WorkspaceBindings.BranchOverridePath(context.Session, member, project, branch.BranchId);
            if (route is BranchSession extra) RequestExtraBranchSession(context, member, extra, inheritedPath, BranchSessionModes.Fresh, branchWorkspace: branchOverride);
            else WorkspaceBindings.Request(context, member, inheritedPath, branchWorkspace: branchOverride, explicitBranchWorkspace: true);
        }
        return true;
    }

    internal static void EmitBranchUpdated(CommandContext context, ConversationBranch branch) =>
        context.Emit("conversation.branch_updated", branch.BranchId, branch.Version, new
        {
            branch_id = branch.BranchId,
            version = branch.Version,
            notify_unmentioned_members = branch.NotifyUnmentionedMembers,
            history_cleared_after_seq = branch.HistoryClearedAfterSeq
        });

    public Task<CommandResult<ConversationBranchView>> ClearConversationBranchHistoryAsync(Guid projectId, Guid branchId,
        CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.branches.clear_history", projectId, options, new { branch_id = branchId }, context =>
        {
            context.RequireAdmin();
            var project = LoadBranchProject(context, projectId);
            var branch = context.Session.Query<ConversationBranch>()
                .SingleOrDefault(item => item.ProjectId == projectId && item.BranchId == branchId && item.DeletedAt == null)
                ?? throw Fail.NotFound("Branch");
            var cutoff = context.Session.Query<EventRecord>().Where(item => item.ProjectId == projectId)
                .Select(item => (long?)item.Seq).Max() ?? 0;
            branch.ClearHistory(cutoff);
            EmitBranchUpdated(context, branch);
            return Task.FromResult(ConversationBranches.View(context.Session, project, branch));
        }, cancellationToken: cancellationToken);

    public Task<CommandResult<ConversationBranchesView>> ReopenConversationBranchSessionsAsync(Guid projectId, Guid branchId,
        CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.branches.reopen_sessions", projectId, options, new { branch_id = branchId }, async context =>
        {
            context.RequireAdmin();
            var project = LoadBranchProject(context, projectId);
            var branch = context.Session.Query<ConversationBranch>().SingleOrDefault(item => item.ProjectId == projectId &&
                item.BranchId == branchId && item.DeletedAt == null) ?? throw Fail.NotFound("Branch");
            bool CanReopen(ProjectMember member)
            {
                if (branch.SideQuestionRecipientAgentId is { } recipient && member.AgentId != recipient) return false;
                if (member.ScopeBranchId is { } scope)
                    return scope == branchId || (BranchScope.Includes(branch, scope, member.AgentId) &&
                        BranchSessions.Supports(context.Session, member) && !context.Session.Query<Agent>()
                            .Any(agent => agent.Id == member.AgentId && agent.Archived));
                return member.ReceiverRoutingAutomatic || branchId == BranchSessions.BaseBranch(member, project) ||
                    branchId == project.ActiveBranchId || BranchSessions.Supports(context.Session, member);
            }

            var deliveryTargets = context.Session.Query<ProjectMember>()
                .Where(member => member.ProjectId == projectId &&
                    (member.ReceiverRoutingAutomatic || member.ParticipationConnectorId != null))
                .ToList()
                .Where(CanReopen)
                .Select(member => member.AgentId)
                .ToArray();
            ConversationReceivers.PrepareDelivery(context, project, branch, deliveryTargets);
            await context.Session.SaveChangesAsync(cancellationToken);
            var routes = AutomaticRoutes(context, project).Where(CanReopen).ToList();
            foreach (var member in routes)
            {
                var selected = BranchSessions.Supports(context.Session, member)
                    ? BranchSessions.Find(context.Session, member, project, branchId) : member;
                if (selected is BranchSession row) RequireBranchCanRequest(context, member, row);
                else if (selected is ProjectMember)
                    WorkspaceBindings.RequireCanRequest(context, member, allowOffline: true);
            }
            var cutoff = context.Session.Query<EventRecord>().Where(item => item.ProjectId == projectId)
                .Select(item => (long?)item.Seq).Max() ?? 0;
            foreach (var member in routes)
            {
                var supports = BranchSessions.Supports(context.Session, member);
                if (!supports && branchId != project.ActiveBranchId && branchId != BranchSessions.BaseBranch(member, project)) continue;
                IRouteSession route;
                if (branchId == BranchSessions.BaseBranch(member, project) || !supports)
                    route = member;
                else
                {
                    var row = context.Session.Query<BranchSession>().SingleOrDefault(item => item.ProjectId == projectId &&
                        item.MembershipId == member.MembershipId && item.BranchId == branchId);
                    if (row is null)
                    {
                        row = BranchSession.Create(projectId, member.AgentId, member.MembershipId, branchId,
                            member.ParticipationConnectorId!.Value, context.Now);
                        context.Session.Add(row);
                    }
                    else row.Reconnect(member.ParticipationConnectorId!.Value);
                    route = row;
                }
                var baseWorkspace = WorkspaceBindings.DesiredPath(member, project);
                var branchOverride = WorkspaceBindings.BranchOverridePath(context.Session, member, project, branchId);
                route.RequestSession(Guid.NewGuid(), baseWorkspace, cutoff,
                    branchId, BranchSessionModes.Fresh, BranchPermissionPolicies.SelectedMode(context.Session, branchId, member.MembershipId),
                    branchWorkspace: branchOverride);
                route.TouchSession(context.Now);
                ReceiverWorkRules.Clear(context.Session, projectId, member.MembershipId, branchId);
                SessionTasks.Interrupt(context.Session, projectId, member.MembershipId, branchId, context.Now);
                if (route is BranchSession) BranchSessions.EmitRequested(context, member, route, branchId);
                else
                {
                    context.Session.Query<ReceiverReport>().SingleOrDefault(item => item.ProjectId == projectId &&
                        item.MembershipId == member.MembershipId)?.ClearRuntime();
                    WorkspaceBindings.EmitRequested(context, member);
                }
            }
            await context.Session.SaveChangesAsync(cancellationToken);
            return ConversationBranches.ListView(context.Session, project, context.Now);
        }, cancellationToken: cancellationToken);

    public Task<CommandResult<ConversationBranchesView>> DeleteConversationBranchAsync(Guid projectId, Guid branchId,
        DeleteConversationBranchCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.branches.delete", projectId, options, new { branch_id = branchId, command }, async context =>
        {
            context.RequireAdmin();
            var project = LoadBranchProject(context, projectId);
            RequireBranchRevision(project, command.ExpectedBranchRevision, command.ExpectedActiveBranchId);
            var branch = context.Session.Query<ConversationBranch>()
                .SingleOrDefault(item => item.ProjectId == projectId && item.BranchId == branchId && item.DeletedAt == null)
                ?? throw Fail.NotFound("Branch");
            if (command.ExpectedVersion != branch.Version)
                throw new BusinessException(BusinessErrorCodes.BranchConflict, "The branch changed since it was read; refresh before deleting.",
                    new Dictionary<string, object?> { ["active_branch_id"] = project.ActiveBranchId,
                        ["branch_revision"] = project.BranchRevision, ["latest_version"] = branch.Version });
            var deletingActive = branch.BranchId == project.ActiveBranchId;
            var replacement = deletingActive
                ? context.Session.Query<ConversationBranch>()
                    .Where(item => item.ProjectId == projectId && item.BranchId != branchId && item.DeletedAt == null &&
                        item.SideQuestionSourceBranchId == null && item.SideQuestionSourceMessageId == null)
                    .ToList().OrderByDescending(item => item.LastActiveAt).ThenByDescending(item => item.Ordinal).FirstOrDefault()
                : null;
            if (deletingActive) RequireRoutesCanFollow(context, project, replacement);
            branch.Delete(context.Now);
            foreach (var clone in context.Session.Query<FriendCloneState>()
                         .Where(item => item.ProjectId == projectId && item.BranchId == branchId &&
                             item.StartDetail != "scope_ended").ToList())
                FriendCloneCreator.Retire(context, clone);
            // A capable receiver's base may stay in this formerly-primary
            // branch. Deleting its timeline must suspend both base and extra
            // sessions in the same transaction, before the intent disappears.
            foreach (var member in AutomaticRoutes(context, project))
            {
                if (BranchSessions.BaseBranch(member, project) == branchId)
                    BranchSessions.Close(context, member, member, branchId, RouteSessionCloseReasons.BranchDeleted);
                if (member.ScopeBranchId == branchId)
                {
                    BranchSessions.CloseRows(context, member, RouteSessionCloseReasons.BranchDeleted);
                    continue;
                }
                foreach (var row in BranchSessions.OpenRows(context.Session, member).Where(row => row.BranchId == branchId))
                    BranchSessions.Close(context, member, row, branchId, RouteSessionCloseReasons.BranchDeleted);
            }
            if (!deletingActive) project.AdvanceBranchRevision();
            else if (replacement is null) project.ClearActiveBranch();
            context.Emit("conversation.branch_deleted", branch.BranchId, branch.Version,
                new { branch_id = branch.BranchId, branch_revision = project.BranchRevision + (replacement is null ? 0 : 1),
                    active_branch_id = replacement?.BranchId ?? project.ActiveBranchId });
            if (replacement is not null)
            {
                replacement.Activate(context.Now);
                return await ActivateBranchAsync(context, project, replacement, created: false, cancellationToken);
            }
            if (deletingActive) EmitProjectUpdated(context, project);
            await context.Session.SaveChangesAsync(cancellationToken);
            return ConversationBranches.ListView(context.Session, project, context.Now);
        }, cancellationToken: cancellationToken);

    private static Project LoadBranchProject(CommandContext context, Guid projectId) =>
        context.Session.Query<Project>().SingleOrDefault(item => item.Id == projectId && item.ArchivedAt == null)
        ?? throw Fail.NotFound("Project");

    private static void RequireBranchRevision(Project project, long expectedRevision, Guid expectedActiveBranchId)
    {
        if (expectedRevision != project.BranchRevision || expectedActiveBranchId != project.ActiveBranchId)
            throw ConversationBranches.Conflict(project);
    }

    private static List<ProjectMember> AutomaticRoutes(CommandContext context, Project project) =>
        context.Session.Query<ProjectMember>()
            .Where(member => member.ProjectId == project.Id && member.ParticipationConnectorId != null)
            .ToList().OrderBy(member => member.AgentId).ToList();

    /// <summary>§5.2: all-or-nothing; any route that cannot follow rejects the whole change before anything is written.</summary>
    private static void RequireRoutesCanFollow(CommandContext context, Project project, ConversationBranch? targetBranch = null)
    {
        var routes = AutomaticRoutes(context, project).Where(route => route.ScopeBranchId is null).ToList();
        var agentIds = routes.Select(route => route.AgentId).ToArray();
        var archived = context.Session.Query<Agent>().Where(agent => agentIds.Contains(agent.Id) && agent.Archived)
            .Select(agent => agent.Id).ToHashSet();
        foreach (var route in routes.Where(route => !route.ReceiverRoutingAutomatic && !archived.Contains(route.AgentId) && !BranchSessions.Supports(context.Session, route)))
        {
            ConversationBranches.RequireCanSwitch(context, route);
            if (targetBranch is not null)
                MemberConnectorWorkspaces.RequireBranchDeliveryReady(context.Session, project, route, targetBranch);
        }
    }

    private static async Task<ConversationBranchesView> ActivateBranchAsync(CommandContext context, Project project,
        ConversationBranch branch, bool created, CancellationToken cancellationToken)
    {
        var firstProjectBranch = project.BranchRevision == 0;
        ActivateBranch(context, project, branch, created);
        if (firstProjectBranch) InitializeFirstBranchModelDefaults(context, project, null);
        await context.Session.SaveChangesAsync(cancellationToken);
        return ConversationBranches.ListView(context.Session, project, context.Now);
    }

    internal static void InitializeFirstBranchModelDefaults(CommandContext context, Project project,
        IReadOnlyList<RequestRouteModelOverrideCommand>? choices)
    {
        var chosenMembers = choices?.OfType<RequestRouteModelOverrideCommand>().Select(choice => choice.MembershipId).ToHashSet();
        foreach (var member in AutomaticRoutes(context, project))
            if (member.ScopeBranchId is null && chosenMembers?.Contains(member.MembershipId) != true)
                NewConversationModelDefaults.Initialize(context.Session, project, member);
    }

    /// <summary>§5.3: one branch-bound generation per automatic route, then one branch_changed event for the desktop.</summary>
    internal static void ActivateBranch(CommandContext context, Project project, ConversationBranch branch, bool created)
    {
        var previous = project.ActiveBranchId;
        // A new group's generation-zero bindings follow its first branch, just like an eagerly created group.
        List<ProjectMember> routes = project.BranchRevision == 0 ? []
            : AutomaticRoutes(context, project).Where(route => route.ScopeBranchId is null).ToList();
        // Pin even generation-zero base sessions before moving the primary;
        // otherwise null session_branch_id would start following the new primary.
        var independent = routes.Where(route => BranchSessions.Supports(context.Session, route)).ToHashSet();
        if (previous != Guid.Empty)
            foreach (var route in routes.Where(route => route.ReceiverRoutingAutomatic || independent.Contains(route))) route.PinSessionBranch(previous);
        project.ActivateBranch(branch);
        var mode = created ? BranchSessionModes.Fresh : BranchSessionModes.Resume;
        var cutoff = context.Session.Query<EventRecord>().Where(item => item.ProjectId == project.Id)
            .Select(item => (long?)item.Seq).Max() ?? 0;
        foreach (var route in routes.Where(route => !route.ReceiverRoutingAutomatic && !independent.Contains(route)))
        {
            // An offline route's unanswered request is superseded; the receiver only applies the newest generation.
            var basePath = WorkspaceBindings.DesiredPath(route, project);
            var branchOverride = WorkspaceBindings.BranchOverridePath(context.Session, route, project, branch.BranchId);
            route.RequestSession(Guid.NewGuid(), basePath, cutoff, branch.BranchId, mode,
                BranchPermissionPolicies.SelectedMode(context.Session, branch.BranchId, route.MembershipId), branchWorkspace: branchOverride);
            context.Session.Query<ReceiverReport>()
                .SingleOrDefault(item => item.ProjectId == project.Id && item.MembershipId == route.MembershipId)
                ?.ClearRuntime();
            // Work panel rows stay: they are keyed by branch and show as "last" until the new session reports (§8).
            WorkspaceBindings.EmitRequested(context, route);
        }
        context.Emit("conversation.branch_changed", branch.BranchId, null, new
        {
            active_branch_id = branch.BranchId,
            previous_branch_id = previous,
            branch_revision = project.BranchRevision,
            created
        });
        EmitProjectUpdated(context, project);
    }
}
