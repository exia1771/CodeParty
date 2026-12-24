using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

internal static partial class UsageDashboardChecks
{
    public static void Run(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var hub = new UsageHub();

        // 1. Verify GroupRail bottom-left global entry exists and binds OpenUsageDashboardCommand.
        var railCommandRan = false;
        var railHost = new RailDashboardFixture(() => railCommandRan = true);
        var rail = new GroupRail { DataContext = railHost };
        var railWindow = new Window
        {
            Content = rail,
            Width = 100,
            Height = 620,
            ShowActivated = false,
            ShowInTaskbar = false
        };
        railWindow.Show();
        try
        {
            Drain();
            var entry = (Button)rail.FindName("UsageDashboardAction");
            Assert(entry.IsVisible && entry.IsEnabled, "bottom-left GroupRail usage dashboard entry not visible or disabled");
            entry.Command.Execute(null);
            Assert(railCommandRan, "clicking GroupRail UsageDashboardAction did not invoke OpenUsageDashboardCommand");
        }
        finally
        {
            railWindow.Close();
        }

        // 1b. Verify ECB daily XML parsing, exact decimal cross-rate math, isolated temp-dir cache fallback, and cache-hit formatting.
        VerifyEcbXmlAndCache();
        VerifyAdaptiveDetails();
        VerifyCacheHitPresentation();
        UsageDashboardQuotaVmChecks.Run();

        // 2. Launch UsageDashboardWindow against synthetic multi-currency / partial / unknown / zero data with deterministic ECB snapshot.
        var fixedRates = new FixedExchangeRateProvider(new ExchangeRateSnapshot(
            new DateOnly(2026, 11, 20),
            EcbExchangeRateProvider.SourceName,
            new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
            {
                ["EUR"] = 1m,
                ["CNY"] = 7.3388m,
                ["USD"] = 1.0990m
            },
            DateTimeOffset.UtcNow,
            FromCache: false));
        var vm = new UsageDashboardViewModel(hub.Gateway, () => hub.TeamId, fixedRates);
        var window = new UsageDashboardWindow(vm)
        {
            ShowActivated = false,
            ShowInTaskbar = false
        };
        window.Show();

        try
        {
            WaitFor(() => !vm.IsLoading && vm.HasLoadedView && vm.BarItems.Count == 3, "initial usage dashboard load");
            Drain();

            // Default product state hides the request tab without removing its implementation.
            var hiddenRequestsTab = (RadioButton)window.FindName("RequestsTabButton");
            var hiddenRequestsView = (UsageDashboardRequestsView)window.FindName("RequestsViewHost");
            Assert(!vm.IsRequestUsageEnabled && hiddenRequestsTab.Visibility == Visibility.Collapsed
                && !hiddenRequestsView.IsVisible && hub.RequestQueriesCount == 0,
                "Request page must be collapsed by default and must not query the request ledger");
            foreach (var tabName in new[] { "OverviewTabButton", "TrendsTabButton", "DetailsTabButton" })
                Assert(((RadioButton)window.FindName(tabName)).IsVisible, $"Visible usage tab {tabName} was hidden");

            // A stale/historical selection or direct call must not bypass the switch.
            vm.ActiveTab = UsageDashboardViewTab.Trends;
            vm.ActiveTab = UsageDashboardViewTab.Requests;
            Assert(vm.IsOverviewTab && !vm.IsRequestsTab, "Disabled historical Requests selection must fall back to Overview");
            vm.IsRequestsTab = true;
            Pump(vm.RefreshRequestsAsync());
            Pump(vm.RefreshAsync());
            Assert(vm.IsOverviewTab && !vm.HasRequestLoadedView && !vm.IsRequestsLoading
                && hub.RequestQueriesCount == 0 && !hiddenRequestsView.IsVisible,
                "Disabled Requests must not load even via programmatic selection or refresh");
            if (screenshots is not null)
                SaveWindow(window, screenshots, "usage-dashboard-requests-hidden.png");

            // Verify raw original-currency ledger remains intact while unified display currency converts via ECB snapshot.
            Assert(vm.SummaryCosts.Any(c => c.Currency == "CNY" && c.AmountText == "USD 4.82") == false && vm.SummaryCosts.Any(c => c.Currency == "USD" && c.AmountText == "USD 4.82"), "USD subtotal lost");
            Assert(vm.SummaryCosts.Any(c => c.Currency == "CNY" && c.AmountText == "CNY 18.5"), "CNY subtotal lost or rounded incorrectly");
            Assert(vm.SummaryLifetimeCosts.Count == 2, "lifetime multi-currency cost missing");
            Assert(vm.SummaryCompletenessTag == "部分数据", "partial completeness tag missing on summary");
            Assert(vm.HasSummaryPerformance && vm.SummaryPerformanceText.Contains("平均整轮耗时（含工具/审批/等待）：2.45 s", StringComparison.Ordinal)
                && vm.SummaryPerformanceText.Contains("0 tok/s", StringComparison.Ordinal),
                $"performance summary missing expected duration or zero throughput: '{vm.SummaryPerformanceText}'");

            // CNY 18.5 + USD 4.82 -> CNY: 18.5 + (4.82 / 1.0990 * 7.3388) = 50.68655... -> 50.69.
            Assert(vm.SelectedDisplayCurrency == "CNY" && vm.SummaryCostPrimaryText == "CNY 50.69",
                $"expected CNY converted KPI cost 'CNY 50.69', got '{vm.SummaryCostPrimaryText}'");
            Assert(vm.SummaryCostTooltip.Contains("CNY 18.5", StringComparison.Ordinal)
                && vm.SummaryCostTooltip.Contains("USD 4.82", StringComparison.Ordinal)
                && vm.SummaryCostTooltip.Contains("2026-11-20", StringComparison.Ordinal)
                && vm.SummaryCostTooltip.Contains("ECB", StringComparison.Ordinal),
                $"converted KPI cost tooltip missing original currency, ECB date, or source: '{vm.SummaryCostTooltip}'");

            // Distinguish explicit zero vs unknown tokens/cost vs partial data, and valid 0 tok/s vs no-sample performance.
            Assert(vm.BarItems.All(b => b.Title != "小岚 - 2") && vm.FriendOptions.All(o => o.AgentId != hub.CloneId),
                "a branch clone was exposed as a separate friend");
            var zeroBar = vm.BarItems.Single(b => b.Title == "阿澈");
            Assert(zeroBar.PrimaryValueText == "0（零用量）" && zeroBar.CostSummaryText == "CNY 0",
                $"zero usage friend misformatted: token='{zeroBar.PrimaryValueText}', cost='{zeroBar.CostSummaryText}'");
            var unknownBar = vm.BarItems.Single(b => b.Title == "木木");
            Assert(unknownBar.PrimaryValueText == "用量未知" && unknownBar.CostSummaryText == "—",
                $"unknown usage/cost misformatted: token='{unknownBar.PrimaryValueText}', cost='{unknownBar.CostSummaryText}'");
            var friendABar = vm.BarItems.Single(b => b.Title == "小岚");
            Assert(friendABar.CostSummaryText.StartsWith("CNY 50.69", StringComparison.Ordinal),
                $"ranking bar did not share converted CNY cost: '{friendABar.CostSummaryText}'");

            vm.SelectBarCommand.Execute(unknownBar);
            Drain();
            Assert(vm.SelectedDetail?.PerformanceText == "暂无可用耗时与吞吐样本"
                && !vm.SelectedDetail.PerformanceText.Contains("0 tok/s", StringComparison.Ordinal),
                $"zero-sample performance should report missing samples instead of 0 tok/s: '{vm.SelectedDetail?.PerformanceText}'");

            vm.SelectBarCommand.Execute(friendABar);
            Drain();
            Assert(vm.SelectedDetail?.PerformanceText?.Contains("0 tok/s", StringComparison.Ordinal) == true
                && vm.SelectedDetail.PerformanceText.Contains("2 样本", StringComparison.Ordinal),
                $"valid 0 tok/s performance reading not shown in friend drilldown: '{vm.SelectedDetail?.PerformanceText}'");

            // Verify 2-layer top chrome: dedicated pure TitleBar (left title + right aligned Minimize/Maximize/Close, draggable)
            // + dedicated lower ToolbarPanel (3 view tabs + 3 primary filters + actions).
            var filterCard = (FrameworkElement)window.FindName("FilterCard");
            var titleBar = (FrameworkElement)window.FindName("TitleBar");
            var toolbarPanel = (FrameworkElement)window.FindName("ToolbarPanel");
            var topActionStrip = (FrameworkElement)window.FindName("TopActionStrip");
            var minBtn = (Button)window.FindName("MinimizeButton");
            var maxBtn = (Button)window.FindName("MaximizeButton");
            var closeBtn = (Button)window.FindName("CloseButton");
            Assert(titleBar.IsVisible && toolbarPanel.IsVisible && minBtn.IsVisible && maxBtn.IsVisible && closeBtn.IsVisible,
                "dedicated title bar, toolbar panel, and caption buttons (Minimize, Maximize, Close) must all be visible");
            Assert(HarnessHub.Client.Behaviors.WindowDrag.GetIsEnabled(titleBar),
                "dedicated TitleBar must enable WindowDrag (drag + double-click maximize)");
            var filterTopBeforeScroll = filterCard.TransformToAncestor(window).Transform(new Point(0, 0)).Y;
            Assert(filterTopBeforeScroll <= 2.0,
                $"expected top header container flush with window top, but FilterCard Y={filterTopBeforeScroll:0.0}");

            var viewTabBar = (FrameworkElement)window.FindName("ViewTabBar");
            var timeCombo = (ComboBox)window.FindName("TimePresetSelector");
            var friendCombo = (ComboBox)window.FindName("FriendSelector");
            var modelCombo = (ComboBox)window.FindName("ModelSelector");
            var currencyCombo = (ComboBox)window.FindName("CurrencySelector");
            var moreToggle = (System.Windows.Controls.Primitives.ToggleButton)window.FindName("MoreFiltersToggle");
            var moreDrawer = (FrameworkElement)window.FindName("MoreFiltersDrawer");
            var overview = (UsageDashboardOverviewView)window.FindName("OverviewViewHost");
            var heatmapChart = (HarnessHub.Client.Controls.UsageHeatmapChart)overview.FindName("HeatmapChart");
            var trendChart = (HarnessHub.Client.Controls.UsageTrendChart)window.FindName("TrendChart");
            var stackedChart = (HarnessHub.Client.Controls.UsageColumnChart)window.FindName("StackedColumnChart");
            var dailyChart = (HarnessHub.Client.Controls.UsageColumnChart)window.FindName("DailyColumnChart");
            var donutChart = (HarnessHub.Client.Controls.UsageDonutChart)window.FindName("SplitDonutChart");
            var detailsTable = (DataGrid)window.FindName("DetailsTable");
            var costTitleText = (TextBlock)overview.FindName("SummaryCostTitleText");
            var statusLegend = (FrameworkElement)window.FindName("StatusLegend");

            // TitleBar alignment: page title and Minimize/Maximize/Close share one exact vertical centerline inside TitleBar.
            var titleBadge = (FrameworkElement)window.FindName("WindowTitleBadge");
            SecondaryWindowsChecks.AssertCaptionVisuals(titleBar, (ContentControl)titleBadge,
                (FrameworkElement)window.FindName("WindowCaptionButtons"), "用量统计", "BarChart");
            Assert(titleBadge.IsVisible && vm.IsOverviewTab && viewTabBar.IsVisible && timeCombo.IsVisible && friendCombo.IsVisible && modelCombo.IsVisible,
                "default wide overview header missed title badge, view tabs, or 3 primary filters");
            var titleCenter = titleBadge.TranslatePoint(new Point(0, titleBadge.ActualHeight / 2), titleBar).Y;
            foreach (var capBtn in new[] { minBtn, maxBtn, closeBtn })
            {
                var btnCenter = capBtn.TranslatePoint(new Point(0, capBtn.ActualHeight / 2), titleBar).Y;
                Assert(Math.Abs(btnCenter - titleCenter) < 1.5 && capBtn.ActualWidth >= 44 && capBtn.ActualHeight >= 32,
                    $"caption button {capBtn.Name} is not centered or lost hit area in TitleBar (center={btnCenter:0.0} vs title={titleCenter:0.0}, size={capBtn.ActualWidth:0.0}x{capBtn.ActualHeight:0.0})");
            }
            var titleBarBottom = titleBar.TranslatePoint(new Point(0, titleBar.ActualHeight), filterCard).Y;
            var toolbarTop = toolbarPanel.TranslatePoint(new Point(0, 0), filterCard).Y;
            Assert(toolbarTop >= titleBarBottom - 0.5,
                $"toolbar panel overlapped dedicated TitleBar (toolbarTop={toolbarTop:0.0}, titleBarBottom={titleBarBottom:0.0})");

            Assert(window.FindName("DimensionSelector") is null && window.FindName("MetricSelector") is null && window.FindName("TokenSparkline") is null && window.FindName("RunKpiCard") is null,
                "removed redundant top-bar Dimension/Metric dropdowns, KPI sparklines, or legacy RunKpiCard still exist");
            var cacheHitKpi = (FrameworkElement)overview.FindName("CacheHitKpiCard");
            var cacheHitValueText = (TextBlock)overview.FindName("KpiCacheHitValueText");
            Assert(cacheHitKpi.IsVisible && cacheHitValueText.IsVisible && vm.SummaryRunCountText == "24",
                $"Overview CacheHitKpiCard missing or legacy RunCount data was lost (runCount='{vm.SummaryRunCountText}')");
            Assert(vm.SummaryCacheHitPrimaryText == "≈72.2%" && cacheHitValueText.Text == "≈72.2%"
                && vm.SummaryCacheHitBadge == "部分"
                && vm.SummaryCacheHitSubtitle == "240k / 332k · 42/54 样本"
                && vm.SummaryHasCacheHitBar,
                $"Overview CacheHitKpiCard summary mismatch: primary='{vm.SummaryCacheHitPrimaryText}', badge='{vm.SummaryCacheHitBadge}', sub='{vm.SummaryCacheHitSubtitle}'");
            var navCenter = viewTabBar.TranslatePoint(new Point(0, viewTabBar.ActualHeight / 2), toolbarPanel).Y;
            foreach (var item in new FrameworkElement[] { timeCombo, friendCombo, modelCombo, topActionStrip })
            {
                var center = item.TranslatePoint(new Point(0, item.ActualHeight / 2), toolbarPanel).Y;
                Assert(Math.Abs(center - navCenter) < 1.5,
                    $"toolbar element {item.Name} is not aligned with top view switcher (center={center:0.0} vs nav={navCenter:0.0})");
            }
            Assert(!moreDrawer.IsVisible, "low-frequency filter drawer (including currency) should start collapsed by default");
            Assert(costTitleText.Text == "估算费用 (CNY)" && currencyCombo.Items.Count == 3 && Equals(currencyCombo.SelectedItem, "CNY"),
                $"cost KPI title should display active currency '估算费用 (CNY)', got '{costTitleText.Text}'");
            Assert(heatmapChart.IsVisible && heatmapChart.ActualWidth > 600 && heatmapChart.LastGridBounds.Width >= heatmapChart.ActualWidth * 0.78,
                $"overview full-width heatmap did not expand to fill available width (grid={heatmapChart.LastGridBounds.Width:0.0}, chart={heatmapChart.ActualWidth:0.0})");
            Assert(vm.SummaryTotalTokenBadge == "部分" && vm.SummaryCostStateBadge == "部分",
                $"KPI short state badges were not unified to '部分' (token='{vm.SummaryTotalTokenBadge}', cost='{vm.SummaryCostStateBadge}')");
            Assert(!vm.HasActiveFilterSummary, "default unfiltered state should keep ActiveFilterBar collapsed");

            // Ranking & heatmap hover tooltips on Overview + Light/Dark/HighContrast captures.
            var overlay = (HarnessHub.Client.Controls.ChartTooltipOverlay)window.FindName("ChartTooltipOverlay");
            var peakHeatKey = $"day:{hub.HighlightDay:yyyy-MM-dd}";
            var heatPos = heatmapChart.GetTileCenter(peakHeatKey);
            Assert(heatPos is not null, "HeatmapChart did not expose center for peak day tile");
            heatmapChart.UpdateHoverAt(heatPos!.Value);
            Drain();
            Assert(heatmapChart.HoveredKey == peakHeatKey && overlay.IsShowing
                && overlay.ActiveModel!.Entries.Any(e => e.Label == "活跃度" && e.Swatch == HarnessHub.Client.Controls.ChartSwatchRole.HeatmapLevel4)
                && overlay.ActiveModel.Entries.Any(e => e.Label == "总 Token" && e.Value == "252k")
                && overlay.ActiveModel.Entries.Any(e => e.Label == "缓存命中率" && e.Value == "75.0%")
                && overlay.ActiveModel.Entries.Any(e => e.Label == "费用 (CNY)" && e.Swatch == HarnessHub.Client.Controls.ChartSwatchRole.Cost),
                "HeatmapChart hover tooltip missing intensity swatch, token values, cache hit rate, or CNY cost");
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-dashboard-hover-heatmap.png");
            heatmapChart.ClearHover();
            Drain();

            Assert(friendABar.RichTooltip is { } barTip
                && barTip.Title == "小岚"
                && barTip.Entries.Any(e => e.Label == "输入" && e.Swatch == HarnessHub.Client.Controls.ChartSwatchRole.Input
                    && e.Value.EndsWith("（部分）", StringComparison.Ordinal) && e.Detail is null)
                && barTip.Entries.Any(e => e.Label == "缓存命中率" && e.Value == "≈72.2%" && e.Swatch == HarnessHub.Client.Controls.ChartSwatchRole.CacheRead)
                && barTip.Entries.Any(e => e.Label == "费用 (CNY)" && e.Value.StartsWith("CNY 50.69", StringComparison.Ordinal)),
                "Ranking row missed structured RichTooltip with legend swatches, cache hit rate, or converted cost");

            // Capture Overview Light/Dark/HighContrast screenshots.
            CaptureThemes(window, screenshots);

            // Toggle MoreFiltersDrawer -> switch currency CNY -> USD -> EUR -> CNY and verify KPI title, ranking, heatmap tooltip, and table sync.
            moreToggle.IsChecked = true;
            Drain();
            Assert(moreDrawer.IsVisible && currencyCombo.IsVisible, "toggling MoreFiltersToggle did not reveal currency and low-frequency drawer");
            vm.SelectedDisplayCurrency = "USD";
            Drain();
            Assert(costTitleText.Text == "估算费用 (USD)"
                && vm.HasActiveFilterSummary && vm.ActiveFilterSummaryText.Contains("USD", StringComparison.Ordinal)
                && vm.SummaryCostPrimaryText == "USD 7.59"
                && vm.TableRows.Single(r => r.Name == "小岚").CostText == "7.59"
                && vm.BarItems.Single(b => b.Title == "小岚").CostSummaryText.StartsWith("USD 7.59", StringComparison.Ordinal),
                $"switching to USD did not sync KPI title/amount/ranking/table (title='{costTitleText.Text}', kpi='{vm.SummaryCostPrimaryText}')");
            heatmapChart.UpdateHoverAt(heatmapChart.GetTileCenter(peakHeatKey)!.Value);
            Drain();
            Assert(overlay.IsShowing && overlay.ActiveModel!.Entries.Any(e => e.Label == "费用 (USD)" && e.Value.StartsWith("USD ", StringComparison.Ordinal)),
                "HeatmapChart hover tooltip did not refresh converted currency on CNY -> USD switch");
            heatmapChart.ClearHover();

            vm.SelectedDisplayCurrency = "EUR";
            Drain();
            Assert(costTitleText.Text == "估算费用 (EUR)"
                && vm.SummaryCostPrimaryText == "EUR 6.91"
                && vm.TableRows.Single(r => r.Name == "小岚").CostText == "6.91",
                $"switching to EUR did not sync KPI/table (title='{costTitleText.Text}', kpi='{vm.SummaryCostPrimaryText}')");
            vm.SelectedDisplayCurrency = "CNY";
            moreToggle.IsChecked = false;
            Drain();
            Assert(costTitleText.Text == "估算费用 (CNY)" && vm.SummaryCostPrimaryText == "CNY 50.69",
                "switching back to CNY did not restore CNY title and amount");

            // Verify active Model ComboBox switching preserves unfiltered options, sends __unknown__, and does NOT re-trigger duplicate queries when ModelOptions replaces.
            Assert(vm.ModelOptions.Count == 4
                && vm.ModelOptions.Any(m => m.DisplayName == "openai / gpt-5")
                && vm.ModelOptions.Any(m => m.DisplayName == "anthropic / claude-sonnet-4-6")
                && vm.ModelOptions.Any(m => m.IsUnknownModel && m.DisplayName == "模型未知"),
                $"ModelSelector options mismatch: [{string.Join(", ", vm.ModelOptions.Select(m => m.DisplayName))}]");

            var queriesBeforeCombo = hub.QueriesCount;
            var gptIndex = vm.ModelOptions.ToList().FindIndex(m => m.ModelId == "gpt-5");
            modelCombo.SelectedIndex = gptIndex;
            WaitFor(() => !vm.IsLoading && hub.LastQuery?.ModelId == "gpt-5" && hub.LastQuery?.ModelProvider == "openai", "select gpt-5 via ComboBox");
            Drain();
            Assert(hub.QueriesCount == queriesBeforeCombo + 1,
                $"selecting model via actual ComboBox triggered duplicate reload queries (before={queriesBeforeCombo}, after={hub.QueriesCount})");
            Assert(vm.ModelOptions.Count == 4 && modelCombo.Items.Count == 4 && vm.ModelOptions.Any(m => m.ModelId == "claude-sonnet-4-6"),
                "selecting one model via ComboBox pruned other models from the dropdown");
            Assert(vm.HasActiveFilterSummary && vm.ActiveFilterSummaryText.Contains("openai / gpt-5", StringComparison.Ordinal),
                "ActiveFilterSummaryText missed selected model");

            queriesBeforeCombo = hub.QueriesCount;
            var unknownIndex = vm.ModelOptions.ToList().FindIndex(m => m.IsUnknownModel);
            modelCombo.SelectedIndex = unknownIndex;
            WaitFor(() => !vm.IsLoading && hub.LastQuery?.ModelId == UsageDashboardQuery.UnknownModelId && hub.LastQuery?.ModelProvider is null, "select unknown model via ComboBox");
            Drain();
            Assert(hub.QueriesCount == queriesBeforeCombo + 1 && vm.ModelOptions.Count == 4,
                $"selecting unknown model via ComboBox misfired (queries={hub.QueriesCount - queriesBeforeCombo}, options={vm.ModelOptions.Count})");

            // Catalog failure & retry semantics: keep known options, mark incomplete, and retry on next same-scope refresh.
            var unfilteredCatalogAttempts = 0;
            var failCatalogQuery = true;
            hub.CustomQueryHandler = q =>
            {
                if (q.ModelId is null)
                {
                    unfilteredCatalogAttempts++;
                    if (failCatalogQuery)
                        return Task.FromException<UsageDashboardView>(new InvalidOperationException("simulated catalog outage"));
                }
                return null;
            };
            vm.SelectedFriend = vm.FriendOptions.Single(o => o.AgentId == hub.FriendAId);
            WaitFor(() => !vm.IsLoading && unfilteredCatalogAttempts == 1, "scope change triggers catalog fetch that fails");
            Drain();
            Assert(vm.IsModelCatalogIncomplete && vm.ModelOptions.Count == 4 && vm.SelectedModelOption.IsUnknownModel,
                $"failed catalog fetch should keep known options and mark incomplete (incomplete={vm.IsModelCatalogIncomplete}, count={vm.ModelOptions.Count})");

            failCatalogQuery = false;
            vm.RefreshCommand.Execute(null);
            WaitFor(() => !vm.IsLoading && unfilteredCatalogAttempts == 2, "same-scope refresh retries incomplete catalog");
            Drain();
            Assert(!vm.IsModelCatalogIncomplete && vm.ModelOptions.Count == 4,
                "same-scope retry did not clear IsModelCatalogIncomplete after catalog succeeded");

            // Stale catalog failure race: an older catalog query throws AFTER a newer query has already completed -> must not clobber newer view/state!
            var staleCatalogStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var staleCatalogGate = new TaskCompletionSource<UsageDashboardView>(TaskCreationOptions.RunContinuationsAsynchronously);
            hub.CustomQueryHandler = q =>
            {
                if (q.ModelId is null && q.AgentIds is [var id] && id == hub.FriendCId)
                {
                    staleCatalogStarted.TrySetResult();
                    return staleCatalogGate.Task;
                }
                return null;
            };
            // Trigger older request (FriendC + active model filter -> filtered query returns immediately, then awaits unfiltered catalog on FriendC).
            vm.SelectedFriend = vm.FriendOptions.Single(o => o.AgentId == hub.FriendCId);
            WaitFor(() => staleCatalogStarted.Task.IsCompleted, "stale catalog query reached awaiting gate");

            // While older request is suspended on catalog, start a newer request (FriendB + clear model filter) and let it complete.
            hub.CustomQueryHandler = null;
            vm.SelectedFriend = vm.FriendOptions.Single(o => o.AgentId == hub.FriendBId);
            modelCombo.SelectedIndex = 0;
            WaitFor(() => !vm.IsLoading && hub.LastQuery?.ModelId is null && hub.LastQuery?.AgentIds?.Contains(hub.FriendBId) == true, "newer FriendB query completed");
            Drain();
            Assert(vm.TableRows.Count == 1 && vm.TableRows[0].Name == "阿澈" && !vm.IsModelCatalogIncomplete,
                "newer FriendB query did not land cleanly before releasing stale catalog failure");

            // Release the stale catalog query with an exception and drain dispatcher: newer state must stay completely untouched!
            staleCatalogGate.SetException(new InvalidOperationException("stale catalog failure"));
            Drain();
            Thread.Sleep(30);
            Drain();
            Assert(vm.SelectedFriend.AgentId == hub.FriendBId
                && vm.SelectedModelOption.IsAll
                && !vm.IsModelCatalogIncomplete
                && vm.TableRows.Count == 1
                && vm.TableRows[0].Name == "阿澈",
                "stale failed catalog query clobbered already-completed newer query state");

            // Restore All Friends before continuing rest of checks.
            vm.SelectedFriend = vm.FriendOptions[0];
            WaitFor(() => !vm.IsLoading && hub.LastQuery?.AgentIds is null && hub.LastQuery?.ModelId is null, "restore all friends after race check");

            // Overview ranking Friend/Model toggle must stay decoupled from Details TableScope!
            Assert(vm.TableScope == UsageTableScope.Friends, "initial TableScope should be Friends");
            vm.IsByModel = true;
            Drain();
            Assert(vm.TableScope == UsageTableScope.Friends,
                "switching overview ranking to ByModel overwrote independent Details TableScope");
            Assert(vm.BarItems.Any(b => b.Title == "openai / gpt-5") && vm.BarItems.Any(b => b.Title == "模型未知"),
                "by-model breakdown missed expected model or unknown bucket");
            var unknownModelBar = vm.BarItems.Single(b => b.Title == "模型未知");
            vm.SelectBarCommand.Execute(unknownModelBar);
            Drain();
            Assert(vm.SelectedDetail is { Title: "模型未知", ScopeBadge: "按模型" } && vm.HasQuickFilterAction,
                "model bar click did not update detail state or expose quick filter action");
            Assert(vm.SelectedDetail!.CostEmptyNotice?.Contains("价格未知", StringComparison.Ordinal) == true,
                "unknown-price model detail did not label 价格未知");
            vm.IsByFriend = true;
            Drain();

            // ==================== 2b. Trends tab: unified Line/Stacked primary chart + Daily activity + Input/Output Donut ====================
            vm.IsTrendsTab = true;
            Drain();
            Assert(vm.HasTrendPoints && vm.TrendShowSplitSeries && trendChart.IsVisible && !stackedChart.IsVisible,
                "Trends tab should start in Line mode with TrendChart visible and StackedColumnChart collapsed");
            Assert(dailyChart.IsVisible && donutChart.IsVisible,
                "Trends tab missed DailyColumnChart or SplitDonutChart");
            Assert(vm.SummaryHasSplit && !vm.HasCompleteSplitPercent && vm.SummaryInputPercentText == "—" && vm.SummaryOutputPercentText == "—",
                "partial split must keep honest '—' percentages while hiding standalone dash labels in UI");

            if (screenshots is not null)
            {
                SaveWindow(window, screenshots, "usage-dashboard-trends-light.png");
                SetPalette("Dark");
                window.UpdateLayout();
                Drain();
                SaveWindow(window, screenshots, "usage-dashboard-trends-dark.png");
                SetPalette("Light");
                window.UpdateLayout();
                Drain();
            }

            // (a) TrendChart hover + same-point reuse + partial day + missing token gap
            var peakIdx = vm.TrendPoints.ToList().FindIndex(p => p.Date == hub.HighlightDay);
            Assert(peakIdx >= 0, "peak highlight day missing from TrendPoints");
            var trendPos = trendChart.GetPointCanvasPosition(peakIdx);
            Assert(trendPos is not null, "TrendChart did not expose canvas coordinates for peak point");
            trendChart.UpdateHoverAt(trendPos!.Value);
            Drain();
            Assert(trendChart.HoveredIndex == peakIdx
                && overlay.IsShowing
                && overlay.ActiveModel is { } trendTip
                && trendTip.Title.Contains(hub.HighlightDay.ToString("yyyy-MM-dd"), StringComparison.Ordinal)
                && trendTip.Entries.Any(e => e.Label == "输入" && e.Swatch == HarnessHub.Client.Controls.ChartSwatchRole.Input && e.Value == "180k" && e.Detail == "71.4%")
                && trendTip.Entries.Any(e => e.Label == "输出" && e.Swatch == HarnessHub.Client.Controls.ChartSwatchRole.Output && e.Value == "72k" && e.Detail == "28.6%")
                && trendTip.Entries.Any(e => e.Label == "总 Token" && e.Value == "252k")
                && trendTip.Entries.Any(e => e.Label == "费用 (CNY)" && e.Swatch == HarnessHub.Client.Controls.ChartSwatchRole.Cost && e.Value.StartsWith("CNY ", StringComparison.Ordinal)),
                "TrendChart interactive hover tooltip missing expected legend swatches, values, or converted cost");
            Assert(Canvas.GetLeft(overlay) >= 8 && Canvas.GetTop(overlay) >= filterCard.ActualHeight,
                $"TrendChart tooltip overlay positioned out of safe bounds (left={Canvas.GetLeft(overlay):0.0}, top={Canvas.GetTop(overlay):0.0})");
            var tooltipRows = ((StackPanel)overlay.Child).Children.OfType<Grid>().Last();
            var firstLegend = tooltipRows.Children[0];
            trendChart.UpdateHoverAt(trendPos.Value);
            Drain();
            Assert(ReferenceEquals(firstLegend, tooltipRows.Children[0]), "same-point movement rebuilt the tooltip rows");
            trendChart.ClearHover();
            Drain();
            Assert(!overlay.IsShowing, "TrendChart ClearHover did not hide tooltip overlay");

            var partialDay = hub.HighlightDay.AddDays(-5);
            var partialIndex = vm.TrendPoints.ToList().FindIndex(point => point.Date == partialDay);
            trendChart.UpdateHoverAt(trendChart.GetPointCanvasPosition(partialIndex)!.Value);
            Drain();
            Assert(overlay.ActiveModel is { Badge: "部分数据" } partialTip
                && partialTip.Entries.Any(e => e.Label == "输入" && e.Value == "25k" && e.Detail is null)
                && partialTip.Entries.Any(e => e.Label == "输出" && e.Value == "8k（部分）" && e.Detail is null)
                && partialTip.Entries.Any(e => e.Label == "总 Token" && e.Value == "33k（部分）"),
                "asymmetric partial day tooltip reported a complete split or total");
            trendChart.ClearHover();

            var gapIndex = vm.TrendPoints.ToList().FindIndex(point => point.Date == hub.HighlightDay.AddDays(-2));
            trendChart.UpdateHoverAt(trendChart.GetPointCanvasPosition(gapIndex)!.Value);
            Drain();
            Assert(overlay.ActiveModel?.Badge == "未知", "tokenless turn was labeled complete");
            trendChart.ClearHover();

            // (b) Switch primary chart to Stacked mode -> verify StackedColumnChart + honest unsplit / single-side missing days
            vm.IsTrendStackedStyle = true;
            Drain();
            Assert(stackedChart.IsVisible && !trendChart.IsVisible && stackedChart.IsStacked && stackedChart.Points is { Count: >= 7 },
                "switching TrendChartStyle to Stacked did not reveal StackedColumnChart");
            var unsplitDate = hub.HighlightDay.AddDays(-9);
            var stackedUnsplit = vm.DailyStackedColumns.Single(p => p.Date == unsplitDate);
            Assert(stackedUnsplit.PrimaryValue is null && stackedUnsplit.SecondaryValue is null && stackedUnsplit.HasUnattributedTotal,
                "unsplit total day must not be attributed to Input/Output");
            var oneSideDate = hub.HighlightDay.AddDays(-8);
            var stackedOneSide = vm.DailyStackedColumns.Single(p => p.Date == oneSideDate);
            Assert(stackedOneSide.PrimaryValue == 11_000d && stackedOneSide.SecondaryValue is null,
                "single-side missing stacked point coerced missing Output to 0");

            var stackPeakPos = stackedChart.GetSlotCenter(peakIdx);
            Assert(stackPeakPos is not null, "StackedColumnChart did not expose slot center");
            stackedChart.UpdateHoverAt(stackPeakPos!.Value);
            Drain();
            Assert(stackedChart.HoveredIndex == peakIdx && overlay.IsShowing
                && overlay.ActiveModel!.Entries.Any(e => e.Label == "输入" && e.Swatch == HarnessHub.Client.Controls.ChartSwatchRole.Input && e.Value == "180k")
                && overlay.ActiveModel.Entries.Any(e => e.Label == "输出" && e.Swatch == HarnessHub.Client.Controls.ChartSwatchRole.Output && e.Value == "72k"),
                "StackedColumnChart hover tooltip missing Input/Output legend entries");
            var unsplitIdx = vm.DailyStackedColumns.ToList().FindIndex(p => p.Date == unsplitDate);
            stackedChart.UpdateHoverAt(stackedChart.GetSlotCenter(unsplitIdx)!.Value);
            Drain();
            Assert(overlay.IsShowing && overlay.ActiveModel!.Badge == "无拆分"
                && overlay.ActiveModel.Entries.Any(e => e.Label == "输入" && e.Value == "未知" && e.IsMuted)
                && overlay.ActiveModel.Entries.Any(e => e.Label == "总 Token" && e.Value == "40k（部分）"),
                "StackedColumnChart unsplit hover tooltip must keep Input/Output as muted 未知");
            stackedChart.ClearHover();
            vm.IsTrendLineStyle = true;
            Drain();

            // (c) DailyColumnChart Turns <-> Runs toggle & hover
            dailyChart.UpdateHoverAt(dailyChart.GetSlotCenter(peakIdx)!.Value);
            Drain();
            Assert(dailyChart.HoveredIndex == peakIdx && overlay.IsShowing
                && overlay.ActiveModel!.Entries.Any(e => e.Label == "对话回合" && e.Value == "24" && e.IsEmphasized)
                && overlay.ActiveModel.Entries.Any(e => e.Label == "运行次数" && e.Value == "10"),
                "DailyColumnChart hover tooltip missing Turns/Runs legend rows");
            dailyChart.ClearHover();
            vm.IsDailyMetricRuns = true;
            Drain();
            Assert(vm.DailyActivityChartTitle == "每日运行"
                && vm.DailyActivityColumns.First(p => p.Date == hub.HighlightDay).PrimaryValue == 10,
                "daily vertical column chart did not switch to daily RunCount");
            dailyChart.UpdateHoverAt(dailyChart.GetSlotCenter(peakIdx)!.Value);
            Drain();
            Assert(overlay.ActiveModel?.Entries.Any(e => e.Label == "运行次数" && e.IsEmphasized
                && e.Swatch == HarnessHub.Client.Controls.ChartSwatchRole.AccentStrong) == true,
                "active runs tooltip swatch did not match the chart fill");
            dailyChart.ClearHover();
            vm.IsDailyMetricTurns = true;
            Drain();

            // (d) SplitDonutChart hover (Input arc, Output arc, Center summary)
            donutChart.UpdateHoverAt(donutChart.GetPartSamplePoint("input"));
            Drain();
            Assert(donutChart.HoveredPartName == "Input" && overlay.IsShowing
                && overlay.ActiveModel!.Title == "输入 Token" && overlay.ActiveModel.Badge == "部分数据"
                && overlay.ActiveModel.Entries.Any(e => e.Label == "输入" && e.Swatch == HarnessHub.Client.Controls.ChartSwatchRole.Input
                    && e.Detail == "332,200" && e.IsEmphasized),
                "SplitDonutChart Input arc hover did not show exact partial input value");
            donutChart.UpdateHoverAt(donutChart.GetPartSamplePoint("output"));
            Drain();
            Assert(donutChart.HoveredPartName == "Output" && overlay.IsShowing
                && overlay.ActiveModel!.Title == "输出 Token" && overlay.ActiveModel.Badge == "部分数据",
                "SplitDonutChart Output arc hover mismatch");
            donutChart.UpdateHoverAt(donutChart.GetPartSamplePoint("center"));
            Drain();
            Assert(donutChart.HoveredPartName == "Summary" && overlay.IsShowing
                && overlay.ActiveModel!.Title == "输入 / 输出占比" && overlay.ActiveModel.Entries.Count == 3,
                "SplitDonutChart center hover did not show combined split summary tooltip");
            donutChart.ClearHover();
            Drain();

            // Clicking a trend / column point drills down to UTC single-day detail cleanly.
            var peakPoint = vm.TrendPoints.First(p => p.Date == hub.HighlightDay);
            vm.SelectTrendPointCommand.Execute(peakPoint);
            Drain();
            Assert(vm.SelectedDetail is { ScopeBadge: "UTC 单日明细" } && vm.SelectedDetail.Title.StartsWith(hub.HighlightDay.ToString("yyyy-MM-dd"), StringComparison.Ordinal),
                "trend chart click did not drill down to selected UTC day");
            var peakCol = vm.DailyStackedColumns.First(p => p.Date == hub.HighlightDay);
            vm.SelectColumnPointCommand.Execute(peakCol);
            Drain();
            Assert(vm.SelectedDetail is { ScopeBadge: "UTC 单日明细" } && vm.SelectedDetail.Title.StartsWith(hub.HighlightDay.ToString("yyyy-MM-dd"), StringComparison.Ordinal),
                "daily column click did not drill down to selected UTC day");

            // ==================== 2c. Details tab: full-height table, independent 3-way scope, adaptive units & numeric sorting ====================
            vm.IsDetailsTab = true;
            Drain();
            Assert(detailsTable.IsVisible && statusLegend.IsVisible && detailsTable.ActualHeight > 400,
                $"Details tab DataGrid should expand to fill viewport height (got {detailsTable.ActualHeight:0.0})");
            var costCol = detailsTable.Columns.Single(c => string.Equals(c.SortMemberPath, "Cost", StringComparison.Ordinal));
            var cacheCol = detailsTable.Columns.Single(c => string.Equals(c.SortMemberPath, "CacheHitRate", StringComparison.Ordinal));
            Assert(detailsTable.Columns.Count == 11
                && Equals(detailsTable.Columns[1].Header, "总量")
                && Equals(detailsTable.Columns[2].Header, "输入") && Equals(detailsTable.Columns[3].Header, "输出")
                && Equals(detailsTable.Columns[4].Header, "轮数")
                && Equals(detailsTable.Columns[5].Header, "运行")
                && Equals(costCol.Header, "费用 (CNY)")
                && Equals(detailsTable.Columns[7].Header, "整轮")
                && Equals(detailsTable.Columns[8].Header, "吞吐")
                && Equals(cacheCol.Header, "缓存")
                && detailsTable.Columns.All(c => !Equals(c.Header, "任务") && !Equals(c.Header, "回合") && !string.Equals(c.SortMemberPath, "AvgRunMs", StringComparison.Ordinal)),
                $"Details columns mismatch (count={detailsTable.Columns.Count}, col4='{detailsTable.Columns[4].Header}', col5='{detailsTable.Columns[5].Header}', col7='{detailsTable.Columns[7].Header}', col8='{detailsTable.Columns[8].Header}', cache='{cacheCol.Header}', cost='{costCol.Header}')");

            var rowA = vm.TableRows.Single(r => r.Name == "小岚");
            var rowZero = vm.TableRows.Single(r => r.Name == "阿澈");
            var rowUnknown = vm.TableRows.Single(r => r.Name == "木木");
            Assert(rowA.TotalTokensText == "460k" && rowA.InputTokensText == "332k" && rowA.OutputTokensText == "127k"
                && rowA.TurnCount == 50 && rowA.RunCount == 23
                && rowA.CostText == "50.69" && rowA.AvgTurnText == "1.85 s" && rowA.AvgRunText == "6.4 s" && rowA.ThroughputText == "0 tok/s"
                && rowA.CacheHitText == "≈72.2%"
                && rowA.StatusKind == HarnessHub.Client.Controls.UsageStatusKind.Partial,
                $"friend A adaptive cells mismatch: total='{rowA.TotalTokensText}', cost='{rowA.CostText}', cache='{rowA.CacheHitText}'");
            Assert(rowA.TotalTokensTooltip.Contains("459,500 tokens", StringComparison.Ordinal)
                && rowA.TotalTokensTooltip.Contains("估算", StringComparison.Ordinal)
                && rowA.AvgTurnTooltip.Contains("1850 ms", StringComparison.Ordinal)
                && rowA.AvgRunTooltip.Contains("6400 ms", StringComparison.Ordinal),
                "compact values lost exact tooltip or quality information");
            Assert(rowZero.TotalTokensText == "0" && rowZero.InputTokensText == "0" && rowZero.CostText == "0"
                && rowZero.CacheHitText == "—"
                && rowZero.StatusKind == HarnessHub.Client.Controls.UsageStatusKind.Zero,
                "explicit zero row should show '0', '—' cache hit, and Zero icon");
            Assert(rowUnknown.TotalTokensText == "—" && rowUnknown.CostText == "—" && rowUnknown.ThroughputText == "—"
                && rowUnknown.CacheHitText == "—"
                && rowUnknown.StatusKind == HarnessHub.Client.Controls.UsageStatusKind.Unknown,
                "unknown row should show '—' and Unknown icon");

            vm.IsTableModels = true;
            Drain();
            Assert(vm.TableRows.Single(r => r.Name == "openai / gpt-5").CacheHitText == "75.0%"
                && vm.TableRows.Single(r => r.Name == "anthropic / claude-sonnet-4-6").CacheHitText == "0.0%"
                && vm.TableRows.Single(r => r.Name == "模型未知").CacheHitText == "—",
                "Details ByModel cache hit cells mismatch (expected 75.0%, 0.0%, —)");
            vm.ToggleTableSort(UsageTableSortColumn.CacheHitRate);
            Drain();
            Assert(vm.TableRows[0].Name == "openai / gpt-5" && vm.TableRows[1].Name == "anthropic / claude-sonnet-4-6" && vm.TableRows[^1].Name == "模型未知",
                "Details descending CacheHitRate sort order mismatch");
            vm.ToggleTableSort(UsageTableSortColumn.CacheHitRate);
            Drain();
            Assert(vm.TableRows[0].Name == "anthropic / claude-sonnet-4-6" && vm.TableRows[1].Name == "openai / gpt-5" && vm.TableRows[^1].Name == "模型未知",
                "Details ascending CacheHitRate sort order mismatch (must keep unknown at bottom)");
            vm.IsTableFriends = true;
            vm.ToggleTableSort(UsageTableSortColumn.TotalTokens);
            Drain();
            Assert(rowA.CostTooltip.Contains("CNY 18.5", StringComparison.Ordinal)
                && rowA.CostTooltip.Contains("USD 4.82", StringComparison.Ordinal)
                && rowA.CostTooltip.Contains("2026-11-20", StringComparison.Ordinal)
                && rowA.CostTooltip.Contains("ECB", StringComparison.Ordinal),
                "table cost tooltip missing original currencies or ECB metadata");

            Assert(detailsTable.Items.Count == 3 && vm.TableRows[0].Name == "小岚" && vm.TableRows[^1].Name == "木木",
                "detail table initial descending TotalTokens sort order mismatch");
            vm.ToggleTableSort(UsageTableSortColumn.Cost);
            Drain();
            Assert(vm.TableRows[0].Name == "小岚" && vm.TableRows[1].Name == "阿澈", "detail table descending converted Cost sort failed");
            vm.ToggleTableSort(UsageTableSortColumn.Cost);
            Drain();
            Assert(vm.TableRows[0].Name == "阿澈" && vm.TableRows[1].Name == "小岚", "detail table ascending converted Cost sort failed");
            vm.ToggleTableSort(UsageTableSortColumn.TotalTokens);
            Drain();
            Assert(detailsTable.Columns[1].SortDirection == System.ComponentModel.ListSortDirection.Descending,
                "detail table TotalTokens column did not show Descending sort indicator");

            if (screenshots is not null)
            {
                SaveWindow(window, screenshots, "usage-dashboard-details-light.png");
                SetPalette("Dark");
                window.UpdateLayout();
                Drain();
                SaveWindow(window, screenshots, "usage-dashboard-details-dark.png");
                SetPalette("Light");
                window.UpdateLayout();
                Drain();
            }

            // Switching Details scope to Days must not change Overview ranking Dimension!
            vm.IsTableDays = true;
            Drain();
            Assert(vm.IsTableDays && vm.IsByFriend, "switching Details TableScope to Days altered Overview Dimension");
            vm.IsTableFriends = true;
            vm.IsOverviewTab = true;
            Drain();

            // Heatmap metric toggle (Token <-> Turns) on Overview + day drill-down.
            vm.IsMetricTurns = true;
            Drain();
            Assert(vm.IsMetricTurns && !vm.TrendShowSplitSeries && vm.TrendSectionTitle == "回合趋势",
                "switching metric to Turns did not update trend/heatmap mode");
            vm.IsMetricTokens = true;
            Drain();
            var targetDayCell = vm.HeatmapWeeks.SelectMany(w => w.Days).First(c => c.HasData && c.Date == hub.HighlightDay);
            vm.SelectHeatmapCellCommand.Execute(targetDayCell);
            Drain();
            Assert(vm.SelectedDetail is { ScopeBadge: "UTC 单日明细" } detail
                && detail.Title.StartsWith(hub.HighlightDay.ToString("yyyy-MM-dd"), StringComparison.Ordinal),
                "heatmap day click did not drill down into UTC day details");

            // 4. Time presets: Today · UTC, Last7Days, AllHistory (unbounded + DateUnknown bucket), CustomUtc (>366d validation & <=366d query).
            var expectedTodayUtcStart = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
            var timestampInsideToday = expectedTodayUtcStart;
            var timestampJustBeforeToday = expectedTodayUtcStart.AddTicks(-1);
            var timestampTomorrowStart = expectedTodayUtcStart.AddDays(1);
            UsageDashboardQuery? todayBoundaryQuery = null;
            var todayBoundaryCalls = 0;
            hub.CustomQueryHandler = q =>
            {
                todayBoundaryCalls++;
                todayBoundaryQuery = q;
                var turnsInWindow = new[] { timestampJustBeforeToday, timestampInsideToday, timestampTomorrowStart }
                    .Count(ts => (!q.From.HasValue || ts >= q.From.Value) && (!q.To.HasValue || ts < q.To.Value));
                return Task.FromResult(new UsageDashboardView
                {
                    TeamId = hub.TeamId,
                    From = q.From,
                    To = q.To,
                    GeneratedAt = DateTimeOffset.UtcNow,
                    TokenBasis = "receiver_usage_ledger",
                    DateBasis = "utc_day",
                    CostBasis = "receiver_configured_prices",
                    InputTokens = UsageHub.Metric(turnsInWindow > 0 ? 12_000 : 0, "reported", "complete"),
                    OutputTokens = UsageHub.Metric(turnsInWindow > 0 ? 3_400 : 0, "reported", "complete"),
                    TotalTokens = UsageHub.Metric(turnsInWindow > 0 ? 15_400 : 0, "reported", "complete"),
                    Completeness = "complete",
                    TurnCount = turnsInWindow,
                    RunCount = 0,
                    Friends = turnsInWindow == 0 ? [] :
                    [
                        new UsageDashboardFriendView
                        {
                            AgentId = hub.FriendAId,
                            Name = "小岚",
                            InputTokens = UsageHub.Metric(12_000, "reported", "complete"),
                            OutputTokens = UsageHub.Metric(3_400, "reported", "complete"),
                            TotalTokens = UsageHub.Metric(15_400, "reported", "complete"),
                            TurnCount = turnsInWindow,
                            RunCount = 0,
                            Completeness = "complete",
                            CostByCurrency = []
                        }
                    ],
                    ByModel = turnsInWindow == 0 ? [] :
                    [
                        new UsageDashboardModelView
                        {
                            Provider = "openai",
                            ModelId = "gpt-5",
                            InputTokens = UsageHub.Metric(12_000, "reported", "complete"),
                            OutputTokens = UsageHub.Metric(3_400, "reported", "complete"),
                            TotalTokens = UsageHub.Metric(15_400, "reported", "complete"),
                            TurnCount = turnsInWindow,
                            RunCount = 0,
                            Completeness = "complete",
                            CostByCurrency = []
                        }
                    ],
                    ByDay = []
                });
            };
            vm.IsToday = true;
            WaitFor(() => !vm.IsLoading && todayBoundaryCalls > 0, "today UTC boundary reload");
            hub.CustomQueryHandler = null;
            Assert(todayBoundaryQuery is { From: { } todayFrom, To: { } todayTo }
                && todayFrom == expectedTodayUtcStart
                && todayTo == timestampTomorrowStart
                && vm.TimeWindowBadge == "UTC 今天"
                && vm.ActiveFilterSummaryText.Contains("今天", StringComparison.Ordinal)
                && vm.SummaryTurnCountText == "1"
                && vm.SummaryRunCountText == "0"
                && vm.SummaryCacheHitPrimaryText == "—"
                && vm.SummaryCacheHitBadge == "未知"
                && !vm.SummaryHasCacheHitBar,
                $"Today UTC bounds or boundary count mismatch: from={todayBoundaryQuery?.From:O}, to={todayBoundaryQuery?.To:O}, turns='{vm.SummaryTurnCountText}', runs='{vm.SummaryRunCountText}', cache='{vm.SummaryCacheHitPrimaryText}', badge='{vm.TimeWindowBadge}'");

            // Today · UTC empty day + interaction with friend & model filters.
            hub.ForceEmptyResponse = true;
            vm.RefreshCommand.Execute(null);
            WaitFor(() => !vm.IsLoading && vm.IsToday && vm.ShowEmptyState, "today UTC empty state");
            hub.ForceEmptyResponse = false;
            vm.SelectedFriend = vm.FriendOptions.Single(o => o.AgentId == hub.FriendAId);
            WaitFor(() => !vm.IsLoading && hub.LastQuery?.AgentIds?.SequenceEqual([hub.FriendAId]) == true, "today UTC + friend filter");
            Assert(vm.IsToday && hub.LastQuery!.To!.Value - hub.LastQuery.From!.Value == TimeSpan.FromDays(1),
                "filtering friend dropped Today · UTC range");
            var todayModelTarget = vm.ModelOptions.First(o => o.ModelId == "gpt-5");
            vm.SelectedModelOption = todayModelTarget;
            WaitFor(() => !vm.IsLoading && hub.LastQuery?.ModelId == "gpt-5", "today UTC + friend + model filter");
            Assert(vm.IsToday && hub.LastQuery!.AgentIds?.SequenceEqual([hub.FriendAId]) == true
                && hub.LastQuery.To!.Value - hub.LastQuery.From!.Value == TimeSpan.FromDays(1),
                "filtering model dropped Today · UTC or friend filter");
            vm.ResetFiltersCommand.Execute(null);
            WaitFor(() => !vm.IsLoading && hub.LastQuery?.AgentIds is null && hub.LastQuery?.ModelId is null && vm.IsLast30Days, "reset after today UTC filter test");

            vm.IsLast7Days = true;
            WaitFor(() => !vm.IsLoading && hub.LastQuery?.From is not null, "last 7 days reload");
            Assert(hub.LastQuery!.To!.Value - hub.LastQuery.From!.Value == TimeSpan.FromDays(7),
                "last 7 days query did not span exact 7 UTC days");
            Assert(vm.HeatmapChartWeeks.Count <= 2,
                $"Last7Days heatmap should adapt to 1-2 weeks (got {vm.HeatmapChartWeeks.Count})");
            Assert(vm.SummaryLifetimeCosts.Count == 2, "lifetime cost should remain available when filtering time range");

            vm.IsAllHistory = true;
            WaitFor(() => !vm.IsLoading && hub.LastQuery is { From: null, To: null }, "all history reload");
            Assert(vm.DateUnknownCell is not null, "all-history query did not surface DateUnknown heatmap bucket");
            var earlyDay = hub.HighlightDay.AddDays(-240);
            Assert(vm.HeatmapChartWeeks.Count >= 34 && vm.HeatmapChartWeeks[0].Days[0].Date <= earlyDay,
                $"AllHistory heatmap silently truncated history older than 182 days (weeks={vm.HeatmapChartWeeks.Count})");
            Assert(vm.IsTrendAggregatedByWeek && vm.ChartRangeTooltip.Contains(earlyDay.ToString("yyyy-MM-dd"), StringComparison.Ordinal),
                $"AllHistory trend charts did not cover full range: '{vm.ChartRangeTooltip}'");

            vm.SelectHeatmapCellCommand.Execute(vm.DateUnknownCell);
            Drain();
            Assert(vm.SelectedDetail is { ScopeBadge: "未归属日期", Title: "日期未知记录" },
                "clicking DateUnknown bucket did not populate detail state");

            vm.IsTableDays = true;
            Drain();
            Assert(vm.TableRows.Count >= 6 && vm.TableRows.Any(r => r.Name == "日期未知")
                && vm.TableRows.Any(r => r.DateSortValue == earlyDay),
                "Details TableScope=Days missed >182d history or DateUnknown row");
            vm.IsTableFriends = true;

            vm.IsCustomUtc = true;
            vm.CustomFromText = "2026-11-15";
            vm.CustomToText = "2026-11-01";
            vm.ApplyCustomRangeCommand.Execute(null);
            Drain();
            Assert(vm.HasValidationError && vm.ValidationError!.Contains("不能早于", StringComparison.Ordinal),
                "invalid custom UTC range was not caught");

            // > 366 days must be proactively blocked with a clear validation message.
            vm.CustomFromText = "2025-11-01";
            vm.CustomToText = "2026-11-20";
            vm.ApplyCustomRangeCommand.Execute(null);
            Drain();
            Assert(vm.HasValidationError && vm.ValidationError!.Contains("366", StringComparison.Ordinal),
                $"custom UTC range > 366 days was not proactively validated (err='{vm.ValidationError}')");

            // <= 366 days (200 days) succeeds and aggregates cleanly by week.
            vm.CustomFromText = "2026-05-05";
            vm.CustomToText = "2026-11-20";
            var callsBeforeCustom = hub.QueriesCount;
            vm.ApplyCustomRangeCommand.Execute(null);
            WaitFor(() => !vm.IsLoading && hub.QueriesCount > callsBeforeCustom && !vm.HasValidationError, "valid 200-day custom UTC query");
            Assert(vm.HeatmapChartWeeks.Count >= 28 && vm.IsTrendAggregatedByWeek
                && vm.ChartRangeTooltip.Contains("2026-05-05 ~ 2026-11-20", StringComparison.Ordinal),
                $"valid 200-day custom UTC charts did not cover expected range: '{vm.ChartRangeTooltip}'");

            // 5. Friend selector (single friend vs all friends + archived toggle), preserving all options!
            var friendCountAll = vm.FriendOptions.Count;
            vm.SelectedFriend = vm.FriendOptions.Single(o => o.AgentId == hub.FriendAId);
            WaitFor(() => !vm.IsLoading && hub.LastQuery?.AgentIds?.SequenceEqual([hub.FriendAId]) == true, "source friend filter");
            Assert(vm.TableRows.Count == 1 && vm.TableRows[0].TotalTokensText == "460k",
                "filtering by the source friend lost its clone usage");
            var singleOption = vm.FriendOptions.First(o => o.AgentId == hub.FriendBId);
            vm.SelectedFriend = singleOption;
            WaitFor(() => !vm.IsLoading && hub.LastQuery?.AgentIds?.Contains(hub.FriendBId) == true, "single friend filter");
            Assert(vm.FriendOptions.Count == friendCountAll,
                "selecting a single friend pruned other registered friends from the dropdown");

            vm.IncludeArchived = true;
            WaitFor(() => !vm.IsLoading && hub.LastQuery?.IncludeArchived == true, "include archived reload");
            Assert(vm.FriendOptions.Any(o => o.Archived && o.DisplayName.Contains("已归档", StringComparison.Ordinal)),
                "include archived toggle did not expose archived friend in dropdown");
            Assert(vm.FriendOptions.All(o => o.AgentId != hub.CloneId),
                "the archive toggle exposed a branch clone in the friend selector");

            // 6. Empty state when filter matches zero usage rows.
            vm.SelectedFriend = vm.FriendOptions[0];
            hub.ForceEmptyResponse = true;
            vm.RefreshCommand.Execute(null);
            WaitFor(() => !vm.IsLoading && vm.ShowEmptyState, "empty state visibility");
            var emptyCard = (FrameworkElement)window.FindName("EmptyStateCard");
            Drain();
            Assert(emptyCard.IsVisible, "EmptyStateCard was not visible when dashboard returned no data");
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-dashboard-empty.png");

            hub.ForceEmptyResponse = false;
            vm.ResetFiltersCommand.Execute(null);
            WaitFor(() => !vm.IsLoading && !vm.ShowEmptyState && vm.BarItems.Count > 0, "recover from empty state");

            // 7. Narrow responsive layout (460x760):
            //    - Top bar cleanly splits into 2 rows (tabs + actions on row 0, 3 filters on row 1)
            //    - KPI stays 2x2 so all 4 KPIs + Heatmap fit together on the narrow first screen!
            window.Width = 460;
            window.Height = 760;
            vm.IsOverviewTab = true;
            Drain();
            var firstKpi = (FrameworkElement)overview.FindName("FirstKpiCard");
            var costKpi = (FrameworkElement)overview.FindName("CostKpiCard");
            var turnKpi = (FrameworkElement)overview.FindName("TurnKpiCard");
            Assert(Grid.GetRow(firstKpi) == 0 && Grid.GetColumn(firstKpi) == 0
                && Grid.GetRow(costKpi) == 0 && Grid.GetColumn(costKpi) == 1
                && Grid.GetRow(turnKpi) == 1 && Grid.GetColumn(turnKpi) == 0
                && Grid.GetRow(cacheHitKpi) == 1 && Grid.GetColumn(cacheHitKpi) == 1,
                "narrow 460px KPI strip did not stay in compact 2x2 grid");
            Assert(firstKpi.ActualWidth > 170 && firstKpi.ActualWidth < 240,
                $"narrow 2x2 KPI cell width unexpected ({firstKpi.ActualWidth:0.0})");
            var filterWrap = (FrameworkElement)window.FindName("FilterWrapPanel");
            Assert(titleBadge.IsVisible && Grid.GetRow(filterWrap) == 1 && Grid.GetRow(viewTabBar) == 0,
                "narrow 460px layout should keep title visible in dedicated TitleBar while placing view tabs on toolbar row 0 and filters on row 1");
            var narrowTitleCenter = titleBadge.TranslatePoint(new Point(0, titleBadge.ActualHeight / 2), titleBar).Y;
            var narrowCloseCenter = closeBtn.TranslatePoint(new Point(0, closeBtn.ActualHeight / 2), titleBar).Y;
            Assert(Math.Abs(narrowTitleCenter - narrowCloseCenter) < 1.5,
                $"narrow 460px title bar controls misaligned (title={narrowTitleCenter:0.0}, close={narrowCloseCenter:0.0})");
            var narrowTimeY = timeCombo.TranslatePoint(new Point(0, 0), filterWrap).Y;
            var narrowModelY = modelCombo.TranslatePoint(new Point(0, 0), filterWrap).Y;
            Assert(Math.Abs(narrowModelY - narrowTimeY) < 2.0,
                $"narrow 460px filter pills wrapped onto multiple lines unexpectedly (timeY={narrowTimeY:0.0}, modelY={narrowModelY:0.0})");
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-dashboard-narrow.png");

            // Narrow Trends tab: daily activity + donut stack vertically, donut hover stays clear of ring.
            vm.IsTrendsTab = true;
            Drain();
            var verticalBarCard = (FrameworkElement)window.FindName("VerticalBarCard");
            var splitDonutCard = (FrameworkElement)window.FindName("SplitDonutCard");
            Assert(Grid.GetRow(verticalBarCard) == 0 && Grid.GetRow(splitDonutCard) == 1 && Grid.GetColumn(splitDonutCard) == 0,
                "narrow Trends tab did not stack Daily Activity and Split Donut vertically");
            donutChart.BringIntoView();
            Drain();
            donutChart.UpdateHoverAt(donutChart.GetPartSamplePoint("output"));
            Drain();
            var overlayCanvas = (Canvas)window.FindName("TooltipOverlayCanvas");
            var tipBounds = new Rect(new Point(Canvas.GetLeft(overlay), Canvas.GetTop(overlay)), overlay.RenderSize);
            var donutBounds = new Rect(donutChart.TranslatePoint(default, overlayCanvas), donutChart.RenderSize);
            Assert(overlay.IsShowing && !tipBounds.IntersectsWith(donutBounds)
                && new Rect(overlayCanvas.RenderSize).Contains(tipBounds),
                "narrow dashboard donut tooltip covered the ring or extended beyond the window");
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-dashboard-hover-donut-narrow.png");
            ((ScrollViewer)window.FindName("DashboardScroll")).ScrollToTop();
            Drain();
            Assert(!overlay.IsShowing, "scrolling did not clear the active chart tooltip");
            donutChart.ClearHover();

            // Narrow Details tab: low-frequency duration/throughput columns collapse by default and toggle on click.
            vm.IsDetailsTab = true;
            Drain();
            var avgTurnCol = detailsTable.Columns.Single(c => string.Equals(c.SortMemberPath, "AvgTurnMs", StringComparison.Ordinal));
            var cacheHitCol = detailsTable.Columns.Single(c => string.Equals(c.SortMemberPath, "CacheHitRate", StringComparison.Ordinal));
            var toggleColsBtn = (Button)window.FindName("ToggleExtraColumnsButton");
            Assert(avgTurnCol.Visibility == Visibility.Collapsed && cacheHitCol.Visibility == Visibility.Collapsed && toggleColsBtn.IsVisible,
                "narrow Details tab did not hide low-frequency duration/throughput/cache columns by default");
            toggleColsBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();
            Assert(avgTurnCol.Visibility == Visibility.Visible && cacheHitCol.Visibility == Visibility.Visible,
                "clicking ToggleExtraColumnsButton did not reveal extra columns on narrow Details tab");

            // 7b. C04 & C05: long model name readability (marquee in Overview ranking, wrapping in Details table, capped & tooltipped in selector)
            //     and 2-turn / 0-run honest display without legacy AvgRun column.
            const string longModelId = "claude-opus-4-6-ultra-extended-context-preview-enterprise-edition-20261210";
            const string longModelDisplay = $"anthropic / {longModelId}";
            UsageDashboardQuery? lastLongModelQuery = null;
            hub.CustomQueryHandler = q =>
            {
                lastLongModelQuery = q;
                var matchingModel = new UsageDashboardModelView
                {
                    Provider = "anthropic",
                    ModelId = longModelId,
                    InputTokens = UsageHub.Metric(240_000, "reported", "complete"),
                    OutputTokens = UsageHub.Metric(60_000, "reported", "complete"),
                    TotalTokens = UsageHub.Metric(300_000, "reported", "complete"),
                    TurnCount = 2,
                    RunCount = 0,
                    Completeness = "complete",
                    Sources = ["receiver_usage_ledger"],
                    CostByCurrency = [UsageHub.Cost("USD", "3.2000", "complete")],
                    Performance = new UsageDashboardPerformanceView
                    {
                        AverageTurnDurationMs = 1400,
                        TurnDurationSampleCount = 2,
                        AverageRunDurationMs = 0,
                        RunDurationSampleCount = 0,
                        OutputThroughput = []
                    }
                };
                var secondaryModel = new UsageDashboardModelView
                {
                    Provider = "openai",
                    ModelId = "gpt-5",
                    InputTokens = UsageHub.Metric(50_000, "reported", "complete"),
                    OutputTokens = UsageHub.Metric(15_000, "reported", "complete"),
                    TotalTokens = UsageHub.Metric(65_000, "reported", "complete"),
                    TurnCount = 1,
                    RunCount = 0,
                    Completeness = "complete",
                    Sources = ["receiver_usage_ledger"],
                    CacheHits = new UsageCacheHitSummary
                    {
                        HitRate = null, InputTokens = null, CachedInputTokens = null,
                        SampleCount = 0, RecordCount = 0, EstimatedSampleCount = 0,
                        Quality = "unknown", Completeness = "unknown", Sources = [], EstimatedSources = []
                    },
                    CostByCurrency = []
                };
                var activeModels = string.IsNullOrWhiteSpace(q.ModelId)
                    ? new List<UsageDashboardModelView> { matchingModel, secondaryModel }
                    : q.ModelId == longModelId ? new List<UsageDashboardModelView> { matchingModel } : new List<UsageDashboardModelView> { secondaryModel };
                return Task.FromResult(new UsageDashboardView
                {
                    TeamId = hub.TeamId,
                    From = q.From,
                    To = q.To,
                    GeneratedAt = DateTimeOffset.UtcNow,
                    TokenBasis = "receiver_usage_ledger",
                    DateBasis = "utc_day",
                    CostBasis = "receiver_configured_prices",
                    InputTokens = UsageHub.Metric(290_000, "reported", "complete"),
                    OutputTokens = UsageHub.Metric(75_000, "reported", "complete"),
                    TotalTokens = UsageHub.Metric(365_000, "reported", "complete"),
                    TurnCount = 3,
                    RunCount = 0,
                    Completeness = "complete",
                    Friends =
                    [
                        new UsageDashboardFriendView
                        {
                            AgentId = hub.FriendAId,
                            Name = "小岚",
                            InputTokens = UsageHub.Metric(240_000, "reported", "complete"),
                            OutputTokens = UsageHub.Metric(60_000, "reported", "complete"),
                            TotalTokens = UsageHub.Metric(300_000, "reported", "complete"),
                            TurnCount = 2,
                            RunCount = 0,
                            Completeness = "complete",
                            Sources = ["receiver_usage_ledger"],
                            CostByCurrency = [UsageHub.Cost("USD", "3.2000", "complete")]
                        }
                    ],
                    ByModel = activeModels,
                    ByDay = []
                });
            };

            window.Width = 1080;
            window.Height = 760;
            vm.IsOverviewTab = true;
            vm.IsByModel = true;
            vm.RefreshCommand.Execute(null);
            WaitFor(() => !vm.IsLoading && vm.ModelOptions.Any(o => o.ModelId == longModelId), "long model dashboard reload");
            Drain();
            window.UpdateLayout();
            Drain();

            var barItemsList = (ItemsControl)overview.FindName("BarItemsList");
            var longRankMarquee = Descendants<HarnessHub.Client.Controls.MarqueeText>(barItemsList)
                .FirstOrDefault(m => m.Child is TextBlock tb && tb.Text == longModelDisplay);
            Assert(longRankMarquee is not null && longRankMarquee.IsOverflowing && !longRankMarquee.IsScrolling,
                $"wide Overview long model ranking did not use idle overflowing MarqueeText (found={longRankMarquee is not null}, overflow={longRankMarquee?.IsOverflowing})");
            var wideRankMax = overview.RankTitleMaxWidth;
            Assert(Math.Abs(wideRankMax - 340d) < 1.0, $"expected wide RankTitleMaxWidth=340, got {wideRankMax}");

            // Select the long model in the filter dropdown and check cap + full tooltip + single-line layout.
            vm.SelectedModelOption = vm.ModelOptions.Single(o => o.ModelId == longModelId);
            WaitFor(() => !vm.IsLoading && lastLongModelQuery?.ModelId == longModelId, "select long model in filter");
            Drain();
            window.UpdateLayout();
            Drain();
            Assert(vm.ModelSelectorFullTooltip.Contains(longModelDisplay, StringComparison.Ordinal)
                && Equals(modelCombo.ToolTip, vm.ModelSelectorFullTooltip)
                && modelCombo.ActualWidth <= 300.5,
                $"wide ModelSelector failed width cap or full tooltip (width={modelCombo.ActualWidth:0.0}, tip='{vm.ModelSelectorFullTooltip}')");

            // Check Details table wrapping and 2-turn / 0-run honesty without legacy AvgRun column.
            vm.IsDetailsTab = true;
            vm.IsTableModels = true;
            Drain();
            window.UpdateLayout();
            Drain();
            var longModelDetailRow = vm.TableRows.Single(r => r.Name == longModelDisplay);
            Assert(longModelDetailRow.TurnCount == 2 && longModelDetailRow.RunCount == 0,
                $"2-turn / 0-run row distorted counts: turns={longModelDetailRow.TurnCount}, runs={longModelDetailRow.RunCount}");
            var longDetailCellText = Descendants<TextBlock>(detailsTable)
                .FirstOrDefault(tb => tb.Text == longModelDisplay && tb.TextWrapping == TextWrapping.Wrap && tb.TextTrimming == TextTrimming.None);
            Assert(longDetailCellText is not null && longDetailCellText.ActualHeight > 22,
                $"Details table long model name did not wrap onto multiple lines (found={longDetailCellText is not null}, height={longDetailCellText?.ActualHeight:0.0})");
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-dashboard-long-model-wide.png");

            // Shrink to narrow 460px with long model active: selector stays capped at <=106px and filters remain on 1 row.
            window.Width = 460;
            window.Height = 760;
            vm.IsOverviewTab = true;
            Drain();
            window.UpdateLayout();
            Drain();
            var narrowLongModelY = modelCombo.TranslatePoint(new Point(0, 0), filterWrap).Y;
            var narrowLongTimeY = timeCombo.TranslatePoint(new Point(0, 0), filterWrap).Y;
            Assert(modelCombo.ActualWidth <= 106.5 && Math.Abs(narrowLongModelY - narrowLongTimeY) < 2.0
                && Math.Abs(overview.RankTitleMaxWidth - 160d) < 1.0,
                $"narrow long model broke filter layout or ranking width (comboW={modelCombo.ActualWidth:0.0}, deltaY={Math.Abs(narrowLongModelY - narrowLongTimeY):0.0}, rankMax={overview.RankTitleMaxWidth:0.0})");
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-dashboard-long-model-narrow.png");

            // Clean up synthetic long-model state and verify en-US live switch of Today · UTC + Turns column before subsequent checks.
            hub.CustomQueryHandler = null;
            vm.IsTableFriends = true;
            vm.ResetFiltersCommand.Execute(null);
            WaitFor(() => !vm.IsLoading && hub.LastQuery?.ModelId is null && vm.IsTableFriends && vm.TableRows.Any(r => r.Name == "小岚"), "restore fixture after long model check");

            var previousLang = AppLocalization.Current.Choice;
            try
            {
                AppLocalization.Current.Apply(LanguageChoice.EnUs);
                Drain();
                vm.IsToday = true;
                WaitFor(() => !vm.IsLoading && vm.IsToday, "en-US Today UTC reload");
                Drain();
                Assert(vm.TimePresetOptions[0].Label == "Today · UTC"
                    && vm.TimeWindowBadge == "Today (UTC)"
                    && Equals(detailsTable.Columns[4].Header, "Turns")
                    && Equals(cacheHitCol.Header, "Cache")
                    && vm.SummaryCacheHitPrimaryText == "≈72.2%"
                    && vm.SummaryCacheHitBadge == "Partial"
                    && vm.SummaryCacheHitSubtitle == "240k / 332k · 42/54"
                    && detailsTable.Columns.All(c => !Equals(c.Header, "Tasks") && !Equals(c.Header, "Rounds")),
                    $"en-US C05/C07/C16 mismatch: preset='{vm.TimePresetOptions[0].Label}', badge='{vm.TimeWindowBadge}', col4='{detailsTable.Columns[4].Header}', cacheHdr='{cacheHitCol.Header}', cacheSub='{vm.SummaryCacheHitSubtitle}'");
            }
            finally
            {
                AppLocalization.Current.Apply(previousLang);
                Drain();
                vm.ResetFiltersCommand.Execute(null);
                WaitFor(() => !vm.IsLoading && vm.IsLast30Days, "restore zh-CN preset after en-US check");
            }

            // 8. Missing exchange rate (offline with no cache) vs explicit zero honesty.
            var noRatesVm = new UsageDashboardViewModel(hub.Gateway, () => hub.TeamId, new FixedExchangeRateProvider(null));
            Pump(noRatesVm.EnsureLoadedAsync());
            // Target CNY: CNY 18.5 converts directly while USD 4.82 lacks a rate -> partial conversion (18.5 + Partial icon).
            var partialRateRow = noRatesVm.TableRows.Single(r => r.Name == "小岚");
            Assert(partialRateRow.CostText == "18.5"
                && partialRateRow.StatusKind == HarnessHub.Client.Controls.UsageStatusKind.Partial
                && partialRateRow.CostTooltip.Contains("缺少 USD→CNY 汇率", StringComparison.Ordinal),
                $"missing rate partial fallback mismatch on CNY: cost='{partialRateRow.CostText}', status='{partialRateRow.StatusKind}', tip='{partialRateRow.CostTooltip}'");
            // Target EUR: neither CNY nor USD matches EUR without a rate -> '—', KPI badge '未知', while explicit zero stays '0'!
            noRatesVm.SelectedDisplayCurrency = "EUR";
            Drain();
            Assert(noRatesVm.SummaryCostPrimaryText == "—" && noRatesVm.SummaryCostStateBadge == "未知",
                $"missing rate EUR KPI should show '—' and '未知' badge, got '{noRatesVm.SummaryCostPrimaryText}' / '{noRatesVm.SummaryCostStateBadge}'");
            var missingRateRow = noRatesVm.TableRows.Single(r => r.Name == "小岚");
            Assert(missingRateRow.CostText == "—"
                && missingRateRow.StatusKind == HarnessHub.Client.Controls.UsageStatusKind.Partial
                && missingRateRow.CostTooltip.Contains("无法折算为 EUR", StringComparison.Ordinal),
                $"missing rate EUR row mismatch: cost='{missingRateRow.CostText}', status='{missingRateRow.StatusKind}'");
            var zeroWithoutRates = noRatesVm.TableRows.Single(r => r.Name == "阿澈");
            Assert(zeroWithoutRates.CostText == "0"
                && zeroWithoutRates.StatusKind == HarnessHub.Client.Controls.UsageStatusKind.Zero,
                $"explicit zero must remain '0' and Zero icon even without exchange rates: cost='{zeroWithoutRates.CostText}', status='{zeroWithoutRates.StatusKind}'");

            // 9. Unsupported Hub degrades cleanly.
            var unsupportedVm = new UsageDashboardViewModel(hub.UnsupportedGateway, () => hub.TeamId, fixedRates);
            Pump(unsupportedVm.EnsureLoadedAsync());
            Assert(unsupportedVm.IsUnsupported && !unsupportedVm.HasLoadedView,
                "unsupported Hub did not enter explicit IsUnsupported banner state");

            // 10. C06 Independent Model Request Usage view, honesty bounds, pagination, legacy fallback, and screenshots.
            Assert(hub.RequestQueriesCount == 0, "Overview, Trends and Details must not query Requests while hidden");
            VerifyRequestUsageTab(hub, fixedRates, screenshots);
            VerifySharedFilters(fixedRates, screenshots);

            Console.WriteLine("PASS: global usage dashboard (Overview/Trends/Details + C06 Requests partial-coverage tab, filters, pagination, honesty bounds, Light/Dark/HighContrast/Narrow themes)");
        }
        finally
        {
            SetPalette("Light");
            window.Close();
        }
    }

