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
        Console.WriteLine("PASS: phase-two cards debounce stop only, deduplicate branch unread/replay, persist independent read positions and expand context only on click");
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
        Assert(double.IsNaN(card.ContextFirstShare) && card.Context.CompositionNote.Contains("未上报"), "missing context invented a zero");
        var template = (DataTemplate)Application.Current.FindResource("MemberRuntimeCardTemplate");
        var content = (FrameworkElement)template.LoadContent();
        var otherContent = (FrameworkElement)template.LoadContent();
        content.DataContext = card;
        otherContent.DataContext = card; // The cached member runtime card is shared across avatar views.
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(content); panel.Children.Add(otherContent);
        var window = new Window { Content = panel, Width = 680, Height = 560, ShowActivated = false, ShowInTaskbar = false };
        void Pump() => window.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(() => { }));
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Invoke(Button button)
        {
            var peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(button);
            ((System.Windows.Automation.Provider.IInvokeProvider)peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke)).Invoke();
            Pump();
        }
        void Escape(UIElement element)
        {
            element.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(element), 0, System.Windows.Input.Key.Escape)
                { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });
        }
        window.Show();
        var popup = (System.Windows.Controls.Primitives.Popup)content.FindName("ContextCompositionPopup");
        var otherPopup = (System.Windows.Controls.Primitives.Popup)otherContent.FindName("ContextCompositionPopup");
        // Input ordering is under test; remove decorative close animation. Closed itself may still be dispatched later.
        popup.PopupAnimation = otherPopup.PopupAnimation = System.Windows.Controls.Primitives.PopupAnimation.None;
        var diagnosedClose = false;
        void CloseForPlacementPress(Button button)
        {
            var closed = false;
            EventHandler? observed = null;
            observed = (_, _) => { closed = true; popup.Closed -= observed; };
            popup.Closed += observed;
            PopupToggle.SetNextCloseInput(button, PopupToggle.CloseInput.PlacementPress);
            popup.IsOpen = false;
            if (!diagnosedClose) Console.WriteLine($"context_popup_closed_deferred={!closed}");
            diagnosedClose = true;
        }
        try
        {
            window.UpdateLayout();
            Pump();
            var toggle = (Button)content.FindName("ContextCompositionToggle");
            var otherToggle = (Button)otherContent.FindName("ContextCompositionToggle");
            Assert(ReferenceEquals(PopupToggle.GetTarget(toggle), popup) && ReferenceEquals(PopupToggle.GetTarget(otherToggle), otherPopup)
                && !popup.IsOpen && !otherPopup.IsOpen, "context views do not own separate initially closed popups");
            Click(toggle); Pump();
            Assert(popup.IsOpen && !otherPopup.IsOpen, "one avatar opened the other view's context popup");
            var composition = (FrameworkElement)popup.Child;
            var amounts = Descendants<TextBlock>(composition).Where(text =>
                AutomationProperties.GetName(text) is { Length: > 0 } name &&
                (name.StartsWith("系统", StringComparison.Ordinal) || name.StartsWith("工具", StringComparison.Ordinal)
                    || name.StartsWith("消息", StringComparison.Ordinal))).ToArray();
            Assert(amounts.Length == 3 && amounts.All(text => text.TextAlignment == TextAlignment.Right),
                "context composition amounts must be right-aligned and retain their full accessible names");
            AssertCompactComposition(composition, amounts);
            Click(toggle); Pump();
            Assert(!popup.IsOpen, "context click did not close the in-app popup");
            Invoke(toggle);
            Assert(popup.IsOpen, "the next context activation did not immediately reopen");
            Escape(toggle);
            Assert(!popup.IsOpen, "Escape did not close the context popup");
            Invoke(toggle);
            Assert(popup.IsOpen, "Escape armed a delay that swallowed the next activation");
            PopupToggle.SetNextCloseInput(toggle, PopupToggle.CloseInput.Other);
            popup.IsOpen = false;
            Invoke(toggle);
            Assert(popup.IsOpen, "outside dismissal swallowed the next activation");

            CloseForPlacementPress(toggle);
            Click(toggle); // No Dispatcher turn: the native Closed callback has not run yet.
            Assert(!popup.IsOpen, "MouseUp/Click before the native Closed callback reopened the dismissed popup");
            Click(toggle); // Reopen before the old native close callback is delivered too.
            Pump();
            Assert(popup.IsOpen, "a deferred native Closed callback poisoned the next legitimate activation");

            CloseForPlacementPress(toggle);
            Pump(); // A held press may span arbitrarily many Dispatcher turns before MouseUp/Click.
            Click(toggle); Pump();
            Assert(!popup.IsOpen, "the same placement press reopened the popup after dismissing it");
            Invoke(toggle);
            Assert(popup.IsOpen, "the click after the consumed placement press could not reopen");

            CloseForPlacementPress(toggle);
            toggle.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
                { RoutedEvent = System.Windows.Input.Mouse.PreviewMouseUpEvent });
            Pump(); Invoke(toggle);
            Assert(popup.IsOpen, "canceled mouse release left a stale suppression for the next click");
            CloseForPlacementPress(toggle);
            toggle.RaiseEvent(new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0)
                { RoutedEvent = System.Windows.Input.Mouse.LostMouseCaptureEvent });
            Pump(); Invoke(toggle);
            Assert(popup.IsOpen, "lost mouse capture left a stale suppression for the next click");

            CloseForPlacementPress(toggle);
            Pump(); Invoke(otherToggle);
            Assert(otherPopup.IsOpen && !popup.IsOpen, "a close guard in one avatar suppressed or opened the other shared-model view");
            Click(otherToggle); Invoke(otherToggle);
            Assert(otherPopup.IsOpen, "the second avatar's next activation was not independent");
            Click(toggle); Pump();
            Assert(!popup.IsOpen, "another avatar consumed this view's own placement guard");
            Invoke(toggle);
            Assert(popup.IsOpen, "the first avatar did not recover after its guard was consumed");
            // The compact value column must fit real estimated amounts, not only the short unknown placeholder.
            popup.IsOpen = otherPopup.IsOpen = false;
            Pump();
            CounterValue Estimate(long value) => new() { Value = value, Quality = MetricQuality.Estimated, Source = "synthetic" };
            var known = new MemberRuntimeCardViewModel(member, new ChatRuntimeViewModel(new ReceiverRuntime
            {
                ObservedAt = DateTimeOffset.UtcNow,
                Context = new ReceiverRuntimeContext
                {
                    UsedTokens = Estimate(626000),
                    WindowTokens = new WindowValue { Value = 1048576, Quality = MetricQuality.Reported, Source = "synthetic" },
                    Basis = ContextBasis.EstimatedWindow,
                    Breakdown = new ReceiverContextBreakdown
                    { SystemTokens = Estimate(698), ToolsTokens = Estimate(141000), MessageTokens = Estimate(484302) }
                }
            }, true));
            content.DataContext = known;
            Pump(); Invoke(toggle); Pump();
            var valueBody = (FrameworkElement)popup.Child;
            var valueLabels = Descendants<TextBlock>(valueBody).Where(text => AutomationProperties.GetName(text) is { Length: > 0 }).ToArray();
            Assert(valueLabels.Length == 3 && valueLabels.Select(text => text.Text).SequenceEqual(
                new[] { known.Context.SystemAmount, known.Context.ToolsAmount, known.Context.MessageAmount })
                && valueLabels.Select(AutomationProperties.GetName).SequenceEqual(
                    new[] { known.Context.SystemText, known.Context.ToolsText, known.Context.MessageText }),
                "estimated context amounts or full accessible names changed in the compact popup");
            AssertCompactComposition(valueBody, valueLabels);
            if (output is not null) SaveContextPopup(popup, output);
            Escape((UIElement)popup.Child);
            Assert(!popup.IsOpen, "Escape from inside the popup did not close it");
        }
        finally { window.Close(); Pump(); }
        Assert(!popup.IsOpen && !otherPopup.IsOpen, "unloaded avatar left a detached popup open");
    }

    private static void AssertCompactComposition(FrameworkElement body, TextBlock[] values)
    {
        body.UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(body);
        Assert(body.ActualWidth is >= 188 and <= 220.5
            && Descendants<StackPanel>(body).Any(panel => panel.ActualWidth >= 187.5 && panel.ActualWidth <= body.ActualWidth + .5)
            && !Descendants<TextBlock>(body).Any(text => text.Text.Contains("更新于", StringComparison.Ordinal)
                || text.Text.Contains("构成估算", StringComparison.Ordinal) || text.Text.Contains("窗口", StringComparison.Ordinal)),
            "context popup is not a compact composition-only layout");
        Assert(values.Length == 3 && values.All(text =>
        {
            var metrics = new FormattedText(text.Text, System.Globalization.CultureInfo.CurrentUICulture,
                text.FlowDirection, new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch),
                text.FontSize, text.Foreground, dpi.PixelsPerDip);
            var left = text.TranslatePoint(new Point(), body).X;
            var right = text.TranslatePoint(new Point(text.ActualWidth, 0), body).X;
            return text.IsVisible && text.ActualHeight >= metrics.Height - .5
                && text.TextAlignment == TextAlignment.Right && !string.IsNullOrWhiteSpace(AutomationProperties.GetName(text))
                && text.ActualWidth >= metrics.WidthIncludingTrailingWhitespace + text.Padding.Left + text.Padding.Right - .5
                && left >= -.5 && right <= body.ActualWidth + .5;
        }), "context composition values were clipped, hidden, misaligned or lost accessible names");
        Console.WriteLine($"CONTEXT POPUP width={body.ActualWidth:F1} DIP; values={string.Join(",", values.Select(text => $"{text.ActualWidth:F1}"))}; DPI={dpi.PixelsPerInchX:F0}x{dpi.PixelsPerInchY:F0}");
    }

    private static void SaveContextPopup(System.Windows.Controls.Primitives.Popup popup, string output)
    {
        if (popup.Child is not FrameworkElement child) return;
        child.UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(child);
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
            (int)Math.Ceiling((child.ActualWidth + child.Margin.Left + child.Margin.Right) * dpi.DpiScaleX),
            (int)Math.Ceiling((child.ActualHeight + child.Margin.Top + child.Margin.Bottom) * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(child);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(output);
        using var stream = File.Create(Path.Combine(output, "avatar-context-popup.png"));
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
