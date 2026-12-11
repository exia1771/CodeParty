using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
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
        CheckHistoryPagingNewArrivalsAndPriorityPending();
        CheckFlatThreadsQuotesAndTabPreservation();
        CheckUnifiedShellFolderAndThemes(output);
        Console.WriteLine("PASS: Phase 1 chat redesign (real attribution loader & batching, strict unmapped/unattributed/background isolation, anchoring/relay/migration, history paging, priority approvals, truthful ReplyToMessageId/quotes, unified MainWindow chat+list+composer controls, light/dark & narrow).");
    }

    private static void CheckRealAttributionLoaderAndNoFalseFallbacks()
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
        Assert(aliceBubbleR1.AnchorRootMessageId == root1Id && ReferenceEquals(aliceBubbleR1.CurrentMessage, aliceM2),
            "Alice Round 1 bubble did not anchor via real ActivityAttributionPage");
        Assert(!itemsR1.Contains(aliceM1) && !itemsR1.Contains(aliceM2),
            "proven Round 1 messages were duplicated outside Alice's anchored bubble");
        Assert(itemsR1.Contains(aliceUnattributed),
            "unattributed message was wrongly suppressed by Alice's anchored bubble!");

        // 3. CRITICAL REVIEW FIX: Alice starts NEW ActiveTurn r2Action that has NO attribution mapping yet!
        //    Must NOT fall back to Round 1 (root1), must NOT show aliceM2 as Round 2 output,
        //    must keep aliceM1/aliceM2 at their real positions, AND must keep history (< >) accessible!
        alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = r2Action, StartedAt = now.AddMinutes(5) },
            ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, true, DateTimeOffset.UtcNow));
        Phase1MainWindowFixture.PumpTask(loader.FlushAsync());
        group.RefreshChatStream();

        var itemsUnmapped = group.ChatItems.ToList();
        var aliceUnmapped = itemsUnmapped.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == aliceId);
        Assert(aliceUnmapped.AnchorRootMessageId is null && aliceUnmapped.ActionId == r2Action,
            $"unmapped ActiveTurn wrongly fell back to old root {aliceUnmapped.AnchorRootMessageId}");
        Assert(aliceUnmapped.CurrentMessage is null && aliceUnmapped.ShowsHistoryNavigation && aliceUnmapped.CanGoPrevious,
            "unmapped new round should not display old round's message as current, while keeping history (<) accessible");
        Assert(itemsUnmapped.Contains(aliceM1) && itemsUnmapped.Contains(aliceM2) && itemsUnmapped.Contains(aliceUnattributed),
            "unmapped new active turn wrongly suppressed or replaced prior chronological messages");
        Assert(aliceUnmapped.BackgroundTasks.All(t => t.Row.Source.Task.Id != "shared-task-id"),
            "confirmed Round 1 background task bled into unmapped Round 2 bubble");

        // 4. Verify exact (branch, membership, session, task) isolation for OldRoundActivityViewModel:
        //    Alice's shared-task-id stays attached to root1, while Bob's unattributed shared-task-id is NEVER attached to root1!
        var oldRoundRows = itemsUnmapped.OfType<OldRoundActivityViewModel>().Where(o => o.AnchorRootMessageId == root1Id).ToList();
        Assert(oldRoundRows.Count == 1 && oldRoundRows[0].RunningTasks.Count == 1
            && oldRoundRows[0].RunningTasks[0].Owner.AgentId == aliceId,
            "bare TaskId collision or missing exact old-round background task isolation");

        // 5. Reconnect delivers late-arriving r2Action attribution -> Alice snaps cleanly to root2!
        exposeR2Turn = true;
        loader.OnReconnect();
        Phase1MainWindowFixture.PumpTask(loader.FlushAsync());
        var aliceAttributedR2 = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == aliceId);
        Assert(aliceAttributedR2.AnchorRootMessageId == root2Id,
            "late-arriving r2Action attribution did not snap Alice bubble to root2 after reconnect");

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

        Assert(aliceBubble.AnchorRootMessageId == root1Id, "Alice bubble not anchored to Root 1");
        Assert(charlieBubble.AnchorRootMessageId == root1Id && charlieBubble.TriggerMessageId == aliceM1Id,
            "Charlie @-relay bubble not traced to Root 1 via Alice's message");
        Assert(danaBubble.AnchorRootMessageId is null, "unattributed legacy message must never be guessed onto a root");
        Assert(bobBubble.AnchorRootMessageId == root2Id, "Bob bubble not anchored to Root 2");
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

        // Round migration: User sends Root 3 -> Alice starts real ActiveTurn actR3Alice under Root 3!
        // Round 1 messages & approval stay in Round 1 history; bg-alice-r1 stays under Root 1; Round 3 bubble does not pull Round 1 message as current!
        var root3Id = Guid.NewGuid();
        var root3 = new MessageItemViewModel(null, "@前端 · 灵雀 顺便把深色模式对比度也核一下。", now.AddMinutes(8))
        { MessageId = root3Id };
        group.AppendTimeline(root3, now.AddMinutes(8));

        alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = actR3Alice, StartedAt = now.AddMinutes(8) },
            ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, true, DateTimeOffset.UtcNow));

        var r3AliceAttr = new ActivityTurnAttribution(aliceMem, aliceId, actR3Alice, actR3AliceEvent, root3Id, root3Id);
        group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(projectId, Guid.Empty, [r3AliceAttr], [], [], []));
        group.RefreshChatStream();

        var migratedItems = group.ChatItems.ToList();
        var migratedAlice = migratedItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == aliceId);
        var oldRoundRow = migratedItems.OfType<OldRoundActivityViewModel>().SingleOrDefault(o => o.AnchorRootMessageId == root1Id);

        Assert(migratedAlice.AnchorRootMessageId == root3Id && migratedItems.IndexOf(migratedAlice) > migratedItems.IndexOf(root3),
            "Alice bubble did not migrate to Root 3");
        Assert(migratedAlice.CurrentMessage is null && migratedAlice.ShowsHistoryNavigation && migratedAlice.CanGoPrevious,
            "Round 3 bubble must not claim Round 1's message as Round 3 output before Round 3 replies, while keeping history (<) accessible");
        Assert(migratedItems.Contains(aliceM1) && migratedItems.Contains(aliceM2) && migratedItems.Contains(approvalCard),
            "Round migration lost Alice's earlier Round 1 messages or old-round pending approval in history");
        Assert(oldRoundRow is not null && oldRoundRow.RunningTasks.Any(t => t.Row.Source.Task.Id == "bg-alice-r1"),
            "Earlier-round running background task did not stay attached under Root 1");
        Assert(migratedAlice.BackgroundTasks.All(t => t.Row.Source.Task.Id != "bg-alice-r1"),
            "Earlier-round background task bled into new Round 3 bubble");

        // Browse back to Round 1 history via <, then Round 3's new message arrives while browsing -> must stay pinned with banner!
        if (output is not null)
        {
            migratedAlice.PreviousMessageCommand.Execute(null);
            Assert(ReferenceEquals(migratedAlice.CurrentMessage, aliceM2) && migratedAlice.IsBrowsingHistory,
                "PreviousMessageCommand from empty Round 3 did not step into Round 1's aliceM2");
            migratedAlice.IsDetailsExpanded = true;
            var aliceM3 = new MessageItemViewModel(alice, "已检查深色主题全部气泡边框与文字对比度，均高于 7:1。", now.AddMinutes(9))
            { MessageId = Guid.NewGuid(), AuthorConnectorName = "Codex · synthetic" };
            group.AppendTimeline(aliceM3, now.AddMinutes(9));
            group.DefaultTurnAnchorResolver.ApplyPage(new ActivityAttributionPage(projectId, Guid.Empty, [], [new(aliceM3.MessageId.Value, r3AliceAttr)], [], []));
            group.RefreshChatStream();
            Assert(ReferenceEquals(migratedAlice.CurrentMessage, aliceM2) && migratedAlice.HasNewMessagesWhileBrowsing,
                "new Round 3 reply forcibly jumped user away from browsed Round 1 message");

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
    }

    private static void CheckHistoryPagingNewArrivalsAndPriorityPending()
    {
        var projectId = Guid.NewGuid();
        var now = DateTimeOffset.Now.AddMinutes(-10);
        var friendId = Guid.NewGuid();
        var friendMem = Guid.NewGuid();
        var p1Event = Guid.NewGuid();
        var p1Action = ReceiverKeys.ActionId(p1Event);
        var friend = new MemberViewModel("架构 · 青鸾", "architect", Color.FromRgb(0x2E, 0x7D, 0x5B), Color.FromRgb(0x1F, 0x62, 0x45), Presence.Working, "", [])
        { AgentId = friendId, MembershipId = friendMem };
        var group = new GroupViewModel("历史翻页与优先审批验证", "合成数据", [Colors.SeaGreen], [friend], new Channel());

        var rootId = Guid.NewGuid();
        var root = new MessageItemViewModel(null, "请分三步汇报重构方案并确认高风险步骤。", now) { MessageId = rootId };
        group.AppendTimeline(root, now);

        var p1Attr = new ActivityTurnAttribution(friendMem, friendId, p1Action, p1Event, rootId, rootId);
        var m1 = new MessageItemViewModel(friend, "第 1 条：已完成现状审计。", now.AddMinutes(1)) { MessageId = Guid.NewGuid() };
        var m2 = new MessageItemViewModel(friend, "第 2 条：已整理接口兼容边界。", now.AddMinutes(2)) { MessageId = Guid.NewGuid() };
        var m3 = new MessageItemViewModel(friend, "第 3 条：等待你确认两项操作后继续。", now.AddMinutes(3)) { MessageId = Guid.NewGuid() };
        var msgAttrs = new List<ActivityMessageAttribution>();
        foreach (var m in new[] { m1, m2, m3 })
        {
            group.AppendTimeline(m, m.CreatedAt);
            msgAttrs.Add(new(m.MessageId!.Value, p1Attr));
        }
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
        Assert(bubble.TotalMessageCount == 3 && ReferenceEquals(bubble.CurrentMessage, m3) && bubble.IsViewingLatest,
            "bubble did not start on latest message 3/3");
        Assert(bubble.PendingCount == 2 && bubble.HasMultiplePending && ReferenceEquals(bubble.ActivePendingInteraction, card1),
            "multi-pending state not initialized correctly");

        bubble.PreviousMessageCommand.Execute(null);
        Assert(ReferenceEquals(bubble.CurrentMessage, m2) && bubble.IsBrowsingHistory && bubble.HistoryPositionText == "2 / 3",
            "PreviousMessageCommand did not step to 2/3");
        Assert(bubble.HasPendingInteractions && ReferenceEquals(bubble.ActivePendingInteraction, card1),
            "browsing history swallowed pending approval card");

        bubble.NextPendingCommand.Execute(null);
        Assert(ReferenceEquals(bubble.ActivePendingInteraction, card2) && bubble.PendingCounterText == "待确认 2 / 2",
            "NextPendingCommand did not switch to card 2/2");
        bubble.PreviousPendingCommand.Execute(null);
        Assert(ReferenceEquals(bubble.ActivePendingInteraction, card1), "PreviousPendingCommand did not switch back to card 1/2");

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
            "settled card 1 must move into history while pending card 2 stays in bubble");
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
        Assert(bar.Participants.Count == 2 && bar.HasPreviewSummary && bar.PreviewSuffixText!.Contains("5 条回复", StringComparison.Ordinal),
            $"collapsed flat thread bar summary mismatch: count='{bar.CountText}', preview='{bar.PreviewSuffixText}'");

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

                var listTab = (ToggleButton)view.FindName("ListTab");
                var bubbleTab = (ToggleButton)view.FindName("BubbleTab");
                Assert(Equals(bubbleTab.Content, "聊天") && Equals(listTab.Content, "列表"),
                    $"unexpected header tab labels: '{bubbleTab.Content}' / '{listTab.Content}'");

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

                var listLink = Descendants<Button>(view).FirstOrDefault(b => b.Name == "ViewInListButton" && b.IsVisible);
                if (listLink is not null)
                {
                    listLink.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Drain();
                    Assert(view.IsListMode && view.LastListNavigationTarget is { HasStableIdentity: true },
                        "ViewInListButton did not switch to List mode with stable identity target");
                    view.SetListMode(false);
                    Drain();
                }
            }
            finally
            {
                try { File.Delete(tempFile); } catch { }
            }
        }
        finally { window.Close(); Drain(); }
    }

    private static void CheckUnifiedShellFolderAndThemes(string? output)
    {
        using var fixture = Phase1MainWindowFixture.Open(width: 1400, height: 920, theme: ThemeChoice.Light, railExpanded: true);
        var window = fixture.Window;
        var chat = fixture.ChatView;
        var group = fixture.Group;

        // 1. Real attribution RPC ran and anchored Alice under Root 1 AND Bob + Dave under Root 2!
        Assert(fixture.AttributionLoader.Reads >= 1, "unified MainWindow fixture did not query IAdminService.GetActivityAttributionsAsync");
        var aliceBubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == fixture.Alice.AgentId);
        var bobBubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == fixture.Bob.AgentId);
        var daveBubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == fixture.Dave.AgentId);
        Assert(aliceBubble.AnchorRootMessageId == fixture.Root1.MessageId, "Alice not anchored under Root 1 via real attribution");
        Assert(bobBubble.AnchorRootMessageId == fixture.Root2.MessageId, "Bob not anchored under Root 2 via real attribution");
        Assert(daveBubble.AnchorRootMessageId == fixture.Root2.MessageId && daveBubble.ShowsCompactPendingActions && !daveBubble.ShowsPendingExpandedArea && !daveBubble.HasBubbleSurface,
            "Dave pending-only approval did not anchor under Root 2 as a compact horizontal row without empty white bubble");

        // 2. Verify BOTH user roots AND BOTH anchored friends are visible simultaneously in the 1400x920 viewport!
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
            $"both user roots must be realized in viewport (count={listBox.Items.Count}, r1InItems={listBox.Items.Contains(fixture.Root1)}, r2InItems={listBox.Items.Contains(fixture.Root2)}, r1Gen={root1Container is not null}, r2Gen={root2Container is not null}, readingH={readingHeight:F1}, listH={listBox.ActualHeight:F1})");
        var root1Top = root1Container!.TranslatePoint(new Point(0, 0), readingArea).Y;
        var root2Bottom = root2Container!.TranslatePoint(new Point(0, root2Container.ActualHeight), readingArea).Y;
        Assert(root1Top >= -2 && root2Bottom <= readingHeight + 2,
            $"dual-anchor scene cropped out of viewport: root1Top={root1Top:F1}, root2Bottom={root2Bottom:F1}, viewportH={readingHeight:F1}");

        // 3. Verify ALL retained composer controls are visible (model/reasoning, permissions, broadcast, attachments, send)!
        var modelBtn = (FrameworkElement)chat.FindName("ModelButton");
        var permBtn = (FrameworkElement)chat.FindName("SessionPermissionsButton");
        var attachBtn = (FrameworkElement)chat.FindName("AttachFileButton");
        var broadcastBtn = (FrameworkElement)chat.FindName("BranchNotifyButton");
        var sendBtn = (FrameworkElement)chat.FindName("SendButton");
        Assert(modelBtn.IsVisible && permBtn.IsVisible && attachBtn.IsVisible && broadcastBtn.IsVisible && sendBtn.IsVisible,
            $"retained composer controls missing in full MainWindow: model={modelBtn.IsVisible}, perm={permBtn.IsVisible}, attach={attachBtn.IsVisible}, broadcast={broadcastBtn.IsVisible}, send={sendBtn.IsVisible}");

        // 4. Verify retired elements are removed/collapsed & HeaderTools clear CaptionButtons.
        var overview = (FrameworkElement)window.FindName("OverviewPane");
        Assert(chat.FindName("PanelToggleButton") is null, "retired PanelToggleButton must be removed");
        Assert(chat.FindName("ActivityBar") is null, "retired bottom ActivityBar must be removed");
        Assert(overview.Visibility == Visibility.Collapsed && !fixture.Shell.ShowsTilesToggle && !fixture.Shell.IsTilesVisible,
            "retired floating OverviewPane tiles must stay collapsed");
        Assert(chat.BodyInsetRight == 0, "chat must keep full width without right tile inset");

        var caption = (FrameworkElement)window.FindName("CaptionButtons");
        var captionRect = new Rect(caption.TranslatePoint(new Point(), window), caption.RenderSize);
        var headerTools = (FrameworkElement)chat.FindName("HeaderTools");
        var toolsRect = new Rect(headerTools.TranslatePoint(new Point(), window), headerTools.RenderSize);
        Assert(!toolsRect.IntersectsWith(captionRect),
            $"HeaderTools ({toolsRect}) intersected CaptionButtons ({captionRect})");

        // 5. Light Normal full MainWindow screenshot (1400x920)
        fixture.CaptureWindow(output, "phase1-chat-light-normal.png");

        // 6. Locked Folder Popover check & screenshot
        var folderBtn = (ToggleButton)chat.FindName("FolderInfoButton");
        var folderPopup = (Popup)chat.FindName("FolderInfoPopup");
        folderBtn.IsChecked = true;
        folderBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Drain();
        Assert(folderPopup.IsOpen, "FolderInfoPopup did not open");
        var pathBox = (TextBox)chat.FindName("FolderReadOnlyPath");
        var lockText = (TextBlock)chat.FindName("FolderLockReasonText");
        Assert(pathBox.Text == @"D:\Workspace\CodePartyDemo" && !string.IsNullOrWhiteSpace(lockText.Text)
            && group.IsFolderLocked && lockText.Text == group.ViewedFolderLockReason,
            $"FolderInfoPopup path/lock mismatch: path='{pathBox.Text}', lock='{lockText.Text}', expected='{group.ViewedFolderLockReason}'");
        fixture.CapturePopup(folderPopup, output, "phase1-chat-folder-popover.png");
        folderPopup.IsOpen = false;
        Drain();

        // 7. Dark Normal full MainWindow screenshot (1400x920)
        fixture.SetTheme(ThemeChoice.Dark);
        fixture.CaptureWindow(output, "phase1-chat-dark-normal.png");

        // 8. List Tab + List Filter Popup in the SAME production MainWindow (Light + Dark)!
        fixture.SetTheme(ThemeChoice.Light);
        var filterPopup = fixture.OpenListFilterPopup();
        Assert(chat.IsListMode && filterPopup.IsOpen && fixture.ListSurface.VisibleRows.Count > 0,
            "List tab or ListFilterPopup did not open cleanly in unified MainWindow");
        fixture.CaptureWindowWithOpenPopup(filterPopup, output, "phase1-list-light-normal.png");
        fixture.CloseListFilterPopup();

        fixture.SetTheme(ThemeChoice.Dark);
        fixture.CaptureWindow(output, "phase1-list-dark-normal.png");

        // 9. Narrow Window (560x820) Light & Dark Chat screenshots!
        fixture.SwitchToChatTab();
        fixture.SetTheme(ThemeChoice.Light);
        fixture.SetViewport(560, 820, railExpanded: false);
        Assert(chat.ChatColumnWidth >= 320 && chat.ChatColumnWidth <= chat.ActualWidth - 40,
            $"narrow chat column width out of bounds: {chat.ChatColumnWidth:F1} in {chat.ActualWidth:F1}");
        fixture.CaptureWindow(output, "phase1-chat-light-narrow.png");

        fixture.SetTheme(ThemeChoice.Dark);
        fixture.CaptureWindow(output, "phase1-chat-dark-narrow.png");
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

    private static void Drain() => Phase1MainWindowFixture.Drain();

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("ChatRedesignPhase1Checks: " + message);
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
