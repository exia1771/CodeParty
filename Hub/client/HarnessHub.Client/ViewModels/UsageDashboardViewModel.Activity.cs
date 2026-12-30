using System.Globalization;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Presentation;
using HarnessHub.Contracts.Admin;

namespace HarnessHub.Client.ViewModels;

internal sealed record UsageActivityDay(DateOnly Date, bool InRange, decimal? Value, string Tooltip, bool HasRecord = false);

internal sealed record UsageActivityPage(
    DateOnly Start, DateOnly End, int Index, int Count, UsageActivityDay[] Days, string? UndatedTooltip);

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
            var title = $"{date:yyyy-MM-dd}";
            days[i] = date < start || date > end
                ? new(date, false, null, title)
                : dated.TryGetValue(date, out var data)
                    ? ActivitySample(date, title, data)
                    : new(date, true, null, $"{title}\n{Loc.T("Usage.0135")}");
        }
        var unknown = view.ByDay.FirstOrDefault(day => day.DateUnknown || day.Date is null);
        return new(start, end, index, pageCount, days,
            unknown is null ? null : ActivitySample(default, Loc.T("Usage.0237"), unknown).Tooltip);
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
        if (day.Completeness == "partial" || tokens.Completeness == "partial" || cache.IsPartial || cost.IsPartial)
            title += $" · {Loc.T("Usage.0106")}";
        var tooltip = $"{title}\n{Loc.T("Usage.0056")}   {tokenText}\n"
            + $"{Loc.F("Usage.0058", SelectedDisplayCurrency)}   {costText}\n"
            + $"{Loc.T("Usage.0182")}   {day.TurnCount.ToString("N0", Loc.Culture)}\n"
            + $"{Loc.T("Usage.CacheHit.Title")}   {cache.PrimaryText}";
        if (cost.IsMissingRate) tooltip += "\n" + cost.TooltipText;
        return new(date, true, value, tooltip, HasRecord: true);
    }

    internal static string ActivityAxisLabel(decimal number, string metric)
    {
        if (metric == "rate") return $"{number:0}%";
        if (number >= 1000 && number <= long.MaxValue) return MetricText.Readable((long)number);
        if (number is > 0 and < 0.001m) return number.ToString("0.#E+0", CultureInfo.InvariantCulture);
        return ExchangeRateConverter.FormatAmount(number);
    }
}
