using System.Globalization;
using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Presentation;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Queries;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

public enum UsageDashboardViewTab
{
    Overview,
    Trends,
    Details,
    Requests,
    Quotas
}

public enum UsageTrendChartStyle
{
    Line,
    Stacked
}

public enum UsageDashboardDimension
{
    ByFriend,
    ByModel,
    ByDay
}

public enum UsageDashboardBarMetric
{
    TotalTokens,
    TurnCount
}

public enum UsageDashboardTimePreset
{
    Today,
    Last7Days,
    Last30Days,
    AllHistory,
    CustomRange
}

public enum UsageDailyBarMetric
{
    TurnCount,
    RunCount
}

public enum UsageTableScope
{
    Friends,
    Models,
    Days
}

public enum UsageTableSortColumn
{
    Name,
    TotalTokens,
    InputTokens,
    OutputTokens,
    TurnCount,
    RunCount,
    Cost,
    AvgTurnMs,
    AvgRunMs,
    Throughput,
    CacheHitRate
}

public sealed record UsageTableRow(
    string Key,
    UsageTableScope Scope,
    string Name,
    string? Badge,
    string NameTooltip,
    long? TotalTokensValue,
    string TotalTokensText,
    string TotalTokensTooltip,
    long? InputTokensValue,
    string InputTokensText,
    string InputTokensTooltip,
    long? OutputTokensValue,
    string OutputTokensText,
    string OutputTokensTooltip,
    long TurnCount,
    string TurnCountText,
    long RunCount,
    string RunCountText,
    decimal? CostValue,
    string CostText,
    string CostTooltip,
    double? AvgTurnMs,
    string AvgTurnText,
    string AvgTurnTooltip,
    double? AvgRunMs,
    string AvgRunText,
    string AvgRunTooltip,
    double? ThroughputValue,
    string ThroughputText,
    string ThroughputTooltip,
    double? CacheHitRateValue,
    string CacheHitText,
    string CacheHitTooltip,
    UsageStatusKind StatusKind,
    string StatusText,
    string StatusTooltip,
    DateOnly? DateSortValue,
    UsageDashboardFriendView? FriendData,
    UsageDashboardModelView? ModelData,
    UsageDashboardDayView? DayData)
{
    public double TokenFraction { get; init; }
    public bool ShowTokenBar => TokenFraction > 0;
    public GridLength TokenBarWidth => new(TokenFraction, GridUnitType.Star);
    public GridLength TokenBarRemainder => new(1 - TokenFraction, GridUnitType.Star);
    public bool HasBadge => !string.IsNullOrWhiteSpace(Badge);
    public string TurnCountTooltip => Loc.F("Usage.0052", TurnCount.ToString("N0", CultureInfo.InvariantCulture));
    public string RunCountTooltip => Loc.F("Usage.0053", RunCount.ToString("N0", CultureInfo.InvariantCulture));
}

public sealed record UsageFilterOption<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record UsageFlatIndicatorRow(
    string Label,
    string Value,
    string? Badge,
    string? Note,
    string? TooltipText);

public sealed record UsageFriendFilterOption(Guid? AgentId, string DisplayName, bool Archived = false, bool IsClone = false)
{
    public override string ToString() => DisplayName;
}

public sealed record UsageModelFilterOption(string? Provider, string? ModelId, bool IsUnknownModel, string DisplayName)
{
    public bool IsAll => !IsUnknownModel && string.IsNullOrWhiteSpace(ModelId);
    public override string ToString() => DisplayName;
}

public sealed record UsageTeamOption(Guid TeamId, string Name)
{
    public override string ToString() => Name;
}

public sealed record UsageMetricDisplay(
    string PrimaryText,
    string ExactText,
    string? StateTag,
    bool IsUnknown,
    bool IsPartial,
    bool IsZeroRecorded,
    string TooltipText);

public sealed record UsageCurrencyChip(
    string Currency,
    string AmountText,
    string DisplayText,
    string QualityTag,
    string? SourceText,
    string? UpdatedText,
    string TooltipText);

public sealed class UsageBarItem : ObservableObject
{
    private bool isSelected;

    public required string Key { get; init; }
    public required string Title { get; init; }
    public string? SecondaryBadge { get; init; }
    public bool HasSecondaryBadge => !string.IsNullOrWhiteSpace(SecondaryBadge);
    public required UsageMetricDisplay MetricDisplay { get; init; }
    public required long? SortValue { get; init; }
    public required string PrimaryValueText { get; init; }
    public required string CostSummaryText { get; init; }
    public string? StatusTag { get; init; }
    public bool HasStatusTag => !string.IsNullOrWhiteSpace(StatusTag);
    public UsageStatusKind StatusKind { get; init; } = UsageStatusKind.Complete;
    public bool IsUnknown { get; init; }
    public bool IsPartial { get; init; }
    public bool IsZeroRecorded { get; init; }
    public double Ratio { get; init; }
    public GridLength FillStar => Ratio > 0 ? new GridLength(Math.Max(0.03, Ratio), GridUnitType.Star) : new GridLength(0, GridUnitType.Pixel);
    public GridLength RemainderStar => Ratio > 0 ? new GridLength(Math.Max(0.0, 1.0 - Math.Max(0.03, Ratio)), GridUnitType.Star) : new GridLength(1, GridUnitType.Star);
    public required string TooltipText { get; init; }
    public ChartTooltipModel? RichTooltip { get; init; }
    public UsageDashboardFriendView? FriendData { get; init; }
    public UsageDashboardModelView? ModelData { get; init; }
    public UsageDashboardDayView? DayData { get; init; }

    public bool IsSelected
    {
        get => isSelected;
        set => SetProperty(ref isSelected, value);
    }
}

public sealed class UsageHeatmapCell : ObservableObject
{
    private bool isSelected;

    public required string Key { get; init; }
    public DateOnly? Date { get; init; }
    public bool DateUnknown { get; init; }
    public bool InRange { get; init; }
    public bool HasData { get; init; }
    public int Level { get; init; }
    public double FillOpacity => Level switch
    {
        1 => 0.25,
        2 => 0.48,
        3 => 0.72,
        4 => 1.0,
        _ => 0.0
    };
    public bool IsPartial { get; init; }
    public bool IsUnknown { get; init; }
    public bool IsCostUnknown { get; init; }
    public string ShortLabel { get; init; } = string.Empty;
    public required string TooltipText { get; init; }
    public ChartTooltipModel? RichTooltip { get; init; }
    public UsageDashboardDayView? DayData { get; init; }

    public bool IsSelected
    {
        get => isSelected;
        set => SetProperty(ref isSelected, value);
    }
}

public sealed record UsageHeatmapWeekColumn(string MonthLabel, IReadOnlyList<UsageHeatmapCell> Days);

public sealed record UsageDrilldownDetail(
    string ScopeBadge,
    string Title,
    string Subtitle,
    UsageMetricDisplay TotalTokens,
    UsageMetricDisplay InputTokens,
    UsageMetricDisplay OutputTokens,
    string TurnCountText,
    string RunCountText,
    string CompletenessLabel,
    string CompletenessTone,
    string? MissingDimensionsText,
    IReadOnlyList<UsageCurrencyChip> Costs,
    string? CostEmptyNotice,
    IReadOnlyList<UsageCurrencyChip> LifetimeCosts,
    string? LifetimeNotice,
    string? SourcesText,
    string? PerformanceText,
    string? QuickFilterActionLabel,
    Guid? FilterFriendId,
    (string? Provider, string? ModelId)? FilterModel,
    bool IsFriendScope = false,
    UsageCacheHitDisplay? CacheHits = null);

/// <summary>Global Usage Dashboard ViewModel backed by <see cref="IAdminService.GetUsageDashboardAsync"/>.</summary>
public sealed partial class UsageDashboardViewModel : ObservableObject
{
    private readonly ServiceGateway gateway;
    private readonly Func<Guid?>? activeTeamHint;
    private readonly IExchangeRateProvider exchangeRateProvider;
    private Task? exchangeRateLoadTask;

    private IReadOnlyList<UsageTeamOption> teams = [];
    private UsageTeamOption? selectedTeam;
    private IReadOnlyList<UsageFriendFilterOption> friendOptions = [new UsageFriendFilterOption(null, Loc.T("Usage.0054"))];
    private UsageFriendFilterOption selectedFriend;
    private IReadOnlyList<UsageModelFilterOption> modelOptions = [new UsageModelFilterOption(null, null, false, Loc.T("Usage.0055"))];
    private UsageModelFilterOption selectedModelOption;
    private UsageDashboardViewTab activeTab = UsageDashboardViewTab.Overview;
    private UsageTrendChartStyle trendChartStyle = UsageTrendChartStyle.Line;
    private bool includeArchived;
    private UsageDashboardDimension dimension = UsageDashboardDimension.ByFriend;
    private UsageDashboardBarMetric barMetric = UsageDashboardBarMetric.TotalTokens;
    private UsageDashboardTimePreset timePreset = UsageDashboardTimePreset.Last30Days;
    private string selectedDisplayCurrency = "CNY";
    private ExchangeRateSnapshot? exchangeRateSnapshot;
    private CurrencyConversionResult? summaryConvertedCost;
    private CurrencyConversionResult? summaryConvertedLifetime;
    private (string From, string To)? appliedDates;
    private string customFromText = DateTime.Now.AddDays(-29).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private string customToText = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private string? activeModelProvider;
    private string? activeModelId;
    private string? activeModelLabel;
    private bool isLoading;
    private bool isUnsupported;
    private string? error;
    private string? validationError;
    private UsageDashboardView? currentView;
    private string? selectedDrilldownKey;
    private UsageDrilldownDetail? selectedDetail;
    private IReadOnlyList<UsageBarItem> barItems = [];
    private IReadOnlyList<UsageTrendPoint> trendPoints = [];
    private bool trendShowSplitSeries = true;
    private IReadOnlyList<UsageColumnPoint> dailyActivityColumns = [];
    private IReadOnlyList<UsageColumnPoint> dailyStackedColumns = [];
    private string chartRangeTooltip = string.Empty;
    private bool isTrendAggregatedByWeek;
    private UsageDailyBarMetric dailyBarMetric = UsageDailyBarMetric.TurnCount;
    private IReadOnlyList<double> tokenSparkline = [];
    private IReadOnlyList<double> turnSparkline = [];
    private IReadOnlyList<double> runSparkline = [];
    private IReadOnlyList<UsageSparklinePoint> tokenSparklinePoints = [];
    private IReadOnlyList<UsageSparklinePoint> turnSparklinePoints = [];
    private IReadOnlyList<UsageSparklinePoint> runSparklinePoints = [];
    private ChartTooltipModel? donutInputTooltip;
    private ChartTooltipModel? donutOutputTooltip;
    private ChartTooltipModel? donutSummaryTooltip;
    private IReadOnlyList<UsageFlatIndicatorRow> flatIndicators = [];
    private IReadOnlyList<UsageHeatmapWeekColumn> heatmapWeeks = [];
    private IReadOnlyList<UsageHeatmapWeek> heatmapChartWeeks = [];
    private UsageHeatmapCell? dateUnknownCell;
    private UsageTableScope tableScope = UsageTableScope.Friends;
    private UsageTableSortColumn tableSortColumn = UsageTableSortColumn.TotalTokens;
    private bool tableSortDescending = true;
    private IReadOnlyList<UsageTableRow> tableRows = [];
    private UsageTableRow? selectedTableRow;
    private bool syncingTableSelection;
    private IReadOnlyList<UsageCurrencyChip> summaryCosts = [];
    private IReadOnlyList<UsageCurrencyChip> summaryLifetimeCosts = [];
    private UsageMetricDisplay summaryTotalTokens = EmptyUnknown(Loc.T("Usage.0056"));
    private UsageMetricDisplay summaryInputTokens = EmptyUnknown(Loc.T("Usage.0008"));
    private UsageMetricDisplay summaryOutputTokens = EmptyUnknown(Loc.T("Usage.0009"));
    private UsageCacheHitDisplay summaryCacheHit = UsageCacheHitPresentation.EmptyUnknown();
    private readonly Dictionary<Guid, (string Name, bool Archived, bool IsClone)> knownFriends = [];
    private readonly Dictionary<string, UsageModelFilterOption> knownModels = new(StringComparer.Ordinal);
    private string? lastModelCatalogScopeKey;
    private bool isModelCatalogIncomplete;
    private int querySequence;
    private bool suppressFilterReload;
    private bool isMoreFiltersOpen;

    public UsageDashboardViewModel(
        ServiceGateway gateway,
        Func<Guid?>? activeTeamHint = null,
        IExchangeRateProvider? exchangeRateProvider = null,
        AvatarStore? avatars = null)
        : this(gateway, activeTeamHint, exchangeRateProvider, RequestUsageEnabledByDefault, avatars)
    {
    }

    internal UsageDashboardViewModel(
        ServiceGateway gateway,
        Func<Guid?>? activeTeamHint,
        IExchangeRateProvider? exchangeRateProvider,
        bool requestUsageEnabled,
        AvatarStore? avatars = null)
    {
        IsRequestUsageEnabled = requestUsageEnabled;
        this.gateway = gateway;
        quotaAvatars = avatars;
        this.activeTeamHint = activeTeamHint;
        this.exchangeRateProvider = exchangeRateProvider ?? EcbExchangeRateProvider.Shared;
        exchangeRateSnapshot = this.exchangeRateProvider.TryReadCached();
        selectedFriend = friendOptions[0];
        selectedModelOption = modelOptions[0];

        RefreshCommand = new RelayCommand(() => _ = RefreshAsync(), () => !IsAnyLoading);
        ResetFiltersCommand = new RelayCommand(() => _ = ResetFiltersAsync());
        ApplyCustomRangeCommand = new RelayCommand(() => TryApplyCustomRange(CustomFromText, CustomToText));
        ViewPeriodCommand = new RelayCommand(() => _ = ViewPeriodAsync());
        ClearPeriodCommand = new RelayCommand(ClearPeriod);
        ClearModelFilterCommand = new RelayCommand(() => _ = SetModelFilterAsync(null, null, null));
        ToggleMoreFiltersCommand = new RelayCommand(() => IsMoreFiltersOpen = !IsMoreFiltersOpen);
        SelectBarCommand = new RelayCommand(p => { if (p is UsageBarItem bar) SelectBar(bar); });
        SelectHeatmapCellCommand = new RelayCommand(p => { if (p is UsageHeatmapCell cell && (cell.InRange || cell.DateUnknown || cell.HasData)) SelectHeatmapCell(cell); });
        SelectHeatmapTileCommand = new RelayCommand(p => { if (p is UsageHeatmapTile tile) SelectHeatmapTile(tile); });
        SelectTrendPointCommand = new RelayCommand(p => { if (p is UsageTrendPoint pt) SelectTrendPoint(pt); });
        SelectColumnPointCommand = new RelayCommand(p => { if (p is UsageColumnPoint pt) SelectColumnPoint(pt); });
        SortTableCommand = new RelayCommand(p =>
        {
            if (p is UsageTableSortColumn col) ToggleTableSort(col);
            else if (p is string name && Enum.TryParse<UsageTableSortColumn>(name, true, out var parsed)) ToggleTableSort(parsed);
        });
        SelectTableRowCommand = new RelayCommand(p => { if (p is UsageTableRow row) SelectTableRow(row); });
        ObserveLanguage<UsageDashboardViewModel>(static self => self.RefreshLocalizedText());
        ApplyQuickFilterCommand = new RelayCommand(() => _ = ApplyQuickFilterAsync());
        InitializeRequestUsage();
        InitializeQuotas();
    }

    public ICommand RefreshCommand { get; }
    public ICommand ResetFiltersCommand { get; }
    public ICommand ApplyCustomRangeCommand { get; }
    public ICommand ViewPeriodCommand { get; }
    public ICommand ClearPeriodCommand { get; }
    public ICommand ClearModelFilterCommand { get; }
    public ICommand ToggleMoreFiltersCommand { get; }
    public ICommand SelectBarCommand { get; }
    public ICommand SelectHeatmapCellCommand { get; }
    public ICommand SelectHeatmapTileCommand { get; }
    public ICommand SelectTrendPointCommand { get; }
    public ICommand SelectColumnPointCommand { get; }
    public ICommand SortTableCommand { get; }
    public ICommand SelectTableRowCommand { get; }
    public ICommand ApplyQuickFilterCommand { get; }

    public IReadOnlyList<string> DisplayCurrencyOptions { get; } = ExchangeRateConverter.SupportedDisplayCurrencies;

