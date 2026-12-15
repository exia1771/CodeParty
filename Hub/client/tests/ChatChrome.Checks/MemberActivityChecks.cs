using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Overview;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Receivers;

internal static partial class ConversationBranchChecks
{
    private static void CheckFriendsResizeMeasure()
    {
        var host = new Size(960, 680);
        foreach (var workspaceVisible in new[] { false, true })
        {
            var layout = new OverviewTileLayout();
            if (workspaceVisible) layout.Children.Add(new Border { Height = 50 });
            var friends = new FriendsMeasureProbe();
            OverviewTileLayout.SetRole(friends, OverviewTileRole.Friends);
            layout.Children.Add(friends);
            layout.Measure(host);
            layout.Arrange(new Rect(host));
            var original = layout.BeginInteraction(OverviewTileRole.Friends);
            var workspace = layout.GetTileRect(OverviewTileRole.WorkspaceFiles);

            for (var step = 1; step <= 5; step++)
            {
                friends.MeasuredSizes.Clear();
                var resized = layout.PreviewResize(OverviewTileRole.Friends, original, TileResizeEdge.Left, -step * 8, 0);
                layout.Measure(host);
                layout.Arrange(new Rect(host));
                Assert(friends.MeasuredSizes.SequenceEqual([resized.Size])
                    && layout.GetTileRect(OverviewTileRole.WorkspaceFiles) == workspace,
                    $"resize measured friends more than once or moved the workspace tile (workspace shown: {workspaceVisible})");
                layout.PreviewResize(OverviewTileRole.Friends, original, TileResizeEdge.Left, -step * 8, 0);
                Assert(layout.IsMeasureValid, "an unchanged resize invalidated the overlay");
            }
        }
    }

    private sealed class FriendsMeasureProbe : FrameworkElement
    {
        public List<Size> MeasuredSizes { get; } = [];

        protected override Size MeasureOverride(Size availableSize)
        {
            MeasuredSizes.Add(availableSize);
            return new Size(Math.Min(200, availableSize.Width), Math.Min(360, availableSize.Height));
        }
    }

