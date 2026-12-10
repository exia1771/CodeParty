using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Receivers;

internal static class ActivityBarExperienceChecks
{
    public static void Run(string? output)
    {
        var a = WorkPanelChecks.Friend("合成甲", Colors.Teal, Colors.CadetBlue);
        var b = WorkPanelChecks.Friend("合成乙", Colors.Coral, Colors.Goldenrod);
        var c = WorkPanelChecks.Friend("合成丙", Colors.Orchid, Colors.Plum);
        var d = WorkPanelChecks.Friend("合成癸", Colors.Gray, Colors.DarkGray);
        var group = new GroupViewModel("合成活动语义", "", [Colors.Teal, Colors.Coral], [a, b, c, d], new Channel());
        var waiting = new ActivityRowViewModel("waiting");
        waiting.Set(b, b.Name, "等你决定", false, null, null, null, null, null, null, "", "waiting");
        var blocked = new ActivityRowViewModel("blocked");
        blocked.Set(c, c.Name, "接入受阻", false, null, null, null, "Warning", null, null, "", "blocked");
        var idle = new ActivityRowViewModel("idle");
        idle.ShowMember(a);
        var extraIdle = new ActivityRowViewModel("extra-idle");
        extraIdle.ShowMember(d);
        Add(group, waiting, blocked, idle, extraIdle);

        var fixture = new ChatFixture(group);
        var view = new ChatView { DataContext = fixture };
        var window = Show(view, 1980, 620);
        try
        {
            var bar = (FrameworkElement)view.FindName("ActivityBar");
            Drain();
            Pause(350);
            var waitingRow = RowFor(bar, waiting);
            var blockedRow = RowFor(bar, blocked);
            var idleRow = RowFor(bar, idle);
            var waitingDetail = Descendants<TextBlock>(waitingRow).Single(text => text.Name == "RowDetail");
            var blockedDetail = Descendants<TextBlock>(blockedRow).Single(text => text.Name == "RowDetail");
            Assert(waitingDetail.IsVisible && waitingDetail.Text == "等你决定"
                && blockedDetail.IsVisible && blockedDetail.Text == "接入受阻",
                $"waiting/blocked rows did not carry their real status text (waiting='{waitingDetail.Text}', blocked='{blockedDetail.Text}')");
            Assert(Equals(Descendants<Border>(waitingRow).Single(item => item.Name == "Frame").BorderBrush, view.FindResource("Brush.Warning"))
                && Equals(Descendants<Border>(blockedRow).Single(item => item.Name == "Frame").BorderBrush, view.FindResource("Brush.Danger")),
                "waiting/blocked rows did not use warning/danger semantics");
            Assert(Descendants<Border>(idleRow).Single(item => item.Name == "Wash").Opacity == 0
                && Descendants<Grid>(idleRow).Single(item => item.Name == "RowMetrics").Visibility == Visibility.Collapsed
                && Equals(Descendants<TextBlock>(idleRow).Single(item => item.Name == "RowName").Foreground, view.FindResource("Brush.TextMuted")),
                "idle row still competes with working/waiting rows");
            var wideOverflow = (Button)view.FindName("ActivityOverflow");
            var wideLayout = view.ActivityLayout!;
            Assert(wideLayout.HasOverflow && Equals(wideOverflow.Content, "+1")
                && Math.Abs(wideLayout.BandWidth - (view.ActivityWidth - ActivityBarLayout.OverflowButtonWidth)) < .5,
                $"wide overflow did not reserve exactly the +1 button ({wideLayout.BandWidth:0}/{view.ActivityWidth:0})");
            AssertCircleBounds(wideOverflow);
            Save(window, output, "activity-states-light.png");
            foreach (var palette in new[] { "Dark", "HighContrast" })
            {
                var dictionary = new ResourceDictionary
                {
                    Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml")
                };
                Application.Current.Resources.MergedDictionaries.Add(dictionary);
                Drain();
                AssertCircleBounds(wideOverflow);
                Save(window, output, $"activity-states-{palette.ToLowerInvariant()}.png");
                Application.Current.Resources.MergedDictionaries.Remove(dictionary);
                Drain();
            }
            // Direct action: the status segment opens the existing flyout without a modal intermediary.
            var now = Descendants<Button>(waitingRow).Single(button => button.Name == "ActivityNow");
            ((System.Windows.Automation.Provider.IInvokeProvider)new System.Windows.Automation.Peers.ButtonAutomationPeer(now)
                .GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke)!).Invoke();
            Pause(200);
            var flyout = (System.Windows.Controls.Primitives.Popup)view.FindName("ActivityFlyout");
            Assert(flyout.IsOpen, "waiting status did not open the existing activity flyout");
            flyout.IsOpen = false;
            Drain();

            window.Width = 760;
            Drain();
            Save(window, output, "activity-states-narrow.png");
            var narrowOverflow = (Button)view.FindName("ActivityOverflow");
            Assert(bar.ActualHeight is >= 70 and <= 80 && narrowOverflow.IsVisible && Equals(narrowOverflow.Content, "+3"),
                $"narrow activity bar lost its fixed height or compact +3 (height={bar.ActualHeight:0}, content={narrowOverflow.Content})");
            AssertCircleBounds(narrowOverflow);
            AssertClickable(narrowOverflow);
            ((System.Windows.Automation.Provider.IInvokeProvider)new System.Windows.Automation.Peers.ButtonAutomationPeer(narrowOverflow)
                .GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(fixture.IsMembersTileVisible && !Application.Current.Windows.OfType<ActivityOverflowWindow>().Any(w => w.IsVisible),
                "narrow +3 did not show the existing member tile");
            ((System.Windows.Automation.Provider.IInvokeProvider)new System.Windows.Automation.Peers.ButtonAutomationPeer(narrowOverflow)
                .GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(!fixture.IsMembersTileVisible, "narrow +3 did not hide the existing member tile");
            window.Width = 1980;
            Drain();
            Assert(wideOverflow.IsVisible && Equals(wideOverflow.Content, "+1") && Math.Abs(view.ActivityLayout!.BandWidth - (view.ActivityWidth - ActivityBarLayout.OverflowButtonWidth)) < .5,
                "returning to wide width did not restore the +1 budget");
            AssertCircleBounds(wideOverflow);

            var second = new GroupViewModel("合成切换组", "", [Colors.Gray, Colors.SlateGray], [a], new Channel());
            var secondRow = new ActivityRowViewModel("second");
            secondRow.Set(a, a.Name, "等你决定", false, null, null, null, null, null, null, "", "waiting");
            Add(second, secondRow);
            fixture.SelectedGroup = second;
            Drain();
            Pause(250);
            Assert(Descendants<Grid>(bar).Any(row => row.Name == "ActivityRow" && ReferenceEquals(row.DataContext, secondRow)),
                "switching conversations left the previous activity rows on screen");

            var fullButtonStyle = (Style)bar.FindResource("ActivityBarCircleButton");
            var fullButton = new Button { Style = fullButtonStyle, Width = 40, Height = 40, Content = "40" };
            var fullHost = new Grid { Width = 60, Height = 60 };
            fullHost.Children.Add(fullButton);
            var fullWindow = Show(fullHost, 60, 60);
            try
            {
                Drain();
                AssertCircleBounds(fullButton);
            }
            finally { fullWindow.Close(); }

            var endedGroup = new GroupViewModel("合成结束组", "", [Colors.Teal, Colors.Gray], [a, b], new Channel());
            var ended = new ActivityRowViewModel("ended");
            ended.Set(a, a.Name, Loc.T("Usage.0033"), false, null, null, null, null, null, null, "", "thinking");
            ended.Stop(a, DateTimeOffset.Now);
            var endedIdle = new ActivityRowViewModel("ended-idle");
            endedIdle.ShowMember(b);
            Add(endedGroup, ended, endedIdle);
            var endedView = new ChatView { DataContext = new ChatFixture(endedGroup) };
            var endedWindow = Show(endedView, 1980, 620);
            try
            {
                var endedBar = (FrameworkElement)endedView.FindName("ActivityBar");
                Drain();
                Pause(300);
                var endedRow = RowFor(endedBar, ended);
                Assert(Descendants<Border>(endedRow).Single(item => item.Name == "Wash").Opacity <= 0.35
                    && Descendants<TextBlock>(endedRow).Single(item => item.Name == "RowDetail").Opacity <= 0.7,
                    "ended row did not keep the low-emphasis treatment");
                Save(endedWindow, output, "activity-ended-light.png");
            }
            finally { endedWindow.Close(); }

            var empty = new GroupViewModel("合成空闲组", "", [Colors.Gray, Colors.SlateGray],
                [WorkPanelChecks.Friend("合成空闲甲", Colors.Gray, Colors.SlateGray),
                 WorkPanelChecks.Friend("合成空闲乙", Colors.Gray, Colors.DarkGray)], new Channel());
            var emptyView = new ChatView { DataContext = new ChatFixture(empty) };
            var emptyWindow = Show(emptyView, 1980, 620);
            try
            {
                var emptyBar = (FrameworkElement)emptyView.FindName("ActivityBar");
                Drain();
                Pause(350);
                var emptyLayout = emptyView.ActivityLayout!;
                Assert(emptyBar.IsVisible && empty.Activity.AllRows.Count == 2
                    && empty.Activity.AllRows.All(row => row.IsIdle)
                    && !emptyLayout.HasOverflow && Math.Abs(emptyLayout.BandWidth - emptyView.ActivityWidth) < .5
                    && !((Button)emptyView.FindName("ActivityOverflow")).IsVisible,
                    "an idle/no-overflow bar still reserved the +N budget");
                Save(emptyWindow, output, "activity-idle-light.png");
                var idleRows = Descendants<Grid>(emptyBar).Where(row => row.Name == "ActivityRow").ToArray();
                Assert(idleRows.Length > 0 && idleRows.All(row =>
                    Descendants<Border>(row).Single(item => item.Name == "Wash").Opacity == 0
                    && Descendants<Grid>(row).Single(item => item.Name == "RowMetrics").Visibility == Visibility.Collapsed),
                    "idle-only bar still rendered identity washes or empty metrics");
            }
            finally { emptyWindow.Close(); }
        }
        finally { window.Close(); Drain(); }
        CheckE5AndNarrowActivityStates();
        Console.WriteLine("PASS: waiting/blocked text+border, idle low emphasis, compact +N (other check), direct flyout, E5/retrying/420-narrow en/zh, and narrow bar");
    }

    private static void CheckE5AndNarrowActivityStates()
    {
        var previousLanguage = AppLocalization.Current.Choice;
        var now = DateTimeOffset.UtcNow;
        var legacyFriend = WorkPanelChecks.Friend("合成A旧版", Colors.Teal, Colors.CadetBlue);
        var e5Friend = WorkPanelChecks.Friend("合成E5", Colors.SteelBlue, Colors.CadetBlue);
        var retryFriend = WorkPanelChecks.Friend("合成重试", Colors.Coral, Colors.Goldenrod);
        legacyFriend.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ActivitySince = now.AddSeconds(-20), ReportedAt = now, ExpiresAt = now.AddMinutes(5)
        }, true, now));
        e5Friend.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "act-e5", StartedAt = now.AddSeconds(-15), NativeProgressAt = now.AddSeconds(-4) },
            ActivitySince = now.AddSeconds(-15), ReportedAt = now, ExpiresAt = now.AddMinutes(5)
        }, true, now));
        retryFriend.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "act-retry", StartedAt = now.AddSeconds(-10), NativeProgressAt = now.AddSeconds(-2) },
            Error = new ReceiverError { Code = ReceiverErrorCodes.AgentUpstreamUnavailable, At = now },
            ActivitySince = now.AddSeconds(-10), ReportedAt = now, ExpiresAt = now.AddMinutes(5)
        }, true, now));

        var group = new GroupViewModel("合成E5窄窗", "", [Colors.Teal, Colors.Coral], [legacyFriend, e5Friend, retryFriend], new Channel());
        group.Thinking.Update([legacyFriend, e5Friend, retryFriend]);
        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(view, 420, 620);
        try
        {
            AppLocalization.Current.Apply(LanguageChoice.ZhCn);
            Drain();
            var bar = (FrameworkElement)view.FindName("ActivityBar");
            var overflow = (Button)view.FindName("ActivityOverflow");
            var layout = view.ActivityLayout!;
            var unconfirmedRow = group.Activity.AllRows.Single(r => ReferenceEquals(r.Member, legacyFriend));
            var workingRow = group.Activity.AllRows.Single(r => ReferenceEquals(r.Member, e5Friend));
            var retryingRow = group.Activity.AllRows.Single(r => ReferenceEquals(r.Member, retryFriend));
            Assert(bar.IsVisible && bar.ActualHeight is >= 70 and <= 80 && layout.HasOverflow && Equals(overflow.Content, "+2"),
                $"420 narrow E5 activity bar failed compact layout (height={bar.ActualHeight:0}, overflow={overflow.Content})");
            AssertCircleBounds(overflow);
            AssertClickable(overflow);
            Assert(unconfirmedRow.Status == "processing" && unconfirmedRow.StateText == "处理中 · 原生进展未确认" && !unconfirmedRow.HasElapsed
                && workingRow.Status == "thinking" && workingRow.StateText == "工作中" && workingRow.HasElapsed
                && retryingRow.Status == "retrying" && retryingRow.StateText == "连不上服务，重试中",
                $"zh E5 activity rows mismatched: legacy='{unconfirmedRow.StateText}'/{unconfirmedRow.Status}, e5='{workingRow.StateText}'/{workingRow.Status}, retry='{retryingRow.StateText}'/{retryingRow.Status}");

            var narrowRowGrid = RowFor(bar, unconfirmedRow);
            Assert(ReferenceEquals(layout.Rows[0], unconfirmedRow)
                && Equals(Descendants<Border>(narrowRowGrid).Single(b => b.Name == "Frame").BorderBrush, view.FindResource("Brush.BorderStrong"))
                && !Equals(Descendants<Border>(narrowRowGrid).Single(b => b.Name == "Frame").BorderBrush, view.FindResource("Brush.AccentStrong")),
                "legacy unconfirmed processing pill falsely drew confirmed working accent border");

            AppLocalization.Current.Apply(LanguageChoice.EnUs);
            group.Thinking.Update([legacyFriend, e5Friend, retryFriend]);
            Drain();
            Assert(unconfirmedRow.StateText == "Processing · Progress unconfirmed"
                && workingRow.StateText == "Working"
                && retryingRow.StateText == "Server unreachable, retrying",
                $"en-US E5 activity rows mismatched: legacy='{unconfirmedRow.StateText}', e5='{workingRow.StateText}', retry='{retryingRow.StateText}'");
        }
        finally
        {
            group.Thinking.Reset();
            AppLocalization.Current.Apply(previousLanguage);
            window.Close();
            Drain();
        }
    }

    private static void Add(GroupViewModel group, params ActivityRowViewModel[] rows)
    {
        group.Activity.AllRows.Clear();
        group.Activity.Rows.Clear();
        foreach (var row in rows)
        {
            group.Activity.AllRows.Add(row);
            group.Activity.Rows.Add(row);
        }
    }

    private static void AssertClickable(Button button)
    {
        var center = new Point(button.ActualWidth / 2, button.ActualHeight / 2);
        var hit = button.InputHitTest(center) as DependencyObject;
        Assert(hit is not null && IsDescendantOf(hit, button) && button.IsHitTestVisible && button.IsEnabled,
            "the +N center is not hit-testable inside the arranged button");
    }

    private static bool IsDescendantOf(DependencyObject? candidate, DependencyObject ancestor)
    {
        for (var current = candidate; current is not null; current = VisualTreeHelper.GetParent(current))
            if (ReferenceEquals(current, ancestor)) return true;
        return false;
    }

    private static void AssertCircleBounds(Button button)
    {
        var circle = (Border)button.Template.FindName("Circle", button);
        var bounds = circle.TransformToAncestor(button).TransformBounds(new Rect(new Point(), circle.RenderSize));
        Assert(Math.Abs(button.ActualWidth - (button.Width is > 0 ? button.Width : 32)) < .5
            && circle.ActualWidth <= button.ActualWidth + .5 && circle.ActualHeight <= button.ActualHeight + .5
            && circle.CornerRadius.TopLeft <= button.ActualHeight / 2 + .5
            && bounds.Left >= -.5 && bounds.Top >= -.5
            && bounds.Right <= button.ActualWidth + .5 && bounds.Bottom <= button.ActualHeight + .5,
            $"overflow circle exceeds its button bounds (button={button.ActualWidth:0}x{button.ActualHeight:0}, circle={circle.ActualWidth:0}x{circle.ActualHeight:0}, radius={circle.CornerRadius.TopLeft:0}, bounds={bounds})");
    }

    private static Grid RowFor(FrameworkElement bar, ActivityRowViewModel row) =>
        Descendants<Grid>(bar).First(item => item.Name == "ActivityRow" && ReferenceEquals(item.DataContext, row));

    private static Window Show(FrameworkElement content, double width, double height)
    {
        var window = new Window { Content = content, Width = width, Height = height, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        Drain();
        return window;
    }

    private static void Save(FrameworkElement element, string? folder, string name)
    {
        if (folder is null) return;
        element.UpdateLayout();
        var width = Math.Max(1, (int)Math.Ceiling(element.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(element.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(folder);
        using var file = File.Create(Path.Combine(folder, name));
        encoder.Save(file);
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Pause(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
