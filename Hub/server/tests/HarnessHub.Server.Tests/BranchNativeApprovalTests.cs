using System.Net;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed partial class BranchSessionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_approval_cards_and_their_answers_stay_in_the_validated_branch(bool operation)
    {
        var route = await RouteAsync(branchSessions: true);
        var other = await CreateBranchAsync(route.ProjectId);
        var input = await SendAsync(route, "Fixed branch native input", other);
        var row = Assert.Single(await RowsAsync(route));
        await ReportAsync(route, true, [Element(row, other)]);
        var sourceId = await EventIdAsync(route.ProjectId, input);
        var command = NativeApproval(route, row, operation ? sourceId : null) with { ActivitySourceEventId = sourceId };
        var card = (await fixture.SendCommandAsync<InteractionView>(route.World.Developer.Client, route.ProjectId,
            CommandOperations.InteractionsCreate, command, NativeKey(route, "create"))).Data;
        Assert.Equal(other, (await Queries.GetMessageAsync(route.ProjectId, card.MessageId)).BranchId);
        Assert.Equal("current", card.ApprovalSessionState);
        Assert.Equal(command.ReceiverContext, card.ReceiverContext);
        var replay = await fixture.SendCommandAsync<InteractionView>(route.World.Developer.Client, route.ProjectId,
            CommandOperations.InteractionsCreate, command, NativeKey(route, "create"));
        Assert.Equal(card.InteractionId, replay.Data.InteractionId);
        var attributionQuery = new ActivityAttributionQuery { MessageIds = [card.MessageId] };
        var attribution = Assert.Single((await Admin.GetActivityAttributionsAsync(route.ProjectId, other, attributionQuery)).Messages);
        Assert.Equal(sourceId, attribution.Attribution.SourceEventId);
        Assert.Equal(input, attribution.Attribution.AnchorMessageId);
        Assert.Empty((await Admin.GetActivityAttributionsAsync(route.ProjectId, route.Binding.BranchId!.Value, attributionQuery)).Messages);

        var answered = (await Commands.RespondInteractionAsync(route.ProjectId, new RespondInteractionCommand
        {
            InteractionId = card.InteractionId, ExpectedVersion = card.Version, Decision = operation ? "approve" : "reject",
            ApprovalOptionId = operation ? "operation" : null
        }, fixture.Options())).Data;
        Assert.Equal(operation ? "active" : null, answered.Operation?.State);
        await AssertInteractionDeliveryAsync(route, card.InteractionId, "interaction.answered");
        if (operation)
        {
            var used = await fixture.SendCommandAsync<InteractionView>(route.World.Developer.Client, route.ProjectId,
                CommandOperations.InteractionsApprovalUse, new UseInteractionApprovalCommand
                {
                    InteractionId = card.InteractionId, ReceiverContext = command.ReceiverContext!,
                    OperationContext = command.OperationContext!, Action = command.Action!
                }, NativeKey(route, "use"));
            Assert.Equal(1, used.Data.Operation!.ApprovedSteps);
            var finished = await fixture.SendCommandAsync<InteractionView>(route.World.Developer.Client, route.ProjectId,
                CommandOperations.InteractionsApprovalFinish, new FinishInteractionApprovalCommand
                {
                    InteractionId = card.InteractionId, ReceiverContext = command.ReceiverContext!,
                    OperationContext = command.OperationContext!, State = "completed"
                }, NativeKey(route, "finish"));
            Assert.Equal("completed", finished.Data.Operation!.State);
        }
        Assert.Equal(other, (await Queries.GetMessageAsync(route.ProjectId, card.MessageId)).BranchId);
        Assert.Single((await Queries.GetInteractionsAsync(route.ProjectId, null, null)).Items);
        Assert.Equal(attribution, Assert.Single((await Admin.GetActivityAttributionsAsync(route.ProjectId, other, attributionQuery)).Messages));
    }

    [Fact]
    public async Task A_legacy_card_without_receiver_context_is_fenced_out_of_an_open_branch_session()
    {
        // Generation 0 on the member is not enough: an open branch session already fences the
        // legacy no-context key, so a receiver that cannot verify its scope must not issue one.
        var route = await RouteAsync(branchSessions: true);
        var other = await CreateBranchAsync(route.ProjectId);
        await SendAsync(route, "Fixed branch input", other);
        var row = Assert.Single(await RowsAsync(route));
        await ReportAsync(route, true, [Element(row, other)]);
        var legacy = NativeApproval(route, row) with { ReceiverContext = null, ApprovalOptions = null };
        using var response = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId,
            CommandOperations.InteractionsCreate, JsonSerializer.SerializeToElement(legacy, HarnessJson.Options), "codex-perm-branch-legacy");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(BusinessErrorCodes.ParticipationStale,
            json.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Empty((await Queries.GetInteractionsAsync(route.ProjectId, null, null)).Items);
    }

    [Fact]
    public async Task Native_operation_cannot_borrow_an_input_from_another_open_branch()
    {
        var route = await RouteAsync(branchSessions: true);
        var baseInput = await SendAsync(route, "Fixed base input", route.Binding.BranchId);
        var other = await CreateBranchAsync(route.ProjectId);
        await SendAsync(route, "Fixed branch input", other);
        var row = Assert.Single(await RowsAsync(route));
        await ReportAsync(route, true, [Element(row, other)]);
        using var invalid = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId,
            CommandOperations.InteractionsCreate, JsonSerializer.SerializeToElement(
                NativeApproval(route, row, await EventIdAsync(route.ProjectId, baseInput)), HarnessJson.Options), NativeKey(route, "cross-source"));
        Assert.Equal(HttpStatusCode.Conflict, invalid.StatusCode);
        Assert.Empty((await Queries.GetInteractionsAsync(route.ProjectId, null, null)).Items);
    }

    [Fact]
    public async Task Native_base_approval_omitting_branch_id_stays_in_its_pinned_branch_after_primary_switch()
    {
        var route = await RouteAsync(branchSessions: true);
        var original = route.Binding.BranchId!.Value;
        var other = await CreateBranchAsync(route.ProjectId);
        await SendAsync(route, "Fixed other input", other);
        await ReportAsync(route, true, [Element(Assert.Single(await RowsAsync(route)), other)]);
        var view = await Queries.GetConversationBranchesAsync(route.ProjectId);
        await Admin.SwitchConversationBranchAsync(route.ProjectId, new SwitchConversationBranchCommand
        { BranchId = other, ExpectedActiveBranchId = view.ActiveBranchId, ExpectedBranchRevision = view.BranchRevision }, fixture.Options());
        var command = NativeApproval(route, null);
        var card = (await fixture.SendCommandAsync<InteractionView>(route.World.Developer.Client, route.ProjectId,
            CommandOperations.InteractionsCreate, command, NativeKey(route, "pinned-base"))).Data;
        Assert.Null(card.ReceiverContext!.BranchId);
        Assert.Equal(original, (await Queries.GetMessageAsync(route.ProjectId, card.MessageId)).BranchId);
    }

    [Fact]
    public async Task Native_approval_rejects_old_generations_and_closed_sessions_before_idempotent_replay()
    {
        var route = await RouteAsync(branchSessions: true);
        var other = await CreateBranchAsync(route.ProjectId);
        await SendAsync(route, "Fixed branch input", other);
        var row = Assert.Single(await RowsAsync(route));
        await ReportAsync(route, true, [Element(row, other)]);
        var command = NativeApproval(route, row);
        var key = NativeKey(route, "current");
        var card = await fixture.SendCommandAsync<InteractionView>(route.World.Developer.Client, route.ProjectId,
            CommandOperations.InteractionsCreate, command, key);
        foreach (var changed in new[]
        {
            command with { ReceiverContext = command.ReceiverContext! with { SessionGeneration = row.SessionGeneration + 1 } },
            command with { ReceiverContext = command.ReceiverContext! with { BranchId = Guid.NewGuid() } }
        })
        {
            using var stale = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId,
                CommandOperations.InteractionsCreate, JsonSerializer.SerializeToElement(changed, HarnessJson.Options), NativeKey(route, Guid.NewGuid().ToString("N")));
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        }
        await Admin.CloseBranchSessionsForRestartAsync();
        using var replay = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId,
            CommandOperations.InteractionsCreate, JsonSerializer.SerializeToElement(command, HarnessJson.Options), key);
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
        using var closedBase = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId,
            CommandOperations.InteractionsCreate, JsonSerializer.SerializeToElement(NativeApproval(route, null), HarnessJson.Options), NativeKey(route, "closed-base"));
        // The generation-zero base is not automatically closed at restart. Close
        // it explicitly below before checking the omitted-branch control path.
        Assert.Equal(HttpStatusCode.OK, closedBase.StatusCode);
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            write.Query<ProjectMember>().Single(item => item.ProjectId == route.ProjectId && item.MembershipId == route.MembershipId)
                .CloseSession(RouteSessionCloseReasons.User, fixture.Clock.UtcNow);
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        using var endedBase = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId,
            CommandOperations.InteractionsCreate, JsonSerializer.SerializeToElement(NativeApproval(route, null), HarnessJson.Options), NativeKey(route, "ended-base"));
        Assert.Equal(HttpStatusCode.Conflict, endedBase.StatusCode);
        Assert.Equal("closed", (await Queries.GetInteractionAsync(route.ProjectId, card.Data.InteractionId)).State);
    }

    [Fact]
    public async Task Background_native_approval_expiry_notifies_its_requester_without_putting_a_card_in_primary()
    {
        var route = await RouteAsync(branchSessions: true);
        var other = await CreateBranchAsync(route.ProjectId);
        await SendAsync(route, "Fixed branch input", other);
        var row = Assert.Single(await RowsAsync(route));
        await ReportAsync(route, true, [Element(row, other)]);
        var command = NativeApproval(route, row) with { ExpiresInSeconds = 7200 };
        var card = (await fixture.SendCommandAsync<InteractionView>(route.World.Developer.Client, route.ProjectId,
            CommandOperations.InteractionsCreate, command, NativeKey(route, "expiry"))).Data;
        Assert.Equal(other, (await Queries.GetMessageAsync(route.ProjectId, card.MessageId)).BranchId);
        try
        {
            await Admin.SetForegroundBranchesAsync(route.ProjectId, []);
            fixture.Clock.Offset = TimeSpan.FromMinutes(11);
            await Admin.SweepBranchSessionsAsync();
            await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
            {
                var stored = read.QueryNoTracking<Interaction>().Single(item => item.Id == card.InteractionId);
                Assert.Equal("expired", stored.CloseReason);
                Assert.Equal("background_timeout", stored.CloseDetail);
            }
            await AssertInteractionDeliveryAsync(route, card.InteractionId, "interaction.closed");
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
    }

    [Fact]
    public async Task A_single_step_native_approval_obeys_only_its_own_active_turn_stop()
    {
        var route = await RouteAsync(branchSessions: true);
        var primary = await SendAsync(route, "Fixed base input", route.Binding.BranchId);
        var other = await CreateBranchAsync(route.ProjectId);
        var input = await SendAsync(route, "Fixed branch input", other);
        var row = Assert.Single(await RowsAsync(route));
        var baseTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), StartedAt = fixture.Clock.UtcNow,
            ActionId = ReceiverKeys.ActionId(await EventIdAsync(route.ProjectId, primary)) };
        var otherTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), StartedAt = fixture.Clock.UtcNow,
            ActionId = ReceiverKeys.ActionId(await EventIdAsync(route.ProjectId, input)) };
        using (var report = await ReportRawAsync(route, true, [Element(row, other) with
        {
            Activity = "responding", ActiveTurn = otherTurn,
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 1, WaitingUser = 0, Failed = 0, Unknown = 0 }
        }], baseTurn: baseTurn)) Assert.Equal(HttpStatusCode.OK, report.StatusCode);

        Task StopAsync(Guid? branch, long generation, ReceiverActiveTurn turn) => Admin.RequestReceiverTurnStopAsync(route.ProjectId,
            new RequestReceiverTurnStopCommand
            {
                MembershipId = route.MembershipId, ExpectedConnectorId = route.World.Developer.Connector.ConnectorId,
                ExpectedReceiverInstanceId = route.InstanceId, ExpectedGeneration = generation,
                ExpectedExecutionId = turn.ExecutionId, ExpectedActionId = turn.ActionId, BranchId = branch
            }, fixture.Options());

        await StopAsync(null, route.Binding.Generation, baseTurn);
        var card = await fixture.SendCommandAsync<InteractionView>(route.World.Developer.Client, route.ProjectId,
            CommandOperations.InteractionsCreate, NativeApproval(route, row), NativeKey(route, "other-while-base-stopped"));
        Assert.Equal(other, (await Queries.GetMessageAsync(route.ProjectId, card.Data.MessageId)).BranchId);
        await StopAsync(other, row.SessionGeneration, otherTurn);
        using var stopped = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId,
            CommandOperations.InteractionsCreate, JsonSerializer.SerializeToElement(NativeApproval(route, row), HarnessJson.Options), NativeKey(route, "stopped-other"));
        Assert.Equal(HttpStatusCode.Conflict, stopped.StatusCode);
    }

    [Fact]
    public async Task Native_replacement_cannot_close_another_branch_but_can_replace_its_own_old_misplaced_card()
    {
        var route = await RouteAsync(branchSessions: true);
        var baseCard = (await fixture.SendCommandAsync<InteractionView>(route.World.Developer.Client, route.ProjectId,
            CommandOperations.InteractionsCreate, NativeApproval(route, null), NativeKey(route, "replace-base"))).Data;
        var other = await CreateBranchAsync(route.ProjectId);
        await SendAsync(route, "Fixed branch input", other);
        var row = Assert.Single(await RowsAsync(route));
        await ReportAsync(route, true, [Element(row, other)]);
        var command = NativeApproval(route, row);
        using (var crossed = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId,
            CommandOperations.InteractionsCreate, JsonSerializer.SerializeToElement(command with
            { SupersedesInteractionId = baseCard.InteractionId }, HarnessJson.Options), NativeKey(route, "replace-crossed")))
        {
            Assert.Equal(HttpStatusCode.Conflict, crossed.StatusCode);
            using var json = JsonDocument.Parse(await crossed.Content.ReadAsStringAsync());
            Assert.Equal(BusinessErrorCodes.BranchConflict, json.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
        Assert.Equal("pending", (await Queries.GetInteractionAsync(route.ProjectId, baseCard.InteractionId)).State);
        var oldCard = (await fixture.SendCommandAsync<InteractionView>(route.World.Developer.Client, route.ProjectId,
            CommandOperations.InteractionsCreate, command, NativeKey(route, "replace-old"))).Data;
        // Reproduce the historical placement bug in the isolated fixture only.
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var oldMessage = write.Query<HarnessHub.Domain.Message>().Single(item => item.Id == oldCard.MessageId);
            typeof(HarnessHub.Domain.Message).GetProperty(nameof(HarnessHub.Domain.Message.BranchId))!
                .SetValue(oldMessage, route.Binding.BranchId!.Value);
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        var replacement = (await fixture.SendCommandAsync<InteractionView>(route.World.Developer.Client, route.ProjectId,
            CommandOperations.InteractionsCreate, command with { SupersedesInteractionId = oldCard.InteractionId }, NativeKey(route, "replace-same-branch"))).Data;
        Assert.Equal(other, (await Queries.GetMessageAsync(route.ProjectId, replacement.MessageId)).BranchId);
        Assert.Equal("superseded", (await Queries.GetInteractionAsync(route.ProjectId, oldCard.InteractionId)).CloseReason);
        await AssertInteractionDeliveryAsync(route, oldCard.InteractionId, "interaction.closed");
    }

    private static CreateInteractionCommand NativeApproval(Route route, BranchSession? row, Guid? source = null) => new()
    {
        Kind = InteractionKinds.ToolApproval, Title = "Fixed native approval", NativeRef = "fixed-native-request",
        MembershipId = route.MembershipId, ExpiresInSeconds = 600,
        Action = new InteractionAction { Tool = "command", Summary = "Fixed reviewed command", Scope = "Fixed workspace", Fingerprint = "fixed-step" },
        ReceiverContext = new InteractionReceiverContext
        {
            ReceiverInstanceId = route.InstanceId, SessionGeneration = row?.SessionGeneration ?? route.Binding.Generation,
            SessionRequestId = row?.SessionRequestId ?? route.Binding.RequestId, NativeSessionRef = "fixed-native-session", BranchId = row?.BranchId
        },
        OperationContext = source is { } eventId ? new InteractionOperationContext { OperationId = Guid.NewGuid(), SourceEventId = eventId } : null,
        ApprovalOptions = source is not null ? [new InteractionApprovalOption { OptionId = "operation", Label = "Fixed operation",
            Description = "Commands for this input only", Scope = "operation", Fingerprint = "fixed-operation" }] : null
    };

    private static string NativeKey(Route route, string operation) => $"rcv:{route.InstanceId:N}:{operation}";

    private async Task AssertInteractionDeliveryAsync(Route route, Guid interactionId, string type)
    {
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var record = read.QueryNoTracking<EventRecord>().Single(item => item.ProjectId == route.ProjectId && item.Type == type && item.EntityId == interactionId);
        var deliveries = read.QueryNoTracking<InboxEntry>().Where(item => item.EventSeq == record.Seq).ToList();
        var delivery = Assert.Single(deliveries);
        Assert.Equal(route.World.Developer.Agent.AgentId, delivery.RecipientAgentId);
        // The receiver routes interaction lifecycle events through its card map.
        Assert.Null(delivery.BranchId);
    }
}
