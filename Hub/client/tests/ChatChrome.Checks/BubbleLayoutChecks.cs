using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;

internal static class BubbleLayoutChecks
{
    public static void Run(string? output)
    {
        var friend = new MemberViewModel("合成好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []);
        var group = new GroupViewModel("合成排版群", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [friend], new Channel());
        var now = DateTimeOffset.Now;
        group.Append(new MessageItemViewModel(friend,
            "第一组：同一位好友连续发言，保留 **Markdown 重点** 和 `inline code`。",
            now));
        group.Append(new MessageItemViewModel(friend,
            "第二组延续：同一好友紧接着说，不应重复头像、名字和身份色边框。" +
            string.Concat(Enumerable.Repeat("这是一段用于检查长文换行与层级的长内容，不截断、不折叠。", 4)),
            now.AddSeconds(20)));
        group.Append(new MessageItemViewModel(friend, "第三组延续：短句也应贴着上一行。", now.AddSeconds(30)));
        group.Append(new MessageItemViewModel(null, "我的第一条消息，实心气泡保留自己的个性。", now.AddSeconds(40)));
        group.Append(new MessageItemViewModel(null, "我的第二条连续消息，不重复“我”的头像。", now.AddSeconds(50))
        {
            CodeBlock = "var grouped = messages.GroupBy(m => m.Author);",
            CodeLanguage = "csharp"
        });
        group.Append(new MessageItemViewModel(friend, "换人后重新开始视觉组：头像和名字再次出现。", now.AddSeconds(60)));

        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(view, 760, 900);
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var list = history.ActiveList!;
            var scroll = Descendants<ScrollViewer>(list).First();
            var messages = list.Items.OfType<MessageItemViewModel>().ToArray();
            var activeBubbles = list.Items.OfType<FriendActivityBubbleViewModel>().ToArray();
            Assert(messages.Length == 6 && activeBubbles.Length == 0
                && messages[0].IsGroupStart && !messages[1].IsGroupStart && !messages[2].IsGroupStart
                && messages[3].IsGroupStart && !messages[4].IsGroupStart
                && messages[5].IsGroupStart && messages[5].Author == friend,
                "ordinary publications lost a speaker boundary or were replaced by activity");

            scroll.ScrollToTop();
            Pause(300);
            Save(window, output, "bubble-groups-light.png");
            foreach (var palette in new[] { "Dark", "HighContrast" })
            {
                var dictionary = Palette(palette);
                Application.Current.Resources.MergedDictionaries.Add(dictionary);
                Drain();
                Save(window, output, $"bubble-groups-{palette.ToLowerInvariant()}.png");
                Application.Current.Resources.MergedDictionaries.Remove(dictionary);
                Drain();
            }
            var firstFriendRow = RowFor(list, messages[0]);
            var secondFriendRow = RowFor(list, messages[1]);
            Assert(IsVisible(firstFriendRow, "Header") && !IsVisible(secondFriendRow, "Header"),
                "a consecutive friend group repeated its header/avatar");
            Assert(firstFriendRow.Margin.Top > secondFriendRow.Margin.Top && secondFriendRow.Margin.Top <= 4,
                "the group gap did not distinguish a new speaker from a continuation");
            var firstBubble = Descendants<Border>(firstFriendRow).Single(border => border.Name == "Bubble");
            var secondBubble = Descendants<Border>(secondFriendRow).Single(border => border.Name == "Bubble");
            Assert(firstBubble.BorderThickness.Left > 0 && secondBubble.BorderThickness.Left > 0
                && ((SolidColorBrush)firstBubble.BorderBrush).Color.A > 0
                && ((SolidColorBrush)secondBubble.BorderBrush).Color.A == 0,
                "continuation kept the heavy opaque bubble border");
            var longBody = Descendants<SelectableMessage>(secondFriendRow).Single(body => body.Name == "BodyText");
            Assert(longBody.ActualHeight > 40 && longBody.ActualWidth <= view.ActualWidth - 40,
                "long grouped body was truncated or escaped the reading column");
            var bodyText = new TextRange(longBody.Document.ContentStart, longBody.Document.ContentEnd).Text;
            Assert(bodyText.Length > 80, "long grouped body lost its content");

            scroll.ScrollToEnd();
            Pause(250);
            Save(window, output, "bubble-groups-mine-light.png");
            var firstMineRow = RowFor(list, messages[3]);
            var secondMineRow = RowFor(list, messages[4]);
            Assert(!IsVisible(firstMineRow, "Header") && !IsVisible(secondMineRow, "Header")
                && !IsVisible(firstMineRow, "Avatar") && !IsVisible(secondMineRow, "Avatar"),
                "Phase 1 own-message bubbles should omit avatar and speaker header");

            window.Width = 420;
            Pause(250);
            scroll.ScrollToTop();
            Pause(200);
            Save(window, output, "bubble-groups-narrow.png");
            scroll.ScrollToEnd();
            Pause(200);
            Save(window, output, "bubble-groups-mine-narrow.png");
            Console.WriteLine($"PASS: grouped bubble layout at 760/420, light/dark/high-contrast; class={firstBubble.CornerRadius}, continuation={secondBubble.CornerRadius}, body={longBody.ActualWidth:0}x{longBody.ActualHeight:0}");
        }
        finally { window.Close(); Drain(); }
        CheckReferenceWidths(output);
        CheckFriendRowReuse();
    }

