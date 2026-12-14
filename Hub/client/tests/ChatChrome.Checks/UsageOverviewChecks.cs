using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;

internal static class UsageOverviewChecks
{
    public static void Run(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var hub = new OverviewFixtureHub();
        var fixedRates = new FixedExchangeRateProvider(new ExchangeRateSnapshot(
            new DateOnly(2026, 12, 10),
            EcbExchangeRateProvider.SourceName,
            new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
            {
                ["EUR"] = 1m,
                ["CNY"] = 7.3400m,
                ["USD"] = 1.1000m
            },
            DateTimeOffset.UtcNow,
            FromCache: false));

        var vm = new UsageDashboardViewModel(hub.Gateway, () => hub.TeamId, fixedRates);
        var overview = new UsageDashboardOverviewView();
        var overlay = new ChartTooltipOverlay();
        var overlayCanvas = new Canvas { IsHitTestVisible = false };
        overlayCanvas.Children.Add(overlay);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new Border
            {
                Padding = new Thickness(18, 16, 18, 18),
                Child = overview
            }
        };

        // Zero window-local resources: proves UsageDashboardOverviewView is completely self-contained.
        var root = new Grid();
        ChartHover.SetIsOverlayHost(root, true);
        root.Children.Add(scroll);
        root.Children.Add(overlayCanvas);

        ChartHover.AddHoverChangedHandler(root, (_, e) =>
        {
            if (e.Tooltip is null)
            {
                overlay.Hide(e.AnchorElement);
                return;
            }
            overlay.Show(e.Tooltip, e.AnchorElement, e.Anchor, overlayCanvas, 6d, e.Placement);
        });
        scroll.ScrollChanged += (_, e) =>
        {
            if (Math.Abs(e.VerticalChange) > 0.1 || Math.Abs(e.HorizontalChange) > 0.1)
                overlay.Hide();
        };

