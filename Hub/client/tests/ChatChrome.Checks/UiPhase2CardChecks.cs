using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Data.Local;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

internal static class UiPhase2CardChecks
{
    public static void Run(string? output = null)
    {
        CheckDebounce();
        CheckUnreadReplay();
        CheckUnbranchedUnreadReplay();
        CheckReadPersistence();
        CheckContextCard(output);
        CheckChevronAnimation();
        Console.WriteLine("PASS: phase-two cards debounce stop only, deduplicate branch unread/replay, persist independent read positions and keep context composition visible on the hover card");
    }

    private static void CheckDebounce()
    {
        var clock = new CardClock();
        var member = WorkPanelChecks.Friend("合成甲", Colors.CadetBlue, Colors.SteelBlue);
        var indicator = new ThinkingIndicatorViewModel(clock);
        void Report(bool responding)
        {
            member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready,
                Activity = responding ? ReceiverActivities.Responding : ReceiverActivities.Idle,
                ActivitySince = clock.GetUtcNow().AddSeconds(-20), ReportedAt = clock.GetUtcNow(), ExpiresAt = clock.GetUtcNow().AddMinutes(10)
            }, true, clock.GetUtcNow()));
            indicator.Update([member]);
        }
        Report(true);
        Assert(indicator.IsVisible, "a start was delayed");
        var since = indicator.Entries.Single().Since;
        Report(false);
        clock.Advance(TimeSpan.FromSeconds(2));
        indicator.RefreshClock();
        Assert(indicator.IsVisible, "a short idle report removed the pill");
        Report(true);
        Assert(indicator.Entries.Single().Since == since, "a transient idle reset elapsed time");
        Report(false);
        clock.Advance(TimeSpan.FromSeconds(3));
        indicator.RefreshClock();
        Assert(!indicator.IsVisible, "a stable stop did not finish after three seconds");
        indicator.Reset();
    }

    private static void CheckUnreadReplay()
    {
        var group = new GroupViewModel("合成未读", "", [Colors.CadetBlue, Colors.SteelBlue], [], new Channel()) { ProjectId = Guid.NewGuid() };
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        group.RestoreReadThrough(100);
        group.RestoreBranchReadThrough(new Dictionary<Guid, long> { [a] = 80, [b] = 100 });
        group.NoteBranchMessage(a, 90);
        group.NoteBranchMessage(a, 90);
        group.NoteBranchMessage(b, 110);
        Assert(group.UnreadCount == 2, "a replay was counted twice or another branch was lost");
        group.MarkBranchRead(a, 120);
        Assert(group.UnreadCount == 1 && group.BranchReadThrough[b] == 100, "viewing A cleared B");
        group.NoteBranchMessage(a, 90);
        Assert(group.UnreadCount == 1, "already-read replay restored A's badge");
        group.NoteBranchMessage(b, 130);
        Assert(group.UnreadCount == 2, "new B event did not remain independent");
        group.MarkBranchRead(b, 110);
        Assert(group.UnreadCount == 1, "read-through cleared a later unseen message");
        group.ForgetBranchUnread(b);
        group.NoteBranchMessage(b, 130);
        Assert(group.UnreadCount == 0 && !group.BranchReadThrough.ContainsKey(b), "deleted branch retained unreachable unread or an old replay restored it");
        group.Thinking.Reset();

        var firstVisit = new GroupViewModel("合成首次", "", [Colors.CadetBlue, Colors.SteelBlue], [], new Channel());
        firstVisit.NoteBranchMessage(a, 10); // A provisional rail position can precede the first snapshot.
        firstVisit.InitializeBranchReadBaseline(100);
        Assert(firstVisit.UnreadCount == 0 && firstVisit.ReadThroughForBranch(a) == 100,
            "first snapshot did not replace a provisional zero read boundary");
        var savedZero = new GroupViewModel("合成恢复", "", [Colors.CadetBlue, Colors.SteelBlue], [], new Channel());
        savedZero.RestoreBranchReadThrough(new Dictionary<Guid, long> { [a] = 0 });
        savedZero.InitializeBranchReadBaseline(100);
        savedZero.NoteBranchMessage(a, 10);
        Assert(savedZero.UnreadCount == 1 && savedZero.ReadThroughForBranch(a) == 0,
            "first snapshot overwrote an explicitly saved zero read boundary");
    }

    private static void CheckReadPersistence()
    {
        var directory = Path.Combine(Path.GetTempPath(), "HarnessHub-card-read-" + Guid.NewGuid().ToString("N"));
        var project = Guid.NewGuid();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        try
        {
            var store = new UiStateStore(directory);
            store.LoadAsync().GetAwaiter().GetResult();
            store.SetReadThrough(project, 40);
            store.SetBranchReadThrough(project, a, 60);
            store.SetBranchReadThrough(project, a, 15);
            store.SetBranchReadThrough(project, b, 45);
            store.DisposeAsync().AsTask().GetAwaiter().GetResult();
            var reopened = new UiStateStore(directory);
            var snapshot = reopened.LoadAsync().GetAwaiter().GetResult();
            Assert(snapshot.ReadThrough[project] == 40 && snapshot.BranchReadThrough[(project, a)] == 60
                && snapshot.BranchReadThrough[(project, b)] == 45, "branch cursor persistence regressed or overwrote legacy state");
            reopened.ForgetBranchReadThrough(project, a);
            reopened.DisposeAsync().AsTask().GetAwaiter().GetResult();
            var afterDelete = new UiStateStore(directory);
            var remaining = afterDelete.LoadAsync().GetAwaiter().GetResult();
            Assert(!remaining.BranchReadThrough.ContainsKey((project, a)) && remaining.BranchReadThrough[(project, b)] == 45,
                "deleting one branch removed another branch's saved position");
            afterDelete.Forget(project);
            afterDelete.DisposeAsync().AsTask().GetAwaiter().GetResult();
            var cleared = new UiStateStore(directory);
            Assert(cleared.LoadAsync().GetAwaiter().GetResult().BranchReadThrough.Count == 0, "forget left branch read state behind");
            cleared.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    private static void CheckUnbranchedUnreadReplay()
    {
        var group = new GroupViewModel("合成旧会话", "", [Colors.CadetBlue], [], new Channel());
        group.RestoreReadThrough(40);
        group.NoteUnbranchedMessage(30);
        group.NoteUnbranchedMessage(50);
        group.NoteUnbranchedMessage(50);
        group.NoteUnbranchedMessage(60);
        Assert(group.UnreadCount == 2, "unbranched unread ignored the legacy read cursor or counted a replay twice");
        group.MarkRead(50);
        Assert(group.UnreadCount == 1, "marking an unbranched conversation read discarded a later unread event");
        group.NoteUnbranchedMessage(50);
        Assert(group.UnreadCount == 1, "already-read unbranched replay restored the badge");
        var branch = Guid.NewGuid();
        group.NoteBranchMessage(branch, 70);
        Assert(group.UnreadCount == 2, "branch refresh overwrote the compatibility unread count");
        group.MarkUnbranchedRead(60);
        Assert(group.UnreadCount == 1, "clearing legacy unread discarded another branch's unread");
        group.NoteUnbranchedMessage(60);
        Assert(group.UnreadCount == 1, "read-through failed to fence a legacy replay after branch refresh");
    }

    private static void CheckContextCard(string? output)
    {
        var member = WorkPanelChecks.Friend("合成上下文", Colors.CadetBlue, Colors.SteelBlue);
        var card = new MemberRuntimeCardViewModel(member, null);
        Assert(double.IsNaN(card.ContextFirstShare) && card.Context.CompositionNote.Contains("未上报") && !card.Context.HasBreakdown
            && card.Context.CompositionGapText == card.Context.CompositionNote, "missing context invented a zero or hid its reason");
        var template = (DataTemplate)Application.Current.FindResource("MemberRuntimeCardTemplate");
        var content = (FrameworkElement)template.LoadContent();
        content.DataContext = card;
        var window = new Window { Content = content, SizeToContent = SizeToContent.WidthAndHeight, ShowActivated = false, ShowInTaskbar = false };
        void Pump() => window.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(() => { }));
        CounterValue Estimate(long value) => new() { Value = value, Quality = MetricQuality.Estimated, Source = "synthetic" };
        MemberRuntimeCardViewModel Card(ReceiverContextBreakdown breakdown, string model, string effort) =>
            new(member, new ChatRuntimeViewModel(new ReceiverRuntime
            {
                ObservedAt = DateTimeOffset.UtcNow,
                Model = new RuntimeModel { Id = model, Basis = ModelBasis.Effective },
                Reasoning = new RuntimeReasoning { EffortRaw = effort, Basis = ReasoningBasis.Configured },
                Context = new ReceiverRuntimeContext
                {
                    UsedTokens = Estimate(626000),
                    WindowTokens = new WindowValue { Value = 1048576, Quality = MetricQuality.Reported, Source = "synthetic" },
                    Basis = ContextBasis.EstimatedWindow,
                    Breakdown = breakdown
                }
            }, true));
        window.Show();
        try
        {
            window.UpdateLayout();
            Pump();
            var contextSection = (FrameworkElement)content.FindName("ContextComposition");
            var legend = (FrameworkElement)content.FindName("ContextLegend");
            var statusLine = (TextBlock)content.FindName("StatusLineText");
            var bar = (ContextBar)content.FindName("ContextUsageBar");
            Color Paint(string key) => ((SolidColorBrush)Application.Current.FindResource(key)).Color;
            Color[] categories = [Paint("Brush.Usage.CacheWrite"), Paint("Brush.Usage.CacheRead"), Paint("Brush.Usage.Output")];
            bool NeutralUsage() => bar.FirstBrush is SolidColorBrush { Color: var fill } && fill == Paint("Brush.Meter.Fill") && !categories.Contains(fill);
            // The card lives in a ToolTip host: any press dismisses it, so the composition must not hide behind a click.
            Assert(content.FindName("ContextCompositionToggle") is null && content.FindName("ContextCompositionPopup") is null
                && !Descendants<System.Windows.Controls.Primitives.Popup>(content).Any(),
                "the hover card still hides its composition behind a click that closes the ToolTip host");
            // 2026-12-22 Item 7: missing context hides the entire context block cleanly instead of showing a filler note.
            Assert(!contextSection.IsVisible && !legend.IsVisible,
                "an unreported context should hide ContextComposition cleanly on the hover card");
            Assert(NeutralUsage(), "an unknown composition painted occupancy in a category colour");

            const string longModel = "anthropic/claude-sonnet-4-5-20250929-thinking-extended-preview";
            var known = Card(new ReceiverContextBreakdown { SystemTokens = Estimate(698), ToolsTokens = Estimate(141000), MessageTokens = Estimate(484302) },
                longModel, "xhigh-extended-budget");
            content.DataContext = known;
            Pump(); content.UpdateLayout();
            var amounts = Descendants<TextBlock>(legend).Where(text => text.IsVisible && AutomationProperties.GetName(text) is { Length: > 0 }).ToArray();
            Assert(contextSection.IsVisible && legend.IsVisible && amounts.Length == 3
                && amounts.Select(text => text.Text).SequenceEqual(new[] { known.Context.SystemText, known.Context.ToolsText, known.Context.MessageText })
                && amounts.Select(AutomationProperties.GetName).SequenceEqual(new[] { known.Context.SystemText, known.Context.ToolsText, known.Context.MessageText }),
                "the persistent legend lost a category, its amount or its full accessible name");
            AssertFits(content, amounts, "context legend amounts");
            Assert(bar.FirstBrush is SolidColorBrush { Color: var systemFill } && systemFill == categories[0],
                "a complete composition no longer paints its system segment in the legend colour");
            Assert(statusLine.Text.Contains(longModel, StringComparison.Ordinal)
                && statusLine.Text.Contains("xhigh-extended-budget", StringComparison.Ordinal)
                && !statusLine.Text.Contains("（配置）", StringComparison.Ordinal)
                && statusLine.TextWrapping == TextWrapping.Wrap,
                $"hover status line did not render full wrapped model/effort without （配置）: '{statusLine.Text}'");
            AssertFits(content, [statusLine], "hover status line");
            Console.WriteLine($"RUNTIME CARD width={content.ActualWidth:F1} DIP; status height={statusLine.ActualHeight:F1}; legend={string.Join(",", amounts.Select(text => $"{text.ActualWidth:F1}"))}");
            if (output is not null) SaveCardThemes(content, output, "avatar-runtime-card-composition");

            var partial = Card(new ReceiverContextBreakdown { SystemTokens = Estimate(698), ToolsTokens = new CounterValue { Quality = MetricQuality.Unknown }, MessageTokens = Estimate(484302) },
                "gpt-5", "high");
            content.DataContext = partial;
            Pump(); content.UpdateLayout();
            var partialLegendItems = Descendants<TextBlock>(legend).Where(text => text.IsVisible && AutomationProperties.GetName(text) is { Length: > 0 }).ToArray();
            Assert(contextSection.IsVisible && legend.IsVisible && !partial.Context.HasComposition
                && partialLegendItems.Select(t => t.Text).SequenceEqual(new[] { partial.Context.SystemText, partial.Context.MessageText })
                && !partialLegendItems.Any(text => text.Text.Contains("未提供", StringComparison.Ordinal) || text.Text == "0"),
                "a partial composition did not hide unknown breakdown items cleanly");
            // The fallback bar is used / window only; it must not reuse the legend's 系统 colour (2026-12-10 round 2).
            Assert(NeutralUsage() && partial.ContextFirstShare == partial.Context.UsedShare && partial.ContextSecondShare == 0 && partial.ContextThirdShare == 0
                && partial.Context.SystemAmount == known.Context.SystemAmount && partial.Context.ToolsAmount == "未提供" && partial.ContextValue == known.ContextValue,
                "a partial composition painted occupancy in a category colour or changed used / reported / unknown values");
            if (output is not null) SaveCardThemes(content, output, "avatar-runtime-card-partial");

            content.DataContext = card;
            Pump(); content.UpdateLayout();
            if (output is not null) SaveCardThemes(content, output, "avatar-runtime-card-missing");
        }
        finally { window.Close(); Pump(); }
    }

    private static void AssertFits(FrameworkElement body, TextBlock[] values, string what)
    {
        var dpi = VisualTreeHelper.GetDpi(body);
        Assert(values.Length > 0 && values.All(text =>
        {
            var metrics = new FormattedText(text.Text, System.Globalization.CultureInfo.CurrentUICulture,
                text.FlowDirection, new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch),
                text.FontSize, text.Foreground, dpi.PixelsPerDip) { MaxTextWidth = Math.Max(1, text.ActualWidth) };
            var left = text.TranslatePoint(new Point(), body).X;
            var right = text.TranslatePoint(new Point(text.ActualWidth, 0), body).X;
            return text.IsVisible && text.ActualHeight >= metrics.Height - .5
                && left >= -.5 && right <= body.ActualWidth + .5;
        }), what + " were clipped, hidden or overflowed the 300 DIP card");
    }

    private static void SaveCardThemes(FrameworkElement card, string output, string name)
    {
        var dicts = Application.Current.Resources.MergedDictionaries;
        var original = dicts.FirstOrDefault(dictionary => dictionary.Source?.OriginalString.Contains("Themes/Palette.", StringComparison.OrdinalIgnoreCase) == true);
        try
        {
            foreach (var palette in new[] { "Light", "Dark" })
            {
                var next = new ResourceDictionary { Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml") };
                var current = dicts.FirstOrDefault(dictionary => dictionary.Source?.OriginalString.Contains("Themes/Palette.", StringComparison.OrdinalIgnoreCase) == true);
                if (current is not null) dicts[dicts.IndexOf(current)] = next; else dicts.Add(next);
                card.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(() => { }));
                card.UpdateLayout();
                Settle(card);
                SaveCard(card, output, $"{name}-{palette.ToLowerInvariant()}.png");
            }
        }
        finally
        {
            var current = dicts.FirstOrDefault(dictionary => dictionary.Source?.OriginalString.Contains("Themes/Palette.", StringComparison.OrdinalIgnoreCase) == true);
            if (original is not null && current is not null) dicts[dicts.IndexOf(current)] = original;
        }
    }

    /// <summary>Lets the bar's 420 ms share tween finish so the capture shows the settled proportions.</summary>
    private static void Settle(FrameworkElement card)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        var timer = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(600), System.Windows.Threading.DispatcherPriority.Background,
            (sender, _) => { ((System.Windows.Threading.DispatcherTimer)sender!).Stop(); frame.Continue = false; }, card.Dispatcher);
        timer.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    /// <summary>Renders the production card template on the hover-card surface brush, padded like the ToolTip shell.</summary>
    private static void SaveCard(FrameworkElement card, string output, string fileName)
    {
        var dpi = VisualTreeHelper.GetDpi(card);
        const double pad = 14;
        var width = card.ActualWidth + pad * 2;
        var height = card.ActualHeight + pad * 2;
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRoundedRectangle((Brush)Application.Current.FindResource("Brush.Tip"),
                new Pen((Brush)Application.Current.FindResource("Brush.Border"), 1), new Rect(0.5, 0.5, width - 1, height - 1), 16, 16);
            context.DrawRectangle(new VisualBrush(card), null, new Rect(pad, pad, card.ActualWidth, card.ActualHeight));
        }
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
            (int)Math.Ceiling(width * dpi.DpiScaleX), (int)Math.Ceiling(height * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(output);
        using var stream = File.Create(Path.Combine(output, fileName));
        encoder.Save(stream);
    }

    private static void CheckChevronAnimation()
    {
        var icon = new HubIcon();
        var window = new Window { Content = icon, Width = 120, Height = 60, ShowActivated = false, ShowInTaskbar = false };
        Motion.SetTurn(icon, 180);
        window.Show();
        try
        {
            window.UpdateLayout();
            var rotate = icon.RenderTransform is TransformGroup group
                ? group.Children.OfType<RotateTransform>().First()
                : (RotateTransform)icon.RenderTransform;
            Assert(rotate.Angle == 180 && !rotate.HasAnimatedProperties, "a collapsed/recycled chevron kept a rotation clock");
            Motion.SetTurn(icon, 0);
            Assert(rotate.HasAnimatedProperties, "an expanded chevron no longer animates");
            icon.DataContext = new object();
            Assert(!rotate.HasAnimatedProperties && rotate.Angle == 0,
                "recycling an approval card left its chevron spinning");
        }
        finally { window.Close(); }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + message);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T item) yield return item;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}

internal sealed class CardClock : TimeProvider
{
    private DateTimeOffset now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => now;
    public void Advance(TimeSpan elapsed) => now += elapsed;
}
