using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Events;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Application.Services;

/// <summary>Trusted source-host launcher claims a branch clone and receives its one-time Connector token.</summary>
public sealed class ReceiverLaunchService(
    IDataSessionFactory sessions,
    IPrincipalAccessor accessor,
    IAccessTokenGenerator tokens,
    ITokenHasher hasher,
    IEventNotifier notifier,
    IClock clock) : IReceiverLaunchService
{
    public async Task<IReadOnlyList<ReceiverLaunchIntent>> PendingAsync(CancellationToken cancellationToken = default)
    {
        var connectorId = accessor.Current.ConnectorId
            ?? throw Fail.Forbidden("Only an authenticated receiver Connector can list clone launches.");
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var now = clock.UtcNow;
        var rows = LaunchableClaims(session, connectorId, now)
            .OrderByDescending(item => item.StartState == ReceiverLaunchStates.Pending)
            .ThenBy(item => item.CreatedAt)
            .ToList();
        if (rows.Count == 0) return Array.Empty<ReceiverLaunchIntent>();
        var agentIds = rows.Select(item => item.AgentId).Distinct().ToArray();
        var names = session.Query<Agent>()
            .Where(agent => agentIds.Contains(agent.Id))
            .ToDictionary(agent => agent.Id, agent => agent.Name);
        return rows.Select(item => new ReceiverLaunchIntent
        {
            AgentId = item.AgentId,
            Name = names.TryGetValue(item.AgentId, out var name) ? name : string.Empty,
            ProjectId = item.ProjectId,
            BranchId = item.BranchId,
            SourceAgentId = item.SourceAgentId,
            SourceMembershipId = item.SourceMembershipId,
            CloneMembershipId = item.CloneMembershipId,
            Workspace = item.LaunchWorkspace,
            HostKey = item.LaunchHostKey,
            UserRequested = item.StartState == ReceiverLaunchStates.Pending,
            ExpiresAt = item.StartState is ReceiverLaunchStates.Starting or ReceiverLaunchStates.Ready
                || item.StartDetail == "source_receiver_stopped" ? null : item.LaunchExpiresAt,
            CreatedAt = item.CreatedAt
        }).ToArray();
    }

    public async Task<ReceiverLaunchClaimResult> ClaimAsync(ReceiverLaunchClaim command, CancellationToken cancellationToken = default)
    {
        if (command is null || command.AgentId == Guid.Empty)
            throw Fail.Validation("agent_id is required.", "agent_id");
        var sourceInstanceId = command.SourceReceiverInstanceId ?? Guid.Empty;
        var cloneInstanceId = command.CloneReceiverInstanceId ?? Guid.Empty;
        if (sourceInstanceId == Guid.Empty || cloneInstanceId == Guid.Empty || sourceInstanceId == cloneInstanceId)
            throw Fail.Validation("Distinct source_receiver_instance_id and clone_receiver_instance_id values are required.",
                "clone_receiver_instance_id");
        var connectorId = accessor.Current.ConnectorId
            ?? throw Fail.Forbidden("Only an authenticated receiver Connector can claim a clone launch.");

        await using var session = await sessions.BeginWriteAsync(cancellationToken);
        var now = clock.UtcNow;
        var clone = session.Query<FriendCloneState>().SingleOrDefault(item => item.AgentId == command.AgentId)
            ?? throw Fail.NotFound("Clone");
        if (clone.SourceConnectorId != connectorId)
            throw Fail.Forbidden("Only the source friend's Receiver host may claim this clone.");
        if (clone.StartState is (ReceiverLaunchStates.Pending or ReceiverLaunchStates.Failed)
            && clone.StartDetail != "source_receiver_stopped"
            && clone.LaunchExpiresAt is { } expires && expires <= now)
            throw new BusinessException(BusinessErrorCodes.InteractionClosed, "The clone launch intent expired.");
        if (clone.ClaimedByInstanceId == cloneInstanceId
            || !LaunchableClaims(session, connectorId, now).Any(item => item.AgentId == clone.AgentId))
            throw new BusinessException(BusinessErrorCodes.VersionConflict, "The clone launch is already claimed.");
        var sourceLease = session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == clone.SourceConnectorId);
        if (sourceLease?.IsHeldBy(sourceInstanceId, now) != true)
            throw new BusinessException(BusinessErrorCodes.ReceiverConflict,
                "The source receiver instance does not hold the source connector lease.");
        if (Guid.TryParse(clone.LaunchHostKey, out var expectedHost) && sourceLease.InstallationId != expectedHost)
            throw Fail.Forbidden("This launcher is not on the source receiver host.");

        clone.Claim(cloneInstanceId, now);
        RevokePreviousAttempt(session, clone.CloneConnectorId, now);
        var plaintext = tokens.CreateToken();
        var token = AccessToken.Create(Guid.NewGuid(), clone.CloneConnectorId, hasher.Hash(plaintext), now.AddDays(30));
        session.Add(token);
        var emitted = Emit(session, clone, ReceiverLaunchStates.Starting, null, command.AgentId, now, "clone claimed");
        await session.SaveChangesAsync(cancellationToken);
        await session.CommitAsync(cancellationToken);
        notifier.Notify(clone.ProjectId, emitted.Seq);
        return new()
        {
            AgentId = clone.AgentId,
            ConnectorId = clone.CloneConnectorId,
            MembershipId = clone.CloneMembershipId,
            BranchId = clone.BranchId,
            Workspace = clone.LaunchWorkspace,
            AccessToken = plaintext,
            ExpiresAt = token.ExpiresAt ?? now.AddDays(30)
        };
    }

    public async Task ReportStateAsync(ReceiverLaunchStateReport report, CancellationToken cancellationToken = default)
    {
        if (report is null || report.AgentId == Guid.Empty || report.ReceiverInstanceId == Guid.Empty)
            throw Fail.Validation("agent_id and receiver_instance_id are required.", "agent_id");
        if (report.State is not (ReceiverLaunchStates.Starting or ReceiverLaunchStates.Ready or ReceiverLaunchStates.Failed))
            throw Fail.Validation("state must be starting, ready or failed.", "state");
        if (report.Detail is { Length: > 1000 })
            throw Fail.Validation("detail is at most 1000 characters.", "detail");
        var connectorId = accessor.Current.ConnectorId
            ?? throw Fail.Forbidden("Only the clone Connector can report launch state.");

        await using var session = await sessions.BeginWriteAsync(cancellationToken);
        var clone = session.Query<FriendCloneState>().SingleOrDefault(item => item.AgentId == report.AgentId)
            ?? throw Fail.NotFound("Clone");
        if (clone.CloneConnectorId != connectorId)
            throw Fail.Forbidden("Only the clone Connector can report launch state.");
        if (clone.ClaimedByInstanceId != report.ReceiverInstanceId
            || clone.StartState is not (ReceiverLaunchStates.Starting or ReceiverLaunchStates.Ready))
            throw new BusinessException(BusinessErrorCodes.ReceiverConflict, "The receiver instance does not own this launch.");
        if (report.State == ReceiverLaunchStates.Ready)
        {
            var lease = session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
            if (lease?.IsHeldBy(report.ReceiverInstanceId, clock.UtcNow) != true)
                throw new BusinessException(BusinessErrorCodes.ReceiverConflict,
                    "The clone receiver instance does not hold an active lease.");
            if (clone.StartState == ReceiverLaunchStates.Ready && clone.StartDetail == report.Detail)
                return;
        }
        var now = clock.UtcNow;
        clone.SetStartState(report.State, report.Detail, now);
        if (report.State == ReceiverLaunchStates.Failed)
            RevokePreviousAttempt(session, connectorId, now);
        var emitted = Emit(session, clone, report.State, report.Detail, report.AgentId, now, "receiver launch state");
        await session.SaveChangesAsync(cancellationToken);
        await session.CommitAsync(cancellationToken);
        notifier.Notify(clone.ProjectId, emitted.Seq);
    }

    private static IQueryable<FriendCloneState> LaunchableClaims(IDataSession session, Guid sourceConnectorId, DateTimeOffset now)
    {
        var activeLeases = session.Query<ReceiverLease>().Where(lease => lease.LeaseExpiresAt > now);
        // A ready clone can outlive its supervisor. Wait for the child's own lease
        // to end before launching it again. Graceful supervisor shutdowns also
        // remain recoverable after the original launch window has expired.
        return session.Query<FriendCloneState>().Where(item => item.SourceConnectorId == sourceConnectorId
            && item.StartDetail != "scope_ended"
            && !activeLeases.Any(lease => lease.ConnectorId == item.CloneConnectorId)
            && (item.StartState == ReceiverLaunchStates.Ready
                || (item.StartState == ReceiverLaunchStates.Failed && item.StartDetail == "source_receiver_stopped")
                || ((item.StartState == ReceiverLaunchStates.Pending || item.StartState == ReceiverLaunchStates.Failed)
                    && (item.LaunchExpiresAt == null || item.LaunchExpiresAt > now))
                || (item.StartState == ReceiverLaunchStates.Starting && item.LaunchExpiresAt <= now)));
    }

    internal static bool TryRequestCloneReconnect(CommandContext context, ProjectMember member, Guid branchId)
    {
        if (member.ScopeBranchId != branchId) return false;
        var clone = context.Session.Query<FriendCloneState>().SingleOrDefault(item => item.ProjectId == member.ProjectId
            && item.BranchId == branchId && item.CloneMembershipId == member.MembershipId && item.AgentId == member.AgentId);
        if (clone is null) return false;
        if (clone.StartDetail == "scope_ended" || clone.CloneConnectorId != member.ParticipationConnectorId)
            throw Fail.NotFound("Clone");
        if (context.Session.Query<ReceiverLease>().Any(lease => lease.ConnectorId == clone.CloneConnectorId
            && lease.LeaseExpiresAt > context.Now)) return false;
        if (!context.Session.Query<Connector>().Any(connector => connector.Id == clone.SourceConnectorId && connector.RevokedAt == null))
            throw new BusinessException(BusinessErrorCodes.UnsupportedCapability, "The clone's source receiver connector is no longer available.");

        // An existing unexpired claim owns the launch until it reports a result.
        if (clone.StartState is (ReceiverLaunchStates.Pending or ReceiverLaunchStates.Starting) && clone.LaunchExpiresAt > context.Now)
            return true;
        clone.RequestReconnect(context.Now);
        RevokePreviousAttempt(context.Session, clone.CloneConnectorId, context.Now);
        context.Emit("receiver.clone_state_changed", clone.AgentId, null, new
        {
            project_id = clone.ProjectId,
            agent_id = clone.AgentId,
            membership_id = clone.CloneMembershipId,
            branch_id = clone.BranchId,
            start_state = clone.StartState,
            start_detail = clone.StartDetail
        });
        return true;
    }

    internal static void RevokePreviousAttempt(IDataSession session, Guid connectorId, DateTimeOffset now)
    {
        foreach (var token in session.Query<AccessToken>()
                     .Where(item => item.ConnectorId == connectorId && item.RevokedAt == null).ToList())
            token.Revoke(now);
        var lease = session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
        if (lease is not null)
            session.Remove(lease);
    }

    private static EventRecord Emit(IDataSession session, FriendCloneState clone, string state, string? detail,
        Guid agentId, DateTimeOffset now, string reason)
    {
        var payload = new
        {
            project_id = clone.ProjectId,
            agent_id = agentId,
            membership_id = clone.CloneMembershipId,
            branch_id = clone.BranchId,
            start_state = state,
            start_detail = detail,
            attempt = 1,
            reason
        };
        var record = EventRecord.Create(Guid.NewGuid(), clone.ProjectId, "receiver.clone_state_changed",
            clone.AgentId, null, JsonSerializer.Serialize(payload, HarnessJson.Options), Guid.NewGuid(), now);
        session.Add(record);
        return record;
    }
}
