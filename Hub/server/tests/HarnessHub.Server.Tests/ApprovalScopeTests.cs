using System.Net;
using System.Text.Json;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>Actual SQLite/HTTP native control requests and desktop-only scope choices.</summary>
public sealed partial class ApprovalScopeTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private ICommandService Desktop => fixture.GetService<ICommandService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Native_control_card_works_in_nonzero_generation_and_deduplicates_without_weakening_model_fence()
    {
        var route = await RouteAsync();
        var command = Approval(route);
        var key = Key(route, "permission-fixed");
        var first = await fixture.SendCommandAsync<InteractionView>(route.Client, route.ProjectId,
            CommandOperations.InteractionsCreate, command, key);
        var replay = await fixture.SendCommandAsync<InteractionView>(route.Client, route.ProjectId,
            CommandOperations.InteractionsCreate, command, key);
        Assert.Equal(first.Data.InteractionId, replay.Data.InteractionId);
        Assert.Equal("current", first.Data.ApprovalSessionState);
        Assert.Single((await Queries.GetInteractionsAsync(route.ProjectId, null, null)).Items);

        foreach (var legacyKey in new[] { "dsh-perm-fixed", "codex-perm-fixed" })
        {
            using var old = await Post(route, CommandOperations.InteractionsCreate,
                command with { ReceiverContext = null, ApprovalOptions = null }, legacyKey);
            Assert.Equal(BusinessErrorCodes.ParticipationStale, await Error(old));
        }

        using var model = await Post(route, CommandOperations.MessagesSend,
            new SendMessageCommand { Body = "Fixed reply", MembershipId = route.MembershipId, ClientMessageId = "fixed" }, Key(route, "model-output"));
        Assert.Equal(BusinessErrorCodes.ParticipationStale, await Error(model));
        using var wrongKey = await Post(route, CommandOperations.InteractionsCreate, command, "codex-perm-fixed");
        Assert.Equal(BusinessErrorCodes.ValidationError, await Error(wrongKey));
    }

    [Fact]
    public async Task Session_choice_is_saved_and_redacted_and_once_remains_once()
    {
        var route = await RouteAsync();
        var card = await Create(route);
        var answer = await Desktop.RespondInteractionAsync(route.ProjectId,
            Answer(card, "session-cache"), fixture.Options());
        Assert.Equal("session-cache", answer.Data.Response!.ApprovalOptionId);
        Assert.Equal("approve", answer.Data.Response.Decision);
        Assert.Equal("pending_delivery", answer.Data.DeliveryState);
        Assert.Equal(route.Context, answer.Data.ReceiverContext);
        var own = await Get(route.Client, route.ProjectId, card.InteractionId);
        Assert.Equal("session-cache", own.Response!.ApprovalOptionId);
        Assert.Equal("native_session", Assert.Single(own.ApprovalOptions).Scope);
        var other = await Get(route.World.Lead.Client, route.ProjectId, card.InteractionId);
        Assert.Null(other.Response);
        Assert.Null(other.NativeRef);
        Assert.Null(other.ReceiverContext);

        var once = await Create(route);
        var oneAnswer = await Desktop.RespondInteractionAsync(route.ProjectId, Answer(once), fixture.Options());
        Assert.Null(oneAnswer.Data.Response!.ApprovalOptionId);
        var onceDelivery = await fixture.SendCommandAsync<InteractionView>(route.Client, route.ProjectId, CommandOperations.InteractionsDelivery,
            new ReportInteractionDeliveryCommand { InteractionId = once.InteractionId, State = "applied", ReceiverContext = route.Context }, Key(route, "once-delivery"));
        Assert.Equal("applied", onceDelivery.Data.DeliveryState);
        Assert.Null(onceDelivery.Data.Response!.ApprovalOptionId);
    }

    [Fact]
    public async Task Scope_options_are_explicit_bounded_and_cannot_be_forged_or_used_for_reject()
    {
        var route = await RouteAsync();
        var valid = Approval(route);
        foreach (var bad in new[]
        {
            valid with { ReceiverContext = null },
            valid with { Kind = "confirm", Action = null },
            valid with { ApprovalOptions = Enumerable.Repeat(Scope(), 5).ToArray() },
            valid with { ApprovalOptions = [Scope(), Scope()] },
            valid with { ApprovalOptions = [Scope() with { Description = "" }] },
            valid with { ApprovalOptions = [Scope() with { Fingerprint = "bad fingerprint" }] }
        })
        {
            using var response = await Post(route, CommandOperations.InteractionsCreate, bad, Key(route, Guid.NewGuid().ToString("N")));
            Assert.False(response.IsSuccessStatusCode);
        }
        using (var global = await Post(route, CommandOperations.InteractionsCreate,
            valid with { ApprovalOptions = [Scope() with { Scope = "global" }] }, Key(route, "global")))
            Assert.Equal(BusinessErrorCodes.UnsupportedCapability, await Error(global));
        var card = await Create(route);
        foreach (var badAnswer in new[] { Answer(card, "unknown"), Answer(card, "session-cache") with { Decision = "reject" } })
        {
            var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Desktop.RespondInteractionAsync(route.ProjectId, badAnswer, fixture.Options()));
            Assert.Equal(BusinessErrorCodes.ValidationError, error.Code);
        }
        Assert.Equal("pending", (await Queries.GetInteractionAsync(route.ProjectId, card.InteractionId)).State);
    }

    [Fact]
    public async Task Context_is_required_on_withdraw_and_delivery_and_must_match_the_original_native_session()
    {
        var route = await RouteAsync();
        var card = await Create(route);
        foreach (var receiver in new[] { null, route.Context with { NativeSessionRef = "different-native-session" } })
        {
            using var invalid = await Post(route, CommandOperations.InteractionsWithdraw,
                new WithdrawInteractionCommand { InteractionId = card.InteractionId, ExpectedVersion = card.Version, ReceiverContext = receiver }, Key(route, "invalid-" + Guid.NewGuid().ToString("N")));
            Assert.Equal(BusinessErrorCodes.ParticipationStale, await Error(invalid));
        }
        var withdrawn = await fixture.SendCommandAsync<InteractionView>(route.Client, route.ProjectId, CommandOperations.InteractionsWithdraw,
            new WithdrawInteractionCommand { InteractionId = card.InteractionId, ExpectedVersion = card.Version, ReceiverContext = route.Context }, Key(route, "withdraw"));
        Assert.Equal("withdrawn", withdrawn.Data.CloseReason);

        var answered = await Create(route);
        await Desktop.RespondInteractionAsync(route.ProjectId, Answer(answered, "session-cache"), fixture.Options());
        using (var missing = await Post(route, CommandOperations.InteractionsDelivery,
            new ReportInteractionDeliveryCommand { InteractionId = answered.InteractionId, State = "applied" }, Key(route, "missing-context")))
            Assert.Equal(BusinessErrorCodes.ParticipationStale, await Error(missing));
        var delivery = new ReportInteractionDeliveryCommand { InteractionId = answered.InteractionId, State = "received", ReceiverContext = route.Context };
        await fixture.SendCommandAsync<InteractionView>(route.Client, route.ProjectId, CommandOperations.InteractionsDelivery, delivery, Key(route, "received"));
        var applied = await fixture.SendCommandAsync<InteractionView>(route.Client, route.ProjectId, CommandOperations.InteractionsDelivery,
            delivery with { State = "applied" }, Key(route, "applied"));
        Assert.Equal("applied", applied.Data.DeliveryState);
        using var foreign = await fixture.PostCommandRawAsync(route.World.Lead.Client, route.ProjectId, CommandOperations.InteractionsDelivery,
            JsonSerializer.SerializeToElement(delivery, HarnessJson.Options), Key(route, "foreign"));
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
    }

    [Fact]
    public async Task Generation_change_closes_pending_and_fences_old_replays_while_preserving_answer_audit()
    {
        var route = await RouteAsync();
        var createKey = Key(route, "replay-create");
        var command = Approval(route);
        var answered = (await fixture.SendCommandAsync<InteractionView>(route.Client, route.ProjectId, CommandOperations.InteractionsCreate, command, createKey)).Data;
        await Desktop.RespondInteractionAsync(route.ProjectId, Answer(answered, "session-cache"), fixture.Options());
        var pending = await Create(route);
        var next = (await Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId, ExpectedGeneration = route.Context.SessionGeneration }, fixture.Options())).Data;
        var closed = await Queries.GetInteractionAsync(route.ProjectId, pending.InteractionId);
        Assert.Equal("closed", closed.State);
        Assert.Equal("session_changed", closed.CloseReason);
        Assert.Equal("ended", closed.ApprovalSessionState);
        var history = await Queries.GetInteractionAsync(route.ProjectId, answered.InteractionId);
        Assert.Equal("answered", history.State);
        Assert.Equal("session-cache", history.Response!.ApprovalOptionId);
        Assert.Equal("ended", history.ApprovalSessionState);
        using (var replay = await Post(route, CommandOperations.InteractionsCreate, command, createKey))
            Assert.Equal(BusinessErrorCodes.ParticipationStale, await Error(replay));
        using (var delivery = await Post(route, CommandOperations.InteractionsDelivery,
            new ReportInteractionDeliveryCommand { InteractionId = answered.InteractionId, State = "applied", ReceiverContext = route.Context }, Key(route, "late-applied")))
            Assert.Equal(BusinessErrorCodes.ParticipationStale, await Error(delivery));
        var late = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Desktop.RespondInteractionAsync(route.ProjectId, Answer(pending), fixture.Options()));
        Assert.Equal(BusinessErrorCodes.InteractionClosed, late.Code);
        var oldReset = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId, ExpectedGeneration = route.Context.SessionGeneration }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ParticipationStale, oldReset.Code);
        Assert.Equal(next.Generation, (await Queries.GetMembersAsync(route.ProjectId)).Members.Single(item => item.MembershipId == route.MembershipId).Workspace!.Generation);
    }

    [Fact]
    public async Task Expired_or_replaced_receiver_cannot_replay_native_success_or_answer_pending_cards()
    {
        var route = await RouteAsync();
        var command = Approval(route);
        var key = Key(route, "lease-replay");
        var created = (await fixture.SendCommandAsync<InteractionView>(route.Client, route.ProjectId, CommandOperations.InteractionsCreate, command, key)).Data;
        try
        {
            fixture.Clock.Offset = TimeSpan.FromSeconds(120);
            var closed = await Queries.GetInteractionAsync(route.ProjectId, created.InteractionId);
            Assert.Equal("receiver_unavailable", closed.CloseReason);
            Assert.Equal("unavailable", closed.ApprovalSessionState);
            using (var replay = await Post(route, CommandOperations.InteractionsCreate, command, key))
                Assert.Equal(BusinessErrorCodes.ParticipationStale, await Error(replay));
            var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Desktop.RespondInteractionAsync(route.ProjectId, Answer(created), fixture.Options()));
            Assert.Equal(BusinessErrorCodes.InteractionClosed, error.Code);
            var replacement = Guid.NewGuid();
            await Report(route, route.Workspace, replacement);
            using var stale = await Post(route, CommandOperations.InteractionsCreate, command, key);
            Assert.Equal(BusinessErrorCodes.ParticipationStale, await Error(stale));
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
    }

    [Fact]
    public async Task Permission_downgrade_or_connector_revocation_blocks_a_pending_scope_answer()
    {
        foreach (var revokeConnector in new[] { false, true })
        {
            var route = await RouteAsync();
            var pending = await Create(route);
            if (revokeConnector) await Admin.RevokeConnectorAsync(route.World.Developer.Connector.ConnectorId, fixture.Options());
            else await Admin.UpdateAgentAsync(route.World.Developer.Agent.AgentId, new UpdateAgentCommand
            {
                ExpectedVersion = route.World.Developer.Agent.Version,
                Permissions = ["messages.send"]
            }, fixture.Options());
            var view = await Queries.GetInteractionAsync(route.ProjectId, pending.InteractionId);
            Assert.Equal("unavailable", view.ApprovalSessionState);
            Assert.Equal("receiver_unavailable", view.CloseReason);
            var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Desktop.RespondInteractionAsync(route.ProjectId,
                Answer(pending, "session-cache"), fixture.Options()));
            Assert.Equal(BusinessErrorCodes.InteractionClosed, error.Code);
        }
    }

    [Fact]
    public async Task Approval_reset_fences_same_generation_receiver_replacement_and_requires_complete_identity()
    {
        var route = await RouteAsync();
        var reset = new RequestReceiverSessionCommand { MembershipId = route.MembershipId, ExpectedGeneration = route.Context.SessionGeneration,
            ExpectedConnectorId = route.World.Developer.Connector.ConnectorId, ExpectedReceiverInstanceId = route.InstanceId };
        foreach (var incomplete in new[] { reset with { ExpectedGeneration = null }, reset with { ExpectedConnectorId = null },
            reset with { ExpectedReceiverInstanceId = null }, reset with { ExpectedReceiverInstanceId = Guid.Empty } })
        {
            var invalid = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverSessionAsync(route.ProjectId, incomplete, fixture.Options()));
            Assert.Equal(BusinessErrorCodes.ValidationError, invalid.Code);
        }
        try
        {
            fixture.Clock.Offset = TimeSpan.FromSeconds(120);
            var newInstance = Guid.NewGuid();
            await Report(route, route.Workspace, newInstance);
            var stale = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverSessionAsync(route.ProjectId, reset, fixture.Options()));
            Assert.Equal(BusinessErrorCodes.ParticipationStale, stale.Code);
            var actual = await Admin.RequestReceiverSessionAsync(route.ProjectId, reset with { ExpectedReceiverInstanceId = newInstance }, fixture.Options());
            Assert.Equal(route.Workspace.Generation + 1, actual.Data.Generation);
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
    }

    [Fact]
    public async Task Approval_reset_fences_a_new_selected_connector_even_when_generation_is_still_zero()
    {
        var route = await RouteAsync(restart: false, direct: true);
        var reset = new RequestReceiverSessionCommand { MembershipId = route.MembershipId, ExpectedGeneration = 0,
            ExpectedConnectorId = route.World.Developer.Connector.ConnectorId, ExpectedReceiverInstanceId = route.InstanceId };
        await Admin.RevokeConnectorAsync(route.World.Developer.Connector.ConnectorId, fixture.Options());
        var connector = (await Admin.CreateConnectorAsync(route.World.Developer.Agent.AgentId,
            new CreateConnectorCommand { EntryType = "http", ProjectAllowlist = [route.ProjectId] }, fixture.Options())).Data;
        var switched = await Admin.OpenDirectConversationAsync(route.World.Developer.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = connector.ConnectorId }, fixture.Options());
        Assert.Equal(route.ProjectId, switched.Data.ProjectId);
        var workspace = (await Queries.GetMembersAsync(route.ProjectId)).Members.Single(item => item.MembershipId == route.MembershipId).Workspace!;
        Assert.Equal(0, workspace.Generation);
        var stale = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverSessionAsync(route.ProjectId, reset, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ParticipationStale, stale.Code);
        var token = (await Admin.IssueAccessTokenAsync(connector.ConnectorId, new IssueAccessTokenCommand(), fixture.Options())).Data.Token;
        Assert.NotNull(token);
        using var replacementClient = fixture.CreateClient(token);
        var replacement = route with { Client = replacementClient, InstanceId = Guid.NewGuid() };
        replacement.Workspace = workspace;
        await Report(replacement, workspace);
        var actual = await Admin.RequestReceiverSessionAsync(route.ProjectId,
            reset with { ExpectedConnectorId = connector.ConnectorId, ExpectedReceiverInstanceId = replacement.InstanceId }, fixture.Options());
        Assert.Equal(1, actual.Data.Generation);
    }

    [Fact]
    public async Task Legacy_zero_generation_once_cards_keep_the_existing_wire_behavior()
    {
        var route = await RouteAsync(restart: false);
        var command = Approval(route) with { ReceiverContext = null, ApprovalOptions = null };
        var created = (await fixture.SendCommandAsync<InteractionView>(route.Client, route.ProjectId, CommandOperations.InteractionsCreate, command, "dsh-perm-fixed-zero")).Data;
        Assert.Empty(created.ApprovalOptions);
        Assert.Null(created.ReceiverContext);
        Assert.Null(created.ApprovalSessionState);
        var answer = await Desktop.RespondInteractionAsync(route.ProjectId, Answer(created), fixture.Options());
        Assert.Null(answer.Data.Response!.ApprovalOptionId);
        var applied = await fixture.SendCommandAsync<InteractionView>(route.Client, route.ProjectId, CommandOperations.InteractionsDelivery,
            new ReportInteractionDeliveryCommand { InteractionId = created.InteractionId, State = "applied" });
        Assert.Equal("applied", applied.Data.DeliveryState);
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.InteractionApprovalScopes);
    }

    private sealed record Route(World World, Guid ProjectId, Guid MembershipId, HttpClient Client, Guid InstallationId, Guid InstanceId)
    {
        public long Seq { get; set; }
        public ReceiverWorkspaceView Workspace { get; set; } = null!;
        public InteractionReceiverContext Context => new() { ReceiverInstanceId = InstanceId, SessionGeneration = Workspace.Generation,
            SessionRequestId = Workspace.RequestId, NativeSessionRef = "fixed-native-session" };
    }

    private async Task<Route> RouteAsync(bool restart = true, bool direct = false)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        if (direct)
            projectId = (await Admin.OpenDirectConversationAsync(world.Developer.Agent.AgentId,
                new OpenDirectConversationCommand { ConnectorId = world.Developer.Connector.ConnectorId }, fixture.Options())).Data.ProjectId;
        else
            await Admin.InviteProjectMembersAsync(projectId, new InviteProjectMembersCommand
            { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, fixture.Options());
        var membershipId = (await Queries.GetMembersAsync(projectId)).Members.Single(item => item.AgentId == world.Developer.Agent.AgentId).MembershipId;
        var route = new Route(world, projectId, membershipId, world.Developer.Client, Guid.NewGuid(), Guid.NewGuid());
        route.Workspace = (await Queries.GetMembersAsync(route.ProjectId)).Members.Single(item => item.MembershipId == membershipId).Workspace!;
        await Report(route, route.Workspace);
        if (restart)
        {
            route.Workspace = (await Admin.RequestReceiverSessionAsync(route.ProjectId, new RequestReceiverSessionCommand { MembershipId = membershipId }, fixture.Options())).Data;
            await Report(route, route.Workspace);
        }
        return route;
    }

    private async Task Report(Route route, ReceiverWorkspaceView workspace, Guid? replacement = null)
    {
        var instance = replacement ?? route.InstanceId;
        var seq = ++route.Seq;
        using var response = await Post(route, CommandOperations.ReceiversReport, new ReceiverReportCommand
        {
            MembershipId = route.MembershipId, InstallationId = route.InstallationId, ReceiverInstanceId = instance,
            InstanceStartedAt = fixture.Clock.UtcNow, Seq = seq, TtlSeconds = 90,
            Receiver = new ReceiverIdentity { Implementation = "fixed-receiver", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = new Dictionary<string, ReceiverCapability> { [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" } },
            Session = "ready", Activity = "idle", ActivitySince = fixture.Clock.UtcNow,
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
            Workspace = new ReceiverWorkspaceReport { Generation = workspace.Generation, RequestId = workspace.RequestId, State = "ready",
                ActualPath = "D:\\fixed-test-workspace", HostName = "fixed-test-host", PathKind = "windows" }
        }, ReceiverKeys.Report(instance, seq));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    private static InteractionApprovalOption Scope() => new() { OptionId = "session-cache", Label = "Allow matching requests this session",
        Description = "Native approval cache only; a new native session resets it.", Scope = "native_session", Fingerprint = "fixed-native-choice-sha256" };
    private static CreateInteractionCommand Approval(Route route) => new() { Kind = "tool_approval", Title = "Fixed command approval",
        NativeRef = "fixed-rpc", MembershipId = route.MembershipId, ExpiresInSeconds = 600, ReceiverContext = route.Context,
        ApprovalOptions = [Scope()], Action = new InteractionAction { Tool = "shell", Summary = "fixed command", Scope = "fixed workspace", Fingerprint = "fixed-action-sha256" } };
    private static RespondInteractionCommand Answer(InteractionView card, string? option = null) => new()
        { InteractionId = card.InteractionId, ExpectedVersion = card.Version, Decision = "approve", ApprovalOptionId = option };
    private static string Key(Route route, string suffix) => $"rcv:{route.InstanceId:D}:{suffix}";
    private Task<HttpResponseMessage> Post(Route route, string operation, object payload, string key) =>
        fixture.PostCommandRawAsync(route.Client, route.ProjectId, operation, JsonSerializer.SerializeToElement(payload, HarnessJson.Options), key);
    private async Task<InteractionView> Create(Route route) => (await fixture.SendCommandAsync<InteractionView>(route.Client, route.ProjectId,
        CommandOperations.InteractionsCreate, Approval(route), Key(route, Guid.NewGuid().ToString("N")))).Data;
    private async Task<InteractionView> Get(HttpClient client, Guid projectId, Guid id)
    {
        using var doc = await fixture.GetJsonAsync(client, $"/api/v1/projects/{projectId}/interactions/{id}");
        return doc.RootElement.GetProperty("data").Deserialize<InteractionView>(HarnessJson.Options)!;
    }
    private static async Task<string> Error(HttpResponseMessage response)
    {
        Assert.False(response.IsSuccessStatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("error").GetProperty("code").GetString()!;
    }
}