    private static void CheckReferenceWidths(string? output)
    {
        var friend = new MemberViewModel("小林", "developer", Colors.Teal, Colors.SteelBlue, Presence.Idle, "", []);
        var group = new GroupViewModel("气泡引用", "", [Colors.Teal], [friend], new Channel()) { FlatMessageTimeline = true };
        var now = DateTimeOffset.Now;
        var longText = string.Concat(Enumerable.Repeat("请核对更新后的会话布局和引用预览。", 8));
        var root = new MessageItemViewModel(friend, longText, now) { MessageId = Guid.NewGuid() };
        var mine = new MessageItemViewModel(null, "> 小林：\n> 短引用\n\n提交", now.AddMinutes(1))
        {
            MessageId = Guid.NewGuid(), ParentMessageId = root.MessageId, ChatRoot = root,
            ReplyToMessageId = Guid.NewGuid(), ReplyToText = "回复 小林：" + longText,
            ContextBranchText = longText,
            ExtensionReferences = [new("skill", Guid.NewGuid(), 1, "v1", "sample", longText)]
        };
        var brief = new MessageItemViewModel(friend, "收到", now.AddMinutes(2)) { ReplyToText = "回复：提交" };
        group.Append(mine);
        group.Append(brief);
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(chat, 1200, 800);
        try
        {
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var list = history.ActiveList!;
            foreach (var width in new[] { 1200, 420 })
            {
                window.Width = width;
                Drain();
                var row = RowFor(list, mine);
                var host = Descendants<ContentControl>(row).Single(c => c.Name == "MessageReferences");
                Assert(width == 1200 ? host.ActualWidth > 700 : host.ActualWidth is > 0 and < 420,
                    $"unexpected reference column at {width}: {host.ActualWidth}");
                foreach (var name in new[] { "ChatRootLink", "Quote", "SentQuote", "BranchRefs", "ExtensionRefs" })
                {
                    var bar = Descendants<FrameworkElement>(host).Single(e => e.Name == name && e.IsVisible);
                    Assert(Math.Abs(bar.TranslatePoint(new Point(), host).X) <= 1
                        && Math.Abs(bar.ActualWidth - host.ActualWidth) <= 1,
                        $"{name} does not fill the bubble at {width}: {bar.ActualWidth} vs {host.ActualWidth}");
                    if (bar is Button { Content: DockPanel panel })
                        Assert(panel.ActualWidth >= bar.ActualWidth - 21, $"{name} still caps the preview inside the button");
                }
                var small = Descendants<Border>(RowFor(list, brief)).Single(b => b.Name == "Bubble");
                Assert(small.ActualWidth < 240, "short reply expanded to the full chat column");
                Save(window, output, $"bubble-references-{width}.png");
            }
            Console.WriteLine("PASS: root, reply, quote, branch and extension previews align at 1200/420; short replies stay compact");
        }
        finally { window.Close(); Drain(); }
    }

