using HarnessHub.Application.Errors;
using HarnessHub.Application.Membership;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Sessions;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class CommandService
{
    /// <summary>
    /// session_tasks.set (session-tasks.md §3): the harness of the member's selected connector declares, switches or
    /// ends the current task of its own session (the branch its session is bound to). No event is written.
    /// </summary>
    public Task<CommandResult<SessionTaskSetResult>> SetSessionTaskAsync(Guid projectId, SetSessionTaskCommand command,
        CommandOptions options, CancellationToken cancellationToken = default)
    {
        var declaration = SessionTasks.Validate(command);
        return executor.ExecuteAsync(
            CommandOperations.SessionTasksSet,
            projectId,
            options,
            command,
            async context =>
            {
                if (context.Principal.IsAdmin || context.Principal.AgentId is not { } agentId ||
                    context.Principal.ConnectorId is not { } connectorId)
                    throw Fail.Forbidden("Only a member's harness may declare its session task.");
                ProjectMembership.RequireActorMember(context, projectId);
                var project = LoadProject(context);
                var member = context.Session.Query<ProjectMember>()
                    .Single(item => item.ProjectId == projectId && item.AgentId == agentId);
                if (member.ParticipationConnectorId != connectorId)
                    throw Fail.Forbidden("Only the member's selected connector may declare its session task.");
                var branchId = BranchSessions.BaseBranch(member, project);
                return await SessionTasks.DeclareAsync(context.Session, member, branchId, declaration, context.Now, cancellationToken);
            },
            cancellationToken: cancellationToken);
    }
}
