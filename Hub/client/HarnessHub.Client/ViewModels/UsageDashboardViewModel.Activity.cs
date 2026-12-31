using System.Globalization;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Presentation;
using HarnessHub.Contracts.Admin;

namespace HarnessHub.Client.ViewModels;

internal sealed record UsageActivityFact(string Icon, string Label, string Value);

internal sealed record UsageActivityDay(DateOnly Date, bool InRange, decimal? Value, string Title,
    UsageActivityFact[] Facts, bool Partial = false, string? Note = null)
{
    public bool HasRecord => Facts.Length != 0;
    public string AccessibleText => string.Join(Environment.NewLine, new[] { Title, Partial ? Loc.T("Usage.0106") : null }
        .Concat(Facts.Select(f => $"{f.Label} {f.Value}")).Append(Note).Where(s => !string.IsNullOrEmpty(s)));
}

internal sealed record UsageActivityPage(
    DateOnly Start, DateOnly End, int Index, int Count, UsageActivityDay[] Days, UsageActivityDay? Undated);

public sealed partial class UsageDashboardViewModel
{
    // Keep both charts on the same whole weeks. Page zero ends on the last Sunday of the query.
    internal UsageActivityPage? GetActivityPage(int index)
    {
        if (CurrentView is not { } view) return null;
        var dated = view.ByDay.Where(day => !day.DateUnknown && day.Date.HasValue)
            .ToDictionary(day => day.Date!.Value);
        var start = view.From is { } from ? DateOnly.FromDateTime(from.LocalDateTime)
            : dated.Count > 0 ? dated.Keys.Min() : DateOnly.FromDateTime(view.GeneratedAt.LocalDateTime);
        var end = view.To is { } to ? DateOnly.FromDateTime(to.AddTicks(-1).LocalDateTime)
            : dated.Count > 0 ? dated.Keys.Max() : start;
        var lastSunday = end.DayNumber + (7 - (int)end.DayOfWeek) % 7;
        var length = lastSunday - start.DayNumber + 1;
        var pageSize = length <= 35 ? 35 : 42;
        var pageCount = (length + pageSize - 1) / pageSize;
        index = Math.Clamp(index, 0, pageCount - 1);
        var pageStart = Math.Max(0, lastSunday - (index + 1) * pageSize + 1);
        var days = new UsageActivityDay[pageSize];
        for (var i = 0; i < pageSize; i++)
        {
            var date = DateOnly.FromDayNumber(pageStart + i);
            var title = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            days[i] = date < start || date > end
                ? new(date, false, null, title, [])
                : dated.TryGetValue(date, out var data)
                    ? ActivitySample(date, title, data)
                    : new(date, true, null, title, [], Note: Loc.T("Usage.0135"));
        }
        var unknown = view.ByDay.FirstOrDefault(day => day.DateUnknown || day.Date is null);
        return new(start, end, index, pageCount, days,
            unknown is null ? null : ActivitySample(default, Loc.T("Usage.0237"), unknown));
    }

    private UsageActivityDay ActivitySample(DateOnly date, string title, UsageDashboardDayView day)
    {
        var tokens = day.TotalTokens;
        var cost = ConvertLedgerCost(day);
        var cache = UsageCacheHitPresentation.FormatSummary(day.CacheHits);
        decimal? value = LedgerMetric switch
        {
            "cost" => cost.Amount,
            "turns" => day.TurnCount,
            "rate" => (decimal?)cache.HitRate * 100m,
            _ => tokens.Value
        };
        var tokenText = tokens.Value?.ToString("N0", Loc.Culture) ?? "—";
        if (tokens is { Value: not null, Quality: "estimated" }) tokenText = "≈" + tokenText;
        var costText = cost.Amount is not { } amount ? "—" : amount != 0 && Math.Abs(amount) < 0.01m
            ? ExchangeRateConverter.FormatAmount(amount) : amount.ToString("N2", CultureInfo.InvariantCulture);
        return new(date, true, value, title,
        [
            new("Token", Loc.T("Usage.0056"), tokenText),
            new("Wallet", Loc.F("Usage.0058", SelectedDisplayCurrency), costText),
            new("Chat", Loc.T("Usage.0182"), day.TurnCount.ToString("N0", Loc.Culture)),
            new("Cache", Loc.T("Usage.CacheHit.Title"), cache.PrimaryText)
        ], day.Completeness == "partial" || tokens.Completeness == "partial" || cache.IsPartial || cost.IsPartial,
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
