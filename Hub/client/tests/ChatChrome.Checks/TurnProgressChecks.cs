using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

internal static class TurnProgressChecks
{
    private static readonly string[] BannedUiTokens = ["思考中", "正在思考", "正在回应", "开始思考", "思考结束"];

    public static void Run()
    {
        var previousLanguage = AppLocalization.Current.Choice;
        try
        {
            AppLocalization.Current.Apply(LanguageChoice.ZhCn);
            CheckReceiverMemberConnectionThinkingActivityAndDetail();
            CheckBranchStatusAndSummary();
            CheckTurnControlsPriorityAndTaskIsolation();
            CheckOpenMemberCardUpstreamRecoveryAndPersistentDisconnect();
            CheckEnglishLocalizationParity();
        }
        finally
        {
            AppLocalization.Current.Apply(previousLanguage);
        }

        Console.WriteLine("PASS: UX-04.06 turn progress across 9 Desktop surfaces (E5 工作中 vs 处理中·原生进展未确认, priority gates, monotonic clock, Stop invariance, en-US parity)");
    }

    private static void CheckReceiverMemberConnectionThinkingActivityAndDetail()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var now = clock.GetUtcNow();
        var member = new MemberViewModel("小岚", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            ParticipationConnectorId = Guid.NewGuid()
        };
        var second = new MemberViewModel("阿澈", "reviewer", Colors.Coral, Colors.Goldenrod, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            ParticipationConnectorId = Guid.NewGuid()
        };
        var group = new GroupViewModel("UX-04.06 测试群", "主题", [Colors.CadetBlue, Colors.SteelBlue], [member, second], new NoopChannel(), clock);
        using var detail = new ActivityDetailViewModel(group, member);
        var execution1 = Guid.NewGuid();
        var action1 = "e" + Guid.NewGuid().ToString("N");
        var startedAt = now.AddSeconds(-40);

        // 1. Pre-E5 active_turn with NativeProgressAt == null: honest fallback with NO fabricated clock.
        var preE5Turn = new ReceiverActiveTurn { ExecutionId = execution1, ActionId = action1, StartedAt = startedAt, NativeProgressAt = null };
        ApplyReport(member, now, ReceiverActivities.Responding, preE5Turn, activitySince: startedAt);
        var connUnconfirmed = ConnectionStatus.Evaluate(1, now, member.Receiver, hasActiveRuns: false, now);
        AssertNoBanned(member.Receiver.Headline, member.Receiver.Reason, connUnconfirmed?.Text, connUnconfirmed?.Detail, member.ChatStatusText);
        Assert(member.Receiver.IsResponding && !member.Receiver.IsProgressConfirmed, "pre-E5 responding must keep IsResponding=true and IsProgressConfirmed=false");
        Assert(member.Receiver.Headline == "处理中 · 原生进展未确认", $"expected unconfirmed headline, got '{member.Receiver.Headline}'");
        Assert(connUnconfirmed is { State: ConnectionState.Busy, Text: "处理中 · 原生进展未确认" }, $"unexpected unconfirmed connection state: {connUnconfirmed}");
        Assert(member.ChatStatusText == "处理中 · 原生进展未确认" && member.IsBusy, $"unexpected member status: '{member.ChatStatusText}' busy={member.IsBusy}");

        group.Thinking.Update([member]);
        var row = group.Activity.Rows.Single(r => ReferenceEquals(r.Member, member));
        AssertNoBanned(group.Thinking.Text, group.Thinking.AccessibleText, group.Thinking.Announcement, row.StateText, row.TipText, detail.StateText, detail.TitleState);
        Assert(group.Thinking.IsVisible && group.Thinking.Text == "小岚 处理中 · 原生进展未确认", $"unconfirmed thinking text fabricated clock: '{group.Thinking.Text}'");
        Assert(row.StateText == "处理中 · 原生进展未确认" && !row.HasElapsed && row.ElapsedText == string.Empty, $"activity pill fabricated elapsed for pre-E5: elapsed='{row.ElapsedText}'");
        Assert(detail.StateText == "处理中 · 原生进展未确认" && detail.TitleState == detail.StateText && !detail.HasElapsed && detail.ElapsedText == string.Empty,
            $"detail fabricated elapsed for pre-E5: state='{detail.StateText}', title='{detail.TitleState}', elapsed='{detail.ElapsedText}'");

