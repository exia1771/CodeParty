using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Contracts.Errors;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public interface IConnectorAuthenticator
{
    Task<ExecutionPrincipal> AuthenticateAsync(string token, CancellationToken cancellationToken);

    /// <summary>
    /// Reloads the connector and credential state before idempotency replay or a command.
    /// A revoked token or connector can never replay a previously successful result.
    /// </summary>
    Task<ExecutionPrincipal> RevalidateAsync(ExecutionPrincipal principal, CancellationToken cancellationToken);
}

public sealed class ConnectorAuthenticator : IConnectorAuthenticator
{
    /// <summary>
    /// A connector's last-seen time is written at most once per window, so ordinary reads do not
    /// turn into a write per request while the desktop can still tell a Harness is connected.
    /// </summary>
    internal static readonly TimeSpan LastSeenWriteInterval = TimeSpan.FromSeconds(60);

    private readonly IDataSessionFactory sessions;
    private readonly ITokenHasher hasher;
    private readonly IClock clock;

    public ConnectorAuthenticator(IDataSessionFactory sessions, ITokenHasher hasher, IClock clock)
    {
        this.sessions = sessions;
        this.hasher = hasher;
        this.clock = clock;
    }

    public async Task<ExecutionPrincipal> AuthenticateAsync(string token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 512)
        {
            throw new BusinessException(BusinessErrorCodes.Unauthenticated, "A bearer token is required.");
        }

        var digest = hasher.Hash(token);
        var now = clock.UtcNow;
        ExecutionPrincipal principal;
        Connector connector;
        await using (var session = await sessions.BeginReadAsync(cancellationToken))
        {
            (principal, connector) = Authenticate(session, digest, now);
        }

        if (IsLastSeenStale(connector.LastSeenAt, now))
        {
            await TouchAsync(connector.Id, now, cancellationToken);
        }

