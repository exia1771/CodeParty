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
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Sessions;
using HarnessHub.Contracts.Telemetry;

/// <summary>
/// Shared Phase 1 production <see cref="MainWindow"/> synthetic fixture for both Chat Mode and List Mode.
/// Uses an isolated temporary data directory and in-memory <see cref="ServiceGateway"/> implementing real
/// <see cref="IAdminService.GetActivityAttributionsAsync"/>, <see cref="IAdminService.GetTimelineActivitiesAsync"/>,
/// <see cref="IAdminService.GetRouteModelSettingsAsync"/>, and branch metadata so all retained shell/composer
/// controls (model/reasoning, permissions, broadcast, attachments, send, folder lock, chat/list tabs, list filter)
/// are exercised on the real production <see cref="MainWindow"/> without touching user data.
/// </summary>
internal sealed class Phase1MainWindowFixture : IDisposable
{
    private readonly string dataDir;
    private readonly List<IDisposable> disposables = [];
    private bool disposed;

    private Phase1MainWindowFixture(
        string dataDir,
        MainWindow window,
        MainWindowViewModel shell,
        GroupViewModel group,
        ChatView chatView,
        ServiceGateway gateway,
        ActivityAttributionLoader attributionLoader,
        ChatActivitySnapshotLoader snapshotLoader,
        TimelineActivitiesViewModel timelineActivities,
        Guid projectId,
        Guid branchId,
        MemberViewModel alice,
        MemberViewModel bob,
        MemberViewModel charlie,
        MemberViewModel dave,
        MessageItemViewModel root1,
        MessageItemViewModel root2,
        MessageItemViewModel directReplyToRoot1,
        MessageItemViewModel topicOnlyReply,
        InteractionCardViewModel pendingApproval,
        InteractionCardViewModel offPagePendingApproval,
        Func<int> approvalConfirmCount)
    {
        this.dataDir = dataDir;
        Window = window;
        Shell = shell;
        Group = group;
        ChatView = chatView;
        Gateway = gateway;
        AttributionLoader = attributionLoader;
        SnapshotLoader = snapshotLoader;
        TimelineActivities = timelineActivities;
        ProjectId = projectId;
        BranchId = branchId;
        Alice = alice;
        Bob = bob;
        Charlie = charlie;
        Dave = dave;
        Root1 = root1;
        Root2 = root2;
        DirectReplyToRoot1 = directReplyToRoot1;
        TopicOnlyReply = topicOnlyReply;
        PendingApproval = pendingApproval;
        OffPagePendingApproval = offPagePendingApproval;
        GetApprovalConfirmCount = approvalConfirmCount;
    }

    public MainWindow Window { get; }
    public MainWindowViewModel Shell { get; }
    public GroupViewModel Group { get; }
    public ChatView ChatView { get; }
    public ChatListView ListSurface => (ChatListView)ChatView.FindName("ListSurface");
    public ServiceGateway Gateway { get; }
    public ActivityAttributionLoader AttributionLoader { get; }
    public ChatActivitySnapshotLoader SnapshotLoader { get; }
    public TimelineActivitiesViewModel TimelineActivities { get; }
    public Guid ProjectId { get; }
    public Guid BranchId { get; }
    public MemberViewModel Alice { get; }
    public MemberViewModel Bob { get; }
    public MemberViewModel Charlie { get; }
    public MemberViewModel Dave { get; }
    public MessageItemViewModel Root1 { get; }
    public MessageItemViewModel Root2 { get; }
    public MessageItemViewModel DirectReplyToRoot1 { get; }
    public MessageItemViewModel TopicOnlyReply { get; }
    public InteractionCardViewModel PendingApproval { get; }
    public InteractionCardViewModel OffPagePendingApproval { get; }
    public Func<int> GetApprovalConfirmCount { get; }
    public Action ConfirmThoughtSwitchOff { get; private init; } = null!;
    public Action ConfirmPause { get; private init; } = null!;
    public Func<bool> ResumedSameTurn { get; private init; } = null!;

