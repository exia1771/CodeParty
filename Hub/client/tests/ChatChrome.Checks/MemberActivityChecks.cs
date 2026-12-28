using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview;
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
        BackgroundTasksChecks.CheckTurnSubagents();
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
            var step = Descendants<Button>(panel).Single(b => b.Name == "StepButton" && b.DataContext == row);
            var number = Descendants<TextBlock>(step).Single(t => t.Name == "StepNumberText");
            var title = Descendants<TextBlock>(step).Single(t => t.Name == "StepNameText");
            var metrics = (WrapPanel)metric.FindName("RoundMetrics");
            var surface = Descendants<Border>(panel).Single(b => b.Name == "MemberSurface" && b.DataContext == row);
            Assert(!Descendants<Border>(panel).Any(b => b.Name == "OverflowWash"),
                "old gradient OverflowWash remained after Item 6 refresh");
            var summary = Descendants<TextBlock>(panel).SingleOrDefault(t => t.Name == "OverflowActivityText" && t.DataContext == row);
            var bobRowRef = group.Activity.AllRows.Single(r => r.Member == fixture.Bob);
            Assert(!Descendants<Button>(panel).Any(b => b.Name == "StepButton" && b.DataContext == bobRowRef && b.IsVisible),
                "idle or plan-free member reserved a step row");
            var tiles = Descendants<OverviewTileLayout>(fixture.Window).Single(t => t.IsAncestorOf(panel));
            var who = Descendants<Button>(panel).Single(b => b.Name == "OverflowWho" && b.DataContext == row);
            var avatar = Descendants<Avatar>(who).Single();
            var name = Descendants<TextBlock>(panel).Single(t => t.Name == "OverflowName" && t.DataContext == row);
            var turn = Descendants<Button>(panel).Single(b => b.Name == "OverflowRowTurn" && b.DataContext == row);
            var stopSquare = Descendants<Border>(turn).Single(b => b.Name == "TurnStopSquare");
            var runtimeTip = (ToolTip)who.ToolTip;
            runtimeTip.PlacementTarget = who;
            runtimeTip.IsOpen = true;
            try
            {
                WaitFor(() => ReferenceEquals(runtimeTip.Content, fixture.Alice.RuntimeCard)
                    && Descendants<FrameworkElement>(runtimeTip).Any(e => e.Name == "RuntimeCardRoot"), "member avatar runtime hover card");
                var rowRing = Descendants<ContextRing>(who).Single();
                var hoverRing = Descendants<ContextRing>(runtimeTip).Single(g => g.Name == "AvatarContextRing");
                Assert(rowRing.Value.Equals(fixture.Alice.RuntimeCard.Context.UsedShare) &&
                    hoverRing.Value.Equals(rowRing.Value) && hoverRing.IsVisible == fixture.Alice.RuntimeCard.Context.HasWindowUsage,
                    "member and tooltip avatar rings did not follow the displayed context");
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
                Assert(!headers.Contains(Loc.T("Member.0564")) && !headers.Contains(Loc.T("Chat.Activity.JumpToBubble"))
                    && !headers.Contains(Loc.T("Chat.0345")) && !headers.Contains(Loc.T("Preview.0266"))
                    && headers.Contains(MemberSessionAction.Title) && headers.Contains(MemberSessionAction.RetryResumeTitle),
                    "member context menu did not omit removed items or lost existing session actions");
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
                    && surface.ActualHeight >= 68,
                    $"working member card surface lost clean card styling at {width} (height={surface.ActualHeight:0.#})");
                Assert(step.IsVisible && number.IsVisible && title.IsVisible && title.ActualWidth > 0
                    && !string.IsNullOrEmpty(number.Text) && !string.IsNullOrEmpty(title.Text)
                    && title.Text == row.LiveActivity!.StepName && Bounds(number).Right <= Bounds(title).Left + 1
                    && Bounds(number).Top < Bounds(title).Bottom && Bounds(title).Top < Bounds(number).Bottom
                    && Bounds(title).Right <= Bounds(step).Right + 1 && Bounds(step).Bottom <= Bounds(metrics).Top + 1
                    && (summary is null || !summary.IsVisible || summary.Text != title.Text), $"step label missing, duplicated or misplaced at {width}");
                var turnFace = (Border)turn.Template.FindName("Face", turn);
                Assert(avatar.Size == 36 && name.FontSize >= 13 && turn.IsVisible
                    && turn.ActualWidth == 22 && turn.ActualHeight == 22 && turnFace.CornerRadius == new CornerRadius(11),
                    $"member activity did not show the compact round control at {width} (avatar={avatar.Size}, turn={turn.ActualWidth}x{turn.ActualHeight})");
                Point Center(Rect bounds) => new(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
                var avatarBounds = Bounds(avatar);
                var turnBounds = Bounds(turnFace);
                Assert(turnBounds.Top >= avatarBounds.Bottom && Math.Abs(Center(turnBounds).X - Center(avatarBounds).X) <= 0.5,
                    $"round control was not centered under the visible avatar at {width}");
                Assert((Center(Bounds(stopSquare)) - Center(turnBounds)).Length <= 0.25,
                    $"stop glyph was not centered on its circular face at {width}");
                AssertRestingOutline(turn);
                var badges = new[] { "LiveCacheHitMetric", "LiveThroughputMetric" }
                    .Select(n => (Button)metric.FindName(n)).ToArray();
                foreach (var badge in badges)
                {
                    var bounds = badge.TransformToAncestor(panel).TransformBounds(new Rect(badge.RenderSize));
                    Assert(badge.IsVisible && bounds.Width > 0 && bounds.Left >= 0 && bounds.Right <= panel.ActualWidth + 0.5
                        && bounds.Bottom <= Bounds(surface).Bottom + 0.5
                        && Descendants<TextBlock>(badge).Any(t => !string.IsNullOrEmpty(t.Text)),
                        $"missing or clipped {badge.Name} at {width} ({bounds}, panel {panel.ActualWidth})");
                    AssertInlineActionAndFocus(badge, focusOutlineOnly: true);
                }
                Assert(((Button)metric.FindName("LiveContextMetric")).IsVisible,
                    "context metric should stay visible when reported");

                if (width == 320)
                {
                    // Narrow window: inline metrics wrap cleanly without clipping and remain keyboard-activatable.
                    var visibleBadges = metrics.Children.OfType<FrameworkElement>()
                        .SelectMany(child => child is Button b ? new[] { b } : Descendants<Button>(child))
                        .Where(b => b.IsVisible && b.ActualWidth > 0)
                        .ToArray();
                    var wrappedRows = visibleBadges.Select(b => Math.Round(Bounds(b).Top / 10.0)).Distinct().Count();
                    Assert(wrappedRows >= 2, $"narrow member row metrics did not wrap at {width} (rows={wrappedRows})");
                    foreach (var chip in visibleBadges)
                    {
                        var chipBounds = Bounds(chip);
                        Assert(chipBounds.Left >= 0 && chipBounds.Right <= panel.ActualWidth + 0.5
                            && chipBounds.Bottom <= Bounds(surface).Bottom + 0.5,
                            $"wrapped metric {chip.Name} clipped in narrow width {width} ({chipBounds})");
                    }
                    var cacheBadge = (Button)metric.FindName("LiveCacheHitMetric");
                    Invoke(cacheBadge);
                    WaitFor(() => MetricPopupOf(metric) is { IsOpen: true }, "open wrapped metric popup at narrow width");
                    Invoke(cacheBadge);
                    WaitFor(() => MetricPopupOf(metric) is not { IsOpen: true }, "toggle wrapped metric popup closed at narrow width");
                }
                if (width == 420)
                    Phase1MainWindowFixture.SaveElement(panel, output, "member-live-metric-focused.png");
                // Report the normal appearance after focus leaves the metric controls.
                Assert(who.Focus(), "the avatar did not take focus from the metric controls");
                Phase1MainWindowFixture.Drain();
                foreach (var badge in badges) AssertRestingOutline(badge);
                Phase1MainWindowFixture.SaveElement(panel, output, $"member-live-{width}.png");
            }
            tiles.CancelInteraction(OverviewTileRole.Friends);
            Phase1MainWindowFixture.Drain();

            // Verify avatar, header actions, metrics and the circular turn button keep keyboard focus cues.
            AssertBorderlessMemberChromeAndFocus(who);
            AssertInlineActionAndFocus(turn, focusOutlineOnly: true);
            Assert(stopSquare.IsVisible, "working member stop button did not display red square glyph");
            // The fixture still reports Stop. Hold that refresh while inspecting the injected Resume state.
            using (group.BeginMemberUpdate())
            {
                row.SetTurn((MemberTurnAction.Resume, true));
                Phase1MainWindowFixture.Drain();
                Assert(row.TurnAction == "resume" && Descendants<HubIcon>(turn).Single(i => i.Name == "TurnResumeIcon").IsVisible,
                    "the turn button under the avatar did not switch to the resume glyph");
                AssertInlineActionAndFocus(turn, focusOutlineOnly: true);
                Phase1MainWindowFixture.SaveElement(panel, output, "member-live-resume.png");
            }
            Phase1MainWindowFixture.Drain();
            Assert(row.TurnAction == "stop" && stopSquare.IsVisible, "real turn control did not restore Stop");
            AssertInlineActionAndFocus(step);
            AssertRestingOutline(turn);
            AssertInlineActionAndFocus((Button)metric.FindName("ToolsCountButton"), focusOutlineOnly: true);
            AssertInlineActionAndFocus((Button)metric.FindName("SubagentsCountButton"), focusOutlineOnly: true);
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

            // Verify member avatar UIA clicks open an in-place detail Popup (zero DialogHostWindow),
            // have no close button, retarget cleanly, toggle on re-click, and auto-close on blur / Esc / deactivation.
            var bobRow = group.Activity.AllRows.Single(r => r.Member == fixture.Bob);
            var bobWho = Descendants<Button>(panel).Single(b => b.Name == "OverflowWho" && b.DataContext == bobRow);
            void AssertMemberDetailPopupOpen(MemberViewModel expectedMember, Button expectedAnchor, string context)
            {
                WaitFor(() => panel.MemberDetailPopup.IsOpen && panel.MemberDetailPopup.DetailContent is not null
                    && ReferenceEquals(panel.MemberDetailPopup.Member, expectedMember), context);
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

            // Right-click context menu on avatar, member row, and chat message avatar omits 查看详情 / 模型与思考级别 / 授权浏览站点
            // while keeping existing session actions; single-click avatar still opens the in-place Popup and auto-closes on blur / deactivation.
            foreach (var (target, label) in new (FrameworkElement, string)[] { (who, "avatar context menu"), (menuAnchor, "row context menu") })
            {
                var ctx = target.ContextMenu!;
                ctx.PlacementTarget = target;
                ctx.IsOpen = true;
                WaitFor(() => ctx.Items.Count > 0, $"open {label}");
                var headers = ctx.Items.OfType<MenuItem>().Select(item => item.Header).ToArray();
                Assert(!headers.Contains(Loc.T("Member.0564"))
                    && !headers.Contains(Loc.T("Chat.0345"))
                    && !headers.Contains(Loc.T("Preview.0266"))
                    && headers.Contains(MemberSessionAction.Title)
                    && headers.Contains(MemberSessionAction.RetryResumeTitle),
                    $"{label} exposed removed menu items or lost existing session actions");
                ctx.IsOpen = false;
                ctx.ClearValue(ContextMenu.PlacementTargetProperty);
            }

            if (((ChatHistoryHost)chat.FindName("MessageHistory")).ActiveList is { } mainMsgList
                && Descendants<Button>(mainMsgList).FirstOrDefault(b => b.Name == "Avatar" && b.ContextMenu is not null) is { } msgAvatar)
            {
                var msgCtx = msgAvatar.ContextMenu!;
                msgCtx.PlacementTarget = msgAvatar;
                msgCtx.IsOpen = true;
                WaitFor(() => msgCtx.Items.Count > 0, "open chat message avatar context menu");
                var msgHeaders = msgCtx.Items.OfType<MenuItem>().Select(item => item.Header).ToArray();
                Assert(!msgHeaders.Contains(Loc.T("Member.0564"))
                    && !msgHeaders.Contains(Loc.T("Chat.0345"))
                    && !msgHeaders.Contains(Loc.T("Preview.0266"))
                    && msgHeaders.Contains(MemberSessionAction.Title)
                    && msgHeaders.Contains(MemberSessionAction.RetryResumeTitle),
                    "chat message avatar context menu exposed removed items or lost existing session actions");
                msgCtx.IsOpen = false;
                msgCtx.ClearValue(ContextMenu.PlacementTargetProperty);
            }

            Invoke(who);
            AssertMemberDetailPopupOpen(fixture.Alice, who, "open Alice popup for outside-focus blur check");
            step.Focus();
            WaitFor(() => !panel.MemberDetailPopup.IsOpen, "member detail popup closes on outside keyboard focus");

            Invoke(who);
            AssertMemberDetailPopupOpen(fixture.Alice, who, "open Alice popup for host deactivation check");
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

            Invoke((Button)metric.FindName("ToolsCountButton"));
            WaitFor(() => chat.ActivityFlyoutModel is { IsActivityMode: true }, "current tools");
            var livePanel = (ActivityFlyoutView)chat.FindName("ActivityFlyoutContent");
            Assert(chat.ActivityFlyoutModel is { IsHistoricalRound: false }, "live tools were marked as a snapshot");
            Phase1MainWindowFixture.SaveElement(livePanel, output, "member-live-tools.png");
            chat.CloseActivityFlyout(false);
            Invoke(step);
            WaitFor(() => chat.ActivityFlyoutModel is { IsPlanMode: true }, "current plan");
            Phase1MainWindowFixture.SaveElement(livePanel, output, "member-live-plan.png");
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

            if (!panel.IsVisible) Invoke(toggle);
            WaitFor(() => panel.IsVisible, "show main window members for avatar checks");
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
        CheckItem6GroupedMembersSubagentsAndStopFeedback(output);
        CheckUiV13HeaderAvatarAndSections(output);
        CheckPersistentMemberStatusBarAndCompaction(output);
        CheckAvatarOnlyHoverAndUnifiedStatusSync();
        Console.WriteLine("PASS: member activity, persistent status bar & avatar-only hover/unified status sync/compaction, Item 6 grouped working/idle/abnormal/subagents/stop-feedback, UI v13 header hover-border/trash-only/avatar-only/new-session-online/transitions, current-activity duplicate-text & branch-switch locate, delayed-remove popup isolation, borders/focus/row-height/narrow-wrap, primary metrics, tools, plan, timeline navigation, pending cards, final message and branch reset");
    }

    private static void AssertInlineActionAndFocus(Button button, bool focusOutlineOnly = false)
    {
        Assert(button.IsVisible && button.Focusable && button.IsTabStop,
            $"inline action {button.Name} is not keyboard focusable");
        button.Focus();
        Phase1MainWindowFixture.Drain();
        Assert(ReferenceEquals(Keyboard.FocusedElement, button),
            $"inline action {button.Name} failed to take keyboard focus");
        if (focusOutlineOnly)
        {
            var face = (Border)button.Template.FindName("Face", button);
            Assert(button.FocusVisualStyle is null && Equals(face.BorderBrush, button.FindResource("Brush.FocusRing")),
                $"inline action {button.Name} did not use a single template outline for focus");
        }
        else
        {
            Assert(button.FocusVisualStyle is not null, $"inline action {button.Name} has no FocusVisualStyle");
        }
    }

    private static void AssertRestingOutline(Button button)
    {
        var face = (Border)button.Template.FindName("Face", button);
        Assert(!button.IsKeyboardFocused && face.BorderBrush is SolidColorBrush { Color.A: 0 },
            $"{button.Name} kept a visible outline without focus");
    }

    private static Popup? MetricPopupOf(FriendActivityBubbleView view) =>
        view.MetricPopup;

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
            AssertInlineActionAndFocus(summaryBtn);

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
            Phase1MainWindowFixture.SaveElement(flyoutView, output, "member-live-command-expanded.png");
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

    private static void CheckMemberAvatarTargets(Phase1MainWindowFixture fixture, params ActivityOverflowView[] panels)
    {
        static void SendKey(UIElement target, Key key)
        {
            InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target),
                Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent, Source = target });
            Phase1MainWindowFixture.Drain();
        }

        var member = fixture.Charlie;
        var now = DateTimeOffset.UtcNow;
        member.UpdateConnection(1, now, false);
        foreach (var (section, surfaceName, statusName) in new[]
        {
            (MemberListSection.Idle, "MemberSurface", "IdleStatus"),
            (MemberListSection.Working, "MemberSurface", "OverflowStateFallback"),
            (MemberListSection.Abnormal, "AbnormalMemberSurface", "AbnormalStatus")
        })
        {
            var working = section == MemberListSection.Working;
            var expired = section == MemberListSection.Abnormal;
            member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = expired ? ReceiverStatuses.Expired : ReceiverStatuses.Live,
                Session = ReceiverSessionStates.Ready,
                Activity = working ? ReceiverActivities.Responding : ReceiverActivities.Idle,
                ActiveTurn = working ? new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "avatar", StartedAt = now } : null,
                ReportedAt = expired ? now.AddMinutes(-6) : now,
                ExpiresAt = expired ? now.AddMinutes(-1) : now.AddMinutes(5)
            }, true, now));
            fixture.Group.Thinking.Update(fixture.Group.Members);
            Phase1MainWindowFixture.Drain();
            var row = fixture.Group.Activity.AllRows.Single(r => r.Member == member);
            Assert(row.ListSection == section, $"expected {section}, got {row.ListSection}");
            foreach (var panel in panels) CheckRow(panel, row, surfaceName, statusName);
        }
        Console.WriteLine("PASS: MainWindow and ChatWindow idle/working/abnormal avatar hit, hover card, Tab/Enter and passive text/whitespace");

        void CheckRow(ActivityOverflowView panel, ActivityRowViewModel row, string surfaceName, string statusName)
        {
            var host = Window.GetWindow(panel);
            host.Activate();
            Phase1MainWindowFixture.Drain();
            var label = $"{host.GetType().Name} {row.ListSection}";
            var surface = Descendants<Border>(panel).Single(b => b.Name == surfaceName && b.DataContext == row);
            var avatar = Descendants<Button>(surface).Single(b => b.Name == "OverflowWho");
            avatar.BringIntoView();
            Phase1MainWindowFixture.Drain();
            var center = avatar.TranslatePoint(new Point(avatar.ActualWidth / 2, avatar.ActualHeight / 2), surface);
            var hit = surface.InputHitTest(center) as DependencyObject;
            Assert(hit != null && (hit == avatar || avatar.IsAncestorOf(hit)) && avatar.ActualWidth <= 44
                && avatar.Cursor == Cursors.Hand && avatar.ToolTip is ToolTip && avatar.IsTabStop && avatar.Focusable,
                $"{label} lost avatar hit target, pointer, tooltip or tab stop");

            void CheckPassiveHit(Point point, string area)
            {
                var target = surface.InputHitTest(point) as UIElement;
                Assert(target != null, $"{label} had no hit at {area}");
                Assert(surface.ToolTip is null, $"{label} attached a row-level tooltip to {surfaceName}");
                for (DependencyObject? node = target; node is not null && node != panel; node = VisualTreeHelper.GetParent(node))
                {
                    if (node is FrameworkElement element)
                    {
                        Assert(element != avatar && element.Cursor != Cursors.Hand,
                            $"{label} exposed the avatar action or hand cursor at {area}");
                        Assert(element.ToolTip is null, $"{label} exposed a hover card tooltip outside avatar at {area}");
                    }
                }
                foreach (var routedEvent in new[] { Mouse.PreviewMouseDownEvent, Mouse.MouseDownEvent, Mouse.MouseUpEvent })
                    target!.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                        { RoutedEvent = routedEvent });
                Assert(!panel.MemberDetailPopup.IsOpen, $"{label} opened details at {area}");
            }

            foreach (var name in new[] { "OverflowName", statusName })
            {
                var text = Descendants<TextBlock>(surface).Single(t => t.Name == name && t.IsVisible);
                CheckPassiveHit(text.TranslatePoint(new Point(3, text.ActualHeight / 2), surface), name);
            }
            var whitespace = new Point(surface.ActualWidth - 4, surface.ActualHeight / 2);
            CheckPassiveHit(whitespace, "whitespace");

            var rowStatusText = Descendants<TextBlock>(surface).Single(t => t.Name == statusName && t.IsVisible).Text;
            var tip = (ToolTip)avatar.ToolTip;
            tip.PlacementTarget = avatar;
            tip.IsOpen = true;
            WaitFor(() => tip.IsOpen && ReferenceEquals(tip.Content, member.RuntimeCard), $"{label} hover card");
            Phase1MainWindowFixture.Drain();
            var hoverStatus = Descendants<TextBlock>(tip).Single(t => t.Name == "StatusLineText");
            Assert(hoverStatus.Text == rowStatusText || hoverStatus.Text.StartsWith(rowStatusText + " · ", StringComparison.Ordinal),
                $"{label} hover card status '{hoverStatus.Text}' diverged from member row status '{rowStatusText}'");
            tip.IsOpen = false;
            tip.ClearValue(ToolTip.PlacementTargetProperty);
            Invoke(avatar);
            WaitFor(() => panel.MemberDetailPopup.IsOpen && panel.MemberDetailPopup.AnchorElement == avatar
                && panel.MemberDetailPopup.Member == member, $"{label} avatar click");
            Phase1MainWindowFixture.Drain();
            CheckPassiveHit(whitespace, "whitespace after opening");
            Assert(avatar.Focus() && avatar.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous)),
                $"{label} could not move to the preceding tab stop");
            SendKey((UIElement)Keyboard.FocusedElement, Key.Tab);
            Assert(avatar.IsKeyboardFocused, $"{label} Tab missed the avatar");
            SendKey(avatar, Key.Enter);
            WaitFor(() => panel.MemberDetailPopup.IsOpen && panel.MemberDetailPopup.AnchorElement == avatar, $"{label} Enter");
            Invoke(avatar);
            WaitFor(() => !panel.MemberDetailPopup.IsOpen, $"{label} repeated avatar click");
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

            CheckMemberAvatarTargets(fixture, fixture.ChatView.MemberPanel!, popFriends);
            Button PopAvatarOf(MemberViewModel target) =>
                Descendants<Button>(popFriends).Single(b => b.Name == "OverflowWho" && b.DataContext is ActivityRowViewModel r && ReferenceEquals(r.Member, target));
            void InvokePopRemove()
            {
                var remove = Descendants<Button>(popFriends.MemberDetailPopup.DetailContent!).Single(b => b.Name == "RemoveFromGroupButton");
                Assert(remove.IsVisible && remove.IsEnabled && AutomationProperties.GetName(remove) == Loc.T("Member.0562"),
                    "pop-out group removal was not directly accessible");
                Invoke(remove);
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
                var remove = Descendants<Button>(overflow.MemberDetailPopup.DetailContent!).Single(b => b.Name == "RemoveFromGroupButton");
                Assert(remove.IsVisible && remove.IsEnabled, "group removal was not directly accessible");
                Invoke(remove);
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

    /// <summary>
    /// 2026-12-22 Item 6 acceptance: 2 working members (1 with 2 subagents [running + completed],
    /// 1 without subagents & missing throughput hidden), 3 idle + 1 offline members;
    /// verify working/idle section headers with counts, compact 1-line idle rows (no card/gradient),
    /// 4-line working card with split tool counts + inline subagent rows + keyboard stop & confirmation/undo/error feedback,
    /// plus Light / Dark / HighContrast / narrow en-US real WPF captures.
    /// </summary>
    private static void CheckItem6GroupedMembersSubagentsAndStopFeedback(string? output)
    {
        var now = DateTimeOffset.UtcNow;
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var opus = WorkPanelChecks.Friend("Opus", Color.FromRgb(0xB0, 0x7A, 0x3B), Color.FromRgb(0x8C, 0x5C, 0x24));
        var hakimi = WorkPanelChecks.Friend("哈基米", Color.FromRgb(0x6E, 0x7F, 0xD1), Color.FromRgb(0x4E, 0x5F, 0xB1));
        var astra = WorkPanelChecks.Friend("Astra", Color.FromRgb(0x9B, 0x83, 0xD6), Color.FromRgb(0x7B, 0x63, 0xB6));
        var dafeiyu = WorkPanelChecks.Friend("大肥鱼", Color.FromRgb(0x3F, 0x88, 0xB5), Color.FromRgb(0x2B, 0x68, 0x90));
        var xiaohailuo = WorkPanelChecks.Friend("小海螺", Color.FromRgb(0xD0, 0x8B, 0x5B), Color.FromRgb(0xB0, 0x6B, 0x3B));
        var offline = WorkPanelChecks.Friend("Claude Code", Color.FromRgb(0x8A, 0x97, 0xA8), Color.FromRgb(0x6A, 0x77, 0x88));

        static HarnessHub.Contracts.Telemetry.CounterValue C(long v) => new()
        {
            Value = v,
            Quality = HarnessHub.Contracts.Telemetry.MetricQuality.Reported,
            Source = "item6.test"
        };

        var opusExec = Guid.NewGuid();
        opus.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Responding,
            ActivitySince = now.AddSeconds(-134),
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = opusExec, ActionId = "act-opus", StartedAt = now.AddSeconds(-134), NativeProgressAt = now.AddSeconds(-134) },
            Runtime = new ReceiverRuntime
            {
                ObservedAt = now,
                Context = new ReceiverRuntimeContext
                {
                    UsedTokens = C(123_000),
                    WindowTokens = new HarnessHub.Contracts.Telemetry.WindowValue { Value = 1_000_000, Quality = HarnessHub.Contracts.Telemetry.MetricQuality.Reported, Source = "item6.test" },
                    Basis = HarnessHub.Contracts.Telemetry.ContextBasis.EstimatedWindow
                },
                SessionUsage = new ReceiverRuntimeUsage
                {
                    Coverage = "self",
                    InputTokens = C(1_000_000),
                    OutputTokens = C(120_000),
                    CachedInputTokens = C(915_000),
                    ReasoningOutputTokens = C(0)
                },
                OutputThroughput = new ReceiverOutputThroughput
                {
                    SampleId = "tp-opus",
                    TimingBasis = ReceiverTimingBases.TurnElapsed,
                    Scope = ReceiverThroughputScopes.Turn,
                    TokenBasis = ReceiverTokenBases.MainLoopOutput,
                    OutputTokens = C(273),
                    ElapsedMs = C(100_000)
                }
            },
            ReportedAt = now,
            ExpiresAt = now.AddMinutes(5)
        }, true, now));

        var hakimiExec = Guid.NewGuid();
        hakimi.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Responding,
            ActivitySince = now.AddSeconds(-302),
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = hakimiExec, ActionId = "act-hakimi", StartedAt = now.AddSeconds(-302), NativeProgressAt = now.AddSeconds(-302) },
            Runtime = new ReceiverRuntime
            {
                ObservedAt = now,
                Context = new ReceiverRuntimeContext
                {
                    UsedTokens = C(48_000),
                    WindowTokens = new HarnessHub.Contracts.Telemetry.WindowValue { Value = 1_000_000, Quality = HarnessHub.Contracts.Telemetry.MetricQuality.Reported, Source = "item6.test" },
                    Basis = HarnessHub.Contracts.Telemetry.ContextBasis.EstimatedWindow
                },
                SessionUsage = new ReceiverRuntimeUsage
                {
                    Coverage = "self",
                    InputTokens = C(100_000),
                    OutputTokens = C(12_000),
                    CachedInputTokens = C(88_000),
                    ReasoningOutputTokens = C(0)
                }
                // Deliberately omit OutputThroughput to verify missing stats stay hidden!
            },
            ReportedAt = now,
            ExpiresAt = now.AddMinutes(5)
        }, true, now));

        foreach (var idle in new[] { astra, dafeiyu, xiaohailuo })
        {
            idle.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live,
                Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Idle,
                ReportedAt = now,
                ExpiresAt = now.AddMinutes(5)
            }, true, now));
        }

        offline.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Expired,
            Session = ReceiverSessionStates.None,
            Activity = ReceiverActivities.Idle,
            ReportedAt = now.AddMinutes(-15),
            ExpiresAt = now.AddMinutes(-10)
        }, true, now));

        var group = new GroupViewModel("成员活动测试群", "", [Colors.Teal],
            [opus, hakimi, astra, dafeiyu, xiaohailuo, offline], new Channel())
        {
            ProjectId = projectId
        };

        var owners = new Dictionary<Guid, WorkOwner>
        {
            [opus.AgentId!.Value] = new(opus.AgentId!.Value, opus.Name, opus.Initial, opus.StartColor, opus.EndColor, null, true),
            [hakimi.AgentId!.Value] = new(hakimi.AgentId!.Value, hakimi.Name, hakimi.Initial, hakimi.StartColor, hakimi.EndColor, null, true)
        };

        var opusItems = new List<ReceiverWorkItem>();
        for (var i = 0; i < 11; i++)
            opusItems.Add(new ReceiverWorkItem { Id = $"op-cmd-{i}", Kind = ReceiverWorkItemKinds.Command, Command = $"echo cmd-{i}", Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddSeconds(-120 + i * 2), EndedAt = now.AddSeconds(-119 + i * 2) });
        opusItems.Add(new ReceiverWorkItem { Id = "op-cmd-live", Kind = ReceiverWorkItemKinds.Command, Command = "sed -n '1,400p' docs/design/source/list-mode.html", Status = ReceiverWorkItemStatuses.Running, StartedAt = now.AddSeconds(-14) });
        for (var i = 0; i < 9; i++)
            opusItems.Add(new ReceiverWorkItem { Id = $"op-read-{i}", Kind = ReceiverWorkItemKinds.Read, Title = $"read-{i}.cs", Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddSeconds(-100 + i), EndedAt = now.AddSeconds(-99 + i) });
        for (var i = 0; i < 2; i++)
            opusItems.Add(new ReceiverWorkItem { Id = $"op-edit-{i}", Kind = ReceiverWorkItemKinds.Edit, Title = $"edit-{i}.xaml", Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddSeconds(-80 + i), EndedAt = now.AddSeconds(-79 + i) });

        var hakimiItems = new List<ReceiverWorkItem>();
        for (var i = 0; i < 4; i++)
            hakimiItems.Add(new ReceiverWorkItem { Id = $"hk-cmd-{i}", Kind = ReceiverWorkItemKinds.Command, Command = $"npm test {i}", Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddSeconds(-200 + i * 5), EndedAt = now.AddSeconds(-196 + i * 5) });
        hakimiItems.Add(new ReceiverWorkItem { Id = "hk-cmd-live", Kind = ReceiverWorkItemKinds.Command, Command = "npm test -- ui/test/timeline", Status = ReceiverWorkItemStatuses.Running, StartedAt = now.AddSeconds(-41) });
        for (var i = 0; i < 3; i++)
            hakimiItems.Add(new ReceiverWorkItem { Id = $"hk-read-{i}", Kind = ReceiverWorkItemKinds.Read, Title = $"timeline-{i}.ts", Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddSeconds(-150 + i), EndedAt = now.AddSeconds(-149 + i) });

        group.Work.Apply(
            new ReceiverWorkListView
            {
                ProjectId = projectId,
                Items =
                [
                    new ReceiverWorkView
                    {
                        AgentId = opus.AgentId!.Value, AgentName = opus.Name, MembershipId = opus.MembershipId!.Value,
                        BranchId = branchId, SessionKey = "sess-opus", Revision = 1, ReceivedAt = now, Current = true,
                        Snapshot = new ReceiverWorkSnapshot
                        {
                            UpdatedAt = now, Files = [],
                            Plan =
                            [
                                new ReceiverWorkPlanEntry { Id = "s1", Text = "查看现有轨迹设计稿与截图", Status = ReceiverWorkPlanStatuses.InProgress, StartedAt = now.AddSeconds(-134) },
                                new ReceiverWorkPlanEntry { Id = "s2", Text = "设计成员活动卡片", Status = ReceiverWorkPlanStatuses.Pending },
                                new ReceiverWorkPlanEntry { Id = "s3", Text = "核对窄窗与主题", Status = ReceiverWorkPlanStatuses.Pending },
                                new ReceiverWorkPlanEntry { Id = "s4", Text = "运行验证并截图", Status = ReceiverWorkPlanStatuses.Pending }
                            ],
                            Steps = [new ReceiverWorkStep { PlanEntryId = "s1", Items = opusItems }]
                        }
                    },
                    new ReceiverWorkView
                    {
                        AgentId = hakimi.AgentId!.Value, AgentName = hakimi.Name, MembershipId = hakimi.MembershipId!.Value,
                        BranchId = branchId, SessionKey = "sess-hakimi", Revision = 1, ReceivedAt = now, Current = true,
                        Snapshot = new ReceiverWorkSnapshot
                        {
                            UpdatedAt = now, Files = [],
                            Plan =
                            [
                                new ReceiverWorkPlanEntry { Id = "h1", Text = "核实基线", Status = ReceiverWorkPlanStatuses.Completed, StartedAt = now.AddMinutes(-8), CompletedAt = now.AddMinutes(-5) },
                                new ReceiverWorkPlanEntry { Id = "h2", Text = "跑 Receiver 时间线测试", Status = ReceiverWorkPlanStatuses.InProgress, StartedAt = now.AddSeconds(-302) },
                                new ReceiverWorkPlanEntry { Id = "h3", Text = "整理回归报告", Status = ReceiverWorkPlanStatuses.Pending }
                            ],
                            Steps = [new ReceiverWorkStep { PlanEntryId = "h2", Items = hakimiItems }]
                        }
                    }
                ]
            },
            owners);

        var bgViews = new BackgroundTaskView[]
        {
            new()
            {
                AgentId = opus.AgentId!.Value, AgentName = opus.Name, MembershipId = opus.MembershipId!.Value,
                BranchId = Guid.Empty, SessionKey = "sess-opus", ReceivedAt = now, Live = true,
                Task = new ReceiverBackgroundTask
                {
                    Id = "sub-research", Kind = ReceiverBackgroundTaskKinds.Subagent, Title = "research",
                    Detail = "rg -n \"TimelineRow\" Hub/client", Status = ReceiverWorkItemStatuses.Running,
                    ActivityCount = 9, StartedAt = now.AddSeconds(-108), UpdatedAt = now
                }
            },
            new()
            {
                AgentId = opus.AgentId!.Value, AgentName = opus.Name, MembershipId = opus.MembershipId!.Value,
                BranchId = Guid.Empty, SessionKey = "sess-opus", ReceivedAt = now, Live = true,
                Task = new ReceiverBackgroundTask
                {
                    Id = "sub-reviewer", Kind = ReceiverBackgroundTaskKinds.Subagent, Title = "reviewer",
                    Status = ReceiverWorkItemStatuses.Completed, ActivityCount = 4,
                    StartedAt = now.AddSeconds(-130), EndedAt = now.AddSeconds(-98), UpdatedAt = now.AddSeconds(-98)
                }
            }
        };
        group.DefaultTurnAnchorResolver.SetBackgroundTaskAttribution(
            branchId: null, membershipId: opus.MembershipId!.Value, sessionKey: "sess-opus",
            taskId: "sub-research", agentId: opus.AgentId!.Value, actionId: "act-opus",
            sourceMessageId: null, anchorMessageId: null);
        group.DefaultTurnAnchorResolver.SetBackgroundTaskAttribution(
            branchId: null, membershipId: opus.MembershipId!.Value, sessionKey: "sess-opus",
            taskId: "sub-reviewer", agentId: opus.AgentId!.Value, actionId: "act-opus",
            sourceMessageId: null, anchorMessageId: null);
        var bgRows = bgViews.Select(v => HarnessHub.Client.ViewModels.Background.BackgroundTaskRow.Create(v, owners[v.AgentId], now)).ToArray();
        group.Background.Apply(bgViews, bgRows);

        // Wire real ReceiverTurnControlsViewModel via ServiceGateway stub so Stop -> Pause -> Undo Resume & Error feedback run end-to-end.
        var pauseCalls = 0;
        var resumeCalls = 0;
        var failNextPause = false;
        var opusConnector = Guid.NewGuid();
        var hakimiConnector = Guid.NewGuid();
        var opusInstance = Guid.NewGuid();
        var hakimiInstance = Guid.NewGuid();
        var opusStopReceipt = (ReceiverTurnStopView?)null;
        var opusPausedConfirmed = false;

        ReceiverTurnTargetView MakeTarget(MemberViewModel m, Guid execId, string actionId, DateTimeOffset start, Guid connId, Guid instId) => new()
        {
            ProjectId = projectId, ProjectName = group.Name, AgentId = m.AgentId!.Value, AgentName = m.Name,
            MembershipId = m.MembershipId!.Value, ConnectorId = connId, ReceiverInstanceId = instId, Generation = 1,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = execId, ActionId = actionId, StartedAt = start, NativeProgressAt = now },
            CanStop = true
        };

        HarnessHub.Contracts.Queries.MemberView[] SnapshotMembers()
        {
            var opusWs = new ReceiverWorkspaceReport { Generation = 1, RequestId = opus.MembershipId!.Value, State = "ready" };
            var hakimiWs = new ReceiverWorkspaceReport { Generation = 1, RequestId = hakimi.MembershipId!.Value, State = "ready" };
            return
            [
                new HarnessHub.Contracts.Queries.MemberView
                {
                    AgentId = opus.AgentId!.Value, MembershipId = opus.MembershipId!.Value, ParticipationConnectorId = opusConnector,
                    Name = opus.Name, Role = "developer", Responsibilities = "", Permissions = [], Archived = false, Version = 1, ActiveRunCount = 0,
                    Workspace = new ReceiverWorkspaceView { Generation = 1, RequestId = opus.MembershipId!.Value, HistoryAfterEventSeq = 0, State = "ready", Applied = opusWs },
                    Receiver = new ReceiverStatusView
                    {
                        Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready,
                        Activity = opusPausedConfirmed ? ReceiverActivities.Idle : ReceiverActivities.Responding,
                        ActivitySince = now.AddSeconds(-134),
                        ActiveTurn = opusPausedConfirmed ? null : new ReceiverActiveTurn { ExecutionId = opusExec, ActionId = "act-opus", StartedAt = now.AddSeconds(-134), NativeProgressAt = now.AddSeconds(-134) },
                        ReceiverInstanceId = opusInstance,
                        TurnStop = opusStopReceipt,
                        Workspace = opusWs,
                        LastOutcome = opusPausedConfirmed ? new ReceiverOutcome { EventId = Guid.NewGuid(), ActionId = "act-opus", Outcome = ReceiverOutcomes.NoPublicReply, At = DateTimeOffset.UtcNow } : null,
                        Queue = new ReceiverQueueCounts { Queued = 0, InFlight = opusPausedConfirmed ? 0 : 1, WaitingUser = 0, Failed = 0, Unknown = 0 },
                        ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                        Capabilities = new Dictionary<string, ReceiverCapability> { [ReceiverCapabilityKeys.TurnControls] = new() { State = ReceiverCapabilityStates.Supported } }
                    }
                },
                new HarnessHub.Contracts.Queries.MemberView
                {
                    AgentId = hakimi.AgentId!.Value, MembershipId = hakimi.MembershipId!.Value, ParticipationConnectorId = hakimiConnector,
                    Name = hakimi.Name, Role = "developer", Responsibilities = "", Permissions = [], Archived = false, Version = 1, ActiveRunCount = 0,
                    Workspace = new ReceiverWorkspaceView { Generation = 1, RequestId = hakimi.MembershipId!.Value, HistoryAfterEventSeq = 0, State = "ready", Applied = hakimiWs },
                    Receiver = new ReceiverStatusView
                    {
                        Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
                        ActivitySince = now.AddSeconds(-302),
                        ActiveTurn = new ReceiverActiveTurn { ExecutionId = hakimiExec, ActionId = "act-hakimi", StartedAt = now.AddSeconds(-302), NativeProgressAt = now.AddSeconds(-302) },
                        ReceiverInstanceId = hakimiInstance,
                        Workspace = hakimiWs,
                        Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 1, WaitingUser = 0, Failed = 0, Unknown = 0 },
                        ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                        Capabilities = new Dictionary<string, ReceiverCapability> { [ReceiverCapabilityKeys.TurnControls] = new() { State = ReceiverCapabilityStates.Supported } }
                    }
                }
            ];
        }

        ReceiverTurnControlsViewModel? controls = null;
        void SyncControls()
        {
            var targets = new List<ReceiverTurnTargetView>();
            if (!opusPausedConfirmed)
                targets.Add(MakeTarget(opus, opusExec, "act-opus", now.AddSeconds(-134), opusConnector, opusInstance));
            targets.Add(MakeTarget(hakimi, hakimiExec, "act-hakimi", now.AddSeconds(-302), hakimiConnector, hakimiInstance));
            controls!.ApplySnapshot(targets.ToArray(), SnapshotMembers());
        }

        var turnQuery = SearchChecksProxy.Make<HarnessHub.Contracts.IQueryService>((m, _) =>
        {
            if (m.Name == nameof(HarnessHub.Contracts.IQueryService.GetMembersAsync))
                return Task.FromResult(new HarnessHub.Contracts.Queries.MembersResult { Members = SnapshotMembers() });
            throw new NotSupportedException(m.Name);
        });
        var turnCmds = SearchChecksProxy.Make<HarnessHub.Contracts.ICommandService>((m, _) => throw new NotSupportedException(m.Name));
        var turnEvents = SearchChecksProxy.Make<HarnessHub.Contracts.Events.IEventStreamService>((m, _) => throw new NotSupportedException(m.Name));
        var turnAdmin = SearchChecksProxy.Make<HarnessHub.Contracts.IAdminService>((m, args) =>
        {
            if (m.Name == nameof(HarnessHub.Contracts.IAdminService.RequestReceiverTurnStopAsync))
            {
                pauseCalls++;
                if (failNextPause)
                    return Task.FromException<HarnessHub.Contracts.Commands.CommandResult<ReceiverTurnStopView>>(new System.IO.IOException("synthetic pause rejected"));
                var cmd = (HarnessHub.Contracts.Receivers.RequestReceiverTurnStopCommand)args![1]!;
                opusStopReceipt = new ReceiverTurnStopView
                {
                    RequestId = Guid.NewGuid(), MembershipId = cmd.MembershipId, ConnectorId = cmd.ExpectedConnectorId,
                    ReceiverInstanceId = cmd.ExpectedReceiverInstanceId, Generation = cmd.ExpectedGeneration,
                    ExecutionId = cmd.ExpectedExecutionId, ActionId = cmd.ExpectedActionId, State = "requested",
                    RequestedAt = DateTimeOffset.UtcNow, CanResume = false
                };
                return Task.FromResult(new HarnessHub.Contracts.Commands.CommandResult<ReceiverTurnStopView>
                {
                    RequestId = "item6-stop", CommandId = Guid.NewGuid(), Data = opusStopReceipt
                });
            }
            if (m.Name == nameof(HarnessHub.Contracts.IAdminService.ResumeReceiverTurnAsync))
            {
                resumeCalls++;
                var msgId = Guid.NewGuid();
                opusStopReceipt = opusStopReceipt! with { CanResume = false, ResumeMessageId = msgId };
                return Task.FromResult(new HarnessHub.Contracts.Commands.CommandResult<HarnessHub.Contracts.Commands.SendMessageResult>
                {
                    RequestId = "item6-resume", CommandId = Guid.NewGuid(), EventCursor = 10,
                    Data = new HarnessHub.Contracts.Commands.SendMessageResult { MessageId = msgId, ThreadId = msgId, CreatedAt = DateTimeOffset.UtcNow }
                });
            }
            throw new NotSupportedException(m.Name);
        });
        var turnGateway = new ServiceGateway(turnQuery, turnCmds, turnAdmin, turnEvents);
        controls = new ReceiverTurnControlsViewModel(turnGateway, projectId)
        {
            Refresh = () => { SyncControls(); return Task.CompletedTask; }
        };
        group.SetTurnControls(controls);
        SyncControls();

        group.Thinking.Update(group.Members);
        var host = new SimpleChatHost(group);
        var panel = new ActivityOverflowView { Host = host, Group = group, FillsHost = true, ShowsClose = true, Width = 560 };
        var win = new Window { Content = panel, Width = 584, Height = 760, ShowActivated = true, ShowInTaskbar = false, Title = "Item 6 synthetic member list" };
        win.Show();
        win.Activate();
        try
        {
            Phase1MainWindowFixture.Drain();

            // 1. Working / Idle / Abnormal section headers with counts.
            var headers = Descendants<TextBlock>(panel).Where(t => t.Name is "SectionHeaderTitle" or "SectionHeaderCount" && t.IsVisible).Select(t => t.Text).ToArray();
            Assert(headers.SequenceEqual([
                Loc.T("Members.Section.Working"), "2",
                Loc.T("Members.Section.Idle"), "3",
                Loc.T("Members.Section.Abnormal"), "1"
            ]), $"Item 6 working/idle/abnormal section headers mismatch: {string.Join(" | ", headers)}");

            // 2. Working cards = 2, Idle cards = 3 (collapsed task/activity/status bar when no metrics), Abnormal 1-line rows = 1.
            var memberCards = Descendants<Border>(panel).Where(b => b.Name == "MemberSurface" && b.IsVisible).ToArray();
            var workingCards = memberCards.Where(b => b.DataContext is ActivityRowViewModel { IsWorkingSection: true }).ToArray();
            var idleRows = memberCards.Where(b => b.DataContext is ActivityRowViewModel { IsIdleSection: true }).ToArray();
            var abnormalRows = Descendants<Border>(panel).Where(b => b.Name == "AbnormalMemberSurface" && b.IsVisible).ToArray();
            Assert(workingCards.Length == 2 && idleRows.Length == 3 && abnormalRows.Length == 1,
                $"expected 2 working cards + 3 idle cards + 1 compact abnormal row, got {workingCards.Length} + {idleRows.Length} + {abnormalRows.Length}");
            Assert(idleRows.All(r => r.ActualHeight is >= 40 and <= 72
                && !Descendants<Button>(r).Any(btn => btn.Name == "StepButton" && btn.IsVisible)
                && !Descendants<Grid>(r).Any(g => g.Name == "CurrentSummary" && g.IsVisible)
                && !Descendants<FriendActivityBubbleView>(r).Any(v => v.IsVisible))
                && abnormalRows.All(r => r.ActualHeight is >= 36 and <= 52),
                "idle or abnormal member row exceeded compact bounds or showed active task rows");

            // 3. Opus has 2 subagents but only research is running, split tool counts (12/9/2), throughput visible;
            //    Hakimi has 0 subagents (SubagentInlineList collapsed) and missing throughput hidden!
            var opusRow = group.Activity.AllRows.Single(r => r.Member == opus);
            var hakimiRow = group.Activity.AllRows.Single(r => r.Member == hakimi);
            var opusMetric = Descendants<FriendActivityBubbleView>(panel).Single(v => v.DataContext == opusRow.LiveActivity);
            var hakimiMetric = Descendants<FriendActivityBubbleView>(panel).Single(v => v.DataContext == hakimiRow.LiveActivity);

            Assert(opusRow.LiveActivity!.CommandToolCount == 12 && opusRow.LiveActivity.ReadToolCount == 9 && opusRow.LiveActivity.EditToolCount == 2
                && opusRow.LiveActivity.RealSubagentCount == 2
                && opusRow.LiveActivity.SubagentItems is [{ IsLiveRunning: true, Key.TaskId: "sub-research" }]
                && ((ItemsControl)opusMetric.FindName("SubagentInlineList")).IsVisible
                && ((Button)opusMetric.FindName("LiveThroughputMetric")).IsVisible,
                $"Opus working card lost split tool counts, inline subagents or throughput (cmd={opusRow.LiveActivity!.CommandToolCount}, read={opusRow.LiveActivity.ReadToolCount}, edit={opusRow.LiveActivity.EditToolCount}, sub={opusRow.LiveActivity.SubagentItems.Count}, subVis={((ItemsControl)opusMetric.FindName("SubagentInlineList")).IsVisible}, tpVis={((Button)opusMetric.FindName("LiveThroughputMetric")).IsVisible})");

            Assert(hakimiRow.LiveActivity!.CommandToolCount == 5 && hakimiRow.LiveActivity.ReadToolCount == 3 && hakimiRow.LiveActivity.EditToolCount == 0
                && hakimiRow.LiveActivity.SubagentItems.Count == 0
                && !((ItemsControl)hakimiMetric.FindName("SubagentInlineList")).IsVisible
                && !((Button)hakimiMetric.FindName("SubagentsCountButton")).IsVisible
                && !((Button)hakimiMetric.FindName("LiveThroughputMetric")).IsVisible,
                "Hakimi working card showed phantom subagents or missing throughput");

            // Clicking an inline subagent row opens in-place TaskDetailPopup.
            var firstSubBtn = Descendants<Button>(opusMetric).First(b => b.Name == "SubagentInlineRowButton" && b.IsVisible);
            Invoke(firstSubBtn);
            WaitFor(() => panel.TaskDetailPopup.IsOpen && panel.TaskDetailPopup.SubagentContent is not null,
                "clicking inline subagent row opens in-place detail popup");
            panel.CloseTaskDetailPopup(restoreFocus: false);
            WaitFor(() => !panel.TaskDetailPopup.IsOpen, "close inline subagent popup");

            // Save Light / Dark / HighContrast / Narrow en-US real WPF captures before mutating turn state.
            Phase1MainWindowFixture.SaveElement(panel, output, "item6-members-light.png");

            var originalLang = AppLocalization.Current.Choice;
            var darkDict = new ResourceDictionary { Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Palette.Dark.xaml") };
            var hcDict = new ResourceDictionary { Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Palette.HighContrast.xaml") };
            try
            {
                Application.Current.Resources.MergedDictionaries.Add(darkDict);
                Phase1MainWindowFixture.Drain();
                Phase1MainWindowFixture.SaveElement(panel, output, "item6-members-dark.png");
                Application.Current.Resources.MergedDictionaries.Remove(darkDict);

                Application.Current.Resources.MergedDictionaries.Add(hcDict);
                Phase1MainWindowFixture.Drain();
                Phase1MainWindowFixture.SaveElement(panel, output, "item6-members-hc.png");
                Application.Current.Resources.MergedDictionaries.Remove(hcDict);

                AppLocalization.Current.Apply(LanguageChoice.EnUs);
                win.Width = 384;
                panel.Width = 360;
                Phase1MainWindowFixture.Drain();
                panel.UpdateLayout();
                // Verify offline abnormal row and section headers update dynamically to English and subagent spinner stays inside narrow bounds.
                var offlineRow = group.Activity.AllRows.Single(r => r.Member == offline);
                var astraRow = group.Activity.AllRows.Single(r => r.Member == astra);
                var enHeaders = Descendants<TextBlock>(panel).Where(t => t.Name is "SectionHeaderTitle" or "SectionHeaderCount" && t.IsVisible).Select(t => t.Text).ToArray();
                Assert(enHeaders.SequenceEqual([
                    Loc.T("Members.Section.Working"), "2",
                    Loc.T("Members.Section.Idle"), "3",
                    Loc.T("Members.Section.Abnormal"), "1"
                ]) && Loc.T("Members.Section.Abnormal") == "Issues",
                    $"en-US section headers mismatch: {string.Join(" | ", enHeaders)}");
                Assert(offlineRow.IdleStatusText == Loc.T("Member.0212") && offlineRow.IdleStatusText != "失联"
                    && astraRow.IdleStatusText == Loc.T("Member.0246") && astraRow.IdleStatusText == "Online",
                    $"member row status did not localize dynamically on language switch: offline='{offlineRow.IdleStatusText}', astra='{astraRow.IdleStatusText}'");
                var subSpin = Descendants<System.Windows.Shapes.Ellipse>(opusMetric).Single(e => e.Name == "SubagentSpinner" && e.IsVisible);
                var spinBounds = subSpin.TransformToAncestor(panel).TransformBounds(new Rect(subSpin.RenderSize));
                Assert(spinBounds.Right <= panel.ActualWidth - 4,
                    $"narrow member subagent spinner clipped at right edge (bounds={spinBounds}, panelW={panel.ActualWidth})");
                Phase1MainWindowFixture.SaveElement(panel, output, "item6-members-narrow-en.png");
            }
            finally
            {
                Application.Current.Resources.MergedDictionaries.Remove(darkDict);
                Application.Current.Resources.MergedDictionaries.Remove(hcDict);
                AppLocalization.Current.Apply(originalLang);
                win.Width = 584;
                panel.Width = 560;
                Phase1MainWindowFixture.Drain();
            }

            // 4. Keyboard-triggered Stop -> confirmation banner -> confirmed pause -> inline undo "继续" -> error feedback!
            var opusStop = Descendants<Button>(panel).Single(b => b.Name == "OverflowRowTurn" && b.DataContext == opusRow);
            opusStop.Focus();
            Phase1MainWindowFixture.Drain();
            Assert(ReferenceEquals(Keyboard.FocusedElement, opusStop), "Stop button did not take keyboard focus");
            Invoke(opusStop);
            WaitFor(() => pauseCalls == 1 && panel.HasTurnFeedback
                && panel.TurnFeedbackText.Contains("Opus", StringComparison.Ordinal),
                "keyboard Stop did not send pause request or display confirmation feedback");
            Assert(opusRow.ListSection == MemberListSection.Working && opusRow.TurnAction == "stopping",
                "the stop request alone was mistaken for a confirmed pause");

            // Receiver confirms turn interrupted with CanResume -> banner updates to paused + undo "继续" button becomes visible & keyboard-activatable.
            opusPausedConfirmed = true;
            opusStopReceipt = opusStopReceipt! with { State = "interrupted", CompletedAt = DateTimeOffset.UtcNow, CanResume = true };
            SyncControls();
            Phase1MainWindowFixture.Drain();
            WaitFor(() => panel.CanUndoPause && ((Button)panel.FindName("TurnUndoResumeButton")).IsVisible,
                "confirmed pause did not show inline undo Resume feedback button");
            var pausedHeaders = Descendants<TextBlock>(panel)
                .Where(t => t.Name is "SectionHeaderTitle" or "SectionHeaderCount" && t.IsVisible).Select(t => t.Text);
            var play = Descendants<Button>(panel).Single(b => b.Name == "OverflowRowTurn" && b.DataContext == opusRow);
            Assert(opusRow.ListSection == MemberListSection.Paused && !opusRow.IsWorkingSection &&
                play.IsVisible && play.IsEnabled && Descendants<HubIcon>(play).Single(i => i.Name == "TurnResumeIcon").IsVisible &&
                pausedHeaders.SequenceEqual([Loc.T("Members.Section.Working"), "1", Loc.T("Member.0063"), "1",
                    Loc.T("Members.Section.Idle"), "3", Loc.T("Members.Section.Abnormal"), "1"]),
                "confirmed pause did not move exactly one member into a separate section with a resume action");
            Phase1MainWindowFixture.SaveElement(panel, output, "members-paused.png");
            var undoResumeBtn = (Button)panel.FindName("TurnUndoResumeButton");
            undoResumeBtn.Focus();
            Phase1MainWindowFixture.Drain();
            Invoke(undoResumeBtn);
            WaitFor(() => resumeCalls == 1, "keyboard undo Resume button did not trigger resume request");
            Phase1MainWindowFixture.Drain();
            Assert(opusRow.ListSection == MemberListSection.Paused && opusRow.TurnAction == "resuming" &&
                !play.IsEnabled && pausedHeaders.Contains(Loc.T("Member.0063")) &&
                Descendants<TextBlock>(panel).Any(t => t.Name == "ResumePendingText" && t.IsVisible &&
                    t.DataContext == opusRow && t.Text == Loc.T("Members.Turn.Resuming")),
                "resume acceptance moved the row back to work before the receiver started a new execution");
            Phase1MainWindowFixture.SaveElement(panel, output, "members-resuming.png");

            // Failure feedback: next pause fails -> TurnFeedbackBanner displays error state & message.
            failNextPause = true;
            var hakimiStop = Descendants<Button>(panel).Single(b => b.Name == "OverflowRowTurn" && b.DataContext == hakimiRow);
            Invoke(hakimiStop);
            WaitFor(() => panel.HasTurnFeedback && panel.IsTurnFeedbackError
                && panel.TurnFeedbackText.Contains("哈基米", StringComparison.Ordinal),
                "failed Stop request did not show error feedback banner");
        }
        finally
        {
            controls.Dispose();
            win.Close();
        }
    }

    private static void CheckUiV13HeaderAvatarAndSections(string? output)
    {
        var now = DateTimeOffset.UtcNow;
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var connA = Guid.NewGuid();
        var connB = Guid.NewGuid();
        var connC = Guid.NewGuid();
        var connD = Guid.NewGuid();

        // Member A: new branch / new session with live route report projected through BranchReceiverProjection (Activity = UnknownActivity).
        var rawMemberA = new HarnessHub.Contracts.Queries.MemberView
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            ParticipationConnectorId = connA,
            Name = "新会话成员甲",
            Role = "developer",
            Responsibilities = "",
            Permissions = [],
            Archived = false,
            Version = 1,
            ActiveRunCount = 0,
            ActiveConnectorCount = 1,
            ConnectorLastSeenAt = now.AddSeconds(-5),
            Receiver = new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live,
                Session = ReceiverSessionStates.None,
                Activity = ReceiverActivities.Idle,
                ReportedAt = now.AddSeconds(-5),
                ExpiresAt = now.AddMinutes(5)
            }
        };
        var projectedA = BranchReceiverProjection.Member(rawMemberA, new BranchSessionListView { ProjectId = projectId, Items = [], UnsupportedMembershipIds = [] }, branchId, now);
        var memberA = ContractMapping.ToMember(projectedA, []);

        // Member B: brand-new conversation before first per-project ReceiverReport arrives; connector confirmed online recently.
        var memberB = new MemberViewModel("新会话成员乙", "developer", Colors.SteelBlue, Colors.CadetBlue, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            ParticipationConnectorId = connB,
            Version = 1,
            Receiver = ReceiverStatusViewModel.NoInformation
        };
        memberB.UpdateConnection(1, now.AddSeconds(-8), false);

        // Member C: live receiver, but workspace directory is unavailable -> must be in 「异常」, NOT 「工作中」.
        var memberC = new MemberViewModel("目录异常成员丙", "developer", Colors.DarkSeaGreen, Colors.SeaGreen, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            ParticipationConnectorId = connC,
            Version = 1
        };
        memberC.UpdateConnection(1, now.AddSeconds(-4), false);
        memberC.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Idle,
            ReportedAt = now,
            ExpiresAt = now.AddMinutes(5)
        }, true, now));

        // Member D: receiver stopped -> must be in 「异常」.
        var memberD = new MemberViewModel("离线成员丁", "developer", Colors.SlateGray, Colors.DimGray, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            ParticipationConnectorId = connD,
            Version = 1
        };
        memberD.UpdateConnection(1, now.AddMinutes(-20), false);
        memberD.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Stopped,
            Session = ReceiverSessionStates.None,
            Activity = ReceiverActivities.Idle,
            StoppedAt = now.AddMinutes(-3),
            ReportedAt = now.AddMinutes(-3),
            ExpiresAt = now.AddMinutes(-2)
        }, true, now));

        var removeCalls = 0;
        var failRemove = true;
        var group = new GroupViewModel("v13成员验收群", "", [Colors.Teal], [memberA, memberB, memberC, memberD], new Channel())
        {
            ProjectId = projectId,
            RemoveMemberHandler = _ =>
            {
                removeCalls++;
                return Task.FromResult(failRemove ? "synthetic v13 remove failure" : (string?)null);
            }
        };

        var wsVm = new ConversationWorkspaceViewModel(
            new ServiceGateway(
                SearchChecksProxy.Make<HarnessHub.Contracts.IQueryService>((m, _) => throw new NotSupportedException(m.Name)),
                SearchChecksProxy.Make<HarnessHub.Contracts.ICommandService>((m, _) => throw new NotSupportedException(m.Name)),
                SearchChecksProxy.Make<HarnessHub.Contracts.IAdminService>((m, _) => throw new NotSupportedException(m.Name)),
                SearchChecksProxy.Make<HarnessHub.Contracts.Events.IEventStreamService>((m, _) => throw new NotSupportedException(m.Name))),
            projectId);
        group.SetWorkspaceSessions(wsVm);

        void ApplyCWorkspace(string state, long generation, string? errorCode = null)
        {
            var reqId = Guid.NewGuid();
            var ws = new ReceiverWorkspaceView
            {
                BranchId = branchId,
                Generation = generation,
                RequestId = reqId,
                HistoryAfterEventSeq = 0,
                RequestedPath = "/missing/worktree",
                State = state,
                Applied = new ReceiverWorkspaceReport
                {
                    BranchId = branchId,
                    Generation = generation,
                    RequestId = reqId,
                    State = state,
                    ErrorCode = errorCode
                }
            };
            wsVm.ApplyMembers([
                new HarnessHub.Contracts.Queries.MemberView
                {
                    AgentId = memberC.AgentId!.Value,
                    MembershipId = memberC.MembershipId!.Value,
                    ParticipationConnectorId = connC,
                    Name = memberC.Name,
                    Role = "developer",
                    Responsibilities = "",
                    Permissions = [],
                    Archived = false,
                    Version = 1,
                    ActiveRunCount = 0,
                    Workspace = ws
                }
            ]);
            memberC.UpdateWorkspace(ws);
        }

        ApplyCWorkspace("failed", 1, "directory_unavailable");

        var editInvocations = 0;
        var host = new V13ChatHost(group, () => editInvocations++);
        var panel = new ActivityOverflowView { Host = host, Group = group, FillsHost = true, ShowsClose = true, Width = 360 };
        var win = new Window { Content = panel, Width = 384, Height = 640, ShowActivated = true, ShowInTaskbar = false, Title = "UI v13 member list & header check" };
        win.Show();
        win.Activate();
        try
        {
            Phase1MainWindowFixture.Drain();

            string[] VisibleHeaders() => Descendants<TextBlock>(panel)
                .Where(t => t.Name is "SectionHeaderTitle" or "SectionHeaderCount" && t.IsVisible)
                .Select(t => t.Text)
                .ToArray();

            ActivityRowViewModel RowOf(MemberViewModel target) => group.Activity.AllRows.Single(r => ReferenceEquals(r.Member, target));

            // 1. Initial new-session grouping: Idle (2: A & B both showing 在线), Abnormal (2: C directory_unavailable & D stopped), Working absent.
            var rowA = RowOf(memberA);
            var rowB = RowOf(memberB);
            var rowC = RowOf(memberC);
            var rowD = RowOf(memberD);
            Assert(rowA.ListSection == MemberListSection.Idle && rowA.IdleStatusText == Loc.T("Member.0246")
                && rowB.ListSection == MemberListSection.Idle && rowB.IdleStatusText == Loc.T("Member.0246")
                && rowC.ListSection == MemberListSection.Abnormal && rowC.HasWorkspaceWarning && rowC.InlineText == Loc.T("Chat.0797")
                && rowD.ListSection == MemberListSection.Abnormal && rowD.IdleStatusText == Loc.T("Chat.0083"),
                $"v13 initial section/status mismatch: A=({rowA.ListSection},{rowA.IdleStatusText}), B=({rowB.ListSection},{rowB.IdleStatusText}), C=({rowC.ListSection},{rowC.InlineText}), D=({rowD.ListSection},{rowD.IdleStatusText})");
            Assert(VisibleHeaders().SequenceEqual([Loc.T("Members.Section.Idle"), "2", Loc.T("Members.Section.Abnormal"), "2"]),
                $"v13 initial headers mismatch: {string.Join(" | ", VisibleHeaders())}");

            // Compact rows keep their text and independent actions outside the avatar.
            var surfaceA = Descendants<Border>(panel).Single(b => b.Name == "MemberSurface" && ReferenceEquals(b.DataContext, rowA));
            var whoA = Descendants<Button>(surfaceA).Single(b => b.Name == "OverflowWho");
            Assert(!whoA.IsAncestorOf(Descendants<TextBlock>(surfaceA).Single(t => t.Name == "OverflowName")),
                "idle member name remained inside the avatar button");

            var surfaceC = Descendants<Border>(panel).Single(b => b.Name == "AbnormalMemberSurface" && ReferenceEquals(b.DataContext, rowC));
            var whoC = Descendants<Button>(surfaceC).Single(b => b.Name == "OverflowWho");
            var recoverC = Descendants<Button>(surfaceC).Single(b => b.Name == "RecoverWorkspace");
            var warningLineC = Descendants<TextBlock>(surfaceC).Single(t => t.Name == "WorkspaceWarningLine");
            var textGroupC = Descendants<DockPanel>(surfaceC).Single(d => d.Name == "AbnormalTextGroup");
            Assert(!whoC.IsAncestorOf(textGroupC) && !whoC.IsAncestorOf(recoverC)
                && recoverC.IsVisible && warningLineC.IsVisible && warningLineC.Text == Loc.T("Chat.0797"),
                "abnormal member text or recovery button overlapped the avatar entry");
            var textRectC = textGroupC.TransformToAncestor(surfaceC).TransformBounds(new Rect(textGroupC.RenderSize));
            var recoverRectC = recoverC.TransformToAncestor(surfaceC).TransformBounds(new Rect(recoverC.RenderSize));
            Assert(textRectC.Right <= recoverRectC.Left + 0.5,
                $"abnormal row text overlapped RecoverWorkspace button (textRight={textRectC.Right:0.#}, recoverLeft={recoverRectC.Left:0.#})");

            // Open the avatar popup and verify the header buttons.
            FocusCue.Current.SetValue(FocusCue.IsKeyboardNavigationProperty, false);
            Invoke(whoA);
            WaitFor(() => panel.MemberDetailPopup.IsOpen && ReferenceEquals(panel.MemberDetailPopup.Member, memberA),
                "open member detail popup from the avatar");
            var detail = panel.MemberDetailPopup.DetailContent!;
            var editBtn = (Button)detail.FindName("EditFriendButton");
            var removeBtn = (Button)detail.FindName("RemoveFromGroupButton");
            Assert(editBtn.IsVisible && removeBtn.IsVisible, "EditFriendButton or RemoveFromGroupButton not visible in group member detail");

            // Verify hover-only border on Edit & Remove buttons (resting/mouse-focus has transparent Face border and collapsed FocusBorder).
            static object? SetterResourceKey(object? value) => value switch
            {
                DynamicResourceExtension ext => ext.ResourceKey,
                null => null,
                _ => value.GetType().GetProperty("ResourceKey", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(value)
            };
            static void AssertHoverOnlyBorderButton(Button button, string expectedHoverBrushKey)
            {
                var face = (Border)button.Template.FindName("Face", button);
                var focusBorder = (Border)button.Template.FindName("FocusBorder", button);
                Assert(face.BorderBrush is SolidColorBrush { Color.A: 0 },
                    $"{button.Name} showed a non-transparent resting border ({face.BorderBrush})");
                Assert(focusBorder.Visibility == Visibility.Collapsed,
                    $"{button.Name} showed FocusBorder without keyboard navigation");
                var hasHoverBorderTrigger = button.Template.Triggers.OfType<Trigger>().Any(trigger =>
                    trigger.Property == UIElement.IsMouseOverProperty && Equals(trigger.Value, true)
                    && trigger.Setters.OfType<Setter>().Any(setter =>
                        setter.TargetName == "Face" && setter.Property == Border.BorderBrushProperty
                        && Equals(SetterResourceKey(setter.Value), expectedHoverBrushKey)));
                Assert(hasHoverBorderTrigger && button.FindResource(expectedHoverBrushKey) is SolidColorBrush { Color.A: > 0 },
                    $"{button.Name} missing IsMouseOver border highlight trigger for {expectedHoverBrushKey}");
            }
            AssertHoverOnlyBorderButton(editBtn, "Brush.Accent");
            AssertHoverOnlyBorderButton(removeBtn, "Brush.Danger");

            // Verify RemoveFromGroupButton is trash icon only, preserves accessible name/tooltip & original error/success feedback.
            var removeIcons = Descendants<HubIcon>(removeBtn).ToArray();
            var removeTexts = Descendants<TextBlock>(removeBtn).ToArray();
            Assert(removeIcons.Length == 1 && removeIcons[0].Kind == "Trash" && removeTexts.Length == 0
                && AutomationProperties.GetName(removeBtn) == Loc.T("Member.0562")
                && Equals(removeBtn.ToolTip, Loc.T("Member.0563")),
                $"RemoveFromGroupButton did not become trash-icon-only or lost accessible metadata (icons={removeIcons.Length}, texts={removeTexts.Length}, name='{AutomationProperties.GetName(removeBtn)}')");

            Invoke(removeBtn);
            WaitFor(() => removeCalls == 1 && ((TextBlock)detail.FindName("DetailErrorText")) is { IsVisible: true, Text: "synthetic v13 remove failure" },
                "RemoveFromGroupButton lost in-place error feedback");
            Assert(panel.MemberDetailPopup.IsOpen, "failed removal unexpectedly closed member detail popup");

            // Keyboard navigation activates FocusBorder cleanly on both Edit and Remove buttons.
            FocusCue.Current.SetValue(FocusCue.IsKeyboardNavigationProperty, true);
            foreach (var btn in new[] { editBtn, removeBtn })
            {
                Keyboard.Focus(btn);
                Phase1MainWindowFixture.Drain();
                var focusBorder = (Border)btn.Template.FindName("FocusBorder", btn);
                Assert(btn.IsEnabled && btn.IsKeyboardFocused && focusBorder.Visibility == Visibility.Visible
                    && Equals(focusBorder.BorderBrush, btn.FindResource("Brush.FocusRing")),
                    $"{btn.Name} lost keyboard navigation FocusBorder (enabled={btn.IsEnabled}, focused={btn.IsKeyboardFocused}, vis={focusBorder.Visibility}, border={focusBorder.BorderBrush})");
            }
            FocusCue.Current.SetValue(FocusCue.IsKeyboardNavigationProperty, false);
            Phase1MainWindowFixture.Drain();
            Phase1MainWindowFixture.SaveElement(panel.MemberDetailPopup.ContentElement!, output, "ui-v13-member-detail-header.png");

            // Re-invoking the same avatar toggles the popup closed.
            Invoke(whoA);
            WaitFor(() => !panel.MemberDetailPopup.IsOpen, "re-invoking avatar did not toggle member detail popup closed");

            // Verify EditFriendButton command wiring works via the same header button.
            Invoke(whoA);
            WaitFor(() => panel.MemberDetailPopup.IsOpen && ReferenceEquals(panel.MemberDetailPopup.Member, memberA),
                "re-open member detail popup for edit command check");
            var editBtn2 = (Button)panel.MemberDetailPopup.DetailContent!.FindName("EditFriendButton");
            Invoke(editBtn2);
            WaitFor(() => editInvocations == 1 && !panel.MemberDetailPopup.IsOpen,
                "EditFriendButton did not invoke host editor command and close popup");

            // 3. Online -> Offline transitions: A expires (失联), B connector goes stale (没连上) -> Idle disappears, Abnormal becomes 4.
            memberA.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Expired,
                Session = ReceiverSessionStates.None,
                Activity = ReceiverActivities.Idle,
                ReportedAt = now.AddMinutes(-10),
                ExpiresAt = now.AddMinutes(-5)
            }, true, now));
            memberB.UpdateConnection(1, now.AddMinutes(-15), false);
            Phase1MainWindowFixture.Drain();
            Assert(rowA.ListSection == MemberListSection.Abnormal && rowA.IdleStatusText == Loc.T("Member.0212")
                && rowB.ListSection == MemberListSection.Abnormal && rowB.IdleStatusText == Loc.T("Member.0210")
                && VisibleHeaders().SequenceEqual([Loc.T("Members.Section.Abnormal"), "4"]),
                $"online->offline transition mismatch: A=({rowA.ListSection},{rowA.IdleStatusText}), B=({rowB.ListSection},{rowB.IdleStatusText}), headers=[{string.Join(" | ", VisibleHeaders())}]");

            // 3b. Explicit abnormal precedence (pending / resume signals): 「目录不可用」 must stay in 「异常」
            //     (with WorkspaceWarningLine + RecoverWorkspace) even when a previous round left pending interactions
            //     or a resume-turn control; similarly a stopped member with a stale resume turn must stay in 「异常」.
            var pendingCardC = new InteractionCardViewModel(Guid.NewGuid(), Guid.NewGuid(), memberC,
                "Synthetic pending while dir unavailable", now, (_, _) => Task.CompletedTask);
            pendingCardC.Apply(new InteractionView
            {
                InteractionId = pendingCardC.InteractionId,
                MessageId = pendingCardC.MessageId,
                ProjectId = projectId,
                RequesterAgentId = memberC.AgentId!.Value,
                RequesterConnectorId = connC,
                Kind = InteractionKinds.Confirm,
                Title = "确认",
                Options = [],
                AllowText = false,
                State = InteractionStates.Pending,
                Version = 1,
                CreatedAt = now,
                ExpiresAt = now.AddHours(1)
            });
            group.Append(pendingCardC);
            _ = group.ChatItems;
            Phase1MainWindowFixture.Drain();

            Assert(!rowC.IsWorking && !rowC.HasTurn && rowC.LiveActivity is { HasPendingInteractions: true }
                && rowC.HasWorkspaceWarning && rowC.HasWorkspaceFailure
                && rowC.IsAbnormalSection && !rowC.IsWorkingSection && rowC.ListSection == MemberListSection.Abnormal
                && VisibleHeaders().SequenceEqual([Loc.T("Members.Section.Abnormal"), "4"]),
                $"directory_unavailable with pending interaction failed to stay in Abnormal: C=(work={rowC.IsWorking}, turn={rowC.HasTurn}, pending={rowC.LiveActivity?.HasPendingInteractions}, section={rowC.ListSection}), headers=[{string.Join(" | ", VisibleHeaders())}]");

            rowC.SetTurn((MemberTurnAction.Resume, true));
            rowD.SetTurn((MemberTurnAction.Resume, true));
            Phase1MainWindowFixture.Drain();
            Assert(rowC.HasTurn && rowC.LiveActivity is { HasPendingInteractions: true }
                && rowC.IsAbnormalSection && !rowC.IsWorkingSection && rowC.ListSection == MemberListSection.Abnormal
                && rowD.HasTurn && rowD.IsAbnormalSection && !rowD.IsWorkingSection && rowD.ListSection == MemberListSection.Abnormal
                && VisibleHeaders().SequenceEqual([Loc.T("Members.Section.Abnormal"), "4"]),
                $"explicit abnormal did not override resume/pending signals: C=(turn={rowC.HasTurn}, pending={rowC.LiveActivity?.HasPendingInteractions}, section={rowC.ListSection}), D=(turn={rowD.HasTurn}, section={rowD.ListSection}), headers=[{string.Join(" | ", VisibleHeaders())}]");
            var abnormalSurfaceC = Descendants<Border>(panel).Single(b => b.Name == "AbnormalMemberSurface" && ReferenceEquals(b.DataContext, rowC));
            var abnormalWarnC = Descendants<TextBlock>(abnormalSurfaceC).Single(t => t.Name == "WorkspaceWarningLine");
            var abnormalRecoverC = Descendants<Button>(abnormalSurfaceC).Single(b => b.Name == "RecoverWorkspace");
            Assert(abnormalWarnC.IsVisible && abnormalWarnC.Text == Loc.T("Chat.0797") && abnormalRecoverC.IsVisible,
                "abnormal row with stale resume/pending signals lost its directory_unavailable warning or RecoverWorkspace button");

            // The turn and directory recovery buttons have independent hit targets.
            var turnC = Descendants<Button>(abnormalSurfaceC).Single(b => b.Name == "OverflowRowTurn");
            var requests = new List<(ActivityRowViewModel Row, string? Action)>();
            panel.TurnRequested += row => requests.Add((row, row.TurnAction));
            Rect Bounds(FrameworkElement child) =>
                child.TransformToAncestor(abnormalSurfaceC).TransformBounds(new Rect(child.RenderSize));
            var turnBounds = Bounds(turnC);
            var hit = abnormalSurfaceC.InputHitTest(new Point(turnBounds.Left + turnBounds.Width / 2,
                turnBounds.Top + turnBounds.Height / 2)) as DependencyObject;
            Assert(turnC.IsVisible && turnC.IsEnabled && !whoC.IsAncestorOf(turnC)
                && hit != null && (hit == turnC || turnC.IsAncestorOf(hit))
                && Bounds(textGroupC).Right <= turnBounds.Left && turnBounds.Right <= Bounds(abnormalRecoverC).Left
                && AutomationProperties.GetName(turnC) == rowC.TurnTip && Equals(turnC.ToolTip, rowC.TurnTip)
                && Descendants<HubIcon>(turnC).Single(i => i.Name == "TurnResumeIcon").IsVisible,
                "abnormal resume action was obscured, overlapped recovery, or lost its accessible label");
            Phase1MainWindowFixture.SaveElement(panel, output, "ui-v13-abnormal-turn.png");
            Invoke(turnC);
            Phase1MainWindowFixture.Drain();
            Assert(requests.Count == 1 && requests[0] == (rowC, "resume") && !panel.MemberDetailPopup.IsOpen,
                "abnormal resume did not target its own row exclusively");
            rowC.SetTurn((MemberTurnAction.Resuming, false));
            Phase1MainWindowFixture.Drain();
            Assert(!turnC.IsEnabled && turnC.IsVisible && Equals(turnC.ToolTip, rowC.TurnTip),
                "pending resume remained actionable or lost its feedback");
            rowC.SetTurn((MemberTurnAction.Stop, true));
            Phase1MainWindowFixture.Drain();
            Assert(turnC.IsEnabled && Descendants<Border>(turnC).Single(b => b.Name == "TurnStopSquare").IsVisible,
                "abnormal row did not switch to the available stop action");
            Invoke(turnC);
            Phase1MainWindowFixture.Drain();
            Assert(requests.Count == 2 && requests[1] == (rowC, "stop") && panel.HasTurnFeedback
                && !panel.MemberDetailPopup.IsOpen, "abnormal stop opened details or missed the turn handler");

            // Clear stale signals before verifying clean directory recovery to Idle ("在线").
            pendingCardC.Apply(new InteractionView
            {
                InteractionId = pendingCardC.InteractionId,
                MessageId = pendingCardC.MessageId,
                ProjectId = projectId,
                RequesterAgentId = memberC.AgentId!.Value,
                RequesterConnectorId = connC,
                Kind = InteractionKinds.Confirm,
                Title = "确认",
                Options = [],
                AllowText = false,
                State = InteractionStates.Answered,
                Version = 2,
                CreatedAt = now,
                ExpiresAt = now.AddHours(1)
            });
            _ = group.ChatItems;
            rowC.SetTurn((MemberTurnAction.None, false));
            rowD.SetTurn((MemberTurnAction.None, false));
            Phase1MainWindowFixture.Drain();
            Assert(!turnC.IsVisible && abnormalRecoverC.IsVisible,
                "clearing turn state left a stale action or hid directory recovery");

            // 4. Directory recovery: C recovers to ready -> moves from Abnormal to Idle ("在线"), counts become Idle 1 / Abnormal 3.
            ApplyCWorkspace("ready", 2);
            Phase1MainWindowFixture.Drain();
            Assert(rowC.ListSection == MemberListSection.Idle && !rowC.HasWorkspaceWarning && rowC.IdleStatusText == Loc.T("Member.0246")
                && VisibleHeaders().SequenceEqual([Loc.T("Members.Section.Idle"), "1", Loc.T("Members.Section.Abnormal"), "3"]),
                $"directory recovery mismatch: C=({rowC.ListSection},{rowC.IdleStatusText}), headers=[{string.Join(" | ", VisibleHeaders())}]");

            // 5. Member C starts working -> moves to Working 1 (Idle disappears, Abnormal stays 3).
            memberC.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live,
                Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Responding,
                ActivitySince = now.AddSeconds(-5),
                ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "v13-work", StartedAt = now.AddSeconds(-5), NativeProgressAt = now.AddSeconds(-5) },
                ReportedAt = now,
                ExpiresAt = now.AddMinutes(5)
            }, true, now));
            group.Thinking.Update(group.Members);
            Phase1MainWindowFixture.Drain();
            Assert(rowC.ListSection == MemberListSection.Working
                && VisibleHeaders().SequenceEqual([Loc.T("Members.Section.Working"), "1", Loc.T("Members.Section.Abnormal"), "3"]),
                $"working transition mismatch: C={rowC.ListSection}, headers=[{string.Join(" | ", VisibleHeaders())}]");

            var surfaceWorkC = Descendants<Border>(panel).Single(b => b.Name == "MemberSurface" && ReferenceEquals(b.DataContext, rowC));
            var nameWorkC = Descendants<TextBlock>(surfaceWorkC).Single(t => t.Name == "OverflowName");
            nameWorkC.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Mouse.MouseDownEvent });
            nameWorkC.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Mouse.MouseUpEvent });
            Assert(!panel.MemberDetailPopup.IsOpen, "working member name opened the detail popup after switching sections");

            // 5b. Explicit abnormal precedence while working: directory_unavailable combined with active working,
            //     resume-turn and pending-interaction signals must move C from 「工作中」 into 「异常」 immediately
            //     (still displaying 「目录不可用」 and RecoverWorkspace) and recover back to 「工作中」 once ready.
            var pendingCardC2 = new InteractionCardViewModel(Guid.NewGuid(), Guid.NewGuid(), memberC,
                "Synthetic pending while working and dir unavailable", now, (_, _) => Task.CompletedTask);
            pendingCardC2.Apply(new InteractionView
            {
                InteractionId = pendingCardC2.InteractionId,
                MessageId = pendingCardC2.MessageId,
                ProjectId = projectId,
                RequesterAgentId = memberC.AgentId!.Value,
                RequesterConnectorId = connC,
                Kind = InteractionKinds.Confirm,
                Title = "确认",
                Options = [],
                AllowText = false,
                State = InteractionStates.Pending,
                Version = 1,
                CreatedAt = now,
                ExpiresAt = now.AddHours(1)
            });
            group.Append(pendingCardC2);
            _ = group.ChatItems;
            ApplyCWorkspace("failed", 3, "directory_unavailable");
            rowC.SetTurn((MemberTurnAction.Resume, true));
            Phase1MainWindowFixture.Drain();

            Assert(rowC.IsWorking && rowC.HasTurn && rowC.LiveActivity is { HasPendingInteractions: true }
                && rowC.HasWorkspaceFailure && !rowC.HasWorkspaceWarning
                && rowC.IsAbnormalSection && !rowC.IsWorkingSection && rowC.ListSection == MemberListSection.Abnormal
                && VisibleHeaders().SequenceEqual([Loc.T("Members.Section.Abnormal"), "4"]),
                $"directory_unavailable did not move working/resume/pending row to Abnormal: C=(work={rowC.IsWorking}, turn={rowC.HasTurn}, pending={rowC.LiveActivity?.HasPendingInteractions}, fail={rowC.HasWorkspaceFailure}, section={rowC.ListSection}), headers=[{string.Join(" | ", VisibleHeaders())}]");
            var workingAbnormalSurfaceC = Descendants<Border>(panel).Single(b => b.Name == "AbnormalMemberSurface" && ReferenceEquals(b.DataContext, rowC));
            var workingAbnormalWarnC = Descendants<TextBlock>(workingAbnormalSurfaceC).Single(t => t.Name == "WorkspaceWarningLine");
            var workingAbnormalRecoverC = Descendants<Button>(workingAbnormalSurfaceC).Single(b => b.Name == "RecoverWorkspace");
            Assert(workingAbnormalWarnC.IsVisible && workingAbnormalWarnC.Text == Loc.T("Chat.0797") && workingAbnormalRecoverC.IsVisible,
                "working row moved to Abnormal by directory_unavailable did not render 目录不可用 + RecoverWorkspace");

            // Recover directory while still working -> returns to Working cleanly.
            pendingCardC2.Apply(new InteractionView
            {
                InteractionId = pendingCardC2.InteractionId,
                MessageId = pendingCardC2.MessageId,
                ProjectId = projectId,
                RequesterAgentId = memberC.AgentId!.Value,
                RequesterConnectorId = connC,
                Kind = InteractionKinds.Confirm,
                Title = "确认",
                Options = [],
                AllowText = false,
                State = InteractionStates.Answered,
                Version = 2,
                CreatedAt = now,
                ExpiresAt = now.AddHours(1)
            });
            _ = group.ChatItems;
            rowC.SetTurn((MemberTurnAction.None, false));
            ApplyCWorkspace("ready", 4);
            Phase1MainWindowFixture.Drain();
            Assert(rowC.ListSection == MemberListSection.Working && !rowC.HasWorkspaceFailure
                && VisibleHeaders().SequenceEqual([Loc.T("Members.Section.Working"), "1", Loc.T("Members.Section.Abnormal"), "3"]),
                $"directory recovery while working did not return row C to Working: C={rowC.ListSection}, headers=[{string.Join(" | ", VisibleHeaders())}]");

            // 6. All abnormal members recover and C finishes -> Idle 4, Abnormal & Working headers disappear.
            foreach (var m in new[] { memberA, memberB, memberC, memberD })
            {
                m.UpdateConnection(1, now, false);
                m.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
                {
                    Status = ReceiverStatuses.Live,
                    Session = ReceiverSessionStates.Ready,
                    Activity = ReceiverActivities.Idle,
                    ReportedAt = now,
                    ExpiresAt = now.AddMinutes(5)
                }, true, now));
            }
            group.Thinking.Update(group.Members);
            Phase1MainWindowFixture.Drain();
            WaitFor(() => rowC.ListSection == MemberListSection.Idle, "working member settles to idle");
            Assert(VisibleHeaders().SequenceEqual([Loc.T("Members.Section.Idle"), "4"]),
                $"final all-online headers mismatch: {string.Join(" | ", VisibleHeaders())}");

            Phase1MainWindowFixture.SaveElement(panel, output, "ui-v13-members-all-online.png");

            // 7. Verify RemoveFromGroupButton successful removal closes the detail popup cleanly.
            failRemove = false;
            var whoD = Descendants<Button>(panel).Single(b => b.Name == "OverflowWho" && ReferenceEquals(b.DataContext, rowD));
            Invoke(whoD);
            WaitFor(() => panel.MemberDetailPopup.IsOpen && ReferenceEquals(panel.MemberDetailPopup.Member, memberD),
                "open member D detail popup for successful removal");
            var removeBtnD = (Button)panel.MemberDetailPopup.DetailContent!.FindName("RemoveFromGroupButton");
            Invoke(removeBtnD);
            WaitFor(() => removeCalls == 2 && !panel.MemberDetailPopup.IsOpen,
                "successful RemoveFromGroupButton click did not invoke handler and close popup");
        }
        finally
        {
            FocusCue.Current.SetValue(FocusCue.IsKeyboardNavigationProperty, false);
            win.Close();
        }
    }

    private static void CheckPersistentMemberStatusBarAndCompaction(string? output)
    {
        var now = DateTimeOffset.UtcNow;
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();

        static MemberViewModel MakeMember(string name, Color start, Color end) => new(
            name, "developer", start, end, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            ParticipationConnectorId = Guid.NewGuid()
        };

        static HarnessHub.Contracts.Telemetry.CounterValue C(long v) => new()
        {
            Value = v,
            Quality = HarnessHub.Contracts.Telemetry.MetricQuality.Reported,
            Source = "status-bar.test"
        };

        static ReceiverRuntime MakeRuntime(DateTimeOffset at, long used, long window, long? compactions, long? cachedInput = 16000, long? inputTokens = 20000, long? outTokens = 900, long? elapsedMs = 20000) => new()
        {
            ObservedAt = at,
            Context = new ReceiverRuntimeContext
            {
                UsedTokens = C(used),
                WindowTokens = new HarnessHub.Contracts.Telemetry.WindowValue
                {
                    Value = window,
                    Quality = HarnessHub.Contracts.Telemetry.MetricQuality.Reported,
                    Source = "status-bar.test"
                },
                Basis = HarnessHub.Contracts.Telemetry.ContextBasis.EstimatedWindow,
                CompactionCount = compactions
            },
            SessionUsage = cachedInput is not null && inputTokens is not null ? new ReceiverRuntimeUsage
            {
                Coverage = "self",
                InputTokens = C(inputTokens.Value),
                CachedInputTokens = C(cachedInput.Value),
                OutputTokens = C(outTokens ?? 400),
                ReasoningOutputTokens = C(0)
            } : null,
            OutputThroughput = outTokens is not null && elapsedMs is not null ? new ReceiverOutputThroughput
            {
                SampleId = $"tp-{at.ToUnixTimeMilliseconds()}",
                TimingBasis = ReceiverTimingBases.TurnElapsed,
                Scope = ReceiverThroughputScopes.Turn,
                TokenBasis = ReceiverTokenBases.MainLoopOutput,
                OutputTokens = C(outTokens.Value),
                ElapsedMs = C(elapsedMs.Value)
            } : null
        };

        var alpha = MakeMember("阿尔法", Colors.CadetBlue, Colors.SteelBlue);
        var beta = MakeMember("贝塔", Colors.MediumPurple, Colors.SlateBlue);
        var gamma = MakeMember("伽马", Colors.SeaGreen, Colors.Teal);

        void ReportState(MemberViewModel target, bool working, ReceiverRuntime? runtime, string? actionId = null, long generation = 1, string sessionState = ReceiverSessionStates.Ready)
        {
            var ws = new ReceiverWorkspaceReport { Generation = generation, RequestId = target.MembershipId!.Value, State = "ready" };
            target.UpdateConnection(1, now, working);
            target.UpdateWorkspace(new ReceiverWorkspaceView { Generation = generation, RequestId = target.MembershipId!.Value, HistoryAfterEventSeq = 0, State = "ready", Applied = ws });
            target.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live,
                Session = sessionState,
                Activity = working ? ReceiverActivities.Responding : ReceiverActivities.Idle,
                ActivitySince = working ? now.AddSeconds(-30) : null,
                ActiveTurn = working ? new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = actionId ?? "act-1", StartedAt = now.AddSeconds(-30), NativeProgressAt = now.AddSeconds(-25) } : null,
                LastOutcome = !working && actionId is not null ? new ReceiverOutcome { EventId = Guid.NewGuid(), ActionId = actionId, Outcome = ReceiverOutcomes.Replied, At = DateTimeOffset.UtcNow } : null,
                Workspace = ws,
                Runtime = runtime,
                ReportedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            }, true, DateTimeOffset.UtcNow));
        }

        ReportState(alpha, working: false, runtime: null);
        ReportState(beta, working: false, runtime: null);
        ReportState(gamma, working: false, runtime: null);

        var group = new GroupViewModel("常驻状态栏测试群", "", [Colors.Teal], [alpha, beta, gamma], new Channel())
        {
            ProjectId = projectId
        };
        group.Thinking.Update(group.Members);
        _ = group.ChatItems;

        var host = new SimpleChatHost(group);
        var panel = new ActivityOverflowView { Host = host, Group = group, FillsHost = true, ShowsClose = true, Width = 440 };
        var win = new Window { Content = panel, Width = 468, Height = 720, ShowActivated = true, ShowInTaskbar = false, Title = "Persistent member status bar check" };
        win.Show();
        win.Activate();
        try
        {
            Phase1MainWindowFixture.Drain();

            var rowAlpha = group.Activity.AllRows.Single(r => ReferenceEquals(r.Member, alpha));
            var rowBeta = group.Activity.AllRows.Single(r => ReferenceEquals(r.Member, beta));
            var rowGamma = group.Activity.AllRows.Single(r => ReferenceEquals(r.Member, gamma));

            Border SurfaceOf(ActivityRowViewModel row) =>
                Descendants<Border>(panel).Single(b => b.Name == "MemberSurface" && ReferenceEquals(b.DataContext, row));
            FriendActivityBubbleView StatusBarOf(Border surface) =>
                Descendants<FriendActivityBubbleView>(surface).Single();

            // 1. Initial no-metrics idle: status bar collapsed, active task/activity rows collapsed, avatar-only hover with normal arrow on row.
            var surfaceAlpha0 = SurfaceOf(rowAlpha);
            var statusBarAlpha0 = StatusBarOf(surfaceAlpha0);
            var roundMetricsAlpha0 = (WrapPanel)statusBarAlpha0.FindName("RoundMetrics");
            var compactionAlpha0 = (StackPanel)statusBarAlpha0.FindName("CompactionMetric");
            var statusVmAlpha0 = rowAlpha.StatusBar!;
            Assert(statusVmAlpha0 is not null && !statusVmAlpha0.HasStatusBarMetrics && !statusBarAlpha0.IsVisible
                && !Descendants<Button>(surfaceAlpha0).Any(b => b.Name == "StepButton" && b.IsVisible)
                && !Descendants<Grid>(surfaceAlpha0).Any(g => g.Name == "CurrentSummary" && g.IsVisible)
                && Descendants<TextBlock>(surfaceAlpha0).Single(t => t.Name == "IdleStatus").IsVisible,
                "initial no-metrics idle card did not collapse status bar or task/activity rows");

            void AssertAvatarOnlyHover(Border surface, MemberViewModel member, string stage)
            {
                var avatar = Descendants<Button>(surface).Single(b => b.Name == "OverflowWho");
                Assert(surface.Cursor != Cursors.Hand && surface.ToolTip is null && avatar.ToolTip is ToolTip,
                    $"{stage}: idle MemberSurface kept a row tooltip, switched to hand cursor, or avatar lost tooltip");
                foreach (var area in new[] { "OverflowName", "IdleStatus", "whitespace" })
                {
                    var point = area == "whitespace"
                        ? new Point(surface.ActualWidth - 6, 18)
                        : Descendants<TextBlock>(surface).Single(t => t.Name == area && t.IsVisible)
                            .TranslatePoint(new Point(4, 6), surface);
                    var hit = surface.InputHitTest(point) as UIElement;
                    Assert(hit is not null && !ReferenceEquals(hit, avatar) && !avatar.IsAncestorOf(hit),
                        $"{stage}: invalid hit test at {area}");
                    for (DependencyObject? n = hit; n is not null && n != panel; n = VisualTreeHelper.GetParent(n))
                        if (n is FrameworkElement fe)
                            Assert(fe.Cursor != Cursors.Hand && fe.ToolTip is null,
                                $"{stage}: unexpected hand cursor or tooltip at {area}");
                    foreach (var ev in new[] { Mouse.PreviewMouseDownEvent, Mouse.MouseDownEvent, Mouse.MouseUpEvent })
                        hit!.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = ev });
                    Assert(!panel.MemberDetailPopup.IsOpen, $"{stage}: clicking {area} opened member detail popup");
                }
                var idleStatusText = Descendants<TextBlock>(surface).Single(t => t.Name == "IdleStatus" && t.IsVisible).Text;
                var tip = (ToolTip)avatar.ToolTip;
                Assert(!tip.IsOpen, $"{stage}: avatar tooltip was already open before hovering avatar");
                tip.PlacementTarget = avatar;
                tip.IsOpen = true;
                try
                {
                    WaitFor(() => tip.IsOpen && ReferenceEquals(tip.Content, member.RuntimeCard)
                        && Descendants<FrameworkElement>(tip).Any(e => e.Name == "RuntimeCardRoot"),
                        $"{stage}: avatar hover tooltip content");
                    var hoverLine = Descendants<TextBlock>(tip).Single(t => t.Name == "StatusLineText").Text;
                    Assert(hoverLine == idleStatusText || hoverLine.StartsWith(idleStatusText + " · ", StringComparison.Ordinal),
                        $"{stage}: avatar hover status '{hoverLine}' disagreed with row status '{idleStatusText}'");
                }
                finally
                {
                    tip.IsOpen = false;
                    tip.ClearValue(ToolTip.PlacementTargetProperty);
                }
            }

            AssertAvatarOnlyHover(surfaceAlpha0, alpha, "initial-idle");

            // 2. Alpha starts Round 1 (unknown compaction -> 0 -> 1) with plan, command, tools and running+completed subagents.
            var owners = new Dictionary<Guid, WorkOwner>
            {
                [alpha.AgentId!.Value] = new(alpha.AgentId!.Value, alpha.Name, alpha.Initial, alpha.StartColor, alpha.EndColor, null, true)
            };
            group.Work.Apply(new ReceiverWorkListView
            {
                ProjectId = projectId,
                Items =
                [
                    new ReceiverWorkView
                    {
                        AgentId = alpha.AgentId!.Value, AgentName = alpha.Name, MembershipId = alpha.MembershipId!.Value,
                        BranchId = branchId, SessionKey = "sess-alpha", Revision = 1, ReceivedAt = now, Current = true,
                        Snapshot = new ReceiverWorkSnapshot
                        {
                            UpdatedAt = now, Files = [],
                            Plan =
                            [
                                new ReceiverWorkPlanEntry { Id = "p1", Text = "分析状态栏模板", Status = ReceiverWorkPlanStatuses.InProgress, StartedAt = now.AddSeconds(-30) },
                                new ReceiverWorkPlanEntry { Id = "p2", Text = "复用控件并验证", Status = ReceiverWorkPlanStatuses.Pending }
                            ],
                            Steps =
                            [
                                new ReceiverWorkStep
                                {
                                    PlanEntryId = "p1",
                                    Items =
                                    [
                                        new ReceiverWorkItem { Id = "a-cmd-1", Kind = ReceiverWorkItemKinds.Command, Command = "dotnet build", Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddSeconds(-25), EndedAt = now.AddSeconds(-20) },
                                        new ReceiverWorkItem { Id = "a-cmd-2", Kind = ReceiverWorkItemKinds.Command, Command = "dotnet test", Status = ReceiverWorkItemStatuses.Running, StartedAt = now.AddSeconds(-10) },
                                        new ReceiverWorkItem { Id = "a-read-1", Kind = ReceiverWorkItemKinds.Read, Title = "ActivityOverflowView.xaml", Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddSeconds(-28), EndedAt = now.AddSeconds(-27) },
                                        new ReceiverWorkItem { Id = "a-edit-1", Kind = ReceiverWorkItemKinds.Edit, Title = "ActivityOverflowView.xaml.cs", Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddSeconds(-15), EndedAt = now.AddSeconds(-14) }
                                    ]
                                }
                            ]
                        }
                    }
                ]
            }, owners);
            var bgViews = new BackgroundTaskView[]
            {
                new()
                {
                    AgentId = alpha.AgentId!.Value, AgentName = alpha.Name, MembershipId = alpha.MembershipId!.Value,
                    BranchId = Guid.Empty, SessionKey = "sess-alpha", ReceivedAt = now, Live = true,
                    Task = new ReceiverBackgroundTask { Id = "sub-run", Kind = ReceiverBackgroundTaskKinds.Subagent, Title = "research", Status = ReceiverWorkItemStatuses.Running, StartedAt = now.AddSeconds(-20), UpdatedAt = now }
                },
                new()
                {
                    AgentId = alpha.AgentId!.Value, AgentName = alpha.Name, MembershipId = alpha.MembershipId!.Value,
                    BranchId = Guid.Empty, SessionKey = "sess-alpha", ReceivedAt = now, Live = true,
                    Task = new ReceiverBackgroundTask { Id = "sub-done", Kind = ReceiverBackgroundTaskKinds.Subagent, Title = "review", Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddSeconds(-26), EndedAt = now.AddSeconds(-21), UpdatedAt = now }
                }
            };
            group.DefaultTurnAnchorResolver.SetBackgroundTaskAttribution(null, alpha.MembershipId!.Value, "sess-alpha", "sub-run", alpha.AgentId!.Value, "act-1", null, null);
            group.DefaultTurnAnchorResolver.SetBackgroundTaskAttribution(null, alpha.MembershipId!.Value, "sess-alpha", "sub-done", alpha.AgentId!.Value, "act-1", null, null);
            group.Background.Apply(bgViews, bgViews.Select(v => HarnessHub.Client.ViewModels.Background.BackgroundTaskRow.Create(v, owners[v.AgentId], now)).ToArray());

            ReportState(alpha, working: true, runtime: MakeRuntime(now, 24000, 128000, compactions: null), actionId: "act-1");
            group.Thinking.Update(group.Members);
            Phase1MainWindowFixture.Drain();

            var surfaceAlphaWork1 = SurfaceOf(rowAlpha);
            var statusBarAlphaWork1 = StatusBarOf(surfaceAlphaWork1);
            Assert(ReferenceEquals(surfaceAlphaWork1, surfaceAlpha0)
                && ReferenceEquals(statusBarAlphaWork1, statusBarAlpha0)
                && ReferenceEquals(statusBarAlphaWork1.FindName("RoundMetrics"), roundMetricsAlpha0)
                && ReferenceEquals(statusBarAlphaWork1.FindName("CompactionMetric"), compactionAlpha0)
                && ReferenceEquals(rowAlpha.StatusBar, statusVmAlpha0)
                && ReferenceEquals(rowAlpha.LiveActivity, statusVmAlpha0),
                "Idle -> Working recreated member card or status bar controls");
            Assert(surfaceAlphaWork1.ToolTip is null, "Working card should not keep idle full-row tooltip");
            Assert(statusBarAlphaWork1.IsVisible
                && !compactionAlpha0.IsVisible
                && Descendants<Button>(surfaceAlphaWork1).Single(b => b.Name == "StepButton").IsVisible
                && Descendants<Grid>(surfaceAlphaWork1).Single(g => g.Name == "CurrentSummary").IsVisible
                && ((Border)statusBarAlphaWork1.FindName("SubagentInlineSection")).IsVisible,
                "Working card missing step, current activity, inline subagent or hid unknown compaction");

            // Explicit 0 -> compaction completed 1
            ReportState(alpha, working: true, runtime: MakeRuntime(now.AddSeconds(2), 24000, 128000, compactions: 0), actionId: "act-1");
            Phase1MainWindowFixture.Drain();
            Assert(compactionAlpha0.IsVisible && Descendants<TextBlock>(compactionAlpha0).Single().Text == "0",
                "explicit compaction count 0 did not show 0");

            ReportState(alpha, working: true, runtime: MakeRuntime(now.AddSeconds(5), 26000, 128000, compactions: 1), actionId: "act-1");
            Phase1MainWindowFixture.Drain();
            Assert(compactionAlpha0.IsVisible && Descendants<TextBlock>(compactionAlpha0).Single().Text == "1",
                "compaction count did not update to 1");

            // 3. Multi-member section move: Alpha finishes (Working -> Idle, moving below Beta) while Beta starts (Idle -> Working, moving above Alpha).
            var surfaceBetaBefore = SurfaceOf(rowBeta);
            var statusBarBetaBefore = StatusBarOf(surfaceBetaBefore);
            ReportState(alpha, working: false, runtime: MakeRuntime(now.AddSeconds(10), 26000, 128000, compactions: null), actionId: "act-1");
            ReportState(beta, working: true, runtime: MakeRuntime(now.AddSeconds(10), 12000, 128000, compactions: 0), actionId: "act-beta-1");
            group.Thinking.Update(group.Members);
            WaitFor(() => rowAlpha.ListSection == MemberListSection.Idle && rowBeta.ListSection == MemberListSection.Working,
                "multi-member swap settles after thinking stop delay");
            Phase1MainWindowFixture.Drain();

            var surfaceAlphaIdle = SurfaceOf(rowAlpha);
            var statusBarAlphaIdle = StatusBarOf(surfaceAlphaIdle);
            var surfaceBetaWork = SurfaceOf(rowBeta);
            var statusBarBetaWork = StatusBarOf(surfaceBetaWork);
            Assert(rowAlpha.ListSection == MemberListSection.Idle && rowBeta.ListSection == MemberListSection.Working
                && rowAlpha.LiveActivity is null && ReferenceEquals(rowAlpha.StatusBar, statusVmAlpha0),
                "multi-member swap did not land in expected sections");
            Assert(ReferenceEquals(surfaceAlphaIdle, surfaceAlpha0)
                && ReferenceEquals(statusBarAlphaIdle, statusBarAlpha0)
                && ReferenceEquals(statusBarAlphaIdle.FindName("RoundMetrics"), roundMetricsAlpha0)
                && ReferenceEquals(statusBarAlphaIdle.FindName("CompactionMetric"), compactionAlpha0)
                && ReferenceEquals(surfaceBetaWork, surfaceBetaBefore)
                && ReferenceEquals(statusBarBetaWork, statusBarBetaBefore),
                "multi-member Working <-> Idle section move recreated member card or status bar controls");

            // Alpha is idle: task progress, elapsed, current activity and inline subagent rows MUST collapse, while bottom status bar persists!
            Assert(!Descendants<Button>(surfaceAlphaIdle).Single(b => b.Name == "StepButton").IsVisible
                && !Descendants<TextBlock>(surfaceAlphaIdle).Single(t => t.Name == "OverflowElapsed").IsVisible
                && !Descendants<Grid>(surfaceAlphaIdle).Single(g => g.Name == "CurrentSummary").IsVisible
                && !((Border)statusBarAlphaIdle.FindName("SubagentInlineSection")).IsVisible
                && Descendants<TextBlock>(surfaceAlphaIdle).Single(t => t.Name == "IdleStatus").IsVisible
                && statusBarAlphaIdle.IsVisible
                && compactionAlpha0.IsVisible && Descendants<TextBlock>(compactionAlpha0).Single().Text == "1"
                && ((Button)statusBarAlphaIdle.FindName("SubagentsCountButton")).IsVisible
                && ((Button)statusBarAlphaIdle.FindName("ToolsCountButton")).IsVisible
                && ((Button)statusBarAlphaIdle.FindName("LiveContextMetric")).IsVisible
                && ((Button)statusBarAlphaIdle.FindName("LiveCacheHitMetric")).IsVisible
                && ((Button)statusBarAlphaIdle.FindName("LiveThroughputMetric")).IsVisible,
                "idle member card failed to collapse active rows or lost persistent status bar metrics");

            AssertAvatarOnlyHover(surfaceAlphaIdle, alpha, "post-work-idle");
            Phase1MainWindowFixture.SaveElement(panel, output, "persistent-status-bar-idle.png");

            // In-place update while idle (new context, compaction count omitted -> context updates in place, compaction stays 1).
            ReportState(alpha, working: false, runtime: MakeRuntime(now.AddSeconds(14), 32000, 128000, compactions: null), actionId: "act-1");
            Phase1MainWindowFixture.Drain();
            Assert(ReferenceEquals(StatusBarOf(SurfaceOf(rowAlpha)), statusBarAlpha0)
                && rowAlpha.StatusBar!.LiveContextText!.Contains("32", StringComparison.Ordinal)
                && rowAlpha.StatusBar.CompactionCount == 1
                && Descendants<TextBlock>(compactionAlpha0).Single().Text == "1",
                "idle in-place runtime update failed or dropped compaction count");

            // 4. Round 2 starts (Idle -> Working, multi-member swap back) with unknown compaction count -> still 1, old turn tools/subagents cleared!
            group.Work.Apply(new ReceiverWorkListView
            {
                ProjectId = projectId,
                Items =
                [
                    new ReceiverWorkView
                    {
                        AgentId = alpha.AgentId!.Value, AgentName = alpha.Name, MembershipId = alpha.MembershipId!.Value,
                        BranchId = branchId, SessionKey = "sess-alpha", Revision = 2, ReceivedAt = now.AddSeconds(20), Current = true,
                        Snapshot = new ReceiverWorkSnapshot
                        {
                            UpdatedAt = now.AddSeconds(20), Files = [],
                            Plan = [new ReceiverWorkPlanEntry { Id = "r2-1", Text = "第二轮验证", Status = ReceiverWorkPlanStatuses.InProgress, StartedAt = now.AddSeconds(20) }],
                            Steps =
                            [
                                new ReceiverWorkStep
                                {
                                    PlanEntryId = "r2-1",
                                    Items = [new ReceiverWorkItem { Id = "a2-cmd-1", Kind = ReceiverWorkItemKinds.Command, Command = "git status", Status = ReceiverWorkItemStatuses.Running, StartedAt = now.AddSeconds(20) }]
                                }
                            ]
                        }
                    }
                ]
            }, owners);
            ReportState(alpha, working: true, runtime: MakeRuntime(now.AddSeconds(20), 36000, 128000, compactions: null), actionId: "act-2");
            ReportState(beta, working: false, runtime: MakeRuntime(now.AddSeconds(20), 14000, 128000, compactions: 0), actionId: "act-beta-1");
            group.Thinking.Update(group.Members);
            WaitFor(() => rowAlpha.ListSection == MemberListSection.Working && rowBeta.ListSection == MemberListSection.Idle,
                "Round 2 multi-member swap settles");
            Phase1MainWindowFixture.Drain();

            Assert(ReferenceEquals(SurfaceOf(rowAlpha), surfaceAlpha0)
                && ReferenceEquals(StatusBarOf(SurfaceOf(rowAlpha)), statusBarAlpha0)
                && rowAlpha.LiveActivity is not null
                && rowAlpha.StatusBar!.CompactionCount == 1
                && compactionAlpha0.IsVisible && Descendants<TextBlock>(compactionAlpha0).Single().Text == "1"
                && Descendants<Button>(SurfaceOf(rowAlpha)).Single(b => b.Name == "StepButton").IsVisible
                && Descendants<Grid>(SurfaceOf(rowAlpha)).Single(g => g.Name == "CurrentSummary").IsVisible
                && rowAlpha.StatusBar.CommandToolCount == 1 && rowAlpha.StatusBar.ReadToolCount == 0 && rowAlpha.StatusBar.RealSubagentCount == 0,
                $"Round 2 with unknown compaction count failed (comp={rowAlpha.StatusBar?.CompactionCount}, cmd={rowAlpha.StatusBar?.CommandToolCount}, read={rowAlpha.StatusBar?.ReadToolCount}, sub={rowAlpha.StatusBar?.RealSubagentCount})");

            // 5. Native session reset (workspace generation 1 -> 2) clears retained compaction/metrics cleanly.
            ReportState(alpha, working: false, runtime: null, actionId: null, generation: 2);
            group.Thinking.Update(group.Members);
            WaitFor(() => rowAlpha.ListSection == MemberListSection.Idle, "session reset settles to idle");
            Phase1MainWindowFixture.Drain();
            Assert(rowAlpha.StatusBar!.CompactionCount is null && !rowAlpha.StatusBar.HasStatusBarMetrics && !statusBarAlpha0.IsVisible,
                "workspace session generation switch leaked prior session compaction or status bar metrics");

            // 6. Hub historical runtime fallback when live count is unknown; explicit live 0 overrides historical count.
            gamma.UpdateHistoricalRuntime(new ReceiverHistoricalRuntime
            {
                Generation = 1,
                ObservedAt = now.AddMinutes(-2),
                Runtime = MakeRuntime(now.AddMinutes(-2), 40000, 128000, compactions: 3)
            });
            Phase1MainWindowFixture.Drain();
            var statusBarGamma = StatusBarOf(SurfaceOf(rowGamma));
            Assert(rowGamma.StatusBar!.CompactionCount == 3 && statusBarGamma.IsVisible
                && Descendants<TextBlock>((StackPanel)statusBarGamma.FindName("CompactionMetric")).Single().Text == "3",
                "idle status bar did not fall back to same-session Hub HistoricalRuntime compaction/context");

            ReportState(gamma, working: false, runtime: MakeRuntime(now.AddSeconds(25), 42000, 128000, compactions: 0), actionId: null);
            Phase1MainWindowFixture.Drain();
            Assert(rowGamma.StatusBar.CompactionCount == 0
                && Descendants<TextBlock>((StackPanel)statusBarGamma.FindName("CompactionMetric")).Single().Text == "0",
                "explicit live compaction 0 did not override historical count");

            // 7. Conversation switch isolates cached cards and status bar state.
            var otherMember = MakeMember("新会话成员", Colors.IndianRed, Colors.DarkSalmon);
            ReportState(otherMember, working: false, runtime: null);
            var group2 = new GroupViewModel("另一会话", "", [Colors.IndianRed], [otherMember], new Channel()) { ProjectId = Guid.NewGuid() };
            group2.Thinking.Update(group2.Members);
            _ = group2.ChatItems;
            panel.Group = group2;
            Phase1MainWindowFixture.Drain();
            var otherRow = group2.Activity.AllRows.Single();
            var otherSurface = SurfaceOf(otherRow);
            Assert(!ReferenceEquals(otherSurface, surfaceAlpha0)
                && otherRow.StatusBar!.CompactionCount is null && !StatusBarOf(otherSurface).IsVisible,
                "conversation switch leaked status bar state or cached card");
        }
        finally
        {
            win.Close();
        }

        // 8. Branch switch isolation & zero extra gateway reads during Working <-> Idle transitions.
        using var hub = new BranchHub();
        var branchConv = new GroupViewModel("分支隔离测试", "", [Colors.Teal], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var conn = new ProjectConnection(hub.Gateway, branchConv, Dispatcher.CurrentDispatcher, _ => { });
        hub.SetBaseActiveTurn("小岚", now.AddSeconds(-10), "br-act-1");
        hub.SetBaseRuntime("小岚", MakeRuntime(now, 18000, 128000, compactions: 1));
        Pump(conn.StartAsync());
        var branches = branchConv.Branches!;
        Pump(branches.RefreshAsync());
        _ = branchConv.ChatItems;

        var branchPanel = new ActivityOverflowView { Host = new SimpleChatHost(branchConv), Group = branchConv, FillsHost = true, ShowsClose = true, Width = 440 };
        var branchWin = new Window { Content = branchPanel, Width = 468, Height = 640, ShowActivated = false, ShowInTaskbar = false };
        branchWin.Show();
        try
        {
            Phase1MainWindowFixture.Drain();
            var friendRow = branchConv.Activity.AllRows.Single(r => r.Name == "小岚");
            WaitFor(() => friendRow.LiveActivity is not null && friendRow.StatusBar?.CompactionCount == 1, "branch working status bar");
            var branchBar = Descendants<FriendActivityBubbleView>(branchPanel).Single(v => ReferenceEquals(v.DataContext, friendRow.StatusBar));

            var queriesBeforeToggle = hub.TotalQueryCalls;
            var idleRuntime = MakeRuntime(DateTimeOffset.UtcNow, 18000, 128000, compactions: null);
            hub.EndBaseActiveTurn("小岚", DateTimeOffset.UtcNow, "br-act-1");
            hub.SetBaseRuntime("小岚", idleRuntime);
            branchConv.TurnControls?.ApplySnapshot([], []);
            var friendMember = friendRow.Member!;
            friendMember.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live,
                Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Idle,
                LastOutcome = new ReceiverOutcome { EventId = Guid.NewGuid(), ActionId = "br-act-1", Outcome = ReceiverOutcomes.Replied, At = DateTimeOffset.UtcNow },
                Runtime = idleRuntime,
                ReportedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            }, true, DateTimeOffset.UtcNow));
            branchConv.Thinking.Update(branchConv.Members);
            WaitFor(() => friendRow.ListSection == MemberListSection.Idle && friendRow.LiveActivity is null,
                "branch friend settles to idle");
            Phase1MainWindowFixture.Drain();

            Assert(friendRow.ListSection == MemberListSection.Idle
                && friendRow.LiveActivity is null
                && friendRow.StatusBar!.CompactionCount == 1
                && ReferenceEquals(Descendants<FriendActivityBubbleView>(branchPanel).Single(v => ReferenceEquals(v.DataContext, friendRow.StatusBar)), branchBar)
                && hub.TotalQueryCalls == queriesBeforeToggle,
                $"Working -> Idle triggered extra gateway reads ({hub.TotalQueryCalls - queriesBeforeToggle}) or dropped persistent status bar");

            branches.CreateCommand.Execute(null);
            WaitFor(() => !branches.IsBusy && branches.Branches.Any(b => b.BranchId == hub.Created), "create target branch");
            branches.RequestSwitchCommand.Execute(branches.Branches.Single(b => b.BranchId == hub.Created));
            WaitFor(() => branches.ViewedBranchId == hub.Created && !branchConv.ChatStream.ActiveBubbles.Any(), "switch to empty branch");
            Phase1MainWindowFixture.Drain();
            var switchedRow = branchConv.Activity.AllRows.Single(r => r.Name == "小岚");
            Assert(switchedRow.StatusBar!.CompactionCount is null && !switchedRow.StatusBar.HasStatusBarMetrics,
                "branch switch leaked prior branch compaction or runtime metrics into new branch");
        }
        finally
        {
            branchWin.Close();
        }
        Console.WriteLine("PASS: persistent member status bar reuse, multi-member swap, avatar-only hover/collapse, compaction 0/1/unknown/history, zero reads and session/branch isolation");
    }

    private static void CheckAvatarOnlyHoverAndUnifiedStatusSync()
    {
        var now = DateTimeOffset.UtcNow;
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();

        // 1. New branch member with live route report projected through BranchReceiverProjection (Activity = UnknownActivity, Tone = Quiet).
        var rawBranchOnline = new HarnessHub.Contracts.Queries.MemberView
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            ParticipationConnectorId = Guid.NewGuid(),
            Name = "新分支在线甲",
            Role = "developer",
            Responsibilities = "",
            Permissions = [],
            Archived = false,
            Version = 1,
            ActiveRunCount = 0,
            ActiveConnectorCount = 1,
            ConnectorLastSeenAt = now.AddSeconds(-4),
            Receiver = new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live,
                Session = ReceiverSessionStates.None,
                Activity = ReceiverActivities.Idle,
                ReportedAt = now.AddSeconds(-4),
                ExpiresAt = now.AddMinutes(5)
            }
        };
        var memberBranchOnline = ContractMapping.ToMember(
            BranchReceiverProjection.Member(rawBranchOnline, new BranchSessionListView { ProjectId = projectId, Items = [], UnsupportedMembershipIds = [] }, branchId, now),
            []);
        memberBranchOnline.UpdateRouteModelSettings(new RouteModelSettingsView
        {
            ProjectId = projectId,
            MembershipId = memberBranchOnline.MembershipId!.Value,
            AgentId = memberBranchOnline.AgentId!.Value,
            Supported = true,
            Online = true,
            RouteRevision = 1,
            Effective = new RouteModelEffectiveSelection { Source = RouteModelSources.Override, ModelId = "gpt-5.4", ReasoningEffort = "high" }
        });

        // 2. New conversation member before first per-project ReceiverReport (NoInformation, auto-participating, connector Ready).
        var memberNoReportOnline = new MemberViewModel("新会话在线乙", "developer", Colors.SteelBlue, Colors.CadetBlue, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            ParticipationConnectorId = Guid.NewGuid(),
            Receiver = ReceiverStatusViewModel.NoInformation
        };
        memberNoReportOnline.UpdateConnection(1, now.AddSeconds(-6), false);

        // 3. Turn-ended live member (IsCurrentTurnEnded = true, Tone = Ready).
        var endedActionId = "act-ended-1";
        var endedExecId = Guid.NewGuid();
        var endedInstanceId = Guid.NewGuid();
        var memberTurnEnded = new MemberViewModel("刚结束在线丙", "developer", Colors.SeaGreen, Colors.MediumSeaGreen, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            ParticipationConnectorId = Guid.NewGuid()
        };
        memberTurnEnded.UpdateConnection(1, now.AddSeconds(-3), false);
        memberTurnEnded.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            ReceiverInstanceId = endedInstanceId,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = endedExecId, ActionId = endedActionId, StartedAt = now.AddSeconds(-20) },
            TurnStop = new ReceiverTurnStopView
            {
                RequestId = Guid.NewGuid(),
                MembershipId = memberTurnEnded.MembershipId!.Value,
                ConnectorId = memberTurnEnded.ParticipationConnectorId!.Value,
                ReceiverInstanceId = endedInstanceId,
                Generation = 1,
                ExecutionId = endedExecId,
                ActionId = endedActionId,
                State = "already_finished",
                RequestedAt = now.AddSeconds(-5),
                CompletedAt = now.AddSeconds(-2)
            },
            LastOutcome = new ReceiverOutcome { EventId = Guid.NewGuid(), ActionId = endedActionId, Outcome = ReceiverOutcomes.Replied, At = now.AddSeconds(-2) },
            ReportedAt = now,
            ExpiresAt = now.AddMinutes(5)
        }, true, now));
        Assert(memberTurnEnded.Receiver.IsCurrentTurnEnded, "test fixture for turn-ended member did not activate IsCurrentTurnEnded");

        // 4. Stopped member with old connector (row shows 已停止; hover card must also show 已停止, NOT 没连上).
        var memberStopped = new MemberViewModel("已停止丁", "developer", Colors.SlateGray, Colors.DimGray, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            ParticipationConnectorId = Guid.NewGuid()
        };
        memberStopped.UpdateConnection(1, now.AddMinutes(-20), false);
        memberStopped.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Stopped,
            Session = ReceiverSessionStates.None,
            Activity = ReceiverActivities.Idle,
            StoppedAt = now.AddMinutes(-2),
            ReportedAt = now.AddMinutes(-2),
            ExpiresAt = now.AddMinutes(-1)
        }, true, now));

        var group = new GroupViewModel("悬浮卡一致性检查", "", [Colors.Teal],
            [memberBranchOnline, memberNoReportOnline, memberTurnEnded, memberStopped], new Channel())
        {
            ProjectId = projectId
        };
        group.Thinking.Update(group.Members);

        var panel = new ActivityOverflowView { Host = new SimpleChatHost(group), Group = group, FillsHost = true, ShowsClose = true, Width = 440 };
        var win = new Window { Content = panel, Width = 468, Height = 680, ShowActivated = true, ShowInTaskbar = false, Title = "Hover card status sync check" };
        win.Show();
        win.Activate();
        try
        {
            Phase1MainWindowFixture.Drain();

            ActivityRowViewModel RowOf(MemberViewModel m) => group.Activity.AllRows.Single(r => ReferenceEquals(r.Member, m));
            Border SurfaceOf(ActivityRowViewModel row) => Descendants<Border>(panel)
                .Single(b => (b.Name == "MemberSurface" || b.Name == "AbnormalMemberSurface") && ReferenceEquals(b.DataContext, row));

            void AssertRowMatchesHoverCard(MemberViewModel target, string expectedStatus, string statusElementName, string stage)
            {
                Phase1MainWindowFixture.Drain();
                var row = RowOf(target);
                var surface = SurfaceOf(row);
                var avatar = Descendants<Button>(surface).Single(b => b.Name == "OverflowWho");
                Assert(surface.ToolTip is null && avatar.ToolTip is ToolTip,
                    $"{stage}: expected avatar-only tooltip on {target.Name}");

                var visibleStatus = Descendants<TextBlock>(surface).Single(t => t.Name == statusElementName && t.IsVisible).Text;
                Assert(visibleStatus == expectedStatus,
                    $"{stage}: member row status mismatch for {target.Name}: expected '{expectedStatus}', got '{visibleStatus}'");

                // Hovering name, status text, or whitespace never finds a tooltip anywhere in the ancestor chain.
                var statusText = Descendants<TextBlock>(surface).Single(t => t.Name == statusElementName && t.IsVisible);
                var statusRight = statusText.TranslatePoint(new Point(statusText.ActualWidth, 0), surface).X;
                var recoverBtn = Descendants<Button>(surface).FirstOrDefault(b => b.Name == "RecoverWorkspace" && b.IsVisible);
                var whitespaceRight = recoverBtn is not null
                    ? recoverBtn.TranslatePoint(new Point(0, 0), surface).X - 6
                    : surface.ActualWidth - 6;
                var whitespaceX = Math.Max(statusRight + 8, Math.Min(whitespaceRight, (statusRight + whitespaceRight) / 2));
                foreach (var area in new[] { "OverflowName", statusElementName, "whitespace" })
                {
                    var point = area == "whitespace"
                        ? new Point(whitespaceX, surface.ActualHeight / 2)
                        : Descendants<TextBlock>(surface).Single(t => t.Name == area && t.IsVisible)
                            .TranslatePoint(new Point(4, 6), surface);
                    var hit = surface.InputHitTest(point) as DependencyObject;
                    Assert(hit is not null && !ReferenceEquals(hit, avatar) && !avatar.IsAncestorOf(hit),
                        $"{stage}: hit at {area} unexpectedly landed on avatar");
                    for (var n = hit; n is not null && n != panel; n = VisualTreeHelper.GetParent(n))
                        if (n is FrameworkElement fe)
                            Assert(fe.ToolTip is null, $"{stage}: non-avatar area {area} exposed a tooltip on {fe.GetType().Name}({fe.Name})");
                }

                var tip = (ToolTip)avatar.ToolTip;
                tip.PlacementTarget = avatar;
                tip.IsOpen = true;
                try
                {
                    WaitFor(() => tip.IsOpen && ReferenceEquals(tip.Content, target.RuntimeCard)
                        && Descendants<TextBlock>(tip).Any(t => t.Name == "StatusLineText"),
                        $"{stage}: open avatar hover card for {target.Name}");
                    var hoverLine = Descendants<TextBlock>(tip).Single(t => t.Name == "StatusLineText").Text;
                    Assert(hoverLine == expectedStatus || hoverLine.StartsWith(expectedStatus + " · ", StringComparison.Ordinal),
                        $"{stage}: hover card '{hoverLine}' disagreed with row status '{expectedStatus}' for {target.Name}");
                }
                finally
                {
                    tip.IsOpen = false;
                    tip.ClearValue(ToolTip.PlacementTargetProperty);
                }
            }

            // Verify all three "在线" cases and the "已停止" case match between row and hover card.
            AssertRowMatchesHoverCard(memberBranchOnline, Loc.T("Member.0246"), "IdleStatus", "new-branch-online");
            AssertRowMatchesHoverCard(memberNoReportOnline, Loc.T("Member.0246"), "IdleStatus", "no-report-online");
            AssertRowMatchesHoverCard(memberTurnEnded, Loc.T("Member.0246"), "IdleStatus", "turn-ended-online");
            AssertRowMatchesHoverCard(memberStopped, Loc.T("Chat.0083"), "AbnormalStatus", "stopped-abnormal");

            // Keep the hover card OPEN on memberBranchOnline and transition through Working -> Paused -> Resuming -> Online -> en-US -> zh-CN -> Preflight workspace failure.
            var rowOnline = RowOf(memberBranchOnline);
            var surfaceOnline = SurfaceOf(rowOnline);
            var avatarOnline = Descendants<Button>(surfaceOnline).Single(b => b.Name == "OverflowWho");
            var openTip = (ToolTip)avatarOnline.ToolTip;
            openTip.PlacementTarget = avatarOnline;
            openTip.IsOpen = true;
            try
            {
                WaitFor(() => openTip.IsOpen && Descendants<TextBlock>(openTip).Any(t => t.Name == "StatusLineText"),
                    "keep avatar hover card open");
                string OpenHoverStatus()
                {
                    Phase1MainWindowFixture.Drain();
                    return Descendants<TextBlock>(openTip).Single(t => t.Name == "StatusLineText").Text;
                }

                Assert(OpenHoverStatus() == "在线 · gpt-5.4 · high", $"initial open hover card mismatch: '{OpenHoverStatus()}'");

                // Idle -> Processing (unconfirmed) -> Working (E5 confirmed)
                var activeTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "sync-1", StartedAt = now, NativeProgressAt = null };
                memberBranchOnline.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
                {
                    Status = ReceiverStatuses.Live,
                    Session = ReceiverSessionStates.Ready,
                    Activity = ReceiverActivities.Responding,
                    ActivitySince = now,
                    ActiveTurn = activeTurn,
                    ReportedAt = now,
                    ExpiresAt = now.AddMinutes(5)
                }, true, now));
                group.Thinking.Update(group.Members);
                Phase1MainWindowFixture.Drain();
                Assert(Descendants<TextBlock>(surfaceOnline).Single(t => t.Name == "OverflowStateFallback" && t.IsVisible).Text == Loc.T("Member.TurnProcessingUnconfirmed")
                    && OpenHoverStatus() == $"{Loc.T("Member.TurnProcessingUnconfirmed")} · gpt-5.4 · high",
                    $"open card did not sync to unconfirmed processing: '{OpenHoverStatus()}'");

                memberBranchOnline.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
                {
                    Status = ReceiverStatuses.Live,
                    Session = ReceiverSessionStates.Ready,
                    Activity = ReceiverActivities.Responding,
                    ActivitySince = now,
                    ActiveTurn = activeTurn with { NativeProgressAt = now.AddSeconds(1) },
                    ReportedAt = now.AddSeconds(1),
                    ExpiresAt = now.AddMinutes(5)
                }, true, now.AddSeconds(1)));
                group.Thinking.Update(group.Members);
                Phase1MainWindowFixture.Drain();
                Assert(Descendants<TextBlock>(surfaceOnline).Single(t => t.Name == "OverflowStateFallback" && t.IsVisible).Text == Loc.T("Usage.0033")
                    && OpenHoverStatus() == $"{Loc.T("Usage.0033")} · gpt-5.4 · high",
                    $"open card did not sync to working: '{OpenHoverStatus()}'");

                // Working -> Upstream retry (AgentUpstreamUnavailable) -> Working: both member row and open hover card keep "重试中".
                memberBranchOnline.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
                {
                    Status = ReceiverStatuses.Live,
                    Session = ReceiverSessionStates.Ready,
                    Activity = ReceiverActivities.Responding,
                    ActivitySince = now,
                    ActiveTurn = activeTurn with { NativeProgressAt = now.AddSeconds(1) },
                    Error = new ReceiverError { Code = ReceiverErrorCodes.AgentUpstreamUnavailable, At = now.AddSeconds(2) },
                    ReportedAt = now.AddSeconds(2),
                    ExpiresAt = now.AddMinutes(5)
                }, true, now.AddSeconds(2)));
                group.Thinking.Update(group.Members);
                Phase1MainWindowFixture.Drain();
                Assert(Descendants<TextBlock>(surfaceOnline).Single(t => t.Name == "OverflowStateFallback" && t.IsVisible).Text == Loc.T("Member.0077")
                    && OpenHoverStatus() == $"{Loc.T("Member.0077")} · gpt-5.4 · high",
                    $"open card upstream retry status disagreed with row: row='{Descendants<TextBlock>(surfaceOnline).Single(t => t.Name == "OverflowStateFallback" && t.IsVisible).Text}', card='{OpenHoverStatus()}'");

                var prevRetryLang = AppLocalization.Current.Choice;
                try
                {
                    AppLocalization.Current.Apply(LanguageChoice.EnUs);
                    Phase1MainWindowFixture.Drain();
                    Assert(Descendants<TextBlock>(surfaceOnline).Single(t => t.Name == "OverflowStateFallback" && t.IsVisible).Text == "Server unreachable, retrying"
                        && OpenHoverStatus() == "Server unreachable, retrying · gpt-5.4 · high",
                        $"en-US upstream retry status disagreed between row and open card: '{OpenHoverStatus()}'");
                }
                finally
                {
                    AppLocalization.Current.Apply(prevRetryLang);
                    Phase1MainWindowFixture.Drain();
                }

                memberBranchOnline.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
                {
                    Status = ReceiverStatuses.Live,
                    Session = ReceiverSessionStates.Ready,
                    Activity = ReceiverActivities.Responding,
                    ActivitySince = now,
                    ActiveTurn = activeTurn with { NativeProgressAt = now.AddSeconds(1) },
                    ReportedAt = now.AddSeconds(2.5),
                    ExpiresAt = now.AddMinutes(5)
                }, true, now.AddSeconds(2.5)));
                group.Thinking.Update(group.Members);
                Phase1MainWindowFixture.Drain();
                Assert(Descendants<TextBlock>(surfaceOnline).Single(t => t.Name == "OverflowStateFallback" && t.IsVisible).Text == Loc.T("Usage.0033")
                    && OpenHoverStatus() == $"{Loc.T("Usage.0033")} · gpt-5.4 · high",
                    $"open card did not recover from upstream retry to working: '{OpenHoverStatus()}'");

                // Working -> Paused -> Resuming
                var pausedInstanceId = Guid.NewGuid();
                memberBranchOnline.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
                {
                    Status = ReceiverStatuses.Live,
                    ReceiverInstanceId = pausedInstanceId,
                    Session = ReceiverSessionStates.Ready,
                    Activity = ReceiverActivities.Idle,
                    TurnStop = new ReceiverTurnStopView
                    {
                        RequestId = Guid.NewGuid(),
                        MembershipId = memberBranchOnline.MembershipId!.Value,
                        ConnectorId = memberBranchOnline.ParticipationConnectorId!.Value,
                        ReceiverInstanceId = pausedInstanceId,
                        Generation = 1,
                        ExecutionId = activeTurn.ExecutionId,
                        ActionId = activeTurn.ActionId,
                        State = "interrupted",
                        RequestedAt = now.AddSeconds(2),
                        CompletedAt = now.AddSeconds(3),
                        CanResume = true
                    },
                    ReportedAt = now.AddSeconds(3),
                    ExpiresAt = now.AddMinutes(5)
                }, true, now.AddSeconds(3)));
                Assert(memberBranchOnline.Receiver.IsPaused, "test fixture for paused member did not activate Receiver.IsPaused");
                group.Thinking.Update(group.Members);
                rowOnline.SetTurn((MemberTurnAction.Resume, true));
                Phase1MainWindowFixture.Drain();
                Assert(rowOnline.ListSection == MemberListSection.Paused
                    && Descendants<TextBlock>(surfaceOnline).Single(t => t.Name == "OverflowStateFallback" && t.IsVisible).Text == Loc.T("Member.0063")
                    && OpenHoverStatus() == $"{Loc.T("Member.0063")} · gpt-5.4 · high",
                    $"open card did not sync to paused: '{OpenHoverStatus()}'");

                rowOnline.SetTurn((MemberTurnAction.Resuming, false));
                Phase1MainWindowFixture.Drain();
                Assert(Descendants<TextBlock>(surfaceOnline).Single(t => t.Name == "ResumePendingText" && t.IsVisible).Text == Loc.T("Members.Turn.Resuming")
                    && OpenHoverStatus() == $"{Loc.T("Members.Turn.Resuming")} · gpt-5.4 · high",
                    $"open card did not sync to resuming: '{OpenHoverStatus()}'");

                // Back to Online + live language switch while card stays open
                rowOnline.SetTurn((MemberTurnAction.None, false));
                memberBranchOnline.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
                {
                    Status = ReceiverStatuses.Live,
                    Session = ReceiverSessionStates.Ready,
                    Activity = ReceiverActivities.Idle,
                    ReportedAt = now.AddSeconds(5),
                    ExpiresAt = now.AddMinutes(5)
                }, true, now.AddSeconds(5)));
                group.Thinking.Update(group.Members);
                WaitFor(() => rowOnline.ListSection == MemberListSection.Idle, "paused member settles back to idle");
                Phase1MainWindowFixture.Drain();
                Assert(Descendants<TextBlock>(surfaceOnline).Single(t => t.Name == "IdleStatus" && t.IsVisible).Text == Loc.T("Member.0246")
                    && OpenHoverStatus() == $"{Loc.T("Member.0246")} · gpt-5.4 · high",
                    $"open card did not settle back to online: '{OpenHoverStatus()}'");

                var prevLang = AppLocalization.Current.Choice;
                try
                {
                    AppLocalization.Current.Apply(LanguageChoice.EnUs);
                    Phase1MainWindowFixture.Drain();
                    Assert(Descendants<TextBlock>(surfaceOnline).Single(t => t.Name == "IdleStatus" && t.IsVisible).Text == "Online"
                        && OpenHoverStatus() == "Online · gpt-5.4 · high",
                        $"open card did not localize to Online on language switch: '{OpenHoverStatus()}'");
                }
                finally
                {
                    AppLocalization.Current.Apply(prevLang);
                    Phase1MainWindowFixture.Drain();
                }

                // Moving to Abnormal (preflight workspace selection failure) closes the detached working/idle tooltip and aligns Abnormal status + Blocked dot.
                group.RecordPreflightWorkspaceSelection(memberBranchOnline.MembershipId!.Value, branchId, "请选择工作目录");
                Phase1MainWindowFixture.Drain();
                Assert(!openTip.IsOpen, "detaching member card on transition to Abnormal left stale tooltip open");
            }
            finally
            {
                openTip.IsOpen = false;
                openTip.ClearValue(ToolTip.PlacementTargetProperty);
            }

            AssertRowMatchesHoverCard(memberBranchOnline, Loc.T("Chat.0796"), "WorkspaceWarningLine", "preflight-workspace-failure");
            Assert(memberBranchOnline.RuntimeCard.Connection == ConnectionState.Blocked,
                $"workspace failure hover card avatar dot expected Blocked, got {memberBranchOnline.RuntimeCard.Connection}");

            group.ClearPreflightWorkspaceFailure(memberBranchOnline.MembershipId!.Value, branchId);
            AssertRowMatchesHoverCard(memberBranchOnline, Loc.T("Member.0246"), "IdleStatus", "preflight-cleared-online");
        }
        finally
        {
            win.Close();
        }
        Console.WriteLine("PASS: member list hover card opens on avatar only, stays closed on name/status/whitespace, and shares live status copy across all transitions and locales");
        CheckAvatarHoverLeaveWithSystemCursor();
    }

    internal static void RunMemberHoverOnly()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckAvatarOnlyHoverAndUnifiedStatusSync();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HoverCursorPoint { public int X; public int Y; }

    [DllImport("user32.dll", EntryPoint = "SetCursorPos")] private static extern bool SetHoverCursorPos(int x, int y);
    [DllImport("user32.dll", EntryPoint = "GetCursorPos")] private static extern bool GetHoverCursorPos(out HoverCursorPoint point);
    [DllImport("user32.dll", EntryPoint = "SetForegroundWindow")] private static extern bool SetHoverForegroundWindow(IntPtr hwnd);

    private static void CheckAvatarHoverLeaveWithSystemCursor()
    {
        var now = DateTimeOffset.UtcNow;
        var projectId = Guid.NewGuid();
        var idleMember = new MemberViewModel("空闲成员甲", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            ParticipationConnectorId = Guid.NewGuid()
        };
        idleMember.UpdateConnection(1, now, false);
        idleMember.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Idle,
            ReportedAt = now,
            ExpiresAt = now.AddMinutes(5)
        }, true, now));

        var abnormalMember = new MemberViewModel("异常成员乙", "developer", Colors.SlateGray, Colors.DimGray, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            ParticipationConnectorId = Guid.NewGuid()
        };
        abnormalMember.UpdateConnection(1, now.AddMinutes(-20), false);
        abnormalMember.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Stopped,
            Session = ReceiverSessionStates.None,
            Activity = ReceiverActivities.Idle,
            StoppedAt = now.AddMinutes(-2),
            ReportedAt = now.AddMinutes(-2),
            ExpiresAt = now.AddMinutes(-1)
        }, true, now));

        var workingMember = new MemberViewModel("工作中丙", "developer", Colors.SeaGreen, Colors.MediumSeaGreen, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            ParticipationConnectorId = Guid.NewGuid()
        };
        workingMember.UpdateConnection(1, now, false);
        workingMember.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Responding,
            ActivitySince = now,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "cursor-work", StartedAt = now, NativeProgressAt = now },
            ReportedAt = now,
            ExpiresAt = now.AddMinutes(5)
        }, true, now));

        var group = new GroupViewModel("真实光标悬浮测试", "", [Colors.Teal], [workingMember, idleMember, abnormalMember], new Channel())
        {
            ProjectId = projectId
        };
        group.Thinking.Update(group.Members);

        var work = SystemParameters.WorkArea;
        var panel = new ActivityOverflowView { Host = new SimpleChatHost(group), Group = group, FillsHost = true, ShowsClose = true, Width = 440 };
        var win = new Window
        {
            Content = panel,
            Width = 468,
            Height = 620,
            Left = work.Left + 120,
            Top = work.Top + 180,
            Topmost = true,
            ShowActivated = true,
            ShowInTaskbar = false,
            Title = "Real cursor avatar hover leave check"
        };
        GetHoverCursorPos(out var origin);
        win.Show();
        win.Activate();
        var hwnd = new WindowInteropHelper(win).Handle;
        SetHoverForegroundWindow(hwnd);
        try
        {
            static void PumpMs(int ms)
            {
                var end = DateTime.UtcNow.AddMilliseconds(ms);
                while (DateTime.UtcNow < end)
                {
                    Phase1MainWindowFixture.Drain();
                    Thread.Sleep(15);
                }
            }

            static void MoveCursorTo(FrameworkElement element, double relX, double relY)
            {
                var pt = element.PointToScreen(new Point(relX, relY));
                SetHoverCursorPos((int)Math.Round(pt.X), (int)Math.Round(pt.Y));
                PumpMs(40);
            }

            PumpMs(120);

            foreach (var (target, surfaceName, statusName, label) in new[]
            {
                (workingMember, "MemberSurface", "OverflowStateFallback", "working"),
                (idleMember, "MemberSurface", "IdleStatus", "idle"),
                (abnormalMember, "AbnormalMemberSurface", "AbnormalStatus", "abnormal")
            })
            {
                var row = group.Activity.AllRows.Single(r => ReferenceEquals(r.Member, target));
                var surface = Descendants<Border>(panel).Single(b => b.Name == surfaceName && ReferenceEquals(b.DataContext, row));
                var avatar = Descendants<Button>(surface).Single(b => b.Name == "OverflowWho");
                var name = Descendants<TextBlock>(surface).Single(t => t.Name == "OverflowName" && t.IsVisible);
                var status = Descendants<TextBlock>(surface).Single(t => t.Name == statusName && t.IsVisible);
                var tip = (ToolTip)avatar.ToolTip;

                // Start away from avatar on row whitespace: tooltip must remain closed.
                MoveCursorTo(surface, surface.ActualWidth - 16, surface.ActualHeight / 2);
                PumpMs(350);
                Assert(!tip.IsOpen, $"{label}: tooltip opened while resting on row whitespace");

                // Hover directly on name and status text: tooltip must remain closed.
                MoveCursorTo(name, Math.Min(12, name.ActualWidth / 2), name.ActualHeight / 2);
                PumpMs(350);
                Assert(!tip.IsOpen, $"{label}: tooltip opened while resting on name");

                MoveCursorTo(status, Math.Min(12, status.ActualWidth / 2), status.ActualHeight / 2);
                PumpMs(350);
                Assert(!tip.IsOpen, $"{label}: tooltip opened while resting on status");

                // Brief pass across avatar (< InitialShowDelay) onto name must not pop open later while on name.
                MoveCursorTo(avatar, avatar.ActualWidth / 2, avatar.ActualHeight / 2);
                MoveCursorTo(name, Math.Min(12, name.ActualWidth / 2), name.ActualHeight / 2);
                PumpMs(400);
                Assert(!avatar.IsMouseOver && !tip.IsOpen,
                    $"{label}: brief pass over avatar opened delayed hover card while resting on name");

                // Hover avatar until hover card opens via real cursor enter.
                MoveCursorTo(avatar, avatar.ActualWidth / 2, avatar.ActualHeight / 2);
                WaitFor(() => tip.IsOpen, $"{label}: system cursor on avatar opens hover card", 2000);
                Assert(avatar.IsMouseOver, $"{label}: avatar IsMouseOver expected true");

                // Move directly from avatar to name: card must close immediately when leaving avatar!
                MoveCursorTo(name, Math.Min(12, name.ActualWidth / 2), name.ActualHeight / 2);
                PumpMs(80);
                var directlyOver = Mouse.DirectlyOver as DependencyObject;
                var overDesc = directlyOver is FrameworkElement fe ? $"{fe.GetType().Name}({fe.Name})" : directlyOver?.GetType().Name ?? "null";
                Assert(!avatar.IsMouseOver && !tip.IsOpen,
                    $"{label}: hover card stayed open after moving cursor from avatar to name (avatarOver={avatar.IsMouseOver}, directlyOver={overDesc}, tipOpen={tip.IsOpen})");
                PumpMs(450);
                Assert(!tip.IsOpen, $"{label}: hover card reopened while resting on name");

                // Re-open on avatar, then move directly to status text -> must close immediately.
                MoveCursorTo(avatar, avatar.ActualWidth / 2, avatar.ActualHeight / 2);
                WaitFor(() => tip.IsOpen, $"{label}: system cursor re-opens hover card on avatar", 2000);
                MoveCursorTo(status, Math.Min(12, status.ActualWidth / 2), status.ActualHeight / 2);
                PumpMs(80);
                Assert(!avatar.IsMouseOver && !tip.IsOpen,
                    $"{label}: hover card stayed open after moving cursor from avatar to status");

                // Re-open on avatar, then move directly to whitespace -> must close immediately.
                MoveCursorTo(avatar, avatar.ActualWidth / 2, avatar.ActualHeight / 2);
                WaitFor(() => tip.IsOpen, $"{label}: system cursor re-opens hover card on avatar (whitespace)", 2000);
                MoveCursorTo(surface, surface.ActualWidth - 16, surface.ActualHeight / 2);
                PumpMs(80);
                Assert(!avatar.IsMouseOver && !tip.IsOpen,
                    $"{label}: hover card stayed open after moving cursor from avatar to whitespace");
            }
            Console.WriteLine("PASS: system cursor hover opens card on avatar only (working/idle/abnormal), closes immediately on leaving avatar to name/status/whitespace, and re-opens cleanly");
        }
        finally
        {
            win.Topmost = false;
            win.Close();
            SetHoverCursorPos(origin.X, origin.Y);
        }
    }

    private sealed class V13ChatHost(GroupViewModel selectedGroup, Action onEdit) : IChatHost
    {
        public GroupViewModel? SelectedGroup => selectedGroup;
        public bool IsTilesVisible => true;
        public bool ShowsTilesToggle => false;
        public void ToggleTiles() { }
        public ICommand OpenContextFriendEditorCommand { get; } = new HarnessHub.Client.Mvvm.RelayCommand(_ => onEdit());
    }

    private sealed class SimpleChatHost(GroupViewModel selectedGroup) : IChatHost
    {
        public GroupViewModel? SelectedGroup => selectedGroup;
        public bool IsTilesVisible => true;
        public bool ShowsTilesToggle => false;
        public void ToggleTiles() { }
    }
}