        var window = new Window
        {
            Title = "UsageDashboardOverviewView Checks",
            Width = 1120,
            Height = 860,
            Content = root,
            DataContext = vm,
            ShowActivated = false,
            ShowInTaskbar = false
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.Surface.ReadingSolid");
        window.SetResourceReference(Control.ForegroundProperty, "Brush.Text");
        window.SizeChanged += (_, args) =>
        {
            overlay.Hide();
            var w = args.NewSize.Width > 0 ? args.NewSize.Width : window.Width;
            overview.ApplyResponsiveMode(useCompactKpi: w < 900, useCompactPage: w < 760);
        };

        window.Show();
        try
        {
            overview.ApplyResponsiveMode(useCompactKpi: false, useCompactPage: false);
            Pump(vm.EnsureLoadedAsync());
            WaitFor(() => !vm.IsLoading && vm.HasLoadedView && vm.BarItems.Count == 5, "initial overview load");
            Drain();
            window.UpdateLayout();
            Drain();

            // 1. KPI strip: 4x1 wide layout, exact text bindings, partial footnote visible.
            var firstKpi = (Border)overview.FindName("FirstKpiCard");
            var costKpi = (Border)overview.FindName("CostKpiCard");
            var turnKpi = (Border)overview.FindName("TurnKpiCard");
            var cacheKpi = (Border)overview.FindName("CacheHitKpiCard");
            var kpiFooter = (Border)overview.FindName("KpiFooterNotice");
            var costTitle = (TextBlock)overview.FindName("SummaryCostTitleText");
            var cacheVal = (TextBlock)overview.FindName("KpiCacheHitValueText");
            Assert(firstKpi.IsVisible && costKpi.IsVisible && turnKpi.IsVisible && cacheKpi.IsVisible,
                "all 4 overview KPI cells must be visible");
            Assert(Grid.GetRow(firstKpi) == 0 && Grid.GetColumn(firstKpi) == 0
                && Grid.GetRow(costKpi) == 0 && Grid.GetColumn(costKpi) == 1
                && Grid.GetRow(turnKpi) == 0 && Grid.GetColumn(turnKpi) == 2
                && Grid.GetRow(cacheKpi) == 0 && Grid.GetColumn(cacheKpi) == 3,
                "wide overview KPI strip must render as 4x1");
            Assert(costTitle.Text == "估算费用 (CNY)" && cacheVal.Text.StartsWith("≈", StringComparison.Ordinal),
                $"unexpected KPI titles/values: cost='{costTitle.Text}', cache='{cacheVal.Text}'");
            Assert(kpiFooter.IsVisible, "partial summary should show subtle KpiFooterNotice");

            // 2. Heatmap: full-width calendar, hover overlay, click drill-down, metric toggle.
            var heatmapChart = (UsageHeatmapChart)overview.FindName("HeatmapChart");
            var heatmapScroll = (ScrollViewer)overview.FindName("HeatmapScroll");
            var heatmapLegend = (FrameworkElement)overview.FindName("HeatmapLegend");
            var turnsMetric = (RadioButton)overview.FindName("HeatmapTurnsMetric");
            var tokensMetric = (RadioButton)overview.FindName("HeatmapTokensMetric");
            Assert(heatmapChart.IsVisible && heatmapLegend.IsVisible
                && heatmapChart.ActualWidth > 600
                && heatmapChart.LastGridBounds.Width >= heatmapChart.ActualWidth * 0.78,
                $"wide heatmap did not fill card width (grid={heatmapChart.LastGridBounds.Width:0.0}, chart={heatmapChart.ActualWidth:0.0})");

            var peakKey = $"day:{hub.PeakDay:yyyy-MM-dd}";
            var peakPos = heatmapChart.GetTileCenter(peakKey);
            Assert(peakPos is not null, "peak heatmap tile center not found");
            heatmapChart.UpdateHoverAt(peakPos!.Value);
            Drain();
            Assert(heatmapChart.HoveredKey == peakKey && overlay.IsShowing
                && overlay.ActiveModel is { } heatTip
                && heatTip.Entries.Any(e => e.Label == "总 Token"),
                "heatmap hover did not bubble ChartHover to ChartTooltipOverlay");
            heatmapChart.ClearHover();
            Drain();
            Assert(!overlay.IsShowing, "heatmap ClearHover did not dismiss ChartTooltipOverlay");

            var peakTile = vm.HeatmapChartWeeks.SelectMany(w => w.Days).First(t => t.Key == peakKey);
            heatmapChart.SelectTileCommand!.Execute(peakTile);
            Drain();
            Assert(vm.SelectedDetail is { ScopeBadge: "UTC 单日明细" },
                "heatmap tile click did not drill down to UTC day detail");

            turnsMetric.IsChecked = true;
            Drain();
            Assert(vm.IsMetricTurns && vm.BarItems[0].PrimaryValueText.Contains("回合", StringComparison.Ordinal),
                "HeatmapTurnsMetric toggle did not switch overview metric to turns");
            tokensMetric.IsChecked = true;
            Drain();
            Assert(vm.IsMetricTokens, "HeatmapTokensMetric toggle did not restore token metric");

            // 3. Ranking: honest zero/unknown/partial rows, hover bubbling, row select & quick-filter drill-down.
            var rankingHeaders = (FrameworkElement)overview.FindName("RankingColumnHeaders");
            var barList = (ItemsControl)overview.FindName("BarItemsList");
            var quickFilterBar = (FrameworkElement)overview.FindName("RankingQuickFilterBar");
            var quickFilterBtn = (Button)overview.FindName("RankingQuickFilterButton");
            Assert(rankingHeaders.IsVisible && barList.IsVisible, "wide ranking headers and rows must be visible");

            var zeroItem = vm.BarItems.Single(b => b.Title == "合成零");
            var unknownItem = vm.BarItems.Single(b => b.Title == "合成未知");
            Assert(zeroItem.PrimaryValueText == "0（零用量）" && zeroItem.CostSummaryText == "CNY 0" && zeroItem.StatusKind == UsageStatusKind.Zero,
                $"explicit zero friend misformatted: '{zeroItem.PrimaryValueText}' / '{zeroItem.CostSummaryText}'");
            Assert(unknownItem.PrimaryValueText == "用量未知" && unknownItem.CostSummaryText == "—" && unknownItem.StatusKind == UsageStatusKind.Unknown,
                $"unknown friend misformatted: '{unknownItem.PrimaryValueText}' / '{unknownItem.CostSummaryText}'");

            var firstRowBtn = Descendants<Button>(barList).First(b => b.DataContext is UsageBarItem { Title: "合成甲" });
            firstRowBtn.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseEnterEvent });
            Drain();
            Assert(overlay.IsShowing && overlay.ActiveModel?.Title == "合成甲",
                "ranking row MouseEnter did not bubble ChartHover to ChartTooltipOverlay");
            firstRowBtn.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseLeaveEvent });
            Drain();
            Assert(!overlay.IsShowing, "ranking row MouseLeave did not dismiss ChartTooltipOverlay");

            // Select first row so quick-filter bar appears (ideal visual state for Light/Dark/HC screenshots).
            firstRowBtn.Command!.Execute(firstRowBtn.CommandParameter);
            Drain();
            window.UpdateLayout();
            Drain();
            Assert(vm.BarItems[0].IsSelected && quickFilterBar.IsVisible && quickFilterBtn.IsVisible
                && Equals(quickFilterBtn.Content, "仅看此好友"),
                $"selecting first ranking row did not show quick filter action (visible={quickFilterBar.IsVisible}, content='{quickFilterBtn.Content}')");

            if (screenshots is not null)
            {
                SetPalette("Light");
                window.UpdateLayout();
                Drain();
                SaveWindow(window, screenshots, "usage-overview-light.png");

                SetPalette("Dark");
                window.UpdateLayout();
                Drain();
                SaveWindow(window, screenshots, "usage-overview-dark.png");

                SetPalette("HighContrast");
                window.UpdateLayout();
                Drain();
                SaveWindow(window, screenshots, "usage-overview-highcontrast.png");

                SetPalette("Light");
                window.UpdateLayout();
                Drain();
            }

            // Execute quick-filter drill-down -> filters to 合成甲, and complete single friend hides KpiFooterNotice!
            quickFilterBtn.Command!.Execute(null);
            WaitFor(() => !vm.IsLoading && vm.IsSingleFriendSelected && vm.SelectedFriend.AgentId == hub.FriendAId, "quick filter drill-down to 合成甲");
            Drain();
            Assert(vm.BarItems.Count == 1 && vm.BarItems[0].Title == "合成甲",
                "clicking RankingQuickFilterButton did not filter overview to selected friend");

            // Check complete-data mode collapses KpiFooterNotice.
            hub.ForceCompleteSummary = true;
            vm.ResetFiltersCommand.Execute(null);
            WaitFor(() => !vm.IsLoading && !vm.IsSingleFriendSelected && !vm.IsSummaryPartial && !vm.IsSummaryUnknown, "complete summary reload");
            Drain();
            Assert(!kpiFooter.IsVisible, "complete summary should collapse KpiFooterNotice");
            hub.ForceCompleteSummary = false;
            vm.RefreshCommand.Execute(null);
            WaitFor(() => !vm.IsLoading && vm.IsSummaryPartial, "restore partial summary");
            Drain();

            // 4. Switch to ByModel -> verify long model marquee and RankTitleMaxWidth=340 wide.
            var modelsToggle = (RadioButton)overview.FindName("RankingModelsToggle");
            var friendsToggle = (RadioButton)overview.FindName("RankingFriendsToggle");
            modelsToggle.IsChecked = true;
            Drain();
            window.UpdateLayout();
            Drain();
            var longMarquee = Descendants<MarqueeText>(barList)
                .FirstOrDefault(m => m.Child is TextBlock tb && tb.Text == OverviewFixtureHub.LongModelDisplay);
            Assert(longMarquee is not null && longMarquee.IsOverflowing && !longMarquee.IsScrolling
                && Math.Abs(overview.RankTitleMaxWidth - 340d) < 1.0,
                $"wide long model marquee mismatch (found={longMarquee is not null}, overflow={longMarquee?.IsOverflowing}, maxW={overview.RankTitleMaxWidth})");
            friendsToggle.IsChecked = true;
            Drain();

            // 5. Long-range (>65 weeks) AllHistory: auto-scroll HeatmapScroll to right end on range change,
            //    preserve scroll offset when clicking a historical week tile or ranking row,
            //    and scroll to right end when range changes while Overview is hidden and then revealed.
            vm.IsAllHistory = true;
            WaitFor(() => !vm.IsLoading && vm.HeatmapChartWeeks.Count > 50, "long-range AllHistory load");
            Drain();
            window.UpdateLayout();
            Drain();
            Assert(heatmapScroll.ScrollableWidth > 20
                && Math.Abs(heatmapScroll.HorizontalOffset - heatmapScroll.ScrollableWidth) < 2.0,
                $"long-range heatmap did not auto-scroll to latest dates (offset={heatmapScroll.HorizontalOffset:0.0}, scrollable={heatmapScroll.ScrollableWidth:0.0})");

            // Scroll to an older historical position and click a historical tile -> must keep scroll position!
            var historicalOffset = Math.Max(24d, Math.Round(heatmapScroll.ScrollableWidth * 0.25));
            heatmapScroll.ScrollToHorizontalOffset(historicalOffset);
            Drain();
            Assert(Math.Abs(heatmapScroll.HorizontalOffset - historicalOffset) < 1.0,
                $"ScrollToHorizontalOffset did not move to historical offset (got {heatmapScroll.HorizontalOffset:0.0}, expected {historicalOffset:0.0})");

            var historicalTile = vm.HeatmapChartWeeks[10].Days.First(t => t.InRange);
            heatmapChart.SelectTileCommand!.Execute(historicalTile);
            Drain();
            window.UpdateLayout();
            Drain();
            Assert(vm.SelectedDetail is { ScopeBadge: "UTC 单日明细" }
                && Math.Abs(heatmapScroll.HorizontalOffset - historicalOffset) < 1.0,
                $"clicking historical week tile snapped heatmap back to latest (offset={heatmapScroll.HorizontalOffset:0.0}, expected={historicalOffset:0.0})");

            // Selecting a ranking row while scrolled to historical week must also keep scroll position.
            vm.SelectBarCommand.Execute(vm.BarItems[1]);
            Drain();
            Assert(Math.Abs(heatmapScroll.HorizontalOffset - historicalOffset) < 1.0,
                $"selecting ranking row snapped long-range heatmap back to latest (offset={heatmapScroll.HorizontalOffset:0.0}, expected={historicalOffset:0.0})");

            // Switching range from Last30Days -> AllHistory while Overview is hidden (e.g. Trends tab) must scroll to latest upon return!
            overview.Visibility = Visibility.Collapsed;
            Drain();
            vm.IsLast30Days = true;
            WaitFor(() => !vm.IsLoading && vm.HeatmapChartWeeks.Count <= 6, "switch to Last30Days while hidden");
            Drain();
            vm.IsAllHistory = true;
            WaitFor(() => !vm.IsLoading && vm.HeatmapChartWeeks.Count > 50, "switch to AllHistory while hidden");
            Drain();
            overview.Visibility = Visibility.Visible;
            Drain();
            window.UpdateLayout();
            Drain();
            Assert(Math.Abs(heatmapScroll.HorizontalOffset - heatmapScroll.ScrollableWidth) < 2.0,
                $"returning to Overview after long-range update while hidden did not scroll to latest (offset={heatmapScroll.HorizontalOffset:0.0}, scrollable={heatmapScroll.ScrollableWidth:0.0})");

            var dateUnknownBtn = (Button)overview.FindName("DateUnknownButton");
            Assert(dateUnknownBtn.IsVisible, "DateUnknownButton must appear when DateUnknownCell is present");
            dateUnknownBtn.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseEnterEvent });
            Drain();
            Assert(overlay.IsShowing, "DateUnknownButton MouseEnter did not bubble ChartHover to ChartTooltipOverlay");
            dateUnknownBtn.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseLeaveEvent });
            Drain();
            Assert(!overlay.IsShowing, "DateUnknownButton MouseLeave did not dismiss ChartTooltipOverlay");
            dateUnknownBtn.Command!.Execute(dateUnknownBtn.CommandParameter);
            Drain();
            Assert(vm.SelectedDetail is { ScopeBadge: "未归属日期" },
                "clicking DateUnknownButton did not drill down to DateUnknown detail");

            if (screenshots is not null)
                SaveWindow(window, screenshots, "usage-overview-longrange.png");

            // Restore 30d + re-select first row for narrow 460px compact screenshot & checks.
            vm.IsLast30Days = true;
            WaitFor(() => !vm.IsLoading && vm.HeatmapChartWeeks.Count <= 6, "restore Last30Days");
            Drain();
            vm.SelectBarCommand.Execute(vm.BarItems[0]);
            Drain();

            // 6. Narrow compact mode (460x780): KPI 2x2, compact margins/minHeight, legend & column headers collapsed, RankTitleMaxWidth=160.
            window.Width = 460;
            window.Height = 780;
            Drain();
            window.UpdateLayout();
            Drain();
            Assert(Grid.GetRow(firstKpi) == 0 && Grid.GetColumn(firstKpi) == 0
                && Grid.GetRow(costKpi) == 0 && Grid.GetColumn(costKpi) == 1
                && Grid.GetRow(turnKpi) == 1 && Grid.GetColumn(turnKpi) == 0
                && Grid.GetRow(cacheKpi) == 1 && Grid.GetColumn(cacheKpi) == 1,
                "compact overview KPI strip did not switch to 2x2");
            Assert(firstKpi.ActualWidth > 170 && firstKpi.ActualWidth < 240,
                $"compact 2x2 KPI width unexpected: {firstKpi.ActualWidth:0.0}");
            Assert(!heatmapLegend.IsVisible && !rankingHeaders.IsVisible
                && Math.Abs(heatmapChart.MinHeight - 124d) < 0.5
                && Math.Abs(overview.RankTitleMaxWidth - 160d) < 0.5,
                $"compact page layout flags mismatch (legend={heatmapLegend.IsVisible}, headers={rankingHeaders.IsVisible}, heatMinH={heatmapChart.MinHeight}, rankMax={overview.RankTitleMaxWidth})");
            // Ensure final week row and today's border stay completely unclipped inside HeatmapChart and HeatmapScroll at 460px width.
            Assert(heatmapChart.LastGridBounds.Bottom <= heatmapChart.ActualHeight - 2.0
                && heatmapChart.LastGridBounds.Bottom <= heatmapScroll.ViewportHeight - 1.0,
                $"narrow compact heatmap clipped bottom week row (gridBottom={heatmapChart.LastGridBounds.Bottom:0.0}, chartH={heatmapChart.ActualHeight:0.0}, viewportH={heatmapScroll.ViewportHeight:0.0}, weeks={vm.HeatmapChartWeeks.Count})");

            if (screenshots is not null)
                SaveWindow(window, screenshots, "usage-overview-narrow.png");

            // Restore wide mode and verify everything snaps back cleanly.
            window.Width = 1120;
            window.Height = 860;
            Drain();
            window.UpdateLayout();
            Drain();
            Assert(Grid.GetColumn(cacheKpi) == 3 && Grid.GetRow(cacheKpi) == 0
                && heatmapLegend.IsVisible && rankingHeaders.IsVisible
                && Math.Abs(overview.RankTitleMaxWidth - 340d) < 0.5,
                "restoring wide overview mode did not restore 4x1 KPI, legend, column headers, or RankTitleMaxWidth");

            Console.WriteLine("PASS: UsageDashboardOverviewView (4x1/2x2 KPI, partial footnote, heatmap palette/hover/drilldown/long-range scroll, ranking rows/marquee/quick-filter, Light/Dark/HC/Narrow)");
        }
        finally
        {
            SetPalette("Light");
            window.Close();
        }
    }

    private sealed class FixedExchangeRateProvider(ExchangeRateSnapshot? snapshot) : IExchangeRateProvider
    {
        public ExchangeRateSnapshot? TryReadCached() => snapshot;
        public Task<ExchangeRateSnapshot?> GetLatestAsync(CancellationToken cancellationToken = default) => Task.FromResult(snapshot);
    }

    private sealed class OverviewFixtureHub
    {
        public const string LongModelId = "claude-opus-4-6-ultra-extended-context-preview-enterprise-edition-20261210";
        public const string LongModelDisplay = $"anthropic / {LongModelId}";

        public Guid TeamId { get; } = Guid.NewGuid();
        public Guid FriendAId { get; } = Guid.NewGuid();
        public Guid FriendBId { get; } = Guid.NewGuid();
        public Guid FriendCId { get; } = Guid.NewGuid();
        public Guid FriendZeroId { get; } = Guid.NewGuid();
        public Guid FriendUnknownId { get; } = Guid.NewGuid();
        public DateOnly PeakDay { get; } = DateOnly.FromDateTime(DateTime.UtcNow.Date).AddDays(-3);
        public bool ForceCompleteSummary { get; set; }
        public ServiceGateway Gateway { get; }

        public OverviewFixtureHub()
        {
            var queries = SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name));
            var commands = SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name));
            var events = SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name));
            var admin = SearchChecksProxy.Make<IAdminService>((method, args) => method.Name switch
            {
                nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult
                {
                    Teams = [new TeamView { TeamId = TeamId, Name = "Code Party Fixture", CreatedAt = DateTimeOffset.UtcNow.AddDays(-60) }]
                }),
                nameof(IAdminService.GetTeamAgentsAsync) => Task.FromResult(new AgentsResult
                {
                    Agents =
                    [
                        MakeAgent(FriendAId, "合成甲"),
                        MakeAgent(FriendBId, "合成乙"),
                        MakeAgent(FriendCId, "合成丙"),
                        MakeAgent(FriendZeroId, "合成零"),
                        MakeAgent(FriendUnknownId, "合成未知")
                    ]
                }),
                nameof(IAdminService.GetUsageDashboardAsync) => Task.FromResult(BuildView((UsageDashboardQuery)args![1]!)),
                _ => throw new NotSupportedException(method.Name)
            });
            Gateway = new ServiceGateway(queries, commands, admin, events);
        }

        private AgentAdminView MakeAgent(Guid id, string name) => new()
        {
            AgentId = id,
            TeamId = TeamId,
            Name = name,
            Role = "developer",
            Responsibilities = "",
            Permissions = [],
            Archived = false,
            Version = 1
        };

        private UsageDashboardView BuildView(UsageDashboardQuery query)
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow.Date);
            var isAllHistory = query.From is null && query.To is null;
            var filterA = query.AgentIds is [var singleId] && singleId == FriendAId;
            var completeness = ForceCompleteSummary ? "complete" : "partial";

            var friendA = new UsageDashboardFriendView
            {
                AgentId = FriendAId,
                Name = "合成甲",
                InputTokens = Metric(5_210_000_000L, "reported", completeness),
                OutputTokens = Metric(60_000_000L, "reported", completeness),
                TotalTokens = Metric(5_270_000_000L, "reported", completeness),
                TurnCount = 1239,
                RunCount = 240,
                Completeness = completeness,
                MissingDimensions = ForceCompleteSummary ? [] : ["cost"],
                Sources = ["receiver_usage_ledger"],
                CacheHits = CacheHit(0.988d, 5_210_000_000L, 5_147_480_000L, 1200, 1239, "estimated", completeness),
                CostByCurrency = [Cost("CNY", "3240.8", completeness), Cost("USD", "411.20", completeness)],
                LifetimeCostByCurrency = [Cost("CNY", "4180.4", "complete"), Cost("USD", "465.00", "complete")]
            };
            var friendB = new UsageDashboardFriendView
            {
                AgentId = FriendBId,
                Name = "合成乙",
                InputTokens = Metric(4_810_000_000L, "reported", "complete"),
                OutputTokens = Metric(40_000_000L, "reported", "complete"),
                TotalTokens = Metric(4_850_000_000L, "reported", "complete"),
                TurnCount = 904,
                RunCount = 180,
                Completeness = "complete",
                Sources = ["receiver_usage_ledger"],
                CacheHits = CacheHit(0.991d, 4_810_000_000L, 4_766_710_000L, 904, 904, "reported", "complete"),
                CostByCurrency = [Cost("CNY", "377.3", "complete")],
                LifetimeCostByCurrency = [Cost("CNY", "520.0", "complete")]
            };
            var friendC = new UsageDashboardFriendView
            {
                AgentId = FriendCId,
                Name = "合成丙",
                InputTokens = Metric(4_380_000_000L, "reported", completeness),
                OutputTokens = Metric(30_000_000L, "reported", completeness),
                TotalTokens = Metric(4_410_000_000L, "reported", completeness),
                TurnCount = 1061,
                RunCount = 210,
                Completeness = completeness,
                Sources = ["receiver_usage_ledger"],
                CacheHits = CacheHit(0.982d, 4_380_000_000L, 4_301_160_000L, 1020, 1061, "reported", completeness),
                CostByCurrency = [Cost("CNY", "5145.8", completeness)],
                LifetimeCostByCurrency = [Cost("CNY", "5890.0", completeness)]
            };
            var friendZero = new UsageDashboardFriendView
            {
                AgentId = FriendZeroId,
                Name = "合成零",
                InputTokens = Metric(0, "reported", "complete"),
                OutputTokens = Metric(0, "reported", "complete"),
                TotalTokens = Metric(0, "reported", "complete"),
                TurnCount = 2,
                RunCount = 0,
                Completeness = "complete",
                Sources = ["receiver_usage_ledger"],
                CostByCurrency = []
            };
            var friendUnknown = new UsageDashboardFriendView
            {
                AgentId = FriendUnknownId,
                Name = "合成未知",
                InputTokens = Metric(null, "unknown", "unknown"),
                OutputTokens = Metric(null, "unknown", "unknown"),
                TotalTokens = Metric(null, "unknown", "unknown"),
                TurnCount = 14,
                RunCount = 3,
                Completeness = "unknown",
                MissingDimensions = ["usage", "cost"],
                Sources = [],
                CostByCurrency = []
            };

            var friends = filterA
                ? new[] { friendA }
                : new[] { friendA, friendB, friendC, friendZero, friendUnknown };

            var models = new[]
            {
                new UsageDashboardModelView
                {
                    Provider = "anthropic",
                    ModelId = LongModelId,
                    InputTokens = Metric(8_900_000_000L, "reported", completeness),
                    OutputTokens = Metric(82_000_000L, "reported", completeness),
                    TotalTokens = Metric(8_982_000_000L, "reported", completeness),
                    TurnCount = 2100,
                    RunCount = 410,
                    Completeness = completeness,
                    Sources = ["receiver_usage_ledger"],
                    CostByCurrency = [Cost("CNY", "7420.5", completeness)]
                },
                new UsageDashboardModelView
                {
                    Provider = "openai",
                    ModelId = "gpt-5",
                    InputTokens = Metric(5_500_000_000L, "reported", "complete"),
                    OutputTokens = Metric(48_000_000L, "reported", "complete"),
                    TotalTokens = Metric(5_548_000_000L, "reported", "complete"),
                    TurnCount = 1104,
                    RunCount = 220,
                    Completeness = "complete",
                    Sources = ["receiver_usage_ledger"],
                    CostByCurrency = [Cost("USD", "318.2", "complete")]
                },
                new UsageDashboardModelView
                {
                    Provider = null,
                    ModelId = null,
                    ModelUnknown = true,
                    InputTokens = Metric(null, "unknown", "unknown"),
                    OutputTokens = Metric(null, "unknown", "unknown"),
                    TotalTokens = Metric(null, "unknown", "unknown"),
                    TurnCount = 14,
                    RunCount = 3,
                    Completeness = "unknown",
                    MissingDimensions = ["usage", "cost"],
                    Sources = [],
                    CostByCurrency = []
                }
            };

            var days = new List<UsageDashboardDayView>();
            if (isAllHistory)
            {
                // 68 weeks span (~476 days) so horizontal ScrollViewer always overflows and auto-scrolls to right end.
                for (var offset = 470; offset >= 0; offset -= 4)
                {
                    var d = today.AddDays(-offset);
                    var scale = (offset % 16) switch { 0 => 4, 4 => 3, 8 => 2, _ => 1 };
                    days.Add(MakeDay(d, scale * 220_000_000L, scale * 32, scale % 2 == 0 && !ForceCompleteSummary));
                }
                days.Add(new UsageDashboardDayView
                {
                    Date = null,
                    DateUnknown = true,
                    InputTokens = Metric(95_000_000L, "reported", "partial"),
                    OutputTokens = Metric(5_000_000L, "reported", "partial"),
                    TotalTokens = Metric(100_000_000L, "reported", "partial"),
                    TurnCount = 19,
                    RunCount = 4,
                    Completeness = "partial",
                    Sources = ["receiver_usage_ledger"],
                    CostByCurrency = [Cost("CNY", "42.5", "partial")]
                });
            }
            else
            {
                int[] pattern = [0, 0, 1, 2, 2, 0, 1, 3, 4, 2, 1, 0, 2, 3, 4, 4, 3, 2, 1, 3, 2, 4, 3, 2, 1, 2, 4, 3, 2, 1];
                for (var i = 0; i < pattern.Length; i++)
                {
                    var d = today.AddDays(-(pattern.Length - 1 - i));
                    var lvl = d == PeakDay ? 4 : pattern[i];
                    if (lvl == 0) continue;
                    days.Add(MakeDay(d, lvl * 310_000_000L, lvl * 42, !ForceCompleteSummary && (i % 3 == 0)));
                }
            }

            return new UsageDashboardView
            {
                TeamId = TeamId,
                From = query.From,
                To = query.To,
                GeneratedAt = DateTimeOffset.UtcNow,
                TokenBasis = "receiver_usage_ledger",
                DateBasis = "utc_day",
                CostBasis = "receiver_configured_prices",
                InputTokens = filterA ? friendA.InputTokens : Metric(14_400_000_000L, "reported", completeness),
                OutputTokens = filterA ? friendA.OutputTokens : Metric(130_000_000L, "reported", completeness),
                TotalTokens = filterA ? friendA.TotalTokens : Metric(14_530_000_000L, "reported", completeness),
                TurnCount = filterA ? friendA.TurnCount : 3218,
                RunCount = filterA ? friendA.RunCount : 633,
                Completeness = completeness,
                MissingDimensions = ForceCompleteSummary ? [] : ["usage", "cost"],
                Sources = ["receiver_usage_ledger"],
                CacheHits = filterA
                    ? friendA.CacheHits
                    : CacheHit(0.987d, 14_400_000_000L, 14_215_350_000L, 3124, 3218, "estimated", completeness),
                CostByCurrency = filterA
                    ? friendA.CostByCurrency
                    : [Cost("CNY", "8763.9", completeness), Cost("USD", "411.20", completeness)],
                LifetimeCostByCurrency = filterA
                    ? friendA.LifetimeCostByCurrency
                    : [Cost("CNY", "10590.4", "complete"), Cost("USD", "465.00", "complete")],
                Friends = friends,
                ByModel = models,
                ByDay = days
            };
        }

        private static UsageDashboardDayView MakeDay(DateOnly date, long totalTokens, long turns, bool partial)
        {
            var inp = (long)(totalTokens * 0.96);
            var outp = totalTokens - inp;
            var comp = partial ? "partial" : "complete";
            return new UsageDashboardDayView
            {
                Date = date,
                InputTokens = Metric(inp, "reported", comp),
                OutputTokens = Metric(outp, "reported", comp),
                TotalTokens = Metric(totalTokens, "reported", comp),
                TurnCount = turns,
                RunCount = Math.Max(1, turns / 3),
                Completeness = comp,
                Sources = ["receiver_usage_ledger"],
                CacheHits = CacheHit(0.98d, inp, (long)(inp * 0.98), (int)turns, (int)turns, "reported", comp),
                CostByCurrency = [Cost("CNY", (totalTokens / 1_000_000m * 0.72m).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), comp)]
            };
        }

        private static UsageMetricSummary Metric(long? value, string quality, string completeness) => new()
        {
            Value = value,
            Quality = quality,
            Completeness = completeness
        };

        private static UsageDashboardCostSummary Cost(string currency, string amount, string completeness) => new()
        {
            Currency = currency,
            Amount = amount,
            Quality = "estimated",
            Completeness = completeness,
            Source = "receiver.configured_prices",
            UpdatedAt = DateTimeOffset.UtcNow
        };

        private static UsageCacheHitSummary CacheHit(double rate, long input, long cached, int samples, int records, string quality, string completeness) => new()
        {
            HitRate = rate,
            InputTokens = input.ToString(System.Globalization.CultureInfo.InvariantCulture),
            CachedInputTokens = cached.ToString(System.Globalization.CultureInfo.InvariantCulture),
            SampleCount = samples,
            RecordCount = records,
            EstimatedSampleCount = quality == "estimated" ? Math.Min(12, samples) : 0,
            Quality = quality,
            Completeness = completeness,
            Sources = ["receiver_usage_ledger"],
            EstimatedSources = quality == "estimated" ? ["receiver_usage_ledger"] : []
        };
    }

    private static void SetPalette(string name)
    {
        Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{name}.xaml")
        });
    }

    private static void SaveWindow(Window window, string directory, string fileName)
    {
        Directory.CreateDirectory(directory);
        window.UpdateLayout();
        Drain();
        var dpi = VisualTreeHelper.GetDpi(window);
        var width = Math.Max(1, (int)Math.Round(window.ActualWidth * dpi.DpiScaleX));
        var height = Math.Max(1, (int)Math.Round(window.ActualHeight * dpi.DpiScaleY));
        var rtb = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        rtb.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(Path.Combine(directory, fileName));
        encoder.Save(fs);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed)
                yield return typed;
            foreach (var sub in Descendants<T>(child))
                yield return sub;
        }
    }

    private static void Pump(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            Drain();
            Thread.Sleep(10);
        }
        task.GetAwaiter().GetResult();
        Drain();
    }

    private static void WaitFor(Func<bool> predicate, string label)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!predicate() && DateTime.UtcNow < deadline)
        {
            Drain();
            Thread.Sleep(10);
        }
        Assert(predicate(), $"timed out waiting for: {label}");
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
