using System.Globalization;
using System.Numerics;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Presentation;
using HarnessHub.Contracts.Admin;

namespace HarnessHub.Client.ViewModels;

internal sealed record UsageActivityFact(string Icon, string Label, string Value);

internal sealed record UsageActivityDay(DateOnly Date, bool InRange, decimal? Value, string Title,
    UsageActivityFact[] Facts, bool Partial = false, string? Note = null)
{
    public DateOnly End { get; init; } = Date;
    public bool Contains(DateOnly date) => date >= Date && date <= End;
    public bool HasRecord => Facts.Length != 0;
    public string AccessibleText => string.Join(Environment.NewLine, new[] { Title, Partial ? Loc.T("Usage.0106") : null }
        .Concat(Facts.Select(f => $"{f.Label} {f.Value}")).Append(Note).Where(s => !string.IsNullOrEmpty(s)));
}

internal enum UsageActivityUnit { Day, Week, Month, Quarter, Year }

internal sealed record UsageActivityPage(
    DateOnly Start, DateOnly End, int Index, int Count, UsageActivityDay[] Days, UsageActivityDay? Undated,
    UsageActivityUnit Unit = UsageActivityUnit.Day)
{
    public bool Aggregated => Unit != UsageActivityUnit.Day;
}

public sealed partial class UsageDashboardViewModel
{
    private const int MaxActivityPeriods = 24;

    private static (DateOnly Start, DateOnly End) ActivityRange(UsageDashboardView view)
    {
        var dated = view.ByDay.Where(day => !day.DateUnknown && day.Date.HasValue).Select(day => day.Date!.Value);
        var start = view.From is { } from ? DateOnly.FromDateTime(from.LocalDateTime)
            : dated.DefaultIfEmpty(DateOnly.FromDateTime(view.GeneratedAt.LocalDateTime)).Min();
        var end = view.To is { } to ? DateOnly.FromDateTime(to.AddTicks(-1).LocalDateTime)
            : dated.DefaultIfEmpty(start).Max();
        return (start, end < start ? start : end);
    }

    // One calendar and one trend over the same local intervals. Keep the existing daily pages
    // available for inspection even when the initial view covers years.
    internal UsageActivityPage? GetActivityPage(int index, bool daily = false)
    {
        if (CurrentView is not { } view) return null;
        var (start, end) = ActivityRange(view);
        var dated = view.ByDay.Where(day => !day.DateUnknown && day.Date >= start && day.Date <= end)
            .ToDictionary(day => day.Date!.Value);
        var unknown = view.ByDay.FirstOrDefault(day => day.DateUnknown || day.Date is null);
        var undated = unknown is null ? null : ActivitySample(default, Loc.T("Usage.0237"), unknown);
        var lastSunday = end.DayNumber + (7 - (int)end.DayOfWeek) % 7;
        var length = lastSunday - start.DayNumber + 1;
        var unit = ActivityUnit(start, end);
        if (!daily && unit != UsageActivityUnit.Day)
        {
            var periods = new List<UsageActivityDay>();
            var first = PeriodIndex(start, unit);
            var last = PeriodIndex(end, unit);
            // Very long histories use whole multi-year intervals, never thousands of controls.
            var stride = (last - first) / MaxActivityPeriods + 1;
            var samples = dated.ToLookup(pair => (PeriodIndex(pair.Key, unit) - first) / stride, pair => pair.Value);
            var from = start;
            for (var i = first; i <= last; i += stride)
            {
                var to = i + stride > last ? end : PeriodStart(i + stride, unit).AddDays(-1);
                periods.Add(ActivityPeriod(from, to, samples[periods.Count].ToArray()));
                if (to < end) from = to.AddDays(1);
            }
            return new(start, end, 0, 1, periods.ToArray(), undated, unit);
        }

        var pageSize = length <= 35 ? 35 : 42;
        var pageCount = (length + pageSize - 1) / pageSize;
        index = Math.Clamp(index, 0, pageCount - 1);
        var pageStart = Math.Max(0, lastSunday - (index + 1) * pageSize + 1);
        var days = new UsageActivityDay[Math.Min(pageSize, DateOnly.MaxValue.DayNumber - pageStart + 1)];
        for (var i = 0; i < days.Length; i++)
        {
            var date = DateOnly.FromDayNumber(pageStart + i);
            var title = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            days[i] = date < start || date > end
                ? new(date, false, null, title, [])
                : dated.TryGetValue(date, out var data)
                    ? ActivitySample(date, title, data)
                    : new(date, true, null, title, [], Note: Loc.T("Usage.0135"));
        }
        return new(start, end, index, pageCount, days, undated);
    }

