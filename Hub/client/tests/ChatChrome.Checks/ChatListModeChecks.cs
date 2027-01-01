using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Ellipse = System.Windows.Shapes.Ellipse;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.Localization;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Sessions;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.Views.Chat;

/// <summary>
/// Synthetic, desktop-only checks for the chat list presentation. The data is created in memory;
/// no user history or real command text is read or rendered.
/// </summary>
internal static class ChatListModeChecks
{
    internal static void CheckThreadChronology()
    {
        CheckDeferredChatStream();
        var now = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero).ToLocalTime();
        var friend = WorkPanelChecks.Friend("Synthetic author", Colors.Teal, Colors.SteelBlue);
        var channel = new Channel();
        var group = new GroupViewModel("Timeline", "", [Colors.Teal], [friend], channel) { ProjectId = Guid.NewGuid() };
        var roots = Enumerable.Range(0, 80).Select(i => new MessageItemViewModel(null, $"Root {i}", now.AddMinutes(i * 2))
            { MessageId = Guid.NewGuid() }).ToArray();
        foreach (var root in roots) group.AppendTimeline(root, root.CreatedAt);
        var thread = new ThreadViewModel(roots[0], group.Name, channel, _ => []) { IsLoading = false };
        MessageItemViewModel Reply(int minute) => new(friend, "Synthetic reply", now.AddMinutes(minute))
            { MessageId = Guid.NewGuid(), ParentMessageId = roots[0].MessageId };
        var first = Reply(5);
        thread.Append(first);
        roots[0].ReplyCount = 1;
        group.Thread = thread;
        var project = group.ProjectId.Value;
        using var feed = new TimelineActivitiesViewModel(new ServiceGateway(() => null, null), project, () => Guid.Empty);
        group.SetTimelineActivities(feed);
        var tool = new TimelineActivityView
        {
            Sequence = 1, ActivityId = "tool", MembershipId = friend.MembershipId!.Value, AgentId = friend.AgentId!.Value,
            BranchId = Guid.Empty, SessionKey = "synthetic", Kind = "tool", Subtype = "edit", Status = "observed",
            StartedAt = now.AddMinutes(3), ObservedAt = now.AddMinutes(3), TimeSource = "receiver_observed"
        };
        feed.ApplyPage(new(project, Guid.Empty, [tool], false, 1));
        var view = new ChatListView { Group = group, RenderCount = 100 };
        var window = Show(view, 760, 460);
        try
        {
            view.Filter!.Granularity = ChatListGranularity.Expanded;
            var list = (ListBox)view.FindName("Rows");
            var viewer = Descendants<ScrollViewer>(list).First();
            Pause(150);
            void VerifyOrder()
            {
                var rows = view.VisibleRows.Where(r => r is MessageItemViewModel or ChatListActivityRowViewModel).ToArray();
                Assert(rows.Take(5).SequenceEqual(new object[] { roots[0], roots[1], feed.Items.Single(), roots[2], first })
                    && rows.Count(r => r == first) == 1, "native replies or tools inherited the root's timeline position");
                Assert(group.ChatItems.OfType<MessageItemViewModel>().Take(4).SequenceEqual([roots[0], roots[1], roots[2], first])
                    && !first.IsChatChild && first.ChatRoot == roots[0] && first.ShowsChatRoot
                    && !group.ChatItems.OfType<FlatThreadBarViewModel>().Any(),
                    "legacy replies must appear in time order without a thread header");
            }
            VerifyOrder();
            roots[0].IsThreadFolded = true;
            VerifyOrder();
            roots[0].IsThreadFolded = false;
            VerifyOrder();
            Pause(120);
            viewer.ScrollToVerticalOffset(viewer.ScrollableHeight / 2);
            Pause(160);
            var anchor = Descendants<ListBoxItem>(list).First(row => row.DataContext is MessageItemViewModel
                && row.TranslatePoint(default, viewer).Y is >= 0 and < 200).DataContext;
            double Y() => ((FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(anchor)).TranslatePoint(default, viewer).Y;
            var top = Y();
            foreach (var minute in new[] { 9, 147 })
            {
                var late = Reply(minute);
                thread.Append(late);
                Pause(200);
                Assert(view.VisibleRows.IndexOf(late) == view.VisibleRows.IndexOf(roots[minute / 2]) + 1
                    && Math.Abs(top - Y()) <= 1, "a late reply was misplaced or shifted the reader");
            }
            HarnessHub.Client.Behaviors.ChatScroll.ScrollToEnd(list);
            Pause(160);
            var latest = Reply(161);
            thread.Append(latest);
            Pause(200);
            Assert(view.VisibleRows[^1] == latest && Math.Abs(viewer.ScrollableHeight - viewer.VerticalOffset) <= 1,
                "late native reply did not follow the end after returning to the bottom");
            // A newly loaded flat page takes precedence over a duplicate from the topic.
            var copy = new MessageItemViewModel(friend, first.Body, first.CreatedAt)
            {
                MessageId = first.MessageId, ParentMessageId = roots[0].MessageId
            };
            group.InsertTimelineChronologically(copy, copy.CreatedAt);
            Assert(group.ChatItems.OfType<MessageItemViewModel>().Single(m => m.MessageId == first.MessageId) == copy,
                "a duplicate from the topic replaced the main timeline object");
            group.FlatMessageTimeline = true;
            var before = group.ChatItems.ToArray();
            var outsidePage = Reply(162);
            thread.Append(outsidePage);
            Pause(100);
            Assert(group.ChatItems.SequenceEqual(before) && !view.VisibleRows.OfType<MessageItemViewModel>().Contains(outsidePage),
                "a popup-only reply appeared in the main timeline");
            Console.WriteLine("PASS: mixed timeline order, duplicate replies, independent topic pages and end follow");
        }
        finally { window.Close(); }
    }