        return principal;
    }

    private static (ExecutionPrincipal Principal, Connector Connector) Authenticate(IDataSession session, string digest, DateTimeOffset now)
    {
        var accessToken = session.QueryNoTracking<AccessToken>().SingleOrDefault(t => t.TokenDigest == digest);
        if (accessToken is null)
        {
            throw new BusinessException(BusinessErrorCodes.Unauthenticated, "The bearer token is not recognized.");
        }

        if (!accessToken.IsUsable(now))
        {
            throw new BusinessException(BusinessErrorCodes.TokenRevoked, "The access token is revoked or expired.");
        }

        var connector = session.QueryNoTracking<Connector>().SingleOrDefault(c => c.Id == accessToken.ConnectorId);
        if (connector is null || !connector.IsActive)
        {
            throw new BusinessException(BusinessErrorCodes.TokenRevoked, "The connector is revoked.");
        }

        var agent = session.QueryNoTracking<Agent>().SingleOrDefault(a => a.Id == connector.AgentId);
        if (agent is null || agent.Archived)
        {
            throw new BusinessException(BusinessErrorCodes.TokenRevoked, "The member is archived.");
        }

        return (Build(session, agent, connector, accessToken), connector);
    }

    private static bool IsLastSeenStale(DateTimeOffset? lastSeenAt, DateTimeOffset now) =>
        lastSeenAt is null || now - lastSeenAt.Value >= LastSeenWriteInterval;

    /// <summary>
    /// Records that the connector was seen in its own short write. It changes no version and emits
    /// no event; a busy database only skips this refresh and never fails the authenticated request.
    /// </summary>
    private async Task TouchAsync(Guid connectorId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            await using var session = await sessions.BeginWriteAsync(cancellationToken);
            var connector = session.Query<Connector>().SingleOrDefault(c => c.Id == connectorId);

            // Re-check under the write lock: a concurrent request may already have written it,
            // or the connector may have been revoked in between.
            if (connector is null || !connector.IsActive || !IsLastSeenStale(connector.LastSeenAt, now))
            {
                return;
            }

            connector.Touch(now);
            await session.SaveChangesAsync(cancellationToken);
            await session.CommitAsync(cancellationToken);
        }
        catch (BusinessException exception) when (exception.Code == BusinessErrorCodes.StorageBusy)
        {
            // The next request after the writer finishes refreshes it; the last-seen time is advisory.
        }
    }

    public async Task<ExecutionPrincipal> RevalidateAsync(ExecutionPrincipal principal, CancellationToken cancellationToken)
    {
        if (principal.IsAdmin)
        {
            return principal;
        }

        if (principal.TokenId is null || principal.ConnectorId is null)
        {
            throw new BusinessException(BusinessErrorCodes.Unauthenticated, "The connector principal is incomplete.");
        }

        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var now = clock.UtcNow;

        var accessToken = session.QueryNoTracking<AccessToken>().SingleOrDefault(t => t.Id == principal.TokenId);
        if (accessToken is null || !accessToken.IsUsable(now) || accessToken.ConnectorId != principal.ConnectorId)
        {
            throw new BusinessException(BusinessErrorCodes.TokenRevoked, "The access token is revoked or expired.");
        }

        var connector = session.QueryNoTracking<Connector>().SingleOrDefault(c => c.Id == principal.ConnectorId);
        if (connector is null || !connector.IsActive)
        {
            throw new BusinessException(BusinessErrorCodes.TokenRevoked, "The connector is revoked.");
        }

        var agent = session.QueryNoTracking<Agent>().SingleOrDefault(a => a.Id == connector.AgentId);
        if (agent is null || agent.Archived)
        {
            throw new BusinessException(BusinessErrorCodes.TokenRevoked, "The member is archived.");
        }

        return Build(session, agent, connector, accessToken);
    }

    private static ExecutionPrincipal Build(IDataSession session, Agent agent, Connector connector, AccessToken accessToken)
    {
        // An archived (deleted) conversation leaves the connector's effective scope while its
        // allowlist entry stays, so every allowlist check answers 404 and a restore needs no regrant.
        var allowlist = connector.ProjectAllowlist.ToArray();
        var archived = allowlist.Length == 0
            ? new HashSet<Guid>()
            : session.QueryNoTracking<Project>()
                .Where(project => allowlist.Contains(project.Id) && project.ArchivedAt != null)
                .Select(project => project.Id)
                .ToHashSet();

        // A task scope cannot outlive the parent's authorization. This applies to every
        // transport (including event streams and attachments), not only query service reads.
        var scopes = session.QueryNoTracking<Project>().Where(project => allowlist.Contains(project.Id) && project.GroupProjectId != null).ToList();
        if (scopes.Count > 0)
        {
            var parentIds = scopes.Select(project => project.GroupProjectId!.Value).Distinct().ToArray();
            var liveParents = session.QueryNoTracking<Project>().Where(project => parentIds.Contains(project.Id) && project.ArchivedAt == null)
                .Select(project => project.Id).ToHashSet();
            var memberships = session.QueryNoTracking<ProjectMember>().Where(member => member.AgentId == agent.Id && parentIds.Contains(member.ProjectId))
                .Select(member => member.ProjectId).ToHashSet();
            foreach (var scope in scopes)
                if (!allowlist.Contains(scope.GroupProjectId!.Value) || !liveParents.Contains(scope.GroupProjectId.Value) || !memberships.Contains(scope.GroupProjectId.Value))
                    archived.Add(scope.Id);
        }

        return new ExecutionPrincipal(
            connector.Id.ToString("D"),
            PrincipalKind.Connector,
            agent.TeamId,
            agent.Id,
            connector.Id,
            accessToken.Id,
            allowlist.Where(projectId => !archived.Contains(projectId)).ToHashSet(),
            new HashSet<string>(agent.Permissions, StringComparer.Ordinal));
    }
}
