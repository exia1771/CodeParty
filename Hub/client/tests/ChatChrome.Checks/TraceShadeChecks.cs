using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Sessions;

internal static class TraceShadeChecks
{
    internal static void Run(string? screenshots, bool useSystemMouse = false)
    {
        var previousStore = ShellLayoutStore.Shared;
        var tempDir = Path.Combine(Path.GetTempPath(), "HarnessHub-trace-shade-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var store = new ShellLayoutStore(tempDir);
        ShellLayoutStore.Shared = store;
        var previousReduced = Motion.IsReduced;
        Motion.SetUserReduced(true);
        try
        {
            CheckHandleToggleDragResizeAndScroll(store, screenshots);
            if (useSystemMouse) CheckHandleHoverPressedAndRealMouse(screenshots);
            CheckNarrowWindowAndFilterPopup(screenshots);
            CheckTaskTraceLocateWithoutActivityBubbles();
            Console.WriteLine("PASS: trace roll-down shade handle, highlight clipping and hit targets, drag, resize, narrow window, filter, scroll preservation, and task-trace locate verified");
        }
        finally
        {
            Motion.SetUserReduced(previousReduced);
            ShellLayoutStore.Shared = previousStore;
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CheckHandleToggleDragResizeAndScroll(ShellLayoutStore store, string? screenshots)
    {
        var group = CreateSyntheticConversation(messageCount: 60, out var member, out var projectId, out var branchId, out var targetMessage);
        using var feed = new TimelineActivitiesViewModel(new ServiceGateway(() => null, null), projectId, () => branchId);
        group.SetTimelineActivities(feed);
        var host = new ChatFixture(group);
        var chat = new ChatView { DataContext = host };
        var window = CreateWindow(chat, 1120, 760);
        try
        {
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            Drain();

            // 1. Dual tabs removed; trapezoid handle flush beneath HeaderDivider, horizontally centered.
            Assert(chat.FindName("PresentationTabs") is null
                && chat.FindName("BubbleTab") is null
                && chat.FindName("ListTab") is null,
                "legacy dual tabs were not removed from ChatView");
            var headerTools = (Panel)chat.FindName("HeaderTools");
            var handleContainer = (FrameworkElement)chat.FindName("TraceShadeHandleContainer");
            var handleChrome = (TrapezoidChrome)chat.FindName("TraceShadeHandleChrome");
            var toggle = (ToggleButton)chat.FindName("TraceShadeToggle");
            var label = (TextBlock)chat.FindName("TraceShadeLabel");
            var filter = (ToggleButton)chat.FindName("ListFilterButton");
            var shadePanel = (Grid)chat.FindName("TraceShadePanel");
            var listSurface = (ChatListView)chat.FindName("ListSurface");
            var reading = (FrameworkElement)chat.FindName("ReadingArea");
            var divider = (FrameworkElement)chat.FindName("HeaderDivider");

            Assert(!headerTools.Children.Contains(filter) && handleContainer.IsAncestorOf(filter) && handleContainer.IsAncestorOf(toggle),
                "ListFilterButton was not moved onto the trapezoid handle");
            Assert(handleChrome.ActualWidth > 60 && handleChrome.ActualHeight >= 24 && shadePanel.Visibility == Visibility.Collapsed && !filter.IsVisible,
                $"closed trapezoid handle or panel state unexpected: chrome={handleChrome.RenderSize}, panel={shadePanel.Visibility}");
            var compactHandleWidth = handleChrome.ActualWidth;
            var face = FindTemplateChild<Border>(toggle, "Face") ?? throw new InvalidOperationException("TraceShadeToggle template missing Face border");
            void CheckHandleHitTargets()
            {
                var size = handleChrome.RenderSize;
                Assert(handleChrome.Child?.Clip is not null, "trace shade handle did not clip highlight to the trapezoid");
                bool Hits(Visual target, Point point) =>
                    handleChrome.InputHitTest(point) is Visual hit && (hit == target || target.IsAncestorOf(hit));

                Assert(Hits(toggle, new Point(size.Width / 3, size.Height / 2)), "left trace hit target was lost");
                Assert(!Hits(toggle, new Point(2, size.Height - 3)), "trace hit target leaked outside the left slope");
                var faceBounds = face.TransformToAncestor(handleChrome).TransformBounds(new Rect(face.RenderSize));
                if (filter.IsVisible)
                {
                    var filterBounds = filter.TransformToAncestor(handleChrome).TransformBounds(new Rect(filter.RenderSize));
                    Assert(faceBounds.Right <= filterBounds.Left, "trace highlight overlapped the filter button");
                    var filterCenter = new Point(filterBounds.Left + filterBounds.Width / 2, filterBounds.Top + filterBounds.Height / 2);
                    Assert(Hits(filter, filterCenter) && !Hits(toggle, filterCenter), "filter hit target was not independent");
                }
                else
                {
                    Assert(Hits(toggle, new Point(size.Width * 2 / 3, size.Height / 2)), "closed trace handle lost its right hit target");
                }
            }
            void CheckHandleLabel()
            {
                var bounds = label.TransformToAncestor(handleChrome).TransformBounds(new Rect(label.RenderSize));
                Assert(bounds.Left >= 12 && Math.Abs(bounds.Left - (handleChrome.ActualWidth - bounds.Right)) <= 1
                    && Math.Abs(handleChrome.ActualWidth - compactHandleWidth) <= 1,
                    $"trace label was not centered in the same compact handle: label={bounds}, width={handleChrome.ActualWidth:F1}");
                if (filter.IsVisible)
                    Assert(filter.TranslatePoint(default, handleChrome).X >= bounds.Right,
                        "the filter covered the centered trace label");
            }
            CheckHandleLabel();
            CheckHandleHitTargets();
            var closedHandleTop = handleContainer.TranslatePoint(default, reading).Y;
            var closedHandleBottom = handleContainer.TranslatePoint(new Point(0, handleContainer.ActualHeight), reading).Y;
            var historyTop = history.TranslatePoint(default, reading).Y;
            var handleReserve = (FrameworkElement)chat.FindName("TraceShadeHandleReserve");
            var dividerBottom = divider.TranslatePoint(new Point(0, divider.ActualHeight), reading).Y;
            Assert(closedHandleTop >= dividerBottom - 1.5 && closedHandleTop <= dividerBottom + 4,
                $"closed trapezoid handle is not below HeaderDivider: handleTop={closedHandleTop:F1}, dividerBottom={dividerBottom:F1}");
            Assert(handleReserve.Visibility == Visibility.Visible && Math.Abs(handleReserve.ActualHeight - ChatView.TraceShadeHandleHeight) <= 0.5
                && closedHandleBottom <= historyTop + 0.5,
                $"closed trapezoid handle overlapped MessageHistory: reserve={handleReserve.ActualHeight:F1}, handleBottom={closedHandleBottom:F1}, historyTop={historyTop:F1}");
            var baselineHistoryHeight = history.ActualHeight;
            FlatShellChecks.Save(window, screenshots, "trace-shade-closed-light.png");

            // 2. Scroll conversation to mid-history; opening, scrolling trace, resizing, and closing must preserve exact offset.
            var activeList = history.ActiveList ?? throw new InvalidOperationException("ActiveList not ready");
            var chatScroll = Descendants<ScrollViewer>(activeList).First();
            Assert(chatScroll.ScrollableHeight > 200, $"expected scrollable chat history, got {chatScroll.ScrollableHeight:F1}");
            var savedChatOffset = Math.Round(chatScroll.ScrollableHeight * 0.42);
            chatScroll.ScrollToVerticalOffset(savedChatOffset);
            Drain();
            var baselineOffset = chatScroll.VerticalOffset;
            Assert(baselineOffset > 200 && baselineOffset < chatScroll.ScrollableHeight - 200,
                $"could not position chat scroll to mid-history: expected~{savedChatOffset:F1}, actual={baselineOffset:F1}, scrollable={chatScroll.ScrollableHeight:F1}");

            group.Draft = "卷帘开合保留草稿";

            // 3. Click open & close via real ToggleButton UIA pattern.
            InvokeToggle(toggle);
            Assert(chat.IsListMode && shadePanel.Visibility == Visibility.Visible && shadePanel.ActualHeight >= ChatView.TraceShadeMinHeight - 1,
                $"clicking trapezoid handle did not open trace shade: open={chat.IsListMode}, height={shadePanel.ActualHeight:F1}");
            CheckHandleLabel();
            CheckHandleHitTargets();
            Assert(Math.Abs(history.ActualHeight - baselineHistoryHeight) <= 0.5,
                $"opening trace shade changed MessageHistory height: before={baselineHistoryHeight:F1}, after={history.ActualHeight:F1}");
            Assert(Math.Abs(chatScroll.VerticalOffset - baselineOffset) <= 0.5,
                $"opening trace shade moved chat scroll: before={baselineOffset:F1}, after={chatScroll.VerticalOffset:F1}");
            Assert(group.Draft == "卷帘开合保留草稿", "opening trace shade lost composer draft");
            FlatShellChecks.Save(window, screenshots, "trace-shade-open-light.png");

            // Scroll inside trace list and verify chat scroll remains untouched.
            var traceRows = (ListBox)listSurface.FindName("Rows");
            var traceScroll = Descendants<ScrollViewer>(traceRows).First();
            traceScroll.ScrollToTop();
            Drain();
            var traceContent = Descendants<ScrollContentPresenter>(traceScroll).First();
            var traceBar = Descendants<ScrollBar>(traceScroll).First(bar => bar.Name == "PART_VerticalScrollBar");
            var contentRight = traceContent.TranslatePoint(new Point(traceContent.ActualWidth, 0), traceScroll).X;
            var scrollbarLeft = traceBar.TranslatePoint(default, traceScroll).X;
            Assert(traceBar.IsVisible && scrollbarLeft - contentRight >= 6,
                $"trace content overlapped the scrollbar or left insufficient clearance ({scrollbarLeft - contentRight:F1} DIP)");
            Assert(Math.Abs(chatScroll.VerticalOffset - baselineOffset) <= 0.5,
                $"scrolling inside trace shade moved chat scroll: before={baselineOffset:F1}, after={chatScroll.VerticalOffset:F1}");

            // 4. Resize width and height via resize thumbs; verify column width updates & persistence.
            var widthBefore = shadePanel.ActualWidth;
            var heightBefore = shadePanel.ActualHeight;
            var rightThumb = (Thumb)chat.FindName("TraceShadeResizeRight");
            var bottomThumb = (Thumb)chat.FindName("TraceShadeResizeBottom");
            DragThumb(rightThumb, horizontal: -60, vertical: 0);
            Assert(shadePanel.ActualWidth < widthBefore - 40
                && ChatView.GetColumnWidth(listSurface) <= shadePanel.ActualWidth - 4,
                $"right resize thumb did not narrow shade cleanly: before={widthBefore:F1}, after={shadePanel.ActualWidth:F1}, col={ChatView.GetColumnWidth(listSurface):F1}");
            DragThumb(bottomThumb, horizontal: 0, vertical: -70);
            Assert(shadePanel.ActualHeight < heightBefore - 30
                && shadePanel.ActualHeight >= ChatView.TraceShadeMinHeight - 1,
                $"bottom resize thumb did not resize height cleanly: before={heightBefore:F1}, after={shadePanel.ActualHeight:F1}");
            Assert(Math.Abs(history.ActualHeight - baselineHistoryHeight) <= 0.5,
                $"resizing trace shade changed MessageHistory height: before={baselineHistoryHeight:F1}, after={history.ActualHeight:F1}");
            Assert(Math.Abs(chatScroll.VerticalOffset - baselineOffset) <= 0.5,
                $"resizing trace shade moved chat scroll: before={baselineOffset:F1}, after={chatScroll.VerticalOffset:F1}");

            store.WaitForPendingSavesAsync().GetAwaiter().GetResult();
            var persisted = store.TraceShadeSize;
            Assert(persisted.Width is > 0 && persisted.Height is > 0,
                $"resized shade dimensions were not persisted: width={persisted.Width}, height={persisted.Height}");

            // Double-click bottom thumb resets dimensions to defaults.
            bottomThumb.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = Control.MouseDoubleClickEvent
            });
            Drain();
            Assert(chat.TraceShadeWidth is null && chat.TraceShadeHeight is null,
                "double-clicking resize thumb did not reset trace shade dimensions");

            // Click handle again to close; chat scroll stays exact.
            InvokeToggle(toggle);
            Assert(!chat.IsListMode && shadePanel.Visibility == Visibility.Collapsed, "second click did not close trace shade");
            Assert(Math.Abs(history.ActualHeight - baselineHistoryHeight) <= 0.5,
                $"closing trace shade changed MessageHistory height: before={baselineHistoryHeight:F1}, after={history.ActualHeight:F1}");
            Assert(Math.Abs(chatScroll.VerticalOffset - baselineOffset) <= 0.5,
                $"closing trace shade moved chat scroll: before={baselineOffset:F1}, after={chatScroll.VerticalOffset:F1}");

            // 5. Downward pull drag from closed: short pull rolls back; full downward pull opens and records height.
            chat.BeginTraceShadeDrag(wasOpen: false, startHeight: 0);
            chat.UpdateTraceShadeDrag(30);
            Drain();
            Assert(shadePanel.Visibility == Visibility.Visible && Math.Abs(shadePanel.ActualHeight - 30) <= 2,
                $"live downward drag did not preview shade height: height={shadePanel.ActualHeight:F1}");
            chat.EndTraceShadeDrag(commit: true);
            Drain();
            Assert(!chat.IsListMode && shadePanel.Visibility == Visibility.Collapsed,
                "short downward drag below threshold did not roll back closed");

            chat.BeginTraceShadeDrag(wasOpen: false, startHeight: 0);
            chat.UpdateTraceShadeDrag(280);
            Drain();
            chat.EndTraceShadeDrag(commit: true);
            Drain();
            Assert(chat.IsListMode && shadePanel.Visibility == Visibility.Visible && Math.Abs(shadePanel.ActualHeight - 280) <= 2,
                $"full downward drag did not open shade at pulled height: open={chat.IsListMode}, height={shadePanel.ActualHeight:F1}");

            // Upward pull drag while open rolls shade shut.
            chat.BeginTraceShadeDrag(wasOpen: true, startHeight: shadePanel.ActualHeight);
            chat.UpdateTraceShadeDrag(32);
            Drain();
            chat.EndTraceShadeDrag(commit: true);
            Drain();
            Assert(!chat.IsListMode && shadePanel.Visibility == Visibility.Collapsed,
                "upward drag above close threshold did not close trace shade");
            Assert(Math.Abs(chatScroll.VerticalOffset - baselineOffset) <= 0.5,
                $"drag open/close moved chat scroll: before={baselineOffset:F1}, after={chatScroll.VerticalOffset:F1}");

            // 6. The filter is only available when the shade is open.
            var popup = (Popup)chat.FindName("ListFilterPopup");
            Assert(!filter.IsVisible && !popup.IsOpen, "the closed trace shade exposed a filter action");
            filter.IsChecked = true;
            filter.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Drain();
            Assert(!chat.IsListMode && !popup.IsOpen, "the hidden filter could open the trace shade");
            InvokeToggle(toggle);
            Assert(filter.IsVisible, "open trace shade did not expose its filter");
            filter.IsChecked = true;
            filter.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Drain();
            Assert(popup.IsOpen && popup.PlacementTarget == filter, "filter popup did not open from the open shade handle");
            FlatShellChecks.Save(window, screenshots, "trace-shade-filter-open.png");

            // Escape closes popup first without closing shade; second Escape on open shade closes shade.
            filter.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(filter), 0, Key.Escape)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent
            });
            Drain();
            Assert(!popup.IsOpen && chat.IsListMode, "Escape did not close filter popup while keeping shade open");