    public string SelectedDisplayCurrency
    {
        get => selectedDisplayCurrency;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "CNY" : value.Trim().ToUpperInvariant();
            if (!DisplayCurrencyOptions.Contains(normalized, StringComparer.Ordinal))
                normalized = "CNY";
            if (SetProperty(ref selectedDisplayCurrency, normalized))
            {
                OnPropertyChanged(nameof(CostColumnHeader));
                OnPropertyChanged(nameof(SummaryCostTitle));
                OnPropertyChanged(nameof(ExchangeRateTooltip));
                OnPropertyChanged(nameof(HasLowFrequencyFilters));
                OnPropertyChanged(nameof(ActiveFilterSummaryText));
                OnPropertyChanged(nameof(HasActiveFilterSummary));
                RecomputeConvertedDisplays();
                RecomputeRequestDisplays();
            }
        }
    }

    public string CostColumnHeader => Loc.F("Usage.0057", SelectedDisplayCurrency);
    public string SummaryCostTitle => Loc.F("Usage.0058", SelectedDisplayCurrency);

    public UsageDashboardViewTab ActiveTab
    {
        get => activeTab;
        set
        {
            if (value == UsageDashboardViewTab.Requests && !IsRequestUsageEnabled)
                value = UsageDashboardViewTab.Overview;
            if (SetProperty(ref activeTab, value))
            {
                OnPropertyChanged(nameof(ShowPeriodAction));
                OnPropertyChanged(nameof(IsOverviewTab));
                OnPropertyChanged(nameof(IsTrendsTab));
                OnPropertyChanged(nameof(IsDetailsTab));
                OnPropertyChanged(nameof(IsRequestsTab));
                OnPropertyChanged(nameof(IsQuotasTab));
                OnPropertyChanged(nameof(ShowsScrollDashboard));
                OnPropertyChanged(nameof(ShowTurnErrorBanner));
                OnPropertyChanged(nameof(ShowTurnUnsupportedBanner));
                OnPropertyChanged(nameof(ShowTurnEmptyBanner));
                OnPropertyChanged(nameof(IsAnyLoading));
                OnPropertyChanged(nameof(HasActiveFilterSummary));
                OnPropertyChanged(nameof(ActiveFilterSummaryText));
                OnPropertyChanged(nameof(HasLowFrequencyFilters));
                OnPropertyChanged(nameof(ShowSecondaryFilterRow));
                OnPropertyChanged(nameof(SummarySubtitle));
                CommandManager.InvalidateRequerySuggested();
                OnActiveTabChangedForRequests();
                OnActiveTabChangedForQuotas();
            }
        }
    }

    public bool IsOverviewTab
    {
        get => ActiveTab == UsageDashboardViewTab.Overview;
        set { if (value) ActiveTab = UsageDashboardViewTab.Overview; }
    }

    public bool IsTrendsTab
    {
        get => ActiveTab == UsageDashboardViewTab.Trends;
        set { if (value) ActiveTab = UsageDashboardViewTab.Trends; }
    }

    public bool IsDetailsTab
    {
        get => ActiveTab == UsageDashboardViewTab.Details;
        set { if (value) ActiveTab = UsageDashboardViewTab.Details; }
    }

    public UsageTrendChartStyle TrendChartStyle
    {
        get => trendChartStyle;
        set
        {
            if (SetProperty(ref trendChartStyle, value))
            {
                OnPropertyChanged(nameof(IsTrendLineStyle));
                OnPropertyChanged(nameof(IsTrendStackedStyle));
                OnPropertyChanged(nameof(ShowSplitLegend));
                OnPropertyChanged(nameof(TrendChartHeaderTitle));
            }
        }
    }

    public bool IsTrendLineStyle
    {
        get => TrendChartStyle == UsageTrendChartStyle.Line;
        set { if (value) TrendChartStyle = UsageTrendChartStyle.Line; }
    }

    public bool IsTrendStackedStyle
    {
        get => TrendChartStyle == UsageTrendChartStyle.Stacked;
        set { if (value) TrendChartStyle = UsageTrendChartStyle.Stacked; }
    }

    public bool ShowSplitLegend => IsTrendStackedStyle || TrendShowSplitSeries;

    public string TrendChartHeaderTitle => IsTrendStackedStyle
        ? Loc.T(IsTrendAggregatedByWeek ? "Usage.0319" : "Usage.0059")
        : TrendSectionTitle;

    public ExchangeRateSnapshot? ExchangeRateSnapshot
    {
        get => exchangeRateSnapshot;
        private set
        {
            if (!Equals(exchangeRateSnapshot, value))
            {
                exchangeRateSnapshot = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasExchangeRateSnapshot));
                OnPropertyChanged(nameof(ExchangeRateTooltip));
                RecomputeConvertedDisplays();
                RecomputeRequestDisplays();
            }
        }
    }

    public bool HasExchangeRateSnapshot => ExchangeRateSnapshot is not null;

    public string ExchangeRateTooltip => ExchangeRateSnapshot is { } snap
        ? Loc.F("Usage.0060", SelectedDisplayCurrency, snap.FormatRateSummary(DisplayCurrencyOptions))
        : Loc.F("Usage.0061", SelectedDisplayCurrency);

    private IReadOnlyList<UsageFilterOption<UsageDashboardDimension>> dimensionOptions = BuildDimensionOptions();
    private IReadOnlyList<UsageFilterOption<UsageDashboardBarMetric>> metricOptions = BuildMetricOptions();
    private IReadOnlyList<UsageFilterOption<UsageDashboardTimePreset>> timePresetOptions = BuildTimePresetOptions();

    private static IReadOnlyList<UsageFilterOption<UsageDashboardDimension>> BuildDimensionOptions() =>
    [
        new(UsageDashboardDimension.ByFriend, Loc.T("Usage.0062")),
        new(UsageDashboardDimension.ByModel, Loc.T("Usage.0063")),
        new(UsageDashboardDimension.ByDay, Loc.T("Usage.0064"))
    ];

    private static IReadOnlyList<UsageFilterOption<UsageDashboardBarMetric>> BuildMetricOptions() =>
    [
        new(UsageDashboardBarMetric.TotalTokens, Loc.T("Usage.0056")),
        new(UsageDashboardBarMetric.TurnCount, Loc.T("Usage.0065"))
    ];

    private static IReadOnlyList<UsageFilterOption<UsageDashboardTimePreset>> BuildTimePresetOptions() =>
    [
        new(UsageDashboardTimePreset.Today, Loc.T("Usage.TimeTodayOption")),
        new(UsageDashboardTimePreset.Last7Days, Loc.T("Usage.0066")),
        new(UsageDashboardTimePreset.Last30Days, Loc.T("Usage.0067")),
        new(UsageDashboardTimePreset.AllHistory, Loc.T("Usage.0068")),
        new(UsageDashboardTimePreset.CustomRange, Loc.T("Usage.0069"))
    ];

    private void RefreshLocalizedText()
    {
        dimensionOptions = BuildDimensionOptions();
        metricOptions = BuildMetricOptions();
        timePresetOptions = BuildTimePresetOptions();
        OnPropertyChanged(nameof(DimensionOptions));
        OnPropertyChanged(nameof(SelectedDimensionOption));
        OnPropertyChanged(nameof(MetricOptions));
        OnPropertyChanged(nameof(SelectedMetricOption));
        OnPropertyChanged(nameof(TrendSectionTitle));
        OnPropertyChanged(nameof(TrendChartHeaderTitle));
        OnPropertyChanged(nameof(DailyActivityChartTitle));
        OnPropertyChanged(nameof(PeriodLabel));
        OnPropertyChanged(nameof(TimePresetOptions));
        OnPropertyChanged(nameof(QuickTimePresetOptions));
        OnPropertyChanged(nameof(SelectedTimePresetOption));
        OnPropertyChanged(nameof(ModelSelectorTooltip));
        OnPropertyChanged(nameof(ModelSelectorFullTooltip));
        suppressFilterReload = true;
        try
        {
            RebuildFriendOptions();
            RebuildModelOptions();
        }
        finally
        {
            suppressFilterReload = false;
        }

        if (currentView is not null)
        {
            ApplyView();
        }
        else
        {
            summaryTotalTokens = EmptyUnknown(Loc.T("Usage.0056"));
            summaryInputTokens = EmptyUnknown(Loc.T("Usage.0008"));
            summaryOutputTokens = EmptyUnknown(Loc.T("Usage.0009"));
            summaryCacheHit = UsageCacheHitPresentation.EmptyUnknown();
            OnPropertyChanged(string.Empty);
        }

        RefreshRequestLocalizedText();
        RefreshQuotaLocalizedText();
    }

    public IEnumerable<UsageFilterOption<UsageDashboardTimePreset>> QuickTimePresetOptions =>
        TimePresetOptions.Where(option => option.Value != UsageDashboardTimePreset.CustomRange);

    public IReadOnlyList<UsageFilterOption<UsageDashboardDimension>> DimensionOptions => dimensionOptions;

    public UsageFilterOption<UsageDashboardDimension> SelectedDimensionOption
    {
        get => DimensionOptions.First(o => o.Value == Dimension);
        set { if (value is not null) Dimension = value.Value; }
    }

    public IReadOnlyList<UsageFilterOption<UsageDashboardBarMetric>> MetricOptions => metricOptions;

    public UsageFilterOption<UsageDashboardBarMetric> SelectedMetricOption
    {
        get => MetricOptions.First(o => o.Value == BarMetric);
        set { if (value is not null) BarMetric = value.Value; }
    }

    public IReadOnlyList<UsageFilterOption<UsageDashboardTimePreset>> TimePresetOptions => timePresetOptions;

    public UsageFilterOption<UsageDashboardTimePreset> SelectedTimePresetOption
    {
        get => TimePresetOptions.First(o => o.Value == TimePreset);
        set { if (value is not null) TimePreset = value.Value; }
    }

    public bool IsMoreFiltersOpen
    {
        get => isMoreFiltersOpen;
        set
        {
            if (SetProperty(ref isMoreFiltersOpen, value))
                OnPropertyChanged(nameof(ShowSecondaryFilterRow));
        }
    }

    public bool HasLowFrequencyFilters => IsQuotasTab
        ? HasQuotaNonDefaultPrefs
        : IncludeArchived
            || IsCustomRange
            || HasValidationError
            || !string.Equals(SelectedDisplayCurrency, "CNY", StringComparison.Ordinal);

    public bool ShowSecondaryFilterRow => IsQuotasTab
        ? IsMoreFiltersOpen
        : IsMoreFiltersOpen || HasValidationError;

    public string ActiveFilterSummaryText
    {
        get
        {
            if (IsQuotasTab)
                return QuotaActiveFilterSummaryText;

            var parts = new List<string>();
            if (IsSingleFriendSelected) parts.Add(SelectedFriend.DisplayName);
            if (HasActiveModelFilter && !string.IsNullOrWhiteSpace(activeModelLabel)) parts.Add(activeModelLabel);
            if (TimePreset == UsageDashboardTimePreset.Today) parts.Add(Loc.T("Usage.TimeTodaySummary"));
            else if (TimePreset == UsageDashboardTimePreset.Last7Days) parts.Add(Loc.T("Usage.0070"));
            else if (TimePreset == UsageDashboardTimePreset.AllHistory) parts.Add(Loc.T("Usage.0068"));
            else if (IsCustomRange && appliedDates is { } dates) parts.Add(Loc.F("Usage.0083", dates.From, dates.To));
            if (IncludeArchived) parts.Add(Loc.T("Usage.0071"));
            if (!string.Equals(SelectedDisplayCurrency, "CNY", StringComparison.Ordinal)) parts.Add(SelectedDisplayCurrency);
            return string.Join(" · ", parts);
        }
    }

    public bool HasActiveFilterSummary => !string.IsNullOrWhiteSpace(ActiveFilterSummaryText);

    public IReadOnlyList<UsageModelFilterOption> ModelOptions
    {
        get => modelOptions;
        private set => SetProperty(ref modelOptions, value);
    }

    public bool IsModelCatalogIncomplete
    {
        get => isModelCatalogIncomplete;
        private set
        {
            if (SetProperty(ref isModelCatalogIncomplete, value))
            {
                OnPropertyChanged(nameof(ModelSelectorTooltip));
                OnPropertyChanged(nameof(ModelSelectorFullTooltip));
            }
        }
    }

    public string ModelSelectorTooltip => IsModelCatalogIncomplete
        ? Loc.T("Usage.0072")
        : Loc.T("Usage.0073");

    public string ModelSelectorFullTooltip => SelectedModelOption.IsAll || IsModelCatalogIncomplete
        ? ModelSelectorTooltip
        : SelectedModelOption.DisplayName;

    public UsageModelFilterOption SelectedModelOption
    {
        get => selectedModelOption;
        set
        {
            var next = value ?? ModelOptions[0];
            if (!EqualityComparer<UsageModelFilterOption>.Default.Equals(selectedModelOption, next))
            {
                selectedModelOption = next;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ModelSelectorFullTooltip));
                if (!suppressFilterReload)
                {
                    var targetModelId = next.IsUnknownModel ? UsageDashboardQuery.UnknownModelId : next.ModelId;
                    var targetProvider = next.IsUnknownModel ? null : next.Provider;
                    var targetLabel = next.IsAll ? null : next.DisplayName;
                    _ = SetModelFilterAsync(targetProvider, targetModelId, targetLabel);
                }
            }
        }
    }

    public IReadOnlyList<UsageTeamOption> Teams
    {
        get => teams;
        private set
        {
            if (SetProperty(ref teams, value)) OnPropertyChanged(nameof(HasMultipleTeams));
        }
    }

    public bool HasMultipleTeams => Teams.Count > 1;

    public UsageTeamOption? SelectedTeam
    {
        get => selectedTeam;
        set
        {
            if (SetProperty(ref selectedTeam, value) && !suppressFilterReload && value is not null)
            {
                knownFriends.Clear();
                ledgerFriends.Clear();
                knownModels.Clear();
                suppressFilterReload = true;
                try
                {
                    SelectedFriend = FriendOptions[0];
                    SelectedModelOption = ModelOptions[0];
                    activeModelId = activeModelProvider = activeModelLabel = null;
                    RebuildFriendOptions();
                    RebuildModelOptions();
                    OnPropertyChanged(nameof(HasActiveModelFilter));
                    OnPropertyChanged(nameof(ActiveModelFilterLabel));
                    OnPropertyChanged(nameof(ActiveFilterSummaryText));
                    OnPropertyChanged(nameof(HasActiveFilterSummary));
                }
                finally { suppressFilterReload = false; }
                lastModelCatalogScopeKey = null;
                IsModelCatalogIncomplete = false;
                selectedDrilldownKey = null;
                OnSelectedTeamChangedForQuotas();
                _ = RefreshAsync();
            }
        }
    }

    public IReadOnlyList<UsageFriendFilterOption> FriendOptions
    {
        get => friendOptions;
        private set => SetProperty(ref friendOptions, value);
    }

    public UsageFriendFilterOption SelectedFriend
    {
        get => selectedFriend;
        set
        {
            var next = value ?? FriendOptions[0];
            if (!EqualityComparer<UsageFriendFilterOption>.Default.Equals(selectedFriend, next))
            {
                selectedFriend = next;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsSingleFriendSelected));
                OnPropertyChanged(nameof(ActiveFilterSummaryText));
                OnPropertyChanged(nameof(HasActiveFilterSummary));
                if (!suppressFilterReload)
                {
                    selectedDrilldownKey = null;
                    _ = RefreshAsync();
                }
            }
        }
    }

    public bool IsSingleFriendSelected => SelectedFriend.AgentId is not null;

    public bool IncludeArchived
    {
        get => includeArchived;
        set
        {
            if (SetProperty(ref includeArchived, value))
            {
                OnPropertyChanged(nameof(HasLowFrequencyFilters));
                OnPropertyChanged(nameof(ActiveFilterSummaryText));
                OnPropertyChanged(nameof(HasActiveFilterSummary));
                if (!suppressFilterReload)
                {
                    RebuildFriendOptions();
                    _ = RefreshAsync();
                }
            }
        }
    }

    public UsageDashboardDimension Dimension
    {
        get => dimension;
        set
        {
            if (SetProperty(ref dimension, value))
            {
                OnPropertyChanged(nameof(IsByFriend));
                OnPropertyChanged(nameof(IsByModel));
                OnPropertyChanged(nameof(IsByDay));
                OnPropertyChanged(nameof(SelectedDimensionOption));
                OnPropertyChanged(nameof(BarChartSectionTitle));
                RebuildVisuals();
            }
        }
    }

    public bool IsByFriend
    {
        get => Dimension == UsageDashboardDimension.ByFriend;
        set { if (value) Dimension = UsageDashboardDimension.ByFriend; }
    }

    public bool IsByModel
    {
        get => Dimension == UsageDashboardDimension.ByModel;
        set { if (value) Dimension = UsageDashboardDimension.ByModel; }
    }

    public bool IsByDay
    {
        get => Dimension == UsageDashboardDimension.ByDay;
        set { if (value) Dimension = UsageDashboardDimension.ByDay; }
    }

    public string BarChartSectionTitle => Dimension switch
    {
        UsageDashboardDimension.ByModel => Loc.T("Usage.0074"),
        UsageDashboardDimension.ByDay => Loc.T("Usage.0075"),
        _ => Loc.T("Usage.0076")
    };

    public UsageDashboardBarMetric BarMetric
    {
        get => barMetric;
        set
        {
            if (SetProperty(ref barMetric, value))
            {
                OnPropertyChanged(nameof(IsMetricTokens));
                OnPropertyChanged(nameof(IsMetricTurns));
                OnPropertyChanged(nameof(SelectedMetricOption));
                OnPropertyChanged(nameof(TrendSectionTitle));
                OnPropertyChanged(nameof(TrendChartHeaderTitle));
                RebuildVisuals();
            }
        }
    }

    public bool IsMetricTokens
    {
        get => BarMetric == UsageDashboardBarMetric.TotalTokens;
        set { if (value) BarMetric = UsageDashboardBarMetric.TotalTokens; }
    }

    public bool IsMetricTurns
    {
        get => BarMetric == UsageDashboardBarMetric.TurnCount;
        set { if (value) BarMetric = UsageDashboardBarMetric.TurnCount; }
    }

    public string TrendSectionTitle => IsMetricTurns ? Loc.T("Usage.0077") : Loc.T("Usage.0078");

    public UsageDashboardTimePreset TimePreset
    {
        get => timePreset;
        set
        {
            if (SetProperty(ref timePreset, value))
            {
                appliedDates = null;
                OnPropertyChanged(nameof(IsToday));
                OnPropertyChanged(nameof(IsLast7Days));
                OnPropertyChanged(nameof(IsLast30Days));
                OnPropertyChanged(nameof(IsAllHistory));
                OnPropertyChanged(nameof(IsCustomRange));
                OnPropertyChanged(nameof(SelectedTimePresetOption));
                OnPropertyChanged(nameof(HasLowFrequencyFilters));
                OnPropertyChanged(nameof(ShowSecondaryFilterRow));
                OnPropertyChanged(nameof(TimeWindowBadge));
                OnPropertyChanged(nameof(ActiveFilterSummaryText));
                OnPropertyChanged(nameof(HasActiveFilterSummary));
                if (!suppressFilterReload && value != UsageDashboardTimePreset.CustomRange)
                {
                    ValidationError = null;
                    selectedDrilldownKey = null;
                    _ = RefreshAsync();
                }
            }
        }
    }

    public bool IsToday { get => TimePreset == UsageDashboardTimePreset.Today; set { if (value) TimePreset = UsageDashboardTimePreset.Today; } }
    public bool IsLast7Days { get => TimePreset == UsageDashboardTimePreset.Last7Days; set { if (value) TimePreset = UsageDashboardTimePreset.Last7Days; } }
    public bool IsLast30Days { get => TimePreset == UsageDashboardTimePreset.Last30Days; set { if (value) TimePreset = UsageDashboardTimePreset.Last30Days; } }
    public bool IsAllHistory { get => TimePreset == UsageDashboardTimePreset.AllHistory; set { if (value) TimePreset = UsageDashboardTimePreset.AllHistory; } }
    public bool IsCustomRange { get => TimePreset == UsageDashboardTimePreset.CustomRange; set { if (value) TimePreset = UsageDashboardTimePreset.CustomRange; } }

    public string CustomFromText
    {
        get => customFromText;
        set => SetProperty(ref customFromText, value);
    }

    public string CustomToText
    {
        get => customToText;
        set => SetProperty(ref customToText, value);
    }

    public bool HasActiveModelFilter => !string.IsNullOrWhiteSpace(activeModelId);
    public string ActiveModelFilterLabel => string.IsNullOrWhiteSpace(activeModelLabel) ? string.Empty : Loc.F("Usage.0079", activeModelLabel);

    public bool IsLoading
    {
        get => isLoading;
        private set
        {
            if (SetProperty(ref isLoading, value))
            {
                OnPropertyChanged(nameof(IsAnyLoading));
                OnPropertyChanged(nameof(ShowInitialLoading));
                OnPropertyChanged(nameof(ShowEmptyState));
                OnPropertyChanged(nameof(ShowTurnEmptyBanner));
                OnPropertyChanged(nameof(HasChartContent));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool IsUnsupported
    {
        get => isUnsupported;
        private set
        {
            if (SetProperty(ref isUnsupported, value))
            {
                OnPropertyChanged(nameof(ShowEmptyState));
                OnPropertyChanged(nameof(ShowTurnEmptyBanner));
                OnPropertyChanged(nameof(ShowTurnUnsupportedBanner));
                OnPropertyChanged(nameof(HasLoadedView));
                OnPropertyChanged(nameof(HasChartContent));
            }
        }
    }

    public string? Error
    {
        get => error;
        private set
        {
            if (SetProperty(ref error, value))
            {
                OnPropertyChanged(nameof(HasError));
                OnPropertyChanged(nameof(ShowTurnErrorBanner));
                OnPropertyChanged(nameof(ShowEmptyState));
                OnPropertyChanged(nameof(ShowTurnEmptyBanner));
                OnPropertyChanged(nameof(HasChartContent));
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(Error);

    public string? ValidationError
    {
        get => validationError;
        private set
        {
            if (SetProperty(ref validationError, value))
            {
                OnPropertyChanged(nameof(HasValidationError));
                OnPropertyChanged(nameof(HasLowFrequencyFilters));
                OnPropertyChanged(nameof(ShowSecondaryFilterRow));
            }
        }
    }

    public bool HasValidationError => !string.IsNullOrWhiteSpace(ValidationError);

    public bool ShowInitialLoading => IsLoading && currentView is null;
    public bool HasLoadedView => currentView is not null && !IsUnsupported;

    public bool HasChartContent => HasLoadedView && !ShowEmptyState;

    public bool ShowEmptyState => !IsUnsupported && !HasError
        && currentView is not null
        && currentView.Friends.All(friend => friend.TurnCount == 0 && friend.RunCount == 0 && friend.TotalTokens.Value is null or 0)
        && currentView.ByModel.Count == 0
        && currentView.ByDay.Count == 0
        && currentView.TurnCount == 0
        && currentView.RunCount == 0
        && currentView.TotalTokens.Value is null or 0;

    public string TimeWindowBadge => TimePreset switch
    {
        UsageDashboardTimePreset.Today => Loc.T("Usage.TimeTodayBadge"),
        UsageDashboardTimePreset.Last7Days => Loc.T("Usage.0080"),
        UsageDashboardTimePreset.Last30Days => Loc.T("Usage.0081"),
        UsageDashboardTimePreset.AllHistory => Loc.T("Usage.0082"),
        UsageDashboardTimePreset.CustomRange when appliedDates is { } dates => Loc.F("Usage.0083", dates.From, dates.To),
        UsageDashboardTimePreset.CustomRange => Loc.T("Usage.0069"),
        _ => Loc.T("Usage.0084")
    };

    public string SummarySubtitle
    {
        get
        {
            if (IsQuotasTab)
                return Loc.F("Usage.Quota.SummarySubtitle", cachedReportedQuotas.Count + cachedUnreportedQuotas.Count, cachedReportedQuotas.Count);

            if (IsRequestsTab)
            {
                if (currentRequestView is null) return Loc.T("Usage.0085");
                var reqScope = IsSingleFriendSelected
                    ? Loc.F("Usage.0086", SelectedFriend.DisplayName)
                    : Loc.F("Usage.0087", currentRequestView.Friends.Count);
                var reqRefreshed = currentRequestView.GeneratedAt.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                return Loc.F("Usage.0088", reqScope, TimeWindowBadge, reqRefreshed);
            }

            if (currentView is null) return Loc.T("Usage.0085");
            var friendScope = IsSingleFriendSelected ? Loc.F("Usage.0086", SelectedFriend.DisplayName) : Loc.F("Usage.0087", currentView.Friends.Count);
            var refreshed = currentView.GeneratedAt.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            return Loc.F("Usage.0088", friendScope, TimeWindowBadge, refreshed);
        }
    }

    public UsageMetricDisplay SummaryTotalTokens
    {
        get => summaryTotalTokens;
        private set => SetProperty(ref summaryTotalTokens, value);
    }

    public UsageMetricDisplay SummaryInputTokens
    {
        get => summaryInputTokens;
        private set => SetProperty(ref summaryInputTokens, value);
    }

    public UsageMetricDisplay SummaryOutputTokens
    {
        get => summaryOutputTokens;
        private set => SetProperty(ref summaryOutputTokens, value);
    }

    public UsageCacheHitDisplay SummaryCacheHit
    {
        get => summaryCacheHit;
        private set
        {
            if (SetProperty(ref summaryCacheHit, value))
            {
                OnPropertyChanged(nameof(SummaryCacheHitPrimaryText));
                OnPropertyChanged(nameof(SummaryCacheHitBadge));
                OnPropertyChanged(nameof(SummaryCacheHitSubtitle));
                OnPropertyChanged(nameof(SummaryCacheHitTooltip));
                OnPropertyChanged(nameof(SummaryHasCacheHitBar));
                OnPropertyChanged(nameof(SummaryCacheHitFillStar));
                OnPropertyChanged(nameof(SummaryCacheHitRemainderStar));
            }
        }
    }

    public string SummaryCacheHitPrimaryText => summaryCacheHit.PrimaryText;
    public string? SummaryCacheHitBadge => summaryCacheHit.StateBadge;
    public string SummaryCacheHitSubtitle => summaryCacheHit.SubtitleText;
    public string SummaryCacheHitTooltip => summaryCacheHit.TooltipText;
    public bool SummaryHasCacheHitBar => summaryCacheHit.HasBar;
    public GridLength SummaryCacheHitFillStar => summaryCacheHit.FillStar;
    public GridLength SummaryCacheHitRemainderStar => summaryCacheHit.RemainderStar;

    public string SummaryTurnRunText => currentView is null
        ? "-"
        : Loc.F("Usage.0089", currentView.TurnCount, currentView.RunCount);

    public string SummaryTurnCountText => currentView is null ? "—" : currentView.TurnCount.ToString("N0", CultureInfo.InvariantCulture);

    public string SummaryTokenBreakdownLine => currentView is null
        ? string.Empty
        : SummaryTotalTokens.IsZeroRecorded
            ? Loc.T("Usage.0090")
            : Loc.F("Usage.0091", SummaryInputTokens.PrimaryText, SummaryOutputTokens.PrimaryText);

    public string SummaryRunCountText => currentView is null ? "—" : currentView.RunCount.ToString("N0", CultureInfo.InvariantCulture);

    public string SummaryTurnSubtitle => currentView is null
        ? string.Empty
        : IsSingleFriendSelected ? SelectedFriend.DisplayName : Loc.F("Usage.0092", currentView.Friends.Count);

    public string SummaryRunSubtitle
    {
        get
        {
            if (currentView is null) return string.Empty;
            if (currentView.Performance is { AverageRunDurationMs: { } runMs, RunDurationSampleCount: > 0 })
                return Loc.F("Usage.0093", FormatDurationMs(runMs));
            return Loc.T("Usage.0094");
        }
    }

    public string SummaryAvgTurnText => currentView?.Performance is { AverageTurnDurationMs: { } ms, TurnDurationSampleCount: > 0 }
        ? FormatDurationMs(ms)
        : "—";

    public string SummaryAvgTurnTooltip => currentView?.Performance is { AverageTurnDurationMs: { } ms, TurnDurationSampleCount: > 0 } perf
        ? Loc.F("Usage.0095", FormatDurationMs(ms), perf.TurnDurationSampleCount)
        : Loc.T("Usage.0096");

    public string SummaryAvgRunText => currentView?.Performance is { AverageRunDurationMs: { } ms, RunDurationSampleCount: > 0 }
        ? FormatDurationMs(ms)
        : "—";

    public string SummaryAvgRunTooltip => currentView?.Performance is { AverageRunDurationMs: { } ms, RunDurationSampleCount: > 0 } perf
        ? Loc.F("Usage.0097", FormatDurationMs(ms), perf.RunDurationSampleCount)
        : Loc.T("Usage.0098");

    public string SummaryThroughputText
    {
        get
        {
            var tp = currentView?.Performance?.OutputThroughput.FirstOrDefault(t => t.SampleCount > 0);
            if (tp is null) return "—";
            return tp.TokensPerSecond == 0
                ? "0 tok/s"
                : $"{tp.TokensPerSecond.ToString("0.#", CultureInfo.InvariantCulture)} tok/s";
        }
    }

    public string SummaryThroughputTooltip
    {
        get
        {
            var valid = currentView?.Performance?.OutputThroughput.Where(t => t.SampleCount > 0).ToList();
            if (valid is null || valid.Count == 0)
                return Loc.T("Usage.0099");
            return string.Join(Environment.NewLine, valid.Select(tp =>
            {
                var scope = tp.Scope == "run" ? "Run" : Loc.T("Usage.0100");
                var rate = tp.TokensPerSecond == 0 ? "0 tok/s" : $"{tp.TokensPerSecond.ToString("0.#", CultureInfo.InvariantCulture)} tok/s";
                return Loc.F("Usage.0101", scope, rate, tp.TimingBasis, tp.TokenBasis, tp.SampleCount, tp.Quality);
            }));
        }
    }

    public string DashboardInfoTooltip
    {
        get
        {
            if (currentView is null) return string.Empty;
            var lines = new List<string>
            {
                SummarySubtitle,
                BasisSummaryText,
                Loc.F("Usage.0102", SummaryCompletenessText)
            };
            if (FormatSources(currentView.Sources) is { Length: > 0 } src) lines.Add(src);
            if (HasNotes) lines.Add(NotesText);
            return string.Join(Environment.NewLine, lines);
        }
    }

    public double SummaryInputSplitValue => ComputeSplitSide(true);
    public double SummaryOutputSplitValue => ComputeSplitSide(false);
    public bool SummaryHasSplit => !double.IsNaN(SummaryInputSplitValue);
    public bool HasCompleteSplitPercent => SummaryHasSplit
        && currentView is not null
        && !IsIncomplete(currentView.InputTokens)
        && !IsIncomplete(currentView.OutputTokens);
    public string SplitIncompleteNote => currentView is null
        ? string.Empty
        : SummaryTotalTokens.IsZeroRecorded
            ? Loc.T("Usage.0103")
            : SummaryHasSplit
                ? Loc.T("Usage.0104")
                : Loc.T("Usage.0105");
    public GridLength SummaryInputSplitStar => SummaryHasSplit && (SummaryInputSplitValue + SummaryOutputSplitValue) > 0
        ? new GridLength(Math.Max(0.02, SummaryInputSplitValue), GridUnitType.Star)
        : new GridLength(0, GridUnitType.Pixel);
    public GridLength SummaryOutputSplitStar => SummaryHasSplit && (SummaryInputSplitValue + SummaryOutputSplitValue) > 0
        ? new GridLength(Math.Max(0.02, SummaryOutputSplitValue), GridUnitType.Star)
        : new GridLength(1, GridUnitType.Star);

    public string? SummaryTotalTokenBadge =>
        SummaryTotalTokens.IsUnknown ? Loc.T("Update.0057")
        : SummaryTotalTokens.IsPartial ? Loc.T("Ui.0097")
        : SummaryTotalTokens.StateTag;

    public string SummaryInputPercentText => FormatSplitPercent(true);
    public string SummaryOutputPercentText => FormatSplitPercent(false);
    public string SummarySplitTotalText => SummaryTotalTokens.PrimaryText;
    public string SummarySplitCaptionText => SummaryHasSplit
        ? "Token"
        : SummaryTotalTokens.IsZeroRecorded ? Loc.T("Usage.0108") : Loc.T("Usage.0109");

    private double ComputeSplitSide(bool isInput)
    {
        if (currentView?.InputTokens.Value is not { } inp || currentView.OutputTokens.Value is not { } outp)
            return double.NaN;
        if (inp < 0 || outp < 0 || (double)inp + outp <= 0) return double.NaN;
        return isInput ? inp : outp;
    }

    private string FormatSplitPercent(bool isInput)
    {
        if (currentView is null) return Loc.T("Update.0057");
        var metric = isInput ? currentView.InputTokens : currentView.OutputTokens;
        if (metric.Value is null) return Loc.T("Update.0057");
        if (currentView.InputTokens.Value is not { } inp || currentView.OutputTokens.Value is not { } outp)
            return Loc.T("Update.0057");
        if (IsIncomplete(currentView.InputTokens) || IsIncomplete(currentView.OutputTokens)) return "—";
        var sum = (double)inp + outp;
        if (sum <= 0) return IsExplicitZeroUsage(currentView) ? "0%" : Loc.T("Update.0057");
        var val = isInput ? inp : outp;
        return (val * 100d / sum).ToString("0.0", CultureInfo.InvariantCulture) + "%";
    }

    public string SummaryCompletenessText => currentView is null
        ? string.Empty
        : FormatCompleteness(currentView.Completeness, currentView.MissingDimensions);

    public string SummaryCompletenessTag => currentView?.Completeness switch
    {
        "complete" => Loc.T("Usage.0110"),
        "partial" => Loc.T("Usage.0106"),
        "unknown" => Loc.T("Usage.0111"),
        _ => string.Empty
    };

    public bool IsSummaryPartial => currentView?.Completeness == "partial";
    public bool IsSummaryUnknown => currentView is not null && currentView.Completeness == "unknown";

    public IReadOnlyList<UsageCurrencyChip> SummaryCosts
    {
        get => summaryCosts;
        private set
        {
            if (SetProperty(ref summaryCosts, value)) OnPropertyChanged(nameof(HasSummaryCosts));
        }
    }

    public bool HasSummaryCosts => SummaryCosts.Count > 0;

    public CurrencyConversionResult? SummaryConvertedCost
    {
        get => summaryConvertedCost;
        private set
        {
            if (!Equals(summaryConvertedCost, value))
            {
                summaryConvertedCost = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SummaryCostPrimaryText));
                OnPropertyChanged(nameof(SummaryCostStateBadge));
                OnPropertyChanged(nameof(SummaryCostTooltip));
            }
        }
    }

    public CurrencyConversionResult? SummaryConvertedLifetime
    {
        get => summaryConvertedLifetime;
        private set
        {
            if (!Equals(summaryConvertedLifetime, value))
            {
                summaryConvertedLifetime = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SummaryCostLifetimeLine));
                OnPropertyChanged(nameof(SummaryCostLifetimeTooltip));
            }
        }
    }

    public string SummaryCostPrimaryText => SummaryConvertedCost?.DisplayWithCurrencyText ?? "—";

    public string SummaryCostStateBadge
    {
        get
        {
            if (SummaryConvertedCost is not { } conv) return ShortCompletenessBadge(currentView?.Completeness);
            if (conv.IsExplicitZero) return Loc.T("Usage.0108");
            if (conv.Amount is null) return Loc.T("Update.0057");
            if (conv.IsPartial || conv.IsMissingRate) return Loc.T("Ui.0097");
            return ShortCompletenessBadge(currentView?.Completeness);
        }
    }

    private static string ShortCompletenessBadge(string? completeness) => completeness switch
    {
        "partial" => Loc.T("Ui.0097"),
        "unknown" => Loc.T("Update.0057"),
        _ => string.Empty
    };

    public string SummaryCostTooltip
    {
        get
        {
            var lines = new List<string>();
            if (SummaryConvertedCost is { } conv)
                lines.Add(conv.TooltipText);
            if (SummaryConvertedLifetime is { } life && SummaryLifetimeCosts.Count > 0)
            {
                lines.Add(Loc.F("Usage.0112", life.DisplayWithCurrencyText));
                lines.Add(life.TooltipText);
            }
            if (currentView is not null)
                lines.Add(currentView.CostBasis);
            return string.Join(Environment.NewLine, lines);
        }
    }

    public string SummaryCostFallbackText => SummaryConvertedCost?.DisplayWithCurrencyText ?? "—";

    public string SummaryCostFallbackTooltip => SummaryCostTooltip;

    public IReadOnlyList<UsageCurrencyChip> SummaryLifetimeCosts
    {
        get => summaryLifetimeCosts;
        private set
        {
            if (SetProperty(ref summaryLifetimeCosts, value))
            {
                OnPropertyChanged(nameof(HasSummaryLifetimeCosts));
                OnPropertyChanged(nameof(SummaryCostLifetimeLine));
                OnPropertyChanged(nameof(SummaryCostLifetimeTooltip));
            }
        }
    }

    public bool HasSummaryLifetimeCosts => SummaryLifetimeCosts.Count > 0;

    public string SummaryCostLifetimeLine
    {
        get
        {
            if (SummaryLifetimeCosts.Count == 0) return string.Empty;
            if (SummaryConvertedLifetime is { } life)
                return life.Amount is not null
                    ? Loc.F("Usage.0113", life.DisplayWithCurrencyText) + (life.IsMissingRate ? Loc.T("Member.0003") : string.Empty)
                    : Loc.T("Usage.0114");
            return string.Empty;
        }
    }

    public string SummaryCostLifetimeTooltip => SummaryCostTooltip;

    public string SummaryLifetimeFallbackText => SummaryLifetimeCosts.Count > 0
        ? Loc.T("Usage.0115")
        : Loc.T("Usage.0116");

    public string SummaryPerformanceText => currentView?.Performance is { } perf
        ? FormatPerformance(perf)
        : string.Empty;

    public bool HasSummaryPerformance => !string.IsNullOrWhiteSpace(SummaryPerformanceText);

    public string BasisSummaryText => currentView is null
        ? string.Empty
        : Loc.F("Usage.0117", currentView.TokenBasis, currentView.DateBasis, currentView.CostBasis);

    public string NotesText => currentView is { Notes.Count: > 0 }
        ? string.Join(Environment.NewLine, currentView.Notes.Select(note => "• " + note))
        : string.Empty;

    public bool HasNotes => !string.IsNullOrWhiteSpace(NotesText);

    public IReadOnlyList<UsageBarItem> BarItems
    {
        get => barItems;
        private set
        {
            if (SetProperty(ref barItems, value)) OnPropertyChanged(nameof(HasBars));
        }
    }

    public bool HasBars => BarItems.Count > 0;

    public IReadOnlyList<UsageTrendPoint> TrendPoints
    {
        get => trendPoints;
        private set
        {
            if (SetProperty(ref trendPoints, value)) OnPropertyChanged(nameof(HasTrendPoints));
        }
    }

    public bool HasTrendPoints => TrendPoints.Count > 0;

    public bool TrendShowSplitSeries
    {
        get => trendShowSplitSeries;
        private set
        {
            if (SetProperty(ref trendShowSplitSeries, value)) OnPropertyChanged(nameof(ShowSplitLegend));
        }
    }

    public UsageDailyBarMetric DailyBarMetric
    {
        get => dailyBarMetric;
        set
        {
            if (SetProperty(ref dailyBarMetric, value))
            {
                OnPropertyChanged(nameof(IsDailyMetricTurns));
                OnPropertyChanged(nameof(IsDailyMetricRuns));
                OnPropertyChanged(nameof(DailyActivityChartTitle));
                if (currentView is not null) BuildDailyColumns(currentView);
            }
        }
    }

    public bool IsDailyMetricTurns
    {
        get => DailyBarMetric == UsageDailyBarMetric.TurnCount;
        set { if (value) DailyBarMetric = UsageDailyBarMetric.TurnCount; }
    }

    public bool IsDailyMetricRuns
    {
        get => DailyBarMetric == UsageDailyBarMetric.RunCount;
        set { if (value) DailyBarMetric = UsageDailyBarMetric.RunCount; }
    }

    public string DailyActivityChartTitle => IsTrendAggregatedByWeek
        ? $"{Loc.T("Usage.0181")} · {Loc.T(IsDailyMetricRuns ? "Usage.0188" : "Usage.0100")}"
        : Loc.T(IsDailyMetricRuns ? "Usage.0118" : "Usage.0119");

    public IReadOnlyList<UsageColumnPoint> DailyActivityColumns
    {
        get => dailyActivityColumns;
        private set
        {
            if (SetProperty(ref dailyActivityColumns, value)) OnPropertyChanged(nameof(HasDailyColumns));
        }
    }

    public IReadOnlyList<UsageColumnPoint> DailyStackedColumns
    {
        get => dailyStackedColumns;
        private set
        {
            if (SetProperty(ref dailyStackedColumns, value)) OnPropertyChanged(nameof(HasDailyColumns));
        }
    }

    public bool HasDailyColumns => DailyActivityColumns.Count > 0 || DailyStackedColumns.Count > 0;

    public string ChartRangeTooltip
    {
        get => chartRangeTooltip;
        private set => SetProperty(ref chartRangeTooltip, value);
    }

    public bool IsTrendAggregatedByWeek
    {
        get => isTrendAggregatedByWeek;
        private set
        {
            if (!SetProperty(ref isTrendAggregatedByWeek, value)) return;
            OnPropertyChanged(nameof(DailyActivityChartTitle));
            OnPropertyChanged(nameof(TrendChartHeaderTitle));
        }
    }

    public IReadOnlyList<double> TokenSparkline { get => tokenSparkline; private set => SetProperty(ref tokenSparkline, value); }
    public IReadOnlyList<double> TurnSparkline { get => turnSparkline; private set => SetProperty(ref turnSparkline, value); }
    public IReadOnlyList<double> RunSparkline { get => runSparkline; private set => SetProperty(ref runSparkline, value); }
    public IReadOnlyList<UsageSparklinePoint> TokenSparklinePoints { get => tokenSparklinePoints; private set => SetProperty(ref tokenSparklinePoints, value); }
    public IReadOnlyList<UsageSparklinePoint> TurnSparklinePoints { get => turnSparklinePoints; private set => SetProperty(ref turnSparklinePoints, value); }
    public IReadOnlyList<UsageSparklinePoint> RunSparklinePoints { get => runSparklinePoints; private set => SetProperty(ref runSparklinePoints, value); }
    public ChartTooltipModel? DonutInputTooltip { get => donutInputTooltip; private set => SetProperty(ref donutInputTooltip, value); }
    public ChartTooltipModel? DonutOutputTooltip { get => donutOutputTooltip; private set => SetProperty(ref donutOutputTooltip, value); }
    public ChartTooltipModel? DonutSummaryTooltip { get => donutSummaryTooltip; private set => SetProperty(ref donutSummaryTooltip, value); }

    public IReadOnlyList<UsageFlatIndicatorRow> FlatIndicators
    {
        get => flatIndicators;
        private set
        {
            if (SetProperty(ref flatIndicators, value)) OnPropertyChanged(nameof(HasFlatIndicators));
        }
    }

    public bool HasFlatIndicators => FlatIndicators.Count > 0;

    public IReadOnlyList<UsageHeatmapWeekColumn> HeatmapWeeks
    {
        get => heatmapWeeks;
        private set
        {
            if (SetProperty(ref heatmapWeeks, value)) OnPropertyChanged(nameof(HasHeatmap));
        }
    }

    public IReadOnlyList<UsageHeatmapWeek> HeatmapChartWeeks
    {
        get => heatmapChartWeeks;
        private set => SetProperty(ref heatmapChartWeeks, value);
    }

    public bool HasHeatmap => HeatmapWeeks.Count > 0 || DateUnknownCell is not null;

    public UsageHeatmapCell? DateUnknownCell
    {
        get => dateUnknownCell;
        private set
        {
            if (SetProperty(ref dateUnknownCell, value)) OnPropertyChanged(nameof(HasDateUnknownBucket));
        }
    }

    public bool HasDateUnknownBucket => DateUnknownCell is not null;

    public UsageTableScope TableScope
    {
        get => tableScope;
        set
        {
            if (SetProperty(ref tableScope, value))
            {
                OnPropertyChanged(nameof(IsTableFriends));
                OnPropertyChanged(nameof(IsTableModels));
                OnPropertyChanged(nameof(IsTableDays));
                RebuildTableRows();
            }
        }
    }

    public bool IsTableFriends
    {
        get => TableScope == UsageTableScope.Friends;
        set { if (value) TableScope = UsageTableScope.Friends; }
    }

    public bool IsTableModels
    {
        get => TableScope == UsageTableScope.Models;
        set { if (value) TableScope = UsageTableScope.Models; }
    }

    public bool IsTableDays
    {
        get => TableScope == UsageTableScope.Days;
        set { if (value) TableScope = UsageTableScope.Days; }
    }

    public UsageTableSortColumn TableSortColumn
    {
        get => tableSortColumn;
        private set => SetProperty(ref tableSortColumn, value);
    }

    public bool TableSortDescending
    {
        get => tableSortDescending;
        private set => SetProperty(ref tableSortDescending, value);
    }

    public IReadOnlyList<UsageTableRow> TableRows
    {
        get => tableRows;
        private set
        {
            if (SetProperty(ref tableRows, value)) OnPropertyChanged(nameof(HasTableRows));
        }
    }

    public bool HasTableRows => TableRows.Count > 0;

    public UsageTableRow? SelectedTableRow
    {
        get => selectedTableRow;
        set
        {
            if (!SetProperty(ref selectedTableRow, value)) return;
            if (!syncingTableSelection && value is not null) SelectTableRow(value);
            OnPropertyChanged(nameof(ShowTableAction));
        }
    }

    public UsageDrilldownDetail? SelectedDetail
    {
        get => selectedDetail;
        private set
        {
            if (SetProperty(ref selectedDetail, value))
            {
                OnPropertyChanged(nameof(HasSelectedDetail));
                OnPropertyChanged(nameof(HasQuickFilterAction));
                OnPropertyChanged(nameof(ShowTableAction));
                OnPropertyChanged(nameof(SelectedDetailQuickSummary));
            }
        }
    }

    public bool HasSelectedDetail => SelectedDetail is not null;
    public bool ShowTableAction => SelectedTableRow is not null && HasQuickFilterAction;
    public bool HasQuickFilterAction => !string.IsNullOrWhiteSpace(SelectedDetail?.QuickFilterActionLabel);
    public string SelectedDetailQuickSummary => SelectedDetail is { } d
        ? $"{d.Title} · {d.TotalTokens.PrimaryText} · {d.TurnCountText}"
        : string.Empty;

    public async Task EnsureLoadedAsync()
    {
        if (currentView is not null)
        {
            if (activeTeamHint?.Invoke() is { } id && SelectedTeam?.TeamId != id
                && Teams.FirstOrDefault(team => team.TeamId == id) is { } active)
            {
                SelectedTeam = active;
                return;
            }
            _ = EnsureExchangeRatesLoadedAsync();
            return;
        }
        if (IsLoading) return;
        await LoadInitialAsync();
    }

    public Task EnsureExchangeRatesLoadedAsync(CancellationToken cancellationToken = default)
    {
        if (exchangeRateLoadTask is { IsCompleted: false })
            return exchangeRateLoadTask;
        exchangeRateLoadTask = LoadExchangeRatesCoreAsync(cancellationToken);
        return exchangeRateLoadTask;
    }

    private async Task LoadExchangeRatesCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            var latest = await exchangeRateProvider.GetLatestAsync(cancellationToken);
            if (latest is not null)
                ExchangeRateSnapshot = latest;
        }
        catch
        {
            // Keep existing cached snapshot or null (missing-rate fallback).
        }
    }

    private void RecomputeConvertedDisplays()
    {
        if (currentView is null) return;
        UpdateSummaryConvertedCosts(currentView);
        RefreshLedger();
        BarItems = BuildBarsForCurrentDimension(currentView);
        BuildHeatmap(currentView);
        BuildTrendSeries(currentView);
        BuildDailyColumns(currentView);
        RebuildTableRows();
        UpdateSelectionFlags();
    }

    private void UpdateSummaryConvertedCosts(UsageDashboardView v)
    {
        SummaryConvertedCost = ExchangeRateConverter.ConvertCosts(
            v.CostByCurrency, IsExplicitZeroUsage(v), v.Completeness, SelectedDisplayCurrency, ExchangeRateSnapshot);
        SummaryConvertedLifetime = v.LifetimeCostByCurrency.Count > 0
            ? ExchangeRateConverter.ConvertCosts(
                v.LifetimeCostByCurrency, false, v.Completeness, SelectedDisplayCurrency, ExchangeRateSnapshot)
            : null;
        OnPropertyChanged(nameof(SummaryCostPrimaryText));
        OnPropertyChanged(nameof(SummaryCostStateBadge));
        OnPropertyChanged(nameof(SummaryCostTooltip));
        OnPropertyChanged(nameof(SummaryCostFallbackText));
        OnPropertyChanged(nameof(SummaryCostFallbackTooltip));
        OnPropertyChanged(nameof(SummaryCostLifetimeLine));
        OnPropertyChanged(nameof(SummaryCostLifetimeTooltip));
    }

    public async Task LoadInitialAsync()
    {
        IsLoading = true;
        Error = null;
        IsUnsupported = false;
        try
        {
            IReadOnlyList<TeamView> teamList = [];
            try
            {
                var result = await gateway.AdminAsync(admin => admin.GetTeamsAsync());
                teamList = result.Teams;
            }
            catch (NotSupportedException)
            {
            }

            var hinted = activeTeamHint?.Invoke();
            var options = teamList.Select(t => new UsageTeamOption(t.TeamId, t.Name)).ToList();
            if (options.Count == 0 && hinted is { } fallbackTeamId)
                options.Add(new UsageTeamOption(fallbackTeamId, Loc.T("Usage.0120")));

            suppressFilterReload = true;
            try
            {
                Teams = options;
                SelectedTeam = (hinted is { } h ? options.FirstOrDefault(t => t.TeamId == h) : null)
                    ?? options.FirstOrDefault();
            }
            finally
            {
                suppressFilterReload = false;
            }

            if (SelectedTeam is null)
            {
                Error = Loc.T("Usage.0121");
                return;
            }

            await PopulateKnownFriendsAsync(SelectedTeam.TeamId);
        }
        catch (Exception exception)
        {
            Error = DescribeError(exception);
            return;
        }
        finally
        {
            IsLoading = false;
        }

        await RefreshAsync();
    }

    public Task RefreshAsync() => RefreshScopeAsync(null);

    private async Task RefreshScopeAsync(UsageDaySelection? pickedDays)
    {
        if (IsQuotasTab)
        {
            await RefreshQuotasAsync();
            return;
        }

        // A refresh keeps the last successful display in place. A new time scope
        // or a different team must not inherit a previous calendar selection.
        if (HasLedgerDay && (IsRequestsTab || currentView?.TeamId != SelectedTeam?.TeamId || pickedDays is not null))
        {
            ResetLedgerDay();
            RebuildLedger();
        }

        // A late result from the other tab must not replace a newer scope or its shared catalog.
        SelectedPeriod = null;
        if (IsRequestsTab)
        {
            ++querySequence;
            IsLoading = false;
            turnScopeDirty = true;
            requestScopeDirty = true;
            await RefreshRequestsAsync(resetOffset: true);
            return;
        }

        ++requestSequence;
        IsRequestsLoading = false;
        requestOffset = 0;
        requestScopeDirty = true;

        if (SelectedTeam is not { } team)
        {
            await LoadInitialAsync();
            return;
        }

        if (!TryResolveUsageRange(out var fromUtc, out var toUtc, out var rangeError))
        {
            ValidationError = rangeError;
            return;
        }

        if (HasLedgerDay && (ledgerQuery?.From != fromUtc || ledgerQuery?.To != toUtc))
        {
            ResetLedgerDay();
            RebuildLedger();
        }

        turnScopeDirty = false;

        _ = EnsureExchangeRatesLoadedAsync();
        ValidationError = null;
        var seq = ++querySequence;
        IsLoading = true;
        Error = null;
        IsUnsupported = false;

        try
        {
            if (knownFriends.Count == 0)
                await PopulateKnownFriendsAsync(team.TeamId);

            if (seq != querySequence) return;
            var effectiveIncludeArchived = IncludeArchived || SelectedFriend.Archived;
            var modelScopeKey = $"{team.TeamId:N}|{SelectedFriend.AgentId?.ToString("N") ?? "all"}|{effectiveIncludeArchived}|{fromUtc?.UtcTicks ?? -1}|{toUtc?.UtcTicks ?? -1}";
            var query = new UsageDashboardQuery
            {
                From = fromUtc,
                To = toUtc,
                TimeZoneId = TimeZoneInfo.Local.Id,
                AgentIds = SelectedFriend.AgentId is { } aid ? [aid] : null,
                ModelProvider = activeModelProvider,
                ModelId = activeModelId,
                IncludeArchived = effectiveIncludeArchived
            };

            var view = await gateway.AdminAsync(admin => admin.GetUsageDashboardAsync(team.TeamId, query));
            if (seq != querySequence) return;

            MergeFriendsIntoCache(view.Friends);
            RebuildFriendOptions();

            if (string.IsNullOrWhiteSpace(activeModelId))
            {
                knownModels.Clear();
                MergeModelsIntoCache(view.ByModel);
                lastModelCatalogScopeKey = modelScopeKey;
                IsModelCatalogIncomplete = false;
                RebuildModelOptions();
            }
            else if (!string.Equals(lastModelCatalogScopeKey, modelScopeKey, StringComparison.Ordinal) || IsModelCatalogIncomplete)
            {
                // Non-model scope changed (or previous catalog attempt failed) while a model filter is active:
                // fetch the unfiltered model catalog for this scope. On failure, keep known options and mark incomplete for retry.
                var catalogSucceeded = false;
                IReadOnlyList<UsageDashboardModelView>? catalogModels = null;
                try
                {
                    var unfilteredQuery = query with { ModelProvider = null, ModelId = null };
                    var catalogView = await gateway.AdminAsync(admin => admin.GetUsageDashboardAsync(team.TeamId, unfilteredQuery));
                    if (seq != querySequence) return;
                    catalogModels = catalogView.ByModel;
                    catalogSucceeded = true;
                }
                catch
                {
                    if (seq != querySequence) return;
                }

                if (catalogSucceeded && catalogModels is not null)
                {
                    knownModels.Clear();
                    MergeModelsIntoCache(catalogModels);
                    MergeModelsIntoCache(view.ByModel);
                    lastModelCatalogScopeKey = modelScopeKey;
                    IsModelCatalogIncomplete = false;
                }
                else
                {
                    MergeModelsIntoCache(view.ByModel);
                    lastModelCatalogScopeKey = null;
                    IsModelCatalogIncomplete = true;
                }
                RebuildModelOptions();
            }
            else
            {
                MergeModelsIntoCache(view.ByModel);
                RebuildModelOptions();
            }

            if (ledgerQuery is { } prior && (prior.ModelId != query.ModelId || prior.ModelProvider != query.ModelProvider
                || prior.IncludeArchived != query.IncludeArchived || !((prior.AgentIds ?? []).SequenceEqual(query.AgentIds ?? []))))
                ledgerDayView = null;
            ledgerQuery = query;
            currentView = view;
            ApplyView();
            if (seq != querySequence) return;
            if (pickedDays is { Dates.Length: > 0 })
                DaySelection = pickedDays;
            if (HasLedgerDay)
                await RequestLedgerDaysAsync();
        }
        catch (NotSupportedException)
        {
            if (seq != querySequence) return;
            IsUnsupported = true;
            currentView = null;
            ledgerQuery = null;
            RefreshLedger();
            BarItems = [];
            TrendPoints = [];
            DailyActivityColumns = [];
            DailyStackedColumns = [];
            ChartRangeTooltip = string.Empty;
            IsTrendAggregatedByWeek = false;
            TokenSparkline = [];
            TurnSparkline = [];
            RunSparkline = [];
            TokenSparklinePoints = [];
            TurnSparklinePoints = [];
            RunSparklinePoints = [];
            DonutInputTooltip = null;
            DonutOutputTooltip = null;
            DonutSummaryTooltip = null;
            FlatIndicators = [];
            HeatmapWeeks = [];
            HeatmapChartWeeks = [];
            DateUnknownCell = null;
            TableRows = [];
            SelectedTableRow = null;
            SelectedDetail = null;
            SummaryCacheHit = UsageCacheHitPresentation.EmptyUnknown();
        }
        catch (Exception exception)
        {
            if (seq != querySequence) return;
            Error = DescribeError(exception);
        }
        finally
        {
            if (seq == querySequence) IsLoading = false;
        }
    }

    public Task ResetFiltersAsync()
    {
        if (IsQuotasTab)
        {
            ResetQuotaFilters();
            return Task.CompletedTask;
        }

        suppressFilterReload = true;
        try
        {
            SelectedFriend = FriendOptions[0];
            IncludeArchived = false;
            SelectedDisplayCurrency = "CNY";
            activeModelProvider = null;
            activeModelId = null;
            activeModelLabel = null;
            SelectedModelOption = ModelOptions[0];
            OnPropertyChanged(nameof(HasActiveModelFilter));
            OnPropertyChanged(nameof(ActiveModelFilterLabel));
            TimePreset = UsageDashboardTimePreset.Last30Days;
            ValidationError = null;
            selectedDrilldownKey = null;
            IsMoreFiltersOpen = false;
            OnPropertyChanged(nameof(HasLowFrequencyFilters));
            OnPropertyChanged(nameof(ShowSecondaryFilterRow));
            OnPropertyChanged(nameof(ActiveFilterSummaryText));
            OnPropertyChanged(nameof(HasActiveFilterSummary));
        }
        finally
        {
            suppressFilterReload = false;
        }
        return RefreshScopeAsync(UsageDaySelection.Empty);
    }

    public Task SetModelFilterAsync(string? provider, string? modelId, string? displayLabel)
    {
        activeModelProvider = string.IsNullOrWhiteSpace(provider) ? null : provider;
        activeModelId = string.IsNullOrWhiteSpace(modelId) ? null : modelId;
        activeModelLabel = displayLabel;
        selectedDrilldownKey = null;
        SyncSelectedModelOption();
        OnPropertyChanged(nameof(HasActiveModelFilter));
        OnPropertyChanged(nameof(ActiveModelFilterLabel));
        OnPropertyChanged(nameof(HasLowFrequencyFilters));
        OnPropertyChanged(nameof(ShowSecondaryFilterRow));
        OnPropertyChanged(nameof(ActiveFilterSummaryText));
        OnPropertyChanged(nameof(HasActiveFilterSummary));
        return RefreshAsync();
    }

    private async Task PopulateKnownFriendsAsync(Guid teamId)
    {
        try
        {
            var agents = await gateway.AdminAsync(admin => admin.GetTeamAgentsAsync(teamId));
            if (SelectedTeam?.TeamId != teamId) return;
            foreach (var agent in agents.Agents)
            {
                knownFriends[agent.AgentId] = (agent.Name, agent.Archived, false);
                ledgerFriends[agent.AgentId] = ContractMapping.ToFriend(agent with { Quota = null }, avatars: quotaAvatars);
            }
            RebuildFriendOptions();
        }
        catch
        {
            // View.Friends will still populate options if GetTeamAgentsAsync is unavailable.
        }
    }

    private void MergeFriendsIntoCache(IReadOnlyList<UsageDashboardFriendView> friends)
    {
        foreach (var friend in friends)
            knownFriends[friend.AgentId] = (friend.Name, friend.Archived, friend.IsClone);
    }

    private void RebuildFriendOptions()
    {
        var previousId = selectedFriend.AgentId;
        var list = new List<UsageFriendFilterOption> { new(null, Loc.T("Usage.0054")) };
        foreach (var kv in knownFriends.OrderBy(k => k.Value.Archived).ThenBy(k => k.Value.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (!IncludeArchived && kv.Value.Archived && previousId != kv.Key) continue;
            var suffix = kv.Value.Archived ? Loc.T("Usage.0122") : kv.Value.IsClone ? Loc.T("Usage.0123") : string.Empty;
            list.Add(new UsageFriendFilterOption(kv.Key, kv.Value.Name + suffix, kv.Value.Archived, kv.Value.IsClone));
        }

        if (FriendOptions.SequenceEqual(list)) return;
        var prevSuppress = suppressFilterReload;
        suppressFilterReload = true;
        try
        {
            FriendOptions = list;
            selectedFriend = list.FirstOrDefault(o => o.AgentId == previousId) ?? list[0];
            OnPropertyChanged(nameof(SelectedFriend));
            OnPropertyChanged(nameof(IsSingleFriendSelected));
        }
        finally
        {
            suppressFilterReload = prevSuppress;
        }
    }

    private void MergeModelsIntoCache(IReadOnlyList<UsageDashboardModelView> models)
    {
        foreach (var model in models)
        {
            var isUnknown = model.ModelUnknown || string.IsNullOrWhiteSpace(model.ModelId);
            var key = isUnknown ? UsageDashboardQuery.UnknownModelId : $"{model.Provider}:{model.ModelId}";
            var label = ModelLabel(model);
            knownModels[key] = new UsageModelFilterOption(
                isUnknown ? null : model.Provider,
                isUnknown ? UsageDashboardQuery.UnknownModelId : model.ModelId,
                isUnknown,
                label);
        }
    }

    private void RebuildModelOptions()
    {
        var list = new List<UsageModelFilterOption> { new(null, null, false, Loc.T("Usage.0055")) };
        foreach (var opt in knownModels.Values
                     .OrderBy(o => o.IsUnknownModel)
                     .ThenBy(o => o.DisplayName, StringComparer.CurrentCultureIgnoreCase))
        {
            list.Add(opt);
        }

        if (!string.IsNullOrWhiteSpace(activeModelId))
        {
            var exists = list.Any(o => MatchesActiveModel(o, activeModelProvider, activeModelId));
            if (!exists)
            {
                var isUnknown = string.Equals(activeModelId, UsageDashboardQuery.UnknownModelId, StringComparison.Ordinal);
                var label = activeModelLabel ?? (isUnknown ? Loc.T("Usage.0124") : string.IsNullOrWhiteSpace(activeModelProvider) ? activeModelId! : $"{activeModelProvider} / {activeModelId}");
                list.Add(new UsageModelFilterOption(isUnknown ? null : activeModelProvider, activeModelId, isUnknown, label));
            }
        }

        if (ModelOptions.SequenceEqual(list))
        {
            SyncSelectedModelOption();
            return;
        }
        var prevSuppress = suppressFilterReload;
        suppressFilterReload = true;
        try
        {
            ModelOptions = list;
            selectedModelOption = string.IsNullOrWhiteSpace(activeModelId)
                ? list[0]
                : list.FirstOrDefault(o => MatchesActiveModel(o, activeModelProvider, activeModelId)) ?? list[0];
            OnPropertyChanged(nameof(SelectedModelOption));
            OnPropertyChanged(nameof(ModelSelectorFullTooltip));
        }
        finally
        {
            suppressFilterReload = prevSuppress;
        }
    }

    private void SyncSelectedModelOption()
    {
        var prevSuppress = suppressFilterReload;
        suppressFilterReload = true;
        try
        {
            selectedModelOption = string.IsNullOrWhiteSpace(activeModelId)
                ? ModelOptions[0]
                : ModelOptions.FirstOrDefault(o => MatchesActiveModel(o, activeModelProvider, activeModelId)) ?? ModelOptions[0];
            OnPropertyChanged(nameof(SelectedModelOption));
            OnPropertyChanged(nameof(ModelSelectorFullTooltip));
        }
        finally
        {
            suppressFilterReload = prevSuppress;
        }
    }

    private static bool MatchesActiveModel(UsageModelFilterOption opt, string? provider, string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return opt.IsAll;
        if (string.Equals(modelId, UsageDashboardQuery.UnknownModelId, StringComparison.Ordinal))
            return opt.IsUnknownModel;
        return !opt.IsUnknownModel
            && string.Equals(opt.ModelId, modelId, StringComparison.Ordinal)
            && string.Equals(opt.Provider ?? string.Empty, provider ?? string.Empty, StringComparison.Ordinal);
    }

    internal bool TryApplyCustomRange(string fromText, string toText, UsageDaySelection? pickedDays = null)
    {
        if (!TryParseCustomRange(fromText, toText, out _, out _, out var error))
        {
            ValidationError = error;
            return false;
        }

        ValidationError = null;
        CustomFromText = fromText;
        CustomToText = toText;
        TimePreset = UsageDashboardTimePreset.CustomRange;
        _ = RefreshScopeAsync(pickedDays ?? UsageDaySelection.Empty);
        return true;
    }

    internal (string From, string To) GetDateRangeDraft()
    {
        ValidationError = null;
        if (IsAllHistory) return (string.Empty, string.Empty);
        if (IsCustomRange) return (CustomFromText, CustomToText);
        var today = DateOnly.FromDateTime(DateTime.Today);
        return (today.AddDays(1 - PresetCalendarDays).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    private int PresetCalendarDays => TimePreset switch
    {
        UsageDashboardTimePreset.Today => 1,
        UsageDashboardTimePreset.Last7Days => 7,
        UsageDashboardTimePreset.Last30Days => 30,
        _ => 0
    };

    private bool TryResolveUsageRange(out DateTimeOffset? from, out DateTimeOffset? to, out string? validationMessage)
    {
        from = null;
        to = null;
        validationMessage = null;
        var today = DateOnly.FromDateTime(DateTime.Today);
        var timeZone = TimeZoneInfo.Local;
        if (TimePreset == UsageDashboardTimePreset.CustomRange)
        {
            if (!TryParseCustomRange(CustomFromText, CustomToText, out var start, out var end, out validationMessage))
                return false;
            from = UsageDayStart(start, timeZone);
            to = UsageDayStart(end.AddDays(1), timeZone);
            if (to <= from)
            {
                validationMessage = Loc.T("Usage.0126");
                return false;
            }
            appliedDates = (CustomFromText.Trim(), CustomToText.Trim());
            OnPropertyChanged(nameof(TimeWindowBadge));
            OnPropertyChanged(nameof(HasActiveFilterSummary));
            OnPropertyChanged(nameof(ActiveFilterSummaryText));
            return true;
        }

        var days = PresetCalendarDays;
        if (days > 0)
        {
            from = UsageDayStart(today.AddDays(1 - days), timeZone);
            to = UsageDayStart(today.AddDays(1), timeZone);
        }
        return true;
    }

    private static bool TryParseCustomRange(string fromText, string toText, out DateOnly from, out DateOnly to, out string? error)
    {
        var startValid = DateOnly.TryParseExact(fromText.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out from);
        var endValid = DateOnly.TryParseExact(toText.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out to);
        error = !startValid || !endValid || to == DateOnly.MaxValue ? Loc.T("Usage.0125")
            : to < from ? Loc.T("Usage.0126")
            : to.DayNumber - from.DayNumber >= 366 ? Loc.T("Usage.0127")
            : null;
        return error is null;
    }

    internal static DateTimeOffset UsageDayStart(DateOnly date, TimeZoneInfo timeZone)
    {
        var midnight = date.ToDateTime(TimeOnly.MinValue);
        // Some zones advance the clock at midnight. Start at the first valid minute.
        while (timeZone.IsInvalidTime(midnight)) midnight = midnight.AddMinutes(1);
        var offset = timeZone.IsAmbiguousTime(midnight)
            ? timeZone.GetAmbiguousTimeOffsets(midnight).Max()
            : timeZone.GetUtcOffset(midnight);
        return new DateTimeOffset(midnight, offset).ToUniversalTime();
    }

    private void ApplyView()
    {
        if (currentView is null) return;
        var v = currentView;
        SummaryTotalTokens = FormatTokenMetric(Loc.T("Usage.0056"), v.TotalTokens, v.TurnCount, v.RunCount, v.Completeness);
        SummaryInputTokens = FormatTokenMetric(Loc.T("Usage.0008"), v.InputTokens, v.TurnCount, v.RunCount, v.Completeness);
        SummaryOutputTokens = FormatTokenMetric(Loc.T("Usage.0009"), v.OutputTokens, v.TurnCount, v.RunCount, v.Completeness);
        SummaryCacheHit = UsageCacheHitPresentation.FormatSummary(TryGetCacheHits(v));
        SummaryCosts = BuildCurrencyChips(v.CostByCurrency);
        SummaryLifetimeCosts = BuildCurrencyChips(v.LifetimeCostByCurrency);
        UpdateSummaryConvertedCosts(v);
        BuildDonutTooltips(v);

        OnPropertyChanged(nameof(HasLoadedView));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(HasChartContent));
        OnPropertyChanged(nameof(SummarySubtitle));
        OnPropertyChanged(nameof(SummaryTurnRunText));
        OnPropertyChanged(nameof(SummaryTurnCountText));
        OnPropertyChanged(nameof(SummaryTokenBreakdownLine));
        OnPropertyChanged(nameof(SummaryRunCountText));
        OnPropertyChanged(nameof(SummaryTurnSubtitle));
        OnPropertyChanged(nameof(SummaryRunSubtitle));
        OnPropertyChanged(nameof(SummaryInputSplitValue));
        OnPropertyChanged(nameof(SummaryOutputSplitValue));
        OnPropertyChanged(nameof(SummaryHasSplit));
        OnPropertyChanged(nameof(HasCompleteSplitPercent));
        OnPropertyChanged(nameof(SplitIncompleteNote));
        OnPropertyChanged(nameof(SummaryInputSplitStar));
        OnPropertyChanged(nameof(SummaryOutputSplitStar));
        OnPropertyChanged(nameof(SummaryTotalTokenBadge));
        OnPropertyChanged(nameof(SummaryInputPercentText));
        OnPropertyChanged(nameof(SummaryOutputPercentText));
        OnPropertyChanged(nameof(SummarySplitTotalText));
        OnPropertyChanged(nameof(SummarySplitCaptionText));
        OnPropertyChanged(nameof(ActiveFilterSummaryText));
        OnPropertyChanged(nameof(HasActiveFilterSummary));
        OnPropertyChanged(nameof(SummaryCompletenessText));
        OnPropertyChanged(nameof(SummaryCompletenessTag));
        OnPropertyChanged(nameof(IsSummaryPartial));
        OnPropertyChanged(nameof(IsSummaryUnknown));
        OnPropertyChanged(nameof(SummaryCostFallbackText));
        OnPropertyChanged(nameof(SummaryCostFallbackTooltip));
        OnPropertyChanged(nameof(SummaryCostLifetimeLine));
        OnPropertyChanged(nameof(SummaryCostLifetimeTooltip));
        OnPropertyChanged(nameof(SummaryLifetimeFallbackText));
        OnPropertyChanged(nameof(SummaryAvgTurnText));
        OnPropertyChanged(nameof(SummaryAvgTurnTooltip));
        OnPropertyChanged(nameof(SummaryAvgRunText));
        OnPropertyChanged(nameof(SummaryAvgRunTooltip));
        OnPropertyChanged(nameof(SummaryThroughputText));
        OnPropertyChanged(nameof(SummaryThroughputTooltip));
        OnPropertyChanged(nameof(DashboardInfoTooltip));
        OnPropertyChanged(nameof(SummaryPerformanceText));
        OnPropertyChanged(nameof(HasSummaryPerformance));
        OnPropertyChanged(nameof(BasisSummaryText));
        OnPropertyChanged(nameof(NotesText));
        OnPropertyChanged(nameof(HasNotes));
        OnPropertyChanged(nameof(TimeWindowBadge));

        FlatIndicators = BuildFlatIndicators(v);
        RefreshLedger();
        RebuildVisuals();
    }

    private IReadOnlyList<UsageBarItem> BuildBarsForCurrentDimension(UsageDashboardView view) => Dimension switch
    {
        UsageDashboardDimension.ByModel => BuildModelBars(view),
        UsageDashboardDimension.ByDay => BuildDayBars(view),
        _ => BuildFriendBars(view)
    };

    private void RebuildVisuals()
    {
        if (currentView is null) return;

        var bars = BuildBarsForCurrentDimension(currentView);
        BarItems = bars;
        BuildHeatmap(currentView);
        BuildTrendSeries(currentView);
        BuildDailyColumns(currentView);
        RebuildTableRows();

        if (IsDetailsTab && SelectedTableRow is { } selected)
        {
            SelectTableRow(selected);
            return;
        }
        if (SelectedPeriod is { Start: { } start, End: { } end })
        {
            SelectPeriod(start, end);
            return;
        }
        // Preserve user's active selection across metric switches, or pick top item / summary automatically.
        var matchedBar = selectedDrilldownKey is not null
            ? BarItems.FirstOrDefault(b => b.Key == selectedDrilldownKey)
            : null;
        if (matchedBar is not null)
        {
            SelectBar(matchedBar);
            return;
        }

        var matchedDay = selectedDrilldownKey is not null
            ? HeatmapWeeks.SelectMany(w => w.Days).FirstOrDefault(c => c.Key == selectedDrilldownKey)
                ?? (DateUnknownCell?.Key == selectedDrilldownKey ? DateUnknownCell : null)
            : null;
        if (matchedDay is not null)
        {
            var period = SelectedPeriod;
            SelectHeatmapCell(matchedDay);
            SelectedPeriod = period;
            return;
        }

        if (BarItems.Count > 0)
            SelectBar(BarItems[0]);
        else if (DateUnknownCell is { } unknownDay)
        {
            SelectHeatmapCell(unknownDay);
            SelectedPeriod = null;
        }
        else
            SelectedDetail = BuildSummaryDetail(currentView);
    }

    private IReadOnlyList<UsageBarItem> BuildFriendBars(UsageDashboardView view)
    {
        var raw = view.Friends.Select(f =>
        {
            long? metricVal = BarMetric == UsageDashboardBarMetric.TurnCount
                ? f.TurnCount
                : f.TotalTokens.Value;
            return (Friend: f, Val: metricVal);
        })
        .OrderByDescending(x => x.Val ?? -1)
        .ThenBy(x => x.Friend.Name, StringComparer.CurrentCultureIgnoreCase)
        .ToList();

        var max = raw.Where(x => x.Val is > 0).Select(x => x.Val!.Value).DefaultIfEmpty(0).Max();
        var items = new List<UsageBarItem>(raw.Count);
        foreach (var (friend, val) in raw)
        {
            var display = FormatTokenMetric(Loc.T("Usage.0056"), friend.TotalTokens, friend.TurnCount, friend.RunCount, friend.Completeness);
            var primaryText = BarMetric == UsageDashboardBarMetric.TurnCount
                ? Loc.F("Usage.0128", friend.TurnCount)
                : display.PrimaryText;
            var ratio = max > 0 && val is > 0 ? Math.Clamp((double)val.Value / max, 0.0, 1.0) : 0d;
            var zero = IsExplicitZeroUsage(friend);
            var converted = ExchangeRateConverter.ConvertCosts(friend.CostByCurrency, zero, friend.Completeness, SelectedDisplayCurrency, ExchangeRateSnapshot);
            var costLine = FormatBarCostLine(converted);
            var badge = friend.IsClone ? Loc.T("Usage.0129") : friend.Archived ? Loc.T("Usage.0130") : null;
            var statusTag = BuildStatusTag(friend.Completeness, friend.TotalTokens, friend.CostByCurrency, friend, converted);
            var (statusKind, _, _) = ExtractStatusColumn(friend, converted);
            var convertedLife = friend.LifetimeCostByCurrency.Count > 0
                ? ExchangeRateConverter.ConvertCosts(friend.LifetimeCostByCurrency, false, friend.Completeness, SelectedDisplayCurrency, ExchangeRateSnapshot)
                : null;

            items.Add(new UsageBarItem
            {
                Key = $"friend:{friend.AgentId:N}",
                Title = friend.Name,
                SecondaryBadge = badge,
                MetricDisplay = display,
                SortValue = val,
                PrimaryValueText = primaryText,
                CostSummaryText = costLine,
                StatusTag = statusTag,
                StatusKind = statusKind,
                IsUnknown = BarMetric == UsageDashboardBarMetric.TotalTokens && display.IsUnknown,
                IsPartial = friend.Completeness == "partial" || converted.IsPartial,
                IsZeroRecorded = zero,
                Ratio = ratio,
                TooltipText = $"{friend.Name} · {primaryText}\n{converted.TooltipText}"
                    + (convertedLife is not null ? Loc.F("Usage.0131", convertedLife.DisplayWithCurrencyText) : string.Empty),
                RichTooltip = BuildRankingRichTooltip(friend.Name, statusTag ?? badge, friend, converted, convertedLife),
                FriendData = friend
            });
        }
        return items;
    }

    private IReadOnlyList<UsageBarItem> BuildModelBars(UsageDashboardView view)
    {
        var raw = view.ByModel.Select(m =>
        {
            long? metricVal = BarMetric == UsageDashboardBarMetric.TurnCount
                ? m.TurnCount
                : m.TotalTokens.Value;
            return (Model: m, Val: metricVal);
        })
        .OrderByDescending(x => x.Val ?? -1)
        .ThenBy(x => ModelLabel(x.Model), StringComparer.CurrentCultureIgnoreCase)
        .ToList();

        var max = raw.Where(x => x.Val is > 0).Select(x => x.Val!.Value).DefaultIfEmpty(0).Max();
        var items = new List<UsageBarItem>(raw.Count);
        foreach (var (model, val) in raw)
        {
            var label = ModelLabel(model);
            var display = FormatTokenMetric(Loc.T("Usage.0056"), model.TotalTokens, model.TurnCount, model.RunCount, model.Completeness);
            var primaryText = BarMetric == UsageDashboardBarMetric.TurnCount
                ? Loc.F("Usage.0128", model.TurnCount)
                : display.PrimaryText;
            var ratio = max > 0 && val is > 0 ? Math.Clamp((double)val.Value / max, 0.0, 1.0) : 0d;
            var zero = IsExplicitZeroUsage(model);
            var converted = ExchangeRateConverter.ConvertCosts(model.CostByCurrency, zero, model.Completeness, SelectedDisplayCurrency, ExchangeRateSnapshot);
            var costLine = FormatBarCostLine(converted);
            var keyId = model.ModelUnknown ? UsageDashboardQuery.UnknownModelId : $"{model.Provider}:{model.ModelId}";

            var statusTag = BuildStatusTag(model.Completeness, model.TotalTokens, model.CostByCurrency, model, converted);
            var (statusKind, _, _) = ExtractStatusColumn(model, converted);
            items.Add(new UsageBarItem
            {
                Key = $"model:{keyId}",
                Title = label,
                SecondaryBadge = model.ModelUnknown ? Loc.T("Usage.0124") : null,
                MetricDisplay = display,
                SortValue = val,
                PrimaryValueText = primaryText,
                CostSummaryText = costLine,
                StatusTag = statusTag,
                StatusKind = statusKind,
                IsUnknown = BarMetric == UsageDashboardBarMetric.TotalTokens && display.IsUnknown,
                IsPartial = model.Completeness == "partial" || converted.IsPartial,
                IsZeroRecorded = zero,
                Ratio = ratio,
                TooltipText = $"{label} · {primaryText}\n{converted.TooltipText}",
                RichTooltip = BuildRankingRichTooltip(label, statusTag ?? (model.ModelUnknown ? Loc.T("Usage.0124") : null), model, converted, null),
                ModelData = model
            });
        }
        return items;
    }

    private IReadOnlyList<UsageBarItem> BuildDayBars(UsageDashboardView view)
    {
        var raw = view.ByDay.Select(d =>
        {
            long? metricVal = BarMetric == UsageDashboardBarMetric.TurnCount
                ? d.TurnCount
                : d.TotalTokens.Value;
            return (Day: d, Val: metricVal);
        })
        .OrderByDescending(x => x.Val ?? -1)
        .ThenByDescending(x => x.Day.Date ?? DateOnly.MinValue)
        .ToList();

        var max = raw.Where(x => x.Val is > 0).Select(x => x.Val!.Value).DefaultIfEmpty(0).Max();
        var items = new List<UsageBarItem>(raw.Count);
        foreach (var (day, val) in raw)
        {
            var label = day.DateUnknown ? Loc.T("Usage.0132") : day.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "—";
            var key = day.DateUnknown ? "day:unknown" : $"day:{day.Date:yyyy-MM-dd}";
            var display = FormatTokenMetric(Loc.T("Usage.0056"), day.TotalTokens, day.TurnCount, day.RunCount, day.Completeness);
            var primaryText = BarMetric == UsageDashboardBarMetric.TurnCount
                ? Loc.F("Usage.0128", day.TurnCount)
                : display.PrimaryText;
            var ratio = max > 0 && val is > 0 ? Math.Clamp((double)val.Value / max, 0.0, 1.0) : 0d;
            var zero = IsExplicitZeroUsage(day);
            var converted = ExchangeRateConverter.ConvertCosts(day.CostByCurrency, zero, day.Completeness, SelectedDisplayCurrency, ExchangeRateSnapshot);
            var costLine = FormatBarCostLine(converted);

            var statusTag = BuildStatusTag(day.Completeness, day.TotalTokens, day.CostByCurrency, day, converted);
            var (statusKind, _, _) = ExtractStatusColumn(day, converted);
            items.Add(new UsageBarItem
            {
                Key = key,
                Title = label,
                SecondaryBadge = day.DateUnknown ? Loc.T("Usage.0133") : null,
                MetricDisplay = display,
                SortValue = val,
                PrimaryValueText = primaryText,
                CostSummaryText = costLine,
                StatusTag = statusTag,
                StatusKind = statusKind,
                IsUnknown = BarMetric == UsageDashboardBarMetric.TotalTokens && display.IsUnknown,
                IsPartial = day.Completeness == "partial" || converted.IsPartial,
                IsZeroRecorded = zero,
                Ratio = ratio,
                TooltipText = $"{label} · {primaryText}\n{converted.TooltipText}",
                RichTooltip = BuildRankingRichTooltip(day.DateUnknown ? Loc.T("Usage.0132") : $"{label}", statusTag ?? (day.DateUnknown ? Loc.T("Usage.0133") : null), day, converted, null),
                DayData = day
            });
        }
        return items;
    }

    private static string FormatBarCostLine(CurrencyConversionResult converted)
    {
        if (converted.IsExplicitZero) return converted.DisplayWithCurrencyText;
        if (converted.Amount is null) return "—";
        return converted.IsPartial ? Loc.F("Usage.0134", converted.DisplayWithCurrencyText) : converted.DisplayWithCurrencyText;
    }

    private void BuildHeatmap(UsageDashboardView view)
    {
        var dated = view.ByDay.Where(d => !d.DateUnknown && d.Date is not null).ToDictionary(d => d.Date!.Value, d => d);
        var unknownBucket = view.ByDay.FirstOrDefault(d => d.DateUnknown);

        DateOnly endDate;
        DateOnly startDate;
        if (view.From is { } vf && view.To is { } vt)
        {
            startDate = DateOnly.FromDateTime(vf.LocalDateTime.Date);
            var inclusiveEnd = DateOnly.FromDateTime(vt.AddTicks(-1).LocalDateTime.Date);
            endDate = inclusiveEnd < startDate ? startDate : inclusiveEnd;
        }
        else if (dated.Count > 0)
        {
            endDate = dated.Keys.Max();
            startDate = dated.Keys.Min();
        }
        else
        {
            var today = DateOnly.FromDateTime(DateTime.Now.Date);
            endDate = today;
            startDate = today.AddDays(-27);
        }

        // Align to Monday..Sunday weeks for the full selected/history date range (never truncated at 182 days).
        var startDelta = ((int)startDate.DayOfWeek + 6) % 7;
        var gridStart = startDate.AddDays(-startDelta);
        var endDelta = (7 - (((int)endDate.DayOfWeek + 6) % 7 + 1));
        var gridEnd = endDate.AddDays(endDelta);
        var spansMultipleYears = startDate.Year != endDate.Year;

        long maxMetric = dated.Values
            .Select(d => BarMetric == UsageDashboardBarMetric.TurnCount ? d.TurnCount : (d.TotalTokens.Value ?? 0))
            .Where(v => v > 0)
            .DefaultIfEmpty(0)
            .Max();

        var columns = new List<UsageHeatmapWeekColumn>();
        var chartWeeks = new List<UsageHeatmapWeek>();
        var cursor = gridStart;
        int? lastLabeledMonth = null;
        int? lastLabeledYear = null;
        var lastLabeledCol = -10;
        while (cursor <= gridEnd)
        {
            var days = new List<UsageHeatmapCell>(7);
            var tiles = new List<UsageHeatmapTile>(7);
            var monthLabel = string.Empty;
            var weekStartLabel = cursor.ToString("MM-dd", CultureInfo.InvariantCulture);
            for (var i = 0; i < 7; i++)
            {
                var date = cursor.AddDays(i);
                var inRange = date >= startDate && date <= endDate;
                if (i == 0 && (columns.Count == 0 || ((lastLabeledMonth != date.Month || lastLabeledYear != date.Year) && columns.Count - lastLabeledCol >= 3)))
                {
                    monthLabel = spansMultipleYears && (columns.Count == 0 || lastLabeledYear != date.Year)
                        ? date.ToString("yyyy-MM", CultureInfo.InvariantCulture)
                        : date.ToString("MM-dd", CultureInfo.InvariantCulture);
                    lastLabeledMonth = date.Month;
                    lastLabeledYear = date.Year;
                    lastLabeledCol = columns.Count;
                }

                dated.TryGetValue(date, out var dayView);
                var cell = CreateHeatmapCell($"day:{date:yyyy-MM-dd}", date, false, inRange, dayView, maxMetric);
                days.Add(cell);
                var dayLabel = date.Day == 1
                    ? $"{date.Month}/1"
                    : date.Day.ToString(CultureInfo.InvariantCulture);
                tiles.Add(new UsageHeatmapTile(
                    cell.Key,
                    cell.Date,
                    cell.InRange,
                    cell.HasData,
                    cell.Level,
                    cell.IsPartial,
                    cell.Key == selectedDrilldownKey,
                    dayLabel,
                    cell.TooltipText,
                    cell.RichTooltip));
            }
            columns.Add(new UsageHeatmapWeekColumn(monthLabel, days));
            chartWeeks.Add(new UsageHeatmapWeek(weekStartLabel, monthLabel, tiles));
            cursor = cursor.AddDays(7);
        }

        HeatmapWeeks = columns;
        HeatmapChartWeeks = chartWeeks;
        DateUnknownCell = unknownBucket is not null
            ? CreateHeatmapCell("day:unknown", null, true, true, unknownBucket, maxMetric)
            : null;
    }

    private UsageHeatmapCell CreateHeatmapCell(string key, DateOnly? date, bool dateUnknown, bool inRange, UsageDashboardDayView? day, long maxMetric)
    {
        if (day is null)
        {
            var emptyTitle = date is not null ? $"{date:yyyy-MM-dd}" : Loc.T("Usage.0132");
            var emptyRich = new ChartTooltipModel(
                emptyTitle,
                inRange ? Loc.T("Usage.0135") : Loc.T("Usage.0136"),
                [
                    new ChartTooltipEntry(Loc.T("Usage.0137"), Loc.T("Usage.0138"), ChartSwatchRole.HeatmapEmpty, IsMuted: true),
                    new ChartTooltipEntry(Loc.T("Usage.0056"), Loc.T("Usage.0135"), ChartSwatchRole.Neutral, IsMuted: true)
                ],
                inRange ? Loc.T("Usage.0139") : Loc.T("Usage.0140"));

            return new UsageHeatmapCell
            {
                Key = key,
                Date = date,
                DateUnknown = dateUnknown,
                InRange = inRange,
                HasData = false,
                Level = 0,
                ShortLabel = dateUnknown ? Loc.T("Usage.0132") : date?.ToString("dd", CultureInfo.InvariantCulture) ?? "",
                TooltipText = date is not null ? Loc.F("Usage.0141", date) : Loc.T("Usage.0142"),
                RichTooltip = emptyRich
            };
        }

        var rawVal = BarMetric == UsageDashboardBarMetric.TurnCount ? day.TurnCount : (day.TotalTokens.Value ?? 0);
        var isUnknownTokens = BarMetric == UsageDashboardBarMetric.TotalTokens && day.TotalTokens.Value is null;
        var level = (rawVal <= 0 || maxMetric <= 0)
            ? (day.TurnCount > 0 || day.CostByCurrency.Count > 0 || isUnknownTokens ? 1 : 0)
            : (int)Math.Ceiling(Math.Clamp((double)rawVal / maxMetric, 0.01, 1.0) * 4.0);
        if (rawVal > 0 && level < 1) level = 1;
        if (level > 4) level = 4;

        var zero = IsExplicitZeroUsage(day);
        var tokenSummary = FormatTokenMetric(Loc.T("Usage.0056"), day.TotalTokens, day.TurnCount, day.RunCount, day.Completeness).PrimaryText;
        var convertedCost = ExchangeRateConverter.ConvertCosts(day.CostByCurrency, zero, day.Completeness, SelectedDisplayCurrency, ExchangeRateSnapshot);
        var costSummary = FormatBarCostLine(convertedCost);
        var header = dateUnknown ? Loc.T("Usage.0143") : $"{date:yyyy-MM-dd}";
        var partialHint = day.Completeness == "partial" ? Loc.T("Usage.0144") : string.Empty;

        var levelSwatch = level switch
        {
            1 => ChartSwatchRole.HeatmapLevel1,
            2 => ChartSwatchRole.HeatmapLevel2,
            3 => ChartSwatchRole.HeatmapLevel3,
            4 => ChartSwatchRole.HeatmapLevel4,
            _ => ChartSwatchRole.HeatmapEmpty
        };
        var badge = zero ? Loc.T("Usage.0108") : day.Completeness == "partial" ? Loc.T("Usage.0106") : day.Completeness == "unknown" ? Loc.T("Update.0057") : Loc.F("Usage.0145", level);
        var entries = new List<ChartTooltipEntry>
        {
            new(Loc.T("Usage.0137"), Loc.F("Usage.0146", level), levelSwatch, BarMetric == UsageDashboardBarMetric.TurnCount ? Loc.T("Usage.0147") : Loc.T("Usage.0148"))
        };
        AppendTokenEntries(entries, day.InputTokens.Value, day.OutputTokens.Value, day.TotalTokens.Value,
            IsIncomplete(day.InputTokens), IsIncomplete(day.OutputTokens), IsIncomplete(day.TotalTokens), zero);
        entries.Add(new(Loc.T("Usage.0149"), $"{day.TurnCount:N0} / {day.RunCount:N0}", ChartSwatchRole.AccentStrong, Loc.T("Usage.0150")));
        if (TryGetCacheHits(day) is { } dayCache)
        {
            var cacheDisp = UsageCacheHitPresentation.FormatSummary(dayCache);
            entries.Add(new(Loc.T("Usage.CacheHit.Title"), cacheDisp.PrimaryText, ChartSwatchRole.CacheRead, cacheDisp.ExactRatioText, IsMuted: !cacheDisp.IsKnown));
        }
        entries.Add(new(Loc.F("Usage.0057", SelectedDisplayCurrency), costSummary, ChartSwatchRole.Cost, IsMuted: convertedCost.Amount is null && !zero));

        var footer = BuildCostFooter(day.CostByCurrency, convertedCost)
            ?? (dateUnknown ? Loc.T("Usage.0151") : Loc.T("Usage.0152"));

        return new UsageHeatmapCell
        {
            Key = key,
            Date = date,
            DateUnknown = dateUnknown,
            InRange = inRange,
            HasData = true,
            Level = level,
            IsPartial = day.Completeness == "partial",
            IsUnknown = isUnknownTokens,
            IsCostUnknown = day.CostByCurrency.Count == 0 && !zero,
            ShortLabel = dateUnknown ? Loc.T("Usage.0132") : date!.Value.Day.ToString(CultureInfo.InvariantCulture),
            TooltipText = Loc.F("Usage.0153", header, partialHint, tokenSummary, day.TurnCount, costSummary),
            RichTooltip = new ChartTooltipModel(header, badge, entries, footer, IsWarningBadge: day.Completeness == "partial"),
            DayData = day
        };
    }

    private void SelectBar(UsageBarItem bar)
    {
        SelectedPeriod = null;
        selectedDrilldownKey = bar.Key;
        UpdateSelectionFlags();
        SelectedDetail = bar.FriendData is { } friend
            ? BuildFriendDetail(friend)
            : bar.ModelData is { } model
                ? BuildModelDetail(model)
                : bar.DayData is { } day
                    ? BuildDayDetail(day)
                    : currentView is not null ? BuildSummaryDetail(currentView) : null;
    }

    private sealed record Period(DateOnly? Start, DateOnly? End);
    private Period? selectedPeriod;
    private Period? SelectedPeriod
    {
        get => selectedPeriod;
        set
        {
            if (!SetProperty(ref selectedPeriod, value)) return;
            OnPropertyChanged(nameof(ShowPeriodAction));
            OnPropertyChanged(nameof(PeriodLabel));
        }
    }

    public bool ShowPeriodAction => SelectedPeriod is not null && (IsOverviewTab || IsTrendsTab);
    public string PeriodLabel => SelectedPeriod switch
    {
        { Start: { } start, End: { } end } => Loc.F("Usage.0165", start, end),
        { Start: { } day } => $"{day:yyyy-MM-dd}",
        _ => Loc.T("Usage.0237")
    };

    private void SelectTrendPoint(UsageTrendPoint point) => SelectPeriod(point.Date, point.RangeEndDate);
    private void SelectColumnPoint(UsageColumnPoint point) => SelectPeriod(point.Date, point.RangeEndDate);

    private void SelectPeriod(DateOnly start, DateOnly? end)
    {
        if (end is null)
        {
            SelectDateDrilldown(start);
            return;
        }
        // A weekly point represents the entire clipped interval, even when its first days are empty.
        SelectedPeriod = new(start, end);
        selectedDrilldownKey = $"day:{start:yyyy-MM-dd}";
        SelectedDetail = null;
        UpdateSelectionFlags();
    }

    private void ClearPeriod()
    {
        SelectedPeriod = null;
        selectedDrilldownKey = null;
        SelectedDetail = null;
        UpdateSelectionFlags();
    }

    private async Task ViewPeriodAsync()
    {
        if (SelectedPeriod is not { } period) return;
        SelectedPeriod = null;
        TableScope = UsageTableScope.Days;
        ActiveTab = UsageDashboardViewTab.Details;
        if (period.Start is not { } start) return; // Unknown dates exist only in the all-history list.
        CustomFromText = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        CustomToText = (period.End ?? start).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        TimePreset = UsageDashboardTimePreset.CustomRange;
        IsMoreFiltersOpen = false;
        await RefreshAsync();
    }

    private void SelectDateDrilldown(DateOnly date)
    {
        var cell = HeatmapWeeks.SelectMany(w => w.Days).FirstOrDefault(c => c.Date == date);
        if (cell is not null)
        {
            SelectHeatmapCell(cell);
            return;
        }
        SelectedPeriod = new(date, null);
        var dayData = currentView?.ByDay.FirstOrDefault(d => !d.DateUnknown && d.Date == date);
        selectedDrilldownKey = $"day:{date:yyyy-MM-dd}";
        UpdateSelectionFlags();
        SelectedDetail = dayData is not null
            ? BuildDayDetail(dayData)
            : BuildEmptyDayDetail(date);
    }

    private void SelectHeatmapTile(UsageHeatmapTile tile)
    {
        var cell = HeatmapWeeks.SelectMany(w => w.Days).FirstOrDefault(c => c.Key == tile.Key);
        if (cell is not null && (cell.InRange || cell.DateUnknown || cell.HasData))
            SelectHeatmapCell(cell);
    }

    private void SelectHeatmapCell(UsageHeatmapCell cell)
    {
        SelectedPeriod = new(cell.Date, null);
        selectedDrilldownKey = cell.Key;
        UpdateSelectionFlags();
        SelectedDetail = cell.DayData is { } day
            ? BuildDayDetail(day)
            : BuildEmptyDayDetail(cell.Date);
    }

    private void SelectTableRow(UsageTableRow row)
    {
        SelectedPeriod = null;
        selectedDrilldownKey = row.Key;
        UpdateSelectionFlags();
        SelectedDetail = row.FriendData is { } friend
            ? BuildFriendDetail(friend)
            : row.ModelData is { } model
                ? BuildModelDetail(model)
                : row.DayData is { } day
                    ? BuildDayDetail(day)
                    : currentView is not null ? BuildSummaryDetail(currentView) : null;
    }

    public void ToggleTableSort(UsageTableSortColumn column)
    {
        if (TableSortColumn == column)
        {
            TableSortDescending = !TableSortDescending;
        }
        else
        {
            TableSortColumn = column;
            TableSortDescending = column != UsageTableSortColumn.Name;
        }
        RebuildTableRows();
    }

    private UsageDrilldownDetail BuildEmptyDayDetail(DateOnly? date) => new(
        Loc.T("Usage.0154"),
        date is { } d ? $"{d:yyyy-MM-dd}" : Loc.T("Usage.0155"),
        Loc.F("Usage.0156", TimeWindowBadge),
        new UsageMetricDisplay(Loc.T("Usage.0157"), "0", null, false, false, true, Loc.T("Usage.0158")),
        new UsageMetricDisplay("0", "0", null, false, false, true, "0"),
        new UsageMetricDisplay("0", "0", null, false, false, true, "0"),
        Loc.T("Usage.0159"),
        Loc.T("Usage.0160"),
        Loc.T("Usage.0161"),
        "complete",
        null,
        [],
        Loc.T("Usage.0162"),
        [],
        null,
        null,
        null,
        null,
        null,
        null);

    private void UpdateSelectionFlags()
    {
        foreach (var bar in BarItems) bar.IsSelected = bar.Key == selectedDrilldownKey;
        foreach (var week in HeatmapWeeks)
        foreach (var day in week.Days)
            day.IsSelected = day.Key == selectedDrilldownKey;
        if (DateUnknownCell is not null) DateUnknownCell.IsSelected = DateUnknownCell.Key == selectedDrilldownKey;
        if (HeatmapChartWeeks.Count > 0)
        {
            HeatmapChartWeeks = HeatmapChartWeeks
                .Select(w => w with { Days = w.Days.Select(t => t with { IsSelected = t.Key == selectedDrilldownKey }).ToArray() })
                .ToArray();
        }
        if (TrendPoints.Count > 0)
        {
            TrendPoints = TrendPoints
                .Select(p => p with { IsSelected = IsKeyInBucket(selectedDrilldownKey, p.Date, p.RangeEndDate) })
                .ToArray();
        }
        if (DailyActivityColumns.Count > 0)
        {
            DailyActivityColumns = DailyActivityColumns
                .Select(p => p with { IsSelected = IsKeyInBucket(selectedDrilldownKey, p.Date, p.RangeEndDate) })
                .ToArray();
        }
        if (DailyStackedColumns.Count > 0)
        {
            DailyStackedColumns = DailyStackedColumns
                .Select(p => p with { IsSelected = IsKeyInBucket(selectedDrilldownKey, p.Date, p.RangeEndDate) })
                .ToArray();
        }
        syncingTableSelection = true;
        try
        {
            SelectedTableRow = TableRows.FirstOrDefault(r => r.Key == selectedDrilldownKey);
        }
        finally
        {
            syncingTableSelection = false;
        }
    }

    private static bool IsKeyInBucket(string? key, DateOnly start, DateOnly? end)
    {
        if (key is null || !key.StartsWith("day:", StringComparison.Ordinal) || key == "day:unknown")
            return false;
        if (!DateOnly.TryParseExact(key.AsSpan(4), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return false;
        var last = end ?? start;
        return d >= start && d <= last;
    }

    private sealed record ChartTimeBucket(
        DateOnly Start,
        DateOnly End,
        bool IsAggregated,
        bool HasAnyRecord,
        long? InputTokens,
        long? OutputTokens,
        long? TotalTokens,
        bool HasMissingInput,
        bool HasMissingOutput,
        bool HasMissingTotal,
        bool HasPartial,
        long TurnCount,
        long RunCount,
        UsageDashboardDayView? SingleDay,
        IReadOnlyList<UsageDashboardCostSummary> Costs,
        bool IsExplicitZero);

    private const int MaxDailyChartDays = 120;

    private static (List<ChartTimeBucket> Buckets, DateOnly RangeStart, DateOnly RangeEnd, bool IsAggregatedByWeek, string RangeTooltip)
        BuildTimeBuckets(UsageDashboardView view, Dictionary<DateOnly, UsageDashboardDayView> dated)
    {
        DateOnly startDate;
        DateOnly endDate;
        if (view.From is { } vf && view.To is { } vt)
        {
            startDate = DateOnly.FromDateTime(vf.LocalDateTime.Date);
            var inclusiveEnd = DateOnly.FromDateTime(vt.AddTicks(-1).LocalDateTime.Date);
            endDate = inclusiveEnd < startDate ? startDate : inclusiveEnd;
        }
        else
        {
            endDate = dated.Keys.Max();
            startDate = dated.Keys.Min();
        }

        var totalDays = endDate.DayNumber - startDate.DayNumber + 1;
        var aggregateByWeek = totalDays > MaxDailyChartDays;
        var rangeTooltip = aggregateByWeek
            ? Loc.F("Usage.0163", startDate, endDate, totalDays)
            : Loc.F("Usage.0164", startDate, endDate, totalDays);

        var buckets = new List<ChartTimeBucket>();
        if (!aggregateByWeek)
        {
            for (var d = startDate; d <= endDate; d = d.AddDays(1))
            {
                dated.TryGetValue(d, out var day);
                if (day is null)
                {
                    buckets.Add(new ChartTimeBucket(d, d, false, false, 0, 0, 0, false, false, false, false, 0, 0, null, [], false));
                }
                else
                {
                    buckets.Add(new ChartTimeBucket(
                        d,
                        d,
                        false,
                        true,
                        day.InputTokens.Value,
                        day.OutputTokens.Value,
                        day.TotalTokens.Value,
                        IsIncomplete(day.InputTokens),
                        IsIncomplete(day.OutputTokens),
                        IsIncomplete(day.TotalTokens),
                        day.Completeness == "partial",
                        day.TurnCount,
                        day.RunCount,
                        day,
                        day.CostByCurrency,
                        IsExplicitZeroUsage(day)));
                }
            }
            return (buckets, startDate, endDate, false, rangeTooltip);
        }

        // Long spans (>120d): aggregate across the FULL range by Monday..Sunday weeks without truncating any history.
        var startDelta = ((int)startDate.DayOfWeek + 6) % 7;
        var cursor = startDate.AddDays(-startDelta);
        while (cursor <= endDate)
        {
            var bStart = cursor < startDate ? startDate : cursor;
            var weekEnd = cursor.AddDays(6);
            var bEnd = weekEnd > endDate ? endDate : weekEnd;

            long inSum = 0, outSum = 0, totSum = 0, turns = 0, runs = 0;
            bool hasRecord = false, hasKnownIn = false, hasKnownOut = false, hasKnownTot = false;
            bool missingIn = false, missingOut = false, missingTotal = false, partial = false;
            bool allExplicitZero = true;
            var weekCosts = new List<UsageDashboardCostSummary>();

            for (var d = bStart; d <= bEnd; d = d.AddDays(1))
            {
                if (!dated.TryGetValue(d, out var day)) continue;
                hasRecord = true;
                turns += day.TurnCount;
                runs += day.RunCount;
                if (day.Completeness == "partial") partial = true;
                if (!IsExplicitZeroUsage(day)) allExplicitZero = false;
                if (day.CostByCurrency.Count > 0) weekCosts.AddRange(day.CostByCurrency);

                missingIn |= IsIncomplete(day.InputTokens);
                missingOut |= IsIncomplete(day.OutputTokens);
                missingTotal |= IsIncomplete(day.TotalTokens);
                if (day.InputTokens.Value is { } iv) { inSum += iv; hasKnownIn = true; }

                if (day.OutputTokens.Value is { } ov) { outSum += ov; hasKnownOut = true; }

                if (day.TotalTokens.Value is { } tv) { totSum += tv; hasKnownTot = true; }
            }

            buckets.Add(new ChartTimeBucket(
                bStart,
                bEnd,
                true,
                hasRecord,
                hasRecord ? (hasKnownIn ? inSum : null) : 0,
                hasRecord ? (hasKnownOut ? outSum : null) : 0,
                hasRecord ? (hasKnownTot ? totSum : null) : 0,
                hasRecord && missingIn,
                hasRecord && missingOut,
                hasRecord && missingTotal,
                partial || (hasRecord && (missingIn || missingOut || missingTotal)),
                turns,
                runs,
                null,
                MergeBucketCosts(weekCosts),
                hasRecord && allExplicitZero));

            cursor = cursor.AddDays(7);
        }

        return (buckets, startDate, endDate, true, rangeTooltip);
    }

    private static IReadOnlyList<UsageDashboardCostSummary> MergeBucketCosts(List<UsageDashboardCostSummary> costs)
    {
        if (costs.Count == 0) return [];
        var merged = new List<UsageDashboardCostSummary>();
        foreach (var grp in costs
            .Where(c => !string.IsNullOrWhiteSpace(c.Currency))
            .GroupBy(c => c.Currency.Trim().ToUpperInvariant(), StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var sum = 0m;
            var hasValid = false;
            foreach (var item in grp)
            {
                if (decimal.TryParse(item.Amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
                {
                    sum += parsed;
                    hasValid = true;
                }
            }
            if (!hasValid) continue;
            merged.Add(new UsageDashboardCostSummary
            {
                Currency = grp.Key,
                Amount = sum.ToString("0.############################", CultureInfo.InvariantCulture),
                Quality = grp.Any(c => c.Quality == "estimated") ? "estimated" : "reported",
                Completeness = grp.Any(c => c.Completeness == "partial") ? "partial" : "complete",
                Source = grp.First().Source,
                UpdatedAt = grp.Max(c => c.UpdatedAt)
            });
        }
        return merged;
    }

    private static string FormatSplitSummaryLines(ChartTimeBucket b, string rangeTooltip)
    {
        var header = b.IsAggregated
            ? Loc.F("Usage.0165", b.Start, b.End)
            : $"{b.Start:yyyy-MM-dd}";
        var rangeSuffix = b.IsAggregated ? $"\n{rangeTooltip}" : string.Empty;

        if (!b.HasAnyRecord)
            return Loc.F("Usage.0166", header, rangeSuffix);

        var inText = b.InputTokens is { } iv
            ? MetricText.Readable(iv) + (b.HasMissingInput ? Loc.T("Member.0003") : string.Empty)
            : Loc.T("Update.0057");
        var outText = b.OutputTokens is { } ov
            ? MetricText.Readable(ov) + (b.HasMissingOutput ? Loc.T("Member.0003") : string.Empty)
            : Loc.T("Update.0057");

        var pct = string.Empty;
        if (b.InputTokens is { } fullIn && b.OutputTokens is { } fullOut && !b.HasMissingInput && !b.HasMissingOutput && (double)fullIn + fullOut > 0)
        {
            var sum = (double)fullIn + fullOut;
            pct = $" ({fullIn * 100d / sum:0.0}% / {fullOut * 100d / sum:0.0}%)";
        }

        var totalText = b.TotalTokens is { } tv
            ? FormatTooltipToken(tv, b.HasMissingTotal)
            : (b.SingleDay is not null
                ? FormatTokenMetric(Loc.T("Usage.0056"), b.SingleDay.TotalTokens, b.TurnCount, b.RunCount, b.SingleDay.Completeness).PrimaryText
                : Loc.T("Update.0057"));
        var unsplitNote = b.InputTokens is null && b.OutputTokens is null && b.TotalTokens is > 0
            ? Loc.T("Usage.0167")
            : string.Empty;

        return Loc.F("Usage.0168", header, inText, outText, pct, totalText, unsplitNote, rangeSuffix);
    }

    private void BuildDailyColumns(UsageDashboardView view)
    {
        var dated = view.ByDay.Where(d => !d.DateUnknown && d.Date is not null).ToDictionary(d => d.Date!.Value, d => d);
        if (dated.Count == 0)
        {
            DailyActivityColumns = [];
            DailyStackedColumns = [];
            ChartRangeTooltip = string.Empty;
            IsTrendAggregatedByWeek = false;
            return;
        }

        var (buckets, _, _, aggregated, rangeTooltip) = BuildTimeBuckets(view, dated);
        ChartRangeTooltip = rangeTooltip;
        IsTrendAggregatedByWeek = aggregated;

        var activity = new List<UsageColumnPoint>(buckets.Count);
        var stacked = new List<UsageColumnPoint>(buckets.Count);
        var showRuns = DailyBarMetric == UsageDailyBarMetric.RunCount;

        foreach (var b in buckets)
        {
            var endOpt = b.IsAggregated ? b.End : (DateOnly?)null;
            var selected = IsKeyInBucket(selectedDrilldownKey, b.Start, endOpt);
            var header = b.IsAggregated
                ? Loc.F("Usage.0165", b.Start, b.End)
                : $"{b.Start:yyyy-MM-dd}";
            var rangeSuffix = b.IsAggregated ? $"\n{rangeTooltip}" : string.Empty;

            var actVal = showRuns ? (double)b.RunCount : (double)b.TurnCount;
            var actTip = Loc.F("Usage.0169", header, b.TurnCount, b.RunCount, rangeSuffix);
            var actRich = BuildActivityRichTooltip(b, showRuns, rangeTooltip);
            activity.Add(new UsageColumnPoint(b.Start, actVal, null, b.HasPartial, selected, actTip, endOpt, RichTooltip: actRich));

            // Keep known Input/Output sides strictly honest: never draw unsplit totals as Input and never display missing sides as 0.
            double? stackPrimary = b.HasAnyRecord ? (b.InputTokens is { } iv ? Math.Max(0L, iv) : null) : 0d;
            double? stackSecondary = b.HasAnyRecord ? (b.OutputTokens is { } ov ? Math.Max(0L, ov) : null) : 0d;
            var hasUnattributedTotal = b.HasAnyRecord && stackPrimary is null && stackSecondary is null && b.TotalTokens is > 0;
            var stackTip = FormatSplitSummaryLines(b, rangeTooltip);
            var stackRich = BuildSplitRichTooltip(b, rangeTooltip);

            stacked.Add(new UsageColumnPoint(
                b.Start,
                stackPrimary,
                stackSecondary,
                b.HasPartial,
                selected,
                stackTip,
                endOpt,
                hasUnattributedTotal,
                stackRich));
        }

        DailyActivityColumns = activity;
        DailyStackedColumns = stacked;
    }

    private void RebuildTableRows()
    {
        if (currentView is null)
        {
            TableRows = [];
            return;
        }

        var rows = TableScope switch
        {
            UsageTableScope.Friends => currentView.Friends.Select(BuildFriendTableRow).ToList(),
            UsageTableScope.Models => currentView.ByModel.Select(BuildModelTableRow).ToList(),
            UsageTableScope.Days => currentView.ByDay.Select(BuildDayTableRow).ToList(),
            _ => []
        };

        if (rows.Max(row => row.TotalTokensValue) is long max && max > 0)
        {
            for (var index = 0; index < rows.Count; index++)
                if (rows[index].TotalTokensValue is long tokens && tokens > 0)
                    rows[index] = rows[index] with { TokenFraction = (double)tokens / max };
        }
        TableRows = SortTableRows(rows, TableSortColumn, TableSortDescending);
        syncingTableSelection = true;
        try
        {
            SelectedTableRow = TableRows.FirstOrDefault(r => r.Key == selectedDrilldownKey);
        }
        finally
        {
            syncingTableSelection = false;
        }
    }

    private UsageTableRow BuildFriendTableRow(UsageDashboardFriendView f)
    {
        var total = FormatTokenMetric(Loc.T("Usage.0056"), f.TotalTokens, f.TurnCount, f.RunCount, f.Completeness);
        var input = FormatTokenMetric(Loc.T("Usage.0008"), f.InputTokens, f.TurnCount, f.RunCount, f.Completeness);
        var output = FormatTokenMetric(Loc.T("Usage.0009"), f.OutputTokens, f.TurnCount, f.RunCount, f.Completeness);
        var zero = IsExplicitZeroUsage(f);
        var badge = f.IsClone ? Loc.T("Usage.0129") : f.Archived ? Loc.T("Usage.0130") : null;
        var converted = ExchangeRateConverter.ConvertCosts(f.CostByCurrency, zero, f.Completeness, SelectedDisplayCurrency, ExchangeRateSnapshot);
        var convertedLife = f.LifetimeCostByCurrency.Count > 0
            ? ExchangeRateConverter.ConvertCosts(f.LifetimeCostByCurrency, false, f.Completeness, SelectedDisplayCurrency, ExchangeRateSnapshot)
            : null;
        var nameTip = f.Name + (convertedLife is not null ? Loc.F("Usage.0170", convertedLife.DisplayWithCurrencyText, convertedLife.TooltipText) : string.Empty);
        var (avgTurnMs, avgTurnText, avgTurnTip, avgRunMs, avgRunText, avgRunTip, tpVal, tpText, tpTip) = ExtractPerfColumns(f.Performance);
        var cacheDisplay = ExtractCacheHitColumn(f);
        var (statusKind, statusText, statusTip) = ExtractStatusColumn(f, converted);

        return new UsageTableRow(
            $"friend:{f.AgentId:N}",
            UsageTableScope.Friends,
            f.Name,
            badge,
            nameTip,
            f.TotalTokens.Value,
            FormatTableCount(f.TotalTokens.Value),
            total.TooltipText,
            f.InputTokens.Value,
            FormatTableCount(f.InputTokens.Value),
            input.TooltipText,
            f.OutputTokens.Value,
            FormatTableCount(f.OutputTokens.Value),
            output.TooltipText,
            f.TurnCount,
            MetricText.Readable(f.TurnCount),
            f.RunCount,
            MetricText.Readable(f.RunCount),
            converted.Amount,
            converted.NumberText,
            converted.TooltipText,
            avgTurnMs,
            avgTurnText,
            avgTurnTip,
            avgRunMs,
            avgRunText,
            avgRunTip,
            tpVal,
            tpText,
            tpTip,
            cacheDisplay.HitRate,
            cacheDisplay.PrimaryText,
            cacheDisplay.TooltipText,
            statusKind,
            statusText,
            statusTip,
            null,
            f,
            null,
            null);
    }

    private UsageTableRow BuildModelTableRow(UsageDashboardModelView m)
    {
        var label = ModelLabel(m);
        var total = FormatTokenMetric(Loc.T("Usage.0056"), m.TotalTokens, m.TurnCount, m.RunCount, m.Completeness);
        var input = FormatTokenMetric(Loc.T("Usage.0008"), m.InputTokens, m.TurnCount, m.RunCount, m.Completeness);
        var output = FormatTokenMetric(Loc.T("Usage.0009"), m.OutputTokens, m.TurnCount, m.RunCount, m.Completeness);
        var zero = IsExplicitZeroUsage(m);
        var keyId = m.ModelUnknown ? UsageDashboardQuery.UnknownModelId : $"{m.Provider}:{m.ModelId}";
        var converted = ExchangeRateConverter.ConvertCosts(m.CostByCurrency, zero, m.Completeness, SelectedDisplayCurrency, ExchangeRateSnapshot);
        var (avgTurnMs, avgTurnText, avgTurnTip, avgRunMs, avgRunText, avgRunTip, tpVal, tpText, tpTip) = ExtractPerfColumns(m.Performance);
        var cacheDisplay = ExtractCacheHitColumn(m);
        var (statusKind, statusText, statusTip) = ExtractStatusColumn(m, converted);

        return new UsageTableRow(
            $"model:{keyId}",
            UsageTableScope.Models,
            label,
            m.ModelUnknown ? Loc.T("Update.0057") : null,
            label,
            m.TotalTokens.Value,
            FormatTableCount(m.TotalTokens.Value),
            total.TooltipText,
            m.InputTokens.Value,
            FormatTableCount(m.InputTokens.Value),
            input.TooltipText,
            m.OutputTokens.Value,
            FormatTableCount(m.OutputTokens.Value),
            output.TooltipText,
            m.TurnCount,
            MetricText.Readable(m.TurnCount),
            m.RunCount,
            MetricText.Readable(m.RunCount),
            converted.Amount,
            converted.NumberText,
            converted.TooltipText,
            avgTurnMs,
            avgTurnText,
            avgTurnTip,
            avgRunMs,
            avgRunText,
            avgRunTip,
            tpVal,
            tpText,
            tpTip,
            cacheDisplay.HitRate,
            cacheDisplay.PrimaryText,
            cacheDisplay.TooltipText,
            statusKind,
            statusText,
            statusTip,
            null,
            null,
            m,
            null);
    }

    private UsageTableRow BuildDayTableRow(UsageDashboardDayView d)
    {
        var label = d.DateUnknown ? Loc.T("Usage.0132") : d.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "—";
        var key = d.DateUnknown ? "day:unknown" : $"day:{d.Date:yyyy-MM-dd}";
        var total = FormatTokenMetric(Loc.T("Usage.0056"), d.TotalTokens, d.TurnCount, d.RunCount, d.Completeness);
        var input = FormatTokenMetric(Loc.T("Usage.0008"), d.InputTokens, d.TurnCount, d.RunCount, d.Completeness);
        var output = FormatTokenMetric(Loc.T("Usage.0009"), d.OutputTokens, d.TurnCount, d.RunCount, d.Completeness);
        var zero = IsExplicitZeroUsage(d);
        var converted = ExchangeRateConverter.ConvertCosts(d.CostByCurrency, zero, d.Completeness, SelectedDisplayCurrency, ExchangeRateSnapshot);
        var (avgTurnMs, avgTurnText, avgTurnTip, avgRunMs, avgRunText, avgRunTip, tpVal, tpText, tpTip) = ExtractPerfColumns(d.Performance);
        var cacheDisplay = ExtractCacheHitColumn(d);
        var (statusKind, statusText, statusTip) = ExtractStatusColumn(d, converted);

        return new UsageTableRow(
            key,
            UsageTableScope.Days,
            label,
            d.DateUnknown ? Loc.T("Usage.0133") : null,
            d.DateUnknown ? Loc.T("Usage.0151") : $"{label}",
            d.TotalTokens.Value,
            FormatTableCount(d.TotalTokens.Value),
            total.TooltipText,
            d.InputTokens.Value,
            FormatTableCount(d.InputTokens.Value),
            input.TooltipText,
            d.OutputTokens.Value,
            FormatTableCount(d.OutputTokens.Value),
            output.TooltipText,
            d.TurnCount,
            MetricText.Readable(d.TurnCount),
            d.RunCount,
            MetricText.Readable(d.RunCount),
            converted.Amount,
            converted.NumberText,
            converted.TooltipText,
            avgTurnMs,
            avgTurnText,
            avgTurnTip,
            avgRunMs,
            avgRunText,
            avgRunTip,
            tpVal,
            tpText,
            tpTip,
            cacheDisplay.HitRate,
            cacheDisplay.PrimaryText,
            cacheDisplay.TooltipText,
            statusKind,
            statusText,
            statusTip,
            d.Date,
            null,
            null,
            d);
    }

    private static string FormatTableCount(long? value) => value is { } count ? MetricText.Readable(count) : "—";

    private static (double? AvgTurnMs, string AvgTurnText, string AvgTurnTip,
        double? AvgRunMs, string AvgRunText, string AvgRunTip,
        double? ThroughputVal, string ThroughputText, string ThroughputTip) ExtractPerfColumns(UsageDashboardPerformanceView? perf)
    {
        double? turnMs = perf is { AverageTurnDurationMs: { } t, TurnDurationSampleCount: > 0 } ? t : null;
        var turnText = turnMs is { } tm ? MetricText.ReadableDuration(tm) : "—";
        var turnTip = turnMs is { } tm2
            ? Loc.F("Usage.0171", MetricText.ReadableDuration(tm2), tm2.ToString("R", CultureInfo.InvariantCulture), perf!.TurnDurationSampleCount)
            : Loc.T("Usage.0172");

        double? runMs = perf is { AverageRunDurationMs: { } r, RunDurationSampleCount: > 0 } ? r : null;
        var runText = runMs is { } rm ? MetricText.ReadableDuration(rm) : "—";
        var runTip = runMs is { } rm2
            ? Loc.F("Usage.0173", MetricText.ReadableDuration(rm2), rm2.ToString("R", CultureInfo.InvariantCulture), perf!.RunDurationSampleCount)
            : Loc.T("Usage.0174");

        var tp = perf?.OutputThroughput.FirstOrDefault(x => x.SampleCount > 0);
        double? tpVal = tp?.TokensPerSecond;
        var tpText = tp is null ? "—" : MetricText.ReadableTokenRate(tp.TokensPerSecond);
        var tpTip = tp is null
            ? Loc.T("Usage.0175")
            : Loc.F("Usage.0176", (tp.Scope == "run" ? "Run" : Loc.T("Usage.0100")), tp.TokensPerSecond.ToString("R", CultureInfo.InvariantCulture), tp.TimingBasis, tp.TokenBasis, tp.SampleCount, tp.Quality);

        return (turnMs, turnText, turnTip, runMs, runText, runTip, tpVal, tpText, tpTip);
    }

    private static (UsageStatusKind Kind, string Text, string Tooltip) ExtractStatusColumn(
        UsageDashboardTotals totals, CurrencyConversionResult convertedCost)
    {
        UsageStatusKind kind;
        string shortTag;
        if (IsExplicitZeroUsage(totals))
        {
            kind = UsageStatusKind.Zero;
            shortTag = Loc.T("Usage.0108");
        }
        else if (totals.Completeness == "unknown" || (totals.TotalTokens.Value is null && convertedCost.Amount is null))
        {
            kind = UsageStatusKind.Unknown;
            shortTag = Loc.T("Update.0057");
        }
        else if (totals.Completeness == "partial" || convertedCost.IsPartial || convertedCost.IsMissingRate)
        {
            kind = UsageStatusKind.Partial;
            shortTag = Loc.T("Ui.0097");
        }
        else
        {
            kind = UsageStatusKind.Complete;
            shortTag = Loc.T("Usage.0177");
        }

        var parts = new List<string> { FormatCompleteness(totals.Completeness, totals.MissingDimensions) };
        if (convertedCost.IsMissingRate)
            parts.Add(Loc.F("Usage.0178", string.Join("、", convertedCost.MissingRateCurrencies), convertedCost.TargetCurrency));
        if (totals.TotalTokens.Quality == "estimated")
            parts.Add(Loc.T("Usage.0179"));
        if (FormatSources(totals.Sources) is { Length: > 0 } src) parts.Add(src);
        return (kind, shortTag, string.Join(Environment.NewLine, parts));
    }

    private static IReadOnlyList<UsageTableRow> SortTableRows(
        List<UsageTableRow> rows, UsageTableSortColumn column, bool descending)
    {
        static int CompareNullable<T>(T? a, T? b, bool desc) where T : struct, IComparable<T>
        {
            if (a is null && b is null) return 0;
            if (a is null) return 1;  // Unknown / missing values always stay at the bottom.
            if (b is null) return -1;
            var cmp = a.Value.CompareTo(b.Value);
            return desc ? -cmp : cmp;
        }

        rows.Sort((a, b) =>
        {
            var cmp = column switch
            {
                UsageTableSortColumn.Name => a.DateSortValue is not null || b.DateSortValue is not null
                    ? CompareNullable(a.DateSortValue, b.DateSortValue, descending)
                    : (descending ? -1 : 1) * StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name),
                UsageTableSortColumn.TotalTokens => CompareNullable(a.TotalTokensValue, b.TotalTokensValue, descending),
                UsageTableSortColumn.InputTokens => CompareNullable(a.InputTokensValue, b.InputTokensValue, descending),
                UsageTableSortColumn.OutputTokens => CompareNullable(a.OutputTokensValue, b.OutputTokensValue, descending),
                UsageTableSortColumn.TurnCount => descending ? b.TurnCount.CompareTo(a.TurnCount) : a.TurnCount.CompareTo(b.TurnCount),
                UsageTableSortColumn.RunCount => descending ? b.RunCount.CompareTo(a.RunCount) : a.RunCount.CompareTo(b.RunCount),
                UsageTableSortColumn.Cost => CompareNullable(a.CostValue, b.CostValue, descending),
                UsageTableSortColumn.AvgTurnMs => CompareNullable(a.AvgTurnMs, b.AvgTurnMs, descending),
                UsageTableSortColumn.AvgRunMs => CompareNullable(a.AvgRunMs, b.AvgRunMs, descending),
                UsageTableSortColumn.Throughput => CompareNullable(a.ThroughputValue, b.ThroughputValue, descending),
                UsageTableSortColumn.CacheHitRate => CompareNullable(a.CacheHitRateValue, b.CacheHitRateValue, descending),
                _ => 0
            };
            return cmp != 0 ? cmp : StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name);
        });
        return rows;
    }

    private void BuildTrendSeries(UsageDashboardView view)
    {
        var dated = view.ByDay.Where(d => !d.DateUnknown && d.Date is not null).ToDictionary(d => d.Date!.Value, d => d);
        if (dated.Count == 0)
        {
            TrendPoints = [];
            TokenSparkline = [];
            TurnSparkline = [];
            RunSparkline = [];
            TokenSparklinePoints = [];
            TurnSparklinePoints = [];
            RunSparklinePoints = [];
            ChartRangeTooltip = string.Empty;
            IsTrendAggregatedByWeek = false;
            return;
        }

        var (buckets, _, _, aggregated, rangeTooltip) = BuildTimeBuckets(view, dated);
        ChartRangeTooltip = rangeTooltip;
        IsTrendAggregatedByWeek = aggregated;

        var useTurns = BarMetric == UsageDashboardBarMetric.TurnCount;
        var hasSplitTokens = !useTurns && dated.Values.Any(d => d.InputTokens.Value is not null || d.OutputTokens.Value is not null);
        TrendShowSplitSeries = hasSplitTokens;

        var points = new List<UsageTrendPoint>(buckets.Count);
        var tokSpark = new List<double>(buckets.Count);
        var turnSpark = new List<double>(buckets.Count);
        var runSpark = new List<double>(buckets.Count);
        var tokSparkPts = new List<UsageSparklinePoint>(buckets.Count);
        var turnSparkPts = new List<UsageSparklinePoint>(buckets.Count);
        var runSparkPts = new List<UsageSparklinePoint>(buckets.Count);

        foreach (var b in buckets)
        {
            var endOpt = b.IsAggregated ? b.End : (DateOnly?)null;
            double? primary;
            double? secondary;
            if (useTurns)
            {
                primary = b.TurnCount;
                secondary = null;
            }
            else if (hasSplitTokens)
            {
                // Keep split series strictly honest: never backfill TotalTokens into Input or coerce missing sides to 0.
                primary = b.HasAnyRecord ? (b.InputTokens is { } iv ? Math.Max(0L, iv) : null) : 0d;
                secondary = b.HasAnyRecord ? (b.OutputTokens is { } ov ? Math.Max(0L, ov) : null) : 0d;
            }
            else
            {
                primary = b.HasAnyRecord ? (b.TotalTokens is { } tv ? Math.Max(0L, tv) : null) : 0d;
                secondary = null;
            }

            var splitSummary = FormatSplitSummaryLines(b, rangeTooltip);
            var tip = Loc.F("Usage.0180", splitSummary, b.TurnCount, b.RunCount);
            var rich = useTurns
                ? BuildActivityRichTooltip(b, showRuns: false, rangeTooltip)
                : BuildSplitRichTooltip(b, rangeTooltip);

            points.Add(new UsageTrendPoint(
                b.Start,
                primary,
                secondary,
                b.TurnCount,
                b.RunCount,
                b.HasPartial,
                IsKeyInBucket(selectedDrilldownKey, b.Start, endOpt),
                tip,
                endOpt,
                rich));

            var sparkTitle = b.IsAggregated
                ? $"{b.Start:yyyy-MM-dd} ~ {b.End:yyyy-MM-dd}"
                : $"{b.Start:yyyy-MM-dd}";
            var sparkBadge = b.IsAggregated ? Loc.T("Usage.0181") : null;
            var tokVal = b.TotalTokens ?? double.NaN;
            tokSpark.Add(tokVal);
            turnSpark.Add(b.TurnCount);
            runSpark.Add(b.RunCount);

            var tokText = FormatTooltipToken(b.TotalTokens, b.HasMissingTotal);
            var tokDetail = b.HasAnyRecord && b.TotalTokens is { } tv3 ? tv3.ToString("N0", CultureInfo.InvariantCulture) : null;
            tokSparkPts.Add(new UsageSparklinePoint(
                tokVal,
                new ChartTooltipModel(
                    sparkTitle,
                    sparkBadge,
                    [new ChartTooltipEntry(Loc.T("Usage.0056"), tokText, ChartSwatchRole.Input, tokDetail, IsMuted: b.HasAnyRecord && b.TotalTokens is null, IsEmphasized: true)])));

            turnSparkPts.Add(new UsageSparklinePoint(
                b.TurnCount,
                new ChartTooltipModel(
                    sparkTitle,
                    sparkBadge,
                    [new ChartTooltipEntry(Loc.T("Usage.0182"), b.TurnCount.ToString("N0", CultureInfo.InvariantCulture), ChartSwatchRole.AccentStrong, Loc.T("Usage.0100"), IsEmphasized: true)])));

            runSparkPts.Add(new UsageSparklinePoint(
                b.RunCount,
                new ChartTooltipModel(
                    sparkTitle,
                    sparkBadge,
                    [new ChartTooltipEntry(Loc.T("Usage.0183"), b.RunCount.ToString("N0", CultureInfo.InvariantCulture), ChartSwatchRole.Accent, Loc.T("Usage.0150"), IsEmphasized: true)])));
        }

        TrendPoints = points;
        var hasTokSpark = points.Count >= 2 && tokSpark.Any(v => v > 0);
        var hasTurnSpark = points.Count >= 2 && turnSpark.Any(v => v > 0);
        var hasRunSpark = points.Count >= 2 && runSpark.Any(v => v > 0);
        TokenSparkline = hasTokSpark ? tokSpark : [];
        TurnSparkline = hasTurnSpark ? turnSpark : [];
        RunSparkline = hasRunSpark ? runSpark : [];
        TokenSparklinePoints = hasTokSpark ? tokSparkPts : [];
        TurnSparklinePoints = hasTurnSpark ? turnSparkPts : [];
        RunSparklinePoints = hasRunSpark ? runSparkPts : [];
    }

    private void BuildDonutTooltips(UsageDashboardView v)
    {
        var hasCompleteSplit = SummaryHasSplit && !IsIncomplete(v.InputTokens) && !IsIncomplete(v.OutputTokens);
        var zero = IsExplicitZeroUsage(v);
        var badge = zero ? Loc.T("Usage.0108") : v.Completeness == "partial" ? Loc.T("Usage.0106") : v.Completeness == "complete" ? Loc.T("Usage.0110") : Loc.T("Usage.0109");

        var inText = FormatTooltipToken(v.InputTokens.Value, IsIncomplete(v.InputTokens), zero);
        var inExact = v.InputTokens.Value is { } iv2 ? iv2.ToString("N0", CultureInfo.InvariantCulture) : null;
        var outText = FormatTooltipToken(v.OutputTokens.Value, IsIncomplete(v.OutputTokens), zero);
        var outExact = v.OutputTokens.Value is { } ov2 ? ov2.ToString("N0", CultureInfo.InvariantCulture) : null;
        var totText = FormatTooltipToken(v.TotalTokens.Value, IsIncomplete(v.TotalTokens), zero);
        var totExact = v.TotalTokens.Value is { } tv2 ? tv2.ToString("N0", CultureInfo.InvariantCulture) : null;

        var inPct = hasCompleteSplit ? SummaryInputPercentText : null;
        var outPct = hasCompleteSplit ? SummaryOutputPercentText : null;

        DonutInputTooltip = new ChartTooltipModel(
            Loc.T("Usage.0008"),
            inPct ?? badge,
            [
                new ChartTooltipEntry(Loc.T("Usage.0002"), inText, ChartSwatchRole.Input, inExact, IsMuted: v.InputTokens.Value is null, IsEmphasized: true),
                new ChartTooltipEntry(Loc.T("Usage.0003"), outText, ChartSwatchRole.Output, outPct, IsMuted: v.OutputTokens.Value is null),
                new ChartTooltipEntry(Loc.T("Usage.0006"), totText, ChartSwatchRole.Neutral, totExact, IsMuted: v.TotalTokens.Value is null)
            ],
            SummaryInputTokens.TooltipText);

        DonutOutputTooltip = new ChartTooltipModel(
            Loc.T("Usage.0009"),
            outPct ?? badge,
            [
                new ChartTooltipEntry(Loc.T("Usage.0003"), outText, ChartSwatchRole.Output, outExact, IsMuted: v.OutputTokens.Value is null, IsEmphasized: true),
                new ChartTooltipEntry(Loc.T("Usage.0002"), inText, ChartSwatchRole.Input, inPct, IsMuted: v.InputTokens.Value is null),
                new ChartTooltipEntry(Loc.T("Usage.0006"), totText, ChartSwatchRole.Neutral, totExact, IsMuted: v.TotalTokens.Value is null)
            ],
            SummaryOutputTokens.TooltipText);

        DonutSummaryTooltip = new ChartTooltipModel(
            Loc.T("Usage.0007"),
            badge,
            [
                new ChartTooltipEntry(Loc.T("Usage.0002"), inText, ChartSwatchRole.Input, inPct ?? inExact, IsMuted: v.InputTokens.Value is null),
                new ChartTooltipEntry(Loc.T("Usage.0003"), outText, ChartSwatchRole.Output, outPct ?? outExact, IsMuted: v.OutputTokens.Value is null),
                new ChartTooltipEntry(Loc.T("Usage.0006"), totText, ChartSwatchRole.Neutral, totExact, IsMuted: v.TotalTokens.Value is null, IsEmphasized: true)
            ],
            hasCompleteSplit ? Loc.F("Usage.0184", SummaryInputTokens.ExactText, SummaryOutputTokens.ExactText) : null,
            IsWarningBadge: v.Completeness == "partial");
    }

    private ChartTooltipModel BuildSplitRichTooltip(ChartTimeBucket b, string rangeTooltip)
    {
        var title = b.IsAggregated
            ? $"{b.Start:yyyy-MM-dd} ~ {b.End:yyyy-MM-dd}"
            : $"{b.Start:yyyy-MM-dd}";
        var unsplit = b.HasAnyRecord && b.InputTokens is null && b.OutputTokens is null && b.TotalTokens is > 0;
        var unknown = b.HasAnyRecord && b.InputTokens is null && b.OutputTokens is null && b.TotalTokens is null;
        var badge = b.IsAggregated
            ? Loc.T("Usage.0185")
            : !b.HasAnyRecord
                ? Loc.T("Usage.0135")
                : b.IsExplicitZero
                    ? Loc.T("Usage.0108")
                    : unsplit
                        ? Loc.T("Usage.0186")
                        : unknown ? Loc.T("Update.0057") : b.HasPartial ? Loc.T("Usage.0106") : Loc.T("Usage.0177");

        var entries = new List<ChartTooltipEntry>();
        var converted = b.HasAnyRecord && (b.Costs.Count > 0 || b.IsExplicitZero)
            ? ExchangeRateConverter.ConvertCosts(b.Costs, b.IsExplicitZero, b.HasPartial ? "partial" : "complete", SelectedDisplayCurrency, ExchangeRateSnapshot)
            : null;
        if (!b.HasAnyRecord)
        {
            entries.Add(new ChartTooltipEntry(Loc.T("Usage.0002"), "0", ChartSwatchRole.Input, IsMuted: true));
            entries.Add(new ChartTooltipEntry(Loc.T("Usage.0003"), "0", ChartSwatchRole.Output, IsMuted: true));
            entries.Add(new ChartTooltipEntry(Loc.T("Usage.0006"), Loc.T("Usage.0135"), ChartSwatchRole.Neutral, IsMuted: true));
        }
        else
        {
            AppendTokenEntries(entries, b.InputTokens, b.OutputTokens, b.TotalTokens,
                b.HasMissingInput, b.HasMissingOutput, b.HasMissingTotal, b.IsExplicitZero);
            entries.Add(new ChartTooltipEntry(Loc.T("Usage.0149"), $"{b.TurnCount:N0} / {b.RunCount:N0}", ChartSwatchRole.AccentStrong, Loc.T("Usage.0150")));
            if (converted is { } conv)
                entries.Add(new ChartTooltipEntry(Loc.F("Usage.0057", SelectedDisplayCurrency), FormatBarCostLine(conv), ChartSwatchRole.Cost, IsMuted: conv.Amount is null && !b.IsExplicitZero));
        }

        var footerParts = new List<string>();
        if (b.IsAggregated) footerParts.Add(rangeTooltip);
        if (unsplit) footerParts.Add(Loc.T("Usage.0187"));
        if (converted is { } cost && BuildCostFooter(b.Costs, cost) is { } cf) footerParts.Add(cf);
        if (footerParts.Count == 0 && b.HasAnyRecord)
            footerParts.Add(Loc.T("Usage.0152"));

        return new ChartTooltipModel(title, badge, entries, footerParts.Count > 0 ? string.Join(Environment.NewLine, footerParts) : null, IsWarningBadge: b.HasPartial || unsplit);
    }

    private ChartTooltipModel BuildActivityRichTooltip(ChartTimeBucket b, bool showRuns, string rangeTooltip)
    {
        var title = b.IsAggregated
            ? $"{b.Start:yyyy-MM-dd} ~ {b.End:yyyy-MM-dd}"
            : $"{b.Start:yyyy-MM-dd}";
        var badge = b.IsAggregated ? Loc.T("Usage.0185") : !b.HasAnyRecord ? Loc.T("Usage.0135") : b.HasPartial ? Loc.T("Usage.0106") : (showRuns ? Loc.T("Usage.0188") : Loc.T("Usage.0100"));

        var entries = new List<ChartTooltipEntry>
        {
            new(Loc.T("Usage.0182"), b.TurnCount.ToString("N0", CultureInfo.InvariantCulture), showRuns ? ChartSwatchRole.Neutral : ChartSwatchRole.AccentStrong,
                Loc.T("Usage.0100"), IsMuted: b.TurnCount == 0 && !b.HasAnyRecord, IsEmphasized: !showRuns),
            new(Loc.T("Usage.0183"), b.RunCount.ToString("N0", CultureInfo.InvariantCulture), showRuns ? ChartSwatchRole.AccentStrong : ChartSwatchRole.Neutral,
                Loc.T("Usage.0150"), IsMuted: b.RunCount == 0 && !b.HasAnyRecord, IsEmphasized: showRuns)
        };
        if (b.HasAnyRecord)
        {
            var totText = FormatTooltipToken(b.TotalTokens, b.HasMissingTotal);
            var totDetail = b.TotalTokens is { } tv2 ? tv2.ToString("N0", CultureInfo.InvariantCulture) : null;
            entries.Add(new(Loc.T("Usage.0056"), totText, ChartSwatchRole.Input, totDetail, IsMuted: b.TotalTokens is null));
        }

        var footer = b.IsAggregated ? rangeTooltip : b.HasAnyRecord ? Loc.T("Usage.0152") : Loc.T("Usage.0189");
        return new ChartTooltipModel(title, badge, entries, footer, IsWarningBadge: b.HasPartial);
    }

    private ChartTooltipModel BuildRankingRichTooltip(
        string title,
        string? badge,
        UsageDashboardTotals totals,
        CurrencyConversionResult converted,
        CurrencyConversionResult? convertedLifetime)
    {
        var zero = IsExplicitZeroUsage(totals);
        var entries = new List<ChartTooltipEntry>();
        AppendTokenEntries(entries, totals.InputTokens.Value, totals.OutputTokens.Value, totals.TotalTokens.Value,
            IsIncomplete(totals.InputTokens), IsIncomplete(totals.OutputTokens), IsIncomplete(totals.TotalTokens), zero);
        entries.Add(new(Loc.T("Usage.0149"), $"{totals.TurnCount:N0} / {totals.RunCount:N0}", ChartSwatchRole.AccentStrong, Loc.T("Usage.0150")));
        if (TryGetCacheHits(totals) is { } totalsCache)
        {
            var cacheDisp = UsageCacheHitPresentation.FormatSummary(totalsCache);
            entries.Add(new(Loc.T("Usage.CacheHit.Title"), cacheDisp.PrimaryText, ChartSwatchRole.CacheRead, cacheDisp.ExactRatioText, IsMuted: !cacheDisp.IsKnown));
        }
        entries.Add(new(Loc.F("Usage.0057", SelectedDisplayCurrency), FormatBarCostLine(converted), ChartSwatchRole.Cost, IsMuted: converted.Amount is null && !zero));
        if (convertedLifetime is not null)
            entries.Add(new(Loc.T("Usage.0190"), convertedLifetime.DisplayWithCurrencyText, ChartSwatchRole.Neutral, Loc.T("Usage.0191"), IsMuted: convertedLifetime.Amount is null));

        var footerParts = new List<string>();
        if (BuildCostFooter(totals.CostByCurrency, converted) is { } cf) footerParts.Add(cf);
        if (totals.TotalTokens.Quality == "estimated") footerParts.Add(Loc.T("Usage.0192"));
        if (totals.MissingDimensions.Count > 0) footerParts.Add(Loc.F("Usage.0193", string.Join("、", totals.MissingDimensions.Select(TranslateDimension))));
        return new ChartTooltipModel(
            title,
            badge,
            entries,
            footerParts.Count > 0 ? string.Join(" · ", footerParts) : null,
            IsWarningBadge: totals.Completeness == "partial" || converted.IsPartial || converted.IsMissingRate);
    }

    private static bool IsIncomplete(UsageMetricSummary metric) =>
        metric.Value is null || metric.Completeness != "complete";

    private static string FormatTooltipToken(long? value, bool incomplete, bool explicitZero = false) =>
        value is { } tokens ? MetricText.Readable(tokens) + (incomplete ? Loc.T("Member.0003") : string.Empty)
            : explicitZero ? "0" : Loc.T("Update.0057");

    private static void AppendTokenEntries(
        List<ChartTooltipEntry> entries,
        long? inputTokens,
        long? outputTokens,
        long? totalTokens,
        bool hasMissingInput,
        bool hasMissingOutput,
        bool hasMissingTotal,
        bool explicitZero)
    {
        string? inPct = null;
        string? outPct = null;
        if (inputTokens is { } fullIn && outputTokens is { } fullOut && !hasMissingInput && !hasMissingOutput && (double)fullIn + fullOut > 0)
        {
            var sum = (double)fullIn + fullOut;
            inPct = (fullIn * 100d / sum).ToString("0.0", CultureInfo.InvariantCulture) + "%";
            outPct = (fullOut * 100d / sum).ToString("0.0", CultureInfo.InvariantCulture) + "%";
        }

        var inText = FormatTooltipToken(inputTokens, hasMissingInput, explicitZero);
        var outText = FormatTooltipToken(outputTokens, hasMissingOutput, explicitZero);
        var totText = FormatTooltipToken(totalTokens, hasMissingTotal, explicitZero);
        var totDetail = totalTokens is { } tv2 && tv2 > 0 ? tv2.ToString("N0", CultureInfo.InvariantCulture) : null;

        entries.Add(new ChartTooltipEntry(Loc.T("Usage.0002"), inText, ChartSwatchRole.Input, inPct, IsMuted: inputTokens is null && !explicitZero));
        entries.Add(new ChartTooltipEntry(Loc.T("Usage.0003"), outText, ChartSwatchRole.Output, outPct, IsMuted: outputTokens is null && !explicitZero));
        entries.Add(new ChartTooltipEntry(Loc.T("Usage.0056"), totText, ChartSwatchRole.Neutral, totDetail, IsMuted: totalTokens is null && !explicitZero, IsEmphasized: true));
    }

    private static string? BuildCostFooter(IReadOnlyList<UsageDashboardCostSummary> rawCosts, CurrencyConversionResult converted)
    {
        if (rawCosts.Count == 0) return null;
        var originals = string.Join(" + ", rawCosts.OrderBy(c => c.Currency, StringComparer.Ordinal)
            .Select(c => ReceiverCostText.CostValue(c.Currency, c.Amount)));
        if (converted.UsedExchangeRate && converted.Snapshot is { } snap)
            return Loc.F("Usage.0194", originals, snap.Source, snap.RateDate);
        if (converted.IsMissingRate && converted.MissingRateCurrencies.Count > 0)
            return Loc.F("Usage.0195", originals, string.Join("/", converted.MissingRateCurrencies), converted.TargetCurrency);
        return Loc.F("Usage.0196", originals);
    }

    private IReadOnlyList<UsageFlatIndicatorRow> BuildFlatIndicators(UsageDashboardView v)
    {
        var rows = new List<UsageFlatIndicatorRow>();

        var splitValue = v.InputTokens.Value is not null && v.OutputTokens.Value is not null
            ? Loc.F("Usage.0197", SummaryInputTokens.PrimaryText, SummaryInputPercentText, SummaryOutputTokens.PrimaryText, SummaryOutputPercentText)
            : Loc.F("Usage.0091", SummaryInputTokens.PrimaryText, SummaryOutputTokens.PrimaryText);
        var splitBadge = v.InputTokens.Value is null || v.OutputTokens.Value is null
            ? Loc.T("Usage.0198")
            : IsExplicitZeroUsage(v) ? Loc.T("Usage.0108") : null;
        rows.Add(new UsageFlatIndicatorRow(
            Loc.T("Usage.0199"),
            splitValue,
            splitBadge,
            Loc.F("Usage.0200", SummaryInputTokens.ExactText, SummaryOutputTokens.ExactText),
            $"{SummaryInputTokens.TooltipText}\n{SummaryOutputTokens.TooltipText}"));

        var lifetimeVal = SummaryLifetimeCosts.Count > 0
            ? string.Join(" · ", SummaryLifetimeCosts.Select(c => c.DisplayText))
            : Loc.T("Usage.0201");
        rows.Add(new UsageFlatIndicatorRow(
            Loc.T("Usage.0202"),
            lifetimeVal,
            Loc.T("Usage.0191"),
            SummaryLifetimeFallbackText,
            Loc.T("Usage.0115")));

        if (TryGetCacheHits(v) is { } summaryCacheSnapshot)
        {
            var cacheDisp = UsageCacheHitPresentation.FormatSummary(summaryCacheSnapshot);
            rows.Add(new UsageFlatIndicatorRow(
                Loc.T("Usage.CacheHit.IndicatorTitle"),
                cacheDisp.PrimaryText,
                cacheDisp.StateBadge,
                cacheDisp.SubtitleText,
                cacheDisp.TooltipText));
        }

        if (v.Performance is { } perf)
        {
            var hasAnySample = false;
            if (perf.AverageTurnDurationMs is { } turnMs && perf.TurnDurationSampleCount > 0)
            {
                hasAnySample = true;
                rows.Add(new UsageFlatIndicatorRow(
                    Loc.T("Usage.0203"),
                    FormatDurationMs(turnMs),
                    Loc.F("Usage.0204", perf.TurnDurationSampleCount),
                    Loc.T("Usage.0205"),
                    null));
            }
            if (perf.AverageRunDurationMs is { } runMs && perf.RunDurationSampleCount > 0)
            {
                hasAnySample = true;
                rows.Add(new UsageFlatIndicatorRow(
                    Loc.T("Usage.0206"),
                    FormatDurationMs(runMs),
                    Loc.F("Usage.0204", perf.RunDurationSampleCount),
                    Loc.T("Usage.0207"),
                    null));
            }
            foreach (var tp in perf.OutputThroughput)
            {
                if (tp.SampleCount <= 0) continue;
                hasAnySample = true;
                var scope = tp.Scope == "run" ? "Run" : Loc.T("Usage.0100");
                var rate = tp.TokensPerSecond == 0 ? "0 tok/s" : $"{tp.TokensPerSecond.ToString("0.#", CultureInfo.InvariantCulture)} tok/s";
                rows.Add(new UsageFlatIndicatorRow(
                    Loc.F("Usage.0208", scope),
                    rate,
                    Loc.F("Usage.0209", tp.SampleCount, tp.Quality),
                    $"{tp.TimingBasis} / {tp.TokenBasis}",
                    null));
            }
            if (!hasAnySample)
            {
                rows.Add(new UsageFlatIndicatorRow(
                    Loc.T("Usage.0210"),
                    Loc.T("Usage.0211"),
                    Loc.T("Usage.0212"),
                    Loc.T("Usage.0213"),
                    null));
            }
        }

        rows.Add(new UsageFlatIndicatorRow(
            Loc.T("Usage.0214"),
            SummaryCompletenessText,
            string.IsNullOrWhiteSpace(SummaryCompletenessTag) ? null : SummaryCompletenessTag,
            FormatSources(v.Sources),
            BasisSummaryText));

        return rows;
    }

    private UsageDrilldownDetail BuildSummaryDetail(UsageDashboardView v)
    {
        var costs = BuildCurrencyChips(v.CostByCurrency);
        var life = BuildCurrencyChips(v.LifetimeCostByCurrency);
        return new UsageDrilldownDetail(
            Loc.T("Usage.0215"),
            IsSingleFriendSelected ? SelectedFriend.DisplayName : Loc.T("Usage.0216"),
            Loc.F("Usage.0217", TimeWindowBadge, v.Friends.Count, v.ByModel.Count),
            SummaryTotalTokens,
            SummaryInputTokens,
            SummaryOutputTokens,
            Loc.F("Usage.0128", v.TurnCount),
            Loc.F("Usage.0218", v.RunCount),
            FormatCompleteness(v.Completeness, []),
            v.Completeness,
            FormatMissingDimensions(v.MissingDimensions),
            costs,
            costs.Count == 0 ? SummaryCostFallbackText : null,
            life,
            life.Count > 0 ? Loc.T("Usage.0219") : Loc.T("Usage.0220"),
            FormatSources(v.Sources),
            FormatPerformanceNullable(v.Performance),
            null, null, null,
            CacheHits: TryGetCacheHits(v) is { } cs ? UsageCacheHitPresentation.FormatSummary(cs) : null);
    }

    private UsageDrilldownDetail BuildFriendDetail(UsageDashboardFriendView f)
    {
        var costs = BuildCurrencyChips(f.CostByCurrency);
        var life = BuildCurrencyChips(f.LifetimeCostByCurrency);
        var zero = IsExplicitZeroUsage(f);
        var quickLabel = SelectedFriend.AgentId == f.AgentId ? Loc.T("Usage.0221") : Loc.T("Usage.0222");
        var targetAgent = SelectedFriend.AgentId == f.AgentId ? (Guid?)null : f.AgentId;
        var extra = f.IsClone ? Loc.T("Usage.0223") : string.Empty;
        var modelInfo = f.ByModel.Count > 0 ? Loc.F("Usage.0224", f.ByModel.Count) : Loc.T("Usage.0225");
        return new UsageDrilldownDetail(
            Loc.T("Usage.0062"),
            f.Name,
            $"{extra}{modelInfo} · {TimeWindowBadge}",
            FormatTokenMetric(Loc.T("Usage.0056"), f.TotalTokens, f.TurnCount, f.RunCount, f.Completeness),
            FormatTokenMetric(Loc.T("Usage.0008"), f.InputTokens, f.TurnCount, f.RunCount, f.Completeness),
            FormatTokenMetric(Loc.T("Usage.0009"), f.OutputTokens, f.TurnCount, f.RunCount, f.Completeness),
            Loc.F("Usage.0128", f.TurnCount),
            Loc.F("Usage.0218", f.RunCount),
            FormatCompleteness(f.Completeness, []),
            f.Completeness,
            FormatMissingDimensions(f.MissingDimensions),
            costs,
            costs.Count == 0 ? (zero ? Loc.T("Usage.0226") : Loc.T("Usage.0227")) : null,
            life,
            life.Count > 0 ? Loc.T("Usage.0228") : Loc.T("Usage.0229"),
            FormatSources(f.Sources),
            FormatPerformanceNullable(f.Performance),
            quickLabel,
            targetAgent,
            null,
            IsFriendScope: true,
            CacheHits: TryGetCacheHits(f) is { } cs ? UsageCacheHitPresentation.FormatSummary(cs) : null);
    }

    private UsageDrilldownDetail BuildModelDetail(UsageDashboardModelView m)
    {
        var label = ModelLabel(m);
        var costs = BuildCurrencyChips(m.CostByCurrency);
        var zero = IsExplicitZeroUsage(m);
        var targetModelId = m.ModelUnknown ? UsageDashboardQuery.UnknownModelId : m.ModelId;
        var targetProvider = m.ModelUnknown ? null : m.Provider;
        var isAlreadyFiltered = string.Equals(activeModelId, targetModelId, StringComparison.Ordinal)
            && string.Equals(activeModelProvider, targetProvider, StringComparison.Ordinal);

        return new UsageDrilldownDetail(
            Loc.T("Usage.0063"),
            label,
            m.ModelUnknown ? Loc.T("Usage.0230") : Loc.F("Usage.0232", m.Provider ?? Loc.T("Usage.0231"), TimeWindowBadge),
            FormatTokenMetric(Loc.T("Usage.0056"), m.TotalTokens, m.TurnCount, m.RunCount, m.Completeness),
            FormatTokenMetric(Loc.T("Usage.0008"), m.InputTokens, m.TurnCount, m.RunCount, m.Completeness),
            FormatTokenMetric(Loc.T("Usage.0009"), m.OutputTokens, m.TurnCount, m.RunCount, m.Completeness),
            Loc.F("Usage.0128", m.TurnCount),
            Loc.F("Usage.0218", m.RunCount),
            FormatCompleteness(m.Completeness, []),
            m.Completeness,
            FormatMissingDimensions(m.MissingDimensions),
            costs,
            costs.Count == 0 ? (zero ? Loc.T("Usage.0233") : Loc.T("Usage.0234")) : null,
            [],
            null,
            FormatSources(m.Sources),
            FormatPerformanceNullable(m.Performance),
            targetModelId is null ? null : (isAlreadyFiltered ? Loc.T("Usage.0235") : Loc.T("Usage.0236")),
            null,
            isAlreadyFiltered ? (null, null) : (targetProvider, targetModelId),
            CacheHits: TryGetCacheHits(m) is { } cs ? UsageCacheHitPresentation.FormatSummary(cs) : null);
    }

    private UsageDrilldownDetail BuildDayDetail(UsageDashboardDayView d)
    {
        var costs = BuildCurrencyChips(d.CostByCurrency);
        var zero = IsExplicitZeroUsage(d);
        var title = d.DateUnknown ? Loc.T("Usage.0237") : $"{d.Date:yyyy-MM-dd}";
        var sub = d.DateUnknown
            ? Loc.T("Usage.0238")
            : Loc.T("Usage.0239");
        return new UsageDrilldownDetail(
            d.DateUnknown ? Loc.T("Usage.0240") : Loc.T("Usage.0241"),
            title,
            sub,
            FormatTokenMetric(Loc.T("Usage.0056"), d.TotalTokens, d.TurnCount, d.RunCount, d.Completeness),
            FormatTokenMetric(Loc.T("Usage.0008"), d.InputTokens, d.TurnCount, d.RunCount, d.Completeness),
            FormatTokenMetric(Loc.T("Usage.0009"), d.OutputTokens, d.TurnCount, d.RunCount, d.Completeness),
            Loc.F("Usage.0128", d.TurnCount),
            Loc.F("Usage.0218", d.RunCount),
            FormatCompleteness(d.Completeness, []),
            d.Completeness,
            FormatMissingDimensions(d.MissingDimensions),
            costs,
            costs.Count == 0 ? (zero ? Loc.T("Usage.0242") : Loc.T("Usage.0243")) : null,
            [],
            null,
            FormatSources(d.Sources),
            FormatPerformanceNullable(d.Performance),
            null,
            null,
            null,
            CacheHits: TryGetCacheHits(d) is { } cs ? UsageCacheHitPresentation.FormatSummary(cs) : null);
    }

    private async Task ApplyQuickFilterAsync()
    {
        if (SelectedDetail is not { } detail) return;
        if (detail.FilterFriendId is { } friendId)
        {
            SelectedFriend = FriendOptions.FirstOrDefault(o => o.AgentId == friendId) ?? FriendOptions[0];
            return;
        }
        if (detail.IsFriendScope && SelectedFriend.AgentId is not null)
        {
            SelectedFriend = FriendOptions[0];
            return;
        }
        if (detail.FilterModel is { } modelTuple)
        {
            var label = modelTuple.ModelId == UsageDashboardQuery.UnknownModelId
                ? Loc.T("Usage.0124")
                : string.IsNullOrWhiteSpace(modelTuple.Provider) ? modelTuple.ModelId : $"{modelTuple.Provider} / {modelTuple.ModelId}";
            await SetModelFilterAsync(modelTuple.Provider, modelTuple.ModelId, label);
        }
    }

    private static UsageMetricDisplay EmptyUnknown(string label) =>
        new(Loc.T("Usage.0107"), Loc.T("Update.0057"), Loc.T("Usage.0107"), true, false, false, Loc.F("Usage.0244", label));

    private static UsageMetricDisplay FormatTokenMetric(string label, UsageMetricSummary metric, long turnCount, long runCount, string scopeCompleteness)
    {
        var qualityLabel = metric.Quality switch
        {
            "reported" => Loc.T("Usage.0245"),
            "estimated" => Loc.T("Ui.0099"),
            _ => Loc.T("Update.0057")
        };
        var isPartial = metric.Completeness == "partial" || scopeCompleteness == "partial";

        if (metric.Value is not { } value)
        {
            var hint = metric.Quality == "unknown" && turnCount == 0 && runCount == 0
                ? Loc.T("Usage.0246")
                : Loc.T("Usage.0247");
            return new UsageMetricDisplay(Loc.T("Usage.0107"), Loc.T("Update.0057"), Loc.T("Usage.0107"), true, isPartial, false, $"{label}：{hint}");
        }

        if (value == 0)
        {
            if (metric.Completeness == "complete" && !isPartial)
                return new UsageMetricDisplay(Loc.T("Usage.0157"), "0", Loc.T("Usage.0108"), false, false, true, Loc.F("Usage.0248", label, qualityLabel));
            if (isPartial)
                return new UsageMetricDisplay(Loc.T("Usage.0249"), "0", Loc.T("Usage.0106"), false, true, false, Loc.F("Usage.0250", label));
            return new UsageMetricDisplay(Loc.T("Usage.0107"), Loc.T("Update.0057"), Loc.T("Usage.0107"), true, false, false, Loc.F("Usage.0251", label));
        }

        var readable = MetricText.Readable(value);
        var prefix = metric.Quality == "estimated" ? Loc.T("Usage.0252") : string.Empty;
        var primary = prefix + readable;
        var exact = value.ToString("N0", CultureInfo.InvariantCulture);
        var stateTag = isPartial ? Loc.T("Usage.0106") : metric.Quality == "estimated" ? Loc.T("Ui.0099") : null;
        var tooltip = $"{label}：{exact} tokens（{qualityLabel}；{(isPartial ? Loc.T("Usage.0106") : Loc.T("Usage.0253"))}）";
        return new UsageMetricDisplay(primary, exact, stateTag, false, isPartial, false, tooltip);
    }

    private static IReadOnlyList<UsageCurrencyChip> BuildCurrencyChips(IReadOnlyList<UsageDashboardCostSummary> costs)
    {
        if (costs.Count == 0) return [];
        var list = new List<UsageCurrencyChip>(costs.Count);
        foreach (var cost in costs.OrderBy(c => c.Currency, StringComparer.Ordinal))
        {
            var amountText = ReceiverCostText.CostValue(cost.Currency, cost.Amount);
            var qTag = cost.Completeness == "partial" ? Loc.T("Ui.0097") : cost.Quality == "reported" ? Loc.T("Ui.0098") : Loc.T("Ui.0099");
            var updated = cost.UpdatedAt?.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
            var display = $"{amountText}（{qTag}）";
            var tip = Loc.F("Usage.0254", amountText, cost.Quality, cost.Completeness, cost.Source)
                + (updated is not null ? Loc.F("Usage.0255", updated) : string.Empty);
            list.Add(new UsageCurrencyChip(cost.Currency, amountText, display, qTag, cost.Source, updated, tip));
        }
        return list;
    }

    private static bool IsExplicitZeroUsage(UsageDashboardTotals totals) =>
        totals.TotalTokens.Value == 0 && totals.Completeness == "complete" && totals.CostByCurrency.Count == 0;

    private static string FormatCostInline(IReadOnlyList<UsageDashboardCostSummary> costs, bool explicitZero, string completeness)
    {
        if (costs.Count == 0)
            return explicitZero ? Loc.T("Usage.0108") : Loc.T("Usage.0256");
        var formatted = string.Join(" · ", costs.OrderBy(c => c.Currency, StringComparer.Ordinal)
            .Select(c => ReceiverCostText.CostValue(c.Currency, c.Amount)));
        return completeness == "partial" ? Loc.F("Usage.0134", formatted) : formatted;
    }

    private static string FormatLifetimeInline(IReadOnlyList<UsageDashboardCostSummary> costs)
    {
        if (costs.Count == 0) return Loc.T("Update.0057");
        return string.Join(" · ", costs.OrderBy(c => c.Currency, StringComparer.Ordinal)
            .Select(c => ReceiverCostText.CostValue(c.Currency, c.Amount)));
    }

    private static string? BuildStatusTag(
        string completeness,
        UsageMetricSummary tokens,
        IReadOnlyList<UsageDashboardCostSummary> costs,
        UsageDashboardTotals totals,
        CurrencyConversionResult? convertedCost = null)
    {
        if (IsExplicitZeroUsage(totals)) return Loc.T("Usage.0108");
        if (completeness == "partial" || convertedCost is { IsPartial: true } || (convertedCost is { IsMissingRate: true } && tokens.Value is not null))
            return Loc.T("Ui.0097");
        if (tokens.Value is null && (costs.Count == 0 || convertedCost?.Amount is null)) return Loc.T("Update.0057");
        if (tokens.Value is null) return Loc.T("Update.0057");
        if (costs.Count == 0 && totals.MissingDimensions.Contains("cost", StringComparer.Ordinal)) return Loc.T("Update.0057");
        return null;
    }

    private static string ModelLabel(UsageDashboardModelView model) =>
        model.ModelUnknown || string.IsNullOrWhiteSpace(model.ModelId)
            ? Loc.T("Usage.0124")
            : string.IsNullOrWhiteSpace(model.Provider) ? model.ModelId! : $"{model.Provider} / {model.ModelId}";

    private static string FormatCompleteness(string completeness, IReadOnlyList<string> missingDimensions)
    {
        var baseLabel = completeness switch
        {
            "complete" => Loc.T("Usage.0110"),
            "partial" => Loc.T("Usage.0257"),
            _ => Loc.T("Usage.0111")
        };
        return missingDimensions.Count > 0
            ? Loc.F("Usage.0258", baseLabel, string.Join("、", missingDimensions.Select(TranslateDimension)))
            : baseLabel;
    }

    private static string? FormatMissingDimensions(IReadOnlyList<string> missingDimensions) =>
        missingDimensions.Count == 0 ? null : Loc.F("Usage.0259", string.Join("、", missingDimensions.Select(TranslateDimension)));

    private static string TranslateDimension(string dim) => dim switch
    {
        "usage" => Loc.T("Usage.0260"),
        "cost" => Loc.T("Usage.0261"),
        "model" => Loc.T("Usage.0262"),
        "date" => Loc.T("Usage.0263"),
        _ => dim
    };

    private static string? FormatSources(IReadOnlyList<string> sources) =>
        sources.Count == 0 ? null : Loc.F("Usage.0265", string.Join(" · ", sources.Select(s => s switch
        {
            "receiver_usage_ledger" => Loc.T("Usage.0264"),
            "run_telemetry" => Loc.T("Usage.0094"),
            _ => s
        })));

    private static string? FormatPerformanceNullable(UsageDashboardPerformanceView? perf) =>
        perf is null ? null : FormatPerformance(perf);

    private static string FormatPerformance(UsageDashboardPerformanceView perf)
    {
        var parts = new List<string>();
        if (perf.AverageTurnDurationMs is { } turnMs && perf.TurnDurationSampleCount > 0)
            parts.Add(Loc.F("Usage.0266", FormatDurationMs(turnMs), perf.TurnDurationSampleCount));
        if (perf.AverageRunDurationMs is { } runMs && perf.RunDurationSampleCount > 0)
            parts.Add(Loc.F("Usage.0267", FormatDurationMs(runMs), perf.RunDurationSampleCount));
        foreach (var tp in perf.OutputThroughput)
        {
            if (tp.SampleCount <= 0) continue;
            var scope = tp.Scope == "run" ? "Run" : Loc.T("Usage.0100");
            var rate = tp.TokensPerSecond == 0 ? "0 tok/s" : $"{tp.TokensPerSecond.ToString("0.#", CultureInfo.InvariantCulture)} tok/s";
            parts.Add(Loc.F("Usage.0268", scope, tp.TimingBasis, tp.TokenBasis, rate, tp.SampleCount, tp.Quality));
        }
        return parts.Count > 0 ? string.Join(" · ", parts) : Loc.T("Usage.0211");
    }

    private static string FormatDurationMs(double ms) => ms >= 1000.0
        ? $"{(ms / 1000.0).ToString("0.##", CultureInfo.InvariantCulture)} s"
        : $"{Math.Round(ms).ToString("0", CultureInfo.InvariantCulture)} ms";

    private static UsageCacheHitSummary? TryGetCacheHits(UsageDashboardTotals totals) => totals.CacheHits;

    private static UsageCacheHitDisplay ExtractCacheHitColumn(UsageDashboardTotals totals) =>
        TryGetCacheHits(totals) is { } cache
            ? UsageCacheHitPresentation.FormatSummary(cache)
            : UsageCacheHitPresentation.EmptyUnknown();

    private static string DescribeError(Exception exception) => UiError.From(exception).Message;
}
