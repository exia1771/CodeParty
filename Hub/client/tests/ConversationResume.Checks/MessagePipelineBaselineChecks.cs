using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

internal static class MessagePipelineBaselineChecks
{
    internal sealed record ScenarioOutcome(string Name, bool Passed, string Detail);

    public static async Task<int> RunAsync(bool verifyFixed)
    {
        ScenarioOutcome LogOutcome(ScenarioOutcome o)
        {
            Console.WriteLine($"[{(o.Passed ? "PASS" : "REPRODUCED")}] {o.Name}: {o.Detail}");
            return o;
        }

        var outcomes = new List<ScenarioOutcome>
        {
            LogOutcome(await RunRepro1a_PageBeforeSnapshotAsync()),
            LogOutcome(await RunRepro1b_SnapshotBeforePageReplyDoubleCountAsync()),
            LogOutcome(await RunRepro2a_ReplyBurstCrossPageAsync()),
            LogOutcome(await RunRepro2b_ReplyFailureAndFoldedBurstAsync()),
            LogOutcome(await RunRepro2c_ConcurrentThreadOpenVsFriendReplyAsync()),
            LogOutcome(await RunRepro3_FastpathAndSlowRuntimeAsync()),
            LogOutcome(await RunRepro4_ReconnectGapAndReplyTallyAsync()),
            LogOutcome(await RunRepro5_BranchCursorIsolationAsync()),
            LogOutcome(await RunRepro6_BranchSwitchHeldPageVsLiveFastpathAsync()),
            LogOutcome(await RunRepro7_CrossBranchWatermarkIsolationAsync()),
            LogOutcome(await RunRepro8_PointFailureMidGapRootsAndRepliesAsync()),
            LogOutcome(await RunRepro9_OldHubParallelPoint404AndUiSerializationAsync()),
            LogOutcome(await RunRepro10_ClockSkewOptimisticSendAndMidGapBackfillAsync()),
            LogOutcome(await RunRepro11_ClockAheadHeldGapAndCatchUpOrderingAsync())
        };

        Console.WriteLine();
        Console.WriteLine($"=== MESSAGE PIPELINE {(verifyFixed ? "VERIFY" : "STAGE-0 BASELINE")} SUMMARY ===");
        foreach (var outcome in outcomes)
        {
            Console.WriteLine($"[{(outcome.Passed ? "PASS" : "REPRODUCED")}] {outcome.Name}: {outcome.Detail}");
        }

        var failed = outcomes.Where(o => !o.Passed).ToArray();
        if (verifyFixed && failed.Length > 0)
        {
            throw new InvalidOperationException(
                $"Message pipeline verification failed ({failed.Length}/{outcomes.Count}): " +
                string.Join(" | ", failed.Select(f => $"{f.Name}: {f.Detail}")));
        }

        return 0;
    }

    private static async Task<ScenarioOutcome> RunRepro1a_PageBeforeSnapshotAsync()
    {
        using var fixture = new PipelineFixture(pageSize: 50, unbranched: true);
        fixture.CommitRoot(null, fromFriend: true, "m1");
        fixture.CommitRoot(null, fromFriend: true, "m2");

        var snapGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pageReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.HoldSnapshot = snapGate;
        fixture.OnPageReadCompleted = () => pageReturned.TrySetResult();

        var group = fixture.CreateGroup();
        using var connection = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        var startTask = connection.StartAsync();

        await pageReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var m3 = fixture.CommitRoot(null, fromFriend: true, "m3-between-page-and-snapshot");
        snapGate.SetResult();

        await startTask.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => connection.IsLoaded && fixture.Streams.Starts(fixture.ProjectId) > 0, 5000);
        await Task.Delay(250);

