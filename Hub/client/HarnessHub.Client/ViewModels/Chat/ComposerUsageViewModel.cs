using System.ComponentModel;
using System.Globalization;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Queries;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>One visible chat pane, including pinned windows. Only the currency preference is shared.</summary>
public sealed class ComposerUsageViewModel : ObservableObject
{
    private sealed record Scope(ConversationBranchesViewModel Branches, long Generation,
        Guid ProjectId, Guid BranchId, long ClearedAfter);

    private readonly DispatcherTimer refresh = new(DispatcherPriority.Background);
    private GroupViewModel? group;
    private ConversationBranchesViewModel? branches;
    private UsageDashboardViewModel? dashboard;
    private Scope? scope;
    private CancellationTokenSource? pending;
    private BranchUsageView? totals;
    private int working;

    public ComposerUsageViewModel()
    {
        ObserveLanguage<ComposerUsageViewModel>(static vm => vm.Render());
        refresh.Tick += (_, _) => Refresh();
    }

    public bool HasUsage => totals is { TurnCount: > 0 };
    public string Input { get; private set; } = "";
    public string Output { get; private set; } = "";
    public string Currency { get; private set; } = "";
    public string Cost { get; private set; } = "";
    public string Tooltip { get; private set; } = "";

    internal void Bind(GroupViewModel? next, UsageDashboardViewModel? preferences)
    {
        if (group == next && branches == next?.Branches && dashboard == preferences) return;
        if (branches is not null)
        {
            branches.ViewedBranchChanged -= SyncScope;
            branches.HistoryCleared -= OnClear;
            branches.PropertyChanged -= OnBranchesChanged;
        }
        if (group is not null) group.Thinking.EntriesChanged -= OnActivity;
        if (dashboard is not null) dashboard.PropertyChanged -= OnPreference;
        group = next;
        dashboard = preferences;
        branches = next?.Branches;
        if (branches is not null)
        {
            branches.ViewedBranchChanged += SyncScope;
            branches.HistoryCleared += OnClear;
            branches.PropertyChanged += OnBranchesChanged;
        }
        if (group is not null)
        {
            working = group.Thinking.Entries.Count;
            group.Thinking.EntriesChanged += OnActivity;
        }
        if (dashboard is not null) dashboard.PropertyChanged += OnPreference;
        SyncScope();
    }

    private void OnBranchesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ConversationBranchesViewModel.IsListLoaded)
            or nameof(ConversationBranchesViewModel.IsSupported)) SyncScope();
    }

    private void OnClear(Guid id)
    {
        if (id == branches?.ViewedBranchId) SyncScope();
    }

    private Scope? CurrentScope() =>
        dashboard is not null && group?.ProjectId is Guid projectId &&
        branches is { IsSupported: true, ViewedBranchId: Guid id, Gateway.SupportsBranchUsage: true }
            ? new(branches, branches.ConnectionGeneration, projectId, id, branches.ViewedHistoryClearedAfterSeq)
            : null;

    private void SyncScope()
    {
        var next = CurrentScope();
        if (scope == next) return;
        scope = next;
        refresh.Stop();
        pending?.Cancel();
        pending = null;
        totals = null;
        Render();
        Refresh();
    }

    // Thinking ticks every second. Only a departure prompts a read. Delayed ledger uploads
    // have no project event, so visible panes also reconcile once a minute.
    private void OnActivity()
    {
        var count = group!.Thinking.Entries.Count;
        if (count < working && scope is not null)
        {
            refresh.Interval = TimeSpan.FromSeconds(2);
            refresh.Start();
        }
        working = count;
    }

    private void Refresh()
    {
        if (pending is not null) return;
        refresh.Stop();
        if (scope != CurrentScope()) { SyncScope(); return; }
        if (scope is not null) _ = ReadAsync(scope);
    }

    private async Task ReadAsync(Scope request)
    {
        using var read = new CancellationTokenSource();
        pending = read;
        try
        {
            var result = await request.Branches.Gateway.AdminAsync(request.Generation, read.Token,
                admin => admin.GetBranchUsageAsync(request.ProjectId, request.BranchId, read.Token));
            if (read.IsCancellationRequested || CurrentScope() != request) return;
            totals = result.ProjectId == request.ProjectId && result.BranchId == request.BranchId
                && result.HistoryClearedAfterSeq >= request.ClearedAfter ? result : null;
            Render();
            EnsureRates();
        }
        catch (Exception)
        {
            // A canceled read belongs to a previous view. Otherwise hide unavailable data until refresh.
            if (read.IsCancellationRequested) return;
            totals = null;
            Render();
        }
        finally
        {
            if (pending == read)
            {
                pending = null;
                if (CurrentScope() != request) SyncScope();
                else if (!refresh.IsEnabled)
                {
                    refresh.Interval = TimeSpan.FromMinutes(1);
                    refresh.Start();
                }
            }
        }
    }

    private void OnPreference(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UsageDashboardViewModel.SelectedDisplayCurrency))
        {
            Render();
            EnsureRates();
        }
        else if (e.PropertyName == nameof(UsageDashboardViewModel.ExchangeRateSnapshot)) Render();
    }

    private void EnsureRates()
    {
        if (dashboard is not null && totals?.CostByCurrency.Any(c => c.Currency != dashboard.SelectedDisplayCurrency) == true)
            _ = dashboard.EnsureExchangeRatesLoadedAsync();
    }

    private void Render()
    {
        Input = Output = Currency = Cost = Tooltip = "";
        if (totals is { TurnCount: > 0 } data && dashboard is not null)
        {
            var money = ExchangeRateConverter.ConvertCosts(data.CostByCurrency, false, data.CostCompleteness,
                dashboard.SelectedDisplayCurrency, dashboard.ExchangeRateSnapshot);
            Input = Tokens(data.InputTokens);
            Output = Tokens(data.OutputTokens);
            Currency = money.TargetCurrency switch { "USD" => "$", "CNY" => "¥", "EUR" => "€", _ => money.TargetCurrency };
            var costTip = money.TooltipText;
            if (money.Amount is decimal amount)
            {
                var partial = money.IsPartial ? "*" : "";
                Cost = decimal.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("F2", CultureInfo.InvariantCulture) + partial;
                var estimate = data.CostByCurrency.Any(c => c.Quality == "estimated") ? "≈" : "";
                costTip = $"{money.TargetCurrency} {estimate}{amount.ToString("0.############################", CultureInfo.InvariantCulture)}{partial}";
                if (money.IsMissingRate) costTip += Loc.F("Ui.0107", string.Join(", ", money.MissingRateCurrencies));
            }
            else Cost = "—";
            Tooltip = Loc.F("Chat.Composer.Usage", data.TurnCount, Tokens(data.InputTokens, false),
                Tokens(data.OutputTokens, false), costTip);
            if (Input.EndsWith('*') || Output.EndsWith('*') || Cost.EndsWith('*'))
                Tooltip += Environment.NewLine + Loc.T("Chat.Composer.PartialUsage");
        }
        OnPropertyChanged(string.Empty);
    }

    private static string Tokens(UsageMetricSummary metric, bool compact = true) =>
        metric.Value is { } n ? (metric.Quality == "estimated" ? "≈" : "")
            + (compact ? MetricText.Readable(n) : n.ToString("N0"))
            + (metric.Completeness == "partial" ? "*" : "") : "—";
}
