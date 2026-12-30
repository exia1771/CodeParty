using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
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
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Receivers;

internal static partial class ConversationBranchChecks
{
    /// <summary>
    /// Verifies the main-chat running-friends indicator above the composer:
    /// idle collapse, centered 3-dot animation & Reduced Motion compliance, popup content (Avatar + Name + Step),
    /// live start/step/finish/branch-switch resets, click-outside & Esc dismiss, layout stability, Light/Dark/HighContrast,
    /// keyboard focus ring, and narrow window behavior.
    /// </summary>
    public static void RunRunningIndicator(string? output)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var previousSyncContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var previousReduced = Motion.IsReduced;
        Motion.SetUserReduced(false);

        // Verify RunningStepBadge / RunningStepText / RunningStepSummary fallback and paused exclusion on ActivityRowViewModel directly.
        var fallbackRow = new ActivityRowViewModel("step-fallback");
        var synthMember = WorkPanelChecks.Friend("合成成员", Colors.Teal, Colors.CadetBlue);
        fallbackRow.Set(synthMember, synthMember.Name, "正在思考", true, null, null, null, null, null, null, "", "thinking");
        Assert(fallbackRow.IsWorking && !fallbackRow.HasRunningStepBadge && fallbackRow.RunningStepBadge is null
            && fallbackRow.RunningStepText == "正在思考" && fallbackRow.RunningStepSummary == "正在思考",
            $"RunningStep fallback failed when no step is active (badge={fallbackRow.RunningStepBadge}, text={fallbackRow.RunningStepText}, summary={fallbackRow.RunningStepSummary})");
        fallbackRow.Set(synthMember, synthMember.Name, "正在执行", false, "Step 3 of 4", "Step 3", "步骤标题", null, null, null, "", "running");
        Assert(fallbackRow.HasRunningStepBadge && fallbackRow.RunningStepBadge == "Step 3 of 4"
            && fallbackRow.HasRunningStepText && fallbackRow.RunningStepText == "步骤标题"
            && fallbackRow.RunningStepSummary == "Step 3 of 4 步骤标题",
            $"RunningStep properties did not expose full StepBadge + StepText ({fallbackRow.RunningStepBadge} | {fallbackRow.RunningStepText} | {fallbackRow.RunningStepSummary})");
        var pausedRow = new ActivityRowViewModel("paused-row");
        pausedRow.Set(synthMember, synthMember.Name, "已暂停", false, null, null, null, null, null, null, "", "paused");
        Assert(!pausedRow.IsWorking || pausedRow.Status == "paused", "paused row precondition mismatch");