        // 2. First E5 arrives on same turn: switches to 工作中 and ticks ONLY from NativeProgressAt (not StartedAt).
        var e5At = now.AddSeconds(-5);
        var e5Turn = preE5Turn with { NativeProgressAt = e5At };
        ApplyReport(member, now, ReceiverActivities.Responding, e5Turn, activitySince: startedAt);
        group.Thinking.Update([member]);
        clock.Advance(TimeSpan.FromSeconds(1));
        group.Thinking.RefreshClock();
        var connConfirmed = ConnectionStatus.Evaluate(1, clock.GetUtcNow(), member.Receiver, hasActiveRuns: false, clock.GetUtcNow());
        AssertNoBanned(member.Receiver.Headline, connConfirmed?.Text, member.ChatStatusText, group.Thinking.Text, group.Thinking.Announcement, row.StateText, detail.StateText);
        Assert(member.Receiver.IsProgressConfirmed && member.Receiver.Headline == "工作中", $"expected E5 headline 工作中, got '{member.Receiver.Headline}'");
        Assert(connConfirmed is { State: ConnectionState.Busy, Text: "工作中" }, $"expected E5 connection 工作中, got {connConfirmed}");
        Assert(member.ChatStatusText == "工作中" && member.IsBusy, $"expected E5 chat status 工作中, got '{member.ChatStatusText}'");
        Assert(group.Thinking.Text.StartsWith("小岚 工作中 · 6 ", StringComparison.Ordinal),
            $"E5 timer did not start from NativeProgressAt (~6s, not 40s StartedAt): '{group.Thinking.Text}'");
        Assert(row.StateText == "工作中" && row.HasElapsed, $"activity row missing confirmed working/elapsed: state='{row.StateText}', elapsed='{row.ElapsedText}'");
        Assert(detail.StateText == "工作中" && detail.TitleState == detail.StateText && detail.HasElapsed,
            $"detail missing confirmed working/elapsed: state='{detail.StateText}', title='{detail.TitleState}', elapsed='{detail.ElapsedText}'");

        // 3. Mixed group (E5 confirmed + unconfirmed) groups cleanly without banned text.
        ApplyReport(second, clock.GetUtcNow(), ReceiverActivities.Responding, null, activitySince: startedAt);
        group.Thinking.Update([member, second]);
        AssertNoBanned(group.Thinking.Text, group.Thinking.AccessibleText);
        Assert(group.Thinking.Text == "小岚 工作中；阿澈 处理中 · 原生进展未确认", $"unexpected mixed group text: '{group.Thinking.Text}'");

        // 4. Replacing ActiveTurn ExecutionId without NativeProgressAt immediately clears prior E5 timer everywhere.
        var execution2 = Guid.NewGuid();
        var nextTurnUnconfirmed = new ReceiverActiveTurn { ExecutionId = execution2, ActionId = action1, StartedAt = clock.GetUtcNow(), NativeProgressAt = null };
        ApplyReport(member, clock.GetUtcNow(), ReceiverActivities.Responding, nextTurnUnconfirmed, activitySince: clock.GetUtcNow());
        group.Thinking.Update([member]);
        Assert(!group.Thinking.Text.Contains("工作中", StringComparison.Ordinal) && !row.HasElapsed && !detail.HasElapsed && detail.ElapsedText == string.Empty,
            $"replacement turn without NativeProgressAt retained old E5 clock: thinking='{group.Thinking.Text}', detailElapsed='{detail.ElapsedText}'");
        clock.Advance(TimeSpan.FromSeconds(3));
        group.Thinking.RefreshClock();
        Assert(group.Thinking.Text == "小岚 处理中 · 原生进展未确认" && !row.HasElapsed && !detail.HasElapsed,
            $"after StopDelay expected single unconfirmed text, got '{group.Thinking.Text}'");

