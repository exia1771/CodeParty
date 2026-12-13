using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Receivers;

internal static class ApprovalRunChecks
{
    public static void Run()
    {
        CheckActivityHistory();
        var group = new GroupViewModel("固定审批记录", "合成测试", [Colors.CadetBlue], [], new Channel());
        var cards = Enumerable.Range(0, 8).Select(index => Card(index)).ToArray();
        foreach (var card in cards) group.Items.Add(card);
        Assert(group.TimelineItems is [ApprovalRunViewModel], "eight settled approvals must occupy one row");
        var run = (ApprovalRunViewModel)group.TimelineItems[0];
        Assert(!run.IsCardExpanded && !run.VisibleCards.Any(), "folded runs must not create inner card views");
        Assert(run.Cards.Count == 8 && run.Summary.Contains("已批准 8"), "settled counts must reflect real card states");
        var summaries = 0;
        run.PropertyChanged += (_, args) => { if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName == nameof(run.Summary)) summaries++; };
        cards[0].Apply(View(cards[0], false, 2) with
        {
            Response = new InteractionResponseView { Decision = InteractionDecisions.Reject, OptionIds = [], AnsweredBy = "local_user", AnsweredAt = DateTimeOffset.UtcNow }
        });
        Assert(summaries > 0 && run.Summary.Contains("已批准 7") && run.Summary.Contains("已拒绝 1"),
            "a status-only refresh must update grouped summary bindings without replacing card identities");

        var pending = Card(9, true);
        group.Items.Add(pending);
        Assert(group.TimelineItems.Count == 2 && ReferenceEquals(group.TimelineItems[^1], pending), "pending approval must remain separate and last");
        var location = group.ResolveTimelineLocation(cards[4].MessageId);
        Assert(location is { } value && ReferenceEquals(value.Outer, run) && ReferenceEquals(value.Target, cards[4]) && run.IsCardExpanded,
            "navigation to fifth approval must expand its containing run and retain exact target");

        // Rendering exercises implicit templates recursively and ensures folded entries are not generated.
        var view = new ChatView();
        var template = (DataTemplate)view.FindResource(new DataTemplateKey(typeof(ApprovalRunViewModel)));
        var host = new ContentControl { Content = run, ContentTemplate = template };
        var window = new Window { Content = host, Width = 800, Height = 700, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            Drain();
            var runBorder = Descendants<Border>(host).FirstOrDefault(border => ReferenceEquals(border.DataContext, run));
        Assert(runBorder is { HorizontalAlignment: HorizontalAlignment.Left, MaxWidth: 600 } && runBorder.ActualWidth <= 600,
                "folded approval run width/alignment diverged from ordinary chat cards");
            Assert(Descendants<ContentPresenter>(host).Count(item => item.DataContext is InteractionCardViewModel) >= 8,
                "expanded approvals must expose every card to keyboard and automation trees");
            run.ToggleCard();
            Drain();
            Assert(!Descendants<ContentPresenter>(host).Any(item => item.DataContext is InteractionCardViewModel), "folded run must release inner visual tree");
        }
        finally { window.Close(); }

