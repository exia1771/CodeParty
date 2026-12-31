using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Preview;

internal static class FlatReplyPopupChecks
{
    private const int GwlExStyle = -20;
    private const int WsExTopmost = 0x00000008;

    private sealed class Channel : IMessageChannel
    {
        public MessageItemViewModel? Sent { get; private set; }
        public Task<SendOutcome> SendAsync(MessageItemViewModel message)
        {
            Sent = message;
            return Task.FromResult(new SendOutcome(SendState.Received, Guid.NewGuid()));
        }
    }

    private sealed class SyntheticCardSnapshotRenderer : IWebCardSnapshotRenderer
    {
        public async Task<WebCardSnapshotResult> RenderAsync(MaterializedWebPreview preview, string cacheKey, CancellationToken cancellationToken)
        {
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            var pixels = new byte[64 * 36 * 4];
            for (var i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = 120;
                pixels[i + 1] = 150;
                pixels[i + 2] = 90;
                pixels[i + 3] = 255;
            }
            var bmp = BitmapSource.Create(64, 36, 96, 96, PixelFormats.Bgra32, null, pixels, 64 * 4);
            bmp.Freeze();
            return new WebCardSnapshotResult(bmp);
        }
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint command);

    private static bool IsHandleAbove(IntPtr front, IntPtr back)
    {
        const uint gwHwndPrev = 3;
        if (front == IntPtr.Zero || back == IntPtr.Zero) return false;
        for (var handle = GetWindow(back, gwHwndPrev); handle != IntPtr.Zero; handle = GetWindow(handle, gwHwndPrev))
            if (handle == front) return true;
        return false;
    }

    private static IntPtr HandleOf(Window window) => new WindowInteropHelper(window).Handle;

    private static IntPtr HandleOf(FrameworkElement element) =>
        PresentationSource.FromVisual(element) is HwndSource source ? source.Handle : IntPtr.Zero;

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
            window.Activate();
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
            var popupControl = FindPopup(panel);
            Check(popupControl.StaysOpen && !IsTopmost(panel), "reply popup must use StaysOpen=true and stay non-topmost");
            var items = Program.Descendants<ListBox>(panel).Single(c => c.Name == "ReplyThreadPopupList");
            Check(items.Items.OfType<MessageItemViewModel>().Select(m => m.MessageId)
                .SequenceEqual(new[] { root.MessageId, reply.MessageId, nested.MessageId }), "preview mixed topics or omitted messages");
            Check(opens == 1 && Math.Abs(viewer.VerticalOffset - offset) < 1 && group.Draft == "会前准备", "preview disturbed reading or draft");
            AssertTimeline();
            CheckBodyWeight(panel);
            Save(panel, output, "replies-light.png");

