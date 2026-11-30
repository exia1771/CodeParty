using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Queries;

internal static partial class ConversationBranchChecks
{
    /// <summary>
    /// 2026-11-24 send-scroll / reply-toggle regression round. Kept behind its own switch so the
    /// existing --priority-only pass stays a green baseline while the new behaviour is implemented.
    /// </summary>
    public static void RunScrollRegression() => RunScrollChecks(() =>
    {
        VerifyThreadToggleClicks();
        VerifyEventBeforeAckKeepsSingleBubble();
        VerifyFoldedReplyConfirmationLocally();
        VerifyLargeThreadVirtualizationAndStickyFlow();
    }, "PASS: scroll regression checks");

    /// <summary>Green on master: button-level reply toggles (bubble and sticky fold).</summary>
    public static void RunScrollRegressionStable() =>
        RunScrollChecks(VerifyThreadToggleClicks, "PASS: scroll regression stable checks");

    /// <summary>Expected red on master until the send-scroll fix lands; green on fix/chat-scroll-thread-fixes-20261124.</summary>
    public static void RunScrollRegressionPending() => RunScrollChecks(() =>
    {
        VerifyEventBeforeAckKeepsSingleBubble();
        VerifyFoldedReplyConfirmationLocally();
    }, "PASS: scroll regression pending checks");

    public static void RunScrollRegressionEventOnly() =>
        RunScrollChecks(VerifyEventBeforeAckKeepsSingleBubble, "PASS: scroll regression event-first check");

    public static void RunScrollRegressionFoldedOnly() =>
        RunScrollChecks(VerifyFoldedReplyConfirmationLocally, "PASS: scroll regression folded late-ack check");

