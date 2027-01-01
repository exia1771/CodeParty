using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Errors;

namespace HarnessHub.Client.ViewModels;

public sealed record UsageLedgerMetric(string Title, string Value, string Caption, string Tooltip,
    string? Badge = null, double? Fraction = null)
{
    public bool HasBadge => !string.IsNullOrWhiteSpace(Badge);
    public bool HasCaption => !string.IsNullOrEmpty(Caption);
    public bool HasBar => Fraction is not null;
    public GridLength Fill => new(Fraction ?? 0, GridUnitType.Star);
    public GridLength Rest => new(1 - (Fraction ?? 0), GridUnitType.Star);
}

public sealed record UsageLedgerRow(
    string Name, string Model, MemberViewModel? Friend, UsageDashboardTotals Data,
    CurrencyConversionResult Converted, UsageCacheHitDisplay Cache, string Tooltip, bool IsTotal = false)
{
    public string Initial => StringInfo.GetNextTextElement(Name);
    public long? Tokens => Data.TotalTokens.Value;
    public decimal? Cost => Converted.Amount;
    public string TotalText => Count(Tokens);
    public string InputText => Count(Data.InputTokens.Value);
    public string OutputText => Count(Data.OutputTokens.Value);
    public string TurnsText => Data.TurnCount.ToString("N0", CultureInfo.InvariantCulture);
    public string CacheText => Cache.PrimaryText;
    public string CostText => Cost is not { } value ? "—" : value != 0 && Math.Abs(value) < 0.01m
        ? ExchangeRateConverter.FormatAmount(value) : value.ToString("N2", CultureInfo.InvariantCulture);

    private static string Count(long? n) => n switch
    {
        >= 1_000_000_000 and < 1_000_000_000_000 => (n.Value / 1_000_000_000m).ToString("0.##", CultureInfo.InvariantCulture) + "B",
        >= 1_000_000 and < 1_000_000_000 => (n.Value / 1_000_000m).ToString("0.##", CultureInfo.InvariantCulture) + "M",
        { } value => MetricText.Readable(value),
        _ => "—"
    };
}

// The date picker keeps a stable Shift anchor across successive selections.
internal sealed record UsageDaySelection(DateOnly[] Dates, DateOnly? Anchor, DateOnly? Active)
{
    public static readonly UsageDaySelection Empty = new([], null, null);
    public const int Limit = 366;
    public bool IsContinuous => Dates.Length > 0 && Dates[^1].DayNumber - Dates[0].DayNumber + 1 == Dates.Length;
    public bool Contains(DateOnly day) => Array.BinarySearch(Dates, day) >= 0;
    public static UsageDaySelection Single(DateOnly date) => new([date], date, date);

    public UsageDaySelection? Change(DateOnly date, ModifierKeys modifiers)
    {
        var add = modifiers.HasFlag(ModifierKeys.Control);
        if (modifiers.HasFlag(ModifierKeys.Shift) && Anchor is { } first)
        {
            var count = Math.Abs(date.DayNumber - first.DayNumber) + 1;
            if (count > Limit) return null;
            var range = Enumerable.Range(Math.Min(first.DayNumber, date.DayNumber), count).Select(DateOnly.FromDayNumber);
            var dates = add ? Dates.Union(range).Order().ToArray() : range.ToArray();
            return dates.Length > Limit ? null : new(dates, first, date);
        }
        if (!add) return Dates.Length == 1 && Contains(date) ? Empty : Single(date);
        if (Contains(date))
        {
            var remaining = Dates.Where(d => d != date).ToArray();
            return remaining.Length == 0 ? Empty : new(remaining, date, remaining.MinBy(d => Math.Abs(date.DayNumber - d.DayNumber)));
        }
        return Dates.Length >= Limit ? null : new(Dates.Append(date).Order().ToArray(), date, date);
    }
}

public sealed partial class UsageDashboardViewModel
{
    private readonly Dictionary<Guid, MemberViewModel> ledgerFriends = [];
    private UsageDashboardQuery? ledgerQuery;
    private UsageDashboardView? ledgerDayView;
    private CancellationTokenSource? dayRequest;
    private string ledgerMetric = "tokens";
    private string ledgerSort = "tokens";
    private bool ledgerDescending = true;

