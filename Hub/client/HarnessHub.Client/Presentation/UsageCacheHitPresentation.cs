using System.Globalization;
using System.Numerics;
using System.Windows;
using HarnessHub.Client.Localization;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Telemetry;

namespace HarnessHub.Client.Presentation;

/// <summary>Formatted cache-hit rate state for KPI cards, table cells, and tooltips.</summary>
public sealed record UsageCacheHitDisplay(
    string PrimaryText,
    string? StateBadge,
    string SubtitleText,
    string TooltipText,
    double? HitRate,
    bool IsKnown,
    bool IsEstimated,
    bool IsPartial,
    bool HasBar,
    GridLength FillStar,
    GridLength RemainderStar,
    string? ExactRatioText);

/// <summary>
/// Shared formatter for cache-read hit rates across Dashboard summaries, group tables, and request rows.
/// Uses exact paired integer sums when available, keeps real 0.0% distinct from missing data,
/// prefixes estimated values with "≈", and never rounds a partial hit up to 100.0%.
/// </summary>
internal static class UsageCacheHitPresentation
{
    public static UsageCacheHitDisplay EmptyUnknown(bool isRequestScope = false)
    {
        var tip = isRequestScope
            ? $"{Loc.T("Usage.CacheHit.TooltipMissingSummary")}\n{Loc.T("Usage.CacheHit.TooltipRequestSummaryScopeNote")}"
            : Loc.T("Usage.CacheHit.TooltipMissingSummary");
        return new UsageCacheHitDisplay(
            PrimaryText: "—",
            StateBadge: Loc.T("Update.0057"),
            SubtitleText: Loc.T("Usage.CacheHit.NoSamples"),
            TooltipText: tip,
            HitRate: null,
            IsKnown: false,
            IsEstimated: false,
            IsPartial: false,
            HasBar: false,
            FillStar: new GridLength(0, GridUnitType.Pixel),
            RemainderStar: new GridLength(1, GridUnitType.Star),
            ExactRatioText: null);
    }

