using System.Globalization;
using System.Numerics;
using HarnessHub.Application.Telemetry;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    private sealed record CachePair(BigInteger Input, BigInteger Cached, bool Estimated)
    {
        private static bool Known(MetricQuality quality) => quality is MetricQuality.Reported or MetricQuality.Estimated;

        private static CachePair? Create(long? input, MetricQuality inputQuality, long? cached, MetricQuality cachedQuality) =>
            input is >= 0 && cached is >= 0 && cached <= input && Known(inputQuality) && Known(cachedQuality)
                ? new(input.Value, cached.Value, inputQuality == MetricQuality.Estimated || cachedQuality == MetricQuality.Estimated)
                : null;

        public static CachePair? FromUsage(ReceiverRuntimeUsage usage) =>
            usage.Coverage == "self" ? Create(usage.InputTokens.Value, usage.InputTokens.Quality,
                usage.CachedInputTokens.Value, usage.CachedInputTokens.Quality) : null;

        // A run is one sample only when all included counters form valid pairs. Respect subtree
        // suppression, and never divide an independently aggregated partial numerator by a denominator.
        public static CachePair? FromRun(UsageNode node)
        {
            var pair = Create(node.InputTokens.Value, node.InputTokens.Quality,
                node.CachedInputTokens.Value, node.CachedInputTokens.Quality);
            if (pair is null || node.UsageCoverage == UsageCoverage.Subtree) return pair;
            if (node.ChildrenVisibility != ChildrenVisibility.Complete) return null;
            foreach (var child in node.Children)
            {
                var part = FromRun(child);
                if (part is null) return null;
                pair = new(pair.Input + part.Input, pair.Cached + part.Cached, pair.Estimated || part.Estimated);
            }
            return pair;
        }
    }

    private sealed class CacheHitAccumulator
    {
        private BigInteger input;
        private BigInteger cached;
        private long records;
        private long samples;
        private long estimated;
        private readonly SortedSet<string> sources = new(StringComparer.Ordinal);
        private readonly SortedSet<string> estimatedSources = new(StringComparer.Ordinal);

        public void Add(CachePair? pair, string source)
        {
            records++;
            if (pair is null || pair.Input <= 0) return;
            input += pair.Input;
            cached += pair.Cached;
            samples++;
            sources.Add(source);
            if (pair.Estimated)
            {
                estimated++;
                estimatedSources.Add(source);
            }
        }

        public UsageCacheHitSummary ToView() => new()
        {
            HitRate = samples == 0 ? null : (double)cached / (double)input,
            InputTokens = samples == 0 ? null : input.ToString(CultureInfo.InvariantCulture),
            CachedInputTokens = samples == 0 ? null : cached.ToString(CultureInfo.InvariantCulture),
            SampleCount = samples,
            RecordCount = records,
            EstimatedSampleCount = estimated,
            Quality = samples == 0 ? "unknown" : estimated > 0 ? "estimated" : "reported",
            Completeness = samples == 0 ? "unknown" : samples == records ? "complete" : "partial",
            Sources = sources.ToArray(),
            EstimatedSources = estimatedSources.ToArray()
        };
    }
}
