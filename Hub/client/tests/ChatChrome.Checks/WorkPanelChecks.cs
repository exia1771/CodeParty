using System.IO;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Overview;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Sessions;

/// <summary>
/// 全景 work panel (receiver-work.md, 2026-11-03): changed files (+N −M, newest first, virtualized, unknown "--"),
/// the harness's own plan (Step N of M, in-progress highlight) and the per-step flyout. All data is fixed synthetic
/// text ("合成"); window titles say "synthetic". Nothing is read from a real receiver.
/// </summary>
internal static partial class WorkPanelChecks
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    public static void Run(string? screenshots)
    {
        CheckFormats();
        CheckProjection();
        CheckPoller();
        CheckBranchRead();
        CheckPanel(screenshots);
        CheckLastKnownPanel(screenshots);
        CheckFileActions();
        CheckAllScopeAndStates(screenshots);
        CheckLongList(screenshots);
        CheckLongStepTimelinePerformanceAndUnifiedFolding();
        CheckCompactFilesTile();
        CheckEmptyAndNoPlan(screenshots);
        CheckTaskHistory(screenshots);
        CheckActivityDetailWindow(screenshots);
        CheckActivityFlyoutHeader();
        CheckActivityBar(screenshots);
        CheckOverviewTiles(screenshots);
        Console.WriteLine("PASS: work panel formats, newest-first merge, Step N of M, last-known routes, unchanged-revision skip, watched-only polling, flyout open/Escape/stale-close/live update, virtualized long list, empty/no-plan, dark/high-contrast/narrow layouts");
    }

    private static void CheckFormats()
    {
        Assert(WorkText.AddedLines(null) == "--" && WorkText.RemovedLines(null) == "--" && WorkText.AddedLines(0) == "+0" && WorkText.RemovedLines(15) == "\u221215",
            "unknown line counts became 0 or a known zero lost its sign");
        Assert(WorkText.Duration(TimeSpan.FromMilliseconds(400)) == "0.4s" && WorkText.Duration(TimeSpan.FromSeconds(75)) == "1m 15s"
            && WorkText.Offset(TimeSpan.FromSeconds(42)) == "+0:42", "durations/offsets are not compact");
        // The pill's step label (2026-11-07 user: “如果挤，直接显示 Step 1”): the full form when it fits with room to spare, else the
        // short one; a parent probing with unlimited width always gets the full form, so the short one never sticks.
        var fit = new FitChoicePanel { Reserve = 80 };
        fit.Children.Add(new TextBlock { Text = "Step 3 of 8" });
        fit.Children.Add(new TextBlock { Text = "Step 3" });
        fit.Measure(new Size(double.PositiveInfinity, 30));
        var probe = (fit.Chosen, fit.DesiredSize.Width);
        fit.Measure(new Size(400, 30));
        var roomy = fit.Chosen;
        fit.Measure(new Size(probe.Width + 20, 30));
        var tight = (fit.Chosen, fit.DesiredSize.Width);
        fit.Measure(new Size(double.PositiveInfinity, 30));
        Assert(probe.Chosen == 0 && roomy == 0 && tight.Chosen == 1 && tight.Width < probe.Width && fit.Chosen == 0,
            $"the step label does not pick Step N of M / Step N by the width offered ({probe}, {roomy}, {tight})");
        // 2026-11-07 user: counts read like a person would say them (three significant digits, no 1000k).
        Assert(MetricText.Readable(999) == "999" && MetricText.Readable(1_000) == "1k" && MetricText.Readable(1_234) == "1.23k"
            && MetricText.Readable(12_345) == "12.3k" && MetricText.Readable(48_213) == "48.2k" && MetricText.Readable(128_000) == "128k"
            && MetricText.Readable(999_499) == "999k" && MetricText.Readable(999_950) == "1M" && MetricText.Readable(1_234_567) == "1.23M"
            && MetricText.Readable(2_500_000_000) == "2.5B" && MetricText.Readable(-1_500) == "-1.5k" && WorkText.AddedLines(12_345) == "+12.3k",
            "readable counts are wrong: " + string.Join(", ", new long[] { 1_234, 12_345, 999_499, 999_950, 1_234_567, 2_500_000_000 }.Select(MetricText.Readable)));
        Assert(WorkText.SplitPath("a/b/c.cs") == ("c.cs", "a/b") && WorkText.SplitPath("c.cs") == ("c.cs", "") && WorkText.SplitPath(@"C:\x\y.txt") == ("y.txt", @"C:\x"),
            "paths were not split on either separator");
    }

    private static void CheckLastKnownPanel(string? screenshots)
    {
        var a = Friend("合成上次", Colors.CadetBlue, Colors.SteelBlue);
        var group = Group("合成上次快照", [a], direct: a);
        group.Work.SetScope(a.AgentId);
        group.Work.Apply(List(View(a, "s1", 1, false, SampleFiles(), SamplePlan(), SampleSteps())), Owners(a));
        var (window, backdrop, panel) = Show(group, 380, 1000, "HarnessHub synthetic last-known work panel");
        try
        {
            var view = (SessionWorkView)panel.FindName("WorkView");
            var plans = (ItemsControl)view.FindName("PlanCards");
            var state = Descendants<TextBlock>(plans).First(text => text.Name == "PlanStateText");
            // 2026-12-10 C14: a card with a plan no longer repeats the failure summary; the saved failure stays in the step's activity.
            Assert(group.Work.Plans[0].IsLastKnown && !group.Work.Plans[0].HasCurrentFailure && !state.IsVisible
                && group.Work.Plans[0].PreviousFailure is { SummaryText: "构建客户端" } previous
                && group.Work.Plans[0].Entries.Any(entry => entry.Items.Contains(previous)),
                $"last-known panel repeated the failure summary or lost the saved failure (text='{state.Text}')");
            Save(backdrop, screenshots, "work-last-known-failure.png");
        }
        finally { window.Close(); }
    }

    private static void CheckFileActions()
    {
        var directory = Directory.CreateTempSubdirectory("hh-work-file-");
        var local = Path.Combine(directory.FullName, "合成文件.txt");
        System.IO.File.WriteAllText(local, "合成");
        var owner = Friend("合成文件好友", Colors.CadetBlue, Colors.SteelBlue);
        var group = Group("合成文件群", [owner]);
        group.ApplyDetails(group.Name, directory.FullName, null, 1);
        group.Work.Apply(List(View(owner, "s1", 1, true,
            [File("合成文件.txt", "modified", 2, 0, 1), File("缺失.txt", "modified", 1, 0, 2)], [], [])), Owners(owner));
        var (window, _, panel) = Show(group, 420, 640, "HarnessHub synthetic file actions");
        try
        {
            var view = (SessionWorkView)panel.FindName("WorkView");
            var files = (ListBox)view.FindName("FilesList");
            // Index 0 is the 在这里工作 group header (2026-11-10 一期 R2); the files follow it.
            Assert(files.Items[0] is WorkFileGroupHeader, "files list did not start with its group header");
            files.SelectedIndex = 2;
            for (var index = 0; index < 2; index++)
            {
                var row = (ListBoxItem)files.ItemContainerGenerator.ContainerFromIndex(index + 1);
                var menu = row.ContextMenu;
                menu.PlacementTarget = row;
                menu.IsOpen = true;
                Drain();
                Assert(menu.Items[0] is MenuItem { Header: "在资源管理器中打开" } reveal && reveal.IsEnabled == (index == 0)
                    && ReferenceEquals(menu.DataContext, row.DataContext), "file menu did not target the right-clicked row or fence a missing file");
                menu.IsOpen = false;
            }
        }
        finally
        {
            window.Close();
            System.IO.File.Delete(local);
            directory.Delete();
        }
    }

    private static void CheckProjection()
    {
        var a = Friend("合成甲", Colors.CadetBlue, Colors.SteelBlue);
        var b = Friend("合成乙", Colors.Coral, Colors.Goldenrod);
        var work = new ConversationWorkViewModel();
        Assert(work.IsEmpty && !work.HasData && work.EmptyText.Contains("还没有收到", StringComparison.Ordinal), "no snapshot claimed an empty session");
        work.Apply(List(View(a, "s1", 1, true, SampleFiles(), SamplePlan(), SampleSteps()), View(b, "s9", 4, false, [File("shared/README.md", "modified", 3, 1, 30)], [], [])), Owners(a, b));
        Assert(work.Files.Count == 7 && work.Files.Select(file => file.UpdatedAt).SequenceEqual(work.Files.Select(file => file.UpdatedAt).OrderByDescending(at => at)),
            "all-scope files are not merged newest first");
        Assert(work.Files.Count(file => file.Path == "shared/README.md") == 2 && work.Files.All(file => file.ShowOwner), "same path by two friends was not two owner-marked rows");
        var unknown = work.Files.Single(file => file.Path == "docs/前端开发文档.md");
        Assert(unknown.LinesUnknown && unknown.AddedText == "--" && unknown.RemovedText == "--" && work.TotalsPartial, "unknown counts showed as 0 or totals were not marked as subtotals");
        var renamed = work.Files.Single(file => file.Change == "renamed");
        Assert(renamed.DirectoryText.Contains("\u2192", StringComparison.Ordinal) && renamed.AccessibleName.Contains("原 ", StringComparison.Ordinal), "rename lost its previous path");
        Assert(work.Plans.Count == 1 && work.Plans[0].StepText == "Step 3 of 8" && work.Plans[0].CompletedCount == 2 && work.Plans[0].Entries[2].IsActive,
            "Step N of M did not follow the in-progress entry");
        Assert(work.Plans[0].PriorityStateText == "异常：构建客户端" && work.Plans[0].HasCurrentFailure
            && work.Plans[0].StateText.Contains("进行中", StringComparison.Ordinal),
            $"the current failure was not prioritized ({work.Plans[0].PriorityStateText})");

        // A saved snapshot is not current: a failure becomes a low-emphasis "上次异常", never Danger as a live error.
        var historicalWork = new ConversationWorkViewModel();
        historicalWork.Apply(List(View(a, "past-failure", 1, false, SampleFiles(), SamplePlan(), SampleSteps())), Owners(a, b));
        var past = historicalWork.Plans[0];
        Assert(past.IsLastKnown && !past.HasCurrentFailure && past.HasPreviousFailure
            && past.PriorityStateText == "上次异常：构建客户端" && past.HasHistoricalWarning,
            $"last-known failure was presented as current ({past.PriorityStateText})");

        // All done / waiting may retain a historical failure in details, but must not re-label it as a current exception.
        var donePlan = SamplePlan().Select(entry => entry with { Status = "completed", CompletedAt = Now }).ToArray();
        var doneWork = new ConversationWorkViewModel();
        doneWork.Apply(List(View(a, "done-with-history", 1, true, SampleFiles(), donePlan, SampleSteps())), Owners(a));
        Assert(doneWork.Plans[0].IsAllDone && !doneWork.Plans[0].HasCurrentFailure && doneWork.Plans[0].HasHistoricalFailure
            && doneWork.Plans[0].PriorityStateText == "全部完成 · 上次有异常" && doneWork.Plans[0].HasHistoricalWarning,
            $"all-done card turned a historical failure into a current error ({doneWork.Plans[0].PriorityStateText})");
        var waitingPlan = SamplePlan().Select(entry => entry.Status == "in_progress" ? entry with { Status = "pending" } : entry).ToArray();
        var waitingWork = new ConversationWorkViewModel();
        waitingWork.Apply(List(View(a, "waiting-with-history", 1, true, SampleFiles(), waitingPlan, SampleSteps())), Owners(a));
        Assert(waitingWork.Plans[0].Current is null && !waitingWork.Plans[0].HasCurrentFailure
            && waitingWork.Plans[0].PriorityStateText == "等待下一步 · 上次有异常" && waitingWork.Plans[0].HasHistoricalWarning,
            $"waiting card turned a historical failure into a current error ({waitingWork.Plans[0].PriorityStateText})");

        // No-plan current unplanned failure is a live current exception, not hidden history.
        var failedActivity = new ReceiverWorkActivity { Items = [Item("u1", "command", "failed", 1, 0.1, "无计划构建失败", exit: 1)] };
        var noPlanWork = new ConversationWorkViewModel();
        noPlanWork.Apply(List(View(a, "no-plan-failure", 1, true, [], [], [], unplanned: failedActivity)), Owners(a));
        Assert(noPlanWork.Plans.Count == 1 && !noPlanWork.Plans[0].HasPlan
            && noPlanWork.Plans[0].HasCurrentFailure && noPlanWork.Plans[0].PriorityStateText == "异常：无计划构建失败"
            && !noPlanWork.Plans[0].HasHistoricalWarning,
            $"no-plan current exception was not prioritized ({noPlanWork.Plans[0].PriorityStateText})");

        // With no failed item, the running operation is the priority line; it must not invent an error.
        var runningSteps = SampleSteps().Select(step => step.PlanEntryId == "2"
            ? step with { Items = step.Items.Where(item => item.Status != "failed").ToArray() } : step).ToArray();
        var runningWork = new ConversationWorkViewModel();
        runningWork.Apply(List(View(a, "running", 1, true, SampleFiles(), SamplePlan(), runningSteps)), Owners(a, b));
        Assert(runningWork.Plans[0].PriorityStateText == "当前操作：命令 · 运行中"
            && runningWork.Plans[0].HasCurrentOperation && !runningWork.Plans[0].HasCurrentFailure,
            $"running operation was not prioritized ({runningWork.Plans[0].PriorityStateText})");
        Assert(work.Files.Where(file => file.Owner.AgentId == b.AgentId).All(file => file.IsLastKnown) && work.HasLastKnown, "current=false rows were not marked last known");
        var signature = work.Signature;
        var version = work.Version;
        Assert(WorkBuild.SignatureOf(List(View(a, "s1", 1, true, SampleFiles(), SamplePlan(), SampleSteps()), View(b, "s9", 4, false, [], [], []))) == signature,
            "the same revisions produced a different signature (would redraw)");

        work.SetScope(b.AgentId);
        Assert(work.Files.Count == 1 && !work.HasPlans && !work.Files[0].ShowOwner && work.FilesLastKnown && work.Version == version + 1, "one-friend scope kept other rows");
        work.SetScope(null);

        // No in-progress entry: N is the completed count; all done shows M of M.
        var paused = SamplePlan().Select(entry => entry.Status == "in_progress" ? entry with { Status = "pending" } : entry).ToArray();
        work.Apply(List(View(a, "s1", 2, true, SampleFiles(), paused, SampleSteps())), Owners(a, b));
        Assert(work.Plans[0].StepText == "Step 2 of 8" && work.Plans[0].Current is null && work.Plans[0].StateText == "等待下一步"
            && work.Plans[0].ProgressText == "2/8", "no in-progress entry did not use the completed count");
        var done = SamplePlan().Select(entry => entry with { Status = "completed", CompletedAt = Now }).ToArray();
        work.Apply(List(View(a, "s1", 3, true, SampleFiles(), done, SampleSteps())), Owners(a, b));
        Assert(work.Plans[0].StepText == "Step 8 of 8" && work.Plans[0].IsAllDone && work.Plans[0].StateText == "全部完成"
            && work.Plans[0].ProgressText == "8/8", "all-complete plan was not M of M");

        // A newer change pulses only within the same session; a reset session does not pulse everything.
        var newer = SampleFiles().Select(file => file.Path.EndsWith("OverviewPanel.xaml", StringComparison.Ordinal) ? file with { UpdatedAt = Now.AddSeconds(1), AddedLines = 20 } : file).ToArray();
        work.Apply(List(View(a, "s1", 4, true, newer, SamplePlan(), SampleSteps())), Owners(a, b));
        Assert(work.Files[0].Path.EndsWith("OverviewPanel.xaml", StringComparison.Ordinal) && work.Files.Count(file => file.IsFresh) == 1, "newest change was not first or pulsed more than one row");
        work.Apply(List(View(a, "s2", 1, true, SampleFiles(), SamplePlan(), SampleSteps())), Owners(a, b));
        Assert(work.Files.All(file => !file.IsFresh), "a reset session pulsed every row");
        Assert(work.FindEntry(a.AgentId!.Value, "s2", "2") is { IsActive: true } && work.FindEntry(a.AgentId!.Value, "s1", "2") is null, "flyout lookup crossed sessions");

        // Thought text withheld (show_thoughts off): the entry and its time stay.
        var step = work.FindEntry(a.AgentId!.Value, "s2", "2")!;
        var thought = step.Items.First(item => item.IsThought && item.HasText);
        Assert(thought.HasText && !thought.IsExpanded && step.Items.Any(item => item.IsTextWithheld), "withheld thought vanished or a thought started expanded");
        Assert(step.Items.Single(item => item.Status == "failed").IsNonZeroExit && step.Items.Single(item => item.Status == "failed").ExitCodeText == "退出码 1", "failed exit code lost");
        Assert(step.Items.Single(item => item.Status == "unknown").DurationText == "--", "unknown duration became 0");

        work.Clear();
        Assert(work.IsEmpty && !work.HasData && work.Signature.Length == 0, "clear kept rows");
        Console.WriteLine("PASS: work projection, owner merge, unknown --, Step N of M, last known, pulse, clear");
    }

    /// <summary>Polls only while watched and in the foreground; unchanged revisions do not re-project; errors stay silent.</summary>
    private static void CheckPoller()
    {
        var a = Friend("合成轮询", Colors.CadetBlue, Colors.SteelBlue);
        var group = new GroupViewModel("合成轮询群", "", [Colors.CadetBlue, Colors.SteelBlue], [a], new Channel()) { ProjectId = Guid.NewGuid() };
        var reads = 0;
        var revision = 1L;
        var fail = false;
        var admin = SearchChecksProxy.Make<IAdminService>((method, _) =>
        {
            if (method.Name != nameof(IAdminService.GetReceiverWorkAsync)) throw new NotSupportedException(method.Name);
            Interlocked.Increment(ref reads);
            if (fail) throw new InvalidOperationException("synthetic failure");
            return Task.FromResult(List(View(a, "s1", Interlocked.Read(ref revision), true, SampleFiles(), SamplePlan(), SampleSteps())) with { ProjectId = group.ProjectId!.Value });
        });
        var never = SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name));
        var gateway = new ServiceGateway(never, SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)), admin,
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)));
        var poller = new ReceiverWorkPoller(gateway, group.ProjectId!.Value, group, Dispatcher.CurrentDispatcher);
        try
        {
            var viewer = new object();
            group.Work.SetWatched(viewer, true);
            Pause(400);
            Assert(reads == 0, "a paused (background / not loaded) conversation read work");
            poller.SetPaused(false);
            WaitFor(() => group.Work.HasFiles);
            Assert(group.Work.Files.Count == 6 && group.Work.Plans.Count == 1, "first read did not show");
            var version = group.Work.Version;
            var before = reads;
            Pause(3400);
            Assert(reads >= before + 1 && group.Work.Version == version, "unchanged revisions were re-rendered or polling stopped");
            Interlocked.Exchange(ref revision, 2);
            WaitFor(() => group.Work.Version != version);
            Assert(group.Work.Version == version + 1, "a new revision was not applied once");
            group.Work.SetWatched(viewer, false);
            var stopped = reads;
            Pause(1800);
            Assert(reads == stopped, "hidden 全景 kept polling");
            fail = true;
            group.Work.SetWatched(viewer, true);
            Pause(1700);
            Assert(group.Work.HasFiles, "a failed read dropped the last view");
        }
        finally { poller.Dispose(); }
        Assert(group.Work.IsEmpty && !group.Work.HasData, "disposing the connection kept stale rows");
        Console.WriteLine("PASS: work poller (watched + foreground only, unchanged skip, silent failure, cleared on dispose)");
    }

    /// <summary>
    /// Browsing an inactive branch reads that branch's saved snapshots (GetBranchReceiverWorkAsync); a host without it falls back
    /// to the active-branch read once and then keeps using it; rows of another branch never show.
    /// </summary>
    private static void CheckBranchRead()
    {
        var a = Friend("合成浏览", Colors.CadetBlue, Colors.SteelBlue);
        var group = new GroupViewModel("合成浏览群", "", [Colors.CadetBlue, Colors.SteelBlue], [a], new Channel()) { ProjectId = Guid.NewGuid() };
        var viewed = Guid.NewGuid();
        var active = Guid.NewGuid();
        var supported = true;
        var branchReads = new List<Guid>();
        var legacyReads = 0;
        var admin = SearchChecksProxy.Make<IAdminService>((method, args) =>
        {
            var list = List(View(a, "s1", 1, true, SampleFiles(), SamplePlan(), SampleSteps())) with { ProjectId = group.ProjectId!.Value };
            if (method.Name == nameof(IAdminService.GetBranchReceiverWorkAsync))
            {
                lock (branchReads) branchReads.Add((Guid)args![1]!);
                if (!supported) throw new NotSupportedException(method.Name);
                return Task.FromResult(list with { Items = list.Items.Select(item => item with { BranchId = (Guid)args[1]! }).ToArray() });
            }
            if (method.Name == nameof(IAdminService.GetReceiverWorkAsync))
            {
                Interlocked.Increment(ref legacyReads);
                return Task.FromResult(list with { Items = list.Items.Select(item => item with { BranchId = active }).ToArray() });
            }
            throw new NotSupportedException(method.Name);
        });
        var never = SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name));
        var gateway = new ServiceGateway(never, SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)), admin,
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)));
        var poller = new ReceiverWorkPoller(gateway, group.ProjectId!.Value, group, Dispatcher.CurrentDispatcher) { ShownBranch = () => viewed };
        try
        {
            var viewer = new object();
            group.Work.SetWatched(viewer, true);
            poller.SetPaused(false);
            WaitFor(() => group.Work.HasFiles);
            Assert(group.Work.Files.Count == 6 && branchReads.Count > 0 && branchReads.All(id => id == viewed) && legacyReads == 0,
                "browsing an inactive branch did not read that branch's snapshots");
            supported = false;
            poller.Restart();
            Pause(1800);
            Assert(legacyReads >= 1 && group.Work.IsEmpty, "fallback read showed another branch's rows while browsing");
            var calls = branchReads.Count;
            Pause(1700);
            Assert(branchReads.Count == calls, "an unsupported branch read was retried on every tick");
        }
        finally { poller.Dispose(); }
        Console.WriteLine("PASS: work poller reads the viewed branch (fallback once, other-branch rows dropped)");
    }

    private static void CheckPanel(string? screenshots)
    {
        var a = Friend("合成甲", Colors.CadetBlue, Colors.SteelBlue);
        var group = Group("合成私聊", [a], direct: a);
        group.Work.SetScope(a.AgentId);
        group.Work.Apply(List(View(a, "s1", 1, true, SampleFiles(), SamplePlan(), SampleSteps())), Owners(a));
        var (window, backdrop, panel) = Show(group, 380, 1000, "HarnessHub synthetic work panel");
        try
        {
            var view = (SessionWorkView)panel.FindName("WorkView");
            var files = (ListBox)view.FindName("FilesList");
            var plans = (ItemsControl)view.FindName("PlanCards");
            Assert(view.IsVisible && files.IsVisible && plans.IsVisible && group.Work.IsWatched, "visible 全景 did not show or watch the work panel");
            var firstFileRow = Descendants<Grid>(files).First(row => row.Name == "Row");
            Assert(firstFileRow.ToolTip is string fileTip && fileTip.Contains("client/HarnessHub.Client/Views/Overview/SessionWorkView.xaml", StringComparison.Ordinal),
                "file row does not expose its full path/owner in the tooltip");
            Assert(Bounds(plans, panel).Bottom <= Bounds((FrameworkElement)view.FindName("FilesCard"), panel).Top + 0.5,
                "the detail plans and changed files overlap or are out of order");
            var rows = Descendants<Button>(plans).Where(button => button.DataContext is WorkPlanEntryViewModel).ToArray();
            Assert(rows.Length == 8 && rows[2].DataContext is WorkPlanEntryViewModel { IsActive: true }
                && rows.All(row => !string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetName(row))), "plan rows missing, unnamed or not highlighted");
            // 2026-12-10 Exia C14: no "已完成 N/M · 当前第 K 步" next to the ring and no repeated failure summary; the failure stays in its step.
            var stateText = Descendants<TextBlock>(plans).First(text => text.Name == "PlanStateText");
            Assert(!Descendants<TextBlock>(plans).Any(text => text.Name == "StepHeadline") && !stateText.IsVisible
                && group.Work.Plans[0].CurrentFailure is { SummaryText: "构建客户端" } failure
                && group.Work.Plans[0].Entries.Any(entry => entry.Items.Contains(failure)),
                "the plan card still repeats its progress/failure summary or lost the step's failure");
            Assert(Descendants<RingGauge>(plans).Count() == 1
                && !Descendants<ItemsControl>(plans).Any(item => System.Windows.Automation.AutomationProperties.GetName(item) == Loc.T("Chat.0512")),
                "the card still renders two competing progress visuals");
            // 2026-11-07 user: the highlight must not enlarge the row together with the path line. Rows keep one geometry,
            // never scale on hover, the band starts right of the node, and the rail stays continuous through the active row.
            var active = Bounds(rows[2], panel);
            var other = Bounds(rows[1], panel);
            var band = (FrameworkElement)rows[2].Template.FindName("Band", rows[2]);
            Assert(Math.Abs(active.Width - other.Width) < .5 && Math.Abs(active.Left - other.Left) < .5 && !Motion.GetPressFeedback(rows[2])
                && band.Opacity == 1 && ((FrameworkElement)rows[1].Template.FindName("Band", rows[1])).Opacity == 0,
                "in-progress row changed geometry, still scales, or lost its band");
            var node = Descendants<System.Windows.Shapes.Ellipse>(rows[2]).Single(shape => shape.Name == "Node");
            var otherNode = Descendants<System.Windows.Shapes.Ellipse>(rows[1]).Single(shape => shape.Name == "Node");
            Assert(Math.Abs(Bounds(node, panel).Left - Bounds(otherNode, panel).Left) < .5 && Bounds(node, panel).Right <= Bounds(band, panel).Left
                && Descendants<System.Windows.Shapes.Rectangle>(rows[2]).Where(rail => rail.Name is "RailUp" or "RailDown").All(rail => rail.Opacity == 1 && rail.IsVisible),
                "the active node moved out of the path, sits under the band, or the rail broke");
            // 2026-11-10 一期 R2: without any worktree one header lists the friend working here, then the rows as before.
            var headers = Descendants<ListBoxItem>(files).Where(item => item.DataContext is WorkFileGroupHeader).ToArray();
            Assert(headers.Length == 1 && headers[0].DataContext is WorkFileGroupHeader { HasWorktree: false, Title: "在这里工作", OwnerNames: "合成甲" }
                && !headers[0].Focusable && ReferenceEquals(Descendants<ListBoxItem>(files).First(), headers[0]),
                "no-worktree files did not start with one unfocusable 在这里工作 header");
            var fileRows = Descendants<ListBoxItem>(files).Where(item => item.DataContext is WorkFileViewModel).ToArray();
            Assert(fileRows.Length == 6 && Descendants<TextBlock>(files).Any(text => text.Text == "--") && Descendants<TextBlock>(files).Any(text => text.Text == "+412"),
                "file rows did not show counts or unknown --");
            foreach (var row in fileRows) Assert(IsInside(row, files, panel), "a file row overflowed the card");
            Assert(fileRows[0].ToolTip is null
                && System.Windows.Automation.AutomationProperties.GetName(fileRows[0]).Contains("新增 412 行", StringComparison.Ordinal), "file row retained an unnecessary tooltip or lost its UIA name");
            AssertNoTextClipped(panel);
            var header = (WorkFileGroupHeader)headers[0].DataContext;
            var groupKey = header.StableKey;
            string? notifiedAccessible = null;
            header.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(WorkFileGroupHeader.AccessibleName)) notifiedAccessible = header.AccessibleName;
            };
            header.ToggleCommand.Execute(null);
            Assert(notifiedAccessible is not null && notifiedAccessible.Contains("已收起", StringComparison.Ordinal),
                "collapsing a branch group did not notify its UIA name");
            WaitFor(() => files.Items.OfType<WorkFileGroupHeader>().Any(item => item.StableKey == groupKey)
                && !files.Items.OfType<WorkFileViewModel>().Any());
            var collapsed = files.Items.OfType<WorkFileGroupHeader>().Single(item => item.StableKey == groupKey);
            Assert(!collapsed.IsExpanded && !collapsed.AccessibleName.Contains("已展开", StringComparison.Ordinal)
                && collapsed.AccessibleName.Contains("已收起", StringComparison.Ordinal),
                "collapsing a branch group kept its file rows or lost its collapsed state");
            Save(backdrop, screenshots, "work-file-group-collapsed.png");
            collapsed.ToggleCommand.Execute(null);
            WaitFor(() => files.Items.OfType<WorkFileViewModel>().Any());
            Save(backdrop, screenshots, "work-panel.png");
            Save(backdrop, screenshots, "work-panel-200dpi.png", 2);

            // 2026-11-07 user: a refresh flashed and the progress ring refilled from zero. A newer revision of the same friend keeps
            // the card, its ring and its rows (only values change), and the ring glides from its current sweep.
            var ring = Descendants<RingGauge>(plans).Single();
            Pause(900); // the first show grows from empty; let it settle before the refresh
            var firstRow = rows[0];
            var stepsScroll = Descendants<ScrollViewer>(plans).Single(item => item.Name == "PlanEntriesScroll");
            var fileRowsBefore = Descendants<ListBoxItem>(files).ToArray();
            var progressed = SamplePlan().Select(entry => entry.Id == "2" ? entry with { Status = "completed", CompletedAt = Now }
                : entry.Id == "3" ? entry with { Status = "in_progress", StartedAt = Now } : entry).ToArray();
            group.Work.Apply(List(View(a, "s1", 9, true, SampleFiles(), progressed, SampleSteps())), Owners(a));
            Drain();
            var sweep = typeof(RingGauge).GetField("SweepProperty", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null) as DependencyProperty;
            var sweepNow = (double)ring.GetValue(sweep!);
            Assert(ReferenceEquals(Descendants<RingGauge>(plans).Single(), ring) && ReferenceEquals(Descendants<Button>(plans).First(button => button.DataContext is WorkPlanEntryViewModel), firstRow)
                && ReferenceEquals(Descendants<ScrollViewer>(plans).Single(item => item.Name == "PlanEntriesScroll"), stepsScroll),
                "a refresh rebuilt the card, its rows or its scroll area");
            Assert(Math.Abs(ring.Value - 3d / 8) < 1e-9 && sweepNow >= 2d / 8 - 1e-6, $"a refresh refilled the ring from zero (sweep {sweepNow:0.000})");
            Assert(Descendants<Button>(plans).Where(button => button.DataContext is WorkPlanEntryViewModel).ToArray()[3].DataContext is WorkPlanEntryViewModel { IsActive: true, Index: 4 },
                "the kept rows did not take the new plan state");
            // 2026-11-07 user: “全景这里还是会有时不时的闪屏”. Unchanged files keep their rows; the page's scroll bar floats in the
            // gutter, so it appearing or disappearing never re-wraps the cards.
            Assert(fileRowsBefore.Length > 0 && Descendants<ListBoxItem>(files).ToArray().SequenceEqual(fileRowsBefore),
                "a refresh with unchanged files rebuilt the file rows");
            var page = (ScrollViewer)panel.FindName("OverviewScroll");
            Assert(ReferenceEquals(page.Style, panel.FindResource("PageScrollViewer"))
                && Math.Abs(page.ViewportWidth - (page.ActualWidth - page.Padding.Left - page.Padding.Right)) < 1,
                $"the page scroll bar takes layout width (viewport {page.ViewportWidth:0}, page {page.ActualWidth:0})");
            group.Work.Apply(List(View(a, "s1", 10, true, SampleFiles(), SamplePlan(), SampleSteps())), Owners(a));
            Drain();

            // Click (UIA invoke) a task → flyout with the step's timeline.
            Invoke(rows[2]);
            Drain();
            var popup = (Popup)view.FindName("StepFlyout");
            var root = (FrameworkElement)view.FindName("FlyoutRoot");
            Assert(popup.IsOpen && !popup.StaysOpen && root.DataContext is WorkPlanEntryViewModel { Index: 3 },
                "task click did not open its light-dismiss flyout");
            Pause(300);
            var items = (ItemsControl)view.FindName("StepItems");
            var shownStep = (WorkPlanEntryViewModel)root.DataContext;
            Assert(items.Items.Count == 8 && shownStep.Items.All(item => !item.IsExpanded) && !Descendants<TextBox>(items).Any(),
                "step timeline items did not start collapsed as lightweight single-line summaries");
            var starts = shownStep.Items.Select(item => item.StartedAt).ToArray();
            Assert(starts.Zip(starts.Skip(1)).All(pair => pair.First <= pair.Second) && starts[0] < starts[^1], "step timeline is not oldest first");
            Save((FrameworkElement)popup.Child, screenshots, "work-flyout.png");
            var commandItem = shownStep.Items.First(item => item.Id == "c1");
            var commandToggle = Descendants<ToggleButton>(items).Single(button => button.Name == "RowToggle" && ReferenceEquals(button.DataContext, commandItem));
            Toggle(commandToggle);
            Drain();
            Assert(commandItem.IsExpanded && Descendants<TextBox>(items).Any(box => box.Name == "CommandText" && box.Text.StartsWith("dotnet build", StringComparison.Ordinal)),
                "expanding a command item did not lazily show its command text");
            var thought = shownStep.Items.First(item => item.IsThought && item.HasText);
            thought.IsExpanded = true;
            Pause(150);
            Assert(Descendants<TextBox>(items).Any(box => box.Name == "ThoughtText" && box.Text.Contains("Step N of M", StringComparison.Ordinal)),
                "expanding a thought item did not lazily show its thought text");
            Save((FrameworkElement)popup.Child, screenshots, "work-flyout-thought.png");
            // Live update of the same step keeps it open and preserves expansion across all node types.
            group.Work.Apply(List(View(a, "s1", 2, true, SampleFiles(), SamplePlan(), SampleSteps(extra: true))), Owners(a));
            Drain();
            Assert(popup.IsOpen && ((ItemsControl)view.FindName("StepItems")).Items.Count == 9, "a refresh of the same step closed or did not update the flyout");
            Assert(((WorkPlanEntryViewModel)root.DataContext).Items.Single(item => item.Id == thought.Id).IsExpanded
                && ((WorkPlanEntryViewModel)root.DataContext).Items.Single(item => item.Id == commandItem.Id).IsExpanded,
                "a refresh collapsed the opened thought or command");
            Escape(root);
            Assert(!popup.IsOpen, "Escape did not close the flyout");
            view.OpenFlyout(group.Work.Plans[0].Entries[2]);
            Drain();
            group.Work.Apply(List(View(a, "s-new", 1, true, SampleFiles(), SamplePlan(), SampleSteps())), Owners(a));
            Drain();
            Assert(!popup.IsOpen, "a replaced native session left a stale flyout");
            view.OpenFlyout(group.Work.Plans[0].Entries[0]);
            Drain();
            Assert(popup.IsOpen, "completed step did not open");
            Pause(300);
            Save((FrameworkElement)popup.Child, screenshots, "work-flyout-completed.png");
            group.Work.SetScope(null);
            Drain();
            Assert(!popup.IsOpen, "a scope switch left a stale flyout");
            group.Work.SetScope(a.AgentId);
            Drain();

            // “只看当前”: the card folds to the running step and keeps that across refreshes; the toggle unfolds it again.
            var toggle = Descendants<ToggleButton>(plans).Single(button => button.Name == "CollapseToggle");
            Assert(toggle.IsVisible && toggle.IsChecked == false && System.Windows.Automation.AutomationProperties.GetName(toggle) == "只看当前正在执行的",
                "the fold toggle is missing or mislabelled");
            Click(toggle);
            Drain();
            var entriesScroll = Descendants<ScrollViewer>(plans).Single(item => item.Name == "PlanEntriesScroll");
            var currentOnly = Descendants<ContentControl>(plans).Single(item => item.Name == "CurrentOnly");
            Assert(view.IsCollapsed(a.AgentId!.Value) && toggle.IsChecked == true && !entriesScroll.IsVisible && currentOnly.IsVisible
                && currentOnly.Content is WorkPlanEntryViewModel { Index: 3, IsActive: true }
                && System.Windows.Automation.AutomationProperties.GetName(toggle) == "展开全部步骤和活动",
                "folding did not leave only the step in progress");
            AssertNoTextClipped(panel);
            Save(backdrop, screenshots, "work-collapsed.png");
            Invoke(Descendants<Button>(currentOnly).Single(button => button.Name == "CurrentStepRow"));
            Drain();
            Assert(popup.IsOpen && root.DataContext is WorkPlanEntryViewModel { Index: 3 }, "the folded current step did not open its flyout");
            view.CloseFlyout(false);
            group.Work.Apply(List(View(a, "s-new", 3, true, SampleFiles(), SamplePlan(), SampleSteps())), Owners(a));
            Drain();
            Assert(!Descendants<ScrollViewer>(plans).Single(item => item.Name == "PlanEntriesScroll").IsVisible
                && Descendants<ToggleButton>(plans).Single(button => button.Name == "CollapseToggle").IsChecked == true, "a refresh unfolded the card");
            Click(Descendants<ToggleButton>(plans).Single(button => button.Name == "CollapseToggle"));
            Drain();
            Assert(!view.IsCollapsed(a.AgentId!.Value) && Descendants<ScrollViewer>(plans).Single(item => item.Name == "PlanEntriesScroll").IsVisible
                && !Descendants<ContentControl>(plans).Single(item => item.Name == "CurrentOnly").IsVisible, "unfolding did not restore the full list");

            // 2026-11-07 user: the card's height can be dragged; it survives refreshes and a double-click returns to automatic.
            var grip = Descendants<Thumb>(plans).Single(item => item.Name == "CardResizeGrip");
            var planSteps = Descendants<ScrollViewer>(plans).Single(item => item.Name == "PlanEntriesScroll");
            var autoHeight = planSteps.ActualHeight;
            Assert(grip.IsVisible && double.IsNaN(planSteps.Height) && planSteps.MaxHeight == 320, "the card edge is missing or the steps were not automatic");
            grip.RaiseEvent(new DragDeltaEventArgs(0, 60) { RoutedEvent = Thumb.DragDeltaEvent });
            Drain();
            Assert(Math.Abs(planSteps.ActualHeight - autoHeight - 60) < 1, $"dragging the card edge did not grow the card ({autoHeight:0} → {planSteps.ActualHeight:0})");
            grip.RaiseEvent(new DragDeltaEventArgs(0, -10_000) { RoutedEvent = Thumb.DragDeltaEvent });
            Drain();
            Assert(Math.Abs(planSteps.ActualHeight - 64) < 1, "the card shrank below its minimum");
            grip.RaiseEvent(new DragDeltaEventArgs(0, 136) { RoutedEvent = Thumb.DragDeltaEvent });
            group.Work.Apply(List(View(a, "s-new", 11, true, SampleFiles(), SamplePlan(), SampleSteps())), Owners(a));
            group.Work.Apply(List(View(a, "s-other", 1, true, SampleFiles(), SamplePlan(), SampleSteps())), Owners(a));
            Drain();
            planSteps = Descendants<ScrollViewer>(plans).Single(item => item.Name == "PlanEntriesScroll");
            Assert(Math.Abs(planSteps.ActualHeight - 200) < 1, "a refresh or a new native session lost the dragged card height");
            Save(backdrop, screenshots, "work-card-resized.png");
            view.ResetCardHeight(a.AgentId!.Value);
            Drain();
            Assert(double.IsNaN(planSteps.Height) && planSteps.MaxHeight == 320 && Math.Abs(planSteps.ActualHeight - autoHeight) < 1, "resetting did not return to automatic height");
            group.Work.Apply(List(View(a, "s-new", 12, true, SampleFiles(), SamplePlan(), SampleSteps())), Owners(a));
            Drain();

            // A hidden (collapsed) panel stops watching; there is no separate resources tab any more (2026-11-10 一期 R2).
            panel.Visibility = Visibility.Collapsed;
            Drain();
            Assert(!group.Work.IsWatched, "collapsed panel still watched work");
            panel.Visibility = Visibility.Visible;
            Drain();
            Assert(group.Work.IsWatched, "showing the panel again did not watch again");

            WithPalette("Dark", () => { Save(backdrop, screenshots, "work-panel-dark.png"); view.OpenFlyout(group.Work.Plans[0].Entries[2]); Pause(250);
                Save((FrameworkElement)popup.Child, screenshots, "work-flyout-dark.png"); view.CloseFlyout(false); });
            WithPalette("HighContrast", () => { Save(backdrop, screenshots, "work-panel-highcontrast.png"); view.OpenFlyout(group.Work.Plans[0].Entries[2]); Pause(250);
                Save((FrameworkElement)popup.Child, screenshots, "work-flyout-highcontrast.png"); view.CloseFlyout(false); }, fluent: false);
            Motion.SetUserReduced(true);
            try
            {
                group.Work.Apply(List(View(a, "s-new", 2, true, SampleFiles().Select((file, index) => index == 0 ? file with { UpdatedAt = Now.AddSeconds(5) } : file).ToArray(), SamplePlan(), SampleSteps())), Owners(a));
                Drain();
                var pulse = Descendants<Border>(files).First(border => border.Name == "Pulse");
                Assert(pulse.Opacity == 0, "reduced motion still pulsed");
                Save(backdrop, screenshots, "work-panel-reduced-motion.png");
            }
            finally { Motion.SetUserReduced(false); }
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: work panel layout, single progress ring, lifted in-progress row, flyout open/live update/Escape/stale-close, tab watch, dark/HC/reduced");
    }

    private static void CheckAllScopeAndStates(string? screenshots)
    {
        var a = Friend("合成甲", Colors.CadetBlue, Colors.SteelBlue);
        var b = Friend("合成乙", Colors.Coral, Colors.Goldenrod);
        var group = Group("合成群", [a, b]);
        var lastPlan = SamplePlan().Take(4).Select((entry, index) => entry with { Status = index < 1 ? "completed" : index == 1 ? "in_progress" : "pending" }).ToArray();
        group.Work.Apply(List(View(a, "s1", 1, true, SampleFiles(), SamplePlan(), SampleSteps()),
            View(b, "s9", 4, false, [File("shared/README.md", "modified", 3, 1, 30), File("client/HarnessHub.Client/Views/Overview/OverviewPanel.xaml", "modified", 2, 2, 50)], lastPlan, [])), Owners(a, b));
        var (window, backdrop, panel) = Show(group, 380, 1180, "HarnessHub synthetic work panel all friends");
        try
        {
            var view = (SessionWorkView)panel.FindName("WorkView");
            var plans = (ItemsControl)view.FindName("PlanCards");
            Assert(plans.Items.Count == 2, "all scope did not show one plan card per friend");
            Assert(Descendants<TextBlock>(plans).Count(text => text.Text == "上次" && text.IsVisible) == 1, "last-known friend was not marked 上次");
            var lastRow = Descendants<Button>(plans).Single(button => button.DataContext is WorkPlanEntryViewModel { IsLastActive: true });
            Assert(!Descendants<FrameworkElement>(lastRow).Any(element => WorkMotion.GetHalo(element) && element.IsVisible), "a last-known step still animated");
            var files = (ListBox)view.FindName("FilesList");
            Assert(files.Items.OfType<WorkFileViewModel>().Count() == 8
                && files.Items.OfType<WorkFileGroupHeader>().Count() == 2
                && files.Items.OfType<WorkFileGroupHeader>().All(header => header.Owners.Count == 1),
                "unknown-source files from two friends were mixed into one group, or the merged list is wrong");
            AssertNoTextClipped(panel);
            Save(backdrop, screenshots, "work-all-friends.png");
        }
        finally { window.Close(); }

        // Narrow panel: still no overlap, names trimmed rather than pushed.
        var (narrow, narrowBackdrop, narrowPanel) = Show(group, 292, 1000, "HarnessHub synthetic work panel narrow");
        try
        {
            var view = (SessionWorkView)narrowPanel.FindName("WorkView");
            var files = (ListBox)view.FindName("FilesList");
            foreach (var row in Descendants<ListBoxItem>(files)) Assert(IsInside(row, files, narrowPanel), "narrow row overflowed");
            AssertNoTextClipped(narrowPanel);
            Save(narrowBackdrop, screenshots, "work-narrow.png");
        }
        finally { narrow.Close(); }
        Console.WriteLine("PASS: all-friends merge with owner marks, one card per friend, last-known 上次 without animation, narrow layout");
    }

    private static void CheckLongList(string? screenshots)
    {
        var a = Friend("合成长列表", Colors.CadetBlue, Colors.SteelBlue);
        var group = Group("合成长列表群", [a], direct: a);
        group.Work.SetScope(a.AgentId);
        var many = Enumerable.Range(0, 300).Select(index => File($"src/module{index % 17}/part{index:000}/File{index:000}.cs",
            (index % 4) switch { 0 => "added", 1 => "modified", 2 => "deleted", _ => "renamed" }, index % 9 == 0 ? null : index * 3 % 97, index % 7 == 0 ? null : index % 23,
            index * 7)).ToArray();
        group.Work.Apply(List(View(a, "s1", 1, true, many, [], [], truncated: true)), Owners(a));
        var (window, backdrop, panel) = Show(group, 360, 820, "HarnessHub synthetic work long list");
        try
        {
            var view = (SessionWorkView)panel.FindName("WorkView");
            var files = (ListBox)view.FindName("FilesList");
            Drain();
            var realized = Descendants<ListBoxItem>(files).Count();
            Assert(files.Items.OfType<WorkFileViewModel>().Count() == 300 && realized < 40 && !double.IsInfinity(files.MaxHeight) && files.ActualHeight >= 190,
                $"300 files were not virtualized (realized {realized}) or the list collapsed");
            Assert(((TextBlock)view.FindName("TruncatedNote")).IsVisible, "files_truncated note missing");
            // 2026-11-07 user: a scrollable inner list keeps the wheel, also at its ends; the page never moves underneath.
            var pageWheels = 0;
            var page = (ScrollViewer)panel.FindName("OverviewScroll");
            page.AddHandler(UIElement.MouseWheelEvent, new MouseWheelEventHandler((_, _) => pageWheels++), true);
            var inner = Descendants<ScrollViewer>(files).First();
            inner.ScrollToEnd();
            Drain();
            var end = inner.VerticalOffset;
            Wheel(files, -120);
            Drain();
            Assert(pageWheels == 0 && Math.Abs(inner.VerticalOffset - end) < .5, "the wheel at the end of the files list scrolled the page");
            Wheel(files, 120);
            Drain();
            Assert(pageWheels == 0 && inner.VerticalOffset < end - 1, "the wheel did not scroll the files list itself");
            inner.ScrollToTop();
            Drain();
            Wheel(files, 120);
            Drain();
            Assert(pageWheels == 0 && inner.VerticalOffset == 0, "the wheel at the top of the files list scrolled the page");
            Assert(!((ItemsControl)view.FindName("PlanCards")).IsVisible, "an empty plan showed a card");
            Save(backdrop, screenshots, "work-long-list.png");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: 300-file list stays virtualized and fills the panel; truncated note");
    }

    /// <summary>
    /// #11 &amp; #12: long step timelines (80 heavy items) open smoothly without eager detail instantiation,
    /// default every node type (command/thought/edit/tool/other) to a single-line summary preserving status
    /// and duration, lazily expand on click, and keep expanded state + scroll position across live refreshes.
    /// </summary>
    private static void CheckLongStepTimelinePerformanceAndUnifiedFolding()
    {
        var a = Friend("合成长步骤", Colors.CadetBlue, Colors.SteelBlue);
        var group = Group("合成长步骤群", [a], direct: a);
        group.Work.SetScope(a.AgentId);

        var heavyCommand = "dotnet test Hub/server/tests/HarnessHub.Server.Tests.csproj --filter " + new string('a', 3900);
        var heavyThought = "合成长思考第一行摘要：定位长活动列表初开卡顿与统一折叠。\n" + new string('思', 15800);
        var twentyPaths = Enumerable.Range(0, 20).Select(p => $"Hub/client/HarnessHub.Client/Views/Module{p:00}/File{p:00}.xaml").ToArray();

        ReceiverWorkItem[] BuildHeavyItems(int count) => Enumerable.Range(0, count).Select(index =>
        {
            var startMin = 90.0 - index * 0.5;
            if (index == 4) return Item("heavy-withheld", "thought", "completed", startMin, 2.5);
            return (index % 4) switch
            {
                0 => Item($"heavy-cmd-{index:00}", "command", index == count - 1 ? "running" : "completed", startMin, index == count - 1 ? null : 1.4 + (index % 5),
                    $"构建与检查命令 #{index:00} 完整标题用于验证单行省略", command: heavyCommand, exit: index == 8 ? 1 : 0),
                1 => Item($"heavy-thought-{index:00}", "thought", "completed", startMin, 3.2, text: heavyThought),
                2 => Item($"heavy-edit-{index:00}", "edit", "completed", startMin, 0.8, $"编辑多文件 #{index:00}", paths: twentyPaths, added: 120, removed: 18),
                _ => Item($"heavy-tool-{index:00}", index % 8 == 3 ? "tool" : "search", "completed", startMin, 0.6, $"调用工具与检索 #{index:00}",
                    paths: [$"Hub/client/File{index:00}.cs"])
            };
        }).ToArray();

        var initialItems = BuildHeavyItems(80);
        var step80 = new[] { new ReceiverWorkStep { PlanEntryId = "2", Items = initialItems, ItemsTruncated = true } };
        group.Work.Apply(List(View(a, "s-long", 1, true, SampleFiles(), SamplePlan(), step80)), Owners(a));

        var (window, _, panel) = Show(group, 420, 900, "HarnessHub synthetic long step timeline");
        try
        {
            var view = (SessionWorkView)panel.FindName("WorkView");
            var popup = (Popup)view.FindName("StepFlyout");
            var root = (FrameworkElement)view.FindName("FlyoutRoot");

            var openWatch = System.Diagnostics.Stopwatch.StartNew();
            view.OpenFlyout(group.Work.Plans[0].Entries[2]);
            Drain();
            openWatch.Stop();

            var stepItems = (ItemsControl)view.FindName("StepItems");
            var shown = (WorkPlanEntryViewModel)root.DataContext;
            var realized = Enumerable.Range(0, stepItems.Items.Count)
                .Count(i => stepItems.ItemContainerGenerator.ContainerFromIndex(i) is not null);
            var eagerTextBoxes = Descendants<TextBox>(stepItems).Count();
            var eagerPathLists = Descendants<ItemsControl>(stepItems).Count(c => c.Name == "PathsList");

            Console.WriteLine($"INFO: 80-item step flyout open={openWatch.ElapsedMilliseconds}ms, realized={realized}/{stepItems.Items.Count}, eagerTextBoxes={eagerTextBoxes}, eagerPathLists={eagerPathLists}");

            Assert(popup.IsOpen && stepItems.Items.Count == 80 && shown.Items.All(item => !item.IsExpanded),
                "80-item step flyout did not open with all items collapsed by default");
            Assert(eagerTextBoxes == 0 && eagerPathLists == 0,
                $"collapsed 80-item timeline eagerly constructed detail controls (TextBoxes={eagerTextBoxes}, PathsLists={eagerPathLists})");
            Assert(realized > 0 && realized < 40,
                $"80-item step timeline was not virtualized (realized {realized} of 80)");

            // 2026-12-10 Exia C14: opening a step lands on its newest activity at the bottom; reading history (scrolling up) stops following.
            var stepScroll = view.StepScrollViewer!;
            Assert(stepScroll.ScrollableHeight > 0 && stepScroll.VerticalOffset >= stepScroll.ScrollableHeight - 2,
                $"opening a long step did not land on its newest activity ({stepScroll.VerticalOffset:0.#}/{stepScroll.ScrollableHeight:0.#})");
            stepScroll.ScrollToTop();
            Drain();

            // Verify collapsed single-line summary preserves status, duration, ellipsis, and compact height.
            var visibleSummaries = Descendants<TextBlock>(stepItems).Where(t => t.Name == "SummaryLine" && t.IsVisible).ToArray();
            var visibleStatuses = Descendants<TextBlock>(stepItems).Where(t => t.Name == "StatusText" && t.IsVisible && !string.IsNullOrWhiteSpace(t.Text)).ToArray();
            var visibleDurations = Descendants<TextBlock>(stepItems).Where(t => t.Name == "SummaryDuration" && t.IsVisible && !string.IsNullOrWhiteSpace(t.Text)).ToArray();
            Assert(visibleSummaries.All(t => t.Inlines.OfType<System.Windows.Documents.Run>().Any(run => run.Name == "SummaryRun" && run.FontSize == 12))
                && visibleStatuses.All(t => t.FontSize == 10.5), "activity typography leaked into the shared overview timeline");
            Assert(visibleSummaries.Length > 0 && visibleSummaries.All(t => t.TextWrapping == TextWrapping.NoWrap && t.TextTrimming == TextTrimming.CharacterEllipsis)
                && visibleStatuses.Length == visibleSummaries.Length && visibleDurations.Length == visibleSummaries.Length,
                "collapsed timeline rows lost single-line ellipsis, status, or duration");
            var firstToggle = Descendants<ToggleButton>(stepItems).First(b => b.Name == "RowToggle");
            Assert(firstToggle.ActualHeight > 0 && firstToggle.ActualHeight < 52,
                $"collapsed single-line row is too tall ({firstToggle.ActualHeight:0.#} DIP)");

            // Withheld thought (index 4) cannot expand.
            var withheld = shown.Items[4];
            var withheldToggle = Descendants<ToggleButton>(stepItems).Single(b => b.Name == "RowToggle" && ReferenceEquals(b.DataContext, withheld));
            Assert(!withheld.CanExpand && !withheldToggle.IsEnabled, "withheld thought should not be expandable");

            // Click-to-expand and collapse across command, thought, edit (20 paths), and tool/other.
            var cmd0 = shown.Items[0];
            var cmdToggle = Descendants<ToggleButton>(stepItems).Single(b => b.Name == "RowToggle" && ReferenceEquals(b.DataContext, cmd0));
            Toggle(cmdToggle);
            Drain();
            Assert(cmd0.IsExpanded && cmd0.ExpandedContent is not null
                && Descendants<TextBox>(stepItems).Count(b => b.Name == "CommandText" && b.Text == heavyCommand) == 1,
                "expanding command #0 did not lazily instantiate its full 4KB command");
            Toggle(cmdToggle);
            Drain();
            Assert(!cmd0.IsExpanded && cmd0.ExpandedContent is null && Descendants<TextBox>(stepItems).Count() == 0,
                "collapsing command #0 did not release its TextBox");

            var thought1 = shown.Items[1];
            var thoughtToggle = Descendants<ToggleButton>(stepItems).Single(b => b.Name == "RowToggle" && ReferenceEquals(b.DataContext, thought1));
            Toggle(thoughtToggle);
            Drain();
            Assert(thought1.IsExpanded && Descendants<TextBox>(stepItems).Count(b => b.Name == "ThoughtText" && b.Text == heavyThought) == 1,
                "expanding thought #1 did not lazily instantiate its full 16KB text");
            Toggle(thoughtToggle);
            Drain();
            Assert(!thought1.IsExpanded && Descendants<TextBox>(stepItems).Count() == 0,
                "collapsing thought #1 did not release its TextBox");

            var edit2 = shown.Items[2];
            var editToggle = Descendants<ToggleButton>(stepItems).Single(b => b.Name == "RowToggle" && ReferenceEquals(b.DataContext, edit2));
            Toggle(editToggle);
            Drain();
            var editPaths = Descendants<ItemsControl>(stepItems).Single(c => c.Name == "PathsList");
            Assert(edit2.IsExpanded && editPaths.Items.Count == 20,
                $"expanding edit #2 did not lazily instantiate its 20 paths ({editPaths.Items.Count})");

            var tool3 = shown.Items[3];
            var toolToggle = Descendants<ToggleButton>(stepItems).Single(b => b.Name == "RowToggle" && ReferenceEquals(b.DataContext, tool3));
            Toggle(toolToggle);
            Drain();
            Assert(tool3.IsExpanded && Descendants<TextBlock>(stepItems).Any(t => t.Name == "ExpandedTitle" && ReferenceEquals(t.DataContext, tool3)),
                "expanding tool #3 did not lazily instantiate its expanded details");

            // Keep command #0, edit #2, and tool #3 expanded, scroll mid-list, and apply a live refresh (+1 item).
            Toggle(cmdToggle);
            Drain();
            stepScroll.ScrollToVerticalOffset(320);
            Drain();
            var offsetBefore = stepScroll.VerticalOffset;
            var unchangedSlotItemBefore = ((StableSlot)stepItems.Items[10]).Item;
            Assert(offsetBefore > 100, $"step timeline did not scroll to mid-list ({offsetBefore:0.#})");

            var step81 = new[] { new ReceiverWorkStep { PlanEntryId = "2", Items = BuildHeavyItems(81), ItemsTruncated = true } };
            var refreshWatch = System.Diagnostics.Stopwatch.StartNew();
            group.Work.Apply(List(View(a, "s-long", 2, true, SampleFiles(), SamplePlan(), step81)), Owners(a));
            Drain();
            refreshWatch.Stop();
            Console.WriteLine($"INFO: 80->81 live refresh={refreshWatch.ElapsedMilliseconds}ms, scrollBefore={offsetBefore:0.#}, scrollAfter={stepScroll.VerticalOffset:0.#}");

            var refreshed = (WorkPlanEntryViewModel)root.DataContext;
            Assert(popup.IsOpen && stepItems.Items.Count == 81, "live refresh closed or failed to append item #81");
            Assert(refreshed.Items[0].IsExpanded && refreshed.Items[2].IsExpanded && refreshed.Items[3].IsExpanded,
                "live refresh lost expanded state for command/edit/tool items");
            Assert(stepScroll.VerticalOffset > 100,
                $"live refresh reset the mid-list scroll position ({offsetBefore:0.#} -> {stepScroll.VerticalOffset:0.#})");
            Assert(ReferenceEquals(((StableSlot)stepItems.Items[10]).Item, unchangedSlotItemBefore),
                "unchanged item #10 was unnecessarily rebound on live refresh");
            // Back at the bottom the newest activity is followed again as new rows arrive (no extra button).
            stepScroll.ScrollToEnd();
            Drain();
            var step82 = new[] { new ReceiverWorkStep { PlanEntryId = "2", Items = BuildHeavyItems(82), ItemsTruncated = true } };
            group.Work.Apply(List(View(a, "s-long", 3, true, SampleFiles(), SamplePlan(), step82)), Owners(a));
            Drain();
            Assert(stepItems.Items.Count == 82 && stepScroll.ScrollableHeight > 0 && stepScroll.VerticalOffset >= stepScroll.ScrollableHeight - 2,
                $"a step followed at the bottom did not track its newest activity ({stepScroll.VerticalOffset:0.#}/{stepScroll.ScrollableHeight:0.#})");
            view.CloseFlyout(false);
        }
        finally { window.Close(); }

        // Also verify ActivityFlyoutView (pill activity timeline) virtualizes an 80-item list with 0 eager TextBoxes.
        var flyoutGroup = Group("合成药丸长活动群", [a]);
        Responding(a);
        flyoutGroup.Work.Apply(List(View(a, "s-long", 1, true, SampleFiles(), SamplePlan(), step80)), Owners(a));
        flyoutGroup.Thinking.Update([a]);
        var chat = new ChatView { DataContext = new ChatFixture(flyoutGroup) };
        var chatWindow = new Window
        {
            Content = chat, Width = 860, Height = 560, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic long activity flyout"
        };
        chatWindow.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        chatWindow.Show();
        try
        {
            Drain();
            var bar = (FrameworkElement)chat.FindName("ActivityBar");
            var pill = Descendants<Grid>(bar).First(grid => grid.Name == "ActivityRow");
            var flyoutWatch = System.Diagnostics.Stopwatch.StartNew();
            Invoke(Descendants<Button>(pill).Single(button => button.Name == "ActivityNow"));
            Drain();
            flyoutWatch.Stop();
            var activityFlyout = (Popup)chat.FindName("ActivityFlyout");
            var flyoutView = (ActivityFlyoutView)chat.FindName("ActivityFlyoutContent");
            var activityItems = (ItemsControl)flyoutView.FindName("ActivityItems");
            var flyoutRealized = Enumerable.Range(0, activityItems.Items.Count)
                .Count(i => activityItems.ItemContainerGenerator.ContainerFromIndex(i) is not null);
            var flyoutEagerTextBoxes = Descendants<TextBox>(activityItems).Count();
            Console.WriteLine($"INFO: 80-item activity flyout open={flyoutWatch.ElapsedMilliseconds}ms, realized={flyoutRealized}/{activityItems.Items.Count}, eagerTextBoxes={flyoutEagerTextBoxes}");
            Assert(activityFlyout.IsOpen && activityItems.Items.Count == 80 && flyoutRealized > 0 && flyoutRealized < 40 && flyoutEagerTextBoxes == 0,
                $"80-item activity flyout was not virtualized or eagerly built TextBoxes (realized={flyoutRealized}, textBoxes={flyoutEagerTextBoxes})");
            chat.CloseActivityFlyout(restoreFocus: false);
        }
        finally
        {
            flyoutGroup.Thinking.Reset();
            chatWindow.Close();
        }

        Console.WriteLine("PASS: 80-item step/activity timelines open fast, stay virtualized with 0 eager detail controls, fold all node types to single-line summaries, lazily expand on click, and keep expansion + scroll + unchanged slots on live refresh");
    }

    internal static void CheckWorkUpdates()
    {
        CheckProjection();
        var members = Enumerable.Range(0, 12).Select(i => Friend($"Synthetic {i}", Colors.Teal, Colors.CadetBlue)).ToArray();
        var owners = Owners(members);
        var work = new ConversationWorkViewModel();
        var views = members.Select(m => View(m, "s1", 1, true, [], SamplePlan(), SampleSteps())).ToArray();
        work.Apply(List(views), owners);
        var before = work.Plans.ToDictionary(p => p.Owner.AgentId);
        views[0] = views[0] with { Revision = 2 };
        work.Apply(List(views), owners);
        Assert(work.Plans.Count(p => ReferenceEquals(p, before[p.Owner.AgentId])) == 11
            && work.FindPlan(views[0].AgentId) != before[views[0].AgentId], "one revision must replace only its own plan");
        views[1] = views[1] with { Current = false };
        views[2] = views[2] with { SessionKey = "s2" };
        views[3] = views[3] with { BranchId = Guid.NewGuid() };
        views[4] = views[4] with { ReceivedAt = Now.AddMinutes(1) };
        work.Apply(List(views), owners);
        Assert(views.Skip(1).Take(4).All(v => work.FindPlan(v.AgentId) != before[v.AgentId])
            && work.FindPlan(views[1].AgentId)!.IsLastKnown, "a changed owner, route or receipt retained stale work");
        work.Apply(List(views[5] with { Snapshot = views[5].Snapshot with
            { Files = [File("partial", "modified", 0, null, 1)] } }), owners);
        Assert(!work.Plans.Single().ShowOwner && work.AddedTotal == 0 && work.RemovedTotal is null
            && work.TotalsPartial && !work.HasDiffBar, "single-owner layout or partial totals are stale");
        CheckCompactFilesTile();
        Console.WriteLine("PASS: one of 12 plans changed, scope and session changes applied, zero and unknown totals preserved");
    }

    private static void CheckCompactFilesTile()
    {
        var owner = Friend("合成磁贴", Colors.CadetBlue, Colors.SteelBlue);
        var group = Group("合成改动文件", [owner], direct: owner);
        var view = new SessionWorkView
        {
            DataContext = group.Work,
            Group = group,
            CompactFilesTile = true,
            Height = 216,
            VerticalAlignment = VerticalAlignment.Top
        };
        var window = new Window { Content = view, Width = 360, Height = 400, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            Drain();
            var header = (FrameworkElement)view.FindName("FilesHeader");
            var count = (TextBlock)view.FindName("FileCount");
            var files = (ListBox)view.FindName("FilesList");
            var added = (TextBlock)view.FindName("AddedTotal");
            Assert(header.IsVisible && count.Text == "0" && !added.IsVisible
                && !((FrameworkElement)view.FindName("EmptyCard")).IsVisible,
                "the empty compact tile did not retain its heading and zero count");

            var changes = Enumerable.Range(0, 32).Select(index => File($"合成/{index}.txt", "modified", 1, 0, index)).ToArray();
            group.Work.Apply(List(View(owner, "s1", 1, true, changes, SamplePlan(), SampleSteps())), Owners(owner));
            Drain();
            var inner = Descendants<ScrollViewer>(files).First();
            Assert(files.IsVisible && inner.ScrollableHeight > 0 && Bounds(files, view).Bottom <= view.ActualHeight + .5
                && !((FrameworkElement)view.FindName("PlanCards")).IsVisible,
                "the compact file list was not bounded and independently scrollable");
            Wheel(files, -120);
            Drain();
            Assert(inner.VerticalOffset > 0, "the compact file list did not handle the wheel without a parent ScrollViewer");

            view.Height = 44;
            view.CompactFilesCollapsed = true;
            Drain();
            Assert(header.IsVisible && count.Text == "32" && Bounds(header, view).Bottom <= view.ActualHeight + .5
                && !files.IsVisible && !added.IsVisible, "the collapsed compact tile did not keep just the heading and count");

            view.Height = 216;
            view.CompactFilesCollapsed = false;
            Drain();
            Assert(files.IsVisible && inner.ScrollableHeight > 0 && added.IsVisible, "the compact tile did not restore its scrollable contents");
            var plans = (ItemsControl)view.FindName("PlanCards");
            Assert(group.Work.Plans.Count > 0 && plans.Items.Count == 0, "the files tile retained hidden plans");
            view.CompactFilesTile = false;
            Drain();
            Assert(plans.Items.Count == group.Work.Plans.Count, "showing plans did not restore current rows");
            view.ShowsPlans = false;
            Drain();
            Assert(plans.Items.Count == 0, "disabling plan cards left their templates bound");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: the compact files tile has a bounded internal scroll and a header-only state");
    }

    private static void CheckEmptyAndNoPlan(string? screenshots)
    {
        var a = Friend("合成空", Colors.CadetBlue, Colors.SteelBlue);
        var group = Group("合成空群", [a], direct: a);
        group.Work.SetScope(a.AgentId);
        var (window, backdrop, panel) = Show(group, 360, 640, "HarnessHub synthetic work empty");
        try
        {
            var view = (SessionWorkView)panel.FindName("WorkView");
            var empty = (FrameworkElement)view.FindName("EmptyCard");
            Assert(empty.IsVisible && !((FrameworkElement)view.FindName("FilesCard")).IsVisible && !((FrameworkElement)view.FindName("PlanCards")).IsVisible,
                "no snapshot did not show the tidy empty state");
            Save(backdrop, screenshots, "work-empty.png");
            group.Work.Apply(List(View(a, "s1", 1, true, [], [], [])), Owners(a));
            Drain();
            Assert(empty.IsVisible && group.Work.EmptyText.Contains("还没有改动", StringComparison.Ordinal), "an empty snapshot was not the session-empty text");
            group.Work.Apply(List(View(a, "s1", 2, true, SampleFiles().Take(3).ToArray(), [], [])), Owners(a));
            Drain();
            Assert(!empty.IsVisible && ((FrameworkElement)view.FindName("FilesCard")).IsVisible && !((FrameworkElement)view.FindName("PlanCards")).IsVisible,
                "no-plan snapshot did not show files only");
            Save(backdrop, screenshots, "work-no-plan.png");

            var update = View(a, "s1", 2, true, [], [], []) with { ReceivedAt = Now.AddSeconds(1) };
            const string command = "dotnet build 合成.csproj\n  # 第二行\n\nWrite-Output '结束'";
            update = update with { Snapshot = update.Snapshot with { UnplannedActivity = new()
            {
                Items = [
                    Item("unplanned-1", "command", "completed", 3, 0.4, command: "echo fixture"),
                    Item("unplanned-2", "read", "running", 2, null, paths: ["合成/readme.md"]),
                    Item("unplanned-3", "command", "running", 1, null, command: command)
                ],
                ItemsTruncated = true
            } } };
            group.Work.Apply(List(update), Owners(a));
            Drain();
            var card = group.Work.Plans.Single();
            Assert(!card.HasPlan && card.Entries.Count == 0 && card.UnplannedActivity is { HasActivity: true, IsPlanStep: false },
                "unplanned activity was lost or counted as a plan step");
            var plans = (ItemsControl)view.FindName("PlanCards");
            var button = Descendants<Button>(plans).Single(item => item.Name == "UnplannedActivityButton");
            Assert(button.IsVisible && !Descendants<TextBlock>(plans).Any(item => item.Name == "StepHeadline")
                && Descendants<TextBlock>(plans).Single(item => item.Name == "PlanStateText").IsVisible,
                "the unplanned entry was hidden, displayed fake step progress or lost its state line");
            // 2026-11-07 user: “只要频繁在活动就肯定会有抖动”: the running operation lives in the activity bar above the composer and
            // in the popped-out window; 全景 keeps only the (newest first) execution history.
            Assert(!Descendants<Border>(plans).Any(item => item.Name == "UnplannedRunningActivity")
                && card.UnplannedActivity is { HasRunningActivity: true, RunningCount: 2 }
                && Descendants<HubIcon>(button).All(icon => icon.Kind != "ChevronRight"),
                "全景 still embeds the running operation, lost the running count, or the pop-out button had a chevron");
            Save(backdrop, screenshots, "work-unplanned-running.png");
            var timelineOrder = card.UnplannedActivity!.Items.Select(item => item.Id).ToArray();
            Assert(timelineOrder.SequenceEqual(["unplanned-1", "unplanned-2", "unplanned-3"]) && card.UnplannedActivity.CurrentActivity?.Id == "unplanned-3",
                "unplanned timeline is not oldest first or does not highlight the newest running item");
            view.SetCollapsed(a.AgentId!.Value, true);
            Drain();
            Assert(!Descendants<ContentControl>(plans).Single(item => item.Name == "InlineUnplannedTimeline").IsVisible
                && !Descendants<Border>(plans).Any(item => item.Name == "UnplannedRunningActivity" && item.IsVisible),
                "folding unplanned activity left the timeline or a running block in the card");
            Save(backdrop, screenshots, "work-unplanned-collapsed.png");
            view.SetCollapsed(a.AgentId!.Value, false);
            Drain();
            var inline = Descendants<ContentControl>(plans).Single(item => item.Name == "InlineUnplannedTimeline");
            var items = Descendants<ItemsControl>(inline).Single(item => item.Name == "UnplannedItems");
            // A history too short to scroll hands the wheel to the page instead of swallowing it.
            var pageWheels = 0;
            ((ScrollViewer)panel.FindName("OverviewScroll")).AddHandler(UIElement.MouseWheelEvent, new MouseWheelEventHandler((_, _) => pageWheels++), true);
            var timelineScroll = Descendants<ScrollViewer>(items).First();
            if (timelineScroll.ScrollableHeight <= 0.5)
            {
                Wheel(timelineScroll, -120);
                Drain();
                Assert(pageWheels == 1, "a timeline that cannot scroll swallowed the wheel");
            }
            Assert(inline.IsVisible && items.Items.Count == 3 && !Descendants<Thumb>(plans).Single(item => item.Name == "WorkSectionDivider").IsVisible,
                "unplanned activity should expand without a divider when there is no plan");

            Invoke(button);
            Drain();
            var detached = window.OwnedWindows.Cast<Window>().Single();
            Assert(detached.IsVisible && !inline.IsVisible
                && Descendants<ItemsControl>(detached).Single(item => item.Name == "UnplannedItems").Items.Count == 3,
                "popping out did not move the activity timeline out of the panel");
            // The pop-out window keeps the running operation on top: full command, running count, a ticking clock.
            var running = Descendants<Border>(detached).Single(item => item.Name == "UnplannedRunningActivity");
            var commandBox = Descendants<TextBox>(running).Single(item => item.Name == "UnplannedCommand");
            var elapsed = Descendants<TextBlock>(running).Single(item => item.Name == "UnplannedElapsed");
            Assert(running.IsVisible && !Descendants<Button>(running).Any()
                && Descendants<TextBlock>(running).Any(text => text.IsVisible && text.Text.Contains("另有 1 项运行中", StringComparison.Ordinal)),
                "the window's running block was collapsible or missed the running count");
            commandBox.SelectAll();
            Assert(commandBox.IsVisible && commandBox.IsReadOnly && commandBox.Text == command && commandBox.SelectedText == command
                && commandBox.VerticalScrollBarVisibility == ScrollBarVisibility.Auto && commandBox.MaxHeight < double.PositiveInfinity,
                "the window's command was incomplete, unselectable, or unbounded");
            commandBox.Select(0, 0);
            var elapsedBefore = elapsed.Text;
            WaitFor(() => elapsed.Text != elapsedBefore);
            Assert(elapsed.Text.StartsWith("已运行 ", StringComparison.Ordinal), "the window's clock did not tick");
            Escape(detached);
            Invoke(button);
            Drain();
            Assert(detached.IsVisible && window.OwnedWindows.Count == 1 && !inline.IsVisible,
                "Escape or a repeat click dismissed or duplicated the activity window");

            group.Work.Apply(List(update with { Revision = 3, Current = false }), Owners(a));
            Drain();
            Assert(detached.IsVisible && detached.Content is WorkPlanEntryViewModel { StatusLabel: "上次记录" }
                && !Descendants<Border>(detached).Single(item => item.Name == "UnplannedRunningActivity").IsVisible,
                "the detached timeline did not refresh as last known");
            detached.Close();
            Drain();
            Assert(Descendants<ContentControl>(plans).Single(item => item.Name == "InlineUnplannedTimeline").IsVisible,
                "closing the activity window did not restore the inline timeline");

            var both = View(a, "s1", 4, true, [], SamplePlan(), SampleSteps());
            both = both with { Snapshot = both.Snapshot with { UnplannedActivity = update.Snapshot.UnplannedActivity } };
            group.Work.Apply(List(both), Owners(a));
            Drain();
            var divider = Descendants<Thumb>(plans).Single(item => item.Name == "WorkSectionDivider");
            var steps = Descendants<ScrollViewer>(plans).Single(item => item.Name == "PlanEntriesScroll");
            inline = Descendants<ContentControl>(plans).Single(item => item.Name == "InlineUnplannedTimeline");
            var before = new Vector(steps.ActualHeight, inline.ActualHeight);
            Assert(divider.IsVisible && before.X > 88, "the plan and expanded activity did not expose a resize boundary");
            divider.RaiseEvent(new DragDeltaEventArgs(0, -24) { RoutedEvent = Thumb.DragDeltaEvent });
            Drain();
            Assert(Math.Abs(steps.ActualHeight - before.X + 24) < 1 && Math.Abs(inline.ActualHeight - before.Y - 24) < 1,
                "dragging the boundary did not redistribute the height");
            group.Work.Apply(List(both with { Revision = 5 }), Owners(a));
            Drain();
            steps = Descendants<ScrollViewer>(plans).Single(item => item.Name == "PlanEntriesScroll");
            inline = Descendants<ContentControl>(plans).Single(item => item.Name == "InlineUnplannedTimeline");
            Assert(Math.Abs(steps.ActualHeight - before.X + 24) < 1 && Math.Abs(inline.ActualHeight - before.Y - 24) < 1,
                "a refresh reset the dragged height");
            // The card's bottom edge grows the execution history, the steps keep their height.
            var cardGrip = Descendants<Thumb>(plans).Single(item => item.Name == "CardResizeGrip");
            var stepsBefore = steps.ActualHeight;
            var activityBefore = inline.ActualHeight;
            cardGrip.RaiseEvent(new DragDeltaEventArgs(0, 40) { RoutedEvent = Thumb.DragDeltaEvent });
            Drain();
            Assert(cardGrip.IsVisible && Math.Abs(inline.ActualHeight - activityBefore - 40) < 1 && Math.Abs(steps.ActualHeight - stepsBefore) < 1,
                "the card edge did not grow the execution history alone");

            Invoke(Descendants<Button>(plans).Single(item => item.Name == "UnplannedActivityButton"));
            Drain();
            Assert(!Descendants<Thumb>(plans).Single(item => item.Name == "WorkSectionDivider").IsVisible,
                "the divider remained visible while the timeline was detached");
            group.Work.Apply(List(update with { SessionKey = "s2" }), Owners(a));
            Drain();
            Assert(window.OwnedWindows.Count == 0 && Descendants<ContentControl>(plans).Single(item => item.Name == "InlineUnplannedTimeline").IsVisible,
                "replacing the session left the old window open or the new inline timeline collapsed");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: empty and no-plan states, expanded unplanned timeline, detached window and refresh, dock on close, and resizable work sections");
    }

    /// <summary>session-tasks.md: current task (声明 / 推断), task-only cards, the history flyout and its refresh behaviour.</summary>
    private static void CheckTaskHistory(string? screenshots)
    {
        var a = Friend("合成甲", Colors.CadetBlue, Colors.SteelBlue);
        var b = Friend("合成乙", Colors.Coral, Colors.Goldenrod);

        // Projection: a declared current task over the plan, three finished tasks, unknown step counts stay blank.
        var work = new ConversationWorkViewModel();
        var tasks = Tasks(a, SessionTask(a, "合成：实现任务历史", "active", "declared", 2, steps: (8, 2)),
            SessionTask(a, "合成：阅读契约", "completed", "inferred", 50, ended: 40, steps: (3, 3), plan: true),
            SessionTask(a, "合成：旧方案", "replaced", "declared", 90, ended: 50),
            SessionTask(a, "合成：上次的会话", "interrupted", "inferred", 200, ended: 150, steps: (4, 1), previous: true));
        work.Apply(List(View(a, "s1", 1, true, [], SamplePlan(), [])), Owners(a), tasks);
        var card = work.Plans.Single();
        Assert(card.CurrentTask is { Title: "合成：实现任务历史", OriginLabel: "声明", IsActive: true } && card.HasPlan && card.HistoryCountText == "3",
            "the current task or history count is wrong");
        Assert(card.History.Select(task => task.Status).SequenceEqual(["completed", "replaced", "interrupted"]), "history is not newest first or includes the current task");
        Assert(card.History[1].StepsText.Length == 0 && !card.History[1].HasSteps && card.History[0].StepsText == "3/3 步", "unknown steps showed as 0/0");
        Assert(card.History[0].IsInferred && card.History[0].OriginLabel == "推断" && card.History[2].IsPreviousSession && card.History[0].HasEntries,
            "inferred / previous-session / plan snapshot lost");
        Assert(card.AccessibleName.Contains("当前任务：合成：实现任务历史（声明）", StringComparison.Ordinal) && card.AccessibleName.Contains("任务历史 3 项", StringComparison.Ordinal),
            "the card's UIA name does not mention the task and history");
        var signature = work.Signature;
        work.Apply(List(View(a, "s1", 1, true, [], SamplePlan(), [])), Owners(a),
            tasks with { Items = tasks.Items.Select((item, index) => index == 0 ? item with { UpdatedAt = item.UpdatedAt.AddSeconds(1) } : item).ToArray() });
        Assert(work.Signature != signature, "a task update did not change the read signature");

        // A friend with tasks but no work snapshot still gets a card, without "Step 0 of 0".
        work.Apply(List(View(a, "s1", 1, true, [], SamplePlan(), [])), Owners(a, b), Tasks(b, SessionTask(b, "合成：只有历史", "completed", "declared", 30, ended: 10)));
        var only = work.Plans.Single(plan => plan.Owner.AgentId == b.AgentId);
        Assert(!only.HasPlan && only.StateText == "还没有任务清单" && only.HasHistory && !only.HasCurrentTask && !only.IsLastKnown,
            "a task-only friend lost its history or claimed a plan");

        // Panel: header block, history button, flyout open / Escape / refresh / stale close.
        var group = Group("合成私聊", [a], direct: a);
        group.Work.SetScope(a.AgentId);
        group.Work.Apply(List(View(a, "s1", 1, true, SampleFiles().Take(2).ToArray(), SamplePlan(), SampleSteps())), Owners(a), tasks);
        var (window, backdrop, panel) = Show(group, 380, 1000, "HarnessHub synthetic work tasks");
        try
        {
            var view = (SessionWorkView)panel.FindName("WorkView");
            var plans = (ItemsControl)view.FindName("PlanCards");
            var block = Descendants<Border>(plans).First(border => border.Name == "CurrentTaskBlock");
            Assert(block.IsVisible && System.Windows.Automation.AutomationProperties.GetName(block).StartsWith("当前任务：合成：实现任务历史", StringComparison.Ordinal),
                "current task block missing or unnamed");
            var ring = Descendants<Grid>(plans).First(grid => grid.Name == "ProgressRing");
            Assert(Math.Abs((Bounds(block, panel).Top + Bounds(block, panel).Bottom) / 2 - (Bounds(ring, panel).Top + Bounds(ring, panel).Bottom) / 2) <= 1,
                "the progress ring is not vertically centred on the current task");
            var history = Descendants<Button>(plans).First(button => button.Name == "HistoryButton");
            Assert(history.IsVisible && System.Windows.Automation.AutomationProperties.GetName(history) == "任务历史，3 项", "history button missing or unnamed");
            AssertNoTextClipped(panel);
            Save(backdrop, screenshots, "work-task-current.png");

            Invoke(history);
            Drain();
            var popup = (Popup)view.FindName("HistoryFlyout");
            var items = (ItemsControl)view.FindName("HistoryItems");
            Assert(popup.IsOpen && view.IsHistoryOpen && items.Items.Count == 3, "history button did not open the history flyout");
            var first = (SessionTaskViewModel)items.Items[0];
            first.IsExpanded = true;
            Pause(250);
            Assert(Descendants<ToggleButton>(items).Count(toggle => toggle.Name == "Row" && !string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetName(toggle))) == 3,
                "history rows are missing or unnamed");
            Save((FrameworkElement)popup.Child, screenshots, "work-task-history.png");

            // Same history on refresh: rows (and the expansion) stay as they are; a new finished task rebinds and keeps it.
            group.Work.Apply(List(View(a, "s1", 2, true, SampleFiles().Take(2).ToArray(), SamplePlan(), SampleSteps())), Owners(a), tasks);
            Drain();
            Assert(ReferenceEquals(((FrameworkElement)view.FindName("HistoryRoot")).DataContext is WorkPlanViewModel shown ? shown.History[0] : null, first),
                "an unchanged history was rebuilt");
            var grown = tasks with { Items = [.. tasks.Items, SessionTask(a, "合成：更早的任务", "abandoned", "declared", 400, ended: 380)] };
            group.Work.Apply(List(View(a, "s1", 3, true, SampleFiles().Take(2).ToArray(), SamplePlan(), SampleSteps())), Owners(a), grown);
            Drain();
            Assert(popup.IsOpen && items.Items.Count == 4 && ((SessionTaskViewModel)items.Items[0]).IsExpanded && ((SessionTaskViewModel)items.Items[0]).TaskId == first.TaskId,
                "a grown history did not refresh in place or lost the expanded row");
            WithPalette("Dark", () => { if (!popup.IsOpen) view.OpenHistory(group.Work.Plans[0]); Pause(200);
                Save((FrameworkElement)popup.Child, screenshots, "work-task-history-dark.png"); });
            WithPalette("HighContrast", () => { if (!popup.IsOpen) view.OpenHistory(group.Work.Plans[0]); Pause(200);
                Save((FrameworkElement)popup.Child, screenshots, "work-task-history-highcontrast.png"); }, fluent: false);

            // Swapping palettes may deactivate the popup's window; reopen before the keyboard check.
            if (!popup.IsOpen) view.OpenHistory(group.Work.Plans[0]);
            Drain();
            Pause(150);
            Escape((FrameworkElement)view.FindName("HistoryRoot"));
            Assert(!popup.IsOpen, "Escape did not close the history flyout");
            // Refreshes rebuild the cards: use the button that is in the tree now.
            history = Descendants<Button>(plans).First(button => button.Name == "HistoryButton");
            Assert(System.Windows.Automation.AutomationProperties.GetName(history) == "任务历史，4 项", "the history button did not follow the grown history");
            Invoke(history);
            Drain();
            Assert(popup.IsOpen, "history did not reopen");
            group.Work.Clear();
            Drain();
            Assert(!popup.IsOpen, "clearing the panel left a stale history open");

            // Inferred current task and a task-only card (no plan) in the panel.
            group.Work.Apply(List(View(a, "s1", 4, true, [], [], [])), Owners(a),
                Tasks(a, SessionTask(a, "合成：推断出的任务", "active", "inferred", 1), SessionTask(a, "合成：做完了", "completed", "declared", 20, ended: 5)));
            Drain();
            var inferredBlock = Descendants<Border>(plans).First(border => border.Name == "CurrentTaskBlock");
            Assert(inferredBlock.IsVisible && Descendants<TextBlock>(inferredBlock).Any(text => text.Name == "OriginText" && text.Text == "推断")
                && !Descendants<TextBlock>(plans).Any(text => text.Name == "StepHeadline"), "inferred task or no-plan card rendered wrong");
            AssertNoTextClipped(panel);
            Save(backdrop, screenshots, "work-task-inferred-no-plan.png");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: session tasks: current task header (声明/推断), history flyout (open/Escape/refresh in place/stale close), task-only card, dark/high-contrast");
    }

    /// <summary>
    /// 2026-12-10 Exia C14: the friend's details window starts with the task list (no running-operation strip on top), the plan card
    /// keeps only the current task and a vertically centred progress ring, and a step opened from it lands on its newest activity.
    /// </summary>
    private static void CheckActivityDetailWindow(string? screenshots)
    {
        var a = Friend("合成好友", Colors.CadetBlue, Colors.SteelBlue);
        var group = Group("合成详情群", [a], direct: a);
        a.UpdateConnection(1, DateTimeOffset.UtcNow, false);
        Responding(a, nativeProgressAt: DateTimeOffset.UtcNow.AddSeconds(-3));
        group.Thinking.Update([a]);
        var tasks = Tasks(a, SessionTask(a, "合成：实现任务历史", "active", "declared", 2, steps: (8, 2)));
        var recent = SampleSteps();
        ReceiverWorkStep[] DetailSteps(int added = 0) =>
        [
            recent[0],
            recent[1] with
            {
                Items = Enumerable.Range(0, 18).Select(index => Item($"earlier-{index}", "read", "completed",
                        26 - index, 0.1, $"Synthetic earlier activity {index + 1}"))
                    .Concat(recent[1].Items)
                    .Concat(Enumerable.Range(1, added).Select(index => Item($"new-{index}", "read", "completed",
                        0.1 / index, 0.01, $"Synthetic appended activity {index}"))).ToArray()
            }
        ];
        void ApplyDetail(long revision, int added = 0) => group.Work.Apply(
            List(View(a, "s1", revision, true, SampleFiles().Take(2).ToArray(), SamplePlan(), DetailSteps(added))),
            Owners(a), tasks);
        ApplyDetail(1);
        var (window, _, _) = Show(group, 380, 700, "HarnessHub synthetic details owner");
        try
        {
            HarnessHub.Client.Views.Chat.ActivityDetailWindow.Open(group, a, window);
            Drain();
            var detail = Application.Current.Windows.OfType<HarnessHub.Client.Views.Chat.ActivityDetailWindow>().Single(w => ReferenceEquals(w.Model.Member, a));
            try
            {
                var view = (SessionWorkView)detail.FindName("WorkView");
                Pause(250);
                var plans = (ItemsControl)view.FindName("PlanCards");
                var block = Descendants<Border>(plans).First(border => border.Name == "CurrentTaskBlock");
                var ring = Descendants<Grid>(plans).First(grid => grid.Name == "ProgressRing");
                Assert(detail.FindName("RunningBlock") is null && block.IsVisible && ring.IsVisible
                    && !Descendants<TextBlock>(plans).Any(text => text.Name == "StepHeadline")
                    && !Descendants<TextBlock>(plans).First(text => text.Name == "PlanStateText").IsVisible,
                    "the details window still shows the top activity strip or the plan card repeats progress / failure text");
                Assert(Math.Abs((Bounds(block, detail).Top + Bounds(block, detail).Bottom) / 2 - (Bounds(ring, detail).Top + Bounds(ring, detail).Bottom) / 2) <= 1,
                    "the progress ring is not vertically centred on the current task in the details window");
                var status = (TextBlock)detail.FindName("StateText");
                var stop = (Button)detail.FindName("StopButton");
                var minimize = (Button)detail.FindName("DetailMinimize");
                Assert(status.Text == a.RuntimeCard.StatusLine && status.Text == Loc.T("Usage.0033"),
                    "work details status diverges from the shared friend status");
                Assert(Bounds(minimize, detail).Left - Bounds(stop, detail).Right >= 5.5,
                    "stop and minimize buttons have no coordinated gap");
                Save((FrameworkElement)detail.FindName("DetailSurface"), screenshots, "c14-detail-window.png");
                var activeRow = Descendants<Button>(plans).Single(button => button.DataContext is WorkPlanEntryViewModel { IsActive: true });
                activeRow.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, activeRow));
                Drain();
                Pause(300);
                var popup = (Popup)view.FindName("StepFlyout");
                var items = (ItemsControl)view.FindName("StepItems");
                var scroll = view.StepScrollViewer!;
                bool AtBottom() => scroll.ScrollableHeight > 0 && scroll.VerticalOffset >= scroll.ScrollableHeight - 2;
                Assert(popup.IsOpen && items.Items.Count == 26 && AtBottom(),
                    $"the actual details step did not open at the newest activity ({scroll.VerticalOffset:0.#}/{scroll.ScrollableHeight:0.#})");
                Save((FrameworkElement)popup.Child, screenshots, "c14-detail-step-activity.png");

                var failedRow = Descendants<ToggleButton>(items).Single(button =>
                    button.Name == "RowToggle" && button.DataContext is WorkItemViewModel { Status: "failed" });
                Toggle(failedRow);
                Drain();
                Assert(Descendants<TextBlock>(items).Any(text => text.Name == "ExitText" && text.IsVisible && text.Text.EndsWith("1", StringComparison.Ordinal))
                    && Descendants<TextBox>(items).Any(text => text.Name == "CommandText" && text.IsVisible && text.Text.Contains("dotnet build", StringComparison.Ordinal)),
                    "the actual details step lost the failed command or its exit code");
                Save((FrameworkElement)popup.Child, screenshots, "c14-detail-failure-expanded.png");
                Toggle(failedRow);
                Drain();

                scroll.ScrollToVerticalOffset(120);
                Drain();
                var before = scroll.VerticalOffset;
                Assert(before > 0 && !AtBottom(), "could not scroll the details step to read older activity");
                ApplyDetail(2, 1);
                Drain();
                Assert(popup.IsOpen && items.Items.Count == 27 && Math.Abs(scroll.VerticalOffset - before) < 2 && !AtBottom(),
                    $"appending activity displaced the reader in the actual details step ({before:0.#} -> {scroll.VerticalOffset:0.#})");
                scroll.ScrollToEnd();
                Drain();
                Assert(AtBottom(), "could not resume following the newest activity");
                ApplyDetail(3, 2);
                Drain();
                Assert(popup.IsOpen && items.Items.Count == 28 && AtBottom()
                    && Descendants<TextBlock>(items).Any(text => text.Name == "SummaryLine" && text.IsVisible
                        && text.DataContext is WorkItemViewModel item && item.SummaryText == "Synthetic appended activity 2"),
                    $"appending at the bottom failed to follow the actual newest activity ({scroll.VerticalOffset:0.#}/{scroll.ScrollableHeight:0.#})");
                Save((FrameworkElement)popup.Child, screenshots, "c14-detail-step-followed.png");
                view.CloseFlyout(false);
                var idle = new ReceiverStatusView
                {
                    Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle,
                    ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
                };
                a.UpdateReceiver(ReceiverStatusViewModel.From(idle, true, DateTimeOffset.UtcNow));
                group.Thinking.Update([a]);
                Drain();
                Assert(status.Text == a.RuntimeCard.StatusLine && status.Text == Loc.T("Member.0222"),
                    "idle live work details displayed stopped or a duplicated status");
                Save((FrameworkElement)detail.FindName("DetailSurface"), screenshots, "c15-work-detail-idle.png");
                detail.Width = detail.MinWidth;
                Drain();
                Assert(status.IsVisible && stop.IsVisible && minimize.IsVisible && Bounds(minimize, detail).Left - Bounds(stop, detail).Right >= 5.5,
                    "narrow work details lost status or stop/minimize access");
                Save((FrameworkElement)detail.FindName("DetailSurface"), screenshots, "c15-work-detail-narrow.png");
                a.UpdateReceiver(ReceiverStatusViewModel.From(idle with { Status = ReceiverStatuses.Expired, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) },
                    true, DateTimeOffset.UtcNow));
                Drain();
                Assert(status.Text == a.RuntimeCard.StatusLine && status.Text == Loc.T("Member.0212"),
                    "work details retained a stale online state after receiver expiry");
                a.UpdateReceiver(ReceiverStatusViewModel.From(idle with
                {
                    Activity = ReceiverActivities.Blocked, Error = new ReceiverError { Code = ReceiverErrorCodes.AgentStartFailed, At = DateTimeOffset.UtcNow }
                }, true, DateTimeOffset.UtcNow));
                Drain();
                Assert(status.Text == a.RuntimeCard.StatusLine && status.Text == Loc.T("Branch.0008"),
                    "work details hid the true blocked state");

            }
            finally { detail.Close(); Drain(); }
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: actual details window has no duplicate activity/progress/failure summary, centred ring, click-to-open at newest activity, failed command/exit code, 26->27 history position retained, 27->28 resumed bottom follow");
    }

    private static SessionTaskListView Tasks(MemberViewModel member, params SessionTaskView[] items) =>
        new() { ProjectId = Guid.Empty, BranchId = Guid.Empty, Items = items };

    private static SessionTaskView SessionTask(MemberViewModel member, string title, string status, string origin, int startedMinutesAgo, int? ended = null,
        (int Total, int Done)? steps = null, bool plan = false, bool previous = false) => new()
    {
        AgentId = member.AgentId!.Value, AgentName = member.Name, MembershipId = member.MembershipId!.Value, BranchId = Guid.Empty,
        TaskId = Guid.NewGuid(), Title = title, Status = status, Origin = origin, StartedAt = Now.AddMinutes(-startedMinutesAgo),
        EndedAt = ended is { } e ? Now.AddMinutes(-e) : null, UpdatedAt = Now.AddMinutes(-(ended ?? 0)),
        StepsTotal = steps?.Total, StepsCompleted = steps?.Done, PreviousSession = previous,
        Summary = plan ? "合成：摘要文字" : null, Scope = plan ? ["client/Views"] : [],
        Plan = plan ? new SessionTaskPlanSnapshot { Plan = SamplePlan().Take(3).Select(entry => entry with { Status = "completed" }).ToArray(), Steps = [] } : null
    };

    // ---------- synthetic data ----------

    internal static ReceiverWorkFile File(string path, string change, int? added, int? removed, int secondsAgo, string? previous = null) => new()
    {
        Path = path, Change = change, AddedLines = added, RemovedLines = removed, UpdatedAt = Now.AddSeconds(-secondsAgo),
        PreviousPath = change == "renamed" ? previous ?? "src/legacy/" + path.Split('/').Last() : null
    };

    private static ReceiverWorkFile[] SampleFiles() =>
    [
        File("client/HarnessHub.Client/Views/Overview/SessionWorkView.xaml", "added", 412, 0, 4),
        File("client/HarnessHub.Client/Views/Overview/OverviewPanel.xaml", "modified", 18, 4, 40),
        File("docs/前端开发文档.md", "modified", null, null, 95),
        File("client/HarnessHub.Client/ViewModels/Overview/Work/ConversationWorkViewModel.cs", "renamed", 5, 2, 160, "client/HarnessHub.Client/ViewModels/Overview/WorkState.cs"),
        File("src/legacy/OldPanel.cs", "deleted", 0, 120, 600),
        File("shared/README.md", "modified", 1, null, 3600)
    ];

    private static ReceiverWorkPlanEntry[] SamplePlan() =>
    [
        new() { Id = "0", Text = "合成：阅读契约并确认数据形状", Status = "completed", StartedAt = Now.AddMinutes(-20), CompletedAt = Now.AddMinutes(-16) },
        new() { Id = "1", Text = "合成：搭建视图模型与轮询", Status = "completed", StartedAt = Now.AddMinutes(-16), CompletedAt = Now.AddMinutes(-7) },
        new() { Id = "2", Text = "合成：实现任务清单与改动文件面板，包括进行中高亮和浮层时间线", Status = "in_progress", StartedAt = Now.AddMinutes(-7) },
        new() { Id = "3", Text = "合成：补充深色与高对比度降级", Status = "pending" },
        new() { Id = "4", Text = "合成：键盘导航与读屏名称", Status = "pending" },
        new() { Id = "5", Text = "合成：截图检查", Status = "pending" },
        new() { Id = "6", Text = "合成：更新前端文档", Status = "pending" },
        new() { Id = "7", Text = "合成：汇报", Status = "pending" }
    ];

    private static void Responding(MemberViewModel member, ReceiverRuntime? runtime = null, DateTimeOffset? nativeProgressAt = null) => member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
    {
        Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
        ActiveTurn = nativeProgressAt is { } confirmedAt
            ? new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "e5-" + Guid.NewGuid().ToString("N"), StartedAt = DateTimeOffset.UtcNow.AddSeconds(-75), NativeProgressAt = confirmedAt }
            : null,
        ActivitySince = DateTimeOffset.UtcNow.AddSeconds(-75), ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5), Runtime = runtime
    }, true, DateTimeOffset.UtcNow));

    /// <summary>
    /// 2026-11-07 user: the live "正在执行" moves out of 全景 into the bar above the composer (Codex / DSH style): one fixed-height row
    /// per thinking friend with its plan step and running operation; values tick without changing the height; at most three rows.
    /// </summary>
    internal static void CheckActivityBar(string? screenshots)
    {
        CheckActivityMembers();
        var a = Friend("合成甲：药丸开关", Colors.CadetBlue, Colors.SteelBlue);
        var b = Friend("合成乙", Colors.Coral, Colors.Goldenrod);
        var c = Friend("合成丙", Colors.Teal, Colors.DarkCyan);
        var d = Friend("合成丁", Colors.Orchid, Colors.Plum);
        var clock = new CardClock();
        var group = Group("合成活动群", [a, b, c, d], clock: clock);
        void UpdateThinkers(params MemberViewModel[] values)
        {
            group.Thinking.Update(values);
            clock.Advance(TimeSpan.FromSeconds(3));
            group.Thinking.RefreshClock();
        }
        Responding(a);
        Responding(b);
        group.Work.Apply(List(View(a, "s1", 1, true, SampleFiles(), SamplePlan(), SampleSteps())), Owners(a, b, c, d));
        UpdateThinkers([a, b]);
        var barModel = group.Activity;
        var rowA = barModel.Rows.Single(row => row.Name == a.Name);
        object? profileMember = null, privateMember = null;
        group.OpenMember = member => profileMember = member;
        var fixture = new ChatFixture(group)
        {
            PopOutCommand = new HarnessHub.Client.Mvvm.RelayCommand(member => privateMember = member)
        };
        var chat = new ChatView { DataContext = fixture };
        var window = new Window
        {
            Content = chat, Width = 1980, Height = 620, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic activity pills with compact +N"
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        try
        {
            Drain();
            Pause(500);
            var bar = (FrameworkElement)chat.FindName("ActivityBar");
            var layout = chat.ActivityLayout!;
            Assert(bar.IsVisible && layout.Rows.Count == 3 && layout.HasOverflow && layout.OverflowText == "+1"
                && layout.IsOverflowWrapped == false && layout.Capacity == 3 && layout.Columns == 3,
                $"the wide activity bar did not show three pills plus +N ({layout.Rows.Count}/{layout.Capacity}, {layout.OverflowText})");
            var overflow = (Button)chat.FindName("ActivityOverflow");
            Assert(overflow.IsVisible && Equals(overflow.Content, "+1"), "the compact +N is missing or unlabeled");
            var rows = Descendants<Grid>(bar).Where(row => row.Name == "ActivityRow").ToArray();
            Assert(rows.Length == 3 && rows.All(row => row.ActualWidth >= ActivityBarViewModel.MinPillWidth - .5),
                "the three pills do not take the full band width alongside +N");
            var workingB = layout.Rows.Single(row => row.Name == b.Name);
            var workingBGrid = rows.Single(row => ReferenceEquals(row.DataContext, workingB));
            var workingBDetail = Descendants<TextBlock>(workingBGrid).Single(text => text.Name == "RowDetail");
            Assert(workingBDetail.IsVisible && workingBDetail.Text == "处理中 · 原生进展未确认"
                && workingB.Status == "processing" && !workingB.HasElapsed
                && Equals(Descendants<Border>(workingBGrid).Single(border => border.Name == "Frame").BorderBrush, chat.FindResource("Brush.BorderStrong")),
                $"pre-E5 unconfirmed row did not show honest processing state (text='{workingBDetail.Text}', status='{workingB.Status}')");
            Responding(b, nativeProgressAt: DateTimeOffset.UtcNow.AddSeconds(-3));
            UpdateThinkers([a, b]);
            Drain();
            Assert(workingBDetail.IsVisible && workingBDetail.Text == "工作中"
                && workingB.Status == "thinking" && workingB.HasElapsed
                && Equals(Descendants<Border>(workingBGrid).Single(border => border.Name == "Frame").BorderBrush, chat.FindResource("Brush.AccentStrong")),
                $"E5 confirmed row did not switch to working state (text='{workingBDetail.Text}', status='{workingB.Status}')");
            var idleD = layout.Rows.Single(row => row.Name == d.Name);
            var idleDGrid = rows.Single(row => ReferenceEquals(row.DataContext, idleD));
            Assert(Descendants<Border>(idleDGrid).Single(border => border.Name == "Wash").Opacity == 0
                && Descendants<Grid>(idleDGrid).Single(grid => grid.Name == "RowMetrics").Visibility == Visibility.Collapsed
                && Equals(Descendants<TextBlock>(idleDGrid).Single(text => text.Name == "RowName").Foreground, chat.FindResource("Brush.TextMuted")),
                "an idle row kept its identity wash, primary name or empty metrics");
            using (var tight = new ActivityBarLayout(group.Activity, group))
            {
                tight.SetAvailableWidth((ActivityBarViewModel.MinPillWidth + 6) * 2);
                Assert(tight.Rows.Count == 1 && tight.HasOverflow && tight.OverflowText == "+3" && tight.OverflowRows.Count == 3,
                    "a two-pill band did not trade one slot for the compact +3 overflow");
            }
            // Step / activity / turn remain actionable; only the avatar changes to a details click.
            var rowGrid = rows.Single(row => ReferenceEquals(row.DataContext, rowA));
            var avatar = Descendants<Button>(rowGrid).Single(button => button.Name == "ActivityWho");
            var step = Descendants<Button>(rowGrid).Single(button => button.Name == "ActivityStep");
            var now = Descendants<Button>(rowGrid).Single(button => button.Name == "ActivityNow");
            var turn = Descendants<Button>(rowGrid).Single(button => button.Name == "ActivityTurn");
            Assert(step.IsEnabled && now.IsEnabled && (turn.Visibility != Visibility.Visible || turn.IsEnabled),
                $"a pill segment stopped being actionable (step {step.IsEnabled}, now {now.IsEnabled}, turn {turn.Visibility}/{turn.IsEnabled})");
            Invoke(avatar);
            WaitFor(() => ReferenceEquals(profileMember, a));
            Assert(privateMember is null, "a single avatar click also opened a private chat");
            Invoke(overflow);
            Drain();
            Assert(fixture.IsMembersTileVisible && !Application.Current.Windows.OfType<ActivityOverflowWindow>().Any(w => w.IsVisible),
                "the compact +N did not show the existing member tile or opened a second window");
            Invoke(overflow);
            Drain();
            Assert(!fixture.IsMembersTileVisible, "the compact +N did not hide the member tile again");
            Invoke(step);
            WaitFor(() => ((Popup)chat.FindName("ActivityFlyout")).IsOpen);
            ((Popup)chat.FindName("ActivityFlyout")).IsOpen = false;
            Drain();

            // The global switch hides the whole band (pills + reserved backdrop) and lets the chat show through.
            var composerArea = (FrameworkElement)chat.FindName("ComposerArea");
            var composerHost = (FrameworkElement)composerArea.Parent;
            fixture.Settings.ShowFriendActivity = false;
            Drain();
            Assert(!bar.IsVisible && bar.Visibility == Visibility.Collapsed,
                "turning the setting off left the activity band visible");
            Assert(Math.Abs(composerHost.Margin.Top - 24) < .5,
                $"the composer kept the pill band's reserved top margin after the switch was off ({composerHost.Margin.Top:0.#})");
            Assert(((FrameworkElement)chat.FindName("ReadingArea")).IsVisible,
                "the chat behind the removed pill band is not visible");

            // Session operation feedback lives outside the band: it stays visible when pills are off,
            // and the notice panel itself takes no space when there is nothing to say.
            var notices = (StackPanel)chat.FindName("BarSessionNotice");
            var feedback = (TextBlock)chat.FindName("BarSessionFeedback");
            Assert(!notices.IsVisible, "the empty session-notice panel reserved space");
            feedback.Text = "合成：会话操作反馈";
            feedback.Visibility = Visibility.Visible;
            Drain();
            Assert(notices.IsVisible && notices.ActualHeight > 0 && !bar.IsVisible,
                "turning the pills off also hid the session operation feedback");

            fixture.Settings.ShowFriendActivity = true;
            Drain();
            Assert(bar.IsVisible && Math.Abs(composerHost.Margin.Top - 10) < .5,
                "turning the setting back on did not restore the band and its 10-DIP margin");
            feedback.Visibility = Visibility.Collapsed;
            Drain();
            Assert(!notices.IsVisible, "the session-notice panel kept space after its last notice cleared");

            // Steady-state "会话已就绪" must collapse BarSessionFeedback instead of sticking above the composer,
            // while true WorkspaceSessions state ("会话已就绪") remains intact. (Fresh ChatView keeps XAML binding intact.)
            var reqId = Guid.NewGuid();
            var mId = a.MembershipId ?? Guid.NewGuid();
            var agentId = a.AgentId ?? Guid.NewGuid();
            var connId = Guid.NewGuid();
            var workspace = new ConversationWorkspaceViewModel(
                new ServiceGateway(
                    ContextMenuServiceProxy.Make<IQueryService>((m, _) => throw new NotSupportedException(m.Name)),
                    ContextMenuServiceProxy.Make<ICommandService>((m, _) => throw new NotSupportedException(m.Name)),
                    ContextMenuServiceProxy.Make<IAdminService>((m, _) => throw new NotSupportedException(m.Name)),
                    ContextMenuServiceProxy.Make<IEventStreamService>((m, _) => throw new NotSupportedException(m.Name))),
                group.ProjectId ?? Guid.NewGuid());
            group.SetWorkspaceSessions(workspace);
            var pendingMember = new HarnessHub.Contracts.Queries.MemberView
            {
                MembershipId = mId, AgentId = agentId, Name = a.Name, Role = "developer",
                Responsibilities = "", Permissions = [], Archived = false, Version = 1, ActiveRunCount = 0,
                ParticipationConnectorId = connId,
                Workspace = new ReceiverWorkspaceView { Generation = 1, RequestId = reqId, HistoryAfterEventSeq = 0, State = "pending", RequestedPath = "/tmp/ws" },
                Receiver = new ReceiverStatusView { Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5) }
            };
            workspace.ApplyMembers([pendingMember]);
            var cleanChat = new ChatView { DataContext = fixture };
            var cleanWindow = new Window { Content = cleanChat, Width = 960, Height = 560, ShowActivated = false, ShowInTaskbar = false };
            cleanWindow.Show();
            try
            {
                Drain();
                var cleanFeedback = (TextBlock)cleanChat.FindName("BarSessionFeedback");
                var cleanNotices = (StackPanel)cleanChat.FindName("BarSessionNotice");
                cleanFeedback.Visibility = Visibility.Visible;
                Drain();
                Assert(cleanFeedback.IsVisible && cleanFeedback.Text.Contains("等待接入端确认", StringComparison.Ordinal),
                    $"pending session feedback did not display while starting (text='{cleanFeedback.Text}')");

                var readyMember = pendingMember with
                {
                    Workspace = new ReceiverWorkspaceView
                    {
                        Generation = 1, RequestId = reqId, HistoryAfterEventSeq = 0, State = "ready", RequestedPath = "/tmp/ws",
                        Applied = new ReceiverWorkspaceReport { Generation = 1, RequestId = reqId, State = "ready", ActualPath = "/tmp/ws" }
                    }
                };
                workspace.ApplyMembers([readyMember]);
                Drain();
                Assert(!cleanFeedback.IsVisible && !cleanNotices.IsVisible
                    && workspace.StatusText == "会话已就绪"
                    && workspace.Members[0].StatusText == "会话已就绪",
                    $"ready state stayed pinned above composer or altered true status (visible={cleanFeedback.IsVisible}, status='{workspace.StatusText}')");
            }
            finally { cleanWindow.Close(); }

            Assert(!Application.Current.Windows.OfType<ActivityOverflowWindow>().Any(w => w.IsVisible), "the retired all-member window was opened by the pill bar");
            if (screenshots is not null) Save(window, screenshots, "activity-bar-with-plus-n.png");
        }
        finally
        {
            fixture.Settings.ShowFriendActivity = true;
            window.Close();
        }
        Console.WriteLine("PASS: activity pills hide as a band, compact +N toggles the member tile, avatar opens details, other segments stay actionable");
    }

    private static void CheckActivityFlyoutHeader()
    {
        var friend = Friend("合成页眉好友", Colors.CadetBlue, Colors.SteelBlue);
        var group = Group("合成页眉群", [friend]);
        var done = SamplePlan().Take(3).Select(entry => entry with { Status = "completed", CompletedAt = Now }).ToArray();
        group.Work.Apply(List(View(friend, "s-header", 1, true, [], done, SampleSteps())), Owners(friend));
        using var model = new ActivityFlyoutViewModel(group, friend, ActivityFlyoutMode.Plan);
        var flyout = new ActivityFlyoutView { DataContext = model };
        var window = new Window { Content = flyout, Width = 460, Height = 500, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic compact activity header" };
        window.Show();
        try
        {
            Drain();
            var header = (FrameworkElement)flyout.FindName("FlyoutHeader");
            var subheading = (TextBlock)flyout.FindName("FlyoutSubHeading");
            void CheckCompactHeader()
            {
                Assert(!Descendants<Avatar>(header).Any() && !Descendants<System.Windows.Shapes.Ellipse>(header).Any()
                    && flyout.FindName("FlyoutState") is null,
                    "activity header retained the avatar, status dot or status line");
                Assert(((System.Windows.Documents.Run)flyout.FindName("FlyoutNameRun")).Text == friend.Name,
                    "activity header lost the friend's name");
                Assert(((Button)flyout.FindName("FlyoutPopOut")).IsVisible && ((Button)flyout.FindName("FlyoutClose")).IsVisible,
                    "activity header lost window actions");
            }
            CheckCompactHeader();
            Assert(subheading.Text == "Step 3 of 3" && model.AccessibleName.Contains("Step 3 of 3", StringComparison.Ordinal)
                && !model.AccessibleName.Contains("已完成", StringComparison.Ordinal) && !model.AccessibleName.Contains("已停止", StringComparison.Ordinal),
                "completed plan header duplicated progress or status");
            var codeFont = (FontFamily)flyout.FindResource("Font.Code");
            var accent = (Brush)flyout.FindResource("Brush.AccentStrong");
            Assert(subheading.FontFamily.Equals(codeFont) && subheading.FontWeight == FontWeights.SemiBold
                && Equals(subheading.Foreground, accent) && subheading.FontSize == 14.5,
                "plan Step caption does not match the pill's code font, accent and semi-bold styling");
            Assert(((System.Windows.Documents.Run)flyout.FindName("FlyoutNameRun")).FontSize == 17
                && Descendants<TextBlock>(flyout).Where(t => t.IsVisible && t.Name == "StepText").Any(t => t.FontSize == 15.5),
                "plan header or body was not enlarged");
            model.ShowStep(model.Plan!.Entries[2]);
            Drain();
            CheckCompactHeader();
            Assert(model.Heading == "Step 3 of 3" && subheading.Text == done[2].Text
                && ((Button)flyout.FindName("FlyoutBack")).IsVisible,
                "activity header lost the selected step text or back action");
            var heading = (System.Windows.Documents.Run)flyout.FindName("HeadingRun");
            Assert(heading.FontSize == 15 && heading.FontFamily.Equals(codeFont) && heading.FontWeight == FontWeights.SemiBold
                && Equals(heading.Foreground, accent) && subheading.FontSize == 14.5,
                "activity step title or description did not use enlarged typography");
            var activityItems = (ItemsControl)flyout.FindName("ActivityItems");
            var summary = Descendants<TextBlock>(activityItems).First(t => t.Name == "SummaryLine" && t.IsVisible);
            var status = Descendants<TextBlock>(activityItems).First(t => t.Name == "StatusText" && t.IsVisible);
            var duration = Descendants<TextBlock>(activityItems).First(t => t.Name == "SummaryDuration" && t.IsVisible);
            Assert(summary.Inlines.OfType<System.Windows.Documents.Run>().Any(run => run.Name == "SummaryRun" && run.FontSize == 15)
                && status.FontSize == 13 && duration.FontSize == 13 && summary.TextWrapping == TextWrapping.NoWrap,
                "enlarged activity summary, status or duration lost the shared single-line template");
            var command = Descendants<ToggleButton>(activityItems).First(b => b.Name == "RowToggle" && b.IsVisible
                && b.DataContext is WorkItemViewModel { HasCommand: true });
            Toggle(command); Drain();
            Assert(Descendants<TextBox>(activityItems).Any(t => t.Name == "CommandText" && t.IsVisible && t.FontSize == 14.5),
                "expanded activity command did not inherit the larger code font");
            Toggle(command); Drain();
            var root = (Grid)flyout.FindName("FlyoutRoot");
            root.Width = 320; root.Height = 260; window.Width = 370; window.Height = 310;
            model.ShowPlan(); Drain();
            var planScroll = (ScrollViewer)flyout.FindName("PlanScroll");
            Assert(planScroll.ActualHeight > 0 && planScroll.ActualHeight < root.ActualHeight
                && planScroll.TranslatePoint(new Point(), root).Y + planScroll.ActualHeight <= root.ActualHeight + 1,
                "enlarged plan scroll viewport escaped a short/narrow flyout");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: compact plan/activity headers, unified Step typography, +24–27% fonts, lazy expanded detail, bounded narrow plan scroll");
    }

    private static void CheckActivityFlyoutResize(ActivityFlyoutView flyout, FrameworkElement root)
    {
        var handles = ((Panel)flyout.FindName("ResizeEdges")).Children.OfType<Thumb>()
            .ToDictionary(thumb => (string)thumb.Tag);
        (string Edge, int X, int Y)[] directions = [
            ("Left", -1, 0), ("Right", 1, 0), ("Top", 0, -1), ("Bottom", 0, 1),
            ("TopLeft", -1, -1), ("TopRight", 1, -1), ("BottomLeft", -1, 1), ("BottomRight", 1, 1)
        ];
        Assert(handles.Count == 8 && directions.All(direction => handles.ContainsKey(direction.Edge))
            && handles["Left"].Cursor == Cursors.SizeWE && handles["Top"].Cursor == Cursors.SizeNS
            && handles["TopRight"].Cursor == Cursors.SizeNESW, "the flyout lost a resize handle or its cursor");

        root.Width = 400;
        root.Height = 320;
        Drain();
        Rect ScreenBounds() => new(flyout.PointToScreen(new Point()), flyout.PointToScreen(new Point(flyout.ActualWidth, flyout.ActualHeight)));
        void AssertBounds(Rect expected, string description)
        {
            var actual = ScreenBounds();
            Assert(Math.Abs(actual.Left - expected.Left) <= 1 && Math.Abs(actual.Right - expected.Right) <= 1
                && Math.Abs(actual.Top - expected.Top) <= 1 && Math.Abs(actual.Bottom - expected.Bottom) <= 1,
                $"{description}: expected {expected}, got {actual}");
        }

        foreach (var (edge, horizontal, vertical) in directions)
        {
            var start = ScreenBounds();
            var startPointer = new Point(horizontal < 0 ? start.Left : horizontal > 0 ? start.Right : start.Left + start.Width / 2,
                vertical < 0 ? start.Top : vertical > 0 ? start.Bottom : start.Top + start.Height / 2);
            flyout.BeginResize(edge, startPointer);
            Drain();
            AssertBounds(start, $"{edge} jumped when the drag began");
            foreach (var inset in new[] { 12, 24, 24, 12, 0 })
            {
                flyout.ResizeTo(startPointer + new Vector(-horizontal * inset, -vertical * inset));
                Drain();
                var width = start.Width - (horizontal == 0 ? 0 : inset);
                var height = start.Height - (vertical == 0 ? 0 : inset);
                AssertBounds(new Rect(horizontal < 0 ? start.Right - width : start.Left,
                    vertical < 0 ? start.Bottom - height : start.Top, width, height), $"{edge} moved an edge beyond the pointer");
            }
            flyout.CompleteResize();
        }

        var bounds = ScreenBounds();
        var handle = ((HwndSource)PresentationSource.FromVisual(flyout)!).Handle;
        var monitor = WindowMonitor.FromHandle(handle) ?? throw new InvalidOperationException("the activity flyout has no monitor");
        var pointer = new Point(bounds.Right, bounds.Top + bounds.Height / 2);
        var areaLimit = Math.Max(bounds.Width * bounds.Height, Math.Floor(monitor.Screen.Width * monitor.Screen.Height * 0.75));
        var limitedWidth = Math.Min(Math.Max(monitor.WorkArea.Right, bounds.Right) - bounds.Left, Math.Floor(areaLimit / bounds.Height));
        flyout.BeginResize("Right", pointer);
        flyout.ResizeTo(pointer + new Vector(10000, 0));
        Drain();
        AssertBounds(new Rect(bounds.Left, bounds.Top, limitedWidth, bounds.Height), "a right drag past the screen boundary pushed the opposite edge");
        flyout.ResizeTo(pointer + new Vector(-16, 0));
        Drain();
        AssertBounds(new Rect(bounds.Left, bounds.Top, bounds.Width - 16, bounds.Height), "reversing the right drag after hitting the screen boundary jumped");
        flyout.ResizeTo(pointer);
        flyout.CompleteResize();
        Drain();
        AssertBounds(bounds, "the final drag update was lost on release");
        Console.WriteLine("PASS: physical screen bounds follow all eight flyout resize handles, including repeated coordinates, reversal and screen limits");
    }

    private static void AssertPillTwoRows(Grid pill)
    {
        var row = (ActivityRowViewModel)pill.DataContext;
        var header = Descendants<Grid>(pill).Single(grid => grid.Name == "RowHeader");
        var metrics = Descendants<Grid>(pill).Single(grid => grid.Name == "RowMetrics");
        var body = (Grid)header.Parent;
        var name = Descendants<TextBlock>(header).Single(text => text.Name == "RowName");
        var step = Descendants<Button>(metrics).Single(button => button.Name == "ActivityStep");
        var now = Descendants<Button>(header).Single(button => button.Name == "ActivityNow");
        var detail = Descendants<TextBlock>(now).Single(text => text.Name == "RowDetail");
        var rate = Descendants<TextBlock>(metrics).Single(text => text.Name == "RowThroughput");
        var elapsed = Descendants<TextBlock>(metrics).Single(text => text.Name == "RowElapsed");
        var divider = Descendants<System.Windows.Shapes.Rectangle>(metrics).Single(shape => shape.Name == "ThroughputDivider");
        var metricsFont = Grid.GetColumnSpan(metrics) == 2 ? 11 : 12;
        Assert(body.RowDefinitions.Count == 2 && Grid.GetRow(header) == 0 && Grid.GetRow(metrics) == 1
            && Bounds(header, pill).Bottom <= Bounds(metrics, pill).Top + .5
            && name.FontSize == 13 && detail.FontSize == 13 && rate.FontSize == metricsFont && elapsed.FontSize == metricsFont,
            "pill text is not two readable rows with telemetry below the header");
        Assert(name.ActualWidth > 0 && now.ActualWidth > 0 && !double.IsInfinity(name.ActualWidth) && !double.IsInfinity(now.ActualWidth)
            && name.TextTrimming == TextTrimming.CharacterEllipsis && detail.TextTrimming == TextTrimming.CharacterEllipsis
            && IsInside(name, header, pill) && IsInside(now, header, pill)
            && (!row.HasInline || detail.ActualWidth >= 20 && IsInside(detail, now, pill))
            && Bounds(name, pill).Right <= Bounds(now, pill).Left + .5,
            "name/command are not constrained to separate finite header columns");
        var turn = Descendants<Button>(pill).Single(button => button.Name == "ActivityTurn");
        if (Grid.GetColumnSpan(metrics) == 2)
        {
            Assert(Bounds(turn, pill).Bottom <= Bounds(metrics, pill).Top + .5, "the turn button overlaps metrics in the wrapped pill");
        }
        else
        {
            Assert(Math.Abs(Bounds(turn, pill).Left - Bounds(metrics, pill).Right - 5) < .5,
                "the metrics did not leave room beside the turn button");
        }
        Assert(!Descendants<FrameworkElement>(pill).Any(element => element.Name is "RowState" or "StepDivider")
            && !Descendants<TextBlock>(pill).Any(text => text.IsVisible && text.Text == $" · {row.StateText}"),
            "the pill still allocates space for standalone state text or its divider");
        Assert(step.IsVisible == row.HasStep && elapsed.IsVisible == row.HasElapsed
            && rate.IsVisible == (row.Member?.ChatRuntime?.HasThroughputValue == true),
            "the metrics are not visible according to the member's available data");
        Assert(divider.Visibility == (rate.IsVisible && elapsed.IsVisible ? Visibility.Visible : Visibility.Collapsed),
            "the metrics divider is shown without both values or missing between them");
        if (divider.IsVisible)
        {
            var line = Bounds(divider, pill);
            var gap = metricsFont == 11 ? 4 : 6;
            Assert(IsInside(divider, metrics, pill) && line.Width > 0
                && Math.Abs(line.Left - Bounds(rate, pill).Right - gap) < .5
                && Math.Abs(Bounds(elapsed, pill).Left - line.Right - gap) < .5,
                "the metrics divider did not leave a gap of about one space on either side");
        }
        if (step.IsVisible)
        {
            var fit = Descendants<FitChoicePanel>(step).Single();
            var stepText = Descendants<TextBlock>(fit).Single(text => text.Name == (fit.Chosen == 0 ? "StepFull" : "StepShort"));
            var stepBounds = Bounds(step, pill);
            var firstMetric = rate.IsVisible ? rate : elapsed;
            Assert(step.ActualWidth > 0 && IsInside(step, metrics, pill)
                && stepText.FontSize == metricsFont && stepText.TextTrimming == TextTrimming.CharacterEllipsis
                && Math.Abs(stepBounds.Left - Bounds(metrics, pill).Left) < .5
                && (!firstMetric.IsVisible || Bounds(firstMetric, pill).Left >= stepBounds.Right - .5),
                "Step left its leading alignment or overlapped the telemetry");
        }
        var metricsRight = Bounds(metrics, pill).Right;
        if (elapsed.IsVisible)
        {
            var timeBounds = Bounds(elapsed, pill);
            Assert(IsInside(elapsed, metrics, pill) && Math.Abs(timeBounds.Right - metricsRight) < .5,
                "elapsed time did not align to the right of the second line");
        }
        if (rate.IsVisible)
        {
            var rateBounds = Bounds(rate, pill);
            Assert(IsInside(rate, metrics, pill)
                && (elapsed.IsVisible ? Math.Abs(Bounds(elapsed, pill).Top - rateBounds.Top) <= 2
                    : Math.Abs(metricsRight - rateBounds.Right) < .5),
                "throughput did not align with the elapsed time or the right edge");
        }
        AssertNoTextClipped(metrics);
        foreach (var segment in new[] { step, now })
            if (segment.Template.FindName("Fill", segment) is Border hover)
                Assert(hover.CornerRadius == new CornerRadius(8), "pill segment hover is not a small rounded rectangle");
    }

    private static void CheckActivityMembers()
    {
        var a = Friend("合成成员甲", Colors.Teal, Colors.CadetBlue);
        var members = new ObservableCollection<MemberViewModel>
        {
            a, Friend("合成成员乙", Colors.Gray, Colors.SlateGray),
            Friend("合成成员丙", Colors.Coral, Colors.Goldenrod), Friend("合成成员丁", Colors.Orchid, Colors.Plum)
        };
        var group = Group("合成成员订阅", members);
        group.Members = members;
        using var model = new ActivityBarViewModel(group);
        try
        {
            Assert(model.AllRows.Count == 4 && model.Rows.Count == 3
                && model.AllRows.All(row => row.IsIdle && !row.IsWorking && !row.HasStep && !row.HasElapsed),
                "idle/unknown members were omitted or given invented work, elapsed time or steps");
            using (var layout = new ActivityBarLayout(model, group))
            {
                foreach (var (width, visible) in new[] { (1120d, 3), (680d, 2), (350d, 1) })
                {
                    layout.SetAvailableWidth(width);
                    var expectedBand = width - ActivityBarLayout.OverflowButtonWidth;
                    Assert(layout.Capacity == visible && layout.Rows.Count == visible
                        && layout.HasOverflow && layout.OverflowText == $"+{4 - visible}" && layout.OverflowRows.Count == 4 - visible
                        && Math.Abs(layout.BandWidth - expectedBand) < .5 && layout.AllMemberRows.Count == 4,
                        $"{width}-DIP composer did not keep {visible} pills with its compact overflow");
                }
            }

            var rowA = model.AllRows.Single(row => ReferenceEquals(row.Member, a));
            Responding(a);
            group.Thinking.Update([a]);
            Assert(ReferenceEquals(model.AllRows.Single(row => ReferenceEquals(row.Member, a)), rowA) && rowA.IsWorking,
                "starting work rebuilt the member row or failed to mark its reported activity");
            var added = Friend("合成新增空闲", Colors.Gray, Colors.DarkGray);
            members.Add(added);
            Assert(model.AllRows.Count == 5 && model.AllRows.Any(row => ReferenceEquals(row.Member, added) && row.IsIdle && !row.IsWorking),
                "an observable membership addition did not refresh the complete list");

            var replacement = new MemberViewModel("合成成员甲刷新", "developer", Colors.Teal, Colors.CadetBlue, Presence.Idle, "", [])
            {
                AgentId = a.AgentId, MembershipId = a.MembershipId
            };
            members[0] = replacement;
            Assert(ReferenceEquals(model.AllRows.Single(row => row.Member?.AgentId == a.AgentId), rowA)
                && ReferenceEquals(rowA.Member, replacement) && rowA.Name == replacement.Name && rowA.IsWorking,
                "a refreshed member instance lost row identity or used the stale Thinking member");

            members.Remove(replacement);
            Assert(group.Thinking.Entries.Any(entry => entry.AgentId == a.AgentId)
                && model.AllRows.Count == members.Count && model.AllRows.All(row => row.Member?.AgentId != a.AgentId),
                "a removed active member survived in the all-member projection while Thinking still contained its old entry");

            var viewer = new object();
            model.SetShown(viewer, true);
            Assert(group.Work.IsWatched, "a shown member bar did not request its work snapshots");
            model.Dispose();
            Assert(!group.Work.IsWatched, "disposing the member model left its work watch active");
            var events = 0;
            model.PropertyChanged += (_, _) => events++;
            model.AllRows.CollectionChanged += (_, _) => events++;
            var before = model.AllRows.ToArray();
            members.Clear();
            group.Members = [];
            Responding(a);
            group.Thinking.Reset();
            group.Work.Clear();
            Assert(events == 0 && model.AllRows.SequenceEqual(before),
                "a disposed member model still followed group, collection, member, Thinking or Work events");
        }
        finally { group.Thinking.Reset(); }
        Console.WriteLine("PASS: all-member projection with compact +N, idle honesty, observable add/remove, refreshed-member row identity and disposal");
    }

    /// <summary>That friend's execution details window: the activity segment's flyout, then its “在新窗口打开”.</summary>
    private static void PopOut(Grid pill)
    {
        Descendants<Button>(pill).Single(button => button.Name == "ActivityNow").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Drain();
        DependencyObject node = pill;
        while (node is not HarnessHub.Client.Views.Chat.ChatView) node = VisualTreeHelper.GetParent(node);
        var chat = (HarnessHub.Client.Views.Chat.ChatView)node;
        Assert(((Popup)chat.FindName("ActivityFlyout")).IsOpen, "the activity segment did not open its flyout");
        var content = (HarnessHub.Client.Views.Chat.ActivityFlyoutView)chat.FindName("ActivityFlyoutContent");
        ((Button)content.FindName("FlyoutPopOut")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Drain();
        Assert(!((Popup)chat.FindName("ActivityFlyout")).IsOpen, "opening the details window left the flyout open");
    }

    /// <summary>A wheel notch over an element, through the real tunnel route the panel listens to.</summary>
    private static void Wheel(UIElement target, int delta) =>
        target.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.PreviewMouseWheelEvent });

    /// <summary>A real click on a toggle (its Click handler runs, as with the mouse or Space).</summary>
    private static void Click(ToggleButton toggle) => toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, toggle));

    private static ReceiverWorkItem Item(string id, string kind, string status, double startMinutesAgo, double? seconds, string? title = null,
        string? command = null, string? text = null, int? exit = null, string[]? paths = null, int? added = null, int? removed = null) => new()
    {
        Id = id, Kind = kind, Status = status, Title = title, StartedAt = Now.AddMinutes(-startMinutesAgo),
        EndedAt = seconds is { } s ? Now.AddMinutes(-startMinutesAgo).AddSeconds(s) : null, Command = command, Text = text, ExitCode = exit,
        Paths = paths ?? [], AddedLines = added, RemovedLines = removed
    };

    private static ReceiverWorkStep[] SampleSteps(bool extra = false) =>
    [
        new() { PlanEntryId = "1", Items = [Item("1a", "read", "completed", 15, 0.3, "读取 receiver-work.md", paths: ["docs/contracts/receiver-work.md"])] },
        new()
        {
            PlanEntryId = "2", ItemsTruncated = true,
            Items = new[]
            {
                Item("t1", "thought", "completed", 6.9, 8, text: "合成思考：先确认 Step N of M 的计算规则——进行中的条目下标，否则已完成数。\n然后检查未知行数显示为 --，不能是 0。\n最后再看虚拟化。"),
                Item("t2", "thought", "completed", 6.5, 3),
                Item("c1", "command", "failed", 6.2, 41, "构建客户端", command: "dotnet build client/HarnessHub.Client/HarnessHub.Client.csproj --nologo -v minimal", exit: 1),
                Item("e1", "edit", "completed", 5.4, 0.2, "编辑 SessionWorkView.xaml", paths: ["client/HarnessHub.Client/Views/Overview/SessionWorkView.xaml", "client/HarnessHub.Client/Views/Overview/OverviewPanel.xaml"], added: 64, removed: 9),
                Item("s1", "search", "completed", 4.8, 1.2, "搜索 IsOverviewTab", paths: ["client/HarnessHub.Client/ViewModels/MainWindowViewModel.cs"]),
                Item("f1", "fetch", "cancelled", 3.2, 2, "抓取 Codex 计划事件说明"),
                Item("x1", "tool", "unknown", 2.4, null, "合成工具调用"),
                Item("c2", "command", "running", 0.6, null, "运行检查", command: "dotnet build client/tests/ChatChrome.Checks && ChatChrome.Checks.exe --overview-only --screenshots .agent/Tasks/HarnessWorkPanel")
            }.Concat(extra ? [Item("r9", "read", "completed", 0.2, 0.1, "读取 Themes/Palette.Light.xaml", paths: ["client/HarnessHub.Client/Themes/Palette.Light.xaml"])] : []).ToArray()
        }
    ];

    internal static ReceiverWorkView View(MemberViewModel member, string session, long revision, bool current, ReceiverWorkFile[] files,
        ReceiverWorkPlanEntry[] plan, ReceiverWorkStep[] steps, bool truncated = false, ReceiverWorkActivity? unplanned = null) => new()
    {
        AgentId = member.AgentId!.Value, AgentName = member.Name, MembershipId = member.MembershipId!.Value, SessionKey = session, Revision = revision,
        ReceivedAt = Now, Current = current,
        Snapshot = new() { UpdatedAt = Now, Files = files, FilesTruncated = truncated, Plan = plan, PlanUpdatedAt = plan.Length > 0 ? Now : null, Steps = steps,
            UnplannedActivity = unplanned }
    };

    internal static ReceiverWorkListView List(params ReceiverWorkView[] views) => new() { ProjectId = Guid.Empty, Items = views };

    internal static IReadOnlyDictionary<Guid, WorkOwner> Owners(params MemberViewModel[] members) => members.ToDictionary(member => member.AgentId!.Value,
        member => new WorkOwner(member.AgentId!.Value, member.Name, member.Initial, member.StartColor, member.EndColor, member.AvatarImage, true));

    internal static MemberViewModel Friend(string name, Color start, Color end) =>
        new(name, "developer", start, end, Presence.Idle, "", []) { AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid() };

    private static GroupViewModel Group(string name, IReadOnlyList<MemberViewModel> members, MemberViewModel? direct = null, TimeProvider? clock = null)
    {
        var group = new GroupViewModel(name, "", [Colors.CadetBlue, Colors.SteelBlue], members.ToList(), new Channel(), clock)
        {
            ProjectId = Guid.NewGuid(), IsDirect = direct is not null, DirectAgentId = direct?.AgentId
        };
        group.SetOverviewScopes([OverviewScope.WholeGroup]);
        group.Overview = ProjectOverviewViewModel.FromSessions(direct?.Name ?? "全部好友", members, direct?.AgentId);
        return group;
    }

    // ---------- UI helpers ----------

    /// <summary>
    /// See-through previews (2026-11-10 Exia: side panels did not read as iOS-like glass). Uses the production AppearanceManager
    /// with see-through requested and composites over a synthetic desktop; prints a note when see-through is unavailable here.
    /// </summary>
    public static void LiquidPreviewRun(string directory)
    {
        var host = new Window { Width = 40, Height = 40, Left = -4000, Top = -4000, ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
            Title = "HarnessHub synthetic liquid preview host" };
        var appearance = new HarnessHub.Client.Appearance.AppearanceManager(host);
        host.Show();
        try
        {
            foreach (var theme in new[] { HarnessHub.Client.Appearance.ThemeChoice.Light, HarnessHub.Client.Appearance.ThemeChoice.Dark })
            {
                appearance.Apply(theme, materialRequested: true, seeThroughRequested: true);
                Drain();
                if (!appearance.SeeThroughActive) Console.WriteLine("NOTE: see-through is not available on this machine; preview shows ordinary surfaces");
                var dark = theme == HarnessHub.Client.Appearance.ThemeChoice.Dark;
                var suffix = dark ? "dark" : "light";

                var a = Friend("合成甲", Colors.CadetBlue, Colors.SteelBlue);
                var group = Group("合成私聊", [a], direct: a);
                group.Work.SetScope(a.AgentId);
                group.Work.Apply(List(View(a, "s1", 1, true, SampleFiles(), SamplePlan(), SampleSteps())), Owners(a));
                var (window, backdrop, _) = Show(group, 380, 1000, "HarnessHub synthetic liquid preview");
                try
                {
                    backdrop.SetResourceReference(Border.BackgroundProperty, "Brush.Glass.Fill");
                    Pause(200);
                    LiquidPreview.Save(backdrop, directory, $"work-panel-{suffix}.png", dark);
                }
                finally { window.Close(); }

                var b = Friend("合成乙", Colors.Coral, Colors.Goldenrod);
                var activityGroup = Group("合成活动群", [a, b]);
                Responding(a);
                Responding(b);
                activityGroup.Work.Apply(List(View(a, "s1", 1, true, SampleFiles(), SamplePlan(), SampleSteps())), Owners(a, b));
                activityGroup.Thinking.Update([a, b]);
                var row = activityGroup.Activity.Rows.Single(item => item.Name == "合成甲");
                var chat = new ChatView { DataContext = new ChatFixture(activityGroup) };
                var chatWindow = new Window { Content = chat, Width = 760, Height = 560, ShowActivated = false, ShowInTaskbar = false, Title = "HarnessHub synthetic liquid preview chat" };
                chatWindow.SetResourceReference(Control.BackgroundProperty, "Brush.Backdrop");
                chatWindow.Show();
                try
                {
                    Drain();
                    var bar = (FrameworkElement)chat.FindName("ActivityBar");
                    var pill = Descendants<Grid>(bar).Single(item => item.Name == "ActivityRow" && item.DataContext == row);
                    var popup = (Popup)chat.FindName("ActivityFlyout");
                    Descendants<Button>(pill).Single(button => button.Name == "ActivityStep").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Drain();
                    Pause(400);
                    LiquidPreview.Save((FrameworkElement)popup.Child, directory, $"activity-plan-{suffix}.png", dark);
                    chat.CloseActivityFlyout(restoreFocus: false);
                    Drain();
                    Descendants<Button>(pill).Single(button => button.Name == "ActivityNow").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Drain();
                    Pause(400);
                    LiquidPreview.Save((FrameworkElement)popup.Child, directory, $"activity-timeline-{suffix}.png", dark);
                    chat.CloseActivityFlyout(restoreFocus: false);
                    Drain();
                }
                finally { chatWindow.Close(); }
            }
        }
        finally
        {
            appearance.Apply(HarnessHub.Client.Appearance.ThemeChoice.Light, materialRequested: true, seeThroughRequested: false);
            host.Close();
        }
    }

    private static (Window Window, Border Backdrop, Border Panel) Show(GroupViewModel group, double width, double height, string title)
    {
        var view = new SessionWorkView { Name = "WorkView", Group = group, DataContext = group.Work };
        var page = new ScrollViewer { Name = "OverviewScroll", Content = new StackPanel { Children = { view } } };
        page.SetResourceReference(FrameworkElement.StyleProperty, "PageScrollViewer");
        var panel = new Border { Child = page, Padding = new Thickness(16, 14, 16, 12) };
        NameScope.SetNameScope(panel, new NameScope());
        panel.RegisterName(view.Name, view);
        panel.RegisterName(page.Name, page);
        var backdrop = new Border { Child = panel };
        backdrop.SetResourceReference(Border.BackgroundProperty, "Brush.BackdropSolid");
        var window = new Window { Content = backdrop, Width = width, Height = height, ShowActivated = false, ShowInTaskbar = false, Title = title };
        window.Show();
        Pause(120);
        return (window, backdrop, panel);
    }

    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();

    private static void Toggle(ToggleButton toggle) => ((IToggleProvider)new ToggleButtonAutomationPeer(toggle).GetPattern(PatternInterface.Toggle)!).Toggle();

    private static void Escape(FrameworkElement target)
    {
        var source = PresentationSource.FromVisual(target)!;
        target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        Drain();
    }

    /// <summary>Single-line text without trimming must fit its arranged width (measured on a detached copy).</summary>
    private static void AssertNoTextClipped(FrameworkElement root)
    {
        var view = root.FindName("WorkView") as FrameworkElement ?? root;
        foreach (var text in Descendants<TextBlock>(view).Where(text => text.IsVisible && text.ActualWidth > 0))
        {
            if (text.TextWrapping != TextWrapping.NoWrap || text.TextTrimming != TextTrimming.None || text.Inlines.Count > 1) continue;
            AssertTextFits(text);
        }
    }

    private static void AssertTextFits(TextBlock text)
    {
        var copy = new TextBlock { Text = text.Text, FontSize = text.FontSize, FontFamily = text.FontFamily, FontWeight = text.FontWeight, FontStyle = text.FontStyle };
        copy.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Assert(copy.DesiredSize.Width <= text.ActualWidth + 1.5, $"text '{text.Text}' is clipped ({copy.DesiredSize.Width:0.#} > {text.ActualWidth:0.#})");
    }

    private static void WithPalette(string name, Action action, bool fluent = true)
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

    private static Rect Bounds(FrameworkElement element, Visual root) => element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));

    private static bool IsInside(FrameworkElement element, FrameworkElement container, Visual root)
    {
        var outer = Bounds(container, root);
        outer.Inflate(0.5, 0.5);
        var inner = Bounds(element, root);
        // Virtualized rows below the viewport are clipped by the list, not overflowing sideways.
        return inner.Left >= outer.Left && inner.Right <= outer.Right;
    }

    private static void Pause(int milliseconds)
    {
        var until = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < until) { Drain(); Thread.Sleep(15); }
    }

    private static void WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (!condition() && DateTime.UtcNow < deadline) { Drain(); Thread.Sleep(10); }
        Drain();
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Save(FrameworkElement view, string? directory, string name, double scale = 1)
    {
        if (directory is null) return;
        view.UpdateLayout();
        // A popup child renders at its margin offset; include the margin so the shadow and right edge are kept.
        var width = view.ActualWidth + view.Margin.Left + view.Margin.Right;
        var height = view.ActualHeight + view.Margin.Top + view.Margin.Bottom;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = System.IO.File.Create(Path.Combine(directory, name));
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
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
