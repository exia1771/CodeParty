using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Queries;

internal static partial class UsageDashboardChecks
{
    private static void VerifyLedger(FixedExchangeRateProvider rates, string? screenshots)
    {
        var samples = new QuotaSamples();
        var hub = new UsageHub(samples);
        var agents = samples.ReadAgents(hub.TeamId).Agents;
        var queries = new List<UsageDashboardQuery>();
        var vm = new UsageDashboardViewModel(hub.Gateway, () => hub.TeamId, rates);
        var window = new UsageDashboardWindow(vm)
        {
            Width = 1140, Height = 890, WindowStartupLocation = WindowStartupLocation.Manual, Left = -18000, ShowActivated = false, ShowInTaskbar = false
        };
        hub.CustomQueryHandler = query =>
        {
            queries.Add(query);
            return Task.FromResult(LedgerSample(hub.TeamId, agents, query));
        };
        T Find<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        var language = AppLocalization.Current.Choice;
        window.Show();
        try
        {
            WaitFor(() => vm.HasLoadedView && !vm.IsLoading && !vm.IsQuotasLoading && vm.QuotaCards.Count > 0,
                "usage and quotas on the first page");
            Drain();
            var scroll = Find<ScrollViewer>("DashboardScroll");
            var metrics = Find<UniformGrid>("LedgerMetrics");
            var activity = Find<UsageActivityView>("ActivityView");
            var quotas = Find<FrameworkElement>("QuotaGrid");
            var table = Find<ItemsControl>("LedgerTable");
            var total = Find<Border>("LedgerTotal");
            Assert(scroll.IsVisible && new FrameworkElement[] { metrics, activity, quotas, table, total }
                    .All(item => item.IsVisible && scroll.IsAncestorOf(item) && item.ActualWidth > 0 && item.ActualHeight > 0),
                "The summary, activity, quota, detail rows and total must share one scrollable page");
            Assert(table.Items.Count == 5 && vm.LedgerRows.Count(row => row.Name == agents[0].Name) == 2
                && vm.LedgerRows[0] is { Model: "GPT-5.4", CostText: "18,577.40", Tokens: 10_203_500_000L }
                && vm.LedgerRows[^1] is { Model: "GPT-5 mini", CostText: "0.00" },
                "The ledger must show one row per friend and model, sorted by raw tokens");
            Assert(vm.LedgerTotal is { Tokens: 20_670_950_000L, TurnsText: "3,700", CostText: "25,809.10", CacheText: "98.7%" }
                && vm.LedgerEstimate?.Value == "CNY 25809.1" && vm.LedgerCache?.Value == vm.LedgerTotal.CacheText
                && Descendants<TextBlock>(total).Any(t => t.Text.Contains("25,809.10", StringComparison.Ordinal)),
                "The footer must show the service totals, paired cache ratio and unrounded currency sum");

            Assert(vm.LedgerTokens?.Caption == "↑ 20.62B   ↓ 50.05M" && vm.LedgerTokens.HasBar
                && vm.LedgerCache is { HasBar: true } cache && cache.Caption.Contains('/'),
                "Token arrows and paired cache samples should be visible beneath the totals");
            var priorReads = samples.Reads;
            var priorQueries = queries.Count;
            var refresh = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, 0, Key.F5)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            window.RaiseEvent(refresh);
            WaitFor(() => !vm.IsLoading && !vm.IsQuotasLoading && samples.Reads > priorReads
                && queries.Count > priorQueries, "F5 reloads usage and quota");
            Assert(refresh.Handled && !vm.IncludeArchived, "F5 must stay local to the current unarchived team");
            var selectors = metrics.Children.OfType<RadioButton>().ToArray();
            Assert(selectors.Select(button => button.Tag).SequenceEqual(new[] { "tokens", "rate", "cost", "turns" })
                && ReferenceEquals(selectors[1].DataContext, vm.LedgerCache)
                && metrics.Columns == 4 && selectors[0].IsChecked == true, "Missing or misordered metric selectors");
            void CheckCenteredMetrics()
            {
                double? titleBaseline = null;
                foreach (var button in selectors)
                {
                    var title = (TextBlock)button.Template.FindName("Title", button);
                    var baseline = title.TranslatePoint(new Point(0, title.BaselineOffset), button).Y;
                    titleBaseline ??= baseline;
                    Assert(Math.Abs(baseline - titleBaseline.Value) <= 1, $"{button.Tag}: misaligned metric title");
                    if (button.Tag is not ("cost" or "turns")) continue;
                    var body = (Grid)button.Template.FindName("MetricBody", button);
                    var heading = (DockPanel)button.Template.FindName("MetricHeading", button);
                    var value = (Viewbox)button.Template.FindName("MetricValue", button);
                    var center = value.TranslatePoint(new Point(0, value.ActualHeight / 2), body).Y;
                    Assert(button.DataContext is UsageLedgerMetric { HasCaption: false, HasBar: false }
                        && Math.Abs(center - (heading.ActualHeight + body.ActualHeight) / 2) <= 1,
                        $"{button.Tag}: amount should be centered below the common title row");
                }
            }
            CheckCenteredMetrics();
            var bars = (UniformGrid)activity.FindName("Bars");
            var calendar = (UniformGrid)activity.FindName("Calendar");
            Assert(bars.Children.Count == 30 && calendar.Children.OfType<ToggleButton>().Count(b => b.IsEnabled) == 30,
                "Trend and calendar must display the same 30 local days");
            CaptureThemes(window, screenshots);

            var queryCount = queries.Count;
            var trendTitle = (TextBlock)activity.FindName("TrendTitle");
            var titles = new HashSet<string>();
            foreach (var selector in selectors.Skip(1).Append(selectors[0]))
            {
                AssertHitTarget(window, selector);
                ((ISelectionItemProvider)new RadioButtonAutomationPeer(selector).GetPattern(PatternInterface.SelectionItem)!).Select();
                Drain();
                Assert(vm.LedgerMetric == (string)selector.Tag && vm.LedgerSort == vm.LedgerMetric && vm.LedgerDescending
                    && selector.IsChecked == true && titles.Add(trendTitle.Text),
                    $"Metric {selector.Tag} did not change the trend and descending sort together");
            }
            Assert(queries.Count == queryCount, "Changing metric should not requery the usage ledger");
            var columns = Find<Grid>("LedgerHeader").Children.OfType<Button>().ToArray();
            Assert(columns.Select(b => b.Tag).SequenceEqual(new[] { "name", "model", "tokens", "input", "output", "cost", "turns", "rate" }),
                "The ledger must expose all eight sortable columns");
            void Sort(string key)
            {
                var button = columns.Single(b => Equals(b.Tag, key));
                ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
                Drain();
            }
            Sort("tokens");
            Assert(vm.LedgerRows[0].Model == "GPT-5 mini" && ReferenceEquals(table.Items[0], vm.LedgerRows[0]),
                "Ascending order must compare numbers before compact unit formatting");
            Sort("cost");
            Sort("cost");
            Assert(vm.LedgerMetric == "cost" && vm.LedgerRows.Select(row => row.Cost)
                .SequenceEqual(new decimal?[] { 0m, 179.30m, 369.50m, 6682.90m, 18577.40m }),
                "Currency sorting did not use the numeric values or select the cost metric");
            Sort("tokens");

            var range = vm.LedgerRange;
            var end = queries[0].To!.Value;
            var lastDay = DateOnly.FromDateTime(end.AddTicks(-1).LocalDateTime);
            var lastTile = calendar.Children.OfType<ToggleButton>().Last(b => b.IsEnabled);
            var lastBar = bars.Children.OfType<ToggleButton>().Last();
            ((IToggleProvider)new ToggleButtonAutomationPeer(lastTile).GetPattern(PatternInterface.Toggle)!).Toggle();
            WaitFor(() => vm.LedgerDay == lastDay && !vm.LedgerDayLoading, "calendar day selection");
            Assert(queries.Count == queryCount + 1 && queries[^1].From == UsageDashboardViewModel.UsageDayStart(lastDay, TimeZoneInfo.Local) && queries[^1].To == end
                && lastBar.IsChecked == true && lastTile.IsChecked == true && vm.IsLast30Days && vm.LedgerRange == range
                && vm.LedgerTotal is { Tokens: 620_128_500, TurnsText: "111" }
                && vm.LedgerRows[0].Tokens == 306_105_000 && vm.LedgerTurns?.Value == "111",
                "Day selection must query a single local day and update the cards and ledger without shrinking the charts");
            CheckCenteredMetrics();
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-dashboard-day.png");
            ((IToggleProvider)new ToggleButtonAutomationPeer(lastBar).GetPattern(PatternInterface.Toggle)!).Toggle();
            Drain();
            Assert(vm.LedgerDay is null && lastTile.IsChecked == false && lastBar.IsChecked == false
                && vm.LedgerTotal?.TurnsText == "3,700" && queries.Count == queryCount + 1,
                "Selecting the same day from the bar must restore the period without a new query");

            var delayed = new TaskCompletionSource<UsageDashboardView>(TaskCreationOptions.RunContinuationsAsynchronously);
            hub.CustomQueryHandler = _ => delayed.Task;
            vm.SelectLedgerDay(lastDay);
            Drain();
            Assert(vm.LedgerDayLoading && vm.LedgerTotal is null && table.Items.Count == 0,
                "A pending day must not show the period totals under the day label");
            var clear = Find<Button>("ClearLedgerDay");
            AssertHitTarget(window, clear);
            ((IInvokeProvider)new ButtonAutomationPeer(clear).GetPattern(PatternInterface.Invoke)!).Invoke();
            WaitFor(() => !vm.LedgerDayLoading && !vm.HasLedgerDay, "clear day action");
            delayed.SetResult(LedgerSample(hub.TeamId, agents, queries[^1]));
            Drain();
            Assert(vm.LedgerDay is null && vm.LedgerTotal?.Tokens == 20_670_950_000L && vm.LedgerDayError is null,
                "A late single-day response replaced the restored period");

            window.Width = 420;
            window.Height = 760;
            window.UpdateLayout();
            Drain();
            foreach (var name in new[] { "TimePresetSelector", "FriendSelector", "ModelSelector", "CurrencySelector" })
                AssertHitTarget(window, Find<FrameworkElement>(name));
            var rangeButton = Find<Button>("TimePresetSelector");
            var filterRow = Find<WrapPanel>("FilterWrapPanel");
            Assert(Find<ComboBox>("CurrencySelector").TranslatePoint(new Point(), filterRow).Y
                > rangeButton.TranslatePoint(new Point(), filterRow).Y,
                "The four filters must wrap in a 420 DIP window");
            Assert(metrics.Columns == 2 && scroll.ScrollableWidth == 0 && scroll.ScrollableHeight > 0,
                "The compact dashboard must scroll vertically without overflowing horizontally");
            CheckCenteredMetrics();
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-dashboard-narrow.png");
            scroll.ScrollToEnd();
            Drain();
            var bottom = total.TranslatePoint(new Point(0, total.ActualHeight), window).Y;
            Assert(bottom > total.ActualHeight && bottom <= window.ActualHeight + 1,
                "The ledger total is unreachable in a 420 DIP window");
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-dashboard-narrow-ledger.png");
            scroll.ScrollToTop();
            AppLocalization.Current.Apply(LanguageChoice.EnUs);
            Drain();
            foreach (var name in new[] { "FriendSelector", "ModelSelector" })
            {
                var box = Find<ComboBox>(name);
                AssertHitTarget(window, box);
                var label = Descendants<TextBlock>(box).Single(t => t.Name == "SelectedLabel");
                Assert(box.SelectedIndex >= 0 && !string.IsNullOrWhiteSpace(label.Text) && label.Text == box.SelectedItem.ToString(),
                    $"Language switch left {name} without a selection");
            }
            var dateRange = Find<Button>("TimePresetSelector");
            AssertHitTarget(window, dateRange);
            Assert(((TextBlock)((DockPanel)dateRange.Content).Children[1]).Text == vm.TimeWindowBadge,
                "Language switch failed to refresh the date-range label");
            Assert(vm.LedgerTotal?.Name == "Total" && vm.LedgerEstimate?.Value == "CNY 25809.1",
                "Changing language failed to relabel the ledger or changed the selected currency");
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-dashboard-narrow-en.png");
        }
        finally
        {
            window.Close();
            AppLocalization.Current.Apply(language);
            SetPalette("Light");
        }
    }

    private static void AssertHitTarget(Window window, FrameworkElement item)
    {
        var point = item.TranslatePoint(new Point(item.ActualWidth / 2, item.ActualHeight / 2), window);
        Assert(item.IsEnabled && item.IsVisible && item.ActualHeight >= 22
            && window.InputHitTest(point) is DependencyObject hit && (hit == item || item.IsAncestorOf(hit)),
            $"{item.Name} at {point} is not reachable at {window.ActualWidth:0} DIP");
    }

    // The daily weights add up to 100. A one-day reply uses that day's actual weight.
    private static UsageDashboardView LedgerSample(Guid team, IReadOnlyList<AgentAdminView> agents, UsageDashboardQuery query)
    {
        int[] weights = [2, 4, 4, 2, 4, 6, 3, 2, 3, 4, 6, 5, 3, 3, 3, 2, 2, 2, 2, 3, 2, 1, 3, 5, 4, 2, 4, 7, 4, 3];
        var from = query.From!.Value;
        var start = DateOnly.FromDateTime(from.LocalDateTime);
        var count = DateOnly.FromDateTime(query.To!.Value.LocalDateTime).DayNumber - start.DayNumber;
        var days = weights.TakeLast(count).Select((w, i) => new UsageDashboardDayView
        {
            Date = start.AddDays(i), Completeness = "complete",
            InputTokens = Metric(206_209_000L * w), OutputTokens = Metric(500_500L * w), TotalTokens = Metric(206_709_500L * w),
            TurnCount = 37L * w, CostByCurrency = Cost(258.091m * w),
            CacheHits = Cache(206_209_000L * w, 203_430_166L * w, 37L * w)
        }).ToArray();
        var weight = weights.TakeLast(count).Sum();
        var friends = new[]
        {
            Friend(0, Model("GPT-5.4", 101_800_000, 235_000, 16, 185.774m, 990),
                Model("GPT-5 mini", 1_250_000, 6_500, 1, 0m, 900)),
            Friend(1, Model("Gemini 3 Pro", 51_300_000, 113_000, 9, 66.829m, 985)),
            Friend(2, Model("DeepSeek V3", 48_200_000, 125_000, 8, 3.695m, 984)),
            Friend(3, Model("MiniMax M2", 3_659_000, 21_000, 3, 1.793m, 974))
        };
        return new UsageDashboardView
        {
            TeamId = team, GeneratedAt = DateTimeOffset.UtcNow, From = query.From, To = query.To,
            TokenBasis = "receiver_usage_ledger", DateBasis = "utc_day", CostBasis = "receiver_configured_prices",
            InputTokens = Metric(days.Sum(d => d.InputTokens.Value)), OutputTokens = Metric(days.Sum(d => d.OutputTokens.Value)),
            TotalTokens = Metric(days.Sum(d => d.TotalTokens.Value)), TurnCount = days.Sum(d => d.TurnCount),
            CostByCurrency = Cost(258.091m * weight), Completeness = "complete",
            CacheHits = Cache(206_209_000L * weight, 203_430_166L * weight, 37L * weight),
            Friends = friends, ByModel = friends.SelectMany(f => f.ByModel).ToArray(), ByDay = days
        };

        static UsageMetricSummary Metric(long? n) => UsageHub.Metric(n, "reported", "complete");
        static UsageDashboardCostSummary[] Cost(decimal amount) =>
            [UsageHub.Cost("CNY", amount.ToString(CultureInfo.InvariantCulture), "complete")];
        static UsageCacheHitSummary Cache(long input, long cached, long turns) => new()
        {
            InputTokens = input.ToString(CultureInfo.InvariantCulture), CachedInputTokens = cached.ToString(CultureInfo.InvariantCulture),
            HitRate = (double)cached / input, SampleCount = turns, RecordCount = turns, Quality = "reported", Completeness = "complete"
        };
        UsageDashboardModelView Model(string name, long input, long output, long turns, decimal cost, int perThousand) => new()
        {
            ModelId = name, Provider = "fixture", Completeness = "complete",
            InputTokens = Metric(input * weight), OutputTokens = Metric(output * weight), TotalTokens = Metric((input + output) * weight),
            TurnCount = turns * weight, CostByCurrency = Cost(cost * weight),
            CacheHits = Cache(input * weight, input * weight * perThousand / 1000, turns * weight)
        };
        UsageDashboardFriendView Friend(int i, params UsageDashboardModelView[] models) => new()
        {
            AgentId = agents[i].AgentId, Name = agents[i].Name, ByModel = models, Completeness = "complete",
            InputTokens = Metric(models.Sum(m => m.InputTokens.Value)), OutputTokens = Metric(models.Sum(m => m.OutputTokens.Value)),
            TotalTokens = Metric(models.Sum(m => m.TotalTokens.Value)), TurnCount = models.Sum(m => m.TurnCount),
            CostByCurrency = Cost(models.Sum(m => decimal.Parse(m.CostByCurrency[0].Amount, CultureInfo.InvariantCulture)))
        };
    }
}