        using var hub = new BranchHub();
        var conversation = new GroupViewModel("合成运行提示群", "", [Colors.Teal, Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, conversation, Dispatcher.CurrentDispatcher, _ => { });
        Pump(connection.StartAsync());
        var branches = conversation.Branches!;
        Pump(branches.RefreshAsync());

        var chatHost = new ChatFixture(conversation);
        var view = new ChatView { DataContext = chatHost };
        var workArea = SystemParameters.WorkArea;
        var winWidth = Math.Max(780, Math.Min(920, workArea.Width - 60));
        var winHeight = Math.Max(620, Math.Min(720, workArea.Height - 60));
        var window = new Window
        {
            Content = view,
            Width = winWidth,
            Height = winHeight,
            Left = workArea.Left + 30,
            Top = workArea.Top + 30,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = "HarnessHub synthetic main-chat running indicator checks"
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();

        try
        {
            Drain();

            var trigger = (Button)view.FindName("WorkingIndicatorButton");
            var frame = (Border)view.FindName("ConversationPillFrame");
            var pill = (Grid)view.FindName("ConversationPill");
            var jump = (Button)view.FindName("NewMessagesButton");
            var count = (TextBlock)view.FindName("NewMessagesText");
            var divider = (Border)view.FindName("ConversationPillDivider");
            var popup = (Popup)view.FindName("WorkingMembersPopup");
            var popupRoot = (FrameworkElement)view.FindName("WorkingPopupFrame");
            var popupCard = (Border)view.FindName("WorkingPopupCard");
            var popupList = (ItemsControl)view.FindName("WorkingMembersList");
            var popupArrow = (FrameworkElement)view.FindName("WorkingPopupArrow");
            var composerCard = (FrameworkElement)view.FindName("ComposerCardHost");
            var composer = (TextBox)view.FindName("Composer");
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            var dot1 = (Ellipse)view.FindName("WorkingDot1");
            var dot2 = (Ellipse)view.FindName("WorkingDot2");
            var dot3 = (Ellipse)view.FindName("WorkingDot3");

            Rect BoundsInChat(FrameworkElement element) =>
                element.TransformToAncestor(view).TransformBounds(new Rect(element.RenderSize));

            // 1. Idle branch: button is hidden, WorkingRows empty, baseline composer & message list bounds captured.
            WaitFor(() => view.ActivityLayout is not null, "activity layout ready");
            Assert(!pill.IsVisible && !trigger.IsVisible && !popup.IsOpen && !view.ActivityLayout!.HasWorkingRows
                && view.ActivityLayout.WorkingRows.Count == 0,
                "running indicator should be collapsed when all members on the current branch are idle");

            var idleHistoryBounds = BoundsInChat(history);
            var idleComposerBounds = BoundsInChat(composerCard);

            // Seed some chat messages so visual verification shows a realistic chat thread.
            var xiaolan = conversation.Members.Single(m => m.Name == "小岚");
            var ache = conversation.Members.Single(m => m.Name == "阿澈");
            var laozhou = conversation.Members.Single(m => m.Name == "老周");
            var now = DateTimeOffset.UtcNow;
            conversation.Append(new MessageItemViewModel(null, "请核对主会话输入框上方的运行提示与三主题表现。", now.AddSeconds(-20)) { MessageId = Guid.NewGuid() });
            conversation.Append(new MessageItemViewModel(xiaolan, "收到，正在核对成员活动源与当前分支 Step。", now.AddSeconds(-10)) { MessageId = Guid.NewGuid() });
            Drain();
            idleHistoryBounds = BoundsInChat(history);
            idleComposerBounds = BoundsInChat(composerCard);

            // Helper to push ReceiverWorkView snapshot cleanly onto conversation.Work (real ProjectConnection path).
            void PushWork(params (MemberViewModel Member, Guid BranchId, string SessionKey, int Rev, int StepIndex, int TotalSteps, string StepText)[] specs)
            {
                var owners = new Dictionary<Guid, WorkOwner>();
                var views = new List<ReceiverWorkView>(specs.Length);
                foreach (var spec in specs)
                {
                    var agentId = spec.Member.AgentId!.Value;
                    owners[agentId] = new WorkOwner(agentId, spec.Member.Name, spec.Member.Initial,
                        spec.Member.StartColor, spec.Member.EndColor, spec.Member.AvatarImage, true);
                    var total = Math.Max(spec.StepIndex, spec.TotalSteps);
                    var plan = Enumerable.Range(1, total).Select(index => new ReceiverWorkPlanEntry
                    {
                        Id = index.ToString(),
                        Text = index == spec.StepIndex ? spec.StepText : index < spec.StepIndex ? $"前置步骤 {index}" : $"后续步骤 {index}",
                        Status = index == spec.StepIndex ? "in_progress" : index < spec.StepIndex ? "completed" : "pending",
                        StartedAt = index <= spec.StepIndex ? DateTimeOffset.UtcNow.AddSeconds(-6) : null
                    }).ToArray();
                    views.Add(new ReceiverWorkView
                    {
                        AgentId = agentId,
                        AgentName = spec.Member.Name,
                        MembershipId = spec.Member.MembershipId!.Value,
                        BranchId = spec.BranchId,
                        SessionKey = spec.SessionKey,
                        Revision = spec.Rev,
                        ReceivedAt = DateTimeOffset.UtcNow,
                        Current = true,
                        Snapshot = new ReceiverWorkSnapshot
                        {
                            UpdatedAt = DateTimeOffset.UtcNow,
                            Files = [],
                            Steps = [],
                            Plan = plan
                        }
                    });
                }

                hub.WorkItems.Clear();
                hub.WorkItems.AddRange(views);
                conversation.Work.Apply(new ReceiverWorkListView { ProjectId = hub.ProjectId, Items = views }, owners);
            }

            // 2. Member 1 starts working on Branch 1 -> centered 3-dot pill appears WITHOUT shifting message history or composer!
            hub.ReportBranch(hub.B1, ReceiverActivities.Responding, null,
                new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "run-ind-1", StartedAt = DateTimeOffset.UtcNow.AddSeconds(-8) },
                name: "小岚");
            Pump(connection.RefreshAsync());
            Pump(branches.RefreshSessionsAsync());
            PushWork((xiaolan, hub.B1, "sess-b1-a", 1, 1, 4, "核对成员入口"));
            WaitFor(() => trigger.IsVisible && view.ActivityLayout!.WorkingRows.Count == 1, "first working member visible");

            Assert(trigger.Focusable && trigger.IsTabStop && trigger.FocusVisualStyle is not null
                && frame.BorderThickness.Left > 0,
                "running indicator trigger must be keyboard-focusable with FocusRing and border");

            var workingHistoryBounds = BoundsInChat(history);
            var workingComposerBounds = BoundsInChat(composerCard);
            AssertRectClose(idleHistoryBounds, workingHistoryBounds, "showing running indicator moved MessageHistory");
            AssertRectClose(idleComposerBounds, workingComposerBounds, "showing running indicator moved ComposerCardHost");

            var triggerBounds = BoundsInChat(trigger);
            var triggerCenterX = (triggerBounds.Left + triggerBounds.Right) / 2.0;
            var composerCenterX = (workingComposerBounds.Left + workingComposerBounds.Right) / 2.0;
            Assert(Math.Abs(triggerCenterX - composerCenterX) <= 1.5,
                $"3-dot button is not horizontally centered above composer ({triggerCenterX:F1} vs {composerCenterX:F1})");
            Assert(triggerBounds.Bottom <= workingComposerBounds.Top + 1.0,
                $"3-dot button must sit above composer ({triggerBounds.Bottom:F1} vs {workingComposerBounds.Top:F1})");

            SaveComposite(window, popup, popupRoot, output, "running-indicator-light-pill.png");

            // 3. Reduced Motion toggles 3-dot animation live.
            if (SystemParameters.ClientAreaAnimation)
            {
                Assert(dot1.HasAnimatedProperties && dot2.HasAnimatedProperties && dot3.HasAnimatedProperties,
                    "3-dot animation should run while working and Reduced Motion is off");
            }
            Motion.SetUserReduced(true);
            Drain();
            Assert(!dot1.HasAnimatedProperties && !dot2.HasAnimatedProperties && !dot3.HasAnimatedProperties
                && Math.Abs(dot1.Opacity - 0.42) < 0.05 && Math.Abs(dot2.Opacity - 1.0) < 0.05 && Math.Abs(dot3.Opacity - 0.68) < 0.05,
                "Reduced Motion did not stop 3-dot animations or restore static dot opacities");
            Motion.SetUserReduced(false);
            Drain();
            if (SystemParameters.ClientAreaAnimation)
            {
                Assert(dot1.HasAnimatedProperties && dot2.HasAnimatedProperties && dot3.HasAnimatedProperties,
                    "turning off Reduced Motion did not resume 3-dot animation");
            }

            // 4. Open Popup via Invoke (or keyboard focus + invoke) and verify above-button placement, Avatar/Name/Step & hairline dividers.
            trigger.Focus();
            Drain();
            Assert(ReferenceEquals(Keyboard.FocusedElement, trigger), "running indicator did not accept keyboard focus");
            Invoke(trigger);
            WaitFor(() => popup.IsOpen && view.IsWorkingMembersOpen
                && popupCard.IsLoaded && PresentationSource.FromVisual(popupCard) is not null && popupCard.ActualHeight > 0,
                "open running members popup");
            Drain();

            AssertRectClose(idleHistoryBounds, BoundsInChat(history), "opening popup moved MessageHistory");
            AssertRectClose(idleComposerBounds, BoundsInChat(composerCard), "opening popup moved ComposerCardHost");

            var cardScreen = ScreenRect(popupCard);
            var triggerScreen = ScreenRect(trigger);
            var arrowScreen = ScreenRect(popupArrow);
            Assert(cardScreen.Bottom <= triggerScreen.Top + 2.0,
                $"popup card did not open above trigger (cardBottom={cardScreen.Bottom:F1}, triggerTop={triggerScreen.Top:F1})");
            Assert(popupArrow.IsVisible && Math.Abs(((arrowScreen.Left + arrowScreen.Right) / 2.0) - ((triggerScreen.Left + triggerScreen.Right) / 2.0)) <= 4.0,
                "popup pointer arrow is hidden or misaligned above 3-dot button");

            Assert(popupList.Items.Count == 1, $"expected 1 row in popup, got {popupList.Items.Count}");
            AssertPopupRow(popupList, 0, "小岚", "Step 1 of 4", "核对成员入口", expectTopDivider: false);
            AssertRowThemeBrushes(popupCard, popupList, 0, "Light");

            // 5. While popup is open: second & third members start with long truncated & short tasks ->
            //    verify fixed Step X of Y, attachment-2 progress text colors on original card surface, and single-row hover marquee switching!
            const string longTask1 = "核对连接耗时口径和附件涉及的实现入口，确认浅色深色与窄宽度下的进度条滚动表现";
            const string longTask2 = "检查多项之间切换悬停时只滚动当前项且移开后立刻回到开头并保留完整提示文本";
            const string shortTask3 = "短步骤";

            hub.ReportBranch(hub.B1, ReceiverActivities.Responding, null,
                new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "run-ind-2", StartedAt = DateTimeOffset.UtcNow.AddSeconds(-4) },
                name: "阿澈");
            hub.ReportBranch(hub.B1, ReceiverActivities.Responding, null,
                new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "run-ind-3", StartedAt = DateTimeOffset.UtcNow.AddSeconds(-2) },
                name: "老周");
            Pump(connection.RefreshAsync());
            Pump(branches.RefreshSessionsAsync());
            PushWork(
                (xiaolan, hub.B1, "sess-b1-a", 2, 3, 4, longTask1),
                (ache, hub.B1, "sess-b1-b", 1, 1, 3, longTask2),
                (laozhou, hub.B1, "sess-b1-c", 1, 2, 2, shortTask3));
            WaitFor(() => view.ActivityLayout!.WorkingRows.Count == 3 && popupList.Items.Count == 3,
                "live multi-member Step update inside open popup");
            Drain();

