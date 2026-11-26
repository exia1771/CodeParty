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
            VerifyThreadReplyScrollAndAsyncOpen();
            VerifyRevealExitsCoverWhenBoundAfterEndNudgeLimit();
            Console.WriteLine("PASS: priority pop-out loading cover and scrolled-up send/reply regressions");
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

    private static void VerifyThreadReplyScrollAndAsyncOpen()
    {
        var channel = new DelayMessageChannel(TimeSpan.FromMilliseconds(120));
        var group = new GroupViewModel("话题回复滚动验证", "固定测试", [Colors.Teal, Colors.CadetBlue], [], channel);
        var bigMd = string.Join("\n\n", Enumerable.Range(1, 12).Select(n => $"Paragraph {n} for long height."));
        for (var i = 0; i < 40; i++)
        {
            var id = Guid.NewGuid();
            var m = new MessageItemViewModel(null, $"主楼消息 #{i}\n\n{bigMd}", DateTimeOffset.UtcNow.AddMinutes(-40 + i)) { MessageId = id };
            group.Append(m);
        }
        var targetRoot = (MessageItemViewModel)group.Items.Last();
        var opened = false;
        group.ThreadOpener = async root =>
        {
            await Task.Delay(120);
            var t = new ThreadViewModel(root, group.Name, channel, _ => []) { IsLoading = false };
            t.TimelineRoot = root;
            t.Reset(new HistoryEdgeViewModel(() => Task.CompletedTask), []);
            group.Thread = t;
            root.IsThreadFolded = false;
            opened = true;
        };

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

            // A) Scroll to top, trigger Reply on unopened root, press Enter BEFORE ThreadOpener finishes.
            ScrollToTopWithHomeKey(list, viewer, "scroll to top before async open reply");
            group.ReplyCommand.Execute(targetRoot);
            composer.Text = "在打开话题期间按 Enter 发送的线程回复";
            PressEnter(composer);

            WaitUntilPassive(() => opened && group.Thread is { } t && t.Replies.OfType<MessageItemViewModel>().Count() == 1, 3000, "queued thread reply did not dispatch after open");
            var first = group.Thread!.Replies.OfType<MessageItemViewModel>().Single();
            Assert(first.Body.Contains("按 Enter 发送的线程回复"), "wrong async queued reply sent");
            WaitUntilPassive(() => first.MessageId is not null && viewer.VerticalOffset > 100, 3000, "async-opened thread reply did not scroll viewport to reply");

            // B) Reply again while thread is ALREADY EXPANDED via real SendButton UIA from scrolled-up top.
            ScrollToTopWithHomeKey(list, viewer, "scroll to top before expanded reply");
            Assert(targetRoot.IsThreadExpanded && !targetRoot.IsThreadFolded, "thread should be expanded before step B");
            group.ReplyCommand.Execute(targetRoot);
            composer.Text = "已展开话题下点击 SendButton 的新回复";
            Drain();
            Invoke(sendButton);

            WaitUntilPassive(() => group.Thread!.Replies.OfType<MessageItemViewModel>().Count() == 2 && viewer.VerticalOffset > 100, 3000,
                "reply from already-expanded thread did not immediately reveal and scroll");
            var second = group.Thread!.Replies.OfType<MessageItemViewModel>().Last();
            WaitUntilPassive(() => second.MessageId is not null, 2000, "second reply confirm");

            // C) Fold thread via real ThreadToggle button, trigger Reply on FOLDED root, send via Enter while gated,
            //    verify pending stays folded until confirmation, then unfolds and scrolls via StoredReplySent.
            WaitUntilPassive(() => list.ItemContainerGenerator.ContainerFromItem(targetRoot) is FrameworkElement container
                && Descendants<Button>(container).Any(b => b.Name == "ThreadToggle" && b.IsVisible && ReferenceEquals(b.DataContext, targetRoot)), 2000, "ThreadToggle button realized");
            var rootContainer = (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(targetRoot)!;
            var toggleButton = Descendants<Button>(rootContainer).Single(b => b.Name == "ThreadToggle" && b.IsVisible && ReferenceEquals(b.DataContext, targetRoot));
            Invoke(toggleButton);
            WaitUntilPassive(() => targetRoot.IsThreadFolded && !targetRoot.IsThreadExpanded, 1000, "clicking ThreadToggle did not fold thread");

            ScrollToTopWithHomeKey(list, viewer, "scroll to top before folded reply");
            group.ReplyCommand.Execute(targetRoot);
            Assert(targetRoot.IsThreadFolded, "ReplyCommand unexpectedly unfolded collapsed thread before send");
            var pendingConfirm = new TaskCompletionSource<SendOutcome>();
            channel.NextGate = pendingConfirm.Task;
            composer.Text = "折叠话题状态按 Enter 发送的确认后展开回复";
            PressEnter(composer);

            WaitUntilPassive(() => group.Thread!.Replies.OfType<MessageItemViewModel>().Count() == 3, 2000, "folded reply not appended");
            Assert(targetRoot.IsThreadFolded && viewer.VerticalOffset <= 1, "folded pending reply unfolded before confirmation");

            pendingConfirm.SetResult(new SendOutcome(SendState.Received, Guid.NewGuid()));
            WaitUntilPassive(() => !targetRoot.IsThreadFolded && targetRoot.IsThreadExpanded && viewer.VerticalOffset > 100, 4000,
                "confirmed reply from folded thread did not unfold and scroll into view");

            // Reopening replies already present in the timeline must not send a message lookup.
            Button CurrentToggle()
            {
                list.ScrollIntoView(targetRoot);
                WaitUntilPassive(() => list.ItemContainerGenerator.ContainerFromItem(targetRoot) is FrameworkElement row
                    && Descendants<Button>(row).Any(b => b.Name == "ThreadToggle" && b.IsVisible && ReferenceEquals(b.DataContext, targetRoot)),
                    2000, "thread toggle after scrolling to its row");
                return Descendants<Button>((FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(targetRoot)!)
                    .Single(b => b.Name == "ThreadToggle" && b.IsVisible && ReferenceEquals(b.DataContext, targetRoot));
            }
            Invoke(CurrentToggle());
            WaitUntilPassive(() => targetRoot.IsThreadFolded, 1000, "thread did not fold before local reopen");
            var navigationRequests = vm.NavigationRequests;
            Invoke(CurrentToggle());
            WaitUntilPassive(() => targetRoot.IsThreadExpanded, 1000, "thread did not reopen");
            Drain();
            Assert(vm.NavigationRequests == navigationRequests, "reopening loaded replies made a redundant navigation request");
        }
        finally
        {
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
            var thread = group.Thread ?? throw new InvalidOperationException("thread closed");
            var reply = thread.Replies.OfType<MessageItemViewModel>().FirstOrDefault(r => r.MessageId == messageId)
                ?? throw new InvalidOperationException("reply not found");
            thread.Root.IsThreadFolded = false;
            return Task.FromResult(new MessageNavigationTarget(group, reply, thread, thread.TimelineRoot));
        }
    }

    private sealed class DelayMessageChannel(TimeSpan delay) : IMessageChannel
    {
        public Task<SendOutcome>? NextGate { get; set; }

        public async Task<SendOutcome> SendAsync(MessageItemViewModel message)
        {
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
