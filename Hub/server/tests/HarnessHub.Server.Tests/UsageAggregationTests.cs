using System.Text.Json;
using HarnessHub.Application.Telemetry;
using HarnessHub.Contracts.Telemetry;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class UsageAggregationTests
{
    [Fact]
    public void Every_usage_scenario_matches_the_shared_contract()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Contracts", "usage-scenarios.json")));

        foreach (var testCase in document.RootElement.GetProperty("cases").EnumerateArray())
        {
            var node = ParseNode(testCase.GetProperty("tree"));
            var actual = UsageAggregation.AggregateMetric(node);
            var expected = testCase.GetProperty("expected");

            Assert.Equal(
                expected.GetProperty("value").ValueKind == JsonValueKind.Null
                    ? null
                    : expected.GetProperty("value").GetInt64(),
                actual.Value);
            Assert.Equal(expected.GetProperty("quality").GetString(), UsageAggregation.Wire(actual.Quality));
            Assert.Equal(expected.GetProperty("completeness").GetString(), actual.Completeness);
        }
    }

    [Fact]
    public void Cache_and_reasoning_tokens_are_subsets_not_added_again()
    {
        var node = ReportNode(
            input: 1000,
            output: 100,
            cached: 400,
            reasoning: 60,
            cost: null);
        var aggregate = UsageAggregation.AggregateUsage(new[] { node });

        Assert.Equal(1100, aggregate.TotalTokens.Value);
        Assert.Equal("reported", UsageAggregation.Wire(aggregate.TotalTokens.Quality));
    }

    [Fact]
    public void One_unknown_side_makes_total_unknown()
    {
        var node = ReportNode(
            input: 1000,
            output: null,
            cached: null,
            reasoning: null,
            cost: null);
        var aggregate = UsageAggregation.AggregateUsage(new[] { node });

        Assert.Null(aggregate.TotalTokens.Value);
        Assert.Equal("unknown", UsageAggregation.Wire(aggregate.TotalTokens.Quality));
    }

    [Fact]
    public void Decimal_cost_is_added_without_float_drift()
    {
        var costs = UsageAggregation.AggregateCost(new[]
        {
            CostNode("0.1", "USD"),
            CostNode("0.2", "USD")
        });

        var usd = Assert.Single(costs);
        Assert.Equal("USD", usd.Currency);
        Assert.Equal(0.3m, usd.Amount);
    }

    [Fact]
    public void Currencies_stay_in_separate_groups()
    {
        var costs = UsageAggregation.AggregateCost(new[]
        {
            CostNode("0.1", "USD"),
            CostNode("0.2", "CNY")
        });

        Assert.Equal(2, costs.Count);
        Assert.Contains(costs, cost => cost.Currency == "USD" && cost.Amount == 0.1m);
        Assert.Contains(costs, cost => cost.Currency == "CNY" && cost.Amount == 0.2m);
    }

    [Fact]
    public void Self_cost_with_incomplete_children_is_partial()
    {
        var hiddenChildren = new CostNode(
            "1.5",
            "USD",
            MetricQuality.Reported,
            UsageCoverage.Self,
            ChildrenVisibility.Partial,
            Array.Empty<CostNode?>());

        var cost = Assert.Single(UsageAggregation.AggregateCost(new[] { hiddenChildren }));

        Assert.Equal(1.5m, cost.Amount);
        Assert.Equal("partial", cost.Completeness);
    }

    [Fact]
    public void Subtree_cost_does_not_depend_on_child_visibility()
    {
        var subtree = new CostNode(
            "1.5",
            "USD",
            MetricQuality.Reported,
            UsageCoverage.Subtree,
            ChildrenVisibility.Unknown,
            Array.Empty<CostNode?>());

        var cost = Assert.Single(UsageAggregation.AggregateCost(new[] { subtree }));

        Assert.Equal("complete", cost.Completeness);
    }

    [Fact]
    public void A_run_without_spans_keeps_usage_partial_instead_of_disappearing()
    {
        var withoutSpans = UsageAggregation.FromReport(null, Array.Empty<UsageNode>());
        var aggregate = UsageAggregation.AggregateUsage(new[] { withoutSpans, ReportNode(1000, 100, 400, 60, null) });

        Assert.Equal(1100, aggregate.TotalTokens.Value);
        Assert.Equal("partial", aggregate.TotalTokens.Completeness);
    }

    [Fact]
    public void Only_runs_without_spans_keep_usage_unknown_not_zero()
    {
        var aggregate = UsageAggregation.AggregateUsage(new[]
        {
            UsageAggregation.FromReport(null, Array.Empty<UsageNode>()),
            UsageAggregation.FromReport(null, Array.Empty<UsageNode>())
        });

        Assert.Null(aggregate.TotalTokens.Value);
        Assert.Equal("unknown", UsageAggregation.Wire(aggregate.TotalTokens.Quality));
    }

    private static MetricNode ParseNode(JsonElement tree)
    {
        return new MetricNode(
            tree.GetProperty("value").ValueKind == JsonValueKind.Null
                ? null
                : tree.GetProperty("value").GetInt64(),
            ParseQuality(tree.GetProperty("quality").GetString()),
            tree.GetProperty("coverage").GetString() == "subtree" ? UsageCoverage.Subtree : UsageCoverage.Self,
            tree.GetProperty("children_visibility").GetString() switch
            {
                "complete" => ChildrenVisibility.Complete,
                "partial" => ChildrenVisibility.Partial,
                _ => ChildrenVisibility.Unknown
            },
            tree.GetProperty("children").EnumerateArray().Select(ParseNode).ToArray());
    }

    private static MetricQuality ParseQuality(string? quality) => quality switch
    {
        "reported" => MetricQuality.Reported,
        "estimated" => MetricQuality.Estimated,
        "configured" => MetricQuality.Configured,
        "unsupported" => MetricQuality.Unsupported,
        "not_applicable" => MetricQuality.NotApplicable,
        _ => MetricQuality.Unknown
    };

    private static UsageNode ReportNode(long? input, long? output, long? cached, long? reasoning, CostNode? cost)
    {
        return new UsageNode(
            new CounterNode(input, input is null ? MetricQuality.Unknown : MetricQuality.Reported),
            new CounterNode(output, output is null ? MetricQuality.Unknown : MetricQuality.Reported),
            new CounterNode(cached, cached is null ? MetricQuality.Unknown : MetricQuality.Reported),
            new CounterNode(reasoning, reasoning is null ? MetricQuality.Unknown : MetricQuality.Reported),
            cost,
            UsageCoverage.Self,
            ChildrenVisibility.Complete,
            Array.Empty<UsageNode>());
    }

    private static CostNode CostNode(string amount, string currency)
    {
        return new CostNode(
            amount,
            currency,
            MetricQuality.Reported,
            UsageCoverage.Self,
            ChildrenVisibility.Complete,
            Array.Empty<CostNode?>());
    }
}