    public static UsageCacheHitDisplay FormatSummary(UsageCacheHitSummary? summary, bool isRequestScope = false)
    {
        if (summary is null)
            return EmptyUnknown(isRequestScope);

        if (summary.SampleCount <= 0)
        {
            var subtitle = summary.RecordCount > 0
                ? Loc.F("Usage.CacheHit.NoPairedRecords", MetricText.Readable(summary.RecordCount))
                : Loc.T("Usage.CacheHit.NoSamples");
            var lines = new List<string>
            {
                summary.RecordCount > 0
                    ? Loc.F("Usage.CacheHit.TooltipZeroPairedRecords", summary.RecordCount.ToString("N0", CultureInfo.InvariantCulture))
                    : Loc.T("Usage.CacheHit.TooltipMissingSummary")
            };
            if (isRequestScope) lines.Add(Loc.T("Usage.CacheHit.TooltipRequestSummaryScopeNote"));
            if (FormatSourceSummary(summary.Sources, summary.EstimatedSources) is { Length: > 0 } srcLine)
                lines.Add(srcLine);

            return new UsageCacheHitDisplay(
                PrimaryText: "—",
                StateBadge: Loc.T("Update.0057"),
                SubtitleText: subtitle,
                TooltipText: string.Join(Environment.NewLine, lines),
                HitRate: null,
                IsKnown: false,
                IsEstimated: false,
                IsPartial: summary.RecordCount > 0,
                HasBar: false,
                FillStar: new GridLength(0, GridUnitType.Pixel),
                RemainderStar: new GridLength(1, GridUnitType.Star),
                ExactRatioText: null);
        }

        string? corePercent = null;
        double? rate = null;
        string? exactRatio = null;
        string? readableRatioCached = null;
        string? readableRatioInput = null;

        if (TryParseNonNegative(summary.CachedInputTokens, out var cachedBig)
            && TryParseNonNegative(summary.InputTokens, out var inputBig)
            && inputBig > 0
            && cachedBig <= inputBig)
        {
            (corePercent, rate) = FormatExactRatio(cachedBig, inputBig);
            exactRatio = $"{FormatBigExact(cachedBig)} / {FormatBigExact(inputBig)}";
            readableRatioCached = ReadableBigTokens(cachedBig);
            readableRatioInput = ReadableBigTokens(inputBig);
        }
        else if (summary.HitRate is { } rawRate && double.IsFinite(rawRate) && rawRate >= 0d && rawRate <= 1d)
        {
            rate = rawRate;
            var rounded = Math.Round(rawRate * 100d, 1, MidpointRounding.AwayFromZero);
            if (rounded >= 100d && rawRate < 1d) rounded = 99.9d;
            corePercent = rounded.ToString("0.0", CultureInfo.InvariantCulture) + "%";
        }

        if (corePercent is null || rate is not { } validRate)
            return EmptyUnknown(isRequestScope);

        var isEstimated = summary.EstimatedSampleCount > 0
            || string.Equals(summary.Quality, "estimated", StringComparison.OrdinalIgnoreCase);
        var isPartial = string.Equals(summary.Completeness, "partial", StringComparison.OrdinalIgnoreCase)
            || (summary.RecordCount > 0 && summary.SampleCount < summary.RecordCount);

        var primary = (isEstimated ? "≈" : string.Empty) + corePercent;
        var badge = isPartial ? Loc.T("Ui.0097") : isEstimated ? Loc.T("Ui.0099") : null;

        var subtitleText = readableRatioCached is not null && readableRatioInput is not null
            ? (isPartial && summary.RecordCount > 0
                ? Loc.F("Usage.CacheHit.PartialSamplesSubtitle",
                    readableRatioCached,
                    readableRatioInput,
                    MetricText.Readable(summary.SampleCount),
                    MetricText.Readable(summary.RecordCount))
                : Loc.F("Usage.CacheHit.SamplesSubtitle",
                    readableRatioCached,
                    readableRatioInput,
                    MetricText.Readable(summary.SampleCount)))
            : (isPartial && summary.RecordCount > 0
                ? $"{MetricText.Readable(summary.SampleCount)}/{MetricText.Readable(summary.RecordCount)}"
                : MetricText.Readable(summary.SampleCount));

        var qualityLabel = isEstimated ? Loc.T("Ui.0099") : Loc.T("Usage.0245");
        var tipLines = new List<string>
        {
            Loc.F("Usage.CacheHit.SummaryTooltipHeader", primary, qualityLabel)
        };
        if (TryParseNonNegative(summary.CachedInputTokens, out var exactC)
            && TryParseNonNegative(summary.InputTokens, out var exactI))
        {
            tipLines.Add(Loc.F("Usage.CacheHit.TooltipTokensLine", FormatBigExact(exactC), FormatBigExact(exactI)));
        }

        var sampleLine = Loc.F("Usage.CacheHit.TooltipSamplesLine",
            summary.SampleCount.ToString("N0", CultureInfo.InvariantCulture),
            summary.RecordCount.ToString("N0", CultureInfo.InvariantCulture));
        if (summary.EstimatedSampleCount > 0)
            sampleLine += Loc.F("Usage.CacheHit.TooltipEstimatedSamplesSuffix", summary.EstimatedSampleCount.ToString("N0", CultureInfo.InvariantCulture));
        tipLines.Add(sampleLine);

        if (FormatSourceSummary(summary.Sources, summary.EstimatedSources) is { Length: > 0 } sourcesText)
            tipLines.Add(sourcesText);
        if (isRequestScope)
            tipLines.Add(Loc.T("Usage.CacheHit.TooltipRequestSummaryScopeNote"));
        tipLines.Add(Loc.T("Usage.CacheHit.TooltipRuleNote"));

        var (fillStar, remainderStar) = ComputeBarStars(validRate);

        return new UsageCacheHitDisplay(
            PrimaryText: primary,
            StateBadge: badge,
            SubtitleText: subtitleText,
            TooltipText: string.Join(Environment.NewLine, tipLines),
            HitRate: validRate,
            IsKnown: true,
            IsEstimated: isEstimated,
            IsPartial: isPartial,
            HasBar: true,
            FillStar: fillStar,
            RemainderStar: remainderStar,
            ExactRatioText: exactRatio);
    }

    public static (string Text, string Tooltip, double? HitRate, bool IsKnown, bool IsEstimated) FormatRequestRow(
        string? coverage,
        CounterValue inputCounter,
        CounterValue cachedCounter,
        CounterValue? cacheWriteCounter = null)
    {
        var hasValidWrite = cacheWriteCounter is { Value: >= 0, Quality: MetricQuality.Reported or MetricQuality.Estimated };
        var writeNote = hasValidWrite
            ? Loc.F("Usage.CacheHit.TooltipCacheWriteNote",
                cacheWriteCounter!.Value!.Value.ToString("N0", CultureInfo.InvariantCulture),
                MetricText.QualityLabel(cacheWriteCounter.Quality))
            : null;

        if (!string.Equals(coverage, "self", StringComparison.Ordinal)
            || inputCounter.Quality is not (MetricQuality.Reported or MetricQuality.Estimated)
            || cachedCounter.Quality is not (MetricQuality.Reported or MetricQuality.Estimated)
            || inputCounter.Value is not > 0
            || cachedCounter.Value is not >= 0
            || cachedCounter.Value.Value > inputCounter.Value.Value)
        {
            var missingTip = writeNote is null
                ? Loc.T("Usage.CacheHit.TooltipRequestMissing")
                : $"{Loc.T("Usage.CacheHit.TooltipRequestMissing")}\n{writeNote}";
            return ("—", missingTip, null, false, false);
        }

        var (corePercent, rate) = FormatExactRatio(cachedCounter.Value.Value, inputCounter.Value.Value);
        var estimated = inputCounter.Quality == MetricQuality.Estimated || cachedCounter.Quality == MetricQuality.Estimated;
        var text = (estimated ? "≈" : string.Empty) + corePercent;

        var lines = new List<string>
        {
            Loc.F("Usage.CacheHit.RequestTooltipTitle", text),
            Loc.F("Usage.CacheHit.TooltipRequestTokensLine",
                cachedCounter.Value.Value.ToString("N0", CultureInfo.InvariantCulture),
                MetricText.QualityLabel(cachedCounter.Quality),
                inputCounter.Value.Value.ToString("N0", CultureInfo.InvariantCulture),
                MetricText.QualityLabel(inputCounter.Quality))
        };
        if (writeNote is not null) lines.Add(writeNote);

        return (text, string.Join(Environment.NewLine, lines), rate, true, estimated);
    }