    internal UsageDashboardView? CurrentView => currentView;
    internal UsageDaySelection DaySelection { get; private set; } = UsageDaySelection.Empty;
    public DateOnly? LedgerDay => DaySelection.Active;
    public bool LedgerDayLoading => dayRequest is not null;
    public string? LedgerDayError { get; private set; }
    public bool HasLedgerDayError => !string.IsNullOrEmpty(LedgerDayError);
    public bool HasLedgerDay => LedgerDay.HasValue;
    public string LedgerDayText => DaySelection.Dates switch
    {
        [] => string.Empty,
        [var day] => day.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture),
        var days when DaySelection.IsContinuous => $"{days[0]:yyyy/MM/dd} – {days[^1]:yyyy/MM/dd}",
        var days => Loc.F("Usage.Range.Selected", days.Length)
    };
    public string LedgerRange => currentView is { From: { } from, To: { } to }
        ? from.LocalDateTime.Year == to.LocalDateTime.AddTicks(-1).Year
            ? $"{from.LocalDateTime:MM/dd} – {to.LocalDateTime.AddTicks(-1):MM/dd}"
            : $"{from.LocalDateTime:yyyy/MM/dd} – {to.LocalDateTime.AddTicks(-1):yyyy/MM/dd}"
        : TimeWindowBadge;
    private readonly ObservableCollection<UsageLedgerRow> ledgerRows = [];
    public IReadOnlyList<UsageLedgerRow> LedgerRows => ledgerRows;
    public UsageLedgerRow? LedgerTotal { get; private set; }
    public string? LedgerNotice { get; private set => SetProperty(ref field, value); }
    public UsageLedgerMetric? LedgerTokens { get; private set => SetProperty(ref field, value); }
    public UsageLedgerMetric? LedgerEstimate { get; private set => SetProperty(ref field, value); }
    public UsageLedgerMetric? LedgerTurns { get; private set => SetProperty(ref field, value); }
    public UsageLedgerMetric? LedgerCache { get; private set => SetProperty(ref field, value); }

    public string LedgerMetric
    {
        get => ledgerMetric;
        set
        {
            if (value is not ("tokens" or "turns" or "cost" or "rate")) return;
            SetProperty(ref ledgerMetric, value);
            ledgerSort = value;
            ledgerDescending = true;
            OrderLedger();
        }
    }

    public void SortLedger(string key)
    {
        ledgerDescending = ledgerSort == key ? !ledgerDescending : key is not ("name" or "model");
        ledgerSort = key;
        if (key is "tokens" or "turns" or "cost" or "rate")
            SetProperty(ref ledgerMetric, key, nameof(LedgerMetric));
        OrderLedger();
    }

    public string LedgerSort => ledgerSort;
    public bool LedgerDescending => ledgerDescending;

    private void OrderLedger(IEnumerable<UsageLedgerRow>? rows = null)
    {
        IComparable? Value(UsageLedgerRow row) => ledgerSort switch
        {
            "name" => row.Name,
            "model" => row.Model,
            "input" => row.Data.InputTokens.Value,
            "output" => row.Data.OutputTokens.Value,
            "turns" => row.Data.TurnCount,
            "cost" => row.Cost,
            "rate" => row.Cache.HitRate,
            _ => row.Tokens
        };
        var knownFirst = (rows ?? LedgerRows).OrderBy(row => Value(row) is null);
        var ordered = (ledgerDescending ? knownFirst.ThenByDescending(Value) : knownFirst.ThenBy(Value))
            .ThenBy(row => row.Name).ThenBy(row => row.Model).ToArray();
        UpdateItems(ledgerRows, ordered, SameLedgerRow);
        OnPropertyChanged(nameof(LedgerSort));
        OnPropertyChanged(nameof(LedgerDescending));
    }

    private CurrencyConversionResult ConvertLedgerCost(UsageDashboardTotals scope) =>
        ExchangeRateConverter.ConvertCosts(scope.CostByCurrency, IsExplicitZeroUsage(scope),
            scope.Completeness, SelectedDisplayCurrency, ExchangeRateSnapshot);

    // Do not reset the ItemsSource on every poll. Retain unchanged WPF containers
    // and replace only the rows whose displayed data or ordering changed.
    private static void UpdateItems<T>(ObservableCollection<T> items, IReadOnlyList<T> next, Func<T, T, bool> same)
    {
        for (var i = 0; i < next.Count; i++)
        {
            if (i == items.Count) items.Add(next[i]);
            else if (!same(items[i], next[i])) items[i] = next[i];
        }
        while (items.Count > next.Count) items.RemoveAt(items.Count - 1);
    }

    private static bool SameLedgerRow(UsageLedgerRow a, UsageLedgerRow b) =>
        a.Name == b.Name && a.Model == b.Model && a.Friend == b.Friend && a.Tooltip == b.Tooltip
        && a.Tokens == b.Tokens && a.Data.InputTokens.Value == b.Data.InputTokens.Value
        && a.Data.OutputTokens.Value == b.Data.OutputTokens.Value && a.Data.TurnCount == b.Data.TurnCount
        && a.Cost == b.Cost && a.Converted.TooltipText == b.Converted.TooltipText && a.Cache == b.Cache;

    // A friend's ByDay and ByModel are separate marginals. Only the scoped query can
    // attribute an individual day's tokens and paired cache samples to its actual models.
    internal void SelectLedgerDay(DateOnly? date, ModifierKeys modifiers = ModifierKeys.None)
    {
        var selection = date is { } day ? DaySelection.Change(day, modifiers) : UsageDaySelection.Empty;
        if (selection is null)
        {
            LedgerDayError = Loc.T("Usage.Range.Limit");
            RebuildLedger();
            return;
        }
        ApplyLedgerDays(selection);
    }

    internal void ApplyLedgerDays(UsageDaySelection selection)
    {
        ResetLedgerDay();
        var days = selection.Dates;
        if (days.Length == 0 || ledgerQuery is null || currentView is null)
        {
            RebuildLedger();
            return;
        }
        DaySelection = selection;
        _ = RequestLedgerDaysAsync();
    }

    private Task RequestLedgerDaysAsync()
    {
        if (ledgerQuery is null || currentView is null) return Task.CompletedTask;
        var selection = DaySelection;
        var days = selection.Dates;
        // Keep ordinary single-day and range queries compatible with earlier gateways.
        // A sparse selection can span multiple years in the all-history calendar.
        var bounded = days[^1].DayNumber - days[0].DayNumber < UsageDaySelection.Limit;
        var query = ledgerQuery with
        {
            From = bounded ? UsageDayStart(days[0], TimeZoneInfo.Local) : null,
            To = bounded ? UsageDayStart(days[^1].AddDays(1), TimeZoneInfo.Local) : null,
            SelectedDates = selection.IsContinuous ? null : days
        };
        var previous = dayRequest;
        var request = dayRequest = new CancellationTokenSource();
        previous?.Cancel();
        LedgerDayError = null;
        RebuildLedger();
        return LoadLedgerDayAsync(currentView.TeamId, query, request);
    }

    internal bool TryApplyPickedDays(UsageDaySelection selection)
    {
        var days = selection.Dates;
        var range = CurrentView is { } view ? ActivityRange(view) : default;
        if (days.Length == 0 || days[0] >= range.Start && days[^1] <= range.End)
        {
            ApplyLedgerDays(selection);
            return true;
        }
        // Expand the chart window only when a chosen date lies outside it.
        return TryApplyCustomRange(days[0].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            days[^1].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), selection);
    }

    private void ResetLedgerDay()
    {
        var previous = dayRequest;
        dayRequest = null;
        previous?.Cancel();
        DaySelection = UsageDaySelection.Empty;
        LedgerDayError = null;
        ledgerDayView = null;
    }

    private async Task LoadLedgerDayAsync(Guid team, UsageDashboardQuery query, CancellationTokenSource request)
    {
        try
        {
            var result = await gateway.AdminAsync(gateway.Generation, request.Token,
                admin => admin.GetUsageDashboardAsync(team, query, request.Token));
            if (dayRequest != request) return;
            if (query.SelectedDates is not null && result.ByDay.Any(d => d.Date is not { } day || !DaySelection.Contains(day)))
                LedgerDayError = Loc.T("Usage.Range.UpdateGateway");
            else
                ledgerDayView = result;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (dayRequest == request)
            {
                var failure = UiError.From(error);
                LedgerDayError = query.SelectedDates is not null && (error is NotSupportedException
                    || failure.Code is BusinessErrorCodes.ValidationError or BusinessErrorCodes.UnsupportedContractVersion)
                    ? $"{failure.Message} {Loc.T("Usage.Range.UpdateGateway")}" : failure.Message;
            }
        }
        finally
        {
            request.Dispose();
            if (dayRequest == request)
            {
                dayRequest = null;
                RebuildLedger();
            }
        }
    }

    private void RefreshLedger()
    {
        OnPropertyChanged(nameof(CurrentView));
        OnPropertyChanged(nameof(LedgerRange));
        RebuildLedger();
    }

    private void RebuildLedger()
    {
        var scope = HasLedgerDay ? ledgerDayView : currentView;
        var rows = new List<UsageLedgerRow>();
        var oldTotal = LedgerTotal;
        if (scope is null)
        {
            LedgerTotal = null;
            LedgerNotice = null;
            LedgerTokens = LedgerEstimate = LedgerTurns = LedgerCache = null;
        }
        else
        {
            // The service totals include unrounded currency, unknowns and paired samples.
            // Never sum rounded cells or average the per-model hit percentages.
            foreach (var friend in scope.Friends)
            {
                ledgerFriends.TryGetValue(friend.AgentId, out var member);
                if (friend.ByModel.Count == 0)
                    rows.Add(BuildLedgerRow(friend.Name, "—", member, friend));
                foreach (var model in friend.ByModel)
                    rows.Add(BuildLedgerRow(friend.Name, model.ModelUnknown ? Loc.T("Usage.0124") : model.ModelId ?? "—", member, model));
            }
            LedgerTotal = BuildLedgerRow(Loc.T("Usage.Ledger.Total"), "", null, scope, true);
            SetLedgerMetrics(scope, LedgerTotal);
        }
        OrderLedger(rows);
        OnPropertyChanged(nameof(DaySelection));
        OnPropertyChanged(nameof(LedgerDay));
        OnPropertyChanged(nameof(HasLedgerDay));
        OnPropertyChanged(nameof(LedgerDayText));
        OnPropertyChanged(nameof(LedgerDayLoading));
        OnPropertyChanged(nameof(LedgerDayError));
        OnPropertyChanged(nameof(HasLedgerDayError));
        if (oldTotal is not null && LedgerTotal is not null && SameLedgerRow(oldTotal, LedgerTotal))
            LedgerTotal = oldTotal;
        else if (oldTotal != LedgerTotal)
            OnPropertyChanged(nameof(LedgerTotal));
    }

    private UsageLedgerRow BuildLedgerRow(string name, string model, MemberViewModel? member, UsageDashboardTotals scope, bool total = false)
    {
        var tooltip = string.Join(Environment.NewLine, new[] {
            scope is UsageDashboardModelView m ? ModelLabel(m) : name,
            FormatCompleteness(scope.Completeness, scope.MissingDimensions),
            FormatPerformanceNullable(scope.Performance)
        }.Where(line => !string.IsNullOrEmpty(line)));
        return new(name, model, member, scope, ConvertLedgerCost(scope), ExtractCacheHitColumn(scope), tooltip, total);
    }

    private void SetLedgerMetrics(UsageDashboardView scope, UsageLedgerRow total)
    {
        var cost = total.Converted;
        var cache = UsageCacheHitPresentation.FormatSummary(scope.CacheHits);
        var token = FormatTokenMetric(Loc.T("Usage.0056"), scope.TotalTokens, scope.TurnCount, scope.RunCount, scope.Completeness);
        double? split = scope.InputTokens.Value is { } input && scope.OutputTokens.Value is { } output
            && input >= 0 && output >= 0 && (double)input + output > 0 ? input / ((double)input + output) : null;
        var breakdown = Loc.F("Usage.0091", total.InputText, total.OutputText);
        LedgerTokens = new(Loc.T("Usage.0056"), total.TotalText, $"↑ {total.InputText}   ↓ {total.OutputText}",
            token.TooltipText + Environment.NewLine + breakdown, token.IsPartial ? Loc.T("Ui.0097") : token.StateTag, split);
        var amount = cost.Amount is { } value ? cost.TargetCurrency + " " +
            (value != 0 && Math.Abs(value) < 0.1m ? ExchangeRateConverter.FormatAmount(value) :
                value.ToString("F1", CultureInfo.InvariantCulture)) : "—";
        var costTip = SummaryCostLifetimeLine is { Length: > 0 } lifetime
            ? cost.TooltipText + Environment.NewLine + lifetime : cost.TooltipText;
        LedgerEstimate = new(Loc.T("Usage.Ledger.Estimate"), amount, string.Empty, costTip,
            cost.IsPartial ? Loc.T("Ui.0097") : null);
        LedgerTurns = new(Loc.T("Usage.0182"), total.TurnsText, string.Empty,
            Loc.F("Usage.0089", scope.TurnCount, scope.RunCount));
        LedgerCache = new(Loc.T("Usage.CacheHit.Title"), cache.PrimaryText, cache.SubtitleText, cache.TooltipText,
            cache.StateBadge, cache.HasBar ? cache.HitRate : null);
        LedgerNotice = cost.IsMissingRate ? Loc.T("Usage.0323") : scope.Completeness != "complete"
            ? FormatCompleteness(scope.Completeness, scope.MissingDimensions) : null;
    }
}
