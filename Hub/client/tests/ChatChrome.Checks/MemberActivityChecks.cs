using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Overview;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts.Branches;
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
                    && surface.ActualHeight >= 76
                    && Bounds(wash).Left == Bounds(surface).Left && wash.ActualWidth <= 100
                    && wash.OpacityMask is LinearGradientBrush fade && fade.GradientStops.Last().Color.A == 0,
                    $"member tint extended beyond the avatar or row height was too cramped at {width} (height={surface.ActualHeight:0.#})");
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
                    .Select(name => (Button)metric.FindName(name)).ToArray();
                foreach (var badge in badges)
                {
                    var bounds = badge.TransformToAncestor(panel).TransformBounds(new Rect(badge.RenderSize));
                    Assert(badge.IsVisible && bounds.Width > 0 && bounds.Left >= 0 && bounds.Right <= panel.ActualWidth
                        && bounds.Bottom <= Bounds(surface).Bottom + 0.5
                        && Descendants<TextBlock>(badge).Any(t => !string.IsNullOrEmpty(t.Text)),
                        $"missing or clipped {badge.Name} at {width} ({bounds}, panel {panel.ActualWidth})");
                    AssertMemberButtonBorderAndFocus(badge);
                }
                Assert(((Button)metric.FindName("LiveContextMetric")).IsVisible == (metric.ActualWidth >= 340),
                    "secondary context failed to adapt to width");

                if (width == 320)
                {
                    // Narrow window: badges wrap cleanly onto multiple rows and remain clickable via keyboard/invoke.
                    var visibleBadges = metrics.Children.OfType<FrameworkElement>()
                        .SelectMany(child => child is Button b ? new[] { b } : Descendants<Button>(child))
                        .Where(b => b.IsVisible && b.ActualWidth > 0)
                        .ToArray();
                    var wrappedRows = visibleBadges.Select(b => Math.Round(Bounds(b).Top / 10.0)).Distinct().Count();
                    Assert(wrappedRows >= 2, $"narrow member row badges did not wrap at {width} (rows={wrappedRows})");
                    foreach (var chip in visibleBadges)
                    {
                        var chipBounds = Bounds(chip);
                        Assert(chipBounds.Left >= 0 && chipBounds.Right <= panel.ActualWidth + 0.5
                            && chipBounds.Bottom <= Bounds(surface).Bottom + 0.5,
                            $"wrapped badge {chip.Name} clipped in narrow width {width} ({chipBounds})");
                    }
                    var elapsedBadge = (Button)metric.FindName("ElapsedMetric");
                    Invoke(elapsedBadge);
                    WaitFor(() => MetricPopupOf(metric) is { IsOpen: true }, "open wrapped metric popup at narrow width");
                    Invoke(elapsedBadge);
                    WaitFor(() => MetricPopupOf(metric) is not { IsOpen: true }, "toggle wrapped metric popup closed at narrow width");
                }
                Phase1MainWindowFixture.SaveElement(panel, output, $"member-live-{width}.png");
            }
            tiles.CancelInteraction(OverviewTileRole.Friends);
            Phase1MainWindowFixture.Drain();

            // Verify avatar, header icons (+/×) and row-end stop/resume button stay borderless at rest
            // while keeping keyboard focus cues, and keep visible default borders on pill/chip controls.
            AssertBorderlessMemberChromeAndFocus(who);
            AssertBorderlessMemberChromeAndFocus(turn);
            var turnDisc = Descendants<System.Windows.Shapes.Ellipse>(turn).Single(e => e.Name == "TurnDisc");
            Assert(turnDisc.StrokeThickness > 0 && turnDisc.Stroke is SolidColorBrush discStroke && discStroke.Color.A > 0,
                "row-end stop button lost its circular TurnDisc stroke");
            row.SetTurn((MemberTurnAction.Resume, true));
            Phase1MainWindowFixture.Drain();
            Assert(row.TurnAction == "resume" && Descendants<HubIcon>(turn).Single(i => i.Name == "TurnIcon").Kind == "Play",
                "row-end turn button did not switch to resume play glyph");
            AssertBorderlessMemberChromeAndFocus(turn);
            Assert(turnDisc.StrokeThickness > 0 && turnDisc.Stroke is SolidColorBrush resumeDiscStroke && resumeDiscStroke.Color.A > 0,
                "row-end resume button lost its circular TurnDisc stroke");
            Phase1MainWindowFixture.SaveElement(panel, output, "member-live-resume.png");
            row.SetTurn((MemberTurnAction.Stop, true));
            Phase1MainWindowFixture.Drain();
            AssertMemberButtonBorderAndFocus(step);
            AssertMemberButtonBorderAndFocus((Button)metric.FindName("ToolsCountButton"));
            AssertMemberButtonBorderAndFocus((Button)metric.FindName("SubagentsCountButton"));
            AssertBorderlessMemberChromeAndFocus((Button)panel.FindName("OverflowClose"));
            if (panel.FindName("InviteButton") is Button { IsVisible: true } inviteBtn)
            {
                AssertBorderlessMemberChromeAndFocus(inviteBtn);
            }
            var recoverBtn = Descendants<Button>(panel).Single(b => b.Name == "RecoverWorkspace" && b.DataContext == row);
            Assert(recoverBtn.BorderThickness.Left > 0
                && Equals(recoverBtn.BorderBrush, recoverBtn.FindResource("Brush.Warning"))
                && Equals(recoverBtn.Background, recoverBtn.FindResource("Brush.Surface.Sunken")),
                "RecoverWorkspace lost its warning border or sunken background");

            // Verify member area subagent badge opens in-place detail Popup without a close button and closes on blur.
            var subagentsBtn = (Button)metric.FindName("SubagentsCountButton");
            Invoke(subagentsBtn);
            WaitFor(() => panel.TaskDetailPopup.IsOpen && panel.TaskDetailPopup.SubagentContent is not null,
                "open in-place subagent popup from member badge");
            Assert(SubagentActivityWindow.OpenCount == 0
                && ReferenceEquals(panel.TaskDetailPopup.AnchorElement, subagentsBtn)
                && panel.TaskDetailPopup.SubagentContent!.FindName("DetailClose") is null
                && panel.TaskDetailPopup.SubagentContent.FindName("DetailMinimize") is null,
                "member subagent entry did not open a close-button-free in-place popup");
            who.Focus();
            WaitFor(() => !panel.TaskDetailPopup.IsOpen, "subagent popup closes on focus loss");

            // Verify member avatar UIA click & context menu "查看详情" open in-place detail Popup (zero DialogHostWindow),
            // have no close button, retarget cleanly, toggle on re-click, and auto-close on blur / Esc / deactivation.
            var bobRow = group.Activity.AllRows.Single(r => r.Member == fixture.Bob);
            var bobWho = Descendants<Button>(panel).Single(b => b.Name == "OverflowWho" && b.DataContext == bobRow);
            void AssertMemberDetailPopupOpen(MemberViewModel expectedMember, Button expectedAnchor, string context)
            {
                WaitFor(() => panel.MemberDetailPopup.IsOpen && panel.MemberDetailPopup.DetailContent is not null, context);
                Assert(!fixture.Shell.IsMemberDetailOpen
                    && !fixture.Window.OwnedWindows.OfType<DialogHostWindow>().Any()
                    && ReferenceEquals(panel.MemberDetailPopup.Member, expectedMember)
                    && ReferenceEquals(panel.MemberDetailPopup.AnchorElement, expectedAnchor),
                    $"{context}: opened an independent DialogHostWindow or wrong member/anchor");
                var detailContent = panel.MemberDetailPopup.DetailContent!;
                var popupCard = panel.MemberDetailPopup.ContentElement!;
                var memberNameText = (TextBlock)detailContent.FindName("MemberNameText");
                Assert(memberNameText.Text == expectedMember.Name
                    && !Descendants<Button>(popupCard).Any(b => b.Name is "CloseButton" or "MinimizeButton" or "DetailClose" or "DetailMinimize" or "OverflowClose" or "OverflowMinimize"),
                    $"{context}: member detail popup had wrong title or unexpected close/minimize button");
            }

            Invoke(who);
            AssertMemberDetailPopupOpen(fixture.Alice, who, "UIA avatar single click");
            Phase1MainWindowFixture.Drain();
            Phase1MainWindowFixture.SaveElement(panel.MemberDetailPopup.ContentElement!, output, "member-detail-popup-light.png");

            // Retarget directly to another member's avatar without false blur dismissal.
            Invoke(bobWho);
            AssertMemberDetailPopupOpen(fixture.Bob, bobWho, "retarget avatar click to Bob");

            // Re-invoking the same avatar toggles closed.
            Invoke(bobWho);
            WaitFor(() => !panel.MemberDetailPopup.IsOpen, "re-invoking same avatar toggles member detail popup closed");

            // Esc closes member detail popup.
            Invoke(who);
            AssertMemberDetailPopupOpen(fixture.Alice, who, "re-open Alice for Esc check");
            var escTarget = panel.MemberDetailPopup.ContentElement!;
            escTarget.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(escTarget)!, 0, Key.Escape)
            {
                RoutedEvent = UIElement.PreviewKeyDownEvent
            });
            WaitFor(() => !panel.MemberDetailPopup.IsOpen, "Esc closes member detail popup");

            // Right-click context menu "查看详情" on both avatar and member row opens the same in-place Popup.
            foreach (var (target, label) in new (FrameworkElement, string)[] { (who, "avatar context menu"), (menuAnchor, "row context menu") })
            {
                var ctx = target.ContextMenu!;
                ctx.PlacementTarget = target;
                ctx.IsOpen = true;
                WaitFor(() => ctx.Items.Count > 0, $"open {label}");
                var detailMenuItem = ctx.Items.OfType<MenuItem>().Single(item => Equals(item.Header, Loc.T("Member.0564")));
                var invokeProvider = UIElementAutomationPeer.CreatePeerForElement(detailMenuItem)
                    .GetPattern(PatternInterface.Invoke) as IInvokeProvider;
                Assert(invokeProvider is not null, $"{label} 查看详情 missing UIA InvokeProvider");
                invokeProvider!.Invoke();
                AssertMemberDetailPopupOpen(fixture.Alice, who, $"{label} 查看详情");
                if (label == "avatar context menu")
                {
                    step.Focus();
                    WaitFor(() => !panel.MemberDetailPopup.IsOpen, "member detail popup closes on outside keyboard focus");
                }
                else
                {
                    var external = new Window { Width = 180, Height = 120, ShowInTaskbar = false, Title = "Synthetic external focus" };
                    external.Show();
                    try
                    {
                        external.Activate();
                        WaitFor(() => !panel.MemberDetailPopup.IsOpen, "member detail popup closes when host window deactivates");
                    }
                    finally
                    {
                        external.Close();
                        fixture.Window.Activate();
                        Phase1MainWindowFixture.Drain();
                    }
                }
            }

            Invoke((Button)metric.FindName("ToolsCountButton"));
            WaitFor(() => chat.ActivityFlyoutModel is { IsActivityMode: true }, "current tools");
            chat.CloseActivityFlyout(false);
            Invoke(step);
            WaitFor(() => chat.ActivityFlyoutModel is { IsPlanMode: true }, "current plan");
            chat.CloseActivityFlyout(false);
            fixture.SetTheme(HarnessHub.Client.Appearance.ThemeChoice.Dark);
            Phase1MainWindowFixture.Drain();
            var darkSurface = Descendants<Border>(panel).Single(b => b.Name == "MemberSurface" && b.DataContext == row);
            Assert(darkSurface.Background is SolidColorBrush dark && dark.Color != Colors.White,
                "member surface ignored dark theme");
            Phase1MainWindowFixture.SaveElement(panel, output, "member-live-dark.png");
            var darkWho = Descendants<Button>(panel).Single(b => b.Name == "OverflowWho" && b.DataContext == row);
            Invoke(darkWho);
            AssertMemberDetailPopupOpen(fixture.Alice, darkWho, "dark theme member detail popup");
            Phase1MainWindowFixture.Drain();
            Phase1MainWindowFixture.SaveElement(panel.MemberDetailPopup.ContentElement!, output, "member-detail-popup-dark.png");
            panel.CloseMemberDetailPopup(restoreFocus: false);
            WaitFor(() => !panel.MemberDetailPopup.IsOpen, "close dark member detail popup");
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

            CheckPopOutChatWindowRemovalFeedback(fixture);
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
        CheckCurrentActivityLocateAndBranchSwitch(output);
        CheckDelayedRemovePopupIsolation();
        Console.WriteLine("PASS: member activity, current-activity duplicate-text & branch-switch locate, delayed-remove popup isolation, borders/focus/row-height/narrow-wrap, primary metrics, tools, plan, timeline navigation, pending cards, final message and branch reset");
    }

    private static Popup? MetricPopupOf(FriendActivityBubbleView view) =>
        (Popup?)typeof(FriendActivityBubbleView)
            .GetField("metricPopup", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(view);

    private static void AssertBorderlessMemberChromeAndFocus(Button button)
    {
        Assert(button.IsVisible, $"chrome control {button.Name} is not visible");
        var hasOuterBorder = button.BorderThickness.Left > 0
            && button.BorderBrush is SolidColorBrush borderBrush && borderBrush.Color.A > 0;
        var hasRestingFill = button.Background is SolidColorBrush fillBrush && fillBrush.Color.A > 0;
        Assert(!hasOuterBorder && !hasRestingFill,
            $"chrome control {button.Name} must stay borderless/transparent at rest (thickness={button.BorderThickness}, border={button.BorderBrush}, bg={button.Background})");
        Assert(button.FocusVisualStyle is not null, $"chrome control {button.Name} has no FocusVisualStyle");
        var focusBorder = Descendants<Border>(button).FirstOrDefault(b => b.Name == "FocusBorder");
        Assert(focusBorder is not null, $"chrome control {button.Name} lost its template FocusBorder");
        if (!button.IsEnabled) return;
        Assert(button.Focusable && button.IsTabStop, $"chrome control {button.Name} is not keyboard focusable");
        button.Focus();
        Phase1MainWindowFixture.Drain();
        Assert(ReferenceEquals(Keyboard.FocusedElement, button)
            && focusBorder!.BorderBrush is SolidColorBrush focusBrush && focusBrush.Color.A > 0,
            $"chrome control {button.Name} failed to take keyboard focus or show FocusBorder");
    }

    private static void AssertMemberButtonBorderAndFocus(Button button)
    {
        Assert(button.IsVisible && button.Focusable && button.IsTabStop,
            $"clickable control {button.Name} is not keyboard focusable");
        var hasBorder = button.BorderThickness.Left > 0
            && button.BorderBrush is SolidColorBrush brush && brush.Color.A > 0;
        Assert(hasBorder, $"clickable control {button.Name} lacks a visible default border");
        Assert(button.FocusVisualStyle is not null, $"clickable control {button.Name} has no FocusVisualStyle");
        button.Focus();
        Phase1MainWindowFixture.Drain();
        Assert(ReferenceEquals(Keyboard.FocusedElement, button),
            $"clickable control {button.Name} failed to take keyboard focus");
    }

    private static void CheckCurrentActivityLocateAndBranchSwitch(string? output)
    {
        const string duplicateCommand = "dotnet test --nologo --filter DuplicateCommandText";
        using (var fixture = Phase1MainWindowFixture.Open())
        {
            var chat = fixture.ChatView;
            var group = fixture.Group;
            var panel = chat.MemberPanel!;
            var toggle = (Button)chat.FindName("MembersAndTasksButton");
            if (!panel.IsVisible) Invoke(toggle);
            WaitFor(() => panel.IsVisible, "open member panel for current-activity locate");

            var aliceId = fixture.Alice.AgentId!.Value;
            var aliceMem = fixture.Alice.MembershipId!.Value;
            var aliceOwner = new WorkOwner(aliceId, fixture.Alice.Name, fixture.Alice.Initial,
                fixture.Alice.StartColor, fixture.Alice.EndColor, fixture.Alice.AvatarImage, true);
            var branchId = group.Branches?.ViewedBranchId ?? Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;

            void ApplyAliceCommands(IReadOnlyList<ReceiverWorkItem> stepItems)
            {
                group.Work.Apply(
                    new ReceiverWorkListView
                    {
                        ProjectId = fixture.ProjectId,
                        Items =
                        [
                            new ReceiverWorkView
                            {
                                AgentId = aliceId, AgentName = fixture.Alice.Name, MembershipId = aliceMem,
                                BranchId = branchId, SessionKey = "sess-dup-1", Revision = 10, ReceivedAt = now, Current = true,
                                Snapshot = new ReceiverWorkSnapshot
                                {
                                    UpdatedAt = now, Files = [],
                                    Plan =
                                    [
                                        new ReceiverWorkPlanEntry { Id = "p4", Text = "核对重复命令精确定位", Status = ReceiverWorkPlanStatuses.InProgress, StartedAt = now.AddMinutes(-2) }
                                    ],
                                    Steps =
                                    [
                                        new ReceiverWorkStep { PlanEntryId = "p4", Items = stepItems }
                                    ]
                                }
                            }
                        ]
                    },
                    new Dictionary<Guid, WorkOwner> { [aliceId] = aliceOwner });
                Phase1MainWindowFixture.Drain();
            }

            // Case 1: Two activities with identical command text; the second (dup-2) is running.
            ApplyAliceCommands(
            [
                new ReceiverWorkItem { Id = "dup-1", Kind = ReceiverWorkItemKinds.Command, Command = duplicateCommand, Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddSeconds(-40), EndedAt = now.AddSeconds(-30), ExitCode = 0 },
                new ReceiverWorkItem { Id = "dup-2", Kind = ReceiverWorkItemKinds.Command, Command = duplicateCommand, Status = ReceiverWorkItemStatuses.Running, StartedAt = now.AddSeconds(-10) }
            ]);

            var row = group.Activity.AllRows.Single(r => r.Member == fixture.Alice);
            WaitFor(() => row.CanLocateActivity && row.ActivityTarget?.ItemId == "dup-2", "alice duplicate-command target dup-2");
            var summaryBtn = Descendants<Button>(panel).Single(b => b.Name == "CurrentSummaryButton" && b.DataContext == row);
            AssertMemberButtonBorderAndFocus(summaryBtn);

            Invoke(summaryBtn);
            WaitFor(() => chat.ActivityFlyoutModel is { IsActivityMode: true, LocatedItem.Id: "dup-2" }, "locate dup-2 by ID");
            Phase1MainWindowFixture.Drain();
            var flyout = chat.ActivityFlyoutModel!;
            var dup1 = flyout.Entry!.Items.Single(i => i.Id == "dup-1");
            var dup2 = flyout.Entry.Items.Single(i => i.Id == "dup-2");
            Assert(dup1.Command == dup2.Command && dup2.IsExpanded && dup2.IsHighlighted && !dup1.IsExpanded && !dup1.IsHighlighted,
                "duplicate-text locate expanded/highlighted the wrong item for dup-2");
            var flyoutView = (ActivityFlyoutView)chat.FindName("ActivityFlyoutContent");
            var activityItems = (ItemsControl)flyoutView.FindName("ActivityItems");
            var dup2Slot = activityItems.Items.OfType<StableSlot>().Single(s => s.Item is WorkItemViewModel w && w.Id == "dup-2");
            var dup2Container = (FrameworkElement)activityItems.ItemContainerGenerator.ContainerFromItem(dup2Slot);
            Assert(dup2Container is not null && ReferenceEquals(Keyboard.FocusedElement, Descendants<ToggleButton>(dup2Container).First()),
                "locating dup-2 did not realize and focus its row toggle");
            chat.CloseActivityFlyout(false);
            Phase1MainWindowFixture.Drain();

            // Case 2: Older folded command (index 1 of 15) is running while a newer completed command (index 13) shares IDENTICAL text.
            var foldedItems = new List<ReceiverWorkItem>
            {
                new() { Id = "fold-0", Kind = ReceiverWorkItemKinds.Read, Title = "读取索引", Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddSeconds(-120), EndedAt = now.AddSeconds(-118) },
                new() { Id = "dup-older", Kind = ReceiverWorkItemKinds.Command, Command = duplicateCommand, Status = ReceiverWorkItemStatuses.Running, StartedAt = now.AddSeconds(-115) }
            };
            for (var i = 2; i <= 12; i++)
            {
                foldedItems.Add(new ReceiverWorkItem
                {
                    Id = $"mid-{i}", Kind = ReceiverWorkItemKinds.Read, Title = $"检查模块 {i}",
                    Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddSeconds(-110 + i * 5), EndedAt = now.AddSeconds(-109 + i * 5)
                });
            }
            foldedItems.Add(new ReceiverWorkItem { Id = "dup-newer", Kind = ReceiverWorkItemKinds.Command, Command = duplicateCommand, Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddSeconds(-20), EndedAt = now.AddSeconds(-15), ExitCode = 0 });
            foldedItems.Add(new ReceiverWorkItem { Id = "tail-14", Kind = ReceiverWorkItemKinds.Read, Title = "整理结果", Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddSeconds(-10), EndedAt = now.AddSeconds(-8) });

            ApplyAliceCommands(foldedItems);
            WaitFor(() => row.ActivityTarget?.ItemId == "dup-older", "alice older folded duplicate-command target");
            Invoke(summaryBtn);
            WaitFor(() => chat.ActivityFlyoutModel is { IsActivityMode: true, LocatedItem.Id: "dup-older" }, "locate older folded dup-older by ID");
            Phase1MainWindowFixture.Drain();
            var olderFlyout = chat.ActivityFlyoutModel!;
            var olderItem = olderFlyout.Entry!.Items.Single(i => i.Id == "dup-older");
            var newerDupItem = olderFlyout.Entry.Items.Single(i => i.Id == "dup-newer");
            Assert(!olderFlyout.HasHiddenItems && olderFlyout.DisplayItems.Count == 15
                && olderItem.IsExpanded && olderItem.IsHighlighted
                && !newerDupItem.IsExpanded && !newerDupItem.IsHighlighted,
                "folded duplicate-text locate did not unfold or highlighted the wrong duplicate");
            var olderSlot = activityItems.Items.OfType<StableSlot>().Single(s => s.Item is WorkItemViewModel w && w.Id == "dup-older");
            var olderContainer = (FrameworkElement)activityItems.ItemContainerGenerator.ContainerFromItem(olderSlot);
            var activityScroll = Descendants<ScrollViewer>(activityItems).First();
            var olderRect = olderContainer.TransformToAncestor(activityScroll).TransformBounds(new Rect(olderContainer.RenderSize));
            Assert(olderRect.Top >= -2 && olderRect.Top < activityScroll.ViewportHeight,
                $"older located item dup-older was not scrolled into view (rect={olderRect}, viewportH={activityScroll.ViewportHeight})");
            Phase1MainWindowFixture.SaveElement(flyoutView, output, "member-activity-locate-duplicate.png");
            chat.CloseActivityFlyout(false);
        }

        // Case 3: Branch switch closes any open flyout and clicks on the new branch locate the new branch's command (even with identical command text).
        using var hub = new BranchHub();
        var conversation = new GroupViewModel("合成切分支定位", "", [Colors.Teal], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, conversation, Dispatcher.CurrentDispatcher, _ => { });
        var started = DateTimeOffset.UtcNow.AddSeconds(-12);
        hub.SetBaseActiveTurn("小岚", started, "branch1-turn");
        Pump(connection.StartAsync());
        var branches = conversation.Branches!;
        Pump(branches.RefreshAsync());
        var xiaolan = conversation.Members.Single(m => m.Name == "小岚");
        var xiaolanId = xiaolan.AgentId!.Value;
        var xiaolanMem = xiaolan.MembershipId!.Value;
        var xiaolanOwner = new WorkOwner(xiaolanId, xiaolan.Name, xiaolan.Initial, xiaolan.StartColor, xiaolan.EndColor, xiaolan.AvatarImage, true);

        var branch1Work = new ReceiverWorkView
        {
            AgentId = xiaolanId, AgentName = xiaolan.Name, MembershipId = xiaolanMem,
            BranchId = hub.B1, SessionKey = "sess-b1", Revision = 1, ReceivedAt = DateTimeOffset.UtcNow, Current = true,
            Snapshot = new ReceiverWorkSnapshot
            {
                UpdatedAt = DateTimeOffset.UtcNow, Files = [], Plan = [], Steps = [],
                UnplannedActivity = new ReceiverWorkActivity
                {
                    Items =
                    [
                        new ReceiverWorkItem { Id = "b1-cmd", Kind = ReceiverWorkItemKinds.Command, Command = duplicateCommand, Status = ReceiverWorkItemStatuses.Running, StartedAt = started }
                    ]
                }
            }
        };
        hub.WorkItems.Add(branch1Work);
        conversation.Work.Apply(new ReceiverWorkListView { ProjectId = hub.ProjectId, Items = [branch1Work] },
            new Dictionary<Guid, WorkOwner> { [xiaolanId] = xiaolanOwner });

        var host = new SimpleChatHost(conversation);
        var chatView = new ChatView { DataContext = host };
        var overflow = new ActivityOverflowView { Host = host, Group = conversation, FillsHost = true, ShowsClose = false, Width = 364 };
        chatView.MemberPanel = overflow;
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(364) });
        Grid.SetColumn(chatView, 0);
        Grid.SetColumn(overflow, 1);
        grid.Children.Add(chatView);
        grid.Children.Add(overflow);
        var win = new Window { Content = grid, Width = 980, Height = 640, ShowActivated = true, ShowInTaskbar = false, Title = "Synthetic branch-switch locate" };
        win.Show();
        try
        {
            Phase1MainWindowFixture.Drain();
            var b1Row = conversation.Activity.AllRows.Single(r => r.Name == "小岚");
            WaitFor(() => b1Row.CanLocateActivity && b1Row.ActivityTarget?.ItemId == "b1-cmd", "branch 1 activity target");
            var b1Summary = Descendants<Button>(overflow).Single(b => b.Name == "CurrentSummaryButton" && b.DataContext == b1Row);
            Invoke(b1Summary);
            WaitFor(() => chatView.ActivityFlyoutModel is { IsActivityMode: true, LocatedItem.Id: "b1-cmd", Entry.SessionKey: "sess-b1" },
                "branch 1 locate b1-cmd");

            // Switch to Branch 2 (hub.B2): old flyout and member detail popup MUST close automatically.
            var b1Avatar = Descendants<Button>(overflow).Single(b => b.Name == "OverflowWho" && b.DataContext == b1Row);
            Invoke(b1Avatar);
            WaitFor(() => overflow.MemberDetailPopup.IsOpen, "open member detail popup before branch switch");
            branches.RequestSwitchCommand.Execute(branches.Branches.Single(b => b.BranchId == hub.B2));
            WaitFor(() => branches.ViewedBranchId == hub.B2 && chatView.ActivityFlyoutModel is null && !overflow.MemberDetailPopup.IsOpen,
                "switch to branch 2 closes old activity flyout and member detail popup");

            // Branch 2 now runs b2-cmd with the EXACT same command text.
            var b2Start = DateTimeOffset.UtcNow;
            hub.OpenRow("小岚", hub.B2, BranchNativeHistories.New, null);
            hub.SetRowActiveTurn("小岚", hub.B2, b2Start, "branch2-turn");
            var branch2Work = new ReceiverWorkView
            {
                AgentId = xiaolanId, AgentName = xiaolan.Name, MembershipId = xiaolanMem,
                BranchId = hub.B2, SessionKey = "sess-b2", Revision = 2, ReceivedAt = b2Start, Current = true,
                Snapshot = new ReceiverWorkSnapshot
                {
                    UpdatedAt = b2Start, Files = [], Plan = [], Steps = [],
                    UnplannedActivity = new ReceiverWorkActivity
                    {
                        Items =
                        [
                            new ReceiverWorkItem { Id = "b2-cmd", Kind = ReceiverWorkItemKinds.Command, Command = duplicateCommand, Status = ReceiverWorkItemStatuses.Running, StartedAt = b2Start }
                        ]
                    }
                }
            };
            hub.WorkItems.Add(branch2Work);
            Pump(connection.RefreshAsync());
            Pump(branches.RefreshSessionsAsync());
            conversation.Work.Apply(new ReceiverWorkListView { ProjectId = hub.ProjectId, Items = [branch2Work] },
                new Dictionary<Guid, WorkOwner> { [xiaolanId] = xiaolanOwner });
            Phase1MainWindowFixture.Drain();

            var b2Row = conversation.Activity.AllRows.Single(r => r.Name == "小岚");
            WaitFor(() => b2Row.CanLocateActivity && b2Row.ActivityTarget?.ItemId == "b2-cmd", "branch 2 activity target");
            var b2Summary = Descendants<Button>(overflow).Single(b => b.Name == "CurrentSummaryButton" && b.DataContext == b2Row);
            Invoke(b2Summary);
            WaitFor(() => chatView.ActivityFlyoutModel is { IsActivityMode: true, LocatedItem.Id: "b2-cmd", Entry.SessionKey: "sess-b2" },
                "branch 2 click locates b2-cmd (never stale branch 1 b1-cmd)");
            chatView.CloseActivityFlyout(false);
        }
        finally
        {
            win.Close();
        }
    }

    private static void CheckPopOutChatWindowRemovalFeedback(Phase1MainWindowFixture fixture)
    {
        var group = fixture.Group;
        var originalHandler = group.RemoveMemberHandler;
        var pendingRemovals = new Queue<(Guid AgentId, TaskCompletionSource<string?> Tcs)>();
        group.RemoveMemberHandler = agentId =>
        {
            var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingRemovals.Enqueue((agentId, tcs));
            return tcs.Task;
        };

        var popVm = new ChatWindowViewModel(fixture.Shell, group);
        var popWindow = new ChatWindow(popVm) { Width = 1040, Height = 720, ShowInTaskbar = false };
        popWindow.Show();
        popWindow.Activate();
        try
        {
            Phase1MainWindowFixture.Drain();
            var popChat = (ChatView)popWindow.FindName("Chat");
            var popOverview = (OverviewPanel)popWindow.FindName("OverviewPane");
            var popFriends = (ActivityOverflowView)popOverview.FindName("FriendsList");
            if (!popFriends.IsVisible)
            {
                Invoke((Button)popChat.FindName("MembersAndTasksButton"));
                WaitFor(() => popFriends.IsVisible, "show pop-out members tile");
            }

            Button PopAvatarOf(MemberViewModel target) =>
                Descendants<Button>(popFriends).Single(b => b.Name == "OverflowWho" && b.DataContext is ActivityRowViewModel r && ReferenceEquals(r.Member, target));
            void InvokePopRemove()
            {
                var more = Descendants<Button>(popFriends.MemberDetailPopup.DetailContent!).Single(b => b.Name == "MoreActionsButton");
                Invoke(more);
                Phase1MainWindowFixture.Drain();
                var item = more.ContextMenu!.Items.OfType<MenuItem>().Single(m => Equals(m.Header, Loc.T("Member.0562")));
                ((IInvokeProvider)new MenuItemAutomationPeer(item).GetPattern(PatternInterface.Invoke)!).Invoke();
            }

            // 1. Pop-out window removal failure MUST keep the in-place popup open and display the error in place.
            Invoke(PopAvatarOf(fixture.Alice));
            WaitFor(() => popFriends.MemberDetailPopup.IsOpen && ReferenceEquals(popFriends.MemberDetailPopup.Member, fixture.Alice),
                "open Alice detail popup in pop-out ChatWindow");
            Assert(!popVm.IsMemberDetailOpen && !fixture.Shell.IsMemberDetailOpen
                && !popWindow.OwnedWindows.OfType<DialogHostWindow>().Any(),
                "pop-out avatar click opened an independent DialogHostWindow");

            InvokePopRemove();
            WaitFor(() => pendingRemovals.Count == 1, "pop-out removal request started");
            Phase1MainWindowFixture.Drain();
            Assert(popFriends.MemberDetailPopup.IsOpen && ReferenceEquals(popFriends.MemberDetailPopup.Member, fixture.Alice),
                "pop-out member detail popup closed prematurely before removal receipt arrived");

            const string errorText = "synthetic pop-out removal error";
            var (failedId, failedTcs) = pendingRemovals.Dequeue();
            Assert(failedId == fixture.Alice.AgentId, "pop-out removal targeted wrong member");
            failedTcs.SetResult(errorText);
            WaitFor(() => Descendants<TextBlock>(popFriends.MemberDetailPopup.DetailContent!)
                    .Any(t => t.IsVisible && t.Text == errorText),
                "pop-out member detail popup displays removal error in place");
            Assert(popFriends.MemberDetailPopup.IsOpen && ReferenceEquals(popFriends.MemberDetailPopup.Member, fixture.Alice)
                && group.Members.Contains(fixture.Alice),
                "pop-out removal failure closed popup or dropped member from group");

            // 2. Pop-out delayed success receipt for Alice after switching to Bob MUST NOT close Bob's popup.
            InvokePopRemove();
            WaitFor(() => pendingRemovals.Count == 1, "second pop-out removal request started");
            Invoke(PopAvatarOf(fixture.Bob));
            WaitFor(() => popFriends.MemberDetailPopup.IsOpen && ReferenceEquals(popFriends.MemberDetailPopup.Member, fixture.Bob),
                "switch pop-out detail popup to Bob while Alice removal is pending");
            group.Members = group.Members.Where(m => !ReferenceEquals(m, fixture.Alice)).ToArray();
            Phase1MainWindowFixture.Drain();
            Assert(popFriends.MemberDetailPopup.IsOpen && ReferenceEquals(popFriends.MemberDetailPopup.Member, fixture.Bob),
                "pop-out member list update closed Bob's detail popup");
            var (_, successTcs) = pendingRemovals.Dequeue();
            successTcs.SetResult(null);
            Phase1MainWindowFixture.Drain();
            Assert(popFriends.MemberDetailPopup.IsOpen && ReferenceEquals(popFriends.MemberDetailPopup.Member, fixture.Bob),
                "pop-out delayed removal receipt for Alice closed Bob's open detail popup");
        }
        finally
        {
            popWindow.Close();
            popVm.Detach();
            group.RemoveMemberHandler = originalHandler;
        }
    }

    private static void CheckDelayedRemovePopupIsolation()
    {
        var aliceId = Guid.NewGuid();
        var bobId = Guid.NewGuid();
        var carolId = Guid.NewGuid();
        var alice = new MemberViewModel("合成甲", "前端", Colors.IndianRed, Colors.RosyBrown, Presence.Idle, "", []) { AgentId = aliceId, MembershipId = Guid.NewGuid(), Version = 1 };
        var bob = new MemberViewModel("合成乙", "后端", Colors.SteelBlue, Colors.CadetBlue, Presence.Idle, "", []) { AgentId = bobId, MembershipId = Guid.NewGuid(), Version = 1 };
        var carol = new MemberViewModel("合成丙", "测试", Colors.SeaGreen, Colors.MediumSeaGreen, Presence.Idle, "", []) { AgentId = carolId, MembershipId = Guid.NewGuid(), Version = 1 };

        var pendingRemovals = new Dictionary<Guid, TaskCompletionSource<string?>>();
        var group = new GroupViewModel("延迟移除校验群", "", [Colors.Teal], [alice, bob, carol], new Channel())
        {
            ProjectId = Guid.NewGuid(),
            RemoveMemberHandler = agentId =>
            {
                var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                pendingRemovals[agentId] = tcs;
                return tcs.Task;
            }
        };

        var host = new SimpleChatHost(group);
        var overflow = new ActivityOverflowView { Host = host, Group = group, FillsHost = true, ShowsClose = false, Width = 364 };
        var win = new Window { Content = overflow, Width = 420, Height = 560, ShowActivated = true, ShowInTaskbar = false, Title = "Synthetic delayed remove popup isolation" };
        win.Show();
        try
        {
            Phase1MainWindowFixture.Drain();
            Button AvatarOf(MemberViewModel target) =>
                Descendants<Button>(overflow).Single(b => b.Name == "OverflowWho" && b.DataContext is ActivityRowViewModel row && ReferenceEquals(row.Member, target));
            void InvokeRemoveInPopup()
            {
                var more = Descendants<Button>(overflow.MemberDetailPopup.DetailContent!).Single(b => b.Name == "MoreActionsButton");
                Invoke(more);
                Phase1MainWindowFixture.Drain();
                var item = more.ContextMenu!.Items.OfType<MenuItem>().Single(m => Equals(m.Header, Loc.T("Member.0562")));
                ((IInvokeProvider)new MenuItemAutomationPeer(item).GetPattern(PatternInterface.Invoke)!).Invoke();
            }

            // 1. Open A's detail popup and trigger "移出这个群" while receipt is still in flight.
            Invoke(AvatarOf(alice));
            WaitFor(() => overflow.MemberDetailPopup.IsOpen && ReferenceEquals(overflow.MemberDetailPopup.Member, alice),
                "open Alice detail popup for delayed removal");
            InvokeRemoveInPopup();
            WaitFor(() => pendingRemovals.ContainsKey(aliceId), "Alice removal request started");

            // 2. Before A's receipt returns, switch directly to B's detail popup.
            Invoke(AvatarOf(bob));
            WaitFor(() => overflow.MemberDetailPopup.IsOpen && ReferenceEquals(overflow.MemberDetailPopup.Member, bob),
                "switch to Bob detail popup while Alice removal is in flight");

            // 3. Simulate member list updating to drop A: B's detail popup MUST stay open.
            group.Members = [bob, carol];
            Phase1MainWindowFixture.Drain();
            Assert(overflow.MemberDetailPopup.IsOpen && ReferenceEquals(overflow.MemberDetailPopup.Member, bob),
                "updating member list after removing Alice closed Bob's detail popup");

            // 4. Now A's delayed success receipt arrives: MUST NOT close B's detail popup!
            pendingRemovals[aliceId].SetResult(null);
            Phase1MainWindowFixture.Drain();
            Assert(overflow.MemberDetailPopup.IsOpen && ReferenceEquals(overflow.MemberDetailPopup.Member, bob),
                "Alice's delayed removal success receipt closed Bob's open detail popup");

            // 5. Also verify a delayed failure receipt for C does not close or pollute B's popup.
            Invoke(AvatarOf(carol));
            WaitFor(() => overflow.MemberDetailPopup.IsOpen && ReferenceEquals(overflow.MemberDetailPopup.Member, carol),
                "open Carol detail popup for delayed failure check");
            InvokeRemoveInPopup();
            WaitFor(() => pendingRemovals.ContainsKey(carolId), "Carol removal request started");
            Invoke(AvatarOf(bob));
            WaitFor(() => overflow.MemberDetailPopup.IsOpen && ReferenceEquals(overflow.MemberDetailPopup.Member, bob),
                "switch back to Bob while Carol removal is pending");
            pendingRemovals[carolId].SetResult("synthetic delayed failure");
            Phase1MainWindowFixture.Drain();
            Assert(overflow.MemberDetailPopup.IsOpen && ReferenceEquals(overflow.MemberDetailPopup.Member, bob),
                "Carol's delayed removal failure affected Bob's detail popup");
            Assert(!Descendants<TextBlock>(overflow.MemberDetailPopup.DetailContent!)
                    .Any(t => t.IsVisible && t.Text == "synthetic delayed failure"),
                "Carol's delayed removal error leaked into Bob's detail popup");

            // 6. When the initiating popup (B) stays open, its own success receipt MUST still close it.
            InvokeRemoveInPopup();
            WaitFor(() => pendingRemovals.ContainsKey(bobId), "Bob removal request started");
            pendingRemovals[bobId].SetResult(null);
            WaitFor(() => !overflow.MemberDetailPopup.IsOpen,
                "initiating Bob detail popup did not close when its own removal succeeded");
        }
        finally
        {
            win.Close();
        }
    }

    private sealed class SimpleChatHost(GroupViewModel selectedGroup) : IChatHost
    {
        public GroupViewModel? SelectedGroup => selectedGroup;
        public bool IsTilesVisible => true;
        public bool ShowsTilesToggle => false;
        public void ToggleTiles() { }
    }
}
