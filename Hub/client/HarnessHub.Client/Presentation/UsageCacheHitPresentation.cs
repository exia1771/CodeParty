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
    public static UsageCacheHitDisplay EmptyUnknown()
    {
        return new UsageCacheHitDisplay(
            PrimaryText: "—",
            StateBadge: Loc.T("Update.0057"),
            SubtitleText: Loc.T("Usage.CacheHit.NoSamples"),
            TooltipText: Loc.T("Usage.CacheHit.TooltipMissingSummary"),
            HitRate: null,
            IsKnown: false,
            IsEstimated: false,
            IsPartial: false,
            HasBar: false,
            FillStar: new GridLength(0, GridUnitType.Pixel),
            RemainderStar: new GridLength(1, GridUnitType.Star),
            ExactRatioText: null);
    }

    public static UsageCacheHitDisplay EmptyUnknownRequestTokens() => new(
        PrimaryText: "—",
        StateBadge: Loc.T("Update.0057"),
        SubtitleText: Loc.T("Usage.Requests.CacheRead.NoPairedSamples"),
        TooltipText: $"{Loc.T("Usage.Requests.CacheRead.TooltipMissing")}{Environment.NewLine}{Loc.T("Usage.Requests.CacheRead.TooltipScopeNote")}",
        HitRate: null,
        IsKnown: false,
        IsEstimated: false,
        IsPartial: false,
        HasBar: false,
        FillStar: new GridLength(0, GridUnitType.Pixel),
        RemainderStar: new GridLength(1, GridUnitType.Star),
        ExactRatioText: null);

    public static UsageCacheHitDisplay FormatSummary(UsageCacheHitSummary? summary)
    {
        if (summary is null)
            return EmptyUnknown();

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
            return EmptyUnknown();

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

        AppendSamplesAndSources(tipLines, summary);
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

    /// <summary>
    /// Formats request-page <see cref="UsageCacheHitSummary"/> as cached-read token counts (no cache hit rate %)
    /// while making filtered-scope paired sample coverage explicit.
    /// </summary>
    public static UsageCacheHitDisplay FormatRequestSummaryTokens(UsageCacheHitSummary? summary)
    {
        if (summary is null)
            return EmptyUnknownRequestTokens();

        if (summary.SampleCount <= 0 || !TryParseNonNegative(summary.CachedInputTokens, out var cachedBig))
        {
            var subtitle = summary.RecordCount > 0
                ? Loc.F("Usage.CacheHit.NoPairedRecords", MetricText.Readable(summary.RecordCount))
                : Loc.T("Usage.Requests.CacheRead.NoPairedSamples");
            var lines = new List<string>
            {
                summary.RecordCount > 0
                    ? Loc.F("Usage.Requests.CacheRead.TooltipZeroPaired", summary.RecordCount.ToString("N0", CultureInfo.InvariantCulture))
                    : Loc.T("Usage.Requests.CacheRead.TooltipMissing"),
                Loc.T("Usage.Requests.CacheRead.TooltipScopeNote")
            };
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

        var isEstimated = summary.EstimatedSampleCount > 0
            || string.Equals(summary.Quality, "estimated", StringComparison.OrdinalIgnoreCase);
        var isPartial = string.Equals(summary.Completeness, "partial", StringComparison.OrdinalIgnoreCase)
            || (summary.RecordCount > 0 && summary.SampleCount < summary.RecordCount);

        var primary = (isEstimated ? "≈" : string.Empty) + ReadableBigTokens(cachedBig);
        var badge = isPartial
            ? Loc.T("Usage.Requests.CacheRead.BadgePartialPaired")
            : isEstimated ? Loc.T("Ui.0099") : Loc.T("Usage.Requests.CacheRead.BadgePaired");

        var subtitleText = isPartial && summary.RecordCount > 0
            ? Loc.F("Usage.Requests.CacheRead.PartialPairedSubtitle",
                MetricText.Readable(summary.SampleCount),
                MetricText.Readable(summary.RecordCount))
            : Loc.F("Usage.Requests.CacheRead.PairedSubtitle",
                MetricText.Readable(summary.SampleCount));

        var qualityLabel = isEstimated ? Loc.T("Ui.0099") : Loc.T("Usage.0245");
        var tipLines = new List<string>
        {
            Loc.F("Usage.Requests.CacheRead.TooltipHeader", FormatBigExact(cachedBig), qualityLabel)
        };
        if (TryParseNonNegative(summary.InputTokens, out var exactInput))
            tipLines.Add(Loc.F("Usage.Requests.CacheRead.TooltipPairedInput", FormatBigExact(exactInput)));

        AppendSamplesAndSources(tipLines, summary);
        tipLines.Add(Loc.T("Usage.Requests.CacheRead.TooltipScopeNote"));

        return new UsageCacheHitDisplay(
            PrimaryText: primary,
            StateBadge: badge,
            SubtitleText: subtitleText,
            TooltipText: string.Join(Environment.NewLine, tipLines),
            HitRate: null,
            IsKnown: true,
            IsEstimated: isEstimated,
            IsPartial: isPartial,
            HasBar: false,
            FillStar: new GridLength(0, GridUnitType.Pixel),
            RemainderStar: new GridLength(1, GridUnitType.Star),
            ExactRatioText: null);
    }

    /// <summary>
    /// Formats an individual request row's cached-read hit tokens directly from <c>Entry.Usage.CachedInputTokens</c>
    /// (preserving real 0, marking estimated with "≈", using "—" when unknown, and never counting cache writes).
    /// </summary>
    public static (string Text, string Tooltip, bool IsKnown, bool IsEstimated) FormatRequestRowTokens(
        CounterValue? cachedCounter,
        CounterValue? cacheWriteCounter = null)
    {
        var writeNote = cacheWriteCounter is { Value: { } writeCount and >= 0, Quality: (MetricQuality.Reported or MetricQuality.Estimated) and var writeQuality }
            ? Loc.F("Usage.Requests.CacheRead.RowTooltipCacheWrite",
                writeCount.ToString("N0", CultureInfo.InvariantCulture),
                MetricText.QualityLabel(writeQuality))
            : null;

        if (cachedCounter is not { Value: { } count and >= 0, Quality: (MetricQuality.Reported or MetricQuality.Estimated) and var quality })
        {
            var missingTip = writeNote is null
                ? Loc.T("Usage.Requests.CacheRead.RowTooltipUnknown")
                : $"{Loc.T("Usage.Requests.CacheRead.RowTooltipUnknown")}{Environment.NewLine}{writeNote}";
            return ("—", missingTip, false, false);
        }

        var estimated = quality == MetricQuality.Estimated;
        var text = (estimated ? "≈" : string.Empty) + MetricText.Readable(count);
        var tip = Loc.F(
            "Usage.Requests.CacheRead.RowTooltipValue",
            count.ToString("N0", CultureInfo.InvariantCulture),
            MetricText.QualityLabel(quality));
        if (writeNote is not null)
            tip += $"{Environment.NewLine}{writeNote}";

        return (text, tip, true, estimated);
    }

    private static void AppendSamplesAndSources(List<string> tipLines, UsageCacheHitSummary summary)
    {
        var sampleLine = Loc.F("Usage.CacheHit.TooltipSamplesLine",
            summary.SampleCount.ToString("N0", CultureInfo.InvariantCulture),
            summary.RecordCount.ToString("N0", CultureInfo.InvariantCulture));
        if (summary.EstimatedSampleCount > 0)
            sampleLine += Loc.F("Usage.CacheHit.TooltipEstimatedSamplesSuffix", summary.EstimatedSampleCount.ToString("N0", CultureInfo.InvariantCulture));
        tipLines.Add(sampleLine);

        if (FormatSourceSummary(summary.Sources, summary.EstimatedSources) is { Length: > 0 } sourcesText)
            tipLines.Add(sourcesText);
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
