using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Members;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

/// <summary>
/// 2026-11-16 dual rail: the persistent 72 DIP avatar strip carries one identity per group / friend (44 DIP avatars),
/// direct conversations never get a second avatar, the context menu is <c>RailEntryMenu</c> and still acts on the
/// clicked entry without switching the open chat. The second-level branch rows live in GroupRailDetails.
/// </summary>
internal static class RailAvatarChecks
{
    private static readonly Color[] Palette = [Colors.CadetBlue, Colors.SteelBlue];

    public static void Run(string? output)
    {
        var working = Member("固定好友甲", Presence.Working, "正在改登录页");
        var idle = Member("固定好友乙", Presence.Idle, "");
        var group = new GroupViewModel("固定冒险群", "群聊", Palette, [idle, working], new Channel()) { ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid() };
        var direct = new GroupViewModel(working.Name, "私聊", Palette, [], new Channel())
        {
            ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid(), IsDirect = true, DirectAgentId = working.AgentId
        };
        direct.DirectPeer = working;

        var shell = Shell(working, idle);
        shell.Groups.Add(group);
        shell.Groups.Add(direct);
        shell.SelectedGroup = group;

        CheckLayout(shell, group, working, output);
        CheckViewportBatches(output);
        RunHover(output, realMouse: false);
        CheckLazyMembers(output);
        CheckContextMenus(output);
        CheckRightClickKeepsSelection();
        CheckCloneBlockedFromGroupAndDirectCommands();
        CheckCreateRailBranchResult(output);
        CheckMainWindowRailDivider(output);
    }

    public static void RunHover(string? output, bool realMouse)
    {
        CheckHoverCardSortingAndEmptyStates(output, realMouse);
        CheckHoverCardSharedAvatarAndNameTrigger();
        CheckHoverCardNonCurrentDormantDirectAndClickSwitch(output);
        CheckHoverCardDelayedNavigationRaces();
        CheckHoverCardFailuresOldServerAndWindowDismissal(output);
        Console.WriteLine("PASS: stable rail hover during refresh, sorting, branch navigation and dismissal");
    }

    public static void RunMainWindowDividerOnly(string? output) => CheckMainWindowRailDivider(output);

    private static void CheckMainWindowRailDivider(string? output)
    {
        using var fixture = Phase1MainWindowFixture.Open(width: 900, height: 660,
            theme: HarnessHub.Client.Appearance.ThemeChoice.Light, railExpanded: false);
        var rail = (GroupRail)fixture.Window.FindName("Rail")!;
        var search = (Button)rail.FindName("RailSearchButton");
        var list = (ListBox)rail.FindName("RailList");
        var divider = (System.Windows.Shapes.Rectangle)rail.FindName("RailSearchDivider");
        var bottom = (System.Windows.Shapes.Rectangle)rail.FindName("RailBottomDivider");
        // MainWindow rounds layout to physical pixels, so 1 DIP can render as 0.8 DIP at 125%.
        var dpi = VisualTreeHelper.GetDpi(divider);
        Assert(divider.IsVisible && divider.Width == 28 && divider.Height == 1
            && Math.Abs(divider.ActualWidth * dpi.DpiScaleX - Math.Round(28 * dpi.DpiScaleX)) < .01
            && Math.Abs(divider.ActualHeight * dpi.DpiScaleY - Math.Round(dpi.DpiScaleY)) < .01
            && Equals(divider.Fill, bottom.Fill) && Equals(divider.Fill, rail.FindResource("Brush.Border")),
            $"real MainWindow rail divider should be 28x1 DIP, got {divider.RenderSize} at {dpi.DpiScaleY:P0}");
        var dividerBounds = Bounds(divider, rail);
        Assert(dividerBounds.Top >= Bounds(search, rail).Bottom - .5 && dividerBounds.Bottom <= Bounds(list, rail).Top + .5,
            $"real MainWindow rail divider is outside the search-to-list gap: {dividerBounds}");
        fixture.CaptureWindow(output, "rail-divider-main-light.png");
        fixture.SetTheme(HarnessHub.Client.Appearance.ThemeChoice.Dark);
        Drain();
        Assert(divider.IsVisible && Equals(divider.Fill, bottom.Fill), "MainWindow rail divider vanished in dark theme");
        fixture.CaptureWindow(output, "rail-divider-main-dark.png");
        fixture.SetTheme(HarnessHub.Client.Appearance.ThemeChoice.Light);
        fixture.SetViewport(760, 560, railExpanded: false);
        Drain();
        Assert(divider.IsVisible && Bounds(divider, rail).Bottom <= Bounds(list, rail).Top + .5,
            "narrow MainWindow rail clipped the divider above the session list");
        fixture.CaptureWindow(output, "rail-divider-main-narrow.png");
    }

    private static void CheckCreateRailBranchResult(string? output)
    {
        using var hub = new ConversationBranchChecks.BranchHub();
        var group = new GroupViewModel("合成创建群", "群聊", Palette, [], new Channel())
        {
            ProjectId = hub.ProjectId
        };
        var shell = Shell();
        shell.Groups.Add(group);
        shell.SelectedGroup = group;
        var branches = new ConversationBranchesViewModel(hub.Gateway, hub.ProjectId, group);
        branches.ApplyProject(hub.B1, hub.Revision);
        var list = branches.RefreshAsync();
        WaitFor(() => list.IsCompleted);
        Assert(branches.IsSupported && branches.IsListLoaded, "the synthetic branch list did not load");
        group.SetBranches(branches);

        var success = shell.CreateRailBranchAsync(group);
        WaitFor(() => success.IsCompleted);
        Assert(success.Result && group.IsNewConversation && hub.CreateCalls.Count == 0,
            "the rail should only open a local draft");
        group.CancelReplyCommand.Execute(null);
        Assert(!group.IsNewConversation && hub.Sends.Count == 0, "cancelling created a conversation");

        var details = new GroupRailDetails { DataContext = shell };
        var window = Show(details, 340, 600, "Synthetic branch menu");
        try
        {
            window.Activate();
            Drain();
            var row = Descendants<Button>(details).Single(b => b.Name == "BranchMain"
                && b.DataContext is ConversationBranchItemViewModel item && item.BranchId == hub.B1);
            var target = (Grid)row.Parent;
            Assert(row.Focus() && Descendants<Button>(target).All(b => b.FocusVisualStyle is null),
                "branch actions must accept keyboard focus without outlines");
            Drain();
            var fill = (Border)row.Template.FindName("Fill", row);
            Assert(fill.Opacity == 1 && fill.BorderThickness == new Thickness(0), "expected a borderless keyboard highlight");
            Save(details, output, "rail-branch-focus.png");
            var menu = target.ContextMenu!;
            menu.PlacementTarget = target;
            menu.IsOpen = true;
            Drain();
            var fork = VisibleItem(menu, "分叉");
            Assert(menu.Items.OfType<MenuItem>().All(item => item.FocusVisualStyle is null) && fork.Focus(),
                "branch menu should keep keyboard navigation without focus rings");
            Drain();
            if (output is not null)
            {
                Thread.Sleep(220);
                Drain();
                Save(menu, output, "rail-branch-fork.png");
            }
            Invoke(fork);
            WaitFor(() => group.BranchReferences.Any(reference => reference.BranchId == hub.B1));
            Assert(branches.ViewedBranchId == hub.Created && hub.CreateCalls.Count == 1,
                "fork should open a new conversation referencing the chosen branch");
        }
        finally { window.Close(); }

        var before = group.Branches!.Branches.Count;
        hub.Revision++;
        var failure = branches.CreateAndViewAsync();
        WaitFor(() => failure.IsCompleted);
        Assert(failure.Result is null && group.Branches!.Branches.Count == before,
            "a failed branch create reported success");
        shell.Shutdown();
    }

    private static void CheckCloneBlockedFromGroupAndDirectCommands()
    {
        var ordinary = Member("普通好友", Presence.Idle, "");
        var clone = Member("临时克隆好友", Presence.Idle, "");
        clone.UpdateCloneState(Guid.NewGuid(), ordinary.AgentId, FriendCloneStartStates.Ready, null);
        var shell = Shell(ordinary);
        try
        {
            Assert(shell.PopOutCommand.CanExecute(ordinary), "ordinary friend pop-out command should be enabled");
            Assert(shell.OpenCreateGroupForFriendCommand.CanExecute(ordinary), "ordinary friend create-group command should be enabled");
            Assert(shell.OpenDirectChatCommand.CanExecute(ordinary), "ordinary friend direct-chat command should be enabled");

            Assert(!shell.PopOutCommand.CanExecute(clone), "clone avatar double-click / pop-out must be disabled");
            Assert(!shell.OpenCreateGroupForFriendCommand.CanExecute(clone), "clone create-group command must be disabled");
            Assert(!shell.OpenDirectChatCommand.CanExecute(clone), "clone direct-chat command must be disabled");

            shell.PopOutCommand.Execute(clone);
            shell.OpenCreateGroupForFriendCommand.Execute(clone);
            shell.OpenDirectChatCommand.Execute(clone);
            Drain();
            Assert(!shell.IsCreateGroupOpen && shell.CreateGroup.Choices.All(item => item.Friend.AgentId != clone.AgentId),
                "temporary branch clone leaked into create-group dialog");
        }
        finally
        {
            shell.Shutdown();
        }
    }