    private static void CheckFriendRowReuse()
    {
        MemberViewModel Friend(string name) => new(name, "developer", Colors.CadetBlue, Colors.SteelBlue,
            Presence.Idle, "", []) { AgentId = Guid.NewGuid() };
        var a = Friend("合成甲");
        var b = Friend("合成乙");
        var group = new GroupViewModel("合成回收检查", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [a, b], new Channel());
        var now = DateTimeOffset.Now;
        for (var i = 0; i < 60; i++)
            group.Append(new MessageItemViewModel(null, $"合成正文 {i}", now.AddSeconds(i)) { MessageId = Guid.NewGuid() });
        group.Append(new MessageItemViewModel(a, "第一条", now.AddSeconds(60)) { MessageId = Guid.NewGuid() });
        group.Append(new MessageItemViewModel(b, "第二条", now.AddSeconds(61)) { MessageId = Guid.NewGuid() });

        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(view, 760, 800);
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var list = history.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();
            var rows = list.Items.OfType<MessageItemViewModel>().TakeLast(2).ToArray();
            var generator = list.ItemContainerGenerator;
            Assert(rows.Length == 2 && rows[0].Author == a && rows[1].Author == b && rows.All(r => r.IsGroupStart),
                "the two final authors lost their separate rows");
            viewer.ScrollToTop();
            list.UpdateLayout();
            Drain();
            Assert(viewer.VerticalOffset < 1 && generator.ContainerFromItem(rows[0]) is null,
                "scrolling to the top should virtualize the first friend's row");
            Phase1MainWindowFixture.PumpTask(ChatScroll.ScrollToItemAsync(list, rows[1], CancellationToken.None, () => true));
            var newest = (FrameworkElement)generator.ContainerFromItem(rows[1]);
            var y = newest.TranslatePoint(default, viewer).Y;
            Assert(y >= 0 && y < viewer.ViewportHeight && Descendants<SelectableMessage>(newest)
                .Any(body => body.Name == "BodyText" && body.IsVisible && body.DataContext == rows[1]),
                "reveal missed the latest public message");
            list.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(list)!, Environment.TickCount, Key.Home)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent
            });
            viewer.ScrollToTop();
            list.UpdateLayout();
            Drain();
            group.Append(new MessageItemViewModel(a, "顶部阅读时的新消息", now.AddSeconds(62)) { MessageId = Guid.NewGuid() });
            list.UpdateLayout();
            Drain();
            Assert(viewer.VerticalOffset < 1 && ChatScroll.GetUnseenCount(list) > 0,
                $"offscreen activity stole the reader anchor or cleared unread messages ({viewer.VerticalOffset}, {ChatScroll.GetUnseenCount(list)})");
            group.ResetTimeline();
            ChatSwitchCoverChecks.WaitReady(history);
            Assert(generator.ContainerFromItem(rows[1]) is null && !list.Items.Contains(rows[1]),
                "reset kept a stale message attached");
            Console.WriteLine("PASS: friend rows, virtualization, reveal, unread and reset");
        }
        finally { window.Close(); Drain(); }
    }

    private static Grid RowFor(ListBox list, MessageItemViewModel message)
    {
        list.ScrollIntoView(message);
        list.UpdateLayout();
        Drain();
        var container = list.ItemContainerGenerator.ContainerFromItem(message) as DependencyObject
            ?? throw new InvalidOperationException("message row was not realized");
        return Descendants<Grid>(container).First(row => row.Name == "Row");
    }

    public static int RunBenchmark()
    {
        var friend = new MemberViewModel("合成好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []);
        var group = new GroupViewModel("合成排版基准", "固定测试群", [Colors.CadetBlue, Colors.SteelBlue], [friend], new Channel());
        var now = DateTimeOffset.Now;
        for (var index = 0; index < 240; index++)
        {
            var mine = index / 4 % 2 == 1;
            var body = index % 9 == 0
                ? "第 " + (index + 1) + " 条：" + string.Concat(Enumerable.Repeat("用于分组排版基准的长句，不截断。", 5))
                : "第 " + (index + 1) + " 条：连续分组气泡排版基准。";
            group.Append(new MessageItemViewModel(mine ? null : friend, body, now.AddSeconds(index)) { MessageId = Guid.NewGuid() });
        }

        var view = new ChatView { DataContext = new ChatFixture(group) };
        var prepare = Stopwatch.StartNew();
        var window = Show(view, 760, 800);
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            prepare.Stop();
            var list = history.ActiveList!;
            var scroll = Descendants<ScrollViewer>(list).First();
            var total = list.Items.OfType<MessageItemViewModel>().Count()
                + list.Items.OfType<FriendActivityBubbleViewModel>().Count();
            // Warm the virtualization/scroll path before sampling; the first pass is JIT/layout, not the benchmark.
            scroll.ScrollToTop();
            list.UpdateLayout();
            Drain();
            scroll.ScrollToEnd();
            list.UpdateLayout();
            Drain();
            var samples = new List<double>();
            for (var index = 0; index < 20; index++)
            {
                var step = Stopwatch.StartNew();
                scroll.ScrollToTop();
                list.UpdateLayout();
                Drain();
                var top = scroll.VerticalOffset;
                scroll.ScrollToEnd();
                list.UpdateLayout();
                Drain();
                samples.Add(step.Elapsed.TotalMilliseconds);
                Assert(top < 1 && scroll.ScrollableHeight > 0 && scroll.ScrollableHeight - scroll.VerticalOffset < 1,
                    "bubble benchmark did not complete a full top/end round trip");
            }
            samples.Sort();
            var p95 = samples[(int)Math.Ceiling(samples.Count * 0.95) - 1];
            var realized = Descendants<Grid>(list).Count(row => row.Name == "Row");
            var max = samples[^1];
            Console.WriteLine($"BUBBLE BENCH: messages={total}, ready_ms={prepare.Elapsed.TotalMilliseconds:0.0}, scroll_p95_ms={p95:0.0}, scroll_max_ms={max:0.0}, realized_rows={realized} (synthetic dispatcher layout; not a frame-rate claim)");
            Assert(total == 240 && realized < 80 && p95 <= 250 && max <= 500,
                $"grouped bubble benchmark exceeded sanity bounds: total={total}, realized={realized}, p95={p95:0.0}, max={max:0.0}");
            return 0;
        }
        finally { window.Close(); Drain(); }
    }

    private static bool IsVisible(DependencyObject row, string name)
    {
        var element = Descendants<FrameworkElement>(row).FirstOrDefault(item => item.Name == name);
        return element?.IsVisible == true;
    }

    private static ResourceDictionary Palette(string name) => new()
    {
        Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{name}.xaml")
    };

    private static Window Show(FrameworkElement content, double width, double height)
    {
        var window = new Window
        {
            Content = content, Width = width, Height = height, ShowActivated = false, ShowInTaskbar = false,
            Title = "Synthetic bubble layout — no user data"
        };
        window.Show();
        Drain();
        return window;
    }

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

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
