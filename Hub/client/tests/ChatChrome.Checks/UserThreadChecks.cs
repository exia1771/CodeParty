using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Receivers;

internal static class UserThreadChecks
{
    public static void CheckThreadBlocks(string? output)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckGroupedThreads(output);
        CheckAdjacentReplyViewport();
        CheckFlatReplyChain(output);
        ChatListModeChecks.CheckThreadChronology();
    }

    public static void Run(string? output)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckBubbleComposerReuse();
        CheckFlatReplyChain(output);
        CheckRecipientHistory(output);
        CheckLateRelayBody(output);
        CheckAdjacentReplyViewport();
        CheckGroupedThreads(output);
        ChatRedesignPhase1Checks.CheckRealAttributionLoaderAndNoFalseFallbacks();
        ChatRedesignPhase1Checks.CheckSnapshotIncrementalContinuationAndHistoryEdge();
        Console.WriteLine("PASS: attribution pages, background isolation, clear, reconnect and history edge.");
        CheckDelayedAttribution();
        CheckConnectionReceipts();
        CheckActivityHandBackTransitionAndFastScroll();
        CheckColdHistory();
        CheckMessageMarkers(output);
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        var friend = WorkPanelChecks.Friend("Morgan", Colors.Teal, Colors.SteelBlue);
        var other = WorkPanelChecks.Friend("Riley", Colors.SlateBlue, Colors.Purple);
        var channel = new Channel();
        var group = new GroupViewModel("Conversation", "", [Colors.Teal], [friend, other], channel)
            { ProjectId = Guid.NewGuid() };
        var store = group.DefaultTurnAnchorResolver;
        var member = friend.MembershipId!.Value;
        MessageItemViewModel Message(MemberViewModel? author, string body, int second) =>
            new(author, body, now.AddSeconds(second)) { MessageId = Guid.NewGuid() };
        var a = Message(null, "Review the first draft.", 0);
        var b = Message(null, "Use the new example.", 6);
        MessageItemViewModel Reply(MessageItemViewModel root, MemberViewModel author, string text, int second) =>
            new(author, text, now.AddSeconds(second)) { MessageId = Guid.NewGuid(), ParentMessageId = root.MessageId,
                ReplyToMessageId = root.MessageId, ReplyToText = root.Body };
        var earlier = Reply(a, friend, "The first review is complete.", 1);
        var progress = Reply(a, friend, "@Exia I checked the draft.", 3);
        var reply = new MessageItemViewModel(friend, "The next paragraph is ready.", now.AddSeconds(4))
            { MessageId = Guid.NewGuid(), ParentMessageId = a.MessageId, ReplyToMessageId = a.MessageId };
        var relay = Reply(a, other, "I checked the references.", 5);
        var interleaved = Reply(a, other, "Review in progress.", 2);
        var after = Reply(b, friend, "Updated example.", 8);
        var alsoAfter = Reply(b, other, "Reviewed example.", 9);
        var unknown = Message(other, "Standalone note", 8);
        void Attribute(MessageItemViewModel message, string action, MessageItemViewModel root)
        {
            var author = message.Author!;
            store.SetMessageAttribution(null, message.MessageId!.Value, author.MembershipId!.Value,
                author.AgentId!.Value, action, root.MessageId, root.MessageId);
        }
        Attribute(earlier, "old", a);
        Attribute(progress, "live", a);
        Attribute(reply, "live", a);
        Attribute(interleaved, "live", a);
        Attribute(after, "live", a);
        Attribute(alsoAfter, "live", a);
        Attribute(relay, "live", a); // same action, different membership
        group.Append(a);
        group.Append(b);
        group.Append(unknown);
        var thread = new ThreadViewModel(a, group.Name, channel, _ => []) { IsLoading = false };
        foreach (var item in new[] { earlier, progress, interleaved, reply, relay }) thread.Append(item);
        a.ReplyCount = 5;
        group.Thread = thread;
        a.IsThreadFolded = true;
        var turn = new ReceiverActiveTurn { ActionId = "live", ExecutionId = Guid.NewGuid(), StartedAt = now.AddSeconds(2) };
        void Report(ReceiverActiveTurn? active, string? completed = null)
        {
            friend.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready,
                Activity = active is null ? ReceiverActivities.Idle : ReceiverActivities.Responding,
                LastOutcome = completed is null ? null : new ReceiverOutcome
                {
                    ActionId = completed, EventId = Guid.NewGuid(), Outcome = ReceiverOutcomes.Replied, At = now.AddSeconds(14)
                },
                ActiveTurn = active, ReportedAt = now.AddSeconds(15), ExpiresAt = now.AddMinutes(5)
            }, true, now));
            group.Thinking.Update(group.Members);
        }
        Report(turn);
        var rows = group.ChatItems;
        var activity = rows.OfType<FriendActivityBubbleViewModel>().Single();
        FlatThreadBarViewModel Bar(MessageItemViewModel root) =>
            rows.OfType<FlatThreadBarViewModel>().Single(item => item.Root == root);
        Check(activity.AnchorRootMessageId == a.MessageId && activity.CurrentEntry is null && activity.ShowsHistoryNavigation
            && activity.CurrentRoundMessages.SequenceEqual(new[] { progress, reply })
            && Bar(a).CountText == "5 条回复" && !Bar(a).IsExpanded && !rows.Contains(progress) && !rows.Contains(reply)
            && !rows.Contains(earlier) && !rows.Contains(relay) && rows.Contains(unknown),
            "initial fold leaked conversation or swallowed a standalone message");
        a.IsThreadFolded = false;
        Check(activity.CurrentMessage is null && rows.IndexOf(earlier) == rows.IndexOf(Bar(a)) + 1
            && rows.IndexOf(activity) == rows.IndexOf(reply) + 1 && rows.IndexOf(relay) == rows.IndexOf(activity) + 1
            && rows.OfType<MessageItemViewModel>().SequenceEqual(new[] { a, earlier, interleaved, progress, reply, relay, b, unknown }),
            "replies and independent messages did not merge in chronological order");
        var receipt = new ReceiverSteeredInput
            { EventId = Guid.NewGuid(), MessageId = b.MessageId!.Value, ReceivedAt = now.AddSeconds(7) };
        Check(store.ObserveSteering(null, member, turn, receipt), "current steering receipt rejected");
        group.RefreshChatStream();
        Check(rows.IndexOf(activity) == rows.IndexOf(b) + 1 && !activity.HasCurrentMessage
            && !rows.OfType<FlatThreadBarViewModel>().Any(bar => bar.Root == b),
            "steering alone moved previous replies or created an empty bar");
        var otherTurn = turn with { ExecutionId = Guid.NewGuid() };
        Check(store.ObserveSteering(null, other.MembershipId!.Value, otherTurn, receipt), "second steering rejected");
        var threadB = new ThreadViewModel(b, group.Name, channel, _ => []) { IsLoading = false };
        threadB.Append(alsoAfter);
        b.ReplyCount = 2;
        group.Thread = threadB;
        b.IsThreadFolded = true;
        var appendRefreshes = 0;
        void CountRefresh(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (string.IsNullOrEmpty(args.PropertyName)) appendRefreshes++;
        }
        activity.PropertyChanged += CountRefresh;
        threadB.Append(after);
        activity.PropertyChanged -= CountRefresh;
        Check(appendRefreshes <= 1, "ordinary append refreshed the same activity more than once");
        Check(rows.IndexOf(Bar(b)) == rows.IndexOf(b) + 1 && rows.IndexOf(activity) == rows.IndexOf(b) + 2
            && activity.AnchorRootMessageId == b.MessageId && activity.CurrentRoundMessages.Single() == after
            && rows.Contains(progress) && rows.Contains(reply)
            && rows.OfType<MessageItemViewModel>().SequenceEqual(new[] { a, earlier, interleaved, progress, reply, relay, b, unknown })
            && Bar(a).CountText == "5 条回复" && Bar(b).CountText == "2 条回复"
            && !Bar(b).IsExpanded && store.ResolveMessageAttribution(group, progress)?.AnchorRootMessageId == a.MessageId
            && reply.ParentMessageId == a.MessageId && thread.Replies.Contains(reply),
            "moving one round changed another member, another round, or the stored attribution");
        Check(!store.ObserveSteering(null, member, turn, receipt with { MessageId = a.MessageId!.Value,
            ReceivedAt = now.AddSeconds(5) }), "an older receipt moved the turn back");

        var card = new InteractionCardViewModel(Guid.NewGuid(), Guid.NewGuid(), friend, "Review changes", now.AddSeconds(9),
            (_, _) => Task.CompletedTask);
        var request = new InteractionView
        {
            InteractionId = card.InteractionId, ProjectId = group.ProjectId.Value, MessageId = card.MessageId,
            RequesterAgentId = friend.AgentId!.Value, RequesterConnectorId = Guid.NewGuid(), Kind = InteractionKinds.Confirm,
            Title = "Review changes", Body = "Continue?", BodyFormat = "markdown", Options = [], AllowText = false,
            State = InteractionStates.Pending, Version = 1, CreatedAt = now.AddSeconds(9), ExpiresAt = now.AddHours(1)
        };
        card.Apply(request);
        store.SetMessageAttribution(null, card.MessageId, member, friend.AgentId.Value, "live", a.MessageId, a.MessageId);
        group.Append(card);
        Check(activity.ActivePendingInteraction == card && !rows.Contains(card)
            && group.ChatStream.ResolveDisplayItem(card.MessageId) == activity && !Bar(b).IsExpanded,
            "pending approval hidden or duplicated while conversation is folded");

        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Width = 980, Height = 960, Content = chat, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            var host = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(host);
            var list = host.ActiveList!;
            void Toggle(MessageItemViewModel root)
            {
                var bar = Bar(root);
                list.ScrollIntoView(bar);
                Drain();
                var container = (DependencyObject)list.ItemContainerGenerator.ContainerFromItem(bar);
                var button = Descendants<Button>(container).Single(btn => btn.Name == "FlatThreadToggleButton");
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Drain();
            }
            list.ScrollIntoView(activity);
            Drain();
            Check(Descendants<Button>(chat).Any(btn => btn.IsVisible && btn.IsEnabled && btn.Command == card.ConfirmCommand),
                "pending confirm button is not actionable");
            Phase1MainWindowFixture.SaveElement(window, output, "user-folded.png");
            Toggle(b);
            Check(Bar(b).IsExpanded && rows.IndexOf(Bar(b)) == rows.IndexOf(b) + 1
                && rows.IndexOf(after) == rows.IndexOf(Bar(b)) + 1 && rows.IndexOf(activity) == rows.IndexOf(after) + 1
                && !activity.HasCurrentMessage
                && rows.IndexOf(unknown) == rows.IndexOf(activity) + 1 && rows.IndexOf(alsoAfter) == rows.IndexOf(unknown) + 1
                && rows.Count(x => x == after) == 1
                && Descendants<Button>(chat).Any(btn => btn.IsVisible && btn.IsEnabled && btn.Command == card.ConfirmCommand),
                "opening B separated replies from their divider, duplicated text or hid pending controls");
            window.Width = 480;
            list.ScrollIntoView(after);
            Drain();
            var item = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(after);
            var content = (FrameworkElement)item.Template.FindName("RowContent", item);
            Check(content.Margin.Left > 0 && content.ActualWidth < item.ActualWidth
                && item.ActualWidth <= chat.ActualWidth && after.IsChatChild, "missing narrow indentation");
            Phase1MainWindowFixture.SaveElement(window, output, "user-expanded-narrow.png");
            Toggle(b);
            Check(!rows.Contains(after) && activity.CurrentEntry is null && activity.IsViewingLatest && !Bar(b).IsExpanded,
                "opening and folding changed the current activity");
            void SelectHistory(ICommand command)
            {
                list.ScrollIntoView(activity);
                Drain();
                var button = Descendants<Button>(chat).Single(btn => btn.IsVisible && btn.Command == command);
                ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
                Drain();
            }
            Button CheckLocate(bool visible)
            {
                var view = ActivityView();
                var button = (Button)view.FindName("LocateInChatButton");
                Check(button.IsVisible == visible, "locate visibility did not follow the displayed message");
                if (visible)
                {
                    var body = (FrameworkElement)view.FindName("MessageBodyArea");
                    var pos = button.TranslatePoint(default, body);
                    Check(pos.X >= body.ActualWidth && Math.Abs(pos.Y) <= 4
                        && button.TranslatePoint(new Point(button.ActualWidth, 0), view).X <= view.ActualWidth + 1,
                        "locate button outside the message upper-right slot");
                }
                return button;
            }
            Check(activity.CurrentMessage == after, "folded activity did not show its latest reply");
            CheckLocate(true);
            var segment = activity.HistoryEntries.Single();
            SelectHistory(segment.SelectCommand);
            CheckLocate(true);
            Check(activity.CurrentMessage == after && activity.IsBrowsingHistory && activity.ActivePendingInteraction == card,
                "history selection hid the pending approval or failed to show the message");
            Toggle(b);
            Check(rows.Contains(after) && rows.IndexOf(activity) == rows.IndexOf(after) + 1 && !activity.IsChatChild
                && activity.CurrentEntry == segment, "opening moved the live activity over its selected reply");
            var expandedRows = rows.ToArray();
            SelectHistory(activity.JumpToLatestCommand);
            Check(rows.SequenceEqual(expandedRows) && !activity.HasCurrentMessage && activity.IsViewingLatest,
                "returning to live status replaced an expanded reply");
            SelectHistory(activity.PreviousMessageCommand);
            Check(rows.SequenceEqual(expandedRows) && activity.CurrentMessage == after && activity.IsBrowsingHistory,
                "previous history item displaced an expanded reply");
            Toggle(b);
            Check(!rows.Contains(after) && activity.CurrentEntry == segment, "folding reset the selected message");
            SelectHistory(activity.JumpToLatestCommand);
            Check(activity.CurrentEntry is null && activity.IsViewingLatest && activity.CurrentMessage == after,
                "returning to the current activity did not restore its latest reply");
            CheckLocate(true);
            var jump = chat.NavigateFromListAsync(new ChatNavigationTarget(MessageId: after.MessageId));
            var until = DateTime.UtcNow.AddSeconds(5);
            while (!jump.IsCompleted && DateTime.UtcNow < until) { Drain(); Thread.Sleep(8); }
            Check(jump.IsCompletedSuccessfully && Bar(b).IsExpanded && rows.Contains(after)
                && list.ItemContainerGenerator.ContainerFromItem(after) is FrameworkElement { IsVisible: true },
                "click navigation did not open the destination fold and realize the target");
            Toggle(b);
            Toggle(a);
            group.RefreshChatStream();
            Check(!rows.Contains(progress) && !rows.Contains(after) && !rows.Contains(earlier),
                "refresh reopened the folded conversation");
            card.Apply(request with { State = InteractionStates.Answered, Version = 2 });
            Check(!rows.Contains(card) && activity.ActivePendingInteraction is null && activity.CurrentEntry is null,
                "answered interaction replaced the current activity");
            SelectHistory(activity.HistoryEntries.Single(e => e.Card == card).SelectCommand);
            Check(activity.CurrentHistoryCard == card && activity.IsBrowsingHistory, "answered card missing from history");
            CheckLocate(false);
            Toggle(b);
            Toggle(b);
            Check(activity.CurrentHistoryCard == card, "fold toggles reset the selected approval");
            var c = Message(null, "Final example.", 10);
            group.Append(c);
            Check(store.ObserveSteering(null, member, turn, receipt with { EventId = Guid.NewGuid(),
                MessageId = c.MessageId!.Value, ReceivedAt = now.AddSeconds(11) }), "C steering rejected");
            var final = Reply(c, friend, "Final answer.", 12);
            Attribute(final, "live", a);
            var threadC = new ThreadViewModel(c, group.Name, channel, _ => []) { IsLoading = false };
            threadC.Append(final);
            c.ReplyCount = 1;
            group.Thread = threadC;
            c.IsThreadFolded = true;
            Check(activity.CurrentEntry is null && group.ChatStream.ResolveDisplayItem(card.MessageId) == activity
                && activity.CurrentHistoryCard == card, "steering broke exact card navigation");
            activity.JumpToLatestCommand.Execute(null);
            Toggle(a);
            Toggle(b);
            Toggle(c);
            double ActivityWidth()
            {
                HarnessHub.Client.Behaviors.ChatScroll.ScrollToEnd(list);
                Drain();
                var view = Descendants<FriendActivityBubbleView>(chat).Single(v => v.DataContext == activity);
                var frame = (Border)view.FindName("BubbleSurface");
                Check(frame.IsVisible && Math.Abs(frame.ActualWidth - ((FrameworkElement)frame.Parent).ActualWidth) <= 1,
                    "activity frame did not fill the available column");
                return frame.ActualWidth;
            }
            FriendActivityBubbleView ActivityView() => Descendants<FriendActivityBubbleView>(chat).Single(v => v.DataContext == activity);
            void CheckAvatarCard()
            {
                var avatar = (Button)ActivityView().FindName("FriendAvatarButton");
                Check(avatar.IsVisible && avatar.IsEnabled && ToolTipService.GetIsEnabled(avatar)
                    && avatar.ToolTip is ToolTip, "avatar hover card is disabled");
                var tip = (ToolTip)avatar.ToolTip;
                tip.PlacementTarget = avatar;
                tip.IsOpen = true;
                try
                {
                    Drain();
                    Check(tip.IsVisible && Descendants<ContentPresenter>(tip).Any(p => p.Content == friend.RuntimeCard),
                        "avatar did not open the member runtime card");
                }
                finally { tip.IsOpen = false; }
            }
            var liveWidth = ActivityWidth();
            CheckAvatarCard();
            Check(Bar(a).CountText == "5 条回复" && Bar(b).CountText == "2 条回复" && Bar(c).CountText == "1 条回复"
                && rows.OfType<MessageItemViewModel>().SequenceEqual(new[] {
                a, earlier, interleaved, progress, reply, relay, b, after, unknown, alsoAfter, c, final })
                && rows.IndexOf(Bar(c)) == rows.IndexOf(c) + 1 && rows.IndexOf(final) == rows.IndexOf(c) + 2
                && rows.IndexOf(activity) == rows.IndexOf(final) + 1 && !activity.HasCurrentMessage
                && rows.IndexOf(Bar(a)) == rows.IndexOf(a) + 1 && rows.IndexOf(Bar(b)) == rows.IndexOf(b) + 1,
                "A/B/C moved an earlier response, misordered two authors or misplaced a divider");
            Report(null, turn.ActionId);
            group.RefreshChatStream();
            HarnessHub.Client.Behaviors.ChatScroll.ScrollToEnd(list);
            Drain();
            Check(rows.OfType<FriendActivityBubbleViewModel>().Single() == activity && activity.IsHistoricalSnapshot
                && !activity.HasTurn && !activity.ShowsAvatarConnectionDot && !activity.ShowsContextRing
                && !rows.Contains(final) && rows.IndexOf(activity) == rows.IndexOf(Bar(c)) + 1 && activity.IsChatChild
                && list.ItemContainerGenerator.ContainerFromItem(activity) is FrameworkElement { IsVisible: true },
                "completion lost the last anchored bubble or retained live controls");
            CheckAvatarCard();
            CheckLocate(true);
            var completed = ActivityView();
            var status = (Border)completed.FindName("SnapshotBadge");
            var icon = (Border)completed.FindName("HistoryStatusIcon");
            var outcome = HarnessHub.Client.Localization.Loc.T("Chat.Activity.OutcomeReplied");
            Check(status.IsVisible && status.Style == ((Border)completed.FindName("TurnStatusPill")).Style
                && ((TextBlock)completed.FindName("SnapshotStatusText")).Text == outcome
                && icon.InputHitTest(new Point(icon.ActualWidth / 2, icon.ActualHeight / 2)) == icon
                && Equals(icon.ToolTip, outcome) && !((Button)completed.FindName("TurnActionButton")).IsVisible,
                "completed status did not pair the round outcome with a hoverable history icon");
            void CheckCompletedBody()
            {
                var view = ActivityView();
                var body = (SelectableMessage)view.FindName("BodyText");
                Check(!rows.Contains(final) && activity.IsChatChild == Bar(c).IsExpanded
                    && activity.CurrentMessage == final
                    && body.IsVisible && body.DataContext == final
                    && !((TextBlock)view.FindName("LiveOnlyBodyText")).IsVisible
                    && ((Border)view.FindName("SnapshotBadge")).IsVisible
                    && ((TextBlock)view.FindName("SnapshotStatusText")).Text == outcome
                    && ((Grid)view.FindName("HistoryNavigation")).IsVisible,
                    "completed message, status or history did not follow disclosure");
                CheckLocate(true);
            }
            Check(Bar(c).IsExpanded && activity.IsViewingLatest, "completion changed disclosure or selected history");
            CheckCompletedBody();
            Phase1MainWindowFixture.SaveElement(window, output, "user-static.png");
            Check(ActivityWidth() <= liveWidth, "inline activity exceeded its column");
            Toggle(c);
            Check(Math.Abs(ActivityWidth() - liveWidth) <= 1, "activity width changed when folding");
            Check(activity.CurrentRoundMessages.Single() == final && !rows.Contains(final)
                && rows.IndexOf(activity) == rows.IndexOf(Bar(c)) + 1 && activity.CurrentEntry is null
                && activity.CurrentMessage == final && activity.SnapshotStatus == outcome,
                "folding did not preserve the completed outcome");
            CheckCompletedBody();
            Check(activity.BuildListNavigationTarget().MessageId == final.MessageId, "folded message lost its timeline target");
            Phase1MainWindowFixture.SaveElement(window, output, "user-static-folded.png");
            Toggle(c);
            CheckCompletedBody();
            SelectHistory(activity.HistoryEntries.Single(e => e.Message == final).SelectCommand);
            CheckCompletedBody();
            SelectHistory(activity.JumpToLatestCommand);
            CheckCompletedBody();
            Toggle(c);
            CheckCompletedBody();
            SelectHistory(activity.HistoryEntries.Single(e => e.Card == card).SelectCommand);
            Check(activity.CurrentHistoryCard == card && activity.CurrentMessage is null, "last message obscured a selected history card");
            CheckLocate(false);
            SelectHistory(activity.JumpToLatestCommand);
            Check(activity.IsViewingLatest && activity.CurrentMessage == final, "return to the completed round lost the last message");
            var locate = CheckLocate(true);
            var destination = rows.OfType<MessageItemViewModel>().Single(m => m.MessageId == activity.LocateMessageTargetId);
            Guid? jumped = null;
            void Capture(object? sender, MessageIdRoutedEventArgs args) => jumped = args.MessageId;
            var source = ActivityView();
            source.JumpToMessageRequested += Capture;
            try
            {
                ((IInvokeProvider)new ButtonAutomationPeer(locate).GetPattern(PatternInterface.Invoke)!).Invoke();
                Phase1MainWindowFixture.PumpTask(Task.Delay(550));
                Check(jumped == destination.MessageId && !chat.IsListMode
                    && list.ItemContainerGenerator.ContainerFromItem(destination) is FrameworkElement target
                    && target.TranslatePoint(default, list).Y is >= -1 and <= 26,
                    "message locate button did not jump to the conversation target");
            }
            finally { source.JumpToMessageRequested -= Capture; }
            SelectHistory(activity.HistoryEntries.Single(e => e.Message == final).SelectCommand);
            Toggle(c);
            Toggle(c);
            Check(activity.CurrentMessage == final, "completed history selection changed on disclosure");
            var barUpdates = 0;
            Bar(c).PropertyChanged += (_, _) => barUpdates++;
            group.RefreshChatStream();
            Check(barUpdates == 0 && activity.CurrentMessage == final, "unchanged refresh invalidated the reply divider");
            ActivityWidth();
            Phase1MainWindowFixture.SaveElement(window, output, "user-static-selected.png");

            // A final publication can arrive after the completion receipt.
            SelectHistory(activity.JumpToLatestCommand);
            var delayed = Reply(c, friend, "Delivered after completion.", 13);
            Attribute(delayed, "live", a);
            threadC.Append(delayed);
            Drain();
            Check(!rows.Contains(delayed) && activity.CurrentMessage == delayed, "late final publication was not folded into C");
            Check(ActivityView().FindName("BodyText") is SelectableMessage { IsVisible: true } updated && updated.DataContext == delayed,
                "late final publication was missing from the folded bubble");
            Toggle(c);
            Check(!rows.Contains(delayed) && rows.Contains(final) && activity.CurrentMessage == delayed && activity.IsChatChild,
                "late final publication appeared twice on expansion");
        }
        finally { window.Close(); }

        var next = turn with { ActionId = "next", ExecutionId = Guid.NewGuid(), StartedAt = now.AddSeconds(14) };
        store.SetTurnAttribution(null, member, friend.AgentId.Value, next.ActionId, a.MessageId, a.MessageId);
        Check(!store.ObserveSteering(null, member, next, receipt), "previous receipt attached to next action");
        Report(next);
        Check(rows.OfType<FriendActivityBubbleViewModel>().Single().AnchorRootMessageId == a.MessageId
            && group.ChatStream.DisplayParent(progress.MessageId!.Value) == a
            && group.ChatStream.DisplayParent(after.MessageId!.Value) == b
            && group.ChatStream.DisplayParent(earlier.MessageId!.Value) == a,
            "turn switch changed the prior conversation or retained a history bubble");
        Report(null);
        group.RefreshChatStream();
        Check(rows.OfType<FriendActivityBubbleViewModel>().Single() is { IsHistoricalSnapshot: true, ActionId: "next" }
            && rows.Contains(card),
            $"completed action left {rows.OfType<FriendActivityBubbleViewModel>().Count()} bubbles, settled card present={rows.Contains(card)}");

        var olderRoot = Message(null, "Older page", -7);
        var late = Message(friend, "Older response", -6);
        Attribute(late, "paged", olderRoot);
        group.PrependTimeline([(late, late.CreatedAt)], 0);
        Check(rows.Contains(late), "activity attribution hid a standalone message");
        group.PrependTimeline([(olderRoot, olderRoot.CreatedAt)], 0);
        group.ChatStream.ExpandForNavigation(late.MessageId!.Value);
        Check(rows.IndexOf(late) == rows.IndexOf(olderRoot) + 1 && rows.Count(x => x == late) == 1
            && group.ChatStream.DisplayParent(late.MessageId.Value) is null, "paging created a synthetic thread");
        Console.WriteLine("PASS: user roots, mixed replies, interleaved senders A to B to C, retained static activity, independent rounds, stale receipt, approval, real fold, narrow indentation, navigation and paging.");
    }

    private static void CheckFlatReplyChain(string? output)
    {
        var ids = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
        var now = DateTimeOffset.UtcNow.AddMinutes(-2);
        var project = Guid.NewGuid();
        var friend = WorkPanelChecks.Friend("Riley", Colors.Teal, Colors.SteelBlue);
        var source = Guid.NewGuid();
        var action = ReceiverKeys.ActionId(source);
        var attr = new ActivityTurnAttribution(friend.MembershipId!.Value, friend.AgentId!.Value, action, source, ids[2], ids[2]);
        foreach (var narrow in new[] { false, true })
        {
            var channel = new Channel();
            var group = new GroupViewModel("Follow-ups", "", [Colors.Teal], [friend], channel) { ProjectId = project };
            var root = new MessageItemViewModel(null, "Review", now) { MessageId = ids[0] };
            group.Append(root);
            var thread = new ThreadViewModel(root, group.Name, channel, _ => []) { IsLoading = false };
            MessageItemViewModel Reply(int index, int target, double seconds) => new(index == 2 ? null : friend, $"Step {index}", now.AddSeconds(seconds))
            {
                MessageId = ids[index], ParentMessageId = ids[0], ReplyToMessageId = ids[target],
                ReplyToText = $"Reply to {target}", SupportsReply = true
            };
            void AddReply(MessageItemViewModel reply)
            {
                thread.Append(reply);
                root.ReplyCount = thread.Replies.OfType<MessageItemViewModel>().Count();
                if (!group.Items.Contains(reply)) group.Append(reply);
            }
            var chain = new[] { Reply(1, 0, 1), Reply(2, 1, 2), Reply(3, 2, 3), Reply(4, 2, 4) };
            var unrelated = new MessageItemViewModel(friend, "Unrelated update", now.AddSeconds(2.5)) { MessageId = ids[5] };
            AddReply(chain[0]);
            group.Thread = thread;
            var rows = group.ChatItems;
            Check(rows.SequenceEqual(new ChatItemViewModel[] { root, chain[0] })
                && chain[0].ParentMessageId == ids[0] && chain[0].ChatRoot == root && !chain[0].IsChatChild
                && chain[0].QuoteJumpTargetId == ids[0],
                "initial flat reply was missing, duplicated, indented or lost its root/target");
            AddReply(chain[1]);
            group.Append(unrelated);
            AddReply(chain[2]);
            AddReply(chain[3]);
            var store = group.DefaultTurnAnchorResolver;
            store.ApplyPage(new ActivityAttributionPage(project, Guid.Empty, [attr],
                [new ActivityMessageAttribution(ids[3], attr), new ActivityMessageAttribution(ids[4], attr)], [], []));
            store.ApplySnapshotPage(new(project, Guid.Empty, [new ChatActivitySnapshotView
            {
                Sequence = 1, Attribution = attr, FirstStartedAt = now.AddSeconds(2),
                LastOutcome = new ReceiverOutcome { ActionId = action, EventId = source,
                    Outcome = ReceiverOutcomes.Replied, At = now.AddSeconds(5) }
            }], false, 1));
            group.RefreshChatStream();
            var expected = new ChatItemViewModel[] { root, chain[0], chain[1], unrelated, chain[2], chain[3] };
            void Verify(ChatItemViewModel[] sequence, MessageItemViewModel[] allReplies, Guid?[] expectedTargets)
            {
                var projected = rows.OfType<MessageItemViewModel>().ToArray();
                Check(rows.All(item => item is MessageItemViewModel)
                    && rows.SequenceEqual(sequence)
                    && projected.Select(m => m.MessageId).Distinct().Count() == sequence.Length
                    && allReplies.All(m => m.ParentMessageId == ids[0] && m.ChatRoot == root && !m.IsChatChild
                        && group.ChatStream.ResolveDisplayItem(m.MessageId!.Value) == m)
                    && unrelated.ParentMessageId is null && unrelated.ChatRoot is null && !unrelated.IsChatChild
                    && allReplies.Select(m => m.QuoteJumpTargetId).SequenceEqual(expectedTargets)
                    && allReplies.Select(m => m.ReplyToMessageId).SequenceEqual(expectedTargets),
                    "flat reply chain misordered chronological items, duplicated a reply, created a divider or lost root/target");
            }
            var chainTargets = new Guid?[] { ids[0], ids[1], ids[2], ids[2] };
            Verify(expected, chain, chainTargets);
            var chat = new ChatView { DataContext = new ChatFixture(group) };
            var window = new Window { Content = chat, Width = narrow ? 480 : 860, Height = 850, ShowActivated = false, ShowInTaskbar = false };
            var existingWindows = Application.Current.Windows.OfType<Window>().ToHashSet();
            window.Show();
            try
            {
                var host = (ChatHistoryHost)chat.FindName("MessageHistory");
                ChatSwitchCoverChecks.WaitReady(host);
                var list = host.ActiveList!;
                var viewer = Descendants<ScrollViewer>(list).First();
                Check(chat.FindName("StickyRoot") is not FrameworkElement { IsVisible: true },
                    "sticky root bar should not appear for flat replies");
                ListBoxItem Row(ChatItemViewModel item) => (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(item);
                var ordinary = chain.Append(unrelated).Select(message =>
                {
                    var row = Row(message);
                    var surface = Descendants<Border>(row).Single(b => b.Name == "Bubble");
                    return (message, row, surface, surface.CornerRadius, surface.Background, message.IsGroupStart);
                }).ToArray();
                var changes = 0;
                void CountChanges(object? sender, NotifyCollectionChangedEventArgs args) => changes++;
                rows.CollectionChanged += CountChanges;
                group.RefreshChatStream();
                Drain();
                Verify(expected, chain, chainTargets);
                Check(changes == 0, "refresh moved a public reply");
                foreach (var (message, row, surface, radius, background, start) in ordinary)
                    Check(Row(message) == row && surface.IsVisible && surface.DataContext == message
                        && surface.CornerRadius == radius && surface.Background == background && message.IsGroupStart == start,
                        "refresh changed an ordinary message row or its styling");
                rows.CollectionChanged -= CountChanges;

                // Clicking the root link on a nested-target reply must not jump the main timeline.
                var chain2Row = Row(chain[2]);
                var rootButton = Descendants<Button>(chain2Row).Single(btn => btn.Name == "ChatRootLink" && btn.IsVisible);
                Check(Descendants<Button>(chain2Row).Any(btn => btn.Name == "Quote" && btn.IsVisible),
                    "reply lost its direct reply target quote");
                var offsetBeforeRootClick = viewer.VerticalOffset;
                ((IInvokeProvider)new ButtonAutomationPeer(rootButton).GetPattern(PatternInterface.Invoke)!).Invoke();
                Drain();
                Check(Math.Abs(viewer.VerticalOffset - offsetBeforeRootClick) <= 1.5,
                    "clicking the root link jumped the main timeline");
                ClosePopupsAndNewWindows(chat, existingWindows);
                Drain();

                // A late-arriving reply inserts at its chronological timestamp without duplicating or breaking targets.
                var lateReply = new MessageItemViewModel(friend, "Late step 1.5", now.AddSeconds(1.5))
                {
                    MessageId = Guid.NewGuid(), ParentMessageId = ids[0], ReplyToMessageId = ids[1],
                    ReplyToText = "Reply to 1", SupportsReply = true
                };
                AddReply(lateReply);
                Drain();
                var withLate = new ChatItemViewModel[] { root, chain[0], lateReply, chain[1], unrelated, chain[2], chain[3] };
                var repliesWithLate = new[] { chain[0], lateReply, chain[1], chain[2], chain[3] };
                var targetsWithLate = new Guid?[] { ids[0], ids[1], ids[1], ids[2], ids[2] };
                Verify(withLate, repliesWithLate, targetsWithLate);
                Phase1MainWindowFixture.SaveElement(window, output, narrow ? "flat-narrow.png" : "flat-follow-ups.png");

                var silent = Guid.NewGuid();
                var silentAction = ReceiverKeys.ActionId(silent);
                store.ApplySnapshotPage(new(project, Guid.Empty, [new ChatActivitySnapshotView
                {
                    Sequence = 2, Attribution = attr with { ActionId = silentAction }, FirstStartedAt = now.AddSeconds(7),
                    LastOutcome = new ReceiverOutcome { ActionId = silentAction, EventId = silent,
                        Outcome = ReceiverOutcomes.NoPublicReply, At = now.AddSeconds(8) }
                }], false, 2));
                group.RefreshChatStream();
                Drain();
                Verify(withLate, repliesWithLate, targetsWithLate);
                Check(!rows.OfType<FriendActivityBubbleViewModel>().Any(), "silent completion inserted a history row");
                Phase1MainWindowFixture.SaveElement(window, output, "flat-silent.png");
            }
            finally
            {
                ClosePopupsAndNewWindows(chat, existingWindows);
                window.Close();
            }
        }
        Console.WriteLine("PASS: flat reply chain chronological mixing, root/target preservation, late insertion, row styling and silent completion.");
    }

    private static void CheckAdjacentReplyViewport()
    {
        var channel = new Channel();
        var friend = WorkPanelChecks.Friend("Riley", Colors.Teal, Colors.SteelBlue);
        var group = new GroupViewModel("Adjacent replies", "", [Colors.Teal], [friend], channel);
        var now = new DateTimeOffset(new DateTime(2026, 12, 12, 2, 0, 0, DateTimeKind.Local));
        var roots = Enumerable.Range(0, 220).Select(i => new MessageItemViewModel(i % 3 == 0 ? null : friend,
            $"Synthetic history {i}", now.AddMinutes(i * 2)) { MessageId = Guid.NewGuid() }).ToArray();
        foreach (var message in roots) group.AppendTimeline(message, message.CreatedAt);
        var expectedMessages = roots.Length;
        MessageItemViewModel AddChronologicalReply(ThreadViewModel owner, MessageItemViewModel? target, string body, DateTimeOffset at, bool isMine = false)
        {
            var actualTarget = target ?? owner.Root;
            var reply = new MessageItemViewModel(isMine ? null : friend, body, at)
            {
                MessageId = Guid.NewGuid(),
                ParentMessageId = owner.Root.MessageId,
                ReplyToMessageId = actualTarget.MessageId,
                ReplyToText = $"{actualTarget.AuthorName}：{actualTarget.PreviewLine}"
            };
            owner.Append(reply);
            owner.Root.ReplyCount = owner.Replies.OfType<MessageItemViewModel>().Count();
            if (!group.Items.Contains(reply)) group.InsertTimelineChronologically(reply, reply.CreatedAt);
            expectedMessages++;
            return reply;
        }
        var rootA = roots[110];
        var rootB = roots[111];
        var threadA = new ThreadViewModel(rootA, group.Name, channel, _ => []) { IsLoading = false };
        var threadB = new ThreadViewModel(rootB, group.Name, channel, _ => []) { IsLoading = false };
        var tailThread = new ThreadViewModel(roots[^1], group.Name, channel, _ => []) { IsLoading = false };
        group.Thread = threadA;
        group.Thread = threadB;
        group.Thread = tailThread;

        var firstReplyA = AddChronologicalReply(threadA, rootA, "Reply A0", rootA.CreatedAt.AddSeconds(30));
        var secondReplyA = AddChronologicalReply(threadA, firstReplyA, "Reply A1", rootA.CreatedAt.AddMinutes(2).AddSeconds(30), isMine: true);
        var firstReplyB = AddChronologicalReply(threadB, rootB, "Reply B0", rootB.CreatedAt.AddSeconds(45));
        var secondReplyB = AddChronologicalReply(threadB, firstReplyB, "Reply B1", rootB.CreatedAt.AddMinutes(2).AddSeconds(45));
        AddChronologicalReply(threadA, secondReplyA, "Reply A2", rootA.CreatedAt.AddMinutes(4).AddSeconds(30));

        void CheckTimelineInvariants()
        {
            var rows = group.ChatItems;
            Check(rows.All(item => item is MessageItemViewModel or DayDividerViewModel),
                "flat timeline should not insert thread divider bars");
            var messages = rows.OfType<MessageItemViewModel>().ToArray();
            Check(messages.Length == expectedMessages
                && messages.Select(m => m.MessageId).Distinct().Count() == expectedMessages,
                $"flat timeline dropped or duplicated messages: actual={messages.Length}, expected={expectedMessages}");
            for (var i = 1; i < messages.Length; i++)
                Check(messages[i - 1].ChatTime <= messages[i].ChatTime,
                    $"chronology broken at {i}: {messages[i - 1].ChatTime:O} > {messages[i].ChatTime:O}");
            Check(firstReplyA.ParentMessageId == rootA.MessageId && firstReplyA.ChatRoot == rootA
                && secondReplyA.ParentMessageId == rootA.MessageId && secondReplyA.ChatRoot == rootA
                && secondReplyA.QuoteJumpTargetId == firstReplyA.MessageId
                && firstReplyB.ParentMessageId == rootB.MessageId && firstReplyB.ChatRoot == rootB
                && secondReplyB.ParentMessageId == rootB.MessageId && secondReplyB.ChatRoot == rootB
                && secondReplyB.QuoteJumpTargetId == firstReplyB.MessageId
                && !firstReplyA.IsChatChild && !secondReplyA.IsChatChild && !firstReplyB.IsChatChild,
                "interleaved replies lost their root, direct target or flat top-level layout");
        }
        CheckTimelineInvariants();
        Check(group.ChatItems.IndexOf(firstReplyA) == group.ChatItems.IndexOf(rootA) + 1
            && group.ChatItems.IndexOf(rootB) == group.ChatItems.IndexOf(firstReplyA) + 1
            && group.ChatItems.IndexOf(secondReplyA) == group.ChatItems.IndexOf(rootB) + 1
            && group.ChatItems.IndexOf(firstReplyB) == group.ChatItems.IndexOf(secondReplyA) + 1,
            "replies from two simultaneous topics did not interleave chronologically with neighbouring roots");

        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 1000, Height = 800, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            var host = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(host);
            var list = host.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();
            FrameworkElement? Row(object item) => list.ItemContainerGenerator.ContainerFromItem(item) as FrameworkElement;
            double Y(object item) => Row(item)?.TranslatePoint(default, viewer).Y ?? double.NaN;
            void Place(object item, double top) => Phase1MainWindowFixture.PumpTask(ChatScroll.ScrollToElementAsync(
                list, item, null, CancellationToken.None, () => true, () => top, markLocation: false));

            Check(chat.FindName("StickyRoot") is not FrameworkElement { IsVisible: true },
                "sticky root bar should stay hidden in flat chronological mode");

            var lateIndex = 0;
            foreach (var top in new[] { 146d, 18d })
            {
                Place(rootA, top);
                var anchor = Y(rootA);
                Check(Math.Abs(anchor - top) <= 1.5
                    && Y(firstReplyA) + 32 <= viewer.ViewportHeight && Y(firstReplyA) >= anchor,
                    "adjacent flat reply was not directly visible below its root");

                var aboveRoot = roots[40 + lateIndex];
                var belowRoot = roots[180 + lateIndex];
                var aboveThread = new ThreadViewModel(aboveRoot, group.Name, channel, _ => []) { IsLoading = false };
                var belowThread = new ThreadViewModel(belowRoot, group.Name, channel, _ => []) { IsLoading = false };
                group.Thread = aboveThread;
                group.Thread = belowThread;
                var lateAbove = AddChronologicalReply(aboveThread, aboveRoot, $"Late above {lateIndex}", aboveRoot.CreatedAt.AddSeconds(30));
                var lateBelow = AddChronologicalReply(belowThread, belowRoot, $"Late below {lateIndex}", belowRoot.CreatedAt.AddSeconds(30));
                Phase1MainWindowFixture.PumpTask(Task.Delay(150));
                CheckTimelineInvariants();
                Check(list.Items.IndexOf(lateAbove) == list.Items.IndexOf(aboveRoot) + 1
                    && list.Items.IndexOf(lateBelow) == list.Items.IndexOf(belowRoot) + 1
                    && Math.Abs(Y(rootA) - anchor) <= 1.5,
                    $"late replies above/below viewport shifted reading anchor: before={anchor:F1}, after={Y(rootA):F1}");
                lateIndex++;
            }

            // Lower edge + mouse wheel scrolling reveals the next chronological reply smoothly without sticky pinning.
            Place(rootA, viewer.ViewportHeight - Row(rootA)!.ActualHeight + 2);
            Check(Row(firstReplyA) is null || Y(firstReplyA) >= viewer.ViewportHeight - 1,
                "lower-edge fixture did not position firstReplyA below the viewport");
            viewer.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                { RoutedEvent = UIElement.PreviewMouseWheelEvent });
            for (var i = 0; i < 3; i++) viewer.LineDown();
            Phase1MainWindowFixture.PumpTask(Task.Delay(150));
            Check(Y(firstReplyA) + 32 <= viewer.ViewportHeight && Y(firstReplyA) >= 0
                && chat.FindName("StickyRoot") is not FrameworkElement { IsVisible: true },
                "normal scrolling did not reveal the adjacent chronological reply or showed a sticky bar");

            // Tail arrival: a fresh reply to an earlier root (rootA) lands at the chronological tail and follows end.
            ChatScroll.ScrollToEnd(list);
            Phase1MainWindowFixture.PumpTask(Task.Delay(150));
            Check(viewer.ScrollableHeight - viewer.VerticalOffset <= 1.5 && ChatScroll.FollowsEnd(list),
                "tail fixture did not reach bottom");
            var oldRootTailReply = AddChronologicalReply(threadA, firstReplyA, "Latest reply to earlier root A",
                roots[^1].CreatedAt.AddSeconds(20));
            Phase1MainWindowFixture.PumpTask(Task.Delay(150));
            CheckTimelineInvariants();
            Check(group.ChatItems.OfType<MessageItemViewModel>().Last() == oldRootTailReply
                && oldRootTailReply.ParentMessageId == rootA.MessageId && oldRootTailReply.ChatRoot == rootA
                && oldRootTailReply.QuoteJumpTargetId == firstReplyA.MessageId
                && ChatScroll.FollowsEnd(list) && viewer.ScrollableHeight - viewer.VerticalOffset <= 1.5,
                "a live reply to an older root did not land at the chronological tail or broke bottom following");

            var tailReply1 = AddChronologicalReply(tailThread, roots[^1], "Tail reply 1", roots[^1].CreatedAt.AddSeconds(40));
            Phase1MainWindowFixture.PumpTask(Task.Delay(150));
            CheckTimelineInvariants();
            Check(group.ChatItems.OfType<MessageItemViewModel>().Last() == tailReply1
                && ChatScroll.FollowsEnd(list) && viewer.ScrollableHeight - viewer.VerticalOffset <= 1.5,
                "tail reply did not follow the bottom");

            // Scroll up away from bottom: a new live reply at the tail must not pull the reader down.
            viewer.ScrollToVerticalOffset(Math.Max(0, viewer.ScrollableHeight - 360));
            Phase1MainWindowFixture.PumpTask(Task.Delay(150));
            Check(!ChatScroll.FollowsEnd(list), "reader did not detach from bottom before scrolled-up arrival");
            var anchorMsg = group.ChatItems.OfType<MessageItemViewModel>().First(m =>
                Row(m) is { IsVisible: true } c && Y(m) >= 0 && Y(m) + c.ActualHeight <= viewer.ViewportHeight);
            var anchorBefore = Y(anchorMsg);
            var tailReply2 = AddChronologicalReply(tailThread, tailReply1, "Tail reply 2 while scrolled up",
                roots[^1].CreatedAt.AddSeconds(60));
            Phase1MainWindowFixture.PumpTask(Task.Delay(150));
            CheckTimelineInvariants();
            Check(group.ChatItems.OfType<MessageItemViewModel>().Last() == tailReply2
                && !ChatScroll.FollowsEnd(list) && Math.Abs(Y(anchorMsg) - anchorBefore) <= 1.5,
                $"scrolled-up tail reply pulled or shifted the reader: before={anchorBefore:F1}, after={Y(anchorMsg):F1}");

            // Returning to bottom resumes normal end-following for subsequent flat replies.
            ChatScroll.ScrollToEnd(list);
            Phase1MainWindowFixture.PumpTask(Task.Delay(150));
            var tailReply3 = AddChronologicalReply(tailThread, tailReply2, "Tail reply 3 back at bottom",
                roots[^1].CreatedAt.AddSeconds(80));
            Phase1MainWindowFixture.PumpTask(Task.Delay(150));
            CheckTimelineInvariants();
            Check(group.ChatItems.OfType<MessageItemViewModel>().Last() == tailReply3
                && ChatScroll.FollowsEnd(list) && viewer.ScrollableHeight - viewer.VerticalOffset <= 1.5,
                "returning to bottom did not resume end-following for new replies");
            Console.WriteLine("PASS: flat reply viewport holds reading position across late inserts, normal scrolling, scrolled-up arrivals and tail follow.");
        }
        finally { window.Close(); }
    }

    private static void CheckGroupedThreads(string? output)
    {
        var author = WorkPanelChecks.Friend("Riley", Colors.Teal, Colors.SteelBlue);
        var channel = new Channel();
        var group = new GroupViewModel("Flat interleaved replies", "", [Colors.Teal], [author], channel);
        var now = DateTimeOffset.Now.AddMinutes(-5);
        MessageItemViewModel Message(MemberViewModel? member, string text, int second) =>
            new(member, text, now.AddSeconds(second)) { MessageId = Guid.NewGuid() };
        var a = Message(null, "Review settings", 0);
        var b = Message(null, "Review timeline", 2);
        var earlierTopics = Enumerable.Range(-12, 12).Select(i => Message(null, $"Earlier topic {i}", i)).ToArray();
        foreach (var topic in earlierTopics) group.Append(topic);
        group.Append(a);
        group.Append(b);
        var threadA = new ThreadViewModel(a, group.Name, channel, _ => []) { IsLoading = false };
        var threadB = new ThreadViewModel(b, group.Name, channel, _ => []) { IsLoading = false };
        group.Thread = threadA;
        group.Thread = threadB;
        var expectedCount = earlierTopics.Length + 2;
        var replyExpectations = new Dictionary<MessageItemViewModel, (MessageItemViewModel Root, Guid TargetId)>(ReferenceEqualityComparer.Instance);
        MessageItemViewModel Append(MessageItemViewModel root, int second, MessageItemViewModel? replyTo = null)
        {
            var target = replyTo ?? root;
            var reply = new MessageItemViewModel(author, $"Review step {second}", now.AddSeconds(second))
            {
                MessageId = Guid.NewGuid(),
                ParentMessageId = root.MessageId,
                ReplyToMessageId = target.MessageId,
                ReplyToText = $"{target.AuthorName}：{target.PreviewLine}"
            };
            var owner = root == a ? threadA : threadB;
            owner.Append(reply);
            root.ReplyCount = owner.Replies.OfType<MessageItemViewModel>().Count();
            if (!group.Items.Contains(reply)) group.Append(reply);
            replyExpectations[reply] = (root, target.MessageId!.Value);
            expectedCount++;
            return reply;
        }
        var first = Append(a, 1);
        var second = Append(b, 3);
        var replies = Enumerable.Range(4, 26).Select(i =>
            i % 2 == 0 ? Append(a, i, first) : Append(b, i, second)).ToArray();
        var later = Message(author, "Unrelated publication", 12);
        group.Append(later);
        expectedCount++;
        var nextTopics = Enumerable.Range(0, 16).Select(i => Message(null, $"Next topic {i}", 60 + i)).ToArray();
        foreach (var topic in nextTopics) { group.Append(topic); expectedCount++; }

        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 590, Height = 720, ShowActivated = false, ShowInTaskbar = false };
        var existingWindows = Application.Current.Windows.OfType<Window>().ToHashSet();
        window.Show();
        try
        {
            var host = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(host);
            var list = host.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();
            var rows = group.ChatItems;
            void Wait(Func<bool> ready, string failure)
            {
                var until = DateTime.UtcNow.AddSeconds(4);
                do { Drain(); Thread.Sleep(12); } while (!ready() && DateTime.UtcNow < until);
                Check(ready(), failure);
            }
            void Click(Button button)
            {
                ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
                Drain();
            }
            void Reveal(object item) => Phase1MainWindowFixture.PumpTask(
                HarnessHub.Client.Behaviors.ChatScroll.ScrollToItemAsync(list, item, CancellationToken.None, () => true));
            FrameworkElement? Container(object item) => list.ItemContainerGenerator.ContainerFromItem(item) as FrameworkElement;
            double Top(object item) => Container(item)?.TranslatePoint(default, list).Y ?? double.NaN;

            void CheckChronology()
            {
                Check(rows.All(item => item is MessageItemViewModel),
                    "flat interleaved timeline should not contain thread divider bars");
                var projected = rows.OfType<MessageItemViewModel>().ToArray();
                Check(projected.Length == expectedCount
                    && projected.Select(m => m.MessageId).Distinct().Count() == expectedCount,
                    $"interleaved timeline dropped or duplicated messages: actual={projected.Length}, expected={expectedCount}");
                for (var i = 1; i < projected.Length; i++)
                    Check(projected[i - 1].ChatTime <= projected[i].ChatTime,
                        $"interleaved timeline out of order at {i}: {projected[i - 1].ChatTime:O} > {projected[i].ChatTime:O}");
                foreach (var (reply, (root, targetId)) in replyExpectations)
                    Check(reply.ParentMessageId == root.MessageId && reply.ChatRoot == root && !reply.IsChatChild
                        && reply.ReplyToMessageId == targetId && reply.QuoteJumpTargetId == targetId,
                        $"reply {reply.Body} lost its root, direct target or flat layout");
                Check(later.ParentMessageId is null && later.ChatRoot is null && !later.IsChatChild
                    && a.ParentMessageId is null && b.ParentMessageId is null
                    && chat.FindName("StickyRoot") is not FrameworkElement { IsVisible: true },
                    "standalone message acquired a root or sticky bar became visible");
            }

            // 1. Two simultaneous topics + unrelated message interleave strictly by timestamp with no fold/sticky UI.
            CheckChronology();
            Check(rows.IndexOf(a) < rows.IndexOf(first) && rows.IndexOf(first) < rows.IndexOf(b)
                && rows.IndexOf(b) < rows.IndexOf(second)
                && rows.IndexOf(later) > rows.IndexOf(replies[7]) && rows.IndexOf(later) < rows.IndexOf(replies[9]),
                "initial multi-topic replies or standalone publication were not interleaved chronologically");

            // 2. Server time correction re-sorts across old thread boundaries while preserving root and target.
            first.ServerCreatedAt = now.AddSeconds(5);
            CheckChronology();
            Check(rows.IndexOf(first) > rows.IndexOf(b) && rows.IndexOf(first) > rows.IndexOf(replies[0])
                && rows.IndexOf(first) < rows.IndexOf(replies[2]),
                "server time correction did not move reply chronologically past B");

            // 3. Live arrival below scrolled reading position lands chronologically and holds viewport steady.
            var at = replies[10];
            var neighbour = replies[11];
            Reveal(neighbour);
            Check(chat.FindName("StickyRoot") is not FrameworkElement { IsVisible: true },
                "scrolling into interleaved replies showed a sticky root bar");
            var y = Top(neighbour);
            var appended = Append(a, 31, replies[0]);
            Phase1MainWindowFixture.PumpTask(Task.Delay(150));
            CheckChronology();
            Check(rows.IndexOf(appended) > rows.IndexOf(replies[^1]) && rows.IndexOf(appended) < rows.IndexOf(nextTopics[0])
                && Math.Abs(Top(neighbour) - y) <= 1.5,
                $"live reply to A shifted B reading position: {y:F1} to {Top(neighbour):F1}");

            // 4. Late arrival above scrolled reading position inserts chronologically without shifting reader.
            Reveal(at);
            y = Top(at);
            var late = Append(a, 6, first);
            Phase1MainWindowFixture.PumpTask(Task.Delay(150));
            CheckChronology();
            Check(rows.IndexOf(late) > rows.IndexOf(replies[1]) && rows.IndexOf(late) < rows.IndexOf(replies[3])
                && rows.IndexOf(late) < rows.IndexOf(at) && Math.Abs(Top(at) - y) <= 1.5,
                $"late reply shifted reading position at A: {y:F1} to {Top(at):F1}");

            // 5. Server time correction moving a reply across the viewport preserves reading position.
            late.ServerCreatedAt = now.AddSeconds(30);
            Phase1MainWindowFixture.PumpTask(Task.Delay(150));
            CheckChronology();
            Check(rows.IndexOf(late) > rows.IndexOf(replies[^1]) && rows.IndexOf(late) < rows.IndexOf(appended)
                && Math.Abs(Top(at) - y) <= 1.5,
                $"server time correction shifted reading position at A: {y:F1} to {Top(at):F1}");

            // 6. Clicking the root link on a distant reply must NOT jump the main timeline;
            //    clicking the direct reply quote jumps to the actual reply target.
            var distantB = replies[^1]; // t=29s, reply to B targeting second (t=3s)
            Reveal(distantB);
            Drain();
            Check(Top(b) is double.NaN || Top(b) < 0, "expected root B above viewport before root-link check");
            var beforeTop = Top(distantB);
            var beforeOffset = viewer.VerticalOffset;
            var distantRow = Container(distantB)!;
            var rootLink = Descendants<Button>(distantRow).Single(btn => btn.Name == "ChatRootLink" && btn.IsVisible);
            var quoteLink = Descendants<Button>(distantRow).Single(btn => btn.Name == "Quote" && btn.IsVisible);
            Click(rootLink);
            Phase1MainWindowFixture.PumpTask(Task.Delay(150));
            Check(Math.Abs(Top(distantB) - beforeTop) <= 1.5 && Math.Abs(viewer.VerticalOffset - beforeOffset) <= 1.5
                && chat.FindName("StickyRoot") is not FrameworkElement { IsVisible: true },
                $"clicking root link jumped main timeline: top {beforeTop:F1}->{Top(distantB):F1}, offset {beforeOffset:F1}->{viewer.VerticalOffset:F1}");
            ClosePopupsAndNewWindows(chat, existingWindows);
            Drain();
            Click(quoteLink);
            Wait(() => Top(second) >= -1 && Top(second) < list.ActualHeight,
                "clicking direct reply quote did not jump to the actual reply target");

            // 7. Simultaneous burst across both topics (including identical timestamps) stays unique, ordered and non-sticky.
            var burst = Enumerable.Range(0, 14).SelectMany(i => new[]
            {
                Append(a, 40 + i, first),
                Append(b, 40 + i, second)
            }).ToArray();
            for (var i = 0; i < 24; i++) { group.Append(Message(null, $"Later topic {i}", 80 + i)); expectedCount++; }
            CheckChronology();
            Reveal(burst[10]);
            Drain();
            Check(chat.FindName("StickyRoot") is not FrameworkElement { IsVisible: true },
                "dense multi-topic replies unexpectedly showed a sticky root bar");
            Phase1MainWindowFixture.SaveElement(window, output, "grouped-replies-flat.png");
            Console.WriteLine("PASS: flat interleaved multi-topic chronology, server correction, late arrivals, non-jumping root link, direct quote jump and zero sticky bar.");
        }
        finally
        {
            ClosePopupsAndNewWindows(chat, existingWindows);
            window.Close();
        }
    }

    private static void ClosePopupsAndNewWindows(DependencyObject root, HashSet<Window> existing)
    {
        foreach (var popup in Descendants<Popup>(root).Where(p => p.IsOpen))
            popup.IsOpen = false;
        foreach (var extra in Application.Current.Windows.OfType<Window>().Where(w => !existing.Contains(w)).ToArray())
            extra.Close();
    }

    private sealed class DelayedChannel : IMessageChannel
    {
        public MessageItemViewModel? Sent { get; private set; }
        public TaskCompletionSource<SendOutcome> Confirmation { get; private set; } = new();
        public Task<SendOutcome> SendAsync(MessageItemViewModel message)
        {
            Sent = message;
            Confirmation = new();
            return Confirmation.Task;
        }
    }

    private static void CheckBubbleComposerReuse()
    {
        var now = DateTimeOffset.Now.AddMinutes(-2);
        var member = WorkPanelChecks.Friend("Morgan", Colors.Teal, Colors.SteelBlue);
        var channel = new DelayedChannel();
        var group = new GroupViewModel("Bubble replies", "", [Colors.Teal], [member], channel) { ProjectId = Guid.NewGuid() };
        for (var i = 0; i < 40; i++)
            group.AppendTimeline(new MessageItemViewModel(null, $"Earlier topic {i}", now.AddMinutes(i - 40)) { MessageId = Guid.NewGuid() }, now.AddMinutes(i - 40));
        var topic = new MessageItemViewModel(null, "Review the draft", now) { MessageId = Guid.NewGuid() };
        group.AppendTimeline(topic, topic.CreatedAt);
        var turn = new ReceiverActiveTurn { ActionId = "review", ExecutionId = Guid.NewGuid(), StartedAt = now.AddSeconds(1) };
        MessageItemViewModel Add(int second)
        {
            var message = new MessageItemViewModel(member, $"Draft revision {second}", now.AddSeconds(second))
                { MessageId = Guid.NewGuid(), SupportsReply = true };
            group.DefaultTurnAnchorResolver.SetMessageAttribution(null, message.MessageId.Value, member.MembershipId!.Value,
                member.AgentId!.Value, turn.ActionId, topic.MessageId, topic.MessageId);
            group.AppendTimeline(message, message.CreatedAt);
            return message;
        }
        var original = Add(2);
        var latest = Add(3);
        group.ThreadOpener = target =>
        {
            Check(target == original, "the wrong message opened as thread root");
            group.Thread = new ThreadViewModel(target, group.Name, channel, _ => []) { IsLoading = false };
            return Task.CompletedTask;
        };
        void Report(bool working)
        {
            member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready,
                Activity = working ? ReceiverActivities.Responding : ReceiverActivities.Idle,
                ActiveTurn = working ? turn : null,
                LastOutcome = working ? null : new ReceiverOutcome { ActionId = turn.ActionId, EventId = Guid.NewGuid(),
                    Outcome = ReceiverOutcomes.Replied, At = now.AddSeconds(10) },
                ReportedAt = now.AddSeconds(12), ExpiresAt = now.AddMinutes(5)
            }, true, now));
            group.Thinking.Update(group.Members);
            group.RefreshChatStream();
        }
        Report(true);
        var rows = group.ChatItems;
        var bubble = rows.OfType<FriendActivityBubbleViewModel>().Single();
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 920, Height = 850, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            var host = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(host);
            var list = host.ActiveList!;
            var view = Descendants<FriendActivityBubbleView>(list).Single(v => v.DataContext == bubble);
            void Click(Button button)
            {
                ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
                Drain();
            }
            var entry = bubble.HistoryEntries.Single(e => e.Message == original);
            Click(Descendants<Button>(view).Single(btn => btn.Command == entry.SelectCommand));
            var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(bubble);
            var removed = false;
            view.Unloaded += (_, _) => removed = true;
            rows.CollectionChanged += (_, change) =>
            {
                if (change.Action == NotifyCollectionChangedAction.Reset
                    || change.Action != NotifyCollectionChangedAction.Move
                    && change.OldItems?.Contains(bubble) == true) removed = true;
            };
            double Y() => row.TranslatePoint(default, list).Y;
            void CheckPosition(double anchor, string phase)
            {
                Phase1MainWindowFixture.PumpTask(Task.Delay(100));
                Check(!removed && rows.Contains(bubble) && list.ItemContainerGenerator.ContainerFromItem(bubble) == row
                    && view.IsVisible && view.DataContext == bubble && bubble.CurrentEntry == entry
                    && bubble.CurrentMessage == original && Math.Abs(Y() - anchor) <= 1,
                    $"bubble changed during {phase}: removed={removed}, retained={list.ItemContainerGenerator.ContainerFromItem(bubble) == row}, y={anchor:0.0}/{Y():0.0}");
            }
            foreach (var working in new[] { true, false })
            {
                if (!working) { Report(false); Drain(); }
                Check(bubble.IsHistoricalSnapshot != working, "incorrect bubble phase");
                foreach (var reply in new[] { false, true })
                {
                    var anchor = Y();
                    var owner = (Border)view.FindName("BubbleSurface");
                    var menu = owner.ContextMenu!;
                    menu.PlacementTarget = owner;
                    menu.IsOpen = true;
                    Drain();
                    var item = menu.Items.OfType<MenuItem>().Single(m => m.Command == (reply ? group.ReplyCommand : group.QuoteCommand));
                    Check(item.CommandParameter == original, "menu target did not match selected original");
                    ((IInvokeProvider)new MenuItemAutomationPeer(item).GetPattern(PatternInterface.Invoke)!).Invoke();
                    Drain();
                    menu.IsOpen = false;
                    Check(reply ? group.ReplyTarget == original : group.PendingQuotes.Single().SourceMessageId == original.MessageId,
                        "composer targeted another message");
                    CheckPosition(anchor, "menu click");
                    group.Draft = reply ? "Answer" : "Discuss";
                    Click((Button)chat.FindName("SendButton"));
                    var sent = channel.Sent!;
                    Check(sent.IsPending && (reply ? sent.ParentMessageId == original.MessageId && sent.ReplyToMessageId == original.MessageId
                        : sent.ParentMessageId is null && sent.ComposerQuotes.Single().SourceMessageId == original.MessageId),
                        "sent message did not preserve its original target");
                    CheckPosition(anchor, "pending send");
                    var id = Guid.NewGuid();
                    // The first correction makes the same bubble the tail again.
                    var storedAt = working && !reply ? topic.CreatedAt.AddSeconds(-1) : sent.CreatedAt.AddSeconds(1);
                    channel.Confirmation.SetResult(new SendOutcome(SendState.Received, id, ServerCreatedAt: storedAt));
                    CheckPosition(anchor, "confirmation");
                    if (working && !reply) Check(rows[^1] == bubble, "timestamp correction did not exercise tail reuse");
                    Check(sent.MessageId == id && rows.Contains(sent) && rows.Contains(original) == original.ShowsThreadArea && !rows.Contains(latest),
                        "confirmation lost the message or changed the active row");
                    if (reply)
                        Check(rows[rows.IndexOf(original) + 1] is FlatThreadBarViewModel bar && bar.Root == original && bar.IsExpanded
                            && rows[rows.IndexOf(bar) + 1] == bubble && sent.ChatRoot == original, "the original message lost its reply thread");
                }
            }
            var next = bubble.HistoryEntries.Single(e => e.Message == latest);
            Click(Descendants<Button>(view).Single(btn => btn.Command == next.SelectCommand));
            var replies = original.InlineThread!.Replies.OfType<MessageItemViewModel>().ToArray();
            var barAfter = rows.OfType<FlatThreadBarViewModel>().Single(bar => bar.Root == original);
            Check(bubble.CurrentMessage == latest && rows.Count(item => item == original) == 1
                && rows.IndexOf(original) == rows.IndexOf(topic) + 1 && rows.IndexOf(barAfter) == rows.IndexOf(original) + 1
                && rows.IndexOf(bubble) == rows.IndexOf(barAfter) + 1 && !rows.Contains(latest)
                && replies.Length == 2 && replies.All(sent => rows.Count(item => item == sent) == 1 && sent.ChatRoot == original)
                && group.ChatStream.ResolveDisplayItem(original.MessageId!.Value) == original,
                "switching history lost the original row, divider or replies");
            void Toggle()
            {
                var container = (DependencyObject)list.ItemContainerGenerator.ContainerFromItem(barAfter);
                Click(Descendants<Button>(container).Single(btn => btn.Name == "FlatThreadToggleButton"));
            }
            Toggle();
            Check(rows.Contains(original) && !barAfter.IsExpanded && !replies.Any(rows.Contains), "fold lost the original");
            Toggle();
            Check(barAfter.IsExpanded && replies.All(rows.Contains), "reopening lost the original replies");
            view = Descendants<FriendActivityBubbleView>(list).Single(v => v.DataContext == bubble);
            Click(Descendants<Button>(view).Single(btn => btn.Command == entry.SelectCommand));
            Check(bubble.CurrentMessage == original && rows.Contains(original)
                && rows[rows.IndexOf(original) + 1] == barAfter && rows[rows.IndexOf(barAfter) + 1] == bubble && replies.All(rows.Contains),
                "returning to history lost the replies");
            Console.WriteLine("PASS: working and completed bubble replies and quotes preserve the selected source, container and viewport through confirmation.");
        }
        finally { window.Close(); }
    }

    private static void CheckRecipientHistory(string? output)
    {
        static MemberView Member(string name, int id) => new()
        {
            AgentId = new Guid(id, 0, 0, new byte[8]), MembershipId = Guid.NewGuid(),
            Name = name, Role = "developer", Responsibilities = "", Permissions = [], Archived = false,
            Version = 1, ActiveRunCount = 0
        };
        var sender = Member("Riley", 6);
        var first = Member("Alex", 1);
        var second = Member("Blair", 2);
        var author = ContractMapping.ToMember(sender, []);
        var a = ContractMapping.ToMember(first, []);
        var b = ContractMapping.ToMember(second, []);
        var project = Guid.NewGuid();
        var rootId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow.AddMinutes(-5);
        MessageView Stored(MemberViewModel sender, int second, Guid? replyTo, params Guid[] targets) => new()
        {
            MessageId = Guid.NewGuid(), ProjectId = project, ThreadId = rootId, ParentMessageId = rootId,
            ReplyToMessageId = replyTo, AuthorPrincipalId = "fixture", AuthorAgentId = sender.AgentId,
            AuthorName = sender.Name, AuthorKind = "friend", Kind = "text", Body = $"Review {second}",
            Mentions = targets, CreatedAt = now.AddSeconds(second)
        };
        var prompt = Stored(b, 1, rootId);
        var toA = Stored(author, 2, rootId, a.AgentId!.Value);
        var both = Stored(author, 3, prompt.MessageId, b.AgentId!.Value, a.AgentId.Value, author.AgentId!.Value);
        var legacy = Stored(author, 4, null);
        var toB = Stored(author, 5, prompt.MessageId);
        var lateTarget = Stored(a, 0, rootId);
        var delayed = Stored(author, 1, lateTarget.MessageId);
        var source = Guid.NewGuid();
        var turn = new ActivityTurnAttribution(author.MembershipId!.Value, author.AgentId.Value,
            ReceiverKeys.ActionId(source), source, prompt.MessageId, prompt.MessageId);
        foreach (var reopen in new[] { false, true })
        {
            var members = reopen
                ? new[] { ContractMapping.ToMember(second, []), ContractMapping.ToMember(first, []), ContractMapping.ToMember(sender, []) }
                : new[] { author, a, b };
            var group = new GroupViewModel("History", "", [Colors.Teal], members, new Channel()) { ProjectId = project };
            var root = new MessageItemViewModel(null, "Review the changes", now.AddSeconds(-1)) { MessageId = rootId };
            group.Append(root);
            group.Append(new MessageItemViewModel(null, "Separate topic", now.AddSeconds(8)) { MessageId = otherId });
            var store = group.DefaultTurnAnchorResolver;
            var other = new MessageItemViewModel(author, "Other topic", now.AddSeconds(9))
                { MessageId = Guid.NewGuid(), MentionIds = [a.AgentId.Value] };
            store.SetMessageAttribution(null, other.MessageId!.Value, author.MembershipId.Value, author.AgentId.Value,
                "separate", otherId, otherId);
            group.Append(other);
            store.ApplySnapshotPage(new(project, Guid.Empty, [new ChatActivitySnapshotView
            {
                Sequence = 1, Attribution = turn, FirstStartedAt = now.AddSeconds(1),
                LastOutcome = new ReceiverOutcome { ActionId = turn.ActionId, EventId = source,
                    Outcome = ReceiverOutcomes.Replied, At = now.AddSeconds(6) }
            }], false, 1));
            store.ApplyPage(new ActivityAttributionPage(project, Guid.Empty, [turn],
                [new ActivityMessageAttribution(toB.MessageId, turn)], [], []));
            var thread = new ThreadViewModel(root, group.Name, new Channel(), _ => []) { IsLoading = false };
            MessageItemViewModel Read(MessageView dto) =>
                ContractMapping.ToMessage(dto, id => members.FirstOrDefault(member => member.AgentId == id));
            foreach (var dto in new[] { toA, both, legacy, toB }) thread.Append(Read(dto));
            thread.Append(Read(prompt));
            group.Thread = thread;
            root.IsThreadFolded = true;
            var chat = new ChatView { DataContext = new ChatFixture(group) };
            var window = new Window { Width = reopen ? 480 : 860, Height = 780, Content = chat, ShowActivated = false, ShowInTaskbar = false };
            window.Show();
            try
            {
                ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
                var bubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(row => row.AgentId == author.AgentId);
                var view = Descendants<FriendActivityBubbleView>(chat).Single(v => v.DataContext == bubble);
                var strip = (ItemsControl)view.FindName("HistorySegmentsBar");
                Check(bubble.HistoryEntries.Select(e => e.StableMessageId).SequenceEqual(
                    new Guid?[] { toA.MessageId, both.MessageId, legacy.MessageId, toB.MessageId })
                    && bubble.CurrentRoundMessages.Single().MessageId == toB.MessageId && bubble.CurrentMessage?.MessageId == toB.MessageId,
                    "history missed a recipient, crossed authors/topics, or changed the round preview");
                Button Marker(Guid id) => Descendants<Button>(strip).Single(button =>
                    button.DataContext is BubbleHistoryEntryViewModel entry && entry.StableMessageId == id);
                void Verify(Guid id, MemberViewModel recipient)
                {
                    var button = Marker(id);
                    var mark = (Border)button.Template.FindName("Marker", button);
                    Check(mark.Background is SolidColorBrush fill && fill.Color == recipient.StartColor
                        && button.ToolTip is string tip && tip.Contains(recipient.Name)
                        && AutomationProperties.GetName(button).Contains(recipient.Name), "recipient name or marker color was lost");
                }
                void Select(Guid id)
                {
                    ((IInvokeProvider)new ButtonAutomationPeer(Marker(id)).GetPattern(PatternInterface.Invoke)!).Invoke();
                    Drain();
                    Check(bubble.CurrentMessage?.MessageId == id && bubble.CurrentEntry?.IsSelected == true
                        && ((SelectableMessage)view.FindName("BodyText")).DataContext == bubble.CurrentMessage,
                        "selecting a recipient marker did not show the corresponding message");
                }
                Verify(toA.MessageId, a);
                Verify(toB.MessageId, b);
                Check(!bubble.HistoryEntries[2].HasRecipients, "legacy thread root inferred as the recipient");
                var multi = bubble.HistoryEntries[1];
                Check(multi.Recipients.Count == 2 && multi.RecipientBrush is LinearGradientBrush { GradientStops.Count: 4 }
                    && multi.TooltipText.Contains(a.Name) && multi.TooltipText.Contains(b.Name),
                    "multiple recipients were not deduplicated or named");
                Select(toA.MessageId);
                Verify(toA.MessageId, a);
                Select(toB.MessageId);
                Verify(toB.MessageId, b);
                var previous = bubble.SelectedIndex;
                thread.Append(Read(delayed));
                Drain();
                Check(bubble.SelectedIndex == previous + 1 && bubble.CurrentMessage?.MessageId == toB.MessageId
                    && bubble.CurrentEntry?.IsSelected == true && bubble.HistoryEntries.Count == 5,
                    "an older arrival changed the selected recipient message");
                Verify(toB.MessageId, b);
                Check(!bubble.HistoryEntries[0].HasRecipients, "unknown reply target was guessed");
                thread.Append(Read(lateTarget));
                Drain();
                Verify(delayed.MessageId, a);
                Check(bubble.CurrentMessage?.MessageId == toB.MessageId && bubble.HistoryEntries.Count == 5,
                    "resolving a late reply target changed the selection or added its author");
                Phase1MainWindowFixture.SaveElement(window, output, reopen ? "recipient-reopen.png" : "recipient-history.png");
                bubble.JumpToLatestCommand.Execute(null);
                Check(bubble.CurrentMessage?.MessageId == toB.MessageId, "recipient history changed the completed message");
            }
            finally { window.Close(); }
        }
        Console.WriteLine("PASS: recipient history, saved mentions, direct replies, late insertion, topic isolation and narrow reopen.");
    }

    private static void CheckLateRelayBody(string? output)
    {
        using var hub = new ConversationBranchChecks.BranchHub();
        var first = WorkPanelChecks.Friend("Alex", Colors.Teal, Colors.SteelBlue);
        var second = WorkPanelChecks.Friend("Riley", Colors.SlateBlue, Colors.Purple);
        var project = hub.ProjectId;
        var branch = hub.B1;
        var result = new TaskCompletionSource<ActivityAttributionPage>();
        var requested = new TaskCompletionSource<ActivityAttributionQuery>();
        var admin = SearchChecksProxy.Make<IAdminService>((method, args) =>
        {
            if (method.Name != nameof(IAdminService.GetActivityAttributionsAsync)) return method.Invoke(hub.Admin, args);
            requested.TrySetResult((ActivityAttributionQuery)args![2]!);
            return result.Task;
        });
        var gateway = new ServiceGateway(hub.Queries, hub.Commands, admin, hub.Events);
        var group = new GroupViewModel("Relay", "", [Colors.Teal], [first, second], new Channel()) { ProjectId = project };
        using var branches = new ConversationBranchesViewModel(gateway, project, group, branch);
        group.SetBranches(branches);
        using var loader = new ActivityAttributionLoader(gateway, project, group, Dispatcher.CurrentDispatcher)
            { ShownBranch = () => branches.ViewedBranchId };
        var store = group.DefaultTurnAnchorResolver;
        var now = DateTimeOffset.UtcNow.AddMinutes(-2);
        var root = new MessageItemViewModel(null, "Review", now) { MessageId = Guid.NewGuid() };
        var trigger = new MessageItemViewModel(first, "First review", now.AddSeconds(1)) { MessageId = Guid.NewGuid() };
        var final = new MessageItemViewModel(second, "Second review", now.AddSeconds(2)) { MessageId = Guid.NewGuid() };
        group.Append(root);
        group.Append(trigger);
        store.SetMessageAttribution(branch, trigger.MessageId!.Value, first.MembershipId!.Value, first.AgentId!.Value,
            "first", root.MessageId, root.MessageId);
        var source = Guid.NewGuid();
        var turn = new ActivityTurnAttribution(second.MembershipId!.Value, second.AgentId!.Value,
            ReceiverKeys.ActionId(source), source, trigger.MessageId, trigger.MessageId);
        store.ApplySnapshotPage(new(project, branch, [new ChatActivitySnapshotView
        {
            Sequence = 1, Attribution = turn, FirstStartedAt = now.AddSeconds(1),
            LastOutcome = new ReceiverOutcome { ActionId = turn.ActionId, EventId = source,
                Outcome = ReceiverOutcomes.Replied, At = now.AddSeconds(3) }
        }], false, 1));

        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Width = 560, Height = 800, Content = chat, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            var rows = group.ChatItems;
            var bubble = rows.OfType<FriendActivityBubbleViewModel>().Single(b => b.Member == second);
            SelectableMessage Body() => (SelectableMessage)Descendants<FriendActivityBubbleView>(chat)
                .Single(v => v.DataContext == bubble && v.IsVisible).FindName("BodyText");
            var body = Body();
            Check(bubble.IsHistoricalSnapshot && bubble.AnchorRootMessageId == trigger.MessageId
                && rows.Contains(trigger) && !body.IsVisible, "relay completion did not precede its body");

            var frames = 0;
            var standaloneFrames = 0;
            void Sample(object? sender, EventArgs args)
            {
                frames++;
                if (rows.Contains(final)) standaloneFrames++;
            }
            loader.SetPaused(false);
            group.Append(final);
            var read = loader.FlushAsync();
            Phase1MainWindowFixture.PumpTask(requested.Task.WaitAsync(TimeSpan.FromSeconds(4)));
            CompositionTarget.Rendering += Sample;
            try { Phase1MainWindowFixture.PumpTask(Task.Delay(500)); }
            finally { CompositionTarget.Rendering -= Sample; }
            Check(requested.Task.Result.MessageIds.Contains(final.MessageId!.Value) && !read.IsCompleted && frames > 0,
                "relay did not render while waiting for its attribution");
            Check(standaloneFrames == 0 && !rows.Contains(final),
                $"relay flashed as a standalone row in {standaloneFrames}/{frames} frames before attribution");
            var notifications = 0;
            void ObserveBody(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName is not (null or "" or nameof(FriendActivityBubbleViewModel.CurrentMessage))) return;
                notifications++;
                Check(bubble.CurrentMessage == final && !rows.Contains(final)
                    && group.ChatStream.DisplayParent(final.MessageId.Value) is null, "relay body notified before projection settled");
            }
            bubble.PropertyChanged += ObserveBody;
            try
            {
                result.SetResult(new ActivityAttributionPage(project, branch, [turn],
                    [new ActivityMessageAttribution(final.MessageId!.Value, turn)], [], []));
                Phase1MainWindowFixture.PumpTask(read);
            }
            finally { bubble.PropertyChanged -= ObserveBody; }
            Check(notifications == 1, $"expected one relay body notification, got {notifications}");
            body = Body();
            Check(group.ChatStream.DisplayParent(final.MessageId.Value) is null && !rows.Contains(final)
                && bubble.CurrentMessage == final, "relay message acquired a synthetic parent or appeared twice");
            Check(body.IsVisible && body.DataContext == final
                && new TextRange(body.Document.ContentStart, body.Document.ContentEnd).Text.Trim() == final.Body,
                "one attribution refresh did not render the folded relay reply");
            Phase1MainWindowFixture.SaveElement(window, output, "relay-folded.png");

            group.ChatStream.ExpandForNavigation(final.MessageId.Value);
            Drain();
            // Expansion can move the bubble to a different recycled list container.
            body = Body();
            Check(!rows.Contains(final) && body.IsVisible && bubble.CurrentMessage == final, "expanded relay duplicated the original");
            Phase1MainWindowFixture.SaveElement(window, output, "relay-expanded.png");
            Check(bubble.SelectMessageById(final.MessageId.Value), "relay history item missing");
            Drain();
            Check(body.IsVisible && body.DataContext == final, "manual relay selection was hidden");
            bubble.JumpToLatestCommand.Execute(null);
            Drain();
            Check(body.IsVisible && !rows.Contains(final) && bubble.ShowsHistoryNavigation, "return from history duplicated the expanded relay");
            MessageItemViewModel AppendNote()
            {
                var note = new MessageItemViewModel(second, "Note", DateTimeOffset.UtcNow) { MessageId = Guid.NewGuid() };
                group.Append(note);
                return note;
            }
            result = new();
            var independent = AppendNote();
            var reply = new MessageItemViewModel(second, "Reply", DateTimeOffset.UtcNow)
                { MessageId = Guid.NewGuid(), ParentMessageId = root.MessageId, ReplyToMessageId = root.MessageId };
            var thread = new ThreadViewModel(root, group.Name, new Channel(), _ => []) { IsLoading = false };
            thread.Append(reply);
            root.InlineThread = thread;
            root.ReplyCount = 1;
            root.IsThreadFolded = false;
            group.RefreshChatStream();
            read = loader.FlushAsync();
            Check(!rows.Contains(independent) && !rows.Contains(reply), "unresolved candidates were published early");
            result.SetResult(new ActivityAttributionPage(project, branch, [], [], [], []));
            Phase1MainWindowFixture.PumpTask(read);
            Check(rows.Contains(independent) && rows.Contains(reply) && reply.ChatRoot == root,
                "empty attribution result hid an independent publication or misplaced a thread reply");

            result = new();
            loader.OnReconnect();
            var fallback = AppendNote();
            read = loader.FlushAsync();
            Check(rows.Contains(independent) && !rows.Contains(fallback), "reconnect hid a released message or leaked a new one");
            result.SetException(new InvalidOperationException("synthetic read failure"));
            Phase1MainWindowFixture.PumpTask(read);
            Check(rows.Contains(fallback) && rows.Contains(independent), "failed attribution read hid a publication");

            loader.Dispose();
            var legacy = new ServiceGateway(hub.Queries, hub.Commands, admin, hub.Events,
                entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, ActivityAttributions = false });
            using var oldLoader = new ActivityAttributionLoader(legacy, project, group, Dispatcher.CurrentDispatcher)
                { ShownBranch = () => branch };
            oldLoader.SetPaused(false);
            var oldNote = AppendNote();
            Check(rows.Contains(oldNote), "legacy service delayed an independent publication");
            Phase1MainWindowFixture.PumpTask(oldLoader.FlushAsync());
            Check(oldLoader.Reads == 0, "legacy service was queried for attribution");
            Console.WriteLine($"PASS: relay standalone frames {standaloneFrames}/{frames}, one body update, history, independent messages, reconnect, failure and legacy service.");
        }
        finally { window.Close(); }
    }

    private static void CheckColdHistory()
    {
        var friend = WorkPanelChecks.Friend("Alex", Colors.Teal, Colors.SlateBlue);
        var project = Guid.NewGuid();
        var member = friend.MembershipId!.Value;
        var now = DateTimeOffset.UtcNow.AddMinutes(-2);
        var original = Guid.NewGuid();
        var shifted = Guid.NewGuid();
        var source = Guid.NewGuid();
        var response = Guid.NewGuid();
        var attr = new ActivityTurnAttribution(member, friend.AgentId!.Value, ReceiverKeys.ActionId(source),
            source, original, original);
        var snapshot = new ChatActivitySnapshotView
        {
            Sequence = 5, Attribution = attr, ObservedAt = now.AddMinutes(1),
            DisplayAnchor = new ChatActivityDisplayAnchor(shifted, now.AddSeconds(8)),
            LastOutcome = new ReceiverOutcome
                { EventId = source, ActionId = attr.ActionId, Outcome = ReceiverOutcomes.Replied, At = now.AddMinutes(1) }
        };
        foreach (var cold in new[] { true, false })
        {
            // A new group with no receiver or steering cache, only original wire data.
            var group = new GroupViewModel("History", "", [Colors.Teal], [friend], new Channel()) { ProjectId = project };
            var a = new MessageItemViewModel(null, "A", now) { MessageId = original };
            var b = new MessageItemViewModel(null, "B", now.AddSeconds(7)) { MessageId = shifted };
            var message = new MessageItemViewModel(friend, "Answer", now.AddSeconds(9))
                { MessageId = response, ReplyToMessageId = original };
            var store = group.DefaultTurnAnchorResolver;
            group.Append(a);
            group.Append(message);
            group.Append(b);
            store.ApplyPage(new ActivityAttributionPage(project, Guid.Empty, [attr],
                [new ActivityMessageAttribution(response, attr)], [], []));
            bool Apply(ChatActivitySnapshotView item, Guid branch = default)
            {
                var changed = store.ApplySnapshotPage(new ChatActivitySnapshotPage(project, branch, [item], false, 5));
                if (changed) group.RefreshChatStream();
                return changed;
            }
            if (!cold)
            {
                Apply(snapshot with { DisplayAnchor = null });
                Apply(snapshot, Guid.NewGuid());
                Apply(snapshot with { Attribution = attr with { MembershipId = Guid.NewGuid() } });
                Check(group.ChatStream.DisplayParent(response) is null, "legacy or unrelated snapshot moved the conversation");
            }
            Check(Apply(snapshot) && group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single().AnchorRootMessageId == shifted, "restart or detail refresh lost B");
            Apply(snapshot with { DisplayAnchor = null });
            Apply(snapshot with { DisplayAnchor = new ChatActivityDisplayAnchor(original, now.AddSeconds(3)) });
            Check(group.ChatStream.DisplayParent(response) is null && !group.ChatItems.Contains(message)
                && store.ResolveMessageAttribution(group, message)?.AnchorRootMessageId == original
                && message.ReplyToMessageId == original && group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single() is { IsHistoricalSnapshot: true },
                "an older page reverted B, changed source attribution, or lost the latest static bubble");
            group.ChatStream.ExpandForNavigation(response);
            Check(group.ChatStream.ResolveDisplayItem(response) is FriendActivityBubbleViewModel { CurrentMessage: var displayed } && displayed == message, "reopened conversation did not expand at B");
            var c = new MessageItemViewModel(null, "C", now.AddSeconds(10)) { MessageId = Guid.NewGuid() };
            var before = new MessageItemViewModel(friend, "Early", now.AddSeconds(4)) { MessageId = Guid.NewGuid() };
            var last = new MessageItemViewModel(friend, "Final", now.AddSeconds(13)) { MessageId = Guid.NewGuid() };
            var end = new ChatActivityDisplayAnchor(c.MessageId!.Value, now.AddSeconds(11));
            var complete = snapshot with { DisplayAnchor = end, DisplayAnchors = [snapshot.DisplayAnchor!, end] };
            if (cold)
            {
                // Reopen with the last page only. Load older messages after receiving C.
                group = new GroupViewModel("Reopen", "", [Colors.Teal], [friend], new Channel()) { ProjectId = project };
                store = group.DefaultTurnAnchorResolver;
                group.Append(c);
                group.Append(last);
                Apply(complete);
                group.PrependTimeline([(a, a.CreatedAt), (before, before.CreatedAt), (b, b.CreatedAt),
                    (message, message.CreatedAt)], -1);
            }
            else
            {
                group.Append(c);
                group.Append(last);
                group.PrependTimeline([(before, before.CreatedAt)], 0);
                Apply(complete);
            }
            store.ApplyPage(new ActivityAttributionPage(project, Guid.Empty, [attr],
                [new ActivityMessageAttribution(response, attr), new ActivityMessageAttribution(before.MessageId!.Value, attr),
                    new ActivityMessageAttribution(last.MessageId!.Value, attr)], [], []));
            group.RefreshChatStream();
            Apply(snapshot); // late response from a server with only the single anchor
            var oldAction = attr with { ActionId = ReceiverKeys.ActionId(Guid.NewGuid()) };
            Apply(new ChatActivitySnapshotView { Attribution = oldAction, FirstStartedAt = now.AddMinutes(-2) });
            Check(group.ChatStream.DisplayParent(before.MessageId.Value) is null && group.ChatItems.Contains(before) && group.ChatStream.DisplayParent(response) is null
                && group.ChatStream.DisplayParent(last.MessageId.Value) is null && group.ChatItems.Contains(message)
                && group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single().AnchorRootMessageId == c.MessageId,
                "late attribution, history paging or reconnect changed A/B/C or revived a stale bubble");
            var prior = new MessageItemViewModel(friend, "Earlier in C", now.AddSeconds(12)) { MessageId = Guid.NewGuid() };
            group.Append(prior);
            store.ApplyPage(new ActivityAttributionPage(project, Guid.Empty, [attr],
                [new ActivityMessageAttribution(prior.MessageId!.Value, attr)], [], []));
            group.RefreshChatStream();
            var completed = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single();
            Check(completed.CurrentRoundMessages.Count == 2 && completed.CurrentMessage == last && completed.IsViewingLatest,
                "late arrival replaced the final public message");
            Check(completed.SelectMessageById(prior.MessageId.Value) && completed.CurrentMessage == prior,
                "manual history selection was overridden by the final message");
            completed.JumpToLatestCommand.Execute(null);
            Check(completed.CurrentMessage == last, "return to current round lost the latest message");
            group.ChatStream.ExpandForNavigation(last.MessageId.Value);
            Check(!group.ChatItems.Contains(last) && completed.CurrentMessage == last && completed.ShowInlineLocateAction,
                "reopening the original row duplicated the last message");
            Check(completed.SelectMessageById(prior.MessageId.Value) && completed.CurrentMessage == prior,
                "visible original prevented manual history selection");
            completed.JumpToLatestCommand.Execute(null);
            Check(completed.CurrentMessage == last && !group.ChatItems.Contains(last) && completed.ShowsHistoryNavigation, "expanded history returned to a duplicate body");
            store.ClearBranch(null);
            group.RefreshChatStream();
            Check(group.ChatStream.DisplayParent(response) is null, "branch clear retained a stale display anchor");
        }
        Console.WriteLine("PASS: cold A/B/C, paging, reconnect, same-sequence update, late page, legacy A, branch and membership isolation.");
    }

    internal static void CheckMessageMarkers(string? output)
    {
        var friend = WorkPanelChecks.Friend("Alex", Colors.Teal, Colors.SlateBlue);
        var group = new GroupViewModel("Navigator", "", [Colors.Teal], [friend], new Channel());
        group.SetUserCallName("Exia");
        group.MarkRead(41);
        group.UnreadCount = 2;
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        var a = new MessageItemViewModel(null, "Draft A", now) { MessageId = Guid.NewGuid() };
        var b = new MessageItemViewModel(null, "Draft B", now.AddSeconds(5)) { MessageId = Guid.NewGuid() };
        var old = new MessageItemViewModel(friend, "Old review", now.AddSeconds(1)) { MessageId = Guid.NewGuid() };
        var mention = new MessageItemViewModel(friend, "@Exia updated draft", now.AddSeconds(7)) { MessageId = Guid.NewGuid() };
        var member = friend.MembershipId!.Value;
        var store = group.DefaultTurnAnchorResolver;
        void Bind(MessageItemViewModel message, string action, MessageItemViewModel root) =>
            store.SetMessageAttribution(null, message.MessageId!.Value, member, friend.AgentId!.Value,
                action, root.MessageId, root.MessageId);
        Bind(old, "old", a);
        Bind(mention, "edit", a);
        // The rail is intentionally hidden when the full conversation fits on one screen.
        for (var i = 0; i < 10; i++)
            group.Append(new MessageItemViewModel(friend, $"Earlier note {i}", now.AddMinutes(i - 12)) { MessageId = Guid.NewGuid() });
        group.Append(a);
        group.Append(old);
        group.Append(b);
        var host = new UiPhase1Checks.NavigatorHost(group);
        var chat = new ChatView { DataContext = host };
        var window = new Window { Width = 920, Height = 720, Content = chat, ShowInTaskbar = false, ShowActivated = false };
        window.Show();
        try
        {
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var list = history.ActiveList!;
            var navigator = (ChatNavigator)chat.FindName("Navigator");
            var canvas = (Canvas)navigator.FindName("Markers");
            Button? Marker(string text) => canvas.Children.OfType<Button>().SingleOrDefault(button =>
                AutomationProperties.GetName(button).Contains(text, StringComparison.Ordinal));
            static void Wait(Func<bool> ready, string failure)
            {
                var until = DateTime.UtcNow.AddSeconds(5);
                while (!ready() && DateTime.UtcNow < until) { Drain(); Thread.Sleep(10); }
                Check(ready(), failure);
            }
            bool Highlighted(MessageItemViewModel item) =>
                list.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement { IsVisible: true } container
                && container.DataContext == item && container.TranslatePoint(default, list).Y >= 0
                && container.TranslatePoint(default, list).Y < list.ActualHeight
                && AdornerLayer.GetAdornerLayer(list)?.GetAdorners(list)?.Any(ad => ad.GetType().Name == "LocationAdorner") == true;
            Wait(() => Marker(a.Body) is not null && Marker(b.Body) is not null, "own markers missing");
            var before = list.Items.Count;
            group.Append(mention);
            Wait(() => Marker(mention.Body) is { IsVisible: true }, "an independent mention lost its marker");
            Check(list.Items.Contains(mention) && before + 1 == list.Items.Count
                && Canvas.GetTop(Marker(mention.Body)!) > Canvas.GetTop(Marker(b.Body)!), "mention not placed at its own row");
            var turn = new ReceiverActiveTurn { ActionId = "edit", ExecutionId = Guid.NewGuid(), StartedAt = now };
            store.ObserveSteering(null, member, turn, new ReceiverSteeredInput
                { EventId = Guid.NewGuid(), MessageId = b.MessageId!.Value, ReceivedAt = now.AddSeconds(6) });
            group.RefreshChatStream();
            Wait(() => Marker(mention.Body) is { IsVisible: true } mark && Marker(b.Body) is { } second
                && Canvas.GetTop(mark) > Canvas.GetTop(second) && Canvas.GetTop(mark) > Canvas.GetTop(Marker(a.Body)!),
                "moved mention marker did not follow B");
            var previous = new MessageItemViewModel(friend, "@Exia earlier note", now.AddSeconds(3)) { MessageId = Guid.NewGuid() };
            Bind(previous, "edit", a);
            group.Append(previous);
            Wait(() => Marker(previous.Body) is { } first && Canvas.GetTop(first) > Canvas.GetTop(Marker(a.Body)!) && Canvas.GetTop(first) < Canvas.GetTop(Marker(b.Body)!),
                "earlier mention moved to B");
            Check(list.Items.Contains(mention) && list.Items.Contains(previous) && list.Items.Contains(old),
                "placing a marker opened a fold");
            Phase1MainWindowFixture.SaveElement(window, output, "mention-folded.png");
            Guid? requested = null;
            host.Navigate = (id, _) =>
            {
                requested = id;
                return Task.FromResult(new MessageNavigationTarget(group, mention, null));
            };
            ((IInvokeProvider)new ButtonAutomationPeer(Marker(mention.Body)!).GetPattern(PatternInterface.Invoke)!).Invoke();
            Wait(() => requested is null && Highlighted(mention), "marker did not navigate to original message");
            Check(list.Items.Contains(old) && list.Items.Contains(previous) && group.ReadThroughSeq == 41 && group.UnreadCount == 2
                && list.Items.IndexOf(mention) > list.Items.IndexOf(b), "marker opened A or changed read state");
            Phase1MainWindowFixture.SaveElement(window, output, "mention-open.png");

            // This host has no background loader. Emulate an outstanding query
            // while the earlier page is loaded during explicit navigation.
            var late = new MessageItemViewModel(friend, "Late attribution", now.AddSeconds(-4)) { MessageId = Guid.NewGuid() };
            var foldedDuringJump = false;
            host.Navigate = (id, _) =>
            {
                group.PrependTimeline([(late, late.CreatedAt)], 0);
                Check(list.Items.Contains(late), "pending attribution hid an independent message");
                chat.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                {
                    Bind(late, "late", a);
                    group.RefreshChatStream();
                    foldedDuringJump = !list.Items.Contains(late);
                });
                return Task.FromResult(new MessageNavigationTarget(group, late, null));
            };
            Phase1MainWindowFixture.PumpTask(chat.JumpToMessageAsync(group, late.MessageId!.Value));
            Check(!foldedDuringJump && Highlighted(late) && list.Items.IndexOf(late) < list.Items.IndexOf(a)
                && late.ChatRoot is null, "late attribution lost the timestamp or the associated root during navigation");
            Console.WriteLine("PASS: independent mention marker, steering, UIA click, original ID, read state and late attribution during layout.");
        }
        finally { window.Close(); }
    }

    private static void CheckDelayedAttribution()
    {
        using var hub = new ConversationBranchChecks.BranchHub();
        const string name = "小岚";
        var branch = hub.B1;
        var page = hub.Messages[branch];
        var root = page[0];
        var source = Guid.NewGuid();
        var attr = new ActivityTurnAttribution(hub.Membership(name), hub.Agent(name), ReceiverKeys.ActionId(source),
            source, root.MessageId, root.MessageId);
        var replies = new HashSet<Guid>();
        var queried = new HashSet<Guid>();
        var gate = new TaskCompletionSource();
        async Task<ActivityAttributionPage> Read(ActivityAttributionQuery query)
        {
            queried.UnionWith(query.MessageIds);
            await gate.Task;
            return new ActivityAttributionPage(hub.ProjectId, branch, [],
                query.MessageIds.Where(replies.Contains).Select(id => new ActivityMessageAttribution(id, attr)).ToArray(), [], []);
        }
        var admin = SearchChecksProxy.Make<IAdminService>((method, args) =>
            method.Name == nameof(IAdminService.GetActivityAttributionsAsync)
                ? Read((ActivityAttributionQuery)args![2]!) : method.Invoke(hub.Admin, args));
        var olderReads = 0;
        var queries = SearchChecksProxy.Make<IQueryService>((method, args) =>
        {
            if (method.Name == nameof(IQueryService.GetBranchMessagesAsync) && (Guid)args![1]! == branch && args[3] is null)
            {
                var older = args[2] is string;
                if (older) olderReads++;
                return Task.FromResult(new PageResult<MessageView>
                {
                    Items = older ? [root] : page.Skip(1).ToArray(), NextCursor = older ? null : "earlier"
                });
            }
            return method.Invoke(hub.Queries, args);
        });
        var gateway = new ServiceGateway(queries, hub.Commands, admin, hub.Events);
        var group = new GroupViewModel("Delayed", "", [Colors.Teal], [],
            new ProjectMessageChannel(gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        var rows = group.ChatItems;
        var leaked = false;
        rows.CollectionChanged += (_, changes) =>
        {
            if (changes.NewItems?.OfType<MessageItemViewModel>().Any(m => m.IsChatChild
                && m.MessageId is { } id && replies.Contains(id)) == true) leaked = true;
        };
        var host = new UiPhase1Checks.NavigatorHost(group) { Navigate = connection.EnsureMessageVisibleAsync };
        var chat = new ChatView { DataContext = host };
        var window = new Window { Content = chat, Width = 850, Height = 680, ShowActivated = false, ShowInTaskbar = false };
        void Wait(Func<bool> ready, string reason)
        {
            var deadline = DateTime.UtcNow.AddSeconds(6);
            while (!ready() && DateTime.UtcNow < deadline) { Drain(); Thread.Sleep(10); }
            Check(ready(), reason);
        }
        bool Visible(Guid id) => rows.OfType<MessageItemViewModel>().Any(m => m.MessageId == id);
        void Resolve(Guid reply, Guid standalone)
        {
            Wait(() => queried.Contains(reply) && queried.Contains(standalone), "batch missed a source message");
            Drain();
            Check(!leaked && Visible(reply) && Visible(standalone), "attribution read hid ordinary messages");
            gate.SetResult();
            Wait(() => group.DefaultTurnAnchorResolver.TryGetMessage(branch, reply, out _), "attribution was not applied");
            Check(Visible(reply) && !leaked && group.ChatStream.DisplayParent(reply) is null, "attribution moved a standalone message");
            gate = new TaskCompletionSource();
        }
        MessageView FriendMessage(string body)
        {
            var id = Guid.NewGuid();
            return root with { MessageId = id, ThreadId = id, AuthorName = name, AuthorAgentId = hub.Agent(name), Body = body };
        }
        var first = FriendMessage("First");
        var note = FriendMessage("Note");
        replies.Add(first.MessageId);
        page.Add(first);
        page.Add(note);
        window.Show();
        try
        {
            Phase1MainWindowFixture.PumpTask(connection.StartAsync());
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            Resolve(first.MessageId, note.MessageId);
            Check(!Visible(root.MessageId) && olderReads == 0, "background attribution loaded the older page");
            Phase1MainWindowFixture.PumpTask(chat.JumpToMessageAsync(group, first.MessageId));
            var list = ((ChatHistoryHost)chat.FindName("MessageHistory")).ActiveList!;
            var found = rows.OfType<MessageItemViewModel>().Single(m => m.MessageId == first.MessageId);
            var loadedRoot = group.ChatStream.DisplayParent(first.MessageId);
            Check(!leaked && olderReads == 0 && loadedRoot is null && !found.IsChatChild
                && list.ItemContainerGenerator.ContainerFromItem(found) is FrameworkElement { IsVisible: true } container
                && container.TranslatePoint(default, list).Y >= 0 && container.TranslatePoint(default, list).Y < list.ActualHeight
                && AdornerLayer.GetAdornerLayer(list)?.GetAdorners(list)?.Any(ad => ad.GetType().Name == "LocationAdorner") == true,
                "navigation should highlight the original without reading its activity trigger");
            hub.EmitFriendMessage(name, branch, "Live");
            var live = page[^1].MessageId;
            replies.Add(live);
            hub.EmitFriendMessage(name, branch, "Independent");
            Resolve(live, page[^1].MessageId);
            var author = group.Members.Single(m => m.Name == name);
            var older = new MessageItemViewModel(author, "Earlier", root.CreatedAt) { MessageId = Guid.NewGuid() };
            var other = new MessageItemViewModel(author, "Earlier note", root.CreatedAt) { MessageId = Guid.NewGuid() };
            replies.Add(older.MessageId!.Value);
            group.PrependTimeline([(older, older.CreatedAt), (other, other.CreatedAt)], 0);
            Resolve(older.MessageId.Value, other.MessageId!.Value);
            group.ChatStream.ExpandForNavigation(live);
            Check(!leaked && replies.All(id => rows.OfType<MessageItemViewModel>().Count(m => m.MessageId == id && !m.IsChatChild) == 1),
                "a delayed response was missing or duplicated");
            var independent = new MessageItemViewModel(author, "Single note", DateTimeOffset.UtcNow) { MessageId = Guid.NewGuid() };
            group.Append(independent);
            Wait(() => queried.Contains(independent.MessageId!.Value), "independent query missing");
            gate.SetResult();
            Wait(() => rows.Contains(independent), "empty result did not release an independent message");
            gate = new TaskCompletionSource();
            var fallback = new MessageItemViewModel(author, "Fallback", DateTimeOffset.UtcNow) { MessageId = Guid.NewGuid() };
            group.Append(fallback);
            Wait(() => queried.Contains(fallback.MessageId!.Value), "fallback query missing");
            gate.SetException(new InvalidOperationException("synthetic read failure"));
            Wait(() => rows.Contains(fallback), "failed query hid a public message");
            Console.WriteLine("PASS: delayed first page, direct highlight without loading the trigger, live event stream, prepended history, independent messages and failure recovery.");
        }
        finally { window.Close(); }
    }

    private static void CheckConnectionReceipts()
    {
        using var hub = new ConversationBranchChecks.BranchHub();
        var group = new GroupViewModel("Steering", "", [Colors.Teal], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Phase1MainWindowFixture.PumpTask(connection.StartAsync());
        Phase1MainWindowFixture.PumpTask(group.Branches!.RefreshAsync());
        const string name = "\u5c0f\u5c9a";
        var member = group.Members.Single(m => m.Name == name);
        var branch = group.Branches.ViewedBranchId;
        var at = DateTimeOffset.UtcNow.AddSeconds(-20);
        var a = new MessageItemViewModel(null, "Original", at) { MessageId = Guid.NewGuid() };
        var b = new MessageItemViewModel(null, "Additional", at.AddSeconds(6)) { MessageId = Guid.NewGuid() };
        group.Append(a);
        group.Append(b);
        var store = group.DefaultTurnAnchorResolver;
        foreach (var action in new[] { "first", "second" })
            store.SetTurnAttribution(branch, member.MembershipId!.Value, member.AgentId!.Value, action, a.MessageId, a.MessageId);
        FriendActivityBubbleViewModel Current() => group.ChatItems.OfType<FriendActivityBubbleViewModel>()
            .Single(bubble => bubble.Member == member);
        hub.SetBaseActiveTurn(name, at.AddSeconds(1), "first");
        Phase1MainWindowFixture.PumpTask(connection.RefreshAsync());
        var initial = Current();
        Check(initial.AnchorRootMessageId == a.MessageId, "connection did not start at A");
        hub.ReportSteering(name, new ReceiverSteeredInput
            { EventId = Guid.NewGuid(), MessageId = b.MessageId!.Value, ReceivedAt = at.AddSeconds(7) });
        Phase1MainWindowFixture.PumpTask(connection.RefreshAsync());
        Check(ReferenceEquals(Current(), initial) && initial.AnchorRootMessageId == b.MessageId,
            "project refresh did not apply a live steering receipt to the existing bubble");
        hub.SetBaseActiveTurn(name, at.AddSeconds(9), "second");
        Phase1MainWindowFixture.PumpTask(connection.RefreshAsync());
        Check(Current().ActionId == "second" && Current().AnchorRootMessageId == a.MessageId,
            "connection carried the previous receipt into another turn");
        Console.WriteLine("PASS: ProjectConnection applies same-turn steering and rejects the prior turn receipt.");
    }

    private static void CheckActivityHandBackTransitionAndFastScroll()
    {
        var previousReduced = Motion.IsReduced;
        Motion.SetUserReduced(false);
        var now = DateTimeOffset.UtcNow.AddMinutes(-2);
        var friend = WorkPanelChecks.Friend("Morgan", Colors.Teal, Colors.SteelBlue);
        var channel = new Channel();
        var group = new GroupViewModel("HandBack", "", [Colors.Teal], [friend], channel) { ProjectId = Guid.NewGuid() };
        var store = group.DefaultTurnAnchorResolver;

        // Populate enough messages so VirtualizingStackPanel recycles containers and ScrollViewer overflows.
        var otherFriend = WorkPanelChecks.Friend("Riley", Colors.SlateBlue, Colors.Purple);
        group = new GroupViewModel("HandBack", "", [Colors.Teal], [friend, otherFriend], channel) { ProjectId = Guid.NewGuid() };
        store = group.DefaultTurnAnchorResolver;
        var filler = new List<MessageItemViewModel>();
        for (var i = 0; i < 42; i++)
        {
            var msg = new MessageItemViewModel(i % 2 == 0 ? null : friend, $"Filler history row #{i:00} with enough text to occupy normal chat height.", now.AddSeconds(-120 + i))
            {
                MessageId = Guid.NewGuid()
            };
            filler.Add(msg);
            group.Append(msg);
        }
        var midPrompt = filler[12];
        var midReply = new MessageItemViewModel(otherFriend, "Mid-history reply hosted by otherFriend bubble above the viewport.", now.AddSeconds(-107)) { MessageId = Guid.NewGuid() };
        group.Append(midReply);
        store.SetMessageAttribution(null, midReply.MessageId!.Value, otherFriend.MembershipId!.Value, otherFriend.AgentId!.Value, "mid-round", midPrompt.MessageId, midPrompt.MessageId);
        otherFriend.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ActionId = "mid-round", ExecutionId = Guid.NewGuid(), StartedAt = now.AddSeconds(-108) },
            ReportedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, true, DateTimeOffset.UtcNow));

        var promptA = new MessageItemViewModel(null, "First user prompt for activity bubble", now.AddSeconds(-30)) { MessageId = Guid.NewGuid() };
        var replyA1 = new MessageItemViewModel(friend, "First progress update inside round A.", now.AddSeconds(-28)) { MessageId = Guid.NewGuid() };
        var replyA2 = new MessageItemViewModel(friend, "Second final update inside round A.", now.AddSeconds(-26)) { MessageId = Guid.NewGuid(), IsNew = true };
        var middleAnchor = new MessageItemViewModel(null, "Middle anchor below round A", now.AddSeconds(-20)) { MessageId = Guid.NewGuid() };
        group.Append(promptA);
        group.Append(replyA1);
        group.Append(replyA2);
        group.Append(middleAnchor);
        store.SetMessageAttribution(null, replyA1.MessageId!.Value, friend.MembershipId!.Value, friend.AgentId!.Value, "round-a", promptA.MessageId, promptA.MessageId);
        store.SetMessageAttribution(null, replyA2.MessageId!.Value, friend.MembershipId!.Value, friend.AgentId!.Value, "round-a", promptA.MessageId, promptA.MessageId);

        void ReportFriend(ReceiverActiveTurn? active, ReceiverOutcome? outcome = null)
        {
            friend.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live,
                Session = ReceiverSessionStates.Ready,
                Activity = active is null ? ReceiverActivities.Idle : ReceiverActivities.Responding,
                ActiveTurn = active,
                LastOutcome = outcome,
                ReportedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            }, true, DateTimeOffset.UtcNow));
        }

        ReportFriend(new ReceiverActiveTurn { ActionId = "round-a", ExecutionId = Guid.NewGuid(), StartedAt = now.AddSeconds(-29) });

        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 680, Height = 500, ShowActivated = false, ShowInTaskbar = false };
        var handBackStarts = new List<(FrameworkElement Element, bool Animated, double Opacity, double TranslateY)>();
        static double TranslateYOf(FrameworkElement element) => element.RenderTransform switch
        {
            TransformGroup { Children: [_, _, TranslateTransform t] } => t.Y,
            TranslateTransform single => single.Y,
            _ => 0
        };
        void OnHandBackEntered(UIElement element)
        {
            if (element is FrameworkElement fe)
                handBackStarts.Add((fe, fe.HasAnimatedProperties, fe.Opacity, TranslateYOf(fe)));
        }
        Motion.HandBackEntered += OnHandBackEntered;
        window.Show();
        try
        {
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var list = history.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();
            ChatScroll.ScrollToEnd(list);
            Drain();
            Check(viewer.ScrollableHeight > 200 && ChatScroll.FollowsEnd(list),
                $"expected overflowing chat pinned at bottom (scrollable={viewer.ScrollableHeight:0.0}, follows={ChatScroll.FollowsEnd(list)})");

            var rows = group.ChatItems;
            var bubbleA = rows.OfType<FriendActivityBubbleViewModel>().Single(b => b.ActionId == "round-a");
            Check(!rows.Contains(replyA1) && !rows.Contains(replyA2) && bubbleA.CurrentMessage == replyA2,
                "round-a bubble did not host its replies before hand-back");

            Grid? RealizedRow(MessageItemViewModel message)
            {
                if (list.ItemContainerGenerator.ContainerFromItem(message) is not FrameworkElement container) return null;
                return Descendants<Grid>(container).FirstOrDefault(g => g.Name == "Row");
            }

            // 1. In-place history browsing (Prev / Next / Latest) must NEVER mutate ChatItems, trigger hand-back, or lose follow/position.
            handBackStarts.Clear();
            var collectionChanges = 0;
            void CountChanges(object? _, NotifyCollectionChangedEventArgs __) => collectionChanges++;
            rows.CollectionChanged += CountChanges;
            var bubbleView = Descendants<FriendActivityBubbleView>(list).Single(v => v.DataContext == bubbleA);
            var bubbleContainer = list.ItemContainerGenerator.ContainerFromItem(bubbleA);
            var prevBtn = (Button)bubbleView.FindName("PrevMessageButton");
            var nextBtn = (Button)bubbleView.FindName("NextMessageButton");
            var latestBtn = (Button)bubbleView.FindName("LatestMessageButton");
            Check(prevBtn.IsEnabled, "in-place PrevMessageButton should be enabled for multi-message bubble");
            void AssertNoRowTransition(string phase)
            {
                foreach (var rowGrid in Descendants<Grid>(list).Where(g => g.Name == "Row" && g.DataContext is MessageItemViewModel))
                {
                    Check(!rowGrid.HasAnimatedProperties && Math.Abs(rowGrid.Opacity - 1.0) < 0.001 && Math.Abs(TranslateYOf(rowGrid)) < 0.001,
                        $"in-place history ({phase}) unexpectedly animated an ordinary row (animated={rowGrid.HasAnimatedProperties}, opacity={rowGrid.Opacity:0.00}, ty={TranslateYOf(rowGrid):0.00})");
                }
            }
            var firstEntry = bubbleA.HistoryEntries.Single(e => ReferenceEquals(e.Message, replyA1));
            var latestEntry = bubbleA.HistoryEntries.Single(e => ReferenceEquals(e.Message, replyA2));
            var firstSegBtn = Descendants<Button>(bubbleView).Single(btn => btn.Command == firstEntry.SelectCommand);
            ((IInvokeProvider)new ButtonAutomationPeer(firstSegBtn).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Check(ReferenceEquals(bubbleA.CurrentMessage, replyA1) && collectionChanges == 0
                && ReferenceEquals(list.ItemContainerGenerator.ContainerFromItem(bubbleA), bubbleContainer)
                && !replyA1.IsReturnedFromActivity && !replyA2.IsReturnedFromActivity
                && !rows.Contains(replyA1) && !rows.Contains(replyA2)
                && ChatScroll.FollowsEnd(list) && viewer.ScrollableHeight - viewer.VerticalOffset <= 1.5,
                $"in-place history select broke invariants (current={bubbleA.CurrentMessage?.Body}, changes={collectionChanges}, sameContainer={ReferenceEquals(list.ItemContainerGenerator.ContainerFromItem(bubbleA), bubbleContainer)}, follows={ChatScroll.FollowsEnd(list)}, gap={viewer.ScrollableHeight - viewer.VerticalOffset:0.0})");
            AssertNoRowTransition("Select");
            ((IInvokeProvider)new ButtonAutomationPeer(nextBtn).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Check(ReferenceEquals(bubbleA.CurrentMessage, replyA2) && collectionChanges == 0,
                $"in-place NextMessageButton did not advance to replyA2 (current={bubbleA.CurrentMessage?.Body}, changes={collectionChanges})");
            AssertNoRowTransition("Next");
            ((IInvokeProvider)new ButtonAutomationPeer(prevBtn).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Check(ReferenceEquals(bubbleA.CurrentMessage, replyA1) && collectionChanges == 0,
                $"in-place PrevMessageButton did not return to replyA1 (current={bubbleA.CurrentMessage?.Body}, changes={collectionChanges})");
            AssertNoRowTransition("Prev");
            ((IInvokeProvider)new ButtonAutomationPeer(latestBtn).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Check(bubbleA.IsViewingLatest && ReferenceEquals(bubbleA.CurrentMessage, replyA2) && collectionChanges == 0
                && ReferenceEquals(list.ItemContainerGenerator.ContainerFromItem(bubbleA), bubbleContainer)
                && ChatScroll.FollowsEnd(list) && viewer.ScrollableHeight - viewer.VerticalOffset <= 1.5,
                $"in-place history round-trip broke invariants (latest={bubbleA.IsViewingLatest}, current={bubbleA.CurrentMessage?.Body}, changes={collectionChanges}, follows={ChatScroll.FollowsEnd(list)}, gap={viewer.ScrollableHeight - viewer.VerticalOffset:0.0})");
            AssertNoRowTransition("Latest");
            Check(handBackStarts.Count == 0, $"in-place history browsing triggered {handBackStarts.Count} hand-back transitions");
            rows.CollectionChanged -= CountChanges;

            // 2. Actual hand-back while pinned at bottom: start round-b so round-a bubble yields replyA1 & replyA2 back to ordinary rows.
            var promptB = new MessageItemViewModel(null, "Second user prompt triggering hand-back", now.AddSeconds(-10)) { MessageId = Guid.NewGuid() };
            group.Append(promptB);
            Drain();
            Check(ChatScroll.FollowsEnd(list), "chat lost bottom pin before hand-back");

            handBackStarts.Clear();
            store.SetTurnAttribution(null, friend.MembershipId!.Value, friend.AgentId!.Value, "round-b", promptB.MessageId, promptB.MessageId);
            ReportFriend(new ReceiverActiveTurn { ActionId = "round-b", ExecutionId = Guid.NewGuid(), StartedAt = now.AddSeconds(-9) });
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
            Check(rows.Contains(replyA1) && rows.Contains(replyA2) && !replyA2.IsNew,
                "round-a messages were not handed back or retained stale IsNew");
            var rowA2 = RealizedRow(replyA2);
            Check(rowA2 is not null, "handed-back replyA2 row was not realized in viewport");
            if (!Motion.IsReduced)
            {
                var startA2 = handBackStarts.FirstOrDefault(s => ReferenceEquals(s.Element, rowA2));
                Check(startA2.Element is not null && startA2.Animated && startA2.Opacity < 0.99 && Math.Abs(startA2.TranslateY) > 0.05,
                    $"handed-back row did not start short transition (count={handBackStarts.Count}, animated={startA2.Animated}, opacity={startA2.Opacity:0.00}, ty={startA2.TranslateY:0.00})");
            }
            Check(ChatScroll.FollowsEnd(list) && viewer.ScrollableHeight - viewer.VerticalOffset <= 1.5,
                $"bottom pinning broke during hand-back (follows={ChatScroll.FollowsEnd(list)}, gap={viewer.ScrollableHeight - viewer.VerticalOffset:0.0})");

            // Wait for 120ms transition to settle cleanly with clock detached on Completed.
            Phase1MainWindowFixture.PumpTask(Task.Delay(220));
            Drain();
            rowA2 = RealizedRow(replyA2)!;
            Check(Math.Abs(rowA2.Opacity - 1.0) < 0.001 && Math.Abs(TranslateYOf(rowA2)) < 0.001 && !rowA2.HasAnimatedProperties,
                $"handed-back row retained stale animation after completion (animated={rowA2.HasAnimatedProperties}, opacity={rowA2.Opacity:0.00}, ty={TranslateYOf(rowA2):0.00})");

            // 3. Reduced motion must skip the transition immediately on actual hand-back.
            var replyB1 = new MessageItemViewModel(friend, "Round B reply for reduced-motion hand-back.", now.AddSeconds(-8)) { MessageId = Guid.NewGuid() };
            group.Append(replyB1);
            store.SetMessageAttribution(null, replyB1.MessageId!.Value, friend.MembershipId!.Value, friend.AgentId!.Value, "round-b", promptB.MessageId, promptB.MessageId);
            group.RefreshChatStream();
            Drain();
            Check(!rows.Contains(replyB1), "round-b did not host replyB1");

            handBackStarts.Clear();
            Motion.SetUserReduced(true);
            var promptC = new MessageItemViewModel(null, "Third user prompt for reduced-motion check", now.AddSeconds(-5)) { MessageId = Guid.NewGuid() };
            group.Append(promptC);
            store.SetTurnAttribution(null, friend.MembershipId!.Value, friend.AgentId!.Value, "round-c", promptC.MessageId, promptC.MessageId);
            ReportFriend(new ReceiverActiveTurn { ActionId = "round-c", ExecutionId = Guid.NewGuid(), StartedAt = now.AddSeconds(-4) });
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
            var rowB1 = RealizedRow(replyB1);
            Check(rows.Contains(replyB1) && rowB1 is not null && handBackStarts.Count == 0
                && Math.Abs(rowB1.Opacity - 1.0) < 0.001 && Math.Abs(TranslateYOf(rowB1)) < 0.001 && !rowB1.HasAnimatedProperties,
                "reduced motion did not suppress the hand-back transition");
            Motion.SetUserReduced(false);
            Drain();

            // 4. Scrolled up: tail hand-back must preserve viewport anchor and NEVER inflate UnseenCount.
            var replyC1 = new MessageItemViewModel(friend, "Round C reply hosted at tail before scrolled-up hand-back.", now.AddSeconds(-3)) { MessageId = Guid.NewGuid() };
            group.Append(replyC1);
            store.SetMessageAttribution(null, replyC1.MessageId!.Value, friend.MembershipId!.Value, friend.AgentId!.Value, "round-c", promptC.MessageId, promptC.MessageId);
            ReportFriend(null, new ReceiverOutcome { ActionId = "round-c", EventId = Guid.NewGuid(), Outcome = ReceiverOutcomes.Replied, At = now.AddSeconds(-2) });
            Drain();
            Check(!rows.Contains(replyC1) && rows.OfType<FriendActivityBubbleViewModel>().Any(b => b.ActionId == "round-c"),
                "round-c retained bubble missing before scrolled-up hand-back");

            // Scroll up away from bottom so filler[10] is anchored in view and round-c is offscreen at the tail.
            viewer.ScrollToVerticalOffset(Math.Max(0, viewer.ScrollableHeight * 0.25));
            Drain();
            Check(!ChatScroll.FollowsEnd(list) && ChatScroll.GetUnseenCount(list) == 0,
                $"expected scrolled-up state with 0 unseen (follows={ChatScroll.FollowsEnd(list)}, unseen={ChatScroll.GetUnseenCount(list)})");

            var anchorMsg = filler.First(m =>
                list.ItemContainerGenerator.ContainerFromItem(m) is FrameworkElement c && c.IsVisible
                && c.TranslatePoint(default, viewer).Y >= 0
                && c.TranslatePoint(default, viewer).Y + c.ActualHeight <= viewer.ViewportHeight);
            double AnchorBottom()
            {
                var c = (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(anchorMsg);
                return c.TranslatePoint(default, viewer).Y + c.ActualHeight;
            }
            var anchorBefore = AnchorBottom();

            // Trigger offscreen tail hand-back of replyC1 directly: start round-d with an earlier timestamp so
            // bubble-c at the tail disappears and replyC1 is literally appended at the tail (items.Add(replyC1)).
            store.SetTurnAttribution(null, friend.MembershipId!.Value, friend.AgentId!.Value, "round-d", promptA.MessageId, promptA.MessageId);
            ReportFriend(new ReceiverActiveTurn { ActionId = "round-d", ExecutionId = Guid.NewGuid(), StartedAt = now.AddSeconds(-25) });
            ReportFriend(null, new ReceiverOutcome { ActionId = "round-d", EventId = Guid.NewGuid(), Outcome = ReceiverOutcomes.Replied, At = now.AddSeconds(-24) });
            Drain();
            Check(rows.Contains(replyC1) && ReferenceEquals(rows[^1], replyC1),
                $"replyC1 was not handed back at the tail while scrolled up (contains={rows.Contains(replyC1)}, tail={rows[^1].GetType().Name})");
            Check(!ChatScroll.FollowsEnd(list) && ChatScroll.GetUnseenCount(list) == 0,
                $"scrolled-up tail hand-back changed follow state or inflated UnseenCount (follows={ChatScroll.FollowsEnd(list)}, unseen={ChatScroll.GetUnseenCount(list)})");
            Check(Math.Abs(AnchorBottom() - anchorBefore) <= 1.5,
                $"scrolled-up viewport drifted across hand-back: before={anchorBefore:0.0}, after={AnchorBottom():0.0}");

            // 4b. Scrolled up: above-viewport activity bubble handing back its shorter ordinary row must NOT jump the viewport.
            var midAnchor = filler.Skip(22).First(m =>
            {
                viewer.ScrollToVerticalOffset(Math.Max(0, viewer.ScrollableHeight * 0.55));
                Drain();
                return list.ItemContainerGenerator.ContainerFromItem(m) is FrameworkElement c && c.IsVisible
                    && c.TranslatePoint(default, viewer).Y >= 0
                    && c.TranslatePoint(default, viewer).Y + c.ActualHeight <= viewer.ViewportHeight;
            });
            Check(!ChatScroll.FollowsEnd(list) && !rows.Contains(midReply),
                "expected midReply still hosted above viewport before above-viewport hand-back");
            double MidAnchorBottom()
            {
                var c = (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(midAnchor);
                return c.TranslatePoint(default, viewer).Y + c.ActualHeight;
            }
            var midBefore = MidAnchorBottom();
            store.SetTurnAttribution(null, otherFriend.MembershipId!.Value, otherFriend.AgentId!.Value, "mid-round-next", filler[14].MessageId, filler[14].MessageId);
            otherFriend.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live,
                Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Responding,
                ActiveTurn = new ReceiverActiveTurn { ActionId = "mid-round-next", ExecutionId = Guid.NewGuid(), StartedAt = now.AddSeconds(-105) },
                ReportedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            }, true, DateTimeOffset.UtcNow));
            otherFriend.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live,
                Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Idle,
                LastOutcome = new ReceiverOutcome { ActionId = "mid-round-next", EventId = Guid.NewGuid(), Outcome = ReceiverOutcomes.Replied, At = now.AddSeconds(-104) },
                ReportedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            }, true, DateTimeOffset.UtcNow));
            Drain();
            Check(rows.Contains(midReply) && !ChatScroll.FollowsEnd(list) && ChatScroll.GetUnseenCount(list) == 0
                && Math.Abs(MidAnchorBottom() - midBefore) <= 1.5,
                $"above-viewport hand-back shifted anchored row: before={midBefore:0.0}, after={MidAnchorBottom():0.0}, follows={ChatScroll.FollowsEnd(list)}, unseen={ChatScroll.GetUnseenCount(list)}");

            // 5. Fast scrolling with VirtualizationMode=Recycling: offscreen hand-back token already expired,
            //    and rapid jumps across the entire list leave zero stale opacity/transform leaks on recycled rows.
            Check(!replyC1.IsReturnedFromActivity && !midReply.IsReturnedFromActivity, "offscreen hand-back token did not expire after Background pass");
            handBackStarts.Clear();
            var stops = new[] { 0.0, 0.35, 0.7, 1.0, 0.5, 0.15, 0.85, 1.0, 0.0, 1.0 };
            foreach (var fraction in stops)
            {
                viewer.ScrollToVerticalOffset(viewer.ScrollableHeight * fraction);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
                foreach (var rowGrid in Descendants<Grid>(list).Where(g => g.Name == "Row" && g.DataContext is MessageItemViewModel))
                {
                    Check(Math.Abs(rowGrid.Opacity - 1.0) < 0.001 && Math.Abs(TranslateYOf(rowGrid)) < 0.001 && !rowGrid.HasAnimatedProperties,
                        $"fast scroll left stale transition state on recycled row (fraction={fraction:0.00}, opacity={rowGrid.Opacity:0.00}, ty={TranslateYOf(rowGrid):0.00}, animated={rowGrid.HasAnimatedProperties})");
                }
            }
            Drain();
            Check(handBackStarts.Count == 0, $"fast scrolling replayed {handBackStarts.Count} expired offscreen hand-back transitions");
            Check(ChatScroll.FollowsEnd(list) && viewer.ScrollableHeight - viewer.VerticalOffset <= 1.5,
                $"fast scroll back to end did not restore bottom pinning (follows={ChatScroll.FollowsEnd(list)}, gap={viewer.ScrollableHeight - viewer.VerticalOffset:0.0})");
            Console.WriteLine("PASS: activity hand-back short transition, reduced motion, in-place history non-trigger, viewport preservation, zero false unseen and fast-scroll recycling.");
        }
        finally
        {
            Motion.HandBackEntered -= OnHandBackEntered;
            Motion.SetUserReduced(previousReduced);
            window.Close();
        }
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
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) =>
            Task.FromResult(new SendOutcome(SendState.Received));
    }
}

internal static partial class ConversationBranchChecks
{
    internal sealed partial class BranchHub
    {
        internal void ReportSteering(string name, ReceiverSteeredInput input) => Update(name, member => member with
        {
            Receiver = member.Receiver! with { SteeredInput = input }
        });
    }
}
