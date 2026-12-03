using System.Net;
using System.Text;
using System.Text.Json;
using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class ReceiverTurnControlTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Stop_is_durable_deduplicated_and_only_an_exact_receipt_confirms_interruption()
    {
        var route = await RouteAsync();
        var key = fixture.Options();
        var requested = await Admin.RequestReceiverTurnStopAsync(route.ProjectId, StopCommand(route), key);
        Assert.Equal("requested", requested.Data.State);
        Assert.Null(requested.Data.CompletedAt);
        Assert.Equal(requested.Data.RequestId, (await Admin.RequestReceiverTurnStopAsync(route.ProjectId, StopCommand(route), key)).Data.RequestId);
        Assert.Equal(requested.Data.RequestId, (await Admin.RequestReceiverTurnStopAsync(route.ProjectId, StopCommand(route), fixture.Options())).Data.RequestId);
        var polled = await SyncAsync(route);
        Assert.Equal(requested.Data.RequestId, polled.StopRequest!.RequestId);
        Assert.Equal("requested", (await ReceiverAsync(route)).TurnStop!.State);
        Assert.NotNull((await ReceiverAsync(route)).ActiveTurn);
        var ack = await SyncAsync(route, Receipt(requested.Data, "interrupted"), idle: true);
        Assert.Null(ack.StopRequest);
        Assert.Equal("interrupted", (await ReceiverAsync(route)).TurnStop!.State);
        Assert.NotNull((await ReceiverAsync(route)).TurnStop!.CompletedAt);
        await ReportAsync(route, active: false);
        Assert.Empty((await Queries.GetSnapshotAsync(route.ProjectId)).ActiveReceiverTurns);
        Assert.Null((await ReceiverAsync(route)).ActiveTurn);
        Assert.Equal("interrupted", (await ReceiverAsync(route)).TurnStop!.State);
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        Assert.Single(read.QueryNoTracking<ReceiverTurnStop>().Where(row => row.ProjectId == route.ProjectId));
    }

    [Fact]
    public async Task Polling_without_receipt_completes_while_external_write_lock_is_held()
    {
        var route = await RouteAsync();
        var stop = (await Admin.RequestReceiverTurnStopAsync(route.ProjectId, StopCommand(route), fixture.Options())).Data;
        var databasePath = fixture.GetService<HarnessHubServerOptions>().ResolveDatabasePath();
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString();

        await using (var locked = new SqliteConnection(connectionString))
        {
            await locked.OpenAsync();
            using var externalWrite = locked.BeginTransaction(deferred: false);
            var polled = await SyncAsync(route);
            Assert.Equal(stop.RequestId, polled.StopRequest!.RequestId);
        }

        var ack = await SyncAsync(route, Receipt(stop, "interrupted"), idle: true);
        Assert.Null(ack.StopRequest);
    }

    [Fact]
    public async Task Stop_fences_late_outputs_but_never_cancels_the_next_queued_action()
    {
        var route = await RouteAsync();
        var oldAction = route.Turn.ActionId;
        var stop = (await Admin.RequestReceiverTurnStopAsync(route.ProjectId, StopCommand(route), fixture.Options())).Data;
        using (var blocked = await OutputAsync(route, oldAction)) Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        await SyncAsync(route, Receipt(stop, "interrupted"), idle: true);
        route.Turn = await NextTurnAsync(route);
        await ReportAsync(route);
        var next = await SyncAsync(route);
        Assert.Null(next.StopRequest);
        using (var valid = await OutputAsync(route, route.Turn.ActionId)) Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        using (var late = await OutputAsync(route, oldAction)) Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        var target = Assert.Single((await Queries.GetSnapshotAsync(route.ProjectId)).ActiveReceiverTurns);
        Assert.Equal(route.Turn.ExecutionId, target.ActiveTurn.ExecutionId);
        Assert.Null(target.TurnStop);
        Assert.Equal(stop.RequestId, (await ReceiverAsync(route)).TurnStop!.RequestId);
    }

    [Fact]
    public async Task A_racing_stop_request_requires_an_explicit_receipt_before_it_is_already_finished()
    {
        var route = await RouteAsync();
        var stop = (await Admin.RequestReceiverTurnStopAsync(route.ProjectId, StopCommand(route), fixture.Options())).Data;
        route.Turn = await NextTurnAsync(route);
        // The independent control channel can observe the new turn before the next full report.
        Assert.Equal(stop.RequestId, (await SyncAsync(route)).StopRequest!.RequestId);
        Assert.Equal("requested", (await ReceiverAsync(route)).TurnStop!.State);
        Assert.Null((await SyncAsync(route, Receipt(stop, "already_finished"))).StopRequest);
        Assert.Equal("already_finished", (await ReceiverAsync(route)).TurnStop!.State);
        using var invalid = await SyncRawAsync(route, SyncCommand(route, Receipt(stop, "interrupted")));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        await ReportAsync(route);
        Assert.Equal(route.Turn.ExecutionId, (await ReceiverAsync(route)).ActiveTurn!.ExecutionId);
    }

    [Fact]
    public async Task Failed_stop_can_be_retried_with_a_new_request_without_a_late_old_receipt_completing_it()
    {
        var route = await RouteAsync();
        var firstKey = fixture.Options();
        var first = (await Admin.RequestReceiverTurnStopAsync(route.ProjectId, StopCommand(route), firstKey)).Data;
        await SyncAsync(route, Receipt(first, "failed", "interrupt_unconfirmed"));
        Assert.Equal("failed", (await ReceiverAsync(route)).TurnStop!.State);
        var second = (await Admin.RequestReceiverTurnStopAsync(route.ProjectId, StopCommand(route), fixture.Options())).Data;
        Assert.NotEqual(first.RequestId, second.RequestId);
        Assert.Equal(first.RequestId, (await Admin.RequestReceiverTurnStopAsync(route.ProjectId, StopCommand(route), firstKey)).Data.RequestId);
        var oldAck = await SyncAsync(route, Receipt(first, "failed", "interrupt_unconfirmed"));
        Assert.Equal(second.RequestId, oldAck.StopRequest!.RequestId);
        Assert.Equal("requested", (await ReceiverAsync(route)).TurnStop!.State);
        await SyncAsync(route, Receipt(second, "interrupted"), idle: true);
        Assert.Equal(second.RequestId, (await ReceiverAsync(route)).TurnStop!.RequestId);
        Assert.Equal("interrupted", (await ReceiverAsync(route)).TurnStop!.State);
    }

    [Fact]
    public async Task Stale_execution_generation_instance_and_expired_lease_never_target_a_replacement_turn()
    {
        var route = await RouteAsync();
        foreach (var stale in new[]
        {
            StopCommand(route) with { ExpectedExecutionId = Guid.NewGuid() },
            StopCommand(route) with { ExpectedGeneration = 1 },
            StopCommand(route) with { ExpectedReceiverInstanceId = Guid.NewGuid() },
            StopCommand(route) with { ExpectedConnectorId = route.World.Lead.Connector.ConnectorId }
        })
            Assert.Equal(BusinessErrorCodes.ParticipationStale,
                (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverTurnStopAsync(route.ProjectId, stale, fixture.Options()))).Code);
        fixture.Clock.Offset = TimeSpan.FromMinutes(3);
        try
        {
            Assert.Empty((await Queries.GetSnapshotAsync(route.ProjectId)).ActiveReceiverTurns);
            await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverTurnStopAsync(route.ProjectId, StopCommand(route), fixture.Options()));
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
        var oldCommand = SyncCommand(route);
        route.InstanceId = Guid.NewGuid();
        route.StartedAt = route.StartedAt.AddSeconds(1);
        await ReportAsync(route);
        using var oldSync = await SyncRawAsync(route, oldCommand);
        Assert.Equal(HttpStatusCode.Conflict, oldSync.StatusCode);
        Assert.Equal(route.InstanceId, (await ReceiverAsync(route)).ReceiverInstanceId);
    }

    [Fact]
    public async Task Only_the_local_user_can_request_stop_and_only_the_selected_connector_can_acknowledge_it()
    {
        var route = await RouteAsync();
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(route.World.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
        {
            var forbidden = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverTurnStopAsync(route.ProjectId, StopCommand(route), fixture.Options()));
            Assert.Equal(BusinessErrorCodes.Forbidden, forbidden.Code);
        }
        var stop = (await Admin.RequestReceiverTurnStopAsync(route.ProjectId, StopCommand(route), fixture.Options())).Data;
        using var other = await SyncRawAsync(route, SyncCommand(route, Receipt(stop, "interrupted")), route.World.Lead.Client);
        Assert.False(other.IsSuccessStatusCode);
        Assert.Equal("requested", (await ReceiverAsync(route)).TurnStop!.State);
        var adminSync = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => fixture.GetService<IReceiverTurnControlService>().SyncAsync(route.ProjectId, SyncCommand(route)));
        Assert.Equal(BusinessErrorCodes.Forbidden, adminSync.Code);
    }

    [Fact]
    public async Task Wrong_turn_receipts_and_invalid_reports_cannot_mutate_the_current_stop()
    {
        var route = await RouteAsync();
        var stop = (await Admin.RequestReceiverTurnStopAsync(route.ProjectId, StopCommand(route), fixture.Options())).Data;
        using (var wrong = await SyncRawAsync(route, SyncCommand(route, Receipt(stop, "interrupted") with { ExecutionId = Guid.NewGuid() })))
            Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);
        using (var wrongError = await SyncRawAsync(route, SyncCommand(route, Receipt(stop, "failed", "fixed-arbitrary-error"))))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, wrongError.StatusCode);
        using (var invalid = await ReportRawAsync(route, active: true, turn: route.Turn with { ActionId = "e" + Guid.NewGuid().ToString("N") }))
            Assert.Equal(HttpStatusCode.Conflict, invalid.StatusCode);
        Assert.Equal("requested", (await ReceiverAsync(route)).TurnStop!.State);
        Assert.Equal(route.Turn.ExecutionId, (await ReceiverAsync(route)).ActiveTurn!.ExecutionId);
    }

    [Fact]
    public async Task Group_projection_keeps_own_workspace_while_exposing_the_exact_busy_task_scope_and_stop_controls_work_when_locked()
    {
        var group = await RouteAsync();
        var scope = await ScopeAsync(group);
        await ReportAsync(scope);
        var snapshot = await Queries.GetSnapshotAsync(group.ProjectId);
        Assert.Equal(2, snapshot.ActiveReceiverTurns.Count);
        Assert.Null(snapshot.Members.Single(member => member.AgentId == group.World.Developer.Agent.AgentId).Workspace!.RequestedPath);
        var taskTarget = Assert.Single(snapshot.ActiveReceiverTurns, target => target.ProjectId == scope.ProjectId);
        Assert.Equal(scope.Binding.Generation, taskTarget.Generation);
        Assert.Equal(scope.Turn.ExecutionId, taskTarget.ActiveTurn.ExecutionId);
        Assert.NotNull(taskTarget.RootTaskId);
        Assert.Single((await Queries.GetSnapshotAsync(scope.ProjectId)).ActiveReceiverTurns);
        var scopeProject = (await Queries.GetSnapshotAsync(scope.ProjectId)).Project;
        await Admin.MarkTaskDirectoryUnavailableAsync(scope.ProjectId,
            new TaskDirectoryUnavailableCommand { ExpectedVersion = scopeProject.Version }, fixture.Options());
        var requested = await Admin.RequestReceiverTurnStopAsync(scope.ProjectId, StopCommand(scope), fixture.Options());
        Assert.Equal("requested", requested.Data.State);
        Assert.Equal(requested.Data.RequestId, (await SyncAsync(scope)).StopRequest!.RequestId);
        await SyncAsync(scope, Receipt(requested.Data, "interrupted"), idle: true);
        Assert.Equal("interrupted", (await ReceiverAsync(scope)).TurnStop!.State);
        Assert.Null((await ReceiverAsync(group)).TurnStop);
    }

    [Fact]
    public async Task Unsupported_control_keeps_truthful_activity_but_cannot_claim_a_stop_was_requested()
    {
        var route = await RouteAsync();
        await ReportAsync(route, supported: false);
        var target = Assert.Single((await Queries.GetSnapshotAsync(route.ProjectId)).ActiveReceiverTurns);
        Assert.False(target.CanStop);
        var unsupported = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverTurnStopAsync(route.ProjectId, StopCommand(route), fixture.Options()));
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, unsupported.Code);
        Assert.Null((await ReceiverAsync(route)).TurnStop);
    }

    [Fact]
    public async Task A_delayed_old_poll_cannot_terminalize_a_newer_turns_stop_request()
    {
        var route = await RouteAsync();
        var first = (await Admin.RequestReceiverTurnStopAsync(route.ProjectId, StopCommand(route), fixture.Options())).Data;
        var delayedPoll = SyncCommand(route);
        route.Turn = await NextTurnAsync(route);
        await ReportAsync(route);
        var second = (await Admin.RequestReceiverTurnStopAsync(route.ProjectId, StopCommand(route), fixture.Options())).Data;
        using (var response = await SyncRawAsync(route, delayedPoll))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(first.RequestId, json.RootElement.GetProperty("data").GetProperty("stop_request").GetProperty("request_id").GetGuid());
        }
        Assert.Equal("requested", (await ReceiverAsync(route)).TurnStop!.State);
        Assert.Equal(second.RequestId, (await ReceiverAsync(route)).TurnStop!.RequestId);
        var current = await SyncAsync(route, Receipt(first, "already_finished"));
        Assert.Equal(second.RequestId, current.StopRequest!.RequestId);
        Assert.Equal("requested", current.StopRequest.State);
        await SyncAsync(route, Receipt(second, "interrupted"), idle: true);
        Assert.Equal("interrupted", (await ReceiverAsync(route)).TurnStop!.State);
    }

    [Fact]
    public async Task Receipt_from_an_ended_session_generation_cannot_apply_to_a_new_session()
    {
        var route = await RouteAsync();
        var stop = (await Admin.RequestReceiverTurnStopAsync(route.ProjectId, StopCommand(route), fixture.Options())).Data;
        await SyncAsync(route, Receipt(stop, "interrupted"), idle: true);
        await ReportAsync(route, active: false);
        await Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId }, fixture.Options());
        using var stale = await SyncRawAsync(route, SyncCommand(route, Receipt(stop, "interrupted"), idle: true));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Null((await ReceiverAsync(route)).ActiveTurn);
        Assert.Null((await ReceiverAsync(route)).TurnStop);
    }

    [Fact]
    public async Task Stopping_a_native_turn_does_not_block_truthful_business_run_finish()
    {
        var route = await RouteAsync();
        var root = await fixture.CreateRootTaskViaProposalAsync(route.World.Lead, route.ProjectId, route.World.Developer.Agent.AgentId);
        var claim = await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(route.World.Developer.Client, route.ProjectId,
            CommandOperations.TasksClaim, new ClaimTaskCommand { TaskId = root.TaskId, ExpectedVersion = root.Version });
        var stopped = await Admin.RequestReceiverTurnStopAsync(route.ProjectId, StopCommand(route), fixture.Options());
        var finished = await fixture.SendCommandAsync<RunStateResult>(route.World.Developer.Client, route.ProjectId, CommandOperations.RunsFinish,
            new FinishRunCommand { TaskId = root.TaskId, RunId = claim.Data.RunId, ExpectedVersion = claim.Data.Version, Outcome = "interrupted" },
            ReceiverKeys.Output(route.Turn.ActionId, 2));
        Assert.Equal("interrupted", finished.Data.RunState);
        Assert.Equal("requested", (await ReceiverAsync(route)).TurnStop!.State);
        await SyncAsync(route, Receipt(stopped.Data, "interrupted"), idle: true);
    }

    [Fact]
    public async Task Execution_badge_does_not_count_ready_catalogue_entries_or_unattributed_group_chat()
    {
        var group = await RouteAsync(); // Its own group route is genuinely responding.
        for (var i = 0; i < 3; i++)
            await fixture.CreateRootTaskViaProposalAsync(group.World.Lead, group.ProjectId, group.World.Developer.Agent.AgentId);
        for (var i = 0; i < 4; i++) _ = await ScopeAsync(group); // Native scopes have not begun a turn.
        var snapshot = await Queries.GetSnapshotAsync(group.ProjectId);
        Assert.Equal(0, snapshot.Project.ActiveTaskConversationCount);
        Assert.Equal(7, (await Queries.GetTasksAsync(group.ProjectId, null, null)).Items.Count);
        Assert.Equal(7, snapshot.Tasks.Count(task => task.ParentTaskId is null));
        Assert.Equal(0, (await Queries.GetProjectsAsync()).Projects.Single(project => project.ProjectId == group.ProjectId).ActiveTaskConversationCount);
    }

    [Fact]
    public async Task Execution_badge_counts_a_ready_task_only_during_a_trusted_native_turn_and_excludes_waiting_stopped_or_archived()
    {
        var group = await RouteAsync();
        var scope = await ScopeAsync(group);
        await ReportAsync(scope);
        var root = (await Queries.GetSnapshotAsync(scope.ProjectId)).Project.RootTaskId!.Value;
        Assert.Equal("ready", (await Queries.GetTaskAsync(scope.ProjectId, root)).Task.State);
        Assert.Equal(1, (await Queries.GetSnapshotAsync(group.ProjectId)).Project.ActiveTaskConversationCount);
        fixture.Clock.Offset = TimeSpan.FromMinutes(3);
        try { Assert.Equal(0, (await Queries.GetSnapshotAsync(group.ProjectId)).Project.ActiveTaskConversationCount); }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
        var stop = (await Admin.RequestReceiverTurnStopAsync(scope.ProjectId, StopCommand(scope), fixture.Options())).Data;
        Assert.Equal(1, (await Queries.GetSnapshotAsync(group.ProjectId)).Project.ActiveTaskConversationCount);
        await SyncAsync(scope, Receipt(stop, "interrupted"), idle: true);
        // The native completion receipt is stronger than the still-stale responding report.
        Assert.NotNull((await ReceiverAsync(scope)).ActiveTurn);
        Assert.Equal(0, (await Queries.GetSnapshotAsync(group.ProjectId)).Project.ActiveTaskConversationCount);
        scope.Turn = await NextTurnAsync(scope);
        await ReportAsync(scope);
        Assert.Equal(1, (await Queries.GetSnapshotAsync(group.ProjectId)).Project.ActiveTaskConversationCount);
        var question = await fixture.SendCommandAsync<InteractionView>(scope.World.Developer.Client, scope.ProjectId, CommandOperations.InteractionsCreate,
            new CreateInteractionCommand { Kind = InteractionKinds.Text, Title = "Fixed task question", NativeRef = "fixed-question",
                ExpiresInSeconds = 600, TaskId = root, MembershipId = scope.MembershipId }, ReceiverKeys.Output(scope.Turn.ActionId, 10));
        using (var waiting = await ReportRawAsync(scope, activity: "waiting_user", waitingIds: [question.Data.InteractionId]))
            Assert.Equal(HttpStatusCode.OK, waiting.StatusCode);
        Assert.Equal(0, (await Queries.GetSnapshotAsync(group.ProjectId)).Project.ActiveTaskConversationCount);
        await ReportAsync(scope);
        Assert.Equal(1, (await Queries.GetSnapshotAsync(group.ProjectId)).Project.ActiveTaskConversationCount);
        await Admin.ArchiveTaskConversationAsync(group.ProjectId,
            new TaskConversationCommand { TaskId = root, ExpectedVersion = (await Queries.GetTaskAsync(scope.ProjectId, root)).Task.Version }, fixture.Options());
        Assert.NotNull((await ReceiverAsync(scope)).ActiveTurn);
        Assert.Equal(0, (await Queries.GetSnapshotAsync(group.ProjectId)).Project.ActiveTaskConversationCount);
        Assert.Single((await Queries.GetTasksAsync(group.ProjectId, null, null)).Items);
    }

    [Fact]
    public async Task Execution_badge_rolls_multiple_running_children_up_to_one_legacy_root_and_excludes_accepted_or_unknown_only_runs()
    {
        var route = await RouteAsync();
        var root = await fixture.CreateRootTaskViaProposalAsync(route.World.Lead, route.ProjectId, route.World.Developer.Agent.AgentId);
        var first = await Commands.CreateTaskAsync(route.ProjectId, new CreateTaskCommand
        { ParentTaskId = root.TaskId, ExpectedParentVersion = root.Version, OwnerAgentId = route.World.Developer.Agent.AgentId,
            Title = "Fixed first child", Description = "Fixed work", Acceptance = [new AcceptanceCriterion { Text = "Done" }] }, fixture.Options());
        var second = await Commands.CreateTaskAsync(route.ProjectId, new CreateTaskCommand
        { ParentTaskId = root.TaskId, ExpectedParentVersion = root.Version + 1, OwnerAgentId = route.World.Developer.Agent.AgentId,
            Title = "Fixed second child", Description = "Fixed work", Acceptance = [new AcceptanceCriterion { Text = "Done" }] }, fixture.Options());
        var firstClaim = await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(route.World.Developer.Client, route.ProjectId, CommandOperations.TasksClaim,
            new ClaimTaskCommand { TaskId = first.Data.TaskId, ExpectedVersion = first.Data.Version });
        Assert.Equal(0, (await Queries.GetSnapshotAsync(route.ProjectId)).Project.ActiveTaskConversationCount);
        await fixture.SendCommandAsync<RunStateResult>(route.World.Developer.Client, route.ProjectId, CommandOperations.RunsStarted,
            new StartRunCommand { TaskId = first.Data.TaskId, RunId = firstClaim.Data.RunId, ExpectedVersion = firstClaim.Data.Version });
        var secondClaim = await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(route.World.Developer.Client, route.ProjectId, CommandOperations.TasksClaim,
            new ClaimTaskCommand { TaskId = second.Data.TaskId, ExpectedVersion = second.Data.Version });
        await fixture.SendCommandAsync<RunStateResult>(route.World.Developer.Client, route.ProjectId, CommandOperations.RunsStarted,
            new StartRunCommand { TaskId = second.Data.TaskId, RunId = secondClaim.Data.RunId, ExpectedVersion = secondClaim.Data.Version });
        Assert.Equal(1, (await Queries.GetSnapshotAsync(route.ProjectId)).Project.ActiveTaskConversationCount);
        var parentClaim = await fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(route.World.Developer.Client, route.ProjectId, CommandOperations.TasksClaim,
            new ClaimTaskCommand { TaskId = root.TaskId, ExpectedVersion = root.Version + 2 });
        await Commands.WaitTaskAsync(route.ProjectId, new WaitTaskCommand
        { TaskId = root.TaskId, ExpectedVersion = parentClaim.Data.Version, TargetAgentId = route.World.Developer.Agent.AgentId, Question = "Fixed parent question" }, fixture.Options());
        // A waiting parent still has genuine executing child work; it remains one root.
        Assert.Equal(1, (await Queries.GetSnapshotAsync(route.ProjectId)).Project.ActiveTaskConversationCount);
        await fixture.SendCommandAsync<RunStateResult>(route.World.Developer.Client, route.ProjectId, CommandOperations.RunsFinish,
            new FinishRunCommand { TaskId = first.Data.TaskId, RunId = firstClaim.Data.RunId, ExpectedVersion = firstClaim.Data.Version, Outcome = "succeeded" });
        Assert.Equal(1, (await Queries.GetSnapshotAsync(route.ProjectId)).Project.ActiveTaskConversationCount);
        await Commands.MarkRunUnknownAsync(route.ProjectId, new MarkRunUnknownCommand
        { TaskId = second.Data.TaskId, RunId = secondClaim.Data.RunId, ExpectedVersion = secondClaim.Data.Version, Reason = "Fixed unverified execution" }, fixture.Options());
        Assert.Equal(0, (await Queries.GetSnapshotAsync(route.ProjectId)).Project.ActiveTaskConversationCount);
        Assert.Single((await Queries.GetTasksAsync(route.ProjectId, null, null)).Items, task => task.ParentTaskId is null);
    }

    [Fact]
    public async Task Continue_creates_one_new_directed_input_without_broadcasting_or_reopening_the_session()
    {
        var route = await RouteAsync();
        await Admin.InviteProjectMembersAsync(route.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = route.World.Lead.Agent.AgentId, ConnectorId = route.World.Lead.Connector.ConnectorId }] }, fixture.Options());
        var project = (await Queries.GetSnapshotAsync(route.ProjectId)).Project;
        await Admin.UpdateProjectAsync(route.ProjectId, new UpdateProjectCommand
        { ExpectedVersion = project.Version, NotifyUnmentionedMembers = true }, fixture.Options());
        var stop = await PausedAsync(route);
        Assert.True((await ReceiverAsync(route)).TurnStop!.CanResume);
        var stableKey = fixture.Options();
        var command = new ResumeReceiverTurnCommand { StopRequestId = stop.RequestId };
        var first = await Admin.ResumeReceiverTurnAsync(route.ProjectId, command, stableKey);
        var replay = await Admin.ResumeReceiverTurnAsync(route.ProjectId, command, stableKey);
        var otherKey = await Admin.ResumeReceiverTurnAsync(route.ProjectId, command, fixture.Options());
        Assert.Equal(first.CommandId, replay.CommandId);
        Assert.Equal(first.Data.MessageId, otherKey.Data.MessageId);
        var message = await Queries.GetMessageAsync(route.ProjectId, first.Data.MessageId);
        Assert.Equal("继续刚才暂停的工作。", message.Body);
        Assert.Equal(HarnessHub.Contracts.Queries.MessageAuthorKinds.System, message.AuthorKind);
        Assert.Equal(route.World.Developer.Agent.AgentId, Assert.Single(message.Mentions));
        Assert.Null(message.TaskId);
        var current = (await ReceiverAsync(route)).TurnStop!;
        Assert.False(current.CanResume);
        Assert.Equal(first.Data.MessageId, current.ResumeMessageId);
        Assert.Equal(route.Binding.Generation, (await Queries.GetMembersAsync(route.ProjectId)).Members.Single(member => member.MembershipId == route.MembershipId).Workspace!.Generation);
        Assert.Equal(route.InstanceId, (await ReceiverAsync(route)).ReceiverInstanceId);
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            Assert.Single(read.QueryNoTracking<Message>().Where(row => row.ProjectId == route.ProjectId && row.ClientMessageId == "resume-stop:" + stop.RequestId.ToString("N")));
            var created = read.QueryNoTracking<EventRecord>().Single(row => row.Type == "message.created" && row.EntityId == first.Data.MessageId);
            var inbox = Assert.Single(read.QueryNoTracking<InboxEntry>().Where(row => row.EventSeq == created.Seq));
            Assert.Equal(route.World.Developer.Agent.AgentId, inbox.RecipientAgentId);
            Assert.Equal(route.MembershipId, inbox.MembershipId);
            Assert.Equal(route.World.Developer.Connector.ConnectorId, inbox.ConnectorId);
            route.Turn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = ReceiverKeys.ActionId(created.EventId), StartedAt = DateTimeOffset.UtcNow };
        }
        await ReportAsync(route);
        using (var old = await OutputAsync(route, stop.ActionId)) Assert.Equal(HttpStatusCode.Conflict, old.StatusCode);
        using (var resumed = await OutputAsync(route, route.Turn.ActionId)) Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        Assert.Equal(first.Data.MessageId, (await Admin.ResumeReceiverTurnAsync(route.ProjectId, command, fixture.Options())).Data.MessageId);
    }

    [Fact]
    public async Task Continue_deduplicates_separate_administrator_clients_with_different_command_keys()
    {
        var route = await RouteAsync();
        var stop = await PausedAsync(route);
        var administrator = fixture.GetService<IPrincipalAccessor>().Current;
        async Task<CommandResult<SendMessageResult>> FromClient(string name)
        {
            using var principal = fixture.GetService<IPrincipalAccessor>().Push(administrator with { PrincipalId = name });
            return await Admin.ResumeReceiverTurnAsync(route.ProjectId, new ResumeReceiverTurnCommand { StopRequestId = stop.RequestId }, fixture.Options());
        }
        var results = await Task.WhenAll(Task.Run(() => FromClient("fixed-first-desktop")), Task.Run(() => FromClient("fixed-second-desktop")));
        Assert.Equal(results[0].Data.MessageId, results[1].Data.MessageId);
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        Assert.Single(read.QueryNoTracking<Message>().Where(row => row.ProjectId == route.ProjectId && row.ClientMessageId == "resume-stop:" + stop.RequestId.ToString("N")));
    }

    [Theory]
    [InlineData("requested")]
    [InlineData("failed")]
    [InlineData("already_finished")]
    public async Task Continue_requires_confirmed_interruption(string state)
    {
        var route = await RouteAsync();
        var stop = (await Admin.RequestReceiverTurnStopAsync(route.ProjectId, StopCommand(route), fixture.Options())).Data;
        if (state != "requested") await SyncAsync(route, Receipt(stop, state, state == "failed" ? "interrupt_unconfirmed" : null), idle: true);
        await ReportAsync(route, active: false);
        Assert.False((await ReceiverAsync(route)).TurnStop!.CanResume);
        var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.ResumeReceiverTurnAsync(route.ProjectId,
            new ResumeReceiverTurnCommand { StopRequestId = stop.RequestId }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.InvalidTransition, error.Code);
    }

    [Fact]
    public async Task Continue_is_permanently_rejected_after_later_input_even_after_that_input_is_acknowledged_and_idle()
    {
        var route = await RouteAsync();
        var stop = await PausedAsync(route);
        var next = await Commands.SendMessageAsync(route.ProjectId, new SendMessageCommand
        { Body = "Fixed newer user input", Mentions = [route.World.Developer.Agent.AgentId], ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
        Assert.False((await ReceiverAsync(route)).TurnStop!.CanResume);
        var command = new ResumeReceiverTurnCommand { StopRequestId = stop.RequestId };
        var queued = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.ResumeReceiverTurnAsync(route.ProjectId, command, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ResourceBusy, queued.Code);
        await fixture.SendCommandAsync<InboxAckResult>(route.World.Developer.Client, route.ProjectId, CommandOperations.InboxAck,
            new AcknowledgeInboxCommand { ThroughEventCursor = next.EventCursor });
        await ReportAsync(route, active: false);
        Assert.False((await ReceiverAsync(route)).TurnStop!.CanResume);
        var finished = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.ResumeReceiverTurnAsync(route.ProjectId, command, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ResourceBusy, finished.Code);
    }

    [Fact]
    public async Task Continue_waits_for_idle_and_does_not_consider_pause_control_events_new_work()
    {
        var route = await RouteAsync();
        var stop = (await Admin.RequestReceiverTurnStopAsync(route.ProjectId, StopCommand(route), fixture.Options())).Data;
        await SyncAsync(route, Receipt(stop, "interrupted"), idle: true);
        Assert.False((await ReceiverAsync(route)).TurnStop!.CanResume);
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.ResumeReceiverTurnAsync(route.ProjectId,
            new ResumeReceiverTurnCommand { StopRequestId = stop.RequestId }, fixture.Options()));
        await ReportAsync(route, active: false);
        Assert.True((await ReceiverAsync(route)).TurnStop!.CanResume);
        using (var queued = await ReportRawAsync(route, active: false, activity: "queued", queued: 1)) Assert.Equal(HttpStatusCode.OK, queued.StatusCode);
        Assert.False((await ReceiverAsync(route)).TurnStop!.CanResume);
        await ReportAsync(route, active: false);
        Assert.True((await ReceiverAsync(route)).TurnStop!.CanResume);
    }

    [Fact]
    public async Task Continue_in_a_direct_conversation_uses_its_own_route_and_leaves_the_group_alone()
    {
        var group = await RouteAsync();
        var directProject = (await Admin.OpenDirectConversationAsync(group.World.Developer.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = group.World.Developer.Connector.ConnectorId }, fixture.Options())).Data;
        var member = Assert.Single((await Queries.GetMembersAsync(directProject.ProjectId)).Members);
        var direct = new Route { World = group.World, ProjectId = directProject.ProjectId, MembershipId = member.MembershipId,
            Binding = member.Workspace!, Workspace = fixture.DataDirectory, Turn = group.Turn, InstallationId = group.InstallationId,
            InstanceId = group.InstanceId, StartedAt = group.StartedAt, Counter = group.Counter };
        direct.Turn = await NextTurnAsync(direct);
        await ReportAsync(direct);
        var stop = await PausedAsync(direct);
        var resumed = await Admin.ResumeReceiverTurnAsync(direct.ProjectId, new ResumeReceiverTurnCommand { StopRequestId = stop.RequestId }, fixture.Options());
        Assert.Equal(direct.ProjectId, (await Queries.GetMessageAsync(direct.ProjectId, resumed.Data.MessageId)).ProjectId);
        Assert.Equal(group.Turn.ExecutionId, (await ReceiverAsync(group)).ActiveTurn!.ExecutionId);
        Assert.Null((await ReceiverAsync(group)).TurnStop);
    }

    [Theory]
    [InlineData("generation")]
    [InlineData("instance")]
    [InlineData("lease")]
    public async Task Continue_revalidates_the_original_receiver_identity(string change)
    {
        var route = await RouteAsync();
        var stop = await PausedAsync(route);
        if (change == "generation")
            await Admin.RequestReceiverSessionAsync(route.ProjectId, new RequestReceiverSessionCommand { MembershipId = route.MembershipId }, fixture.Options());
        else if (change == "instance")
        {
            route.InstanceId = Guid.NewGuid(); route.StartedAt = route.StartedAt.AddSeconds(1);
            await ReportAsync(route, active: false);
        }
        else fixture.Clock.Offset = TimeSpan.FromMinutes(3);
        try
        {
            var rejected = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.ResumeReceiverTurnAsync(route.ProjectId,
                new ResumeReceiverTurnCommand { StopRequestId = stop.RequestId }, fixture.Options()));
            Assert.Equal(BusinessErrorCodes.ParticipationStale, rejected.Code);
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
    }

    [Fact]
    public async Task Continue_inherits_the_child_task_and_rejects_readonly_delegations()
    {
        var group = await RouteAsync();
        var scope = await ScopeAsync(group);
        await ReportAsync(scope);
        var root = (await Queries.GetSnapshotAsync(scope.ProjectId)).Project.RootTaskId!.Value;
        var child = await Commands.CreateTaskAsync(scope.ProjectId, new CreateTaskCommand
        { ParentTaskId = root, ExpectedParentVersion = 1, OwnerAgentId = group.World.Developer.Agent.AgentId,
            Title = "Fixed paused child", Description = "Fixed child work", Acceptance = [new AcceptanceCriterion { Text = "Done" }] }, fixture.Options());
        var sourceMessage = (await Queries.GetMessagesAsync(scope.ProjectId, null, null)).Items.Single(message => message.TaskId == child.Data.TaskId);
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            var source = read.QueryNoTracking<EventRecord>().Single(evt => evt.EntityId == sourceMessage.MessageId && evt.Type == "message.created");
            scope.Turn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = ReceiverKeys.ActionId(source.EventId), StartedAt = DateTimeOffset.UtcNow };
        }
        await ReportAsync(scope);
        var stop = await PausedAsync(scope);
        var resumed = await Admin.ResumeReceiverTurnAsync(scope.ProjectId, new ResumeReceiverTurnCommand { StopRequestId = stop.RequestId }, fixture.Options());
        Assert.Equal(child.Data.TaskId, (await Queries.GetMessageAsync(scope.ProjectId, resumed.Data.MessageId)).TaskId);
        // An unknown-result retry must return the original message even after later work arrived.
        await NextTurnAsync(scope);
        Assert.Equal(resumed.Data.MessageId, (await Admin.ResumeReceiverTurnAsync(scope.ProjectId,
            new ResumeReceiverTurnCommand { StopRequestId = stop.RequestId }, fixture.Options())).Data.MessageId);

        var other = await ScopeAsync(group);
        await ReportAsync(other);
        var otherStop = await PausedAsync(other);
        var project = (await Queries.GetSnapshotAsync(other.ProjectId)).Project;
        await Admin.MarkTaskDirectoryUnavailableAsync(other.ProjectId, new TaskDirectoryUnavailableCommand { ExpectedVersion = project.Version }, fixture.Options());
        Assert.False((await ReceiverAsync(other)).TurnStop!.CanResume);
        var blocked = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.ResumeReceiverTurnAsync(other.ProjectId,
            new ResumeReceiverTurnCommand { StopRequestId = otherStop.RequestId }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.InvalidTransition, blocked.Code);
    }

    [Theory]
    [InlineData("root")]
    [InlineData("child")]
    [InlineData("archive")]
    public async Task Continue_rejects_an_ended_task_or_archived_conversation(string ended)
    {
        var group = await RouteAsync();
        var scope = await ScopeAsync(group);
        await ReportAsync(scope);
        var root = (await Queries.GetSnapshotAsync(scope.ProjectId)).Project.RootTaskId!.Value;
        var child = await Commands.CreateTaskAsync(scope.ProjectId, new CreateTaskCommand
        { ParentTaskId = root, ExpectedParentVersion = 1, OwnerAgentId = group.World.Developer.Agent.AgentId,
            Title = "Fixed ended child", Description = "Fixed child work", Acceptance = [new AcceptanceCriterion { Text = "Done" }] }, fixture.Options());
        var sourceMessage = (await Queries.GetMessagesAsync(scope.ProjectId, null, null)).Items.Single(message => message.TaskId == child.Data.TaskId);
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            var source = read.QueryNoTracking<EventRecord>().Single(evt => evt.EntityId == sourceMessage.MessageId && evt.Type == "message.created");
            scope.Turn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = ReceiverKeys.ActionId(source.EventId), StartedAt = DateTimeOffset.UtcNow };
        }
        await ReportAsync(scope);
        var stop = await PausedAsync(scope);
        Assert.True((await ReceiverAsync(scope)).TurnStop!.CanResume);
        if (ended == "archive")
            await Admin.ArchiveTaskConversationAsync(group.ProjectId, new TaskConversationCommand
            { TaskId = root, ExpectedVersion = (await Queries.GetTaskAsync(scope.ProjectId, root)).Task.Version }, fixture.Options());
        else
        {
            var taskId = ended == "root" ? root : child.Data.TaskId;
            await Commands.CancelTaskAsync(scope.ProjectId, new CancelTaskCommand
            { TaskId = taskId, ExpectedVersion = (await Queries.GetTaskAsync(scope.ProjectId, taskId)).Task.Version, Reason = "Fixed ended work" }, fixture.Options());
        }
        Assert.False((await ReceiverAsync(scope)).TurnStop!.CanResume);
        var blocked = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.ResumeReceiverTurnAsync(scope.ProjectId,
            new ResumeReceiverTurnCommand { StopRequestId = stop.RequestId }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.InvalidTransition, blocked.Code);
        await using var final = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        Assert.Empty(final.QueryNoTracking<Message>().Where(message => message.ProjectId == scope.ProjectId &&
            message.ClientMessageId == "resume-stop:" + stop.RequestId.ToString("N")));
    }

    [Fact]
    public async Task Continue_is_desktop_only_and_cannot_resume_an_older_stop_after_another_turn_has_paused()
    {
        var route = await RouteAsync();
        var first = await PausedAsync(route);
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(route.World.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
        {
            var denied = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.ResumeReceiverTurnAsync(route.ProjectId,
                new ResumeReceiverTurnCommand { StopRequestId = first.RequestId }, fixture.Options()));
            Assert.Equal(BusinessErrorCodes.Forbidden, denied.Code);
        }
        using (var members = await fixture.GetJsonAsync(route.World.Developer.Client, $"/api/v1/projects/{route.ProjectId}/members"))
        {
            var own = members.RootElement.GetProperty("data").GetProperty("members").EnumerateArray()
                .Single(member => member.GetProperty("membership_id").GetGuid() == route.MembershipId);
            Assert.False(own.GetProperty("receiver").GetProperty("turn_stop").GetProperty("can_resume").GetBoolean());
        }
        route.Turn = await NextTurnAsync(route);
        await ReportAsync(route);
        var second = await PausedAsync(route);
        Assert.True((await ReceiverAsync(route)).TurnStop!.CanResume);
        var stale = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.ResumeReceiverTurnAsync(route.ProjectId,
            new ResumeReceiverTurnCommand { StopRequestId = first.RequestId }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ParticipationStale, stale.Code);
        Assert.NotEqual(first.RequestId, second.RequestId);
    }

    private async Task<ReceiverTurnStopView> PausedAsync(Route route)
    {
        var stop = (await Admin.RequestReceiverTurnStopAsync(route.ProjectId, StopCommand(route), fixture.Options())).Data;
        await SyncAsync(route, Receipt(stop, "interrupted"), idle: true);
        await ReportAsync(route, active: false);
        return stop;
    }

    private sealed class Counter { public long Seq { get; set; } }
    private sealed class Route
    {
        public required World World { get; init; }
        public required Guid ProjectId { get; init; }
        public required Guid MembershipId { get; init; }
        public required ReceiverWorkspaceView Binding { get; init; }
        public required string Workspace { get; init; }
        public required ReceiverActiveTurn Turn { get; set; }
        public Guid InstallationId { get; init; } = Guid.NewGuid();
        public Guid InstanceId { get; set; } = Guid.NewGuid();
        public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
        public Counter Counter { get; init; } = new();
    }

    private async Task<Route> RouteAsync()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var members = await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, fixture.Options());
        var member = members.Data.Members.Single(item => item.AgentId == world.Developer.Agent.AgentId);
        var binding = (await Queries.GetMembersAsync(world.Project.ProjectId)).Members.Single(item => item.AgentId == world.Developer.Agent.AgentId).Workspace!;
        var route = new Route
        {
            World = world, ProjectId = world.Project.ProjectId, MembershipId = member.MembershipId, Binding = binding, Workspace = fixture.DataDirectory,
            Turn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "e" + Guid.NewGuid().ToString("N"), StartedAt = DateTimeOffset.UtcNow }
        };
        route.Turn = await NextTurnAsync(route);
        await ReportAsync(route);
        return route;
    }

    private async Task<Route> ScopeAsync(Route group)
    {
        var proposal = await fixture.InvokeLegacyCommandAsync<ProposalView>(group.World.Lead.Client, group.ProjectId, CommandOperations.ProposalsCreate,
            new CreateProposalCommand { Title = "Fixed task turn", Description = "Fixed task scope", Acceptance = ["Done"], SuggestedExecutorAgentId = group.World.Developer.Agent.AgentId });
        var workspace = Path.Combine(fixture.DataDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        var confirmed = await Commands.DecideProposalAsync(group.ProjectId, new DecideProposalCommand
        { ProposalId = proposal.Data.ProposalId, ExpectedVersion = proposal.Data.Version, Decision = "confirm", WorkspacePath = workspace }, fixture.Options());
        var projectId = confirmed.Data.ConversationProjectId!.Value;
        var member = Assert.Single((await Queries.GetMembersAsync(projectId)).Members);
        var scope = new Route { World = group.World, ProjectId = projectId, MembershipId = member.MembershipId, Binding = member.Workspace!, Workspace = workspace,
            InstallationId = group.InstallationId, InstanceId = group.InstanceId, StartedAt = group.StartedAt, Counter = group.Counter, Turn = group.Turn };
        scope.Turn = await NextTurnAsync(scope);
        return scope;
    }

    private async Task<ReceiverActiveTurn> NextTurnAsync(Route route)
    {
        var message = await Commands.SendMessageAsync(route.ProjectId, new SendMessageCommand
        { Body = "Fixed active turn input", Mentions = [route.World.Developer.Agent.AgentId], ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var source = read.QueryNoTracking<EventRecord>().Single(item => item.EntityId == message.Data.MessageId && item.Type == "message.created");
        return new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = ReceiverKeys.ActionId(source.EventId), StartedAt = DateTimeOffset.UtcNow };
    }

    private RequestReceiverTurnStopCommand StopCommand(Route route) => new()
    { MembershipId = route.MembershipId, ExpectedConnectorId = route.World.Developer.Connector.ConnectorId, ExpectedReceiverInstanceId = route.InstanceId,
        ExpectedGeneration = route.Binding.Generation, ExpectedExecutionId = route.Turn.ExecutionId, ExpectedActionId = route.Turn.ActionId };
    private static ReceiverTurnStopReceipt Receipt(ReceiverTurnStopView view, string state, string? error = null) => new()
    { RequestId = view.RequestId, ExecutionId = view.ExecutionId, ActionId = view.ActionId, State = state, ErrorCode = error };
    private static ReceiverTurnControlSyncCommand SyncCommand(Route route, ReceiverTurnStopReceipt? receipt = null, bool idle = false) => new()
    { MembershipId = route.MembershipId, ReceiverInstanceId = route.InstanceId, Generation = route.Binding.Generation,
        ExecutionId = idle ? null : route.Turn.ExecutionId, ActionId = idle ? null : route.Turn.ActionId, Receipt = receipt };
    private Task<HttpResponseMessage> SyncRawAsync(Route route, ReceiverTurnControlSyncCommand command, HttpClient? client = null) =>
        (client ?? route.World.Developer.Client).PostAsync($"/api/v1/projects/{route.ProjectId}/receiver-turn-controls/sync",
            new StringContent(JsonSerializer.Serialize(command, HarnessJson.Options), Encoding.UTF8, "application/json"));
    private async Task<ReceiverTurnControlSyncResult> SyncAsync(Route route, ReceiverTurnStopReceipt? receipt = null, bool idle = false)
    {
        using var response = await SyncRawAsync(route, SyncCommand(route, receipt, idle));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("data").Deserialize<ReceiverTurnControlSyncResult>(HarnessJson.Options)!;
    }
    private Task<ReceiverStatusView> ReceiverAsync(Route route) => ReceiverCoreAsync(route);
    private async Task<ReceiverStatusView> ReceiverCoreAsync(Route route) =>
        (await Queries.GetMembersAsync(route.ProjectId)).Members.Single(member => member.MembershipId == route.MembershipId).Receiver!;
    private async Task ReportAsync(Route route, bool active = true, bool supported = true)
    { using var response = await ReportRawAsync(route, active, supported); Assert.Equal(HttpStatusCode.OK, response.StatusCode); }
    private Task<HttpResponseMessage> ReportRawAsync(Route route, bool active = true, bool supported = true, ReceiverActiveTurn? turn = null,
        string? activity = null, IReadOnlyList<Guid>? waitingIds = null, int queued = 0)
    {
        var seq = ++route.Counter.Seq;
        var report = new ReceiverReportCommand
        {
            MembershipId = route.MembershipId, InstallationId = route.InstallationId, ReceiverInstanceId = route.InstanceId,
            InstanceStartedAt = route.StartedAt, Seq = seq, TtlSeconds = 90,
            Receiver = new ReceiverIdentity { Implementation = "fixed-test-receiver", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = new Dictionary<string, ReceiverCapability>
            { [ReceiverCapabilityKeys.TurnControls] = supported ? new() { State = "supported" } : new() { State = "unsupported", Reason = "not_implemented" },
                [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" }, [ReceiverCapabilityKeys.TaskConversations] = new() { State = "supported" } },
            Session = "ready", Activity = activity ?? (active ? "responding" : "idle"), ActivitySince = route.StartedAt,
            WaitingInteractionIds = waitingIds ?? [],
            Queue = new ReceiverQueueCounts { Queued = queued, InFlight = active ? 1 : 0, WaitingUser = waitingIds?.Count ?? 0, Failed = 0, Unknown = 0 },
            ActiveTurn = active ? turn ?? route.Turn : null,
            Workspace = new ReceiverWorkspaceReport { Generation = route.Binding.Generation, RequestId = route.Binding.RequestId, State = "ready",
                ActualPath = route.Workspace, HostName = Environment.MachineName, PathKind = "windows" }
        };
        return fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(report, HarnessJson.Options), ReceiverKeys.Report(route.InstanceId, seq));
    }
    private Task<HttpResponseMessage> OutputAsync(Route route, string actionId)
    {
        var key = ReceiverKeys.Output(actionId, 1);
        return fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId, CommandOperations.MessagesSend,
            JsonSerializer.SerializeToElement(new SendMessageCommand { Body = "Fixed native output", MembershipId = route.MembershipId, ClientMessageId = key }, HarnessJson.Options), key);
    }
}
