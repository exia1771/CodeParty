using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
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
    /// Reply timeline scroll regression round: root and flat replies share one chronological feed,
    /// opening a reply preview never folds/pins/jumps the main reader, and a delayed acknowledgement
    /// never pulls a reader who scrolled away back to the new reply.
    /// </summary>
    public static void RunScrollRegression() => RunScrollChecks(() =>
    {
        VerifyReplyThreadPopupEntries();
        VerifyEventBeforeAckKeepsSingleBubble();
        VerifyFlatReplyLateConfirmation();
        VerifyLargeTimelineVirtualizationAndAnchors();
    }, "PASS: scroll regression checks");

    /// <summary>Button-level reply preview entries and main-timeline reading position.</summary>
    public static void RunScrollRegressionStable() =>
        RunScrollChecks(VerifyReplyThreadPopupEntries, "PASS: scroll regression stable checks");

    /// <summary>Event-first merge and late acknowledgement after the reader scrolled away.</summary>
    public static void RunScrollRegressionPending() => RunScrollChecks(() =>
    {
        VerifyEventBeforeAckKeepsSingleBubble();
        VerifyFlatReplyLateConfirmation();
    }, "PASS: scroll regression pending checks");

    public static void RunScrollRegressionEventOnly() =>
        RunScrollChecks(VerifyEventBeforeAckKeepsSingleBubble, "PASS: scroll regression event-first check");

    /// <summary>Kept as the historical entry name; now verifies the flat reply late-ack path.</summary>
    public static void RunScrollRegressionFoldedOnly() =>
        RunScrollChecks(VerifyFlatReplyLateConfirmation, "PASS: scroll regression late-ack check");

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
    /// Main posts and all replies are interleaved by time. The root exposes ReplyThreadEntry and a reply
    /// exposes ChatRootLink; both open the read-only preview popup in place without folding the root,
    /// showing a sticky bar, reordering rows, jumping the reader or touching the composer draft.
    /// </summary>
    private static void VerifyReplyThreadPopupEntries()
    {
        var channel = new DelayMessageChannel(TimeSpan.FromMilliseconds(20));
        var group = new GroupViewModel("气泡回复入口回归", "固定测试", [Colors.Teal, Colors.CadetBlue], [], channel) { FlatMessageTimeline = true };
        var now = DateTimeOffset.UtcNow.AddMinutes(-30);
        var bigMd = string.Join("\n\n", Enumerable.Range(1, 6).Select(n => $"Reply popup paragraph {n} keeps the row tall."));
        for (var i = 0; i < 10; i++)
            group.Append(new MessageItemViewModel(null, $"主楼 #{i}\n\n{bigMd}", now.AddMinutes(i)) { MessageId = Guid.NewGuid() });
        var originals = group.Items.OfType<MessageItemViewModel>().ToArray();
        var root = originals.Last();
        root.ReplyCount = 5;
        var replies = new List<MessageItemViewModel>();
        for (var i = 0; i < 5; i++)
        {
            var reply = new MessageItemViewModel(null, $"回复 #{i}\n\n{bigMd}", root.CreatedAt.AddSeconds(i + 1))
            {
                MessageId = Guid.NewGuid(),
                ParentMessageId = root.MessageId,
                ReplyToMessageId = i == 0 ? root.MessageId : replies[i - 1].MessageId,
                ChatRoot = root,
                ReplyToText = i == 0 ? $"回复主楼：{root.PreviewLine}" : $"回复 #{i - 1}：{replies[i - 1].PreviewLine}",
                SupportsReply = false
            };
            replies.Add(reply);
            group.Append(reply);
        }
        var topic = new ThreadViewModel(root, group.Name, channel, _ => []) { IsLoading = false, TimelineRoot = root };
        foreach (var reply in replies) topic.Append(reply);
        var opens = 0;
        group.ThreadOpener = message =>
        {
            Assert(ReferenceEquals(message, root), "reply entry opened the wrong topic");
            opens++;
            group.Thread = topic;
            return Task.CompletedTask;
        };
        var vm = new SingleGroupChatHost(group);
        var view = new ChatView { DataContext = vm };
        var win = new Window { Content = view, Width = 1100, Height = 760, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            win.Show();
            var host = (ChatHistoryHost)view.FindName("MessageHistory")!;
            var composer = (TextBox)view.FindName("Composer")!;
            WaitUntilPassive(() => !host.IsPreparing && host.ActiveList?.IsLoaded == true, 4000, "popup entry host ready");
            var list = host.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();
            Assert(group.ChatItems.OfType<MessageItemViewModel>().Select(m => m.MessageId)
                    .SequenceEqual(originals.Concat(replies).Select(m => m.MessageId)),
                "initial flat timeline lost chronological root/reply order");
            root.IsThreadFolded = false;
            ScrollToRootRow(list, viewer, root);
            var timelineBefore = group.ChatItems.ToArray();
            var offsetBefore = viewer.VerticalOffset;
            composer.Text = "打开浮窗前的草稿";
            var rootRow = (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(root)!;
            var entry = Descendants<Button>(rootRow).SingleOrDefault(b => b.Name == "ReplyThreadEntry" && b.IsVisible);
            Assert(entry is not null, "root ReplyThreadEntry button was not realized");
            Assert(view.FindName("StickyRoot") is not FrameworkElement { IsVisible: true }, "sticky root bar appeared for flat replies");
            Assert(!group.ChatItems.OfType<FlatThreadBarViewModel>().Any(), "flat replies created a thread fold bar");

            Invoke(entry!);
            var panel = WaitReplyPopup();
            AssertReplyPopupShowsTopic(panel, root, replies);
            Assert(opens == 1, $"ReplyThreadEntry opened the topic {opens} times instead of once");
            Assert(group.ChatItems.SequenceEqual(timelineBefore) && !root.IsThreadFolded
                && Math.Abs(viewer.VerticalOffset - offsetBefore) <= 1 && group.Draft == "打开浮窗前的草稿"
                && view.FindName("StickyRoot") is not FrameworkElement { IsVisible: true },
                "opening the root reply preview folded, reordered or moved the main timeline");
            ClickReplyPopupClose(panel);
            WaitUntilPassive(() => ReplyPopupView() is null, 3000, "reply popup did not close");
            Assert(group.ChatItems.SequenceEqual(timelineBefore) && !root.IsThreadFolded
                && Math.Abs(viewer.VerticalOffset - offsetBefore) <= 1 && group.Draft == "打开浮窗前的草稿",
                "closing the reply preview moved the main timeline or lost the draft");

            // A reply keeps its own ChatRootLink; it must not also expose the root-only entry.
            var reply = replies[^1];
            Pump(view.JumpToMessageAsync(group, reply.MessageId!.Value, CancellationToken.None));
            WaitUntilPassive(() => RootRowVisible(list, viewer, reply), 2000, "reply row in viewport");
            Drain();
            var replyRow = (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(reply)!;
            Assert(!Descendants<Button>(replyRow).Any(b => b.Name == "ReplyThreadEntry" && b.IsVisible),
                "a reply still exposed the root-only ReplyThreadEntry");
            var rootLink = Descendants<Button>(replyRow).SingleOrDefault(b => b.Name == "ChatRootLink" && b.IsVisible);
            Assert(rootLink is not null, "reply ChatRootLink was not realized");
            offsetBefore = viewer.VerticalOffset;
            Invoke(rootLink!);
            WaitUntilPassive(() => opens == 2, 2000, "reply root opener was not invoked");
            Assert(group.Thread == topic && rootLink!.IsLoaded, "reply anchor unloaded while opening the topic");
            panel = WaitReplyPopup();
            AssertReplyPopupShowsTopic(panel, root, replies);
            Assert(opens == 2, $"reply ChatRootLink opened the topic {opens} times instead of twice overall");
            Assert(group.ChatItems.SequenceEqual(timelineBefore) && !root.IsThreadFolded
                && Math.Abs(viewer.VerticalOffset - offsetBefore) <= 1 && group.Draft == "打开浮窗前的草稿",
                "opening the reply's root preview folded, reordered or moved the main timeline");
            ClickReplyPopupClose(panel);
            WaitUntilPassive(() => ReplyPopupView() is null, 3000, "reply root popup did not close");
            Assert(group.ChatItems.SequenceEqual(timelineBefore)
                && Math.Abs(viewer.VerticalOffset - offsetBefore) <= 1
                && view.FindName("StickyRoot") is not FrameworkElement { IsVisible: true },
                "closing the reply's root preview moved the main timeline or showed a sticky root");

            // Scrolling through the full reply chain must not pin the root above the reader.
            WheelUp(viewer, repeats: 4);
            Assert(view.FindName("StickyRoot") is not FrameworkElement { IsVisible: true },
                "scrolling inside a flat reply chain showed a sticky root");
            Assert(group.ChatItems.SequenceEqual(timelineBefore) && !root.IsThreadFolded,
                "scrolling through flat replies changed their order or folded the root");
        }
        finally
        {
            win.Close();
        }
    }

    /// <summary>
    /// 2a: a confirmed flat reply is revealed in the main timeline without another Hub navigation.
    /// 2b: once the reader scrolls away during the pending ack, the ack must keep the reader's offset,
    /// must not fold or pin anything, and must settle the exact same single reply.
    /// </summary>
    private static void VerifyFlatReplyLateConfirmation()
    {
        var channel = new DelayMessageChannel(TimeSpan.FromMilliseconds(40));
        var group = new GroupViewModel("发送滚动回归", "固定测试", [Colors.Teal, Colors.CadetBlue], [], channel) { FlatMessageTimeline = true };
        var bigMd = string.Join("\n\n", Enumerable.Range(1, 12).Select(n => $"Paragraph {n} for tall reply layout."));
        var baseAt = DateTimeOffset.UtcNow.AddMinutes(-24);
        for (var i = 0; i < 24; i++)
        {
            group.Append(new MessageItemViewModel(null, $"主楼消息 #{i}\n\n{bigMd}", baseAt.AddMinutes(i))
            {
                MessageId = Guid.NewGuid()
            });
        }

        var root = group.Items.OfType<MessageItemViewModel>().Last();
        var replies = new List<MessageItemViewModel>();
        for (var i = 0; i < 3; i++)
        {
            var reply = new MessageItemViewModel(null, $"线程回复内容 #{i}\n\n{bigMd}", root.CreatedAt.AddSeconds(10 + i * 10))
            {
                MessageId = Guid.NewGuid(),
                ParentMessageId = root.MessageId,
                ReplyToMessageId = i == 0 ? root.MessageId : replies[i - 1].MessageId,
                ChatRoot = root,
                ReplyToText = i == 0 ? $"回复主楼：{root.PreviewLine}" : $"回复 #{i - 1}：{replies[i - 1].PreviewLine}",
                SupportsReply = false
            };
            replies.Add(reply);
            group.Append(reply);
            group.Append(new MessageItemViewModel(null, $"时间线混排主楼 #{i}\n\n{bigMd}", root.CreatedAt.AddSeconds(15 + i * 10))
            {
                MessageId = Guid.NewGuid()
            });
        }
        root.ReplyCount = replies.Count;
        var vm = new SingleGroupChatHost(group);
        var view = new ChatView { DataContext = vm };
        var win = new Window { Content = view, Width = 1100, Height = 760, ShowActivated = false, ShowInTaskbar = false };
        var failures = new List<string>();
        try
        {
            win.Show();
            var host = (ChatHistoryHost)view.FindName("MessageHistory")!;
            var composer = (TextBox)view.FindName("Composer")!;
            WaitUntilPassive(() => !host.IsPreparing && host.ActiveList?.IsLoaded == true, 4000, "late-ack host ready");
            var list = host.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();

            // 2a: no user scroll away. Confirmation keeps the exact reply once and visible.
            ScrollToRootRow(list, viewer, root);
            var navBefore = vm.NavigationRequests;
            var gateA = new TaskCompletionSource<SendOutcome>();
            channel.NextGate = gateA.Task;
            group.ReplyCommand.Execute(root);
            const string bodyA = "扁平时间线确认后应本地定位的回复 A";
            composer.Text = bodyA;
            PressEnter(composer);
            WaitUntilPassive(() => group.Items.OfType<MessageItemViewModel>().Any(m => m.Body == bodyA), 2000, "flat reply A not appended");
            var replyA = group.Items.OfType<MessageItemViewModel>().Single(m => m.Body == bodyA);
            Assert(replyA.SendState == SendState.Pending && replyA.ParentMessageId == root.MessageId
                && replyA.ReplyToMessageId == root.MessageId && replyA.ChatRoot == root
                && !root.IsThreadFolded && group.ChatItems.Contains(replyA)
                && group.ChatItems.OfType<MessageItemViewModel>().Last() == replyA
                && !string.IsNullOrEmpty(replyA.ReplyToText),
                "pending flat reply A lost its chronological position, root/target or folded the root");
            WaitUntilPassive(() => list.ItemContainerGenerator.ContainerFromItem(replyA) is FrameworkElement { IsVisible: true } row
                && IsVisibleInViewer(BoundsInViewer(row, viewer), viewer, 24), 4000, "pending flat reply A was not revealed");
            Drain();
            Thread.Sleep(120);
            Drain();
            // The sending indicator can change the last row's height. A reader following the tail
            // should stay the same distance from the bottom even if the extent changes.
            var tailGap = viewer.ScrollableHeight - viewer.VerticalOffset;
            gateA.SetResult(new SendOutcome(SendState.Received, Guid.NewGuid()));
            WaitUntilPassive(() => replyA.SendState == SendState.Received && replyA.MessageId is not null, 4000,
                "confirmed flat reply A did not settle");
            Drain();
            Thread.Sleep(200);
            Drain();
            if (vm.NavigationRequests != navBefore)
                failures.Add($"confirmation navigated the main host ({navBefore}->{vm.NavigationRequests})");
            var confirmedGap = viewer.ScrollableHeight - viewer.VerticalOffset;
            if (Math.Abs(confirmedGap - tailGap) > 2)
                failures.Add($"confirmation changed tail distance ({tailGap:F1}->{confirmedGap:F1})");
            if (group.Items.OfType<MessageItemViewModel>().Count(item => item.ClientMessageId == replyA.ClientMessageId) != 1
                || group.ChatItems.OfType<MessageItemViewModel>().Count(item => ReferenceEquals(item, replyA)) != 1)
                failures.Add("reply A was appended more than once");
            if (root.IsThreadFolded || replyA.ParentMessageId != root.MessageId || replyA.ReplyToMessageId != root.MessageId
                || replyA.ChatRoot != root
                || list.ItemContainerGenerator.ContainerFromItem(replyA) is not FrameworkElement confirmedRow
                || !IsVisibleInViewer(BoundsInViewer(confirmedRow, viewer), viewer, 24))
            {
                failures.Add("confirmed reply A lost its root/target or visibility");
            }
            if (view.FindName("StickyRoot") is FrameworkElement { IsVisible: true })
                failures.Add("reply A confirmation showed a sticky root");

            // 2b: target an actual reply, scroll away while the ack is held, then release.
            ChatScroll.ScrollToEnd(list);
            WaitUntilPassive(() => viewer.ScrollableHeight - viewer.VerticalOffset <= 1, 2000, "list not at bottom before late-ack send");
            var gateB = new TaskCompletionSource<SendOutcome>();
            channel.NextGate = gateB.Task;
            group.ReplyCommand.Execute(replies[1]);
            const string bodyB = "扁平时间线确认前用户已滚走的回复 B";
            composer.Text = bodyB;
            PressEnter(composer);
            WaitUntilPassive(() => group.Items.OfType<MessageItemViewModel>().Any(m => m.Body == bodyB), 2000, "flat reply B not appended");
            var replyB = group.Items.OfType<MessageItemViewModel>().Single(m => m.Body == bodyB);
            Assert(replyB.SendState == SendState.Pending && replyB.ParentMessageId == root.MessageId
                && replyB.ReplyToMessageId == replies[1].MessageId && replyB.ChatRoot == root
                && !root.IsThreadFolded && group.ChatItems.Contains(replyB),
                "pending flat reply B lost its root, actual target or folded the root");

            WheelUp(viewer, repeats: 8);
            WaitUntilPassive(() => viewer.ScrollableHeight - viewer.VerticalOffset >= 120 && !ChatScroll.FollowsEnd(list),
                2000, "reader did not leave the bottom before the delayed receipt");
            var offset1 = viewer.VerticalOffset;
            gateB.SetResult(new SendOutcome(SendState.Received, Guid.NewGuid()));
            WaitUntilPassive(() => replyB.SendState == SendState.Received && replyB.MessageId is not null, 3000,
                "late ack did not settle reply B");
            Drain();
            Thread.Sleep(250);
            Drain();

            if (root.IsThreadFolded)
                failures.Add("late ack folded the flat root");
            if (view.FindName("StickyRoot") is FrameworkElement { IsVisible: true })
                failures.Add("late ack showed a sticky root");
            if (Math.Abs(viewer.VerticalOffset - offset1) > 2)
                failures.Add($"late ack moved the reader ({offset1:F1}->{viewer.VerticalOffset:F1})");
            if (replyB.IsFailed)
                failures.Add("late ack marked reply B failed");
            if (group.Items.OfType<MessageItemViewModel>().Count(item => item.ClientMessageId == replyB.ClientMessageId) != 1
                || group.ChatItems.OfType<MessageItemViewModel>().Count(item => ReferenceEquals(item, replyB)) != 1)
                failures.Add("reply B was appended more than once");
            if (replyB.ParentMessageId != root.MessageId || replyB.ReplyToMessageId != replies[1].MessageId
                || replyB.ChatRoot != root)
                failures.Add("late ack changed reply B's root or actual target");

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
    /// normal local-confirmation entry, leave exactly one flat reply in its chronological place with the
    /// stored id, preserve root and actual target, and not ask the host to navigate or query again.
    /// </summary>
    private static void VerifyEventBeforeAckKeepsSingleBubble()
    {
        var channel = new DelayMessageChannel(TimeSpan.FromMilliseconds(40));
        var group = new GroupViewModel("事件先到回归", "固定测试", [Colors.Teal, Colors.CadetBlue], [], channel) { FlatMessageTimeline = true };
        var bigMd = string.Join("\n\n", Enumerable.Range(1, 10).Select(n => $"Event-first paragraph {n}."));
        var baseAt = DateTimeOffset.UtcNow.AddMinutes(-12);
        for (var i = 0; i < 12; i++)
        {
            group.Append(new MessageItemViewModel(null, $"事件先到用例主楼 #{i}\n\n{bigMd}", baseAt.AddMinutes(i))
            {
                MessageId = Guid.NewGuid()
            });
        }

        var root = group.Items.OfType<MessageItemViewModel>().Last();
        var existing = new MessageItemViewModel(null, "事件先到用例的实际回复目标", root.CreatedAt.AddSeconds(2))
        {
            MessageId = Guid.NewGuid(),
            ParentMessageId = root.MessageId,
            ReplyToMessageId = root.MessageId,
            ChatRoot = root,
            ReplyToText = $"回复主楼：{root.PreviewLine}",
            SupportsReply = false
        };
        root.ReplyCount = 1;
        group.Append(existing);
        var vm = new SingleGroupChatHost(group);
        var view = new ChatView { DataContext = vm };
        var win = new Window { Content = view, Width = 1100, Height = 760, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            win.Show();
            var host = (ChatHistoryHost)view.FindName("MessageHistory")!;
            var composer = (TextBox)view.FindName("Composer")!;
            WaitUntilPassive(() => !host.IsPreparing && host.ActiveList?.IsLoaded == true, 4000, "event-first host ready");
            var list = host.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();
            WaitUntilPassive(() => viewer.ScrollableHeight - viewer.VerticalOffset <= 1, 2000, "event-first list not at bottom");
            var navBefore = vm.NavigationRequests;

            var gate = new TaskCompletionSource<SendOutcome>();
            channel.NextGate = gate.Task;
            group.ReplyCommand.Execute(existing);
            const string body = "同 ClientMessageId 的事件先到回复";
            composer.Text = body;
            PressEnter(composer);
            WaitUntilPassive(() => group.Items.OfType<MessageItemViewModel>().Any(m => m.Body == body), 2000,
                "event-first local reply not appended");
            var local = group.Items.OfType<MessageItemViewModel>().Single(m => m.Body == body);
            Assert(local.SendState == SendState.Pending && local.ParentMessageId == root.MessageId
                && local.ReplyToMessageId == existing.MessageId && local.ChatRoot == root
                && !string.IsNullOrEmpty(local.ReplyToText) && group.ChatItems.Contains(local)
                && group.ChatItems.OfType<MessageItemViewModel>().Last() == local
                && group.Items.OfType<MessageItemViewModel>().Count(m => m.Body == body) == 1,
                "event-first pending reply lost its timeline placement, root or actual target");
            WaitUntilPassive(() => list.ItemContainerGenerator.ContainerFromItem(local) is FrameworkElement { IsVisible: true },
                3000, "event-first reply not realized in timeline");

            var storedId = Guid.NewGuid();
            var stored = new MessageView
            {
                MessageId = storedId,
                ClientMessageId = local.ClientMessageId.ToString("N"),
                ProjectId = Guid.NewGuid(),
                ThreadId = root.MessageId!.Value,
                ParentMessageId = root.MessageId,
                ReplyToMessageId = existing.MessageId,
                AuthorPrincipalId = "fixed-user",
                AuthorAgentId = null,
                Body = local.Body,
                Kind = "text",
                Mentions = [],
                CreatedAt = local.CreatedAt,
                BranchId = Guid.NewGuid()
            };

            Assert(ProjectConnection.ConfirmLocalMessage(group.Items.OfType<MessageItemViewModel>(), stored),
                "normal merge entry did not confirm the local reply by ClientMessageId");
            Assert(local.MessageId == storedId && local.SendState == SendState.Received
                && local.ParentMessageId == root.MessageId && local.ReplyToMessageId == existing.MessageId
                && local.ChatRoot == root,
                "event projection did not win over the pending local bubble or changed its targets");

            gate.SetResult(new SendOutcome(SendState.Received, Guid.NewGuid()));
            WaitUntilPassive(() => local.SendState == SendState.Received && local.MessageId == storedId, 3000,
                "event-first acknowledgement changed the stored identity");
            Drain();
            Thread.Sleep(200);
            Drain();

            var bubbles = group.Items.OfType<MessageItemViewModel>().Where(m => m.Body == body).ToList();
            Assert(bubbles.Count == 1 && ReferenceEquals(bubbles[0], local)
                && group.ChatItems.OfType<MessageItemViewModel>().Count(m => m.Body == body) == 1
                && local.ClientMessageId == bubbles[0].ClientMessageId && local.MessageId == storedId,
                "event + ack left duplicate or replaced the local reply bubble");
            Assert(vm.NavigationRequests == navBefore,
                $"event-first confirmation asked the host to navigate ({navBefore}->{vm.NavigationRequests})");
            Assert(!group.ChatItems.OfType<FlatThreadBarViewModel>().Any(),
                "event-first confirmation created a thread fold bar");
            Assert(list.ItemContainerGenerator.ContainerFromItem(local) is FrameworkElement eventRow
                && IsVisibleInViewer(BoundsInViewer(eventRow, viewer), viewer, 24),
                "event-first reply left the viewport after its confirmation");
        }
        finally
        {
            win.Close();
        }
    }

    private static void AssertReplyPopupShowsTopic(FrameworkElement panel, MessageItemViewModel root, IReadOnlyList<MessageItemViewModel> replies)
    {
        var list = Descendants<ListBox>(panel).SingleOrDefault(control => control.Name == "ReplyThreadPopupList");
        Assert(list is not null, "reply popup list missing");
        var expected = new Guid?[] { root.MessageId }.Concat(replies.Select(reply => reply.MessageId)).ToArray();
        var actual = list!.Items.OfType<MessageItemViewModel>().Select(message => message.MessageId).ToArray();
        Assert(actual.SequenceEqual(expected), $"reply popup mixed topics or reordered messages (expected {expected.Length}, saw {actual.Length})");
    }

    private static FrameworkElement? ReplyPopupView()
    {
        foreach (var source in PresentationSource.CurrentSources.OfType<HwndSource>())
        {
            if (source.IsDisposed || source.RootVisual is null) continue;
            // The previous popup can still have an HWND during its fade-out after it detached.
            var found = Descendants<ReplyThreadPopupView>(source.RootVisual)
                .FirstOrDefault(element => element is { IsVisible: true, Items: not null });
            if (found is not null) return found;
        }
        return null;
    }

    private static FrameworkElement WaitReplyPopup()
    {
        WaitUntilPassive(() => ReplyPopupView() is { ActualWidth: > 0 }, 3000, "reply popup did not open");
        Drain();
        return ReplyPopupView() ?? throw new InvalidOperationException("reply popup disappeared");
    }

    private static void ClickReplyPopupClose(FrameworkElement panel)
    {
        var close = Descendants<Button>(panel)
            .SingleOrDefault(button => button.Name == "ReplyThreadPopupClose" && button.IsVisible);
        Assert(close is not null, "reply popup close button missing");
        Invoke(close!);
        Drain();
    }

    /// <summary>
    /// Large flat timeline virtualization regression: main posts and 18 replies share one virtualized
    /// list, locating a deep reply realizes only nearby rows, no sticky root appears, inserting a late
    /// reply preserves the reading anchor, jumping back to the root works through the same navigation
    /// path, and prepending older replies inserts them once in chronological order.
    /// </summary>
    private static void VerifyLargeTimelineVirtualizationAndAnchors()
    {
        var channel = new DelayMessageChannel(TimeSpan.FromMilliseconds(20));
        var group = new GroupViewModel("大量回复虚拟化回归", "固定测试", [Colors.Teal, Colors.CadetBlue], [], channel) { FlatMessageTimeline = true };
        var mediumMd = string.Join("\n\n", Enumerable.Range(1, 5).Select(n => $"Large-thread paragraph {n} for realistic bubble height."));
        var rootAt = DateTimeOffset.UtcNow.AddMinutes(-20);
        for (var i = 0; i < 15; i++)
            group.Append(new MessageItemViewModel(null, $"前置主楼 #{i}\n\n{mediumMd}", rootAt.AddMinutes(-20 + i))
            { MessageId = Guid.NewGuid() });

        var root = new MessageItemViewModel(null, "带 18 条回复的主楼原消息", rootAt) { MessageId = Guid.NewGuid() };
        group.Append(root);
        var replies = new List<MessageItemViewModel>();
        for (var i = 0; i < 18; i++)
        {
            var reply = new MessageItemViewModel(null, $"线程回复 #{i}\n\n{mediumMd}", rootAt.AddSeconds(20 + i * 30))
            {
                MessageId = Guid.NewGuid(),
                ParentMessageId = root.MessageId,
                ReplyToMessageId = i == 0 ? root.MessageId : replies[i - 1].MessageId,
                ChatRoot = root,
                ReplyToText = i == 0 ? $"回复主楼：{root.PreviewLine}" : $"回复 #{i - 1}：{replies[i - 1].PreviewLine}",
                SupportsReply = false
            };
            replies.Add(reply);
            group.Append(reply);
            if (i < 15)
                group.Append(new MessageItemViewModel(null, $"后续主楼 #{i}\n\n{mediumMd}", rootAt.AddSeconds(35 + i * 30))
                { MessageId = Guid.NewGuid() });
        }
        root.ReplyCount = replies.Count;
        var vm = new SingleGroupChatHost(group);
        var view = new ChatView { DataContext = vm };
        var win = new Window { Content = view, Width = 1100, Height = 760, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            win.Show();
            var host = (ChatHistoryHost)view.FindName("MessageHistory")!;
            WaitUntilPassive(() => !host.IsPreparing && host.ActiveList?.IsLoaded == true, 4000, "large-timeline host ready");
            var list = host.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();

            // 1) Jump from bottom to a deep reply interleaved with main posts.
            var deepReply = replies[10];
            Assert(list.ItemContainerGenerator.ContainerFromItem(deepReply) is null,
                "test setup requires a deep reply that is initially virtualized away");
            var jumpTask = view.JumpToMessageAsync(group, deepReply.MessageId!.Value, CancellationToken.None);
            WaitUntilPassive(() => jumpTask.IsCompleted, 4000, "jump to deep reply timed out");
            jumpTask.GetAwaiter().GetResult();
            Drain();
            var deepElement = list.ItemContainerGenerator.ContainerFromItem(deepReply) as FrameworkElement;
            Assert(deepElement is { IsVisible: true } && IsVisibleInViewer(BoundsInViewer(deepElement, viewer), viewer, 24),
                $"deep reply was not visible after navigation (top={deepElement?.TranslatePoint(default, viewer).Y:F1}, viewport={viewer.ViewportHeight:F1})");
            Assert(Math.Abs(deepElement!.TranslatePoint(default, viewer).Y - 24) <= 1,
                $"deep reply was not aligned to the viewport inset (top={deepElement.TranslatePoint(default, viewer).Y:F1})");
            var realizedBodies = Descendants<SelectableMessage>(list).Count(body => body.Name == "BodyText");
            Assert(realizedBodies <= 10, $"flat replies were not virtualized: realized BodyText count={realizedBodies}");
            Assert(list.ItemContainerGenerator.ContainerFromItem(root) is null,
                "far-above root container stayed realized instead of virtualizing while viewing a deep reply");
            Assert(view.FindName("StickyRoot") is not FrameworkElement { IsVisible: true },
                "sticky root bar appeared for a virtualized flat reply");
            Assert(ChatScroll.GetUnseenCount(list) == 0,
                $"navigation to a flat reply raised UnseenCount={ChatScroll.GetUnseenCount(list)}");

            // 2) A late reply inserted above the current anchor must not move the reader.
            var lateReply = new MessageItemViewModel(null, "更晚到达但时间更早的合成回复", deepReply.CreatedAt.AddSeconds(-15))
            {
                MessageId = Guid.NewGuid(),
                ParentMessageId = root.MessageId,
                ReplyToMessageId = replies[9].MessageId,
                ChatRoot = root,
                ReplyToText = $"回复 #{9}：{replies[9].PreviewLine}",
                SupportsReply = false
            };
            var anchorY = deepElement.TranslatePoint(default, viewer).Y;
            group.InsertTimelineChronologically(lateReply, lateReply.CreatedAt);
            WaitUntilPassive(() => group.ChatItems.OfType<MessageItemViewModel>().Any(item => ReferenceEquals(item, lateReply)),
                2000, "late reply was not projected into the timeline");
            Drain();
            Thread.Sleep(80);
            Drain();
            var chronological = group.ChatItems.OfType<MessageItemViewModel>().OrderBy(item => item.CreatedAt).Select(item => item.MessageId).ToList();
            Assert(group.ChatItems.OfType<MessageItemViewModel>().Select(item => item.MessageId).SequenceEqual(chronological),
                "late reply was inserted out of chronological order");
            Assert(group.ChatItems.OfType<MessageItemViewModel>().Count(item => ReferenceEquals(item, lateReply)) == 1,
                "late reply appeared more than once");
            var anchorElement = list.ItemContainerGenerator.ContainerFromItem(deepReply) as FrameworkElement;
            Assert(anchorElement is not null && Math.Abs(anchorElement.TranslatePoint(default, viewer).Y - anchorY) <= 2,
                $"late reply above the reader moved the visible reply ({anchorY:F1}->{anchorElement?.TranslatePoint(default, viewer).Y:F1})");
            Assert(Descendants<SelectableMessage>(list).Count(body => body.Name == "BodyText") <= 10,
                "late reply insertion defeated virtualization");
            Assert(ChatScroll.GetUnseenCount(list) == 0,
                $"late reply insertion raised UnseenCount={ChatScroll.GetUnseenCount(list)}");

            // 3) Returning to the root uses normal location, without a sticky bar.
            var rootJump = view.JumpToMessageAsync(group, root.MessageId!.Value, CancellationToken.None);
            WaitUntilPassive(() => rootJump.IsCompleted, 4000, "jump back to root timed out");
            rootJump.GetAwaiter().GetResult();
            Drain();
            Assert(RootRowVisible(list, viewer, root) && view.FindName("StickyRoot") is not FrameworkElement { IsVisible: true },
                "root navigation failed or showed a sticky root");
            Assert(group.Items.OfType<MessageItemViewModel>().Count(item => ReferenceEquals(item, deepReply)) == 1
                && group.Items.OfType<MessageItemViewModel>().Count(item => ReferenceEquals(item, root)) == 1,
                "jumping to the root duplicated or removed flat timeline rows");

            // 4) Prepending older replies keeps chronological order and bounded realization.
            var countBeforePrepend = list.Items.OfType<MessageItemViewModel>().Count();
            var older = Enumerable.Range(1, 5).Select(n => new MessageItemViewModel(null, $"更早的合成回复 #{n}", rootAt.AddMinutes(-10 - n))
            {
                MessageId = Guid.NewGuid(),
                ParentMessageId = root.MessageId,
                ReplyToMessageId = root.MessageId,
                ChatRoot = root,
                ReplyToText = $"回复主楼：{root.PreviewLine}",
                SupportsReply = false
            }).ToList();
            group.PrependTimeline(older.Select(reply => ((ChatItemViewModel)reply, reply.CreatedAt)).ToList(), -1);
            Drain();
            Thread.Sleep(80);
            Drain();
            Assert(list.Items.OfType<MessageItemViewModel>().Count() == countBeforePrepend + 5
                && older.All(reply => list.Items.Contains(reply)),
                "prepending older replies did not update the timeline projection");
            var chronologicalAfterPrepend = group.Items.OfType<MessageItemViewModel>().OrderBy(item => item.CreatedAt).Select(item => item.MessageId);
            Assert(group.ChatItems.OfType<MessageItemViewModel>().Select(item => item.MessageId).SequenceEqual(chronologicalAfterPrepend),
                "prepended older replies broke chronological order");
            Assert(Descendants<SelectableMessage>(list).Count(body => body.Name == "BodyText") <= 10,
                "prepending older replies defeated virtualization");
        }
        finally
        {
            win.Close();
        }
    }

    private static void ScrollToRootRow(ListBox list, ScrollViewer viewer, MessageItemViewModel root)
    {
        list.ScrollIntoView(root);
        WaitUntilPassive(() => list.ItemContainerGenerator.ContainerFromItem(root) is FrameworkElement, 2000, "root row realized");
        Drain();
        viewer.UpdateLayout();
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

}
