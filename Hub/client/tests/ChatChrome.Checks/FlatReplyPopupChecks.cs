using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;

internal static class FlatReplyPopupChecks
{
    private sealed class Channel : IMessageChannel
    {
        public MessageItemViewModel? Sent { get; private set; }
        public Task<SendOutcome> SendAsync(MessageItemViewModel message)
        {
            Sent = message;
            return Task.FromResult(new SendOutcome(SendState.Received, Guid.NewGuid()));
        }
    }

    public static void Run(string? output)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var channel = new Channel();
        var friend = new MemberViewModel("小林", "developer", Colors.Teal, Colors.SteelBlue, Presence.Idle, "", [])
            { AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid() };
        var group = new GroupViewModel("设计讨论", "", [Colors.Teal], [friend], channel) { FlatMessageTimeline = true };
        var now = DateTimeOffset.Now.AddMinutes(-8);
        MessageItemViewModel Message(string body, int minute, MessageItemViewModel? root = null, MessageItemViewModel? target = null) =>
            new(friend, body, now.AddMinutes(minute))
            {
                MessageId = Guid.NewGuid(), ParentMessageId = root?.MessageId, ChatRoot = root,
                ReplyToMessageId = target?.MessageId ?? root?.MessageId, SupportsReply = root is null,
                ReplyToText = (target ?? root) is { } quoted ? $"回复 小林：{quoted.Body}" : null
            };
        var root = Message("周五的设计评审几点开始？", 0);
        root.ReplyCount = 2;
        var reply = Message("下午两点，我把会议室订好了。", 2, root);
        var middle = Message("另外，首页配色已经更新。", 3);
        var nested = Message("好的，我会带上最新的交互稿。", 4, root, reply);
        for (var i = -15; i < 0; i++) group.Append(Message("前面的讨论", i));
        foreach (var item in new[] { root, reply, middle, nested }) group.Append(item);
        var topic = new ThreadViewModel(root, group.Name, channel, _ => []) { IsLoading = false };
        topic.Append(reply);
        topic.Append(nested);
        var opens = 0;
        group.ThreadOpener = message =>
        {
            Check(message.MessageId == root.MessageId, "preview requested the wrong thread");
            opens++;
            group.Thread = topic;
            return Task.CompletedTask;
        };
        var host = new ChatFixture(group);
        var chat = new ChatView { DataContext = host };
        var window = new Window { Content = chat, Width = 890, Height = 800, ShowInTaskbar = false };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        var layout = Directory.CreateTempSubdirectory("ReplyPanel-");
        var previousLayout = ShellLayoutStore.Shared;
        var store = ShellLayoutStore.Shared = new ShellLayoutStore(layout.FullName);
        try
        {
            window.Show();
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var list = history.ActiveList!;
            var viewer = Program.Descendants<ScrollViewer>(list).First();
            Button Link(MessageItemViewModel item, string name) => Program.Descendants<Button>(list)
                .First(button => button.Name == name && button.IsVisible && ReferenceEquals(button.DataContext, item));
            void AssertTimeline()
            {
                Check(group.ChatItems.OfType<MessageItemViewModel>().TakeLast(4).SequenceEqual(new[] { root, reply, middle, nested }),
                    "opening a topic reordered or duplicated items");
                Check(reply.ShowsChatRoot && !reply.ShowsReplyToText && nested.ShowsChatRoot && nested.ShowsReplyToText,
                    "missing or duplicate quote summary");
            }

            AssertTimeline();
            var offset = viewer.VerticalOffset;
            Check(offset > 0, "test requires scrollable history");
            group.Draft = "会前准备";
            Click(Link(nested, "ChatRootLink"));
            var panel = WaitPopup();
            var items = Program.Descendants<ListBox>(panel).Single(c => c.Name == "ReplyThreadPopupList");
            Check(items.Items.OfType<MessageItemViewModel>().Select(m => m.MessageId)
                .SequenceEqual(new[] { root.MessageId, reply.MessageId, nested.MessageId }), "preview mixed topics or omitted messages");
            Check(opens == 1 && Math.Abs(viewer.VerticalOffset - offset) < 1 && group.Draft == "会前准备", "preview disturbed reading or draft");
            AssertTimeline();
            Save(panel, output, "replies-light.png");
            var edges = Program.Descendants<PopupResizeEdges>(panel).Single();
            var corner = panel.PointToScreen(new Point(panel.ActualWidth, panel.ActualHeight));
            var original = panel.RenderSize;
            var dpi = VisualTreeHelper.GetDpi(panel);
            edges.BeginResize("BottomRight", corner);
            edges.ResizeTo(corner - new Vector(54 * dpi.DpiScaleX, 70 * dpi.DpiScaleY));
            Drain();
            Check(store.ReplyThreadPopupSize is null, "resize wrote to settings before release");
            edges.CompleteResize();
            Drain();
            var resized = panel.RenderSize;
            Check(Math.Abs(original.Width - resized.Width - 54) < 2 && Math.Abs(original.Height - resized.Height - 70) < 2,
                $"both dimensions must follow the corner drag: {original} -> {resized}");
            Until(() => store.Load().ReplyThreadPopupWidth is > 0);
            ShellLayoutStore.Shared = new ShellLayoutStore(layout.FullName);
            Click(Program.Descendants<Button>(panel).Single(b => b.Name == "ReplyThreadPopupClose"));
            Until(() => PopupView() is null);
            Check(group.FindInlineThread(root.MessageId!.Value) is null && Math.Abs(viewer.VerticalOffset - offset) < 1,
                "closing preview moved timeline or retained an open topic");
            Click(Link(root, "ReplyThreadEntry"));
            panel = WaitPopup();
            void CheckSize() => Check(Math.Abs(panel.ActualWidth - resized.Width) < 2
                && Math.Abs(panel.ActualHeight - resized.Height) < 2, "preview did not restore the last user size");
            CheckSize();
            Check(!Program.Descendants<Button>(panel).Any(b => b.IsVisible && b.Name == "ReplyThreadPopupReply")
                && !Program.Descendants<TextBox>(panel).Any(box => box.IsVisible && !box.IsReadOnly)
                && !Program.Descendants<FrameworkElement>(panel).Any(e => e.ContextMenu?.Items.OfType<MenuItem>()
                    .Any(mi => mi.Command == group.ReplyCommand) == true), "the read-only preview exposes a message action");
            Click(Program.Descendants<Button>(panel).Single(b => b.Name == "ReplyThreadPopupClose"));
            Until(() => PopupView() is null);
            Check(group.ReplyTarget is null && channel.Sent is null, "opening the preview changed reply state");
            group.ReplyCommand.Execute(reply);
            Check(group.ReplyTarget?.MessageId == reply.MessageId, "main timeline lost the direct reply target");
            Check(group.Draft == "会前准备", "reply action overwrote unsent text");
            group.SendCommand.Execute(null);
            Until(() => channel.Sent?.MessageId is not null);
            Check(channel.Sent!.ParentMessageId == root.MessageId && channel.Sent.ReplyToMessageId == reply.MessageId
                && group.ChatItems.OfType<MessageItemViewModel>().Count(m => m.MessageId == channel.Sent.MessageId) == 1,
                "main timeline reply lost its recipient or duplicated");

            window.Width = 440;
            window.UpdateLayout();
            list.ScrollIntoView(nested);
            Drain();
            Click(Link(nested, "ChatRootLink"));
            panel = WaitPopup();
            Check(panel.ActualWidth <= window.ActualWidth && panel.ActualHeight <= window.ActualHeight,
                "narrow preview escaped the host bounds");
            panel.Resources.MergedDictionaries.Add(new ResourceDictionary
                { Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Palette.Dark.xaml") });
            Drain();
            Save(panel, output, "replies-narrow-dark.png");
            var source = PresentationSource.FromVisual(panel)!;
            panel.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Escape)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Until(() => PopupView() is null);
            window.Width = 890;
            window.UpdateLayout();
            list.ScrollIntoView(nested);
            Drain();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            group.ThreadOpener = _ => gate.Task;
            Click(Link(nested, "ChatRootLink"));
            panel = WaitPopup();
            CheckSize();
            Click(Program.Descendants<Button>(panel).Single(b => b.Name == "ReplyThreadPopupClose"));
            gate.SetResult();
            Drain();
            Until(() => PopupView() is null);
            group.ThreadOpener = _ => Task.CompletedTask;
            Click(Link(nested, "ChatRootLink"));
            WaitPopup();
            host.SelectedGroup = new GroupViewModel("新会话", "", [Colors.Teal], [friend], channel);
            Until(() => PopupView() is null);
            Console.WriteLine("PASS: chronological replies, read-only previews, scroll position, targeted reply, narrow layout, Esc and switch");
        }
        finally
        {
            window.Close();
            ShellLayoutStore.Shared = previousLayout;
            try { layout.Delete(recursive: true); } catch (IOException) { }
        }
        CheckVirtualization(friend);
    }

