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
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Sessions;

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
        TimelineActivitiesViewModel timelineActivities,
        Guid projectId,
        Guid branchId,
        MemberViewModel alice,
        MemberViewModel bob,
        MemberViewModel charlie,
        MemberViewModel dave,
        MessageItemViewModel root1,
        MessageItemViewModel root2,
        InteractionCardViewModel pendingApproval)
    {
        this.dataDir = dataDir;
        Window = window;
        Shell = shell;
        Group = group;
        ChatView = chatView;
        Gateway = gateway;
        AttributionLoader = attributionLoader;
        TimelineActivities = timelineActivities;
        ProjectId = projectId;
        BranchId = branchId;
        Alice = alice;
        Bob = bob;
        Charlie = charlie;
        Dave = dave;
        Root1 = root1;
        Root2 = root2;
        PendingApproval = pendingApproval;
    }

    public MainWindow Window { get; }
    public MainWindowViewModel Shell { get; }
    public GroupViewModel Group { get; }
    public ChatView ChatView { get; }
    public ChatListView ListSurface => (ChatListView)ChatView.FindName("ListSurface");
    public ServiceGateway Gateway { get; }
    public ActivityAttributionLoader AttributionLoader { get; }
    public TimelineActivitiesViewModel TimelineActivities { get; }
    public Guid ProjectId { get; }
    public Guid BranchId { get; }
    public MemberViewModel Alice { get; }
    public MemberViewModel Bob { get; }
    public MemberViewModel Charlie { get; }
    public MemberViewModel Dave { get; }
    public MessageItemViewModel Root1 { get; }
    public MessageItemViewModel Root2 { get; }
    public InteractionCardViewModel PendingApproval { get; }

    /// <summary>
    /// Creates and shows a real production <see cref="MainWindow"/> populated with sanitized synthetic Phase 1
    /// data where two different friends are anchored beneath two distinct user messages in the same viewport,
    /// attribution flows through <see cref="IAdminService.GetActivityAttributionsAsync"/>, and all composer/list
    /// controls are live and interactive.
    /// </summary>
    public static Phase1MainWindowFixture Open(
        double width = 1400,
        double height = 920,
        ThemeChoice theme = ThemeChoice.Light,
        bool railExpanded = true)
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

        var aliceActionEventId = Guid.NewGuid();
        var bobActionEventId = Guid.NewGuid();
        var daveActionEventId = Guid.NewGuid();
        var aliceActionId = ReceiverKeys.ActionId(aliceActionEventId);
        var bobActionId = ReceiverKeys.ActionId(bobActionEventId);
        var daveActionId = ReceiverKeys.ActionId(daveActionEventId);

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

        alice.UpdateConnection(1, DateTimeOffset.UtcNow, false);
        alice.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Responding,
            ActivitySince = now.AddMinutes(1),
            ActiveTurn = new ReceiverActiveTurn
            {
                ExecutionId = Guid.NewGuid(),
                ActionId = aliceActionId,
                StartedAt = now.AddMinutes(1),
                NativeProgressAt = now.AddMinutes(4)
            },
            ReportedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, true, DateTimeOffset.UtcNow));

        bob.UpdateConnection(1, DateTimeOffset.UtcNow, false);
        bob.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Responding,
            ActivitySince = now.AddMinutes(6),
            ActiveTurn = new ReceiverActiveTurn
            {
                ExecutionId = Guid.NewGuid(),
                ActionId = bobActionId,
                StartedAt = now.AddMinutes(6),
                NativeProgressAt = now.AddMinutes(7)
            },
            ReportedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, true, DateTimeOffset.UtcNow));

        var root1Id = Guid.NewGuid();
        var root1 = new MessageItemViewModel(null, "@前端 · 灵雀 排查登录重连竞态，并对齐第一阶段消息锚定与中性阅读底色。", now)
        { MessageId = root1Id };

        var aliceM1Id = Guid.NewGuid();
        var aliceM1 = new MessageItemViewModel(alice, "已完成共用调色板中性化（移除极光渐变）、统一页头 Tab 与平铺引用条。", now.AddMinutes(3))
        { MessageId = aliceM1Id, AuthorConnectorName = "Codex · synthetic" };
        var aliceM2Id = Guid.NewGuid();
        var aliceM2 = new MessageItemViewModel(alice, "@Exia 已接通真实 `GetActivityAttributionsAsync` 归属查询，正在运行全套桌面验证并检查深浅主题。", now.AddMinutes(4))
        { MessageId = aliceM2Id, AuthorConnectorName = "Codex · synthetic" };

        var root2Id = Guid.NewGuid();
        var root2 = new MessageItemViewModel(null, "@后端 · 石磐 核查分支切换缓存失效，顺便确认测试审批。", now.AddMinutes(5))
        { MessageId = root2Id };

        var bobM1Id = Guid.NewGuid();
        var bobM1 = new MessageItemViewModel(bob, "已复现旧分支缓存未按 `branch_id` 清理的问题，补丁和回归用例已就绪。", now.AddMinutes(6))
        { MessageId = bobM1Id, AuthorConnectorName = "Claude · synthetic" };

        var davePendingId = Guid.NewGuid();
        var davePendingMsgId = Guid.NewGuid();
        var davePending = new InteractionCardViewModel(davePendingId, davePendingMsgId, dave, "等你确认：运行隔离分支归属测试", now.AddMinutes(6).AddSeconds(10), (_, _) => Task.CompletedTask);
        davePending.Apply(new InteractionView
        {
            InteractionId = davePendingId,
            ProjectId = projectId,
            MessageId = davePendingMsgId,
            RequesterAgentId = daveId,
            RequesterConnectorId = Guid.NewGuid(),
            Kind = InteractionKinds.Confirm,
            Title = "等你确认：运行隔离分支归属测试",
            Body = "dotnet test --filter ActivityAttribution · 隔离临时目录，不触及生产数据",
            Options = [],
            AllowText = false,
            State = InteractionStates.Pending,
            Version = 1,
            CreatedAt = now.AddMinutes(6).AddSeconds(10),
            ExpiresAt = now.AddHours(1)
        });

        var aliceAttr = new ActivityTurnAttribution(aliceMem, aliceId, aliceActionId, aliceActionEventId, root1Id, root1Id);
        var bobAttr = new ActivityTurnAttribution(bobMem, bobId, bobActionId, bobActionEventId, root2Id, root2Id);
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
                new ReceiverModelOption { Provider = "openai", ModelId = "gpt-5.4", ReasoningEfforts = ["low", "medium", "high"] },
                new ReceiverModelOption { Provider = "anthropic", ModelId = "claude-sonnet-4.6", ReasoningEfforts = ["low", "medium", "high"] }
            ]
        };

        var routeStates = new Dictionary<Guid, RouteModelSettingsView>
        {
            [aliceMem] = MakeRouteModelState(projectId, aliceMem, branchId, aliceId, aliceConn, modelCatalog, "openai", "gpt-5.4", "high"),
            [bobMem] = MakeRouteModelState(projectId, bobMem, branchId, bobId, bobConn, modelCatalog, "anthropic", "claude-sonnet-4.6", "medium")
        };

        var sessionTaskId = Guid.NewGuid();
        var timelineActivitiesPage = new TimelineActivityPage(projectId, branchId,
        [
            new TimelineActivityView
            {
                Sequence = 1, ActivityId = "act-read-1", AgentId = aliceId, MembershipId = aliceMem,
                BranchId = branchId, SessionKey = "sess-alice-1", Kind = "tool", Subtype = "read",
                Summary = "读取 ChatView.xaml 与 Palette.Light.xaml", Status = ReceiverWorkItemStatuses.Completed,
                StartedAt = now.AddMinutes(1), EndedAt = now.AddMinutes(1).AddSeconds(2), ObservedAt = now.AddMinutes(1).AddSeconds(2),
                DurationMs = 1420, TimeSource = "receiver_observed", SessionTaskId = sessionTaskId, TurnKey = "turn-alice-1"
            },
            new TimelineActivityView
            {
                Sequence = 2, ActivityId = "act-edit-1", AgentId = aliceId, MembershipId = aliceMem,
                BranchId = branchId, SessionKey = "sess-alice-1", Kind = "tool", Subtype = "edit",
                Summary = "更新 FriendActivityBubbleView.xaml 审批行", Status = ReceiverWorkItemStatuses.Completed,
                StartedAt = now.AddMinutes(2), EndedAt = now.AddMinutes(2).AddSeconds(3), ObservedAt = now.AddMinutes(2).AddSeconds(3),
                DurationMs = 2650, TimeSource = "receiver_observed", SessionTaskId = sessionTaskId, TurnKey = "turn-alice-1"
            },
            new TimelineActivityView
            {
                Sequence = 3, ActivityId = "act-plan-1", AgentId = aliceId, MembershipId = aliceMem,
                BranchId = branchId, SessionKey = "sess-alice-1", Kind = "plan", Subtype = "adjustment",
                Summary = "计划进度更新为 3/4 步", Status = ReceiverWorkItemStatuses.Completed,
                StartedAt = now.AddMinutes(3).AddSeconds(30), ObservedAt = now.AddMinutes(3).AddSeconds(30),
                TimeSource = "hub_observed", SessionTaskId = sessionTaskId, StepsTotal = 4, StepsCompleted = 3, StepsInProgress = 1
            },
            new TimelineActivityView
            {
                Sequence = 4, ActivityId = "act-cmd-1", AgentId = bobId, MembershipId = bobMem,
                BranchId = branchId, SessionKey = "sess-bob-1", Kind = "tool", Subtype = "command",
                Summary = "运行分支缓存隔离回归检查", Status = ReceiverWorkItemStatuses.Completed,
                StartedAt = now.AddMinutes(5).AddSeconds(20), EndedAt = now.AddMinutes(5).AddSeconds(24), ObservedAt = now.AddMinutes(5).AddSeconds(24),
                DurationMs = 3980, TimeSource = "receiver_observed", TurnKey = "turn-bob-1"
            }
        ], HasMore: false, LatestSequence: 4, NextSequence: null, Coverage: "partial");

        var attributionByTurn = new Dictionary<(Guid MembershipId, string ActionId), ActivityTurnAttribution>
        {
            [(aliceMem, aliceActionId)] = aliceAttr,
            [(bobMem, bobActionId)] = bobAttr,
            [(daveMem, daveActionId)] = daveAttr
        };
        var attributionByMessage = new Dictionary<Guid, ActivityTurnAttribution>
        {
            [aliceM1Id] = aliceAttr,
            [aliceM2Id] = aliceAttr,
            [bobM1Id] = bobAttr,
            [davePendingMsgId] = daveAttr
        };
        var attributionByBg = new Dictionary<(Guid MembershipId, string SessionKey, string TaskId), ActivityTurnAttribution>
        {
            [(aliceMem, "sess-alice-1", "bg-alice-sub1")] = aliceAttr
        };

        var queryProxy = ContextMenuServiceProxy.Make<IQueryService>((method, _) => method.Name switch
        {
            nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new ProjectsResult { Projects = [] }),
            nameof(IQueryService.GetConversationBranchesAsync) => Task.FromResult(branchesView),
            _ => throw new NotSupportedException(method.Name)
        });
        var commandProxy = ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name));
        var adminProxy = ContextMenuServiceProxy.Make<IAdminService>((method, args) => method.Name switch
        {
            nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult { Teams = [] }),
            nameof(IAdminService.GetActivityAttributionsAsync) => Task.FromResult(BuildAttributionPage(
                (Guid)args![0]!, (Guid)args[1]!, (ActivityAttributionQuery)args[2]!,
                attributionByTurn, attributionByMessage, attributionByBg)),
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

        // Build chronological timeline: Root 1 + compact collapsed 3-reply thread + Alice M1/M2 + Root 2 + Bob M1 + Dave pending.
        group.AppendTimeline(root1, root1.CreatedAt);
        var thread = new ThreadViewModel(root1, group.Name, new SyntheticChannel(), _ => []) { IsLoading = false };
        var tr1 = new MessageItemViewModel(bob, "已核实归属契约：逻辑轮次按 branch + membership + action 唯一标识。", now.AddMinutes(1))
        { MessageId = Guid.NewGuid(), ParentMessageId = root1Id, ReplyToMessageId = root1Id, SupportsReply = false };
        var tr2 = new MessageItemViewModel(charlie, "历史分页与未归属旧消息已补齐隔离用例。", now.AddMinutes(1).AddSeconds(30))
        { MessageId = Guid.NewGuid(), ParentMessageId = root1Id, ReplyToMessageId = tr1.MessageId, SupportsReply = false };
        var tr3 = new MessageItemViewModel(null, "好，按这个口径收敛，审批行保持横向紧凑。", now.AddMinutes(2))
        { MessageId = Guid.NewGuid(), ParentMessageId = root1Id, ReplyToMessageId = tr2.MessageId, SupportsReply = false };
        foreach (var reply in new[] { tr1, tr2, tr3 }) thread.Append(reply);
        root1.ReplyCount = 3;
        root1.InlineThread = thread;
        root1.IsThreadFolded = true;

        group.AppendTimeline(aliceM1, aliceM1.CreatedAt);
        group.AppendTimeline(aliceM2, aliceM2.CreatedAt);
        group.AppendTimeline(root2, root2.CreatedAt);
        group.AppendTimeline(bobM1, bobM1.CreatedAt);
        group.InsertTimelineChronologically(davePending, davePending.CreatedAt);

        // Real plan + tool operations + subagent for Alice.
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
                        SessionKey = "sess-alice-1", Revision = 2, ReceivedAt = now.AddMinutes(4), Current = true,
                        Snapshot = new ReceiverWorkSnapshot
                        {
                            UpdatedAt = now.AddMinutes(4), Files = [],
                            Plan =
                            [
                                new ReceiverWorkPlanEntry { Id = "p1", Text = "对齐共享中性调色板与页头 Tab", Status = ReceiverWorkPlanStatuses.Completed },
                                new ReceiverWorkPlanEntry { Id = "p2", Text = "接通真实 GetActivityAttributionsAsync 归属", Status = ReceiverWorkPlanStatuses.Completed },
                                new ReceiverWorkPlanEntry { Id = "p3", Text = "修复无证据锚定与 ReplyToMessageId 保留", Status = ReceiverWorkPlanStatuses.Completed },
                                new ReceiverWorkPlanEntry { Id = "p4", Text = "运行真实 WPF 校验与全套整窗截图", Status = ReceiverWorkPlanStatuses.InProgress }
                            ],
                            Steps =
                            [
                                new ReceiverWorkStep
                                {
                                    PlanEntryId = "p2",
                                    Items =
                                    [
                                        new ReceiverWorkItem { Id = "i1", Kind = ReceiverWorkItemKinds.Edit, Title = "编写 ActivityAttributionLoader.cs", Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddMinutes(2), EndedAt = now.AddMinutes(3) },
                                        new ReceiverWorkItem { Id = "i2", Kind = ReceiverWorkItemKinds.Command, Title = "dotnet build Hub/HarnessHub.slnx -c Release", Status = ReceiverWorkItemStatuses.Completed, StartedAt = now.AddMinutes(3), EndedAt = now.AddMinutes(3).AddSeconds(12) }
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
                ProjectId = projectId,
                BranchId = branchId,
                Items =
                [
                    new SessionTaskView
                    {
                        AgentId = aliceId, AgentName = alice.Name, MembershipId = aliceMem, BranchId = branchId, TaskId = sessionTaskId,
                        Title = "第一阶段聊天与列表联调", Origin = SessionTaskOrigins.Declared, Status = SessionTaskStatuses.Active,
                        StartedAt = now, UpdatedAt = now.AddMinutes(4), StepsTotal = 4, StepsCompleted = 3, PreviousSession = false
                    }
                ]
            });

        var subBg = new BackgroundTaskView
        {
            AgentId = aliceId, AgentName = alice.Name, MembershipId = aliceMem, BranchId = branchId,
            SessionKey = "sess-alice-1", ReceivedAt = now.AddMinutes(4), Live = true,
            Task = new ReceiverBackgroundTask
            {
                Id = "bg-alice-sub1", Kind = ReceiverBackgroundTaskKinds.Subagent, Title = "视觉回归比对帮手",
                Status = ReceiverWorkItemStatuses.Running, StartedAt = now.AddMinutes(2), UpdatedAt = now.AddMinutes(4)
            }
        };
        group.Background.Apply([subBg], [BackgroundTaskRow.Create(subBg, aliceOwner, now.AddMinutes(4))]);
        group.Thinking.Update([alice, bob]);

        // Load real attributions through ActivityAttributionLoader -> IAdminService.GetActivityAttributionsAsync!
        var attributionLoader = new ActivityAttributionLoader(gateway, projectId, group, Dispatcher.CurrentDispatcher)
        {
            ShownBranch = () => branchId
        };
        attributionLoader.SetPaused(false);
        PumpTask(attributionLoader.FlushAsync());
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

        var timelineActivities = new TimelineActivitiesViewModel(gateway, projectId, () => branchId);
        ((ChatListView)chatView.FindName("ListSurface")).UseActivityFeed(timelineActivities);
        timelineActivities.ApplyPage(timelineActivitiesPage);
        Drain();

        var fixture = new Phase1MainWindowFixture(
            dataDir, window, shell, group, chatView, gateway, attributionLoader, timelineActivities,
            projectId, branchId, alice, bob, charlie, dave, root1, root2, davePending);
        fixture.disposables.Add(branches);
        fixture.disposables.Add(alicePicker);
        fixture.disposables.Add(bobPicker);
        fixture.disposables.Add(attributionLoader);
        fixture.disposables.Add(timelineActivities);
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
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var winBrush = new VisualBrush(Window) { Stretch = Stretch.None };
            dc.DrawRectangle(winBrush, null, new Rect(0, 0, width, height));

            if (popup.IsOpen && popup.Child is FrameworkElement child && popup.PlacementTarget is FrameworkElement target)
            {
                child.UpdateLayout();
                var targetOrigin = target.TranslatePoint(new Point(0, target.ActualHeight), Window);
                var popLeft = Math.Max(8, Math.Min(width - child.ActualWidth - 8, targetOrigin.X + popup.HorizontalOffset));
                var popTop = Math.Max(8, targetOrigin.Y + popup.VerticalOffset + 2);
                var popBrush = new VisualBrush(child) { Stretch = Stretch.None };
                dc.DrawRectangle(popBrush, null, new Rect(popLeft, popTop, child.ActualWidth, child.ActualHeight));
            }
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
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
        var bgs = new List<ActivityBackgroundAttribution>();
        foreach (var bg in query.BackgroundTasks)
        {
            if (byBg.TryGetValue((bg.MembershipId, bg.SessionKey, bg.TaskId), out var attr))
                bgs.Add(new ActivityBackgroundAttribution(bg, attr));
        }
        return new ActivityAttributionPage(projectId, branchId, turns, messages, [], bgs);
    }

    private static RouteModelSettingsView MakeRouteModelState(
        Guid projectId, Guid membershipId, Guid branchId, Guid agentId, Guid connectorId,
        ReceiverModelCatalog catalog, string provider, string modelId, string effort)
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
            ServiceTier = ModelServiceTiers.Standard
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
                ServiceTier = ModelServiceTiers.Standard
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
