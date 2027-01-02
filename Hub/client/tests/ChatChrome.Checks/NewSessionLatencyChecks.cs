using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Security;

/// <summary>
/// Reproducible desktop latency checks for both "新建会话" entry paths:
/// 1) In-conversation new branch (GroupRailDetails / ConversationBranchesViewModel.CreateAndViewAsync -> ReloadForBranchAsync)
///    measuring button->create response separately from create->empty session visible & ready for input,
///    under held old-branch runtime snapshot, held old-branch members, held background refreshGate snapshot,
///    held old-branch historyGate LoadOlder, and slow model settings reads.
/// 2) Left-rail create conversation (MainWindowViewModel.SubmitCreateGroupAsync)
///    measuring submit->create response separately from create->new conversation selected & ready for input
///    while full GetProjectsAsync / LoadFriendsAsync list reads are delayed.
/// Synthetic in-process WPF fixtures only; no live Codex/Receiver or user database.
/// </summary>
internal static class NewSessionLatencyChecks
{
    private const int StallMs = 1200;
    private const double FastReadyBudgetMs = 700.0;

    public static int Run(bool assertBudgets, bool includeBranch = true, bool includeRail = false, bool deferInitialBranch = false)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var frame = new DispatcherFrame();
        var task = RunAsync(assertBudgets, includeBranch, includeRail, deferInitialBranch);
        _ = task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
            TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
        Console.WriteLine(assertBudgets
            ? $"PASS: new-session latency checks (branch={includeBranch}, rail={includeRail})"
            : $"MEASURE_DONE: new-session latency baseline (branch={includeBranch}, rail={includeRail})");
        return 0;
    }

    private static async Task RunAsync(bool assertBudgets, bool includeBranch, bool includeRail, bool deferInitialBranch)
    {
        if (includeBranch) await RunInConversationBranchScenariosAsync(assertBudgets);
        if (includeRail && deferInitialBranch) await RunLeftRailCreateConversationScenarioAsync(assertBudgets: false, deferInitialBranch: false);
        if (includeRail) await RunLeftRailCreateConversationScenarioAsync(assertBudgets, deferInitialBranch);
    }

    // ---- Path 1: 群/私聊内「新建会话」(CreateAndViewAsync -> ReloadForBranchAsync) ----

    private static async Task RunInConversationBranchScenariosAsync(bool assertBudgets)
    {
        using var hub = new LatencyBranchHub();
        var group = new GroupViewModel("合成群聊·新建会话延迟", "", [System.Windows.Media.Colors.Teal, System.Windows.Media.Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
        {
            ProjectId = hub.ProjectId
        };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        await connection.StartAsync();
        var branches = group.Branches!;
        await branches.RefreshAsync();

        var chat = new ChatView { DataContext = new ChatHostFixture(group) };
        var window = new Window
        {
            Content = chat,
            Width = 960,
            Height = 700,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = "Synthetic new-session latency — branch path"
        };
        window.Show();
        try
        {
            var history = (ChatHistoryHost)chat.FindName("MessageHistory")!;
            var composer = (TextBox)chat.FindName("Composer")!;
            await UntilAsync(() => !group.IsHistoryLoading && !history.IsPreparing && branches.ViewedBranchId == hub.B1, 15000, "initial B1 ready");

            // 1a. Normal baseline: create new empty branch from populated B1 (60 messages).
            var baseline = await MeasureBranchCreateAsync(hub, branches, group, history, composer, "1a_baseline_fast");
            if (assertBudgets)
                Assert(baseline.CreateToReadyMs < FastReadyBudgetMs, $"1a baseline create_to_ready too slow: {baseline.CreateToReadyMs:F1}ms");

            // 1b. Switch to populated B2 with HELD GetSnapshotAsync (1200ms) after B2's history is already shown, then create new empty branch!
            var heldB2Snapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            hub.NextSnapshotGate = heldB2Snapshot;
            branches.RequestSwitchCommand.Execute(branches.Branches.Single(b => b.BranchId == hub.B2));
            await UntilAsync(() => branches.ViewedBranchId == hub.B2 && !group.IsHistoryLoading && !history.IsPreparing, 10000, "B2 history shown while B2 snapshot still held");
            await UntilAsync(() => hub.SnapshotGateEntered, 5000, "B2 snapshot RPC in flight");
            _ = ReleaseAfterAsync(heldB2Snapshot, StallMs);
            var stalledOldSnapshot = await MeasureBranchCreateAsync(hub, branches, group, history, composer, "1b_held_old_branch_snapshot_1200ms");
            // Ensure late/cancelled old snapshot cannot corrupt the newly created branch once released.
            await heldB2Snapshot.Task;
            await Task.Delay(60);
            Assert(branches.ViewedBranchId == stalledOldSnapshot.BranchId && group.ShowsEmptyBranch && group.CanSend,
                "1b late old-branch snapshot corrupted newly created empty branch");
            if (assertBudgets)
                Assert(stalledOldSnapshot.CreateToReadyMs < FastReadyBudgetMs,
                    $"1b create_to_ready blocked by old-branch GetSnapshotAsync: {stalledOldSnapshot.CreateToReadyMs:F1}ms");

            // 1c. Switch back to B1 with HELD GetBranchMembersAsync (1200ms) while B1 history is already shown, then create new empty branch!
            var heldB1Members = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            hub.NextBranchMembersGate = heldB1Members;
            branches.RequestSwitchCommand.Execute(branches.Branches.Single(b => b.BranchId == hub.B1));
            await UntilAsync(() => branches.ViewedBranchId == hub.B1 && !group.IsHistoryLoading && !history.IsPreparing, 10000, "B1 history shown while B1 branch members held");
            await UntilAsync(() => hub.BranchMembersGateEntered, 5000, "B1 branch members RPC in flight");
            _ = ReleaseAfterAsync(heldB1Members, StallMs);
            var stalledOldMembers = await MeasureBranchCreateAsync(hub, branches, group, history, composer, "1c_held_old_branch_members_1200ms");
            await heldB1Members.Task;
            await Task.Delay(60);
            Assert(branches.ViewedBranchId == stalledOldMembers.BranchId && group.ShowsEmptyBranch && group.CanSend,
                "1c late old-branch members corrupted newly created empty branch");
            if (assertBudgets)
                Assert(stalledOldMembers.CreateToReadyMs < FastReadyBudgetMs,
                    $"1c create_to_ready blocked by old-branch GetBranchMembersAsync: {stalledOldMembers.CreateToReadyMs:F1}ms");

            // 1d. Background RefreshOnceAsync holding refreshGate on HELD GetSnapshotAsync (1200ms), then create new empty branch!
            branches.RequestSwitchCommand.Execute(branches.Branches.Single(b => b.BranchId == hub.B1));
            await UntilAsync(() => branches.ViewedBranchId == hub.B1 && !group.IsHistoryLoading && !history.IsPreparing, 10000, "B1 ready before 1d");
            await Task.Delay(120);
            var heldBgSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            hub.NextSnapshotGate = heldBgSnapshot;
            var bgRefresh = connection.RefreshAsync();
            await UntilAsync(() => hub.SnapshotGateEntered, 5000, "background RefreshAsync snapshot RPC in flight");
            _ = ReleaseAfterAsync(heldBgSnapshot, StallMs);
            var stalledRefreshGate = await MeasureBranchCreateAsync(hub, branches, group, history, composer, "1d_held_refreshGate_snapshot_1200ms");
            await Task.WhenAny(bgRefresh, Task.Delay(2500));
            if (assertBudgets)
                Assert(stalledRefreshGate.CreateToReadyMs < FastReadyBudgetMs,
                    $"1d create_to_ready blocked by background refreshGate GetSnapshotAsync: {stalledRefreshGate.CreateToReadyMs:F1}ms");

            // 1e. Old-branch LoadOlderAsync holding historyGate on HELD older GetBranchMessagesAsync (1200ms), then create new empty branch!
            branches.RequestSwitchCommand.Execute(branches.Branches.Single(b => b.BranchId == hub.B1));
            await UntilAsync(() => branches.ViewedBranchId == hub.B1 && !group.IsHistoryLoading && !history.IsPreparing, 10000, "B1 ready before 1e");
            await Task.Delay(120);
            var heldOlderPage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            hub.NextOlderMessagesGate = heldOlderPage;
            var olderEdge = group.Items.OfType<HistoryEdgeViewModel>().FirstOrDefault();
            Assert(olderEdge is not null && olderEdge.LoadCommand.CanExecute(null), "1e fixture B1 missing LoadOlder edge");
            olderEdge!.LoadCommand.Execute(null);
            await UntilAsync(() => hub.OlderMessagesGateEntered, 5000, "B1 LoadOlder RPC in flight");
            _ = ReleaseAfterAsync(heldOlderPage, StallMs);
            var stalledHistoryGate = await MeasureBranchCreateAsync(hub, branches, group, history, composer, "1e_held_historyGate_loadOlder_1200ms");
            await heldOlderPage.Task;
            if (assertBudgets)
                Assert(stalledHistoryGate.CreateToReadyMs < FastReadyBudgetMs,
                    $"1e create_to_ready blocked by old-branch historyGate LoadOlderAsync: {stalledHistoryGate.CreateToReadyMs:F1}ms");

            // 1f. Slow GetRouteModelSettingsAsync (1200ms) during new branch creation -> must NOT block empty branch readiness!
            var heldModelRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            hub.NextRouteModelGate = heldModelRead;
            _ = ReleaseAfterAsync(heldModelRead, StallMs);
            var slowModel = await MeasureBranchCreateAsync(hub, branches, group, history, composer, "1f_slow_model_settings_1200ms");
            if (assertBudgets)
                Assert(slowModel.CreateToReadyMs < FastReadyBudgetMs,
                    $"1f create_to_ready blocked by slow GetRouteModelSettingsAsync: {slowModel.CreateToReadyMs:F1}ms");
            await heldModelRead.Task;

            // 1g. Same-branch late reload snapshot must NOT overwrite a newer normal RefreshAsync!
            //     Hold the newly created branch's own reload GetSnapshotAsync (carrying stale receiver state),
            //     apply a newer normal RefreshAsync on the SAME branch, then release the old held reload snapshot.
            var staleInstance = Guid.NewGuid();
            var freshInstance = Guid.NewGuid();
            var staleReportedAt = DateTimeOffset.UtcNow.AddSeconds(-30);
            var freshReportedAt = DateTimeOffset.UtcNow;
            hub.SetReceiverState(staleInstance, ReceiverActivities.Idle, staleReportedAt, "stale-runtime");

            var heldSameBranchReloadSnapshot = new TaskCompletionSource<ProjectSnapshotView>(TaskCreationOptions.RunContinuationsAsynchronously);
            hub.NextCustomSnapshotTask = heldSameBranchReloadSnapshot.Task;
            hub.SnapshotGateEntered = false;
            var staleSnapshotPayload = hub.BuildCurrentSnapshot();

            var sameBranchSample = await MeasureBranchCreateAsync(hub, branches, group, history, composer, "1g_same_branch_late_snapshot_no_overwrite");
            await UntilAsync(() => hub.SnapshotGateEntered, 5000, "1g reload snapshot in flight");
            if (assertBudgets)
                Assert(sameBranchSample.CreateToReadyMs < FastReadyBudgetMs,
                    $"1g create_to_ready blocked by own reload snapshot: {sameBranchSample.CreateToReadyMs:F1}ms");

            // Stay on the SAME branch: update hub receiver state to newer values and run a normal RefreshAsync.
            hub.SetReceiverState(freshInstance, ReceiverActivities.Responding, freshReportedAt, "fresh-runtime");
            await connection.RefreshAsync();
            await UntilAsync(() =>
                group.Members.FirstOrDefault() is { Receiver.ReceiverInstanceId: var id } && id == freshInstance,
                5000, "1g newer normal RefreshAsync applied");
            var memberAfterNewer = group.Members.First();
            Assert(memberAfterNewer.Receiver.ReceiverInstanceId == freshInstance
                && memberAfterNewer.Responsibilities == "fresh-runtime",
                $"1g newer refresh did not apply expected receiver state (id={memberAfterNewer.Receiver.ReceiverInstanceId}, resp={memberAfterNewer.Responsibilities})");

            // Now release the older held reload snapshot for the SAME branch -> ApplyBranchRuntimeAfterReloadAsync must NOT overwrite!
            heldSameBranchReloadSnapshot.TrySetResult(staleSnapshotPayload);
            await Task.Delay(120);
            var memberAfterLate = group.Members.First();
            Assert(branches.ViewedBranchId == sameBranchSample.BranchId
                && memberAfterLate.Receiver.ReceiverInstanceId == freshInstance
                && memberAfterLate.Responsibilities == "fresh-runtime",
                $"1g late same-branch reload snapshot overwrote newer receiver state (expected {freshInstance}/fresh-runtime, got {memberAfterLate.Receiver.ReceiverInstanceId}/{memberAfterLate.Responsibilities})");
            Console.WriteLine($"new_session_late_snapshot_guard same_branch_preserved=True receiver_instance={memberAfterLate.Receiver.ReceiverInstanceId} state={memberAfterLate.Responsibilities}");
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task<BranchCreateSample> MeasureBranchCreateAsync(
        LatencyBranchHub hub,
        ConversationBranchesViewModel branches,
        GroupViewModel group,
        ChatHistoryHost history,
        TextBox composer,
        string label)
    {
        hub.ResetCreateTimestamp();
        var startTicks = Stopwatch.GetTimestamp();
        var watch = Stopwatch.StartNew();
        var created = await branches.CreateAndViewAsync();
        Assert(created is not null, $"{label}: CreateAndViewAsync returned null");
        var buttonToCreateRpcMs = hub.CreateResponseTicks > startTicks
            ? (hub.CreateResponseTicks - startTicks) * 1000.0 / Stopwatch.Frequency
            : watch.Elapsed.TotalMilliseconds;
        var createAndViewReturnMs = watch.Elapsed.TotalMilliseconds;

        // Wait until the empty new branch is genuinely visible & ready for input (no loading cover, empty branch state, CanSend, composer writable).
        await UntilAsync(() =>
            branches.ViewedBranchId == created!.BranchId
            && !group.IsHistoryLoading
            && !history.IsPreparing
            && group.ShowsEmptyBranch
            && group.CanSend
            && !composer.IsReadOnly,
            10000, $"{label} empty branch ready");
        var totalMs = watch.Elapsed.TotalMilliseconds;
        var createToReadyMs = Math.Max(0, totalMs - buttonToCreateRpcMs);
        Console.WriteLine($"new_session_branch label={label} button_to_create_rpc_ms={buttonToCreateRpcMs:F1} create_and_view_ms={createAndViewReturnMs:F1} create_to_ready_ms={createToReadyMs:F1} total_ms={totalMs:F1} branch_id={created!.BranchId}");
        return new BranchCreateSample(created.BranchId, buttonToCreateRpcMs, createToReadyMs, totalMs);
    }

    // ---- Path 2: 左栏创建对话 (MainWindowViewModel.SubmitCreateGroupAsync) ----

    private static async Task RunLeftRailCreateConversationScenarioAsync(bool assertBudgets, bool deferInitialBranch)
    {
        var dir = Path.Combine(Path.GetTempPath(), "HarnessHub-new-conv-latency-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var fixture = new CreateProjectFixture();
        var model = new MainWindowViewModel(new AppInfoStub(), fixture.Queries, fixture.Commands, fixture.Admin, fixture.Events, new AvatarStore(dir),
            entries: new MetaEntriesView
            {
                Http = true, Mcp = true, A2a = true, EventStream = true, ConversationBranches = true,
                NewBranchStart = true, DeferredGroupBranch = deferInitialBranch
            });
        var window = new MainWindow(model) { Width = 1120, Height = 760, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            await UntilAsync(() => !model.IsLoading && model.Groups.Count == 1 && model.SelectedGroup is { IsHistoryLoading: false },
                15000, "initial project loaded");
            var chat = (ChatView)window.FindName("ChatView")!;
            var history = (ChatHistoryHost)chat.FindName("MessageHistory")!;
            var composer = (TextBox)chat.FindName("Composer")!;
            await UntilAsync(() => !history.IsPreparing, 10000, "initial chat ready");

            // Open Create Group dialog (fast choices), pick friend + title.
            model.OpenCreateGroupCommand.Execute(null);
            await UntilAsync(() => model.IsCreateGroupOpen && model.CreateGroup.Choices.Count > 0, 10000, "create group dialog open");
            model.CreateGroup.Name = "新建延迟验证群";
            model.CreateGroup.Choices[0].IsSelected = true;

            // Now hold GetProjectsAsync (1200ms) and GetTeamAgentsAsync (1200ms) to simulate slow full list refresh after create!
            var heldProjectsList = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var heldFriendsList = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.NextGetProjectsGate = heldProjectsList;
            fixture.NextGetTeamAgentsGate = heldFriendsList;

            var submitWatch = Stopwatch.StartNew();
            model.CreateGroup.SubmitCommand.Execute(null);

            // Phase 1: submit -> CreateProjectWithInvitesAsync response
            await UntilAsync(() => fixture.LastCreatedProjectId is not null, 10000, "CreateProjectWithInvitesAsync returned");
            var submitToCreateMs = submitWatch.Elapsed.TotalMilliseconds;
            var createdId = fixture.LastCreatedProjectId!.Value;
            var afterCreateWatch = Stopwatch.StartNew();

            _ = ReleaseAfterAsync(heldProjectsList, StallMs);
            _ = ReleaseAfterAsync(heldFriendsList, StallMs);

            // Phase 2a: create response -> SelectedGroup switches to newly created conversation
            await UntilAsync(() => model.SelectedGroup?.ProjectId == createdId && !model.IsCreateGroupOpen,
                10000, "newly created conversation selected");
            var createToSelectedMs = afterCreateWatch.Elapsed.TotalMilliseconds;

            // Phase 2b: create response -> empty conversation visible & composer writable
            await UntilAsync(() =>
                model.SelectedGroup?.ProjectId == createdId
                && !model.SelectedGroup.IsHistoryLoading
                && !history.IsPreparing
                && model.SelectedGroup.CanSend
                && !composer.IsReadOnly,
                10000, "newly created conversation ready for input");
            var createToReadyMs = afterCreateWatch.Elapsed.TotalMilliseconds;

            await UntilAsync(() => !model.CreateGroup.IsBusy, 10000, "create group submit finished");
            var createToSubmitDoneMs = afterCreateWatch.Elapsed.TotalMilliseconds;
            var finishedBeforeDelayedLists = !heldProjectsList.Task.IsCompleted && !heldFriendsList.Task.IsCompleted;

            Console.WriteLine($"new_session_rail_create submit_to_create_ms={submitToCreateMs:F1} create_to_selected_ms={createToSelectedMs:F1} create_to_ready_ms={createToReadyMs:F1} create_to_submit_done_ms={createToSubmitDoneMs:F1} finished_before_delayed_lists={finishedBeforeDelayedLists}");

            // Wait for delayed GetProjectsAsync & GetTeamAgentsAsync to finish and confirm newly created conversation stays selected & intact.
            await Task.WhenAll(heldProjectsList.Task, heldFriendsList.Task);
            await Task.Delay(120);
            Assert(model.SelectedGroup?.ProjectId == createdId && model.Groups.Any(g => g.ProjectId == createdId),
                "delayed GetProjectsAsync lost or deselected the newly created conversation");
            var created = model.SelectedGroup!;
            Assert(fixture.DeferredBranchRequested == deferInitialBranch, "desktop must gate deferred creation on the Hub capability");
            if (deferInitialBranch)
            {
                var details = (HarnessHub.Client.Views.Shell.GroupRailDetails)window.FindName("RailDetails");
                Assert(created.IsNewConversation && created.Branches is { HasNoBranches: true }
                    && !created.HasRailBranches && chat.NewConversationHint.IsVisible
                    && details.FindName("EmptyCreateBranchButton") is null
                    && ((Button)details.FindName("CreateBranchButton")).Visibility == Visibility.Visible,
                    "creating a group should open its draft with no branch row and only the header add button");
                composer.Text = "合成首发草稿";
                created.LeaveNewConversation();
                Assert(!created.IsNewConversation, "leaving the draft should not reopen it automatically");
                model.OpenConversation(model.Groups.Single(group => group.ProjectId != createdId));
                model.OpenConversation(created);
                await UntilAsync(() => created.IsNewConversation && composer.Text == "合成首发草稿", 10000, "empty group reopens its draft");
                Assert(!created.HasRailBranches, "reopening the draft should not publish an empty branch");
                Assert(created.SendCommand.CanExecute(null), "the empty group draft cannot send");
                created.SendCommand.Execute(null);
                await UntilAsync(() => !created.IsNewConversation && !created.IsHistoryLoading && created.RailBranchesShown.Count == 1
                    && created.Items.OfType<MessageItemViewModel>().Any(message => message.Body == "合成首发草稿"), 10000, "first sent message opens the new branch");
                Console.WriteLine("PASS: group creation and re-entry open a local draft; only the first send publishes a branch and its message");
            }
            else
            {
                Assert(!created.IsNewConversation && created.Branches?.HasNoBranches == false,
                    "a legacy Hub keeps the eagerly created initial branch");
            }

            if (assertBudgets)
            {
                Assert(finishedBeforeDelayedLists,
                    $"left-rail create waited for delayed GetProjectsAsync/GetTeamAgentsAsync (selected={createToSelectedMs:F1}ms ready={createToReadyMs:F1}ms submit={createToSubmitDoneMs:F1}ms)");
                Assert(createToSelectedMs < FastReadyBudgetMs, $"left-rail create_to_selected exceeded budget: {createToSelectedMs:F1}ms");
                Assert(createToReadyMs < FastReadyBudgetMs, $"left-rail create_to_ready exceeded budget: {createToReadyMs:F1}ms");
                Assert(createToSubmitDoneMs < FastReadyBudgetMs, $"left-rail submit remained busy too long: {createToSubmitDoneMs:F1}ms");
            }
        }
        finally
        {
            if (window.IsVisible) window.Close();
            model.Shutdown();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static async Task ReleaseAfterAsync(TaskCompletionSource gate, int delayMs)
    {
        await Task.Delay(delayMs);
        gate.TrySetResult();
    }

    private static async Task UntilAsync(Func<bool> condition, int timeoutMs, string what)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException($"timed out waiting for {what}");
            await Task.Delay(10);
        }
    }

    private static UsageSummaryView EmptyUsage() => new()
    {
        Scope = UsageScopes.Project,
        CostByCurrency = [],
        InputTokens = new UsageMetricSummary { Quality = "unknown", Completeness = "unknown" },
        OutputTokens = new UsageMetricSummary { Quality = "unknown", Completeness = "unknown" },
        TotalTokens = new UsageMetricSummary { Quality = "unknown", Completeness = "unknown" }
    };

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed record BranchCreateSample(Guid BranchId, double ButtonToCreateMs, double CreateToReadyMs, double TotalMs);

    private sealed class AppInfoStub : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new("Code Party", ContractInfo.Version);
    }

    private sealed class ChatHostFixture(GroupViewModel group)
    {
        public GroupViewModel SelectedGroup => group;
        public bool HasGroup => true;
        public bool IsDirectChat => group.IsDirect;
    }

    // ---- Synthetic controllable hub for Path 1 (in-conversation branch creation) ----

    private sealed class LatencyBranchHub : IDisposable
    {
        public Guid ProjectId { get; } = Guid.NewGuid();
        public Guid TeamId { get; } = Guid.NewGuid();
        public Guid B1 { get; } = Guid.NewGuid();
        public Guid B2 { get; } = Guid.NewGuid();

        private readonly object gate = new();
        private readonly List<ConversationBranchView> branches = [];
        private readonly Dictionary<Guid, List<MessageView>> messages = [];
        private MemberView friend;
        private long revision = 2;
        private int nextOrdinal = 3;
        private long eventCursor = 100;

        public TaskCompletionSource? NextSnapshotGate { get; set; }
        public Task<ProjectSnapshotView>? NextCustomSnapshotTask { get; set; }
        public volatile bool SnapshotGateEntered;
        public TaskCompletionSource? NextBranchMembersGate { get; set; }
        public volatile bool BranchMembersGateEntered;
        public TaskCompletionSource? NextOlderMessagesGate { get; set; }
        public volatile bool OlderMessagesGateEntered;
        public TaskCompletionSource? NextRouteModelGate { get; set; }
        public volatile bool RouteModelGateEntered;
        public long CreateStartTicks;
        public long CreateResponseTicks;

        public ServiceGateway Gateway { get; }

        public LatencyBranchHub()
        {
            var now = DateTimeOffset.UtcNow;
            var agentId = Guid.NewGuid();
            var membershipId = Guid.NewGuid();
            var connectorId = Guid.NewGuid();
            friend = new MemberView
            {
                AgentId = agentId,
                MembershipId = membershipId,
                ParticipationConnectorId = connectorId,
                Name = "小岚",
                Role = "developer",
                Responsibilities = "",
                Permissions = PermissionNames.All.ToArray(),
                Archived = false,
                Version = 1,
                ActiveRunCount = 0,
                Receiver = new ReceiverStatusView
                {
                    Status = ReceiverStatuses.Live,
                    Session = ReceiverSessionStates.Ready,
                    Activity = ReceiverActivities.Idle,
                    ReceiverInstanceId = Guid.NewGuid(),
                    ReportedAt = now,
                    ExpiresAt = now.AddMinutes(10),
                    Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 }
                }
            };

            branches.Add(new ConversationBranchView
            {
                BranchId = B1, ProjectId = ProjectId, Ordinal = 1, Title = "主分支 1", IsActive = true,
                MessageCount = 80, CreatedAt = now.AddHours(-2), LastActiveAt = now.AddMinutes(-1), Version = 1
            });
            branches.Add(new ConversationBranchView
            {
                BranchId = B2, ProjectId = ProjectId, Ordinal = 2, Title = "分支 2", IsActive = false,
                MessageCount = 60, CreatedAt = now.AddHours(-1), LastActiveAt = now.AddMinutes(-2), Version = 1
            });
            messages[B1] = MakeMessages(B1, 80, now.AddHours(-2));
            messages[B2] = MakeMessages(B2, 60, now.AddHours(-1));

            var queries = SearchChecksProxy.Make<IQueryService>((method, args) => method.Name switch
            {
                nameof(IQueryService.GetSnapshotAsync) => GetSnapshotAsync((CancellationToken)args![1]!),
                nameof(IQueryService.GetBranchMessagesAsync) => GetBranchMessagesAsync((Guid)args![1]!, (string?)args[2], (int?)args[3], (CancellationToken)args[4]!),
                nameof(IQueryService.GetMessagesAsync) => GetBranchMessagesAsync(B1, (string?)args![1], (int?)args[2], (CancellationToken)args[3]!),
                nameof(IQueryService.GetConversationBranchesAsync) => Task.FromResult(BranchListView()),
                nameof(IQueryService.GetBranchMembersAsync) => GetBranchMembersAsync((Guid)args![1]!, (CancellationToken)args[2]!),
                _ => throw new NotSupportedException(method.Name)
            });

            var admin = SearchChecksProxy.Make<IAdminService>((method, args) => method.Name switch
            {
                nameof(IAdminService.CreateConversationBranchAsync) => CreateBranchAsync((CreateConversationBranchCommand)args![1]!),
                nameof(IAdminService.GetBranchSessionsAsync) => Task.FromResult(new BranchSessionListView
                {
                    ProjectId = ProjectId, Items = [], UnsupportedMembershipIds = []
                }),
                nameof(IAdminService.GetRouteModelSettingsAsync) => GetRouteModelSettingsAsync((Guid)args![1]!, (CancellationToken)args[3]!),
                nameof(IAdminService.GetReceiverWorkAsync) => Task.FromResult(new ReceiverWorkListView { ProjectId = ProjectId, Items = [] }),
                nameof(IAdminService.SetForegroundBranchesAsync) => Task.CompletedTask,
                _ => throw new NotSupportedException(method.Name)
            });

            var commands = SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name));
            var events = SearchChecksProxy.Make<IEventStreamService>((method, args) => method.Name switch
            {
                nameof(IEventStreamService.ReadAsync) => ReadEventsAsync((CancellationToken)args![2]!),
                _ => throw new NotSupportedException(method.Name)
            });

            Gateway = new ServiceGateway(queries, commands, admin, events);
        }

        public void ResetCreateTimestamp()
        {
            CreateStartTicks = 0;
            CreateResponseTicks = 0;
        }

        private List<MessageView> MakeMessages(Guid branchId, int count, DateTimeOffset start) =>
            Enumerable.Range(0, count).Select(index => new MessageView
            {
                MessageId = Guid.NewGuid(),
                ProjectId = ProjectId,
                ThreadId = Guid.NewGuid(),
                AuthorPrincipalId = index % 2 == 0 ? "local-user" : "",
                AuthorAgentId = index % 2 == 0 ? null : friend.AgentId,
                Body = $"分支消息 {index}",
                Kind = "text",
                Mentions = [],
                CreatedAt = start.AddMinutes(index),
                BranchId = branchId
            }).ToList();

        public void SetReceiverState(Guid receiverInstanceId, string activity, DateTimeOffset reportedAt, string responsibilities)
        {
            lock (gate)
            {
                eventCursor++;
                friend = friend with
                {
                    Responsibilities = responsibilities,
                    Receiver = friend.Receiver! with
                    {
                        ReceiverInstanceId = receiverInstanceId,
                        Activity = activity,
                        ReportedAt = reportedAt,
                        ExpiresAt = reportedAt.AddMinutes(10)
                    }
                };
            }
        }

        public ProjectSnapshotView BuildCurrentSnapshot()
        {
            lock (gate)
            {
                return new ProjectSnapshotView
                {
                    Project = new ProjectView
                    {
                        ProjectId = ProjectId,
                        TeamId = TeamId,
                        Name = "合成群聊·新建会话延迟",
                        ConversationKind = ConversationKinds.Group,
                        Version = 1,
                        DispatchPaused = false,
                        CreatedAt = DateTimeOffset.UtcNow.AddHours(-3),
                        UserCallName = "Exia",
                        ActiveBranchId = B1,
                        BranchRevision = revision
                    },
                    Members = [friend],
                    Tasks = [],
                    RecentMessages = [],
                    ActiveRuns = [],
                    Usage = EmptyUsage(),
                    EventCursor = eventCursor,
                    GeneratedAt = DateTimeOffset.UtcNow
                };
            }
        }

        private async Task<ProjectSnapshotView> GetSnapshotAsync(CancellationToken cancellationToken)
        {
            Task<ProjectSnapshotView>? customTask;
            TaskCompletionSource? gateToWait;
            lock (gate)
            {
                customTask = NextCustomSnapshotTask;
                NextCustomSnapshotTask = null;
                gateToWait = customTask is null ? NextSnapshotGate : null;
                if (gateToWait is not null) NextSnapshotGate = null;
                if (customTask is not null || gateToWait is not null) SnapshotGateEntered = true;
            }
            if (customTask is not null)
                return await customTask.WaitAsync(cancellationToken);
            if (gateToWait is not null)
                await gateToWait.Task.WaitAsync(cancellationToken);

            return BuildCurrentSnapshot();
        }

        private async Task<MembersResult> GetBranchMembersAsync(Guid branchId, CancellationToken cancellationToken)
        {
            TaskCompletionSource? gateToWait;
            lock (gate)
            {
                gateToWait = NextBranchMembersGate;
                NextBranchMembersGate = null;
                if (gateToWait is not null) BranchMembersGateEntered = true;
            }
            if (gateToWait is not null)
                await gateToWait.Task.WaitAsync(cancellationToken);

            return new MembersResult
            {
                Members = [friend]
            };
        }

        private async Task<PageResult<MessageView>> GetBranchMessagesAsync(Guid branchId, string? cursor, int? limit, CancellationToken cancellationToken)
        {
            if (cursor is not null)
            {
                TaskCompletionSource? gateToWait;
                lock (gate)
                {
                    gateToWait = NextOlderMessagesGate;
                    NextOlderMessagesGate = null;
                    if (gateToWait is not null) OlderMessagesGateEntered = true;
                }
                if (gateToWait is not null)
                    await gateToWait.Task.WaitAsync(cancellationToken);
            }

            lock (gate)
            {
                var all = messages.GetValueOrDefault(branchId) ?? [];
                var take = limit ?? 50;
                if (cursor is null)
                {
                    var slice = all.TakeLast(take).ToArray();
                    var next = all.Count > take ? "older-1" : null;
                    return new PageResult<MessageView> { Items = slice, NextCursor = next, EventCursor = eventCursor };
                }
                var older = all.Take(Math.Max(0, all.Count - take)).ToArray();
                return new PageResult<MessageView> { Items = older, NextCursor = null, EventCursor = eventCursor };
            }
        }

        private async Task<RouteModelSettingsView> GetRouteModelSettingsAsync(Guid membershipId, CancellationToken cancellationToken)
        {
            TaskCompletionSource? gateToWait;
            lock (gate)
            {
                gateToWait = NextRouteModelGate;
                NextRouteModelGate = null;
                if (gateToWait is not null) RouteModelGateEntered = true;
            }
            if (gateToWait is not null)
                await gateToWait.Task.WaitAsync(cancellationToken);

            return new RouteModelSettingsView
            {
                ProjectId = ProjectId,
                MembershipId = membershipId,
                AgentId = friend.AgentId,
                ConnectorId = friend.ParticipationConnectorId!.Value,
                Supported = true,
                Online = true,
                RouteRevision = 1,
                Catalog = new ReceiverModelCatalog { Version = "1", Models = [new ReceiverModelOption { ModelId = "synthetic-model", ReasoningEfforts = [] }] },
                Effective = new RouteModelEffectiveSelection { Source = RouteModelSources.NativeDefault }
            };
        }

        private Task<CommandResult<ConversationBranchesView>> CreateBranchAsync(CreateConversationBranchCommand command)
        {
            CreateStartTicks = Stopwatch.GetTimestamp();
            ConversationBranchesView view;
            lock (gate)
            {
                var id = Guid.NewGuid();
                var ordinal = nextOrdinal++;
                revision++;
                eventCursor++;
                var now = DateTimeOffset.UtcNow;
                branches.Insert(0, new ConversationBranchView
                {
                    BranchId = id,
                    ProjectId = ProjectId,
                    Ordinal = ordinal,
                    Title = command.Title ?? $"会话 {ordinal}",
                    IsActive = false,
                    MessageCount = 0,
                    CreatedAt = now,
                    LastActiveAt = now,
                    Version = 1
                });
                messages[id] = [];
                view = BranchListView();
            }
            CreateResponseTicks = Stopwatch.GetTimestamp();
            return Task.FromResult(new CommandResult<ConversationBranchesView>
            {
                RequestId = Guid.NewGuid().ToString("N"),
                CommandId = Guid.NewGuid(),
                Data = view,
                EventCursor = eventCursor
            });
        }

        private ConversationBranchesView BranchListView() => new()
        {
            ProjectId = ProjectId,
            ActiveBranchId = B1,
            BranchRevision = revision,
            Branches = branches.ToArray()
        };

        private async IAsyncEnumerable<ProjectEventView> ReadEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }

        public void Dispose() { }
    }

    // ---- Synthetic controllable hub for Path 2 (left-rail Create Conversation) ----

    private sealed class CreateProjectFixture
    {
        private readonly object gate = new();
        private readonly Guid teamId = Guid.NewGuid();
        private readonly Guid agentId = Guid.NewGuid();
        private readonly Guid connectorId = Guid.NewGuid();
        private readonly List<ProjectEntry> projects = [];

        public TaskCompletionSource? NextGetProjectsGate { get; set; }
        public TaskCompletionSource? NextGetTeamAgentsGate { get; set; }
        public Guid? LastCreatedProjectId { get; private set; }
        public bool DeferredBranchRequested { get; private set; }

        public IQueryService Queries { get; }
        public ICommandService Commands { get; }
        public IAdminService Admin { get; }
        public IEventStreamService Events { get; }

        public CreateProjectFixture()
        {
            var existingId = Guid.NewGuid();
            var existingBranch = Guid.NewGuid();
            projects.Add(new ProjectEntry(
                new ProjectView
                {
                    ProjectId = existingId,
                    TeamId = teamId,
                    Name = "已有群聊",
                    ConversationKind = ConversationKinds.Group,
                    Version = 1,
                    DispatchPaused = false,
                    CreatedAt = DateTimeOffset.UtcNow.AddHours(-2),
                    UserCallName = "Exia",
                    ActiveBranchId = existingBranch,
                    BranchRevision = 1
                },
                existingBranch,
                CreateMember()));

            Queries = SearchChecksProxy.Make<IQueryService>((method, args) => method.Name switch
            {
                nameof(IQueryService.GetProjectsAsync) => GetProjectsAsync((CancellationToken)args![0]!),
                nameof(IQueryService.GetSnapshotAsync) => Task.FromResult(Entry((Guid)args![0]!).Snapshot()),
                nameof(IQueryService.GetBranchMessagesAsync) or nameof(IQueryService.GetMessagesAsync)
                    or nameof(IQueryService.GetTimelineMessagesAsync) => Task.FromResult(Entry((Guid)args![0]!).History()),
                nameof(IQueryService.GetConversationBranchesAsync) => Task.FromResult(Entry((Guid)args![0]!).Branches()),
                _ => throw new NotSupportedException(method.Name)
            });

            Admin = SearchChecksProxy.Make<IAdminService>((method, args) => method.Name switch
            {
                nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult
                {
                    Teams = [new TeamView { TeamId = teamId, Name = "合成团队", CreatedAt = DateTimeOffset.UtcNow.AddDays(-1) }]
                }),
                nameof(IAdminService.GetTeamAgentsAsync) => GetTeamAgentsAsync((CancellationToken)args![1]!),
                nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(new ConnectorsResult
                {
                    Connectors =
                    [
                        new ConnectorView
                        {
                            ConnectorId = connectorId,
                            AgentId = agentId,
                            EntryType = "receiver",
                            ProjectAllowlist = [],
                            Capabilities = [],
                            DisplayName = "合成连接器",
                            HarnessName = "codex",
                            LocalWorkspaceRoot = @"D:\Synthetic",
                            IsReceiverOnline = true,
                            LastSeenAt = DateTimeOffset.UtcNow
                        }
                    ]
                }),
                nameof(IAdminService.CreateProjectWithInvitesAsync) => CreateProjectWithInvitesAsync((CreateProjectWithInvitesCommand)args![1]!),
                nameof(IAdminService.GetBranchSessionsAsync) => Task.FromResult(new BranchSessionListView
                {
                    ProjectId = (Guid)args![0]!, Items = [], UnsupportedMembershipIds = []
                }),
                nameof(IAdminService.GetReceiverWorkAsync) => Task.FromResult(new ReceiverWorkListView { ProjectId = (Guid)args![0]!, Items = [] }),
                nameof(IAdminService.GetRouteModelSettingsAsync) => Task.FromResult(new RouteModelSettingsView
                {
                    ProjectId = (Guid)args![0]!, MembershipId = (Guid)args![1]!, AgentId = agentId, ConnectorId = connectorId,
                    Supported = true, Online = true, RouteRevision = 1,
                    Catalog = new ReceiverModelCatalog { Version = "1", Models = [] },
                    Effective = new RouteModelEffectiveSelection { Source = RouteModelSources.NativeDefault }
                }),
                nameof(IAdminService.SetForegroundBranchesAsync) => Task.CompletedTask,
                _ => throw new NotSupportedException(method.Name)
            });

            Commands = SearchChecksProxy.Make<ICommandService>((method, args) => method.Name == nameof(ICommandService.SendMessageAsync)
                ? Task.FromResult(Entry((Guid)args![0]!).SendFirst((SendMessageCommand)args[1]!))
                : throw new NotSupportedException(method.Name));
            Events = SearchChecksProxy.Make<IEventStreamService>((method, args) => method.Name switch
            {
                nameof(IEventStreamService.ReadAsync) => ReadEventsAsync((CancellationToken)args![2]!),
                _ => throw new NotSupportedException(method.Name)
            });
        }

        private MemberView CreateMember() => new()
        {
            AgentId = agentId,
            MembershipId = Guid.NewGuid(),
            ParticipationConnectorId = connectorId,
            Name = "合成好友",
            Role = "developer",
            Responsibilities = "",
            Permissions = PermissionNames.All.ToArray(),
            Archived = false,
            Version = 1,
            ActiveRunCount = 0,
            Receiver = new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live,
                Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Idle,
                ReceiverInstanceId = Guid.NewGuid(),
                ReportedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10),
                Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 }
            }
        };

        private async Task<ProjectsResult> GetProjectsAsync(CancellationToken cancellationToken)
        {
            TaskCompletionSource? gateToWait;
            lock (gate)
            {
                gateToWait = NextGetProjectsGate;
                NextGetProjectsGate = null;
            }
            if (gateToWait is not null)
                await gateToWait.Task.WaitAsync(cancellationToken);

            lock (gate)
            {
                return new ProjectsResult { Projects = projects.Select(p => p.Project).ToArray() };
            }
        }

        private async Task<AgentsResult> GetTeamAgentsAsync(CancellationToken cancellationToken)
        {
            TaskCompletionSource? gateToWait;
            lock (gate)
            {
                gateToWait = NextGetTeamAgentsGate;
                NextGetTeamAgentsGate = null;
            }
            if (gateToWait is not null)
                await gateToWait.Task.WaitAsync(cancellationToken);

            return new AgentsResult
            {
                Agents =
                [
                    new AgentAdminView
                    {
                        AgentId = agentId,
                        TeamId = teamId,
                        Name = "合成好友",
                        Role = "developer",
                        Responsibilities = "",
                        Permissions = PermissionNames.All.ToArray(),
                        Archived = false,
                        Version = 1,
                        ActiveConnectorCount = 1,
                        ConnectorLastSeenAt = DateTimeOffset.UtcNow
                    }
                ]
            };
        }

        private Task<CommandResult<ProjectView>> CreateProjectWithInvitesAsync(CreateProjectWithInvitesCommand command)
        {
            ProjectView created;
            lock (gate)
            {
                var projectId = Guid.NewGuid();
                DeferredBranchRequested = command.DeferInitialBranch;
                var branchId = command.DeferInitialBranch ? Guid.Empty : Guid.NewGuid();
                created = new ProjectView
                {
                    ProjectId = projectId,
                    TeamId = teamId,
                    Name = command.Name,
                    Repository = command.Repository,
                    ConversationKind = ConversationKinds.Group,
                    Version = 1,
                    DispatchPaused = false,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UserCallName = "Exia",
                    ActiveBranchId = branchId,
                    BranchRevision = command.DeferInitialBranch ? 0 : 1,
                    ReceiversLocked = command.LockReceivers
                };
                projects.Add(new ProjectEntry(created, branchId, CreateMember()));
                LastCreatedProjectId = projectId;
            }
            return Task.FromResult(new CommandResult<ProjectView>
            {
                RequestId = Guid.NewGuid().ToString("N"),
                CommandId = Guid.NewGuid(),
                Data = created,
                EventCursor = 10
            });
        }

        private ProjectEntry Entry(Guid projectId)
        {
            lock (gate) return projects.Single(p => p.Project.ProjectId == projectId);
        }

        private async IAsyncEnumerable<ProjectEventView> ReadEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }

        private sealed class ProjectEntry(ProjectView project, Guid branchId, MemberView member)
        {
            private MessageView? firstMessage;
            public ProjectView Project { get; private set; } = project;

            public PageResult<MessageView> History() => new()
            {
                Items = firstMessage is { } message ? [message] : [], EventCursor = 10
            };

            public CommandResult<SendMessageResult> SendFirst(SendMessageCommand command)
            {
                Assert(branchId == Guid.Empty && command.StartNewBranch == true && command.BranchId is null,
                    "first send must create the branch atomically");
                branchId = Guid.NewGuid();
                Project = Project with { ActiveBranchId = branchId, BranchRevision = 1, Version = 2, MessageCount = 1 };
                var id = Guid.NewGuid();
                firstMessage = new MessageView
                {
                    ProjectId = Project.ProjectId, BranchId = branchId, MessageId = id, ThreadId = id,
                    ClientMessageId = command.ClientMessageId, Body = command.Body, Kind = "text",
                    AuthorPrincipalId = "synthetic-user", Mentions = [], CreatedAt = DateTimeOffset.UtcNow
                };
                return new CommandResult<SendMessageResult>
                {
                    RequestId = "first", CommandId = Guid.NewGuid(), EventCursor = 10,
                    Data = new SendMessageResult
                    {
                        MessageId = id, ThreadId = id, CreatedAt = firstMessage.CreatedAt,
                        BranchId = branchId, Branch = Branches().Branches.Single()
                    }
                };
            }

            public ProjectSnapshotView Snapshot() => new()
            {
                Project = Project,
                Members = [member],
                Tasks = [],
                RecentMessages = History().Items,
                ActiveRuns = [],
                Usage = EmptyUsage(),
                EventCursor = 10,
                GeneratedAt = DateTimeOffset.UtcNow
            };

            public ConversationBranchesView Branches() => new()
            {
                ProjectId = Project.ProjectId,
                ActiveBranchId = branchId,
                BranchRevision = Project.BranchRevision,
                Branches = branchId == Guid.Empty ? [] :
                [
                    new ConversationBranchView
                    {
                        BranchId = branchId,
                        ProjectId = Project.ProjectId,
                        Ordinal = 1,
                        Title = "会话 1",
                        IsActive = true,
                        MessageCount = firstMessage is null ? 0 : 1,
                        CreatedAt = Project.CreatedAt,
                        LastActiveAt = Project.CreatedAt,
                        Version = 1
                    }
                ]
            };
        }
    }
}