    private static void CheckVirtualization(MemberViewModel friend)
    {
        var channel = new Channel();
        var group = new GroupViewModel("历史压力检查", "", [Colors.Teal], [friend], channel) { FlatMessageTimeline = true };
        var now = DateTimeOffset.Now.AddMinutes(-20);
        var root = new MessageItemViewModel(friend, "项目进度", now) { MessageId = Guid.NewGuid() };
        var topic = new ThreadViewModel(root, group.Name, channel, _ => []) { IsLoading = false };
        group.ThreadOpener = _ => { group.Thread = topic; return Task.CompletedTask; };
        group.Append(root);
        void AddBatch(int count)
        {
            using var batch = group.DeferChatStreamRefresh();
            for (int i = 0; i < count; i++)
            {
                var index = group.Items.Count;
                var row = new MessageItemViewModel(friend, $"合成回复 {index}", now.AddSeconds(index))
                {
                    MessageId = Guid.NewGuid(), ParentMessageId = root.MessageId, ChatRoot = root,
                    ReplyToMessageId = root.MessageId, SupportsReply = false
                };
                group.Append(row);
                topic.Append(row);
            }
            root.ReplyCount = topic.Replies.Count;
        }
        AddBatch(200);
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 780, Height = 720, ShowInTaskbar = false };
        window.Show();
        try
        {
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var main = history.ActiveList!;
            var last = topic.Replies.Last();
            Check(HarnessHub.Client.Behaviors.ChatScroll.IsMessageItem!(last), "new replies did not count as unseen messages");
            main.ScrollIntoView(last);
            Drain();
            var link = Program.Descendants<Button>(main).First(b => b.Name == "ChatRootLink" && b.IsVisible && ReferenceEquals(b.DataContext, last));
            Click(link);
            var panel = WaitPopup();
            var preview = Program.Descendants<ListBox>(panel).Single(b => b.Name == "ReplyThreadPopupList");
            var before = Program.Descendants<ScrollViewer>(main).First().VerticalOffset;
            preview.ScrollIntoView(topic.Replies[100]);
            Drain();
            Check(Math.Abs(Program.Descendants<ScrollViewer>(main).First().VerticalOffset - before) < 1, "popup scroll moved history");
            CheckRows(preview, 201);
            Click(Program.Descendants<Button>(panel).Single(b => b.Name == "ReplyThreadPopupClose"));
            Until(() => PopupView() is null);
            AddBatch(32);
            AddBatch(32);
            Drain();
            main.ScrollIntoView(topic.Replies.Last());
            Drain();
            CheckRows(main, 265);
            Check(main.ItemContainerGenerator.ContainerFromItem(topic.Replies.Last()) is ListBoxItem { IsVisible: true },
                "latest reply was dropped during burst");
        }
        finally { window.Close(); }

