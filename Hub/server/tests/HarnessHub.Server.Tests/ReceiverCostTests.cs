using System.Net;
using System.Text.Json;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed partial class ReceiverInsightsTests
{
    [Fact]
    public async Task Cost_estimates_roundtrip_without_entering_usage_and_obey_runtime_watermark()
    {
        var route = await CreateRouteAsync();
        var instance = new Instance();
        var at = DateTimeOffset.UtcNow.AddSeconds(-30);
        var estimate = PriceEstimate();
        var runtime = Runtime(at, 100) with
        {
            Usage = SelfUsage(100, 20, 60, 5) with { CacheWriteInputTokens = Counter(10, MetricQuality.Reported) },
            CostEstimates = new ReceiverCostEstimates
            {
                LatestTurn = estimate,
                Session = estimate with
                {
                    Amounts = [new() { Currency = "USD", Amount = "0.04" }, new() { Currency = "HKD", Amount = "0" }],
                    ModelId = null,
                    PricingVersion = null,
                    Completeness = "partial"
                }
            }
        };
        using (var sent = await ReportAsync(route, instance, 1, runtime)) Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        var view = (await ReceiverOfAsync(route))!.Runtime!;
        Assert.Equal("0.123456789012", view.CostEstimates!.LatestTurn!.Amounts.Single().Amount);
        Assert.Equal("partial", view.CostEstimates.Session!.Completeness);
        Assert.Equal(2, view.CostEstimates.Session.Amounts.Count);
        Assert.Equal(10, view.Usage!.CacheWriteInputTokens!.Value);

        // No task/runtime telemetry was submitted; receiver display amounts must not create a ledger entry.
        var snapshot = await Queries.GetSnapshotAsync(route.Project.ProjectId);
        Assert.Empty(snapshot.Usage.CostByCurrency);

        // Identical command retry replays without changing the snapshot or multiplying amounts.
        using (var replay = await ReportAsync(route, instance, 1, runtime)) Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        using (var omitted = await ReportAsync(route, instance, 2, null)) Assert.Equal(HttpStatusCode.OK, omitted.StatusCode);
        using (var older = await ReportAsync(route, instance, 3, runtime with
        {
            ObservedAt = at.AddSeconds(-1), CostEstimates = new() { LatestTurn = estimate with { Amounts = [] , Quality = "unknown", Completeness = "unknown" } }
        })) Assert.Equal(HttpStatusCode.OK, older.StatusCode);
        Assert.Equal("0.123456789012", (await ReceiverOfAsync(route))!.Runtime!.CostEstimates!.LatestTurn!.Amounts.Single().Amount);

        var owner = await fixture.ConnectAsync(route.Owner, route.Project.ProjectId);
        using var other = await fixture.GetJsonAsync(owner.Client, $"/api/v1/projects/{route.Project.ProjectId}/members");
        var hidden = WorkerOf(other, route).GetProperty("receiver");
        Assert.True(!hidden.TryGetProperty("runtime", out var value) || value.ValueKind == JsonValueKind.Null);
        using var meta = await fixture.GetJsonAsync(fixture.Client, "/api/v1/meta");
        Assert.True(meta.RootElement.GetProperty("data").GetProperty("entries").GetProperty("receiver_cost_estimates").GetBoolean());
    }

    [Fact]
    public async Task Invalid_cost_shapes_are_rejected_without_echoing_values()
    {
        var route = await CreateRouteAsync();
        var instance = new Instance();
        var runtime = Runtime(DateTimeOffset.UtcNow.AddSeconds(-5), 100);
        var valid = PriceEstimate();
        long seq = 0;
        foreach (var invalid in new[]
        {
            valid with { Amounts = [], Quality = "estimated" },
            valid with { Quality = "reported" },
            valid with { Completeness = "unknown" },
            valid with { Source = "FIXED-INVALID-SOURCE" },
            valid with { ModelId = null },
            valid with { PricingVersion = "A" + new string('a', 63) },
            valid with { ModelId = "bad\nmodel" },
            valid with { Amounts = [new() { Currency = "usd", Amount = "0" }] },
            valid with { Amounts = [new() { Currency = "USD", Amount = "1e3" }] },
            valid with { Amounts = [new() { Currency = "USD", Amount = "-1" }] },
            valid with { Amounts = [new() { Currency = "USD", Amount = "01" }] },
            valid with { Amounts = [new() { Currency = "USD", Amount = "0.1234567890123" }] },
            valid with { Amounts = [new() { Currency = "USD", Amount = "1000000000000000000" }] },
            valid with { Amounts = [new() { Currency = "USD", Amount = "0" }, new() { Currency = "USD", Amount = "1" }] },
            valid with { Amounts = Enumerable.Range(0, 33).Select(_ => new ReceiverCostAmount { Currency = "USD", Amount = "0" }).ToArray() }
        })
        {
            using var rejected = await ReportAsync(route, instance, ++seq, runtime with { CostEstimates = new() { LatestTurn = invalid } });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
            Assert.DoesNotContain("FIXED-INVALID-SOURCE", await rejected.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        using var empty = await ReportAsync(route, instance, ++seq, runtime with { CostEstimates = new() });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, empty.StatusCode);
    }

    [Fact]
    public async Task Unknown_free_and_full_precision_estimates_remain_distinct()
    {
        var route = await CreateRouteAsync();
        var instance = new Instance();
        var runtime = Runtime(DateTimeOffset.UtcNow.AddSeconds(-5), 100);
        long seq = 0;
        foreach (var estimate in new[]
        {
            PriceEstimate() with { Amounts = [], Quality = "unknown", Completeness = "unknown" },
            PriceEstimate() with { Amounts = [new() { Currency = "USD", Amount = "0" }] },
            PriceEstimate() with { Amounts = [new() { Currency = "USD", Amount = "999999999999999999.999999999999" }] }
        })
        {
            using var accepted = await ReportAsync(route, instance, ++seq, runtime with { CostEstimates = new() { Session = estimate } });
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            var stored = (await ReceiverOfAsync(route))!.Runtime!.CostEstimates!.Session!;
            Assert.Equal(estimate.Quality, stored.Quality);
            Assert.Equal(estimate.Amounts.FirstOrDefault()?.Amount, stored.Amounts.FirstOrDefault()?.Amount);
        }
    }

    [Fact]
    public async Task Cache_write_counts_require_valid_quality_and_disjoint_input_subsets()
    {
        var route = await CreateRouteAsync();
        var instance = new Instance();
        var runtime = Runtime(DateTimeOffset.UtcNow.AddSeconds(-5), 100);
        long seq = 0;
        var usage = SelfUsage(100, 30, 80, 5);
        foreach (var counter in new[]
        {
            Counter(21, MetricQuality.Reported), Counter(-1, MetricQuality.Reported),
            Counter(1, MetricQuality.Unknown), Counter(1, MetricQuality.Configured),
            Counter(null, MetricQuality.Reported), Counter(null, (MetricQuality)999)
        })
        {
            using var rejected = await ReportAsync(route, instance, ++seq, runtime with { SessionUsage = usage with { CacheWriteInputTokens = counter } });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        }
        foreach (var counter in new[] { Counter(20, MetricQuality.Reported), Counter(0, MetricQuality.Reported), Counter(null, MetricQuality.Unknown) })
        {
            using var accepted = await ReportAsync(route, instance, ++seq, runtime with { SessionUsage = usage with { CacheWriteInputTokens = counter } });
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        }
        using var unsupported = await ReportAsync(route, instance, ++seq, runtime with
        {
            Usage = UnsupportedUsage() with { CacheWriteInputTokens = Counter(0, MetricQuality.Reported) }
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unsupported.StatusCode);
    }

    private static ReceiverCostEstimate PriceEstimate() => new()
    {
        Amounts = [new() { Currency = "USD", Amount = "0.123456789012" }],
        Quality = "estimated", Completeness = "complete", Source = "receiver.configured_prices",
        ModelId = "fixed-test-model", PricingVersion = new string('a', 64)
    };
}
