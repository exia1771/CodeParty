using System.Net;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Domain;
using HarnessHub.Transports;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class BranchSessionProjectionTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Branch_reports_project_independent_activity_control_identity_and_summary()
    {
        var route = await RouteAsync();
        var branch = await OpenBranchAsync(route);
        var source = await SourceAsync(route, branch.BranchId);
        var execution = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = ReceiverKeys.ActionId(source), StartedAt = fixture.Clock.UtcNow };
        await ReportAsync(route, Element(branch) with { Activity = ReceiverActivities.Responding, Queue = Queue(inFlight: 1), ActiveTurn = execution });

        var list = await Admin.GetBranchSessionsAsync(route.ProjectId);
        var primary = Assert.Single(list.Items, item => item.IsBase && item.MembershipId == route.MembershipId);
        var other = Assert.Single(list.Items, item => !item.IsBase && item.MembershipId == route.MembershipId);
        Assert.Equal(ReceiverActivities.Idle, primary.Activity);
        Assert.NotNull(primary.IdleDeadlineAt);
        Assert.Null(primary.ActiveTurn);
        Assert.Equal(ReceiverActivities.Responding, other.Activity);
        Assert.Equal(execution, other.ActiveTurn);
        Assert.Equal(1, other.Queue!.InFlight);
        Assert.Equal(route.World.Developer.Connector.ConnectorId, other.ConnectorId);
        Assert.Equal(route.InstanceId, other.ReceiverInstanceId);
        Assert.NotNull(other.ReportedAt);
        Assert.Null(other.IdleDeadlineAt);
        var summary = (await Queries.GetConversationBranchesAsync(route.ProjectId)).Branches.Single(item => item.BranchId == branch.BranchId).SessionSummary!;
        Assert.Equal(1, summary.OpenMembers);
        Assert.Equal(1, summary.RunningMembers);
        Assert.Null(summary.IdleDeadlineAt);
    }

    [Fact]
    public async Task Missing_wrong_generation_closed_and_expired_branch_reports_are_unknown()
    {
        var route = await RouteAsync();
        var branch = await OpenBranchAsync(route);
        var baseRuntime = Runtime(120, 60, "0.12");
        var branchRuntime = Runtime(450, 90, "0.45");
        var source = await SourceAsync(route, branch.BranchId);
        var element = Element(branch) with
        {
            Runtime = branchRuntime, LastOutcome = Outcome(source, ReceiverOutcomes.Unknown),
            Error = new ReceiverError { Code = ReceiverErrorCodes.AgentExited, At = fixture.Clock.UtcNow }
        };
        await ReportAsync(route, element, baseRuntime: baseRuntime);
        Assert.NotNull((await BranchAsync(route, branch.BranchId)).IdleDeadlineAt);
        await ReportAsync(route);
        var omitted = await BranchAsync(route, branch.BranchId);
        AssertUnknown(omitted);
        AssertRuntime(branchRuntime, omitted.HistoricalRuntime?.Runtime);
        AssertRuntime(baseRuntime, (await BranchAsync(route, route.Binding.BranchId!.Value)).Runtime);
        await ReportAsync(route, element with { Generation = branch.SessionGeneration + 1 });
        AssertUnknown(await BranchAsync(route, branch.BranchId));
        await ReportAsync(route, element);
        AssertRuntime(branchRuntime, (await BranchAsync(route, branch.BranchId)).Runtime);
        fixture.Clock.Offset = TimeSpan.FromMinutes(3);
        try
        {
            AssertUnknown(await BranchAsync(route, branch.BranchId));
            var primary = Assert.Single((await Admin.GetBranchSessionsAsync(route.ProjectId)).Items, item => item.IsBase);
            AssertUnknown(primary);
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
        await Admin.CloseBranchSessionsForRestartAsync();
        var closed = await BranchAsync(route, branch.BranchId);
        Assert.Equal("closed", closed.State);
        AssertUnknown(closed);
        Assert.Equal(branch.SessionGeneration, closed.HistoricalRuntime!.Generation);
        AssertRuntime(branchRuntime, closed.HistoricalRuntime.Runtime);
    }

    [Fact]
    public async Task Only_the_current_desktop_session_exposes_its_own_outcome_and_error()
    {
        var route = await RouteAsync();
        var branch = await OpenBranchAsync(route);
        var sibling = await OpenBranchAsync(route);
        var baseBranchId = route.Binding.BranchId!.Value;
        var baseOutcome = Outcome(await SourceAsync(route, baseBranchId), ReceiverOutcomes.Replied);
        var branchOutcome = Outcome(await SourceAsync(route, branch.BranchId), ReceiverOutcomes.Unknown);
        var branchError = new ReceiverError { Code = ReceiverErrorCodes.NativeRequestTimeout, At = fixture.Clock.UtcNow };
        var baseError = new ReceiverError { Code = ReceiverErrorCodes.Internal, At = fixture.Clock.UtcNow };
        var entry = Element(branch) with { Activity = ReceiverActivities.Blocked, LastOutcome = branchOutcome, Error = branchError };
        await ReportAsync(route, elements: [entry, Element(sibling)], baseOutcome: baseOutcome, baseError: baseError);

        var primary = await BranchAsync(route, baseBranchId);
        var extra = await BranchAsync(route, branch.BranchId);
        var untouched = await BranchAsync(route, sibling.BranchId);
        Assert.Equal(baseOutcome, primary.LastOutcome);
        Assert.Equal(baseError, primary.Error);
        Assert.Equal(branchOutcome, extra.LastOutcome);
        Assert.Equal(branchError, extra.Error);
        Assert.Null(untouched.LastOutcome);
        Assert.Null(untouched.Error);
        var desktopJson = JsonSerializer.SerializeToElement(extra, HarnessJson.Options);
        Assert.Equal(ReceiverOutcomes.Unknown, desktopJson.GetProperty("last_outcome").GetProperty("outcome").GetString());
        Assert.Equal(ReceiverErrorCodes.NativeRequestTimeout, desktopJson.GetProperty("error").GetProperty("code").GetString());
        using var publicJson = await fixture.GetJsonAsync(route.World.Developer.Client, $"/api/v1/projects/{route.ProjectId}/branches");
        foreach (var item in publicJson.RootElement.GetProperty("data").GetProperty("branches").EnumerateArray())
        {
            Assert.False(item.TryGetProperty("last_outcome", out _));
            Assert.False(item.TryGetProperty("error", out _));
            var summary = item.GetProperty("session_summary");
            Assert.False(summary.TryGetProperty("last_outcome", out _));
            Assert.False(summary.TryGetProperty("error", out _));
        }

        await ReportAsync(route, elements: [Element(branch), Element(sibling)], baseOutcome: baseOutcome, baseError: baseError);
        var cleared = await BranchAsync(route, branch.BranchId);
        Assert.Null(cleared.LastOutcome);
        Assert.Null(cleared.Error);
        Assert.Equal(baseOutcome, (await BranchAsync(route, baseBranchId)).LastOutcome);
    }

    [Fact]
    public async Task Branch_runtime_is_independent_and_restarting_one_session_discards_only_its_own_metrics()
    {
        var route = await RouteAsync();
        var branch = await OpenBranchAsync(route);
        var baseRuntime = Runtime(120, 60, "0.12");
        var branchRuntime = Runtime(450, 90, "0.45");
        var element = Element(branch) with { Runtime = branchRuntime };
        await ReportAsync(route, element, baseRuntime: baseRuntime);

        var baseBranchId = route.Binding.BranchId!.Value;
        AssertRuntime(baseRuntime, (await BranchAsync(route, baseBranchId)).Runtime);
        AssertRuntime(branchRuntime, (await BranchAsync(route, branch.BranchId)).Runtime);
        await ReportAsync(route, element with { Runtime = null });
        AssertRuntime(branchRuntime, (await BranchAsync(route, branch.BranchId)).Runtime);

        await Admin.RequestReceiverSessionAsync(route.ProjectId, new RequestReceiverSessionCommand
        {
            MembershipId = route.MembershipId, BranchId = branch.BranchId, ExpectedGeneration = branch.SessionGeneration
        }, fixture.Options());
        AssertNullHistory(await BranchAsync(route, branch.BranchId));
        await ReportAsync(route, element); // An in-flight report from the previous generation cannot restore its metrics.
        AssertNullHistory(await BranchAsync(route, branch.BranchId));
        AssertRuntime(baseRuntime, (await BranchAsync(route, baseBranchId)).Runtime);
    }

    [Fact]
    public async Task Compaction_count_survives_partial_observations_within_one_session_binding()
    {
        var route = await RouteAsync();
        var branch = await OpenBranchAsync(route);
        var branchId = branch.BranchId;
        var baseId = route.Binding.BranchId!.Value;
        var runtime = Runtime(120, 60, "0.12");
        var primary = runtime with { Context = runtime.Context! with { CompactionCount = 2 } };
        var extra = runtime with { Context = runtime.Context! with { CompactionCount = 7 } };
        var element = Element(branch);
        await ReportAsync(route, element with { Runtime = extra }, baseRuntime: primary);

        var next = Runtime(300, 42, "0.30");
        await ReportAsync(route, element with { Runtime = next with { Context = null } }, baseRuntime: next);
        var primaryView = await BranchAsync(route, baseId);
        Assert.Null(primaryView.Runtime!.Context!.CompactionCount);
        Assert.Equal(2, primaryView.HistoricalRuntime!.Runtime.Context!.CompactionCount);
        Assert.Equal(42, primaryView.HistoricalRuntime.Runtime.Context.UsedTokens.Value);
        var branchView = await BranchAsync(route, branchId);
        Assert.Null(branchView.Runtime!.Context);
        Assert.Equal(7, branchView.HistoricalRuntime!.Runtime.Context!.CompactionCount);
        Assert.Null(branchView.HistoricalRuntime.Runtime.Context.UsedTokens.Value);

        var outdated = runtime with { ObservedAt = runtime.ObservedAt.AddSeconds(-1),
            Context = runtime.Context! with { CompactionCount = 99 } };
        await ReportAsync(route, element with { Runtime = outdated });
        Assert.Equal(7, (await BranchAsync(route, branchId)).HistoricalRuntime!.Runtime.Context!.CompactionCount);

        var updated = Runtime(350, 45, "0.35");
        await ReportAsync(route, element with { Runtime = updated with
        {
            Context = updated.Context! with { CompactionCount = 8 }
        } }, baseRuntime: updated with { Context = updated.Context! with { CompactionCount = 0 } });
        Assert.Equal(8, (await BranchAsync(route, branchId)).HistoricalRuntime!.Runtime.Context!.CompactionCount);
        Assert.Equal(0, (await BranchAsync(route, baseId)).HistoricalRuntime!.Runtime.Context!.CompactionCount);

        await Admin.CloseBranchSessionsForRestartAsync();
        var closed = await BranchAsync(route, branchId);
        Assert.Equal(8, closed.HistoricalRuntime!.Runtime.Context!.CompactionCount);
        await Admin.RequestReceiverSessionAsync(route.ProjectId, new RequestReceiverSessionCommand
        {
            MembershipId = route.MembershipId, BranchId = branchId, ExpectedGeneration = branch.SessionGeneration
        }, fixture.Options());
        await ReportAsync(route, element with { Runtime = extra });
        AssertNullHistory(await BranchAsync(route, branchId));
    }

    [Fact]
    public async Task Runtime_history_survives_restart_without_restoring_turn_activity_or_inventing_session_usage()
    {
        var route = await RouteAsync();
        var branch = await OpenBranchAsync(route);
        var sibling = await OpenBranchAsync(route);
        var primaryRuntime = Runtime(120, 60, "0.12");
        var measured = Runtime(450, 90, "0.45");
        var branchRuntime = measured with
        {
            Context = measured.Context! with { PublicSummary = "Synthetic context description." },
            Usage = measured.SessionUsage,
            SessionUsage = null,
            CostEstimates = measured.CostEstimates! with { LatestTurn = measured.CostEstimates.Session },
            Turn = new ReceiverTurn { StartedAt = measured.ObservedAt.AddSeconds(-1), EndedAt = measured.ObservedAt,
                DurationMs = 1000, Outcome = ReceiverTurnOutcomes.Completed },
            Tools = new ReceiverTools
            {
                Calls = Counter(1), Failed = Counter(0), TotalMs = Counter(500),
                Active = new ReceiverToolActive { Kind = ReceiverToolKinds.Shell, Since = measured.ObservedAt.AddMilliseconds(-250) }
            },
            OutputThroughput = new ReceiverOutputThroughput
            {
                SampleId = "fixed-runtime-sample", TimingBasis = ReceiverTimingBases.TurnWall, Scope = ReceiverThroughputScopes.Turn,
                TokenBasis = ReceiverTokenBases.MainLoopOutput, OutputTokens = Counter(5), ElapsedMs = Counter(1000)
            }
        };
        await ReportAsync(route, elements: [Element(branch) with { Runtime = branchRuntime }, Element(sibling)], baseRuntime: primaryRuntime);
        Assert.NotNull((await BranchAsync(route, branch.BranchId)).Runtime?.OutputThroughput);

        // Recreate server services against the same SQLite file and run the startup close.
        await using var restarted = new ServiceCollection().AddLogging().AddHarnessHubServer(options =>
            { options.AppDataDirectory = fixture.DataDirectory; options.McpEnabled = false; })
            .AddSingleton<IClock>(fixture.Clock).BuildServiceProvider();
        var restartedAdmin = restarted.GetRequiredService<IAdminService>();
        Assert.True((await restartedAdmin.CloseBranchSessionsForRestartAsync()).ClosedSessions >= 3);
        var views = (await restartedAdmin.GetBranchSessionsAsync(route.ProjectId)).Items;
        var primary = Assert.Single(views, item => item.IsBase && item.MembershipId == route.MembershipId);
        AssertUnknown(primary);
        AssertRuntime(primaryRuntime, primary.HistoricalRuntime?.Runtime);
        var restartedQueries = restarted.GetRequiredService<IQueryService>();
        var member = Assert.Single((await restartedQueries.GetMembersAsync(route.ProjectId)).Members, item => item.MembershipId == route.MembershipId);
        AssertRuntime(primaryRuntime, member.HistoricalRuntime?.Runtime);
        Assert.Equal(primary.Workspace.RequestId, member.Workspace!.RequestId);
        using var connectorView = await fixture.GetJsonAsync(route.World.Developer.Client, $"/api/v1/projects/{route.ProjectId}/members");
        Assert.All(connectorView.RootElement.GetProperty("data").GetProperty("members").EnumerateArray(),
            item => Assert.False(item.TryGetProperty("historical_runtime", out _)));

        var extra = Assert.Single(views, item => item.BranchId == branch.BranchId);
        AssertUnknown(extra);
        Assert.Equal("closed", extra.State);
        Assert.Equal(RouteSessionCloseReasons.HubRestart, extra.CloseReason);
        var history = Assert.IsType<ReceiverHistoricalRuntime>(extra.HistoricalRuntime);
        Assert.Equal(branch.SessionGeneration, history.Generation);
        Assert.Equal(branchRuntime.ObservedAt, history.ObservedAt);
        Assert.Equal(90, history.Runtime.Context!.UsedTokens.Value);
        Assert.Null(history.Runtime.Context.PublicSummary);
        Assert.Equal(measured.CostEstimates!.Session!.Amounts.Single(), history.Runtime.CostEstimates!.Session!.Amounts.Single());
        Assert.Null(history.Runtime.CostEstimates.LatestTurn);
        Assert.Null(history.Runtime.SessionUsage);
        Assert.Null(history.Runtime.Usage);
        Assert.Null(history.Runtime.Tools);
        Assert.Null(history.Runtime.Turn);
        Assert.Null(history.Runtime.OutputThroughput);
        AssertNullHistory(Assert.Single(views, item => item.BranchId == sibling.BranchId));
    }

    [Fact]
    public async Task Older_observations_and_unstamped_legacy_base_data_cannot_replace_history()
    {
        var route = await RouteAsync();
        var branch = await OpenBranchAsync(route);
        var legacyOnly = await OpenBranchAsync(route);
        var legacy = Runtime(120, 60, "0.12");
        await ReportAsync(route, elements: [Element(branch), Element(legacyOnly)]);
        var sessions = fixture.GetService<IDataSessionFactory>();
        await using (var write = await sessions.BeginWriteAsync(CancellationToken.None))
        {
            var legacyJson = JsonSerializer.Serialize(legacy, HarnessJson.Options);
            foreach (var row in write.Query<BranchSession>().Where(row => row.Id == branch.Id || row.Id == legacyOnly.Id))
                row.RecordRuntime(legacyJson);
            write.Query<ReceiverReport>().Single(row => row.MembershipId == route.MembershipId).RecordRuntime(legacyJson, legacy.ObservedAt);
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        AssertRuntime(legacy, (await BranchAsync(route, branch.BranchId)).HistoricalRuntime?.Runtime);
        Assert.Null((await BranchAsync(route, route.Binding.BranchId!.Value)).HistoricalRuntime);

        var recent = Runtime(450, 90, "0.45");
        await ReportAsync(route, Element(branch) with { Runtime = recent });
        await ReportAsync(route, Element(branch) with { Runtime = legacy with { ObservedAt = recent.ObservedAt.AddSeconds(-5) } });
        await Admin.CloseBranchSessionsForRestartAsync();
        var history = (await BranchAsync(route, branch.BranchId)).HistoricalRuntime;
        AssertRuntime(recent, history?.Runtime);
        Assert.Equal(recent.ObservedAt, history!.ObservedAt);
        AssertRuntime(legacy, (await BranchAsync(route, legacyOnly.BranchId)).HistoricalRuntime?.Runtime);
    }

    [Fact]
    public async Task Returning_to_a_previous_connector_cannot_reuse_a_prior_request_of_the_same_generation()
    {
        var route = await RouteAsync();
        var branch = route.Binding.BranchId!.Value;
        var firstConnector = route.World.Developer.Connector.ConnectorId;
        await ReportAsync(route, baseRuntime: Runtime(120, 60, "0.12"));
        Assert.NotNull((await BranchAsync(route, branch)).HistoricalRuntime);
        var second = (await Admin.CreateConnectorAsync(route.World.Developer.Agent.AgentId,
            new CreateConnectorCommand { EntryType = "acp", ProjectAllowlist = [], DisplayName = "Second endpoint" },
            fixture.Options())).Data;
        var initial = await Admin.GetConversationReceiverAsync(route.ProjectId, route.MembershipId, branch);
        var selection = new SetConversationReceiverCommand
        {
            MembershipId = route.MembershipId, BranchId = branch, ExpectedRevision = initial.Revision,
            ConnectorId = second.ConnectorId, Automatic = false
        };
        var switched = (await Admin.SetConversationReceiverAsync(route.ProjectId, selection, fixture.Options())).Data;
        Assert.Equal(second.ConnectorId, switched.ConnectorId);
        AssertNullHistory(await BranchAsync(route, branch));
        await Admin.SetConversationReceiverAsync(route.ProjectId, selection with
        {
            ExpectedRevision = switched.Revision, ConnectorId = firstConnector
        }, fixture.Options());
        await SourceAsync(route, branch);
        var reopened = await BranchAsync(route, branch);
        Assert.Equal(route.Binding.Generation, reopened.Workspace.Generation);
        Assert.NotEqual(route.Binding.RequestId, reopened.Workspace.RequestId);
        AssertNullHistory(reopened);

        route.Binding = reopened.Workspace;
        var recent = Runtime(450, 90, "0.45");
        await ReportAsync(route, baseRuntime: recent);
        AssertRuntime(recent, (await BranchAsync(route, branch)).HistoricalRuntime?.Runtime);
    }

    [Fact]
    public async Task Replacing_receiver_instance_does_not_reuse_old_runtime_even_when_its_first_report_omits_a_branch()
    {
        var route = await RouteAsync();
        var branch = await OpenBranchAsync(route);
        var element = Element(branch);
        var source = await SourceAsync(route, branch.BranchId);
        await ReportAsync(route, element with
        {
            Runtime = Runtime(450, 90, "0.45"), LastOutcome = Outcome(source, ReceiverOutcomes.Unknown),
            Error = new ReceiverError { Code = ReceiverErrorCodes.AgentExited, At = fixture.Clock.UtcNow }
        }, baseRuntime: Runtime(120, 60, "0.12"));

        route.InstanceId = Guid.NewGuid();
        route.StartedAt = route.StartedAt.AddMilliseconds(1);
        route.Seq = 0;
        await ReportAsync(route);
        await ReportAsync(route, element);

        var primary = await BranchAsync(route, route.Binding.BranchId!.Value);
        var other = await BranchAsync(route, branch.BranchId);
        Assert.Equal(route.InstanceId, primary.ReceiverInstanceId);
        Assert.Equal(route.InstanceId, other.ReceiverInstanceId);
        Assert.Null(primary.Runtime);
        Assert.Null(other.Runtime);
        Assert.Null(other.LastOutcome);
        Assert.Null(other.Error);
    }

    [Fact]
    public async Task New_generation_without_workspace_receipt_and_running_background_work_have_no_idle_deadline()
    {
        var route = await RouteAsync();
        var branch = await OpenBranchAsync(route);
        await ReportAsync(route, Element(branch) with { Workspace = null });
        var pending = await BranchAsync(route, branch.BranchId);
        Assert.Equal("pending", pending.Workspace.State);
        Assert.Null(pending.IdleDeadlineAt);
        await ReportAsync(route, Element(branch));
        Assert.NotNull((await BranchAsync(route, branch.BranchId)).IdleDeadlineAt);
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var work = ReceiverWorkState.Create(route.ProjectId, route.World.Developer.Agent.AgentId, route.MembershipId, branch.BranchId);
            work.Replace(route.World.Developer.Connector.ConnectorId, route.InstanceId, branch.SessionGeneration,
                "fixed-session-key", 1, "{}", fixture.Clock.UtcNow);
            var task = ReceiverBackgroundTaskRecord.Create(route.ProjectId, route.World.Developer.Agent.AgentId, route.MembershipId,
                branch.BranchId, "fixed-session-key", "fixed-background-task");
            task.Replace(route.World.Developer.Connector.ConnectorId, route.InstanceId, branch.SessionGeneration, "command",
                ReceiverWorkItemStatuses.Running, fixture.Clock.UtcNow, fixture.Clock.UtcNow, "{}", fixture.Clock.UtcNow);
            write.Add(work);
            write.Add(task);
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        Assert.Null((await BranchAsync(route, branch.BranchId)).IdleDeadlineAt);
        var summary = (await Queries.GetConversationBranchesAsync(route.ProjectId)).Branches.Single(item => item.BranchId == branch.BranchId).SessionSummary!;
        Assert.Equal(1, summary.RunningMembers);
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var work = write.Query<ReceiverWorkState>().Single(item => item.ProjectId == route.ProjectId && item.BranchId == branch.BranchId);
            work.Replace(route.World.Developer.Connector.ConnectorId, route.InstanceId, branch.SessionGeneration,
                "fixed-new-session-key", 1, "{}", fixture.Clock.UtcNow);
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        Assert.NotNull((await BranchAsync(route, branch.BranchId)).IdleDeadlineAt);
        summary = (await Queries.GetConversationBranchesAsync(route.ProjectId)).Branches.Single(item => item.BranchId == branch.BranchId).SessionSummary!;
        Assert.Equal(0, summary.RunningMembers);
        await ReportAsync(route, Element(branch) with { Queue = Queue(unknown: 1) });
        Assert.Null((await BranchAsync(route, branch.BranchId)).IdleDeadlineAt);
    }

    [Fact]
    public async Task Summary_counts_failed_open_sessions_and_unsupported_receivers_without_inventing_running_state()
    {
        var route = await RouteAsync();
        var branch = await OpenBranchAsync(route);
        var failed = Element(branch);
        await ReportAsync(route, failed with { Session = ReceiverSessionStates.Failed, Workspace = failed.Workspace! with
        { State = "failed", ActualPath = null, HostName = null, PathKind = null, ErrorCode = "native_start_failed", NativeHistory = null } });
        var summary = (await Queries.GetConversationBranchesAsync(route.ProjectId)).Branches.Single(item => item.BranchId == branch.BranchId).SessionSummary!;
        Assert.Equal(1, summary.OpenMembers);
        Assert.Equal(0, summary.RunningMembers);
        Assert.Null(summary.IdleDeadlineAt);
        await ReportAsync(route, elements: null, supportsBranches: false);
        summary = (await Queries.GetConversationBranchesAsync(route.ProjectId)).Branches.Single(item => item.BranchId == branch.BranchId).SessionSummary!;
        Assert.Equal(0, summary.OpenMembers);
        Assert.Equal(1, summary.UnsupportedMembers);
    }

    [Fact]
    public async Task A_branch_can_pause_and_continue_while_the_base_is_busy_and_later_base_input_does_not_disable_it()
    {
        var route = await RouteAsync();
        var branch = await OpenBranchAsync(route);
        var branchSource = await SourceAsync(route, branch.BranchId);
        var baseSource = await SourceAsync(route, route.Binding.BranchId!.Value);
        var branchTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = ReceiverKeys.ActionId(branchSource), StartedAt = fixture.Clock.UtcNow };
        var baseTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = ReceiverKeys.ActionId(baseSource), StartedAt = fixture.Clock.UtcNow };
        await ReportAsync(route, Element(branch) with { Activity = ReceiverActivities.Responding, Queue = Queue(inFlight: 1), ActiveTurn = branchTurn }, baseTurn);
        var stop = (await Admin.RequestReceiverTurnStopAsync(route.ProjectId, new RequestReceiverTurnStopCommand
        {
            MembershipId = route.MembershipId, BranchId = branch.BranchId, ExpectedConnectorId = route.World.Developer.Connector.ConnectorId,
            ExpectedReceiverInstanceId = route.InstanceId, ExpectedGeneration = branch.SessionGeneration,
            ExpectedExecutionId = branchTurn.ExecutionId, ExpectedActionId = branchTurn.ActionId
        }, fixture.Options())).Data;
        using (var response = await route.World.Developer.Client.PostAsync($"/api/v1/projects/{route.ProjectId}/receiver-turn-controls/sync",
                   new StringContent(JsonSerializer.Serialize(new ReceiverTurnControlSyncCommand
                   {
                       MembershipId = route.MembershipId, BranchId = branch.BranchId, ReceiverInstanceId = route.InstanceId,
                       Generation = branch.SessionGeneration, Receipt = new ReceiverTurnStopReceipt
                       { RequestId = stop.RequestId, ExecutionId = branchTurn.ExecutionId, ActionId = branchTurn.ActionId, State = "interrupted" }
                   }, HarnessJson.Options), System.Text.Encoding.UTF8, "application/json")))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await ReportAsync(route, Element(branch), baseTurn);
        var projected = await BranchAsync(route, branch.BranchId);
        Assert.Equal(stop.RequestId, projected.TurnStop!.RequestId);
        Assert.True(projected.TurnStop.CanResume);
        var resumed = (await Admin.ResumeReceiverTurnAsync(route.ProjectId, new ResumeReceiverTurnCommand { StopRequestId = stop.RequestId }, fixture.Options())).Data;
        Assert.Equal(branch.BranchId, (await Queries.GetMessageAsync(route.ProjectId, resumed.MessageId)).BranchId);
        Assert.False((await BranchAsync(route, branch.BranchId)).TurnStop!.CanResume);
    }

    private static void AssertUnknown(BranchSessionView view)
    {
        Assert.Null(view.Activity); Assert.Null(view.Queue); Assert.Null(view.ActiveTurn); Assert.Null(view.ReceiverInstanceId);
        Assert.Null(view.IdleDeadlineAt); Assert.Null(view.ReportedAt); Assert.Null(view.TurnStop); Assert.Null(view.Runtime);
        Assert.Null(view.LastOutcome); Assert.Null(view.Error);
    }

    private static void AssertNullHistory(BranchSessionView view)
    {
        AssertUnknown(view);
        Assert.Null(view.HistoricalRuntime);
    }

    private ReceiverOutcome Outcome(Guid source, string outcome) => new()
    {
        EventId = source, ActionId = ReceiverKeys.ActionId(source), Outcome = outcome, At = fixture.Clock.UtcNow
    };

    private static void AssertRuntime(ReceiverRuntime expected, ReceiverRuntime? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.SessionUsage, actual.SessionUsage);
        Assert.Equal(expected.Context, actual.Context);
        Assert.Equal(expected.CostEstimates!.Session!.Amounts.Single(), actual.CostEstimates!.Session!.Amounts.Single());
    }

    private ReceiverRuntime Runtime(long input, long used, string amount) => new()
    {
        ObservedAt = fixture.Clock.UtcNow,
        SessionUsage = new ReceiverRuntimeUsage
        {
            Coverage = "self", InputTokens = Counter(input), OutputTokens = Counter(5),
            CachedInputTokens = Counter(2), ReasoningOutputTokens = Counter(1)
        },
        Context = new ReceiverRuntimeContext
        {
            UsedTokens = Counter(used), WindowTokens = new() { Value = 100, Quality = MetricQuality.Reported, Source = "fixed.test" },
            Basis = ContextBasis.ExactWindow
        },
        CostEstimates = new ReceiverCostEstimates
        {
            Session = new ReceiverCostEstimate
            {
                Amounts = [new() { Currency = "USD", Amount = amount }],
                Quality = "estimated", Completeness = "complete", Source = "receiver.configured_prices"
            }
        }
    };

    private static CounterValue Counter(long value) => new() { Value = value, Quality = MetricQuality.Reported, Source = "fixed.test" };

    private async Task<BranchSessionView> BranchAsync(Route route, Guid branchId) =>
        Assert.Single((await Admin.GetBranchSessionsAsync(route.ProjectId)).Items, item => item.MembershipId == route.MembershipId && item.BranchId == branchId);

    private async Task<BranchSession> OpenBranchAsync(Route route)
    {
        var view = await Queries.GetConversationBranchesAsync(route.ProjectId);
        var result = await Admin.CreateConversationBranchAsync(route.ProjectId, new CreateConversationBranchCommand
        { ExpectedBranchRevision = view.BranchRevision, ExpectedActiveBranchId = view.ActiveBranchId, CreateOnly = true }, fixture.Options());
        var branch = result.Data.Branches.Single(item => view.Branches.All(old => old.BranchId != item.BranchId)).BranchId;
        await SourceAsync(route, branch);
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        return read.QueryNoTracking<BranchSession>().Single(item => item.ProjectId == route.ProjectId && item.MembershipId == route.MembershipId && item.BranchId == branch);
    }

    private async Task<Guid> SourceAsync(Route route, Guid branch)
    {
        var sent = await fixture.GetService<ICommandService>().SendMessageAsync(route.ProjectId, new SendMessageCommand
        { Body = "Fixed projection test input", ClientMessageId = Guid.NewGuid().ToString("N"), BranchId = branch,
            Mentions = [route.World.Developer.Agent.AgentId] }, fixture.Options());
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        return read.QueryNoTracking<EventRecord>().Single(item => item.ProjectId == route.ProjectId && item.EntityId == sent.Data.MessageId && item.Type == "message.created").EventId;
    }

    private ReceiverBranchSessionReport Element(BranchSession row) => new()
    {
        BranchId = row.BranchId, Generation = row.SessionGeneration, RequestId = row.SessionRequestId,
        Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle, ActivitySince = fixture.Clock.UtcNow, WaitingInteractionIds = [], Queue = Queue(),
        Workspace = new ReceiverWorkspaceReport { Generation = row.SessionGeneration, RequestId = row.SessionRequestId, State = "ready",
            ActualPath = fixture.DataDirectory, HostName = Environment.MachineName, PathKind = "windows", BranchId = row.BranchId, NativeHistory = BranchNativeHistories.New }
    };

    private static ReceiverQueueCounts Queue(int inFlight = 0, int unknown = 0) => new()
    { Queued = 0, InFlight = inFlight, WaitingUser = 0, Failed = 0, Unknown = unknown };

    private async Task<Route> RouteAsync()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var invited = (await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, fixture.Options())).Data;
        var member = invited.Members.Single(item => item.AgentId == world.Developer.Agent.AgentId);
        var binding = (await Admin.RequestReceiverSessionAsync(world.Project.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = member.MembershipId }, fixture.Options())).Data;
        var route = new Route { World = world, ProjectId = world.Project.ProjectId, MembershipId = member.MembershipId, Binding = binding };
        await ReportAsync(route);
        return route;
    }

    private async Task ReportAsync(Route route, ReceiverBranchSessionReport? element = null, ReceiverActiveTurn? baseTurn = null,
        IReadOnlyList<ReceiverBranchSessionReport>? elements = null, bool supportsBranches = true, ReceiverRuntime? baseRuntime = null,
        ReceiverOutcome? baseOutcome = null, ReceiverError? baseError = null)
    {
        var capabilities = new Dictionary<string, ReceiverCapability>
        {
            [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" },
            [ReceiverCapabilityKeys.ConversationBranches] = new() { State = "supported" },
            [ReceiverCapabilityKeys.TurnControls] = new() { State = "supported" }
        };
        if (supportsBranches) capabilities[ReceiverCapabilityKeys.BranchSessions] = new() { State = "supported" };
        var report = new ReceiverReportCommand
        {
            MembershipId = route.MembershipId, InstallationId = route.InstallationId, ReceiverInstanceId = route.InstanceId,
            InstanceStartedAt = route.StartedAt, Seq = ++route.Seq, TtlSeconds = 90,
            Receiver = new ReceiverIdentity { Implementation = "fixed-projection-receiver", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = capabilities, Session = ReceiverSessionStates.Ready,
            Activity = baseTurn is null ? ReceiverActivities.Idle : ReceiverActivities.Responding, ActivitySince = route.StartedAt,
            WaitingInteractionIds = [], Queue = Queue(baseTurn is null ? 0 : 1), ActiveTurn = baseTurn, Runtime = baseRuntime,
            LastOutcome = baseOutcome, Error = baseError,
            Workspace = new ReceiverWorkspaceReport { Generation = route.Binding.Generation, RequestId = route.Binding.RequestId, State = "ready",
                ActualPath = fixture.DataDirectory, HostName = Environment.MachineName, PathKind = "windows", BranchId = route.Binding.BranchId,
                NativeHistory = BranchNativeHistories.New },
            BranchSessions = element is null ? elements : [element]
        };
        using var response = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(report, HarnessJson.Options), ReceiverKeys.Report(route.InstanceId, route.Seq));
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private sealed class Route
    {
        public required World World { get; init; }
        public required Guid ProjectId { get; init; }
        public required Guid MembershipId { get; init; }
        public required ReceiverWorkspaceView Binding { get; set; }
        public Guid InstallationId { get; } = Guid.NewGuid();
        public Guid InstanceId { get; set; } = Guid.NewGuid();
        public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
        public long Seq { get; set; }
    }
}
