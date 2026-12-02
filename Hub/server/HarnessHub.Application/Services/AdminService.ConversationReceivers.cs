using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public async Task<ConversationReceiverView> GetConversationReceiverAsync(Guid projectId, Guid membershipId,
        Guid? branchId = null, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var (project, member, branch) = LoadReceiverSelection(session, projectId, membershipId, branchId);
        return ReceiverSelectionView(session, project, member, branch, clock.UtcNow);
    }

    public Task<CommandResult<ConversationReceiverView>> SetConversationReceiverAsync(Guid projectId,
        SetConversationReceiverCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.conversation_receiver.set", projectId, options, command, async context =>
        {
            context.RequireAdmin();
            var (project, member, branch) = LoadReceiverSelection(context.Session, projectId, command.MembershipId, command.BranchId);
            ConversationReceivers.RequireUnlocked(project);
            if (member.ReceiverRoutingRevision != command.ExpectedRevision)
                throw new BusinessException(BusinessErrorCodes.VersionConflict, "接收端设置已更新，请重新打开后再选择。",
                    new Dictionary<string, object?> { ["latest_version"] = member.ReceiverRoutingRevision });
            if (command.Automatic == (command.ConnectorId is not null))
                throw Fail.Validation("Choose automatic routing or specify one receiver.", "connector_id");
            if (command.Automatic)
            {
                if (!string.IsNullOrWhiteSpace(command.WorkspacePath))
                    throw Fail.Validation("Automatic routing does not accept workspace_path.", "workspace_path");
                if (command.UseDefaultWorkspace is not null)
                    throw Fail.Validation("Automatic routing does not accept use_default_workspace.", "use_default_workspace");
            }

            var startingRevision = member.ReceiverRoutingRevision;
            var candidates = ConversationReceivers.Candidates(context.Session, member.AgentId);
            var online = ConversationReceivers.OnlineConnectors(context.Session, candidates.Select(item => item.Id).ToArray(), context.Now);
            var previousConnector = member.ParticipationConnectorId is { } prevId
                ? candidates.SingleOrDefault(item => item.Id == prevId)
                    ?? context.Session.Query<Connector>().SingleOrDefault(item => item.Id == prevId)
                : null;
            var match = command.Automatic ? ConversationReceivers.Resolve(project, branch, candidates, online) :
                new ConversationReceivers.Match(candidates.SingleOrDefault(connector => connector.Id == command.ConnectorId)
                    ?? throw Fail.Validation("Select an active receiver belonging to this friend.", "connector_id"), null);

            string? resolvedWorkspace = null;
            if (!command.Automatic && match.Connector is { } targetConnector)
            {
                resolvedWorkspace = MemberConnectorWorkspaces.ResolveForConnectorSelection(
                    context.Session, project, member, branch, previousConnector, targetConnector,
                    command.WorkspacePath, command.UseDefaultWorkspace);
            }

            var changed = ConversationReceivers.UseConnector(
                context, project, member, match.Connector, branch.BranchId, branch, allowFailedQueued: true);
            var updatedMapping = false;
            var updatedDirectBranch = false;
            var reRequested = false;
            if (!command.Automatic && match.Connector is { } selectedConnector)
            {
                if (resolvedWorkspace is not null)
                {
                    var existingMapping = MemberConnectorWorkspaces.Find(
                        context.Session, member, selectedConnector.Id, branch.BranchId, allowDefaultFallback: false);
                    updatedMapping = !string.Equals(existingMapping?.WorkspacePath, resolvedWorkspace, StringComparison.Ordinal);
                    if (updatedMapping)
                        MemberConnectorWorkspaces.Upsert(context.Session, member, selectedConnector.Id, branch.BranchId, resolvedWorkspace, context.Now);
                }

                if (project.IsDirect && !string.Equals(branch.WorkspacePath, resolvedWorkspace, StringComparison.Ordinal))
                {
                    branch.SetWorkspacePath(resolvedWorkspace);
                    EmitBranchUpdated(context, branch);
                    updatedDirectBranch = true;
                }

                if (!changed)
                {
                    var currentRoute = BranchSessions.Find(context.Session, member, project, branch.BranchId);
                    var currentReceipt = currentRoute is null ? null : WorkspaceBindings.Receipt(currentRoute);
                    var failedWorkspace = currentRoute is not null && currentReceipt is { State: "failed" } &&
                        currentReceipt.Generation == currentRoute.SessionGeneration &&
                        currentReceipt.RequestId == currentRoute.SessionRequestId;
                    var currentRoutePath = currentRoute is null
                        ? null
                        : (currentRoute as ProjectMember)?.SessionWorkspaceOverride ?? currentRoute.RequestedWorkspace;
                    if (currentRoute is not null && (failedWorkspace || !string.Equals(currentRoutePath, resolvedWorkspace, StringComparison.Ordinal)))
                    {
                        if (currentRoute is BranchSession extraRow)
                        {
                            RequireBranchCanRequest(context, member, extraRow, allowOffline: true);
                            RequestExtraBranchSession(context, member, extraRow, resolvedWorkspace, BranchSessionModes.Fresh,
                                branchWorkspace: resolvedWorkspace);
                        }
                        else
                        {
                            var baseRequested = project.IsDirect
                                ? resolvedWorkspace
                                : WorkspaceBindings.DesiredPath(member, project);
                            WorkspaceBindings.RequireCanRequest(context, member, allowOffline: true);
                            WorkspaceBindings.Request(context, member, baseRequested, BranchSessionModes.Fresh,
                                branchWorkspace: resolvedWorkspace, explicitBranchWorkspace: true);
                        }
                        reRequested = true;
                    }
                }
            }

            var automaticChanged = member.ReceiverRoutingAutomatic != command.Automatic;
            if (automaticChanged)
                member.ConfigureReceiverRouting(command.Automatic);

            var mutated = changed || automaticChanged || updatedMapping || updatedDirectBranch || reRequested;
            if (mutated)
            {
                if (member.ReceiverRoutingRevision == startingRevision)
                    member.BumpReceiverRoutingRevision();
                ConversationReceivers.EmitChanged(context, member, changed ? previousConnector?.Id : null);
            }
            await context.Session.SaveChangesAsync(cancellationToken);
            return ReceiverSelectionView(context.Session, project, member, branch, context.Now, candidates, online);
        }, cancellationToken: cancellationToken);

    private static (Project Project, ProjectMember Member, ConversationBranch Branch) LoadReceiverSelection(
        IDataSession session, Guid projectId, Guid membershipId, Guid? branchId)
    {
        var project = session.Query<Project>().SingleOrDefault(item => item.Id == projectId && item.ArchivedAt == null)
            ?? throw Fail.NotFound("Conversation");
        var member = session.Query<ProjectMember>().SingleOrDefault(item => item.ProjectId == projectId && item.MembershipId == membershipId)
            ?? throw Fail.NotFound("Member");
        if (!session.QueryNoTracking<Agent>().Any(item => item.Id == member.AgentId && item.TeamId == project.TeamId && !item.Archived))
            throw Fail.NotFound("Friend");
        if (project.IsTaskConversation || member.ScopeBranchId is not null)
            throw Fail.InvalidTransition("This conversation member has a fixed receiver.");
        var branch = session.Query<ConversationBranch>().SingleOrDefault(item => item.ProjectId == projectId &&
            item.BranchId == (branchId ?? project.ActiveBranchId) && item.DeletedAt == null) ?? throw Fail.NotFound("Branch");
        return (project, member, branch);
    }

    private static ConversationReceiverView ReceiverSelectionView(IDataSession session, Project project, ProjectMember member,
        ConversationBranch branch, DateTimeOffset now, IReadOnlyList<Connector>? candidates = null, IReadOnlySet<Guid>? online = null)
    {
        candidates ??= project.ReceiversLocked
            ? session.Query<Connector>().Where(item => item.Id == member.ParticipationConnectorId).ToList()
            : ConversationReceivers.Candidates(session, member.AgentId);
        var ids = candidates.Select(item => item.Id).ToArray();
        online ??= ConversationReceivers.OnlineConnectors(session, ids, now);
        var activeTokens = session.QueryNoTracking<AccessToken>()
            .Where(token => ids.Contains(token.ConnectorId) && token.RevokedAt == null && (token.ExpiresAt == null || token.ExpiresAt > now))
            .GroupBy(token => token.ConnectorId).Select(group => new { Id = group.Key, Count = group.Count() })
            .ToDictionary(item => item.Id, item => item.Count);
        var automatic = !project.ReceiversLocked && member.ReceiverRoutingAutomatic;
        var match = automatic ? ConversationReceivers.Resolve(project, branch, candidates, online) :
            new ConversationReceivers.Match(candidates.SingleOrDefault(item => item.Id == member.ParticipationConnectorId), null);
        var connectorWorkspaces = MemberConnectorWorkspaces.MapForBranch(
            session, member, branch.BranchId, allowDefaultFallback: false);
        var currentBranchWorkspace = project.IsDirect && match.Connector is { } currentConn
            ? connectorWorkspaces.GetValueOrDefault(currentConn.Id) ?? branch.WorkspacePath ??
              (MemberConnectorWorkspaces.IsBranchWorkspaceReady(session, project, member, branch) &&
               project.Repository is { } repo && WorkspaceBindings.IsAbsolutePath(repo) ? repo : null)
            : branch.WorkspacePath ?? (project.Repository is { } r && WorkspaceBindings.IsAbsolutePath(r) ? r : null);
        return new ConversationReceiverView
        {
            MembershipId = member.MembershipId,
            Revision = member.ReceiverRoutingRevision,
            Automatic = automatic,
            ConnectorId = project.ReceiversLocked ? member.ParticipationConnectorId : match.Connector?.Id,
            Connectors = candidates.OrderBy(item => item.DisplayName ?? item.HarnessName ?? item.EntryType, StringComparer.CurrentCulture)
                .ThenBy(item => item.Id).Select(item => ReceiverEndpointProfiles.Decorate(session, item,
                    ConversationReceivers.ViewConnector(item, null, activeTokens.GetValueOrDefault(item.Id), online.Contains(item.Id)), now)).ToArray(),
            Reason = match.Reason,
            BranchWorkspacePath = currentBranchWorkspace,
            ConnectorWorkspaces = connectorWorkspaces
        };
    }
}
