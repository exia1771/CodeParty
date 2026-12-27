using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Sessions;
using HarnessHub.Contracts.Telemetry;

/// <summary>
/// Phase 1 Chat & Shared Shell redesign checks using synthetic, sanitized data.
/// Verifies:
/// 1. Real <see cref="IAdminService.GetActivityAttributionsAsync"/> loading (chunked >200, reconnect recovery,
///    clear-history isolation, gateway-generation recovery from unsupported Hub), unmapped ActiveTurn never
///    falling back to an earlier round, unattributed messages never suppressed, and exact (branch, membership,
///    session, task) background-task isolation with zero bare-TaskId collision.
/// 2. Parallel friends anchored beneath distinct triggering root messages, friend-to-friend @ relay,
///    unattributed legacy messages staying in real chronological order, idle friends taking zero space,
///    and round migration preserving earlier history + old-round running background tasks.
/// 3. History paging (&lt; &gt;) without forced jump on new arrivals ("有 N 条新消息 · 返回最新"),
///    priority pending approval card with multi-card switcher and single authoritative submission.
/// 4. Flat replies (zero nested indentation), truthful <see cref="MessageItemViewModel.ReplyToMessageId"/>
///    preservation (including equal to ParentMessageId) with zero false root quote on legacy null rows,
///    exact &amp; partial/unknown reply counts, clickable quote jumps.
/// 5. Unified production <see cref="MainWindow"/> fixture (<see cref="Phase1MainWindowFixture"/>) verifying
///    both anchored roots visible simultaneously, all retained composer controls (model/reasoning, permissions,
///    broadcast, attachments, send), read-only locked folder popover, Chat/List Tabs + List Filter Popup,
///    light/dark themes, and narrow (560 DIP) window layout.
/// </summary>
internal static class ChatRedesignPhase1Checks
{
    public static void Run(string? output)
    {
        CheckRealAttributionLoaderAndNoFalseFallbacks();
        CheckAnchoringMigrationRelayAndOldRoundTasks(output);
        CheckBodyFolding(output);
        CheckActivityOnlySingleLineSummary(output);
        CheckHistoryPagingNewArrivalsAndPriorityPending(output);
        CheckFlatThreadsQuotesAndTabPreservation();
        CheckDurableSnapshotsFoldedReplyAndUnloadedAnchor(output);
        CheckSnapshotIncrementalContinuationAndHistoryEdge();
        CheckChatContentNavigation(output);
        CheckQuotePresentation(output);
        CheckMergedTurnAndSnapshots(output);
        using (var statusFirst = Phase1MainWindowFixture.Open(width: 906, height: 980, theme: ThemeChoice.Light, railExpanded: false))
            CheckRoundOrder(statusFirst, workFirst: false);
        CheckBubbleLocateAndWidths(output);
        CheckTimelineDetailCopy();
        CheckTrajectoryDescriptions(output);
        CheckThreadCollapseExpandAndFriendReplies(output);
        CheckUnifiedShellFolderAndThemes(output);
        Console.WriteLine("PASS: Phase 1 chat redesign (real attribution + ChatActivitySnapshotLoader + TimelineActivitiesProvider, folded-reply exact anchors & unloaded-anchor state, silent rounds + persisted plan + UsageHasMore, classic clickable Step N of M + icon+count tools/subagents/background entries + live-only Stop/Continue icon + centered history navigation, 1080/780/900 DIP widths + 48 DIP avatars + bubble locate-in-chat, trajectory descriptions & fallbacks, thread collapse/expand with friend activity bubbles, unified MainWindow chat+list light/dark & narrow).");
    }

    internal static void CheckRealAttributionLoaderAndNoFalseFallbacks()
    {
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var now = DateTimeOffset.Now.AddMinutes(-20);

        var aliceId = Guid.NewGuid();
        var aliceMem = Guid.NewGuid();
        var bobId = Guid.NewGuid();
        var bobMem = Guid.NewGuid();

        var r1Event = Guid.NewGuid();
        var r2Event = Guid.NewGuid();
        var r1Action = ReceiverKeys.ActionId(r1Event);
        var r2Action = ReceiverKeys.ActionId(r2Event);

        var alice = new MemberViewModel("前端 · 灵雀", "frontend", Colors.CadetBlue, Colors.SteelBlue, Presence.Working, "", [])
        { AgentId = aliceId, MembershipId = aliceMem };
        var bob = new MemberViewModel("后端 · 石磐", "backend", Colors.SeaGreen, Colors.Teal, Presence.Idle, "", [])
        { AgentId = bobId, MembershipId = bobMem };

        var group = new GroupViewModel("真实归属与回归检查", "合成数据", [Colors.SeaGreen], [alice, bob], new Channel())
        { ProjectId = projectId };

        var root1Id = Guid.NewGuid();
        var root1 = new MessageItemViewModel(null, "主楼 1：第一轮任务", now) { MessageId = root1Id };
        var root2Id = Guid.NewGuid();
        var root2 = new MessageItemViewModel(null, "主楼 2：第二轮任务", now.AddMinutes(5)) { MessageId = root2Id };
        group.AppendTimeline(root1, now);

        var aliceM1Id = Guid.NewGuid();
        var aliceM1 = new MessageItemViewModel(alice, "第一轮回复 1", now.AddMinutes(1)) { MessageId = aliceM1Id };
        var aliceM2Id = Guid.NewGuid();
        var aliceM2 = new MessageItemViewModel(alice, "第一轮回复 2", now.AddMinutes(2)) { MessageId = aliceM2Id };
        var aliceUnattributedId = Guid.NewGuid();
        var aliceUnattributed = new MessageItemViewModel(alice, "未归属历史消息：不能被主楼 1 气泡吞掉", now.AddMinutes(3)) { MessageId = aliceUnattributedId };

        group.AppendTimeline(aliceM1, aliceM1.CreatedAt);
        group.AppendTimeline(aliceM2, aliceM2.CreatedAt);
        group.AppendTimeline(aliceUnattributed, aliceUnattributed.CreatedAt);
        group.AppendTimeline(root2, root2.CreatedAt);

        // Seed 235 extra friend messages to verify chunking (> MaxReferencesPerKind = 200) with zero tail starvation!
        var extraIds = new List<Guid>(235);
        for (var i = 0; i < 235; i++)
        {
            var id = Guid.NewGuid();
            extraIds.Add(id);
            group.AppendTimeline(new MessageItemViewModel(bob, $"批量消息 {i + 1}", now.AddSeconds(i)) { MessageId = id }, now.AddSeconds(i));
        }

        // Two different friends sharing the EXACT same bare TaskId ("shared-task-id")!
        var aliceOwner = new WorkOwner(aliceId, alice.Name, alice.Initial, alice.StartColor, alice.EndColor, alice.AvatarImage, true);
        var bobOwner = new WorkOwner(bobId, bob.Name, bob.Initial, bob.StartColor, bob.EndColor, bob.AvatarImage, true);
        var aliceBgView = new BackgroundTaskView
        {
            AgentId = aliceId, AgentName = alice.Name, MembershipId = aliceMem, BranchId = branchId,
            SessionKey = "sess-alice", ReceivedAt = now.AddMinutes(2), Live = true,
            Task = new ReceiverBackgroundTask { Id = "shared-task-id", Kind = ReceiverBackgroundTaskKinds.Subagent, Title = "灵雀旧轮帮手", Status = ReceiverWorkItemStatuses.Running, StartedAt = now.AddMinutes(1), UpdatedAt = now.AddMinutes(2) }
        };
        var bobBgView = new BackgroundTaskView
        {
            AgentId = bobId, AgentName = bob.Name, MembershipId = bobMem, BranchId = branchId,
            SessionKey = "sess-bob", ReceivedAt = now.AddMinutes(6), Live = true,
            Task = new ReceiverBackgroundTask { Id = "shared-task-id", Kind = ReceiverBackgroundTaskKinds.Subagent, Title = "石磐未归属帮手", Status = ReceiverWorkItemStatuses.Running, StartedAt = now.AddMinutes(6), UpdatedAt = now.AddMinutes(6) }
        };
        group.Background.Apply(
            [aliceBgView, bobBgView],
            [BackgroundTaskRow.Create(aliceBgView, aliceOwner, now.AddMinutes(2)), BackgroundTaskRow.Create(bobBgView, bobOwner, now.AddMinutes(6))]);

        var r1Attr = new ActivityTurnAttribution(aliceMem, aliceId, r1Action, r1Event, root1Id, root1Id);
        var r2Attr = new ActivityTurnAttribution(aliceMem, aliceId, r2Action, r2Event, root2Id, root2Id);
        var tailBobEvent = Guid.NewGuid();
        var tailBobAction = ReceiverKeys.ActionId(tailBobEvent);
        var tailBobAttr = new ActivityTurnAttribution(bobMem, bobId, tailBobAction, tailBobEvent, root2Id, root2Id);

        var exposeR2Turn = false;
        var batchSizes = new List<int>();
        var admin = ContextMenuServiceProxy.Make<IAdminService>((method, args) =>
        {
            if (method.Name != nameof(IAdminService.GetActivityAttributionsAsync))
                throw new NotSupportedException(method.Name);
            var q = (ActivityAttributionQuery)args![2]!;
            batchSizes.Add(q.MessageIds.Count);
            Assert(q.Turns.Count <= ActivityAttributionQuery.MaxReferencesPerKind
                && q.MessageIds.Count <= ActivityAttributionQuery.MaxReferencesPerKind
                && q.ActivityIds.Count <= ActivityAttributionQuery.MaxReferencesPerKind
                && q.BackgroundTasks.Count <= ActivityAttributionQuery.MaxReferencesPerKind,
                "ActivityAttributionLoader exceeded MaxReferencesPerKind (200)");

            var turns = new List<ActivityTurnAttribution>();
            foreach (var t in q.Turns)
            {
                if (t.MembershipId == aliceMem && t.ActionId == r1Action) turns.Add(r1Attr);
                else if (exposeR2Turn && t.MembershipId == aliceMem && t.ActionId == r2Action) turns.Add(r2Attr);
            }
            var messages = new List<ActivityMessageAttribution>();
            foreach (var id in q.MessageIds)
            {
                if (id == aliceM1Id || id == aliceM2Id) messages.Add(new(id, r1Attr));
                else if (id == extraIds[^1]) messages.Add(new(id, tailBobAttr));
            }
            var bgs = new List<ActivityBackgroundAttribution>();
            foreach (var bg in q.BackgroundTasks)
            {
                if (bg.MembershipId == aliceMem && bg.SessionKey == "sess-alice" && bg.TaskId == "shared-task-id")
                    bgs.Add(new(bg, r1Attr));
            }
            return Task.FromResult(new ActivityAttributionPage(projectId, branchId, turns, messages, [], bgs));
        });

        var gateway = new ServiceGateway(
            ContextMenuServiceProxy.Make<IQueryService>((method, _) => method.Name switch
            {
                nameof(IQueryService.GetConversationBranchesAsync) => Task.FromResult(new ConversationBranchesView
                {
                    ProjectId = projectId, ActiveBranchId = branchId, BranchRevision = 1,
                    Branches = [new ConversationBranchView
                    {
                        BranchId = branchId, ProjectId = projectId, Ordinal = 1, Title = "主线", IsActive = true,
                        MessageCount = 240, CreatedAt = now, LastActiveAt = now, Version = 1
                    }]
                }),
                _ => throw new NotSupportedException(method.Name)
            }),
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            admin,
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, ActivityAttributions = true, ConversationBranches = true });

        using var branches = new ConversationBranchesViewModel(gateway, projectId, group, branchId);
        branches.ApplyProject(branchId, 1);
        Phase1MainWindowFixture.PumpTask(branches.EnsureListAsync());
        group.SetBranches(branches);

        // Start with Alice active on Round 1.
        alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = r1Action, StartedAt = now.AddMinutes(1) },
            ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, true, DateTimeOffset.UtcNow));

        using var loader = new ActivityAttributionLoader(gateway, projectId, group, Dispatcher.CurrentDispatcher)
        {
            ShownBranch = () => branchId
        };
        loader.SetPaused(false);
        Phase1MainWindowFixture.PumpTask(loader.FlushAsync());

        // 1. Verify chunking > 200 messages worked with ZERO tail starvation!
        Assert(batchSizes.Count >= 2 && batchSizes[0] == 200 && batchSizes.Sum() == 238,
            $"expected chunked batches summing to 238 friend messages, got [{string.Join(",", batchSizes)}]");
        Assert(group.DefaultTurnAnchorResolver.TryGetMessage(branchId, extraIds[^1], out var tailFound) && tailFound.AnchorMessageId == root2Id,
            "tail message beyond 200th ref was starved and never attributed");

        // 2. Verify unattributed message is NEVER suppressed from its real chronological position!
        var itemsR1 = group.ChatItems.ToList();
        var aliceBubbleR1 = itemsR1.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == aliceId);
        Assert(aliceBubbleR1.AnchorRootMessageId == root1Id && aliceBubbleR1.CurrentEntry is null
            && aliceBubbleR1.HistoryEntries.Last().Message == aliceM2
            && group.ChatStream.DisplayParent(aliceM1Id) is null
            && group.ChatStream.DisplayParent(aliceM2Id) is null,
            "Alice Round 1 history created a synthetic thread");
        Assert(!itemsR1.Contains(aliceM1) && !itemsR1.Contains(aliceM2),
            "proven Round 1 messages were duplicated outside Alice's anchored bubble");
        Assert(itemsR1.Contains(aliceUnattributed),
            "unattributed message was wrongly suppressed by Alice's anchored bubble!");

        // 3. CRITICAL REVIEW FIX + SNAPSHOT BASELINE: Alice starts NEW ActiveTurn r2Action that has NO attribution mapping yet!
        //    - Round 1 keeps only its still-running background task under root1,
        //      with NO live ContextRing/throughput/Stop button!
        //    - Unmapped Round 2 MUST NOT fall back to Round 1 (root1) or steal Round 1's messages/background task!
        //    - Unattributed aliceUnattributed MUST remain a plain chronological message (never swallowed by R1 or R2)!
        alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = r2Action, StartedAt = now.AddMinutes(5) },
            ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, true, DateTimeOffset.UtcNow));
        Phase1MainWindowFixture.PumpTask(loader.FlushAsync());
        group.RefreshChatStream();

        var itemsUnmapped = group.ChatItems.ToList();
        var aliceBubblesUnmapped = itemsUnmapped.OfType<FriendActivityBubbleViewModel>().Where(b => b.AgentId == aliceId).ToList();
        var aliceR1Snap = aliceBubblesUnmapped.Single(b => b.ActionId == r1Action);
        var aliceUnmapped = aliceBubblesUnmapped.Single(b => b.ActionId == r2Action);

        Assert(aliceR1Snap.IsHistoricalSnapshot && aliceR1Snap.AnchorRootMessageId == root1Id
            && aliceR1Snap.CurrentRoundMessages.SequenceEqual(new[] { aliceM1, aliceM2 })
            && group.ChatStream.DisplayParent(aliceM2Id) is null && aliceR1Snap.CurrentMessage == aliceM2,
            "Round 1 lost its completed message or created a synthetic thread");
        Assert(!aliceR1Snap.HasTurn && !aliceR1Snap.HasLiveContext && !aliceR1Snap.HasLiveThroughput && !aliceR1Snap.ShowsContextRing
            && aliceR1Snap.AvatarConnection is null,
            "Round 1 historical snapshot leaked live turn/runtime controls");
        Assert(aliceUnmapped.AnchorRootMessageId is null && !aliceUnmapped.IsHistoricalSnapshot && aliceUnmapped.ActionId == r2Action,
            $"unmapped ActiveTurn wrongly fell back to old root {aliceUnmapped.AnchorRootMessageId}");
        Assert(aliceUnmapped.CurrentMessage is null,
            "unmapped new round must not claim Round 1's message as Round 2 output");
        Assert(!itemsUnmapped.Contains(aliceM1) && !itemsUnmapped.Contains(aliceM2) && itemsUnmapped.Contains(aliceUnattributed),
            "Round 1 messages duplicated outside snapshot or unattributed legacy message was suppressed");
        Assert(aliceUnmapped.BackgroundTasks.All(t => t.Row.Source.Task.Id != "shared-task-id"),
            "confirmed Round 1 background task bled into unmapped Round 2 bubble");

        // 4. Verify exact (branch, membership, session, task) isolation:
        //    Alice's shared-task-id stays updating inside Alice's Round 1 historical snapshot under root1,
        //    while Bob's unattributed shared-task-id is NEVER attached to root1 or Alice's snapshot!
        Assert(aliceR1Snap.BackgroundTasks.Count == 1 && aliceR1Snap.IsHistoricalBackgroundRunning
            && aliceR1Snap.BackgroundTasks[0].Owner.AgentId == aliceId
            && aliceR1Snap.BackgroundTasks[0].Row.Source.Task.Id == "shared-task-id",
            "Alice Round 1 historical snapshot lost its exact (membership, session, task) old-round background task");
        Assert(itemsUnmapped.OfType<FriendActivityBubbleViewModel>().Where(b => b.AnchorRootMessageId == root1Id)
            .SelectMany(b => b.BackgroundTasks).All(t => t.Owner.AgentId != bobId),
            "Bob's unattributed bare TaskId wrongly collided with Alice's Round 1 snapshot");

        // 5. Reconnect delivers late-arriving r2Action attribution -> Alice Round 2 snaps cleanly to root2 while Round 1 stays at root1!
        exposeR2Turn = true;
        loader.OnReconnect();
        Phase1MainWindowFixture.PumpTask(loader.FlushAsync());
        var aliceAttributedR2 = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == aliceId && b.ActionId == r2Action);
        var aliceStillR1 = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == aliceId && b.ActionId == r1Action);
        Assert(aliceAttributedR2.AnchorRootMessageId == root2Id && !aliceAttributedR2.IsHistoricalSnapshot
            && aliceStillR1.AnchorRootMessageId == root1Id && aliceStillR1.IsHistoricalSnapshot,
            "late-arriving r2Action attribution did not snap Alice Round 2 to root2 while keeping Round 1 snapshot under root1");

        // 6. History clear discards pre-clear cached attributions for that branch!
        loader.ResetForHistoryClear(branchId);
        Assert(!group.DefaultTurnAnchorResolver.TryGetTurn(branchId, aliceMem, r1Action, out _),
            "ResetForHistoryClear did not discard pre-clear attributions for the cleared branch");

        // 7. Old Hub (SupportsActivityAttributions = false) issues ZERO attribution RPCs!
        var oldReads = 0;
        var oldGateway = new ServiceGateway(
            ContextMenuServiceProxy.Make<IQueryService>((m, _) => throw new NotSupportedException(m.Name)),
            ContextMenuServiceProxy.Make<ICommandService>((m, _) => throw new NotSupportedException(m.Name)),
            ContextMenuServiceProxy.Make<IAdminService>((m, _) => { oldReads++; throw new HarnessHubBusinessException(BusinessErrorCodes.UnsupportedCapability, "old"); }),
            ContextMenuServiceProxy.Make<IEventStreamService>((m, _) => throw new NotSupportedException(m.Name)),
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, ActivityAttributions = false });
        using var oldLoader = new ActivityAttributionLoader(oldGateway, projectId, group, Dispatcher.CurrentDispatcher)
        { ShownBranch = () => branchId };
        oldLoader.SetPaused(false);
        Phase1MainWindowFixture.PumpTask(oldLoader.FlushAsync());
        Assert(oldReads == 0 && !oldLoader.IsSupported, "old Hub without activity_attributions capability was wrongly queried");

        // 8. Gateway generation recovery: gen 1 throws UnsupportedCapability -> gen 2 switches to a supported Hub and recovers cleanly!
        var qProxy = ContextMenuServiceProxy.Make<IQueryService>((m, _) => throw new NotSupportedException(m.Name));
        var cProxy = ContextMenuServiceProxy.Make<ICommandService>((m, _) => throw new NotSupportedException(m.Name));
        var eProxy = ContextMenuServiceProxy.Make<IEventStreamService>((m, _) => throw new NotSupportedException(m.Name));
        var unsupportedAdmin = ContextMenuServiceProxy.Make<IAdminService>((m, _) =>
            throw new HarnessHubBusinessException(BusinessErrorCodes.UnsupportedCapability, "old-hub"));
        var gen1 = new HarnessHub.Client.Data.Connection.ServiceSet(1, null, null, qProxy, cProxy, unsupportedAdmin, eProxy, null);
        var gen2 = new HarnessHub.Client.Data.Connection.ServiceSet(2, null, null, qProxy, cProxy, admin, eProxy, null);
        var activeSet = gen1;
        var switchableGateway = new ServiceGateway(() => activeSet, null);
        using var recoveryLoader = new ActivityAttributionLoader(switchableGateway, projectId, group, Dispatcher.CurrentDispatcher)
        { ShownBranch = () => branchId };
        recoveryLoader.SetPaused(false);
        Phase1MainWindowFixture.PumpTask(recoveryLoader.FlushAsync());
        Assert(!recoveryLoader.IsSupported, "gen 1 UnsupportedCapability should temporarily mark endpoint unsupported");

        activeSet = gen2;
        Assert(recoveryLoader.IsSupported, "switching to gen 2 gateway did not reset endpointUnsupported before checking capability");
        Phase1MainWindowFixture.PumpTask(recoveryLoader.FlushAsync());
        Assert(group.DefaultTurnAnchorResolver.TryGetTurn(branchId, aliceMem, r2Action, out _),
            "switching from unsupported gen 1 to supported gen 2 did not resume loading real attributions");
    }

    private static void CheckAnchoringMigrationRelayAndOldRoundTasks(string? output)
    {
        var projectId = Guid.NewGuid();
        var now = DateTimeOffset.Now.AddMinutes(-15);

        var aliceId = Guid.NewGuid();
        var aliceMem = Guid.NewGuid();
        var bobId = Guid.NewGuid();
        var bobMem = Guid.NewGuid();
        var charlieId = Guid.NewGuid();
        var charlieMem = Guid.NewGuid();
        var danaId = Guid.NewGuid();
        var eveId = Guid.NewGuid();

        var actR1AliceEvent = Guid.NewGuid();
        var actR1CharlieEvent = Guid.NewGuid();
        var actR2BobEvent = Guid.NewGuid();
        var actR3AliceEvent = Guid.NewGuid();
        var actR1Alice = ReceiverKeys.ActionId(actR1AliceEvent);
        var actR1Charlie = ReceiverKeys.ActionId(actR1CharlieEvent);
        var actR2Bob = ReceiverKeys.ActionId(actR2BobEvent);
        var actR3Alice = ReceiverKeys.ActionId(actR3AliceEvent);

        var alice = new MemberViewModel("前端 · 灵雀", "frontend", Color.FromRgb(0x3B, 0x82, 0xF6), Color.FromRgb(0x25, 0x63, 0xEB), Presence.Working, "排查重连", [])
        { AgentId = aliceId, MembershipId = aliceMem };
        var bob = new MemberViewModel("后端 · 石磐", "backend", Color.FromRgb(0x10, 0xB9, 0x81), Color.FromRgb(0x05, 0x96, 0x69), Presence.Working, "检查缓存", [])
        { AgentId = bobId, MembershipId = bobMem };
        var charlie = new MemberViewModel("测试 · 飞燕", "qa", Color.FromRgb(0xF5, 0x9E, 0x0B), Color.FromRgb(0xD9, 0x77, 0x06), Presence.Idle, "", [])
        { AgentId = charlieId, MembershipId = charlieMem };
        var dana = new MemberViewModel("历史好友 · 墨竹", "legacy", Color.FromRgb(0x8B, 0x5C, 0xF6), Color.FromRgb(0x7C, 0x3A, 0xED), Presence.Idle, "", [])
        { AgentId = danaId, MembershipId = Guid.NewGuid() };
        var eve = new MemberViewModel("未活动 · 云杉", "idle", Color.FromRgb(0x64, 0x74, 0x8B), Color.FromRgb(0x47, 0x55, 0x69), Presence.Idle, "", [])
        { AgentId = eveId, MembershipId = Guid.NewGuid() };

        var group = new GroupViewModel("登录与缓存联调", "合成第一阶段联调群", [Colors.SeaGreen, Colors.Teal],
            [alice, bob, charlie, dana, eve], new Channel());
        group.SetUserCallName("Exia");

        var root1Id = Guid.NewGuid();
        var root1 = new MessageItemViewModel(null, "@前端 · 灵雀 帮我排查登录超时并补齐自动重连逻辑，完成后请飞燕顺手核对测试。", now)
        { MessageId = root1Id };
        group.AppendTimeline(root1, now);

        var aliceM1Id = Guid.NewGuid();
        var aliceM1 = new MessageItemViewModel(alice, "已定位到 token 刷新竞态，先修复重连退避；@测试 · 飞燕 可以先准备并发刷新用例。", now.AddMinutes(1))
        { MessageId = aliceM1Id, AuthorConnectorName = "Codex · synthetic" };
        group.AppendTimeline(aliceM1, now.AddMinutes(1));

        var aliceM2Id = Guid.NewGuid();
        var aliceM2 = new MessageItemViewModel(alice, "@Exia 已提交重连防抖和退避补丁，现在需要运行验证脚本确认回归。", now.AddMinutes(2))
        { MessageId = aliceM2Id, AuthorConnectorName = "Codex · synthetic" };
        group.AppendTimeline(aliceM2, now.AddMinutes(2));

        var charlieM1Id = Guid.NewGuid();
        var charlieM1 = new MessageItemViewModel(charlie, "收到灵雀交接，已完成 12 组并发刷新边界用例编排，等待补丁合入后执行。", now.AddMinutes(2).AddSeconds(30))
        { MessageId = charlieM1Id, AuthorConnectorName = "Claude · synthetic" };
        group.AppendTimeline(charlieM1, now.AddMinutes(2).AddSeconds(30));

        // Unattributed legacy message from Dana: stays in exact chronological position between Root 1 and Root 2.
        var danaLegacyId = Guid.NewGuid();
        var danaLegacy = new MessageItemViewModel(dana, "旧版本未归属历史消息：昨晚已完成网关指标基线采集。", now.AddMinutes(4))
        { MessageId = danaLegacyId };
        group.AppendTimeline(danaLegacy, now.AddMinutes(4));

        var root2Id = Guid.NewGuid();
        var root2 = new MessageItemViewModel(null, "@后端 · 石磐 顺便把会话缓存失效的问题一起看看。", now.AddMinutes(5))
        { MessageId = root2Id };
        group.AppendTimeline(root2, now.AddMinutes(5));

        var bobM1Id = Guid.NewGuid();
        var bobM1 = new MessageItemViewModel(bob, "正在核查分支切换时的缓存键前缀与 TTL，发现一处漏清旧分支快照。", now.AddMinutes(6))
        { MessageId = bobM1Id, AuthorConnectorName = "Gemini · synthetic" };
        group.AppendTimeline(bobM1, now.AddMinutes(6));

        var r1AliceAttr = new ActivityTurnAttribution(aliceMem, aliceId, actR1Alice, actR1AliceEvent, root1Id, root1Id);
        var r1CharlieAttr = new ActivityTurnAttribution(charlieMem, charlieId, actR1Charlie, actR1CharlieEvent, aliceM1Id, root1Id);
        var r2BobAttr = new ActivityTurnAttribution(bobMem, bobId, actR2Bob, actR2BobEvent, root2Id, root2Id);

        var approvalId = Guid.NewGuid();
        var approvalMsgId = Guid.NewGuid();
        var approvalCard = new InteractionCardViewModel(approvalId, approvalMsgId, alice, "允许运行重连回归测试", now.AddMinutes(2).AddSeconds(10), (_, _) => Task.CompletedTask);
        approvalCard.Apply(new InteractionView
        {
            InteractionId = approvalId, ProjectId = projectId, MessageId = approvalMsgId,
            RequesterAgentId = aliceId, RequesterConnectorId = Guid.NewGuid(),
            Kind = InteractionKinds.Confirm, Title = "允许运行重连回归测试",
            Body = "将在隔离测试目录中执行 12 组令牌并发刷新测试，不会触及生产配置。",
            Options = [], AllowText = false, State = InteractionStates.Pending, Version = 1,
            CreatedAt = now.AddMinutes(2).AddSeconds(10), ExpiresAt = now.AddHours(1)
        });
        group.InsertTimelineChronologically(approvalCard, now.AddMinutes(2).AddSeconds(10));

        // Real ActivityAttributionPage applied directly!
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(
            projectId,
            Guid.Empty,
            [r1AliceAttr, r1CharlieAttr, r2BobAttr],
            [
                new(aliceM1Id, r1AliceAttr),
                new(aliceM2Id, r1AliceAttr),
                new(approvalMsgId, r1AliceAttr),
                new(charlieM1Id, r1CharlieAttr),
                new(bobM1Id, r2BobAttr)
            ],
            [],
            [new(new ActivityBackgroundRef(aliceMem, "sess-alice-1", "bg-alice-r1"), r1AliceAttr)]));

        var aliceOwner = new WorkOwner(aliceId, alice.Name, alice.Initial, alice.StartColor, alice.EndColor, alice.AvatarImage, true);
        var planEntries = new[]
        {
            new ReceiverWorkPlanEntry { Id = "s1", Text = "复现并发刷新竞态", Status = ReceiverWorkPlanStatuses.Completed, StartedAt = now, CompletedAt = now.AddSeconds(40) },
            new ReceiverWorkPlanEntry { Id = "s2", Text = "实现重连指数退避与单飞锁", Status = ReceiverWorkPlanStatuses.Completed, StartedAt = now.AddSeconds(40), CompletedAt = now.AddMinutes(1).AddSeconds(20) },
            new ReceiverWorkPlanEntry { Id = "s3", Text = "补齐单元测试与边界断言", Status = ReceiverWorkPlanStatuses.Completed, StartedAt = now.AddMinutes(1).AddSeconds(20), CompletedAt = now.AddMinutes(2) },
            new ReceiverWorkPlanEntry { Id = "s4", Text = "运行验证脚本并核查日志", Status = ReceiverWorkPlanStatuses.InProgress, StartedAt = now.AddMinutes(2) },
            new ReceiverWorkPlanEntry { Id = "s5", Text = "汇总改动与验证证据", Status = ReceiverWorkPlanStatuses.Pending }
        };
        var workSteps = new[]
        {
            new ReceiverWorkStep
            {
                PlanEntryId = "s2",
                Items =
                [
                    new ReceiverWorkItem { Id = "w1", Kind = ReceiverWorkItemKinds.Read, Title = "读取 AuthSessionClient.cs", Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddSeconds(45), EndedAt = now.AddSeconds(50) },
                    new ReceiverWorkItem { Id = "w2", Kind = ReceiverWorkItemKinds.Edit, Title = "更新 TokenRefreshCoordinator.cs", Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddSeconds(55), EndedAt = now.AddMinutes(1).AddSeconds(10) }
                ]
            },
            new ReceiverWorkStep
            {
                PlanEntryId = "s4",
                Items =
                [
                    new ReceiverWorkItem { Id = "w3", Kind = ReceiverWorkItemKinds.Command, Title = "运行重连回归套件", Command = "dotnet test --filter Reconnect", Status = ReceiverWorkItemStatuses.Running, StartedAt = now.AddMinutes(2) }
                ]
            }
        };
        group.Work.Apply(
            new ReceiverWorkListView
            {
                ProjectId = projectId,
                Items =
                [
                    new ReceiverWorkView
                    {
                        AgentId = aliceId, AgentName = alice.Name, MembershipId = aliceMem, SessionKey = "sess-alice-1",
                        Revision = 2, ReceivedAt = now.AddMinutes(2), Current = true,
                        Snapshot = new ReceiverWorkSnapshot { UpdatedAt = now.AddMinutes(2), Files = [], Plan = planEntries, Steps = workSteps }
                    }
                ]
            },
            new Dictionary<Guid, WorkOwner> { [aliceId] = aliceOwner },
            new SessionTaskListView
            {
                ProjectId = projectId,
                BranchId = Guid.Empty,
                Items =
                [
                    new SessionTaskView
                    {
                        AgentId = aliceId, AgentName = alice.Name, MembershipId = aliceMem, BranchId = Guid.Empty, TaskId = Guid.NewGuid(),
                        Title = "修复登录超时与自动重连", Origin = SessionTaskOrigins.Declared, Status = SessionTaskStatuses.Active,
                        StartedAt = now, UpdatedAt = now.AddMinutes(2), StepsTotal = 5, StepsCompleted = 3, PreviousSession = false
                    }
                ]
            });

        var bgView = new BackgroundTaskView
        {
            AgentId = aliceId, AgentName = alice.Name, MembershipId = aliceMem, BranchId = Guid.Empty,
            SessionKey = "sess-alice-1", ReceivedAt = now.AddMinutes(2), Live = true,
            Task = new ReceiverBackgroundTask
            {
                Id = "bg-alice-r1", Kind = ReceiverBackgroundTaskKinds.Subagent, Title = "并发日志压测帮手",
                Status = ReceiverWorkItemStatuses.Running, StartedAt = now.AddMinutes(1), UpdatedAt = now.AddMinutes(2)
            }
        };
        group.Background.Apply([bgView], [BackgroundTaskRow.Create(bgView, aliceOwner, now.AddMinutes(2))]);

        // Live runtime for Alice during Round 1 (must NEVER leak onto Round 1 once Round 1 becomes a historical snapshot!).
        var aliceRuntime = new ReceiverRuntime
        {
            ObservedAt = DateTimeOffset.UtcNow,
            Model = new RuntimeModel { Id = "gpt-5.4", Basis = ModelBasis.Effective },
            Context = new ReceiverRuntimeContext
            {
                UsedTokens = new CounterValue { Value = 52_000, Quality = MetricQuality.Reported, Source = "synthetic" },
                WindowTokens = new WindowValue { Value = 100_000, Quality = MetricQuality.Reported },
                Basis = ContextBasis.ExactWindow
            },
            OutputThroughput = new ReceiverOutputThroughput
            {
                SampleId = "syn-snap-r1",
                TimingBasis = ReceiverTimingBases.TurnElapsed,
                Scope = ReceiverThroughputScopes.Turn,
                TokenBasis = ReceiverTokenBases.VisibleOutput,
                OutputTokens = new CounterValue { Value = 740, Quality = MetricQuality.Estimated, Source = "synthetic" },
                ElapsedMs = new CounterValue { Value = 10_000, Quality = MetricQuality.Estimated, Source = "synthetic" }
            }
        };
        alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = actR1Alice, StartedAt = now },
            Runtime = aliceRuntime, ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, true, DateTimeOffset.UtcNow));
        bob.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = actR2Bob, StartedAt = now.AddMinutes(5) },
            ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, true, DateTimeOffset.UtcNow));
        group.Thinking.Update([alice, bob]);

        group.RefreshChatStream();
        var items = group.ChatItems.ToList();

        Assert(items.OfType<FriendActivityBubbleViewModel>().All(b => b.AgentId != eveId),
            "never-active idle friend took space in chat stream");

        var r1Idx = items.IndexOf(root1);
        var aliceBubble = items.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == aliceId);
        var charlieBubble = items.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == charlieId);
        var danaBubble = items.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == danaId);
        var bobBubble = items.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == bobId);
        var r2Idx = items.IndexOf(root2);

        Assert(aliceBubble.AnchorRootMessageId == root1Id && !aliceBubble.IsHistoricalSnapshot
            && aliceBubble.ShowsContextRing && aliceBubble.HasLiveContext && aliceBubble.HasLiveThroughput,
            "Alice Round 1 live bubble missing anchor or live runtime metrics");
        Assert(charlieBubble.AnchorRootMessageId == root1Id && charlieBubble.TriggerMessageId == aliceM1Id && charlieBubble.IsHistoricalSnapshot,
            "Charlie finished @-relay bubble not preserved as historical snapshot under Root 1");
        Assert(danaBubble.AnchorRootMessageId is null, "unattributed legacy message must never be guessed onto a root");
        Assert(bobBubble.AnchorRootMessageId == root2Id && !bobBubble.IsHistoricalSnapshot, "Bob live bubble not anchored to Root 2");
        Assert(r1Idx >= 0 && items.IndexOf(aliceBubble) > r1Idx && items.IndexOf(charlieBubble) > r1Idx
            && items.IndexOf(danaBubble) > items.IndexOf(charlieBubble) && items.IndexOf(danaBubble) < r2Idx
            && items.IndexOf(bobBubble) > r2Idx,
            "parallel anchoring & chronological unattributed ordering violated");

        Assert(!items.Contains(aliceM1) && !items.Contains(aliceM2), "current-round messages duplicated outside active bubble");
        Assert(aliceBubble.TotalMessageCount == 2 && ReferenceEquals(aliceBubble.CurrentMessage, aliceM2),
            "Alice bubble did not default to latest message with 2 total history items");
        Assert(aliceBubble.HasPendingInteractions && ReferenceEquals(aliceBubble.ActivePendingInteraction, approvalCard),
            "Alice pending approval card not pinned inside activity bubble");
        Assert(!items.Contains(approvalCard), "pending card duplicated outside activity bubble");
        Assert(aliceBubble.HasPlanProgress && aliceBubble.PlanFractionText == "3/5" && aliceBubble.RealToolCount == 3 && aliceBubble.RealSubagentCount == 1,
            $"Alice real process metrics mismatch: plan={aliceBubble.PlanFractionText}, tools={aliceBubble.RealToolCount}, subagents={aliceBubble.RealSubagentCount}");

        // Keep the same popup model open through a same-round update and a real projection change.
        using var openPlan = new ActivityFlyoutViewModel(group, alice, ActivityFlyoutMode.Plan, aliceBubble);
        void UpdateAliceWork(int revision, IReadOnlyList<ReceiverWorkPlanEntry> entries)
        {
            var at = now.AddMinutes(revision);
            group.Work.Apply(new ReceiverWorkListView
            {
                ProjectId = projectId,
                Items = [new ReceiverWorkView
                {
                    AgentId = aliceId, AgentName = alice.Name, MembershipId = aliceMem, SessionKey = "sess-alice-1",
                    Revision = revision, ReceivedAt = at, Current = true,
                    Snapshot = new ReceiverWorkSnapshot { UpdatedAt = at, PlanUpdatedAt = at, Files = [], Plan = entries, Steps = workSteps }
                }]
            }, new Dictionary<Guid, WorkOwner> { [aliceId] = aliceOwner });
        }
        UpdateAliceWork(3, [.. planEntries[..4], new ReceiverWorkPlanEntry
            { Id = "s5", Text = "Updated", Status = ReceiverWorkPlanStatuses.Pending }]);
        Assert(openPlan.Plan?.Entries.Last().Text == "Updated" && openPlan.CanPopOut,
            "live popup missed same-round plan change");
        openPlan.ShowStep(openPlan.Plan!.Entries[1]);

        // Exia replies directly to Alice inside Root 1's expanded thread -> visible boundary!
        // Alice Round 1 MUST remain as a browsable historical snapshot ABOVE Exia's reply (with frozen 3/5 plan & running bg-alice-r1,
        // NO live ContextRing/throughput/Stop); Alice Round 2 MUST appear live BELOW Exia's reply; unrelated Bob MUST stay untouched at Root 2!
        var replyBoundaryId = Guid.NewGuid();
        var replyBoundary = new MessageItemViewModel(null, "@前端 · 灵雀 收到，重连方案通过，请继续核查深色模式对比度。", now.AddMinutes(8))
        { MessageId = replyBoundaryId, ParentMessageId = root1Id, ReplyToMessageId = aliceM2Id, SupportsReply = false };
        var r1Thread = new ThreadViewModel(root1, group.Name, new Channel(), _ => []) { IsLoading = false };
        r1Thread.Append(replyBoundary);
        root1.InlineThread = r1Thread;
        root1.ReplyCount = 1;
        root1.IsThreadFolded = false;

        // Settle approvalCard so Round 1's settled card remains browsable inside Round 1 snapshot without duplicate rendering.
        approvalCard.Apply(new InteractionView
        {
            InteractionId = approvalId, ProjectId = projectId, MessageId = approvalMsgId,
            RequesterAgentId = aliceId, RequesterConnectorId = Guid.NewGuid(),
            Kind = InteractionKinds.Confirm, Title = "允许运行重连回归测试",
            Body = "将在隔离测试目录中执行 12 组令牌并发刷新测试，不会触及生产配置。",
            Options = [], AllowText = false, State = InteractionStates.Answered,
            DeliveryState = InteractionDeliveryStates.Applied,
            Response = new InteractionResponseView { Decision = InteractionDecisions.Confirm, OptionIds = [], AnsweredBy = "local_user", AnsweredAt = now.AddMinutes(7) },
            Version = 2, CreatedAt = now.AddMinutes(2).AddSeconds(10), ExpiresAt = now.AddHours(1)
        });

        alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = actR3Alice, StartedAt = now.AddMinutes(8) },
            Runtime = aliceRuntime, ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, true, DateTimeOffset.UtcNow));

        var r3AliceAttr = new ActivityTurnAttribution(aliceMem, aliceId, actR3Alice, actR3AliceEvent, replyBoundaryId, replyBoundaryId);
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(projectId, Guid.Empty, [r3AliceAttr], [], [], []));
        group.RefreshChatStream();

        var migratedItems = group.ChatItems.ToList();
        var aliceR1Snapshot = migratedItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == aliceId && b.ActionId == actR1Alice);
        var aliceR2Live = migratedItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == aliceId && b.ActionId == actR3Alice);
        var bobStillInPlace = migratedItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == bobId);

        Assert(aliceR1Snapshot.IsHistoricalSnapshot && aliceR1Snapshot.AnchorRootMessageId == root1Id
            && migratedItems.IndexOf(aliceR1Snapshot) > migratedItems.IndexOf(root1)
            && migratedItems.IndexOf(aliceR1Snapshot) < migratedItems.IndexOf(replyBoundary),
            "Alice Round 1 snapshot did not stay above Exia's follow-up reply");
        Assert(aliceR1Snapshot.HasPlanProgress && aliceR1Snapshot.PlanFractionText == "3/5"
            && aliceR1Snapshot.BackgroundTasks.Any(t => t.Row.Source.Task.Id == "bg-alice-r1")
            && aliceR1Snapshot.IsHistoricalBackgroundRunning
            && !aliceR1Snapshot.HasLiveContext && !aliceR1Snapshot.HasLiveThroughput && !aliceR1Snapshot.ShowsContextRing && !aliceR1Snapshot.HasTurn,
            "Alice Round 1 snapshot lost frozen plan/running bg task or leaked live metrics/Stop");
        Assert(aliceR1Snapshot.HistoryEntries.Count == 3 && aliceR1Snapshot.HistoryEntries.Any(e => e.IsCard && e.MarkerKind == "card"),
            $"Round 1 snapshot should keep 2 messages + 1 settled attributed card browsable inside bubble, got {aliceR1Snapshot.HistoryEntries.Count}");

        Assert(!aliceR2Live.IsHistoricalSnapshot && aliceR2Live.AnchorRootMessageId == replyBoundaryId
            && migratedItems.IndexOf(aliceR2Live) > migratedItems.IndexOf(replyBoundary),
            "Alice Round 2 live bubble did not anchor directly below Exia's reply");
        Assert(aliceR2Live.CurrentMessage is null && aliceR2Live.ShowsContextRing && aliceR2Live.HasLiveContext && aliceR2Live.HasLiveThroughput,
            "Alice Round 2 live bubble did not start clean with live metrics");
        Assert(aliceR2Live.BackgroundTasks.All(t => t.Row.Source.Task.Id != "bg-alice-r1"),
            "Earlier-round background task bled into new Round 2 bubble");
        Assert(!migratedItems.Contains(aliceM1) && !migratedItems.Contains(aliceM2) && !migratedItems.Contains(approvalCard),
            "Round 1 messages/settled card were duplicated outside Round 1 snapshot");
        Assert(bobStillInPlace.AnchorRootMessageId == root2Id && !bobStillInPlace.IsHistoricalSnapshot,
            "Unrelated friend Bob migrated or lost live state when Exia replied to Alice!");

        UpdateAliceWork(9, [new ReceiverWorkPlanEntry
            { Id = "s2", Text = "New round", Status = ReceiverWorkPlanStatuses.InProgress }]);
        Assert(group.Work.FindPlan(aliceId)?.Total == 1 && openPlan is
            { IsHistoricalRound: true, CanPopOut: false, Plan.Total: 5, Entry.Id: "s2", Entry.Items.Count: 2 },
            "open popup followed another round or lost its pinned step");
        openPlan.ShowActivity();
        Assert(openPlan.Entry?.Items.Count == 3 && openPlan.Entry.Items.Count == aliceR1Snapshot.RealToolCount,
            "frozen plan did not aggregate across steps");

        // Alice posts two Round 2 messages so we can verify in-bubble browsing + new arrival + details drawer screenshot!
        var aliceM3 = new MessageItemViewModel(alice, "正在核查深色主题阅读底色与活动气泡分隔线对比度。", now.AddMinutes(9))
        { MessageId = Guid.NewGuid(), AuthorConnectorName = "Codex · synthetic" };
        var aliceM4 = new MessageItemViewModel(alice, "@Exia 已确认深色与浅色主题全部文字对比度均高于 7:1。", now.AddMinutes(9).AddSeconds(30))
        { MessageId = Guid.NewGuid(), AuthorConnectorName = "Codex · synthetic" };
        group.AppendTimeline(aliceM3, aliceM3.CreatedAt);
        group.AppendTimeline(aliceM4, aliceM4.CreatedAt);
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(projectId, Guid.Empty, [], [
            new(aliceM3.MessageId.Value, r3AliceAttr),
            new(aliceM4.MessageId.Value, r3AliceAttr)
        ], [], []));
        group.RefreshChatStream();

        // Browse back to aliceM3, then arrive aliceM5 while browsing -> stays pinned on aliceM3 with "有 1 条新消息 · 返回最新"!
        aliceR2Live.PreviousMessageCommand.Execute(null);
        Assert(ReferenceEquals(aliceR2Live.CurrentMessage, aliceM3) && aliceR2Live.IsBrowsingHistory,
            "PreviousMessageCommand did not step to aliceM3");
        var aliceM5 = new MessageItemViewModel(alice, "补充了窄窗 560 DIP 居中与满宽切换检查。", now.AddMinutes(10))
        { MessageId = Guid.NewGuid(), AuthorConnectorName = "Codex · synthetic" };
        group.AppendTimeline(aliceM5, aliceM5.CreatedAt);
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(projectId, Guid.Empty, [], [new(aliceM5.MessageId.Value, r3AliceAttr)], [], []));
        group.RefreshChatStream();
        Assert(ReferenceEquals(aliceR2Live.CurrentMessage, aliceM3) && aliceR2Live.HasNewMessagesWhileBrowsing
            && aliceR2Live.NewMessagesBannerText == "有 1 条新消息 · 返回最新",
            $"new Round 2 reply did not preserve reader position: '{aliceR2Live.NewMessagesBannerText}'");

        if (output is not null)
        {
            var historyTempDir = Path.Combine(Path.GetTempPath(), $"phase1-hist-{Guid.NewGuid():N}");
            Directory.CreateDirectory(historyTempDir);
            try
            {
                var histModel = CreateShellModel(historyTempDir);
                histModel.Groups.Add(group);
                histModel.SelectedGroup = group;
                histModel.Settings.IsMaterialEnabled = false;
                histModel.Settings.IsReducedMotion = true;
                histModel.Settings.Theme = ThemeChoice.Light;
                histModel.IsRailExpanded = true;

                var window = new MainWindow(histModel) { ShowActivated = false, ShowInTaskbar = false, Width = 1400, Height = 920 };
                window.Show();
                try
                {
                    Drain();
                    var chat = (ChatView)window.FindName("ChatView");
                    ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
                    Drain();
                    Phase1MainWindowFixture.SaveElement(window, output, "phase1-chat-history-browsing-and-details.png");
                }
                finally { window.Close(); Drain(); }
            }
            finally { try { Directory.Delete(historyTempDir, recursive: true); } catch { } }
        }

        // Alice FINISHES Round 2 cleanly (idle, no active turn) -> Round 2 MUST persist as historical snapshot (never fold back to plain messages!).
        alice.Update(Presence.Idle, "", []);
        alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle,
            ActiveTurn = null,
            LastOutcome = new ReceiverOutcome { EventId = actR3AliceEvent, ActionId = actR3Alice, Outcome = ReceiverOutcomes.Replied, At = now.AddMinutes(11) },
            Runtime = aliceRuntime, ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, true, DateTimeOffset.UtcNow));
        group.Thinking.Update([bob]);
        group.RefreshChatStream();

        var afterFinishItems = group.ChatItems.ToList();
        var aliceR2FinishedSnap = afterFinishItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == aliceId && b.ActionId == actR3Alice);
        Assert(aliceR2FinishedSnap.IsHistoricalSnapshot && aliceR2FinishedSnap.AnchorRootMessageId == replyBoundaryId
            && aliceR2FinishedSnap.TotalMessageCount == 3
            && !aliceR2FinishedSnap.ShowsContextRing && !aliceR2FinishedSnap.HasLiveContext && !aliceR2FinishedSnap.HasLiveThroughput && !aliceR2FinishedSnap.HasTurn,
            "finished Round 2 did not persist cleanly as a historical snapshot without live metrics");
        Assert(!afterFinishItems.Contains(aliceM3) && !afterFinishItems.Contains(aliceM4) && !afterFinishItems.Contains(aliceM5),
            "finished Round 2 collapsed or duplicated messages outside its snapshot");

        // A matching plan version can arrive after the old bubble has frozen the same Work object.
        var reusedPlan = group.Work.FindPlan(aliceId)!;
        Assert(aliceR2FinishedSnap.Plan == reusedPlan, "expected a plan reference retained by the previous round");
        var nextEvent = Guid.NewGuid();
        var nextAction = ReceiverKeys.ActionId(nextEvent);
        var nextTurn = new ActivityTurnAttribution(aliceMem, aliceId, nextAction, nextEvent, root2Id, root2Id);
        alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = nextAction, StartedAt = now.AddMinutes(9) },
            ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, true, DateTimeOffset.UtcNow));
        group.DefaultTurnAnchorResolver.ApplySnapshotPage(new ChatActivitySnapshotPage(projectId, Guid.Empty,
            [new ChatActivitySnapshotView
            {
                Attribution = nextTurn,
                Plan = new ChatActivityPlanSnapshot("next-plan", null, now.AddMinutes(9), 1, 0, 1, Entries: null)
            }], HasMore: false, LatestSequence: 1));
        group.RefreshChatStream();
        var attributed = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.ActionId == nextAction);
        Assert(!attributed.IsHistoricalSnapshot && attributed.Plan == reusedPlan && attributed.StepBadge == "Step 1 of 1",
            "old bubble reference overrode explicit PlanUpdatedAt attribution to the new round");

        // CLOSE & REOPEN / FRESH PROJECTION RECOVERY:
        // Reconstruct a brand-new GroupViewModel + ChatStreamProjection from the exact same messages & real GetActivityAttributionsAsync!
        var reopenedAlice = new MemberViewModel(alice.Name, alice.Role, alice.StartColor, alice.EndColor, Presence.Idle, "", []) { AgentId = aliceId, MembershipId = aliceMem };
        var reopenedBob = new MemberViewModel(bob.Name, bob.Role, bob.StartColor, bob.EndColor, Presence.Working, "", []) { AgentId = bobId, MembershipId = bobMem };
        var reopenedGroup = new GroupViewModel("重开恢复验证", "合成数据", [Colors.SeaGreen], [reopenedAlice, reopenedBob], new Channel()) { ProjectId = projectId };
        reopenedGroup.SetUserCallName("Exia");

        var rRoot1 = new MessageItemViewModel(null, root1.Body, root1.CreatedAt) { MessageId = root1Id };
        var rAliceM1 = new MessageItemViewModel(reopenedAlice, aliceM1.Body, aliceM1.CreatedAt) { MessageId = aliceM1Id };
        var rAliceM2 = new MessageItemViewModel(reopenedAlice, aliceM2.Body, aliceM2.CreatedAt) { MessageId = aliceM2Id };
        var rReplyBoundary = new MessageItemViewModel(null, replyBoundary.Body, replyBoundary.CreatedAt) { MessageId = replyBoundaryId, ParentMessageId = root1Id, ReplyToMessageId = aliceM2Id };
        var rThread = new ThreadViewModel(rRoot1, reopenedGroup.Name, new Channel(), _ => []) { IsLoading = false };
        rThread.Append(rReplyBoundary);
        rRoot1.InlineThread = rThread;
        rRoot1.ReplyCount = 1;
        rRoot1.IsThreadFolded = false;
        var rAliceM3 = new MessageItemViewModel(reopenedAlice, aliceM3.Body, aliceM3.CreatedAt) { MessageId = aliceM3.MessageId };
        var rAliceM4 = new MessageItemViewModel(reopenedAlice, aliceM4.Body, aliceM4.CreatedAt) { MessageId = aliceM4.MessageId };
        var rRoot2 = new MessageItemViewModel(null, root2.Body, root2.CreatedAt) { MessageId = root2Id };
        var rBobM1 = new MessageItemViewModel(reopenedBob, bobM1.Body, bobM1.CreatedAt) { MessageId = bobM1Id };

        foreach (var m in new[] { rRoot1, rAliceM1, rAliceM2, rAliceM3, rAliceM4, rRoot2, rBobM1 })
            reopenedGroup.AppendTimeline(m, m.CreatedAt);
        reopenedBob.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = actR2Bob, StartedAt = now.AddMinutes(5) },
            ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, true, DateTimeOffset.UtcNow));

        var reopenBranchId = Guid.NewGuid();
        var reopenAdmin = ContextMenuServiceProxy.Make<IAdminService>((method, args) =>
        {
            if (method.Name != nameof(IAdminService.GetActivityAttributionsAsync)) throw new NotSupportedException(method.Name);
            var q = (ActivityAttributionQuery)args![2]!;
            var msgMap = new Dictionary<Guid, ActivityTurnAttribution>
            {
                [aliceM1Id] = r1AliceAttr,
                [aliceM2Id] = r1AliceAttr,
                [aliceM3.MessageId!.Value] = r3AliceAttr,
                [aliceM4.MessageId!.Value] = r3AliceAttr,
                [bobM1Id] = r2BobAttr
            };
            var matchedMsgs = q.MessageIds.Where(msgMap.ContainsKey).Select(id => new ActivityMessageAttribution(id, msgMap[id])).ToList();
            var matchedTurns = q.Turns.Where(t => t.MembershipId == bobMem && t.ActionId == actR2Bob).Select(_ => r2BobAttr).ToList();
            return Task.FromResult(new ActivityAttributionPage(projectId, reopenBranchId, matchedTurns, matchedMsgs, [], []));
        });
        var reopenGateway = new ServiceGateway(
            ContextMenuServiceProxy.Make<IQueryService>((m, _) => m.Name == nameof(IQueryService.GetConversationBranchesAsync)
                ? Task.FromResult(new ConversationBranchesView
                {
                    ProjectId = projectId, ActiveBranchId = reopenBranchId, BranchRevision = 1,
                    Branches = [new ConversationBranchView { BranchId = reopenBranchId, ProjectId = projectId, Ordinal = 1, Title = "主线", IsActive = true, MessageCount = 7, CreatedAt = now, LastActiveAt = now, Version = 1 }]
                })
                : throw new NotSupportedException(m.Name)),
            ContextMenuServiceProxy.Make<ICommandService>((m, _) => throw new NotSupportedException(m.Name)),
            reopenAdmin,
            ContextMenuServiceProxy.Make<IEventStreamService>((m, _) => throw new NotSupportedException(m.Name)),
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, ActivityAttributions = true, ConversationBranches = true });
        using var reopenBranches = new ConversationBranchesViewModel(reopenGateway, projectId, reopenedGroup, reopenBranchId);
        reopenBranches.ApplyProject(reopenBranchId, 1);
        Phase1MainWindowFixture.PumpTask(reopenBranches.EnsureListAsync());
        reopenedGroup.SetBranches(reopenBranches);

        using var reopenLoader = new ActivityAttributionLoader(reopenGateway, projectId, reopenedGroup, Dispatcher.CurrentDispatcher)
        { ShownBranch = () => reopenBranchId };
        reopenLoader.SetPaused(false);
        Phase1MainWindowFixture.PumpTask(reopenLoader.FlushAsync());
        reopenedGroup.RefreshChatStream();

        var reopenedItems = reopenedGroup.ChatItems.ToList();
        var reopenedAliceR1 = reopenedItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == aliceId && b.ActionId == actR1Alice);
        var reopenedAliceR2 = reopenedItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == aliceId && b.ActionId == actR3Alice);
        var reopenedBobLive = reopenedItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == bobId && b.ActionId == actR2Bob);
        Assert(reopenedAliceR1.IsHistoricalSnapshot && reopenedAliceR1.AnchorRootMessageId == root1Id && reopenedAliceR1.TotalMessageCount == 2
            && reopenedAliceR2.IsHistoricalSnapshot && reopenedAliceR2.AnchorRootMessageId == replyBoundaryId && reopenedAliceR2.TotalMessageCount == 2
            && !reopenedBobLive.IsHistoricalSnapshot && reopenedBobLive.AnchorRootMessageId == root2Id,
            "fresh projection reopen did not faithfully reconstruct Round 1 snapshot, Round 2 snapshot, and live Bob");
        Assert(!reopenedItems.Contains(rAliceM1) && !reopenedItems.Contains(rAliceM2)
            && !reopenedItems.Contains(rAliceM3) && !reopenedItems.Contains(rAliceM4) && !reopenedItems.Contains(rBobM1),
            "fresh projection reopen duplicated messages outside reconstructed snapshots");
    }

    internal static void CheckBodyFolding(string? output)
    {
        var now = DateTimeOffset.Now;
        var friendId = Guid.NewGuid();
        var membership = Guid.NewGuid();
        var friend = new MemberViewModel("项目助手", "developer", Colors.SeaGreen, Colors.Teal, Presence.Idle, "", [])
            { AgentId = friendId, MembershipId = membership };
        var group = new GroupViewModel("活动气泡", "", [Colors.SeaGreen], [friend], new Channel());
        var root = new MessageItemViewModel(null, "请汇总本轮检查结果。", now) { MessageId = Guid.NewGuid() };
        group.AppendTimeline(root, now);
        var turn = Guid.NewGuid();
        var attr = new ActivityTurnAttribution(membership, friendId, ReceiverKeys.ActionId(turn), turn, root.MessageId, root.MessageId);
        string Lines(int count) => string.Join("\n", Enumerable.Range(1, count).Select(i => $"第 {i:00} 行　检查通过"));
        var texts = new[]
        {
            Lines(10), Lines(11), string.Concat(Enumerable.Repeat("缩窄窗口后，正文会根据实际换行收起，附件仍可访问。", 12)),
            "## 验证记录\n\n" + string.Join("\n\n", Enumerable.Range(1, 180).Select(i =>
                $"**检查 {i:000}**　会话窗口缩放后，附件和消息引用保持可见。"))
        };
        var messages = texts.Select((text, i) => new MessageItemViewModel(friend, text, now.AddSeconds(i + 1))
        {
            MessageId = Guid.NewGuid(),
            Attachments = i == 1 ? [new MessageAttachmentViewModel("file", "检查记录.txt", "text/plain", 512, null, null, null, null)] : []
        }).ToList();
        foreach (var message in messages) group.AppendTimeline(message, message.CreatedAt);
        var projectId = Guid.NewGuid();
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(projectId, Guid.Empty, [attr],
            messages.Select(item => new ActivityMessageAttribution(item.MessageId!.Value, attr)).ToList(), [], []));
        // A finished round needs a snapshot to retain its activity below the folded replies.
        group.DefaultTurnAnchorResolver.ApplySnapshotPage(new(projectId, Guid.Empty,
            [new ChatActivitySnapshotView { Attribution = attr, Sequence = 1, FirstStartedAt = now }], false, 1));
        group.RefreshChatStream();
        var bubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single();
        bubble.SelectEntry(0);
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Width = 960, Height = 920, Content = chat, ShowInTaskbar = false, Title = "合成会话" };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        try
        {
            Drain();
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            var view = Descendants<FriendActivityBubbleView>(chat).Single(v => v.DataContext == bubble);
            var body = (SelectableMessage)view.FindName("BodyText");
            var clip = (StackPanel)view.FindName("BodyViewport");
            var toggle = (ToggleButton)view.FindName("BodyToggle");
            void Check(int index, bool folded)
            {
                bubble.SelectEntry(index);
                Drain();
                var deadline = Environment.TickCount64 + 10000;
                while (RichText.GetIsPreparing(body) && Environment.TickCount64 < deadline) { Drain(); Thread.Sleep(10); }
                window.UpdateLayout();
                Drain();
                Assert(body.IsVisible && body.DataContext == messages[index] && !RichText.GetIsPreparing(body), "wrong body or render unfinished");
                var visibleHeight = LayoutInformation.GetLayoutClip(clip)?.Bounds.Height ?? body.ActualHeight;
                Assert(toggle.IsVisible == folded && (visibleHeight < body.ActualHeight - 1) == folded,
                    $"fold at {index}, width={body.ActualWidth}, size={body.FontSize}, viewport={visibleHeight}, full={body.ActualHeight}, toggle={toggle.IsVisible}");
                if (folded) Assert(Equals(toggle.Content, "展开全部"), "wrong collapsed label");
            }
            Check(0, false);
            Phase1MainWindowFixture.SaveElement(view, output, "activity-body-ten.png");
            var ten = body.ActualHeight;
            Check(1, true);
            Assert(Math.Abs(clip.DesiredSize.Height - ten) <= 2, $"expected exactly ten lines: {clip.DesiredSize.Height} vs {ten}");
            var gallery = Descendants<AttachmentGallery>(view).Single(g => g.IsVisible);
            Assert(gallery.TranslatePoint(default, view).Y >= toggle.TranslatePoint(default, view).Y + toggle.ActualHeight - 1,
                "attachment clipped or covered by toggle");
            Phase1MainWindowFixture.SaveElement(view, output, "activity-body-collapsed.png");
            Assert(toggle.Focus(), "cannot focus disclosure");
            void Space()
            {
                foreach (var routed in new[] { Keyboard.KeyDownEvent, Keyboard.KeyUpEvent })
                    toggle.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(toggle),
                        Environment.TickCount, Key.Space) { RoutedEvent = routed });
                Drain();
            }
            Space();
            Assert(messages[1].IsBodyExpanded && Equals(toggle.Content, "收缩") && clip.DesiredSize.Height >= body.ActualHeight - 1
                && toggle.IsKeyboardFocused, "keyboard expansion lost content or focus");
            Phase1MainWindowFixture.SaveElement(view, output, "activity-body-expanded.png");
            InvokeButton((Button)view.FindName("PrevMessageButton"));
            Drain();
            Assert(!toggle.IsVisible && bubble.CurrentMessage == messages[0], "short history entry inherited toggle");
            InvokeButton((Button)view.FindName("NextMessageButton"));
            Drain();
            Assert(toggle.IsChecked == true && clip.DesiredSize.Height >= body.ActualHeight - 1, "history did not restore expansion");
            toggle.Focus();
            Space();
            Check(1, true);
            Check(2, false);
            window.Width = 420;
            Check(2, true);
            Phase1MainWindowFixture.SaveElement(view, output, "activity-body-wrap.png");
            window.Width = 960;
            Check(2, false);
            view.Resources["Size.ChatBody"] = 32d;
            view.Resources["Line.ChatBody"] = 48d;
            Check(2, true);
            view.Resources.Remove("Size.ChatBody");
            view.Resources.Remove("Line.ChatBody");
            Check(2, false);
            Check(3, true);
            Assert(body.Document.Blocks.Count > 100, "long Markdown has not finished rendering");
            Phase1MainWindowFixture.SaveElement(view, output, "activity-body-markdown.png");
            toggle.Focus();
            Space();
            Assert(clip.DesiredSize.Height >= body.ActualHeight - 1 && body.ActualHeight > window.Height,
                "expanded Markdown was clipped");
            Space();
            Check(3, true);
            Check(0, false);

            var ordinary = new MessageItemViewModel(friend, texts[1], now.AddMinutes(1))
                { MessageId = Guid.NewGuid(), Attachments = messages[1].Attachments };
            group.AppendTimeline(ordinary, ordinary.CreatedAt);
            var list = ((ChatHistoryHost)chat.FindName("MessageHistory")).ActiveList!;
            list.ScrollIntoView(ordinary);
            Drain();
            window.UpdateLayout();
            Drain();
            var row = (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(ordinary);
            var ordinaryBody = Descendants<SelectableMessage>(row).Single(item => item.Name == "BodyText");
            var ordinaryViewport = (StackPanel)ordinaryBody.Parent;
            var ordinaryToggle = Descendants<ToggleButton>(row).Single(item => item.Name == "BodyToggle");
            Assert(ordinaryToggle.IsVisible && Math.Abs(ordinaryViewport.MaxHeight - ten) <= 2
                && Descendants<AttachmentGallery>(row).Any(item => item.IsVisible),
                "ordinary message did not share the ten-line preview or clipped its attachment");
            var toggleProvider = (IToggleProvider)new ToggleButtonAutomationPeer(ordinaryToggle).GetPattern(PatternInterface.Toggle)!;
            toggleProvider.Toggle();
            Drain();
            Assert(ordinary.IsBodyExpanded && double.IsPositiveInfinity(ordinaryViewport.MaxHeight),
                "ordinary message did not expand its full body");
            toggleProvider.Toggle();
            Drain();
            Assert(!ordinary.IsBodyExpanded && Math.Abs(ordinaryViewport.MaxHeight - ten) <= 2,
                "ordinary message did not restore its preview height");

            var avatar = Descendants<Button>(row).Single(item => item.Name == "Avatar");
            var menu = avatar.ContextMenu!;
            menu.PlacementTarget = avatar;
            menu.IsOpen = true;
            Drain();
            var jump = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, Loc.T("Chat.Activity.JumpToBubble")));
            Assert(menu.Items.OfType<MenuItem>().All(item => item.Header is not TextBlock), "avatar menu still shows read-only session information");
            ((IInvokeProvider)new MenuItemAutomationPeer(jump).GetPattern(PatternInterface.Invoke)!).Invoke();
            menu.IsOpen = false;
            var jumpDeadline = Environment.TickCount64 + 3500;
            bool Highlighted() => list.ItemContainerGenerator.ContainerFromItem(bubble) is FrameworkElement container
                && AdornerLayer.GetAdornerLayer(list)?.GetAdorners(list)?.Any(adorner => adorner.GetType().Name == "LocationAdorner") == true
                && container.TranslatePoint(default, list).Y < list.ActualHeight;
            while (!Highlighted() && Environment.TickCount64 < jumpDeadline) { Drain(); Thread.Sleep(10); }
            Assert(Highlighted(), "avatar menu did not locate the member's activity bubble");
            Phase1MainWindowFixture.SaveElement(chat, output, "activity-avatar-location.png");
            Console.WriteLine("PASS: shared ten-line preview, wrapping, expansion, attachments, long Markdown and avatar navigation");
        }
        finally { window.Close(); Drain(); }
    }

    internal static void CheckActivityOnlySingleLineSummary(string? output)
    {
        var projectId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var friendId = Guid.NewGuid();
        var membership = Guid.NewGuid();
        var friend = new MemberViewModel("活动摘要助手", "developer", Colors.SeaGreen, Colors.Teal, Presence.Working, "", [])
            { AgentId = friendId, MembershipId = membership };
        var group = new GroupViewModel("活动气泡单行摘要", "合成数据", [Colors.SeaGreen], [friend], new Channel())
            { ProjectId = projectId };
        var root = new MessageItemViewModel(null, "请汇总当前任务进度并汇报最终结果。", now.AddSeconds(-30))
            { MessageId = Guid.NewGuid() };
        group.AppendTimeline(root, root.CreatedAt);

        var turn = Guid.NewGuid();
        var actionId = ReceiverKeys.ActionId(turn);
        var attr = new ActivityTurnAttribution(membership, friendId, actionId, turn, root.MessageId, root.MessageId);
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(projectId, Guid.Empty, [attr], [], [], []));

        var runtime = new ReceiverRuntime
        {
            ObservedAt = now,
            Model = new RuntimeModel { Id = "synthetic-model", Basis = ModelBasis.Effective },
            Context = new ReceiverRuntimeContext
            {
                UsedTokens = new CounterValue { Value = 48_000, Quality = MetricQuality.Reported, Source = "synthetic" },
                WindowTokens = new WindowValue { Value = 128_000, Quality = MetricQuality.Reported },
                Basis = ContextBasis.ExactWindow
            },
            OutputThroughput = new ReceiverOutputThroughput
            {
                SampleId = "syn-summary-1",
                TimingBasis = ReceiverTimingBases.TurnElapsed,
                Scope = ReceiverThroughputScopes.Turn,
                TokenBasis = ReceiverTokenBases.VisibleOutput,
                OutputTokens = new CounterValue { Value = 620, Quality = MetricQuality.Estimated, Source = "synthetic" },
                ElapsedMs = new CounterValue { Value = 10_000, Quality = MetricQuality.Estimated, Source = "synthetic" }
            }
        };
        friend.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = actionId, StartedAt = now.AddSeconds(-20) },
            Runtime = runtime,
            ReportedAt = now,
            ExpiresAt = now.AddMinutes(5)
        }, true, now));
        group.Thinking.Update([friend]);

        var owner = new WorkOwner(friendId, friend.Name, friend.Initial, friend.StartColor, friend.EndColor, friend.AvatarImage, IsCurrent: true);
        var owners = new Dictionary<Guid, WorkOwner> { [friendId] = owner };
        var planEntries = new[]
        {
            new ReceiverWorkPlanEntry { Id = "p1", Text = "核对活动摘要单行截断", Status = ReceiverWorkPlanStatuses.InProgress, StartedAt = now.AddSeconds(-20) },
            new ReceiverWorkPlanEntry { Id = "p2", Text = "核对公开消息正文恢复", Status = ReceiverWorkPlanStatuses.Pending }
        };

        var revision = 0;
        void ApplyActivity(string title, string kind = ReceiverWorkItemKinds.Read, string? command = null, bool hasActivity = true)
        {
            revision++;
            var item = new ReceiverWorkItem
            {
                Id = "act-item-1",
                Kind = kind,
                Title = title,
                Command = command,
                Status = ReceiverWorkItemStatuses.Running,
                StartedAt = now.AddSeconds(-15)
            };
            group.Work.Apply(
                new ReceiverWorkListView
                {
                    ProjectId = projectId,
                    Items =
                    [
                        new ReceiverWorkView
                        {
                            AgentId = friendId,
                            AgentName = friend.Name,
                            MembershipId = membership,
                            SessionKey = "sess-summary-1",
                            Revision = revision,
                            ReceivedAt = now.AddSeconds(revision),
                            Current = true,
                            Snapshot = new ReceiverWorkSnapshot
                            {
                                UpdatedAt = now.AddSeconds(revision),
                                Files = [],
                                Plan = hasActivity ? planEntries : [],
                                Steps = hasActivity ? [new ReceiverWorkStep { PlanEntryId = "p1", Items = [item] }] : []
                            }
                        }
                    ]
                },
                owners);
            group.RefreshChatStream();
        }

        const string shortSummary = "读取项目结构";
        var longSummary = "合成长活动文本：" + string.Concat(Enumerable.Repeat("正在检查无公开消息时活动气泡单行摘要在宽窗与窄窗下的截断表现以及高度稳定性/Hub/client/Views/Chat/FriendActivityBubbleView.xaml ", 5));
        var multiLineSummary = "第一行合成活动：扫描工作区\r\n第二行合成活动：校验 FriendActivityBubbleView.xaml 单行约束\n第三行合成活动：" + string.Concat(Enumerable.Repeat("持续更新摘要内容也不应引起气泡高度跳动 ", 6));
        const string shortSummary2 = "整理验证结果";

        ApplyActivity(shortSummary);
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window
        {
            Width = 1280,
            Height = 760,
            Content = chat,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = "HarnessHub synthetic activity-only summary"
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        try
        {
            Drain();
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));

            var bubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == friendId);
            var view = Descendants<FriendActivityBubbleView>(chat).Single(v => ReferenceEquals(v.DataContext, bubble));
            var surface = (Border)view.FindName("BubbleSurface");
            var bodyArea = (StackPanel)view.FindName("MessageBodyArea");
            var summary = (TextBlock)view.FindName("LiveOnlyBodyText");
            var body = (SelectableMessage)view.FindName("BodyText");
            var bubbleColumn = (FrameworkElement)surface.Parent;
            var widths = new Dictionary<double, double>();

            double MeasureNaturalWidth(TextBlock textBlock)
            {
                var dpi = VisualTreeHelper.GetDpi(textBlock);
                var formatted = new FormattedText(
                    textBlock.Text ?? string.Empty,
                    System.Globalization.CultureInfo.CurrentUICulture,
                    textBlock.FlowDirection,
                    new Typeface(textBlock.FontFamily, textBlock.FontStyle, textBlock.FontWeight, textBlock.FontStretch),
                    textBlock.FontSize,
                    Brushes.Black,
                    dpi.PixelsPerDip);
                return formatted.WidthIncludingTrailingWhitespace;
            }

            void Settle()
            {
                Drain();
                window.UpdateLayout();
                Drain();
                if (surface.IsVisible)
                {
                    widths.TryAdd(window.Width, surface.ActualWidth);
                    Assert(surface.ActualWidth > 0 && Math.Abs(surface.ActualWidth - bubbleColumn.ActualWidth) <= 1
                        && Math.Abs(surface.ActualWidth - widths[window.Width]) <= 1,
                        $"activity width changed at {window.Width}: initial={widths[window.Width]}, current={surface.ActualWidth}, column={bubbleColumn.ActualWidth}");
                }
            }

            Settle();
            Assert(!bubble.HasCurrentContent && summary.IsVisible && !body.IsVisible,
                "activity-only bubble did not show its summary fallback before a public message");
            Assert(summary.TextWrapping == TextWrapping.NoWrap && summary.TextTrimming == TextTrimming.CharacterEllipsis,
                $"activity summary must be single-line truncated (wrapping={summary.TextWrapping}, trimming={summary.TextTrimming})");
            Assert(summary.Text == shortSummary, $"initial activity summary mismatch: '{summary.Text}'");

            var wideSummaryHeight = summary.ActualHeight;
            var wideBubbleHeight = surface.ActualHeight;
            var wideViewHeight = view.ActualHeight;
            ApplyActivity("Synthetic thought", ReceiverWorkItemKinds.Thought);
            Settle();
            Assert(!bubble.HasTools, "thought unexpectedly counted as a tool");
            ApplyActivity("Synthetic command", ReceiverWorkItemKinds.Command, longSummary);
            Settle();
            Assert(bubble.RealToolCount == 1, "command did not restore the tool count badge");
            ApplyActivity(shortSummary);
            Settle();
            Assert(Math.Abs(wideSummaryHeight - 21.0) <= 0.5,
                $"wide single-line summary height drifted from 21 DIP: {wideSummaryHeight:F2}");

            // 宽窗下连续更新短/长/多行/短活动：活动仍显示、长文截断且气泡高度全程不变。
            ApplyActivity(longSummary);
            Settle();
            var wideLongNatural = MeasureNaturalWidth(summary);
            var wideLongWidth = summary.ActualWidth;
            Assert(summary.IsVisible && summary.Text.StartsWith("合成长活动文本：", StringComparison.Ordinal),
                "wide window hid or lost the live activity summary");
            Assert(wideLongNatural > wideLongWidth + 100 && wideLongWidth <= bodyArea.ActualWidth + 0.5
                   && surface.ActualWidth <= bubbleColumn.ActualWidth + 0.5,
                $"wide long activity did not truncate within bubble bounds (natural={wideLongNatural:F1}, summaryW={wideLongWidth:F1}, areaW={bodyArea.ActualWidth:F1}, surfaceW={surface.ActualWidth:F1}, colW={bubbleColumn.ActualWidth:F1})");
            Assert(Math.Abs(summary.ActualHeight - wideSummaryHeight) <= 0.5
                   && Math.Abs(surface.ActualHeight - wideBubbleHeight) <= 0.5
                   && Math.Abs(view.ActualHeight - wideViewHeight) <= 0.5,
                $"wide long activity changed bubble height (summary {wideSummaryHeight:F2}->{summary.ActualHeight:F2}, surface {wideBubbleHeight:F2}->{surface.ActualHeight:F2}, view {wideViewHeight:F2}->{view.ActualHeight:F2})");
            Phase1MainWindowFixture.SaveElement(view, output, "activity-summary-wide-long.png");

            ApplyActivity(multiLineSummary);
            Settle();
            Assert(!summary.Text.Contains('\r') && !summary.Text.Contains('\n')
                   && summary.Text.Contains("第一行合成活动", StringComparison.Ordinal)
                   && summary.Text.Contains("第二行合成活动", StringComparison.Ordinal),
                $"multi-line activity was not flattened to a single line: '{summary.Text}'");
            Assert(Math.Abs(summary.ActualHeight - wideSummaryHeight) <= 0.5
                   && Math.Abs(surface.ActualHeight - wideBubbleHeight) <= 0.5
                   && Math.Abs(view.ActualHeight - wideViewHeight) <= 0.5,
                $"wide multi-line activity changed bubble height (summary {wideSummaryHeight:F2}->{summary.ActualHeight:F2}, surface {wideBubbleHeight:F2}->{surface.ActualHeight:F2}, view {wideViewHeight:F2}->{view.ActualHeight:F2})");

            ApplyActivity(shortSummary2);
            Settle();
            Assert(summary.Text == shortSummary2
                   && Math.Abs(summary.ActualHeight - wideSummaryHeight) <= 0.5
                   && Math.Abs(surface.ActualHeight - wideBubbleHeight) <= 0.5
                   && Math.Abs(view.ActualHeight - wideViewHeight) <= 0.5,
                $"wide short activity update changed bubble height (surface {wideBubbleHeight:F2}->{surface.ActualHeight:F2})");

            // 空白活动文本退回默认单行提示，也不引起高度变化。
            ApplyActivity("   \r\n\t  ", hasActivity: false);
            Settle();
            Assert(!summary.IsVisible && !bodyArea.IsVisible && surface.ActualHeight < wideBubbleHeight,
                "an empty round kept its content row visible");

            // 窄窗（420 DIP）下同样核对单行截断与更新不改高度。
            window.Width = 420;
            ApplyActivity(shortSummary);
            Settle();
            var narrowSummaryHeight = summary.ActualHeight;
            var narrowBubbleHeight = surface.ActualHeight;
            var narrowViewHeight = view.ActualHeight;
            Assert(widths[420] < widths[1280], "activity width did not follow the narrow message column");
            Assert(Math.Abs(narrowSummaryHeight - wideSummaryHeight) <= 0.5,
                $"narrow single-line summary height differed from wide: {narrowSummaryHeight:F2} vs {wideSummaryHeight:F2}");

            ApplyActivity(longSummary);
            Settle();
            var narrowLongNatural = MeasureNaturalWidth(summary);
            var narrowLongWidth = summary.ActualWidth;
            Assert(summary.IsVisible && summary.Text.StartsWith("合成长活动文本：", StringComparison.Ordinal),
                "narrow window hid or lost the live activity summary");
            Assert(narrowLongWidth < wideLongWidth - 200
                   && narrowLongNatural > narrowLongWidth + 100
                   && narrowLongWidth <= bodyArea.ActualWidth + 0.5
                   && surface.ActualWidth <= bubbleColumn.ActualWidth + 0.5
                   && surface.ActualWidth <= chat.ChatColumnWidth + 0.5,
                $"narrow long activity did not truncate tighter within narrow bounds (wideW={wideLongWidth:F1}, narrowW={narrowLongWidth:F1}, natural={narrowLongNatural:F1}, surfaceW={surface.ActualWidth:F1}, colW={chat.ChatColumnWidth:F1})");
            Assert(Math.Abs(summary.ActualHeight - narrowSummaryHeight) <= 0.5
                   && Math.Abs(surface.ActualHeight - narrowBubbleHeight) <= 0.5
                   && Math.Abs(view.ActualHeight - narrowViewHeight) <= 0.5,
                $"narrow long activity changed bubble height (summary {narrowSummaryHeight:F2}->{summary.ActualHeight:F2}, surface {narrowBubbleHeight:F2}->{surface.ActualHeight:F2}, view {narrowViewHeight:F2}->{view.ActualHeight:F2})");
            Phase1MainWindowFixture.SaveElement(view, output, "activity-summary-narrow-long.png");

            ApplyActivity(multiLineSummary);
            Settle();
            Assert(!summary.Text.Contains('\r') && !summary.Text.Contains('\n')
                   && Math.Abs(summary.ActualHeight - narrowSummaryHeight) <= 0.5
                   && Math.Abs(surface.ActualHeight - narrowBubbleHeight) <= 0.5
                   && Math.Abs(view.ActualHeight - narrowViewHeight) <= 0.5,
                $"narrow multi-line activity changed bubble height (surface {narrowBubbleHeight:F2}->{surface.ActualHeight:F2})");

            ApplyActivity(shortSummary2);
            Settle();
            Assert(summary.Text == shortSummary2
                   && Math.Abs(summary.ActualHeight - narrowSummaryHeight) <= 0.5
                   && Math.Abs(surface.ActualHeight - narrowBubbleHeight) <= 0.5
                   && Math.Abs(view.ActualHeight - narrowViewHeight) <= 0.5,
                $"narrow short activity update changed bubble height (surface {narrowBubbleHeight:F2}->{surface.ActualHeight:F2})");

            // The current live round uses its last message while replies are folded.
            const string publicReplyBody =
                "第一段公开正文：无公开消息时的活动摘要已经固定为单行截断。\n\n"
                + "第二段公开正文：同一好友随后发出公开消息后，这里应恢复完整多行正文排版，不再被单行省略号截断。\n\n"
                + "第三段公开正文：同时在窄窗与宽窗中都可以正常换行阅读。";
            var publicReply = new MessageItemViewModel(friend, publicReplyBody, now.AddSeconds(30))
                { MessageId = Guid.NewGuid(), ParentMessageId = root.MessageId, ReplyToMessageId = root.MessageId };
            var thread = new ThreadViewModel(root, group.Name, new Channel(), _ => []) { IsLoading = false };
            thread.Append(publicReply);
            root.ReplyCount = 1;
            group.Thread = thread;
            root.IsThreadFolded = true;
            group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(
                projectId, Guid.Empty, [attr], [new ActivityMessageAttribution(publicReply.MessageId!.Value, attr)], [], []));
            group.RefreshChatStream();

            Settle();
            var liveView = Descendants<FriendActivityBubbleView>(chat).Single(item => item.DataContext == bubble);
            var liveSummary = (TextBlock)liveView.FindName("LiveOnlyBodyText");
            Assert(!group.ChatItems.Contains(publicReply) && bubble.CurrentEntry is null && !liveSummary.IsVisible
                && bubble.CurrentMessage == publicReply && ((SelectableMessage)liveView.FindName("BodyText")).IsVisible
                && bubble.HistoryEntries.Single().Message == publicReply && bubble.ShowsHistoryNavigation,
                "the folded activity did not prefer its latest public message over the live update");
            group.ChatStream.ExpandForNavigation(publicReply.MessageId.Value);
            var list = ((ChatHistoryHost)chat.FindName("MessageHistory")).ActiveList!;
            list.ScrollIntoView(publicReply);
            Settle();
            body = Descendants<SelectableMessage>(list).Single(item => item.Name == "BodyText"
                && ReferenceEquals(item.DataContext, publicReply));

            void WaitBodyReady()
            {
                Settle();
                var deadline = Environment.TickCount64 + 10000;
                while (RichText.GetIsPreparing(body) && Environment.TickCount64 < deadline)
                {
                    Drain();
                    Thread.Sleep(10);
                }
                Settle();
            }

            WaitBodyReady();
            var renderedNarrow = new System.Windows.Documents.TextRange(body.Document.ContentStart, body.Document.ContentEnd).Text;
            Assert(!bubble.HasCurrentMessage && group.ChatItems.Contains(publicReply)
                   && body.IsVisible && body.ActualHeight > narrowSummaryHeight * 2.5
                   && renderedNarrow.Contains("第一段公开正文", StringComparison.Ordinal)
                   && renderedNarrow.Contains("第三段公开正文", StringComparison.Ordinal),
                $"public message did not render normally in narrow window (summaryVis={summary.Visibility}, bodyVis={body.IsVisible}, bodyH={body.ActualHeight:F1}, surfaceH={surface.ActualHeight:F1})");
            Phase1MainWindowFixture.SaveElement(chat, output, "activity-summary-narrow-message.png");

            // 发出公开消息后继续更新活动，正文保持可见、摘要不重新抢占。
            ApplyActivity(longSummary);
            WaitBodyReady();
            Assert(!bubble.HasCurrentMessage && body.IsVisible && ReferenceEquals(body.DataContext, publicReply),
                "subsequent activity update hid or replaced the public message body");

            window.Width = 1280;
            WaitBodyReady();
            var renderedWide = new System.Windows.Documents.TextRange(body.Document.ContentStart, body.Document.ContentEnd).Text;
            Assert(!bubble.HasCurrentMessage && body.IsVisible && body.ActualHeight > wideSummaryHeight * 2.0
                   && renderedWide.Contains("第一段公开正文", StringComparison.Ordinal)
                   && renderedWide.Contains("第三段公开正文", StringComparison.Ordinal),
                $"public message did not render normally in wide window (bodyH={body.ActualHeight:F1})");
            Phase1MainWindowFixture.SaveElement(chat, output, "activity-summary-wide-message.png");

            var finished = new FriendActivityBubbleViewModel(group, friend, ActivityBarViewModel.MemberKey(friend));
            TimelineActivityView Activity(long sequence, string kind, string title) => new()
            {
                Sequence = sequence, ActivityId = $"summary-{sequence}", AgentId = friendId, MembershipId = membership,
                BranchId = Guid.Empty, SessionKey = "summary", Kind = kind, Subtype = kind, Summary = title,
                Status = "completed", StartedAt = now.AddSeconds(sequence), ObservedAt = now, TimeSource = "hub_observed"
            };
            finished.UpdateState([], [], [], null, null, [], historical: true, new Dictionary<Guid, MessageItemViewModel>(),
                attributedActivities: [Activity(1, "tool", "first activity"), Activity(2, "plan", "last activity"), Activity(3, "thought", "hidden thought")]);
            Assert(finished.ShowsBodyArea && finished.EmptyBodyFallbackText == "last activity",
                "finished activity did not pick the last public activity when it had no message");
            finished.UpdateState([], [], [], null, null, [], historical: true, new Dictionary<Guid, MessageItemViewModel>(),
                attributedActivities: [Activity(1, "tool", "first activity"), Activity(2, "tool", "") with { Subtype = "read" }]);
            Assert(finished.EmptyBodyFallbackText == Loc.T("Chat.List.Tool.read"),
                "a recent activity without a summary lost its own type label");
            finished.Detach();

            Console.WriteLine($"PASS: fixed activity frame (wide={widths[1280]:F1}, narrow={widths[420]:F1}), single-line truncation and full reply body");
        }
        finally
        {
            window.Close();
            Drain();
        }
    }

    private static void CheckHistoryPagingNewArrivalsAndPriorityPending(string? output)
    {
        var projectId = Guid.NewGuid();
        var now = DateTimeOffset.Now.AddMinutes(-15);
        var friendId = Guid.NewGuid();
        var friendMem = Guid.NewGuid();
        var p1Event = Guid.NewGuid();
        var p1Action = ReceiverKeys.ActionId(p1Event);
        var friend = new MemberViewModel("架构 · 青鸾", "architect", Color.FromRgb(0x2E, 0x7D, 0x5B), Color.FromRgb(0x1F, 0x62, 0x45), Presence.Working, "", [])
        { AgentId = friendId, MembershipId = friendMem };
        var group = new GroupViewModel("气泡内历史导航与优先审批验证", "合成数据", [Colors.SeaGreen], [friend], new Channel());
        group.SetUserCallName("Exia");

        var rootId = Guid.NewGuid();
        var root = new MessageItemViewModel(null, "请分步汇报重构方案并确认高风险步骤。", now) { MessageId = rootId };
        group.AppendTimeline(root, now);

        var p1Attr = new ActivityTurnAttribution(friendMem, friendId, p1Action, p1Event, rootId, rootId);
        // Distinct marker categories: #1 replies-to-me ("reply"), #2 normal, #3 settled attributed card ("card"), #4 @Exia ("mention").
        var m1 = new MessageItemViewModel(friend, "第 1 条：直接回复你的架构边界确认。", now.AddMinutes(1)) { MessageId = Guid.NewGuid(), ReplyToMessageId = rootId };
        var m2 = new MessageItemViewModel(friend, "第 2 条：已整理接口兼容清单。", now.AddMinutes(2)) { MessageId = Guid.NewGuid() };
        var settledCardId = Guid.NewGuid();
        var settledCardMsgId = Guid.NewGuid();
        var settledCard = new InteractionCardViewModel(settledCardId, settledCardMsgId, friend, "已确认：保留旧版 wire 兼容开关", now.AddMinutes(2).AddSeconds(30), (_, _) => Task.CompletedTask);
        settledCard.Apply(new InteractionView
        {
            InteractionId = settledCardId, ProjectId = projectId, MessageId = settledCardMsgId,
            RequesterAgentId = friendId, RequesterConnectorId = Guid.NewGuid(),
            Kind = InteractionKinds.Confirm, Title = "已确认：保留旧版 wire 兼容开关",
            Body = "不改变既有业务 JSON，新字段按 opt-in 暴露。", Options = [], AllowText = false,
            State = InteractionStates.Answered, DeliveryState = InteractionDeliveryStates.Applied,
            Response = new InteractionResponseView { Decision = InteractionDecisions.Confirm, OptionIds = [], AnsweredBy = "local_user", AnsweredAt = now.AddMinutes(2).AddSeconds(40) },
            Version = 2, CreatedAt = now.AddMinutes(2).AddSeconds(30), ExpiresAt = now.AddHours(1)
        });
        var m3 = new MessageItemViewModel(friend, "@Exia 第 3 条：等待你确认两项操作后继续。", now.AddMinutes(3)) { MessageId = Guid.NewGuid() };

        var msgAttrs = new List<ActivityMessageAttribution>();
        foreach (var m in new[] { m1, m2, m3 })
        {
            group.AppendTimeline(m, m.CreatedAt);
            msgAttrs.Add(new(m.MessageId!.Value, p1Attr));
        }
        group.InsertTimelineChronologically(settledCard, settledCard.CreatedAt);
        msgAttrs.Add(new(settledCardMsgId, p1Attr));
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(projectId, Guid.Empty, [p1Attr], msgAttrs, [], []));

        var submitCount = 0;
        var card1Id = Guid.NewGuid();
        var card1MsgId = Guid.NewGuid();
        var card1 = new InteractionCardViewModel(card1Id, card1MsgId, friend, "确认执行数据库索引迁移", now.AddMinutes(3).AddSeconds(5), (c, req) =>
        {
            submitCount++;
            c.Apply(new InteractionView
            {
                InteractionId = card1Id, ProjectId = projectId, MessageId = card1MsgId,
                RequesterAgentId = friendId, RequesterConnectorId = Guid.NewGuid(),
                Kind = InteractionKinds.Confirm, Title = "确认执行数据库索引迁移", Options = [], AllowText = false,
                State = InteractionStates.Answered, Version = 2, CreatedAt = now.AddMinutes(3).AddSeconds(5), ExpiresAt = now.AddHours(1)
            });
            return Task.CompletedTask;
        });
        card1.Apply(new InteractionView
        {
            InteractionId = card1Id, ProjectId = projectId, MessageId = card1MsgId,
            RequesterAgentId = friendId, RequesterConnectorId = Guid.NewGuid(),
            Kind = InteractionKinds.Confirm, Title = "确认执行数据库索引迁移", Options = [], AllowText = false,
            State = InteractionStates.Pending, Version = 1, CreatedAt = now.AddMinutes(3).AddSeconds(5), ExpiresAt = now.AddHours(1)
        });

        var card2Id = Guid.NewGuid();
        var card2MsgId = Guid.NewGuid();
        var card2 = new InteractionCardViewModel(card2Id, card2MsgId, friend, "确认清理过期临时缓存", now.AddMinutes(3).AddSeconds(10), (_, _) => Task.CompletedTask);
        card2.Apply(new InteractionView
        {
            InteractionId = card2Id, ProjectId = projectId, MessageId = card2MsgId,
            RequesterAgentId = friendId, RequesterConnectorId = Guid.NewGuid(),
            Kind = InteractionKinds.Confirm, Title = "确认清理过期临时缓存", Options = [], AllowText = false,
            State = InteractionStates.Pending, Version = 1, CreatedAt = now.AddMinutes(3).AddSeconds(10), ExpiresAt = now.AddHours(1)
        });

        group.InsertTimelineChronologically(card1, card1.CreatedAt);
        group.InsertTimelineChronologically(card2, card2.CreatedAt);
        group.RefreshChatStream();

        var bubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single();
        Assert(bubble.TotalEntryCount == 4 && bubble.ShowsHistoryNavigation
            && ReferenceEquals(bubble.CurrentMessage, m3) && bubble.IsViewingLatest,
            $"bubble did not start on latest entry 4/4 (count={bubble.TotalEntryCount})");
        Assert(bubble.HistoryEntries[0].MarkerKind == "reply" && bubble.HistoryEntries[0].InvolvesMe
            && bubble.HistoryEntries[1].MarkerKind == "normal" && !bubble.HistoryEntries[1].InvolvesMe
            && bubble.HistoryEntries[2].MarkerKind == "card" && bubble.HistoryEntries[2].IsCard
            && bubble.HistoryEntries[3].MarkerKind == "mention" && bubble.HistoryEntries[3].InvolvesMe && bubble.HistoryEntries[3].IsSelected,
            $"in-bubble marker categories mismatch: [{string.Join(",", bubble.HistoryEntries.Select(e => e.MarkerKind))}]");
        Assert(bubble.PendingCount == 2 && bubble.HasMultiplePending && ReferenceEquals(bubble.ActivePendingInteraction, card1),
            "multi-pending state not initialized correctly");

        // Arbitrary-index jump directly to #1 (reply-to-me) and #3 (settled card) without stepping one by one!
        bubble.HistoryEntries[0].SelectCommand.Execute(null);
        Assert(ReferenceEquals(bubble.CurrentMessage, m1) && bubble.CurrentRepliesToMe && bubble.IsBrowsingHistory && bubble.HistoryPositionText == "1 / 4",
            "arbitrary jump to #1 (reply-to-me) failed");
        Assert(bubble.HasPendingInteractions && ReferenceEquals(bubble.ActivePendingInteraction, card1),
            "browsing history swallowed pending approval card");

        bubble.HistoryEntries[2].SelectCommand.Execute(null);
        Assert(bubble.HasCurrentHistoryCard && ReferenceEquals(bubble.CurrentHistoryCard, settledCard) && !bubble.HasCurrentMessage,
            "arbitrary jump to #3 (settled attributed card) did not render card entry");

        Assert(bubble.BuildListNavigationTarget().InteractionId == settledCard.InteractionId,
            "pending card stole list navigation from the displayed card");
        bubble.NextPendingCommand.Execute(null);
        Assert(ReferenceEquals(bubble.ActivePendingInteraction, card2) && bubble.PendingCounterText == "待确认 2 / 2",
            "NextPendingCommand did not switch to card 2/2");
        bubble.PreviousPendingCommand.Execute(null);
        Assert(ReferenceEquals(bubble.ActivePendingInteraction, card1), "PreviousPendingCommand did not switch back to card 1/2");

        // Jump to #2, then arrive m4 -> stays pinned on #2 with "有 1 条新消息 · 返回最新"!
        bubble.HistoryEntries[1].SelectCommand.Execute(null);
        var m4 = new MessageItemViewModel(friend, "第 4 条：补充了回滚脚本说明。", now.AddMinutes(4)) { MessageId = Guid.NewGuid() };
        group.AppendTimeline(m4, m4.CreatedAt);
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(projectId, Guid.Empty, [], [new(m4.MessageId!.Value, p1Attr)], [], []));
        group.RefreshChatStream();

        Assert(ReferenceEquals(bubble.CurrentMessage, m2) && bubble.IsBrowsingHistory,
            "new arrival forcibly jumped reader away from older message m2");
        Assert(bubble.NewMessagesWhileBrowsing == 1 && bubble.HasNewMessagesWhileBrowsing
            && bubble.NewMessagesBannerText == "有 1 条新消息 · 返回最新",
            $"unexpected new-messages banner: '{bubble.NewMessagesBannerText}'");

        bubble.JumpToLatestCommand.Execute(null);
        Assert(ReferenceEquals(bubble.CurrentMessage, m4) && bubble.IsViewingLatest && !bubble.HasNewMessagesWhileBrowsing,
            "JumpToLatestCommand did not restore latest message");

        card1.ConfirmCommand.Execute(null);
        Drain();
        Assert(submitCount == 1 && !card1.IsPending && bubble.PendingCount == 1 && ReferenceEquals(bubble.ActivePendingInteraction, card2),
            "settling card 1 did not submit once and transition cleanly");
        Assert(group.ChatItems.Contains(card1) && !group.ChatItems.Contains(card2),
            "settled unattributed card 1 must move into chronological timeline while pending card 2 stays in bubble");

        // All eight history markers remain directly clickable above the body.
        var extraAttrs = new List<ActivityMessageAttribution>();
        for (var i = 5; i <= 7; i++)
        {
            var body = i == 6
                ? $"@Exia 第 {i} 条：性能基线已复核，准备进入打包验证。"
                : $"第 {i} 条：归档阶段校验日志与产物清单。";
            var extra = new MessageItemViewModel(friend, body, now.AddMinutes(i)) { MessageId = Guid.NewGuid() };
            group.AppendTimeline(extra, extra.CreatedAt);
            extraAttrs.Add(new(extra.MessageId!.Value, p1Attr));
        }
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(projectId, Guid.Empty, [], extraAttrs, [], []));
        group.RefreshChatStream();

        Assert(bubble.TotalEntryCount == 8 && bubble.ShowsHistoryNavigation,
            $"8 history items should remain directly navigable via history markers (count={bubble.TotalEntryCount})");

        var segDir = Path.Combine(Path.GetTempPath(), $"phase1-seg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(segDir);
        try
        {
            var segModel = CreateShellModel(segDir);
            segModel.Groups.Add(group);
            segModel.SelectedGroup = group;
            segModel.Settings.IsMaterialEnabled = false;
            segModel.Settings.IsReducedMotion = true;
            segModel.Settings.Theme = ThemeChoice.Light;
            segModel.IsRailExpanded = true;

            var window = new MainWindow(segModel) { ShowActivated = false, ShowInTaskbar = false, Width = 1400, Height = 920 };
            window.Show();
            try
            {
                Drain();
                var chat = (ChatView)window.FindName("ChatView");
                ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
                Drain();

                var bubbleView = Descendants<FriendActivityBubbleView>(chat).Single(v => ReferenceEquals(v.DataContext, bubble));
                Assert(bubbleView.FindName("InBubbleHistoryBar") is null && bubbleView.FindName("HistoryJumpButton") is null
                    && bubbleView.FindName("ToggleDetailsButton") is null,
                    "retired numbered history bar or generic expand-details button still exists in FriendActivityBubbleView");

                var prevBtn = (Button)bubbleView.FindName("PrevMessageButton");
                var nextBtn = (Button)bubbleView.FindName("NextMessageButton");
                var bodyArea = (FrameworkElement)bubbleView.FindName("MessageBodyArea");
                var segmentsBar = (ItemsControl)bubbleView.FindName("HistorySegmentsBar");
                Assert(prevBtn.IsVisible && nextBtn.IsVisible && segmentsBar.IsVisible,
                    "missing history navigation");

                var prevX = prevBtn.TranslatePoint(new Point(0, 0), bubbleView).X;
                var nav = (Grid)bubbleView.FindName("HistoryNavigation");
                var surface = (Border)bubbleView.FindName("BubbleSurface");
                var nextX = nextBtn.TranslatePoint(new Point(0, 0), bubbleView).X;
                var segY = segmentsBar.TranslatePoint(new Point(0, 0), bubbleView).Y;
                var bodyTopY = bodyArea.TranslatePoint(new Point(0, 0), bubbleView).Y;
                Assert(prevX < nextX && segY + segmentsBar.ActualHeight <= bodyTopY
                    && Math.Abs(nav.TranslatePoint(new Point(nav.ActualWidth / 2, 0), surface).X - surface.ActualWidth / 2) < 2
                    && bubbleView.FindName("BackToLatestButton") is null,
                    "history navigation was not centered above the body");

                var segmentButtons = Descendants<Button>(segmentsBar).ToList();
                Assert(segmentButtons.Count == 8, $"expected 8 clickable history markers, got {segmentButtons.Count}");

                foreach (var target in segmentButtons)
                {
                    var center = target.TranslatePoint(new Point(target.ActualWidth / 2, target.ActualHeight / 2), bubbleView);
                    Assert(target.ActualWidth >= 20 && target.ActualHeight >= 20
                        && bubbleView.InputHitTest(center) is DependencyObject hit && target.IsAncestorOf(hit),
                        "history target obscured or too small");
                }
                Assert(segmentButtons[1].Focus() && segmentButtons[1].IsKeyboardFocused,
                    "history button did not receive keyboard focus");
                group.RefreshChatStream();
                Drain();
                Assert(segmentButtons[1].IsKeyboardFocused, "work refresh dropped history focus");
                // Click segment #2 directly via real WPF UIA Invoke (executes Button.Command)!
                InvokeButton(segmentButtons[1]);
                Drain();
                Assert(ReferenceEquals(bubble.CurrentMessage, m2) && bubble.HistoryPositionText == "2 / 8"
                    && bubble.HistoryEntries[1].IsSelected && !bubble.HistoryEntries[7].IsSelected,
                    "clicking history marker #2 directly did not jump to m2");

                if (output is not null)
                    Phase1MainWindowFixture.SaveElement(window, output, "phase1-chat-history-markers.png");

                // Make the marker strip overflow without introducing another vertical scroller.
                var longBody = "@Exia 下面是逐项验证记录。\n\n" + string.Join("\n\n", Enumerable.Range(1, 25).Select(i =>
                    $"{i:00}　{new[] { "对照主线和分支的消息顺序，确认同一条回复只出现一次。", "切换到深色主题并缩窄阅读列，检查操作区与正文的间距。", "打开历史卡片后切到列表，核对目标与回复来源。", "检查长消息首行和最后一段，确认没有遗漏附件或引用。" }[i % 4]}"));
                var additions = new List<ActivityMessageAttribution>();
                for (var i = 0; i < 42; i++)
                {
                    var message = new MessageItemViewModel(friend, i == 2 ? longBody : (i % 4 == 0 ? "@Exia " : "") + $"验证记录 {i + 1}",
                        now.AddMinutes(8).AddSeconds(i)) { MessageId = Guid.NewGuid() };
                    group.AppendTimeline(message, message.CreatedAt);
                    additions.Add(new(message.MessageId.Value, p1Attr));
                }
                group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(projectId, Guid.Empty, [], additions, [], []));
                group.RefreshChatStream();
                window.Width = 906;
                segModel.IsRailExpanded = false;
                Drain();
                var history = (ChatHistoryHost)chat.FindName("MessageHistory");
                history.ActiveList!.ScrollIntoView(bubble);
                Drain();
                bubbleView = Descendants<FriendActivityBubbleView>(chat).Single(v => v.DataContext == bubble);
                segmentsBar = (ItemsControl)bubbleView.FindName("HistorySegmentsBar");
                segmentButtons = Descendants<Button>(segmentsBar).ToList();
                var viewport = (ScrollViewer)bubbleView.FindName("HistoryViewport");
                var latest = (Button)bubbleView.FindName("LatestMessageButton");
                Assert(latest.Content is HubIcon { Kind: "JumpToEnd" } && latest.ToolTip is string { Length: > 0 }
                    && Equals(latest.ToolTip, System.Windows.Automation.AutomationProperties.GetName(latest)),
                    "jump to current activity lost its icon or accessible hint");
                var scrollBar = Descendants<ScrollBar>(viewport).Single(b => b.Orientation == Orientation.Horizontal);
                Assert(segmentButtons.Count == 50 && viewport.ScrollableWidth > 0 && scrollBar.IsVisible && latest.IsVisible
                    && scrollBar.TranslatePoint(default, viewport).Y >= segmentsBar.ActualHeight - 1, "marker overflow or scrollbar layout");
                void CheckSelected(int index)
                {
                    var marker = segmentButtons[index];
                    var left = marker.TranslatePoint(default, viewport).X;
                    Assert(bubble.SelectedIndex == index && left >= -1 && left + marker.ActualWidth <= viewport.ViewportWidth + 1,
                        $"selected marker {index} not in view: selected={bubble.SelectedIndex}, left={left}, width={viewport.ViewportWidth}");
                }
                void KeyJump(Button source, Key key, int index)
                {
                    source.Focus();
                    source.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(source)!, 0, key)
                        { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                    Drain();
                    CheckSelected(index);
                    Assert(segmentButtons[index].IsKeyboardFocused, "keyboard focus did not follow marker selection");
                }
                InvokeButton(latest);
                Drain();
                CheckSelected(49);
                KeyJump(segmentButtons[49], Key.Home, 0);
                KeyJump(segmentButtons[0], Key.End, 49);
                KeyJump(segmentButtons[49], Key.Home, 0);
                InvokeButton((Button)bubbleView.FindName("NextMessageButton"));
                Drain();
                CheckSelected(1);
                InvokeButton((Button)bubbleView.FindName("PrevMessageButton"));
                Drain();
                CheckSelected(0);
                var longMarker = segmentButtons[10];
                Assert(longMarker.Focus(), "cannot focus long message marker");
                InvokeButton(longMarker);
                Drain();
                CheckSelected(10);
                var y = viewport.TranslatePoint(default, history).Y;
                Assert(bubble.CurrentMessage?.MessageId == additions[2].MessageId && y >= -1 && y + viewport.ActualHeight <= history.ActualHeight,
                    $"long message jump lost navigation: y={y}, viewport={history.ActualHeight}");
                var disclosure = (ToggleButton)bubbleView.FindName("BodyToggle");
                Assert(disclosure.IsVisible && disclosure.IsChecked == false, "long history message did not collapse");
                disclosure.IsChecked = true;
                Drain();
                Phase1MainWindowFixture.SaveElement(window, output, "chat-overflow.png");
                var outer = Descendants<ScrollViewer>(history.ActiveList).First();
                double Wheel(UIElement source)
                {
                    var before = outer.VerticalOffset;
                    source.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                        { RoutedEvent = Mouse.MouseWheelEvent });
                    Drain();
                    return outer.VerticalOffset - before;
                }
                var markerDelta = Wheel(longMarker);
                var bodyDelta = Wheel((FrameworkElement)bubbleView.FindName("BodyText"));
                Console.WriteLine($"History wheel offset: marker={markerDelta}, body={bodyDelta}");
                Assert(markerDelta > 0 && Math.Abs(markerDelta - bodyDelta) <= 1,
                    $"outer wheel mismatch: marker={markerDelta}, body={bodyDelta}");
                outer.ScrollToVerticalOffset(outer.VerticalOffset - markerDelta - bodyDelta);
                Drain();
                InvokeButton(latest);
                Drain();
                CheckSelected(49);
            }
            finally { window.Close(); Drain(); }
        }
        finally { try { Directory.Delete(segDir, recursive: true); } catch { } }
    }

    private static void CheckFlatThreadsQuotesAndTabPreservation()
    {
        var now = DateTimeOffset.Now.AddMinutes(-20);
        var friendAId = Guid.NewGuid();
        var friendBId = Guid.NewGuid();
        var friendA = new MemberViewModel("开发 · 松风", "dev", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []) { AgentId = friendAId };
        var friendB = new MemberViewModel("评审 · 霜叶", "review", Colors.Coral, Colors.IndianRed, Presence.Idle, "", []) { AgentId = friendBId };
        var group = new GroupViewModel("平铺回复与跨 Tab 验证", "合成数据", [Colors.CadetBlue], [friendA, friendB], new Channel());

        var rootId = Guid.NewGuid();
        var root = new MessageItemViewModel(null, "主楼：请确认接口返回字段命名与兼容策略。", now) { MessageId = rootId, ReplyCount = 5 };
        group.AppendTimeline(root, now);

        // Verify ContractMapping.ToMessage preserves ReplyToMessageId == ParentMessageId (does NOT clear to null),
        // AND keeps legacy ReplyToMessageId == null without fabricating a root quote!
        var mappedDirectToRoot = ContractMapping.ToMessage(new MessageView
        {
            MessageId = Guid.NewGuid(),
            ProjectId = Guid.NewGuid(),
            ThreadId = rootId,
            Kind = "text",
            AuthorPrincipalId = friendAId.ToString("N"),
            AuthorAgentId = friendAId,
            AuthorName = friendA.Name,
            Body = "第一条回复：直接回复主楼，必须保留 ReplyToMessageId == ParentMessageId。",
            ParentMessageId = rootId,
            ReplyToMessageId = rootId,
            Mentions = [],
            CreatedAt = now.AddMinutes(1),
            Attachments = []
        }, id => id == friendAId ? friendA : null);
        Assert(mappedDirectToRoot.ReplyToMessageId == rootId && mappedDirectToRoot.QuoteJumpTargetId == rootId,
            "ContractMapping.ToMessage cleared ReplyToMessageId when equal to ParentMessageId!");

        var mappedLegacyNull = ContractMapping.ToMessage(new MessageView
        {
            MessageId = Guid.NewGuid(),
            ProjectId = Guid.NewGuid(),
            ThreadId = rootId,
            Kind = "text",
            AuthorPrincipalId = friendBId.ToString("N"),
            AuthorAgentId = friendBId,
            AuthorName = friendB.Name,
            Body = "旧记录无直接目标：不能假称引用主楼。",
            ParentMessageId = rootId,
            ReplyToMessageId = null,
            Mentions = [],
            CreatedAt = now.AddMinutes(1).AddSeconds(30),
            Attachments = []
        }, id => id == friendBId ? friendB : null);
        Assert(mappedLegacyNull.ReplyToMessageId is null && mappedLegacyNull.QuoteJumpTargetId is null,
            "legacy null ReplyToMessageId wrongly fell back to ParentMessageId!");

        var thread = new ThreadViewModel(root, group.Name, new Channel(), _ => []) { IsLoading = false };
        var r2 = new MessageItemViewModel(friendB, "第二条回复：同意，缺失字段一律保持 null 不补 0。", now.AddMinutes(2)) { MessageId = Guid.NewGuid(), ParentMessageId = rootId, ReplyToMessageId = mappedDirectToRoot.MessageId, SupportsReply = false };
        var r3 = new MessageItemViewModel(null, "第三条回复：好的，确认按这个口径落地。", now.AddMinutes(3)) { MessageId = Guid.NewGuid(), ParentMessageId = rootId, ReplyToMessageId = r2.MessageId, SupportsReply = false };
        var r4 = new MessageItemViewModel(friendA, "第四条回复：已同步更新回归用例。", now.AddMinutes(4)) { MessageId = Guid.NewGuid(), ParentMessageId = rootId, ReplyToMessageId = r3.MessageId, SupportsReply = false };
        foreach (var reply in new[] { mappedDirectToRoot, mappedLegacyNull, r2, r3, r4 }) thread.Append(reply);

        group.ThreadOpener = _ => Task.CompletedTask;
        root.InlineThread = thread;
        root.IsThreadFolded = true;
        group.RefreshChatStream();

        var bar = group.ChatItems.OfType<FlatThreadBarViewModel>().Single();
        Assert(bar.Participants.Count == 2 && !bar.HasPreviewSummary && bar.PreviewCount == 0
            && bar.CountText.Contains("5 条回复", StringComparison.Ordinal)
            && !group.ChatItems.OfType<MessageItemViewModel>().Any(m => m.IsReply)
            && !group.ChatItems.OfType<FriendActivityBubbleViewModel>().Any(b => b.CurrentMessage?.IsReply == true),
            $"collapsed flat thread must hide all replies and show count/toggle only: count='{bar.CountText}', preview='{bar.PreviewSuffixText}'");

        root.ReplyCount = null;
        group.RefreshChatStream();
        Assert(bar.CountText.Contains("总数未知", StringComparison.Ordinal),
            $"unknown ReplyCount must state partial/unknown truthfully, got '{bar.CountText}'");
        root.ReplyCount = 5;
        group.RefreshChatStream();

        root.IsThreadFolded = false;
        group.RefreshChatStream();
        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(view, 860, 860);
        try
        {
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)view.FindName("MessageHistory"));
            Drain();

            Assert(!string.IsNullOrEmpty(mappedDirectToRoot.ReplyToText) && mappedDirectToRoot.QuoteJumpTargetId == rootId,
                "explicit direct-to-root flat reply missing quote bar text or target ID");
            Assert(mappedLegacyNull.ReplyToText is null && mappedLegacyNull.QuoteJumpTargetId is null,
                "legacy reply without ReplyToMessageId falsely fabricated a quote bar to root!");
            Assert(!string.IsNullOrEmpty(r2.ReplyToText) && r2.QuoteJumpTargetId == mappedDirectToRoot.MessageId,
                "reply-to-reply flat message missing quote bar text or target ID");
            Assert(Descendants<Border>(view).All(b => b.Name != "ReplyRail"),
                "legacy ReplyRail still exists in chat view");

            var tempFile = Path.Combine(Path.GetTempPath(), $"phase1-check-{Guid.NewGuid():N}.txt");
            File.WriteAllText(tempFile, "synthetic attachment");
            try
            {
                group.Draft = "切 Tab 不能丢失的草稿内容";
                group.Composer.AddFiles([tempFile]);
                group.ReplyTarget = root;
                Drain();

                var traceLabel = (TextBlock)view.FindName("TraceShadeLabel");
                Assert(view.FindName("PresentationTabs") is null && view.FindName("BubbleTab") is null && view.FindName("ListTab") is null
                    && Equals(traceLabel.Text, "轨迹"),
                    $"unexpected trace handle label or lingering tabs: '{traceLabel.Text}'");

                view.SetListMode(true);
                Drain();
                Assert(view.IsListMode && group.Draft == "切 Tab 不能丢失的草稿内容"
                    && group.Composer.Items.Count == 1 && ReferenceEquals(group.ReplyTarget, root),
                    "switching to List tab lost composer draft, attachment, or reply target");

                view.SetListMode(false);
                Drain();
                Assert(!view.IsListMode && group.Draft == "切 Tab 不能丢失的草稿内容"
                    && group.Composer.Items.Count == 1 && ReferenceEquals(group.ReplyTarget, root),
                    "switching back to Chat tab lost composer draft, attachment, or reply target");

                var locateBtn = Descendants<Button>(view).FirstOrDefault(b => b.Name == "LocateInChatButton" && b.IsVisible);
                if (locateBtn is not null)
                {
                    Guid? jumped = null;
                    RoutedEventHandler capture = (_, e) => jumped = ((MessageIdRoutedEventArgs)e).MessageId;
                    view.AddHandler(FriendActivityBubbleView.JumpToMessageRequestedEvent, capture, handledEventsToo: true);
                    try
                    {
                        locateBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        Drain();
                        Assert(!view.IsListMode && jumped is { } id && id != Guid.Empty,
                            "LocateInChatButton did not request jumping to the corresponding conversation message in Chat mode");
                    }
                    finally { view.RemoveHandler(FriendActivityBubbleView.JumpToMessageRequestedEvent, capture); }
                }
            }
            finally
            {
                try { File.Delete(tempFile); } catch { }
            }
        }
        finally { window.Close(); Drain(); }
    }

    private static void CheckDurableSnapshotsFoldedReplyAndUnloadedAnchor(string? output)
    {
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var otherBranchId = Guid.NewGuid();
        var now = DateTimeOffset.Now.AddMinutes(-20);

        var aliceId = Guid.NewGuid();
        var aliceMem = Guid.NewGuid();
        var charlieId = Guid.NewGuid();
        var charlieMem = Guid.NewGuid();

        var r1Event = Guid.NewGuid();
        var r2Event = Guid.NewGuid();
        var silentEvent = Guid.NewGuid();
        var observedOnlyEvent = Guid.NewGuid();
        var unloadedEvent = Guid.NewGuid();
        var r1Action = ReceiverKeys.ActionId(r1Event);
        var r2Action = ReceiverKeys.ActionId(r2Event);
        var silentAction = ReceiverKeys.ActionId(silentEvent);
        var observedOnlyAction = ReceiverKeys.ActionId(observedOnlyEvent);
        var unloadedAction = ReceiverKeys.ActionId(unloadedEvent);

        var alice = new MemberViewModel("前端 · 灵雀", "frontend", Color.FromRgb(0xC0, 0x73, 0x8A), Color.FromRgb(0xA6, 0x5B, 0x72), Presence.Idle, "", [])
        { AgentId = aliceId, MembershipId = aliceMem };
        var charlie = new MemberViewModel("测试 · 飞燕", "qa", Color.FromRgb(0x6E, 0x7F, 0xD1), Color.FromRgb(0x55, 0x67, 0xBD), Presence.Idle, "", [])
        { AgentId = charlieId, MembershipId = charlieMem };

        var group = new GroupViewModel("正式快照与边界验证", "合成数据", [Colors.SeaGreen], [alice, charlie], new Channel());
        group.SetUserCallName("Exia");

        // Root 1 with a FOLDED thread containing Exia's follow-up reply -> Round 2 MUST anchor to the exact reply ID, NEVER crushed back to Root 1!
        var root1Id = Guid.NewGuid();
        var root1 = new MessageItemViewModel(null, "@前端 · 灵雀 @测试 · 飞燕 核查快照接口分页与折叠回复边界。", now) { MessageId = root1Id };
        var foldedReplyId = Guid.NewGuid();
        var foldedReply = new MessageItemViewModel(null, "@前端 · 灵雀 在折叠话题里追问：顺便补上未加载锚点提示和 UsageHasMore 截断说明。", now.AddMinutes(4))
        { MessageId = foldedReplyId, ParentMessageId = root1Id, ReplyToMessageId = root1Id, SupportsReply = false };
        var foldedThread = new ThreadViewModel(root1, group.Name, new Channel(), _ => []) { IsLoading = false };
        foldedThread.Append(foldedReply);
        root1.InlineThread = foldedThread;
        root1.ReplyCount = 1;
        root1.IsThreadFolded = true; // Explicitly FOLDED!

        var aliceR1MsgId = Guid.NewGuid();
        var aliceR1Msg = new MessageItemViewModel(alice, "第一轮已完成归属批处理核查，详情见下方持久化计划与工具明细。", now.AddMinutes(2))
        { MessageId = aliceR1MsgId, AuthorConnectorName = "Codex · synthetic" };
        var aliceR2MsgId = Guid.NewGuid();
        var aliceR2Msg = new MessageItemViewModel(alice, "已保留折叠话题内的精确回复锚点，未加载锚点单独标注。", now.AddMinutes(6))
        { MessageId = aliceR2MsgId, AuthorConnectorName = "Codex · synthetic" };

        group.AppendTimeline(root1, root1.CreatedAt);
        group.AppendTimeline(aliceR1Msg, aliceR1Msg.CreatedAt);
        group.AppendTimeline(aliceR2Msg, aliceR2Msg.CreatedAt);

        var unloadedRootId = Guid.NewGuid(); // NOT loaded in group.Items or any thread!
        var r1Attr = new ActivityTurnAttribution(aliceMem, aliceId, r1Action, r1Event, root1Id, root1Id);
        var r2Attr = new ActivityTurnAttribution(aliceMem, aliceId, r2Action, r2Event, foldedReplyId, foldedReplyId);
        var silentAttr = new ActivityTurnAttribution(charlieMem, charlieId, silentAction, silentEvent, root1Id, root1Id);
        var observedOnlyAttr = new ActivityTurnAttribution(charlieMem, charlieId, observedOnlyAction, observedOnlyEvent, foldedReplyId, foldedReplyId);
        var unloadedAttr = new ActivityTurnAttribution(aliceMem, aliceId, unloadedAction, unloadedEvent, unloadedRootId, unloadedRootId);

        // Two-page durable snapshot history (BeforeSequence / HasMore / NextSequence) + UsageHasMore=true + Entries=null vs Entries=[...]
        var snapSilent = new ChatActivitySnapshotView
        {
            Attribution = silentAttr,
            Sequence = 10,
            FirstStartedAt = now.AddMinutes(1),
            ObservedAt = now.AddMinutes(2),
            LastExecution = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = silentAction, StartedAt = now.AddMinutes(1) },
            LastOutcome = new ReceiverOutcome { ActionId = silentAction, EventId = silentEvent, Outcome = ReceiverOutcomes.NoPublicReply, At = now.AddMinutes(2) },
            Plan = new ChatActivityPlanSnapshot("act-plan-silent", Guid.NewGuid(), now.AddMinutes(2), 4, 2, 1, Entries: null), // Counts only, no checklist recorded!
            Usage =
            [
                new ChatActivityUsageView(
                    "u-silent-1", now.AddMinutes(2), now.AddMinutes(2),
                    new ReceiverUsageModel { Provider = "anthropic", ModelId = "claude-sonnet-4.6" },
                    new ReceiverRuntimeUsage
                    {
                        Coverage = "self",
                        InputTokens = new CounterValue { Value = 9_500, Quality = MetricQuality.Reported, Source = "synthetic" },
                        OutputTokens = new CounterValue { Value = 620, Quality = MetricQuality.Reported, Source = "synthetic" },
                        CachedInputTokens = new CounterValue { Quality = MetricQuality.Unknown },
                        ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unknown }
                    },
                    8_400, null, null)
            ],
            UsageHasMore = true // Explicit truncation!
        };
        var snapR1 = new ChatActivitySnapshotView
        {
            Attribution = r1Attr,
            Sequence = 15,
            FirstStartedAt = now.AddMinutes(1),
            ObservedAt = now.AddMinutes(2),
            LastExecution = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = r1Action, StartedAt = now.AddMinutes(1) },
            LastOutcome = new ReceiverOutcome { ActionId = r1Action, EventId = r1Event, Outcome = ReceiverOutcomes.Replied, At = now.AddMinutes(2) },
            Plan = new ChatActivityPlanSnapshot("act-plan-r1", Guid.NewGuid(), now.AddMinutes(2), 2, 2, 0,
            [
                new ReceiverWorkPlanEntry { Id = "s1", Text = "读取真实快照分页契约", Status = ReceiverWorkPlanStatuses.Completed },
                new ReceiverWorkPlanEntry { Id = "s2", Text = "接通 TimelineActivitiesProvider", Status = ReceiverWorkPlanStatuses.Completed }
            ]),
            Usage =
            [
                new ChatActivityUsageView(
                    "u-r1-1", now.AddMinutes(2), now.AddMinutes(2),
                    new ReceiverUsageModel { Provider = "openai", ModelId = "gpt-5.4" },
                    new ReceiverRuntimeUsage
                    {
                        Coverage = "self",
                        InputTokens = new CounterValue { Value = 14_200, Quality = MetricQuality.Reported, Source = "synthetic" },
                        OutputTokens = new CounterValue { Value = 1_120, Quality = MetricQuality.Reported, Source = "synthetic" },
                        CachedInputTokens = new CounterValue { Quality = MetricQuality.Unknown },
                        ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unknown }
                    },
                    12_000, null,
                    new ReceiverCostEstimate
                    {
                        Amounts = [new ReceiverCostAmount { Currency = "USD", Amount = "0.031" }],
                        Quality = "estimated", Completeness = "partial", Source = "synthetic"
                    })
            ],
            UsageHasMore = false
        };
        var snapObservedOnly = new ChatActivitySnapshotView
        {
            Attribution = observedOnlyAttr,
            Sequence = 18,
            FirstStartedAt = now.AddMinutes(5),
            ObservedAt = now.AddMinutes(5),
            LastExecution = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = observedOnlyAction, StartedAt = now.AddMinutes(5) },
            LastOutcome = null // Observed execution with NO outcome -> MUST NOT claim completed!
        };
        var snapUnloaded = new ChatActivitySnapshotView
        {
            Attribution = unloadedAttr,
            Sequence = 20,
            FirstStartedAt = now.AddMinutes(7),
            ObservedAt = now.AddMinutes(7),
            LastOutcome = new ReceiverOutcome { ActionId = unloadedAction, EventId = unloadedEvent, Outcome = ReceiverOutcomes.NoPublicReply, At = now.AddMinutes(7) }
        };

        var timelineActivitiesPage = new TimelineActivityPage(projectId, branchId,
        [
            new TimelineActivityView
            {
                Sequence = 1, ActivityId = "act-r1-read", AgentId = aliceId, MembershipId = aliceMem,
                BranchId = branchId, SessionKey = "sess-a", Kind = "tool", Subtype = "read",
                Summary = "核对 ChatActivitySnapshotDtos.cs", Status = ReceiverWorkItemStatuses.Completed,
                StartedAt = now.AddMinutes(1), EndedAt = now.AddMinutes(1).AddSeconds(2), ObservedAt = now.AddMinutes(1).AddSeconds(2),
                DurationMs = 1350, TimeSource = "receiver_observed"
            },
            new TimelineActivityView
            {
                Sequence = 2, ActivityId = "act-r1-cmd", AgentId = aliceId, MembershipId = aliceMem,
                BranchId = branchId, SessionKey = "sess-a", Kind = "tool", Subtype = "command",
                Summary = "运行快照分页与降级回归测试", Status = ReceiverWorkItemStatuses.Completed,
                StartedAt = now.AddMinutes(1).AddSeconds(30), EndedAt = now.AddMinutes(1).AddSeconds(34), ObservedAt = now.AddMinutes(1).AddSeconds(34),
                DurationMs = 4120, TimeSource = "receiver_observed"
            }
        ], HasMore: false, LatestSequence: 2, NextSequence: null, Coverage: "partial");

        var snapshotQueries = new List<ChatActivitySnapshotQuery>();
        var admin = ContextMenuServiceProxy.Make<IAdminService>((method, args) => method.Name switch
        {
            nameof(IAdminService.GetActivityAttributionsAsync) => Task.FromResult(new ActivityAttributionPage(
                (Guid)args![0]!, (Guid)args[1]!,
                Turns: [r1Attr, r2Attr],
                Messages: [new(aliceR1MsgId, r1Attr), new(aliceR2MsgId, r2Attr)],
                Activities: [new("act-r1-read", r1Attr), new("act-r1-cmd", r1Attr)],
                BackgroundTasks: [])),
            nameof(IAdminService.GetChatActivitySnapshotsAsync) => HandleSnapshotQuery((Guid)args![0]!, (Guid)args[1]!, (ChatActivitySnapshotQuery)args[2]!),
            nameof(IAdminService.GetTimelineActivitiesAsync) => Task.FromResult(timelineActivitiesPage),
            _ => throw new NotSupportedException(method.Name)
        });

        Task<ChatActivitySnapshotPage> HandleSnapshotQuery(Guid pid, Guid bid, ChatActivitySnapshotQuery q)
        {
            snapshotQueries.Add(q);
            if (bid != branchId)
                return Task.FromResult(new ChatActivitySnapshotPage(pid, bid, [], HasMore: false, LatestSequence: 0, NextSequence: null));
            if (q.IncludeHistory && q.BeforeSequence is null && q.AfterSequence is null)
                return Task.FromResult(new ChatActivitySnapshotPage(pid, bid, [snapUnloaded, snapObservedOnly, snapR1], HasMore: true, LatestSequence: 20, NextSequence: 15));
            if (q.IncludeHistory && q.BeforeSequence == 15)
                return Task.FromResult(new ChatActivitySnapshotPage(pid, bid, [snapSilent], HasMore: false, LatestSequence: 20, NextSequence: 10));
            return Task.FromResult(new ChatActivitySnapshotPage(pid, bid, [], HasMore: false, LatestSequence: 20, NextSequence: null));
        }

        var gateway = new ServiceGateway(
            ContextMenuServiceProxy.Make<IQueryService>((m, _) => m.Name == nameof(IQueryService.GetConversationBranchesAsync)
                ? Task.FromResult(new ConversationBranchesView
                {
                    ProjectId = projectId, ActiveBranchId = branchId, BranchRevision = 1,
                    Branches = [new ConversationBranchView { BranchId = branchId, ProjectId = projectId, Ordinal = 1, Title = "主线", IsActive = true, MessageCount = 4, CreatedAt = now, LastActiveAt = now, Version = 1 }]
                })
                : throw new NotSupportedException(m.Name)),
            ContextMenuServiceProxy.Make<ICommandService>((m, _) => throw new NotSupportedException(m.Name)),
            admin,
            ContextMenuServiceProxy.Make<IEventStreamService>((m, _) => throw new NotSupportedException(m.Name)),
            entries: new MetaEntriesView
            {
                Http = true, Mcp = true, A2a = true, EventStream = true,
                TimelineActivities = true, ActivityAttributions = true, ChatActivitySnapshots = true, ConversationBranches = true
            });

        using var branches = new ConversationBranchesViewModel(gateway, projectId, group, branchId);
        branches.ApplyProject(branchId, 1);
        Phase1MainWindowFixture.PumpTask(branches.EnsureListAsync());
        group.SetBranches(branches);

        using var activityFeed = new TimelineActivitiesViewModel(gateway, projectId, () => branchId);
        activityFeed.ApplyPage(timelineActivitiesPage);
        group.SetTimelineActivities(activityFeed);

        using var attrLoader = new ActivityAttributionLoader(gateway, projectId, group, Dispatcher.CurrentDispatcher)
        {
            ShownBranch = () => branchId,
            TimelineActivitiesProvider = () => activityFeed.Items.Select(r => r.View).ToArray()
        };
        attrLoader.SetPaused(false);
        Phase1MainWindowFixture.PumpTask(attrLoader.FlushAsync());

        using var snapLoader = new ChatActivitySnapshotLoader(gateway, projectId, group, Dispatcher.CurrentDispatcher)
        {
            ShownBranch = () => branchId
        };
        snapLoader.SetPaused(false);
        Phase1MainWindowFixture.PumpTask(snapLoader.FlushAsync());
        Assert(snapLoader.HasMoreHistory && snapLoader.OldestSequence == 15,
            $"initial snapshot page cursor mismatch: hasMore={snapLoader.HasMoreHistory}, oldest={snapLoader.OldestSequence}");

        // Page older durable history via BeforeSequence=15 -> loads snapSilent (Sequence=10)!
        var olderTask = snapLoader.LoadOlderAsync();
        Phase1MainWindowFixture.PumpTask(olderTask);
        var loadedOlder = olderTask.Result;
        Assert(loadedOlder && !snapLoader.HasMoreHistory && snapLoader.OldestSequence == 10
            && snapshotQueries.Any(q => q.IncludeHistory && q.BeforeSequence == 15),
            "LoadOlderAsync did not walk BeforeSequence=15 to Sequence=10");
        group.RefreshChatStream();

        var items = group.ChatItems.ToList();
        var r1Bubble = items.OfType<FriendActivityBubbleViewModel>().Single(b => b.ActionId == r1Action);
        var r2Bubble = items.OfType<FriendActivityBubbleViewModel>().Single(b => b.ActionId == r2Action);
        var silentBubble = items.OfType<FriendActivityBubbleViewModel>().Single(b => b.ActionId == silentAction);
        var observedBubble = items.OfType<FriendActivityBubbleViewModel>().Single(b => b.ActionId == observedOnlyAction);
        var unloadedBubble = items.OfType<FriendActivityBubbleViewModel>().Single(b => b.ActionId == unloadedAction);

        // 1. Folded thread hides replies cleanly while preserving exact user reply anchors on anchored top-level/silent bubbles (NEVER squashed to root1)!
        var foldedBar = items.OfType<FlatThreadBarViewModel>().Single(b => ReferenceEquals(b.Root, root1));
        Assert(root1.IsThreadFolded && !foldedBar.HasPreviewSummary && !items.Contains(foldedReply)
            && r2Bubble.AnchorRootMessageId == foldedReplyId && !r2Bubble.HasUnloadedAnchor
            && items.IndexOf(r1Bubble) < items.IndexOf(foldedBar)
            && items.IndexOf(r2Bubble) > items.IndexOf(foldedBar),
            $"folded thread squashed or leaked reply anchor: r2Anchor={r2Bubble.AnchorRootMessageId}, expected={foldedReplyId}");
        root1.IsThreadFolded = false;
        group.RefreshChatStream();
        var expandedItems = group.ChatItems.ToList();
        Assert(expandedItems.IndexOf(r1Bubble) < expandedItems.IndexOf(foldedBar)
            && expandedItems.IndexOf(foldedBar) < expandedItems.IndexOf(foldedReply)
            && expandedItems.IndexOf(foldedReply) < expandedItems.IndexOf(r2Bubble),
            "expanding thread did not reveal foldedReply before its anchored r2Bubble");
        root1.IsThreadFolded = true;
        group.RefreshChatStream();

        // 2. Unloaded anchor MUST surface explicit unloaded state (never mis-attached to root1)!
        Assert(unloadedBubble.AnchorRootMessageId is null && unloadedBubble.UnloadedAnchorMessageId == unloadedRootId
            && unloadedBubble.HasUnloadedAnchor && unloadedBubble.UnloadedAnchorText == "原触发消息未加载",
            "unloaded anchor did not surface explicit unloaded state");

        // 3. Real TimelineActivitiesProvider + persisted plan + recorded usage on Alice R1 historical snapshot!
        Assert(r1Bubble.IsHistoricalSnapshot && !r1Bubble.HasTurn && r1Bubble.RealToolCount == 2
            && r1Bubble.DetailRecentOperations.Count == 2
            && r1Bubble.HasPlanProgress && r1Bubble.PlanFractionText == "2/2" && r1Bubble.DetailPlanEntries.Count == 2 && !r1Bubble.HasPlanEntriesNotRecorded
            && r1Bubble.HasRecordedUsage && r1Bubble.RecordedUsageSamples.Count == 1 && !r1Bubble.UsageHasMore,
            $"R1 durable snapshot did not consume attributed tools/persisted plan/usage cleanly (tools={r1Bubble.RealToolCount}, plan={r1Bubble.PlanFractionText}, usage={r1Bubble.RecordedUsageSamples.Count})");

        // 4. Silent round (no_public_reply) + Entries=null counts-only plan + UsageHasMore=true truncation!
        Assert(silentBubble.IsHistoricalSnapshot && !silentBubble.HasCurrentContent && !silentBubble.HasTurn
            && silentBubble.AnchorRootMessageId == root1Id
            && !silentBubble.ShowsBodyArea && silentBubble.SnapshotTip == "已完成 · 无公开回复"
            && silentBubble.HasPlanProgress && silentBubble.PlanFractionText == "2/4" && silentBubble.HasPlanEntriesNotRecorded && silentBubble.DetailPlanEntries.Count == 0
            && silentBubble.HasRecordedUsage && silentBubble.UsageHasMore
            && silentBubble.RecordedUsageSummaryText!.Contains("1+ 次完成用量", StringComparison.Ordinal),
            $"silent round / UsageHasMore / counts-only plan mismatch: body='{silentBubble.EmptyBodyFallbackText}', plan='{silentBubble.PlanFractionText}', usage='{silentBubble.RecordedUsageSummaryText}'");

        // 5. Observed execution with LastOutcome==null MUST NOT claim completed or enable Stop!
        Assert(observedBubble.IsHistoricalSnapshot && !observedBubble.HasTurn
            && observedBubble.AnchorRootMessageId == foldedReplyId
            && !observedBubble.ShowsBodyArea && observedBubble.SnapshotStatus == Loc.T("Chat.Activity.ObservedNoOutcome"),
            "observed-no-outcome bubble falsely claimed completed, showed an empty row, or enabled Stop");

        // 6. Real WPF verification of UnloadedAnchorChip click & counts-only Step flyout (PlanEntriesNotRecorded) + snapshot screenshot!
        var snapTempDir = Path.Combine(Path.GetTempPath(), $"phase1-snap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(snapTempDir);
        try
        {
            var snapModel = CreateShellModel(snapTempDir);
            snapModel.Groups.Add(group);
            snapModel.SelectedGroup = group;
            snapModel.Settings.IsMaterialEnabled = false;
            snapModel.Settings.IsReducedMotion = true;
            snapModel.Settings.Theme = ThemeChoice.Light;
            snapModel.IsRailExpanded = true;

            var window = new MainWindow(snapModel) { ShowActivated = false, ShowInTaskbar = false, Width = 1400, Height = 920 };
            window.Show();
            try
            {
                Drain();
                var chat = (ChatView)window.FindName("ChatView");
                var snapHistory = (ChatHistoryHost)chat.FindName("MessageHistory");
                ChatSwitchCoverChecks.WaitReady(snapHistory);
                snapHistory.ActiveList!.ScrollIntoView(silentBubble);
                Drain();

                // Click Step 3 of 4 on counts-only silent snapshot -> opens classic ActivityFlyout with PlanEntriesNotRecorded!
                var silentView = Descendants<FriendActivityBubbleView>(chat).Single(v => ReferenceEquals(v.DataContext, silentBubble));
                Assert(!((TextBlock)silentView.FindName("LiveOnlyBodyText")).IsVisible
                    && ((TextBlock)silentView.FindName("SnapshotStatusText")).IsVisible
                    && silentView.FindName("HistoryStatusIcon") is Border { IsVisible: true, ToolTip: "已完成 · 无公开回复" },
                    "silent completion should show its outcome beside the history icon and hide the empty body");
                var silentStepBtn = (Button)silentView.FindName("StepButton");
                Assert(silentStepBtn.IsVisible && ((TextBlock)silentView.FindName("StepBadgeText")).Text == "Step 3 of 4",
                    $"counts-only silent snapshot StepButton mismatch: visible={silentStepBtn.IsVisible}, content='{silentStepBtn.Content}'");
                silentStepBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                window.UpdateLayout();
                Assert(chat.ActivityFlyoutModel is { IsPlanMode: true, IsHistoricalRound: true, HasPlanEntriesNotRecorded: true, CanPopOut: false },
                    "clicking Step on counts-only historical snapshot did not open isolated counts-only plan flyout");
                chat.CloseActivityFlyout(restoreFocus: false);
                Drain();

                snapHistory.ActiveList!.ScrollIntoView(unloadedBubble);
                Drain();

                Guid? jumpedToId = null;
                chat.AddHandler(FriendActivityBubbleView.JumpToMessageRequestedEvent,
                    new EventHandler<MessageIdRoutedEventArgs>((_, e) => jumpedToId = e.MessageId),
                    handledEventsToo: true);

                var unloadedView = Descendants<FriendActivityBubbleView>(chat).Single(v => ReferenceEquals(v.DataContext, unloadedBubble));
                var unloadedChip = (Button)unloadedView.FindName("UnloadedAnchorChip");
                Assert(unloadedChip.IsVisible, "UnloadedAnchorChip not visible for snapshot with unloaded anchor");
                unloadedChip.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Drain();
                Assert(jumpedToId == unloadedRootId, $"clicking UnloadedAnchorChip did not request exact unloaded anchor {unloadedRootId}");

                Phase1MainWindowFixture.SaveElement(window, output, "phase1-chat-snapshots-and-usage.png");
            }
            finally { window.Close(); Drain(); }
        }
        finally { try { Directory.Delete(snapTempDir, recursive: true); } catch { } }

        // 7. Branch isolation + clear-history fence: snapshots for another branch are ignored; ResetForHistoryClear clears branch snapshots!
        Assert(!group.DefaultTurnAnchorResolver.GetSnapshots(otherBranchId).Any(), "branch isolation violated");
        snapLoader.ResetForHistoryClear(branchId);
        Assert(!group.DefaultTurnAnchorResolver.TryGetSnapshot(branchId, aliceMem, r1Action, out _),
            "ResetForHistoryClear did not discard pre-clear snapshots");

        // 8. Old Hub (SupportsChatActivitySnapshots = false) issues ZERO snapshot RPCs!
        var oldSnapReads = 0;
        var oldGateway = new ServiceGateway(
            ContextMenuServiceProxy.Make<IQueryService>((m, _) => throw new NotSupportedException(m.Name)),
            ContextMenuServiceProxy.Make<ICommandService>((m, _) => throw new NotSupportedException(m.Name)),
            ContextMenuServiceProxy.Make<IAdminService>((m, _) => { oldSnapReads++; throw new HarnessHubBusinessException(BusinessErrorCodes.UnsupportedCapability, "old"); }),
            ContextMenuServiceProxy.Make<IEventStreamService>((m, _) => throw new NotSupportedException(m.Name)),
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, ChatActivitySnapshots = false });
        using var oldSnapLoader = new ChatActivitySnapshotLoader(oldGateway, projectId, group, Dispatcher.CurrentDispatcher)
        { ShownBranch = () => branchId };
        oldSnapLoader.SetPaused(false);
        Phase1MainWindowFixture.PumpTask(oldSnapLoader.FlushAsync());
        Assert(oldSnapReads == 0 && !oldSnapLoader.IsSupported,
            "old Hub without chat_activity_snapshots capability was wrongly queried");
    }

    internal static void CheckSnapshotIncrementalContinuationAndHistoryEdge()
    {
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow.AddMinutes(-15);

        var aliceAgent = Guid.NewGuid();
        var aliceMem = Guid.NewGuid();
        var root1Id = Guid.NewGuid();

        static string ActionOf(Guid evtId) => "e" + evtId.ToString("N");
        var evt20 = Guid.NewGuid();
        var evt120 = Guid.NewGuid();
        var evt240 = Guid.NewGuid();
        var evt500 = Guid.NewGuid();
        var evt999 = Guid.NewGuid();
        var action20 = ActionOf(evt20);
        var action120 = ActionOf(evt120);
        var action240 = ActionOf(evt240);
        var action500 = ActionOf(evt500);
        var action999 = ActionOf(evt999);

        ChatActivitySnapshotView MakeSilentSnap(Guid evtId, string actionId, long seq, DateTimeOffset at) => new()
        {
            Attribution = new ActivityTurnAttribution(aliceMem, aliceAgent, actionId, evtId, root1Id, root1Id),
            Sequence = seq,
            FirstStartedAt = at,
            ObservedAt = at.AddSeconds(8),
            LastOutcome = new ReceiverOutcome { ActionId = actionId, EventId = evtId, Outcome = ReceiverOutcomes.NoPublicReply, At = at.AddSeconds(8) }
        };

        // ---- Part 1: Incremental continuation MUST follow NextSequence and NEVER skip on high-seq Turns/detail items! ----
        var alice = new MemberViewModel("前端 · 灵雀", "frontend", Color.FromRgb(0xC0, 0x73, 0x8A), Color.FromRgb(0xA6, 0x5B, 0x72), Presence.Idle, "", [])
        { AgentId = aliceAgent, MembershipId = aliceMem };
        var part1Group = new GroupViewModel("增量防跳页", "合成数据", [Colors.CadetBlue], [alice], new Channel());
        part1Group.AppendTimeline(new MessageItemViewModel(null, "请跟踪增量快照历史并补齐静默轮。", now) { MessageId = root1Id }, now);
        part1Group.RefreshChatStream();

        var afterSequencesSeen = new List<long>();
        var historyQueryHadTurns = false;
        var detailQueryCount = 0;
        var detailActions = new List<string>();

        var snap20 = MakeSilentSnap(evt20, action20, 20, now.AddMinutes(1));
        var snap120 = MakeSilentSnap(evt120, action120, 120, now.AddMinutes(2));
        var snap240 = MakeSilentSnap(evt240, action240, 240, now.AddMinutes(3));
        var snap500 = MakeSilentSnap(evt500, action500, 500, now.AddMinutes(4));
        var snap999 = MakeSilentSnap(evt999, action999, 999, now.AddMinutes(5));

        Task<ChatActivitySnapshotPage> HandlePart1Snapshots(Guid pId, Guid bId, ChatActivitySnapshotQuery query)
        {
            if (query.IncludeHistory)
            {
                if (query.Turns.Count > 0) historyQueryHadTurns = true;
                if (query.BeforeSequence is null && query.AfterSequence is null)
                    return Task.FromResult(new ChatActivitySnapshotPage(pId, bId, [snap20], HasMore: false, LatestSequence: 20, NextSequence: 20));

                if (query.AfterSequence is { } after)
                {
                    afterSequencesSeen.Add(after);
                    return after switch
                    {
                        // Exact repro: HasMore=true, NextSequence=120, LatestSequence=500, AND a seq=500 item on the same page!
                        20 => Task.FromResult(new ChatActivitySnapshotPage(pId, bId, [snap120, snap500], HasMore: true, LatestSequence: 500, NextSequence: 120)),
                        120 => Task.FromResult(new ChatActivitySnapshotPage(pId, bId, [snap240], HasMore: true, LatestSequence: 500, NextSequence: 240)),
                        240 => Task.FromResult(new ChatActivitySnapshotPage(pId, bId, [snap500], HasMore: false, LatestSequence: 500, NextSequence: 500)),
                        _ => Task.FromResult(new ChatActivitySnapshotPage(pId, bId, [], HasMore: false, LatestSequence: 500, NextSequence: null))
                    };
                }
            }

            detailQueryCount++;
            detailActions.AddRange(query.Turns.Select(turn => turn.ActionId));
            // Detail-only query returning a much higher Sequence=999 MUST NOT advance incremental history cursor!
            if (query.Turns.Any(t => t.ActionId == action999))
                return Task.FromResult(new ChatActivitySnapshotPage(pId, bId, [snap999], HasMore: false, LatestSequence: 999, NextSequence: null));
            return Task.FromResult(new ChatActivitySnapshotPage(pId, bId, [], HasMore: false, LatestSequence: 500, NextSequence: null));
        }

        var part1Admin = ContextMenuServiceProxy.Make<IAdminService>((method, args) => method.Name switch
        {
            nameof(IAdminService.GetChatActivitySnapshotsAsync) => HandlePart1Snapshots((Guid)args![0]!, (Guid)args[1]!, (ChatActivitySnapshotQuery)args[2]!),
            _ => throw new NotSupportedException(method.Name)
        });
        var part1Gateway = new ServiceGateway(
            ContextMenuServiceProxy.Make<IQueryService>((m, _) => throw new NotSupportedException(m.Name)),
            ContextMenuServiceProxy.Make<ICommandService>((m, _) => throw new NotSupportedException(m.Name)),
            part1Admin,
            ContextMenuServiceProxy.Make<IEventStreamService>((m, _) => throw new NotSupportedException(m.Name)),
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, ChatActivitySnapshots = true });

        using var part1Loader = new ChatActivitySnapshotLoader(part1Gateway, projectId, part1Group, Dispatcher.CurrentDispatcher)
        {
            ShownBranch = () => branchId
        };
        part1Loader.SetPaused(false);
        Phase1MainWindowFixture.PumpTask(part1Loader.FlushAsync());
        Assert(part1Loader.AfterHistorySequence == 20, $"initial history cursor expected 20, got {part1Loader.AfterHistorySequence}");

        // Register a known turn at seq=999 via attribution + active turn at seq=500 before incremental refresh!
        part1Group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(
            projectId, branchId,
            Turns: [new ActivityTurnAttribution(aliceMem, aliceAgent, action999, evt999, root1Id, root1Id)],
            Messages: [], Activities: [], BackgroundTasks: []));
        alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ActionId = action500, ExecutionId = Guid.NewGuid(), StartedAt = now.AddMinutes(4) },
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 1, WaitingUser = 0, Failed = 0, Unknown = 0 }
        }, selected: true, DateTimeOffset.UtcNow));

        Phase1MainWindowFixture.PumpTask(part1Loader.FlushAsync(refreshKnownTurns: true));
        Assert(!historyQueryHadTurns, "durable history query mixed on-demand Turns references");
        Assert(afterSequencesSeen.SequenceEqual([20L, 120L, 240L]),
            $"incremental snapshot cursor skipped intermediate pages: [{string.Join(", ", afterSequencesSeen)}]");
        Assert(part1Loader.AfterHistorySequence == 500,
            $"detail-only seq=999 corrupted incremental history cursor (expected 500, got {part1Loader.AfterHistorySequence})");
        Assert(detailQueryCount >= 1
            && part1Group.DefaultTurnAnchorResolver.TryGetSnapshot(branchId, aliceMem, action120, out _)
            && part1Group.DefaultTurnAnchorResolver.TryGetSnapshot(branchId, aliceMem, action240, out _)
            && part1Group.DefaultTurnAnchorResolver.TryGetSnapshot(branchId, aliceMem, action500, out _)
            && part1Group.DefaultTurnAnchorResolver.TryGetSnapshot(branchId, aliceMem, action999, out _),
            "incremental continuation or detail refresh missed expected snapshots");

        // A runtime report refreshes current turns plus a bounded slice of already
        // known history. A delayed usage or plan update can keep its old sequence.
        var history = Enumerable.Range(0, 360).Select(_ => Guid.NewGuid()).Select(id =>
            new ActivityTurnAttribution(aliceMem, aliceAgent, ActionOf(id), id, root1Id, root1Id)).ToArray();
        part1Group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(projectId, branchId, history, [], [], []));
        detailActions.Clear();
        Phase1MainWindowFixture.PumpTask(part1Loader.FlushAsync());
        Assert(history.All(turn => detailActions.Contains(turn.ActionId)), "A new attribution was left behind the history rotation.");
        var covered = new HashSet<string>();
        var maxRead = 0;
        for (int i = 0; i < 16; i++)
        {
            detailActions.Clear();
            part1Loader.RequestRuntimeRefresh();
            Phase1MainWindowFixture.PumpTask(part1Loader.FlushAsync());
            Assert(detailActions.Contains(action500) && detailActions.Count <= 25,
                "A report skipped the active turn or re-read the full branch.");
            maxRead = Math.Max(maxRead, detailActions.Count);
            covered.UnionWith(detailActions);
        }
        Assert(history.All(turn => covered.Contains(turn.ActionId)), "A historical turn never received a late-detail check.");
        detailActions.Clear();
        Phase1MainWindowFixture.PumpTask(part1Loader.FlushAsync(refreshKnownTurns: true));
        Assert(history.All(turn => detailActions.Contains(turn.ActionId)) && part1Loader.AfterHistorySequence == 500,
            "Explicit resync missed a known turn or changed the history cursor.");
        Console.WriteLine($"PASS: snapshot details per runtime report <= {maxRead}, full refresh {detailActions.Count}, late details covered");

        // All three references lie outside the next historical slice.
        alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ActionId = history[240].ActionId, ExecutionId = Guid.NewGuid(), StartedAt = now },
            LastOutcome = snap999.LastOutcome
        }, selected: true, DateTimeOffset.UtcNow));
        detailActions.Clear();
        part1Loader.RequestRuntimeRefresh();
        Phase1MainWindowFixture.PumpTask(part1Loader.FlushAsync());
        Assert(detailActions.Contains(action500) && detailActions.Contains(action999) && detailActions.Contains(history[240].ActionId),
            "A receiver change skipped the previous execution, last outcome or new execution.");

        // ---- Part 2: Real ProjectConnection + HistoryEdgeViewModel when messages are exhausted (NextCursor == null) ----
        var connProjectId = Guid.NewGuid();
        var connBranchId = Guid.NewGuid();
        var connRootId = Guid.NewGuid();
        var recentEvt = Guid.NewGuid();
        var olderSilentEvt = Guid.NewGuid();
        var recentAction = ActionOf(recentEvt);
        var olderSilentAction = ActionOf(olderSilentEvt);

        var recentSnap = new ChatActivitySnapshotView
        {
            Attribution = new ActivityTurnAttribution(aliceMem, aliceAgent, recentAction, recentEvt, connRootId, connRootId),
            Sequence = 30,
            FirstStartedAt = now.AddMinutes(2),
            ObservedAt = now.AddMinutes(2).AddSeconds(10),
            LastOutcome = new ReceiverOutcome { ActionId = recentAction, EventId = recentEvt, Outcome = ReceiverOutcomes.NoPublicReply, At = now.AddMinutes(2).AddSeconds(10) }
        };
        var olderSilentSnap = new ChatActivitySnapshotView
        {
            Attribution = new ActivityTurnAttribution(aliceMem, aliceAgent, olderSilentAction, olderSilentEvt, connRootId, connRootId),
            Sequence = 10,
            FirstStartedAt = now.AddMinutes(1),
            ObservedAt = now.AddMinutes(1).AddSeconds(8),
            LastOutcome = new ReceiverOutcome { ActionId = olderSilentAction, EventId = olderSilentEvt, Outcome = ReceiverOutcomes.NoPublicReply, At = now.AddMinutes(1).AddSeconds(8) }
        };

        var mainBranch = new ConversationBranchView
        {
            BranchId = connBranchId,
            ProjectId = connProjectId,
            Ordinal = 1,
            Title = "主线",
            IsActive = true,
            MessageCount = 1,
            CreatedAt = now,
            LastActiveAt = now.AddMinutes(2),
            Version = 1
        };
        var rootMessageView = new MessageView
        {
            MessageId = connRootId,
            ProjectId = connProjectId,
            BranchId = connBranchId,
            ThreadId = connRootId,
            Kind = "text",
            AuthorPrincipalId = "fixed-user",
            Body = "单页消息已全部加载，请通过真实历史入口继续翻更早静默轮。",
            Mentions = [],
            CreatedAt = now
        };
        var aliceMemberView = new MemberView
        {
            MembershipId = aliceMem,
            AgentId = aliceAgent,
            Name = "前端·灵雀",
            Role = "developer",
            Responsibilities = "",
            Permissions = [],
            Archived = false,
            Version = 1,
            ActiveRunCount = 0,
            ActiveConnectorCount = 1,
            Receiver = new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live,
                Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Idle,
                ReportedAt = now.AddMinutes(3),
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10),
                Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 }
            }
        };

        var messagePageReads = 0;
        var beforeCursorsRequested = new List<long>();

        async IAsyncEnumerable<ProjectEventView> WaitForeverEvents(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var _ = ct.Register(() => tcs.TrySetCanceled(ct));
            await tcs.Task;
            yield break;
        }

        var connQueries = ContextMenuServiceProxy.Make<IQueryService>((method, _) => method.Name switch
        {
            nameof(IQueryService.GetSnapshotAsync) => Task.FromResult(new ProjectSnapshotView
            {
                Project = new ProjectView
                {
                    ProjectId = connProjectId,
                    TeamId = Guid.NewGuid(),
                    Name = "真实历史入口检查",
                    ConversationKind = ConversationKinds.Group,
                    Version = 1,
                    DispatchPaused = false,
                    CreatedAt = now,
                    ActiveBranchId = connBranchId,
                    BranchRevision = 1
                },
                Members = [aliceMemberView],
                RecentMessages = [],
                Tasks = [],
                ActiveRuns = [],
                Usage = new UsageSummaryView
                {
                    Scope = UsageScopes.Project,
                    CostByCurrency = [],
                    InputTokens = new UsageMetricSummary { Quality = "unknown", Completeness = "unknown" },
                    OutputTokens = new UsageMetricSummary { Quality = "unknown", Completeness = "unknown" },
                    TotalTokens = new UsageMetricSummary { Quality = "unknown", Completeness = "unknown" }
                },
                EventCursor = 10,
                GeneratedAt = DateTimeOffset.UtcNow
            }),
            nameof(IQueryService.GetMessagesAsync) or nameof(IQueryService.GetBranchMessagesAsync) => Task.FromResult(
                (++messagePageReads) > 0
                    ? new PageResult<MessageView> { Items = [rootMessageView], NextCursor = null, EventCursor = 10 }
                    : new PageResult<MessageView> { Items = [] }),
            nameof(IQueryService.GetConversationBranchesAsync) => Task.FromResult(new ConversationBranchesView
            {
                ProjectId = connProjectId,
                ActiveBranchId = connBranchId,
                BranchRevision = 1,
                Branches = [mainBranch]
            }),
            _ => throw new NotSupportedException(method.Name)
        });

        var connAdmin = ContextMenuServiceProxy.Make<IAdminService>((method, args) => method.Name switch
        {
            nameof(IAdminService.GetReceiverWorkAsync) => Task.FromResult(new ReceiverWorkListView { ProjectId = connProjectId, Items = [] }),
            nameof(IAdminService.GetBackgroundTasksAsync) => Task.FromResult(new BackgroundTaskListView { ProjectId = connProjectId, BranchId = connBranchId, Items = [] }),
            nameof(IAdminService.GetReceiverEventFailuresAsync) => Task.FromResult<IReadOnlyList<ReceiverEventFailureView>>([]),
            nameof(IAdminService.GetBranchSessionsAsync) => Task.FromResult(new BranchSessionListView { ProjectId = connProjectId, Items = [], UnsupportedMembershipIds = [] }),
            nameof(IAdminService.SetForegroundBranchesAsync) => Task.CompletedTask,
            nameof(IAdminService.GetBranchPermissionSettingsAsync) => Task.FromResult(new BranchPermissionSettingsView
            {
                BranchId = connBranchId,
                DefaultPermissionMode = "default",
                Version = 1,
                FollowerCount = 1,
                OverrideCount = 0,
                UnavailableCount = 0,
                Members = []
            }),
            nameof(IAdminService.GetTimelineActivitiesAsync) => Task.FromResult(new TimelineActivityPage(
                connProjectId, connBranchId, [], HasMore: false, LatestSequence: 0, NextSequence: null, Coverage: "partial")),
            nameof(IAdminService.GetActivityAttributionsAsync) => Task.FromResult(new ActivityAttributionPage(
                (Guid)args![0]!, (Guid)args[1]!, Turns: [], Messages: [], Activities: [], BackgroundTasks: [])),
            nameof(IAdminService.GetChatActivitySnapshotsAsync) => ((ChatActivitySnapshotQuery)args![2]!) switch
            {
                { IncludeHistory: true, BeforeSequence: null, AfterSequence: null } =>
                    Task.FromResult(new ChatActivitySnapshotPage(connProjectId, connBranchId, [recentSnap], HasMore: true, LatestSequence: 30, NextSequence: 30)),
                { IncludeHistory: true, BeforeSequence: { } before } =>
                    Task.FromResult(HandleConnOlderSnapshot(connProjectId, connBranchId, before, beforeCursorsRequested, olderSilentSnap)),
                _ => Task.FromResult(new ChatActivitySnapshotPage(connProjectId, connBranchId, [], HasMore: false, LatestSequence: 30, NextSequence: null))
            },
            _ => throw new NotSupportedException(method.Name)
        });

        var connGateway = new ServiceGateway(
            connQueries,
            ContextMenuServiceProxy.Make<ICommandService>((m, _) => throw new NotSupportedException(m.Name)),
            connAdmin,
            ContextMenuServiceProxy.Make<IEventStreamService>((_, args) => WaitForeverEvents((CancellationToken)args![2]!)),
            entries: new MetaEntriesView
            {
                Http = true,
                Mcp = true,
                A2a = true,
                EventStream = true,
                ConversationBranches = true,
                TimelineActivities = true,
                ActivityAttributions = true,
                ChatActivitySnapshots = true
            });

        var connGroup = new GroupViewModel("真实历史入口检查", "合成数据", [Colors.CadetBlue], [],
            new ProjectMessageChannel(connGateway, connProjectId))
        {
            ProjectId = connProjectId
        };
        using var connection = new ProjectConnection(connGateway, connGroup, Dispatcher.CurrentDispatcher, _ => { });
        Phase1MainWindowFixture.PumpTask(connection.StartAsync());
        Phase1MainWindowFixture.PumpTask(connection.SnapshotLoader.FlushAsync());
        Drain();

        var historyEdge = connGroup.Items.OfType<HistoryEdgeViewModel>().Single();
        Assert(connGroup.ChatItems.Contains(historyEdge), "real ChatItems stream did not expose HistoryEdgeViewModel");
        Assert(historyEdge.HasMore && historyEdge.IsVisible && historyEdge.LoadCommand.CanExecute(null),
            $"messages reached beginning (NextCursor==null), but HistoryEdgeViewModel MUST stay enabled while snapshots HasMoreHistory==true (HasMore={historyEdge.HasMore}, snapHasMore={connection.SnapshotLoader.HasMoreHistory})");
        Assert(!connGroup.ChatItems.OfType<FriendActivityBubbleViewModel>().Any(b => b.ActionId == olderSilentAction),
            "older silent snapshot should not appear before user triggers HistoryEdgeViewModel");

        var readsBeforeEdge = messagePageReads;
        historyEdge.LoadCommand.Execute(null);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while ((historyEdge.IsLoading || historyEdge.HasMore) && DateTime.UtcNow < deadline)
        {
            Drain();
            Thread.Sleep(10);
        }
        Drain();

        Assert(beforeCursorsRequested.SequenceEqual([30L]),
            $"HistoryEdgeViewModel did not request older snapshots with BeforeSequence=30: [{string.Join(", ", beforeCursorsRequested)}]");
        Assert(messagePageReads == readsBeforeEdge,
            $"HistoryEdgeViewModel issued spurious message read when olderCursor==null ({readsBeforeEdge} -> {messagePageReads})");
        Assert(connGroup.DefaultTurnAnchorResolver.TryGetSnapshot(connBranchId, aliceMem, olderSilentAction, out var stored)
            && stored.Attribution.AnchorMessageId == connRootId
            && !connGroup.ChatItems.OfType<FriendActivityBubbleViewModel>().Any(b => b.ActionId == olderSilentAction),
            "older snapshot lost its anchor or introduced a duplicate history bubble");
        Assert(!historyEdge.HasMore && historyEdge.HasPaged && !historyEdge.LoadCommand.CanExecute(null),
            $"HistoryEdgeViewModel did not settle after both messages and snapshots reached beginning (HasMore={historyEdge.HasMore}, HasPaged={historyEdge.HasPaged})");
    }

    private static ChatActivitySnapshotPage HandleConnOlderSnapshot(
        Guid projectId,
        Guid branchId,
        long before,
        List<long> requested,
        ChatActivitySnapshotView olderSilentSnap)
    {
        requested.Add(before);
        return before == 30
            ? new ChatActivitySnapshotPage(projectId, branchId, [olderSilentSnap], HasMore: false, LatestSequence: 30, NextSequence: 10)
            : new ChatActivitySnapshotPage(projectId, branchId, [], HasMore: false, LatestSequence: 30, NextSequence: null);
    }

    private static void AssertFooterAlignment(FriendActivityBubbleView view)
    {
        static void Centered(FrameworkElement parent, FrameworkElement child)
        {
            var center = child.TranslatePoint(new Point(0, child.ActualHeight / 2), parent).Y;
            Assert(Math.Abs(center - parent.ActualHeight / 2) <= 0.51,
                $"{child.Name} ({child.GetType().Name}) off center in {parent.Name}: {center} vs {parent.ActualHeight / 2}");
        }

        var step = (Button)view.FindName("StepButton");
        var badge = (TextBlock)view.FindName("StepBadgeText");
        var name = (TextBlock)view.FindName("StepNameText");
        Centered(step, badge);
        Centered(step, name);
        Assert(badge.FontFamily.Equals(name.FontFamily) && badge.FontSize == name.FontSize,
            "step text has inconsistent font metrics");
        var metrics = (WrapPanel)view.FindName("RoundMetrics");
        var chips = metrics.Children.OfType<FrameworkElement>().Where(c => c.IsVisible).ToList();
        Assert(chips.Count == 6, $"expected six live metrics, got {chips.Count}");
        foreach (var chip in chips)
        {
            Centered(chip, Descendants<HubIcon>(chip).Single());
            Centered(chip, Descendants<TextBlock>(chip).Single());
        }
    }

    private static void CheckMergedTurnAndSnapshots(string? output)
    {
        using var fixture = Phase1MainWindowFixture.Open(906, 1130, ThemeChoice.Light, railExpanded: false);
        var group = fixture.Group;
        var chat = fixture.ChatView;
        Assert(!group.ChatItems.Contains(fixture.TopicOnlyReply)
            && !group.ChatItems.OfType<FriendActivityBubbleViewModel>().Any(b => b.CurrentMessage == fixture.TopicOnlyReply),
            "folded topic reply leaked out above or below the collapsed thread bar");
        fixture.Root1.IsThreadFolded = false;
        group.RefreshChatStream();
        Assert(group.ChatItems.Count(item => ReferenceEquals(item, fixture.TopicOnlyReply)) == 1
            && !group.ChatItems.OfType<FriendActivityBubbleViewModel>().Any(b => b.CurrentMessage == fixture.TopicOnlyReply),
            "expanded plain topic reply was missing, duplicated, or invented snapshot data");
        fixture.Root1.IsThreadFolded = true;
        group.RefreshChatStream();
        var controls = group.TurnControls!;
        controls.SelectedTarget = controls.Targets.Single(t => t.View.AgentId == fixture.Bob.AgentId);
        var live = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.Member == fixture.Alice && !b.IsHistoricalSnapshot);
        Button TurnButton() => (Button)Descendants<FriendActivityBubbleView>(chat).Single(v => v.DataContext == live).FindName("TurnActionButton");
        void WaitTurn(string action, bool enabled)
        {
            var until = DateTime.UtcNow.AddSeconds(4);
            while ((controls.IsBusy || live.TurnAction != action) && DateTime.UtcNow < until) { Drain(); Thread.Sleep(5); }
            Drain();
            var button = TurnButton();
            var icon = Descendants<HubIcon>(button).Single(i => i.Name == "TurnActionIcon");
            Assert(icon.Parent is Border { Name: "TurnActionRing", ActualWidth: 20, ActualHeight: 20, BorderBrush: not null }
                && icon.Kind == (action.StartsWith("resum", StringComparison.Ordinal) ? "Play" : "Stop"),
                $"missing turn icon or circular stroke for {action}");
            var ring = (Border)icon.Parent;
            var bounds = VisualTreeHelper.GetContentBounds(icon);
            var center = icon.TranslatePoint(new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2), ring);
            // GetContentBounds includes the rounded stroke joins at the tip of the play triangle.
            Assert(!bounds.IsEmpty && Math.Abs(center.X - ring.ActualWidth / 2) < 0.2
                && Math.Abs(center.Y - ring.ActualHeight / 2) < 0.2, $"{icon.Kind} outline is off center: {center}");
            Assert(live.TurnAction == action && button.IsVisible && button.IsEnabled == enabled
                && System.Windows.Automation.AutomationProperties.GetName(button) == live.TurnTip,
                $"unexpected merged turn state: expected {action}, saw {live.TurnAction}, enabled={button.IsEnabled}");
        }
        WaitTurn("stop", true);
        InvokeButton(TurnButton());
        WaitTurn("stopping", false);
        fixture.ConfirmPause();
        WaitTurn("resume", true);
        fixture.CaptureWindow(output, "chat-paused.png");
        fixture.SetTheme(ThemeChoice.Dark);
        WaitTurn("resume", true);
        fixture.SetViewport(560, 1000, railExpanded: false);
        WaitTurn("resume", true);
        fixture.CaptureWindow(output, "chat-paused-dark.png");
        fixture.SetViewport(906, 1130, railExpanded: false);
        fixture.SetTheme(ThemeChoice.Light);
        InvokeButton(TurnButton());
        WaitTurn("resuming", false);
        Assert(fixture.ResumedSameTurn(), "resume did not use this round's stop receipt");

        // A separate attributed reply with no recorded outcome, plan, or usage.
        var source = Guid.NewGuid();
        var attr = new ActivityTurnAttribution(fixture.Bob.MembershipId!.Value, fixture.Bob.AgentId!.Value,
            ReceiverKeys.ActionId(source), source, fixture.Root1.MessageId, fixture.Root1.MessageId);
        var message = new MessageItemViewModel(fixture.Bob, "补充检查已提交，等待下一次运行。", fixture.Root1.CreatedAt.AddMinutes(2))
            { MessageId = Guid.NewGuid() };
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(fixture.ProjectId, fixture.BranchId,
            [attr], [new(message.MessageId.Value, attr)], [], []));
        group.DefaultTurnAnchorResolver.ApplySnapshotPage(new ChatActivitySnapshotPage(fixture.ProjectId, fixture.BranchId,
            [new ChatActivitySnapshotView { Attribution = attr, Sequence = 11, ObservedAt = message.CreatedAt }], false, 11));
        group.InsertTimelineChronologically(message, message.CreatedAt);
        group.RefreshChatStream();
        var list = ((ChatHistoryHost)chat.FindName("MessageHistory")).ActiveList!;
        list.ScrollIntoView(fixture.Root1);
        Drain();
        var old = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.CurrentMessage == message);
        var sparse = Descendants<FriendActivityBubbleView>(chat).Single(v => v.DataContext == old);
        Assert(((FrameworkElement)sparse.FindName("SnapshotBadge")).IsVisible && old.HasActivitySnapshot
            && !old.HasTurn && !old.HasRecordedUsage && !old.HasRuntimeMetrics && old.SnapshotStatus == Loc.T("Chat.Activity.SnapshotLabel")
            && !old.HasStep && !old.HasElapsed && old.RecordedSpeed is null,
            "snapshot without fields borrowed live state or invented metrics");
        fixture.SetViewport(906, 1250, railExpanded: false);
        fixture.CaptureWindow(output, "chat-snapshots.png");

        var gap = new ChatActivityPlanSnapshot("gap", null, message.CreatedAt, 3, 1, 0,
            [new() { Id = "a", Text = "A", Status = ReceiverWorkPlanStatuses.Pending },
             new() { Id = "b", Text = "B", Status = ReceiverWorkPlanStatuses.Completed },
             new() { Id = "c", Text = "C", Status = ReceiverWorkPlanStatuses.Pending }]);
        group.DefaultTurnAnchorResolver.ApplySnapshotPage(new ChatActivitySnapshotPage(fixture.ProjectId, fixture.BranchId,
            [new ChatActivitySnapshotView { Attribution = attr, Sequence = 12, Plan = gap }], false, 12));
        group.RefreshChatStream();
        Drain();
        Assert(old.StepBadge == "Step 2 of 3" && old.PlanFractionText == "1/3" &&
            ((TextBlock)sparse.FindName("StepNameText")).Text == "B", "completed count was mistaken for a step index");
    }

    private static void CheckQuotePresentation(string? output)
    {
        using var fixture = Phase1MainWindowFixture.Open(906, 1050, ThemeChoice.Light, railExpanded: false);
        var group = fixture.Group;
        var chat = fixture.ChatView;
        var list = ((ChatHistoryHost)chat.FindName("MessageHistory")).ActiveList!;
        var hint = (TextBlock)chat.FindName("ComposerPlaceholder");
        Assert(hint.IsVisible && hint.Text == "\u8f93\u5165\u6d88\u606f\uff0c@ \u63d0\u53ca\u597d\u53cb", "group placeholder mismatch");

        const string longText = "\u5ba1\u6279\u548c\u56de\u6267\u8981\u5206\u5f00\u68c0\u67e5\u3002\u8bf7\u5148\u786e\u8ba4\u65e7\u7248\u6d88\u606f\u4e5f\u80fd\u6309\u5b9e\u9645\u5bbd\u5ea6\u663e\u793a\u6458\u8981\uff0c\u7136\u540e\u518d\u6838\u5bf9\u6d45\u8272\u3001\u6df1\u8272\u4ee5\u53ca\u7a84\u7a97\u53e3\u4e0b\u7684\u6309\u94ae\u4f4d\u7f6e\u548c\u952e\u76d8\u7126\u70b9\u3002";
        var now = DateTimeOffset.Now;
        var source = new MessageItemViewModel(fixture.Bob, longText, now) { MessageId = Guid.NewGuid() };
        group.AppendTimeline(source, now);
        const string ending = "旧引用末尾 · 归档完成";
        var originalQuote = string.Join("\n", new[]
        {
            "审批和回执要分开检查，不能因为收到确认就提前更新任务结果。",
            "先核对分支里的消息顺序，再对照每个步骤的执行记录。遇到空步骤时，应保留原有位置。",
            "消息过长时，读者仍然需要快速定位到开头或末尾。保留当前阅读位置，再打开下一条记录。",
            "测试同一会话里的连续两轮执行。第一轮有四步，第二轮只有一步，分别交换状态和计划的到达顺序。",
            "切换语言后重新检查按钮和提示。所有历史数据都来自当时的记录，缺少字段时不填入当前值。",
            "输入区会同时保留回复目标和多条待发引用，发送前可以单独删除，发送失败后仍能恢复原先的顺序。",
            "宽窗与窄窗都需要确认长摘要按实际行宽截断，不能遮住末尾的关闭按钮。正常滚轮应继续滚动聊天区。",
            "最后回看折叠与展开状态，确认复制全部仍保留每一段引文、换行和原始标记。", ending
        });
        var wire = "> @石磐：\n> " + originalQuote.Replace("\n", "\n> ") + "\n\n这两项已加入回归清单。";
        var old = ContractMapping.ToMessage(new MessageView
        {
            MessageId = Guid.NewGuid(), ProjectId = fixture.ProjectId, ThreadId = Guid.NewGuid(), Kind = "text",
            AuthorPrincipalId = "local-user", AuthorName = "Exia", Body = wire, Mentions = [], Attachments = [], CreatedAt = now
        }, _ => null);
        group.AppendTimeline(old, now);
        group.RefreshChatStream();
        Drain();
        var live = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.Member == fixture.Alice && !b.IsHistoricalSnapshot);
        live.SelectEntry(0);
        var quoted = live.CurrentMessage!;
        group.QuoteCommand.Execute(quoted);
        group.Draft = "@\u524d\u7aef \u00b7 \u7075\u96c0 \u8bf7\u6838\u5bf9\u65e7\u7248\u5f15\u7528\u7684\u663e\u793a\u3002";
        InvokeButton((Button)chat.FindName("SendButton"));
        Drain();
        var sent = group.Items.OfType<MessageItemViewModel>().Last();
        Assert(sent != old && sent.DisplayQuotes.Single().SourceMessageId == quoted.MessageId && sent.DisplayBody.StartsWith("@\u524d\u7aef")
            && sent.Body.StartsWith("> ") && sent.IsStored, "composer did not deliver the full quote and separate the preview");
        list.ScrollIntoView(sent);
        Drain();
        Button QuoteFor(MessageItemViewModel message)
        {
            var row = (DependencyObject)list.ItemContainerGenerator.ContainerFromItem(message);
            return Descendants<Button>(row).Single(b => b.Name == "SentQuote");
        }
        var preview = old.DisplayQuotes.Single();
        Assert(preview.SourceMessageId is null && preview.AuthorName == "@石磐" && originalQuote.Length > 320
            && !preview.IsExpanded && old.DisplayBody == "这两项已加入回归清单。", "legacy quote was not compact");
        var oldRow = (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(old);
        var blue = Descendants<Border>(oldRow).Single(b => b.Name == "QuoteAccent");
        Assert(blue.IsVisible && blue.Background == chat.FindResource("Brush.Hero.Info"), "quote edge lost its info color");
        InvokeButton(QuoteFor(old));
        Drain();
        var expanded = Descendants<TextBox>(oldRow).Single(t => t.Name == "QuoteSourceText");
        Assert(expanded.IsVisible && expanded.IsReadOnly && expanded.Text.ReplaceLineEndings("\n") == originalQuote
            && expanded.Text.EndsWith(ending, StringComparison.Ordinal), "legacy quote tail was clipped or lost");
        string? copied = null;
        group.CopyToClipboard = value => copied = value;
        group.CopyCommand.Execute(old);
        Assert(copied == wire && old.Body == wire, "copying an expanded quote changed the wire Markdown");
        var outer = Descendants<ScrollViewer>(list).First();
        var scrollStart = outer.VerticalOffset;
        var textHost = Descendants<ScrollViewer>(expanded).Single();
        textHost.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
            { RoutedEvent = Mouse.MouseWheelEvent });
        Drain();
        Assert(outer.VerticalOffset > scrollStart || outer.ScrollableHeight <= scrollStart + 1,
            "the expanded quote consumed vertical scrolling");
        outer.ScrollToBottom();
        Drain();
        var tail = expanded.TranslatePoint(new Point(0, expanded.ActualHeight), outer);
        Assert(tail.Y > 0 && tail.Y <= outer.ViewportHeight + 1, "expanded quote ending not reachable");
        fixture.CaptureWindow(output, "quote-expanded.png");
        InvokeButton(QuoteFor(old));
        Drain();
        Assert(!preview.IsExpanded && !expanded.IsVisible, "legacy quote did not collapse");
        list.ScrollIntoView(sent);
        Drain();
        live.JumpToLatestCommand.Execute(null);
        Drain();
        InvokeButton(QuoteFor(sent));
        Drain();
        Assert(live.CurrentMessage == quoted, "known quote did not reveal its exact source in the friend bubble");
        var friendView = Descendants<FriendActivityBubbleView>(chat).Single(v => v.DataContext == live);
        var green = (Border)friendView.FindName("ReplyAccent");
        Assert(green.IsVisible && green.Background == chat.FindResource("Brush.Hero.Accent")
            && ((Button)friendView.FindName("BubbleQuoteButton")).IsVisible && quoted.QuoteJumpTargetId == fixture.Root2.MessageId,
            "the friend reply lost its direct jump target");
        list.ScrollIntoView(sent);
        Drain();

        group.ReplyCommand.Execute(source);
        group.QuoteCommand.Execute(old);
        group.QuoteCommand.Execute(source);
        Drain();
        var summary = (TextBlock)chat.FindName("ReplySummary");
        var close = (Button)chat.FindName("CancelReplyButton");
        var quotes = (ItemsControl)chat.FindName("ComposerQuotes");
        void CheckReferences(double width)
        {
            var host = (FrameworkElement)chat.FindName("ComposerCardHost");
            var reply = (FrameworkElement)chat.FindName("ComposerReply");
            var removals = Descendants<Button>(quotes).Where(b => b.IsVisible).ToList();
            Assert(Math.Abs(host.ActualWidth - width) <= 1
                && Math.Abs(host.TranslatePoint(new Point(host.ActualWidth / 2, 0), chat).X - chat.ActualWidth / 2) <= 1
                && Math.Abs(reply.ActualWidth - quotes.ActualWidth) <= 1
                && Math.Abs(reply.TranslatePoint(default, quotes).X) <= 1
                && reply.ActualWidth > width - 24 && reply.ActualWidth < width
                && removals.Count == 2, $"composer reference widths differ at {width} DIP");
            foreach (var button in removals.Append(close))
            {
                var center = button.TranslatePoint(new Point(button.ActualWidth / 2, button.ActualHeight / 2), host);
                Assert(button.IsEnabled && button.Focusable && Math.Abs(button.TranslatePoint(default, close).X) <= 1
                    && host.InputHitTest(center) is DependencyObject hit && (button == hit || button.IsAncestorOf(hit)),
                    "composer reference close button is clipped or occluded");
            }
        }
        CheckReferences(chat.ChatColumnWidth);
        fixture.SetViewport(1100, 1050, railExpanded: false);
        CheckReferences(ShellLayout.ComposerMaxWidth);
        var wide = summary.ActualWidth;
        Assert(summary.Text == longText && summary.Text.Length > 40 && quotes.Items.Count == 2 && hint.IsVisible,
            "reply summary was pre-truncated or combined composer previews disappeared");
        fixture.CaptureWindow(output, "quotes-light.png");
        fixture.SetViewport(560, 950, railExpanded: false);
        fixture.SetTheme(ThemeChoice.Dark);
        CheckReferences(chat.ChatColumnWidth);
        Assert(summary.ActualWidth < wide && summary.Text == longText && close.IsVisible
            && summary.TranslatePoint(new Point(summary.ActualWidth, 0), close).X <= 1,
            "narrow reply text did not yield to the cancel button");
        outer.ScrollToBottom();
        Drain();
        fixture.CaptureWindow(output, "quotes-dark.png");
        var language = AppLocalization.Current.Choice;
        try
        {
            AppLocalization.Current.Apply(LanguageChoice.EnUs);
            Drain();
            Assert(hint.IsVisible && hint.Text == "Write a message, @ to mention a friend" && hint.ActualWidth >= hint.DesiredSize.Width - 1,
                "English group placeholder is missing or clipped");
            fixture.CaptureWindow(output, "quotes-en.png");
        }
        finally { AppLocalization.Current.Apply(language); Drain(); }
        InvokeButton(Descendants<Button>(quotes).First(b => b.IsVisible));
        Drain();
        Assert(group.PendingQuotes.Count == 1 && group.ReplyTarget == source, "removing a quote changed the reply target");
        InvokeButton(close);
        Drain();
        Assert(group.ReplyTarget is null && group.PendingQuotes.Count == 1, "canceling the reply removed a quote");
    }

    private static void CheckChatContentNavigation(string? output)
    {
        using var fixture = Phase1MainWindowFixture.Open(width: 906, height: 1110, theme: ThemeChoice.Light, railExpanded: false);
        var chat = fixture.ChatView;
        var views = Descendants<FriendActivityBubbleView>(chat)
            .Where(view => view.DataContext is FriendActivityBubbleViewModel b && b.Member == fixture.Alice).ToList();
        var historical = views.Single(view => ((FriendActivityBubbleViewModel)view.DataContext).IsHistoricalSnapshot);
        var live = views.Single(view => !((FriendActivityBubbleViewModel)view.DataContext).IsHistoricalSnapshot);
        FlatShellChecks.AssertTraceHandleBelowDivider(chat);
        AssertFooterAlignment(live);
        fixture.CaptureWindow(output, "chat-light.png");
        InvokeButton((Button)historical.FindName("StepButton"));
        Drain();
        Assert(chat.ActivityFlyoutModel is { Plan.Total: 3, IsHistoricalRound: true }, "snapshot plan missing");
        fixture.CaptureWindowWithOpenPopup((Popup)chat.FindName("ActivityFlyout"), output, "chat-step.png");
        chat.CloseActivityFlyout(restoreFocus: true);
        Drain();

        var markers = Descendants<Button>((ItemsControl)live.FindName("HistorySegmentsBar")).ToArray();
        var bubble = (FriendActivityBubbleViewModel)live.DataContext;
        var card = bubble.HistoryEntries.Single(entry => entry.IsCard).Card!;
        static Border Shape(Button target) => (Border)target.Template.FindName("Marker", target);
        var positions = markers.Select(m => m.TranslatePoint(default, live).X).ToArray();
        Assert(!Shape(markers[2]).HasAnimatedProperties && Shape(markers[2]).ActualWidth == 19
            && markers[2].Template.FindName("LatestHint", markers[2]) is null,
            "selected latest item should only show the pill");
        Assert(markers[0].Focus() && markers[0].MoveFocus(new System.Windows.Input.TraversalRequest(
            System.Windows.Input.FocusNavigationDirection.Right)) && markers[1].IsKeyboardFocused,
            "right arrow did not move focus to the adjacent card");
        InvokeButton(markers[1]);
        Drain();
        Assert(bubble.CurrentHistoryCard == card && markers[1].IsKeyboardFocused, "card selection lost its target or focus");
        Assert(Shape(markers[1]).ActualWidth == 19 && Shape(markers[1]).CornerRadius.TopLeft == 4
            && Shape(markers[2]).ActualWidth == 7 && markers[2].Template.FindName("LatestHint", markers[2]) is null
            && markers.Select(m => m.TranslatePoint(default, live).X).SequenceEqual(positions),
            "selection moved neighboring markers or added a triangle");
        fixture.SetViewport(906, 1166, railExpanded: false);
        fixture.CaptureWindow(output, "chat-card.png");
        fixture.Shell.Settings.IsReducedMotion = false;
        InvokeButton(markers[2]);
        Drain();
        Assert(Shape(markers[2]).HasAnimatedProperties == !Motion.IsReduced, "history animation ignored motion preference");
        var until = DateTime.UtcNow.AddSeconds(2);
        while (Shape(markers[2]).ActualWidth != 19 && DateTime.UtcNow < until) { Drain(); Thread.Sleep(5); }
        Assert(Shape(markers[2]).ActualWidth == 19 && markers.Select(m => m.TranslatePoint(default, live).X).SequenceEqual(positions),
            "animated pill moved neighboring buttons or missed final width");
        fixture.Shell.Settings.IsReducedMotion = true;
        InvokeButton(markers[1]);
        Drain();
        Assert(!Shape(markers[1]).HasAnimatedProperties && Shape(markers[1]).ActualWidth == 19,
            "reduced motion retained the previous marker animation");
        var jump = (Button)live.FindName("LocateInChatButton");
        Assert(!jump.IsVisible, "a history card exposed the message locate action");
        InvokeButton(markers[2]);
        Drain();
        Assert(jump.IsVisible && Descendants<HubIcon>(jump).Any(icon => icon.Kind == "Chat") && jump.Focus(), "locate-in-chat action is not a focusable Chat icon");
        var language = AppLocalization.Current.Choice;
        try
        {
            AppLocalization.Current.Apply(LanguageChoice.EnUs);
            Drain();
            Assert(Equals(((TextBlock)chat.FindName("TraceShadeLabel")).Text, "Timeline")
                && ((TextBlock)chat.FindName("ComposerPlaceholder")).Text == "Write a message, @ to mention a friend"
                && Equals(jump.ToolTip, "Jump to message in conversation")
                && System.Windows.Automation.AutomationProperties.GetName(jump) == "Jump to message in conversation"
                && markers[1].ToolTip?.ToString()?.Contains("Card", StringComparison.Ordinal) == true,
                "English composer, history marker or locate-in-chat action did not update");
        }
        finally
        {
            AppLocalization.Current.Apply(language);
            Drain();
        }
        Guid? located = null;
        RoutedEventHandler locateCapture = (_, e) => located = ((MessageIdRoutedEventArgs)e).MessageId;
        chat.AddHandler(FriendActivityBubbleView.JumpToMessageRequestedEvent, locateCapture, handledEventsToo: true);
        try
        {
            InvokeButton(jump);
            Drain();
        }
        finally { chat.RemoveHandler(FriendActivityBubbleView.JumpToMessageRequestedEvent, locateCapture); }
        Assert(!chat.IsListMode && located == bubble.LocateMessageTargetId && located == fixture.Root2.MessageId,
            $"LocateInChatButton did not jump to the conversation anchor message: listMode={chat.IsListMode}, located={located}");

        InvokeButton(markers[1]);
        Drain();
        chat.NavigateToList(bubble.BuildListNavigationTarget());
        Drain();
        Assert(chat.IsListMode && chat.LastListNavigationTarget?.InteractionId == card.InteractionId
            && fixture.ListSurface.VisibleRows.Contains(card) && card.IsListExpanded, "list did not reveal the selected history card");

        fixture.SwitchToChatTab();
        CheckRoundOrder(fixture, workFirst: true);
    }

    private static void CheckRoundOrder(Phase1MainWindowFixture fixture, bool workFirst)
    {
        var chat = fixture.ChatView;
        var alice = fixture.Alice;
        var group = fixture.Group;
        var bubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.Member == alice && !b.IsHistoricalSnapshot);
        var view = Descendants<FriendActivityBubbleView>(chat).Single(v => v.DataContext == bubble);
        InvokeButton((Button)view.FindName("StepButton"));
        Drain();
        var open = chat.ActivityFlyoutModel;
        Assert(open is { Plan.Total: 4, CanPopOut: true }, "live plan did not open");
        var original = open!.Plan!;
        var now = DateTimeOffset.UtcNow;
        var action = ReceiverKeys.ActionId(Guid.NewGuid());
        void SendWork(int revision, IReadOnlyList<ReceiverWorkPlanEntry> entries)
        {
            group.Work.Apply(new ReceiverWorkListView
            {
                ProjectId = fixture.ProjectId,
                Items = [new ReceiverWorkView
                {
                    AgentId = alice.AgentId!.Value, AgentName = alice.Name, MembershipId = alice.MembershipId!.Value,
                    BranchId = fixture.BranchId, SessionKey = original.SessionKey, Revision = revision, ReceivedAt = now, Current = true,
                    Snapshot = new ReceiverWorkSnapshot { UpdatedAt = now, Files = [], Plan = entries, Steps = [] }
                }]
            }, new Dictionary<Guid, WorkOwner> { [alice.AgentId.Value] = original.Owner });
            Drain();
        }
        void NextWork() => SendWork(4, [new ReceiverWorkPlanEntry
            { Id = "p1", Text = "New round", Status = ReceiverWorkPlanStatuses.InProgress }]);

        // Work can change within the active round without any new status report.
        SendWork(3, original.Entries.Select(step => new ReceiverWorkPlanEntry
        {
            Id = step.Id, Text = step.IsLast ? "Updated in place" : step.Text, Status = step.Status
        }).ToArray());
        Assert(open.Plan?.Current?.Text == "Updated in place", "same-round work did not reach the open plan");
        if (workFirst)
        {
            NextWork();
            group.RefreshChatStream();
            Drain();
            Assert(group.Work.FindPlan(alice.AgentId!.Value)?.Total == 1 && open.Plan?.Total == 4
                && open.Plan.Current?.Text == "Updated in place" && bubble.StepBadge == "Step 4 of 4",
                "a replacement Work plan overwrote the prior round before ActiveTurn arrived");
        }
        var nextStatus = new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = action, StartedAt = now },
            ReportedAt = now, ExpiresAt = now.AddMinutes(5)
        };
        void Report(ReceiverStatusView status)
        {
            alice.UpdateReceiver(ReceiverStatusViewModel.From(status, true, now));
            group.RefreshChatStream();
            Drain();
        }
        Report(nextStatus);
        var next = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.ActionId == action);
        var list = ((ChatHistoryHost)chat.FindName("MessageHistory")).ActiveList!;
        list.ScrollIntoView(next);
        list.UpdateLayout();
        Drain();
        if (!workFirst)
        {
            var statusOnly = Descendants<FriendActivityBubbleView>(chat).Single(v => v.DataContext == next);
            Assert(!next.HasStep && !next.CanLocateInChat && !((Button)statusOnly.FindName("LocateInChatButton")).IsVisible,
                "status-only round reused the old plan or exposed an untargeted locate action");
            NextWork();
        }
        var popup = (FrameworkElement)chat.FindName("ActivityFlyoutContent");
        Assert(chat.ActivityFlyoutModel == open && open is { IsHistoricalRound: true, CanPopOut: false, Plan.Total: 4 }
            && open.Plan.Current?.Text == "Updated in place" && bubble.Plan?.Total == 4
            && !((Button)popup.FindName("FlyoutPopOut")).IsVisible, "open Step popup did not stay with its original round");
        Assert(next.Plan?.Current?.Text == "New round" && next.StepBadge == "Step 1 of 1",
            "new round did not receive its own Work plan");
        chat.CloseActivityFlyout(restoreFocus: false);
        Drain();
        list.ScrollIntoView(next);
        list.UpdateLayout();
        Drain();
        var nextView = Descendants<FriendActivityBubbleView>(chat).Single(v => v.DataContext == next);
        Assert(((Button)nextView.FindName("StepButton")).IsVisible && !next.CanLocateInChat
            && !((Button)nextView.FindName("LocateInChatButton")).IsVisible, "Step-only bubble exposed an untargeted locate action");

        SendWork(5, [new ReceiverWorkPlanEntry { Id = "rewrite", Text = "Replacement", Status = ReceiverWorkPlanStatuses.InProgress }]);
        Assert(next.Plan?.Current?.Id == "p1", "unconfirmed full replacement applied too soon");
        Report(nextStatus with { ReportedAt = now.AddSeconds(1) });
        Assert(next.Plan?.Current?.Id == "rewrite", "confirmed same-round plan replacement stayed blocked");
    }

    private static void CheckMixedFont(FontFamily font, string chinese, string english)
    {
        Assert(font.FamilyMaps.Count == 2 && font.FamilyMaps[0].Target.StartsWith(chinese + ",", StringComparison.Ordinal)
            && font.FamilyMaps[1].Target.StartsWith(english + ",", StringComparison.Ordinal),
            "the mixed script font maps did not reach the control");
        // A Windows installation without the Chinese language pack can only check the maps.
        if (chinese != "SimSun") return;
        var sample = new TextBlock { FontFamily = font, FontSize = 16, Text = "汉字，Code123" };
        sample.Measure(new Size(280, 40));
        sample.Arrange(new Rect(0, 0, 280, 40));
        new RenderTargetBitmap(280, 40, 96, 96, PixelFormats.Pbgra32).Render(sample);
        static IEnumerable<GlyphRun> Glyphs(Drawing? drawing)
        {
            if (drawing is GlyphRunDrawing glyph) yield return glyph.GlyphRun;
            if (drawing is DrawingGroup group)
                foreach (var child in group.Children)
                    foreach (var run in Glyphs(child)) yield return run;
        }
        var runs = Glyphs(VisualTreeHelper.GetDrawing(sample)).ToList();
        foreach (var (text, expected) in new[] { ("汉字，", chinese), ("Code123", english) })
            Assert(text.All(c => runs.Any(run => run.Characters?.Contains(c) == true &&
                run.GlyphTypeface.FamilyNames.Values.Contains(expected))), $"mixed glyphs did not use {expected}");
    }

    private static string ChineseChoice(FontPreference font) => font.Families.Contains("SimSun") ? "SimSun" : "Segoe UI";

    internal static void CheckFontSettings(Phase1MainWindowFixture fixture, string? output)
    {
        var shell = fixture.Shell;
        var settings = shell.Settings;
        var body = Descendants<SelectableMessage>(fixture.ChatView).First(item => item.Name == "BodyText" && item.IsVisible);
        shell.AllSettings.Category = SettingsCategory.Appearance;
        var window = new HarnessHub.Client.Views.Settings.AllSettingsWindow(shell, _ => { })
            { ShowActivated = true, ShowInTaskbar = false };
        window.Show();
        try
        {
            Drain();
            var options = (ItemsControl)window.FindName("FontOptions");
            var nav = (RadioButton)window.FindName("FirstCategory");
            var pickers = Descendants<ComboBox>(options).Where(c => c.Name == "FamilyPicker" && c.IsVisible).ToArray();
            var chinese = Descendants<ComboBox>(options).Where(c => c.Name == "ChineseFamilyPicker" && c.IsVisible).ToArray();
            var han = ChineseChoice(settings.MenuFont);
            var legacy = new FontPreference("Settings.MenuFont", 13);
            legacy.Restore("Consolas", 15);
            Assert(legacy.ChineseFamily == "Consolas" && legacy.Family == "Consolas" && legacy.Size == 15,
                "a legacy font selection did not migrate");
            legacy.Restore("Arial", 16, string.Empty);
            Assert(legacy.ChineseFamily == "" && legacy.Family == "Arial", "explicit Chinese system choice was overwritten");
            var inputs = Descendants<ToggleButton>(options).Where(c => c.Name == "SizeToggle").ToArray();
            Assert(pickers.Length == 3 && chinese.Length == 3 && inputs.Length == 3 && pickers.Concat(chinese).All(c => c.SelectedIndex == 0),
                "font settings did not start on the system choice");
            Phase1MainWindowFixture.SaveElement(window, output, "fonts-default.png");
            void SelectSize(int index, double size)
            {
                var field = Descendants<HarnessHub.Client.Views.Settings.FontSizePicker>(options).ElementAt(index);
                var popup = (Popup)field.FindName("SizePopup");
                var toggle = (IToggleProvider)new ToggleButtonAutomationPeer(inputs[index]).GetPattern(PatternInterface.Toggle)!;
                SettingsUsabilityChecks.OpenPicker(inputs[index], popup, toggle.Toggle, $"font settings {index} size {size}");
                var presets = (UniformGrid)field.FindName("Presets");
                var choice = presets.Children.OfType<Button>().Single(button => Equals(button.Content, size));
                ((IInvokeProvider)new ButtonAutomationPeer(choice).GetPattern(PatternInterface.Invoke)!).Invoke();
                Drain();
            }
            var code = (FontFamily)window.FindResource("Font.Code");
            SelectSize(0, 15);
            pickers[0].SelectedItem = "Consolas";
            Drain();
            Assert(nav.FontSize == 15 && nav.FontFamily.FamilyMaps[0].Target == ((FontFamily)window.FindResource("Font.Ui")).Source
                && body.FontSize == 14.5 && settings.TimelineFont.Size == 13, "English font changed another preference");
            chinese[0].SelectedItem = han;
            chinese[1].SelectedItem = han;
            chinese[2].SelectedItem = han;
            Drain();
            CheckMixedFont(nav.FontFamily, han, "Consolas");
            SelectSize(1, 16);
            pickers[1].SelectedItem = "Arial";
            SelectSize(2, 14);
            pickers[2].SelectedItem = "Consolas";
            Drain();
            CheckMixedFont(body.Document.FontFamily, han, "Arial");
            CheckMixedFont((FontFamily)window.FindResource("Font.TimelineBody"), han, "Consolas");
            Assert(body.FontSize == 16 && ReferenceEquals(body.Document.FontFamily, body.FontFamily) && body.LineHeight >= 25
                && settings.TimelineFont.Size == 14 && nav.FontSize == 15, "font choices were coupled or stale");
            Assert(Equals(code, window.FindResource("Font.Code")), "a font switch replaced the code font");
            Phase1MainWindowFixture.SaveElement(window, output, "fonts-independent.png");
            SelectSize(1, 14.5);
            Assert(body.FontSize == 14.5 && settings.ChatFont.Size == 14.5 && nav.FontSize == 15
                && settings.TimelineFont.Size == 14, "restoring the chat default must update only the message body");
            window.Width = 560;
            Drain();
            Assert(pickers.Concat(chinese).All(picker => picker.ActualWidth >= 110), "font selection collapsed at minimum settings width");
            Phase1MainWindowFixture.SaveElement(window, output, "fonts-narrow.png");
            foreach (var font in settings.TextFonts)
            {
                Assert(!Descendants<Button>(options).Any(b => b.Command == font.ResetSize),
                    "appearance should not expose the removed reset action");
                font.ResetSize.Execute(null);
                Assert(font.Family.Length > 0 && font.ChineseFamily == han, "size reset cleared a font selection");
                font.ChineseFamily = string.Empty;
                font.Family = string.Empty;
            }
            Drain();
            Assert(body.FontSize == 14.5 && nav.FontSize == 13 && settings.TimelineFont.Size == 13,
                "the three sizes did not reset independently");
        }
        finally { window.Close(); Drain(); }
    }

    private static void CheckUnifiedShellFolderAndThemes(string? output)
    {
        using var fixture = Phase1MainWindowFixture.Open(width: 1400, height: 1150, theme: ThemeChoice.Light, railExpanded: true);
        var window = fixture.Window;
        var chat = fixture.ChatView;
        var group = fixture.Group;
        CheckFontSettings(fixture, output);

        // 1. Real attribution + snapshot + timeline activity RPCs ran!
        Assert(fixture.AttributionLoader.Reads >= 1, "unified MainWindow fixture did not query IAdminService.GetActivityAttributionsAsync");
        Assert(fixture.SnapshotLoader.Reads >= 1, "unified MainWindow fixture did not query IAdminService.GetChatActivitySnapshotsAsync");
        var aliceBubbles = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Where(b => b.AgentId == fixture.Alice.AgentId).ToList();
        var aliceR1Snap = aliceBubbles.Single(b => b.IsHistoricalSnapshot);
        var aliceR2Live = aliceBubbles.Single(b => !b.IsHistoricalSnapshot);
        var bobBubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == fixture.Bob.AgentId);
        var daveBubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == fixture.Dave.AgentId);

        Assert(aliceR1Snap.AnchorRootMessageId == fixture.Root1.MessageId && aliceR1Snap.IsHistoricalBackgroundRunning
            && aliceR1Snap.HasPlanProgress && aliceR1Snap.PlanFractionText == "1/3" && aliceR1Snap.RealToolCount == 2
            && aliceR1Snap.HasActivitySnapshot && aliceR1Snap.SnapshotStatus == "已回复" && aliceR1Snap.HasElapsed
            && aliceR1Snap.HasRecordedUsage && aliceR1Snap.RecordedUsageSamples.Count == 2
            && !aliceR1Snap.ShowsContextRing && !aliceR1Snap.HasLiveContext && !aliceR1Snap.HasLiveThroughput && !aliceR1Snap.HasTurn
            && !aliceR1Snap.HasModelSpeed && aliceR1Snap.AvatarConnection is null,
            $"Alice Round 1 historical snapshot under Root 1 failed snapshot/tool/usage verification or leaked live metrics: plan={aliceR1Snap.PlanFractionText}, tools={aliceR1Snap.RealToolCount}, usage={aliceR1Snap.RecordedUsageSamples.Count}, turn={aliceR1Snap.HasTurn}");
        Assert(bobBubble.AnchorRootMessageId == fixture.Root1.MessageId && !bobBubble.IsHistoricalSnapshot
            && bobBubble.ShowsContextRing && bobBubble.HasLiveContext && bobBubble.HasLiveThroughput && bobBubble.HasTurn,
            "Bob live bubble under Root 1 missing anchor or migrated live metrics");
        Assert(aliceR2Live.AnchorRootMessageId == fixture.Root2.MessageId && !aliceR2Live.IsHistoricalSnapshot
            && aliceR2Live.ShowsContextRing && aliceR2Live.HasLiveContext && aliceR2Live.HasLiveThroughput
            && aliceR2Live.HasModelSpeed && aliceR2Live.HasTurn && aliceR2Live.TotalEntryCount == 3
            && aliceR2Live.StepBadge == "Step 4 of 4" && aliceR2Live.RealToolCount == 3
            && aliceR2Live.RealSubagentCount == 1 && aliceR2Live.RealBackgroundCommandCount == 1,
            $"Alice Round 2 live bubble under Root 2 missing controls: anchor={aliceR2Live.AnchorRootMessageId == fixture.Root2.MessageId}, hist={aliceR2Live.IsHistoricalSnapshot}, ring={aliceR2Live.ShowsContextRing}, ctx={aliceR2Live.HasLiveContext}, tps={aliceR2Live.HasLiveThroughput}, speed={aliceR2Live.HasModelSpeed}, turn={aliceR2Live.HasTurn}, entries={aliceR2Live.TotalEntryCount}, step='{aliceR2Live.StepBadge}', tools={aliceR2Live.RealToolCount}, sub={aliceR2Live.RealSubagentCount}, bg={aliceR2Live.RealBackgroundCommandCount}");
        Assert(daveBubble.AnchorRootMessageId == fixture.Root2.MessageId && daveBubble.ShowsCompactPendingActions
            && daveBubble.PendingHasExpandableDetails && !daveBubble.ShowsPendingExpandedArea && !daveBubble.HasBubbleSurface,
            "Dave pending-only approval did not anchor under Root 2 as an expandable compact horizontal row without empty white bubble");

        // 2. Verify BOTH user roots AND new/old snapshots + live controls are realized cleanly in the 1400x920 viewport!
        window.UpdateLayout();
        Drain();
        var readingArea = (FrameworkElement)chat.FindName("ReadingArea");
        var readingHeight = readingArea.ActualHeight;
        var historyHost = (ChatHistoryHost)chat.FindName("MessageHistory");
        var listBox = historyHost.ActiveList ?? throw new InvalidOperationException("ChatHistoryHost ActiveList missing");
        listBox.UpdateLayout();
        Drain();
        var root1Container = listBox.ItemContainerGenerator.ContainerFromItem(fixture.Root1) as FrameworkElement;
        var root2Container = listBox.ItemContainerGenerator.ContainerFromItem(fixture.Root2) as FrameworkElement;
        Assert(root1Container is not null && root2Container is not null,
            $"both user roots must be realized in viewport (count={listBox.Items.Count}, r1Gen={root1Container is not null}, r2Gen={root2Container is not null}, readingH={readingHeight:F1})");
        var root1Top = root1Container!.TranslatePoint(new Point(0, 0), readingArea).Y;
        var root2Bottom = root2Container!.TranslatePoint(new Point(0, root2Container.ActualHeight), readingArea).Y;
        Assert(root1Top >= -2 && root2Bottom <= readingHeight + 2,
            $"dual-anchor snapshot scene cropped out of viewport: root1Top={root1Top:F1}, root2Bottom={root2Bottom:F1}, viewportH={readingHeight:F1}");

        // 2b. Verify redesigned activity bubble controls on live Alice R2 vs historical Alice R1:
        //     - Classic clickable Step N of M beside status (opens THIS round's real plan — live 4-step vs historical 3-step!)
        //     - Stop/Continue icon immediately follows Step on current live round ONLY, preserving AutomationProperties.Name
        //     - Tools / Subagents / Background tasks use icon+count and reuse original ActivityFlyout / SubagentActivityWindow / CommandActivityWindow entries
        //     - Generic "展开详情" and separate numbered history row are gone; body left/right arrows & history markers work!
        var bubbleViews = Descendants<FriendActivityBubbleView>(chat).ToList();
        var r2View = bubbleViews.Single(v => ReferenceEquals(v.DataContext, aliceR2Live));
        var r1View = bubbleViews.Single(v => ReferenceEquals(v.DataContext, aliceR1Snap));

        var r2Status = (FrameworkElement)r2View.FindName("LiveStatusPill");
        var r2StepBtn = (Button)r2View.FindName("StepButton");
        var r2TurnBtn = (Button)r2View.FindName("TurnActionButton");
        var r2ToolsBtn = (Button)r2View.FindName("ToolsCountButton");
        var r2SubBtn = (Button)r2View.FindName("SubagentsCountButton");
        var r2BgBtn = (Button)r2View.FindName("BackgroundTasksCountButton");
        var r2Segs = (ItemsControl)r2View.FindName("HistorySegmentsBar");
        var r1StepBtn = (Button)r1View.FindName("StepButton");
        var r1TurnBtn = (Button)r1View.FindName("TurnActionButton");
        var r1ToolsBtn = (Button)r1View.FindName("ToolsCountButton");

        Assert(((FrameworkElement)r2View.FindName("BubbleContextRing")).IsVisible
            && r2Status.IsVisible && r2StepBtn.IsVisible && ((TextBlock)r2View.FindName("StepBadgeText")).Text == "Step 4 of 4"
            && r2TurnBtn.IsVisible && !string.IsNullOrWhiteSpace(System.Windows.Automation.AutomationProperties.GetName(r2TurnBtn))
            && r2ToolsBtn.IsVisible && r2SubBtn.IsVisible && r2BgBtn.IsVisible && r2Segs.IsVisible
            && ((FrameworkElement)r2View.FindName("LiveContextMetric")).IsVisible
            && ((FrameworkElement)r2View.FindName("LiveThroughputMetric")).IsVisible
            && r2View.FindName("ToggleDetailsButton") is null && r2View.FindName("InBubbleHistoryBar") is null,
            "live Alice R2 view missing redesigned Step/Turn/icon+count/segments controls or still has retired ToggleDetails/InBubbleHistoryBar");

        var process = (FrameworkElement)r2View.FindName("ProcessFooter");
        Assert(process.IsAncestorOf(r2StepBtn) && process.IsAncestorOf(r2Status) && process.IsAncestorOf(r2TurnBtn)
            && process.IsAncestorOf((FrameworkElement)r2View.FindName("ModelSpeedIcon")),
            "process controls must be inside the bubble footer");
        static void CheckSpeedIcon(FriendActivityBubbleView view, string expected)
        {
            var speed = (FrameworkElement)view.FindName("LiveThroughputMetric");
            Assert(speed.IsVisible && Descendants<HubIcon>(speed).Single().Kind == expected
                && Descendants<HubIcon>(view).Count(icon => icon.IsVisible && icon.Kind is "Speedometer" or "LightningFast" or "LightningUltrafast") == 1,
                "throughput must have one icon matching the confirmed service tier");
        }
        CheckSpeedIcon(r2View, "LightningFast");
        CheckSpeedIcon(bubbleViews.Single(v => v.DataContext == bobBubble), "Speedometer");
        // 2026-12-13 用户：“工作中这个按钮触发区域只有中间的按钮才是，其他地方不会触发点击，仅作为显示”：
        // 状态文字和停止 / 继续按钮仍在同一个药丸里，但文字不再属于可点的按钮。
        var r2Pill = (FrameworkElement)r2View.FindName("TurnStatusPill");
        var statusRight = r2Pill.TranslatePoint(new Point(r2Pill.ActualWidth, 0), r2View).X;
        var stepLeft = r2StepBtn.TranslatePoint(new Point(0, 0), r2View).X;
        var stepName = (TextBlock)r2View.FindName("StepNameText");
        Assert(r2Pill.IsAncestorOf(r2Status) && r2Pill.IsAncestorOf(r2TurnBtn) && !r2TurnBtn.IsAncestorOf(r2Status)
            && stepLeft >= statusRight - 2 && stepName.IsVisible
            && stepName.Text == aliceR2Live.Plan?.Current?.Text
            && r2ToolsBtn.TranslatePoint(default, process).Y >= r2Pill.TranslatePoint(new Point(0, r2Pill.ActualHeight), process).Y - 1,
            "status and action were not combined in one display pill or the metrics were not on their own row");

        Assert(!((FrameworkElement)r1View.FindName("BubbleContextRing")).IsVisible
            && r1StepBtn.IsVisible && ((TextBlock)r1View.FindName("StepBadgeText")).Text == "Step 2 of 3"
            && !r1TurnBtn.IsVisible
            && !((FrameworkElement)r1View.FindName("LiveContextMetric")).IsVisible
            && !((FrameworkElement)r1View.FindName("LiveThroughputMetric")).IsVisible
            && ((FrameworkElement)r1View.FindName("SnapshotBadge")).IsVisible,
            "historical Alice R1 snapshot view missing Step 2 of 3 or leaked live ring/stop/metrics");

        var content = (FrameworkElement)chat.FindName("ActivityFlyoutContent");
        void OpenStep(string stepId)
        {
            InvokeButton(Descendants<Button>(content).Single(b => b.Name == "StepRow"
                && b.DataContext is WorkPlanEntryViewModel step && step.Id == stepId));
            Drain();
        }

        // Real click on LIVE Round 2 Step 4 of 4 -> opens classic ActivityFlyout with Round 2's 4 live steps!
        Assert(r2StepBtn.IsAncestorOf(stepName) && stepName.FontSize < ((SelectableMessage)r2View.FindName("BodyText")).FontSize
            && r2StepBtn.InputHitTest(stepName.TranslatePoint(new Point(stepName.ActualWidth / 2, stepName.ActualHeight / 2), r2StepBtn)) == stepName,
            "step name is outside the clickable plan button");
        InvokeButton(r2StepBtn);
        Drain();
        Assert(chat.ActivityFlyoutModel is { IsPlanMode: true, IsHistoricalRound: false, CanPopOut: true, Plan.Total: 4 },
            $"clicking live R2 Step did not open R2 4-step live plan (model={chat.ActivityFlyoutModel?.Plan?.Total})");
        Assert(aliceR2Live.AttributedTimelineActivities.Any(a => a.PlanEntryId == "p2"), "missing live adjacent-step activity");
        OpenStep("p1");
        Assert(chat.ActivityFlyoutModel is { Entry.Id: "p1", ShowsEmpty: true }
            && ((FrameworkElement)content.FindName("FlyoutEmpty")).IsVisible
            && ((ItemsControl)content.FindName("ActivityItems")).Items.Count == 0,
            "live empty step borrowed the adjacent step's activity");
        InvokeButton((Button)content.FindName("FlyoutBack"));
        Drain();
        OpenStep("p4");
        Assert(chat.ActivityFlyoutModel is { Entry.Id: "p4", Entry.Items.Count: 1 } current
            && current.Entry.Items.Single().Id == "timeline-p4" && !current.ShowsEmpty,
            "current step did not recover its own attributed tool");
        InvokeButton((Button)content.FindName("FlyoutBack"));
        Drain();
        OpenStep("p2");
        Assert(chat.ActivityFlyoutModel is { Entry.Id: "p2", Entry.Items.Count: 2 }, "active plan step content mismatch");
        chat.CloseActivityFlyout(restoreFocus: false);
        Drain();

        Assert(((TextBlock)chat.FindName("ComposerPlaceholder")).Text == group.ComposerHint, "unexpected composer hint");

        // Real click on HISTORICAL Round 1 Step 2 of 3 -> opens Round 1's own 3-step plan (NEVER Round 2's 4 steps)!
        r1StepBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Drain();
        Assert(chat.ActivityFlyoutModel is { IsPlanMode: true, IsHistoricalRound: true, CanPopOut: false, Plan.Total: 3 }
            && chat.ActivityFlyoutModel.Plan.Entries[0].Text == "定位令牌并发刷新竞态",
            $"clicking historical R1 Step did not open R1's own 3-step plan (total={chat.ActivityFlyoutModel?.Plan?.Total})");
        OpenStep("r1p3");
        Assert(chat.ActivityFlyoutModel is { Entry.Id: "r1p3", ShowsEmpty: true }
            && ((FrameworkElement)content.FindName("FlyoutEmpty")).IsVisible,
            "empty historical step borrowed another step's activities");
        InvokeButton((Button)content.FindName("FlyoutBack"));
        Drain();
        OpenStep("r1p1");
        Assert(chat.ActivityFlyoutModel?.Entry?.Items.Single().Id == "act-read-1",
            "historical step did not isolate its own activity");
        chat.CloseActivityFlyout(restoreFocus: false);
        Drain();

        // Real click on historical R1 Tools icon+count -> opens R1's 2 attributed tools in ActivityFlyout!
        r1ToolsBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Drain();
        Assert(chat.ActivityFlyoutModel is { IsActivityMode: true, IsHistoricalRound: true, HasItems: true, Entry.Items.Count: 2 },
            $"clicking R1 tools count did not open R1's 2 attributed tools (items={chat.ActivityFlyoutModel?.Entry?.Items.Count})");
        chat.CloseActivityFlyout(restoreFocus: false);
        Drain();

        // Real click on Subagents icon+count -> opens original SubagentActivityWindow!
        var subTaskKey = aliceR2Live.SubagentTasks[0].Key;
        r2SubBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Drain();
        var subWin = SubagentActivityWindow.FindOpen(group.Background, subTaskKey);
        Assert(subWin is { IsVisible: true }, "clicking SubagentsCountButton did not open original SubagentActivityWindow");
        subWin!.Close();
        Drain();

        // Real click on BackgroundTasks icon+count -> opens original CommandActivityWindow!
        var cmdTaskKey = aliceR2Live.BackgroundCommandTasks[0].Key;
        r2BgBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Drain();
        var cmdWin = CommandActivityWindow.FindOpen(group.Background, cmdTaskKey);
        Assert(cmdWin is { IsVisible: true }, "clicking BackgroundTasksCountButton did not open original CommandActivityWindow");
        cmdWin!.Close();
        Drain();

        // Real click on history marker #2 (settled card) -> switches Alice R2 body to settled card, then back to latest!
        var r2SegButtons = Descendants<Button>(r2Segs).ToList();
        Assert(r2SegButtons.Count == 3, $"expected 3 history markers on Alice R2, got {r2SegButtons.Count}");
        InvokeButton(r2SegButtons[1]);
        Drain();
        Assert(aliceR2Live.HasCurrentHistoryCard && aliceR2Live.HistoryEntries[1].IsSelected,
            "clicking history marker #2 on Alice R2 did not switch to settled card");
        InvokeButton(r2SegButtons[2]);
        Drain();
        Assert(aliceR2Live.IsViewingLatest && aliceR2Live.HasCurrentMessage,
            "clicking history marker #3 on Alice R2 did not return to latest message");

        var avatarBtn = (Button)r2View.FindName("FriendAvatarButton");
        var authorText = (TextBlock)r2View.FindName("AuthorNameText");
        var bubbleSurface = (Border)r2View.FindName("BubbleSurface");
        Assert(avatarBtn.ContextMenu is not null && authorText.ContextMenu is not null && bubbleSurface.ContextMenu is not null,
            "MemberMenu or message context menu missing on activity bubble");
        avatarBtn.ContextMenu!.PlacementTarget = avatarBtn;
        avatarBtn.ContextMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        Assert(avatarBtn.ContextMenu.Items.Count > 0, "MemberMenu.Build produced empty avatar context menu");
        authorText.ContextMenu!.PlacementTarget = authorText;
        authorText.ContextMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        Assert(authorText.ContextMenu.Items.Count > 0, "MemberMenu.Build produced empty author-name context menu");
        bubbleSurface.ContextMenu!.PlacementTarget = bubbleSurface;
        bubbleSurface.ContextMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        Assert(bubbleSurface.ContextMenu.Items.Count >= 2, "BubbleSurface message context menu missing Reply/Quote/Copy");

        // 3. Verify centered composer + 48 DIP bubble avatars + ALL 5 retained composer controls!
        var inputField = (FrameworkElement)chat.FindName("InputField");
        var composerHost = (FrameworkElement)chat.FindName("ComposerCardHost");
        var composerLeft = composerHost.TranslatePoint(new Point(0, 0), chat).X;
        var composerRight = chat.ActualWidth - (composerLeft + composerHost.ActualWidth);
        Assert(Math.Abs(composerHost.ActualWidth - ShellLayout.ComposerMaxWidth) <= 1 && Math.Abs(inputField.ActualWidth - ShellLayout.ComposerMaxWidth) <= 1
            && composerHost.ActualWidth < chat.ChatColumnWidth - 50
            && Math.Abs(composerLeft - composerRight) <= 4,
            $"wide composer not widened & centered to {ShellLayout.ComposerMaxWidth} DIP: hostW={composerHost.ActualWidth:F1}, inputW={inputField.ActualWidth:F1}, colW={chat.ChatColumnWidth:F1}, left={composerLeft:F1}, right={composerRight:F1}");
        var firstBubbleAvatar = Descendants<Avatar>(r2View).First(a => a.IsVisible);
        var r2ContextRing = (FrameworkElement)r2View.FindName("BubbleContextRing");
        Assert(Math.Abs(firstBubbleAvatar.Size - 48) < 0.5 && Math.Abs(firstBubbleAvatar.ActualWidth - 48) <= 1
            && Math.Abs(r2ContextRing.ActualWidth - 56) <= 1,
            $"bubble avatar/ring not restored to 48/56 DIP: avatar={firstBubbleAvatar.Size}/{firstBubbleAvatar.ActualWidth:F1}, ring={r2ContextRing.ActualWidth:F1}");

        var modelBtn = (FrameworkElement)chat.FindName("ModelButton");
        var permBtn = (FrameworkElement)chat.FindName("SessionPermissionsButton");
        var attachBtn = (FrameworkElement)chat.FindName("AttachFileButton");
        var broadcastBtn = (FrameworkElement)chat.FindName("BranchNotifyButton");
        var sendBtn = (FrameworkElement)chat.FindName("SendButton");
        Assert(modelBtn.IsVisible && permBtn.IsVisible && attachBtn.IsVisible && broadcastBtn.IsVisible && sendBtn.IsVisible,
            $"retained composer controls missing in full MainWindow: model={modelBtn.IsVisible}, perm={permBtn.IsVisible}, attach={attachBtn.IsVisible}, broadcast={broadcastBtn.IsVisible}, send={sendBtn.IsVisible}");

        // 4. Verify retired elements are removed/collapsed, zero leftover empty space, & HeaderTools clear CaptionButtons.
        var overview = (FrameworkElement)window.FindName("OverviewPane");
        var overviewCol = (ColumnDefinition)window.FindName("OverviewColumn");
        var overviewGap = (ColumnDefinition)window.FindName("OverviewGap");
        var barSessionNotice = (FrameworkElement)chat.FindName("BarSessionNotice");
        var webDraftPanel = (FrameworkElement)chat.FindName("WebDraftCardsPanel");
        Assert(chat.FindName("PanelToggleButton") is null, "retired PanelToggleButton must be removed");
        Assert(chat.FindName("ActivityBar") is null, "retired bottom ActivityBar must be removed");
        Assert(overview.Visibility == Visibility.Collapsed && !fixture.Shell.ShowsTilesToggle && !fixture.Shell.IsTilesVisible,
            "retired floating OverviewPane tiles must stay collapsed");
        Assert(chat.BodyInsetRight == 0 && overviewCol.ActualWidth <= 0.5 && overviewGap.ActualWidth <= 0.5,
            $"retired right overview column left empty width: inset={chat.BodyInsetRight:F1}, col={overviewCol.ActualWidth:F1}, gap={overviewGap.ActualWidth:F1}");
        Assert(barSessionNotice.Visibility == Visibility.Collapsed && webDraftPanel.Visibility == Visibility.Collapsed,
            "idle session notice or empty web draft area left unexpected space above composer");

        double ReadingToComposerGap()
        {
            window.UpdateLayout();
            Drain();
            var readingBottom = readingArea.TranslatePoint(new Point(0, readingArea.ActualHeight), chat).Y;
            var composerTop = composerHost.TranslatePoint(new Point(0, 0), chat).Y;
            return composerTop - readingBottom;
        }
        var chatVerticalGap = ReadingToComposerGap();
        Assert(chatVerticalGap is >= 6 and <= 10.5,
            $"unexpected vertical empty gap left after bottom ActivityBar retirement in chat mode: {chatVerticalGap:F1} DIP");

        var caption = (FrameworkElement)window.FindName("CaptionButtons");
        var captionRect = new Rect(caption.TranslatePoint(new Point(), window), caption.RenderSize);
        var headerTools = (FrameworkElement)chat.FindName("HeaderTools");
        var toolsRect = new Rect(headerTools.TranslatePoint(new Point(), window), headerTools.RenderSize);
        Assert(!toolsRect.IntersectsWith(captionRect),
            $"HeaderTools ({toolsRect}) intersected CaptionButtons ({captionRect})");

        // 5. Light Wide Chat screenshots: compact approval + expanded approval state (via real button click)
        fixture.CaptureWindow(output, "integration-wide-chat-light.png");

        var daveView = bubbleViews.Single(v => ReferenceEquals(v.DataContext, daveBubble));
        var daveDetailsBtn = (Button)daveView.FindName("PendingDetailsButton");
        Assert(daveDetailsBtn.IsVisible, "PendingDetailsButton not visible on expandable Dave approval card");
        InvokeButton(daveDetailsBtn);
        Drain();
        Assert(daveBubble.IsPendingDetailsExpanded && daveBubble.ShowsPendingExpandedArea,
            "clicking PendingDetailsButton did not expand Dave's pending approval card");
        fixture.CaptureWindow(output, "integration-wide-chat-light-approval-expanded.png");

        // 6. Dark Wide Chat (approval expanded) + HighContrast smoke verification
        fixture.SetTheme(ThemeChoice.Dark);
        fixture.CaptureWindow(output, "integration-wide-chat-dark-approval-expanded.png");

        var hcDict = new ResourceDictionary { Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Palette.HighContrast.xaml") };
        Application.Current.Resources.MergedDictionaries.Add(hcDict);
        window.UpdateLayout();
        Drain();
        Application.Current.Resources.MergedDictionaries.Remove(hcDict);
        Drain();

        fixture.SetTheme(ThemeChoice.Light);
        InvokeButton(daveDetailsBtn);
        Drain();
        Assert(!daveBubble.IsPendingDetailsExpanded, "second click on PendingDetailsButton did not collapse details");

        // 7. The locked folder belongs to group settings.
        Assert(chat.FindName("FolderInfoButton") is null, "folder button remained in the header");
        // This offline fixture has no project ID. ChatWindowEditChecks covers the conversation list menu.
        fixture.Shell.GroupSettings.Load(group);
        fixture.Shell.IsGroupSettingsOpen = true;
        Drain();
        var settingsWindow = window.FindOpenDialogWindow("group-settings")!;
        var settings = ((ContentPresenter)settingsWindow.FindName("ContentHost")).Content as HarnessHub.Client.Views.Shell.GroupSettingsDialog;
        var pathBox = (TextBox)settings!.FindName("FolderReadOnlyPath");
        var lockText = (TextBlock)settings.FindName("FolderLockReasonText");
        Assert(pathBox.Text == @"D:\Workspace\CodePartyDemo" && !string.IsNullOrWhiteSpace(lockText.Text)
            && group.IsFolderLocked && lockText.Text == group.ViewedFolderLockReason,
            $"group folder path/lock mismatch: path='{pathBox.Text}', lock='{lockText.Text}', expected='{group.ViewedFolderLockReason}'");
        Assert(!((Button)settings.FindName("FolderChangeButton")).IsVisible, "locked workspace still allows changes");
        Phase1MainWindowFixture.SaveElement(settingsWindow, output, "group-folder-locked.png");
        settingsWindow.Close();
        Drain();

        // 8. Chat quote click + LocateInChatButton (stays in Chat and jumps to corresponding message) + List tab switch on the SAME MainWindow!
        InvokeButton(r2SegButtons[0]);
        Drain();
        var chatQuoteBtn = (Button)r2View.FindName("BubbleQuoteButton");
        Assert(chatQuoteBtn.IsVisible, "BubbleQuoteButton not visible on Alice R2 direct-reply message");
        chatQuoteBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Drain();
        InvokeButton(r2SegButtons[2]);
        Drain();

        var locateInChatBtn = (Button)r2View.FindName("LocateInChatButton");
        Assert(locateInChatBtn.IsVisible && aliceR2Live.LocateMessageTargetId == fixture.Root2.MessageId,
            $"LocateInChatButton missing or wrong target on Alice R2 bubble: visible={locateInChatBtn.IsVisible}, target={aliceR2Live.LocateMessageTargetId}");
        Guid? locatedTarget = null;
        RoutedEventHandler locateWatcher = (_, e) => locatedTarget = ((MessageIdRoutedEventArgs)e).MessageId;
        chat.AddHandler(FriendActivityBubbleView.JumpToMessageRequestedEvent, locateWatcher, handledEventsToo: true);
        try
        {
            locateInChatBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Drain();
        }
        finally { chat.RemoveHandler(FriendActivityBubbleView.JumpToMessageRequestedEvent, locateWatcher); }
        Assert(!chat.IsListMode && locatedTarget == fixture.Root2.MessageId
            && ((TextBlock)chat.FindName("ChatLocateFeedback")).Visibility == Visibility.Collapsed,
            $"LocateInChatButton did not locate Root2 in Chat mode: listMode={chat.IsListMode}, target={locatedTarget}");

        fixture.SwitchToListTab();
        Drain();

        var listSurface = fixture.ListSurface;
        var listRows = (ListBox)listSurface.FindName("Rows");
        var scanDeadline = DateTime.UtcNow.AddSeconds(5);
        while ((!listSurface.Filter!.HasPendingScan || !listSurface.Filter.IsPendingScanComplete) && DateTime.UtcNow < scanDeadline)
        {
            Drain();
            Thread.Sleep(15);
        }
        Drain();

        var listVerticalGap = ReadingToComposerGap();
        Assert(listVerticalGap is >= 6 and <= 10.5,
            $"unexpected vertical empty gap left after bottom ActivityBar retirement in list mode: {listVerticalGap:F1} DIP");
        Assert(listSurface.Filter.HasPendingScan && listSurface.Filter.IsPendingScanComplete
            && listSurface.Filter.PendingScanCount == 2 && listSurface.Filter.PendingChipText == "2"
            && listSurface.HasOffPagePending && listSurface.ShowOffPagePendingBanner,
            $"initial full pending scan mismatch: hasScan={listSurface.Filter.HasPendingScan}, complete={listSurface.Filter.IsPendingScanComplete}, count={listSurface.Filter.PendingScanCount}, chip='{listSurface.Filter.PendingChipText}', offPage={listSurface.HasOffPagePending}");

        // The original fixture interleaves observations with other records.
        aliceR2Live.CurrentMessage!.IsListExpanded = false;
        var listFeed = listSurface.Activities!;
        Assert(ReferenceEquals(listFeed, fixture.TimelineActivities), "the list created a second history reader");
        var original = listFeed.Items.Single(row => row.View.ActivityId == "timeline-p4").View;
        var at = fixture.PendingApproval.CreatedAt.AddSeconds(-25);
        var revision = listFeed.Items.Single(row => row.View.ActivityId == "act-plan-1").View;
        listFeed.ApplyPage(new TimelineActivityPage(fixture.ProjectId, fixture.BranchId,
        [
            original with { Sequence = 7, ActivityId = "list-read", StartedAt = at, ObservedAt = at.AddMilliseconds(420), EndedAt = at.AddMilliseconds(420),
                DurationMs = 420, Summary = "读取会话与轨迹的布局定义", TurnKey = "list-first",
                SessionTaskId = revision.SessionTaskId, PlanUpdatedAt = revision.PlanUpdatedAt, PlanEntryId = "r1p2" },
            original with { Sequence = 8, ActivityId = "list-edit", StartedAt = at.AddSeconds(1), ObservedAt = at.AddSeconds(2),
                EndedAt = at.AddSeconds(2), DurationMs = 1000, Subtype = "edit", Summary = "对齐回复引用与正文", TurnKey = "list-second",
                SessionTaskId = revision.SessionTaskId, PlanUpdatedAt = revision.PlanUpdatedAt?.AddMinutes(-1), PlanEntryId = "r1p2" },
            original with { Sequence = 9, ActivityId = "list-test", StartedAt = at.AddSeconds(3), ObservedAt = at.AddSeconds(6),
                EndedAt = at.AddSeconds(6), DurationMs = 3000, Subtype = "command", Summary = "完成窄窗布局检查", TurnKey = null },
            listFeed.Items.Single(row => row.View.ActivityId == "act-cmd-1").View with
            {
                Sequence = 10, ActivityId = "list-skill", StartedAt = at.AddSeconds(-2), ObservedAt = at.AddSeconds(-1),
                EndedAt = at.AddSeconds(-1), DurationMs = 1000, Subtype = "skill", Summary = "Skill"
            }
        ], false, 10));
        Drain();
        // 9. Sole header ListFilterPopup hosts ChatListFilterPanel (Light + Dark wide screenshots with filter open & expanded approval visible)
        listRows.ScrollIntoView(fixture.PendingApproval);
        listRows.UpdateLayout();
        Drain();
        var wideApprovalContainer = (FrameworkElement)RealizeListRow(fixture.PendingApproval, "approval");
        Assert(Math.Abs(wideApprovalContainer.ActualWidth - chat.ChatColumnWidth) <= 1,
            $"timeline approval width {wideApprovalContainer.ActualWidth} differs from chat column {chat.ChatColumnWidth}");
        var approvalRow = Descendants<Button>(wideApprovalContainer).Single(b => b.Name == "RowButton");
        Assert(fixture.PendingApproval.IsListExpanded && approvalRow.IsVisible, "pending card did not open under its row");
        InvokeButton(approvalRow);
        Drain();
        Assert(!fixture.PendingApproval.IsListExpanded && approvalRow.IsVisible && approvalRow.ActualHeight <= 42,
            "the collapsed approval did not retain a single-line row");
        foreach (var summary in listSurface.VisibleRows.Where(row => row is ChatListBackgroundRowViewModel or InteractionCardViewModel))
        {
            var button = Descendants<Button>(RealizeListRow(summary, "summary")).First(b => b.Name == "RowButton");
            Assert(button.ActualHeight is > 0 and <= 42, "a summary wrapped to two lines");
        }
        Descendants<ScrollViewer>(listRows).First().ScrollToBottom();
        Drain();
        fixture.CaptureWindow(output, "timeline-collapsed-light.png");
        InvokeButton(approvalRow);
        Drain();
        Descendants<ScrollViewer>(listRows).First().ScrollToBottom();
        Drain();
        fixture.CaptureWindow(output, "timeline-wide-light.png");
        var run = listSurface.VisibleRows.OfType<ChatListActivityGroupViewModel>()
            .Single(g => g.Items.OfType<ChatListActivityRowViewModel>().Any(item => item.View.ActivityId == "list-read"));
        Assert(run.Items.Count == 4 && run.Items[^1] == aliceR2Live.CurrentMessage && run.Owner == fixture.Alice && !run.IsExpanded,
            "the last message did not join its preceding tools");
        var runContainer = RealizeListRow(run, "activity group");
        var expandRun = Descendants<Button>(runContainer).Single(b => b.Name == "RowButton");
        Assert(expandRun.ToolTip is not null && expandRun.Focusable
            && !string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetName(expandRun)),
            "group expander lost its keyboard name or tip");
        InvokeButton(expandRun);
        Drain();
        var toolButton = Descendants<Button>(runContainer).First(b => b.Name == "RowButton" && b.DataContext == run.Items[0]);
        InvokeButton(toolButton);
        Drain();
        Assert(run.IsExpanded && ((ChatListActivityRowViewModel)run.Items[0]).IsExpanded
            && Descendants<Border>(runContainer).Any(b => b.Name == "ActivityDetail" && b.IsVisible),
            "group or tool did not open inline");
        Descendants<ScrollViewer>(listRows).First().ScrollToBottom();
        Drain();
        CheckToolHierarchy(listRows, run, 32);
        fixture.CaptureWindow(output, "timeline-tool-light.png");
        InvokeButton(toolButton);
        var command = listSurface.VisibleRows.OfType<ChatListBackgroundRowViewModel>()
            .Single(row => row.Item.Row.Source.Task.Id == "bg-alice-cmd1");
        var commandHeader = Descendants<Button>(RealizeListRow(command, "command")).Single(b => b.Name == "RowButton");
        InvokeButton(commandHeader);
        Drain();
        Descendants<ScrollViewer>(listRows).First().ScrollToBottom();
        Drain();
        Assert(command.Item.IsExpanded && Descendants<TextBox>(listRows).Any(text => text.IsVisible && text.IsReadOnly && text.Text == command.Item.Detail),
            "reported command detail missing from the expanded row");
        fixture.CaptureWindow(output, "timeline-expanded-light.png");
        InvokeButton(commandHeader);
        InvokeButton(expandRun);
        Drain();
        var planRow = listFeed.Items.Single(item => item.View.ActivityId == "act-plan-1");
        var planHeader = Descendants<Button>(RealizeListRow(planRow, "plan")).Single(b => b.Name == "RowButton");
        InvokeButton(planHeader);
        Drain();
        Assert(planRow.PlanEntries?.Count == 3 && planRow.StatusIconKind == "Info", "plan snapshot or observed status missing");
        Descendants<ScrollViewer>(listRows).First().ScrollToTop();
        Drain();
        var firstRun = listSurface.VisibleRows.OfType<ChatListActivityGroupViewModel>().Single(g => g.Items.Contains(fixture.DirectReplyToRoot1));
        firstRun.IsExpanded = true;
        Drain();
        CheckPlanHierarchy(listRows, planRow);
        firstRun.IsExpanded = false;
        fixture.CaptureWindow(output, "timeline-plan-light.png");
        InvokeButton(planHeader);
        Drain();
        listRows.ScrollIntoView(fixture.PendingApproval);
        listRows.UpdateLayout();
        Drain();
        var filterPopup = fixture.OpenListFilterPopup();
        Assert(chat.IsListMode && filterPopup.IsOpen && listSurface.VisibleRows.Count > 0,
            "List tab or ListFilterPopup did not open cleanly in unified MainWindow");
        var filterCard = filterPopup.Child as GlassCard
            ?? throw new InvalidOperationException("ListFilterPopup child was not a GlassCard");
        Assert(ReferenceEquals(filterCard.DataContext, listSurface.Filter),
            "ListFilterPopup child GlassCard did not bind to ListSurface.Filter");
        var filterPanel = Descendants<ChatListFilterPanel>(filterCard).SingleOrDefault();
        Assert(filterPanel is not null && ReferenceEquals(filterPanel.Filter, listSurface.Filter),
            "header ListFilterPopup does not host ChatListFilterPanel bound to ListSurface.Filter");
        fixture.CaptureWindowWithOpenPopup(filterPopup, output, "integration-wide-list-light-filter-open.png");
        fixture.CloseListFilterPopup();

        fixture.SetTheme(ThemeChoice.Dark);
        listRows.ScrollIntoView(fixture.PendingApproval);
        listRows.UpdateLayout();
        Drain();
        filterPopup = fixture.OpenListFilterPopup();
        fixture.CaptureWindowWithOpenPopup(filterPopup, output, "integration-wide-list-dark-filter-open.png");
        fixture.CloseListFilterPopup();

        fixture.SetTheme(ThemeChoice.Light);

        // 10. Combined filters via ChatListFilterPanel inside ListFilterPopup + direct-reply vs topic-only-reply check
        filterPopup = fixture.OpenListFilterPopup();
        var involvesSwitch = Descendants<CheckBox>(filterPanel!).First(c =>
            string.Equals(System.Windows.Automation.AutomationProperties.GetName(c),
                HarnessHub.Client.Localization.Loc.T("Chat.List.OnlyInvolvesMe"), StringComparison.Ordinal));
        involvesSwitch.IsChecked = true;
        Drain();
        Assert(ContainsRow(listSurface, fixture.DirectReplyToRoot1),
            "direct reply to Exia's root did not match 仅看涉及我 filter");
        Assert(!ContainsRow(listSurface, fixture.TopicOnlyReply),
            "topic-only reply (ParentMessageId without ReplyToMessageId) wrongly matched 仅看涉及我 filter");
        Assert(listSurface.VisibleRows.Contains(fixture.PendingApproval),
            "pending approval card was dropped by 仅看涉及我 filter");
        involvesSwitch.IsChecked = false;
        Drain();

        var toolsSwitch = Descendants<CheckBox>(filterPanel!).First(c =>
            string.Equals(c.Content as string, HarnessHub.Client.Localization.Loc.T("Chat.List.Type.ToolsAndSkills"), StringComparison.Ordinal));
        toolsSwitch.IsChecked = false;
        Drain();
        Assert(!listSurface.Filter.ShowTools && !listSurface.Filter.ShowSkills
            && !listSurface.VisibleRows.OfType<ChatListActivityGroupViewModel>().SelectMany(group => group.Items)
                .OfType<ChatListActivityRowViewModel>().Any()
            && !listSurface.VisibleRows.OfType<ChatListActivityRowViewModel>().Any(r => !r.IsPlan),
            "ChatListFilterPanel Tools & Skills toggle did not filter real activity rows");

        var expandAllRadio = Descendants<RadioButton>(filterPanel!).First(r =>
            string.Equals(r.Content as string, HarnessHub.Client.Localization.Loc.T("Chat.List.Granularity.Expanded"), StringComparison.Ordinal));
        expandAllRadio.IsChecked = true;
        Drain();
        Assert(listSurface.Filter.Granularity == ChatListGranularity.Expanded,
            "ChatListFilterPanel granularity radio did not switch to Expanded");

        var resetBtn = Descendants<Button>(filterPanel!).First(b =>
            string.Equals(System.Windows.Automation.AutomationProperties.GetName(b),
                HarnessHub.Client.Localization.Loc.T("Chat.List.Reset"), StringComparison.Ordinal));
        resetBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Drain();
        Assert(!listSurface.Filter.HasFilters && listSurface.Filter.Granularity == ChatListGranularity.Aggregated,
            "ChatListFilterPanel Reset button did not restore default filters");

        // Verify live en-US / zh-CN localization parity on the real MainWindow
        var previousLanguage = HarnessHub.Client.Localization.AppLocalization.Current.Choice;
        try
        {
            HarnessHub.Client.Localization.AppLocalization.Current.Apply(HarnessHub.Client.Localization.LanguageChoice.EnUs);
            Drain();
            Assert(Descendants<TextBlock>(filterPanel!).Any(t => t.Text == "Combined filters")
                && listSurface.OffPagePendingButtonText == "Open off-page pending",
                $"en-US localization did not update ChatListFilterPanel/off-page text (btn='{listSurface.OffPagePendingButtonText}')");
        }
        finally
        {
            HarnessHub.Client.Localization.AppLocalization.Current.Apply(previousLanguage);
            Drain();
        }
        fixture.CloseListFilterPopup();

        // 11. Narrow Window (560x820) Light & Dark screenshots for BOTH List and Chat (resizing while in List verifies ChatView.Column.cs!)
        fixture.SetViewport(560, 820, railExpanded: false);
        Assert(composerHost.ActualWidth <= chat.ActualWidth - 36 && Math.Abs(composerHost.ActualWidth - chat.ChatColumnWidth) <= 2,
            $"narrow composer did not resize cleanly while in List mode: hostW={composerHost.ActualWidth:F1}, colW={chat.ChatColumnWidth:F1}, chatW={chat.ActualWidth:F1}");
        var narrowListGap = ReadingToComposerGap();
        Assert(narrowListGap is >= 6 and <= 10.5,
            $"unexpected narrow list gap above composer: {narrowListGap:F1} DIP");
        listRows.ScrollIntoView(fixture.PendingApproval);
        listRows.UpdateLayout();
        Drain();
        filterPopup = fixture.OpenListFilterPopup();
        fixture.CaptureWindowWithOpenPopup(filterPopup, output, "integration-narrow-list-light-filter-open.png");
        fixture.CloseListFilterPopup();

        fixture.SetTheme(ThemeChoice.Dark);
        listRows.ScrollIntoView(fixture.PendingApproval);
        listRows.UpdateLayout();
        Drain();
        Descendants<ScrollViewer>(listRows).FirstOrDefault()?.ScrollToBottom();
        listRows.UpdateLayout();
        Drain();
        fixture.CaptureWindow(output, "integration-narrow-list-dark.png");
        CheckTimelinePopout(fixture, output);

        fixture.SwitchToChatTab();
        fixture.SetTheme(ThemeChoice.Light);
        Assert(chat.ChatColumnWidth >= 320 && chat.ChatColumnWidth <= chat.ActualWidth - 40,
            $"narrow chat column width out of bounds: {chat.ChatColumnWidth:F1} in {chat.ActualWidth:F1}");
        Assert(Math.Abs(composerHost.ActualWidth - chat.ChatColumnWidth) <= 2
            && modelBtn.IsVisible && permBtn.IsVisible && attachBtn.IsVisible && broadcastBtn.IsVisible && sendBtn.IsVisible,
            $"narrow composer did not use full available column width or hid controls: hostW={composerHost.ActualWidth:F1}, colW={chat.ChatColumnWidth:F1}");
        foreach (var action in new[] { modelBtn, permBtn, attachBtn, broadcastBtn, sendBtn })
        {
            var origin = action.TranslatePoint(default, inputField);
            var center = new Point(origin.X + action.ActualWidth / 2, origin.Y + action.ActualHeight / 2);
            Assert(origin.X >= 0 && origin.X + action.ActualWidth <= inputField.ActualWidth
                && origin.Y >= 0 && origin.Y + action.ActualHeight <= inputField.ActualHeight
                && (!action.IsEnabled || (inputField.InputHitTest(center) is DependencyObject hit && (hit == action || action.IsAncestorOf(hit)))),
                $"narrow input action {action.Name} was clipped or occluded");
        }
        fixture.CaptureWindow(output, "integration-narrow-chat-light.png");

        fixture.SetTheme(ThemeChoice.Dark);
        var compactCard = Descendants<FriendActivityBubbleView>(chat).Single(v => ReferenceEquals(v.DataContext, daveBubble));
        var actions = (FrameworkElement)compactCard.FindName("PendingActions");
        Assert(actions.IsVisible && DockPanel.GetDock(actions) == Dock.Bottom && actions.ActualWidth <= compactCard.ActualWidth,
            "narrow approval actions did not move below the prompt");
        fixture.CaptureWindow(output, "integration-narrow-chat-dark.png");
        fixture.SetViewport(560, 940, railExpanded: false);
        var narrow = Descendants<FriendActivityBubbleView>(chat).Single(v => v.DataContext == aliceR2Live);
        var narrowStep = (Button)narrow.FindName("StepButton");
        var narrowLabel = (TextBlock)narrow.FindName("StepNameText");
        var narrowTurn = (Button)narrow.FindName("TurnActionButton");
        Assert(narrowStep.IsAncestorOf(narrowLabel) && narrowLabel.ActualWidth > 40
            && narrowStep.ToolTip.ToString()!.Contains(narrowLabel.Text, StringComparison.Ordinal)
            && narrowTurn.IsVisible && narrowTurn.IsEnabled && narrowStep.ActualWidth < narrow.ActualWidth,
            "narrow step and turn action were clipped or lost the full task tip");
        CheckSpeedIcon(narrow, "LightningFast");
        FlatShellChecks.AssertTraceHandleBelowDivider(chat);
        AssertFooterAlignment(narrow);
        fixture.CaptureWindow(output, "chat-dark.png");

        // 12. Return to Wide Light List for REAL interactive clicks:
        //     (a) QuoteCapsule click on direct reply + no QuoteCapsule on topic-only reply + LocateInChat round-trip
        //     (b) REAL click on expanded approval card's Confirm button under PendingOnly=true
        //     (c) After answering current page's last pending card, off-page pending stays openable and loads/opens on click!
        fixture.SetTheme(ThemeChoice.Light);
        fixture.SetViewport(1400, 1020, railExpanded: true);
        fixture.SwitchToListTab();

        DependencyObject RealizeListRow(object item, string label)
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var group = listSurface.VisibleRows.OfType<ChatListActivityGroupViewModel>().FirstOrDefault(g => g.Items.Contains(item));
                if (group != null) group.IsExpanded = true;
                listRows.ScrollIntoView(group ?? item);
                listRows.UpdateLayout();
                Drain();
                if (listRows.ItemContainerGenerator.ContainerFromItem(group ?? item) is DependencyObject found)
                {
                    if (group == null) return found;
                    if (Descendants<ItemsControl>(found).Single(control => control.Name == "Details")
                        .ItemContainerGenerator.ContainerFromItem(item) is DependencyObject child) return child;
                }
            }
            throw new InvalidOperationException($"{label} row not realized in List mode");
        }

        Descendants<ScrollViewer>(listRows).FirstOrDefault()?.ScrollToTop();
        listRows.UpdateLayout();
        Drain();
        var directReplyContainer = RealizeListRow(fixture.DirectReplyToRoot1, nameof(fixture.DirectReplyToRoot1));
        var quoteCapsule = Descendants<Button>(directReplyContainer).FirstOrDefault(b => b.Name == "QuoteCapsule" && b.IsVisible)
            ?? throw new InvalidOperationException("QuoteCapsule missing on direct reply row");
        quoteCapsule.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, quoteCapsule));
        Drain();
        Assert(fixture.Root1.IsListExpanded && !fixture.DirectReplyToRoot1.IsListExpanded,
            "clicking QuoteCapsule did not locate and expand Root1 without toggling the reply row");
        fixture.Root1.IsListExpanded = false;
        Drain();

        var topicReplyContainer = RealizeListRow(fixture.TopicOnlyReply, nameof(fixture.TopicOnlyReply));
        Assert(!Descendants<Button>(topicReplyContainer).Any(b => b.Name == "QuoteCapsule" && b.IsVisible),
            "topic-only reply without ReplyToMessageId wrongly displayed a QuoteCapsule");

        // Real LocateInChat button click -> returns to Chat tab
        directReplyContainer = RealizeListRow(fixture.DirectReplyToRoot1, nameof(fixture.DirectReplyToRoot1));
        var locateBtn = Descendants<Button>(directReplyContainer).First(b =>
            string.Equals(System.Windows.Automation.AutomationProperties.GetName(b),
                HarnessHub.Client.Localization.Loc.T("Chat.List.LocateInChat"), StringComparison.Ordinal));
        locateBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, locateBtn));
        Drain();
        Assert(!chat.IsListMode, "LocateInChat button did not switch MainWindow back to Chat mode");

        // Switch back to List, filter PendingOnly=true, click REAL Confirm button on expanded approval card!
        fixture.SwitchToListTab();
        listSurface.Filter.PendingOnly = true;
        Drain();
        Assert(listSurface.VisibleRows.Contains(fixture.PendingApproval) && listSurface.Filter.PendingCount == 1,
            "PendingOnly filter did not isolate current-page pending approval card");
        var approvalContainer = RealizeListRow(fixture.PendingApproval, nameof(fixture.PendingApproval));
        var fullCardHost = Descendants<StackPanel>(approvalContainer).FirstOrDefault(p => p.Name == "FullCardHost" && p.IsVisible)
            ?? throw new InvalidOperationException("markdown pending card did not render inside FullCardHost");
        var expandedConfirmBtn = Descendants<Button>(fullCardHost).FirstOrDefault(b =>
            ReferenceEquals(b.Command, fixture.PendingApproval.ConfirmCommand) && b.IsVisible)
            ?? throw new InvalidOperationException("real Confirm button not visible on expanded approval card");

        InvokeButton(expandedConfirmBtn);
        var rescanDeadline = DateTime.UtcNow.AddSeconds(5);
        while ((fixture.PendingApproval.IsPending || !listSurface.Filter.HasPendingScan || !listSurface.Filter.IsPendingScanComplete)
            && DateTime.UtcNow < rescanDeadline)
        {
            Drain();
            Thread.Sleep(15);
        }
        Drain();

        Assert(fixture.GetApprovalConfirmCount() == 1 && !fixture.PendingApproval.IsPending,
            "clicking Confirm button on expanded approval card did not execute the real confirmation handler");
        Assert(listSurface.Filter.PendingCount == 0 && listSurface.Filter.PendingScanCount == 1
            && listSurface.Filter.HasPending && listSurface.Filter.PendingChipText == "1",
            $"after answering current page's last pending card, off-page pending count was lost: loaded={listSurface.Filter.PendingCount}, scan={listSurface.Filter.PendingScanCount}, chip='{listSurface.Filter.PendingChipText}'");
        Assert(listSurface.IsEmpty && listSurface.HasOffPagePending && listSurface.ShowEmptyOffPagePending,
            "after answering current page's last pending card under PendingOnly, off-page pending empty panel was not shown");
        var openOffPageBtn = (Button)listSurface.FindName("OpenOffPagePendingEmptyButton");
        Assert(openOffPageBtn.IsVisible && openOffPageBtn.IsEnabled,
            "OpenOffPagePendingEmptyButton not visible/enabled after answering last current-page pending card");
        fixture.CaptureWindow(output, "integration-wide-list-offpage-pending.png");

        // Click REAL OpenOffPagePendingEmptyButton -> loads older history and opens the off-page pending card in place!
        InvokeButton(openOffPageBtn);
        var openDeadline = DateTime.UtcNow.AddSeconds(5);
        while (!listSurface.VisibleRows.Contains(fixture.OffPagePendingApproval) && DateTime.UtcNow < openDeadline)
        {
            Drain();
            Thread.Sleep(15);
        }
        Drain();

        Assert(group.TimelineItems.Contains(fixture.OffPagePendingApproval)
            && listSurface.VisibleRows.Contains(fixture.OffPagePendingApproval)
            && fixture.OffPagePendingApproval.IsListExpanded
            && !listSurface.IsEmpty && !listSurface.HasOffPagePending,
            "clicking OpenOffPagePendingEmptyButton did not load and open the off-page pending card");

        listRows.ScrollIntoView(fixture.OffPagePendingApproval);
        listRows.UpdateLayout();
        Drain();
        var offPageContainer = listRows.ItemContainerGenerator.ContainerFromItem(fixture.OffPagePendingApproval) as DependencyObject
            ?? throw new InvalidOperationException("opened off-page pending card row was not realized");
        var offPageConfirm = Descendants<Button>(offPageContainer).FirstOrDefault(b =>
            ReferenceEquals(b.Command, fixture.OffPagePendingApproval.ConfirmCommand) && b.IsVisible && b.IsEnabled);
        var offPageDecline = Descendants<Button>(offPageContainer).FirstOrDefault(b =>
            ReferenceEquals(b.Command, fixture.OffPagePendingApproval.DeclineCommand) && b.IsVisible && b.IsEnabled);
        Assert(offPageConfirm is not null && offPageDecline is not null,
            "opened off-page pending card did not expose live Confirm/Decline actions");
    }

    private static bool ContainsRow(ChatListView surface, object row) => surface.VisibleRows.Contains(row)
        || surface.VisibleRows.OfType<ChatListActivityGroupViewModel>().Any(group => group.Items.Contains(row));

    private static void CheckSummaryTags(Button header, bool expectOverflow)
    {
        var tags = Descendants<Border>(header).Where(b => b.Name == "SummaryTag" && b.IsVisible).ToArray();
        var more = Descendants<TextBlock>(header).Single(b => b.Name == "MoreTags");
        var status = Descendants<HubIcon>(header).Single(i => i.Name == "Status");
        var toggle = Descendants<HubIcon>(header).Single(i => i.Kind is "ChevronUp" or "ChevronDown");
        double Left(FrameworkElement item) => item.TranslatePoint(default, header).X;
        var toggleBounds = toggle.TransformToAncestor(header).TransformBounds(new Rect(toggle.RenderSize));
        Assert(tags.Length > 0 && header.ActualHeight <= 42 && status.IsVisible && toggle.IsVisible
            && Left(tags[^1]) + tags[^1].ActualWidth <= Left(status)
            && toggleBounds.Left >= Left(status) + status.ActualWidth && toggleBounds.Right <= header.ActualWidth,
            "summary tags wrapped or covered the status or disclosure");
        if (expectOverflow)
        {
            Assert(tags.Length < 4 && more.IsVisible && more.Text == $"+{4 - tags.Length}"
                && Left(tags[^1]) + tags[^1].ActualWidth <= Left(more), "overflow count missing or overlapping");
            return;
        }
        Assert(!more.IsVisible && tags.Select(tag => tag.Tag).SequenceEqual(new[] { "Search", "Bot", "Edit", "Reply" }),
            $"mixed group should fit four ordered tags, got {tags.Length} at {header.ActualWidth}");
        var brushes = new[] { "Brush.InfoSoft", "Brush.Timeline.SubagentSoft", "Brush.AccentSoft", "Brush.Timeline.SkillSoft" };
        for (var i = 0; i < tags.Length; i++)
            Assert(tags[i].Background == header.FindResource(brushes[i]) && tags[i].CornerRadius.TopLeft >= 9,
                "summary tag lost its category color or rounded shape");
    }

    private static void CheckTimelineMarkers(ListBox rows, DependencyObject group, int indent)
    {
        var marks = Descendants<Border>(rows).Where(b => b.Name == "TypeMark" && b.IsVisible).ToList();
        double Left(FrameworkElement element) => element.TranslatePoint(default, rows).X;
        double Center(FrameworkElement element) => element.TranslatePoint(new Point(0, element.ActualHeight / 2), rows).Y;
        var offsets = new List<double>();
        foreach (var mark in marks)
        {
            var line = (Grid)VisualTreeHelper.GetParent(mark);
            var time = line.Children.OfType<TextBlock>().Single(b => b.Name is "RowClock" or "OperationTime");
            var gap = Left(time) - Left(mark) - mark.ActualWidth;
            var delta = Math.Abs(Center(mark) - Center(time));
            Assert(mark.ActualWidth == 8 && mark.ActualHeight == 8 && delta <= 0.5 && Math.Abs(gap - 10) <= 0.5,
                $"marker on {mark.DataContext.GetType().Name}: gap={gap}, center delta={delta}");
            offsets.Add(delta);
        }

        var mine = marks.Where(b => b.DataContext is MessageItemViewModel { IsMine: true }).ToArray();
        Assert(mine.Any(b => b.DataContext is MessageItemViewModel { IsReply: true })
            && mine.Any(b => b.DataContext is MessageItemViewModel { IsReply: false })
            && mine.All(b => b.Clip is { } shape && shape.FillContains(new Point(4, 4))
                && !shape.FillContains(new Point(1, 1)) && !shape.FillContains(new Point(7, 7))),
            "my message or reply lost its diamond");
        Assert(Descendants<Border>(rows).Any(bar => bar.Name == "MentionBar" && bar.IsVisible
            && bar.DataContext is MessageItemViewModel { IsMine: false, IsReply: false }
            && marks.Any(mark => mark.DataContext == bar.DataContext && mark.Clip is null && mark.CornerRadius.TopLeft == 4)),
            "friend mention lost its dot or involvement bar");

        var nested = Descendants<Border>(group).Where(b => b.Name == "TypeMark" && b.IsVisible).ToArray();
        var bars = Descendants<Border>(group).Where(b => b.Name == "MentionBar" && b.IsVisible).ToArray();
        Assert(nested.Length == 5 && nested.Skip(1).All(b => Math.Abs(Left(b) - Left(nested[0]) - indent) <= 0.5)
            && bars.Length == 2 && Math.Abs(Left(bars[1]) - Left(bars[0]) - indent) <= 0.5,
            $"mixed child markers and mention bars lost {indent} DIP indentation");
        Console.WriteLine($"Timeline marks: {marks.Count}, gap 10 DIP, max center delta {offsets.Max()} DIP, indent {indent} DIP");
    }

    private static void CheckToolHierarchy(ListBox rows, ChatListActivityGroupViewModel run, int indent)
    {
        var root = (FrameworkElement)rows.ItemContainerGenerator.ContainerFromItem(run);
        var buttons = Descendants<Button>(root).Where(button => button.Name == "RowButton").ToArray();
        var parent = buttons.Single(button => button.DataContext == run);
        var children = buttons.Where(button => button.DataContext is ChatListActivityRowViewModel).ToArray();
        double Left(FrameworkElement element) => element.TranslatePoint(default, rows).X;
        double GlyphLeft(Button button) => Left(Descendants<Border>(button).Single(b => b.Name == "OperationGlyph"));
        double MarkerCenter(Button button)
        {
            var mark = Descendants<Border>(button).Single(b => b.Name == "TypeMark");
            return Left(mark) + mark.ActualWidth / 2;
        }
        Assert(children.Length == run.Items.OfType<ChatListActivityRowViewModel>().Count()
            && buttons.Skip(1).Select(button => button.DataContext).SequenceEqual(run.Items)
            && children.All(child => child.ActualHeight <= 42
            && Math.Abs(GlyphLeft(child) - GlyphLeft(parent) - indent) <= 1
            && Math.Abs(MarkerCenter(child) - MarkerCenter(parent) - indent) <= 1),
            $"tool content lost its {indent} DIP indentation or left the type marker behind");
        var tool = children.First();
        var label = Descendants<TextBlock>(tool).Single(text => text.Name == "OperationKind");
        var detail = Descendants<TextBox>(root).Single(text => text.Name == "ActivityStatus" && text.IsVisible);
        Assert(Math.Abs(Left((Border)label.Parent) - Left(detail)) <= 1, "tool detail did not align under its own body");
        Assert(Descendants<Border>(root).Count(border => border.IsVisible && border.Tag is true && border.BorderThickness.Left > 0) == 1,
            "an expanded tool added a second frame inside the group");
        Assert(children.All(button => button.ContextMenu is null),
            "a tool without a confirmed anchor acquired a jump action");
        var background = rows.Items.OfType<ChatListBackgroundRowViewModel>().Single(row => row.Item.Row.Source.Task.Id == "bg-alice-cmd1");
        var command = (FrameworkElement)rows.ItemContainerGenerator.ContainerFromItem(background);
        var commandRow = Descendants<Button>(command).Single(button => button.Name == "RowButton");
        Assert(Math.Abs(Left(commandRow) - Left(parent)) <= 1 && Math.Abs(MarkerCenter(commandRow) - MarkerCenter(parent)) <= 1,
            "group header shifted away from the independent background row");
        var skill = rows.Items.OfType<ChatListActivityRowViewModel>().Single(row => row.View.ActivityId == "list-skill");
        var skillRow = Descendants<Button>((DependencyObject)rows.ItemContainerGenerator.ContainerFromItem(skill))
            .Single(button => button.Name == "RowButton");
        Assert(rows.Items.IndexOf(background) < rows.Items.IndexOf(skill) && rows.Items.IndexOf(skill) < rows.Items.IndexOf(run)
            && Descendants<HubIcon>(skillRow).Any(icon => icon.Kind == "Sparkle")
            && Descendants<HubIcon>(commandRow).Any(icon => icon.Kind == "Prompt")
            && Math.Abs(MarkerCenter(skillRow) - MarkerCenter(parent)) <= 1, "A/B/A category markers are missing or misaligned");
        Assert(new[] { commandRow, parent, skillRow }.All(button => button.Background is not LinearGradientBrush)
            && label.FontWeight == FontWeights.Medium, "friend tint or incorrect tool label weight");
        var approval = rows.Items.OfType<InteractionCardViewModel>().Single(row => row.IsPending);
        var card = (FrameworkElement)rows.ItemContainerGenerator.ContainerFromItem(approval);
        var cardHeader = Descendants<Button>(card).Single(button => button.Name == "RowButton");
        var divider = Descendants<Border>(root).Single(border => border.Name == "GroupDetail");
        var cardDivider = Descendants<Border>(card).Single(border => border.Child is StackPanel { Name: "FullCardHost" });
        Assert(approval.IsListExpanded && cardDivider.IsVisible && divider.IsVisible &&
            Math.Abs(MarkerCenter(cardHeader) - MarkerCenter(parent)) <= 1 &&
            cardDivider.BorderThickness == divider.BorderThickness && divider.BorderThickness.Top == 1 &&
            cardDivider.Padding.Top == divider.Padding.Top && cardDivider.Padding.Bottom == divider.Padding.Bottom,
            $"approval/group: open={approval.IsListExpanded}, padding={cardDivider.Padding}/{divider.Padding}, markers={MarkerCenter(cardHeader)}/{MarkerCenter(parent)}");
    }

    private static void CheckTimelineTypography(ListBox rows)
    {
        var message = Descendants<Button>(rows).First(button => button.Name == "RowButton" && button.IsVisible
            && button.DataContext is MessageItemViewModel { IsMine: false, IsListExpanded: false });
        var name = Descendants<TextBlock>(message).Single(text => text.Name == "MessageAuthor");
        var preview = Descendants<TextBlock>(message).Single(text => text.Name == "BodyPreview");
        Assert(name.FontSize - preview.FontSize is >= 2 and <= 5 && name.FontWeight == FontWeights.Medium
            && preview.FontWeight == FontWeights.Normal && preview.Foreground == rows.FindResource("Brush.TextSubtle"),
            "author no longer stands out from the secondary message");
        var avatar = Descendants<Avatar>(message).First(control => control.IsVisible && control.ImageSource == null);
        var initial = (TextBlock)avatar.Template.FindName("InitialText", avatar);
        Assert(initial.IsVisible && initial.FontWeight == FontWeights.Normal
            && (SystemParameters.HighContrast || initial.Foreground is SolidColorBrush { Color: var color } && color == Colors.White)
            && initial.Foreground == rows.FindResource("Brush.AvatarText")
            && ((Border)avatar.Template.FindName("Disc", avatar)).Background is SolidColorBrush,
            "timeline avatar lost the shared initial style");
        foreach (var (id, brush) in new[] { ("act-read-1", "Brush.Info"), ("act-edit-1", "Brush.AccentStrong") })
        {
            var tool = Descendants<Button>(rows).Single(b => b.Name == "RowButton"
                && b.DataContext is ChatListActivityRowViewModel activity && activity.View.ActivityId == id);
            var label = Descendants<TextBlock>(tool).Single(text => text.Name == "OperationKind");
            var owner = Descendants<TextBlock>(tool).Single(text => text.Name == "OperationOwner");
            var time = Descendants<TextBlock>(tool).Single(text => text.Name == "OperationTime");
            var icon = Descendants<HubIcon>(tool).Single(control => control.Name == "OperationIcon");
            double Center(FrameworkElement child) => child.TranslatePoint(new Point(0, child.ActualHeight / 2), tool).Y;
            Assert(!owner.IsVisible && label.Foreground == rows.FindResource(brush)
                && icon.Foreground == label.Foreground && Descendants<TextBlock>(tool)
                    .Single(text => text.Name == "Preview").Foreground == rows.FindResource("Brush.TextSubtle")
                && Math.Abs(Center(time) - Center(label)) <= 1 && tool.ActualHeight <= 42,
                $"timeline owner, time and {id} lost alignment or category color");
        }
        Assert(Descendants<TextBlock>(rows).Any(text => text.IsVisible && text.Name == "ThreadMark"
            && text.Foreground == rows.FindResource("Brush.Timeline.Skill")), "missing colored topic label");
    }

    internal static void CheckTimelineDetailCopy()
    {
        using var fixture = Phase1MainWindowFixture.Open(width: 1100, height: 980, theme: ThemeChoice.Light, railExpanded: false);
        var pop = new ChatWindow(new ChatWindowViewModel(fixture.Shell, fixture.Group))
            { Width = 1100, Height = 820, ShowActivated = false, ShowInTaskbar = false };
        pop.Show();
        try
        {
            var chat = (ChatView)pop.FindName("Chat");
            var surface = (ChatListView)chat.FindName("ListSurface");
            surface.UseAttributionSource(new ChatListGatewayAttributionSource(fixture.Gateway), fixture.ProjectId, fixture.BranchId);
            chat.SetListMode(true);
            Drain();
            var rows = (ListBox)surface.FindName("Rows");
            var feed = surface.Activities!;
            var sample = feed.Items.First(item => item.View.Kind == "tool").View;
            const string requested = "copy this part";
            const string summary = "Synthetic command output: " + requested + " from the expanded timeline row.";
            var startedAt = feed.Items.Max(item => item.StartedAt).AddMinutes(1);
            var report = sample with
            {
                ActivityId = "detail-copy-check",
                Sequence = feed.Items.Max(item => item.View.Sequence) + 1,
                Summary = summary,
                StartedAt = startedAt,
                ObservedAt = startedAt.AddSeconds(1),
                EndedAt = startedAt.AddSeconds(1),
                SessionTaskId = null,
                PlanEntryId = null,
                TurnKey = null
            };
            feed.ApplyPage(new TimelineActivityPage(fixture.ProjectId, fixture.BranchId, [report], false, report.Sequence));
            Drain();
            var activity = feed.Items.Single(item => item.View.ActivityId == report.ActivityId);
            var parent = surface.VisibleRows.OfType<ChatListActivityGroupViewModel>()
                .SingleOrDefault(group => group.Items.Contains(activity));
            if (parent is not null) parent.IsExpanded = true;
            var listItem = (object?)parent ?? activity;
            rows.ScrollIntoView(listItem);
            rows.UpdateLayout();
            Drain();
            var container = (FrameworkElement)rows.ItemContainerGenerator.ContainerFromItem(listItem);
            var button = Descendants<Button>(container).Single(item => item.Name == "RowButton" && item.DataContext == activity);
            InvokeButton(button);
            Drain();

            foreach (var (width, theme) in new[] { (1100, ThemeChoice.Light), (480, ThemeChoice.Dark) })
            {
                fixture.SetTheme(theme);
                pop.Width = width;
                Drain();
                var text = Descendants<TextBox>(container).Single(item => item.Name == "FullSummary" && item.IsVisible);
                Assert(text.Text == summary && text.IsReadOnly && activity.IsExpanded,
                    "expanded tool text was unavailable or editable");
                var start = text.Text.IndexOf(requested, StringComparison.Ordinal);
                var glyph = text.GetRectFromCharacterIndex(start);
                Assert(!glyph.IsEmpty && text.InputHitTest(new Point(glyph.Left + 1, glyph.Top + glyph.Height / 2)) is not null,
                    "expanded tool text could not be reached with the mouse");
                text.Select(start, requested.Length);
                string? copied = null;
                DataObjectCopyingEventHandler capture = (_, args) =>
                {
                    copied = args.DataObject.GetData(DataFormats.UnicodeText) as string;
                    args.CancelCommand();
                };
                DataObject.AddCopyingHandler(text, capture);
                try
                {
                    Assert(ApplicationCommands.Copy.CanExecute(null, text), "timeline text had no copy command for its selection");
                    ApplicationCommands.Copy.Execute(null, text);
                    Assert(copied == requested && activity.IsExpanded, "copy lost the selected text or collapsed its row");
                }
                finally { DataObject.RemoveCopyingHandler(text, capture); }
            }

            InvokeButton(button);
            Drain();
            Assert(!activity.IsExpanded, "selectable detail stopped the normal row from collapsing");
            Console.WriteLine("PASS: wide light and narrow dark timeline details accept a text selection and copy that selection");
        }
        finally { pop.Close(); }
    }

    private static void CheckPlanHierarchy(ListBox rows, ChatListActivityRowViewModel plan)
    {
        var root = (FrameworkElement)rows.ItemContainerGenerator.ContainerFromItem(plan);
        var header = Descendants<Button>(root).Single(button => button.IsVisible);
        Assert(plan.UserAnchorMessageId is not null && header.ContextMenu?.Items[0] is MenuItem { Focusable: true }
            && Descendants<System.Windows.Shapes.Rectangle>(header).Any(line => line.Name == "PlanLine" && line.ActualWidth > 12),
            "plan boundary or keyboard menu missing");
        Assert(plan.PlanEntries!.Select(step => step.OperationCount).SequenceEqual(new[] { 0, 1, 0 })
            && Descendants<TextBox>(root).Count(text => text.Name == "StepCount" && text.IsVisible) == 1,
            "plan counts included a different revision, or displayed unverified counts");
        Assert(Descendants<TextBlock>(rows).Any(text => text.IsVisible && text.Name == "ActivityCount"
            && text.DataContext is ChatListBackgroundRowViewModel helper && helper.Item.Row.Source.Task.Id == "bg-alice-r1"
            && text.Text == Loc.F("Background.0044", 7)), "the subagent count was not taken from ActivityCount");
        var meter = Descendants<ProgressBar>(root).Single(bar => bar.IsVisible);
        Assert(Math.Abs(meter.Value - 1.0 / 3) < .001, "the plan meter did not reflect reported counts");
        var steps = Descendants<HubIcon>(root).Where(icon => icon.Name == "Step").ToArray();
        Assert(steps.Select(icon => icon.Kind).SequenceEqual(new[] { "Check", "Play", "Clock" })
            && Descendants<TextBox>(root).Single(text => text.Name == "StepText" && text.FontWeight == FontWeights.SemiBold)
                .DataContext is ChatListPlanStep { Status: ReceiverWorkPlanStatuses.InProgress },
            "the current plan step is not distinct from completed and pending steps");
    }

    private static void CheckActivityFocus(Button button)
    {
        var glyph = Descendants<Border>(button).Single(b => b.Name is "OperationGlyph" or "GlyphHost");
        Assert(button.IsKeyboardFocused && glyph.BorderThickness == new Thickness(0)
            && Face(button).BorderBrush == button.FindResource("Brush.BorderStrong")
            && button.Background == button.FindResource("Brush.Surface.SelectedRow"),
            $"expected row focus without an icon outline on {button.DataContext.GetType().Name}");
    }

    private static void SendRowKey(Button from, Key key)
    {
        Assert(from.IsKeyboardFocused, $"{key} did not start at the intended row");
        InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(from),
            Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent, Source = from });
        Drain();
    }

    private static void TabToActivity(Button from, Button to)
    {
        SendRowKey(from, Key.Tab);
        Assert(to.IsKeyboardFocused, $"Tab from {from.DataContext.GetType().Name} did not reach {to.DataContext.GetType().Name}");
        CheckActivityFocus(to);
    }

    private static Border Face(Button row) => (Border)row.Template.FindName("Face", row);

    private static void CheckRowHover(Button row, Action? capture = null)
    {
        // Exercise the actual WPF template triggers without moving the desktop cursor.
        var hover = (DependencyPropertyKey)typeof(UIElement).GetField("IsMouseOverPropertyKey",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        var previous = row.IsMouseOver;
        try
        {
            row.SetValue(hover, true);
            Drain();
            Assert(Face(row).Background == row.FindResource("Brush.Hover") && row.Background is not LinearGradientBrush,
                "hover lost feedback or restored the identity tint");
            capture?.Invoke();
            row.SetValue(hover, false);
            Assert(Face(row).Background is SolidColorBrush { Color.A: 0 }, "row kept a default background after hover");
        }
        finally { row.SetValue(hover, previous); }
    }

    private static void CheckTimelinePopout(Phase1MainWindowFixture fixture, string? output)
    {
        var thread = fixture.Root1.InlineThread!;
        var myReply = new MessageItemViewModel(null, "请把复测结果附在这条回复下。", fixture.TopicOnlyReply.CreatedAt.AddSeconds(15))
        {
            MessageId = Guid.NewGuid(), ParentMessageId = fixture.Root1.MessageId, ReplyToMessageId = fixture.TopicOnlyReply.MessageId
        };
        var originalCount = fixture.Root1.ReplyCount;
        var pop = new ChatWindow(new ChatWindowViewModel(fixture.Shell, fixture.Group))
            { Width = 480, Height = 820, ShowActivated = false, ShowInTaskbar = false };
        pop.Show();
        try
        {
            thread.Append(myReply);
            fixture.Root1.ReplyCount = thread.Replies.Count;
            var chat = (ChatView)pop.FindName("Chat");
            var surface = (ChatListView)chat.FindName("ListSurface");
            // The fixture uses a synthetic channel without a project ID. Resolve the same
            // project/branch attribution as the main window, without fabricating an anchor.
            surface.UseAttributionSource(new ChatListGatewayAttributionSource(fixture.Gateway), fixture.ProjectId, fixture.BranchId);
            chat.SetListMode(true);
            Drain();
            var filter = (ToggleButton)chat.FindName("ListFilterButton");
            var popup = (Popup)chat.FindName("ListFilterPopup");
            Assert(Math.Abs(pop.ActualWidth - 480) < 1 && filter.IsVisible && filter.Focusable
                && filter.ToolTip is not null && Descendants<ToggleButton>(chat).Count(b => b.Name == "ListFilterButton") == 1,
                "480 DIP chat window did not expose one accessible filter");
            filter.IsChecked = true;
            filter.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Drain();
            Assert(popup.IsOpen && Descendants<RadioButton>(popup.Child).Count(r => r.IsVisible) == 2,
                "480 DIP chat window lost its granularity choices");
            Descendants<RadioButton>(popup.Child).First().RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(filter), 0, Key.Escape)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Drain();
            Assert(!popup.IsOpen && filter.IsChecked == false, $"Escape did not close the filter (open={popup.IsOpen}, checked={filter.IsChecked})");
            filter.IsChecked = true;
            filter.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Drain();
            Assert(popup.IsOpen, "filter button could not reopen its popup");
            filter.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(filter), 0, Key.Escape)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Drain();
            Assert(!popup.IsOpen && filter.IsChecked == false, "Escape on the trigger did not close the pointer-opened popup");
            Phase1MainWindowFixture.SaveElement(pop, output, "timeline-popout-480.png");

            var rows = (ListBox)surface.FindName("Rows");
            var feed = surface.Activities!;
            var firstTool = feed.Items.Single(row => row.View.ActivityId == "act-read-1").View;
            var otherTool = feed.Items.Single(row => row.View.ActivityId == "act-cmd-1").View;
            var extra = Enumerable.Range(0, 60).Select(i =>
            {
                var at = firstTool.StartedAt.AddMinutes(3).AddSeconds(5 + i * .7);
                var duration = 120 + i * 73;
                var group = i / 3;
                return (group % 2 == 0 ? firstTool : otherTool) with
                {
                    ActivityId = $"long-{i}", Sequence = 11 + i,
                    Subtype = new[] { "read", "edit", "command", "search", "read", "read", "skill", "fetch" }[(i + group * 2) % 8],
                    StartedAt = at, ObservedAt = at.AddMilliseconds(duration), EndedAt = at.AddMilliseconds(duration), DurationMs = duration,
                    Summary = null, TurnKey = null, PlanEntryId = null, SessionTaskId = null
                };
            }).ToArray();
            feed.ApplyPage(new TimelineActivityPage(fixture.ProjectId, fixture.BranchId, extra, false, 70));
            Drain();
            Assert(surface.VisibleRows.OfType<ChatListActivityGroupViewModel>().Any(group =>
                group.Tags is [{ Count: 2, Text: var label }, { Count: 1 }] && label.EndsWith("×2", StringComparison.Ordinal)),
                "repeated activity type was not counted in a single tag");
            var run = surface.VisibleRows.OfType<ChatListActivityGroupViewModel>().Single(group =>
                group.Items.OfType<ChatListActivityRowViewModel>().Any(item => item.View.ActivityId == "list-read"));
            var plan = surface.Activities!.Items.Single(item => item.View.ActivityId == "act-plan-1");
            Button Header(object row)
            {
                rows.ScrollIntoView(row);
                rows.UpdateLayout();
                Drain();
                var container = (DependencyObject)rows.ItemContainerGenerator.ContainerFromItem(row);
                return Descendants<Button>(container).Single(button => button.Name == "RowButton" && button.DataContext == row);
            }
            foreach (var theme in new[] { ThemeChoice.Light, ThemeChoice.Dark })
            foreach (var width in new[] { 480, 1100 })
            {
                fixture.SetTheme(theme);
                pop.Activate();
                pop.Width = width;
                pop.Height = 1020;
                Drain();
                var viewer = Descendants<ScrollViewer>(rows).First();
                var suffix = theme == ThemeChoice.Dark ? $"{width}" : $"light-{width}";
                viewer.ScrollToBottom();
                Drain();
                Phase1MainWindowFixture.SaveElement(pop, output, $"timeline-closed-{suffix}.png");
                var pending = Header(fixture.PendingApproval);
                Assert(pending.Focus(), "pending approval could not receive focus");
                InvokeButton(pending);
                Drain();
                Assert(pending.IsKeyboardFocused && !fixture.PendingApproval.IsListExpanded, "closing an approval moved focus");
                InvokeButton(pending);
                Drain();
                Assert(pending.IsKeyboardFocused && fixture.PendingApproval.IsListExpanded, "opening an approval moved focus");
                var header = Header(run);
                var skill = surface.Activities.Items.Single(item => item.View.ActivityId == "list-skill");
                var skillButton = Header(skill);
                Assert(skillButton.Focus(), "could not focus the previous activity");
                TabToActivity(skillButton, header);
                SendRowKey(header, Key.Enter);
                Assert(header.IsKeyboardFocused && run.IsExpanded, "expanding the group moved focus");
                var tool = Descendants<Button>((DependencyObject)rows.ItemContainerGenerator.ContainerFromItem(run))
                    .Single(button => button.Name == "RowButton" && button.DataContext == run.Items[0]);
                CheckActivityFocus(header);
                TabToActivity(header, tool);
                SendRowKey(tool, Key.Enter);
                Assert(((ChatListActivityRowViewModel)run.Items[0]).IsExpanded, "tool did not open");
                CheckActivityFocus(tool);
                viewer.ScrollToBottom();
                Drain();
                var column = (FrameworkElement)rows.ItemContainerGenerator.ContainerFromItem(run);
                Assert(Math.Abs(column.ActualWidth - chat.ChatColumnWidth) <= 1,
                    $"timeline width {column.ActualWidth} differs from chat column {chat.ChatColumnWidth} at {pop.ActualWidth} DIP");
                Console.WriteLine($"Timeline {pop.ActualWidth} DIP: column {column.ActualWidth} DIP");
                CheckToolHierarchy(rows, run, width == 480 ? 20 : 32);
                Phase1MainWindowFixture.SaveElement(pop, output, $"timeline-tools-{suffix}.png");
                if (width == 1100)
                {
                    CheckRowHover(skillButton, () =>
                        Phase1MainWindowFixture.SaveElement(pop, output, $"timeline-hover-{suffix}.png"));
                }
                SendRowKey(tool, Key.Enter);
                Assert(tool.IsKeyboardFocused && !((ChatListActivityRowViewModel)run.Items[0]).IsExpanded, "closing a tool moved focus");
                CheckActivityFocus(tool);
                header.Focus();
                SendRowKey(header, Key.Enter);
                Assert(header.IsKeyboardFocused && !run.IsExpanded, "closing the group moved focus");
                CheckActivityFocus(header);
                viewer.ScrollToTop();
                Drain();
                var mixedGroup = surface.VisibleRows.OfType<ChatListActivityGroupViewModel>()
                    .Single(group => group.Items.Contains(fixture.DirectReplyToRoot1));
                Assert(mixedGroup.Items is [ChatListActivityRowViewModel { View.Subtype: "read" },
                    ChatListBackgroundRowViewModel { IsSubagent: true }, ChatListActivityRowViewModel { View.Subtype: "edit" },
                    MessageItemViewModel { ReplyToMessageId: not null }] && !mixedGroup.IsExpanded, "mixed friend run lost order or default collapse");
                var mixedButton = Header(mixedGroup);
                CheckSummaryTags(mixedButton, expectOverflow: false);
                Phase1MainWindowFixture.SaveElement(pop, output, $"mixed-closed-{suffix}.png");
                Assert(mixedButton.Focus(), "mixed header could not receive focus");
                InvokeButton(mixedButton);
                Drain();
                Assert(mixedButton.IsKeyboardFocused && mixedGroup.IsExpanded, "mixed group lost focus on open");
                CheckActivityFocus(mixedButton);
                var mixedContainer = (DependencyObject)rows.ItemContainerGenerator.ContainerFromItem(mixedGroup);
                var ordered = Descendants<Button>(mixedContainer).Where(b => b.Name == "RowButton" && b.DataContext != mixedGroup);
                Assert(ordered.Select(b => b.DataContext).SequenceEqual(mixedGroup.Items) && ordered.All(b => b.ActualHeight <= 42),
                    "expanded mixed items moved or wrapped");
                CheckTimelineMarkers(rows, mixedContainer, width == 480 ? 20 : 32);
                CheckSummaryTags(mixedButton, expectOverflow: false);
                var summaries = Descendants<Border>(mixedButton).Where(b => b.Name == "SummaryTag").ToArray();
                var labels = ordered.Select(button => Descendants<Border>(button)
                    .Single(b => b.IsVisible && b.Name is "OperationTag" or "BackgroundTag" or "ReplyTag")).ToArray();
                Assert(labels.Select(tag => tag.Background).SequenceEqual(summaries.Select(tag => tag.Background))
                    && labels.Select(tag => tag.Tag).SequenceEqual(summaries.Select(tag => tag.Tag)),
                    "expanded rows lost their summary tag colors or order");
                Phase1MainWindowFixture.SaveElement(pop, output, $"mixed-open-{suffix}.png");
                TabToActivity(mixedButton, ordered.First());
                TabToActivity(ordered.First(), ordered.ElementAt(1));
                var mine = Descendants<Button>(rows).Single(b => b.Name == "RowButton" && b.DataContext == fixture.Root1);
                var reply = Descendants<Button>(rows).Single(b => b.Name == "RowButton" && b.DataContext == myReply);
                Assert(mine.Focus() && Face(mine).BorderBrush == rows.FindResource("Brush.FocusRing"),
                    "my message lost its keyboard focus ring");
                Assert(reply.Focus() && Face(reply).BorderBrush == rows.FindResource("Brush.FocusRing")
                    && Descendants<Button>(reply).Any(b => b.Name == "QuoteCapsule" && b.IsVisible),
                    "my reply lost its keyboard focus ring or quote");
                CheckRowHover(mine, () => Phase1MainWindowFixture.SaveElement(pop, output, $"mine-feedback-{suffix}.png"));
                CheckRowHover(reply);
                var planButton = Header(plan);
                Assert(Descendants<Border>(planButton).Any(tag => tag.Name == "OperationTag"
                    && tag.Background == rows.FindResource("Brush.Timeline.PlanSoft"))
                    && Descendants<Border>(rows).Any(tag => tag.Name == "ThreadTag" && tag.IsVisible
                        && tag.Background == rows.FindResource("Brush.Timeline.SkillSoft")), "plan or topic tag missing");
                Phase1MainWindowFixture.SaveElement(pop, output, $"timeline-plan-closed-{suffix}.png");
                Assert(planButton.Focus(), "the plan header could not receive focus");
                InvokeButton(planButton);
                Drain();
                Assert(planButton.IsKeyboardFocused && plan.IsExpanded, "opening the plan moved focus");
                CheckActivityFocus(planButton);
                rows.ScrollIntoView(plan);
                Drain();
                CheckPlanHierarchy(rows, plan);
                CheckTimelineTypography(rows);
                Phase1MainWindowFixture.SaveElement(pop, output, $"timeline-plan-{suffix}.png");
                if (width == 480 && fixture.Shell.Settings.TimelineFont.Families.Contains("Consolas"))
                {
                    var pref = fixture.Shell.Settings.TimelineFont;
                    var menu = planButton.ContextMenu!;
                    menu.PlacementTarget = planButton;
                    menu.IsOpen = true;
                    Drain();
                    var jump = (MenuItem)menu.Items[0];
                    Assert(menu.IsOpen && menu.PlacementTarget == planButton && jump.DataContext == plan
                        && jump.IsVisible && jump.Focus(), "plan menu lost keyboard access or attribution");
                    var han = ChineseChoice(pref);
                    fixture.Shell.Settings.MenuFont.ChineseFamily = han;
                    fixture.Shell.Settings.MenuFont.Family = "Consolas";
                    fixture.Shell.Settings.MenuFont.Size = 15;
                    Drain();
                    CheckMixedFont(jump.FontFamily, han, "Consolas");
                    Assert(jump.FontSize == 15,
                        "the open context menu ignored the menu font");
                    menu.IsOpen = false;
                    fixture.Shell.Settings.MenuFont.ChineseFamily = string.Empty;
                    fixture.Shell.Settings.MenuFont.Family = string.Empty;
                    fixture.Shell.Settings.MenuFont.ResetSize.Execute(null);
                    pref.ChineseFamily = han;
                    pref.Family = "Consolas";
                    Drain();
                    var mixed = Descendants<TextBlock>(rows).First(block => block.Name == "Preview" && block.IsVisible
                        && block.Text.Contains("xaml", StringComparison.Ordinal));
                    CheckMixedFont(mixed.FontFamily, han, "Consolas");
                    Assert(mixed.FontSize == 13 && mixed.TextTrimming == TextTrimming.CharacterEllipsis, "mixed timeline font or fallback missing");
                    Phase1MainWindowFixture.SaveElement(pop, output, $"timeline-consolas-{suffix}.png");
                    pref.Size = 16;
                    Drain();
                    CheckTimelineTypography(rows);
                    Assert(mixed.FontSize == 16 && mixed.ActualHeight < 32 && planButton.ActualHeight <= 42,
                        "the narrow font switch wrapped a timeline header");
                    CheckSummaryTags(mixedButton, expectOverflow: true);
                    Phase1MainWindowFixture.SaveElement(pop, output, $"timeline-16px-{suffix}.png");
                    pref.Size = 13;
                    pref.ChineseFamily = string.Empty;
                    pref.Family = string.Empty;
                    Drain();
                    planButton.Focus();
                }
                InvokeButton(planButton);
                Drain();
                Assert(planButton.IsKeyboardFocused && !plan.IsExpanded, "closing the plan moved focus");
                InvokeButton(mixedButton);
                Drain();
                Assert(surface.NavigateTo(ChatListLocateRequest.FromRow(fixture.DirectReplyToRoot1)) == ChatListLocateResult.Revealed,
                    "direct reply in collapsed mixed group could not be located");
                Drain();
                Assert(mixedGroup.IsExpanded && fixture.DirectReplyToRoot1.IsListExpanded &&
                    surface.VisibleRows.Contains(fixture.PendingApproval), "locating a reply lost the group or pending card");
                fixture.DirectReplyToRoot1.IsListExpanded = false;
                mixedGroup.IsExpanded = false;
                Drain();
            }

            CheckTimelineThoughts(fixture, pop, surface, rows, output);
            pop.Width = 480;
            Descendants<ScrollViewer>(rows).First().ScrollToTop();
            Drain();
            var live = surface.VisibleRows.OfType<ChatListActivityGroupViewModel>()
                .Single(group => group.Items.Contains(fixture.DirectReplyToRoot1));
            var liveHeader = Header(live);
            if (!live.IsExpanded) InvokeButton(liveHeader);
            Drain();
            CheckMixedProgressFocus(fixture, rows, live, liveHeader);
        }
        finally
        {
            pop.Close();
            thread.Replies.Remove(myReply);
            fixture.Root1.ReplyCount = originalCount;
            Drain();
        }
    }

    private static void CheckTimelineThoughts(Phase1MainWindowFixture fixture, ChatWindow pop, ChatListView surface, ListBox rows, string? output)
    {
        var work = fixture.Group.Work;
        var previous = work.Build;
        var alice = fixture.Alice;
        var source = previous.Friends.Single(friend => friend.Owner.AgentId == alice.AgentId);
        var started = fixture.Root1.CreatedAt.AddSeconds(90);
        const string summary = "检查登录重连时的状态同步";
        const string detail = summary + "\n样例进度：已核对缓存更新，正在复查并发请求。";
        var item = new ReceiverWorkItem
        {
            Id = "sample-thinking", Kind = ReceiverWorkItemKinds.Thought, Status = ReceiverWorkItemStatuses.Running,
            StartedAt = started, Title = "Model thinking", Text = summary
        };
        void Apply(int revision, string? text, bool current = true, bool planned = true)
        {
            var next = item with { Text = text };
            var snapshot = source.Snapshot with
            {
                UpdatedAt = started.AddSeconds(revision),
                Steps = planned ? [new ReceiverWorkStep { PlanEntryId = "p2", Items = [next] }] : [],
                UnplannedActivity = planned ? null : new ReceiverWorkActivity { Items = [next] }
            };
            work.Apply(new ReceiverWorkListView
            {
                ProjectId = fixture.ProjectId,
                Items = [new ReceiverWorkView
                {
                    AgentId = alice.AgentId!.Value, AgentName = alice.Name, MembershipId = alice.MembershipId!.Value,
                    BranchId = fixture.BranchId, SessionKey = source.SessionKey, Revision = revision,
                    ReceivedAt = snapshot.UpdatedAt, Current = current, Snapshot = snapshot
                }]
            }, new Dictionary<Guid, WorkOwner> { [source.Owner.AgentId] = source.Owner });
            Drain();
        }

        IEnumerable<ChatListThoughtRowViewModel> Thoughts() => surface.VisibleRows.SelectMany(row =>
            row is ChatListActivityGroupViewModel run ? run.Items : new[] { row }).OfType<ChatListThoughtRowViewModel>();
        var preferences = fixture.Shell.FriendThoughts;
        var friend = preferences.Friend;
        try
        {
            Apply(3, summary);
            var thought = Thoughts().Single();
            var mixed = surface.VisibleRows.OfType<ChatListActivityGroupViewModel>().Single(run => run.Items.Contains(thought));
            Assert(mixed.Items[1] == thought && mixed.Items.Contains(fixture.DirectReplyToRoot1)
                && mixed.Tags.Any(tag => tag.Label == Loc.T("Work.0168")) && thought.Detail is null && thought.Preview == summary
                && !thought.AccessibleText.Contains(summary) && !mixed.AccessibleText.Contains(summary),
                "desktop activity lost its chronological position, tag or disclosure boundary");
            Descendants<ScrollViewer>(rows).First().ScrollToTop();
            mixed.IsExpanded = true;
            Drain();
            Button ThoughtButton() => Descendants<Button>(rows).Single(b => b.Name == "RowButton" && b.DataContext == thought);
            var button = ThoughtButton();
            var parent = Descendants<Button>(rows).Single(b => b.Name == "RowButton" && b.DataContext == mixed);
            var first = Descendants<Button>(rows).Single(b => b.Name == "RowButton" && b.DataContext == mixed.Items[0]);
            Assert(parent.Focus(), "could not focus the mixed group");
            TabToActivity(parent, first);
            TabToActivity(first, button);
            SendRowKey(button, Key.Enter);
            Apply(4, detail);
            Assert(Thoughts().Single() == thought && thought.IsExpanded && button.IsKeyboardFocused && thought.Preview is null
                && Descendants<TextBox>(rows).Any(text => text.Name == "ThoughtText" && text.IsVisible && text.Text == detail
                    && text.Foreground == rows.FindResource("Brush.TextSubtle")), "expanded thought lost live content or focus");
            CheckActivityFocus(button);
            foreach (var (theme, width) in new[] { (ThemeChoice.Light, 1100), (ThemeChoice.Dark, 480) })
            {
                fixture.SetTheme(theme);
                pop.Width = width;
                Drain();
                Assert(ThoughtButton().ActualHeight <= 42, "thought row wrapped");
                CheckActivityFocus(button);
                Phase1MainWindowFixture.SaveElement(pop, output, $"thought-{width}.png");
                // Same focused button after switching to pointer mode: no persistent row or glyph outline.
                try
                {
                    FocusCue.Current.SetCurrentValue(FocusCue.IsKeyboardNavigationProperty, false);
                    Drain();
                    Assert(button.IsKeyboardFocused && button.Background is SolidColorBrush { Color.A: 0 }
                        && Face(button).BorderBrush is SolidColorBrush { Color.A: 0 }
                        && Descendants<Border>(button).Single(b => b.Name == "OperationGlyph").BorderThickness == new Thickness(0),
                        "pointer mode retained a focus outline");
                    Phase1MainWindowFixture.SaveElement(pop, output, $"thought-pointer-{width}.png");
                }
                finally { FocusCue.Current.SetCurrentValue(FocusCue.IsKeyboardNavigationProperty, true); }
            }
            SendRowKey(button, Key.Enter);
            CheckActivityFocus(button);
            Assert(!thought.IsExpanded && thought.Detail is null && thought.Preview == summary, "thought failed to fold in place");
            Phase1MainWindowFixture.SaveElement(pop, output, "thought-folded-480.png");
            surface.Filter!.ShowThoughts = false;
            Assert(!Thoughts().Any(), "timeline filter left a thought visible");
            surface.Filter.Clear();
            Apply(5, detail, current: false, planned: false);
            Assert(Thoughts().Single().Timing == Loc.T("Background.0025") && thought.StatusIconKind != "Play",
                "last-known unplanned thought was marked live");
            Apply(6, null);
            Assert(!Thoughts().Any() && thought.Preview is null, "withheld thought produced a row or left stale text");
            Apply(7, detail);
            var old = Thoughts().Single();
            old.IsExpanded = true;
            // Reproduce the connection's restart order: clear work, reattach, then re-read this branch.
            work.Clear();
            surface.SetCurrentValue(ChatListView.GroupProperty, null);
            surface.SetCurrentValue(ChatListView.GroupProperty, fixture.Group);
            Drain();
            Assert(!Thoughts().Any() && old.Detail is null, "detached work survived a branch restart");
            Apply(7, detail);
            var active = Thoughts().Single();
            Assert(active != old && active.Preview == summary && !active.IsExpanded, "branch snapshot was not restored folded");
            var reopened = surface.VisibleRows.OfType<ChatListActivityGroupViewModel>().Single(run => run.Items.Contains(active));
            reopened.IsExpanded = true;
            Descendants<ScrollViewer>(rows).First().ScrollToTop();
            active.IsExpanded = true;
            Drain();
            Assert(Descendants<TextBox>(rows).Any(block => block.IsVisible && block.Name == "ThoughtText" && block.Text == detail),
                "restored work was not readable before switch-off");
            preferences.Friend = new MemberViewModel(alice.Name, "frontend", alice.StartColor, alice.EndColor, Presence.Working, "", [])
                { AgentId = alice.AgentId, Version = 1 };
            preferences.ShowThoughts = false;
            Assert(preferences.IsBusy && !Thoughts().Any() && active.Detail is null && active.Preview is null,
                "switch-off did not immediately suppress a separate conversation member");
            Apply(8, detail);
            Assert(!Thoughts().Any() && !Descendants<TextBox>(rows).Any(block => block.Name == "ThoughtText" && block.IsVisible),
                "an incoming update redisplayed a thought while saving");
            Phase1MainWindowFixture.SaveElement(pop, output, "thought-off-480.png");
            fixture.ConfirmThoughtSwitchOff();
            Drain();
            Apply(9, detail);
            Assert(!alice.ShowThoughts && !Thoughts().Any(), "late snapshot restored a disabled thought");
        }
        finally
        {
            preferences.Friend = friend;
            work.ApplyBuilt(previous, WorkProjection.Create(previous, work.Scope, null, DateTimeOffset.UtcNow), work.Scope);
            alice.SetShowThoughts(true);
            Drain();
        }
    }

    private static void CheckMixedProgressFocus(Phase1MainWindowFixture fixture, ListBox rows,
        ChatListActivityGroupViewModel group, Button header)
    {
        var tasks = fixture.Group.Background;
        var helper = group.Items.OfType<ChatListBackgroundRowViewModel>().Single();
        var container = (DependencyObject)rows.ItemContainerGenerator.ContainerFromItem(group);
        Button Child(object item) => Descendants<Button>(container).Single(b => b.Name == "RowButton" && b.DataContext == item);
        var subagent = Child(helper);
        var reply = Child(fixture.DirectReplyToRoot1);
        var icon = Descendants<HubIcon>(header).Single(i => i.Name == "Status");
        var count = Descendants<TextBlock>(subagent).Single(b => b.Name == "ActivityCount");
        var state = Descendants<TextBlock>(subagent).Single(b => b.Name == "State");
        var unloaded = false;
        foreach (var button in new[] { header, subagent, reply }) button.Unloaded += (_, _) => unloaded = true;
        Assert(helper.IsRunning && icon.Kind == "Play", "mixed progress fixture must start running");

        void Advance(Button target, string name, int operations, bool failed = false)
        {
            Assert(target.Focus() && target.IsKeyboardFocused, $"{name} did not receive initial focus");
            var before = helper.Item.Row;
            var view = before.Source;
            var updated = view.Task.UpdatedAt.AddSeconds(1);
            var next = view with
            {
                ReceivedAt = updated,
                Task = view.Task with
                {
                    UpdatedAt = updated, ActivityCount = operations,
                    Status = failed ? ReceiverWorkItemStatuses.Failed : ReceiverWorkItemStatuses.Running,
                    EndedAt = failed ? updated : null
                }
            };
            var incoming = tasks.Items.Select(item => item.Key == before.Key
                ? BackgroundTaskRow.Create(next, before.Owner, updated) : item.Row).ToArray();
            tasks.Apply(incoming.Select(row => row.Source).ToArray(), incoming);
            Drain();
            Assert(!ReferenceEquals(before, helper.Item.Row) && helper.Item.Row.Source == next, "task update did not reach the live item");
            Assert(!unloaded && target.IsKeyboardFocused && rows.Items.Contains(group) && group.IsExpanded,
                $"progress replaced the mixed group or lost {name} focus (unloaded={unloaded}, focused={target.IsKeyboardFocused}, retained={rows.Items.Contains(group)})");
            Assert(count.Text == Loc.F("Background.0044", operations) && state.Text == helper.Item.StatusText
                && icon.Kind == (failed ? "Warning" : "Play"), "group or child progress was stale");
        }

        Advance(header, "header", 8);
        Advance(subagent, "subagent", 9);
        Advance(reply, "reply", 10);
        Advance(reply, "reply on failure", 11, failed: true);
    }

    private static MainWindowViewModel CreateShellModel(string dataDir) =>
        new(new Info(),
            ContextMenuServiceProxy.Make<IQueryService>((method, _) => method.Name switch
            {
                nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new ProjectsResult { Projects = [] }),
                _ => throw new NotSupportedException(method.Name)
            }),
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<IAdminService>((method, _) => method.Name switch
            {
                nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult { Teams = [] }),
                _ => throw new NotSupportedException(method.Name)
            }),
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(dataDir));

    private static Window Show(FrameworkElement content, double width, double height)
    {
        var window = new Window
        {
            Content = content, Width = width, Height = height,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false,
            Left = -2400, Top = 0
        };
        window.Show();
        Drain();
        return window;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void InvokeButton(Button button) =>
        ((System.Windows.Automation.Provider.IInvokeProvider)new System.Windows.Automation.Peers.ButtonAutomationPeer(button)
            .GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke)!).Invoke();

    private static void Drain() => Phase1MainWindowFixture.Drain();

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("ChatRedesignPhase1Checks: " + message);
    }

    private static void CheckBubbleLocateAndWidths(string? output)
    {
        // 1. Wide 1400 DIP full reading column (1080 DIP) + composer (780 DIP) + 48 DIP avatars + 900 DIP pending bar
        using (var wide = Phase1MainWindowFixture.Open(width: 1400, height: 1050, theme: ThemeChoice.Light, railExpanded: false))
        {
            var chat = wide.ChatView;
            var composerHost = (FrameworkElement)chat.FindName("ComposerCardHost");
            Assert(Math.Abs(chat.ChatColumnWidth - 1080) <= 1 && Math.Abs(composerHost.ActualWidth - 780) <= 1,
                $"1400 DIP collapsed-rail chat did not hit 1080/780 DIP: col={chat.ChatColumnWidth:F1}, composer={composerHost.ActualWidth:F1}");
            var avatars = Descendants<Avatar>(chat).Where(a => a.IsVisible && a.Size >= 40).ToList();
            Assert(avatars.Count > 0 && avatars.All(a => Math.Abs(a.Size - 48) < 0.5 && Math.Abs(a.ActualWidth - 48) <= 1),
                "wide chat bubble avatars were not restored to 48 DIP");
            wide.CaptureWindow(output, "chat-wide-1400-after.png");
            var bubbleMaxWidth = Descendants<Border>(chat).First(b => b.Name == "Bubble" && b.IsVisible).MaxWidth;
            wide.SwitchToListTab();
            var rows = (ListBox)wide.ListSurface.FindName("Rows");
            rows.ScrollIntoView(wide.PendingApproval);
            rows.UpdateLayout();
            Drain();
            var row = (FrameworkElement)rows.ItemContainerGenerator.ContainerFromItem(wide.PendingApproval);
            Assert(Math.Abs(row.ActualWidth - bubbleMaxWidth) <= 1,
                $"wide timeline row {row.ActualWidth} differs from bubble maximum {bubbleMaxWidth}");
        }

        // 2. Priority order + inline/footer parity + current-page, history-load, deleted, cross-branch & no-target locate
        var now = DateTimeOffset.Now.AddMinutes(-10);
        var member = new MemberViewModel("前端 · 灵雀", "frontend", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        { AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid() };
        var inlineMember = new MemberViewModel("测试 · 蓝雀", "qa", Colors.Teal, Colors.SeaGreen, Presence.Idle, "", [])
        { AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid() };
        var channel = new Channel();
        var group = new GroupViewModel("定位与窄窗核对", "合成数据", [Colors.CadetBlue], [member, inlineMember], channel)
        { ProjectId = Guid.NewGuid() };

        var currentRootId = Guid.NewGuid();
        var triggerId = Guid.NewGuid();
        var unloadedAnchorId = Guid.NewGuid();
        var deletedId = Guid.NewGuid();
        var otherBranchId = Guid.NewGuid();
        var quotedId = Guid.NewGuid();

        var currentRoot = new MessageItemViewModel(null, "当前页锚点消息，用于验证活动气泡内定位按钮直达正文。", now) { MessageId = currentRootId };
        var quotedMsg = new MessageItemViewModel(null, "被引用消息，用于验证无归属时回退到被回复消息。", now.AddSeconds(10)) { MessageId = quotedId };
        var friendCurrent = new MessageItemViewModel(member, "有触发消息和底栏的活动气泡。", now.AddSeconds(20)) { MessageId = Guid.NewGuid() };
        var friendInline = new MessageItemViewModel(inlineMember, "无底栏时的内联定位按钮。", now.AddSeconds(30))
        {
            MessageId = Guid.NewGuid(),
            ReplyToMessageId = quotedId,
            ReplyToText = "回复 我：被引用消息"
        };
        var friendNoTarget = new MessageItemViewModel(member, "无可定位目标的旧消息。", now.AddSeconds(40)) { MessageId = Guid.NewGuid() };

        // Priority unit assertions on FriendActivityBubbleViewModel
        var priorityBubble = new FriendActivityBubbleViewModel(group, member, member.AgentId!.Value.ToString("N"), "prio");
        priorityBubble.UpdateState([friendInline], [], [], null, null, [], historical: true, new Dictionary<Guid, MessageItemViewModel>());
        priorityBubble.SelectEntry(0);
        Assert(priorityBubble.LocateMessageTargetId == quotedId && priorityBubble.CanLocateInChat && priorityBubble.ShowInlineLocateAction,
            "fallback to QuoteJumpTargetId failed when trigger/anchor are null");
        priorityBubble.UnloadedAnchorMessageId = unloadedAnchorId;
        Assert(priorityBubble.LocateMessageTargetId == unloadedAnchorId, "UnloadedAnchorMessageId did not precede QuoteJumpTargetId");
        priorityBubble.AnchorRootMessageId = currentRootId;
        Assert(priorityBubble.LocateMessageTargetId == currentRootId, "AnchorRootMessageId did not precede UnloadedAnchorMessageId");
        priorityBubble.TriggerMessageId = triggerId;
        Assert(priorityBubble.LocateMessageTargetId == triggerId, "TriggerMessageId did not take highest priority");
        var emptyBubble = new FriendActivityBubbleViewModel(group, member, member.AgentId!.Value.ToString("N"), "empty");
        emptyBubble.UpdateState([friendNoTarget], [], [], null, null, [], historical: true, new Dictionary<Guid, MessageItemViewModel>());
        emptyBubble.SelectEntry(0);
        Assert(emptyBubble.LocateMessageTargetId is null && !emptyBubble.CanLocateInChat && !emptyBubble.ShowInlineLocateAction,
            "bubble without any target still exposed locate-in-chat action");

        // Live ChatView navigation host supporting: current page, history load, deleted, cross-branch
        group.AppendTimeline(currentRoot, now);
        group.AppendTimeline(quotedMsg, now.AddSeconds(10));
        group.AppendTimeline(friendInline, now.AddSeconds(30));

        var loadedHistoryTargets = new List<Guid>();
        var olderLoaded = new MessageItemViewModel(null, "更早历史页里的原始触发消息。", now.AddMinutes(-30)) { MessageId = unloadedAnchorId };
        var navHost = new LocateTestHost(group, async (id, ct) =>
        {
            loadedHistoryTargets.Add(id);
            await Task.Yield();
            if (id == unloadedAnchorId)
            {
                if (!group.TimelineItems.Contains(olderLoaded))
                {
                    group.PrependTimeline([(olderLoaded, olderLoaded.CreatedAt)], 0);
                    group.RefreshChatStream();
                }
                return new MessageNavigationTarget(group, olderLoaded, null, olderLoaded);
            }
            if (id == deletedId)
                throw new HarnessHubBusinessException(BusinessErrorCodes.NotFound, "not found");
            if (id == otherBranchId)
                throw new InvalidOperationException(Loc.F("Conn.0003", "旧设计分支"));
            throw new InvalidOperationException(Loc.T("Conn.0004"));
        });

        var actionCurrent = ReceiverKeys.ActionId(Guid.NewGuid());
        var actionUnloaded = ReceiverKeys.ActionId(Guid.NewGuid());
        var actionDeleted = ReceiverKeys.ActionId(Guid.NewGuid());
        var actionOtherBranch = ReceiverKeys.ActionId(Guid.NewGuid());
        var msgUnloaded = new MessageItemViewModel(member, "原触发消息在更早历史页里。", now.AddSeconds(50)) { MessageId = Guid.NewGuid() };
        var msgDeleted = new MessageItemViewModel(member, "原触发消息已被删除。", now.AddSeconds(60)) { MessageId = Guid.NewGuid() };
        var msgOtherBranch = new MessageItemViewModel(member, "原触发消息在另一分支。", now.AddSeconds(70)) { MessageId = Guid.NewGuid() };
        group.AppendTimeline(friendCurrent, now.AddSeconds(20));
        group.AppendTimeline(msgUnloaded, now.AddSeconds(50));
        group.AppendTimeline(msgDeleted, now.AddSeconds(60));
        group.AppendTimeline(msgOtherBranch, now.AddSeconds(70));
        group.TurnAnchorResolver = new StaticLocateResolver(new Dictionary<Guid, FriendTurnAttribution>
        {
            [friendCurrent.MessageId!.Value] = new(AnchorRootMessageId: currentRootId, SourceMessageId: currentRootId, ActionId: actionCurrent, MembershipId: member.MembershipId, AgentId: member.AgentId, IsConfirmed: true),
            [msgUnloaded.MessageId!.Value] = new(AnchorRootMessageId: null, SourceMessageId: null, ActionId: actionUnloaded, MembershipId: member.MembershipId, AgentId: member.AgentId, UnloadedAnchorMessageId: unloadedAnchorId, IsConfirmed: true),
            [msgDeleted.MessageId!.Value] = new(AnchorRootMessageId: null, SourceMessageId: deletedId, ActionId: actionDeleted, MembershipId: member.MembershipId, AgentId: member.AgentId, UnloadedAnchorMessageId: deletedId, IsConfirmed: true),
            [msgOtherBranch.MessageId!.Value] = new(AnchorRootMessageId: null, SourceMessageId: otherBranchId, ActionId: actionOtherBranch, MembershipId: member.MembershipId, AgentId: member.AgentId, UnloadedAnchorMessageId: otherBranchId, IsConfirmed: true)
        });
        group.RefreshChatStream();

        static void WaitUntil(Func<bool> predicate, string reason)
        {
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (!predicate() && DateTime.UtcNow < deadline) { Drain(); Thread.Sleep(10); }
            Assert(predicate(), reason);
        }

        var view = new ChatView { DataContext = navHost };
        var window = Show(view, 900, 720);
        try
        {
            Drain();
            var list = ((ChatHistoryHost)view.FindName("MessageHistory")).ActiveList!;
            var feedback = (TextBlock)view.FindName("ChatLocateFeedback");
            var notice = (FrameworkElement)view.FindName("BarSessionNotice");

            FriendActivityBubbleView RealizeBubble(MessageItemViewModel msg)
            {
                var vm = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.CurrentMessage == msg);
                list.ScrollIntoView(vm);
                list.UpdateLayout();
                Drain();
                return Descendants<FriendActivityBubbleView>(view).Single(v => ReferenceEquals(v.DataContext, vm));
            }

            // (a) A message with a footer still locates from the body.
            var currentView = RealizeBubble(friendCurrent);
            var currentBtn = (Button)currentView.FindName("LocateInChatButton");
            Assert(currentBtn.IsVisible && currentBtn.VerticalAlignment == VerticalAlignment.Top
                && !((Border)currentView.FindName("ProcessFooter")).IsAncestorOf(currentBtn),
                "message locate action should be at the top of the body");
            InvokeButton(currentBtn);
            Drain();
            Assert(!view.IsListMode && feedback.Visibility == Visibility.Collapsed && loadedHistoryTargets.Count == 0,
                "current-page locate should resolve via fast path without error feedback");

            // (b) The same button supports the quoted-message fallback.
            var inlineView = RealizeBubble(friendInline);
            var inlineBtn = (Button)inlineView.FindName("LocateInChatButton");
            Assert(inlineBtn.IsVisible, "quoted message did not expose the locate action");
            InvokeButton(inlineBtn);
            Drain();
            Assert(!view.IsListMode && feedback.Visibility == Visibility.Collapsed,
                "inline locate button failed on current-page quoted message");

            // (c) History loading via LocateInChatButton & UnloadedAnchorChip (same path)
            var unloadedView = RealizeBubble(msgUnloaded);
            var unloadedChip = (Button)unloadedView.FindName("UnloadedAnchorChip");
            var unloadedBtn = (Button)unloadedView.FindName("LocateInChatButton");
            Assert(unloadedChip.IsVisible && unloadedBtn.IsVisible, "unloaded-anchor bubble must keep both UnloadedAnchorChip and LocateInChatButton");
            InvokeButton(unloadedBtn);
            WaitUntil(() => loadedHistoryTargets.Contains(unloadedAnchorId) && group.TimelineItems.Contains(olderLoaded),
                "history-loading locate did not trigger NavigateToMessageAsync and load older anchor");
            Drain();
            Assert(feedback.Visibility == Visibility.Collapsed && group.ChatItems.Contains(olderLoaded),
                "history-loading locate did not load and project the older anchor message");

            // (d) Deleted target -> readable feedback visible
            var deletedView = RealizeBubble(msgDeleted);
            InvokeButton((Button)deletedView.FindName("LocateInChatButton"));
            WaitUntil(() => feedback.Visibility == Visibility.Visible, "deleted locate target did not show feedback");
            Drain();
            Assert(notice.Visibility == Visibility.Visible && feedback.Text == Loc.T("Chat.0161"),
                $"deleted locate target did not show readable feedback: '{feedback.Text}'");

            // (e) Cross-branch target -> readable branch feedback visible
            var otherView = RealizeBubble(msgOtherBranch);
            InvokeButton((Button)otherView.FindName("LocateInChatButton"));
            WaitUntil(() => feedback.Text.Contains("旧设计分支", StringComparison.Ordinal),
                "cross-branch locate target did not show branch feedback");
            Drain();
            Assert(feedback.Visibility == Visibility.Visible && notice.Visibility == Visibility.Visible,
                $"cross-branch locate target did not show branch feedback: '{feedback.Text}'");

            // (f) Next successful jump clears previous error feedback
            InvokeButton((Button)RealizeBubble(friendCurrent).FindName("LocateInChatButton"));
            Drain();
            Assert(feedback.Visibility == Visibility.Collapsed, "subsequent jump did not clear previous locate error");

            // 3. Narrow 480 DIP and 420 DIP boundary + interactive composer input verification
            foreach (var narrowWidth in new[] { 480d, 420d })
            {
                window.Width = narrowWidth;
                window.Height = 680;
                Drain();
                var host = (FrameworkElement)view.FindName("ComposerCardHost");
                var input = (FrameworkElement)view.FindName("InputField");
                var composer = (TextBox)view.FindName("Composer");
                var send = (Button)view.FindName("SendButton");
                var reading = (FrameworkElement)view.FindName("ReadingArea");
                var expectedCol = ChatView.ColumnFor(reading.ActualWidth);
                Assert(Math.Abs(view.ChatColumnWidth - expectedCol) <= 1 && Math.Abs(host.ActualWidth - view.ChatColumnWidth) <= 1
                    && input.ActualWidth <= reading.ActualWidth - 40,
                    $"narrow {narrowWidth} DIP width mismatch: area={reading.ActualWidth:F1}, col={view.ChatColumnWidth:F1}, expected={expectedCol:F1}, host={host.ActualWidth:F1}");
                var beforeCount = group.TimelineItems.Count;
                composer.Focus();
                group.Draft = $"窄窗 {narrowWidth:0} 输入验证";
                Drain();
                Assert(send.IsEnabled && send.IsVisible, $"SendButton disabled or hidden at {narrowWidth} DIP");
                InvokeButton(send);
                Drain();
                Assert(group.TimelineItems.Count == beforeCount + 1 && string.IsNullOrEmpty(group.Draft),
                    $"sending message from composer failed at {narrowWidth} DIP");
                Phase1MainWindowFixture.SaveElement(window, output, $"chat-narrow-{narrowWidth:0}.png");
            }
        }
        finally { window.Close(); Drain(); }
    }

    private static void CheckTrajectoryDescriptions(string? output)
    {
        var now = DateTimeOffset.Now.AddMinutes(-10);
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var otherBranchId = Guid.NewGuid();
        var aliceId = Guid.NewGuid();
        var aliceMem = Guid.NewGuid();
        var aliceConn = Guid.NewGuid();
        var bobId = Guid.NewGuid();
        var bobMem = Guid.NewGuid();

        var alice = new MemberViewModel("前端 · 灵雀", "frontend", Color.FromRgb(0xC0, 0x73, 0x8A), Color.FromRgb(0xA6, 0x5B, 0x72), Presence.Working, "", [])
        { AgentId = aliceId, MembershipId = aliceMem, ParticipationConnectorId = aliceConn };
        alice.ApplyThoughtPreference(confirmed: true, hiding: false);
        var bob = new MemberViewModel("后端 · 石磐", "backend", Color.FromRgb(0x3B, 0x82, 0xF6), Color.FromRgb(0x25, 0x63, 0xEB), Presence.Idle, "", [])
        { AgentId = bobId, MembershipId = bobMem };

        var group = new GroupViewModel("轨迹说明核对", "合成数据", [Colors.SeaGreen], [alice, bob], new Channel())
        {
            ProjectId = projectId
        };
        group.SetUserCallName("Exia");

        var gateway = new ServiceGateway(
            ContextMenuServiceProxy.Make<IQueryService>((m, _) => m.Name == nameof(IQueryService.GetConversationBranchesAsync)
                ? Task.FromResult(new ConversationBranchesView
                {
                    ProjectId = projectId, ActiveBranchId = branchId, BranchRevision = 1,
                    Branches = [new ConversationBranchView { BranchId = branchId, ProjectId = projectId, Ordinal = 1, Title = "主线", IsActive = true, MessageCount = 4, CreatedAt = now, LastActiveAt = now, Version = 1 }]
                })
                : throw new NotSupportedException(m.Name)),
            ContextMenuServiceProxy.Make<ICommandService>((m, _) => throw new NotSupportedException(m.Name)),
            ContextMenuServiceProxy.Make<IAdminService>((m, _) => throw new NotSupportedException(m.Name)),
            ContextMenuServiceProxy.Make<IEventStreamService>((m, _) => throw new NotSupportedException(m.Name)),
            entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, ConversationBranches = true });

        using var branches = new ConversationBranchesViewModel(gateway, projectId, group, branchId);
        branches.ApplyProject(branchId, 1);
        Phase1MainWindowFixture.PumpTask(branches.EnsureListAsync());
        group.SetBranches(branches);

        static string ToolHash(Guid pid, Guid mid, Guid bid, Guid cid, string sess, string itemId) =>
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                string.Join('\0', pid.ToString("N"), mid.ToString("N"), bid.ToString("N"), cid.ToString("N"), sess, "tool", itemId))));

        var hashCmdStarted = now.AddSeconds(10);
        var uniqEditStarted = now.AddSeconds(15);
        var planUpdated = now.AddSeconds(20);
        var thoughtStarted = now.AddSeconds(12);
        const string secretThought = "内部思考正文绝不能泄漏到聚合摘要";
        var hashActivityId = ToolHash(projectId, aliceMem, branchId, aliceConn, "sess-main", "work-cmd-hash");

        var aliceOwner = new WorkOwner(aliceId, alice.Name, alice.Initial, alice.StartColor, alice.EndColor, null, true);
        var bobOwner = new WorkOwner(bobId, bob.Name, bob.Initial, bob.StartColor, bob.EndColor, null, true);
        group.Work.Apply(new ReceiverWorkListView
        {
            ProjectId = projectId,
            Items =
            [
                new ReceiverWorkView
                {
                    AgentId = aliceId, AgentName = alice.Name, MembershipId = aliceMem, BranchId = branchId,
                    SessionKey = "sess-main", Revision = 2, ReceivedAt = now.AddSeconds(25), Current = true,
                    Snapshot = new ReceiverWorkSnapshot
                    {
                        UpdatedAt = now.AddSeconds(25), PlanUpdatedAt = planUpdated, Files = [],
                        Plan =
                        [
                            new ReceiverWorkPlanEntry { Id = "p1", Text = "读取轨迹模板结构", Status = ReceiverWorkPlanStatuses.Completed },
                            new ReceiverWorkPlanEntry { Id = "p2", Text = "补全轨迹行短说明与回退", Status = ReceiverWorkPlanStatuses.InProgress }
                        ],
                        Steps =
                        [
                            new ReceiverWorkStep
                            {
                                PlanEntryId = "p2",
                                Items =
                                [
                                    new ReceiverWorkItem { Id = "work-cmd-hash", Kind = ReceiverWorkItemKinds.Command, Status = ReceiverWorkItemStatuses.Completed, StartedAt = hashCmdStarted, EndedAt = hashCmdStarted.AddMilliseconds(850), DurationMs = 850, Command = "dotnet test --filter TimelineActivities" },
                                    new ReceiverWorkItem { Id = "work-thought", Kind = ReceiverWorkItemKinds.Thought, Status = ReceiverWorkItemStatuses.Running, StartedAt = thoughtStarted, Title = "Model thinking", Text = secretThought },
                                    new ReceiverWorkItem { Id = "work-edit-uniq", Kind = ReceiverWorkItemKinds.Edit, Status = ReceiverWorkItemStatuses.Completed, StartedAt = uniqEditStarted, EndedAt = uniqEditStarted.AddMilliseconds(420), DurationMs = 420, Title = "修改 ChatListView.xaml" }
                                ]
                            }
                        ]
                    }
                },
                new ReceiverWorkView
                {
                    AgentId = bobId, AgentName = bob.Name, MembershipId = bobMem, BranchId = otherBranchId,
                    SessionKey = "sess-bob", Revision = 1, ReceivedAt = now.AddSeconds(30), Current = true,
                    Snapshot = new ReceiverWorkSnapshot
                    {
                        UpdatedAt = now.AddSeconds(30), Files = [], Plan = [], Steps = [],
                        UnplannedActivity = new ReceiverWorkActivity
                        {
                            Items = [new ReceiverWorkItem { Id = "other-branch-cmd", Kind = ReceiverWorkItemKinds.Command, Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddSeconds(40), DurationMs = 1500, Command = "跨分支命令绝不能串用" }]
                        }
                    }
                }
            ]
        }, new Dictionary<Guid, WorkOwner> { [aliceId] = aliceOwner, [bobId] = bobOwner });

        var attachOnly = new MessageItemViewModel(null, "", now.AddSeconds(5))
        {
            MessageId = Guid.NewGuid(),
            Attachments =
            [
                new MessageAttachmentViewModel("image", "preview.png", "image/png", 1024, 320, 200, null, null),
                new MessageAttachmentViewModel("file", "report.log", "text/plain", 512, null, null, null, null)
            ]
        };
        var codeOnly = new MessageItemViewModel(null, "", now.AddSeconds(8))
        {
            MessageId = Guid.NewGuid(),
            CodeBlock = "var a = 1;\nvar b = 2;\nreturn a + b;"
        };
        var aliceReply = new MessageItemViewModel(alice, "已完成同分支快照匹配并补充旧记录回退。", now.AddSeconds(18))
        {
            MessageId = Guid.NewGuid(),
            ReplyToMessageId = attachOnly.MessageId,
            ReplyToText = "回复 Exia：1 张图片 · 1 个文件"
        };
        group.AppendTimeline(attachOnly, attachOnly.CreatedAt);
        group.AppendTimeline(codeOnly, codeOnly.CreatedAt);
        group.AppendTimeline(aliceReply, aliceReply.CreatedAt);

        using var feed = new TimelineActivitiesViewModel(gateway, projectId, () => branchId);
        feed.ApplyPage(new TimelineActivityPage(projectId, branchId,
        [
            new TimelineActivityView
            {
                Sequence = 1, ActivityId = hashActivityId, AgentId = aliceId, MembershipId = aliceMem, BranchId = branchId,
                SessionKey = "sess-main", Kind = "tool", Subtype = "command", Summary = null,
                Status = ReceiverWorkItemStatuses.Completed, StartedAt = hashCmdStarted, EndedAt = hashCmdStarted.AddMilliseconds(850),
                ObservedAt = hashCmdStarted.AddMilliseconds(850), DurationMs = 850, TimeSource = "receiver_observed"
            },
            new TimelineActivityView
            {
                Sequence = 2, ActivityId = "non-hash-edit-id", AgentId = aliceId, MembershipId = aliceMem, BranchId = branchId,
                SessionKey = "sess-main", Kind = "tool", Subtype = "edit", Summary = null,
                Status = ReceiverWorkItemStatuses.Completed, StartedAt = uniqEditStarted, EndedAt = uniqEditStarted.AddMilliseconds(420),
                ObservedAt = uniqEditStarted.AddMilliseconds(420), DurationMs = 420, TimeSource = "receiver_observed"
            },
            new TimelineActivityView
            {
                Sequence = 3, ActivityId = "plan-hydrated", AgentId = aliceId, MembershipId = aliceMem, BranchId = branchId,
                SessionKey = "sess-main", Kind = "plan", Subtype = "adjustment", Summary = null,
                Status = "observed", StartedAt = planUpdated, ObservedAt = planUpdated,
                PlanUpdatedAt = planUpdated, StepsTotal = 2, StepsCompleted = 1, StepsInProgress = 1, TimeSource = "receiver_observed"
            },
            new TimelineActivityView
            {
                Sequence = 4, ActivityId = "plan-legacy", AgentId = aliceId, MembershipId = aliceMem, BranchId = branchId,
                SessionKey = "sess-old", Kind = "plan", Subtype = "adjustment", Summary = null,
                Status = "observed", StartedAt = now.AddSeconds(28), ObservedAt = now.AddSeconds(28),
                StepsTotal = 4, StepsCompleted = 2, StepsInProgress = 0, TimeSource = "hub_observed"
            },
            new TimelineActivityView
            {
                Sequence = 5, ActivityId = "plan-cleared", AgentId = aliceId, MembershipId = aliceMem, BranchId = branchId,
                SessionKey = "sess-old", Kind = "plan", Subtype = "cleared", Summary = null,
                Status = "observed", StartedAt = now.AddSeconds(32), ObservedAt = now.AddSeconds(32),
                StepsTotal = 0, StepsCompleted = 0, StepsInProgress = 0, TimeSource = "hub_observed"
            },
            new TimelineActivityView
            {
                Sequence = 6, ActivityId = "bob-cross-branch-cmd", AgentId = bobId, MembershipId = bobMem, BranchId = branchId,
                SessionKey = "sess-bob", Kind = "tool", Subtype = "command", Summary = null,
                Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddSeconds(40), EndedAt = now.AddSeconds(41).AddMilliseconds(500),
                ObservedAt = now.AddSeconds(41).AddMilliseconds(500), DurationMs = 1500, TimeSource = "receiver_observed"
            },
            new TimelineActivityView
            {
                Sequence = 7, ActivityId = "bob-hist-cmd", AgentId = bobId, MembershipId = bobMem, BranchId = branchId,
                SessionKey = "sess-bob-old", Kind = "tool", Subtype = "command", Summary = null,
                Status = ReceiverWorkItemStatuses.Failed, StartedAt = now.AddSeconds(44), EndedAt = now.AddSeconds(46).AddMilliseconds(400),
                ObservedAt = now.AddSeconds(46).AddMilliseconds(400), DurationMs = 2400, TimeSource = "receiver_observed"
            },
            new TimelineActivityView
            {
                Sequence = 8, ActivityId = "bob-hist-skill", AgentId = bobId, MembershipId = bobMem, BranchId = branchId,
                SessionKey = "sess-bob-old", Kind = "tool", Subtype = "skill", Summary = "Skill",
                Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddSeconds(48), EndedAt = now.AddSeconds(49),
                ObservedAt = now.AddSeconds(49), DurationMs = 1000, TimeSource = "receiver_observed"
            }
        ], HasMore: false, LatestSequence: 8));
        group.SetTimelineActivities(feed);

        var chatView = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(chatView, 1100, 860);
        try
        {
            chatView.SetListMode(true);
            Drain();
            var listSurface = (ChatListView)chatView.FindName("ListSurface");
            var rows = (ListBox)listSurface.FindName("Rows");
            listSurface.Filter!.ShowThoughts = true;
            Drain();

            var hashRow = feed.Items.Single(r => r.View.ActivityId == hashActivityId);
            var uniqRow = feed.Items.Single(r => r.View.ActivityId == "non-hash-edit-id");
            var bobCrossRow = feed.Items.Single(r => r.View.ActivityId == "bob-cross-branch-cmd");
            var bobFailRow = feed.Items.Single(r => r.View.ActivityId == "bob-hist-cmd");
            var bobSkillRow = feed.Items.Single(r => r.View.ActivityId == "bob-hist-skill");
            Assert(hashRow.HasExplicitSummary && hashRow.Preview == "dotnet test --filter TimelineActivities",
                $"SHA-256 snapshot match failed: preview='{hashRow.Preview}'");
            Assert(uniqRow.HasExplicitSummary && uniqRow.Preview == "修改 ChatListView.xaml",
                $"unique same-branch snapshot match failed: preview='{uniqRow.Preview}'");
            Assert(!bobCrossRow.HasExplicitSummary && !bobCrossRow.Preview!.Contains("跨分支", StringComparison.Ordinal)
                && bobCrossRow.Preview == "命令 · 已完成 · 1.5s",
                $"cross-branch snapshot leaked or fallback wrong: preview='{bobCrossRow.Preview}'");
            Assert(!bobFailRow.HasExplicitSummary && bobFailRow.Preview == "命令 · 失败 · 2.4s",
                $"historical failed command fallback wrong: preview='{bobFailRow.Preview}'");
            Assert(!bobSkillRow.HasExplicitSummary && bobSkillRow.Preview == "Skill · 已完成 · 1.0s",
                $"historical Skill fallback wrong: preview='{bobSkillRow.Preview}'");

            var hydratedPlan = feed.Items.Single(r => r.View.ActivityId == "plan-hydrated");
            var legacyPlan = feed.Items.Single(r => r.View.ActivityId == "plan-legacy");
            var clearedPlan = feed.Items.Single(r => r.View.ActivityId == "plan-cleared");
            Assert(hydratedPlan.PlanEntries?.Count == 2 && hydratedPlan.Preview == "补全轨迹行短说明与回退",
                $"plan did not hydrate step summary eagerly: count={hydratedPlan.PlanEntries?.Count}, preview='{hydratedPlan.Preview}'");
            Assert(legacyPlan.Preview == $"计划调整 · {Loc.F("Work.0159", 2, 4)} · 已观察" && legacyPlan.DetailSummary == legacyPlan.Preview,
                $"legacy plan fallback mismatch: preview='{legacyPlan.Preview}'");
            Assert(clearedPlan.Preview == "计划清空 · 已观察" && clearedPlan.DetailSummary == clearedPlan.Preview,
                $"cleared plan fallback mismatch: preview='{clearedPlan.Preview}'");

            rows.ScrollIntoView(hydratedPlan);
            rows.UpdateLayout();
            Drain();
            var hydratedPlanContainer = (FrameworkElement)rows.ItemContainerGenerator.ContainerFromItem(hydratedPlan);
            Assert(Descendants<TextBlock>(hydratedPlanContainer).Any(t => t.Name == "PlanPreview" && t.IsVisible && t.Text == "补全轨迹行短说明与回退")
                && Descendants<System.Windows.Shapes.Rectangle>(hydratedPlanContainer).Any(r => r.Name == "PlanLine" && r.IsVisible && r.ActualWidth > 12),
                "hydrated plan row did not show both PlanPreview and PlanLine");

            rows.ScrollIntoView(attachOnly);
            rows.UpdateLayout();
            Drain();
            var attachContainer = (FrameworkElement)rows.ItemContainerGenerator.ContainerFromItem(attachOnly);
            var attachBodyPreview = Descendants<TextBlock>(attachContainer).Single(t => t.Name == "BodyPreview");
            var attachMeta = Descendants<TextBlock>(attachContainer).Single(t => t.Name == "AttachmentMeta");
            Assert(attachBodyPreview.IsVisible && attachBodyPreview.Text == "1 张图片 · 1 个文件" && !attachMeta.IsVisible,
                $"attachment-only message row mismatch: preview='{attachBodyPreview.Text}', metaVisible={attachMeta.IsVisible}");
            Assert(codeOnly.ListPreviewLine == "代码片段（3 行）", $"code-only preview mismatch: '{codeOnly.ListPreviewLine}'");

            var aliceGroup = listSurface.VisibleRows.OfType<ChatListActivityGroupViewModel>().Single(g => g.Items.Contains(aliceReply));
            var bobGroup = listSurface.VisibleRows.OfType<ChatListActivityGroupViewModel>().Single(g => g.Items.Contains(bobSkillRow));
            Assert(aliceGroup.HasSummaryPreview && aliceGroup.SummaryPreview == aliceReply.ListPreviewLine
                && !aliceGroup.SummaryPreview!.Contains(secretThought, StringComparison.Ordinal)
                && !aliceGroup.PreviewTip.Contains(secretThought, StringComparison.Ordinal)
                && !aliceGroup.AccessibleText.Contains(secretThought, StringComparison.Ordinal),
                $"Alice group summary missing or leaked thought: summary='{aliceGroup.SummaryPreview}'");
            Assert(bobGroup.HasSummaryPreview && bobGroup.SummaryPreview == "失败 · 4.9s",
                $"Bob fallback group summary mismatch: summary='{bobGroup.SummaryPreview}'");

            rows.ScrollIntoView(aliceGroup);
            rows.UpdateLayout();
            Drain();
            var aliceGroupContainer = (FrameworkElement)rows.ItemContainerGenerator.ContainerFromItem(aliceGroup);
            var aliceGroupSummary = Descendants<TextBlock>(aliceGroupContainer).Single(t => t.Name == "GroupSummary");
            Assert(aliceGroupSummary.IsVisible && aliceGroupSummary.Text == aliceReply.ListPreviewLine,
                "GroupSummary was not visible on wide aggregated group");

            Phase1MainWindowFixture.SaveElement(window, output, "timeline-descriptions-wide.png");

            aliceGroup.IsExpanded = true;
            aliceReply.IsListExpanded = true;
            bobGroup.IsExpanded = true;
            Drain();
            rows.ScrollIntoView(aliceGroup);
            rows.UpdateLayout();
            Drain();
            var aliceReplyHeader = Descendants<Button>(aliceGroupContainer).Single(b => b.Name == "RowButton" && ReferenceEquals(b.DataContext, aliceReply));
            var expandedReplyPreview = Descendants<TextBlock>(aliceReplyHeader).Single(t => t.Name == "BodyPreview");
            Assert(expandedReplyPreview.IsVisible && expandedReplyPreview.Text == aliceReply.ListPreviewLine,
                "expanding a message row inside an aggregated group hid BodyPreview and left the header blank");
            Phase1MainWindowFixture.SaveElement(window, output, "timeline-descriptions-expanded.png");

            alice.ApplyThoughtPreference(confirmed: false, hiding: false);
            Drain();
            Assert(!listSurface.VisibleRows.SelectMany(r => r is ChatListActivityGroupViewModel g ? g.Items : [r]).OfType<ChatListThoughtRowViewModel>().Any(),
                "disabling friend show_thoughts did not remove thought rows from trajectory");
            var aliceGroupAfterOff = listSurface.VisibleRows.OfType<ChatListActivityGroupViewModel>().Single(g => g.Items.Contains(aliceReply));
            Assert(aliceGroupAfterOff.SummaryPreview == aliceReply.ListPreviewLine && hashRow.Preview == "dotnet test --filter TimelineActivities",
                "toggling friend show_thoughts disturbed non-thought descriptions");

            window.Width = 480;
            Drain();
            rows.ScrollIntoView(hydratedPlan);
            rows.UpdateLayout();
            Drain();
            var narrowPlanContainer = (FrameworkElement)rows.ItemContainerGenerator.ContainerFromItem(hydratedPlan);
            Assert(Descendants<System.Windows.Shapes.Rectangle>(narrowPlanContainer).Any(r => r.Name == "PlanLine" && r.IsVisible && r.ActualWidth > 12),
                "narrow 480 DIP plan row clipped PlanLine");

            var prevLang = AppLocalization.Current.Choice;
            try
            {
                AppLocalization.Current.Apply(LanguageChoice.EnUs);
                Drain();
                Assert(bobFailRow.Preview == "Command · Failed · 2.4s" && bobSkillRow.Preview == "Skill · Completed · 1.0s"
                    && codeOnly.ListPreviewLine == "Code snippet (3 lines)",
                    $"en-US trajectory description fallback mismatch: cmd='{bobFailRow.Preview}', skill='{bobSkillRow.Preview}', code='{codeOnly.ListPreviewLine}'");
            }
            finally
            {
                AppLocalization.Current.Apply(prevLang);
                Drain();
            }
        }
        finally { window.Close(); Drain(); }

        CheckTrajectorySummaryIndexPerfAndUniqueness();
    }

    private static void CheckTrajectorySummaryIndexPerfAndUniqueness()
    {
        var hydrate = typeof(ChatListView).GetMethod(
            "HydrateActivityDescriptions",
            BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("ChatListView.HydrateActivityDescriptions not found");

        static string ToolHash(Guid pid, Guid mid, Guid bid, Guid cid, string sess, string itemId) =>
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                string.Join('\0', pid.ToString("N"), mid.ToString("N"), bid.ToString("N"), cid.ToString("N"), sess, "tool", itemId))));

        static (double MedianMs, double MedianKiB) MeasureScale(MethodInfo hydrateMethod, int itemsPerStep)
        {
            const int stepCount = 3;
            var totalItems = stepCount * itemsPerStep;
            var now = DateTimeOffset.UtcNow.AddMinutes(-20);
            var projectId = Guid.NewGuid();
            var branchId = Guid.NewGuid();
            var otherBranchId = Guid.NewGuid();
            var agentId = Guid.NewGuid();
            var membershipId = Guid.NewGuid();
            var connectorId = Guid.NewGuid();

            var member = new MemberViewModel("前端 · 灵雀", "frontend", Color.FromRgb(0xC0, 0x73, 0x8A), Color.FromRgb(0xA6, 0x5B, 0x72), Presence.Working, "", [])
            {
                AgentId = agentId,
                MembershipId = membershipId,
                ParticipationConnectorId = connectorId
            };
            var group = new GroupViewModel("轨迹摘要性能与唯一性验证", "合成数据", [Colors.SeaGreen], [member], new Channel())
            {
                ProjectId = projectId
            };

            var gateway = new ServiceGateway(
                ContextMenuServiceProxy.Make<IQueryService>((m, _) => m.Name == nameof(IQueryService.GetConversationBranchesAsync)
                    ? Task.FromResult(new ConversationBranchesView
                    {
                        ProjectId = projectId, ActiveBranchId = branchId, BranchRevision = 1,
                        Branches = [new ConversationBranchView { BranchId = branchId, ProjectId = projectId, Ordinal = 1, Title = "主线", IsActive = true, MessageCount = 1, CreatedAt = now, LastActiveAt = now, Version = 1 }]
                    })
                    : throw new NotSupportedException(m.Name)),
                ContextMenuServiceProxy.Make<ICommandService>((m, _) => throw new NotSupportedException(m.Name)),
                ContextMenuServiceProxy.Make<IAdminService>((m, _) => throw new NotSupportedException(m.Name)),
                ContextMenuServiceProxy.Make<IEventStreamService>((m, _) => throw new NotSupportedException(m.Name)),
                entries: new MetaEntriesView { Http = true, Mcp = true, A2a = true, EventStream = true, ConversationBranches = true });

            using var branches = new ConversationBranchesViewModel(gateway, projectId, group, branchId);
            branches.ApplyProject(branchId, 1);
            Phase1MainWindowFixture.PumpTask(branches.EnsureListAsync());
            group.SetBranches(branches);

            var planEntries = new List<ReceiverWorkPlanEntry>(stepCount);
            var steps = new List<ReceiverWorkStep>(stepCount);
            var timelineViews = new List<TimelineActivityView>(totalItems + 6);
            var expectedHashSummaries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var expectedFallbackSummaries = new Dictionary<string, string>(StringComparer.Ordinal);
            var unmatchedIds = new HashSet<string>(StringComparer.Ordinal);

            var seq = 1L;
            var collidingStart = now.AddSeconds(1);
            var thoughtCollideStart = now.AddSeconds(2);
            const string hiddenThoughtText = "内部推理文本不得泄漏至轨迹摘要";

            for (var s = 0; s < stepCount; s++)
            {
                var stepId = $"step-{s + 1}";
                planEntries.Add(new ReceiverWorkPlanEntry { Id = stepId, Text = $"阶段 {s + 1}", Status = ReceiverWorkPlanStatuses.InProgress });
                var workItems = new List<ReceiverWorkItem>(itemsPerStep + 4);
                for (var j = 0; j < itemsPerStep; j++)
                {
                    var idx = s * itemsPerStep + j;
                    var itemId = $"work-item-{idx}";
                    var started = now.AddSeconds(10 + idx);
                    var durationMs = 300 + (idx % 17) * 50;
                    var isCmd = idx % 2 == 0;
                    var summary = isCmd ? $"dotnet test --case {idx}" : $"读取文件 Module{idx}.cs";
                    workItems.Add(new ReceiverWorkItem
                    {
                        Id = itemId,
                        Kind = isCmd ? ReceiverWorkItemKinds.Command : ReceiverWorkItemKinds.Tool,
                        Status = ReceiverWorkItemStatuses.Completed,
                        StartedAt = started,
                        EndedAt = started.AddMilliseconds(durationMs),
                        DurationMs = durationMs,
                        Command = isCmd ? summary : null,
                        Title = isCmd ? null : summary
                    });

                    var mod = idx % 4;
                    if (mod < 2)
                    {
                        // Exact SHA-256 hash match
                        var hashId = ToolHash(projectId, membershipId, branchId, connectorId, "sess-perf", itemId);
                        timelineViews.Add(new TimelineActivityView
                        {
                            Sequence = seq++, ActivityId = hashId, AgentId = agentId, MembershipId = membershipId, BranchId = branchId,
                            SessionKey = "sess-perf", Kind = "tool", Subtype = isCmd ? "command" : "read", Summary = null,
                            Status = ReceiverWorkItemStatuses.Completed, StartedAt = started, EndedAt = started.AddMilliseconds(durationMs),
                            ObservedAt = started.AddMilliseconds(durationMs), DurationMs = durationMs, TimeSource = "receiver_observed"
                        });
                        expectedHashSummaries[hashId] = summary;
                    }
                    else if (mod == 2)
                    {
                        // Unique same-branch fallback match (non-hash ActivityId)
                        var actId = $"fallback-{idx}";
                        timelineViews.Add(new TimelineActivityView
                        {
                            Sequence = seq++, ActivityId = actId, AgentId = agentId, MembershipId = membershipId, BranchId = branchId,
                            SessionKey = "sess-perf", Kind = "tool", Subtype = isCmd ? "command" : "read", Summary = null,
                            Status = ReceiverWorkItemStatuses.Completed, StartedAt = started, EndedAt = started.AddMilliseconds(durationMs),
                            ObservedAt = started.AddMilliseconds(durationMs), DurationMs = durationMs, TimeSource = "receiver_observed"
                        });
                        expectedFallbackSummaries[actId] = summary;
                    }
                    else
                    {
                        // Unmatched historical row with 64-char hash (forces full hash lookup + fallback lookup miss)
                        var missId = ToolHash(projectId, membershipId, branchId, connectorId, "sess-perf", $"old-gone-{idx}");
                        timelineViews.Add(new TimelineActivityView
                        {
                            Sequence = seq++, ActivityId = missId, AgentId = agentId, MembershipId = membershipId, BranchId = branchId,
                            SessionKey = "sess-perf", Kind = "tool", Subtype = isCmd ? "command" : "read", Summary = null,
                            Status = ReceiverWorkItemStatuses.Completed, StartedAt = started.AddHours(-2), EndedAt = started.AddHours(-2).AddMilliseconds(durationMs),
                            ObservedAt = started.AddHours(-2).AddMilliseconds(durationMs), DurationMs = durationMs, TimeSource = "receiver_observed"
                        });
                        unmatchedIds.Add(missId);
                    }
                }

                if (s == 0)
                {
                    // Ambiguous pair (same StartedAt, Kind, DurationMs): hash disambiguates #1, non-hash MUST NOT guess!
                    workItems.Add(new ReceiverWorkItem { Id = "ambig-1", Kind = ReceiverWorkItemKinds.Command, Status = ReceiverWorkItemStatuses.Completed, StartedAt = collidingStart, EndedAt = collidingStart.AddMilliseconds(700), DurationMs = 700, Command = "git status --short" });
                    workItems.Add(new ReceiverWorkItem { Id = "ambig-2", Kind = ReceiverWorkItemKinds.Command, Status = ReceiverWorkItemStatuses.Completed, StartedAt = collidingStart, EndedAt = collidingStart.AddMilliseconds(700), DurationMs = 700, Command = "git diff --stat" });
                    // Thought item at exact same StartedAt as a single real command: thought MUST be ignored so real command stays unique!
                    workItems.Add(new ReceiverWorkItem { Id = "thought-collide", Kind = ReceiverWorkItemKinds.Thought, Status = ReceiverWorkItemStatuses.Completed, StartedAt = thoughtCollideStart, EndedAt = thoughtCollideStart.AddMilliseconds(500), DurationMs = 500, Title = "思考标题", Text = hiddenThoughtText });
                    workItems.Add(new ReceiverWorkItem { Id = "cmd-with-thought", Kind = ReceiverWorkItemKinds.Command, Status = ReceiverWorkItemStatuses.Completed, StartedAt = thoughtCollideStart, EndedAt = thoughtCollideStart.AddMilliseconds(500), DurationMs = 500, Command = "dotnet build -c Release" });
                }

                steps.Add(new ReceiverWorkStep { PlanEntryId = stepId, Items = workItems });
            }

            var ambigHashId = ToolHash(projectId, membershipId, branchId, connectorId, "sess-perf", "ambig-1");
            var thoughtHashId = ToolHash(projectId, membershipId, branchId, connectorId, "sess-perf", "thought-collide");
            timelineViews.Add(new TimelineActivityView
            {
                Sequence = seq++, ActivityId = ambigHashId, AgentId = agentId, MembershipId = membershipId, BranchId = branchId,
                SessionKey = "sess-perf", Kind = "tool", Subtype = "command", Summary = null,
                Status = ReceiverWorkItemStatuses.Completed, StartedAt = collidingStart, EndedAt = collidingStart.AddMilliseconds(700),
                ObservedAt = collidingStart.AddMilliseconds(700), DurationMs = 700, TimeSource = "receiver_observed"
            });
            timelineViews.Add(new TimelineActivityView
            {
                Sequence = seq++, ActivityId = "ambig-non-hash", AgentId = agentId, MembershipId = membershipId, BranchId = branchId,
                SessionKey = "sess-perf", Kind = "tool", Subtype = "command", Summary = null,
                Status = ReceiverWorkItemStatuses.Completed, StartedAt = collidingStart, EndedAt = collidingStart.AddMilliseconds(700),
                ObservedAt = collidingStart.AddMilliseconds(700), DurationMs = 700, TimeSource = "receiver_observed"
            });
            timelineViews.Add(new TimelineActivityView
            {
                Sequence = seq++, ActivityId = "cmd-beside-thought", AgentId = agentId, MembershipId = membershipId, BranchId = branchId,
                SessionKey = "sess-perf", Kind = "tool", Subtype = "command", Summary = null,
                Status = ReceiverWorkItemStatuses.Completed, StartedAt = thoughtCollideStart, EndedAt = thoughtCollideStart.AddMilliseconds(500),
                ObservedAt = thoughtCollideStart.AddMilliseconds(500), DurationMs = 500, TimeSource = "receiver_observed"
            });
            timelineViews.Add(new TimelineActivityView
            {
                Sequence = seq++, ActivityId = thoughtHashId, AgentId = agentId, MembershipId = membershipId, BranchId = branchId,
                SessionKey = "sess-perf", Kind = "tool", Subtype = "tool", Summary = null,
                Status = ReceiverWorkItemStatuses.Completed, StartedAt = thoughtCollideStart, EndedAt = thoughtCollideStart.AddMilliseconds(500),
                ObservedAt = thoughtCollideStart.AddMilliseconds(500), DurationMs = 500, TimeSource = "receiver_observed"
            });

            var owner = new WorkOwner(agentId, member.Name, member.Initial, member.StartColor, member.EndColor, null, true);
            group.Work.Apply(new ReceiverWorkListView
            {
                ProjectId = projectId,
                Items =
                [
                    new ReceiverWorkView
                    {
                        AgentId = agentId, AgentName = member.Name, MembershipId = membershipId, BranchId = branchId,
                        SessionKey = "sess-perf", Revision = 1, ReceivedAt = now.AddMinutes(5), Current = true,
                        Snapshot = new ReceiverWorkSnapshot { UpdatedAt = now.AddMinutes(5), Files = [], Plan = planEntries, Steps = steps }
                    },
                    new ReceiverWorkView
                    {
                        AgentId = agentId, AgentName = member.Name, MembershipId = membershipId, BranchId = otherBranchId,
                        SessionKey = "sess-perf", Revision = 1, ReceivedAt = now.AddMinutes(5), Current = true,
                        Snapshot = new ReceiverWorkSnapshot
                        {
                            UpdatedAt = now.AddMinutes(5), Files = [], Plan = [], Steps = [],
                            UnplannedActivity = new ReceiverWorkActivity
                            {
                                Items = [new ReceiverWorkItem { Id = "old-gone-3", Kind = ReceiverWorkItemKinds.Command, Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddSeconds(13).AddHours(-2), DurationMs = 450, Command = "他分支不可串用" }]
                            }
                        }
                    }
                ]
            }, new Dictionary<Guid, WorkOwner> { [agentId] = owner });

            using var feed = new TimelineActivitiesViewModel(gateway, projectId, () => branchId);
            feed.ApplyPage(new TimelineActivityPage(projectId, branchId, timelineViews, HasMore: false, LatestSequence: seq - 1));
            foreach (var row in feed.Items) row.Owner = member;

            var callArgs = new object[] { group, feed };
            // Warm up JIT + steady-state paths
            for (var w = 0; w < 3; w++) hydrateMethod.Invoke(null, callArgs);

            const int iterations = 21;
            var elapsedMs = new double[iterations];
            var allocatedBytes = new long[iterations];
            for (var iter = 0; iter < iterations; iter++)
            {
                var allocBefore = GC.GetAllocatedBytesForCurrentThread();
                var sw = Stopwatch.StartNew();
                hydrateMethod.Invoke(null, callArgs);
                sw.Stop();
                allocatedBytes[iter] = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
                elapsedMs[iter] = sw.Elapsed.TotalMilliseconds;
            }

            Array.Sort(elapsedMs);
            Array.Sort(allocatedBytes);
            var medianMs = elapsedMs[iterations / 2];
            var medianKiB = allocatedBytes[iterations / 2] / 1024.0;

            // Semantic correctness checks
            var byId = feed.Items.ToDictionary(r => r.View.ActivityId, StringComparer.OrdinalIgnoreCase);
            foreach (var (id, expected) in expectedHashSummaries)
                Assert(byId[id].HasExplicitSummary && byId[id].Preview == expected, $"indexed SHA-256 summary mismatch for {id}: '{byId[id].Preview}'");
            foreach (var (id, expected) in expectedFallbackSummaries)
                Assert(byId[id].HasExplicitSummary && byId[id].Preview == expected, $"indexed unique fallback mismatch for {id}: '{byId[id].Preview}'");
            foreach (var id in unmatchedIds)
                Assert(!byId[id].HasExplicitSummary && !byId[id].Preview!.Contains("他分支", StringComparison.Ordinal),
                    $"unmatched historical row wrongly hydrated: '{byId[id].Preview}'");

            Assert(byId[ambigHashId].HasExplicitSummary && byId[ambigHashId].Preview == "git status --short",
                $"SHA-256 did not disambiguate colliding timestamp: '{byId[ambigHashId].Preview}'");
            Assert(!byId["ambig-non-hash"].HasExplicitSummary && byId["ambig-non-hash"].Preview == "命令 · 已完成 · 700ms",
                $"ambiguous non-hash fallback wrongly guessed: '{byId["ambig-non-hash"].Preview}'");
            Assert(byId["cmd-beside-thought"].HasExplicitSummary && byId["cmd-beside-thought"].Preview == "dotnet build -c Release",
                $"thought item interfered with unique fallback match: '{byId["cmd-beside-thought"].Preview}'");
            Assert(!byId[thoughtHashId].HasExplicitSummary && !byId[thoughtHashId].Preview!.Contains(hiddenThoughtText, StringComparison.Ordinal)
                && !byId[thoughtHashId].Preview!.Contains("思考标题", StringComparison.Ordinal),
                $"thought item leaked through SHA-256 match: '{byId[thoughtHashId].Preview}'");

            return (medianMs, medianKiB);
        }

        var (ms240, kib240) = MeasureScale(hydrate, itemsPerStep: 80);
        var (ms480, kib480) = MeasureScale(hydrate, itemsPerStep: 160);
        Console.WriteLine($"[Perf] HydrateActivityDescriptions 240x240: median {ms240:F3} ms, {kib240:F1} KiB | 480x480: median {ms480:F3} ms, {kib480:F1} KiB");
        Assert(ms240 < 20.0 && kib240 < 1024.0,
            $"240x240 HydrateActivityDescriptions regression: median {ms240:F3} ms, {kib240:F1} KiB");
        Assert(ms480 < 40.0 && kib480 < 2048.0,
            $"480x480 HydrateActivityDescriptions regression: median {ms480:F3} ms, {kib480:F1} KiB");
    }

    private static void CheckThreadCollapseExpandAndFriendReplies(string? output)
    {
        var now = DateTimeOffset.Now.AddMinutes(-15);
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var aliceId = Guid.NewGuid();
        var aliceMem = Guid.NewGuid();
        var bobId = Guid.NewGuid();
        var bobMem = Guid.NewGuid();

        var alice = new MemberViewModel("前端 · 灵雀", "frontend", Color.FromRgb(0xC0, 0x73, 0x8A), Color.FromRgb(0xA6, 0x5B, 0x72), Presence.Idle, "", [])
        { AgentId = aliceId, MembershipId = aliceMem };
        var bob = new MemberViewModel("后端 · 石磐", "backend", Color.FromRgb(0x3B, 0x82, 0xF6), Color.FromRgb(0x25, 0x63, 0xEB), Presence.Idle, "", [])
        { AgentId = bobId, MembershipId = bobMem };

        var group = new GroupViewModel("话题收起与展开验证", "合成数据", [Colors.SeaGreen], [alice, bob], new Channel());
        group.SetUserCallName("Exia");

        var rootId = Guid.NewGuid();
        var root = new MessageItemViewModel(null, "@前端 · 灵雀 @后端 · 石磐 核对展开话题时的本人与多位好友回复顺序。", now)
        { MessageId = rootId };
        group.AppendTimeline(root, root.CreatedAt);

        // Older page replies (loaded via HistoryEdgeViewModel inside the expanded thread)
        var r0UserId = Guid.NewGuid();
        var r0User = new MessageItemViewModel(null, "更早历史 1：先记录第一轮背景说明。", now.AddMinutes(1))
        { MessageId = r0UserId, ParentMessageId = rootId, ReplyToMessageId = rootId, ReplyToText = "回复 Exia：核对展开话题时的本人与多位好友回复顺序。", SupportsReply = false };
        var r0BobId = Guid.NewGuid();
        var r0Bob = new MessageItemViewModel(bob, "更早历史 2：后端已同步更早分页上下文。", now.AddMinutes(2))
        { MessageId = r0BobId, ParentMessageId = rootId, ReplyToMessageId = r0UserId, ReplyToText = "回复 Exia：更早历史 1：先记录第一轮背景说明。", SupportsReply = false, AuthorConnectorName = "Claude · synthetic" };

        // Current page replies: Alice -> Bob (replying to Alice!) -> Exia (replying to Bob!) -> Alice (replying to Exia!)
        var r1AliceId = Guid.NewGuid();
        var r1Alice = new MessageItemViewModel(alice, "好友 A 回复主楼：已定位 ChatStreamProjection 里的收起预览与好友回复抑制。", now.AddMinutes(3))
        { MessageId = r1AliceId, ParentMessageId = rootId, ReplyToMessageId = rootId, ReplyToText = "回复 Exia：核对展开话题时的本人与多位好友回复顺序。", SupportsReply = false, AuthorConnectorName = "Codex · synthetic" };
        var r2BobId = Guid.NewGuid();
        var r2Bob = new MessageItemViewModel(bob, "好友 B 回复好友 A：确认活动气泡承载的好友回复需要在展开话题中原位显示一次。", now.AddMinutes(4))
        { MessageId = r2BobId, ParentMessageId = rootId, ReplyToMessageId = r1AliceId, ReplyToText = "回复 前端 · 灵雀：好友 A 回复主楼：已定位 ChatStreamProjection…", SupportsReply = false, AuthorConnectorName = "Claude · synthetic" };
        var r3UserId = Guid.NewGuid();
        var r3User = new MessageItemViewModel(null, "本人回复好友 B：收起时最近两条也要收进去，只留数量和展开入口。", now.AddMinutes(5))
        { MessageId = r3UserId, ParentMessageId = rootId, ReplyToMessageId = r2BobId, ReplyToText = "回复 后端 · 石磐：好友 B 回复好友 A：确认活动气泡承载的好友回复…", SupportsReply = false };
        var r4AliceId = Guid.NewGuid();
        var r4Alice = new MessageItemViewModel(alice, "好友 A 补充回复 Exia：已验证历史分页加载与跳转定位。", now.AddMinutes(6))
        { MessageId = r4AliceId, ParentMessageId = rootId, ReplyToMessageId = r3UserId, ReplyToText = "回复 Exia：本人回复好友 B：收起时最近两条也要收进去…", SupportsReply = false, AuthorConnectorName = "Codex · synthetic" };

        var actB0 = ReceiverKeys.ActionId(Guid.NewGuid());
        var actA1 = ReceiverKeys.ActionId(Guid.NewGuid());
        var actB1 = ReceiverKeys.ActionId(Guid.NewGuid());
        var actA2 = ReceiverKeys.ActionId(Guid.NewGuid());
        var actLive = ReceiverKeys.ActionId(Guid.NewGuid());

        group.DefaultTurnAnchorResolver.SetMessageAttribution(null, r0BobId, bobMem, bobId, actB0, r0UserId, r0UserId);
        group.DefaultTurnAnchorResolver.SetMessageAttribution(null, r1AliceId, aliceMem, aliceId, actA1, rootId, rootId);
        group.DefaultTurnAnchorResolver.SetMessageAttribution(null, r2BobId, bobMem, bobId, actB1, r1AliceId, r1AliceId);
        group.DefaultTurnAnchorResolver.SetMessageAttribution(null, r4AliceId, aliceMem, aliceId, actA2, r3UserId, r3UserId);

        static ChatActivitySnapshotView Snap(Guid mem, Guid agent, string action, Guid anchor, long seq, DateTimeOffset at) => new()
        {
            Attribution = new ActivityTurnAttribution(mem, agent, action, Guid.NewGuid(), anchor, anchor),
            Sequence = seq, FirstStartedAt = at.AddSeconds(-8), ObservedAt = at,
            LastOutcome = new ReceiverOutcome { ActionId = action, EventId = Guid.NewGuid(), Outcome = ReceiverOutcomes.Replied, At = at }
        };
        group.DefaultTurnAnchorResolver.ApplySnapshotPage(new ChatActivitySnapshotPage(projectId, Guid.Empty,
        [
            Snap(aliceMem, aliceId, actA1, rootId, 2, r1Alice.CreatedAt),
            Snap(bobMem, bobId, actB1, r1AliceId, 3, r2Bob.CreatedAt),
            Snap(aliceMem, aliceId, actA2, r3UserId, 4, r4Alice.CreatedAt)
        ], HasMore: false, LatestSequence: 4, NextSequence: null));

        var thread = new ThreadViewModel(root, group.Name, new Channel(), _ => []) { IsLoading = false };
        var olderLoaded = false;
        HistoryEdgeViewModel threadEdge = null!;
        threadEdge = new HistoryEdgeViewModel(() =>
        {
            if (olderLoaded) return Task.CompletedTask;
            olderLoaded = true;
            group.DefaultTurnAnchorResolver.ApplySnapshotPage(new ChatActivitySnapshotPage(projectId, Guid.Empty,
                [Snap(bobMem, bobId, actB0, r0UserId, 1, r0Bob.CreatedAt)], HasMore: false, LatestSequence: 4, NextSequence: null));
            thread.Prepend([r0User, r0Bob]);
            threadEdge.HasMore = false;
            threadEdge.HasPaged = true;
            group.RefreshChatStream();
            return Task.CompletedTask;
        }) { HasMore = true };
        thread.Reset(threadEdge, [r1Alice, r2Bob, r3User, r4Alice]);
        group.ThreadOpener = _ => Task.CompletedTask;
        root.InlineThread = thread;
        root.ReplyCount = 6;
        root.IsThreadFolded = true;
        group.RefreshChatStream();

        static Guid? MessageIdOf(ChatItemViewModel item) => item switch
        {
            MessageItemViewModel msg => msg.MessageId,
            FriendActivityBubbleViewModel bubble => bubble.CurrentMessage?.MessageId,
            _ => null
        };

        var host = new LocateTestHost(group, async (id, ct) =>
        {
            await Task.Yield();
            if (id == r0UserId || id == r0BobId)
            {
                if (!olderLoaded) threadEdge.LoadCommand.Execute(null);
            }
            var reply = thread.Replies.OfType<MessageItemViewModel>().FirstOrDefault(m => m.MessageId == id);
            if (reply is not null) return new MessageNavigationTarget(group, reply, thread, root);
            if (id == rootId) return new MessageNavigationTarget(group, root, null, root);
            throw new InvalidOperationException(Loc.T("Conn.0004"));
        });

        var view = new ChatView { DataContext = host };
        var window = Show(view, 920, 820);
        try
        {
            Drain();
            var list = ((ChatHistoryHost)view.FindName("MessageHistory")).ActiveList!;
            var feedback = (TextBlock)view.FindName("ChatLocateFeedback");

            // 1. Collapsed state: ONLY root + FlatThreadBarViewModel ("6 条回复", no recent preview, ZERO replies/bubbles leaked)
            var bar = group.ChatItems.OfType<FlatThreadBarViewModel>().Single();
            var nonDividerItems = group.ChatItems.Where(i => i is not DayDividerViewModel).ToList();
            Assert(root.IsThreadFolded && !bar.HasPreviewSummary && bar.PreviewCount == 0 && bar.CountText == "6 条回复"
                && nonDividerItems.SequenceEqual([root, bar]),
                $"collapsed thread leaked replies or kept recent preview: items=[{string.Join(", ", nonDividerItems.Select(i => i.GetType().Name))}]");
            Phase1MainWindowFixture.SaveElement(window, output, "thread-collapsed.png");

            // 2. Active live reply inside a collapsed thread surfaces right below the bar without leaking completed replies
            var r5LiveId = Guid.NewGuid();
            var r5Live = new MessageItemViewModel(alice, "活跃回复进行中：正在复跑历史分页验证。", now.AddMinutes(7))
            { MessageId = r5LiveId, ParentMessageId = rootId, ReplyToMessageId = r3UserId, SupportsReply = false };
            group.DefaultTurnAnchorResolver.SetMessageAttribution(null, r5LiveId, aliceMem, aliceId, actLive, r3UserId, r3UserId);
            group.DefaultTurnAnchorResolver.SetTurnAttribution(null, aliceMem, aliceId, actLive, r3UserId, r3UserId);
            thread.Append(r5Live);
            alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
                ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = actLive, StartedAt = now.AddMinutes(7) },
                ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            }, true, DateTimeOffset.UtcNow));
            group.RefreshChatStream();
            Drain();
            var liveBubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.ActionId == actLive);
            var activeCollapsedItems = group.ChatItems.Where(i => i is not DayDividerViewModel).ToList();
            Assert(root.IsThreadFolded && activeCollapsedItems.SequenceEqual([root, bar, liveBubble])
                && liveBubble.AnchorRootMessageId == r3UserId
                && liveBubble.CurrentMessage is null && !liveBubble.HasCurrentMessage && liveBubble.CurrentRoundMessages.Count == 0,
                $"active reply in collapsed thread leaked reply body or failed to show status below bar: count={activeCollapsedItems.Count}, msg={liveBubble.CurrentMessage?.Body}");
            // Clean up active turn back to completed 6-reply scenario
            thread.Replies.Remove(r5Live);
            alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle,
                ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            }, true, DateTimeOffset.UtcNow));
            group.RefreshChatStream();
            Drain();

            // 3. Real click on FlatThreadToggleButton expands thread -> all 4 loaded replies appear ONCE in exact chronological order
            var toggleBtn = Descendants<Button>(view).Single(b => b.Name == "FlatThreadToggleButton");
            InvokeButton(toggleBtn);
            Drain();
            Assert(root.IsThreadExpanded, "clicking FlatThreadToggleButton did not expand thread");
            var expandedReplyIds = group.ChatItems.Skip(group.ChatItems.IndexOf(bar) + 1)
                .Select(MessageIdOf).Where(id => id is not null).Select(id => id!.Value).ToList();
            Assert(expandedReplyIds.SequenceEqual([r1AliceId, r2BobId, r3UserId, r4AliceId]),
                $"expanded thread lost or reordered friend/user replies: got [{string.Join(", ", expandedReplyIds)}]");
            Assert(group.ChatItems.OfType<FriendActivityBubbleViewModel>().Count(b => b.CurrentMessage == r1Alice) == 1
                && group.ChatItems.OfType<FriendActivityBubbleViewModel>().Count(b => b.CurrentMessage == r2Bob) == 1
                && group.ChatItems.OfType<FriendActivityBubbleViewModel>().Count(b => b.CurrentMessage == r4Alice) == 1
                && group.ChatItems.IndexOf(root) < group.ChatItems.IndexOf(bar)
                && group.ChatItems.IndexOf(bar) < group.ChatItems.IndexOf(threadEdge),
                "activity-hosted friend replies were duplicated or misplaced outside the expanded thread");
            Assert(group.TryGetExpandedChatThreadSpan(thread, out var spanRoot, out var spanLast)
                && spanRoot == group.ChatItems.IndexOf(root) && spanLast == group.ChatItems.Count - 1,
                $"TryGetExpandedChatThreadSpan missed bubble-hosted final reply: root={spanRoot}, last={spanLast}, count={group.ChatItems.Count}");
            Phase1MainWindowFixture.SaveElement(window, output, "thread-expanded.png");

            // 4. Load older replies via HistoryEdgeViewModel inside expanded thread -> prepends user + friend bubble in order
            threadEdge.LoadCommand.Execute(null);
            Drain();
            var allReplyIds = group.ChatItems.Skip(group.ChatItems.IndexOf(bar) + 1)
                .Select(MessageIdOf).Where(id => id is not null).Select(id => id!.Value).ToList();
            Assert(allReplyIds.SequenceEqual([r0UserId, r0BobId, r1AliceId, r2BobId, r3UserId, r4AliceId]),
                $"history pagination inside expanded thread lost order or duplicated replies: count={allReplyIds.Count}");

            // 5. Collapse thread again -> all 6 replies (including paginated older & recent 2) fold away cleanly
            list.ScrollIntoView(bar);
            list.UpdateLayout();
            Drain();
            toggleBtn = Descendants<Button>(view).Single(b => b.Name == "FlatThreadToggleButton");
            InvokeButton(toggleBtn);
            Drain();
            Assert(root.IsThreadFolded && group.ChatItems.Where(i => i is not DayDividerViewModel).SequenceEqual([root, bar]),
                "collapsing thread after pagination left replies visible");

            // 6. Locate a bubble-hosted friend reply (r2Bob) while thread is collapsed -> unfolds thread & resolves bubble cleanly
            var jumpTask = view.JumpToMessageAsync(group, r2BobId);
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (!jumpTask.IsCompleted && DateTime.UtcNow < deadline) { Drain(); Thread.Sleep(10); }
            Assert(jumpTask.IsCompletedSuccessfully && root.IsThreadExpanded
                && group.ChatStream.ResolveDisplayItem(r2BobId) is FriendActivityBubbleViewModel { CurrentMessage: var cm } && cm == r2Bob
                && feedback.Visibility == Visibility.Collapsed,
                "locating bubble-hosted friend reply inside collapsed thread did not unfold and resolve it cleanly");

            // 7. Clicking LocateInChatButton on Bob's reply bubble (targeting Alice's reply r1Alice) resolves Alice's reply bubble in Chat
            var bobBubbleVm = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.CurrentMessage == r2Bob);
            list.ScrollIntoView(bobBubbleVm);
            list.UpdateLayout();
            Drain();
            var bobBubbleView = Descendants<FriendActivityBubbleView>(view).Single(v => ReferenceEquals(v.DataContext, bobBubbleVm));
            var locateBtn = (Button)bobBubbleView.FindName("LocateInChatButton");
            Assert(locateBtn.IsVisible && bobBubbleVm.LocateMessageTargetId == r1AliceId,
                $"Bob reply bubble LocateInChatButton target mismatch: visible={locateBtn.IsVisible}, target={bobBubbleVm.LocateMessageTargetId}");
            InvokeButton(locateBtn);
            Drain();
            Assert(!view.IsListMode && feedback.Visibility == Visibility.Collapsed,
                "locating Alice's bubble-hosted reply from Bob's reply bubble failed");

            // 8. A hidden reply reminder leaves the thread folded. Ordinary navigation still reveals Bob's reply.
            window.Height = 460;
            root.IsThreadFolded = true;
            group.RefreshChatStream();
            Drain();
            var countBeforeReplyCue = bar.CountText;
            group.ReplyCues.Add(new FriendReplyCue(rootId, bob, DateTimeOffset.UtcNow, r2BobId));
            Drain();
            var navigator = (ChatNavigator)view.FindName("Navigator");
            Assert(navigator.FindName("Cues") is null && !Descendants<Avatar>(navigator).Any()
                && root.IsThreadFolded && bar.CountText == countBeforeReplyCue,
                "a reply reminder appeared or changed the folded thread");
            Phase1MainWindowFixture.PumpTask(view.JumpToMessageAsync(group, r2BobId));
            Drain();
            Assert(root.IsThreadExpanded && feedback.Visibility == Visibility.Collapsed,
                "ordinary navigation did not reveal the attributed reply");
            var replyContainer = list.ItemContainerGenerator.ContainerFromItem(r2Bob) as FrameworkElement;
            var chatScroll = Descendants<ScrollViewer>(list).First();
            Assert(replyContainer is { IsVisible: true }, "attributed reply bubble container was not realized after jump");
            var bubbleTop = replyContainer!.TranslatePoint(default, chatScroll).Y;
            Assert(bubbleTop >= 55 && bubbleTop <= chatScroll.ViewportHeight,
                $"attributed reply bubble was covered by StickyRoot or off-viewport (top={bubbleTop:F1}, viewport={chatScroll.ViewportHeight:F1})");
        }
        finally { window.Close(); Drain(); }

        // 9. Exact repro from 6510e1db: 1 friend reply + 4 user replies with (a) late attribution arrival and (b) working -> idle transition
        CheckLateAttributionAndWorkingToIdleThreadReplies();
    }

    private static void CheckLateAttributionAndWorkingToIdleThreadReplies()
    {
        var now = DateTimeOffset.Now.AddMinutes(-10);
        var projectId = Guid.NewGuid();
        var aliceId = Guid.NewGuid();
        var aliceMem = Guid.NewGuid();
        var alice = new MemberViewModel("前端 · 灵雀", "frontend", Color.FromRgb(0xC0, 0x73, 0x8A), Color.FromRgb(0xA6, 0x5B, 0x72), Presence.Idle, "", [])
        { AgentId = aliceId, MembershipId = aliceMem };
        var group = new GroupViewModel("归属迟到与状态切换复验", "合成数据", [Colors.SeaGreen], [alice], new Channel());
        group.SetUserCallName("Exia");

        var rootId = Guid.NewGuid();
        var root = new MessageItemViewModel(null, "主楼：复验 1 条好友回复 + 4 条本人回复的归属迟到与工作中变空闲。", now) { MessageId = rootId };
        group.AppendTimeline(root, root.CreatedAt);

        var u1Id = Guid.NewGuid();
        var rFriendId = Guid.NewGuid();
        var u2Id = Guid.NewGuid();
        var u3Id = Guid.NewGuid();
        var u4Id = Guid.NewGuid();
        var u1 = new MessageItemViewModel(null, "本人回复 1", now.AddMinutes(1)) { MessageId = u1Id, ParentMessageId = rootId, ReplyToMessageId = rootId, SupportsReply = false };
        var rFriend = new MessageItemViewModel(alice, "好友回复 1（归属稍后到达）", now.AddMinutes(2)) { MessageId = rFriendId, ParentMessageId = rootId, ReplyToMessageId = u1Id, SupportsReply = false };
        var u2 = new MessageItemViewModel(null, "本人回复 2", now.AddMinutes(3)) { MessageId = u2Id, ParentMessageId = rootId, ReplyToMessageId = rFriendId, SupportsReply = false };
        var u3 = new MessageItemViewModel(null, "本人回复 3", now.AddMinutes(4)) { MessageId = u3Id, ParentMessageId = rootId, ReplyToMessageId = u2Id, SupportsReply = false };
        var u4 = new MessageItemViewModel(null, "本人回复 4", now.AddMinutes(5)) { MessageId = u4Id, ParentMessageId = rootId, ReplyToMessageId = u3Id, SupportsReply = false };

        var thread = new ThreadViewModel(root, group.Name, new Channel(), _ => []) { IsLoading = false };
        foreach (var item in new[] { u1, rFriend, u2, u3, u4 }) thread.Append(item);
        group.ThreadOpener = _ => Task.CompletedTask;
        root.InlineThread = thread;
        root.ReplyCount = 5;
        root.IsThreadFolded = false;
        group.RefreshChatStream();

        static Guid? IdOf(ChatItemViewModel item) => item switch
        {
            MessageItemViewModel msg => msg.MessageId,
            FriendActivityBubbleViewModel bubble => bubble.CurrentMessage?.MessageId,
            _ => null
        };

        List<Guid> ProjectedThreadReplyIds(FlatThreadBarViewModel bar) => group.ChatItems
            .Skip(group.ChatItems.IndexOf(bar) + 1)
            .Select(IdOf).Where(id => id is not null).Select(id => id!.Value).ToList();

        var bar = group.ChatItems.OfType<FlatThreadBarViewModel>().Single();

        // (a1) Before attribution arrives: friend reply is inside expanded thread once, in exact order
        Assert(ProjectedThreadReplyIds(bar).SequenceEqual([u1Id, rFriendId, u2Id, u3Id, u4Id])
            && group.ChatItems.Count(i => IdOf(i) == rFriendId) == 1
            && !group.ChatItems.Take(group.ChatItems.IndexOf(bar)).OfType<FriendActivityBubbleViewModel>().Any(),
            "before late attribution, friend reply was not projected cleanly inside the expanded thread");

        // (a2) Late attribution page arrives -> friend reply becomes hosted by activity bubble IN PLACE inside expanded thread (still once, never moved above bar!)
        var actLate = ReceiverKeys.ActionId(Guid.NewGuid());
        var lateAttr = new ActivityTurnAttribution(aliceMem, aliceId, actLate, Guid.NewGuid(), rootId, rootId);
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(
            projectId, Guid.Empty,
            Turns: [lateAttr],
            Messages: [new(rFriendId, lateAttr)],
            Activities: [],
            BackgroundTasks: []));
        group.DefaultTurnAnchorResolver.ApplySnapshotPage(new ChatActivitySnapshotPage(projectId, Guid.Empty,
        [
            new ChatActivitySnapshotView
            {
                Attribution = lateAttr, Sequence = 1, FirstStartedAt = now.AddMinutes(2).AddSeconds(-5), ObservedAt = now.AddMinutes(2),
                LastOutcome = new ReceiverOutcome { ActionId = actLate, EventId = Guid.NewGuid(), Outcome = ReceiverOutcomes.Replied, At = now.AddMinutes(2) }
            }
        ], HasMore: false, LatestSequence: 1, NextSequence: null));
        group.RefreshChatStream();

        Assert(ProjectedThreadReplyIds(bar).SequenceEqual([u1Id, rFriendId, u2Id, u3Id, u4Id])
            && group.ChatItems.Count(i => IdOf(i) == rFriendId) == 1
            && group.ChatItems.OfType<FriendActivityBubbleViewModel>().Count(b => b.CurrentMessage == rFriend) == 1
            && !group.ChatItems.Take(group.ChatItems.IndexOf(bar)).OfType<FriendActivityBubbleViewModel>().Any(),
            "late attribution moved friend reply out of the expanded thread or duplicated it");

        // (a3) Collapsing hides ALL 5 replies (neither the 3 recent user replies nor the attributed friend bubble leak out)
        root.IsThreadFolded = true;
        group.RefreshChatStream();
        Assert(!bar.HasPreviewSummary && bar.PreviewCount == 0
            && group.ChatItems.Where(i => i is not DayDividerViewModel).SequenceEqual([root, bar]),
            "collapsing 1-friend + 4-user thread leaked recent user replies or friend bubble");

        // (b1) Working -> Idle while expanded: live reply appears once inside thread while working, and stays once in place after becoming idle
        root.IsThreadFolded = false;
        var rWorkId = Guid.NewGuid();
        var actWork = ReceiverKeys.ActionId(Guid.NewGuid());
        var workEventId = Guid.NewGuid();
        var rWork = new MessageItemViewModel(alice, "好友工作态回复（稍后变空闲）", now.AddMinutes(6))
        { MessageId = rWorkId, ParentMessageId = rootId, ReplyToMessageId = u4Id, SupportsReply = false };
        var workAttr = new ActivityTurnAttribution(aliceMem, aliceId, actWork, workEventId, u4Id, u4Id);
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(
            projectId, Guid.Empty, Turns: [workAttr], Messages: [new(rWorkId, workAttr)], Activities: [], BackgroundTasks: []));
        thread.Append(rWork);
        root.ReplyCount = 6;
        alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = actWork, StartedAt = now.AddMinutes(6) },
            ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, true, DateTimeOffset.UtcNow));
        group.RefreshChatStream();

        var workingBubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.ActionId == actWork);
        Assert(!workingBubble.IsHistoricalSnapshot
            && ProjectedThreadReplyIds(bar).SequenceEqual([u1Id, rFriendId, u2Id, u3Id, u4Id, rWorkId])
            && group.ChatItems.Count(i => IdOf(i) == rWorkId) == 1,
            "working friend reply did not appear once in place inside expanded thread");

        // Transition Working -> Idle
        alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle,
            LastOutcome = new ReceiverOutcome { ActionId = actWork, EventId = workEventId, Outcome = ReceiverOutcomes.Replied, At = now.AddMinutes(6).AddSeconds(5) },
            ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, true, DateTimeOffset.UtcNow));
        group.DefaultTurnAnchorResolver.ApplySnapshotPage(new ChatActivitySnapshotPage(projectId, Guid.Empty,
        [
            new ChatActivitySnapshotView
            {
                Attribution = workAttr, Sequence = 2, FirstStartedAt = now.AddMinutes(6), ObservedAt = now.AddMinutes(6).AddSeconds(5),
                LastOutcome = new ReceiverOutcome { ActionId = actWork, EventId = workEventId, Outcome = ReceiverOutcomes.Replied, At = now.AddMinutes(6).AddSeconds(5) }
            }
        ], HasMore: false, LatestSequence: 2, NextSequence: null));
        group.RefreshChatStream();

        var idleBubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.ActionId == actWork);
        Assert(idleBubble.IsHistoricalSnapshot
            && ProjectedThreadReplyIds(bar).SequenceEqual([u1Id, rFriendId, u2Id, u3Id, u4Id, rWorkId])
            && group.ChatItems.Count(i => IdOf(i) == rWorkId) == 1
            && !group.ChatItems.Take(group.ChatItems.IndexOf(bar)).OfType<FriendActivityBubbleViewModel>().Any(),
            "working->idle transition moved, hid, or duplicated friend reply in expanded thread");

        // (b2) Working -> Idle while collapsed: live active reply shows under bar while working, then folds cleanly away on idle
        root.IsThreadFolded = true;
        var rFoldWorkId = Guid.NewGuid();
        var actFoldWork = ReceiverKeys.ActionId(Guid.NewGuid());
        var foldWorkEventId = Guid.NewGuid();
        var rFoldWork = new MessageItemViewModel(alice, "折叠态活跃回复（结束后应收起）", now.AddMinutes(7))
        { MessageId = rFoldWorkId, ParentMessageId = rootId, ReplyToMessageId = u4Id, SupportsReply = false };
        var foldWorkAttr = new ActivityTurnAttribution(aliceMem, aliceId, actFoldWork, foldWorkEventId, u4Id, u4Id);
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(
            projectId, Guid.Empty, Turns: [foldWorkAttr], Messages: [new(rFoldWorkId, foldWorkAttr)], Activities: [], BackgroundTasks: []));
        thread.Append(rFoldWork);
        root.ReplyCount = 7;
        alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = actFoldWork, StartedAt = now.AddMinutes(7) },
            ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, true, DateTimeOffset.UtcNow));
        group.RefreshChatStream();

        var foldedWorkingBubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.ActionId == actFoldWork);
        Assert(group.ChatItems.Where(i => i is not DayDividerViewModel).SequenceEqual([root, bar, foldedWorkingBubble])
            && foldedWorkingBubble.CurrentMessage is null && !foldedWorkingBubble.HasCurrentMessage && foldedWorkingBubble.CurrentRoundMessages.Count == 0,
            "working reply in collapsed thread leaked reply body or failed to show status-only bubble below bar");

        alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle,
            LastOutcome = new ReceiverOutcome { ActionId = actFoldWork, EventId = foldWorkEventId, Outcome = ReceiverOutcomes.Replied, At = now.AddMinutes(7).AddSeconds(4) },
            ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, true, DateTimeOffset.UtcNow));
        group.RefreshChatStream();
        Assert(group.ChatItems.Where(i => i is not DayDividerViewModel).SequenceEqual([root, bar]),
            "working->idle in collapsed thread left completed reply bubble outside the collapsed bar");

        root.IsThreadFolded = false;
        group.RefreshChatStream();
        Assert(ProjectedThreadReplyIds(bar).SequenceEqual([u1Id, rFriendId, u2Id, u3Id, u4Id, rWorkId, rFoldWorkId]),
            "re-expanding after collapsed working->idle lost reply order or count");

        // 10. Repro from 51306927 & c27662e4:
        //     (a) Same friend, same turn, two consecutive attributed replies: collapsed active/pending hides BOTH reply bodies
        //         while retaining live status & pending card; expanded shows BOTH replies in chronological order directly (not paged).
        //     (b) Direct reply to a friend's top-level activity bubble retains the FlatThreadBarViewModel + expand/collapse entry
        //         directly beneath the friend bubble without duplicating the friend message.
        CheckSameTurnConsecutiveThreadRepliesAndDirectBubbleReply();
    }

    private static void CheckSameTurnConsecutiveThreadRepliesAndDirectBubbleReply()
    {
        var now = DateTimeOffset.Now.AddMinutes(-10);
        var projectId = Guid.NewGuid();
        var aliceId = Guid.NewGuid();
        var aliceMem = Guid.NewGuid();
        var alice = new MemberViewModel("前端 · 灵雀", "frontend", Color.FromRgb(0xC0, 0x73, 0x8A), Color.FromRgb(0xA6, 0x5B, 0x72), Presence.Working, "", [])
        { AgentId = aliceId, MembershipId = aliceMem };
        var group = new GroupViewModel("同轮连续回复与直接回复气泡验证", "合成数据", [Colors.SeaGreen], [alice], new Channel());
        group.SetUserCallName("Exia");

        // --- Part A: Same friend, same turn, two consecutive attributed replies inside a thread ---
        var root1Id = Guid.NewGuid();
        var root1 = new MessageItemViewModel(null, "主楼：验证同好友同轮连续两条回复的收起隐藏与展开按序直显。", now) { MessageId = root1Id };
        group.AppendTimeline(root1, root1.CreatedAt);

        const string body1 = "同轮第 1 条连续回复：已定位收起预览与分页聚合路径。";
        const string body2 = "同轮第 2 条连续回复：展开后两条正文都应按顺序直接可读。";
        var r1Id = Guid.NewGuid();
        var r2Id = Guid.NewGuid();
        var r1 = new MessageItemViewModel(alice, body1, now.AddMinutes(1))
        { MessageId = r1Id, ParentMessageId = root1Id, ReplyToMessageId = root1Id, SupportsReply = false, AuthorConnectorName = "Codex · synthetic" };
        var r2 = new MessageItemViewModel(alice, body2, now.AddMinutes(2))
        { MessageId = r2Id, ParentMessageId = root1Id, ReplyToMessageId = root1Id, SupportsReply = false, AuthorConnectorName = "Codex · synthetic" };

        var actEventId = Guid.NewGuid();
        var actId = ReceiverKeys.ActionId(actEventId);
        var turnAttr = new ActivityTurnAttribution(aliceMem, aliceId, actId, actEventId, root1Id, root1Id);

        var pendingId = Guid.NewGuid();
        var pendingMsgId = Guid.NewGuid();
        var pendingCard = new InteractionCardViewModel(pendingId, pendingMsgId, alice, "确认运行话题回归检查", now.AddMinutes(1).AddSeconds(30), (_, _) => Task.CompletedTask);
        pendingCard.Apply(new InteractionView
        {
            InteractionId = pendingId, ProjectId = projectId, MessageId = pendingMsgId,
            RequesterAgentId = aliceId, RequesterConnectorId = Guid.NewGuid(),
            Kind = InteractionKinds.Confirm, Title = "确认运行话题回归检查",
            Body = "允许执行同轮连续回复检查？", Options = [], AllowText = false,
            State = InteractionStates.Pending, Version = 1,
            CreatedAt = now.AddMinutes(1).AddSeconds(30), ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
        });
        group.AppendTimeline(pendingCard, pendingCard.CreatedAt);

        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(
            projectId, Guid.Empty,
            Turns: [turnAttr],
            Messages: [new(r1Id, turnAttr), new(r2Id, turnAttr), new(pendingMsgId, turnAttr)],
            Activities: [], BackgroundTasks: []));

        var thread1 = new ThreadViewModel(root1, group.Name, new Channel(), _ => []) { IsLoading = false };
        thread1.Append(r1);
        thread1.Append(r2);
        group.ThreadOpener = _ => Task.CompletedTask;
        root1.InlineThread = thread1;
        root1.ReplyCount = 2;
        root1.IsThreadFolded = true;

        alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = actId, StartedAt = now.AddMinutes(1) },
            ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, true, DateTimeOffset.UtcNow));
        group.Thinking.Update([alice]);
        group.RefreshChatStream();

        var host = new LocateTestHost(group, async (id, _) =>
        {
            await Task.Yield();
            var match = thread1.Replies.OfType<MessageItemViewModel>().FirstOrDefault(m => m.MessageId == id);
            if (match is not null) return new MessageNavigationTarget(group, match, thread1, root1);
            if (id == root1Id) return new MessageNavigationTarget(group, root1, null, root1);
            throw new InvalidOperationException(Loc.T("Conn.0004"));
        });

        var view = new ChatView { DataContext = host };
        var window = Show(view, 920, 820);
        try
        {
            Drain();
            var list = ((ChatHistoryHost)view.FindName("MessageHistory")).ActiveList!;

            // (a1) Collapsed + actively working + pending card: BOTH reply bodies MUST be hidden, while status + pending card remain visible!
            var bar1 = group.ChatItems.OfType<FlatThreadBarViewModel>().Single(b => ReferenceEquals(b.Root, root1));
            var activeCollapsedBubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.ActionId == actId);
            Assert(root1.IsThreadFolded
                && group.ChatItems.Where(i => i is not DayDividerViewModel).SequenceEqual([root1, bar1, activeCollapsedBubble])
                && activeCollapsedBubble.CurrentMessage is null && !activeCollapsedBubble.HasCurrentMessage
                && activeCollapsedBubble.CurrentRoundMessages.Count == 0 && activeCollapsedBubble.HistoryEntries.Count == 0
                && activeCollapsedBubble.IsWorking && activeCollapsedBubble.HasPendingInteractions
                && ReferenceEquals(activeCollapsedBubble.ActivePendingInteraction, pendingCard),
                $"collapsed active/pending bubble leaked reply body or lost status/pending card (msg='{activeCollapsedBubble.CurrentMessage?.Body}', working={activeCollapsedBubble.IsWorking}, pending={activeCollapsedBubble.HasPendingInteractions})");
            var collapsedBubbleView = Descendants<FriendActivityBubbleView>(view).Single(v => ReferenceEquals(v.DataContext, activeCollapsedBubble));
            Assert(!Descendants<SelectableMessage>(collapsedBubbleView).Any(s => s.IsVisible && s.DataContext is MessageItemViewModel { Body: body1 or body2 }),
                "collapsed active/pending bubble visually rendered a hidden reply body");

            // (a2) Collapsed + idle + pending card: reply bodies STILL hidden, pending card STILL actionable!
            alice.Update(Presence.Idle, "", []);
            alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle,
                ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            }, true, DateTimeOffset.UtcNow));
            group.Thinking.Reset();
            group.RefreshChatStream();
            Drain();
            var pendingOnlyItems = group.ChatItems.Where(i => i is not DayDividerViewModel).ToList();
            Assert(pendingOnlyItems.SequenceEqual([root1, bar1, activeCollapsedBubble])
                && activeCollapsedBubble.CurrentMessage is null && !activeCollapsedBubble.HasCurrentMessage
                && activeCollapsedBubble.IsWaiting && activeCollapsedBubble.HasPendingInteractions,
                $"collapsed pending-only bubble leaked reply body or dropped pending confirmation card: items=[{string.Join(", ", pendingOnlyItems.Select(i => i.GetType().Name))}], msg='{activeCollapsedBubble.CurrentMessage?.Body}', waiting={activeCollapsedBubble.IsWaiting}, working={activeCollapsedBubble.IsWorking}, pending={activeCollapsedBubble.HasPendingInteractions}");

            // (a3) Expanded while actively working: BOTH r1 and r2 are directly visible in chronological order (NOT collapsed into 1/2 paging!)
            alice.Update(Presence.Working, "", []);
            alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
                ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = actId, StartedAt = now.AddMinutes(1) },
                ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            }, true, DateTimeOffset.UtcNow));
            group.Thinking.Update([alice]);
            root1.IsThreadFolded = false;
            group.RefreshChatStream();
            Drain();

            var expandedActiveItems = group.ChatItems.Where(i => i is not DayDividerViewModel).ToList();
            Assert(expandedActiveItems.SequenceEqual([root1, bar1, r1, activeCollapsedBubble])
                && ReferenceEquals(activeCollapsedBubble.CurrentMessage, r2)
                && activeCollapsedBubble.TotalMessageCount == 1 && !activeCollapsedBubble.ShowsHistoryNavigation
                && activeCollapsedBubble.IsWorking && activeCollapsedBubble.HasPendingInteractions,
                $"expanded active same-turn replies did not show both r1 and r2 directly in order (items=[{string.Join(", ", expandedActiveItems.Select(i => i.GetType().Name))}], count={activeCollapsedBubble.TotalMessageCount})");
            list.ScrollIntoView(r1);
            list.ScrollIntoView(activeCollapsedBubble);
            list.UpdateLayout();
            Drain();
            Assert(Descendants<SelectableMessage>(list).Any(s => s.IsVisible && ReferenceEquals(s.DataContext, r1))
                && Descendants<SelectableMessage>(list).Any(s => s.IsVisible && ReferenceEquals(s.DataContext, r2)),
                "expanded same-turn consecutive replies were not both visually readable at the same time");

            // (a4) Settle pending card & transition working -> idle while expanded: BOTH r1 and r2 stay directly visible once in order!
            pendingCard.Apply(new InteractionView
            {
                InteractionId = pendingId, ProjectId = projectId, MessageId = pendingMsgId,
                RequesterAgentId = aliceId, RequesterConnectorId = Guid.NewGuid(),
                Kind = InteractionKinds.Confirm, Title = "确认运行话题回归检查",
                Body = "允许执行同轮连续回复检查？", Options = [], AllowText = false,
                State = InteractionStates.Answered, DeliveryState = InteractionDeliveryStates.Applied,
                Response = new InteractionResponseView { Decision = InteractionDecisions.Confirm, OptionIds = [], AnsweredBy = "local_user", AnsweredAt = now.AddMinutes(3) },
                Version = 2, CreatedAt = now.AddMinutes(1).AddSeconds(30), ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
            });
            alice.Update(Presence.Idle, "", []);
            alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle,
                LastOutcome = new ReceiverOutcome { ActionId = actId, EventId = actEventId, Outcome = ReceiverOutcomes.Replied, At = now.AddMinutes(3) },
                ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            }, true, DateTimeOffset.UtcNow));
            group.Thinking.Reset();
            group.RefreshChatStream();
            Drain();
            var settledItems = group.ChatItems.Where(i => i is not DayDividerViewModel).ToList();
            Assert(settledItems.SequenceEqual([root1, bar1, r1, activeCollapsedBubble])
                && activeCollapsedBubble.IsHistoricalSnapshot && ReferenceEquals(activeCollapsedBubble.CurrentMessage, r2)
                && !activeCollapsedBubble.HasPendingInteractions,
                $"expanded same-turn consecutive replies broke after settling pending card and becoming idle: items=[{string.Join(", ", settledItems.Select(i => i is FriendActivityBubbleViewModel b ? $"Bubble(key={b.BubbleKey},act={b.ActionId},hist={b.IsHistoricalSnapshot},status={b.Status},cur={b.CurrentMessage?.MessageId})" : i.GetType().Name))}], hist={activeCollapsedBubble.IsHistoricalSnapshot}, cur='{activeCollapsedBubble.CurrentMessage?.Body}', pending={activeCollapsedBubble.HasPendingInteractions}");

            // (a5) Collapse after idle: BOTH replies and bubble fold away cleanly
            root1.IsThreadFolded = true;
            group.RefreshChatStream();
            Drain();
            Assert(group.ChatItems.Where(i => i is not DayDividerViewModel).SequenceEqual([root1, bar1]),
                "collapsing settled same-turn consecutive replies left items outside the bar");

            // --- Part B: Direct reply to a friend's top-level activity bubble retains interaction entry directly beneath it ---
            var root2Id = Guid.NewGuid();
            var root2 = new MessageItemViewModel(null, "主楼 2：请给出优化方案。", now.AddMinutes(5)) { MessageId = root2Id };
            var aliceTopId = Guid.NewGuid();
            var aliceTop = new MessageItemViewModel(alice, "方案 A：先建单次刷新索引，再验证话题回复投影。", now.AddMinutes(6))
            { MessageId = aliceTopId, SupportsReply = true, AuthorConnectorName = "Codex · synthetic" };
            var actTopEvent = Guid.NewGuid();
            var actTop = ReceiverKeys.ActionId(actTopEvent);
            var topAttr = new ActivityTurnAttribution(aliceMem, aliceId, actTop, actTopEvent, root2Id, root2Id);
            group.AppendTimeline(root2, root2.CreatedAt);
            group.AppendTimeline(aliceTop, aliceTop.CreatedAt);
            group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(
                projectId, Guid.Empty, Turns: [topAttr], Messages: [new(aliceTopId, topAttr)], Activities: [], BackgroundTasks: []));
            group.RefreshChatStream();
            Drain();

            var aliceTopBubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.ActionId == actTop);
            Assert(ReferenceEquals(aliceTopBubble.CurrentMessage, aliceTop) && !group.ChatItems.Contains(aliceTop),
                "top-level friend reply was not hosted exclusively by its activity bubble");

            // Exia directly replies to aliceTopBubble -> FlatThreadBarViewModel appears directly below aliceTopBubble without duplicating aliceTop!
            group.ReplyCommand.Execute(aliceTop);
            Assert(ReferenceEquals(group.ReplyTarget, aliceTop), "ReplyCommand on friend activity bubble did not set ReplyTarget");
            group.CancelReplyCommand.Execute(null);

            var exiaReplyId = Guid.NewGuid();
            var exiaReply = new MessageItemViewModel(null, "好，按方案 A 推进，顺便补一下折叠断言。", now.AddMinutes(7))
            { MessageId = exiaReplyId, ParentMessageId = aliceTopId, ReplyToMessageId = aliceTopId, SupportsReply = false };
            var aliceFollowId = Guid.NewGuid();
            var aliceFollow = new MessageItemViewModel(alice, "收到，已在好友气泡下方的回复区同步进展。", now.AddMinutes(8))
            { MessageId = aliceFollowId, ParentMessageId = aliceTopId, ReplyToMessageId = exiaReplyId, SupportsReply = false, AuthorConnectorName = "Codex · synthetic" };
            var actFollowEvent = Guid.NewGuid();
            var actFollow = ReceiverKeys.ActionId(actFollowEvent);
            var followAttr = new ActivityTurnAttribution(aliceMem, aliceId, actFollow, actFollowEvent, exiaReplyId, exiaReplyId);
            group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(
                projectId, Guid.Empty, Turns: [followAttr], Messages: [new(aliceFollowId, followAttr)], Activities: [], BackgroundTasks: []));

            var aliceThread = new ThreadViewModel(aliceTop, group.Name, new Channel(), _ => []) { IsLoading = false };
            aliceThread.Append(exiaReply);
            aliceThread.Append(aliceFollow);
            aliceTop.InlineThread = aliceThread;
            aliceTop.ReplyCount = 2;
            aliceTop.IsThreadFolded = true;
            group.RefreshChatStream();
            Drain();

            var aliceBar = group.ChatItems.OfType<FlatThreadBarViewModel>().Single(b => ReferenceEquals(b.Root, aliceTop));
            var afterDirectReplyCollapsed = group.ChatItems.Where(i => i is not DayDividerViewModel).ToList();
            Assert(afterDirectReplyCollapsed.SequenceEqual([root1, bar1, root2, aliceTopBubble, aliceBar])
                && !group.ChatItems.Contains(aliceTop)
                && aliceBar.CountText == "2 条回复",
                $"direct reply to friend activity bubble lost its thread bar beneath the bubble or duplicated the friend message: [{string.Join(", ", afterDirectReplyCollapsed.Select(i => i.GetType().Name))}]");

            // Click real FlatThreadToggleButton right beneath aliceTopBubble -> expands replies directly beneath it!
            list.ScrollIntoView(aliceBar);
            list.UpdateLayout();
            Drain();
            var aliceBarContainer = (FrameworkElement)list.ItemContainerGenerator.ContainerFromItem(aliceBar);
            var aliceToggleBtn = Descendants<Button>(aliceBarContainer).Single(b => b.Name == "FlatThreadToggleButton");
            InvokeButton(aliceToggleBtn);
            Drain();

            var aliceFollowBubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.ActionId == actFollow);
            var afterDirectReplyExpanded = group.ChatItems.Where(i => i is not DayDividerViewModel).ToList();
            Assert(aliceTop.IsThreadExpanded
                && afterDirectReplyExpanded.SequenceEqual([root1, bar1, root2, aliceTopBubble, aliceBar, exiaReply, aliceFollowBubble])
                && group.TryGetExpandedChatThreadSpan(aliceThread, out var bubbleRootIdx, out var bubbleLastIdx)
                && bubbleRootIdx == group.ChatItems.IndexOf(aliceTopBubble)
                && bubbleLastIdx == group.ChatItems.IndexOf(aliceFollowBubble),
                "expanding thread beneath friend activity bubble did not reveal replies in place or update thread span");

            // Collapse again via FlatThreadToggleButton
            InvokeButton(aliceToggleBtn);
            Drain();
            Assert(aliceTop.IsThreadFolded
                && group.ChatItems.Where(i => i is not DayDividerViewModel).SequenceEqual([root1, bar1, root2, aliceTopBubble, aliceBar]),
                "collapsing thread beneath friend activity bubble failed to hide replies");
        }
        finally { window.Close(); Drain(); }
    }

    private sealed class LocateTestHost(GroupViewModel group, Func<Guid, CancellationToken, Task<MessageNavigationTarget>> navigate) : IChatHost
    {
        public GroupViewModel SelectedGroup => group;
        public bool HasGroup => true;
        public bool ShowFirstRun => false;
        public bool IsLoading => false;
        public bool ShowsDirectSetup => false;
        public string? ServiceErrorText => null;
        public SettingsViewModel Settings { get; } = new();
        public Task<MessageNavigationTarget> NavigateToMessageAsync(Guid messageId, CancellationToken cancellationToken = default) =>
            navigate(messageId, cancellationToken);
    }

    private sealed class StaticLocateResolver(IReadOnlyDictionary<Guid, FriendTurnAttribution> map) : IFriendTurnAnchorResolver
    {
        public FriendTurnAttribution ResolveAnchor(GroupViewModel group, MemberViewModel member,
            IReadOnlyList<MessageItemViewModel> friendMessages, IReadOnlyList<InteractionCardViewModel> pendingInteractions,
            ActivityRowViewModel? activityRow) =>
            new(null);

        public FriendTurnAttribution? ResolveMessageAttribution(GroupViewModel group, MessageItemViewModel message) =>
            message.MessageId is { } id && map.TryGetValue(id, out var attr) ? attr : null;

        public FriendTurnAttribution? ResolveMessageAttribution(GroupViewModel group, Guid messageId) =>
            map.TryGetValue(messageId, out var attr) ? attr : null;

        public Guid? ResolveMessageAnchor(GroupViewModel group, MessageItemViewModel message) =>
            message.MessageId is { } id && map.TryGetValue(id, out var attr) ? attr.AnchorRootMessageId : null;

        public FriendTurnAttribution? ResolveBackgroundTaskAttribution(GroupViewModel group, BackgroundTaskItemViewModel task) => null;

        public IReadOnlyList<OldRoundBackgroundAttachment> ResolveOldRoundBackgroundTasks(GroupViewModel group,
            IReadOnlyDictionary<Guid, Guid?> currentAnchors, IReadOnlyDictionary<Guid, string?> currentActionIds) => [];
    }

    private sealed class ChatFixture(GroupViewModel group) : IChatHost
    {
        public GroupViewModel SelectedGroup => group;
        public bool HasGroup => true;
        public bool ShowFirstRun => false;
        public bool IsLoading => false;
        public bool ShowsDirectSetup => false;
        public string? ServiceErrorText => null;
        public SettingsViewModel Settings { get; } = new();
    }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) =>
            Task.FromResult(new SendOutcome(SendState.Received, Guid.NewGuid()));
    }

    private sealed class Info : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new(ContractInfo.ProductName, "1.0");
    }
}