    private static void CheckViewportBatches(string? output)
    {
        var friend = Member("合成容量好友", Presence.Idle, "");
        var group = new GroupViewModel("合成容量群", "", Palette, [friend], new Channel()) { ProjectId = Guid.NewGuid() };
        var shell = Shell(friend);
        shell.Groups.Add(group);
        shell.SelectedGroup = group;
        var project = group.ProjectId!.Value;
        group.ApplyRailBranches(new ConversationBranchesView
        {
            ProjectId = project, ActiveBranchId = Guid.NewGuid(), BranchRevision = 1,
            Branches = Enumerable.Range(1, 16).Select(index => Branch(project, index, $"合成会话 {index}", false, index, null)).ToArray()
        }, DateTimeOffset.UtcNow);
        var details = new GroupRailDetails { DataContext = shell };
        var window = Show(details, 340, 420, "HarnessHub synthetic branch viewport batches");
        try
        {
            Drain();
            var initial = group.RailBranchesShown.Count;
            Assert(initial > 0 && initial < 16 && group.ShowsRailMore, "a short list viewport did not expose more branches on demand");
            Assert(!Descendants<TextBlock>(details).Any(text => text.IsVisible && text.Text == "收起"),
                "the retired collapse controls remain in the branch list");
            var sourceOrder = group.RailBranches.Select(item => item.Ordinal).ToArray();
            var hiddenUrgent = group.RailBranches.Last(item => !group.RailBranchesShown.Contains(item));
            hiddenUrgent.ApplySession(new BranchSessionSummary(1, true, null, 0, false, DateTimeOffset.UtcNow, Waiting: 1));
            Drain();
            var visibleUrgent = Descendants<Button>(details).Any(button =>
                button.Name == "BranchMain" && ReferenceEquals(button.DataContext, hiddenUrgent) && button.IsVisible);
            var firstVisible = Descendants<Button>(details).First(button => button.Name == "BranchMain");
            Assert(group.RailBranchesShown.Contains(hiddenUrgent) && visibleUrgent
                && ReferenceEquals(firstVisible.DataContext, hiddenUrgent),
                "an old hidden waiting branch never entered the priority list first");
            var hiddenProcessing = group.RailBranches.Last(item => !group.RailBranchesShown.Contains(item) && !ReferenceEquals(item, hiddenUrgent));
            hiddenProcessing.ApplySession(new BranchSessionSummary(1, true, null, 0, false, DateTimeOffset.UtcNow, ProcessingUnconfirmed: 1));
            var hiddenRetrying = group.RailBranches.Last(item => !group.RailBranchesShown.Contains(item) && !ReferenceEquals(item, hiddenUrgent) && !ReferenceEquals(item, hiddenProcessing));
            hiddenRetrying.ApplySession(new BranchSessionSummary(1, true, null, 0, false, DateTimeOffset.UtcNow, Retrying: 1));
            Drain();
            Assert(group.RailBranchesShown.Contains(hiddenRetrying) && group.RailBranchesShown.Contains(hiddenProcessing)
                && group.RailBranchesShown.IndexOf(hiddenUrgent) < group.RailBranchesShown.IndexOf(hiddenRetrying)
                && group.RailBranchesShown.IndexOf(hiddenRetrying) < group.RailBranchesShown.IndexOf(hiddenProcessing),
                "retrying/unconfirmed branches stayed hidden behind idle rows or broke priority order");
            Assert(sourceOrder.SequenceEqual(group.RailBranches.Select(item => item.Ordinal)),
                "priority projection mutated the source branch order");
            var more = Descendants<Button>(details).Single(button => button.Content is TextBlock { Text: "显示更多" });
            ((IInvokeProvider)new ButtonAutomationPeer(more).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(group.RailBranchesShown.Count == Math.Min(16, initial + GroupViewModel.RailBranchBatch),
                "show more expanded everything instead of one branch batch");
            var scroll = (ScrollViewer)details.FindName("DetailScroll");
            Assert(scroll.ScrollableHeight > 0, "expanded branch rows cannot scroll");
            Save(window, output, "rail-viewport-batches.png");
            window.Height = 1600;
            Drain();
            Assert(group.RailBranchesShown.Count == 16 && !group.ShowsRailMore && !more.IsVisible,
                $"a tall viewport still hid branches (shown {group.RailBranchesShown.Count}, viewport {scroll.ViewportHeight}, window {window.ActualHeight})");
        }
        finally { window.Close(); shell.Shutdown(); }
    }

    private static void CheckLayout(MainWindowViewModel shell, GroupViewModel group, MemberViewModel friend, string? output)
    {
        var project = group.ProjectId!.Value;
        group.ApplyRailBranches(new ConversationBranchesView
        {
            ProjectId = project, ActiveBranchId = Guid.NewGuid(), BranchRevision = 1,
            Branches =
            [
                Branch(project, 1, "固定会话 · 需求梳理", true, 180, null),
                Branch(project, 2, "固定会话 · 界面重绘", false, 2, 12_345, running: 1),
                Branch(project, 3, "固定会话 · 一段很长很长的标题用来检查省略号", false, 45, 980)
            ]
        }, DateTimeOffset.UtcNow);

        var rail = new GroupRail { DataContext = shell };
        var details = new GroupRailDetails { DataContext = shell };
        var host = new Grid { Width = 372, Height = 640 };
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
        Grid.SetColumn(details, 1);
        host.Children.Add(rail);
        host.Children.Add(details);
        var window = Show(host, 372, 640, "HarnessHub synthetic rail avatars");
        try
        {
            Drain();
            Assert(Math.Abs(rail.ActualWidth - 72) < 0.5, $"the avatar rail is not 72 DIP ({rail.ActualWidth})");
            Assert(!Descendants<GlassCard>(rail).Any(), "the avatar rail still contains a floating card");
            var items = Descendants<ListBoxItem>(rail).Where(item => item.IsVisible).ToArray();
            Assert(items.Length == 2, $"the rail showed {items.Length} identities instead of 2 (group + existing direct conversation; friend without direct chat omitted)");
            Assert(!items.Any(item => item.DataContext is RailEntryViewModel { Group: { IsDirect: true } }),
                "a direct conversation got its own avatar instead of attaching to the friend");
            foreach (var item in items)
            {
                var entry = (RailEntryViewModel)item.DataContext;
                Assert(item.FocusVisualStyle is null, "rail row still draws a focus ring around the avatar");
                FrameworkElement avatar = entry.IsGroup
                    ? Descendants<GroupAvatar>(item).First(element => element.IsVisible)
                    : Descendants<Avatar>(item).First(element => element.IsVisible);
                Assert(Math.Abs(avatar.ActualWidth - 44) < 0.5 && Math.Abs(avatar.ActualHeight - 44) < 0.5,
                    $"rail avatar is {avatar.ActualWidth}x{avatar.ActualHeight}, expected 44");
                var bounds = avatar.TransformToAncestor(item).TransformBounds(new Rect(avatar.RenderSize));
                Assert(bounds.Top >= 0 && bounds.Bottom <= item.ActualHeight, $"rail avatar spills outside its row: {bounds} in {item.ActualHeight}");
            }

            var groupItem = items.Single(item => ((RailEntryViewModel)item.DataContext).Group == group);
            Assert(groupItem.IsSelected && ReferenceEquals(shell.SelectedRailEntry?.Group, group), "the selected group did not stay aligned in the rail");
            var rows = Descendants<Button>(details).Where(button => button.Name == "BranchMain").ToArray();
            Assert(rows.Length == 3 && rows.All(row => row.ActualWidth > 150 && row.Focusable),
                $"GroupRailDetails showed {rows.Length} branch rows or lost focusable rows");
            var busyBranch = group.RailBranchesShown.Single(item => item.Title.Contains("界面重绘", StringComparison.Ordinal));
            busyBranch.ApplySession(new BranchSessionSummary(1, true, null, 0, false, DateTimeOffset.UtcNow, Working: 1));
            Drain();
            // UI v9: subtitle row shows only LatestTraceSummary; running/attention status stays in StatusIndicator icon + SessionText/AccessibleName.
            Assert(!Descendants<TextBlock>(details).Any(text => text.Name == "BranchStatus"),
                "BranchStatus prefix text should not be rendered on subtitle row");
            var busyIndicator = Descendants<Grid>(details).Single(grid => grid.Name == "StatusIndicator" && ReferenceEquals(grid.DataContext, busyBranch));
            var busyCore = Descendants<System.Windows.Shapes.Ellipse>(busyIndicator).Single(el => el.Name == "StatusCore");
            var busyRing = Descendants<System.Windows.Shapes.Ellipse>(busyIndicator).Single(el => el.Name == "StatusRing");
            var busyTime = Descendants<TextBlock>(details).Single(text => text.Name == "BranchTime" && ReferenceEquals(text.DataContext, busyBranch));
            Assert(busyIndicator.IsVisible && busyTime.IsVisible
                && busyBranch.SessionText.Contains("工作中", StringComparison.Ordinal)
                && busyBranch.RailStatusTone == "working"
                && Equals(busyCore.Fill, details.FindResource("Brush.Presence.Working")),
                "a running branch did not surface its live confirmed working status on StatusIndicator while keeping time on row 1");

            // Legacy / pre-E5 unconfirmed processing must stay visible on StatusIndicator and must NOT claim "working" tone or Working brush.
            var previousLanguage = AppLocalization.Current.Choice;
            try
            {
                AppLocalization.Current.Apply(LanguageChoice.ZhCn);
                var legacyMembership = Guid.NewGuid();
                var legacyBranch = busyBranch.BranchId;
                var legacySummary = BranchSessionSummary.From(new BranchSessionListView
                {
                    ProjectId = project,
                    Items =
                    [
                        new BranchSessionView
                        {
                            MembershipId = legacyMembership, AgentId = Guid.NewGuid(), AgentName = "旧版好友", ConnectorId = Guid.NewGuid(),
                            BranchId = legacyBranch, IsBase = false, Foreground = true, State = "open", Session = ReceiverSessionStates.Ready,
                            Activity = ReceiverActivities.Responding, ActiveTurn = null, ReportedAt = DateTimeOffset.UtcNow,
                            Workspace = new ReceiverWorkspaceView { Generation = 1, RequestId = Guid.NewGuid(), HistoryAfterEventSeq = 0, State = "ready" }
                        }
                    ],
                    UnsupportedMembershipIds = []
                }, legacyBranch, new HashSet<Guid> { legacyMembership }, false, DateTimeOffset.UtcNow);
                busyBranch.ApplySession(legacySummary);
                Drain();
                Assert(busyBranch.HasRailAttention && busyBranch.RailStatusTone == "processing"
                    && busyIndicator.IsVisible && busyTime.IsVisible
                    && busyBranch.SessionText == "处理中 · 原生进展未确认 · 1 位好友"
                    && Equals(busyRing.Stroke, details.FindResource("Brush.TextMuted"))
                    && !Equals(busyCore.Fill, details.FindResource("Brush.Presence.Working")),
                    $"unconfirmed processing branch was hidden or falsely styled as working: attention={busyBranch.HasRailAttention}, tone={busyBranch.RailStatusTone}, text='{busyBranch.SessionText}'");

                // Priority consistency across waiting > retrying > working > processing > blocked > model.
                busyBranch.ApplySession(new BranchSessionSummary(2, true, null, 0, false, DateTimeOffset.UtcNow, ProcessingUnconfirmed: 1, Blocked: 1));
                Drain();
                Assert(busyBranch.HasRailAttention && busyBranch.RailStatusTone == "processing"
                    && busyBranch.SessionText.StartsWith("处理中 · 原生进展未确认", StringComparison.Ordinal)
                    && Equals(busyRing.Stroke, details.FindResource("Brush.TextMuted")),
                    $"mixed unconfirmed/blocked branch lost tone parity: tone={busyBranch.RailStatusTone}, text='{busyBranch.SessionText}'");

                busyBranch.ApplySession(new BranchSessionSummary(2, true, null, 0, false, DateTimeOffset.UtcNow, Working: 1, Blocked: 1, ModelUnavailable: 1));
                Drain();
                Assert(busyBranch.HasRailAttention && busyBranch.RailStatusTone == "working"
                    && busyBranch.SessionText.StartsWith("工作中", StringComparison.Ordinal)
                    && Equals(busyCore.Fill, details.FindResource("Brush.Presence.Working")),
                    $"mixed working/blocked/model branch lost tone parity: tone={busyBranch.RailStatusTone}, text='{busyBranch.SessionText}'");

                busyBranch.ApplySession(new BranchSessionSummary(2, true, null, 0, false, DateTimeOffset.UtcNow, Blocked: 1, ModelUnavailable: 1));
                Drain();
                Assert(busyBranch.HasRailAttention && busyBranch.RailStatusTone == "blocked"
                    && busyBranch.SessionText.StartsWith("接入受阻", StringComparison.Ordinal)
                    && Equals(busyCore.Fill, details.FindResource("Brush.Danger")),
                    $"blocked+model branch did not keep blocked priority: tone={busyBranch.RailStatusTone}, text='{busyBranch.SessionText}'");

                busyBranch.ApplySession(new BranchSessionSummary(1, true, null, 0, false, DateTimeOffset.UtcNow, ModelUnavailable: 1));
                Drain();
                Assert(busyBranch.HasRailAttention && busyBranch.RailStatusTone == "model"
                    && busyBranch.SessionText.Contains("模型不可用", StringComparison.Ordinal)
                    && Equals(busyCore.Fill, details.FindResource("Brush.Warning")),
                    $"model-unavailable branch lost attention/tone: tone={busyBranch.RailStatusTone}, text='{busyBranch.SessionText}'");

                busyBranch.ApplySession(new BranchSessionSummary(2, true, null, 0, false, DateTimeOffset.UtcNow, Working: 1, Retrying: 1));
                Drain();
                Assert(busyBranch.HasRailAttention && busyBranch.RailStatusTone == "retrying"
                    && busyIndicator.IsVisible && busyTime.IsVisible
                    && busyBranch.SessionText.StartsWith("连不上服务，重试中", StringComparison.Ordinal)
                    && Equals(busyCore.Fill, details.FindResource("Brush.Warning")),
                    $"retrying branch was hidden or wrong tone: tone={busyBranch.RailStatusTone}, text='{busyBranch.SessionText}'");

                AppLocalization.Current.Apply(LanguageChoice.EnUs);
                Drain();
                Assert(busyBranch.RailStatusTone == "retrying" && busyBranch.SessionText.StartsWith("Server unreachable, retrying", StringComparison.Ordinal),
                    $"en-US retrying branch text mismatch: '{busyBranch.SessionText}'");
                busyBranch.ApplySession(new BranchSessionSummary(1, true, null, 0, false, DateTimeOffset.UtcNow, ProcessingUnconfirmed: 1));
                Drain();
                Assert(busyBranch.RailStatusTone == "processing" && busyBranch.SessionText == "Processing · Progress unconfirmed · 1 friends",
                    $"en-US unconfirmed processing branch text mismatch: '{busyBranch.SessionText}'");
                busyBranch.ApplySession(new BranchSessionSummary(1, true, null, 0, false, DateTimeOffset.UtcNow, Waiting: 1, Retrying: 1, Blocked: 1, ModelUnavailable: 1));
                Drain();
                Assert(busyBranch.RailStatusTone == "waiting" && busyBranch.SessionText.StartsWith("Awaiting decision", StringComparison.Ordinal)
                    && Equals(busyCore.Fill, details.FindResource("Brush.Warning")),
                    $"en-US waiting priority mismatch: tone={busyBranch.RailStatusTone}, text='{busyBranch.SessionText}'");

                // Narrow rail width keeps StatusIndicator visible alongside long BranchTitle and BranchTime.
                details.Width = 220;
                Drain();
                Assert(busyIndicator.IsVisible && Bounds(busyIndicator, details).Right <= details.ActualWidth + .5,
                    "narrow branch row clipped or hid StatusIndicator");
                details.Width = double.NaN;
            }
            finally { AppLocalization.Current.Apply(previousLanguage); Drain(); }
            busyBranch.ApplySession(new BranchSessionSummary(2, true, null, 0, false, DateTimeOffset.UtcNow, Working: 1, Blocked: 1));
            Drain();
            Assert(busyBranch.RailStatusTone == "working" && busyBranch.SessionText.StartsWith("工作中", StringComparison.Ordinal)
                && busyIndicator.IsVisible && Equals(busyCore.Fill, details.FindResource("Brush.Presence.Working")),
                $"a mixed working/blocked branch lost working priority: tone={busyBranch.RailStatusTone}, text='{busyBranch.SessionText}'");
            busyBranch.ApplySession(new BranchSessionSummary(1, true, null, 0, false, DateTimeOffset.UtcNow, Blocked: 1));
            Drain();
            Assert(busyBranch.RailStatusTone == "blocked" && busyBranch.SessionText.Contains("接入受阻", StringComparison.Ordinal)
                && busyIndicator.IsVisible && Equals(busyCore.Fill, details.FindResource("Brush.Danger")),
                $"a blocked-only branch did not show blocked indicator: tone={busyBranch.RailStatusTone}, text='{busyBranch.SessionText}'");
            busyBranch.ApplySession(new BranchSessionSummary(1, true, null, 0, false, DateTimeOffset.UtcNow, Working: 1));
            Drain();
            var waitingBranch = group.RailBranchesShown.Single(item => item.Title.Contains("需求梳理", StringComparison.Ordinal));
            waitingBranch.ApplySession(new BranchSessionSummary(1, true, null, 0, false, DateTimeOffset.UtcNow, Waiting: 1));
            Drain();
            var waitingIndicator = Descendants<Grid>(details).Single(grid => grid.Name == "StatusIndicator" && ReferenceEquals(grid.DataContext, waitingBranch));
            var waitingCore = Descendants<System.Windows.Shapes.Ellipse>(waitingIndicator).Single(el => el.Name == "StatusCore");
            Assert(waitingIndicator.IsVisible && Equals(waitingCore.Fill, details.FindResource("Brush.Warning"))
                && waitingBranch.SessionText.Contains("等你决定", StringComparison.Ordinal),
                $"a waiting branch did not surface its pending indicator: '{waitingBranch.SessionText}'");
            var firstBranch = Descendants<Button>(details).First(button => button.Name == "BranchMain");
            Assert(ReferenceEquals(firstBranch.DataContext, waitingBranch), "a waiting branch was not prioritized in the visible rail list");
            var title = Descendants<TextBlock>(details).Single(text => text.Name == "BranchTitle" && text.Text.Contains("很长", StringComparison.Ordinal));
            Assert(title.TextTrimming == TextTrimming.CharacterEllipsis && Bounds(title, details).Right <= details.ActualWidth,
                "a long branch title overflowed the details column");
            var expand = (ToggleButton)rail.FindName("ExpandAction");
            var search = (Button)rail.FindName("RailSearchButton");
            var list = (ListBox)rail.FindName("RailList");
            var topDivider = (System.Windows.Shapes.Rectangle)rail.FindName("RailSearchDivider");
            var bottomDivider = (System.Windows.Shapes.Rectangle)rail.FindName("RailBottomDivider");
            Assert(expand.IsChecked == shell.IsRailExpanded, "ExpandAction is not bound to IsRailExpanded");
            Assert(Bounds(expand, rail).Bottom <= Bounds(list, rail).Top + 1 && Bounds(search, rail).Bottom <= Bounds(list, rail).Top + 1,
                "search / expand are not above the avatar list");
            Assert(topDivider.IsVisible && Math.Abs(topDivider.ActualWidth - 28) < .5 && Math.Abs(topDivider.ActualHeight - 1) < .5,
                $"rail search divider is missing or sized {topDivider.ActualWidth}x{topDivider.ActualHeight}, expected 28x1");
            Assert(Equals(topDivider.Fill, bottomDivider.Fill) && Equals(topDivider.Fill, rail.FindResource("Brush.Border")),
                "rail search divider does not reuse the bottom divider Brush.Border style");
            var searchBounds = Bounds(search, rail);
            var dividerBounds = Bounds(topDivider, rail);
            var firstItemBounds = Bounds(items[0], rail);
            Assert(dividerBounds.Top >= searchBounds.Bottom - .5 && dividerBounds.Bottom <= firstItemBounds.Top + .5,
                $"rail search divider is not between the magnifier and the first avatar: search={searchBounds}, divider={dividerBounds}, first={firstItemBounds}");
            var groupName = Descendants<TextBlock>(groupItem).Single(text => text.Text == group.Name);
            Assert(groupName.FontSize >= 12 && groupName.FontSize <= 13, $"avatar name font is {groupName.FontSize}, expected 12–13");
            Assert(groupItem.ActualHeight >= 80, $"avatar row is {groupItem.ActualHeight} high, expected a readable two-line row");
            var newBranch = Descendants<Button>(details).Single(button => button.IsVisible && AutomationProperties.GetName(button) == "新建会话");
            var editGroup = Descendants<Button>(details).Single(button => AutomationProperties.GetName(button) == "群管理");
            Assert(newBranch.IsVisible, "the details title lost 新建会话");
            Assert(Bounds(newBranch, details).Left >= Bounds(editGroup, details).Right - 1,
                "新建会话 is not to the right of 群管理");
            Assert(Descendants<TextBlock>(details).All(text => text.Text != "查看资料"), "the obsolete 查看资料 row is still present");
            Save(host, output, "rail-avatars.png");
            foreach (var palette in new[] { "Dark", "HighContrast" })
            {
                var dictionary = new ResourceDictionary { Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml") };
                Application.Current.Resources.MergedDictionaries.Add(dictionary);
                Drain();
                Save(host, output, $"rail-avatars-{palette.ToLowerInvariant()}.png");
                if (palette == "Dark") Save(rail, output, "rail-search-divider-dark.png");
                Application.Current.Resources.MergedDictionaries.Remove(dictionary);
                Drain();
            }
            Save(rail, output, "rail-search-divider-light.png");
            host.Height = 420;
            Drain();
            Assert(topDivider.IsVisible && Bounds(topDivider, rail).Bottom <= Bounds(items[0], rail).Top + .5
                && Bounds(items[0], rail).Bottom <= rail.ActualHeight + .5,
                "narrow rail clipped the search divider or the first avatar");
            Save(rail, output, "rail-search-divider-narrow.png");
            host.Height = 640;
            Drain();
        }
        finally { window.Close(); Drain(); }
    }

    private static void CheckHoverCardSortingAndEmptyStates(string? output, bool realMouse)
    {
        var hub = new MultiProjectRailHub();
        var groupProject = hub.AddGroup("固定多分支群",
        [
            new(Guid.NewGuid(), 1, "旧分支一", true, 90),
            new(Guid.NewGuid(), 2, "同秒更早二", false, 20),
            new(Guid.NewGuid(), 3, "最新活跃三", false, 2),
            new(Guid.NewGuid(), 4, "次新活跃四", false, 8),
            new(Guid.NewGuid(), 5, "同秒更新五", false, 20),
            new(Guid.NewGuid(), 6, "第三活跃六", false, 14),
            new(Guid.NewGuid(), 7, "最老分支七", false, 240)
        ]);
        var emptyGroupProject = hub.AddGroup("零分支群", []);
        var friend = Member("固定私聊好友", Presence.Working, "正在执行高耗时任务");

        var shell = hub.CreateShell(friend);
        var multiGroup = new GroupViewModel("固定多分支群", "群聊", Palette, [friend], new Channel()) { ProjectId = groupProject, TeamId = Guid.NewGuid() };
        var emptyGroup = new GroupViewModel("零分支群", "群聊", Palette, [], new Channel()) { ProjectId = emptyGroupProject, TeamId = Guid.NewGuid() };
        shell.Groups.Add(multiGroup);
        shell.Groups.Add(emptyGroup);
        shell.SelectedGroup = multiGroup;
        // Wait for live SelectedGroup branch list to load.
        WaitFor(() => multiGroup.Branches is { IsListLoaded: true });

        var rail = new GroupRail { DataContext = shell };
        var window = Show(rail, 360, 520, "HarnessHub synthetic rail branch hover sorting");
        try
        {
            Drain();
            Assert(rail.Resources["ConversationRailTip"] is null && rail.Resources["FriendRailTip"] is null,
                "obsolete member-runtime ToolTip resources are still declared in GroupRail");

            var multiEntry = shell.RailEntries.Single(entry => ReferenceEquals(entry.Group, multiGroup));
            using var mouse = realMouse ? new CheckMouse() : null;
            if (mouse is null) HoverOpen(rail, multiEntry);
            else
            {
                window.Topmost = true;
                window.Activate();
                CheckMouse.Pump(100);
                mouse.Move(AvatarHitAreaOf(rail, multiEntry));
                WaitFor(() => HoverBranchButtons(rail).Length == 5);
            }
            var buttons = HoverBranchButtons(rail);
            var shownTitles = buttons.Select(button => Descendants<TextBlock>(button).Single(t => t.Name == "BranchTitle").Text).ToArray();
            Assert(shownTitles.Length == 5, $"hover card showed {shownTitles.Length} branches instead of 5");
            Assert(shownTitles.SequenceEqual(["最新活跃三", "次新活跃四", "第三活跃六", "同秒更新五", "同秒更早二"]),
                "hover card sort order or tie-break wrong: " + string.Join(" | ", shownTitles));
            var popupTexts = Visible((DependencyObject)rail.HoverPopup.Child);
            Assert(popupTexts.Contains("固定多分支群")
                && !popupTexts.Contains("固定私聊好友")
                && !popupTexts.Contains("正在执行高耗时任务")
                && !popupTexts.Any(t => t.Contains("在忙", StringComparison.Ordinal)),
                "hover card leaked member runtime status: " + string.Join(" | ", popupTexts));
            Save((FrameworkElement)rail.HoverPopup.Child, output, "rail-hover-branches-top5.png");
            // Startup snapshots can refresh the active branch repeatedly while the pointer stays on row two.
            var live = multiGroup.Branches!;
            var leaves = 0;
            mouse?.Move(buttons[1]);
            buttons[1].MouseLeave += (_, _) => leaves++;
            for (var i = 0; i < 6; i++)
            {
                live.ApplyProject(live.ActiveBranchId, live.BranchRevision);
                Drain();
                Assert(buttons.SequenceEqual(HoverBranchButtons(rail)), "unchanged snapshot replaced hover buttons");
                Assert(mouse is null || (buttons[1].IsMouseOver && leaves == 0), "stationary pointer lost branch hover");
            }
            var newest = Guid.NewGuid();
            hub.AddBranch(groupProject, new(newest, 8, "新增分支", false, 0));
            var refresh = window.Dispatcher.InvokeAsync(live.RefreshAsync).Task.Unwrap();
            WaitFor(() => refresh.IsCompleted);
            refresh.GetAwaiter().GetResult();
            Drain();
            var refreshed = HoverBranchButtons(rail);
            Assert(live.Error is null && refreshed.Length == 5 &&
                refreshed[0].DataContext is ConversationBranchItemViewModel row && row.BranchId == newest,
                "a new branch did not move to the top of the five visible rows");
            rail.CloseHoverCard();

            // 0-branch conversation renders concise empty state and zero branch buttons.
            var emptyEntry = shell.RailEntries.Single(entry => ReferenceEquals(entry.Group, emptyGroup));
            HoverOpen(rail, emptyEntry);
            WaitFor(() => Visible((DependencyObject)rail.HoverPopup.Child).Contains("还没有会话分支"));
            var emptyPopupTexts = Visible((DependencyObject)rail.HoverPopup.Child);
            Assert(HoverBranchButtons(rail).Length == 0
                && emptyPopupTexts.Contains("还没有会话分支"),
                $"zero-branch conversation did not show concise empty state: isOpen={rail.IsHoverCardOpen}, reads={hub.BranchReadCount(emptyGroupProject)}, emptyText='{emptyGroup.RailTipBranchesEmptyText}', loading={emptyGroup.IsRailTipBranchesLoading}, err={emptyGroup.HasRailTipBranchesError}, texts=[{string.Join(" | ", emptyPopupTexts)}]");
            rail.CloseHoverCard();

            // Direct friend without an existing direct conversation renders concise empty state without creating a chat.
            var unstarted = Member("未建私聊好友", Presence.Working, "正在写测试");
            var noDirectEntry = new RailEntryViewModel("f:nodirect", group: null, friend: unstarted, direct: null);
            ((ObservableCollection<RailEntryViewModel>)shell.RailEntries).Add(noDirectEntry);
            Drain();
            HoverOpen(rail, noDirectEntry);
            var noDirectTexts = Visible((DependencyObject)rail.HoverPopup.Child);
            Assert(HoverBranchButtons(rail).Length == 0
                && noDirectTexts.Contains("未建私聊好友")
                && noDirectTexts.Contains("还没有会话分支")
                && !noDirectTexts.Contains("正在写测试")
                && hub.OpenDirectChatCalls == 0,
                "friend without direct conversation created a chat or leaked runtime status: " + string.Join(" | ", noDirectTexts));
            rail.CloseHoverCard();
        }
        finally { window.Close(); shell.Shutdown(); Drain(); }
    }

    private static void CheckHoverCardSharedAvatarAndNameTrigger()
    {
        var now = DateTimeOffset.UtcNow;
        var member = Member("悬停好友", Presence.Idle, "");
        var projectId = Guid.NewGuid();
        var group = new GroupViewModel("双区合一群", "群聊", Palette, [member], new Channel())
        {
            ProjectId = projectId,
            TeamId = Guid.NewGuid()
        };
        group.ApplyRailBranches(new ConversationBranchesView
        {
            ProjectId = projectId,
            BranchRevision = 1,
            ActiveBranchId = Guid.NewGuid(),
            Branches =
            [
                new ConversationBranchView
                {
                    ProjectId = projectId, Ordinal = 1, BranchId = Guid.NewGuid(), Title = "稳定悬浮会话",
                    TitleIsCustom = true, IsActive = true, MessageCount = 3,
                    CreatedAt = now.AddHours(-1), LastActiveAt = now.AddMinutes(-2), Version = 1
                }
            ]
        }, now);

        var shell = Shell(member);
        shell.Groups.Add(group);
        shell.SelectedGroup = group;

        var rail = new GroupRail { DataContext = shell };
        var window = new Window
        {
            Content = rail,
            Width = 360,
            Height = 480,
            WindowStyle = WindowStyle.None,
            ShowActivated = false,
            ShowInTaskbar = false
        };
        window.Show();
        try
        {
            Drain();
            window.UpdateLayout();
            Drain();

            var entry = shell.RailEntries.Single(row => ReferenceEquals(row.Conversation, group));
            var item = Descendants<ListBoxItem>(rail).Single(row => ReferenceEquals(row.DataContext, entry));
            var avatar = Descendants<Grid>(item).Single(grid => grid.Name == "AvatarHitArea");
            var name = Descendants<TextBlock>(item).Single(text => text.Name == "EntryName");

            var avatarBounds = Bounds(avatar, rail);
            var nameBounds = Bounds(name, rail);
            var gapPoint = new Point((avatarBounds.Left + avatarBounds.Right) / 2, (avatarBounds.Bottom + nameBounds.Top) / 2);
            foreach (var (label, point) in new[]
            {
                ("avatar center", new Point((avatarBounds.Left + avatarBounds.Right) / 2, (avatarBounds.Top + avatarBounds.Bottom) / 2)),
                ("avatar-to-name gap", gapPoint),
                ("name center", new Point((nameBounds.Left + nameBounds.Right) / 2, (nameBounds.Top + nameBounds.Bottom) / 2))
            })
            {
                var hit = VisualTreeHelper.HitTest(rail, point)?.VisualHit;
                Assert(hit is not null && IsVisualDescendantOf(hit, item),
                    $"shared hover trigger has a hit-test gap at {label} ({point.X:F1},{point.Y:F1})");
            }

            // Entering the shared ListBoxItem opens the hover card anchored to the unified item.
            HoverOpen(rail, entry);
            Assert(ReferenceEquals(rail.HoverPopup.PlacementTarget, item),
                "hover card PlacementTarget should be the unified ListBoxItem covering avatar and name");

            // Moving pointer between avatar and name (child leave/enter inside the same ListBoxItem) must keep the card open past close grace.
            RaiseMouse(avatar, UIElement.MouseLeaveEvent);
            RaiseMouse(name, UIElement.MouseEnterEvent);
            WaitMs(260);
            Assert(rail.IsHoverCardOpen && ReferenceEquals(rail.HoverPopup.DataContext, entry),
                "moving pointer from avatar to name closed or flickered the hover card");

            RaiseMouse(name, UIElement.MouseLeaveEvent);
            RaiseMouse(avatar, UIElement.MouseEnterEvent);
            WaitMs(260);
            Assert(rail.IsHoverCardOpen && ReferenceEquals(rail.HoverPopup.DataContext, entry),
                "moving pointer from name back to avatar closed or flickered the hover card");

            // Leaving the unified ListBoxItem closes after grace.
            RaiseMouse(item, UIElement.MouseLeaveEvent);
            WaitFor(() => !rail.IsHoverCardOpen);
            Assert(!rail.IsHoverCardOpen, "leaving the unified rail item did not close the hover card");
        }
        finally
        {
            rail.CloseHoverCard();
            window.Close();
            Drain();
        }
    }

    private static bool IsVisualDescendantOf(DependencyObject node, DependencyObject ancestor)
    {
        for (DependencyObject? current = node; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor)) return true;
        }
        return false;
    }

