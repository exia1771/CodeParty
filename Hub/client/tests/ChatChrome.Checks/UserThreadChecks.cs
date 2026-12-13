using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Receivers;

internal static class UserThreadChecks
{
    public static void Run(string? output)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        ChatRedesignPhase1Checks.CheckRealAttributionLoaderAndNoFalseFallbacks();
        ChatRedesignPhase1Checks.CheckSnapshotIncrementalContinuationAndHistoryEdge();
        Console.WriteLine("PASS: attribution pages, background isolation, clear, reconnect and history edge.");
        CheckConnectionReceipts();
        CheckColdHistory();
        CheckFoldedMarkers(output);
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
        var earlier = Message(friend, "The first review is complete.", 1);
        var progress = Message(friend, "@Exia I checked the draft.", 3);
        var reply = new MessageItemViewModel(friend, "The next paragraph is ready.", now.AddSeconds(4))
            { MessageId = Guid.NewGuid(), ParentMessageId = a.MessageId, ReplyToMessageId = a.MessageId };
        var relay = Message(other, "I checked the references.", 5);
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
        Attribute(relay, "live", a); // same action, different membership
        group.Append(a);
        group.Append(earlier);
        group.Append(progress);
        group.Append(relay);
        group.Append(b);
        group.Append(unknown);
        var thread = new ThreadViewModel(a, group.Name, channel, _ => []) { IsLoading = false };
        thread.Append(reply);
        a.ReplyCount = 1;
        group.Thread = thread;
        a.IsThreadFolded = true;
        var turn = new ReceiverActiveTurn { ActionId = "live", ExecutionId = Guid.NewGuid(), StartedAt = now.AddSeconds(2) };
        void Report(ReceiverActiveTurn? active)
        {
            friend.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready,
                Activity = active is null ? ReceiverActivities.Idle : ReceiverActivities.Responding,
                ActiveTurn = active, ReportedAt = now.AddSeconds(15), ExpiresAt = now.AddMinutes(5)
            }, true, now));
            group.Thinking.Update(group.Members);
        }
        Report(turn);
        var rows = group.ChatItems;
        var activity = rows.OfType<FriendActivityBubbleViewModel>().Single();
        FlatThreadBarViewModel Bar(MessageItemViewModel root) =>
            rows.OfType<FlatThreadBarViewModel>().Single(item => item.Root == root);
        Check(activity.AnchorRootMessageId == a.MessageId && activity.CurrentMessage is null
            && !Bar(a).IsExpanded && !rows.Contains(progress) && !rows.Contains(reply)
            && !rows.Contains(earlier) && !rows.Contains(relay) && rows.Contains(unknown),
            "initial fold leaked conversation or swallowed a standalone message");
        a.IsThreadFolded = false;
        Check(rows.OfType<MessageItemViewModel>().SequenceEqual(new[] { a, earlier, progress, reply, relay, b, unknown }),
            "wire replies and top-level public messages did not merge in chronological order");
        var receipt = new ReceiverSteeredInput
            { EventId = Guid.NewGuid(), MessageId = b.MessageId!.Value, ReceivedAt = now.AddSeconds(7) };
        Check(store.ObserveSteering(null, member, turn, receipt), "current steering receipt rejected");
        group.RefreshChatStream();
        Check(rows.IndexOf(activity) == rows.IndexOf(b) + 1 && activity.AnchorRootMessageId == b.MessageId
            && rows.Contains(earlier) && rows.Contains(relay) && !rows.Contains(progress) && !rows.Contains(reply)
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
            Check(Bar(b).IsExpanded && rows.IndexOf(reply) == rows.IndexOf(progress) + 1
                && progress.IsGroupStart && rows.IndexOf(progress) > rows.IndexOf(b) && rows.Count(x => x == reply) == 1,
                "opening B did not reveal the entire moved round exactly once");
            window.Width = 480;
            list.ScrollIntoView(reply);
            Drain();
            var item = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(reply);
            var content = (FrameworkElement)item.Template.FindName("RowContent", item);
            Check(content.Margin.Left > 0 && content.ActualWidth < item.ActualWidth
                && item.ActualWidth <= chat.ActualWidth && reply.IsChatChild, "missing narrow indentation");
            Phase1MainWindowFixture.SaveElement(window, output, "user-expanded-narrow.png");
            Toggle(b);
            Check(!rows.Contains(reply) && group.ChatStream.ResolveDisplayItem(reply.MessageId!.Value) is null,
                "visibility lookup expanded a folded message");
            var jump = chat.NavigateFromListAsync(new ChatNavigationTarget(MessageId: reply.MessageId));
            var until = DateTime.UtcNow.AddSeconds(5);
            while (!jump.IsCompleted && DateTime.UtcNow < until) { Drain(); Thread.Sleep(8); }
            Check(jump.IsCompletedSuccessfully && Bar(b).IsExpanded && rows.Contains(reply)
                && list.ItemContainerGenerator.ContainerFromItem(reply) is FrameworkElement { IsVisible: true },
                "click navigation did not open the destination fold and realize the target");
            Toggle(b);
            Toggle(a);
            group.RefreshChatStream();
            Check(!rows.Contains(progress) && !rows.Contains(reply) && !rows.Contains(earlier),
                "refresh reopened the folded conversation");
        }
        finally { window.Close(); }

        card.Apply(request with { State = InteractionStates.Answered, Version = 2 });
        var next = turn with { ActionId = "next", ExecutionId = Guid.NewGuid(), StartedAt = now.AddSeconds(10) };
        store.SetTurnAttribution(null, member, friend.AgentId.Value, next.ActionId, a.MessageId, a.MessageId);
        Check(!store.ObserveSteering(null, member, next, receipt), "previous receipt attached to next action");
        Report(next);
        Check(rows.OfType<FriendActivityBubbleViewModel>().Single().AnchorRootMessageId == a.MessageId
            && group.ChatStream.DisplayParent(progress.MessageId!.Value) == b
            && group.ChatStream.DisplayParent(earlier.MessageId!.Value) == a,
            "turn switch changed the prior conversation or retained a history bubble");
        Report(null);
        group.RefreshChatStream();
        Check(!rows.OfType<FriendActivityBubbleViewModel>().Any() && rows.Contains(card),
            $"completed action left {rows.OfType<FriendActivityBubbleViewModel>().Count()} bubbles, settled card present={rows.Contains(card)}");

        var olderRoot = Message(null, "Older page", -7);
        var late = Message(friend, "Older response", -6);
        Attribute(late, "paged", olderRoot);
        group.PrependTimeline([(late, late.CreatedAt)], 0);
        Check(rows.Contains(late), "unloaded anchor swallowed the only public copy");
        group.PrependTimeline([(olderRoot, olderRoot.CreatedAt)], 0);
        Check(!rows.Contains(late) && !Bar(olderRoot).IsExpanded, "older page was not regrouped");
        group.ChatStream.ExpandForNavigation(late.MessageId!.Value);
        Check(rows.IndexOf(late) == rows.IndexOf(Bar(olderRoot)) + 1 && rows.Count(x => x == late) == 1,
            "paged message location is wrong");
        Console.WriteLine("PASS: user roots, mixed replies, steering A to B, independent rounds, stale receipt, approval, real fold, narrow indentation, navigation and paging.");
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
            var message = new MessageItemViewModel(friend, "Answer", now.AddSeconds(4))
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
                Check(group.ChatStream.DisplayParent(response) == a, "legacy or unrelated snapshot moved the conversation");
            }
            Check(Apply(snapshot) && group.ChatStream.DisplayParent(response) == b, "restart or detail refresh lost B");
            Apply(snapshot with { DisplayAnchor = null });
            Apply(snapshot with { DisplayAnchor = new ChatActivityDisplayAnchor(original, now.AddSeconds(3)) });
            Check(group.ChatStream.DisplayParent(response) == b && !group.ChatItems.Contains(message)
                && store.ResolveMessageAttribution(group, message)?.AnchorRootMessageId == original
                && message.ReplyToMessageId == original && !group.ChatItems.OfType<FriendActivityBubbleViewModel>().Any(),
                "an older page reverted B, changed source attribution, or revived a snapshot bubble");
            group.ChatStream.ExpandForNavigation(response);
            Check(group.ChatItems.IndexOf(message) > group.ChatItems.IndexOf(b), "reopened conversation did not expand at B");
            store.ClearBranch(null);
            group.RefreshChatStream();
            Check(group.ChatStream.DisplayParent(response) == a, "branch clear retained a stale display anchor");
        }
        Console.WriteLine("PASS: cold B, reconnect, same-sequence update, late page, legacy A, branch and membership isolation.");
    }

    private static void CheckFoldedMarkers(string? output)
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
        var mention = new MessageItemViewModel(friend, "@Exia updated draft", now.AddSeconds(2)) { MessageId = Guid.NewGuid() };
        var member = friend.MembershipId!.Value;
        var store = group.DefaultTurnAnchorResolver;
        void Bind(MessageItemViewModel message, string action, MessageItemViewModel root) =>
            store.SetMessageAttribution(null, message.MessageId!.Value, member, friend.AgentId!.Value,
                action, root.MessageId, root.MessageId);
        Bind(old, "old", a);
        Bind(mention, "edit", a);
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
            Wait(() => Marker(mention.Body) is { IsVisible: true }, "a new mention inside an existing fold lost its marker");
            Check(!list.Items.Contains(mention) && before == list.Items.Count
                && Canvas.GetTop(Marker(mention.Body)!) == Canvas.GetTop(Marker(a.Body)!), "mention not placed at A");
            var turn = new ReceiverActiveTurn { ActionId = "edit", ExecutionId = Guid.NewGuid(), StartedAt = now };
            store.ObserveSteering(null, member, turn, new ReceiverSteeredInput
                { EventId = Guid.NewGuid(), MessageId = b.MessageId!.Value, ReceivedAt = now.AddSeconds(6) });
            group.RefreshChatStream();
            Wait(() => Marker(mention.Body) is { IsVisible: true } mark && Marker(b.Body) is { } second
                && Canvas.GetTop(mark) == Canvas.GetTop(second) && Canvas.GetTop(mark) > Canvas.GetTop(Marker(a.Body)!),
                "moved mention marker did not follow B");
            Check(!list.Items.Contains(mention) && !list.Items.Contains(old), "placing a marker opened a fold");
            Phase1MainWindowFixture.SaveElement(window, output, "mention-folded.png");
            Guid? requested = null;
            host.Navigate = (id, _) =>
            {
                requested = id;
                return Task.FromResult(new MessageNavigationTarget(group, mention, null));
            };
            ((IInvokeProvider)new ButtonAutomationPeer(Marker(mention.Body)!).GetPattern(PatternInterface.Invoke)!).Invoke();
            Wait(() => requested == mention.MessageId && Highlighted(mention), "marker did not navigate to original message");
            Check(!list.Items.Contains(old) && group.ReadThroughSeq == 41 && group.UnreadCount == 2
                && list.Items.IndexOf(mention) > list.Items.IndexOf(b), "marker opened A or changed read state");
            Phase1MainWindowFixture.SaveElement(window, output, "mention-open.png");

            // The host loads R on an older page. Attribution arrives during the
            // first layout pass, after navigation saw the ungrouped row.
            var late = new MessageItemViewModel(friend, "Late attribution", now.AddSeconds(-4)) { MessageId = Guid.NewGuid() };
            var foldedDuringJump = false;
            host.Navigate = (id, _) =>
            {
                group.PrependTimeline([(late, late.CreatedAt)], 0);
                Check(list.Items.Contains(late), "R did not initially arrive top level");
                chat.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                {
                    Bind(late, "late", a);
                    group.RefreshChatStream();
                    foldedDuringJump = !list.Items.Contains(late);
                });
                return Task.FromResult(new MessageNavigationTarget(group, late, null));
            };
            Phase1MainWindowFixture.PumpTask(chat.JumpToMessageAsync(group, late.MessageId!.Value));
            Check(foldedDuringJump && Highlighted(late) && list.Items.IndexOf(late) > list.Items.IndexOf(a)
                && list.Items.IndexOf(late) < list.Items.IndexOf(b), "late attribution cancelled or misdirected the jump");
            Console.WriteLine("PASS: hidden mention marker, steering, UIA click, original ID, read state and late attribution during layout.");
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
