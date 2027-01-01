using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Receivers;

internal static partial class UsageDashboardChecks
{
    private sealed record PreviewPerson(string Name, string Model, long? Tokens, long? Output, long? Cents,
        int Turns, double Rate, int[] Weights);

    private sealed record PreviewPoint(int Friend, int Day, long? Tokens, long? Output, long? Cents, long Turns, long? Cached);

    private static void VerifyPreviewSample(FixedExchangeRateProvider rates, string? screenshots)
    {
        // The approved 30-day sample, including the friend whose receiver only reported turns.
        PreviewPerson[] people =
        [
            new("龙娘", "GPT-6.2 Sol", 10200000000, 23500000, 1857740, 1646, 99.1,
                [26,49,59,24,64,88,43,30,37,42,84,68,40,50,39,24,31,13,27,45,32,22,33,62,49,36,68,88,60,39]),
            new("哈基米", "Gemini 4 Neon", 5140000000, 11300000, 668290, 923, 98.6,
                [9,24,17,18,12,22,13,10,22,45,37,26,16,23,19,35,26,6,18,36,6,4,17,29,36,10,18,51,30,18]),
            new("大肥鱼", "DeepSeek V4.1", 4830000000, 12500000, 36950, 825, 98.5,
                [19,35,25,7,24,41,27,9,9,17,28,36,35,13,14,17,7,18,21,12,14,12,21,32,22,8,19,37,27,14]),
            new("小海螺", "MiniMax M4", 368000000, 2100000, 17930, 286, 97.4,
                [6,9,10,3,7,8,3,2,3,4,6,7,8,4,6,10,4,3,3,5,4,3,6,7,5,3,4,5,7,4]),
            new("Claude Code", "Claude Sonnet", null, null, null, 70, 0,
                [4,3,2,0,3,4,1,0,1,1,3,4,2,2,3,3,1,1,2,3,4,3,2,2,1,2,1,4,2,3]),
        ];
        var hub = new UsageHub();
        var language = AppLocalization.Current.Choice;
        var temp = Directory.CreateTempSubdirectory("codeparty-usage-sample-");
        var avatars = new AvatarStore(temp.FullName);
        var vm = new UsageDashboardViewModel(hub.Gateway, () => hub.TeamId, rates, avatars);
        var window = new UsageDashboardWindow(vm)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -18000, Top = 30,
            Width = 1140, Height = 890, ShowActivated = false, ShowInTaskbar = false
        };
        void CaptureDatePicker(string name)
        {
            if (screenshots is null) return;
            var button = (Button)window.FindName("TimePresetSelector");
            var popup = (Popup)window.FindName("DatePopup");
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
            WaitFor(() => popup.IsOpen && popup.Child is FrameworkElement { IsVisible: true, ActualWidth: > 0 }, "date range popup");
            Assert(Equals(((TextBlock)window.FindName("DateLabel")).Foreground, window.FindResource("Brush.Text")),
                $"The date selector did not inherit the {name} theme foreground");
            SaveWindow(window, screenshots, $"usage-date-picker-{name}.png", button);
            popup.IsOpen = false;
            Drain();
        }

        void Capture(string name)
        {
            window.UpdateLayout();
            Drain();
            if (screenshots != null) SaveWindow(window, screenshots, $"usage-preview-{name}.png");
        }

