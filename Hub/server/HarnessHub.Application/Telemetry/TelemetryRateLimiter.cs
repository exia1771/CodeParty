namespace HarnessHub.Application.Telemetry;

/// <summary>In-memory sliding-window limiter. Rate limits are a protection, not business state.</summary>
public sealed class TelemetryRateLimiter
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, Queue<DateTimeOffset>> spans = new();
    private readonly Dictionary<Guid, Queue<DateTimeOffset>> connectors = new();
    private readonly HarnessHubServerOptions options;

    public TelemetryRateLimiter(HarnessHubServerOptions options)
    {
        this.options = options;
    }

    public bool TryAcquire(Guid spanId, Guid connectorId, DateTimeOffset now, out int retryAfterSeconds)
    {
        retryAfterSeconds = 1;
        if (!options.TelemetryRateLimitEnabled)
        {
            return true;
        }

        lock (gate)
        {
            var threshold = now.AddSeconds(-1);
            if (!spans.TryGetValue(spanId, out var spanQueue))
            {
                spanQueue = new Queue<DateTimeOffset>();
                spans[spanId] = spanQueue;
            }

            if (!connectors.TryGetValue(connectorId, out var connectorQueue))
            {
                connectorQueue = new Queue<DateTimeOffset>();
                connectors[connectorId] = connectorQueue;
            }

            Trim(spanQueue, threshold);
            Trim(connectorQueue, threshold);

            var spanLimit = Math.Max(1, options.TelemetryMaxPerSpanPerSecond);
            var connectorLimit = Math.Max(1, options.TelemetryMaxPerConnectorPerSecond);
            if (spanQueue.Count >= spanLimit || connectorQueue.Count >= connectorLimit)
            {
                var oldest = spanQueue.Count > 0 ? spanQueue.Peek() : connectorQueue.Peek();
                retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((oldest.AddSeconds(1) - now).TotalSeconds));
                return false;
            }

            spanQueue.Enqueue(now);
            connectorQueue.Enqueue(now);
            return true;
        }
    }

    private static void Trim(Queue<DateTimeOffset> queue, DateTimeOffset threshold)
    {
        while (queue.Count > 0 && queue.Peek() <= threshold)
        {
            queue.Dequeue();
        }
    }
}