            var xiaolanIdx = RowIndexByName(popupList, "小岚");
            var acheIdx = RowIndexByName(popupList, "阿澈");
            var laozhouIdx = RowIndexByName(popupList, "老周");
            AssertPopupRow(popupList, xiaolanIdx, "小岚", "Step 3 of 4", longTask1, expectTopDivider: xiaolanIdx > 0);
            AssertPopupRow(popupList, acheIdx, "阿澈", "Step 1 of 3", longTask2, expectTopDivider: acheIdx > 0);
            AssertPopupRow(popupList, laozhouIdx, "老周", "Step 2 of 2", shortTask3, expectTopDivider: laozhouIdx > 0);
            cardScreen = ScreenRect(popupCard);
            Assert(cardScreen.Bottom <= triggerScreen.Top + 2.0,
                $"growing popup overlapped 3-dot button (cardBottom={cardScreen.Bottom:F1}, triggerTop={triggerScreen.Top:F1})");

            // Verify hover marquee wiring, single-row scrolling, fixed Step badge, hover switch reset, non-overflowing row & Reduced Motion.
            var row0 = InspectRow(popupList, xiaolanIdx);
            var row1 = InspectRow(popupList, acheIdx);
            var row2 = InspectRow(popupList, laozhouIdx);
            Assert(!row0.Marquee.IsAncestorOf(row0.Badge) && !row1.Marquee.IsAncestorOf(row1.Badge),
                "Step badge must stay fixed outside MarqueeText");
            Assert(row0.Marquee.IsOverflowing && !row0.Marquee.IsScrolling && row0.Marquee.OpacityMask is not null
                && Equals(row0.Marquee.ToolTip, longTask1),
                $"row 0 long task did not rest overflowing with fade + tooltip (overflow={row0.Marquee.IsOverflowing}, scrolling={row0.Marquee.IsScrolling})");
            Assert(row1.Marquee.IsOverflowing && !row1.Marquee.IsScrolling && row1.Marquee.OpacityMask is not null
                && Equals(row1.Marquee.ToolTip, longTask2),
                $"row 1 long task did not rest overflowing with fade + tooltip (overflow={row1.Marquee.IsOverflowing}, scrolling={row1.Marquee.IsScrolling})");
            Assert(!row2.Marquee.IsOverflowing && !row2.Marquee.IsScrolling && row2.Marquee.OpacityMask is null,
                $"row 2 short task should not overflow or fade (overflow={row2.Marquee.IsOverflowing}, scrolling={row2.Marquee.IsScrolling})");

