using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;

internal static class ActivityBarExperienceChecks
{
    public static void Run(string? output)
    {
        var a = WorkPanelChecks.Friend("合成甲", Colors.Teal, Colors.CadetBlue);
        var b = WorkPanelChecks.Friend("合成乙", Colors.Coral, Colors.Goldenrod);
        var c = WorkPanelChecks.Friend("合成丙", Colors.Orchid, Colors.Plum);
        var group = new GroupViewModel("合成活动语义", "", [Colors.Teal, Colors.Coral], [a, b, c], new Channel());
        var waiting = new ActivityRowViewModel("waiting");
        waiting.Set(b, b.Name, "等你决定", false, null, null, null, null, null, null, "", "waiting");
        var blocked = new ActivityRowViewModel("blocked");
        blocked.Set(c, c.Name, "接入受阻", false, null, null, null, "Warning", null, null, "", "blocked");
        var idle = new ActivityRowViewModel("idle");
        idle.ShowMember(a);
        Add(group, waiting, blocked, idle);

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
            Save(window, output, "activity-states-light.png");
            foreach (var palette in new[] { "Dark", "HighContrast" })
            {
                var dictionary = new ResourceDictionary
                {
                    Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml")
                };
                Application.Current.Resources.MergedDictionaries.Add(dictionary);
                Drain();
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
            Assert(bar.ActualHeight is >= 70 and <= 80 && narrowOverflow.IsVisible && Equals(narrowOverflow.Content, "+2"),
                $"narrow activity bar lost its fixed height or compact +2 (height={bar.ActualHeight:0}, content={narrowOverflow.Content})");
            ((System.Windows.Automation.Provider.IInvokeProvider)new System.Windows.Automation.Peers.ButtonAutomationPeer(narrowOverflow)
                .GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke)!).Invoke();
            Drain();
            var membersWindow = view.ActivityMembersWindow;
            Assert(membersWindow is { IsVisible: true } && membersWindow.Layout?.OverflowRows.Count == 2,
                "narrow +2 did not open the all-member window with both hidden rows");
            membersWindow!.Close();
            Drain();

            var second = new GroupViewModel("合成切换组", "", [Colors.Gray, Colors.SlateGray], [a], new Channel());
            var secondRow = new ActivityRowViewModel("second");
            secondRow.Set(a, a.Name, "等你决定", false, null, null, null, null, null, null, "", "waiting");
            Add(second, secondRow);
            fixture.SelectedGroup = second;
            Drain();
            Pause(250);
            Assert(Descendants<Grid>(bar).Any(row => row.Name == "ActivityRow" && ReferenceEquals(row.DataContext, secondRow)),
                "switching conversations left the previous activity rows on screen");

            var endedGroup = new GroupViewModel("合成结束组", "", [Colors.Teal, Colors.Gray], [a, b], new Channel());
            var ended = new ActivityRowViewModel("ended");
            ended.Set(a, a.Name, "思考中", false, null, null, null, null, null, null, "", "thinking");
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
                Assert(emptyBar.IsVisible && empty.Activity.AllRows.Count == 2
                    && empty.Activity.AllRows.All(row => row.IsIdle),
                    "idle-only conversation lost its low-emphasis activity rows");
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
        Console.WriteLine("PASS: waiting/blocked text+border, idle low emphasis, compact +N (other check), direct flyout and narrow bar");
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
