using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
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
        executor.ExecuteAdminAsync("admin.conversation_receiver.set", projectId, options, command, context =>
        {
            context.RequireAdmin();
            var (project, member, branch) = LoadReceiverSelection(context.Session, projectId, command.MembershipId, command.BranchId);
            ConversationReceivers.RequireUnlocked(project);
            if (member.ReceiverRoutingRevision != command.ExpectedRevision)
                throw new BusinessException(BusinessErrorCodes.VersionConflict, "接收端设置已更新，请重新打开后再选择。",
                    new Dictionary<string, object?> { ["latest_version"] = member.ReceiverRoutingRevision });
            if (command.Automatic == (command.ConnectorId is not null))
                throw Fail.Validation("Choose automatic routing or specify one receiver.", "connector_id");

            var candidates = ConversationReceivers.Candidates(context.Session, member.AgentId);
            var online = ConversationReceivers.OnlineConnectors(context.Session, candidates.Select(item => item.Id).ToArray(), context.Now);
            var match = command.Automatic ? ConversationReceivers.Resolve(project, branch, candidates, online) :
                new ConversationReceivers.Match(candidates.SingleOrDefault(connector => connector.Id == command.ConnectorId)
                    ?? throw Fail.Validation("Select an active receiver belonging to this friend.", "connector_id"), null);
            var changed = ConversationReceivers.UseConnector(context, project, member, match.Connector, branch.BranchId);
            if (changed || member.ReceiverRoutingAutomatic != command.Automatic)
            {
                member.ConfigureReceiverRouting(command.Automatic);
                ConversationReceivers.EmitChanged(context, member);
            }
            return Task.FromResult(ReceiverSelectionView(context.Session, project, member, branch, context.Now, candidates, online));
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
        return new ConversationReceiverView
        {
            MembershipId = member.MembershipId,
            Revision = member.ReceiverRoutingRevision,
            Automatic = automatic,
            ConnectorId = project.ReceiversLocked ? member.ParticipationConnectorId : match.Connector?.Id,
            Connectors = candidates.OrderBy(item => item.DisplayName ?? item.HarnessName ?? item.EntryType, StringComparer.CurrentCulture)
                .ThenBy(item => item.Id).Select(item => ReceiverEndpointProfiles.Decorate(session, item,
                    ConversationReceivers.ViewConnector(item, null, activeTokens.GetValueOrDefault(item.Id), online.Contains(item.Id)), now)).ToArray(),
            Reason = match.Reason
        };
    }
}
