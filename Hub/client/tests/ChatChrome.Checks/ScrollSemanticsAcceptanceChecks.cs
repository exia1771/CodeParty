using System.Collections.Specialized;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Receivers;

/// <summary>
/// Repeatable real-ChatView acceptance checks for two scrolling semantics regressions:
///   1. PrependTimeline history loading must keep the originally visible MessageId realized
///      with viewport Y drift &lt;= 1.0 DIP, without triggering end-follow or fake unseen counts.
///   2. New messages arriving before trailing live FriendActivityBubbleViewModels must:
///      (2A) keep auto-follow pinned at the bottom (including right after return-to-bottom),
///      (2B) after an explicit reader scroll-up, keep the visible MessageId anchored (&lt;= 1.0 DIP)
///           and increment UnseenCount by exactly +1 per countable message (+0 for tool revisions
///           and DayDividerViewModel),
///      (2C) clear UnseenCount to 0 on return-to-bottom and continue following subsequent tail arrivals.
/// Synthetic data only — never reads or renders user data.
/// </summary>
internal static class ScrollSemanticsAcceptanceChecks
{
    private const double AnchorDriftLimitDip = 1.0;
    private const double BottomGapLimitDip = 1.0;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetThreadTimes(
        IntPtr hThread,
        out long creationTime,
        out long exitTime,
        out long kernelTime,
        out long userTime);

    private static double GetCurrentThreadCpuMs() =>
        GetThreadTimes(GetCurrentThread(), out _, out _, out var kernel, out var user)
            ? (kernel + user) / 10000.0
            : 0;

    internal static void RunAll(int repeat = 1) => RunCore(runPrepend: true, runTailBeforeActivity: true, repeat);

    internal static void RunPrependOnly(int repeat = 1) => RunCore(runPrepend: true, runTailBeforeActivity: false, repeat);

    internal static void RunTailActivityOnly(int repeat = 1) => RunCore(runPrepend: false, runTailBeforeActivity: true, repeat);

