using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;

/// <summary>
/// Synthetic, desktop-only checks for the chat list presentation. The data is created in memory;
/// no user history or real command text is read or rendered.
/// </summary>
internal static class ChatListModeChecks
{
    public static void Run(string? output)
    {
        var friend = new MemberViewModel("合成好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []);
        var group = new GroupViewModel("列表模式候选", "固定合成数据", [Colors.CadetBlue, Colors.SteelBlue], [friend], new Channel());
        group.SetUserCallName("Exia");
        var now = DateTimeOffset.Now.AddMinutes(-40);

        var first = new MessageItemViewModel(friend, "把聊天列表做成标题下的 Tab，气泡模式保留，先出设计再实施。", now) { MessageId = Guid.NewGuid() };
        group.AppendTimeline(first, now);
        group.AppendTimeline(new MessageItemViewModel(null, "可以。列表里先接真实消息和卡片，详情沿用现有气泡。", now.AddMinutes(1)), now.AddMinutes(1));
        var mention = new MessageItemViewModel(friend, "@Exia 列表行的展开先复用消息详情，不另做一套审批界面。", now.AddMinutes(2)) { MessageId = Guid.NewGuid() };
        group.AppendTimeline(mention, now.AddMinutes(2));
        var longMessage = new MessageItemViewModel(friend,
            "长内容检查：" + string.Concat(Enumerable.Repeat("这一行只显示安全摘要，整行展开后仍由原来的消息气泡呈现附件、引用和状态。", 4)),
            now.AddMinutes(3)) { MessageId = Guid.NewGuid() };
        group.AppendTimeline(longMessage, now.AddMinutes(3));
        group.AppendTimeline(new SystemEventViewModel("\uE946", "列表候选已接入真实时间线。", now.AddMinutes(4)), now.AddMinutes(4));
        group.AppendTimeline(new TaskCardViewModel("实现列表行展开与筛选", friend, "进行中", TaskTone.Active, "等待跨端审查", now.AddMinutes(5)), now.AddMinutes(5));

        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(view, 820, 900);
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var filterButton = (ToggleButton)view.FindName("ListFilterButton");
            Assert(filterButton.Visibility == Visibility.Collapsed, "filter button was visible before list mode");
            view.SetListMode(true);
            Pause(350);
            Assert(filterButton.Visibility == Visibility.Visible, "filter button did not appear with list mode");

            var surface = (ChatListView)view.FindName("ListSurface");
            var list = (ListBox)surface.FindName("Rows");
            Assert(view.IsListMode, "list mode was not selected");
            Assert(surface.IsVisible && history.Visibility == Visibility.Collapsed, "switching to list did not swap the surfaces");
            Assert(surface.Filter is not null && list.Items.Count == group.TimelineItems.Count,
                "list rows are not the group's real timeline");

            var popup = (Popup)view.FindName("ListFilterPopup");
            popup.IsOpen = true;
            Pause(250);
            if (popup.Child is not GlassCard filterCard || filterCard.DataContext is not ChatListFilterViewModel)
                throw new InvalidOperationException("filter popover did not bind to the list filter");
            filterCard.UpdateLayout();
            SaveElement(filterCard, output, "list-mode-filter-light.png");
            popup.IsOpen = false;
            Pause(120);

            // Compact row exists, and the full bubble is not instantiated until the row is opened.
            list.ScrollIntoView(mention);
            list.UpdateLayout();
            Pause(150);
            var container = list.ItemContainerGenerator.ContainerFromItem(mention) as DependencyObject
                ?? throw new InvalidOperationException("mention row was not realized");
            var rowButton = Descendants<Button>(container).FirstOrDefault(button => button.Name == "RowButton")
                ?? throw new InvalidOperationException("compact row button was not found");
            Assert(rowButton.IsVisible, "compact row is hidden");
            Assert(!Descendants<Border>(container).Any(border => border.Name == "Bubble" && border.IsVisible),
                "full bubble was created before the row was expanded");

            mention.IsListExpanded = true;
            list.UpdateLayout();
            Pause(300);
            var bubble = Descendants<Border>(container).FirstOrDefault(border => border.Name == "Bubble");
            Assert(bubble?.IsVisible == true, "expanding the row did not reuse the existing message detail");
            Save(window, output, "list-mode-expanded-light.png");

            mention.IsListExpanded = false;
            surface.Filter!.MentionsMe = true;
            Pause(250);
            var mentioned = list.Items.OfType<MessageItemViewModel>().ToArray();
            Assert(mentioned.Length == 1 && ReferenceEquals(mentioned[0], mention),
                $"mention filter returned {mentioned.Length} messages instead of the one @Exia message");
            Assert(surface.Filter.PendingCount == 0 && surface.Filter.MentionCount == 1,
                "filter counts do not match the synthetic timeline");

            surface.Filter.ShowMessages = false;
            surface.Filter.ShowCards = false;
            surface.Filter.ShowTasks = false;
            surface.Filter.ShowDecisions = false;
            surface.Filter.ShowSystem = false;
            surface.Filter.MentionsMe = false;
            Pause(250);
            Assert(surface.Filter.IsEmpty, "empty state was not reported when every content kind was filtered out");

            surface.Filter.Clear();
            Pause(250);
            Assert(!surface.Filter.IsEmpty, "clearing the filter did not restore content");

            surface.Filter.ShowDayDividers = false;
            Pause(200);
            Assert(!list.Items.OfType<DayDividerViewModel>().Any(), "day divider filter did not take effect");
            surface.Filter.ShowDayDividers = true;
            Pause(150);
            Assert(list.Items.OfType<DayDividerViewModel>().Any(), "day dividers did not return");

            var appended = new MessageItemViewModel(friend, "实时追加：这条消息只验证列表的增量可见性。", now.AddMinutes(6)) { MessageId = Guid.NewGuid() };
            group.AppendTimeline(appended, now.AddMinutes(6));
            Pause(300);
            Assert(list.Items.Contains(appended), "live message did not appear in the list projection");

            // The list control stays alive while bubbles are shown, so a mode switch must not reset its scroll position.
            var scroll = Descendants<ScrollViewer>(list).First();
            list.ScrollIntoView(first);
            list.UpdateLayout();
            Pause(150);
            var offset = scroll.VerticalOffset;
            view.SetListMode(false);
            Pause(200);
            Assert(history.Visibility == Visibility.Visible && surface.Visibility == Visibility.Collapsed,
                "switching back to bubbles did not restore the history host");
            view.SetListMode(true);
            Pause(300);
            Assert(Math.Abs(scroll.VerticalOffset - offset) < 1.5,
                $"list scroll position changed across a mode switch: {offset:0.0} -> {scroll.VerticalOffset:0.0}");

            scroll.ScrollToTop();
            Pause(250);
            Save(window, output, "list-mode-light.png");

            foreach (var palette in new[] { "Dark", "HighContrast" })
            {
                var dictionary = Palette(palette);
                Application.Current.Resources.MergedDictionaries.Add(dictionary);
                Drain();
                Save(window, output, $"list-mode-{palette.ToLowerInvariant()}.png");
                Application.Current.Resources.MergedDictionaries.Remove(dictionary);
                Drain();
            }

            window.Width = 440;
            Pause(350);
            Save(window, output, "list-mode-narrow.png");
            Console.WriteLine("PASS: chat list mode swaps real timeline rows, filters @me, expands through the existing message detail, restores bubbles, and keeps narrow/light/dark/high-contrast layout.");
        }
        finally
        {
            window.Close();
            Drain();
        }
    }

    private static void SaveElement(FrameworkElement element, string? folder, string name)
    {
        if (folder is null || element.ActualWidth <= 0 || element.ActualHeight <= 0) return;
        Directory.CreateDirectory(folder);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name));
        encoder.Save(file);
    }

    private static void Save(Window window, string? folder, string name)
    {
        if (folder is null) return;
        Directory.CreateDirectory(folder);
        var width = (int)Math.Ceiling(window.ActualWidth);
        var height = (int)Math.Ceiling(window.ActualHeight);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name));
        encoder.Save(file);
    }

    private static Window Show(FrameworkElement content, double width, double height)
    {
        var window = new Window
        {
            Content = content,
            Width = width,
            Height = height,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = "Synthetic chat list — no user data"
        };
        window.Show();
        Drain();
        return window;
    }

    private static ResourceDictionary Palette(string name) => new()
    {
        Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{name}.xaml")
    };

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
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
