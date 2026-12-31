using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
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
        var previousContext = SynchronizationContext.Current;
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
        var window = new UsageDashboardWindow(vm)
        {
            Width = 1140, Height = 890, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -18000, Top = 30, ShowActivated = false, ShowInTaskbar = false
        };
        window.Show();
        try
        {
            WaitFor(() => vm.HasLoadedView && !vm.IsLoading && vm.LedgerRows.Count == 5, "overview load");
            var metrics = (UniformGrid)window.FindName("LedgerMetrics");
            var activity = (UsageActivityView)window.FindName("ActivityView");
            T Chart<T>(string name) where T : FrameworkElement => (T)activity.FindName(name);
            var calendar = Chart<UniformGrid>("Calendar");
            var bars = Chart<UniformGrid>("Bars");
            var calendarPanel = Chart<Border>("CalendarPanel");
            var pageRange = Chart<TextBlock>("PageRange");
            var undated = Chart<Button>("Undated");
            var popup = Chart<Popup>("DayPopup");
            var earlier = Chart<Button>("Earlier");
            var later = Chart<Button>("Later");
            var pager = Chart<StackPanel>("Pager");
            var cards = metrics.Children.OfType<RadioButton>().ToArray();

            void Metric(string key)
            {
                var radio = cards.Single(button => Equals(button.Tag, key));
                ((ISelectionItemProvider)new RadioButtonAutomationPeer(radio).GetPattern(PatternInterface.SelectionItem)!).Select();
                Drain();
                Assert(vm.LedgerMetric == key && radio.IsChecked == true, $"Cannot select {key} from the metric strip");
            }

            static void Invoke(Button button)
            {
                Assert(button.IsVisible && button.IsEnabled, $"{button.Name} unavailable");
                ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
                Drain();
            }

            static ToggleButton Day(UniformGrid grid, DateOnly date) => grid.Children.OfType<ToggleButton>().Single(button =>
                button.IsEnabled && AutomationProperties.GetName(button).StartsWith($"{date:yyyy-MM-dd}", StringComparison.Ordinal));

            void ToggleDay(ToggleButton button, DateOnly? expected)
            {
                ((IToggleProvider)new ToggleButtonAutomationPeer(button).GetPattern(PatternInterface.Toggle)!).Toggle();
                WaitFor(() => !vm.LedgerDayLoading && vm.LedgerDay == expected, "day filter change");
                Assert(vm.LedgerDayError is null, "The selected day failed to load");
            }

            Assert(metrics.IsVisible && metrics.Columns == 4 && cards.Length == 4 && cards.All(c => c.IsVisible)
                && activity.IsVisible && Grid.GetColumn(calendarPanel) == 1 && Grid.GetRow(calendarPanel) == 0,
                "The wide window must display four metrics and the calendar beside the trend");
            Assert(vm.IsSummaryPartial && !string.IsNullOrEmpty(vm.LedgerNotice)
                && vm.LedgerTotal is { Tokens: 14_530_000_000L, TurnsText: "3,218" }
                && vm.LedgerEstimate!.Value.StartsWith("CNY ", StringComparison.Ordinal)
                && vm.LedgerCache!.Value.StartsWith("≈", StringComparison.Ordinal),
                "Partial results lost their notice, currency, totals or estimated cache qualifier");
            Assert(vm.LedgerRows.Single(row => row.Name == "合成零") is { TotalText: "0", CostText: "0.00", TurnsText: "2" }
                && vm.LedgerRows.Single(row => row.Name == "合成未知") is { TotalText: "—", CostText: "—", CacheText: "—" },
                "Missing and explicitly zero metrics must remain distinct");
            Assert(vm.ModelOptions.Any(option => option.DisplayName == OverviewFixtureHub.LongModelDisplay),
                "Long model identifier was lost in the filter catalog");

            var peak = hub.PeakDay;
            var cell = Day(calendar, peak);
            var bar = Day(bars, peak);
            var initial = vm.GetActivityPage(0)!;
            Assert(!pager.IsVisible && calendar.Columns == 7 && calendar.Children.Count % 7 == 0 && bars.Children.Count == 30
                && calendar.Children.OfType<ToggleButton>().Count(button => button.IsEnabled) == 30
                && calendar.Children.IndexOf(cell) % 7 == ((int)peak.DayOfWeek + 6) % 7,
                "Calendar columns must start on Monday and align with the 30 local bars");
            Assert(initial.Days.Single(d => d.Date == peak.AddDays(2)) is { Value: 0m, HasRecord: true }
                && initial.Days.First(d => d.InRange) is { Value: null, HasRecord: false },
                "A missing date was filled with a reported zero or a recorded zero was discarded");
            var tip = AutomationProperties.GetName(cell);
            Assert(cell.ToolTip is null && bar.ToolTip is null && tip.Contains("1,240,000,000", StringComparison.Ordinal)
                && tip.Contains("98.0%", StringComparison.Ordinal) && tip == AutomationProperties.GetName(bar),
                "Trend and calendar should show the same exact daily values");
            cell.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseEnterEvent });
            Assert(!popup.IsOpen && Equals(bar.Tag, "linked") && Equals(cell.Tag, "linked"), "Hover did not highlight both representations of a day");
            cell.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseLeaveEvent });
            Assert(bar.Tag is null && cell.Tag is null, "Linked hover remained after leaving the calendar");

            if (screenshots is not null)
            {
                foreach (var palette in new[] { "Light", "Dark", "HighContrast" })
                {
                    SetPalette(palette);
                    SaveWindow(window, screenshots, $"usage-overview-{palette.ToLowerInvariant()}.png");
                }
                SetPalette("Light");
                Drain();
            }

            ToggleDay(Day(calendar, peak), peak);
            Drain();
            Assert(popup.IsOpen && ReferenceEquals(popup.PlacementTarget, cell)
                && popup.DataContext is UsageActivityDay { Facts.Length: 4 } detail
                && detail.Facts.Select(f => f.Icon).Distinct().Count() == 4
                && detail.Facts[0].Value == "1,240,000,000" && detail.Facts[3].Value == "98.0%",
                "Clicking a day must show the exact date metrics and four distinct icons");
            AssertDayPopupGap(popup, cell);
            if (screenshots is not null)
            {
                SaveWindow((FrameworkElement)popup.Child, screenshots, "usage-day-popup.png");
                SaveWindow(window, screenshots, "usage-day-selection.png", popup);
            }
            PopupEscapeChecks.Press(cell);
            Drain();
            Assert(!popup.IsOpen && vm.LedgerDay == peak && window.IsVisible, "Escape must dismiss the popup before the selection");
            Assert(Day(bars, peak).IsChecked == true && Day(calendar, peak).IsTabStop
                && vm.LedgerTotal is { Tokens: 1_240_000_000L, TurnsText: "168" } && vm.IsLast30Days,
                "The calendar did not select the matching bar, query its day and retain the original scope");
            foreach (var (key, value) in new[] { ("cost", 892.8m), ("turns", 168m), ("rate", 98m), ("tokens", 1_240_000_000m) })
            {
                Metric(key);
                Assert(vm.GetActivityPage(0)!.Days.Single(d => d.Date == peak).Value == value
                    && Day(bars, peak).IsChecked == true && Day(calendar, peak).IsChecked == true,
                    $"The {key} chart lost either the selected date or its daily value");
            }
            ToggleDay(Day(bars, peak), null);
            Assert(Day(calendar, peak).IsChecked == false && vm.LedgerTotal?.Tokens == 14_530_000_000L,
                "Toggling the same bar did not restore all days");

            var friend = (ComboBox)window.FindName("FriendSelector");
            friend.SetCurrentValue(ComboBox.SelectedItemProperty, vm.FriendOptions.Single(o => o.AgentId == hub.FriendAId));
            WaitFor(() => !vm.IsLoading && vm.LedgerRows.Count == 1, "friend scope");
            Assert(vm.LedgerRows[0].Name == "合成甲" && vm.LedgerTotal?.Tokens == 5_270_000_000L,
                "The friend selector did not scope the overview and ledger together");
            hub.ForceCompleteSummary = true;
            Invoke((Button)window.FindName("ResetFiltersButton"));
            WaitFor(() => !vm.IsLoading && !vm.IsSingleFriendSelected && !vm.IsSummaryPartial && !vm.IsSummaryUnknown,
                "complete summary reload");
            Assert(string.IsNullOrEmpty(vm.LedgerNotice), "Complete results kept the partial-data notice");

            hub.ForceCompleteSummary = false;
            hub.WithoutCacheSamples = true;
            Pump(vm.RefreshAsync());
            Metric("rate");
            Assert(Chart<StackPanel>("EmptyChart").IsVisible && bars.Children.Count == 0 && vm.LedgerCache?.Value == "—"
                && Chart<TextBlock>("EmptyText").Text == Loc.F("Usage.Activity.Missing", Loc.T("Usage.CacheHit.Title")),
                "No paired samples must show an unavailable rate instead of a zero chart");
            Invoke(Chart<Button>("ShowTurns"));
            Assert(vm.LedgerMetric == "turns" && bars.Children.Count == 30 && Chart<Grid>("Chart").IsVisible,
                "The missing-metric action failed to expose recorded turns");
            hub.WithoutCacheSamples = false;
            Metric("tokens");

            vm.IsAllHistory = true;
            WaitFor(() => !vm.IsLoading && vm.GetActivityPage(0) is { Count: > 10 } && pager.IsVisible, "long range");
            var latest = vm.GetActivityPage(0)!;
            var recentRange = pageRange.Text;
            Assert(earlier.IsEnabled && !later.IsEnabled && !string.IsNullOrEmpty(recentRange)
                && Day(calendar, latest.End).IsVisible && undated.IsVisible && undated.ToolTip is null && AutomationProperties.GetName(undated) is string details
                && details.Contains(Loc.T("Usage.0237"), StringComparison.Ordinal) && details.Contains("100,000,000", StringComparison.Ordinal),
                "History must open at the latest day and keep non-dated usage outside the calendar");
            Invoke(undated);
            Assert(popup.IsOpen && popup.DataContext == undated.DataContext && !vm.HasLedgerDay,
                "Undated details should open without selecting a calendar day");
            for (var page = 1; page < latest.Count; page++) Invoke(earlier);
            Assert(!popup.IsOpen, "Paging left a stale popup");
            var oldestRange = pageRange.Text;
            Assert(!earlier.IsEnabled && later.IsEnabled && oldestRange != recentRange
                && latest.End.DayNumber - latest.Start.DayNumber > 450 && Day(calendar, latest.Start).IsVisible,
                "The full history must be reachable from the paging buttons");
            ToggleDay(Day(calendar, latest.Start), latest.Start);
            Metric("turns");
            Assert(pageRange.Text == oldestRange && Day(bars, latest.Start).IsChecked == true
                && vm.LedgerTotal?.Tokens == 220_000_000L, "Day selection or metric change jumped to recent history");
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-overview-longrange.png");
            Invoke(later);
            Assert(pageRange.Text != oldestRange && vm.LedgerDay == latest.Start, "Paging changed the selected date");
            Invoke(earlier);
            Assert(Day(calendar, latest.Start).IsChecked == true, "Returning to the selected day lost its highlight");
            PopupEscapeChecks.Press(Day(calendar, latest.Start));
            Drain();
            Assert(window.IsVisible && !vm.HasLedgerDay && pageRange.Text == oldestRange, "Escape must clear just the selected day");

            vm.IsLast30Days = true;
            WaitFor(() => !vm.IsLoading && !pager.IsVisible && !undated.IsVisible, "bounded range");
            vm.IsAllHistory = true;
            WaitFor(() => !vm.IsLoading && pager.IsVisible && pageRange.Text == recentRange, "history opens on latest page");
            vm.IsLast30Days = true;
            WaitFor(() => !vm.IsLoading && !pager.IsVisible, "restore 30 days");
            Metric("tokens");
            window.Width = 420;
            window.Height = 780;
            Drain();
            window.UpdateLayout();
            Drain();
            var scroll = (ScrollViewer)window.FindName("DashboardScroll");
            Assert(metrics.Columns == 2 && Grid.GetColumn(calendarPanel) == 0 && Grid.GetRow(calendarPanel) == 1
                && scroll.ScrollableWidth == 0 && calendar.Children.OfType<ToggleButton>().All(button =>
                {
                    var corner = button.TranslatePoint(new Point(button.ActualWidth, button.ActualHeight), activity);
                    return button.ActualWidth > 0 && button.ActualHeight > 0
                        && corner.X <= activity.ActualWidth + 1 && corner.Y <= activity.ActualHeight + 1;
                }), "Compact metrics and calendar must stack without clipping the final column or week");
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-overview-narrow.png");
            window.Width = 1140;
            window.Height = 890;
            Drain();
            Assert(metrics.Columns == 4 && Grid.GetColumn(calendarPanel) == 1 && Grid.GetRow(calendarPanel) == 0,
                "Widening the window did not restore side-by-side charts");
            Console.WriteLine("PASS: dashboard metrics, linked calendar and trend, missing samples, history paging and compact layout");
        }
        finally
        {
            window.Close();
            SetPalette("Light");
            SynchronizationContext.SetSynchronizationContext(previousContext);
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
        public DateOnly PeakDay { get; } = DateOnly.FromDateTime(DateTime.Today).AddDays(-3);
        public bool ForceCompleteSummary { get; set; }
        public bool WithoutCacheSamples { get; set; }
        private IReadOnlyList<UsageDashboardDayView> periodDays = [];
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
            if (query.From is { } from && query.To?.LocalDateTime.Date == from.LocalDateTime.Date.AddDays(1))
            {
                // A day query has its own totals. Keep the period response for paging and cancellation.
                var day = periodDays.Single(d => d.Date == DateOnly.FromDateTime(from.LocalDateTime));
                return new UsageDashboardView
                {
                    TeamId = TeamId, From = query.From, To = query.To, GeneratedAt = DateTimeOffset.UtcNow,
                    TokenBasis = "receiver_usage_ledger", DateBasis = "utc_day", CostBasis = "receiver_configured_prices",
                    InputTokens = day.InputTokens, OutputTokens = day.OutputTokens, TotalTokens = day.TotalTokens,
                    TurnCount = day.TurnCount, RunCount = day.RunCount, Completeness = day.Completeness,
                    CostByCurrency = day.CostByCurrency, CacheHits = day.CacheHits, ByDay = [day]
                };
            }

            var today = PeakDay.AddDays(3);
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
                // Keep a sparse history spanning over 65 weeks, plus a non-dated bucket.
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
                    if (d == PeakDay.AddDays(2))
                    {
                        days.Add(MakeDay(d, 0, 2, false) with { CacheHits = null, CostByCurrency = [] });
                        continue;
                    }
                    var lvl = d == PeakDay ? 4 : pattern[i];
                    if (lvl == 0) continue;
                    days.Add(MakeDay(d, lvl * 310_000_000L, lvl * 42, !ForceCompleteSummary && (i % 3 == 0)));
                }
            }

            if (WithoutCacheSamples)
            {
                days = days.Select(d => d with { CacheHits = null }).ToList();
                friends = friends.Select(f => f with { CacheHits = null }).ToArray();
            }
            periodDays = days;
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
                CacheHits = WithoutCacheSamples ? null : filterA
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
        var dictionaries = Application.Current.Resources.MergedDictionaries;
        var existing = dictionaries.FirstOrDefault(d => d.Source?.OriginalString.Contains("Themes/Palette.", StringComparison.OrdinalIgnoreCase) == true);
        var palette = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{name}.xaml")
        };
        if (existing is null) dictionaries.Add(palette);
        else dictionaries[dictionaries.IndexOf(existing)] = palette;
        Drain();
    }

    internal static void AssertDayPopupGap(Popup popup, FrameworkElement cell)
    {
        var card = (FrameworkElement)popup.Child;
        var top = cell.PointToScreen(new Point()).Y;
        var bottom = cell.PointToScreen(new Point(0, cell.ActualHeight)).Y;
        var cardTop = card.PointToScreen(new Point()).Y;
        var cardBottom = card.PointToScreen(new Point(0, card.ActualHeight)).Y;
        // The popup already has 8 DIP shadow padding around its 5 DIP pointer.
        var gap = Math.Max(top - cardBottom, cardTop - bottom);
        Assert(popup.IsOpen && ReferenceEquals(popup.PlacementTarget, cell) && Math.Abs(gap) <= 2,
            $"Day details should sit next to the clicked button, got a {gap:F1}px gap before shadow padding");
    }

    internal static void SaveWindow(FrameworkElement window, string directory, string fileName, Popup? popup = null)
    {
        Directory.CreateDirectory(directory);
        window.UpdateLayout();
        Drain();
        var dpi = VisualTreeHelper.GetDpi(window);
        var width = Math.Max(1, (int)Math.Round(window.ActualWidth * dpi.DpiScaleX));
        var height = Math.Max(1, (int)Math.Round(window.ActualHeight * dpi.DpiScaleY));
        var rtb = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        rtb.Render(window);
        if (popup is { Child: FrameworkElement card, PlacementTarget: FrameworkElement target })
        {
            var rect = popup.PlacementRectangle.IsEmpty ? new Rect(target.RenderSize) : popup.PlacementRectangle;
            var placement = popup.CustomPopupPlacementCallback(
                new Size(card.ActualWidth * dpi.DpiScaleX, card.ActualHeight * dpi.DpiScaleY),
                new Size(rect.Width * dpi.DpiScaleX, rect.Height * dpi.DpiScaleY), default)[0].Point;
            var origin = target.TranslatePoint(new Point(placement.X / dpi.DpiScaleX, rect.Top + placement.Y / dpi.DpiScaleY), window);
            Assert(origin.X >= -1 && origin.X + card.ActualWidth <= window.ActualWidth + 1,
                "Day details extend beyond the dashboard");
            var layer = new DrawingVisual();
            using (var dc = layer.RenderOpen())
                dc.DrawRectangle(new VisualBrush(card) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(card.RenderSize) },
                    null, new Rect(origin, card.RenderSize));
            rtb.Render(layer);
        }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(Path.Combine(directory, fileName));
        encoder.Save(fs);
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
        Drain();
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