            handleContainer.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(handleContainer), 0, Key.Escape)
            {
                RoutedEvent = Keyboard.KeyDownEvent
            });
            Drain();
            Assert(!chat.IsListMode && !filter.IsVisible, "Escape did not close the trace shade and hide its filter");

            // 7. NavigateToList opens shade and reveals target message; NavigateFromList closes shade and locates message.
            chat.NavigateToList(new ChatNavigationTarget(MessageId: targetMessage.MessageId));
            Drain();
            Assert(chat.IsListMode && listSurface.VisibleRows.Contains(targetMessage) && targetMessage.IsListExpanded,
                "NavigateToList did not open shade and reveal target message");

            var locateTask = chat.NavigateFromListAsync(new ChatNavigationTarget(MessageId: targetMessage.MessageId));
            Phase1MainWindowFixture.PumpTask(locateTask);
            Drain();
            Assert(!chat.IsListMode, "NavigateFromListAsync did not close trace shade");
        }
        finally
        {
            window.Close();
            Drain();
        }
    }

    private static void CheckNarrowWindowAndFilterPopup(string? screenshots)
    {
        var group = CreateSyntheticConversation(messageCount: 24, out _, out var projectId, out var branchId, out _);
        using var feed = new TimelineActivitiesViewModel(new ServiceGateway(() => null, null), projectId, () => branchId);
        group.SetTimelineActivities(feed);
        var host = new ChatFixture(group);
        var chat = new ChatView { DataContext = host };
        var window = CreateWindow(chat, 480, 620);
        try
        {
            window.Left = SystemParameters.WorkArea.Left + 32;
            window.Top = SystemParameters.WorkArea.Top + 32;
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            Drain();

            // Even if the user had a wide preferred width, narrow viewport clamps strictly inside ReadingArea.
            chat.ResizeTraceShade(width: 980, height: 900, persist: false);
            chat.SetListMode(true);
            Drain();

            var reading = (FrameworkElement)chat.FindName("ReadingArea");
            var shadePanel = (Grid)chat.FindName("TraceShadePanel");
            var handle = (FrameworkElement)chat.FindName("TraceShadeHandleContainer");
            var listSurface = (ChatListView)chat.FindName("ListSurface");
            var filter = (ToggleButton)chat.FindName("ListFilterButton");
            var popup = (Popup)chat.FindName("ListFilterPopup");

            Assert(shadePanel.ActualWidth <= reading.ActualWidth - 4 + 1,
                $"narrow shade overflowed ReadingArea width: shade={shadePanel.ActualWidth:F1}, reading={reading.ActualWidth:F1}");
            Assert(ChatView.GetColumnWidth(listSurface) <= shadePanel.ActualWidth - 4,
                $"narrow trace list column overflowed shade card: col={ChatView.GetColumnWidth(listSurface):F1}, shade={shadePanel.ActualWidth:F1}");
            var handleBottom = handle.TranslatePoint(new Point(0, handle.ActualHeight), reading).Y;
            Assert(handleBottom <= reading.ActualHeight + 1,
                $"narrow shade pushed trapezoid handle out of ReadingArea: handleBottom={handleBottom:F1}, readingHeight={reading.ActualHeight:F1}");

            filter.IsChecked = true;
            filter.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Drain();
            Assert(popup.IsOpen, "narrow handle filter popup did not open");
            var card = (FrameworkElement)popup.Child;
            var cardLeft = card.PointToScreen(default).X;
            var cardRight = card.PointToScreen(new Point(card.ActualWidth, 0)).X;
            var winLeft = window.PointToScreen(default).X;
            var winRight = window.PointToScreen(new Point(window.ActualWidth, 0)).X;
            Assert(cardLeft >= winLeft - 2 && cardRight <= winRight + 2,
                $"narrow filter popup overflowed window bounds: card=[{cardLeft:F1},{cardRight:F1}], win=[{winLeft:F1},{winRight:F1}]");
            FlatShellChecks.Save(window, screenshots, "trace-shade-narrow-480.png");
            popup.IsOpen = false;
            Drain();
        }
        finally
        {
            window.Close();
            Drain();
        }
    }

    /// <summary>
    /// Verifies 龙娘's cross-feature requirement: locating from a task trace (<c>SessionTaskId</c>) resolves the
    /// conversation message via the migrated live activity source (<c>Work.Plans</c> + <c>Activity.AllRows</c> +
    /// confirmed attribution) even when <c>group.ChatItems</c> contains zero <c>FriendActivityBubbleViewModel</c>s.
    /// </summary>
    private static void CheckTaskTraceLocateWithoutActivityBubbles()
    {
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var membershipId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var member = new MemberViewModel("Astra", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Working, "", [])
        {
            AgentId = agentId,
            MembershipId = membershipId
        };
        var group = new GroupViewModel("任务轨迹定位校验", "", [Colors.CadetBlue, Colors.SteelBlue], [member], new SyntheticChannel())
        {
            ProjectId = projectId
        };

        var messages = new List<MessageItemViewModel>();
        for (var i = 0; i < 36; i++)
        {
            var isMine = i % 2 == 0;
            var item = new MessageItemViewModel(
                isMine ? null : member,
                $"合成定位验证消息 #{i + 1}：核对任务轨迹无活动气泡时仍能定位到真实会话消息。",
                now.AddMinutes(-40 + i))
            {
                MessageId = Guid.NewGuid()
            };
            group.AppendTimeline(item, item.CreatedAt);
            messages.Add(item);
        }

        // Target message #4 is well above the bottom viewport so scrolling to it moves VerticalOffset noticeably.
        var liveAnchorMessage = messages[4];
        var historicalAnchorMessage = messages[10];
        var liveTaskId = Guid.NewGuid();
        var historicalTaskId = Guid.NewGuid();
        var liveActionId = "act:live-task-locate:1";
        var historicalActionId = "act:hist-task-locate:1";

        // Publish live member turn + Work.Plans (the migrated real-time activity source used by All Members).
        var liveStatusView = new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            InstallationId = Guid.NewGuid(),
            ReceiverInstanceId = Guid.NewGuid(),
            InstanceStartedAt = now.AddMinutes(-10),
            ReportedAt = now,
            ExpiresAt = now.AddMinutes(5),
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Responding,
            ActivitySince = now.AddSeconds(-15),
            ActiveTurn = new ReceiverActiveTurn
            {
                ExecutionId = Guid.NewGuid(),
                ActionId = liveActionId,
                StartedAt = now.AddSeconds(-15)
            }
        };
        member.UpdateReceiver(ReceiverStatusViewModel.From(liveStatusView, true, now));

        var owner = new WorkOwner(agentId, member.Name, member.Initial, member.StartColor, member.EndColor, member.AvatarImage, true);
        group.Work.Apply(
            new ReceiverWorkListView
            {
                ProjectId = projectId,
                Items =
                [
                    new ReceiverWorkView
                    {
                        AgentId = agentId,
                        AgentName = member.Name,
                        MembershipId = membershipId,
                        BranchId = Guid.Empty,
                        SessionKey = "sess-live",
                        Revision = 1,
                        ReceivedAt = now,
                        Current = true,
                        Snapshot = new ReceiverWorkSnapshot
                        {
                            UpdatedAt = now,
                            PlanUpdatedAt = now,
                            Plan = [new ReceiverWorkPlanEntry { Id = "step-1", Text = "迁移成员行活动", Status = ReceiverWorkPlanStatuses.InProgress }],
                            Steps = [],
                            Files = []
                        }
                    }
                ]
            },
            new Dictionary<Guid, WorkOwner> { [agentId] = owner },
            new SessionTaskListView
            {
                ProjectId = projectId,
                BranchId = Guid.Empty,
                Items =
                [
                    new SessionTaskView
                    {
                        TaskId = liveTaskId,
                        MembershipId = membershipId,
                        AgentId = agentId,
                        AgentName = member.Name,
                        BranchId = Guid.Empty,
                        Title = "迁移成员实时活动到全部成员",
                        Status = SessionTaskStatuses.Active,
                        Origin = SessionTaskOrigins.Declared,
                        Summary = "正在推进成员行实时活动",
                        StartedAt = now.AddSeconds(-15),
                        UpdatedAt = now,
                        StepsTotal = 3,
                        StepsCompleted = 1,
                        PreviousSession = false
                    },
                    new SessionTaskView
                    {
                        TaskId = historicalTaskId,
                        MembershipId = membershipId,
                        AgentId = agentId,
                        AgentName = member.Name,
                        BranchId = Guid.Empty,
                        Title = "已完成的旧阶段任务",
                        Status = SessionTaskStatuses.Completed,
                        Origin = SessionTaskOrigins.Declared,
                        Summary = "旧阶段完成",
                        StartedAt = now.AddMinutes(-20),
                        EndedAt = now.AddMinutes(-12),
                        UpdatedAt = now.AddMinutes(-12),
                        StepsTotal = 2,
                        StepsCompleted = 2,
                        PreviousSession = false
                    }
                ]
            });

        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(
            ProjectId: projectId,
            BranchId: Guid.Empty,
            Turns:
            [
                new ActivityTurnAttribution(membershipId, agentId, liveActionId, Guid.NewGuid(), liveAnchorMessage.MessageId, liveAnchorMessage.MessageId)
            ],
            Messages: [],
            Activities:
            [
                new ActivityItemAttribution("hist-act-1",
                    new ActivityTurnAttribution(membershipId, agentId, historicalActionId, Guid.NewGuid(), historicalAnchorMessage.MessageId, historicalAnchorMessage.MessageId))
            ],
            BackgroundTasks: []));

        using var feed = new TimelineActivitiesViewModel(new ServiceGateway(() => null, null), projectId, () => Guid.Empty);
        feed.ApplyPage(new TimelineActivityPage(
            projectId,
            Guid.Empty,
            [
                new TimelineActivityView
                {
                    Sequence = 1,
                    ActivityId = "hist-act-1",
                    BranchId = Guid.Empty,
                    MembershipId = membershipId,
                    AgentId = agentId,
                    SessionKey = "sess-live",
                    SessionTaskId = historicalTaskId,
                    Kind = "tool",
                    Subtype = "read",
                    Summary = "读取旧阶段文件",
                    Status = ReceiverWorkItemStatuses.Completed,
                    StartedAt = now.AddMinutes(-18),
                    EndedAt = now.AddMinutes(-17),
                    ObservedAt = now.AddMinutes(-17),
                    TimeSource = "receiver_observed"
                }
            ],
            HasMore: false,
            LatestSequence: 1,
            NextSequence: null,
            Coverage: "partial"));
        group.SetTimelineActivities(feed);

        var host = new ChatFixture(group);
        var chat = new ChatView { DataContext = host };
        var window = CreateWindow(chat, 1000, 640);
        try
        {
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            Drain();

            Assert(!group.ChatItems.OfType<FriendActivityBubbleViewModel>().Any(),
                "test precondition failed: activity bubbles still exist in ChatItems");
            Assert(group.ChatStream.ActiveBubbles.Any(b => b.Plan?.CurrentTask?.TaskId == liveTaskId && b.LocateMessageTargetId == liveAnchorMessage.MessageId),
                "migrated live activity bubble with LocateMessageTargetId was not present in ChatStream.ActiveBubbles");
            Assert(group.Activity.AllRows.Any(row => row.Member?.AgentId == agentId),
                "migrated live member row was not present in Activity.AllRows");
            Assert(group.Work.Plans.Any(plan => plan.CurrentTask?.TaskId == liveTaskId),
                "live task was not present in Work.Plans");

            var activeList = history.ActiveList ?? throw new InvalidOperationException("ActiveList not ready");
            var chatScroll = Descendants<ScrollViewer>(activeList).First();
            chatScroll.ScrollToEnd();
            Drain();
            var bottomOffset = chatScroll.VerticalOffset;
            Assert(bottomOffset > 150, $"expected chat scrolled near bottom, got {bottomOffset:F1}");

            // Wait for the precise reveal to finish before resetting for the next jump.
            // The first scroll delta can still be an intermediate animation frame.
            bool Located(MessageItemViewModel message) => !chat.IsListMode
                && activeList.ItemContainerGenerator.ContainerFromItem(message) is FrameworkElement { IsVisible: true } row
                && Math.Abs(row.TranslatePoint(default, chatScroll).Y - 24) <= 1
                && AdornerLayer.GetAdornerLayer(activeList)?.GetAdorners(activeList)?.Any(a => a.GetType().Name == "LocationAdorner") == true;

            // Open shade and trigger live task locate directly via ChatListView.RequestLocateInChat(phaseRow).
            chat.SetListMode(true);
            Drain();
            var listSurface = (ChatListView)chat.FindName("ListSurface");
            var livePhaseRow = listSurface.VisibleRows.OfType<ChatListPhaseRowViewModel>().FirstOrDefault(p => p.TaskId == liveTaskId)
                ?? throw new InvalidOperationException("live ChatListPhaseRowViewModel not found in trace shade");
            listSurface.RequestLocateInChat(livePhaseRow);
            Drain();
            PumpUntil(() => Located(liveAnchorMessage), timeoutMs: 2500);
            Assert(Located(liveAnchorMessage) && chatScroll.VerticalOffset < bottomOffset - 80,
                $"live task-trace locate without activity bubbles did not jump to target message: open={chat.IsListMode}, before={bottomOffset:F1}, after={chatScroll.VerticalOffset:F1}");

            // Also verify completed historical task locate via SessionTaskId -> TimelineActivities attribution!
            chatScroll.ScrollToEnd();
            Drain();
            var bottomBeforeHistorical = chatScroll.VerticalOffset;
            chat.SetListMode(true);
            Drain();
            var historicalLocate = chat.NavigateFromListAsync(new ChatNavigationTarget(SessionTaskId: historicalTaskId));
            Phase1MainWindowFixture.PumpTask(historicalLocate);
            Drain();
            Assert(Located(historicalAnchorMessage) && chatScroll.VerticalOffset < bottomBeforeHistorical - 80,
                $"historical task-trace locate without activity bubbles did not jump to target message: open={chat.IsListMode}, before={bottomBeforeHistorical:F1}, after={chatScroll.VerticalOffset:F1}");
        }
        finally
        {
            window.Close();
            Drain();
        }
    }

    private static GroupViewModel CreateSyntheticConversation(int messageCount, out MemberViewModel member,
        out Guid projectId, out Guid branchId, out MessageItemViewModel targetMessage)
    {
        projectId = Guid.NewGuid();
        branchId = Guid.Empty;
        member = new MemberViewModel("哈基米", "developer", Colors.Teal, Colors.SeaGreen, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid()
        };
        var group = new GroupViewModel("轨迹卷帘合成会话", "", [Colors.Teal, Colors.SeaGreen], [member], new SyntheticChannel())
        {
            ProjectId = projectId
        };
        var now = DateTimeOffset.UtcNow;
        targetMessage = null!;
        for (var i = 0; i < messageCount; i++)
        {
            var isMine = i % 2 == 0;
            var msg = new MessageItemViewModel(
                isMine ? null : member,
                $"第 {i + 1} 条合成会话消息：用于验证轨迹卷帘开合、滚动位置保持与定位跳转。",
                now.AddMinutes(-messageCount + i))
            {
                MessageId = Guid.NewGuid()
            };
            group.AppendTimeline(msg, msg.CreatedAt);
            if (i == messageCount - 6) targetMessage = msg;
        }
        return group;
    }

    private static Window CreateWindow(ChatView chat, double width, double height)
    {
        var window = new Window
        {
            Content = chat,
            Width = width,
            Height = height,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = "Synthetic trace shade check"
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        Drain();
        return window;
    }

    private static void InvokeToggle(ToggleButton toggle)
    {
        var peer = new ToggleButtonAutomationPeer(toggle);
        ((IToggleProvider)peer.GetPattern(PatternInterface.Toggle)!).Toggle();
        Drain();
    }

    private static void DragThumb(Thumb thumb, double horizontal, double vertical)
    {
        thumb.RaiseEvent(new DragStartedEventArgs(0, 0));
        thumb.RaiseEvent(new DragDeltaEventArgs(horizontal, vertical));
        thumb.RaiseEvent(new DragCompletedEventArgs(horizontal, vertical, false));
        Drain();
    }

    private static void PumpUntil(Func<bool> condition, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Drain();
            Thread.Sleep(15);
        }
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) yield return typed;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new DispatcherOperationCallback(_ =>
        {
            frame.Continue = false;
            return null;
        }), null);
        Dispatcher.PushFrame(frame);
    }

    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint GA_ROOT = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);

    private static void CheckHandleHoverPressedAndRealMouse(string? screenshots)
    {
        var group = CreateSyntheticConversation(messageCount: 30, out _, out var projectId, out var branchId, out _);
        using var feed = new TimelineActivitiesViewModel(new ServiceGateway(() => null, null), projectId, () => branchId);
        group.SetTimelineActivities(feed);
        var host = new ChatFixture(group);
        var chat = new ChatView { DataContext = host };
        var window = new Window
        {
            Content = chat,
            Width = 1040,
            Height = 720,
            Left = SystemParameters.WorkArea.Left + 80,
            Top = SystemParameters.WorkArea.Top + 60,
            Topmost = true,
            ShowActivated = true,
            ShowInTaskbar = false,
            Title = "Real-mouse trace shade handle check"
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        Assert(GetCursorPos(out var originCursor), "could not read the desktop cursor position");
        window.Show();
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            SetForegroundWindow(hwnd);
            window.Activate();
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            Pump(120);

            var handleContainer = (FrameworkElement)chat.FindName("TraceShadeHandleContainer");
            var handleChrome = (TrapezoidChrome)chat.FindName("TraceShadeHandleChrome");
            var toggle = (ToggleButton)chat.FindName("TraceShadeToggle");
            var label = (TextBlock)chat.FindName("TraceShadeLabel");
            var filter = (ToggleButton)chat.FindName("ListFilterButton");
            var popup = (Popup)chat.FindName("ListFilterPopup");
            var shadePanel = (Grid)chat.FindName("TraceShadePanel");

            Assert(handleChrome.Child?.Clip is not null, "TrapezoidChrome did not apply an interior clip geometry to its child");
            var face = FindTemplateChild<Border>(toggle, "Face") ?? throw new InvalidOperationException("TraceShadeToggle template missing Face border");

            Point ScreenOf(FrameworkElement element, double rx, double ry) =>
                element.PointToScreen(new Point(element.ActualWidth * rx, element.ActualHeight * ry));
            Point ScreenAt(FrameworkElement element, double x, double y) =>
                element.PointToScreen(new Point(x, y));

            void MoveRealMouse(Point screen, string what)
            {
                var pt = new POINT { X = (int)Math.Round(screen.X), Y = (int)Math.Round(screen.Y) };
                Assert(GetAncestor(WindowFromPoint(pt), GA_ROOT) == hwnd,
                    $"{what}: target point ({pt.X},{pt.Y}) is occluded by another window");
                for (var attempt = 1; attempt <= 4; attempt++)
                {
                    Assert(SetCursorPos(pt.X, pt.Y), $"{what}: SetCursorPos failed");
                    Pump(70);
                    GetCursorPos(out var actual);
                    if (Math.Abs(actual.X - pt.X) <= 1 && Math.Abs(actual.Y - pt.Y) <= 1) return;
                }
                throw new InvalidOperationException($"{what}: cursor moved externally during check");
            }

            void MoveAway() => MoveRealMouse(ScreenAt(chat, 24, 24), "move cursor away from handle");

            // Render handleChrome on a transparent surface so exterior pixels outside the trapezoid stay alpha=0 (or backdrop)
            // and never receive any hover/pressed fill bleed past the sloped sides or bottom corners.
            Color[,] RenderHandlePixels()
            {
                Drain();
                var w = Math.Max(1, (int)Math.Ceiling(handleChrome.ActualWidth));
                var h = Math.Max(1, (int)Math.Ceiling(handleChrome.ActualHeight));
                var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(handleChrome);
                var raw = new byte[w * h * 4];
                bitmap.CopyPixels(raw, w * 4, 0);
                var result = new Color[w, h];
                for (var y = 0; y < h; y++)
                    for (var x = 0; x < w; x++)
                    {
                        var offset = (y * w + x) * 4;
                        result[x, y] = Color.FromArgb(raw[offset + 3], raw[offset + 2], raw[offset + 1], raw[offset]);
                    }
                return result;
            }

            static bool ColorsClose(Color a, Color b, int tolerance = 14) =>
                Math.Abs(a.A - b.A) <= tolerance && Math.Abs(a.R - b.R) <= tolerance
                && Math.Abs(a.G - b.G) <= tolerance && Math.Abs(a.B - b.B) <= tolerance;

            void AssertExteriorTransparent(Color[,] pixels, string state)
            {
                var w = pixels.GetLength(0);
                var h = pixels.GetLength(1);
                // Sample strictly outside the left slope, right slope, and bottom-left / bottom-right corner zones.
                (int X, int Y)[] exteriorPoints =
                [
                    (1, h - 2), (4, h - 2), (6, h - 5), (3, h / 2),
                    (w - 2, h - 2), (w - 5, h - 2), (w - 7, h - 5), (w - 4, h / 2)
                ];
                foreach (var (x, y) in exteriorPoints)
                {
                    var px = pixels[x, y];
                    Assert(px.A == 0,
                        $"{state}: highlight bled outside trapezoid border at ({x},{y}), pixel={px}");
                }
            }

            void SaveHandleShot(string fileName)
            {
                if (screenshots is null) return;
                Drain();
                var pad = 16;
                var w = (int)Math.Ceiling(handleContainer.ActualWidth) + pad * 2;
                var h = (int)Math.Ceiling(handleContainer.ActualHeight) + pad * 2;
                var topLeft = handleContainer.TranslatePoint(new Point(-pad, -pad), chat);
                var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen())
                {
                    dc.PushTransform(new TranslateTransform(-topLeft.X, -topLeft.Y));
                    dc.DrawRectangle(new VisualBrush(chat) { Stretch = Stretch.None }, null, new Rect(chat.RenderSize));
                }
                bitmap.Render(visual);
                Directory.CreateDirectory(screenshots);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = File.Create(Path.Combine(screenshots, fileName));
                encoder.Save(stream);
            }

            // Capture idle closed baseline pixel inside the trapezoid (far left interior and right interior, avoiding text/icon).
            MoveAway();
            Assert(!toggle.IsMouseOver && !filter.IsVisible, "closed baseline unexpectedly hovered or exposed filter");
            var closedIdle = RenderHandlePixels();
            var wPx = closedIdle.GetLength(0);
            var hPx = closedIdle.GetLength(1);
            var leftSample = (X: 10, Y: 6);
            var rightSample = (X: wPx - 12, Y: 6);
            var closedIdleColor = closedIdle[leftSample.X, leftSample.Y];
            AssertExteriorTransparent(closedIdle, "closed idle");

            // 1. Collapsed state: exterior corner outside left slope must NOT trigger hover.
            MoveRealMouse(ScreenAt(handleChrome, 2, handleChrome.ActualHeight - 3), "closed exterior corner");
            Assert(!toggle.IsMouseOver, "mouse outside left trapezoid slope falsely triggered TraceShadeToggle hover");

            // 2. Collapsed state: real mouse hover on handle -> inside filled cleanly, ZERO bleed past slopes/corners.
            MoveRealMouse(ScreenOf(label, 0.5, 0.5), "closed handle hover");
            PumpUntil(() => toggle.IsMouseOver, 1000);
            Assert(toggle.IsMouseOver && !filter.IsVisible, "real mouse hover did not activate closed TraceShadeToggle");
            var closedHover = RenderHandlePixels();
            AssertExteriorTransparent(closedHover, "closed hover");
            Assert(!ColorsClose(closedHover[leftSample.X, leftSample.Y], closedIdleColor, 3)
                && !ColorsClose(closedHover[rightSample.X, rightSample.Y], closedIdleColor, 3),
                $"closed hover did not fill trapezoid interior: idle={closedIdleColor}, left={closedHover[leftSample.X, leftSample.Y]}, right={closedHover[rightSample.X, rightSample.Y]}");
            SaveHandleShot("trace-handle-closed-hover.png");

            // 3. Collapsed state: real mouse press -> pressed fill stays strictly inside trapezoid, then release opens shade.
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            try
            {
                PumpUntil(() => toggle.IsPressed, 1000);
                Assert(toggle.IsPressed, "real mouse press did not set TraceShadeToggle.IsPressed");
                var closedPressed = RenderHandlePixels();
                AssertExteriorTransparent(closedPressed, "closed pressed");
                Assert(!ColorsClose(closedPressed[leftSample.X, leftSample.Y], closedIdleColor, 3),
                    "closed pressed did not fill trapezoid interior");
                SaveHandleShot("trace-handle-closed-pressed.png");
            }
            finally
            {
                mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            }
            PumpUntil(() => chat.IsListMode && filter.IsVisible, 1500);
            Assert(chat.IsListMode && toggle.IsChecked == true && filter.IsVisible,
                "real click on collapsed handle did not open trace shade");

            // Capture idle expanded baseline pixel inside left zone and inside filter zone.
            MoveAway();
            PumpUntil(() => !toggle.IsMouseOver && !filter.IsMouseOver, 1000);
            var openIdle = RenderHandlePixels();
            AssertExteriorTransparent(openIdle, "open idle");
            var filterCenterInChrome = filter.TranslatePoint(new Point(filter.ActualWidth * 0.5, filter.ActualHeight * 0.5), handleChrome);
            var filterBackgroundSample = (X: Math.Clamp((int)Math.Round(filterCenterInChrome.X) - 8, 0, wPx - 1), Y: 6);
            var openIdleLeftColor = openIdle[leftSample.X, leftSample.Y];
            var openIdleFilterColor = openIdle[filterBackgroundSample.X, filterBackgroundSample.Y];

            // 4. Expanded state: real mouse hover on left 「轨迹」 -> ONLY left open/close region highlights; filter area stays unhighlighted.
            MoveRealMouse(ScreenOf(label, 0.5, 0.5), "open handle hover toggle");
            PumpUntil(() => toggle.IsMouseOver, 1000);
            Assert(toggle.IsMouseOver && !filter.IsMouseOver, "hovering open TraceShadeToggle unexpectedly hovered ListFilterButton");
            var faceBounds = face.TransformToAncestor(handleChrome).TransformBounds(new Rect(face.RenderSize));
            var filterBounds = filter.TransformToAncestor(handleChrome).TransformBounds(new Rect(filter.RenderSize));
            Assert(faceBounds.Right <= filterBounds.Left + 0.5,
                $"open toggle highlight Face overlapped ListFilterButton: face={faceBounds}, filter={filterBounds}");
            var openHoverToggle = RenderHandlePixels();
            AssertExteriorTransparent(openHoverToggle, "open hover toggle");
            Assert(!ColorsClose(openHoverToggle[leftSample.X, leftSample.Y], openIdleLeftColor, 3),
                $"open hover toggle did not highlight left zone: idle={openIdleLeftColor}, hover={openHoverToggle[leftSample.X, leftSample.Y]}");
            Assert(ColorsClose(openHoverToggle[filterBackgroundSample.X, filterBackgroundSample.Y], openIdleFilterColor, 2),
                $"open hover toggle bled highlight into filter button: idle={openIdleFilterColor}, hover={openHoverToggle[filterBackgroundSample.X, filterBackgroundSample.Y]}");
            SaveHandleShot("trace-handle-open-hover-toggle.png");

            // 5. Expanded state: real mouse hover on right ListFilterButton -> ONLY filter highlights; left 「轨迹」 stays unhighlighted.
            MoveRealMouse(ScreenOf(filter, 0.5, 0.5), "open handle hover filter");
            PumpUntil(() => filter.IsMouseOver && !toggle.IsMouseOver, 1000);
            Assert(filter.IsMouseOver && !toggle.IsMouseOver,
                "hovering ListFilterButton did not isolate hover from TraceShadeToggle");
            var openHoverFilter = RenderHandlePixels();
            AssertExteriorTransparent(openHoverFilter, "open hover filter");
            Assert(ColorsClose(openHoverFilter[leftSample.X, leftSample.Y], openIdleLeftColor, 2),
                $"hovering filter button changed left toggle background: idle={openIdleLeftColor}, hover={openHoverFilter[leftSample.X, leftSample.Y]}");
            Assert(!ColorsClose(openHoverFilter[filterBackgroundSample.X, filterBackgroundSample.Y], openIdleFilterColor, 3),
                $"hovering filter button did not highlight filter zone: idle={openIdleFilterColor}, hover={openHoverFilter[filterBackgroundSample.X, filterBackgroundSample.Y]}");
            SaveHandleShot("trace-handle-open-hover-filter.png");

            // Real mouse click on filter button opens popup and keeps shade open.
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            Pump(60);
            mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            PumpUntil(() => popup.IsOpen && filter.IsChecked == true, 1500);
            Assert(popup.IsOpen && filter.IsChecked == true && chat.IsListMode,
                "real click on ListFilterButton did not open filter popup");

            // Escape closes popup first, leaving shade open.
            filter.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(filter), 0, Key.Escape)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent
            });
            Pump(100);
            Assert(!popup.IsOpen && chat.IsListMode, "Escape did not close filter popup while keeping shade open");

            // 6. Expanded state: real mouse press on left 「轨迹」 -> ONLY left region pressed, release closes shade.
            MoveRealMouse(ScreenOf(label, 0.5, 0.5), "open handle press toggle");
            PumpUntil(() => toggle.IsMouseOver && !filter.IsMouseOver, 1000);
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            try
            {
                PumpUntil(() => toggle.IsPressed, 1000);
                Assert(toggle.IsPressed && !filter.IsPressed, "open toggle press failed or affected filter");
                var openPressedToggle = RenderHandlePixels();
                AssertExteriorTransparent(openPressedToggle, "open pressed toggle");
                Assert(!ColorsClose(openPressedToggle[leftSample.X, leftSample.Y], openIdleLeftColor, 3),
                    "open pressed toggle did not darken left zone");
                Assert(ColorsClose(openPressedToggle[filterBackgroundSample.X, filterBackgroundSample.Y], openIdleFilterColor, 2),
                    "open pressed toggle bled into filter zone");
                SaveHandleShot("trace-handle-open-pressed-toggle.png");
            }
            finally
            {
                mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            }
            PumpUntil(() => !chat.IsListMode && !filter.IsVisible, 1500);
            Assert(!chat.IsListMode && !filter.IsVisible, "real click on open left toggle did not close shade");

            // 7. Real mouse downward pull drag opens shade; upward pull drag closes shade.
            var startClosed = ScreenOf(label, 0.5, 0.5);
            MoveRealMouse(startClosed, "drag open start");
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            try
            {
                Pump(50);
                for (var step = 1; step <= 6; step++)
                {
                    SetCursorPos((int)Math.Round(startClosed.X), (int)Math.Round(startClosed.Y + step * 35));
                    Pump(35);
                }
            }
            finally
            {
                mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            }
            PumpUntil(() => chat.IsListMode && shadePanel.ActualHeight >= ChatView.TraceShadeMinHeight - 1, 1500);
            Assert(chat.IsListMode && filter.IsVisible, "real mouse downward drag did not open trace shade");

            var startOpen = ScreenOf(label, 0.5, 0.5);
            MoveRealMouse(startOpen, "drag close start");
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            try
            {
                Pump(50);
                for (var step = 1; step <= 6; step++)
                {
                    SetCursorPos((int)Math.Round(startOpen.X), (int)Math.Round(startOpen.Y - step * 35));
                    Pump(35);
                }
            }
            finally
            {
                mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            }
            PumpUntil(() => !chat.IsListMode && !filter.IsVisible, 1500);
            Assert(!chat.IsListMode && !filter.IsVisible, "real mouse upward drag did not close trace shade");

            // 8. Keyboard toggle (Space open -> Escape close).
            MoveAway();
            toggle.Focus();
            Drain();
            Assert(toggle.IsKeyboardFocused, "TraceShadeToggle did not accept keyboard focus");
            toggle.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(toggle), 0, Key.Space)
            {
                RoutedEvent = UIElement.KeyDownEvent
            });
            toggle.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(toggle), 0, Key.Space)
            {
                RoutedEvent = UIElement.KeyUpEvent
            });
            PumpUntil(() => chat.IsListMode && filter.IsVisible, 1500);
            Assert(chat.IsListMode && filter.IsVisible, "Space key on focused TraceShadeToggle did not open shade");
            handleContainer.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(handleContainer), 0, Key.Escape)
            {
                RoutedEvent = Keyboard.KeyDownEvent
            });
            PumpUntil(() => !chat.IsListMode && !filter.IsVisible, 1500);
            Assert(!chat.IsListMode && !filter.IsVisible, "Escape did not close keyboard-opened trace shade");
            Console.WriteLine("PASS: real-mouse trace hover/press clipping, independent filter hover and click, drag and keyboard");
        }
        finally
        {
            window.Topmost = false;
            window.Close();
            SetCursorPos(originCursor.X, originCursor.Y);
            Drain();
        }
    }

    private static T? FindTemplateChild<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && match.Name == name) return match;
            if (FindTemplateChild<T>(child, name) is { } nested) return nested;
        }
        return null;
    }

    private static void Pump(int ms)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < deadline)
        {
            Drain();
            Thread.Sleep(10);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class SyntheticChannel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) =>
            Task.FromResult(new SendOutcome(SendState.Received));
    }
}