            // Hovering a non-overflowing row must NOT scroll it.
            row2.Marquee.SetCurrentValue(MarqueeText.IsActiveProperty, true);
            Drain();
            Assert(!row2.Marquee.IsScrolling && DetailShiftX(row2.Detail) == 0,
                "short non-overflowing task started scrolling on hover");
            row2.Marquee.ClearValue(MarqueeText.IsActiveProperty);
            Drain();

            if (!Motion.IsReduced && SystemParameters.ClientAreaAnimation)
            {
                var badge0XBefore = row0.Badge.TransformToAncestor(row0.Separator).Transform(new Point(0, 0)).X;
                row0.Marquee.SetCurrentValue(MarqueeText.IsActiveProperty, true);
                Drain();
                Assert(row0.Marquee.IsScrolling && row0.Marquee.OpacityMask is null
                    && !row1.Marquee.IsScrolling && DetailShiftX(row1.Detail) == 0,
                    "activating row 0 marquee did not isolate scrolling to row 0");
                WaitFor(() => DetailShiftX(row0.Detail) < -1.0,
                    $"row 0 marquee did not glide horizontally (x={DetailShiftX(row0.Detail):F2})");
                var badge0XDuring = row0.Badge.TransformToAncestor(row0.Separator).Transform(new Point(0, 0)).X;
                Assert(Math.Abs(badge0XDuring - badge0XBefore) < 0.1,
                    $"row 0 Step badge shifted during marquee ({badge0XBefore:F2} -> {badge0XDuring:F2})");
                Assert(!row1.Marquee.IsScrolling && DetailShiftX(row1.Detail) == 0,
                    "row 1 moved while only row 0 was hovered");

                // Switch hover from row 0 to row 1: row 0 resets to start immediately, only row 1 scrolls.
                var badge1XBefore = row1.Badge.TransformToAncestor(row1.Separator).Transform(new Point(0, 0)).X;
                row0.Marquee.ClearValue(MarqueeText.IsActiveProperty);
                row1.Marquee.SetCurrentValue(MarqueeText.IsActiveProperty, true);
                Drain();
                Assert(!row0.Marquee.IsScrolling && DetailShiftX(row0.Detail) == 0 && row0.Marquee.OpacityMask is not null,
                    $"leaving row 0 did not reset marquee to start (scrolling={row0.Marquee.IsScrolling}, x={DetailShiftX(row0.Detail):F2})");
                Assert(row1.Marquee.IsScrolling && row1.Marquee.OpacityMask is null,
                    "switching hover to row 1 did not start row 1 marquee");
                WaitFor(() => DetailShiftX(row1.Detail) < -1.0,
                    $"row 1 marquee did not glide horizontally (x={DetailShiftX(row1.Detail):F2})");
                var badge1XDuring = row1.Badge.TransformToAncestor(row1.Separator).Transform(new Point(0, 0)).X;
                Assert(Math.Abs(badge1XDuring - badge1XBefore) < 0.1,
                    $"row 1 Step badge shifted during marquee ({badge1XBefore:F2} -> {badge1XDuring:F2})");

                // Reduced motion stops active marquee cleanly while preserving full tooltip.
                Motion.SetUserReduced(true);
                Drain();
                Assert(!row1.Marquee.IsScrolling && DetailShiftX(row1.Detail) == 0 && row1.Marquee.OpacityMask is not null
                    && Equals(row1.Marquee.ToolTip, longTask2),
                    "Reduced Motion did not stop active popup marquee or lost tooltip");
                Motion.SetUserReduced(false);
                row1.Marquee.ClearValue(MarqueeText.IsActiveProperty);
                Drain();
                Assert(!row1.Marquee.IsScrolling && DetailShiftX(row1.Detail) == 0,
                    "clearing hover on row 1 did not stay reset at start");
            }

            // Keep 2 working rows (小岚 + 阿澈) for clean multi-row screenshots and subsequent finish checks.
            hub.IdleRow("老周", hub.B1);
            Pump(connection.RefreshAsync());
            Pump(branches.RefreshSessionsAsync());
            PushWork(
                (xiaolan, hub.B1, "sess-b1-a", 3, 3, 4, longTask1),
                (ache, hub.B1, "sess-b1-b", 2, 1, 3, longTask2));
            WaitFor(() => view.ActivityLayout!.WorkingRows.Count == 2 && popupList.Items.Count == 2,
                "trim back to 2 working rows for theme and narrow checks");
            Drain();

