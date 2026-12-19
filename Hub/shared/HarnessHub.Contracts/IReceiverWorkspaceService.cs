using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts;

/// <summary>Read-only native workspace intents for the current selected receiver; no conversation history.</summary>
public interface IReceiverWorkspaceService
{
    Task<ReceiverWorkspaceIntentsView> GetAsync(Guid receiverInstanceId, CancellationToken cancellationToken = default);
    /// <summary>Complete current state on connection and after control changes; reconnect reads current state, not event history.</summary>
    IAsyncEnumerable<ReceiverWorkspaceEvent> ReadAsync(Guid receiverInstanceId, bool includeInboxWake,
        CancellationToken cancellationToken = default);
    IAsyncEnumerable<ReceiverWorkspaceEvent> ReadAsync(Guid receiverInstanceId, bool includeInboxWake, bool includeNativePrewarm,
        CancellationToken cancellationToken = default);
}

public abstract record ReceiverWorkspaceEvent
{
    public sealed record Intents(ReceiverWorkspaceIntentsView View) : ReceiverWorkspaceEvent;
    public sealed record NativePrewarm(Guid ProjectId, Guid MembershipId, Guid BranchId) : ReceiverWorkspaceEvent;
    public sealed record InboxWake(Guid ProjectId) : ReceiverWorkspaceEvent;
}