    private static void RunScrollChecks(Action checks, string passed)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var previousReduced = Motion.IsReduced;
        Motion.SetUserReduced(false);
        try
        {
            checks();
            Console.WriteLine(passed);
        }
        finally
        {
            Motion.SetUserReduced(previousReduced);
        }
    }

    /// <summary>
    /// 2a: the confirmed reply must be revealed inside the viewport without another Hub query.
    /// 2b: once the reader scrolls away during the pending ack, the ack must keep both the reader's
    /// offset and the folded state; it must not unfold the old thread or jump.
    /// </summary>
    private static void VerifyFoldedReplyConfirmationLocally()
    {
        var channel = new DelayMessageChannel(TimeSpan.FromMilliseconds(40));
        var group = new GroupViewModel("发送滚动回归", "固定测试", [Colors.Teal, Colors.CadetBlue], [], channel);
        var bigMd = string.Join("\n\n", Enumerable.Range(1, 12).Select(n => $"Paragraph {n} for tall reply layout."));
        for (var i = 0; i < 24; i++)
        {
            group.Append(new MessageItemViewModel(null, $"主楼消息 #{i}\n\n{bigMd}", DateTimeOffset.UtcNow.AddMinutes(-24 + i))
            {
                MessageId = Guid.NewGuid()
            });
        }

        var root = (MessageItemViewModel)group.Items.Last();
        var thread = BuildThread(group, root, channel, replyCount: 3, $"线程回复内容\n\n{bigMd}");
        var vm = new SingleGroupChatHost(group);
        var view = new ChatView { DataContext = vm };
        var win = new Window { Content = view, Width = 1100, Height = 760, ShowActivated = false, ShowInTaskbar = false };
        var failures = new List<string>();
        try
        {
            win.Show();
            var host = (ChatHistoryHost)view.FindName("MessageHistory")!;
            var composer = (TextBox)view.FindName("Composer")!;
            var toggle = (Button)view.FindName("ThreadToggle")!;
            var sticky = (Grid)view.FindName("StickyRoot")!;
            WaitUntilPassive(() => !host.IsPreparing, 4000, "scroll regression host ready");
            var list = host.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();

            // Fold first so the pending send follows the "confirmation unfolds" path.
            group.ToggleThreadCommand.Execute(root);
            WaitUntilPassive(() => root.IsThreadFolded, 1000, "thread did not fold before confirmation test");

            // 2a: no user scroll. Confirmation should unfold and put the exact reply in view.
            ScrollToRootRow(list, viewer, root);
            var navBefore = vm.NavigationRequests;
            var gateA = new TaskCompletionSource<SendOutcome>();
            channel.NextGate = gateA.Task;
            group.ReplyCommand.Execute(root);
            composer.Text = "折叠话题确认后应本地定位的回复 A";
            PressEnter(composer);
            WaitUntilPassive(() => thread.Replies.OfType<MessageItemViewModel>().Count() == 4, 2000, "folded reply A not appended");
            var replyA = thread.Replies.OfType<MessageItemViewModel>().Last();
            Assert(root.IsThreadFolded, "folded reply A unfolded before confirmation");
            gateA.SetResult(new SendOutcome(SendState.Received, Guid.NewGuid()));
            WaitUntilPassive(() => replyA.SendState == SendState.Received && !root.IsThreadFolded && root.IsThreadExpanded, 4000,
                "confirmed reply A did not unfold");

            var navAfter = vm.NavigationRequests;
            Drain();
            Thread.Sleep(120);
            Drain();
            if (navAfter != navBefore)
                failures.Add($"confirmation queried Hub ({navBefore}->{navAfter}); loaded reply should be located locally");

            var replyAPresenter = ReplyPresenter(list, root, replyA);
            var replyARect = BoundsInViewer(replyAPresenter, viewer);
            var insetA = sticky.Visibility == Visibility.Visible ? sticky.ActualHeight + 12 : 24;
            if (!IsVisibleInViewer(replyARect, viewer, insetA))
                failures.Add($"reply A not inside viewport after confirmation (top={replyARect.Top:F1}, inset={insetA:F1}, viewport={viewer.ViewportHeight:F1})");
            if (thread.Replies.OfType<MessageItemViewModel>().Count(item => item.ClientMessageId == replyA.ClientMessageId) != 1)
                failures.Add("reply A was appended more than once");

            var settledOffset = viewer.VerticalOffset;
            Thread.Sleep(200);
            Drain();
            if (Math.Abs(viewer.VerticalOffset - settledOffset) > 1)
                failures.Add($"confirmed reveal moved a second time ({settledOffset:F1}->{viewer.VerticalOffset:F1})");

            // 2b: fold again, scroll up while the ack is held, then release.
            group.ToggleThreadCommand.Execute(root);
            WaitUntilPassive(() => root.IsThreadFolded, 1000, "thread did not fold before scrolled-away test");
            ScrollToRootRow(list, viewer, root);
            WaitUntilPassive(() => viewer.ScrollableHeight - viewer.VerticalOffset <= 1, 2000, "list not at bottom before scrolled-away send");
            var offset0 = viewer.VerticalOffset;
            if (offset0 < 200) failures.Add($"test setup has too little scrollback room (offset0={offset0:F1})");

            var gateB = new TaskCompletionSource<SendOutcome>();
            channel.NextGate = gateB.Task;
            group.ReplyCommand.Execute(root);
            composer.Text = "折叠话题确认前用户已滚走的回复 B";
            PressEnter(composer);
            WaitUntilPassive(() => thread.Replies.OfType<MessageItemViewModel>().Count() == 5, 2000, "folded reply B not appended");
            var replyB = thread.Replies.OfType<MessageItemViewModel>().Last();
            Assert(root.IsThreadFolded, "folded reply B unfolded before confirmation");

            WheelUp(viewer, repeats: 8);
            WaitUntilPassive(() => offset0 - viewer.VerticalOffset >= 120, 1200,
                $"reader scroll before late ack did not take effect (offset0={offset0:F1}, offset={viewer.VerticalOffset:F1}, scrollable={viewer.ScrollableHeight:F1}, viewers={string.Join(",", Descendants<ScrollViewer>(list).Select(v => $"{v.Name}:{v.ScrollableHeight:F0}/{v.VerticalOffset:F0}"))})");
            var offset1 = viewer.VerticalOffset;
            if (offset0 - offset1 < 120)
                failures.Add($"reader scroll was too small to be a real departure ({offset0:F1}->{offset1:F1})");

            gateB.SetResult(new SendOutcome(SendState.Received, Guid.NewGuid()));
            WaitUntilPassive(() => replyB.SendState == SendState.Received, 3000, "late ack did not settle reply B");
            Drain();
            Thread.Sleep(250);
            Drain();

            if (!root.IsThreadFolded)
                failures.Add("late ack unfolded the thread after the reader had scrolled away");
            if (Math.Abs(viewer.VerticalOffset - offset1) > 2)
                failures.Add($"late ack moved the reader ({offset1:F1}->{viewer.VerticalOffset:F1})");
            if (replyB.IsFailed)
                failures.Add("late ack marked reply B failed");
            if (thread.Replies.OfType<MessageItemViewModel>().Count(item => item.ClientMessageId == replyB.ClientMessageId) != 1)
                failures.Add("reply B was appended more than once");

            if (failures.Count > 0)
                throw new InvalidOperationException("scroll regression: " + string.Join(" | ", failures));
        }
        finally
        {
            win.Close();
        }
    }

    /// <summary>
    /// The event projection may arrive before the command acknowledgement. It must go through the
    /// normal local-confirmation entry, leave exactly one bubble with the stored id, and the later
    /// ack must position the loaded reply once without asking the Hub for it.
    /// </summary>
    private static void VerifyEventBeforeAckKeepsSingleBubble()
    {
        var channel = new DelayMessageChannel(TimeSpan.FromMilliseconds(40));
        var group = new GroupViewModel("事件先到回归", "固定测试", [Colors.Teal, Colors.CadetBlue], [], channel);
        var bigMd = string.Join("\n\n", Enumerable.Range(1, 10).Select(n => $"Event-first paragraph {n}."));
        for (var i = 0; i < 12; i++)
        {
            group.Append(new MessageItemViewModel(null, $"事件先到用例主楼 #{i}\n\n{bigMd}", DateTimeOffset.UtcNow.AddMinutes(-12 + i))
            {
                MessageId = Guid.NewGuid()
            });
        }

        var root = (MessageItemViewModel)group.Items.Last();
        var thread = BuildThread(group, root, channel, replyCount: 0, "");
        var vm = new SingleGroupChatHost(group);
        var view = new ChatView { DataContext = vm };
        var win = new Window { Content = view, Width = 1100, Height = 760, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            win.Show();
            var host = (ChatHistoryHost)view.FindName("MessageHistory")!;
            var composer = (TextBox)view.FindName("Composer")!;
            var sticky = (Grid)view.FindName("StickyRoot")!;
            WaitUntilPassive(() => !host.IsPreparing, 4000, "event-first host ready");
            var list = host.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();

            group.ToggleThreadCommand.Execute(root);
            WaitUntilPassive(() => root.IsThreadFolded, 1000, "thread did not fold before event-first send");
            ScrollToRootRow(list, viewer, root);
            WaitUntilPassive(() => viewer.ScrollableHeight - viewer.VerticalOffset <= 1, 2000, "list not at bottom before event-first send");
            var navBefore = vm.NavigationRequests;

            var gate = new TaskCompletionSource<SendOutcome>();
            channel.NextGate = gate.Task;
            group.ReplyCommand.Execute(root);
            composer.Text = "同 ClientMessageId 的事件先到回复";
            PressEnter(composer);
            WaitUntilPassive(() => thread.Replies.OfType<MessageItemViewModel>().Count() == 1, 2000, "event-first local reply not appended");
            var local = thread.Replies.OfType<MessageItemViewModel>().Single();
            Assert(root.IsThreadFolded, "event-first pending reply unfolded before confirmation");

            var storedId = Guid.NewGuid();
            var stored = new MessageView
            {
                MessageId = storedId,
                ClientMessageId = local.ClientMessageId.ToString("N"),
                ProjectId = Guid.NewGuid(),
                ThreadId = root.MessageId!.Value,
                ParentMessageId = root.MessageId,
                AuthorPrincipalId = "fixed-user",
                AuthorAgentId = null,
                Body = local.Body,
                Kind = "text",
                Mentions = [],
                CreatedAt = DateTimeOffset.UtcNow,
                BranchId = Guid.NewGuid()
            };

            Assert(ProjectConnection.ConfirmLocalMessage(thread.Replies.OfType<MessageItemViewModel>(), stored),
                "normal merge entry did not confirm the local reply by ClientMessageId");
            Assert(local.MessageId == storedId && local.SendState == SendState.Received,
                "event projection did not win over the pending local bubble");

            gate.SetResult(new SendOutcome(SendState.Received, Guid.NewGuid()));
            WaitUntilPassive(() => root.IsThreadExpanded, 4000, "event-first confirmation did not unfold");
            WaitUntilPassive(() =>
            {
                var rect = ReplyBounds(list, viewer, root, local);
                return rect is { } r && IsVisibleInViewer(r, viewer, sticky.Visibility == Visibility.Visible ? sticky.ActualHeight + 12 : 24);
            }, 4000, "event-first reply did not enter the viewport");
            Drain();
            Thread.Sleep(200);
            Drain();

            var bubbles = thread.Replies.OfType<MessageItemViewModel>().ToList();
            Assert(bubbles.Count == 1, $"event + ack left {bubbles.Count} bubbles");
            Assert(bubbles[0].ClientMessageId == local.ClientMessageId, "event + ack replaced the local bubble");
            Assert(bubbles[0].MessageId == storedId, "event + ack replaced the stored id with a second projection");
            Assert(vm.NavigationRequests == navBefore, $"event-first confirmation asked the Hub again ({navBefore}->{vm.NavigationRequests})");
        }
        finally
        {
            win.Close();
        }
    }

    private static Rect? ReplyBounds(ListBox list, ScrollViewer viewer, MessageItemViewModel root, MessageItemViewModel reply)
    {
        if (list.ItemContainerGenerator.ContainerFromItem(reply) is FrameworkElement direct)
            return BoundsInViewer(direct, viewer);
        if (list.ItemContainerGenerator.ContainerFromItem(root) is not FrameworkElement container) return null;
        var replies = Descendants<ItemsControl>(container).FirstOrDefault(control => control.Name == "Replies");
        if (replies is null || replies.ItemContainerGenerator.ContainerFromItem(reply) is not FrameworkElement presenter) return null;
        return BoundsInViewer(presenter, viewer);
    }

    /// <summary>
    /// Item 5: bubble toggle and the sticky bar's fold button must each toggle exactly once, and the
    /// chevron text / reply area must follow the folded state. Uses button activation (UIA Invoke),
    /// not a direct command call; physical mouse stays a manual check.
    /// </summary>
    private static void VerifyThreadToggleClicks()
    {
        var channel = new DelayMessageChannel(TimeSpan.FromMilliseconds(20));
        var group = new GroupViewModel("气泡回复切换回归", "固定测试", [Colors.Teal, Colors.CadetBlue], [], channel);
        var bigMd = string.Join("\n\n", Enumerable.Range(1, 10).Select(n => $"Reply paragraph {n} keeps the thread tall."));
        for (var i = 0; i < 10; i++)
        {
            group.Append(new MessageItemViewModel(null, $"主楼 #{i}\n\n{bigMd}", DateTimeOffset.UtcNow.AddMinutes(-10 + i))
            {
                MessageId = Guid.NewGuid()
            });
        }

        var root = (MessageItemViewModel)group.Items.Last();
        var thread = BuildThread(group, root, channel, replyCount: 5, bigMd);
        var vm = new SingleGroupChatHost(group);
        var view = new ChatView { DataContext = vm };
        var win = new Window { Content = view, Width = 1100, Height = 760, ShowActivated = false, ShowInTaskbar = false };
        var foldedChanges = 0;
        PropertyChangedEventHandler onChanged = (_, args) =>
        {
            if (args.PropertyName == nameof(MessageItemViewModel.IsThreadFolded)) foldedChanges++;
        };
        root.PropertyChanged += onChanged;
        try
        {
            win.Show();
            var host = (ChatHistoryHost)view.FindName("MessageHistory")!;
            var sticky = (Grid)view.FindName("StickyRoot")!;
            WaitUntilPassive(() => !host.IsPreparing, 4000, "toggle regression host ready");
            var list = host.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();

            ScrollToRootRow(list, viewer, root);
            var bubbleToggle = FindThreadToggle(list, root);
            Assert(bubbleToggle is not null, "bubble ThreadToggle not realized");

            var before = foldedChanges;
            Invoke(bubbleToggle!);
            WaitUntilPassive(() => root.IsThreadFolded, 1500, "bubble click did not fold the thread");
            Assert(foldedChanges == before + 1, $"bubble fold click executed {foldedChanges - before} toggles");
            Assert(RepliesVisibility(list, root) == Visibility.Collapsed, "folded thread still shows its replies");

            before = foldedChanges;
            Invoke(bubbleToggle!);
            WaitUntilPassive(() => root.IsThreadExpanded, 1500, "second bubble click did not unfold the thread");
            Assert(foldedChanges == before + 1, $"bubble unfold click executed {foldedChanges - before} toggles");
            Assert(RepliesVisibility(list, root) == Visibility.Visible, "expanded thread does not show its replies");
            Assert(root.ThreadToggleText == "收起回复", $"expanded toggle text is '{root.ThreadToggleText}'");

            // Scroll down inside the tall thread row until the root is pinned above.
            var scrolled = false;
            for (var step = 0; step < 16 && !scrolled; step++)
            {
                WheelDown(viewer, repeats: 1);
                scrolled = sticky.Visibility == Visibility.Visible;
            }
            Assert(scrolled, "sticky root did not appear after scrolling inside the expanded thread");

            var stickyFold = Descendants<Button>(sticky)
                .FirstOrDefault(button => AutomationProperties.GetName(button) == "收起回复");
            Assert(stickyFold is not null, "sticky fold button not found");

            before = foldedChanges;
            Invoke(stickyFold!);
            WaitUntilPassive(() => root.IsThreadFolded, 2000, "sticky fold click did not fold the thread");
            Assert(foldedChanges == before + 1, $"sticky fold click executed {foldedChanges - before} toggles");

            // Sticky fold jumps back to the row; the bubble toggle must now be able to unfold it.
            WaitUntilPassive(() => RootRowVisible(list, viewer, root), 3000, "root row did not return into view after sticky fold");
            var reopenedToggle = FindThreadToggle(list, root);
            Assert(reopenedToggle is not null, "bubble ThreadToggle not realized after sticky fold");
            before = foldedChanges;
            Invoke(reopenedToggle!);
            WaitUntilPassive(() => root.IsThreadExpanded, 1500, "bubble click after sticky fold did not unfold");
            Assert(foldedChanges == before + 1, $"post-sticky bubble click executed {foldedChanges - before} toggles");
            Assert(RepliesVisibility(list, root) == Visibility.Visible, "post-sticky expanded thread does not show replies");
        }
        finally
        {
            root.PropertyChanged -= onChanged;
            win.Close();
        }
    }

    private static ThreadViewModel BuildThread(GroupViewModel group, MessageItemViewModel root, IMessageChannel channel,
        int replyCount, string body)
    {
        group.ThreadOpener = _ => Task.CompletedTask;
        var thread = new ThreadViewModel(root, group.Name, channel, _ => []) { IsLoading = false };
        thread.TimelineRoot = root;
        var replies = new List<MessageItemViewModel>();
        for (var i = 0; i < replyCount; i++)
        {
            replies.Add(new MessageItemViewModel(null, string.IsNullOrEmpty(body) ? $"线程回复 #{i}" : $"线程回复 #{i}\n\n{body}",
                DateTimeOffset.UtcNow.AddMinutes(-replyCount + i))
            {
                MessageId = Guid.NewGuid(),
                ParentMessageId = root.MessageId
            });
        }

        thread.Reset(new HistoryEdgeViewModel(() => Task.CompletedTask), replies);
        root.ReplyCount = replyCount;
        group.Thread = thread;
        root.IsThreadFolded = false;
        return thread;
    }

    private static void ScrollToRootRow(ListBox list, ScrollViewer viewer, MessageItemViewModel root)
    {
        list.ScrollIntoView(root);
        WaitUntilPassive(() => list.ItemContainerGenerator.ContainerFromItem(root) is FrameworkElement, 2000, "root row realized");
        Drain();
        viewer.UpdateLayout();
    }

    private static Button? FindThreadToggle(ListBox list, MessageItemViewModel root)
    {
        if (list.ItemContainerGenerator.ContainerFromItem(root) is not FrameworkElement container) return null;
        return Descendants<Button>(container).FirstOrDefault(button =>
            ReferenceEquals(button.DataContext, root) && AutomationProperties.GetName(button) == root.ThreadToggleText);
    }

    private static Visibility RepliesVisibility(ListBox list, MessageItemViewModel root)
    {
        if (root.InlineThread is { } thread)
        {
            var replyItems = thread.Replies.OfType<MessageItemViewModel>().ToArray();
            if (replyItems.Length > 0)
            {
                var inList = replyItems.Any(reply => list.Items.Contains(reply));
                return inList ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        if (list.ItemContainerGenerator.ContainerFromItem(root) is not FrameworkElement container) return Visibility.Collapsed;
        var replies = Descendants<ItemsControl>(container).FirstOrDefault(control => control.Name == "Replies");
        return replies?.Visibility ?? Visibility.Collapsed;
    }

    private static FrameworkElement ReplyPresenter(ListBox list, MessageItemViewModel root, MessageItemViewModel reply)
    {
        if (list.ItemContainerGenerator.ContainerFromItem(reply) is FrameworkElement direct)
            return direct;
        var container = (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(root)!;
        var replies = Descendants<ItemsControl>(container).First(control => control.Name == "Replies");
        var presenter = replies.ItemContainerGenerator.ContainerFromItem(reply) as FrameworkElement
            ?? Descendants<ContentPresenter>(replies).First(item => ReferenceEquals(item.DataContext, reply));
        return presenter;
    }

    private static Rect BoundsInViewer(FrameworkElement element, ScrollViewer viewer)
    {
        var topLeft = element.TranslatePoint(default, viewer);
        return new Rect(topLeft, element.RenderSize);
    }

    private static bool IsVisibleInViewer(Rect rect, ScrollViewer viewer, double topInset) =>
        rect.Bottom > topInset && rect.Top < viewer.ViewportHeight - 8 && rect.Top >= topInset - 1;

    private static bool RootRowVisible(ListBox list, ScrollViewer viewer, MessageItemViewModel root)
    {
        if (list.ItemContainerGenerator.ContainerFromItem(root) is not FrameworkElement container || !container.IsVisible) return false;
        var rect = BoundsInViewer(container, viewer);
        return rect.Bottom > 0 && rect.Top < viewer.ViewportHeight;
    }

    private static void WheelUp(ScrollViewer viewer, int repeats) => Wheel(viewer, repeats, up: true);

    private static void WheelDown(ScrollViewer viewer, int repeats) => Wheel(viewer, repeats, up: false);

    private static void Wheel(ScrollViewer viewer, int repeats, bool up)
    {
        // Let ChatScroll see a real reader gesture (cancels pending follow/anchor work), then move the
        // viewer directly: a synthetic wheel without a live mouse does not always reach ScrollViewer.
        viewer.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, up ? 120 : -120)
        {
            RoutedEvent = UIElement.PreviewMouseWheelEvent
        });
        for (var i = 0; i < repeats * 2; i++)
        {
            if (up) viewer.LineUp();
            else viewer.LineDown();
        }

        viewer.UpdateLayout();
        Drain();
    }

    /// <summary>
    /// 2026-11-30 large-reply virtualization regression: replies of an expanded thread are virtualized
    /// as individual timeline rows, keeping realized visuals bounded while preserving reply counts,
    /// StickyRoot appear/hide across virtualized roots, StickyJump return-to-root, StickyFold, and
    /// bubble ThreadToggle expand/fold without inflating UnseenCount.
    /// </summary>
    private static void VerifyLargeThreadVirtualizationAndStickyFlow()
    {
        var channel = new DelayMessageChannel(TimeSpan.FromMilliseconds(20));
        var group = new GroupViewModel("大量回复虚拟化回归", "固定测试", [Colors.Teal, Colors.CadetBlue], [], channel);
        var mediumMd = string.Join("\n\n", Enumerable.Range(1, 5).Select(n => $"Large-thread paragraph {n} for realistic bubble height."));
        for (var i = 0; i < 15; i++)
        {
            group.Append(new MessageItemViewModel(null, $"前置主楼 #{i}\n\n{mediumMd}", DateTimeOffset.UtcNow.AddMinutes(-40 + i))
            { MessageId = Guid.NewGuid() });
        }

        var root = new MessageItemViewModel(null, "带 18 条回复的主楼原消息", DateTimeOffset.UtcNow.AddMinutes(-20))
        { MessageId = Guid.NewGuid() };
        group.Append(root);

        for (var i = 0; i < 15; i++)
        {
            group.Append(new MessageItemViewModel(null, $"后续主楼 #{i}\n\n{mediumMd}", DateTimeOffset.UtcNow.AddMinutes(-15 + i))
            { MessageId = Guid.NewGuid() });
        }

        var thread = BuildThread(group, root, channel, replyCount: 18, mediumMd);
        var replyItems = thread.Replies.OfType<MessageItemViewModel>().ToList();
        var vm = new SingleGroupChatHost(group);
        var view = new ChatView { DataContext = vm };
        var win = new Window { Content = view, Width = 1100, Height = 760, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            win.Show();
            var host = (ChatHistoryHost)view.FindName("MessageHistory")!;
            var sticky = (Grid)view.FindName("StickyRoot")!;
            var stickyJump = (Button)view.FindName("StickyJump")!;
            WaitUntilPassive(() => !host.IsPreparing, 4000, "large-thread host ready");
            var list = host.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();

            // 1) Jump from bottom to reply #16 (0-based index 15) while root is virtualized away.
            var deepReply = replyItems[15];
            var jumpTask = view.JumpToMessageAsync(group, deepReply.MessageId!.Value, CancellationToken.None);
            WaitUntilPassive(() => jumpTask.IsCompleted, 4000, "jump to deep reply #16 timed out");
            jumpTask.GetAwaiter().GetResult();
            Drain();

            Assert(sticky.Visibility == Visibility.Visible && ReferenceEquals(sticky.DataContext, root),
                "StickyRoot did not appear for virtualized root while viewing reply #16");
            Assert(root.ThreadSummary == "18 条回复", $"unexpected reply summary '{root.ThreadSummary}'");
            var realizedBodies = Descendants<SelectableMessage>(list).Count(b => b.Name == "BodyText");
            Assert(realizedBodies <= 10, $"replies were not virtualized: realized BodyText count={realizedBodies}");
            Assert(list.ItemContainerGenerator.ContainerFromItem(root) is null,
                "far-above root container stayed realized instead of virtualizing while viewing deep reply");
            Assert(ChatScroll.GetUnseenCount(list) == 0,
                $"inline thread projection falsely raised UnseenCount={ChatScroll.GetUnseenCount(list)}");

            var deepPresenter = ReplyPresenter(list, root, deepReply);
            var deepRect = BoundsInViewer(deepPresenter, viewer);
            var inset = sticky.ActualHeight + 12;
            Assert(IsVisibleInViewer(deepRect, viewer, inset),
                $"reply #16 not visible below StickyRoot (top={deepRect.Top:F1}, inset={inset:F1})");

            // 2) Scroll down past the end of the thread: StickyRoot must hide.
            list.ScrollIntoView(group.Items.Last());
            WaitUntilPassive(() => sticky.Visibility != Visibility.Visible, 2000,
                "StickyRoot stayed visible after scrolling past the thread");

            // 3) Jump back to reply #16, then click StickyJump to return to root.
            var jumpAgain = view.JumpToMessageAsync(group, deepReply.MessageId!.Value, CancellationToken.None);
            WaitUntilPassive(() => jumpAgain.IsCompleted, 4000, "second jump to deep reply timed out");
            jumpAgain.GetAwaiter().GetResult();
            WaitUntilPassive(() => sticky.Visibility == Visibility.Visible, 2000, "StickyRoot did not reappear");

            Invoke(stickyJump);
            WaitUntilPassive(() => RootRowVisible(list, viewer, root) && sticky.Visibility != Visibility.Visible, 4000,
                "StickyJump did not return to root and hide StickyRoot");

            // 4) Jump back to reply #16, click StickyFold: folds once, hides replies & StickyRoot, returns to root.
            var jumpBeforeFold = view.JumpToMessageAsync(group, deepReply.MessageId!.Value, CancellationToken.None);
            WaitUntilPassive(() => jumpBeforeFold.IsCompleted, 4000, "jump before sticky fold timed out");
            jumpBeforeFold.GetAwaiter().GetResult();
            WaitUntilPassive(() => sticky.Visibility == Visibility.Visible, 2000, "StickyRoot not visible before fold");

            var stickyFold = Descendants<Button>(sticky)
                .FirstOrDefault(b => AutomationProperties.GetName(b) == "收起回复")
                ?? throw new InvalidOperationException("sticky fold button missing");
            Invoke(stickyFold);
            WaitUntilPassive(() => root.IsThreadFolded && sticky.Visibility != Visibility.Visible && RootRowVisible(list, viewer, root), 3000,
                "StickyFold did not fold, hide StickyRoot, and return to root");
            Assert(RepliesVisibility(list, root) == Visibility.Collapsed, "folded thread kept replies in timeline");
            Assert(root.ThreadSummary == "18 条回复", "folding lost reply count summary");

            // 5) Re-expand via bubble ThreadToggle: replies return virtualized without inflating UnseenCount.
            var bubbleToggle = FindThreadToggle(list, root) ?? throw new InvalidOperationException("bubble toggle missing after sticky fold");
            Invoke(bubbleToggle);
            WaitUntilPassive(() => root.IsThreadExpanded && RepliesVisibility(list, root) == Visibility.Visible, 3000,
                "bubble toggle did not re-expand virtualized thread");
            Assert(root.ThreadToggleText == "收起回复", $"expanded toggle text is '{root.ThreadToggleText}'");
            Assert(ChatScroll.GetUnseenCount(list) == 0,
                $"re-expanding thread inflated UnseenCount={ChatScroll.GetUnseenCount(list)}");
            Assert(Descendants<SelectableMessage>(list).Count(b => b.Name == "BodyText") <= 10,
                "re-expanded thread realized too many bubbles");

            // 6) Prepending older replies inserts them into TimelineItems in order.
            var countBeforePrepend = list.Items.Count;
            var older = Enumerable.Range(1, 5).Select(n => new MessageItemViewModel(null, $"更早的合成回复 #{n}", DateTimeOffset.UtcNow.AddMinutes(-30 - n))
            {
                MessageId = Guid.NewGuid(),
                ParentMessageId = root.MessageId,
                SupportsReply = false
            }).ToList();
            thread.Prepend(older);
            Drain();
            Assert(list.Items.Count == countBeforePrepend + 5 && older.All(r => list.Items.Contains(r)),
                $"prepending older replies did not update timeline projection ({countBeforePrepend}->{list.Items.Count})");
        }
        finally
        {
            win.Close();
        }
    }

}
