namespace HarnessHub.Application.Abstractions;

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    /// <summary>Contract timestamps have millisecond precision; normalize at the source so
    /// stored values and in-memory cursors cannot disagree.</summary>
    public DateTimeOffset UtcNow
    {
        get
        {
            var now = DateTimeOffset.UtcNow;
            var ticks = now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerMillisecond);
            return new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }
}

public interface IStorageInitializer
{
    /// <summary>True after a successful migration / initialization pass.</summary>
    bool IsInitialized { get; }

    Task InitializeAsync(CancellationToken cancellationToken);

    Task<bool> IsReadyAsync(CancellationToken cancellationToken);

    /// <summary>Stable identity of this data directory; null until initialization succeeded.</summary>
    Guid? HubInstanceId { get; }
}
