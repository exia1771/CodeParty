using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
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
        var samples = new QuotaSamples();
        var hub = new UsageHub(samples);
        var vm = new UsageDashboardViewModel(hub.Gateway, () => hub.TeamId, new FixedExchangeRateProvider(null));
        var grid = new UsageQuotaGrid { DataContext = vm, Margin = new Thickness(12), VerticalAlignment = VerticalAlignment.Top };
        var scroll = new ScrollViewer { Content = grid, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var window = new Window { WindowStartupLocation = WindowStartupLocation.Manual, Left = -18000, ShowActivated = false, Content = scroll, Width = 1100, Height = 500, ShowInTaskbar = false };
        var popup = (Popup)grid.FindName("ResetPopup");
        var pools = (ItemsControl)grid.FindName("Pools");
        var sort = (Button)grid.FindName("SortButton");

        void Fit(int width, int columns, string name)
        {
            window.Width = width;
            window.UpdateLayout();
            Drain();
            var labels = Descendants<TextBlock>(pools).Where(t => t.Name == "PoolName").ToArray();
            var y = labels[0].TranslatePoint(new(), pools).Y;
            Assert(labels.Count(l => Math.Abs(l.TranslatePoint(new(), pools).Y - y) < 1) == columns,
                $"quota grid column count at {width}");
            Assert(scroll.ScrollableWidth == 0 && labels.All(l => l.TranslatePoint(new(), pools).X + l.ActualWidth <= pools.ActualWidth + 1),
                $"quota grid clipping at {width}");
            if (screenshots != null) SaveWindow(window, screenshots, $"usage-quota-{name}.png");
        }

        try
        {
            window.Show();
            window.Activate();
            Pump(vm.LoadInitialAsync());
            Pump(vm.RefreshQuotasAsync());
            Assert(vm.QuotaPools.Count == 8 && vm.QuotaPools.Count(p => p.Name == "Codex") == 2,
                "connector duplicates or unrelated accounts merged");
            var codex = vm.QuotaPools.Where(p => p.Name == "Codex").ToArray();
            Assert(codex.All(p => p.DisplayName.StartsWith("小岚", StringComparison.Ordinal))
                && codex.Select(p => p.DisplayName).Distinct().Count() == 2, "Same-friend receivers must remain distinguishable");
            var gemini = vm.QuotaPools.Single(p => p.Name == "Gemini");
            Assert(gemini.Periods.Count == 2 && gemini.Balances.Single().Value == "0"
                && vm.QuotaPools.Single(p => p.Name == "Claude/GPT").Balances.Count == 0,
                "shared group periods or source credits duplicated");
            Assert(vm.QuotaPools.Single(p => p.Name == "Local").Status == Loc.T("Usage.Quota.EmptyMeters")
                && vm.QuotaPools.Single(p => p.Name == "DeepSeek").Status.Contains(Loc.T("Member.0380"))
                && vm.QuotaPools.Single(p => p.Name == "MiniMax").Periods.Single().Value == "0%"
                && vm.QuotaPools.Any(p => p.Status == Loc.T("Usage.Quota.UnreportedTag")),
                "missing, failed, unreported or zero quota conflated");
            Fit(1100, 3, "light");
            var periods = Descendants<ToggleButton>(pools).Where(b => b.Name == "PeriodButton").ToArray();
            Assert(periods.Length == Descendants<QuotaBar>(pools).Count()
                && periods.Any(b => b.DataContext is UsageQuotaPeriod p && double.IsNaN(p.Ratio) && p.Value == Loc.T("Update.0057")),
                "missing reset, unknown ratio, or balance bar");
            var first = periods[0];
            var second = periods[1];
            var gap = second.TranslatePoint(new(), first).Y - first.ActualHeight;
            Assert(gap >= 4 && Descendants<QuotaBar>(first).Single().ActualWidth > 120
                && Math.Abs(Descendants<QuotaBar>(first).Single().ActualWidth
                - Descendants<QuotaBar>(second).Single().ActualWidth) <= 1, "spacing or alignment of adjacent periods");
            var claude = vm.QuotaPools.Single(pool => pool.Name == "Claude/GPT");
            var claudeButtons = periods.Where(button => button.DataContext is UsageQuotaPeriod period && claude.Periods.Contains(period)).ToArray();
            Assert(claudeButtons.Length == 2 && claudeButtons.All(button => button.IsEnabled && button.DataContext is UsageQuotaPeriod { Value: "100%" })
                && claudeButtons.Count(button => button.DataContext is UsageQuotaPeriod { HasReset: true }) == 1,
                "Full Claude/GPT quota periods must be clickable with or without a reset date");
            foreach (var button in claudeButtons)
            {
                ((IToggleProvider)new ToggleButtonAutomationPeer(button).GetPattern(PatternInterface.Toggle)!).Toggle();
                Drain();
                var row = (UsageQuotaPeriod)button.DataContext;
                var expected = row.Reset?.ToLocalTime().ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture)
                    ?? Loc.T("Usage.Quota.Grid.ResetUnavailable");
                var text = Descendants<TextBlock>(popup.Child).Single().Text;
                Assert(popup.IsOpen && button.IsChecked == true && text == expected,
                    $"Quota reset popup: expected '{expected}', found '{text}'");
                PopupEscapeChecks.Press(button);
                Drain();
                Assert(!popup.IsOpen && button.IsChecked == false && window.IsVisible, "Escape did not dismiss only the reset popup");
            }
            ((IInvokeProvider)new ButtonAutomationPeer(sort).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            var entries = sort.ContextMenu.Items.Cast<MenuItem>().ToArray();
            Assert(sort.ContextMenu.IsOpen && entries[0].IsChecked &&
                entries[1].TranslatePoint(new(), entries[0]).Y - entries[0].ActualHeight >= 4, "quota menu row spacing");
            ((IInvokeProvider)new MenuItemAutomationPeer(entries[1]).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(vm.QuotaGridOrder == UsageQuotaGridOrder.FiveHours && vm.QuotaPools[0].Name == "Claude Code", "quota order");
            vm.QuotaGridOrder = UsageQuotaGridOrder.Default;
            SetPalette("Dark");
            Fit(700, 2, "dark");
            SetPalette("Light");
            AppLocalization.Current.Apply(LanguageChoice.EnUs);
            Fit(420, 1, "narrow");
            vm.SelectedFriend = vm.FriendOptions.Single(f => f.AgentId == samples.ReadAgents(hub.TeamId).Agents[4].AgentId);
            Drain();
            Assert(vm.QuotaPools.Count == 2 && vm.QuotaPools[0].Name == "Gemini", "friend scope ignored");
            samples.MissingQuota = true;
            Pump(vm.RefreshQuotasAsync());
            Assert(vm.QuotaGridStatus == vm.QuotaUnsupportedText && vm.QuotaPools.Count == 2, "legacy response lost retained quota");
            VerifyCachedQuotaOrder();
            Console.WriteLine("PASS: shared quota pools, dates, spacing, 3/2/1 columns and sorting after reset, expiry or missing window seconds");
        }
        finally
        {
            window.Close();
            SetPalette("Light");
            AppLocalization.Current.Apply(language);
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private static void VerifyCachedQuotaOrder()
    {
        var now = DateTimeOffset.UtcNow;
        var samples = new QuotaSamples { ModelReset = now.AddMinutes(1) };
        var hub = new UsageHub(samples);
        var vm = new UsageDashboardViewModel(hub.Gateway, () => hub.TeamId, new FixedExchangeRateProvider(null))
        {
            QuotaClock = () => now
        };
        Pump(vm.LoadInitialAsync());
        Pump(vm.RefreshQuotasAsync());
        UsageQuotaPool Claude() => vm.QuotaPools.Single(pool => pool.Name == "Claude Code");
        vm.QuotaGridOrder = UsageQuotaGridOrder.Weekly;
        Assert(Claude().Periods.Select(p => p.Period).SequenceEqual([UsageQuotaGridOrder.FiveHours, UsageQuotaGridOrder.Weekly])
            && vm.QuotaPools[0] == Claude(), "Structured model quota periods must sort without window seconds");

        now = now.AddMinutes(2);
        hub.CustomAgents = _ => throw new InvalidOperationException("simulated refresh failure");
        Pump(vm.RefreshQuotasAsync());
        Assert(vm.HasQuotaError && Claude().Periods[1] is { IsInactive: true, Value: "21%" }
            && vm.QuotaPools[0].Name == "Codex" && vm.QuotaPools[0].Periods[1] is { IsInactive: false, Value: "82%" },
            "Retain failed-refresh snapshots, but sort reset balances after live ones");
        vm.QuotaGridOrder = UsageQuotaGridOrder.FiveHours;
        Assert(vm.QuotaPools[0] == Claude(), "A reset must not invalidate another active period");
        now = now.AddHours(1);
        vm.QuotaGridOrder = UsageQuotaGridOrder.Weekly;
        Assert(vm.QuotaPools.SelectMany(p => p.Periods).All(p => p.IsInactive),
            "Reordering cached quota pools must check expiration against the current clock");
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
        public DateTimeOffset? ModelReset { get; init; }
        public DateTimeOffset? SnapshotTime { get; init; }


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

                    Quota = MissingQuota ? null : new AgentQuotaView
                    {
                        Sources = sources.Where(source => Owner(Array.IndexOf(ids, source.ConnectorId)) == friend).ToArray()
                    }
                }).ToArray()
            };
        }

        private ReceiverQuotaSourceView[] ReadSources()
        {
            var now = SnapshotTime ?? DateTimeOffset.UtcNow;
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
                    Source(0, "Plus", Period("5 小时", "86.689639091492", 2) with { WindowSeconds = 18000 },
                        Period("本周", "82", 86) with { WindowSeconds = 604800 }),
                    ModelReset is { } reset ? Source(1, "Max",
                        Period("5 小时", "8", 4) with { LabelKey = "model_quota_five_hours" },
                        Period("本周", "21", 76) with { LabelKey = "model_quota_weekly", ResetsAt = reset })
                        : Source(1, "Max", Period("5 小时", "8", 1), Period("本周", "21", 76)),
                    Source(2, null, Period("今日", "0", 5), new ReceiverQuotaMeter
                        { Id = "credits", Label = "积分", Kind = "credits", Unit = "credits", UnitLabel = "积分", Remaining = "420", Quality = "reported" }),
                    Source(3, null, new ReceiverQuotaMeter
                        { Id = "balance", Label = "余额", Kind = "balance", Unit = "currency", Currency = "CNY", Remaining = "12.50", Quality = "reported" }),
                    Source(4, null,
                        Period("5 小时", "91", 3) with { LabelKey = "group_five_hours", LabelSubject = "Gemini" },
                        Period("本周", null, 104) with { LabelKey = "group_weekly", LabelSubject = "Gemini" },
                        Period("5 小时", "100", 4) with { LabelKey = "group_five_hours", LabelSubject = "Claude/GPT" },
                        Period("本周", "100", 127) with { LabelKey = "group_weekly", LabelSubject = "Claude/GPT", ResetsAt = null },
                        new ReceiverQuotaMeter { Id = "ai_credits", Label = "AI 积分", LabelKey = "ai_credits",
                            Kind = "credits", Unit = "credits", Remaining = "0", Quality = "reported" }),
                    Source(5, null)
                ];
        }
    }
}