        try
        {
            AppLocalization.Current.Apply(LanguageChoice.ZhCn);
            SetPalette("Light");
            var snapshot = new DateTimeOffset(2026, 12, 29, 16, 0, 0, TimeSpan.Zero);
            vm.QuotaClock = () => snapshot;
            string[] providers = ["Codex", "Antigravity", "deepseek-harness-acp", "MiniMax", "Claude Code"];
            var connectors = providers.Select(name => new ConnectorView
            {
                ConnectorId = Guid.NewGuid(), AgentId = Guid.NewGuid(), HarnessName = name == "deepseek-harness-acp" ? null : name,
                EntryType = name == "deepseek-harness-acp" ? "receiver" : "mcp", Capabilities = [], ProjectAllowlist = []
            }).ToArray();
            ReceiverQuotaMeter Period(string id, string percent, int minutes, string? group = null, bool weekly = false) => new()
            {
                Id = id, Label = weekly ? "本周" : "5 小时", LabelSubject = group,
                LabelKey = (group == null ? "" : "group_") + (weekly ? "weekly" : "five_hours"),
                Unit = "percent", Kind = weekly ? "period" : "window", WindowSeconds = weekly ? 604800 : 18000,
                Remaining = percent, ResetsAt = snapshot.AddMinutes(minutes), Quality = "reported"
            };
            ReceiverQuotaMeter[][] quotas =
            [
                [Period("codex", "28", 72)],
                [Period("gemini_week", "97", 7680, "Gemini", true), Period("gemini", "87", 132, "Gemini"),
                    Period("shared_week", "100", 6260, "Claude/GPT", true), Period("shared", "100", 230, "Claude/GPT"),
                    new() { Id = "ai_credits", Label = "AI 积分", LabelKey = "ai_credits", Kind = "credits",
                        Unit = "credits", Remaining = "0", Quality = "reported" }],
                [new() { Id = "balance_cny", Label = "余额", LabelKey = "balance", Kind = "balance",
                    Unit = "currency", Currency = "CNY", Remaining = "5.78", Quality = "reported" }],
                [Period("minimax", "45", 252)], []
            ];
            var agents = people.Select((p, i) => new AgentAdminView
            {
                AgentId = connectors[i].AgentId, TeamId = hub.TeamId, Name = p.Name, Role = "developer",
                AvatarRef = PreviewAvatar(avatars, i), Responsibilities = "", Permissions = [], Archived = false, Version = 1,
                Quota = new AgentQuotaView
                {
                    Sources = quotas[i].Length == 0 ? [] : [new ReceiverQuotaSourceView
                    {
                        ConnectorId = connectors[i].ConnectorId, HarnessName = providers[i], Live = true, ReceivedAt = snapshot,
                        Snapshot = new ReceiverQuotaSnapshot { ObservedAt = snapshot, Meters = quotas[i] }
                    }]
                }
            }).ToArray();
            hub.CustomAgents = _ => new AgentsResult { Agents = agents };
            hub.CustomConnectors = new ConnectorsResult { Connectors = connectors };
            var points = people.SelectMany(PreviewSeries).ToArray();
            DateTimeOffset? firstDay = null;
            hub.CustomQueryHandler = query =>
            {
                firstDay ??= query.From!.Value;
                var from = (query.From!.Value.LocalDateTime.Date - firstDay.Value.LocalDateTime.Date).Days;
                var to = (query.To!.Value.LocalDateTime.Date - firstDay.Value.LocalDateTime.Date).Days;
                return Task.FromResult(PreviewUsage(hub.TeamId, query, agents, people,
                    points.Where(p => p.Day >= from && p.Day < to).ToArray()));
            };

            window.Show();
            WaitFor(() => vm.HasLoadedView && !vm.IsLoading && !vm.IsQuotasLoading && vm.QuotaPools.Count == 6,
                "preview dashboard and quota sources");
            var table = (ItemsControl)window.FindName("LedgerTable");
            var scroll = (ScrollViewer)window.FindName("DashboardScroll");
            var activity = (UsageActivityView)window.FindName("ActivityView");
            var bars = (UniformGrid)activity.FindName("Bars");
            Assert(vm.LedgerTotal is { Tokens: 20_538_000_000, TotalText: "20.54B", TurnsText: "3,750", CacheText: "98.8%", CostText: "25,809.10" }
                && vm.LedgerEstimate?.Value == "CNY 25809.1" && vm.LedgerRows[^1] is { Name: "Claude Code", Tokens: null, Cost: null }
                && table.Items.Count == 5 && bars.Children.Count == 30, "preview totals or missing metrics changed");
            Assert(vm.QuotaPools.Select(p => p.Name).SequenceEqual(["Codex", "Gemini", "Claude/GPT", "DeepSeek", "MiniMax", "Claude Code"])
                && vm.QuotaPools[1].Balances.Single().Value == "0" && vm.QuotaPools[^1].Status == Loc.T("Usage.Quota.UnreportedTag")
                && vm.QuotaPools[1].DisplayName == "哈基米 · Gemini" && vm.QuotaPools[2].DisplayName == "哈基米 · Claude/GPT"
                && vm.QuotaPools[3].DisplayName == "大肥鱼 · DeepSeek" && vm.QuotaPools[3].Balances.Single().Value == "CNY 5.78"
                && Descendants<QuotaBar>((UsageQuotaGrid)window.FindName("QuotaGrid")).Count(b => b.ActualWidth > 0) == 6,
                "preview quota grouping, reporting state or percentage bars changed");
            WaitFor(() => Descendants<Avatar>(table).Count(a => a.ImageSource != null) == 5, "five preview avatars");
            Capture("light");
            CaptureDatePicker("light");
            var friends = (ComboBox)window.FindName("FriendSelector");
            friends.IsDropDownOpen = true;
            WaitFor(() => friends.ItemContainerGenerator.ContainerFromIndex(1) is ComboBoxItem { IsVisible: true },
                "friend picker did not open");
            var prompt = Descendants<TextBox>(friends).Single(box => box.Name == "FontSearchBox");
            Assert(ComboBoxFilter.GetSearchHint(friends) == "搜索好友" && prompt.IsVisible, "Expected an inline friend search");
            if (screenshots is not null) SaveWindow(window, screenshots, "usage-preview-picker.png", friends);
            prompt.Text = "哈基";
            Drain();
            Assert(friends.Items.Contains(vm.FriendOptions.Single(f => f.DisplayName == "哈基米")) &&
                ComboBoxFilter.GetHideSelection(friends) && vm.SelectedFriend.AgentId is null,
                "Searching should not accidentally activate the matching friend");
            friends.IsDropDownOpen = false;
            Drain();
            var footer = (Border)window.FindName("LedgerTotal");
            Assert(footer.TranslatePoint(new Point(0, footer.ActualHeight), window).Y <= window.ActualHeight,
                "The default 1140 x 890 sample must include the complete total row");
            SetPalette("Dark");
            Capture("dark");
            CaptureDatePicker("dark");
            SetPalette("Light");
            var peak = (Button)bars.Children[27];
            var details = (Popup)activity.FindName("DayPopup");
            ((IInvokeProvider)new ButtonAutomationPeer(peak).GetPattern(PatternInterface.Invoke)!).Invoke();
            WaitFor(() => details.IsOpen, "preview peak details");
            Assert(details.PlacementTarget == peak && details.DataContext is UsageActivityDay { Value: 1_355_481_178m } day
                && day.Facts[2].Value == "178" && !vm.HasLedgerDay && vm.LedgerTotal?.Tokens == 20_538_000_000,
                "Peak details did not preserve the full preview month");
            if (screenshots != null) UsageOverviewChecks.SaveWindow(window, screenshots, "usage-preview-detail.png", details);
            PopupEscapeChecks.Press(peak);
            vm.SelectLedgerDay(vm.GetActivityPage(0)!.Start.AddDays(27));
            WaitFor(() => vm.HasLedgerDay && !vm.LedgerDayLoading, "preview peak day");
            Assert(vm.LedgerTotal is { Tokens: 1_355_481_178, TurnsText: "178" } && vm.QuotaPools.Count == 6,
                "peak day differs from the 30-day time series");
            Capture("day");
            vm.SelectLedgerDay(null);
            WaitFor(() => !vm.HasLedgerDay && vm.LedgerTotal?.Tokens == 20_538_000_000, "restore preview month");
            scroll.ScrollToEnd();
            Capture("ledger");
            scroll.ScrollToTop();
            window.Height = 1010;
            Capture("full");
            if (screenshots != null)
            {
                window.Width = 420;
                window.Height = 760;
                Drain();
                CaptureDatePicker("narrow");
            }
        }
        finally
        {
            window.Close();
            SetPalette("Light");
            AppLocalization.Current.Apply(language);
            temp.Delete(recursive: true);
        }
    }

    private static IEnumerable<PreviewPoint> PreviewSeries(PreviewPerson p, int i)
    {
        // Round cumulative weights, preserving every monthly total exactly.
        long?[] Distribute(long? total, Func<int, double> factor)
        {
            var weights = p.Weights.Select((w, j) => w * factor(j)).ToArray();
            var sum = weights.Sum();
            double running = 0;
            long previous = 0;
            return weights.Select(w =>
            {
                running += w;
                var next = (long)Math.Round(running * total.GetValueOrDefault() / sum, MidpointRounding.AwayFromZero);
                long? amount = total.HasValue ? next - previous : null;
                previous = next;
                return amount;
            }).ToArray();
        }
        var tokens = Distribute(p.Tokens, _ => 1);
        var output = Distribute(p.Output, j => 1 + .38 * Math.Sin(2 * j + i));
        var cents = Distribute(p.Cents, j => 1 + .15 * Math.Cos(j + i));
        var turns = Distribute(p.Turns, j => 1 + .44 * Math.Sin(.83 * j + i));
        for (var day = 0; day < p.Weights.Length; day++)
        {
            var hit = p.Rate + .55 * Math.Sin(.8 * day + i);
            long? cached = tokens[day] - output[day] is { } input ? (long)Math.Round(input * hit / 100) : null;
            yield return new(i, day, tokens[day], output[day], cents[day], turns[day]!.Value, cached);
        }
    }

    private static UsageDashboardView PreviewUsage(Guid team, UsageDashboardQuery query, AgentAdminView[] agents,
        PreviewPerson[] people, PreviewPoint[] points)
    {
        static UsageDashboardDayView Total(IEnumerable<PreviewPoint> source)
        {
            var rows = source.ToArray();
            var measured = rows.Where(r => r.Tokens.HasValue).ToArray();
            var state = measured.Length == 0 ? "unknown" : measured.Length < rows.Length ? "partial" : "complete";
            var input = measured.Sum(r => r.Tokens!.Value - r.Output!.Value);
            var cached = measured.Sum(r => r.Cached!.Value);
            var cost = measured.Sum(r => r.Cents!.Value) / 100m;
            return new()
            {
                Completeness = state, TurnCount = rows.Sum(r => r.Turns),
                TotalTokens = UsageHub.Metric(measured.Length == 0 ? null : measured.Sum(r => r.Tokens), "reported", state),
                InputTokens = UsageHub.Metric(measured.Length == 0 ? null : input, "reported", state),
                OutputTokens = UsageHub.Metric(measured.Length == 0 ? null : measured.Sum(r => r.Output), "reported", state),
                CostByCurrency = measured.Length == 0 ? [] : [UsageHub.Cost("CNY", cost.ToString(CultureInfo.InvariantCulture), state)],
                CacheHits = input == 0 ? null : new UsageCacheHitSummary
                {
                    InputTokens = input.ToString(CultureInfo.InvariantCulture), CachedInputTokens = cached.ToString(CultureInfo.InvariantCulture),
                    HitRate = (double)cached / input, SampleCount = measured.Sum(r => r.Turns), RecordCount = rows.Sum(r => r.Turns),
                    Quality = "reported", Completeness = state
                }
            };
        }
        var month = Total(points);
        var friends = points.GroupBy(p => p.Friend).Select(group =>
        {
            var t = Total(group);
            return new UsageDashboardFriendView
            {
                AgentId = agents[group.Key].AgentId, Name = agents[group.Key].Name, Completeness = t.Completeness,
                InputTokens = t.InputTokens, OutputTokens = t.OutputTokens, TotalTokens = t.TotalTokens,
                TurnCount = t.TurnCount, CostByCurrency = t.CostByCurrency, CacheHits = t.CacheHits,
                ByModel = [new UsageDashboardModelView
                {
                    Provider = "fixture", ModelId = people[group.Key].Model, Completeness = t.Completeness,
                    InputTokens = t.InputTokens, OutputTokens = t.OutputTokens, TotalTokens = t.TotalTokens,
                    TurnCount = t.TurnCount, CostByCurrency = t.CostByCurrency, CacheHits = t.CacheHits
                }]
            };
        }).ToArray();
        var start = DateOnly.FromDateTime(query.From!.Value.LocalDateTime);
        return new UsageDashboardView
        {
            TeamId = team, From = query.From, To = query.To, GeneratedAt = DateTimeOffset.UtcNow,
            TokenBasis = "receiver_usage_ledger", DateBasis = "utc_day", CostBasis = "receiver_configured_prices",
            InputTokens = month.InputTokens, OutputTokens = month.OutputTokens, TotalTokens = month.TotalTokens,
            TurnCount = month.TurnCount, CostByCurrency = month.CostByCurrency, CacheHits = month.CacheHits,
            Completeness = month.Completeness, Friends = friends, ByModel = friends.SelectMany(f => f.ByModel).ToArray(),
            ByDay = points.GroupBy(p => p.Day).OrderBy(g => g.Key).Select((g, i) => Total(g) with { Date = start.AddDays(i) }).ToArray()
        };
    }

    // Local avatars drawn from the same synthetic shapes as the preview.
    private static string PreviewAvatar(AvatarStore store, int index)
    {
        string[] backgrounds = ["#d4f5e9", "#dceaff", "#eae5ff", "#ffeadf", "#f8efe9"];
        static Brush Color(string hex) => (Brush)new BrushConverter().ConvertFromString(hex)!;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            void Fill(string color, string path) => dc.DrawGeometry(Color(color), null, Geometry.Parse(path));
            dc.DrawRectangle(Color(backgrounds[index]), null, new Rect(0, 0, 48, 48));
            switch (index)
            {
                case 0:
                    Fill("#efb359", "M11 18 8 5Q18 8 18 15M37 18 41 5Q31 8 30 15");
                    Fill("#29b18c", "M7 26Q1 18 4 17l8 2q3-10 12-9 11 0 13 9l8-2q1 6-5 10Q45 43 24 44T7 26Z");
                    Fill("#ecffdf", "M8 33Q8 27 16 28q8 4 15 0 10-2 9 6-1 10-16 10T8 33");
                    Fill("#ffe08a", "M24 10 28 15 24 19 20 15Z");
                    break;
                case 1:
                    Fill("#657deb", "M7 25Q5 -6 19 12Q24 10 29 12Q44 -6 41 25Q47 44 24 44T7 25");
                    Fill("#f7bfc5", "M10 17 11 10 17 15M32 15 38 10 37 18");
                    Fill("#ecf4ff", "M6 29q7 2 12-7 6-10 12 0 5 9 12 7Q45 44 24 44T6 29");
                    break;
                case 2:
                    Fill("#9275ea", "M7 25Q2 16 5 15l9 5Q20 6 31 11Q42 15 41 28T22 42Q6 42 7 25Z");
                    Fill("#674ecb", "M13 18q1-9 9-13l3 7");
                    Fill("#e9e6ff", "M10 33q21 1 30-6-1 15-19 15-8 0-11-9");
                    break;
                case 3:
                    Fill("#f59a67", "M5 28Q2 10 18 9q15-1 15 14L32 35H8Z");
                    dc.DrawGeometry(null, new Pen(Color("#ffe3ad"), 3), Geometry.Parse("M30 25Q31 12 18 13T9 26q7 9 13 0 3-7-3-7-5 0-3 5"));
                    Fill("#ffcb91", "M6 38q-3-3 5-5l10-4Q24 17 35 20q10 0 9 11Q43 45 6 38");
                    break;
                case 4:
                    var rays = new Pen(Color("#d47756"), 3.6) { EndLineCap = PenLineCap.Round };
                    for (var i = 0; i < 14; i++)
                    {
                        dc.PushTransform(new RotateTransform(360d * i / 14, 24, 24));
                        dc.DrawLine(rays, new(24, 24), new(24, 13 - i % 4 * 1.25));
                        dc.Pop();
                    }
                    break;
            }
            if (index != 4)
                foreach (var sign in new[] { -1, 1 })
                {
                    var x = index == 3 ? 34 + sign * 5 : 24 + sign * 8;
                    dc.DrawEllipse(Color("#243442"), null, new(x, 26), 2.4, 3.3);
                    dc.DrawEllipse(Brushes.White, null, new(x - .6, 25), .9, .9);
                    dc.DrawEllipse(Color("#ff9492"), null, new(x + sign * 2.5, 30), 2.4, 1.1);
                }
        }
        var bitmap = new RenderTargetBitmap(96, 96, 192, 192, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var path = Path.Combine(store.DataDirectory, $"avatar-{index}.png");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var file = File.Create(path)) encoder.Save(file);
        var import = store.ImportAsync(path);
        Pump(import);
        return import.Result.AvatarRef;
    }
}