        static void CheckRows(ListBox list, int count)
        {
            int realized = Enumerable.Range(0, list.Items.Count).Count(i => list.ItemContainerGenerator.ContainerFromIndex(i) != null);
            Check(list.Items.OfType<MessageItemViewModel>().Select(m => m.MessageId).Distinct().Count() == count
                && list.Items.OfType<MessageItemViewModel>().Count() == count, "history lost or duplicated a message");
            Check(VirtualizingPanel.GetIsVirtualizing(list) && VirtualizingPanel.GetVirtualizationMode(list) == VirtualizationMode.Recycling
                && VirtualizingPanel.GetScrollUnit(list) == ScrollUnit.Pixel && realized is > 0 and <= 40,
                $"{list.Name} materialized {realized} rows for {count} messages");
            Console.WriteLine($"PASS: {list.Name} realized {realized}/{count} rows");
        }
    }

    private static FrameworkElement? PopupView() =>
        PresentationSource.CurrentSources.OfType<HwndSource>().Where(s => !s.IsDisposed && s.RootVisual is not null)
            .SelectMany(s => Program.Descendants<FrameworkElement>(s.RootVisual))
            .FirstOrDefault(e => e.Name == "ReplyThreadPopup" && e.IsVisible);

    private static FrameworkElement WaitPopup()
    {
        Until(() => PopupView() is { ActualWidth: > 0 });
        Drain();
        return PopupView()!;
    }

    private static void Click(Button button)
    {
        Check(button.IsEnabled && button.IsVisible, "button disabled or hidden: " + button.Name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
        Drain();
    }

    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    private static void Until(Func<bool> ready)
    {
        var sw = Stopwatch.StartNew();
        while (!ready())
        {
            if (sw.ElapsedMilliseconds > 4500) throw new TimeoutException("reply popup state did not settle");
            Drain();
            Thread.Sleep(5);
        }
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Save(FrameworkElement element, string? folder, string name)
    {
        if (folder is null) return;
        element.UpdateLayout();
        var margin = element.Margin;
        var image = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth + margin.Left + margin.Right),
            (int)Math.Ceiling(element.ActualHeight + margin.Top + margin.Bottom),
            96, 96, PixelFormats.Pbgra32);
        image.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(Path.Combine(folder, name));
        encoder.Save(stream);
    }
}
