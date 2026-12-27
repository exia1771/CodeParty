using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Roles;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>Shared branch-scoped clone creation used by the desktop admin path and the friend command.</summary>
internal static class FriendCloneCreator
{
    internal sealed record Created(Agent Agent, ProjectMember Member, Connector Connector, FriendCloneState State, string NameKey);

    internal static Created Create(
        IDataSession session,
        Project project,
        ConversationBranch branch,
        ProjectMember sourceMember,
        Agent source,
        CreateFriendCloneCommand command,
        string principalId,
        DateTimeOffset now)
    {
        if (sourceMember.ScopeBranchId is { } scoped && scoped != branch.BranchId)
            throw Fail.NotFound("Member");

        var name = command.Name is null
            ? AdminService.NextName(session, project.Id, branch.BranchId, source.Name)
            : CommandValidation.Text(command.Name, "name", 1, BusinessLimits.MaxNameLength);
        var nameKey = AdminService.NameKey(name);
        if (AdminService.VisibleNames(session, project.Id, branch.BranchId).Contains(nameKey))
            throw Fail.Validation("A friend with this name is already visible in this branch.", "name");

        string cloneRoleKey;
        string? cloneRoleDisplayName;
        string cloneRolePrompt;
        int cloneRoleVersion;
        if (command.Role is null)
        {
            cloneRoleKey = source.Role;
            cloneRoleDisplayName = source.RoleDisplayName;
            cloneRolePrompt = source.RolePrompt;
            cloneRoleVersion = source.RoleVersion;
        }
        else if (string.IsNullOrWhiteSpace(command.Role))
        {
            cloneRoleKey = string.Empty;
            cloneRoleDisplayName = null;
            cloneRolePrompt = string.Empty;
            cloneRoleVersion = 0;
        }
        else
        {
            var resolvedRole = session.Query<TeamRole>()
                .SingleOrDefault(item => item.TeamId == project.TeamId && item.RoleKey == command.Role);
            if (resolvedRole is not null)
            {
                cloneRoleKey = resolvedRole.RoleKey;
                cloneRoleDisplayName = resolvedRole.DisplayName;
                cloneRolePrompt = resolvedRole.Prompt;
                cloneRoleVersion = resolvedRole.Version;
            }
            else if (string.Equals(command.Role, source.Role, StringComparison.Ordinal) && source.HasRoleSnapshot)
            {
                cloneRoleKey = source.Role;
                cloneRoleDisplayName = source.RoleDisplayName;
                cloneRolePrompt = source.RolePrompt;
                cloneRoleVersion = source.RoleVersion;
            }
            else
            {
                _ = TeamRoleRules.Resolve(session, project.TeamId, command.Role);
                cloneRoleKey = string.Empty;
                cloneRoleDisplayName = null;
                cloneRolePrompt = string.Empty;
                cloneRoleVersion = 0;
            }
        }
        var responsibilities = command.Prompt is null
            ? source.Responsibilities
            : CommandValidation.Text(command.Prompt, "prompt", 0, 4000);
        var agent = Agent.Create(Guid.NewGuid(), project.TeamId, name, cloneRoleKey,
            responsibilities, source.AvatarRef, source.Permissions,
            cloneRoleDisplayName, cloneRolePrompt, cloneRoleVersion);
        agent.UpdateProfile(null, null, null, null, source.ShowThoughts);
        session.Add(agent);

        var member = ProjectMember.Create(project.Id, agent.Id, now, principalId);
        member.ScopeToBranch(branch.BranchId);

        var sourceConnector = sourceMember.ParticipationConnectorId is { } sourceConnectorId
            ? session.Query<Connector>().SingleOrDefault(item => item.Id == sourceConnectorId)
            : session.Query<Connector>().FirstOrDefault(item => item.AgentId == source.Id && item.RevokedAt == null);
        var connector = Connector.Create(Guid.NewGuid(), agent.Id,
            sourceConnector?.EntryType ?? "harness",
            sourceConnector?.Capabilities ?? [],
            [project.Id], sourceConnector?.HarnessName, sourceConnector?.HarnessVersion);
        session.Add(connector);
        member.SelectParticipationConnector(connector.Id);

        var effective = command.Model is null
            ? RouteModelSettingsRules.View(session, sourceMember, branch.BranchId, now).Effective
            : new RouteModelEffectiveSelection
            {
                Source = RouteModelSources.Override,
                Provider = command.Model.Provider,
                ModelId = command.Model.ModelId,
                ReasoningEffort = command.Model.ReasoningEffort,
                ServiceTier = command.Model.ServiceTier
            };
        if (effective.ModelId is { } modelId)
        {
            var json = JsonSerializer.Serialize(new RouteModelSettingsRules.StoredOverride
            {
                Provider = effective.Provider, ModelId = modelId,
                ReasoningEffort = effective.ReasoningEffort, ServiceTier = effective.ServiceTier
            }, HarnessJson.Options);
            member.RequestRouteModel(json);
            var setting = BranchRouteModelSetting.Create(project.Id, member.MembershipId, branch.BranchId, connector.Id);
            setting.Request(json);
            session.Add(setting);
        }
        session.Add(member);

        var branchRoute = BranchSessions.Find(session, sourceMember, project, branch.BranchId);
        var launchWorkspace = WorkspaceBindings.DesiredMemberPath(session, sourceMember, project, branch.BranchId, branchRoute)
            ?? branch.WorkspacePath ?? branchRoute?.RequestedWorkspace
            ?? WorkspaceBindings.DesiredPath(sourceMember, project);
        // Only the original Receiver runs a supervisor. Keep the immediate source for
        // configuration and provenance, but route launches through its original host.
        var launcherId = sourceConnector?.Id ?? Guid.Empty;
        if (sourceMember.ScopeBranchId is not null)
        {
            // Older clones can point at another clone, including a retired parent.
            while (launcherId != Guid.Empty && session.QueryNoTracking<FriendCloneState>().SingleOrDefault(item =>
                       item.ProjectId == project.Id && item.BranchId == branch.BranchId &&
                       item.CloneConnectorId == launcherId) is { } parent)
                launcherId = parent.SourceConnectorId;
        }
        var launchHost = session.Query<ReceiverLease>()
            .SingleOrDefault(lease => lease.ConnectorId == launcherId)?.InstallationId.ToString("D");
        var clone = FriendCloneState.Create(agent.Id, project.TeamId, project.Id, branch.BranchId,
            source.Id, sourceMember.MembershipId, member.MembershipId, member.MembershipId, null, now,
            FriendCloneStartStates.Pending, launchHost, launchWorkspace,
            connector.Id, launcherId, now.AddMinutes(10));
        session.Add(clone);
        // Older versions left retired clones' name rows in place. The visible-name check
        // above ruled out active owners in this same write transaction.
        var reservation = session.Query<FriendCloneName>().SingleOrDefault(item =>
            item.ProjectId == project.Id && item.BranchId == branch.BranchId && item.NameKey == nameKey);
        if (reservation is null)
            session.Add(FriendCloneName.Create(project.Id, branch.BranchId, nameKey, agent.Id));
        else
            reservation.AssignTo(agent.Id);
        return new(agent, member, connector, clone, nameKey);
    }