    /// <summary>
    /// Creates and shows a real production <see cref="MainWindow"/> populated with sanitized synthetic Phase 1
    /// data where two different friends are anchored beneath two distinct user messages in the same viewport,
    /// attribution flows through <see cref="IAdminService.GetActivityAttributionsAsync"/>, and all composer/list
    /// controls are live and interactive.
    /// </summary>
    public static Phase1MainWindowFixture Open(
        double width = 1400,
        double height = 1020,
        ThemeChoice theme = ThemeChoice.Light,
        bool railExpanded = true,
        bool currentActivity = false)
    {
        var dataDir = Path.Combine(Path.GetTempPath(), $"phase1-mainwindow-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);

        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var now = DateTimeOffset.Now.AddMinutes(-10);

        var aliceId = Guid.NewGuid();
        var aliceMem = Guid.NewGuid();
        var aliceConn = Guid.NewGuid();
        var bobId = Guid.NewGuid();
        var bobMem = Guid.NewGuid();
        var bobConn = Guid.NewGuid();
        var charlieId = Guid.NewGuid();
        var charlieMem = Guid.NewGuid();
        var daveId = Guid.NewGuid();
        var daveMem = Guid.NewGuid();

        var aliceR1EventId = Guid.NewGuid();
        var aliceR2EventId = Guid.NewGuid();
        var bobActionEventId = Guid.NewGuid();
        var daveActionEventId = Guid.NewGuid();
        var aliceR1ActionId = ReceiverKeys.ActionId(aliceR1EventId);
        var aliceR2ActionId = ReceiverKeys.ActionId(aliceR2EventId);
        var bobActionId = ReceiverKeys.ActionId(bobActionEventId);
        var daveActionId = ReceiverKeys.ActionId(daveActionEventId);
        var aliceExecId = Guid.NewGuid();
        var bobExecId = Guid.NewGuid();
        var aliceInstanceId = Guid.NewGuid();
        var bobInstanceId = Guid.NewGuid();

        var alice = new MemberViewModel("前端 · 灵雀", "frontend", Color.FromRgb(0xC0, 0x73, 0x8A), Color.FromRgb(0xA6, 0x5B, 0x72), Presence.Working, "", [])
        {
            AgentId = aliceId, MembershipId = aliceMem, ParticipationConnectorId = aliceConn
        };
        var bob = new MemberViewModel("后端 · 石磐", "backend", Color.FromRgb(0x3B, 0x82, 0xF6), Color.FromRgb(0x25, 0x63, 0xEB), Presence.Working, "", [])
        {
            AgentId = bobId, MembershipId = bobMem, ParticipationConnectorId = bobConn
        };
        var charlie = new MemberViewModel("测试 · 飞燕", "qa", Color.FromRgb(0x6E, 0x7F, 0xD1), Color.FromRgb(0x55, 0x67, 0xBD), Presence.Idle, "", [])
        {
            AgentId = charlieId, MembershipId = charlieMem
        };
        var dave = new MemberViewModel("安全 · 墨松", "security", Color.FromRgb(0x3E, 0x9C, 0x8A), Color.FromRgb(0x28, 0x7A, 0x6A), Presence.Waiting, "", [])
        {
            AgentId = daveId, MembershipId = daveMem
        };

        var aliceActiveTurn = new ReceiverActiveTurn
        {
            ExecutionId = aliceExecId,
            ActionId = aliceR2ActionId,
            StartedAt = now.AddMinutes(5),
            NativeProgressAt = now.AddMinutes(7)
        };
        var bobActiveTurn = new ReceiverActiveTurn
        {
            ExecutionId = bobExecId,
            ActionId = bobActionId,
            StartedAt = now.AddMinutes(1),
            NativeProgressAt = now.AddMinutes(6)
        };

        var aliceStatusView = new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Responding,
            ActivitySince = now.AddMinutes(5),
            ReceiverInstanceId = aliceInstanceId,
            Receiver = new ReceiverIdentity
            {
                Implementation = "codex-app-server",
                ImplementationVersion = "1.0",
                ProfileId = "codex-app-server",
                ProfileVersion = "1",
                Transport = "http"
            },
            ActiveTurn = aliceActiveTurn,
            ReportedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            Capabilities = new Dictionary<string, ReceiverCapability>
            {
                [ReceiverCapabilityKeys.TurnControls] = new() { State = ReceiverCapabilityStates.Supported }
            },
            Runtime = new ReceiverRuntime
            {
                ObservedAt = DateTimeOffset.UtcNow,
                Model = new RuntimeModel { Id = "gpt-5.4", Basis = ModelBasis.Effective },
                Context = new ReceiverRuntimeContext
                {
                    UsedTokens = new CounterValue { Value = 64_000, Quality = MetricQuality.Reported, Source = "synthetic" },
                    WindowTokens = new WindowValue { Value = 100_000, Quality = MetricQuality.Reported },
                    Basis = ContextBasis.ExactWindow
                },
                Usage = new ReceiverRuntimeUsage
                {
                    Coverage = "self",
                    InputTokens = new CounterValue { Value = 20000, Quality = MetricQuality.Reported, Source = "synthetic" },
                    CachedInputTokens = new CounterValue { Value = 12400, Quality = MetricQuality.Reported, Source = "synthetic" },
                    OutputTokens = new CounterValue { Value = 1200, Quality = MetricQuality.Reported, Source = "synthetic" },
                    ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unknown }
                },
                OutputThroughput = new ReceiverOutputThroughput
                {
                    SampleId = "syn-alice-r2",
                    TimingBasis = ReceiverTimingBases.TurnElapsed,
                    Scope = ReceiverThroughputScopes.Turn,
                    TokenBasis = ReceiverTokenBases.VisibleOutput,
                    OutputTokens = new CounterValue { Value = 860, Quality = MetricQuality.Reported, Source = "synthetic" },
                    ElapsedMs = new CounterValue { Value = 10_000, Quality = MetricQuality.Reported, Source = "synthetic" }
                }
            }
        };
        var bobStatusView = new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Responding,
            ActivitySince = now.AddMinutes(1),
            ReceiverInstanceId = bobInstanceId,
            ActiveTurn = bobActiveTurn,
            ReportedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            Capabilities = new Dictionary<string, ReceiverCapability>
            {
                [ReceiverCapabilityKeys.TurnControls] = new() { State = ReceiverCapabilityStates.Supported }
            },
            Runtime = new ReceiverRuntime
            {
                ObservedAt = DateTimeOffset.UtcNow,
                Model = new RuntimeModel { Id = "claude-sonnet-4.6", Basis = ModelBasis.Effective },
                Context = new ReceiverRuntimeContext
                {
                    UsedTokens = new CounterValue { Value = 42_000, Quality = MetricQuality.Reported, Source = "synthetic" },
                    WindowTokens = new WindowValue { Value = 100_000, Quality = MetricQuality.Reported },
                    Basis = ContextBasis.ExactWindow
                },
                OutputThroughput = new ReceiverOutputThroughput
                {
                    SampleId = "syn-bob-r1",
                    TimingBasis = ReceiverTimingBases.TurnElapsed,
                    Scope = ReceiverThroughputScopes.Turn,
                    TokenBasis = ReceiverTokenBases.VisibleOutput,
                    OutputTokens = new CounterValue { Value = 680, Quality = MetricQuality.Estimated, Source = "synthetic" },
                    ElapsedMs = new CounterValue { Value = 10_000, Quality = MetricQuality.Estimated, Source = "synthetic" }
                }
            }
        };

        alice.UpdateConnection(1, DateTimeOffset.UtcNow, false);
        alice.UpdateReceiver(ReceiverStatusViewModel.From(aliceStatusView, true, DateTimeOffset.UtcNow));

        bob.UpdateConnection(1, DateTimeOffset.UtcNow, false);
        bob.UpdateReceiver(ReceiverStatusViewModel.From(bobStatusView, true, DateTimeOffset.UtcNow));

        var root1Id = Guid.NewGuid();
        var root1 = new MessageItemViewModel(null, "@前端 · 灵雀 @后端 · 石磐 排查登录重连竞态与分支缓存失效。", now)
        { MessageId = root1Id };

        // Round 1 (Alice historical snapshot under Root 1 + Bob still live in place under Root 1).
        var aliceR1M1Id = Guid.NewGuid();
        var aliceR1M1 = new MessageItemViewModel(alice, "已定位令牌并发刷新竞态，先隔离旧轮重连退避逻辑。", now.AddMinutes(2))
        {
            MessageId = aliceR1M1Id,
            ReplyToMessageId = root1Id,
            ReplyToText = "回复 Exia：@前端 · 灵雀 @后端 · 石磐 排查登录重连竞态…",
            AuthorConnectorName = "Codex · synthetic"
        };
        var aliceR1M2Id = Guid.NewGuid();
        var aliceR1M2 = new MessageItemViewModel(alice, "@Exia 第一轮补丁与中性底色已就绪，后台压测仍在跑。", now.AddMinutes(3))
        { MessageId = aliceR1M2Id, AuthorConnectorName = "Codex · synthetic" };

        var bobM1Id = Guid.NewGuid();
        var bobM1 = new MessageItemViewModel(bob, "已复现旧分支缓存未按 branch_id 清理，正在补回归断言。", now.AddMinutes(4))
        { MessageId = bobM1Id, AuthorConnectorName = "Claude · synthetic" };

        // Exia follows up with Alice -> Alice Round 2 live bubble anchors under Root 2 while Round 1 snapshot stays under Root 1 and Bob stays in place!
        var root2Id = Guid.NewGuid();
        var root2 = new MessageItemViewModel(null, "@前端 · 灵雀 补齐气泡导航与收窄输入卡；@安全 · 墨松 确认审批。", now.AddMinutes(5))
        { MessageId = root2Id };

        var aliceR2M1Id = Guid.NewGuid();
        var aliceR2M1 = new MessageItemViewModel(alice, "已把快捷定位移到正文下方，可以直接跳到任意一条消息。", now.AddMinutes(6))
        {
            MessageId = aliceR2M1Id,
            ReplyToMessageId = root2Id,
            ReplyToText = "回复 Exia：@前端 · 灵雀 补齐气泡导航与收窄输入卡…",
            AuthorConnectorName = "Codex · synthetic"
        };

        var aliceR2SettledCardId = Guid.NewGuid();
        var aliceR2SettledCardMsgId = Guid.NewGuid();
        var aliceR2SettledCard = new InteractionCardViewModel(aliceR2SettledCardId, aliceR2SettledCardMsgId, alice, "确认迁移活动指标与收窄输入卡", now.AddMinutes(6).AddSeconds(20), (_, _) => Task.CompletedTask);
        aliceR2SettledCard.Apply(new InteractionView
        {
            InteractionId = aliceR2SettledCardId,
            ProjectId = projectId,
            MessageId = aliceR2SettledCardMsgId,
            RequesterAgentId = aliceId,
            RequesterConnectorId = aliceConn,
            Kind = InteractionKinds.Confirm,
            Title = "确认迁移活动指标与收窄输入卡",
            Body = "宽窗输入卡居中收窄至 700 DIP，历史快照不借用实时指标。",
            Options = [],
            AllowText = false,
            State = InteractionStates.Answered,
            DeliveryState = InteractionDeliveryStates.Applied,
            Response = new InteractionResponseView { Decision = InteractionDecisions.Confirm, OptionIds = [], AnsweredBy = "local_user", AnsweredAt = now.AddMinutes(6).AddSeconds(30) },
            Version = 2,
            CreatedAt = now.AddMinutes(6).AddSeconds(20),
            ExpiresAt = now.AddHours(1)
        });

        var aliceR2M2Id = Guid.NewGuid();
        var aliceR2M2 = new MessageItemViewModel(alice, "@Exia 已接通上下文环、速率口径与停止图标，正在跑整窗回归。", now.AddMinutes(7))
        { MessageId = aliceR2M2Id, AuthorConnectorName = "Codex · synthetic" };

        // Topic-only reply inside Root 1's thread (ParentMessageId only, no ReplyToMessageId):
        // must NOT match "仅看涉及我" by thread membership alone and must NOT render a quote capsule.
        var topicOnlyReplyId = Guid.NewGuid();
        var topicOnlyReply = new MessageItemViewModel(charlie, "补充说明：已核对 12 组并发刷新边界场景，待补丁落盘后复跑。", now.AddMinutes(3).AddSeconds(30))
        {
            MessageId = topicOnlyReplyId,
            ParentMessageId = root1Id,
            ReplyToMessageId = null,
            AuthorConnectorName = "Claude · synthetic"
        };

        var davePendingId = Guid.NewGuid();
        var davePendingMsgId = Guid.NewGuid();
        var daveConnectorId = Guid.NewGuid();
        var davePendingAnswered = false;
        var approvalConfirmCount = 0;
        InteractionCardViewModel davePending = null!;
        davePending = new InteractionCardViewModel(
            davePendingId,
            davePendingMsgId,
            dave,
            "等你确认：运行隔离分支归属测试",
            now.AddMinutes(7).AddSeconds(10),
            (_, command) =>
            {
                if (string.Equals(command.Decision, InteractionDecisions.Confirm, StringComparison.Ordinal))
                {
                    approvalConfirmCount++;
                    davePendingAnswered = true;
                    davePending.Apply(new InteractionView
                    {
                        InteractionId = davePendingId,
                        ProjectId = projectId,
                        MessageId = davePendingMsgId,
                        RequesterAgentId = daveId,
                        RequesterConnectorId = daveConnectorId,
                        Kind = InteractionKinds.Confirm,
                        Title = "等你确认：运行隔离分支归属测试",
                        Body = "**执行命令**：`dotnet test --filter ActivityAttribution`\n将在隔离临时目录中运行分支归属回归测试，不触及生产数据。",
                        BodyFormat = "markdown",
                        Options = [],
                        AllowText = false,
                        State = InteractionStates.Answered,
                        DeliveryState = InteractionDeliveryStates.Applied,
                        Response = new InteractionResponseView
                        {
                            Decision = InteractionDecisions.Confirm,
                            OptionIds = [],
                            AnsweredBy = "local_user",
                            AnsweredAt = DateTimeOffset.UtcNow
                        },
                        Version = 2,
                        CreatedAt = now.AddMinutes(7).AddSeconds(10),
                        ExpiresAt = now.AddHours(1)
                    });
                }
                return Task.CompletedTask;
            });
        var davePendingView = new InteractionView
        {
            InteractionId = davePendingId,
            ProjectId = projectId,
            MessageId = davePendingMsgId,
            RequesterAgentId = daveId,
            RequesterConnectorId = daveConnectorId,
            Kind = InteractionKinds.Confirm,
            Title = "等你确认：运行隔离分支归属测试",
            Body = "**执行命令**：`dotnet test --filter ActivityAttribution`\n将在隔离临时目录中运行分支归属回归测试，不触及生产数据。",
            BodyFormat = "markdown",
            Options = [],
            AllowText = false,
            State = InteractionStates.Pending,
            Version = 1,
            CreatedAt = now.AddMinutes(7).AddSeconds(10),
            ExpiresAt = now.AddHours(1)
        };
        davePending.Apply(davePendingView);

        // Off-page pending approval in older history (not loaded on the initial page):
        // discovered by ChatListPendingScan across NextCursor pagination and loaded on demand when opened.
        var offPagePendingId = Guid.NewGuid();
        var offPagePendingMsgId = Guid.NewGuid();
        var offPageConnectorId = Guid.NewGuid();
        var offPageLoaded = false;
        InteractionCardViewModel offPagePending = null!;
        offPagePending = new InteractionCardViewModel(
            offPagePendingId,
            offPagePendingMsgId,
            dave,
            "等你确认：清理更早历史中的旧临时工作区",
            now.AddMinutes(-25),
            (_, _) => Task.CompletedTask);
        var offPagePendingView = new InteractionView
        {
            InteractionId = offPagePendingId,
            ProjectId = projectId,
            MessageId = offPagePendingMsgId,
            RequesterAgentId = daveId,
            RequesterConnectorId = offPageConnectorId,
            Kind = InteractionKinds.Confirm,
            Title = "等你确认：清理更早历史中的旧临时工作区",
            Body = "**页外待办说明**：仅清理已合入的隔离临时目录，不改动主检出。",
            BodyFormat = "markdown",
            Options = [],
            AllowText = false,
            State = InteractionStates.Pending,
            Version = 1,
            CreatedAt = now.AddMinutes(-25),
            ExpiresAt = now.AddHours(1)
        };
        offPagePending.Apply(offPagePendingView);

        var aliceR1Attr = new ActivityTurnAttribution(aliceMem, aliceId, aliceR1ActionId, aliceR1EventId, root1Id, root1Id);
        var aliceR2Attr = new ActivityTurnAttribution(aliceMem, aliceId, aliceR2ActionId, aliceR2EventId, root2Id, root2Id);
        var bobAttr = new ActivityTurnAttribution(bobMem, bobId, bobActionId, bobActionEventId, root1Id, root1Id);
        var daveAttr = new ActivityTurnAttribution(daveMem, daveId, daveActionId, daveActionEventId, root2Id, root2Id);

        var branchView = new ConversationBranchView
        {
            BranchId = branchId,
            ProjectId = projectId,
            WorkspacePath = @"D:\Workspace\CodePartyDemo",
            WorkspaceFolderLocked = true,
            Ordinal = 1,
            Title = "第一阶段主线",
            TitleIsCustom = true,
            IsActive = true,
            MessageCount = 8,
            CreatedAt = now.AddHours(-1),
            LastActiveAt = now.AddMinutes(6),
            Version = 3,
            NotifyUnmentionedMembers = true
        };

        var branchesView = new ConversationBranchesView
        {
            ProjectId = projectId,
            ActiveBranchId = branchId,
            BranchRevision = 3,
            Branches = [branchView]
        };

        var modelCatalog = new ReceiverModelCatalog
        {
            Version = "cat-phase1",
            Models =
            [
                new ReceiverModelOption
                {
                    Provider = "openai", ModelId = "gpt-5.4",
                    ReasoningEfforts = ["low", "medium", "high"],
                    ServiceTiers = [ModelServiceTiers.Fast], DefaultServiceTier = ModelServiceTiers.Standard
                },
                new ReceiverModelOption
                {
                    Provider = "anthropic", ModelId = "claude-sonnet-4.6",
                    ReasoningEfforts = ["low", "medium", "high"]
                }
            ]
        };

        var routeStates = new Dictionary<Guid, RouteModelSettingsView>
        {
            [aliceMem] = MakeRouteModelState(projectId, aliceMem, branchId, aliceId, aliceConn, modelCatalog, "openai", "gpt-5.4", "high", ModelServiceTiers.Fast),
            [bobMem] = MakeRouteModelState(projectId, bobMem, branchId, bobId, bobConn, modelCatalog, "anthropic", "claude-sonnet-4.6", "medium", ModelServiceTiers.Standard)
        };

        var sessionTaskId = Guid.NewGuid();
        var timelineActivitiesPage = new TimelineActivityPage(projectId, branchId,
        [
            new TimelineActivityView
            {
                Sequence = 1, ActivityId = "act-read-1", PlanEntryId = "r1p1", AgentId = aliceId, MembershipId = aliceMem,
                BranchId = branchId, SessionKey = "sess-alice-1", Kind = "tool", Subtype = "read",
                Summary = "读取 ChatView.xaml 与 Palette.Light.xaml", Status = ReceiverWorkItemStatuses.Completed,
                StartedAt = now.AddMinutes(1), EndedAt = now.AddMinutes(1).AddSeconds(2), ObservedAt = now.AddMinutes(1).AddSeconds(2),
                DurationMs = 1420, TimeSource = "receiver_observed", SessionTaskId = sessionTaskId, TurnKey = "turn-alice-1"
            },
            new TimelineActivityView
            {
                Sequence = 2, ActivityId = "act-edit-1", PlanEntryId = "r1p2", AgentId = aliceId, MembershipId = aliceMem,
                BranchId = branchId, SessionKey = "sess-alice-1", Kind = "tool", Subtype = "edit",
                Summary = "更新 FriendActivityBubbleView.xaml 审批行", Status = ReceiverWorkItemStatuses.Completed,
                StartedAt = now.AddMinutes(2), EndedAt = now.AddMinutes(2).AddSeconds(3), ObservedAt = now.AddMinutes(2).AddSeconds(3),
                DurationMs = 2650, TimeSource = "receiver_observed", SessionTaskId = sessionTaskId, TurnKey = "turn-alice-1"
            },
            new TimelineActivityView
            {
                Sequence = 3, ActivityId = "act-plan-1", AgentId = aliceId, MembershipId = aliceMem,
                BranchId = branchId, SessionKey = "sess-alice-1", Kind = "plan", Subtype = "adjustment",
                Status = "observed", StartedAt = now.AddMinutes(3), ObservedAt = now.AddMinutes(3),
                TimeSource = "receiver_observed", SessionTaskId = sessionTaskId, StepsTotal = 3, StepsCompleted = 1, StepsInProgress = 1, PlanUpdatedAt = now.AddMinutes(3)
            },
            new TimelineActivityView
            {
                Sequence = 4, ActivityId = "act-cmd-1", AgentId = bobId, MembershipId = bobMem,
                BranchId = branchId, SessionKey = "sess-bob-1", Kind = "tool", Subtype = "command",
                Summary = "运行分支缓存隔离回归检查", Status = ReceiverWorkItemStatuses.Completed,
                StartedAt = now.AddMinutes(5).AddSeconds(20), EndedAt = now.AddMinutes(5).AddSeconds(24), ObservedAt = now.AddMinutes(5).AddSeconds(24),
                DurationMs = 3980, TimeSource = "receiver_observed", TurnKey = "turn-bob-1"
            },
            new TimelineActivityView
            {
                Sequence = 5, ActivityId = "i1", PlanEntryId = "p2", AgentId = aliceId, MembershipId = aliceMem,
                BranchId = branchId, SessionKey = "sess-alice-1", Kind = "tool", Subtype = "edit",
                Summary = "更新 FriendActivityBubbleView.xaml", Status = ReceiverWorkItemStatuses.Completed,
                StartedAt = now.AddMinutes(5), EndedAt = now.AddMinutes(6), ObservedAt = now.AddMinutes(6),
                DurationMs = 60000, TimeSource = "receiver_observed", TurnKey = "turn-alice-2"
            },
            new TimelineActivityView
            {
                Sequence = 6, ActivityId = "timeline-p4", PlanEntryId = "p4", AgentId = aliceId, MembershipId = aliceMem,
                BranchId = branchId, SessionKey = "sess-alice-1", Kind = "tool", Subtype = "read",
                Summary = "检查合成数据", Status = ReceiverWorkItemStatuses.Completed,
                StartedAt = now.AddMinutes(6), EndedAt = now.AddMinutes(7), ObservedAt = now.AddMinutes(7),
                DurationMs = 60000, TimeSource = "receiver_observed", TurnKey = "turn-alice-2"
            }
        ], HasMore: false, LatestSequence: 6, NextSequence: null, Coverage: "partial");

        var attributionByTurn = new Dictionary<(Guid MembershipId, string ActionId), ActivityTurnAttribution>
        {
            [(aliceMem, aliceR1ActionId)] = aliceR1Attr,
            [(aliceMem, aliceR2ActionId)] = aliceR2Attr,
            [(bobMem, bobActionId)] = bobAttr,
            [(daveMem, daveActionId)] = daveAttr
        };
        var attributionByMessage = new Dictionary<Guid, ActivityTurnAttribution>
        {
            [aliceR1M1Id] = aliceR1Attr,
            [aliceR1M2Id] = aliceR1Attr,
            [bobM1Id] = bobAttr,
            [aliceR2M1Id] = aliceR2Attr,
            [aliceR2SettledCardMsgId] = aliceR2Attr,
            [aliceR2M2Id] = aliceR2Attr,
            [davePendingMsgId] = daveAttr
        };
        var attributionByActivity = new Dictionary<string, ActivityTurnAttribution>(StringComparer.Ordinal)
        {
            ["act-read-1"] = aliceR1Attr,
            ["act-edit-1"] = aliceR1Attr,
            ["act-plan-1"] = aliceR1Attr,
            ["act-cmd-1"] = bobAttr,
            ["i1"] = aliceR2Attr,
            ["timeline-p4"] = aliceR2Attr
        };
        var attributionByBg = new Dictionary<(Guid MembershipId, string SessionKey, string TaskId), ActivityTurnAttribution>
        {
            [(aliceMem, "sess-alice-1", "bg-alice-r1")] = aliceR1Attr,
            [(aliceMem, "sess-alice-1", "bg-alice-sub1")] = aliceR2Attr,
            [(aliceMem, "sess-alice-1", "bg-alice-cmd1")] = aliceR2Attr
        };

        var aliceR1Snapshot = new ChatActivitySnapshotView
        {
            Attribution = aliceR1Attr,
            Sequence = 10,
            FirstStartedAt = now.AddMinutes(1),
            ObservedAt = now.AddMinutes(3),
            LastExecution = new ReceiverActiveTurn
            {
                ExecutionId = Guid.NewGuid(),
                ActionId = aliceR1ActionId,
                StartedAt = now.AddMinutes(1),
                NativeProgressAt = now.AddMinutes(3)
            },
            LastOutcome = new ReceiverOutcome
            {
                ActionId = aliceR1ActionId,
                EventId = aliceR1EventId,
                Outcome = ReceiverOutcomes.Replied,
                At = now.AddMinutes(3)
            },
            Plan = new ChatActivityPlanSnapshot(
                ActivityId: "act-plan-1",
                SessionTaskId: sessionTaskId,
                PlanUpdatedAt: now.AddMinutes(3),
                StepsTotal: 3,
                StepsCompleted: 1,
                StepsInProgress: 1,
                Entries:
                [
                    new ReceiverWorkPlanEntry { Id = "r1p1", Text = "定位令牌并发刷新竞态", Status = ReceiverWorkPlanStatuses.Completed },
                    new ReceiverWorkPlanEntry { Id = "r1p2", Text = "隔离旧轮重连退避并对齐中性底色", Status = ReceiverWorkPlanStatuses.InProgress },
                    new ReceiverWorkPlanEntry { Id = "r1p3", Text = "整理并发测试结果", Status = ReceiverWorkPlanStatuses.Pending }
                ]),
            Usage =
            [
                new ChatActivityUsageView(
                    EntryId: "usage-r1-1",
                    OccurredAt: now.AddMinutes(2),
                    ObservedAt: now.AddMinutes(2).AddSeconds(2),
                    Model: new ReceiverUsageModel { Provider = "openai", ModelId = "gpt-5.4" },
                    Usage: new ReceiverRuntimeUsage
                    {
                        Coverage = "self",
                        InputTokens = new CounterValue { Value = 18_400, Quality = MetricQuality.Reported, Source = "synthetic" },
                        OutputTokens = new CounterValue { Value = 1_240, Quality = MetricQuality.Reported, Source = "synthetic" },
                        CachedInputTokens = new CounterValue { Value = 6_200, Quality = MetricQuality.Reported, Source = "synthetic" },
                        ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unknown }
                    },
                    TurnDurationMs: 14_200,
                    OutputThroughput: new ReceiverOutputThroughput
                    {
                        SampleId = "syn-u1",
                        TimingBasis = ReceiverTimingBases.TurnElapsed,
                        Scope = ReceiverThroughputScopes.Turn,
                        TokenBasis = ReceiverTokenBases.VisibleOutput,
                        OutputTokens = new CounterValue { Value = 1_240, Quality = MetricQuality.Reported, Source = "synthetic" },
                        ElapsedMs = new CounterValue { Value = 14_200, Quality = MetricQuality.Reported, Source = "synthetic" }
                    },
                    Cost: new ReceiverCostEstimate
                    {
                        Amounts = [new ReceiverCostAmount { Currency = "USD", Amount = "0.042" }],
                        Quality = "estimated",
                        Completeness = "partial",
                        Source = "synthetic"
                    }),
                new ChatActivityUsageView(
                    EntryId: "usage-r1-2",
                    OccurredAt: now.AddMinutes(3),
                    ObservedAt: now.AddMinutes(3).AddSeconds(1),
                    Model: new ReceiverUsageModel { Provider = "openai", ModelId = "gpt-5.4" },
                    Usage: new ReceiverRuntimeUsage
                    {
                        Coverage = "self",
                        InputTokens = new CounterValue { Value = 21_100, Quality = MetricQuality.Reported, Source = "synthetic" },
                        OutputTokens = new CounterValue { Value = 980, Quality = MetricQuality.Reported, Source = "synthetic" },
                        CachedInputTokens = new CounterValue { Quality = MetricQuality.Unknown },
                        ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unknown }
                    },
                    TurnDurationMs: 11_500,
                    OutputThroughput: null,
                    Cost: null)
            ],
            UsageHasMore = false
        };

        MemberView[] members =
        [
            new MemberView
            {
                AgentId = aliceId, MembershipId = aliceMem, ParticipationConnectorId = aliceConn,
                Name = alice.Name, Role = "frontend", Responsibilities = "", Permissions = [],
                Archived = false, Version = 1, ActiveRunCount = 0, Receiver = aliceStatusView
            },
            new MemberView
            {
                AgentId = bobId, MembershipId = bobMem, ParticipationConnectorId = bobConn,
                Name = bob.Name, Role = "backend", Responsibilities = "", Permissions = [],
                Archived = false, Version = 1, ActiveRunCount = 0, Receiver = bobStatusView
            }
        ];

        ReceiverTurnStopView? stop = null;
        Guid? resumed = null;
        Task<CommandResult<ReceiverTurnStopView>> Stop(Guid project, RequestReceiverTurnStopCommand command)
        {
            if (project != projectId || command.MembershipId != aliceMem || command.ExpectedConnectorId != aliceConn
                || command.ExpectedReceiverInstanceId != aliceInstanceId || command.ExpectedGeneration != 1
                || command.ExpectedExecutionId != aliceExecId || command.ExpectedActionId != aliceR2ActionId || stop is not null)
                throw new InvalidOperationException("stop targeted a different execution or was sent twice");
            stop = new ReceiverTurnStopView
            {
                RequestId = Guid.NewGuid(), MembershipId = aliceMem, ConnectorId = aliceConn, ReceiverInstanceId = aliceInstanceId,
                Generation = 1, ExecutionId = aliceExecId, ActionId = aliceR2ActionId, State = "requested", RequestedAt = DateTimeOffset.UtcNow
            };
            return Task.FromResult(new CommandResult<ReceiverTurnStopView> { RequestId = "stop", CommandId = Guid.NewGuid(), Data = stop });
        }
        Task<CommandResult<SendMessageResult>> Resume(Guid project, ResumeReceiverTurnCommand command)
        {
            if (project != projectId || command.StopRequestId != stop?.RequestId || resumed is not null)
                throw new InvalidOperationException("resume targeted a different pause or was sent twice");
            resumed = command.StopRequestId;
            var id = Guid.NewGuid();
            return Task.FromResult(new CommandResult<SendMessageResult>
            {
                RequestId = "resume", CommandId = Guid.NewGuid(), EventCursor = 100,
                Data = new SendMessageResult { MessageId = id, ThreadId = id, CreatedAt = DateTimeOffset.UtcNow }
            });
        }

        var queryProxy = ContextMenuServiceProxy.Make<IQueryService>((method, args) => method.Name switch
        {
            nameof(IQueryService.GetMembersAsync) => Task.FromResult(new MembersResult { Members = members }),
            nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new ProjectsResult { Projects = [] }),
            nameof(IQueryService.GetConversationBranchesAsync) => Task.FromResult(branchesView),
            nameof(IQueryService.GetInteractionsAsync) => Task.FromResult(((string?)args![2]) switch
            {
                null => new PageResult<InteractionView>
                {
                    Items = davePendingAnswered ? [] : [davePendingView],
                    NextCursor = "page-2"
                },
                _ => new PageResult<InteractionView>
                {
                    Items = [offPagePendingView],
                    NextCursor = null
                }
            }),
            nameof(IQueryService.GetMessageAsync) => Task.FromResult(new MessageView
            {
                MessageId = (Guid)args![1]!,
                ProjectId = projectId,
                BranchId = branchId,
                ThreadId = (Guid)args[1]!,
                Kind = "interaction",
                AuthorPrincipalId = $"agent:{daveId:N}",
                AuthorAgentId = daveId,
                AuthorName = dave.Name,
                Body = "",
                Mentions = [],
                CreatedAt = now.AddMinutes(-25)
            }),
            _ => throw new NotSupportedException(method.Name)
        });
        var commandProxy = ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name));
        var thoughtSwitch = new TaskCompletionSource<CommandResult<AgentAdminView>>();
        var adminProxy = ContextMenuServiceProxy.Make<IAdminService>((method, args) => method.Name switch
        {
            nameof(IAdminService.UpdateAgentAsync) when (Guid)args![0]! == aliceId && args[1] is UpdateAgentCommand { ShowThoughts: false } => thoughtSwitch.Task,
            nameof(IAdminService.RequestReceiverTurnStopAsync) => Stop((Guid)args![0]!, (RequestReceiverTurnStopCommand)args[1]!),
            nameof(IAdminService.ResumeReceiverTurnAsync) => Resume((Guid)args![0]!, (ResumeReceiverTurnCommand)args[1]!),
            nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult { Teams = [] }),
            nameof(IAdminService.GetActivityAttributionsAsync) => Task.FromResult(BuildAttributionPage(
                (Guid)args![0]!, (Guid)args[1]!, (ActivityAttributionQuery)args[2]!,
                attributionByTurn, attributionByMessage, attributionByActivity, attributionByBg)),
            nameof(IAdminService.GetChatActivitySnapshotsAsync) => Task.FromResult(new ChatActivitySnapshotPage(
                (Guid)args![0]!, (Guid)args[1]!, [aliceR1Snapshot], HasMore: false, LatestSequence: 10, NextSequence: 10, Coverage: "partial")),
            nameof(IAdminService.GetTimelineActivitiesAsync) => Task.FromResult(timelineActivitiesPage),
            nameof(IAdminService.GetRouteModelSettingsAsync) => Task.FromResult(routeStates[(Guid)args![1]!]),
            _ => throw new NotSupportedException(method.Name)
        });
        var eventProxy = ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name));

        var metaEntries = new MetaEntriesView
        {
            Http = true,
            Mcp = true,
            A2a = true,
            EventStream = true,
            TimelineActivities = true,
            ActivityAttributions = true,
            ChatActivitySnapshots = true,
            ConversationBranches = true,
            BranchPermissionSettings = true,
            BranchPermissionUnified = true,
            LivePermissionModes = true
        };
        var gateway = new ServiceGateway(queryProxy, commandProxy, adminProxy, eventProxy, entries: metaEntries);

        var group = new GroupViewModel(
            "聊天与列表重设计",
            @"D:\Workspace\CodePartyDemo",
            [Color.FromRgb(0x42, 0x7F, 0x70), Color.FromRgb(0x28, 0x66, 0x53)],
            [alice, bob, charlie, dave],
            new SyntheticChannel());
        group.ApplyDetails("聊天与列表重设计", @"D:\Workspace\CodePartyDemo", "main", 1);
        group.SetUserCallName("Exia");

        // Real branch VM + real route model pickers -> enables ModelButton, SessionPermissionsButton, BranchNotifyButton (Broadcast)!
        var branches = new ConversationBranchesViewModel(gateway, projectId, group, branchId);
        branches.ApplyProject(branchId, 3);
        PumpTask(branches.EnsureListAsync());
        group.SetBranches(branches);

        var alicePicker = new RouteModelPickerViewModel(gateway, projectId, Dispatcher.CurrentDispatcher, alice.Name);
        alicePicker.SetBranch(branchId);
        alicePicker.SetRoute(aliceMem);
        PumpTask(alicePicker.RefreshAsync());

        var bobPicker = new RouteModelPickerViewModel(gateway, projectId, Dispatcher.CurrentDispatcher, bob.Name);
        bobPicker.SetBranch(branchId);
        bobPicker.SetRoute(bobMem);
        PumpTask(bobPicker.RefreshAsync());

        group.MemberModelPickerProvider = member =>
            member.MembershipId == aliceMem ? alicePicker
            : member.MembershipId == bobMem ? bobPicker
            : null;
        group.NotifyRouteModelPickersChanged();

        // Attach Root 1's inline thread with Charlie's topic-only reply (folded in chat to keep dual roots compact, visible as its own row in List).
        var root1Thread = new ThreadViewModel(root1, group.Name, new SyntheticChannel(), _ => []) { IsLoading = false };
        root1Thread.Append(topicOnlyReply);
        root1.InlineThread = root1Thread;
        root1.ReplyCount = 1;
        root1.IsThreadFolded = true;

        // Prepend HistoryEdgeViewModel representing older history containing offPagePendingApproval.
        HistoryEdgeViewModel historyEdge = null!;
        historyEdge = new HistoryEdgeViewModel(() =>
        {
            if (offPageLoaded) return Task.CompletedTask;
            offPageLoaded = true;
            group.InsertTimelineChronologically(offPagePending, offPagePending.CreatedAt);
            historyEdge.HasMore = false;
            historyEdge.IsLoading = false;
            historyEdge.HasPaged = true;
            return Task.CompletedTask;
        });
        historyEdge.HasMore = true;
        historyEdge.IsLoading = false;
        historyEdge.HasPaged = false;
        group.Items.Add(historyEdge);

        // Build chronological timeline: HistoryEdge + Root 1 + Alice R1 snapshot + Bob live + Root 2 + Alice R2 live (with settled card) + Dave pending.
        group.AppendTimeline(root1, root1.CreatedAt);
        group.AppendTimeline(aliceR1M1, aliceR1M1.CreatedAt);
        group.AppendTimeline(aliceR1M2, aliceR1M2.CreatedAt);
        group.AppendTimeline(bobM1, bobM1.CreatedAt);
        group.AppendTimeline(root2, root2.CreatedAt);
        group.AppendTimeline(aliceR2M1, aliceR2M1.CreatedAt);
        group.InsertTimelineChronologically(aliceR2SettledCard, aliceR2SettledCard.CreatedAt);
        group.AppendTimeline(aliceR2M2, aliceR2M2.CreatedAt);
        group.InsertTimelineChronologically(davePending, davePending.CreatedAt);

        // Real turn controls -> enables live Stop buttons inside Alice R2 & Bob live footers (never on Alice R1 historical snapshot!).
        var turnControls = new ReceiverTurnControlsViewModel(gateway, projectId);
        group.SetTurnControls(turnControls);
        ReceiverTurnTargetView[] targets =
        [
            new ReceiverTurnTargetView
            {
                ProjectId = projectId, ProjectName = group.Name, AgentId = aliceId, AgentName = alice.Name,
                MembershipId = aliceMem, ConnectorId = aliceConn, ReceiverInstanceId = aliceInstanceId,
                Generation = 1, ActiveTurn = aliceActiveTurn, CanStop = true
            },
            new ReceiverTurnTargetView
            {
                ProjectId = projectId, ProjectName = group.Name, AgentId = bobId, AgentName = bob.Name,
                MembershipId = bobMem, ConnectorId = bobConn, ReceiverInstanceId = bobInstanceId,
                Generation = 1, ActiveTurn = bobActiveTurn, CanStop = true
            }
        ];
        turnControls.ApplySnapshot(targets, members);

        // Real plan + tool operations + old-round & current-round background tasks for Alice.
        var aliceOwner = new WorkOwner(aliceId, alice.Name, alice.Initial, alice.StartColor, alice.EndColor, alice.AvatarImage, true);
        group.Work.Apply(
            new ReceiverWorkListView
            {
                ProjectId = projectId,
                Items =
                [
                    new ReceiverWorkView
                    {
                        AgentId = aliceId, AgentName = alice.Name, MembershipId = aliceMem, BranchId = branchId,
                        SessionKey = "sess-alice-1", Revision = 2, ReceivedAt = now.AddMinutes(7), Current = true,
                        Snapshot = new ReceiverWorkSnapshot
                        {
                            UpdatedAt = now.AddMinutes(7), Files = [],
                            Plan =
                            [
                                new ReceiverWorkPlanEntry { Id = "p1", Text = "对齐活动快照边界与历史保留", Status = ReceiverWorkPlanStatuses.Completed },
                                new ReceiverWorkPlanEntry { Id = "p2", Text = "气泡内历史导航与任意条目跳转", Status = ReceiverWorkPlanStatuses.Completed },
                                new ReceiverWorkPlanEntry { Id = "p3", Text = "迁移上下文环、速率与居中收窄输入卡", Status = ReceiverWorkPlanStatuses.Completed },
                                new ReceiverWorkPlanEntry { Id = "p4", Text = "运行真实 WPF 校验与全套整窗截图", Status = ReceiverWorkPlanStatuses.InProgress }
                            ],
                            Steps =
                            [
                                new ReceiverWorkStep
                                {
                                    PlanEntryId = "p2",
                                    Items =
                                    [
                                        new ReceiverWorkItem { Id = "i1", Kind = ReceiverWorkItemKinds.Edit, Title = "更新 FriendActivityBubbleView.xaml", Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddMinutes(5), EndedAt = now.AddMinutes(6) },
                                        new ReceiverWorkItem { Id = "i2", Kind = ReceiverWorkItemKinds.Command, Title = "dotnet build Hub/HarnessHub.slnx -c Release", Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddMinutes(6), EndedAt = now.AddMinutes(6).AddSeconds(12) }
                                    ]
                                },
                                .. (currentActivity ? new[]
                                {
                                    new ReceiverWorkStep
                                    {
                                        PlanEntryId = "p4",
                                        Items = [new ReceiverWorkItem
                                        {
                                            Id = "timeline-p4", Kind = ReceiverWorkItemKinds.Thought,
                                            Status = ReceiverWorkItemStatuses.Running, StartedAt = DateTimeOffset.UtcNow.AddSeconds(-2)
                                        }]
                                    }
                                } : Array.Empty<ReceiverWorkStep>())
                            ]
                        }
                    }
                ]
            },
            new Dictionary<Guid, WorkOwner> { [aliceId] = aliceOwner },
            new SessionTaskListView
            {
                ProjectId = projectId,
                BranchId = branchId,
                Items =
                [
                    new SessionTaskView
                    {
                        AgentId = aliceId, AgentName = alice.Name, MembershipId = aliceMem, BranchId = branchId, TaskId = sessionTaskId,
                        Title = "第一阶段聊天快照与指标迁移", Origin = SessionTaskOrigins.Declared, Status = SessionTaskStatuses.Active,
                        StartedAt = now, UpdatedAt = now.AddMinutes(7), StepsTotal = 4, StepsCompleted = 3, PreviousSession = false
                    }
                ]
            });

        var oldRoundBg = new BackgroundTaskView
        {
            AgentId = aliceId, AgentName = alice.Name, MembershipId = aliceMem, BranchId = branchId,
            SessionKey = "sess-alice-1", ReceivedAt = now.AddMinutes(3), Live = true,
            Task = new ReceiverBackgroundTask
            {
                Id = "bg-alice-r1", ActivityCount = 7, Kind = ReceiverBackgroundTaskKinds.Subagent, Title = "旧轮并发压测帮手",
                Status = ReceiverWorkItemStatuses.Running, StartedAt = now.AddMinutes(2), UpdatedAt = now.AddMinutes(7)
            }
        };
        var subBg = new BackgroundTaskView
        {
            AgentId = aliceId, AgentName = alice.Name, MembershipId = aliceMem, BranchId = branchId,
            SessionKey = "sess-alice-1", ReceivedAt = now.AddMinutes(7), Live = true,
            Task = new ReceiverBackgroundTask
            {
                Id = "bg-alice-sub1", ActivityCount = 12, Kind = ReceiverBackgroundTaskKinds.Subagent, Title = "视觉回归比对帮手",
                Status = ReceiverWorkItemStatuses.Running, StartedAt = now.AddMinutes(6), UpdatedAt = now.AddMinutes(7)
            }
        };
        var cmdBg = new BackgroundTaskView
        {
            AgentId = aliceId, AgentName = alice.Name, MembershipId = aliceMem, BranchId = branchId,
            SessionKey = "sess-alice-1", ReceivedAt = now.AddMinutes(7), Live = true,
            Task = new ReceiverBackgroundTask
            {
                Id = "bg-alice-cmd1", Kind = ReceiverBackgroundTaskKinds.Command, Title = "dotnet test --filter ActivityAttribution",
                Detail = "dotnet test Hub/client/tests/ChatChrome.Checks -- --chat-redesign-phase1-only",
                Status = ReceiverWorkItemStatuses.Running, StartedAt = now.AddMinutes(6).AddSeconds(30), UpdatedAt = now.AddMinutes(7)
            }
        };
        group.Background.SetAvailable(true);
        group.Background.Apply(
            [oldRoundBg, subBg, cmdBg],
            [
                BackgroundTaskRow.Create(oldRoundBg, aliceOwner, now.AddMinutes(7)),
                BackgroundTaskRow.Create(subBg, aliceOwner, now.AddMinutes(7)),
                BackgroundTaskRow.Create(cmdBg, aliceOwner, now.AddMinutes(7))
            ]);
        group.Thinking.Update([alice, bob]);
        group.NotifyRouteModelPickersChanged();

        // Wire real TimelineActivities + ActivityAttributionLoader (with TimelineActivitiesProvider!) + ChatActivitySnapshotLoader!
        var chatTimelineActivities = new TimelineActivitiesViewModel(gateway, projectId, () => branchId);
        chatTimelineActivities.ApplyPage(timelineActivitiesPage);
        group.SetTimelineActivities(chatTimelineActivities);

        var attributionLoader = new ActivityAttributionLoader(gateway, projectId, group, Dispatcher.CurrentDispatcher)
        {
            ShownBranch = () => branchId,
            TimelineActivitiesProvider = () => chatTimelineActivities.Items.Select(r => r.View).ToArray()
        };
        attributionLoader.SetPaused(false);
        PumpTask(attributionLoader.FlushAsync());

        var snapshotLoader = new ChatActivitySnapshotLoader(gateway, projectId, group, Dispatcher.CurrentDispatcher)
        {
            ShownBranch = () => branchId
        };
        snapshotLoader.SetPaused(false);
        PumpTask(snapshotLoader.FlushAsync());
        group.RefreshChatStream();

        var shell = new MainWindowViewModel(new AppInfo(), queryProxy, commandProxy, adminProxy, eventProxy, new AvatarStore(dataDir));
        shell.Groups.Add(group);
        shell.Groups.Add(new GroupViewModel("Memory 开关设置", "", [Color.FromRgb(0x3F, 0x88, 0xB5), Color.FromRgb(0x2B, 0x6B, 0x94)], [bob], new SyntheticChannel()));
        shell.Groups.Add(new GroupViewModel("安装器签名校验", "", [Color.FromRgb(0xB0, 0x8A, 0x4E), Color.FromRgb(0x94, 0x72, 0x3D)], [charlie], new SyntheticChannel()));
        shell.SelectedGroup = group;
        shell.Settings.IsMaterialEnabled = false;
        shell.Settings.IsReducedMotion = true;
        shell.Settings.Theme = theme;
        shell.IsRailExpanded = railExpanded;

        var window = new MainWindow(shell)
        {
            ShowActivated = false,
            ShowInTaskbar = false,
            Width = width,
            Height = height
        };
        window.Show();
        Drain();

        var chatView = (ChatView)window.FindName("ChatView");
        ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chatView.FindName("MessageHistory"));

        var listSurface = (ChatListView)chatView.FindName("ListSurface");
        listSurface.UsePendingScan(new ChatListPendingScan(gateway, projectId, () => branchId));
        listSurface.UseAttributionSource(new ChatListGatewayAttributionSource(gateway), projectId, branchId);
        listSurface.UseQuoteTargetSource(new ChatListGatewayQuoteTargetSource(gateway), projectId, branchId);
        Drain();

        var fixture = new Phase1MainWindowFixture(
            dataDir, window, shell, group, chatView, gateway, attributionLoader, snapshotLoader, chatTimelineActivities,
            projectId, branchId, alice, bob, charlie, dave, root1, root2, aliceR1M1, topicOnlyReply, davePending, offPagePending,
            () => approvalConfirmCount)
        {
            ConfirmThoughtSwitchOff = () => thoughtSwitch.SetResult(new CommandResult<AgentAdminView>
            {
                RequestId = "thought-switch", CommandId = Guid.NewGuid(),
                Data = new AgentAdminView { AgentId = aliceId, TeamId = Guid.NewGuid(), Name = alice.Name, Role = "frontend",
                    Responsibilities = "", Permissions = [], Archived = false, Version = 2, ShowThoughts = false }
            }),
            ConfirmPause = () =>
            {
                var report = aliceStatusView with
                {
                    TurnStop = stop! with { State = "interrupted", CompletedAt = DateTimeOffset.UtcNow, CanResume = true }
                };
                members[0] = members[0] with { Receiver = report };
                turnControls.ApplySnapshot(targets, members);
                alice.UpdateReceiver(ReceiverStatusViewModel.From(report, true, DateTimeOffset.UtcNow));
                group.RefreshChatStream();
            },
            ResumedSameTurn = () => resumed is not null && resumed == stop?.RequestId
        };
        fixture.disposables.Add(branches);
        fixture.disposables.Add(alicePicker);
        fixture.disposables.Add(bobPicker);
        fixture.disposables.Add(turnControls);
        fixture.disposables.Add(attributionLoader);
        fixture.disposables.Add(snapshotLoader);
        fixture.disposables.Add(chatTimelineActivities);
        return fixture;
    }

    public void SetTheme(ThemeChoice theme)
    {
        Shell.Settings.Theme = theme;
        Drain();
    }

    public void SetViewport(double width, double height, bool railExpanded)
    {
        Shell.IsRailExpanded = railExpanded;
        Window.Width = width;
        Window.Height = height;
        Drain();
    }

    public void SwitchToListTab()
    {
        ChatView.SetListMode(true);
        Drain();
    }

    public void SwitchToChatTab()
    {
        ChatView.SetListMode(false);
        Drain();
    }

    public Popup OpenListFilterPopup()
    {
        SwitchToListTab();
        var button = (ToggleButton)ChatView.FindName("ListFilterButton");
        var popup = (Popup)ChatView.FindName("ListFilterPopup");
        button.IsChecked = true;
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Drain();
        return popup;
    }

    public void CloseListFilterPopup()
    {
        var popup = (Popup)ChatView.FindName("ListFilterPopup");
        popup.IsOpen = false;
        Drain();
    }

    public void CaptureWindow(string? outputDir, string fileName) => SaveElement(Window, outputDir, fileName);

    public void CapturePopup(Popup popup, string? outputDir, string fileName)
    {
        if (popup.Child is FrameworkElement visual)
            SaveElement(visual, outputDir, fileName);
    }

    /// <summary>Captures the MainWindow plus an open Popup composited at its real visual offset inside the window.</summary>
    public void CaptureWindowWithOpenPopup(Popup popup, string? outputDir, string fileName)
    {
        if (outputDir is null) return;
        Window.UpdateLayout();
        Drain();
        var width = Math.Max(1, (int)Math.Ceiling(Window.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(Window.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(Window);

        if (popup.IsOpen && popup.Child is FrameworkElement child && popup.PlacementTarget is FrameworkElement target)
        {
            child.UpdateLayout();
            var childW = Math.Max(1, (int)Math.Ceiling(child.ActualWidth));
            var childH = Math.Max(1, (int)Math.Ceiling(child.ActualHeight));
            var childBmp = new RenderTargetBitmap(childW, childH, 96, 96, PixelFormats.Pbgra32);
            childBmp.Render(child);

            var targetTopLeft = target.TranslatePoint(new Point(0, 0), Window);
            var popLeft = Math.Max(8, Math.Min(width - childW - 8, targetTopLeft.X + popup.HorizontalOffset));
            var popTop = popup.Placement == PlacementMode.Top
                ? Math.Max(8, targetTopLeft.Y - childH + popup.VerticalOffset)
                : Math.Max(8, targetTopLeft.Y + target.ActualHeight + popup.VerticalOffset + 2);
            var popVisual = new DrawingVisual();
            using (var dc = popVisual.RenderOpen())
            {
                dc.DrawImage(childBmp, new Rect(popLeft, popTop, childW, childH));
            }
            bitmap.Render(popVisual);
        }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(outputDir, fileName));
        encoder.Save(stream);
    }

    public static void SaveElement(FrameworkElement element, string? outputDir, string fileName)
    {
        if (outputDir is null) return;
        element.UpdateLayout();
        Drain();
        var width = Math.Max(1, (int)Math.Ceiling(element.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(element.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(outputDir, fileName));
        encoder.Save(stream);
    }

    public static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    public static void PumpTask(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            Drain();
            Thread.Sleep(5);
        }
        task.GetAwaiter().GetResult();
        Drain();
    }

    private static ActivityAttributionPage BuildAttributionPage(
        Guid projectId,
        Guid branchId,
        ActivityAttributionQuery query,
        IReadOnlyDictionary<(Guid MembershipId, string ActionId), ActivityTurnAttribution> byTurn,
        IReadOnlyDictionary<Guid, ActivityTurnAttribution> byMessage,
        IReadOnlyDictionary<string, ActivityTurnAttribution> byActivity,
        IReadOnlyDictionary<(Guid MembershipId, string SessionKey, string TaskId), ActivityTurnAttribution> byBg)
    {
        var turns = new List<ActivityTurnAttribution>();
        foreach (var t in query.Turns)
        {
            if (byTurn.TryGetValue((t.MembershipId, t.ActionId), out var attr))
                turns.Add(attr);
        }
        var messages = new List<ActivityMessageAttribution>();
        foreach (var id in query.MessageIds)
        {
            if (byMessage.TryGetValue(id, out var attr))
                messages.Add(new ActivityMessageAttribution(id, attr));
        }
        var activities = new List<ActivityItemAttribution>();
        foreach (var actId in query.ActivityIds)
        {
            if (byActivity.TryGetValue(actId, out var attr))
                activities.Add(new ActivityItemAttribution(actId, attr));
        }
        var bgs = new List<ActivityBackgroundAttribution>();
        foreach (var bg in query.BackgroundTasks)
        {
            if (byBg.TryGetValue((bg.MembershipId, bg.SessionKey, bg.TaskId), out var attr))
                bgs.Add(new ActivityBackgroundAttribution(bg, attr));
        }
        return new ActivityAttributionPage(projectId, branchId, turns, messages, activities, bgs);
    }

    private static RouteModelSettingsView MakeRouteModelState(
        Guid projectId, Guid membershipId, Guid branchId, Guid agentId, Guid connectorId,
        ReceiverModelCatalog catalog, string provider, string modelId, string effort, string serviceTier)
    {
        var receipt = new RouteModelReceipt
        {
            ProjectId = projectId,
            MembershipId = membershipId,
            BranchId = branchId,
            RouteRevision = 1,
            State = "applied",
            Provider = provider,
            ModelId = modelId,
            ReasoningEffort = effort,
            ServiceTier = serviceTier
        };
        return new RouteModelSettingsView
        {
            ProjectId = projectId,
            MembershipId = membershipId,
            BranchId = branchId,
            AgentId = agentId,
            ConnectorId = connectorId,
            Supported = true,
            Online = true,
            SessionActive = true,
            Catalog = catalog,
            RouteRevision = 1,
            Effective = new RouteModelEffectiveSelection
            {
                Source = RouteModelSources.Override,
                Provider = provider,
                ModelId = modelId,
                ReasoningEffort = effort,
                ServiceTier = serviceTier
            },
            Receipt = receipt,
            AppliedReceipt = receipt
        };
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { Window.Close(); Drain(); } catch { }
        foreach (var item in disposables)
        {
            try { item.Dispose(); } catch { }
        }
        disposables.Clear();
        try { Directory.Delete(dataDir, recursive: true); } catch { }
    }

    private sealed class SyntheticChannel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) =>
            Task.FromResult(new SendOutcome(SendState.Received, Guid.NewGuid()));
    }

    private sealed class AppInfo : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new(ContractInfo.ProductName, "1.0");
    }
}
