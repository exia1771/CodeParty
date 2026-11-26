using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Domain;

namespace HarnessHub.Application.Telemetry;

public sealed record CounterNode(long? Value, MetricQuality Quality);

public sealed record MetricNode(
    long? Value,
    MetricQuality Quality,
    UsageCoverage Coverage,
    ChildrenVisibility ChildrenVisibility,
    IReadOnlyList<MetricNode> Children);

public sealed record UsageNode(
    CounterNode InputTokens,
    CounterNode OutputTokens,
    CounterNode CachedInputTokens,
    CounterNode ReasoningOutputTokens,
    CostNode? Cost,
    UsageCoverage UsageCoverage,
    ChildrenVisibility ChildrenVisibility,
    IReadOnlyList<UsageNode> Children);

public sealed record CostNode(
    string? Amount,
    string? Currency,
    MetricQuality Quality,
    UsageCoverage Coverage,
    ChildrenVisibility ChildrenVisibility,
    IReadOnlyList<CostNode?> Children);

public sealed record UsageMetricAggregate(long? Value, MetricQuality Quality, string Completeness);

public sealed record CostAggregate(string Currency, decimal Amount, MetricQuality Quality, string Completeness);

public sealed record UsageAggregate(
    UsageMetricAggregate InputTokens,
    UsageMetricAggregate OutputTokens,
    UsageMetricAggregate CachedInputTokens,
    UsageMetricAggregate ReasoningOutputTokens,
    UsageMetricAggregate TotalTokens,
    IReadOnlyList<CostAggregate> CostByCurrency);

/// <summary>
/// Token and cost aggregation for the runtime-report tree. Unknown contributions stay unknown,
/// never zero; subtree coverage suppresses descendants to avoid double counting.
/// </summary>
public static class UsageAggregation
{
    public const string Complete = "complete";
    public const string Partial = "partial";
    public const string UnknownCompleteness = "unknown";

    public static UsageMetricAggregate AggregateMetric(MetricNode node)
    {
        if (node.Coverage == UsageCoverage.Subtree)
        {
            return IsKnown(node.Quality) && node.Value is not null
                ? new UsageMetricAggregate(node.Value, node.Quality, Complete)
                : UnknownMetric();
        }

        var known = IsKnown(node.Quality) && node.Value is not null;
        long sum = known ? node.Value!.Value : 0;
        var anyKnown = known;
        var anyEstimated = node.Quality == MetricQuality.Estimated;
        var complete = known && node.ChildrenVisibility == ChildrenVisibility.Complete;

        foreach (var child in node.Children)
        {
            var result = AggregateMetric(child);
            if (result.Value is not null)
            {
                sum += result.Value.Value;
                anyKnown = true;
            }

            if (result.Quality == MetricQuality.Estimated)
            {
                anyEstimated = true;
            }

            if (!string.Equals(result.Completeness, Complete, StringComparison.Ordinal))
            {
                complete = false;
            }
        }

        if (!anyKnown)
        {
            return UnknownMetric();
        }

        return new UsageMetricAggregate(
            sum,
            anyEstimated ? MetricQuality.Estimated : MetricQuality.Reported,
            complete ? Complete : Partial);
    }

    public static UsageMetricAggregate CombineMetrics(IReadOnlyList<UsageMetricAggregate> metrics)
    {
        if (metrics.Count == 0)
        {
            return UnknownMetric();
        }

        long sum = 0;
        var anyKnown = false;
        var anyEstimated = false;
        var complete = true;

        foreach (var metric in metrics)
        {
            if (metric.Value is null)
            {
                complete = false;
                continue;
            }

            sum += metric.Value.Value;
            anyKnown = true;
            if (metric.Quality == MetricQuality.Estimated)
            {
                anyEstimated = true;
            }

            if (!string.Equals(metric.Completeness, Complete, StringComparison.Ordinal))
            {
                complete = false;
            }
        }

        return anyKnown
            ? new UsageMetricAggregate(sum, anyEstimated ? MetricQuality.Estimated : MetricQuality.Reported, complete ? Complete : Partial)
            : UnknownMetric();
    }

    public static UsageMetricAggregate CombineTotal(UsageMetricAggregate input, UsageMetricAggregate output)
    {
        if (input.Value is null || output.Value is null)
        {
            return UnknownMetric();
        }

        var quality = input.Quality == MetricQuality.Estimated || output.Quality == MetricQuality.Estimated
            ? MetricQuality.Estimated
            : MetricQuality.Reported;

        var complete =
            string.Equals(input.Completeness, Complete, StringComparison.Ordinal) &&
            string.Equals(output.Completeness, Complete, StringComparison.Ordinal);

        return new UsageMetricAggregate(input.Value + output.Value, quality, complete ? Complete : Partial);
    }

    public static UsageAggregate AggregateUsage(IReadOnlyList<UsageNode> roots)
    {
        var input = CombineMetrics(roots.Select(root => AggregateMetric(Project(root, node => node.InputTokens))).ToArray());
        var output = CombineMetrics(roots.Select(root => AggregateMetric(Project(root, node => node.OutputTokens))).ToArray());
        var cached = CombineMetrics(roots.Select(root => AggregateMetric(Project(root, node => node.CachedInputTokens))).ToArray());
        var reasoning = CombineMetrics(roots.Select(root => AggregateMetric(Project(root, node => node.ReasoningOutputTokens))).ToArray());
        var total = CombineTotal(input, output);
        var costs = AggregateCost(roots.Select(root => root.Cost).ToArray());

        return new UsageAggregate(input, output, cached, reasoning, total, costs);
    }