        group.Items.Insert(4, new SystemEventViewModel("", "固定分隔消息", DateTimeOffset.UtcNow));
        Assert(group.TimelineItems.OfType<ApprovalRunViewModel>().Count() == 2, "normal message must split neighboring approval runs");
        Assert(group.TimelineItems.OfType<ApprovalRunViewModel>().All(item => item.Cards.Count == 4), "each split must contain only contiguous approvals");
        group.Items.RemoveAt(4);
        Assert(group.TimelineItems.OfType<ApprovalRunViewModel>().Single().Cards.Count == 8, "removing separator must regroup settled approvals");
        pending.Apply(View(pending, false, 2));
        Assert(group.TimelineItems is [ApprovalRunViewModel merged] && merged.Cards.Count == 9, "a newly settled approval joins the run without losing identity");
        group.Items.Clear();
        Assert(group.TimelineItems.Count == 0 && group.ResolveTimelineLocation(cards[0].MessageId) is null, "branch clear must remove all old approval locations");
        CheckMixedApprovalSequence();
        CheckCardColumns(false);
        CheckCardColumns(true);
        Console.WriteLine("Approval run grouping, pending visibility, splitting, navigation and visual lifecycle passed.");
    }

    private static void CheckActivityHistory()
    {
        var now = DateTimeOffset.UtcNow;
        var friend = WorkPanelChecks.Friend("Synthetic reviewer", Colors.Teal, Colors.SteelBlue);
        var group = new GroupViewModel("Approval history", "", [Colors.Teal], [friend], new Channel());
        var root = new MessageItemViewModel(null, "Review", now) { MessageId = Guid.NewGuid() };
        group.Append(root);
        var member = friend.MembershipId!.Value;
        var agent = friend.AgentId!.Value;
        const string action = "review";
        group.DefaultTurnAnchorResolver.SetTurnAttribution(null, member, agent, action, root.MessageId, root.MessageId);
        friend.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = action, StartedAt = now },
            ReportedAt = now, ExpiresAt = now.AddMinutes(5)
        }, true, now));
        group.Thinking.Update(group.Members);
        var bubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single();
        var cards = Enumerable.Range(0, 5).Select(i => new InteractionCardViewModel(Guid.NewGuid(), Guid.NewGuid(),
            friend, $"Synthetic approval {i}", now.AddSeconds(i + 1), (_, _) => Task.CompletedTask)).ToArray();
        void Attribute(int index) => group.DefaultTurnAnchorResolver.SetMessageAttribution(null,
            cards[index].MessageId, member, agent, action, root.MessageId, root.MessageId);
        Attribute(0);
        foreach (var card in cards)
        {
            card.Apply(View(card, false, 1) with { RequesterAgentId = agent });
            group.Append(card);
        }
        var run = group.TimelineItems.OfType<ApprovalRunViewModel>().Single();
        Assert(run.Cards.Count == 5 && group.ChatItems.OfType<ApprovalRunViewModel>().Single().Cards.SequenceEqual(cards.Skip(1))
            && bubble.CurrentEntry is null && bubble.HistoryEntries.Single().Card == cards[0]
            && bubble.ShowsHistoryNavigation && !group.ChatItems.Contains(cards[0]), "one answered approval replaced progress or broke a mixed run");
        Assert(group.ChatStream.ResolveDisplayItem(cards[0].MessageId) == bubble && bubble.CurrentHistoryCard == cards[0],
            "exact approval message did not select history");
        Attribute(1);
        Attribute(2);
        group.RefreshChatStream();
        Assert(bubble.CurrentHistoryCard == cards[0] && group.ChatItems.OfType<InteractionCardViewModel>().SequenceEqual(cards.Skip(3))
            && run.Cards.Count == 5, "late attribution reset selection or hid unrelated approvals");
        Attribute(3);
        Attribute(4);
        group.RefreshChatStream();
        Assert(bubble.TotalEntryCount == 5 && !group.ChatItems.Any(row => row is InteractionCardViewModel or ApprovalRunViewModel)
            && group.TimelineItems.Contains(run), "fully attributed approval run remained in chat or disappeared from the timeline");
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 640, Height = 700, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            Phase1MainWindowFixture.PumpTask(chat.NavigateFromListAsync(new ChatNavigationTarget(InteractionId: cards[3].InteractionId)));
            Drain();
            Assert(bubble.CurrentHistoryCard == cards[3] && Descendants<Border>(chat)
                .Any(b => b.Name == "HistoryCardPanel" && b.DataContext == cards[3] && b.IsVisible),
                "timeline navigation failed to render the recorded tool approval");
            bubble.JumpToLatestCommand.Execute(null);
            Assert(bubble.CurrentEntry is null && bubble.IsViewingLatest, "returning to activity selected an approval");
        }
        finally { window.Close(); }
    }

    private static void CheckCardColumns(bool hideAuthors)
    {
        var friend = WorkPanelChecks.Friend("Morgan", Colors.Teal, Colors.SteelBlue);
        var group = new GroupViewModel("Card columns", "", [Colors.Teal], [friend], new Channel())
            { IsTaskConversation = hideAuthors };
        var now = DateTimeOffset.UtcNow;
        var message = new MessageItemViewModel(friend, "Sample", now) { MessageId = Guid.NewGuid() };
        var single = Card(50);
        var proposal = new ProposalCardViewModel(Guid.NewGuid(), Guid.NewGuid(), friend, "Earlier proposal", now, _ => friend);
        var decision = new ExecutionApprovalCardViewModel(Guid.NewGuid(), Guid.NewGuid(), friend, "Earlier decision", now);
        var root = new MessageItemViewModel(null, "Review", now) { MessageId = Guid.NewGuid(), ReplyCount = 2 };
        var thread = new ThreadViewModel(root, group.Name, new Channel(), _ => []) { IsLoading = false };
        var child = new MessageItemViewModel(friend, "Reply", now) { MessageId = Guid.NewGuid(), ParentMessageId = root.MessageId };
        var nested = Card(51);
        thread.Replies.Add(nested);
        thread.Append(child);
        group.Append(message);
        group.Append(single);
        group.Append(proposal);
        group.Append(decision);
        for (var i = 0; i < 4; i++) group.Append(Card(60 + i));
        group.Append(root);
        group.Thread = thread;
        root.IsThreadFolded = false;
        var run = group.ChatItems.OfType<ApprovalRunViewModel>().Single();
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Height = 910, Width = 980, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var list = history.ActiveList!;
            double Left(ChatItemViewModel model)
            {
                list.ScrollIntoView(model);
                Drain();
                var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(model);
                var surface = model switch
                {
                    MessageItemViewModel => (FrameworkElement)Descendants<Border>(row).Single(b => b.Name == "Bubble"),
                    ApprovalRunViewModel => Descendants<Border>(row).First(b => b.MaxWidth == 600),
                    _ => Descendants<ContentControl>(row).First(c => c.MaxWidth == 600 && c.DataContext == model)
                };
                var left = surface.TranslatePoint(default, list).X;
                Assert(surface.IsVisible && surface.ActualWidth > 0 && left + surface.ActualWidth <= list.ActualWidth + 1,
                    $"clipped {model.GetType().Name} at {list.ActualWidth}");
                return left;
            }
            foreach (var width in new[] { 980, 440 })
            {
                window.Width = width;
                Drain();
                var body = Left(message);
                foreach (var card in new ChatItemViewModel[] { single, proposal, decision, run })
                {
                    var x = Left(card);
                    Assert(Math.Abs(body - x) < 1, $"{card.GetType().Name} starts at {x}, expected {body}");
                }
                var reply = Left(child);
                var nestedLeft = Left(nested);
                Assert(Math.Abs(reply - body - 32) < 1 && Math.Abs(nestedLeft - reply) < 1
                    && list.Items.Cast<object>().Count(item => item == nested) == 1,
                    $"body={body}, reply={reply}, nested={nestedLeft}, child={nested.IsChatChild}, count={list.Items.Cast<object>().Count(item => item == nested)}");
                root.IsThreadFolded = true;
                Drain();
                Assert(!list.Items.Contains(nested) && !list.Items.Contains(child), "fold left a child card visible");
                root.IsThreadFolded = false;
                Drain();
                Console.WriteLine($"PASS: card columns width={width} hideAuthors={hideAuthors} body={body:F1} child={reply:F1}");
            }
        }
        finally { window.Close(); }
    }

    private static void CheckMixedApprovalSequence()
    {
        var group = new GroupViewModel("固定混合审批", "合成测试", [Colors.CadetBlue], [], new Channel());
        var first = Card(20);
        var second = Card(21);
        var pending = Card(22, true);
        var third = Card(23);
        var fourth = Card(24);
        ChatItemViewModel[] raw = [first, second, pending, third, fourth];
        var resets = 0;
        group.TimelineItems.CollectionChanged += (_, args) =>
        {
            if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resets++;
        };
        foreach (var item in raw) group.Items.Add(item);
        Assert(group.Items.SequenceEqual(raw), "approval projection reordered the raw chronological source");
        Assert(group.TimelineItems is [ApprovalRunViewModel, InteractionCardViewModel]
            && ReferenceEquals(group.TimelineItems[1], pending), "a pending approval in the middle must remain visible at the segment's end");
        var run = (ApprovalRunViewModel)group.TimelineItems[0];
        Assert(run.Cards.SequenceEqual([first, second, third, fourth]), "a pending card split contiguous settled approvals into separate groups");

        pending.Apply(View(pending, false, 2));
        Assert(group.TimelineItems is [ApprovalRunViewModel merged] && ReferenceEquals(merged, run)
            && run.Cards.SequenceEqual([first, second, pending, third, fourth]), "settling the middle approval lost the run identity or chronological inner order");

        third.Apply(View(third, false, 2) with { DeliveryState = InteractionDeliveryStates.Failed });
        Assert(group.TimelineItems is [ApprovalRunViewModel, InteractionCardViewModel]
            && ReferenceEquals(group.TimelineItems[1], third) && third.IsDeliveryProblem && !run.Cards.Contains(third),
            "delivery problems must escape the collapsed run and remain individually discoverable");
        pending.Apply(View(pending, true, 3));
        Assert(group.TimelineItems.Count == 3 && ReferenceEquals(group.TimelineItems[1], pending)
            && ReferenceEquals(group.TimelineItems[2], third) && run.Cards.SequenceEqual([first, second, fourth]),
            "pending and failed approvals at the end lost their original relative order");

        var ordinary = new SystemEventViewModel("", "固定普通分隔", DateTimeOffset.UtcNow);
        group.Items.Insert(2, ordinary);
        Assert(!group.TimelineItems.OfType<ApprovalRunViewModel>().Any(), "ordinary messages must split the maximal approval sequence");
        group.Items.Remove(ordinary);
        Assert(group.TimelineItems is [ApprovalRunViewModel, InteractionCardViewModel, InteractionCardViewModel]
            && resets == 0 && group.Items.SequenceEqual(raw), "regrouping reset the visual collection or mutated the raw source");

        var appended = Card(25);
        group.Items.Add(appended);
        Assert(group.TimelineItems.OfType<ApprovalRunViewModel>().Single().Cards.Count == 4
            && ReferenceEquals(group.TimelineItems[^2], pending) && ReferenceEquals(group.TimelineItems[^1], third),
            "a settled append after attention cards must extend their shared run while keeping problems visible at the end");

        CheckChevronRecycle();
    }

    private static void CheckChevronRecycle()
    {
        var group = new GroupViewModel("固定审批回收", "合成测试", [Colors.CadetBlue], [], new Channel());
        var first = Card(40);
        group.Items.Add(first);
        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = view, Width = 800, Height = 700, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            Drain();
            var list = Descendants<ListBox>(view).First();
            var icon = Descendants<HubIcon>(list).FirstOrDefault(item => item.Name == "Chevron");
            Assert(icon is not null, "single approval card has no chevron");
            first.ToggleCard();
            Drain();
            var rotate = icon!.RenderTransform is TransformGroup groupTransform
                ? groupTransform.Children.OfType<RotateTransform>().First()
                : (RotateTransform)icon.RenderTransform;
            Assert(rotate.HasAnimatedProperties, "an expanded approval chevron did not animate");
            for (var index = 41; index < 45; index++) group.Items.Add(Card(index));
            Drain();
            Assert(!rotate.HasAnimatedProperties, "folded approval card kept its chevron rotation clock");
        }
        finally { window.Close(); }
    }
    internal static InteractionCardViewModel Card(int index, bool pending = false)
    {
        var card = new InteractionCardViewModel(Guid.NewGuid(), Guid.NewGuid(), null, $"固定审批 {index}", DateTimeOffset.UtcNow.AddMinutes(index), (_, _) => Task.CompletedTask);
        card.Apply(View(card, pending, 1));
        return card;
    }
    private static InteractionView View(InteractionCardViewModel card, bool pending, int version) => new()
    {
        InteractionId = card.InteractionId, MessageId = card.MessageId, ProjectId = Guid.NewGuid(), RequesterAgentId = Guid.NewGuid(), RequesterConnectorId = Guid.NewGuid(),
        Kind = InteractionKinds.ToolApproval, Title = card.FallbackTitle, Options = [], AllowText = false,
        State = pending ? InteractionStates.Pending : InteractionStates.Answered, Version = version,
        CreatedAt = card.CreatedAt, ExpiresAt = card.CreatedAt.AddHours(1), DeliveryState = pending ? null : InteractionDeliveryStates.Applied,
        Response = pending ? null : new InteractionResponseView { Decision = InteractionDecisions.Approve, OptionIds = [], AnsweredBy = "local_user", AnsweredAt = DateTimeOffset.UtcNow }
    };
    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
    private static void Assert(bool condition, string detail) { if (!condition) throw new InvalidOperationException(detail); }
    private sealed class Channel : IMessageChannel { public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received)); }
}
