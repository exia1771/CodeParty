using System.Globalization;
using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Presentation;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

namespace HarnessHub.Client.ViewModels;

public enum UsageRequestSubView
{
    Rows,
    Friends,
    ByModel,
    ByDay
}

public sealed record UsageRequestDetailRow(
    string RequestId,
    string TimeText,
    string TimeTooltip,
    string FriendName,
    string? FriendBadge,
    bool HasFriendBadge,
    string FriendTooltip,
    string ModelTitle,
    string SourceText,
    string RowTooltip,
    string StatusKey,
    string StatusText,
    string TotalTokensText,
    string TotalTokensTooltip,
    string InputTokensText,
    string InputTokensTooltip,
    string OutputTokensText,
    string OutputTokensTooltip,
    string CacheReadText,
    string CacheReadTooltip,
    string CostText,
    string CostTooltip,
    string DurationText,
    string DurationTooltip,
    string TtftText,
    string TtftTooltip,
    string HttpStatusText,
    string HttpStatusTooltip);

public sealed record UsageRequestAggregateRow(
    string Name,
    string? Badge,
    bool HasBadge,
    string NameTooltip,
    string RequestCountText,
    string TotalTokensText,
    string TotalTokensTooltip,
    string InputTokensText,
    string InputTokensTooltip,
    string OutputTokensText,
    string OutputTokensTooltip,
    string CacheReadText,
    string CacheReadTooltip,
    string CostText,
    string CostTooltip,
    string AvgDurationText,
    string AvgDurationTooltip,
    string AvgTtftText,
    string AvgTtftTooltip,
    string StatusBreakdownTooltip);

public sealed partial class UsageDashboardViewModel
{
    // Keep request-ledger collection and the view available for future reliable coverage.
    // This internal switch controls both the dashboard entry and all request-page queries.
    internal const bool RequestUsageEnabledByDefault = false;
    private const int DefaultRequestPageSize = 50;

    private RequestUsageView? currentRequestView;
    private int requestSequence;
    private int requestOffset;
    private bool requestScopeDirty = true;
    private bool turnScopeDirty;
    private bool isRequestsLoading;
    private bool isRequestUsageUnsupported;
    private string? requestError;
    private UsageRequestSubView requestSubView = UsageRequestSubView.Rows;

    private UsageMetricDisplay requestTotalTokens = EmptyUnknown(Loc.T("Usage.Requests.KpiTokens"));
    private string requestCountText = "—";
    private string requestCountSummaryText = string.Empty;
    private string requestCountTooltip = string.Empty;
    private string requestTokenBreakdownLine = string.Empty;
    private bool requestHasSplit;
    private GridLength requestInputSplitStar = new(1, GridUnitType.Star);
    private GridLength requestOutputSplitStar = new(1, GridUnitType.Star);
    private CurrencyConversionResult? requestConvertedCost;
    private string requestLatencyPrimaryText = "—";
    private string requestLatencySubtitle = string.Empty;
    private string requestLatencyTooltip = string.Empty;
    private UsageCacheHitDisplay requestCacheRead = UsageCacheHitPresentation.EmptyUnknownRequestTokens();
    private string requestCoverageBadge = string.Empty;
    private string unknownDatesExcludedText = string.Empty;
    private IReadOnlyList<UsageRequestDetailRow> requestRows = [];
    private IReadOnlyList<UsageRequestAggregateRow> requestGroupRows = [];
    private string requestPageStatusText = string.Empty;

    public ICommand PreviousRequestsPageCommand { get; private set; } = null!;
    public ICommand NextRequestsPageCommand { get; private set; } = null!;

    private void InitializeRequestUsage()
    {
        PreviousRequestsPageCommand = new RelayCommand(
            () => _ = ChangeRequestsPageAsync(forward: false),
            () => CanGoPreviousRequestPage);
        NextRequestsPageCommand = new RelayCommand(
            () => _ = ChangeRequestsPageAsync(forward: true),
            () => CanGoNextRequestPage);
    }

    public bool IsRequestsTab
    {
        get => ActiveTab == UsageDashboardViewTab.Requests;
        set { if (value) ActiveTab = UsageDashboardViewTab.Requests; }
    }

    public bool IsRequestUsageEnabled { get; }

    public bool ShowsScrollDashboard => IsOverviewTab || IsTrendsTab;

    public bool ShowTurnErrorBanner => !IsRequestsTab && HasError;

    public bool ShowTurnUnsupportedBanner => !IsRequestsTab && IsUnsupported;

    public bool ShowTurnEmptyBanner => !IsRequestsTab && ShowEmptyState;

    public bool IsAnyLoading => IsRequestsTab ? IsRequestsLoading : IsLoading;

