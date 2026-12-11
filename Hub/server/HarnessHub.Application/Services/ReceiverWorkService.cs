using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Membership;
using HarnessHub.Application.Security;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>
/// receivers.work sync (docs/contracts/receiver-work.md §3): the selected receiver of a route replaces
/// its desktop-only work snapshot. No event is written and nothing is ever returned to a harness.
/// </summary>
public sealed class ReceiverWorkService(IDataSessionFactory sessions, IPrincipalAccessor accessor,
    IConnectorAuthenticator authenticator, IClock clock) : IReceiverWorkService
{
    public async Task<ReceiverWorkSyncResult> SyncAsync(Guid projectId, ReceiverWorkSyncCommand command,
        CancellationToken cancellationToken = default)
    {
        var principal = await authenticator.RevalidateAsync(accessor.Current, cancellationToken);
        if (principal.IsAdmin || principal.ConnectorId is not { } connectorId || principal.AgentId is null)
            throw Fail.Forbidden("Only the selected receiver connector may synchronize work snapshots.");
        if (!principal.CanAccess(projectId)) throw Fail.NotFound("Project");
        ReceiverWorkRules.ValidateCommand(command);

        await using var session = await sessions.BeginWriteAsync(cancellationToken);
        var context = new CommandContext(session, principal, projectId, clock.UtcNow, Guid.NewGuid(), "req-" + Guid.NewGuid().ToString("N"));
        ProjectMembership.RequireActorMember(context, projectId);
        // branch-sessions.md §8: the snapshot belongs to the branch session named by branch_id (omitted = base session).
        var (member, _, branchId) = ReceiverTurnControls.RequireIdentity(context, command.MembershipId, connectorId,
            command.ReceiverInstanceId, command.Generation, command.BranchId);
        if (member.AgentId != principal.AgentId) throw Fail.Forbidden("The work route belongs to another member.");
        _ = session.Query<Project>().SingleOrDefault(row => row.Id == projectId && row.ArchivedAt == null)
            ?? throw Fail.NotFound("Project");

        var row = session.Query<ReceiverWorkState>()
            .SingleOrDefault(item => item.ProjectId == projectId && item.MembershipId == member.MembershipId && item.BranchId == branchId);
        // Revisions are ordered within one stream: the same receiver instance, generation and native
        // session. A new session_key, or a restarted receiver whose counter starts over, replaces it.
        if (row is not null && row.SameStream(connectorId, command.ReceiverInstanceId, command.Generation, command.SessionKey) &&
            command.Revision <= row.Revision)
            return new ReceiverWorkSyncResult { Accepted = false, Revision = row.Revision };

        var showThoughts = session.Query<Agent>().Where(agent => agent.Id == member.AgentId).Select(agent => agent.ShowThoughts).Single();
        var snapshot = showThoughts ? command.Snapshot : ReceiverWorkRules.WithoutThoughtText(command.Snapshot, out _);
        // receiver-background-tasks.md §4: tasks become separate history rows, never part of the stored snapshot.
        snapshot = snapshot with { BackgroundTasks = null };
        ReceiverWorkRules.StoreBackgroundTasks(session, member, branchId, connectorId, command, context.Now);
        // session-tasks.md §4: infer task boundaries from plan changes (declared tasks only collect the plan).
        var task = await SessionTasks.ObserveAsync(session, member, branchId, command.SessionKey, command.Snapshot, context.Now, cancellationToken);
        TimelineActivities.Observe(session, member, branchId, connectorId, command, row, task, context.Now);
        if (row is null)
        {
            row = ReceiverWorkState.Create(projectId, member.AgentId, member.MembershipId, branchId);
            session.Add(row);
        }
        row.Replace(connectorId, command.ReceiverInstanceId, command.Generation, command.SessionKey, command.Revision,
            ReceiverWorkRules.Serialize(snapshot), context.Now);
        await session.SaveChangesAsync(cancellationToken);
        await session.CommitAsync(cancellationToken);
        return new ReceiverWorkSyncResult { Accepted = true, Revision = command.Revision };
    }
}
