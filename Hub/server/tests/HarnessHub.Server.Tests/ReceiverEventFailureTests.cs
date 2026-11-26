using System.Net;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class ReceiverEventFailureTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();

    [Fact]
    public async Task Failure_is_durable_naturally_idempotent_and_explicit_retry_delivers_once_to_original_branch()
    {
        var route = await RouteAsync();
        var reported = await ReportAsync(route);
        Assert.Equal(reported.FailureId, (await ReportAsync(route)).FailureId);
        var view = Assert.Single(await Admin.GetReceiverEventFailuresAsync(route.ProjectId, route.BranchId));
        Assert.True(view.CanRetry, view.CannotRetryReason);
        var command = new RetryReceiverEventCommand { FailureId = view.FailureId, ExpectedConnectorId = view.ExpectedConnectorId,
            ExpectedReceiverInstanceId = view.ExpectedReceiverInstanceId!.Value, ExpectedGeneration = view.ExpectedGeneration };
        var key = fixture.Options();
        var retry = (await Admin.RetryReceiverEventAsync(route.ProjectId, command, key)).Data;
        Assert.NotNull(retry.RetryEventId);
        Assert.False(retry.CanRetry);
        Assert.Equal(retry.RetryEventId, (await Admin.RetryReceiverEventAsync(route.ProjectId, command, key)).Data.RetryEventId);
        Assert.Equal(retry.RetryEventId, (await Admin.RetryReceiverEventAsync(route.ProjectId, command, fixture.Options())).Data.RetryEventId);
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var redelivery = read.QueryNoTracking<EventRecord>().Single(item => item.EventId == retry.RetryEventId);
        Assert.Equal("message.created", redelivery.Type);
        Assert.Equal(route.Source.EntityId, redelivery.EntityId);
        using var payload = JsonDocument.Parse(redelivery.PayloadJson);
        Assert.Equal(route.Source.EventId, payload.RootElement.GetProperty("retry_of_event_id").GetGuid());
        Assert.Equal(view.FailureId, payload.RootElement.GetProperty("failure_id").GetGuid());
        var inbox = Assert.Single(read.QueryNoTracking<InboxEntry>().Where(item => item.EventSeq == redelivery.Seq));
        Assert.Equal(route.World.Developer.Agent.AgentId, inbox.RecipientAgentId);
        Assert.Equal(route.MembershipId, inbox.MembershipId);
        Assert.Equal(route.World.Developer.Connector.ConnectorId, inbox.ConnectorId);
        Assert.Equal(route.BranchId, inbox.BranchId);
    }

    [Fact]
    public async Task Other_connector_membership_instance_and_unaddressed_source_are_rejected()
    {
        var route = await RouteAsync();
        using var other = await PostAsync(route, route.Command, route.World.Lead.Client);
        Assert.Equal(HttpStatusCode.Conflict, other.StatusCode);
        using var instance = await PostAsync(route, route.Command with { ReceiverInstanceId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.Conflict, instance.StatusCode);
        using var membership = await PostAsync(route, route.Command with { MembershipId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.Conflict, membership.StatusCode);
        var unaddressed = await Commands.SendMessageAsync(route.ProjectId, new SendMessageCommand
        { Body = "Fixed unaddressed input", ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
        EventRecord source;
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
            source = read.QueryNoTracking<EventRecord>().Single(item => item.EntityId == unaddressed.Data.MessageId && item.Type == "message.created");
        using var hidden = await PostAsync(route, route.Command with { EventId = source.EventId });
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        using var response = await fixture.Client.PostAsync($"/api/v1/projects/{route.ProjectId}/receiver-event-failures",
            new StringContent(JsonSerializer.Serialize(route.Command, HarnessJson.Options), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_previously_submitted_action_is_visible_but_cannot_be_reexecuted()
    {
        var route = await RouteAsync();
        var key = ReceiverKeys.Output(ReceiverKeys.ActionId(route.Source.EventId), 1);
        await fixture.SendCommandAsync<SendMessageResult>(route.World.Developer.Client, route.ProjectId, CommandOperations.MessagesSend,
            new SendMessageCommand { MembershipId = route.MembershipId, ClientMessageId = key, Body = "Fixed completed output" }, key);
        await ReportAsync(route);
        var view = Assert.Single(await Admin.GetReceiverEventFailuresAsync(route.ProjectId, null));
        Assert.False(view.CanRetry);
        Assert.Equal("already_submitted", view.CannotRetryReason);
    }

    [Fact]
    public async Task Historical_failure_survives_generation_change_but_only_the_new_explicit_delivery_can_write()
    {
        var route = await RouteAsync();
        var replacement = (await Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId }, fixture.Options())).Data;
        await ReportAsync(route); // The failure channel must accept the old session generation.
        var pending = Assert.Single(await Admin.GetReceiverEventFailuresAsync(route.ProjectId, null));
        Assert.False(pending.CanRetry);
        Assert.Equal("session_not_ready", pending.CannotRetryReason);
        ReceiverReportCommand previous;
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            var row = read.QueryNoTracking<ReceiverReport>().Single(item => item.ProjectId == route.ProjectId && item.MembershipId == route.MembershipId);
            previous = JsonSerializer.Deserialize<ReceiverReportCommand>(row.StateJson, HarnessJson.Options)! with
                { InstallationId = row.InstallationId, ReceiverInstanceId = row.ReceiverInstanceId, InstanceStartedAt = row.InstanceStartedAt, TtlSeconds = 90 };
        }
        var ready = previous with { Seq = 2, Workspace = previous.Workspace! with { Generation = replacement.Generation, RequestId = replacement.RequestId } };
        await fixture.SendCommandAsync<ReceiverLeaseResult>(route.World.Developer.Client, route.ProjectId, CommandOperations.ReceiversReport,
            ready, ReceiverKeys.Report(route.Command.ReceiverInstanceId, 2));
        var current = Assert.Single(await Admin.GetReceiverEventFailuresAsync(route.ProjectId, null));
        Assert.True(current.CanRetry, current.CannotRetryReason);
        var retry = (await Admin.RetryReceiverEventAsync(route.ProjectId, new RetryReceiverEventCommand
        {
            FailureId = current.FailureId, ExpectedConnectorId = current.ExpectedConnectorId,
            ExpectedReceiverInstanceId = current.ExpectedReceiverInstanceId!.Value, ExpectedGeneration = current.ExpectedGeneration
        }, fixture.Options())).Data;
        var oldKey = ReceiverKeys.Output(ReceiverKeys.ActionId(route.Source.EventId), 1);
        using var old = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId, CommandOperations.MessagesSend,
            JsonSerializer.SerializeToElement(new SendMessageCommand { MembershipId = route.MembershipId, ClientMessageId = oldKey, Body = "Fixed stale output" }, HarnessJson.Options), oldKey);
        Assert.Equal(HttpStatusCode.Conflict, old.StatusCode);
        var newKey = ReceiverKeys.Output(ReceiverKeys.ActionId(retry.RetryEventId!.Value), 1);
        await fixture.SendCommandAsync<SendMessageResult>(route.World.Developer.Client, route.ProjectId, CommandOperations.MessagesSend,
            new SendMessageCommand { MembershipId = route.MembershipId, ClientMessageId = newKey, Body = "Fixed current output" }, newKey);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ordinary_question_answers_can_continue_but_tool_approvals_require_a_fresh_question(bool approval)
    {
        var route = await RouteAsync();
        var key = ReceiverKeys.Output(ReceiverKeys.ActionId(route.Source.EventId), 1);
        var question = (await fixture.SendCommandAsync<InteractionView>(route.World.Developer.Client, route.ProjectId, CommandOperations.InteractionsCreate,
            new CreateInteractionCommand
            {
                MembershipId = route.MembershipId, Kind = approval ? "tool_approval" : "confirm", Title = "Fixed retry question",
                NativeRef = "fixed-retry-question", ExpiresInSeconds = 600,
                Action = approval ? new InteractionAction { Tool = "fixed-tool", Summary = "Fixed test action", Fingerprint = "sha256:fixed" } : null
            }, key)).Data;
        await Commands.RespondInteractionAsync(route.ProjectId, new RespondInteractionCommand
            { InteractionId = question.InteractionId, ExpectedVersion = question.Version, Decision = approval ? "approve" : "confirm" }, fixture.Options());
        EventRecord source;
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
            source = read.QueryNoTracking<EventRecord>().Single(item => item.EntityId == question.InteractionId && item.Type == "interaction.answered");
        var failed = route with { Source = source, Command = route.Command with { EventId = source.EventId } };
        await ReportAsync(failed);
        var view = Assert.Single(await Admin.GetReceiverEventFailuresAsync(route.ProjectId, null));
        Assert.Equal(!approval, view.CanRetry);
        if (approval) Assert.Equal("new_question_required", view.CannotRetryReason);
        else
        {
            var retry = (await Admin.RetryReceiverEventAsync(route.ProjectId, new RetryReceiverEventCommand
            {
                FailureId = view.FailureId, ExpectedConnectorId = view.ExpectedConnectorId,
                ExpectedReceiverInstanceId = view.ExpectedReceiverInstanceId!.Value, ExpectedGeneration = view.ExpectedGeneration
            }, fixture.Options())).Data;
            Assert.NotNull(retry.RetryEventId);
        }
    }

    [Fact]
    public async Task Literal_newline_fallback_is_connector_only_and_retries_preserve_the_stored_body()
    {
        var route = await RouteAsync();
        var key = ReceiverKeys.Output(ReceiverKeys.ActionId(route.Source.EventId), 1);
        var command = new SendMessageCommand { MembershipId = route.MembershipId, ClientMessageId = key, Body = "fixed\\n\\ntext" };
        var first = await fixture.SendCommandAsync<SendMessageResult>(route.World.Developer.Client, route.ProjectId, CommandOperations.MessagesSend, command, key);
        var replay = await fixture.SendCommandAsync<SendMessageResult>(route.World.Developer.Client, route.ProjectId, CommandOperations.MessagesSend, command, key);
        Assert.Equal(first.Data.MessageId, replay.Data.MessageId);
        var literal = await Commands.SendMessageAsync(route.ProjectId, new SendMessageCommand
            { Body = "fixed\\n\\ntext", ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        Assert.Equal("fixed\n\ntext", read.QueryNoTracking<Message>().Single(item => item.Id == first.Data.MessageId).Body);
        Assert.Equal("fixed\\n\\ntext", read.QueryNoTracking<Message>().Single(item => item.Id == literal.Data.MessageId).Body);
    }

    private async Task<Route> RouteAsync()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var invited = await Admin.InviteProjectMembersAsync(projectId, new InviteProjectMembersCommand
            { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, fixture.Options());
        var member = invited.Data.Members.Single(item => item.AgentId == world.Developer.Agent.AgentId);
        var binding = (await fixture.GetService<IQueryService>().GetMembersAsync(projectId)).Members.Single(item => item.MembershipId == member.MembershipId).Workspace!;
        var instanceId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await fixture.SendCommandAsync<ReceiverLeaseResult>(world.Developer.Client, projectId, CommandOperations.ReceiversReport,
            new ReceiverReportCommand
            {
                MembershipId = member.MembershipId, ReceiverInstanceId = instanceId, InstallationId = Guid.NewGuid(), InstanceStartedAt = now,
                Seq = 1, TtlSeconds = 90,
                Receiver = new ReceiverIdentity { Implementation = "fixed-failure-test", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
                Capabilities = new Dictionary<string, ReceiverCapability> { [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" } },
                Session = "ready", Activity = "idle", ActivitySince = now,
                Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
                Workspace = new ReceiverWorkspaceReport { Generation = binding.Generation, RequestId = binding.RequestId, State = "ready",
                    ActualPath = fixture.DataDirectory, PathKind = "windows", HostName = "fixed-test-host" }
            }, ReceiverKeys.Report(instanceId, 1));
        var input = await Commands.SendMessageAsync(projectId, new SendMessageCommand
            { Body = "Fixed retryable input", Mentions = [world.Developer.Agent.AgentId, world.Lead.Agent.AgentId], ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options());
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var source = read.QueryNoTracking<EventRecord>().Single(item => item.EntityId == input.Data.MessageId && item.Type == "message.created");
        return new Route(world, projectId, member.MembershipId, binding.BranchId!.Value, source, new ReportReceiverEventFailureCommand
        {
            MembershipId = member.MembershipId, ReceiverInstanceId = instanceId, EventId = source.EventId,
            Generation = binding.Generation, BranchId = binding.BranchId, ErrorCode = "participation_stale", Attempts = 20, FailedAt = now
        });
    }

    private Task<HttpResponseMessage> PostAsync(Route route, ReportReceiverEventFailureCommand command, HttpClient? client = null) =>
        (client ?? route.World.Developer.Client).PostAsync($"/api/v1/projects/{route.ProjectId}/receiver-event-failures",
            new StringContent(JsonSerializer.Serialize(command, HarnessJson.Options), Encoding.UTF8, "application/json"));

    private async Task<ReceiverEventFailureView> ReportAsync(Route route)
    {
        using var response = await PostAsync(route, route.Command);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("data").Deserialize<ReceiverEventFailureView>(HarnessJson.Options)!;
    }

    private sealed record Route(World World, Guid ProjectId, Guid MembershipId, Guid BranchId, EventRecord Source, ReportReceiverEventFailureCommand Command);
}