            // Deactivating host, drag/resize completion while inactive, mouse capture changes, and idling must keep popup open.
            var otherWindow = new Window { Width = 320, Height = 200, Left = 40, Top = 40, ShowInTaskbar = false };
            try
            {
                otherWindow.Show();
                otherWindow.Activate();
                Until(() => !window.IsActive);
                Drain();
                Check(ReferenceEquals(PopupView(), panel) && popupControl.StaysOpen && !IsTopmost(panel)
                    && IsHandleAbove(HandleOf(otherWindow), HandleOf(panel)),
                    "deactivating host window closed the reply popup, flipped StaysOpen, or left popup above active window");

                var edges = Program.Descendants<PopupResizeEdges>(panel).Single();
                var corner = panel.PointToScreen(new Point(panel.ActualWidth, panel.ActualHeight));
                var original = panel.RenderSize;
                var dpi = VisualTreeHelper.GetDpi(panel);
                edges.BeginResize("BottomRight", corner);
                edges.ResizeTo(corner - new Vector(54 * dpi.DpiScaleX, 70 * dpi.DpiScaleY));
                Drain();
                Check(store.ReplyThreadPopupSize is null, "resize wrote to settings before release");
                edges.CompleteResize();
                panel.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.LostMouseCaptureEvent });
                Drain();
                var resized = panel.RenderSize;
                Check(ReferenceEquals(PopupView(), panel) && popupControl.StaysOpen && !IsTopmost(panel),
                    "completing resize while host was inactive closed the popup or dropped StaysOpen");
                Check(Math.Abs(original.Width - resized.Width - 54) < 2 && Math.Abs(original.Height - resized.Height - 70) < 2,
                    $"both dimensions must follow the corner drag: {original} -> {resized}");
                Until(() => store.Load().ReplyThreadPopupWidth is > 0);

                var moveHandle = Program.Descendants<Thumb>(panel).Single(t => t.Name == "MoveHandle");
                moveHandle.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                moveHandle.RaiseEvent(new DragDeltaEventArgs(8, 6) { RoutedEvent = Thumb.DragDeltaEvent });
                moveHandle.RaiseEvent(new DragCompletedEventArgs(8, 6, false) { RoutedEvent = Thumb.DragCompletedEvent });
                Drain();
                Check(ReferenceEquals(PopupView(), panel) && popupControl.StaysOpen && !IsTopmost(panel),
                    "completing title drag while host was inactive closed the popup");

                otherWindow.Close();
                Drain();
                window.Activate();
                Drain();
                Check(ReferenceEquals(PopupView(), panel) && IsHandleAbove(HandleOf(panel), HandleOf(window)),
                    "reactivating host after blur closed the popup or lost its z-order above the host");

                Mouse.Capture(panel);
                Drain();
                Mouse.Capture(null);
                Drain();
                Mouse.Capture(chat);
                Drain();
                Mouse.Capture(null);
                Drain();
                Check(ReferenceEquals(PopupView(), panel), "mouse capture change closed the reply popup");

                var idle = Stopwatch.StartNew();
                while (idle.ElapsedMilliseconds < 250)
                {
                    Drain();
                    Thread.Sleep(25);
                }
                Check(ReferenceEquals(PopupView(), panel), "idling closed the reply popup");

                ShellLayoutStore.Shared = new ShellLayoutStore(layout.FullName);
                Click(Program.Descendants<Button>(panel).Single(b => b.Name == "ReplyThreadPopupClose"));
                Until(() => PopupView() is null);
                Check(group.FindInlineThread(root.MessageId!.Value) is null && Math.Abs(viewer.VerticalOffset - offset) < 1,
                    "closing preview moved timeline or retained an open topic");

                // Same-entry toggle closes and reopens cleanly.
                var entryButton = Link(root, "ReplyThreadEntry");
                Click(entryButton);
                panel = WaitPopup();
                void CheckSize() => Check(Math.Abs(panel.ActualWidth - resized.Width) < 2
                    && Math.Abs(panel.ActualHeight - resized.Height) < 2, "preview did not restore the last user size");
                CheckSize();
                Click(entryButton);
                Until(() => PopupView() is null);
                Click(entryButton);
                panel = WaitPopup();
                CheckSize();
                CheckBodyWeight(panel);
                CheckReadOnlyBody(panel, group);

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

                // Esc from the host window also closes an open popup.
                window.Width = 890;
                window.UpdateLayout();
                list.ScrollIntoView(nested);
                Drain();
                Click(Link(nested, "ChatRootLink"));
                panel = WaitPopup();
                CheckSize();
                var hostSource = PresentationSource.FromVisual(window)!;
                window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, hostSource, Environment.TickCount, Key.Escape)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                Until(() => PopupView() is null);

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
                Console.WriteLine("PASS: chronological replies, StaysOpen blur/drag/capture/idle stability, same-entry toggle, read-only body, narrow layout, Esc and conversation switch");
            }
            finally
            {
                if (otherWindow.IsLoaded) otherWindow.Close();
            }
        }
        finally
        {
            window.Close();
            ShellLayoutStore.Shared = previousLayout;
            try { layout.Delete(recursive: true); } catch (IOException) { }
        }
        CheckBranchRefreshAndSwitch(friend);
        CheckVirtualization(friend);
        CheckAttachments(friend, output);
        CheckBodyFoldAndScrollbar(friend, output);
        CheckPositionPersistence(friend);
    }

    private static void CheckBranchRefreshAndSwitch(MemberViewModel friend)
    {
        using var hub = new ConversationBranchChecks.BranchHub();
        var channel = new Channel();
        var group = new GroupViewModel("分支刷新检查", "", [Colors.Teal], [friend], channel)
        {
            ProjectId = hub.ProjectId,
            FlatMessageTimeline = true
        };
        using var branches = new ConversationBranchesViewModel(hub.Gateway, hub.ProjectId, group);
        group.SetBranches(branches);
        branches.ApplyProject(hub.Active, hub.Revision);
        Until(() => branches.IsListLoaded && branches.ViewedBranchId == hub.B1);

        var viewedEvents = 0;
        group.ViewedBranchChanged += () => viewedEvents++;

        var now = DateTimeOffset.Now.AddMinutes(-4);
        var root = new MessageItemViewModel(friend, "分支主楼消息", now) { MessageId = Guid.NewGuid(), ReplyCount = 1 };
        var reply = new MessageItemViewModel(friend, "分支回复内容", now.AddMinutes(1))
        {
            MessageId = Guid.NewGuid(), ParentMessageId = root.MessageId, ReplyToMessageId = root.MessageId, ChatRoot = root
        };
        group.Append(root);
        group.Append(reply);
        var topic = new ThreadViewModel(root, group.Name, channel, _ => []) { IsLoading = false };
        topic.Append(reply);
        group.ThreadOpener = _ => { group.Thread = topic; return Task.CompletedTask; };

        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 860, Height = 720, ShowInTaskbar = false };
        try
        {
            window.Show();
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            Button Entry() => Program.Descendants<Button>(chat).Single(b => b.Name == "ChatRootLink" && b.IsVisible);

            // 1. Same-branch repeated refreshes must not close the loaded popup.
            Click(Entry());
            var panel = WaitPopup();
            var list = Program.Descendants<ListBox>(panel).Single(c => c.Name == "ReplyThreadPopupList");
            Until(() => list.Items.OfType<MessageItemViewModel>().Count() == 2);
            var eventsBefore = viewedEvents;
            for (var i = 0; i < 5; i++)
            {
                branches.RefreshViewProperties();
                Drain();
            }
            branches.ApplyProject(hub.Active, hub.Revision);
            Drain();
            Check(viewedEvents >= eventsBefore + 5, "test did not trigger repeated same-branch ViewedBranchChanged notifications");
            Check(ReferenceEquals(PopupView(), panel) && list.Items.OfType<MessageItemViewModel>().Count() == 2,
                "same-branch repeated refreshes closed or emptied the reply popup");

            // 2. Same-branch refreshes while thread preview is loading must keep popup open and allow load to finish.
            Click(Program.Descendants<Button>(panel).Single(b => b.Name == "ReplyThreadPopupClose"));
            Until(() => PopupView() is null);
            var loadingGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var loadingToken = CancellationToken.None;
            group.ThreadPreviewOpener = (_, token) =>
            {
                loadingToken = token;
                return loadingGate.Task;
            };
            Click(Entry());
            panel = WaitPopup();
            var popupView = FindPopupView(panel);
            Check(popupView.HasStatus, "loading popup should display loading status");
            eventsBefore = viewedEvents;
            for (var i = 0; i < 3; i++)
            {
                branches.RefreshViewProperties();
                Drain();
            }
            Check(viewedEvents >= eventsBefore + 3 && ReferenceEquals(PopupView(), panel) && !loadingToken.IsCancellationRequested,
                "same-branch refresh while loading closed the popup or cancelled its read");
            group.Thread = topic;
            loadingGate.SetResult();
            Drain();
            list = Program.Descendants<ListBox>(panel).Single(c => c.Name == "ReplyThreadPopupList");
            Until(() => list.Items.OfType<MessageItemViewModel>().Count() == 2);
            Check(ReferenceEquals(PopupView(), panel), "loading popup failed to settle after same-branch refreshes");

            // 3a. Real branch switch closes loaded popup and cleans up thread.
            var branch2 = branches.Branches.Single(item => item.BranchId == hub.B2);
            branches.RequestSwitchCommand.Execute(branch2);
            Until(() => branches.ViewedBranchId == hub.B2 && PopupView() is null);
            Check(group.FindInlineThread(root.MessageId!.Value) is null, "real branch switch retained open topic");

            // 3b. Real branch switch while loading closes popup, cancels in-flight read, and ignores late completion.
            var switchGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var switchToken = CancellationToken.None;
            group.ThreadPreviewOpener = (_, token) =>
            {
                switchToken = token;
                return switchGate.Task;
            };
            Click(Entry());
            WaitPopup();
            var branch1 = branches.Branches.Single(item => item.BranchId == hub.B1);
            branches.RequestSwitchCommand.Execute(branch1);
            Until(() => branches.ViewedBranchId == hub.B1 && PopupView() is null);
            Check(switchToken.IsCancellationRequested, "real branch switch during loading did not cancel the pending read");
            group.Thread = topic;
            switchGate.SetResult();
            Drain();
            Check(PopupView() is null, "late thread completion reopened popup after branch switch");
            Console.WriteLine("PASS: same-branch continuous/loading refreshes keep popup open; real branch switch closes and cancels");
        }
        finally
        {
            window.Close();
        }
    }

    private static void CheckAttachments(MemberViewModel friend, string? output)
    {
        var folder = Directory.CreateTempSubdirectory("ReplyAttachments-");
        var prevPreviewCache = WebArtifactPackage.PreviewCacheRootOverride;
        var prevCardRenderer = WebCardPreviewRenderer.RendererOverride;
        var prevWebLauncher = WebPreviewLauncher.Override;
        var prevSkipNative = WebPreviewRuntime.SkipNativeHostCreationForTests;
        var prevOpenDefault = WorkspaceIndex.OpenWithDefaultAppOverride;
        try
        {
            WebArtifactPackage.PreviewCacheRootOverride = Path.Combine(folder.FullName, "preview-cache");
            WebCardPreviewRenderer.ResetForTests();
            WebCardPreviewRenderer.RendererOverride = new SyntheticCardSnapshotRenderer();

            var cache = new AttachmentFiles(folder.FullName);
            var images = new[] { Colors.CadetBlue, Colors.IndianRed, Colors.SlateBlue, Colors.SeaGreen,
                Colors.SteelBlue, Colors.DarkGoldenrod, Colors.Teal }
                .Select((color, index) => SampleImage(folder.FullName, cache, color, index)).ToArray();
            var filePath = Path.Combine(folder.FullName, "评审说明.md");
            File.WriteAllText(filePath, "# 评审说明\n主楼回复浮窗附件测试。", Encoding.UTF8);
            var file = new MessageAttachmentViewModel("file", "评审说明.md", "text/markdown",
                new FileInfo(filePath).Length, null, null, filePath, null);
            var htmlPath = Path.Combine(folder.FullName, "设计稿.html");
            File.WriteAllText(htmlPath,
                "<!doctype html><html><head><meta charset=\"utf-8\" /><title>设计稿预览</title></head><body><h1>交互稿</h1></body></html>",
                Encoding.UTF8);
            var html = new MessageAttachmentViewModel("file", "设计稿.html", "text/html",
                new FileInfo(htmlPath).Length, null, null, htmlPath, null);

            var channel = new Channel();
            var group = new GroupViewModel("附件布局", "", [Colors.Teal], [friend], channel) { FlatMessageTimeline = true };
            var root = new MessageItemViewModel(friend, "评审用的界面和说明发到这里。", DateTimeOffset.Now.AddMinutes(-4))
                { MessageId = Guid.NewGuid(), ReplyCount = 1 };
            var reply = new MessageItemViewModel(friend, "这几张是配色方案，文件里有评审说明和交互稿。", DateTimeOffset.Now)
            {
                MessageId = Guid.NewGuid(), ParentMessageId = root.MessageId, ReplyToMessageId = root.MessageId,
                ChatRoot = root, Attachments = [.. images.Take(4), file, html]
            };
            group.Append(root);
            group.Append(reply);
            var thread = new ThreadViewModel(root, group.Name, channel, _ => []) { IsLoading = false };
            thread.Append(reply);
            group.ThreadOpener = _ => { group.Thread = thread; return Task.CompletedTask; };
            var chat = new ChatView { DataContext = new ChatFixture(group) };
            chat.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
            var window = new Window { Content = chat, Width = 890, Height = 760, ShowInTaskbar = false };
            try
            {
                window.Show();
                window.Activate();
                ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
                Until(() => images.Take(4).All(item => item.HasThumbnail) && html.HasInlinePreviewImage);

                var mainBubbleGallery = FindBubbleGallery(chat);
                var mainTiles = Part<ItemsControl>(mainBubbleGallery, "ImageTiles");
                Check(mainTiles.Items.Count == 4 && Part<ItemsControl>(mainBubbleGallery, "FileRows").Items.Count == 1
                    && Program.Descendants<Button>(mainTiles).Count(button => button.DataContext is MessageAttachmentViewModel) == 4
                    && Part<ItemsControl>(FindWebGallery(chat), "WebCards").Items.Count == 1,
                    "main chat lost its attachment grid, web card or open actions");
                Save(chat, output, "attachments-main.png");

                var openedDefaults = new List<string>();
                WorkspaceIndex.OpenWithDefaultAppOverride = path =>
                {
                    openedDefaults.Add(path);
                    return true;
                };
                var launchedWeb = new List<(WebPreviewTarget Target, WebPreviewOpenOptions Options, Window? Opener)>();
                WebPreviewLauncher.Override = (target, options, opener) => launchedWeb.Add((target, options, opener));

                var panel = OpenPreview(chat);
                CheckReadOnlyBody(panel, group);
                var previewBubble = FindBubbleGallery(panel);
                var previewWeb = FindWebGallery(panel);
                Check(ContextMenuService.GetIsEnabled(previewBubble) && ContextMenuService.GetIsEnabled(previewWeb),
                    "popup attachment galleries must keep their attachment context menu enabled");
                var previewTiles = Part<ItemsControl>(previewBubble, "ImageTiles");
                var thumbnails = Thumbnails(previewTiles);
                var imageButtons = Program.Descendants<Button>(previewTiles)
                    .Where(button => ReferenceEquals(button.Command, (button.DataContext as MessageAttachmentViewModel)?.OpenCommand))
                    .ToArray();
                var fileButtons = Program.Descendants<Button>(Part<ItemsControl>(previewBubble, "FileRows"))
                    .Where(button => ReferenceEquals(button.Command, (button.DataContext as MessageAttachmentViewModel)?.OpenCommand))
                    .ToArray();
                Check(thumbnails.Length == 4 && thumbnails.All(image => image.Source is not null)
                    && thumbnails.All(image => image.ActualHeight is >= 80 and <= 84)
                    && imageButtons.Length == 4 && fileButtons.Length == 1
                    && Part<ItemsControl>(previewWeb, "WebCards").Items.Count == 1,
                    "reply preview did not expose clickable image tiles, file row and HTML preview card");
                Save(panel, output, "attachments-reply.png");

                // Clicking image and file opens via main chat's default-app path without closing popup.
                Invoke(imageButtons[0]);
                Until(() => openedDefaults.Count == 1);
                Check(string.Equals(openedDefaults[0], images[0].FullPath, StringComparison.OrdinalIgnoreCase)
                    && ReferenceEquals(PopupView(), panel),
                    "clicking popup image did not open the image or closed the popup");

                Invoke(fileButtons[0]);
                Until(() => openedDefaults.Count == 2);
                Check(string.Equals(openedDefaults[1], file.FullPath, StringComparison.OrdinalIgnoreCase)
                    && ReferenceEquals(PopupView(), panel),
                    "clicking popup file did not open the file or closed the popup");

                // HTML card inline source toggle (read-only), collapse/expand, canvas click, and pop-out click match main chat.
                var webButtons = Program.Descendants<Button>(previewWeb).ToArray();
                var sourceTab = webButtons.Single(b => b.Name == "WebCardSourceTabButton");
                var previewTab = webButtons.Single(b => b.Name == "WebCardPreviewTabButton");
                var toggleCard = webButtons.Single(b => b.Name == "WebCardToggleButton");
                var popOut = webButtons.Single(b => b.Name == "WebPopOutButton");
                var canvas = webButtons.Single(b => b.Name == "WebCardCanvasButton");

                Invoke(sourceTab);
                Until(() => html.IsInlineSourceMode && html.InlineSourceText.Contains("交互稿", StringComparison.Ordinal));
                var sourceBox = Program.Descendants<TextBox>(previewWeb).Single(t => t.Name == "WebCardSourceBox");
                Check(sourceBox.IsReadOnly && ReferenceEquals(PopupView(), panel),
                    "switching HTML card to source mode broke read-only or closed the popup");
                Invoke(previewTab);
                Until(() => html.IsInlinePreviewMode && html.HasInlinePreviewImage);
                Invoke(toggleCard);
                Drain();
                Check(!html.IsCardExpanded && ReferenceEquals(PopupView(), panel), "collapsing HTML card closed the popup");
                Invoke(toggleCard);
                Drain();
                Check(html.IsCardExpanded && ReferenceEquals(PopupView(), panel), "expanding HTML card closed the popup");

                Invoke(canvas);
                Drain();
                Check(launchedWeb.Count == 1 && launchedWeb[0].Options.InitialTab == WebPreviewTab.Preview
                    && ReferenceEquals(launchedWeb[0].Opener, window) && ReferenceEquals(PopupView(), panel),
                    "clicking HTML preview canvas did not pass host window or closed the popup");

                Invoke(popOut);
                Drain();
                Check(launchedWeb.Count == 2 && ReferenceEquals(launchedWeb[1].Opener, window) && ReferenceEquals(PopupView(), panel),
                    "clicking HTML pop-out did not pass host window or closed the popup");

                // Real standalone WebPreviewWindow deactivates host while reply popup stays open and non-topmost.
                WebPreviewLauncher.Override = null;
                WebPreviewRuntime.SkipNativeHostCreationForTests = true;
                Invoke(popOut);
                Until(() => WebPreviewWindow.OpenCount == 1);
                var webWindow = Application.Current.Windows.OfType<WebPreviewWindow>().Single();
                Until(() => webWindow.IsVisible && !window.IsActive);
                Drain();
                Check(ReferenceEquals(OwnedWindowFocus.GetReturnTarget(webWindow), window)
                    && ReferenceEquals(PopupView(), panel) && !IsTopmost(panel)
                    && IsHandleAbove(HandleOf(webWindow), HandleOf(panel)),
                    "opening real HTML preview window closed the reply popup or left it covering the preview");
                webWindow.Close();
                Until(() => WebPreviewWindow.OpenCount == 0);
                Drain();
                Check(ReferenceEquals(PopupView(), panel), "closing HTML preview window closed the reply popup");

                Click(Program.Descendants<Button>(panel).Single(button => button.Name == "ReplyThreadPopupClose"));
                Until(() => PopupView() is null);

                // Narrow dark layout wraps clickable image tiles cleanly and keeps HTML card inside bounds.
                window.Width = 440;
                window.UpdateLayout();
                Drain();
                panel = OpenPreview(chat);
                panel.Resources.MergedDictionaries.Add(new ResourceDictionary
                    { Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Palette.Dark.xaml") });
                Drain();
                previewBubble = FindBubbleGallery(panel);
                previewWeb = FindWebGallery(panel);
                previewTiles = Part<ItemsControl>(previewBubble, "ImageTiles");
                thumbnails = Thumbnails(previewTiles);
                Check(thumbnails.Length == 4 && thumbnails.Select(image => image.TranslatePoint(new Point(), previewTiles).Y)
                    .Distinct().Count() > 1
                    && thumbnails.All(image => image.TranslatePoint(new Point(image.ActualWidth, 0), previewTiles).X
                        <= previewTiles.ActualWidth + 1)
                    && previewWeb.IsVisible && previewWeb.ActualWidth <= panel.ActualWidth,
                    "narrow reply preview clipped the thumbnail grid or HTML card");
                Save(panel, output, "attachments-reply-narrow-dark.png");

                // Image batch paging stays interactive for >5 images.
                previewBubble.Attachments = [.. images, file];
                Drain();
                Check(previewTiles.Items.Count == AttachmentGallery.BatchSize
                    && Part<ItemsControl>(previewBubble, "FileRows").Items.Count == 1
                    && Program.Descendants<Button>(previewTiles).Count(b => b.Command is not null) == AttachmentGallery.BatchSize,
                    "popup image paging or clickable tile commands were lost");
                Click(Part<Button>(previewBubble, "NextButton"));
                Check(previewTiles.Items.Count == 2
                    && Program.Descendants<Button>(previewTiles).Count(b => b.Command is not null) == 2,
                    "the preview's image pager did not reveal the remaining clickable images");
                Console.WriteLine("PASS: main and reply clickable image tiles, file rows, HTML preview cards, real WebPreviewWindow blur, narrow wrapping and paging");
            }
            finally
            {
                WebPreviewWindow.CloseAll();
                window.Close();
            }
        }
        finally
        {
            WebPreviewWindow.CloseAll();
            WebCardPreviewRenderer.ResetForTests();
            Drain();
            WebArtifactPackage.PreviewCacheRootOverride = prevPreviewCache;
            WebCardPreviewRenderer.RendererOverride = prevCardRenderer;
            WebPreviewLauncher.Override = prevWebLauncher;
            WebPreviewRuntime.SkipNativeHostCreationForTests = prevSkipNative;
            WorkspaceIndex.OpenWithDefaultAppOverride = prevOpenDefault;
            try { folder.Delete(recursive: true); } catch (IOException) { }
        }

        static FrameworkElement OpenPreview(ChatView chat)
        {
            Click(Program.Descendants<Button>(chat).Single(b => b.Name == "ChatRootLink" && b.IsVisible));
            return WaitPopup();
        }

        static AttachmentGallery FindBubbleGallery(DependencyObject owner) =>
            Program.Descendants<AttachmentGallery>(owner).First(gallery => gallery.IsVisible && Part<ItemsControl>(gallery, "ImageTiles").Items.Count > 0);
        static AttachmentGallery FindWebGallery(DependencyObject owner) =>
            Program.Descendants<AttachmentGallery>(owner).First(gallery => gallery.IsVisible && Part<ItemsControl>(gallery, "WebCards").Items.Count > 0);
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

    private static ReplyThreadPopupView FindPopupView(FrameworkElement panel)
    {
        for (DependencyObject? node = panel; node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is ReplyThreadPopupView view) return view;
        throw new InvalidOperationException("ReplyThreadPopupView ancestor not found");
    }

    private static Popup FindPopup(FrameworkElement panel)
    {
        var view = FindPopupView(panel);
        if (view.Parent is Popup popup) return popup;
        throw new InvalidOperationException("Popup host not found");
    }

    private static bool IsTopmost(FrameworkElement panel)
    {
        if (PresentationSource.FromVisual(panel) is not HwndSource source) return false;
        return (GetWindowLong(source.Handle, GwlExStyle) & WsExTopmost) != 0;
    }

    private static void CheckBodyFoldAndScrollbar(MemberViewModel friend, string? output)
    {
        var folder = Directory.CreateTempSubdirectory("ReplyFoldScroll-");
        var layout = Directory.CreateTempSubdirectory("ReplyFoldLayout-");
        var previousLayout = ShellLayoutStore.Shared;
        var prevPreviewCache = WebArtifactPackage.PreviewCacheRootOverride;
        var prevCardRenderer = WebCardPreviewRenderer.RendererOverride;
        var prevWebLauncher = WebPreviewLauncher.Override;
        var prevOpenDefault = WorkspaceIndex.OpenWithDefaultAppOverride;
        var prevPreviewLines = MessageBodyFold.PreviewLines;
        ShellLayoutStore.Shared = new ShellLayoutStore(layout.FullName);
        try
        {
            WebArtifactPackage.PreviewCacheRootOverride = Path.Combine(folder.FullName, "preview-cache");
            WebCardPreviewRenderer.ResetForTests();
            WebCardPreviewRenderer.RendererOverride = new SyntheticCardSnapshotRenderer();

            var cache = new AttachmentFiles(folder.FullName);
            var image = SampleImage(folder.FullName, cache, Colors.SeaGreen, 0);
            var filePath = Path.Combine(folder.FullName, "长文附件说明.md");
            File.WriteAllText(filePath, "# 长文附件说明\n折叠态仍可点击打开。", Encoding.UTF8);
            var file = new MessageAttachmentViewModel("file", "长文附件说明.md", "text/markdown",
                new FileInfo(filePath).Length, null, null, filePath, null);
            var htmlPath = Path.Combine(folder.FullName, "折叠测试预览.html");
            File.WriteAllText(htmlPath,
                "<!doctype html><html><head><meta charset=\"utf-8\" /><title>折叠测试预览</title></head><body><h1>预览页</h1></body></html>",
                Encoding.UTF8);
            var html = new MessageAttachmentViewModel("file", "折叠测试预览.html", "text/html",
                new FileInfo(htmlPath).Length, null, null, htmlPath, null);

            static string ExplicitLines(string prefix, int count) =>
                string.Join("\n", Enumerable.Range(1, count).Select(i => $"{prefix} 第 {i} 行内容"));

            var channel = new Channel();
            var group = new GroupViewModel("折叠与滚动条检查", "", [Colors.Teal], [friend], channel) { FlatMessageTimeline = true };
            var now = DateTimeOffset.Now.AddMinutes(-30);

            var root = new MessageItemViewModel(friend, ExplicitLines("主楼正文", 11), now)
                { MessageId = Guid.NewGuid(), SupportsReply = true };
            MessageItemViewModel Reply(MemberViewModel? author, string body, int offsetSeconds,
                IReadOnlyList<MessageAttachmentViewModel>? attachments = null) =>
                new(author, body, now.AddSeconds(offsetSeconds))
                {
                    MessageId = Guid.NewGuid(),
                    ParentMessageId = root.MessageId,
                    ReplyToMessageId = root.MessageId,
                    ChatRoot = root,
                    SupportsReply = false,
                    Attachments = attachments ?? []
                };

            var exactTen = Reply(friend, ExplicitLines("十行回复", 10), 10);
            var elevenWithAttachments = Reply(friend, ExplicitLines("十一行附带附件", 11), 20, [image, file, html]);
            var naturalWrapText = string.Concat(Enumerable.Repeat("这是一段没有换行符的自然排版长文用于验证回复浮窗缩放后的行数折叠，", 8));
            var naturalWrap = Reply(friend, naturalWrapText, 30);
            var mineShort = Reply(null, "可以", 600);
            var mineLong = Reply(null, ExplicitLines("自己发送的长回复", 12), 610, [image, file, html]);

            var fillers = Enumerable.Range(1, 70).Select(i => Reply(
                i % 5 == 0 ? null : friend,
                i % 10 == 0 ? ExplicitLines($"回收检查长消息-{i}", 12) : $"回收检查短消息 {i}",
                60 + i * 5)).ToArray();

            var allReplies = new List<MessageItemViewModel> { exactTen, elevenWithAttachments, naturalWrap };
            allReplies.AddRange(fillers);
            allReplies.Add(mineShort);
            allReplies.Add(mineLong);
            root.ReplyCount = allReplies.Count;

            group.Append(root);
            group.Append(mineShort);
            var topic = new ThreadViewModel(root, group.Name, channel, _ => []) { IsLoading = false };
            foreach (var item in allReplies) topic.Append(item);
            group.ThreadOpener = _ => { group.Thread = topic; return Task.CompletedTask; };

            var openedDefaults = new List<string>();
            WorkspaceIndex.OpenWithDefaultAppOverride = path => { openedDefaults.Add(path); return true; };
            var launchedWeb = new List<(WebPreviewTarget Target, Window? Opener)>();
            WebPreviewLauncher.Override = (target, _, opener) => launchedWeb.Add((target, opener));

            var chat = new ChatView { DataContext = new ChatFixture(group) };
            chat.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
            var window = new Window { Content = chat, Width = 920, Height = 760, ShowInTaskbar = false };
            try
            {
                window.Show();
                window.Activate();
                ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));

                var mainHistory = (ChatHistoryHost)chat.FindName("MessageHistory");
                Button OpenEntry() => Program.Descendants<Button>(chat).First(b => b.Name == "ReplyThreadEntry" && b.IsVisible);
                FrameworkElement panel = null!;
                Popup popupControl = null!;
                ListBox popupList = null!;

                void OpenPopup()
                {
                    Click(OpenEntry());
                    panel = WaitPopup();
                    popupControl = FindPopup(panel);
                    popupList = Program.Descendants<ListBox>(panel).Single(c => c.Name == "ReplyThreadPopupList");
                }

                void ClosePopup()
                {
                    Click(Program.Descendants<Button>(panel).Single(b => b.Name == "ReplyThreadPopupClose"));
                    Until(() => PopupView() is null);
                }

                (SelectableMessage Body, StackPanel Viewport, ToggleButton Toggle) MainRowOf(MessageItemViewModel item)
                {
                    Until(() => Program.Descendants<SelectableMessage>(mainHistory)
                        .FirstOrDefault(b => b.Name == "BodyText" && ReferenceEquals(b.DataContext, item)) is { IsVisible: true, ActualWidth: > 0 } b
                        && !RichText.GetIsPreparing(b));
                    mainHistory.UpdateLayout();
                    Drain();
                    var body = Program.Descendants<SelectableMessage>(mainHistory)
                        .Single(b => b.Name == "BodyText" && ReferenceEquals(b.DataContext, item));
                    var viewport = (StackPanel)body.Parent;
                    var toggle = Program.Descendants<ToggleButton>((StackPanel)viewport.Parent)
                        .Single(t => t.Name == "BodyToggle" && ReferenceEquals(t.DataContext, item));
                    return (body, viewport, toggle);
                }

                (ListBoxItem Row, Border Bubble, StackPanel Viewport, SelectableMessage Body, ToggleButton Toggle) RowOf(MessageItemViewModel item)
                {
                    popupList.ScrollIntoView(item);
                    Drain();
                    popupList.UpdateLayout();
                    Drain();
                    Until(() => popupList.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem { IsVisible: true } r
                        && Program.Descendants<SelectableMessage>(r).FirstOrDefault(b => b.Name == "BodyText") is { ActualWidth: > 0 } body
                        && !RichText.GetIsPreparing(body));
                    popupList.UpdateLayout();
                    Drain();
                    var row = (ListBoxItem)popupList.ItemContainerGenerator.ContainerFromItem(item);
                    var bubble = Program.Descendants<Border>(row).Single(b => b.Name == "Bubble");
                    var body = Program.Descendants<SelectableMessage>(row).Single(b => b.Name == "BodyText");
                    var viewport = (StackPanel)body.Parent;
                    var toggle = Program.Descendants<ToggleButton>(row).Single(t => t.Name == "BodyToggle");
                    return (row, bubble, viewport, body, toggle);
                }

                static double VisibleHeight(StackPanel viewport, SelectableMessage body) =>
                    LayoutInformation.GetLayoutClip(viewport)?.Bounds.Height ?? body.ActualHeight;

                ScrollBar VerticalBar()
                {
                    var scroller = Program.Descendants<ScrollViewer>(popupList).First();
                    return (ScrollBar)scroller.Template.FindName("PART_VerticalScrollBar", scroller);
                }

                void AssertClearOfScrollBar(FrameworkElement element, string label)
                {
                    var bar = VerticalBar();
                    Check(bar.IsVisible && bar.ActualWidth > 0, $"vertical scrollbar should be visible for {label}");
                    var right = element.TranslatePoint(new Point(element.ActualWidth, 0), popupList).X;
                    var barLeft = bar.TranslatePoint(new Point(0, 0), popupList).X;
                    Check(right <= barLeft - 6, $"{label} overlapped vertical scrollbar: right={right:F1}, barLeft={barLeft:F1}");
                }

                OpenPopup();

                // 1. Simultaneous main chat & popup showing the same 11-line root message:
                //    expand/collapse must be isolated in both directions and scoped to the current popup instance.
                var mainRootRow = MainRowOf(root);
                var rootRow = RowOf(root);
                Until(() => mainRootRow.Toggle.IsVisible && rootRow.Toggle.IsVisible);
                Check(!root.IsBodyExpanded
                    && mainRootRow.Toggle.IsChecked == false && Equals(mainRootRow.Toggle.Content, Loc.T("Chat.Thread.ExpandAll"))
                    && VisibleHeight(mainRootRow.Viewport, mainRootRow.Body) < mainRootRow.Body.ActualHeight - 1
                    && rootRow.Toggle.IsChecked == false && Equals(rootRow.Toggle.Content, Loc.T("Chat.Thread.ExpandAll"))
                    && VisibleHeight(rootRow.Viewport, rootRow.Body) < rootRow.Body.ActualHeight - 1,
                    "11-line root message did not start folded in both main chat and popup");

                // 1a. Popup -> Main isolation: expanding/collapsing in popup must NOT mutate root.IsBodyExpanded or main chat.
                Toggle(rootRow.Toggle);
                Check(rootRow.Toggle.IsChecked == true && Equals(rootRow.Toggle.Content, Loc.T("Chat.Activity.CollapseBody"))
                    && double.IsPositiveInfinity(rootRow.Viewport.MaxHeight)
                    && VisibleHeight(rootRow.Viewport, rootRow.Body) >= rootRow.Body.ActualHeight - 1
                    && ReferenceEquals(PopupView(), panel),
                    "expanding root message in popup failed or closed the popup");
                Check(!root.IsBodyExpanded
                    && mainRootRow.Toggle.IsVisible && mainRootRow.Toggle.IsChecked == false
                    && Equals(mainRootRow.Toggle.Content, Loc.T("Chat.Thread.ExpandAll"))
                    && double.IsFinite(mainRootRow.Viewport.MaxHeight)
                    && VisibleHeight(mainRootRow.Viewport, mainRootRow.Body) < mainRootRow.Body.ActualHeight - 1,
                    "expanding root in popup leaked into main chat or mutated root.IsBodyExpanded");
                Toggle(rootRow.Toggle);
                Check(rootRow.Toggle.IsChecked == false && Equals(rootRow.Toggle.Content, Loc.T("Chat.Thread.ExpandAll"))
                    && VisibleHeight(rootRow.Viewport, rootRow.Body) < rootRow.Body.ActualHeight - 1
                    && !root.IsBodyExpanded && mainRootRow.Toggle.IsChecked == false,
                    "collapsing root message in popup did not restore 10-line fold");

                // 1b. Main -> Popup isolation (while both are open): expanding root in main chat must NOT expand popup.
                Toggle(mainRootRow.Toggle);
                Check(root.IsBodyExpanded && mainRootRow.Toggle.IsChecked == true
                    && double.IsPositiveInfinity(mainRootRow.Viewport.MaxHeight)
                    && VisibleHeight(mainRootRow.Viewport, mainRootRow.Body) >= mainRootRow.Body.ActualHeight - 1,
                    "expanding root message in main chat failed");
                Check(ReferenceEquals(PopupView(), panel)
                    && rootRow.Toggle.IsVisible && rootRow.Toggle.IsChecked == false
                    && Equals(rootRow.Toggle.Content, Loc.T("Chat.Thread.ExpandAll"))
                    && double.IsFinite(rootRow.Viewport.MaxHeight)
                    && VisibleHeight(rootRow.Viewport, rootRow.Body) < rootRow.Body.ActualHeight - 1,
                    "expanding root in main chat leaked into the open popup");

                // 1c. Main -> Popup isolation (main already expanded BEFORE opening popup):
                //     reopening popup while root.IsBodyExpanded == true must still start folded in popup.
                ClosePopup();
                OpenPopup();
                mainRootRow = MainRowOf(root);
                rootRow = RowOf(root);
                Until(() => rootRow.Toggle.IsVisible);
                Check(root.IsBodyExpanded && mainRootRow.Toggle.IsChecked == true
                    && double.IsPositiveInfinity(mainRootRow.Viewport.MaxHeight),
                    "main chat lost its expanded state after reopening popup");
                Check(rootRow.Toggle.IsChecked == false && Equals(rootRow.Toggle.Content, Loc.T("Chat.Thread.ExpandAll"))
                    && double.IsFinite(rootRow.Viewport.MaxHeight)
                    && VisibleHeight(rootRow.Viewport, rootRow.Body) < rootRow.Body.ActualHeight - 1,
                    "reopened popup inherited root.IsBodyExpanded == true from main chat");

                // 1d. Collapsing in main chat while popup is expanded must NOT collapse popup;
                //     and closing + reopening popup must reset popup-local expanded state back to folded.
                Toggle(rootRow.Toggle);
                Check(rootRow.Toggle.IsChecked == true && double.IsPositiveInfinity(rootRow.Viewport.MaxHeight),
                    "expanding root in reopened popup failed");
                Toggle(mainRootRow.Toggle);
                Check(!root.IsBodyExpanded && mainRootRow.Toggle.IsChecked == false
                    && VisibleHeight(mainRootRow.Viewport, mainRootRow.Body) < mainRootRow.Body.ActualHeight - 1,
                    "collapsing root in main chat failed");
                Check(ReferenceEquals(PopupView(), panel)
                    && rootRow.Toggle.IsChecked == true && double.IsPositiveInfinity(rootRow.Viewport.MaxHeight)
                    && VisibleHeight(rootRow.Viewport, rootRow.Body) >= rootRow.Body.ActualHeight - 1,
                    "collapsing root in main chat leaked into the expanded popup");
                ClosePopup();
                OpenPopup();
                mainRootRow = MainRowOf(root);
                rootRow = RowOf(root);
                Until(() => rootRow.Toggle.IsVisible);
                Check(!root.IsBodyExpanded && rootRow.Toggle.IsChecked == false
                    && Equals(rootRow.Toggle.Content, Loc.T("Chat.Thread.ExpandAll"))
                    && VisibleHeight(rootRow.Viewport, rootRow.Body) < rootRow.Body.ActualHeight - 1,
                    "closing and reopening popup did not reset popup-only expanded state");

                // 2. Exact 10-line reply must NOT fold; measure its exact 10-line height.
                var tenRow = RowOf(exactTen);
                Check(!tenRow.Toggle.IsVisible && VisibleHeight(tenRow.Viewport, tenRow.Body) >= tenRow.Body.ActualHeight - 1,
                    $"10-line reply unexpectedly folded: toggle={tenRow.Toggle.IsVisible}, vis={VisibleHeight(tenRow.Viewport, tenRow.Body):F1}, full={tenRow.Body.ActualHeight:F1}");
                var tenHeight = tenRow.Body.ActualHeight;

                // 2b. Global MessageBodyFold.PreviewLines linkage works live in both main chat and popup while keeping expand state isolated.
                rootRow = RowOf(root);
                Toggle(rootRow.Toggle);
                Check(rootRow.Toggle.IsChecked == true && !root.IsBodyExpanded,
                    "root did not expand locally in popup before PreviewLines check");
                MessageBodyFold.PreviewLines = 12;
                Until(() => !rootRow.Toggle.IsVisible && !mainRootRow.Toggle.IsVisible);
                Check(!root.IsBodyExpanded
                    && VisibleHeight(mainRootRow.Viewport, mainRootRow.Body) >= mainRootRow.Body.ActualHeight - 1
                    && VisibleHeight(rootRow.Viewport, rootRow.Body) >= rootRow.Body.ActualHeight - 1,
                    "raising global PreviewLines to 12 did not unfold 11-line root in both main chat and popup");
                MessageBodyFold.PreviewLines = 5;
                Until(() => mainRootRow.Toggle.IsVisible && rootRow.Toggle.IsVisible);
                Check(!root.IsBodyExpanded && mainRootRow.Toggle.IsChecked == false
                    && VisibleHeight(mainRootRow.Viewport, mainRootRow.Body) < mainRootRow.Body.ActualHeight - 1,
                    "lowering global PreviewLines to 5 did not fold main chat root");
                Check(rootRow.Toggle.IsChecked == true && double.IsPositiveInfinity(rootRow.Viewport.MaxHeight)
                    && VisibleHeight(rootRow.Viewport, rootRow.Body) >= rootRow.Body.ActualHeight - 1,
                    "lowering global PreviewLines to 5 lost popup-local expanded state on root");
                tenRow = RowOf(exactTen);
                Until(() => tenRow.Toggle.IsVisible);
                Check(!exactTen.IsBodyExpanded && tenRow.Toggle.IsChecked == false
                    && VisibleHeight(tenRow.Viewport, tenRow.Body) < tenRow.Body.ActualHeight - 1,
                    "lowering global PreviewLines to 5 did not fold 10-line reply in popup");
                // Collapse popup root and expand main chat root, then restore PreviewLines=10 to prove re-measure still isolates main -> popup.
                rootRow = RowOf(root);
                Toggle(rootRow.Toggle);
                Toggle(mainRootRow.Toggle);
                Check(root.IsBodyExpanded && rootRow.Toggle.IsChecked == false,
                    "failed to set main expanded + popup collapsed before restoring PreviewLines");
                MessageBodyFold.PreviewLines = prevPreviewLines;
                tenRow = RowOf(exactTen);
                Until(() => !tenRow.Toggle.IsVisible);
                rootRow = RowOf(root);
                Until(() => rootRow.Toggle.IsVisible);
                Check(root.IsBodyExpanded && mainRootRow.Toggle.IsChecked == true
                    && double.IsPositiveInfinity(mainRootRow.Viewport.MaxHeight),
                    "restoring global PreviewLines lost main chat expanded state");
                Check(rootRow.Toggle.IsChecked == false && double.IsFinite(rootRow.Viewport.MaxHeight)
                    && VisibleHeight(rootRow.Viewport, rootRow.Body) < rootRow.Body.ActualHeight - 1,
                    "restoring global PreviewLines leaked root.IsBodyExpanded == true into popup");
                Toggle(mainRootRow.Toggle);
                Check(!root.IsBodyExpanded && mainRootRow.Toggle.IsChecked == false,
                    "failed to collapse main chat root after PreviewLines check");

                // 3. 11-line reply folds to exact 10 lines while keeping image, file and HTML attachments clickable below toggle.
                var elevenRow = RowOf(elevenWithAttachments);
                Until(() => elevenRow.Toggle.IsVisible && image.HasThumbnail && html.HasInlinePreviewImage);
                Check(Math.Abs(elevenRow.Viewport.DesiredSize.Height - tenHeight) <= 2
                    && VisibleHeight(elevenRow.Viewport, elevenRow.Body) < elevenRow.Body.ActualHeight - 1,
                    $"11-line reply did not fold to exact 10 lines: {elevenRow.Viewport.DesiredSize.Height:F1} vs {tenHeight:F1}");
                var bubbleGallery = Program.Descendants<AttachmentGallery>(elevenRow.Bubble).Single(g => g.IsVisible);
                var webGallery = Program.Descendants<AttachmentGallery>(elevenRow.Row)
                    .Single(g => g.IsVisible && !ReferenceEquals(g, bubbleGallery));
                Check(bubbleGallery.TranslatePoint(default, elevenRow.Bubble).Y
                    >= elevenRow.Toggle.TranslatePoint(default, elevenRow.Bubble).Y + elevenRow.Toggle.ActualHeight - 1,
                    "bubble attachments overlapped or were clipped by BodyToggle");
                var imgBtn = Program.Descendants<Button>(bubbleGallery)
                    .First(b => ReferenceEquals(b.Command, image.OpenCommand));
                var fileBtn = Program.Descendants<Button>(bubbleGallery)
                    .First(b => ReferenceEquals(b.Command, file.OpenCommand));
                var htmlPopOut = Program.Descendants<Button>(webGallery).Single(b => b.Name == "WebPopOutButton");
                Invoke(imgBtn);
                Until(() => openedDefaults.Count == 1);
                Invoke(fileBtn);
                Until(() => openedDefaults.Count == 2);
                Invoke(htmlPopOut);
                Drain();
                Check(string.Equals(openedDefaults[0], image.FullPath, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(openedDefaults[1], file.FullPath, StringComparison.OrdinalIgnoreCase)
                    && launchedWeb.Count == 1 && ReferenceEquals(launchedWeb[0].Opener, window)
                    && ReferenceEquals(PopupView(), panel),
                    "attachments on a folded 11-line reply failed to open or closed the popup");
                AssertClearOfScrollBar(elevenRow.Bubble, "wide friend 11-line bubble");
                AssertClearOfScrollBar(webGallery, "wide friend HTML card");

                // 4. Natural wrapping reacts to live popup resize: wide (<=10 lines, unfolded) <-> narrow (>10 lines, folded).
                var edges = Program.Descendants<PopupResizeEdges>(panel).Single();
                var dpi = VisualTreeHelper.GetDpi(panel);
                void ResizePopupWidthTo(double targetWidth)
                {
                    var corner = panel.PointToScreen(new Point(panel.ActualWidth, panel.ActualHeight));
                    edges.BeginResize("Right", corner);
                    edges.ResizeTo(corner + new Vector((targetWidth - panel.ActualWidth) * dpi.DpiScaleX, 0));
                    edges.CompleteResize();
                    Drain();
                    popupList.UpdateLayout();
                    Drain();
                }

                ResizePopupWidthTo(680);
                var wrapRow = RowOf(naturalWrap);
                Check(!wrapRow.Toggle.IsVisible && VisibleHeight(wrapRow.Viewport, wrapRow.Body) >= wrapRow.Body.ActualHeight - 1,
                    $"natural-wrap paragraph should fit within 10 lines at wide popup (width={panel.ActualWidth:F1}, bodyH={wrapRow.Body.ActualHeight:F1})");

                ResizePopupWidthTo(380);
                wrapRow = RowOf(naturalWrap);
                Until(() => wrapRow.Toggle.IsVisible);
                Check(VisibleHeight(wrapRow.Viewport, wrapRow.Body) < wrapRow.Body.ActualHeight - 1
                    && ReferenceEquals(PopupView(), panel) && popupControl.StaysOpen,
                    "natural-wrap paragraph did not fold after resizing popup narrower");
                Toggle(wrapRow.Toggle);
                Check(wrapRow.Toggle.IsChecked == true && !naturalWrap.IsBodyExpanded
                    && double.IsPositiveInfinity(wrapRow.Viewport.MaxHeight),
                    "natural-wrap paragraph did not expand locally at narrow width");
                Toggle(wrapRow.Toggle);
                Check(wrapRow.Toggle.IsChecked == false && !naturalWrap.IsBodyExpanded
                    && VisibleHeight(wrapRow.Viewport, wrapRow.Body) < wrapRow.Body.ActualHeight - 1,
                    "natural-wrap paragraph did not collapse locally at narrow width");

                ResizePopupWidthTo(680);
                wrapRow = RowOf(naturalWrap);
                Until(() => !wrapRow.Toggle.IsVisible);
                Check(VisibleHeight(wrapRow.Viewport, wrapRow.Body) >= wrapRow.Body.ActualHeight - 1,
                    "natural-wrap paragraph did not hide BodyToggle after resizing popup wider");
                Save(panel, output, "replies-fold-wide.png");

                // 5. Scroll recycling preserves popup-local expanded/collapsed/unfolded states across virtualized containers without mutating IsBodyExpanded.
                rootRow = RowOf(root);
                Toggle(rootRow.Toggle);
                Check(rootRow.Toggle.IsChecked == true && !root.IsBodyExpanded,
                    "root did not expand locally in popup before recycling check");

                var mineShortRow = RowOf(mineShort);
                var mineLongRow = RowOf(mineLong);
                Until(() => mineLongRow.Toggle.IsVisible);
                Check(popupList.ItemContainerGenerator.ContainerFromItem(root) is null
                    && popupList.ItemContainerGenerator.ContainerFromItem(exactTen) is null
                    && popupList.ItemContainerGenerator.ContainerFromItem(elevenWithAttachments) is null,
                    "scroll recycling check did not virtualize top containers off-screen");
                Check(!mineShortRow.Toggle.IsVisible && VisibleHeight(mineShortRow.Viewport, mineShortRow.Body) >= mineShortRow.Body.ActualHeight - 1,
                    "short user bubble inherited fold toggle after container recycling");
                Check(!mineLong.IsBodyExpanded && mineLongRow.Toggle.IsChecked == false
                    && Equals(mineLongRow.Toggle.Content, Loc.T("Chat.Thread.ExpandAll"))
                    && VisibleHeight(mineLongRow.Viewport, mineLongRow.Body) < mineLongRow.Body.ActualHeight - 1,
                    "12-line user reply did not fold cleanly after container recycling");

                // Check scrollbar clearance for user short bubble, time, long bubble and attachments at wide width.
                mineShortRow = RowOf(mineShort);
                var mineShortTime = Program.Descendants<TextBlock>(mineShortRow.Row).Single(t => t.Name == "MineTime");
                AssertClearOfScrollBar(mineShortRow.Bubble, "wide user short bubble");
                AssertClearOfScrollBar(mineShortTime, "wide user short time");

                mineLongRow = RowOf(mineLong);
                var mineLongTime = Program.Descendants<TextBlock>(mineLongRow.Row).Single(t => t.Name == "MineTime");
                var mineWebGallery = Program.Descendants<AttachmentGallery>(mineLongRow.Row)
                    .Single(g => g.IsVisible && !Program.Descendants<AttachmentGallery>(mineLongRow.Bubble).Contains(g));
                AssertClearOfScrollBar(mineLongRow.Bubble, "wide user long bubble");
                AssertClearOfScrollBar(mineLongTime, "wide user long time");
                AssertClearOfScrollBar(mineWebGallery, "wide user HTML card");

                // Also expand a non-root reply locally before scrolling back to top so both ends verify recycling.
                Toggle(mineLongRow.Toggle);
                Check(mineLongRow.Toggle.IsChecked == true && !mineLong.IsBodyExpanded
                    && double.IsPositiveInfinity(mineLongRow.Viewport.MaxHeight),
                    "12-line user reply did not expand locally in popup before return scroll");

                // Scroll back to top: expanded root, unfolded 10-line, collapsed 11-line must all restore accurately while main chat stays collapsed.
                rootRow = RowOf(root);
                Until(() => rootRow.Toggle.IsVisible && rootRow.Toggle.IsChecked == true);
                Check(!root.IsBodyExpanded && mainRootRow.Toggle.IsChecked == false
                    && double.IsPositiveInfinity(rootRow.Viewport.MaxHeight)
                    && VisibleHeight(rootRow.Viewport, rootRow.Body) >= rootRow.Body.ActualHeight - 1,
                    "expanded root lost its popup-local expanded state or leaked to main chat after scroll recycling");
                tenRow = RowOf(exactTen);
                Check(!tenRow.Toggle.IsVisible, "10-line reply gained a toggle after scroll recycling");
                elevenRow = RowOf(elevenWithAttachments);
                Until(() => elevenRow.Toggle.IsVisible);
                Check(!elevenWithAttachments.IsBodyExpanded && elevenRow.Toggle.IsChecked == false
                    && VisibleHeight(elevenRow.Viewport, elevenRow.Body) < elevenRow.Body.ActualHeight - 1,
                    "11-line reply lost its collapsed state after scroll recycling");

                // Scroll back to bottom: locally expanded mineLong must restore expanded without mutating mineLong.IsBodyExpanded.
                mineLongRow = RowOf(mineLong);
                Until(() => mineLongRow.Toggle.IsVisible && mineLongRow.Toggle.IsChecked == true);
                Check(!mineLong.IsBodyExpanded && double.IsPositiveInfinity(mineLongRow.Viewport.MaxHeight)
                    && VisibleHeight(mineLongRow.Viewport, mineLongRow.Body) >= mineLongRow.Body.ActualHeight - 1,
                    "expanded user reply lost its popup-local expanded state after scroll recycling");

                // 6. Narrow window (440 DIP): reopen resets popup-local state (mineLong starts folded again),
                //    and user short bubble ("可以"), time, long bubble & attachments stay clear of scrollbar.
                ClosePopup();
                window.Width = 440;
                window.UpdateLayout();
                Drain();
                OpenPopup();

                mineShortRow = RowOf(mineShort);
                mineShortTime = Program.Descendants<TextBlock>(mineShortRow.Row).Single(t => t.Name == "MineTime");
                AssertClearOfScrollBar(mineShortRow.Bubble, "narrow user short bubble");
                AssertClearOfScrollBar(mineShortTime, "narrow user short time");

                mineLongRow = RowOf(mineLong);
                Until(() => mineLongRow.Toggle.IsVisible);
                Check(!mineLong.IsBodyExpanded && mineLongRow.Toggle.IsChecked == false
                    && VisibleHeight(mineLongRow.Viewport, mineLongRow.Body) < mineLongRow.Body.ActualHeight - 1,
                    "reopened popup did not reset popup-local expanded state on user reply");
                mineLongTime = Program.Descendants<TextBlock>(mineLongRow.Row).Single(t => t.Name == "MineTime");
                var mineBubbleGallery = Program.Descendants<AttachmentGallery>(mineLongRow.Bubble).Single(g => g.IsVisible);
                mineWebGallery = Program.Descendants<AttachmentGallery>(mineLongRow.Row)
                    .Single(g => g.IsVisible && !ReferenceEquals(g, mineBubbleGallery));
                AssertClearOfScrollBar(mineLongRow.Bubble, "narrow user long bubble (collapsed)");
                AssertClearOfScrollBar(mineLongTime, "narrow user long time");
                AssertClearOfScrollBar(mineBubbleGallery, "narrow user bubble attachments");
                AssertClearOfScrollBar(mineWebGallery, "narrow user HTML card");
                Save(panel, output, "replies-fold-narrow-scrollbar.png");

                Toggle(mineLongRow.Toggle);
                Check(mineLongRow.Toggle.IsChecked == true && !mineLong.IsBodyExpanded
                    && double.IsPositiveInfinity(mineLongRow.Viewport.MaxHeight),
                    "narrow user long bubble failed to expand locally");
                AssertClearOfScrollBar(mineLongRow.Bubble, "narrow user long bubble (expanded)");

                elevenRow = RowOf(elevenWithAttachments);
                Until(() => elevenRow.Toggle.IsVisible);
                bubbleGallery = Program.Descendants<AttachmentGallery>(elevenRow.Bubble).Single(g => g.IsVisible);
                webGallery = Program.Descendants<AttachmentGallery>(elevenRow.Row)
                    .Single(g => g.IsVisible && !ReferenceEquals(g, bubbleGallery));
                AssertClearOfScrollBar(elevenRow.Bubble, "narrow friend long bubble");
                AssertClearOfScrollBar(bubbleGallery, "narrow friend bubble attachments");
                AssertClearOfScrollBar(webGallery, "narrow friend HTML card");

                ClosePopup();
                Console.WriteLine("PASS: reply popup bidirectional expand isolation (main <-> popup, reopen reset, global PreviewLines), 10/11-line fold, natural-wrap resize, scroll recycling, clickable folded attachments, and wide/narrow scrollbar clearance");
            }
            finally
            {
                WebPreviewWindow.CloseAll();
                window.Close();
            }
        }
        finally
        {
            MessageBodyFold.PreviewLines = prevPreviewLines;
            WebPreviewWindow.CloseAll();
            WebCardPreviewRenderer.ResetForTests();
            Drain();
            ShellLayoutStore.Shared = previousLayout;
            WebArtifactPackage.PreviewCacheRootOverride = prevPreviewCache;
            WebCardPreviewRenderer.RendererOverride = prevCardRenderer;
            WebPreviewLauncher.Override = prevWebLauncher;
            WorkspaceIndex.OpenWithDefaultAppOverride = prevOpenDefault;
            try { folder.Delete(recursive: true); } catch (IOException) { }
            try { layout.Delete(recursive: true); } catch (IOException) { }
        }
    }

    private static void CheckPositionPersistence(MemberViewModel friend)
    {
        // Pure clamping and high-DPI auto-placement boundary checks.
        var leftMonitor = new Rect(-1920, 0, 1920, 1040);
        var preservedLeft = ReplyThreadPopupHost.ClampOriginToWorkArea(new Point(-1200, 180), new Size(560, 620), leftMonitor);
        Check(preservedLeft == new Point(-1200, 180),
            $"negative-coordinate secondary monitor origin should be preserved, got {preservedLeft}");
        var taskbarTopLeft = new Rect(80, 60, 1840, 1020);
        var clampedTaskbar = ReplyThreadPopupHost.ClampOriginToWorkArea(new Point(0, 0), new Size(560, 620), taskbarTopLeft);
        Check(clampedTaskbar == new Point(80, 60),
            $"origin under top/left taskbar should clamp to work area origin, got {clampedTaskbar}");
        var shrunkWork = new Rect(100, 80, 320, 240);
        var clampedOversized = ReplyThreadPopupHost.ClampOriginToWorkArea(new Point(600, 500), new Size(560, 620), shrunkWork);
        Check(clampedOversized == new Point(100, 80),
            $"popup larger than shrunk work area must pin title bar to work area top-left, got {clampedOversized}");
        var dpi150 = new DpiScale(1.5, 1.5);
        var placed150 = ReplyThreadPopupHost.Place(new Size(600, 500), new Size(1500, 1200), new Rect(120, 200, 80, 24), dpi150);
        Check(Math.Abs(placed150[0].Point.X - (120 * 1.5 - 32 * 1.5)) < 0.5
            && Math.Abs(placed150[0].Point.Y - ((200 + 24) * 1.5 + 6 * 1.5)) < 0.5
            && Math.Abs(placed150[1].Point.Y - (200 * 1.5 - 500 - 6 * 1.5)) < 0.5,
            $"auto-placement did not scale entry coordinates cleanly at 150% DPI: below={placed150[0].Point}, above={placed150[1].Point}");

        var layout = Directory.CreateTempSubdirectory("ReplyPositionLayout-");
        var previousLayout = ShellLayoutStore.Shared;
        try
        {
            var layoutFile = Path.Combine(layout.FullName, ShellLayoutStore.FileName);

            // 1. Legacy size-only config compatibility: preserves width/height, leaves position null, auto-places without saving position.
            File.WriteAllText(layoutFile,
                """{"right_panel_visible":true,"reply_thread_popup_width":508,"reply_thread_popup_height":532}""",
                Encoding.UTF8);
            var store = ShellLayoutStore.Shared = new ShellLayoutStore(layout.FullName);
            Check(store.ReplyThreadPopupSize == (508d, 532d) && store.ReplyThreadPopupPosition is null,
                "legacy size-only layout file should preserve size and leave position unset");

            var channel = new Channel();
            var group = new GroupViewModel("浮窗位置记忆检查", "", [Colors.Teal], [friend], channel) { FlatMessageTimeline = true };
            var now = DateTimeOffset.Now.AddMinutes(-10);
            var root1 = new MessageItemViewModel(friend, "主楼一：验证默认入口定位与拖动保存。", now)
                { MessageId = Guid.NewGuid(), SupportsReply = true, ReplyCount = 1 };
            var reply1 = new MessageItemViewModel(friend, "主楼一的回复。", now.AddSeconds(10))
                { MessageId = Guid.NewGuid(), ParentMessageId = root1.MessageId, ReplyToMessageId = root1.MessageId, ChatRoot = root1 };
            var spacer = new MessageItemViewModel(friend, "中间分隔消息，拉开两条主楼入口位置。", now.AddSeconds(20))
                { MessageId = Guid.NewGuid() };
            var root2 = new MessageItemViewModel(friend, "主楼二：验证换主楼沿用位置记忆。", now.AddSeconds(30))
                { MessageId = Guid.NewGuid(), SupportsReply = true, ReplyCount = 1 };
            var reply2 = new MessageItemViewModel(friend, "主楼二的回复。", now.AddSeconds(40))
                { MessageId = Guid.NewGuid(), ParentMessageId = root2.MessageId, ReplyToMessageId = root2.MessageId, ChatRoot = root2 };
            foreach (var item in new[] { root1, spacer, root2 }) group.Append(item);

            var topic1 = new ThreadViewModel(root1, group.Name, channel, _ => []) { IsLoading = false };
            topic1.Append(reply1);
            var topic2 = new ThreadViewModel(root2, group.Name, channel, _ => []) { IsLoading = false };
            topic2.Append(reply2);
            group.ThreadOpener = msg =>
            {
                group.Thread = msg.MessageId == root1.MessageId ? topic1 : topic2;
                return Task.CompletedTask;
            };

            static Point ViewOrigin(FrameworkElement panel) => FindPopupView(panel).PointToScreen(new Point());
            static Size ViewPhysicalSize(FrameworkElement panel)
            {
                var view = FindPopupView(panel);
                var topLeft = view.PointToScreen(new Point());
                var span = view.PointToScreen(new Point(view.ActualWidth, view.ActualHeight)) - topLeft;
                return new Size(span.X, span.Y);
            }
            static void AssertPointNear(Point actual, Point expected, string message) =>
                Check(Math.Abs(actual.X - expected.X) <= 2.5 && Math.Abs(actual.Y - expected.Y) <= 2.5,
                    $"{message}: actual=({actual.X:F1},{actual.Y:F1}), expected=({expected.X:F1},{expected.Y:F1})");

            Window CreateHostWindow(double left, double top, out ChatView chatView)
            {
                chatView = new ChatView { DataContext = new ChatFixture(group) };
                chatView.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
                var win = new Window
                {
                    Content = chatView,
                    Width = 860,
                    Height = 720,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = left,
                    Top = top,
                    ShowInTaskbar = false
                };
                win.Show();
                win.Activate();
                ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chatView.FindName("MessageHistory"));
                return win;
            }

            Button EntryFor(ChatView chatView, MessageItemViewModel root) =>
                Program.Descendants<Button>(chatView)
                    .First(b => b.Name == "ReplyThreadEntry" && b.IsVisible && ReferenceEquals(b.DataContext, root));

            void ClosePopup(FrameworkElement panel)
            {
                Click(Program.Descendants<Button>(panel).Single(b => b.Name == "ReplyThreadPopupClose"));
                Until(() => PopupView() is null);
            }

            FrameworkElement WaitPopupFor(MessageItemViewModel expectedRoot)
            {
                FrameworkElement? found = null;
                Until(() =>
                {
                    found = PresentationSource.CurrentSources.OfType<HwndSource>()
                        .Where(s => !s.IsDisposed && s.RootVisual is not null)
                        .SelectMany(s => Program.Descendants<FrameworkElement>(s.RootVisual))
                        .FirstOrDefault(e => e.Name == "ReplyThreadPopup" && e.IsVisible && e.ActualWidth > 0
                            && FindPopup(e).IsOpen
                            && ReferenceEquals(FindPopupView(e).RootMessage, expectedRoot));
                    return found is not null;
                });
                Drain();
                return found!;
            }

            var workDip = SystemParameters.WorkArea;
            var initialWinLeft = Math.Max(workDip.Left + 24, workDip.Left + Math.Min(60, Math.Max(0, workDip.Width - 960)));
            var initialWinTop = Math.Max(workDip.Top + 24, workDip.Top + Math.Min(40, Math.Max(0, workDip.Height - 780)));
            var window = CreateHostWindow(initialWinLeft, initialWinTop, out var chat);
            Point draggedOrigin;
            Size savedSizeAfterBottomRight;
            Point topLeftResizedOrigin;
            Size topLeftResizedCard;
            Rect monitorWork;
            try
            {
                // Auto-open on root1 restores legacy size (508x532) without writing any saved position.
                Click(EntryFor(chat, root1));
                var panel = WaitPopupFor(root1);
                Check(Math.Abs(panel.ActualWidth - 508) < 2 && Math.Abs(panel.ActualHeight - 532) < 2,
                    $"legacy size not restored on first open: {panel.ActualWidth:F1}x{panel.ActualHeight:F1}");
                Check(store.ReplyThreadPopupPosition is null, "auto-placement on root1 unexpectedly persisted a position");

                // Switching to root2 while no position is saved still auto-places and never saves position.
                Click(EntryFor(chat, root2));
                panel = WaitPopupFor(root2);
                Check(store.ReplyThreadPopupPosition is null, "auto-placement on root2 unexpectedly persisted a position");

                // Resizing BottomRight only (TopLeft unchanged) saves size only, leaving position unset!
                var edges = Program.Descendants<PopupResizeEdges>(panel).Single();
                var dpi = VisualTreeHelper.GetDpi(panel);
                var brCorner = panel.PointToScreen(new Point(panel.ActualWidth, panel.ActualHeight));
                edges.BeginResize("BottomRight", brCorner);
                edges.ResizeTo(brCorner - new Vector(20 * dpi.DpiScaleX, 24 * dpi.DpiScaleY));
                edges.CompleteResize();
                Drain();
                store.WaitForPendingSavesAsync().GetAwaiter().GetResult();
                savedSizeAfterBottomRight = new Size(panel.ActualWidth, panel.ActualHeight);
                Check(Math.Abs(savedSizeAfterBottomRight.Width - 488) < 2 && Math.Abs(savedSizeAfterBottomRight.Height - 508) < 2,
                    $"BottomRight resize did not apply expected size: {savedSizeAfterBottomRight}");
                Check(store.ReplyThreadPopupPosition is null && store.Load().ReplyThreadPopupLeft is null && store.Load().ReplyThreadPopupTop is null,
                    "BottomRight resize without moving TopLeft unexpectedly persisted a position");

                // 2. Title-bar click (zero drag) and canceled drag do NOT save position; completed drag saves only on release.
                var view = FindPopupView(panel);
                var startOrigin = ViewOrigin(panel);
                var span = ViewPhysicalSize(panel);
                monitorWork = ReplyThreadPopupHost.ResolveWorkArea(new Rect(startOrigin, span), view);
                var dragStartPtr = new Point(startOrigin.X + 40, startOrigin.Y + 20);
                view.BeginMove(dragStartPtr);
                view.CompleteMove();
                Drain();
                Check(store.ReplyThreadPopupPosition is null, "zero-distance click on MoveHandle persisted a position");

                var dx = startOrigin.X + 76 + span.Width <= monitorWork.Right ? 76.0 : -76.0;
                var dy = startOrigin.Y + 48 + span.Height <= monitorWork.Bottom ? 48.0 : -48.0;
                view.BeginMove(dragStartPtr);
                view.MoveToPointer(new Point(dragStartPtr.X + dx, dragStartPtr.Y + dy));
                Drain();
                Check(store.ReplyThreadPopupPosition is null, "moving MoveHandle wrote position before drag release");
                view.CompleteMove(canceled: true);
                Drain();
                AssertPointNear(ViewOrigin(panel), startOrigin, "canceled drag did not restore start origin");
                Check(store.ReplyThreadPopupPosition is null, "canceled drag persisted a position");

                // A quick release can reach Thumb as a final MouseMove with the left button up.
                // Thumb releases capture and reports cancellation before MouseLeftButtonUp.
                var handle = view.MoveHandle;
                handle.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
                Check(handle.IsDragging && handle.IsMouseCaptured, "reply title did not capture the mouse");
                // Use the fixture monitor even if the physical mouse is on another screen.
                view.BeginMove(dragStartPtr);
                view.MoveToPointer(dragStartPtr + new Vector(dx, dy));
                Check(store.ReplyThreadPopupPosition is null, "drag wrote position before release");
                handle.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
                    { RoutedEvent = Mouse.MouseMoveEvent });
                Drain();
                Check(!handle.IsDragging && !view.IsInteracting, "fast release left the title dragging");
                AssertPointNear(ViewOrigin(panel), startOrigin + new Vector(dx, dy), "fast release rolled back the title drag");
                Check(store.ReplyThreadPopupPosition is { } released
                    && Math.Abs(released.Left - startOrigin.X - dx) <= 2.5
                    && Math.Abs(released.Top - startOrigin.Y - dy) <= 2.5, "fast release did not save the dropped position");

                // A normal release may be the first report of the final screen displacement.
                view.BeginMove(dragStartPtr + new Vector(dx, dy));
                handle.RaiseEvent(new DragCompletedEventArgs(-dx / 2, -dy / 2, false));
                Drain();
                store.WaitForPendingSavesAsync().GetAwaiter().GetResult();
                draggedOrigin = ViewOrigin(panel);
                AssertPointNear(draggedOrigin, startOrigin + new Vector(dx / 2, dy / 2),
                    "completed title drag did not move popup to expected screen origin");
                Check(store.ReplyThreadPopupPosition is { } savedPos
                    && Math.Abs(savedPos.Left - draggedOrigin.X) <= 2.5
                    && Math.Abs(savedPos.Top - draggedOrigin.Y) <= 2.5,
                    $"saved position did not match dragged origin: saved={store.ReplyThreadPopupPosition}, actual={draggedOrigin}");
                var persistedAfterDrag = store.Load();
                Check(persistedAfterDrag.ReplyThreadPopupWidth is > 0 && persistedAfterDrag.ReplyThreadPopupHeight is > 0
                    && persistedAfterDrag.ReplyThreadPopupLeft is not null && persistedAfterDrag.ReplyThreadPopupTop is not null,
                    "saving position did not persist alongside existing size");

                // 3. Reopen same root, switch to different root, and move main window (both closed and open).
                ClosePopup(panel);
                Click(EntryFor(chat, root2));
                panel = WaitPopupFor(root2);
                AssertPointNear(ViewOrigin(panel), draggedOrigin, "reopening same root did not restore dragged position");

                Click(EntryFor(chat, root1));
                panel = WaitPopupFor(root1);
                AssertPointNear(ViewOrigin(panel), draggedOrigin, "switching to another root did not reuse dragged position");

                // Move main window while popup is open: popup keeps its pinned screen position.
                var shiftX = window.Left + 80 + window.Width <= workDip.Right ? 80.0 : -80.0;
                var shiftY = window.Top + 40 + window.Height <= workDip.Bottom ? 40.0 : -40.0;
                window.Left += shiftX;
                window.Top += shiftY;
                Drain();
                AssertPointNear(ViewOrigin(panel), draggedOrigin, "moving host window while popup was open drifted popup position");

                // Close and reopen after host window moved: popup STILL restores saved screen position without drifting.
                ClosePopup(panel);
                Click(EntryFor(chat, root1));
                panel = WaitPopupFor(root1);
                AssertPointNear(ViewOrigin(panel), draggedOrigin, "reopening after host window moved did not keep saved screen position");

                // 4. TopLeft edge resize updates BOTH size and saved position; subsequent BottomRight keeps the new position.
                edges = Program.Descendants<PopupResizeEdges>(panel).Single();
                dpi = VisualTreeHelper.GetDpi(panel);
                var tlCorner = panel.PointToScreen(new Point(0, 0));
                edges.BeginResize("TopLeft", tlCorner);
                edges.ResizeTo(tlCorner + new Vector(36 * dpi.DpiScaleX, 28 * dpi.DpiScaleY));
                edges.CompleteResize();
                Drain();
                store.WaitForPendingSavesAsync().GetAwaiter().GetResult();
                topLeftResizedOrigin = ViewOrigin(panel);
                topLeftResizedCard = new Size(panel.ActualWidth, panel.ActualHeight);
                AssertPointNear(topLeftResizedOrigin,
                    new Point(draggedOrigin.X + 36 * dpi.DpiScaleX, draggedOrigin.Y + 28 * dpi.DpiScaleY),
                    "TopLeft resize did not shift origin as expected");
                Check(store.ReplyThreadPopupPosition is { } afterTl
                    && Math.Abs(afterTl.Left - topLeftResizedOrigin.X) <= 2.5
                    && Math.Abs(afterTl.Top - topLeftResizedOrigin.Y) <= 2.5,
                    $"TopLeft resize did not update saved position: saved={store.ReplyThreadPopupPosition}, actual={topLeftResizedOrigin}");

                ClosePopup(panel);
                Click(EntryFor(chat, root2));
                panel = WaitPopupFor(root2);
                AssertPointNear(ViewOrigin(panel), topLeftResizedOrigin, "reopening after TopLeft resize did not restore updated origin");
                Check(Math.Abs(panel.ActualWidth - topLeftResizedCard.Width) < 2
                    && Math.Abs(panel.ActualHeight - topLeftResizedCard.Height) < 2,
                    $"reopening after TopLeft resize did not restore updated size: {panel.ActualWidth:F1}x{panel.ActualHeight:F1} vs {topLeftResizedCard}");

                // Subsequent BottomRight resize updates size only and keeps the TopLeft origin intact.
                edges = Program.Descendants<PopupResizeEdges>(panel).Single();
                brCorner = panel.PointToScreen(new Point(panel.ActualWidth, panel.ActualHeight));
                edges.BeginResize("BottomRight", brCorner);
                edges.ResizeTo(brCorner + new Vector(18 * dpi.DpiScaleX, 14 * dpi.DpiScaleY));
                edges.CompleteResize();
                Drain();
                store.WaitForPendingSavesAsync().GetAwaiter().GetResult();
                topLeftResizedCard = new Size(panel.ActualWidth, panel.ActualHeight);
                Check(store.ReplyThreadPopupPosition is { } afterBr
                    && Math.Abs(afterBr.Left - topLeftResizedOrigin.X) <= 2.5
                    && Math.Abs(afterBr.Top - topLeftResizedOrigin.Y) <= 2.5,
                    "BottomRight resize disturbed previously saved TopLeft position");
                ClosePopup(panel);
            }
            finally
            {
                window.Close();
                Drain();
            }

            // 5. Simulated client restart: fresh ShellLayoutStore + fresh Window at another location restores persisted size & position.
            store = ShellLayoutStore.Shared = new ShellLayoutStore(layout.FullName);
            var restarted = CreateHostWindow(initialWinLeft + 16, initialWinTop + 16, out var restartedChat);
            try
            {
                Click(EntryFor(restartedChat, root1));
                var panel = WaitPopupFor(root1);
                AssertPointNear(ViewOrigin(panel), topLeftResizedOrigin, "restarted client did not restore saved popup position");
                Check(Math.Abs(panel.ActualWidth - topLeftResizedCard.Width) < 2
                    && Math.Abs(panel.ActualHeight - topLeftResizedCard.Height) < 2,
                    $"restarted client did not restore saved popup size: {panel.ActualWidth:F1}x{panel.ActualHeight:F1} vs {topLeftResizedCard}");
                ClosePopup(panel);

                // 6. Off-screen saved positions (simulating disconnected monitor / shrunk screen work area) clamp back into visible work area
                //    WITHOUT overwriting the saved preference.
                foreach (var (label, offLeft, offTop) in new[]
                {
                    ("far bottom-right", monitorWork.Right + 600, monitorWork.Bottom + 500),
                    ("far top-left", monitorWork.Left - 900, monitorWork.Top - 700)
                })
                {
                    store.SaveReplyThreadPopupPositionAsync(offLeft, offTop).GetAwaiter().GetResult();
                    store = ShellLayoutStore.Shared = new ShellLayoutStore(layout.FullName);
                    Click(EntryFor(restartedChat, root1));
                    panel = WaitPopupFor(root1);
                    var clampedOrigin = ViewOrigin(panel);
                    var clampedSize = ViewPhysicalSize(panel);
                    var actualWork = ReplyThreadPopupHost.ResolveWorkArea(new Rect(clampedOrigin, clampedSize), FindPopupView(panel));
                    Check(clampedOrigin.X >= actualWork.Left - 1.5 && clampedOrigin.Y >= actualWork.Top - 1.5
                        && clampedOrigin.X <= Math.Max(actualWork.Left, actualWork.Right - clampedSize.Width) + 1.5
                        && clampedOrigin.Y <= Math.Max(actualWork.Top, actualWork.Bottom - clampedSize.Height) + 1.5,
                        $"{label} saved position was not clamped into visible work area: origin={clampedOrigin}, size={clampedSize}, work={actualWork}");
                    ClosePopup(panel);
                    store.WaitForPendingSavesAsync().GetAwaiter().GetResult();
                    var reloaded = store.Load();
                    Check(reloaded.ReplyThreadPopupLeft == offLeft && reloaded.ReplyThreadPopupTop == offTop,
                        $"{label} automatic clamping overwrote saved user position");
                }

                // 7. Partial position JSON (missing top) degrades safely to null & auto-placement without throwing.
                File.WriteAllText(layoutFile,
                    """{"reply_thread_popup_width":492,"reply_thread_popup_height":516,"reply_thread_popup_left":320}""",
                    Encoding.UTF8);
                store = ShellLayoutStore.Shared = new ShellLayoutStore(layout.FullName);
                Check(store.ReplyThreadPopupSize == (492d, 516d) && store.ReplyThreadPopupPosition is null,
                    "partial position JSON should fall back to unset position while keeping size");
                Click(EntryFor(restartedChat, root2));
                panel = WaitPopupFor(root2);
                Check(Math.Abs(panel.ActualWidth - 492) < 2 && Math.Abs(panel.ActualHeight - 516) < 2
                    && store.ReplyThreadPopupPosition is null,
                    "partial position JSON failed to restore size or unexpectedly wrote a position");
                ClosePopup(panel);
            }
            finally
            {
                restarted.Close();
                Drain();
            }

            Console.WriteLine("PASS: reply popup position persistence (legacy size-only compat, drag commit/cancel, TopLeft vs BottomRight resize, root switch, host move, restart restore, off-screen clamping & DPI)");
        }
        finally
        {
            ShellLayoutStore.Shared = previousLayout;
            try { layout.Delete(recursive: true); } catch (IOException) { }
        }
    }

    private static void Toggle(ToggleButton toggle)
    {
        Check(toggle.IsEnabled && toggle.IsVisible, "toggle disabled or hidden: " + toggle.Name);
        ((IToggleProvider)new ToggleButtonAutomationPeer(toggle).GetPattern(PatternInterface.Toggle)!).Toggle();
        Drain();
    }

    private static void CheckReadOnlyBody(FrameworkElement panel, GroupViewModel group)
    {
        var bodies = Program.Descendants<SelectableMessage>(panel).Where(body => body.Name == "BodyText").ToList();
        Check(bodies.Count > 0 && bodies.All(body => body.IsReadOnly), "reply body is not read-only");
        Check(!ContextMenuService.GetIsEnabled(panel), "reply popup root re-enabled message context menus");
        Check(!Program.Descendants<Button>(panel).Any(b => b.IsVisible && b.Name == "ReplyThreadPopupReply")
            && !Program.Descendants<TextBox>(panel).Any(box => box.IsVisible && !box.IsReadOnly)
            && !Program.Descendants<FrameworkElement>(panel).Any(e => e.ContextMenu?.Items.OfType<MenuItem>()
                .Any(mi => mi.Command == group.ReplyCommand) == true), "the read-only preview exposes a message action");
    }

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

    private static void Invoke(Button button)
    {
        Check(button.IsEnabled && button.IsVisible, "button disabled or hidden: " + button.Name);
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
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