    public bool IsRequestsLoading
    {
        get => isRequestsLoading;
        private set
        {
            if (SetProperty(ref isRequestsLoading, value))
            {
                OnPropertyChanged(nameof(IsAnyLoading));
                OnPropertyChanged(nameof(HasRequestLoadedView));
                OnPropertyChanged(nameof(ShowRequestEmptyState));
                OnPropertyChanged(nameof(HasRequestDataContent));
                OnPropertyChanged(nameof(ShowRequestPartialNotice));
                OnPropertyChanged(nameof(CanGoPreviousRequestPage));
                OnPropertyChanged(nameof(CanGoNextRequestPage));
                OnPropertyChanged(nameof(HasRequestPaginationBar));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool IsRequestUsageUnsupported
    {
        get => isRequestUsageUnsupported;
        private set
        {
            if (SetProperty(ref isRequestUsageUnsupported, value))
            {
                OnPropertyChanged(nameof(HasRequestLoadedView));
                OnPropertyChanged(nameof(HasRequestDataContent));
                OnPropertyChanged(nameof(ShowRequestEmptyState));
                OnPropertyChanged(nameof(ShowRequestPartialNotice));
                OnPropertyChanged(nameof(HasRequestPaginationBar));
            }
        }
    }

    public string? RequestError
    {
        get => requestError;
        private set
        {
            if (SetProperty(ref requestError, value))
            {
                OnPropertyChanged(nameof(HasRequestError));
                OnPropertyChanged(nameof(ShowRequestEmptyState));
                OnPropertyChanged(nameof(HasRequestDataContent));
                OnPropertyChanged(nameof(ShowRequestPartialNotice));
                OnPropertyChanged(nameof(HasRequestPaginationBar));
            }
        }
    }

    public bool HasRequestError => !string.IsNullOrWhiteSpace(RequestError);

    public bool HasRequestLoadedView => currentRequestView is not null && !IsRequestUsageUnsupported;

    private static bool HasRequestViewData(RequestUsageView view) =>
        view.Totals.RequestCount > 0
        || view.Rows.Count > 0
        || view.Friends.Count > 0
        || view.ByModel.Count > 0
        || view.ByDay.Count > 0;

    public bool ShowRequestEmptyState => !IsRequestsLoading
        && !IsRequestUsageUnsupported
        && !HasRequestError
        && currentRequestView is { } view
        && !HasRequestViewData(view);

    public bool HasRequestDataContent => HasRequestLoadedView
        && !ShowRequestEmptyState
        && (HasRequestViewData(currentRequestView!) || HasRequestError);

    /// <summary>
    /// Coverage is always partial for the request ledger, but keep the notice conditional so a future
    /// complete response does not inherit a stale "partial" label.
    /// </summary>
    public bool IsRequestCoveragePartial => currentRequestView is { } view
        && !string.Equals(view.Coverage, "complete", StringComparison.OrdinalIgnoreCase);

    public bool ShowRequestPartialNotice => HasRequestLoadedView
        && !IsRequestsLoading
        && !HasRequestError
        && (IsRequestCoveragePartial || HasUnknownDatesExcluded);

    public string RequestCoverageBadge
    {
        get => requestCoverageBadge;
        private set => SetProperty(ref requestCoverageBadge, value);
    }

    public bool HasUnknownDatesExcluded => currentRequestView is { UnknownDatesExcluded: > 0 };

    public string UnknownDatesExcludedText
    {
        get => unknownDatesExcludedText;
        private set => SetProperty(ref unknownDatesExcludedText, value);
    }

    public string RequestCountText
    {
        get => requestCountText;
        private set => SetProperty(ref requestCountText, value);
    }

    public string RequestCountSummaryText
    {
        get => requestCountSummaryText;
        private set => SetProperty(ref requestCountSummaryText, value);
    }

    public string RequestCountTooltip
    {
        get => requestCountTooltip;
        private set => SetProperty(ref requestCountTooltip, value);
    }

    public UsageMetricDisplay RequestTotalTokens
    {
        get => requestTotalTokens;
        private set => SetProperty(ref requestTotalTokens, value);
    }

    public string RequestTokenBreakdownLine
    {
        get => requestTokenBreakdownLine;
        private set => SetProperty(ref requestTokenBreakdownLine, value);
    }

    public bool RequestHasSplit
    {
        get => requestHasSplit;
        private set => SetProperty(ref requestHasSplit, value);
    }

    public GridLength RequestInputSplitStar
    {
        get => requestInputSplitStar;
        private set => SetProperty(ref requestInputSplitStar, value);
    }

    public GridLength RequestOutputSplitStar
    {
        get => requestOutputSplitStar;
        private set => SetProperty(ref requestOutputSplitStar, value);
    }

    public string RequestCostTitle => Loc.F("Usage.0058", SelectedDisplayCurrency);

    public string RequestCostPrimaryText => requestConvertedCost is { } conv
        ? conv.DisplayWithCurrencyText
        : "—";

    public string? RequestCostStateBadge
    {
        get
        {
            if (requestConvertedCost is not { } conv) return null;
            if (conv.Amount is null) return Loc.T("Update.0057");
            if (conv.IsPartial || conv.IsMissingRate) return Loc.T("Ui.0097");
            return Loc.T("Ui.0099");
        }
    }

    public string RequestCostTooltip => requestConvertedCost?.TooltipText ?? Loc.T("Ui.0096");

    public string RequestCostFallbackText => requestConvertedCost is { IsMissingRate: true, MissingRateCurrencies.Count: > 0 } conv
        ? Loc.F("Ui.0104", conv.TargetCurrency, string.Join("、", conv.MissingRateCurrencies))
        : string.Empty;

    public bool HasRequestCostFallback => !string.IsNullOrWhiteSpace(RequestCostFallbackText);

    public string RequestLatencyPrimaryText
    {
        get => requestLatencyPrimaryText;
        private set => SetProperty(ref requestLatencyPrimaryText, value);
    }

    public string RequestLatencySubtitle
    {
        get => requestLatencySubtitle;
        private set => SetProperty(ref requestLatencySubtitle, value);
    }

    public string RequestLatencyTooltip
    {
        get => requestLatencyTooltip;
        private set => SetProperty(ref requestLatencyTooltip, value);
    }

    public UsageCacheHitDisplay RequestCacheRead
    {
        get => requestCacheRead;
        private set => SetProperty(ref requestCacheRead, value);
    }

    public UsageRequestSubView RequestSubView
    {
        get => requestSubView;
        set
        {
            if (SetProperty(ref requestSubView, value))
            {
                OnPropertyChanged(nameof(IsRequestRowsSubView));
                OnPropertyChanged(nameof(IsRequestFriendsSubView));
                OnPropertyChanged(nameof(IsRequestModelsSubView));
                OnPropertyChanged(nameof(IsRequestDaysSubView));
                OnPropertyChanged(nameof(ShowRequestRowsTable));
                OnPropertyChanged(nameof(ShowRequestGroupTable));
                OnPropertyChanged(nameof(HasRequestPaginationBar));
                RebuildRequestGroupRows();
            }
        }
    }

    public bool IsRequestRowsSubView { get => RequestSubView == UsageRequestSubView.Rows; set { if (value) RequestSubView = UsageRequestSubView.Rows; } }
    public bool IsRequestFriendsSubView { get => RequestSubView == UsageRequestSubView.Friends; set { if (value) RequestSubView = UsageRequestSubView.Friends; } }
    public bool IsRequestModelsSubView { get => RequestSubView == UsageRequestSubView.ByModel; set { if (value) RequestSubView = UsageRequestSubView.ByModel; } }
    public bool IsRequestDaysSubView { get => RequestSubView == UsageRequestSubView.ByDay; set { if (value) RequestSubView = UsageRequestSubView.ByDay; } }

    public bool ShowRequestRowsTable => RequestSubView == UsageRequestSubView.Rows;
    public bool ShowRequestGroupTable => RequestSubView != UsageRequestSubView.Rows;

    public IReadOnlyList<UsageRequestDetailRow> RequestRows
    {
        get => requestRows;
        private set => SetProperty(ref requestRows, value);
    }

    public IReadOnlyList<UsageRequestAggregateRow> RequestGroupRows
    {
        get => requestGroupRows;
        private set => SetProperty(ref requestGroupRows, value);
    }

    public string RequestPageStatusText
    {
        get => requestPageStatusText;
        private set => SetProperty(ref requestPageStatusText, value);
    }

    public bool CanGoPreviousRequestPage => !IsRequestsLoading
        && currentRequestView is { } view
        && view.Offset > 0;

    public bool CanGoNextRequestPage => !IsRequestsLoading
        && currentRequestView is { } view
        && view.Rows.Count > 0
        && (view.Offset + view.Rows.Count < view.Totals.RequestCount);

    public bool HasRequestPaginationBar => ShowRequestRowsTable
        && HasRequestDataContent
        && (currentRequestView is { } rv && (rv.Offset > 0 || rv.Rows.Count > 0));

    private void OnActiveTabChangedForRequests()
    {
        if (IsRequestsTab)
        {
            if (SelectedTeam is { } team
                && (currentRequestView is null || requestScopeDirty || currentRequestView.TeamId != team.TeamId))
            {
                _ = RefreshRequestsAsync(resetOffset: requestScopeDirty);
            }
        }
        else if (SelectedTeam is { } team
            && (currentView is null || turnScopeDirty || currentView.TeamId != team.TeamId))
        {
            _ = RefreshAsync();
        }
    }

    public Task RefreshRequestsAsync(bool resetOffset = true)
    {
        if (resetOffset)
            requestOffset = 0;
        return LoadRequestsCoreAsync();
    }

    private Task ChangeRequestsPageAsync(bool forward)
    {
        if (currentRequestView is not { } view) return Task.CompletedTask;
        var pageSize = view.Limit > 0 ? view.Limit : DefaultRequestPageSize;
        requestOffset = forward
            ? view.Offset + Math.Max(1, view.Rows.Count)
            : Math.Max(0, view.Offset - pageSize);
        return LoadRequestsCoreAsync();
    }

    private async Task LoadRequestsCoreAsync()
    {
        if (!IsRequestUsageEnabled) return;
        if (SelectedTeam is not { } team)
        {
            await LoadInitialAsync();
            return;
        }

        if (!TryResolveUtcRange(out var fromUtc, out var toUtc, out var rangeError))
        {
            ValidationError = rangeError;
            return;
        }

        _ = EnsureExchangeRatesLoadedAsync();
        ValidationError = null;
        var seq = ++requestSequence;
        IsRequestsLoading = true;
        RequestError = null;

        if (!gateway.SupportsRequestUsage)
        {
            if (seq != requestSequence) return;
            IsRequestUsageUnsupported = true;
            currentRequestView = null;
            requestScopeDirty = false;
            ClearRequestDerivedDisplays();
            IsRequestsLoading = false;
            return;
        }

        IsRequestUsageUnsupported = false;

        try
        {
            if (knownFriends.Count == 0)
                await PopulateKnownFriendsAsync(team.TeamId);

            var effectiveIncludeArchived = IncludeArchived || SelectedFriend.Archived;
            var query = new RequestUsageQuery
            {
                From = fromUtc,
                To = toUtc,
                AgentIds = SelectedFriend.AgentId is { } aid ? [aid] : null,
                ModelProvider = activeModelProvider,
                ModelId = activeModelId,
                IncludeArchived = effectiveIncludeArchived,
                Offset = requestOffset,
                Limit = DefaultRequestPageSize
            };

            var view = await gateway.AdminAsync(admin => admin.GetRequestUsageAsync(team.TeamId, query));
            if (seq != requestSequence) return;

            MergeRequestFriendsIntoCache(view.Friends);
            if (string.IsNullOrWhiteSpace(activeModelId) && MergeRequestModelsIntoCache(view.ByModel))
                RebuildModelOptions();

            currentRequestView = view;
            requestOffset = view.Offset;
            requestScopeDirty = false;
            ApplyRequestView();
        }
        catch (NotSupportedException)
        {
            if (seq != requestSequence) return;
            IsRequestUsageUnsupported = true;
            currentRequestView = null;
            ClearRequestDerivedDisplays();
        }
        catch (Exception exception)
        {
            if (seq != requestSequence) return;
            RequestError = DescribeError(exception);
        }
        finally
        {
            if (seq == requestSequence) IsRequestsLoading = false;
        }
    }

    private void RecomputeRequestDisplays()
    {
        OnPropertyChanged(nameof(RequestCostTitle));
        if (currentRequestView is not null)
            ApplyRequestView();
    }

    private void RefreshRequestLocalizedText()
    {
        OnPropertyChanged(nameof(RequestCostTitle));
        if (currentRequestView is not null)
            ApplyRequestView();
        else
            ClearRequestDerivedDisplays();
    }

    private void ApplyRequestView()
    {
        if (currentRequestView is not { } view)
        {
            ClearRequestDerivedDisplays();
            return;
        }

        var totals = view.Totals;
        RequestCoverageBadge = IsRequestCoveragePartial
            ? Loc.T("Usage.Requests.CoveragePartialBadge")
            : string.Empty;
        UnknownDatesExcludedText = view.UnknownDatesExcluded > 0
            ? Loc.F("Usage.Requests.UnknownDatesExcluded", view.UnknownDatesExcluded)
            : string.Empty;
        OnPropertyChanged(nameof(HasUnknownDatesExcluded));

        RequestCountText = totals.RequestCount.ToString("N0", CultureInfo.InvariantCulture);
        RequestCountSummaryText = FormatStatusSummary(totals.StatusCounts, totals.HttpStatusCounts);
        RequestCountTooltip = FormatStatusTooltip(totals.RequestCount, totals.StatusCounts, totals.HttpStatusCounts);

        var partialScope = string.IsNullOrWhiteSpace(view.Coverage) ? "partial" : view.Coverage;
        RequestTotalTokens = FormatTokenMetric(Loc.T("Usage.0056"), totals.TotalTokens, 0, totals.RequestCount, partialScope);
        var reqInput = FormatTokenMetric(Loc.T("Usage.0008"), totals.InputTokens, 0, totals.RequestCount, partialScope);
        var reqOutput = FormatTokenMetric(Loc.T("Usage.0009"), totals.OutputTokens, 0, totals.RequestCount, partialScope);
        RequestTokenBreakdownLine = Loc.F("Usage.0091", reqInput.PrimaryText, reqOutput.PrimaryText);

        static bool HasKnownCompleteTokenMetric(UsageMetricSummary metric) =>
            !IsIncomplete(metric)
            && !string.Equals(metric.Quality, "unknown", StringComparison.OrdinalIgnoreCase)
            && metric.Value is >= 0;

        if (HasKnownCompleteTokenMetric(totals.InputTokens)
            && HasKnownCompleteTokenMetric(totals.OutputTokens)
            && totals.InputTokens.Value is { } inVal
            && totals.OutputTokens.Value is { } outVal
            && (double)inVal + outVal > 0)
        {
            RequestHasSplit = true;
            var tokenTotal = (double)inVal + outVal;
            RequestInputSplitStar = new GridLength(Math.Max(0.05, inVal / tokenTotal), GridUnitType.Star);
            RequestOutputSplitStar = new GridLength(Math.Max(0.05, outVal / tokenTotal), GridUnitType.Star);
        }
        else
        {
            RequestHasSplit = false;
            RequestInputSplitStar = new GridLength(0, GridUnitType.Pixel);
            RequestOutputSplitStar = new GridLength(1, GridUnitType.Star);
        }

        requestConvertedCost = ExchangeRateConverter.ConvertCosts(
            totals.CostByCurrency,
            isExplicitZero: false,
            scopeCompleteness: partialScope,
            SelectedDisplayCurrency,
            ExchangeRateSnapshot);
        NotifyRequestCostChanged();

        string avgDurText = "—";
        if (totals.DurationSampleCount > 0 && totals.AverageDurationMs is { } avgDur)
            avgDurText = FormatDurationMs(avgDur);

        string? avgTtftShort = null;
        if (totals.TtftSampleCount > 0 && totals.AverageTtftMs is { } avgTtft)
            avgTtftShort = FormatDurationMs(avgTtft);

        RequestLatencyPrimaryText = avgDurText;
        RequestLatencySubtitle = Loc.F(
            "Usage.Requests.KpiLatencySummary",
            totals.DurationSampleCount,
            avgTtftShort is not null ? Loc.F("Usage.Requests.KpiTtftValue", avgTtftShort, totals.TtftSampleCount) : Loc.T("Usage.Requests.KpiTtftUnknown"));
        RequestLatencyTooltip = Loc.F(
            "Usage.Requests.Tooltip.Latency",
            avgDurText,
            totals.DurationSampleCount,
            avgTtftShort ?? Loc.T("Update.0057"),
            totals.TtftSampleCount);
        RequestCacheRead = UsageCacheHitPresentation.FormatRequestSummaryTokens(totals.CacheHits);

        var friendMap = BuildRequestFriendNameMap(view);
        RequestRows = view.Rows.Select(r => BuildRequestDetailRow(r, friendMap)).ToList();
        RebuildRequestGroupRows();

        if (view.Rows.Count == 0)
        {
            RequestPageStatusText = Loc.T("Usage.Requests.PageEmpty");
        }
        else
        {
            var start = view.Offset + 1;
            var end = view.Offset + view.Rows.Count;
            RequestPageStatusText = Loc.F("Usage.Requests.PageRange", start, end, totals.RequestCount);
        }

        OnPropertyChanged(nameof(SummarySubtitle));
        OnPropertyChanged(nameof(HasRequestLoadedView));
        OnPropertyChanged(nameof(ShowRequestEmptyState));
        OnPropertyChanged(nameof(HasRequestDataContent));
        OnPropertyChanged(nameof(ShowRequestPartialNotice));
        OnPropertyChanged(nameof(CanGoPreviousRequestPage));
        OnPropertyChanged(nameof(CanGoNextRequestPage));
        OnPropertyChanged(nameof(HasRequestPaginationBar));
        CommandManager.InvalidateRequerySuggested();
    }

    private void ClearRequestDerivedDisplays()
    {
        RequestCoverageBadge = string.Empty;
        UnknownDatesExcludedText = string.Empty;
        RequestCountText = "—";
        RequestCountSummaryText = string.Empty;
        RequestCountTooltip = string.Empty;
        RequestTotalTokens = EmptyUnknown(Loc.T("Usage.Requests.KpiTokens"));
        RequestTokenBreakdownLine = string.Empty;
        RequestHasSplit = false;
        requestConvertedCost = null;
        NotifyRequestCostChanged();
        RequestLatencyPrimaryText = "—";
        RequestLatencySubtitle = string.Empty;
        RequestLatencyTooltip = string.Empty;
        RequestCacheRead = UsageCacheHitPresentation.EmptyUnknownRequestTokens();
        RequestRows = [];
        RequestGroupRows = [];
        RequestPageStatusText = string.Empty;
        OnPropertyChanged(nameof(HasUnknownDatesExcluded));
        OnPropertyChanged(nameof(HasRequestLoadedView));
        OnPropertyChanged(nameof(ShowRequestEmptyState));
        OnPropertyChanged(nameof(HasRequestDataContent));
        OnPropertyChanged(nameof(ShowRequestPartialNotice));
        OnPropertyChanged(nameof(CanGoPreviousRequestPage));
        OnPropertyChanged(nameof(CanGoNextRequestPage));
        OnPropertyChanged(nameof(HasRequestPaginationBar));
        CommandManager.InvalidateRequerySuggested();
    }

    private void NotifyRequestCostChanged()
    {
        OnPropertyChanged(nameof(RequestCostPrimaryText));
        OnPropertyChanged(nameof(RequestCostStateBadge));
        OnPropertyChanged(nameof(RequestCostTooltip));
        OnPropertyChanged(nameof(RequestCostFallbackText));
        OnPropertyChanged(nameof(HasRequestCostFallback));
    }

    private void RebuildRequestGroupRows()
    {
        if (currentRequestView is not { } view)
        {
            RequestGroupRows = [];
            return;
        }

        var friendMap = BuildRequestFriendNameMap(view);
        IEnumerable<RequestUsageGroup> source = RequestSubView switch
        {
            UsageRequestSubView.Friends => view.Friends
                .OrderByDescending(g => g.Totals.TotalTokens.Value ?? -1)
                .ThenByDescending(g => g.Totals.RequestCount),
            UsageRequestSubView.ByModel => view.ByModel
                .OrderByDescending(g => g.Totals.TotalTokens.Value ?? -1)
                .ThenByDescending(g => g.Totals.RequestCount),
            UsageRequestSubView.ByDay => view.ByDay
                .OrderByDescending(g => g.Date is not null)
                .ThenByDescending(g => g.Date),
            _ => []
        };

        RequestGroupRows = source.Select(g => BuildRequestAggregateRow(g, friendMap)).ToList();
    }

    private UsageRequestAggregateRow BuildRequestAggregateRow(RequestUsageGroup group, IReadOnlyDictionary<Guid, string> friendMap)
    {
        var (name, badge, nameTip) = RequestSubView switch
        {
            UsageRequestSubView.Friends => ResolveGroupFriend(group, friendMap),
            UsageRequestSubView.ByModel => ResolveGroupModel(group),
            UsageRequestSubView.ByDay => ResolveGroupDay(group),
            _ => (Loc.T("Update.0057"), (string?)null, Loc.T("Update.0057"))
        };

        var totals = group.Totals;
        var totalDisplay = FormatTokenMetric(Loc.T("Usage.0056"), totals.TotalTokens, 0, totals.RequestCount, "partial");
        var inputDisplay = FormatTokenMetric(Loc.T("Usage.0008"), totals.InputTokens, 0, totals.RequestCount, "partial");
        var outputDisplay = FormatTokenMetric(Loc.T("Usage.0009"), totals.OutputTokens, 0, totals.RequestCount, "partial");
        var cacheReadDisplay = UsageCacheHitPresentation.FormatRequestSummaryTokens(totals.CacheHits);

        var convertedCost = ExchangeRateConverter.ConvertCosts(
            totals.CostByCurrency,
            isExplicitZero: false,
            scopeCompleteness: "partial",
            SelectedDisplayCurrency,
            ExchangeRateSnapshot);

        var avgDurText = totals.DurationSampleCount > 0 && totals.AverageDurationMs is { } avgDur
            ? FormatDurationMs(avgDur)
            : "—";
        var avgTtftText = totals.TtftSampleCount > 0 && totals.AverageTtftMs is { } avgTtft
            ? FormatDurationMs(avgTtft)
            : "—";
        var statusTip = FormatStatusTooltip(totals.RequestCount, totals.StatusCounts, totals.HttpStatusCounts);

        return new UsageRequestAggregateRow(
            Name: name,
            Badge: badge,
            HasBadge: !string.IsNullOrWhiteSpace(badge),
            NameTooltip: nameTip,
            RequestCountText: totals.RequestCount.ToString("N0", CultureInfo.InvariantCulture),
            TotalTokensText: FormatTableCount(totals.TotalTokens.Value),
            TotalTokensTooltip: totalDisplay.TooltipText,
            InputTokensText: FormatTableCount(totals.InputTokens.Value),
            InputTokensTooltip: inputDisplay.TooltipText,
            OutputTokensText: FormatTableCount(totals.OutputTokens.Value),
            OutputTokensTooltip: outputDisplay.TooltipText,
            CacheReadText: cacheReadDisplay.PrimaryText,
            CacheReadTooltip: cacheReadDisplay.TooltipText,
            CostText: convertedCost.DisplayWithCurrencyText,
            CostTooltip: convertedCost.TooltipText,
            AvgDurationText: avgDurText,
            AvgDurationTooltip: Loc.F("Usage.Requests.KpiTtftValue", avgDurText, totals.DurationSampleCount),
            AvgTtftText: avgTtftText,
            AvgTtftTooltip: Loc.F("Usage.Requests.KpiTtftValue", avgTtftText, totals.TtftSampleCount),
            StatusBreakdownTooltip: statusTip);
    }

    private UsageRequestDetailRow BuildRequestDetailRow(RequestUsageRow row, IReadOnlyDictionary<Guid, string> friendMap)
    {
        var entry = row.Entry;
        var timeText = entry.OccurredAt is { } ts
            ? ts.ToUniversalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : "—";
        var timeTooltip = FormatRowTimeTooltip(entry);

        var friendName = friendMap.TryGetValue(row.AgentId, out var fn)
            ? fn
            : row.AgentId.ToString("N")[..8];
        string? friendBadge = null;
        if (row.SourceAgentId != Guid.Empty && row.SourceAgentId != row.AgentId && friendMap.TryGetValue(row.SourceAgentId, out var srcName))
            friendBadge = srcName;
        var friendTooltip = friendBadge is null
            ? friendName
            : $"{friendName} ← {friendBadge}";

        var modelTitle = entry.Model is { } m && !string.IsNullOrWhiteSpace(m.ModelId)
            ? (string.IsNullOrWhiteSpace(m.Provider) ? m.ModelId : $"{m.Provider} / {m.ModelId}")
            : Loc.T("Usage.0124");

        var (statusKey, statusText) = TranslateRequestStatus(entry.Status);

        var inputCounter = entry.Usage.InputTokens;
        var outputCounter = entry.Usage.OutputTokens;
        var totalValue = inputCounter.Value is { } i && outputCounter.Value is { } o
            ? checked(i + o)
            : (long?)null;
        var totalEstimated = inputCounter.Quality == MetricQuality.Estimated || outputCounter.Quality == MetricQuality.Estimated;
        var totalText = FormatCounterTokens(totalValue, totalEstimated ? MetricQuality.Estimated : MetricQuality.Reported);
        var inputText = FormatCounterTokens(inputCounter.Value, inputCounter.Quality);
        var outputText = FormatCounterTokens(outputCounter.Value, outputCounter.Quality);
        var (cacheReadText, cacheReadTooltip, _, _) = UsageCacheHitPresentation.FormatRequestRowTokens(
            entry.Usage.CachedInputTokens,
            entry.Usage.CacheWriteInputTokens);

        var costSummaries = ConvertRequestCostSummaries(entry.Cost);
        var convertedCost = ExchangeRateConverter.ConvertCosts(
            costSummaries,
            isExplicitZero: false,
            scopeCompleteness: entry.Cost?.Completeness ?? "unknown",
            SelectedDisplayCurrency,
            ExchangeRateSnapshot);

        var (durationText, durationTooltip) = FormatCounterDuration(entry.DurationMs);
        var (ttftText, ttftTooltip) = FormatCounterDuration(entry.TtftMs);
        var (httpText, httpTooltip) = FormatCounterHttpStatus(entry.HttpStatus);

        var rowTip = Loc.F(
            "Usage.Requests.Tooltip.Row",
            entry.RequestId,
            entry.EntryId,
            entry.Revision,
            entry.Source,
            timeTooltip);

        return new UsageRequestDetailRow(
            RequestId: entry.RequestId,
            TimeText: timeText,
            TimeTooltip: timeTooltip,
            FriendName: friendName,
            FriendBadge: friendBadge,
            HasFriendBadge: !string.IsNullOrWhiteSpace(friendBadge),
            FriendTooltip: friendTooltip,
            ModelTitle: modelTitle,
            SourceText: entry.Source,
            RowTooltip: rowTip,
            StatusKey: statusKey,
            StatusText: statusText,
            TotalTokensText: totalText,
            TotalTokensTooltip: totalValue is { } tv ? $"{tv:N0} tokens" : Loc.T("Update.0057"),
            InputTokensText: inputText,
            InputTokensTooltip: FormatCounterTokenTooltip(Loc.T("Usage.0008"), inputCounter),
            OutputTokensText: outputText,
            OutputTokensTooltip: FormatCounterTokenTooltip(Loc.T("Usage.0009"), outputCounter),
            CacheReadText: cacheReadText,
            CacheReadTooltip: cacheReadTooltip,
            CostText: convertedCost.DisplayWithCurrencyText,
            CostTooltip: entry.Cost is null || entry.Cost.Amounts.Count == 0 ? Loc.T("Usage.0256") : convertedCost.TooltipText,
            DurationText: durationText,
            DurationTooltip: durationTooltip,
            TtftText: ttftText,
            TtftTooltip: ttftTooltip,
            HttpStatusText: httpText,
            HttpStatusTooltip: httpTooltip);
    }

    private Dictionary<Guid, string> BuildRequestFriendNameMap(RequestUsageView view)
    {
        var map = new Dictionary<Guid, string>();
        foreach (var kv in knownFriends)
            map[kv.Key] = kv.Value.Name;
        foreach (var g in view.Friends)
        {
            if (g.AgentId is { } id && !string.IsNullOrWhiteSpace(g.Name))
                map[id] = g.Name!;
        }
        return map;
    }

    private void MergeRequestFriendsIntoCache(IReadOnlyList<RequestUsageGroup> friends)
    {
        var added = false;
        foreach (var g in friends)
        {
            if (g.AgentId is { } id && !string.IsNullOrWhiteSpace(g.Name) && !knownFriends.ContainsKey(id))
            {
                knownFriends[id] = (g.Name!, false, false);
                added = true;
            }
        }
        if (added)
            RebuildFriendOptions();
    }

    private bool MergeRequestModelsIntoCache(IReadOnlyList<RequestUsageGroup> models)
    {
        var added = false;
        foreach (var m in models)
        {
            var isUnknown = string.IsNullOrWhiteSpace(m.ModelId)
                || string.Equals(m.ModelId, UsageDashboardQuery.UnknownModelId, StringComparison.Ordinal);
            var provider = isUnknown || string.IsNullOrWhiteSpace(m.Provider) ? null : m.Provider;
            var modelId = isUnknown ? UsageDashboardQuery.UnknownModelId : m.ModelId;
            var key = isUnknown ? UsageDashboardQuery.UnknownModelId : $"{provider}:{modelId}";
            if (!knownModels.ContainsKey(key))
            {
                var label = isUnknown
                    ? Loc.T("Usage.0124")
                    : provider is null ? modelId! : $"{provider} / {modelId}";
                knownModels[key] = new UsageModelFilterOption(
                    provider,
                    modelId,
                    isUnknown,
                    label);
                added = true;
            }
        }
        return added;
    }

    private static (string Name, string? Badge, string Tooltip) ResolveGroupFriend(
        RequestUsageGroup group,
        IReadOnlyDictionary<Guid, string> friendMap)
    {
        if (group.AgentId is { } id)
        {
            var name = !string.IsNullOrWhiteSpace(group.Name)
                ? group.Name!
                : friendMap.TryGetValue(id, out var mapped) ? mapped : id.ToString("N")[..8];
            return (name, null, name);
        }
        var fallback = group.Name ?? Loc.T("Update.0057");
        return (fallback, null, fallback);
    }

    private static (string Name, string? Badge, string Tooltip) ResolveGroupModel(RequestUsageGroup group)
    {
        if (string.IsNullOrWhiteSpace(group.ModelId))
        {
            var unk = Loc.T("Usage.0124");
            return (unk, null, unk);
        }
        var label = string.IsNullOrWhiteSpace(group.Provider)
            ? group.ModelId!
            : $"{group.Provider} / {group.ModelId}";
        return (label, null, label);
    }

    private static (string Name, string? Badge, string Tooltip) ResolveGroupDay(RequestUsageGroup group)
    {
        if (group.Date is { } day)
        {
            var label = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return (label, null, $"{label} (UTC)");
        }
        return (Loc.T("Usage.0133"), Loc.T("Usage.0133"), Loc.T("Usage.0151"));
    }

    private static IReadOnlyList<UsageDashboardCostSummary> ConvertRequestCostSummaries(ReceiverCostEstimate? cost)
    {
        if (cost is null || cost.Amounts.Count == 0) return [];
        return cost.Amounts.Select(a => new UsageDashboardCostSummary
        {
            Currency = a.Currency,
            Amount = a.Amount,
            Quality = cost.Quality,
            Completeness = cost.Completeness,
            Source = cost.Source
        }).ToArray();
    }

    private static (string Key, string Label) TranslateRequestStatus(string? status) => status?.ToLowerInvariant() switch
    {
        "succeeded" => ("succeeded", Loc.T("Usage.Requests.Status.Succeeded")),
        "failed" => ("failed", Loc.T("Usage.Requests.Status.Failed")),
        "cancelled" => ("cancelled", Loc.T("Usage.Requests.Status.Cancelled")),
        _ => ("unknown", Loc.T("Usage.Requests.Status.Unknown"))
    };

    private static string FormatStatusSummary(
        IReadOnlyDictionary<string, int> statusCounts,
        IReadOnlyDictionary<string, int> httpCounts)
    {
        var succeeded = LookupCaseInsensitive(statusCounts, "succeeded");
        var failed = LookupCaseInsensitive(statusCounts, "failed");
        var cancelled = LookupCaseInsensitive(statusCounts, "cancelled");
        var unknown = LookupCaseInsensitive(statusCounts, "unknown");

        var baseSummary = Loc.F("Usage.Requests.KpiCountSummary", succeeded, failed, unknown);
        if (cancelled > 0)
            baseSummary += $" · {Loc.T("Usage.Requests.Status.Cancelled")} {cancelled}";

        if (httpCounts.Count > 0)
        {
            var topHttp = httpCounts
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Take(2)
                .Select(kv => $"HTTP {kv.Key}: {kv.Value}");
            baseSummary += " · " + string.Join(", ", topHttp);
        }

        return baseSummary;
    }

    private static string FormatStatusTooltip(
        long totalCount,
        IReadOnlyDictionary<string, int> statusCounts,
        IReadOnlyDictionary<string, int> httpCounts)
    {
        var lines = new List<string>();
        foreach (var kv in statusCounts.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            var (_, label) = TranslateRequestStatus(kv.Key);
            lines.Add($"{label}: {kv.Value}");
        }
        foreach (var kv in httpCounts.OrderBy(k => k.Key, StringComparer.Ordinal))
            lines.Add($"HTTP {kv.Key}: {kv.Value}");

        var detail = lines.Count > 0 ? string.Join("\n", lines) : Loc.T("Update.0057");
        return Loc.F("Usage.Requests.Tooltip.Count", totalCount, detail);
    }

    private static int LookupCaseInsensitive(IReadOnlyDictionary<string, int> dict, string key)
    {
        if (dict.TryGetValue(key, out var exact)) return exact;
        foreach (var kv in dict)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        }
        return 0;
    }

    private static string FormatCounterTokens(long? value, MetricQuality quality)
    {
        if (value is not { } count || quality == MetricQuality.Unknown)
            return "—";
        var formatted = MetricText.Readable(count);
        return quality == MetricQuality.Estimated ? $"≈{formatted}" : formatted;
    }

    private static string FormatCounterTokenTooltip(string label, CounterValue cv)
    {
        if (cv.Value is not { } count || cv.Quality == MetricQuality.Unknown)
            return $"{label}: {Loc.T("Update.0057")}";
        var q = cv.Quality == MetricQuality.Estimated ? Loc.T("Ui.0099") : Loc.T("Usage.0245");
        return $"{label}: {count:N0} ({q})";
    }

    private static (string Text, string Tooltip) FormatCounterDuration(CounterValue? cv)
    {
        if (cv is not { Value: { } ms and >= 0, Quality: MetricQuality.Reported })
            return ("—", Loc.T("Update.0057"));

        var text = FormatDurationMs(ms);
        return (text, $"{ms:N0} ms ({Loc.T("Usage.0245")})");
    }

    private static (string Text, string Tooltip) FormatCounterHttpStatus(CounterValue? cv)
    {
        if (cv is not { Value: >= 100 and <= 599, Quality: MetricQuality.Reported })
            return ("—", Loc.T("Update.0057"));

        var code = cv.Value.Value.ToString(CultureInfo.InvariantCulture);
        return (code, $"HTTP {code} ({Loc.T("Usage.0245")})");
    }

    private static string FormatRowTimeTooltip(ReceiverRequestUsageEntry entry)
    {
        var parts = new List<string>(3)
        {
            entry.OccurredAt is { } o
                ? $"occurred_at: {o.ToUniversalTime():yyyy-MM-dd HH:mm:ss} UTC"
                : $"occurred_at: {Loc.T("Update.0057")}"
        };
        if (entry.StartedAt is { } s) parts.Add($"started_at: {s.ToUniversalTime():yyyy-MM-dd HH:mm:ss} UTC");
        if (entry.ObservedAt != default) parts.Add($"observed_at: {entry.ObservedAt.ToUniversalTime():yyyy-MM-dd HH:mm:ss} UTC");
        return string.Join(" | ", parts);
    }
}
