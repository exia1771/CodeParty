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
            CheckBodyWeight(panel);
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
            CheckBodyWeight(panel);
            Check(!Program.Descendants<Button>(panel).Any(b => b.IsVisible && b.Name == "ReplyThreadPopupReply")
                && !Program.Descendants<TextBox>(panel).Any(box => box.IsVisible && !box.IsReadOnly)
                && !Program.Descendants<FrameworkElement>(panel).Any(e => e.ContextMenu?.Items.OfType<MenuItem>()
                    .Any(mi => mi.Command == group.ReplyCommand) == true), "the read-only preview exposes a message action");
            var pages = 0;
            var earlier = Message("会前我会把材料发到群里。", 3, root);
            var older = new HistoryEdgeViewModel(() =>
            {
                pages++;
                topic.Prepend(pages == 1 ? [earlier] : [reply]);
                ((HistoryEdgeViewModel)topic.Replies[0]).HasMore = pages == 1;
                return Task.CompletedTask;
            }) { HasMore = true };
            topic.Reset(older, [nested]);
            Drain();
            var popupList = Program.Descendants<ListBox>(panel).Single(list => list.Name == "ReplyThreadPopupList");
            popupList.SelectedItem = nested;
            Drain();
            var nestedRow = (ListBoxItem)popupList.ItemContainerGenerator.ContainerFromItem(nested);
            Check(nestedRow.Template.FindName("RowFocus", nestedRow) is Border { Background: null },
                "selecting a reply painted the full row");
            var quote = Program.Descendants<Button>(nestedRow).Single(b => b.Name == "ReplyQuote");
            nested.CanJumpToReplyQuote = false;
            Drain();
            Check(!quote.IsEnabled && Program.Descendants<TextBlock>(quote).Any(text =>
                    text.Text == HarnessHub.Client.Localization.Loc.T("Chat.Thread.QuoteUnavailable")),
                "an unavailable quote still offered navigation or concealed the reason");
            nested.CanJumpToReplyQuote = true;
            Check(quote.IsEnabled && Program.Descendants<SelectableMessage>(nestedRow).Single().IsReadOnly,
                "the quote or selectable message body was unavailable");
            Click(quote);
            Check(pages == 2 && popupList.ItemContainerGenerator.ContainerFromItem(reply) is ListBoxItem { IsVisible: true } destination
                && destination.Template.FindName("RowFocus", destination) is Border { IsKeyboardFocused: true }
                && ReferenceEquals(popupList.SelectedItem, nested)
                && ReferenceEquals(PopupView(), panel) && Math.Abs(viewer.VerticalOffset - offset) < 1,
                "quote did not reach its exact target inside the open popup");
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
            var request = CancellationToken.None;
            group.ThreadPreviewOpener = (_, token) =>
            {
                request = token;
                return gate.Task;
            };
            Click(Link(nested, "ChatRootLink"));
            panel = WaitPopup();
            CheckSize();
            Click(Program.Descendants<Button>(panel).Single(b => b.Name == "ReplyThreadPopupClose"));
            Check(request.IsCancellationRequested, "closing the popup did not cancel the outstanding thread read");
            gate.SetResult();
            Drain();
            Until(() => PopupView() is null);
            group.ThreadPreviewOpener = null;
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
        CheckAttachments(friend, output);
    }

    private static void CheckAttachments(MemberViewModel friend, string? output)
    {
        var folder = Directory.CreateTempSubdirectory("ReplyAttachments-");
        var cache = new AttachmentFiles(folder.FullName);
        var images = new[] { Colors.CadetBlue, Colors.IndianRed, Colors.SlateBlue, Colors.SeaGreen,
            Colors.SteelBlue, Colors.DarkGoldenrod, Colors.Teal }
            .Select((color, index) => SampleImage(folder.FullName, cache, color, index)).ToArray();
        var file = new MessageAttachmentViewModel("file", "评审说明.md", "text/markdown", 2180, null, null, null, null);
        var html = new MessageAttachmentViewModel("file", "设计稿.html", "text/html", 4320, null, null, null, null);
        var channel = new Channel();
        var group = new GroupViewModel("附件布局", "", [Colors.Teal], [friend], channel) { FlatMessageTimeline = true };
        var root = new MessageItemViewModel(friend, "评审用的界面和说明发到这里。", DateTimeOffset.Now.AddMinutes(-4))
            { MessageId = Guid.NewGuid(), ReplyCount = 1 };
        var reply = new MessageItemViewModel(friend, "这几张是配色方案，文件里有评审说明。", DateTimeOffset.Now)
        {
            MessageId = Guid.NewGuid(), ParentMessageId = root.MessageId, ReplyToMessageId = root.MessageId,
            ChatRoot = root, Attachments = [.. images.Take(4), file]
        };
        group.Append(root);
        group.Append(reply);
        var thread = new ThreadViewModel(root, group.Name, channel, _ => []) { IsLoading = false };
        thread.Append(reply);
        group.ThreadOpener = _ => { group.Thread = thread; return Task.CompletedTask; };
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        chat.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        var window = new Window { Content = chat, Width = 890, Height = 710, ShowInTaskbar = false };
        try
        {
            window.Show();
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            Until(() => images.Take(4).All(item => item.HasThumbnail));
            var mainGallery = FindGallery(chat);
            var mainTiles = Part<ItemsControl>(mainGallery, "ImageTiles");
            Check(mainTiles.Items.Count == 4 && Part<ItemsControl>(mainGallery, "FileRows").Items.Count == 1
                && Program.Descendants<Button>(mainTiles).Count(button => button.Content is MessageAttachmentViewModel) == 4,
                "main chat lost its attachment grid or open actions");
            Save(chat, output, "attachments-main.png");

            var panel = OpenPreview();
            var preview = FindGallery(panel);
            var previewTiles = Part<ItemsControl>(preview, "ImageTiles");
            var thumbnails = Thumbnails(previewTiles);
            Check(thumbnails.Length == 4 && thumbnails.All(image => image.Source is not null)
                && thumbnails.All(image => image.ActualHeight is >= 80 and <= 84)
                && Part<ItemsControl>(preview, "FileRows").Items.Count == 1
                && !Program.Descendants<Button>(preview).Any(button => button.Command is not null),
                "reply preview changed thumbnail size, repeated image file names or exposed a file action");
            Save(panel, output, "attachments-reply.png");
            Click(Program.Descendants<Button>(panel).Single(button => button.Name == "ReplyThreadPopupClose"));
            Until(() => PopupView() is null);

            window.Width = 440;
            window.UpdateLayout();
            Drain();
            panel = OpenPreview();
            panel.Resources.MergedDictionaries.Add(new ResourceDictionary
                { Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Palette.Dark.xaml") });
            Drain();
            preview = FindGallery(panel);
            previewTiles = Part<ItemsControl>(preview, "ImageTiles");
            thumbnails = Thumbnails(previewTiles);
            Check(thumbnails.Length == 4 && thumbnails.Select(image => image.TranslatePoint(new Point(), previewTiles).Y)
                .Distinct().Count() > 1
                && thumbnails.All(image => image.TranslatePoint(new Point(image.ActualWidth, 0), previewTiles).X
                    <= previewTiles.ActualWidth + 1), "narrow reply preview clipped the thumbnail grid");
            Save(panel, output, "attachments-reply-narrow-dark.png");

            preview.Attachments = [.. images, file, html];
            Drain();
            Check(previewTiles.Items.Count == AttachmentGallery.BatchSize && Part<ItemsControl>(preview, "FileRows").Items.Count == 2
                && Part<ItemsControl>(preview, "WebCards").Items.Count == 0, "read-only paging or web file metadata was lost");
            Click(Part<Button>(preview, "NextButton"));
            Check(previewTiles.Items.Count == 2, "the preview's image pager did not reveal the remaining images");
            Console.WriteLine("PASS: main and reply attachment tiles, narrow wrapping, image paging, file rows and read-only web metadata");
        }
        finally
        {
            window.Close();
            try { folder.Delete(recursive: true); } catch (IOException) { }
        }

        FrameworkElement OpenPreview()
        {
            Click(Program.Descendants<Button>(chat).Single(b => b.Name == "ChatRootLink" && b.IsVisible));
            return WaitPopup();
        }

        static AttachmentGallery FindGallery(DependencyObject owner) =>
            Program.Descendants<AttachmentGallery>(owner).Single(gallery => gallery.IsVisible);
        static T Part<T>(FrameworkElement owner, string name) where T : FrameworkElement => (T)owner.FindName(name);
        static Image[] Thumbnails(ItemsControl tiles) => Program.Descendants<Image>(tiles).Where(image => image.IsVisible).ToArray();
    }

    private static MessageAttachmentViewModel SampleImage(string folder, AttachmentFiles cache, Color color, int index)
    {
        const int size = 128;
        var name = $"配色方案-{index + 1}.png";
        var path = Path.Combine(folder, name);
        var art = new DrawingVisual();
        using (var drawing = art.RenderOpen())
        {
            var accent = new SolidColorBrush(color);
            drawing.DrawRectangle(accent, null, new Rect(0, 0, size, size));
            drawing.DrawRoundedRectangle(Brushes.WhiteSmoke, null, new Rect(14, 14, 100, 100), 8, 8);
            drawing.DrawRoundedRectangle(accent, null, new Rect(23, 24, 82, 37), 5, 5);
            drawing.DrawRoundedRectangle(Brushes.LightGray, null, new Rect(23, 70, 30, 34), 5, 5);
            drawing.DrawRoundedRectangle(Brushes.Gainsboro, null, new Rect(60, 70, 45, 34), 5, 5);
        }
        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(art);
        using (var stream = File.Create(path))
            new PngBitmapEncoder { Frames = { BitmapFrame.Create(bitmap) } }.Save(stream);
        return new MessageAttachmentViewModel("image", name, "image/png", new FileInfo(path).Length, size, size, path, cache);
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
            AddBatch(32);
            main.ScrollIntoView(topic.Replies.Last());
            Drain();
            Check(ReferenceEquals(PopupView(), panel) && (!link.IsLoaded || !link.IsVisible || !ReferenceEquals(link.DataContext, last)),
                "the popup closed or its anchor was not recycled during the burst");
            Click(Program.Descendants<Button>(panel).Single(b => b.Name == "ReplyThreadPopupClose"));
            Until(() => PopupView() is null);
            var next = topic.Replies.Last();
            var nextLink = Program.Descendants<Button>(main).First(b => b.Name == "ChatRootLink" && b.IsVisible && ReferenceEquals(b.DataContext, next));
            nextLink.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, nextLink));
            AddBatch(32);
            main.ScrollIntoView(root);
            Drain();
            panel = WaitPopup();
            Check(!nextLink.IsLoaded || !nextLink.IsVisible || !ReferenceEquals(nextLink.DataContext, next),
                "the pending open check did not recycle its entry");
            Click(Program.Descendants<Button>(panel).Single(b => b.Name == "ReplyThreadPopupClose"));
            Until(() => PopupView() is null);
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

    private static void CheckBodyWeight(FrameworkElement panel)
    {
        var bodies = Program.Descendants<SelectableMessage>(panel).Where(body => body.Name == "BodyText").ToList();
        Check(bodies.Count > 0 && bodies.All(body => body.FontWeight == FontWeights.Normal
            && body.Document.FontWeight == FontWeights.Normal), "body inherited the opener's bold font");
    }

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