    internal static void Retire(CommandContext context, FriendCloneState clone)
    {
        var reservation = context.Session.Query<FriendCloneName>().SingleOrDefault(item =>
            item.ProjectId == clone.ProjectId && item.BranchId == clone.BranchId && item.AgentId == clone.AgentId);
        if (reservation is not null) context.Session.Remove(reservation);
        if (clone.StartDetail == "scope_ended")
            return;
        clone.Retire(context.Now);
        var agent = context.Session.Query<Agent>().Single(item => item.Id == clone.AgentId);
        if (!agent.Archived)
            agent.SetArchived(true);
        context.Session.Query<Connector>().SingleOrDefault(item => item.Id == clone.CloneConnectorId)
            ?.Revoke(context.Now);
        ReceiverLaunchService.RevokePreviousAttempt(context.Session, clone.CloneConnectorId, context.Now);
        CommandService.StopReceiverReports(context, context.Session.Query<ReceiverReport>()
            .Where(item => item.ConnectorId == clone.CloneConnectorId && item.StoppedAt == null).ToList());
        context.EmitFor(clone.ProjectId, "receiver.clone_state_changed", clone.AgentId, null, new
        {
            project_id = clone.ProjectId,
            agent_id = clone.AgentId,
            membership_id = clone.CloneMembershipId,
            branch_id = clone.BranchId,
            start_state = clone.StartState,
            start_detail = clone.StartDetail
        });
    }
}