    internal static (string PercentText, double Rate) FormatExactRatio(BigInteger cached, BigInteger input)
    {
        if (cached <= 0) return ("0.0%", 0d);
        if (cached >= input) return ("100.0%", 1d);

        var tenths = BigInteger.DivRem(cached * 1000, input, out var remainder);
        if (remainder * 2 >= input) tenths += 1;
        if (tenths >= 1000) tenths = 999;

        var whole = tenths / 10;
        var frac = tenths % 10;
        var text = $"{whole.ToString(CultureInfo.InvariantCulture)}.{frac.ToString(CultureInfo.InvariantCulture)}%";
        var rawRatio = (double)cached / (double)input;
        var rate = double.IsFinite(rawRatio) ? Math.Clamp(rawRatio, 0d, 0.999999999d) : (double)tenths / 1000d;
        return (text, rate);
    }

    private static (GridLength FillStar, GridLength RemainderStar) ComputeBarStars(double rate)
    {
        if (rate <= 0d) return (new GridLength(0, GridUnitType.Pixel), new GridLength(1, GridUnitType.Star));
        if (rate >= 1d) return (new GridLength(1, GridUnitType.Star), new GridLength(0, GridUnitType.Pixel));
        var clamped = Math.Clamp(rate, 0.02d, 0.98d);
        return (new GridLength(clamped, GridUnitType.Star), new GridLength(1d - clamped, GridUnitType.Star));
    }

    private static string? FormatSourceSummary(IReadOnlyList<string> sources, IReadOnlyList<string> estimatedSources)
    {
        if (sources.Count == 0) return null;
        var estSet = estimatedSources.Count > 0
            ? new HashSet<string>(estimatedSources, StringComparer.Ordinal)
            : null;
        var labels = sources.Select(s =>
        {
            var translated = TranslateSource(s);
            return estSet is not null && estSet.Contains(s)
                ? Loc.F("Usage.CacheHit.SourceEstimatedTag", translated)
                : translated;
        });
        return Loc.F("Usage.CacheHit.TooltipSourcesLine", string.Join(" · ", labels));
    }

    private static string TranslateSource(string source) => source switch
    {
        "receiver_usage_ledger" => Loc.T("Usage.CacheHit.Source.Ledger"),
        "run_telemetry" => Loc.T("Usage.CacheHit.Source.Run"),
        "receiver_request_usage" => Loc.T("Usage.CacheHit.Source.Request"),
        _ => source
    };

    private static bool TryParseNonNegative(string? text, out BigInteger value)
    {
        value = default;
        return !string.IsNullOrWhiteSpace(text)
            && BigInteger.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value)
            && value >= 0;
    }

    private static string FormatBigExact(BigInteger value) =>
        value.ToString("N0", CultureInfo.InvariantCulture);

    private static string ReadableBigTokens(BigInteger value)
    {
        if (value >= long.MinValue && value <= long.MaxValue)
            return MetricText.Readable((long)value);
        if (value <= (BigInteger)decimal.MaxValue && value >= (BigInteger)decimal.MinValue)
        {
            string[] units = ["", "k", "M", "B", "T", "P", "E"];
            var unit = 0;
            var scaled = Math.Abs((decimal)value);
            while (unit < units.Length - 1 && scaled >= 999.5m)
            {
                scaled /= 1000m;
                unit++;
            }
            var decimals = scaled >= 99.95m ? 0 : scaled >= 9.995m ? 1 : 2;
            return (value < 0 ? "-" : string.Empty)
                + Math.Round(scaled, decimals, MidpointRounding.AwayFromZero).ToString("0.##", CultureInfo.InvariantCulture)
                + units[unit];
        }
        return MetricText.Readable(value);
    }
}
