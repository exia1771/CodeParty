using HarnessHub.Application.Errors;
using HarnessHub.Application.Membership;
using HarnessHub.Application.Security;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Security;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class CommandService
{
    /// <summary>Friend-side branch clone: the caller must be visible in the target branch.</summary>
    public Task<CommandResult<FriendCloneResult>> CreateFriendCloneAsync(
        Guid projectId,
        CreateFriendCloneCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAsync(
            "friends.clone.create",
            projectId,
            options,
            command,
            context =>
            {
                var (agentId, connectorId) = RequireConnector(context, "Only a connected Harness can clone a friend.");
                context.RequirePermission(PermissionNames.MessagesSend);
                var project = LoadProject(context);
                if (project.BranchRevision != command.ExpectedBranchRevision)
                    throw ConversationBranches.Conflict(project, "The branch changed before the clone was created.");
                if (context.Branch is { } sourceBranch && sourceBranch != command.BranchId)
                    throw ConversationBranches.Conflict(project, "A harness clones only inside the branch of its source event.");
                var branch = context.Session.Query<ConversationBranch>().SingleOrDefault(item =>
                    item.ProjectId == projectId && item.BranchId == command.BranchId && item.DeletedAt == null)
                    ?? throw Fail.NotFound("Conversation branch");

                var caller = context.Session.Query<ProjectMember>().SingleOrDefault(item =>
                    item.ProjectId == projectId && item.AgentId == agentId)
                    ?? throw Fail.Forbidden("The caller is not a member of this conversation.");
                if (caller.ScopeBranchId is { } callerScope && callerScope != branch.BranchId)
                    throw Fail.NotFound("Conversation branch");
                if (command.MembershipId is { } supplied && supplied != caller.MembershipId)
                    throw Fail.Validation("membership_id must identify the calling receiver.", "membership_id");

                var sourceMember = context.Session.Query<ProjectMember>().SingleOrDefault(item =>
                    item.ProjectId == projectId && item.MembershipId == command.SourceMembershipId)
                    ?? throw Fail.NotFound("Membership");
                var source = context.Session.Query<Agent>().SingleOrDefault(item => item.Id == sourceMember.AgentId && !item.Archived)
                    ?? throw Fail.NotFound("Member");
                if (sourceMember.ScopeBranchId is { } sourceScope && sourceScope != branch.BranchId)
                    throw Fail.NotFound("Member");

                var created = FriendCloneCreator.Create(context.Session, project, branch, sourceMember, source,
                    command, context.Principal.PrincipalId, context.Now);

                context.Emit("project.member_added", created.Agent.Id, project.Version,
                    new { agent_id = created.Agent.Id, membership_id = created.Member.MembershipId, branch_id = branch.BranchId });
                context.Emit("receiver.clone_state_changed", created.Agent.Id, 1,
                    new
                    {
                        project_id = projectId,
                        agent_id = created.Agent.Id,
                        membership_id = created.Member.MembershipId,
                        branch_id = branch.BranchId,
                        start_state = created.State.StartState,
                        start_detail = (string?)null,
                        source_connector_id = connectorId
                    });

                return Task.FromResult(new FriendCloneResult
                {
                    AgentId = created.Agent.Id,
                    MembershipId = created.Member.MembershipId,
                    ConnectorId = created.Connector.Id,
                    Name = created.Agent.Name,
                    ScopeBranchId = branch.BranchId,
                    SourceAgentId = source.Id,
                    StartState = created.State.StartState,
                    StartDetail = null
                });
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                RequireConnector(context, "Only a connected Harness can clone a friend.");
                context.RequirePermission(PermissionNames.MessagesSend);
                ProjectMembership.RequireActorMember(context, projectId);
                return Task.CompletedTask;
            });
    }
}
