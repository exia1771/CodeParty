using System.Net;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>docs/contracts/acp-participation.md §5–§8, acceptance RC-A01–A14.</summary>
public sealed class ReceiverTests : IClassFixture<ServerTestFixture>
{
    private readonly ServerTestFixture fixture;

    public ReceiverTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
        fixture.Clock.Offset = TimeSpan.Zero;
    }

    private IAdminService Admin => fixture.GetService<IAdminService>();

    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Report_takes_the_lease_projects_on_members_and_renew_writes_no_event()
    {
        var route = await CreateRouteAsync();
        var receiver = new Instance();

        var first = await ReportAsync(route, receiver, 1, ReceiverActivities.Idle);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using var members = await fixture.GetJsonAsync(route.Client, $"/api/v1/projects/{route.Project.ProjectId}/members");
        var member = Assert.Single(
            members.RootElement.GetProperty("data").GetProperty("members").EnumerateArray(),
            item => item.GetProperty("agent_id").GetGuid() == route.Worker.AgentId);
        var view = member.GetProperty("receiver");
        Assert.Equal("live", view.GetProperty("status").GetString());
        Assert.Equal("ready", view.GetProperty("session").GetString());
        Assert.Equal("supported", view.GetProperty("capabilities").GetProperty("chat").GetProperty("state").GetString());
        Assert.Equal(receiver.InstanceId, view.GetProperty("receiver_instance_id").GetGuid());

        var adminView = await ReceiverOfAsync(route);
        Assert.Equal(ReceiverStatuses.Live, adminView!.Status);
        Assert.Equal(0, adminView.Queue!.Queued);

        var cursor = (await Queries.GetSnapshotAsync(route.Project.ProjectId)).EventCursor;
        var renewed = await RenewAsync(route, receiver, 2);
        Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
        var unchanged = await ReportAsync(route, receiver, 3, ReceiverActivities.Idle);
        Assert.Equal(HttpStatusCode.OK, unchanged.StatusCode);
        Assert.Equal(cursor, (await Queries.GetSnapshotAsync(route.Project.ProjectId)).EventCursor);

        var responding = await ReportAsync(route, receiver, 4, ReceiverActivities.Responding, queued: 0, inFlight: 1);
        Assert.Equal(HttpStatusCode.OK, responding.StatusCode);
        Assert.True((await Queries.GetSnapshotAsync(route.Project.ProjectId)).EventCursor > cursor);
        Assert.Equal(ReceiverActivities.Responding, (await ReceiverOfAsync(route))!.Activity);

        var tasks = await Queries.GetTasksAsync(route.Project.ProjectId, null, null);
        Assert.Empty(tasks.Items);
    }

    [Fact]
    public async Task Only_the_selected_connector_with_the_current_membership_may_report()
    {
        var route = await CreateRouteAsync();
        var receiver = new Instance();

        var other = await CreateConnectorAsync(route.Worker, [route.Project.ProjectId]);
        using var otherClient = fixture.CreateClient(await IssueTokenAsync(other));
        var foreign = await ReportAsync(route with { Client = otherClient }, receiver, 1, ReceiverActivities.Idle);
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);

        var stale = await ReportAsync(route with { MembershipId = Guid.NewGuid() }, receiver, 1, ReceiverActivities.Idle);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(BusinessErrorCodes.ParticipationStale, await ErrorCodeAsync(stale));

        var admin = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            fixture.GetService<ICommandService>().ReportReceiverAsync(
                route.Project.ProjectId,
                Report(route, receiver, 1, ReceiverActivities.Idle),
                new CommandOptions { IdempotencyKey = ReceiverKeys.Report(receiver.InstanceId, 1) }));
        Assert.Equal(BusinessErrorCodes.Forbidden, admin.Code);
        Assert.Null(await ReceiverOfAsync(route));
    }

    [Fact]
    public async Task Lease_conflicts_with_another_installation_and_old_keys_cannot_replay_after_takeover()
    {
        var route = await CreateRouteAsync();
        var first = new Instance();
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, first, 1, ReceiverActivities.Idle)).StatusCode);

        var otherInstallation = new Instance();
        var conflict = await ReportAsync(route, otherInstallation, 1, ReceiverActivities.Idle);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using (var body = JsonDocument.Parse(await conflict.Content.ReadAsStringAsync()))
        {
            var error = body.RootElement.GetProperty("error");
            Assert.Equal(BusinessErrorCodes.ReceiverConflict, error.GetProperty("code").GetString());
            Assert.True(error.GetProperty("details").GetProperty("retry_after_seconds").GetInt32() > 0);
        }

        // A crash restart of the same installation takes over at once.
        var restarted = first.Restart();
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, restarted, 1, ReceiverActivities.Idle)).StatusCode);
        Assert.Equal(restarted.InstanceId, (await ReceiverOfAsync(route))!.ReceiverInstanceId);

        // After expiry another installation takes over; the old one's retried key is refused, not replayed.
        fixture.Clock.Offset = TimeSpan.FromSeconds(120);
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, otherInstallation, 1, ReceiverActivities.Idle)).StatusCode);
            var replay = await ReportAsync(route, restarted, 1, ReceiverActivities.Idle);
            Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
            Assert.Equal(BusinessErrorCodes.ReceiverConflict, await ErrorCodeAsync(replay));
        }
        finally
        {
            fixture.Clock.Offset = TimeSpan.Zero;
        }
    }

    [Fact]
    public async Task Seq_and_idempotency_rules_follow_the_contract_order()
    {
        var route = await CreateRouteAsync();
        var receiver = new Instance();
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, receiver, 5, ReceiverActivities.Idle)).StatusCode);

        var replay = await ReportAsync(route, receiver, 5, ReceiverActivities.Idle);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);

        var changed = await ReportAsync(route, receiver, 5, ReceiverActivities.Queued, queued: 1);
        Assert.Equal(BusinessErrorCodes.IdempotencyConflict, await ErrorCodeAsync(changed));

        var older = await ReportAsync(route, receiver, 4, ReceiverActivities.Idle);
        Assert.Equal(HttpStatusCode.Conflict, older.StatusCode);
        Assert.Equal(BusinessErrorCodes.StaleReport, await ErrorCodeAsync(older));

        var wrongKey = await ReportAsync(route, receiver, 6, ReceiverActivities.Idle, key: "rcv:not-the-format");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrongKey.StatusCode);
    }

    [Fact]
    public async Task Release_stops_routes_and_expiry_is_read_time()
    {
        var route = await CreateRouteAsync();
        var receiver = new Instance();
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, receiver, 1, ReceiverActivities.Idle, ttl: 30)).StatusCode);

        fixture.Clock.Offset = TimeSpan.FromSeconds(31);
        try
        {
            Assert.Equal(ReceiverStatuses.Expired, (await ReceiverOfAsync(route))!.Status);
        }
        finally
        {
            fixture.Clock.Offset = TimeSpan.Zero;
        }

        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, receiver, 2, ReceiverActivities.Idle)).StatusCode);
        Assert.Equal(ReceiverStatuses.Live, (await ReceiverOfAsync(route))!.Status);

        var stranger = await ReleaseAsync(route, new Instance());
        Assert.False(stranger.Data.Released);
        Assert.Equal(ReceiverStatuses.Live, (await ReceiverOfAsync(route))!.Status);

        var released = await ReleaseAsync(route, receiver);
        Assert.True(released.Data.Released);
        var stopped = await ReceiverOfAsync(route);
        Assert.Equal(ReceiverStatuses.Stopped, stopped!.Status);
        Assert.NotNull(stopped.StoppedAt);

        var again = new Instance();
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, again, 1, ReceiverActivities.Idle)).StatusCode);
        Assert.Equal(ReceiverStatuses.Live, (await ReceiverOfAsync(route))!.Status);
    }

    [Fact]
    public async Task Revocation_and_removal_drop_the_receiver_from_the_projection()
    {
        var route = await CreateRouteAsync();
        var receiver = new Instance();
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, receiver, 1, ReceiverActivities.Idle)).StatusCode);

        // The same connector also reports in a second group; revocation must reach both.
        var secondProject = await Admin.CreateProjectAsync(
            route.Project.TeamId,
            new CreateProjectCommand
            {
                Name = "Receiver second " + Guid.NewGuid().ToString("N")[..8],
                DefaultBranch = "main",
                MemberAgentIds = [route.Owner.AgentId]
            },
            fixture.Options());
        var secondInvite = await Admin.InviteProjectMembersAsync(
            secondProject.Data.ProjectId,
            new InviteProjectMembersCommand
            {
                Members = [new InviteMemberSelection { AgentId = route.Worker.AgentId, ConnectorId = route.Connector.ConnectorId }]
            },
            fixture.Options());
        var secondRoute = route with
        {
            Project = secondProject.Data,
            MembershipId = secondInvite.Data.Members.Single(item => item.AgentId == route.Worker.AgentId).MembershipId
        };
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(secondRoute, receiver, 2, ReceiverActivities.Idle)).StatusCode);

        var cursor = (await Queries.GetSnapshotAsync(route.Project.ProjectId)).EventCursor;
        var secondCursor = (await Queries.GetSnapshotAsync(secondProject.Data.ProjectId)).EventCursor;
        await Admin.RevokeConnectorAsync(route.Connector.ConnectorId, fixture.Options());
        Assert.Equal(ReceiverStatuses.Stopped, (await ReceiverOfAsync(route))!.Status);
        Assert.Equal(ReceiverStatuses.Stopped, (await ReceiverOfAsync(secondRoute))!.Status);
        Assert.True((await Queries.GetSnapshotAsync(route.Project.ProjectId)).EventCursor > cursor);
        Assert.True((await Queries.GetSnapshotAsync(secondProject.Data.ProjectId)).EventCursor > secondCursor);

        var second = await CreateRouteAsync();
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(second, new Instance(), 1, ReceiverActivities.Idle)).StatusCode);
        await Admin.RemoveProjectMemberAsync(second.Project.ProjectId, second.Worker.AgentId, fixture.Options());
        var reinvited = await Admin.InviteProjectMembersAsync(
            second.Project.ProjectId,
            new InviteProjectMembersCommand
            {
                Members = [new InviteMemberSelection { AgentId = second.Worker.AgentId, ConnectorId = second.Connector.ConnectorId }]
            },
            fixture.Options());
        var member = reinvited.Data.Members.Single(item => item.AgentId == second.Worker.AgentId);
        Assert.NotEqual(second.MembershipId, member.MembershipId);
        Assert.Null(await ReceiverOfAsync(second));
    }

    [Fact]
    public async Task A_removed_members_receiver_gets_not_found()
    {
        var route = await CreateRouteAsync();
        await Admin.RemoveProjectMemberAsync(route.Project.ProjectId, route.Worker.AgentId, fixture.Options());
        var removed = await ReportAsync(route, new Instance(), 1, ReceiverActivities.Idle);
        Assert.Equal(HttpStatusCode.NotFound, removed.StatusCode);
    }

    [Fact]
    public async Task Archiving_a_group_stops_its_routes_and_its_receiver_gets_not_found()
    {
        var route = await CreateRouteAsync();
        var receiver = new Instance();
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, receiver, 1, ReceiverActivities.Idle)).StatusCode);

        var project = (await Queries.GetSnapshotAsync(route.Project.ProjectId)).Project;
        await Admin.ArchiveProjectAsync(
            project.ProjectId,
            new ArchiveProjectCommand { ExpectedVersion = project.Version },
            fixture.Options());

        var archived = await ReportAsync(route, receiver, 2, ReceiverActivities.Idle);
        Assert.Equal(HttpStatusCode.NotFound, archived.StatusCode);
        Assert.Equal(BusinessErrorCodes.NotFound, await ErrorCodeAsync(archived));

        // Restored, the route shows stopped until the receiver reports again.
        await Admin.RestoreProjectAsync(project.ProjectId, fixture.Options());
        Assert.Equal(ReceiverStatuses.Stopped, (await ReceiverOfAsync(route))!.Status);
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, receiver, 3, ReceiverActivities.Idle)).StatusCode);
        Assert.Equal(ReceiverStatuses.Live, (await ReceiverOfAsync(route))!.Status);
    }

    [Fact]
    public async Task Coming_back_from_expiry_is_announced_by_report_and_by_renew()
    {
        var route = await CreateRouteAsync();
        var receiver = new Instance();
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, receiver, 1, ReceiverActivities.Idle, ttl: 30)).StatusCode);

        fixture.Clock.Offset = TimeSpan.FromSeconds(40);
        try
        {
            Assert.Equal(ReceiverStatuses.Expired, (await ReceiverOfAsync(route))!.Status);
            var cursor = (await Queries.GetSnapshotAsync(route.Project.ProjectId)).EventCursor;
            Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, receiver, 2, ReceiverActivities.Idle, ttl: 30)).StatusCode);
            Assert.True((await Queries.GetSnapshotAsync(route.Project.ProjectId)).EventCursor > cursor);
            Assert.Equal(ReceiverStatuses.Live, (await ReceiverOfAsync(route))!.Status);

            fixture.Clock.Offset = TimeSpan.FromSeconds(80);
            Assert.Equal(ReceiverStatuses.Expired, (await ReceiverOfAsync(route))!.Status);
            cursor = (await Queries.GetSnapshotAsync(route.Project.ProjectId)).EventCursor;
            Assert.Equal(HttpStatusCode.OK, (await RenewAsync(route, receiver, 3)).StatusCode);
            Assert.True((await Queries.GetSnapshotAsync(route.Project.ProjectId)).EventCursor > cursor);
            Assert.Equal(ReceiverStatuses.Live, (await ReceiverOfAsync(route))!.Status);

            // A renewal while live stays silent.
            cursor = (await Queries.GetSnapshotAsync(route.Project.ProjectId)).EventCursor;
            Assert.Equal(HttpStatusCode.OK, (await RenewAsync(route, receiver, 4)).StatusCode);
            Assert.Equal(cursor, (await Queries.GetSnapshotAsync(route.Project.ProjectId)).EventCursor);
        }
        finally
        {
            fixture.Clock.Offset = TimeSpan.Zero;
        }
    }

    [Fact]
    public async Task An_older_instance_of_the_same_installation_cannot_win_the_lease_back()
    {
        var route = await CreateRouteAsync();
        var old = new Instance() with { StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5) };
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, old, 1, ReceiverActivities.Idle)).StatusCode);

        var successor = old.Restart();
        Assert.Equal(HttpStatusCode.OK, (await RenewAsync(route, successor, 1)).StatusCode);
        Assert.Equal(ReceiverStatuses.Expired, (await ReceiverOfAsync(route))!.Status);

        var late = await ReportAsync(route, old, 2, ReceiverActivities.Idle);
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        Assert.Equal(BusinessErrorCodes.ReceiverConflict, await ErrorCodeAsync(late));
    }

    [Fact]
    public async Task Report_fields_are_validated()
    {
        var route = await CreateRouteAsync();
        var receiver = new Instance();
        long seq = 0;

        async Task<HttpStatusCode> Send(ReceiverReportCommand command)
        {
            seq++;
            var payload = command with { Seq = seq };
            using var response = await fixture.PostCommandRawAsync(
                route.Client,
                route.Project.ProjectId,
                CommandOperations.ReceiversReport,
                JsonSerializer.SerializeToElement(payload, HarnessJson.Options),
                ReceiverKeys.Report(receiver.InstanceId, seq));
            return response.StatusCode;
        }

        var valid = Report(route, receiver, 0, ReceiverActivities.Idle);
        var unknownKey = new Dictionary<string, ReceiverCapability>(valid.Capabilities)
        {
            ["telepathy"] = new() { State = ReceiverCapabilityStates.Supported }
        };
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Send(valid with { Capabilities = unknownKey }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Send(valid with { Activity = ReceiverActivities.Blocked }));
        Assert.Equal(
            HttpStatusCode.UnprocessableEntity,
            await Send(valid with { Queue = valid.Queue with { Queued = 2 } }));
        Assert.Equal(
            HttpStatusCode.UnprocessableEntity,
            await Send(valid with { Activity = ReceiverActivities.WaitingUser, WaitingInteractionIds = [Guid.NewGuid()] }));
        Assert.Equal(
            HttpStatusCode.UnprocessableEntity,
            await Send(valid with { Error = new ReceiverError { Code = "stderr: secret", At = DateTimeOffset.UtcNow } }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Send(valid with { TtlSeconds = 10 }));

        // The receiver's own pending card is a valid waiting target.
        var card = await fixture.SendCommandAsync<InteractionView>(
            route.Client,
            route.Project.ProjectId,
            CommandOperations.InteractionsCreate,
            new CreateInteractionCommand
            {
                Kind = InteractionKinds.Text,
                Title = "Which file?",
                NativeRef = "native-1",
                ExpiresInSeconds = 600,
                MembershipId = route.MembershipId
            });
        Assert.Equal(
            HttpStatusCode.OK,
            await Send(valid with
            {
                Activity = ReceiverActivities.WaitingUser,
                WaitingInteractionIds = [card.Data.InteractionId],
                Queue = valid.Queue with { WaitingUser = 1 }
            }));
        Assert.Equal(new[] { card.Data.InteractionId }, (await ReceiverOfAsync(route))!.WaitingInteractionIds);

        // Unknown wire fields fail before any business rule.
        var raw = JsonSerializer.SerializeToNode(valid with { Seq = 99 }, HarnessJson.Options)!.AsObject();
        raw["detail"] = "free text";
        using var unknown = await fixture.PostCommandRawAsync(
            route.Client,
            route.Project.ProjectId,
            CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(raw),
            ReceiverKeys.Report(receiver.InstanceId, 99));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);
    }

    [Fact]
    public async Task Other_connectors_only_see_the_coarse_receiver_state()
    {
        var route = await CreateRouteAsync();
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(route, new Instance(), 1, ReceiverActivities.Idle)).StatusCode);

        var owner = await fixture.ConnectAsync(route.Owner, route.Project.ProjectId);
        using var members = await fixture.GetJsonAsync(owner.Client, $"/api/v1/projects/{route.Project.ProjectId}/members");
        var member = Assert.Single(
            members.RootElement.GetProperty("data").GetProperty("members").EnumerateArray(),
            item => item.GetProperty("agent_id").GetGuid() == route.Worker.AgentId);
        var view = member.GetProperty("receiver");
        Assert.Equal("live", view.GetProperty("status").GetString());
        Assert.Equal("idle", view.GetProperty("activity").GetString());
        Assert.True(!view.TryGetProperty("capabilities", out var capabilities) || capabilities.ValueKind == JsonValueKind.Null);
        Assert.True(!view.TryGetProperty("receiver_instance_id", out var instance) || instance.ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task Messages_can_be_read_by_id_beyond_the_first_page()
    {
        var route = await CreateRouteAsync();
        var commands = fixture.GetService<ICommandService>();
        var root = await commands.SendMessageAsync(
            route.Project.ProjectId,
            new SendMessageCommand { Body = "old root", ClientMessageId = Guid.NewGuid().ToString("N") },
            fixture.Options());
        var reply = await SendAsync(route, "reply", root.Data.MessageId);
        var nested = await SendAsync(route, "reply to reply", reply.Data.MessageId);
        for (var index = 0; index < 55; index++)
        {
            await commands.SendMessageAsync(
                route.Project.ProjectId,
                new SendMessageCommand { Body = $"filler {index}", ClientMessageId = Guid.NewGuid().ToString("N") },
                fixture.Options());
        }

        using var rootJson = await fixture.GetJsonAsync(route.Client, $"/api/v1/projects/{route.Project.ProjectId}/messages/{root.Data.MessageId}");
        Assert.Equal("old root", rootJson.RootElement.GetProperty("data").GetProperty("body").GetString());
        Assert.Equal(2, rootJson.RootElement.GetProperty("data").GetProperty("reply_count").GetInt32());

        var nestedView = await Queries.GetMessageAsync(route.Project.ProjectId, nested.Data.MessageId);
        Assert.Equal(root.Data.MessageId, nestedView.ThreadId);
        Assert.Equal(reply.Data.MessageId, nestedView.ReplyToMessageId);

        var elsewhere = await CreateRouteAsync();
        using var foreign = await route.Client.GetAsync(
            $"/api/v1/projects/{route.Project.ProjectId}/messages/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        var otherRoot = await commands.SendMessageAsync(
            elsewhere.Project.ProjectId,
            new SendMessageCommand { Body = "other group", ClientMessageId = Guid.NewGuid().ToString("N") },
            fixture.Options());
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Queries.GetMessageAsync(route.Project.ProjectId, otherRoot.Data.MessageId));
    }

    [Fact]
    public async Task Action_outputs_list_the_callers_own_writes_in_numeric_order()
    {
        var route = await CreateRouteAsync();
        var actionId = ReceiverKeys.ActionId(Guid.NewGuid());

        var first = await SendAsync(route, "hello", key: ReceiverKeys.Output(actionId, 1));
        var tenth = await SendAsync(route, "tenth", key: ReceiverKeys.Output(actionId, 10));
        await SendAsync(route, "second", key: ReceiverKeys.Output(actionId, 2));

        var rewritten = await PostMessageAsync(route, "a different body", ReceiverKeys.Output(actionId, 1));
        Assert.Equal(BusinessErrorCodes.IdempotencyConflict, await ErrorCodeAsync(rewritten));

        var card = await fixture.SendCommandAsync<InteractionView>(
            route.Client,
            route.Project.ProjectId,
            CommandOperations.InteractionsCreate,
            new CreateInteractionCommand
            {
                Kind = InteractionKinds.Text,
                Title = "Question",
                NativeRef = "native-q",
                ExpiresInSeconds = 600,
                MembershipId = route.MembershipId
            },
            ReceiverKeys.Output(actionId, 3));
        await fixture.SendCommandAsync<InteractionView>(
            route.Client,
            route.Project.ProjectId,
            CommandOperations.InteractionsWithdraw,
            new WithdrawInteractionCommand { InteractionId = card.Data.InteractionId, ExpectedVersion = card.Data.Version },
            ReceiverKeys.Output(actionId, 4));
        await fixture.SendCommandAsync<InboxAckResult>(
            route.Client,
            route.Project.ProjectId,
            CommandOperations.InboxAck,
            new AcknowledgeInboxCommand { ThroughEventCursor = 0 },
            ReceiverKeys.Output(actionId, 5));

        using var outputs = await fixture.GetJsonAsync(
            route.Client,
            $"/api/v1/projects/{route.Project.ProjectId}/actions/{actionId}/outputs");
        var items = outputs.RootElement.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(
            new[] { "1", "2", "3", "4", "10" },
            items.Select(item => item.GetProperty("idempotency_key").GetString()!.Split(':')[^1]).ToArray());
        Assert.Equal(first.Data.MessageId, items[0].GetProperty("entity_id").GetGuid());
        Assert.Equal("message", items[0].GetProperty("entity_kind").GetString());
        Assert.True(items[0].GetProperty("counts_as_reply").GetBoolean());
        Assert.Equal("interaction", items[3].GetProperty("entity_kind").GetString());
        Assert.False(items[3].GetProperty("counts_as_reply").GetBoolean());
        Assert.Equal(tenth.Data.MessageId, items[4].GetProperty("entity_id").GetGuid());

        var other = await CreateConnectorAsync(route.Worker, [route.Project.ProjectId]);
        using var otherClient = fixture.CreateClient(await IssueTokenAsync(other));
        using var foreign = await fixture.GetJsonAsync(
            otherClient,
            $"/api/v1/projects/{route.Project.ProjectId}/actions/{actionId}/outputs");
        Assert.Empty(foreign.RootElement.GetProperty("data").GetProperty("items").EnumerateArray());

        // Only the canonical index form is an output; "01" is not a second entry for 1.
        await SendAsync(route, "padded", key: $"act:{actionId}:01");
        using var canonical = await fixture.GetJsonAsync(
            route.Client,
            $"/api/v1/projects/{route.Project.ProjectId}/actions/{actionId}/outputs");
        Assert.Equal(5, canonical.RootElement.GetProperty("data").GetProperty("items").GetArrayLength());

        using var invalid = await route.Client.GetAsync(
            $"/api/v1/projects/{route.Project.ProjectId}/actions/not-an-action/outputs");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
    }

    [Fact]
    public async Task Meta_announces_the_hub_instance_and_receiver_entries()
    {
        using var meta = await fixture.GetJsonAsync(fixture.Client, "/api/v1/meta");
        var data = meta.RootElement.GetProperty("data");
        var instance = data.GetProperty("hub_instance_id").GetGuid();
        Assert.NotEqual(Guid.Empty, instance);
        Assert.Equal(instance, fixture.GetService<IMetaQuery>().GetMeta().HubInstanceId);
        var entries = data.GetProperty("entries");
        Assert.True(entries.GetProperty("receiver_reports").GetBoolean());
        Assert.True(entries.GetProperty("message_lookup").GetBoolean());
        Assert.True(entries.GetProperty("action_outputs").GetBoolean());
    }

    [Fact]
    public async Task Renewal_expiry_uses_a_bounded_index_range()
    {
        // Use the real provider and migrated schema. SQLite can use the filtered index
        // only if EF preserves the operation predicate in the prune query.
        await using var session = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var principalId = Guid.NewGuid().ToString("D");
        var cutoff = DateTimeOffset.UtcNow.AddDays(-1);
        await using var command = session.Query<CommandRecord>()
            .Where(item => item.PrincipalId == principalId &&
                item.Operation == CommandOperations.ReceiversRenew && item.CreatedAt < cutoff)
            .Take(500)
            .CreateDbCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + command.CommandText;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var plan = reader.GetString(3);
        Assert.Contains("IX_commands_renew_principal_created", plan);
        Assert.Contains("created_at<", plan);
    }

    [Fact]
    public async Task Renew_records_older_than_a_day_are_pruned()
    {
        var route = await CreateRouteAsync();
        var receiver = new Instance();
        Assert.Equal(HttpStatusCode.OK, (await RenewAsync(route, receiver, 1)).StatusCode);

        fixture.Clock.Offset = TimeSpan.FromHours(25);
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await RenewAsync(route, receiver, 2)).StatusCode);
        }
        finally
        {
            fixture.Clock.Offset = TimeSpan.Zero;
        }

        await using var session = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var principalId = route.Connector.ConnectorId.ToString("D");
        var keys = session.QueryNoTracking<CommandRecord>()
            .Where(record => record.PrincipalId == principalId && record.Operation == CommandOperations.ReceiversRenew)
            .Select(record => record.IdempotencyKey)
            .ToList();
        Assert.Equal(new[] { ReceiverKeys.Renew(receiver.InstanceId, 2) }, keys);
    }

    private sealed record Route(
        ProjectView Project,
        AgentAdminView Owner,
        AgentAdminView Worker,
        ConnectorView Connector,
        Guid MembershipId,
        HttpClient Client);

    private sealed record Instance(Guid InstallationId, Guid InstanceId, DateTimeOffset StartedAt)
    {
        public Instance()
            : this(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow)
        {
        }

        public Instance Restart() => new(InstallationId, Guid.NewGuid(), DateTimeOffset.UtcNow);
    }

    private async Task<Route> CreateRouteAsync()
    {
        var team = await Admin.CreateTeamAsync(
            new CreateTeamCommand { Name = "Receiver team " + Guid.NewGuid().ToString("N")[..8] },
            fixture.Options());
        await fixture.EnsureRoleAsync(team.Data.TeamId, "lead");
        await fixture.EnsureRoleAsync(team.Data.TeamId, "developer");
        var owner = await Admin.CreateAgentAsync(
            team.Data.TeamId,
            new CreateAgentCommand { Name = "Owner " + Guid.NewGuid().ToString("N")[..8], Role = "lead", Responsibilities = "owner" },
            fixture.Options());
        var worker = await Admin.CreateAgentAsync(
            team.Data.TeamId,
            new CreateAgentCommand { Name = "Worker " + Guid.NewGuid().ToString("N")[..8], Role = "developer", Responsibilities = "receiver" },
            fixture.Options());
        var project = await Admin.CreateProjectAsync(
            team.Data.TeamId,
            new CreateProjectCommand
            {
                Name = "Receiver project " + Guid.NewGuid().ToString("N")[..8],
                DefaultBranch = "main",
                MemberAgentIds = [owner.Data.AgentId]
            },
            fixture.Options());
        var connector = await CreateConnectorAsync(worker.Data, Array.Empty<Guid>());
        var invited = await Admin.InviteProjectMembersAsync(
            project.Data.ProjectId,
            new InviteProjectMembersCommand
            {
                Members = [new InviteMemberSelection { AgentId = worker.Data.AgentId, ConnectorId = connector.ConnectorId }]
            },
            fixture.Options());
        var membershipId = invited.Data.Members.Single(item => item.AgentId == worker.Data.AgentId).MembershipId;
        return new Route(
            project.Data,
            owner.Data,
            worker.Data,
            connector,
            membershipId,
            fixture.CreateClient(await IssueTokenAsync(connector)));
    }

    private static ReceiverReportCommand Report(
        Route route,
        Instance instance,
        long seq,
        string activity,
        int queued = 0,
        int inFlight = 0,
        int ttl = 90) => new()
    {
        MembershipId = route.MembershipId,
        InstallationId = instance.InstallationId,
        ReceiverInstanceId = instance.InstanceId,
        InstanceStartedAt = instance.StartedAt,
        Seq = seq,
        TtlSeconds = ttl,
        Receiver = new ReceiverIdentity
        {
            Implementation = "test-receiver",
            ImplementationVersion = "0.1.0",
            ProfileVersion = "1",
            Transport = ReceiverTransports.Stdio,
            ProtocolVersion = "1"
        },
        Capabilities = new Dictionary<string, ReceiverCapability>
        {
            [ReceiverCapabilityKeys.Chat] = new() { State = ReceiverCapabilityStates.Supported },
            [ReceiverCapabilityKeys.Load] = new() { State = ReceiverCapabilityStates.Unsupported, Reason = ReceiverCapabilityReasons.NotDeclared }
        },
        Session = ReceiverSessionStates.Ready,
        Activity = activity,
        ActivitySince = DateTimeOffset.Parse("2026-10-23T09:00:00Z"),
        Queue = new ReceiverQueueCounts { Queued = queued, InFlight = inFlight, WaitingUser = 0, Failed = 0, Unknown = 0 }
    };

    private async Task<HttpResponseMessage> ReportAsync(
        Route route,
        Instance instance,
        long seq,
        string activity,
        int queued = 0,
        int inFlight = 0,
        int ttl = 90,
        string? key = null)
    {
        return await fixture.PostCommandRawAsync(
            route.Client,
            route.Project.ProjectId,
            CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(Report(route, instance, seq, activity, queued, inFlight, ttl), HarnessJson.Options),
            key ?? ReceiverKeys.Report(instance.InstanceId, seq));
    }

    private Task<HttpResponseMessage> RenewAsync(Route route, Instance instance, long seq)
    {
        return fixture.PostCommandRawAsync(
            route.Client,
            route.Project.ProjectId,
            CommandOperations.ReceiversRenew,
            JsonSerializer.SerializeToElement(
                new ReceiverRenewCommand
                {
                    InstallationId = instance.InstallationId,
                    ReceiverInstanceId = instance.InstanceId,
                    InstanceStartedAt = instance.StartedAt,
                    Seq = seq,
                    TtlSeconds = 90
                },
                HarnessJson.Options),
            ReceiverKeys.Renew(instance.InstanceId, seq));
    }

    private Task<CommandResult<ReceiverReleaseResult>> ReleaseAsync(Route route, Instance instance)
    {
        return fixture.SendCommandAsync<ReceiverReleaseResult>(
            route.Client,
            route.Project.ProjectId,
            CommandOperations.ReceiversRelease,
            new ReceiverReleaseCommand { InstallationId = instance.InstallationId, ReceiverInstanceId = instance.InstanceId },
            ReceiverKeys.Release(instance.InstanceId));
    }

    private async Task<ReceiverStatusView?> ReceiverOfAsync(Route route)
    {
        var members = await Queries.GetMembersAsync(route.Project.ProjectId);
        return members.Members.Single(item => item.AgentId == route.Worker.AgentId).Receiver;
    }

    private Task<CommandResult<SendMessageResult>> SendAsync(Route route, string body, Guid? parent = null, string? key = null)
    {
        return fixture.SendCommandAsync<SendMessageResult>(
            route.Client,
            route.Project.ProjectId,
            CommandOperations.MessagesSend,
            new SendMessageCommand
            {
                Body = body,
                ClientMessageId = key ?? Guid.NewGuid().ToString("N"),
                ParentMessageId = parent,
                MembershipId = route.MembershipId
            },
            key);
    }

    private Task<HttpResponseMessage> PostMessageAsync(Route route, string body, string key)
    {
        return fixture.PostCommandRawAsync(
            route.Client,
            route.Project.ProjectId,
            CommandOperations.MessagesSend,
            JsonSerializer.SerializeToElement(
                new SendMessageCommand { Body = body, ClientMessageId = key, MembershipId = route.MembershipId },
                HarnessJson.Options),
            key);
    }

    private Task<ConnectorView> CreateConnectorAsync(AgentAdminView agent, IReadOnlyList<Guid> allowlist)
    {
        return Admin.CreateConnectorAsync(
            agent.AgentId,
            new CreateConnectorCommand
            {
                EntryType = "http",
                Capabilities = ["http"],
                ProjectAllowlist = allowlist,
                HarnessName = "receiver-test",
                HarnessVersion = "1.0"
            },
            fixture.Options()).ContinueWith(task => task.Result.Data);
    }

    private Task<string> IssueTokenAsync(ConnectorView connector)
    {
        return Admin.IssueAccessTokenAsync(
            connector.ConnectorId,
            new IssueAccessTokenCommand(),
            fixture.Options()).ContinueWith(task => task.Result.Data.Token!);
    }

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("error").GetProperty("code").GetString() ?? string.Empty;
    }
}