        var shownIds = group.Items.OfType<MessageItemViewModel>().Select(m => m.MessageId).OfType<Guid>().ToHashSet();
        var hasM3 = shownIds.Contains(m3.MessageId);
        var streamAfter = fixture.Streams.LastRequestedAfter(fixture.ProjectId);
        var detail = $"shown={shownIds.Count}/3 has_m3={hasM3} stream_after={streamAfter} last_event_seq={connection.LastEventSeq}";
        return new ScenarioOutcome("Repro1a_PageBeforeSnapshot", hasM3 && shownIds.Count == 3, detail);
    }

    private static async Task<ScenarioOutcome> RunRepro1b_SnapshotBeforePageReplyDoubleCountAsync()
    {
        using var fixture = new PipelineFixture(pageSize: 50);
        var root = fixture.CommitRoot(fixture.B1, fromFriend: true, "root");

        var pageGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.HoldPage = pageGate;

        var group = fixture.CreateGroup();
        using var connection = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, status => { if (status is not null) fixture.LastStatus = status.Message; });
        var startTask = connection.StartAsync();

        await WaitUntilAsync(() => fixture.SnapshotReads >= 1 && fixture.PageReads >= 1, 5000);
        _ = fixture.CommitReply(fixture.B1, root.MessageId, fromFriend: true, "r1-between-snapshot-and-page");
        pageGate.SetResult();

        await startTask.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => connection.IsLoaded && connection.LastEventSeq >= 2, 5000);
        await Task.Delay(250);

        var rootVm = group.Items.OfType<MessageItemViewModel>().SingleOrDefault(m => m.MessageId == root.MessageId);
        var detail = $"root_found={rootVm is not null} root_reply_count={rootVm?.ReplyCount} (expected=1) new_reply_count={rootVm?.NewReplyCount}";
        return new ScenarioOutcome("Repro1b_SnapshotBeforePageReplyCount", rootVm is { ReplyCount: 1, NewReplyCount: 0 }, detail);
    }

    private static async Task<ScenarioOutcome> RunRepro2a_ReplyBurstCrossPageAsync()
    {
        using var fixture = new PipelineFixture(pageSize: 3);
        var root = fixture.CommitRoot(fixture.B1, fromFriend: true, "root");
        var expectedIds = new List<Guid>();
        for (var i = 1; i <= 3; i++)
            expectedIds.Add(fixture.CommitReply(fixture.B1, root.MessageId, fromFriend: true, $"r{i}").MessageId);

        var group = fixture.CreateGroup();
        using var connection = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        await connection.StartAsync();

        var rootVm = group.Items.OfType<MessageItemViewModel>().Single(m => m.MessageId == root.MessageId);
        await group.ThreadOpener!(rootVm);
        var thread = rootVm.InlineThread!;

        for (var i = 4; i <= 8; i++)
            expectedIds.Add(fixture.CommitReply(fixture.B1, root.MessageId, fromFriend: true, $"r{i}").MessageId);

        await WaitUntilAsync(() => connection.LastEventSeq >= fixture.LatestEventSeq, 5000);
        await Task.Delay(350);

        var shown = thread.Replies.OfType<MessageItemViewModel>().Select(m => m.MessageId).OfType<Guid>().ToList();
        var missing = expectedIds.Except(shown).Count();
        var unique = shown.Distinct().Count();
        var inOrder = shown.SequenceEqual(expectedIds);
        var detail = $"shown={shown.Count}/8 unique={unique} missing={missing} in_order={inOrder} root_reply_count={rootVm.ReplyCount}";
        return new ScenarioOutcome("Repro2a_ReplyBurstCrossPage", missing == 0 && shown.Count == 8 && unique == 8 && inOrder && rootVm.ReplyCount == 8, detail);
    }

    private static async Task<ScenarioOutcome> RunRepro2b_ReplyFailureAndFoldedBurstAsync()
    {
        using var fixture = new PipelineFixture(pageSize: 3);
        var root = fixture.CommitRoot(fixture.B1, fromFriend: true, "root");
        var expected = new List<Guid>();
        for (var i = 1; i <= 2; i++)
            expected.Add(fixture.CommitReply(fixture.B1, root.MessageId, fromFriend: true, $"r{i}").MessageId);

        var group = fixture.CreateGroup();
        using var connection = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        await connection.StartAsync();

        var rootVm = group.Items.OfType<MessageItemViewModel>().Single(m => m.MessageId == root.MessageId);
        await group.ThreadOpener!(rootVm);
        var thread = rootVm.InlineThread!;

        // Part 1: transient failure on thread refresh followed by recovery.
        fixture.FailNextThreadPage = true;
        var r3 = fixture.CommitReply(fixture.B1, root.MessageId, fromFriend: true, "r3-fail-once");
        expected.Add(r3.MessageId);
        await WaitUntilAsync(() => thread.Error is not null, 5000);
        await connection.ResyncAsync();
        await WaitUntilAsync(() => thread.IsShown(r3.MessageId) && thread.Error is null, 5000);

        // Part 2: folded thread receives > 1 page burst, then unfolds.
        rootVm.IsThreadFolded = true;
        for (var i = 4; i <= 8; i++)
            expected.Add(fixture.CommitReply(fixture.B1, root.MessageId, fromFriend: true, $"r{i}-folded").MessageId);
        await WaitUntilAsync(() => connection.LastEventSeq >= fixture.LatestEventSeq, 5000);
        await Task.Delay(250);
        var foldedCountOk = rootVm.ReplyCount == 8;

        group.ToggleThreadCommand.Execute(rootVm);
        await WaitUntilAsync(() => !rootVm.IsThreadFolded && !thread.IsLoading, 5000);
        await Task.Delay(250);

        var shown = thread.Replies.OfType<MessageItemViewModel>().Select(m => m.MessageId).OfType<Guid>().ToList();
        var missing = expected.Except(shown).Count();
        var inOrder = shown.SequenceEqual(expected);
        var detail = $"folded_tally_ok={foldedCountOk}({rootVm.ReplyCount}) shown={shown.Count}/8 missing={missing} in_order={inOrder}";
        return new ScenarioOutcome("Repro2b_ReplyFailureAndFoldedBurst", foldedCountOk && missing == 0 && shown.Count == 8 && inOrder, detail);
    }

    private static async Task<ScenarioOutcome> RunRepro2c_ConcurrentThreadOpenVsFriendReplyAsync()
    {
        using var fixture = new PipelineFixture(pageSize: 50);
        var root = fixture.CommitRoot(fixture.B1, fromFriend: true, "root");
        var r1 = fixture.CommitReply(fixture.B1, root.MessageId, fromFriend: true, "r1");
        var r2 = fixture.CommitReply(fixture.B1, root.MessageId, fromFriend: true, "r2");

        var group = fixture.CreateGroup();
        using var connection = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        await connection.StartAsync();

        var rootVm = group.Items.OfType<MessageItemViewModel>().Single(m => m.MessageId == root.MessageId);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.HoldNextThreadPage = gate;

        var openTask = group.ThreadOpener!(rootVm);
        await WaitUntilAsync(() => fixture.BlockedThreadReads >= 1, 5000);
        var thread = rootVm.InlineThread!;
        var r3 = fixture.CommitReply(fixture.B1, root.MessageId, fromFriend: true, "r3-during-open");
        await WaitUntilAsync(() => connection.LastEventSeq >= fixture.LatestEventSeq, 5000);

        gate.SetResult();
        await openTask;
        await WaitUntilAsync(() => thread.IsShown(r3.MessageId), 5000);
        await Task.Delay(150);

        // Now verify ThreadViewModel.Reset behavior when a concurrent friend reply and an earlier local pending
        // reply already entered Replies between beforeRead and Reset completion (which happens under fastpath).
        var beforeReset = thread.Replies.OfType<MessageItemViewModel>().Select(m => m.MessageId).OfType<Guid>().ToHashSet();
        var stalePageItems = thread.Replies.OfType<MessageItemViewModel>().ToList();
        var earlyLocal = new MessageItemViewModel(null, "local-earlier", r1.CreatedAt.AddMilliseconds(500), SendState.Pending)
        {
            MessageId = null
        };
        var concurrentFriendId = Guid.NewGuid();
        var concurrentFriend = new MessageItemViewModel(group.Members.Single(), "r4-concurrent-friend", r2.CreatedAt.AddSeconds(5), SendState.Received)
        {
            MessageId = concurrentFriendId
        };
        thread.Append(earlyLocal);
        thread.Append(concurrentFriend);
        thread.Reset(new HistoryEdgeViewModel(() => Task.CompletedTask) { HasMore = false }, stalePageItems, beforeReset);

        var shown = thread.Replies.OfType<MessageItemViewModel>().Select(m => m.MessageId).OfType<Guid>().ToList();
        var orderedAfterReset = thread.Replies.OfType<MessageItemViewModel>().ToList();
        var localIndex = orderedAfterReset.IndexOf(earlyLocal);
        var r2Index = orderedAfterReset.FindIndex(m => m.MessageId == r2.MessageId);
        var resetKeptFriend = thread.IsShown(concurrentFriendId);
        var resetChronological = localIndex >= 0 && r2Index > localIndex;
        var hasR3 = thread.IsShown(r3.MessageId);
        var detail = $"open_has_r3={hasR3} reset_kept_concurrent_friend={resetKeptFriend} chronological_local={resetChronological} count={orderedAfterReset.Count}";
        return new ScenarioOutcome("Repro2c_ConcurrentOpenVsFriendReply",
            hasR3 && shown.Contains(r1.MessageId) && shown.Contains(r2.MessageId) && resetKeptFriend && resetChronological && rootVm.ReplyCount == 3, detail);
    }

    private static async Task<ScenarioOutcome> RunRepro3_FastpathAndSlowRuntimeAsync()
    {
        using var fixture = new PipelineFixture(pageSize: 50);
        for (var i = 0; i < 10; i++) fixture.CommitRoot(fixture.B1, fromFriend: i % 2 == 1, $"seed-{i}");

        var group = fixture.CreateGroup();
        using var connection = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        await connection.StartAsync();

        var host = new SingleChatHost(group);
        var view = new ChatView { DataContext = host };
        var window = new Window
        {
            Content = view, Width = 960, Height = 700, ShowActivated = false, ShowInTaskbar = false,
            Title = "Stage0 Fastpath Latency"
        };
        window.Show();
        try
        {
            var history = (ChatHistoryHost)view.FindName("MessageHistory")!;
            await WaitUntilAsync(() => !history.IsPreparing && history.ActiveList is { IsLoaded: true }, 10000);

            // Scroll to the bottom before testing live arrival so real ListBoxItem containers are in view.
            if (history.ActiveList!.Items.Count > 0)
                history.ActiveList.ScrollIntoView(history.ActiveList.Items[^1]);
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);

            // 1. Local click -> local bubble visible (10 trials).
            var localTotals = new List<double>();
            for (var i = 0; i < 10; i++)
            {
                var sw = Stopwatch.StartNew();
                group.Draft = $"local-send-{i}";
                group.SendCommand.Execute(null);
                await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
                localTotals.Add(sw.Elapsed.TotalMilliseconds);
            }

            // 2. Friend commit -> SSE recv -> query -> VM apply -> Render proxy / real ListBoxItem container visible (20 trials).
            var sseDelays = new List<double>();
            var dispatchDelays = new List<double>();
            var vmTotals = new List<double>();
            var renderProxyTotals = new List<double>();
            var containerVisibleTotals = new List<double>();
            var realizedContainers = 0;
            var pageCallsBefore = fixture.PageReads;
            var pointCallsBefore = fixture.PointReads;
            var batchCallsBefore = fixture.BatchReads;
            var rowsBefore = fixture.RowsReturned;

            for (var i = 0; i < 20; i++)
            {
                long commitTicks = 0;
                long vmTicks = 0;
                MessageItemViewModel? appliedVm = null;
                var vmApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Guid targetId = Guid.Empty;
                NotifyCollectionChangedEventHandler onItems = (_, args) =>
                {
                    if (args.Action == NotifyCollectionChangedAction.Add && args.NewItems is not null)
                    {
                        foreach (var item in args.NewItems.OfType<MessageItemViewModel>())
                        {
                            if (item.MessageId == targetId)
                            {
                                vmTicks = Stopwatch.GetTimestamp();
                                appliedVm = item;
                                vmApplied.TrySetResult();
                            }
                        }
                    }
                };
                group.Items.CollectionChanged += onItems;
                try
                {
                    var committed = fixture.CommitRoot(fixture.B1, fromFriend: true, $"fastpath-{i}");
                    targetId = committed.MessageId;
                    commitTicks = committed.CommittedAtTicks;
                    await vmApplied.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
                    var frameTicks = Stopwatch.GetTimestamp();

                    var list = history.ActiveList!;
                    if (appliedVm is not null)
                    {
                        list.ScrollIntoView(appliedVm);
                        await WaitUntilAsync(() =>
                            list.ItemContainerGenerator.ContainerFromItem(appliedVm) is FrameworkElement fe
                            && fe.IsVisible && fe.ActualHeight > 0, 2000);
                        realizedContainers++;
                    }
                    var containerTicks = Stopwatch.GetTimestamp();

                    var sseTicks = fixture.Streams.GetYieldTicks(targetId);
                    var queryTicks = fixture.GetFirstQueryTicksSince(commitTicks);
                    if (sseTicks > 0) sseDelays.Add(ElapsedMs(commitTicks, sseTicks));
                    if (sseTicks > 0 && queryTicks > 0) dispatchDelays.Add(ElapsedMs(sseTicks, queryTicks));
                    vmTotals.Add(ElapsedMs(commitTicks, vmTicks));
                    renderProxyTotals.Add(ElapsedMs(commitTicks, frameTicks));
                    containerVisibleTotals.Add(ElapsedMs(commitTicks, containerTicks));
                }
                finally
                {
                    group.Items.CollectionChanged -= onItems;
                }
            }

            var pageCalls = fixture.PageReads - pageCallsBefore;
            var pointCalls = fixture.PointReads - pointCallsBefore;
            var batchCalls = fixture.BatchReads - batchCallsBefore;
            var rowsRead = fixture.RowsReturned - rowsBefore;

            // 3. Message arrival while GetSnapshotAsync (runtime) is blocked for 500ms.
            var slowSnap = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.HoldSnapshot = slowSnap;
            var snapReadsBefore = fixture.SnapshotReads;
            fixture.EmitNonMessageEvent(fixture.B1, "receiver.reported", fixture.Member.AgentId);
            await WaitUntilAsync(() => fixture.SnapshotReads > snapReadsBefore, 5000);

            var msgBehindSnap = fixture.CommitRoot(fixture.B1, fromFriend: true, "msg-during-slow-runtime");
            var appearedWhileBlocked = false;
            var blockedDeadline = Stopwatch.GetTimestamp() + (long)(0.35 * Stopwatch.Frequency);
            while (Stopwatch.GetTimestamp() < blockedDeadline)
            {
                if (group.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == msgBehindSnap.MessageId))
                {
                    appearedWhileBlocked = true;
                    break;
                }
                await Task.Delay(10);
            }
            var behindSnapMs = ElapsedMs(msgBehindSnap.CommittedAtTicks, Stopwatch.GetTimestamp());
            if (!appearedWhileBlocked)
            {
                await Task.Delay(180);
                slowSnap.SetResult();
                await WaitUntilAsync(() => group.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == msgBehindSnap.MessageId), 5000);
                behindSnapMs = ElapsedMs(msgBehindSnap.CommittedAtTicks, Stopwatch.GetTimestamp());
            }
            else
            {
                slowSnap.TrySetResult();
            }

            var detail =
                $"local_p50={Pct(localTotals, 0.5):F1}ms/p95={Pct(localTotals, 0.95):F1}ms | " +
                $"friend_vm_p50={Pct(vmTotals, 0.5):F1}ms/p95={Pct(vmTotals, 0.95):F1}/p99={Pct(vmTotals, 0.99):F1}ms | " +
                $"friend_render_proxy_p50={Pct(renderProxyTotals, 0.5):F1}ms/p95={Pct(renderProxyTotals, 0.95):F1}ms | " +
                $"friend_container_visible={realizedContainers}/20(p50={Pct(containerVisibleTotals, 0.5):F1}ms/p95={Pct(containerVisibleTotals, 0.95):F1}ms) | " +
                $"sse_p50={Pct(sseDelays, 0.5):F1}ms dispatch_p50={Pct(dispatchDelays, 0.5):F1}ms | " +
                $"queries(page={pageCalls},point={pointCalls},batch={batchCalls},rows={rowsRead}) | " +
                $"during_500ms_runtime(independent={appearedWhileBlocked},ms={behindSnapMs:F1})";

            var passed = appearedWhileBlocked && realizedContainers == 20 && Pct(vmTotals, 0.95) < 100 && pageCalls == 0 && (pointCalls + batchCalls) >= 20;
            return new ScenarioOutcome("Repro3_SlowRuntimeAndFastpath", passed, detail);
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task<ScenarioOutcome> RunRepro4_ReconnectGapAndReplyTallyAsync()
    {
        using var fixture = new PipelineFixture(pageSize: 3);
        var root = fixture.CommitRoot(fixture.B1, fromFriend: true, "root");
        _ = fixture.CommitReply(fixture.B1, root.MessageId, fromFriend: true, "r1");

        var group = fixture.CreateGroup();
        using var connection = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        await connection.StartAsync();
        await WaitUntilAsync(() => connection.IsLoaded && fixture.Streams.Starts(fixture.ProjectId) == 1, 5000);

        var rootVm = group.Items.OfType<MessageItemViewModel>().Single(m => m.MessageId == root.MessageId);
        var initialReplyCount = rootVm.ReplyCount;

        // Disconnect stream and hold reconnect briefly while commits accumulate (> MaxGapPages * 3 = 12).
        var reconnectGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.HoldNextStreamStart = reconnectGate;
        fixture.FailNextEventRead = true;
        await WaitUntilAsync(() => fixture.Streams.Active(fixture.ProjectId) == 0, 5000);

        var addedRoots = new List<Guid>();
        for (var i = 1; i <= 13; i++)
            addedRoots.Add(fixture.CommitRoot(fixture.B1, fromFriend: true, $"gap-root-{i}").MessageId);
        var recentRoot = fixture.CommitRoot(fixture.B1, fromFriend: true, "recent-root-on-latest");
        addedRoots.Add(recentRoot.MessageId);
        _ = fixture.CommitReply(fixture.B1, recentRoot.MessageId, fromFriend: true, "recent-r1");
        _ = fixture.CommitReply(fixture.B1, recentRoot.MessageId, fromFriend: true, "recent-r2");
        for (var r = 2; r <= 4; r++)
            _ = fixture.CommitReply(fixture.B1, root.MessageId, fromFriend: true, $"r{r}-during-disconnect");

        // Resync while stream is still disconnected (hits gap fallback before SSE replays the gap events),
        // then let SSE reconnect and replay from the pre-disconnect cursor.
        await connection.ResyncAsync();
        reconnectGate.SetResult();
        await WaitUntilAsync(() => connection.LastEventSeq >= fixture.LatestEventSeq, 8000);
        await Task.Delay(350);

        // Page back through older history until the original root re-enters the timeline.
        for (var p = 0; p < 8 && !group.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == root.MessageId); p++)
        {
            var edge = group.Items.OfType<HistoryEdgeViewModel>().SingleOrDefault();
            if (edge is null || !edge.HasMore) break;
            edge.LoadCommand.Execute(null);
            await WaitUntilAsync(() => !edge.IsLoading, 5000);
        }

        var shownRoots = group.Items.OfType<MessageItemViewModel>().Where(m => m.MessageId is not null).Select(m => m.MessageId!.Value).ToList();
        var missingRoots = addedRoots.Except(shownRoots).Count();
        var uniqueCount = shownRoots.Distinct().Count();
        var latestRoot = group.Items.OfType<MessageItemViewModel>().SingleOrDefault(m => m.MessageId == root.MessageId);
        var latestRecent = group.Items.OfType<MessageItemViewModel>().SingleOrDefault(m => m.MessageId == recentRoot.MessageId);
        var finalReplyCount = latestRoot?.ReplyCount;
        var recentReplyCount = latestRecent?.ReplyCount;
        var detail = $"initial_reply_count={initialReplyCount} root_reply_count={finalReplyCount} (expected=4) " +
                     $"recent_reply_count={recentReplyCount} (expected=2) shown_roots={shownRoots.Count} unique={uniqueCount} missing={missingRoots}";
        return new ScenarioOutcome("Repro4_ReconnectGapAndReplyTally",
            missingRoots == 0 && shownRoots.Count == uniqueCount && finalReplyCount == 4 && recentReplyCount == 2, detail);
    }

    private static async Task<ScenarioOutcome> RunRepro5_BranchCursorIsolationAsync()
    {
        using var fixture = new PipelineFixture(pageSize: 50);
        var b1Ids = new List<Guid>();
        for (var i = 1; i <= 10; i++) b1Ids.Add(fixture.CommitRoot(fixture.B1, fromFriend: true, $"b1-{i}").MessageId);
        var b2Ids = new List<Guid>();
        for (var i = 1; i <= 5; i++) b2Ids.Add(fixture.CommitRoot(fixture.B2, fromFriend: true, $"b2-{i}").MessageId);

        var group = fixture.CreateGroup();
        using var connection = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        await connection.StartAsync();
        await WaitUntilAsync(() => connection.IsLoaded && connection.ShownBranch == fixture.B1, 5000);

        var b1ReadsBefore = fixture.BranchPageReads(fixture.B1);
        var queriesBeforeB2 = fixture.PageReads + fixture.PointReads + fixture.BatchReads;
        var b2New = fixture.CommitRoot(fixture.B2, fromFriend: true, "b2-background-msg");
        b2Ids.Add(b2New.MessageId);
        var b2Reply = fixture.CommitReply(fixture.B2, b2Ids[0], fromFriend: true, "b2-background-reply");
        await WaitUntilAsync(() => connection.LastEventSeq >= b2Reply.Seq, 5000);
        await Task.Delay(250);
        var b1ReadsAfterB2 = fixture.BranchPageReads(fixture.B1) - b1ReadsBefore;
        var totalQueriesOnB2 = (fixture.PageReads + fixture.PointReads + fixture.BatchReads) - queriesBeforeB2;

        var b1Seqs = new List<long>();
        for (var i = 11; i <= 13; i++)
        {
            var m = fixture.CommitRoot(fixture.B1, fromFriend: true, $"b1-{i}");
            b1Ids.Add(m.MessageId);
            b1Seqs.Add(m.Seq);
        }
        await WaitUntilAsync(() => group.Items.OfType<MessageItemViewModel>().Count() == 13, 5000);
        await Task.Delay(200);

        var seenAfterB1 = connection.SeenCursor;
        var b2Unread = group.Branches?.Branches.FirstOrDefault(b => b.BranchId == fixture.B2)?.UnreadCount ?? -1;

        // Switch to B2 and verify B2 displays b2New and its updated reply count, clearing B2 unread.
        var b2Row = group.Branches!.Branches.Single(b => b.BranchId == fixture.B2);
        group.Branches.RequestSwitchCommand.Execute(b2Row);
        await WaitUntilAsync(() => connection.ShownBranch == fixture.B2 && !group.IsHistoryLoading
            && group.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == b2New.MessageId), 5000);
        var b2Count = group.Items.OfType<MessageItemViewModel>().Count();
        var b2FirstRoot = group.Items.OfType<MessageItemViewModel>().Single(m => m.MessageId == b2Ids[0]);

        // Switch back to B1 and verify all 13 B1 messages are present.
        var b1Row = group.Branches.Branches.Single(b => b.BranchId == fixture.B1);
        group.Branches.RequestSwitchCommand.Execute(b1Row);
        await WaitUntilAsync(() => connection.ShownBranch == fixture.B1 && !group.IsHistoryLoading
            && group.Items.OfType<MessageItemViewModel>().Count() == 13, 5000);

        var detail = $"b1_page_reads_on_b2={b1ReadsAfterB2} total_queries_on_b2={totalQueriesOnB2} seen_cursor={seenAfterB1} (expected>={b1Seqs[^1]}) b2_unread={b2Unread} b2_count={b2Count}/6 b2_r0_replies={b2FirstRoot.ReplyCount}";
        var passed = b1ReadsAfterB2 == 0 && totalQueriesOnB2 == 0 && seenAfterB1 >= b1Seqs[^1] && b2Count == 6 && b2FirstRoot.ReplyCount == 1;
        return new ScenarioOutcome("Repro5_BranchCursorIsolation", passed, detail);
    }

    private static async Task<ScenarioOutcome> RunRepro6_BranchSwitchHeldPageVsLiveFastpathAsync()
    {
        using var fixture = new PipelineFixture(pageSize: 3) { IncludePageEventCursor = true };
        var b1Init = fixture.CommitRoot(fixture.B1, fromFriend: true, "b1-init");
        var b2Init = fixture.CommitRoot(fixture.B2, fromFriend: true, "b2-init");

        var group = fixture.CreateGroup();
        using var connection = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        await connection.StartAsync();
        await WaitUntilAsync(() => connection.IsLoaded && connection.ShownBranch == fixture.B1
            && group.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == b1Init.MessageId)
            && fixture.Streams.Starts(fixture.ProjectId) == 1, 5000);

        var pageStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdPage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdSnap = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.OnPageReadStarted = () => pageStarted.TrySetResult();
        fixture.HoldPage = holdPage;
        fixture.HoldSnapshot = holdSnap;

        var switchTask = group.Branches!.RequestSwitchToAsync(fixture.B2);
        await pageStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.OnPageReadStarted = null;

        var b2Live = fixture.CommitRoot(fixture.B2, fromFriend: true, "b2-live-during-switch");
        await WaitUntilAsync(() => fixture.Streams.GetYieldTicks(b2Live.MessageId) > 0, 5000);
        await Task.Delay(80);

        // Release the stale B2 switch page while slow runtime snapshot is still held.
        holdPage.SetResult();
        var shownWhileSnapHeld = false;
        var deadline = Stopwatch.GetTimestamp() + (long)(1.5 * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < deadline)
        {
            var ids = group.Items.OfType<MessageItemViewModel>().Select(m => m.MessageId).ToList();
            if (ids.Contains(b2Init.MessageId) && ids.Contains(b2Live.MessageId))
            {
                shownWhileSnapHeld = true;
                break;
            }
            await Task.Delay(10);
        }

        holdSnap.SetResult();
        await switchTask;
        await Task.Delay(80);

        var postSwitchIds = group.Items.OfType<MessageItemViewModel>().Select(m => m.MessageId).OfType<Guid>().ToList();
        var shownAfterRelease = postSwitchIds.SequenceEqual([b2Init.MessageId, b2Live.MessageId]);

        // Part 2: gap-fallback rebuild holds a page while an even newer SSE message arrives in flight.
        var reconnectGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.HoldNextStreamStart = reconnectGate;
        fixture.FailNextEventRead = true;
        await WaitUntilAsync(() => fixture.Streams.Active(fixture.ProjectId) == 0, 5000);

        var gapRoots = new List<Guid>(14);
        for (var i = 1; i <= 14; i++)
            gapRoots.Add(fixture.CommitRoot(fixture.B2, fromFriend: true, $"b2-gap-{i}").MessageId);

        var gapPageStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdGapPage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.OnPageReadStarted = () => gapPageStarted.TrySetResult();
        fixture.HoldPage = holdGapPage;

        var resyncTask = connection.ResyncAsync();
        await gapPageStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.OnPageReadStarted = null;

        var b2GapLive = fixture.CommitRoot(fixture.B2, fromFriend: true, "b2-live-during-gap-rebuild");
        reconnectGate.SetResult();
        await WaitUntilAsync(() => fixture.Streams.GetYieldTicks(b2GapLive.MessageId) > 0, 5000);
        await Task.Delay(80);

        holdGapPage.SetResult();
        await resyncTask;
        await WaitUntilAsync(() => group.Items.OfType<MessageItemViewModel>().Count() == 17, 5000);

        var finalIds = group.Items.OfType<MessageItemViewModel>().Select(m => m.MessageId).OfType<Guid>().ToList();
        var expectedFinalIds = new List<Guid> { b2Init.MessageId, b2Live.MessageId };
        expectedFinalIds.AddRange(gapRoots);
        expectedFinalIds.Add(b2GapLive.MessageId);
        var gapRebuildOk = finalIds.SequenceEqual(expectedFinalIds) && connection.ShownBranch == fixture.B2;

        // Part 3 (legacy Hub without EventCursor): switch B2 -> B1 while page is held without event cursor, live B1 event survives reset.
        fixture.IncludePageEventCursor = false;
        var legacyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdLegacyPage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.OnPageReadStarted = () => legacyStarted.TrySetResult();
        fixture.HoldPage = holdLegacyPage;

        var legacySwitchTask = group.Branches.RequestSwitchToAsync(fixture.B1);
        await legacyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.OnPageReadStarted = null;

        var b1LegacyLive = fixture.CommitRoot(fixture.B1, fromFriend: true, "b1-legacy-held-live");
        await WaitUntilAsync(() => fixture.Streams.GetYieldTicks(b1LegacyLive.MessageId) > 0, 5000);
        await Task.Delay(80);
        holdLegacyPage.SetResult();
        await legacySwitchTask;
        await WaitUntilAsync(() => group.Items.OfType<MessageItemViewModel>().Select(m => m.MessageId).OfType<Guid>()
            .SequenceEqual([b1Init.MessageId, b1LegacyLive.MessageId]), 5000);
        var legacyCursorOk = connection.SeenCursor >= b1LegacyLive.Seq;

        var passed = shownWhileSnapHeld && shownAfterRelease && gapRebuildOk && legacyCursorOk;
        var detail = $"shown_while_snap_held={shownWhileSnapHeld} shown_after_release={shownAfterRelease} switch_count={postSwitchIds.Count}/2 gap_rebuild_ok={gapRebuildOk} final_count={finalIds.Count}/17 legacy_held_ok={legacyCursorOk}(seen={connection.SeenCursor}/seq={b1LegacyLive.Seq})";
        return new ScenarioOutcome("Repro6_BranchSwitchHeldPageVsLiveFastpath", passed, detail);
    }

    private static async Task<ScenarioOutcome> RunRepro7_CrossBranchWatermarkIsolationAsync()
    {
        using var fixture = new PipelineFixture(pageSize: 3) { IncludePageEventCursor = true };
        var b1Seed = fixture.CommitRoot(fixture.B1, fromFriend: true, "b1-seed");
        var b2Seed = fixture.CommitRoot(fixture.B2, fromFriend: true, "b2-seed");

        var group = fixture.CreateGroup();
        group.PreferredBranchId = fixture.B2;
        using var connection = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        await connection.StartAsync();
        await WaitUntilAsync(() => connection.IsLoaded && connection.ShownBranch == fixture.B2
            && group.Branches is { Branches.Count: 2 }
            && group.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == b2Seed.MessageId)
            && fixture.Streams.Starts(fixture.ProjectId) == 1
            && connection.LastEventSeq >= b2Seed.Seq, 5000);

        var b2Branch = group.Branches!.Branches.Single(b => b.BranchId == fixture.B2);

        // Phase 1: SSE paused; background B2 receives unseen message seq 3 while switching to B1 gets page cursor 4.
        var reconnectGate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.HoldNextStreamStart = reconnectGate1;
        fixture.FailNextEventRead = true;
        await WaitUntilAsync(() => fixture.Streams.Active(fixture.ProjectId) == 0, 5000);

        var b2Unseen1 = fixture.CommitRoot(fixture.B2, fromFriend: true, "b2-bg-unseen-1");
        var b1SwitchRoot = fixture.CommitRoot(fixture.B1, fromFriend: true, "b1-switch-root");

        await group.Branches.RequestSwitchToAsync(fixture.B1);
        await WaitUntilAsync(() => connection.ShownBranch == fixture.B1 && !group.IsHistoryLoading
            && group.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == b1SwitchRoot.MessageId), 5000);

        var seenBeforeReplay1 = connection.SeenCursor;
        var lookupsBeforeReplay = fixture.PointReads + fixture.BatchReads;
        reconnectGate1.SetResult();
        await WaitUntilAsync(() => connection.LastEventSeq >= b1SwitchRoot.Seq && b2Branch.UnreadCount == 1, 5000);
        var lookupsAfterSwitchReplay = fixture.PointReads + fixture.BatchReads - lookupsBeforeReplay;
        var unreadAfterSwitch = b2Branch.UnreadCount;

        // Phase 2: SSE paused again; background B2 receives seq 5 before 14 B1 roots push gap-fallback page cursor to 19.
        var reconnectGate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.HoldNextStreamStart = reconnectGate2;
        fixture.FailNextEventRead = true;
        await WaitUntilAsync(() => fixture.Streams.Active(fixture.ProjectId) == 0, 5000);

        var b2Unseen2 = fixture.CommitRoot(fixture.B2, fromFriend: true, "b2-bg-unseen-2");
        for (var i = 1; i <= 14; i++)
            _ = fixture.CommitRoot(fixture.B1, fromFriend: true, $"b1-gap-{i}");

        await connection.ResyncAsync();
        await WaitUntilAsync(() => group.Items.OfType<MessageItemViewModel>().Count() == 16, 5000);
        var lookupsBeforeGapReplay = fixture.PointReads + fixture.BatchReads;

        var b2ReadsBefore = fixture.BranchPageReads(fixture.B2);
        reconnectGate2.SetResult();
        await WaitUntilAsync(() => connection.LastEventSeq >= fixture.LatestEventSeq && b2Branch.UnreadCount == 2, 5000);
        var lookupsAfterGapReplay = fixture.PointReads + fixture.BatchReads - lookupsBeforeGapReplay;
        var unreadAfterGap = b2Branch.UnreadCount;
        var b2ReadsDuringB1 = fixture.BranchPageReads(fixture.B2) - b2ReadsBefore;

        await group.Branches.RequestSwitchToAsync(fixture.B2);
        await WaitUntilAsync(() => connection.ShownBranch == fixture.B2 && !group.IsHistoryLoading
            && group.Items.OfType<MessageItemViewModel>().Select(m => m.MessageId).OfType<Guid>().SequenceEqual(
                [b2Seed.MessageId, b2Unseen1.MessageId, b2Unseen2.MessageId]), 5000);

        // Phase 3 (ProbeBranchUnread variant): hold live SSE yield on B1 while connected (EventCursor=null),
        // switch to B2 so snapshot includes that seq, then release SSE yield and assert B1 unread rises to 1.
        await group.Branches.RequestSwitchToAsync(fixture.B1);
        await WaitUntilAsync(() => connection.ShownBranch == fixture.B1 && !group.IsHistoryLoading, 5000);
        fixture.IncludePageEventCursor = false;
        var b1Branch = group.Branches.Branches.Single(b => b.BranchId == fixture.B1);
        var yieldHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseYield = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.HoldNextYield = releaseYield;
        fixture.OnYieldHeld = () => yieldHeld.TrySetResult();

        var b1LateSse = fixture.CommitRoot(fixture.B1, fromFriend: true, "b1-late-sse-held");
        await yieldHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await group.Branches.RequestSwitchToAsync(fixture.B2);
        await WaitUntilAsync(() => connection.ShownBranch == fixture.B2 && !group.IsHistoryLoading, 5000);
        var b1UnreadBeforeYield = b1Branch.UnreadCount;
        releaseYield.SetResult();
        await WaitUntilAsync(() => connection.LastEventSeq >= b1LateSse.Seq && b1Branch.UnreadCount == 1, 5000);
        var b1UnreadAfterYield = b1Branch.UnreadCount;

        var b1HasExpectedSeed = b1Seed.MessageId != Guid.Empty && lookupsAfterSwitchReplay == 0 && lookupsAfterGapReplay == 0;
        var passed = unreadAfterSwitch == 1 && unreadAfterGap == 2 && b2ReadsDuringB1 == 0
            && b1HasExpectedSeed && seenBeforeReplay1 <= b2Seed.Seq
            && b1UnreadBeforeYield == 0 && b1UnreadAfterYield == 1;
        var detail = $"seen_before_switch_replay={seenBeforeReplay1} (b2Seed={b2Seed.Seq}) unread_switch={unreadAfterSwitch}/1 unread_gap={unreadAfterGap}/2 extra_lookups=({lookupsAfterSwitchReplay},{lookupsAfterGapReplay}) b2_reads_on_b1={b2ReadsDuringB1} held_yield_b1_unread={b1UnreadBeforeYield}->{b1UnreadAfterYield}";
        return new ScenarioOutcome("Repro7_CrossBranchWatermarkIsolation", passed, detail);
    }

    private static async Task<ScenarioOutcome> RunRepro8_PointFailureMidGapRootsAndRepliesAsync()
    {
        using var fixture = new PipelineFixture(pageSize: 2) { IncludePageEventCursor = true };
        var seed1 = fixture.CommitRoot(fixture.B1, fromFriend: true, "seed-1");
        var seed2 = fixture.CommitRoot(fixture.B1, fromFriend: true, "seed-2");
        var rSeed1 = fixture.CommitReply(fixture.B1, seed2.MessageId, fromFriend: true, "r-seed-1");
        var rSeed2 = fixture.CommitReply(fixture.B1, seed2.MessageId, fromFriend: true, "r-seed-2");

        var group = fixture.CreateGroup();
        using var connection = new ProjectConnection(fixture.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        await connection.StartAsync();
        await WaitUntilAsync(() => connection.IsLoaded && connection.ShownBranch == fixture.B1
            && group.Items.OfType<MessageItemViewModel>().Select(m => m.MessageId).OfType<Guid>().SequenceEqual([seed1.MessageId, seed2.MessageId])
            && fixture.Streams.Starts(fixture.ProjectId) == 1, 5000);

        // Part A: root point lookup failure for m1, followed by newer m2/m3 succeeding before Resync catch-up.
        fixture.FailNextCommitLookup = true;
        var m1 = fixture.CommitRoot(fixture.B1, fromFriend: true, "m1-dropped");
        await WaitUntilAsync(() => fixture.FailedLookups >= 1, 5000);
        await Task.Delay(50);
        var m1MissingInitially = !group.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == m1.MessageId);

        var m2 = fixture.CommitRoot(fixture.B1, fromFriend: true, "m2-after-gap");
        var m3 = fixture.CommitRoot(fixture.B1, fromFriend: true, "m3-newest");
        await WaitUntilAsync(() =>
        {
            var ids = group.Items.OfType<MessageItemViewModel>().Select(m => m.MessageId).ToList();
            return ids.Contains(m2.MessageId) && ids.Contains(m3.MessageId);
        }, 5000);

        var seenBeforeCatchUp = connection.SeenCursor;
        var rootPagesBeforeCatchUp = fixture.PageReads;
        await connection.ResyncAsync();
        await WaitUntilAsync(() => group.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == m1.MessageId), 5000);
        await connection.ResyncAsync();

        var seenAfterCatchUp = connection.SeenCursor;
        var rootCatchUpPages = fixture.PageReads - rootPagesBeforeCatchUp;
        var finalRootIds = group.Items.OfType<MessageItemViewModel>().Select(m => m.MessageId).OfType<Guid>().ToList();
        var rootsOrdered = finalRootIds.SequenceEqual([seed1.MessageId, seed2.MessageId, m1.MessageId, m2.MessageId, m3.MessageId]);

        // Part B: open thread reply point failure for r1, followed by newer r2/r3 succeeding before Resync catch-up.
        var seed2Vm = group.Items.OfType<MessageItemViewModel>().Single(m => m.MessageId == seed2.MessageId);
        await group.ThreadOpener!(seed2Vm);
        var thread = seed2Vm.InlineThread!;
        await WaitUntilAsync(() => !thread.IsLoading && thread.Replies.OfType<MessageItemViewModel>().Select(m => m.MessageId).OfType<Guid>().SequenceEqual([rSeed1.MessageId, rSeed2.MessageId]), 5000);

        fixture.FailNextCommitLookup = true;
        var r1 = fixture.CommitReply(fixture.B1, seed2.MessageId, fromFriend: true, "r1-dropped");
        await WaitUntilAsync(() => fixture.FailedLookups >= 2, 5000);
        await Task.Delay(50);
        var r1MissingInitially = !thread.IsShown(r1.MessageId);

        var r2 = fixture.CommitReply(fixture.B1, seed2.MessageId, fromFriend: true, "r2-after-gap");
        var r3 = fixture.CommitReply(fixture.B1, seed2.MessageId, fromFriend: true, "r3-newest");
        await WaitUntilAsync(() => thread.IsShown(r2.MessageId) && thread.IsShown(r3.MessageId), 5000);

        await connection.ResyncAsync();
        await WaitUntilAsync(() => thread.IsShown(r1.MessageId), 5000);
        await connection.ResyncAsync();

        var finalReplyIds = thread.Replies.OfType<MessageItemViewModel>().Select(m => m.MessageId).OfType<Guid>().ToList();
        var repliesOrdered = finalReplyIds.SequenceEqual([rSeed1.MessageId, rSeed2.MessageId, r1.MessageId, r2.MessageId, r3.MessageId]);

        var passed = m1MissingInitially && rootsOrdered && rootCatchUpPages >= 2
            && seenBeforeCatchUp < m1.Seq && seenAfterCatchUp >= m3.Seq
            && r1MissingInitially && repliesOrdered && seed2Vm.ReplyCount == 5;
        var detail = $"m1_dropped={m1MissingInitially} seen={seenBeforeCatchUp}->{seenAfterCatchUp} roots_ordered={rootsOrdered}({finalRootIds.Count}/5) root_catchup_pages={rootCatchUpPages} r1_dropped={r1MissingInitially} replies_ordered={repliesOrdered}({finalReplyIds.Count}/5) tally={seed2Vm.ReplyCount}";
        return new ScenarioOutcome("Repro8_PointFailureMidGapRootsAndReplies", passed, detail);
    }

    private static async Task<ScenarioOutcome> RunRepro9_OldHubParallelPoint404AndUiSerializationAsync()
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        Exception? dispatcherError = null;
        void OnDispatcherError(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            dispatcherError ??= e.Exception;
            e.Handled = true;
        }
        dispatcher.UnhandledException += OnDispatcherError;
        try
        {
            using var fixture = new PipelineFixture(pageSize: 10)
            {
                UnsupportedBatchLookup = true,
                SlowSingleReadMs = 8,
                DispatcherThreadId = Environment.CurrentManagedThreadId
            };
            var seed = fixture.CommitRoot(fixture.B1, fromFriend: true, "seed");

            var group = fixture.CreateGroup();
            using var connection = new ProjectConnection(fixture.Gateway, group, dispatcher, err => { if (err is not null) fixture.LastStatus = err.Message; });
            await connection.StartAsync();
            await WaitUntilAsync(() => connection.IsLoaded
                && group.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == seed.MessageId)
                && fixture.Streams.Starts(fixture.ProjectId) == 1, 5000);

            var expectedValid = new List<Guid> { seed.MessageId };
            for (var i = 0; i < 24; i++)
            {
                var committed = fixture.CommitRoot(fixture.B1, fromFriend: true, $"burst-{i}");
                if ((i & 1) == 0)
                    fixture.MarkSingleMissing(committed.MessageId);
                else
                    expectedValid.Add(committed.MessageId);
            }

            await WaitUntilAsync(() => group.Items.OfType<MessageItemViewModel>().Count() == expectedValid.Count
                && fixture.PointReads >= 24, 8000);
            await Task.Delay(80);

            var batchAfterBurst = fixture.BatchReads;
            var pointsAfterBurst = fixture.PointReads;
            var bgReadsAfterBurst = fixture.BackgroundThreadPointReads;

            var tail1 = fixture.CommitRoot(fixture.B1, fromFriend: true, "tail-1");
            var tail2 = fixture.CommitRoot(fixture.B1, fromFriend: true, "tail-2");
            expectedValid.Add(tail1.MessageId);
            expectedValid.Add(tail2.MessageId);
            await WaitUntilAsync(() => group.Items.OfType<MessageItemViewModel>().Count() == expectedValid.Count, 5000);

            var finalIds = group.Items.OfType<MessageItemViewModel>().Select(m => m.MessageId).OfType<Guid>().ToList();
            var orderedOk = finalIds.SequenceEqual(expectedValid);
            var passed = orderedOk && batchAfterBurst == 1 && fixture.BatchReads == 1
                && pointsAfterBurst >= 24 && bgReadsAfterBurst > 0
                && dispatcherError is null && fixture.LastStatus is null;
            var detail = $"ordered={orderedOk}({finalIds.Count}/{expectedValid.Count}) batches={fixture.BatchReads}/1 points={fixture.PointReads} bg_point_threads={fixture.BackgroundThreadPointReads} ui_err={dispatcherError?.Message ?? "none"} status={fixture.LastStatus ?? "none"}";
            return new ScenarioOutcome("Repro9_OldHubParallelPoint404AndUiSerialization", passed, detail);
        }
        finally
        {
            dispatcher.UnhandledException -= OnDispatcherError;
        }
    }

    private static async Task<ScenarioOutcome> RunRepro10_ClockSkewOptimisticSendAndMidGapBackfillAsync()
    {
        var dispatcher = Dispatcher.CurrentDispatcher;

        // Part A: server timestamps are +10..14m ahead of local client clock; a local failed send & retry
        // must append to tail (not jump before server messages) while a +12m mid-gap backfill still inserts between +10m and +14m.
        using var fixture = new PipelineFixture(pageSize: 2);
        var t0 = DateTimeOffset.UtcNow.AddMinutes(10);
        var m0 = fixture.CommitRoot(fixture.B1, fromFriend: true, "skew-m0", createdAtOverride: t0);
        var group = fixture.CreateGroup();
        using var connection = new ProjectConnection(fixture.Gateway, group, dispatcher, _ => { });
        await connection.StartAsync();
        await WaitUntilAsync(() => connection.IsLoaded
            && group.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == m0.MessageId)
            && fixture.Streams.Starts(fixture.ProjectId) == 1, 5000);

        fixture.FailNextCommitLookup = true;
        var m1 = fixture.CommitRoot(fixture.B1, fromFriend: true, "skew-m1-gap", createdAtOverride: t0.AddMinutes(2));
        await WaitUntilAsync(() => fixture.FailedLookups >= 1, 5000);
        var m2 = fixture.CommitRoot(fixture.B1, fromFriend: true, "skew-m2-fast", createdAtOverride: t0.AddMinutes(4));
        await WaitUntilAsync(() => group.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == m2.MessageId), 5000);

        fixture.FailNextSend = true;
        group.Draft = "local-skew-behind";
        group.SendCommand.Execute(null);
        var localBehind = group.Items.LastOrDefault() as MessageItemViewModel;
        var failedTailOk = localBehind is not null && localBehind.Body == "local-skew-behind"
            && localBehind.CreatedAt < m0.CreatedAt;
        await WaitUntilAsync(() => localBehind is { IsFailed: true }, 5000);
        localBehind!.RetryCommand!.Execute(null);
        await WaitUntilAsync(() => localBehind.SendState == SendState.Received && localBehind.MessageId is not null
            && group.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == m1.MessageId), 8000);
        await Task.Delay(80);

        var finalBodies = group.Items.OfType<MessageItemViewModel>().Select(m => m.Body).ToList();
        var partAOrderOk = finalBodies.SequenceEqual(["skew-m0", "skew-m1-gap", "skew-m2-fast", "local-skew-behind"]);
        var noDupLocalOk = group.Items.OfType<MessageItemViewModel>().Count(m => m.MessageId == localBehind.MessageId) == 1;

        // Part B: client clock ahead of server (+2h), followed by live friend reply on contiguous fastpath:
        // reply must follow local send at tail instead of jumping before local send.
        using var fixtureAhead = new PipelineFixture(pageSize: 10);
        var srvBase = DateTimeOffset.UtcNow.AddHours(-2);
        var b0 = fixtureAhead.CommitRoot(fixtureAhead.B1, fromFriend: true, "ahead-m0", createdAtOverride: srvBase);
        var groupAhead = fixtureAhead.CreateGroup();
        using var connAhead = new ProjectConnection(fixtureAhead.Gateway, groupAhead, dispatcher, _ => { });
        await connAhead.StartAsync();
        await WaitUntilAsync(() => connAhead.IsLoaded
            && groupAhead.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == b0.MessageId)
            && fixtureAhead.Streams.Starts(fixtureAhead.ProjectId) == 1, 5000);

        groupAhead.Draft = "local-skew-ahead";
        groupAhead.SendCommand.Execute(null);
        var localAhead = groupAhead.Items.LastOrDefault() as MessageItemViewModel;
        await WaitUntilAsync(() => localAhead is { SendState: SendState.Received, MessageId: not null }, 5000);
        var b1 = fixtureAhead.CommitRoot(fixtureAhead.B1, fromFriend: true, "friend-live-after", createdAtOverride: srvBase.AddMinutes(5));
        await WaitUntilAsync(() => groupAhead.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == b1.MessageId), 5000);
        var partBOrderOk = groupAhead.Items.OfType<MessageItemViewModel>().Select(m => m.Body)
            .SequenceEqual(["ahead-m0", "local-skew-ahead", "friend-live-after"]);

        // Part C: cross-day gap backfill via real ProjectConnection keeps day dividers unique, recomputes IsGroupStart, and leaves tail lastItemDate intact.
        var localNow = DateTimeOffset.Now;
        var today = localNow.Date;
        var yesterday = today.AddDays(-1);
        using var fixtureCross = new PipelineFixture(pageSize: 5);
        var y0 = fixtureCross.CommitRoot(fixtureCross.B1, fromFriend: true, "yest-1",
            createdAtOverride: new DateTimeOffset(yesterday.AddHours(14), localNow.Offset));
        var groupCross = fixtureCross.CreateGroup();
        using var connCross = new ProjectConnection(fixtureCross.Gateway, groupCross, dispatcher, _ => { });
        await connCross.StartAsync();
        await WaitUntilAsync(() => connCross.IsLoaded
            && groupCross.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == y0.MessageId)
            && fixtureCross.Streams.Starts(fixtureCross.ProjectId) == 1, 5000);

        fixtureCross.FailNextCommitLookup = true;
        var yGap = fixtureCross.CommitRoot(fixtureCross.B1, fromFriend: true, "yest-gap",
            createdAtOverride: new DateTimeOffset(yesterday.AddHours(14).AddMinutes(1), localNow.Offset));
        await WaitUntilAsync(() => fixtureCross.FailedLookups >= 1, 5000);
        var td1 = fixtureCross.CommitRoot(fixtureCross.B1, fromFriend: true, "today-1",
            createdAtOverride: new DateTimeOffset(today.AddSeconds(1), localNow.Offset));
        var sawTd1BeforeYGap = false;
        await WaitUntilAsync(() =>
        {
            var hasTd1 = groupCross.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == td1.MessageId);
            if (hasTd1 && !groupCross.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == yGap.MessageId))
                sawTd1BeforeYGap = true;
            return hasTd1;
        }, 5000);
        await WaitUntilAsync(() => groupCross.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == yGap.MessageId), 8000);

        groupCross.Draft = "today-local";
        groupCross.SendCommand.Execute(null);
        var localToday = groupCross.Items.LastOrDefault() as MessageItemViewModel;
        await WaitUntilAsync(() => localToday is { SendState: SendState.Received, MessageId: not null }, 5000);
        await Task.Delay(80);

        var itemsCross = groupCross.Items.ToList();
        var crossOk = sawTd1BeforeYGap && itemsCross.Count == 7
            && itemsCross[0] is HistoryEdgeViewModel
            && itemsCross[1] is DayDividerViewModel div0 && div0.Date == yesterday
            && itemsCross[2] is MessageItemViewModel mY0 && mY0.MessageId == y0.MessageId && mY0.IsGroupStart
            && itemsCross[3] is MessageItemViewModel mYGap && mYGap.MessageId == yGap.MessageId && !mYGap.IsGroupStart
            && itemsCross[4] is DayDividerViewModel div1 && div1.Date == today
            && itemsCross[5] is MessageItemViewModel mTd1 && mTd1.MessageId == td1.MessageId && mTd1.IsGroupStart
            && itemsCross[6] is MessageItemViewModel mTdLocal && mTdLocal.MessageId == localToday!.MessageId && mTdLocal.IsGroupStart;

        var passed = failedTailOk && partAOrderOk && noDupLocalOk && partBOrderOk && crossOk;
        var detail = $"failed_tail={failedTailOk} partA={partAOrderOk}({string.Join(",", finalBodies)}) dedup={noDupLocalOk} partB={partBOrderOk} cross_day={crossOk}(td1_first={sawTd1BeforeYGap},items={itemsCross.Count})";
        return new ScenarioOutcome("Repro10_ClockSkewOptimisticSendAndMidGapBackfill", passed, detail);
    }

    private static async Task<ScenarioOutcome> RunRepro11_ClockAheadHeldGapAndCatchUpOrderingAsync()
    {
        var dispatcher = Dispatcher.CurrentDispatcher;

        // Part A: client clock +1h ahead of monotonic server; while earlier gap recovery is held,
        // local send confirms and a subsequent fastpath live friend root arrives — live must stay at tail
        // both while recovery is held and after the earlier gap resolves.
        using var fixture = new PipelineFixture(pageSize: 10);
        var srvBase = fixture.Project.CreatedAt;
        var seed = fixture.CommitRoot(fixture.B1, fromFriend: true, "seed", createdAtOverride: srvBase.AddSeconds(1));
        var group = fixture.CreateGroup();
        using var connection = new ProjectConnection(fixture.Gateway, group, dispatcher, _ => { });
        await connection.StartAsync();
        await WaitUntilAsync(() => connection.IsLoaded && fixture.Streams.Starts(fixture.ProjectId) == 1
            && group.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == seed.MessageId), 5000);

        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.HoldPage = held;
        fixture.OnPageReadStarted = () => started.TrySetResult();
        fixture.FailNextCommitLookup = true;
        var gap = fixture.CommitRoot(fixture.B1, fromFriend: true, "earlier-gap", createdAtOverride: srvBase.AddSeconds(2));
        string[] beforeRelease;
        Guid? localId;
        try
        {
            await WaitUntilAsync(() => fixture.FailedLookups >= 1, 5000);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            group.Draft = "local-send";
            group.SendCommand.Execute(null);
            var local = group.Items.LastOrDefault() as MessageItemViewModel;
            await WaitUntilAsync(() => local is { SendState: SendState.Received, MessageId: not null }, 5000);
            localId = local!.MessageId;

            var live = fixture.CommitRoot(fixture.B1, fromFriend: true, "live-after-local", createdAtOverride: srvBase.AddSeconds(4));
            await WaitUntilAsync(() => group.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == live.MessageId), 5000);
            beforeRelease = group.Items.OfType<MessageItemViewModel>().Select(m => m.Body).ToArray();
        }
        finally
        {
            held.TrySetResult();
            fixture.OnPageReadStarted = null;
        }
        await WaitUntilAsync(() => group.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == gap.MessageId), 8000);
        await Task.Delay(80);
        var finalA = group.Items.OfType<MessageItemViewModel>().Select(m => m.Body).ToArray();
        var heldOrderOk = beforeRelease.SequenceEqual(["seed", "local-send", "live-after-local"]);
        var finalOrderAOk = finalA.SequenceEqual(["seed", "earlier-gap", "local-send", "live-after-local"]);
        var dedupAOk = group.Items.OfType<MessageItemViewModel>().Count(m => m.MessageId == localId) == 1;

        // Part B: client clock +1h ahead; both earlier-gap and live-after-catchup miss fastpath and arrive
        // together in contiguous catch-up after local-send is already confirmed on the timeline.
        using var fixtureCatchUp = new PipelineFixture(pageSize: 10);
        var srvBaseB = fixtureCatchUp.Project.CreatedAt;
        var seedB = fixtureCatchUp.CommitRoot(fixtureCatchUp.B1, fromFriend: true, "seed-b", createdAtOverride: srvBaseB.AddSeconds(1));
        var groupB = fixtureCatchUp.CreateGroup();
        using var connB = new ProjectConnection(fixtureCatchUp.Gateway, groupB, dispatcher, _ => { });
        await connB.StartAsync();
        await WaitUntilAsync(() => connB.IsLoaded && fixtureCatchUp.Streams.Starts(fixtureCatchUp.ProjectId) == 1
            && groupB.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == seedB.MessageId), 5000);

        var heldB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixtureCatchUp.HoldPage = heldB;
        fixtureCatchUp.OnPageReadStarted = () => startedB.TrySetResult();
        fixtureCatchUp.FailNextCommitLookup = true;
        var gapB = fixtureCatchUp.CommitRoot(fixtureCatchUp.B1, fromFriend: true, "gap-b", createdAtOverride: srvBaseB.AddSeconds(2));
        try
        {
            await WaitUntilAsync(() => fixtureCatchUp.FailedLookups >= 1, 5000);
            await startedB.Task.WaitAsync(TimeSpan.FromSeconds(5));

            groupB.Draft = "local-b";
            groupB.SendCommand.Execute(null);
            var localB = groupB.Items.LastOrDefault() as MessageItemViewModel;
            await WaitUntilAsync(() => localB is { SendState: SendState.Received, MessageId: not null }, 5000);

            fixtureCatchUp.FailNextCommitLookup = true;
            var liveB = fixtureCatchUp.CommitRoot(fixtureCatchUp.B1, fromFriend: true, "live-after-catchup", createdAtOverride: srvBaseB.AddSeconds(4));
            await WaitUntilAsync(() => fixtureCatchUp.FailedLookups >= 2, 5000);
        }
        finally
        {
            heldB.TrySetResult();
            fixtureCatchUp.OnPageReadStarted = null;
        }
        await WaitUntilAsync(() =>
        {
            var bodies = groupB.Items.OfType<MessageItemViewModel>().Select(m => m.Body).ToArray();
            return bodies.Contains("gap-b") && bodies.Contains("live-after-catchup");
        }, 8000);
        await Task.Delay(80);
        var finalB = groupB.Items.OfType<MessageItemViewModel>().Select(m => m.Body).ToArray();
        var catchUpOrderOk = finalB.SequenceEqual(["seed-b", "gap-b", "local-b", "live-after-catchup"]);

        // Part C: earlier gap replayed via SSE reconnect after later live root is already shown
        // still inserts chronologically before local-send and live.
        using var fixtureReplay = new PipelineFixture(pageSize: 10);
        var srvBaseC = fixtureReplay.Project.CreatedAt;
        var seedC = fixtureReplay.CommitRoot(fixtureReplay.B1, fromFriend: true, "seed-c", createdAtOverride: srvBaseC.AddSeconds(1));
        var groupC = fixtureReplay.CreateGroup();
        using var connC = new ProjectConnection(fixtureReplay.Gateway, groupC, dispatcher, _ => { });
        await connC.StartAsync();
        await WaitUntilAsync(() => connC.IsLoaded && fixtureReplay.Streams.Starts(fixtureReplay.ProjectId) == 1
            && groupC.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == seedC.MessageId), 5000);

        var heldC = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedC = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixtureReplay.HoldPage = heldC;
        fixtureReplay.OnPageReadStarted = () => startedC.TrySetResult();
        fixtureReplay.FailNextCommitLookup = true;
        var gapC = fixtureReplay.CommitRoot(fixtureReplay.B1, fromFriend: true, "gap-c", createdAtOverride: srvBaseC.AddSeconds(2));
        string[] replayBodies;
        bool beforeReplayMissingGap;
        try
        {
            await WaitUntilAsync(() => fixtureReplay.FailedLookups >= 1, 5000);
            await startedC.Task.WaitAsync(TimeSpan.FromSeconds(5));

            groupC.Draft = "local-c";
            groupC.SendCommand.Execute(null);
            var localC = groupC.Items.LastOrDefault() as MessageItemViewModel;
            await WaitUntilAsync(() => localC is { SendState: SendState.Received, MessageId: not null }, 5000);

            var liveC = fixtureReplay.CommitRoot(fixtureReplay.B1, fromFriend: true, "live-c", createdAtOverride: srvBaseC.AddSeconds(4));
            await WaitUntilAsync(() => groupC.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == liveC.MessageId), 5000);
            beforeReplayMissingGap = !groupC.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == gapC.MessageId);

            await connC.SuspendAsync();
            await connC.ResumeAsync(background: false);
            await WaitUntilAsync(() => groupC.Items.OfType<MessageItemViewModel>().Any(m => m.MessageId == gapC.MessageId), 5000);
            replayBodies = groupC.Items.OfType<MessageItemViewModel>().Select(m => m.Body).ToArray();
        }
        finally
        {
            heldC.TrySetResult();
            fixtureReplay.OnPageReadStarted = null;
        }
        var replayOrderOk = beforeReplayMissingGap && replayBodies.SequenceEqual(["seed-c", "gap-c", "local-c", "live-c"]);

        var passed = heldOrderOk && finalOrderAOk && dedupAOk && catchUpOrderOk && replayOrderOk;
        var detail = $"held=({string.Join(",", beforeRelease)}) finalA=({string.Join(",", finalA)}) finalB=({string.Join(",", finalB)}) replay=({string.Join(",", replayBodies)})";
        return new ScenarioOutcome("Repro11_ClockAheadHeldGapAndCatchUpOrdering", passed, detail);
    }

    private static double ElapsedMs(long startTicks, long endTicks) =>
        (endTicks - startTicks) * 1000.0 / Stopwatch.Frequency;

    private static double Pct(List<double> values, double p)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToArray();
        var index = (int)Math.Ceiling(p * sorted.Length) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("MessagePipelineBaselineChecks timed out.");
            await Task.Delay(10);
        }
    }

    private sealed class SingleChatHost(GroupViewModel group) : IChatHost
    {
        public GroupViewModel? SelectedGroup => group;
        public System.Windows.Input.ICommand? PopOutCommand => null;
        public ConversationSearchViewModel? Search => null;
        public bool ShowsTilesToggle => false;
        public bool IsTilesVisible => false;
        public bool IsBrowserUseEnabled => false;
        public void ToggleTiles() { }
        public Task<MessageNavigationTarget> NavigateToMessageAsync(Guid messageId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class PipelineFixture : IDisposable
    {
        private readonly object sync = new();
        private readonly int pageSize;
        private readonly List<MessageView> messages = [];
        private readonly List<ProjectEventView> events = [];
        private readonly Dictionary<Guid, int> branchPageReads = [];
        private readonly List<long> queryTimestamps = [];
        private readonly HashSet<Guid> failOnceForMessageIds = [];
        private readonly HashSet<Guid> missingSingleIds = [];
        private readonly bool unbranched;
        private long seq;

        public Guid ProjectId { get; } = Guid.NewGuid();
        public Guid B1 { get; } = Guid.NewGuid();
        public Guid B2 { get; } = Guid.NewGuid();
        public MemberView Member { get; }
        public ProjectView Project { get; }
        public ServiceGateway Gateway { get; }
        public PushStreamService Streams { get; } = new();

        public TaskCompletionSource? HoldSnapshot;
        public TaskCompletionSource? HoldPage;
        public TaskCompletionSource? HoldNextYield;
        public Action? OnYieldHeld;
        public TaskCompletionSource? HoldNextThreadPage;
        public TaskCompletionSource? HoldNextStreamStart;
        public Action? OnPageReadStarted;
        public Action? OnPageReadCompleted;
        public bool IncludePageEventCursor;
        public bool UnsupportedBatchLookup;
        public string UnsupportedBatchErrorCode = HarnessHub.Contracts.Errors.BusinessErrorCodes.UnsupportedCapability;
        public bool FailNextCommitLookup;
        public int SlowSingleReadMs;
        public int DispatcherThreadId;
        public bool FailNextThreadPage;
        public bool FailNextEventRead;
        public bool FailNextSend;
        public string? LastStatus;

        public int SnapshotReads;
        public int PageReads;
        public int PointReads;
        public int BatchReads;
        public int FailedLookups;
        public int BackgroundThreadPointReads;
        public int BlockedThreadReads;
        public long RowsReturned;
        public long LatestEventSeq { get { lock (sync) return seq; } }

        public void MarkSingleMissing(Guid id) { lock (sync) missingSingleIds.Add(id); }

        public PipelineFixture(int pageSize, bool unbranched = false)
        {
            this.pageSize = pageSize;
            this.unbranched = unbranched;
            var agentId = Guid.NewGuid();
            Member = new MemberView
            {
                AgentId = agentId, MembershipId = Guid.NewGuid(), ParticipationConnectorId = Guid.NewGuid(),
                Name = "基线好友", Role = "developer", Responsibilities = "", Permissions = [],
                Archived = false, Version = 1, ActiveRunCount = 0
            };
            Project = new ProjectView
            {
                ProjectId = ProjectId, TeamId = Guid.NewGuid(), Name = "基线测试群", ConversationKind = ConversationKinds.Group,
                DispatchPaused = false, Version = 1, CreatedAt = DateTimeOffset.UtcNow.AddHours(-1),
                ActiveBranchId = unbranched ? null : B1, BranchRevision = unbranched ? 0 : 1
            };

            var queries = ServiceProxy.Make<IQueryService>((method, args) => method.Name switch
            {
                nameof(IQueryService.GetSnapshotAsync) => ReadSnapshotAsync((CancellationToken)args![1]!),
                nameof(IQueryService.GetMessagesAsync) => ReadMessagesAsync(null, (string?)args![1], (Guid?)args[2], (CancellationToken)args[3]!),
                nameof(IQueryService.GetBranchMessagesAsync) => ReadMessagesAsync((Guid)args![1]!, (string?)args[2], (Guid?)args[3], (CancellationToken)args[4]!),
                nameof(IQueryService.GetMessageAsync) => ReadSingleMessageAsync((Guid)args![1]!, (CancellationToken)args[2]!),
                nameof(IQueryService.GetMessagesByIdsAsync) => ReadMessagesByIdsAsync((IReadOnlyList<Guid>)args![1]!, (CancellationToken)args[2]!),
                nameof(IQueryService.GetMessageMarkersAsync) => Task.FromResult(new MessageMarkerPage([], null)),
                nameof(IQueryService.GetConversationBranchesAsync) => Task.FromResult(BuildBranches()),
                nameof(IQueryService.GetMembersAsync) => Task.FromResult(new MembersResult { Members = [Member] }),
                _ => throw new NotSupportedException(method.Name)
            });

            var commands = ServiceProxy.Make<ICommandService>((method, args) =>
            {
                if (method.Name != nameof(ICommandService.SendMessageAsync)) throw new NotSupportedException(method.Name);
                if (FailNextSend)
                {
                    FailNextSend = false;
                    throw new IOException("synthetic send timeout");
                }
                var cmd = (SendMessageCommand)args![1]!;
                var committed = CommitRoot(cmd.BranchId ?? B1, fromFriend: false, cmd.Body, cmd.ClientMessageId);
                return Task.FromResult(new CommandResult<SendMessageResult>
                {
                    RequestId = "pipeline-fixture", CommandId = Guid.NewGuid(),
                    Data = new SendMessageResult { MessageId = committed.MessageId, ThreadId = committed.MessageId, CreatedAt = committed.CreatedAt }
                });
            });

            var admin = ServiceProxy.Make<IAdminService>((method, args) => method.Name switch
            {
                nameof(IAdminService.GetBranchSessionsAsync) => Task.FromResult(new BranchSessionListView
                {
                    ProjectId = ProjectId, Items = [], UnsupportedMembershipIds = []
                }),
                nameof(IAdminService.GetReceiverWorkAsync) => Task.FromResult(new ReceiverWorkListView { ProjectId = ProjectId, Items = [] }),
                nameof(IAdminService.GetMessageThoughtSummariesAsync) => Task.FromResult(new MessageThoughtSummariesResult { Items = [] }),
                nameof(IAdminService.SetForegroundBranchesAsync) => Task.CompletedTask,
                nameof(IAdminService.SwitchConversationBranchAsync) => Task.FromResult(new CommandResult<ConversationBranchesView>
                {
                    RequestId = "pipeline-fixture", CommandId = Guid.NewGuid(), Data = BuildBranches()
                }),
                _ => throw new NotSupportedException(method.Name)
            });

            Streams.Configure(this);
            Gateway = new ServiceGateway(queries, commands, admin, Streams);
        }

        public GroupViewModel CreateGroup(Guid? pinnedBranchId = null) => new("基线测试群", "", [Colors.Teal, Colors.SteelBlue], [],
            new ProjectMessageChannel(Gateway, ProjectId))
        {
            ProjectId = ProjectId,
            PinnedBranchId = pinnedBranchId,
            PreferredBranchId = B1
        };

        public int BranchPageReads(Guid branchId) { lock (sync) return branchPageReads.GetValueOrDefault(branchId); }

        public long GetFirstQueryTicksSince(long sinceTicks)
        {
            lock (sync)
            {
                for (var i = 0; i < queryTimestamps.Count; i++)
                    if (queryTimestamps[i] >= sinceTicks) return queryTimestamps[i];
                return 0;
            }
        }

        public (Guid MessageId, long Seq, long CommittedAtTicks, DateTimeOffset CreatedAt) CommitRoot(
            Guid? branchId, bool fromFriend, string body, string? clientMessageId = null, DateTimeOffset? createdAtOverride = null)
        {
            var id = Guid.NewGuid();
            MessageView view;
            ProjectEventView ev;
            long currentSeq;
            long ticks;
            lock (sync)
            {
                currentSeq = ++seq;
                if (FailNextCommitLookup)
                {
                    FailNextCommitLookup = false;
                    failOnceForMessageIds.Add(id);
                }
                var at = createdAtOverride ?? Project.CreatedAt.AddSeconds(messages.Count + 1);
                view = new MessageView
                {
                    MessageId = id, ProjectId = ProjectId, ThreadId = id, BranchId = branchId,
                    AuthorPrincipalId = fromFriend ? "fixture-friend" : "local-user",
                    AuthorAgentId = fromFriend ? Member.AgentId : null,
                    AuthorName = fromFriend ? Member.Name : "Exia",
                    Kind = "text", Body = body, Mentions = [], CreatedAt = at,
                    ClientMessageId = clientMessageId
                };
                messages.Add(view);
                ev = new ProjectEventView
                {
                    Seq = currentSeq, EventId = Guid.NewGuid(), ProjectId = ProjectId, Type = "message.created",
                    EntityId = id, CreatedAt = at,
                    Payload = JsonSerializer.SerializeToElement(new
                    {
                        message_id = id, thread_id = id, branch_id = branchId,
                        author_agent_id = fromFriend ? (Guid?)Member.AgentId : null
                    })
                };
                events.Add(ev);
                ticks = Stopwatch.GetTimestamp();
            }
            Streams.Notify(ProjectId, ev);
            return (id, currentSeq, ticks, view.CreatedAt);
        }

        public (Guid MessageId, long Seq, long CommittedAtTicks, DateTimeOffset CreatedAt) CommitReply(Guid? branchId, Guid rootId, bool fromFriend, string body)
        {
            var id = Guid.NewGuid();
            ProjectEventView ev;
            long currentSeq;
            long ticks;
            DateTimeOffset at;
            lock (sync)
            {
                currentSeq = ++seq;
                if (FailNextCommitLookup)
                {
                    FailNextCommitLookup = false;
                    failOnceForMessageIds.Add(id);
                }
                at = Project.CreatedAt.AddSeconds(messages.Count + 1);
                var view = new MessageView
                {
                    MessageId = id, ProjectId = ProjectId, ThreadId = rootId, ParentMessageId = rootId, BranchId = branchId,
                    AuthorPrincipalId = fromFriend ? "fixture-friend" : "local-user",
                    AuthorAgentId = fromFriend ? Member.AgentId : null,
                    AuthorName = fromFriend ? Member.Name : "Exia",
                    Kind = "text", Body = body, Mentions = [], CreatedAt = at
                };
                messages.Add(view);
                ev = new ProjectEventView
                {
                    Seq = currentSeq, EventId = Guid.NewGuid(), ProjectId = ProjectId, Type = "message.created",
                    EntityId = id, CreatedAt = at,
                    Payload = JsonSerializer.SerializeToElement(new
                    {
                        message_id = id, thread_id = rootId, reply_to_message_id = rootId, branch_id = branchId,
                        author_agent_id = fromFriend ? (Guid?)Member.AgentId : null
                    })
                };
                events.Add(ev);
                ticks = Stopwatch.GetTimestamp();
            }
            Streams.Notify(ProjectId, ev);
            return (id, currentSeq, ticks, at);
        }

        public void EmitNonMessageEvent(Guid branchId, string type, Guid entityId)
        {
            ProjectEventView ev;
            lock (sync)
            {
                var currentSeq = ++seq;
                ev = new ProjectEventView
                {
                    Seq = currentSeq, EventId = Guid.NewGuid(), ProjectId = ProjectId, Type = type, EntityId = entityId,
                    CreatedAt = DateTimeOffset.UtcNow,
                    Payload = JsonSerializer.SerializeToElement(new { branch_id = branchId, agent_id = entityId })
                };
                events.Add(ev);
            }
            Streams.Notify(ProjectId, ev);
        }

        private ConversationBranchesView BuildBranches()
        {
            lock (sync)
            {
                return new()
                {
                    ProjectId = ProjectId, ActiveBranchId = B1, BranchRevision = 1,
                    Branches =
                    [
                        new ConversationBranchView { BranchId = B1, ProjectId = ProjectId, Ordinal = 1, Title = "主分支 B1", IsActive = true, MessageCount = messages.Count(m => m.BranchId == B1), CreatedAt = Project.CreatedAt, LastActiveAt = Project.CreatedAt.AddMinutes(10), Version = 1 },
                        new ConversationBranchView { BranchId = B2, ProjectId = ProjectId, Ordinal = 2, Title = "后台分支 B2", IsActive = false, MessageCount = messages.Count(m => m.BranchId == B2), CreatedAt = Project.CreatedAt, LastActiveAt = Project.CreatedAt.AddMinutes(1), Version = 1 }
                    ]
                };
            }
        }

        private async Task<ProjectSnapshotView> ReadSnapshotAsync(CancellationToken token)
        {
            Interlocked.Increment(ref SnapshotReads);
            if (HoldSnapshot is { } hold)
            {
                HoldSnapshot = null;
                await hold.Task.WaitAsync(token);
            }
            lock (sync)
            {
                return new ProjectSnapshotView
                {
                    Project = Project, Members = [Member], RecentMessages = [], Tasks = [], ActiveRuns = [],
                    EventCursor = seq, GeneratedAt = DateTimeOffset.UtcNow,
                    Usage = new UsageSummaryView
                    {
                        Scope = UsageScopes.Project, CostByCurrency = [],
                        InputTokens = new() { Quality = "unknown", Completeness = "partial" },
                        OutputTokens = new() { Quality = "unknown", Completeness = "partial" },
                        TotalTokens = new() { Quality = "unknown", Completeness = "partial" }
                    }
                };
            }
        }

        private async Task<PageResult<MessageView>> ReadMessagesAsync(Guid? branchId, string? before, Guid? threadId, CancellationToken token)
        {
            lock (sync) queryTimestamps.Add(Stopwatch.GetTimestamp());
            Interlocked.Increment(ref PageReads);
            List<MessageView>? snapshotForHeldRead = null;
            long? snapshotSeqForHeldRead = null;
            if (threadId is null)
            {
                var targetBranch = branchId ?? B1;
                lock (sync) branchPageReads[targetBranch] = branchPageReads.GetValueOrDefault(targetBranch) + 1;
                if (HoldPage is { } hold)
                {
                    HoldPage = null;
                    lock (sync)
                    {
                        snapshotForHeldRead = messages.ToList();
                        snapshotSeqForHeldRead = seq;
                    }
                    OnPageReadStarted?.Invoke();
                    await hold.Task.WaitAsync(token);
                }
            }
            else
            {
                if (HoldNextThreadPage is { } threadHold)
                {
                    HoldNextThreadPage = null;
                    lock (sync)
                    {
                        snapshotForHeldRead = messages.ToList();
                        snapshotSeqForHeldRead = seq;
                    }
                    Interlocked.Increment(ref BlockedThreadReads);
                    await threadHold.Task.WaitAsync(token);
                }
                if (FailNextThreadPage)
                {
                    FailNextThreadPage = false;
                    throw new IOException("synthetic thread refresh failure");
                }
            }

            PageResult<MessageView> result;
            lock (sync)
            {
                var targetBranch = branchId ?? (unbranched ? (Guid?)null : B1);
                var source = snapshotForHeldRead ?? messages;
                var effectiveSeq = snapshotSeqForHeldRead ?? seq;

                var filtered = source.Where(m => (unbranched || m.BranchId == targetBranch) && (threadId is null ? m.ParentMessageId is null : m.ThreadId == threadId)).ToList();
                var withCounts = filtered.Select(m => m.ParentMessageId is null
                    ? m with { ReplyCount = source.Count(r => (unbranched || r.BranchId == targetBranch) && r.ParentMessageId == m.MessageId) }
                    : m).ToList();

                var end = before is null ? withCounts.Count : int.Parse(before, System.Globalization.CultureInfo.InvariantCulture);
                var start = Math.Max(0, end - pageSize);
                var items = withCounts.Skip(start).Take(end - start).ToArray();
                Interlocked.Add(ref RowsReturned, items.Length);
                result = new PageResult<MessageView>
                {
                    Items = items,
                    NextCursor = start > 0 ? start.ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
                    EventCursor = IncludePageEventCursor ? effectiveSeq : null
                };
            }
            if (threadId is null) OnPageReadCompleted?.Invoke();
            return result;
        }

        private async Task<MessageView> ReadSingleMessageAsync(Guid messageId, CancellationToken token)
        {
            if (DispatcherThreadId != 0 && Environment.CurrentManagedThreadId != DispatcherThreadId)
                Interlocked.Increment(ref BackgroundThreadPointReads);
            Interlocked.Increment(ref PointReads);
            if (SlowSingleReadMs > 0)
                await Task.Delay(SlowSingleReadMs, token);
            lock (sync)
            {
                queryTimestamps.Add(Stopwatch.GetTimestamp());
                if (missingSingleIds.Contains(messageId))
                    throw new HarnessHub.Contracts.Errors.HarnessHubBusinessException(
                        HarnessHub.Contracts.Errors.BusinessErrorCodes.NotFound, "synthetic missing single message");
                if (failOnceForMessageIds.Remove(messageId))
                {
                    Interlocked.Increment(ref FailedLookups);
                    throw new IOException("synthetic single lookup failure");
                }
                Interlocked.Increment(ref RowsReturned);
                var found = messages.Single(m => m.MessageId == messageId);
                if (found.ParentMessageId is not null && FailNextThreadPage)
                {
                    FailNextThreadPage = false;
                    throw new IOException("synthetic reply lookup failure");
                }
                if (found.ParentMessageId is null)
                    found = found with { ReplyCount = messages.Count(r => r.ParentMessageId == found.MessageId) };
                return found;
            }
        }

        private Task<PageResult<MessageView>> ReadMessagesByIdsAsync(IReadOnlyList<Guid> ids, CancellationToken token)
        {
            lock (sync)
            {
                queryTimestamps.Add(Stopwatch.GetTimestamp());
                Interlocked.Increment(ref BatchReads);
                if (UnsupportedBatchLookup)
                    throw new HarnessHub.Contracts.Errors.HarnessHubBusinessException(UnsupportedBatchErrorCode, "synthetic old Hub without batch lookup");
                if (ids.Any(id => failOnceForMessageIds.Remove(id)))
                {
                    Interlocked.Increment(ref FailedLookups);
                    throw new IOException("synthetic batch lookup failure");
                }
                var set = ids.ToHashSet();
                var items = messages.Where(m => set.Contains(m.MessageId) && !missingSingleIds.Contains(m.MessageId))
                    .Select(m => m.ParentMessageId is null
                        ? m with { ReplyCount = messages.Count(r => r.ParentMessageId == m.MessageId) }
                        : m).ToArray();
                Interlocked.Add(ref RowsReturned, items.Length);
                return Task.FromResult(new PageResult<MessageView> { Items = items });
            }
        }

        internal List<ProjectEventView> SnapshotEventsAfter(long after)
        {
            lock (sync)
            {
                if (FailNextEventRead)
                {
                    FailNextEventRead = false;
                    throw new IOException("synthetic stream disconnect");
                }
                return events.Where(e => e.Seq > after).ToList();
            }
        }

        public void Dispose() { }
    }

    private sealed class PushStreamService : IEventStreamService
    {
        private PipelineFixture fixture = null!;
        private readonly ConcurrentDictionary<Guid, int> active = new();
        private readonly ConcurrentDictionary<Guid, int> starts = new();
        private readonly ConcurrentDictionary<Guid, long> lastAfter = new();
        private readonly ConcurrentDictionary<Guid, long> yieldTicks = new();
        private readonly ConcurrentDictionary<Guid, SemaphoreSlim> wakeups = new();

        public void Configure(PipelineFixture fixture) => this.fixture = fixture;
        public int Active(Guid id) => active.GetValueOrDefault(id);
        public int Starts(Guid id) => starts.GetValueOrDefault(id);
        public long LastRequestedAfter(Guid id) => lastAfter.GetValueOrDefault(id, -1);
        public long GetYieldTicks(Guid messageId) => yieldTicks.GetValueOrDefault(messageId);

        public void Notify(Guid projectId, ProjectEventView ev)
        {
            if (wakeups.TryGetValue(projectId, out var sem)) sem.Release();
        }

        public async IAsyncEnumerable<ProjectEventView> ReadAsync(Guid projectId, long after,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (fixture.HoldNextStreamStart is { } startHold)
            {
                fixture.HoldNextStreamStart = null;
                await startHold.Task.WaitAsync(cancellationToken);
            }
            active.AddOrUpdate(projectId, 1, (_, c) => c + 1);
            starts.AddOrUpdate(projectId, 1, (_, c) => c + 1);
            lastAfter[projectId] = after;
            var sem = wakeups.GetOrAdd(projectId, _ => new SemaphoreSlim(0));
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var batch = fixture.SnapshotEventsAfter(after);
                    foreach (var ev in batch)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (fixture.HoldNextYield is { } yieldHold)
                        {
                            fixture.HoldNextYield = null;
                            fixture.OnYieldHeld?.Invoke();
                            await yieldHold.Task.WaitAsync(cancellationToken);
                        }
                        after = ev.Seq;
                        if (ev.Type == "message.created")
                            yieldTicks.TryAdd(ev.EntityId, Stopwatch.GetTimestamp());
                        yield return ev;
                    }
                    await sem.WaitAsync(50, cancellationToken);
                }
            }
            finally
            {
                active.AddOrUpdate(projectId, 0, (_, c) => c - 1);
            }
        }
    }
}
