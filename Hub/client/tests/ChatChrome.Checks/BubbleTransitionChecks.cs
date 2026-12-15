using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Receivers;

/// <summary>
/// Real WPF window checks with synthetic chat data for bubble entrance, exit ghost and
/// active-to-final hand-back transitions, reduced motion, replay guards and scroll/input stability.
/// </summary>
internal static class BubbleTransitionChecks
{
    public static void Run()
    {
        var previousReduced = Motion.IsReduced;
        Motion.SetUserReduced(false);
        using var probe = new MotionProbe();
        try
        {
            CheckEntranceHistoryReuseAndContinuity(probe);
            CheckActivityExitAndHandback(probe);
            MeasureMultiExitsAndScrollResidue(probe);
            CheckInnerScrollDoesNotMoveOuterGhost();
            CheckReducedMotionAndCancel(probe);
            Console.WriteLine($"PASS: bubble transitions (enter/exit/hand-back, {Motion.BubbleEnter.TotalMilliseconds:0}/{Motion.BubbleExit.TotalMilliseconds:0}/{Motion.BubbleHandBack.TotalMilliseconds:0} ms render-only, reduced motion, history/virtualization/switch reuse, offscreen arrival expiry, scroll/input stability; system ClientAreaAnimation={SystemParameters.ClientAreaAnimation})");
        }
        finally
        {
            Motion.SetUserReduced(previousReduced);
        }
    }