    private static void VerifySharedFilters(FixedExchangeRateProvider rates, string? screenshots)
    {
        var hub = new UsageHub();
        hub.FilterSyntheticDays = true;
        var vm = new UsageDashboardViewModel(hub.Gateway, () => hub.TeamId, rates, requestUsageEnabled: true);
        var window = new UsageDashboardWindow(vm) { ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        T Find<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        void Select(string name)
        {
            var radio = Find<RadioButton>(name);
            Assert(radio.IsVisible && radio.IsEnabled, $"{name} not reachable");
            var peer = new System.Windows.Automation.Peers.RadioButtonAutomationPeer(radio);
            ((System.Windows.Automation.Provider.ISelectionItemProvider)peer.GetPattern(
                System.Windows.Automation.Peers.PatternInterface.SelectionItem)!).Select();
            Drain();
        }
        void Invoke(string name)
        {
            var button = Find<Button>(name);
            Assert(button.IsVisible && button.IsEnabled, $"{name} not reachable");
            var peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(button);
            ((System.Windows.Automation.Provider.IInvokeProvider)peer.GetPattern(
                System.Windows.Automation.Peers.PatternInterface.Invoke)!).Invoke();
            Drain();
        }
        try
        {
            WaitFor(() => vm.HasLoadedView && !vm.IsLoading, "shared filter dashboard");
            var time = Find<ComboBox>("TimePresetSelector");
            var friend = Find<ComboBox>("FriendSelector");
            var model = Find<ComboBox>("ModelSelector");
            var table = Find<DataGrid>("DetailsTable");
            Select("TrendsTabButton");
            Select("TrendTurnsToggle");
            Assert(vm.IsMetricTurns && !Find<FrameworkElement>("SplitLegend").IsVisible,
                "turn series must not show the input/output legend");
            Select("TrendTokensToggle");
            Assert(vm.TrendShowSplitSeries && Find<FrameworkElement>("SplitLegend").IsVisible, "split series legend missing");
            time.SetCurrentValue(ComboBox.SelectedItemProperty, vm.TimePresetOptions.Single(p => p.Value == UsageDashboardTimePreset.AllHistory));
            WaitFor(() => !vm.IsLoading && vm.IsTrendAggregatedByWeek, "weekly trend");
            var week = vm.TrendPoints.First(p => p.RangeEndDate.HasValue && p.RangeEndDate.Value.DayNumber - p.Date.DayNumber == 6
                && p.Date <= hub.HighlightDay && p.RangeEndDate >= hub.HighlightDay.AddDays(-16));
            vm.SelectTrendPointCommand.Execute(week);
            Drain();
            Assert(vm.ShowPeriodAction && vm.PeriodLabel.Contains(week.Date.ToString("yyyy-MM-dd"), StringComparison.Ordinal)
                && vm.PeriodLabel.Contains(week.RangeEndDate!.Value.ToString("yyyy-MM-dd"), StringComparison.Ordinal),
                "weekly selection lost the bucket bounds");
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-dashboard-week.png");
            Invoke("ViewPeriodButton");
            WaitFor(() => vm.IsTableDays && vm.IsDetailsTab && !vm.IsLoading, "weekly detail drilldown");
            Assert(hub.LastQuery?.From?.UtcDateTime.Date == week.Date.ToDateTime(TimeOnly.MinValue)
                && hub.LastQuery.To?.UtcDateTime.Date == week.RangeEndDate!.Value.AddDays(1).ToDateTime(TimeOnly.MinValue),
                "weekly drilldown must query the whole UTC interval");
            Select("TableScopeFriends");
            table.SelectedItem = vm.TableRows.First(row => row.FriendData?.AgentId == hub.FriendAId);
            Drain();
            Assert(Find<FrameworkElement>("DetailsQuickFilterBar").IsVisible, "selected friend has no quick action");
            Select("TableScopeModels");
            Assert(!Find<FrameworkElement>("DetailsQuickFilterBar").IsVisible, "friend action survived a table scope change");
            vm.SelectedDisplayCurrency = "USD";
            Invoke("ResetFiltersButton");
            WaitFor(() => !vm.IsLoading && vm.IsLast30Days, "reset shared filters");
            Assert(!vm.HasActiveFilterSummary && vm.SelectedDisplayCurrency == "CNY", "reset left currency active");
            Select("OverviewTabButton");
            var tile = vm.HeatmapChartWeeks.SelectMany(w => w.Days).First(d => d.Date == hub.HighlightDay);
            vm.SelectHeatmapTileCommand.Execute(tile);
            Drain();
            Invoke("ViewPeriodButton");
            WaitFor(() => vm.IsDetailsTab && !vm.IsLoading, "day drilldown");
            Assert(vm.IsTableDays && hub.LastQuery?.To - hub.LastQuery?.From == TimeSpan.FromDays(1)
                && vm.SelectedTableRow?.DateSortValue == hub.HighlightDay, "calendar drilldown lost day selection");
            friend.SetCurrentValue(ComboBox.SelectedItemProperty, vm.FriendOptions.Single(o => o.AgentId == hub.FriendAId));
            WaitFor(() => !vm.IsLoading, "friend filter");
            model.SetCurrentValue(ComboBox.SelectedItemProperty, vm.ModelOptions.Single(o => o.ModelId == "gpt-5"));
            WaitFor(() => !vm.IsLoading && hub.LastQuery?.ModelId == "gpt-5", "model filter");
            Select("RequestsTabButton");
            WaitFor(() => vm.HasRequestLoadedView && !vm.IsRequestsLoading, "request tab with shared scope");
            Assert(hub.LastRequestQuery is { Offset: 0, ModelId: "gpt-5" } request && request.AgentIds?.Single() == hub.FriendAId
                && request.From == hub.LastQuery!.From && request.To == hub.LastQuery.To, "requests lost shared filters");

            var delayed = new TaskCompletionSource<RequestUsageView>(TaskCreationOptions.RunContinuationsAsynchronously);
            var old = hub.QueryRequestUsage(hub.LastRequestQuery!);
            hub.CustomRequestQueryHandler = _ => delayed.Task;
            var stale = vm.RefreshRequestsAsync();
            Select("OverviewTabButton");
            time.SetCurrentValue(ComboBox.SelectedItemProperty, vm.TimePresetOptions.Single(p => p.Value == UsageDashboardTimePreset.Last7Days));
            WaitFor(() => !vm.IsLoading && hub.LastQuery?.To - hub.LastQuery?.From == TimeSpan.FromDays(7), "changed scope");
            delayed.SetResult(old);
            Pump(stale);
            hub.CustomRequestQueryHandler = null;
            Select("RequestsTabButton");
            WaitFor(() => !vm.IsRequestsLoading && hub.LastRequestQuery?.To - hub.LastRequestQuery?.From == TimeSpan.FromDays(7),
                "a late request result replaced the current scope");
            Assert(vm.SelectedFriend.AgentId == hub.FriendAId && vm.SelectedModelOption.ModelId == "gpt-5",
                "request reload dropped friend/model selections");
            Select("TrendsTabButton");
            Invoke("ResetFiltersButton");
            WaitFor(() => !vm.IsLoading && vm.IsLast30Days && !vm.HasActiveFilterSummary, "reset after request return");
            window.Width = 420;
            window.Height = 720;
            Drain();
            foreach (var item in new FrameworkElement[] { time, friend, model, Find<RadioButton>("RequestsTabButton"),
                Find<Button>("RefreshButton"), Find<FrameworkElement>("MoreFiltersToggle"), Find<RadioButton>("TrendStackedStyleToggle") })
            {
                var point = item.TranslatePoint(new Point(item.ActualWidth / 2, item.ActualHeight / 2), window);
                Assert(item.ActualHeight >= 22 && window.InputHitTest(point) is DependencyObject hit &&
                    (ReferenceEquals(hit, item) || item.IsAncestorOf(hit)), $"420px {item.Name} not reachable");
            }
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-dashboard-trends-compact.png");
            Select("OverviewTabButton");
            time.SetCurrentValue(ComboBox.SelectedItemProperty, vm.TimePresetOptions.Single(p => p.Value == UsageDashboardTimePreset.AllHistory));
            var overview = Find<UsageDashboardOverviewView>("OverviewViewHost");
            var scroll = (ScrollViewer)overview.FindName("HeatmapScroll");
            WaitFor(() => !vm.IsLoading && scroll.ScrollableWidth > 0 && scroll.HorizontalOffset >= scroll.ScrollableWidth - 1,
                "long calendar opened at the recent end");
            scroll.ScrollToLeftEnd();
            Drain();
            var oldTile = vm.HeatmapChartWeeks.SelectMany(w => w.Days).First(d => d.Date == hub.HighlightDay.AddDays(-240));
            vm.SelectHeatmapTileCommand.Execute(oldTile);
            Drain();
            Assert(scroll.HorizontalOffset < 1 && vm.ShowPeriodAction, "historical day selection moved to recent weeks");
            vm.ClearPeriodCommand.Execute(null);
            Select("TrendsTabButton");
            time.SetCurrentValue(ComboBox.SelectedItemProperty, vm.TimePresetOptions.Single(p => p.Value == UsageDashboardTimePreset.Last30Days));
            WaitFor(() => !vm.IsLoading && vm.HeatmapChartWeeks.Count <= 6, "short range while overview is hidden");
            time.SetCurrentValue(ComboBox.SelectedItemProperty, vm.TimePresetOptions.Single(p => p.Value == UsageDashboardTimePreset.AllHistory));
            WaitFor(() => !vm.IsLoading && vm.HeatmapChartWeeks.Count > 6, "long range while overview is hidden");
            Select("OverviewTabButton");
            WaitFor(() => scroll.ScrollableWidth > 0 && scroll.HorizontalOffset >= scroll.ScrollableWidth - 1,
                "reopening changed calendar at recent end");
            time.SetCurrentValue(ComboBox.SelectedItemProperty, vm.TimePresetOptions.Single(p => p.Value == UsageDashboardTimePreset.CustomUtc));
            Drain();
            Invoke("PickFromButton");
            var calendar = Find<Calendar>("RangeCalendar");
            Assert(calendar.IsVisible, "calendar did not open");
            calendar.SelectedDate = DateTime.UtcNow.Date.AddDays(-8);
            Drain();
            Invoke("PickToButton");
            calendar.SelectedDate = DateTime.UtcNow.Date.AddDays(-1);
            Drain();
            Invoke("ApplyDatesButton");
            WaitFor(() => !vm.IsLoading && hub.LastQuery?.To - hub.LastQuery?.From == TimeSpan.FromDays(8), "calendar dates");
            Select("DetailsTabButton");
            Assert(table.FrozenColumnCount == 1 && table.Columns[2].Visibility == Visibility.Collapsed
                && table.Columns.Where(c => c.Visibility == Visibility.Visible).Sum(c => c.ActualWidth) <= table.ActualWidth,
                "compact table did not keep primary columns");
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-dashboard-details-compact.png");
            var original = AppLocalization.Current.Choice;
            try
            {
                AppLocalization.Current.Apply(LanguageChoice.EnUs);
                Drain();
                Select("TrendsTabButton");
                Select("TrendStackedStyleToggle");
                foreach (var box in new[] { time, friend, model })
                {
                    var label = Descendants<TextBlock>(box).Single(block => block.Name == "SelectedLabel");
                    Assert(box.SelectedIndex >= 0 && !string.IsNullOrWhiteSpace(label.Text)
                        && label.Text == box.SelectedItem.ToString(),
                        $"language switch left {box.Name} blank (index={box.SelectedIndex}, count={box.Items.Count}, bound={box.GetBindingExpression(ComboBox.SelectedItemProperty) is not null})");
                }
                Assert(vm.DailyActivityChartTitle == "Daily Turns", "localized chart heading stale");
                Assert(Find<FrameworkElement>("StackedColumnChart").IsVisible &&
                    Find<FrameworkElement>("TrendStackedStyleToggle").TranslatePoint(default, window).X < window.ActualWidth - 20,
                    "compact English trend action unreachable");
                if (screenshots is not null) SaveWindow(window, screenshots, "usage-dashboard-trends-en-compact.png");
            }
            finally { AppLocalization.Current.Apply(original); }
        }
        finally { window.Close(); }
    }

    private static void VerifyAdaptiveDetails()
    {
        Assert(MetricText.Readable(999) == "999" && MetricText.Readable(1_000) == "1k"
            && MetricText.Readable(999_499) == "999k" && MetricText.Readable(999_500) == "1M"
            && MetricText.Readable(999_500_000) == "1B" && MetricText.Readable(999_500_000_000L) == "1T"
            && MetricText.Readable(long.MaxValue) == "9.22E",
            "count units or significant-digit promotion at 999.5k/M/B are incorrect");
        Assert(MetricText.ReadableDuration(999.4) == "999 ms" && MetricText.ReadableDuration(999.5) == "1 s"
            && MetricText.ReadableDuration(60_000) == "1 min" && MetricText.ReadableDuration(59_960) == "1 min"
            && MetricText.ReadableDuration(3_600_000) == "1 h" && MetricText.ReadableDuration(86_400_000) == "1 d"
            && MetricText.ReadableDuration(0.5) == "0.5 ms" && MetricText.ReadableDuration(0) == "0 ms",
            "duration units do not follow natural time thresholds or lost a tiny positive value");
        Assert(MetricText.ReadableTokenRate(999.4) == "999 tok/s" && MetricText.ReadableTokenRate(999.5) == "1k tok/s"
            && MetricText.ReadableTokenRate(0.00345) == "0.00345 tok/s" && MetricText.ReadableTokenRate(0) == "0 tok/s"
            && MetricText.ReadableTokenRate(double.NaN) == "—",
            "throughput units lost the denominator, zero or a valid tiny value");

        // A separate synthetic response exercises all three actual detail builders and raw numeric sorting across units.
        var hub = new UsageHub();
        UsageMetricSummary Metric(long? value, string completeness) => new()
        {
            Value = value, Quality = value is null ? "unknown" : "reported", Completeness = completeness
        };
        UsageDashboardPerformanceView Performance(double turnMs, double runMs, double rate) => new()
        {
            AverageTurnDurationMs = turnMs, TurnDurationSampleCount = 3,
            AverageRunDurationMs = runMs, RunDurationSampleCount = 2,
            OutputThroughput = [new UsageDashboardThroughputView
            {
                Scope = "turn", TimingBasis = "wall_clock", TokenBasis = "output_tokens",
                TokensPerSecond = rate, SampleCount = 2, Quality = "reported"
            }]
        };
        UsageDashboardFriendView Friend(Guid agent, string name, long? total, long turns, long runs,
            UsageDashboardPerformanceView? performance) => new()
        {
            AgentId = agent, Name = name,
            InputTokens = Metric(total, total is null ? "unknown" : "complete"),
            OutputTokens = Metric(total is null ? null : 0, total is null ? "unknown" : "complete"),
            TotalTokens = Metric(total, total is null ? "unknown" : "complete"),
            TurnCount = turns, RunCount = runs, Completeness = total is null ? "unknown" : "complete", Performance = performance
        };
        var friends = new[]
        {
            Friend(hub.FriendAId, "小岚", 1_077_628_900, 12_345, 999_500, Performance(310_530, 3_600_000, 1280.4)),
            Friend(hub.FriendBId, "阿澈", 999_499, 999, 1_000, Performance(0.5, 86_400_000, 0.00345)),
            Friend(hub.FriendCId, "木木", null, 0, 0, null)
        };
        var models = friends.Select((friend, index) => new UsageDashboardModelView
        {
            Provider = "fixture", ModelId = $"model-{index}", InputTokens = friend.InputTokens,
            OutputTokens = friend.OutputTokens, TotalTokens = friend.TotalTokens, TurnCount = friend.TurnCount,
            RunCount = friend.RunCount, Completeness = friend.Completeness, Performance = friend.Performance
        }).ToArray();
        var days = friends.Select((friend, index) => new UsageDashboardDayView
        {
            Date = hub.HighlightDay.AddDays(-index), InputTokens = friend.InputTokens,
            OutputTokens = friend.OutputTokens, TotalTokens = friend.TotalTokens, TurnCount = friend.TurnCount,
            RunCount = friend.RunCount, Completeness = friend.Completeness, Performance = friend.Performance
        }).ToArray();
        hub.CustomQueryHandler = query => Task.FromResult(new UsageDashboardView
        {
            TeamId = hub.TeamId, From = query.From, To = query.To, GeneratedAt = DateTimeOffset.UtcNow,
            TokenBasis = "receiver_usage_ledger", DateBasis = "utc_day", CostBasis = "receiver_configured_prices",
            InputTokens = Metric(1_078_628_399, "partial"), OutputTokens = Metric(0, "partial"),
            TotalTokens = Metric(1_078_628_399, "partial"), TurnCount = 13_344, RunCount = 1_000_500,
            Completeness = "partial", Friends = friends, ByModel = models, ByDay = days
        });
        var vm = new UsageDashboardViewModel(hub.Gateway, () => hub.TeamId, new FixedExchangeRateProvider(null));
        Pump(vm.EnsureLoadedAsync());
        foreach (var scope in new[] { UsageTableScope.Friends, UsageTableScope.Models, UsageTableScope.Days })
        {
            vm.TableScope = scope;
            Assert(vm.TableRows.Select(row => row.TotalTokensValue).SequenceEqual(new long?[] { 1_077_628_900, 999_499, null }),
                $"{scope} table sorts compact token strings instead of original values");
            var big = vm.TableRows[0];
            Assert(big.TotalTokensText == "1.08B" && big.TurnCountText == "12.3k" && big.RunCountText == "1M"
                && big.AvgTurnText == "5.18 min" && big.AvgRunText == "1 h" && big.ThroughputText == "1.28k tok/s"
                && big.TotalTokensTooltip.Contains("1,077,628,900", StringComparison.Ordinal)
                && big.TurnCountTooltip.Contains("12,345", StringComparison.Ordinal)
                && big.RunCountTooltip.Contains("999,500", StringComparison.Ordinal)
                && big.AvgTurnTooltip.Contains("310530 ms", StringComparison.Ordinal)
                && big.ThroughputTooltip.Contains("1280.4 tok/s", StringComparison.Ordinal),
                $"{scope} table did not preserve exact values while scaling every non-cost metric");
            Assert(vm.TableRows[1].TotalTokensText == "999k" && vm.TableRows[1].AvgTurnText == "0.5 ms"
                && vm.TableRows[^1].TotalTokensText == "—" && vm.TableRows[^1].AvgTurnText == "—",
                $"{scope} table conflated units or unknown fields with zero");
            vm.ToggleTableSort(UsageTableSortColumn.TotalTokens);
            Assert(vm.TableRows.Select(row => row.TotalTokensValue).SequenceEqual(new long?[] { 999_499, 1_077_628_900, null }),
                $"{scope} ascending token sort lost numeric order or put unknown first");
            vm.ToggleTableSort(UsageTableSortColumn.AvgTurnMs);
            Assert(vm.TableRows[0].AvgTurnMs == 310_530 && vm.TableRows[1].AvgTurnMs == 0.5 && vm.TableRows[2].AvgTurnMs is null,
                $"{scope} time sort did not use the original milliseconds");
            vm.ToggleTableSort(UsageTableSortColumn.Throughput);
            Assert(vm.TableRows[0].ThroughputValue == 1280.4 && vm.TableRows[1].ThroughputValue == 0.00345 && vm.TableRows[2].ThroughputValue is null,
                $"{scope} throughput sort did not use the original rate");
            vm.ToggleTableSort(UsageTableSortColumn.TotalTokens);
        }
    }

    private static void VerifyEcbXmlAndCache()
    {
        const string sampleXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <gesmes:Envelope xmlns:gesmes="http://www.gesmes.org/xml/2002-08-01" xmlns="http://www.ecb.int/vocabulary/2002-08-01/eurofxref">
              <Cube>
                <Cube time='2026-11-20'>
                  <Cube currency='USD' rate='1.0990'/>
                  <Cube currency='CNY' rate='7.3388'/>
                </Cube>
              </Cube>
            </gesmes:Envelope>
            """;

        var tempDir = Path.Combine(Path.GetTempPath(), "hh-ecb-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cacheFile = Path.Combine(tempDir, "ecb-exchange-rates.json");
            var liveProvider = new EcbExchangeRateProvider(() => cacheFile, _ => Task.FromResult(sampleXml));
            var fresh = liveProvider.GetLatestAsync().GetAwaiter().GetResult();
            Assert(fresh is not null && !fresh.FromCache
                && fresh.RateDate == new DateOnly(2026, 11, 20)
                && fresh.TryGetRatePerEur("EUR", out var eur) && eur == 1m
                && fresh.TryGetRatePerEur("USD", out var usd) && usd == 1.0990m
                && fresh.TryGetRatePerEur("CNY", out var cny) && cny == 7.3388m,
                "ECB XML parser did not produce exact decimal EUR/USD/CNY rates");
            Assert(File.Exists(cacheFile), "ECB provider did not persist snapshot cache file");
            Assert(ExchangeRateConverter.FormatAmount(0.000001m) == "0.000001"
                && ExchangeRateConverter.FormatAmount(0m) == "0",
                "A positive cost below the usual display precision must stay distinct from a known zero");

            var expiredCache = JsonNode.Parse(File.ReadAllText(cacheFile))!;
            expiredCache["FetchedAtUtc"] = JsonValue.Create(DateTimeOffset.UtcNow.AddHours(-7));
            File.WriteAllText(cacheFile, expiredCache.ToJsonString());
            var attemptedFetch = false;
            var offlineProvider = new EcbExchangeRateProvider(() => cacheFile, _ =>
            {
                attemptedFetch = true;
                throw new HttpRequestException("offline");
            });
            var cached = offlineProvider.GetLatestAsync().GetAwaiter().GetResult();
            Assert(attemptedFetch && cached is not null && cached.FromCache && cached.RateDate == new DateOnly(2026, 11, 20)
                && cached.TryGetRatePerEur("CNY", out var cachedCny) && cachedCny == 7.3388m,
                "ECB provider did not fall back to cached snapshot when network fetch failed");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void VerifyCacheHitPresentation()
    {
        var previousLang = AppLocalization.Current.Choice;
        try
        {
            AppLocalization.Current.Apply(LanguageChoice.ZhCn);

            // 1. Weighted ratio across paired samples (50/400 = 12.5%) with partial coverage badge.
            var weighted = UsageCacheHitPresentation.FormatSummary(new UsageCacheHitSummary
            {
                HitRate = 0.125d,
                InputTokens = "400",
                CachedInputTokens = "50",
                SampleCount = 2,
                RecordCount = 3,
                EstimatedSampleCount = 0,
                Quality = "reported",
                Completeness = "partial",
                Sources = ["receiver_usage_ledger", "run_telemetry"],
                EstimatedSources = []
            });
            Assert(weighted.IsKnown && weighted.HasBar && weighted.PrimaryText == "12.5%"
                && weighted.StateBadge == "部分"
                && weighted.SubtitleText == "50 / 400 · 2/3 样本"
                && weighted.TooltipText.Contains("完成轮次账本", StringComparison.Ordinal)
                && weighted.TooltipText.Contains("运行遥测", StringComparison.Ordinal)
                && weighted.TooltipText.Contains("cache write 不计入命中", StringComparison.Ordinal),
                $"weighted cache hit formatting mismatch: '{weighted.PrimaryText}' / '{weighted.StateBadge}' / '{weighted.SubtitleText}'");

            // 2. Non-full hit must NEVER round up to 100.0% (including huge BigInteger numerator/denominator).
            var nearFull = UsageCacheHitPresentation.FormatSummary(new UsageCacheHitSummary
            {
                HitRate = 0.9999999999d,
                InputTokens = "10000000000000000000",
                CachedInputTokens = "9999999999999999999",
                SampleCount = 1,
                RecordCount = 1,
                EstimatedSampleCount = 0,
                Quality = "reported",
                Completeness = "complete",
                Sources = ["receiver_usage_ledger"],
                EstimatedSources = []
            });
            Assert(nearFull.PrimaryText == "99.9%" && nearFull.StateBadge is null,
                $"non-full hit rounded up to 100.0%: '{nearFull.PrimaryText}'");

            // 3. Exact 100.0% only when cached == input.
            var exactFull = UsageCacheHitPresentation.FormatSummary(new UsageCacheHitSummary
            {
                HitRate = 1.0d,
                InputTokens = "5000",
                CachedInputTokens = "5000",
                SampleCount = 1,
                RecordCount = 1,
                EstimatedSampleCount = 0,
                Quality = "reported",
                Completeness = "complete",
                Sources = ["receiver_usage_ledger"],
                EstimatedSources = []
            });
            Assert(exactFull.PrimaryText == "100.0%" && exactFull.FillStar.IsStar && exactFull.RemainderStar.Value == 0d,
                $"exact 100% cache hit mismatch: '{exactFull.PrimaryText}'");

            // 4. Real 0.0% preserves bar track and "0.0%" without collapsing to missing.
            var realZero = UsageCacheHitPresentation.FormatSummary(new UsageCacheHitSummary
            {
                HitRate = 0.0d,
                InputTokens = "2500",
                CachedInputTokens = "0",
                SampleCount = 2,
                RecordCount = 2,
                EstimatedSampleCount = 0,
                Quality = "reported",
                Completeness = "complete",
                Sources = ["receiver_usage_ledger"],
                EstimatedSources = []
            });
            Assert(realZero.IsKnown && realZero.HasBar && realZero.PrimaryText == "0.0%"
                && realZero.FillStar.IsAbsolute && realZero.FillStar.Value == 0d,
                $"real zero cache hit mismatch: '{realZero.PrimaryText}'");

            // 5. Estimated samples prefix with "≈" and show "估算" badge when complete.
            var estimated = UsageCacheHitPresentation.FormatSummary(new UsageCacheHitSummary
            {
                HitRate = 0.5d,
                InputTokens = "12000",
                CachedInputTokens = "6000",
                SampleCount = 4,
                RecordCount = 4,
                EstimatedSampleCount = 1,
                Quality = "estimated",
                Completeness = "complete",
                Sources = ["receiver_usage_ledger", "run_telemetry"],
                EstimatedSources = ["run_telemetry"]
            });
            Assert(estimated.IsEstimated && estimated.PrimaryText == "≈50.0%"
                && estimated.StateBadge == "估算"
                && estimated.TooltipText.Contains("运行遥测（含估算）", StringComparison.Ordinal),
                $"estimated cache hit mismatch: '{estimated.PrimaryText}' / '{estimated.StateBadge}'");

            // 6. Zero paired samples never infer 0%: show "—", "未知" badge, no bar.
            var noSamples = UsageCacheHitPresentation.FormatSummary(new UsageCacheHitSummary
            {
                HitRate = null,
                InputTokens = null,
                CachedInputTokens = null,
                SampleCount = 0,
                RecordCount = 5,
                EstimatedSampleCount = 0,
                Quality = "unknown",
                Completeness = "unknown",
                Sources = [],
                EstimatedSources = []
            });
            Assert(!noSamples.IsKnown && !noSamples.HasBar && noSamples.PrimaryText == "—"
                && noSamples.StateBadge == "未知" && noSamples.SubtitleText == "无有效样本 · 5 条",
                $"zero-sample cache hit mismatch: '{noSamples.PrimaryText}' / '{noSamples.SubtitleText}'");

            // 7. Request summary & row token rules: show cached-read hit tokens (no %), preserve real 0, mark estimated "≈", unknown "—", exclude cache write.
            var reqValid = UsageCacheHitPresentation.FormatRequestRowTokens(
                new HarnessHub.Contracts.Telemetry.CounterValue { Value = 999, Quality = HarnessHub.Contracts.Telemetry.MetricQuality.Estimated },
                new HarnessHub.Contracts.Telemetry.CounterValue { Value = 500, Quality = HarnessHub.Contracts.Telemetry.MetricQuality.Reported });
            Assert(reqValid.IsKnown && reqValid.IsEstimated && reqValid.Text == "≈999"
                && !reqValid.Text.Contains('%')
                && !reqValid.Tooltip.Contains('%')
                && reqValid.Tooltip.Contains("写入缓存：500 tokens", StringComparison.Ordinal),
                $"request row valid cache tokens mismatch: '{reqValid.Text}'");

            var reqZero = UsageCacheHitPresentation.FormatRequestRowTokens(
                new HarnessHub.Contracts.Telemetry.CounterValue { Value = 0, Quality = HarnessHub.Contracts.Telemetry.MetricQuality.Reported });
            Assert(reqZero.IsKnown && !reqZero.IsEstimated && reqZero.Text == "0" && !reqZero.Text.Contains('%'),
                $"request row real 0 cached tokens must stay '0', got '{reqZero.Text}'");

            var reqWriteOnly = UsageCacheHitPresentation.FormatRequestRowTokens(
                new HarnessHub.Contracts.Telemetry.CounterValue { Value = null, Quality = HarnessHub.Contracts.Telemetry.MetricQuality.Unknown },
                new HarnessHub.Contracts.Telemetry.CounterValue { Value = 500, Quality = HarnessHub.Contracts.Telemetry.MetricQuality.Reported });
            Assert(!reqWriteOnly.IsKnown && reqWriteOnly.Text == "—"
                && reqWriteOnly.Tooltip.Contains("写入缓存：500 tokens", StringComparison.Ordinal),
                $"request row with only cache_write should show '—', got '{reqWriteOnly.Text}'");

            var reqNeg = UsageCacheHitPresentation.FormatRequestRowTokens(
                new HarnessHub.Contracts.Telemetry.CounterValue { Value = -1, Quality = HarnessHub.Contracts.Telemetry.MetricQuality.Reported });
            Assert(!reqNeg.IsKnown && reqNeg.Text == "—",
                $"request row with negative cached tokens should show '—', got '{reqNeg.Text}'");

            AppLocalization.Current.Apply(LanguageChoice.EnUs);
            var enReqTokens = UsageCacheHitPresentation.FormatRequestSummaryTokens(new UsageCacheHitSummary
            {
                HitRate = 0.75d,
                InputTokens = "4000",
                CachedInputTokens = "3000",
                SampleCount = 2,
                RecordCount = 4,
                EstimatedSampleCount = 0,
                Quality = "reported",
                Completeness = "partial",
                Sources = ["receiver_request_usage"],
                EstimatedSources = []
            });
            Assert(enReqTokens.PrimaryText == "3k" && enReqTokens.StateBadge == "Partial paired"
                && enReqTokens.SubtitleText == "2/4 paired · not all"
                && !enReqTokens.HasBar
                && !enReqTokens.PrimaryText.Contains('%')
                && !enReqTokens.TooltipText.Contains('%')
                && enReqTokens.TooltipText.Contains("Request ledger", StringComparison.Ordinal)
                && enReqTokens.TooltipText.Contains("unaffected by pagination", StringComparison.Ordinal),
                $"en-US request cached tokens summary mismatch: '{enReqTokens.PrimaryText}' / '{enReqTokens.SubtitleText}'");

            var enZeroSummary = UsageCacheHitPresentation.FormatRequestSummaryTokens(new UsageCacheHitSummary
            {
                HitRate = 0d,
                InputTokens = "4000",
                CachedInputTokens = "0",
                SampleCount = 4,
                RecordCount = 4,
                EstimatedSampleCount = 0,
                Quality = "reported",
                Completeness = "complete",
                Sources = ["receiver_request_usage"],
                EstimatedSources = []
            });
            Assert(enZeroSummary.IsKnown && enZeroSummary.PrimaryText == "0" && enZeroSummary.StateBadge == "Paired"
                && enZeroSummary.SubtitleText == "4 paired · filtered",
                $"en-US real 0 paired request tokens mismatch: '{enZeroSummary.PrimaryText}' / '{enZeroSummary.SubtitleText}'");
        }
        finally
        {
            AppLocalization.Current.Apply(previousLang);
        }
    }

    private sealed class FixedExchangeRateProvider(ExchangeRateSnapshot? snapshot) : IExchangeRateProvider
    {
        public ExchangeRateSnapshot? TryReadCached() => snapshot;
        public Task<ExchangeRateSnapshot?> GetLatestAsync(CancellationToken cancellationToken = default) => Task.FromResult(snapshot);
    }

    private static void CaptureThemes(Window window, string? screenshots)
    {
        if (screenshots is null) return;
        foreach (var (palette, file) in new[]
        {
            ("Light", "usage-dashboard-light.png"),
            ("Dark", "usage-dashboard-dark.png"),
            ("HighContrast", "usage-dashboard-highcontrast.png")
        })
        {
            SetPalette(palette);
            window.UpdateLayout();
            Drain();
            SaveWindow(window, screenshots, file);
        }
        SetPalette("Light");
    }

    private sealed class RailDashboardFixture(Action onOpen)
    {
        public System.Collections.ICollection RailEntries { get; } = Array.Empty<object>();
        public object? SelectedRailEntry { get; set; }
        public bool IsOverviewOpen { get; set; }
        public bool IsSettingsOpen { get; set; }
        public bool ShowsOverviewButton => false;
        public string RightPanelTitle => "工作与任务";
        public bool IsRailExpanded { get; set; }
        public string RailToggleText => "展开";
        public System.Windows.Input.ICommand ToggleRailCommand { get; } = new ActionCommand(() => { });
        public System.Windows.Input.ICommand OpenFriendsCommand { get; } = new ActionCommand(() => { });
        public System.Windows.Input.ICommand OpenCreateGroupCommand { get; } = new ActionCommand(() => { });
        public System.Windows.Input.ICommand OpenSearchCommand { get; } = new ActionCommand(() => { });
        public System.Windows.Input.ICommand OpenUsageDashboardCommand { get; } = new ActionCommand(onOpen);
    }

    private sealed class ActionCommand(Action run) : System.Windows.Input.ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => run();
    }

    private sealed class UsageHub
    {
        public readonly Guid TeamId = Guid.NewGuid();
        public readonly Guid FriendAId = Guid.NewGuid();
        public readonly Guid FriendBId = Guid.NewGuid();
        public readonly Guid FriendCId = Guid.NewGuid();
        public readonly Guid CloneId = Guid.NewGuid();
        public readonly Guid ArchivedId = Guid.NewGuid();
        public readonly DateOnly HighlightDay = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-2).Date);

        public UsageDashboardQuery? LastQuery;
        public int QueriesCount;
        public bool ForceEmptyResponse;
        public bool FilterSyntheticDays;
        public Func<UsageDashboardQuery, Task<UsageDashboardView>?>? CustomQueryHandler;
        public RequestUsageQuery? LastRequestQuery;
        public int RequestQueriesCount;
        public bool ForceEmptyRequestsResponse;
        public Func<RequestUsageQuery, Task<RequestUsageView>?>? CustomRequestQueryHandler;
        public ServiceGateway Gateway { get; }
        public ServiceGateway UnsupportedGateway { get; }
        public ServiceGateway LegacyMetaGateway { get; }

        public UsageHub(QuotaSamples? quotas = null)
        {
            var queries = SearchChecksProxy.Make<IQueryService>((m, _) => throw new NotSupportedException(m.Name));
            var commands = SearchChecksProxy.Make<ICommandService>((m, _) => throw new NotSupportedException(m.Name));
            var events = SearchChecksProxy.Make<IEventStreamService>((m, _) => throw new NotSupportedException(m.Name));

            var admin = SearchChecksProxy.Make<IAdminService>((method, args) => method.Name switch
            {
                nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult
                {
                    Teams = [new TeamView { TeamId = TeamId, Name = "HarnessHub Core", CreatedAt = DateTimeOffset.UtcNow.AddDays(-30) }]
                }),
                nameof(IAdminService.GetTeamConnectorsAsync) when quotas != null => Task.FromResult(quotas.Directory(FriendAId)),
                nameof(IAdminService.GetTeamAgentsAsync) when quotas != null => Task.FromResult(new AgentsResult
                {
                    Agents = [MakeAgent(FriendAId, "合成额度", false) with { Quota = quotas.Read() }]
                }),
                nameof(IAdminService.GetTeamAgentsAsync) => Task.FromResult(new AgentsResult
                {
                    Agents =
                    [
                        MakeAgent(FriendAId, "小岚", false),
                        MakeAgent(FriendBId, "阿澈", false),
                        MakeAgent(FriendCId, "木木", false),
                        MakeAgent(ArchivedId, "老周", true)
                    ]
                }),
                nameof(IAdminService.GetUsageDashboardAsync) => HandleUsageQuery((UsageDashboardQuery)args![1]!),
                nameof(IAdminService.GetRequestUsageAsync) => HandleRequestUsageQuery((RequestUsageQuery)args![1]!),
                _ => throw new NotSupportedException(method.Name)
            });

            var unsupportedAdmin = SearchChecksProxy.Make<IAdminService>((method, _) => method.Name switch
            {
                nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult
                {
                    Teams = [new TeamView { TeamId = TeamId, Name = "Legacy Hub", CreatedAt = DateTimeOffset.UtcNow }]
                }),
                _ => throw new NotSupportedException(method.Name)
            });

            Gateway = new ServiceGateway(queries, commands, admin, events);
            UnsupportedGateway = new ServiceGateway(queries, commands, unsupportedAdmin, events);
            LegacyMetaGateway = new ServiceGateway(
                queries,
                commands,
                admin,
                events,
                entries: new MetaEntriesView
                {
                    Http = true,
                    Mcp = true,
                    A2a = true,
                    EventStream = true,
                    ReceiverRequestUsage = false
                });
        }

        private AgentAdminView MakeAgent(Guid id, string name, bool archived) => new()
        {
            AgentId = id,
            TeamId = TeamId,
            Name = name,
            Role = "developer",
            Responsibilities = "",
            Permissions = [],
            Archived = archived,
            Version = 1
        };

        private Task<UsageDashboardView> HandleUsageQuery(UsageDashboardQuery query)
        {
            if (CustomQueryHandler?.Invoke(query) is { } customTask)
                return customTask;
            return Task.FromResult(QueryDashboard(query));
        }

        private UsageDashboardView QueryDashboard(UsageDashboardQuery query)
        {
            QueriesCount++;
            LastQuery = query;
            var now = DateTimeOffset.UtcNow;

            if (ForceEmptyResponse)
            {
                return new UsageDashboardView
                {
                    TeamId = TeamId,
                    From = query.From,
                    To = query.To,
                    GeneratedAt = now,
                    TokenBasis = "receiver_usage_ledger",
                    DateBasis = "utc_day",
                    CostBasis = "receiver_configured_prices",
                    InputTokens = Metric(0, "reported", "complete"),
                    OutputTokens = Metric(0, "reported", "complete"),
                    TotalTokens = Metric(0, "reported", "complete"),
                    Completeness = "complete",
                    TurnCount = 0,
                    RunCount = 0,
                    Friends = [],
                    ByModel = [],
                    ByDay = []
                };
            }

            var lifetime = new List<UsageDashboardCostSummary>
            {
                Cost("CNY", "128.4000", "partial"),
                Cost("USD", "29.1500", "partial")
            };

            var friends = new List<UsageDashboardFriendView>
            {
                new()
                {
                    AgentId = FriendAId,
                    Name = "小岚",
                    InputTokens = Metric(332_200, "estimated", "partial"),
                    OutputTokens = Metric(127_300, "estimated", "partial"),
                    TotalTokens = Metric(459_500, "estimated", "partial"),
                    TurnCount = 50,
                    RunCount = 23,
                    Completeness = "partial",
                    MissingDimensions = ["cost"],
                    Sources = ["receiver_usage_ledger", "run_telemetry"],
                    CacheHits = new UsageCacheHitSummary
                    {
                        HitRate = 240_000d / 332_200d,
                        InputTokens = "332200",
                        CachedInputTokens = "240000",
                        SampleCount = 42,
                        RecordCount = 50,
                        EstimatedSampleCount = 6,
                        Quality = "estimated",
                        Completeness = "partial",
                        Sources = ["receiver_usage_ledger", "run_telemetry"],
                        EstimatedSources = ["run_telemetry"]
                    },
                    CostByCurrency = [Cost("USD", "4.8200", "partial"), Cost("CNY", "18.5000", "complete")],
                    LifetimeCostByCurrency = lifetime,
                    Performance = new UsageDashboardPerformanceView
                    {
                        AverageTurnDurationMs = 1850,
                        TurnDurationSampleCount = 10,
                        AverageRunDurationMs = 6400,
                        RunDurationSampleCount = 4,
                        OutputThroughput =
                        [
                            new UsageDashboardThroughputView
                            {
                                Scope = "turn",
                                TimingBasis = "wall_clock",
                                TokenBasis = "output_tokens",
                                TokensPerSecond = 0,
                                SampleCount = 2,
                                Quality = "reported"
                            }
                        ]
                    }
                },
                new()
                {
                    AgentId = FriendBId,
                    Name = "阿澈",
                    InputTokens = Metric(0, "reported", "complete"),
                    OutputTokens = Metric(0, "reported", "complete"),
                    TotalTokens = Metric(0, "reported", "complete"),
                    TurnCount = 0,
                    RunCount = 0,
                    Completeness = "complete",
                    Sources = ["receiver_usage_ledger"],
                    CacheHits = new UsageCacheHitSummary
                    {
                        HitRate = null, InputTokens = null, CachedInputTokens = null,
                        SampleCount = 0, RecordCount = 0, EstimatedSampleCount = 0,
                        Quality = "unknown", Completeness = "unknown", Sources = [], EstimatedSources = []
                    },
                    CostByCurrency = []
                },
                new()
                {
                    AgentId = FriendCId,
                    Name = "木木",
                    InputTokens = Metric(null, "unknown", "unknown"),
                    OutputTokens = Metric(null, "unknown", "unknown"),
                    TotalTokens = Metric(null, "unknown", "unknown"),
                    TurnCount = 3,
                    RunCount = 1,
                    Completeness = "unknown",
                    MissingDimensions = ["usage", "cost", "model"],
                    Sources = ["run_telemetry"],
                    CacheHits = new UsageCacheHitSummary
                    {
                        HitRate = null, InputTokens = null, CachedInputTokens = null,
                        SampleCount = 0, RecordCount = 4, EstimatedSampleCount = 0,
                        Quality = "unknown", Completeness = "unknown", Sources = [], EstimatedSources = []
                    },
                    CostByCurrency = [],
                    Performance = new UsageDashboardPerformanceView
                    {
                        AverageTurnDurationMs = 0,
                        TurnDurationSampleCount = 0,
                        AverageRunDurationMs = 0,
                        RunDurationSampleCount = 0,
                        OutputThroughput =
                        [
                            new UsageDashboardThroughputView
                            {
                                Scope = "turn",
                                TimingBasis = "wall_clock",
                                TokenBasis = "output_tokens",
                                TokensPerSecond = 0,
                                SampleCount = 0,
                                Quality = "unknown"
                            }
                        ]
                    }
                }
            };

            if (query.AgentIds is { Count: > 0 } selectedIds)
                friends = friends.Where(f => selectedIds.Contains(f.AgentId)).ToList();

            var models = new List<UsageDashboardModelView>
            {
                new()
                {
                    Provider = "openai",
                    ModelId = "gpt-5",
                    InputTokens = Metric(200_000, "reported", "complete"),
                    OutputTokens = Metric(80_000, "reported", "complete"),
                    TotalTokens = Metric(280_000, "reported", "complete"),
                    TurnCount = 31,
                    RunCount = 14,
                    Completeness = "complete",
                    Sources = ["receiver_usage_ledger"],
                    CacheHits = new UsageCacheHitSummary
                    {
                        HitRate = 0.75d, InputTokens = "200000", CachedInputTokens = "150000",
                        SampleCount = 31, RecordCount = 31, EstimatedSampleCount = 0,
                        Quality = "reported", Completeness = "complete", Sources = ["receiver_usage_ledger"], EstimatedSources = []
                    },
                    CostByCurrency = [Cost("USD", "4.8200", "complete")]
                },
                new()
                {
                    Provider = "anthropic",
                    ModelId = "claude-sonnet-4-6",
                    InputTokens = Metric(132_200, "reported", "complete"),
                    OutputTokens = Metric(47_300, "reported", "complete"),
                    TotalTokens = Metric(179_500, "reported", "complete"),
                    TurnCount = 19,
                    RunCount = 9,
                    Completeness = "complete",
                    Sources = ["receiver_usage_ledger"],
                    CacheHits = new UsageCacheHitSummary
                    {
                        HitRate = 0.0d, InputTokens = "132200", CachedInputTokens = "0",
                        SampleCount = 19, RecordCount = 19, EstimatedSampleCount = 0,
                        Quality = "reported", Completeness = "complete", Sources = ["receiver_usage_ledger"], EstimatedSources = []
                    },
                    CostByCurrency = [Cost("CNY", "18.5000", "complete")]
                },
                new()
                {
                    ModelUnknown = true,
                    InputTokens = Metric(null, "unknown", "partial"),
                    OutputTokens = Metric(null, "unknown", "partial"),
                    TotalTokens = Metric(null, "unknown", "partial"),
                    TurnCount = 3,
                    RunCount = 1,
                    Completeness = "partial",
                    MissingDimensions = ["usage", "cost", "model"],
                    Sources = ["run_telemetry"],
                    CacheHits = new UsageCacheHitSummary
                    {
                        HitRate = null, InputTokens = null, CachedInputTokens = null,
                        SampleCount = 0, RecordCount = 4, EstimatedSampleCount = 0,
                        Quality = "unknown", Completeness = "unknown", Sources = [], EstimatedSources = []
                    },
                    CostByCurrency = []
                }
            };

            if (!string.IsNullOrWhiteSpace(query.ModelId))
            {
                models = string.Equals(query.ModelId, UsageDashboardQuery.UnknownModelId, StringComparison.Ordinal)
                    ? models.Where(m => m.ModelUnknown).ToList()
                    : models.Where(m => !m.ModelUnknown
                        && string.Equals(m.ModelId, query.ModelId, StringComparison.Ordinal)
                        && (string.IsNullOrWhiteSpace(query.ModelProvider) || string.Equals(m.Provider, query.ModelProvider, StringComparison.Ordinal))).ToList();
            }

            var days = new List<UsageDashboardDayView>
            {
                new()
                {
                    Date = HighlightDay.AddDays(-18),
                    InputTokens = Metric(22_000, "reported", "complete"),
                    OutputTokens = Metric(7_000, "reported", "complete"),
                    TotalTokens = Metric(29_000, "reported", "complete"),
                    TurnCount = 4,
                    RunCount = 2,
                    Completeness = "complete",
                    Sources = ["receiver_usage_ledger"],
                    CostByCurrency = [Cost("USD", "0.4800", "complete")]
                },
                new()
                {
                    Date = HighlightDay.AddDays(-12),
                    InputTokens = Metric(18_000, "reported", "complete"),
                    OutputTokens = Metric(6_000, "reported", "complete"),
                    TotalTokens = Metric(24_000, "reported", "complete"),
                    TurnCount = 3,
                    RunCount = 1,
                    Completeness = "complete",
                    Sources = ["receiver_usage_ledger"],
                    CostByCurrency = [Cost("USD", "0.3900", "complete")]
                },
                new()
                {
                    Date = HighlightDay.AddDays(-9),
                    InputTokens = Metric(null, "unknown", "partial"),
                    OutputTokens = Metric(null, "unknown", "partial"),
                    TotalTokens = Metric(40_000, "estimated", "partial"),
                    TurnCount = 2,
                    RunCount = 1,
                    Completeness = "partial",
                    MissingDimensions = ["usage"],
                    Sources = ["run_telemetry"],
                    CostByCurrency = []
                },
                new()
                {
                    Date = HighlightDay.AddDays(-8),
                    InputTokens = Metric(11_000, "reported", "partial"),
                    OutputTokens = Metric(null, "unknown", "partial"),
                    TotalTokens = Metric(15_000, "estimated", "partial"),
                    TurnCount = 2,
                    RunCount = 1,
                    Completeness = "partial",
                    MissingDimensions = ["usage"],
                    Sources = ["receiver_usage_ledger"],
                    CostByCurrency = []
                },
                new()
                {
                    Date = HighlightDay.AddDays(-5),
                    InputTokens = Metric(25_000, "reported", "complete"),
                    OutputTokens = Metric(8_000, "reported", "partial"),
                    TotalTokens = Metric(33_000, "reported", "partial"),
                    TurnCount = 4,
                    RunCount = 2,
                    Completeness = "partial",
                    Sources = ["receiver_usage_ledger"],
                    CostByCurrency = [Cost("USD", "0.5500", "complete")]
                },
                new()
                {
                    Date = HighlightDay.AddDays(-2),
                    InputTokens = Metric(null, "unknown", "unknown"),
                    OutputTokens = Metric(null, "unknown", "unknown"),
                    TotalTokens = Metric(null, "unknown", "unknown"),
                    TurnCount = 1,
                    RunCount = 0,
                    Completeness = "unknown",
                    MissingDimensions = ["usage", "cost"],
                    Sources = ["receiver_usage_ledger"]
                },
                new()
                {
                    Date = HighlightDay,
                    InputTokens = Metric(180_000, "reported", "complete"),
                    OutputTokens = Metric(72_000, "reported", "complete"),
                    TotalTokens = Metric(252_000, "reported", "complete"),
                    TurnCount = 24,
                    RunCount = 10,
                    Completeness = "partial",
                    MissingDimensions = ["cost"],
                    Sources = ["receiver_usage_ledger", "run_telemetry"],
                    CacheHits = new UsageCacheHitSummary
                    {
                        HitRate = 0.75d, InputTokens = "180000", CachedInputTokens = "135000",
                        SampleCount = 24, RecordCount = 24, EstimatedSampleCount = 0,
                        Quality = "reported", Completeness = "complete", Sources = ["receiver_usage_ledger"], EstimatedSources = []
                    },
                    CostByCurrency = [Cost("USD", "3.4000", "partial"), Cost("CNY", "18.5000", "complete")]
                },
                new()
                {
                    Date = HighlightDay.AddDays(1),
                    InputTokens = Metric(0, "reported", "complete"),
                    OutputTokens = Metric(0, "reported", "complete"),
                    TotalTokens = Metric(0, "reported", "complete"),
                    TurnCount = 0,
                    RunCount = 0,
                    Completeness = "complete",
                    CostByCurrency = []
                }
            };

            if (query.From is null && query.To is null)
            {
                days.Add(new UsageDashboardDayView
                {
                    Date = HighlightDay.AddDays(-240),
                    InputTokens = Metric(14_000, "reported", "complete"),
                    OutputTokens = Metric(4_500, "reported", "complete"),
                    TotalTokens = Metric(18_500, "reported", "complete"),
                    TurnCount = 3,
                    RunCount = 1,
                    Completeness = "complete",
                    Sources = ["receiver_usage_ledger"],
                    CostByCurrency = [Cost("USD", "0.2400", "complete")]
                });
                days.Add(new UsageDashboardDayView
                {
                    DateUnknown = true,
                    InputTokens = Metric(87_200, "estimated", "partial"),
                    OutputTokens = Metric(34_300, "estimated", "partial"),
                    TotalTokens = Metric(121_500, "estimated", "partial"),
                    TurnCount = 18,
                    RunCount = 9,
                    Completeness = "partial",
                    MissingDimensions = ["date", "cost"],
                    Sources = ["run_telemetry"],
                    CostByCurrency = []
                });
            }

            return new UsageDashboardView
            {
                TeamId = TeamId,
                From = query.From,
                To = query.To,
                GeneratedAt = now,
                TokenBasis = "receiver_usage_ledger (UTC)",
                DateBasis = "UTC 自然日",
                CostBasis = "按接入端配置单价与币种分别统计（不跨币种换算）",
                InputTokens = Metric(332_200, "reported", "partial"),
                OutputTokens = Metric(127_300, "reported", "partial"),
                TotalTokens = Metric(459_500, "reported", "partial"),
                TurnCount = 53,
                RunCount = 24,
                Completeness = "partial",
                MissingDimensions = ["cost"],
                Sources = ["receiver_usage_ledger", "run_telemetry"],
                CacheHits = new UsageCacheHitSummary
                {
                    HitRate = 240_000d / 332_200d,
                    InputTokens = "332200",
                    CachedInputTokens = "240000",
                    SampleCount = 42,
                    RecordCount = 54,
                    EstimatedSampleCount = 6,
                    Quality = "estimated",
                    Completeness = "partial",
                    Sources = ["receiver_usage_ledger", "run_telemetry"],
                    EstimatedSources = ["run_telemetry"]
                },
                CostByCurrency = [Cost("USD", "4.8200", "partial"), Cost("CNY", "18.5000", "complete")],
                LifetimeCostByCurrency = lifetime,
                Friends = friends,
                ByModel = models,
                ByDay = FilterSyntheticDays && query.From is { } start && query.To is { } end
                    ? days.Where(d => d.Date >= DateOnly.FromDateTime(start.UtcDateTime) && d.Date < DateOnly.FromDateTime(end.UtcDateTime)).ToList()
                    : days,
                Performance = new UsageDashboardPerformanceView
                {
                    AverageTurnDurationMs = 2450,
                    TurnDurationSampleCount = 12,
                    AverageRunDurationMs = 8200,
                    RunDurationSampleCount = 3,
                    OutputThroughput =
                    [
                        new UsageDashboardThroughputView
                        {
                            Scope = "turn",
                            TimingBasis = "wall_clock",
                            TokenBasis = "output_tokens",
                            TokensPerSecond = 0,
                            SampleCount = 2,
                            Quality = "reported"
                        }
                    ]
                },
                Notes = ["存在部分缺失单价或未归属模型记录，估算金额不含缺失部分。"]
            };
        }

        public static UsageMetricSummary Metric(long? val, string quality, string completeness) => new()
        {
            Value = val,
            Quality = quality,
            Completeness = completeness
        };

        public static UsageDashboardCostSummary Cost(string currency, string amount, string completeness) => new()
        {
            Currency = currency,
            Amount = amount,
            Quality = "estimated",
            Completeness = completeness,
            Source = "receiver.configured_prices",
            UpdatedAt = DateTimeOffset.UtcNow
        };

        private Task<RequestUsageView> HandleRequestUsageQuery(RequestUsageQuery query)
        {
            if (CustomRequestQueryHandler?.Invoke(query) is { } customTask)
                return customTask;
            return Task.FromResult(QueryRequestUsage(query));
        }

        public RequestUsageView QueryRequestUsage(RequestUsageQuery query, int? limitOverride = null)
        {
            RequestQueriesCount++;
            LastRequestQuery = query;
            var now = DateTimeOffset.UtcNow;

            if (ForceEmptyRequestsResponse)
            {
                return new RequestUsageView
                {
                    TeamId = TeamId,
                    GeneratedAt = now,
                    Coverage = "partial",
                    Totals = EmptyRequestTotals(),
                    Friends = [],
                    ByModel = [],
                    ByDay = [],
                    Rows = [],
                    Offset = query.Offset,
                    Limit = limitOverride ?? query.Limit,
                    UnknownDatesExcluded = 0
                };
            }

            var claudeTotals = new RequestUsageTotals
            {
                CacheHits = new UsageCacheHitSummary
                {
                    HitRate = null,
                    InputTokens = null,
                    CachedInputTokens = null,
                    SampleCount = 0,
                    RecordCount = 1,
                    EstimatedSampleCount = 0,
                    Quality = "unknown",
                    Completeness = "unknown",
                    Sources = [],
                    EstimatedSources = []
                },
                RequestCount = 1,
                InputTokens = Metric(1_800, "reported", "complete"),
                OutputTokens = Metric(640, "reported", "complete"),
                TotalTokens = Metric(2_440, "reported", "complete"),
                CostByCurrency = [],
                AverageDurationMs = null,
                DurationSampleCount = 0,
                AverageTtftMs = null,
                TtftSampleCount = 0,
                StatusCounts = new Dictionary<string, int> { ["succeeded"] = 1 },
                HttpStatusCounts = new Dictionary<string, int>()
            };

            var acpTotals = new RequestUsageTotals
            {
                CacheHits = new UsageCacheHitSummary
                {
                    HitRate = 1_440d / 3_100d,
                    InputTokens = "3100",
                    CachedInputTokens = "1440",
                    SampleCount = 2,
                    RecordCount = 2,
                    EstimatedSampleCount = 1,
                    Quality = "estimated",
                    Completeness = "complete",
                    Sources = ["receiver_request_usage"],
                    EstimatedSources = ["receiver_request_usage"]
                },
                RequestCount = 2,
                InputTokens = Metric(3_100, "reported", "complete"),
                OutputTokens = Metric(920, "reported", "complete"),
                TotalTokens = Metric(4_020, "reported", "complete"),
                CostByCurrency = [Cost("USD", "0.0420", "partial")],
                AverageDurationMs = 1250,
                DurationSampleCount = 1,
                AverageTtftMs = 320,
                TtftSampleCount = 1,
                StatusCounts = new Dictionary<string, int> { ["succeeded"] = 1, ["unknown"] = 1 },
                HttpStatusCounts = new Dictionary<string, int> { ["200"] = 1 }
            };

            var combinedTotals = new RequestUsageTotals
            {
                CacheHits = new UsageCacheHitSummary
                {
                    HitRate = 1_440d / 3_100d,
                    InputTokens = "3100",
                    CachedInputTokens = "1440",
                    SampleCount = 2,
                    RecordCount = 3,
                    EstimatedSampleCount = 1,
                    Quality = "estimated",
                    Completeness = "partial",
                    Sources = ["receiver_request_usage"],
                    EstimatedSources = ["receiver_request_usage"]
                },
                RequestCount = 3,
                InputTokens = Metric(4_900, "reported", "complete"),
                OutputTokens = Metric(1_560, "reported", "complete"),
                TotalTokens = Metric(6_460, "reported", "complete"),
                CostByCurrency = [Cost("USD", "0.0420", "partial")],
                AverageDurationMs = 1250,
                DurationSampleCount = 1,
                AverageTtftMs = 320,
                TtftSampleCount = 1,
                StatusCounts = new Dictionary<string, int> { ["succeeded"] = 2, ["unknown"] = 1 },
                HttpStatusCounts = new Dictionary<string, int> { ["200"] = 1 }
            };

            var allRows = new List<RequestUsageRow>
            {
                new()
                {
                    ConnectorId = Guid.NewGuid(),
                    AgentId = FriendAId,
                    SourceAgentId = FriendAId,
                    ProjectId = Guid.NewGuid(),
                    MembershipId = Guid.NewGuid(),
                    Entry = new ReceiverRequestUsageEntry
                    {
                        RequestId = "req-claude-001",
                        EntryId = "turn-001",
                        RequestKey = "k-001",
                        Revision = 1,
                        Source = "claude.sdk.assistant_message",
                        Model = new ReceiverUsageModel { Provider = "anthropic", ModelId = "claude-sonnet-4-5" },
                        OccurredAt = now.AddMinutes(-4),
                        ObservedAt = now.AddMinutes(-4),
                        Status = "succeeded",
                        Usage = new ReceiverRuntimeUsage
                        {
                            Coverage = "self",
                            InputTokens = new CounterValue { Value = 1_800, Quality = MetricQuality.Reported },
                            OutputTokens = new CounterValue { Value = 640, Quality = MetricQuality.Reported },
                            CachedInputTokens = new CounterValue { Value = null, Quality = MetricQuality.Unknown },
                            CacheWriteInputTokens = new CounterValue { Value = 500, Quality = MetricQuality.Reported },
                            ReasoningOutputTokens = new CounterValue { Value = null, Quality = MetricQuality.Unknown }
                        },
                        DurationMs = null,
                        TtftMs = null,
                        HttpStatus = null,
                        Cost = null
                    }
                },
                new()
                {
                    ConnectorId = Guid.NewGuid(),
                    AgentId = FriendBId,
                    SourceAgentId = FriendBId,
                    ProjectId = Guid.NewGuid(),
                    MembershipId = Guid.NewGuid(),
                    Entry = new ReceiverRequestUsageEntry
                    {
                        RequestId = "req-acp-002",
                        EntryId = "turn-002",
                        RequestKey = "k-002",
                        Revision = 1,
                        Source = "acp.request",
                        Model = new ReceiverUsageModel { Provider = "openai", ModelId = "gpt-5.4" },
                        StartedAt = now.AddMinutes(-9),
                        OccurredAt = now.AddMinutes(-8),
                        ObservedAt = now.AddMinutes(-8),
                        Status = "succeeded",
                        Usage = new ReceiverRuntimeUsage
                        {
                            Coverage = "self",
                            InputTokens = new CounterValue { Value = 2_100, Quality = MetricQuality.Reported },
                            OutputTokens = new CounterValue { Value = 620, Quality = MetricQuality.Reported },
                            CachedInputTokens = new CounterValue { Value = 1_440, Quality = MetricQuality.Reported },
                            ReasoningOutputTokens = new CounterValue { Value = null, Quality = MetricQuality.Unknown }
                        },
                        DurationMs = new CounterValue { Value = 1_250, Quality = MetricQuality.Reported },
                        TtftMs = new CounterValue { Value = 320, Quality = MetricQuality.Reported },
                        HttpStatus = new CounterValue { Value = 200, Quality = MetricQuality.Reported },
                        Cost = new ReceiverCostEstimate
                        {
                            Amounts = [new ReceiverCostAmount { Currency = "USD", Amount = "0.0420" }],
                            Quality = "estimated",
                            Completeness = "partial",
                            Source = "receiver.configured_prices"
                        }
                    }
                },
                new()
                {
                    ConnectorId = Guid.NewGuid(),
                    AgentId = FriendBId,
                    SourceAgentId = FriendBId,
                    ProjectId = Guid.NewGuid(),
                    MembershipId = Guid.NewGuid(),
                    Entry = new ReceiverRequestUsageEntry
                    {
                        RequestId = "req-est-003",
                        EntryId = "turn-003",
                        RequestKey = "k-003",
                        Revision = 1,
                        Source = "acp.stream",
                        Model = new ReceiverUsageModel { Provider = "openai", ModelId = "gpt-5.4" },
                        OccurredAt = now.AddMinutes(-15),
                        ObservedAt = now.AddMinutes(-15),
                        Status = "unknown",
                        Usage = new ReceiverRuntimeUsage
                        {
                            Coverage = "self",
                            InputTokens = new CounterValue { Value = 1_000, Quality = MetricQuality.Estimated },
                            OutputTokens = new CounterValue { Value = 300, Quality = MetricQuality.Estimated },
                            CachedInputTokens = new CounterValue { Value = 0, Quality = MetricQuality.Estimated },
                            ReasoningOutputTokens = new CounterValue { Value = null, Quality = MetricQuality.Unknown }
                        },
                        DurationMs = new CounterValue { Value = 500, Quality = MetricQuality.Estimated },
                        TtftMs = new CounterValue { Value = 180, Quality = MetricQuality.Estimated },
                        HttpStatus = new CounterValue { Value = 200, Quality = MetricQuality.Estimated },
                        Cost = null
                    }
                }
            };

            var effectiveLimit = Math.Max(1, limitOverride ?? query.Limit);
            var pagedRows = allRows.Skip(query.Offset).Take(effectiveLimit).ToArray();

            return new RequestUsageView
            {
                TeamId = TeamId,
                GeneratedAt = now,
                Coverage = "partial",
                Totals = combinedTotals,
                Friends =
                [
                    new RequestUsageGroup { AgentId = FriendAId, Name = "小岚", Totals = claudeTotals },
                    new RequestUsageGroup { AgentId = FriendBId, Name = "阿澈", Totals = acpTotals }
                ],
                ByModel =
                [
                    new RequestUsageGroup { Provider = "anthropic", ModelId = "claude-sonnet-4-5", Totals = claudeTotals },
                    new RequestUsageGroup { Provider = "openai", ModelId = "gpt-5.4", Totals = acpTotals }
                ],
                ByDay =
                [
                    new RequestUsageGroup { Date = DateOnly.FromDateTime(now.UtcDateTime), Totals = combinedTotals }
                ],
                Rows = pagedRows,
                Offset = query.Offset,
                Limit = effectiveLimit,
                UnknownDatesExcluded = 2
            };
        }

        private static RequestUsageTotals EmptyRequestTotals() => new()
        {
            RequestCount = 0,
            InputTokens = Metric(null, "unknown", "unknown"),
            OutputTokens = Metric(null, "unknown", "unknown"),
            TotalTokens = Metric(null, "unknown", "unknown"),
            CostByCurrency = [],
            AverageDurationMs = null,
            DurationSampleCount = 0,
            AverageTtftMs = null,
            TtftSampleCount = 0,
            StatusCounts = new Dictionary<string, int>(),
            HttpStatusCounts = new Dictionary<string, int>()
        };
    }

    private static void VerifyRequestUsageTab(UsageHub hub, FixedExchangeRateProvider fixedRates, string? screenshots)
    {
        var reqVm = new UsageDashboardViewModel(hub.Gateway, () => hub.TeamId, fixedRates, requestUsageEnabled: true);
        var window = new UsageDashboardWindow(reqVm)
        {
            ShowActivated = false,
            ShowInTaskbar = false,
            Width = 1120,
            Height = 860
        };
        var originalChoice = AppLocalization.Current.Choice;
        window.Show();
        try
        {
            WaitFor(() => reqVm.HasLoadedView && !reqVm.IsLoading, "Turn dashboard initial load before Requests tab");
            var turnSummaryBefore = reqVm.SummaryTotalTokens.PrimaryText;

            var requestsTabButton = (RadioButton)window.FindName("RequestsTabButton");
            Assert(reqVm.IsRequestUsageEnabled && requestsTabButton is not null && requestsTabButton.IsVisible, "RequestsTabButton missing from explicitly enabled UsageDashboardWindow");

            reqVm.IsRequestsTab = true;
            WaitFor(() => reqVm.HasRequestLoadedView && !reqVm.IsRequestsLoading, "Request usage initial load");
            Drain();

            // 1. Verify strict separation from turn totals & partial honesty notices + model merge with existing turn models
            Assert(reqVm.SummaryTotalTokens.PrimaryText == turnSummaryBefore,
                "Request tab mutated Turn summary totals");
            Assert(reqVm.ModelOptions.Any(o => o.Provider == "openai" && o.ModelId == "gpt-5")
                && reqVm.ModelOptions.Any(o => o.Provider == "anthropic" && o.ModelId == "claude-sonnet-4-6")
                && reqVm.ModelOptions.Any(o => o.Provider == "anthropic" && o.ModelId == "claude-sonnet-4-5")
                && reqVm.ModelOptions.Any(o => o.Provider == "openai" && o.ModelId == "gpt-5.4"),
                "Requests load with non-empty turn models failed to preserve turn models or merge request models");
            Assert(reqVm.ShowRequestPartialNotice
                && reqVm.RequestCoverageBadge == Loc.T("Usage.Requests.CoveragePartialBadge")
                && reqVm.HasUnknownDatesExcluded
                && reqVm.UnknownDatesExcludedText.Contains("2", StringComparison.Ordinal),
                "Partial coverage notice or UnknownDatesExcluded badge missing on Requests tab");

            Assert(reqVm.RequestCacheRead.PrimaryText == "≈1.44k"
                && reqVm.RequestCacheRead.StateBadge == "部分配对"
                && reqVm.RequestCacheRead.SubtitleText == "已配对 2/3 条 · 非全量"
                && !reqVm.RequestCacheRead.PrimaryText.Contains('%')
                && !reqVm.RequestCacheRead.SubtitleText.Contains('%')
                && !reqVm.RequestCacheRead.TooltipText.Contains('%')
                && reqVm.RequestCacheRead.TooltipText.Contains("对应已配对输入：3,100 tokens", StringComparison.Ordinal)
                && reqVm.RequestCacheRead.TooltipText.Contains("不代表全部请求全量", StringComparison.Ordinal),
                $"Request cache-read KPI mismatch: '{reqVm.RequestCacheRead.PrimaryText}' / '{reqVm.RequestCacheRead.StateBadge}' / '{reqVm.RequestCacheRead.SubtitleText}'");

            // 2. Verify strict per-row honesty (Claude nulls -> '—', non-Reported HTTP/Unknown Duration -> '—', Reported ACP -> converted)
            Assert(reqVm.RequestRows.Count == 3, $"Expected 3 request rows, got {reqVm.RequestRows.Count}");
            var claudeRow = reqVm.RequestRows[0];
            Assert(claudeRow.CostText == "—"
                && claudeRow.DurationText == "—"
                && claudeRow.TtftText == "—"
                && claudeRow.HttpStatusText == "—"
                && claudeRow.CacheReadText == "—"
                && claudeRow.CacheReadTooltip.Contains("写入缓存：500 tokens", StringComparison.Ordinal),
                $"Claude missing cost/duration/ttft/http/cached must render '—', got cost='{claudeRow.CostText}', dur='{claudeRow.DurationText}', ttft='{claudeRow.TtftText}', http='{claudeRow.HttpStatusText}', cache='{claudeRow.CacheReadText}'");

            var acpRow = reqVm.RequestRows[1];
            Assert(acpRow.DurationText == "1.25 s"
                && acpRow.TtftText == "320 ms"
                && acpRow.HttpStatusText == "200"
                && acpRow.CacheReadText == "1.44k"
                && !acpRow.CacheReadTooltip.Contains('%')
                && acpRow.CostText.StartsWith("CNY", StringComparison.Ordinal),
                $"ACP reported request metrics mismatch: dur='{acpRow.DurationText}', ttft='{acpRow.TtftText}', http='{acpRow.HttpStatusText}', cache='{acpRow.CacheReadText}', cost='{acpRow.CostText}'");

            var nonReportedRow = reqVm.RequestRows[2];
            Assert(nonReportedRow.HttpStatusText == "—"
                && nonReportedRow.DurationText == "—"
                && nonReportedRow.TtftText == "—"
                && nonReportedRow.CacheReadText == "≈0"
                && !nonReportedRow.CacheReadTooltip.Contains('%')
                && nonReportedRow.TotalTokensText.StartsWith("≈", StringComparison.Ordinal),
                $"Estimated HTTP/duration/TTFT or zero cached tokens mismatch: http='{nonReportedRow.HttpStatusText}', dur='{nonReportedRow.DurationText}', ttft='{nonReportedRow.TtftText}', cache='{nonReportedRow.CacheReadText}', tok='{nonReportedRow.TotalTokensText}'");

            // 3. Screenshot default wide rows (Light/Dark/HighContrast), ByModel aggregate, and 460px narrow 2x2+1 KPI + compact columns
            SetPalette("Light");
            Drain();
            if (screenshots is not null)
                SaveWindow(window, screenshots, "usage-dashboard-requests-light.png");

            SetPalette("Dark");
            Drain();
            if (screenshots is not null)
                SaveWindow(window, screenshots, "usage-dashboard-requests-dark.png");

            SetPalette("HighContrast");
            Drain();
            if (screenshots is not null)
                SaveWindow(window, screenshots, "usage-dashboard-requests-highcontrast.png");

            SetPalette("Light");
            Drain();

            reqVm.IsRequestModelsSubView = true;
            Drain();
            Assert(reqVm.ShowRequestGroupTable && reqVm.RequestGroupRows.Count == 2,
                "ByModel request aggregate view did not populate 2 models");
            var claudeGroup = reqVm.RequestGroupRows.Single(g => g.Name.Contains("claude-sonnet-4-5", StringComparison.Ordinal));
            var gptGroup = reqVm.RequestGroupRows.Single(g => g.Name.Contains("gpt-5.4", StringComparison.Ordinal));
            Assert(claudeGroup.AvgDurationText == "—" && claudeGroup.AvgTtftText == "—" && claudeGroup.CostText == "—" && claudeGroup.CacheReadText == "—",
                $"ByModel aggregate with 0 latency samples, no cost, and 0 paired cache must stay '—', got cache='{claudeGroup.CacheReadText}'");
            Assert(gptGroup.CacheReadText == "≈1.44k" && !gptGroup.CacheReadTooltip.Contains('%'),
                $"ByModel aggregate cache-read tokens mismatch: '{gptGroup.CacheReadText}'");
            if (screenshots is not null)
                SaveWindow(window, screenshots, "usage-dashboard-requests-bymodel.png");

            var probeRequestsHost = (UsageDashboardRequestsView)window.FindName("RequestsViewHost");
            ((RadioButton)probeRequestsHost.FindName("ReqScopeFriends")).IsChecked = true;
            Drain();
            Assert(reqVm.ShowRequestGroupTable && reqVm.RequestGroupRows.Count == 2,
                "ByFriend request aggregate view did not populate 2 friends");
            if (screenshots is not null)
                SaveWindow(window, screenshots, "usage-dashboard-requests-byfriend.png");
            ((RadioButton)probeRequestsHost.FindName("ReqScopeDays")).IsChecked = true;
            Drain();
            Assert(reqVm.ShowRequestGroupTable && reqVm.RequestGroupRows.Count >= 1,
                "ByDay request aggregate view did not populate day rows");
            if (screenshots is not null)
                SaveWindow(window, screenshots, "usage-dashboard-requests-byday.png");

            reqVm.IsRequestRowsSubView = true;
            Drain();
            window.Width = 460;
            window.Height = 760;
            Drain();
            var requestsHost = (UsageDashboardRequestsView)window.FindName("RequestsViewHost");
            var toggleCols = (Button)requestsHost.FindName("ToggleExtraReqColumnsButton");
            var reqCacheReadCol = (DataGridColumn)requestsHost.FindName("ReqCacheReadColumn");
            var groupCacheReadCol = (DataGridColumn)requestsHost.FindName("GroupCacheReadColumn");
            Assert(toggleCols.IsVisible && reqCacheReadCol.Visibility == Visibility.Collapsed && groupCacheReadCol.Visibility == Visibility.Collapsed,
                "460px narrow Requests view did not collapse extra cache column or reveal expand button");
            toggleCols.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();
            Assert(reqCacheReadCol.Visibility == Visibility.Visible && groupCacheReadCol.Visibility == Visibility.Visible,
                "Clicking ToggleExtraReqColumnsButton did not expand request/group cache-read columns");
            if (screenshots is not null)
                SaveWindow(window, screenshots, "usage-dashboard-requests-narrow-expanded.png");
            toggleCols.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();
            if (screenshots is not null)
                SaveWindow(window, screenshots, "usage-dashboard-requests-narrow.png");

            window.Width = 1120;
            window.Height = 860;
            Drain();
            Assert(reqCacheReadCol.Visibility == Visibility.Visible && groupCacheReadCol.Visibility == Visibility.Visible,
                "Wide Requests view must show request and group cache-read columns");

            // 4. Verify EnUs localization contains zero CJK text
            AppLocalization.Current.Apply(LanguageChoice.EnUs);
            Drain();
            Assert(reqVm.RequestCoverageBadge == "Partial coverage"
                && reqVm.RequestCacheRead.PrimaryText == "≈1.44k"
                && reqVm.RequestCacheRead.StateBadge == "Partial paired"
                && reqVm.RequestCacheRead.SubtitleText == "2/3 paired · not all"
                && !System.Text.RegularExpressions.Regex.IsMatch(reqVm.RequestCacheRead.TooltipText, @"[\u4e00-\u9fff]")
                && !System.Text.RegularExpressions.Regex.IsMatch(requestsTabButton!.Content?.ToString() ?? string.Empty, @"[\u4e00-\u9fff]"),
                "EnUs Requests tab still had CJK text");
            AppLocalization.Current.Apply(LanguageChoice.ZhCn);
            Drain();

            // 5. Verify pagination keeps Totals / Friends / ByModel / ByDay invariant across pages
            hub.CustomRequestQueryHandler = q => Task.FromResult(hub.QueryRequestUsage(q, limitOverride: 2));
            Pump(reqVm.RefreshRequestsAsync(resetOffset: true));
            Assert(reqVm.RequestRows.Count == 2
                && !reqVm.CanGoPreviousRequestPage
                && reqVm.CanGoNextRequestPage
                && reqVm.RequestPageStatusText.Contains("1–2", StringComparison.Ordinal)
                && reqVm.RequestCountText == "3"
                && reqVm.RequestCacheRead.PrimaryText == "≈1.44k",
                $"Page 1 pagination state mismatch: count={reqVm.RequestRows.Count}, next={reqVm.CanGoNextRequestPage}, text='{reqVm.RequestPageStatusText}', cache='{reqVm.RequestCacheRead.PrimaryText}'");
            var paginationHost = (UsageDashboardRequestsView)window.FindName("RequestsViewHost");
            var prevPageButton = (Button)paginationHost.FindName("PrevRequestsPageButton");
            var nextPageButton = (Button)paginationHost.FindName("NextRequestsPageButton");
            Assert(!prevPageButton.IsEnabled && nextPageButton.IsEnabled, "pagination buttons did not follow page 1 command state");
            ((IInvokeProvider)new ButtonAutomationPeer(nextPageButton).GetPattern(PatternInterface.Invoke)).Invoke();
            WaitFor(() => !reqVm.IsRequestsLoading && reqVm.RequestRows.Count == 1, "Request pagination page 2");
            Assert(reqVm.CanGoPreviousRequestPage
                && !reqVm.CanGoNextRequestPage
                && reqVm.RequestCountText == "3"
                && reqVm.RequestCacheRead.PrimaryText == "≈1.44k"
                && reqVm.RequestPageStatusText.Contains("3–3", StringComparison.Ordinal),
                $"Page 2 pagination mismatch: prev={reqVm.CanGoPreviousRequestPage}, next={reqVm.CanGoNextRequestPage}, total='{reqVm.RequestCountText}', cache='{reqVm.RequestCacheRead.PrimaryText}'");
            Assert(prevPageButton.IsEnabled && !nextPageButton.IsEnabled, "pagination buttons did not follow page 2 command state");
            ((IInvokeProvider)new ButtonAutomationPeer(prevPageButton).GetPattern(PatternInterface.Invoke)).Invoke();
            WaitFor(() => !reqVm.IsRequestsLoading && reqVm.RequestRows.Count == 2, "Request pagination back to page 1");
            hub.CustomRequestQueryHandler = null;

            // 6. Verify empty request view never equates to 0 API calls + zero-sample latency/cache shows '—'
            hub.ForceEmptyRequestsResponse = true;
            Pump(reqVm.RefreshRequestsAsync(resetOffset: true));
            Assert(reqVm.ShowRequestEmptyState
                && reqVm.RequestLatencyPrimaryText == "—"
                && reqVm.RequestCacheRead.PrimaryText == "—"
                && reqVm.RequestLatencySubtitle.Contains("未知（0 样本）", StringComparison.Ordinal),
                $"Empty request view state mismatch: empty={reqVm.ShowRequestEmptyState}, lat='{reqVm.RequestLatencyPrimaryText}', cache='{reqVm.RequestCacheRead.PrimaryText}', sub='{reqVm.RequestLatencySubtitle}'");
            Drain();
            var emptyRequestsHost = (UsageDashboardRequestsView)window.FindName("RequestsViewHost");
            var emptyStateCard = (FrameworkElement)emptyRequestsHost.FindName("RequestEmptyStateCard");
            var requestContentGrid = (FrameworkElement)emptyRequestsHost.FindName("RequestContentGrid");
            Assert(emptyStateCard.IsVisible && !requestContentGrid.IsVisible,
                "Empty-state card did not become visible after request loading ended");
            if (screenshots is not null)
                SaveWindow(window, screenshots, "usage-dashboard-requests-empty.png");
            hub.ForceEmptyRequestsResponse = false;

            // Verify loading start/end re-notifies ShowRequestEmptyState / HasRequestDataContent while in flight.
            var loadGate = new TaskCompletionSource<RequestUsageView>(TaskCreationOptions.RunContinuationsAsynchronously);
            hub.CustomRequestQueryHandler = _ => loadGate.Task;
            var gatedLoad = reqVm.RefreshRequestsAsync(resetOffset: true);
            Drain();
            Assert(reqVm.IsRequestsLoading && !reqVm.ShowRequestEmptyState && !reqVm.HasRequestDataContent
                && emptyStateCard.Visibility != Visibility.Visible,
                "Request loading start did not hide empty/content states");
            loadGate.SetResult(hub.QueryRequestUsage(new RequestUsageQuery { Offset = 0, Limit = 50 }));
            Pump(gatedLoad);
            Drain();
            Assert(!reqVm.IsRequestsLoading && reqVm.HasRequestDataContent
                && !reqVm.ShowRequestEmptyState && requestContentGrid.IsVisible && !emptyStateCard.IsVisible,
                "Request loading end did not restore loaded content state");
            hub.CustomRequestQueryHandler = null;

            // 7. Verify Legacy Hub (!SupportsRequestUsage in meta) skips RPC & enters IsRequestUsageUnsupported
            var callsBeforeLegacy = hub.RequestQueriesCount;
            var legacyVm = new UsageDashboardViewModel(hub.LegacyMetaGateway, () => hub.TeamId, fixedRates, requestUsageEnabled: true);
            Pump(legacyVm.EnsureLoadedAsync());
            legacyVm.IsRequestsTab = true;
            WaitFor(() => legacyVm.IsRequestUsageUnsupported && !legacyVm.IsRequestsLoading, "Legacy Hub meta unsupported Requests view");
            Assert(hub.RequestQueriesCount == callsBeforeLegacy,
                "Legacy Hub without meta receiver_request_usage must not call GetRequestUsageAsync");
            Assert(legacyVm.HasLoadedView && !legacyVm.IsUnsupported,
                "Legacy Hub unsupported Requests view must leave Overview/Turn view intact");
            var legacyWindow = new UsageDashboardWindow(legacyVm) { ShowActivated = false, ShowInTaskbar = false, Width = 1120, Height = 860 };
            legacyWindow.Show();
            try
            {
                Drain();
                WaitFor(() => !legacyVm.IsRequestsLoading, "Legacy Requests window render");
                var legacyRequestsHost = (UsageDashboardRequestsView)legacyWindow.FindName("RequestsViewHost");
                var unsupportedCard = (FrameworkElement)legacyRequestsHost.FindName("RequestUnsupportedBanner");
                var legacyEmptyCard = (FrameworkElement)legacyRequestsHost.FindName("RequestEmptyStateCard");
                Assert(unsupportedCard.IsVisible && !legacyEmptyCard.IsVisible,
                    "Legacy service did not show the dedicated unsupported state card");
                if (screenshots is not null)
                    SaveWindow(legacyWindow, screenshots, "usage-dashboard-requests-unsupported.png");
            }
            finally
            {
                legacyWindow.Close();
                Drain();
            }

            // 8. Verify NotSupportedException from server also enters IsRequestUsageUnsupported cleanly
            var errVm = new UsageDashboardViewModel(hub.UnsupportedGateway, () => hub.TeamId, fixedRates, requestUsageEnabled: true);
            Pump(errVm.EnsureLoadedAsync());
            errVm.IsRequestsTab = true;
            WaitFor(() => errVm.IsRequestUsageUnsupported && !errVm.IsRequestsLoading, "NotSupportedException Requests view");

            // 9. Verify C06 honesty boundaries:
            //    - Time column strictly uses occurred_at ('—' when unknown, explicit sources in tooltip)
            //    - Duration/TTFT strictly require Reported quality (Estimated/Unknown/negative -> '—', never '≈')
            //    - RequestHasSplit hides bar when one side unknown, Completeness != complete, or zero total
            var undatedStart = new DateTimeOffset(2026, 12, 10, 14, 1, 2, TimeSpan.Zero);
            var undatedObs = new DateTimeOffset(2026, 12, 10, 14, 2, 3, TimeSpan.Zero);
            RequestUsageTotals MakeEdgeTotals(UsageMetricSummary inTok, UsageMetricSummary outTok, UsageMetricSummary totTok) => new()
            {
                RequestCount = 2,
                InputTokens = inTok,
                OutputTokens = outTok,
                TotalTokens = totTok,
                CostByCurrency = [],
                AverageDurationMs = null,
                DurationSampleCount = 0,
                AverageTtftMs = null,
                TtftSampleCount = 0,
                StatusCounts = new Dictionary<string, int> { ["unknown"] = 2 },
                HttpStatusCounts = new Dictionary<string, int>()
            };
            RequestUsageRow MakeEdgeRow(string requestId, DateTimeOffset? occurredAt, DateTimeOffset? startedAt, DateTimeOffset observedAt, CounterValue? dur, CounterValue? ttft, CounterValue? cached = null) => new()
            {
                ConnectorId = Guid.NewGuid(),
                AgentId = hub.FriendAId,
                SourceAgentId = hub.FriendAId,
                ProjectId = Guid.NewGuid(),
                MembershipId = Guid.NewGuid(),
                Entry = new ReceiverRequestUsageEntry
                {
                    RequestId = requestId,
                    EntryId = "turn-edge",
                    RequestKey = "k-edge-" + requestId,
                    Revision = 1,
                    Source = "acp.stream",
                    Model = new ReceiverUsageModel { Provider = "openai", ModelId = "gpt-5.4" },
                    StartedAt = startedAt,
                    OccurredAt = occurredAt,
                    ObservedAt = observedAt,
                    Status = "unknown",
                    Usage = new ReceiverRuntimeUsage
                    {
                        Coverage = "self",
                        InputTokens = new CounterValue { Value = 1_200, Quality = MetricQuality.Reported },
                        OutputTokens = new CounterValue { Value = null, Quality = MetricQuality.Unknown },
                        CachedInputTokens = cached ?? new CounterValue { Value = null, Quality = MetricQuality.Unknown },
                        ReasoningOutputTokens = new CounterValue { Value = null, Quality = MetricQuality.Unknown }
                    },
                    DurationMs = dur,
                    TtftMs = ttft,
                    HttpStatus = null,
                    Cost = null
                }
            };
            RequestUsageView MakeEdgeView(RequestUsageTotals totals) => new()
            {
                TeamId = hub.TeamId,
                GeneratedAt = DateTimeOffset.UtcNow,
                Coverage = "partial",
                Totals = totals,
                Friends = [],
                ByModel = [],
                ByDay = [],
                Rows =
                [
                    MakeEdgeRow(
                        "req-undated-est",
                        occurredAt: null,
                        startedAt: undatedStart,
                        observedAt: undatedObs,
                        dur: new CounterValue { Value = 950, Quality = MetricQuality.Estimated },
                        ttft: new CounterValue { Value = 210, Quality = MetricQuality.Estimated }),
                    MakeEdgeRow(
                        "req-notime-neg",
                        occurredAt: null,
                        startedAt: null,
                        observedAt: default,
                        dur: new CounterValue { Value = -10, Quality = MetricQuality.Reported },
                        ttft: new CounterValue { Value = 100, Quality = MetricQuality.Unknown },
                        cached: new CounterValue { Value = 0, Quality = MetricQuality.Reported })
                ],
                Offset = 0,
                Limit = 100,
                UnknownDatesExcluded = 0
            };

            hub.CustomRequestQueryHandler = _ => Task.FromResult(MakeEdgeView(MakeEdgeTotals(
                UsageHub.Metric(2_000, "reported", "complete"),
                UsageHub.Metric(null, "unknown", "unknown"),
                UsageHub.Metric(null, "unknown", "unknown"))));
            Pump(reqVm.RefreshRequestsAsync(resetOffset: true));
            Assert(!reqVm.RequestHasSplit
                && reqVm.RequestTokenBreakdownLine.Contains(Loc.T("Usage.0107"), StringComparison.Ordinal),
                $"One-sided unknown tokens must hide split bar while preserving unknown text: split={reqVm.RequestHasSplit}, line='{reqVm.RequestTokenBreakdownLine}'");
            var undatedRow = reqVm.RequestRows[0];
            Assert(undatedRow.TimeText == "—"
                && undatedRow.TimeTooltip.Contains("occurred_at: 未知", StringComparison.Ordinal)
                && undatedRow.TimeTooltip.Contains("started_at: 2026-12-10 14:01:02 UTC", StringComparison.Ordinal)
                && undatedRow.TimeTooltip.Contains("observed_at: 2026-12-10 14:02:03 UTC", StringComparison.Ordinal),
                $"Undated row leaked fallback time or missed explicit sources: text='{undatedRow.TimeText}', tip='{undatedRow.TimeTooltip}'");
            Assert(undatedRow.DurationText == "—"
                && undatedRow.TtftText == "—"
                && !undatedRow.DurationText.Contains("≈", StringComparison.Ordinal)
                && !undatedRow.TtftText.Contains("≈", StringComparison.Ordinal),
                $"Estimated timing leaked non-dash text: dur='{undatedRow.DurationText}', ttft='{undatedRow.TtftText}'");
            Assert(reqVm.RequestCacheRead.PrimaryText == "—" && reqVm.RequestCacheRead.StateBadge == "未知",
                $"Null CacheHits summary from legacy Hub must show '—', got '{reqVm.RequestCacheRead.PrimaryText}'");
            var noTimeRow = reqVm.RequestRows[1];
            Assert(noTimeRow.TimeText == "—"
                && noTimeRow.TimeTooltip == $"occurred_at: {Loc.T("Update.0057")}"
                && noTimeRow.DurationText == "—"
                && noTimeRow.TtftText == "—"
                && noTimeRow.CacheReadText == "0",
                $"All-null time, negative/unknown timing, or real-0 cached mismatch: time='{noTimeRow.TimeText}', tip='{noTimeRow.TimeTooltip}', dur='{noTimeRow.DurationText}', ttft='{noTimeRow.TtftText}', cache='{noTimeRow.CacheReadText}'");

            hub.CustomRequestQueryHandler = _ => Task.FromResult(MakeEdgeView(MakeEdgeTotals(
                UsageHub.Metric(2_000, "reported", "complete"),
                UsageHub.Metric(600, "reported", "partial"),
                UsageHub.Metric(2_600, "reported", "partial"))));
            Pump(reqVm.RefreshRequestsAsync(resetOffset: true));
            Assert(!reqVm.RequestHasSplit, "Complete-vs-partial token totals must hide RequestHasSplit");

            hub.CustomRequestQueryHandler = _ => Task.FromResult(MakeEdgeView(MakeEdgeTotals(
                UsageHub.Metric(2_000, "reported", "partial"),
                UsageHub.Metric(600, "reported", "partial"),
                UsageHub.Metric(2_600, "reported", "partial"))));
            Pump(reqVm.RefreshRequestsAsync(resetOffset: true));
            Assert(!reqVm.RequestHasSplit, "Both-partial token totals lack guaranteed common scope and must hide RequestHasSplit");

            hub.CustomRequestQueryHandler = _ => Task.FromResult(MakeEdgeView(MakeEdgeTotals(
                UsageHub.Metric(0, "reported", "complete"),
                UsageHub.Metric(0, "reported", "complete"),
                UsageHub.Metric(0, "reported", "complete"))));
            Pump(reqVm.RefreshRequestsAsync(resetOffset: true));
            Assert(!reqVm.RequestHasSplit, "Zero total tokens must hide RequestHasSplit");

            hub.CustomRequestQueryHandler = _ => Task.FromResult(MakeEdgeView(MakeEdgeTotals(
                UsageHub.Metric(4_900, "estimated", "complete"),
                UsageHub.Metric(1_560, "estimated", "complete"),
                UsageHub.Metric(6_460, "estimated", "complete"))));
            Pump(reqVm.RefreshRequestsAsync(resetOffset: true));
            Assert(reqVm.RequestHasSplit, "Comparable complete estimated token pair must allow RequestHasSplit");

            // 10. Verify distinct request models (including same ModelId under different Provider) merge into
            //     non-empty Turn model dropdown when unfiltered, remain selectable by provider+modelId,
            //     and skip re-merging while a model filter is active
            var mergeVm = new UsageDashboardViewModel(hub.Gateway, () => hub.TeamId, fixedRates, requestUsageEnabled: true);
            Pump(mergeVm.EnsureLoadedAsync());
            Assert(mergeVm.ModelOptions.Any(o => o.Provider == "openai" && o.ModelId == "gpt-5")
                && !mergeVm.ModelOptions.Any(o => o.Provider == "openrouter" && o.ModelId == "gpt-5")
                && !mergeVm.ModelOptions.Any(o => o.Provider == "google" && o.ModelId == "gemini-2.5-pro"),
                "Precondition failed: Overview turn models must start non-empty without request-only models");

            var providerCollideTotals = MakeEdgeTotals(
                UsageHub.Metric(1_200, "reported", "complete"),
                UsageHub.Metric(400, "reported", "complete"),
                UsageHub.Metric(1_600, "reported", "complete"));
            RequestUsageQuery? lastMergedReqQuery = null;
            hub.CustomRequestQueryHandler = q =>
            {
                lastMergedReqQuery = q;
                var groups = string.Equals(q.ModelProvider, "openrouter", StringComparison.Ordinal) && string.Equals(q.ModelId, "gpt-5", StringComparison.Ordinal)
                    ? new[]
                    {
                        new RequestUsageGroup { Provider = "openrouter", ModelId = "gpt-5", Totals = providerCollideTotals }
                    }
                    : new[]
                    {
                        new RequestUsageGroup { Provider = "openrouter", ModelId = "gpt-5", Totals = providerCollideTotals },
                        new RequestUsageGroup { Provider = "google", ModelId = "gemini-2.5-pro", Totals = providerCollideTotals }
                    };
                return Task.FromResult(new RequestUsageView
                {
                    TeamId = hub.TeamId,
                    GeneratedAt = DateTimeOffset.UtcNow,
                    Coverage = "partial",
                    Totals = providerCollideTotals,
                    Friends = [],
                    ByModel = groups,
                    ByDay = [],
                    Rows = [],
                    Offset = q.Offset,
                    Limit = q.Limit,
                    UnknownDatesExcluded = 0
                });
            };

            mergeVm.IsRequestsTab = true;
            WaitFor(() => mergeVm.HasRequestLoadedView && !mergeVm.IsRequestsLoading, "Merge distinct request models after non-empty turn load");
            Assert(mergeVm.ModelOptions.Any(o => o.Provider == "openai" && o.ModelId == "gpt-5")
                && mergeVm.ModelOptions.Any(o => o.Provider == "anthropic" && o.ModelId == "claude-sonnet-4-6")
                && mergeVm.ModelOptions.Any(o => o.Provider == "openrouter" && o.ModelId == "gpt-5")
                && mergeVm.ModelOptions.Any(o => o.Provider == "google" && o.ModelId == "gemini-2.5-pro"),
                "Unfiltered request load must merge distinct request models and disambiguate same ModelId by provider while retaining turn models");

            var openRouterGpt5 = mergeVm.ModelOptions.Single(o => o.Provider == "openrouter" && o.ModelId == "gpt-5");
            mergeVm.SelectedModelOption = openRouterGpt5;
            WaitFor(() => !mergeVm.IsRequestsLoading
                && lastMergedReqQuery?.ModelProvider == "openrouter"
                && lastMergedReqQuery?.ModelId == "gpt-5",
                "Select merged request model disambiguated by provider");
            Assert(mergeVm.ModelOptions.Any(o => o.Provider == "google" && o.ModelId == "gemini-2.5-pro")
                && mergeVm.ModelOptions.Any(o => o.Provider == "openai" && o.ModelId == "gpt-5"),
                "Active model filter must preserve unfiltered known model options");

            Pump(mergeVm.SetModelFilterAsync(null, null, null));
            WaitFor(() => !mergeVm.IsRequestsLoading
                && !mergeVm.HasActiveModelFilter
                && lastMergedReqQuery?.ModelId is null
                && lastMergedReqQuery?.ModelProvider is null,
                "Reset model filter on Requests tab");
            hub.CustomRequestQueryHandler = null;
        }
        finally
        {
            hub.CustomRequestQueryHandler = null;
            AppLocalization.Current.Apply(originalChoice);
            SetPalette("Light");
            window.Close();
            Drain();
        }
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var d in Descendants<T>(child)) yield return d;
        }
    }

    private static void SetPalette(string palette)
    {
        var uri = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml");
        var dicts = Application.Current.Resources.MergedDictionaries;
        var existing = dicts.FirstOrDefault(d => d.Source is not null
            && d.Source.OriginalString.Contains("Themes/Palette.", StringComparison.OrdinalIgnoreCase));
        var next = new ResourceDictionary { Source = uri };
        if (existing is not null)
            dicts[dicts.IndexOf(existing)] = next;
        else
            dicts.Add(next);
        Drain();
    }

    private static void SaveWindow(Window window, string folder, string name)
    {
        if (window.ActualWidth < 1 || window.ActualHeight < 1) return;
        Directory.CreateDirectory(folder);
        var dpi = VisualTreeHelper.GetDpi(window);
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(window.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(window.ActualHeight * dpi.DpiScaleY),
            96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name));
        encoder.Save(file);
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void WaitFor(Func<bool> condition, string what, int milliseconds = 6000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new InvalidOperationException("timed out waiting for " + what);
            Drain();
            Thread.Sleep(10);
        }
        Drain();
    }

    private static void Pump(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!task.IsCompleted)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("task did not complete");
            Drain();
            Thread.Sleep(5);
        }
        task.GetAwaiter().GetResult();
        Drain();
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
