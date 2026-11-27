using System.Collections.Concurrent;
using HarnessHub.Application.Events;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Application.Services;

/// <summary>A short-lived refresh request for a specific receiver lease in this Hub instance.</summary>
public sealed class ReceiverModelCatalogRefresh(IEventNotifier notifier)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private readonly ConcurrentDictionary<(Guid Connector, Guid Instance), Pending> pending = new();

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
            request.Completion.TrySetResult(receipt.Success);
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
