using System.Net;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed partial class BranchSessionTests
{
    [Fact]
    public async Task Steering_receipts_are_desktop_only_and_fenced_by_branch_and_directed_delivery()
    {
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.TurnSteering);
        var route = await RouteAsync(branchSessions: true);
        var projectId = route.ProjectId;
        var branch = await CreateBranchAsync(projectId);
        var send = Message("Fixed branch steer input", branch, route) with { SteerActiveTurn = true };
        var message = (await Commands.SendMessageAsync(projectId, send, fixture.Options())).Data;
        var replay = (await Commands.SendMessageAsync(projectId, send, fixture.Options())).Data;
        Assert.Equal(message.MessageId, replay.MessageId);
        await ErrorAsync(BusinessErrorCodes.IdempotencyConflict, () => Commands.SendMessageAsync(projectId,
            send with { SteerActiveTurn = null }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.ValidationError, () => Commands.SendMessageAsync(projectId,
            send with { ClientMessageId = "fixed-invalid-context-steer", ContextBranchIds = [route.Binding.BranchId!.Value] }, fixture.Options()));

        var branchEventId = await EventIdAsync(projectId, message.MessageId);
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            var source = read.QueryNoTracking<EventRecord>().Single(item => item.EventId == branchEventId);
            using var payload = JsonDocument.Parse(source.PayloadJson);
            Assert.True(payload.RootElement.GetProperty("steer_active_turn").GetBoolean());
        }
        Assert.Equal(branch, await InboxBranchAsync(route, message.MessageId));
        var branchRow = Assert.Single(await RowsAsync(route));
        var receipt = new ReceiverSteeredInput { EventId = branchEventId, MessageId = message.MessageId, ReceivedAt = fixture.Clock.UtcNow };
        using (var wrongBranch = await ReportRawAsync(route, true, baseSteeredInput: receipt))
            Assert.Equal(HttpStatusCode.Conflict, wrongBranch.StatusCode);
        using (var wrongMessage = await ReportRawAsync(route, true, [Element(branchRow, branch) with
        { SteeredInput = receipt with { MessageId = Guid.NewGuid() } }]))
            Assert.Equal(HttpStatusCode.Conflict, wrongMessage.StatusCode);

        var undirected = (await Commands.SendMessageAsync(projectId,
            Message("Fixed undirected steer input", branch) with { SteerActiveTurn = true }, fixture.Options())).Data;
        Assert.Null(await InboxBranchAsync(route, undirected.MessageId, require: false));
        var undirectedEvent = await EventIdAsync(projectId, undirected.MessageId);
        using (var missingDelivery = await ReportRawAsync(route, true, [Element(branchRow, branch) with
        { SteeredInput = receipt with { EventId = undirectedEvent, MessageId = undirected.MessageId } }]))
            Assert.Equal(HttpStatusCode.Conflict, missingDelivery.StatusCode);

        var baseMessage = (await Commands.SendMessageAsync(projectId,
            Message("Fixed base steer input", null, route) with { SteerActiveTurn = true }, fixture.Options())).Data;
        var baseReceipt = new ReceiverSteeredInput
        {
            EventId = await EventIdAsync(projectId, baseMessage.MessageId), MessageId = baseMessage.MessageId, ReceivedAt = fixture.Clock.UtcNow
        };
        var acknowledged = await fixture.SendCommandAsync<InboxAckResult>(route.World.Developer.Client, projectId, CommandOperations.InboxAck,
            new AcknowledgeInboxCommand { ThroughEventCursor = await EventSeqAsync(projectId, baseMessage.MessageId) });
        Assert.True(acknowledged.Data.AcknowledgedCount >= 2);
        using (var accepted = await ReportRawAsync(route, true, [Element(branchRow, branch) with { SteeredInput = receipt }], baseSteeredInput: baseReceipt))
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var sessions = (await Admin.GetBranchSessionsAsync(projectId)).Items.Where(item => item.MembershipId == route.MembershipId).ToArray();
        Assert.Equal(receipt, sessions.Single(item => item.BranchId == branch).SteeredInput);
        Assert.Equal(baseReceipt, sessions.Single(item => item.IsBase).SteeredInput);
        var members = (await Queries.GetMembersAsync(projectId)).Members;
        Assert.Equal(baseReceipt, members.Single(item => item.MembershipId == route.MembershipId).Receiver!.SteeredInput);
        using var harness = await fixture.GetJsonAsync(route.World.Developer.Client, $"/api/v1/projects/{projectId}/members");
        Assert.DoesNotContain("steered_input", harness.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, false, null)]
    [InlineData(false, false, null)]
    [InlineData(true, false, true)]
    [InlineData(true, true, null)]
    [InlineData(false, true, null)]
    public async Task Directed_attachment_only_messages_can_be_steered(bool image, bool fromHarness, bool? requestSteering)
    {
        var route = await RouteAsync(branchSessions: true);
        var command = Message("", null, route) with
        {
            Attachments = [FixedAttachment(image)], SteerActiveTurn = requestSteering
        };
        var sent = fromHarness
            ? await fixture.SendCommandAsync<SendMessageResult>(route.World.Lead.Client, route.ProjectId, CommandOperations.MessagesSend, command)
            : await Commands.SendMessageAsync(route.ProjectId, command, fixture.Options());
        var message = await Queries.GetMessageAsync(route.ProjectId, sent.Data.MessageId);
        Assert.Equal("", message.Body);
        Assert.Equal(image ? "image" : "file", Assert.Single(message.Attachments).Kind);
        Assert.Equal(route.Binding.BranchId, await InboxBranchAsync(route, message.MessageId));
        var eventId = await AssertAttachmentSteeringAsync(route.ProjectId, message.MessageId, expected: true);
        var receipt = new ReceiverSteeredInput { EventId = eventId, MessageId = message.MessageId, ReceivedAt = fixture.Clock.UtcNow };
        using var response = await ReportRawAsync(route, true, baseSteeredInput: receipt);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var members = (await Queries.GetMembersAsync(route.ProjectId)).Members;
        Assert.Equal(receipt, members.Single(member => member.MembershipId == route.MembershipId).Receiver!.SteeredInput);
    }

    [Fact]
    public async Task Attachments_without_directed_delivery_or_with_branch_context_follow_the_normal_queue()
    {
        var route = await RouteAsync(branchSessions: true);
        var projectId = route.ProjectId;
        var branches = await Queries.GetConversationBranchesAsync(projectId);
        var reference = await CreateBranchAsync(projectId);
        var attachment = FixedAttachment(image: false);

        var ordinary = (await Commands.SendMessageAsync(projectId,
            Message("", null) with { Attachments = [attachment] }, fixture.Options())).Data;
        Assert.Null(await InboxBranchAsync(route, ordinary.MessageId, require: false));
        await AssertAttachmentSteeringAsync(projectId, ordinary.MessageId, expected: false);

        var contextual = (await Commands.SendMessageAsync(projectId,
            Message("", branches.ActiveBranchId, route) with { Attachments = [attachment], ContextBranchIds = [reference] }, fixture.Options())).Data;
        Assert.Equal(branches.ActiveBranchId, await InboxBranchAsync(route, contextual.MessageId));
        await AssertAttachmentSteeringAsync(projectId, contextual.MessageId, expected: false);

        var optedOut = (await Commands.SendMessageAsync(projectId,
            Message("", null, route) with { Attachments = [attachment], SteerActiveTurn = false }, fixture.Options())).Data;
        await AssertAttachmentSteeringAsync(projectId, optedOut.MessageId, expected: false);
    }

    private async Task<Guid> AssertAttachmentSteeringAsync(Guid projectId, Guid messageId, bool expected)
    {
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var source = read.QueryNoTracking<EventRecord>().Single(item =>
            item.ProjectId == projectId && item.Type == "message.created" && item.EntityId == messageId);
        using var payload = JsonDocument.Parse(source.PayloadJson);
        Assert.Equal(1, payload.RootElement.GetProperty("attachment_count").GetInt32());
        Assert.Equal(expected, payload.RootElement.TryGetProperty("steer_active_turn", out var flag));
        if (expected) Assert.True(flag.GetBoolean());
        return source.EventId;
    }

    private static MessageAttachmentInput FixedAttachment(bool image) => new()
    {
        Name = image ? "generated.png" : "generated.txt",
        DataBase64 = Convert.ToBase64String(image ? MessageAttachmentTests.TinyPng(2, 2) : Encoding.UTF8.GetBytes("Fixed attachment contents"))
    };
}
