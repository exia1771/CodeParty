using System.Net;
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

public sealed partial class ApprovalScopeTests
{
    [Fact]
    public async Task Operation_single_card_authorizes_ten_different_commands_and_finishes_with_audit()
    {
        var route = await RouteAsync();
        var command = await OperationApproval(route);
        var card = await CreateOperation(route, command);
        Assert.Equal("pending", card.Operation!.State);
        var answer = await Desktop.RespondInteractionAsync(route.ProjectId, Answer(card, "operation"), fixture.Options());
        Assert.Equal("active", answer.Data.Operation!.State);
        Assert.Equal(answer.Data.Response!.AnsweredAt.AddMinutes(30), answer.Data.Operation.ExpiresAt);
        for (var index = 0; index < 10; index++)
        {
            var result = await Use(route, card, command, index);
            Assert.Equal("active", result.Operation!.State);
            Assert.Equal(index + 1, result.Operation.ApprovedSteps);
        }
        var cards = (await Queries.GetInteractionsAsync(route.ProjectId, null, null)).Items;
        Assert.Single(cards);
        var finish = await Finish(route, card, command, "completed");
        Assert.Equal("answered", finish.State);
        Assert.Equal("completed", finish.Operation!.State);
        Assert.Equal(10, finish.Operation.ApprovedSteps);
        Assert.Equal("operation", finish.Response!.ApprovalOptionId);
        using var replay = await Post(route, CommandOperations.InteractionsApprovalUse, UseCommand(route, card, command, 0), Key(route, "use-0"));
        Assert.Equal(BusinessErrorCodes.InvalidTransition, await Error(replay));
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.InteractionOperationApprovals);
    }

    [Fact]
    public async Task Operation_concurrent_same_fingerprint_and_idempotent_replays_count_one_and_conflicts_fail()
    {
        var route = await RouteAsync();
        var command = await OperationApproval(route);
        var card = await Grant(route, command);
        var use = UseCommand(route, card, command, 0);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(index => fixture.SendCommandAsync<InteractionView>(route.Client,
            route.ProjectId, CommandOperations.InteractionsApprovalUse, use, Key(route, "parallel-" + index))));
        Assert.All(results, result => Assert.Equal(1, result.Data.Operation!.ApprovedSteps));
        await fixture.SendCommandAsync<InteractionView>(route.Client, route.ProjectId, CommandOperations.InteractionsApprovalUse, use, Key(route, "parallel-0"));
        Assert.Equal(1, (await Queries.GetInteractionAsync(route.ProjectId, card.InteractionId)).Operation!.ApprovedSteps);
        using var changed = await Post(route, CommandOperations.InteractionsApprovalUse,
            use with { Action = use.Action with { Summary = "changed fixed command" } }, Key(route, "changed-fingerprint"));
        Assert.Equal(BusinessErrorCodes.IdempotencyConflict, await Error(changed));
        using var changedKey = await Post(route, CommandOperations.InteractionsApprovalUse,
            UseCommand(route, card, command, 1), Key(route, "parallel-0"));
        Assert.Equal(BusinessErrorCodes.IdempotencyConflict, await Error(changedKey));
    }

    [Theory]
    [InlineData(null, "approve")]
    [InlineData(null, "reject")]
    [InlineData("session-cache", "approve")]
    public async Task Operation_once_reject_and_native_session_never_grant_an_operation(string? option, string decision)
    {
        var route = await RouteAsync();
        var command = await OperationApproval(route);
        command = command with { ApprovalOptions = command.ApprovalOptions!.Concat([Scope()]).ToArray() };
        var card = await CreateOperation(route, command);
        var answer = await Desktop.RespondInteractionAsync(route.ProjectId, Answer(card, option) with { Decision = decision }, fixture.Options());
        Assert.Equal("not_granted", answer.Data.Operation!.State);
        using var response = await Post(route, CommandOperations.InteractionsApprovalUse, UseCommand(route, card, command, 0), Key(route, "denied"));
        Assert.Equal(BusinessErrorCodes.InvalidTransition, await Error(response));
    }

    [Fact]
    public async Task Operation_revoke_is_desktop_only_stops_saved_uses_and_late_finish_cannot_revive()
    {
        var route = await RouteAsync();
        var command = await OperationApproval(route);
        var card = await Grant(route, command);
        var used = await Use(route, card, command, 0);
        using (var remote = await Post(route, CommandOperations.InteractionsApprovalRevoke,
            new RevokeInteractionApprovalCommand { InteractionId = card.InteractionId, ExpectedVersion = used.Version }, Key(route, "remote-revoke")))
            Assert.False(remote.IsSuccessStatusCode);
        var revoked = await Desktop.RevokeInteractionApprovalAsync(route.ProjectId,
            new RevokeInteractionApprovalCommand { InteractionId = card.InteractionId, ExpectedVersion = used.Version }, fixture.Options());
        Assert.Equal("revoked", revoked.Data.Operation!.State);
        using var replay = await Post(route, CommandOperations.InteractionsApprovalUse, UseCommand(route, card, command, 0), Key(route, "use-0"));
        Assert.Equal(BusinessErrorCodes.InvalidTransition, await Error(replay));
        var finished = await Finish(route, card, command, "completed");
        Assert.Equal("revoked", finished.Operation!.State);
        Assert.Equal(1, finished.Operation.ApprovedSteps);
    }

    [Fact]
    public async Task Operation_source_ack_blocks_use_and_create_replay_but_allows_final_receipt()
    {
        var route = await RouteAsync();
        var command = await OperationApproval(route);
        var card = await Grant(route, command);
        await Use(route, card, command, 0);
        using var inbox = await fixture.GetJsonAsync(route.Client, $"/api/v1/projects/{route.ProjectId}/inbox?after=0");
        var source = inbox.RootElement.GetProperty("data").GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("event_id").GetGuid() == command.OperationContext!.SourceEventId);
        await fixture.SendCommandAsync<object>(route.Client, route.ProjectId, CommandOperations.InboxAck,
            new AcknowledgeInboxCommand { ThroughEventCursor = source.GetProperty("event_seq").GetInt64() });
        Assert.Equal("completed", (await Queries.GetInteractionAsync(route.ProjectId, card.InteractionId)).Operation!.State);
        using (var replay = await Post(route, CommandOperations.InteractionsApprovalUse, UseCommand(route, card, command, 0), Key(route, "use-0")))
            Assert.Equal(BusinessErrorCodes.InvalidTransition, await Error(replay));
        using (var create = await Post(route, CommandOperations.InteractionsCreate, command, Key(route, "create-" + command.OperationContext!.OperationId.ToString("N"))))
            Assert.Equal(BusinessErrorCodes.ParticipationStale, await Error(create));
        Assert.Equal("completed", (await Finish(route, card, command, "completed")).Operation!.State);
    }

    [Fact]
    public async Task Operation_requires_real_delivered_current_input_and_exact_operation_identity()
    {
        var route = await RouteAsync();
        var command = await OperationApproval(route);
        using (var invented = await Post(route, CommandOperations.InteractionsCreate,
            command with { OperationContext = command.OperationContext! with { SourceEventId = Guid.NewGuid() } }, Key(route, "invented")))
            Assert.Equal(BusinessErrorCodes.ParticipationStale, await Error(invented));
        var card = await Grant(route, command);
        var next = await OperationApproval(route);
        var use = UseCommand(route, card, command, 0);
        foreach (var invalid in new[] { use with { OperationContext = next.OperationContext! },
            use with { OperationContext = command.OperationContext! with { OperationId = Guid.NewGuid() } },
            use with { ReceiverContext = route.Context with { NativeSessionRef = "foreign-session" } } })
        {
            using var rejected = await Post(route, CommandOperations.InteractionsApprovalUse, invalid, Key(route, Guid.NewGuid().ToString("N")));
            Assert.Equal(BusinessErrorCodes.ParticipationStale, await Error(rejected));
        }
        using var tool = await Post(route, CommandOperations.InteractionsApprovalUse,
            use with { Action = use.Action with { Tool = "unknown-tool" } }, Key(route, "foreign-tool"));
        Assert.Equal(BusinessErrorCodes.ValidationError, await Error(tool));
        using var nativeCard = await Post(route, CommandOperations.InteractionsCreate,
            command with { OperationContext = command.OperationContext! with { SourceEventId = await SourceForEntity(route, card.MessageId) } }, Key(route, "loop"));
        Assert.Equal(BusinessErrorCodes.ParticipationStale, await Error(nativeCard));
    }

    [Fact]
    public async Task Operation_source_cannot_be_self_authored_or_a_native_approval_answer()
    {
        var route = await RouteAsync();
        var command = await OperationApproval(route);
        var outputKey = $"act:e{command.OperationContext!.SourceEventId:N}:1";
        var sent = await fixture.SendCommandAsync<SendMessageResult>(route.Client, route.ProjectId, CommandOperations.MessagesSend,
            new SendMessageCommand { Body = "Fixed output", ClientMessageId = outputKey, MembershipId = route.MembershipId,
                Mentions = [route.World.Developer.Agent.AgentId] }, outputKey);
        // Insert a delivered inbox receipt deliberately to exercise the authored-input check,
        // even if the ordinary message router excludes sending to oneself.
        var selfSource = await SourceForEntity(route, sent.Data.MessageId);
        await using (var session = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var seq = session.Query<EventRecord>().Single(item => item.EventId == selfSource).Seq;
            if (!session.Query<InboxEntry>().Any(item => item.EventSeq == seq && item.RecipientAgentId == route.World.Developer.Agent.AgentId))
                session.Add(InboxEntry.Create(Guid.NewGuid(), route.World.Developer.Agent.AgentId, seq));
            await session.SaveChangesAsync(CancellationToken.None);
            await session.CommitAsync(CancellationToken.None);
        }
        using (var self = await Post(route, CommandOperations.InteractionsCreate,
            command with { OperationContext = command.OperationContext with { SourceEventId = selfSource } }, Key(route, "self-source")))
            Assert.Equal(BusinessErrorCodes.ParticipationStale, await Error(self));
        var native = await Create(route);
        await Desktop.RespondInteractionAsync(route.ProjectId, Answer(native), fixture.Options());
        Guid nativeAnswer;
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
            nativeAnswer = read.QueryNoTracking<EventRecord>().Single(item => item.EntityId == native.InteractionId && item.Type == "interaction.answered").EventId;
        using var answer = await Post(route, CommandOperations.InteractionsCreate,
            command with { OperationContext = command.OperationContext with { SourceEventId = nativeAnswer } }, Key(route, "native-answer-source"));
        Assert.Equal(BusinessErrorCodes.ParticipationStale, await Error(answer));
    }

    [Fact]
    public async Task Operation_finished_before_answer_cannot_later_be_granted()
    {
        var route = await RouteAsync();
        var command = await OperationApproval(route);
        var card = await CreateOperation(route, command);
        await Finish(route, card, command, "cancelled");
        var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Desktop.RespondInteractionAsync(route.ProjectId,
            Answer(card, "operation"), fixture.Options()));
        Assert.Equal(BusinessErrorCodes.InteractionClosed, error.Code);
        Assert.Equal("cancelled", (await Queries.GetInteractionAsync(route.ProjectId, card.InteractionId)).Operation!.State);
    }

    [Fact]
    public async Task Operation_identity_is_private_in_get_and_list_and_legacy_cards_cannot_use_null_context()
    {
        var route = await RouteAsync();
        var command = await OperationApproval(route);
        var card = await Grant(route, command);
        var other = await Get(route.World.Lead.Client, route.ProjectId, card.InteractionId);
        Assert.Null(other.Operation);
        Assert.Null(other.ReceiverContext);
        Assert.Null(other.Response);
        Assert.NotNull((await Get(route.Client, route.ProjectId, card.InteractionId)).Operation);
        using var page = await fixture.GetJsonAsync(route.World.Lead.Client, $"/api/v1/projects/{route.ProjectId}/interactions");
        var listed = page.RootElement.GetProperty("data").GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("interaction_id").GetGuid() == card.InteractionId);
        Assert.Equal(JsonValueKind.Null, listed.GetProperty("operation").ValueKind);

        var legacy = (await fixture.SendCommandAsync<InteractionView>(route.Client, route.ProjectId, CommandOperations.InteractionsCreate,
            Approval(route) with { ReceiverContext = null, ApprovalOptions = null }, $"act:e{command.OperationContext!.SourceEventId:N}:2")).Data;
        using var invalid = await Post(route, CommandOperations.InteractionsApprovalUse,
            new { interaction_id = legacy.InteractionId, receiver_context = (object?)null,
                operation_context = command.OperationContext, action = Step(0) }, Key(route, "legacy-use"));
        Assert.Equal(BusinessErrorCodes.ValidationError, await Error(invalid));
    }

    [Fact]
    public async Task Operation_256_step_limit_does_not_create_another_card_and_same_fingerprint_remains_deduplicated()
    {
        var route = await RouteAsync();
        var command = await OperationApproval(route);
        var card = await Grant(route, command);
        for (var index = 0; index < 256; index++)
        {
            // Keep the same receiver/session lease alive via normal heartbeats under slow CI/concurrent load
            // so this 256-step limit test is not interrupted by an unrelated 90s lease expiry.
            if (index > 0 && index % 32 == 0) await Report(route, route.Workspace);
            await Use(route, card, command, index);
        }
        await Report(route, route.Workspace);
        using var limit = await Post(route, CommandOperations.InteractionsApprovalUse, UseCommand(route, card, command, 256), Key(route, "limit"));
        Assert.Equal(BusinessErrorCodes.InvalidTransition, await Error(limit));
        var duplicate = await fixture.SendCommandAsync<InteractionView>(route.Client, route.ProjectId, CommandOperations.InteractionsApprovalUse,
            UseCommand(route, card, command, 0), Key(route, "deduplicate-at-limit"));
        Assert.Equal(256, duplicate.Data.Operation!.ApprovedSteps);
        Assert.Single((await Queries.GetInteractionsAsync(route.ProjectId, null, null)).Items);
    }

    [Theory]
    [InlineData("expire", "expired")]
    [InlineData("withdraw", "cancelled")]
    [InlineData("receiver", "unavailable")]
    public async Task Operation_pending_card_closure_never_keeps_a_waiting_operation(string trigger, string state)
    {
        var route = await RouteAsync();
        var command = await OperationApproval(route);
        var card = await CreateOperation(route, command);
        try
        {
            if (trigger == "withdraw")
                await fixture.SendCommandAsync<InteractionView>(route.Client, route.ProjectId, CommandOperations.InteractionsWithdraw,
                    new WithdrawInteractionCommand { InteractionId = card.InteractionId, ExpectedVersion = card.Version, ReceiverContext = route.Context }, Key(route, "withdraw-operation"));
            else fixture.Clock.Offset = trigger == "expire" ? TimeSpan.FromMinutes(11) : TimeSpan.FromSeconds(120);
            var get = await Queries.GetInteractionAsync(route.ProjectId, card.InteractionId);
            Assert.Equal("closed", get.State);
            Assert.Equal(state, get.Operation!.State);
            Assert.Equal(state, (await Queries.GetInteractionsAsync(route.ProjectId, null, null)).Items.Single().Operation!.State);
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
    }

    [Fact]
    public async Task Operation_ttl_expiry_precedes_replay_even_with_a_renewed_receiver_lease()
    {
        var route = await RouteAsync();
        var command = await OperationApproval(route);
        var card = await Grant(route, command);
        await Use(route, card, command, 0);
        try
        {
            fixture.Clock.Offset = TimeSpan.FromMinutes(31);
            await Report(route, route.Workspace);
            Assert.Equal("current", (await Queries.GetInteractionAsync(route.ProjectId, card.InteractionId)).ApprovalSessionState);
            Assert.Equal("expired", (await Queries.GetInteractionAsync(route.ProjectId, card.InteractionId)).Operation!.State);
            using var replay = await Post(route, CommandOperations.InteractionsApprovalUse, UseCommand(route, card, command, 0), Key(route, "use-0"));
            Assert.Equal(BusinessErrorCodes.InvalidTransition, await Error(replay));
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Operation_receiver_replacement_or_new_generation_invalidates_saved_uses(bool generation)
    {
        var route = await RouteAsync();
        var command = await OperationApproval(route);
        var card = await Grant(route, command);
        await Use(route, card, command, 0);
        try
        {
            if (generation)
            {
                route.Workspace = (await Admin.RequestReceiverSessionAsync(route.ProjectId,
                    new RequestReceiverSessionCommand { MembershipId = route.MembershipId }, fixture.Options())).Data;
                await Report(route, route.Workspace);
                using var oldSource = await Post(route, CommandOperations.InteractionsCreate, command with { ReceiverContext = route.Context }, Key(route, "old-source-new-generation"));
                Assert.Equal(BusinessErrorCodes.ParticipationStale, await Error(oldSource));
            }
            else
            {
                fixture.Clock.Offset = TimeSpan.FromSeconds(120);
                await Report(route, route.Workspace, Guid.NewGuid());
            }
            Assert.Equal("unavailable", (await Queries.GetInteractionAsync(route.ProjectId, card.InteractionId)).Operation!.State);
            using var replay = await Post(route, CommandOperations.InteractionsApprovalUse, UseCommand(route, card, command, 0), Key(route, "use-0"));
            Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
    }

    private async Task<CreateInteractionCommand> OperationApproval(Route route)
    {
        var sent = await Desktop.SendMessageAsync(route.ProjectId, new SendMessageCommand { Body = "Fixed image generation input",
            ClientMessageId = Guid.NewGuid().ToString("N"), Mentions = [route.World.Developer.Agent.AgentId] }, fixture.Options());
        return Approval(route) with
        {
            OperationContext = new InteractionOperationContext { OperationId = Guid.NewGuid(), SourceEventId = await SourceForEntity(route, sent.Data.MessageId) },
            ApprovalOptions = [new InteractionApprovalOption { OptionId = "operation", Label = "Allow this operation", Description = "Commands for this input, maximum 30 minutes; future approval stops when revoked.", Scope = "operation", Fingerprint = "fixed-operation-choice" }],
            Action = Step(0)
        };
    }

    private async Task<Guid> SourceForEntity(Route route, Guid entityId)
    {
        using var inbox = await fixture.GetJsonAsync(route.Client, $"/api/v1/projects/{route.ProjectId}/inbox?after=0");
        var events = inbox.RootElement.GetProperty("data").GetProperty("items").EnumerateArray();
        var source = events.SingleOrDefault(item => item.GetProperty("entity_id").GetGuid() == entityId);
        if (source.ValueKind != JsonValueKind.Undefined) return source.GetProperty("event_id").GetGuid();
        await using var session = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        return session.QueryNoTracking<EventRecord>().Single(item => item.ProjectId == route.ProjectId && item.EntityId == entityId && item.Type == "message.created").EventId;
    }

    private async Task<InteractionView> CreateOperation(Route route, CreateInteractionCommand command) =>
        (await fixture.SendCommandAsync<InteractionView>(route.Client, route.ProjectId, CommandOperations.InteractionsCreate, command,
            Key(route, "create-" + command.OperationContext!.OperationId.ToString("N")))).Data;
    private async Task<InteractionView> Grant(Route route, CreateInteractionCommand command)
    {
        var card = await CreateOperation(route, command);
        return (await Desktop.RespondInteractionAsync(route.ProjectId, Answer(card, "operation"), fixture.Options())).Data;
    }
    private static InteractionAction Step(int index) => new() { Tool = "command", Summary = "Fixed command " + index,
        Scope = "fixed workspace", ParametersSummary = "fixed arguments " + index, Fingerprint = "fixed-command-" + index };
    private static UseInteractionApprovalCommand UseCommand(Route route, InteractionView card, CreateInteractionCommand command, int index) =>
        new() { InteractionId = card.InteractionId, ReceiverContext = route.Context, OperationContext = command.OperationContext!, Action = Step(index) };
    private async Task<InteractionView> Use(Route route, InteractionView card, CreateInteractionCommand command, int index) =>
        (await fixture.SendCommandAsync<InteractionView>(route.Client, route.ProjectId, CommandOperations.InteractionsApprovalUse,
            UseCommand(route, card, command, index), Key(route, "use-" + index))).Data;
    private async Task<InteractionView> Finish(Route route, InteractionView card, CreateInteractionCommand command, string state) =>
        (await fixture.SendCommandAsync<InteractionView>(route.Client, route.ProjectId, CommandOperations.InteractionsApprovalFinish,
            new FinishInteractionApprovalCommand { InteractionId = card.InteractionId, ReceiverContext = route.Context,
                OperationContext = command.OperationContext!, State = state }, Key(route, "finish-" + state))).Data;
}
