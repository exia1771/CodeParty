using System.Threading.Channels;

namespace HarnessHub.Application.Events;

/// <summary>Coalesced, ephemeral wakeups for live receivers. The inbox remains the durable delivery source.</summary>
public sealed class ReceiverInboxNotifier
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, HashSet<Subscription>> subscribers = new();

    public readonly record struct Prewarm(Guid ProjectId, Guid MembershipId, long Revision, Guid BranchId);
    private int prewarmSubscribers;
    public bool HasPrewarmSubscribers { get { lock (gate) return prewarmSubscribers != 0; } }

    public Subscription Subscribe(Guid connectorId, bool inboxWake = true, bool nativePrewarm = false)
    {
        lock (gate)
        {
            if (!subscribers.TryGetValue(connectorId, out var group))
            {
                group = new();
                subscribers.Add(connectorId, group);
            }
            var subscription = new Subscription(this, connectorId, inboxWake, nativePrewarm);
            if (nativePrewarm) prewarmSubscribers++;
            group.Add(subscription);
            return subscription;
        }
    }

    public void Notify(Guid connectorId, Guid projectId)
    {
        lock (gate)
        {
            if (!subscribers.TryGetValue(connectorId, out var group)) return;
            foreach (var subscription in group) subscription.Add(projectId);
        }
    }

    public void NotifyPrewarm(Guid connectorId, Guid projectId, Guid membershipId, long revision, Guid[] branches)
    {
        lock (gate)
        {
            if (!subscribers.TryGetValue(connectorId, out var group)) return;
            foreach (var subscription in group)
                foreach (var branchId in branches)
                    subscription.Add(new Prewarm(projectId, membershipId, revision, branchId));
        }
    }

    public sealed class Subscription(ReceiverInboxNotifier owner, Guid connectorId, bool inboxWake, bool nativePrewarm) : IDisposable
    {
        private const int Capacity = 256;
        private readonly HashSet<Guid> projects = new();
        private readonly HashSet<Prewarm> hints = new();
        private readonly Channel<byte> signal = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = true
        });

        public ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken) => signal.Reader.WaitToReadAsync(cancellationToken);

        internal void Add(Guid projectId)
        {
            if (inboxWake && projects.Count < Capacity && projects.Add(projectId)) signal.Writer.TryWrite(0);
        }

        internal void Add(Prewarm hint)
        {
            if (nativePrewarm && hints.Count < Capacity && hints.Add(hint)) signal.Writer.TryWrite(0);
        }

        public (Guid[] Projects, Prewarm[] Hints) Drain()
        {
            lock (owner.gate)
            {
                signal.Reader.TryRead(out _);
                var pending = (projects.ToArray(), hints.ToArray());
                projects.Clear();
                hints.Clear();
                return pending;
            }
        }

        public void Dispose()
        {
            lock (owner.gate)
            {
                if (owner.subscribers.TryGetValue(connectorId, out var group))
                {
                    if (group.Remove(this) && nativePrewarm) owner.prewarmSubscribers--;
                    if (group.Count == 0) owner.subscribers.Remove(connectorId);
                }
                projects.Clear();
                hints.Clear();
                signal.Writer.TryComplete();
            }
        }
    }
}
