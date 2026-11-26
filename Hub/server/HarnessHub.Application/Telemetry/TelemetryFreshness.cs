namespace HarnessHub.Application.Telemetry;

public static class TelemetryFreshness
{
    public const string Current = "current";
    public const string Stale = "stale";
    public const string Unavailable = "unavailable";
    public const string Final = "final";
    public const string Unknown = "unknown";

    public static string Compute(
        Domain.RunState runState,
        DateTimeOffset? receivedAt,
        DateTimeOffset now,
        HarnessHubServerOptions options)
    {
        if (runState is Domain.RunState.Succeeded or Domain.RunState.Failed or Domain.RunState.Interrupted)
        {
            return Final;
        }

        if (receivedAt is null)
        {
            return Unknown;
        }

        var age = now - receivedAt.Value;
        if (age <= TimeSpan.FromSeconds(Math.Max(1, options.TelemetryStaleSeconds)))
        {
            return Current;
        }

        if (age <= TimeSpan.FromSeconds(Math.Max(1, options.TelemetryUnavailableSeconds)))
        {
            return Stale;
        }

        return Unavailable;
    }
}
