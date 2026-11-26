using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>
/// POST /api/v1/receivers/announce (docs/contracts/receiver-discovery.md §3). Not a command:
/// no idempotency key, no command row and no project event. HTTP only, never an MCP tool.
/// </summary>
public interface IReceiverDiscoveryService
{
    /// <summary>Accepts only a receiver credential; a connector access token is UNAUTHENTICATED.</summary>
    Task<ExecutionPrincipal> AuthenticateAsync(string credential, CancellationToken cancellationToken);

    /// <summary>Runs for the receiver-credential principal pushed by the transport.</summary>
    Task<ReceiverAnnounceResult> AnnounceAsync(ReceiverAnnounceCommand command, CancellationToken cancellationToken);
}

public sealed class ReceiverDiscoveryService : IReceiverDiscoveryService
{
    private readonly IDataSessionFactory sessions;
    private readonly IPrincipalAccessor accessor;
    private readonly ITokenHasher hasher;
    private readonly IClock clock;

    public ReceiverDiscoveryService(
        IDataSessionFactory sessions,
        IPrincipalAccessor accessor,
        ITokenHasher hasher,
        IClock clock)
    {
        this.sessions = sessions;
        this.accessor = accessor;
        this.hasher = hasher;
        this.clock = clock;
    }

    public async Task<ExecutionPrincipal> AuthenticateAsync(string credential, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(credential) || credential.Length > 512)
        {
            throw new BusinessException(BusinessErrorCodes.Unauthenticated, "A receiver credential is required.");
        }

        var digest = hasher.Hash(credential);
        await using var session = await sessions.BeginReadAsync(cancellationToken);

        // Only receiver_credentials is consulted: an access token is simply not recognized here.
        var record = session.QueryNoTracking<ReceiverCredential>().SingleOrDefault(item => item.TokenDigest == digest)
            ?? throw new BusinessException(BusinessErrorCodes.Unauthenticated, "The receiver credential is not recognized.");
        if (!record.IsActive)
        {
            throw new BusinessException(BusinessErrorCodes.TokenRevoked, "The receiver credential is revoked.");
        }

        return ForCredential(record);
    }

    public async Task<ReceiverAnnounceResult> AnnounceAsync(ReceiverAnnounceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var principal = accessor.Current;
        if (principal.Kind != PrincipalKind.ReceiverCredential || principal.TokenId is not { } credentialId)
        {
            throw new BusinessException(BusinessErrorCodes.Unauthenticated, "Announce requires a receiver credential.");
        }

        var proposedToken = DiscoveryValidation.ProposedToken(command.ProposedToken);
        var announcement = DiscoveryValidation.Announcement(command, hasher.Hash(proposedToken));

        await using var session = await sessions.BeginWriteAsync(cancellationToken);
        var now = clock.UtcNow;

        // Authentication ran in its own session; a revocation that landed since then wins.
        var credential = session.Query<ReceiverCredential>().SingleOrDefault(item => item.Id == credentialId);
        if (credential is null || !credential.IsActive)
        {
            throw new BusinessException(BusinessErrorCodes.TokenRevoked, "The receiver credential is revoked.");
        }

        // One secret must never be both a credential and an access token.
        if (session.Query<ReceiverCredential>().Any(item => item.TokenDigest == announcement.ProposedTokenDigest))
        {
            throw Fail.Validation("proposed_token must not be a receiver credential.", "proposed_token");
        }

        var record = session.Query<DiscoveredReceiver>()
            .SingleOrDefault(item => item.CredentialId == credential.Id && item.InstallationId == command.InstallationId);

        if (record is null)
        {
            var open = session.Query<DiscoveredReceiver>().Count(item =>
                item.TeamId == credential.TeamId &&
                (item.Status == ReceiverDiscoveryRules.Pending || item.Status == ReceiverDiscoveryRules.Dismissed));
            if (open >= ReceiverDiscoveryRules.MaxOpenDiscoveriesPerTeam)
            {
                throw new BusinessException(
                    BusinessErrorCodes.RateLimited,
                    $"The team already has {ReceiverDiscoveryRules.MaxOpenDiscoveriesPerTeam} receivers waiting; accept or dismiss some first.",
                    retryable: true);
            }

            record = DiscoveredReceiver.Create(
                Guid.NewGuid(),
                credential.TeamId,
                credential.Id,
                command.InstallationId,
                announcement,
                now);
            session.Add(record);
        }
        else if (record.IsOpen)
        {
            record.Refresh(announcement, now);
        }
        else if (IsBindingActive(session, record))
        {
            if (!string.Equals(record.ProposedTokenDigest, announcement.ProposedTokenDigest, StringComparison.Ordinal))
            {
                throw new BusinessException(
                    BusinessErrorCodes.DiscoveryConflict,
                    "This receiver was already added as a friend with a different token; remove the friend or revoke its access to announce again.");
            }

            record.Seen(now);
        }
        else
        {
            // The friend was deleted or its connector revoked: a running receiver is a candidate again.
            record.Reopen(announcement, now);
        }

        credential.MarkUsed(now);
        await session.SaveChangesAsync(cancellationToken);
        await session.CommitAsync(cancellationToken);

        return new ReceiverAnnounceResult
        {
            DiscoveryId = record.Id,
            Status = record.Status,
            AgentId = record.AgentId,
            ConnectorId = record.ConnectorId,
            PollAfterMs = record.Status switch
            {
                ReceiverDiscoveryRules.Pending => ReceiverDiscoveryRules.PendingPollMilliseconds,
                ReceiverDiscoveryRules.Dismissed => ReceiverDiscoveryRules.DismissedPollMilliseconds,
                _ => null
            }
        };
    }

    private static bool IsBindingActive(IDataSession session, DiscoveredReceiver record)
    {
        if (record.ConnectorId is not { } connectorId || record.AgentId is not { } agentId)
        {
            return false;
        }

        var connector = session.Query<Connector>().SingleOrDefault(item => item.Id == connectorId);
        var agent = session.Query<Agent>().SingleOrDefault(item => item.Id == agentId);
        return connector is { RevokedAt: null } && agent is { Archived: false };
    }

    private static ExecutionPrincipal ForCredential(ReceiverCredential credential)
    {
        // TokenId carries the credential id; ConnectorId stays null, so the command pipeline's
        // revalidation rejects this principal everywhere else.
        return new ExecutionPrincipal(
            "receiver-credential:" + credential.Id.ToString("D"),
            PrincipalKind.ReceiverCredential,
            credential.TeamId,
            AgentId: null,
            ConnectorId: null,
            TokenId: credential.Id,
            new HashSet<Guid>(),
            new HashSet<string>(StringComparer.Ordinal));
    }
}
