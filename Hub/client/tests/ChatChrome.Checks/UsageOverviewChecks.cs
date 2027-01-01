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

            static Button Day(UniformGrid grid, DateOnly date) => grid.Children.OfType<Button>().Single(button =>
                button.IsEnabled && AutomationProperties.GetName(button).StartsWith($"{date:yyyy-MM-dd}", StringComparison.Ordinal));

            static void PressDay(Button button, Key key)
            {
                var source = PresentationSource.FromVisual(button)!;
                var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                button.RaiseEvent(args);
                if (!args.Handled)
                {
                    args.RoutedEvent = Keyboard.KeyDownEvent;
                    button.RaiseEvent(args);
                }
                button.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Keyboard.KeyUpEvent });
                Drain();
            }

            void ApplyDay(DateOnly? expected)
            {
                vm.SelectLedgerDay(expected);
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
                && calendar.Children.OfType<Button>().Count(button => button.IsEnabled) == 30
                && calendar.Children.IndexOf(cell) % 7 == ((int)peak.DayOfWeek + 6) % 7,
                "Calendar columns must start on Monday and align with the 30 local bars");
            Assert(initial.Days.Single(d => d.Date == peak.AddDays(2)) is { Value: 0m, HasRecord: true }
                && initial.Days.First(d => d.InRange) is { Value: null, HasRecord: false },
                "A missing date was filled with a reported zero or a recorded zero was discarded");
            var tip = AutomationProperties.GetName(cell);
            Assert(cell.ToolTip is null && bar.ToolTip is null && AutomationProperties.GetHelpText(cell) == Loc.T("Usage.0331")
                && tip.Contains("1,240,000,000", StringComparison.Ordinal)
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

            var requests = hub.DashboardRequests;
            var periodTotal = vm.LedgerTotal;
            Invoke(cell);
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
            Invoke(Day(bars, initial.Start));
            Assert(popup.IsOpen && popup.PlacementTarget == Day(bars, initial.Start)
                && popup.DataContext is UsageActivityDay { HasRecord: false } empty && empty.Note == Loc.T("Usage.0135"),
                "An empty date should show the missing-data note on the new target");
            Invoke(bar);
            AssertDayPopupGap(popup, bar);
            PressDay(bar, Key.Left);
            var previous = Day(bars, peak.AddDays(-1));
            Assert(!popup.IsOpen && previous.IsTabStop && !bar.IsTabStop, "Arrow navigation did not move the chart tab stop");
            PressDay(previous, Key.Enter);
            Assert(popup.IsOpen && popup.PlacementTarget == previous && popup.DataContext is UsageActivityDay prior
                && prior.Date == peak.AddDays(-1), "Enter failed to reveal the previous bar's details");
            PopupEscapeChecks.Press(previous);
            Drain();
            Assert(!popup.IsOpen && window.IsVisible && !vm.HasLedgerDay && hub.DashboardRequests == requests
                && ReferenceEquals(vm.LedgerTotal, periodTotal) && !Selector.GetIsSelected(bar) && !Selector.GetIsSelected(cell),
                "Opening, navigating or dismissing day details changed the scope or reloaded the period");
            ApplyDay(peak);
            Assert(Selector.GetIsSelected(bar) && cell.IsTabStop
                && vm.LedgerTotal is { Tokens: 1_240_000_000L, TurnsText: "168" } && vm.IsLast30Days,
                "The selected day did not mark the matching bar and retain the original chart scope");
            foreach (var (key, value) in new[] { ("cost", 892.8m), ("turns", 168m), ("rate", 98m), ("tokens", 1_240_000_000m) })
            {
                Metric(key);
                Assert(vm.GetActivityPage(0)!.Days.Single(d => d.Date == peak).Value == value
                    && Selector.GetIsSelected(Day(bars, peak)) && Selector.GetIsSelected(Day(calendar, peak)),
                    $"The {key} chart lost either the selected date or its daily value");
            }
            ApplyDay(null);
            Assert(!Selector.GetIsSelected(cell) && vm.LedgerTotal?.Tokens == 14_530_000_000L,
                "Clearing the selected day did not restore all days");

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

            var scale = Chart<Button>("ChangeScale");
            var height = activity.ActualHeight;
            var weekStart = hub.PeakDay.AddDays(-86);
            Assert(vm.TryApplyCustomRange(weekStart.ToString("yyyy-MM-dd"), weekStart.AddDays(89).ToString("yyyy-MM-dd")),
                "90-day range was rejected");
            WaitFor(() => !vm.IsLoading && scale.IsVisible && vm.GetActivityPage(0)?.Unit == UsageActivityUnit.Week, "weekly aggregation");
            Drain();
            var weekly = vm.GetActivityPage(0)!;
            Assert(!pager.IsVisible && weekly.Days.Length is 13 or 14 && calendar.Children.Count == weekly.Days.Length
                && bars.Children.Count == weekly.Days.Length && weekly.Days[0].Date == weekStart
                && weekly.Days[^1].End == weekStart.AddDays(89)
                && weekly.Days.Skip(1).All(d => d.Date.DayOfWeek == DayOfWeek.Monday)
                && weekly.Days.Zip(weekly.Days.Skip(1)).All(pair => pair.First.End.AddDays(1) == pair.Second.Date)
                && weekly.Days.Sum(d => d.Value) == vm.CurrentView!.TotalTokens.Value
                && Math.Abs(activity.ActualHeight - height) < 1, "weekly bins changed height, omitted data or crossed the query boundary");
            requests = hub.DashboardRequests;
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-activity-week-grid.png");
            const int weekIndex = 9;
            var weekButton = (Button)calendar.Children[weekIndex];
            Invoke(weekButton);
            Assert(popup.IsOpen && popup.DataContext is UsageActivityDay week && week.Date == weekly.Days[weekIndex].Date
                && week.End == weekly.Days[weekIndex].End && week.Title.Contains(week.End.ToString("yyyy-MM-dd"))
                && hub.DashboardRequests == requests && !vm.HasLedgerDay, "weekly details queried another date or omitted their range");
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-activity-week.png", popup);
            PressDay(weekButton, Key.Right);
            Assert(!popup.IsOpen && ((Button)calendar.Children[weekIndex + 1]).IsTabStop && hub.DashboardRequests == requests,
                "keyboard navigation must move one aggregate at a time");
            CheckActivityPeriods(vm, Metric);
            Metric("tokens");
            vm.IsAllHistory = true;
            WaitFor(() => !vm.IsLoading && vm.GetActivityPage(0)?.Unit == UsageActivityUnit.Month && !pager.IsVisible, "full history overview");
            Drain();
            var monthly = vm.GetActivityPage(0)!;
            requests = hub.DashboardRequests;
            Assert(monthly.Days.Length is >= 15 and <= 18 && monthly.Days[0].Date == monthly.Start && monthly.Days[^1].End == monthly.End
                && monthly.Days.Skip(1).All(d => d.Date.Day == 1)
                && monthly.Days.Sum(d => d.Value) + monthly.Undated?.Value == vm.CurrentView!.TotalTokens.Value
                && Math.Abs(activity.ActualHeight - height) < 1 && undated.IsVisible,
                "monthly history duplicated undated data, changed height or lost a partial month");
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-activity-month.png");
            var inMonth = monthly.Start.AddDays(4);
            ApplyDay(inMonth);
            var bucket = Array.FindIndex(monthly.Days, d => d.Contains(inMonth));
            Assert(Selector.GetIsSelected(calendar.Children[bucket]) && Selector.GetIsSelected(bars.Children[bucket]),
                "a date inside a month must mark both matching cells");
            ApplyDay(null);
            requests = hub.DashboardRequests;
            Invoke(scale);
            var latest = vm.GetActivityPage(0, daily: true)!;
            Assert(latest.Count > 10 && pager.IsVisible && hub.DashboardRequests == requests
                && Math.Abs(activity.ActualHeight - height) < 1, "local daily inspection changed height or queried the server");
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
            ApplyDay(latest.Start);
            Metric("turns");
            Assert(pageRange.Text == oldestRange && Selector.GetIsSelected(Day(bars, latest.Start))
                && vm.LedgerTotal?.Tokens == 220_000_000L, "Day selection or metric change jumped to recent history");
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-overview-longrange.png");
            Invoke(later);
            Assert(pageRange.Text != oldestRange && vm.LedgerDay == latest.Start, "Paging changed the selected date");
            Invoke(earlier);
            var oldest = Day(calendar, latest.Start);
            Assert(Selector.GetIsSelected(oldest), "Returning to the selected day lost its highlight");
            requests = hub.DashboardRequests;
            Invoke(oldest);
            Assert(popup.IsOpen, "The selected date must still offer daily details");
            PopupEscapeChecks.Press(oldest);
            Drain();
            Assert(window.IsVisible && !popup.IsOpen && vm.LedgerDay == latest.Start && hub.DashboardRequests == requests
                && pageRange.Text == oldestRange, "Escape must dismiss only the detail popup");

            vm.IsLast30Days = true;
            WaitFor(() => !vm.IsLoading && !pager.IsVisible && !undated.IsVisible, "bounded range");
            vm.IsAllHistory = true;
            WaitFor(() => !vm.IsLoading && !pager.IsVisible && scale.IsVisible, "history reopens grouped");
            Invoke(scale);
            Assert(pager.IsVisible && pageRange.Text == recentRange, "daily inspection must reopen on latest page");
            Invoke(scale);
            Assert(!pager.IsVisible && calendar.Children.Count == monthly.Days.Length, "overview did not restore grouped history");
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
                && scroll.ScrollableWidth == 0 && calendar.Children.OfType<Button>().All(button =>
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

    private static void CheckActivityPeriods(UsageDashboardViewModel vm, Action<string> metric)
    {
        var first = new DateOnly(2024, 1, 1);
        Assert(UsageDashboardViewModel.ActivityUnit(first, first.AddDays(41)) == UsageActivityUnit.Day
            && UsageDashboardViewModel.ActivityUnit(first, first.AddDays(42)) == UsageActivityUnit.Week
            && UsageDashboardViewModel.ActivityUnit(first, first.AddMonths(8)) == UsageActivityUnit.Month
            && UsageDashboardViewModel.ActivityUnit(first, first.AddYears(3)) == UsageActivityUnit.Quarter
            && UsageDashboardViewModel.ActivityUnit(first, first.AddYears(8)) == UsageActivityUnit.Year,
            "natural week/month/quarter/year cutoffs");
        var day = vm.CurrentView!.ByDay.First(d => d.CacheHits != null);
        var a = day with { Date = first, CacheHits = day.CacheHits! with
            { InputTokens = "10", CachedInputTokens = "9", Quality = "estimated" } };
        var b = day with { Date = first.AddDays(1), CacheHits = day.CacheHits! with
            { InputTokens = "90", CachedInputTokens = "0" } };
        UsageActivityDay Aggregate(params UsageDashboardDayView[] days) => vm.ActivityPeriod(first, first.AddDays(6), days);
        metric("rate");
        var rate = Aggregate(a, b);
        Assert(rate.Value == 9m && rate.Facts[3].Value == "≈9.0%" && Aggregate(a, b with { CacheHits = null }).Partial,
            "cache rate must weight paired counts and retain estimated/partial qualifiers");
        metric("turns");
        Assert(Aggregate(a, b).Value == a.TurnCount + b.TurnCount, "turns must use all records");
        metric("cost");
        var cost = day.CostByCurrency[0];
        Assert(Aggregate(a with { CostByCurrency = [cost with { Currency = "CNY", Amount = "2" }] },
            b with { CostByCurrency = [cost with { Currency = "USD", Amount = "1.1" }] }).Value == 9.34m,
            "period cost did not convert each currency");
        metric("tokens");
        var missing = day with { TotalTokens = day.TotalTokens with { Value = null, Quality = "unknown" } };
        Assert(Aggregate() is { Value: null, HasRecord: false }
            && Aggregate(missing, missing) is { Value: null, HasRecord: true }
            && Aggregate(day, missing) is { Partial: true } partial && partial.Value == day.TotalTokens.Value
            && Aggregate(day with { TotalTokens = day.TotalTokens with { Value = 0 } }).Value == 0,
            "empty, unknown, partial and zero bins must remain distinct");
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
        public int DashboardRequests { get; private set; }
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
            DashboardRequests++;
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
            // Distribute the long-range fixture totals across uneven days without losing remainders.
            void AddSeries(DateOnly start, int step, int count, long tokens, long turns, Func<int, int> weight)
            {
                var remaining = Enumerable.Range(0, count).Sum(weight);
                for (var i = 0; i < count; i++)
                {
                    var w = weight(i);
                    var dayTokens = tokens * w / remaining;
                    var dayTurns = turns * w / remaining;
                    days.Add(MakeDay(start.AddDays(i * step), dayTokens, dayTurns, i % 17 == 9 && !ForceCompleteSummary));
                    tokens -= dayTokens;
                    turns -= dayTurns;
                    remaining -= w;
                }
            }

            if (isAllHistory)
            {
                // Keep a sparse history spanning over 65 weeks, plus a non-dated bucket.
                days.Add(MakeDay(today.AddDays(-470), 220_000_000L, 32, false));
                AddSeries(today.AddDays(-466), 4, 117, 14_210_000_000L, 3167, i => 1 + i / 8 * 5 % 9);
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
            else if (query.From is { } begin && query.To is { } until && (until - begin).TotalDays > 80)
            {
                var start = DateOnly.FromDateTime(begin.LocalDateTime);
                AddSeries(start, 1, 90, 14_530_000_000L, 3218, i => (1 + i * 3 % 11) * (1 + i / 21));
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
