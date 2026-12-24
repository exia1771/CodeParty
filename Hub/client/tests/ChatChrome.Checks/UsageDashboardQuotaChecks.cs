using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Receivers;

internal static partial class UsageDashboardChecks
{
    internal static void CheckQuotaView(string? screenshots)
    {
        var previous = SynchronizationContext.Current;
        var language = AppLocalization.Current.Choice;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckQuotaEntry();
        var samples = new QuotaSamples();
        var avatarDirectory = Directory.CreateTempSubdirectory("codeparty-quota-avatars-");
        var avatars = new AvatarStore(avatarDirectory.FullName);
        var avatarPath = Path.Combine(avatarDirectory.FullName, "sample.png");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null,
            new byte[] { 64, 128, 192, 255 }, 4)));
        using (var image = File.Create(avatarPath))
            encoder.Save(image);
        var avatar = avatars.ImportAsync(avatarPath);
        Pump(avatar);
        samples.AvatarRef = avatar.Result.AvatarRef;
        var hub = new UsageHub(samples);
        var vm = new UsageDashboardViewModel(hub.Gateway, () => hub.TeamId, new FixedExchangeRateProvider(null),
            requestUsageEnabled: true, avatars: avatars);
        var window = new UsageDashboardWindow(vm) { ShowInTaskbar = false, Width = 1100, Height = 870 };
        var view = (UsageDashboardQuotaView)window.FindName("QuotasViewHost");
        T Find<T>(string key) where T : FrameworkElement => (T)(window.FindName(key) ?? view.FindName(key));
        void Tab(string name)
        {
            var peer = new RadioButtonAutomationPeer(Find<RadioButton>(name));
            ((ISelectionItemProvider)peer.GetPattern(PatternInterface.SelectionItem)!).Select();
            Drain();
        }
        void Invoke(Button button)
        {
            button.BringIntoView();
            Drain();
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
        }
        void Capture(string name)
        {
            window.UpdateLayout();
            Drain();
            if (screenshots != null) SaveWindow(window, screenshots, $"usage-quota-{name}.png");
        }
        void CheckHeader(int width)
        {
            window.Width = width;
            window.UpdateLayout();
            Drain();
            foreach (var key in new[] { "OverviewTabButton", "TrendsTabButton", "DetailsTabButton", "RequestsTabButton",
                         "QuotasTabButton", "RefreshButton", "MoreFiltersToggle", "QuotaSearchBox", "QuotaHarnessSelector" })
            {
                var element = Find<FrameworkElement>(key);
                var bounds = element.TransformToAncestor(window).TransformBounds(new Rect(element.RenderSize));
                var hit = window.InputHitTest(new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2)) as DependencyObject;
                Assert(element.IsVisible && element.IsEnabled && bounds.Width >= 22 && bounds.Left >= 0 && bounds.Right <= window.ActualWidth
                    && hit != null && (hit == element || element.IsAncestorOf(hit)), $"{key} clipped at {width}: {bounds} / {hit}");
            }
            Assert(Find<UniformGrid>("QuotaSummary").Columns == (width < 900 ? 2 : 4), "wrong KPI layout");
            Assert(Grid.GetRow(Find<Grid>("QuotaSearchHost")) == (width < 720 ? 1 : 0), "wrong filter layout");
            Assert(Find<ScrollViewer>("QuotaScroll").ScrollableWidth == 0, "quota pane has horizontal overflow");
        }
        try
        {
            window.Show();
            window.Activate();
            WaitFor(() => !vm.IsLoading && hub.LastQuery != null, "usage ready");
            var time = Find<ComboBox>("TimePresetSelector");
            time.SetCurrentValue(ComboBox.SelectedItemProperty, vm.TimePresetOptions.Single(p => p.Value == UsageDashboardTimePreset.Last7Days));
            WaitFor(() => !vm.IsLoading && hub.LastQuery?.To - hub.LastQuery?.From == TimeSpan.FromDays(7), "overview time range");
            Tab("QuotasTabButton");
            var cards = Find<ItemsControl>("QuotaCardList");
            WaitFor(() => view.IsVisible && cards.Items.Count == 5 && Find<Button>("RefreshButton").IsEnabled, "five original friends");
            WaitFor(() => Descendants<Avatar>(cards).Any(item => item.Name == "FriendAvatar" && item.ImageSource is not null),
                "original friend's saved avatar");
            Assert(Descendants<TextBlock>(cards).Any(item => item.Name == "FriendName" && item.Text == "小岚")
                && vm.QuotaCards.Single(card => card.Friend.Name == "小岚").Sources.Count == 2
                && vm.UnreportedQuotaConnectors.Count == 1,
                "friend cards must display original names, group their receivers and omit unmatched clone connectors");
            Assert(!Descendants<Border>(cards).Single(item => item.Name == "SingleSourcePlan"
                && item.DataContext is UsageQuotaFriendCard { HasMultipleSources: true }).IsVisible,
                "a friend with multiple receivers must only show plans in the individual source headings");
            Assert(!time.IsVisible && !Find<StackPanel>("StatusBannerHost").IsVisible && !Find<DockPanel>("ActiveFilterBar").IsVisible,
                "usage filters or banners leaked into quotas");
            Assert(Descendants<QuotaBar>(cards).Count(b => b.IsVisible) == 6, "balance, credit or unknown got a ratio");
            Assert(Descendants<TextBlock>(cards).Any(t => t.Text.Contains("CNY")) &&
                   Descendants<TextBlock>(cards).Any(t => t.Text.Contains("420")), "missing uncapped values");
            Assert(Descendants<TextBlock>(cards).Any(t => t.Name == "NoMeters" && t.IsVisible && t.Text == Loc.T("Usage.Quota.EmptyMeters")),
                "reported empty snapshot was treated as unreported");
            CheckHeader(1100);
            CheckResetColumns(cards, true);
            Capture("light");
            var showDate = Find<CheckBox>("QuotaExactReset");
            showDate.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
            Drain();
            CheckResetColumns(cards, false);
            Capture("countdown-only");
            showDate.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            Drain();
            CheckResetColumns(cards, true);
            SetPalette("Dark");
            Capture("dark");
            SetPalette("HighContrast");
            Capture("contrast");
            SetPalette("Light");
            CheckHeader(540);
            CheckResetColumns(cards, true);
            Capture("540");
            CheckHeader(420);
            CheckResetColumns(cards, true);
            Capture("420");
            AppLocalization.Current.Apply(LanguageChoice.EnUs);
            Drain();
            CheckHeader(420);
            CheckResetColumns(cards, true);
            Capture("420-en");
            CheckHeader(540);
            CheckResetColumns(cards, true);
            AppLocalization.Current.Apply(language);
            Drain();

            var about = Find<Button>("AboutButton");
            Invoke(about);
            Assert(Find<Popup>("QuotaAbout").IsOpen, "quota info did not open");
            PopupEscapeChecks.Press(about);
            Drain();
            Assert(!Find<Popup>("QuotaAbout").IsOpen && window.IsVisible && about.IsKeyboardFocusWithin, "Escape closed dashboard or lost focus");
            Invoke(about);
            Find<ComboBox>("QuotaHarnessSelector").Focus();
            Drain();
            Assert(!Find<Popup>("QuotaAbout").IsOpen, "quota popup survived lost focus");
            about.Focus();
            var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, 0, Key.OemQuestion)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            about.RaiseEvent(key);
            var search = Find<TextBox>("QuotaSearchBox");
            Assert(key.Handled && search.IsKeyboardFocused, "slash did not focus search");
            search.SetCurrentValue(TextBox.TextProperty, "Codex");
            WaitFor(() => cards.Items.Count == 1, "quota search");
            Invoke(Find<Button>("ClearQuotaSearchButton"));
            WaitFor(() => cards.Items.Count == 5, "clear search");
            Invoke(Find<Button>("AttentionKpi"));
            Assert(cards.Items.Count == 2, "KPI list filter");
            Invoke(Find<Button>("AttentionKpi"));
            Assert(cards.Items.Count == 5, "KPI repeat should clear");
            var harness = Find<ComboBox>("QuotaHarnessSelector");
            harness.SetCurrentValue(ComboBox.SelectedIndexProperty, 1);
            Drain();
            Assert(cards.Items.Count < 5 && Find<DockPanel>("ActiveFilterBar").IsVisible, "harness did not narrow results");
            Invoke(Find<Button>("ResetFiltersButton"));
            WaitFor(() => cards.Items.Count == 5, "reset only quotas");
            var settings = Find<ToggleButton>("MoreFiltersToggle");
            settings.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            Drain();
            Assert(Find<CheckBox>("QuotaCompact").IsVisible && !Find<ComboBox>("CurrencySelector").IsVisible, "mixed filter drawers");
            Find<CheckBox>("QuotaShowUnreported").SetCurrentValue(ToggleButton.IsCheckedProperty, false);
            Drain();
            Assert(!Find<Grid>("UnreportedSection").IsVisible, "unreported preference ignored");
            Find<CheckBox>("QuotaShowUnreported").SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            Find<CheckBox>("QuotaCompact").SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            Find<CheckBox>("QuotaExactReset").SetCurrentValue(ToggleButton.IsCheckedProperty, false);
            settings.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
            Drain();
            CheckResetColumns(cards, false);
            var firstCard = Descendants<Button>(cards).First(b => b.Name == "CardHeader");
            var visibleMeters = Descendants<QuotaBar>(cards).Count(b => b.IsVisible);
            Invoke(firstCard);
            Assert(Descendants<QuotaBar>(cards).Count(b => b.IsVisible) < visibleMeters, "individual fold did not hide meters");
            Invoke(firstCard);
            var sort = Find<ComboBox>("QuotaSortSelector");
            sort.SetCurrentValue(ComboBox.SelectedIndexProperty, 3);
            Drain();
            Assert(sort.SelectedIndex == 3, "name sort lost selection");
            Invoke(Find<Button>("ToggleAllCards"));
            Assert(!Descendants<QuotaBar>(cards).Any(b => b.IsVisible) &&
                Descendants<Border>(cards).Any(b => b.Name == "TightBadge" && b.IsVisible), "collapsed card summary missing");
            Invoke(Find<Button>("UnreportedToggle"));
            Assert(Find<ItemsControl>("UnreportedList").IsVisible, "unreported section did not expand");
            Find<ScrollViewer>("QuotaScroll").ScrollToEnd();
            Drain();
            Capture("collapsed");
            Invoke(Find<Button>("ToggleAllCards"));
            var reads = samples.Reads;
            var query = hub.LastQuery;
            Invoke(Find<Button>("RefreshButton"));
            WaitFor(() => samples.Reads > reads && Find<Button>("RefreshButton").IsEnabled, "quota refresh");
            Assert(ReferenceEquals(query, hub.LastQuery), "quota refresh issued a usage request");
            samples.MissingQuota = true;
            Invoke(Find<Button>("RefreshButton"));
            WaitFor(() => Find<TextBlock>("QuotaCompatibility").IsVisible && Find<Button>("RefreshButton").IsEnabled,
                "compatibility hint after incomplete quota response");
            Assert(cards.Items.Count == 5, "incomplete reply discarded valid snapshots");
            Tab("OverviewTabButton");
            Assert(!view.IsVisible && time.IsVisible && Find<ComboBox>("FriendSelector").IsVisible &&
                Find<ComboBox>("ModelSelector").IsVisible && vm.TimePreset == UsageDashboardTimePreset.Last7Days,
                "usage filters changed across tabs");
            Console.WriteLine("PASS: quota tab, toolbar, KPI, search, collapse, refresh, filter isolation, Escape and 420/540 DIP");
        }
        finally
        {
            window.Close();
            avatarDirectory.Delete(recursive: true);
            SetPalette("Light");
            AppLocalization.Current.Apply(language);
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private static void CheckResetColumns(ItemsControl cards, bool showDate)
    {
        cards.UpdateLayout();
        var starts = new List<double>();
        var ends = new List<double>();
        var widths = new List<double>();
        foreach (var meter in Descendants<Grid>(cards).Where(g => g.Name == "Meter" && g.IsVisible))
        {
            var date = meter.Children.OfType<TextBlock>().Single(t => t.Name == "ResetDate");
            var countdown = meter.Children.OfType<TextBlock>().Single(t => t.Name == "Countdown");
            if (!showDate)
                Assert(!date.IsVisible && meter.ColumnDefinitions[Grid.GetColumn(date)].ActualWidth < 0.5,
                    "hidden date still occupies a column");
            if (!countdown.IsVisible) continue;
            var origin = countdown.TranslatePoint(new Point(0, countdown.BaselineOffset), cards);
            starts.Add(origin.X);
            widths.Add(countdown.ActualWidth);
            Assert(origin.X + countdown.ActualWidth <= cards.ActualWidth + 0.5, "countdown extends beyond card");
            if (!showDate) continue;
            var edge = date.TranslatePoint(new Point(date.ActualWidth, date.BaselineOffset), cards);
            ends.Add(edge.X);
            var gap = edge.X - date.ActualWidth - (origin.X + countdown.ActualWidth);
            Assert(date.IsVisible && gap >= 7 && Math.Abs(origin.Y - edge.Y) < 0.5,
                $"expected countdown before date on the same baseline: {origin} / {edge}, gap {gap}");
        }
        Assert(starts.Count >= 5 && widths.Max() - widths.Min() > 10, "missing short or long countdown sample");
        Assert(starts.Max() - starts.Min() < 0.5 && (!showDate || ends.Max() - ends.Min() < 0.5),
            $"misaligned reset columns at {cards.ActualWidth} DIP");
        if (!showDate)
            Assert(cards.ActualWidth - starts.Min() - widths.Max() <= 21, "blank date space after countdown");
    }

    private static void CheckQuotaEntry()
    {
        using var fixture = Phase1MainWindowFixture.Open();
        var entry = Descendants<Button>(fixture.Window).Single(b => b.Name == "UsageDashboardAction" && b.IsVisible);
        ((IInvokeProvider)new ButtonAutomationPeer(entry).GetPattern(PatternInterface.Invoke)!).Invoke();
        WaitFor(() => fixture.Window.OwnedWindows.OfType<UsageDashboardWindow>().Any(), "dashboard entry from group rail");
        var window = fixture.Window.OwnedWindows.OfType<UsageDashboardWindow>().Single();
        var tab = (RadioButton)window.FindName("QuotasTabButton");
        ((ISelectionItemProvider)new RadioButtonAutomationPeer(tab).GetPattern(PatternInterface.SelectionItem)!).Select();
        Drain();
        Assert(((UsageDashboardQuotaView)window.FindName("QuotasViewHost")).IsVisible, "quota tab was unreachable from the shell");
        window.Close();
    }

    private sealed class QuotaSamples
    {
        private readonly Guid[] ids = Enumerable.Range(0, 7).Select(_ => Guid.NewGuid()).ToArray();
        private readonly string[] names = ["Codex", "Claude Code", "MiniMax", "DeepSeek", "Antigravity", "Local", "Codex"];
        private readonly Guid[] friends = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        private readonly string[] friendNames = ["小岚", "阿澈", "木木", "大肥鱼", "小海螺"];
        private readonly Guid cloneId = Guid.NewGuid();
        private readonly Guid cloneConnector = Guid.NewGuid();
        public int Reads;
        public bool MissingQuota;
        public string? AvatarRef;

        private Guid Owner(int index) => friends[index >= friends.Length ? 0 : index];

        public ConnectorsResult Directory() => new()
        {
            Connectors = names.Select((name, index) => new ConnectorView
            {
                ConnectorId = ids[index], AgentId = Owner(index), EntryType = "mcp", Capabilities = [], ProjectAllowlist = [],
                HarnessName = name, DisplayName = index == 1 ? "Studio" : index == 6 ? "API" : name
            }).Append(new ConnectorView
            {
                ConnectorId = cloneConnector, AgentId = cloneId, AgentName = "小岚（克隆）",
                EntryType = "mcp", Capabilities = [], ProjectAllowlist = [], HarnessName = "Codex"
            }).ToArray()
        };

        public AgentsResult ReadAgents(Guid teamId)
        {
            Interlocked.Increment(ref Reads);
            var sources = MissingQuota ? [] : ReadSources();
            return new AgentsResult
            {
                Agents = friends.Select((friend, index) => new AgentAdminView
                {
                    AgentId = friend, TeamId = teamId, Name = friendNames[index], Role = "developer",
                    Responsibilities = "", Permissions = [], Archived = false, Version = 1,
                    AvatarRef = index == 0 ? AvatarRef : null,
                    Quota = MissingQuota ? null : new AgentQuotaView
                    {
                        Sources = sources.Where(source => Owner(Array.IndexOf(ids, source.ConnectorId)) == friend).ToArray()
                    }
                }).ToArray()
            };
        }

        private ReceiverQuotaSourceView[] ReadSources()
        {
            var now = DateTimeOffset.UtcNow;
            ReceiverQuotaMeter Period(string label, string? value, int hours) => new()
            {
                Id = $"p{hours}", Label = label, Unit = "percent", Kind = "period", Remaining = value,
                ResetsAt = now.AddHours(hours), Quality = "reported"
            };
            ReceiverQuotaSourceView Source(int i, string? plan, params ReceiverQuotaMeter[] meters) => new()
            {
                ConnectorId = ids[i], HarnessName = names[i], Live = i != 4, ReceivedAt = now.AddMinutes(-i - 1),
                Snapshot = new ReceiverQuotaSnapshot
                {
                    ObservedAt = now.AddMinutes(-i - 1), Meters = meters, Plan = plan, StaleAfterSeconds = i == 4 ? 60 : 3600,
                    Error = i == 3 ? new ReceiverQuotaError { Code = "unauthorized", At = now } : null
                }
            };
            return
                [
                    Source(0, "Plus", Period("5 小时", "86.689639091492", 2), Period("本周", "82", 86)),
                    Source(1, "Max", Period("5 小时", "8", 1), Period("本周", "21", 76)),
                    Source(2, null, Period("今日", "0", 5), new ReceiverQuotaMeter
                        { Id = "credits", Label = "积分", Kind = "credits", Unit = "credits", UnitLabel = "积分", Remaining = "420", Quality = "reported" }),
                    Source(3, null, new ReceiverQuotaMeter
                        { Id = "balance", Label = "余额", Kind = "balance", Unit = "currency", Currency = "CNY", Remaining = "12.50", Quality = "reported" }),
                    Source(4, null, Period("今日", "5", -1), Period("本月", null, 120)),
                    Source(5, null)
                ];
        }
    }
}
