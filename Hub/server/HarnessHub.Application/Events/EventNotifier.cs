using System.Collections.Concurrent;
using System.Threading.Channels;

namespace HarnessHub.Application.Events;

/// <summary>
/// Wake-up only. Subscribers must still poll persisted events; a dropped signal can delay
/// delivery but never lose it.
/// </summary>
public interface IEventNotifier
{
    IEventSubscription Subscribe(Guid projectId);

    void Notify(Guid projectId, long sequence);
}

public interface IEventSubscription : IDisposable
{
    ChannelReader<long> Reader { get; }
}

public sealed class EventNotifier : IEventNotifier
{
    /// <summary>Reserved wake-up channel for receiver control metadata, never a persisted project event.</summary>
    public static readonly Guid ReceiverWorkspaceChannel = Guid.Empty;
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, Channel<long>>> groups = new();

    public IEventSubscription Subscribe(Guid projectId)
    {
        var subscriptionId = Guid.NewGuid();
        var channel = Channel.CreateBounded<long>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });

        var group = groups.GetOrAdd(projectId, _ => new ConcurrentDictionary<Guid, Channel<long>>());
        group[subscriptionId] = channel;

        return new Subscription(
            channel.Reader,
            () =>
            {
                if (groups.TryGetValue(projectId, out var current))
                {
                    current.TryRemove(subscriptionId, out _);
                }

                channel.Writer.TryComplete();
            });
    }

    public void Notify(Guid projectId, long sequence)
    {
        if (!groups.TryGetValue(projectId, out var group))
        {
            return;
        }

        foreach (var channel in group.Values)
        {
            channel.Writer.TryWrite(sequence);
        }
    }

    private sealed class Subscription : IEventSubscription
    {
        private readonly Action dispose;
        private int disposed;

        public Subscription(ChannelReader<long> reader, Action dispose)
        {
            Reader = reader;
            this.dispose = dispose;
        }

        public ChannelReader<long> Reader { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                dispose();
            }
        }
    }
}