    private static void CheckDeferredChatStream()
    {
        var friend = WorkPanelChecks.Friend("Synthetic author", Colors.Teal, Colors.SteelBlue);
        var channel = new Channel();
        var group = new GroupViewModel("Timeline", "", [Colors.Teal], [friend], channel) { FlatMessageTimeline = true };
        var now = DateTimeOffset.UtcNow;
        var root = new MessageItemViewModel(null, "Root", now) { MessageId = Guid.NewGuid() };
        var last = new MessageItemViewModel(friend, "Tail", now.AddSeconds(4)) { MessageId = Guid.NewGuid() };
        group.AppendTimeline(root, now);
        group.AppendTimeline(last, last.CreatedAt);
        var rows = group.ChatItems;
        var before = rows.ToArray();
        var anchorRequests = 0;
        ((HarnessHub.Client.Behaviors.ChatScroll.IScrollAnchorPolicy)rows).PreserveViewportRequested += _ => anchorRequests++;
        var reply = new MessageItemViewModel(friend, "Reply", now.AddSeconds(1))
        {
            MessageId = Guid.NewGuid(), ParentMessageId = root.MessageId, ReplyToMessageId = root.MessageId
        };
        var after = new MessageItemViewModel(friend, "After", now.AddSeconds(5)) { MessageId = Guid.NewGuid() };
        var action = ReceiverKeys.ActionId(Guid.NewGuid());
        using (group.DeferChatStreamRefresh())
        {
            group.AppendTimeline(after, after.CreatedAt);
            using (group.DeferChatStreamRefresh()) group.InsertTimelineChronologically(reply, reply.CreatedAt);
            group.DefaultTurnAnchorResolver.SetTurnAttribution(null, friend.MembershipId!.Value, friend.AgentId!.Value,
                action, reply.MessageId, reply.MessageId);
            friend.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
                ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = action, StartedAt = now },
                ReportedAt = now, ExpiresAt = now.AddMinutes(5)
            }, true, now));
            group.RefreshChatStream();
            Assert(rows.SequenceEqual(before) && group.FindTimelineMessage(reply.MessageId.Value) == reply,
                "batch published an intermediate projection or delayed the source index");
        }
        Assert(rows.OfType<MessageItemViewModel>().SequenceEqual([root, reply, last, after])
            && reply.IsGroupStart && !after.IsGroupStart && reply.ChatRoot == root && anchorRequests == 1
            && group.ChatStream.ActiveBubbles.Single(b => b.ActionId == action).AnchorRootMessageId == reply.MessageId,
            "batch lost chronology, message grouping, scroll preservation or activity attribution");

        var cards = Enumerable.Range(0, 3).Select(i => ApprovalRunChecks.Card(i)).ToArray();
        foreach (var card in cards) group.Items.Add(card);
        var run = group.TimelineItems.OfType<ApprovalRunViewModel>().Single();
        var cardRoot = new MessageItemViewModel(null, "Approval", now) { MessageId = cards[0].MessageId };
        group.Thread = new ThreadViewModel(cardRoot, group.Name, channel, _ => []);
        group.RebindOpenThreadRoots();
        Assert(!run.IsCardExpanded && group.Thread.TimelineRoot == run, "reading the topic expanded the approval group");
        Assert(group.ResolveTimelineLocation(cards[0].MessageId)?.Target == cards[0] && run.IsCardExpanded,
            "explicit card navigation did not reveal the approval");
    }

    internal static void CheckRenderWindow()
    {
        var friends = Enumerable.Range(0, 3).Select(i => WorkPanelChecks.Friend($"Member {i}", Colors.Teal, Colors.SteelBlue)).ToArray();
        var project = Guid.NewGuid();
        var group = new GroupViewModel("Timeline", "", [Colors.Teal], friends, new Channel()) { ProjectId = project };
        var now = DateTimeOffset.Now.AddHours(-4);
        var messages = Enumerable.Range(0, 64).Select(i => new MessageItemViewModel(null, $"Row {i}", now.AddMinutes(i))
            { MessageId = Guid.NewGuid() }).ToArray();
        foreach (var message in messages) group.AppendTimeline(message, message.CreatedAt);
        using var feed = new TimelineActivitiesViewModel(new ServiceGateway(() => null, null), project, () => Guid.Empty);
        group.SetTimelineActivities(feed);
        var host = new ChatFixture(group);
        var chat = new ChatView { DataContext = host };
        var window = Show(chat, 960, 520);
        try
        {
            window.Left = SystemParameters.WorkArea.Left + 24;
            window.Top = SystemParameters.WorkArea.Top + 16;
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            chat.SetListMode(true);
            Pause(180);
            var surface = (ChatListView)chat.FindName("ListSurface");
            var list = (ListBox)surface.FindName("Rows");
            var viewer = Descendants<ScrollViewer>(list).First();
            var filter = (ToggleButton)chat.FindName("ListFilterButton");
            var popup = (Popup)chat.FindName("ListFilterPopup");
            static int Realized(ItemsControl items) => Enumerable.Range(0, items.Items.Count)
                .Count(i => items.ItemContainerGenerator.ContainerFromIndex(i) != null);
            static Rect Screen(FrameworkElement element) => new(element.PointToScreen(default),
                element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight)));
            void CheckCount(int count) => Assert(surface.VisibleRows.OfType<MessageItemViewModel>().SequenceEqual(messages.TakeLast(count)),
                $"expected latest {count} rows, got {surface.VisibleRows.OfType<MessageItemViewModel>().Count()}");
            CheckCount(20);
            var realized = Realized(list);
            Assert(VirtualizingPanel.GetCacheLength(list) == new VirtualizationCacheLength(0), "unexpected outer cache");
            Console.WriteLine($"Initial cache={VirtualizingPanel.GetCacheLength(list)} viewport={viewer.ViewportHeight} extent={viewer.ExtentHeight} offset={viewer.VerticalOffset}");
            Assert(realized is > 0 and < 20 && viewer.VerticalOffset >= viewer.ScrollableHeight - 1, "initial window was not virtualized at the tail");
            var tail = list.ItemContainerGenerator.ContainerFromItem(messages[^1]);
            var changes = 0;
            surface.VisibleRows.CollectionChanged += (_, _) => changes++;
            for (var i = 0; i < 3; i++)
            {
                filter.IsChecked = true;
                filter.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Drain();
                Assert(popup.IsOpen, "filter did not open");
                var button = Screen(filter);
                var card = Screen((FrameworkElement)popup.Child);
                Console.WriteLine($"960x520 button={button} popup={card} realized={realized}/20");
                Assert(button.Right > card.Left && button.Left < card.Right &&
                    Math.Min(Math.Abs(button.Bottom - card.Top), Math.Abs(button.Top - card.Bottom)) <= 2, "filter detached from button");
                var combo = Descendants<ComboBox>(popup.Child).Single(c => c.Name == "TimelineRenderCount");
                Assert(Equals(combo.SelectedItem, 20), "filter lost render count");
                if (i == 2)
                {
                    combo.IsDropDownOpen = true;
                    Drain();
                    Assert(popup.IsOpen && combo.IsDropDownOpen, "render count choices did not open");
                    combo.SelectedItem = 10;
                    combo.IsDropDownOpen = false;
                    Drain();
                    CheckCount(10);
                    Assert(host.Settings.TimelineRenderCount == 10, "render count did not update local preferences");
                    combo.SelectedItem = 20;
                }
                filter.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(filter), 0, Key.Escape)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                Pause(100);
                Assert(!popup.IsOpen && filter.IsChecked == false, "Escape did not close filter");
                if (i < 2) Assert(changes == 0 && tail != null && ReferenceEquals(tail, list.ItemContainerGenerator.ContainerFromItem(messages[^1])),
                    "filter toggles recreated timeline rows");
            }
            CheckCount(20);
            foreach (var count in new[] { 40, 60, 64 })
            {
                viewer.ScrollToTop();
                Pause(120);
                var first = surface.VisibleRows.OfType<MessageItemViewModel>().First();
                double Y() => (list.ItemContainerGenerator.ContainerFromItem(first) as FrameworkElement)?.TranslatePoint(default, viewer).Y ?? double.NaN;
                var y = Y();
                var earlier = Descendants<Button>(list).Single(b => b.Name == "ShowEarlier" && b.IsVisible);
                earlier.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Pause(150);
                CheckCount(count);
                Console.WriteLine($"count={count}, anchor={y}->{Y()}, offset={viewer.VerticalOffset}, realized={Realized(list)}");
                Assert(Math.Abs(Y() - y) <= 1, $"earlier batch shifted the reader from {y} to {Y()}");
            }
            Console.WriteLine($"Earlier batches 20/40/60/64, realized={Realized(list)}/64");
            Assert(Realized(list) < 20, "older batches realized the entire list");
            host.Settings.TimelineRenderCount = 10;
            Pause(150);
            Assert(surface.RevealMessage(messages[2].MessageId!.Value), "older target missing outside window");
            Pause(180);
            Assert(list.ItemContainerGenerator.ContainerFromItem(messages[2]) != null, "earlier target was not realized");

            host.Settings.TimelineRenderCount = 20;
            var children = Enumerable.Range(0, 64).Select(i => new MessageItemViewModel(friends[0], $"Grouped {i}", now.AddMinutes(90 + i))
                { MessageId = Guid.NewGuid() }).ToArray();
            foreach (var child in children) group.AppendTimeline(child, child.CreatedAt);
            Pause(180);
            var run = surface.VisibleRows.OfType<ChatListActivityGroupViewModel>().Single();
            list.ScrollIntoView(run);
            Pause(120);
            var container = (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(run);
            var toggle = Descendants<Button>(container).Single(b => b.Name == "RowButton");
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Pause(180);
            var details = Descendants<ItemsControl>(container).Single(c => c.Name == "Details");
            Assert(!HasInnerScrollViewer(container),
                "expanded activity group must not create an inner ScrollViewer (single outer scrollbar only)");
            var showMore = Descendants<Button>(container).Single(b => b.Name == "ShowRemainingButton");
            Assert(details.Items.Count == ChatListActivityGroupViewModel.InitialVisibleLimit
                && showMore.IsVisible && run.HiddenItemCount == 64 - ChatListActivityGroupViewModel.InitialVisibleLimit,
                $"expanded 64-item group did not cap initial inline rows with ShowRemainingButton (visible={details.Items.Count}, hidden={run.HiddenItemCount})");
            Assert(surface.RevealMessage(children[1].MessageId!.Value), "earlier grouped target missing");
            Pause(200);
            Assert(details.ItemContainerGenerator.ContainerFromItem(children[1]) is FrameworkElement target && target.IsVisible,
                "earlier grouped target not realized after RevealMessage");
            // Revealing an item beyond InitialVisibleLimit (e.g. index 40) unfolds remaining inline items without an inner scrollbar.
            Assert(surface.RevealMessage(children[40].MessageId!.Value), "later grouped target missing");
            Pause(200);
            Assert(details.Items.Count == 64 && !showMore.IsVisible && !HasInnerScrollViewer(container),
                "revealing child beyond initial cap did not unfold remaining inline items cleanly");
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Pause(100);
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Pause(150);
            Assert(ReferenceEquals(details, Descendants<ItemsControl>(container).Single(c => c.Name == "Details"))
                && details.Items.Count == ChatListActivityGroupViewModel.InitialVisibleLimit && showMore.IsVisible,
                "reopening collapsed group did not reset inline cap cleanly");
            run.IsExpanded = false;
            var boundary = new MessageItemViewModel(null, "Next", now.AddMinutes(170)) { MessageId = Guid.NewGuid() };
            group.AppendTimeline(boundary, boundary.CreatedAt);
            viewer.ScrollToEnd();
            Pause(120);

            void Revise(int batch)
            {
                var updates = friends.Select((friend, i) => new TimelineActivityView
                {
                    ActivityId = $"activity-{i}", Sequence = batch * 3 + i + 1, AgentId = friend.AgentId!.Value,
                    MembershipId = friend.MembershipId!.Value, BranchId = Guid.Empty, SessionKey = "synthetic",
                    Kind = "tool", Subtype = "read", Status = ReceiverWorkItemStatuses.Running,
                    Summary = $"Revision {batch}", StartedAt = now.AddMinutes(180 + i),
                    ObservedAt = now.AddMinutes(180 + i).AddSeconds(batch), TimeSource = "receiver_observed"
                }).ToArray();
                feed.ApplyPage(new(project, Guid.Empty, updates, false, updates[^1].Sequence));
            }
            Revise(0);
            Drain();
            list.ScrollIntoView(feed.Items[^1]);
            Pause(150);
            var prior = feed.Items.Select(item => list.ItemContainerGenerator.ContainerFromItem(item)).ToArray();
            Assert(prior.Length == 3 && prior.All(row => row != null), "burst setup did not realize all three activities");
            var before = surface.RebuildCount;
            changes = 0;
            for (var batch = 1; batch <= 20; batch++) Revise(batch);
            Pause(180);
            var latest = surface.VisibleRows.OfType<ChatListActivityRowViewModel>().ToArray();
            var reused = latest.Zip(prior).Count(pair => ReferenceEquals(pair.Second, list.ItemContainerGenerator.ContainerFromItem(pair.First)));
            Console.WriteLine($"Burst: rebuilds={surface.RebuildCount - before}, notifications={changes}, retained={reused}/3");
            Assert(surface.RebuildCount == before + 1 && changes == 0 && reused == 3,
                "twenty revision batches did not coalesce");
            Assert(latest.Select(item => item.View.Sequence).SequenceEqual(new long[] { 61, 62, 63 })
                && latest.All(item => list.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement row
                    && Descendants<TextBlock>(row).Any(text => text.IsVisible && text.Text.Contains("Revision 20"))),
                "final revisions are not rendered");
        }
        finally { window.Close(); }
    }

    public static void Run(string? output)
    {
        CheckRenderWindow();
        // Start the connection inside the WPF synchronization context. Its branch callbacks
        // must run on the same dispatcher as the rail and connection teardown.
        Pump(Dispatcher.CurrentDispatcher.InvokeAsync(CheckConnectedTimeline).Task);
        var agentId = Guid.NewGuid();
        var friend = new MemberViewModel("合成好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []) { AgentId = agentId };
        var group = new GroupViewModel("列表模式候选", "固定合成数据", [Colors.CadetBlue, Colors.SteelBlue], [friend], new Channel());
        group.SetUserCallName("Exia");
        var now = DateTimeOffset.Now.AddMinutes(-40);

        // 较早完成阶段里的真实消息：用于验证该阶段默认折叠成一行摘要。
        var early = new MessageItemViewModel(friend, "方案阶段的早期消息：较早完成的阶段默认收缩成一行。", now.AddMinutes(-10))
        {
            MessageId = Guid.NewGuid()
        };
        group.AppendTimeline(early, now.AddMinutes(-10));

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
        var reply = new MessageItemViewModel(friend, "回复：阶段标题用真实 SessionTask，历史分页沿 NextSequence。", now.AddMinutes(1).AddSeconds(30))
        {
            MessageId = Guid.NewGuid(),
            ParentMessageId = first.MessageId
        };
        var thread = new ThreadViewModel(first, group.HeaderTitle, new Channel(), _ => []);
        thread.Replies.Add(reply);
        first.ReplyCount = 1;
        first.InlineThread = thread;

        // 「涉及我」的第二种来源：好友回复了我的消息（回复本身在主楼的线程里）。
        var myMessage = new MessageItemViewModel(null, "我的消息：回复我的消息也要算涉及我。", now.AddMinutes(7)) { MessageId = Guid.NewGuid() };
        group.AppendTimeline(myMessage, now.AddMinutes(7));
        var replyToMe = new MessageItemViewModel(friend, "回复你的消息：这条回复指向你的主楼。", now.AddMinutes(7).AddSeconds(20))
        {
            MessageId = Guid.NewGuid(),
            ParentMessageId = myMessage.MessageId,
            ReplyToMessageId = myMessage.MessageId
        };
        var myThread = new ThreadViewModel(myMessage, group.HeaderTitle, new Channel(), _ => []);
        myThread.Replies.Add(replyToMe);
        // 引用文本由共享模型填；合成夹具直接给出，真实目标仍是 ReplyToMessageId。
        replyToMe.ReplyToText = "回复 我的消息：回复我的消息也要算涉及我。";
        myMessage.ReplyCount = 1;
        myMessage.InlineThread = myThread;

        // 只有 thread root 关系的回复不算直接回复我：ParentMessageId 是扁平主楼，不是回复目标。
        var myOther = new MessageItemViewModel(null, "我的另一条消息：同主楼的回复不等于直接回复我。", now.AddMinutes(7))
        {
            MessageId = Guid.NewGuid()
        };
        group.AppendTimeline(myOther, now.AddMinutes(7));
        var rootOnly = new MessageItemViewModel(friend, "同主楼的回复：没有 ReplyToMessageId。", now.AddMinutes(7).AddSeconds(40))
        {
            MessageId = Guid.NewGuid(),
            ParentMessageId = myOther.MessageId
        };
        var rootOnlyThread = new ThreadViewModel(myOther, group.HeaderTitle, new Channel(), _ => []);
        rootOnlyThread.Replies.Add(rootOnly);
        myOther.ReplyCount = 1;
        myOther.InlineThread = rootOnlyThread;

        // 同一条已存消息既作为主楼行出现、又挂在线程回复里：列表只能展示一行，按真实 MessageId 去重。
        var duplicated = new MessageItemViewModel(friend, "重复回复：同一条已存消息同时出现在主楼和线程里。", now.AddMinutes(8))
        {
            MessageId = Guid.NewGuid(),
            ParentMessageId = longMessage.MessageId
        };
        group.AppendTimeline(duplicated, now.AddMinutes(8));
        var duplicatedThread = new ThreadViewModel(longMessage, group.HeaderTitle, new Channel(), _ => []);
        duplicatedThread.Replies.Add(duplicated);
        longMessage.ReplyCount = 1;
        longMessage.InlineThread = duplicatedThread;

        var view = new ChatView { DataContext = new ChatFixture(group) { Settings = { TimelineRenderCount = 100 } } };
        var window = Show(view, 820, 900);
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var filterButton = (ToggleButton)view.FindName("ListFilterButton");
            var handleContainer = (FrameworkElement)view.FindName("TraceShadeHandleContainer");
            Assert(handleContainer.IsAncestorOf(filterButton) && filterButton.Visibility == Visibility.Collapsed,
                "the trace handle exposed its filter before opening");
            view.SetListMode(true);
            Pause(350);
            Assert(filterButton.Visibility == Visibility.Visible, "filter button did not stay visible with trace shade open");

            var surface = (ChatListView)view.FindName("ListSurface");
            void UseActivityFeed(TimelineActivitiesViewModel next)
            {
                group.TimelineActivities?.Dispose();
                group.SetTimelineActivities(next);
                next.Start();
                Assert(surface.Activities == next, "the list did not follow the shared group feed");
            }
            var list = (ListBox)surface.FindName("Rows");
            Assert(view.IsListMode, "list mode was not selected");
            Assert(surface.IsVisible && history.Visibility == Visibility.Visible,
                "opening trace shade did not reveal list surface while keeping chat history mounted underneath");
            IEnumerable<object> Unpacked() => list.Items.Cast<object>().SelectMany(row =>
                row is ChatListActivityGroupViewModel run ? run.Items : new[] { row });
            DependencyObject Realize(object item)
            {
                var run = surface.VisibleRows.OfType<ChatListActivityGroupViewModel>().FirstOrDefault(g => g.Items.Contains(item));
                if (run != null) run.IsExpanded = true;
                list.ScrollIntoView(run ?? item);
                Pause(150);
                list.UpdateLayout();
                var outer = (DependencyObject)list.ItemContainerGenerator.ContainerFromItem(run ?? item);
                return run == null ? outer : Descendants<ItemsControl>(outer).Single(it => it.Name == "Details")
                    .ItemContainerGenerator.ContainerFromItem(item);
            }
            ChatListActivityGroupViewModel Tools() => surface.VisibleRows.OfType<ChatListActivityGroupViewModel>()
                .Single(g => g.Items.OfType<ChatListActivityRowViewModel>().Any(tool => tool.View.ActivityId == "synth-tool"));
            Assert(surface.Filter is not null
                && Unpacked().Count() == group.TimelineItems.Count(item => item is not DayDividerViewModel) + 3,
                "list rows are not the group's real timeline plus the three loaded replies");

            // 已加载的回复各自成行：按自己的时间进入全局顺序，主楼不再内嵌它们。
            var rowOrder = Unpacked().ToList();
            var replyIndex = rowOrder.IndexOf(reply);
            Assert(replyIndex >= 0 && replyIndex > rowOrder.IndexOf(first) && replyIndex < rowOrder.IndexOf(mention),
                "a loaded reply did not appear as its own row at its own time");
            Assert(rowOrder.Count(item => item is MessageItemViewModel message && message.MessageId == duplicated.MessageId) == 1,
                "a stored reply that is already a timeline row was shown twice");

            // Existing authoritative SessionTask + BackgroundTask data: phase header and background row.
            var membershipId = Guid.NewGuid();
            var branchId = Guid.NewGuid();
            var projectId = Guid.NewGuid();
            // 第二位好友：阶段与第一位好友重叠，用来验证折叠不会藏起别人的行。
            var otherAgentId = Guid.NewGuid();
            var otherMembershipId = Guid.NewGuid();
            var owner = new WorkOwner(agentId, friend.Name, friend.Initial, friend.StartColor, friend.EndColor, friend.AvatarImage, true);
            var otherOwner = new WorkOwner(otherAgentId, "并行好友", "并", Colors.DarkSeaGreen, Colors.SeaGreen, null, true);
            var snapshot = new ReceiverWorkSnapshot { UpdatedAt = now, Files = [], Plan = [], Steps = [] };
            var work = new ReceiverWorkListView
            {
                ProjectId = projectId,
                Items = [new ReceiverWorkView
                {
                    AgentId = agentId, AgentName = friend.Name, MembershipId = membershipId,
                    SessionKey = "synthetic-session", Revision = 1, ReceivedAt = now, Current = true,
                    Snapshot = snapshot, BranchId = branchId
                },
                new ReceiverWorkView
                {
                    AgentId = otherAgentId, AgentName = "并行好友", MembershipId = otherMembershipId,
                    SessionKey = "synthetic-session-b", Revision = 1, ReceivedAt = now, Current = true,
                    Snapshot = snapshot, BranchId = branchId
                }]
            };
            var activeTaskId = Guid.NewGuid();
            var completedTaskId = Guid.NewGuid();
            var otherTaskId = Guid.NewGuid();
            var tasks = new SessionTaskListView
            {
                ProjectId = projectId,
                BranchId = branchId,
                Items =
                [
                    new SessionTaskView
                    {
                        AgentId = agentId, AgentName = friend.Name, MembershipId = membershipId, BranchId = branchId,
                        TaskId = activeTaskId, Title = "需求确认", Origin = SessionTaskOrigins.Declared,
                        Status = SessionTaskStatuses.Active, StartedAt = now.AddMinutes(-4), UpdatedAt = now,
                        StepsTotal = 5, StepsCompleted = 3, PreviousSession = false
                    },
                    new SessionTaskView
                    {
                        AgentId = agentId, AgentName = friend.Name, MembershipId = membershipId, BranchId = branchId,
                        TaskId = completedTaskId, Title = "方案确认", Origin = SessionTaskOrigins.Declared,
                        Status = SessionTaskStatuses.Completed, StartedAt = now.AddMinutes(-12), EndedAt = now.AddMinutes(-8),
                        UpdatedAt = now.AddMinutes(-8), StepsTotal = 3, StepsCompleted = 3, PreviousSession = false
                    },
                    new SessionTaskView
                    {
                        AgentId = otherAgentId, AgentName = "并行好友", MembershipId = otherMembershipId, BranchId = branchId,
                        TaskId = otherTaskId, Title = "并行审查", Origin = SessionTaskOrigins.Declared,
                        Status = SessionTaskStatuses.Completed, StartedAt = now.AddMinutes(-11), EndedAt = now.AddMinutes(-6),
                        UpdatedAt = now.AddMinutes(-6), StepsTotal = 2, StepsCompleted = 2, PreviousSession = false
                    }
                ]
            };
            group.Work.Apply(work,
                new Dictionary<Guid, WorkOwner> { [agentId] = owner, [otherAgentId] = otherOwner }, tasks);

            var backgroundTask = new ReceiverBackgroundTask
            {
                Id = "synthetic-subagent", Kind = ReceiverBackgroundTaskKinds.Subagent,
                Title = "独立审查列表边界", Status = ReceiverWorkItemStatuses.Running,
                StartedAt = now.AddMinutes(-2), UpdatedAt = now
            };
            var backgroundView = new BackgroundTaskView
            {
                AgentId = agentId, AgentName = friend.Name, MembershipId = membershipId, BranchId = branchId,
                SessionKey = "synthetic-session", ReceivedAt = now, Live = true, Task = backgroundTask
            };
            group.Background.Apply([backgroundView], [BackgroundTaskRow.Create(backgroundView, owner, now)]);
            var interactionId = Guid.NewGuid();
            var interactionMessageId = Guid.NewGuid();
            var pendingCard = new InteractionCardViewModel(interactionId, interactionMessageId, friend, "确认运行测试命令",
                now.AddMinutes(-2), (_, _) => Task.CompletedTask);
            pendingCard.Apply(new InteractionView
            {
                InteractionId = interactionId, ProjectId = projectId, MessageId = interactionMessageId,
                RequesterAgentId = Guid.NewGuid(), RequesterConnectorId = Guid.NewGuid(),
                Kind = InteractionKinds.Confirm, Title = "确认运行测试命令", Options = [], AllowText = false,
                State = InteractionStates.Pending, Version = 1, CreatedAt = now.AddMinutes(-2), ExpiresAt = now.AddHours(1)
            });
            group.InsertTimelineChronologically(pendingCard, now.AddMinutes(-2));
            Pause(350);
            var phases = surface.VisibleRows.OfType<ChatListPhaseRowViewModel>().ToArray();
            var folded = surface.VisibleRows.OfType<ChatListCollapsedPhaseViewModel>().ToArray();
            // 没有真实阶段绑定的行时，阶段不折叠：阶段身份不能拿来收纳没被绑定的行。
            Assert(phases.Length == 3 && phases.Any(row => row.IsActive) && folded.Length == 0,
                "a phase with no really bound row must not fold other rows into its summary");
            var phase = phases.First(row => row.IsActive);
            Assert(phase.HasSteps && phase.StepsText is not null, "phase row lost the real step counts");
            Assert(phase.HasProgress && phase.Segments.Count == 5 && phase.Segments.Count(segment => segment.IsDone) == 3,
                "phase progress segments do not match the task's own step counts");
            Assert(pendingCard.IsListExpanded, "the pending card row was not opened with its real controls");

            // Both plain and Markdown explanations use the real approval form, below a stable row.
            const string plainExplanation = "运行隔离回归：只读临时目录，不触及生产数据";
            list.ScrollIntoView(pendingCard);
            list.UpdateLayout();
            Pause(200);
            pendingCard.Apply(new InteractionView
            {
                InteractionId = interactionId, ProjectId = projectId, MessageId = interactionMessageId,
                RequesterAgentId = Guid.NewGuid(), RequesterConnectorId = Guid.NewGuid(),
                Kind = InteractionKinds.Confirm, Title = "确认运行测试命令", Body = plainExplanation,
                Options = [], AllowText = false, State = InteractionStates.Pending, Version = 2,
                CreatedAt = now.AddMinutes(-2), ExpiresAt = now.AddHours(1)
            });
            Pause(250);
            var cardContainer = list.ItemContainerGenerator.ContainerFromItem(pendingCard) as DependencyObject
                ?? throw new InvalidOperationException("pending card row was not realized");
            var fullCard = Descendants<StackPanel>(cardContainer).Single(panel => panel.Name == "FullCardHost");
            Assert(fullCard.IsVisible && Descendants<TextBox>(fullCard).Any(text => text.Text == plainExplanation && text.IsVisible),
                "the plain approval explanation was dropped from the expanded form");
            Assert(Descendants<Button>(fullCard).Any(button => ReferenceEquals(button.Command, pendingCard.ConfirmCommand) && button.IsVisible)
                && Descendants<Button>(fullCard).Any(button => ReferenceEquals(button.Command, pendingCard.DeclineCommand) && button.IsVisible),
                "the approval form did not retain the original business commands");

            pendingCard.Apply(new InteractionView
            {
                InteractionId = interactionId, ProjectId = projectId, MessageId = interactionMessageId,
                RequesterAgentId = Guid.NewGuid(), RequesterConnectorId = Guid.NewGuid(),
                Kind = InteractionKinds.Confirm, Title = "确认运行测试命令", Body = "**运行**隔离回归：只读临时目录",
                BodyFormat = "markdown", Options = [], AllowText = false, State = InteractionStates.Pending, Version = 3,
                CreatedAt = now.AddMinutes(-2), ExpiresAt = now.AddHours(1)
            });
            Pause(250);
            cardContainer = list.ItemContainerGenerator.ContainerFromItem(pendingCard) as DependencyObject
                ?? throw new InvalidOperationException("pending card row was not realized after the body format changed");
            Assert(Descendants<SelectableMessage>(cardContainer).Any(text => text.IsVisible),
                "the Markdown explanation was not rendered in place");

            // 还原成纯文本说明，后续截图与断言看到的仍是常见形态。
            pendingCard.Apply(new InteractionView
            {
                InteractionId = interactionId, ProjectId = projectId, MessageId = interactionMessageId,
                RequesterAgentId = Guid.NewGuid(), RequesterConnectorId = Guid.NewGuid(),
                Kind = InteractionKinds.Confirm, Title = "确认运行测试命令", Body = plainExplanation,
                Options = [], AllowText = false, State = InteractionStates.Pending, Version = 4,
                CreatedAt = now.AddMinutes(-2), ExpiresAt = now.AddHours(1)
            });
            Pause(200);
            var background = Unpacked().OfType<ChatListBackgroundRowViewModel>().SingleOrDefault()
                ?? throw new InvalidOperationException("authoritative BackgroundTask did not produce a compact row");
            Assert(background.IsSubagent && background.StatusText.Length > 0, "background row lost its real kind/status");
            background.Item.ApplyHistory([new ReceiverBackgroundTaskOperation
            {
                Id = "operation", Tool = "read", Summary = "检查样例文件", At = now, Status = "completed"
            }], now, background.Item.HistoryRevision);
            background.Item.IsExpanded = true;
            Realize(background);
            list.UpdateLayout();
            Drain();
            Assert(Descendants<TextBox>(list).Any(text => text.IsVisible && text.IsReadOnly && text.Text == "检查样例文件"),
                "expanding the subagent did not show its reported operation");
            background.Item.IsExpanded = false;

            for (var index = 0; index < 8; index++)
            {
                var extra = new MessageItemViewModel(index % 2 == 0 ? friend : null, $"补充消息 {index + 1}：用于验证历史前插时的滚动锚定。",
                    now.AddMinutes(8 + index)) { MessageId = Guid.NewGuid() };
                group.AppendTimeline(extra, now.AddMinutes(8 + index));
            }
            Pause(300);

            var page = new TimelineActivityPage(projectId, branchId,
            [
                new TimelineActivityView
                {
                    Sequence = 2, ActivityId = "synth-tool", AgentId = agentId, MembershipId = membershipId,
                    BranchId = branchId, SessionKey = "synthetic-session", Kind = "tool", Subtype = "read",
                    Summary = "读取 2 个文件", Status = ReceiverWorkItemStatuses.Completed,
                    StartedAt = now.AddMinutes(-1), EndedAt = now, ObservedAt = now, DurationMs = 420,
                    TimeSource = "receiver_observed", TurnKey = "synthetic-turn-1"
                },
                new TimelineActivityView
                {
                    Sequence = 1, ActivityId = "synth-skill", AgentId = agentId, MembershipId = membershipId,
                    BranchId = branchId, SessionKey = "synthetic-session", Kind = "tool", Subtype = "skill",
                    Summary = "加载 wpf-timeline-patterns", Status = ReceiverWorkItemStatuses.Completed,
                    StartedAt = now.AddMinutes(-1), EndedAt = now, ObservedAt = now, DurationMs = 800,
                    TimeSource = "receiver_observed", TurnKey = "synthetic-turn-1"
                },
            // A new turn does not end a consecutive run.
                new TimelineActivityView
                {
                    Sequence = 3, ActivityId = "synth-tool-other-turn", AgentId = agentId, MembershipId = membershipId,
                    BranchId = branchId, SessionKey = "synthetic-session", Kind = "tool", Subtype = "search",
                    Summary = "搜索时间线样本", Status = ReceiverWorkItemStatuses.Completed,
                    StartedAt = now.AddMinutes(-1), EndedAt = now, ObservedAt = now, DurationMs = 300,
                    TimeSource = "receiver_observed", TurnKey = "synthetic-turn-2"
                },
            // A missing turn key does not erase the stable friend ID.
                new TimelineActivityView
                {
                    Sequence = 4, ActivityId = "synth-unturned", AgentId = agentId, MembershipId = membershipId,
                    BranchId = branchId, SessionKey = "synthetic-session", Kind = "tool", Subtype = "fetch",
                    Summary = "读取远端说明", Status = ReceiverWorkItemStatuses.Completed,
                    StartedAt = now.AddMinutes(-1), EndedAt = now, ObservedAt = now, DurationMs = 150,
                    TimeSource = "receiver_observed"
                },
                new TimelineActivityView
                {
                    Sequence = 5, ActivityId = "synth-plan", AgentId = agentId, MembershipId = membershipId,
                    BranchId = branchId, SessionKey = "synthetic-session", Kind = "plan", Subtype = "adjustment",
                    Summary = "更新为 5 步", Status = ReceiverWorkItemStatuses.Completed,
                    StartedAt = now, ObservedAt = now, TimeSource = "hub_observed",
                    StepsTotal = 5, StepsCompleted = 3, StepsInProgress = 1
                },
                // 真正绑定了已完成阶段的观测：只有它可以被折进该阶段的摘要。
                new TimelineActivityView
                {
                    Sequence = 6, ActivityId = "synth-phase-bound", AgentId = agentId, MembershipId = membershipId,
                    BranchId = branchId, SessionKey = "synthetic-session", Kind = "tool", Subtype = "command",
                    Summary = "运行方案校验", Status = ReceiverWorkItemStatuses.Completed,
                    StartedAt = now.AddMinutes(-9), EndedAt = now.AddMinutes(-9), ObservedAt = now.AddMinutes(-9),
                    DurationMs = 900, TimeSource = "receiver_observed", TurnKey = "synthetic-turn-0",
                    SessionTaskId = completedTaskId
                },
                // 第二位好友：一条绑定到自己的阶段，另一条没有阶段归属。
                new TimelineActivityView
                {
                    Sequence = 7, ActivityId = "synth-other-bound", AgentId = otherAgentId, MembershipId = otherMembershipId,
                    BranchId = branchId, SessionKey = "synthetic-session-b", Kind = "tool", Subtype = "read",
                    Summary = "并行读取方案", Status = ReceiverWorkItemStatuses.Completed,
                    StartedAt = now.AddMinutes(-7), EndedAt = now.AddMinutes(-7), ObservedAt = now.AddMinutes(-7),
                    DurationMs = 200, TimeSource = "receiver_observed", TurnKey = "synthetic-turn-b",
                    SessionTaskId = otherTaskId
                },
                new TimelineActivityView
                {
                    Sequence = 8, ActivityId = "synth-other-unbound", AgentId = otherAgentId, MembershipId = otherMembershipId,
                    BranchId = branchId, SessionKey = "synthetic-session-b", Kind = "tool", Subtype = "search",
                    Summary = "并行搜索样本", Status = ReceiverWorkItemStatuses.Completed,
                    StartedAt = now.AddMinutes(-7), EndedAt = now.AddMinutes(-7), ObservedAt = now.AddMinutes(-7),
                    DurationMs = 180, TimeSource = "receiver_observed", TurnKey = "synthetic-turn-b2"
                }
            ], true, 8, 1, "partial");
            var olderPage = new TimelineActivityPage(projectId, branchId,
            [
                new TimelineActivityView
                {
                    Sequence = 0, ActivityId = "synth-older", AgentId = agentId, MembershipId = membershipId,
                    BranchId = branchId, SessionKey = "synthetic-session", Kind = "tool", Subtype = "command",
                    Summary = "运行验证命令", Status = ReceiverWorkItemStatuses.Completed,
                    StartedAt = now.AddMinutes(-13), ObservedAt = now.AddMinutes(-13), TimeSource = "receiver_observed"
                },
                page.Items[0] with { ActivityId = "synth-head", Sequence = 0, StartedAt = now.AddSeconds(-90),
                    TurnKey = null, SessionKey = "previous-session" }
            ], false, 8, null, "partial");
            var never = SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name));
            var admin = SearchChecksProxy.Make<IAdminService>((method, args) =>
            {
                if (method.Name != nameof(IAdminService.GetTimelineActivitiesAsync)) throw new NotSupportedException(method.Name);
                var query = (TimelineActivityQuery)args![2]!;
                return Task.FromResult(query.BeforeSequence is not null ? olderPage : page);
            });
            var gateway = new ServiceGateway(never,
                SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
                admin,
                SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
                entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, TimelineActivities = true });
            UseActivityFeed(new TimelineActivitiesViewModel(gateway, projectId, () => branchId));
            Pause(500);
            // 2026-12-22 Item 5: plan change observations ("计划开始"/"计划调整") stay hidden by default,
            // while still preserving run boundaries. Opting in via ShowPlanChanges=true exposes them on demand.
            Assert(!surface.Filter!.ShowPlanChanges
                && !surface.VisibleRows.OfType<ChatListActivityRowViewModel>().Any(row => row.IsPlan),
                "plan change rows must stay hidden by default");
            surface.Filter.ShowPlanChanges = true;
            Pause(150);
            var originalRun = Tools();
            Assert(!originalRun.IsExpanded && originalRun.Owner == friend
                && originalRun.Items.Cast<ChatListActivityRowViewModel>().Select(row => row.View.ActivityId).SequenceEqual(
                    new[] { "synth-skill", "synth-tool", "synth-tool-other-turn", "synth-unturned" })
                && surface.VisibleRows[surface.VisibleRows.IndexOf(originalRun) + 1] is ChatListActivityRowViewModel { IsPlan: true },
                "plan adjustment must divide otherwise consecutive tools without moving them");
            // 只有真正绑定阶段的观测被折进阶段摘要；两位好友重叠的阶段各折各的，其余行留在原时间位置。
            folded = surface.VisibleRows.OfType<ChatListCollapsedPhaseViewModel>().ToArray();
            Assert(folded.Length == 2, "each finished phase must fold exactly its own bound rows");
            var foldedMine = folded.Single(row => row.Phase.TaskId == completedTaskId);
            var foldedOther = folded.Single(row => row.Phase.TaskId == otherTaskId);
            Assert(foldedMine.Rows.Count == 1
                && foldedMine.Rows[0] is ChatListActivityRowViewModel boundRow
                && boundRow.View.ActivityId == "synth-phase-bound",
                "only the observation really bound to the phase may be folded into its summary");
            Assert(foldedOther.Rows.Count == 1
                && foldedOther.Rows[0] is ChatListActivityRowViewModel otherBound
                && otherBound.View.ActivityId == "synth-other-bound",
                "the other friend's phase folded rows that are not bound to it");
            Assert(surface.VisibleRows.OfType<ChatListActivityRowViewModel>().Any(row => row.View.ActivityId == "synth-other-unbound"),
                "another friend's unbound row was hidden by a phase fold");
            Assert(!surface.VisibleRows.OfType<ChatListActivityRowViewModel>()
                    .Any(row => row.View.ActivityId is "synth-phase-bound" or "synth-other-bound"),
                "a folded row was also shown on its own");
            Assert(surface.Activities!.Coverage == "partial", "activity coverage was lost");

            // 展示粒度：全部展开恢复折叠的阶段与聚合行，适度聚合再折回去。
            surface.Filter!.Granularity = ChatListGranularity.Expanded;
            Pause(250);
            Assert(!surface.VisibleRows.OfType<ChatListCollapsedPhaseViewModel>().Any()
                && surface.VisibleRows.OfType<ChatListPhaseRowViewModel>().Count() == 3,
                "全部展开 did not restore the folded phase header and its rows");
            Assert(!surface.VisibleRows.OfType<ChatListActivityGroupViewModel>().Any()
                && surface.VisibleRows.OfType<ChatListActivityRowViewModel>().Count() == 8,
                "expanded mode must expose every observation once");
            surface.Filter.Granularity = ChatListGranularity.Aggregated;
            Pause(250);
            Assert(surface.VisibleRows.OfType<ChatListCollapsedPhaseViewModel>().Count() == 2,
                "适度聚合 did not fold the earlier finished phases again");

            // 聚合行原位展开：子行是原始观测，不是新造的摘要。
            var activityGroup = Tools();
            Assert(!activityGroup.IsExpanded, "expanded mode changed the saved group state");
            activityGroup.IsExpanded = true;
            Pause(150);
            var expandedGroup = surface.VisibleRows.OfType<ChatListActivityGroupViewModel>()
                .FirstOrDefault(group => group.Key == activityGroup.Key) ?? activityGroup;
            expandedGroup.IsExpanded = true;
            list.ScrollIntoView(expandedGroup);
            list.UpdateLayout();
            Pause(300);
            var groupContainer = list.ItemContainerGenerator.ContainerFromItem(expandedGroup) as DependencyObject;
            for (var attempt = 0; groupContainer is null && attempt < 3; attempt++)
            {
                list.UpdateLayout();
                Pause(300);
                groupContainer = list.ItemContainerGenerator.ContainerFromItem(expandedGroup) as DependencyObject;
            }
            if (groupContainer is null) throw new InvalidOperationException("aggregated activity row was not realized");
            Assert(Descendants<TextBlock>(groupContainer).Any(text => text.Text.Contains("读取 2 个文件", StringComparison.Ordinal)),
                "expanding the aggregated row did not show the original observations");
            expandedGroup.IsExpanded = false;
            Pause(120);
            surface.Filter!.PendingOnly = true;
            Pause(220);
            Assert(surface.VisibleRows.OfType<InteractionCardViewModel>().Any(card => card.IsPending),
                "pending filter did not keep the real pending card");
            surface.Filter!.PendingOnly = false;
            Pause(150);

            surface.Filter!.ShowSkills = false;
            Pause(220);
            Assert(Tools().Items.Count == 3
                && surface.VisibleRows.OfType<ChatListActivityGroupViewModel>().SelectMany(g => g.Items).OfType<ChatListActivityRowViewModel>()
                    .Concat(surface.VisibleRows.OfType<ChatListActivityRowViewModel>()).All(row => !row.IsSkill),
                "Skill filter did not hide the real Skill row");

            Assert(surface.Activities!.HasMoreHistory, "initial page did not expose older history");
            var filteredRun = Tools();
            Assert(filteredRun.Key == "synth-skill" && ((ChatListActivityRowViewModel)filteredRun.Items[0]).View.ActivityId == "synth-tool",
                "the filtered Skill was not the original run boundary");
            filteredRun.IsExpanded = true;
            Pause(150);
            var pagingScroll = Descendants<ScrollViewer>(list).First();
            pagingScroll.ScrollToTop();
            list.UpdateLayout();
            Pause(150);
            double EarlyTop() => ((FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(early))
                .TranslatePoint(default, pagingScroll).Y;
            var earlyTop = EarlyTop();
            var beforeOffset = pagingScroll.VerticalOffset;
            Pump(surface.Activities.LoadOlderAsync());
            Pause(250);
            Assert(surface.Activities.Items.Count == 10 && surface.Activities.Items.Any(row => row.View.ActivityId == "synth-older"),
                "NextSequence history page did not prepend the older observation");
            var extended = Tools();
            Assert(extended.IsExpanded && extended.Items.Count == 4 && ((ChatListActivityRowViewModel)extended.Items[0]).View.ActivityId == "synth-head"
                && ((ChatListActivityRowViewModel)extended.Items[1]).View.ActivityId == "synth-tool", "history prepend lost expansion behind a hidden Skill");
            Assert(pagingScroll.VerticalOffset > beforeOffset + 1 && Math.Abs(EarlyTop() - earlyTop) <= 1,
                $"older page shifted the visible message from {earlyTop} to {EarlyTop()} (offset {beforeOffset} to {pagingScroll.VerticalOffset})");
            surface.Filter.ShowSkills = true;
            Assert(Tools() is { IsExpanded: true, Items.Count: 5 },
                "restoring the hidden Skill collapsed the extended group");
            surface.Activities.Reset();
            Pause(500);
            Assert(surface.Activities.Items.Count == 8 && surface.Activities.Items.All(row => row.View.ActivityId != "synth-older"),
                "history reset kept a row from the previous generation");

            // A A / B / A A, identical timestamps. B disappears under the plan filter.
            var sample = page.Items[0];
            TimelineActivityView Live(long sequence, bool other = false) => sample with
            {
                ActivityId = $"live-{sequence}", Sequence = sequence, AgentId = other ? otherAgentId : agentId,
                Kind = other ? "plan" : "tool", Subtype = other ? "adjustment" : "read",
                StartedAt = now.AddMinutes(20), TurnKey = $"turn-{sequence}", SessionKey = $"session-{sequence}"
            };
            var feed = surface.Activities;
            void Append(params TimelineActivityView[] items)
            {
                feed.ApplyPage(new TimelineActivityPage(projectId, branchId, items, false, items[^1].Sequence));
                Drain();
            }
            Append(Live(9), Live(10));
            var left = surface.VisibleRows.OfType<ChatListActivityGroupViewModel>().Last();
            Assert(left.Key == "live-9" && left.Items.Count == 2, "first live pair was not grouped");
            left.IsExpanded = true;
            Append(Live(11, true), Live(12), Live(13));
            Assert(surface.VisibleRows[^3] == left && surface.VisibleRows[^2] is ChatListActivityRowViewModel { IsPlan: true }
                && surface.VisibleRows[^1] is ChatListActivityGroupViewModel { Items.Count: 2 },
                "interleaved friends did not produce three consecutive runs");
            surface.Filter.ShowPlanChanges = false;
            Assert(surface.VisibleRows[^2] == left && left.IsExpanded
                && surface.VisibleRows[^1] is ChatListActivityGroupViewModel { Key: "live-12", Items.Count: 2 },
                "filtering out B merged the two A groups");
            Append(Live(14) with { Status = ReceiverWorkItemStatuses.Failed });
            Assert(surface.VisibleRows[^1] is ChatListActivityGroupViewModel { Items.Count: 3, StatusIconKind: "Warning" },
                "appending to the last run lost a failure or started a new group");
            Assert(surface.NavigateTo(new ChatListLocateRequest(ActivityId: "live-13")) == ChatListLocateResult.Revealed
                && feed.Items.Single(item => item.View.ActivityId == "live-13").IsExpanded,
                "navigation failed to reveal an individual tool inside the second group");
            Append(Live(15));
            Assert(surface.VisibleRows[^1] is ChatListActivityGroupViewModel { IsExpanded: true, Items.Count: 4 },
                "live append collapsed the open group");
            Append(Live(13) with { Sequence = 16, Status = ReceiverWorkItemStatuses.Completed });
            Assert(feed.Items.Single(item => item.View.ActivityId == "live-13").IsExpanded,
                "a newer revision of a tool closed its detail");
            surface.Filter.ShowPlanChanges = true;
            Append(Live(11, true) with { Sequence = 17, AgentId = agentId, StepsTotal = 4, StepsCompleted = 2 });
            Assert(surface.VisibleRows.OfType<ChatListActivityRowViewModel>().Single(row => row.View.ActivityId == "live-11").PlanProgress == .5
                && surface.VisibleRows[^3] == left && surface.VisibleRows[^1] is ChatListActivityGroupViewModel { Key: "live-12" },
                "a newer version of the same plan duplicated or lost the divider");
            surface.Filter.ShowPlanChanges = false;
            Assert(surface.VisibleRows[^2] == left && surface.VisibleRows[^1] is ChatListActivityGroupViewModel { Key: "live-12" },
                "filtering out a same-friend plan merged the runs around it");
            feed.Reset();
            Pause(400);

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
            var container = Realize(first);
            var rowButton = Descendants<Button>(container).FirstOrDefault(button => button.Name == "RowButton")
                ?? throw new InvalidOperationException("compact row button was not found");
            Assert(rowButton.IsVisible, "compact row is hidden");
            var capsule = Descendants<Button>(container).FirstOrDefault(button => Equals(button.Content, first.ThreadSummary));
            Assert(capsule is not null && capsule.IsVisible, "reply-count capsule was not rendered on the threaded row");
            Assert(!Descendants<Border>(container).Any(border => border.Name == "Bubble" && border.IsVisible),
                "full bubble was created before the row was expanded");

            // 数量胶囊按真实回复定位：展开的是那条回复自己的行，不是主楼。
            capsule!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, capsule));
            Pause(200);
            var replyGroup = surface.VisibleRows.OfType<ChatListActivityGroupViewModel>().Single(g => g.Items.Contains(reply));
            Assert(reply.IsListExpanded && replyGroup.IsExpanded && Descendants<SelectableMessage>(list)
                .Any(body => body.IsVisible && body.DataContext == reply), "the reply capsule did not reveal the grouped reply");
            Assert(!first.IsListExpanded, "the reply-count capsule expanded the root instead of locating its reply");
            reply.IsListExpanded = false;

            first.IsListExpanded = true;
            var expandedContainer = Realize(first);
            Assert(Descendants<SelectableMessage>(expandedContainer).Any(body => body.IsVisible),
                "expanding the row did not show the reused message body");
            Assert(!Descendants<TextBlock>(expandedContainer).Any(text => text.Text.Contains("回复：", StringComparison.Ordinal)),
                "the expanded root still carried its replies inline instead of showing them as their own rows");
            Assert(!Descendants<Border>(expandedContainer).Any(border => border.Name == "Bubble" && border.IsVisible),
                "expanding the row fell back to a full bubble instead of the flat detail");
            window.Width = 820;
            window.Height = 900;
            Pause(150);
            Save(window, output, "list-mode-expanded-light.png");

            first.IsListExpanded = false;

            // 引用胶囊按真实 ReplyToMessageId 定位被回复的那条消息，并且不会顺带展开自己这一行。
            var replyContainer = Realize(replyToMe);
            var quote = Descendants<Button>(replyContainer).FirstOrDefault(button => button.Name == "QuoteCapsule")
                ?? throw new InvalidOperationException("reply row did not render its quote capsule");
            Assert(quote.IsVisible, "quote capsule is hidden on a reply that has a real reply target");
            quote.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, quote));
            Pause(200);
            Assert(myMessage.IsListExpanded, "the quote capsule did not locate the real reply target");
            Assert(!replyToMe.IsListExpanded, "the quote capsule also toggled its own row");
            myMessage.IsListExpanded = false;

            // 只有 thread root 关系的回复没有真实回复目标：它不带引用胶囊。
            var rootOnlyContainer = Realize(rootOnly);
            Assert(!Descendants<Button>(rootOnlyContainer).Any(button => button.Name == "QuoteCapsule" && button.IsVisible),
                "a reply without a real ReplyToMessageId still showed a quote capsule");

            Assert(Descendants<TextBlock>(rootOnlyContainer).Any(text => text.Name == "ThreadMark" && text.IsVisible),
                "a thread-only reply did not show its non-interactive label");
            Realize(replyToMe);
            list.UpdateLayout();
            Pause(250);
            Save(window, output, "list-mode-reply-row-light.png");

            surface.Filter!.MentionsMe = true;
            Pause(250);
            var mentioned = Unpacked().OfType<MessageItemViewModel>().ToArray();
            Assert(mentioned.Length == 2 && mentioned.Contains(mention) && mentioned.Contains(replyToMe),
                $"涉及我 returned {mentioned.Length} rows instead of the @Exia message and the reply that answers me");
            Assert(!mentioned.Contains(myMessage) && !mentioned.Contains(rootOnly),
                "a root, or a reply that only shares my thread root, was counted as a direct reply to me");
            Assert(list.Items.OfType<InteractionCardViewModel>().Any(card => card.IsPending),
                "涉及我 dropped the card that is waiting on me");
            Assert(surface.Filter.PendingCount == 1 && surface.Filter.MentionCount == 2 && surface.Filter.InvolvesMeCount == 3,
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

            surface.Filter.Aggregation = ChatListAggregation.Day;
            Pause(220);
            Assert(list.Items.OfType<DayDividerViewModel>().Any(), "day aggregation did not show day dividers");
            surface.Filter.Aggregation = ChatListAggregation.Phase;
            Pause(150);
            Assert(!list.Items.OfType<DayDividerViewModel>().Any(), "phase aggregation kept day dividers");

            var appended = new MessageItemViewModel(friend, "实时追加：这条消息只验证列表的增量可见性。", now.AddMinutes(6)) { MessageId = Guid.NewGuid() };
            group.AppendTimeline(appended, now.AddMinutes(6));
            Pause(300);
            Assert(Unpacked().Contains(appended), "live message did not appear in the list projection");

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

            window.Width = 820;
            window.Height = 900;
            Pause(200);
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
            Assert(filterButton.IsVisible && filterButton.Focusable && filterButton.ToolTip is not null,
                "narrow window lost the accessible filter entry");
            Pause(350);
            // The compact row remains a single line even when the detail needs to wrap.
            list.ScrollIntoView(pendingCard);
            list.UpdateLayout();
            Pause(250);
            var narrowContainer = list.ItemContainerGenerator.ContainerFromItem(pendingCard) as DependencyObject
                ?? throw new InvalidOperationException("pending card row was not realized in the narrow window");
            var narrowRow = Descendants<Button>(narrowContainer).Single(button => button.Name == "RowButton");
            Assert(narrowRow.IsVisible && narrowRow.ActualHeight <= 42, "the approval header wrapped in the narrow window");
            Assert(Descendants<Button>(narrowContainer).Count(button => button.IsVisible &&
                (button.Command == pendingCard.ConfirmCommand || button.Command == pendingCard.DeclineCommand)) == 2,
                "the narrow form lost an action");
            Save(window, output, "list-mode-narrow.png");

            // 窄窗展开审批：说明是 Markdown 时仍走原卡。标题和两个真实操作都要完整落在行宽之内，
            // 不能只剩一个按钮、也不能被行宽裁掉一半。
            pendingCard.Apply(new InteractionView
            {
                InteractionId = interactionId, ProjectId = projectId, MessageId = interactionMessageId,
                RequesterAgentId = Guid.NewGuid(), RequesterConnectorId = Guid.NewGuid(),
                Kind = InteractionKinds.Confirm, Title = "确认运行测试命令", Body = "**运行**隔离回归：只读临时目录",
                BodyFormat = "markdown", Options = [], AllowText = false, State = InteractionStates.Pending, Version = 5,
                CreatedAt = now.AddMinutes(-2), ExpiresAt = now.AddHours(1)
            });
            Pause(300);
            list.ScrollIntoView(pendingCard);
            list.UpdateLayout();
            Pause(250);
            var expandedCardContainer = list.ItemContainerGenerator.ContainerFromItem(pendingCard) as DependencyObject
                ?? throw new InvalidOperationException("the expanded approval row was not realized in the narrow window");
            var expandedHost = Descendants<StackPanel>(expandedCardContainer).FirstOrDefault(panel => panel.Name == "FullCardHost");
            Assert(expandedHost is not null && expandedHost.IsVisible,
                "the narrow window flattened the expanded approval instead of keeping the original card");
            Assert(!Descendants<Button>(expandedHost!).Any(button => button.Name == "CardHeader" && button.IsVisible),
                "a second disclosure header was visible inside the approval");
            var cardTitle = Descendants<TextBlock>(expandedCardContainer).First(text => text.Text == pendingCard.Title && text.IsVisible);
            var cardConfirm = Descendants<Button>(expandedHost!).FirstOrDefault(button => ReferenceEquals(button.Command, pendingCard.ConfirmCommand) && button.IsVisible);
            var cardDecline = Descendants<Button>(expandedHost!).FirstOrDefault(button => ReferenceEquals(button.Command, pendingCard.DeclineCommand) && button.IsVisible);
            Assert(cardConfirm is not null && cardDecline is not null,
                "the expanded approval card lost one of its real actions in the narrow window");
            var expandedWidth = ((FrameworkElement)expandedCardContainer).ActualWidth;
            double RightEdge(FrameworkElement element) =>
                element.TransformToAncestor((Visual)expandedCardContainer).Transform(new Point(element.ActualWidth, 0)).X;
            Assert(RightEdge(cardTitle!) <= expandedWidth + 0.5, "the approval title was clipped by the narrow row");
            Assert(RightEdge(cardConfirm!) <= expandedWidth + 0.5 && RightEdge(cardDecline!) <= expandedWidth + 0.5,
                $"an approval action was clipped by the narrow row ({RightEdge(cardConfirm!):0.0}/{RightEdge(cardDecline!):0.0} > {expandedWidth:0.0})");
            Save(window, output, "list-mode-narrow-approval.png");

            window.Activate();
            var approvalRow = Descendants<Button>(expandedCardContainer).Single(button => button.Name == "RowButton");
            Assert(approvalRow.Focus(), "the approval row could not receive keyboard focus");
            foreach (var expanded in new[] { false, true })
            {
                approvalRow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, approvalRow));
                Drain();
                Assert(approvalRow.IsVisible && approvalRow.IsKeyboardFocused && expandedHost!.IsVisible == expanded
                    && pendingCard.IsListExpanded == expanded, "approval lost its original focus or did not toggle");
            }

            // 还原成纯文本说明，后续断言与截图看到的仍是常见形态。
            pendingCard.Apply(new InteractionView
            {
                InteractionId = interactionId, ProjectId = projectId, MessageId = interactionMessageId,
                RequesterAgentId = Guid.NewGuid(), RequesterConnectorId = Guid.NewGuid(),
                Kind = InteractionKinds.Confirm, Title = "确认运行测试命令", Body = plainExplanation,
                Options = [], AllowText = false, State = InteractionStates.Pending, Version = 6,
                CreatedAt = now.AddMinutes(-2), ExpiresAt = now.AddHours(1)
            });
            Pause(250);
            surface.Activities!.Stop();
            surface.Activities.Reset();
            Pause(200);
            Assert(surface.Activities.Items.Count == 0 && !surface.VisibleRows.OfType<ChatListActivityRowViewModel>().Any(),
                "history clear did not drop the old activity rows/cursors");
            // 跨 Tab 定位接口：按稳定身份找回行；被筛选隐藏或尚未加载时给出可区分的结果。
            ChatListLocateRequest? located = null;
            surface.LocateInChatRequested += request => located = request;
            Assert(surface.RevealMessage(first.MessageId!.Value), "RevealMessage did not find the stored message");
            Assert(first.IsListExpanded, "revealing a message did not expand its row");
            Assert(surface.NavigateTo(new ChatListLocateRequest(MessageId: mention.MessageId!.Value)) == ChatListLocateResult.Revealed,
                "NavigateTo did not resolve a stored message id");
            Assert(surface.NavigateTo(new ChatListLocateRequest(SessionTaskId: folded[0].Phase.TaskId)) == ChatListLocateResult.Revealed,
                "NavigateTo did not unfold and resolve a folded session task");
            Assert(surface.NavigateTo(new ChatListLocateRequest(MessageId: Guid.NewGuid())) == ChatListLocateResult.NotFound,
                "NavigateTo claimed a message this branch does not hold");

            surface.Filter!.ShowMessages = false;
            Pause(220);
            Assert(surface.NavigateTo(new ChatListLocateRequest(MessageId: mention.MessageId!.Value)) == ChatListLocateResult.HiddenByFilter,
                "a record hidden by the filter was not reported as hidden");
            Assert(!surface.Filter.ShowMessages, "NavigateTo changed the reader's filter without being asked");
            Assert(surface.NavigateTo(new ChatListLocateRequest(MessageId: mention.MessageId!.Value), clearFiltersWhenHidden: true)
                == ChatListLocateResult.Revealed, "clearing the filter on request did not reveal the record");
            Assert(surface.Filter.ShowMessages, "the opt-in filter clear did not restore the default filter");

            UseActivityFeed(new TimelineActivitiesViewModel(gateway, projectId, () => branchId));
            Pause(500);
            Assert(surface.NavigateTo(new ChatListLocateRequest(ActivityId: "not-loaded-yet")) == ChatListLocateResult.NotLoaded,
                "a record that only older history can hold was not reported as not loaded");
            surface.Activities!.Stop();
            surface.Activities.Reset();
            Pause(200);

            surface.RequestLocateInChat(first);
            Assert(located?.MessageId == first.MessageId, "locate-in-chat request did not carry the real message id");
            Assert(!view.IsListMode, "locate-in-chat did not switch ChatView back to chat mode");
            view.SetListMode(true);
            Pause(150);

            // 组合筛选面板（列表自有控件）驱动同一个 Filter，并出真实窗口截图。
            var panel = new ChatListFilterPanel { Filter = surface.Filter };
            var panelHost = new Border
            {
                Background = (Brush)Application.Current.FindResource("Brush.Surface.Card"),
                Padding = new Thickness(14, 12, 14, 10),
                Child = panel
            };
            var panelWindow = Show(panelHost, 380, 780);
            try
            {
                Pause(300);
                static bool Mentions(string? text, string zh, string en) =>
                    text is not null && (text.Contains(zh, StringComparison.Ordinal)
                        || text.Contains(en, StringComparison.OrdinalIgnoreCase));

                var typeChecks = Descendants<CheckBox>(panel).Where(check => check.Content is string).ToArray();
                Assert(typeChecks.Length >= 6, "combined filter panel lost its content-type switches");

                // 面板内部布局：三个分组自上而下不重叠，内容类型的圆点对齐在同一条右边缘。
                double Top(FrameworkElement element) => element.TransformToAncestor(panel).Transform(new Point(0, 0)).Y;
                double Right(FrameworkElement element) => element.TransformToAncestor(panel).Transform(new Point(element.ActualWidth, 0)).X;
                var sectionHeaders = new[] { "Chat.List.ContentTypes", "Chat.List.MoreTypes", "Chat.List.Granularity" }
                    .Select(key => Descendants<TextBlock>(panel).First(text => text.Text == Loc.T(key)))
                    .ToArray();
                for (var index = 1; index < sectionHeaders.Length; index++)
                {
                    Assert(Top(sectionHeaders[index]) >= Top(sectionHeaders[index - 1]) + sectionHeaders[index - 1].ActualHeight - 0.5,
                        "two filter panel sections overlap");
                }
                var dots = Descendants<Ellipse>(panel).ToArray();
                Assert(dots.Length == 6, "the panel lost one of its content-type dots");
                Assert(dots.Max(dot => Right(dot)) - dots.Min(dot => Right(dot)) <= 0.5,
                    "the content-type dots are not aligned on one right edge");
                var toolsCheck = typeChecks.First(check => Mentions(check.Content as string, "工具", "Tools"));
                toolsCheck.IsChecked = false;
                Pause(200);
                Assert(!surface.Filter!.ShowTools && !surface.Filter.ShowSkills,
                    "the panel's 工具与 Skill switch did not drive the real filter");
                Assert(!string.IsNullOrWhiteSpace(surface.Filter.Summary)
                    && !Descendants<TextBlock>(panel).Any(text => string.Equals(text.Text, surface.Filter.Summary, StringComparison.Ordinal)),
                    "combined filter panel still rendered the removed bottom summary caption");
                Save(panelWindow, output, "list-mode-filter-panel-light.png");
                toolsCheck.IsChecked = true;
                Pause(150);

                surface.Filter.ShowToolsAndSkills = false;
                Pause(150);
                var reset = Descendants<Button>(panel).First(button =>
                    System.Windows.Automation.AutomationProperties.GetName(button) == Loc.T("Chat.List.Reset"));
                reset.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Pause(150);
                Assert(!surface.Filter.HasFilters, "重置 did not restore the default filter state");
            }
            finally
            {
                panelWindow.Close();
                Drain();
            }

            // 全量待确认扫描：追 NextCursor 到 null（空页也继续）、按 InteractionId 去重、按卡片消息的真实分支过滤。
            // 扫描不看当前筛选、也不看已加载多少历史，所以被隐藏或还在历史页外的待办同样能找到。
            var pageOutMessageId = Guid.NewGuid();
            var otherBranchMessageId = Guid.NewGuid();
            var unknownBranchMessageId = Guid.NewGuid();

            PageResult<InteractionView> PendingPage(string? cursor) => cursor switch
            {
                null => new PageResult<InteractionView>
                {
                    Items =
                    [
                        PendingCard(interactionId, interactionMessageId, projectId),
                        PendingCard(interactionId, interactionMessageId, projectId),
                        PendingCard(Guid.NewGuid(), pageOutMessageId, projectId)
                    ],
                    NextCursor = "c1"
                },
                "c1" => new PageResult<InteractionView> { Items = [], NextCursor = "c2" },
                _ => new PageResult<InteractionView>
                {
                    Items =
                    [
                        PendingCard(Guid.NewGuid(), otherBranchMessageId, projectId),
                        PendingCard(Guid.NewGuid(), unknownBranchMessageId, projectId)
                    ],
                    NextCursor = null
                }
            };

            MessageView PendingMessage(Guid messageId) => messageId switch
            {
                _ when messageId == interactionMessageId || messageId == pageOutMessageId =>
                    BranchMessage(messageId, projectId, branchId),
                _ when messageId == otherBranchMessageId => BranchMessage(messageId, projectId, Guid.NewGuid()),
                _ => BranchMessage(messageId, projectId, null)
            };

            // 页面来源可替换：处理卡片后的重新扫描要读到新的待确认集合。
            Func<string?, PageResult<InteractionView>> pages = PendingPage;
            var pendingQuery = SearchChecksProxy.Make<IQueryService>((method, args) =>
            {
                if (method.Name == nameof(IQueryService.GetInteractionsAsync))
                    return (object)Task.FromResult(pages((string?)args![2]));
                if (method.Name == nameof(IQueryService.GetMessageAsync))
                    return (object)Task.FromResult(PendingMessage((Guid)args![1]!));
                throw new NotSupportedException(method.Name);
            });
            var pendingGateway = new ServiceGateway(pendingQuery,
                SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
                admin,
                SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
                entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, TimelineActivities = true });
            surface.Filter!.ShowCards = false;
            Pause(200);
            Assert(!surface.VisibleRows.OfType<InteractionCardViewModel>().Any(),
                "the pending card was still visible with cards filtered out");
            var scan = new ChatListPendingScan(pendingGateway, projectId, () => branchId);
            surface.UsePendingScan(scan);
            Pump(scan.RunAsync());
            Assert(scan.PagesRead == 3, "the scan stopped on an empty page instead of following NextCursor to the end");
            Assert(scan.ConfirmedCount == 2 && scan.UnverifiedCount == 1,
                "the scan did not dedupe by interaction id or filter by the card message's real branch");
            Assert(!scan.IsComplete && scan.IncompleteReason == "unverified",
                "a count with unverified cards must not be reported as a complete total");
            Assert(scan.ScannedBranchId == branchId, "the scan did not record the branch it actually read");
            Assert(scan.ConfirmedInteractionIds.Contains(interactionId),
                "a pending card hidden by the filter was not found by the scan");
            surface.Filter.ShowCards = true;
            Pause(150);

            // 面板数字：全量扫描的确认数与完整度如实显示；未核实或未读完的卡片标部分，不当作总数。
            surface.UsePendingScan(scan);
            surface.Activate();
            Pause(600);
            Assert(surface.Filter.HasPendingScan && !surface.Filter.IsPendingScanComplete && surface.Filter.PendingScanCount == 2,
                "the panel did not show the scan's confirmed count and its incomplete state");
            // 待办全在历史页外：已加载行里只有 1 张，共用状态必须按扫描结果覆盖页外的那张。
            Assert(surface.Filter.PendingCount == 1 && surface.Filter.HasPending,
                "the shared pending state did not cover a card that is still outside the loaded history");
            Assert(surface.Filter.PendingChipText.Contains("2", StringComparison.Ordinal)
                && surface.Filter.PendingChipText.Contains(Loc.T("Chat.List.PendingPartial"), StringComparison.Ordinal),
                "an unfinished scan was shown as a total instead of partial");

            // 处理卡片后重新扫描：面板数字跟着更新，不沿用旧值。
            pages = _ => new PageResult<InteractionView>
            {
                Items = [PendingCard(interactionId, interactionMessageId, projectId)],
                NextCursor = null
            };
            pendingCard.Apply(new InteractionView
            {
                InteractionId = interactionId, ProjectId = projectId, MessageId = interactionMessageId,
                RequesterAgentId = Guid.NewGuid(), RequesterConnectorId = Guid.NewGuid(),
                Kind = InteractionKinds.Confirm, Title = "确认运行测试命令", Options = [], AllowText = false,
                State = InteractionStates.Answered, Version = 7,
                CreatedAt = now.AddMinutes(-2), ExpiresAt = now.AddHours(1)
            });
            Pause(600);
            Assert(surface.Filter.IsPendingScanComplete && surface.Filter.PendingScanCount == 1
                && surface.Filter.PendingChipText == "1",
                "the panel kept the old number after a card was handled");

            // 换分支或重扫期间：旧数字先作废，不留在面板上。
            var gate = new TaskCompletionSource<PageResult<InteractionView>>();
            var slowQuery = SearchChecksProxy.Make<IQueryService>((method, _) =>
                method.Name == nameof(IQueryService.GetInteractionsAsync)
                    ? (object)gate.Task
                    : throw new NotSupportedException(method.Name));
            var slowGateway = new ServiceGateway(slowQuery,
                SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
                admin,
                SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
                entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, TimelineActivities = true });
            surface.UsePendingScan(new ChatListPendingScan(slowGateway, projectId, () => branchId));
            pendingCard.Apply(new InteractionView
            {
                InteractionId = interactionId, ProjectId = projectId, MessageId = interactionMessageId,
                RequesterAgentId = Guid.NewGuid(), RequesterConnectorId = Guid.NewGuid(),
                Kind = InteractionKinds.Confirm, Title = "确认运行测试命令", Options = [], AllowText = false,
                State = InteractionStates.Pending, Version = 8,
                CreatedAt = now.AddMinutes(-2), ExpiresAt = now.AddHours(1)
            });
            Pause(400);
            Assert(!surface.Filter.HasPendingScan, "the panel kept a number while the new scan had not finished");
            gate.TrySetResult(new PageResult<InteractionView> { Items = [], NextCursor = null });
            Pause(400);

            // 已加载待办为 0、历史页外仍有待办：角标与面板共用同一状态，两边都要显示。
            // 答复后的回包只保留页外那一张；第一页为空但仍有后续游标，扫描必须追到末页。
            surface.UsePendingScan(scan);
            pages = cursor => cursor switch
            {
                null => new PageResult<InteractionView> { Items = [], NextCursor = "c1" },
                _ => new PageResult<InteractionView> { Items = [PendingCard(Guid.NewGuid(), pageOutMessageId, projectId)], NextCursor = null }
            };
            pendingCard.Apply(new InteractionView
            {
                InteractionId = interactionId, ProjectId = projectId, MessageId = interactionMessageId,
                RequesterAgentId = Guid.NewGuid(), RequesterConnectorId = Guid.NewGuid(),
                Kind = InteractionKinds.Confirm, Title = "确认运行测试命令", Options = [], AllowText = false,
                State = InteractionStates.Answered, Version = 9,
                CreatedAt = now.AddMinutes(-2), ExpiresAt = now.AddHours(1)
            });
            Pause(700);
            Assert(surface.Filter.PendingCount == 0, "the handled card was still counted as a loaded pending card");
            Assert(surface.Filter.HasPendingScan && surface.Filter.IsPendingScanComplete && surface.Filter.PendingScanCount == 1
                && surface.Filter.HasPending && surface.Filter.PendingChipText == "1",
                "a pending card outside the loaded history did not reach the shared pending state");

            // 页外回复目标：按真实 ReplyToMessageId 批量核实作者；核实过才用于引用胶囊和「涉及我」，读不到只说未知。
            var outOfPageTargetId = Guid.NewGuid();
            var invisibleTargetId = Guid.NewGuid();
            var outOfPageReply = new MessageItemViewModel(friend, "页外回复：目标不在已加载范围。", now.AddMinutes(9))
            {
                MessageId = Guid.NewGuid(),
                ReplyToMessageId = outOfPageTargetId
            };
            var invisibleReply = new MessageItemViewModel(friend, "不可见回复：目标读不到。", now.AddMinutes(9).AddSeconds(10))
            {
                MessageId = Guid.NewGuid(),
                ReplyToMessageId = invisibleTargetId
            };
            group.AppendTimeline(outOfPageReply, now.AddMinutes(9));
            group.AppendTimeline(invisibleReply, now.AddMinutes(9).AddSeconds(10));
            Pause(300);

            var quoteSource = new SyntheticQuoteTargetSource([
                QuoteMessage(outOfPageTargetId, projectId, branchId, null, "Exia", "我的页外消息")
            ]);
            surface.UseQuoteTargetSource(quoteSource, projectId, branchId);
            WaitFor(() => surface.QuoteTargets.For(outOfPageTargetId) is { IsKnown: true }
                && surface.QuoteTargets.For(invisibleTargetId) is { IsKnown: false }, "the initial quote target page did not arrive");
            var askedTargets = quoteSource.Calls.SelectMany(call => call.Ids).ToHashSet();
            Assert(askedTargets.Contains(outOfPageTargetId) && askedTargets.Contains(invisibleTargetId),
                "the query did not use the rows' real ReplyToMessageId values");
            Assert(outOfPageReply.ReplyToText is not null && outOfPageReply.ReplyToText!.Contains("Exia", StringComparison.Ordinal),
                "the verified author was not used for the quote capsule");
            Assert(surface.Filter.Involves(outOfPageReply),
                "a reply to my verified out-of-page message was not counted as involving me");
            Assert(invisibleReply.ReplyToText == Loc.T("Chat.List.QuoteUnknown"),
                "an unreadable reply target did not show as unknown");
            Assert(!surface.Filter.Involves(invisibleReply),
                "an unverified reply target was counted as involving me");

            // 切分支迟到的结果不写进新范围：整体重置后，旧范围在途的页直接丢弃。
            var lateTargetId = Guid.NewGuid();
            var lateReply = new MessageItemViewModel(friend, "迟到的页外回复。", now.AddMinutes(10))
            {
                MessageId = Guid.NewGuid(),
                ReplyToMessageId = lateTargetId
            };
            group.AppendTimeline(lateReply, now.AddMinutes(10));
            Pause(300);
            var late = new ControllableQuoteTargetSource();
            surface.UseQuoteTargetSource(late, projectId, branchId);
            WaitFor(() => late.Calls.Count >= 1, "the out-of-page query did not start");
            surface.UseQuoteTargetSource(late, projectId, branchId);
            WaitFor(() => late.Calls.Count >= 2, "the scope reset did not ask again");
            late.Complete(0, [QuoteMessage(lateTargetId, projectId, branchId, null, "Exia", "旧范围的页外消息")]);
            Pause(300);
            Assert(surface.QuoteTargets.For(lateTargetId) is null,
                "a late page from the previous scope was applied to the new scope");
            late.Complete(1, [QuoteMessage(lateTargetId, projectId, branchId, null, "Exia", "新范围的页外消息")]);
            WaitFor(() => surface.QuoteTargets.For(lateTargetId) is { IsKnown: true },
                "the page of the current scope was not applied");

            // 超过服务端单批上限的页外目标：按 50 分批读完，逐批保留代际检查，不把后面的目标截成未知。
            var bulkTargets = new Dictionary<Guid, MessageView>();
            var bulkRows = new List<MessageItemViewModel>();
            for (var index = 0; index < 120; index++)
            {
                var targetId = Guid.NewGuid();
                bulkTargets[targetId] = QuoteMessage(targetId, projectId, branchId, null, "Exia", $"页外消息 {index}");
                bulkRows.Add(new MessageItemViewModel(friend, $"批量页外回复 {index}。", now.AddMinutes(11).AddSeconds(index))
                {
                    MessageId = Guid.NewGuid(),
                    ReplyToMessageId = targetId
                });
            }

            foreach (var row in bulkRows) group.AppendTimeline(row, row.CreatedAt);
            Pause(500);
            var bulkQuotes = new MapQuoteTargetSource(bulkTargets);
            surface.UseQuoteTargetSource(bulkQuotes, projectId, branchId);
            WaitFor(() => bulkTargets.Keys.All(id => surface.QuoteTargets.For(id) is { IsKnown: true }),
                "the out-of-page quote target batches did not finish");
            Assert(bulkQuotes.Calls.Count >= 3 && bulkQuotes.Calls.All(call => call.Ids.Count <= 50),
                "the out-of-page targets were not read in batches within the server's per-call limit");
            Assert(bulkTargets.Keys.All(bulkQuotes.Calls.SelectMany(call => call.Ids).ToHashSet().Contains),
                "not every out-of-page target was asked for");
            Assert(bulkRows.All(row => row.ReplyToText is not null && row.ReplyToText!.Contains("Exia", StringComparison.Ordinal)),
                "targets beyond the first batch were left unverified");

            // 系统消息不是「我」：优先采用服务端明确的作者类型；旧服务没有这个字段时沿用兼容口径。
            var systemTargetId = Guid.NewGuid();
            var legacyTargetId = Guid.NewGuid();
            var systemReply = new MessageItemViewModel(friend, "回复系统消息。", now.AddMinutes(12))
            {
                MessageId = Guid.NewGuid(),
                ReplyToMessageId = systemTargetId
            };
            var legacyReply = new MessageItemViewModel(friend, "回复旧服务里的我的消息。", now.AddMinutes(12).AddSeconds(5))
            {
                MessageId = Guid.NewGuid(),
                ReplyToMessageId = legacyTargetId
            };
            group.AppendTimeline(systemReply, now.AddMinutes(12));
            group.AppendTimeline(legacyReply, now.AddMinutes(12).AddSeconds(5));
            Pause(300);
            surface.UseQuoteTargetSource(new MapQuoteTargetSource(new Dictionary<Guid, MessageView>
            {
                [systemTargetId] = QuoteMessage(systemTargetId, projectId, branchId, null, "系统", "系统消息", authorKind: "system"),
                [legacyTargetId] = QuoteMessage(legacyTargetId, projectId, branchId, null, "Exia", "旧服务里的我的消息")
            }), projectId, branchId);
            Pause(900);
            Assert(!surface.Filter.Involves(systemReply), "a reply to a system message was counted as involving me");
            Assert(surface.Filter.Involves(legacyReply),
                "a reply to my own message from a service without an author kind was not counted");

            // 归属接缝：显式合成 fixture 只按真实输入 ID 返回映射；列表不自行推导，未映射即未归属。
            UseActivityFeed(new TimelineActivitiesViewModel(gateway, projectId, () => branchId));
            Pause(500);
            var toolRow = surface.Activities!.Items.First(row => row.View.ActivityId == "synth-tool");
            var skillRow = surface.Activities.Items.First(row => row.View.ActivityId == "synth-skill");
            var planRow = surface.Activities.Items.First(row => row.View.ActivityId == "synth-plan");
            var otherTurnRow = surface.Activities.Items.First(row => row.View.ActivityId == "synth-tool-other-turn");
            Assert(toolRow.IsUnattributed && planRow.IsUnattributed,
                "rows were attributed before any attribution source existed");

            var actionId = "synthetic-action-1";
            var sourceEventId = Guid.NewGuid();
            var anchorId = first.MessageId!.Value;
            var sourceId = mention.MessageId!.Value;
            var attributed = new SyntheticAttributionSource(new ActivityAttributionPage(projectId, branchId, [], [],
            [
                new ActivityItemAttribution("synth-tool",
                    new ActivityTurnAttribution(membershipId, agentId, actionId, sourceEventId, sourceId, anchorId)),
                new ActivityItemAttribution("synth-skill",
                    new ActivityTurnAttribution(membershipId, agentId, actionId, sourceEventId, sourceId, null)),
                new ActivityItemAttribution("synth-tool-other-turn",
                    new ActivityTurnAttribution(membershipId, agentId, actionId, sourceEventId, sourceId, null))
            ], []));
            surface.UseAttributionSource(attributed, projectId, branchId);
            Pause(400);
            Assert(attributed.Calls.Count == 1
                && attributed.Calls[0].ProjectId == projectId && attributed.Calls[0].BranchId == branchId,
                "the attribution query was not scoped to the current project and branch");
            var asked = attributed.Calls[0].Query.ActivityIds;
            Assert(asked.Contains("synth-tool") && asked.Contains("synth-skill")
                && asked.All(id => surface.Activities.Items.Any(row => row.View.ActivityId == id)),
                "the attribution query did not use only the real loaded activity ids");
            Assert(asked.Count <= ActivityAttributionQuery.MaxReferencesPerKind,
                "the query exceeded the shared contract's per-kind cap");
            Assert(!toolRow.IsUnattributed && toolRow.Attribution!.ActionId == actionId
                && toolRow.UserAnchorMessageId == anchorId,
                "a confirmed mapping was not applied to its row");
            Assert(planRow.IsUnattributed,
                "an unmapped activity must stay unattributed instead of being derived by the list");
            Assert(!otherTurnRow.IsUnattributed && otherTurnRow.Attribution!.ActionId == actionId,
                "the other native turn of the same action was not attributed");
            var actionGroups = surface.VisibleRows.OfType<ChatListActivityGroupViewModel>().ToArray();
            Assert(actionGroups.Any(group => group.Items.Contains(toolRow) && group.Items.Contains(skillRow)
                && group.Items.Contains(otherTurnRow)) && !surface.VisibleRows.Contains(planRow),
                "independent per-item attribution changed consecutive friend grouping or exposed default-hidden plan row");
            surface.Filter!.ShowPlanChanges = true;
            Pause(100);
            Assert(surface.VisibleRows.Contains(planRow), "opting in to ShowPlanChanges did not reveal planRow");
            surface.Filter.ShowPlanChanges = false;
            Pause(100);

            // Turns 按 (MembershipId, ActionId) 查：同一次广播里两位好友的同一 action 各是各的一轮。
            surface.Attributions.Apply(new ActivityAttributionPage(projectId, branchId,
            [
                new ActivityTurnAttribution(membershipId, agentId, actionId, sourceEventId, sourceId, anchorId),
                new ActivityTurnAttribution(otherMembershipId, otherAgentId, actionId, Guid.NewGuid(), null, null)
            ], [], [], []));
            Assert(surface.Attributions.ForTurn(new ActivityTurnRef(membershipId, actionId)) is not null
                && surface.Attributions.ForTurn(new ActivityTurnRef(otherMembershipId, actionId)) is not null
                && surface.Attributions.ForTurn(new ActivityTurnRef(Guid.NewGuid(), actionId)) is null,
                "turns of different members that share an action id were not kept apart");

            // 迟到的冲突结果不覆盖已确认的旧轮归属。
            surface.Attributions.Apply(new ActivityAttributionPage(projectId, branchId, [], [],
            [
                new ActivityItemAttribution("synth-tool",
                    new ActivityTurnAttribution(membershipId, agentId, "synthetic-action-2", Guid.NewGuid(), sourceId, null))
            ], []));
            Assert(surface.Attributions.ForActivity("synth-tool")!.ActionId == actionId
                && surface.Attributions.Conflicts == 1,
                "a later result overwrote an already confirmed attribution");

            // 范围不符的整页直接丢弃：别的分支的映射不会混进当前分支。
            var foreignPage = new ActivityAttributionPage(projectId, Guid.NewGuid(), [], [],
            [
                new ActivityItemAttribution("synth-plan",
                    new ActivityTurnAttribution(membershipId, agentId, "synthetic-action-foreign", Guid.NewGuid(), null, null))
            ], []);
            Assert(!surface.Attributions.ApplyScoped(foreignPage, projectId, branchId)
                && surface.Attributions.RejectedPages == 1
                && surface.Attributions.ForActivity("synth-plan") is null,
                "a page from another branch was applied to this branch");

            // 没有真实聊天锚点就不发起聊天定位：宁可什么都不做，也不挂到错误主楼。
            located = null;
            surface.RequestLocateInChat(planRow);
            Assert(located is null, "an unattributed row asked the shell to locate it in chat");
            surface.RequestLocateInChat(toolRow);
            Assert(located?.MessageId == anchorId, "an attributed row did not carry its real anchor message");
            view.SetListMode(true);
            Pause(150);
            // 只有直接送达消息、没有已证明用户锚点的行：不发起聊天定位，SourceMessageId 不能当用户主楼。
            located = null;
            Assert(skillRow.UserAnchorMessageId is null && skillRow.Attribution!.SourceMessageId == sourceId,
                "a delivered source message was treated as a user anchor");
            surface.RequestLocateInChat(skillRow);
            Assert(located is null, "a row with only a delivered source message was anchored as if it were the user root");

            // 旧 Hub 不支持：共享接口的默认实现抛 NotSupportedException；列表按未归属展示，且不再重试。
            var unsupported = new SyntheticAttributionSource(null);
            surface.UseAttributionSource(unsupported, projectId, branchId);
            Pause(400);
            Assert(toolRow.IsUnattributed, "the old-Hub fallback still showed an attribution");
            Assert(unsupported.Calls.Count == 1, "an unsupported attribution query was retried");

            // 行版本更新后允许必要重查：同一个 ActivityId 换了新的真实 Sequence 就再问一次，不永久锁死未知；
            // 没变的行不再重复问，也不轮询。
            var reask = new SyntheticAttributionSource(new ActivityAttributionPage(projectId, branchId, [], [], [], []));
            surface.UseAttributionSource(reask, projectId, branchId);
            Pause(400);
            Assert(reask.Calls.Count == 1, "the first attribution query did not happen");
            surface.Activities!.ApplyPage(new TimelineActivityPage(projectId, branchId,
            [
                new TimelineActivityView
                {
                    Sequence = 9, ActivityId = "synth-plan", AgentId = agentId, MembershipId = membershipId,
                    BranchId = branchId, SessionKey = "synthetic-session", Kind = "plan", Subtype = "adjustment",
                    Summary = "更新为 5 步", Status = ReceiverWorkItemStatuses.Completed,
                    StartedAt = now, ObservedAt = now, TimeSource = "hub_observed",
                    StepsTotal = 5, StepsCompleted = 3, StepsInProgress = 1
                }
            ], false, 9, null, "partial"));
            Pause(400);
            Assert(reask.Calls.Count == 2 && reask.Calls[1].Query.ActivityIds.Contains("synth-plan")
                && reask.Calls[1].Query.ActivityIds.Count == 1,
                "a row whose real version changed was never asked again, or unchanged rows were asked again");

            // 分批读完全部已加载引用：超过每种集合上限的行在同一趟里问完，不靠下一次重建补，也不会饿死后面的窗口。
            var bulkFeed = new TimelineActivitiesViewModel(gateway, projectId, () => branchId);
            UseActivityFeed(bulkFeed);
            Pause(200);
            var bulkItems = new List<TimelineActivityView>();
            for (var index = 0; index < 250; index++)
            {
                bulkItems.Add(new TimelineActivityView
                {
                    Sequence = 100 + index, ActivityId = $"synth-bulk-{index}", AgentId = agentId, MembershipId = membershipId,
                    BranchId = branchId, SessionKey = "synthetic-session", Kind = "tool", Subtype = "read",
                    Summary = $"批量读取 {index}", Status = ReceiverWorkItemStatuses.Completed,
                    StartedAt = now.AddMinutes(-1), ObservedAt = now, TimeSource = "receiver_observed"
                });
            }

            bulkFeed.ApplyPage(new TimelineActivityPage(projectId, branchId, bulkItems, false, 349, null, "partial"));
            var bulk = new SyntheticAttributionSource(new ActivityAttributionPage(projectId, branchId, [], [], [], []));
            surface.UseAttributionSource(bulk, projectId, branchId);
            Pause(800);
            var askedAll = bulk.Calls.SelectMany(call => call.Query.ActivityIds).ToHashSet(StringComparer.Ordinal);
            Assert(bulk.Calls.Count >= 2
                && bulk.Calls.All(call => call.Query.ActivityIds.Count <= ActivityAttributionQuery.MaxReferencesPerKind)
                && bulkItems.All(item => askedAll.Contains(item.ActivityId)),
                "the pass did not read every loaded reference in batches within the contract's per-kind cap");

            // 旧 Hub → 新 Hub：能力缺失标记必须按**服务代际**重置，切到支持查询的一代后恢复读取，
            // 而不是被旧 Hub 置过的标记永久挡住。
            var commands = SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name));
            var events = SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name));
            ServiceSet? serviceSet = new ServiceSet(0, null, null, never, commands, admin, events, null);
            var switchGateway = new ServiceGateway(() => serviceSet, null);
            group.SetBranches(new ConversationBranchesViewModel(switchGateway, projectId, group, branchId));

            UseActivityFeed(new TimelineActivitiesViewModel(switchGateway, projectId, () => branchId));
            Pause(300);
            var switchable = new SwitchableAttributionSource();
            surface.UseAttributionSource(switchable, projectId, branchId);
            Pause(600);
            Assert(switchable.Calls.Count == 1, "the old-Hub attribution query did not happen once");
            surface.Activities!.ApplyPage(new TimelineActivityPage(projectId, branchId,
            [
                new TimelineActivityView
                {
                    Sequence = 400, ActivityId = "synth-generation", AgentId = agentId, MembershipId = membershipId,
                    BranchId = branchId, SessionKey = "synthetic-session", Kind = "tool", Subtype = "read",
                    Summary = "代际内的新观测", Status = ReceiverWorkItemStatuses.Completed,
                    StartedAt = now, ObservedAt = now, TimeSource = "receiver_observed"
                }
            ], false, 400, null, "partial"));
            Pause(500);
            Assert(switchable.Calls.Count == 1, "an unsupported query was retried within the same service generation");

            serviceSet = new ServiceSet(1, null, null, never, commands, admin, events, null);
            switchable.Page = new ActivityAttributionPage(projectId, branchId, [], [], [], []);
            surface.Activities!.ApplyPage(new TimelineActivityPage(projectId, branchId,
            [
                new TimelineActivityView
                {
                    Sequence = 401, ActivityId = "synth-generation-2", AgentId = agentId, MembershipId = membershipId,
                    BranchId = branchId, SessionKey = "synthetic-session", Kind = "tool", Subtype = "read",
                    Summary = "新一代的观测", Status = ReceiverWorkItemStatuses.Completed,
                    StartedAt = now, ObservedAt = now, TimeSource = "receiver_observed"
                }
            ], false, 401, null, "partial"));
            Pause(600);
            Assert(switchable.Calls.Count == 2,
                "switching to a Hub that supports the query did not resume reading after an old Hub");

            Console.WriteLine("PASS: chat list mode swaps real timeline rows, filters @me, expands through the existing message detail, restores bubbles, and keeps narrow/light/dark/high-contrast layout.");
        }
        finally
        {
            window.Close();
            group.TimelineActivities?.Dispose();
            Drain();
        }

        CheckExpandedDetailBoundsAndFilterPanel(output);
        CheckDetailFollowBottomAndLiveUpdates(output);
        CheckFilteredHiddenUpdatesStability();
        CheckItem5TrajectoryRefresh(output);
    }

    internal static void CheckExpandedDetailBoundsAndFilterPanel(string? output)
    {
        const double itemMaxHeight = 280d;
        const double groupMaxHeight = 420d;

        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var membershipId = Guid.NewGuid();
        var friend = new MemberViewModel("合成轨迹好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = agentId,
            MembershipId = membershipId
        };
        friend.SetShowThoughts(true);
        var group = new GroupViewModel("轨迹详情限高验证", "合成数据", [Colors.CadetBlue, Colors.SteelBlue], [friend], new Channel())
        {
            ProjectId = projectId
        };
        group.SetUserCallName("Exia");

        var baseTime = DateTimeOffset.Now.AddMinutes(-90);
        var cursor = baseTime;
        DateTimeOffset NextTime() => cursor = cursor.AddSeconds(15);

        static string LongLines(string prefix, string token, int lines) =>
            string.Join("\n", Enumerable.Range(1, lines).Select(i =>
                i == 2
                    ? $"{prefix} 第 {i:00} 行：{token} — 用于核对展开详情内部滚动与局部选中复制。"
                    : $"{prefix} 第 {i:00} 行：合成超长轨迹详情内容，用于验证超过高度上限时只在该条内部滚动且在窄窗下自动换行。"));

        void AddSeparator(string label)
        {
            var at = NextTime();
            group.AppendTimeline(new MessageItemViewModel(null, label, at) { MessageId = Guid.NewGuid() }, at);
        }

        // 顶部填充若干普通消息，保证外层 Rows 列表本身足够长（可滚动）。
        for (var i = 1; i <= 12; i++) AddSeparator($"外层列表顶部填充消息 {i:00}");

        // 1. 会话消息：短详情 vs 超长详情
        var shortMessageAt = NextTime();
        var shortMessage = new MessageItemViewModel(friend, "短消息详情：按内容自然展开，不出现内部滚动条。", shortMessageAt)
        {
            MessageId = Guid.NewGuid()
        };
        group.AppendTimeline(shortMessage, shortMessageAt);
        AddSeparator("消息分隔 1");

        const string messageCopyToken = "MSG_COPY_TOKEN_720";
        var longMessageAt = NextTime();
        var longMessage = new MessageItemViewModel(friend, LongLines("会话消息", messageCopyToken, 44), longMessageAt)
        {
            MessageId = Guid.NewGuid()
        };
        group.AppendTimeline(longMessage, longMessageAt);
        AddSeparator("消息分隔 2");

        // 2. 思考：短详情 vs 超长详情
        var shortThoughtAt = NextTime();
        AddSeparator("思考分隔 1");
        const string thoughtCopyToken = "THOUGHT_COPY_TOKEN_720";
        var longThoughtAt = NextTime();
        AddSeparator("思考分隔 2");

        // 3. 活动：短工具 vs 超长工具 vs 快照补全超长命令（附件 1 场景）vs 超长计划
        var shortActivityAt = NextTime();
        AddSeparator("活动分隔 1");
        const string activityCopyToken = "ACTIVITY_COPY_TOKEN_720";
        var longActivityAt = NextTime();
        AddSeparator("活动分隔 2");
        const string hydratedCommandTailToken = "HYDRATED_CMD_TAIL_TOKEN_999";
        var hydratedCommandAt = NextTime();
        var fullHydratedCommand =
            "\"C:\\\\WINDOWS\\\\System32\\\\WindowsPowerShell\\\\v1.0\\\\powershell.exe\" -Command \"git worktree list | Select-String -Pattern 'astra|hakimi|main|codex' | ForEach-Object { $_.Line.Trim() } ; Write-Output '" + hydratedCommandTailToken + "'\"\n"
            + string.Join("\n", Enumerable.Range(2, 26).Select(i => $"Write-Output \"hydrated command line {i:00}: full text stays scrollable and copyable\""));
        AddSeparator("活动分隔 2b");
        var longPlanAt = NextTime();
        AddSeparator("活动分隔 3");

        // 4. 后台：短命令 vs 超长命令 vs 超长子帮手操作历史
        var shortCommandAt = NextTime();
        AddSeparator("后台分隔 1");
        const string backgroundCopyToken = "BG_COPY_TOKEN_720";
        var longCommandAt = NextTime();
        AddSeparator("后台分隔 2");
        var longSubagentAt = NextTime();
        AddSeparator("后台分隔 3");

        // 5. 聚合详情：短聚合（2 条）vs 超长聚合（16 条，内含短子条与超长子条）
        var shortGroupStart = NextTime();
        AddSeparator("聚合分隔 1");
        var longGroupStart = NextTime();
        const string groupChildCopyToken = "GROUP_CHILD_COPY_TOKEN_720";
        for (var i = 0; i < 16; i++) NextTime();

        // 底部再补若干普通消息，保证向上/向下滚动外层列表都有余量。
        for (var i = 1; i <= 12; i++) AddSeparator($"外层列表底部填充消息 {i:00}");

        // 工作快照：提供短思考、超长思考以及超长计划步骤（22 步）
        var planUpdatedAt = longPlanAt;
        var longPlanEntries = Enumerable.Range(1, 22)
            .Select(i => new ReceiverWorkPlanEntry
            {
                Id = $"plan-step-{i:00}",
                Text = $"计划步骤 {i:00}：核对轨迹详情限高、滚动边界与窄窗换行（合成数据）",
                Status = i <= 6 ? ReceiverWorkPlanStatuses.Completed : i == 7 ? ReceiverWorkPlanStatuses.InProgress : ReceiverWorkPlanStatuses.Pending
            })
            .ToArray();

        var owner = new WorkOwner(agentId, friend.Name, friend.Initial, friend.StartColor, friend.EndColor, friend.AvatarImage, true);
        var workSnapshot = new ReceiverWorkSnapshot
        {
            UpdatedAt = cursor,
            PlanUpdatedAt = planUpdatedAt,
            Files = [],
            Plan = longPlanEntries,
            Steps = [],
            UnplannedActivity = new ReceiverWorkActivity
            {
                Items =
                [
                    new ReceiverWorkItem
                    {
                        Id = "thought-short", Kind = ReceiverWorkItemKinds.Thought, Status = ReceiverWorkItemStatuses.Completed,
                        StartedAt = shortThoughtAt, EndedAt = shortThoughtAt.AddSeconds(1), DurationMs = 420,
                        Title = "短思考", Text = "短思考详情：只有一行，应按自然高度展开。"
                    },
                    new ReceiverWorkItem
                    {
                        Id = "thought-long", Kind = ReceiverWorkItemKinds.Thought, Status = ReceiverWorkItemStatuses.Completed,
                        StartedAt = longThoughtAt, EndedAt = longThoughtAt.AddSeconds(2), DurationMs = 1800,
                        Title = "超长思考", Text = LongLines("思考正文", thoughtCopyToken, 44)
                    },
                    new ReceiverWorkItem
                    {
                        Id = "work-cmd-hydrated", Kind = ReceiverWorkItemKinds.Command, Status = ReceiverWorkItemStatuses.Completed,
                        StartedAt = hydratedCommandAt, EndedAt = hydratedCommandAt.AddMilliseconds(276), DurationMs = 276,
                        Command = fullHydratedCommand
                    }
                ]
            }
        };
        group.Work.Apply(new ReceiverWorkListView
        {
            ProjectId = projectId,
            Items =
            [
                new ReceiverWorkView
                {
                    AgentId = agentId, AgentName = friend.Name, MembershipId = membershipId,
                    SessionKey = "detail-scroll-session", Revision = 1, ReceivedAt = cursor, Current = true,
                    Snapshot = workSnapshot, BranchId = branchId
                }
            ]
        }, new Dictionary<Guid, WorkOwner> { [agentId] = owner });

        // 后台任务：短命令、超长命令、超长子帮手
        var shortBgTask = new ReceiverBackgroundTask
        {
            Id = "bg-short-cmd", Kind = ReceiverBackgroundTaskKinds.Command,
            Title = "短后台命令", Detail = "echo ok", Result = "ok",
            Status = ReceiverWorkItemStatuses.Completed, StartedAt = shortCommandAt, EndedAt = shortCommandAt.AddSeconds(1),
            UpdatedAt = shortCommandAt.AddSeconds(1), DurationMs = 120
        };
        var longBgTask = new ReceiverBackgroundTask
        {
            Id = "bg-long-cmd", Kind = ReceiverBackgroundTaskKinds.Command,
            Title = "超长后台命令",
            Detail = LongLines("命令详情", backgroundCopyToken, 24),
            Result = LongLines("命令输出", "BG_OUTPUT_LINE", 28),
            Status = ReceiverWorkItemStatuses.Completed, StartedAt = longCommandAt, EndedAt = longCommandAt.AddSeconds(3),
            UpdatedAt = longCommandAt.AddSeconds(3), DurationMs = 3100
        };
        var longSubagentTask = new ReceiverBackgroundTask
        {
            Id = "bg-long-subagent", Kind = ReceiverBackgroundTaskKinds.Subagent,
            Title = "超长子帮手操作列表",
            Status = ReceiverWorkItemStatuses.Completed, StartedAt = longSubagentAt, EndedAt = longSubagentAt.AddSeconds(5),
            UpdatedAt = longSubagentAt.AddSeconds(5), DurationMs = 5000, ActivityCount = 24
        };
        var shortBgView = new BackgroundTaskView
        {
            AgentId = agentId, AgentName = friend.Name, MembershipId = membershipId, BranchId = branchId,
            SessionKey = "detail-scroll-session", ReceivedAt = cursor, Live = false, Task = shortBgTask
        };
        var longBgView = new BackgroundTaskView
        {
            AgentId = agentId, AgentName = friend.Name, MembershipId = membershipId, BranchId = branchId,
            SessionKey = "detail-scroll-session", ReceivedAt = cursor, Live = false, Task = longBgTask
        };
        var longSubagentView = new BackgroundTaskView
        {
            AgentId = agentId, AgentName = friend.Name, MembershipId = membershipId, BranchId = branchId,
            SessionKey = "detail-scroll-session", ReceivedAt = cursor, Live = false, Task = longSubagentTask
        };
        group.Background.Apply(
            [shortBgView, longBgView, longSubagentView],
            [
                BackgroundTaskRow.Create(shortBgView, owner, cursor),
                BackgroundTaskRow.Create(longBgView, owner, cursor),
                BackgroundTaskRow.Create(longSubagentView, owner, cursor)
            ]);

        var subagentItem = group.Background.Items.Single(item => item.Row.Source.Task.Id == "bg-long-subagent");
        subagentItem.ApplyHistory(
            Enumerable.Range(1, 24).Select(i => new ReceiverBackgroundTaskOperation
            {
                Id = $"op-{i:00}", Tool = "read",
                Summary = $"子帮手操作 {i:00}：核对轨迹后台详情内部滚动与窄窗表现",
                At = longSubagentAt.AddMilliseconds(i * 100), Status = "completed", DurationMs = 95
            }).ToArray(),
            cursor,
            subagentItem.HistoryRevision);

        // 时间线活动：短活动、超长工具活动、超长计划活动、短聚合（2 条）、超长聚合（16 条）
        var activityViews = new List<TimelineActivityView>
        {
            new()
            {
                Sequence = 1, ActivityId = "act-short", AgentId = agentId, MembershipId = membershipId,
                BranchId = branchId, SessionKey = "detail-scroll-session", Kind = "tool", Subtype = "read",
                Summary = "短活动详情：读取单个配置文件", Status = ReceiverWorkItemStatuses.Completed,
                StartedAt = shortActivityAt, EndedAt = shortActivityAt.AddMilliseconds(180), ObservedAt = shortActivityAt,
                DurationMs = 180, TimeSource = "receiver_observed"
            },
            new()
            {
                Sequence = 2, ActivityId = "act-long", AgentId = agentId, MembershipId = membershipId,
                BranchId = branchId, SessionKey = "detail-scroll-session", Kind = "tool", Subtype = "command",
                Summary = LongLines("工具详情", activityCopyToken, 44), Status = ReceiverWorkItemStatuses.Completed,
                StartedAt = longActivityAt, EndedAt = longActivityAt.AddSeconds(2), ObservedAt = longActivityAt,
                DurationMs = 2100, TimeSource = "receiver_observed"
            },
            new()
            {
                Sequence = 6, ActivityId = "act-hydrated-cmd", AgentId = agentId, MembershipId = membershipId,
                BranchId = branchId, SessionKey = "detail-scroll-session", Kind = "tool", Subtype = "command",
                Summary = null, Status = ReceiverWorkItemStatuses.Completed,
                StartedAt = hydratedCommandAt, EndedAt = hydratedCommandAt.AddMilliseconds(276), ObservedAt = hydratedCommandAt,
                DurationMs = 276, TimeSource = "receiver_observed"
            },
            new()
            {
                Sequence = 3, ActivityId = "act-long-plan", AgentId = agentId, MembershipId = membershipId,
                BranchId = branchId, SessionKey = "detail-scroll-session", Kind = "plan", Subtype = "adjustment",
                Summary = "更新为 22 步执行计划", Status = ReceiverWorkItemStatuses.Completed,
                StartedAt = longPlanAt, ObservedAt = longPlanAt, PlanUpdatedAt = planUpdatedAt,
                StepsTotal = 22, StepsCompleted = 6, StepsInProgress = 1, TimeSource = "receiver_observed"
            },
            new()
            {
                Sequence = 4, ActivityId = "grp-short-1", AgentId = agentId, MembershipId = membershipId,
                BranchId = branchId, SessionKey = "detail-scroll-session", Kind = "tool", Subtype = "read",
                Summary = "短聚合子活动 1", Status = ReceiverWorkItemStatuses.Completed,
                StartedAt = shortGroupStart, EndedAt = shortGroupStart.AddMilliseconds(120), ObservedAt = shortGroupStart,
                DurationMs = 120, TimeSource = "receiver_observed"
            },
            new()
            {
                Sequence = 5, ActivityId = "grp-short-2", AgentId = agentId, MembershipId = membershipId,
                BranchId = branchId, SessionKey = "detail-scroll-session", Kind = "tool", Subtype = "search",
                Summary = "短聚合子活动 2", Status = ReceiverWorkItemStatuses.Completed,
                StartedAt = shortGroupStart.AddSeconds(1), EndedAt = shortGroupStart.AddSeconds(2), ObservedAt = shortGroupStart.AddSeconds(1),
                DurationMs = 150, TimeSource = "receiver_observed"
            }
        };
        for (var i = 0; i < 16; i++)
        {
            var at = longGroupStart.AddSeconds(i);
            activityViews.Add(new TimelineActivityView
            {
                Sequence = 10 + i,
                ActivityId = $"grp-long-{i:00}",
                AgentId = agentId,
                MembershipId = membershipId,
                BranchId = branchId,
                SessionKey = "detail-scroll-session",
                Kind = "tool",
                Subtype = i % 2 == 0 ? "read" : "command",
                Summary = i == 0
                    ? "聚合组内短子活动：滚轮应继续驱动外层超长聚合区。"
                    : i == 1
                        ? LongLines("聚合内超长子活动", groupChildCopyToken, 44)
                        : $"聚合组内常规活动 {i:00}：验证聚合详情超过高度上限后内部滚动。",
                Status = ReceiverWorkItemStatuses.Completed,
                StartedAt = at,
                EndedAt = at.AddMilliseconds(200),
                ObservedAt = at,
                DurationMs = 200,
                TimeSource = "receiver_observed"
            });
        }

        var activityPage = new TimelineActivityPage(projectId, branchId, activityViews, false, 30, null, "complete");
        var never = SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name));
        var admin = SearchChecksProxy.Make<IAdminService>((method, _) =>
            method.Name == nameof(IAdminService.GetTimelineActivitiesAsync)
                ? Task.FromResult(activityPage)
                : throw new NotSupportedException(method.Name));
        var gateway = new ServiceGateway(never,
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            admin,
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, TimelineActivities = true });
        var feed = new TimelineActivitiesViewModel(gateway, projectId, () => branchId);
        group.SetTimelineActivities(feed);
        feed.Start();

        var view = new ChatView { DataContext = new ChatFixture(group) { Settings = { TimelineRenderCount = 100 } } };
        var window = Show(view, 860, 820);
        try
        {
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)view.FindName("MessageHistory"));
            view.SetListMode(true);
            Pause(450);

            var surface = (ChatListView)view.FindName("ListSurface");
            var list = (ListBox)surface.FindName("Rows");
            var outerScroll = Descendants<ScrollViewer>(list).First();
            list.UpdateLayout();
            Drain();
            Assert(outerScroll.ScrollableHeight > 200,
                $"outer trajectory list must be scrollable to test wheel isolation (ScrollableHeight={outerScroll.ScrollableHeight:F1})");

            static void SendWheel(IInputElement target, int delta)
            {
                var preview = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent,
                    Source = target
                };
                target.RaiseEvent(preview);
                if (!preview.Handled)
                {
                    target.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
                    {
                        RoutedEvent = UIElement.MouseWheelEvent,
                        Source = target
                    });
                }
                Drain();
            }

            static void AssertTextBoxCopy(TextBox text, string token, string label)
            {
                var start = text.Text.IndexOf(token, StringComparison.Ordinal);
                Assert(start >= 0, $"{label}: copy token '{token}' missing");
                var glyph = text.GetRectFromCharacterIndex(start);
                Assert(!glyph.IsEmpty && text.InputHitTest(new Point(glyph.Left + 1, glyph.Top + glyph.Height / 2)) is not null,
                    $"{label}: text could not be hit-tested inside detail scroll");
                text.Select(start, token.Length);
                string? copied = null;
                DataObjectCopyingEventHandler capture = (_, args) =>
                {
                    copied = args.DataObject.GetData(DataFormats.UnicodeText) as string;
                    args.CancelCommand();
                };
                DataObject.AddCopyingHandler(text, capture);
                try
                {
                    Assert(ApplicationCommands.Copy.CanExecute(null, text), $"{label}: Copy command disabled");
                    ApplicationCommands.Copy.Execute(null, text);
                    Assert(copied == token, $"{label}: copied '{copied}' instead of '{token}'");
                }
                finally { DataObject.RemoveCopyingHandler(text, capture); }
            }

            static void AssertMessageCopy(SelectableMessage message, string token, string label)
            {
                TextPointer? startPtr = null;
                TextPointer? endPtr = null;
                for (var p = message.Document.ContentStart; p is not null; p = p.GetNextContextPosition(LogicalDirection.Forward))
                {
                    if (p.GetPointerContext(LogicalDirection.Forward) != TextPointerContext.Text) continue;
                    var runText = p.GetTextInRun(LogicalDirection.Forward);
                    var idx = runText.IndexOf(token, StringComparison.Ordinal);
                    if (idx < 0) continue;
                    startPtr = p.GetPositionAtOffset(idx, LogicalDirection.Forward);
                    endPtr = startPtr?.GetPositionAtOffset(token.Length, LogicalDirection.Forward);
                    break;
                }
                Assert(startPtr is not null && endPtr is not null, $"{label}: token '{token}' not found in SelectableMessage");
                var rect = startPtr!.GetCharacterRect(LogicalDirection.Forward);
                Assert(!rect.IsEmpty && message.InputHitTest(new Point(rect.Left + 1, rect.Top + rect.Height / 2)) is not null,
                    $"{label}: SelectableMessage token could not be hit-tested");
                message.Selection.Select(startPtr, endPtr!);
                Assert(message.Selection.Text == token && ApplicationCommands.Copy.CanExecute(null, message),
                    $"{label}: SelectableMessage selection/copy failed (selected='{message.Selection.Text}')");
            }

            FrameworkElement RealizeTopRow(object row)
            {
                list.ScrollIntoView(row);
                list.UpdateLayout();
                Pause(120);
                list.UpdateLayout();
                var container = list.ItemContainerGenerator.ContainerFromItem(row) as FrameworkElement;
                for (var attempt = 0; container is null && attempt < 4; attempt++)
                {
                    list.ScrollIntoView(row);
                    Pause(150);
                    list.UpdateLayout();
                    container = list.ItemContainerGenerator.ContainerFromItem(row) as FrameworkElement;
                }
                return container ?? throw new InvalidOperationException($"row {row.GetType().Name} was not realized");
            }

            void CenterInOuter(FrameworkElement container)
            {
                outerScroll.UpdateLayout();
                var top = container.TranslatePoint(default, outerScroll).Y;
                var target = Math.Clamp(outerScroll.VerticalOffset + top - 80, 40, Math.Max(40, outerScroll.ScrollableHeight - 40));
                outerScroll.ScrollToVerticalOffset(target);
                list.UpdateLayout();
                Drain();
            }

            void AssertNoHorizontalOverflow(FrameworkElement container, FrameworkElement contentHost, string label)
            {
                container.UpdateLayout();
                contentHost.UpdateLayout();
                var right = contentHost.TransformToAncestor(container).Transform(new Point(contentHost.ActualWidth, 0)).X;
                Assert(right <= container.ActualWidth + 1.0,
                    $"{label}: detail content right edge {right:F1} exceeded row width {container.ActualWidth:F1}");
                Assert(!Descendants<ScrollViewer>(container).Any(sv => sv.Name is "DetailScroll" or "GroupDetailScroll"),
                    $"{label}: expanded detail must not instantiate inner ScrollViewer (single outer scrollbar only)");
            }

            void AssertHoverCopyAll(FrameworkElement container, FrameworkElement? bodyControl,
                string expectedText, string label, Action? capture = null)
            {
                var frame = Descendants<Grid>(container).First(g => g.Name == "DetailFrame");
                var copyBtn = Descendants<Button>(frame).Single(b => b.Name == "CopyDetailButton");
                var hoverKey = (DependencyPropertyKey)typeof(UIElement).GetField("IsMouseOverPropertyKey",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
                var previousHover = frame.IsMouseOver;
                string? capturedCopy = null;
                var previousWriter = surface.CopyTextWriter;
                surface.CopyTextWriter = text => { capturedCopy = text; return true; };
                try
                {
                    // The real pointer may already be over this row when the window opens.
                    frame.SetValue(hoverKey, false);
                    frame.UpdateLayout();
                    Assert(!copyBtn.IsVisible, $"{label}: hover copy button was visible before hovering detail");
                    var bodyWidthBefore = bodyControl?.ActualWidth ?? 0;

                    frame.SetValue(hoverKey, true);
                    Drain();
                    frame.UpdateLayout();

                    Assert(copyBtn.IsVisible, $"{label}: hover copy button did not appear on detail hover");
                    if (bodyControl is not null)
                    {
                        Assert(Math.Abs(bodyControl.ActualWidth - bodyWidthBefore) <= 0.5,
                            $"{label}: hover copy button squeezed body text width ({bodyWidthBefore:F1} -> {bodyControl.ActualWidth:F1})");
                    }

                    var copyPos = copyBtn.TransformToAncestor(frame).Transform(new Point(0, 0));
                    var copyRight = copyPos.X + copyBtn.ActualWidth;
                    Assert(copyPos.Y >= 0 && copyPos.Y <= 12 && copyRight <= frame.ActualWidth + 1.0,
                        $"{label}: hover copy button was not placed at top-right ({copyPos.X:F1},{copyPos.Y:F1}, right={copyRight:F1}, frameW={frame.ActualWidth:F1})");

                    capture?.Invoke();

                    var peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(copyBtn);
                    ((System.Windows.Automation.Provider.IInvokeProvider)peer).Invoke();
                    Drain();
                    Assert(string.Equals(capturedCopy, expectedText, StringComparison.Ordinal),
                        $"{label}: copy-all button copied wrong text (len={capturedCopy?.Length ?? -1} vs expected={expectedText.Length})");
                    Assert(Equals(copyBtn.Tag, "Copied"), $"{label}: copy-all button did not show copied feedback");
                    frame.SetValue(hoverKey, false);
                    frame.UpdateLayout();
                    Assert(!copyBtn.IsVisible, $"{label}: hover copy button stayed visible after hover ended");
                }
                finally
                {
                    surface.CopyTextWriter = previousWriter;
                    frame.SetValue(hoverKey, previousHover);
                    Drain();
                }
            }

            void CheckShortDetail(object row, Action<bool> setExpanded, Func<FrameworkElement, IInputElement> wheelTarget,
                double maxShortHeight, string label, string? expectedCopyText = null)
            {
                var collapsedContainer = RealizeTopRow(row);
                Assert(!HasInnerScrollViewer(collapsedContainer)
                    && !Descendants<Button>(collapsedContainer).Any(b => b.Name == "CopyDetailButton"),
                    $"{label}: collapsed detail eagerly instantiated ScrollViewer or CopyDetailButton");

                setExpanded(true);
                Drain();
                var container = RealizeTopRow(row);
                CenterInOuter(container);
                var host = Descendants<Grid>(container).FirstOrDefault(g => g.Name == "DetailFrame")
                    ?? (FrameworkElement)Descendants<ItemsControl>(container).First(ic => ic.Name == "Details");
                host.UpdateLayout();
                Assert(host.IsVisible && host.ActualHeight > 0 && host.ActualHeight < maxShortHeight,
                    $"{label}: short detail unexpected height ({host.ActualHeight:F1}, cap={maxShortHeight})");
                AssertNoHorizontalOverflow(container, host, label);

                if (expectedCopyText is not null)
                {
                    AssertHoverCopyAll(container, wheelTarget(container) as FrameworkElement, expectedCopyText, label);
                }

                var outerBefore = outerScroll.VerticalOffset;
                var direction = outerBefore < outerScroll.ScrollableHeight - 40 ? -120 : 120;
                SendWheel(wheelTarget(container), direction);
                Assert(Math.Abs(outerScroll.VerticalOffset - outerBefore) > 1,
                    $"{label}: wheel over short detail did not scroll outer list ({outerBefore:F1} -> {outerScroll.VerticalOffset:F1})");
                setExpanded(false);
                Drain();
            }

            void CheckLongDetail(object row, Action<bool> setExpanded, Func<FrameworkElement, IInputElement> wheelTarget,
                double expectedMinHeight, Action<FrameworkElement>? verifyCopy, string label, bool keepExpanded = false,
                string? expectedCopyText = null, Action? captureHover = null)
            {
                var collapsedContainer = RealizeTopRow(row);
                if (row is ChatListActivityGroupViewModel)
                {
                    var details = Descendants<ItemsControl>(collapsedContainer).FirstOrDefault(ic => ic.Name == "Details");
                    Assert(details is null || details.ItemsSource is null, $"{label}: collapsed group eagerly bound Details.ItemsSource");
                }
                else
                {
                    Assert(!Descendants<ScrollViewer>(collapsedContainer).Any()
                        && !Descendants<Button>(collapsedContainer).Any(b => b.Name == "CopyDetailButton"),
                        $"{label}: collapsed detail eagerly instantiated ScrollViewer or CopyDetailButton");
                }

                setExpanded(true);
                Drain();
                var container = RealizeTopRow(row);
                CenterInOuter(container);
                var host = Descendants<Grid>(container).FirstOrDefault(g => g.Name == "DetailFrame")
                    ?? (FrameworkElement)Descendants<ItemsControl>(container).First(ic => ic.Name == "Details");
                host.UpdateLayout();
                Drain();
                Assert(host.IsVisible && host.ActualHeight > 60,
                    $"{label}: expanded inline detail did not render naturally (H={host.ActualHeight:F1})");
                AssertNoHorizontalOverflow(container, host, label);
                Assert(!HasInnerScrollViewer(container),
                    $"{label}: Item 5 requires single outer scrollbar only (found inner ScrollViewer)");

                // Mouse wheel over inline expanded detail MUST scroll the single outer trajectory list smoothly!
                var outerBefore = outerScroll.VerticalOffset;
                var direction = outerBefore < outerScroll.ScrollableHeight - 40 ? -120 : 120;
                SendWheel(wheelTarget(container), direction);
                Assert(Math.Abs(outerScroll.VerticalOffset - outerBefore) > 1,
                    $"{label}: wheel over expanded inline detail did not scroll the outer list ({outerBefore:F1} -> {outerScroll.VerticalOffset:F1})");
                CenterInOuter(container);

                if (expectedCopyText is not null)
                {
                    AssertHoverCopyAll(container, wheelTarget(container) as FrameworkElement, expectedCopyText, label, captureHover);
                }

                verifyCopy?.Invoke(container);

                if (!keepExpanded)
                {
                    setExpanded(false);
                    Drain();
                }
            }

            // A. 组合筛选面板：开启多项筛选时底部不再出现摘要文案
            var filterPopup = (Popup)view.FindName("ListFilterPopup");
            surface.Filter!.InvolvesMe = true;
            surface.Filter.ShowToolsAndSkills = false;
            surface.Filter.Granularity = ChatListGranularity.Expanded;
            surface.Filter.ShowDayDividers = true;
            filterPopup.IsOpen = true;
            Pause(250);
            var filterCard = (GlassCard)filterPopup.Child;
            var filterPanel = Descendants<ChatListFilterPanel>(filterCard).Single();
            filterPanel.UpdateLayout();
            Assert(!string.IsNullOrWhiteSpace(surface.Filter.Summary), "expected non-empty filter summary state when filters toggled");
            var filterTexts = Descendants<TextBlock>(filterPanel).Where(t => t.IsVisible).Select(t => t.Text).ToArray();
            Assert(!filterTexts.Any(text => string.Equals(text, surface.Filter.Summary, StringComparison.Ordinal)
                    || text.Contains("−", StringComparison.Ordinal)),
                $"combined filter panel still showed bottom summary text: {string.Join(" | ", filterTexts)}");
            var segmentGroup = Descendants<Border>(filterPanel).Last(b => b.Child is UniformGrid);
            var bottomMostText = Descendants<TextBlock>(filterPanel).Where(t => t.IsVisible)
                .Max(t => t.TransformToAncestor(filterPanel).Transform(new Point(0, t.ActualHeight)).Y);
            var segmentBottom = segmentGroup.TransformToAncestor(filterPanel).Transform(new Point(0, segmentGroup.ActualHeight)).Y;
            Assert(bottomMostText <= segmentBottom + 1,
                $"unexpected text rendered below granularity control in filter panel ({bottomMostText:F1} > {segmentBottom:F1})");
            SaveElement(filterCard, output, "list-filter-no-summary.png");
            filterPopup.IsOpen = false;
            surface.Filter.Clear();
            // Opt in to ShowPlanChanges so act-long-plan is also exercised in this detail check.
            surface.Filter.ShowPlanChanges = true;
            Pause(200);

            // 查找各类真实行对象
            var shortThought = surface.VisibleRows.OfType<ChatListThoughtRowViewModel>().Single(r => r.Key.EndsWith(":thought-short", StringComparison.Ordinal));
            var longThought = surface.VisibleRows.OfType<ChatListThoughtRowViewModel>().Single(r => r.Key.EndsWith(":thought-long", StringComparison.Ordinal));
            var shortActivity = surface.VisibleRows.OfType<ChatListActivityRowViewModel>().Single(r => r.View.ActivityId == "act-short");
            var longActivity = surface.VisibleRows.OfType<ChatListActivityRowViewModel>().Single(r => r.View.ActivityId == "act-long");
            var hydratedCommand = surface.VisibleRows.OfType<ChatListActivityRowViewModel>().Single(r => r.View.ActivityId == "act-hydrated-cmd");
            var longPlan = surface.VisibleRows.OfType<ChatListActivityRowViewModel>().Single(r => r.View.ActivityId == "act-long-plan");
            var shortCommand = surface.VisibleRows.OfType<ChatListBackgroundRowViewModel>().Single(r => r.Item.Row.Source.Task.Id == "bg-short-cmd");
            var longCommand = surface.VisibleRows.OfType<ChatListBackgroundRowViewModel>().Single(r => r.Item.Row.Source.Task.Id == "bg-long-cmd");
            var longSubagent = surface.VisibleRows.OfType<ChatListBackgroundRowViewModel>().Single(r => r.Item.Row.Source.Task.Id == "bg-long-subagent");
            var shortGroup = surface.VisibleRows.OfType<ChatListActivityGroupViewModel>().Single(g => g.Items.Count == 2);
            var longGroup = surface.VisibleRows.OfType<ChatListActivityGroupViewModel>().Single(g => g.Items.Count == 16);

            // 核对附件 1 同类长命令：摘要保持紧凑单行省略，展开详情与复制原文保留完整命令（不截断为 120 字）。
            Assert(hydratedCommand.HasExplicitSummary
                && hydratedCommand.Preview is { Length: <= 141 } previewText
                && previewText.Contains('…')
                && !previewText.Contains('\n')
                && !previewText.Contains(hydratedCommandTailToken, StringComparison.Ordinal),
                $"hydrated command header summary was not compact single line: '{hydratedCommand.Preview}'");
            Assert(string.Equals(hydratedCommand.DetailSummary, fullHydratedCommand, StringComparison.Ordinal)
                && string.Equals(hydratedCommand.CopyText, fullHydratedCommand, StringComparison.Ordinal),
                $"hydrated command expanded detail was truncated (detailLen={hydratedCommand.DetailSummary?.Length ?? -1} vs fullLen={fullHydratedCommand.Length})");

            // B. 会话消息（短 + 长，并覆盖 Run ContentElement 滚轮与悬停复制）
            CheckShortDetail(shortMessage, v => shortMessage.IsListExpanded = v,
                c => Descendants<SelectableMessage>(c).Single(m => m.IsVisible), 120, "short-message",
                expectedCopyText: shortMessage.Body);
            CheckLongDetail(longMessage, v => longMessage.IsListExpanded = v,
                c =>
                {
                    var msg = Descendants<SelectableMessage>(c).Single(m => m.IsVisible);
                    var run = msg.Document.Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines).OfType<Run>().FirstOrDefault();
                    return (IInputElement?)run ?? msg;
                },
                itemMaxHeight,
                c => AssertMessageCopy(Descendants<SelectableMessage>(c).Single(m => m.IsVisible), messageCopyToken, "long-message"),
                "long-message", keepExpanded: true, expectedCopyText: longMessage.Body);
            Save(window, output, "list-detail-scroll-wide-light.png");
            longMessage.IsListExpanded = false;
            Drain();

            // C. 思考（短 + 长 + 悬停复制）
            CheckShortDetail(shortThought, v => shortThought.IsExpanded = v,
                c => Descendants<TextBox>(c).Single(t => t.Name == "ThoughtText" && t.IsVisible), 90, "short-thought",
                expectedCopyText: "短思考详情：只有一行，应按自然高度展开。");
            CheckLongDetail(longThought, v => longThought.IsExpanded = v,
                c => Descendants<TextBox>(c).Single(t => t.Name == "ThoughtText" && t.IsVisible),
                itemMaxHeight,
                c => AssertTextBoxCopy(Descendants<TextBox>(c).Single(t => t.Name == "ThoughtText" && t.IsVisible), thoughtCopyToken, "long-thought"),
                "long-thought", expectedCopyText: LongLines("思考正文", thoughtCopyToken, 44));

            // D. 活动（短工具 + 超长工具 + 快照补全超长命令 + 超长计划）
            CheckShortDetail(shortActivity, v => shortActivity.IsExpanded = v,
                c => Descendants<TextBox>(c).Single(t => t.Name == "FullSummary" && t.IsVisible), 100, "short-activity",
                expectedCopyText: shortActivity.View.Summary);
            CheckLongDetail(longActivity, v => longActivity.IsExpanded = v,
                c => Descendants<TextBox>(c).Single(t => t.Name == "FullSummary" && t.IsVisible),
                itemMaxHeight,
                c => AssertTextBoxCopy(Descendants<TextBox>(c).Single(t => t.Name == "FullSummary" && t.IsVisible), activityCopyToken, "long-activity"),
                "long-activity", expectedCopyText: longActivity.View.Summary);
            CheckLongDetail(hydratedCommand, v => hydratedCommand.IsExpanded = v,
                c => Descendants<TextBox>(c).Single(t => t.Name == "FullSummary" && t.IsVisible),
                itemMaxHeight,
                c => AssertTextBoxCopy(Descendants<TextBox>(c).Single(t => t.Name == "FullSummary" && t.IsVisible), hydratedCommandTailToken, "hydrated-command"),
                "hydrated-command", expectedCopyText: fullHydratedCommand,
                captureHover: () => Save(window, output, "list-detail-command-hover-wide-light.png"));
            CheckLongDetail(longPlan, v => longPlan.IsExpanded = v,
                c => Descendants<TextBox>(c).First(t => t.Name == "StepText" && t.IsVisible),
                itemMaxHeight,
                c => AssertTextBoxCopy(Descendants<TextBox>(c).First(t => t.Name == "StepText" && t.IsVisible), "计划步骤 01", "long-plan"),
                "long-plan", expectedCopyText: string.Join("\n", longPlanEntries.Select(e => e.Text)));

            // E. 后台（短命令 + 超长命令 + 超长子帮手操作列表）
            CheckShortDetail(shortCommand, v => shortCommand.Item.IsExpanded = v,
                c => Descendants<TextBox>(c).First(t => t.IsVisible && t.Text == shortCommand.Item.Detail), 160, "short-background",
                expectedCopyText: $"{shortCommand.Item.Detail}\n\n{shortCommand.Item.Result}");
            CheckLongDetail(longCommand, v => longCommand.Item.IsExpanded = v,
                c => Descendants<TextBox>(c).Single(t => t.IsVisible && t.Text == longCommand.Item.Detail),
                itemMaxHeight,
                c => AssertTextBoxCopy(Descendants<TextBox>(c).Single(t => t.IsVisible && t.Text == longCommand.Item.Detail), backgroundCopyToken, "long-background-command"),
                "long-background-command", expectedCopyText: $"{longCommand.Item.Detail}\n\n{longCommand.Item.Result}");
            CheckLongDetail(longSubagent, v => longSubagent.Item.IsExpanded = v,
                c => Descendants<TextBox>(c).First(t => t.IsVisible && t.Text.Contains("子帮手操作 01", StringComparison.Ordinal)),
                itemMaxHeight,
                c => AssertTextBoxCopy(Descendants<TextBox>(c).First(t => t.IsVisible && t.Text.Contains("子帮手操作 01", StringComparison.Ordinal)), "子帮手操作 01", "long-background-subagent"),
                "long-background-subagent", expectedCopyText: string.Join("\n", subagentItem.Operations.Select(op => op.Title)));

            // F. 聚合详情（短聚合 + 超长聚合 + 嵌套超长子活动与嵌套短子活动的滚轮优先级与复制）
            CheckShortDetail(shortGroup, v => shortGroup.IsExpanded = v,
                c => Descendants<Button>(c).First(b => b.Name == "RowButton" && b.DataContext == shortGroup.Items[0]),
                160, "short-group");

            CheckLongDetail(longGroup, v => longGroup.IsExpanded = v,
                c => Descendants<Button>(c).First(b => b.Name == "RowButton" && b.DataContext is ChatListActivityRowViewModel),
                groupMaxHeight,
                verifyCopy: null,
                "long-group", keepExpanded: true);

            // 聚合内嵌套子活动：全部在单外层滚动内原位展开，无内部滚动条，且支持「显示其余 N 项」展开剩余子项与悬停复制。
            var groupContainer = RealizeTopRow(longGroup);
            CenterInOuter(groupContainer);
            var groupDetails = Descendants<ItemsControl>(groupContainer).Single(ic => ic.Name == "Details");
            Assert(!HasInnerScrollViewer(groupContainer),
                "expanded activity group must not contain any inner ScrollViewer");
            var showRemainingBtn = Descendants<Button>(groupContainer).Single(b => b.Name == "ShowRemainingButton");
            Assert(groupDetails.Items.Count == ChatListActivityGroupViewModel.InitialVisibleLimit
                && showRemainingBtn.IsVisible && longGroup.HiddenItemCount == 16 - ChatListActivityGroupViewModel.InitialVisibleLimit,
                $"16-item expanded group did not show initial cap + ShowRemainingButton (visible={groupDetails.Items.Count}, hidden={longGroup.HiddenItemCount})");

            var nestedShort = (ChatListActivityRowViewModel)longGroup.Items[0];
            var nestedLong = (ChatListActivityRowViewModel)longGroup.Items[1];
            nestedLong.IsExpanded = true;
            Drain();
            groupContainer.UpdateLayout();
            var nestedLongContainer = (FrameworkElement)groupDetails.ItemContainerGenerator.ContainerFromItem(nestedLong);
            Assert(!HasInnerScrollViewer(nestedLongContainer),
                "nested long child inside expanded group must not create an inner ScrollViewer");
            var nestedLongSummary = Descendants<TextBox>(nestedLongContainer).Single(t => t.Name == "FullSummary" && t.IsVisible);
            var outerOffsetBefore = outerScroll.VerticalOffset;
            SendWheel(nestedLongSummary, -120);
            Assert(Math.Abs(outerScroll.VerticalOffset - outerOffsetBefore) > 1,
                $"wheel over nested long child did not scroll the single outer list ({outerOffsetBefore:F1} -> {outerScroll.VerticalOffset:F1})");
            CenterInOuter(nestedLongContainer);
            AssertHoverCopyAll(nestedLongContainer, nestedLongSummary, nestedLong.View.Summary!, "group-nested-long-child");
            AssertTextBoxCopy(nestedLongSummary, groupChildCopyToken, "group-nested-long-child");
            Save(window, output, "list-detail-group-wide-light.png");
            nestedLong.IsExpanded = false;
            Drain();

            // 点击「显示其余 N 项」原位展开全部 16 项，依然只有外层单滚动条。
            ((System.Windows.Automation.Provider.IInvokeProvider)new System.Windows.Automation.Peers.ButtonAutomationPeer(showRemainingBtn)).Invoke();
            Drain();
            groupContainer.UpdateLayout();
            Assert(groupDetails.Items.Count == 16 && !showRemainingBtn.IsVisible && !HasInnerScrollViewer(groupContainer),
                "clicking ShowRemainingButton did not unfold all 16 items inline without inner scrollbars");

            nestedShort.IsExpanded = true;
            Drain();
            groupContainer.UpdateLayout();
            var nestedShortContainer = (FrameworkElement)groupDetails.ItemContainerGenerator.ContainerFromItem(nestedShort);
            var nestedShortSummary = Descendants<TextBox>(nestedShortContainer).Single(t => t.Name == "FullSummary" && t.IsVisible);
            outerOffsetBefore = outerScroll.VerticalOffset;
            SendWheel(nestedShortSummary, -120);
            Assert(Math.Abs(outerScroll.VerticalOffset - outerOffsetBefore) > 1,
                $"wheel over nested short child did not scroll outer list ({outerOffsetBefore:F1} -> {outerScroll.VerticalOffset:F1})");
            nestedShort.IsExpanded = false;
            longGroup.IsExpanded = false;
            Drain();

            // G. 窄窗（440 DIP）+ 深浅主题：核对所有超长详情与快照补全命令不横向溢出、维持限高内部滚动与悬停复制
            window.Width = 440;
            window.Height = 820;
            Pause(300);

            foreach (var paletteName in new[] { "Light", "Dark" })
            {
                ResourceDictionary? dark = paletteName == "Dark" ? Palette("Dark") : null;
                if (dark is not null) Application.Current.Resources.MergedDictionaries.Add(dark);
                try
                {
                    Drain();
                    CheckLongDetail(longMessage, v => longMessage.IsListExpanded = v,
                        c => Descendants<SelectableMessage>(c).Single(m => m.IsVisible),
                        itemMaxHeight,
                        c => AssertMessageCopy(Descendants<SelectableMessage>(c).Single(m => m.IsVisible), messageCopyToken, $"narrow-{paletteName}-message"),
                        $"narrow-{paletteName}-message", keepExpanded: true, expectedCopyText: longMessage.Body);
                    Save(window, output, $"list-detail-scroll-narrow-{paletteName.ToLowerInvariant()}.png");
                    longMessage.IsListExpanded = false;
                    Drain();

                    CheckLongDetail(longThought, v => longThought.IsExpanded = v,
                        c => Descendants<TextBox>(c).Single(t => t.Name == "ThoughtText" && t.IsVisible),
                        itemMaxHeight,
                        c => AssertTextBoxCopy(Descendants<TextBox>(c).Single(t => t.Name == "ThoughtText" && t.IsVisible), thoughtCopyToken, $"narrow-{paletteName}-thought"),
                        $"narrow-{paletteName}-thought", expectedCopyText: LongLines("思考正文", thoughtCopyToken, 44));

                    CheckLongDetail(longActivity, v => longActivity.IsExpanded = v,
                        c => Descendants<TextBox>(c).Single(t => t.Name == "FullSummary" && t.IsVisible),
                        itemMaxHeight,
                        c => AssertTextBoxCopy(Descendants<TextBox>(c).Single(t => t.Name == "FullSummary" && t.IsVisible), activityCopyToken, $"narrow-{paletteName}-activity"),
                        $"narrow-{paletteName}-activity", expectedCopyText: longActivity.View.Summary);

                    CheckLongDetail(hydratedCommand, v => hydratedCommand.IsExpanded = v,
                        c => Descendants<TextBox>(c).Single(t => t.Name == "FullSummary" && t.IsVisible),
                        itemMaxHeight,
                        c => AssertTextBoxCopy(Descendants<TextBox>(c).Single(t => t.Name == "FullSummary" && t.IsVisible), hydratedCommandTailToken, $"narrow-{paletteName}-hydrated-cmd"),
                        $"narrow-{paletteName}-hydrated-cmd", expectedCopyText: fullHydratedCommand,
                        captureHover: paletteName == "Dark" ? () => Save(window, output, "list-detail-command-hover-narrow-dark.png") : null);

                    CheckLongDetail(longCommand, v => longCommand.Item.IsExpanded = v,
                        c => Descendants<TextBox>(c).Single(t => t.IsVisible && t.Text == longCommand.Item.Detail),
                        itemMaxHeight,
                        c => AssertTextBoxCopy(Descendants<TextBox>(c).Single(t => t.IsVisible && t.Text == longCommand.Item.Detail), backgroundCopyToken, $"narrow-{paletteName}-background"),
                        $"narrow-{paletteName}-background", expectedCopyText: $"{longCommand.Item.Detail}\n\n{longCommand.Item.Result}");

                    CheckLongDetail(longGroup, v => longGroup.IsExpanded = v,
                        c => Descendants<Button>(c).First(b => b.Name == "RowButton" && b.DataContext is ChatListActivityRowViewModel),
                        groupMaxHeight,
                        verifyCopy: null,
                        $"narrow-{paletteName}-group");
                }
                finally
                {
                    if (dark is not null) Application.Current.Resources.MergedDictionaries.Remove(dark);
                    Drain();
                }
            }

            Console.WriteLine("PASS: trajectory expanded details cap per item with lazy loading, full hydrated commands, bottom-initial inner scroll, hover copy-all without squeezing body, and wide/narrow light/dark support.");
        }
        finally
        {
            window.Close();
            feed.Dispose();
            Drain();
        }
    }

    internal static void CheckDetailFollowBottomAndLiveUpdates(string? output)
    {
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var membershipId = Guid.NewGuid();
        var friend = new MemberViewModel("实时轨迹好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Working, "", [])
        {
            AgentId = agentId,
            MembershipId = membershipId
        };
        friend.SetShowThoughts(true);
        var group = new GroupViewModel("轨迹内层跟底与更新验证", "合成数据", [Colors.CadetBlue, Colors.SteelBlue], [friend], new Channel())
        {
            ProjectId = projectId
        };
        group.SetUserCallName("Exia");

        var baseTime = DateTimeOffset.Now.AddMinutes(-30);
        var cursor = baseTime;
        DateTimeOffset NextTime() => cursor = cursor.AddSeconds(10);

        void AddSeparator(string text)
        {
            var at = NextTime();
            group.AppendTimeline(new MessageItemViewModel(null, text, at) { MessageId = Guid.NewGuid() }, at);
        }

        for (var i = 1; i <= 8; i++) AddSeparator($"外层顶部填充 {i:00}");

        var liveThoughtAt = NextTime();
        AddSeparator("分隔-思考");
        var liveBgAt = NextTime();
        AddSeparator("分隔-后台");
        var liveActivityAt = NextTime();
        AddSeparator("分隔-活动");
        var liveGroupStart = NextTime();

        var owner = new WorkOwner(agentId, friend.Name, friend.Initial, friend.StartColor, friend.EndColor, friend.AvatarImage, true);
        var owners = new Dictionary<Guid, WorkOwner> { [agentId] = owner };
        var workRevision = 1;

        static string BuildLines(string prefix, int count) =>
            string.Join("\n", Enumerable.Range(1, count).Select(i => $"{prefix} 第 {i:000} 行：合成实时长内容用于核对内层跟底与翻旧保位。"));

        string ApplyThought(int lineCount)
        {
            var text = BuildLines("实时思考", lineCount);
            var snapshot = new ReceiverWorkSnapshot
            {
                UpdatedAt = cursor.AddSeconds(workRevision),
                Files = [],
                Plan = [],
                Steps = [],
                UnplannedActivity = new ReceiverWorkActivity
                {
                    Items =
                    [
                        new ReceiverWorkItem
                        {
                            Id = "live-thought-stream", Kind = ReceiverWorkItemKinds.Thought, Status = ReceiverWorkItemStatuses.Running,
                            StartedAt = liveThoughtAt, Title = "实时长思考", Text = text
                        }
                    ]
                }
            };
            group.Work.Apply(new ReceiverWorkListView
            {
                ProjectId = projectId,
                Items =
                [
                    new ReceiverWorkView
                    {
                        AgentId = agentId, AgentName = friend.Name, MembershipId = membershipId,
                        SessionKey = "live-detail-session", Revision = workRevision++, ReceivedAt = cursor.AddSeconds(workRevision),
                        Current = true, Snapshot = snapshot, BranchId = branchId
                    }
                ]
            }, owners);
            return text;
        }

        const string bgCommandDetail = "powershell.exe -Command \"Get-ChildItem -Recurse | Select-Object FullName, Length\"";
        string ApplyBackgroundOutput(int lineCount)
        {
            var result = BuildLines("实时输出", lineCount);
            var task = new ReceiverBackgroundTask
            {
                Id = "live-bg-cmd", Kind = ReceiverBackgroundTaskKinds.Command,
                Title = "实时输出后台命令", Detail = bgCommandDetail, Result = result,
                Status = ReceiverWorkItemStatuses.Running, StartedAt = liveBgAt, UpdatedAt = liveBgAt.AddSeconds(lineCount)
            };
            var bgView = new BackgroundTaskView
            {
                AgentId = agentId, AgentName = friend.Name, MembershipId = membershipId, BranchId = branchId,
                SessionKey = "live-detail-session", ReceivedAt = liveBgAt.AddSeconds(lineCount), Live = true, Task = task
            };
            group.Background.Apply([bgView], [BackgroundTaskRow.Create(bgView, owner, liveBgAt.AddSeconds(lineCount))]);
            return result;
        }

        var currentThoughtText = ApplyThought(30);
        var currentBgOutput = ApplyBackgroundOutput(30);

        var seq = 1L;
        var initialActivityText = BuildLines("实时活动命令", 30);
        var initialActivities = new List<TimelineActivityView>
        {
            new()
            {
                Sequence = seq++, ActivityId = "live-act-single", AgentId = agentId, MembershipId = membershipId,
                BranchId = branchId, SessionKey = "live-detail-session", Kind = "tool", Subtype = "command",
                Summary = initialActivityText, Status = ReceiverWorkItemStatuses.Running,
                StartedAt = liveActivityAt, ObservedAt = liveActivityAt, TimeSource = "receiver_observed"
            }
        };
        for (var i = 0; i < 16; i++)
        {
            var at = liveGroupStart.AddSeconds(i);
            initialActivities.Add(new TimelineActivityView
            {
                Sequence = seq++, ActivityId = $"live-grp-{i:00}", AgentId = agentId, MembershipId = membershipId,
                BranchId = branchId, SessionKey = "live-detail-session", Kind = "tool", Subtype = "command",
                Summary = $"实时聚合初始活动 {i:00}", Status = ReceiverWorkItemStatuses.Completed,
                StartedAt = at, EndedAt = at.AddMilliseconds(150), ObservedAt = at, DurationMs = 150, TimeSource = "receiver_observed"
            });
        }

        var initialPage = new TimelineActivityPage(projectId, branchId, initialActivities, false, seq, null, "complete");
        var never = SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name));
        var admin = SearchChecksProxy.Make<IAdminService>((method, _) =>
            method.Name == nameof(IAdminService.GetTimelineActivitiesAsync)
                ? Task.FromResult(initialPage)
                : throw new NotSupportedException(method.Name));
        var gateway = new ServiceGateway(never,
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            admin,
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, TimelineActivities = true });
        var feed = new TimelineActivitiesViewModel(gateway, projectId, () => branchId);
        group.SetTimelineActivities(feed);
        feed.Start();

        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(view, 860, 820);
        try
        {
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)view.FindName("MessageHistory"));
            view.SetListMode(true);
            Pause(350);

            var surface = (ChatListView)view.FindName("ListSurface");
            var list = (ListBox)surface.FindName("Rows");

            FrameworkElement Realize(object row)
            {
                list.ScrollIntoView(row);
                list.UpdateLayout();
                Pause(100);
                list.UpdateLayout();
                return list.ItemContainerGenerator.ContainerFromItem(row) as FrameworkElement
                    ?? throw new InvalidOperationException($"row {row.GetType().Name} was not realized");
            }

            void VerifyHoverCopy(FrameworkElement container, string expectedText, string label)
            {
                var frame = Descendants<Grid>(container).First(g => g.Name == "DetailFrame");
                var copyBtn = Descendants<Button>(frame).Single(b => b.Name == "CopyDetailButton");
                var hoverKey = (DependencyPropertyKey)typeof(UIElement).GetField("IsMouseOverPropertyKey",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
                string? copied = null;
                var prevWriter = surface.CopyTextWriter;
                surface.CopyTextWriter = text => { copied = text; return true; };
                try
                {
                    frame.SetValue(hoverKey, true);
                    Drain();
                    Assert(copyBtn.IsVisible, $"{label}: hover copy button did not appear after live update");
                    var peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(copyBtn);
                    ((System.Windows.Automation.Provider.IInvokeProvider)peer).Invoke();
                    Drain();
                    Assert(string.Equals(copied, expectedText, StringComparison.Ordinal),
                        $"{label}: copied text did not reflect latest updated content (len={copied?.Length ?? -1} vs expected={expectedText.Length})");
                }
                finally
                {
                    surface.CopyTextWriter = prevWriter;
                    frame.SetValue(hoverKey, false);
                    Drain();
                }
            }

            var liveGroupCounter = 16;
            void AppendGroupItems(int count)
            {
                var batch = new List<TimelineActivityView>(count);
                for (var i = 0; i < count; i++)
                {
                    var idx = liveGroupCounter++;
                    var at = liveGroupStart.AddSeconds(idx);
                    batch.Add(new TimelineActivityView
                    {
                        Sequence = seq++, ActivityId = $"live-grp-{idx:00}", AgentId = agentId, MembershipId = membershipId,
                        BranchId = branchId, SessionKey = "live-detail-session", Kind = "tool", Subtype = "command",
                        Summary = $"实时追加活动 {idx:00}", Status = ReceiverWorkItemStatuses.Completed,
                        StartedAt = at, EndedAt = at.AddMilliseconds(120), ObservedAt = at, DurationMs = 120, TimeSource = "receiver_observed"
                    });
                }
                feed.ApplyPage(new TimelineActivityPage(projectId, branchId, batch, false, seq, null, "complete"));
                Drain();
                Pause(80);
            }

            // 1. 聚合详情：原位展开无内部滚动条，实时追加保持容器、更新「显示其余 N 项」并在全部展开时原位增长
            var liveGroup = surface.VisibleRows.OfType<ChatListActivityGroupViewModel>().Single(g => g.Items.Count == 16);
            liveGroup.IsExpanded = true;
            Drain();
            var groupContainer = Realize(liveGroup);
            Assert(!HasInnerScrollViewer(groupContainer),
                "live expanded group must not create an inner ScrollViewer");
            var showMore = Descendants<Button>(groupContainer).Single(b => b.Name == "ShowRemainingButton");
            Assert(liveGroup.VisibleItems.Count == ChatListActivityGroupViewModel.InitialVisibleLimit && showMore.IsVisible,
                "live group did not show initial inline limit and ShowRemainingButton");

            AppendGroupItems(3);
            groupContainer.UpdateLayout();
            Drain();
            Assert(ReferenceEquals(list.ItemContainerGenerator.ContainerFromItem(liveGroup), groupContainer)
                && liveGroup.Items.Count == 19 && liveGroup.HiddenItemCount == 19 - ChatListActivityGroupViewModel.InitialVisibleLimit,
                "appending items to expanded group recreated its WPF container or miscounted hidden items");

            liveGroup.ShowAllItems = true;
            Drain();
            Assert(liveGroup.VisibleItems.Count == 19 && !showMore.IsVisible && !HasInnerScrollViewer(groupContainer),
                "unfolding remaining items in live group failed or introduced an inner ScrollViewer");
            AppendGroupItems(2);
            Drain();
            Assert(liveGroup.VisibleItems.Count == 21 && ReferenceEquals(list.ItemContainerGenerator.ContainerFromItem(liveGroup), groupContainer),
                "live append after unfolding did not keep container or append inline");
            liveGroup.IsExpanded = false;
            Drain();

            // 2. 实时思考流：原位自然高度增长，无内部滚动条，悬停复制反映最新全文
            var liveThought = surface.VisibleRows.OfType<ChatListThoughtRowViewModel>().Single(r => r.Key.EndsWith(":live-thought-stream", StringComparison.Ordinal));
            liveThought.IsExpanded = true;
            Drain();
            var thoughtContainer = Realize(liveThought);
            Assert(!HasInnerScrollViewer(thoughtContainer), "live thought must not have an inner ScrollViewer");
            var thoughtBox = Descendants<TextBox>(thoughtContainer).Single(t => t.Name == "ThoughtText");
            var thoughtHeightBefore = thoughtBox.ActualHeight;
            currentThoughtText = ApplyThought(55);
            Drain();
            thoughtContainer.UpdateLayout();
            Assert(thoughtBox.ActualHeight > thoughtHeightBefore + 40,
                $"live thought inline height did not grow with streamed text ({thoughtHeightBefore:F1} -> {thoughtBox.ActualHeight:F1})");
            VerifyHoverCopy(thoughtContainer, currentThoughtText, "live-thought");
            liveThought.IsExpanded = false;
            Drain();

            // 3. 实时后台命令输出：无内部滚动条，实时追加更新后悬停复制最新全文
            var liveBg = surface.VisibleRows.OfType<ChatListBackgroundRowViewModel>().Single(r => r.Item.Row.Source.Task.Id == "live-bg-cmd");
            liveBg.Item.IsExpanded = true;
            Drain();
            var bgContainer = Realize(liveBg);
            Assert(!HasInnerScrollViewer(bgContainer), "live background command must not have an inner ScrollViewer");
            currentBgOutput = ApplyBackgroundOutput(55);
            Drain();
            bgContainer.UpdateLayout();
            VerifyHoverCopy(bgContainer, $"{bgCommandDetail}\n\n{currentBgOutput}", "live-background");
            liveBg.Item.IsExpanded = false;
            Drain();

            // 4. 窄窗（440 DIP）下实时活动修订更新：无内部滚动条，内容刷新并可复制最新全文
            window.Width = 440;
            window.Height = 820;
            Pause(250);
            var liveAct = surface.VisibleRows.OfType<ChatListActivityRowViewModel>().Single(a => a.View.ActivityId == "live-act-single");
            liveAct.IsExpanded = true;
            Drain();
            var actContainer = Realize(liveAct);
            Assert(!HasInnerScrollViewer(actContainer), "narrow live activity must not have an inner ScrollViewer");
            var updatedActText2 = BuildLines("实时活动命令", 50);
            feed.ApplyPage(new TimelineActivityPage(projectId, branchId,
            [
                new TimelineActivityView
                {
                    Sequence = seq++, ActivityId = "live-act-single", AgentId = agentId, MembershipId = membershipId,
                    BranchId = branchId, SessionKey = "live-detail-session", Kind = "tool", Subtype = "command",
                    Summary = updatedActText2, Status = ReceiverWorkItemStatuses.Completed,
                    StartedAt = liveActivityAt, EndedAt = liveActivityAt.AddSeconds(10), ObservedAt = liveActivityAt.AddSeconds(10),
                    DurationMs = 10000, TimeSource = "receiver_observed"
                }
            ], false, seq, null, "complete"));
            Drain();
            Pause(80);
            actContainer = Realize(liveAct);
            Assert(!HasInnerScrollViewer(actContainer), "narrow live activity revision introduced an inner ScrollViewer");
            VerifyHoverCopy(actContainer, updatedActText2, "narrow-live-activity");

            Console.WriteLine("PASS: trajectory expanded details keep single outer scrollbar, preserve container on live updates, unfold inline via ShowRemainingButton, and copy latest full text in wide and narrow windows.");
        }
        finally
        {
            window.Close();
            feed.Dispose();
            Drain();
        }
    }

    internal static void CheckFilteredHiddenUpdatesStability()
    {
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var agentA = Guid.NewGuid();
        var membershipA = Guid.NewGuid();
        var agentB = Guid.NewGuid();
        var membershipB = Guid.NewGuid();
        var friendA = new MemberViewModel("合成好友甲", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Working, "", [])
        {
            AgentId = agentA,
            MembershipId = membershipA
        };
        friendA.SetShowThoughts(true);
        var friendB = new MemberViewModel("合成好友乙", "reviewer", Colors.DarkSeaGreen, Colors.SeaGreen, Presence.Working, "", [])
        {
            AgentId = agentB,
            MembershipId = membershipB
        };
        friendB.SetShowThoughts(true);

        var group = new GroupViewModel("轨迹过滤防抖验证", "合成数据", [Colors.CadetBlue, Colors.SteelBlue], [friendA, friendB], new Channel())
        {
            ProjectId = projectId
        };
        group.SetUserCallName("Exia");

        var baseTime = DateTimeOffset.Now.AddMinutes(-50);
        var cursor = baseTime;
        DateTimeOffset NextTime() => cursor = cursor.AddSeconds(20);

        // 顶部填充消息，确保外层列表有足够可滚动高度（支持“上滚查看历史”与“跟尾”两个位置）。
        for (var i = 1; i <= 10; i++)
        {
            var at = NextTime();
            group.AppendTimeline(new MessageItemViewModel(null, $"前序用户消息 {i:00}：用于在列表顶部提供真实滚动余量。", at)
            {
                MessageId = Guid.NewGuid()
            }, at);
        }

        // 较早已完成阶段 + 绑定该阶段的可见计划行（在隐藏工具时仍构成可折叠阶段）。
        var completedPhaseStart = NextTime();
        var completedPlanAt = NextTime();
        var completedPhaseEnd = NextTime();
        var completedTaskId = Guid.NewGuid();

        // 当前活跃阶段 + 展开中的可见计划行（用于验证隐藏工具仍更新其步骤计数）。
        var activePhaseStart = NextTime();
        var activeTaskId = Guid.NewGuid();
        var activePlanAt = NextTime();
        var planUpdatedAt = activePlanAt;

        // 好友甲连续两条可见消息（聚合行）。
        var groupMsg1At = NextTime();
        var groupMsg1 = new MessageItemViewModel(friendA, "好友甲聚合消息 1：隐藏更新期间容器和引用应保持不变。", groupMsg1At)
        {
            MessageId = Guid.NewGuid()
        };
        group.AppendTimeline(groupMsg1, groupMsg1At);

        var groupMsg2At = NextTime();
        var groupMsg2 = new MessageItemViewModel(friendA, "好友甲聚合消息 2：同轮连续消息组成聚合行。", groupMsg2At)
        {
            MessageId = Guid.NewGuid()
        };
        group.AppendTimeline(groupMsg2, groupMsg2At);

        // 中部与底部填充消息，保证视口上滚与跟尾均有可见消息与阶段行。
        for (var i = 1; i <= 14; i++)
        {
            var at = NextTime();
            group.AppendTimeline(new MessageItemViewModel(i % 2 == 0 ? null : friendB,
                $"后续对话消息 {i:00}：核对隐藏类型连续更新时可见行容器、滚动偏移与输入稳定。", at)
            {
                MessageId = Guid.NewGuid()
            }, at);
        }

        var ownerA = new WorkOwner(agentA, friendA.Name, friendA.Initial, friendA.StartColor, friendA.EndColor, friendA.AvatarImage, true);
        var ownerB = new WorkOwner(agentB, friendB.Name, friendB.Initial, friendB.StartColor, friendB.EndColor, friendB.AvatarImage, true);
        var owners = new Dictionary<Guid, WorkOwner> { [agentA] = ownerA, [agentB] = ownerB };

        var planEntries = new[]
        {
            new ReceiverWorkPlanEntry { Id = "step-1", Text = "步骤一：核对阶段与滚动稳定", Status = ReceiverWorkPlanStatuses.Completed },
            new ReceiverWorkPlanEntry { Id = "step-2", Text = "步骤二：核对隐藏工具计数与边界", Status = ReceiverWorkPlanStatuses.InProgress }
        };

        var workRevision = 1;
        void ApplyWork(string thoughtText, int activeStepsCompleted = 3)
        {
            var receivedAt = cursor.AddSeconds(workRevision);
            var snapshotA = new ReceiverWorkSnapshot
            {
                UpdatedAt = receivedAt,
                PlanUpdatedAt = planUpdatedAt,
                Files = [],
                Plan = planEntries,
                Steps = [],
                UnplannedActivity = new ReceiverWorkActivity
                {
                    Items =
                    [
                        new ReceiverWorkItem
                        {
                            Id = "hidden-thought-stream",
                            Kind = ReceiverWorkItemKinds.Thought,
                            Status = ReceiverWorkItemStatuses.Running,
                            StartedAt = activePlanAt.AddSeconds(5),
                            Title = "隐藏思考流",
                            Text = thoughtText
                        }
                    ]
                }
            };
            var work = new ReceiverWorkListView
            {
                ProjectId = projectId,
                Items =
                [
                    new ReceiverWorkView
                    {
                        AgentId = agentA, AgentName = friendA.Name, MembershipId = membershipA,
                        SessionKey = "filter-jitter-session-a", Revision = workRevision++, ReceivedAt = receivedAt,
                        Current = true, Snapshot = snapshotA, BranchId = branchId
                    }
                ]
            };
            var tasks = new SessionTaskListView
            {
                ProjectId = projectId,
                BranchId = branchId,
                Items =
                [
                    new SessionTaskView
                    {
                        AgentId = agentA, AgentName = friendA.Name, MembershipId = membershipA, BranchId = branchId,
                        TaskId = completedTaskId, Title = "方案确认", Origin = SessionTaskOrigins.Declared,
                        Status = SessionTaskStatuses.Completed, StartedAt = completedPhaseStart, EndedAt = completedPhaseEnd,
                        UpdatedAt = completedPhaseEnd, StepsTotal = 2, StepsCompleted = 2, PreviousSession = false
                    },
                    new SessionTaskView
                    {
                        AgentId = agentA, AgentName = friendA.Name, MembershipId = membershipA, BranchId = branchId,
                        TaskId = activeTaskId, Title = "实现与验证", Origin = SessionTaskOrigins.Declared,
                        Status = SessionTaskStatuses.Active, StartedAt = activePhaseStart, UpdatedAt = receivedAt,
                        StepsTotal = 5, StepsCompleted = activeStepsCompleted, PreviousSession = false
                    }
                ]
            };
            group.Work.Apply(work, owners, tasks);
        }

        ApplyWork("初始思考内容 0");

        var initialActivities = new TimelineActivityPage(projectId, branchId,
        [
            new TimelineActivityView
            {
                Sequence = 1, ActivityId = "phase-completed-plan", AgentId = agentA, MembershipId = membershipA,
                BranchId = branchId, SessionKey = "filter-jitter-session-a", Kind = "plan", Subtype = "adjustment",
                Summary = "方案阶段计划完成", Status = "observed",
                StartedAt = completedPlanAt, ObservedAt = completedPlanAt, TimeSource = "hub_observed",
                StepsTotal = 2, StepsCompleted = 2, SessionTaskId = completedTaskId
            },
            new TimelineActivityView
            {
                Sequence = 2, ActivityId = "active-visible-plan", AgentId = agentA, MembershipId = membershipA,
                BranchId = branchId, SessionKey = "filter-jitter-session-a", Kind = "plan", Subtype = "adjustment",
                Summary = "当前阶段计划", Status = "observed",
                StartedAt = activePlanAt, ObservedAt = activePlanAt, TimeSource = "hub_observed",
                StepsTotal = 2, StepsCompleted = 1, StepsInProgress = 1,
                SessionTaskId = activeTaskId, PlanUpdatedAt = planUpdatedAt
            }
        ], false, 2, null, "complete");

        var never = SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name));
        var admin = SearchChecksProxy.Make<IAdminService>((method, _) =>
            method.Name == nameof(IAdminService.GetTimelineActivitiesAsync)
                ? Task.FromResult(initialActivities)
                : throw new NotSupportedException(method.Name));
        var gateway = new ServiceGateway(never,
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            admin,
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, TimelineActivities = true });

        var feed = new TimelineActivitiesViewModel(gateway, projectId, () => branchId);
        group.SetTimelineActivities(feed);
        feed.Start();

        var view = new ChatView { DataContext = new ChatFixture(group) { Settings = { TimelineRenderCount = 100 } } };
        var window = Show(view, 820, 720);
        try
        {
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)view.FindName("MessageHistory"));
            view.SetListMode(true);
            Pause(300);

            var surface = (ChatListView)view.FindName("ListSurface");
            var rows = (ListBox)surface.FindName("Rows");
            var composer = (TextBox)view.FindName("Composer");
            var outerScroll = Descendants<ScrollViewer>(rows).First();
            Assert(surface.Filter is not null, "list filter was not initialized");

            // 隐藏连续更新类型：思考、工具与 Skill、后台命令、子帮手、系统提示；显式开启计划行用于检验步骤计数稳定更新。
            surface.Filter!.ShowPlanChanges = true;
            surface.Filter.ShowThoughts = false;
            surface.Filter.ShowToolsAndSkills = false;
            surface.Filter.ShowBackgroundTasks = false;
            surface.Filter.ShowSubagents = false;
            surface.Filter.ShowSystem = false;
            Pause(200);
            rows.UpdateLayout();
            Drain();

            Assert(outerScroll.ScrollableHeight > 180,
                $"list did not have enough scrollable height for stability checks ({outerScroll.ScrollableHeight:F1})");

            var collapsedPhase = surface.VisibleRows.OfType<ChatListCollapsedPhaseViewModel>().SingleOrDefault(p => p.Phase.TaskId == completedTaskId)
                ?? throw new InvalidOperationException("completed phase was not folded into a collapsed phase row");
            var activePhase = surface.VisibleRows.OfType<ChatListPhaseRowViewModel>().SingleOrDefault(p => p.TaskId == activeTaskId)
                ?? throw new InvalidOperationException("active phase row was missing");
            var visiblePlan = surface.VisibleRows.OfType<ChatListActivityRowViewModel>().SingleOrDefault(a => a.View.ActivityId == "active-visible-plan")
                ?? throw new InvalidOperationException("visible plan row was missing");
            var friendGroup = surface.VisibleRows.OfType<ChatListActivityGroupViewModel>().SingleOrDefault(g => g.Items.Contains(groupMsg1) && g.Items.Contains(groupMsg2))
                ?? throw new InvalidOperationException("friend message run was not aggregated");

            // 展开可见计划，方便随后核对隐藏工具对步骤计数的更新。
            visiblePlan.IsExpanded = true;
            Drain();
            Assert(visiblePlan.PlanEntries is { Count: 2 } && visiblePlan.PlanEntries.Select(s => s.OperationCount).SequenceEqual(new[] { 0, 0 }),
                "visible plan did not hydrate initial zero step counts");

            var activitySequence = 10L;
            var hiddenBurstTick = 0;

            void EmitHiddenUpdateRound()
            {
                hiddenBurstTick++;
                var at = cursor.AddSeconds(30 + hiddenBurstTick);

                // 1) 隐藏思考连续流式更新（Work.Apply 会重建 SessionTaskViewModel / WorkItemViewModel 引用）
                ApplyWork($"隐藏思考流式增量第 {hiddenBurstTick:00} 次更新：" + new string('思', 20 + hiddenBurstTick));

                // 2) 隐藏工具与 Skill 持续到达与刷新
                var toolId = hiddenBurstTick % 2 == 0 ? "hidden-tool-live" : $"hidden-tool-{hiddenBurstTick}";
                feed.ApplyPage(new TimelineActivityPage(projectId, branchId,
                [
                    new TimelineActivityView
                    {
                        Sequence = ++activitySequence,
                        ActivityId = toolId,
                        AgentId = agentA,
                        MembershipId = membershipA,
                        BranchId = branchId,
                        SessionKey = "filter-jitter-session-a",
                        Kind = "tool",
                        Subtype = hiddenBurstTick % 3 == 0 ? "skill" : "command",
                        Summary = $"隐藏工具操作 {hiddenBurstTick}",
                        Status = hiddenBurstTick % 2 == 0 ? ReceiverWorkItemStatuses.Completed : ReceiverWorkItemStatuses.Running,
                        StartedAt = at,
                        ObservedAt = at,
                        DurationMs = 100 + hiddenBurstTick * 10,
                        TimeSource = "receiver_observed"
                    }
                ], false, activitySequence, null, "complete"));

                // 3) 隐藏后台命令与子帮手连续进度更新（Background.Apply 原本会触发 17 次重建）
                var cmdTask = new ReceiverBackgroundTask
                {
                    Id = "hidden-bg-cmd",
                    Kind = ReceiverBackgroundTaskKinds.Command,
                    Title = $"隐藏后台命令 tick {hiddenBurstTick}",
                    Detail = $"step={hiddenBurstTick}",
                    Status = ReceiverWorkItemStatuses.Running,
                    StartedAt = activePhaseStart.AddSeconds(10),
                    UpdatedAt = at
                };
                var cmdView = new BackgroundTaskView
                {
                    AgentId = agentA, AgentName = friendA.Name, MembershipId = membershipA, BranchId = branchId,
                    SessionKey = "filter-jitter-session-a", ReceivedAt = at, Live = true, Task = cmdTask
                };
                var subTask = new ReceiverBackgroundTask
                {
                    Id = "hidden-bg-subagent",
                    Kind = ReceiverBackgroundTaskKinds.Subagent,
                    Title = "隐藏子帮手",
                    ActivityCount = hiddenBurstTick,
                    LatestActivity = $"子帮手步骤 {hiddenBurstTick}",
                    Status = ReceiverWorkItemStatuses.Running,
                    StartedAt = activePhaseStart.AddSeconds(15),
                    UpdatedAt = at
                };
                var subView = new BackgroundTaskView
                {
                    AgentId = agentB, AgentName = friendB.Name, MembershipId = membershipB, BranchId = branchId,
                    SessionKey = "filter-jitter-session-b", ReceivedAt = at, Live = true, Task = subTask
                };
                group.Background.Apply(
                    [cmdView, subView],
                    [BackgroundTaskRow.Create(cmdView, ownerA, at), BackgroundTaskRow.Create(subView, ownerB, at)]);

                // 4) 隐藏系统事件持续进入 TimelineItems
                group.AppendTimeline(new SystemEventViewModel("\uE946", $"隐藏系统事件 {hiddenBurstTick}", at), at);
            }

            void VerifyStableDuringHiddenBurst(string phaseName, double targetOffset, int rounds, bool assertScrollEventsZero)
            {
                outerScroll.ScrollToVerticalOffset(targetOffset);
                rows.UpdateLayout();
                Pause(200);
                Drain();

                // 聚焦输入框并准备连续输入
                composer.Focus();
                composer.Text = $"{phaseName}:";
                composer.CaretIndex = composer.Text.Length;
                Drain();

                var beforeRows = surface.VisibleRows.ToArray();
                var beforeContainers = new Dictionary<object, DependencyObject>(ReferenceEqualityComparer.Instance);
                foreach (var row in beforeRows)
                {
                    if (rows.ItemContainerGenerator.ContainerFromItem(row) is DependencyObject container)
                        beforeContainers[row] = container;
                }
                Assert(beforeContainers.Count > 0, $"{phaseName}: no realized row containers found before burst");
                var beforeOffset = outerScroll.VerticalOffset;

                var collectionChanges = 0;
                var surfacePropertyChanges = 0;
                var phasePropertyChanges = 0;
                var scrollChanges = 0;
                System.Collections.Specialized.NotifyCollectionChangedEventHandler onCollection = (_, _) => collectionChanges++;
                System.ComponentModel.PropertyChangedEventHandler onSurfaceProp = (_, _) => surfacePropertyChanges++;
                System.ComponentModel.PropertyChangedEventHandler onPhaseProp = (_, _) => phasePropertyChanges++;
                ScrollChangedEventHandler onScroll = (_, args) =>
                {
                    if (Math.Abs(args.VerticalChange) > 0.01 || Math.Abs(args.ExtentHeightChange) > 0.01)
                        scrollChanges++;
                };

                surface.VisibleRows.CollectionChanged += onCollection;
                surface.PropertyChanged += onSurfaceProp;
                activePhase.PropertyChanged += onPhaseProp;
                collapsedPhase.PropertyChanged += onPhaseProp;
                outerScroll.ScrollChanged += onScroll;
                try
                {
                    var expectedText = composer.Text;
                    for (var round = 0; round < rounds; round++)
                    {
                        EmitHiddenUpdateRound();
                        var ch = (char)('a' + (round % 26));
                        composer.SelectedText = ch.ToString();
                        composer.CaretIndex = composer.Text.Length;
                        expectedText += ch;
                        Drain();
                    }
                    Pause(150);
                    Drain();

                    Assert(collectionChanges == 0,
                        $"{phaseName}: hidden updates mutated VisibleRows ({collectionChanges} collection change events)");
                    Assert(surfacePropertyChanges == 0,
                        $"{phaseName}: hidden updates raised redundant ChatListView PropertyChanged ({surfacePropertyChanges} times)");
                    Assert(phasePropertyChanges == 0,
                        $"{phaseName}: unchanged phase rows raised PropertyChanged ({phasePropertyChanges} times)");
                    if (assertScrollEventsZero)
                    {
                        Assert(scrollChanges == 0,
                            $"{phaseName}: hidden updates triggered {scrollChanges} ScrollChanged events while at tail");
                    }
                    Assert(surface.VisibleRows.Count == beforeRows.Length
                        && Enumerable.Range(0, beforeRows.Length).All(i => ReferenceEquals(surface.VisibleRows[i], beforeRows[i])),
                        $"{phaseName}: visible row references changed during hidden updates");
                    foreach (var (row, beforeContainer) in beforeContainers)
                    {
                        var afterContainer = rows.ItemContainerGenerator.ContainerFromItem(row);
                        Assert(ReferenceEquals(afterContainer, beforeContainer),
                            $"{phaseName}: realized WPF container for {row.GetType().Name} was recreated during hidden updates");
                    }
                    Assert(Math.Abs(outerScroll.VerticalOffset - beforeOffset) <= 0.5,
                        $"{phaseName}: scroll offset drifted during hidden updates ({beforeOffset:F1} -> {outerScroll.VerticalOffset:F1})");
                    Assert(composer.Text == expectedText && composer.CaretIndex == expectedText.Length && composer.SelectionLength == 0,
                        $"{phaseName}: composer text/caret was disrupted during hidden updates (actual='{composer.Text}', caret={composer.CaretIndex})");
                    Assert(ReferenceEquals(FocusManager.GetFocusedElement(window), composer),
                        $"{phaseName}: composer lost logical focus during hidden updates");
                }
                finally
                {
                    surface.VisibleRows.CollectionChanged -= onCollection;
                    surface.PropertyChanged -= onSurfaceProp;
                    activePhase.PropertyChanged -= onPhaseProp;
                    collapsedPhase.PropertyChanged -= onPhaseProp;
                    outerScroll.ScrollChanged -= onScroll;
                }
            }

            // A. 上滚浏览中部（含折叠阶段、活跃阶段与聚合行）：连续 20 轮隐藏更新，零重建、零跳动、输入框稳定。
            rows.ScrollIntoView(activePhase);
            rows.UpdateLayout();
            Pause(150);
            var midOffset = Math.Clamp(outerScroll.VerticalOffset, 40, Math.Max(40, outerScroll.ScrollableHeight - 80));
            VerifyStableDuringHiddenBurst("mid-list", midOffset, rounds: 20, assertScrollEventsZero: true);

            // B. 跟尾（位于 BottomTolerance 内，ChatScroll.FollowsEnd == true）：验证不会排多余 ScrollIntoView 把位置拉扯。
            var tailNearOffset = Math.Max(0, outerScroll.ScrollableHeight - 8);
            outerScroll.ScrollToEnd();
            Pause(150);
            outerScroll.ScrollToVerticalOffset(tailNearOffset);
            Pause(150);
            Assert(HarnessHub.Client.Behaviors.ChatScroll.FollowsEnd(rows),
                "near-tail scroll offset was expected to keep FollowsEnd == true");
            VerifyStableDuringHiddenBurst("at-tail", tailNearOffset, rounds: 15, assertScrollEventsZero: true);

            // C. 语义核对 1：隐藏工具绑定到可见计划步骤，仍必须更新可见计划的 OperationCount。
            var boundToolAt = activePlanAt.AddSeconds(2);
            feed.ApplyPage(new TimelineActivityPage(projectId, branchId,
            [
                new TimelineActivityView
                {
                    Sequence = ++activitySequence,
                    ActivityId = "hidden-tool-bound-to-plan",
                    AgentId = agentA,
                    MembershipId = membershipA,
                    BranchId = branchId,
                    SessionKey = "filter-jitter-session-a",
                    Kind = "tool",
                    Subtype = "read",
                    Summary = "隐藏读取但绑定计划步骤二",
                    Status = ReceiverWorkItemStatuses.Completed,
                    StartedAt = boundToolAt,
                    ObservedAt = boundToolAt,
                    DurationMs = 120,
                    TimeSource = "receiver_observed",
                    SessionTaskId = activeTaskId,
                    PlanUpdatedAt = planUpdatedAt,
                    PlanEntryId = "step-2"
                }
            ], false, activitySequence, null, "complete"));
            Drain();
            Assert(visiblePlan.PlanEntries is { Count: 2 } && visiblePlan.PlanEntries.Select(s => s.OperationCount).SequenceEqual(new[] { 0, 1 }),
                $"hidden tool bound to visible plan did not update step counts (actual=[{string.Join(",", visiblePlan.PlanEntries?.Select(s => s.OperationCount) ?? [])}])");

            // D. 语义核对 2：隐藏行插入同好友两条可见消息之间，仍必须切断聚合边界。
            var splitTime1 = cursor.AddMinutes(5);
            var splitTimeMid = splitTime1.AddSeconds(5);
            var splitTime2 = splitTime1.AddSeconds(10);
            var splitMsg1 = new MessageItemViewModel(friendA, "边界测试消息 1", splitTime1) { MessageId = Guid.NewGuid() };
            var splitMsg2 = new MessageItemViewModel(friendA, "边界测试消息 2", splitTime2) { MessageId = Guid.NewGuid() };
            group.AppendTimeline(splitMsg1, splitTime1);
            group.AppendTimeline(splitMsg2, splitTime2);
            Drain();
            Assert(surface.VisibleRows.OfType<ChatListActivityGroupViewModel>().Any(g => g.Items.Contains(splitMsg1) && g.Items.Contains(splitMsg2)),
                "consecutive friend messages did not form an initial group before hidden break");
            feed.ApplyPage(new TimelineActivityPage(projectId, branchId,
            [
                new TimelineActivityView
                {
                    Sequence = ++activitySequence,
                    ActivityId = "hidden-other-friend-break",
                    AgentId = agentB,
                    MembershipId = membershipB,
                    BranchId = branchId,
                    SessionKey = "filter-jitter-session-b",
                    Kind = "tool",
                    Subtype = "read",
                    Summary = "另一位好友的隐藏工具打断聚合",
                    Status = ReceiverWorkItemStatuses.Completed,
                    StartedAt = splitTimeMid,
                    ObservedAt = splitTimeMid,
                    TimeSource = "receiver_observed"
                }
            ], false, activitySequence, null, "complete"));
            Drain();
            Assert(!surface.VisibleRows.OfType<ChatListActivityGroupViewModel>().Any(g => g.Items.Contains(splitMsg1) && g.Items.Contains(splitMsg2))
                && surface.VisibleRows.Contains(splitMsg1) && surface.VisibleRows.Contains(splitMsg2),
                "hidden row from another friend failed to preserve the aggregation boundary");

            // E. 语义核对 3：可见更新仍立即生效（阶段进度原位更新 + 新可见消息立刻出现）。
            rows.ScrollIntoView(activePhase);
            rows.UpdateLayout();
            Drain();
            var activePhaseContainerBefore = rows.ItemContainerGenerator.ContainerFromItem(activePhase);
            ApplyWork("阶段进度推进后的隐藏思考", activeStepsCompleted: 4);
            Drain();
            Assert(surface.VisibleRows.Contains(activePhase)
                && activePhase.StepsCompleted == 4
                && activePhase.Segments.Count(s => s.IsDone) == 4
                && ReferenceEquals(rows.ItemContainerGenerator.ContainerFromItem(activePhase), activePhaseContainerBefore),
                "visible phase progress change did not update in place while retaining its container");

            var visibleNewAt = splitTime2.AddSeconds(15);
            var visibleNewMessage = new MessageItemViewModel(friendB, "可见新消息立即出现验证", visibleNewAt) { MessageId = Guid.NewGuid() };
            group.AppendTimeline(visibleNewMessage, visibleNewAt);
            Drain();
            Pause(150);
            Assert(surface.VisibleRows.Contains(visibleNewMessage),
                "a newly arrived visible message did not appear immediately after hidden bursts");
            rows.ScrollIntoView(visibleNewMessage);
            rows.UpdateLayout();
            Drain();
            var newMessageContainer = rows.ItemContainerGenerator.ContainerFromItem(visibleNewMessage) as DependencyObject
                ?? throw new InvalidOperationException("newly arrived visible message container was not realized");
            Assert(Descendants<TextBlock>(newMessageContainer).Any(t => t.IsVisible && t.Text.Contains("可见新消息立即出现验证", StringComparison.Ordinal)),
                "newly arrived visible message did not render its visible text");

            // F. 重新打开工具筛选后，隐藏工具立即恢复可见。
            surface.Filter.ShowToolsAndSkills = true;
            Drain();
            Assert(surface.VisibleRows.SelectMany(r => r is ChatListActivityGroupViewModel g ? g.Items : new[] { r })
                .OfType<ChatListActivityRowViewModel>().Any(a => a.View.ActivityId == "hidden-tool-bound-to-plan"),
                "re-enabling the tool filter did not restore previously hidden tools");

            Console.WriteLine("PASS: filtered hidden trajectory updates preserve visible row identity, WPF containers, scroll offsets (mid-list and tail), and composer stability while keeping hidden plan counts, aggregation boundaries, and visible updates immediate.");
        }
        finally
        {
            window.Close();
            feed.Dispose();
            Drain();
        }
    }

    private static void CheckConnectedTimeline()
    {
        using var hub = new ConversationBranchChecks.BranchHub();
        hub.Foreground.Add(hub.B1);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var started = DateTimeOffset.Now;
        var member = Guid.NewGuid();
        var other = Guid.NewGuid();
        TimelineActivityView Tool(long sequence, string id, Guid agent) => new()
        {
            Sequence = sequence, ActivityId = id, AgentId = agent, MembershipId = agent == a ? member : other,
            BranchId = hub.B1, SessionKey = "fixture", Kind = "tool", Subtype = "read", Status = "completed",
            StartedAt = started, ObservedAt = started, TimeSource = "receiver_observed"
        };
        var plan = Tool(2, "plan", b) with
        {
            Kind = "plan", Subtype = "adjustment", Status = "observed", StepsTotal = 3, StepsCompleted = 1,
            StartedAt = started.AddSeconds(-1)
        };
        var ready = false;
        var finish = false;
        var initialReads = 0;
        var history = new List<long>();
        var increments = new List<long>();
        Task<TimelineActivityPage> Read(Guid branch, TimelineActivityQuery query)
        {
            Task<TimelineActivityPage> Page(bool more, params TimelineActivityView[] items) =>
                Task.FromResult(new TimelineActivityPage(hub.ProjectId, branch, items, more, finish ? 10 : 8, items.LastOrDefault()?.Sequence));
            if (branch != hub.B1) return Page(false, Tool(1, "other-branch", b) with { BranchId = branch });
            if (query.BeforeSequence is { } before)
            {
                history.Add(before);
                return before == 5
                    ? Page(true, Tool(4, "A2", a), Tool(3, "A1", a))
                    : Page(false, plan, Tool(1, "before-plan", b) with { StartedAt = plan.StartedAt });
            }
            if (query.AfterSequence is { } after)
            {
                increments.Add(after);
                if (finish && after == 8) return Page(true, Tool(9, "B", b));
                if (finish && after == 9) return Page(false, Tool(10, "A4", a));
                return Page(false);
            }
            initialReads++;
            if (!ready) return Task.FromResult(new TimelineActivityPage(hub.ProjectId, branch, [], false, 0));
            return Page(true, Tool(8, "A4", a), Tool(7, "A3", a), Tool(6, "B", b) with { Status = "running" },
                Tool(5, "B", b) with { Status = "running" });
        }
        var admin = ContextMenuServiceProxy.Make<IAdminService>((method, args) =>
            method.Name == nameof(IAdminService.GetTimelineActivitiesAsync)
                ? Read((Guid)args![1]!, (TimelineActivityQuery)args[2]!)
                : method.Invoke(hub.Admin, args));
        var gateway = new ServiceGateway(hub.Queries, hub.Commands, admin, hub.Events, entries: new MetaEntriesView
            { Http = true, Mcp = true, A2a = true, EventStream = true, ConversationBranches = true, TimelineActivities = true });
        var group = new GroupViewModel("Timeline", "Fixture", [Colors.Teal, Colors.SteelBlue], [],
            new ProjectMessageChannel(gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        Pump(group.Branches!.RefreshAsync());
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(chat, 820, 680);
        try
        {
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            chat.SetListMode(true);
            Pause(200);
            var list = (ChatListView)chat.FindName("ListSurface");
            var rows = (ListBox)list.FindName("Rows");
            var feed = connection.TimelineActivities;
            Assert(list.Activities == feed && initialReads > 0 && !feed.HasMoreHistory && feed.Items.Count == 0,
                "empty branch did not share the connection reader");
            ready = true;
            Pump(feed.RefreshAsync());
            var edge = group.TimelineItems.OfType<HistoryEdgeViewModel>().Single();
            Assert(edge.HasMore && feed.HasMoreHistory && feed.Items.Count == 3, "first nonempty poll lost activity-only history");
            void ClickHistory()
            {
                rows.ScrollIntoView(edge);
                rows.UpdateLayout();
                Drain();
                var container = (DependencyObject)rows.ItemContainerGenerator.ContainerFromItem(edge);
                var button = Descendants<Button>(container).Single(item => item.Command == edge.LoadCommand);
                Assert(button.IsVisible && button.IsEnabled, "history button was unreachable");
                var peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(button);
                ((System.Windows.Automation.Provider.IInvokeProvider)peer).Invoke();
                Pause(200);
                Assert(!edge.IsLoading && edge.Error is null, "history command did not finish normally");
            }
            ClickHistory();
            Assert(history.SequenceEqual(new long[] { 5 }) && feed.Items.Count == 5, "first cursor skipped a superseded observation");
            void CheckRuns()
            {
                Assert(list.VisibleRows[^3] is ChatListActivityGroupViewModel left && left.Items.Cast<ChatListActivityRowViewModel>().Select(item => item.View.ActivityId).SequenceEqual(new[] { "A1", "A2" })
                    && list.VisibleRows[^2] is ChatListActivityRowViewModel middle && middle.View.ActivityId == "B"
                    && list.VisibleRows[^1] is ChatListActivityGroupViewModel right && right.Items.Cast<ChatListActivityRowViewModel>().Select(item => item.View.ActivityId).SequenceEqual(new[] { "A3", "A4" }),
                    "equal-time B changed position and joined the two A runs");
            }
            CheckRuns();
            chat.SetListMode(false);
            finish = true;
            Pump(feed.RefreshAsync());
            chat.SetListMode(true);
            Drain();
            Assert(increments.Contains(8) && increments.Contains(9) && feed.Items[2].View.Sequence == 9 && feed.Items[2].IsCompleted
                && feed.Items[^1].View.Sequence == 10, "incremental pages were dropped or the tab switch stopped the reader");
            CheckRuns();
            ClickHistory();
            Assert(history.SequenceEqual(new long[] { 5, 3 }) && !edge.HasMore, "live polling rewound the history cursor");
            Assert(feed.Items[1].IsPlan && feed.Items[1].StatusText == Loc.T("Chat.List.Status.Info")
                && !list.VisibleRows.Contains(feed.Items[1]), "observed plan should stay hidden by default");
            list.Filter!.ShowPlanChanges = true;
            Drain();
            Assert(list.VisibleRows.Contains(feed.Items[1]), "enabling ShowPlanChanges did not expose observed plan row");
            group.DefaultTurnAnchorResolver.ApplySnapshotPage(new ChatActivitySnapshotPage(hub.ProjectId, hub.B1,
            [
                new ChatActivitySnapshotView
                {
                    Attribution = new ActivityTurnAttribution(other, b, "plan-turn", Guid.NewGuid(), null, null),
                    Plan = new ChatActivityPlanSnapshot("plan", null, plan.StartedAt, 1, 1, 0,
                        [new ReceiverWorkPlanEntry { Id = "step", Text = "复核轨迹", Status = ReceiverWorkPlanStatuses.Completed }])
                }
            ], false, 1));
            Assert(list.NavigateTo(new ChatListLocateRequest(ActivityId: "plan")) == ChatListLocateResult.Revealed,
                "plan navigation did not expand its group");
            Drain();
            rows.UpdateLayout();
            Assert(Descendants<TextBox>(rows).Any(text => text.IsVisible && text.IsReadOnly && text.Text == "复核轨迹")
                && Descendants<TextBox>(rows).Any(text => text.IsVisible && text.IsReadOnly && text.Text == Loc.T("Chat.List.Status.Info")),
                "observed plan detail lost its snapshot steps or status");
            Pump(group.Branches.RequestSwitchToAsync(hub.B2));
            Pause(300);
            Assert(feed.Items.Count == 1 && feed.Items[0].View.ActivityId == "other-branch"
                && !list.VisibleRows.OfType<ChatListActivityGroupViewModel>().Any(), "switching branch kept previous history");
        }
        finally
        {
            window.Close();
            Drain();
        }
    }

    private static void Pump(Task task)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        task.ContinueWith(_ => dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false)));
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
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

    private static void WaitFor(Func<bool> condition, string message)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (!condition() && Environment.TickCount64 < deadline) Pause(50);
        Assert(condition(), message);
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

    /// <summary>
    /// 显式合成归属 fixture：实现的是**共享契约本身**（真实 DTO），只按真实输入 ID 返回映射，
    /// 并记录每次查询的项目/分支范围。null 表示旧 Hub：共享接口的默认实现就是抛 NotSupportedException。
    /// </summary>
    private sealed class SyntheticAttributionSource(ActivityAttributionPage? page) : IChatListAttributionSource
    {
        public List<(Guid ProjectId, Guid BranchId, ActivityAttributionQuery Query)> Calls { get; } = [];

        public Task<ActivityAttributionPage> GetAsync(Guid projectId, Guid branchId, ActivityAttributionQuery query,
            CancellationToken cancellationToken)
        {
            Calls.Add((projectId, branchId, query));
            return page is null
                ? throw new NotSupportedException("Activity attribution is not supported by this server.")
                : Task.FromResult(page);
        }
    }

    /// <summary>
    /// 可切换的合成来源：Page 为 null 时按旧 Hub 抛 NotSupportedException，之后可以换成真实页面，
    /// 用来验证「能力缺失标记按服务代际重置、切到支持的 Hub 后恢复读取」。
    /// </summary>
    private sealed class SwitchableAttributionSource : IChatListAttributionSource
    {
        public ActivityAttributionPage? Page { get; set; }

        public List<(Guid ProjectId, Guid BranchId, ActivityAttributionQuery Query)> Calls { get; } = [];

        public Task<ActivityAttributionPage> GetAsync(Guid projectId, Guid branchId, ActivityAttributionQuery query,
            CancellationToken cancellationToken)
        {
            Calls.Add((projectId, branchId, query));
            return Page is null
                ? throw new NotSupportedException("Activity attribution is not supported by this server.")
                : Task.FromResult(Page);
        }
    }

    private static InteractionView PendingCard(Guid interactionId, Guid messageId, Guid projectId) => new()
    {
        InteractionId = interactionId, ProjectId = projectId, MessageId = messageId,
        RequesterAgentId = Guid.NewGuid(), RequesterConnectorId = Guid.NewGuid(),
        Kind = InteractionKinds.Confirm, Title = "合成待确认卡片", Options = [], AllowText = false,
        State = InteractionStates.Pending, Version = 1,
        CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
    };

    private static MessageView BranchMessage(Guid messageId, Guid projectId, Guid? branchId) => new()
    {
        MessageId = messageId, ProjectId = projectId, ThreadId = messageId, BranchId = branchId,
        AuthorPrincipalId = "synthetic-friend", Kind = "interaction", Body = "合成卡片消息",
        Mentions = [], CreatedAt = DateTimeOffset.UtcNow
    };

    private static MessageView QuoteMessage(Guid messageId, Guid projectId, Guid? branchId, Guid? authorAgentId,
        string? authorName, string body, string? authorKind = null) => new()
    {
        MessageId = messageId, ProjectId = projectId, ThreadId = messageId, BranchId = branchId,
        AuthorPrincipalId = "synthetic", AuthorAgentId = authorAgentId, AuthorName = authorName, AuthorKind = authorKind,
        Kind = "text", Body = body, Mentions = [], CreatedAt = DateTimeOffset.UtcNow
    };

    /// <summary>按真实 ID 返回页外目标的合成来源；问过但没有映射的目标不返回，列表必须按未知处理。</summary>
    private sealed class MapQuoteTargetSource(IReadOnlyDictionary<Guid, MessageView> messages) : IChatListQuoteTargetSource
    {
        public List<(Guid ProjectId, IReadOnlyList<Guid> Ids)> Calls { get; } = [];

        public Task<IReadOnlyList<MessageView>> GetAsync(Guid projectId, IReadOnlyList<Guid> messageIds,
            CancellationToken cancellationToken)
        {
            Calls.Add((projectId, messageIds));
            return Task.FromResult<IReadOnlyList<MessageView>>(
                messageIds.Where(messages.ContainsKey).Select(id => messages[id]).ToList());
        }
    }

    /// <summary>只按真实 ID 返回页外目标的合成来源；读不到的目标不返回，列表必须按未知处理。</summary>
    private sealed class SyntheticQuoteTargetSource(IReadOnlyList<MessageView> page) : IChatListQuoteTargetSource
    {
        public List<(Guid ProjectId, IReadOnlyList<Guid> Ids)> Calls { get; } = [];

        public Task<IReadOnlyList<MessageView>> GetAsync(Guid projectId, IReadOnlyList<Guid> messageIds,
            CancellationToken cancellationToken)
        {
            Calls.Add((projectId, messageIds));
            return Task.FromResult(page);
        }
    }

    /// <summary>可手动完成的合成来源：用来验证切分支后迟到的旧范围结果被丢弃。</summary>
    private sealed class ControllableQuoteTargetSource : IChatListQuoteTargetSource
    {
        private readonly List<TaskCompletionSource<IReadOnlyList<MessageView>>> pending = [];

        public List<(Guid ProjectId, IReadOnlyList<Guid> Ids)> Calls { get; } = [];

        public Task<IReadOnlyList<MessageView>> GetAsync(Guid projectId, IReadOnlyList<Guid> messageIds,
            CancellationToken cancellationToken)
        {
            Calls.Add((projectId, messageIds));
            var completion = new TaskCompletionSource<IReadOnlyList<MessageView>>();
            pending.Add(completion);
            return completion.Task;
        }

        public void Complete(int index, IReadOnlyList<MessageView> page) => pending[index].TrySetResult(page);
    }

    /// <summary>
    /// 2026-12-22 Item 5 acceptance: synthetic long run (4 steps, 45 activities, 4 failures with error codes,
    /// file paths, 5-image trigger message, key sent result with file+image artifacts, hidden plan-change rows).
    /// Verifies single run-summary header, All/Key/Failed segmented filter, folded completed steps vs default-expanded
    /// red failed step, wall-clock group span duration (not sum), suppressed repeated friend names, non-fill red failure
    /// styling, zero inner scrollbars + "显示其余 N 项", attachment hover previews & click open, reading position hold,
    /// and Light/Dark/HighContrast/narrow en-US real WPF screenshots.
    /// </summary>
    internal static void CheckItem5TrajectoryRefresh(string? output)
    {
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var membershipId = Guid.NewGuid();
        var opus = new MemberViewModel("Opus", "developer", Color.FromRgb(0xB0, 0x7A, 0x3B), Color.FromRgb(0x8C, 0x5C, 0x24), Presence.Idle, "", [])
        {
            AgentId = agentId,
            MembershipId = membershipId
        };
        var group = new GroupViewModel("轨迹改版验收群", "合成数据", [Colors.Teal], [opus], new Channel())
        {
            ProjectId = projectId
        };
        group.SetUserCallName("Exia");

        var t0 = new DateTimeOffset(2026, 12, 22, 19, 19, 0, TimeSpan.FromHours(8));
        var step1Id = Guid.NewGuid();
        var step2Id = Guid.NewGuid();
        var step3Id = Guid.NewGuid();
        var step4Id = Guid.NewGuid();

        // Trigger message from user with 5 synthetic image attachments
        var triggerImages = Enumerable.Range(1, 5)
            .Select(i => new MessageAttachmentViewModel("image", $"mockup-{i}.png", "image/png", 64_000, 1280, 720, null, null))
            .ToArray();
        var triggerMsg = new MessageItemViewModel(null, "@Opus 按照 docs/design 下类似的设计，重新构建附件中的界面。", t0)
        {
            MessageId = Guid.NewGuid(),
            Attachments = triggerImages
        };
        group.AppendTimeline(triggerMsg, t0);

        // Key result sent message from friend with 1 file + 1 image attachment
        var finalAt = t0.AddMinutes(7).AddSeconds(5);
        var finalMsg = new MessageItemViewModel(opus, "@Exia 四个界面的示例 HTML 放在一个页面里了：好友与发现、编辑好友资料、连接服务、头像卡片。", finalAt)
        {
            MessageId = Guid.NewGuid(),
            Attachments =
            [
                new MessageAttachmentViewModel("file", "index.html", "text/html", 24_800, null, null, null, null),
                new MessageAttachmentViewModel("image", "preview.png", "image/png", 92_000, 1440, 900, null, null)
            ]
        };
        group.AppendTimeline(finalMsg, finalAt);

        // 4 real SessionTask phases: Steps 1-3 completed without failures, Step 4 completed with 4 failures!
        var owner = new WorkOwner(agentId, opus.Name, opus.Initial, opus.StartColor, opus.EndColor, null, true);
        var tasks = new SessionTaskView[]
        {
            new()
            {
                AgentId = agentId, AgentName = opus.Name, MembershipId = membershipId, BranchId = branchId,
                TaskId = step1Id, Title = "查看现有设计与附件", Origin = SessionTaskOrigins.Declared,
                Status = SessionTaskStatuses.Completed, StartedAt = t0.AddSeconds(5), EndedAt = t0.AddMinutes(3).AddSeconds(7),
                UpdatedAt = t0.AddMinutes(3).AddSeconds(7), StepsTotal = 4, StepsCompleted = 1, PreviousSession = false
            },
            new()
            {
                AgentId = agentId, AgentName = opus.Name, MembershipId = membershipId, BranchId = branchId,
                TaskId = step2Id, Title = "编写示例 HTML", Origin = SessionTaskOrigins.Declared,
                Status = SessionTaskStatuses.Completed, StartedAt = t0.AddMinutes(3).AddSeconds(10), EndedAt = t0.AddMinutes(5).AddSeconds(24),
                UpdatedAt = t0.AddMinutes(5).AddSeconds(24), StepsTotal = 4, StepsCompleted = 2, PreviousSession = false
            },
            new()
            {
                AgentId = agentId, AgentName = opus.Name, MembershipId = membershipId, BranchId = branchId,
                TaskId = step3Id, Title = "浏览器截图核对", Origin = SessionTaskOrigins.Declared,
                Status = SessionTaskStatuses.Completed, StartedAt = t0.AddMinutes(5).AddSeconds(25), EndedAt = t0.AddMinutes(6).AddSeconds(30),
                UpdatedAt = t0.AddMinutes(6).AddSeconds(30), StepsTotal = 4, StepsCompleted = 3, PreviousSession = false
            },
            new()
            {
                AgentId = agentId, AgentName = opus.Name, MembershipId = membershipId, BranchId = branchId,
                TaskId = step4Id, Title = "发送到 HarnessHub", Origin = SessionTaskOrigins.Declared,
                Status = SessionTaskStatuses.Completed, StartedAt = t0.AddMinutes(5).AddSeconds(55), EndedAt = t0.AddMinutes(7).AddSeconds(5),
                UpdatedAt = t0.AddMinutes(7).AddSeconds(5), StepsTotal = 4, StepsCompleted = 4, PreviousSession = false
            }
        };
        group.Work.Apply(
            new ReceiverWorkListView { ProjectId = projectId, Items = [] },
            new Dictionary<Guid, WorkOwner> { [agentId] = owner },
            new SessionTaskListView { ProjectId = projectId, BranchId = branchId, Items = tasks });

        using var feed = new TimelineActivitiesViewModel(new ServiceGateway(() => null, null), projectId, () => branchId);
        group.SetTimelineActivities(feed);
        var seq = 1L;
        var activities = new List<TimelineActivityView>();

        // 2 plan change observations (must stay hidden by default!)
        activities.Add(new TimelineActivityView
        {
            Sequence = seq++, ActivityId = "plan-init", AgentId = agentId, MembershipId = membershipId, BranchId = branchId,
            SessionKey = "item5-sess", SessionTaskId = step1Id, Kind = "plan", Subtype = "initial",
            Status = ReceiverWorkItemStatuses.Completed, StepsTotal = 4, StepsCompleted = 0,
            StartedAt = t0.AddSeconds(6), ObservedAt = t0.AddSeconds(6), TimeSource = "receiver_observed"
        });
        activities.Add(new TimelineActivityView
        {
            Sequence = seq++, ActivityId = "plan-adj", AgentId = agentId, MembershipId = membershipId, BranchId = branchId,
            SessionKey = "item5-sess", SessionTaskId = step2Id, Kind = "plan", Subtype = "adjustment",
            Status = ReceiverWorkItemStatuses.Completed, StepsTotal = 4, StepsCompleted = 1,
            StartedAt = t0.AddMinutes(3).AddSeconds(11), ObservedAt = t0.AddMinutes(3).AddSeconds(11), TimeSource = "receiver_observed"
        });

        // Step 1: 22 activities (read / command / tool) — completed, 0 failures -> folded gray summary
        for (var i = 0; i < 22; i++)
        {
            var sub = i < 10 ? "read" : i < 18 ? "command" : "tool";
            var at = t0.AddSeconds(10 + i * 7);
            activities.Add(new TimelineActivityView
            {
                Sequence = seq++, ActivityId = $"s1-{i:00}", AgentId = agentId, MembershipId = membershipId, BranchId = branchId,
                SessionKey = "item5-sess", SessionTaskId = step1Id, Kind = "tool", Subtype = sub,
                Summary = sub == "read" ? $"docs/design/spec-{i}.md" : sub == "command" ? $"ls -la docs/design #{i}" : $"inspect_asset_{i}",
                Status = ReceiverWorkItemStatuses.Completed, StartedAt = at, EndedAt = at.AddMilliseconds(45), ObservedAt = at,
                DurationMs = 45, TimeSource = "receiver_observed"
            });
        }

        // Step 2: 5 activities including file path edit (.agent/artifacts/friends-redesign/index.html)
        var s2Items = new (string Sub, string Summary, long Ms, int OffsetSec)[]
        {
            ("command", "git check-ignore -v .agent/Drafts/x.html", 58, 195),
            ("read", "Hub/client/HarnessHub.Client/Themes/Palette.Light.xaml", 42, 210),
            ("edit", ".agent/artifacts/friends-redesign/index.html", 47, 250),
            ("command", "node scripts/check-html.mjs", 840, 290),
            ("tool", "validate_layout", 65, 315)
        };
        for (var i = 0; i < s2Items.Length; i++)
        {
            var (sub, sum, ms, off) = s2Items[i];
            var at = t0.AddSeconds(off);
            activities.Add(new TimelineActivityView
            {
                Sequence = seq++, ActivityId = $"s2-{i:00}", AgentId = agentId, MembershipId = membershipId, BranchId = branchId,
                SessionKey = "item5-sess", SessionTaskId = step2Id, Kind = "tool", Subtype = sub,
                Summary = sum, Status = ReceiverWorkItemStatuses.Completed, StartedAt = at, EndedAt = at.AddMilliseconds(ms),
                ObservedAt = at, DurationMs = ms, TimeSource = "receiver_observed"
            });
        }

        // Step 3: 7 activities — completed, 0 failures
        for (var i = 0; i < 7; i++)
        {
            var at = t0.AddMinutes(5).AddSeconds(26 + i * 9);
            activities.Add(new TimelineActivityView
            {
                Sequence = seq++, ActivityId = $"s3-{i:00}", AgentId = agentId, MembershipId = membershipId, BranchId = branchId,
                SessionKey = "item5-sess", SessionTaskId = step3Id, Kind = "tool", Subtype = i % 2 == 0 ? "command" : "read",
                Summary = i == 0 ? "msedge --headless --screenshot index.html" : $"check-shot-{i}.png",
                Status = ReceiverWorkItemStatuses.Completed, StartedAt = at, EndedAt = at.AddMilliseconds(120),
                ObservedAt = at, DurationMs = 120, TimeSource = "receiver_observed"
            });
        }

        // Step 4: 11 activities spanning 1m 08s (68s) with tiny DurationMs sum (~200ms) + 4 failures with error codes & details!
        // Because Step 4 has failures, it MUST be default-expanded & red highlighted!
        var s4Start = t0.AddMinutes(5).AddSeconds(56);
        for (var i = 0; i < 11; i++)
        {
            var isFail = i is 0 or 1 or 3 or 6;
            var at = s4Start.AddSeconds(i == 10 ? 68 : i * 6);
            var ms = isFail ? 15L : 20L;
            var sum = isFail
                ? $"web_artifact_publish WEB_ARTIFACT_PATH_DENIED\n网页作品路径不可访问、包含链接或超出当前工作区。\nroot = scratch/friends-redesign-{i} · entry = index.html"
                : i == 2
                    ? "mkdir -p ReviewTemp-friends-redesign && cp scratch/index.html ReviewTemp-friends-redesign/"
                    : $"publish_step_{i}";
            activities.Add(new TimelineActivityView
            {
                Sequence = seq++, ActivityId = $"s4-{i:00}", AgentId = agentId, MembershipId = membershipId, BranchId = branchId,
                SessionKey = "item5-sess", SessionTaskId = step4Id, Kind = "tool", Subtype = i == 2 ? "command" : "tool",
                Summary = sum, Status = isFail ? ReceiverWorkItemStatuses.Failed : ReceiverWorkItemStatuses.Completed,
                StartedAt = at, EndedAt = at.AddMilliseconds(ms), ObservedAt = at, DurationMs = ms, TimeSource = "receiver_observed"
            });
        }

        feed.ApplyPage(new TimelineActivityPage(projectId, branchId, activities, false, seq, null, "complete"));

        var view = new ChatView { DataContext = new ChatFixture(group) { Settings = { TimelineRenderCount = 100 } } };
        var window = Show(view, 1080, 860);
        try
        {
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)view.FindName("MessageHistory"));
            view.SetListMode(true);
            Pause(400);

            var surface = (ChatListView)view.FindName("ListSurface");
            var list = (ListBox)surface.FindName("Rows");
            var outerScroll = Descendants<ScrollViewer>(list).First();

            // 1. Top RunSummaryHeader: single summary with span duration, 45 activities, 4 failures, 4/4 steps!
            var header = (Border)surface.FindName("RunSummaryHeader");
            Assert(header.IsVisible && surface.RunSummary.HasContent
                && surface.RunSummary.Title == "Opus"
                && surface.RunSummary.ActivityCount == 45
                && surface.RunSummary.FailureCount == 4
                && surface.RunSummary.StepsFractionText == Loc.F("Trace.Header.StepsFraction", 4, 4)
                && surface.RunSummary.SubtitlePrefixText.Contains("7m 05s", StringComparison.Ordinal),
                $"RunSummaryHeader lost expected counts or span duration: title='{surface.RunSummary.Title}', sub='{surface.RunSummary.SubtitlePrefixText}', fails={surface.RunSummary.FailureCount}, steps='{surface.RunSummary.StepsFractionText}'");

            // 2. Plan change rows ("计划开始" / "计划调整") hidden by default!
            Assert(!surface.VisibleRows.OfType<ChatListActivityRowViewModel>().Any(r => r.IsPlan)
                && !surface.VisibleRows.OfType<ChatListActivityGroupViewModel>().SelectMany(g => g.Items).OfType<ChatListActivityRowViewModel>().Any(r => r.IsPlan),
                "plan change rows were not hidden by default in Item 5 trajectory");

            // 3. Completed non-failed steps (1, 2, 3) folded into gray summary lines with compact icon+number tags;
            //    Failed step 4 is DEFAULT-EXPANDED and marked HasFailures == true!
            var collapsedPhases = surface.VisibleRows.OfType<ChatListCollapsedPhaseViewModel>().ToArray();
            var expandedPhases = surface.VisibleRows.OfType<ChatListPhaseRowViewModel>().ToArray();
            Assert(collapsedPhases.Length == 3 && collapsedPhases.All(p => !p.HasFailures && p.Tags.Count > 0),
                $"expected 3 folded completed non-failed phases with compact tags, got {collapsedPhases.Length}");
            Assert(expandedPhases.Length == 1 && expandedPhases[0].TaskId == step4Id && expandedPhases[0].HasFailures && expandedPhases[0].FailureCount == 4,
                $"failed step 4 was not default-expanded with 4 failures (expanded={expandedPhases.Length})");

            // 4. Step 4's 11-item group duration = wall-clock span (~1m 08s), NOT sum of DurationMs (~200ms)!
            var step4Group = surface.VisibleRows.OfType<ChatListActivityGroupViewModel>().Single(g => g.Items.Count == 11);
            Assert(step4Group.HasFailures && step4Group.FailureCount == 4
                && step4Group.DurationText == "1m 08s",
                $"step 4 group did not compute wall-clock span duration '1m 08s' (got '{step4Group.DurationText}', fails={step4Group.FailureCount})");

            // 5. Expand Step 4's 11-item group -> inline 12px card, ZERO inner ScrollViewers, initial 8 items + "显示其余 3 项"!
            step4Group.IsExpanded = true;
            Drain();
            list.ScrollIntoView(step4Group);
            list.UpdateLayout();
            Pause(150);
            var grpContainer = (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(step4Group);
            Assert(!HasInnerScrollViewer(grpContainer),
                "Item 5 expanded activity group created an inner ScrollViewer");
            var showRem = Descendants<Button>(grpContainer).Single(b => b.Name == "ShowRemainingButton");
            Assert(showRem.IsVisible && step4Group.HiddenItemCount == 3
                && step4Group.ShowRemainingText == Loc.F("Trace.Group.ShowRemaining", 3),
                $"step 4 group did not show '显示其余 3 项' (hidden={step4Group.HiddenItemCount}, text='{step4Group.ShowRemainingText}')");

            // 6. Failure row styling: NO red row fill (Background Transparent), error code badge extracted & visible inside bounds,
            //    no duplicate status/duration in Preview, success row hides green check mark, and expanding failed row shows red FailedHeadlineBox + FailedBodyBox!
            var failedRow = step4Group.Items.OfType<ChatListActivityRowViewModel>().First(r => r.IsFailed);
            var okRow = step4Group.Items.OfType<ChatListActivityRowViewModel>().First(r => !r.IsFailed);
            Assert(!okRow.ShowStatusIcon && failedRow.ShowStatusIcon && failedRow.DisplayStatusIconKind == "Close"
                && failedRow.DisplayTitle == "web_artifact_publish"
                && failedRow.ErrorCode == "WEB_ARTIFACT_PATH_DENIED"
                && !string.IsNullOrEmpty(failedRow.MutedPathText)
                && !failedRow.Preview!.Contains("失败 ·", StringComparison.Ordinal),
                $"failure/success row presentation failed (okShowIcon={okRow.ShowStatusIcon}, title='{failedRow.DisplayTitle}', code='{failedRow.ErrorCode}', muted='{failedRow.MutedPathText}', preview='{failedRow.Preview}')");
            failedRow.IsExpanded = true;
            Drain();
            grpContainer.UpdateLayout();
            var grpDetails = Descendants<ItemsControl>(grpContainer).Single(ic => ic.Name == "Details");
            var failItemContainer = (FrameworkElement)grpDetails.ItemContainerGenerator.ContainerFromItem(failedRow);
            var failBtn = Descendants<Button>(failItemContainer).Single(b => b.Name == "RowButton");
            Assert(failBtn.Background is SolidColorBrush bg && bg.Color.A == 0,
                $"failure row must not have a red background fill (got {failBtn.Background})");
            var errorPill = Descendants<Border>(failItemContainer).Single(b => b.Name == "ErrorCodePill" && b.IsVisible);
            var pillBounds = errorPill.TransformToAncestor(failBtn).TransformBounds(new Rect(errorPill.RenderSize));
            Assert(pillBounds.Width > 0 && pillBounds.Right <= failBtn.ActualWidth + 0.5
                && Descendants<TextBox>(failItemContainer).Any(t => t.Name == "FailedHeadlineBox" && t.IsVisible)
                && Descendants<TextBox>(failItemContainer).Any(t => t.Name == "FailedBodyBox" && t.IsVisible)
                && !HasInnerScrollViewer(failItemContainer),
                $"expanded failure row lost visible in-bounds error code pill (bounds={pillBounds}, btnW={failBtn.ActualWidth}), error detail headline/body, or introduced an inner scrollbar");

            // 7. Trigger message & Key result message attachment icon buttons with hover preview ToolTip & click open/expand!
            list.ScrollIntoView(triggerMsg);
            list.UpdateLayout();
            Pause(100);
            var triggerContainer = (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(triggerMsg);
            var imgOutBtn = Descendants<Button>(triggerContainer).Single(b => b.Name == "ImageOutButton" && b.IsVisible);
            var imgTip = (ToolTip)imgOutBtn.ToolTip;
            imgTip.PlacementTarget = imgOutBtn;
            imgTip.IsOpen = true;
            try
            {
                Drain();
                Assert(Descendants<TextBlock>(imgTip).Any(t => t.Text == triggerMsg.ListImagesPreviewCaption),
                    "trigger message ImageOutButton lost hover preview ToolTip");
            }
            finally
            {
                imgTip.IsOpen = false;
                imgTip.ClearValue(ToolTip.PlacementTargetProperty);
            }
            ((System.Windows.Automation.Provider.IInvokeProvider)new System.Windows.Automation.Peers.ButtonAutomationPeer(imgOutBtn)).Invoke();
            Drain();
            Assert(triggerMsg.IsListExpanded, "clicking ImageOutButton did not open/expand message attachments");
            triggerMsg.IsListExpanded = false;
            Drain();

            list.ScrollIntoView(finalMsg);
            list.UpdateLayout();
            Pause(100);
            var finalContainer = (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(finalMsg);
            Assert(finalMsg.IsKeyResult
                && Descendants<Border>(finalContainer).Any(b => b.Name == "KeyResultBar" && b.IsVisible)
                && Descendants<Button>(finalContainer).Any(b => b.Name == "FileOutButton" && b.IsVisible)
                && Descendants<Button>(finalContainer).Any(b => b.Name == "ImageOutButton" && b.IsVisible),
                "key result row lost .r.key accent bar or right-side file/image artifact icon buttons");

            // 8. File path splitting on Step 2 edit row (unfold Step 2 and check filename + muted dir + consecutive owner suppression)
            var step2Folded = collapsedPhases.Single(p => p.Phase.TaskId == step2Id);
            list.ScrollIntoView(step2Folded);
            list.UpdateLayout();
            Pause(100);
            var step2Btn = Descendants<Button>((FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(step2Folded)).Single();
            ((System.Windows.Automation.Provider.IInvokeProvider)new System.Windows.Automation.Peers.ButtonAutomationPeer(step2Btn)).Invoke();
            Pause(150);
            var step2Edit = activities.First(a => a.ActivityId == "s2-02");
            var step2EditVm = feed.Items.Single(a => a.View.ActivityId == step2Edit.ActivityId);
            Assert(step2EditVm.DisplayTitle == "index.html" && step2EditVm.MutedPathText == ".agent/artifacts/friends-redesign",
                $"file path split failed: title='{step2EditVm.DisplayTitle}', dir='{step2EditVm.MutedPathText}'");

            // Verify consecutive same-friend rows suppress repeated friend names (e.g. expanded granularity mode)
            surface.Filter!.Granularity = ChatListGranularity.Expanded;
            Pause(150);
            var step4Rows = surface.VisibleRows.OfType<ChatListActivityRowViewModel>().Where(r => r.View.SessionTaskId == step4Id).ToArray();
            Assert(step4Rows.Length == 11 && step4Rows[0].ShowOwnerName && step4Rows.Skip(1).All(r => !r.ShowOwnerName),
                "consecutive rows from the same friend repeated the friend's name");
            surface.Filter.Granularity = ChatListGranularity.Aggregated;
            Pause(150);

            // Click "显示其余 3 项" and verify reading position doesn't jump back to top 0
            list.ScrollIntoView(step4Group);
            list.UpdateLayout();
            Pause(120);
            grpContainer = (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(step4Group);
            showRem = Descendants<Button>(grpContainer).Single(b => b.Name == "ShowRemainingButton");
            var beforeMoreOffset = outerScroll.VerticalOffset;
            ((System.Windows.Automation.Provider.IInvokeProvider)new System.Windows.Automation.Peers.ButtonAutomationPeer(showRem)).Invoke();
            Pause(150);
            Assert(step4Group.VisibleItems.Count == 11 && !showRem.IsVisible && !HasInnerScrollViewer(grpContainer)
                && (beforeMoreOffset <= 10 || outerScroll.VerticalOffset > 0),
                "unfolding remaining group items failed or reset outer scroll to top");

            // Save Light / Dark / HighContrast / Narrow en-US real WPF screenshots (with step 4 open & 1 failed detail open!)
            Save(window, output, "item5-trajectory-light.png");

            // 9. Segmented quick filter: Failed -> only failed rows + failed phase header, RunSummary still shows 45 activities & 4 failures!
            var failedFilterBtn = (RadioButton)surface.FindName("QuickFilterFailed");
            failedFilterBtn.IsChecked = true;
            Pause(200);
            Assert(surface.Filter.QuickFilter == ChatListQuickFilter.Failed
                && surface.RunSummary.ActivityCount == 45 && surface.RunSummary.FailureCount == 4
                && surface.VisibleRows.OfType<ChatListPhaseRowViewModel>().Single().TaskId == step4Id
                && surface.VisibleRows.OfType<ChatListActivityGroupViewModel>().SelectMany(g => g.Items)
                    .Concat(surface.VisibleRows.OfType<ChatListActivityRowViewModel>())
                    .All(r => r is ChatListActivityRowViewModel a && a.IsFailed),
                "Failed quick filter did not isolate failed rows + failed phase while keeping RunSummary counts truthful");
            Save(window, output, "item5-trajectory-failed-filter.png");

            var keyFilterBtn = (RadioButton)surface.FindName("QuickFilterKey");
            keyFilterBtn.IsChecked = true;
            Pause(150);
            Assert(surface.VisibleRows.OfType<MessageItemViewModel>().Any(m => m == triggerMsg)
                && surface.VisibleRows.OfType<MessageItemViewModel>().Any(m => m == finalMsg),
                "Key quick filter lost trigger or key result message");
            var wasExpanded = step4Group.IsExpanded;
            step4Group.IsExpanded = false;
            list.ScrollIntoView(finalMsg);
            list.UpdateLayout();
            Drain();
            Save(window, output, "item5-trajectory-key-light.png");
            step4Group.IsExpanded = wasExpanded;

            var allFilterBtn = (RadioButton)surface.FindName("QuickFilterAll");
            allFilterBtn.IsChecked = true;
            Pause(150);

            var origLang = AppLocalization.Current.Choice;
            var darkPalette = Palette("Dark");
            var hcPalette = Palette("HighContrast");
            try
            {
                Application.Current.Resources.MergedDictionaries.Add(darkPalette);
                Drain();
                Save(window, output, "item5-trajectory-dark.png");
                Application.Current.Resources.MergedDictionaries.Remove(darkPalette);

                Application.Current.Resources.MergedDictionaries.Add(hcPalette);
                Drain();
                Save(window, output, "item5-trajectory-hc.png");
                Application.Current.Resources.MergedDictionaries.Remove(hcPalette);

                AppLocalization.Current.Apply(LanguageChoice.EnUs);
                window.Width = 720;
                Pause(200);
                window.UpdateLayout();
                Drain();
                // On narrow width, RunStepsProgress collapses and RunSummaryFailures stays cleanly inside header bounds.
                var runSteps = (FrameworkElement)surface.FindName("RunStepsProgress");
                var runFails = (FrameworkElement)surface.FindName("RunSummaryFailures");
                var failBounds = runFails.TransformToAncestor(header).TransformBounds(new Rect(runFails.RenderSize));
                Assert(!runSteps.IsVisible && runFails.IsVisible && failBounds.Right <= header.ActualWidth + 0.5,
                    $"narrow RunSummaryHeader clipped failures or kept steps bar (stepsVis={runSteps.IsVisible}, failBounds={failBounds}, headerW={header.ActualWidth})");
                Save(window, output, "item5-trajectory-narrow-en.png");
            }
            finally
            {
                Application.Current.Resources.MergedDictionaries.Remove(darkPalette);
                Application.Current.Resources.MergedDictionaries.Remove(hcPalette);
                AppLocalization.Current.Apply(origLang);
                window.Width = 1080;
                Drain();
            }

            // Confirm single outer ScrollViewer across entire ChatListView visual tree (ignoring TextBox/RichTextBox PART_ContentHost).
            var allScrolls = Descendants<ScrollViewer>(surface).Where(sv => sv.IsVisible && sv.Name != "PART_ContentHost").ToArray();
            Assert(allScrolls.Length == 1 && ReferenceEquals(allScrolls[0], outerScroll),
                $"ChatListView must have exactly 1 visible ScrollViewer (outer Rows), found {allScrolls.Length}");

            Console.WriteLine("PASS: Item 5 trajectory refresh (single run-summary header, All/Key/Failed filter, folded completed phases vs red default-expanded failed phase, wall-clock span duration, non-fill red failure rows, suppressed repeated owner names, zero inner scrollbars + ShowRemainingButton, attachment icon hover previews, key result styling, multi-theme/narrow/zh-en).");
        }
        finally
        {
            window.Close();
            feed.Dispose();
            Drain();
        }
    }

    private static bool HasInnerScrollViewer(DependencyObject root) =>
        Descendants<ScrollViewer>(root).Any(sv => sv.Name != "PART_ContentHost" || sv.ScrollableHeight > 0.5);

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
