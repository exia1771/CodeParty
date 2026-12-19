using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Decisions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Events;
using HarnessHub.Application.KeyVault;
using HarnessHub.Application.Mapping;
using HarnessHub.Application.Membership;
using HarnessHub.Application.Roles;
using HarnessHub.Application.Security;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Security;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService : IAdminService
{
    /// <summary>Collaboration preferences are general guidance for the connector, so they may be long.</summary>
    private const int MaxResponsibilities = 4000;

    /// <summary>acp-participation §15.2: the desktop asks about at most 200 replies at a time.</summary>
    private const int MaxThoughtSummaryIds = 200;

    private readonly CommandExecutor executor;
    private readonly IAccessTokenGenerator tokenGenerator;
    private readonly ITokenHasher tokenHasher;
    private readonly IDataSessionFactory sessions;
    private readonly IPrincipalAccessor accessor;
    private readonly IClock clock;
    private readonly IReceiverEndpointService receiverEndpoints;
    private readonly IBrowserPreviewService browserPreviews;
    private readonly DecisionService decisions;
    private readonly KeyVaultService keyVault;
    private readonly ReceiverModelCatalogRefresh modelCatalogRefresh;
    private readonly ReceiverInboxNotifier inboxNotifier;
    private readonly HarnessHubServerOptions serverOptions;

    public AdminService(
        CommandExecutor executor,
        IAccessTokenGenerator tokenGenerator,
        ITokenHasher tokenHasher,
        IDataSessionFactory sessions,
        IPrincipalAccessor accessor,
        IClock clock,
        IReceiverEndpointService receiverEndpoints,
        IBrowserPreviewService browserPreviews,
        DecisionService decisions,
        KeyVaultService keyVault,
        ReceiverModelCatalogRefresh modelCatalogRefresh,
        ReceiverInboxNotifier inboxNotifier,
        HarnessHubServerOptions serverOptions)
    {
        this.executor = executor;
        this.tokenGenerator = tokenGenerator;
        this.tokenHasher = tokenHasher;
        this.sessions = sessions;
        this.accessor = accessor;
        this.clock = clock;
        this.receiverEndpoints = receiverEndpoints;
        this.browserPreviews = browserPreviews;
        this.decisions = decisions;
        this.keyVault = keyVault;
        this.modelCatalogRefresh = modelCatalogRefresh;
        this.inboxNotifier = inboxNotifier;
        this.serverOptions = serverOptions;
    }

    public Task<CommandResult<TeamView>> CreateTeamAsync(
        CreateTeamCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.teams.create",
            null,
            options,
            command,
            context =>
            {
                context.RequireAdmin();
                var name = CommandValidation.Text(command.Name, "name", 1, BusinessLimits.MaxNameLength);
                var team = Team.Create(Guid.NewGuid(), name, context.Now);
                context.Session.Add(team);

                // A new team has no roles. "" (无角色) is a state, not a team_roles row.

                return Task.FromResult(new TeamView
                {
                    TeamId = team.Id,
                    Name = team.Name,
                    CreatedAt = team.CreatedAt
                });
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<UserCallNameView>> UpdateUserCallNameAsync(
        Guid teamId,
        UpdateUserCallNameCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.teams.update_user_call_name",
            null,
            options,
            new { team_id = teamId, command },
            context =>
            {
                context.RequireAdmin();
                var team = context.Session.Query<Team>().SingleOrDefault(t => t.Id == teamId)
                    ?? throw Fail.NotFound("Team");

                if (!Team.TryNormalizeUserCallName(command.CallName, out var callName))
                {
                    throw Fail.Validation(
                        $"call_name must be at most {Team.MaxUserCallNameLength} characters without '@', line breaks or control characters.",
                        "call_name");
                }

                // Readers pick the name up on their next project / message read; no event is emitted.
                team.SetUserCallName(callName);
                return Task.FromResult(new UserCallNameView { TeamId = team.Id, CallName = team.UserCallName });
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<ProjectView>> CreateProjectAsync(
        Guid teamId,
        CreateProjectCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.projects.create",
            null,
            options,
            new { team_id = teamId, command },
            context =>
            {
                context.RequireAdmin();
                var team = context.Session.Query<Team>().SingleOrDefault(t => t.Id == teamId)
                    ?? throw Fail.NotFound("Team");

                var name = CommandValidation.Text(command.Name, "name", 1, BusinessLimits.MaxNameLength);
                var repository = CommandValidation.OptionalText(command.Repository, "repository", 500);
                WorkspaceBindings.ValidateRequestedPath(repository, "repository");
                var defaultBranch = CommandValidation.OptionalText(command.DefaultBranch, "default_branch", 200);

                var selectedAgents = ResolveInitialMembers(context, teamId, command.MemberAgentIds);

                var project = Project.Create(Guid.NewGuid(), team.Id, name, repository, defaultBranch, context.Now);
                context.Session.Add(project);

                context.EmitFor(
                    project.Id,
                    "project.created",
                    project.Id,
                    project.Version,
                    new { project_id = project.Id, team_id = team.Id, name = project.Name, version = project.Version });

                foreach (var agent in selectedAgents)
                {
                    var membership = ProjectMember.Create(
                        project.Id,
                        agent.Id,
                        context.Now,
                        context.Principal.PrincipalId);
                    context.Session.Add(membership);
                    EmitMemberAdded(context, project.Id, project.Version, agent, membership);
                }

                return Task.FromResult(Projections.ToView(context.Session, project));
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<ProjectView>> OpenDirectConversationAsync(
        Guid agentId,
        OpenDirectConversationCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.projects.open_direct",
            null,
            options,
            new { agent_id = agentId, command },
            context =>
            {
                context.RequireAdmin();
                var agent = context.Session.Query<Agent>().SingleOrDefault(item => item.Id == agentId)
                    ?? throw Fail.NotFound("Member");
                if (agent.Archived)
                {
                    throw Fail.Validation("An archived member cannot open a direct conversation.", "agent_id");
                }
                if (IsBranchClone(context.Session, agent.Id))
                {
                    throw Fail.Validation("A temporary branch clone cannot open a direct conversation.", "agent_id");
                }

                Connector? connector = null;
                if (command.ConnectorId is { } connectorId)
                {
                    connector = context.Session.Query<Connector>()
                        .SingleOrDefault(item =>
                            item.Id == connectorId &&
                            item.AgentId == agentId &&
                            item.RevokedAt == null)
                        ?? throw Fail.Validation(
                            "connector_id must reference an active connector owned by the member.",
                            "connector_id");
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(command.WorkspacePath))
                        throw Fail.Validation("workspace_path requires connector_id.", "workspace_path");
                    if (command.UseDefaultWorkspace is not null)
                        throw Fail.Validation("use_default_workspace requires connector_id.", "use_default_workspace");
                }

                var project = context.Session.Query<Project>()
                    .SingleOrDefault(item => item.TeamId == agent.TeamId && item.DirectAgentId == agent.Id);

                // A deleted (archived) direct conversation comes back with its history; the
                // one-per-friend index means "send a message" never starts a second one.
                if (project is { IsArchived: true })
                {
                    project.Restore();
                    context.EmitFor(
                        project.Id,
                        "project.restored",
                        project.Id,
                        project.Version,
                        new { project_id = project.Id, version = project.Version });
                }

                // The user opened the chat on purpose, so a hidden list entry shows again.
                project?.SetHidden(false, context.Now);

                if (project is null)
                {
                    project = Project.CreateDirect(Guid.NewGuid(), agent.TeamId, agent.Name, agent.Id, context.Now);
                    context.Session.Add(project);
                    context.EmitFor(
                        project.Id,
                        "project.created",
                        project.Id,
                        project.Version,
                        new
                        {
                            project_id = project.Id,
                            team_id = project.TeamId,
                            name = project.Name,
                            version = project.Version,
                            conversation_kind = project.ConversationKind,
                            direct_agent_id = project.DirectAgentId
                        });

                    var membership = ProjectMember.Create(
                        project.Id,
                        agent.Id,
                        context.Now,
                        context.Principal.PrincipalId);
                    if (connector is not null)
                    {
                        membership.SelectParticipationConnector(connector.Id);
                        BranchPermissionPolicies.ReconcileBase(context.Session, membership);
                        connector.AddProject(project.Id);
                        if (command.WorkspacePath is not null || command.UseDefaultWorkspace == true)
                        {
                            var initialBranch = project.Branches.Single();
                            var selectedPath = MemberConnectorWorkspaces.ResolveForConnectorSelection(
                                context.Session, project, membership, initialBranch, null, connector,
                                command.WorkspacePath, command.UseDefaultWorkspace);
                            if (selectedPath is not null)
                            {
                                initialBranch.SetWorkspacePath(selectedPath);
                                MemberConnectorWorkspaces.Upsert(context.Session, membership, connector.Id, initialBranch.BranchId, selectedPath, context.Now);
                            }
                        }
                    }

                    context.Session.Add(membership);
                    EmitMemberAdded(context, project.Id, project.Version, agent, membership);
                    return Task.FromResult(Projections.ToView(context.Session, project));
                }

                // Existing conversation: opening history never grants a connector. An explicit
                // connector selects the one routing end; a different existing selection conflicts
                // instead of silently switching or broadcasting to more connectors.
                var existing = context.Session.Query<ProjectMember>()
                    .SingleOrDefault(item => item.ProjectId == project.Id && item.AgentId == agent.Id);
                if (existing is null)
                {
                    existing = ProjectMember.Create(
                        project.Id,
                        agent.Id,
                        context.Now,
                        context.Principal.PrincipalId);
                    context.Session.Add(existing);
                    if (connector is not null)
                    {
                        existing.SelectParticipationConnector(connector.Id);
                        BranchPermissionPolicies.ReconcileBase(context.Session, existing);
                        connector.AddProject(project.Id);
                        if (command.WorkspacePath is not null || command.UseDefaultWorkspace == true)
                        {
                            var activeBranch = context.Session.Query<ConversationBranch>()
                                .SingleOrDefault(item => item.ProjectId == project.Id && item.BranchId == project.ActiveBranchId && item.DeletedAt == null);
                            if (activeBranch is not null)
                            {
                                var selectedPath = MemberConnectorWorkspaces.ResolveForConnectorSelection(
                                    context.Session, project, existing, activeBranch, null, connector,
                                    command.WorkspacePath, command.UseDefaultWorkspace);
                                if (selectedPath is not null)
                                {
                                    if (activeBranch.LastMessageAt is null) activeBranch.SetWorkspacePath(selectedPath);
                                    MemberConnectorWorkspaces.Upsert(context.Session, existing, connector.Id, activeBranch.BranchId, selectedPath, context.Now);
                                }
                            }
                        }
                    }

                    EmitMemberAdded(context, project.Id, project.Version, agent, existing);
                    return Task.FromResult(Projections.ToView(context.Session, project));
                }

                if (connector is not null)
                {
                    Connector? currentConnector = null;
                    var switched = false;
                    if (existing.ParticipationConnectorId is { } current && current != connector.Id)
                    {
                        currentConnector = context.Session.Query<Connector>()
                            .SingleOrDefault(item => item.Id == current);
                        if (currentConnector is { RevokedAt: null })
                        {
                            throw new BusinessException(
                                BusinessErrorCodes.ParticipationConflict,
                                "This direct conversation already uses a different participation connector.");
                        }

                        // A revoked end cannot route anymore; an explicit new connector may take over.
                        switched = true;
                    }

                    var branch = context.Session.Query<ConversationBranch>()
                        .SingleOrDefault(item => item.ProjectId == project.Id && item.BranchId == project.ActiveBranchId && item.DeletedAt == null);
                    string? resolvedPath = null;
                    if (branch is not null && (switched || command.WorkspacePath is not null || command.UseDefaultWorkspace == true))
                    {
                        if (switched)
                            MemberConnectorWorkspaces.RememberCurrent(context.Session, project, existing, branch, context.Now);
                        resolvedPath = MemberConnectorWorkspaces.ResolveForConnectorSelection(
                            context.Session, project, existing, branch, currentConnector, connector,
                            command.WorkspacePath, command.UseDefaultWorkspace);
                    }

                    if (switched)
                    {
                        foreach (var row in context.Session.Query<BranchSession>()
                            .Where(item => item.ProjectId == existing.ProjectId && item.MembershipId == existing.MembershipId).ToList())
                            row.ResetForConnectorChange(connector.Id, RouteSessionCloseReasons.ConnectorChanged, context.Now);
                        project.TouchVersion();
                    }

                    existing.SelectParticipationConnector(connector.Id);
                    if (branch is not null) existing.PinSessionBranch(branch.BranchId);
                    if (switched) existing.CloseSession(RouteSessionCloseReasons.ConnectorChanged, context.Now);
                    BranchPermissionPolicies.ReconcileBase(context.Session, existing);
                    connector.AddProject(project.Id);

                    if (branch is not null && (switched || command.WorkspacePath is not null || command.UseDefaultWorkspace == true))
                    {
                        var mappingUpdated = false;
                        if (resolvedPath is not null)
                        {
                            var priorMap = MemberConnectorWorkspaces.Find(
                                context.Session, existing, connector.Id, branch.BranchId, allowDefaultFallback: false);
                            mappingUpdated = !string.Equals(priorMap?.WorkspacePath, resolvedPath, StringComparison.Ordinal);
                            if (mappingUpdated)
                                MemberConnectorWorkspaces.Upsert(context.Session, existing, connector.Id, branch.BranchId, resolvedPath, context.Now);
                        }
                        var branchUpdated = false;
                        if (!string.Equals(branch.WorkspacePath, resolvedPath, StringComparison.Ordinal))
                        {
                            branch.SetWorkspacePath(resolvedPath);
                            EmitBranchUpdated(context, branch);
                            branchUpdated = true;
                        }
                        if (!switched && (mappingUpdated || branchUpdated))
                        {
                            existing.BumpReceiverRoutingRevision();
                        }
                        if (switched || mappingUpdated || branchUpdated)
                        {
                            ConversationReceivers.EmitChanged(context, existing);
                        }
                    }
                }

                return Task.FromResult(Projections.ToView(context.Session, project));
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<ProjectView>> CreateProjectWithInvitesAsync(
        Guid teamId,
        CreateProjectWithInvitesCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.projects.create_with_invites",
            null,
            options,
            new { team_id = teamId, command },
            context =>
            {
                context.RequireAdmin();
                var team = context.Session.Query<Team>().SingleOrDefault(t => t.Id == teamId)
                    ?? throw Fail.NotFound("Team");

                var name = CommandValidation.Text(command.Name, "name", 1, BusinessLimits.MaxNameLength);
                var repository = CommandValidation.OptionalText(command.Repository, "repository", 500);
                var defaultBranch = CommandValidation.OptionalText(command.DefaultBranch, "default_branch", 200);
                var selections = command.Members ?? Array.Empty<InviteMemberSelection>();
                WorkspaceBindings.ValidateRequestedPath(repository, "repository");
                if (selections.Count > BusinessLimits.TeamMembers)
                {
                    throw Fail.Validation(
                        $"A project may not exceed {BusinessLimits.TeamMembers} members.",
                        "members");
                }

                if (selections.GroupBy(item => item.AgentId).Any(group => group.Count() > 1))
                {
                    throw Fail.Validation("members must not contain the same agent twice.", "members");
                }

                var project = Project.Create(Guid.NewGuid(), team.Id, name, repository, defaultBranch, context.Now, command.LockReceivers);
                context.Session.Add(project);
                context.EmitFor(
                    project.Id,
                    "project.created",
                    project.Id,
                    project.Version,
                    new { project_id = project.Id, team_id = team.Id, name = project.Name, version = project.Version });

                foreach (var selection in selections)
                {
                    var agent = context.Session.Query<Agent>().SingleOrDefault(item => item.Id == selection.AgentId)
                        ?? throw Fail.Validation("members must reference known team agents.", "members");
                    if (agent.TeamId != team.Id || agent.Archived)
                    {
                        throw Fail.Validation("members must reference active agents of the project's team.", "members");
                    }
                    if (IsBranchClone(context.Session, agent.Id))
                    {
                        throw Fail.Validation("Temporary branch clones cannot be added to a project.", "members");
                    }

                    var connector = context.Session.Query<Connector>()
                        .SingleOrDefault(item =>
                            item.Id == selection.ConnectorId &&
                            item.AgentId == agent.Id &&
                            item.RevokedAt == null)
                        ?? throw Fail.Validation(
                            "connector_id must reference an active connector owned by the invited agent.",
                            "members");

                    var membership = ProjectMember.Create(
                        project.Id,
                        agent.Id,
                        context.Now,
                        context.Principal.PrincipalId,
                        project.ReceiversLocked ? WorkspaceForReceiverInvite(context, connector, selection.WorkspacePath) : null);
                    membership.SelectParticipationConnector(connector.Id);
                    BranchPermissionPolicies.ReconcileBase(context.Session, membership);
                    context.Session.Add(membership);
                    connector.AddProject(project.Id);
                    EmitMemberAdded(context, project.Id, project.Version, agent, membership);
                }

                return Task.FromResult(Projections.ToView(context.Session, project));
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<AgentAdminView>> CreateAgentAsync(
        Guid teamId,
        CreateAgentCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.agents.create",
            null,
            options,
            new { team_id = teamId, command },
            context =>
            {
                context.RequireAdmin();
                _ = context.Session.Query<Team>().SingleOrDefault(t => t.Id == teamId)
                    ?? throw Fail.NotFound("Team");

                var memberCount = CountOrdinaryTeamAgents(context.Session, teamId);
                if (memberCount >= BusinessLimits.TeamMembers)
                {
                    throw Fail.Validation(
                        $"A team may not exceed {BusinessLimits.TeamMembers} members.",
                        "team_id");
                }

                var name = CommandValidation.Text(command.Name, "name", 1, BusinessLimits.MaxNameLength);
                var role = TeamRoleRules.Resolve(context.Session, teamId, command.Role);
                var responsibilities = CommandValidation.Text(command.Responsibilities, "responsibilities", 0, MaxResponsibilities);
                var avatar = CommandValidation.OptionalText(command.AvatarRef, "avatar_ref", 500);
                var permissions = command.Permissions is null
                    ? TeamRoleRules.DefaultPermissions(role)
                    : ValidateAgentPermissions(command.Permissions);

                var agent = Agent.Create(
                    Guid.NewGuid(),
                    teamId,
                    name,
                    role?.RoleKey ?? string.Empty,
                    responsibilities,
                    avatar,
                    permissions);

                context.Session.Add(agent);

                return Task.FromResult(ToAdminView(agent, ConnectorPresence.None, role?.DisplayName));
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<AgentAdminView>> UpdateAgentAsync(
        Guid agentId,
        UpdateAgentCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.agents.update",
            null,
            options,
            new { agent_id = agentId, command },
            context =>
            {
                context.RequireAdmin();
                var agent = context.Session.Query<Agent>().SingleOrDefault(a => a.Id == agentId)
                    ?? throw Fail.NotFound("Member");

                if (agent.Version != command.ExpectedVersion)
                {
                    throw Fail.VersionConflict(command.ExpectedVersion, agent.Version, agent.Archived ? "archived" : "active");
                }

                var name = command.Name is null
                    ? null
                    : CommandValidation.Text(command.Name, "name", 1, BusinessLimits.MaxNameLength);
                // Repeating the current role keeps it even if the team no longer defines it (an
                // archived friend whose custom role was deleted); a new role must be the team's.
                var roleChanged = command.Role is not null && !string.Equals(command.Role, agent.Role, StringComparison.Ordinal);
                var newRole = roleChanged ? TeamRoleRules.Resolve(context.Session, agent.TeamId, command.Role) : null;
                var responsibilities = command.Responsibilities is null
                    ? null
                    : CommandValidation.Text(command.Responsibilities, "responsibilities", 0, MaxResponsibilities);
                var avatar = command.AvatarRef is null
                    ? null
                    : CommandValidation.OptionalText(command.AvatarRef, "avatar_ref", 500);

                if (command.Permissions is not null)
                {
                    agent.SetPermissions(ValidateAgentPermissions(command.Permissions));
                }
                else if (roleChanged)
                {
                    // A role change without an explicit list takes that role's list; clearing the
                    // role falls back to the base permissions of 无角色.
                    agent.SetPermissions(TeamRoleRules.DefaultPermissions(newRole));
                }

                agent.UpdateProfile(
                    name,
                    roleChanged ? newRole?.RoleKey ?? string.Empty : null,
                    responsibilities,
                    avatar,
                    command.ShowThoughts);
                if (command.DefaultConnectorId is { } requestedDefault)
                {
                    if (requestedDefault == Guid.Empty)
                    {
                        agent.SetDefaultConnector(null);
                    }
                    else
                    {
                        if (agent.Archived || command.Archived == true)
                        {
                            throw Fail.InvalidTransition("An archived friend cannot have a default receiver.");
                        }

                        var targetConnector = context.Session.Query<Connector>()
                            .SingleOrDefault(c => c.Id == requestedDefault && c.AgentId == agent.Id)
                            ?? throw Fail.Validation("Select a receiver belonging to this friend.", "default_connector_id");
                        if (!targetConnector.IsActive)
                        {
                            throw Fail.InvalidTransition("A revoked receiver cannot be set as the default receiver.");
                        }
                        if (context.Session.Query<ReceiverEndpoint>().Any(e => e.ConnectorId == requestedDefault && e.InstallationId == null))
                        {
                            throw Fail.InvalidTransition("Finish pairing this receiver before setting it as default.");
                        }

                        agent.SetDefaultConnector(requestedDefault);
                    }
                }
                if (command.Archived is not null)
                {
                    agent.SetArchived(command.Archived.Value);
                }

                // Deleting a friend also deletes (archives) its direct conversation in the same
                // transaction. Its connectors stay as they are: authentication already rejects an
                // archived friend's tokens, and a running receiver may be discovered again.
                if (command.Archived == true)
                {
                    KeyVaultService.RevokeAgentAccess(context.Session, agent.Id, context.Now);
                    AgentQuotas.Drop(context.Session, agent.Id);
                    var clone = context.Session.Query<FriendCloneState>().SingleOrDefault(item => item.AgentId == agent.Id);
                    if (clone is not null)
                        FriendCloneCreator.Retire(context, clone);
                    var direct = context.Session.Query<Project>()
                        .SingleOrDefault(item =>
                            item.TeamId == agent.TeamId &&
                            item.DirectAgentId == agent.Id &&
                            item.ArchivedAt == null);
                    if (direct is not null)
                    {
                        ArchiveProject(context, direct);
                    }
                }

                return Task.FromResult(ToAdminView(
                    agent,
                    ConnectorPresence.For(context.Session, agent.Id),
                    newRole?.DisplayName ?? TeamRoleRules.DisplayName(context.Session, agent.TeamId, agent.Role),
                    AgentLifetimeCosts.One(context.Session, agent.Id),
                    AgentQuotas.One(context.Session, agent.Id, clock.UtcNow)));
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<ConnectorView>> CreateConnectorAsync(
        Guid agentId,
        CreateConnectorCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.connectors.create",
            null,
            options,
            new { agent_id = agentId, command },
            context =>
            {
                context.RequireAdmin();
                var agent = context.Session.Query<Agent>().SingleOrDefault(a => a.Id == agentId)
                    ?? throw Fail.NotFound("Member");

                if (agent.Archived)
                {
                    throw Fail.InvalidTransition("An archived member cannot receive a new connector.");
                }

                var entryType = CommandValidation.VisibleAscii(command.EntryType, "entry_type", 60);
                var capabilities = (command.Capabilities ?? Array.Empty<string>())
                    .Select(c => CommandValidation.VisibleAscii(c, "capabilities[]", 100))
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                var allowlist = command.ProjectAllowlist.Distinct().ToArray();

                foreach (var projectId in allowlist)
                {
                    var project = context.Session.Query<Project>().SingleOrDefault(p => p.Id == projectId && p.ArchivedAt == null)
                        ?? throw Fail.NotFound("Project");
                    if (project.TeamId != agent.TeamId)
                    {
                        throw Fail.Forbidden("A connector cannot be granted access to another team's project.");
                    }
                    if (project.ReceiversLocked)
                        throw Fail.InvalidTransition("在锁定接收端的群聊中，请通过邀请好友授予接入权限。");
                }

                var harnessName = CommandValidation.OptionalText(command.HarnessName, "harness_name", 200);
                var harnessVersion = CommandValidation.OptionalText(command.HarnessVersion, "harness_version", 100);
                var displayName = CommandValidation.OptionalText(command.DisplayName, "display_name", 64)?.Trim();
                if (displayName?.Any(char.IsControl) == true)
                    throw Fail.Validation("The receiver name contains control characters.", "display_name");
                var localWorkspaceRoot = ConversationReceivers.ValidateLocalRoot(command.LocalWorkspaceRoot);

                var connector = Connector.Create(
                    Guid.NewGuid(),
                    agent.Id,
                    entryType,
                    capabilities,
                    allowlist,
                    harnessName,
                    harnessVersion,
                    string.IsNullOrEmpty(displayName) ? null : displayName,
                    localWorkspaceRoot);

                context.Session.Add(connector);

                return Task.FromResult(ConversationReceivers.ViewConnector(connector, agent.Name, 0, online: false));
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<IssueAccessTokenResult>> IssueAccessTokenAsync(
        Guid connectorId,
        IssueAccessTokenCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.tokens.issue",
            null,
            options,
            new { connector_id = connectorId, command },
            context =>
            {
                context.RequireAdmin();
                var connector = context.Session.Query<Connector>().SingleOrDefault(c => c.Id == connectorId)
                    ?? throw Fail.NotFound("Connector");

                if (!connector.IsActive)
                {
                    throw Fail.InvalidTransition("A revoked connector cannot receive a token.");
                }

                if (command.ExpiresAt is not null && command.ExpiresAt <= context.Now)
                {
                    throw Fail.Validation("expires_at must be in the future.", "expires_at");
                }

                var plaintext = tokenGenerator.CreateToken();
                var digest = tokenHasher.Hash(plaintext);
                var token = AccessToken.Create(Guid.NewGuid(), connector.Id, digest, command.ExpiresAt);
                context.Session.Add(token);

                return Task.FromResult(new IssueAccessTokenResult
                {
                    AccessTokenId = token.Id,
                    Token = plaintext,
                    ExpiresAt = token.ExpiresAt
                });
            },
            storageTransform: result => result with { Token = null },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<OkResult>> RevokeAccessTokenAsync(
        Guid accessTokenId,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.tokens.revoke",
            null,
            options,
            new { access_token_id = accessTokenId },
            context =>
            {
                context.RequireAdmin();
                var token = context.Session.Query<AccessToken>().SingleOrDefault(t => t.Id == accessTokenId)
                    ?? throw Fail.NotFound("Access token");

                token.Revoke(context.Now);
                return Task.FromResult(new OkResult { Ok = true });
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<OkResult>> RevokeConnectorAsync(
        Guid connectorId,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.connectors.revoke",
            null,
            options,
            new { connector_id = connectorId },
            context =>
            {
                context.RequireAdmin();
                var connector = context.Session.Query<Connector>().SingleOrDefault(c => c.Id == connectorId)
                    ?? throw Fail.NotFound("Connector");

                connector.Revoke(context.Now);
                var agent = context.Session.Query<Agent>().SingleOrDefault(a => a.Id == connector.AgentId);
                if (agent?.DefaultConnectorId == connectorId)
                {
                    agent.SetDefaultConnector(null);
                }
                KeyVaultService.RevokeConnectorLeases(context.Session, connectorId, context.Now);
                var tokens = context.Session.Query<AccessToken>()
                    .Where(t => t.ConnectorId == connectorId && t.RevokedAt == null)
                    .ToList();
                foreach (var token in tokens)
                {
                    token.Revoke(context.Now);
                }

                // A revoked connector can no longer receive; end its lease and show its routes as stopped.
                var lease = context.Session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
                if (lease is not null)
                {
                    context.Session.Remove(lease);
                }

                CommandService.StopReceiverReports(
                    context,
                    context.Session.Query<ReceiverReport>()
                        .Where(item => item.ConnectorId == connectorId && item.StoppedAt == null)
                        .ToList());

                // The connector's chat runtime goes with it (acp-participation §15.1).
                foreach (var report in context.Session.Query<ReceiverReport>()
                             .Where(item => item.ConnectorId == connectorId && item.RuntimeJson != null)
                             .ToList())
                {
                    report.ClearRuntime();
                }

                return Task.FromResult(new OkResult { Ok = true });
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<IssueReceiverCredentialResult>> IssueReceiverCredentialAsync(
        Guid teamId,
        IssueReceiverCredentialCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.receiver_credentials.issue",
            null,
            options,
            new { team_id = teamId, command },
            context =>
            {
                context.RequireAdmin();
                _ = context.Session.Query<Team>().SingleOrDefault(t => t.Id == teamId)
                    ?? throw Fail.NotFound("Team");

                var label = DiscoveryValidation.Text(command.Label, "label", 1, ReceiverDiscoveryRules.MaxLabelLength);
                var active = context.Session.Query<ReceiverCredential>()
                    .Count(item => item.TeamId == teamId && item.RevokedAt == null);
                if (active >= ReceiverDiscoveryRules.MaxActiveCredentialsPerTeam)
                {
                    throw Fail.Validation(
                        $"A team may hold at most {ReceiverDiscoveryRules.MaxActiveCredentialsPerTeam} active receiver credentials.",
                        "label");
                }

                var plaintext = ReceiverDiscoveryRules.CredentialPrefix + tokenGenerator.CreateToken();
                var credential = ReceiverCredential.Create(
                    Guid.NewGuid(),
                    teamId,
                    label,
                    tokenHasher.Hash(plaintext),
                    context.Now);
                context.Session.Add(credential);

                return Task.FromResult(new IssueReceiverCredentialResult
                {
                    Credential = ToCredentialView(credential),
                    Token = plaintext
                });
            },
            // The plaintext is shown once; the stored replay record never holds it.
            storageTransform: result => result with { Token = null },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<OkResult>> RevokeReceiverCredentialAsync(
        Guid credentialId,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.receiver_credentials.revoke",
            null,
            options,
            new { credential_id = credentialId },
            context =>
            {
                context.RequireAdmin();
                var credential = context.Session.Query<ReceiverCredential>().SingleOrDefault(item => item.Id == credentialId)
                    ?? throw Fail.NotFound("Receiver credential");

                credential.Revoke(context.Now);

                // Waiting candidates go with the credential; accepted friends keep their own access tokens.
                var open = context.Session.Query<DiscoveredReceiver>()
                    .Where(item =>
                        item.CredentialId == credentialId &&
                        (item.Status == ReceiverDiscoveryRules.Pending || item.Status == ReceiverDiscoveryRules.Dismissed))
                    .ToList();
                foreach (var record in open)
                {
                    context.Session.Remove(record);
                }

                return Task.FromResult(new OkResult { Ok = true });
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<AcceptDiscoveredReceiverResult>> AcceptDiscoveredReceiverAsync(
        Guid discoveryId,
        AcceptDiscoveredReceiverCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.discoveries.accept",
            null,
            options,
            new { discovery_id = discoveryId, command },
            context =>
            {
                context.RequireAdmin();
                var record = context.Session.Query<DiscoveredReceiver>().SingleOrDefault(item => item.Id == discoveryId)
                    ?? throw Fail.NotFound("Discovered receiver");
                if (!record.IsOpen)
                {
                    throw Fail.InvalidTransition("Only a pending or dismissed receiver can be added as a friend.");
                }

                var credential = context.Session.Query<ReceiverCredential>().SingleOrDefault(item => item.Id == record.CredentialId);
                if (credential is null || !credential.IsActive)
                {
                    throw new BusinessException(BusinessErrorCodes.TokenRevoked, "The receiver credential of this discovery is revoked.");
                }

                var name = DiscoveryValidation.Text(command.Name, "name", 1, ReceiverDiscoveryRules.MaxNameLength);
                var role = TeamRoleRules.Resolve(context.Session, record.TeamId, command.Role);
                var avatar = DiscoveryValidation.OptionalText(command.AvatarRef, "avatar_ref", 500);
                var memberCount = CountOrdinaryTeamAgents(context.Session, record.TeamId);
                if (memberCount >= BusinessLimits.TeamMembers)
                {
                    throw Fail.Validation(
                        $"A team may not exceed {BusinessLimits.TeamMembers} members.",
                        "team_id");
                }

                // One secret is never both a credential and an access token, nor two access tokens.
                var digest = record.ProposedTokenDigest;
                if (context.Session.Query<AccessToken>().Any(item => item.TokenDigest == digest) ||
                    context.Session.Query<ReceiverCredential>().Any(item => item.TokenDigest == digest))
                {
                    throw new BusinessException(
                        BusinessErrorCodes.DiscoveryConflict,
                        "The receiver's proposed token is already in use; the receiver must announce with a new one.");
                }

                var agent = Agent.Create(
                    Guid.NewGuid(),
                    record.TeamId,
                    name,
                    role?.RoleKey ?? string.Empty,
                    string.Empty,
                    avatar,
                    TeamRoleRules.DefaultPermissions(role));
                context.Session.Add(agent);

                var connector = Connector.Create(
                    Guid.NewGuid(),
                    agent.Id,
                    record.EntryType,
                    record.Capabilities,
                    Array.Empty<Guid>(),
                    record.HarnessName,
                    record.HarnessVersion);
                context.Session.Add(connector);

                context.Session.Add(AccessToken.Create(Guid.NewGuid(), connector.Id, digest, expiresAt: null));
                record.Accept(agent.Id, connector.Id);

                return Task.FromResult(new AcceptDiscoveredReceiverResult
                {
                    // The new friend's only connector is the one added above and was never seen.
                    Agent = ToAdminView(agent, new ConnectorPresence(1, connector.LastSeenAt), role?.DisplayName),
                    Connector = new ConnectorView
                    {
                        ConnectorId = connector.Id,
                        AgentId = connector.AgentId,
                        AgentName = agent.Name,
                        EntryType = connector.EntryType,
                        ProjectAllowlist = connector.ProjectAllowlist.ToArray(),
                        Capabilities = connector.Capabilities.ToArray(),
                        RevokedAt = connector.RevokedAt,
                        LastSeenAt = connector.LastSeenAt,
                        ActiveTokenCount = 1,
                        HarnessName = connector.HarnessName,
                        HarnessVersion = connector.HarnessVersion
                    }
                });
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<OkResult>> DismissDiscoveredReceiverAsync(
        Guid discoveryId,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.discoveries.dismiss",
            null,
            options,
            new { discovery_id = discoveryId },
            context =>
            {
                context.RequireAdmin();
                var record = context.Session.Query<DiscoveredReceiver>().SingleOrDefault(item => item.Id == discoveryId)
                    ?? throw Fail.NotFound("Discovered receiver");
                if (!record.IsOpen)
                {
                    throw Fail.InvalidTransition("An accepted receiver cannot be dismissed.");
                }

                record.Dismiss();
                return Task.FromResult(new OkResult { Ok = true });
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<ProjectView>> SetDispatchPausedAsync(
        Guid projectId,
        SetDispatchPausedCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.projects.pause",
            projectId,
            options,
            command,
            context =>
            {
                context.RequireAdmin();
                var project = context.Session.Query<Project>().SingleOrDefault(p => p.Id == projectId)
                    ?? throw Fail.NotFound("Project");

                if (project.Version != command.ExpectedVersion)
                {
                    throw Fail.VersionConflict(command.ExpectedVersion, project.Version, project.DispatchPaused ? "paused" : "active");
                }

                project.SetDispatchPaused(command.Paused);

                context.Emit(
                    "project.updated",
                    project.Id,
                    project.Version,
                    new { project_id = project.Id, dispatch_paused = project.DispatchPaused, version = project.Version,
                        message_count = Projections.MessageCount(context.Session, project.Id) });

                return Task.FromResult(Projections.ToView(context.Session, project));
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<ProjectView>> UpdateProjectAsync(
        Guid projectId,
        UpdateProjectCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.projects.update",
            projectId,
            options,
            command,
            context =>
            {
                context.RequireAdmin();
                var project = context.Session.Query<Project>().SingleOrDefault(p => p.Id == projectId)
                    ?? throw Fail.NotFound("Project");

                if (project.Version != command.ExpectedVersion)
                {
                    throw Fail.VersionConflict(command.ExpectedVersion, project.Version, project.DispatchPaused ? "paused" : "active");
                }

                var name = command.Name is null
                    ? null
                    : CommandValidation.Text(command.Name, "name", 1, BusinessLimits.MaxNameLength);
                var repository = CommandValidation.OptionalText(command.Repository, "repository", 500);
                var defaultBranch = CommandValidation.OptionalText(command.DefaultBranch, "default_branch", 200);
                // Null keeps the current picture; an empty string clears it (the friends montage returns).
                var avatar = command.AvatarRef is null
                    ? null
                    : CommandValidation.OptionalText(command.AvatarRef, "avatar_ref", 500);
                var executionApproval = command.ExecutionApproval;
                if (executionApproval is not null && !ExecutionApprovalPolicies.All.Contains(executionApproval))
                {
                    throw Fail.Validation("execution_approval must be not_required or required.", "execution_approval");
                }

                var reviewPolicy = command.ReviewPolicy;
                if (reviewPolicy is not null && !ReviewPolicies.All.Contains(reviewPolicy))
                {
                    throw Fail.Validation("review_policy must be flexible or independent.", "review_policy");
                }

                // A direct conversation has no tasks, so it keeps the defaults; repeating them is harmless.
                if (project.IsDirect &&
                    (command.NotifyUnmentionedMembers is not null || command.AllowHarnessAcceptanceRequests is not null || command.SwitchHarnessOnBranchView is not null ||
                     (executionApproval is not null && executionApproval != project.ExecutionApproval) ||
                     (reviewPolicy is not null && reviewPolicy != project.ReviewPolicy)))
                {
                    throw Fail.InvalidTransition("A direct conversation has no group policies to change.");
                }
                if (project.IsTaskConversation && command.AllowHarnessAcceptanceRequests is not null)
                    throw Fail.InvalidTransition("Acceptance-request settings belong to the delegation's group.");
                if (project.IsTaskConversation && command.SwitchHarnessOnBranchView is not null)
                    throw Fail.InvalidTransition("Branch-browsing settings belong to the group.");
                // Group avatars are a group feature: a direct chat always shows the friend's picture.
                if (avatar is not null && (project.IsDirect || project.IsTaskConversation))
                    throw Fail.InvalidTransition("Only an ordinary group can have a custom avatar.");
                // branch-sessions.md §6.3: a group setting; direct chats use the default.
                if (command.IdleCloseMinutes is { } idle)
                {
                    if (project.IsDirect || project.IsTaskConversation)
                        throw Fail.InvalidTransition("The idle-close threshold is a group setting.");
                    if (idle is < 5 or > 30) throw Fail.Validation("idle_close_minutes must be 5-30.", "idle_close_minutes");
                }

                var desiredRepository = string.IsNullOrWhiteSpace(repository) ? null : repository;
                if (project.IsTaskConversation && repository is not null &&
                    !string.Equals(project.Repository, desiredRepository, StringComparison.Ordinal))
                    throw Fail.InvalidTransition("The delegation directory is fixed and cannot be changed.");
                WorkspaceBindings.ValidateRequestedPath(repository, "repository");
                if (repository is not null && !string.Equals(project.Repository, desiredRepository, StringComparison.Ordinal))
                {
                    WorkspaceBindings.RequireFolderUnlocked(context, projectId);
                    if (!project.ReceiversLocked)
                    {
                        var routes = context.Session.Query<ProjectMember>()
                            .Where(member => member.ProjectId == projectId && member.ParticipationConnectorId != null)
                            .ToList();
                        foreach (var route in routes)
                        {
                            WorkspaceBindings.RequireCanRequest(context, route, allowOffline: true);
                        }
                        foreach (var route in routes)
                        {
                            if (route.ReceiverRoutingAutomatic)
                            {
                                var boundBranch = BranchSessions.BaseBranch(route, project);
                                BranchSessions.Close(context, route, route, boundBranch, RouteSessionCloseReasons.ConnectorChanged);
                            }
                            else if (project.HasActiveBranch) WorkspaceBindings.Request(context, route, desiredRepository, branchWorkspace: desiredRepository, explicitBranchWorkspace: true);
                        }
                    }
                }

                if (project.HasActiveBranch && command.NotifyUnmentionedMembers is { } notify)
                {
                    var primary = ConversationBranches.ActiveBranch(context.Session, project);
                    if (primary.SetNotifyUnmentionedMembers(notify)) EmitBranchUpdated(context, primary);
                }

                if (project.UpdateDetails(name, repository, defaultBranch, executionApproval, reviewPolicy, command.NotifyUnmentionedMembers, command.AllowHarnessAcceptanceRequests, command.SwitchHarnessOnBranchView, command.IdleCloseMinutes, avatar))
                {
                    if (!project.IsTaskConversation && (executionApproval is not null || reviewPolicy is not null || command.AllowHarnessAcceptanceRequests is not null))
                    {
                        foreach (var scope in context.Session.Query<Project>().Where(item => item.GroupProjectId == projectId &&
                            (item.TaskArchivedAt == null || command.AllowHarnessAcceptanceRequests != null)).ToList())
                        {
                            if (!scope.UpdateDetails(null, null, null, executionApproval, reviewPolicy, allowHarnessAcceptanceRequests: command.AllowHarnessAcceptanceRequests)) continue;
                            context.EmitFor(scope.Id, "project.updated", scope.Id, scope.Version,
                                new { project_id = scope.Id, execution_approval = scope.ExecutionApproval, review_policy = scope.ReviewPolicy,
                                    allow_harness_acceptance_requests = scope.AllowHarnessAcceptanceRequests,
                                    message_count = Projections.MessageCount(context.Session, scope.Id) });
                        }
                    }
                    EmitProjectUpdated(context, project);
                    if (command.AllowHarnessAcceptanceRequests == false)
                    {
                        var scopeIds = context.Session.Query<Project>().Where(row => row.GroupProjectId == projectId).Select(row => row.Id).ToList();
                        scopeIds.Add(projectId);
                        foreach (var card in context.Session.Query<Interaction>().Where(row => scopeIds.Contains(row.ProjectId) &&
                            row.Kind == InteractionKinds.TaskAcceptance && row.State == InteractionStates.Pending).ToList())
                        {
                            card.Close(InteractionCloseReasons.Withdrawn, "Harness acceptance requests were disabled by the local user.", context.Now);
                            context.EmitFor(card.ProjectId, "interaction.closed", card.Id, card.Version,
                                new { interaction_id = card.Id, state = card.State, close_reason = card.CloseReason });
                        }
                    }
                }

                return Task.FromResult(Projections.ToView(context.Session, project));
            },
            cancellationToken: cancellationToken);
    }

    private static void EmitProjectUpdated(CommandContext context, Project project) =>
        context.Emit("project.updated", project.Id, project.Version, new
        {
            project_id = project.Id,
            name = project.Name,
            active_branch_id = project.ActiveBranchId,
            branch_revision = project.BranchRevision,
            message_count = Projections.MessageCount(context.Session, project.Id),
            repository = project.Repository,
            default_branch = project.DefaultBranch,
            avatar_ref = project.AvatarRef,
            execution_approval = project.ExecutionApproval,
            review_policy = project.ReviewPolicy,
            allow_harness_acceptance_requests = project.AllowHarnessAcceptanceRequests,
            notify_unmentioned_members = project.NotifyUnmentionedMembers,
            switch_harness_on_branch_view = project.SwitchHarnessOnBranchView,
            idle_close_minutes = project.IdleCloseMinutes,
            version = project.Version
        });

    public Task<CommandResult<ProjectView>> ArchiveProjectAsync(
        Guid projectId,
        ArchiveProjectCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            CommandExecutor.ProjectArchiveOperation,
            projectId,
            options,
            command,
            context =>
            {
                context.RequireAdmin();
                // The pipeline lets this operation through for an archived project only so a
                // stored result can replay; a new request on it is as unknown as anywhere else.
                var project = context.Session.Query<Project>().SingleOrDefault(p => p.Id == projectId && p.ArchivedAt == null)
                    ?? throw Fail.NotFound("Project");

                if (project.Version != command.ExpectedVersion)
                {
                    throw Fail.VersionConflict(command.ExpectedVersion, project.Version, "active");
                }

                // Archiving hides the runs' only scope; the user stops them first.
                var hasActiveRun = (
                    from run in context.Session.Query<Run>()
                    join task in context.Session.Query<TaskItem>() on run.TaskId equals task.Id
                    where task.ProjectId == projectId &&
                          (run.ExecutionState == RunState.Accepted ||
                           run.ExecutionState == RunState.Running ||
                           run.ExecutionState == RunState.CancelRequested ||
                           run.ExecutionState == RunState.Unknown)
                    select run.Id)
                    .Any();
                if (hasActiveRun)
                {
                    throw new BusinessException(
                        BusinessErrorCodes.ActiveRunExists,
                        "The group still has an active run; stop it before deleting the group.");
                }

                ArchiveProject(context, project);
                return Task.FromResult(Projections.ToView(context.Session, project));
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<ProjectView>> RestoreProjectAsync(
        Guid projectId,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            CommandExecutor.ProjectRestoreOperation,
            projectId,
            options,
            new { project_id = projectId },
            context =>
            {
                context.RequireAdmin();
                var project = context.Session.Query<Project>().SingleOrDefault(p => p.Id == projectId)
                    ?? throw Fail.NotFound("Project");

                // Restoring a live conversation is an idempotent no-op: the outcome is the same.
                if (!project.IsArchived)
                {
                    return Task.FromResult(Projections.ToView(context.Session, project));
                }

                if (project.DirectAgentId is { } friendId)
                {
                    var friend = context.Session.Query<Agent>().SingleOrDefault(agent => agent.Id == friendId);
                    if (friend is null || friend.Archived)
                    {
                        throw Fail.Validation(
                            "The friend of this direct conversation was deleted; the conversation cannot be restored.",
                            "project_id");
                    }
                }

                project.Restore();
                context.Emit(
                    "project.restored",
                    project.Id,
                    project.Version,
                    new { project_id = project.Id, version = project.Version });

                return Task.FromResult(Projections.ToView(context.Session, project));
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<ProjectView>> SetProjectPinnedAsync(
        Guid projectId,
        SetProjectPinnedCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            CommandExecutor.ProjectPinOperation,
            projectId,
            options,
            command,
            context =>
            {
                context.RequireAdmin();
                var project = context.Session.Query<Project>().SingleOrDefault(p => p.Id == projectId && p.ArchivedAt == null)
                    ?? throw Fail.NotFound("Project");

                // Desktop list order only: no version change and no project event.
                project.SetPinned(command.Pinned, context.Now);
                return Task.FromResult(Projections.ToView(context.Session, project));
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<ProjectView>> SetProjectHiddenAsync(
        Guid projectId,
        SetProjectHiddenCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            CommandExecutor.ProjectHideOperation,
            projectId,
            options,
            command,
            context =>
            {
                context.RequireAdmin();
                var project = context.Session.Query<Project>().SingleOrDefault(p => p.Id == projectId && p.ArchivedAt == null)
                    ?? throw Fail.NotFound("Project");

                // "删除会话" only takes the entry off the desktop list: messages, members and
                // connector access stay, so there is no version change and no project event.
                project.SetHidden(command.Hidden, context.Now);
                return Task.FromResult(Projections.ToView(context.Session, project));
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<ProjectMembersResult>> AddProjectMembersAsync(
        Guid projectId,
        AddProjectMembersCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.projects.members.add",
            projectId,
            options,
            command,
            context =>
            {
                context.RequireAdmin();
                var project = context.Session.Query<Project>().SingleOrDefault(p => p.Id == projectId)
                    ?? throw Fail.NotFound("Project");

                var requested = command.AgentIds.Distinct().ToArray();
                if (project.ReceiversLocked)
                    throw Fail.InvalidTransition("向这个群聊邀请好友时需要指定接收端。");
                if (requested.Length == 0)
                {
                    throw Fail.Validation("agent_ids must contain at least one agent.", "agent_ids");
                }

                var existing = context.Session.Query<ProjectMember>()
                    .Where(member => member.ProjectId == projectId && member.ScopeBranchId == null)
                    .Select(member => member.AgentId)
                    .ToHashSet();
                var additions = requested.Where(agentId => !existing.Contains(agentId)).ToArray();
                if (existing.Count + additions.Length > BusinessLimits.TeamMembers)
                {
                    throw Fail.Validation(
                        $"A project may not exceed {BusinessLimits.TeamMembers} members.",
                        "agent_ids");
                }

                var pending = new List<ProjectMember>();
                foreach (var agentId in additions)
                {

                    var agent = context.Session.Query<Agent>().SingleOrDefault(a => a.Id == agentId)
                        ?? throw Fail.Validation("agent_ids must reference known team agents.", "agent_ids");
                    if (agent.TeamId != project.TeamId)
                    {
                        throw Fail.Validation("agent_ids must belong to the project's team.", "agent_ids");
                    }

                    if (agent.Archived)
                    {
                        throw Fail.Validation("Archived agents cannot be invited to a project.", "agent_ids");
                    }
                    if (IsBranchClone(context.Session, agent.Id))
                    {
                        throw Fail.Validation("Temporary branch clones cannot be added to a project.", "agent_ids");
                    }

                    var membership = ProjectMember.Create(
                        project.Id,
                        agent.Id,
                        context.Now,
                        context.Principal.PrincipalId);
                    context.Session.Add(membership);
                    pending.Add(membership);
                    EmitMemberAdded(context, project.Id, project.Version, agent, membership);
                }

                return Task.FromResult(new ProjectMembersResult
                {
                    ProjectId = projectId,
                    Members = ProjectMembership.ReadMembers(
                        context.Session,
                        project,
                        projectId,
                        pending).Members
                });
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<ProjectMembersResult>> InviteProjectMembersAsync(
        Guid projectId,
        InviteProjectMembersCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.projects.members.invite",
            projectId,
            options,
            command,
            context =>
            {
                context.RequireAdmin();
                var project = context.Session.Query<Project>().SingleOrDefault(p => p.Id == projectId)
                    ?? throw Fail.NotFound("Project");

                var rawSelections = command.Members ?? Array.Empty<InviteMemberSelection>();
                if (rawSelections.Count == 0)
                {
                    throw Fail.Validation("members must contain at least one selection.", "members");
                }

                if (rawSelections.GroupBy(item => item.AgentId).Any(group => group.Count() > 1))
                {
                    throw Fail.Validation("members must not contain the same agent twice.", "members");
                }

                var selections = rawSelections.ToArray();

                var existing = context.Session.Query<ProjectMember>()
                    .Where(member => member.ProjectId == projectId && member.ScopeBranchId == null)
                    .ToDictionary(member => member.AgentId);
                if (existing.Count + selections.Count(item => !existing.ContainsKey(item.AgentId)) > BusinessLimits.TeamMembers)
                {
                    throw Fail.Validation(
                        $"A project may not exceed {BusinessLimits.TeamMembers} members.",
                        "members");
                }

                var pending = new List<ProjectMember>();
                foreach (var selection in selections)
                {
                    var agent = context.Session.Query<Agent>().SingleOrDefault(item => item.Id == selection.AgentId)
                        ?? throw Fail.Validation("members must reference known team agents.", "members");
                    if (agent.TeamId != project.TeamId)
                    {
                        throw Fail.Validation("members must belong to the project's team.", "members");
                    }

                    if (agent.Archived)
                    {
                        throw Fail.Validation("Archived agents cannot be invited to a project.", "members");
                    }
                    if (IsBranchClone(context.Session, agent.Id))
                    {
                        throw Fail.Validation("Temporary branch clones cannot be invited to a project.", "members");
                    }

                    var connector = context.Session.Query<Connector>()
                        .SingleOrDefault(item =>
                            item.Id == selection.ConnectorId &&
                            item.AgentId == selection.AgentId &&
                            item.RevokedAt == null)
                        ?? throw Fail.Validation(
                            "connector_id must reference an active connector owned by the invited agent.",
                            "members");

                    if (existing.TryGetValue(selection.AgentId, out var current))
                    {
                        if (project.ReceiversLocked && current.ParticipationConnectorId != connector.Id)
                            ConversationReceivers.RequireUnlocked(project);
                        if (current.ParticipationConnectorId is not null &&
                            current.ParticipationConnectorId != connector.Id)
                        {
                            throw new BusinessException(
                                BusinessErrorCodes.ParticipationConflict,
                                "The member is already in this project with a different participation connector.");
                        }

                        current.SelectParticipationConnector(connector.Id);
                        BranchPermissionPolicies.ReconcileBase(context.Session, current);
                        connector.AddProject(project.Id);
                        continue;
                    }

                    if (project.ReceiversLocked)
                        RequireOriginalReceiver(context.Session, project, agent.Id, connector.Id);
                    var membership = ProjectMember.Create(
                        project.Id,
                        agent.Id,
                        context.Now,
                        context.Principal.PrincipalId,
                        project.ReceiversLocked ? WorkspaceForReceiverInvite(context, connector, selection.WorkspacePath) : null);
                    membership.SelectParticipationConnector(connector.Id);
                    BranchPermissionPolicies.ReconcileBase(context.Session, membership);
                    context.Session.Add(membership);
                    connector.AddProject(project.Id);
                    pending.Add(membership);
                    EmitMemberAdded(context, project.Id, project.Version, agent, membership);
                }

                return Task.FromResult(new ProjectMembersResult
                {
                    ProjectId = projectId,
                    Members = ProjectMembership.ReadMembers(
                        context.Session,
                        project,
                        projectId,
                        pending).Members
                });
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<OkResult>> RemoveProjectMemberAsync(
        Guid projectId,
        Guid agentId,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.projects.members.remove",
            projectId,
            options,
            new { agent_id = agentId },
            context =>
            {
                context.RequireAdmin();
                var project = context.Session.Query<Project>().SingleOrDefault(p => p.Id == projectId)
                    ?? throw Fail.NotFound("Project");

                var membership = context.Session.Query<ProjectMember>()
                    .SingleOrDefault(member => member.ProjectId == projectId && member.AgentId == agentId);
                if (membership is null)
                {
                    return Task.FromResult(new OkResult { Ok = true });
                }

                var agent = context.Session.Query<Agent>().SingleOrDefault(a => a.Id == agentId);
                var clone = context.Session.Query<FriendCloneState>().SingleOrDefault(item =>
                    item.AgentId == agentId && item.ProjectId == projectId && item.CloneMembershipId == membership.MembershipId);
                if (clone is not null)
                    FriendCloneCreator.Retire(context, clone);
                if (project.ReceiversLocked && membership.ParticipationConnectorId is { } connectorId)
                    context.Session.Query<Connector>().SingleOrDefault(item => item.Id == connectorId)?.RemoveProject(projectId);
                context.Session.Remove(membership);
                if (!project.IsTaskConversation)
                {
                    var scopeIds = context.Session.Query<Project>().Where(item => item.GroupProjectId == projectId).Select(item => item.Id).ToArray();
                    foreach (var taskMember in context.Session.Query<ProjectMember>().Where(item => scopeIds.Contains(item.ProjectId) && item.AgentId == agentId).ToList())
                    {
                        context.Session.Remove(taskMember);
                        context.EmitFor(taskMember.ProjectId, "project.member_removed", agentId, null, new { agent_id = agentId });
                    }
                    CommandService.StopReceiverReports(context, context.Session.Query<ReceiverReport>()
                        .Where(item => scopeIds.Contains(item.ProjectId) && item.AgentId == agentId && item.StoppedAt == null).ToList());
                }
                context.Emit(
                    "project.member_removed",
                    agentId,
                    project.Version,
                    new { agent_id = agentId, agent_name = agent?.Name, branch_id = membership.ScopeBranchId });

                return Task.FromResult(new OkResult { Ok = true });
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<OkResult>> SetAgentProjectAccessAsync(
        Guid projectId,
        Guid agentId,
        SetAgentProjectAccessCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.projects.members.access",
            projectId,
            options,
            new { agent_id = agentId, command },
            context =>
            {
                context.RequireAdmin();
                var project = context.Session.Query<Project>().SingleOrDefault(p => p.Id == projectId)
                    ?? throw Fail.NotFound("Project");
                var agent = context.Session.Query<Agent>().SingleOrDefault(a => a.Id == agentId)
                    ?? throw Fail.NotFound("Member");

                if (agent.TeamId != project.TeamId)
                {
                    throw Fail.Forbidden("A connector cannot be granted access to another team's project.");
                }

                var member = context.Session.Query<ProjectMember>().SingleOrDefault(member =>
                    member.ProjectId == projectId && member.AgentId == agentId);
                if (command.Granted && member is null)
                {
                    throw Fail.Validation("The agent must join the project before connector access is granted.", "agent_id");
                }

                if (command.Granted && agent.Archived)
                {
                    throw Fail.Validation("Archived agents cannot receive new project access.", "agent_id");
                }

                var connectors = context.Session.Query<Connector>()
                    .Where(connector => connector.AgentId == agentId && connector.RevokedAt == null);
                if (project.ReceiversLocked && command.Granted)
                {
                    var selectedConnectorId = member!.ParticipationConnectorId;
                    connectors = connectors.Where(connector => connector.Id == selectedConnectorId);
                }
                foreach (var connector in connectors.ToList())
                {
                    if (command.Granted)
                    {
                        connector.AddProject(projectId);
                    }
                    else
                    {
                        connector.RemoveProject(projectId);
                    }
                }

                return Task.FromResult(new OkResult { Ok = true });
            },
            cancellationToken: cancellationToken);
    }

    public async Task<TeamRolesResult> GetTeamRolesAsync(Guid teamId, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = session.QueryNoTracking<Team>().SingleOrDefault(team => team.Id == teamId)
            ?? throw Fail.NotFound("Team");

        var roles = session.QueryNoTracking<TeamRole>()
            .Where(role => role.TeamId == teamId)
            .ToList();
        var counts = CountOrdinaryActiveAgentsByRole(session, teamId);
        var holderCounts = CountOrdinaryAgentsByRole(session, teamId);

        return new TeamRolesResult
        {
            Roles = roles
                .OrderBy(role => role.CreatedAt)
                .ThenBy(role => role.RoleKey, StringComparer.Ordinal)
                .Select(role => ToRoleView(role, counts.GetValueOrDefault(role.RoleKey), holderCounts.GetValueOrDefault(role.RoleKey)))
                .ToArray()
        };
    }

    public Task<CommandResult<TeamRoleView>> CreateTeamRoleAsync(
        Guid teamId,
        CreateTeamRoleCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.team_roles.create",
            null,
            options,
            new { team_id = teamId, command },
            context =>
            {
                context.RequireAdmin();
                _ = context.Session.Query<Team>().SingleOrDefault(t => t.Id == teamId)
                    ?? throw Fail.NotFound("Team");

                var displayName = TeamRoleRules.ValidateDisplayName(command.DisplayName);
                var prompt = TeamRoleRules.ValidatePrompt(command.Prompt);
                var permissions = TeamRoleRules.ValidatePermissions(command.Permissions);
                EnsureRoleNameFree(context.Session, teamId, displayName, exceptKey: null);

                var key = TeamRoleRules.NewCustomKey();
                while (context.Session.Query<TeamRole>().Any(role => role.TeamId == teamId && role.RoleKey == key))
                {
                    key = TeamRoleRules.NewCustomKey();
                }

                var created = TeamRole.Create(teamId, key, displayName, prompt, permissions, context.Now);
                context.Session.Add(created);
                return Task.FromResult(ToRoleView(created, 0, 0));
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<TeamRoleView>> UpdateTeamRoleAsync(
        Guid teamId,
        string roleKey,
        UpdateTeamRoleCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.team_roles.update",
            null,
            options,
            new { team_id = teamId, role_key = roleKey, command },
            context =>
            {
                context.RequireAdmin();
                var role = context.Session.Query<TeamRole>().SingleOrDefault(item => item.TeamId == teamId && item.RoleKey == roleKey)
                    ?? throw Fail.NotFound("Role");

                if (role.Version != command.ExpectedVersion)
                {
                    throw Fail.VersionConflict(command.ExpectedVersion, role.Version, "custom");
                }

                var displayName = command.DisplayName is null ? null : TeamRoleRules.ValidateDisplayName(command.DisplayName);
                var prompt = command.Prompt is null ? null : TeamRoleRules.ValidatePrompt(command.Prompt);
                var permissions = command.Permissions is null ? null : TeamRoleRules.ValidatePermissions(command.Permissions);
                if (displayName is not null)
                {
                    EnsureRoleNameFree(context.Session, teamId, displayName, exceptKey: role.RoleKey);
                }

                // Name, prompt and permissions change together; when permissions are supplied every
                // current holder (including archived friends) is synchronized in this transaction.
                role.Update(displayName, prompt, permissions, context.Now);
                if (permissions is not null)
                {
                    var holders = context.Session.Query<Agent>()
                        .Where(agent => agent.TeamId == teamId && agent.Role == role.RoleKey)
                        .ToList();
                    foreach (var holder in holders)
                    {
                        if (!holder.Permissions.SequenceEqual(permissions, StringComparer.Ordinal))
                        {
                            holder.SetPermissions(permissions);
                        }
                    }
                }

                return Task.FromResult(ToRoleView(role, CountOrdinaryActiveAgents(context.Session, teamId, role.RoleKey),
                    CountOrdinaryAgents(context.Session, teamId, role.RoleKey)));
            },
            cancellationToken: cancellationToken);
    }

    public Task<CommandResult<OkResult>> DeleteTeamRoleAsync(
        Guid teamId,
        string roleKey,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.team_roles.delete",
            null,
            options,
            new { team_id = teamId, role_key = roleKey },
            context =>
            {
                context.RequireAdmin();
                var role = context.Session.Query<TeamRole>().SingleOrDefault(item => item.TeamId == teamId && item.RoleKey == roleKey)
                    ?? throw Fail.NotFound("Role");

                var inUse = CountActiveAgents(context.Session, teamId, role.RoleKey);
                if (inUse > 0)
                {
                    throw new BusinessException(
                        BusinessErrorCodes.RoleInUse,
                        "Friends still have this role; give them another role first.",
                        new Dictionary<string, object?> { ["agent_count"] = inUse });
                }

                // Archived friends may keep the key; their role display name becomes null.
                context.Session.Remove(role);
                return Task.FromResult(new OkResult { Ok = true });
            },
            cancellationToken: cancellationToken);
    }

    public async Task<MessageThoughtSummariesResult> GetMessageThoughtSummariesAsync(
        Guid projectId,
        IReadOnlyList<Guid> messageIds,
        CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        if (messageIds is null)
        {
            throw Fail.Validation("message_ids is required.", "message_ids");
        }

        if (messageIds.Count > MaxThoughtSummaryIds)
        {
            throw Fail.Validation($"At most {MaxThoughtSummaryIds} message ids per call.", "message_ids");
        }

        await using var session = await sessions.BeginReadAsync(cancellationToken);
        LoadLiveProject(session, projectId);

        var ids = messageIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return new MessageThoughtSummariesResult { Items = Array.Empty<MessageThoughtSummary>() };
        }

        // Counts only: the text stays in the database for this call.
        var visibleIds = ConversationBranches.VisibleMessages(session).Where(message => message.ProjectId == projectId).Select(message => message.Id);
        var rows = session.QueryNoTracking<MessageThought>()
            .Where(item => item.ProjectId == projectId && ids.Contains(item.MessageId) && visibleIds.Contains(item.MessageId))
            .Select(item => new { item.MessageId, CharCount = item.Text.Length, item.Truncated, item.UpdatedAt })
            .ToList()
            .ToDictionary(item => item.MessageId);

        return new MessageThoughtSummariesResult
        {
            Items = ids
                .Where(rows.ContainsKey)
                .Select(id => rows[id])
                .Select(item => new MessageThoughtSummary
                {
                    MessageId = item.MessageId,
                    CharCount = item.CharCount,
                    Truncated = item.Truncated,
                    UpdatedAt = item.UpdatedAt
                })
                .ToArray()
        };
    }

    public async Task<MessageThoughtView> GetMessageThoughtAsync(
        Guid projectId,
        Guid messageId,
        CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        LoadLiveProject(session, projectId);

        if (!ConversationBranches.VisibleMessages(session).Any(message => message.ProjectId == projectId && message.Id == messageId))
            throw Fail.NotFound("Thinking process");
        var thought = session.QueryNoTracking<MessageThought>()
            .SingleOrDefault(item => item.MessageId == messageId && item.ProjectId == projectId)
            ?? throw Fail.NotFound("Thinking process");

        return new MessageThoughtView
        {
            MessageId = thought.MessageId,
            Text = thought.Text,
            Truncated = thought.Truncated,
            UpdatedAt = thought.UpdatedAt
        };
    }

    public Task<CommandResult<OkResult>> ClearAgentThoughtsAsync(
        Guid agentId,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.agents.clear_thoughts",
            null,
            options,
            new { agent_id = agentId },
            context =>
            {
                context.RequireAdmin();
                _ = context.Session.Query<Agent>().SingleOrDefault(a => a.Id == agentId)
                    ?? throw Fail.NotFound("Member");

                foreach (var thought in context.Session.Query<MessageThought>().Where(item => item.AgentId == agentId).ToList())
                {
                    context.Session.Remove(thought);
                }

                // receiver-work.md §1: the work panel's thinking text goes too; items and timing stay.
                ReceiverWorkRules.ClearThoughts(context.Session, agentId);

                return Task.FromResult(new OkResult { Ok = true });
            },
            cancellationToken: cancellationToken);
    }

    /// <summary>An archived group answers like an unknown one, as other desktop reads do.</summary>
    private static void LoadLiveProject(IDataSession session, Guid projectId)
    {
        _ = session.QueryNoTracking<Project>().SingleOrDefault(project => project.Id == projectId && project.ArchivedAt == null)
            ?? throw Fail.NotFound("Project");
    }

    public async Task<TeamsResult> GetTeamsAsync(CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var teams = session.QueryNoTracking<Team>()
            .OrderBy(team => team.CreatedAt)
            .ToList();

        return new TeamsResult
        {
            Teams = teams.Select(ToTeamView).ToArray()
        };
    }

    public async Task<ProjectsResult> GetArchivedProjectsAsync(Guid teamId, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = session.QueryNoTracking<Team>().SingleOrDefault(team => team.Id == teamId)
            ?? throw Fail.NotFound("Team");

        var projects = session.QueryNoTracking<Project>()
            .Where(project => project.TeamId == teamId && project.ArchivedAt != null)
            .OrderByDescending(project => project.ArchivedAt)
            .ThenByDescending(project => project.CreatedAt)
            .ToList();

        var userCallName = AuthorNames.UserCallName(session, teamId);
        return new ProjectsResult { Projects = projects.Select(project => Projections.ToView(project, userCallName,
            Projections.MessageCount(session, project.Id))).ToArray() };
    }

    public async Task<AgentsResult> GetTeamAgentsAsync(Guid teamId, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = session.QueryNoTracking<Team>().SingleOrDefault(team => team.Id == teamId)
            ?? throw Fail.NotFound("Team");

        var branchCloneIds = session.QueryNoTracking<FriendCloneState>().Where(clone => clone.TeamId == teamId)
            .Select(clone => clone.AgentId);
        var agents = session.QueryNoTracking<Agent>()
            .Where(agent => agent.TeamId == teamId && !branchCloneIds.Contains(agent.Id))
            .OrderBy(agent => agent.Name)
            .ToList();

        var presence = ConnectorPresence.Load(session, agents.Select(agent => agent.Id).ToArray());
        var roleNames = TeamRoleRules.DisplayNames(session, teamId);

        var lifetimeCosts = AgentLifetimeCosts.Load(session, agents.Select(agent => agent.Id).ToArray());
        var quotas = AgentQuotas.Load(session, agents.Select(agent => agent.Id).ToArray(), clock.UtcNow);

        return new AgentsResult
        {
            Agents = agents
                .Select(agent => ToAdminView(
                    agent,
                    presence.GetValueOrDefault(agent.Id, ConnectorPresence.None),
                    roleNames.GetValueOrDefault(agent.Role), lifetimeCosts.GetValueOrDefault(agent.Id), quotas.GetValueOrDefault(agent.Id)))
                .ToArray()
        };
    }

    public async Task<ConnectorsResult> GetTeamConnectorsAsync(Guid teamId, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = session.QueryNoTracking<Team>().SingleOrDefault(team => team.Id == teamId)
            ?? throw Fail.NotFound("Team");

        // A branch clone has its own Connector for authentication and launch, not a
        // team friend receiver. Keep it out of every team-level receiver picker/catalog.
        // The FriendCloneState survives retirement, so offline and retired clones
        // cannot reappear in global settings either.
        var branchCloneIds = session.QueryNoTracking<FriendCloneState>().Where(clone => clone.TeamId == teamId)
            .Select(clone => clone.AgentId);
        var rows = (
            from connector in session.QueryNoTracking<Connector>()
            join agent in session.QueryNoTracking<Agent>() on connector.AgentId equals agent.Id
            where agent.TeamId == teamId && !branchCloneIds.Contains(agent.Id)
            orderby agent.Name, connector.EntryType
            select new { Connector = connector, AgentName = agent.Name })
            .ToList();

        var connectorIds = rows.Select(row => row.Connector.Id).ToArray();
        var now = clock.UtcNow;
        var online = ConversationReceivers.OnlineConnectors(session, connectorIds, now);
        var activeTokenCounts = connectorIds.Length == 0
            ? new Dictionary<Guid, int>()
            : session.QueryNoTracking<AccessToken>()
                .Where(token =>
                    connectorIds.Contains(token.ConnectorId) &&
                    token.RevokedAt == null &&
                    (token.ExpiresAt == null || token.ExpiresAt > now))
                .GroupBy(token => token.ConnectorId)
                .Select(group => new { ConnectorId = group.Key, Count = group.Count() })
                .ToDictionary(item => item.ConnectorId, item => item.Count);

        return new ConnectorsResult
        {
            Connectors = rows.Select(row => ReceiverEndpointProfiles.Decorate(session, row.Connector,
                ConversationReceivers.ViewConnector(row.Connector, row.AgentName,
                    activeTokenCounts.GetValueOrDefault(row.Connector.Id), online.Contains(row.Connector.Id)), now)).ToArray()
        };
    }

    public async Task<ReceiverCredentialsResult> GetReceiverCredentialsAsync(Guid teamId, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = session.QueryNoTracking<Team>().SingleOrDefault(team => team.Id == teamId)
            ?? throw Fail.NotFound("Team");

        var credentials = session.QueryNoTracking<ReceiverCredential>()
            .Where(item => item.TeamId == teamId)
            .OrderByDescending(item => item.CreatedAt)
            .ToList();

        return new ReceiverCredentialsResult
        {
            Credentials = credentials.Select(ToCredentialView).ToArray()
        };
    }

    public async Task<DiscoveredReceiversResult> GetDiscoveredReceiversAsync(Guid teamId, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = session.QueryNoTracking<Team>().SingleOrDefault(team => team.Id == teamId)
            ?? throw Fail.NotFound("Team");

        var rows = (
            from record in session.QueryNoTracking<DiscoveredReceiver>()
            join credential in session.QueryNoTracking<ReceiverCredential>() on record.CredentialId equals credential.Id
            where record.TeamId == teamId &&
                (record.Status == ReceiverDiscoveryRules.Pending || record.Status == ReceiverDiscoveryRules.Dismissed)
            orderby record.LastSeenAt descending
            select new { Record = record, credential.Label })
            .ToList();

        return new DiscoveredReceiversResult
        {
            Receivers = rows.Select(row => new DiscoveredReceiverView
            {
                DiscoveryId = row.Record.Id,
                CredentialId = row.Record.CredentialId,
                CredentialLabel = row.Label,
                InstallationId = row.Record.InstallationId,
                Status = row.Record.Status,
                HarnessName = row.Record.HarnessName,
                HarnessVersion = row.Record.HarnessVersion,
                ReceiverName = row.Record.ReceiverName,
                ReceiverVersion = row.Record.ReceiverVersion,
                Host = row.Record.Host,
                SuggestedName = row.Record.SuggestedName,
                EntryType = row.Record.EntryType,
                Capabilities = row.Record.Capabilities.ToArray(),
                FirstSeenAt = row.Record.FirstSeenAt,
                LastSeenAt = row.Record.LastSeenAt
            }).ToArray()
        };
    }

    private static ReceiverCredentialView ToCredentialView(ReceiverCredential credential) => new()
    {
        CredentialId = credential.Id,
        TeamId = credential.TeamId,
        Label = credential.Label,
        CreatedAt = credential.CreatedAt,
        LastUsedAt = credential.LastUsedAt,
        RevokedAt = credential.RevokedAt
    };

    private void RequireDesktopAdmin()
    {
        if (!accessor.Current.IsAdmin)
        {
            throw Fail.Forbidden("Administration is available only inside the desktop host.");
        }
    }

    private static List<Agent> ResolveInitialMembers(
        CommandContext context,
        Guid teamId,
        IReadOnlyList<Guid>? memberAgentIds)
    {
        if (memberAgentIds is null)
        {
            var branchCloneIds = context.Session.QueryNoTracking<FriendCloneState>()
                .Where(clone => clone.TeamId == teamId)
                .Select(clone => clone.AgentId);
            return context.Session.Query<Agent>()
                .Where(agent => agent.TeamId == teamId && !agent.Archived && !branchCloneIds.Contains(agent.Id))
                .OrderBy(agent => agent.Name)
                .ToList();
        }

        var ids = memberAgentIds.Distinct().ToArray();
        if (ids.Length > BusinessLimits.TeamMembers)
        {
            throw Fail.Validation(
                $"A project may not exceed {BusinessLimits.TeamMembers} members.",
                "member_agent_ids");
        }

        var agents = new List<Agent>(ids.Length);
        foreach (var agentId in ids)
        {
            var agent = context.Session.Query<Agent>().SingleOrDefault(item => item.Id == agentId)
                ?? throw Fail.Validation("member_agent_ids must reference known team agents.", "member_agent_ids");
            if (agent.TeamId != teamId)
            {
                throw Fail.Validation("member_agent_ids must belong to the project's team.", "member_agent_ids");
            }

            if (agent.Archived)
            {
                throw Fail.Validation("Archived agents cannot be added to a project.", "member_agent_ids");
            }

            if (IsBranchClone(context.Session, agent.Id))
            {
                throw Fail.Validation("Temporary branch clones cannot be added to a project.", "member_agent_ids");
            }

            agents.Add(agent);
        }

        return agents.OrderBy(agent => agent.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Archives inside the caller's transaction: also used when a friend is deleted. Open receiver
    /// reports stop, since the receiver can no longer reach the project.
    /// </summary>
    private static void ArchiveProject(CommandContext context, Project project)
    {
        project.Archive(context.Now);
        foreach (var clone in context.Session.Query<FriendCloneState>()
                     .Where(item => item.ProjectId == project.Id && item.StartDetail != "scope_ended").ToList())
            FriendCloneCreator.Retire(context, clone);
        context.EmitFor(
            project.Id,
            "project.archived",
            project.Id,
            project.Version,
            new { project_id = project.Id, archived_at = project.ArchivedAt, version = project.Version });

        CommandService.StopReceiverReports(
            context,
            context.Session.Query<ReceiverReport>()
                .Where(item => item.ProjectId == project.Id && item.StoppedAt == null)
                .ToList().FindAll(item => item.StoppedAt == null));
    }

    private static string? WorkspaceForReceiverInvite(CommandContext context, Connector connector, string? workspacePath)
    {
        if (!ReceiverEndpointProfiles.CanInvite(context.Session, connector, context.Now))
            throw Fail.Validation("请选择已上线的接收端。", "members");

        const string field = "members.workspace_path";
        var path = CommandValidation.OptionalText(workspacePath, field, 500);
        // A canonical POSIX directory name can end in a space. Keep that identity when
        // storing a path returned by the picker. Existing Windows input keeps its normalization.
        if (path is not null && (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal)))
            path = path.Trim();
        if (string.IsNullOrEmpty(path)) return ReceiverEndpointProfiles.DefaultWorkspace(context.Session, connector.Id);
        WorkspaceBindings.ValidateRequestedPath(path, field);
        if (!WorkspaceBindings.IsAbsolutePath(path))
            throw Fail.Validation("请选择接收端上的绝对目录。", field);
        return path;
    }

    private static void RequireOriginalReceiver(IDataSession session, Project project, Guid agentId, Guid connectorId)
    {
        // The first addition persists the binding even when the member row is removed.
        var firstMembership = session.QueryNoTracking<EventRecord>()
            .Where(item => item.ProjectId == project.Id && item.EntityId == agentId && item.Type == "project.member_added")
            .OrderBy(item => item.Seq).Select(item => item.PayloadJson).FirstOrDefault();
        if (firstMembership is null) return;
        using var payload = JsonDocument.Parse(firstMembership);
        if (!payload.RootElement.TryGetProperty("participation_connector_id", out var value) ||
            value.ValueKind != JsonValueKind.String || !value.TryGetGuid(out var original) || original != connectorId)
            ConversationReceivers.RequireUnlocked(project);
    }

    private static void EmitMemberAdded(
        CommandContext context,
        Guid projectId,
        int projectVersion,
        Agent agent,
        ProjectMember membership)
    {
        context.EmitFor(
            projectId,
            "project.member_added",
            agent.Id,
            projectVersion,
            new
            {
                agent_id = agent.Id,
                agent_name = agent.Name,
                membership_id = membership.MembershipId,
                participation_connector_id = membership.ParticipationConnectorId,
                joined_at = membership.JoinedAt,
                added_by_principal_id = membership.AddedByPrincipalId
            },
            agent.Id);
    }

    private static void EnsureRoleNameFree(IDataSession session, Guid teamId, string displayName, string? exceptKey)
    {
        var taken = session.Query<TeamRole>().Any(role =>
            role.TeamId == teamId &&
            role.DisplayName == displayName &&
            (exceptKey == null || role.RoleKey != exceptKey));
        if (taken)
        {
            throw Fail.Validation("display_name is already used by another role of this team.", "display_name");
        }
    }

    private static bool IsBranchClone(IDataSession session, Guid agentId) =>
        session.QueryNoTracking<FriendCloneState>().Any(clone => clone.AgentId == agentId);

    private static int CountOrdinaryTeamAgents(IDataSession session, Guid teamId)
    {
        // Branch clones have independent Agent identities for historical accounting,
        // but are not entries in the team's ordinary friend catalog.
        var branchCloneIds = session.QueryNoTracking<FriendCloneState>()
            .Where(clone => clone.TeamId == teamId)
            .Select(clone => clone.AgentId);
        return session.Query<Agent>().Count(agent => agent.TeamId == teamId && !branchCloneIds.Contains(agent.Id));
    }

    private static int CountActiveAgents(IDataSession session, Guid teamId, string roleKey)
    {
        return session.Query<Agent>().Count(agent => agent.TeamId == teamId && agent.Role == roleKey && !agent.Archived);
    }

    private static int CountOrdinaryActiveAgents(IDataSession session, Guid teamId, string roleKey)
    {
        var branchCloneIds = session.QueryNoTracking<FriendCloneState>()
            .Where(clone => clone.TeamId == teamId)
            .Select(clone => clone.AgentId);
        return session.Query<Agent>()
            .Count(agent => agent.TeamId == teamId && agent.Role == roleKey && !agent.Archived && !branchCloneIds.Contains(agent.Id));
    }

    private static Dictionary<string, int> CountOrdinaryActiveAgentsByRole(IDataSession session, Guid teamId)
    {
        var branchCloneIds = session.QueryNoTracking<FriendCloneState>()
            .Where(clone => clone.TeamId == teamId)
            .Select(clone => clone.AgentId);
        return session.QueryNoTracking<Agent>()
            .Where(agent => agent.TeamId == teamId && !agent.Archived && !branchCloneIds.Contains(agent.Id))
            .GroupBy(agent => agent.Role)
            .Select(group => new { Role = group.Key, Count = group.Count() })
            .ToList()
            .ToDictionary(item => item.Role, item => item.Count, StringComparer.Ordinal);
    }

    private static int CountOrdinaryAgents(IDataSession session, Guid teamId, string roleKey)
    {
        var branchCloneIds = session.QueryNoTracking<FriendCloneState>()
            .Where(clone => clone.TeamId == teamId)
            .Select(clone => clone.AgentId);
        return session.Query<Agent>()
            .Count(agent => agent.TeamId == teamId && agent.Role == roleKey && !branchCloneIds.Contains(agent.Id));
    }

    private static Dictionary<string, int> CountOrdinaryAgentsByRole(IDataSession session, Guid teamId)
    {
        var branchCloneIds = session.QueryNoTracking<FriendCloneState>()
            .Where(clone => clone.TeamId == teamId)
            .Select(clone => clone.AgentId);
        return session.QueryNoTracking<Agent>()
            .Where(agent => agent.TeamId == teamId && !branchCloneIds.Contains(agent.Id))
            .GroupBy(agent => agent.Role)
            .Select(group => new { Role = group.Key, Count = group.Count() })
            .ToList()
            .ToDictionary(item => item.Role, item => item.Count, StringComparer.Ordinal);
    }

    private static TeamRoleView ToRoleView(TeamRole role, int agentCount, int holderCount) => new()
    {
        RoleKey = role.RoleKey,
        DisplayName = role.DisplayName,
        Prompt = role.Prompt,
        Permissions = role.Permissions.ToArray(),
        AgentCount = agentCount,
        HolderCount = holderCount,
        Version = role.Version,
        CreatedAt = role.CreatedAt,
        UpdatedAt = role.UpdatedAt
    };

    private static TeamView ToTeamView(Team team) => new()
    {
        TeamId = team.Id,
        Name = team.Name,
        CreatedAt = team.CreatedAt,
        UserCallName = team.UserCallName
    };

    private static AgentAdminView ToAdminView(Agent agent, ConnectorPresence presence, string? roleDisplayName, HarnessHub.Contracts.Receivers.AgentLifetimeCostView? lifetimeCost = null,
        HarnessHub.Contracts.Receivers.AgentQuotaView? quota = null) => new()
    {
        AgentId = agent.Id,
        LifetimeCost = lifetimeCost is null ? AgentLifetimeCosts.Empty(agent.Archived) : lifetimeCost with { IsFrozen = agent.Archived },
        // receiver-quotas.md §4: desktop reads always carry a quota; an empty list means "nothing synced". A deleted
        // friend has none (its rows are dropped in the same transaction, which a projection query cannot see yet).
        Quota = agent.Archived || quota is null ? new HarnessHub.Contracts.Receivers.AgentQuotaView { Sources = [] } : quota,
        TeamId = agent.TeamId,
        Name = agent.Name,
        Role = agent.Role,
        Responsibilities = agent.Responsibilities,
        AvatarRef = agent.AvatarRef,
        Permissions = agent.Permissions.ToArray(),
        Archived = agent.Archived,
        ShowThoughts = agent.ShowThoughts,
        DefaultConnectorId = agent.DefaultConnectorId,
        Version = agent.Version,
        ActiveConnectorCount = presence.ActiveCount,
        ConnectorLastSeenAt = presence.LastSeenAt,
        RoleDisplayName = roleDisplayName
    };

    /// <summary>
    /// Explicit permissions on a friend. Legacy task/review keys stay accepted so old rows and
    /// callers keep working; new roles use the stricter active-only validation in TeamRoleRules.
    /// </summary>
    private static IReadOnlyList<string> ValidateAgentPermissions(IReadOnlyList<string> permissions)
    {
        var invalid = permissions.FirstOrDefault(p => !PermissionNames.All.Contains(p));
        if (invalid is not null)
        {
            throw Fail.Validation($"Unknown permission: {invalid}.", "permissions");
        }

        return permissions.Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToArray();
    }
}