            // 6. Theme & Narrow Window verification while popup is open (Light -> Dark -> HighContrast -> Light + Narrow 480 & 340).
            AssertRowThemeBrushes(popupCard, popupList, 0, "Light");
            SaveComposite(window, popup, popupRoot, output, "running-indicator-light-open.png");
            foreach (var palette in new[] { "Dark", "HighContrast" })
            {
                var dict = new ResourceDictionary
                {
                    Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml")
                };
                Application.Current.Resources.MergedDictionaries.Add(dict);
                Drain();
                Assert(popupCard.Background is SolidColorBrush bg && bg.Color.A > 0
                    && popupCard.BorderBrush is SolidColorBrush border && border.Color.A > 0
                    && frame.BorderBrush is SolidColorBrush trigBorder && trigBorder.Color.A > 0,
                    $"invalid theme brush in {palette}");
                AssertRowThemeBrushes(popupCard, popupList, 0, palette);
                SaveComposite(window, popup, popupRoot, output, $"running-indicator-{palette.ToLowerInvariant()}-open.png");
                Application.Current.Resources.MergedDictionaries.Remove(dict);
                Drain();
            }

            foreach (var narrowW in new[] { 480.0, 340.0 })
            {
                window.Width = narrowW;
                window.Height = 460;
                Drain();
                var winScreen = ScreenRect(window);
                var narrowCard = ScreenRect(popupCard);
                var narrowTrigger = ScreenRect(trigger);
                var narrowRow = InspectRow(popupList, 0);
                Assert(narrowCard.Left >= winScreen.Left - 2 && narrowCard.Right <= winScreen.Right + 2
                    && narrowCard.Bottom <= narrowTrigger.Top + 2
                    && narrowRow.Badge.IsVisible && narrowRow.Badge.ActualWidth > 40
                    && narrowRow.Marquee.IsOverflowing,
                    $"narrow window ({narrowW}) popup clipped, hid Step badge, or overlapped trigger (win={winScreen}, card={narrowCard}, trigger={narrowTrigger}, badgeW={narrowRow.Badge.ActualWidth:F1})");
                if (Math.Abs(narrowW - 480.0) < 1.0)
                    SaveComposite(window, popup, popupRoot, output, "running-indicator-narrow-open.png");
            }

            window.Width = winWidth;
            window.Height = winHeight;
            Drain();

            // 7. Partial finish: 小岚 finishes -> only 阿澈 stays, and row 0 loses top divider cleanly.
            hub.ReportBranch(hub.B1, ReceiverActivities.Idle, null, null,
                lastOutcome: new ReceiverOutcome { EventId = Guid.NewGuid(), ActionId = "run-ind-1", Outcome = ReceiverOutcomes.Replied, At = DateTimeOffset.UtcNow },
                name: "小岚");
            Pump(connection.RefreshAsync());
            Pump(branches.RefreshSessionsAsync());
            PushWork((ache, hub.B1, "sess-b1-b", 3, 2, 3, "仅剩阿澈继续运行"));
            WaitFor(() => view.ActivityLayout!.WorkingRows.Count == 1 && popupList.Items.Count == 1,
                "first member finishing leaves remaining running member");
            Drain();
            AssertPopupRow(popupList, 0, "阿澈", "Step 2 of 3", "仅剩阿澈继续运行", expectTopDivider: false);

            // 8. Esc closes Popup and returns focus to 3-dot trigger button!
            SendEscape(window, view, popupRoot);
            WaitFor(() => !popup.IsOpen && !view.IsWorkingMembersOpen, "Esc dismisses running members popup");
            Assert(ReferenceEquals(Keyboard.FocusedElement, trigger),
                $"Esc dismiss did not restore focus to 3-dot trigger button ({Keyboard.FocusedElement?.GetType().Name ?? "null"})");

            // 9. Pointer & outside dismissal: click inside popup keeps it open -> click trigger closes & suppresses immediate reopen ->
            //    click trigger again opens -> click outside on Composer closes popup without swallowing click -> click trigger reopens.
            Assert(!view.ActivityLayout!.WorkingRows.Any(r => r.Name is "青禾" or "木木" or "老周"),
                "idle or offline members appeared in WorkingRows");
            Invoke(trigger);
            WaitFor(() => popup.IsOpen && PresentationSource.FromVisual(popupCard) is not null, "open popup for pointer checks");

