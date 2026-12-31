using System.Collections.Concurrent;
using HarnessHub.Application.Events;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>Shared freshness markers and in-flight requests. The catalog itself stays in ReceiverModelSettings.</summary>
public sealed class ReceiverModelCatalogRefresh(IEventNotifier notifier)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);
    private sealed record Publication(Guid Instance, Guid Installation, Guid Token, string Version, bool Tiers, DateTimeOffset At);
    private readonly ConcurrentDictionary<Guid, Publication> published = new();
    private readonly ConcurrentDictionary<(Guid Connector, Guid Instance), Pending> pending = new();

    // UpdatedAt also changes on intent writes and receipt-only syncs. Neither
    // proves the receiver read its catalog, so only stamp full publications.
    internal void Published(ReceiverModelSettings row, DateTimeOffset now)
    {
        if (published.Count >= 256)
            foreach (var item in published)
                if (now - item.Value.At >= Lifetime) published.TryRemove(item);
        published[row.ConnectorId] = new(row.ReceiverInstanceId, row.InstallationId, row.AccessTokenId,
            row.CatalogVersion, row.SupportsServiceTiers, now);
    }

    internal bool IsFresh(ReceiverModelSettings? row, DateTimeOffset now) =>
        row is not null && published.TryGetValue(row.ConnectorId, out var item)
        && item.Instance == row.ReceiverInstanceId && item.Installation == row.InstallationId
        && item.Token == row.AccessTokenId && item.Version == row.CatalogVersion && item.Tiers == row.SupportsServiceTiers
        && now >= item.At && now - item.At < Lifetime;

    private sealed class Pending
    {
        public Guid Id { get; } = Guid.NewGuid();
        public TaskCompletionSource<bool?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public Task<bool?> RequestAsync(Guid connectorId, Guid instanceId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = (connectorId, instanceId);
        var created = new Pending();
        var request = pending.GetOrAdd(key, created);
        if (request == created) _ = SignalAndExpireAsync(key, request);
        return request.Completion.Task.WaitAsync(cancellationToken);
    }

    public Guid? RequestedId(Guid connectorId, Guid instanceId) =>
        pending.TryGetValue((connectorId, instanceId), out var request) ? request.Id : null;

    public void Complete(Guid connectorId, Guid instanceId, ReceiverModelCatalogRefreshReceipt receipt)
    {
        var key = (connectorId, instanceId);
        if (pending.TryGetValue(key, out var request) && request.Id == receipt.RequestId &&
            pending.TryRemove(KeyValuePair.Create(key, request)))
        {
            if (!receipt.Success && published.TryGetValue(connectorId, out var item) && item.Instance == instanceId)
                published.TryRemove(KeyValuePair.Create(connectorId, item));
            request.Completion.TrySetResult(receipt.Success);
        }
    }

    private async Task SignalAndExpireAsync((Guid Connector, Guid Instance) key, Pending request)
    {
        notifier.Notify(EventNotifier.ReceiverWorkspaceChannel, 0);
        try { await request.Completion.Task.WaitAsync(Timeout); }
        catch (TimeoutException)
        {
            if (pending.TryRemove(KeyValuePair.Create(key, request))) request.Completion.TrySetResult(null);
        }
    }
}
