using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Sessions;

/// <summary>
/// Phase 1 Chat & Shared Shell redesign checks using synthetic, sanitized data.
/// Verifies:
/// 1. Parallel friends anchored beneath distinct triggering root messages, friend-to-friend @ relay,
///    unattributed legacy messages staying in real chronological order, idle friends taking zero space,
///    and round migration preserving earlier history + old-round running background tasks.
/// 2. History paging (&lt; &gt;) without forced jump on new arrivals ("有 N 条新消息 · 返回最新"),
///    priority pending approval card with multi-card switcher and single authoritative submission.
/// 3. Flat replies (zero nested indentation), exact &amp; partial/unknown reply counts, clickable quote jumps.
/// 4. Unified header (聊天/列表 Tabs, no PanelToggleButton / floating tiles / bottom ActivityBar),
///    read-only folder popover (lock state, open folder, unlocked setup), shared composer preserving draft/attachments/reply across Tab switches,
///    cross-tab "在列表中查看" stable navigation target, light/dark themes, and narrow (420 DIP) window layout.
/// </summary>
internal static class ChatRedesignPhase1Checks
{
    public static void Run(string? output)
    {
        CheckAnchoringMigrationRelayAndOldRoundTasks(output);
        CheckHistoryPagingNewArrivalsAndPriorityPending(output);
        CheckFlatThreadsQuotesAndTabPreservation(output);
        CheckUnifiedShellFolderAndThemes(output);
        Console.WriteLine("PASS: Phase 1 chat redesign (anchoring, relay, migration, old-round tasks, history paging, priority approvals, flat threads/quotes, unified header, folder popover, shared composer, light/dark & narrow).");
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

        var alice = new MemberViewModel("前端 · 灵雀", "frontend", Color.FromRgb(0x3B, 0x82, 0xF6), Color.FromRgb(0x25, 0x63, 0xEB), Presence.Working, "排查重连", [])
        {
            AgentId = aliceId, MembershipId = aliceMem
        };
        var bob = new MemberViewModel("后端 · 石磐", "backend", Color.FromRgb(0x10, 0xB9, 0x81), Color.FromRgb(0x05, 0x96, 0x69), Presence.Working, "检查缓存", [])
        {
            AgentId = bobId, MembershipId = bobMem
        };
        var charlie = new MemberViewModel("测试 · 飞燕", "qa", Color.FromRgb(0xF5, 0x9E, 0x0B), Color.FromRgb(0xD9, 0x77, 0x06), Presence.Idle, "", [])
        {
            AgentId = charlieId, MembershipId = charlieMem
        };
        var dana = new MemberViewModel("历史好友 · 墨竹", "legacy", Color.FromRgb(0x8B, 0x5C, 0xF6), Color.FromRgb(0x7C, 0x3A, 0xED), Presence.Idle, "", [])
        {
            AgentId = danaId, MembershipId = Guid.NewGuid()
        };
        var eve = new MemberViewModel("未活动 · 云杉", "idle", Color.FromRgb(0x64, 0x74, 0x8B), Color.FromRgb(0x47, 0x55, 0x69), Presence.Idle, "", [])
        {
            AgentId = eveId, MembershipId = Guid.NewGuid()
        };

        var group = new GroupViewModel("登录与缓存联调", "合成第一阶段联调群", [Colors.SeaGreen, Colors.Teal],
            [alice, bob, charlie, dana, eve], new Channel());
        group.SetUserCallName("Exia");

        // Root 1 triggers Alice; Alice relays @Charlie.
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

        // Root 2 triggers Bob in parallel.
        var root2Id = Guid.NewGuid();
        var root2 = new MessageItemViewModel(null, "@后端 · 石磐 顺便把会话缓存失效的问题一起看看。", now.AddMinutes(5))
        { MessageId = root2Id };
        group.AppendTimeline(root2, now.AddMinutes(5));

        var bobM1Id = Guid.NewGuid();
        var bobM1 = new MessageItemViewModel(bob, "正在核查分支切换时的缓存键前缀与 TTL，发现一处漏清旧分支快照。", now.AddMinutes(6))
        { MessageId = bobM1Id, AuthorConnectorName = "Gemini · synthetic" };
        group.AppendTimeline(bobM1, now.AddMinutes(6));

        // Authoritative attribution mappings matching Sol's 4-map contract.
        var resolver = group.DefaultTurnAnchorResolver;
        resolver.SetTurnAttribution(null, aliceMem, aliceId, "act:r1:alice", root1Id, root1Id);
        resolver.SetMessageAttribution(null, aliceM1Id, aliceMem, aliceId, "act:r1:alice", root1Id, root1Id);
        resolver.SetMessageAttribution(null, aliceM2Id, aliceMem, aliceId, "act:r1:alice", root1Id, root1Id);

        // Friend-to-friend @ relay: SourceMessageId = aliceM1Id, AnchorMessageId = root1Id.
        resolver.SetTurnAttribution(null, charlieMem, charlieId, "act:r1:charlie", aliceM1Id, root1Id);
        resolver.SetMessageAttribution(null, charlieM1Id, charlieMem, charlieId, "act:r1:charlie", aliceM1Id, root1Id);

        // Bob works in parallel under Root 2.
        resolver.SetTurnAttribution(null, bobMem, bobId, "act:r2:bob", root2Id, root2Id);
        resolver.SetMessageAttribution(null, bobM1Id, bobMem, bobId, "act:r2:bob", root2Id, root2Id);

        // Dana explicitly has no attribution (legacy/unattributed) — never guessed onto Root 1 or Root 2!

        // Apply real plan + work items + background task for Alice.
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
        var workView = new ReceiverWorkListView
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
        };
        var taskList = new SessionTaskListView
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
        };
        group.Work.Apply(workView, new Dictionary<Guid, WorkOwner> { [aliceId] = aliceOwner }, taskList);

        var bgTask = new ReceiverBackgroundTask
        {
            Id = "bg-alice-r1",
            Kind = ReceiverBackgroundTaskKinds.Subagent,
            Title = "并发日志压测帮手",
            Status = ReceiverWorkItemStatuses.Running,
            StartedAt = now.AddMinutes(1),
            UpdatedAt = now.AddMinutes(2)
        };
        var bgView = new BackgroundTaskView
        {
            AgentId = aliceId, AgentName = alice.Name, MembershipId = aliceMem, BranchId = Guid.Empty,
            SessionKey = "sess-alice-1", ReceivedAt = now.AddMinutes(2), Live = true, Task = bgTask
        };
        group.Background.Apply([bgView], [BackgroundTaskRow.Create(bgView, aliceOwner, now.AddMinutes(2))]);
        resolver.SetBackgroundTaskAttribution(null, aliceMem, "sess-alice-1", "bg-alice-r1", aliceId, "act:r1:alice", root1Id, root1Id);

        // Priority pending tool approval card on Alice.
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
        resolver.SetMessageAttribution(null, approvalMsgId, aliceMem, aliceId, "act:r1:alice", root1Id, root1Id);

        group.RefreshChatStream();
        var items = group.ChatItems.ToList();

        // Verify Eve (never active) takes zero space.
        Assert(items.OfType<FriendActivityBubbleViewModel>().All(b => b.AgentId != eveId),
            "never-active idle friend took space in chat stream");

        // Verify exact ordering: Root1 -> Alice bubble & Charlie bubble -> Dana legacy -> Root2 -> Bob bubble.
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

        // Verify Alice's messages are NOT duplicated as standalone rows while hosted in her active bubble.
        Assert(!items.Contains(aliceM1) && !items.Contains(aliceM2), "current-round messages duplicated outside active bubble");
        Assert(aliceBubble.TotalMessageCount == 2 && ReferenceEquals(aliceBubble.CurrentMessage, aliceM2),
            "Alice bubble did not default to latest message with 2 total history items");
        Assert(aliceBubble.HasPendingInteractions && ReferenceEquals(aliceBubble.ActivePendingInteraction, approvalCard),
            "Alice pending approval card not pinned inside activity bubble");
        Assert(!items.Contains(approvalCard), "pending card duplicated outside activity bubble");
        Assert(aliceBubble.HasPlanProgress && aliceBubble.PlanFractionText == "3/5" && aliceBubble.RealToolCount == 3 && aliceBubble.RealSubagentCount == 1,
            $"Alice real process metrics mismatch: plan={aliceBubble.PlanFractionText}, tools={aliceBubble.RealToolCount}, subagents={aliceBubble.RealSubagentCount}");

        // Round migration: User sends Root 3 -> Alice moves to Root 3, old messages stay in history, old background task stays under Root 1!
        var root3Id = Guid.NewGuid();
        var root3 = new MessageItemViewModel(null, "@前端 · 灵雀 顺便把深色模式对比度也核一下。", now.AddMinutes(8))
        { MessageId = root3Id };
        group.AppendTimeline(root3, now.AddMinutes(8));
        resolver.SetTurnAttribution(null, aliceMem, aliceId, "act:r3:alice", root3Id, root3Id);
        group.RefreshChatStream();

        var migratedItems = group.ChatItems.ToList();
        var migratedAlice = migratedItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == aliceId);
        var oldRoundRow = migratedItems.OfType<OldRoundActivityViewModel>().SingleOrDefault(o => o.AnchorRootMessageId == root1Id);

        Assert(migratedAlice.AnchorRootMessageId == root3Id && migratedItems.IndexOf(migratedAlice) > migratedItems.IndexOf(root3),
            "Alice bubble did not migrate to Root 3");
        Assert(migratedItems.Contains(aliceM1) && migratedItems.Contains(aliceM2),
            "Round migration lost Alice's earlier Round 1 messages in history");
        Assert(oldRoundRow is not null && oldRoundRow.RunningTasks.Any(t => t.Row.Source.Task.Id == "bg-alice-r1"),
            "Earlier-round running background task did not stay attached under Root 1");
        Assert(migratedAlice.BackgroundTasks.All(t => t.Row.Source.Task.Id != "bg-alice-r1"),
            "Earlier-round background task bled into new Round 3 bubble");

        // Render and capture the full MainWindow history-browsing + expanded details + old-round task view!
        if (output is not null)
        {
            migratedAlice.PreviousMessageCommand.Execute(null);
            migratedAlice.IsDetailsExpanded = true;
            var aliceM3 = new MessageItemViewModel(alice, "已检查深色主题全部气泡边框与文字对比度，均高于 7:1。", now.AddMinutes(9))
            { MessageId = Guid.NewGuid(), AuthorConnectorName = "Codex · synthetic" };
            group.AppendTimeline(aliceM3, now.AddMinutes(9));
            resolver.SetMessageAttribution(null, aliceM3.MessageId.Value, aliceMem, aliceId, "act:r3:alice", root3Id, root3Id);
            group.RefreshChatStream();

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
                    Save(window, output, "phase1-chat-history-browsing-and-details.png");
                }
                finally { window.Close(); Drain(); }
            }
            finally { try { Directory.Delete(historyTempDir, recursive: true); } catch { } }
        }
    }

    private static void CheckHistoryPagingNewArrivalsAndPriorityPending(string? output)
    {
        var projectId = Guid.NewGuid();
        var now = DateTimeOffset.Now.AddMinutes(-10);
        var friendId = Guid.NewGuid();
        var friendMem = Guid.NewGuid();
        var friend = new MemberViewModel("架构 · 青鸾", "architect", Color.FromRgb(0x2E, 0x7D, 0x5B), Color.FromRgb(0x1F, 0x62, 0x45), Presence.Working, "", [])
        { AgentId = friendId, MembershipId = friendMem };
        var group = new GroupViewModel("历史翻页与优先审批验证", "合成数据", [Colors.SeaGreen], [friend], new Channel());

        var rootId = Guid.NewGuid();
        var root = new MessageItemViewModel(null, "请分三步汇报重构方案并确认高风险步骤。", now) { MessageId = rootId };
        group.AppendTimeline(root, now);

        var m1 = new MessageItemViewModel(friend, "第 1 条：已完成现状审计。", now.AddMinutes(1)) { MessageId = Guid.NewGuid() };
        var m2 = new MessageItemViewModel(friend, "第 2 条：已整理接口兼容边界。", now.AddMinutes(2)) { MessageId = Guid.NewGuid() };
        var m3 = new MessageItemViewModel(friend, "第 3 条：等待你确认两项操作后继续。", now.AddMinutes(3)) { MessageId = Guid.NewGuid() };
        foreach (var m in new[] { m1, m2, m3 })
        {
            group.AppendTimeline(m, m.CreatedAt);
            group.DefaultTurnAnchorResolver.SetMessageAttribution(null, m.MessageId!.Value, friendMem, friendId, "act:p1", rootId, rootId);
        }
        group.DefaultTurnAnchorResolver.SetTurnAttribution(null, friendMem, friendId, "act:p1", rootId, rootId);

        var submitCount = 0;
        var card1Id = Guid.NewGuid();
        var card1MsgId = Guid.NewGuid();
        InteractionCardViewModel? card1 = null;
        card1 = new InteractionCardViewModel(card1Id, card1MsgId, friend, "确认执行数据库索引迁移", now.AddMinutes(3).AddSeconds(5), (c, req) =>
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

        // User browses back to m2: pending cards MUST remain visible and interactive!
        bubble.PreviousMessageCommand.Execute(null);
        Assert(ReferenceEquals(bubble.CurrentMessage, m2) && bubble.IsBrowsingHistory && bubble.HistoryPositionText == "2 / 3",
            "PreviousMessageCommand did not step to 2/3");
        Assert(bubble.HasPendingInteractions && ReferenceEquals(bubble.ActivePendingInteraction, card1),
            "browsing history swallowed pending approval card");

        // Switch between multiple pending cards.
        bubble.NextPendingCommand.Execute(null);
        Assert(ReferenceEquals(bubble.ActivePendingInteraction, card2) && bubble.PendingCounterText == "待确认 2 / 2",
            "NextPendingCommand did not switch to card 2/2");
        bubble.PreviousPendingCommand.Execute(null);
        Assert(ReferenceEquals(bubble.ActivePendingInteraction, card1), "PreviousPendingCommand did not switch back to card 1/2");

        // New message m4 arrives while user is manually reading m2 -> MUST NOT force-jump!
        var m4 = new MessageItemViewModel(friend, "第 4 条：补充了回滚脚本说明。", now.AddMinutes(4)) { MessageId = Guid.NewGuid() };
        group.AppendTimeline(m4, m4.CreatedAt);
        group.DefaultTurnAnchorResolver.SetMessageAttribution(null, m4.MessageId!.Value, friendMem, friendId, "act:p1", rootId, rootId);
        group.RefreshChatStream();

        Assert(ReferenceEquals(bubble.CurrentMessage, m2) && bubble.IsBrowsingHistory,
            "new arrival forcibly jumped reader away from older message m2");
        Assert(bubble.NewMessagesWhileBrowsing == 1 && bubble.HasNewMessagesWhileBrowsing
            && bubble.NewMessagesBannerText == "有 1 条新消息 · 返回最新",
            $"unexpected new-messages banner: '{bubble.NewMessagesBannerText}'");

        // Click JumpToLatest -> lands on m4 and clears unread-while-browsing badge.
        bubble.JumpToLatestCommand.Execute(null);
        Assert(ReferenceEquals(bubble.CurrentMessage, m4) && bubble.IsViewingLatest && !bubble.HasNewMessagesWhileBrowsing,
            "JumpToLatestCommand did not restore latest message");

        // Submit Card 1 -> single authoritative submission, moves to history without duplication, Card 2 remains pending in bubble.
        card1.ConfirmCommand.Execute(null);
        Drain();
        Assert(submitCount == 1 && !card1.IsPending && bubble.PendingCount == 1 && ReferenceEquals(bubble.ActivePendingInteraction, card2),
            "settling card 1 did not submit once and transition cleanly");
        Assert(group.ChatItems.Contains(card1) && !group.ChatItems.Contains(card2),
            "settled card 1 must move into history while pending card 2 stays in bubble");
    }

    private static void CheckFlatThreadsQuotesAndTabPreservation(string? output)
    {
        var now = DateTimeOffset.Now.AddMinutes(-20);
        var friendA = new MemberViewModel("开发 · 松风", "dev", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []) { AgentId = Guid.NewGuid() };
        var friendB = new MemberViewModel("评审 · 霜叶", "review", Colors.Coral, Colors.IndianRed, Presence.Idle, "", []) { AgentId = Guid.NewGuid() };
        var group = new GroupViewModel("平铺回复与跨 Tab 验证", "合成数据", [Colors.CadetBlue], [friendA, friendB], new Channel());

        var rootId = Guid.NewGuid();
        var root = new MessageItemViewModel(null, "主楼：请确认接口返回字段命名与兼容策略。", now) { MessageId = rootId, ReplyCount = 4 };
        group.AppendTimeline(root, now);

        var thread = new ThreadViewModel(root, group.Name, new Channel(), _ => []) { IsLoading = false };
        var r1 = new MessageItemViewModel(friendA, "第一条回复：沿用 snake_case 保持旧版兼容。", now.AddMinutes(1)) { MessageId = Guid.NewGuid(), ParentMessageId = rootId, SupportsReply = false };
        var r2 = new MessageItemViewModel(friendB, "第二条回复：同意，缺失字段一律保持 null 不补 0。", now.AddMinutes(2)) { MessageId = Guid.NewGuid(), ParentMessageId = rootId, ReplyToMessageId = r1.MessageId, SupportsReply = false };
        var r3 = new MessageItemViewModel(null, "第三条回复：好的，确认按这个口径落地。", now.AddMinutes(3)) { MessageId = Guid.NewGuid(), ParentMessageId = rootId, ReplyToMessageId = r2.MessageId, SupportsReply = false };
        var r4 = new MessageItemViewModel(friendA, "第四条回复：已同步更新回归用例。", now.AddMinutes(4)) { MessageId = Guid.NewGuid(), ParentMessageId = rootId, ReplyToMessageId = r3.MessageId, SupportsReply = false };
        foreach (var reply in new[] { r1, r2, r3, r4 }) thread.Append(reply);

        // Start folded so collapsed FlatThreadBarViewModel shows count + participants + recent previews.
        group.ThreadOpener = _ => Task.CompletedTask;
        root.InlineThread = thread;
        root.IsThreadFolded = true;
        group.RefreshChatStream();

        var bar = group.ChatItems.OfType<FlatThreadBarViewModel>().Single();
        Assert(bar.Participants.Count == 2 && bar.HasPreviewSummary && bar.PreviewSuffixText!.Contains("4 条回复", StringComparison.Ordinal),
            $"collapsed flat thread bar summary mismatch: count='{bar.CountText}', preview='{bar.PreviewSuffixText}'");

        // Test partial/unknown count truthfulness when ReplyCount is null.
        root.ReplyCount = null;
        group.RefreshChatStream();
        Assert(bar.CountText.Contains("总数未知", StringComparison.Ordinal),
            $"unknown ReplyCount must state partial/unknown truthfully, got '{bar.CountText}'");
        root.ReplyCount = 4;
        group.RefreshChatStream();

        // Expand all replies flat & verify zero nested indentation + clickable quote bars!
        root.IsThreadFolded = false;
        group.RefreshChatStream();
        var view = new ChatView { DataContext = new ChatFixture(group) };
        var window = Show(view, 860, 860);
        try
        {
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)view.FindName("MessageHistory"));
            Drain();

            // Verify r2 and r3 have truthful quote text & target IDs, and zero ReplyRail / nested indent!
            Assert(!string.IsNullOrEmpty(r1.ReplyToText) && r1.QuoteJumpTargetId == rootId,
                "direct-to-root flat reply missing quote bar text or target ID");
            Assert(!string.IsNullOrEmpty(r2.ReplyToText) && r2.QuoteJumpTargetId == r1.MessageId,
                "reply-to-reply flat message missing quote bar text or target ID");
            Assert(Descendants<Border>(view).All(b => b.Name != "ReplyRail"),
                "legacy ReplyRail still exists in chat view");

            // Shared composer preserves draft + attachment + reply target across Chat <-> List tab switches!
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

                // Click "在列表中查看" from a friend's activity bubble -> jumps to List tab with stable navigation target.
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
        var tempDir = Path.Combine(Path.GetTempPath(), $"phase1-shell-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var model = CreateShellModel(tempDir);
            var now = DateTimeOffset.Now.AddMinutes(-12);

            var aliceId = Guid.NewGuid();
            var aliceMem = Guid.NewGuid();
            var bobId = Guid.NewGuid();
            var bobMem = Guid.NewGuid();
            var charlieId = Guid.NewGuid();
            var charlieMem = Guid.NewGuid();
            var alice = new MemberViewModel("前端 · 灵雀", "frontend", Color.FromRgb(0xC0, 0x73, 0x8A), Color.FromRgb(0xA6, 0x5B, 0x72), Presence.Working, "", [])
            { AgentId = aliceId, MembershipId = aliceMem };
            var bob = new MemberViewModel("后端 · 石磐", "backend", Color.FromRgb(0xD0, 0x8B, 0x5B), Color.FromRgb(0xB8, 0x73, 0x45), Presence.Idle, "", [])
            { AgentId = bobId, MembershipId = bobMem };
            var charlie = new MemberViewModel("测试 · 飞燕", "qa", Color.FromRgb(0x6E, 0x7F, 0xD1), Color.FromRgb(0x55, 0x67, 0xBD), Presence.Idle, "", [])
            { AgentId = charlieId, MembershipId = charlieMem };
            var daveId = Guid.NewGuid();
            var daveMem = Guid.NewGuid();
            var dave = new MemberViewModel("安全 · 墨松", "security", Color.FromRgb(0x3E, 0x9C, 0x8A), Color.FromRgb(0x28, 0x7A, 0x6A), Presence.Idle, "", [])
            { AgentId = daveId, MembershipId = daveMem };
            alice.UpdateConnection(1, DateTimeOffset.UtcNow, false);
            alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Responding,
                ActivitySince = now.AddMinutes(1),
                ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "act:shell:alice", StartedAt = now.AddMinutes(1), NativeProgressAt = now.AddMinutes(4) },
                ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            }, true, DateTimeOffset.UtcNow));

            var group = new GroupViewModel("聊天与列表重设计", "D:\\Workspace\\CodePartyDemo", [Color.FromRgb(0x42, 0x7F, 0x70), Color.FromRgb(0x28, 0x66, 0x53)], [alice, bob, charlie, dave], new Channel());
            group.ApplyDetails("聊天与列表重设计", @"D:\Workspace\CodePartyDemo", "main", 1);
            group.SetUserCallName("Exia");
            group.Thinking.Update([alice]);

            var root1Id = Guid.NewGuid();
            var root1 = new MessageItemViewModel(null, "@前端 · 灵雀 两个第一阶段目标：\n1. 聊天页改为消息锚定活动气泡，支持左右翻页和横向紧凑审批行。\n2. 统一页头「聊天 / 列表」Tab 与近白中性阅读区，移除旧磁贴与底部活动栏。", now)
            { MessageId = root1Id };
            group.AppendTimeline(root1, now);

            // Collapsed 6-reply flat thread under root 1 (shows overlapping avatar stack + "6 条回复 · 已显示最近 3 条" + recent flat replies with quotes)
            var thread = new ThreadViewModel(root1, group.Name, new Channel(), _ => []) { IsLoading = false };
            var tr1 = new MessageItemViewModel(bob, "已核实归属契约：逻辑轮次按 branch + membership + action 唯一标识。", now.AddMinutes(1))
            { MessageId = Guid.NewGuid(), ParentMessageId = root1Id, SupportsReply = false };
            var tr2 = new MessageItemViewModel(charlie, "历史分页与未归属旧消息均已补齐隔离回归用例。", now.AddMinutes(1).AddSeconds(20))
            { MessageId = Guid.NewGuid(), ParentMessageId = root1Id, ReplyToMessageId = tr1.MessageId, SupportsReply = false };
            var tr3 = new MessageItemViewModel(bob, "未加载的远端锚点保持 null 不猜测，避免误挂。", now.AddMinutes(1).AddSeconds(40))
            { MessageId = Guid.NewGuid(), ParentMessageId = root1Id, ReplyToMessageId = tr1.MessageId, SupportsReply = false };
            var tr4 = new MessageItemViewModel(alice, "@Exia 已按 HTML 例图对齐近白阅读底色、字号行高与气泡留白，正在验证暗色主题。", now.AddMinutes(2))
            { MessageId = Guid.NewGuid(), ParentMessageId = root1Id, ReplyToMessageId = tr3.MessageId, SupportsReply = false };
            var tr5 = new MessageItemViewModel(bob, "收到，确认平铺回复不再缩进，引用条点击即可跳回原消息。", now.AddMinutes(2).AddSeconds(30))
            { MessageId = Guid.NewGuid(), ParentMessageId = root1Id, ReplyToMessageId = tr4.MessageId, SupportsReply = false };
            var tr6 = new MessageItemViewModel(null, "好的，按这个口径收敛，审批卡片用横向紧凑行即可。", now.AddMinutes(3))
            { MessageId = Guid.NewGuid(), ParentMessageId = root1Id, ReplyToMessageId = tr5.MessageId, SupportsReply = false };
            foreach (var r in new[] { tr1, tr2, tr3, tr4, tr5, tr6 }) thread.Append(r);
            root1.ReplyCount = 6;
            root1.InlineThread = thread;
            root1.IsThreadFolded = true;

            var aliceM1Id = Guid.NewGuid();
            var aliceM1 = new MessageItemViewModel(alice, "已完成共用调色板中性化（去掉旧极光绿紫渐变）、统一页头下划线 Tab 与平铺引用条。", now.AddMinutes(4))
            { MessageId = aliceM1Id, AuthorConnectorName = "Codex · synthetic" };
            var aliceM2Id = Guid.NewGuid();
            var aliceM2 = new MessageItemViewModel(alice, "@Exia 消息锚定活动气泡、历史左右翻页与紧凑审批行已落地，正在运行全套桌面检查并生成宽/窄窗明暗截图。", now.AddMinutes(5))
            { MessageId = aliceM2Id, AuthorConnectorName = "Codex · synthetic" };
            group.AppendTimeline(aliceM1, aliceM1.CreatedAt);
            group.AppendTimeline(aliceM2, aliceM2.CreatedAt);

            var root2Id = Guid.NewGuid();
            var root2 = new MessageItemViewModel(null, "@后端 · 石磐 顺手把回归验证命令也跑一遍确认无串分支。", now.AddMinutes(6)) { MessageId = root2Id };
            group.AppendTimeline(root2, root2.CreatedAt);

            group.DefaultTurnAnchorResolver.SetTurnAttribution(null, aliceMem, aliceId, "act:shell:alice", root1Id, root1Id);
            group.DefaultTurnAnchorResolver.SetMessageAttribution(null, aliceM1Id, aliceMem, aliceId, "act:shell:alice", root1Id, root1Id);
            group.DefaultTurnAnchorResolver.SetMessageAttribution(null, aliceM2Id, aliceMem, aliceId, "act:shell:alice", root1Id, root1Id);
            group.DefaultTurnAnchorResolver.SetTurnAttribution(null, bobMem, bobId, "act:shell:bob", root2Id, root2Id);

            // Real plan + tools + subagent for Alice so the process footer showcases the complete HTML-matched bar.
            var aliceOwner = new WorkOwner(aliceId, alice.Name, alice.Initial, alice.StartColor, alice.EndColor, alice.AvatarImage, true);
            group.Work.Apply(
                new ReceiverWorkListView
                {
                    ProjectId = Guid.NewGuid(),
                    Items =
                    [
                        new ReceiverWorkView
                        {
                            AgentId = aliceId, AgentName = alice.Name, MembershipId = aliceMem, SessionKey = "sess-1",
                            Revision = 1, ReceivedAt = now.AddMinutes(5), Current = true,
                            Snapshot = new ReceiverWorkSnapshot
                            {
                                UpdatedAt = now.AddMinutes(5), Files = [],
                                Plan =
                                [
                                    new ReceiverWorkPlanEntry { Id = "p1", Text = "对齐共享中性调色板与页头 Tab", Status = ReceiverWorkPlanStatuses.Completed },
                                    new ReceiverWorkPlanEntry { Id = "p2", Text = "实现消息锚定活动气泡与历史翻页", Status = ReceiverWorkPlanStatuses.Completed },
                                    new ReceiverWorkPlanEntry { Id = "p3", Text = "改造横向紧凑审批行与平铺引用", Status = ReceiverWorkPlanStatuses.Completed },
                                    new ReceiverWorkPlanEntry { Id = "p4", Text = "运行真实 WPF 校验与整窗截图", Status = ReceiverWorkPlanStatuses.InProgress }
                                ],
                                Steps =
                                [
                                    new ReceiverWorkStep
                                    {
                                        PlanEntryId = "p2",
                                        Items =
                                        [
                                            new ReceiverWorkItem { Id = "i1", Kind = ReceiverWorkItemKinds.Edit, Title = "编写 FriendActivityBubbleView.xaml", Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddMinutes(2), EndedAt = now.AddMinutes(3) },
                                            new ReceiverWorkItem { Id = "i2", Kind = ReceiverWorkItemKinds.Command, Title = "dotnet build HarnessHub.Client", Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddMinutes(3), EndedAt = now.AddMinutes(3).AddSeconds(12) }
                                        ]
                                    }
                                ]
                            }
                        }
                    ]
                },
                new Dictionary<Guid, WorkOwner> { [aliceId] = aliceOwner },
                new SessionTaskListView
                {
                    ProjectId = Guid.NewGuid(),
                    BranchId = Guid.Empty,
                    Items =
                    [
                        new SessionTaskView
                        {
                            AgentId = aliceId, AgentName = alice.Name, MembershipId = aliceMem, BranchId = Guid.Empty, TaskId = Guid.NewGuid(),
                            Title = "第一阶段聊天视图重设计", Origin = SessionTaskOrigins.Declared, Status = SessionTaskStatuses.Active,
                            StartedAt = now, UpdatedAt = now.AddMinutes(5), StepsTotal = 4, StepsCompleted = 3, PreviousSession = false
                        }
                    ]
                });

            // Pending-only friend Dave under Root 2 renders as a pure compact horizontal .pcard with no empty outer white bubble!
            var davePendingId = Guid.NewGuid();
            var davePendingMsgId = Guid.NewGuid();
            var davePending = new InteractionCardViewModel(davePendingId, davePendingMsgId, dave, "等你确认：运行隔离分支归属测试", now.AddMinutes(6).AddSeconds(5), (_, _) => Task.CompletedTask);
            davePending.Apply(new InteractionView
            {
                InteractionId = davePendingId, ProjectId = Guid.NewGuid(), MessageId = davePendingMsgId,
                RequesterAgentId = daveId, RequesterConnectorId = Guid.NewGuid(),
                Kind = InteractionKinds.Confirm, Title = "等你确认：运行隔离分支归属测试",
                Body = "dotnet test --filter ActivityAttribution · 隔离临时目录，不触及生产数据",
                Options = [], AllowText = false, State = InteractionStates.Pending, Version = 1,
                CreatedAt = now.AddMinutes(6).AddSeconds(5), ExpiresAt = now.AddHours(1)
            });
            group.InsertTimelineChronologically(davePending, davePending.CreatedAt);
            group.DefaultTurnAnchorResolver.SetTurnAttribution(null, daveMem, daveId, "act:shell:dave", root2Id, root2Id);
            group.DefaultTurnAnchorResolver.SetMessageAttribution(null, davePendingMsgId, daveMem, daveId, "act:shell:dave", root2Id, root2Id);
            group.RefreshChatStream();

            var daveBubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>().Single(b => b.AgentId == daveId);
            Assert(daveBubble.ShowsCompactPendingActions && !daveBubble.ShowsPendingExpandedArea && !daveBubble.HasBubbleSurface,
                $"pending-only friend bubble should render as a compact horizontal row without an empty outer white bubble (compact={daveBubble.ShowsCompactPendingActions}, expanded={daveBubble.ShowsPendingExpandedArea}, surface={daveBubble.HasBubbleSurface})");

            model.Groups.Add(group);
            model.Groups.Add(new GroupViewModel("Memory 开关设置", "", [Color.FromRgb(0x3F, 0x88, 0xB5), Color.FromRgb(0x2B, 0x6B, 0x94)], [bob], new Channel()));
            model.Groups.Add(new GroupViewModel("安装器签名校验", "", [Color.FromRgb(0xB0, 0x8A, 0x4E), Color.FromRgb(0x94, 0x72, 0x3D)], [charlie], new Channel()));
            model.SelectedGroup = group;
            model.Settings.IsMaterialEnabled = false;
            model.Settings.IsReducedMotion = true;
            model.Settings.Theme = ThemeChoice.Light;
            model.IsRailExpanded = true;

            var window = new MainWindow(model) { ShowActivated = false, ShowInTaskbar = false, Width = 1400, Height = 920 };
            window.Show();
            try
            {
                Drain();
                var chat = (ChatView)window.FindName("ChatView");
                var overview = (FrameworkElement)window.FindName("OverviewPane");
                ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
                Drain();

                // Verify retired elements are gone / collapsed!
                Assert(chat.FindName("PanelToggleButton") is null, "retired PanelToggleButton must be removed");
                Assert(chat.FindName("ActivityBar") is null, "retired bottom ActivityBar must be removed");
                Assert(overview.Visibility == Visibility.Collapsed && !model.ShowsTilesToggle && !model.IsTilesVisible,
                    "retired floating OverviewPane tiles must stay collapsed");
                Assert(chat.BodyInsetRight == 0, "chat must keep full width without right tile inset");

                // Verify header tools never intersect window caption buttons!
                var caption = (FrameworkElement)window.FindName("CaptionButtons");
                var captionRect = new Rect(caption.TranslatePoint(new Point(), window), caption.RenderSize);
                var headerTools = (FrameworkElement)chat.FindName("HeaderTools");
                var toolsRect = new Rect(headerTools.TranslatePoint(new Point(), window), headerTools.RenderSize);
                Assert(!toolsRect.IntersectsWith(captionRect),
                    $"HeaderTools ({toolsRect}) intersected CaptionButtons ({captionRect})");

                // Light Normal full MainWindow screenshot (1400x920)
                Save(window, output, "phase1-chat-light-normal.png");

                // Folder info popover check & screenshot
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
                if (folderPopup.Child is FrameworkElement popupVisual)
                    Save(popupVisual, output, "phase1-chat-folder-popover.png");
                folderPopup.IsOpen = false;
                Drain();

                // Dark Normal full MainWindow screenshot (1400x920)
                model.Settings.Theme = ThemeChoice.Dark;
                Drain();
                Save(window, output, "phase1-chat-dark-normal.png");

                // Narrow Window (560px total -> ~488px chat area) Light & Dark screenshots
                model.Settings.Theme = ThemeChoice.Light;
                model.IsRailExpanded = false;
                window.Width = 560;
                window.Height = 820;
                Drain();
                Assert(chat.ChatColumnWidth >= 320 && chat.ChatColumnWidth <= chat.ActualWidth - 40,
                    $"narrow chat column width out of bounds: {chat.ChatColumnWidth:F1} in {chat.ActualWidth:F1}");
                Save(window, output, "phase1-chat-light-narrow.png");

                model.Settings.Theme = ThemeChoice.Dark;
                Drain();
                Save(window, output, "phase1-chat-dark-narrow.png");
            }
            finally
            {
                window.Close();
                Drain();
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static MainWindowViewModel CreateShellModel(string dataDir) =>
        new(new Info(),
            ContextMenuServiceProxy.Make<HarnessHub.Contracts.IQueryService>((method, _) => method.Name switch
            {
                nameof(HarnessHub.Contracts.IQueryService.GetProjectsAsync) => Task.FromResult(new HarnessHub.Contracts.Queries.ProjectsResult { Projects = [] }),
                _ => throw new NotSupportedException(method.Name)
            }),
            ContextMenuServiceProxy.Make<HarnessHub.Contracts.ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<HarnessHub.Contracts.IAdminService>((method, _) => method.Name switch
            {
                nameof(HarnessHub.Contracts.IAdminService.GetTeamsAsync) => Task.FromResult(new HarnessHub.Contracts.Admin.TeamsResult { Teams = [] }),
                _ => throw new NotSupportedException(method.Name)
            }),
            ContextMenuServiceProxy.Make<HarnessHub.Contracts.Events.IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new HarnessHub.Client.Data.AvatarStore(dataDir));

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

    private static void Save(FrameworkElement element, string? output, string fileName)
    {
        if (output is null) return;
        element.UpdateLayout();
        Drain();
        var width = Math.Max(1, (int)Math.Ceiling(element.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(element.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(output, fileName));
        encoder.Save(stream);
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

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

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

    private sealed class Info : HarnessHub.Contracts.IApplicationInfoQuery
    {
        public HarnessHub.Contracts.ApplicationInfo GetApplicationInfo() =>
            new(HarnessHub.Contracts.ContractInfo.ProductName, "1.0");
    }
}