    internal static UsageActivityUnit ActivityUnit(DateOnly start, DateOnly end)
    {
        // DateOnly day zero is a Monday. Count the partially covered end periods as well.
        var weeks = (end.DayNumber / 7) - (start.DayNumber / 7) + 1;
        if (weeks <= 6) return UsageActivityUnit.Day;
        if (weeks <= MaxActivityPeriods) return UsageActivityUnit.Week;
        if (PeriodIndex(end, UsageActivityUnit.Month) - PeriodIndex(start, UsageActivityUnit.Month) < MaxActivityPeriods)
            return UsageActivityUnit.Month;
        return PeriodIndex(end, UsageActivityUnit.Quarter) - PeriodIndex(start, UsageActivityUnit.Quarter) < MaxActivityPeriods
            ? UsageActivityUnit.Quarter : UsageActivityUnit.Year;
    }

    private static int PeriodIndex(DateOnly date, UsageActivityUnit unit) => unit switch
    {
        UsageActivityUnit.Week => date.DayNumber / 7,
        UsageActivityUnit.Month => (date.Year - 1) * 12 + date.Month - 1,
        UsageActivityUnit.Quarter => (date.Year - 1) * 4 + (date.Month - 1) / 3,
        UsageActivityUnit.Year => date.Year - 1,
        _ => date.DayNumber
    };

    private static DateOnly PeriodStart(int index, UsageActivityUnit unit) => unit switch
    {
        UsageActivityUnit.Week => DateOnly.FromDayNumber(index * 7),
        UsageActivityUnit.Month => new(index / 12 + 1, index % 12 + 1, 1),
        UsageActivityUnit.Quarter => new(index / 4 + 1, index % 4 * 3 + 1, 1),
        UsageActivityUnit.Year => new(index + 1, 1, 1),
        _ => DateOnly.FromDayNumber(index)
    };

    internal UsageActivityDay ActivityPeriod(DateOnly from, DateOnly to, UsageDashboardDayView[] rows)
    {
        var title = FormattableString.Invariant($"{from:yyyy-MM-dd} – {to:yyyy-MM-dd}");
        if (rows.Length == 0) return new(from, true, null, title, [], Note: Loc.T("Usage.0135")) { End = to };
        if (rows.Length == 1) return ActivitySample(from, title, rows[0]) with { End = to };

        // Missing days are not zero-valued records. Never substitute zero for an unknown metric.
        var tokens = rows.Where(row => row.TotalTokens.Value.HasValue).Select(row => row.TotalTokens).ToArray();
        var partial = tokens.Length != rows.Length || rows.Any(row =>
            row.Completeness == "partial" || row.TotalTokens.Completeness == "partial"
            || (row.CostByCurrency.Count == 0 && !IsExplicitZeroUsage(row)));
        var cost = ExchangeRateConverter.ConvertCosts(MergeBucketCosts(rows.SelectMany(row => row.CostByCurrency).ToList()),
            rows.All(IsExplicitZeroUsage), partial ? "partial" : "complete", SelectedDisplayCurrency, ExchangeRateSnapshot);
        return ActivityPoint(from, title, tokens.Length == 0 ? null : tokens.Sum(t => (decimal)t.Value!.Value),
            tokens.Any(t => t.Quality == "estimated"), rows.Sum(row => (decimal)row.TurnCount),
            cost, ActivityCache(rows), partial) with { End = to };
    }

