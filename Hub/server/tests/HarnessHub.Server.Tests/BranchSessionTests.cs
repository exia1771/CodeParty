using System.Net;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>Branch sessions (docs/contracts/branch-sessions.md). Only fixed fake text is used.</summary>
public sealed partial class BranchSessionTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();

    [Fact]
    public async Task Switching_to_an_unopened_branch_hints_without_creating_a_session_and_drops_hidden_branches()
    {
        var route = await RouteAsync(branchSessions: true);
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.ReceiverNativePrewarm);
        var hidden = await CreateBranchAsync(route.ProjectId);
        var shown = await CreateBranchAsync(route.ProjectId);
        var principal = await fixture.GetService<IConnectorAuthenticator>()
            .AuthenticateAsync(route.World.Developer.Token, CancellationToken.None);
        var accessor = fixture.GetService<IPrincipalAccessor>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var events = fixture.GetService<IReceiverWorkspaceService>()
            .ReadAsync(route.InstanceId, false, true, timeout.Token).GetAsyncEnumerator(timeout.Token);
        using (accessor.Push(principal))
        {
            Assert.True(await events.MoveNextAsync());
            Assert.Single(Assert.IsType<ReceiverWorkspaceEvent.Intents>(events.Current).View.Workspaces);
        }

        await Admin.SetForegroundBranchesAsync(route.ProjectId, [hidden]);
        await Admin.SetForegroundBranchesAsync(route.ProjectId, [shown]);
        using (accessor.Push(principal))
        {
            Assert.True(await events.MoveNextAsync());
            Assert.Equal(new ReceiverWorkspaceEvent.NativePrewarm(route.ProjectId, route.MembershipId, shown), events.Current);
        }
        Assert.Empty(await RowsAsync(route));
        Assert.Single(await IntentsAsync(route));
    }

    [Fact]
    public async Task Permission_mode_requires_current_capable_receiver_and_matching_branch_receipt()
    {
        var route = await RouteAsync(branchSessions: true);
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.SessionPermissionModes);
        Assert.Equal(ReceiverPermissionModes.WorkspaceWrite, route.Binding.PermissionMode);
        Assert.Null(route.Binding.PermissionModeExplicit);
        var request = new RequestReceiverSessionCommand
        {
            BranchId = route.Binding.BranchId, MembershipId = route.MembershipId, ExpectedGeneration = route.Binding.Generation,
            ExpectedConnectorId = route.World.Developer.Connector.ConnectorId, ExpectedReceiverInstanceId = route.InstanceId,
            PermissionMode = ReceiverPermissionModes.FullAccess
        };
        var unsupported = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.RequestReceiverSessionAsync(route.ProjectId, request, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, unsupported.Code);

        route.PermissionModes = true;
        var other = await CreateBranchAsync(route.ProjectId);
        await SendAsync(route, "Fixed separate session input", other);
        var row = Assert.Single(await RowsAsync(route));
        await ReportAsync(route, true, [Element(row, other)]);
        request = request with { BranchId = other, ExpectedGeneration = row.SessionGeneration, ExpectedRequestId = row.SessionRequestId };
        var selected = (await Admin.RequestReceiverSessionAsync(route.ProjectId, request, fixture.Options())).Data;
        Assert.Equal(BranchSessionModes.Fresh, selected.SessionMode);
        Assert.Equal(ReceiverPermissionModes.FullAccess, selected.PermissionMode);
        Assert.True(selected.PermissionModeExplicit);
        Assert.Equal("pending", selected.State);
        Assert.Null(selected.Applied);
        var intents = await IntentsAsync(route);
        Assert.Equal(ReceiverPermissionModes.WorkspaceWrite, intents.Single(item => item.Workspace.BranchId == route.Binding.BranchId).Workspace.PermissionMode);
        Assert.Equal(ReceiverPermissionModes.FullAccess, intents.Single(item => item.Workspace.BranchId == other).Workspace.PermissionMode);
        row = Assert.Single(await RowsAsync(route));
        var ready = Element(row, other);
        using (var missing = await ReportRawAsync(route, true, [ready]))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, missing.StatusCode);
        await ReportAsync(route, true, [ready with { Workspace = ready.Workspace! with { PermissionMode = ReceiverPermissionModes.FullAccess } }]);
        Assert.Equal(ReceiverPermissionModes.FullAccess, (await IntentsAsync(route)).Single(item => item.Workspace.BranchId == other).Workspace.Applied?.PermissionMode);

        var downgraded = (await Admin.RequestReceiverSessionAsync(route.ProjectId, request with
        {
            ExpectedGeneration = selected.Generation, ExpectedRequestId = selected.RequestId, PermissionMode = ReceiverPermissionModes.WorkspaceWrite
        }, fixture.Options())).Data;
        Assert.Equal("pending", downgraded.State);
        ready = Element(Assert.Single(await RowsAsync(route)), other);
        using var staleMode = await ReportRawAsync(route, true, [ready with
        {
            Workspace = ready.Workspace! with { PermissionMode = ReceiverPermissionModes.FullAccess }
        }]);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, staleMode.StatusCode);
    }

    [Fact]
    public async Task Side_question_and_follow_up_keep_their_own_deliveries_and_outputs_during_a_main_turn()
    {
        var route = await RouteAsync(branchSessions: true);
        var project = route.ProjectId;
        var view = await Queries.GetConversationBranchesAsync(project);
        var main = view.ActiveBranchId;
        var generation = await BaseGenerationAsync(route);
        var source = await SendAsync(route, "Synthetic source excerpt plus unselected text", main);
        var turn = new ReceiverActiveTurn
        {
            ExecutionId = Guid.NewGuid(), StartedAt = fixture.Clock.UtcNow,
            ActionId = ReceiverKeys.ActionId(await EventIdAsync(project, source))
        };
        using (var report = await ReportRawAsync(route, true, baseTurn: turn))
            Assert.Equal(HttpStatusCode.OK, report.StatusCode);

        Assert.Empty(await RowsAsync(route));
        var started = (await Commands.SendMessageAsync(project, new SendMessageCommand
        {
            ClientMessageId = Guid.NewGuid().ToString("N"),
            Body = "> Synthetic source excerpt\n\nFirst question",
            SideQuestion = new StartSideQuestionInput
            {
                SourceBranchId = main,
                SourceMessageId = source,
                RecipientAgentId = route.World.Developer.Agent.AgentId
            }
        }, fixture.Options())).Data;
        var side = started.BranchId!.Value;
        var question = started.MessageId;
        var row = Assert.Single(await RowsAsync(route));
        using (var ready = await ReportRawAsync(route, true, [Element(row, side)], baseTurn: turn))
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);

        async Task<Guid> Answer(Guid trigger)
        {
            var evt = await EventIdAsync(project, trigger);
            using var result = await fixture.PostCommandRawAsync(route.World.Developer.Client, project, CommandOperations.MessagesSend,
                JsonSerializer.SerializeToElement(new SendMessageCommand
                {
                    ClientMessageId = Guid.NewGuid().ToString("N"), MembershipId = route.MembershipId, Body = "Synthetic answer"
                }, HarnessJson.Options), $"act:e{evt:N}:1");
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            using var json = JsonDocument.Parse(await result.Content.ReadAsStringAsync());
            return json.RootElement.GetProperty("data").GetProperty("message_id").GetGuid();
        }
        var answer = await Answer(question);
        var followUp = await SendAsync(route, "Follow-up", side);
        var second = await Answer(followUp);
        var mainAnswer = await Answer(source);
        Assert.Equal(side, await InboxBranchAsync(route, question));
        Assert.Equal(side, await InboxBranchAsync(route, followUp));
        Assert.Equal(main, await InboxBranchAsync(route, source));
        Assert.Equal(generation, await BaseGenerationAsync(route));
        Assert.Equal(row.SessionGeneration, Assert.Single(await RowsAsync(route)).SessionGeneration);
        Assert.Equal(main, (await Queries.GetConversationBranchesAsync(project)).ActiveBranchId);
        var sideMessages = (await Queries.GetBranchMessagesAsync(project, side, null, null)).Items;
        Assert.True(sideMessages.Select(message => message.MessageId).ToHashSet().SetEquals([question, answer, followUp, second]));
        var mainMessages = (await Queries.GetBranchMessagesAsync(project, main, null, null)).Items;
        Assert.True(mainMessages.Select(message => message.MessageId).ToHashSet().SetEquals([source, mainAnswer]));
    }

    [Fact]
    public async Task Sending_into_another_branch_opens_that_branch_session_and_routes_the_delivery_there()
    {
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.BranchSessions);
        var route = await RouteAsync(branchSessions: true);
        var primary = (await Queries.GetConversationBranchesAsync(route.ProjectId)).ActiveBranchId;
        var other = await CreateBranchAsync(route.ProjectId);
        var baseGeneration = await BaseGenerationAsync(route);

        var first = await SendAsync(route, "Fixed message in branch two", other);
        Assert.Equal(other, (await Queries.GetMessageAsync(route.ProjectId, first)).BranchId);
        var session = Assert.Single(await RowsAsync(route));
        Assert.Equal(other, session.BranchId);
        Assert.True(session.IsOpen);
        Assert.Equal(1, session.SessionGeneration);
        Assert.Equal(BranchSessionModes.Fresh, session.SessionMode);
        Assert.True(session.HistoryAfterEventSeq < await EventSeqAsync(route.ProjectId, first));
        Assert.Equal(other, await InboxBranchAsync(route, first));
        // The base session (primary branch) is untouched and the primary branch does not move.
        Assert.Equal(baseGeneration, await BaseGenerationAsync(route));
        Assert.Equal(primary, (await Queries.GetConversationBranchesAsync(route.ProjectId)).ActiveBranchId);

        // A second message in an open branch session only records activity.
        await SendAsync(route, "Fixed second message", other);
        Assert.Equal(1, Assert.Single(await RowsAsync(route)).SessionGeneration);

        // The primary branch keeps using the base session.
        var main = await SendAsync(route, "Fixed primary message", null);
        Assert.Equal(primary, (await Queries.GetMessageAsync(route.ProjectId, main)).BranchId);
        Assert.Equal(primary, await InboxBranchAsync(route, main));
        Assert.Single(await RowsAsync(route));
        Assert.Equal(baseGeneration, await BaseGenerationAsync(route));
    }

    [Fact]
    public async Task Empty_branch_can_choose_its_workspace_in_a_group_with_history()
    {
        var route = await RouteAsync(branchSessions: true);
        await SendAsync(route, "Fixed existing conversation", null);
        var other = await CreateBranchAsync(route.ProjectId);
        var branches = await Queries.GetConversationBranchesAsync(route.ProjectId);
        var original = branches.Branches.Single(item => item.BranchId == branches.ActiveBranchId);
        var empty = branches.Branches.Single(item => item.BranchId == other);
        Assert.True(original.WorkspaceFolderLocked);
        Assert.False(empty.WorkspaceFolderLocked);

        const string path = "/fixed/branch-workspace";
        var update = new UpdateConversationBranchSettingsCommand { ExpectedVersion = empty.Version, WorkspacePath = path };
        var options = fixture.Options();
        var saved = await Admin.UpdateConversationBranchSettingsAsync(route.ProjectId, other, update, options);
        Assert.Equal(path, saved.Data.WorkspacePath);
        Assert.Equal(saved.CommandId, (await Admin.UpdateConversationBranchSettingsAsync(route.ProjectId, other, update, options)).CommandId);
        Assert.Empty(await RowsAsync(route));

        await SendAsync(route, "Fixed first message in the new directory", other);
        var intents = await IntentsAsync(route);
        Assert.Equal(path, intents.Single(item => item.Workspace.BranchId == other).Workspace.RequestedPath);
        Assert.Equal(route.Binding.RequestedPath, intents.Single(item => item.Workspace.BranchId == original.BranchId).Workspace.RequestedPath);

        var current = (await Queries.GetConversationBranchesAsync(route.ProjectId)).Branches.Single(item => item.BranchId == other);
        Assert.True(current.WorkspaceFolderLocked);
        await ErrorAsync(BusinessErrorCodes.FolderLocked, () => Admin.UpdateConversationBranchSettingsAsync(route.ProjectId, other,
            update with { ExpectedVersion = current.Version, WorkspacePath = "/fixed/another" }, fixture.Options()));
        var cleared = (await Admin.ClearConversationBranchHistoryAsync(route.ProjectId, other, fixture.Options())).Data;
        Assert.Equal(0, cleared.MessageCount);
        Assert.True(cleared.WorkspaceFolderLocked);
        await ErrorAsync(BusinessErrorCodes.FolderLocked, () => Admin.UpdateConversationBranchSettingsAsync(route.ProjectId, other,
            update with { ExpectedVersion = cleared.Version, WorkspacePath = "" }, fixture.Options()));
    }

    [Fact]
    public async Task A_legacy_receiver_restores_the_inherited_workspace_when_switching_away()
    {
        var route = await RouteAsync(branchSessions: false);
        var other = await CreateBranchAsync(route.ProjectId);
        var branches = await Queries.GetConversationBranchesAsync(route.ProjectId);
        var empty = branches.Branches.Single(item => item.BranchId == other);
        const string path = "/fixed/branch-workspace";
        await Admin.UpdateConversationBranchSettingsAsync(route.ProjectId, other, new UpdateConversationBranchSettingsCommand
        { ExpectedVersion = empty.Version, WorkspacePath = path }, fixture.Options());

        var switched = (await Admin.SwitchConversationBranchAsync(route.ProjectId, new SwitchConversationBranchCommand
        { BranchId = other, ExpectedActiveBranchId = branches.ActiveBranchId, ExpectedBranchRevision = branches.BranchRevision }, fixture.Options())).Data;
        route.Binding = Assert.Single(await IntentsAsync(route)).Workspace;
        Assert.Equal(path, route.Binding.RequestedPath);
        await ReportAsync(route, branchSessions: false);

        await Admin.SwitchConversationBranchAsync(route.ProjectId, new SwitchConversationBranchCommand
        { BranchId = branches.ActiveBranchId, ExpectedActiveBranchId = switched.ActiveBranchId, ExpectedBranchRevision = switched.BranchRevision }, fixture.Options());
        Assert.Equal(route.World.Project.Repository, Assert.Single(await IntentsAsync(route)).Workspace.RequestedPath);
    }

    [Fact]
    public async Task A_receiver_without_branch_sessions_only_gets_its_base_branch()
    {
        var route = await RouteAsync(branchSessions: false);
        var other = await CreateBranchAsync(route.ProjectId);

        var elsewhere = await SendAsync(route, "Fixed message the old receiver must not get", other);
        Assert.Equal(other, (await Queries.GetMessageAsync(route.ProjectId, elsewhere)).BranchId);
        Assert.Null(await InboxBranchAsync(route, elsewhere, require: false));
        Assert.Empty(await RowsAsync(route));

        var main = await SendAsync(route, "Fixed primary message", null);
        Assert.NotNull(await InboxBranchAsync(route, main, require: false));
    }

    [Fact]
    public async Task Branch_targets_reject_stale_expectations_cross_branch_replies_and_self_references()
    {
        var route = await RouteAsync(branchSessions: true);
        var primary = (await Queries.GetConversationBranchesAsync(route.ProjectId)).ActiveBranchId;
        var other = await CreateBranchAsync(route.ProjectId);
        var root = await SendAsync(route, "Fixed root in primary", null);

        await ErrorAsync(BusinessErrorCodes.BranchConflict, () => Commands.SendMessageAsync(route.ProjectId,
            Message("Fixed stale", other) with { ExpectedBranchId = primary }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.BranchConflict, () => Commands.SendMessageAsync(route.ProjectId,
            Message("Fixed cross reply", other) with { ParentMessageId = root }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.ValidationError, () => Commands.SendMessageAsync(route.ProjectId,
            Message("Fixed self reference", other) with { ContextBranchIds = [other] }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.NotFound, () => Commands.SendMessageAsync(route.ProjectId,
            Message("Fixed unknown branch", Guid.NewGuid()), fixture.Options()));

        // Same-branch replies and references to other branches are fine.
        var reply = await Commands.SendMessageAsync(route.ProjectId, Message("Fixed reply", null) with { ParentMessageId = root }, fixture.Options());
        Assert.Equal(primary, (await Queries.GetMessageAsync(route.ProjectId, reply.Data.MessageId)).BranchId);
        var referenced = await Commands.SendMessageAsync(route.ProjectId, Message("Fixed reference", other) with { ContextBranchIds = [primary] }, fixture.Options());
        Assert.Equal(other, (await Queries.GetMessageAsync(route.ProjectId, referenced.Data.MessageId)).BranchId);
    }

    [Fact]
    public async Task Intents_reports_context_and_harness_output_follow_each_branch_session()
    {
        var route = await RouteAsync(branchSessions: true);
        var other = await CreateBranchAsync(route.ProjectId);
        var trigger = await SendAsync(route, "Fixed message in branch two", other);
        var row = Assert.Single(await RowsAsync(route));

        // The receiver's inbox item names the branch session it belongs to.
        using (var inbox = await fixture.GetJsonAsync(route.World.Developer.Client, $"/api/v1/projects/{route.ProjectId}/inbox"))
        {
            var item = inbox.RootElement.GetProperty("data").GetProperty("items").EnumerateArray()
                .Single(entry => entry.GetProperty("entity_id").GetGuid() == trigger);
            Assert.Equal(other, item.GetProperty("branch_id").GetGuid());
        }

        // Intents: the base session and the branch session are separate items of the same project.
        var intents = await IntentsAsync(route);
        Assert.Equal(2, intents.Count(item => item.ProjectId == route.ProjectId));
        var branchIntent = intents.Single(item => item.Workspace.BranchId == other);
        Assert.Equal(1, branchIntent.Workspace.Generation);
        Assert.Equal(BranchSessionModes.Fresh, branchIntent.Workspace.SessionMode);
        Assert.Equal("pending", branchIntent.Workspace.State);

        // The branch session's receipt arrives inside the route's report.
        await ReportAsync(route, true, [Element(row, other)]);
        branchIntent = (await IntentsAsync(route)).Single(item => item.Workspace.BranchId == other);
        Assert.Equal("ready", branchIntent.Workspace.State);
        Assert.Equal(BranchNativeHistories.New, branchIntent.Workspace.Applied!.NativeHistory);

        // Its participation context is that branch, with its own generation in the version.
        ParticipationContextView context;
        using (var loaded = await ContextRawAsync(route, other))
        {
            Assert.Equal(HttpStatusCode.OK, loaded.StatusCode);
            using var json = JsonDocument.Parse(await loaded.Content.ReadAsStringAsync());
            context = json.RootElement.GetProperty("data").Deserialize<ParticipationContextView>(HarnessJson.Options)!;
        }
        Assert.Equal(other, context.Branch!.BranchId);
        Assert.Equal(1, context.Workspace!.Generation);
        Assert.Contains(";bs:", context.ContextVersion, StringComparison.Ordinal);

        // A harness output to that event lands in the same branch.
        var source = await EventIdAsync(route.ProjectId, trigger);
        using (var output = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId, CommandOperations.MessagesSend,
                   JsonSerializer.SerializeToElement(new SendMessageCommand { Body = "Fixed reply from the branch session", ClientMessageId = "fixed-branch-reply", MembershipId = route.MembershipId },
                       HarnessJson.Options), $"act:e{source:N}:1"))
        {
            var body = await output.Content.ReadAsStringAsync();
            Assert.True(output.StatusCode == HttpStatusCode.OK, body);
            using var json = JsonDocument.Parse(body);
            var reply = json.RootElement.GetProperty("data").GetProperty("message_id").GetGuid();
            Assert.Equal(other, (await Queries.GetMessageAsync(route.ProjectId, reply)).BranchId);
        }

        // A stale element is ignored; naming the base branch is malformed.
        await ReportAsync(route, true, [Element(row, other) with { Generation = 7 }]);
        var primary = (await Queries.GetConversationBranchesAsync(route.ProjectId)).ActiveBranchId;
        using (var malformed = await ReportRawAsync(route, true, [Element(row, other) with { BranchId = primary }]))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, malformed.StatusCode);

        // A report without the capability closes the branch sessions; their context is gone.
        await ReportAsync(route, false);
        var closed = Assert.Single(await RowsAsync(route));
        Assert.False(closed.IsOpen);
        Assert.Equal(RouteSessionCloseReasons.CapabilityLost, closed.SessionCloseReason);
        Assert.DoesNotContain(await IntentsAsync(route), item => item.Workspace.BranchId == other);
        using (var stale = await ContextRawAsync(route, other))
        {
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            using var json = JsonDocument.Parse(await stale.Content.ReadAsStringAsync());
            Assert.Equal(BusinessErrorCodes.ParticipationStale, json.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
    }

    private static Task<HttpResponseMessage> ContextRawAsync(Route route, Guid branch) =>
        route.World.Developer.Client.GetAsync(
            $"/api/v1/projects/{route.ProjectId}/participation/context?membership_id={route.MembershipId:D}&branch_id={branch:D}");

    [Fact]
    public async Task Work_sync_and_turn_stops_are_scoped_to_their_branch_session()
    {
        var route = await RouteAsync(branchSessions: true);
        var other = await CreateBranchAsync(route.ProjectId);
        var trigger = await SendAsync(route, "Fixed message in branch two", other);
        var row = Assert.Single(await RowsAsync(route));
        await ReportAsync(route, true, [Element(row, other)]);

        // Work sync with branch_id lands in that branch; a wrong generation is stale.
        var work = new ReceiverWorkSyncCommand
        {
            MembershipId = route.MembershipId, ReceiverInstanceId = route.InstanceId, Generation = row.SessionGeneration, SessionKey = "branch-two",
            Revision = 1, BranchId = other,
            Snapshot = new ReceiverWorkSnapshot { UpdatedAt = DateTimeOffset.UtcNow, Files = [], Steps = [],
                Plan = [new ReceiverWorkPlanEntry { Id = "0", Text = "Fixed plan in branch two", Status = ReceiverWorkPlanStatuses.InProgress }] }
        };
        using (var synced = await PostJsonAsync(route, $"/api/v1/projects/{route.ProjectId}/receiver-work/sync", work))
            Assert.Equal(HttpStatusCode.OK, synced.StatusCode);
        Assert.Equal("branch-two", Assert.Single((await Admin.GetBranchReceiverWorkAsync(route.ProjectId, other)).Items).SessionKey);
        Assert.Empty((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items);
        Assert.Equal("Fixed plan in branch two", Assert.Single((await Admin.GetSessionTasksAsync(route.ProjectId, other)).Items).Title);
        using (var stale = await PostJsonAsync(route, $"/api/v1/projects/{route.ProjectId}/receiver-work/sync", work with { Generation = 5, Revision = 2 }))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        // A running turn in the branch session can be stopped from the desktop, and only that session sees the request.
        var action = ReceiverKeys.ActionId(await EventIdAsync(route.ProjectId, trigger));
        var turn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = action,
            StartedAt = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) };
        await ReportAsync(route, true, [Element(row, other) with
        {
            Activity = "responding", ActiveTurn = turn,
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 1, WaitingUser = 0, Failed = 0, Unknown = 0 },
            Runtime = new ReceiverRuntime
            {
                ObservedAt = turn.StartedAt,
                Context = new ReceiverRuntimeContext
                {
                    UsedTokens = new() { Value = 400, Quality = MetricQuality.Reported, Source = "fixed.test" },
                    WindowTokens = new() { Value = 1000, Quality = MetricQuality.Reported, Source = "fixed.test" },
                    Basis = ContextBasis.ExactWindow
                }
            }
        }]);
        var stop = (await Admin.RequestReceiverTurnStopAsync(route.ProjectId, new RequestReceiverTurnStopCommand
        {
            MembershipId = route.MembershipId, ExpectedConnectorId = route.World.Developer.Connector.ConnectorId,
            ExpectedReceiverInstanceId = route.InstanceId, ExpectedGeneration = row.SessionGeneration,
            ExpectedExecutionId = turn.ExecutionId, ExpectedActionId = action, BranchId = other
        }, fixture.Options())).Data;
        Assert.Equal(other, stop.BranchId);
        Assert.Equal("requested", stop.State);
        Assert.Equal(stop.RequestId, (await TurnSyncAsync(route, row.SessionGeneration, other))?.RequestId);
        Assert.Null(await TurnSyncAsync(route, route.Binding.Generation, null));
        var snapshot = Assert.Single((await Admin.GetChatActivitySnapshotsAsync(route.ProjectId, other,
            new() { IncludeContext = true })).Items);
        Assert.Equal(trigger, snapshot.Attribution.AnchorMessageId);
        Assert.Equal(turn, snapshot.LastExecution);
        Assert.Null(snapshot.LastOutcome);
        Assert.Equal(400, snapshot.Context?.UsedTokens.Value);
        Assert.Empty((await Admin.GetChatActivitySnapshotsAsync(route.ProjectId, route.Binding.BranchId!.Value, new())).Items);
        // Closing the branch session because the Receiver lost its capability must
        // neither erase an observed action nor falsely mark the stop as completed.
        await ReportAsync(route, false);
        var historical = Assert.Single((await Admin.GetChatActivitySnapshotsAsync(route.ProjectId, other,
            new() { IncludeContext = true })).Items);
        Assert.Equal(snapshot.Sequence, historical.Sequence);
        Assert.Equal(turn, historical.LastExecution);
        Assert.Null(historical.LastOutcome);
        Assert.Equal(snapshot.Context, historical.Context);
    }

    [Fact]
    public async Task Background_sessions_expire_cards_then_close_when_idle_and_reopen_on_the_next_message()
    {
        var route = await RouteAsync(branchSessions: true);
        var other = await CreateBranchAsync(route.ProjectId);
        var trigger = await SendAsync(route, "Fixed message in branch two", other);
        var row = Assert.Single(await RowsAsync(route));
        await ReportAsync(route, true, [Element(row, other)]);

        // A harness question in that branch session.
        var source = await EventIdAsync(route.ProjectId, trigger);
        using (var created = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId, CommandOperations.InteractionsCreate,
                   JsonSerializer.SerializeToElement(new CreateInteractionCommand { Kind = InteractionKinds.Text, Title = "Fixed question", NativeRef = "native-q", ExpiresInSeconds = 7200, MembershipId = route.MembershipId },
                       HarnessJson.Options), $"act:e{source:N}:1"))
        {
            var body = await created.Content.ReadAsStringAsync();
            Assert.True(created.StatusCode == HttpStatusCode.OK, body);
        }
        var card = Assert.Single(await PendingCardsAsync(route.ProjectId));
        Assert.Equal(other, (await Queries.GetMessageAsync(route.ProjectId, card.MessageId)).BranchId);

        try
        {
            // Foreground: nothing expires or closes.
            await Admin.SetForegroundBranchesAsync(route.ProjectId, [other]);
            fixture.Clock.Offset = TimeSpan.FromMinutes(40);
            await Admin.SweepBranchSessionsAsync();
            Assert.Single(await PendingCardsAsync(route.ProjectId));
            Assert.True(Assert.Single(await RowsAsync(route)).IsOpen);
            var listed = (await Admin.GetBranchSessionsAsync(route.ProjectId)).Items.Single(item => item.BranchId == other);
            Assert.True(listed.Foreground);
            Assert.Null(listed.IdleDeadlineAt);

            // Background: the card expires after 10 minutes, then the idle timer restarts from the auto-rejection.
            await Admin.SetForegroundBranchesAsync(route.ProjectId, []);
            fixture.Clock.Offset = TimeSpan.FromMinutes(49);
            Assert.Equal(0, (await Admin.SweepBranchSessionsAsync()).ExpiredInteractions);
            fixture.Clock.Offset = TimeSpan.FromMinutes(51);
            var expired = await Admin.SweepBranchSessionsAsync();
            Assert.True(expired.ExpiredInteractions >= 1 || (await PendingCardsAsync(route.ProjectId)).Count == 0);
            Assert.Empty(await PendingCardsAsync(route.ProjectId));
            Assert.True(Assert.Single(await RowsAsync(route)).IsOpen);
            // Advancing the synthetic clock also expires the 90-second lease.
            // Idle decisions require a fresh report from its live receiver.
            await ReportAsync(route, true, [Element(row, other)]);
            Assert.NotNull((await Admin.GetBranchSessionsAsync(route.ProjectId)).Items.Single(item => item.BranchId == other).IdleDeadlineAt);

            // Idle for less than the threshold stays open; past it, the session closes and leaves the intents.
            fixture.Clock.Offset = TimeSpan.FromMinutes(80);
            await ReportAsync(route, true, [Element(row, other)]);
            await Admin.SweepBranchSessionsAsync();
            Assert.True(Assert.Single(await RowsAsync(route)).IsOpen);
            fixture.Clock.Offset = TimeSpan.FromMinutes(82);
            await ReportAsync(route, true, [Element(row, other)]);
            await Admin.SweepBranchSessionsAsync();
            var closed = Assert.Single(await RowsAsync(route));
            Assert.False(closed.IsOpen);
            Assert.Equal(RouteSessionCloseReasons.Idle, closed.SessionCloseReason);
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
        // With the real clock again (the 90-second receiver lease is still held), the closed session is out of the intents.
        Assert.DoesNotContain(await IntentsAsync(route), item => item.Workspace.BranchId == other);

        // The next message reopens it, resuming the native session.
        await SendAsync(route, "Fixed message after idle close", other);
        var reopened = Assert.Single(await RowsAsync(route));
        Assert.True(reopened.IsOpen);
        Assert.Equal(2, reopened.SessionGeneration);
        Assert.Equal(BranchSessionModes.Resume, reopened.SessionMode);
    }

    [Fact]
    public async Task Idle_threshold_is_a_validated_group_setting_and_a_restart_closes_capable_sessions()
    {
        var route = await RouteAsync(branchSessions: true);
        var other = await CreateBranchAsync(route.ProjectId);
        await SendAsync(route, "Fixed message in branch two", other);

        await ErrorAsync(BusinessErrorCodes.ValidationError, async () => await Admin.UpdateProjectAsync(route.ProjectId,
            new UpdateProjectCommand { ExpectedVersion = await ProjectVersionAsync(route.ProjectId), IdleCloseMinutes = 4 }, fixture.Options()));
        await Admin.UpdateProjectAsync(route.ProjectId,
            new UpdateProjectCommand { ExpectedVersion = await ProjectVersionAsync(route.ProjectId), IdleCloseMinutes = 10 }, fixture.Options());
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
            Assert.Equal(10, read.QueryNoTracking<Project>().Single(item => item.Id == route.ProjectId).IdleCloseMinutes);

        var direct = (await Admin.OpenDirectConversationAsync(route.World.Developer.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = route.World.Developer.Connector.ConnectorId }, fixture.Options())).Data;
        await ErrorAsync(BusinessErrorCodes.InvalidTransition, () => Admin.UpdateProjectAsync(direct.ProjectId,
            new UpdateProjectCommand { ExpectedVersion = direct.Version, IdleCloseMinutes = 10 }, fixture.Options()));

        Assert.True((await Admin.CloseBranchSessionsForRestartAsync()).ClosedSessions >= 1);
        var row = Assert.Single(await RowsAsync(route));
        Assert.False(row.IsOpen);
        Assert.Equal(RouteSessionCloseReasons.HubRestart, row.SessionCloseReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Work_sync_replaces_the_old_generation_after_a_branch_resumes_on_hub_restart(bool unplanned)
    {
        var route = await RouteAsync(branchSessions: true);
        var branch = await CreateBranchAsync(route.ProjectId);
        await SendAsync(route, "Fixed first input", branch);
        var original = Assert.Single(await RowsAsync(route));
        await ReportAsync(route, true, [Element(original, branch)]);
        var path = $"/api/v1/projects/{route.ProjectId}/receiver-work/sync";
        var work = new ReceiverWorkSyncCommand
        {
            BranchId = branch, MembershipId = route.MembershipId, ReceiverInstanceId = route.InstanceId,
            Generation = original.SessionGeneration, SessionKey = "fixed-resumed-native-session", Revision = 9,
            Snapshot = new ReceiverWorkSnapshot { UpdatedAt = fixture.Clock.UtcNow, Files = [], Steps = [], Plan = [] }
        };
        using (var initial = await PostJsonAsync(route, path, work)) Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
        Assert.True(Assert.Single((await Admin.GetBranchReceiverWorkAsync(route.ProjectId, branch)).Items).Current);

        await Admin.CloseBranchSessionsForRestartAsync();
        await SendAsync(route, "Fixed restart input", branch);
        var resumed = Assert.Single(await RowsAsync(route));
        Assert.Equal(original.SessionGeneration + 1, resumed.SessionGeneration);
        Assert.Equal(BranchSessionModes.Resume, resumed.SessionMode);
        Assert.False(Assert.Single((await Admin.GetBranchReceiverWorkAsync(route.ProjectId, branch)).Items).Current);
        var element = Element(resumed, branch);
        await ReportAsync(route, true, [element with
        {
            Workspace = element.Workspace! with { NativeHistory = BranchNativeHistories.Resumed }
        }]);

        using (var stale = await PostJsonAsync(route, path, work)) Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var resumedSnapshot = unplanned ? work.Snapshot with
        {
            UnplannedActivity = new ReceiverWorkActivity
            {
                Items = [new ReceiverWorkItem { Id = "fixed-command", Kind = ReceiverWorkItemKinds.Command,
                    Status = ReceiverWorkItemStatuses.Completed, StartedAt = fixture.Clock.UtcNow, Command = "echo fixed" }]
            }
        } : work.Snapshot with
        {
            Plan = [new ReceiverWorkPlanEntry { Id = "fixed-resumed-step", Text = "Fixed resumed plan", Status = ReceiverWorkPlanStatuses.InProgress }]
        };
        using (var current = await PostJsonAsync(route, path, work with
        {
            Generation = resumed.SessionGeneration, Revision = 1, Snapshot = resumedSnapshot
        })) Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        var shown = Assert.Single((await Admin.GetBranchReceiverWorkAsync(route.ProjectId, branch)).Items);
        Assert.True(shown.Current);
        Assert.Equal(1, shown.Revision);
        if (unplanned)
        {
            Assert.Empty(shown.Snapshot.Plan);
            Assert.Empty(shown.Snapshot.Steps);
            var activity = Assert.IsType<ReceiverWorkActivity>(shown.Snapshot.UnplannedActivity);
            Assert.Equal("echo fixed", Assert.Single(activity.Items).Command);
            Assert.Empty((await Admin.GetSessionTasksAsync(route.ProjectId, branch)).Items);
        }
        else
        {
            Assert.Equal("Fixed resumed plan", Assert.Single(shown.Snapshot.Plan).Text);
            Assert.Null(shown.Snapshot.UnplannedActivity);
        }
        Assert.Empty((await Admin.GetReceiverWorkAsync(route.ProjectId)).Items);
    }

    // ---------- helpers ----------

    [Fact]
    public async Task Aggregate_reports_accept_more_than_200_independent_sessions_and_missing_entries_become_unknown()
    {
        var route = await RouteAsync(branchSessions: true);
        var rows = new List<BranchSession>();
        // The report protocol has no extra row limit. Seed beyond the separate
        // legacy branch-creation limit to exercise it without 201 HTTP writes.
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            for (var index = 0; index < 201; index++)
            {
                var branchId = Guid.NewGuid();
                write.Add(ConversationBranch.Create(branchId, route.ProjectId, index + 2, "Fixed branch", "test-admin", fixture.Clock.UtcNow));
                var row = BranchSession.Create(route.ProjectId, route.World.Developer.Agent.AgentId, route.MembershipId,
                    branchId, route.World.Developer.Connector.ConnectorId, fixture.Clock.UtcNow);
                row.RequestSession(Guid.NewGuid(), fixture.DataDirectory, 0, branchId);
                write.Add(row);
                rows.Add(row);
            }
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        var elements = rows.Select(row => Element(row, row.BranchId)).ToArray();
        await ReportAsync(route, true, elements);
        Assert.Equal(202, (await IntentsAsync(route)).Count(item => item.ProjectId == route.ProjectId));
        Assert.Equal(201, (await RowsAsync(route)).Count(row => row.ReportJson is not null && row.WorkspaceReceiptJson is not null));
        Assert.Equal(202, (await Admin.GetBranchSessionsAsync(route.ProjectId)).Items.Count(item => item.MembershipId == route.MembershipId));

        // A stale entry is ignored and an omitted entry is unknown, even though
        // their old receipts/history remain available for later native resume.
        await ReportAsync(route, true, [elements[0] with { Generation = 99 }]);
        Assert.All(await RowsAsync(route), row => Assert.Null(row.ReportJson));
        Assert.All(await RowsAsync(route), row => Assert.NotNull(row.WorkspaceReceiptJson));
        await ReportAsync(route, true, elements);
        await ReportAsync(route, true);
        Assert.All(await RowsAsync(route), row => Assert.Null(row.ReportJson));
    }

    [Fact]
    public async Task Closed_base_without_a_receipt_does_not_block_other_reports_but_closed_channels_stay_fenced()
    {
        var route = await RouteAsync(branchSessions: true);
        route.Binding = (await Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId }, fixture.Options())).Data;
        using (var openWithoutReceipt = await ReportRawAsync(route, true, omitWorkspace: true))
            Assert.Equal(HttpStatusCode.Conflict, openWithoutReceipt.StatusCode);
        var baseTrigger = await SendAsync(route, "Fixed pending base input", route.Binding.BranchId);
        await Admin.CloseBranchSessionsForRestartAsync();
        var other = await CreateBranchAsync(route.ProjectId);
        await SendAsync(route, "Fixed other input after restart", other);
        var row = Assert.Single(await RowsAsync(route));
        using (var accepted = await ReportRawAsync(route, true, [Element(row, other)], omitWorkspace: true))
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal("ready", (await IntentsAsync(route)).Single(item => item.Workspace.BranchId == other).Workspace.State);
        var baseView = (await Admin.GetBranchSessionsAsync(route.ProjectId)).Items.Single(item => item.MembershipId == route.MembershipId && item.IsBase);
        Assert.Equal("closed", baseView.State);
        Assert.Null(baseView.Workspace.Applied);

        using (var staleReceipt = await ReportRawAsync(route, true, [Element(row, other)], staleWorkspace: true))
            Assert.Equal(HttpStatusCode.Conflict, staleReceipt.StatusCode);
        using (var work = await PostJsonAsync(route, $"/api/v1/projects/{route.ProjectId}/receiver-work/sync", new ReceiverWorkSyncCommand
        {
            MembershipId = route.MembershipId, ReceiverInstanceId = route.InstanceId, Generation = route.Binding.Generation,
            SessionKey = "closed-base", Revision = 1,
            Snapshot = new ReceiverWorkSnapshot { UpdatedAt = fixture.Clock.UtcNow, Files = [], Steps = [], Plan = [] }
        })) Assert.Equal(HttpStatusCode.Conflict, work.StatusCode);
        using (var controls = await PostJsonAsync(route, $"/api/v1/projects/{route.ProjectId}/receiver-turn-controls/sync", new ReceiverTurnControlSyncCommand
        { MembershipId = route.MembershipId, ReceiverInstanceId = route.InstanceId, Generation = route.Binding.Generation }))
            Assert.Equal(HttpStatusCode.Conflict, controls.StatusCode);
        var source = await EventIdAsync(route.ProjectId, baseTrigger);
        using var output = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId, CommandOperations.MessagesSend,
            JsonSerializer.SerializeToElement(new SendMessageCommand { Body = "Fixed late base output", ClientMessageId = "fixed-late-base", MembershipId = route.MembershipId }, HarnessJson.Options),
            $"act:e{source:N}:1");
        Assert.Equal(HttpStatusCode.Conflict, output.StatusCode);
    }

    [Fact]
    public async Task Primary_switch_keeps_capable_base_and_extra_sessions_while_legacy_routes_follow()
    {
        var route = await RouteAsync(branchSessions: true);
        var before = await Queries.GetConversationBranchesAsync(route.ProjectId);
        var other = await CreateBranchAsync(route.ProjectId);
        await SendAsync(route, "Fixed independent input", other);
        var row = Assert.Single(await RowsAsync(route));
        await ReportAsync(route, true, [Element(row, other)]);
        var oldBase = route.Binding;
        await Admin.InviteProjectMembersAsync(route.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = route.World.Lead.Agent.AgentId, ConnectorId = route.World.Lead.Connector.ConnectorId }] }, fixture.Options());
        var legacyBefore = (await Queries.GetMembersAsync(route.ProjectId)).Members.Single(item => item.AgentId == route.World.Lead.Agent.AgentId).Workspace;
        var current = await Queries.GetConversationBranchesAsync(route.ProjectId);
        await Admin.SwitchConversationBranchAsync(route.ProjectId, new SwitchConversationBranchCommand
        { BranchId = other, ExpectedBranchRevision = current.BranchRevision, ExpectedActiveBranchId = current.ActiveBranchId }, fixture.Options());
        var intents = (await IntentsAsync(route)).Where(item => item.ProjectId == route.ProjectId).ToArray();
        Assert.Equal(2, intents.Length);
        Assert.Equal(2, intents.Select(item => (item.ProjectId, item.MembershipId, item.Workspace.BranchId)).Distinct().Count());
        var baseIntent = intents.Single(item => item.Workspace.BranchId == before.ActiveBranchId).Workspace;
        Assert.Equal(oldBase.Generation, baseIntent.Generation);
        Assert.Equal(oldBase.RequestId, baseIntent.RequestId);
        var extraIntent = intents.Single(item => item.Workspace.BranchId == other).Workspace;
        Assert.Equal(row.SessionGeneration, extraIntent.Generation);
        Assert.Equal(row.SessionRequestId, extraIntent.RequestId);
        var legacyAfter = (await Queries.GetMembersAsync(route.ProjectId)).Members.Single(item => item.AgentId == route.World.Lead.Agent.AgentId).Workspace!;
        Assert.Equal(other, legacyAfter.BranchId);
        Assert.Equal((legacyBefore?.Generation ?? 0) + 1, legacyAfter.Generation);

        // Retrying/reselecting the same base workspace also stays on the base
        // branch, rather than colliding with the now-primary extra session.
        route.Binding = (await Admin.RequestReceiverSessionAsync(route.ProjectId, new RequestReceiverSessionCommand
        { MembershipId = route.MembershipId, ChangeWorkspace = true, RequestedPath = oldBase.RequestedPath }, fixture.Options())).Data;
        Assert.Equal(before.ActiveBranchId, route.Binding.BranchId);
        Assert.Equal(2, (await IntentsAsync(route)).Where(item => item.ProjectId == route.ProjectId)
            .Select(item => item.Workspace.BranchId).Distinct().Count());
        Assert.Equal(row.SessionGeneration, Assert.Single(await RowsAsync(route)).SessionGeneration);
    }

    [Fact]
    public async Task Deleting_the_former_primary_suspends_its_pinned_base_session()
    {
        var route = await RouteAsync(branchSessions: true);
        var original = (await Queries.GetConversationBranchesAsync(route.ProjectId)).ActiveBranchId;
        var other = await CreateBranchAsync(route.ProjectId);
        await SendAsync(route, "Fixed other branch input", other);
        var view = await Queries.GetConversationBranchesAsync(route.ProjectId);
        await Admin.SwitchConversationBranchAsync(route.ProjectId, new SwitchConversationBranchCommand
        { BranchId = other, ExpectedActiveBranchId = view.ActiveBranchId, ExpectedBranchRevision = view.BranchRevision }, fixture.Options());
        view = await Queries.GetConversationBranchesAsync(route.ProjectId);
        await Admin.DeleteConversationBranchAsync(route.ProjectId, original, new DeleteConversationBranchCommand
        { ExpectedActiveBranchId = view.ActiveBranchId, ExpectedBranchRevision = view.BranchRevision,
            ExpectedVersion = view.Branches.Single(item => item.BranchId == original).Version }, fixture.Options());
        Assert.DoesNotContain(await IntentsAsync(route), item => item.Workspace.BranchId == original);
        var state = (await Admin.GetBranchSessionsAsync(route.ProjectId)).Items.Single(item => item.MembershipId == route.MembershipId && item.IsBase);
        Assert.Equal("closed", state.State);
        Assert.Equal(RouteSessionCloseReasons.BranchDeleted, state.CloseReason);
        Assert.Equal(other, Assert.Single(await IntentsAsync(route), item => item.ProjectId == route.ProjectId).Workspace.BranchId);
    }

    [Fact]
    public async Task Capability_loss_after_primary_switch_rebinds_the_legacy_receiver_without_duplicate_intents()
    {
        var route = await RouteAsync(branchSessions: true);
        var other = await CreateBranchAsync(route.ProjectId);
        await SendAsync(route, "Fixed independent input", other);
        var row = Assert.Single(await RowsAsync(route));
        await ReportAsync(route, true, [Element(row, other)]);
        var view = await Queries.GetConversationBranchesAsync(route.ProjectId);
        await Admin.SwitchConversationBranchAsync(route.ProjectId, new SwitchConversationBranchCommand
        { BranchId = other, ExpectedActiveBranchId = view.ActiveBranchId, ExpectedBranchRevision = view.BranchRevision }, fixture.Options());
        using (var downgrade = await ReportRawAsync(route, false, runtime: new ReceiverRuntime { ObservedAt = fixture.Clock.UtcNow }))
            Assert.Equal(HttpStatusCode.OK, downgrade.StatusCode);
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
            Assert.Null(read.QueryNoTracking<ReceiverReport>().Single(item => item.ProjectId == route.ProjectId && item.MembershipId == route.MembershipId).RuntimeJson);
        var intent = Assert.Single(await IntentsAsync(route), item => item.ProjectId == route.ProjectId).Workspace;
        Assert.Equal(other, intent.BranchId);
        Assert.Equal(route.Binding.Generation + 1, intent.Generation);
        Assert.Equal(BranchSessionModes.Resume, intent.SessionMode);
        Assert.False(Assert.Single(await RowsAsync(route)).IsOpen);
        Assert.Single((await Admin.GetBranchSessionsAsync(route.ProjectId)).Items,
            item => item.MembershipId == route.MembershipId && item.BranchId == other);
        route.Binding = intent;
        await ReportAsync(route, false);
        var message = await SendAsync(route, "Fixed legacy primary input", null);
        Assert.Equal(other, await InboxBranchAsync(route, message));
    }

    private async Task<List<Interaction>> PendingCardsAsync(Guid projectId)
    {
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        return read.QueryNoTracking<Interaction>().Where(item => item.ProjectId == projectId && item.State == "pending").ToList();
    }

    private async Task<int> ProjectVersionAsync(Guid projectId)
    {
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        return read.QueryNoTracking<Project>().Single(item => item.Id == projectId).Version;
    }

    private static Task<HttpResponseMessage> PostJsonAsync(Route route, string url, object body) =>
        route.World.Developer.Client.PostAsync(url, new StringContent(JsonSerializer.Serialize(body, HarnessJson.Options), System.Text.Encoding.UTF8, "application/json"));

    private async Task<ReceiverTurnStopView?> TurnSyncAsync(Route route, long generation, Guid? branch)
    {
        using var response = await PostJsonAsync(route, $"/api/v1/projects/{route.ProjectId}/receiver-turn-controls/sync", new ReceiverTurnControlSyncCommand
        { MembershipId = route.MembershipId, ReceiverInstanceId = route.InstanceId, Generation = generation, BranchId = branch });
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("data").Deserialize<ReceiverTurnControlSyncResult>(HarnessJson.Options)!.StopRequest;
    }

    private ReceiverBranchSessionReport Element(BranchSession row, Guid branch) => new()
    {
        BranchId = branch, Generation = row.SessionGeneration, RequestId = row.SessionRequestId,
        Session = "ready", Activity = "idle", ActivitySince = DateTimeOffset.UtcNow, WaitingInteractionIds = [],
        Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
        Workspace = new ReceiverWorkspaceReport
        {
            Generation = row.SessionGeneration, RequestId = row.SessionRequestId, State = "ready", ActualPath = fixture.DataDirectory,
            HostName = Environment.MachineName, PathKind = "windows", BranchId = branch, NativeHistory = BranchNativeHistories.New
        }
    };

    private async Task<IReadOnlyList<ReceiverWorkspaceIntentView>> IntentsAsync(Route route)
    {
        using var json = await fixture.GetJsonAsync(route.World.Developer.Client, $"/api/v1/receiver-workspaces?receiver_instance_id={route.InstanceId:D}");
        return json.RootElement.GetProperty("data").Deserialize<ReceiverWorkspaceIntentsView>(HarnessJson.Options)!.Workspaces;
    }

    private async Task<Guid> EventIdAsync(Guid projectId, Guid messageId)
    {
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        return read.QueryNoTracking<EventRecord>().Single(item => item.ProjectId == projectId && item.Type == "message.created" && item.EntityId == messageId).EventId;
    }

    private SendMessageCommand Message(string body, Guid? branch, Route? route = null) => new()
    {
        Body = body, ClientMessageId = Guid.NewGuid().ToString("N"), BranchId = branch,
        Mentions = route is null ? null : [route.World.Developer.Agent.AgentId]
    };

    private async Task<Guid> SendAsync(Route route, string body, Guid? branch) =>
        (await Commands.SendMessageAsync(route.ProjectId, Message(body, branch, route), fixture.Options())).Data.MessageId;

    private async Task<Guid> CreateBranchAsync(Guid projectId)
    {
        var view = await Queries.GetConversationBranchesAsync(projectId);
        var created = await Admin.CreateConversationBranchAsync(projectId, new CreateConversationBranchCommand
        { ExpectedBranchRevision = view.BranchRevision, ExpectedActiveBranchId = view.ActiveBranchId, CreateOnly = true }, fixture.Options());
        return created.Data.Branches.Single(branch => branch.BranchId != view.ActiveBranchId && view.Branches.All(old => old.BranchId != branch.BranchId)).BranchId;
    }

    private async Task<List<BranchSession>> RowsAsync(Route route)
    {
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        return read.QueryNoTracking<BranchSession>().Where(item => item.ProjectId == route.ProjectId && item.MembershipId == route.MembershipId).ToList();
    }

    private async Task<long> BaseGenerationAsync(Route route)
    {
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        return read.QueryNoTracking<ProjectMember>().Single(item => item.ProjectId == route.ProjectId && item.MembershipId == route.MembershipId).SessionGeneration;
    }

    private async Task<long> EventSeqAsync(Guid projectId, Guid messageId)
    {
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        return read.QueryNoTracking<EventRecord>().Single(item => item.ProjectId == projectId && item.Type == "message.created" && item.EntityId == messageId).Seq;
    }

    /// <summary>The branch tagged on the developer's inbox entry for the message event; null when there is no entry.</summary>
    private async Task<Guid?> InboxBranchAsync(Route route, Guid messageId, bool require = true)
    {
        var seq = await EventSeqAsync(route.ProjectId, messageId);
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var entry = read.QueryNoTracking<InboxEntry>().SingleOrDefault(item => item.EventSeq == seq && item.RecipientAgentId == route.World.Developer.Agent.AgentId);
        if (require) Assert.NotNull(entry);
        return entry is null ? null : entry.BranchId ?? Guid.Empty;
    }

    private static async Task ErrorAsync(string code, Func<Task> action) =>
        Assert.Equal(code, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(action)).Code);

    private sealed class Route
    {
        public required World World { get; init; }
        public required Guid ProjectId { get; init; }
        public required Guid MembershipId { get; init; }
        public required ReceiverWorkspaceView Binding { get; set; }
        public Guid InstallationId { get; } = Guid.NewGuid();
        public Guid InstanceId { get; init; } = Guid.NewGuid();
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        public long Seq { get; set; }
        public bool PermissionModes { get; set; }
        public bool LivePermissionModes { get; set; }
    }

    private async Task<Route> RouteAsync(bool branchSessions)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var members = await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, fixture.Options());
        var member = members.Data.Members.Single(item => item.AgentId == world.Developer.Agent.AgentId);
        var binding = (await Queries.GetMembersAsync(world.Project.ProjectId)).Members.Single(item => item.AgentId == world.Developer.Agent.AgentId).Workspace!;
        var route = new Route { World = world, ProjectId = world.Project.ProjectId, MembershipId = member.MembershipId, Binding = binding };
        await ReportAsync(route, branchSessions);
        return route;
    }

    private async Task ReportAsync(Route route, bool branchSessions, IReadOnlyList<ReceiverBranchSessionReport>? elements = null)
    {
        using var response = await ReportRawAsync(route, branchSessions, elements);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<HttpResponseMessage> ReportRawAsync(Route route, bool branchSessions, IReadOnlyList<ReceiverBranchSessionReport>? elements = null,
        bool omitWorkspace = false, bool staleWorkspace = false, ReceiverRuntime? runtime = null, ReceiverActiveTurn? baseTurn = null,
        ReceiverSteeredInput? baseSteeredInput = null, ReceiverWorkspaceReport? reportWorkspace = null)
    {
        var seq = ++route.Seq;
        var capabilities = new Dictionary<string, ReceiverCapability>
        {
            [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" },
            [ReceiverCapabilityKeys.ConversationBranches] = new() { State = "supported" },
            [ReceiverCapabilityKeys.TurnControls] = new() { State = "supported" }
        };
        if (branchSessions) capabilities[ReceiverCapabilityKeys.BranchSessions] = new() { State = "supported" };
        if (route.PermissionModes) capabilities[ReceiverCapabilityKeys.SessionPermissionModes] = new() { State = "supported" };
        if (route.LivePermissionModes) capabilities[ReceiverCapabilityKeys.LivePermissionModes] = new() { State = "supported" };
        var report = new ReceiverReportCommand
        {
            MembershipId = route.MembershipId, InstallationId = route.InstallationId, ReceiverInstanceId = route.InstanceId,
            InstanceStartedAt = route.StartedAt, Seq = seq, TtlSeconds = 90,
            Receiver = new ReceiverIdentity { Implementation = "fixed-test-receiver", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = capabilities,
            Session = "ready", Activity = baseTurn is null ? "idle" : "responding", ActivitySince = route.StartedAt, WaitingInteractionIds = [],
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = baseTurn is null ? 0 : 1, WaitingUser = 0, Failed = 0, Unknown = 0 },
            ActiveTurn = baseTurn, SteeredInput = baseSteeredInput,
            Workspace = omitWorkspace ? null : reportWorkspace ?? new ReceiverWorkspaceReport { Generation = route.Binding.Generation - (staleWorkspace ? 1 : 0), RequestId = route.Binding.RequestId, State = "ready",
                ActualPath = fixture.DataDirectory, HostName = Environment.MachineName, PathKind = "windows" },
            BranchSessions = elements, Runtime = runtime
        };
        return await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(report, HarnessJson.Options), ReceiverKeys.Report(route.InstanceId, seq));
    }
}
