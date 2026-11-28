using System.Globalization;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Presentation;

/// <summary>
/// Display wording for reported metrics. Missing values never collapse to zero; see
/// docs/前端开发文档.md §8 for the required wording of each data quality.
/// </summary>
public static class MetricText
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly string[] CountUnits = ["", "k", "M", "B", "T", "P", "E"];
    private static readonly string[] DurationUnits = ["ms", "s", "min", "h", "d"];
    private static readonly double[] DurationDivisors = [1000d, 60d, 60d, 24d];
    private const long CodexContextBaseline = 12_000;

    public static string QualityLabel(MetricQuality quality) => quality switch
    {
        MetricQuality.Reported => Loc.T("Ui.0042"),
        MetricQuality.Estimated => Loc.T("Ui.0099"),
        MetricQuality.Configured => Loc.T("Usage.0017"),
        MetricQuality.Unknown => Loc.T("Usage.0018"),
        MetricQuality.Unsupported => Loc.T("Usage.0019"),
        MetricQuality.NotApplicable => Loc.T("Usage.0020"),
        _ => Loc.T("Usage.0018")
    };

    /// <summary>Short value for compact summaries, e.g. "48k", "约 48k", "未提供".</summary>
    public static string Tokens(CounterValue counter)
    {
        if (counter.Value is not { } value)
        {
            return MissingShort(counter.Quality);
        }

        var text = Abbreviate(value);
        return counter.Quality == MetricQuality.Estimated ? Loc.F("Usage.0021", text) : text;
    }

    /// <summary>
    /// Detail value for tooltips, detail lists and accessible names: human readable with three significant digits,
    /// e.g. "48.2k", "1.23M" (2026-11-07 user: “上下文等其它显示数量的换成人类可读显示”).
    /// </summary>
    public static string TokensFull(CounterValue counter)
    {
        if (counter.Value is not { } value)
        {
            return MissingShort(counter.Quality);
        }

        var text = Readable(value);
        return counter.Quality == MetricQuality.Estimated ? Loc.F("Usage.0021", text) : text;
    }

    /// <summary>
    /// Human-readable count with three significant digits: 999 → "999", 12,345 → "12.3k", 48,213 → "48.2k",
    /// 128,000 → "128k", 1,234,567 → "1.23M", 2.5e9 → "2.5B". Trailing zeros are dropped; never rounds up into "1000k".
    /// </summary>
    public static string Readable(long value)
    {
        // Decimal preserves the exact boundary for integral counts, even at long.MaxValue.
        var scaled = Math.Abs((decimal)value);
        var unit = 0;
        while (unit < CountUnits.Length - 1 && scaled >= 999.5m)
        {
            scaled /= 1000m;
            unit++;
        }
        var decimals = scaled >= 99.95m ? 0 : scaled >= 9.995m ? 1 : 2;
        return (value < 0 ? "-" : string.Empty)
            + Math.Round(scaled, decimals, MidpointRounding.AwayFromZero).ToString("0.##", Invariant)
            + CountUnits[unit];
    }

    /// <inheritdoc cref="Readable(long)"/>
    public static string Readable(int value) => Readable((long)value);

    /// <inheritdoc cref="Readable(long)"/>
    public static string Readable(System.Numerics.BigInteger value) =>
        value >= long.MinValue && value <= long.MaxValue ? Readable((long)value)
        : (value < 0 ? "-" : string.Empty) + ((double)System.Numerics.BigInteger.Abs(value) / 1_000_000_000d).ToString("0", Invariant) + "B";

    /// <summary>Compact rate with a stable denominator; very small positive values remain distinct from zero.</summary>
    public static string ReadableTokenRate(double tokensPerSecond)
    {
        if (!double.IsFinite(tokensPerSecond) || tokensPerSecond < 0) return "—";
        var scaled = tokensPerSecond;
        var unit = 0;
        while (unit < CountUnits.Length - 1 && scaled >= 999.5d)
        {
            scaled = Math.Max(1d, scaled / 1000d);
            unit++;
        }
        return FormatMantissa(scaled) + CountUnits[unit] + " tok/s";
    }

    /// <summary>Compact duration from the original milliseconds using natural time units.</summary>
    public static string ReadableDuration(double milliseconds)
    {
        if (!double.IsFinite(milliseconds) || milliseconds < 0) return "—";
        var scaled = milliseconds;
        var unit = 0;
        // Promote at the rounding boundary too: a display such as "60 s" should instead say "1 min".
        while (unit < DurationDivisors.Length)
        {
            var divisor = DurationDivisors[unit];
            var roundedBoundary = divisor >= 100d ? divisor - 0.5d : divisor - 0.05d;
            if (scaled < roundedBoundary) break;
            scaled = Math.Max(1d, scaled / divisor);
            unit++;
        }
        return $"{FormatMantissa(scaled)} {DurationUnits[unit]}";
    }

    private static string FormatMantissa(double nonnegative)
    {
        // G3 keeps fractions below 1 (including tiny positive timings/rates) and extreme magnitudes honest.
        if (nonnegative < 1d || nonnegative >= 1000d) return nonnegative.ToString("G3", Invariant);
        var decimals = nonnegative >= 99.95d ? 0 : nonnegative >= 9.995d ? 1 : 2;
        return Math.Round(nonnegative, decimals, MidpointRounding.AwayFromZero).ToString("0.##", Invariant);
    }

    public static string Abbreviate(long value)
    {
        // Thresholds sit just below the rounding edge so 999,950 reads "1M", not "1000k".
        return value switch
        {
            >= 999_500 => (value / 1_000_000d).ToString(value >= 9_950_000 ? "0" : "0.#", Invariant) + "M",
            >= 1_000 => (value / 1_000d).ToString(value >= 9_950 ? "0" : "0.#", Invariant) + "k",
            _ => value.ToString(Invariant)
        };
    }

    public static string Cost(RuntimeCost cost)
    {
        if (cost.Amount is null || cost.Currency is null
            || !decimal.TryParse(cost.Amount, NumberStyles.Number, Invariant, out var amount))
        {
            return MissingShort(cost.Quality);
        }

        var text = amount switch
        {
            < 0m => $"-{cost.Currency} {Math.Abs(amount).ToString("0.00", Invariant)}",
            0m => $"{cost.Currency} 0.00",
            < 0.001m => $"< {cost.Currency} 0.001",
            < 0.01m => $"{cost.Currency} {amount.ToString("0.000", Invariant)}",
            _ => $"{cost.Currency} {amount.ToString("0.00", Invariant)}"
        };

        return cost.Quality == MetricQuality.Estimated ? Loc.F("Usage.0021", text) : text;
    }

    /// <summary>
    /// Used and window are comparable only roughly: an estimated value on either side, a configured
    /// (declared, not confirmed) window, or an estimated-window basis.
    /// </summary>
    public static bool IsContextApproximate(RuntimeContext context) =>
        context.Basis == ContextBasis.EstimatedWindow
        || context.UsedTokens.Quality == MetricQuality.Estimated
        || context.WindowTokens.Quality is MetricQuality.Estimated or MetricQuality.Configured;

    public static string ContextShort(RuntimeContext context)
    {
        var used = Tokens(context.UsedTokens);
        if (context.WindowTokens.Value is not { } window)
        {
            return Loc.F("Usage.0022", used);
        }

        // Not comparable: show both numbers but no "used / window" that reads like a share.
        if (context.Basis == ContextBasis.Unknown)
        {
            return Loc.F("Usage.0023", used, Abbreviate(window));
        }

        if (UsesCodexContextBaseline(context)) return $"{used} / {Abbreviate(window)}";
        return IsContextApproximate(context) ? Loc.F("Usage.0024", used, Abbreviate(window)) : $"{used} / {Abbreviate(window)}";
    }

    public static bool UsesCodexContextBaseline(RuntimeContext context) =>
        context.UsedTokens.Source == "codex.thread_token_usage.last_total_tokens";

    /// <summary>
    /// Context share using the reporting source's convention, or null for incomparable values.
    /// The generic used/window ratio may exceed 1.
    /// </summary>
    public static double? ContextRatio(RuntimeContext context)
    {
        if (context.Basis == ContextBasis.Unknown
            || context.UsedTokens.Value is not { } used || context.WindowTokens.Value is not { } window || window <= 0)
        {
            return null;
        }

        if (!UsesCodexContextBaseline(context)) return (double)used / window;
        if (window <= CodexContextBaseline) return 1;

        // Match the Codex status line: round the percentage remaining, then subtract from 100.
        var effectiveWindow = window - CodexContextBaseline;
        var remaining = Math.Clamp(window - Math.Max(used, CodexContextBaseline), 0, effectiveWindow);
        var remainingPercent = Math.Round((double)remaining / effectiveWindow * 100, MidpointRounding.AwayFromZero);
        return (100 - remainingPercent) / 100;
    }

    public static long? ContextRemaining(RuntimeContext context)
    {
        if (ContextRatio(context) is null || context.UsedTokens.Value is not { } used || context.WindowTokens.Value is not { } window)
            return null;
        return Math.Max(0, window - (UsesCodexContextBaseline(context) ? Math.Max(used, CodexContextBaseline) : used));
    }

    /// <summary>Percent text from the unclamped ratio; tiny positive shares read "&lt;1%", never "0%".</summary>
    public static string ContextPercent(RuntimeContext context)
    {
        if (ContextRatio(context) is not { } ratio)
        {
            return string.Empty;
        }

        var text = ratio is > 0 and < 0.01 ? "<1%" : $"{Math.Round(ratio * 100)}%";
        return IsContextApproximate(context) ? Loc.F("Usage.0021", text) : text;
    }

    public static string ModelBasisLabel(ModelBasis basis) => basis switch
    {
        ModelBasis.Effective => Loc.T("Usage.0025"),
        ModelBasis.Configured => Loc.T("Usage.0017"),
        _ => Loc.T("Usage.0018")
    };

    public static string ReasoningText(RuntimeReasoning reasoning) => reasoning.Basis switch
    {
        ReasoningBasis.Unsupported => Loc.T("Usage.0026"),
        ReasoningBasis.NotApplicable => Loc.T("Usage.0020"),
        // No explicit effort: the Harness's own native setting applies (2026-11-08 user: 显示为默认).
        _ when string.IsNullOrWhiteSpace(reasoning.EffortRaw) => Loc.T("Usage.0027"),
        ReasoningBasis.Configured => Loc.F("Usage.0028", reasoning.EffortRaw),
        ReasoningBasis.Unknown => Loc.F("Usage.0029", reasoning.EffortRaw),
        _ => reasoning.EffortRaw
    };

    public static string ActivityLabel(ActivityState state) => state switch
    {
        ActivityState.Idle => Loc.T("Usage.0030"),
        ActivityState.Thinking => Loc.T("Usage.0031"),
        ActivityState.Planning => Loc.T("Usage.0032"),
        ActivityState.Working => Loc.T("Usage.0033"),
        ActivityState.Waiting => Loc.T("Ui.0055"),
        ActivityState.Reviewing => Loc.T("Usage.0034"),
        ActivityState.Blocked => Loc.T("Usage.0035"),
        ActivityState.Completed => Loc.T("Ui.0063"),
        ActivityState.Failed => Loc.T("Ui.0061"),
        ActivityState.Interrupted => Loc.T("Usage.0036"),
        _ => Loc.T("Usage.0037")
    };

    public static string CoverageLabel(UsageCoverage coverage) => coverage switch
    {
        UsageCoverage.Subtree => Loc.T("Usage.0038"),
        _ => Loc.T("Usage.0039")
    };

    public static string ChildrenSummary(ChildrenVisibility visibility, int visibleCount, UsageCoverage coverage) => visibility switch
    {
        // Helpers that did report are always counted; "unknown" only means there may be more.
        ChildrenVisibility.Unknown when coverage == UsageCoverage.Subtree => visibleCount == 0
            ? Loc.T("Usage.0040")
            : Loc.F("Usage.0041", visibleCount),
        ChildrenVisibility.Unknown => visibleCount == 0
            ? Loc.T("Usage.0042")
            : Loc.F("Usage.0043", visibleCount),
        ChildrenVisibility.Partial => visibleCount == 0
            ? Loc.T("Usage.0044")
            : Loc.F("Usage.0045", visibleCount),
        _ when visibleCount == 0 => Loc.T("Usage.0046"),
        _ => Loc.F("Usage.0047", visibleCount)
    };

    public static string UpdatedAt(DateTimeOffset reportedAt, bool stale)
    {
        var localTime = reportedAt.ToLocalTime();
        var local = localTime.Date == DateTime.Today
            ? localTime.ToString("HH:mm", Invariant)
            : localTime.ToString(Loc.T("Usage.0048"), Invariant);
        return stale ? Loc.F("Usage.0049", local) : Loc.F("Usage.0050", local);
    }

    /// <summary>Aggregated token value from the service, e.g. "约 152k" or "已知 140k".</summary>
    public static string Summary(Contracts.Queries.UsageMetricSummary metric)
    {
        var quality = ParseQuality(metric.Quality);
        if (metric.Value is not { } value)
        {
            return MissingShort(quality);
        }

        var text = Abbreviate(value);
        return quality == MetricQuality.Estimated ? Loc.F("Usage.0021", text) : text;
    }

    public static string Summary(Contracts.Queries.UsageCostSummary cost) => Cost(new RuntimeCost
    {
        Amount = cost.Amount,
        Currency = cost.Currency,
        Quality = ParseQuality(cost.Quality),
        Coverage = UsageCoverage.Subtree
    });

    public static bool IsPartial(string completeness) => string.Equals(completeness, "partial", StringComparison.OrdinalIgnoreCase);

    public static MetricQuality ParseQuality(string quality) => quality switch
    {
        "reported" => MetricQuality.Reported,
        "estimated" => MetricQuality.Estimated,
        "configured" => MetricQuality.Configured,
        "unsupported" => MetricQuality.Unsupported,
        "not_applicable" => MetricQuality.NotApplicable,
        _ => MetricQuality.Unknown
    };

    private static string MissingShort(MetricQuality quality) => quality switch
    {
        MetricQuality.Unsupported => Loc.T("Usage.0026"),
        MetricQuality.NotApplicable => Loc.T("Usage.0020"),
        _ => Loc.T("Usage.0051")
    };
}