    public static IReadOnlyList<CostAggregate> AggregateCost(IReadOnlyList<CostNode?> roots)
    {
        var known = new List<(string Currency, decimal Amount, MetricQuality Quality)>();
        var partial = false;

        foreach (var root in roots)
        {
            CollectCost(root, known, ref partial);
        }

        return known
            .GroupBy(item => item.Currency, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group =>
            {
                var amount = group.Sum(item => item.Amount);
                var quality = group.Any(item => item.Quality == MetricQuality.Estimated)
                    ? MetricQuality.Estimated
                    : MetricQuality.Reported;
                return new CostAggregate(group.Key, amount, quality, partial ? Partial : Complete);
            })
            .ToArray();
    }

    public static UsageNode FromReport(RuntimeReport? report, IReadOnlyList<UsageNode> children)
    {
        if (report is null)
        {
            return new UsageNode(
                new CounterNode(null, MetricQuality.Unknown),
                new CounterNode(null, MetricQuality.Unknown),
                new CounterNode(null, MetricQuality.Unknown),
                new CounterNode(null, MetricQuality.Unknown),
                null,
                UsageCoverage.Self,
                ChildrenVisibility.Unknown,
                children);
        }

        var cost = new CostNode(
            report.Cost.Amount,
            report.Cost.Currency,
            report.Cost.Quality,
            report.Cost.Coverage,
            report.ChildrenVisibility,
            children.Select(child => child.Cost).ToArray());

        return new UsageNode(
            new CounterNode(report.Usage.InputTokens.Value, report.Usage.InputTokens.Quality),
            new CounterNode(report.Usage.OutputTokens.Value, report.Usage.OutputTokens.Quality),
            new CounterNode(report.Usage.CachedInputTokens.Value, report.Usage.CachedInputTokens.Quality),
            new CounterNode(report.Usage.ReasoningOutputTokens.Value, report.Usage.ReasoningOutputTokens.Quality),
            cost,
            report.Usage.Coverage,
            report.ChildrenVisibility,
            children);
    }

    public static UsageSummaryView ToSummary(UsageAggregate aggregate, string scope, Guid? scopeId, DateTimeOffset? asOf)
    {
        return new UsageSummaryView
        {
            InputTokens = ToView(aggregate.InputTokens),
            OutputTokens = ToView(aggregate.OutputTokens),
            TotalTokens = ToView(aggregate.TotalTokens),
            CostByCurrency = aggregate.CostByCurrency.Select(cost => new UsageCostSummary
            {
                Currency = cost.Currency,
                Amount = CostAmount.Format(cost.Amount),
                Quality = Wire(cost.Quality),
                Completeness = cost.Completeness
            }).ToArray(),
            Context = null,
            Scope = scope,
            ScopeId = scopeId,
            AsOf = asOf
        };
    }

    public static string Wire(MetricQuality quality) => quality switch
    {
        MetricQuality.Reported => "reported",
        MetricQuality.Estimated => "estimated",
        MetricQuality.Configured => "configured",
        MetricQuality.Unknown => "unknown",
        MetricQuality.Unsupported => "unsupported",
        MetricQuality.NotApplicable => "not_applicable",
        _ => "unknown"
    };

    private static UsageMetricSummary ToView(UsageMetricAggregate metric) => new()
    {
        Value = metric.Value,
        Quality = Wire(metric.Quality),
        Completeness = metric.Completeness
    };

    private static UsageMetricAggregate UnknownMetric() =>
        new(null, MetricQuality.Unknown, UnknownCompleteness);

    private static MetricNode Project(UsageNode node, Func<UsageNode, CounterNode> selector)
    {
        var counter = selector(node);
        return new MetricNode(
            counter.Value,
            counter.Quality,
            node.UsageCoverage,
            node.ChildrenVisibility,
            node.Children.Select(child => Project(child, selector)).ToArray());
    }

    private static void CollectCost(
        CostNode? node,
        List<(string Currency, decimal Amount, MetricQuality Quality)> known,
        ref bool partial)
    {
        if (node is null)
        {
            partial = true;
            return;
        }

        if (node.Coverage == UsageCoverage.Subtree)
        {
            Add(node, known, ref partial);
            return;
        }

        Add(node, known, ref partial);

        // Self coverage counts its children as separate contributions, so a partial or unknown
        // child list leaves the total partial even when this node's own amount is known.
        if (node.ChildrenVisibility != ChildrenVisibility.Complete)
        {
            partial = true;
        }

        foreach (var child in node.Children)
        {
            CollectCost(child, known, ref partial);
        }
    }

    private static void Add(
        CostNode node,
        List<(string Currency, decimal Amount, MetricQuality Quality)> known,
        ref bool partial)
    {
        if (IsKnown(node.Quality) &&
            node.Amount is not null &&
            node.Currency is not null &&
            CostAmount.TryParse(node.Amount, out var amount))
        {
            known.Add((node.Currency, amount, node.Quality));
            return;
        }

        partial = true;
    }

    private static bool IsKnown(MetricQuality quality) =>
        quality is MetricQuality.Reported or MetricQuality.Estimated;
}
