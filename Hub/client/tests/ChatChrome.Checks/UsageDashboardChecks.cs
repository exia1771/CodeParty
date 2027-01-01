using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Controls;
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
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -18000, ShowActivated = false,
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

        VerifyPreviewSample(fixedRates, screenshots);
        VerifyLedger(fixedRates, screenshots);
        var vm = new UsageDashboardViewModel(hub.Gateway, () => hub.TeamId, fixedRates);
        var window = new UsageDashboardWindow(vm)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -18000, ShowActivated = false,
            ShowInTaskbar = false
        };
        window.Show();

        try
        {
            WaitFor(() => !vm.IsLoading && vm.HasLoadedView && vm.BarItems.Count == 3, "initial usage dashboard load");
            Drain();

            foreach (var name in new[] { "OverviewTabButton", "TrendsTabButton", "DetailsTabButton", "QuotasTabButton", "RequestsTabButton" })
                Assert(window.FindName(name) is null, $"Legacy page selector {name} is still present");
            var hiddenRequestsView = (UsageDashboardRequestsView)window.FindName("RequestsViewHost");
            Assert(!vm.IsRequestUsageEnabled && !hiddenRequestsView.IsVisible && hub.RequestQueriesCount == 0,
                "The single-page dashboard must not query the request ledger by default");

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
            Assert(vm.LedgerRows.Single(row => row.Name == "阿澈") is { Tokens: 0, CostText: "0.00" }
                && vm.LedgerRows.Single(row => row.Name == "木木") is { Tokens: null, CostText: "—", CacheText: "—" }
                && vm.LedgerRows.Single(row => row.Name == "小岚") is { Model: "—", CacheText: "≈72.2%" },
                "Without per-model rows, the ledger must preserve the friend totals, explicit zero and missing values");
            vm.SortLedger("cost");
            vm.SortLedger("cost");
            Assert(vm.LedgerRows[0].Name == "阿澈" && vm.LedgerRows[^1].Name == "木木",
                "Ascending cost order must leave missing amounts last");
            vm.SortLedger("tokens");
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

            var titleBar = (FrameworkElement)window.FindName("TitleBar");
            Assert(HarnessHub.Client.Behaviors.WindowDrag.GetIsEnabled(titleBar),
                "dedicated TitleBar must enable WindowDrag (drag + double-click maximize)");
            var titleBadge = (FrameworkElement)window.FindName("WindowTitleBadge");
            SecondaryWindowsChecks.AssertCaptionVisuals(titleBar, (ContentControl)titleBadge,
                (FrameworkElement)window.FindName("WindowCaptionButtons"), "用量统计", "BarChart");
            var dateRange = (Button)window.FindName("TimePresetSelector");
            var friendCombo = (ComboBox)window.FindName("FriendSelector");
            var modelCombo = (ComboBox)window.FindName("ModelSelector");
            var currencyCombo = (ComboBox)window.FindName("CurrencySelector");
            Assert(window.FindName("MoreFiltersToggle") is null && window.FindName("RefreshButton") is null
                && window.FindName("IncludeArchivedCheck") is null && !vm.IncludeArchived,
                "Obsolete dashboard actions or archive selector returned");

            var captionButtons = new[] { "MinimizeButton", "MaximizeButton", "CloseButton" }
                .Select(name => (Button)window.FindName(name)).ToArray();
            var filters = new FrameworkElement[] { dateRange, friendCombo, modelCombo, currencyCombo };

            void CheckWideCaption()
            {
                Assert(captionButtons.All(button => Math.Abs(button.ActualHeight - titleBar.ActualHeight) < 1
                    && Math.Abs(button.TranslatePoint(new Point(), titleBar).Y) < 1),
                    "Caption button highlighting must span the entire title bar height");
                var range = (TextBlock)window.FindName("LedgerRangeText");
                var filterPanel = (FrameworkElement)window.FindName("DashboardFilters");
                var overview = (FrameworkElement)window.FindName("OverviewCard");
                Assert(titleBar.IsAncestorOf(range) && range.IsVisible && range.Text == vm.LedgerRange
                    && range.TranslatePoint(new Point(), titleBar).X >= titleBadge.TranslatePoint(new Point(titleBadge.ActualWidth, 0), titleBar).X,
                    "The actual date range must be visible next to the window title");
                Assert(filters.All(filter => filterPanel.IsAncestorOf(filter)) && !titleBar.IsAncestorOf(filterPanel)
                    && Math.Abs(dateRange.TranslatePoint(new Point(), overview).X - 8) < 1
                    && dateRange.TranslatePoint(new Point(), titleBar).Y >= titleBar.ActualHeight + 6,
                    "The filter row must sit below the title and leave room beside the overview border");
                var positions = filters.Select(filter => filter.TranslatePoint(new Point(), titleBar)).ToArray();
                Assert(positions.All(point => Math.Abs(point.Y - positions[0].Y) < 1 && point.Y >= titleBar.ActualHeight)
                    && positions.Select(point => point.X).SequenceEqual(positions.Select(point => point.X).Order()),
                    "The wide dashboard must place the four filters under the caption in reading order");
            }

            CheckWideCaption();
            ((IInvokeProvider)new ButtonAutomationPeer(captionButtons[1]).GetPattern(PatternInterface.Invoke)!).Invoke();
            WaitFor(() => window.WindowState == WindowState.Maximized, "maximize usage window");
            CheckWideCaption();
            ((IInvokeProvider)new ButtonAutomationPeer(captionButtons[1]).GetPattern(PatternInterface.Invoke)!).Invoke();
            WaitFor(() => window.WindowState == WindowState.Normal, "restore usage window");
            var clicks = typeof(MouseButtonEventArgs).GetProperty(nameof(MouseButtonEventArgs.ClickCount),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!;
            foreach (var state in new[] { WindowState.Maximized, WindowState.Normal })
            {
                var doubleClick = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = UIElement.MouseLeftButtonDownEvent,
                    Source = titleBar
                };
                clicks.SetValue(doubleClick, 2);
                titleBar.RaiseEvent(doubleClick);
                WaitFor(() => window.WindowState == state, $"title bar double-click to {state}");
            }


            Assert(dateRange.IsVisible && friendCombo.IsVisible && modelCombo.IsVisible && currencyCombo.IsVisible,
                "The wide dashboard must expose the time, friend, model and currency filters");
            Assert(vm.SummaryRunCountText == "24" && vm.SummaryCacheHitPrimaryText == "≈72.2%"
                && vm.SummaryCacheHitBadge == "部分"
                && vm.SummaryCacheHitSubtitle == "240k / 332k · 42/54 样本"
                && vm.SummaryHasCacheHitBar,
                $"Overview CacheHitKpiCard summary mismatch: primary='{vm.SummaryCacheHitPrimaryText}', badge='{vm.SummaryCacheHitBadge}', sub='{vm.SummaryCacheHitSubtitle}'");
            Assert(vm.SummaryTotalTokenBadge == "部分" && vm.SummaryCostStateBadge == "部分",
                $"KPI short state badges were not unified to '部分' (token='{vm.SummaryTotalTokenBadge}', cost='{vm.SummaryCostStateBadge}')");
            Assert(!vm.HasActiveFilterSummary, "default unfiltered state should keep ActiveFilterBar collapsed");

            Assert(friendABar.RichTooltip is { } barTip
                && barTip.Title == "小岚"
                && barTip.Entries.Any(e => e.Label == "输入" && e.Swatch == HarnessHub.Client.Controls.ChartSwatchRole.Input
                    && e.Value.EndsWith("（部分）", StringComparison.Ordinal) && e.Detail is null)
                && barTip.Entries.Any(e => e.Label == "缓存命中率" && e.Value == "≈72.2%" && e.Swatch == HarnessHub.Client.Controls.ChartSwatchRole.CacheRead)
                && barTip.Entries.Any(e => e.Label == "费用 (CNY)" && e.Value.StartsWith("CNY 50.69", StringComparison.Ordinal)),
                "Ranking row missed structured RichTooltip with legend swatches, cache hit rate, or converted cost");

            Assert(currencyCombo.IsVisible && currencyCombo.Items.Count == 3 && Equals(currencyCombo.SelectedItem, "CNY"),
                "The primary currency selector must show the active currency");
            foreach (var box in new[] { friendCombo, modelCombo, currencyCombo })
                CheckDropdownGap(box);

            currencyCombo.SetCurrentValue(ComboBox.SelectedItemProperty, "USD");
            Drain();
            Assert(vm.HasActiveFilterSummary && vm.ActiveFilterSummaryText.Contains("USD", StringComparison.Ordinal)
                && vm.LedgerTotal?.CostText == "7.59"
                && vm.SummaryCostPrimaryText == "USD 7.59"
                && vm.TableRows.Single(r => r.Name == "小岚").CostText == "7.59"
                && vm.BarItems.Single(b => b.Title == "小岚").CostSummaryText.StartsWith("USD 7.59", StringComparison.Ordinal),
                "Switching to USD did not update the overview and ledger together");
            currencyCombo.SetCurrentValue(ComboBox.SelectedItemProperty, "EUR");
            Drain();
            Assert(vm.SummaryCostPrimaryText == "EUR 6.91" && vm.LedgerTotal?.CostText == "6.91"
                && vm.TableRows.Single(r => r.Name == "小岚").CostText == "6.91",
                "Switching to EUR did not update the overview and ledger together");
            currencyCombo.SetCurrentValue(ComboBox.SelectedItemProperty, "CNY");
            Drain();
            Assert(vm.SummaryCostPrimaryText == "CNY 50.69" && vm.LedgerTotal?.CostText == "50.69",
                "Switching back to CNY did not restore the original amount");

            // Verify active Model ComboBox switching preserves unfiltered options, sends __unknown__, and does NOT re-trigger duplicate queries when ModelOptions replaces.
            Assert(vm.ModelOptions.Count == 4
                && vm.ModelOptions.Any(m => m.DisplayName == "openai / gpt-5")
                && vm.ModelOptions.Any(m => m.DisplayName == "anthropic / claude-sonnet-4-6")
                && vm.ModelOptions.Any(m => m.IsUnknownModel && m.DisplayName == "模型未知"),
                $"ModelSelector options mismatch: [{string.Join(", ", vm.ModelOptions.Select(m => m.DisplayName))}]");

            var queriesBeforeCombo = hub.QueriesCount;
            var gptIndex = vm.ModelOptions.ToList().FindIndex(m => m.ModelId == "gpt-5");
            modelCombo.SetCurrentValue(ComboBox.SelectedIndexProperty, gptIndex);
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
            modelCombo.SetCurrentValue(ComboBox.SelectedIndexProperty, unknownIndex);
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
            modelCombo.SetCurrentValue(ComboBox.SelectedIndexProperty, 0);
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

            Assert(vm.SummaryHasSplit && !vm.HasCompleteSplitPercent && vm.SummaryInputPercentText == "—" && vm.SummaryOutputPercentText == "—",
                "partial split must keep honest '—' percentages while hiding standalone dash labels in UI");

            var unsplitDate = hub.HighlightDay.AddDays(-9);
            var stackedUnsplit = vm.DailyStackedColumns.Single(p => p.Date == unsplitDate);
            Assert(stackedUnsplit.PrimaryValue is null && stackedUnsplit.SecondaryValue is null && stackedUnsplit.HasUnattributedTotal,
                "unsplit total day must not be attributed to Input/Output");
            var oneSideDate = hub.HighlightDay.AddDays(-8);
            var stackedOneSide = vm.DailyStackedColumns.Single(p => p.Date == oneSideDate);
            Assert(stackedOneSide.PrimaryValue == 11_000d && stackedOneSide.SecondaryValue is null,
                "single-side missing stacked point coerced missing Output to 0");

            vm.IsDailyMetricRuns = true;
            Drain();
            Assert(vm.DailyActivityChartTitle == "每日运行"
                && vm.DailyActivityColumns.First(p => p.Date == hub.HighlightDay).PrimaryValue == 10,
                "daily vertical column chart did not switch to daily RunCount");
            vm.IsDailyMetricTurns = true;
            Drain();

            // Clicking a trend / column point drills down to local single-day detail cleanly.
            var peakPoint = vm.TrendPoints.First(p => p.Date == hub.HighlightDay);
            vm.SelectTrendPointCommand.Execute(peakPoint);
            Drain();
            Assert(vm.SelectedDetail is { ScopeBadge: "单日明细" } && vm.SelectedDetail.Title.StartsWith(hub.HighlightDay.ToString("yyyy-MM-dd"), StringComparison.Ordinal),
                "trend chart click did not drill down to selected local day");
            var peakCol = vm.DailyStackedColumns.First(p => p.Date == hub.HighlightDay);
            vm.SelectColumnPointCommand.Execute(peakCol);
            Drain();
            Assert(vm.SelectedDetail is { ScopeBadge: "单日明细" } && vm.SelectedDetail.Title.StartsWith(hub.HighlightDay.ToString("yyyy-MM-dd"), StringComparison.Ordinal),
                "daily column click did not drill down to selected local day");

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

            Assert(vm.TableRows.Count == 3 && vm.TableRows[0].Name == "小岚" && vm.TableRows[^1].Name == "木木",
                "detail table initial descending TotalTokens sort order mismatch");
            vm.ToggleTableSort(UsageTableSortColumn.Cost);
            Drain();
            Assert(vm.TableRows[0].Name == "小岚" && vm.TableRows[1].Name == "阿澈", "detail table descending converted Cost sort failed");
            vm.ToggleTableSort(UsageTableSortColumn.Cost);
            Drain();
            Assert(vm.TableRows[0].Name == "阿澈" && vm.TableRows[1].Name == "小岚", "detail table ascending converted Cost sort failed");
            vm.ToggleTableSort(UsageTableSortColumn.TotalTokens);
            Drain();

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
            Assert(vm.SelectedDetail is { ScopeBadge: "单日明细" } detail
                && detail.Title.StartsWith(hub.HighlightDay.ToString("yyyy-MM-dd"), StringComparison.Ordinal),
                "heatmap day click did not drill down into local day details");

            // 4. Time presets: Today, Last7Days, AllHistory (unbounded + DateUnknown bucket), CustomRange (>366d validation & <=366d query).
            var newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
            var spring = new DateOnly(2026, 3, 8);
            var fall = new DateOnly(2026, 11, 1);
            Assert(UsageDashboardViewModel.UsageDayStart(spring.AddDays(1), newYork) - UsageDashboardViewModel.UsageDayStart(spring, newYork) == TimeSpan.FromHours(23)
                && UsageDashboardViewModel.UsageDayStart(fall.AddDays(1), newYork) - UsageDashboardViewModel.UsageDayStart(fall, newYork) == TimeSpan.FromHours(25),
                "The day query must follow both local midnights on daylight-saving transition days");

            var expectedTodayStart = UsageDashboardViewModel.UsageDayStart(DateOnly.FromDateTime(DateTime.Today), TimeZoneInfo.Local);
            var timestampInsideToday = expectedTodayStart;
            var timestampJustBeforeToday = expectedTodayStart.AddTicks(-1);
            var timestampTomorrowStart = UsageDashboardViewModel.UsageDayStart(DateOnly.FromDateTime(DateTime.Today.AddDays(1)), TimeZoneInfo.Local);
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
            WaitFor(() => !vm.IsLoading && todayBoundaryCalls > 0, "today local boundary reload");
            hub.CustomQueryHandler = null;
            Assert(todayBoundaryQuery is { From: { } todayFrom, To: { } todayTo } && todayBoundaryQuery.TimeZoneId == TimeZoneInfo.Local.Id
                && todayFrom == expectedTodayStart
                && todayTo == timestampTomorrowStart
                && vm.TimeWindowBadge == "今天"
                && !vm.ActiveFilterSummaryText.Contains("今天", StringComparison.Ordinal)
                && vm.SummaryTurnCountText == "1"
                && vm.SummaryRunCountText == "0"
                && vm.SummaryCacheHitPrimaryText == "—"
                && vm.SummaryCacheHitBadge == "未知"
                && !vm.SummaryHasCacheHitBar,
                $"Today local bounds or boundary count mismatch: from={todayBoundaryQuery?.From:O}, to={todayBoundaryQuery?.To:O}, turns='{vm.SummaryTurnCountText}', runs='{vm.SummaryRunCountText}', cache='{vm.SummaryCacheHitPrimaryText}', badge='{vm.TimeWindowBadge}'");

            // Today empty day + interaction with friend & model filters.
            hub.ForceEmptyResponse = true;
            vm.RefreshCommand.Execute(null);
            WaitFor(() => !vm.IsLoading && vm.IsToday && vm.ShowEmptyState, "today local empty state");
            hub.ForceEmptyResponse = false;
            vm.SelectedFriend = vm.FriendOptions.Single(o => o.AgentId == hub.FriendAId);
            WaitFor(() => !vm.IsLoading && hub.LastQuery?.AgentIds?.SequenceEqual([hub.FriendAId]) == true, "today local + friend filter");
            Assert(vm.IsToday && HasCalendarDays(hub.LastQuery, 1),
                "filtering friend dropped Today range");
            var todayModelTarget = vm.ModelOptions.First(o => o.ModelId == "gpt-5");
            vm.SelectedModelOption = todayModelTarget;
            WaitFor(() => !vm.IsLoading && hub.LastQuery?.ModelId == "gpt-5", "today local + friend + model filter");
            Assert(vm.IsToday && hub.LastQuery!.AgentIds?.SequenceEqual([hub.FriendAId]) == true
                && HasCalendarDays(hub.LastQuery, 1),
                "filtering model dropped Today or friend filter");
            vm.ResetFiltersCommand.Execute(null);
            WaitFor(() => !vm.IsLoading && hub.LastQuery?.AgentIds is null && hub.LastQuery?.ModelId is null && vm.IsToday && HasCalendarDays(hub.LastQuery, 1), "reset must keep today selected");

            vm.IsLast7Days = true;
            WaitFor(() => !vm.IsLoading && hub.LastQuery?.From is not null, "last 7 days reload");
            Assert(HasCalendarDays(hub.LastQuery, 7),
                "last 7 days query did not span exact 7 local days");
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

            vm.CustomFromText = "2026-11-15";
            vm.CustomToText = "2026-11-01";
            vm.ApplyCustomRangeCommand.Execute(null);
            Drain();
            Assert(vm.HasValidationError && vm.ValidationError!.Contains("不能早于", StringComparison.Ordinal),
                "invalid custom range was not caught");

            // > 366 days must be proactively blocked with a clear validation message.
            vm.CustomFromText = "2025-11-01";
            vm.CustomToText = "2026-11-20";
            vm.ApplyCustomRangeCommand.Execute(null);
            Drain();
            Assert(vm.HasValidationError && vm.ValidationError!.Contains("366", StringComparison.Ordinal),
                $"custom range > 366 days was not proactively validated (err='{vm.ValidationError}')");

            // <= 366 days (200 days) succeeds and aggregates cleanly by week.
            vm.CustomFromText = "2026-05-05";
            vm.CustomToText = "2026-11-20";
            var callsBeforeCustom = hub.QueriesCount;
            vm.ApplyCustomRangeCommand.Execute(null);
            WaitFor(() => !vm.IsLoading && hub.QueriesCount > callsBeforeCustom && !vm.HasValidationError, "valid 200-day custom query");
            Assert(vm.HeatmapChartWeeks.Count >= 28 && vm.IsTrendAggregatedByWeek
                && vm.ChartRangeTooltip.Contains("2026-05-05 ~ 2026-11-20", StringComparison.Ordinal),
                $"valid 200-day custom charts did not cover expected range: '{vm.ChartRangeTooltip}'");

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

            // Long model names stay selectable and retain the complete identifier.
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
                    CostByCurrency = [UsageHub.Cost("CNY", "0.0037", "complete")],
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
                    CostByCurrency = matchingModel.CostByCurrency,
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
                            ByModel = activeModels,
                            CostByCurrency = matchingModel.CostByCurrency
                        }
                    ],
                    ByModel = activeModels,
                    ByDay = []
                });
            };

            vm.RefreshCommand.Execute(null);
            WaitFor(() => !vm.IsLoading && vm.ModelOptions.Any(o => o.ModelId == longModelId), "long model dashboard reload");
            Drain();
            window.UpdateLayout();
            Drain();

            vm.SelectedModelOption = vm.ModelOptions.Single(o => o.ModelId == longModelId);
            WaitFor(() => !vm.IsLoading && lastLongModelQuery?.ModelId == longModelId, "select long model in filter");
            Drain();
            window.UpdateLayout();
            Drain();

            Assert(vm.ModelSelectorFullTooltip.Contains(longModelDisplay, StringComparison.Ordinal)
                && Equals(modelCombo.SelectedItem, vm.SelectedModelOption) && Equals(modelCombo.ToolTip, vm.ModelSelectorFullTooltip),
                "Selected model lost its full label or no longer matches the filter");
            vm.IsTableModels = true;
            Drain();
            window.UpdateLayout();
            Drain();
            var longModelDetailRow = vm.TableRows.Single(r => r.Name == longModelDisplay);
            Assert(longModelDetailRow.TurnCount == 2 && longModelDetailRow.RunCount == 0,
                $"2-turn / 0-run row distorted counts: turns={longModelDetailRow.TurnCount}, runs={longModelDetailRow.RunCount}");

            Assert(vm.LedgerRows.Single() is { CostText: "0.0037", Model: longModelId }
                && vm.LedgerEstimate?.Value == "CNY 0.0037" && vm.LedgerTotal?.CostText == "0.0037",
                "A small non-zero estimate was rounded to zero in a metric, model row or total");

            window.Width = 420;
            window.Height = 760;
            Drain();
            window.UpdateLayout();
            AssertHitTarget(window, modelCombo);
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-dashboard-long-model-narrow.png");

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
                WaitFor(() => !vm.IsLoading && vm.IsToday, "en-US Today local reload");
                Drain();
                Assert(vm.TimePresetOptions[0].Label == "Today"
                    && vm.TimeWindowBadge == "Today"
                    && vm.SummaryCacheHitPrimaryText == "≈72.2%"
                    && vm.SummaryCacheHitBadge == "Partial"
                    && vm.SummaryCacheHitSubtitle == "240k / 332k · 42/54",
                    "Changing language did not refresh the local-date preset and cache coverage");
            }
            finally
            {
                AppLocalization.Current.Apply(previousLang);
                Drain();
                vm.IsLast30Days = true;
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

            Assert(hub.RequestQueriesCount == 0, "The dashboard queried request samples without an explicit opt-in");
            VerifyRequestUsage(hub, fixedRates, screenshots);
            VerifySharedFilters(fixedRates, screenshots);

            Console.WriteLine("PASS: single-page usage, metrics, local day selection, filters, cost conversion, model rows, sorting, request compatibility and themes");
        }
        finally
        {
            SetPalette("Light");
            window.Close();
        }
    }

    private static void CheckDropdownGap(ComboBox box)
    {
        var count = box.Items.Count;
        var maxHeight = box.MaxDropDownHeight;
        box.MaxDropDownHeight = 66;
        var original = box.SelectedItem;
        var needle = box.Items.Cast<object>().First(item => !Equals(item, original));
        box.IsDropDownOpen = true;
        try
        {
            WaitFor(() => box.ItemContainerGenerator.ContainerFromIndex(1) is ComboBoxItem { IsVisible: true },
                $"opening {box.Name}");
            Border Row(int index)
            {
                var item = (ComboBoxItem)box.ItemContainerGenerator.ContainerFromIndex(index);
                return (Border)item.Template.FindName("Row", item);
            }
            var first = Row(0);
            var second = Row(1);
            var gap = second.TranslatePoint(default, first).Y - first.ActualHeight;
            Assert(Math.Abs(gap - 4) < 0.5, $"{box.Name} leaves {gap:0.##} DIP between highlighted rows");
            if (count >= 3)
            {
                var scroll = (ScrollViewer)box.Template.FindName("DropScroll", box);
                var bar = (ScrollBar)scroll.Template.FindName("PART_VerticalScrollBar", scroll);
                var rowRight = first.TranslatePoint(new Point(first.ActualWidth, 0), scroll).X;
                Assert(bar.IsVisible && bar.TranslatePoint(new Point(), scroll).X - rowRight >= 4,
                    $"{box.Name} scrollbar must have its own space beyond the highlight");
            }
            var search = Descendants<TextBox>(box).Single(t => t.Name == "FontSearchBox");
            var selected = (ComboBoxItem)box.ItemContainerGenerator.ContainerFromIndex(box.SelectedIndex);
            Assert(search.IsVisible && box.Tag is null
                && !((FrameworkElement)box.Template.FindName("FontPickerIcon", box)).IsVisible
                && ((FrameworkElement)selected.Template.FindName("SelectedCheck", selected)).IsVisible
                && PickerDropDown.GetIsJoined(box), $"{box.Name} must use the joined searchable picker without an icon");
            search.Text = "no-such-dashboard-entry";
            Drain();
            Assert(ComboBoxFilter.GetHasNoMatches(box) && ComboBoxFilter.GetHideSelection(box)
                && Equals(box.SelectedItem, original), $"{box.Name} lost the saved value on no match");
            search.Text = needle.ToString()!.ToUpperInvariant();
            Drain();
            Assert(!ComboBoxFilter.GetHasNoMatches(box) && box.Items.Contains(needle)
                && Equals(box.SelectedItem, original), $"{box.Name} should match the option's displayed label");
        }
        finally
        {
            box.IsDropDownOpen = false;
            box.MaxDropDownHeight = maxHeight;
            Drain();
        }
        Assert(box.Items.Count == count && Equals(box.SelectedItem, original) && !ComboBoxFilter.GetHideSelection(box),
            $"{box.Name} did not restore the full list after dismissing search");
    }

    private static void VerifySharedFilters(FixedExchangeRateProvider rates, string? screenshots)
    {
        var hub = new UsageHub();
        hub.FilterSyntheticDays = true;
        var vm = new UsageDashboardViewModel(hub.Gateway, () => hub.TeamId, rates, requestUsageEnabled: true);
        var window = new UsageDashboardWindow(vm) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -18000, ShowActivated = false, ShowInTaskbar = false, Width = 1140, Height = 890 };
        window.Show();
        T Find<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        void Invoke(string name)
        {
            var button = Find<Button>(name);
            Assert(button.IsVisible && button.IsEnabled, $"{name} not reachable");
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
        }
        try
        {
            WaitFor(() => vm.HasLoadedView && !vm.IsLoading, "shared filter dashboard");
            var friend = Find<ComboBox>("FriendSelector");
            var model = Find<ComboBox>("ModelSelector");

            void PickPreset(UsageDashboardTimePreset preset)
            {
                Invoke("TimePresetSelector");
                var quick = (UniformGrid)Find<UsageDateRangePicker>("DatePicker").FindName("QuickDateRanges");
                var button = Descendants<Button>(quick).Single(candidate => Equals(candidate.Tag, preset));
                ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
                Drain();
                Assert(!Find<Popup>("DatePopup").IsOpen, "Date range popup must close after a quick selection");
            }

            PickPreset(UsageDashboardTimePreset.AllHistory);
            WaitFor(() => !vm.IsLoading && vm.IsTrendAggregatedByWeek, "weekly trend");
            var week = vm.TrendPoints.First(p => p.RangeEndDate.HasValue && p.RangeEndDate.Value.DayNumber - p.Date.DayNumber == 6
                && p.Date <= hub.HighlightDay && p.RangeEndDate >= hub.HighlightDay.AddDays(-16));
            vm.SelectTrendPointCommand.Execute(week);
            Drain();
            Assert(vm.ShowPeriodAction && vm.PeriodLabel.Contains(week.Date.ToString("yyyy-MM-dd"), StringComparison.Ordinal)
                && vm.PeriodLabel.Contains(week.RangeEndDate!.Value.ToString("yyyy-MM-dd"), StringComparison.Ordinal),
                "weekly selection lost the bucket bounds");

            vm.ViewPeriodCommand.Execute(null);
            WaitFor(() => vm.IsTableDays && vm.IsDetailsTab && !vm.IsLoading, "weekly detail drilldown");
            Assert(hub.LastQuery?.From?.LocalDateTime.Date == week.Date.ToDateTime(TimeOnly.MinValue)
                && hub.LastQuery.To?.LocalDateTime.Date == week.RangeEndDate!.Value.AddDays(1).ToDateTime(TimeOnly.MinValue),
                "weekly drilldown must query the whole local interval");

            vm.IsTableFriends = true;
            vm.SelectTableRowCommand.Execute(vm.TableRows.First(row => row.FriendData?.AgentId == hub.FriendAId));
            Assert(vm.ShowTableAction, "Selected friend has no quick action");
            vm.IsTableModels = true;
            Assert(!vm.ShowTableAction, "A friend action survived a table scope change");
            vm.IsOverviewTab = true;
            vm.SelectedDisplayCurrency = "USD";
            Drain();
            Invoke("ResetFiltersButton");
            WaitFor(() => !vm.IsLoading && vm.IsCustomRange, "reset shared filters");
            Assert(hub.LastQuery?.From?.LocalDateTime.Date == week.Date.ToDateTime(TimeOnly.MinValue),
                "resetting currency should not change the date range");
            PickPreset(UsageDashboardTimePreset.Last30Days);
            WaitFor(() => !vm.IsLoading && vm.IsLast30Days, "restore 30 days with picker");
            Assert(!vm.HasActiveFilterSummary && vm.SelectedDisplayCurrency == "CNY", "reset left currency active");
            var tile = vm.HeatmapChartWeeks.SelectMany(w => w.Days).First(d => d.Date == hub.HighlightDay);
            vm.SelectHeatmapTileCommand.Execute(tile);
            Drain();

            vm.ViewPeriodCommand.Execute(null);
            WaitFor(() => vm.IsDetailsTab && !vm.IsLoading, "day drilldown");
            Assert(vm.IsTableDays && HasCalendarDays(hub.LastQuery, 1)
                && vm.SelectedTableRow?.DateSortValue == hub.HighlightDay, "calendar drilldown lost day selection");
            friend.SetCurrentValue(ComboBox.SelectedItemProperty, vm.FriendOptions.Single(o => o.AgentId == hub.FriendAId));
            WaitFor(() => !vm.IsLoading, "friend filter");
            model.SetCurrentValue(ComboBox.SelectedItemProperty, vm.ModelOptions.Single(o => o.ModelId == "gpt-5"));
            WaitFor(() => !vm.IsLoading && hub.LastQuery?.ModelId == "gpt-5", "model filter");
            vm.IsRequestsTab = true;
            WaitFor(() => vm.HasRequestLoadedView && !vm.IsRequestsLoading, "request tab with shared scope");
            Assert(hub.LastRequestQuery is { Offset: 0, ModelId: "gpt-5" } request && request.AgentIds?.Single() == hub.FriendAId
                && request.From == hub.LastQuery!.From && request.To == hub.LastQuery.To, "requests lost shared filters");

            var delayed = new TaskCompletionSource<RequestUsageView>(TaskCreationOptions.RunContinuationsAsynchronously);
            var old = hub.QueryRequestUsage(hub.LastRequestQuery!);
            hub.CustomRequestQueryHandler = _ => delayed.Task;
            var stale = vm.RefreshRequestsAsync();
            vm.IsOverviewTab = true;
            PickPreset(UsageDashboardTimePreset.Last7Days);
            WaitFor(() => !vm.IsLoading && HasCalendarDays(hub.LastQuery, 7), "changed scope");
            delayed.SetResult(old);
            Pump(stale);
            hub.CustomRequestQueryHandler = null;
            vm.IsRequestsTab = true;
            WaitFor(() => !vm.IsRequestsLoading && HasCalendarDays(hub.LastRequestQuery, 7),
                "a late request result replaced the current scope");
            Assert(vm.SelectedFriend.AgentId == hub.FriendAId && vm.SelectedModelOption.ModelId == "gpt-5",
                "request reload dropped friend/model selections");
            vm.IsOverviewTab = true;
            Drain();
            Invoke("ResetFiltersButton");
            WaitFor(() => !vm.IsLoading && vm.IsLast7Days && !vm.HasActiveFilterSummary, "reset after request return");
            PickPreset(UsageDashboardTimePreset.Last30Days);
            WaitFor(() => !vm.IsLoading && vm.IsLast30Days, "use date picker to reset the period");

            var popup = Find<Popup>("DatePopup");
            var picker = Find<UsageDateRangePicker>("DatePicker");
            var fromField = (TextBox)picker.FindName("CustomFromBox");
            var toField = (TextBox)picker.FindName("CustomToBox");
            var apply = (Button)picker.FindName("ApplySelection");
            Button Day(DateOnly date) => Descendants<Button>(picker).Single(button => Equals(button.DataContext, date));

            void ClickDay(DateOnly date)
            {
                ((IInvokeProvider)new ButtonAutomationPeer(Day(date)).GetPattern(PatternInterface.Invoke)!).Invoke();
                Drain();
            }

            void ConfirmDraft(int previousQueries)
            {
                Assert(popup.IsOpen && apply.IsVisible && apply.IsEnabled && hub.QueriesCount == previousQueries,
                    "A manual date draft must wait for confirmation without querying the dashboard");
                ((IInvokeProvider)new ButtonAutomationPeer(apply).GetPattern(PatternInterface.Invoke)!).Invoke();
                Drain();
            }

            void KeyOn(UIElement element, Key key)
            {
                element.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(element)!, 0, key)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                Drain();
            }

            // A separate HWND must be placed on the real monitor for the screen-coordinate checks.
            window.Left = SystemParameters.WorkArea.Left + 20;
            window.Top = SystemParameters.WorkArea.Top + 20;
            window.Width = 920;
            window.Height = 700;
            window.Activate();
            Drain();
            var field = Find<Button>("TimePresetSelector");
            var queriesBeforeSearch = hub.QueriesCount;
            foreach (var box in new[] { friend, model, Find<ComboBox>("CurrencySelector") })
            {
                box.Focus();
                box.IsDropDownOpen = true;
                WaitFor(() => Descendants<TextBox>(box).Any(t => t.Name == "FontSearchBox" && t.IsKeyboardFocused),
                    $"{box.Name} inline search focus");
                var search = Descendants<TextBox>(box).Single(t => t.Name == "FontSearchBox");
                var dropToggle = (ToggleButton)box.Template.FindName("DropToggle", box);
                var frame = (Border)dropToggle.Template.FindName("Frame", dropToggle);
                var panel = (Border)box.Template.FindName("DropDownFrame", box);
                var separator = (Border)box.Template.FindName("FieldDivider", box);
                var accent = box.FindResource("Brush.Accent");
                Assert(frame.BorderBrush == accent && panel.BorderBrush == accent && separator.IsVisible
                    && separator.Background == box.FindResource("Brush.Border"),
                    $"{box.Name} search focus must accent both outer borders and preserve the divider");
                if (box == friend && screenshots != null)
                    SaveWindow(window, screenshots, "usage-friend-focus.png", friend);
                search.Text = "no-such-option";
                Drain();
                Assert(search.IsKeyboardFocused && frame.BorderBrush == accent && panel.BorderBrush == accent,
                    $"{box.Name} search lost focus styling during filtering");
                field.Focus();
                WaitFor(() => !box.IsDropDownOpen && field.IsKeyboardFocused, $"{box.Name} lost focus");
                Assert(!box.IsKeyboardFocusWithin && frame.BorderBrush != accent && !separator.IsVisible,
                    $"{box.Name} kept its active outline or separator after focus left");
            }
            Assert(hub.QueriesCount == queriesBeforeSearch, "Moving focus across filters caused a refresh");
            if (screenshots != null) SaveWindow(window, screenshots, "usage-friend-blur.png");
            KeyOn(field, Key.F4);
            Assert(popup.IsOpen && picker.IsKeyboardFocusWithin, "F4 must focus the standalone calendar");
            friend.Focus();
            WaitFor(() => !popup.IsOpen && friend.IsKeyboardFocusWithin, "calendar lost focus to the friend picker");
            field.Focus();
            KeyOn(field, Key.Down);
            Assert(popup.IsOpen && picker.IsKeyboardFocusWithin && hub.QueriesCount == queriesBeforeSearch,
                "Down must reopen the calendar without refreshing the dashboard");
            var surface = (Border)picker.FindName("CalendarSurface");
            var quickRanges = (UniformGrid)picker.FindName("QuickDateRanges");
            Assert(quickRanges.Children.OfType<Button>().Select(button => button.Content as string)
                    .SequenceEqual(vm.QuickTimePresetOptions.Select(p => p.Label))
                && quickRanges.Children.OfType<Button>().All(button => (string)button.Content == AutomationProperties.GetName(button)),
                "Quick ranges should use their original localized text labels");
            var dateFrame = (Border)field.Template.FindName("Frame", field);
            Assert(Find<Border>("OverviewCard").BorderBrush == window.FindResource("Brush.Border")
                && dateFrame.CornerRadius == new CornerRadius(8) && dateFrame.BorderThickness == new Thickness(1)
                && dateFrame.BorderBrush == window.FindResource("Brush.Accent")
                && field.Template.FindName("FieldDivider", field) == null
                && surface.CornerRadius == new CornerRadius(12) && surface.BorderThickness == new Thickness(1)
                && surface.BorderBrush == window.FindResource("Brush.BorderStrong")
                && surface.Background == window.FindResource("Brush.Surface.Card"),
                "The active date field and calendar must each have a complete, themed rounded border");
            void CheckFocus()
            {
                var buttonPoint = field.PointToScreen(new Point(0, field.ActualHeight));
                var origin = surface.PointToScreen(new Point());
                var size = surface.RenderSize;
                var originalWindow = window.PointToScreen(new Point());
                var lowerEdge = surface.PointToScreen(new Point(0, surface.ActualHeight)).Y;
                var dpi = VisualTreeHelper.GetDpi(picker).DpiScaleY;
                Assert(Math.Abs(origin.X - buttonPoint.X) <= 1 && Math.Abs(origin.Y - buttonPoint.Y - 4 * dpi) <= 1
                    && Math.Abs(origin.X - Find<Border>("OverviewCard").PointToScreen(default).X) >= 5 * dpi,
                    $"Date picker must open below its field with a four-DIP gap: {origin} / {buttonPoint}");
                foreach (var card in new[] { Find<FrameworkElement>("OverviewCard"), Find<FrameworkElement>("QuotaGrid"), Find<FrameworkElement>("LedgerCard") })
                {
                    if (!card.IsVisible || card.ActualHeight == 0) continue;
                    Assert(Math.Abs(card.PointToScreen(new Point()).Y - lowerEdge) >= 5 * dpi
                        && Math.Abs(card.PointToScreen(new Point(0, card.ActualHeight)).Y - lowerEdge) >= 5 * dpi,
                        $"Date popup bottom touches {card.Name}");
                }
                var count = hub.QueriesCount;
                foreach (var box in new[] { fromField, toField, fromField })
                {
                    var before = box.PointToScreen(new Point());
                    box.Focus();
                    Drain();
                    Assert(box.IsKeyboardFocused && popup.IsOpen && surface.RenderSize == size
                        && (surface.PointToScreen(new Point()) - origin).Length < 1
                        && (window.PointToScreen(new Point()) - originalWindow).Length < 1
                        && (box.PointToScreen(new Point()) - before).Length < 1 && hub.QueriesCount == count,
                        "Moving focus between dates shifted the popup or triggered a query");
                }
            }
            CheckFocus();
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-range-focus.png", field);

            // Reproduce the ledger landing directly under the natural bottom of the picker.
            var ledger = Find<Border>("LedgerCard");
            var margin = ledger.Margin;
            var naturalHeight = surface.ActualHeight - picker.CalendarContent.Margin.Bottom;
            var overlap = ledger.PointFromScreen(surface.PointToScreen(new Point(0, naturalHeight))).Y;
            PopupEscapeChecks.Press(fromField);
            Drain();
            ledger.Margin = new Thickness(0, margin.Top + overlap, 0, 0);
            Drain();
            Invoke("TimePresetSelector");
            CheckFocus();
            Assert(surface.ActualHeight >= naturalHeight + 5, "The date popup did not avoid an aligned ledger border");
            PopupEscapeChecks.Press(fromField);
            Drain();
            ledger.Margin = margin;
            Drain();
            Invoke("TimePresetSelector");
            var today = DateOnly.FromDateTime(DateTime.Today);
            var start = today.AddDays(-29);
            Assert(picker.IsVisible && picker.ActualWidth > picker.ActualHeight
                && ((FrameworkElement)picker.FindName("SecondMonth")).IsVisible
                && !apply.IsVisible && picker.FindName("RangeSummary") is null,
                "Preset or focused fields should not show the apply button or a day total");
            var displayed = Descendants<Button>(picker).Where(button => button.DataContext is DateOnly).ToArray();
            var selected = displayed.Where(button => (DateOnly)button.DataContext >= start && (DateOnly)button.DataContext <= today).ToArray();
            Assert(Equals(Day(today).Tag, "end") && selected.Length >= 29 && selected.All(button =>
            {
                var date = (DateOnly)button.DataContext;
                return Equals(button.Tag, date == start ? "start" : date == today ? "end" : "middle");
            }), "The applied interval must mark every visible date and both visible endpoints");
            foreach (var endpoint in selected.Where(button => button.Tag is "start" or "end"))
            {
                var circle = (FrameworkElement)endpoint.Template.FindName("Endpoint", endpoint);
                var position = circle.TranslatePoint(new Point(), endpoint);
                Assert(circle.ActualWidth == circle.ActualHeight && circle.ActualWidth >= 26
                    && position.X >= 0 && position.Y >= 0 && position.X + circle.ActualWidth <= endpoint.ActualWidth
                    && position.Y + circle.ActualHeight <= endpoint.ActualHeight, "Date endpoint clipped by its day cell");
            }

            int before = hub.QueriesCount;
            var multi = (ToggleButton)picker.FindName("MultipleDays");
            var toggle = (IToggleProvider)new ToggleButtonAutomationPeer(multi).GetPattern(PatternInterface.Toggle)!;
            toggle.Toggle();
            Drain();
            Assert(popup.IsOpen && multi.IsChecked == true && !fromField.IsVisible && !apply.IsVisible,
                "switching to multiple dates must keep the picker open and focus inside it");
            ClickDay(today.AddDays(-5));
            ClickDay(today);
            Assert(popup.IsOpen && multi.IsChecked == true && !fromField.IsVisible && hub.QueriesCount == before
                && Equals(Day(today).Tag, "single") && Equals(Day(today.AddDays(-5)).Tag, "single")
                && apply.IsVisible && picker.PickedDates.Text.Contains(today.ToString("yyyy-MM-dd"), StringComparison.Ordinal),
                "Multiple days must be staged until the user applies them");
            KeyOn(Day(today), Key.Enter);
            Assert(popup.IsOpen && apply.IsKeyboardFocused && hub.QueriesCount == before,
                "Enter on a multi-date selection must focus confirmation without applying it");
            toggle.Toggle();
            Drain();
            Assert(fromField.IsVisible && !apply.IsVisible && hub.QueriesCount == before,
                "returning to range mode must restore the active period without requesting data");
            ClickDay(today.AddDays(-8));
            Assert(popup.IsOpen && vm.IsLast30Days && hub.QueriesCount == before && toField.Text.Length == 0 && apply.IsVisible,
                "The first click must start a draft without changing the dashboard");
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-range-manual.png", field);
            KeyOn(Day(today.AddDays(-8)), Key.Right);
            Assert(Day(today.AddDays(-7)).IsKeyboardFocused && Equals(Day(today.AddDays(-7)).Tag, "end")
                && hub.QueriesCount == before, "Keyboard preview committed the draft or missed the next day");
            ClickDay(today.AddDays(-2));
            Assert(popup.IsOpen && apply.IsVisible && vm.IsLast30Days && hub.QueriesCount == before
                && Equals(Day(today.AddDays(-8)).Tag, "start") && Equals(Day(today.AddDays(-5)).Tag, "middle")
                && Equals(Day(today.AddDays(-2)).Tag, "end"), "Selecting the second day applied or lost the preview");
            if (screenshots != null) SaveWindow(window, screenshots, "usage-range-pending.png", field);
            ClickDay(today.AddDays(-4));
            ClickDay(today);
            Assert(popup.IsOpen && apply.IsVisible && hub.QueriesCount == before && Day(today.AddDays(-8)).Tag is null
                && fromField.Text == today.AddDays(-4).ToString("yyyy-MM-dd") && toField.Text == today.ToString("yyyy-MM-dd"),
                "Reselecting the interval must replace the draft without applying either range");
            PopupEscapeChecks.Press(Day(today));
            Drain();
            Assert(!popup.IsOpen && window.IsVisible && Find<Button>("TimePresetSelector").IsKeyboardFocused
                && vm.IsLast30Days && hub.QueriesCount == before, "Escape must discard the draft and restore focus");

            Invoke("TimePresetSelector");
            Assert(!apply.IsVisible && fromField.Text == start.ToString("yyyy-MM-dd") && toField.Text == today.ToString("yyyy-MM-dd"),
                "Reopening after Escape should restore the applied dates");
            var monthStart = new DateOnly(today.Year, today.Month, 1);
            ClickDay(monthStart.AddDays(3));
            ClickDay(monthStart.AddDays(-4));
            Assert(fromField.Text == monthStart.AddDays(-4).ToString("yyyy-MM-dd")
                && toField.Text == monthStart.AddDays(3).ToString("yyyy-MM-dd") && vm.IsLast30Days,
                "A reverse range must sort its endpoints before confirmation");
            ConfirmDraft(before);
            WaitFor(() => !vm.IsLoading && !popup.IsOpen && HasCalendarDays(hub.LastQuery, 8), "reverse cross-month date selection");
            Assert(hub.QueriesCount == before + 1 && hub.LastQuery!.From!.Value.LocalDateTime.Date
                == monthStart.AddDays(-4).ToDateTime(TimeOnly.MinValue), "A date pair must commit exactly one inclusive query");

            Invoke("TimePresetSelector");
            Assert(!apply.IsVisible && Equals(Day(monthStart.AddDays(-4)).Tag, "start") && Equals(Day(monthStart.AddDays(3)).Tag, "end"),
                "Reopening a cross-month selection must restore both endpoints");
            before = hub.QueriesCount;
            ClickDay(monthStart);
            ClickDay(monthStart);
            ConfirmDraft(before);
            WaitFor(() => !vm.IsLoading && !popup.IsOpen && HasCalendarDays(hub.LastQuery, 1), "same-day range");

            window.Width = 420;
            Drain();
            Invoke("TimePresetSelector");
            Assert(picker.ActualWidth <= window.ActualWidth && !((FrameworkElement)picker.FindName("SecondMonth")).IsVisible
                && Equals(Day(monthStart).Tag, "single"), "Compact picker must show one complete month and a single-day circle");
            CheckFocus();
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-range-compact.png", field);
            Assert(Equals(field.Foreground, field.FindResource("Brush.Text")), "date field lost its theme foreground");
            var compactCircle = (FrameworkElement)Day(monthStart).Template.FindName("Endpoint", Day(monthStart));
            var bounds = compactCircle.TransformToAncestor(picker).TransformBounds(new Rect(compactCircle.RenderSize));
            Assert(bounds.Width == 28 && bounds.Height == 28 && bounds.Right < picker.ActualWidth,
                "The compact calendar must preserve circular date endpoints");
            var previous = (Button)picker.FindName("PreviousMonth");
            var next = (Button)picker.FindName("NextMonth");
            ((IInvokeProvider)new ButtonAutomationPeer(previous).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(Day(monthStart.AddDays(-1)).IsVisible, "Month back must reveal the previous month");
            ((IInvokeProvider)new ButtonAutomationPeer(next).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(Equals(Day(monthStart).Tag, "single"), "Month forward must restore the applied interval");
            before = hub.QueriesCount;
            fromField.Text = "2026-12-10";
            Drain();
            Assert(apply.IsVisible, "manually editing a date must expose confirmation");
            toField.Focus();
            toField.Text = "2026-12-01";
            KeyOn(toField, Key.Enter);
            Assert(apply.IsKeyboardFocused && !vm.HasValidationError, "Enter should move to the check mark without applying");
            ConfirmDraft(before);
            Assert(popup.IsOpen && vm.HasValidationError && HasCalendarDays(hub.LastQuery, 1),
                "An invalid typed draft must stay open and preserve the applied range");
            toField.Focus();
            toField.Text = "2026-12-17";
            KeyOn(toField, Key.Enter);
            Assert(apply.IsKeyboardFocused, "Typed dates must wait for the confirmation button");
            ConfirmDraft(before);
            WaitFor(() => !vm.IsLoading && !popup.IsOpen && HasCalendarDays(hub.LastQuery, 8), "typed calendar dates");

            Invoke("TimePresetSelector");
            before = hub.QueriesCount;
            KeyOn(toField, Key.Down);
            var endDate = new DateOnly(2026, 12, 17);
            KeyOn(Day(endDate), Key.Right);
            ClickDay(endDate.AddDays(1));
            ConfirmDraft(before);
            WaitFor(() => !vm.IsLoading && !popup.IsOpen && HasCalendarDays(hub.LastQuery, 9), "change just the end date");

            PickPreset(UsageDashboardTimePreset.AllHistory);
            Invoke("TimePresetSelector");
            Assert(fromField.Text.Length == 0 && toField.Text.Length == 0, "All history must not invent a date range");
            before = hub.QueriesCount;
            fromField.Text = "2026-12-10";
            KeyOn(fromField, Key.Down);
            ClickDay(endDate);
            ConfirmDraft(before);
            WaitFor(() => !vm.IsLoading && !popup.IsOpen && HasCalendarDays(hub.LastQuery, 8), "type the start and pick the end");
            Invoke("TimePresetSelector");
            before = hub.QueriesCount;
            ClickDay(endDate);
            ConfirmDraft(before);
            WaitFor(() => !vm.IsLoading && !popup.IsOpen && HasCalendarDays(hub.LastQuery, 1), "confirm a single clicked day");

            // Above the field the same gap and both independent outlines must remain intact.
            window.Top = SystemParameters.WorkArea.Bottom - 180;
            Drain();
            Invoke("TimePresetSelector");
            var upperField = surface.PointFromScreen(field.PointToScreen(new Point()));
            Assert(PickerDropDown.GetIsAbove(field) && Math.Abs(upperField.Y - surface.ActualHeight - 4) <= 1
                && Math.Abs(upperField.X) <= 1 && surface.CornerRadius == new CornerRadius(12)
                && dateFrame.CornerRadius == new CornerRadius(8),
                $"Calendar must keep its gap above the field: {upperField} / {surface.RenderSize}");
            PopupEscapeChecks.Press(picker);
            Drain();
        }
        finally { window.Close(); }
    }

    private static bool HasCalendarDays(UsageDashboardQuery? query, int days) =>
        query is { From: { } start, To: { } end } &&
        (end.LocalDateTime.Date - start.LocalDateTime.Date).Days == days;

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
        public readonly DateOnly HighlightDay = DateOnly.FromDateTime(DateTime.Today.AddDays(-2));

        public UsageDashboardQuery? LastQuery;
        public int QueriesCount;
        public bool ForceEmptyResponse;
        public bool FilterSyntheticDays;
        public Func<Guid, AgentsResult>? CustomAgents;
        public ConnectorsResult? CustomConnectors;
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
                nameof(IAdminService.GetTeamConnectorsAsync) when CustomConnectors != null => Task.FromResult(CustomConnectors),
                nameof(IAdminService.GetTeamAgentsAsync) when CustomAgents != null => Task.FromResult(CustomAgents(TeamId)),
                nameof(IAdminService.GetTeamConnectorsAsync) when quotas != null => Task.FromResult(quotas.Directory()),
                nameof(IAdminService.GetTeamAgentsAsync) when quotas != null => Task.FromResult(quotas.ReadAgents(TeamId)),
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
                    ? days.Where(d => d.Date >= DateOnly.FromDateTime(start.LocalDateTime) && d.Date < DateOnly.FromDateTime(end.LocalDateTime)).ToList()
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
                    new RequestUsageGroup { Date = DateOnly.FromDateTime(now.LocalDateTime), Totals = combinedTotals }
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

    private static void VerifyRequestUsage(UsageHub hub, FixedExchangeRateProvider fixedRates, string? screenshots)
    {
        var reqVm = new UsageDashboardViewModel(hub.Gateway, () => hub.TeamId, fixedRates, requestUsageEnabled: true);
        var window = new UsageDashboardWindow(reqVm)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -18000, ShowActivated = false,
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

            var requestsHost = (UsageDashboardRequestsView)window.FindName("RequestsViewHost");
            Assert(reqVm.IsRequestUsageEnabled && !requestsHost.IsVisible,
                "Enabling request samples alone should not replace the dashboard");
            reqVm.IsRequestsTab = true;
            WaitFor(() => reqVm.HasRequestLoadedView && !reqVm.IsRequestsLoading, "Request usage initial load");
            Drain();

            Assert(requestsHost.IsVisible && !((ScrollViewer)window.FindName("DashboardScroll")).IsVisible,
                "The opt-in request view must replace the usage content when selected");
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

            ((RadioButton)requestsHost.FindName("ReqScopeFriends")).IsChecked = true;
            Drain();
            Assert(reqVm.ShowRequestGroupTable && reqVm.RequestGroupRows.Count == 2,
                "ByFriend request aggregate view did not populate 2 friends");
            if (screenshots is not null)
                SaveWindow(window, screenshots, "usage-dashboard-requests-byfriend.png");
            ((RadioButton)requestsHost.FindName("ReqScopeDays")).IsChecked = true;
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
                && !System.Text.RegularExpressions.Regex.IsMatch(reqVm.RequestCacheRead.TooltipText, @"[\u4e00-\u9fff]"),
                "English request coverage still contains untranslated text");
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
            var prevPageButton = (Button)requestsHost.FindName("PrevRequestsPageButton");
            var nextPageButton = (Button)requestsHost.FindName("NextRequestsPageButton");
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
            var emptyStateCard = (FrameworkElement)requestsHost.FindName("RequestEmptyStateCard");
            var requestContentGrid = (FrameworkElement)requestsHost.FindName("RequestContentGrid");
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
            var legacyWindow = new UsageDashboardWindow(legacyVm) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -18000, ShowActivated = false, ShowInTaskbar = false, Width = 1120, Height = 860 };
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
                && undatedRow.TimeTooltip.Contains($"started_at: {new DateTimeOffset(2026, 12, 10, 14, 1, 2, TimeSpan.Zero).ToLocalTime():yyyy-MM-dd HH:mm:ss}", StringComparison.Ordinal)
                && undatedRow.TimeTooltip.Contains($"observed_at: {new DateTimeOffset(2026, 12, 10, 14, 2, 3, TimeSpan.Zero).ToLocalTime():yyyy-MM-dd HH:mm:ss}", StringComparison.Ordinal)
                && !undatedRow.TimeTooltip.Contains("UTC", StringComparison.Ordinal),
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

    private static void SaveWindow(Window window, string folder, string name, FrameworkElement? openPicker = null)
    {
        if (window.ActualWidth < 1 || window.ActualHeight < 1) return;
        Directory.CreateDirectory(folder);
        var dpi = VisualTreeHelper.GetDpi(window);
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(window.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(window.ActualHeight * dpi.DpiScaleY),
            96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        bitmap.Render(window);
        // WPF renders the dropdown in a separate HWND. Include its actual visual below the
        // field in off-screen captures without capturing any other desktop windows.
        if (openPicker is not null)
        {
            var popup = openPicker is ComboBox combo
                ? (Popup)combo.Template.FindName("PART_Popup", combo)
                : (Popup)window.FindName("DatePopup");
            var list = (FrameworkElement)popup.Child;
            var position = openPicker.TranslatePoint(new Point(0, openPicker.ActualHeight + popup.VerticalOffset), window);
            if (window.Left >= SystemParameters.VirtualScreenLeft)
                position = window.PointFromScreen(list.PointToScreen(new Point()));
            var layer = new DrawingVisual();
            // Keep the popup at its measured size when a previously shown month is collapsed.
            var brush = new VisualBrush(list);
            if (list is UsageDateRangePicker)
            {
                brush.ViewboxUnits = BrushMappingMode.Absolute;
                brush.Viewbox = new Rect(list.RenderSize);
            }
            using (var drawing = layer.RenderOpen())
                drawing.DrawRectangle(brush, null, new Rect(position, list.RenderSize));
            bitmap.Render(layer);
        }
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
