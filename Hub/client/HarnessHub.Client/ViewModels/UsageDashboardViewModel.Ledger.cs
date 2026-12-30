using System.Globalization;
using System.Windows;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Admin;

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
    public DateOnly? LedgerDay { get; private set; }
    public bool LedgerDayLoading => dayRequest is not null;
    public string? LedgerDayError { get; private set; }
    public bool HasLedgerDayError => !string.IsNullOrEmpty(LedgerDayError);
    public bool HasLedgerDay => LedgerDay.HasValue;
    public string LedgerDayText => LedgerDay?.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture) ?? string.Empty;
    public string LedgerRange => currentView is { From: { } from, To: { } to }
        ? from.LocalDateTime.Year == to.LocalDateTime.AddTicks(-1).Year
            ? $"{from.LocalDateTime:MM/dd} – {to.LocalDateTime.AddTicks(-1):MM/dd}"
            : $"{from.LocalDateTime:yyyy/MM/dd} – {to.LocalDateTime.AddTicks(-1):yyyy/MM/dd}"
        : TimeWindowBadge;
    public IReadOnlyList<UsageLedgerRow> LedgerRows { get; private set; } = [];
    public UsageLedgerRow? LedgerTotal { get; private set; }
    public string? LedgerNotice { get; private set; }
    public UsageLedgerMetric? LedgerTokens { get; private set; }
    public UsageLedgerMetric? LedgerEstimate { get; private set; }
    public UsageLedgerMetric? LedgerTurns { get; private set; }
    public UsageLedgerMetric? LedgerCache { get; private set; }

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

    private void OrderLedger()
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
        var knownFirst = LedgerRows.OrderBy(row => Value(row) is null);
        LedgerRows = (ledgerDescending ? knownFirst.ThenByDescending(Value) : knownFirst.ThenBy(Value))
            .ThenBy(row => row.Name).ThenBy(row => row.Model).ToArray();
        OnPropertyChanged(nameof(LedgerRows));
        OnPropertyChanged(nameof(LedgerSort));
        OnPropertyChanged(nameof(LedgerDescending));
    }

    private CurrencyConversionResult ConvertLedgerCost(UsageDashboardTotals scope) =>
        ExchangeRateConverter.ConvertCosts(scope.CostByCurrency, IsExplicitZeroUsage(scope),
            scope.Completeness, SelectedDisplayCurrency, ExchangeRateSnapshot);

    // A friend's ByDay and ByModel are separate marginals. Only the scoped query can
    // attribute an individual day's tokens and paired cache samples to its actual models.
    internal void SelectLedgerDay(DateOnly? date)
    {
        if (date == LedgerDay) date = null;
        ResetLedgerDay();
        if (date is not { } selected || ledgerQuery is null || currentView is null || IsLoading)
        {
            RebuildLedger();
            return;
        }
        LedgerDay = selected;
        var timeZone = TimeZoneInfo.Local;
        var from = UsageDayStart(selected, timeZone);
        var to = UsageDayStart(selected.AddDays(1), timeZone);
        dayRequest = new CancellationTokenSource();
        RebuildLedger();
        _ = LoadLedgerDayAsync(currentView.TeamId, ledgerQuery with { From = from, To = to }, dayRequest);
    }

    private void ResetLedgerDay()
    {
        var previous = dayRequest;
        dayRequest = null;
        previous?.Cancel();
        LedgerDay = null;
        LedgerDayError = null;
        ledgerDayView = null;
    }

    private async Task LoadLedgerDayAsync(Guid team, UsageDashboardQuery query, CancellationTokenSource request)
    {
        try
        {
            var result = await gateway.AdminAsync(gateway.Generation, request.Token,
                admin => admin.GetUsageDashboardAsync(team, query, request.Token));
            if (dayRequest == request) ledgerDayView = result;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (dayRequest == request) LedgerDayError = DescribeError(error);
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
        LedgerTotal = null;
        LedgerNotice = null;
        LedgerRows = [];
        LedgerTokens = LedgerEstimate = LedgerTurns = LedgerCache = null;
        if (scope is not null)
        {
            // The service totals include unrounded currency, unknowns and paired samples.
            // Never sum rounded cells or average the per-model hit percentages.
            var rows = new List<UsageLedgerRow>();
            foreach (var friend in scope.Friends)
            {
                ledgerFriends.TryGetValue(friend.AgentId, out var member);
                if (friend.ByModel.Count == 0)
                    rows.Add(BuildLedgerRow(friend.Name, "—", member, friend));
                foreach (var model in friend.ByModel)
                    rows.Add(BuildLedgerRow(friend.Name, model.ModelUnknown ? Loc.T("Usage.0124") : model.ModelId ?? "—", member, model));
            }
            LedgerRows = rows;
            LedgerTotal = BuildLedgerRow(Loc.T("Usage.Ledger.Total"), "", null, scope, true);
            SetLedgerMetrics(scope, LedgerTotal);
        }
        OrderLedger();
        OnPropertyChanged(nameof(LedgerDay));
        OnPropertyChanged(nameof(HasLedgerDay));
        OnPropertyChanged(nameof(LedgerDayText));
        OnPropertyChanged(nameof(LedgerDayLoading));
        OnPropertyChanged(nameof(LedgerDayError));
        OnPropertyChanged(nameof(HasLedgerDayError));
        OnPropertyChanged(nameof(LedgerTotal));
        OnPropertyChanged(nameof(LedgerTokens));
        OnPropertyChanged(nameof(LedgerEstimate));
        OnPropertyChanged(nameof(LedgerTurns));
        OnPropertyChanged(nameof(LedgerCache));
        OnPropertyChanged(nameof(LedgerNotice));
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
