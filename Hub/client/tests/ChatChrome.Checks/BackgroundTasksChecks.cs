using System.Diagnostics;
using System.IO;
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
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Receivers;

/// <summary>
/// Background tasks follow the viewed branch. The member panel lists active subagents
/// inline and the whole turn in the menu. All data is fixed synthetic
/// text ("合成"); window titles say "synthetic". Nothing is read from a real receiver.
/// </summary>
internal static class BackgroundTasksChecks
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    public static void Run(string? screenshots)
    {
        CheckText();
        CheckModel();
        CheckCommandTextScrollbars(screenshots);
        CheckPoller();
        CheckFriendMenus(screenshots);
        CheckTurnSubagents();
        CheckInCardPanel(screenshots);
        CheckEmptyAndStates(screenshots);
        CheckSubagentHistory(screenshots);
        CheckOperationFilesAndMessageJump();
        CheckFriendsTileEntryAndSearchReveal();
        CheckLongListVirtualizationAndTimings();
        Console.WriteLine("PASS: background tasks text, counts / filter / in-place refresh, branch-following poller, subagent operation history (5-tuple lazy load, optional Summary/Status/DurationMs/ExitCode + legacy category fallback, in-place detail Popup without close button & blur auto-close, live watched updates, null/[]/404/failure+stale+retry, old Hub unsupported, branch-switch close, command in-place detail Popup), in-card 「全部成员 ↔ 后台任务」 slide-in/slide-back & reduced motion, member theme, filters, search reveal (MainWindow & pop-out ChatWindow, tiles visible/hidden), and long-list virtualization & timings");
    }

    internal static void CheckFriendMenus(string? screenshots)
    {
        using var fixture = Phase1MainWindowFixture.Open(1400, 1150, HarnessHub.Client.Appearance.ThemeChoice.Light, true);
        var group = fixture.Group;
        var tasks = group.Background;
        var alice = fixture.Alice.AgentId!.Value;
        var bob = fixture.Bob.AgentId!.Value;
        var views = tasks.Items.Select(item => item.Row.Source).ToList();
        var helper = views.Single(view => view.Task.Id == "bg-alice-sub1");
        var command = views.Single(view => view.Task.Id == "bg-alice-cmd1");
        views.Add(helper with { Task = helper.Task with { Id = "helper-2", Title = "布局检查" } });
        views.Add(command with { Task = command.Task with { Id = "command-2", Title = "构建检查", Status = "completed" } });
        // Same task id on another friend's receiver.
        views.Add(command with { AgentId = bob, AgentName = fixture.Bob.Name, MembershipId = Guid.NewGuid(),
            SessionKey = "bob", Task = command.Task with { Title = "另一位好友的命令" } });
        void Apply() => tasks.Apply(views.ToArray(), views.Select(view => BackgroundTaskRow.Create(view, null, Now)).ToArray());
        Apply();
        group.RefreshChatStream();
        Drain();
        var chat = fixture.ChatView;
        var memberPanel = chat.MemberPanel!;
        var panel = (BackgroundTasksPanelView)memberPanel.FindName("BackgroundTasksView");
        var list = (ListBox)panel.FindName("TaskList");
        if (!memberPanel.IsVisible) Invoke((Button)chat.FindName("MembersAndTasksButton"));
        WaitFor(() => memberPanel.IsVisible);
        var bubble = Descendants<FriendActivityBubbleView>(memberPanel)
            .Single(view => view.DataContext is FriendActivityBubbleViewModel { IsHistoricalSnapshot: false } model && model.AgentId == alice);

        Assert(bubble.FindName("BackgroundTasksCountButton") is null, "member offered all background tasks");
        const string buttonName = "SubagentsCountButton";
        {
            var button = (Button)bubble.FindName(buttonName);
            Invoke(button);
            Drain();
            var menu = PresentationSource.CurrentSources.OfType<PresentationSource>()
                .Where(source => source.RootVisual is not null)
                .SelectMany(source => Descendants<ContextMenu>(source.RootVisual!))
                .Single(m => m.IsOpen && m.PlacementTarget == button);
            var entries = menu.Items.OfType<MenuItem>().ToArray();
            Assert(entries.Length == 2 && entries.All(entry => entry.Header is BackgroundTaskItemViewModel { IsSubagent: true }),
                "member menu should contain only the two live subagents");
            foreach (var entry in entries)
            {
                var task = (BackgroundTaskItemViewModel)entry.Header;
                var labels = Descendants<TextBlock>(entry).Where(label => label.IsVisible).ToList();
                var status = labels.Single(label => label.Name == "PillText");
                var title = labels.Single(label => label.Text == task.Title);
                Assert(status.Text == task.StatusText && status.TranslatePoint(default, entry).X < title.TranslatePoint(default, entry).X,
                    "status badge must precede the task name");
            }
            if (screenshots is not null) Pause(250);
            Phase1MainWindowFixture.SaveElement(menu, screenshots, buttonName + ".png");
            // Picking a subagent from the member badge menu opens the in-place detail Popup anchored to SubagentsCountButton (no close button, auto-closes on blur).
            var pickedTask = (BackgroundTaskItemViewModel)entries[0].Header;
            entries[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;
            WaitFor(() => memberPanel.TaskDetailPopup.IsOpen && ReferenceEquals(memberPanel.TaskDetailPopup.Item, pickedTask));
            Assert(SubagentActivityWindow.OpenCount == 0
                && ReferenceEquals(memberPanel.TaskDetailPopup.AnchorElement, button)
                && memberPanel.TaskDetailPopup.SubagentContent is { } pickedView
                && pickedView.FindName("DetailClose") is null
                && pickedView.FindName("DetailMinimize") is null,
                "picking a subagent from the member badge menu did not open an in-place detail Popup without close chrome");
            button.Focus();
            WaitFor(() => !memberPanel.TaskDetailPopup.IsOpen);
            memberPanel.ShowBackgroundTasks(agentId: alice, animate: false);
            WaitFor(() => memberPanel.IsShowingBackgroundTasks && panel.IsVisible);
            Assert(list.Items.Count == 5 && list.Items.Cast<BackgroundTaskItemViewModel>().All(item => item.Owner.AgentId == alice)
                && tasks.Items.Count == 6 && tasks.Visible.Count == 6, "friend scope leaked or filtered the conversation");
            Assert(((RadioButton)panel.FindName("FilterAll")).Content.ToString()!.Contains('5'), "wrong scoped total");
            Phase1MainWindowFixture.SaveElement(memberPanel, screenshots, "tasks-one-friend.png");
            ((RadioButton)panel.FindName("FilterFinished")).IsChecked = true;
            Drain();
            Assert(list.Items.Count == 1 && tasks.ShowsAll, "scoped status segment leaked into other windows");
            Invoke((Button)panel.FindName("BackButton"));
            Drain();
            memberPanel.ShowBackgroundTasks(animate: false);
            Drain();
            Assert(list.Items.Count == 6 && list.Items.Cast<BackgroundTaskItemViewModel>().Any(item => item.Owner.AgentId == bob),
                "members entry did not restore all friends");
            list.ScrollIntoView(list.Items[list.Items.Count - 1]);
            Drain();
            Phase1MainWindowFixture.SaveElement(memberPanel, screenshots, "tasks-all-friends.png");
            Invoke((Button)panel.FindName("CloseButton"));
            Drain();
        }
        Invoke((Button)chat.FindName("MembersAndTasksButton"));
        Drain();
        memberPanel.ShowBackgroundTasks(agentId: alice);
        views.RemoveAll(view => view.AgentId == alice);
        Apply();
        Drain();
        Assert(list.Items.Count == 0 && ((FrameworkElement)panel.FindName("EmptyState")).Visibility == Visibility.Visible,
            "friend list retained removed tasks");
        tasks.Reveal(tasks.Items.Single().Key);
        Drain();
        Assert(list.Items.Count == 1 && list.Items[0] == tasks.Items.Single(), "search reveal retained the previous friend scope");
        Console.WriteLine("PASS: live subagent menu, status before name, local counts, removal and search reveal");
    }

    internal static void CheckTurnSubagents()
    {
        var owner = Friend("合成成员");
        var group = new GroupViewModel("合成子代理", "", [Colors.Teal], [owner], new Channel()) { ProjectId = Guid.NewGuid() };
        var background = group.Background;
        background.SetAvailable(true);
        background.ConfigureHistory(true, (key, _) => Task.FromResult(new BackgroundTaskHistoryView
        {
            Operations = [new ReceiverBackgroundTaskOperation { Id = key.TaskId, Tool = "read_file", At = Now }]
        }));
        void StartTurn(string action, DateTimeOffset started)
        {
            owner.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
                ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = action, StartedAt = started },
                ReportedAt = Now, ExpiresAt = Now.AddMinutes(5)
            }, true, Now));
            group.Thinking.Update(group.Members);
            group.RefreshChatStream();
            Drain();
        }
        void Apply(params BackgroundTaskView[] page)
        {
            background.Apply(page, Rows(page, owner));
            Drain();
        }
        StartTurn("first", Now.AddMinutes(-4));
        var first = Make(owner, Guid.Empty, "one", "subagent", "running", true, "合成一");
        var second = Make(owner, Guid.Empty, "two", "subagent", "running", true, "合成二");
        var done = first with { Task = first.Task with { Status = "completed", EndedAt = Now } };
        var failed = second with { Task = second.Task with { Status = "failed", EndedAt = Now } };
        group.DefaultTurnAnchorResolver.SetBackgroundTaskAttribution(null, first.MembershipId, first.SessionKey,
            first.Task.Id, first.AgentId, "first", null, null);
        Apply(first, second);
        var (window, panel) = Show(group, 420, 480, "Synthetic turn subagents");
        try
        {
            var row = group.Activity.AllRows.Single();
            var activity = row.LiveActivity!;
            var metrics = Descendants<FriendActivityBubbleView>(panel).Single(view => view.DataContext == activity);
            var badge = (Button)metrics.FindName("SubagentsCountButton");
            var inline = (ItemsControl)metrics.FindName("SubagentInlineList");
            var section = (Border)metrics.FindName("SubagentInlineSection");
            void CheckRunning(params string[] running)
            {
                Assert(row.LiveActivity == activity && row.IsWorking && badge.IsVisible && badge.IsEnabled
                    && activity.RealSubagentCount == 2 && Descendants<TextBlock>(badge).Any(t => t.Text == "2")
                    && inline.Items.Cast<BackgroundTaskItemViewModel>().Select(t => t.Key.TaskId).SequenceEqual(running)
                    && section.IsVisible == (running.Length > 0), $"subagent count or active list mismatch for {running.Length} running");
            }
            CheckRunning("one", "two");
            Apply(first);
            CheckRunning("one");
            Apply(first, second);
            CheckRunning("one", "two");
            Apply(done, second);
            CheckRunning("two");
            Apply(done, failed);
            CheckRunning();
            Apply(failed);
            CheckRunning();
            Apply();
            group.RefreshChatStream();
            Drain();
            CheckRunning();
            Assert(background.Items.Count == 0, "turn history leaked into the background page");
            StartTurn("first", Now.AddSeconds(-30)); // New native attempt, same logical action.
            CheckRunning();

            ContextMenu OpenMenu()
            {
                Invoke(badge);
                Drain();
                return PresentationSource.CurrentSources.OfType<PresentationSource>()
                    .Where(source => source.RootVisual != null)
                    .SelectMany(source => Descendants<ContextMenu>(source.RootVisual!))
                    .Single(menu => menu.IsOpen && menu.PlacementTarget == badge);
            }
            var menu = OpenMenu();
            var entries = menu.Items.Cast<MenuItem>().ToArray();
            Assert(entries.Length == 2 && entries.Select(item => ((BackgroundTaskItemViewModel)item.Header).StatusKey)
                .Order().SequenceEqual(["completed", "failed"]), "badge lost a finished subagent after a missing page");
            var finished = entries.Single(item => ((BackgroundTaskItemViewModel)item.Header).Key.TaskId == "one");
            finished.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;
            WaitFor(() => panel.TaskDetailPopup is { IsOpen: true, SubagentContent: not null,
                Item: { Key.TaskId: "one", HistoryState: BackgroundTaskHistoryState.Loaded, Operations.Count: 1 } });
            panel.CloseTaskDetailPopup(false);
            Drain();

            // The page can return with new instances while the menu is open.
            menu = OpenMenu();
            var entry = menu.Items.Cast<MenuItem>().Single(item => ((BackgroundTaskItemViewModel)item.Header).Key.TaskId == "two");
            var cancelled = second with { Task = second.Task with { Status = "cancelled", EndedAt = Now } };
            Apply(done, cancelled);
            CheckRunning();
            entry.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;
            WaitFor(() => panel.TaskDetailPopup.Item == background.Items[1] && panel.TaskDetailPopup.Item.StatusKey == "cancelled");
            panel.CloseTaskDetailPopup(false);

            // Late ownership overrides provisional unassigned running work, even on an empty page.
            Apply();
            group.DefaultTurnAnchorResolver.SetBackgroundTaskAttribution(null, second.MembershipId, second.SessionKey,
                second.Task.Id, second.AgentId, "earlier", null, null);
            group.RefreshChatStream();
            Drain();
            Assert(activity.SubagentTasks is [{ Key.TaskId: "one" }] && badge.IsVisible, "late attribution kept a different turn's task");
            Invoke(badge);
            WaitFor(() => panel.TaskDetailPopup.Item?.Key.TaskId == "one");
            panel.CloseTaskDetailPopup(false);
            var oldRunning = first with { Task = first.Task with { Id = "old-running" } };
            Apply(done, cancelled, oldRunning);
            StartTurn("next", Now.AddSeconds(-5));
            Assert(row.LiveActivity is { ActionId: "next", RealSubagentCount: 0, SubagentItems.Count: 0 },
                "next turn inherited earlier subagents");
            var next = first with { Task = first.Task with { Id = "three", StartedAt = Now } };
            Apply(done, cancelled, oldRunning, next);
            Assert(row.LiveActivity!.SubagentTasks is [{ Key.TaskId: "three" }] && row.LiveActivity.SubagentItems.Count == 1,
                "next turn did not count only its own subagent");
            Console.WriteLine("PASS: turn subagent count, running-only list, partial/empty refresh, menu history, late ownership and next turn");
        }
        finally
        {
            window.Close();
        }
    }

    private static void CheckCommandTextScrollbars(string? screenshots)
    {
        var owner = Friend("合成滚动条好友");
        var branch = Guid.NewGuid();
        var model = new BackgroundTasksViewModel();
        model.SetAvailable(true);
        // Single-line synthetic content intentionally wider than the window, so a horizontal bar cannot
        // get away with sharing or clipping the only text line. Exercise both command and output viewers.
        var longCommand = "synthetic-command --sample=" + new string('x', 320) + " --end";
        var longOutput = "synthetic-output " + new string('y', 420) + " end";
        var sample = Make(owner, branch, "horizontal-track", "command", "completed", true,
            title: "合成长命令", detail: longCommand, result: longOutput, exit: 0);
        model.Apply([sample], Rows([sample], owner));
        var host = new Window { Width = 400, Height = 300, ShowActivated = false, ShowInTaskbar = false,
            Title = "Synthetic command scrollbar layout" };
        host.Show();
        try
        {
            var window = CommandActivityWindow.Open(model, model.Items.Single(), host);
            window.Width = window.MinWidth;
            window.Height = 620;
            window.UpdateLayout();
            Drain();
            var minimize = (Button)window.FindName("DetailMinimize");
            Assert(window.ShowInTaskbar && minimize.IsVisible, "command details are not independently minimizable");
            SystemCommands.MinimizeWindowCommand.Execute(null, minimize);
            Assert(window.WindowState == WindowState.Minimized
                && ReferenceEquals(CommandActivityWindow.Open(model, model.Items.Single(), host), window)
                && window.WindowState == WindowState.Normal, "re-opening a minimized command detail did not restore it");
            Drain();
            var second = new Window { ShowActivated = false, ShowInTaskbar = false, Width = 400, Height = 300 };
            second.Show();
            try
            {
                Assert(CommandActivityWindow.Open(model, model.Items.Single(), second) == window && window.Owner == second,
                    "reopening a command from another window must update its owner");
                CommandActivityWindow.Open(model, model.Items.Single(), host);
            }
            finally { second.Close(); }
            Assert(window.IsVisible && window.Owner == host, "a former command owner closed the reused window");
            var command = (ScrollViewer)window.FindName("CommandTextViewer");
            var output = (ScrollViewer)window.FindName("CommandOutputViewer");
            WaitFor(() => command.ScrollableWidth > 0 && output.ScrollableWidth > 0);
            var commandBar = VerifyTrack(command, longCommand);
            var outputBar = VerifyTrack(output, longOutput);

            // A real scroll must move the content and report the offset to the template's scrollbar.
            command.ScrollToRightEnd();
            output.ScrollToRightEnd();
            WaitFor(() => command.HorizontalOffset >= command.ScrollableWidth - 0.5
                && output.HorizontalOffset >= output.ScrollableWidth - 0.5
                && Math.Abs(commandBar.Value - command.HorizontalOffset) < 0.5
                && Math.Abs(outputBar.Value - output.HorizontalOffset) < 0.5);
            Assert(command.HorizontalOffset > 0 && output.HorizontalOffset > 0,
                "the separate scrollbar track did not control scrollable content");
            if (screenshots is not null) Save(window.Content as FrameworkElement, screenshots, "background-command-horizontal-scrollbar.png");

            // A short live update should collapse each Auto track row instead of keeping empty chrome.
            var shortSample = sample with
            {
                ReceivedAt = Now.AddSeconds(1),
                Task = sample.Task with { Detail = "short command", Result = "ok", UpdatedAt = Now.AddSeconds(1) }
            };
            model.Apply([shortSample], Rows([shortSample], owner));
            WaitFor(() => ((TextBox)command.Content).Text == "short command" && ((TextBox)output.Content).Text == "ok"
                && commandBar.Visibility == Visibility.Collapsed && outputBar.Visibility == Visibility.Collapsed);
            Assert(((Grid)VisualTreeHelper.GetParent(commandBar)).RowDefinitions[1].ActualHeight <= 0.5
                && ((Grid)VisualTreeHelper.GetParent(outputBar)).RowDefinitions[1].ActualHeight <= 0.5
                && command.HorizontalOffset <= 0.5 && output.HorizontalOffset <= 0.5,
                "short text left an unnecessary horizontal track row or stale scroll offset");
        }
        finally
        {
            CommandActivityWindow.CloseFor(model);
            host.Close();
        }

        static ScrollBar VerifyTrack(ScrollViewer viewer, string expectedText)
        {
            viewer.ApplyTemplate();
            var text = (TextBox)viewer.Content;
            var presenter = (ScrollContentPresenter)viewer.Template.FindName("PART_ScrollContentPresenter", viewer);
            var bar = (ScrollBar)viewer.Template.FindName("PART_HorizontalScrollBar", viewer);
            bar.ApplyTemplate();
            var track = (Track)bar.Template.FindName("PART_Track", bar);
            var textViewportBounds = presenter.TransformToAncestor(viewer).TransformBounds(new Rect(presenter.RenderSize));
            var barBounds = bar.TransformToAncestor(viewer).TransformBounds(new Rect(bar.RenderSize));
            Assert(text.Text == expectedText && text.IsReadOnly && text.TextWrapping == TextWrapping.NoWrap
                && text.LineCount == 1 && viewer.ComputedVerticalScrollBarVisibility == Visibility.Collapsed,
                "a long single-line command/output was wrapped, clipped vertically, or replaced");
            Assert(viewer.ComputedHorizontalScrollBarVisibility == Visibility.Visible && bar.IsVisible
                && bar.Orientation == Orientation.Horizontal && Math.Abs(bar.ActualHeight - 8) < 0.5
                && bar.Opacity > 0 && track.Thumb.ActualHeight > 0 && track.Thumb.ActualWidth > 0
                && Grid.GetRow(presenter) == 0 && Grid.GetRow(bar) == 1
                && textViewportBounds.Height + 0.5 >= text.ActualHeight
                && barBounds.Top >= textViewportBounds.Bottom + 1.5 && barBounds.Bottom <= viewer.ActualHeight + 0.5,
                $"horizontal bar overlaps the actual text viewport (text={textViewportBounds}, bar={barBounds}, height={bar.ActualHeight:0.##})");
            return bar;
        }
    }

    private static void CheckText()
    {
        Assert(BackgroundTaskText.StatusKey("running", live: false) == BackgroundTaskText.Unconfirmed
            && BackgroundTaskText.StatusLabel(BackgroundTaskText.Unconfirmed) == "状态未确认"
            && BackgroundTaskText.StatusKey("running", live: true) == "running" && BackgroundTaskText.StatusKey("weird", true) == "unknown",
            "a last-known running record was shown as running, or an unknown status was invented");
        Assert(BackgroundTaskText.Activity(null) is null && BackgroundTaskText.Activity(0) == "0 次操作" && BackgroundTaskText.Activity(12) == "12 次操作",
            "unknown activity count became 0 or a known 0 was hidden");
        Assert(BackgroundTaskText.OwnerLine("subagent", "合成小岚") == "合成小岚的帮手" && BackgroundTaskText.OwnerLine("command", "合成小岚") == "合成小岚 · 后台命令",
            "ownership line is not explicit");
        Assert(BackgroundTaskText.Title("subagent", null, "说明") == "未命名的帮手" && BackgroundTaskText.Title("command", " ", "dotnet build\n--nologo") == "dotnet build"
            && BackgroundTaskText.Title("other", "合成标题", null) == "合成标题", "title fallbacks are wrong");
        Assert(BackgroundTaskText.Title("subagent", null, null, "/root/synthetic_helper") == "synthetic_helper"
            && BackgroundTaskText.Title("subagent", "合成任务标题", null, "/root/synthetic_helper") == "合成任务标题"
            && BackgroundTaskText.Title("subagent", null, null, "Explore") == "Explore"
            && BackgroundTaskText.Title("subagent", null, null, " ") == "未命名的帮手",
            "native helper names were ignored or replaced a reported title");
        Assert(BackgroundTaskText.Clock(TimeSpan.FromSeconds(192)) == "3:12" && BackgroundTaskText.Clock(TimeSpan.FromSeconds(3723)) == "1:02:03",
            "elapsed clock format is wrong");
        Assert(BackgroundTaskText.OperationCategoryLabel("read_file") == "读取"
            && BackgroundTaskText.OperationCategoryLabel("grep_search") == "搜索"
            && BackgroundTaskText.OperationCategoryLabel("run_command") == "命令"
            && BackgroundTaskText.OperationCategoryLabel("commandExecution") == "命令"
            && BackgroundTaskText.OperationCategoryLabel("fileChange") == "编辑"
            && BackgroundTaskText.OperationCategoryLabel("webSearch") == "搜索"
            && BackgroundTaskText.OperationCategoryLabel("imageView") == "读取"
            && BackgroundTaskText.OperationCategoryLabel("edit_file") == "编辑"
            && BackgroundTaskText.OperationCategoryLabel("web_fetch") == "抓取"
            && BackgroundTaskText.OperationCategoryLabel("invoke_subagent") == "帮手"
            && BackgroundTaskText.OperationCategoryLabel("custom_unknown_tool") == "工具",
            "operation category mapping is wrong");
        Assert(BackgroundTaskText.OperationStatusKey(null) is null
            && BackgroundTaskText.OperationStatusLabel(null) is null
            && BackgroundTaskText.OperationDuration(null) is null
            && BackgroundTaskText.OperationExitCode(null) is null
            && BackgroundTaskText.OperationStatusLabel(BackgroundTaskText.OperationStatusKey("failed")) == "失败"
            && BackgroundTaskText.OperationDuration(1500) == "1.5s"
            && BackgroundTaskText.OperationExitCode(2) == "退出码 2",
            "optional operation fields fabricated missing values or formatted present values incorrectly");
    }

    private static void CheckModel()
    {
        var a = Friend("合成小岚");
        var branch = Guid.NewGuid();
        var model = new BackgroundTasksViewModel();
        Assert(model.IsLoading && !model.HasData && !model.HasAny && model.RunningCount == 0 && model.ButtonTip == "后台任务", "fresh model claimed data");
        var items = Sample(a, branch);
        model.Apply(items, Rows(items, a));
        Assert(model.RunningCount == 2 && model.HasRunning && model.RunningBadgeText == "2" && model.ButtonTip == "后台任务（2 个运行中）"
            && model.TotalCount == 5 && model.FinishedCount == 3 && model.UnconfirmedCount == 1, "counts are wrong (a last-known running must not count as running)");
        Assert(model.SummaryText == "2 个运行中 · 3 个已结束（1 个状态未确认）" && model.AllSegmentText == "全部 5" && model.RunningSegmentText == "运行中 2",
            "summary / segment texts are wrong: " + model.SummaryText);
        var unconfirmed = model.Items.Single(item => item.IsUnconfirmed);
        Assert(!unconfirmed.IsLiveRunning && unconfirmed.IsLastKnown && unconfirmed.StatusNote == "状态未确认 · 上次记录为运行中" && unconfirmed.StatusText == "状态未确认",
            "a last-known running row claimed to be running");
        var helper = model.Items.Single(item => item.Key.TaskId == "h1");
        Assert(helper.ElapsedText!.StartsWith("已运行 ", StringComparison.Ordinal) && helper.OwnerLine == "合成小岚的帮手" && helper.HasModel && helper.ActivityText == "12 次操作",
            "running helper lost its elapsed time, owner, model or activity count");
        var namedOnly = items.Single(item => item.Task.Id == "h1") with
        { Task = helper.Row.Source.Task with { Title = null, Detail = null, AgentLabel = "/root/synthetic_named_helper" } };
        var namedRow = Rows([namedOnly], a).Single();
        Assert(namedRow.Title == "synthetic_named_helper" && namedOnly.Task.Title is null,
            "a stored helper without a title did not display its native name, or source history was rewritten");
        Assert(unconfirmed.HasActivityLine && unconfirmed.HasActivityEmpty && unconfirmed.ActivityEmptyText == "接收端未提供任务内活动",
            "a helper with unknown activity lost its explicit empty state");
        var command = model.Items.Single(item => item.Key.TaskId == "c1");
        Assert(command.ActivityText == "42 次操作" && command.LatestActivity == "合成旧命令活动" && command.HasActivityLine && !command.HasActivityEmpty
            && command.ExitCodeText == "退出码 1" && command.IsExitFailure && command.HasResult && command.ElapsedText == "用时 0:41",
            "a command lost available activity, result, exit code or duration");
        var quietCommand = model.Items.Single(item => item.Key.TaskId == "j1");
        Assert(!quietCommand.HasActivityLine && !quietCommand.HasActivityEmpty, "a command without activity showed an empty row");

        model.Filter = BackgroundTaskFilter.Running;
        Assert(model.Visible.Count == 2 && model.Visible.All(item => item.IsLiveRunning) && model.ShowsRunning, "running filter is wrong");
        model.ShowsFinished = true;
        Assert(model.Visible.Count == 3 && model.Visible.All(item => !item.IsLiveRunning), "finished filter is wrong");
        model.ShowsAll = true;
        var before = model.Visible.ToArray();
        helper.IsExpanded = true;
        Assert(model.IsUnchanged(items.Select(item => item with { }).ToArray()), "an equal list was not recognised as unchanged");
        var changed = items.Select(item => item.Task.Id == "h1" ? item with { Task = item.Task with { ActivityCount = 13, LatestActivity = "合成新活动", UpdatedAt = Now.AddSeconds(1) } } : item).ToArray();
        Assert(!model.IsUnchanged(changed), "a changed task was treated as unchanged");
        model.Apply(changed, Rows(changed, a));
        Assert(model.Visible.SequenceEqual(before) && helper.IsExpanded && helper.ActivityText == "13 次操作"
            && helper.LatestActivity == "合成新活动" && helper.UpdatedText.StartsWith("任务更新于", StringComparison.Ordinal),
            "refresh rebuilt cards, lost the expansion, or did not update the task-updated label");
        model.NoteFailure();
        Assert(model.IsStale && model.HasData && model.Visible.Count == 5, "a failed refresh dropped the shown tasks");
        model.Begin("合成会话 2");
        Assert(model.IsLoading && model.Visible.Count == 0 && model.RunningCount == 0 && model.Subtitle == "「合成会话 2」· 只显示这个会话", "branch change kept old cards");
        model.NoteFailure();
        Assert(model.LoadFailed && !model.IsLoading && model.SummaryText == "暂时读不到后台任务", "first failure did not show the calm note");
        model.Apply([], []);
        Assert(model.IsEmpty && !model.HasAny && !model.LoadFailed, "empty list not shown as empty");
        Console.WriteLine("PASS: background model (counts, unconfirmed, filter, in-place refresh, states)");
    }

    /// <summary>Follows the viewed branch, drops late results, skips unchanged lists, reads faster while open, stays silent on failure.</summary>
    private static void CheckPoller()
    {
        var a = Friend("合成轮询");
        var group = new GroupViewModel("合成后台群", "", [Colors.CadetBlue, Colors.SteelBlue], [a], new Channel()) { ProjectId = Guid.NewGuid() };
        var b1 = Guid.NewGuid();
        var b2 = Guid.NewGuid();
        var shown = b1;
        var reads = new List<(Guid? Branch, DateTime At)>();
        var fail = false;
        TaskCompletionSource<BackgroundTaskListView>? hold = null;
        var admin = SearchChecksProxy.Make<IAdminService>((method, args) =>
        {
            if (method.Name != nameof(IAdminService.GetBackgroundTasksAsync)) throw new NotSupportedException(method.Name);
            var branch = (Guid?)args![1];
            lock (reads) reads.Add((branch, DateTime.UtcNow));
            if (fail) throw new InvalidOperationException("synthetic failure");
            if (hold is { } pending && branch == b1) { hold = null; return pending.Task; }
            var items = branch == b1 ? Sample(a, b1) : [Make(a, b2, "b2", "subagent", "completed", true)];
            return System.Threading.Tasks.Task.FromResult(new BackgroundTaskListView { ProjectId = group.ProjectId!.Value, BranchId = branch!.Value, Items = items });
        });
        var never = SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name));
        var gateway = new ServiceGateway(never, SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)), admin,
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)));
        var poller = new BackgroundTaskPoller(gateway, group.ProjectId!.Value, group, Dispatcher.CurrentDispatcher)
        {
            ShownBranch = () => shown,
            BranchTitle = () => shown == b1 ? "合成会话 1" : "合成会话 2"
        };
        group.Background.SetAvailable(true);
        try
        {
            Pause(300);
            Assert(Count(reads) == 0, "a paused (background / not loaded) conversation read background tasks");
            poller.SetPaused(false);
            WaitFor(() => group.Background.HasData);
            Assert(group.Background.TotalCount == 5 && group.Background.RunningCount == 2 && reads.All(read => read.Branch == b1)
                && group.Background.Subtitle.Contains("合成会话 1", StringComparison.Ordinal), "first read did not show the viewed branch");
            var cards = group.Background.Visible.ToArray();
            var rows = cards.Select(card => card.Row).ToArray();
            var count = Count(reads);
            Pause(3300);
            Assert(Count(reads) >= count + 1 && group.Background.Visible.SequenceEqual(cards) && cards.Select(card => card.Row).SequenceEqual(rows),
                "unchanged list was redrawn or polling stopped");

            // Faster while open.
            var viewer = new object();
            group.Background.SetOpen(viewer, true);
            count = Count(reads);
            Pause(3200);
            Assert(Count(reads) >= count + 2, "open flyout did not read about every 1.5 s");
            group.Background.SetOpen(viewer, false);

            // A late result of the previous branch is dropped.
            var late = new TaskCompletionSource<BackgroundTaskListView>(TaskCreationOptions.RunContinuationsAsynchronously);
            hold = late;
            WaitFor(() => hold is null, 5000);
            shown = b2;
            poller.Restart();
            Assert(group.Background.IsLoading && group.Background.Visible.Count == 0 && group.Background.Subtitle.Contains("合成会话 2", StringComparison.Ordinal),
                "branch change kept the old branch's cards");
            late.SetResult(new BackgroundTaskListView { ProjectId = group.ProjectId!.Value, BranchId = b1, Items = Sample(a, b1) });
            WaitFor(() => group.Background.HasData);
            Pause(200);
            Assert(group.Background.TotalCount == 1 && group.Background.Items[0].Key.BranchId == b2 && group.Background.RunningCount == 0,
                "a late result of another branch was shown");

            // Failure: silent, keeps data, slower retries.
            fail = true;
            Pause(3400);
            Assert(group.Background.HasData && group.Background.IsStale && group.Background.TotalCount == 1, "a failed read dropped the last view");
            fail = false;
            group.Background.SetOpen(viewer, true);
            WaitFor(() => !group.Background.IsStale);
            group.Background.SetOpen(viewer, false);

            poller.SetPaused(true);
            Pause(100);
            count = Count(reads);
            Pause(3300);
            Assert(Count(reads) == count, "a paused poller kept reading");
        }
        finally { poller.Dispose(); }
        Assert(!group.Background.IsAvailable && !group.Background.HasData && group.Background.RunningCount == 0, "disposing kept stale cards or availability");
        Console.WriteLine("PASS: background poller (viewed branch only, late drop, unchanged skip, open = faster, silent failure, paused, dispose)");
    }

    private static void CheckInCardPanel(string? screenshots)
    {
        var a = Friend("合成小岚");
        var b = Friend("合成阿澄");
        var branch = Guid.NewGuid();
        var group = new GroupViewModel("合成后台卡", "", [Colors.CadetBlue, Colors.SteelBlue], [a, b], new Channel());
        var model = group.Background;
        model.SetAvailable(true);
        model.SetTitle("合成会话 3");
        var items = Sample(a, branch).Concat([Make(b, branch, "o1", "other", "cancelled", true)]).ToArray();
        model.Apply(items, Rows(items, a, b));
        HarnessHub.Client.Behaviors.Motion.SetUserReduced(true);
        var (window, card) = Show(group, 364, 620, "HarnessHub synthetic background tasks");
        try
        {
            Assert(card.FindName("BackgroundTasksOpenButton") is null && card.FindName("BackgroundTasksBadge") is null,
                "removed all-task entry remained visible");
            card.ShowBackgroundTasks();
            WaitFor(() => card.IsShowingBackgroundTasks && model.IsOpen);
            var panel = (BackgroundTasksPanelView)card.FindName("BackgroundTasksView");
            var list = (ListBox)panel.FindName("TaskList");
            WaitFor(() => Descendants<Button>(list).Any(item => item.Name == "Header"));
            Assert(VirtualizingPanel.GetIsVirtualizing(list) && list.ItemsSource == model.Visible, "task list is not virtualized");
            var headers = Descendants<Button>(list).Where(item => item.Name == "Header").ToArray();
            Save(card, screenshots, "background-flyout.png");
            Assert(headers.Length >= 3 && headers.Length <= 6 && headers.All(header => !string.IsNullOrEmpty(AutomationProperties.GetName(header))), "cards missing or unnamed: " + headers.Length);
            Assert(Keyboard.FocusedElement is Button { Name: "Header" } || Keyboard.FocusedElement is Button { Name: "BackButton" } || Keyboard.FocusedElement is null,
                "opening did not move focus into the background panel");
            var texts = Descendants<TextBlock>(panel).Where(text => text.IsVisible).Select(text => text.Text).ToArray();
            Assert(texts.Contains("后台任务") && texts.Contains("「合成会话 3」· 只显示这个会话") && texts.Contains("状态未确认 · 上次记录为运行中")
                && texts.Contains("合成小岚的帮手") && texts.Any(text => text.StartsWith("已运行 ", StringComparison.Ordinal)),
                "panel header, unconfirmed note, ownership or elapsed text missing");
            AssertInside(panel, list);

            // Command: click opens the in-place detail Popup anchored to the list item (no close button, auto-closes on blur / Esc).
            var command = model.Items.Single(item => item.Key.TaskId == "c1");
            var commandHeader = HeaderOf(list, command);
            Invoke(commandHeader);
            WaitFor(() => BackgroundTaskDetailPopupHost.FindOpen(model, command.Key) is not null);
            Drain();
            var commandPopup = BackgroundTaskDetailPopupHost.FindOpen(model, command.Key)!;
            var commandView = commandPopup.CommandContent!;
            Assert(!command.IsExpanded && !command.SupportsInlineDetails && CommandActivityWindow.OpenCount == 0
                && ReferenceEquals(commandPopup.AnchorElement?.DataContext, command),
                "clicking a command expanded inline, opened a standalone window, or missed list-item anchoring");
            AssertNoCloseChrome(commandView, "command detail popup");
            var commandBoxes = Descendants<TextBox>(commandView).Where(box => box.IsVisible).ToArray();
            Assert(commandBoxes.Length == 2 && commandBoxes.All(box => box.IsReadOnly)
                && commandBoxes[0].Text.Contains("dotnet build", StringComparison.Ordinal)
                && Descendants<TextBlock>(commandView).Any(text => text.IsVisible && text.Text == "较早的输出已省略")
                && Descendants<TextBlock>(commandView).Any(text => text.IsVisible && text.Text == "退出码 1"),
                "command popup detail / result / truncation / exit code missing");
            Assert(Descendants<Button>(commandView).Count(item => item.IsVisible && (AutomationProperties.GetName(item) ?? "").StartsWith("复制", StringComparison.Ordinal)) == 2,
                "command popup copy buttons missing");
            Save(commandView, screenshots, "background-command-popup.png");

            // Focus loss (moving keyboard focus outside the popup) auto-closes the detail Popup.
            var backButton = (Button)panel.FindName("BackButton");
            backButton.Focus();
            WaitFor(() => BackgroundTaskDetailPopupHost.FindOpen(model, command.Key) is null && BackgroundTaskDetailPopupHost.OpenCount == 0);

            // Re-open, then Esc closes cleanly and restores focus to the list item header.
            Invoke(commandHeader);
            WaitFor(() => BackgroundTaskDetailPopupHost.FindOpen(model, command.Key) is not null);
            Escape(commandPopup.CommandContent!);
            Drain();
            Assert(BackgroundTaskDetailPopupHost.FindOpen(model, command.Key) is null && BackgroundTaskDetailPopupHost.OpenCount == 0,
                "Esc did not close the command detail popup");

            // Keyboard: CardHeader shows visible focus border; Down moves to the next card header; Esc returns to 「全部成员」 and restores focus.
            var header = HeaderOf(list, model.Visible[0]);
            header.Focus();
            Drain();
            Assert(header.Template?.FindName("FocusBorder", header) is Border focusBorder
                && focusBorder.BorderBrush is SolidColorBrush focusBrush && focusBrush.Color.A > 0,
                "focused background task CardHeader lacks a visible focus border");
            header.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(header)!, 0, Key.Down) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Drain();
            Assert(Keyboard.FocusedElement is Button { DataContext: var next } && ReferenceEquals(next, model.Visible[1]), "Down did not move to the next card");
            Escape(header);
            WaitFor(() => !card.IsShowingBackgroundTasks && !model.IsOpen
                && Keyboard.FocusedElement is Button { Name: "OverflowWho" });

            // Reveal from a search hit: opens in-card, switches the filter to show it, expands and focuses it.
            model.Filter = BackgroundTaskFilter.Running;
            var done = model.Items.Single(item => item.Key.TaskId == "o1");
            model.Reveal(done.Key);
            WaitFor(() => card.IsShowingBackgroundTasks && done.IsExpanded && Keyboard.FocusedElement is Button { DataContext: var focused } && ReferenceEquals(focused, done));
            Assert(model.ShowsAll && done.IsExpanded && !model.HasPendingReveal, "reveal did not show, expand or focus the task");
            card.ShowMembers(restoreFocus: true, animate: false);
            Drain();

            // Reveal before the branch's first read: waits for the task to arrive (subagent focuses without inline expand).
            model.Begin("合成会话 4");
            var later = Make(a, branch, "late1", "subagent", "running", true);
            model.Reveal(new BackgroundTaskKey(later.MembershipId, later.BranchId, later.SessionKey, later.Task.Id));
            WaitFor(() => card.IsShowingBackgroundTasks);
            Assert(model.HasPendingReveal && model.IsLoading, "pending reveal did not wait for the read");
            model.Apply([later], Rows([later], a));
            WaitFor(() => !model.HasPendingReveal && Keyboard.FocusedElement is Button { DataContext: var focusedLate } && ReferenceEquals(focusedLate, model.Items.Single()));
            Assert(!model.Items.Single().IsExpanded, "subagent reveal should keep inline details collapsed in the list");
            card.ShowMembers(restoreFocus: false, animate: false);
            model.Apply(items, Rows(items, a, b));

            // Narrow card width: nothing overflows sideways.
            window.Width = 280;
            Drain();
            card.ShowBackgroundTasks();
            WaitFor(() => card.IsShowingBackgroundTasks);
            AssertInside(panel, list);
            Save(card, screenshots, "background-flyout-narrow.png");
            card.ShowMembers(restoreFocus: false, animate: false);
            window.Width = 364;
            Drain();

            foreach (var palette in new[] { "Dark", "HighContrast" })
            {
                WithPalette(palette, () =>
                {
                    card.ShowBackgroundTasks();
                    WaitFor(() => card.IsShowingBackgroundTasks);
                    Save(card, screenshots, $"background-flyout-{palette.ToLowerInvariant()}.png");
                    card.ShowMembers(restoreFocus: false, animate: false);
                    Drain();
                }, fluent: palette == "Dark");
            }
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: background in-card panel (UIA, virtualized cards, command window, copy, keyboard, Esc focus, reveal now / later, narrow, dark, high contrast)");
    }

    private static void CheckEmptyAndStates(string? screenshots)
    {
        var group = new GroupViewModel("合成空群", "", [Colors.CadetBlue, Colors.SteelBlue], [], new Channel());
        var model = group.Background;
        model.SetAvailable(true);
        model.SetTitle("合成空会话");
        HarnessHub.Client.Behaviors.Motion.SetUserReduced(true);
        var (window, card) = Show(group, 364, 560, "HarnessHub synthetic background tasks empty");
        try
        {
            card.ShowBackgroundTasks();
            WaitFor(() => card.IsShowingBackgroundTasks);
            var panel = (BackgroundTasksPanelView)card.FindName("BackgroundTasksView");
            Assert(Descendants<TextBlock>(panel).Any(text => text.IsVisible && text.Text == "正在读取这个会话的后台任务…"), "loading state missing");
            model.NoteFailure();
            Drain();
            Assert(Descendants<TextBlock>(panel).Any(text => text.IsVisible && text.Text == "暂时读不到后台任务"), "failed state missing");
            model.Apply([], []);
            Drain();
            var visible = Descendants<TextBlock>(panel).Where(text => text.IsVisible).Select(text => text.Text).ToArray();
            Assert(visible.Contains("这个会话还没有后台任务") && visible.Contains("好友派出帮手或把命令放到后台运行时，会出现在这里。"), "empty state missing");
            Save(card, screenshots, "background-flyout-empty.png");
            Escape(panel);
            WaitFor(() => !card.IsShowingBackgroundTasks);
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// 2026-11-24: subagent operation history via GetBackgroundTaskHistoryAsync —
    /// 5-tuple lazy load on expand, cache on collapse/re-expand, in-place growth on running change &amp; finish,
    /// null (未上报) vs [] (已上报为空) vs 404 vs failure+stale+retry, old Hub meta=false (no RPC),
    /// branch-switch stale-response drop, command cards untouched, and list polling never issues per-task history RPCs.
    /// </summary>
    private static void CheckSubagentHistory(string? screenshots)
    {
        var a = Friend("合成历史");
        var projectId = Guid.NewGuid();
        var group = new GroupViewModel("合成历史群", "", [Colors.CadetBlue, Colors.SteelBlue], [a], new Channel()) { ProjectId = projectId };
        var b1 = Guid.NewGuid();
        var b2 = Guid.NewGuid();
        var shown = b1;

        var runningTask = Make(a, b1, "h-run", "subagent", "running", true, title: "合成运行帮手", activity: 2, latest: "grep_search");
        var nullTask = Make(a, b1, "h-null", "subagent", "completed", true, title: "合成未上报帮手");
        var emptyTask = Make(a, b1, "h-empty", "subagent", "completed", true, title: "合成空操作帮手");
        var failTask = Make(a, b1, "h-fail", "subagent", "completed", true, title: "合成失败帮手");
        var notFoundTask = Make(a, b1, "h-404", "subagent", "completed", true, title: "合成缺失帮手");
        var cmdTask = Make(a, b1, "c-cmd", "command", "completed", true, detail: "dotnet test", result: "ok", exit: 0);
        var b2Task = Make(a, b2, "h-b2", "subagent", "completed", true, title: "合成二分支帮手");
        BackgroundTaskView[] b2Items = [b2Task];

        BackgroundTaskView[] currentItems = [runningTask, nullTask, emptyTask, failTask, notFoundTask, cmdTask];
        var op1 = new ReceiverBackgroundTaskOperation { Id = "op1", Tool = "read_file", At = Now.AddSeconds(-40) };
        var op2 = new ReceiverBackgroundTaskOperation { Id = "op2", Tool = "grep_search", At = Now.AddSeconds(-25) };
        var op3 = new ReceiverBackgroundTaskOperation { Id = "op3", Tool = "run_command", At = Now.AddSeconds(-10) };
        var op4 = new ReceiverBackgroundTaskOperation { Id = "op4", Tool = "write_file", At = Now.AddSeconds(-2) };

        IReadOnlyList<ReceiverBackgroundTaskOperation>? runningOps = [op1, op2];
        var failRunning = false;
        var failFirst = true;
        TaskCompletionSource<BackgroundTaskHistoryView>? holdHistory = null;
        var calls = new List<(Guid Project, Guid Branch, Guid Membership, string Session, string TaskId)>();

        var admin = SearchChecksProxy.Make<IAdminService>((method, args) =>
        {
            if (method.Name == nameof(IAdminService.GetBackgroundTasksAsync))
            {
                var branch = (Guid?)args![1];
                var items = branch == b1 ? currentItems : b2Items;
                return Task.FromResult(new BackgroundTaskListView { ProjectId = projectId, BranchId = branch!.Value, Items = items });
            }
            if (method.Name == nameof(IAdminService.GetBackgroundTaskHistoryAsync))
            {
                var call = ((Guid)args![0]!, (Guid)args[1]!, (Guid)args[2]!, (string)args[3]!, (string)args[4]!);
                lock (calls) calls.Add(call);
                if (holdHistory is { } held && call.Item5 == "h-run")
                {
                    holdHistory = null;
                    return held.Task;
                }
                return call.Item5 switch
                {
                    "h-run" => failRunning
                        ? Task.FromException<BackgroundTaskHistoryView>(new InvalidOperationException("synthetic refresh fail"))
                        : Task.FromResult(new BackgroundTaskHistoryView { Operations = runningOps }),
                    "h-null" => Task.FromResult(new BackgroundTaskHistoryView { Operations = null }),
                    "h-empty" => Task.FromResult(new BackgroundTaskHistoryView { Operations = [] }),
                    "h-fail" => failFirst
                        ? Task.FromException<BackgroundTaskHistoryView>(new InvalidOperationException("synthetic first fail"))
                        : Task.FromResult(new BackgroundTaskHistoryView { Operations = [op1] }),
                    "h-404" => Task.FromException<BackgroundTaskHistoryView>(new HarnessHubBusinessException(BusinessErrorCodes.NotFound, "Background helper")),
                    "h-b2" => Task.FromResult(new BackgroundTaskHistoryView { Operations = [op4] }),
                    _ => throw new InvalidOperationException("unexpected history call for " + call.Item5)
                };
            }
            throw new NotSupportedException(method.Name);
        });

        var never = SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name));
        var gateway = new ServiceGateway(never,
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            admin,
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, ReceiverBackgroundTaskHistory = true });
        Assert(gateway.SupportsBackgroundTaskHistory, "ServiceGateway did not read ReceiverBackgroundTaskHistory=true");

        var poller = new BackgroundTaskPoller(gateway, projectId, group, Dispatcher.CurrentDispatcher)
        {
            ShownBranch = () => shown,
            BranchTitle = () => shown == b1 ? "合成历史分支 1" : "合成历史分支 2"
        };
        group.Background.SetAvailable(true);
        try
        {
            // 1. Normal list polling never triggers per-task history queries.
            poller.SetPaused(false);
            WaitFor(() => group.Background.HasData && group.Background.TotalCount == 6);
            Pause(150);
            Assert(poller.HistoryReads == 0 && calls.Count == 0,
                $"normal list polling issued per-task history reads ({poller.HistoryReads})");

            // 2. Expanding a command card never queries history and keeps HistorySection hidden.
            var cmd = group.Background.Items.Single(item => item.Key.TaskId == "c-cmd");
            cmd.IsExpanded = true;
            Pause(100);
            Assert(poller.HistoryReads == 0 && !cmd.HasHistorySection,
                "command card queried history or exposed a history section");

            // 3. Open flyout viewer: expanding a running subagent queries exact 5-tuple once; collapse/re-expand hits cache.
            var viewer = new object();
            group.Background.SetOpen(viewer, true);
            var run = group.Background.Items.Single(item => item.Key.TaskId == "h-run");
            run.IsExpanded = true;
            WaitFor(() => run.HistoryState == BackgroundTaskHistoryState.Loaded && run.Operations.Count == 2);
            Assert(poller.HistoryReads == 1 && calls.Single() == (projectId, b1, a.MembershipId!.Value, "s1", "h-run"),
                "history request did not use the exact 5-tuple");
            var firstTwo = run.Operations.ToArray();
            Assert(firstTwo[0].Tool == "read_file" && firstTwo[1].Tool == "grep_search", "operations order/tool mismatch");

            run.IsExpanded = false;
            Drain();
            run.IsExpanded = true;
            Pause(100);
            Assert(poller.HistoryReads == 1 && run.Operations.SequenceEqual(firstTwo),
                "collapsing and re-expanding an unchanged helper re-queried history instead of using cache");

            // 4. Running task activity change while flyout is open refreshes history in place (preserving prefix instances, no duplicates).
            runningOps = [op1, op2, op3];
            var updatedRun = runningTask with
            {
                Task = runningTask.Task with { ActivityCount = 3, LatestActivity = "run_command", UpdatedAt = Now.AddSeconds(2) }
            };
            currentItems = [updatedRun, nullTask, emptyTask, failTask, notFoundTask, cmdTask];
            group.Background.Apply(currentItems, Rows(currentItems, a));
            WaitFor(() => run.Operations.Count == 3);
            Assert(poller.HistoryReads == 2 && ReferenceEquals(run.Operations[0], firstTwo[0]) && ReferenceEquals(run.Operations[1], firstTwo[1])
                && run.Operations[2].Tool == "run_command",
                "running history growth rebuilt prefix items or missed new operation");

            // 4b. While flyout is CLOSED, expanded cards stay IsExpanded but real poller updates ONLY mark dirty (0 history RPCs);
            // re-opening the flyout refreshes the visible expanded dirty card exactly once.
            group.Background.SetOpen(viewer, false);
            var closedOps = new[] { op1, op2, op3, new ReceiverBackgroundTaskOperation { Id = "op-closed", Tool = "edit_file", At = Now.AddSeconds(-5) } };
            runningOps = closedOps;
            var updatedWhileClosed = updatedRun with
            {
                Task = updatedRun.Task with { ActivityCount = 4, LatestActivity = "edit_file", UpdatedAt = Now.AddSeconds(3) }
            };
            currentItems = [updatedWhileClosed, nullTask, emptyTask, failTask, notFoundTask, cmdTask];
            var readsBeforeClosedPoll = poller.Reads;
            var historyReadsBeforeClosed = poller.HistoryReads;
            WaitFor(() => poller.Reads > readsBeforeClosedPoll && run.LatestActivity == "edit_file");
            Pause(150);
            Assert(poller.HistoryReads == historyReadsBeforeClosed && run.IsExpanded && run.Operations.Count == 3,
                $"real poller queried history while flyout was closed (before={historyReadsBeforeClosed}, after={poller.HistoryReads})");

            group.Background.SetOpen(viewer, true);
            WaitFor(() => run.Operations.Count == 4);
            Assert(poller.HistoryReads == historyReadsBeforeClosed + 1 && run.Operations[3].Tool == "edit_file",
                "re-opening flyout did not catch up the visible expanded dirty card once");

            // 4c. In-flight history fetch + newer update arrives + user collapses card before fetch finishes:
            // must NOT fire another background RPC while collapsed, AND must preserve dirty flag so re-expand catches up.
            var inFlight = new TaskCompletionSource<BackgroundTaskHistoryView>(TaskCreationOptions.RunContinuationsAsynchronously);
            holdHistory = inFlight;
            var midFlightUpdate1 = updatedWhileClosed with
            {
                Task = updatedWhileClosed.Task with { ActivityCount = 5, LatestActivity = "mid_1", UpdatedAt = Now.AddSeconds(3.2) }
            };
            currentItems = [midFlightUpdate1, nullTask, emptyTask, failTask, notFoundTask, cmdTask];
            group.Background.Apply(currentItems, Rows(currentItems, a));
            WaitFor(() => holdHistory is null);
            var readsDuringFlight = poller.HistoryReads;
            var opMid2 = new ReceiverBackgroundTaskOperation { Id = "op-mid2", Tool = "list_dir", At = Now.AddSeconds(-3) };
            runningOps = [op1, op2, op3, opMid2];
            var midFlightUpdate2 = midFlightUpdate1 with
            {
                Task = midFlightUpdate1.Task with { ActivityCount = 6, LatestActivity = "list_dir", UpdatedAt = Now.AddSeconds(3.5) }
            };
            currentItems = [midFlightUpdate2, nullTask, emptyTask, failTask, notFoundTask, cmdTask];
            group.Background.Apply(currentItems, Rows(currentItems, a));
            run.IsExpanded = false;
            Drain();
            inFlight.SetResult(new BackgroundTaskHistoryView { Operations = closedOps });
            Pause(120);
            Assert(poller.HistoryReads == readsDuringFlight && run.IsHistoryDirty,
                $"collapsing during an in-flight update dropped dirty state or fired a background RPC (reads={poller.HistoryReads} vs {readsDuringFlight}, dirty={run.IsHistoryDirty})");
            run.IsExpanded = true;
            WaitFor(() => run.Operations.Any(op => op.Tool == "list_dir"));
            Assert(poller.HistoryReads == readsDuringFlight + 1 && !run.IsHistoryDirty,
                "re-expanding after an in-flight update did not fetch the newer operations");

            // 5. Refresh failure keeps cached operations and marks stale; retry clears stale.
            failRunning = true;
            var updatedRun2 = midFlightUpdate2 with
            {
                Task = midFlightUpdate2.Task with { ActivityCount = 7, LatestActivity = "write_file", UpdatedAt = Now.AddSeconds(4) }
            };
            currentItems = [updatedRun2, nullTask, emptyTask, failTask, notFoundTask, cmdTask];
            group.Background.Apply(currentItems, Rows(currentItems, a));
            WaitFor(() => run.IsHistoryStale);
            Assert(run.Operations.Count == 4 && run.CanRetryHistory,
                "failed refresh wiped cached operations or hid retry");

            // Running -> Completed transition triggers one final refresh and clears stale.
            failRunning = false;
            runningOps = [op1, op2, op3, op4];
            var finishedRun = updatedRun2 with
            {
                Task = updatedRun2.Task with { Status = "completed", EndedAt = Now.AddSeconds(6), UpdatedAt = Now.AddSeconds(6) }
            };
            currentItems = [finishedRun, nullTask, emptyTask, failTask, notFoundTask, cmdTask];
            group.Background.Apply(currentItems, Rows(currentItems, a));
            WaitFor(() => !run.IsHistoryStale && run.Operations.Count == 4 && run.Operations[3].Tool == "write_file");
            var readsAfterFinish = poller.HistoryReads;
            run.IsExpanded = false;
            Drain();
            run.IsExpanded = true;
            Pause(80);
            Assert(poller.HistoryReads == readsAfterFinish, "finished helper re-queried history on re-expand");

            // 6. Distinguish null (未上报), [] (已上报为空), 404, and first-load failure + retry;
            // real poller ticks with an unchanged list must NOT auto-retry a failed card or re-query loaded cards.
            var nullItem = group.Background.Items.Single(item => item.Key.TaskId == "h-null");
            nullItem.IsExpanded = true;
            WaitFor(() => nullItem.HistoryState == BackgroundTaskHistoryState.NotReported);
            Assert(nullItem.HistoryMessage == "接入端尚未上报操作历史", "wrong message for Operations == null: " + nullItem.HistoryMessage);

            var emptyItem = group.Background.Items.Single(item => item.Key.TaskId == "h-empty");
            emptyItem.IsExpanded = true;
            WaitFor(() => emptyItem.HistoryState == BackgroundTaskHistoryState.Empty);
            Assert(emptyItem.HistoryMessage == "已上报，暂无操作记录", "wrong message for Operations == []: " + emptyItem.HistoryMessage);

            var notFoundItem = group.Background.Items.Single(item => item.Key.TaskId == "h-404");
            notFoundItem.IsExpanded = true;
            WaitFor(() => notFoundItem.HistoryState == BackgroundTaskHistoryState.NotFound);
            Assert(notFoundItem.HistoryMessage == "未找到该帮手的操作历史" && notFoundItem.CanRetryHistory,
                "wrong 404 state: " + notFoundItem.HistoryMessage);

            var failItem = group.Background.Items.Single(item => item.Key.TaskId == "h-fail");
            failItem.IsExpanded = true;
            WaitFor(() => failItem.HistoryState == BackgroundTaskHistoryState.Failed);
            Assert(failItem.HistoryMessage == "暂时无法读取操作历史" && failItem.CanRetryHistory,
                "wrong failure state: " + failItem.HistoryMessage);

            var listReadsBeforeUnchanged = poller.Reads;
            var historyReadsBeforeUnchanged = poller.HistoryReads;
            WaitFor(() => poller.Reads >= listReadsBeforeUnchanged + 2, 6000);
            Assert(poller.HistoryReads == historyReadsBeforeUnchanged,
                $"unchanged real poller ticks re-queried history or auto-retried failed card (before={historyReadsBeforeUnchanged}, after={poller.HistoryReads})");

            failFirst = false;
            failItem.RetryHistoryCommand.Execute(null);
            WaitFor(() => failItem.HistoryState == BackgroundTaskHistoryState.Loaded && failItem.Operations.Count == 1);
            group.Background.SetOpen(viewer, false);

            // 7. Standalone SubagentActivityWindow: enriched optional fields (Summary/Status/DurationMs/ExitCode),
            // legacy Tool+At-only fallback (human-readable category + raw tool, missing chips collapsed),
            // multi-window side-by-side + re-click activation, live watched updates while list is closed,
            // Esc close, Dark/HighContrast palettes, and command card inline result view untouched.
            var enrichedRunning = new ReceiverBackgroundTaskOperation
            {
                Id = "op-rich-1",
                Tool = "run_command",
                At = Now.AddSeconds(-30),
                Summary = "合成运行定向检查",
                Status = "running"
            };
            var enrichedDone = new ReceiverBackgroundTaskOperation
            {
                Id = "op-rich-1",
                Tool = "run_command",
                At = Now.AddSeconds(-30),
                Summary = "合成运行定向检查",
                Status = "failed",
                DurationMs = 2400,
                ExitCode = 1
            };
            var legacyOnly = new ReceiverBackgroundTaskOperation
            {
                Id = "op-legacy-1",
                Tool = "commandExecution",
                At = Now.AddSeconds(-20)
            };
            var legacyFileChange = new ReceiverBackgroundTaskOperation
            {
                Id = "op-legacy-2",
                Tool = "fileChange",
                At = Now.AddSeconds(-18)
            };
            var legacyWebSearch = new ReceiverBackgroundTaskOperation
            {
                Id = "op-legacy-3",
                Tool = "webSearch",
                At = Now.AddSeconds(-16)
            };
            var legacyImageView = new ReceiverBackgroundTaskOperation
            {
                Id = "op-legacy-4",
                Tool = "imageView",
                At = Now.AddSeconds(-14)
            };
            runningOps = [enrichedRunning, legacyOnly, legacyFileChange, legacyWebSearch, legacyImageView];
            var reopenedRun = finishedRun with
            {
                Task = finishedRun.Task with { Status = "running", EndedAt = null, ActivityCount = 2, LatestActivity = "合成运行定向检查", UpdatedAt = Now.AddSeconds(7) }
            };
            currentItems = [reopenedRun, nullTask, emptyTask, failTask, notFoundTask, cmdTask];
            run.IsExpanded = false;
            group.Background.Apply(currentItems, Rows(currentItems, a));
            Drain();

            HarnessHub.Client.Behaviors.Motion.SetUserReduced(true);
            var (window, card) = Show(group, 380, 660, "HarnessHub synthetic subagent history");
            try
            {
                card.ShowBackgroundTasks(focusFirst: false, animate: false);
                WaitFor(() => card.IsShowingBackgroundTasks);
                var panel = (BackgroundTasksPanelView)card.FindName("BackgroundTasksView");
                var list = (ListBox)panel.FindName("TaskList");
                Drain();

                // Clicking subagent opens in-place detail Popup anchored to the list item (no close button, never expands inline).
                var runHeader = HeaderOf(list, run);
                Invoke(runHeader);
                WaitFor(() => BackgroundTaskDetailPopupHost.FindOpen(group.Background, run.Key) is not null);
                var subPopup = BackgroundTaskDetailPopupHost.FindOpen(group.Background, run.Key)!;
                var subView = subPopup.SubagentContent!;
                WaitFor(() => run.Operations.Count == 5 && run.Operations[0].StatusKey == "running");
                Drain();
                Assert(!run.IsExpanded && SubagentActivityWindow.OpenCount == 0 && BackgroundTaskDetailPopupHost.OpenCount == 1
                    && ReferenceEquals(subPopup.AnchorElement?.DataContext, run),
                    "clicking a subagent expanded inline, opened a standalone window, or missed list-item anchoring");
                AssertNoCloseChrome(subView, "subagent detail popup");

                // Live watched updates refresh same-ID completion in place while the in-place Popup is open.
                Assert(group.Background.IsOpen, "open subagent popup did not keep BackgroundTasksViewModel.IsOpen active");
                var legacyBefore = run.Operations[1];
                runningOps = [enrichedDone, legacyOnly, legacyFileChange, legacyWebSearch, legacyImageView];
                var updatedWhilePopupOpen = reopenedRun with
                {
                    Task = reopenedRun.Task with { ActivityCount = 3, LatestActivity = "合成运行失败", UpdatedAt = Now.AddSeconds(8) }
                };
                currentItems = [updatedWhilePopupOpen, nullTask, emptyTask, failTask, notFoundTask, cmdTask];
                group.Background.Apply(currentItems, Rows(currentItems, a));
                WaitFor(() => run.Operations.Count == 5 && run.Operations[0].StatusKey == "failed" && run.Operations[0].ExitCode == 1,
                    message: () => $"watched={run.IsHistoryWatched} state={run.HistoryState} dirty={run.IsHistoryDirty} inFlight={run.IsHistoryInFlight} count={run.Operations.Count} op0={run.Operations.FirstOrDefault()?.StatusKey}/{run.Operations.FirstOrDefault()?.ExitCode} isOpen={group.Background.IsOpen} reads={poller.HistoryReads}");
                Drain();
                Assert(run.Operations[0].At == enrichedRunning.At && ReferenceEquals(run.Operations[1], legacyBefore),
                    "same-ID update did not preserve first timestamp or rebuilt an unchanged sibling operation");

                // Inspect rendered operation cards inside the in-place subagent popup.
                var opsList = (ItemsControl)subView.FindName("OperationsList");
                opsList.UpdateLayout();
                Drain();
                var opContainers = Enumerable.Range(0, opsList.Items.Count)
                    .Select(i => (DependencyObject)opsList.ItemContainerGenerator.ContainerFromIndex(i))
                    .ToArray();
                Assert(opContainers.Length == 5, "Subagent detail popup did not render 5 operations");

                static string BlockText(TextBlock block) =>
                    !string.IsNullOrEmpty(block.Text)
                        ? block.Text
                        : string.Concat(block.Inlines.OfType<System.Windows.Documents.Run>().Select(run => run.Text));

                var richTexts = Descendants<TextBlock>(opContainers[0]).Where(t => t.IsVisible).Select(BlockText).ToArray();
                Assert(richTexts.Any(t => t.Contains("命令", StringComparison.Ordinal) && t.Contains("合成运行定向检查", StringComparison.Ordinal))
                    && richTexts.Contains("失败") && richTexts.Contains("退出码 1") && richTexts.Contains("2.4s")
                    && richTexts.Contains("run_command"),
                    "enriched operation missed Summary, Status, ExitCode, DurationMs or raw Tool: " + string.Join(" | ", richTexts));

                var expectedLegacy = new (int Index, string Category, string RawTool, DateTimeOffset At)[]
                {
                    (1, "命令", "commandExecution", legacyOnly.At),
                    (2, "编辑", "fileChange", legacyFileChange.At),
                    (3, "搜索", "webSearch", legacyWebSearch.At),
                    (4, "读取", "imageView", legacyImageView.At)
                };
                foreach (var (index, category, rawTool, at) in expectedLegacy)
                {
                    var legacyTexts = Descendants<TextBlock>(opContainers[index]).Where(t => t.IsVisible).Select(BlockText).ToArray();
                    Assert(legacyTexts.Any(t => t == category)
                        && legacyTexts.Contains(rawTool)
                        && legacyTexts.Contains(BackgroundTaskText.OperationTime(at, Now)),
                        $"legacy {rawTool} operation missed category '{category}', raw Tool or local time: " + string.Join(" | ", legacyTexts));
                    Assert(!Descendants<Border>(opContainers[index]).Any(b => b.Name is "StatusChip" or "ExitChip" or "DurationChip" && b.IsVisible),
                        $"legacy {rawTool} Tool+At operation fabricated Status, ExitCode or Duration chips");
                }
                Save(subView, screenshots, "background-subagent-popup.png");

                // Re-clicking the same subagent toggles the in-place popup closed.
                Invoke(runHeader);
                Drain();
                Assert(!card.TaskDetailPopup.IsOpen && BackgroundTaskDetailPopupHost.OpenCount == 0,
                    "re-clicking the same subagent did not toggle the in-place popup closed");

                // Opening a second subagent opens in-place anchored to nullItem with honest NotReported message.
                Invoke(HeaderOf(list, nullItem));
                WaitFor(() => BackgroundTaskDetailPopupHost.FindOpen(group.Background, nullItem.Key) is not null);
                var nullPopup = BackgroundTaskDetailPopupHost.FindOpen(group.Background, nullItem.Key)!;
                Drain();
                Assert(BackgroundTaskDetailPopupHost.OpenCount == 1 && ReferenceEquals(nullPopup.AnchorElement?.DataContext, nullItem),
                    "second subagent did not retarget the in-place popup cleanly");
                var nullTexts = Descendants<TextBlock>(nullPopup.SubagentContent!).Where(t => t.IsVisible).Select(t => t.Text).ToArray();
                Assert(nullTexts.Contains("接入端尚未上报操作历史"),
                    "NotReported subagent popup did not show honest message");

                // Blur (host window deactivation) auto-closes the subagent detail Popup cleanly.
                var otherWindow = new Window { Width = 240, Height = 160, ShowActivated = true, ShowInTaskbar = false, Title = "Synthetic blur trigger" };
                try
                {
                    otherWindow.Show();
                    otherWindow.Activate();
                    WaitFor(() => !card.TaskDetailPopup.IsOpen && BackgroundTaskDetailPopupHost.OpenCount == 0);
                }
                finally
                {
                    otherWindow.Close();
                    window.Activate();
                    Drain();
                }

                // Clicking a command card opens the in-place command detail Popup (no close button, opaque surface, live update).
                cmd.IsExpanded = false;
                Drain();
                Invoke(HeaderOf(list, cmd));
                WaitFor(() => BackgroundTaskDetailPopupHost.FindOpen(group.Background, cmd.Key) is not null);
                var cmdPopup = BackgroundTaskDetailPopupHost.FindOpen(group.Background, cmd.Key)!;
                var cmdView = cmdPopup.CommandContent!;
                Drain();
                Assert(!cmd.IsExpanded && !cmd.SupportsInlineDetails && CommandActivityWindow.OpenCount == 0
                    && BackgroundTaskDetailPopupHost.OpenCount == 1
                    && ReferenceEquals(cmdPopup.AnchorElement?.DataContext, cmd),
                    "command card expanded inline or failed to open its in-place popup");
                AssertNoCloseChrome(cmdView, "command detail popup");
                var readingSurface = Application.Current.FindResource("Brush.Surface.ReadingSolid");
                Assert(cmdView.FindName("DetailSurface") is HarnessHub.Client.Controls.LiquidBorder detailSurface
                    && Equals(detailSurface.Background, readingSurface),
                    "command popup did not use the shared opaque reading surface");
                var cmdTexts = Descendants<TextBlock>(cmdView).Where(t => t.IsVisible).Select(t => t.Text).ToArray();
                var cmdBoxes = Descendants<TextBox>(cmdView).Where(t => t.IsVisible).Select(t => t.Text).ToArray();
                Assert(cmdBoxes.Any(t => t.Contains("dotnet test", StringComparison.Ordinal))
                    && cmdBoxes.Any(t => t.Contains("ok", StringComparison.Ordinal))
                    && cmdTexts.Contains("退出码 0") && cmdTexts.Contains("完成"),
                    "command popup missed command, output, exit code or status: "
                    + string.Join(" | ", cmdTexts.Concat(cmdBoxes)));

                // Command output/status update in place while the detail Popup is open.
                var liveCmd = cmdTask with
                {
                    Task = cmdTask.Task with
                    {
                        Status = "failed",
                        ExitCode = 1,
                        Result = "ok\n合成实时追加输出",
                        EndedAt = Now.AddSeconds(11),
                        UpdatedAt = Now.AddSeconds(12)
                    }
                };
                currentItems = [updatedWhilePopupOpen, nullTask, emptyTask, failTask, notFoundTask, liveCmd];
                group.Background.Apply(currentItems, Rows(currentItems, a));
                WaitFor(() => cmd.Result?.Contains("合成实时追加输出", StringComparison.Ordinal) == true
                    && cmd.StatusKey == "failed" && cmd.ExitCodeText == "退出码 1");
                var cmdTextsAfter = Descendants<TextBlock>(cmdView).Where(t => t.IsVisible).Select(t => t.Text).ToArray();
                Assert(ReferenceEquals(cmdView.Item, cmd)
                    && cmdTextsAfter.Contains("失败") && cmdTextsAfter.Contains("退出码 1")
                    && Descendants<TextBox>(cmdView).Where(t => t.IsVisible).Any(t => t.Text.Contains("合成实时追加输出", StringComparison.Ordinal)),
                    "open command popup did not refresh its output, status or exit code in place");
                Assert(cmdView.FindName("ExitChip") is Border exitChip
                    && Equals(exitChip.Background, Application.Current.FindResource("Brush.DangerSoft")),
                    "failed exit code did not use the shared danger surface");

                // Esc closes the command popup cleanly.
                Escape(cmdView);
                Drain();
                Assert(!card.TaskDetailPopup.IsOpen && BackgroundTaskDetailPopupHost.OpenCount == 0,
                    "Esc did not close command detail popup");

                foreach (var palette in new[] { "Dark", "HighContrast" })
                {
                    WithPalette(palette, () =>
                    {
                        card.ShowBackgroundTasks(focusFirst: false, animate: false);
                        WaitFor(() => card.IsShowingBackgroundTasks);
                        Invoke(HeaderOf(list, cmd));
                        WaitFor(() => BackgroundTaskDetailPopupHost.FindOpen(group.Background, cmd.Key) is not null);
                        var themedView = BackgroundTaskDetailPopupHost.FindOpen(group.Background, cmd.Key)!.CommandContent!;
                        Drain();
                        Save(themedView, screenshots, $"background-command-popup-{palette.ToLowerInvariant()}.png");
                        Escape(themedView);
                        Drain();
                        Assert(!card.TaskDetailPopup.IsOpen, $"Esc did not close command popup under {palette}");
                    }, fluent: palette == "Dark");
                }

                // Switching back to Members with NO popup open: task updates issue 0 extra history RPCs.
                card.ShowMembers(restoreFocus: false, animate: false);
                Drain();
                var readsBeforeUnwatched = poller.HistoryReads;
                var unwatchedUpdate = updatedWhilePopupOpen with
                {
                    Task = updatedWhilePopupOpen.Task with { ActivityCount = 4, LatestActivity = "静默变更", UpdatedAt = Now.AddSeconds(9) }
                };
                currentItems = [unwatchedUpdate, nullTask, emptyTask, failTask, notFoundTask, cmdTask];
                group.Background.Apply(currentItems, Rows(currentItems, a));
                Pause(150);
                Assert(poller.HistoryReads == readsBeforeUnwatched && run.IsHistoryDirty,
                    $"unwatched subagent fired extra history RPCs after its popup closed (before={readsBeforeUnwatched}, after={poller.HistoryReads})");

                // Branch switch (ScopeReset) automatically closes open detail Popup AND drops stale in-flight history!
                card.ShowBackgroundTasks(focusFirst: false, animate: false);
                WaitFor(() => card.IsShowingBackgroundTasks);
                Invoke(HeaderOf(list, nullItem));
                WaitFor(() => BackgroundTaskDetailPopupHost.FindOpen(group.Background, nullItem.Key) is not null);
                var pendingOld = new TaskCompletionSource<BackgroundTaskHistoryView>(TaskCreationOptions.RunContinuationsAsynchronously);
                holdHistory = pendingOld;
                run.MarkHistoryDirty();
                run.IsExpanded = false;
                Drain();
                run.IsExpanded = true;
                WaitFor(() => holdHistory is null);
                shown = b2;
                poller.Restart();
                WaitFor(() => BackgroundTaskDetailPopupHost.OpenCount == 0
                    && SubagentActivityWindow.OpenCount == 0
                    && CommandActivityWindow.OpenCount == 0
                    && group.Background.HasData && group.Background.Items.Count == 1 && group.Background.Items[0].Key.BranchId == b2);
                pendingOld.SetResult(new BackgroundTaskHistoryView { Operations = [op1, op2] });
                Pause(100);
                Assert(group.Background.Items.Single().Key.TaskId == "h-b2" && group.Background.Items.Single().Operations.Count == 0,
                    "stale history response from old branch leaked after branch switch");

                // In-place command popup stale & TaskRemoved lifecycle:
                var b2Cmd = Make(a, b2, "c-b2", "command", "running", true, detail: "echo b2", result: "b2 output");
                b2Items = [b2Task, b2Cmd];
                group.Background.Apply(b2Items, Rows(b2Items, a));
                WaitFor(() => group.Background.Items.Count == 2);
                var b2CmdItem = group.Background.Items.Single(item => item.Key.TaskId == "c-b2");
                Invoke(HeaderOf(list, b2CmdItem));
                WaitFor(() => BackgroundTaskDetailPopupHost.FindOpen(group.Background, b2CmdItem.Key) is not null);
                var b2CmdView = BackgroundTaskDetailPopupHost.FindOpen(group.Background, b2CmdItem.Key)!.CommandContent!;
                Drain();
                var popupStaleBanner = (Border)b2CmdView.FindName("StaleBanner");
                Assert(!b2CmdView.IsSnapshotStale && !popupStaleBanner.IsVisible, "fresh command popup incorrectly started stale");
                group.Background.NoteFailure();
                Drain();
                Assert(b2CmdView.IsSnapshotStale && popupStaleBanner.IsVisible, "failed poll did not mark open command popup stale");
                group.Background.NoteFresh();
                Drain();
                Assert(!b2CmdView.IsSnapshotStale && !popupStaleBanner.IsVisible, "recovered poll did not clear stale command popup state");
                b2Items = [b2Task];
                group.Background.Apply(b2Items, Rows(b2Items, a));
                Assert(BackgroundTaskDetailPopupHost.FindOpen(group.Background, b2CmdItem.Key) is null && BackgroundTaskDetailPopupHost.OpenCount == 0,
                    "removed task left its command detail popup open");

                // Restore b2Cmd and keep standalone CommandActivityWindow lifecycle checks passing too.
                b2Items = [b2Task, b2Cmd];
                group.Background.Apply(b2Items, Rows(b2Items, a));
                WaitFor(() => group.Background.Items.Count == 2);
                b2CmdItem = group.Background.Items.Single(item => item.Key.TaskId == "c-b2");
                var b2CmdWindow = CommandActivityWindow.Open(group.Background, b2CmdItem, null);
                Drain();
                var staleBanner = (Border)b2CmdWindow.FindName("StaleBanner");
                Assert(!b2CmdWindow.IsSnapshotStale && !staleBanner.IsVisible,
                    "fresh command window incorrectly started stale");

                group.Background.NoteFailure();
                Drain();
                Assert(b2CmdWindow.IsSnapshotStale && staleBanner.IsVisible && b2CmdWindow.Item.IsLiveRunning,
                    "failed poll did not mark the open command window as showing a last-known snapshot");
                var staleStatus = (TextBlock)b2CmdWindow.FindName("StaleStatusText");
                var headerStatus = (TextBlock)b2CmdWindow.FindName("HeaderStatusText");
                var liveDot = (Grid)b2CmdWindow.FindName("LiveDot");
                Assert(staleStatus.IsVisible && staleStatus.Text.Contains("上次状态", StringComparison.Ordinal)
                    && !headerStatus.IsVisible && !liveDot.IsVisible,
                    "stale command window kept presenting its running status as live");
                Save(b2CmdWindow.Content as FrameworkElement, screenshots, "background-command-stale.png");

                group.Background.NoteFresh();
                Drain();
                Assert(!b2CmdWindow.IsSnapshotStale && !staleBanner.IsVisible,
                    "recovered poll did not clear the stale command window state");

                b2Items = [b2Task];
                group.Background.Apply(b2Items, Rows(b2Items, a));
                Assert(CommandActivityWindow.FindOpen(group.Background, b2CmdItem.Key) is null && CommandActivityWindow.OpenCount == 0,
                    "a task removed from the snapshot left its command window bound to the old VM");

                b2Items = [b2Task, b2Cmd];
                group.Background.Apply(b2Items, Rows(b2Items, a));
                var b2CmdItem2 = group.Background.Items.Single(item => item.Key.TaskId == "c-b2");
                Assert(!ReferenceEquals(b2CmdItem2, b2CmdItem), "reappeared task reused the removed VM");
                var b2CmdWindow2 = CommandActivityWindow.Open(group.Background, b2CmdItem2, null);
                b2CmdWindow.Close();
                WaitFor(() => !b2CmdWindow.IsVisible);
                Assert(ReferenceEquals(CommandActivityWindow.FindOpen(group.Background, b2CmdItem2.Key), b2CmdWindow2)
                    && CommandActivityWindow.OpenCount == 1,
                    "closing the old window removed the reappeared task's new window mapping");
                b2CmdWindow2.Close();
            }
            finally
            {
                BackgroundTaskDetailPopupHost.CloseFor(group.Background);
                CommandActivityWindow.CloseFor(group.Background);
                window.Close();
            }
        }
        finally { poller.Dispose(); }

        // 9. Old Hub (ReceiverBackgroundTaskHistory = false): no RPC is sent and unsupported state is shown.
        var oldCalls = 0;
        var oldAdmin = SearchChecksProxy.Make<IAdminService>((method, _) =>
        {
            if (method.Name == nameof(IAdminService.GetBackgroundTaskHistoryAsync))
            {
                oldCalls++;
                throw new InvalidOperationException("must not call GetBackgroundTaskHistoryAsync on an old Hub");
            }
            throw new NotSupportedException(method.Name);
        });
        var oldGateway = new ServiceGateway(never,
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            oldAdmin,
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, ReceiverBackgroundTaskHistory = false });
        Assert(!oldGateway.SupportsBackgroundTaskHistory, "old Hub meta should report SupportsBackgroundTaskHistory=false");
        var oldGroup = new GroupViewModel("旧版本群", "", [Colors.CadetBlue, Colors.SteelBlue], [a], new Channel()) { ProjectId = projectId };
        var oldPoller = new BackgroundTaskPoller(oldGateway, projectId, oldGroup, Dispatcher.CurrentDispatcher);
        try
        {
            oldGroup.Background.Apply([nullTask], Rows([nullTask], a));
            var helper = oldGroup.Background.Items.Single();
            helper.IsExpanded = true;
            Pause(80);
            Assert(oldCalls == 0 && oldPoller.HistoryReads == 0
                && helper.HistoryState == BackgroundTaskHistoryState.Unsupported
                && helper.HistoryMessage == "当前 Hub 版本暂不支持查看操作历史",
                $"old Hub sent RPC or showed wrong unsupported state (calls={oldCalls}, state={helper.HistoryState}, msg={helper.HistoryMessage})");
        }
        finally { oldPoller.Dispose(); }

        Console.WriteLine("PASS: subagent operation history (5-tuple lazy load, cache, running in-place growth & finish refresh, null / [] / 404 / failure+stale+retry, old Hub no-RPC unsupported, branch-switch stale drop, command detail window, WPF flyout rendering)");
    }

    private static void CheckOperationFilesAndMessageJump()
    {
        var owner = Friend("合成文件消息");
        var branch = Guid.NewGuid();
        var group = new GroupViewModel("合成文件消息群", "", [Colors.CadetBlue, Colors.SteelBlue], [owner], new Channel());
        var otherGroup = new GroupViewModel("合成其他会话", "", [Colors.Coral, Colors.IndianRed], [owner], new Channel());
        var model = group.Background;
        model.SetAvailable(true);
        model.SetTitle("合成文件消息会话");

        var helperTask = Make(owner, branch, "h-files", "subagent", "running", live: true, title: "合成文件与消息帮手");
        var confirmedMessageId = Guid.NewGuid();
        var failingMessageId = Guid.NewGuid();

        var unconfirmedFilesOp = new ReceiverBackgroundTaskOperation
        {
            Id = "op-file-unconfirmed",
            Tool = "fileChange",
            At = Now.AddSeconds(-30),
            Summary = "合成未确认修改",
            Status = null,
            Files =
            [
                new ReceiverBackgroundTaskOperationFile { Path = "src/TargetA.cs", Kind = "modified" },
                new ReceiverBackgroundTaskOperationFile { Path = "src/TargetB.cs", Kind = "deleted" }
            ]
        };
        var runningTargetOp = new ReceiverBackgroundTaskOperation
        {
            Id = "op-file-live",
            Tool = "fileChange",
            At = Now.AddSeconds(-20),
            Summary = "合成进行中改动",
            Status = "running",
            Files =
            [
                new ReceiverBackgroundTaskOperationFile { Path = "src/Live.cs", Kind = "modified" }
            ]
        };
        var completedFilesAndMsgOp = new ReceiverBackgroundTaskOperation
        {
            Id = "op-file-done",
            Tool = "messages_send",
            At = Now.AddSeconds(-10),
            Summary = "合成已回执与文件汇总",
            Status = "completed",
            DurationMs = 640,
            Files = Enumerable.Range(0, 10).Select(i => i switch
            {
                0 => new ReceiverBackgroundTaskOperationFile { Path = "src/New.cs", Kind = "added", AddedLines = 18 },
                1 => new ReceiverBackgroundTaskOperationFile { Path = "src/Renamed.cs ", PreviousPath = "src/Old.cs ", Kind = "renamed", AddedLines = 4, RemovedLines = 2 },
                2 => new ReceiverBackgroundTaskOperationFile { Path = "src/ReadOnly.cs", Kind = "read" },
                3 => new ReceiverBackgroundTaskOperationFile { Path = "src/Dir", Kind = "list" },
                4 => new ReceiverBackgroundTaskOperationFile { Path = "src/Query.cs", Kind = "search" },
                5 => new ReceiverBackgroundTaskOperationFile { Path = "src/Gone.cs", Kind = "deleted", RemovedLines = 9 },
                _ => new ReceiverBackgroundTaskOperationFile { Path = $"src/Extra{i}.cs", Kind = "modified" }
            }).ToArray(),
            MessageId = confirmedMessageId
        };
        var failingJumpOp = new ReceiverBackgroundTaskOperation
        {
            Id = "op-msg-missing",
            Tool = "messages_send",
            At = Now.AddSeconds(-5),
            Summary = "合成缺失消息回执",
            Status = "completed",
            MessageId = failingMessageId
        };

        IReadOnlyList<ReceiverBackgroundTaskOperation> currentOps =
        [
            unconfirmedFilesOp,
            runningTargetOp,
            completedFilesAndMsgOp,
            failingJumpOp
        ];
        model.ConfigureHistory(true, (_, _) => Task.FromResult(new BackgroundTaskHistoryView { Operations = currentOps }),
            action => Dispatcher.CurrentDispatcher.Invoke(action));
        model.Apply([helperTask], Rows([helperTask], owner));

        var jumped = new List<(GroupViewModel Group, Guid MessageId)>();
        HarnessHub.Client.Behaviors.Motion.SetUserReduced(true);
        var (window, card) = Show(group, 364, 560, "HarnessHub synthetic operation files and message jump");
        card.NavigateToMessage = (targetGroup, messageId, _) =>
        {
            if (!ReferenceEquals(targetGroup, group))
                return Task.FromException(new InvalidOperationException("已切换会话，无法定位原消息"));
            if (messageId == failingMessageId)
                return Task.FromException(new InvalidOperationException("未在当前会话找到原消息"));
            jumped.Add((targetGroup, messageId));
            return Task.CompletedTask;
        };

        try
        {
            card.ShowBackgroundTasks();
            WaitFor(() => card.IsShowingBackgroundTasks);
            var panel = (BackgroundTasksPanelView)card.FindName("BackgroundTasksView");
            var taskList = (ListBox)panel.FindName("TaskList");
            var helper = model.Items.Single();
            Invoke(HeaderOf(taskList, helper));
            WaitFor(() => BackgroundTaskDetailPopupHost.FindOpen(model, helper.Key) is not null && helper.Operations.Count == 4);
            var subView = BackgroundTaskDetailPopupHost.FindOpen(model, helper.Key)!.SubagentContent!;
            Drain();
            AssertNoCloseChrome(subView, "subagent files & jump popup");

            // Verify VM projections: unconfirmed/running use target labels (never "已修改"), completed capped to 8 files,
            // rename formats "PreviousPath → Path", unknown line stats stay null.
            Assert(helper.Operations[0].Files.Count == 2
                && helper.Operations[0].Files[0].KindLabel == "目标 · 修改"
                && helper.Operations[0].Files[1].KindLabel == "目标 · 删除"
                && !helper.Operations[0].HasMessageId
                && helper.Operations[0].Files.All(f => !f.KindLabel.Contains("已修改", StringComparison.Ordinal) && !f.HasLines),
                "unconfirmed operation files used completed wording or invented line stats");
            Assert(helper.Operations[1].Files.Single().KindLabel == "目标 · 修改" && !helper.Operations[1].HasMessageId,
                "running operation file did not stay a target label");
            Assert(helper.Operations[2].Files.Count == 8
                && helper.Operations[2].Files[0].KindLabel == "新增" && helper.Operations[2].Files[0].AddedText == "+18" && !helper.Operations[2].Files[0].HasRemoved
                && helper.Operations[2].Files[1].KindLabel == "重命名" && helper.Operations[2].Files[1].DisplayPath == "src/Old.cs  → src/Renamed.cs "
                && helper.Operations[2].Files[1].AddedText == "+4" && helper.Operations[2].Files[1].RemovedText == "−2"
                && helper.Operations[2].Files[2].KindLabel == "读取" && !helper.Operations[2].Files[2].HasLines
                && helper.Operations[2].Files[3].KindLabel == "列目录"
                && helper.Operations[2].Files[4].KindLabel == "搜索"
                && helper.Operations[2].Files[5].KindLabel == "删除" && helper.Operations[2].Files[5].RemovedText == "−9"
                && helper.Operations[2].MessageId == confirmedMessageId,
                "completed operation files or MessageId did not project accurately");

            // Verify WPF rendering: only operations with MessageId show JumpMessageButton; clicking jumps in-scope, failure shows JumpNoticeText.
            var opsList = (ListBox)subView.FindName("OperationsList");
            opsList.ScrollIntoView(helper.Operations[0]);
            Drain();
            var c0 = (DependencyObject)opsList.ItemContainerGenerator.ContainerFromItem(helper.Operations[0]);
            Assert(Descendants<TextBlock>(c0).Any(t => t.IsVisible && t.Text == "目标 · 修改")
                && !Descendants<Button>(c0).Any(b => b.Name == "JumpMessageButton" && b.IsVisible),
                "unconfirmed op rendered JumpMessageButton or missed target label");

            opsList.ScrollIntoView(helper.Operations[2]);
            Drain();
            var c2 = (DependencyObject)opsList.ItemContainerGenerator.ContainerFromItem(helper.Operations[2]);
            var jumpBtn2 = Descendants<Button>(c2).Single(b => b.Name == "JumpMessageButton");
            Assert(jumpBtn2.IsVisible && Descendants<TextBlock>(c2).Any(t => t.IsVisible && t.Text == "src/Old.cs  → src/Renamed.cs "),
                "confirmed op missed visible JumpMessageButton or rename path");
            Invoke(jumpBtn2);
            WaitFor(() => jumped.Count == 1);
            Assert(ReferenceEquals(jumped[0].Group, group) && jumped[0].MessageId == confirmedMessageId,
                "JumpMessageButton did not navigate to exact (group, messageId)");

            // Failed jump displays inline notice cleanly inside the popup without throwing.
            opsList.ScrollIntoView(helper.Operations[3]);
            Drain();
            var c3 = (DependencyObject)opsList.ItemContainerGenerator.ContainerFromItem(helper.Operations[3]);
            var jumpBtn3 = Descendants<Button>(c3).Single(b => b.Name == "JumpMessageButton");
            var jumpNotice = (TextBlock)subView.FindName("JumpNoticeText");
            Invoke(jumpBtn3);
            WaitFor(() => jumpNotice.IsVisible && jumpNotice.Text.Contains("未在当前会话找到原消息", StringComparison.Ordinal));

            // Same-ID update: runningTargetOp finishes with confirmed file + new MessageId -> updates in place!
            var upgradedLiveOpId = Guid.NewGuid();
            currentOps =
            [
                unconfirmedFilesOp,
                runningTargetOp with
                {
                    Status = "completed",
                    DurationMs = 310,
                    Files = [new ReceiverBackgroundTaskOperationFile { Path = "src/Live.cs", Kind = "modified", AddedLines = 5, RemovedLines = 1 }],
                    MessageId = upgradedLiveOpId
                },
                completedFilesAndMsgOp,
                failingJumpOp
            ];
            var updatedTask = helperTask with
            {
                Task = helperTask.Task with { ActivityCount = 4, LatestActivity = "合成完成", UpdatedAt = Now.AddSeconds(2) }
            };
            model.Apply([updatedTask], Rows([updatedTask], owner));
            WaitFor(() => helper.Operations[1].StatusKey == "completed"
                && helper.Operations[1].Files.Single().KindLabel == "修改"
                && helper.Operations[1].Files.Single().AddedText == "+5"
                && helper.Operations[1].MessageId == upgradedLiveOpId);

            // Conversation-scope guard on ChatView.JumpToMessageAsync rejects jumping for another group.
            var chatView = new ChatView { DataContext = new ScopeHost(group) };
            var scopeRejected = false;
            try
            {
                chatView.JumpToMessageAsync(otherGroup, confirmedMessageId).GetAwaiter().GetResult();
            }
            catch (InvalidOperationException)
            {
                scopeRejected = true;
            }
            Assert(scopeRejected, "ChatView.JumpToMessageAsync did not enforce conversation scope");
        }
        finally
        {
            BackgroundTaskDetailPopupHost.CloseFor(model);
            SubagentActivityWindow.CloseFor(model);
            window.Close();
        }

        Console.WriteLine("PASS: subagent operation Files (target-only wording when unconfirmed, 8-file cap, rename, optional diff stats) & conversation-scoped MessageId jump");
    }

    private sealed class ScopeHost(GroupViewModel selectedGroup) : IChatHost
    {
        public GroupViewModel? SelectedGroup => selectedGroup;
        public bool IsTilesVisible => false;
        public bool ShowsTilesToggle => false;
        public void ToggleTiles() { }
    }

    /// <summary>
    /// 2026-11-24 Exia: 「全部成员 ↔ 后台任务」 in-card slide-in / slide-back transition with reduced-motion support,
    /// member card theme, task filters, subagent standalone window launch, command standalone detail window, and
    /// search-to-background-task reveal (tiles visible -> switches in-card without popup; tiles hidden -> fallback
    /// without forcing tiles visible; pop-out ChatWindow tiles visible &amp; hidden).
    /// </summary>
    private static void CheckFriendsTileEntryAndSearchReveal()
    {
        var dir = Path.Combine(Path.GetTempPath(), "HarnessHub-bg-tile-" + Guid.NewGuid().ToString("N"));
        var friendA = Friend("后台甲");
        var friendB = Friend("后台乙");
        var branchA = Guid.NewGuid();
        var branchB = Guid.NewGuid();
        var groupA = new GroupViewModel("合成后台磁贴群A", "", [Colors.CadetBlue, Colors.SteelBlue], [friendA], new Channel());
        var groupB = new GroupViewModel("合成后台磁贴群B", "", [Colors.Coral, Colors.IndianRed], [friendB], new Channel());
        var itemsA = Sample(friendA, branchA);
        groupA.Background.SetAvailable(true);
        groupA.Background.SetTitle("合成会话 A");
        groupA.Background.Apply(itemsA, Rows(itemsA, friendA));
        var itemsB = new[] { Make(friendB, branchB, "b1", "subagent", "completed", true, title: "合成帮手 B") };
        groupB.Background.SetAvailable(true);
        groupB.Background.SetTitle("合成会话 B");
        groupB.Background.Apply(itemsB, Rows(itemsB, friendB));

        var model = new MainWindowViewModel(
            new AppInfo(),
            SearchChecksProxy.Make<IQueryService>((method, _) => method.Name switch
            {
                nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new HarnessHub.Contracts.Queries.ProjectsResult { Projects = [] }),
                _ => throw new NotSupportedException(method.Name)
            }),
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<IAdminService>((method, _) => method.Name switch
            {
                nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new HarnessHub.Contracts.Admin.TeamsResult { Teams = [] }),
                _ => throw new NotSupportedException(method.Name)
            }),
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(dir));
        model.Settings.IsMaterialEnabled = false;
        model.Settings.IsReducedMotion = true;
        // Start with tiles HIDDEN from frame 0 to prove reveal works even when OverviewPane was never shown yet.
        model.IsRightPanelPreferred = false;

        var main = new HarnessHub.Client.Views.MainWindow(model)
        {
            ShowActivated = true,
            ShowInTaskbar = false,
            Width = 1280,
            Height = 760
        };
        ChatWindow? pop = null;
        try
        {
            main.Show();
            main.Activate();
            Pause(150);
            Drain();
            model.Groups.Add(groupA);
            model.Groups.Add(groupB);
            model.SelectedGroup = groupA;
            Pause(100);
            Drain();

            var mainChat = (ChatView)main.FindName("ChatView");
            var mainOverview = (HarnessHub.Client.Views.Overview.OverviewPanel)main.FindName("OverviewPane");
            var mainFriends = (ActivityOverflowView)mainOverview.FindName("FriendsList");
            var mainBgPanel = (BackgroundTasksPanelView)mainFriends.FindName("BackgroundTasksView");
            var mainMembersHost = (FrameworkElement)mainFriends.FindName("GroupHost");

            Assert(mainChat.FindName("BackgroundTasksSlot") is null,
                "ChatView header still hosts BackgroundTasksSlot after moving it to 「全部成员」 tile");
            Assert(!mainOverview.IsVisible && !mainFriends.IsVisible && mainFriends.CanReveal,
                "MainWindow background viewer did not stay reveal-ready while floating tiles started hidden");

            // 1. Reveal while tiles started hidden on MainWindow: shows member tile first, then switches IN-CARD to 「后台任务」 (no old header popup).
            groupA.Background.Filter = BackgroundTaskFilter.Running;
            var targetA = groupA.Background.Items.Single(item => item.Key.TaskId == "c1");
            groupA.Background.Reveal(targetA.Key);
            WaitFor(() => mainOverview.IsVisible && mainFriends.IsShowingBackgroundTasks && targetA.IsExpanded && !groupA.Background.HasPendingReveal);
            Assert(groupA.Background.ShowsAll && mainFriends.FindName("HiddenBackgroundPopup") is null,
                "hidden-tiles reveal did not show the member tile and switch in-card to background tasks");
            mainFriends.ShowMembers(restoreFocus: false, animate: false);
            Invoke((Button)mainFriends.FindName("OverflowClose"));
            Pause(80);
            Drain();
            Assert(!mainOverview.IsVisible, "could not hide tiles again before conversation switch");

            // 2. Switch conversation while tiles are hidden -> second group's subagent reveal shows member tile and switches in-card.
            model.SelectedGroup = groupB;
            Pause(80);
            Drain();
            var targetB = groupB.Background.Items.Single(item => item.Key.TaskId == "b1");
            groupB.Background.Reveal(targetB.Key);
            WaitFor(() => mainOverview.IsVisible && mainFriends.IsShowingBackgroundTasks && !groupB.Background.HasPendingReveal);
            Assert(!targetB.IsExpanded, "subagent reveal expanded inline details instead of keeping row compact");
            mainFriends.ShowMembers(restoreFocus: false, animate: false);
            Drain();

            // 3. Switch back to groupA (tiles visible) -> in-card 「全部成员 ↔ 后台任务」 switch (reduced motion + animated slide) + standalone window boundaries.
            model.SelectedGroup = groupA;
            Pause(100);
            Drain();
            Invoke((Button)mainChat.FindName("MembersAndTasksButton"));
            Drain();
            Assert(mainOverview.IsVisible && mainFriends.IsShown && mainFriends.FindName("BackgroundTasksOpenButton") is null,
                "member tile should not offer all background tasks");

            // Attach a controlled history loader to verify live same-ID updates when main card switches back to 「全部成员」,
            // conversation-switch window closing, and 0 extra history RPCs when no window and no background page are visible.
            var liveOpAt = Now.AddSeconds(-15);
            IReadOnlyList<ReceiverBackgroundTaskOperation> tileOps =
            [
                new ReceiverBackgroundTaskOperation
                {
                    Id = "op-tile-1",
                    Tool = "run_command",
                    At = liveOpAt,
                    Summary = "合成卡片帮手命令",
                    Status = "running"
                }
            ];
            var tileHistoryCalls = 0;
            groupA.Background.ConfigureHistory(true, (_, _) =>
            {
                tileHistoryCalls++;
                return Task.FromResult(new BackgroundTaskHistoryView { Operations = tileOps });
            }, action => main.Dispatcher.Invoke(action));

            // 3a. Reduced motion: instant in-card switch, no slide animation.
            HarnessHub.Client.Behaviors.Motion.SetUserReduced(true);
            mainFriends.ShowBackgroundTasks();
            Drain();
            Assert(mainFriends.IsShowingBackgroundTasks && !mainFriends.LastTransitionAnimated
                && mainBgPanel.Visibility == Visibility.Visible && mainMembersHost.Visibility == Visibility.Collapsed
                && groupA.Background.IsOpen,
                "reduced-motion in-card switch to background tasks failed");

            // Filter works inside the card.
            var runRadio = (RadioButton)mainBgPanel.FindName("FilterRunning");
            runRadio.IsChecked = true;
            Drain();
            Assert(groupA.Background.ShowsRunning && groupA.Background.Visible.Count == 2,
                "in-card filter did not filter to running tasks");
            ((RadioButton)mainBgPanel.FindName("FilterAll")).IsChecked = true;
            Drain();

            // Command card opens an in-place command detail Popup anchored to the list item; subagent opens its in-place history Popup.
            var mainBgList = (ListBox)mainBgPanel.FindName("TaskList");
            var cmdInCard = groupA.Background.Items.Single(item => item.Key.TaskId == "c1");
            cmdInCard.IsExpanded = false;
            Drain();
            Invoke(HeaderOf(mainBgList, cmdInCard));
            WaitFor(() => BackgroundTaskDetailPopupHost.FindOpen(groupA.Background, cmdInCard.Key) is not null);
            var cmdPopupInCard = BackgroundTaskDetailPopupHost.FindOpen(groupA.Background, cmdInCard.Key)!;
            Drain();
            Assert(!cmdInCard.IsExpanded && !cmdInCard.SupportsInlineDetails
                && SubagentActivityWindow.OpenCount == 0 && CommandActivityWindow.OpenCount == 0
                && BackgroundTaskDetailPopupHost.OpenCount == 1
                && ReferenceEquals(cmdPopupInCard.AnchorElement?.DataContext, cmdInCard),
                "command card expanded inline inside the member card or failed to open its in-place popup");
            AssertNoCloseChrome(cmdPopupInCard.CommandContent!, "tile command popup");

            // Clicking a different command retargets the in-place Popup to the new list item.
            var runningCmd = groupA.Background.Items.Single(item => item.Key.TaskId == "j1");
            Invoke(HeaderOf(mainBgList, runningCmd));
            WaitFor(() => BackgroundTaskDetailPopupHost.FindOpen(groupA.Background, runningCmd.Key) is not null);
            Assert(BackgroundTaskDetailPopupHost.OpenCount == 1
                && ReferenceEquals(BackgroundTaskDetailPopupHost.FindOpen(groupA.Background, runningCmd.Key)!.AnchorElement?.DataContext, runningCmd),
                "clicking a second command did not retarget the in-place popup to that list item");

            var helperInCard = groupA.Background.Items.Single(item => item.Key.TaskId == "h1");
            Invoke(HeaderOf(mainBgList, helperInCard));
            WaitFor(() => BackgroundTaskDetailPopupHost.FindOpen(groupA.Background, helperInCard.Key) is not null
                && helperInCard.Operations.Count == 1 && helperInCard.Operations[0].StatusKey == "running");
            Assert(!helperInCard.IsExpanded && SubagentActivityWindow.OpenCount == 0,
                "subagent card expanded inline or opened a standalone window instead of in-place popup");
            AssertNoCloseChrome(BackgroundTaskDetailPopupHost.FindOpen(groupA.Background, helperInCard.Key)!.SubagentContent!, "tile subagent popup");

            // Live same-ID completion update refreshes the open in-place subagent Popup in place (preserving first At).
            tileOps =
            [
                new ReceiverBackgroundTaskOperation
                {
                    Id = "op-tile-1",
                    Tool = "run_command",
                    At = liveOpAt,
                    Summary = "合成卡片帮手命令",
                    Status = "completed",
                    DurationMs = 1350,
                    ExitCode = 0
                }
            ];
            var itemsAUpdated1 = itemsA.Select(item => item.Task.Id == "h1"
                ? item with { Task = item.Task with { ActivityCount = 13, LatestActivity = "合成命令完成", UpdatedAt = Now.AddSeconds(2) } }
                : item).ToArray();
            groupA.Background.Apply(itemsAUpdated1, Rows(itemsAUpdated1, friendA));
            WaitFor(() => helperInCard.Operations.Count == 1
                && helperInCard.Operations[0].StatusKey == "completed"
                && helperInCard.Operations[0].DurationText == "1.4s"
                && helperInCard.Operations[0].ExitCode == 0);
            Assert(helperInCard.Operations[0].At == liveOpAt,
                "same-ID completion update inside open popup did not preserve first timestamp");

            // Boundary 1: Switching conversation closes open detail Popup so it never leaks to the new conversation.
            model.SelectedGroup = groupB;
            Pause(80);
            Drain();
            Assert(BackgroundTaskDetailPopupHost.OpenCount == 0 && SubagentActivityWindow.OpenCount == 0
                && CommandActivityWindow.OpenCount == 0 && !groupA.Background.IsOpen,
                "switching conversation left the previous conversation's background detail popups open");

            // Boundary 2: Switch back to groupA (on 「全部成员」, 0 open popups, background page hidden) -> 0 extra history RPCs on update!
            model.SelectedGroup = groupA;
            Pause(80);
            Drain();
            Invoke((Button)mainChat.FindName("MembersAndTasksButton"));
            Drain();
            var callsBeforeQuiet = tileHistoryCalls;
            var itemsAUpdated2 = itemsAUpdated1.Select(item => item.Task.Id == "h1"
                ? item with { Task = item.Task with { ActivityCount = 14, LatestActivity = "无窗口静默更新", UpdatedAt = Now.AddSeconds(4) } }
                : item).ToArray();
            groupA.Background.Apply(itemsAUpdated2, Rows(itemsAUpdated2, friendA));
            Pause(100);
            Assert(tileHistoryCalls == callsBeforeQuiet && !groupA.Background.IsOpen && helperInCard.IsHistoryDirty,
                $"history was fetched while no subagent popup and no background page were visible (before={callsBeforeQuiet}, after={tileHistoryCalls})");

            // 3b. Animated slide (when OS animations are enabled): slide-in and slide-back settle cleanly.
            HarnessHub.Client.Behaviors.Motion.SetUserReduced(false);
            if (!HarnessHub.Client.Behaviors.Motion.IsReduced)
            {
                mainFriends.ShowBackgroundTasks();
                Drain();
                Assert(mainFriends.IsShowingBackgroundTasks && mainFriends.LastTransitionAnimated,
                    "slide-in transition did not animate when reduced motion was off");
                // Completion is scheduled after a WPF layout/render pass; fixed wall-clock sleeps race
                // that pass on loaded test hosts. Keep a bounded assertion on the actual final state.
                WaitFor(() => mainBgPanel.Visibility == Visibility.Visible && mainMembersHost.Visibility == Visibility.Collapsed,
                    3000, () => "slide-in animation did not collapse outgoing 「全部成员」 page on completion");

                var backBtn = (Button)mainBgPanel.FindName("BackButton");
                Invoke(backBtn);
                Drain();
                Assert(!mainFriends.IsShowingBackgroundTasks && mainFriends.LastTransitionAnimated,
                    "slide-back transition did not animate when reduced motion was off");
                WaitFor(() => mainMembersHost.Visibility == Visibility.Visible && mainBgPanel.Visibility == Visibility.Collapsed,
                    3000, () => "slide-back animation did not collapse outgoing 「后台任务」 page on completion");
            }
            HarnessHub.Client.Behaviors.Motion.SetUserReduced(true);

            // 3c. Search reveal while tiles are visible switches IN-CARD and resets filter!
            var targetA2 = groupA.Background.Items.Single(item => item.Key.TaskId == "d1");
            groupA.Background.Filter = BackgroundTaskFilter.Running;
            groupA.Background.Reveal(targetA2.Key);
            WaitFor(() => mainFriends.IsShowingBackgroundTasks && groupA.Background.ShowsAll && !groupA.Background.HasPendingReveal);
            mainFriends.ShowMembers(restoreFocus: false, animate: false);
            Drain();

            // 4. Pop-out ChatWindow (both tiles visible AND tiles hidden): active ChatWindow wins Reveal over MainWindow.
            model.PopOutCommand.Execute(groupA);
            Pause(150);
            Drain();
            pop = Application.Current.Windows.OfType<ChatWindow>().Single();
            pop.Activate();
            Pause(100);
            Drain();
            var popChat = (ChatView)pop.FindName("Chat");
            var popOverview = (HarnessHub.Client.Views.Overview.OverviewPanel)pop.FindName("OverviewPane");
            var popFriends = (ActivityOverflowView)popOverview.FindName("FriendsList");
            Invoke((Button)popChat.FindName("MembersAndTasksButton"));
            Drain();
            Assert(popChat.FindName("BackgroundTasksSlot") is null && popFriends.IsShown
                && popFriends.FindName("BackgroundTasksOpenButton") is null, "pop-out retained the all-task entry");

            // 4a. Pop-out with tiles visible -> in-card switch on pop-out, MainWindow stays on 「全部成员」.
            var targetPopVisible = groupA.Background.Items.Single(item => item.Key.TaskId == "c1");
            targetPopVisible.IsExpanded = false;
            groupA.Background.Reveal(targetPopVisible.Key);
            WaitFor(() => popFriends.IsShowingBackgroundTasks && targetPopVisible.IsExpanded && !groupA.Background.HasPendingReveal);
            Assert(!mainFriends.IsShowingBackgroundTasks,
                "active pop-out ChatWindow reveal leaked to MainWindow");
            popFriends.ShowMembers(restoreFocus: false, animate: false);
            Drain();

            // 4b. Pop-out with tiles HIDDEN -> shows pop-out member tile first, then switches in-card to 「后台任务」.
            Invoke((Button)popFriends.FindName("OverflowClose"));
            Pause(100);
            Drain();
            Assert(!popOverview.IsVisible && !popFriends.IsVisible && popFriends.CanReveal,
                "pop-out ChatWindow lost reveal capability when its tiles were hidden");
            var targetPopHidden = groupA.Background.Items.Single(item => item.Key.TaskId == "u1");
            groupA.Background.Reveal(targetPopHidden.Key);
            WaitFor(() => popOverview.IsVisible && popFriends.IsShowingBackgroundTasks && !groupA.Background.HasPendingReveal);
            Assert(!mainFriends.IsShowingBackgroundTasks,
                "hidden-tiles pop-out reveal opened MainWindow instead of pop-out member tile");
            popFriends.ShowMembers(restoreFocus: false, animate: false);

            // Closing pop-out detaches its viewer cleanly so subsequent MainWindow reveal lands back on MainWindow in-card.
            pop.Close();
            pop = null;
            Drain();
            main.Activate();
            Pause(80);
            Drain();
            targetA.IsExpanded = false;
            groupA.Background.Reveal(targetA.Key);
            WaitFor(() => mainFriends.IsShowingBackgroundTasks && targetA.IsExpanded);
            mainFriends.ShowMembers(restoreFocus: false, animate: false);
        }
        finally
        {
            BackgroundTaskDetailPopupHost.CloseFor(groupA.Background);
            BackgroundTaskDetailPopupHost.CloseFor(groupB.Background);
            SubagentActivityWindow.CloseFor(groupA.Background);
            SubagentActivityWindow.CloseFor(groupB.Background);
            CommandActivityWindow.CloseFor(groupA.Background);
            CommandActivityWindow.CloseFor(groupB.Background);
            if (pop is { IsVisible: true }) pop.Close();
            if (main.IsVisible) main.Close();
            model.Shutdown();
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }
        Console.WriteLine("PASS: in-card 「全部成员 ↔ 后台任务」 slide-in/slide-back (reduced motion + animated), filters, command standalone detail window, subagent standalone window, and search reveal (MainWindow & pop-out ChatWindow, tiles visible/hidden)");
    }

    private static void CheckLongListVirtualizationAndTimings()
    {
        const int taskCount = 160;
        const int opCount = 400;
        var owner = Friend("合成长列表");
        var branch = Guid.NewGuid();
        var group = new GroupViewModel("合成长列表群", "", [Colors.CadetBlue, Colors.SteelBlue], [owner], new Channel());
        var model = group.Background;
        model.SetAvailable(true);
        model.SetTitle("合成长列表会话");

        var tasks = new BackgroundTaskView[taskCount];
        for (var i = 0; i < taskCount; i++)
        {
            var isRunning = i < 40;
            var isSubagent = i % 2 == 0;
            tasks[i] = Make(
                owner,
                branch,
                $"long-{i:D3}",
                isSubagent ? "subagent" : "command",
                isRunning ? "running" : (i % 5 == 0 ? "failed" : "completed"),
                live: true,
                title: isSubagent ? $"合成长列表帮手 #{i:D3}" : $"合成长列表命令 #{i:D3}",
                detail: $"dotnet test --filter SyntheticCase{i:D3}",
                model: isSubagent ? "gpt-5.5-codex" : null,
                activity: isSubagent ? i + 1 : null,
                latest: isSubagent ? $"读取 SyntheticFile{i:D3}.cs" : null,
                exit: !isSubagent && !isRunning ? (i % 5 == 0 ? 1 : 0) : null,
                duration: isRunning ? null : 12_000 + i * 250,
                result: isRunning ? null : $"合成结果 #{i:D3}");
        }

        var operations = Enumerable.Range(0, opCount).Select(i => new ReceiverBackgroundTaskOperation
        {
            Id = $"long-op-{i:D4}",
            Tool = (i % 4) switch
            {
                0 => "commandExecution",
                1 => "fileChange",
                2 => "webSearch",
                _ => "read_file"
            },
            At = Now.AddSeconds(-(opCount - i) * 3),
            Summary = i % 5 == 0 ? null : $"合成操作步骤 #{i:D4}：核对模块 {i % 16}",
            Status = i == opCount - 1 ? "running" : (i % 19 == 0 ? "failed" : "completed"),
            DurationMs = i == opCount - 1 ? null : 180 + (i % 9) * 140,
            ExitCode = i % 4 == 0 && i != opCount - 1 ? (i % 19 == 0 ? 1 : 0) : null
        }).ToList();

        model.ConfigureHistory(true, (_, _) => Task.FromResult(new BackgroundTaskHistoryView { Operations = operations.ToArray() }),
            action => Dispatcher.CurrentDispatcher.Invoke(action));
        model.Apply(tasks, Rows(tasks, owner));

        HarnessHub.Client.Behaviors.Motion.SetUserReduced(true);
        var (window, card) = Show(group, 364, 560, "HarnessHub synthetic long background tasks & history");
        SubagentActivityWindow? historyWindow = null;
        try
        {
            var panel = (BackgroundTasksPanelView)card.FindName("BackgroundTasksView");
            var taskList = (ListBox)panel.FindName("TaskList");

            static int RealizedCount(ItemsControl itemsControl) =>
                Enumerable.Range(0, itemsControl.Items.Count)
                    .Count(i => itemsControl.ItemContainerGenerator.ContainerFromIndex(i) is not null);

            static double Median(List<double> values)
            {
                var ordered = values.OrderBy(v => v).ToArray();
                return ordered[ordered.Length / 2];
            }

            // 1. Measure first + warm in-card page switches (「全部成员 ↔ 后台任务」) with 160 tasks.
            var switchTimes = new List<double>();
            for (var round = 0; round < 6; round++)
            {
                var sw = Stopwatch.StartNew();
                card.ShowBackgroundTasks();
                WaitFor(() => card.IsShowingBackgroundTasks && Descendants<Button>(taskList).Any(b => b.Name == "Header"));
                Drain();
                sw.Stop();
                switchTimes.Add(sw.Elapsed.TotalMilliseconds);

                if (round == 0)
                {
                    Assert(VirtualizingPanel.GetIsVirtualizing(taskList)
                        && VirtualizingPanel.GetVirtualizationMode(taskList) == VirtualizationMode.Recycling,
                        "TaskList lost recycling virtualization");
                    var realizedTasks = RealizedCount(taskList);
                    Assert(realizedTasks > 0 && realizedTasks <= 35,
                        $"TaskList realized too many containers for {taskCount} tasks ({realizedTasks})");
                    var collapsedBoxes = Descendants<TextBox>(taskList).Count();
                    Assert(collapsedBoxes == 0,
                        $"collapsed TaskList cards eagerly instantiated {collapsedBoxes} TextBoxes");
                }

                card.ShowMembers(restoreFocus: true, animate: false);
                Drain();
            }

            var firstSwitchMs = switchTimes[0];
            var warmSwitchSamples = switchTimes.Skip(1).ToList();
            var warmSwitchMedianMs = Median(warmSwitchSamples);
            var warmSwitchMaxMs = warmSwitchSamples.Max();

            // 1b. Verify animated slide-in/slide-back still settles cleanly on the 160-task list when OS animations allow it.
            HarnessHub.Client.Behaviors.Motion.SetUserReduced(false);
            if (!HarnessHub.Client.Behaviors.Motion.IsReduced)
            {
                var transitionWatch = Stopwatch.StartNew();
                card.ShowBackgroundTasks();
                Drain();
                Assert(card.IsShowingBackgroundTasks && card.LastTransitionAnimated,
                    "long-list slide-in did not animate when reduced motion was off");
                var membersHost = (FrameworkElement)card.FindName("GroupHost");
                // As with the ordinary in-card animation check, completion follows the loaded/layout pass.
                // This is a bounded final-state check, not a wall-clock performance threshold.
                try
                {
                    WaitFor(() => panel.Visibility == Visibility.Visible && membersHost.Visibility == Visibility.Collapsed
                        && panel.CacheMode is null && membersHost.CacheMode is null,
                        3000, () => "long-list slide-in did not settle or left BitmapCache active");
                }
                finally
                {
                    Console.WriteLine($"DIAG: long-list slide-in observation={transitionWatch.Elapsed.TotalMilliseconds:0.0}ms; panel={panel.Visibility}; members={membersHost.Visibility}; cachesCleared={panel.CacheMode is null && membersHost.CacheMode is null}");
                }

                var backBtn = (Button)panel.FindName("BackButton");
                transitionWatch.Restart();
                Invoke(backBtn);
                Drain();
                Assert(!card.IsShowingBackgroundTasks && card.LastTransitionAnimated,
                    "long-list slide-back did not animate when reduced motion was off");
                try
                {
                    WaitFor(() => membersHost.Visibility == Visibility.Visible && panel.Visibility == Visibility.Collapsed
                        && panel.CacheMode is null && membersHost.CacheMode is null,
                        3000, () => "long-list slide-back did not settle or left BitmapCache active");
                }
                finally
                {
                    Console.WriteLine($"DIAG: long-list slide-back observation={transitionWatch.Elapsed.TotalMilliseconds:0.0}ms; members={membersHost.Visibility}; panel={panel.Visibility}; cachesCleared={panel.CacheMode is null && membersHost.CacheMode is null}");
                }
            }
            HarnessHub.Client.Behaviors.Motion.SetUserReduced(true);

            // 2. Deep search reveal (#141, finished command) switches filter from Running -> All, locates & expands it.
            model.Filter = BackgroundTaskFilter.Running;
            var deepCommand = model.Items.Single(item => item.Key.TaskId == "long-141");
            model.Reveal(deepCommand.Key);
            WaitFor(() => card.IsShowingBackgroundTasks && model.ShowsAll && deepCommand.IsExpanded && !model.HasPendingReveal
                && Keyboard.FocusedElement is Button { DataContext: var focused } && ReferenceEquals(focused, deepCommand));
            var realizedAfterReveal = RealizedCount(taskList);
            Assert(realizedAfterReveal > 0 && realizedAfterReveal <= 40,
                $"deep reveal broke TaskList virtualization ({realizedAfterReveal}/{taskCount})");

            // 3. Measure opening in-place SubagentActivityDetailView Popup with 400 operations + verify true virtualization.
            var longHelper = model.Items.Single(item => item.Key.TaskId == "long-000");
            var openHistorySw = Stopwatch.StartNew();
            Invoke(HeaderOf(taskList, longHelper));
            WaitFor(() => BackgroundTaskDetailPopupHost.FindOpen(model, longHelper.Key) is { SubagentContent: { TimelineScrollViewer.ScrollableHeight: > 0 } }
                && longHelper.Operations.Count == opCount);
            Drain();
            openHistorySw.Stop();
            var openHistoryMs = openHistorySw.Elapsed.TotalMilliseconds;

            var historyView = BackgroundTaskDetailPopupHost.FindOpen(model, longHelper.Key)!.SubagentContent!;
            AssertNoCloseChrome(historyView, "long subagent detail popup");
            var opsList = (ListBox)historyView.FindName("OperationsList");
            var opsScroll = historyView.TimelineScrollViewer!;
            var newActivityBtn = (Button)historyView.FindName("NewActivityButton");
            Assert(VirtualizingPanel.GetIsVirtualizing(opsList)
                && VirtualizingPanel.GetVirtualizationMode(opsList) == VirtualizationMode.Recycling,
                "Subagent detail popup OperationsList is not using Recycling virtualization");
            var realizedOnOpen = RealizedCount(opsList);
            Assert(realizedOnOpen > 0 && realizedOnOpen <= 45,
                $"Subagent detail popup realized too many containers on open ({realizedOnOpen}/{opCount})");
            WaitFor(() => opsScroll.VerticalOffset >= opsScroll.ScrollableHeight - 24);

            // 4. Measure scrolling across 12 offsets (bottom -> top -> mid -> bottom) and confirm virtualization holds.
            var scrollTimes = new List<double>();
            var maxRealizedDuringScroll = realizedOnOpen;
            double[] ratios = [0.0, 0.2, 0.4, 0.6, 0.8, 1.0, 0.75, 0.5, 0.25, 0.0, 0.5, 0.0];
            foreach (var ratio in ratios)
            {
                var sw = Stopwatch.StartNew();
                opsScroll.ScrollToVerticalOffset(opsScroll.ScrollableHeight * ratio);
                Drain();
                sw.Stop();
                scrollTimes.Add(sw.Elapsed.TotalMilliseconds);
                maxRealizedDuringScroll = Math.Max(maxRealizedDuringScroll, RealizedCount(opsList));
            }

            Assert(maxRealizedDuringScroll <= 55,
                $"SubagentActivityWindow container count grew unbounded during scroll ({maxRealizedDuringScroll}/{opCount})");
            var scrollMedianMs = Median(scrollTimes);
            var scrollMaxMs = scrollTimes.Max();

            // 5. While scrolled at top (not following bottom), arriving operations must NOT hijack scroll and must show 「回到最新」.
            WaitFor(() => opsScroll.VerticalOffset <= 2);
            var offsetBeforeAppend = opsScroll.VerticalOffset;
            for (var extra = 0; extra < 3; extra++)
            {
                operations.Add(new ReceiverBackgroundTaskOperation
                {
                    Id = $"long-op-live-{extra}",
                    Tool = "read_file",
                    At = Now.AddSeconds(extra + 1),
                    Summary = $"合成实时追加操作 #{extra}",
                    Status = "completed",
                    DurationMs = 95
                });
            }
            var bumpedTasks = tasks.Select(t => t.Task.Id == "long-000"
                ? t with { Task = t.Task with { ActivityCount = opCount + 3, LatestActivity = "合成实时追加操作 #2", UpdatedAt = Now.AddSeconds(5) } }
                : t).ToArray();
            model.Apply(bumpedTasks, Rows(bumpedTasks, owner));
            WaitFor(() => longHelper.Operations.Count == opCount + 3 && newActivityBtn.IsVisible);
            Drain();
            Assert(Math.Abs(opsScroll.VerticalOffset - offsetBeforeAppend) < 40
                && (newActivityBtn.Content?.ToString() ?? string.Empty).Contains("3 条新活动", StringComparison.Ordinal),
                $"live append while reading history hijacked scroll ({opsScroll.VerticalOffset:0.#} vs {offsetBeforeAppend:0.#}) or missed jump-to-latest pill");

            // Clicking 「回到最新」 jumps cleanly to the bottom and hides the pill.
            Invoke(newActivityBtn);
            WaitFor(() => !newActivityBtn.IsVisible && opsScroll.VerticalOffset >= opsScroll.ScrollableHeight - 24);
            var realizedAtBottom = RealizedCount(opsList);
            Assert(realizedAtBottom > 0 && realizedAtBottom <= 55,
                $"jump-to-latest broke virtualization ({realizedAtBottom}/{opCount + 3})");

            Console.WriteLine(
                $"PASS: long-list virtualization & timings ({taskCount} tasks: realized={realizedAfterReveal}/{taskCount}, 0 collapsed TextBoxes, deep reveal #141; "
                + $"{opCount} ops: realized={realizedOnOpen}..{maxRealizedDuringScroll}/{opCount}, follow-bottom + jump-to-latest; "
                + $"switch first={firstSwitchMs:0.0}ms warm median={warmSwitchMedianMs:0.0}ms max={warmSwitchMaxMs:0.0}ms, "
                + $"open-history={openHistoryMs:0.0}ms, scroll median={scrollMedianMs:0.0}ms max={scrollMaxMs:0.0}ms [synthetic])");
        }
        finally
        {
            BackgroundTaskDetailPopupHost.CloseFor(model);
            historyWindow?.Close();
            SubagentActivityWindow.CloseFor(model);
            window.Close();
        }
    }

    private static void AssertNoCloseChrome(FrameworkElement detailView, string label)
    {
        Assert(detailView.FindName("DetailClose") is null && detailView.FindName("DetailMinimize") is null,
            $"{label} still exposed close or minimize chrome");
        Assert(!Descendants<Button>(detailView).Any(button => button.IsVisible
                && ((AutomationProperties.GetName(button) ?? string.Empty).Contains("关闭", StringComparison.Ordinal)
                    || (AutomationProperties.GetName(button) ?? string.Empty).Contains("Close", StringComparison.OrdinalIgnoreCase))),
            $"{label} rendered a close button");
    }

    private sealed class AppInfo : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new("Synthetic", "1.0");
    }

    // ---- Fixtures ----------------------------------------------------------------------------------------------

    private static BackgroundTaskView[] Sample(MemberViewModel owner, Guid branch) =>
    [
        Make(owner, branch, "h1", "subagent", "running", true, title: "合成帮手：检查契约字段", detail: "合成说明：逐条核对 background_tasks 的字段限额。", model: "gpt-5.5-codex", activity: 12, latest: "读取 receiver-background-tasks.md"),
        Make(owner, branch, "j1", "command", "running", true, detail: "dotnet test client/tests --nologo\n第二行"),
        Make(owner, branch, "u1", "subagent", "running", false, title: "合成旧帮手"),
        Make(owner, branch, "c1", "command", "failed", true, detail: "dotnet build client/HarnessHub.Client/HarnessHub.Client.csproj",
            activity: 42, latest: "合成旧命令活动", exit: 1, duration: 41_000, result: "合成输出末尾：1 个错误", truncated: true),
        Make(owner, branch, "d1", "subagent", "completed", true, title: "合成帮手：整理结论", activity: 0, result: "合成结论：一切正常。", duration: 75_000)
    ];

    private static BackgroundTaskView Make(MemberViewModel owner, Guid branch, string id, string kind, string status, bool live, string? title = null, string? detail = null,
        string? model = null, int? activity = null, string? latest = null, int? exit = null, long? duration = null, string? result = null, bool truncated = false) => new()
    {
        AgentId = owner.AgentId!.Value, AgentName = owner.Name, MembershipId = owner.MembershipId!.Value, BranchId = branch, SessionKey = "s1",
        ReceivedAt = Now, Live = live,
        Task = new ReceiverBackgroundTask
        {
            Id = id, Kind = kind, Title = title, Detail = detail, Model = model, Status = status, StartedAt = Now.AddMinutes(-3),
            EndedAt = status is "running" ? null : Now.AddMinutes(-2), DurationMs = duration, UpdatedAt = Now, ExitCode = exit, ActivityCount = activity,
            LatestActivity = latest, Result = result, ResultTruncated = truncated
        }
    };

    private static BackgroundTaskRow[] Rows(IReadOnlyList<BackgroundTaskView> items, params MemberViewModel[] members)
    {
        var owners = members.ToDictionary(member => member.MembershipId!.Value,
            member => new WorkOwner(member.AgentId!.Value, member.Name, member.Initial, member.StartColor, member.EndColor, member.AvatarImage, true));
        return items.Select(item => BackgroundTaskRow.Create(item, owners.GetValueOrDefault(item.MembershipId), Now)).ToArray();
    }

    private static MemberViewModel Friend(string name) =>
        new(name, "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []) { AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid() };

    private static (Window Window, ActivityOverflowView Card) Show(GroupViewModel group, double width, double height, string title)
    {
        var card = new ActivityOverflowView { Group = group, FillsHost = true, ShowsClose = false };
        var window = new Window
        {
            Content = new Border { Background = (Brush)Application.Current.FindResource("Brush.Surface.ReadingSolid"), Padding = new Thickness(8), Child = card },
            Width = width, Height = height, ShowActivated = true, ShowInTaskbar = false, Title = title, WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        card.FallbackHostWindow = window;
        window.Show();
        window.Activate();
        Drain();
        return (window, card);
    }

    private static Button HeaderOf(ListBox list, BackgroundTaskItemViewModel item)
    {
        list.UpdateLayout();
        list.ScrollIntoView(item);
        Drain();
        list.UpdateLayout();
        var container = list.ItemContainerGenerator.ContainerFromItem(item) as ListBoxItem;
        if (container is null)
        {
            WaitFor(() =>
            {
                list.ScrollIntoView(item);
                list.UpdateLayout();
                return list.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem;
            }, 2000, () => $"container missing for {item.Key.TaskId} (visible={list.IsVisible}, count={list.Items.Count}, contains={list.Items.Contains(item)}, status={list.ItemContainerGenerator.Status})");
            container = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(item);
        }
        return Descendants<Button>(container).First(button => button.Name == "Header");
    }

    private static void AssertInside(FrameworkElement flyout, ListBox list)
    {
        var outer = new Rect(flyout.RenderSize);
        outer.Inflate(0.5, 0.5);
        foreach (var text in Descendants<FrameworkElement>(list).Where(element => element.IsVisible && element is TextBlock or Border))
        {
            var bounds = text.TransformToAncestor(flyout).TransformBounds(new Rect(text.RenderSize));
            var label = text is TextBlock tb ? $"TextBlock({tb.Name}:'{tb.Text}')" : $"{text.GetType().Name}({text.Name})";
            Assert(bounds.Left >= outer.Left && bounds.Right <= outer.Right,
                $"{label} overflows the panel sideways ({bounds.Left:0.#}..{bounds.Right:0.#} vs {outer.Left:0.#}..{outer.Right:0.#})");
        }
    }

    private static int Count(List<(Guid? Branch, DateTime At)> reads) { lock (reads) return reads.Count; }

    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();

    private static void Escape(FrameworkElement target)
    {
        var source = PresentationSource.FromVisual(target)!;
        target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        Drain();
    }

    private static void WithPalette(string name, Action action, bool fluent)
    {
        var palette = new ResourceDictionary { Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{name}.xaml") };
        var theme = fluent ? new ResourceDictionary { Source = new Uri("pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.Dark.xaml") } : null;
        if (theme is not null) Application.Current.Resources.MergedDictionaries.Add(theme);
        Application.Current.Resources.MergedDictionaries.Add(palette);
        try { Pause(120); action(); }
        finally
        {
            Application.Current.Resources.MergedDictionaries.Remove(palette);
            if (theme is not null) Application.Current.Resources.MergedDictionaries.Remove(theme);
            Drain();
        }
    }

    private static void Pause(int milliseconds)
    {
        var until = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < until) { Drain(); Thread.Sleep(15); }
    }

    private static void WaitFor(Func<bool> condition, int milliseconds = 6000, Func<string>? message = null)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (!condition() && DateTime.UtcNow < deadline) { Drain(); Thread.Sleep(10); }
        Drain();
        Assert(condition(), message is null ? "timed out waiting for background task state" : "timed out: " + message());
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Save(FrameworkElement? view, string? directory, string name, double scale = 1)
    {
        if (directory is null || view is null) return;
        view.UpdateLayout();
        var width = view.ActualWidth + view.Margin.Left + view.Margin.Right;
        var height = view.ActualHeight + view.Margin.Top + view.Margin.Bottom;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, name));
        encoder.Save(stream);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T value) yield return value;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => System.Threading.Tasks.Task.FromResult(new SendOutcome(SendState.Received));
    }
}