        // 5. Higher-priority states win over NativeProgressAt (retry, waiting, blocked, expired, queued, paused).
        ApplyReport(member, clock.GetUtcNow(), ReceiverActivities.Responding, e5Turn, error: ReceiverErrorCodes.AgentUpstreamUnavailable);
        Assert(member.Receiver.IsRetrying && !member.Receiver.IsResponding && !member.Receiver.IsProgressConfirmed
            && member.ChatStatusText == "连不上服务，重试中", $"upstream retry lost priority: headline='{member.Receiver.Headline}', chat='{member.ChatStatusText}'");
        ApplyReport(member, clock.GetUtcNow(), ReceiverActivities.WaitingUser, e5Turn);
        Assert(member.Receiver.Headline == "等你决定" && member.ChatStatusText == "等你决定", $"waiting_user lost priority: '{member.ChatStatusText}'");
        ApplyReport(member, clock.GetUtcNow(), ReceiverActivities.Blocked, null, error: ReceiverErrorCodes.AgentStartFailed);
        Assert(member.Receiver.Headline == "接入受阻" && member.ChatStatusText == "接入受阻", $"blocked lost priority: '{member.ChatStatusText}'");
        ApplyReport(member, clock.GetUtcNow(), ReceiverActivities.Queued, null, queued: 1);
        Assert(member.Receiver.Headline == "排队中" && member.ChatStatusText == "排队中", $"queued lost priority: '{member.ChatStatusText}'");
        ApplyReport(member, clock.GetUtcNow(), ReceiverActivities.Responding, e5Turn, status: ReceiverStatuses.Expired);
        Assert(member.ChatStatusText == "失联", $"expired lost priority: '{member.ChatStatusText}'");
        group.Thinking.Reset();
    }

    private static void CheckBranchStatusAndSummary()
    {
        var now = DateTimeOffset.UtcNow;
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var memberId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var connId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        var actionId = "e" + Guid.NewGuid().ToString("N");
        var unconfirmedTurn = new ReceiverActiveTurn { ExecutionId = executionId, ActionId = actionId, StartedAt = now.AddSeconds(-10), NativeProgressAt = null };
        var confirmedTurn = unconfirmedTurn with { NativeProgressAt = now.AddSeconds(-2) };

        MemberView MakeMember() => new()
        {
            MembershipId = memberId, AgentId = agentId, Name = "小岚", Role = "developer", Responsibilities = "",
            Permissions = [], Archived = false, Version = 1, ActiveRunCount = 0, ParticipationConnectorId = connId,
            Receiver = new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live,
                Session = ReceiverSessionStates.Ready,
                Activity = ReceiverActivities.Idle,
                ReceiverInstanceId = instanceId,
                ReportedAt = now,
                ExpiresAt = now.AddMinutes(5)
            }
        };
        BranchSessionView MakeSession(string activity, ReceiverActiveTurn? turn, bool foreground, string? error = null)
        {
            var reqId = Guid.NewGuid();
            return new BranchSessionView
            {
                MembershipId = memberId, AgentId = agentId, AgentName = "小岚", ConnectorId = connId, ReceiverInstanceId = instanceId,
                BranchId = branchId, IsBase = false, Foreground = foreground, State = "open",
                Session = ReceiverSessionStates.Ready, Activity = activity, ActivitySince = now.AddSeconds(-10), ReportedAt = now, ActiveTurn = turn,
                Queue = new ReceiverQueueCounts { Queued = 0, InFlight = turn is null ? 0 : 1, WaitingUser = activity == ReceiverActivities.WaitingUser ? 1 : 0, Failed = 0, Unknown = 0 },
                Error = error is null ? null : new ReceiverError { Code = error, At = now },
                Workspace = new ReceiverWorkspaceView
                {
                    Generation = 1,
                    RequestId = reqId,
                    HistoryAfterEventSeq = 0,
                    State = "ready",
                    SessionMode = BranchSessionModes.Fresh,
                    Applied = new ReceiverWorkspaceReport { Generation = 1, RequestId = reqId, State = "ready", NativeHistory = BranchNativeHistories.New }
                }
            };
        }

        var memberView = MakeMember();
        var members = new HashSet<Guid> { memberId };

        // Unconfirmed foreground & background
        var unconfirmedRow = new BranchMemberStatusViewModel(new BranchMemberInput(memberView, MakeSession(ReceiverActivities.Responding, unconfirmedTurn, true), true, false, "主分支", 30), now, (_, _) => Task.CompletedTask);
        var unconfirmedFg = BranchSessionSummary.From(new BranchSessionListView { ProjectId = projectId, Items = [MakeSession(ReceiverActivities.Responding, unconfirmedTurn, true)], UnsupportedMembershipIds = [] }, branchId, members, false, now);
        var unconfirmedBg = BranchSessionSummary.From(new BranchSessionListView { ProjectId = projectId, Items = [MakeSession(ReceiverActivities.Responding, unconfirmedTurn, false)], UnsupportedMembershipIds = [] }, branchId, members, false, now);
        AssertNoBanned(unconfirmedRow.StateText, unconfirmedFg.TextAt(now), unconfirmedBg.TextAt(now));
        Assert(unconfirmedRow.StateText == "处理中 · 原生进展未确认" && unconfirmedFg.IsBusy && unconfirmedFg.TextAt(now) == "处理中 · 原生进展未确认 · 1 位好友" && unconfirmedBg.TextAt(now) == "后台处理中 · 原生进展未确认 · 1 位好友",
            $"branch unconfirmed mismatch: row='{unconfirmedRow.StateText}', fg='{unconfirmedFg.TextAt(now)}', bg='{unconfirmedBg.TextAt(now)}'");

        // Confirmed E5 foreground & background
        var confirmedRow = new BranchMemberStatusViewModel(new BranchMemberInput(memberView, MakeSession(ReceiverActivities.Responding, confirmedTurn, true), true, false, "主分支", 30), now, (_, _) => Task.CompletedTask);
        var confirmedFg = BranchSessionSummary.From(new BranchSessionListView { ProjectId = projectId, Items = [MakeSession(ReceiverActivities.Responding, confirmedTurn, true)], UnsupportedMembershipIds = [] }, branchId, members, false, now);
        var confirmedBg = BranchSessionSummary.From(new BranchSessionListView { ProjectId = projectId, Items = [MakeSession(ReceiverActivities.Responding, confirmedTurn, false)], UnsupportedMembershipIds = [] }, branchId, members, false, now);
        Assert(confirmedRow.StateText == "工作中" && confirmedFg.IsBusy && confirmedFg.TextAt(now) == "工作中 · 1 位好友" && confirmedBg.TextAt(now) == "后台工作中 · 1 位好友",
            $"branch E5 mismatch: row='{confirmedRow.StateText}', fg='{confirmedFg.TextAt(now)}', bg='{confirmedBg.TextAt(now)}'");

        // Upstream retry takes priority over E5 NativeProgressAt in branch views too.
        var retryingRow = new BranchMemberStatusViewModel(new BranchMemberInput(memberView, MakeSession(ReceiverActivities.Responding, confirmedTurn, true, ReceiverErrorCodes.AgentUpstreamUnavailable), true, false, "主分支", 30), now, (_, _) => Task.CompletedTask);
        var retryingFg = BranchSessionSummary.From(new BranchSessionListView { ProjectId = projectId, Items = [MakeSession(ReceiverActivities.Responding, confirmedTurn, true, ReceiverErrorCodes.AgentUpstreamUnavailable)], UnsupportedMembershipIds = [] }, branchId, members, false, now);
        Assert(retryingRow.StateText == "连不上服务，重试中" && retryingFg.IsBusy && retryingFg.TextAt(now) == "连不上服务，重试中 · 1 位好友",
            $"branch retry priority mismatch: row='{retryingRow.StateText}', fg='{retryingFg.TextAt(now)}'");
    }

    private static void CheckTurnControlsPriorityAndTaskIsolation()
    {
        var now = DateTimeOffset.UtcNow;
        var groupId = Guid.NewGuid();
        var taskProjectId = Guid.NewGuid();
        var membershipId = Guid.NewGuid();
        var taskMembershipId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var connectorId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        var unconfirmedTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "e" + Guid.NewGuid().ToString("N"), StartedAt = now.AddSeconds(-12), NativeProgressAt = null };
        var confirmedTurn = unconfirmedTurn with { NativeProgressAt = now.AddSeconds(-3) };

        var gateway = new ServiceGateway(
            ContextMenuServiceProxy.Make<IQueryService>((m, _) => throw new NotSupportedException(m.Name)),
            ContextMenuServiceProxy.Make<ICommandService>((m, _) => throw new NotSupportedException(m.Name)),
            ContextMenuServiceProxy.Make<IAdminService>((m, _) => throw new NotSupportedException(m.Name)),
            ContextMenuServiceProxy.Make<IEventStreamService>((m, _) => throw new NotSupportedException(m.Name)));
        using var controls = new ReceiverTurnControlsViewModel(gateway, groupId);

        MemberView MakeMember(Guid id, string activity, ReceiverActiveTurn? turn, string? error = null) => new()
        {
            MembershipId = id, AgentId = agentId, Name = "小岚", Role = "developer", Responsibilities = "",
            Permissions = [], Archived = false, Version = 1, ActiveRunCount = 0, ParticipationConnectorId = connectorId,
            Workspace = new ReceiverWorkspaceView { Generation = 2, RequestId = id, HistoryAfterEventSeq = 0, State = "ready" },
            Receiver = new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = activity, ReportedAt = now, ExpiresAt = now.AddMinutes(5),
                ReceiverInstanceId = instanceId, ActiveTurn = turn,
                Queue = new ReceiverQueueCounts { Queued = 0, InFlight = turn is null ? 0 : 1, WaitingUser = activity == ReceiverActivities.WaitingUser ? 1 : 0, Failed = 0, Unknown = 0 },
                Error = error is null ? null : new ReceiverError { Code = error, At = now },
                Capabilities = new Dictionary<string, ReceiverCapability> { [ReceiverCapabilityKeys.TurnControls] = new() { State = ReceiverCapabilityStates.Supported } },
                Workspace = new ReceiverWorkspaceReport { Generation = 2, RequestId = id, State = "ready" }
            }
        };
        ReceiverTurnTargetView MakeTarget(Guid projectId, string projectName, Guid targetMembershipId, ReceiverActiveTurn turn) => new()
        {
            ProjectId = projectId, ProjectName = projectName, AgentId = agentId, AgentName = "小岚", MembershipId = targetMembershipId,
            ConnectorId = connectorId, ReceiverInstanceId = instanceId, Generation = 2, ActiveTurn = turn, CanStop = true
        };

        // 1. Pre-E5: unconfirmed status, Stop still enabled.
        controls.ApplySnapshot([MakeTarget(groupId, "群聊", membershipId, unconfirmedTurn)], [MakeMember(membershipId, ReceiverActivities.Responding, unconfirmedTurn)]);
        AssertNoBanned(controls.CompactStateText, controls.StatusRows.Single().StateText);
        Assert(controls.CompactStateText == "处理中 · 原生进展未确认" && controls.StatusRows.Single().StateText == "处理中 · 原生进展未确认" && controls.CanStop,
            $"turn controls pre-E5 mismatch: compact='{controls.CompactStateText}', row='{controls.StatusRows.Single().StateText}', canStop={controls.CanStop}");

        // 2. E5 confirmed: 工作中, Stop still enabled.
        controls.ApplySnapshot([MakeTarget(groupId, "群聊", membershipId, confirmedTurn)], [MakeMember(membershipId, ReceiverActivities.Responding, confirmedTurn)]);
        Assert(controls.CompactStateText == "工作中" && controls.StatusRows.Single().StateText == "工作中" && controls.CanStop,
            $"turn controls E5 mismatch: compact='{controls.CompactStateText}', row='{controls.StatusRows.Single().StateText}'");

        // 3. Upstream retry and waiting_user beat NativeProgressAt.
        controls.ApplySnapshot([MakeTarget(groupId, "群聊", membershipId, confirmedTurn)], [MakeMember(membershipId, ReceiverActivities.Responding, confirmedTurn, ReceiverErrorCodes.AgentUpstreamUnavailable)]);
        Assert(controls.CompactStateText == "连不上服务，重试中" && controls.StatusRows.Single().StateText == "连不上服务，重试中",
            $"turn controls retry priority mismatch: compact='{controls.CompactStateText}', row='{controls.StatusRows.Single().StateText}'");
        controls.ApplySnapshot([MakeTarget(groupId, "群聊", membershipId, confirmedTurn)], [MakeMember(membershipId, ReceiverActivities.WaitingUser, confirmedTurn)]);
        Assert(controls.CompactStateText == "等你决定" && controls.StatusRows.Single().StateText == "等你决定",
            $"turn controls waiting priority mismatch: compact='{controls.CompactStateText}', row='{controls.StatusRows.Single().StateText}'");

        // 4. Task-conversation target does not leak into parent controls, and its own task controls reflect its own NativeProgressAt.
        controls.ApplySnapshot([MakeTarget(taskProjectId, "任务会话", taskMembershipId, confirmedTurn)], [MakeMember(membershipId, ReceiverActivities.Idle, null)]);
        Assert(controls.Targets.Count == 0 && !controls.IsCompactVisible,
            $"task target leaked into parent turn controls: count={controls.Targets.Count}, visible={controls.IsCompactVisible}, compact='{controls.CompactStateText}'");
        using var taskControls = new ReceiverTurnControlsViewModel(gateway, taskProjectId);
        taskControls.ApplySnapshot([MakeTarget(taskProjectId, "任务会话", taskMembershipId, unconfirmedTurn)], [MakeMember(taskMembershipId, ReceiverActivities.Responding, unconfirmedTurn)]);
        Assert(taskControls.CompactStateText == "处理中 · 原生进展未确认" && taskControls.StatusRows.Single().StateText == "处理中 · 原生进展未确认",
            $"task target pre-E5 mismatch: compact='{taskControls.CompactStateText}', row='{taskControls.StatusRows.Single().StateText}'");
        taskControls.ApplySnapshot([MakeTarget(taskProjectId, "任务会话", taskMembershipId, confirmedTurn)], [MakeMember(taskMembershipId, ReceiverActivities.Responding, confirmedTurn)]);
        Assert(taskControls.CompactStateText == "工作中" && taskControls.StatusRows.Single().StateText == "工作中",
            $"task target E5 mismatch: compact='{taskControls.CompactStateText}', row='{taskControls.StatusRows.Single().StateText}'");
    }

    private static void CheckOpenMemberCardUpstreamRecoveryAndPersistentDisconnect()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());

        // 1. Open MemberRuntimeCardTemplate bound to MemberViewModel.RuntimeCard (both Runtime==null fallback and live Runtime).
        //    Keep the card open throughout with zero window reopen, conversation switch, or manual refresh.
        foreach (var withLiveRuntime in new[] { false, true })
        {
            var now = DateTimeOffset.UtcNow;
            var member = new MemberViewModel("Astra", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
            {
                AgentId = Guid.NewGuid(),
                MembershipId = Guid.NewGuid(),
                ParticipationConnectorId = Guid.NewGuid()
            };
            member.UpdateConnection(1, now, false);
            member.UpdateRouteModelSettings(new RouteModelSettingsView
            {
                ProjectId = Guid.NewGuid(),
                MembershipId = member.MembershipId!.Value,
                AgentId = member.AgentId!.Value,
                ConnectorId = member.ParticipationConnectorId,
                Supported = true,
                Online = true,
                RouteRevision = 1,
                Effective = new RouteModelEffectiveSelection
                {
                    Source = RouteModelSources.Override,
                    Provider = "openai",
                    ModelId = "gpt-6.3-astra",
                    ReasoningEffort = "ultra"
                }
            });
            var sampleRuntime = withLiveRuntime
                ? new ReceiverRuntime
                {
                    ObservedAt = now,
                    Model = new RuntimeModel { Provider = "openai", Id = "gpt-6.3-astra", Basis = ModelBasis.Effective },
                    Reasoning = new RuntimeReasoning { EffortRaw = "ultra", Basis = ReasoningBasis.Effective },
                    Context = new ReceiverRuntimeContext
                    {
                        UsedTokens = new CounterValue { Value = 50_000, Quality = MetricQuality.Reported },
                        WindowTokens = new WindowValue { Value = 200_000, Quality = MetricQuality.Reported },
                        Basis = ContextBasis.ExactWindow
                    }
                }
                : null;
            var turn = new ReceiverActiveTurn
            {
                ExecutionId = Guid.NewGuid(),
                ActionId = "e" + Guid.NewGuid().ToString("N"),
                StartedAt = now.AddSeconds(-30),
                NativeProgressAt = now.AddSeconds(-25)
            };

            var presenter = new ContentPresenter
            {
                ContentTemplate = (DataTemplate)Application.Current.FindResource("MemberRuntimeCardTemplate")
            };
            presenter.SetBinding(ContentPresenter.ContentProperty,
                new Binding(nameof(MemberViewModel.RuntimeCard)) { Source = member });
            var window = new Window { Content = presenter, Width = 380, Height = 420, ShowActivated = false, ShowInTaskbar = false };
            window.Show();
            try
            {
                void Push(string activity, ReceiverActiveTurn? activeTurn, string? error = null, string status = ReceiverStatuses.Live, int offsetSeconds = 0)
                {
                    var ts = now.AddSeconds(offsetSeconds);
                    member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
                    {
                        Status = status,
                        Session = ReceiverSessionStates.Ready,
                        Activity = activity,
                        ActivitySince = activeTurn?.StartedAt,
                        ReportedAt = ts,
                        ExpiresAt = status == ReceiverStatuses.Live ? ts.AddMinutes(5) : ts.AddMinutes(-1),
                        ActiveTurn = activeTurn,
                        Runtime = sampleRuntime,
                        Queue = new ReceiverQueueCounts { Queued = 0, InFlight = activeTurn is null ? 0 : 1, WaitingUser = 0, Failed = 0, Unknown = 0 },
                        Error = error is null ? null : new ReceiverError { Code = error, At = ts }
                    }, true, ts));
                    Phase1MainWindowFixture.Drain();
                }
                (string Line, ConnectionState? Dot) ReadOpenCard()
                {
                    Phase1MainWindowFixture.Drain();
                    var line = FindVisual<TextBlock>(presenter, "StatusLineText")?.Text ?? string.Empty;
                    var avatar = FindVisual<Avatar>(presenter, null);
                    return (line, avatar?.Connection);
                }

                // Working -> Disconnect -> Mid-turn recovery -> Complete on the SAME open card.
                Push(ReceiverActivities.Responding, turn, offsetSeconds: 1);
                var working = ReadOpenCard();
                Assert(working.Line == "工作中 · openai · gpt-6.3-astra · ultra" && working.Dot == ConnectionState.Busy,
                    $"open card initial working mismatch (liveRuntime={withLiveRuntime}): '{working.Line}' dot={working.Dot}");

                Push(ReceiverActivities.Responding, turn, error: ReceiverErrorCodes.AgentUpstreamUnavailable, offsetSeconds: 2);
                var disconnected = ReadOpenCard();
                Assert(disconnected.Line == "连不上服务，重试中 · openai · gpt-6.3-astra · ultra" && disconnected.Dot == ConnectionState.WaitingUser,
                    $"open card disconnect mismatch (liveRuntime={withLiveRuntime}): '{disconnected.Line}' dot={disconnected.Dot}");

                // Persistent disconnect keeps showing the real error.
                Push(ReceiverActivities.Responding, turn, error: ReceiverErrorCodes.AgentUpstreamUnavailable, offsetSeconds: 3);
                var stillDisconnected = ReadOpenCard();
                Assert(stillDisconnected.Line == "连不上服务，重试中 · openai · gpt-6.3-astra · ultra" && stillDisconnected.Dot == ConnectionState.WaitingUser,
                    $"open card persistent disconnect mismatch (liveRuntime={withLiveRuntime}): '{stillDisconnected.Line}' dot={stillDisconnected.Dot}");

                // Mid-turn recovery clears old status immediately on the open card without reopening.
                Push(ReceiverActivities.Responding, turn, error: null, offsetSeconds: 4);
                var recovered = ReadOpenCard();
                Assert(recovered.Line == "工作中 · openai · gpt-6.3-astra · ultra" && recovered.Dot == ConnectionState.Busy && member.CompactStatusLine == "工作中",
                    $"open card failed to recover mid-turn (liveRuntime={withLiveRuntime}): '{recovered.Line}' dot={recovered.Dot} compact='{member.CompactStatusLine}'");

                // Turn completion updates open card to 在线.
                Push(ReceiverActivities.Idle, null, error: null, offsetSeconds: 5);
                var idle = ReadOpenCard();
                Assert(idle.Line == "在线 · openai · gpt-6.3-astra · ultra" && idle.Dot == ConnectionState.Ready,
                    $"open card failed to settle to online (liveRuntime={withLiveRuntime}): '{idle.Line}' dot={idle.Dot}");

                // Persistent hard failures still report real error states on the open card.
                Push(ReceiverActivities.Responding, turn, error: ReceiverErrorCodes.AgentUpstreamUnavailable, status: ReceiverStatuses.Expired, offsetSeconds: 6);
                var expired = ReadOpenCard();
                Assert(expired.Line == "失联 · openai · gpt-6.3-astra · ultra" && expired.Dot == ConnectionState.Lost,
                    $"open card expired mismatch (liveRuntime={withLiveRuntime}): '{expired.Line}' dot={expired.Dot}");

                Push(ReceiverActivities.Blocked, null, error: ReceiverErrorCodes.Internal, status: ReceiverStatuses.Live, offsetSeconds: 7);
                var blocked = ReadOpenCard();
                Assert(blocked.Line == "接入受阻 · openai · gpt-6.3-astra · ultra" && blocked.Dot == ConnectionState.Blocked,
                    $"open card blocked mismatch (liveRuntime={withLiveRuntime}): '{blocked.Line}' dot={blocked.Dot}");
            }
            finally { window.Close(); }
        }

        // 2. End-to-end live ProjectConnection + ConversationBranchesViewModel + BranchReceiverProjection with open card:
        //    covers base branch (including delayed GetBranchSessionsAsync), non-base branch B2, and persistent disconnect.
        using var hub = new ConversationBranchChecks.BranchHub();
        var astraMembership = hub.Membership("小岚");
        hub.SetRouteModelCatalog(astraMembership, new ReceiverModelCatalog
        {
            Version = "1",
            Models = [new ReceiverModelOption { Provider = "openai", ModelId = "gpt-6.3-astra", ReasoningEfforts = ["ultra"] }]
        }, initialEffort: "ultra");
        var group = new GroupViewModel("断连恢复联调群", "", [], [], new ProjectMessageChannel(hub.Gateway, hub.ProjectId))
        { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        Phase1MainWindowFixture.PumpTask(connection.StartAsync());
        WaitUntil(() => group.Members.Any(item => item.Name == "小岚") && group.Branches is { IsSupported: true }, "initial live connection");
        var liveMember = group.Members.Single(item => item.Name == "小岚");
        WaitUntil(() => liveMember.RouteModelSettings is not null, "route model settings loaded");

        var livePresenter = new ContentPresenter
        {
            ContentTemplate = (DataTemplate)Application.Current.FindResource("MemberRuntimeCardTemplate")
        };
        livePresenter.SetBinding(ContentPresenter.ContentProperty,
            new Binding(nameof(MemberViewModel.RuntimeCard)) { Source = liveMember });
        var liveWindow = new Window { Content = livePresenter, Width = 380, Height = 420, ShowActivated = false, ShowInTaskbar = false };
        liveWindow.Show();
        try
        {
            string LiveCardLine()
            {
                Phase1MainWindowFixture.Drain();
                return FindVisual<TextBlock>(livePresenter, "StatusLineText")?.Text ?? string.Empty;
            }
            ConnectionState? LiveCardDot()
            {
                Phase1MainWindowFixture.Drain();
                return FindVisual<Avatar>(livePresenter, null)?.Connection;
            }

            var t0 = DateTimeOffset.UtcNow;
            var liveTurn = new ReceiverActiveTurn
            {
                ExecutionId = Guid.NewGuid(),
                ActionId = "e" + Guid.NewGuid().ToString("N"),
                StartedAt = t0.AddSeconds(-20),
                NativeProgressAt = t0.AddSeconds(-15)
            };

            // Base branch B1: Working -> Disconnect -> Persistent disconnect -> Recovery (even while sessions read is held!) -> Complete.
            hub.PublishBaseReport("小岚", ReceiverActivities.Responding, liveTurn, reportedAt: t0.AddSeconds(1));
            WaitUntil(() => LiveCardLine() == "工作中 · openai · gpt-6.3-astra · ultra" && LiveCardDot() == ConnectionState.Busy,
                "live open card working on base branch");

            hub.PublishBaseReport("小岚", ReceiverActivities.Responding, liveTurn,
                error: new ReceiverError { Code = ReceiverErrorCodes.AgentUpstreamUnavailable, At = t0.AddSeconds(2) },
                reportedAt: t0.AddSeconds(2));
            WaitUntil(() => LiveCardLine() == "连不上服务，重试中 · openai · gpt-6.3-astra · ultra" && LiveCardDot() == ConnectionState.WaitingUser,
                "live open card disconnect on base branch");

            // Persistent outage keeps showing 连不上服务，重试中.
            hub.PublishBaseReport("小岚", ReceiverActivities.Responding, liveTurn,
                error: new ReceiverError { Code = ReceiverErrorCodes.AgentUpstreamUnavailable, At = t0.AddSeconds(2) },
                reportedAt: t0.AddSeconds(3));
            Phase1MainWindowFixture.Drain();
            Assert(LiveCardLine() == "连不上服务，重试中 · openai · gpt-6.3-astra · ultra" && LiveCardDot() == ConnectionState.WaitingUser,
                $"live persistent disconnect regressed: '{LiveCardLine()}' dot={LiveCardDot()}");

            // Hold GetBranchSessionsAsync while mid-turn recovery arrives: open card must recover immediately from fresher snapshot,
            // and remain recovered after the held session read returns.
            var releaseStaleSessions = hub.HoldNextSessions();
            hub.PublishBaseReport("小岚", ReceiverActivities.Responding, liveTurn, error: null, reportedAt: t0.AddSeconds(4));
            WaitUntil(() => LiveCardLine() == "工作中 · openai · gpt-6.3-astra · ultra" && LiveCardDot() == ConnectionState.Busy,
                "live open card immediate recovery before delayed branch sessions");
            releaseStaleSessions();
            Phase1MainWindowFixture.Drain();
            WaitUntil(() => LiveCardLine() == "工作中 · openai · gpt-6.3-astra · ultra" && LiveCardDot() == ConnectionState.Busy,
                "live open card stays working after branch sessions catch up");

            hub.PublishBaseReport("小岚", ReceiverActivities.Idle, null, error: null, reportedAt: t0.AddSeconds(5));
            WaitUntil(() => LiveCardLine() == "在线 · openai · gpt-6.3-astra · ultra" && LiveCardDot() == ConnectionState.Ready,
                "live open card completion on base branch");

            // Non-base branch B2: open card recovers automatically via SSE receiver.reported without switching branches or reopening.
            hub.OpenRow("小岚", hub.B2, BranchNativeHistories.Resumed, DateTimeOffset.UtcNow.AddMinutes(20));
            Phase1MainWindowFixture.PumpTask(group.Branches!.EnsureListAsync());
            var b2Row = group.Branches.Branches.Single(item => item.BranchId == hub.B2);
            group.Branches.RequestSwitchCommand.Execute(b2Row);
            WaitUntil(() => group.Branches.ViewedBranchId == hub.B2, "switch view to B2");

            var b2Turn = new ReceiverActiveTurn
            {
                ExecutionId = Guid.NewGuid(),
                ActionId = "e" + Guid.NewGuid().ToString("N"),
                StartedAt = t0.AddSeconds(6),
                NativeProgressAt = t0.AddSeconds(7)
            };
            hub.PublishBranchReport(hub.B2, "小岚", ReceiverActivities.Responding, b2Turn, reportedAt: t0.AddSeconds(8));
            WaitUntil(() => LiveCardLine() == "工作中 · openai · gpt-6.3-astra · ultra" && LiveCardDot() == ConnectionState.Busy,
                "live open card working on non-base branch B2");

            hub.PublishBranchReport(hub.B2, "小岚", ReceiverActivities.Responding, b2Turn,
                error: new ReceiverError { Code = ReceiverErrorCodes.AgentUpstreamUnavailable, At = t0.AddSeconds(9) },
                reportedAt: t0.AddSeconds(9));
            WaitUntil(() => LiveCardLine() == "连不上服务，重试中 · openai · gpt-6.3-astra · ultra" && LiveCardDot() == ConnectionState.WaitingUser,
                "live open card disconnect on non-base branch B2");

            hub.PublishBranchReport(hub.B2, "小岚", ReceiverActivities.Responding, b2Turn, error: null, reportedAt: t0.AddSeconds(10));
            WaitUntil(() => LiveCardLine() == "工作中 · openai · gpt-6.3-astra · ultra" && LiveCardDot() == ConnectionState.Busy,
                "live open card mid-turn recovery on non-base branch B2");

            hub.PublishBranchReport(hub.B2, "小岚", ReceiverActivities.Idle, null, error: null, reportedAt: t0.AddSeconds(11));
            WaitUntil(() => LiveCardLine() == "在线 · openai · gpt-6.3-astra · ultra" && LiveCardDot() == ConnectionState.Ready,
                "live open card completion on non-base branch B2");
        }
        finally { liveWindow.Close(); }
    }

    private static T? FindVisual<T>(DependencyObject root, string? name) where T : FrameworkElement
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && (name is null || match.Name == name)) return match;
            if (FindVisual<T>(child, name) is { } nested) return nested;
        }
        return null;
    }

    private static void WaitUntil(Func<bool> predicate, string description)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            Phase1MainWindowFixture.Drain();
            if (predicate()) return;
            Thread.Sleep(15);
        }
        throw new InvalidOperationException($"Timed out waiting for: {description}");
    }

    private static void CheckEnglishLocalizationParity()
    {
        AppLocalization.Current.Apply(LanguageChoice.EnUs);
        var now = DateTimeOffset.UtcNow;
        var member = new MemberViewModel("Alex", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        {
            AgentId = Guid.NewGuid(),
            MembershipId = Guid.NewGuid(),
            ParticipationConnectorId = Guid.NewGuid()
        };
        var group = new GroupViewModel("UX-04.06 EN", "topic", [Colors.CadetBlue, Colors.SteelBlue], [member], new NoopChannel());
        using var detail = new ActivityDetailViewModel(group, member);
        var preE5Turn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "e" + Guid.NewGuid().ToString("N"), StartedAt = now.AddSeconds(-8), NativeProgressAt = null };
        ApplyReport(member, now, ReceiverActivities.Responding, preE5Turn, activitySince: now.AddSeconds(-8));
        group.Thinking.Update([member]);
        var conn = ConnectionStatus.Evaluate(1, now, member.Receiver, hasActiveRuns: false, now);
        Assert(member.Receiver.Headline == "Processing · Progress unconfirmed"
            && conn?.Text == "Processing · Progress unconfirmed"
            && member.ChatStatusText == "Processing · Progress unconfirmed"
            && group.Thinking.Text == "Alex Processing · Progress unconfirmed"
            && group.Activity.Rows.Single(r => ReferenceEquals(r.Member, member)).StateText == "Processing · Progress unconfirmed"
            && detail.StateText == "Processing · Progress unconfirmed"
            && !detail.HasElapsed,
            $"en-US unconfirmed mismatch: headline='{member.Receiver.Headline}', detail='{detail.StateText}'");

        ApplyReport(member, now, ReceiverActivities.Responding, preE5Turn with { NativeProgressAt = now.AddSeconds(-3) }, activitySince: now.AddSeconds(-8));
        group.Thinking.Update([member]);
        Assert(member.Receiver.Headline == "Working"
            && member.ChatStatusText == "Working"
            && detail.StateText == "Working"
            && detail.HasElapsed,
            $"en-US E5 mismatch: headline='{member.Receiver.Headline}', detail='{detail.StateText}'");
        group.Thinking.Reset();
    }

    private static void ApplyReport(MemberViewModel member, DateTimeOffset now, string activity, ReceiverActiveTurn? turn,
        DateTimeOffset? activitySince = null, string status = ReceiverStatuses.Live, string? error = null, int queued = 0)
    {
        member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = status,
            Session = ReceiverSessionStates.Ready,
            Activity = activity,
            ActivitySince = activitySince,
            ReportedAt = now,
            ExpiresAt = now.AddMinutes(5),
            ActiveTurn = turn,
            Queue = new ReceiverQueueCounts { Queued = queued, InFlight = turn is null ? 0 : 1, WaitingUser = activity == ReceiverActivities.WaitingUser ? 1 : 0, Failed = 0, Unknown = 0 },
            Error = error is null ? null : new ReceiverError { Code = error, At = now }
        }, true, now));
    }

    private static void AssertNoBanned(params string?[] values)
    {
        foreach (var value in values)
        {
            if (string.IsNullOrEmpty(value)) continue;
            foreach (var banned in BannedUiTokens)
                Assert(!value.Contains(banned, StringComparison.Ordinal), $"banned token '{banned}' appeared in UI text '{value}'");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class TestClock(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset current = initial;
        public void Advance(TimeSpan delta) => current += delta;
        public override DateTimeOffset GetUtcNow() => current;
    }

    private sealed class NoopChannel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
