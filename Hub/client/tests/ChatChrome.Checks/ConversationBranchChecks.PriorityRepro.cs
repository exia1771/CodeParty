using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;

internal static partial class ConversationBranchChecks
{
    public static void RunPriorityRepro()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var previousReduced = Motion.IsReduced;
        Motion.SetUserReduced(false);
        var tempDir = Path.Combine(Path.GetTempPath(), "HarnessHub-prio-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            VerifyPopOutLoadingCoverWithoutResize(tempDir);
            VerifyScrolledUpSendMainAndPopOut(tempDir);
            VerifyFlatReplySendScrollAndAsyncOpen();
            VerifyRevealExitsCoverWhenBoundAfterEndNudgeLimit();
            Console.WriteLine("PASS: priority pop-out loading cover and scrolled-up/flat-reply send regressions");
        }
        finally
        {
            Motion.SetUserReduced(previousReduced);
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void VerifyRevealExitsCoverWhenBoundAfterEndNudgeLimit()
    {
        var member = new HarnessHub.Client.ViewModels.Members.MemberViewModel("小岚", "developer", Colors.CadetBlue, Colors.SteelBlue, HarnessHub.Client.ViewModels.Members.Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid()
        };
        var group = new GroupViewModel("终点偏差兜底测试群", "长历史", [Colors.CadetBlue, Colors.SteelBlue], [member], new Channel());
        for (var i = 0; i < 45; i++)
        {
            group.Append(new MessageItemViewModel(i % 2 == 0 ? null : member, $"终点重试边界验证消息 #{i + 1}：检验布局与绑定完成后遮罩必退出。", DateTimeOffset.UtcNow.AddMinutes(-45 + i)));
        }

        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window
        {
            Content = chat,
            Width = 760,
            Height = 560,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = "Reveal nudge limit fallback check"
        };
        var host = (ChatHistoryHost)chat.FindName("MessageHistory");

        // Hold any auto-scroll 24px above bottom so every ScrollToEnd nudge still leaves >1px offset,
        // verifying that bound + measured/arranged history exits IsPreparing cleanly after max nudges.
        var holdOffset = true;
        ScrollViewer? attached = null;
        void OnAnyScroll(object sender, ScrollChangedEventArgs e)
        {
            if (holdOffset && sender is ScrollViewer sv && sv.ScrollableHeight > 40 && sv.ScrollableHeight - sv.VerticalOffset <= 2)
                sv.ScrollToVerticalOffset(sv.ScrollableHeight - 24);
        }

        window.Show();
        try
        {
            WaitFor(() =>
            {
                if (attached is null && host.ActiveList is { } list && Descendants<ScrollViewer>(list).FirstOrDefault() is { } sv)
                {
                    attached = sv;
                    sv.ScrollChanged += OnAnyScroll;
                    if (sv.ScrollableHeight > 40) sv.ScrollToVerticalOffset(sv.ScrollableHeight - 24);
                }
                return !host.IsPreparing;
            }, "bound and laid-out history exiting preparing cover after end-nudge limit", 8000);
            Assert(!host.IsPreparing && host.ActiveList is { Items.Count: 45 }, "history remained stuck under loading cover");
        }
        finally
        {
            holdOffset = false;
            if (attached is not null) attached.ScrollChanged -= OnAnyScroll;
            window.Close();
        }
    }

    private static void VerifyPopOutLoadingCoverWithoutResize(string tempDir)
    {
        using var hub = new BranchHub();
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        hub.Messages[hub.B1].Clear();
        hub.Messages[hub.B2].Clear();
        var bigMd = string.Join("\n\n", Enumerable.Range(1, 28).Select(n =>
            $"### Long Section {n}\n\nDetailed markdown content {n} over progressive render threshold.\n\n```csharp\nvar value{n} = {n} * 2;\n```"));
        for (var i = 0; i < 40; i++)
        {
            var id = Guid.NewGuid();
            var body = i >= 35 ? $"## 重型消息 #{i}\n\n{bigMd}" : $"历史消息 #{i}";
            hub.Messages[hub.B1].Add(new MessageView
            {
                MessageId = id, ProjectId = hub.ProjectId, ThreadId = id,
                AuthorPrincipalId = i % 2 == 0 ? "fixed-user" : string.Empty,
                AuthorAgentId = i % 2 == 0 ? null : hub.Agent("小岚"),
                Body = body, Kind = "text", Mentions = [],
                CreatedAt = at.AddMinutes(i), BranchId = hub.B1
            });
        }
        hub.Messages[hub.B2].AddRange(hub.Messages[hub.B1].Select(m => m with { BranchId = hub.B2 }));

        var queries = WrapBranchQueries(hub, "UI 增强 v8", delayMs: 60);

        var model = new MainWindowViewModel(new WindowInfo(), queries, hub.Commands, hub.Admin, hub.Events,
            new AvatarStore(Path.Combine(tempDir, "av-popout")));
        var main = new MainWindow(model) { Width = 1280, Height = 820, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            main.Show();
            WaitFor(() => !model.IsLoading && model.SelectedGroup is { IsHistoryLoading: false }, "main load");

            // 1) First pop-out of primary branch B1 (existing long >4k markdown history), window size untouched after Show.
            model.OpenBranchWindow(model.SelectedGroup!, hub.B1);
            var firstWindow = WaitForPopOutWindow(hub.B1);
            var w1 = firstWindow.ActualWidth;
            var h1 = firstWindow.ActualHeight;
            var host1 = (ChatHistoryHost)((ChatView)firstWindow.FindName("Chat")!).FindName("MessageHistory")!;
            WaitUntilPassive(() => !host1.IsPreparing, 4000, "B1 pop-out cover stuck without resize");
            AssertPopOutAtBottom(host1, firstWindow, w1, h1, "B1 first pop-out");

            // 2) Close and reopen same pop-out B1 without resizing.
            firstWindow.Close();
            WaitFor(() => !Application.Current.Windows.OfType<ChatWindow>().Any(), "close B1 pop-out");
            model.OpenBranchWindow(model.SelectedGroup!, hub.B1);
            var reopened = WaitForPopOutWindow(hub.B1);
            var wRe = reopened.ActualWidth;
            var hRe = reopened.ActualHeight;
            var hostReopened = (ChatHistoryHost)((ChatView)reopened.FindName("Chat")!).FindName("MessageHistory")!;
            WaitUntilPassive(() => !hostReopened.IsPreparing, 4000, "B1 reopened cover stuck without resize");
            AssertPopOutAtBottom(hostReopened, reopened, wRe, hRe, "B1 reopen");

            // 3) First pop-out of non-primary branch B2 + PrepareFor reset while already preparing.
            model.OpenBranchWindow(model.SelectedGroup!, hub.B2);
            var b2Window = WaitForPopOutWindow(hub.B2);
            var w2 = b2Window.ActualWidth;
            var h2 = b2Window.ActualHeight;
            var host2 = (ChatHistoryHost)((ChatView)b2Window.FindName("Chat")!).FindName("MessageHistory")!;
            host2.PrepareFor(b2Window.ViewModel.SelectedGroup);
            WaitUntilPassive(() => !host2.IsPreparing, 4000, "B2 pop-out cover stuck after PrepareFor");
            AssertPopOutAtBottom(host2, b2Window, w2, h2, "B2 pop-out");

            // 4) Empty branch pop-out without resize.
            hub.Messages[hub.B3] = [];
            model.OpenBranchWindow(model.SelectedGroup!, hub.B3);
            var emptyWindow = WaitForPopOutWindow(hub.B3);
            var hostEmpty = (ChatHistoryHost)((ChatView)emptyWindow.FindName("Chat")!).FindName("MessageHistory")!;
            WaitUntilPassive(() => !hostEmpty.IsPreparing, 4000, "empty branch pop-out cover stuck");

            foreach (var win in Application.Current.Windows.OfType<ChatWindow>().ToArray()) win.Close();
        }
        finally
        {
            main.Close();
            model.Shutdown();
        }
    }

    private static ChatWindow WaitForPopOutWindow(Guid branchId)
    {
        ChatWindow? match = null;
        WaitUntilPassive(() =>
        {
            match = Application.Current.Windows.OfType<ChatWindow>()
                .FirstOrDefault(w => w.ViewModel.SelectedGroup.PinnedBranchId == branchId && w.IsLoaded);
            return match is not null;
        }, 3000, "ChatWindow loaded");
        return match!;
    }

    private static void AssertPopOutAtBottom(ChatHistoryHost host, ChatWindow window, double w, double h, string label)
    {
        Assert(Math.Abs(window.ActualWidth - w) < 0.1 && Math.Abs(window.ActualHeight - h) < 0.1, $"{label} resized unexpectedly");
        var list = host.ActiveList ?? throw new InvalidOperationException($"{label}: no ActiveList");
        var viewer = Descendants<ScrollViewer>(list).First();
        var gap = viewer.ScrollableHeight - viewer.VerticalOffset;
        Assert(gap <= 1, $"{label}: not at bottom after reveal (gap={gap:F1})");
    }

    private static void VerifyScrolledUpSendMainAndPopOut(string tempDir)
    {
        using var hub = new BranchHub();
        var at = DateTimeOffset.UtcNow.AddHours(-3);
        hub.Messages[hub.B1].Clear();
        var bigMd = string.Join("\n\n", Enumerable.Range(1, 20).Select(n =>
            $"### Block {n}\n\nScrolled up test block {n}.\n\n```csharp\nreturn {n};\n```"));
        for (var i = 0; i < 65; i++)
        {
            var id = Guid.NewGuid();
            var body = i % 5 == 0 || i >= 58 ? $"## 长消息 #{i}\n\n{bigMd}" : $"普通消息 #{i}";
            hub.Messages[hub.B1].Add(new MessageView
            {
                MessageId = id, ProjectId = hub.ProjectId, ThreadId = id,
                AuthorPrincipalId = i % 2 == 0 ? "fixed-user" : string.Empty,
                AuthorAgentId = i % 2 == 0 ? null : hub.Agent("小岚"),
                Body = body, Kind = "text", Mentions = [],
                CreatedAt = at.AddMinutes(i), BranchId = hub.B1
            });
        }
        hub.Messages[hub.B2].AddRange(hub.Messages[hub.B1].Select(m => m with { BranchId = hub.B2 }));

        var queries = WrapBranchQueries(hub, "WheelThenSend", delayMs: 0);
        var model = new MainWindowViewModel(new WindowInfo(), queries, hub.Commands, hub.Admin, hub.Events,
            new AvatarStore(Path.Combine(tempDir, "av-send")));
        var main = new MainWindow(model) { Width = 1320, Height = 840, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            main.Show();
            WaitFor(() => !model.IsLoading && model.SelectedGroup is { IsHistoryLoading: false }, "main load");
            var chat = (ChatView)main.FindName("ChatView")!;
            var host = (ChatHistoryHost)chat.FindName("MessageHistory")!;
            WaitUntilPassive(() => !host.IsPreparing, 4000, "main ready");
            VerifyWindowSendFromTop(chat, host, model.SelectedGroup!, "MainWindow");

            model.OpenBranchWindow(model.SelectedGroup!, hub.B2);
            var pop = WaitForPopOutWindow(hub.B2);
            var popChat = (ChatView)pop.FindName("Chat")!;
            var popHost = (ChatHistoryHost)popChat.FindName("MessageHistory")!;
            WaitUntilPassive(() => !popHost.IsPreparing, 4000, "pop-out ready");
            VerifyWindowSendFromTop(popChat, popHost, pop.ViewModel.SelectedGroup!, "ChatWindow");
            pop.Close();
        }
        finally
        {
            main.Close();
            model.Shutdown();
        }
    }

    private static void VerifyWindowSendFromTop(ChatView chat, ChatHistoryHost host, GroupViewModel group, string label)
    {
        var list = host.ActiveList!;
        var viewer = Descendants<ScrollViewer>(list).First();
        var composer = (TextBox)chat.FindName("Composer")!;
        var sendButton = (Button)chat.FindName("SendButton")!;

        // 1) Signal user scroll gesture (PreviewKeyDown Home) before moving to top, then send via Composer Enter.
        ScrollToTopWithHomeKey(list, viewer, $"{label} scroll to top");
        composer.Text = $"{label} 顶部主楼输入框 Enter 发送";
        PressEnter(composer);
        WaitUntilPassive(() => viewer.ScrollableHeight > 0 && viewer.ScrollableHeight - viewer.VerticalOffset <= 1 && string.IsNullOrEmpty(composer.Text), 3000,
            $"{label} send via Composer Enter from top did not scroll to bottom");

        // 2) Signal MouseWheel up before moving offset, then invoke real SendButton UIA
        list.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, 120) { RoutedEvent = UIElement.PreviewMouseWheelEvent });
        viewer.ScrollToVerticalOffset(400);
        WaitUntilPassive(() => viewer.ScrollableHeight - viewer.VerticalOffset > 100, 1000, $"{label} wheel scroll above bottom");
        composer.Text = $"{label} 滚轮后点击 SendButton 发送";
        Drain();
        Invoke(sendButton);
        WaitUntilPassive(() => viewer.ScrollableHeight > 0 && viewer.ScrollableHeight - viewer.VerticalOffset <= 1 && string.IsNullOrEmpty(composer.Text), 3000,
            $"{label} send via SendButton UIA after wheel did not scroll to bottom");
    }

    private static void VerifyFlatReplySendScrollAndAsyncOpen()
    {
        var channel = new DelayMessageChannel(TimeSpan.FromMilliseconds(120));
        var group = new GroupViewModel("话题回复滚动验证", "固定测试", [Colors.Teal, Colors.CadetBlue], [], channel) { FlatMessageTimeline = true };
        var bigMd = string.Join("\n\n", Enumerable.Range(1, 12).Select(n => $"Paragraph {n} for long height."));
        var baseAt = DateTimeOffset.UtcNow.AddMinutes(-40);
        for (var i = 0; i < 40; i++)
        {
            group.Append(new MessageItemViewModel(null, $"主楼消息 #{i}\n\n{bigMd}", baseAt.AddMinutes(i)) { MessageId = Guid.NewGuid() });
        }
        var targetRoot = group.Items.OfType<MessageItemViewModel>().Last();
        var existing = new MessageItemViewModel(null, "已存在的扁平回复目标", targetRoot.CreatedAt.AddSeconds(1))
        {
            MessageId = Guid.NewGuid(),
            ParentMessageId = targetRoot.MessageId,
            ReplyToMessageId = targetRoot.MessageId,
            ChatRoot = targetRoot,
            ReplyToText = $"回复主楼：{targetRoot.PreviewLine}",
            SupportsReply = true
        };
        targetRoot.ReplyCount = 1;
        group.Append(existing);
        var openGate = new TaskCompletionSource();
        var opens = 0;
        group.ThreadOpener = _ => { opens++; return openGate.Task; };

        var vm = new SingleGroupChatHost(group);
        var view = new ChatView { DataContext = vm };
        var win = new Window { Content = view, Width = 1100, Height = 760, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            win.Show();
            var host = (ChatHistoryHost)view.FindName("MessageHistory")!;
            var composer = (TextBox)view.FindName("Composer")!;
            var sendButton = (Button)view.FindName("SendButton")!;
            WaitUntilPassive(() => !host.IsPreparing, 4000, "thread test host ready");
            var list = host.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();

            // A) Scroll to top and send via ReplyCommand + Enter. Sending must not wait for ThreadOpener
            //    or open a topic; the reply enters group.Items and the main timeline directly.
            ScrollToTopWithHomeKey(list, viewer, "scroll to top before flat reply");
            group.ReplyCommand.Execute(targetRoot);
            Assert(ReferenceEquals(group.ReplyTarget, targetRoot) && !targetRoot.IsThreadFolded,
                "ReplyCommand did not set the flat reply target or folded the root");
            composer.Text = "在异步打开话题未完成时按 Enter 发送的扁平回复";
            PressEnter(composer);
            WaitUntilPassive(() => channel.Sent.Count == 1, 3000, "flat reply A did not send while ThreadOpener stayed pending");
            var first = channel.Sent[0];
            Assert(first.Body.Contains("按 Enter 发送的扁平回复", StringComparison.Ordinal)
                && first.ParentMessageId == targetRoot.MessageId
                && first.ReplyToMessageId == targetRoot.MessageId && first.ChatRoot == targetRoot
                && group.Items.OfType<MessageItemViewModel>().Contains(first) && group.ChatItems.Contains(first)
                && opens == 0 && !targetRoot.IsThreadFolded && vm.NavigationRequests == 0,
                "flat reply A did not enter group.Items with root/target or opened a topic");
            WaitUntilPassive(() => first.MessageId is not null && viewer.VerticalOffset > 100, 4000,
                "flat reply A was not revealed in the main timeline");
            WaitUntilPassive(() => first.SendState == SendState.Received, 2000, "flat reply A did not confirm");

            // B) Reply to the confirmed flat reply via real SendButton UIA from the scrolled-up top.
            ScrollToTopWithHomeKey(list, viewer, "scroll to top before second flat reply");
            group.ReplyCommand.Execute(first);
            Assert(ReferenceEquals(group.ReplyTarget, first), "second flat reply lost its actual target");
            composer.Text = "已有扁平回复下点击 SendButton 的新回复";
            Drain();
            Invoke(sendButton);
            WaitUntilPassive(() => channel.Sent.Count == 2, 3000, "second flat reply was not sent via SendButton");
            var second = channel.Sent[1];
            Assert(second.ParentMessageId == targetRoot.MessageId && second.ReplyToMessageId == first.MessageId
                && second.ChatRoot == targetRoot && group.Items.OfType<MessageItemViewModel>().Contains(second)
                && group.ChatItems.Contains(second) && opens == 0 && !targetRoot.IsThreadFolded,
                "second flat reply lost its root/actual target or opened a topic");
            WaitUntilPassive(() => second.MessageId is not null && viewer.VerticalOffset > 100
                && list.ItemContainerGenerator.ContainerFromItem(second) is FrameworkElement { IsVisible: true }, 4000,
                "second flat reply did not reveal and scroll in the main timeline");
            WaitUntilPassive(() => second.SendState == SendState.Received, 2000, "second flat reply did not confirm");

            // C) Hold the acknowledgement, send from the bottom, scroll away, then release: the late
            //    ack must not pull the reader back or reshape the timeline.
            ChatScroll.ScrollToEnd(list);
            WaitUntilPassive(() => viewer.ScrollableHeight - viewer.VerticalOffset <= 1, 2000,
                "list not at bottom before gated flat reply");
            group.ReplyCommand.Execute(targetRoot);
            var pendingConfirm = new TaskCompletionSource<SendOutcome>();
            channel.NextGate = pendingConfirm.Task;
            composer.Text = "扁平回复确认前用户已滚走";
            PressEnter(composer);
            WaitUntilPassive(() => channel.Sent.Count == 3, 3000, "gated flat reply was not sent");
            var third = channel.Sent[2];
            WaitUntilPassive(() => group.Items.OfType<MessageItemViewModel>().Any(item => ReferenceEquals(item, third)), 2000,
                "gated flat reply not appended");
            Assert(third.SendState == SendState.Pending && third.ParentMessageId == targetRoot.MessageId
                && third.ReplyToMessageId == targetRoot.MessageId && third.ChatRoot == targetRoot
                && group.ChatItems.Contains(third) && !targetRoot.IsThreadFolded,
                "gated flat reply lost root/target or folded the root");
            ScrollToTopWithHomeKey(list, viewer, "scroll away before delayed flat reply ack");
            var awayOffset = viewer.VerticalOffset;
            pendingConfirm.SetResult(new SendOutcome(SendState.Received, Guid.NewGuid()));
            WaitUntilPassive(() => third.SendState == SendState.Received && third.MessageId is not null, 3000,
                "delayed flat reply ack did not settle");
            Drain();
            Thread.Sleep(250);
            Drain();
            Assert(Math.Abs(viewer.VerticalOffset - awayOffset) <= 2
                && list.ItemContainerGenerator.ContainerFromItem(third) is null,
                "delayed flat reply ack pulled the reader back to the new reply");
            Assert(!targetRoot.IsThreadFolded && third.ParentMessageId == targetRoot.MessageId
                && third.ReplyToMessageId == targetRoot.MessageId && third.ChatRoot == targetRoot
                && group.Items.OfType<MessageItemViewModel>().Count(item => ReferenceEquals(item, third)) == 1
                && group.ChatItems.OfType<MessageItemViewModel>().Count(item => ReferenceEquals(item, third)) == 1,
                "delayed flat reply ack folded the root, changed targets or duplicated the row");
            Assert(opens == 0 && vm.NavigationRequests == 0,
                "flat reply sending opened a topic or asked the host to navigate");
            openGate.TrySetResult();
        }
        finally
        {
            openGate.TrySetResult();
            win.Close();
        }
    }

    private static void ScrollToTopWithHomeKey(ListBox list, ScrollViewer viewer, string label)
    {
        if (PresentationSource.FromVisual(list) is { } source)
        {
            list.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Home)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent
            });
        }
        viewer.ScrollToVerticalOffset(0);
        WaitUntilPassive(() => viewer.VerticalOffset <= 1, 1000, label);
    }

    private static void PressEnter(TextBox box) =>
        box.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(box), 0, Key.Enter)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        });

    private static IQueryService WrapBranchQueries(BranchHub hub, string name, int delayMs)
    {
        var project = new ProjectView
        {
            ProjectId = hub.ProjectId, TeamId = Guid.NewGuid(), Name = name, ConversationKind = ConversationKinds.Group,
            Version = 1, DispatchPaused = false, CreatedAt = DateTimeOffset.UtcNow.AddHours(-3),
            ActiveBranchId = hub.Active, BranchRevision = hub.Revision
        };
        return ContextMenuServiceProxy.Make<IQueryService>((method, args) =>
        {
            if (method.Name == nameof(IQueryService.GetProjectsAsync))
                return Task.FromResult(new ProjectsResult { Projects = [project] });
            if (method.Name == nameof(IQueryService.GetSnapshotAsync))
                return hub.Queries.GetSnapshotAsync(hub.ProjectId)
                    .ContinueWith(t => t.Result with { Project = project }, TaskScheduler.Default);
            if (method.Name == nameof(IQueryService.GetBranchMessagesAsync) && delayMs > 0)
            {
                var task = (Task<PageResult<MessageView>>)method.Invoke(hub.Queries, args)!;
                return DelayPageAsync(task, delayMs);
            }
            return method.Invoke(hub.Queries, args)!;
        });

        static async Task<PageResult<MessageView>> DelayPageAsync(Task<PageResult<MessageView>> inner, int delayMs)
        {
            await Task.Delay(delayMs).ConfigureAwait(false);
            return await inner.ConfigureAwait(false);
        }
    }

    private sealed class SingleGroupChatHost(GroupViewModel group) : IChatHost
    {
        public int NavigationRequests { get; private set; }
        public event PropertyChangedEventHandler? PropertyChanged { add { } remove { } }
        public GroupViewModel? SelectedGroup => group;
        public SettingsViewModel Settings { get; } = new();
        public bool HasGroup => true;
        public bool ShowFirstRun => false;
        public bool IsLoading => false;
        public bool ShowsGroupTools => false;
        public bool CanPopOut => false;
        public bool ShowsDirectSetup => false;
        public System.Windows.Input.ICommand PopOutCommand { get; } = new RelayCommand(() => { }, () => false);
        public ConversationSearchViewModel? Search => null;

        public Task<MessageNavigationTarget> NavigateToMessageAsync(Guid messageId, CancellationToken cancellationToken)
        {
            NavigationRequests++;
            var reply = group.Thread?.Replies.OfType<MessageItemViewModel>().FirstOrDefault(r => r.MessageId == messageId);
            if (reply is not null)
            {
                group.Thread!.Root.IsThreadFolded = false;
                return Task.FromResult(new MessageNavigationTarget(group, reply, group.Thread, group.Thread.TimelineRoot));
            }
            var item = group.ChatItems.OfType<MessageItemViewModel>().FirstOrDefault(m => m.MessageId == messageId)
                ?? group.Items.OfType<MessageItemViewModel>().FirstOrDefault(m => m.MessageId == messageId)
                ?? throw new InvalidOperationException("message not found");
            return Task.FromResult(new MessageNavigationTarget(group, item, null, item));
        }
    }

    private sealed class DelayMessageChannel(TimeSpan delay) : IMessageChannel
    {
        public Task<SendOutcome>? NextGate { get; set; }
        public List<MessageItemViewModel> Sent { get; } = [];

        public async Task<SendOutcome> SendAsync(MessageItemViewModel message)
        {
            Sent.Add(message);
            if (NextGate is { } gate)
            {
                NextGate = null;
                return await gate;
            }
            await Task.Delay(delay);
            return new SendOutcome(SendState.Received, Guid.NewGuid());
        }
    }

    private static void WaitUntilPassive(Func<bool> condition, int timeoutMs, string message)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher) { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
        if (!condition()) throw new InvalidOperationException(message);
    }
}