    private static void CheckEntranceHistoryReuseAndContinuity(MotionProbe probe)
    {
        var now = DateTimeOffset.Now.AddMinutes(-20);
        var friend = WorkPanelChecks.Friend("过渡好友", Colors.CadetBlue, Colors.SteelBlue);
        var group = new GroupViewModel("合成气泡过渡", "", [Colors.CadetBlue, Colors.SteelBlue], [friend], new Channel());
        for (var i = 0; i < 34; i++)
        {
            var message = new MessageItemViewModel(i % 2 == 0 ? null : friend, $"历史消息 {i:00}，用于检查虚拟化与滚动锚点。", now.AddSeconds(i))
            {
                MessageId = Guid.NewGuid()
            };
            group.Append(message);
        }
        var fixture = new ChatFixture(group);
        var view = new ChatView { DataContext = fixture };
        var window = Show(view, 700, 520);
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var list = history.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();
            var controller = FindComposer(view);
            var draft = "输入中的草稿";
            group.Draft = draft;
            PumpFor(40);
            Assert(controller.Text == draft, "synthetic composer draft did not bind");
            Assert(group.Items.OfType<MessageItemViewModel>().All(m => !m.IsNew), "initial history kept stale fresh flags");
            Assert(probe.Starts.Count == 0, "initial history replayed an entrance");
            foreach (var row in Descendants<Grid>(list).Where(g => g.Name == "Row" && g.DataContext is MessageItemViewModel))
                AssertRest(row, "initial history row");
            for (var i = 0; i < 5; i++) group.RefreshChatStream();
            PumpFor(20);
            Assert(probe.Starts.Count == 0 && GhostCount(list) == 0, "unchanged projection refresh replayed motion");

            // New own message enters once; layout/extent stays render-only.
            probe.Reset();
            var mine = new MessageItemViewModel(null, "新到的自己消息：入场应柔和。", now.AddSeconds(100))
            {
                MessageId = Guid.NewGuid(),
                IsNew = true
            };
            group.Append(mine);
            Assert(!mine.IsNew, "arrival flag was not consumed by the projection");
            PumpUntil(() => probe.FindStart(mine) is not null, 1200);
            var mineStart = probe.FindStart(mine);
            Assert(mineStart is not null, "new own bubble never started an entrance");
            Assert(mineStart!.Value.Duration == Motion.BubbleEnter && mineStart.Value.Animated
                && mineStart.Value.Opacity < 0.99 && mineStart.Value.TranslateY > 0.05,
                $"new own bubble entrance start was wrong (anim={mineStart.Value.Animated}, opacity={mineStart.Value.Opacity:0.00}, ty={mineStart.Value.TranslateY:0.00}, duration={mineStart.Value.Duration.TotalMilliseconds:0})");
            Assert(mineStart.Value.Opacity >= 0 && mineStart.Value.Opacity <= 1, "entrance opacity escaped [0,1]");
            var mineRow = Row(list, mine);
            Assert(mineRow is not null, "new own message row was not realized");
            var mineHeight = mineRow!.ActualHeight;
            PumpFor(260);
            mineRow = Row(list, mine)!;
            AssertRest(mineRow, "settled own bubble");
            Assert(Math.Abs(mineRow.ActualHeight - mineHeight) < 0.5, "entrance animation changed row height/layout");
            Assert(ChatScroll.FollowsEnd(list) && viewer.ScrollableHeight - viewer.VerticalOffset <= 1.5,
                "new bubble entrance broke bottom follow");

            // New activity bubble enters as well (old implementation never tagged it IsNew).
            probe.Reset();
            var action = "live-" + Guid.NewGuid().ToString("N");
            var prompt = new MessageItemViewModel(null, "触发活动气泡", now.AddSeconds(110))
            {
                MessageId = Guid.NewGuid()
            };
            group.Append(prompt);
            PumpFor(260);
            group.DefaultTurnAnchorResolver.SetTurnAttribution(null, friend.MembershipId!.Value, friend.AgentId!.Value, action, prompt.MessageId, prompt.MessageId);
            ReportFriend(friend, action, working: true, startedAt: now.AddSeconds(111));
            PumpUntil(() => group.ChatItems.OfType<FriendActivityBubbleViewModel>().Any(b => b.ActionId == action)
                && probe.FindStart(group.ChatItems.OfType<FriendActivityBubbleViewModel>().Last(b => b.ActionId == action)) is not null, 1500);
            var bubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().LastOrDefault(b => b.ActionId == action);
            Assert(bubble is not null, "live activity bubble was not projected");
            var bubbleStart = probe.FindStart(bubble!);
            Assert(bubbleStart is not null, "new activity bubble never started an entrance");
            Assert(bubbleStart!.Value.Duration == Motion.BubbleEnter && bubbleStart.Value.Animated
                && bubbleStart.Value.Opacity < 0.99 && bubbleStart.Value.TranslateY > 0.05,
                $"new activity bubble entrance start was wrong (anim={bubbleStart.Value.Animated}, opacity={bubbleStart.Value.Opacity:0.00}, ty={bubbleStart.Value.TranslateY:0.00})");
            PumpFor(260);
            var bubbleView = Descendants<FriendActivityBubbleView>(list).FirstOrDefault(v => ReferenceEquals(v.DataContext, bubble))!;
            AssertRest(bubbleView, "settled activity bubble");
            Assert(ChatScroll.FollowsEnd(list), "activity bubble entrance broke bottom follow");

            // Offscreen arrival while scrolled up must not replay when later brought into view.
            viewer.ScrollToTop();
            PumpFor(40);
            Assert(!ChatScroll.FollowsEnd(list), "synthetic list did not scroll away from bottom");
            probe.Reset();
            var unseen = new MessageItemViewModel(null, "顶部阅读时到达的离屏消息。", now.AddSeconds(120))
            {
                MessageId = Guid.NewGuid(),
                IsNew = true
            };
            group.Append(unseen);
            PumpFor(80);
            Assert(!unseen.IsNew, "offscreen arrival kept stale fresh flag");
            Assert(ChatScroll.GetUnseenCount(list) > 0, "offscreen arrival did not increment unseen count");
            Assert(probe.FindStart(unseen) is null, "offscreen arrival animated while offscreen");
            viewer.ScrollToEnd();
            PumpFor(60);
            var unseenRow = Row(list, unseen);
            Assert(unseenRow is not null, "offscreen arrival did not realize after scrolling down");
            AssertRest(unseenRow!, "arrival realized later after scrolling");
            Assert(probe.FindStart(unseen) is null, "scrolling to an offscreen arrival replayed it as new");
            Assert(viewer.ScrollableHeight - viewer.VerticalOffset <= 1.5, "scrolling to new arrival did not land at bottom");

            // Paging older history with a stale IsNew flag must not animate existing rows.
            probe.Reset();
            var older = new MessageItemViewModel(null, "更早的历史消息", now.AddSeconds(-100))
            {
                MessageId = Guid.NewGuid(),
                IsNew = true
            };
            group.PrependTimeline([(older, older.CreatedAt)], afterIndex: -1);
            Assert(!older.IsNew, "prepended history history kept stale IsNew");
            viewer.ScrollToTop();
            PumpFor(60);
            var olderRow = Row(list, older);
            Assert(olderRow is not null, "prepended history row was not realized");
            AssertRest(olderRow!, "prepended history row");
            Assert(probe.Starts.Count == 0, "prepended history animated an existing bubble");

            // Continuous arrivals still follow the bottom and preserve composer input.
            viewer.ScrollToEnd();
            PumpFor(40);
            group.Draft = draft;
            PumpFor(20);
            probe.Reset();
            var continuous = new List<MessageItemViewModel>();
            for (var i = 0; i < 3; i++)
            {
                var arrived = new MessageItemViewModel(i % 2 == 0 ? null : friend, $"连续到达 {i}", now.AddSeconds(130 + i))
                {
                    MessageId = Guid.NewGuid(),
                    IsNew = true
                };
                continuous.Add(arrived);
                group.Append(arrived);
            }
            PumpUntil(() => probe.FindStart(continuous[^1]) is not null, 1200);
            var continuousStart = probe.FindStart(continuous[^1]);
            Assert(continuousStart is not null && continuousStart.Value.Opacity < 0.99 && continuousStart.Value.TranslateY > 0.05,
                "continuous arrival did not animate its tail bubble");
            Assert(ChatScroll.FollowsEnd(list) && viewer.ScrollableHeight - viewer.VerticalOffset <= 1.5,
                $"continuous arrivals broke bottom follow (gap={viewer.ScrollableHeight - viewer.VerticalOffset:0.0})");
            Assert(controller.Text == draft && group.Draft == draft, "continuous arrival transition changed composer input");
            PumpFor(260);
            foreach (var row in Descendants<Grid>(list).Where(g => g.Name == "Row" && g.DataContext is MessageItemViewModel))
                AssertRest(row, "row after continuous arrivals");

            // Switching away and caching must not replay existing bubbles on return.
            probe.Reset();
            var otherGroup = new GroupViewModel("合成缓存会话", "", [Colors.SlateBlue], [WorkPanelChecks.Friend("缓存好友", Colors.SlateBlue, Colors.Purple)], new Channel());
            otherGroup.Append(new MessageItemViewModel(null, "另一个会话的既有消息", DateTimeOffset.Now) { MessageId = Guid.NewGuid() });
            fixture.SelectedGroup = otherGroup;
            ChatSwitchCoverChecks.WaitReady(history);
            PumpFor(50);
            var otherList = history.ActiveList!;
            Assert(otherList.Items.Count > 0, "switched conversation did not render");
            foreach (var row in Descendants<Grid>(otherList).Where(g => g.Name == "Row" && g.DataContext is MessageItemViewModel))
                AssertRest(row, "switched-in conversation row");
            Assert(probe.Starts.Count == 0, "switching to a cached conversation replayed an entrance");
            var whileAway = new MessageItemViewModel(null, "离开该会话期间到达的消息。", now.AddSeconds(150))
            {
                MessageId = Guid.NewGuid(),
                IsNew = true
            };
            group.Append(whileAway);
            PumpFor(80);
            Assert(!whileAway.IsNew, "inactive cached conversation kept stale fresh flag");
            Assert(probe.FindStart(whileAway) is null, "inactive cached conversation animated an arrival");
            fixture.SelectedGroup = group;
            ChatSwitchCoverChecks.WaitReady(history);
            list = history.ActiveList!;
            viewer = Descendants<ScrollViewer>(list).First();
            PumpFor(50);
            var awayRow = Row(list, whileAway);
            Assert(awayRow is not null, "cached conversation did not realize its new message");
            AssertRest(awayRow!, "cached conversation arrival");
            Assert(probe.FindStart(whileAway) is null, "returning to a cached conversation replayed its arrival");
            Assert(probe.GhostsCreated.All(l => !ReferenceEquals(l, list)), "cached conversation replayed an exit ghost");
            Assert(GhostCount(list) == 0, "cached conversation kept a stale exit ghost");
            Assert(viewer.ActualHeight > 0, "cached history did not reattach visibly");
        }
        finally
        {
            window.Close();
            Drain();
        }
    }

    private static void CheckActivityExitAndHandback(MotionProbe probe)
    {
        var now = DateTimeOffset.Now.AddMinutes(-5);
        var friend = WorkPanelChecks.Friend("交接好友", Colors.Teal, Colors.SteelBlue);
        var group = new GroupViewModel("合成活动交接", "", [Colors.Teal, Colors.SteelBlue], [friend], new Channel())
        {
            ProjectId = Guid.NewGuid()
        };
        var store = group.DefaultTurnAnchorResolver;
        for (var i = 0; i < 32; i++)
            group.Append(new MessageItemViewModel(null, $"填充历史 {i:00}，确保时间线溢出。", now.AddSeconds(-120 + i)) { MessageId = Guid.NewGuid() });
        var promptA = new MessageItemViewModel(null, "触发第一轮活动气泡", now.AddSeconds(-30)) { MessageId = Guid.NewGuid() };
        var replyA1 = new MessageItemViewModel(friend, "轮次 A 的中间进展。", now.AddSeconds(-28)) { MessageId = Guid.NewGuid() };
        var replyA2 = new MessageItemViewModel(friend, "轮次 A 的最终消息。", now.AddSeconds(-26)) { MessageId = Guid.NewGuid(), IsNew = true };
        group.Append(promptA);
        group.Append(replyA1);
        group.Append(replyA2);
        store.SetMessageAttribution(null, replyA1.MessageId!.Value, friend.MembershipId!.Value, friend.AgentId!.Value, "round-a", promptA.MessageId, promptA.MessageId);
        store.SetMessageAttribution(null, replyA2.MessageId!.Value, friend.MembershipId!.Value, friend.AgentId!.Value, "round-a", promptA.MessageId, promptA.MessageId);
        ReportFriend(friend, "round-a", working: true, startedAt: now.AddSeconds(-29));

        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(view, 680, 520);
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var list = history.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();
            ChatScroll.ScrollToEnd(list);
            PumpFor(40);
            var rows = group.ChatItems;
            var bubbleA = rows.OfType<FriendActivityBubbleViewModel>().Single(b => b.ActionId == "round-a");
            Assert(rows.Contains(bubbleA) && !rows.Contains(replyA1) && !rows.Contains(replyA2),
                "round-a bubble did not host its replies before hand-back");
            Assert(Descendants<FriendActivityBubbleView>(list).Any(v => ReferenceEquals(v.DataContext, bubbleA)),
                "round-a bubble view was not realized before hand-back");

            var composer = FindComposer(view);
            var draft = "交接期间继续输入的草稿";
            group.Draft = draft;
            PumpFor(20);

            var promptB = new MessageItemViewModel(null, "第二轮触发气泡归还", now.AddSeconds(-10)) { MessageId = Guid.NewGuid() };
            group.Append(promptB);
            PumpFor(260);
            probe.Reset();
            store.SetTurnAttribution(null, friend.MembershipId!.Value, friend.AgentId!.Value, "round-b", promptB.MessageId, promptB.MessageId);
            ReportFriend(friend, "round-b", working: true, startedAt: now.AddSeconds(-9));
            PumpUntil(() => probe.FindStart(replyA2) is not null && probe.GhostsStarted.Count > 0, 1500);

            Assert(rows.Contains(replyA1) && rows.Contains(replyA2) && !rows.Contains(bubbleA),
                "activity hand-back did not return final messages");
            Assert(!replyA2.IsNew, "handed-back final message kept new flag");
            if (!Motion.IsReduced)
            {
                Assert(probe.GhostsCreated.Contains(list), "active bubble disappeared without an exit ghost");
                Assert(probe.GhostsStarted.Count > 0, "exit ghost never started fading");
                Assert(probe.GhostsStarted.All(g => !g.HitTestVisible && g.Animated),
                    "exit ghost blocked input or did not animate");
                var handBackStart = probe.FindStart(replyA2);
                Assert(handBackStart is not null && handBackStart.Value.Duration == Motion.BubbleHandBack
                    && handBackStart.Value.Animated && handBackStart.Value.Opacity < 0.99 && handBackStart.Value.TranslateY > 0.05,
                    $"handed-back final row did not settle in (start={handBackStart?.Opacity:0.00}, ty={handBackStart?.TranslateY:0.00}, anim={handBackStart?.Animated}, duration={handBackStart?.Duration.TotalMilliseconds:0})");
            }
            Assert(ChatScroll.FollowsEnd(list) && viewer.ScrollableHeight - viewer.VerticalOffset <= 1.5,
                "hand-back transition broke bottom follow");
            Assert(composer.Text == draft && group.Draft == draft, "hand-back transition interrupted composer input");
            Assert(!list.IsKeyboardFocusWithin || Keyboard.FocusedElement is not null, "hand-back transition disturbed keyboard focus state");

            PumpFor(280);
            Assert(GhostCount(list) == 0, "exit ghost outlived its short duration");
            var settledRow = Row(list, replyA2)!;
            AssertRest(settledRow, "handed-back final row settled");
            Assert(ChatScroll.FollowsEnd(list) && viewer.ScrollableHeight - viewer.VerticalOffset <= 1.5,
                "post-transition follow state drifted");
            group.Draft = string.Empty;
            Drain();
        }
        finally
        {
            window.Close();
            Drain();
        }

        // Pure activity bubble exit (no replacement message) still gets an exit ghost and collapses cleanly.
        CheckPureActivityExit(probe);
    }

    private static void CheckPureActivityExit(MotionProbe probe)
    {
        var now = DateTimeOffset.Now;
        var friend = WorkPanelChecks.Friend("退场好友", Colors.SeaGreen, Colors.Teal);
        var group = new GroupViewModel("合成活动退场", "", [Colors.SeaGreen], [friend], new Channel());
        for (var i = 0; i < 18; i++)
            group.Append(new MessageItemViewModel(null, $"退场填充 {i:00}", now.AddSeconds(i - 30)) { MessageId = Guid.NewGuid() });
        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(view, 680, 480);
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var list = history.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();
            ChatScroll.ScrollToEnd(list);
            PumpFor(40);
            probe.Reset();
            ReportFriend(friend, action: null, working: true, startedAt: now);
            PumpUntil(() => group.ChatItems.OfType<FriendActivityBubbleViewModel>().Any(), 1000);
            var bubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().SingleOrDefault();
            Assert(bubble is not null, "pure live activity bubble did not appear");
            PumpFor(260);
            Assert(Descendants<FriendActivityBubbleView>(list).Any(v => ReferenceEquals(v.DataContext, bubble)),
                "pure live activity bubble was not realized");
            probe.Reset();
            ReportFriend(friend, action: null, working: false, startedAt: null);
            PumpUntil(() => probe.GhostsStarted.Count > 0, 1000);
            Assert(!group.ChatItems.Contains(bubble!), "pure activity bubble was not removed");
            if (!Motion.IsReduced)
            {
                Assert(probe.GhostsCreated.Contains(list), "pure activity bubble exit did not create a ghost");
                Assert(probe.GhostsStarted.Count > 0 && probe.GhostsStarted.All(g => !g.HitTestVisible && g.Animated),
                    "pure activity exit ghost blocked input or did not animate");
            }
            Assert(ChatScroll.FollowsEnd(list) && viewer.ScrollableHeight - viewer.VerticalOffset <= 1.5,
                "pure activity exit broke bottom follow");
            PumpFor(240);
            Assert(GhostCount(list) == 0, "pure exit ghost outlived its duration");
            foreach (var row in Descendants<Grid>(list).Where(g => g.Name == "Row" && g.DataContext is MessageItemViewModel))
                AssertRest(row, "row after pure activity exit");
        }
        finally
        {
            window.Close();
            Drain();
        }
    }

    private static void CheckReducedMotionAndCancel(MotionProbe probe)
    {
        var now = DateTimeOffset.Now;
        var friend = WorkPanelChecks.Friend("减少动态好友", Colors.SlateBlue, Colors.SteelBlue);
        var group = new GroupViewModel("合成减少动态", "", [Colors.SlateBlue], [friend], new Channel());
        for (var i = 0; i < 12; i++)
            group.Append(new MessageItemViewModel(null, $"基线条目 {i:00}", now.AddSeconds(i - 20)) { MessageId = Guid.NewGuid() });
        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(view, 640, 460);
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var list = history.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();
            ChatScroll.ScrollToEnd(list);
            PumpFor(40);

            Motion.SetUserReduced(true);
            PumpFor(30);
            probe.Reset();
            var reducedMessage = new MessageItemViewModel(null, "减少动态下的新消息", now.AddSeconds(5)) { MessageId = Guid.NewGuid(), IsNew = true };
            group.Append(reducedMessage);
            PumpFor(40);
            var reducedRow = Row(list, reducedMessage);
            Assert(reducedRow is not null && !reducedRow.HasAnimatedProperties && Math.Abs(reducedRow.Opacity - 1) < 0.001
                && Math.Abs(TranslateYOf(reducedRow)) < 0.001, "reduced motion still animated a new bubble");
            Assert(!reducedMessage.IsNew && probe.Starts.Count == 0, "reduced-motion arrival replayed or kept stale flag");
            ReportFriend(friend, action: null, working: true, startedAt: now);
            PumpFor(40);
            var reducedBubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().SingleOrDefault();
            Assert(reducedBubble is not null, "reduced-motion live bubble did not appear");
            var reducedBubbleView = Descendants<FriendActivityBubbleView>(list).FirstOrDefault(v => ReferenceEquals(v.DataContext, reducedBubble));
            Assert(reducedBubbleView is not null && !reducedBubbleView.HasAnimatedProperties
                && Math.Abs(reducedBubbleView.Opacity - 1) < 0.001 && Math.Abs(TranslateYOf(reducedBubbleView)) < 0.001,
                "reduced motion still animated an activity bubble entrance");
            Assert(probe.Starts.Count == 0, "reduced motion started a bubble entrance");
            ReportFriend(friend, action: null, working: false, startedAt: null);
            PumpFor(40);
            Assert(probe.GhostsStarted.Count == 0 && GhostCount(list) == 0, "reduced motion created an exit ghost");
            Motion.SetUserReduced(false);
            PumpFor(20);

            // Turning reduced motion on mid-flight snaps to rest immediately.
            probe.Reset();
            var midFlight = new MessageItemViewModel(null, "中途切换减少动态", now.AddSeconds(8)) { MessageId = Guid.NewGuid(), IsNew = true };
            group.Append(midFlight);
            PumpUntil(() => probe.FindStart(midFlight) is not null, 1000);
            var midRow = Row(list, midFlight);
            Assert(midRow is not null && probe.FindStart(midFlight) is { Animated: true },
                "mid-flight entrance did not start before reduced-motion cancellation");
            Motion.SetUserReduced(true);
            PumpFor(40);
            AssertRest(midRow!, "cancelled mid-flight entrance");
            Motion.SetUserReduced(false);
            PumpFor(40);
            Assert(ChatScroll.FollowsEnd(list) && viewer.ScrollableHeight - viewer.VerticalOffset <= 1.5,
                "reduced-motion path broke bottom follow");
        }
        finally
        {
            Motion.SetUserReduced(false);
            window.Close();
            Drain();
        }
    }

    private static void MeasureMultiExitsAndScrollResidue(MotionProbe probe)
    {
        var now = DateTimeOffset.Now;
        var friends = Enumerable.Range(0, 4).Select(index => WorkPanelChecks.Friend(
            $"并发好友{index + 1}",
            index % 2 == 0 ? Colors.CadetBlue : Colors.SeaGreen,
            index % 2 == 0 ? Colors.SteelBlue : Colors.Teal)).ToList();
        var group = new GroupViewModel("合成多条退场", "", [Colors.CadetBlue, Colors.SeaGreen], friends, new Channel());
        for (var i = 0; i < 30; i++)
            group.Append(new MessageItemViewModel(null, $"并发退场填充 {i:00}", now.AddSeconds(i - 40)) { MessageId = Guid.NewGuid() });
        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(view, 760, 1000);
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var list = history.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();
            ChatScroll.ScrollToEnd(list);
            PumpFor(50);
            var frames = new List<TimeSpan>();
            EventHandler onFrame = (_, args) =>
            {
                if (args is RenderingEventArgs frame && (frames.Count == 0 || frames[^1] != frame.RenderingTime))
                    frames.Add(frame.RenderingTime);
            };
            CompositionTarget.Rendering += onFrame;
            try
            {
                void StartAll()
                {
                    foreach (var friend in friends) ReportFriend(friend, action: null, working: true, startedAt: now);
                    PumpFor(280);
                }

                FriendActivityBubbleViewModel[] LiveBubbles() =>
                    group.ChatItems.OfType<FriendActivityBubbleViewModel>().ToArray();

                bool IsVisible(FrameworkElement container)
                {
                    var top = container.TranslatePoint(default, viewer).Y;
                    return top + container.ActualHeight > 1 && top < viewer.ViewportHeight - 1;
                }

                void AssertVisibleBubbles(string phase)
                {
                    var live = LiveBubbles();
                    Assert(live.Length == 4, $"{phase}: expected 4 live bubbles, got {live.Length}");
                    foreach (var bubble in live)
                    {
                        var container = list.ItemContainerGenerator.ContainerFromItem(bubble) as FrameworkElement;
                        Assert(container is not null && IsVisible(container),
                            $"{phase}: live bubble was not realized inside the viewport");
                    }
                }

                // Simultaneous exits in one input turn: all four snapshots are captured before layout reflows.
                StartAll();
                AssertVisibleBubbles("simultaneous setup");
                probe.Reset();
                frames.Clear();
                var batch = Stopwatch.StartNew();
                foreach (var friend in friends) ReportFriend(friend, action: null, working: false, startedAt: null);
                batch.Stop();
                PumpFor(220);
                Assert(probe.GhostsCreated.Count(l => ReferenceEquals(l, list)) == 4 && probe.Captures.Count == 4,
                    $"simultaneous exit captured {probe.Captures.Count}/4 ghosts");
                Assert(GhostCount(list) == 0, "simultaneous exit left a ghost after its duration");
                ReportPerf("simultaneous", 4, probe.Captures, batch.Elapsed, frames);

                // Continuous exits: one bubble retires every 35 ms while earlier ghosts are still fading.
                StartAll();
                AssertVisibleBubbles("continuous setup");
                probe.Reset();
                frames.Clear();
                batch.Restart();
                foreach (var friend in friends)
                {
                    ReportFriend(friend, action: null, working: false, startedAt: null);
                    PumpFor(35);
                }
                batch.Stop();
                PumpFor(220);
                Assert(probe.GhostsCreated.Count(l => ReferenceEquals(l, list)) == 4 && probe.Captures.Count == 4,
                    $"continuous exit captured {probe.Captures.Count}/4 ghosts");
                Assert(GhostCount(list) == 0, "continuous exit left a ghost after its duration");
                ReportPerf("continuous", 4, probe.Captures, batch.Elapsed, frames);

                // Wheel scroll immediately during exit must dismiss ghosts instead of leaving residue.
                StartAll();
                AssertVisibleBubbles("immediate wheel scroll setup");
                probe.Reset();
                foreach (var friend in friends) ReportFriend(friend, action: null, working: false, startedAt: null);
                Assert(probe.GhostsCreated.Contains(list) && GhostCount(list) > 0, "expected active exit ghosts before wheel scroll");
                viewer.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, 120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent
                });
                Assert(GhostCount(list) == 0, "wheel scroll immediately during exit kept a ghost");
                viewer.ScrollToTop();
                list.UpdateLayout();
                PumpFor(60);
                Assert(GhostCount(list) == 0, "wheel scroll left ghost residue in the viewport after layout");
                Assert(ChatItemMotion.VisibleGhostCount(list) == 0 && viewer.VerticalOffset < 1,
                    "wheel scroll during exit left residue or drifted from the reader's new anchor");
            }
            finally
            {
                CompositionTarget.Rendering -= onFrame;
            }
        }
        finally
        {
            window.Close();
            Drain();
        }
    }

    private static void ReportPerf(string label, int bubbles, IReadOnlyList<TimeSpan> captures, TimeSpan batch, List<TimeSpan> frames)
    {
        var intervals = new List<double>(Math.Max(0, frames.Count - 1));
        for (var i = 1; i < frames.Count; i++) intervals.Add((frames[i] - frames[i - 1]).TotalMilliseconds);
        intervals.Sort();
        var p95 = intervals.Count == 0 ? 0 : intervals[Math.Min(intervals.Count - 1, (int)Math.Ceiling(intervals.Count * 0.95) - 1)];
        var max = intervals.Count == 0 ? 0 : intervals[^1];
        var average = intervals.Count == 0 ? 0 : intervals.Average();
        Console.WriteLine($"BUBBLE EXIT PERF {label}: bubbles={bubbles}, snapshots={captures.Count}, "
            + $"capture_total_ms={captures.Sum(c => c.TotalMilliseconds):0.00}, capture_max_ms={(captures.Count == 0 ? 0 : captures.Max(c => c.TotalMilliseconds)):0.00}, "
            + $"batch_ms={batch.TotalMilliseconds:0.0}, frames={frames.Count}, frame_avg_ms={average:0.0}, frame_p95_ms={p95:0.0}, frame_max_ms={max:0.0} "
            + "(synthetic WPF window, not a real desktop/GPU frame-rate claim)");
    }

    private static void CheckInnerScrollDoesNotMoveOuterGhost()
    {
        var now = DateTimeOffset.Now;
        var historyFriend = WorkPanelChecks.Friend("历史气泡好友", Colors.CadetBlue, Colors.SteelBlue);
        var liveFriend = WorkPanelChecks.Friend("退场气泡好友", Colors.SeaGreen, Colors.Teal);
        var group = new GroupViewModel("合成内层滚动", "", [Colors.CadetBlue, Colors.SeaGreen], [historyFriend, liveFriend], new Channel());
        var store = group.DefaultTurnAnchorResolver;
        for (var i = 0; i < 45; i++)
            group.Append(new MessageItemViewModel(null, $"外列表填充 {i:00}", now.AddSeconds(i - 80)) { MessageId = Guid.NewGuid() });
        var prompt = new MessageItemViewModel(null, "历史气泡锚点", now.AddSeconds(2)) { MessageId = Guid.NewGuid() };
        group.Append(prompt);
        var historyAction = "history-" + Guid.NewGuid().ToString("N");
        for (var i = 0; i < 26; i++)
        {
            var reply = new MessageItemViewModel(historyFriend, $"历史轨迹 {i:00} 内容用于撑开横向轨迹条。", now.AddMilliseconds(2100 + i * 50))
            {
                MessageId = Guid.NewGuid()
            };
            group.Append(reply);
            store.SetMessageAttribution(null, reply.MessageId!.Value, historyFriend.MembershipId!.Value, historyFriend.AgentId!.Value,
                historyAction, prompt.MessageId, prompt.MessageId);
        }
        ReportFriend(historyFriend, historyAction, working: true, startedAt: now.AddSeconds(2));
        ReportFriend(liveFriend, action: null, working: true, startedAt: now.AddSeconds(2));

        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(view, 760, 860);
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var list = history.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();
            ChatScroll.ScrollToEnd(list);
            PumpFor(60);
            var historyBubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>()
                .FirstOrDefault(bubble => bubble.ActionId == historyAction);
            var liveBubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>()
                .FirstOrDefault(bubble => ReferenceEquals(bubble.Member, liveFriend));
            Assert(historyBubble is not null && liveBubble is not null, "synthetic history/live bubbles were not projected");
            var historyView = Descendants<FriendActivityBubbleView>(list)
                .FirstOrDefault(item => ReferenceEquals(item.DataContext, historyBubble));
            Assert(historyView is not null && Descendants<FriendActivityBubbleView>(list).Any(item => ReferenceEquals(item.DataContext, liveBubble)),
                "synthetic history/live bubbles were not realized");
            var historyViewport = historyView!.FindName("HistoryViewport") as ScrollViewer;
            Assert(historyViewport is not null && !ReferenceEquals(historyViewport, viewer)
                && historyViewport.ScrollableWidth > 20,
                $"synthetic inner history viewport is not scrollable (width={historyViewport?.ScrollableWidth:0.0})");
            var innerViewport = historyViewport!;
            Assert(viewer.VerticalOffset > 50, $"synthetic outer list did not scroll away from origin (offset={viewer.VerticalOffset:0.0})");

            ReportFriend(liveFriend, action: null, working: false, startedAt: null);
            Assert(GhostCount(list) > 0, "exiting live bubble did not create an outer ghost");
            var settleWatch = Stopwatch.StartNew();
            WaitForOuterViewportStable(list, viewer);
            settleWatch.Stop();
            Assert(GhostCount(list) > 0, "exit ghost disappeared before inner-scroll assertion");
            var initialDelta = ChatItemMotion.FirstGhostScrollDelta(list);
            Assert(initialDelta is not null, "new exit ghost did not expose an outer scroll delta");
            var before = initialDelta!.Value;
            var outerBefore = viewer.VerticalOffset;
            Assert(outerBefore > 50, $"synthetic outer list did not stay scrolled after row removal (offset={outerBefore:0.0})");
            var outerEventsDuringInner = 0;
            ScrollChangedEventHandler outerLog = (_, args) =>
            {
                if (ReferenceEquals(args.OriginalSource, viewer)) outerEventsDuringInner++;
            };
            viewer.ScrollChanged += outerLog;

            // Scrolling an inner activity trajectory raises a bubbling ScrollChanged with vertical offset 0;
            // it must not move the outer list's exit ghost.
            innerViewport.ScrollToHorizontalOffset(innerViewport.ScrollableWidth - 1);
            innerViewport.UpdateLayout();
            PumpFor(10);
            viewer.ScrollChanged -= outerLog;
            Assert(outerEventsDuringInner == 0, $"inner activity scroll raised {outerEventsDuringInner} outer viewport events");
            Assert(GhostCount(list) > 0, "exit ghost disappeared before inner-scroll assertion");
            Assert(Math.Abs(viewer.VerticalOffset - outerBefore) < 0.5,
                $"inner activity scroll unexpectedly moved the outer chat viewport (before={outerBefore:0.0}, after={viewer.VerticalOffset:0.0})");
            var afterInner = ChatItemMotion.FirstGhostScrollDelta(list);
            Assert(afterInner is not null && Math.Abs(afterInner.Value - before) < 0.01,
                $"inner activity scroll moved outer exit ghost delta from {before:0.0} to {afterInner:0.0}");
            Console.WriteLine($"INNER SCROLL CHECK: outer_settle_ms={settleWatch.Elapsed.TotalMilliseconds:0.0}, "
                + $"outer_events_during_inner={outerEventsDuringInner}, ghost_delta={before:0.0}->{afterInner:0.0}");

            // The chat list's own vertical viewport still updates the ghost offset.
            var outerScrollFrom = viewer.VerticalOffset;
            viewer.ScrollToVerticalOffset(Math.Max(0, outerScrollFrom - 30));
            list.UpdateLayout();
            PumpFor(15);
            if (GhostCount(list) > 0)
            {
                var outerDelta = ChatItemMotion.FirstGhostScrollDelta(list);
                var expected = before + (outerScrollFrom - viewer.VerticalOffset);
                Assert(outerDelta is not null && Math.Abs(outerDelta.Value - expected) < 1,
                    $"outer chat scroll did not track exit ghost delta (expected {expected:0.0}, actual {outerDelta:0.0})");
            }
            PumpFor(170);
            Assert(GhostCount(list) == 0, "exit ghost outlived its duration after inner scroll check");
        }
        finally
        {
            window.Close();
            Drain();
        }
    }

    private sealed class MotionProbe : IDisposable
    {
        public readonly List<(FrameworkElement Element, double Opacity, double TranslateY, TimeSpan Duration, bool Animated)> Starts = [];
        public readonly List<ListBox> GhostsCreated = [];
        public readonly List<(Adorner Ghost, bool HitTestVisible, bool Animated)> GhostsStarted = [];
        public readonly List<TimeSpan> Captures = [];

        public MotionProbe()
        {
            Motion.BubbleMotionStarted += OnBubbleMotionStarted;
            ChatItemMotion.ExitGhostCreated += OnGhostCreated;
            ChatItemMotion.ExitGhostStarted += OnGhostStarted;
            ChatItemMotion.ExitGhostCaptured += OnGhostCaptured;
        }

        public void Reset()
        {
            Starts.Clear();
            GhostsCreated.Clear();
            GhostsStarted.Clear();
            Captures.Clear();
        }

        public (FrameworkElement Element, double Opacity, double TranslateY, TimeSpan Duration, bool Animated)? FindStart(object item)
        {
            foreach (var start in Starts)
            {
                if (ReferenceEquals(start.Element.DataContext, item)) return start;
            }
            return null;
        }

        private void OnBubbleMotionStarted(UIElement element, TimeSpan duration)
        {
            if (element is not FrameworkElement framework) return;
            Starts.Add((framework, framework.Opacity, TranslateYOf(framework), duration, framework.HasAnimatedProperties));
        }

        private void OnGhostCreated(ListBox list) => GhostsCreated.Add(list);

        private void OnGhostStarted(Adorner ghost) =>
            GhostsStarted.Add((ghost, ghost.IsHitTestVisible, ghost.HasAnimatedProperties));

        private void OnGhostCaptured(ListBox list, TimeSpan elapsed) => Captures.Add(elapsed);

        public void Dispose()
        {
            Motion.BubbleMotionStarted -= OnBubbleMotionStarted;
            ChatItemMotion.ExitGhostCreated -= OnGhostCreated;
            ChatItemMotion.ExitGhostStarted -= OnGhostStarted;
            ChatItemMotion.ExitGhostCaptured -= OnGhostCaptured;
        }
    }

    private static double TranslateYOf(FrameworkElement element) => element.RenderTransform switch
    {
        TransformGroup { Children: [_, _, TranslateTransform translate] } => translate.Y,
        TranslateTransform single => single.Y,
        _ => 0
    };

    private static void AssertRest(FrameworkElement element, string what) =>
        Assert(!element.HasAnimatedProperties && Math.Abs(element.Opacity - 1) < 0.001 && Math.Abs(TranslateYOf(element)) < 0.001,
            $"{what} retained transition state (animated={element.HasAnimatedProperties}, opacity={element.Opacity:0.00}, ty={TranslateYOf(element):0.00})");

    private static List<Adorner> Ghosts(ListBox list) =>
        AdornerLayer.GetAdornerLayer(list)?.GetAdorners(list)?.Where(a => a.GetType().Name == "ExitGhostAdorner").Cast<Adorner>().ToList() ?? [];

    private static int GhostCount(ListBox list) => Ghosts(list).Count;

    private static Grid? Row(ListBox list, object item)
    {
        if (list.ItemContainerGenerator.ContainerFromItem(item) is not DependencyObject container) return null;
        return Descendants<Grid>(container).FirstOrDefault(g => g.Name == "Row");
    }

    private static TextBox FindComposer(ChatView view) => (TextBox)view.FindName("Composer");

    private static void ReportFriend(MemberViewModel friend, string? action, bool working, DateTimeOffset? startedAt)
    {
        friend.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = working ? ReceiverActivities.Responding : ReceiverActivities.Idle,
            ActiveTurn = action is null ? null : new ReceiverActiveTurn
            {
                ActionId = action,
                ExecutionId = Guid.NewGuid(),
                StartedAt = startedAt ?? DateTimeOffset.UtcNow
            },
            ReportedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, true, DateTimeOffset.UtcNow));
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
            Title = "Synthetic bubble transition check — no user data"
        };
        window.Show();
        PumpFor(20);
        return window;
    }

    private static void PumpUntil(Func<bool> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new InvalidOperationException("Timed out waiting for synthetic transition state.");
            PumpFor(20);
        }
    }

    private static void WaitForOuterViewportStable(ListBox list, ScrollViewer viewer, int timeoutMs = 1000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        var lastOffset = double.NaN;
        var lastExtent = double.NaN;
        var stableFrames = 0;
        while (Environment.TickCount64 < deadline)
        {
            PumpFor(16);
            list.UpdateLayout();
            var offset = viewer.VerticalOffset;
            var extent = viewer.ScrollableHeight;
            if (ChatScroll.IsFollowPending(list) || !viewer.IsMeasureValid || !viewer.IsArrangeValid
                || !ChatScroll.FollowsEnd(list))
            {
                stableFrames = 0;
                lastOffset = offset;
                lastExtent = extent;
                continue;
            }
            if (Math.Abs(offset - lastOffset) < 0.01 && Math.Abs(extent - lastExtent) < 0.01 && extent - offset <= 1)
            {
                if (++stableFrames >= 2) return;
            }
            else
            {
                stableFrames = 0;
            }
            lastOffset = offset;
            lastExtent = extent;
        }
        throw new InvalidOperationException(
            $"outer chat viewport did not settle (offset={viewer.VerticalOffset:0.0}, extent={viewer.ScrollableHeight:0.0}, "
            + $"followsEnd={ChatScroll.FollowsEnd(list)}, followPending={ChatScroll.IsFollowPending(list)})");
    }

    private static void PumpFor(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(milliseconds)
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T item) yield return item;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) =>
            Task.FromResult(new SendOutcome(SendState.Received));
    }
}