    private static void RunCore(bool runPrepend, bool runTailBeforeActivity, int repeat)
    {
        repeat = Math.Max(1, repeat);
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var previousReduced = Motion.IsReduced;
        Motion.SetUserReduced(false);
        try
        {
            var frame = new DispatcherFrame();
            var task = RunAsync(runPrepend, runTailBeforeActivity, repeat);
            _ = task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
                TaskScheduler.FromCurrentSynchronizationContext());
            Dispatcher.PushFrame(frame);
            task.GetAwaiter().GetResult();
        }
        finally
        {
            Motion.SetUserReduced(previousReduced);
        }
    }

    private static async Task RunAsync(bool runPrepend, bool runTailBeforeActivity, int repeat)
    {
        Console.WriteLine("========================================================================");
        Console.WriteLine($"SCROLL SEMANTICS ACCEPTANCE (runtime={RuntimeInformation.FrameworkDescription}, OS={Environment.OSVersion}, repeat={repeat})");
        Console.WriteLine("========================================================================");

        var allFailures = new List<string>();
        for (var round = 1; round <= repeat; round++)
        {
            Console.WriteLine($"\n=== Round {round}/{repeat} ===");
            if (runPrepend)
            {
                var prependFailures = await VerifyPrependHistoryAnchoringAsync(round);
                foreach (var f in prependFailures) allFailures.Add($"[Round {round}][Prepend] {f}");
                var edgeMergeFailures = await VerifyPrependWithHistoryEdgeAndSameDayMergeAsync(round);
                foreach (var f in edgeMergeFailures) allFailures.Add($"[Round {round}][PrependEdgeMerge] {f}");
            }
            if (runTailBeforeActivity)
            {
                var tailFailures = await VerifyTailMessagesBeforeActivityBubblesAsync(round);
                foreach (var f in tailFailures) allFailures.Add($"[Round {round}][TailBeforeActivity] {f}");
            }
        }

        Console.WriteLine("\n========================================================================");
        if (allFailures.Count > 0)
        {
            Console.WriteLine($"FAIL: scroll semantics acceptance found {allFailures.Count} violation(s):");
            foreach (var failure in allFailures) Console.WriteLine("  - " + failure);
            throw new InvalidOperationException(
                $"Scroll semantics acceptance failed ({allFailures.Count} violation(s)):\n  " +
                string.Join("\n  ", allFailures));
        }

        Console.WriteLine($"PASS: scroll semantics acceptance passed all checks ({repeat} round(s), drift<={AnchorDriftLimitDip:F1} DIP, bottomGap<={BottomGapLimitDip:F1} DIP).");
    }

    // -------------------------------------------------------------------------
    // Scenario 1: PrependTimeline History Anchoring (original MessageId + viewport Y)
    // -------------------------------------------------------------------------
    private static async Task<List<string>> VerifyPrependHistoryAnchoringAsync(int round)
    {
        var failures = new List<string>();
        Console.WriteLine("--- Scenario 1: PrependTimeline History Anchoring ---");
        var setup = BuildScenarioGroup(baseMessageCount: 160, activeFriendCount: 2, seedBase: 10000 + round * 1000);
        using var feed = setup.Feed;
        var view = new ChatView { DataContext = new ChatFixture(setup.Group) };
        var window = new Window
        {
            Content = view,
            Width = 1200,
            Height = 820,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = $"Scroll semantics acceptance — Prepend (round {round})"
        };
        window.Show();
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            await UntilAsync(() => !history.IsPreparing && history.ActiveList is { IsLoaded: true }, 15000, "MessageHistory ready");
            await WaitDistinctFramesAsync(3);
            await FlushAsync(view, DispatcherPriority.ApplicationIdle);

            var list = history.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();
            var dpi = VisualTreeHelper.GetDpi(view);

            // Reader scrolls up into the upper history (well away from both 0 and bottom)
            SignalKey(list, Key.Home);
            viewer.ScrollToVerticalOffset(560);
            await WaitDistinctFramesAsync(3);
            await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);
            await Task.Delay(120);
            await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);

            var anchorBefore = FindFirstFullyVisibleMessage(list, viewer);
            if (anchorBefore is null)
            {
                failures.Add("setup could not locate a fully visible MessageItemViewModel before PrependTimeline");
                return failures;
            }

            var anchorMsg = anchorBefore.Value.Message;
            var anchorId = anchorMsg.MessageId!.Value;
            var anchorIndexBefore = list.Items.IndexOf(anchorMsg);
            var anchorYBefore = anchorBefore.Value.ViewportY;
            var offsetBefore = viewer.VerticalOffset;
            var extentBefore = viewer.ExtentHeight;
            var followsBefore = ChatScroll.FollowsEnd(list);
            var unseenBefore = ChatScroll.GetUnseenCount(list);

            Console.WriteLine($"  BEFORE: dpi={dpi.DpiScaleX * 100:F0}% items={list.Items.Count} anchorId={anchorId} anchorIndex={anchorIndexBefore} " +
                $"anchorY={anchorYBefore:F2} offset={offsetBefore:F1} extent={extentBefore:F1} followsEnd={followsBefore} unseen={unseenBefore}");

            if (followsBefore)
                failures.Add("setup expected followsEnd=False before PrependTimeline");

            // Track diagnostic telemetry without gating on host CPU speed
            var bubblePublishEmpty = 0;
            foreach (var b in setup.Group.ChatItems.OfType<FriendActivityBubbleViewModel>())
                b.PropertyChanged += (_, a) => { if (string.IsNullOrEmpty(a.PropertyName)) bubblePublishEmpty++; };
            var collectionEvents = 0;
            ((INotifyCollectionChanged)setup.Group.ChatItems).CollectionChanged += (_, _) => collectionEvents++;

            // Build 50 older history messages spanning an earlier calendar day
            var olderStart = setup.EarliestTimestamp.AddHours(-18);
            var older = Enumerable.Range(0, 50).Select(k =>
            {
                var at = olderStart.AddMinutes(k * 2);
                var msg = new MessageItemViewModel(
                    k % 3 == 0 ? null : setup.Friends[k % setup.Friends.Length],
                    $"合成补历史消息 #{k + 1}：验证 PrependTimeline 后原可见消息 ID 与视口 Y 坐标稳定。",
                    at)
                {
                    MessageId = DeterministicGuid(50000 + round * 1000 + k)
                };
                return ((ChatItemViewModel)msg, at);
            }).ToArray();

            // Observe first 3 distinct RenderingTime frames immediately following PrependTimeline,
            // looking up the anchor strictly by MessageId and asserting visibility & <=1 DIP drift per frame.
            var frameObservations = new List<string>();
            var frameResults = new List<(int Frame, bool Realized, bool Visible, double ViewportY, double AbsDrift, double Offset, string TopId)>();
            var observedFrames = 0;
            var lastRenderingTime = TimeSpan.MinValue;
            EventHandler frameObserver = (_, args) =>
            {
                var rt = (args as RenderingEventArgs)?.RenderingTime ?? TimeSpan.Zero;
                if (rt == lastRenderingTime || observedFrames >= 3) return;
                lastRenderingTime = rt;
                observedFrames++;
                var state = FindMessageInViewportById(list, viewer, anchorId);
                var topNow = FindFirstFullyVisibleMessage(list, viewer);
                var absDrift = state.Realized ? Math.Abs(state.ViewportY - anchorYBefore) : double.NaN;
                var driftStr = !state.Realized ? "UNREALIZED" : $"{state.ViewportY - anchorYBefore:+0.00;-0.00;0.00}DIP";
                var topIdShort = topNow?.Message.MessageId?.ToString()[..8] ?? "none";
                frameResults.Add((observedFrames, state.Realized, state.VisibleInViewport, state.ViewportY, absDrift, viewer.VerticalOffset, topIdShort));
                frameObservations.Add($"f{observedFrames}[realized={state.Realized},vis={state.VisibleInViewport},anchorY={(state.Realized ? $"{state.ViewportY:F2}" : "NaN")},drift={driftStr},off={viewer.VerticalOffset:F1},topId={topIdShort}]");
            };

            CompositionTarget.Rendering += frameObserver;
            double syncWallMs, syncCpuMs;
            try
            {
                var cpuStart = GetCurrentThreadCpuMs();
                var sw = Stopwatch.StartNew();
                setup.Group.PrependTimeline(older, afterIndex: 0);
                sw.Stop();
                syncWallMs = sw.Elapsed.TotalMilliseconds;
                syncCpuMs = GetCurrentThreadCpuMs() - cpuStart;

                await UntilAsync(() => observedFrames >= 3, 4000, "3 distinct render frames after PrependTimeline");
                await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);
                await Task.Delay(150);
                await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);
            }
            finally
            {
                CompositionTarget.Rendering -= frameObserver;
            }

            var anchorIndexAfter = FindMessageIndexById(list, anchorId);
            var settledAnchor = FindMessageInViewportById(list, viewer, anchorId);
            var anchorRealizedAfter = settledAnchor.Realized;
            var anchorVisibleAfter = settledAnchor.VisibleInViewport;
            var anchorYAfter = settledAnchor.Realized ? settledAnchor.ViewportY : double.NaN;
            var anchorDrift = double.IsNaN(anchorYAfter) ? double.NaN : Math.Abs(anchorYAfter - anchorYBefore);
            var currentTopAfter = FindFirstFullyVisibleMessage(list, viewer);
            var followsAfter = ChatScroll.FollowsEnd(list);
            var unseenAfter = ChatScroll.GetUnseenCount(list);

            Console.WriteLine($"  FRAMES: {string.Join(" | ", frameObservations)}");
            Console.WriteLine($"  AFTER : items={list.Items.Count} anchorId={anchorId} anchorIndex={anchorIndexBefore}->{anchorIndexAfter} " +
                $"realized={anchorRealizedAfter} visible={anchorVisibleAfter} anchorY={anchorYBefore:F2}->{anchorYAfter:F2} (absDrift={anchorDrift:F2} DIP) " +
                $"offset={offsetBefore:F1}->{viewer.VerticalOffset:F1} extent={extentBefore:F1}->{viewer.ExtentHeight:F1} " +
                $"followsEnd={followsAfter} unseen={unseenBefore}->{unseenAfter}");
            Console.WriteLine($"  CURRENT_TOP_VISIBLE: id={currentTopAfter?.Message.MessageId} index={(currentTopAfter is { } t ? list.Items.IndexOf(t.Message) : -1)} y={currentTopAfter?.ViewportY:F2}");
            Console.WriteLine($"  METRICS (info): syncWall={syncWallMs:F1}ms syncCpu={syncCpuMs:F1}ms collectionChanged={collectionEvents} bubblePublishEmpty={bubblePublishEmpty}");

            if (anchorIndexAfter <= anchorIndexBefore)
                failures.Add($"anchor MessageId={anchorId} index did not shift down after prepending 50 items ({anchorIndexBefore}->{anchorIndexAfter})");
            if (frameResults.Count < 3)
                failures.Add($"expected 3 distinct RenderingTime frames after PrependTimeline, observed {frameResults.Count}");
            foreach (var fr in frameResults)
            {
                if (!fr.Realized || !fr.Visible)
                    failures.Add($"frame f{fr.Frame}: original anchor MessageId={anchorId} not visible in viewport (realized={fr.Realized}, visible={fr.Visible}, offset={fr.Offset:F1}, topId={fr.TopId})");
                else if (fr.AbsDrift > AnchorDriftLimitDip)
                    failures.Add($"frame f{fr.Frame}: original anchor MessageId={anchorId} drifted {fr.AbsDrift:F2} DIP (> {AnchorDriftLimitDip:F1} DIP): y={anchorYBefore:F2}->{fr.ViewportY:F2}");
            }
            if (!anchorRealizedAfter || !anchorVisibleAfter || double.IsNaN(anchorYAfter))
                failures.Add($"settled: original anchor MessageId={anchorId} is not visible in viewport after PrependTimeline (realized={anchorRealizedAfter}, visible={anchorVisibleAfter}, currentTop={currentTopAfter?.Message.MessageId}, offset={offsetBefore:F1}->{viewer.VerticalOffset:F1})");
            else if (anchorDrift > AnchorDriftLimitDip)
                failures.Add($"settled: original anchor MessageId={anchorId} drifted {anchorDrift:F2} DIP (> {AnchorDriftLimitDip:F1} DIP): y={anchorYBefore:F2}->{anchorYAfter:F2}");
            if (followsAfter)
                failures.Add("PrependTimeline unexpectedly re-enabled FollowsEnd");
            if (unseenAfter != unseenBefore)
                failures.Add($"PrependTimeline changed UnseenCount ({unseenBefore}->{unseenAfter}); older history must not count as unseen");
        }
        finally
        {
            window.Close();
            await FlushAsync(window, DispatcherPriority.ApplicationIdle);
        }

        Console.WriteLine(failures.Count == 0
            ? "  RESULT: PASS (Scenario 1)"
            : $"  RESULT: FAIL (Scenario 1, {failures.Count} violation(s))");
        return failures;
    }

    // -------------------------------------------------------------------------
    // Scenario 1B: Production HistoryEdgeViewModel at index 0 + top-of-list
    //              same-day DayDivider junction merge (first 3 frames + settled)
    // -------------------------------------------------------------------------
    private static async Task<List<string>> VerifyPrependWithHistoryEdgeAndSameDayMergeAsync(int round)
    {
        var failures = new List<string>();
        Console.WriteLine("--- Scenario 1B: PrependTimeline with HistoryEdge at 0 & Same-Day Junction Merge ---");
        var setup = BuildScenarioGroup(baseMessageCount: 120, activeFriendCount: 1, seedBase: 30000 + round * 1000, includeHistoryEdge: true);
        using var feed = setup.Feed;
        var view = new ChatView { DataContext = new ChatFixture(setup.Group) };
        var window = new Window
        {
            Content = view,
            Width = 1200,
            Height = 820,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = $"Scroll semantics acceptance — Prepend Edge Merge (round {round})"
        };
        window.Show();
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            await UntilAsync(() => !history.IsPreparing && history.ActiveList is { IsLoaded: true }, 15000, "MessageHistory ready");
            await WaitDistinctFramesAsync(3);
            await FlushAsync(view, DispatcherPriority.ApplicationIdle);

            var list = history.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();

            // Scroll all the way to the top where HistoryEdgeViewModel (index 0) and the junction DayDivider (index 1) are visible.
            SignalKey(list, Key.Home);
            viewer.ScrollToTop();
            await WaitDistinctFramesAsync(3);
            await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);
            await Task.Delay(80);
            await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);

            if (list.Items.Count < 3 || list.Items[0] is not HistoryEdgeViewModel edge || list.Items[1] is not DayDividerViewModel oldDivider)
            {
                failures.Add("setup expected HistoryEdgeViewModel at index 0 and DayDividerViewModel at index 1");
                return failures;
            }

            var anchorBefore = FindFirstFullyVisibleMessage(list, viewer);
            if (anchorBefore is null)
            {
                failures.Add("setup could not locate a fully visible MessageItemViewModel at top of list");
                return failures;
            }

            var anchorMsg = anchorBefore.Value.Message;
            var anchorId = anchorMsg.MessageId!.Value;
            var anchorIndexBefore = list.Items.IndexOf(anchorMsg);
            var anchorYBefore = anchorBefore.Value.ViewportY;
            var edgeIndex = setup.Group.Items.IndexOf(edge);

            // Build 40 older messages ending on the SAME local calendar day as oldDivider, with a different author on the last message
            // so the old junction DayDivider merges/removes while the anchor's group header remains unchanged.
            var sameDayEnd = setup.EarliestTimestamp.AddMinutes(-2);
            var older = Enumerable.Range(0, 40).Select(k =>
            {
                var at = sameDayEnd.AddMinutes(-(39 - k) * 2);
                var author = k == 39 ? (anchorMsg.IsMine ? setup.Friends[0] : null) : (k % 2 == 0 ? null : setup.Friends[0]);
                var msg = new MessageItemViewModel(author, $"合成同日补历史消息 #{k + 1}：验证 HistoryEdge 置顶与同日分隔合并。", at)
                {
                    MessageId = DeterministicGuid(55000 + round * 1000 + k)
                };
                return ((ChatItemViewModel)msg, at);
            }).ToArray();

            var frameResults = new List<(int Frame, bool Realized, bool Visible, double ViewportY, double AbsDrift, double Offset)>();
            var observedFrames = 0;
            var lastRenderingTime = TimeSpan.MinValue;
            EventHandler frameObserver = (_, args) =>
            {
                var rt = (args as RenderingEventArgs)?.RenderingTime ?? TimeSpan.Zero;
                if (rt == lastRenderingTime || observedFrames >= 3) return;
                lastRenderingTime = rt;
                observedFrames++;
                var state = FindMessageInViewportById(list, viewer, anchorId);
                var absDrift = state.Realized ? Math.Abs(state.ViewportY - anchorYBefore) : double.NaN;
                frameResults.Add((observedFrames, state.Realized, state.VisibleInViewport, state.ViewportY, absDrift, viewer.VerticalOffset));
            };

            CompositionTarget.Rendering += frameObserver;
            try
            {
                setup.Group.PrependTimeline(older, afterIndex: edgeIndex);
                await UntilAsync(() => observedFrames >= 3, 4000, "3 distinct render frames after edge-merge PrependTimeline");
                await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);
                await Task.Delay(120);
                await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);
            }
            finally
            {
                CompositionTarget.Rendering -= frameObserver;
            }

            var settled = FindMessageInViewportById(list, viewer, anchorId);
            var settledDrift = settled.Realized ? Math.Abs(settled.ViewportY - anchorYBefore) : double.NaN;
            var oldDividerRemoved = !list.Items.Contains(oldDivider);
            Console.WriteLine($"  EDGE_MERGE: anchorIndex={anchorIndexBefore}->{FindMessageIndexById(list, anchorId)} oldDividerRemoved={oldDividerRemoved} " +
                $"frames=[{string.Join(", ", frameResults.Select(r => $"f{r.Frame}:{r.AbsDrift:F2}DIP"))}] " +
                $"settled={settledDrift:F2}DIP followsEnd={ChatScroll.FollowsEnd(list)} unseen={ChatScroll.GetUnseenCount(list)}");

            if (!oldDividerRemoved)
                failures.Add("same-day PrependTimeline did not merge/remove the old junction DayDividerViewModel");
            foreach (var fr in frameResults)
            {
                if (!fr.Realized || !fr.Visible || fr.AbsDrift > AnchorDriftLimitDip)
                    failures.Add($"frame f{fr.Frame}: anchor drifted {fr.AbsDrift:F2} DIP (realized={fr.Realized}, visible={fr.Visible}, offset={fr.Offset:F1})");
            }
            if (!settled.Realized || !settled.VisibleInViewport || double.IsNaN(settledDrift) || settledDrift > AnchorDriftLimitDip)
                failures.Add($"settled: anchor drifted {settledDrift:F2} DIP (realized={settled.Realized}, visible={settled.VisibleInViewport})");
            if (ChatScroll.FollowsEnd(list))
                failures.Add("edge-merge PrependTimeline unexpectedly re-enabled FollowsEnd");
            if (ChatScroll.GetUnseenCount(list) != 0)
                failures.Add($"edge-merge PrependTimeline raised UnseenCount={ChatScroll.GetUnseenCount(list)}");
        }
        finally
        {
            window.Close();
            await FlushAsync(window, DispatcherPriority.ApplicationIdle);
        }

        Console.WriteLine(failures.Count == 0
            ? "  RESULT: PASS (Scenario 1B)"
            : $"  RESULT: FAIL (Scenario 1B, {failures.Count} violation(s))");
        return failures;
    }

    // -------------------------------------------------------------------------
    // Scenario 2: New Messages Arriving Before Trailing Live Activity Bubbles
    //   2A: Return-to-bottom + continuous auto-follow while pinned at bottom
    //   2B: Active user scroll-up -> viewport stays anchored (<=1 DIP) & exact +1 unseen per countable message
    //   2C: Return-to-bottom clears UnseenCount to 0 and keeps following subsequent tail arrivals
    // -------------------------------------------------------------------------
    private static async Task<List<string>> VerifyTailMessagesBeforeActivityBubblesAsync(int round)
    {
        var failures = new List<string>();
        Console.WriteLine("--- Scenario 2: Tail Messages Arriving Before Trailing Activity Bubbles ---");
        var setup = BuildScenarioGroup(baseMessageCount: 160, activeFriendCount: 4, seedBase: 20000 + round * 1000);
        using var feed = setup.Feed;
        var view = new ChatView { DataContext = new ChatFixture(setup.Group) };
        var window = new Window
        {
            Content = view,
            Width = 1200,
            Height = 820,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = $"Scroll semantics acceptance — Tail Before Activity (round {round})"
        };
        window.Show();
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory");
            await UntilAsync(() => !history.IsPreparing && history.ActiveList is { IsLoaded: true }, 15000, "MessageHistory ready");
            await WaitDistinctFramesAsync(3);
            await FlushAsync(view, DispatcherPriority.ApplicationIdle);

            var list = history.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();
            var newMessagesButton = (Button)view.FindName("NewMessagesButton");

            var trailingBubbles = CountTrailingActivityBubbles(list);
            Console.WriteLine($"  SETUP: items={list.Items.Count} trailingActivityBubbles={trailingBubbles} followsEnd={ChatScroll.FollowsEnd(list)} bottomGap={BottomGap(viewer):F2}");
            if (trailingBubbles == 0)
            {
                failures.Add("setup precondition failed: no trailing FriendActivityBubbleViewModel at tail of ChatItems");
                return failures;
            }

            // -----------------------------------------------------------------
            // Stage 2A: Start scrolled up -> return to bottom -> append 8 new messages before trailing activity bubbles
            // -----------------------------------------------------------------
            Console.WriteLine("  [Stage 2A] Return-to-bottom then continuous tail follow before activity bubbles:");
            SignalKey(list, Key.Home);
            viewer.ScrollToTop();
            await WaitDistinctFramesAsync(2);
            await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);

            var nextTimestamp = setup.LatestTimestamp.AddSeconds(10);
            var nextSeq = setup.NextToolSequence;
            var msgCounter = 0;

            // Explicit return to bottom (matching S4A -> S4B sequence)
            ChatScroll.ScrollToEnd(list, readerInitiated: true);
            await UntilAsync(() => BottomGap(viewer) <= BottomGapLimitDip, 5000, "Stage 2A initial ScrollToEnd");
            await WaitDistinctFramesAsync(2);
            await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);

            var initialFollow = ChatScroll.FollowsEnd(list);
            var initialGap = BottomGap(viewer);
            var initialUnseen = ChatScroll.GetUnseenCount(list);
            Console.WriteLine($"    after ScrollToEnd: followsEnd={initialFollow} bottomGap={initialGap:F2} unseen={initialUnseen}");
            if (!initialFollow || initialGap > BottomGapLimitDip || initialUnseen != 0)
                failures.Add($"[2A] initial return-to-bottom did not settle pinned (followsEnd={initialFollow}, gap={initialGap:F2}, unseen={initialUnseen})");

            var stage2AFollowBroken = false;
            for (var k = 0; k < 8; k++)
            {
                msgCounter++;
                nextTimestamp = nextTimestamp.AddSeconds(5);
                var friend = setup.Friends[k % setup.Friends.Length];
                var body = k % 4 == 3
                    ? $"[2A-{k}] 贴底追底 14 行长消息：\n" + string.Join("\n", Enumerable.Range(1, 14).Select(l => $"行 {l:D2}：测试活动气泡前长消息折行与贴底跟随。"))
                    : $"[2A-{k}] 贴底追底实时消息 #{msgCounter}。";
                var incoming = new MessageItemViewModel(k == 2 ? null : friend, body, nextTimestamp)
                {
                    MessageId = DeterministicGuid(60000 + round * 1000 + msgCounter)
                };
                setup.Group.AppendTimeline(incoming, nextTimestamp);

                // Interleave a live tool update on an attributed active friend's bubble
                if (setup.LiveAttributions.Length > 0)
                {
                    var attr = setup.LiveAttributions[k % setup.LiveAttributions.Length];
                    feed.ApplyPage(new(setup.Group.ProjectId!.Value, Guid.Empty,
                    [
                        new TimelineActivityView
                        {
                            Sequence = nextSeq++,
                            ActivityId = setup.LiveToolRows[k % setup.LiveToolRows.Length].ActivityId,
                            AgentId = attr.AgentId,
                            MembershipId = attr.MembershipId,
                            BranchId = Guid.Empty,
                            SessionKey = $"live-s-{k % setup.LiveToolRows.Length}",
                            Kind = "tool",
                            Subtype = "edit",
                            Summary = $"[2A-{k}] 实时工具进度",
                            Status = "observed",
                            StartedAt = nextTimestamp,
                            ObservedAt = nextTimestamp,
                            TimeSource = "receiver_observed"
                        }
                    ], false, nextSeq));
                }

                await WaitDistinctFramesAsync(2);
                await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);
                await Task.Delay(50);
                await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);

                var msgIndex = list.Items.IndexOf(incoming);
                var tailBubblesNow = CountTrailingActivityBubbles(list);
                var followsNow = ChatScroll.FollowsEnd(list);
                var gapNow = BottomGap(viewer);
                var unseenNow = ChatScroll.GetUnseenCount(list);

                Console.WriteLine($"    k={k} id={incoming.MessageId.Value.ToString()[..8]} idx={msgIndex}/{list.Items.Count - 1} " +
                    $"trailingBubbles={tailBubblesNow} followsEnd={followsNow} off={viewer.VerticalOffset:F1} scrollH={viewer.ScrollableHeight:F1} " +
                    $"gap={gapNow:F2} unseen={unseenNow}");

                if (msgIndex < 0 || msgIndex >= list.Items.Count - 1)
                    failures.Add($"[2A k={k}] expected new message to land before trailing activity bubbles, got index={msgIndex}/{list.Items.Count - 1}");
                if (!followsNow || gapNow > BottomGapLimitDip || unseenNow != 0)
                {
                    if (!stage2AFollowBroken)
                    {
                        failures.Add($"[2A k={k}] lost auto-follow after message before trailing activity bubbles (followsEnd={followsNow}, gap={gapNow:F2} DIP, unseen={unseenNow}, msgIdx={msgIndex}/{list.Items.Count - 1})");
                        stage2AFollowBroken = true;
                    }
                }
            }
            if (stage2AFollowBroken)
                failures.Add($"[2A final] after 8 pinned tail messages: followsEnd={ChatScroll.FollowsEnd(list)}, finalBottomGap={BottomGap(viewer):F2} DIP, unseen={ChatScroll.GetUnseenCount(list)}");

            // -----------------------------------------------------------------
            // Stage 2B: Re-pin -> WPF synthetic upward wheel scroll -> anchor stays <=1 DIP & +1 unseen per countable message
            // -----------------------------------------------------------------
            Console.WriteLine("  [Stage 2B] WPF synthetic wheel scroll-up -> viewport anchored & exact +1 unseen per countable message:");
            ChatScroll.ScrollToEnd(list, readerInitiated: true);
            await UntilAsync(() => BottomGap(viewer) <= BottomGapLimitDip, 5000, "Stage 2B re-pin before scroll-up");
            await WaitDistinctFramesAsync(2);
            await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);

            var pinnedOffset = viewer.VerticalOffset;
            var targetUpOffset = Math.Max(120, viewer.ScrollableHeight * 0.45);
            // Note: uses WPF synthetic PreviewMouseWheel + ScrollToVerticalOffset (not OS SendInput).
            SignalWheel(list, down: false);
            viewer.ScrollToVerticalOffset(targetUpOffset);
            await WaitDistinctFramesAsync(3);
            await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);
            await Task.Delay(120);
            await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);

            var anchor2B = FindFirstFullyVisibleMessage(list, viewer);
            if (anchor2B is null)
            {
                failures.Add("[2B] setup could not locate a fully visible MessageItemViewModel after scrolling up");
                return failures;
            }
            var anchor2BId = anchor2B.Value.Message.MessageId!.Value;
            var anchor2BYBefore = anchor2B.Value.ViewportY;
            var unseenStart2B = ChatScroll.GetUnseenCount(list);
            Console.WriteLine($"    scrolled up (WPF synthetic PreviewMouseWheel): offset={pinnedOffset:F1}->{viewer.VerticalOffset:F1} followsEnd={ChatScroll.FollowsEnd(list)} " +
                $"anchorId={anchor2BId} anchorY={anchor2BYBefore:F2} unseen={unseenStart2B}");

            if (ChatScroll.FollowsEnd(list))
                failures.Add("[2B] setup failed: FollowsEnd remained True after WPF synthetic upward wheel event");
            if (unseenStart2B != 0)
                failures.Add($"[2B] setup expected unseen=0 right after scrolling up, got {unseenStart2B}");

            var expectedUnseen = 0;
            // 6 steps: 4 countable messages, 1 non-countable live tool revision, 1 midnight-crossing countable message (assert DayDividerViewModel inserted, then UnseenCount += 1 only)
            for (var step = 1; step <= 6; step++)
            {
                string stepKind;
                int expectedDelta;
                var msgIndex = -1;
                var crossDay = step == 6;
                var dayDividersBefore = list.Items.OfType<DayDividerViewModel>().Count();
                DateTime? expectedDayDate = null;
                if (step == 4)
                {
                    // Non-countable live tool revision
                    stepKind = "tool_revision(+0)";
                    expectedDelta = 0;
                    nextTimestamp = nextTimestamp.AddSeconds(5);
                    var attr = setup.LiveAttributions[0];
                    feed.ApplyPage(new(setup.Group.ProjectId!.Value, Guid.Empty,
                    [
                        new TimelineActivityView
                        {
                            Sequence = nextSeq++,
                            ActivityId = setup.LiveToolRows[0].ActivityId,
                            AgentId = attr.AgentId,
                            MembershipId = attr.MembershipId,
                            BranchId = Guid.Empty,
                            SessionKey = "live-s-0",
                            Kind = "tool",
                            Subtype = "edit",
                            Summary = "[2B] 非消息工具修订不应加未读",
                            Status = "observed",
                            StartedAt = nextTimestamp,
                            ObservedAt = nextTimestamp,
                            TimeSource = "receiver_observed"
                        }
                    ], false, nextSeq));
                }
                else
                {
                    msgCounter++;
                    nextTimestamp = crossDay
                        ? new DateTimeOffset(nextTimestamp.ToLocalTime().Date.AddDays(1).AddHours(9), nextTimestamp.ToLocalTime().Offset).ToUniversalTime()
                        : nextTimestamp.AddSeconds(15);
                    if (crossDay) expectedDayDate = nextTimestamp.ToLocalTime().Date;
                    stepKind = crossDay ? "next_day_msg(+1,excl DayDivider)" : $"countable_msg_{step}(+1)";
                    expectedDelta = 1;
                    var friend = setup.Friends[step % setup.Friends.Length];
                    var msg = new MessageItemViewModel(friend, $"[2B-{step}] 向上阅读期间到达的新消息 #{msgCounter}。", nextTimestamp)
                    {
                        MessageId = DeterministicGuid(70000 + round * 1000 + msgCounter)
                    };
                    setup.Group.AppendTimeline(msg, nextTimestamp);
                    msgIndex = FindMessageIndexById(list, msg.MessageId.Value);
                }

                await WaitDistinctFramesAsync(2);
                await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);
                await Task.Delay(50);
                await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);

                var dayDividersAfter = list.Items.OfType<DayDividerViewModel>().Count();
                if (crossDay)
                {
                    var precedingDivider = msgIndex > 0 ? list.Items[msgIndex - 1] as DayDividerViewModel : null;
                    Console.WriteLine($"    [2B step=6 cross-day check] dayDividers={dayDividersBefore}->{dayDividersAfter} " +
                        $"precedingItem={(msgIndex > 0 ? list.Items[msgIndex - 1]?.GetType().Name : "none")} " +
                        $"dividerDate={precedingDivider?.Date:yyyy-MM-dd} expectedDate={expectedDayDate:yyyy-MM-dd}");
                    if (dayDividersAfter != dayDividersBefore + 1 || precedingDivider is null || precedingDivider.Date != expectedDayDate)
                        failures.Add($"[2B step=6 cross-day] expected DayDividerViewModel({expectedDayDate:yyyy-MM-dd}) to be inserted right before next-day message (dayDividers={dayDividersBefore}->{dayDividersAfter}, preceding={precedingDivider?.GetType().Name}/{precedingDivider?.Date:yyyy-MM-dd})");
                }

                expectedUnseen += expectedDelta;
                var actualUnseen = ChatScroll.GetUnseenCount(list);
                var activeUnseen = history.ActiveUnseenCount;
                var followsNow = ChatScroll.FollowsEnd(list);
                var anchorState = FindMessageInViewportById(list, viewer, anchor2BId);
                var yAfter = anchorState.Realized ? anchorState.ViewportY : double.NaN;
                var drift = double.IsNaN(yAfter) ? double.NaN : Math.Abs(yAfter - anchor2BYBefore);

                Console.WriteLine($"    step={step} ({stepKind}) msgIdx={msgIndex}/{list.Items.Count - 1} " +
                    $"unseen={actualUnseen}(expected={expectedUnseen},hostBound={activeUnseen}) followsEnd={followsNow} " +
                    $"anchorY={anchor2BYBefore:F2}->{yAfter:F2} (absDrift={drift:F2} DIP, visible={anchorState.VisibleInViewport})");

                if (expectedDelta > 0 && (msgIndex < 0 || msgIndex >= list.Items.Count - 1))
                    failures.Add($"[2B step={step}] expected countable message before trailing activity bubbles, got index={msgIndex}/{list.Items.Count - 1}");
                if (actualUnseen != expectedUnseen)
                    failures.Add($"[2B step={step} {stepKind}] UnseenCount={actualUnseen}, expected={expectedUnseen}");
                if (activeUnseen != actualUnseen)
                    failures.Add($"[2B step={step}] ChatHistoryHost.ActiveUnseenCount ({activeUnseen}) diverged from ChatScroll.UnseenCount ({actualUnseen})");
                if (followsNow)
                    failures.Add($"[2B step={step}] FollowsEnd unexpectedly flipped to True while reader scrolled up");
                if (!anchorState.Realized || !anchorState.VisibleInViewport || double.IsNaN(yAfter) || drift > AnchorDriftLimitDip)
                    failures.Add($"[2B step={step}] reader anchor MessageId={anchor2BId} lost visibility or drifted {drift:F2} DIP (> {AnchorDriftLimitDip:F1} DIP)");
            }

            // Extra silent working bubble arrival while scrolled up must add +0 unseen and preserve anchor.
            if (setup.IdleFriend is { } silentFriend)
            {
                var bubblesBefore = CountTrailingActivityBubbles(list);
                nextTimestamp = nextTimestamp.AddSeconds(5);
                using (var batch = setup.Group.BeginMemberUpdate())
                {
                    silentFriend.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
                    {
                        Status = ReceiverStatuses.Live,
                        Session = ReceiverSessionStates.Ready,
                        Activity = ReceiverActivities.Responding,
                        ReportedAt = nextTimestamp,
                        ExpiresAt = nextTimestamp.AddMinutes(15)
                    }, true, nextTimestamp));
                    setup.Group.Thinking.Update([.. setup.Friends, silentFriend]);
                }
                await WaitDistinctFramesAsync(2);
                await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);
                var bubblesAfter = CountTrailingActivityBubbles(list);
                var unseenAfterSilent = ChatScroll.GetUnseenCount(list);
                var anchorSilent = FindMessageInViewportById(list, viewer, anchor2BId);
                var driftSilent = anchorSilent.Realized ? Math.Abs(anchorSilent.ViewportY - anchor2BYBefore) : double.NaN;
                Console.WriteLine($"    silent_bubble(+0): trailingBubbles={bubblesBefore}->{bubblesAfter} unseen={unseenAfterSilent}(expected={expectedUnseen}) " +
                    $"followsEnd={ChatScroll.FollowsEnd(list)} absDrift={driftSilent:F2} DIP");
                if (bubblesAfter <= bubblesBefore)
                    failures.Add($"[2B silent_bubble] expected new trailing silent activity bubble ({bubblesBefore}->{bubblesAfter})");
                if (unseenAfterSilent != expectedUnseen || history.ActiveUnseenCount != expectedUnseen)
                    failures.Add($"[2B silent_bubble] silent working bubble changed UnseenCount ({unseenAfterSilent}/{history.ActiveUnseenCount}, expected={expectedUnseen})");
                if (ChatScroll.FollowsEnd(list))
                    failures.Add("[2B silent_bubble] FollowsEnd flipped to True when silent bubble arrived");
                if (!anchorSilent.Realized || !anchorSilent.VisibleInViewport || double.IsNaN(driftSilent) || driftSilent > AnchorDriftLimitDip)
                    failures.Add($"[2B silent_bubble] anchor drifted {driftSilent:F2} DIP");
            }

            // -----------------------------------------------------------------
            // Stage 2C: Return to bottom clears UnseenCount to 0 and resumes auto-follow
            // -----------------------------------------------------------------
            Console.WriteLine("  [Stage 2C] Return-to-bottom clears unseen to 0 & resumes follow for subsequent arrivals:");
            var buttonVisibleBeforeReturn = newMessagesButton.IsVisible;
            var unseenBeforeReturn = ChatScroll.GetUnseenCount(list);
            Console.WriteLine($"    before return: unseen={unseenBeforeReturn} NewMessagesButton.IsVisible={buttonVisibleBeforeReturn}");
            if (!buttonVisibleBeforeReturn)
                failures.Add($"[2C] NewMessagesButton was not visible despite {expectedUnseen} unseen message(s) (actual UnseenCount={unseenBeforeReturn})");

            if (buttonVisibleBeforeReturn)
                InvokeButton(newMessagesButton);
            else
                ChatScroll.ScrollToEnd(list, readerInitiated: true);

            await UntilAsync(() => BottomGap(viewer) <= BottomGapLimitDip, 5000, "Stage 2C return to bottom");
            await WaitDistinctFramesAsync(3);
            await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);

            var unseenAfterReturn = ChatScroll.GetUnseenCount(list);
            var hostUnseenAfterReturn = history.ActiveUnseenCount;
            var followsAfterReturn = ChatScroll.FollowsEnd(list);
            var gapAfterReturn = BottomGap(viewer);
            Console.WriteLine($"    after return: unseen={unseenAfterReturn} hostUnseen={hostUnseenAfterReturn} " +
                $"NewMessagesButton.IsVisible={newMessagesButton.IsVisible} followsEnd={followsAfterReturn} bottomGap={gapAfterReturn:F2}");

            if (unseenAfterReturn != 0 || hostUnseenAfterReturn != 0)
                failures.Add($"[2C] UnseenCount did not clear to 0 after return-to-bottom (list={unseenAfterReturn}, host={hostUnseenAfterReturn})");
            if (newMessagesButton.IsVisible)
                failures.Add("[2C] NewMessagesButton stayed visible after return-to-bottom");
            if (!followsAfterReturn || gapAfterReturn > BottomGapLimitDip)
                failures.Add($"[2C] return-to-bottom did not settle pinned (followsEnd={followsAfterReturn}, bottomGap={gapAfterReturn:F2})");

            // Verify 2 subsequent messages arriving before trailing bubbles continue to follow the bottom
            for (var post = 1; post <= 2; post++)
            {
                msgCounter++;
                nextTimestamp = nextTimestamp.AddSeconds(10);
                var msg = new MessageItemViewModel(
                    setup.Friends[post % setup.Friends.Length],
                    $"[2C-post-{post}] 回底后继续到达的消息 #{msgCounter}。",
                    nextTimestamp)
                {
                    MessageId = DeterministicGuid(80000 + round * 1000 + msgCounter)
                };
                setup.Group.AppendTimeline(msg, nextTimestamp);
                await WaitDistinctFramesAsync(2);
                await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);
                await Task.Delay(50);
                await FlushAsync(viewer, DispatcherPriority.ApplicationIdle);

                var idx = list.Items.IndexOf(msg);
                var followsPost = ChatScroll.FollowsEnd(list);
                var gapPost = BottomGap(viewer);
                var unseenPost = ChatScroll.GetUnseenCount(list);
                Console.WriteLine($"    post={post} idx={idx}/{list.Items.Count - 1} followsEnd={followsPost} gap={gapPost:F2} unseen={unseenPost}");
                if (!followsPost || gapPost > BottomGapLimitDip || unseenPost != 0)
                    failures.Add($"[2C post={post}] post-return arrival before trailing activity bubbles lost auto-follow (followsEnd={followsPost}, gap={gapPost:F2}, unseen={unseenPost})");
            }
        }
        finally
        {
            window.Close();
            await FlushAsync(window, DispatcherPriority.ApplicationIdle);
        }

        Console.WriteLine(failures.Count == 0
            ? "  RESULT: PASS (Scenario 2)"
            : $"  RESULT: FAIL (Scenario 2, {failures.Count} violation(s))");
        return failures;
    }

    // -------------------------------------------------------------------------
    // Deterministic Synthetic Group Builder
    // -------------------------------------------------------------------------
    private sealed record ScenarioSetup(
        GroupViewModel Group,
        MemberViewModel[] Friends,
        MemberViewModel? IdleFriend,
        TimelineActivitiesViewModel Feed,
        ActivityTurnAttribution[] LiveAttributions,
        TimelineActivityView[] LiveToolRows,
        DateTimeOffset EarliestTimestamp,
        DateTimeOffset LatestTimestamp,
        long NextToolSequence);

    private static ScenarioSetup BuildScenarioGroup(int baseMessageCount, int activeFriendCount, int seedBase, bool includeHistoryEdge = false)
    {
        var palette = new (string Name, Color Start, Color End)[]
        {
            ("合成好友甲", Colors.Teal, Colors.SteelBlue),
            ("合成好友乙", Colors.DarkSlateBlue, Colors.MediumPurple),
            ("合成好友丙", Colors.SeaGreen, Colors.OliveDrab),
            ("合成好友丁", Colors.Chocolate, Colors.Coral)
        };
        var friends = Enumerable.Range(0, activeFriendCount)
            .Select(i => WorkPanelChecks.Friend(palette[i % palette.Length].Name, palette[i % palette.Length].Start, palette[i % palette.Length].End))
            .ToArray();
        var idleFriend = WorkPanelChecks.Friend("合成静默好友", Colors.SlateGray, Colors.DarkSlateGray);

        var projectId = DeterministicGuid(seedBase);
        var group = new GroupViewModel("合成滚动语义验收群", "", [Colors.Teal, Colors.SteelBlue], [.. friends, idleFriend], new Channel())
        {
            ProjectId = projectId
        };
        group.SetUserCallName("Exia");
        if (includeHistoryEdge)
        {
            group.Items.Add(new HistoryEdgeViewModel(() => Task.CompletedTask) { HasMore = true });
        }

        var latest = new DateTimeOffset(2026, 12, 14, 14, 0, 0, TimeSpan.Zero);
        var earliest = latest.AddMinutes(-baseMessageCount * 2);
        var roots = new List<MessageItemViewModel>(baseMessageCount);

        for (var i = 0; i < baseMessageCount; i++)
        {
            var at = earliest.AddMinutes(i * 2);
            var mine = i % 4 == 0;
            var body = i % 15 == 5
                ? $"合成历史消息 #{i + 1}：\n" + string.Join("\n", Enumerable.Range(1, 12).Select(l => $"第 {l:D2} 行：多行正文用于测试真实行高与像素虚拟化锚点。"))
                : $"合成历史消息 #{i + 1}：包含 `Symbol_{i + 1}` 与常规单段文本。";
            var msg = new MessageItemViewModel(mine ? null : friends[i % friends.Length], body, at)
            {
                MessageId = DeterministicGuid(seedBase + 100 + i)
            };
            group.AppendTimeline(msg, at);
            roots.Add(msg);
        }

        // Friends 0..1: live responding without StartedAt -> unattributed/timed tail bubbles
        // (TimeOf == DateTimeOffset.MaxValue), matching the real product state before a turn's
        // first attributed timestamp arrives. They remain at the tail of ChatItems so incoming
        // messages naturally insert at index < Count - 1 (before trailing activity bubbles).
        // Remaining friends (if any): attributed live turns with tool rows to exercise non-countable tool revisions.
        var attributedCount = Math.Max(0, activeFriendCount - 2);
        var tailUnstartedCount = Math.Min(2, activeFriendCount);
        var liveAttrs = Enumerable.Range(0, attributedCount).Select(i =>
        {
            var memberIndex = tailUnstartedCount + i;
            var member = friends[memberIndex];
            var anchor = roots[roots.Count - activeFriendCount - 1 + memberIndex];
            return new ActivityTurnAttribution(
                member.MembershipId!.Value,
                member.AgentId!.Value,
                $"accept-live-action-{seedBase}-{memberIndex}",
                DeterministicGuid(seedBase + 800 + memberIndex),
                anchor.MessageId!.Value,
                anchor.MessageId!.Value);
        }).ToArray();

        var seq = 1L;
        var liveTools = liveAttrs.Select((attr, idx) => new TimelineActivityView
        {
            Sequence = seq++,
            ActivityId = $"accept-live-tool-{seedBase}-{idx}",
            AgentId = attr.AgentId,
            MembershipId = attr.MembershipId,
            BranchId = Guid.Empty,
            SessionKey = $"live-s-{idx}",
            Kind = "tool",
            Subtype = "edit",
            Summary = $"合成活跃工具 #{idx + 1}",
            Status = "observed",
            StartedAt = latest.AddSeconds(-20),
            ObservedAt = latest,
            TimeSource = "receiver_observed"
        }).ToArray();

        using (var batch = group.BeginMemberUpdate())
        {
            for (var i = 0; i < friends.Length; i++)
            {
                var activeTurn = i >= tailUnstartedCount
                    ? new ReceiverActiveTurn
                    {
                        ExecutionId = DeterministicGuid(seedBase + 900 + i),
                        ActionId = liveAttrs[i - tailUnstartedCount].ActionId,
                        StartedAt = latest.AddSeconds(-15 - i * 3)
                    }
                    : null;
                friends[i].UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
                {
                    Status = ReceiverStatuses.Live,
                    Session = ReceiverSessionStates.Ready,
                    Activity = ReceiverActivities.Responding,
                    ActiveTurn = activeTurn,
                    ReportedAt = latest,
                    ExpiresAt = latest.AddMinutes(15)
                }, true, latest));
            }
            group.Thinking.Update(friends);
        }

        if (liveAttrs.Length > 0)
        {
            group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(
                projectId,
                Guid.Empty,
                liveAttrs,
                [],
                liveTools.Zip(liveAttrs, (row, attr) => new ActivityItemAttribution(row.ActivityId, attr)).ToArray(),
                []));
        }

        var feed = new TimelineActivitiesViewModel(new ServiceGateway(() => null, null), projectId, () => Guid.Empty);
        group.SetTimelineActivities(feed);
        if (liveTools.Length > 0)
            feed.ApplyPage(new(projectId, Guid.Empty, liveTools, false, liveTools[^1].Sequence));

        return new ScenarioSetup(group, friends, idleFriend, feed, liveAttrs, liveTools, earliest, latest, seq);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------
    private static Guid DeterministicGuid(int seed)
    {
        Span<byte> bytes = stackalloc byte[16];
        BitConverter.TryWriteBytes(bytes[..4], seed);
        bytes[4] = 0x5C;
        bytes[5] = 0xA1;
        bytes[6] = 0x4E;
        bytes[7] = 0x40;
        bytes[8] = 0x80;
        bytes[15] = 0x01;
        return new Guid(bytes);
    }

    private static int CountTrailingActivityBubbles(ListBox list)
    {
        var count = 0;
        for (var i = list.Items.Count - 1; i >= 0; i--)
        {
            if (list.Items[i] is FriendActivityBubbleViewModel) count++;
            else break;
        }
        return count;
    }

    private static double BottomGap(ScrollViewer viewer) =>
        Math.Max(0, viewer.ScrollableHeight - viewer.VerticalOffset);

    private static (MessageItemViewModel Message, double ViewportY)? FindFirstFullyVisibleMessage(ListBox list, ScrollViewer viewer)
    {
        var panel = Descendants<VirtualizingPanel>(list).FirstOrDefault();
        if (panel is null) return null;
        MessageItemViewModel? best = null;
        var bestY = double.PositiveInfinity;
        foreach (UIElement child in panel.Children)
        {
            if (child is not ListBoxItem { IsLoaded: true, ActualHeight: > 0, DataContext: MessageItemViewModel { MessageId: not null } msg } row)
                continue;
            try
            {
                var top = row.TranslatePoint(default, viewer).Y;
                var bottom = top + row.ActualHeight;
                if (top >= 4 && bottom <= viewer.ViewportHeight - 4 && top < bestY)
                {
                    bestY = top;
                    best = msg;
                }
            }
            catch { }
        }
        return best is not null ? (best, bestY) : null;
    }

    private static int FindMessageIndexById(ListBox list, Guid messageId)
    {
        for (var i = 0; i < list.Items.Count; i++)
            if (list.Items[i] is MessageItemViewModel msg && msg.MessageId == messageId)
                return i;
        return -1;
    }

    private readonly record struct AnchorViewportState(bool Realized, bool VisibleInViewport, double ViewportY, double Height);

    private static AnchorViewportState FindMessageInViewportById(ListBox list, ScrollViewer viewer, Guid messageId)
    {
        var panel = Descendants<VirtualizingPanel>(list).FirstOrDefault();
        if (panel is null) return new(false, false, double.NaN, 0);
        foreach (UIElement child in panel.Children)
        {
            if (child is not ListBoxItem { IsLoaded: true, ActualHeight: > 0, DataContext: MessageItemViewModel msg } row
                || msg.MessageId != messageId)
                continue;
            try
            {
                var top = row.TranslatePoint(default, viewer).Y;
                var height = row.ActualHeight;
                var visible = top + height > 0 && top < viewer.ViewportHeight;
                return new(true, visible, top, height);
            }
            catch
            {
                return new(false, false, double.NaN, 0);
            }
        }
        return new(false, false, double.NaN, 0);
    }

    private static void SignalWheel(UIElement target, bool down)
    {
        target.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, down ? -120 : 120)
        {
            RoutedEvent = UIElement.PreviewMouseWheelEvent
        });
    }

    private static void SignalKey(UIElement target, Key key)
    {
        var source = PresentationSource.FromVisual(target);
        if (source is null) return;
        target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        });
    }

    private static void InvokeButton(Button button)
    {
        var peer = new ButtonAutomationPeer(button);
        if (peer.GetPattern(PatternInterface.Invoke) is IInvokeProvider invoke) invoke.Invoke();
        else button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
    }

    private static Task WaitDistinctFramesAsync(int count)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = 0;
        var last = TimeSpan.MinValue;
        EventHandler? handler = null;
        handler = (_, args) =>
        {
            var rt = (args as RenderingEventArgs)?.RenderingTime ?? TimeSpan.Zero;
            if (rt == last) return;
            last = rt;
            if (++seen >= count)
            {
                CompositionTarget.Rendering -= handler;
                tcs.TrySetResult();
            }
        };
        CompositionTarget.Rendering += handler;
        return tcs.Task;
    }

    private static async Task UntilAsync(Func<bool> condition, int timeoutMs, string description)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException($"Timed out after {timeoutMs}ms waiting for: {description}");
            await Task.Delay(15);
        }
    }

    private static Task FlushAsync(DispatcherObject target, DispatcherPriority priority) =>
        target.Dispatcher.InvokeAsync(() => { }, priority).Task;

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) =>
            Task.FromResult(new SendOutcome(SendState.Received));
    }
}