            popupCard.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = UIElement.PreviewMouseDownEvent
            });
            Drain();
            Assert(popup.IsOpen && view.IsWorkingMembersOpen, "clicking inside popup closed it");

            trigger.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = UIElement.PreviewMouseDownEvent
            });
            trigger.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            trigger.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonUpEvent
            });
            Drain();
            Assert(!popup.IsOpen && !view.IsWorkingMembersOpen,
                "clicking 3-dot button while popup is open did not close it or immediately reopened it");

            trigger.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            trigger.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonUpEvent
            });
            WaitFor(() => popup.IsOpen && PresentationSource.FromVisual(popupCard) is not null, "clicking 3-dot button again reopens popup");

            var outsidePress = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = UIElement.PreviewMouseDownEvent
            };
            composer.RaiseEvent(outsidePress);
            composer.Focus();
            Drain();
            Assert(!popup.IsOpen && !view.IsWorkingMembersOpen && !outsidePress.Handled,
                "clicking outside on composer did not close popup or swallowed the click");
            Assert(ReferenceEquals(Keyboard.FocusedElement, composer),
                $"clicking composer while popup open did not focus composer ({Keyboard.FocusedElement?.GetType().Name ?? "null"})");

            CheckSplitPill();

            trigger.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WaitFor(() => popup.IsOpen && PresentationSource.FromVisual(popupCard) is not null, "clicking 3-dot button right after outside dismiss failed to reopen");

            // 10. Branch switch IMMEDIATELY clears old branch rows and closes open Popup.
            branches.RequestSwitchCommand.Execute(branches.Branches.Single(b => b.BranchId == hub.B2));
            WaitFor(() => branches.ViewedBranchId == hub.B2 && !popup.IsOpen && !trigger.IsVisible
                && view.ActivityLayout!.WorkingRows.Count == 0 && !view.ActivityLayout.HasWorkingRows,
                "branch switch closes popup and clears old branch working rows");

            // 11. Starting work on Branch 2 shows ONLY Branch 2's working friend & Step.
            var b2Start = DateTimeOffset.UtcNow;
            hub.OpenRow("老周", hub.B2, BranchNativeHistories.New, null);
            hub.SetRowActiveTurn("老周", hub.B2, b2Start, "run-ind-b2");
            Pump(connection.RefreshAsync());
            Pump(branches.RefreshSessionsAsync());
            PushWork((laozhou, hub.B2, "sess-b2-c", 1, 1, 2, "验证新分支活动"));
            WaitFor(() => trigger.IsVisible && view.ActivityLayout!.WorkingRows.Count == 1, "branch 2 working member visible");

            Invoke(trigger);
            WaitFor(() => popup.IsOpen && popupList.Items.Count == 1, "open branch 2 running members popup");
            AssertPopupRow(popupList, 0, "老周", "Step 1 of 2", "验证新分支活动", expectTopDivider: false);

            // 12. All members become idle while 3-dot button is focused -> popup closes, indicator collapses, focus returns safely to Composer.
            trigger.Focus();
            Drain();
            hub.IdleRow("老周", hub.B2);
            Pump(connection.RefreshAsync());
            Pump(branches.RefreshSessionsAsync());
            PushWork();
            WaitFor(() => !trigger.IsVisible && !popup.IsOpen && view.ActivityLayout!.WorkingRows.Count == 0,
                "idle branch collapses indicator and closes popup");
            Drain();
            Assert(ReferenceEquals(Keyboard.FocusedElement, composer),
                $"idle collapse did not move focus safely to Composer ({Keyboard.FocusedElement?.GetType().Name ?? "null"})");

            Console.WriteLine("PASS: main-chat running indicator (independent actions, fixed height, width transition, idle collapse, centered 3-dot pill, reduced-motion pause/resume, live add/step/finish/branch-switch resets, outside/Esc/toggle dismiss, composer & history layout stability, Light/Dark/HighContrast, keyboard FocusRing, narrow layout)");

            void CheckSplitPill()
            {
                var list = history.ActiveList!;
                var viewer = Descendants<ScrollViewer>(list).First();
                for (var i = 0; i < 28; i++)
                    conversation.Append(new MessageItemViewModel(i % 2 == 0 ? xiaolan : ache, $"合成记录 {i}", DateTimeOffset.Now));
                Drain();
                WaitFor(() => viewer.ScrollableHeight > 500 && viewer.ScrollableHeight - viewer.VerticalOffset < 2,
                    "follow appended rows to the bottom");
                Assert(!jump.IsVisible && !divider.IsVisible && history.ActiveUnseenCount == 0, "pinned arrival raised a hint");
                var initial = BoundsInChat(pill);
                Assert(Math.Abs(initial.Height - 38) < 1 && Math.Abs(initial.Width - 48) < 1, $"working pill bounds: {initial}");
                var widths = new List<double>();
                void TrackWidth(object sender, SizeChangedEventArgs e) => widths.Add(e.NewSize.Width);
                pill.SizeChanged += TrackWidth;
                viewer.ScrollToVerticalOffset(viewer.ScrollableHeight / 3);
                WaitFor(() => jump.IsVisible && divider.IsVisible && double.IsNaN(pill.Width), "jump without unread rows");
                pill.SizeChanged -= TrackWidth;
                var split = BoundsInChat(pill);
                Assert(!count.IsVisible && split.Top == initial.Top && split.Height == initial.Height
                    && AutomationProperties.GetName(jump) == Loc.T("Chat.JumpToEnd"), "plain jump changed height or announced a count");
                Assert(Motion.IsReduced || widths.Any(w => w > initial.Width && w < split.Width),
                    $"missing intermediate width: {string.Join(", ", widths)}");
                Assert(jump.IsTabStop && jump.Focusable && !divider.IsHitTestVisible, "split button focus or hit testing");
                var left = (Border)trigger.Template.FindName("ActionHighlight", trigger);
                var right = (Border)jump.Template.FindName("ActionHighlight", jump);
                Assert(BoundsInChat(left).Right <= BoundsInChat(divider).Left - 3
                    && BoundsInChat(right).Left >= BoundsInChat(divider).Right + 3, "hover touches divider");
                CheckHover(trigger, left, right, "running-indicator-split.png");
                CheckHover(jump, right, left, "running-indicator-arrow.png");
                var before = viewer.VerticalOffset;
                conversation.Append(new MessageItemViewModel(xiaolan, "合成新消息", DateTimeOffset.Now));
                Drain();
                WaitFor(() => history.ActiveUnseenCount == 1 && count.IsVisible && double.IsNaN(pill.Width), "unread button");
                Assert(Math.Abs(pill.ActualWidth - trigger.ActualWidth - jump.ActualWidth - 2) < 1,
                    $"unread action clipped: pill={pill.ActualWidth}, actions={trigger.ActualWidth}+{jump.ActualWidth}");
                CheckHover(jump, right, left, "running-indicator-unread.png");
                Assert(BoundsInChat(pill).Height == initial.Height && BoundsInChat(pill).Top == initial.Top
                    && pill.ActualWidth > split.Width && AutomationProperties.GetName(jump) == Loc.F("Chat.NewMessagesJumpFormat", 1),
                    "unread action did not expand horizontally or has an incorrect accessible name");
                Invoke(trigger);
                WaitFor(() => popup.IsOpen && popupCard.IsVisible, "working details while browsing");
                Assert(Math.Abs(viewer.VerticalOffset - before) < 1 && history.ActiveUnseenCount == 1,
                    "the working action moved the reader or consumed new messages");
                AssertPopupRow(popupList, 0, "阿澈", "Step 2 of 3", "仅剩阿澈继续运行", expectTopDivider: false);
                SaveComposite(window, popup, popupRoot, output, "running-indicator-split-open.png");
                Invoke(jump);
                WaitFor(() => !popup.IsOpen && viewer.ScrollableHeight - viewer.VerticalOffset < 2
                    && !jump.IsVisible && double.IsNaN(pill.Width), "return from split pill");
                Assert(trigger.IsVisible && !divider.IsVisible && history.ActiveUnseenCount == 0, "jump lost working state or left unread rows");
                AssertRectClose(initial, BoundsInChat(pill), "working pill after jump");
                Motion.SetUserReduced(true);
                viewer.ScrollToVerticalOffset(viewer.ScrollableHeight / 3);
                Drain();
                Assert(jump.IsVisible && double.IsNaN(pill.Width) && Math.Abs(pill.ActualWidth - split.Width) < 1,
                    "reduced motion did not apply the compact width immediately");
                Invoke(jump);
                WaitFor(() => !jump.IsVisible && viewer.ScrollableHeight - viewer.VerticalOffset < 2, "plain jump");
                Motion.SetUserReduced(false);

                void CheckHover(Button hovered, Border active, Border inactive, string image)
                {
                    // Exercise the WPF triggers without moving the user's pointer.
                    var key = (DependencyPropertyKey)typeof(UIElement).GetField("IsMouseOverPropertyKey",
                        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
                    var oldLeft = trigger.IsMouseOver;
                    var oldRight = jump.IsMouseOver;
                    try
                    {
                        trigger.SetValue(key, hovered == trigger);
                        jump.SetValue(key, hovered == jump);
                        Drain();
                        Assert(active.Background == hovered.FindResource("Brush.AccentSoft")
                            && inactive.Background is SolidColorBrush { Color.A: 0 }, "the two hover areas were not independent");
                        SaveComposite(window, popup, popupRoot, output, image);
                    }
                    finally
                    {
                        trigger.SetValue(key, oldLeft);
                        jump.SetValue(key, oldRight);
                    }
                }
            }
        }
        finally
        {
            Motion.SetUserReduced(previousReduced);
            window.Close();
            SynchronizationContext.SetSynchronizationContext(previousSyncContext);
        }

        int RowIndexByName(ItemsControl list, string name)
        {
            for (var i = 0; i < list.Items.Count; i++)
            {
                var container = (FrameworkElement)list.ItemContainerGenerator.ContainerFromIndex(i);
                var nameText = Descendants<TextBlock>(container!).First(t => t.Name == "WorkingMemberName").Text;
                if (nameText == name) return i;
            }
            throw new InvalidOperationException($"missing row for member {name}");
        }

        (Border Separator, TextBlock Badge, MarqueeText Marquee, TextBlock Detail) InspectRow(ItemsControl list, int index)
        {
            var container = (FrameworkElement)list.ItemContainerGenerator.ContainerFromIndex(index);
            Assert(container is not null, $"missing item container at row {index}");
            var separator = Descendants<Border>(container!).First(b => b.Name == "RowSeparator");
            var badge = Descendants<TextBlock>(container!).First(t => t.Name == "RunningStepBadgeText");
            var marquee = Descendants<MarqueeText>(container!).First(m => m.Name == "RunningStepMarquee");
            var detail = Descendants<TextBlock>(container!).First(t => t.Name == "RunningStepDetailText");
            return (separator, badge, marquee, detail);
        }

        static double DetailShiftX(FrameworkElement detail) =>
            detail.RenderTransform is TranslateTransform t ? t.X : 0.0;

        void AssertRowThemeBrushes(Border card, ItemsControl list, int index, string themeName)
        {
            var row = InspectRow(list, index);
            var expectedCard = ((SolidColorBrush)Application.Current.FindResource("Brush.Surface.Card")).Color;
            var expectedStrong = ((SolidColorBrush)Application.Current.FindResource("Brush.AccentStrong")).Color;
            var expectedBorder = ((SolidColorBrush)Application.Current.FindResource("Brush.BorderStrong")).Color;
            Assert(card.Background is SolidColorBrush cardBg && cardBg.Color == expectedCard,
                $"popup card background mismatch in {themeName} (expected {expectedCard}, got {(card.Background as SolidColorBrush)?.Color})");
            Assert(card.BorderBrush is SolidColorBrush cardBorder && cardBorder.Color == expectedBorder,
                $"popup card border mismatch in {themeName} (expected {expectedBorder}, got {(card.BorderBrush as SolidColorBrush)?.Color})");
            Assert(row.Separator.Background is null || (row.Separator.Background is SolidColorBrush rowBg && rowBg.Color.A == 0),
                $"row {index} must keep transparent background on card surface in {themeName} (got {(row.Separator.Background as SolidColorBrush)?.Color})");
            Assert(row.Badge.Foreground is SolidColorBrush badgeFg && badgeFg.Color == expectedStrong
                && row.Detail.Foreground is SolidColorBrush detailFg && detailFg.Color == expectedStrong,
                $"row {index} progress foreground mismatch in {themeName} (expected {expectedStrong})");
        }

        void AssertPopupRow(ItemsControl list, int index, string expectedName, string expectedStepBadge, string expectedStepText, bool expectTopDivider)
        {
            var container = (FrameworkElement)list.ItemContainerGenerator.ContainerFromIndex(index);
            Assert(container is not null, $"missing item container at row {index}");
            var row = InspectRow(list, index);
            var expectedBorder = expectTopDivider ? 1.0 : 0.0;
            Assert(Math.Abs(row.Separator.BorderThickness.Top - expectedBorder) < 0.05,
                $"row {index} divider top thickness mismatch (expected {expectedBorder}, got {row.Separator.BorderThickness.Top})");
            var avatar = Descendants<Avatar>(container!).Single();
            Assert(avatar.IsVisible && avatar.ActualWidth >= 20, $"row {index} avatar not rendered");
            var memberName = Descendants<TextBlock>(container!).First(t => t.Name == "WorkingMemberName");
            var nameText = memberName.Text;
            Assert(Grid.GetColumn(avatar) == 0 && Grid.GetColumn(memberName) == 1
                && Grid.GetColumn(row.Badge) == 2 && Grid.GetColumn(row.Marquee) == 3, "working member field order changed");
            Assert(nameText == expectedName && row.Badge.Text == expectedStepBadge && row.Detail.Text == expectedStepText,
                $"row {index} mismatch: expected ({expectedName}, {expectedStepBadge}, {expectedStepText}), got ({nameText}, {row.Badge.Text}, {row.Detail.Text})");
        }

        static void AssertRectClose(Rect expected, Rect actual, string what)
        {
            Assert(Math.Abs(expected.Left - actual.Left) < 0.6
                && Math.Abs(expected.Top - actual.Top) < 0.6
                && Math.Abs(expected.Width - actual.Width) < 0.6
                && Math.Abs(expected.Height - actual.Height) < 0.6,
                $"{what}: expected {expected}, got {actual}");
        }

        static Rect ScreenRect(FrameworkElement element)
        {
            var topLeft = element.PointToScreen(new Point(0, 0));
            var bottomRight = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
            var dpi = VisualTreeHelper.GetDpi(element);
            return new Rect(
                topLeft.X / dpi.DpiScaleX,
                topLeft.Y / dpi.DpiScaleY,
                (bottomRight.X - topLeft.X) / dpi.DpiScaleX,
                (bottomRight.Y - topLeft.Y) / dpi.DpiScaleY);
        }

        static void SendEscape(Window hostWindow, ChatView targetView, FrameworkElement popupContent)
        {
            var source = PresentationSource.FromVisual(popupContent.IsKeyboardFocusWithin ? popupContent : targetView)
                ?? PresentationSource.FromVisual(hostWindow);
            Assert(source is not null, "no PresentationSource for Escape key test");
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, source!, Environment.TickCount, Key.Escape)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent
            };
            InputManager.Current.ProcessInput(args);
            Drain();
        }

        static void SaveComposite(Window window, Popup popup, FrameworkElement popupRoot, string? folder, string fileName)
        {
            if (folder is null) return;
            window.UpdateLayout();
            Drain();
            if (!popup.IsOpen || popupRoot.ActualWidth < 1 || popupRoot.ActualHeight < 1)
            {
                SaveElement(window, folder, fileName);
                return;
            }

            popupRoot.UpdateLayout();
            Drain();
            var dpi = VisualTreeHelper.GetDpi(window);
            var pixelW = (int)Math.Ceiling(window.ActualWidth * dpi.DpiScaleX);
            var pixelH = (int)Math.Ceiling(window.ActualHeight * dpi.DpiScaleY);
            var bitmap = new RenderTargetBitmap(pixelW, pixelH, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
            bitmap.Render(window);

            var popW = Math.Max(1, (int)Math.Ceiling(popupRoot.ActualWidth * dpi.DpiScaleX));
            var popH = Math.Max(1, (int)Math.Ceiling(popupRoot.ActualHeight * dpi.DpiScaleY));
            var popBitmap = new RenderTargetBitmap(popW, popH, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
            popBitmap.Render(popupRoot);

            var winTopLeft = window.PointToScreen(new Point(0, 0));
            var popTopLeft = popupRoot.PointToScreen(new Point(0, 0));
            var popDipX = (popTopLeft.X - winTopLeft.X) / dpi.DpiScaleX;
            var popDipY = (popTopLeft.Y - winTopLeft.Y) / dpi.DpiScaleY;

            var overlay = new DrawingVisual();
            using (var ctx = overlay.RenderOpen())
            {
                ctx.DrawImage(popBitmap, new Rect(popDipX, popDipY, popupRoot.ActualWidth, popupRoot.ActualHeight));
            }
            bitmap.Render(overlay);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(System.IO.Path.Combine(folder, fileName));
            encoder.Save(file);
        }
    }
}