    // Only paired token counts can be combined. Averaging percentages gives quiet days too much weight.
    private static UsageCacheHitDisplay ActivityCache(UsageDashboardDayView[] rows)
    {
        BigInteger input = 0, cached = 0;
        long samples = 0, records = 0;
        bool estimated = false, partial = false;
        foreach (var day in rows)
        {
            if (day.CacheHits is not { } hit)
            {
                partial = true;
                continue;
            }
            records += hit.RecordCount;
            if (hit.SampleCount <= 0 ||
                !BigInteger.TryParse(hit.InputTokens, NumberStyles.None, CultureInfo.InvariantCulture, out var total) || total <= 0 ||
                !BigInteger.TryParse(hit.CachedInputTokens, NumberStyles.None, CultureInfo.InvariantCulture, out var read) || read > total)
            {
                partial = true;
                continue;
            }
            input += total;
            cached += read;
            samples += hit.SampleCount;
            estimated |= hit.EstimatedSampleCount > 0 || hit.Quality == "estimated";
            partial |= hit.Completeness == "partial";
        }
        return UsageCacheHitPresentation.FormatSummary(new UsageCacheHitSummary
        {
            InputTokens = input.ToString(CultureInfo.InvariantCulture),
            CachedInputTokens = cached.ToString(CultureInfo.InvariantCulture),
            SampleCount = samples, RecordCount = records,
            Quality = estimated ? "estimated" : "reported", Completeness = partial ? "partial" : "complete"
        });
    }

    private UsageActivityDay ActivitySample(DateOnly date, string title, UsageDashboardDayView day) =>
        ActivityPoint(date, title, day.TotalTokens.Value, day.TotalTokens.Quality == "estimated", day.TurnCount,
            ConvertLedgerCost(day), UsageCacheHitPresentation.FormatSummary(day.CacheHits),
            day.Completeness == "partial" || day.TotalTokens.Completeness == "partial");

    private UsageActivityDay ActivityPoint(DateOnly date, string title, decimal? tokens, bool estimated, decimal turns,
        CurrencyConversionResult cost, UsageCacheHitDisplay cache, bool partial)
    {
        decimal? value = LedgerMetric switch
        {
            "cost" => cost.Amount,
            "turns" => turns,
            "rate" => (decimal?)cache.HitRate * 100m,
            _ => tokens
        };
        var tokenText = tokens?.ToString("N0", Loc.Culture) ?? "—";
        if (tokens.HasValue && estimated) tokenText = "≈" + tokenText;
        var costText = cost.Amount is not { } amount ? "—" : amount != 0 && Math.Abs(amount) < 0.01m
            ? ExchangeRateConverter.FormatAmount(amount) : amount.ToString("N2", CultureInfo.InvariantCulture);
        return new(date, true, value, title,
        [
            new("Token", Loc.T("Usage.0056"), tokenText),
            new("Wallet", Loc.F("Usage.0058", SelectedDisplayCurrency), costText),
            new("Chat", Loc.T("Usage.0182"), turns.ToString("N0", Loc.Culture)),
            new("Cache", Loc.T("Usage.CacheHit.Title"), cache.PrimaryText)
        ], partial || cache.IsPartial || cost.IsPartial,
            cost.IsMissingRate ? cost.TooltipText : null);
    }

    internal static string ActivityAxisLabel(decimal number, string metric)
    {
        if (metric == "rate") return $"{number:0}%";
        if (number >= 1000 && number <= long.MaxValue) return MetricText.Readable((long)number);
        if (number is > 0 and < 0.001m) return number.ToString("0.#E+0", CultureInfo.InvariantCulture);
        return ExchangeRateConverter.FormatAmount(number);
    }
}
