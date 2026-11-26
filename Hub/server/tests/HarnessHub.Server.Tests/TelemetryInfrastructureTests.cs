using HarnessHub.Application;
using HarnessHub.Application.Telemetry;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class TelemetryInfrastructureTests
{
    [Fact]
    public void Rate_limiter_enforces_span_and_connector_windows()
    {
        var options = new HarnessHubServerOptions
        {
            TelemetryRateLimitEnabled = true,
            TelemetryMaxPerSpanPerSecond = 1,
            TelemetryMaxPerConnectorPerSecond = 2
        };
        var limiter = new TelemetryRateLimiter(options);
        var span = Guid.NewGuid();
        var connector = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 10, 21, 12, 0, 0, TimeSpan.Zero);

        Assert.True(limiter.TryAcquire(span, connector, now, out _));
        Assert.False(limiter.TryAcquire(span, connector, now.AddMilliseconds(200), out var retry));
        Assert.True(retry >= 1);

        Assert.True(limiter.TryAcquire(Guid.NewGuid(), connector, now.AddMilliseconds(300), out _));
        Assert.False(limiter.TryAcquire(Guid.NewGuid(), connector, now.AddMilliseconds(400), out _));

        Assert.True(limiter.TryAcquire(span, connector, now.AddSeconds(1.1), out _));
    }

    [Fact]
    public void Freshness_distinguishes_current_stale_unavailable_and_final()
    {
        var options = new HarnessHubServerOptions
        {
            TelemetryStaleSeconds = 30,
            TelemetryUnavailableSeconds = 90
        };
        var now = new DateTimeOffset(2026, 10, 21, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal(
            TelemetryFreshness.Current,
            TelemetryFreshness.Compute(RunState.Running, now.AddSeconds(-10), now, options));
        Assert.Equal(
            TelemetryFreshness.Stale,
            TelemetryFreshness.Compute(RunState.Running, now.AddSeconds(-40), now, options));
        Assert.Equal(
            TelemetryFreshness.Unavailable,
            TelemetryFreshness.Compute(RunState.Running, now.AddSeconds(-100), now, options));
        Assert.Equal(
            TelemetryFreshness.Unknown,
            TelemetryFreshness.Compute(RunState.Running, null, now, options));
        Assert.Equal(
            TelemetryFreshness.Final,
            TelemetryFreshness.Compute(RunState.Succeeded, now.AddSeconds(-1000), now, options));
    }
}
