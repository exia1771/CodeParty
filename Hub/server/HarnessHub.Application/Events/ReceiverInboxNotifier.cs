using System.Threading.Channels;

namespace HarnessHub.Application.Events;

/// <summary>Signals committed inbox deliveries to a live receiver. The inbox remains the durable source.</summary>
public sealed class ReceiverInboxNotifier
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, HashSet<Subscription>> subscribers = new();

    public Subscription Subscribe(Guid connectorId)
    {
        lock (gate)
        {
            if (!subscribers.TryGetValue(connectorId, out var group))
            {
                group = new();
                subscribers.Add(connectorId, group);
            }
            var subscription = new Subscription(this, connectorId);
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

    public sealed class Subscription(ReceiverInboxNotifier owner, Guid connectorId) : IDisposable
    {
        private const int Capacity = 256;
        private readonly HashSet<Guid> projects = new();
        private readonly Channel<byte> signal = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = true
        });

        public ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken) => signal.Reader.WaitToReadAsync(cancellationToken);

        internal void Add(Guid projectId)
        {
            if (projects.Count < Capacity && projects.Add(projectId)) signal.Writer.TryWrite(0);
        }

        public Guid[] Drain()
        {
            lock (owner.gate)
            {
                signal.Reader.TryRead(out _);
                var pending = projects.ToArray();
                projects.Clear();
                return pending;
            }
        }

        public void Dispose()
        {
            lock (owner.gate)
            {
                if (owner.subscribers.TryGetValue(connectorId, out var group))
                {
                    group.Remove(this);
                    if (group.Count == 0) owner.subscribers.Remove(connectorId);
                }
                projects.Clear();
                signal.Writer.TryComplete();
            }
        }
    }
}