    private static void CheckHoverCardNonCurrentDormantDirectAndClickSwitch(string? output)
    {
        var hub = new MultiProjectRailHub();
        var groupAId = hub.AddGroup("当前群A", [new(Guid.NewGuid(), 1, "A 主分支", true, 5)]);
        var targetB2 = Guid.NewGuid();
        var groupBId = hub.AddGroup("非当前群B",
        [
            new(Guid.NewGuid(), 1, "B 较早分支", true, 40),
            new(targetB2, 2, "B 最新分支", false, 3)
        ]);
        var branchC1 = Guid.NewGuid();
        var groupCId = hub.AddGroup("休眠群C", [new(branchC1, 1, "C 原分支", true, 30)]);
        var targetD2 = Guid.NewGuid();
        var friend = Member("直聊好友丁", Presence.Working, "正在跑构");
        var directId = hub.AddDirect(friend.Name, friend.AgentId!.Value,
        [
            new(Guid.NewGuid(), 1, "私聊旧分支", true, 60),
            new(targetD2, 2, "私聊新分支", false, 1)
        ]);

        var shell = hub.CreateShell(friend);
        var groupA = new GroupViewModel("当前群A", "群聊", Palette, [friend], new Channel()) { ProjectId = groupAId, TeamId = Guid.NewGuid() };
        var groupB = new GroupViewModel("非当前群B", "群聊", Palette, [], new Channel()) { ProjectId = groupBId, TeamId = Guid.NewGuid() };
        var groupC = new GroupViewModel("休眠群C", "群聊", Palette, [], new Channel()) { ProjectId = groupCId, TeamId = Guid.NewGuid() };
        var direct = new GroupViewModel(friend.Name, "私聊", Palette, [friend], new Channel())
        {
            ProjectId = directId, TeamId = Guid.NewGuid(), IsDirect = true, DirectAgentId = friend.AgentId
        };
        direct.DirectPeer = friend;
        shell.Groups.Add(groupA);
        shell.Groups.Add(groupB);
        shell.Groups.Add(groupC);
        shell.Groups.Add(direct);

        // Open Group C first then switch to Group A so Group C moves into dormant connection cache.
        shell.OpenConversation(groupC);
        WaitFor(() => !groupC.IsHistoryLoading && groupC.Branches is { IsListLoaded: true });
        var dormantBranchesC = groupC.Branches!;
        shell.OpenConversation(groupA);
        WaitFor(() => !groupA.IsHistoryLoading && groupA.Branches is { IsListLoaded: true });
        Assert(ReferenceEquals(groupC.Branches, dormantBranchesC) && shell.HasDormantConnection(groupC),
            $"Group C did not enter dormant cache cleanly (sameBranches={ReferenceEquals(groupC.Branches, dormantBranchesC)}, dormant={shell.HasDormantConnection(groupC)}, historyLoading={groupC.IsHistoryLoading})");

        // Server receives a brand-new branch in dormant Group C while Group A is selected.
        var branchCNew = Guid.NewGuid();
        hub.AddBranch(groupCId, new(branchCNew, 2, "C 休眠新增分支", false, 0));

        var rail = new GroupRail { DataContext = shell };
        var window = Show(rail, 480, 560, "HarnessHub synthetic rail hover switch");
        try
        {
            Drain();

            // 1. Non-current never-opened Group B: hover reads branches asynchronously without stealing SelectedGroup.
            var entryB = shell.RailEntries.Single(entry => ReferenceEquals(entry.Group, groupB));
            HoverOpen(rail, entryB);
            WaitFor(() => HoverBranchButtons(rail).Length == 2);
            Assert(ReferenceEquals(shell.SelectedGroup, groupA), "hovering non-current avatar changed SelectedGroup prematurely");

            // 2. Pointer leaves avatar and moves into the floating card past HoverCloseGrace (180 ms): must remain open.
            var hitB = AvatarHitAreaOf(rail, entryB);
            RaiseMouse(hitB, UIElement.MouseLeaveEvent);
            var popupRoot = (FrameworkElement)rail.HoverPopup.Child;
            RaiseMouse(popupRoot, UIElement.MouseEnterEvent);
            WaitMs(260);
            Assert(rail.IsHoverCardOpen && ReferenceEquals(rail.HoverPopup.DataContext, entryB),
                "floating hover card dismissed when pointer entered the card and stayed past grace period");

            var popOutRequests = new List<GroupViewModel>();
            shell.PopOutRequested += popOutRequests.Add;
            var popOutB2 = Descendants<Button>(popupRoot).Single(button => button.Name == "HoverBranchPopOutButton"
                && button.DataContext is ConversationBranchItemViewModel item && item.BranchId == targetB2);
            var bounds = Bounds(popOutB2, popupRoot);
            var hit = VisualTreeHelper.HitTest(popupRoot, new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2))?.VisualHit;
            Assert(popOutB2.Focusable && !string.IsNullOrEmpty(AutomationProperties.GetName(popOutB2))
                && hit is not null && IsVisualDescendantOf(hit, popOutB2),
                "hover pop-out button must be a separately named keyboard and mouse target");
            Invoke(popOutB2);
            Assert(!rail.IsHoverCardOpen && ReferenceEquals(shell.SelectedGroup, groupA)
                && popOutRequests is [{ PinnedBranchId: var pinned, BranchViewSource: var source }]
                && pinned == targetB2 && ReferenceEquals(source, groupB),
                "opening a hover branch in a new window must close the popup and preserve the main selection");

            HoverOpen(rail, entryB);
            // Click "B 最新分支" -> closes card immediately, switches SelectedGroup to B and ViewedBranchId to targetB2.
            var clickB2 = HoverBranchButtons(rail).Single(btn => ((ConversationBranchItemViewModel)btn.DataContext).BranchId == targetB2);
            Invoke(clickB2);
            Assert(!rail.IsHoverCardOpen, "clicking a branch in the hover card did not close the popup");
            WaitFor(() => ReferenceEquals(shell.SelectedGroup, groupB) && groupB.Branches is { IsListLoaded: true } bVm && bVm.ViewedBranchId == targetB2);
            Assert(popOutRequests.Count == 1, "clicking the hover row itself must only switch the main window");

            // 3. Dormant Group C: hover fetches fresh server branch list and clicking switches to newly created branch.
            var entryC = shell.RailEntries.Single(entry => ReferenceEquals(entry.Group, groupC));
            HoverOpen(rail, entryC);
            WaitFor(() => HoverBranchButtons(rail).Any(btn => ((ConversationBranchItemViewModel)btn.DataContext).BranchId == branchCNew));
            var clickCNew = HoverBranchButtons(rail).First();
            Assert(((ConversationBranchItemViewModel)clickCNew.DataContext).BranchId == branchCNew, "dormant refresh did not place newest branch first");
            Invoke(clickCNew);
            WaitFor(() => ReferenceEquals(shell.SelectedGroup, groupC) && groupC.Branches?.ViewedBranchId == branchCNew);

            // 4. Direct friend avatar: shows direct branches (no member runtime) and clicking switches direct branch.
            var entryD = shell.RailEntries.Single(entry => entry.Friend?.AgentId == friend.AgentId);
            HoverOpen(rail, entryD);
            WaitFor(() => HoverBranchButtons(rail).Length == 2);
            var directTexts = Visible((DependencyObject)rail.HoverPopup.Child);
            Assert(!directTexts.Contains("正在跑构"), "direct hover card showed member runtime status");
            Save((FrameworkElement)rail.HoverPopup.Child, output, "rail-hover-branches-direct.png");
            var clickD2 = HoverBranchButtons(rail).Single(btn => ((ConversationBranchItemViewModel)btn.DataContext).BranchId == targetD2);
            Invoke(clickD2);
            WaitFor(() => ReferenceEquals(shell.SelectedGroup, direct) && direct.Branches?.ViewedBranchId == targetD2);

            // 5. Pointer leaves popup without re-entering anchor -> closes cleanly after grace period.
            HoverOpen(rail, entryB);
            var hitBAgain = AvatarHitAreaOf(rail, entryB);
            RaiseMouse(hitBAgain, UIElement.MouseLeaveEvent);
            WaitFor(() => !rail.IsHoverCardOpen);
        }
        finally { window.Close(); shell.Shutdown(); Drain(); }
    }

    private static void CheckHoverCardDelayedNavigationRaces()
    {
        for (var round = 0; round < 5; round++)
        {
            // 1. Initial EnsureListAsync() delay: A -> B and A -> B -> A.
            RunDelayedBranchClickRace(switchBackToA: false, round);
            RunDelayedBranchClickRace(switchBackToA: true, round);

            // 2. Dormant RefreshAsync() delay (branches instance stays attached): A -> B and A -> B -> A.
            RunDelayedDormantRefreshRace(switchBackToA: false, round);
            RunDelayedDormantRefreshRace(switchBackToA: true, round);
        }

        // 3. Same-group cancellation: switching branches inside A or re-opening A cancels pending stale hover click.
        CheckSameConversationSwitchCancelsPendingHoverBranch();
    }

    private static string DescribeRaceBranch(Guid? id, Guid b1, Guid b2, Guid? b3 = null) =>
        id is null ? "null"
        : id == b1 ? "b1"
        : id == b2 ? "b2"
        : b3 is { } other && id == other ? "b3"
        : "other";

    private static void RunDelayedBranchClickRace(bool switchBackToA, int round = 0)
    {
        var hub = new MultiProjectRailHub();
        var b1 = Guid.NewGuid();
        var b2 = Guid.NewGuid();
        var groupAId = hub.AddGroup("延迟竞态群A",
        [
            new(b1, 1, "A 默认主分支", true, 1),
            new(b2, 2, "A 未读新分支", false, 10)
        ]);
        var groupBId = hub.AddGroup("普通切换群B", [new(Guid.NewGuid(), 1, "B 主分支", true, 5)]);

        var shell = hub.CreateShell();
        var groupA = new GroupViewModel("延迟竞态群A", "群聊", Palette, [], new Channel()) { ProjectId = groupAId, TeamId = Guid.NewGuid() };
        var groupB = new GroupViewModel("普通切换群B", "群聊", Palette, [], new Channel()) { ProjectId = groupBId, TeamId = Guid.NewGuid() };
        groupA.MarkRead(5);
        groupA.NoteBranchMessage(b2, 11);
        shell.Groups.Add(groupA);
        shell.Groups.Add(groupB);
        shell.OpenConversation(groupB);
        WaitFor(() => !groupB.IsHistoryLoading && groupB.Branches is { IsListLoaded: true });

        var rail = new GroupRail { DataContext = shell };
        var window = Show(rail, 360, 520, "HarnessHub synthetic delayed rail navigation race");
        try
        {
            Drain();
            var entryA = shell.RailEntries.Single(entry => ReferenceEquals(entry.Group, groupA));
            var entryB = shell.RailEntries.Single(entry => ReferenceEquals(entry.Group, groupB));
            var railList = (ListBox)rail.FindName("RailList");

            // Populate A's hover card first before holding A's EnsureListAsync() read.
            HoverOpen(rail, entryA);
            WaitFor(() => HoverBranchButtons(rail).Length == 2);
            var staleBtnB2 = HoverBranchButtons(rail).Single(btn => ((ConversationBranchItemViewModel)btn.DataContext).BranchId == b2);

            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            hub.HeldBranches[groupAId] = gate;

            var navBeforeClick = shell.RailBranchNavigationSerial;
            Invoke(staleBtnB2);
            WaitFor(() => !hub.HeldBranches.ContainsKey(groupAId) && groupA.Branches is not null);
            var navAfterClick = shell.RailBranchNavigationSerial;
            Assert(ReferenceEquals(shell.SelectedGroup, groupA), "hover branch click did not initially select A before delay");

            // Switch via ordinary rail avatar selection: A -> B (and optionally B -> A).
            railList.SelectedItem = entryB;
            Drain();
            var navAfterB = shell.RailBranchNavigationSerial;
            Assert(ReferenceEquals(shell.SelectedGroup, groupB), "normal rail selection failed to switch from A to B");

            long? navAfterA = null;
            if (switchBackToA)
            {
                railList.SelectedItem = entryA;
                Drain();
                navAfterA = shell.RailBranchNavigationSerial;
                Assert(ReferenceEquals(shell.SelectedGroup, groupA), "normal rail selection failed to return from B to A");
            }

            // Releasing the delayed EnsureListAsync() load must NOT run stale ViewFromRail(b2) or clear b2 unread.
            gate.TrySetResult(true);
            if (switchBackToA) WaitFor(() => groupA.Branches is { IsListLoaded: true });
            WaitMs(120);

            var expectedGroup = switchBackToA ? groupA : groupB;
            Assert(ReferenceEquals(shell.SelectedGroup, expectedGroup),
                $"stale branch load unexpectedly changed SelectedGroup (round={round}, switchBackToA={switchBackToA}, selected={shell.SelectedGroup?.Name})");
            var preOpenViewed = groupA.Branches?.ViewedBranchId;
            if (groupA.Branches is null)
            {
                shell.OpenConversation(groupA);
                WaitFor(() => !groupA.IsHistoryLoading && groupA.Branches is { IsListLoaded: true });
            }

            Assert(groupA.Branches is not null,
                $"groupA.Branches was null after reopen (round={round}, switchBackToA={switchBackToA}, selected={shell.SelectedGroup?.Name}, reads={hub.BranchReadCount(groupAId)}, held={hub.HeldBranches.ContainsKey(groupAId)})");
            var actualViewed = groupA.Branches!.ViewedBranchId;
            var rowB2 = groupA.Branches.Branches.FirstOrDefault(row => row.BranchId == b2);
            var diag = $"round={round}, switchBackToA={switchBackToA}, b1={b1}, b2={b2}, "
                + $"preOpenViewed={preOpenViewed} ({DescribeRaceBranch(preOpenViewed, b1, b2)}), "
                + $"viewed={actualViewed} ({DescribeRaceBranch(actualViewed, b1, b2)}), "
                + $"preferred={groupA.PreferredBranchId} ({DescribeRaceBranch(groupA.PreferredBranchId, b1, b2)}), "
                + $"groupUnread={groupA.UnreadCount}, rowB2Unread={rowB2?.UnreadCount}, "
                + $"nav={navBeforeClick}->click:{navAfterClick}->B:{navAfterB}->A:{navAfterA}->now:{shell.RailBranchNavigationSerial}, "
                + $"openSerial={shell.OpenRailBranchSerial}, reads={hub.BranchReadCount(groupAId)}";
            Assert(groupA.PreferredBranchId != b2 && actualViewed == b1,
                $"stale branch click mutated view/preferred after A->B{(switchBackToA ? "->A" : "")} ({diag})");
            Assert(rowB2 is { UnreadCount: 1 } && groupA.UnreadCount == 1,
                $"stale branch click cleared unread on b2 after A->B{(switchBackToA ? "->A" : "")} ({diag})");
        }
        finally { window.Close(); shell.Shutdown(); Drain(); }
    }

    private static void RunDelayedDormantRefreshRace(bool switchBackToA, int round = 0)
    {
        var hub = new MultiProjectRailHub();
        var b1 = Guid.NewGuid();
        var b2 = Guid.NewGuid();
        var groupAId = hub.AddGroup("休眠竞态群A", [new(b1, 1, "A 默认主分支", true, 20)]);
        var groupBId = hub.AddGroup("普通切换群B", [new(Guid.NewGuid(), 1, "B 主分支", true, 5)]);

        var shell = hub.CreateShell();
        var groupA = new GroupViewModel("休眠竞态群A", "群聊", Palette, [], new Channel()) { ProjectId = groupAId, TeamId = Guid.NewGuid() };
        var groupB = new GroupViewModel("普通切换群B", "群聊", Palette, [], new Channel()) { ProjectId = groupBId, TeamId = Guid.NewGuid() };
        shell.Groups.Add(groupA);
        shell.Groups.Add(groupB);

        // Wait until A's initial timeline & branch list both finish before switching to B, so A is retained in dormant cache with A.Branches attached.
        shell.OpenConversation(groupA);
        WaitFor(() => !groupA.IsHistoryLoading && groupA.Branches is { IsListLoaded: true });
        var dormantBranches = groupA.Branches!;
        shell.OpenConversation(groupB);
        WaitFor(() => !groupB.IsHistoryLoading && groupB.Branches is { IsListLoaded: true });
        Assert(ReferenceEquals(groupA.Branches, dormantBranches) && shell.HasDormantConnection(groupA),
            $"groupA did not stay dormant cleanly before hover race (round={round}, b1={b1}, sameBranches={ReferenceEquals(groupA.Branches, dormantBranches)}, dormant={shell.HasDormantConnection(groupA)}, historyLoading={groupA.IsHistoryLoading})");

        hub.AddBranch(groupAId, new(b2, 2, "A 休眠未读新分支", false, 1));
        groupA.NoteBranchMessage(b2, 11);

        var rail = new GroupRail { DataContext = shell };
        var window = Show(rail, 360, 520, "HarnessHub synthetic delayed dormant rail navigation race");
        try
        {
            Drain();
            var entryA = shell.RailEntries.Single(entry => ReferenceEquals(entry.Group, groupA));
            var entryB = shell.RailEntries.Single(entry => ReferenceEquals(entry.Group, groupB));
            var railList = (ListBox)rail.FindName("RailList");

            HoverOpen(rail, entryA);
            WaitFor(() => HoverBranchButtons(rail).Any(btn => ((ConversationBranchItemViewModel)btn.DataContext).BranchId == b2));
            var staleBtnB2 = HoverBranchButtons(rail).Single(btn => ((ConversationBranchItemViewModel)btn.DataContext).BranchId == b2);

            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            hub.HeldBranches[groupAId] = gate;

            var navBeforeClick = shell.RailBranchNavigationSerial;
            Invoke(staleBtnB2);
            WaitFor(() => !hub.HeldBranches.ContainsKey(groupAId));
            var navAfterClick = shell.RailBranchNavigationSerial;
            Assert(ReferenceEquals(shell.SelectedGroup, groupA) && ReferenceEquals(groupA.Branches, dormantBranches),
                $"hover branch click did not resume dormant A cleanly before delay (round={round}, selected={shell.SelectedGroup?.Name}, sameBranches={ReferenceEquals(groupA.Branches, dormantBranches)})");

            railList.SelectedItem = entryB;
            Drain();
            var navAfterB = shell.RailBranchNavigationSerial;
            Assert(ReferenceEquals(shell.SelectedGroup, groupB) && shell.HasDormantConnection(groupA),
                $"normal rail selection failed during dormant A->B (round={round}, dormant={shell.HasDormantConnection(groupA)})");

            long? navAfterA = null;
            if (switchBackToA)
            {
                railList.SelectedItem = entryA;
                Drain();
                navAfterA = shell.RailBranchNavigationSerial;
                Assert(ReferenceEquals(shell.SelectedGroup, groupA) && ReferenceEquals(groupA.Branches, dormantBranches),
                    $"normal rail selection failed during dormant B->A (round={round}, sameBranches={ReferenceEquals(groupA.Branches, dormantBranches)})");
            }

            gate.TrySetResult(true);
            WaitFor(() => groupA.Branches!.Branches.Any(row => row.BranchId == b2));
            WaitMs(120);

            var expectedGroup = switchBackToA ? groupA : groupB;
            var actualViewed = groupA.Branches?.ViewedBranchId;
            var rowB2 = groupA.Branches?.Branches.FirstOrDefault(row => row.BranchId == b2);
            var diag = $"round={round}, switchBackToA={switchBackToA}, b1={b1}, b2={b2}, "
                + $"viewed={actualViewed} ({DescribeRaceBranch(actualViewed, b1, b2)}), "
                + $"preferred={groupA.PreferredBranchId} ({DescribeRaceBranch(groupA.PreferredBranchId, b1, b2)}), "
                + $"selected={shell.SelectedGroup?.Name}, groupUnread={groupA.UnreadCount}, rowB2Unread={rowB2?.UnreadCount}, "
                + $"nav={navBeforeClick}->click:{navAfterClick}->B:{navAfterB}->A:{navAfterA}->now:{shell.RailBranchNavigationSerial}, "
                + $"openSerial={shell.OpenRailBranchSerial}, historyLoading={groupA.IsHistoryLoading}, "
                + $"dormant={shell.HasDormantConnection(groupA)}, sameBranches={ReferenceEquals(groupA.Branches, dormantBranches)}, "
                + $"reads={hub.BranchReadCount(groupAId)}";

            Assert(ReferenceEquals(shell.SelectedGroup, expectedGroup),
                $"stale dormant refresh changed SelectedGroup ({diag})");
            Assert(groupA.PreferredBranchId != b2 && actualViewed == b1,
                $"stale dormant click switched ViewedBranchId={actualViewed} after A->B{(switchBackToA ? "->A" : "")} ({diag})");
            Assert(rowB2 is { UnreadCount: 1 } && groupA.UnreadCount == 1,
                $"stale dormant click cleared unread on b2 after A->B{(switchBackToA ? "->A" : "")} ({diag})");
        }
        finally { window.Close(); shell.Shutdown(); Drain(); }
    }

    private static void CheckSameConversationSwitchCancelsPendingHoverBranch()
    {
        // Case 1: switching to another branch (b3) inside the same conversation cancels delayed stale hover click for b2.
        {
            var hub = new MultiProjectRailHub();
            var b1 = Guid.NewGuid();
            var b2 = Guid.NewGuid();
            var b3 = Guid.NewGuid();
            var groupAId = hub.AddGroup("同会话分支竞态群",
            [
                new(b1, 1, "默认分支", true, 10),
                new(b3, 2, "同会话手选分支", false, 20)
            ]);
            var groupBId = hub.AddGroup("对照群B", [new(Guid.NewGuid(), 1, "B 主分支", true, 5)]);

            var shell = hub.CreateShell();
            var groupA = new GroupViewModel("同会话分支竞态群", "群聊", Palette, [], new Channel()) { ProjectId = groupAId, TeamId = Guid.NewGuid() };
            var groupB = new GroupViewModel("对照群B", "群聊", Palette, [], new Channel()) { ProjectId = groupBId, TeamId = Guid.NewGuid() };
            shell.Groups.Add(groupA);
            shell.Groups.Add(groupB);

            shell.OpenConversation(groupA);
            WaitFor(() => !groupA.IsHistoryLoading && groupA.Branches is { IsListLoaded: true });
            var dormantBranches = groupA.Branches!;
            shell.OpenConversation(groupB);
            WaitFor(() => !groupB.IsHistoryLoading && groupB.Branches is { IsListLoaded: true });
            Assert(ReferenceEquals(groupA.Branches, dormantBranches) && shell.HasDormantConnection(groupA),
                "groupA did not enter dormant cache cleanly before same-conversation branch switch check");

            hub.AddBranch(groupAId, new(b2, 3, "延迟未读新分支", false, 1));
            groupA.NoteBranchMessage(b2, 11);

            var rail = new GroupRail { DataContext = shell };
            var window = Show(rail, 360, 520, "HarnessHub synthetic same-conversation delayed hover cancellation");
            try
            {
                Drain();
                var entryA = shell.RailEntries.Single(entry => ReferenceEquals(entry.Group, groupA));
                HoverOpen(rail, entryA);
                WaitFor(() => HoverBranchButtons(rail).Any(btn => ((ConversationBranchItemViewModel)btn.DataContext).BranchId == b2));
                var staleBtnB2 = HoverBranchButtons(rail).Single(btn => ((ConversationBranchItemViewModel)btn.DataContext).BranchId == b2);

                var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                hub.HeldBranches[groupAId] = gate;

                Invoke(staleBtnB2);
                WaitFor(() => !hub.HeldBranches.ContainsKey(groupAId));

                var rowB3 = groupA.Branches!.Branches.Single(row => row.BranchId == b3);
                Assert(groupA.Branches.ViewedBranchId == b1 && groupA.Branches.RequestSwitchCommand.CanExecute(rowB3),
                    $"initial dormant branch was not b1 or could not switch to b3 (b1={b1}, b3={b3}, viewed={groupA.Branches.ViewedBranchId})");
                groupA.Branches.RequestSwitchCommand.Execute(rowB3);
                Drain();
                Assert(groupA.Branches.ViewedBranchId == b3 && groupA.PreferredBranchId == b3,
                    $"local switch to b3 did not take effect before gate release (viewed={groupA.Branches.ViewedBranchId}, preferred={groupA.PreferredBranchId})");

                gate.TrySetResult(true);
                WaitFor(() => groupA.Branches!.Branches.Any(row => row.BranchId == b2));
                WaitMs(120);

                var rowB2 = groupA.Branches.Branches.Single(row => row.BranchId == b2);
                var diag = $"b1={b1}, b2={b2}, b3={b3}, viewed={groupA.Branches.ViewedBranchId} ({DescribeRaceBranch(groupA.Branches.ViewedBranchId, b1, b2, b3)}), "
                    + $"preferred={groupA.PreferredBranchId} ({DescribeRaceBranch(groupA.PreferredBranchId, b1, b2, b3)}), "
                    + $"rowB2Unread={rowB2.UnreadCount}, groupUnread={groupA.UnreadCount}";
                Assert(groupA.Branches.ViewedBranchId == b3 && groupA.PreferredBranchId == b3,
                    $"delayed stale hover click overwrote user's b3 branch choice ({diag})");
                Assert(rowB2.UnreadCount == 1 && groupA.UnreadCount == 1,
                    $"delayed stale hover click cleared unread on b2 after b3 switch ({diag})");
            }
            finally { window.Close(); shell.Shutdown(); Drain(); }
        }

        // Case 2: direct OpenConversation(groupA) while A is already SelectedGroup also invalidates stale hover click.
        {
            var hub = new MultiProjectRailHub();
            var b1 = Guid.NewGuid();
            var b2 = Guid.NewGuid();
            var groupAId = hub.AddGroup("重开导航群A", [new(b1, 1, "A 主分支", true, 20)]);
            var groupBId = hub.AddGroup("对照群B2", [new(Guid.NewGuid(), 1, "B 主分支", true, 5)]);

            var shell = hub.CreateShell();
            var groupA = new GroupViewModel("重开导航群A", "群聊", Palette, [], new Channel()) { ProjectId = groupAId, TeamId = Guid.NewGuid() };
            var groupB = new GroupViewModel("对照群B2", "群聊", Palette, [], new Channel()) { ProjectId = groupBId, TeamId = Guid.NewGuid() };
            shell.Groups.Add(groupA);
            shell.Groups.Add(groupB);

            shell.OpenConversation(groupA);
            WaitFor(() => !groupA.IsHistoryLoading && groupA.Branches is { IsListLoaded: true });
            shell.OpenConversation(groupB);
            WaitFor(() => !groupB.IsHistoryLoading && groupB.Branches is { IsListLoaded: true });

            hub.AddBranch(groupAId, new(b2, 2, "延迟未读新分支2", false, 1));
            groupA.NoteBranchMessage(b2, 11);

            var rail = new GroupRail { DataContext = shell };
            var window = Show(rail, 360, 520, "HarnessHub synthetic reopen hover cancellation");
            try
            {
                Drain();
                var entryA = shell.RailEntries.Single(entry => ReferenceEquals(entry.Group, groupA));
                HoverOpen(rail, entryA);
                WaitFor(() => HoverBranchButtons(rail).Any(btn => ((ConversationBranchItemViewModel)btn.DataContext).BranchId == b2));
                var staleBtnB2 = HoverBranchButtons(rail).Single(btn => ((ConversationBranchItemViewModel)btn.DataContext).BranchId == b2);

                var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                hub.HeldBranches[groupAId] = gate;

                Invoke(staleBtnB2);
                WaitFor(() => !hub.HeldBranches.ContainsKey(groupAId));
                var navAfterClick = shell.RailBranchNavigationSerial;
                shell.OpenConversation(groupA);
                Drain();
                Assert(shell.RailBranchNavigationSerial > navAfterClick,
                    $"OpenConversation on already-selected group did not advance RailBranchNavigationSerial ({navAfterClick} -> {shell.RailBranchNavigationSerial})");

                gate.TrySetResult(true);
                WaitFor(() => groupA.Branches!.Branches.Any(row => row.BranchId == b2));
                WaitMs(120);

                var rowB2 = groupA.Branches!.Branches.Single(row => row.BranchId == b2);
                Assert(groupA.Branches.ViewedBranchId == b1 && groupA.PreferredBranchId != b2 && rowB2.UnreadCount == 1 && groupA.UnreadCount == 1,
                    $"re-opening groupA failed to cancel stale hover branch click (b1={b1}, b2={b2}, viewed={groupA.Branches.ViewedBranchId}, preferred={groupA.PreferredBranchId}, rowB2Unread={rowB2.UnreadCount})");
            }
            finally { window.Close(); shell.Shutdown(); Drain(); }
        }
    }

    private static void CheckHoverCardFailuresOldServerAndWindowDismissal(string? output)
    {
        // A. Fast leave (< 250ms), fast avatar switch isolating slow RPC, load failure + recovery, theme & Esc close.
        var hub = new MultiProjectRailHub();
        var slowGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var currentId = hub.AddGroup("主选群", [new(Guid.NewGuid(), 1, "主群分支", true, 2)]);
        var failId = hub.AddGroup("失败群", [new(Guid.NewGuid(), 1, "恢复后分支", true, 1)]);
        var slowId = hub.AddGroup("慢响应群", [new(Guid.NewGuid(), 1, "慢分支", true, 1)]);
        var fastId = hub.AddGroup("快切换群", [new(Guid.NewGuid(), 1, "快分支", true, 1)]);

        hub.FailNextBranchesRead.Add(failId);
        hub.HeldBranches[slowId] = slowGate;

        var shell = hub.CreateShell();
        var current = new GroupViewModel("主选群", "群聊", Palette, [], new Channel()) { ProjectId = currentId, TeamId = Guid.NewGuid() };
        var failGroup = new GroupViewModel("失败群", "群聊", Palette, [], new Channel()) { ProjectId = failId, TeamId = Guid.NewGuid() };
        var slowGroup = new GroupViewModel("慢响应群", "群聊", Palette, [], new Channel()) { ProjectId = slowId, TeamId = Guid.NewGuid() };
        var fastGroup = new GroupViewModel("快切换群", "群聊", Palette, [], new Channel()) { ProjectId = fastId, TeamId = Guid.NewGuid() };
        shell.Groups.Add(current);
        shell.Groups.Add(failGroup);
        shell.Groups.Add(slowGroup);
        shell.Groups.Add(fastGroup);
        shell.SelectedGroup = current;
        WaitFor(() => current.Branches is { IsListLoaded: true });

        var rail = new GroupRail { DataContext = shell };
        var window = Show(rail, 480, 560, "HarnessHub synthetic rail hover resilience");
        try
        {
            Drain();
            var failEntry = shell.RailEntries.Single(entry => ReferenceEquals(entry.Group, failGroup));
            var slowEntry = shell.RailEntries.Single(entry => ReferenceEquals(entry.Group, slowGroup));
            var fastEntry = shell.RailEntries.Single(entry => ReferenceEquals(entry.Group, fastGroup));

            // 1. Fast leave before open delay prevents popup & RPC.
            var failCallsBefore = hub.BranchReadCount(failId);
            var hitFail = AvatarHitAreaOf(rail, failEntry);
            RaiseMouse(hitFail, UIElement.MouseEnterEvent);
            WaitMs(30);
            RaiseMouse(hitFail, UIElement.MouseLeaveEvent);
            WaitMs(300);
            Assert(!rail.IsHoverCardOpen && hub.BranchReadCount(failId) == failCallsBefore,
                "fast hover/leave opened popup or issued branch read");

            // 2. Load failure shows explicit error caption, then hovering again recovers.
            HoverOpen(rail, failEntry);
            WaitFor(() => failGroup.HasRailTipBranchesError);
            var failTexts = Visible((DependencyObject)rail.HoverPopup.Child);
            Assert(HoverBranchButtons(rail).Length == 0 && failTexts.Contains("暂时读不到会话分支"),
                "failed branch read did not show error message: " + string.Join(" | ", failTexts));
            rail.CloseHoverCard();

            HoverOpen(rail, failEntry);
            WaitFor(() => HoverBranchButtons(rail).Length == 1);
            Assert(!failGroup.HasRailTipBranchesError && Visible((DependencyObject)rail.HoverPopup.Child).Contains("恢复后分支"),
                "subsequent hover did not recover after branch read failure");
            rail.CloseHoverCard();

            // 3. Rapid avatar switch while slow avatar is pending cancels slow load and stays clean after slow resolves.
            var hitSlow = AvatarHitAreaOf(rail, slowEntry);
            RaiseMouse(hitSlow, UIElement.MouseEnterEvent);
            WaitFor(() => rail.IsHoverCardOpen && ReferenceEquals(rail.HoverPopup.DataContext, slowEntry));
            Assert(slowGroup.IsRailTipBranchesLoading && Visible((DependencyObject)rail.HoverPopup.Child).Contains("正在读取分支…"),
                "slow pending hover did not display loading feedback");
            var hitFast = AvatarHitAreaOf(rail, fastEntry);
            RaiseMouse(hitSlow, UIElement.MouseLeaveEvent);
            RaiseMouse(hitFast, UIElement.MouseEnterEvent);
            WaitFor(() => ReferenceEquals(rail.HoverPopup.DataContext, fastEntry) && HoverBranchButtons(rail).Length == 1);
            slowGate.TrySetResult(true);
            Drain();
            Assert(ReferenceEquals(rail.HoverPopup.DataContext, fastEntry) && !slowGroup.IsRailTipBranchesLoading
                && HoverBranchButtons(rail).Single().DataContext is ConversationBranchItemViewModel { Title: "快分支" },
                "late completion from cancelled slow avatar corrupted current hover card");

            // 4. Themes & narrow window preserve popup + Escape closes it.
            foreach (var palette in new[] { "Dark", "HighContrast" })
            {
                var dictionary = new ResourceDictionary { Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml") };
                Application.Current.Resources.MergedDictionaries.Add(dictionary);
                Drain();
                Assert(rail.IsHoverCardOpen && HoverBranchButtons(rail).Length == 1 && ((FrameworkElement)rail.HoverPopup.Child).ActualWidth <= 320,
                    $"hover card failed theme or narrow width under {palette}");
                Application.Current.Resources.MergedDictionaries.Remove(dictionary);
                Drain();
            }

            var popupRoot = (FrameworkElement)rail.HoverPopup.Child;
            var popupSource = PresentationSource.FromVisual(popupRoot)
                ?? throw new InvalidOperationException("Hover popup lacked a WPF PresentationSource.");
            popupRoot.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, popupSource, 0, Key.Escape) { RoutedEvent = UIElement.PreviewKeyDownEvent });
            Drain();
            Assert(!rail.IsHoverCardOpen, "Escape did not dismiss the rail hover card");
            rail.CloseHoverCard();
        }
        finally { window.Close(); shell.Shutdown(); Drain(); }

        // B. Old Hub compatibility: Meta ConversationBranches=false skips RPC cleanly; runtime UnsupportedCapability also falls back gracefully.
        var legacyHub = new MultiProjectRailHub();
        var legacyGroupId = legacyHub.AddGroup("老服群", []);
        var legacyShell = legacyHub.CreateShell(entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, ConversationBranches = false });
        var legacyGroup = new GroupViewModel("老服群", "群聊", Palette, [], new Channel()) { ProjectId = legacyGroupId, TeamId = Guid.NewGuid() };
        legacyShell.Groups.Add(legacyGroup);
        var legacyRail = new GroupRail { DataContext = legacyShell };
        var legacyWindow = Show(legacyRail, 360, 480, "HarnessHub synthetic legacy capability rail hover");
        try
        {
            Drain();
            var legacyEntry = legacyShell.RailEntries.Single();
            HoverOpen(legacyRail, legacyEntry);
            WaitFor(() => Visible((DependencyObject)legacyRail.HoverPopup.Child).Contains("当前服务器暂不支持分支列表"));
            Assert(legacyHub.BranchReadCount(legacyGroupId) == 0 && HoverBranchButtons(legacyRail).Length == 0,
                "capability ConversationBranches=false still queried branches RPC");
            legacyRail.CloseHoverCard();
        }
        finally { legacyWindow.Close(); legacyShell.Shutdown(); Drain(); }

        var runtimeLegacyHub = new MultiProjectRailHub { ThrowUnsupportedOnBranches = true };
        var rtGroupId = runtimeLegacyHub.AddGroup("运行时老服群", []);
        var rtShell = runtimeLegacyHub.CreateShell();
        var rtGroup = new GroupViewModel("运行时老服群", "群聊", Palette, [], new Channel()) { ProjectId = rtGroupId, TeamId = Guid.NewGuid() };
        rtShell.Groups.Add(rtGroup);
        var rtRail = new GroupRail { DataContext = rtShell };
        var rtWindow = Show(rtRail, 360, 480, "HarnessHub synthetic legacy runtime unsupported rail hover");
        try
        {
            Drain();
            var rtEntry = rtShell.RailEntries.Single();
            HoverOpen(rtRail, rtEntry);
            WaitFor(() => Visible((DependencyObject)rtRail.HoverPopup.Child).Contains("当前服务器暂不支持分支列表"));
            Assert(HoverBranchButtons(rtRail).Length == 0, "runtime UnsupportedCapability did not render unsupported notice");
            rtRail.CloseHoverCard();
        }
        finally { rtWindow.Close(); rtShell.Shutdown(); Drain(); }

        // C. Existing standalone cache -> capability/RPC becomes unsupported: must shield cached branches, show unsupported state, and block branch clicks.
        var downgradeHub = new MultiProjectRailHub();
        var cachedBranchId = Guid.NewGuid();
        var downgradedId = downgradeHub.AddGroup("缓存转不支持群",
        [
            new(Guid.NewGuid(), 1, "已缓存分支一", true, 15),
            new(cachedBranchId, 2, "已缓存分支二", false, 3)
        ]);
        var keepId = downgradeHub.AddGroup("保持群", [new(Guid.NewGuid(), 1, "保持分支", true, 5)]);
        var downgradeShell = downgradeHub.CreateShell();
        var downgradeGroup = new GroupViewModel("缓存转不支持群", "群聊", Palette, [], new Channel()) { ProjectId = downgradedId, TeamId = Guid.NewGuid() };
        var keepGroup = new GroupViewModel("保持群", "群聊", Palette, [], new Channel()) { ProjectId = keepId, TeamId = Guid.NewGuid() };
        downgradeShell.Groups.Add(keepGroup);
        downgradeShell.Groups.Add(downgradeGroup);
        downgradeShell.OpenConversation(keepGroup);
        WaitFor(() => keepGroup.Branches is { IsListLoaded: true });

        var downgradeRail = new GroupRail { DataContext = downgradeShell };
        var downgradeWindow = Show(downgradeRail, 360, 480, "HarnessHub synthetic cached-to-unsupported rail hover");
        try
        {
            Drain();
            var downgradeEntry = downgradeShell.RailEntries.Single(entry => ReferenceEquals(entry.Group, downgradeGroup));
            HoverOpen(downgradeRail, downgradeEntry);
            WaitFor(() => HoverBranchButtons(downgradeRail).Length == 2);
            var staleCachedItem = (ConversationBranchItemViewModel)HoverBranchButtons(downgradeRail).First().DataContext;
            downgradeRail.CloseHoverCard();

            // Expire standalone freshness so next hover re-queries and observes UnsupportedCapability.
            downgradeGroup.RecordRailBranchTipStandaloneRead(DateTimeOffset.UtcNow.AddMinutes(-1));
            downgradeHub.ThrowUnsupportedOnBranches = true;

            HoverOpen(downgradeRail, downgradeEntry);
            WaitFor(() => downgradeGroup.IsRailTipBranchesUnsupported);
            var downgradedTexts = Visible((DependencyObject)downgradeRail.HoverPopup.Child);
            Assert(downgradeGroup.RailTipBranches.Count == 0
                && !downgradeGroup.HasRailTipBranches
                && HoverBranchButtons(downgradeRail).Length == 0
                && downgradedTexts.Contains("当前服务器暂不支持分支列表")
                && !downgradedTexts.Contains("已缓存分支二"),
                "unsupported transition still exposed cached branches: " + string.Join(" | ", downgradedTexts));
            downgradeRail.CloseHoverCard();

            downgradeShell.OpenRailBranch(downgradeGroup, staleCachedItem);
            Drain();
            Assert(ReferenceEquals(downgradeShell.SelectedGroup, keepGroup),
                "stale cached branch click still navigated on unsupported conversation");
        }
        finally { downgradeWindow.Close(); downgradeShell.Shutdown(); Drain(); }
    }

    private static void CheckLazyMembers(string? output)
    {
        var calls = 0;
        var queries = ContextMenuServiceProxy.Make<IQueryService>((method, _) =>
        {
            if (method.Name != nameof(IQueryService.GetMembersAsync)) throw new NotSupportedException(method.Name);
            calls++;
            var first = View("固定读到的甲", 1);
            var temporary = View("固定临时克隆", 1) with
            {
                ScopeBranchId = Guid.NewGuid(),
                SourceAgentId = first.AgentId
            };
            return Task.FromResult(new MembersResult { Members = [first, View("固定读到的乙", 0), temporary] });
        });
        var shell = new MainWindowViewModel(new Info(), queries,
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)), Admin(),
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(Path.GetTempPath()));
        var closed = new GroupViewModel("固定未打开的群", "群聊", Palette, [], new Channel()) { ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid() };
        ((ObservableCollection<GroupViewModel>)shell.Groups).Add(closed);
        Prepare(shell, closed);
        WaitFor(() => closed.RailTipMembers.Count > 0);
        Assert(calls == 1 && closed.RailTipSummary == "2 位好友", "lazy member read did not populate GroupManagement metadata");
        Prepare(shell, closed);
        Drain();
        Assert(calls == 1, "a fresh lazy member read re-read too soon");
        var (detailWindow, management) = OpenManagement(shell, closed);
        try
        {
            Drain();
            var detailTexts = Visible(management);
            Assert(detailTexts.Contains("固定读到的甲") && !detailTexts.Contains("固定临时克隆") && closed.DetailMembers.Count == 2,
                "GroupManagement leaked temporary clone or lost lazy members");
            Save(detailWindow, output, "group-detail-lazy-members.png");
        }
        finally { detailWindow.Close(); shell.Shutdown(); Drain(); }
    }

    private static void CheckContextMenus(string? output)
    {
        var updates = new List<(Guid ProjectId, UpdateProjectCommand Command)>();
        var admin = ContextMenuServiceProxy.Make<IAdminService>((method, args) => method.Name switch
        {
            nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(new ConnectorsResult { Connectors = [] }),
            nameof(IAdminService.GetTeamRolesAsync) => Task.FromResult(new TeamRolesResult { Roles = [] }),
            nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult { Teams = [] }),
            nameof(IAdminService.UpdateProjectAsync) => Update((Guid)args![0]!, (UpdateProjectCommand)args[1]!),
            _ => throw new NotSupportedException(method.Name)
        });
        Task<CommandResult<ProjectView>> Update(Guid projectId, UpdateProjectCommand command)
        {
            updates.Add((projectId, command));
            return Task.FromResult(new CommandResult<ProjectView>
            {
                RequestId = "fixed", CommandId = Guid.NewGuid(),
                Data = new ProjectView { ProjectId = projectId, TeamId = Guid.NewGuid(), Name = command.Name ?? "固定", DispatchPaused = false, Version = 2, CreatedAt = DateTimeOffset.UtcNow }
            });
        }

        var friend = Member("固定私聊好友", Presence.Idle, "");
        var shown = new GroupViewModel("固定当前群", "群聊", Palette, [], new Channel()) { ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid() };
        var other = new GroupViewModel("固定右键群", "群聊", Palette, [], new Channel()) { ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid() };
        var direct = new GroupViewModel(friend.Name, "私聊", Palette, [], new Channel())
        {
            ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid(), IsDirect = true, DirectAgentId = friend.AgentId
        };
        direct.DirectPeer = friend;
        var shell = new MainWindowViewModel(new Info(),
            ContextMenuServiceProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)), admin,
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(Path.GetTempPath()));
        typeof(MainWindowViewModel).GetField("teamFriends", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(shell, new[] { friend });
        foreach (var group in new[] { shown, other }) shell.Groups.Add(group);
        shell.Groups.Add(direct);
        typeof(MainWindowViewModel).GetField("selectedGroup", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(shell, shown);
        var rail = new GroupRail { DataContext = shell };
        var groupEntry = shell.RailEntries.Single(entry => ReferenceEquals(entry.Group, other));
        var friendEntry = shell.RailEntries.Single(entry => entry.IsFriend);

        WithMenu(rail, groupEntry, menu =>
        {
            Assert(VisibleItemOrNull(menu, "查看详情") is null, "group entry duplicates the management popup");
            var edit = VisibleItem(menu, "群管理");
            Invoke(edit);
            Assert(shell.IsGroupSettingsOpen && shell.GroupSettings.Name == "固定右键群" && ReferenceEquals(shell.SelectedGroup, shown),
                "群管理 edited the shown group or switched the chat");
            Assert(VisibleItemOrNull(menu, "编辑好友资料") is null, "a group entry offered 编辑好友资料");
        });
        shell.CloseGroupSettingsCommand.Execute(null);

        WithMenu(rail, friendEntry, menu =>
        {
            Assert(VisibleItemOrNull(menu, "群管理") is null, "a friend entry offered 群管理");
            Assert(VisibleItemOrNull(menu, "编辑好友资料") is null && VisibleItemOrNull(menu, "删除好友") is null,
                "friend menu offered global profile management");
            var hide = VisibleItem(menu, "隐藏会话（保留历史）");
            Assert(ReferenceEquals(hide.CommandParameter, direct), "隐藏会话 did not target the friend's direct conversation");
            var detail = VisibleItem(menu, "查看详情");
            Invoke(detail);
            Assert(ReferenceEquals(shell.DetailMember, friend), "friend 查看详情 opened the wrong member");
        });
        shell.CloseMemberCommand.Execute(null);
        CheckDetailHeader(shell, friend, output);
        CheckGroupManagement(shell, other, output);
    }

    /// <summary>The rail opens the read-only friend profile without switching the chat.</summary>
    private static void CheckDetailHeader(MainWindowViewModel shell, MemberViewModel friend, string? output)
    {
        shell.SelectedGroup = shell.Groups.Single(group => group.IsDirect && group.DirectAgentId == friend.AgentId);
        var shown = shell.SelectedGroup;
        var railDetails = new GroupRailDetails { DataContext = shell };
        var railWindow = Show(railDetails, 300, 520, "HarnessHub synthetic friend info action");
        try
        {
            Drain();
            var info = Descendants<Button>(railDetails).Single(button => AutomationProperties.GetName(button) == "查看好友信息");
            ((IInvokeProvider)new ButtonAutomationPeer(info).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(ReferenceEquals(shell.DetailMember, friend) && ReferenceEquals(shell.SelectedGroup, shown),
                "the title info action edited the friend or switched the active chat");
            Save(railDetails, output, "rail-friend-info-action.png");
        }
        finally { railWindow.Close(); Drain(); }
        var detail = new MemberDetailView { DataContext = shell };
        var window = Show(detail, 432, 640, "HarnessHub synthetic friend detail edit");
        try
        {
            Drain();
            Assert(detail.FindName("MemberBanner") is null, "friend detail card should no longer draw the top gradient banner");
            Assert(detail.FindName("EditFriendButton") is null && !shell.IsEditFriendOpen,
                "friend details exposed an edit shortcut");
            Save(detail, output, "member-detail.png");

            foreach (var (palette, file) in new[] { ("Dark", "member-detail-dark.png"), ("HighContrast", "member-detail-hc.png") })
            {
                var dict = new ResourceDictionary { Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml") };
                Application.Current.Resources.MergedDictionaries.Add(dict);
                Drain();
                Save(detail, output, file);
                Application.Current.Resources.MergedDictionaries.Remove(dict);
                Drain();
            }

            Assert(ReferenceEquals(shell.SelectedGroup, shown), "member details switched the active chat");
        }
        finally { shell.CloseMemberCommand.Execute(null); window.Close(); Drain(); }
    }

    /// <summary>Right-clicking a row that is not selected leaves the selection (and the chat) alone.</summary>
    private static void CheckRightClickKeepsSelection()
    {
        var first = new GroupViewModel("固定选中群", "群聊", Palette, [], new Channel()) { ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid() };
        var second = new GroupViewModel("固定右键群", "群聊", Palette, [], new Channel()) { ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid() };
        var shell = Shell();
        shell.Groups.Add(first);
        shell.Groups.Add(second);
        typeof(MainWindowViewModel).GetField("selectedGroup", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(shell, first);
        var rail = new GroupRail { DataContext = shell, Width = 72 };
        var window = new Window
        {
            Content = rail, SizeToContent = SizeToContent.Width, Height = 520, ShowInTaskbar = false, ShowActivated = false
        };
        window.Show();
        try
        {
            Drain();
            var item = Descendants<ListBoxItem>(rail).First(row => row.IsVisible && row.DataContext is RailEntryViewModel entry && ReferenceEquals(entry.Group, second));
            var press = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right) { RoutedEvent = UIElement.PreviewMouseRightButtonDownEvent };
            item.RaiseEvent(press);
            press.RoutedEvent = UIElement.MouseRightButtonDownEvent;
            item.RaiseEvent(press);
            Drain();
            Assert(press.Handled && !item.IsSelected && ReferenceEquals(shell.SelectedGroup, first),
                "right-click selected the row and switched the chat");
        }
        finally { window.Close(); Drain(); }
    }

    private static (Window, GroupSettingsDialog) OpenManagement(MainWindowViewModel shell, GroupViewModel group)
    {
        shell.OpenGroupSettingsCommand.Execute(group);
        var owner = new Window { Width = 1080, Height = 720, ShowInTaskbar = false, ShowActivated = false, Content = new Grid() };
        owner.Show();
        var popup = new GroupSettingsDialog();
        popup.Open(owner, shell);
        return (owner, popup);
    }

    private static void CheckGroupManagement(MainWindowViewModel shell, GroupViewModel unopened, string? output)
    {
        var friends = Enumerable.Range(1, 10).Select(index => Member($"固定群友{index:00}", index == 3 ? Presence.Working : Presence.Idle, index == 3 ? "正在写测试" : "")).ToArray();
        var group = new GroupViewModel("固定详情群", "群聊", Palette, friends, new Channel()) { ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid() };
        var (window, management) = OpenManagement(shell, group);
        try
        {
            Drain();
            var texts = Visible(management);
            var names = texts.Where(text => text.StartsWith("固定群友", StringComparison.Ordinal)).ToArray();
            Assert(management.NameBox.Text == "固定详情群" && management.MemberCount.Text == "10" && names.Length == 10,
                "group detail window lost its name, count or friend list");
            Save(window, output, "group-management.png");
        }
        finally { window.Close(); Drain(); }
    }

    private static MenuItem VisibleItem(ContextMenu menu, string header) =>
        menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, header) && item.Visibility == Visibility.Visible);

    private static MenuItem? VisibleItemOrNull(ContextMenu menu, string header) =>
        menu.Items.OfType<MenuItem>().FirstOrDefault(item => Equals(item.Header, header) && item.Visibility == Visibility.Visible);

    private static void Invoke(MenuItem item)
    {
        ((IInvokeProvider)new MenuItemAutomationPeer(item).GetPattern(PatternInterface.Invoke)!).Invoke();
        Drain();
    }

    private static void WithMenu(GroupRail rail, RailEntryViewModel entry, Action<ContextMenu> check)
    {
        var menu = (ContextMenu)rail.Resources["RailEntryMenu"];
        var shell = (MainWindowViewModel)rail.DataContext;
        var target = new Button { Content = "固定菜单目标", DataContext = entry, Tag = shell, ContextMenu = menu };
        var window = new Window { Content = target, Width = 280, Height = 140, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            menu.PlacementTarget = target;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
            Drain();
            check(menu);
        }
        finally { menu.IsOpen = false; window.Close(); Drain(); }
    }

    private static void Prepare(MainWindowViewModel shell, GroupViewModel group)
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(() => { shell.PrepareRailTip(group); frame.Continue = false; });
        Dispatcher.PushFrame(frame);
    }

    private static FrameworkElement AvatarHitAreaOf(GroupRail rail, RailEntryViewModel entry) =>
        Descendants<ListBoxItem>(rail).Single(row => ReferenceEquals(row.DataContext, entry));

    private static void RaiseMouse(UIElement element, RoutedEvent routedEvent) =>
        element.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = routedEvent });

    private static Button[] HoverBranchButtons(GroupRail rail) =>
        rail.HoverPopup.Child is DependencyObject root
            ? Descendants<Button>(root).Where(button => button.Name == "HoverBranchButton" && button.IsVisible).ToArray()
            : [];

    private static void HoverOpen(GroupRail rail, RailEntryViewModel entry)
    {
        RaiseMouse(AvatarHitAreaOf(rail, entry), UIElement.MouseEnterEvent);
        WaitFor(() => rail.IsHoverCardOpen && ReferenceEquals(rail.HoverPopup.DataContext, entry));
        Drain();
    }

    private static void Invoke(Button button)
    {
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
        Drain();
    }

    private static void WaitMs(int milliseconds)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < deadline)
        {
            Drain();
            Thread.Sleep(15);
        }
    }

    private sealed class MultiProjectRailHub
    {
        private readonly Dictionary<Guid, ProjectState> projects = [];
        private readonly Dictionary<Guid, int> branchReads = [];
        private readonly DateTimeOffset baseTime = DateTimeOffset.UtcNow;

        public HashSet<Guid> FailNextBranchesRead { get; } = [];
        public Dictionary<Guid, TaskCompletionSource<bool>> HeldBranches { get; } = [];
        public bool ThrowUnsupportedOnBranches { get; set; }
        public int OpenDirectChatCalls { get; private set; }

        public int BranchReadCount(Guid projectId) => branchReads.GetValueOrDefault(projectId);

        public Guid AddGroup(string name, IReadOnlyList<BranchSeed> seeds)
        {
            var id = Guid.NewGuid();
            var teamId = Guid.NewGuid();
            var list = seeds.Select(seed => ToView(id, seed)).ToList();
            projects[id] = new ProjectState(id, teamId, name, ConversationKinds.Group, null, list);
            return id;
        }

        public Guid AddDirect(string name, Guid agentId, IReadOnlyList<BranchSeed> seeds)
        {
            var id = Guid.NewGuid();
            var teamId = Guid.NewGuid();
            var list = seeds.Select(seed => ToView(id, seed)).ToList();
            projects[id] = new ProjectState(id, teamId, name, ConversationKinds.Direct, agentId, list);
            return id;
        }

        public void AddBranch(Guid projectId, BranchSeed seed) =>
            projects[projectId].Branches.Add(ToView(projectId, seed));

        public MainWindowViewModel CreateShell(params MemberViewModel[] friends) =>
            CreateShell(entries: null, friends);

        public MainWindowViewModel CreateShell(MetaEntriesView? entries, params MemberViewModel[] friends)
        {
            var queries = ContextMenuServiceProxy.Make<IQueryService>((method, args) => method.Name switch
            {
                nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new ProjectsResult { Projects = [] }),
                nameof(IQueryService.GetSnapshotAsync) => Task.FromResult(Snapshot((Guid)args![0]!)),
                nameof(IQueryService.GetMessagesAsync) => Task.FromResult(new PageResult<MessageView> { Items = [] }),
                nameof(IQueryService.GetBranchMessagesAsync) => Task.FromResult(new PageResult<MessageView> { Items = [] }),
                nameof(IQueryService.GetConversationBranchesAsync) => ReadBranchesAsync((Guid)args![0]!, (CancellationToken)args[1]!),
                nameof(IQueryService.GetMembersAsync) => Task.FromResult(new MembersResult { Members = [] }),
                _ => throw new NotSupportedException(method.Name)
            });
            var commands = ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name));
            var admin = ContextMenuServiceProxy.Make<IAdminService>((method, args) => method.Name switch
            {
                nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(new ConnectorsResult { Connectors = [] }),
                nameof(IAdminService.GetTeamAgentsAsync) => Task.FromResult(new AgentsResult { Agents = [] }),
                nameof(IAdminService.GetTeamRolesAsync) => Task.FromResult(new TeamRolesResult { Roles = [] }),
                nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult { Teams = [] }),
                nameof(IAdminService.OpenDirectConversationAsync) => OpenDirectUnexpected(),
                nameof(IAdminService.GetBranchSessionsAsync) => Task.FromResult(new BranchSessionListView { ProjectId = (Guid)args![0]!, Items = [], UnsupportedMembershipIds = [] }),
                nameof(IAdminService.GetBranchPermissionSettingsAsync) => Task.FromResult(new BranchPermissionSettingsView
                {
                    BranchId = (Guid)args![1]!, DefaultPermissionMode = "default", Version = 1,
                    FollowerCount = 0, OverrideCount = 0, UnavailableCount = 0, Members = []
                }),
                nameof(IAdminService.SetForegroundBranchesAsync) => Task.CompletedTask,
                _ => throw new NotSupportedException(method.Name)
            });
            var events = ContextMenuServiceProxy.Make<IEventStreamService>((_, args) => EmptyEvents((CancellationToken)args![2]!));
            return CreateShellWithEntries(queries, commands, admin, events, entries, friends);
        }

        private static MainWindowViewModel CreateShellWithEntries(IQueryService queries, ICommandService commands, IAdminService admin,
            IEventStreamService events, MetaEntriesView? entries, MemberViewModel[] friends)
        {
            var shell = new MainWindowViewModel(new Info(), queries, commands, admin, events, new AvatarStore(Path.GetTempPath()), entries: entries);
            var init = shell.InitializeAsync();
            WaitFor(() => init.IsCompleted);
            init.GetAwaiter().GetResult();
            if (friends.Length > 0)
            {
                typeof(MainWindowViewModel).GetField("teamFriends", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(shell, friends);
                typeof(MainWindowViewModel).GetMethod("RebuildRailEntries", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(shell, null);
            }
            return shell;
        }

        private Task<CommandResult<ProjectView>> OpenDirectUnexpected()
        {
            OpenDirectChatCalls++;
            throw new InvalidOperationException("Hovering must not create or open an unrequested direct chat.");
        }

        private ProjectSnapshotView Snapshot(Guid projectId)
        {
            var project = projects[projectId];
            var activeId = project.Branches.FirstOrDefault(b => b.IsActive)?.BranchId ?? project.Branches.FirstOrDefault()?.BranchId;
            return new ProjectSnapshotView
            {
                Project = new ProjectView
                {
                    ProjectId = project.ProjectId, TeamId = project.TeamId, Name = project.Name, ConversationKind = project.Kind,
                    DirectAgentId = project.DirectAgentId, Version = 1, DispatchPaused = false, CreatedAt = baseTime.AddDays(-1),
                    ActiveBranchId = activeId, BranchRevision = 1
                },
                Members = [], RecentMessages = [], Tasks = [], ActiveRuns = [],
                Usage = new UsageSummaryView
                {
                    Scope = UsageScopes.Project, CostByCurrency = [],
                    InputTokens = new UsageMetricSummary { Quality = "unknown", Completeness = "unknown" },
                    OutputTokens = new UsageMetricSummary { Quality = "unknown", Completeness = "unknown" },
                    TotalTokens = new UsageMetricSummary { Quality = "unknown", Completeness = "unknown" }
                },
                EventCursor = 0, GeneratedAt = DateTimeOffset.UtcNow
            };
        }

        private async Task<ConversationBranchesView> ReadBranchesAsync(Guid projectId, CancellationToken cancellationToken)
        {
            branchReads[projectId] = branchReads.GetValueOrDefault(projectId) + 1;
            if (ThrowUnsupportedOnBranches)
                throw new HarnessHubBusinessException(BusinessErrorCodes.UnsupportedCapability, "Conversation branches are unsupported.");
            if (FailNextBranchesRead.Remove(projectId))
                throw new InvalidOperationException("Simulated branch read failure.");
            if (HeldBranches.Remove(projectId, out var gate))
                await gate.Task.WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var project = projects[projectId];
            var activeId = project.Branches.FirstOrDefault(b => b.IsActive)?.BranchId ?? project.Branches.FirstOrDefault()?.BranchId ?? Guid.Empty;
            return new ConversationBranchesView
            {
                ProjectId = project.ProjectId, ActiveBranchId = activeId, BranchRevision = project.Branches.Count,
                Branches = project.Branches.ToArray()
            };
        }

        private static async IAsyncEnumerable<ProjectEventView> EmptyEvents(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }

        private ConversationBranchView ToView(Guid projectId, BranchSeed seed) => new()
        {
            BranchId = seed.BranchId, ProjectId = projectId, Ordinal = seed.Ordinal, Title = seed.Title, TitleIsCustom = true,
            IsActive = seed.Active, MessageCount = 3 * seed.Ordinal, EstimatedTokens = null,
            CreatedAt = baseTime.AddDays(-1), LastActiveAt = baseTime.AddMinutes(-seed.MinutesAgo), Version = 1
        };

        internal sealed record BranchSeed(Guid BranchId, int Ordinal, string Title, bool Active, int MinutesAgo);
        private sealed record ProjectState(Guid ProjectId, Guid TeamId, string Name, string Kind, Guid? DirectAgentId, List<ConversationBranchView> Branches);
    }

    private static string[] Visible(DependencyObject root) =>
        Descendants<TextBlock>(root).Where(block => block.IsVisible && !string.IsNullOrEmpty(block.Text)).Select(block => block.Text).ToArray();

    private static MainWindowViewModel Shell(params MemberViewModel[] friends)
    {
        var shell = new MainWindowViewModel(new Info(),
            ContextMenuServiceProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)), Admin(),
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(Path.GetTempPath()));
        if (friends.Length > 0)
        {
            typeof(MainWindowViewModel).GetField("teamFriends", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(shell, friends);
        }
        return shell;
    }

    private static IAdminService Admin() => ContextMenuServiceProxy.Make<IAdminService>((method, _) => method.Name switch
    {
        nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(new ConnectorsResult { Connectors = [] }),
        nameof(IAdminService.GetTeamRolesAsync) => Task.FromResult(new TeamRolesResult { Roles = [] }),
        nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult { Teams = [] }),
        _ => throw new NotSupportedException(method.Name)
    });

    private static ConversationBranchView Branch(Guid projectId, int ordinal, string title, bool active, int minutesAgo, long? tokens, int running = 0) => new()
    {
        BranchId = Guid.NewGuid(), ProjectId = projectId, Ordinal = ordinal, Title = title, TitleIsCustom = true, IsActive = active,
        MessageCount = 3 * ordinal, EstimatedTokens = tokens, CreatedAt = DateTimeOffset.UtcNow.AddDays(-1),
        LastActiveAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo), Version = 1,
        SessionSummary = new BranchSessionSummaryView { OpenMembers = running, RunningMembers = running, UnsupportedMembers = 0 }
    };

    private static MemberViewModel Member(string name, Presence presence, string status) =>
        new(name, "开发者", Colors.CadetBlue, Colors.SteelBlue, presence, status, []) { AgentId = Guid.NewGuid(), Version = 1, RoleKey = "developer" };

    private static MemberView View(string name, int activeRuns) => new()
    {
        AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid(), Name = name, Role = "developer", Responsibilities = "", Permissions = [],
        Archived = false, Version = 1, ActiveRunCount = activeRuns
    };

    private static void WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Drain();
            Thread.Sleep(10);
        }
        Assert(condition(), "Timed out waiting for synthetic WPF condition.");
    }

    private static Window Show(FrameworkElement view, double width, double height, string title)
    {
        var window = new Window
        {
            Content = view, Width = width, Height = height, ShowInTaskbar = false, ShowActivated = false, Title = title
        };
        window.Show();
        return window;
    }

    private static void Save(FrameworkElement? view, string? directory, string name)
    {
        if (directory is null || view is null) return;
        view.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(view.ActualWidth), (int)Math.Ceiling(view.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, name));
        encoder.Save(stream);
    }

    private static Rect Bounds(FrameworkElement element, Visual ancestor) =>
        element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T value) yield return value;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Info : IApplicationInfoQuery { public ApplicationInfo GetApplicationInfo() => new("Synthetic", "1.0"); }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
