using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Membership;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Domain;

namespace HarnessHub.Application.Events;

/// <summary>
/// Replays persisted project events. A bounded in-memory signal reduces latency, while the
/// database query and a fallback poll guarantee no event is skipped.
/// </summary>
public sealed class ProjectEventStreamService : IEventStreamService
{
    private readonly IDataSessionFactory sessions;
    private readonly IPrincipalAccessor accessor;
    private readonly IConnectorAuthenticator authenticator;
    private readonly IEventNotifier notifier;
    private readonly HarnessHubServerOptions options;

    public ProjectEventStreamService(
        IDataSessionFactory sessions,
        IPrincipalAccessor accessor,
        IConnectorAuthenticator authenticator,
        IEventNotifier notifier,
        HarnessHubServerOptions options)
    {
        this.sessions = sessions;
        this.accessor = accessor;
        this.authenticator = authenticator;
        this.notifier = notifier;
        this.options = options;
    }

    public async IAsyncEnumerable<ProjectEventView> ReadAsync(
        Guid projectId,
        long after,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (after < 0)
        {
            throw new BusinessException(BusinessErrorCodes.InvalidCursor, "after must be non-negative.");
        }

        var initial = accessor.Current;
        if (!initial.CanAccess(projectId))
        {
            throw Fail.NotFound("Project");
        }

        await using (var probe = await sessions.BeginReadAsync(cancellationToken))
        {
            if (!probe.QueryNoTracking<Project>().Any(project => project.Id == projectId && project.ArchivedAt == null))
            {
                throw Fail.NotFound("Project");
            }
        }

        using var subscription = notifier.Subscribe(projectId);
        var cursor = after;

        while (!cancellationToken.IsCancellationRequested)
        {
            // Revalidate the connector on every poll: a revoked token must close the stream.
            var principal = await authenticator.RevalidateAsync(accessor.Current, cancellationToken);
            if (!principal.CanAccess(projectId))
            {
                throw Fail.NotFound("Project");
            }

            List<EventRecord> batch;
            await using (var session = await sessions.BeginReadAsync(cancellationToken))
            {
                if (!principal.IsAdmin &&
                    !ProjectMembership.IsMember(session, projectId, principal.AgentId))
                {
                    throw Fail.NotFound("Project");
                }

                batch = session.QueryNoTracking<EventRecord>()
                    .Where(record => record.ProjectId == projectId && record.Seq > cursor)
                    .OrderBy(record => record.Seq)
                    .Take(Math.Max(1, options.EventBatchSize))
                    .ToList();

                // Archiving closes the stream once its final events are delivered. Connectors
                // already lost the project from their scope in the revalidation above.
                if (batch.Count == 0 &&
                    session.QueryNoTracking<Project>().Any(project => project.Id == projectId && project.ArchivedAt != null))
                {
                    throw Fail.NotFound("Project");
                }
            }

            if (batch.Count > 0)
            {
                foreach (var record in batch)
                {
                    yield return Map(record);
                }

                cursor = batch[^1].Seq;
                continue;
            }

            try
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                wait.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(100, options.EventPollMilliseconds)));
                await subscription.Reader.ReadAsync(wait.Token);
                while (subscription.Reader.TryRead(out _))
                {
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Timeout: fall back to the database poll.
            }
            catch (ChannelClosedException)
            {
                // Subscription disposal races with shutdown.
            }
        }
    }

    private static ProjectEventView Map(EventRecord record)
    {
        JsonElement payload;
        try
        {
            using var document = JsonDocument.Parse(record.PayloadJson);
            payload = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            using var empty = JsonDocument.Parse("{}");
            payload = empty.RootElement.Clone();
        }

        return new ProjectEventView
        {
            Seq = record.Seq,
            EventId = record.EventId,
            ProjectId = record.ProjectId,
            Type = record.Type,
            EntityId = record.EntityId,
            EntityVersion = record.EntityVersion,
            Payload = payload,
            CreatedAt = record.CreatedAt
        };
    }
}