    private static void CheckMemberActivityAppend()
    {
        var member = WorkPanelChecks.Friend("Synthetic", Colors.Teal, Colors.SteelBlue);
        var group = new GroupViewModel("Synthetic", "", [Colors.Teal], [member], new Channel()) { ProjectId = Guid.NewGuid() };
        var now = DateTimeOffset.UtcNow;
        var anchor = Guid.NewGuid();
        group.DefaultTurnAnchorResolver.SetTurnAttribution(null, member.MembershipId!.Value, member.AgentId!.Value,
            "live", anchor, anchor);
        member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "live", StartedAt = now },
            ReportedAt = now, ExpiresAt = now.AddMinutes(5)
        }, true, now));
        group.Thinking.Update(group.Members);
        var activity = group.ChatStream.ActiveBubbles.Single();
        Assert(activity.UnloadedAnchorMessageId == anchor, "missing anchor was not tracked");
        var broadcasts = 0;
        var taskChanges = 0;
        activity.PropertyChanged += (_, args) => { if (string.IsNullOrEmpty(args.PropertyName)) broadcasts++; };
        activity.BackgroundTasks.CollectionChanged += (_, _) => taskChanges++;

        var other = new MessageItemViewModel(member, "Other", now) { MessageId = Guid.NewGuid() };
        group.Append(other);
        Assert(broadcasts == 0 && taskChanges == 0, $"unrelated message caused {broadcasts} broadcasts and {taskChanges} task changes");

        var target = new MessageItemViewModel(null, "Anchor", now.AddSeconds(1)) { MessageId = anchor };
        group.Append(target);
        Assert(activity.AnchorRootMessageId == anchor && !activity.HasUnloadedAnchor && broadcasts == 1
            && group.Activity.AllRows.Single().LiveActivity == activity
            && group.ChatItems.OfType<MessageItemViewModel>().SequenceEqual([other, target]),
            "arrival of the missing anchor failed to update the member activity or changed message order");
    }

    public static void RunMemberActivity(string? output)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckFriendsResizeMeasure();
        CheckMemberActivityAppend();
        using (var fixture = Phase1MainWindowFixture.Open())
        {
            var chat = fixture.ChatView;
            var group = fixture.Group;
            var panel = chat.MemberPanel!;
            var toggle = (Button)chat.FindName("MembersAndTasksButton");
            if (!panel.IsVisible) Invoke(toggle);
            WaitFor(() => panel.IsVisible, "open member panel");
            var row = group.Activity.AllRows.Single(r => r.Member == fixture.Alice);
            FriendActivityBubbleView Metrics() => Descendants<FriendActivityBubbleView>(panel)
                .Single(v => v.IsVisible && v.DataContext == row.LiveActivity);
            Assert(!Descendants<FriendActivityBubbleView>(chat).Any() && row.LiveActivity is { IsHistoricalSnapshot: false }
                && !group.ChatItems.OfType<FriendActivityBubbleViewModel>().Any(), "activity owner must be the member list");
            Assert(panel.FindName("BackgroundTasksOpenButton") is null
                && !Descendants<Button>(panel).Any(b => b.Name is "OverflowRemoveMember" or "OverflowRowDetail" or "LocateInChatButton"),
                "old all-task, removal, pop-out or chat shortcut remained");
            var metric = Metrics();
            var step = (Button)metric.FindName("StepButton");
            var number = (TextBlock)metric.FindName("StepNumberText");
            var title = (TextBlock)metric.FindName("StepNameText");
            var metrics = (WrapPanel)metric.FindName("RoundMetrics");
            var surface = Descendants<Border>(panel).Single(b => b.Name == "MemberSurface" && b.DataContext == row);
            var wash = Descendants<Border>(panel).Single(b => b.Name == "OverflowWash" && b.DataContext == row);
            var summary = Descendants<TextBlock>(panel).Single(t => t.Name == "OverflowActivityText" && t.DataContext == row);
            var other = Descendants<FriendActivityBubbleView>(panel).Single(v =>
                v.DataContext is FriendActivityBubbleViewModel activity && activity.Member == fixture.Bob);
            Assert(!((Button)other.FindName("StepButton")).IsVisible, "member without a plan reserved a step row");
            var tiles = Descendants<OverviewTileLayout>(fixture.Window).Single(t => t.IsAncestorOf(panel));
            var who = Descendants<Button>(panel).Single(b => b.Name == "OverflowWho" && b.DataContext == row);
            var avatar = Descendants<Avatar>(who).Single();
            var name = Descendants<TextBlock>(panel).Single(t => t.Name == "OverflowName" && t.DataContext == row);
            var turn = Descendants<Button>(panel).Single(b => b.Name == "OverflowRowTurn" && b.DataContext == row);
            var runtimeTip = (ToolTip)who.ToolTip;
            runtimeTip.PlacementTarget = who;
            runtimeTip.IsOpen = true;
            try
            {
                WaitFor(() => ReferenceEquals(runtimeTip.Content, fixture.Alice.RuntimeCard)
                    && Descendants<FrameworkElement>(runtimeTip).Any(e => e.Name == "RuntimeCardRoot"), "member avatar runtime hover card");
            }
            finally
            {
                runtimeTip.IsOpen = false;
                runtimeTip.ClearValue(ToolTip.PlacementTargetProperty);
            }
            var menuAnchor = Descendants<DockPanel>(panel).Single(rowPanel => rowPanel.DataContext == row && rowPanel.ContextMenu is not null);
            var menu = menuAnchor.ContextMenu;
            menu.PlacementTarget = menuAnchor;
            menu.IsOpen = true;
            try
            {
                WaitFor(() => menu.Items.Count > 0, "open member context menu");
                var headers = menu.Items.OfType<MenuItem>().Select(item => item.Header).ToArray();
                Assert(headers.Contains(Loc.T("Member.0564")) && !headers.Contains(Loc.T("Chat.Activity.JumpToBubble"))
                    && !headers.Contains(Loc.T("Chat.0345")) && !headers.Contains(Loc.T("Preview.0266")),
                    "member context menu did not keep details and omit the three conversation shortcuts");
            }
            finally
            {
                menu.IsOpen = false;
                menu.ClearValue(ContextMenu.PlacementTargetProperty);
            }
            var start = tiles.BeginInteraction(OverviewTileRole.Friends);
            foreach (var width in new[] { 320, 420, 680 })
            {
                tiles.PreviewResize(OverviewTileRole.Friends, start, TileResizeEdge.Left, start.Width - width, 0);
                fixture.Window.UpdateLayout();
                Assert(Math.Abs(panel.ActualWidth - width) <= 1, $"member tile resize missed {width}, got {panel.ActualWidth}");
                Phase1MainWindowFixture.Drain();
                Rect Bounds(FrameworkElement element) =>
                    element.TransformToAncestor(panel).TransformBounds(new Rect(element.RenderSize));
                Assert(surface.Background is SolidColorBrush light && light.Color == Colors.White
                    && Bounds(wash).Left == Bounds(surface).Left && wash.ActualWidth <= 100
                    && wash.OpacityMask is LinearGradientBrush fade && fade.GradientStops.Last().Color.A == 0,
                    $"member tint extended beyond the avatar at {width}");
                Assert(step.IsVisible && number.IsVisible && title.IsVisible && title.ActualWidth > 0
                    && number.Text == row.LiveActivity!.StepShortBadge && !string.IsNullOrEmpty(title.Text)
                    && title.Text == row.LiveActivity.StepName && Bounds(number).Right <= Bounds(title).Left
                    && number.FontSize == 14 && title.FontSize == 14
                    && Equals(step.Background, step.FindResource("Brush.AccentSoft"))
                    && Bounds(number).Top < Bounds(title).Bottom && Bounds(title).Top < Bounds(number).Bottom
                    && Bounds(title).Right <= Bounds(step).Right && Bounds(step).Bottom <= Bounds(metrics).Top
                    && (!summary.IsVisible || summary.Text != title.Text), $"step label missing, duplicated or misplaced at {width}");
                Assert(avatar.Size == 40 && name.FontSize == 14 && turn.IsVisible && turn.ActualHeight == 38
                    && Math.Abs(Bounds(turn).Top + turn.ActualHeight / 2 - (Bounds(surface).Top + surface.ActualHeight / 2)) <= 1,
                    $"member avatar, name or turn button did not keep its size and alignment at {width}");
                var badges = new[] { "LiveCacheHitMetric", "ElapsedMetric", "LiveThroughputMetric" }
                    .Select(name => (Border)metric.FindName(name)).ToArray();
                foreach (var badge in badges)
                {
                    var bounds = badge.TransformToAncestor(panel).TransformBounds(new Rect(badge.RenderSize));
                    Assert(badge.IsVisible && bounds.Width > 0 && bounds.Left >= 0 && bounds.Right <= panel.ActualWidth
                        && Descendants<TextBlock>(badge).Any(t => !string.IsNullOrEmpty(t.Text)),
                        $"missing or clipped {badge.Name} at {width} ({bounds}, panel {panel.ActualWidth})");
                }
                Assert(((Border)metric.FindName("LiveContextMetric")).IsVisible == (metric.ActualWidth >= 340),
                    "secondary context failed to adapt to width");
                Phase1MainWindowFixture.SaveElement(panel, output, $"member-live-{width}.png");
            }
            tiles.CancelInteraction(OverviewTileRole.Friends);
            Phase1MainWindowFixture.Drain();
            Invoke((Button)metric.FindName("ToolsCountButton"));
            WaitFor(() => chat.ActivityFlyoutModel is { IsActivityMode: true }, "current tools");
            chat.CloseActivityFlyout(false);
            Invoke(step);
            WaitFor(() => chat.ActivityFlyoutModel is { IsPlanMode: true }, "current plan");
            chat.CloseActivityFlyout(false);
            fixture.SetTheme(HarnessHub.Client.Appearance.ThemeChoice.Dark);
            Phase1MainWindowFixture.Drain();
            Assert(surface.Background is SolidColorBrush dark && dark.Color != Colors.White,
                "member surface ignored dark theme");
            Phase1MainWindowFixture.SaveElement(panel, output, "member-live-dark.png");
            var pending = Descendants<Button>(panel).Single(b => b.Name == "PendingButton" && b.IsVisible);
            Invoke(pending);
            WaitFor(() => !panel.IsVisible, "hide member panel");

            var question = new InteractionCardViewModel(Guid.NewGuid(), Guid.NewGuid(), fixture.Bob,
                "Synthetic choice", DateTimeOffset.UtcNow, (_, _) => Task.CompletedTask);
            question.Apply(new InteractionView
            {
                InteractionId = question.InteractionId, MessageId = question.MessageId, ProjectId = fixture.ProjectId,
                RequesterAgentId = fixture.Bob.AgentId!.Value, RequesterConnectorId = Guid.NewGuid(),
                Kind = InteractionKinds.SingleChoice, Title = question.FallbackTitle,
                Options = [new InteractionOption { OptionId = "one", Label = "One" }], AllowText = false,
                State = InteractionStates.Pending, Version = 1, CreatedAt = question.CreatedAt,
                ExpiresAt = question.CreatedAt.AddHours(1)
            });
            group.Append(question);
            foreach (var card in new[] { fixture.PendingApproval, question })
            {
                Assert(card.IsPending && group.ChatStream.ResolveDisplayItem(card.MessageId) == card,
                    "hidden panel swallowed a pending interaction");
                Pump(chat.NavigateFromListAsync(new ChatNavigationTarget(InteractionId: card.InteractionId)));
                Assert(Descendants<FrameworkElement>(chat).Any(e => e.DataContext == card && e.IsVisible),
                    "pending card did not render at its own position");
            }
            var existing = fixture.DirectReplyToRoot1;
            Pump(chat.NavigateFromListAsync(new ChatNavigationTarget(MessageId: existing.MessageId)));
            Assert(group.ChatStream.ResolveDisplayItem(existing.MessageId!.Value) == existing
                && Descendants<SelectableMessage>(chat).Any(body => body.DataContext == existing && body.IsVisible),
                "trajectory jump missed the original publication");
        }

        using var hub = new BranchHub();
        var conversation = new GroupViewModel("Synthetic", "", [Colors.Teal], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, conversation, Dispatcher.CurrentDispatcher, _ => { });
        hub.SetBaseActiveTurn("小岚", DateTimeOffset.UtcNow.AddSeconds(-8));
        Pump(connection.StartAsync());
        var branches = conversation.Branches!;
        Pump(branches.RefreshAsync());
        _ = conversation.ChatItems;
        ActivityRowViewModel RowForFriend() => conversation.Activity.AllRows.Single(r => r.Name == "小岚");
        WaitFor(() => RowForFriend().LiveActivity is not null, "streaming activity");
        var liveRow = RowForFriend();
        hub.EmitFriendMessage("小岚", hub.B1, "Synthetic final");
        var finalId = hub.Messages[hub.B1].Last().MessageId;
        WaitFor(() => conversation.ChatStream.ResolveDisplayItem(finalId) is MessageItemViewModel, "published message during turn");
        hub.EndBaseActiveTurn("小岚", DateTimeOffset.UtcNow);
        Pump(connection.RefreshAsync());
        WaitFor(() => liveRow.LiveActivity is null, "idle member dropped the previous round");
        Assert(conversation.ChatItems.OfType<MessageItemViewModel>().Count(m => m.MessageId == finalId) == 1,
            "completion lost or duplicated the final publication");
        hub.SetBaseActiveTurn("小岚", DateTimeOffset.UtcNow.AddSeconds(-6), "next-round");
        Pump(connection.RefreshAsync());
        WaitFor(() => RowForFriend().LiveActivity?.ActionId == "next-round", "second turn");
        var prior = RowForFriend();
        var old = prior.LiveActivity!;
        branches.CreateCommand.Execute(null);
        WaitFor(() => !branches.IsBusy && branches.Branches.Any(b => b.BranchId == hub.Created), "create empty branch");
        branches.RequestSwitchCommand.Execute(branches.Branches.Single(b => b.BranchId == hub.Created));
        WaitFor(() => branches.ViewedBranchId == hub.Created && !conversation.ChatStream.ActiveBubbles.Any(), "clear active branch");
        Assert(prior.LiveActivity is null && old.ActivityRow is null && !old.HasTurn && !old.HasElapsed
            && conversation.Activity.AllRows.All(r => r.LiveActivity is null && !r.HasTurn && !r.HasElapsed && !r.HasStep),
            "branch switch retained live data, controls or timer");
        Console.WriteLine("PASS: member activity, primary metrics, tools, plan, timeline navigation, pending cards, final message and branch reset");
    }
}
