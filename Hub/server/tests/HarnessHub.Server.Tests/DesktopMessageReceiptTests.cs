using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Remote;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class DesktopMessageReceiptTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    [Fact]
    public async Task History_card_state_travels_with_the_exact_desktop_page_only_when_requested()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var project = world.Project.ProjectId;
        var created = (await fixture.SendCommandAsync<InteractionView>(world.Lead.Client, project,
            CommandOperations.InteractionsCreate, new CreateInteractionCommand
            {
                Kind = InteractionKinds.Text, Title = "Synthetic history question", NativeRef = "fixed-ref", ExpiresInSeconds = 600
            })).Data;
        var answered = await fixture.GetService<ICommandService>().RespondInteractionAsync(project,
            new RespondInteractionCommand { InteractionId = created.InteractionId, ExpectedVersion = created.Version, Text = "Fixed answer" },
            fixture.Options());

        using var client = fixture.App.GetTestClient();
        using var remote = Factory(client);
        var query = remote.Create<IQueryService>();
        var page = await query.GetMessagesAsync(project, null, null);
        var message = Assert.Single(page.Items, item => item.InteractionId == created.InteractionId);
        Assert.Equal(created.MessageId, message.DesktopInteraction?.MessageId);
        Assert.Equal(answered.Data.Version, message.DesktopInteraction?.Version);
        Assert.Equal(InteractionStates.Answered, message.DesktopInteraction?.State);
        Assert.Null(message.DesktopInteraction?.NativeRef);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/desktop/v1/rpc/queries");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
        request.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        request.Headers.Add(DesktopMessageReceipts.Header, DesktopMessageReceipts.Version);
        request.Content = JsonContent.Create(new DesktopCall
        {
            Method = DesktopProtocol.MethodKey(typeof(IQueryService).GetMethod(nameof(IQueryService.GetMessagesAsync))!),
            Arguments = [JsonSerializer.SerializeToElement(project, HarnessJson.Options),
                JsonSerializer.SerializeToElement<string?>(null), JsonSerializer.SerializeToElement<Guid?>(null)]
        }, options: HarnessJson.Options);
        using var legacy = await client.SendAsync(request);
        legacy.EnsureSuccessStatusCode();
        var envelope = await legacy.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(envelope.TryGetProperty("history_cards", out _));
        Assert.False(envelope.TryGetProperty("event_cursor", out _));

        // Message page event cursor is opt-in via X-HarnessHub-Message-Cursor and never alters public REST JSON.
        var branchId = world.Project.ActiveBranchId!.Value;
        var optedInPage = await query.GetBranchMessagesAsync(project, branchId, null, null);
        Assert.NotNull(optedInPage.EventCursor);
        Assert.True(optedInPage.EventCursor > 0);
        var serializedPage = JsonSerializer.SerializeToElement(optedInPage, HarnessJson.Options);
        Assert.False(serializedPage.TryGetProperty("event_cursor", out _));

        var timeline = await query.GetTimelineMessagesAsync(project, null, null);
        Assert.Equal(optedInPage.EventCursor, timeline.EventCursor);
        var timelineCard = Assert.Single(timeline.Items, item => item.MessageId == created.MessageId);
        Assert.Equal(answered.Data.Version, timelineCard.DesktopInteraction?.Version);

        // Batch point lookup carries ClientMessageId, DesktopInteraction cards, and the same-tx EventCursor.
        var batch = await query.GetMessagesByIdsAsync(project, [created.MessageId, Guid.NewGuid()]);
        Assert.NotNull(batch.EventCursor);
        Assert.True(batch.EventCursor >= optedInPage.EventCursor);
        var batchCard = Assert.Single(batch.Items);
        Assert.Equal(created.MessageId, batchCard.MessageId);
        Assert.Equal(answered.Data.Version, batchCard.DesktopInteraction?.Version);
        Assert.Equal(InteractionStates.Answered, batchCard.DesktopInteraction?.State);

        using var publicResponse = await world.Lead.Client.GetAsync($"/api/v1/projects/{project}/messages");
        publicResponse.EnsureSuccessStatusCode();
        var publicPage = await publicResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(publicPage.TryGetProperty("history_cards", out _));
        Assert.False(publicPage.GetProperty("data").TryGetProperty("event_cursor", out _));
        Assert.False(publicPage.TryGetProperty("event_cursor", out _));
        var publicCard = Assert.Single(publicPage.GetProperty("data").GetProperty("items").EnumerateArray(),
            item => item.GetProperty("message_id").GetGuid() == created.MessageId);
        Assert.False(publicCard.TryGetProperty("desktop_interaction", out _));
    }

    [Fact]
    public async Task Single_message_history_card_is_opt_in_and_tracks_pending_then_answered_state()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var project = world.Project.ProjectId;
        var created = (await fixture.SendCommandAsync<InteractionView>(world.Lead.Client, project,
            CommandOperations.InteractionsCreate, new CreateInteractionCommand
            {
                Kind = InteractionKinds.Text, Title = "Synthetic single card", NativeRef = "single-card-ref", ExpiresInSeconds = 600
            })).Data;

        using var client = fixture.App.GetTestClient();
        using var remote = Factory(client);
        var query = remote.Create<IQueryService>();

        var pending = await query.GetMessageAsync(project, created.MessageId);
        Assert.Equal(created.MessageId, pending.DesktopInteraction?.MessageId);
        Assert.Equal(created.InteractionId, pending.DesktopInteraction?.InteractionId);
        Assert.Equal(InteractionStates.Pending, pending.DesktopInteraction?.State);

        var answered = await fixture.GetService<ICommandService>().RespondInteractionAsync(project,
            new RespondInteractionCommand { InteractionId = created.InteractionId, ExpectedVersion = created.Version, Text = "Fixed answer" },
            fixture.Options());
        var stored = await query.GetMessageAsync(project, created.MessageId);
        Assert.Equal(answered.Data.Version, stored.DesktopInteraction?.Version);
        Assert.Equal(InteractionStates.Answered, stored.DesktopInteraction?.State);

        async Task<JsonElement> ReadAsync(bool cards)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/desktop/v1/rpc/queries");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
            request.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
            request.Headers.Add(DesktopMessageReceipts.Header, DesktopMessageReceipts.Version);
            if (cards) request.Headers.Add(DesktopMessageReceipts.HistoryCardsHeader, DesktopMessageReceipts.Version);
            request.Content = JsonContent.Create(new DesktopCall
            {
                Method = DesktopProtocol.MethodKey(typeof(IQueryService).GetMethod(nameof(IQueryService.GetMessageAsync))!),
                Arguments = [JsonSerializer.SerializeToElement(project, HarnessJson.Options),
                    JsonSerializer.SerializeToElement(created.MessageId, HarnessJson.Options)]
            }, options: HarnessJson.Options);
            using var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        var withCards = await ReadAsync(true);
        var card = withCards.GetProperty("history_cards").GetProperty(created.MessageId.ToString());
        Assert.Equal(created.InteractionId, card.GetProperty("interaction_id").GetGuid());
        Assert.Equal(created.MessageId, card.GetProperty("message_id").GetGuid());
        Assert.Equal(InteractionStates.Answered, card.GetProperty("state").GetString());
        // Card state is an envelope receipt, never a new field on the business MessageView.
        Assert.False(withCards.GetProperty("data").TryGetProperty("desktop_interaction", out _));

        var withoutCards = await ReadAsync(false);
        Assert.False(withoutCards.TryGetProperty("history_cards", out _));
        Assert.False(withoutCards.GetProperty("data").TryGetProperty("desktop_interaction", out _));
        Assert.False(withoutCards.GetProperty("data").TryGetProperty("client_message_id", out _));
    }

    [Fact]
    public async Task Legacy_history_cards_drop_multi_step_payloads()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var project = world.Project.ProjectId;
        var created = (await fixture.SendCommandAsync<InteractionView>(world.Lead.Client, project,
            CommandOperations.InteractionsCreate, new CreateInteractionCommand
            {
                Kind = InteractionKinds.MultiStep, Title = "Fixed form", NativeRef = "fixed-form", ExpiresInSeconds = 600,
                Steps =
                [
                    new() { StepId = "choice", Kind = InteractionKinds.SingleChoice, Title = "Choice",
                        Options = [new() { OptionId = "a", Label = "A" }, new() { OptionId = "b", Label = "B" }] }
                ]
            })).Data;
        _ = await fixture.GetService<ICommandService>().RespondInteractionAsync(project,
            new RespondInteractionCommand
            {
                InteractionId = created.InteractionId, ExpectedVersion = created.Version,
                StepAnswers = [new() { StepId = "choice", OptionIds = ["a"] }]
            }, fixture.Options());

        using var client = fixture.App.GetTestClient();
        async Task<JsonElement> ReadAsync(bool conversationFeatures)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/desktop/v1/rpc/queries");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
            request.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
            request.Headers.Add(DesktopMessageReceipts.Header, DesktopMessageReceipts.Version);
            request.Headers.Add(DesktopMessageReceipts.HistoryCardsHeader, DesktopMessageReceipts.Version);
            if (conversationFeatures) request.Headers.Add(DesktopProtocol.ConversationFeaturesHeader, "1");
            request.Content = JsonContent.Create(new DesktopCall
            {
                Method = DesktopProtocol.MethodKey(typeof(IQueryService).GetMethod(nameof(IQueryService.GetMessagesAsync))!),
                Arguments = [JsonSerializer.SerializeToElement(project, HarnessJson.Options),
                    JsonSerializer.SerializeToElement<string?>(null), JsonSerializer.SerializeToElement<Guid?>(null)]
            }, options: HarnessJson.Options);
            using var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        var legacy = await ReadAsync(false);
        var cards = legacy.GetProperty("history_cards");
        _ = Assert.Single(cards.EnumerateObject());
        var legacyJson = cards.GetRawText();
        Assert.DoesNotContain("\"steps\"", legacyJson);
        Assert.DoesNotContain("step_answers", legacyJson);

        var current = await ReadAsync(true);
        var currentJson = current.GetProperty("history_cards").GetRawText();
        Assert.Contains("\"steps\"", currentJson);
        Assert.Contains("step_answers", currentJson);
    }

    [Fact]
    public async Task Desktop_receipts_distinguish_identical_image_messages_and_replies()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var bytes = DesktopTransportTests.GeneratedPng(2, 2);
        async Task<(Guid Id, string ClientId)> SendAsync(Guid? parent = null)
        {
            var clientId = Guid.NewGuid().ToString("N");
            var command = new SendMessageCommand
            {
                Body = "", ClientMessageId = clientId, ParentMessageId = parent,
                Attachments = [new MessageAttachmentInput { Name = "synthetic.png", DataBase64 = Convert.ToBase64String(bytes) }]
            };
            var sent = await fixture.SendCommandAsync<SendMessageResult>(world.Lead.Client, world.Project.ProjectId,
                CommandOperations.MessagesSend, command);
            return (sent.Data.MessageId, clientId);
        }

        var first = await SendAsync();
        var second = await SendAsync();
        var reply = await SendAsync(first.Id);
        using var client = fixture.App.GetTestClient();
        using var remote = Factory(client);
        var queries = remote.Create<IQueryService>();
        var page = await queries.GetMessagesAsync(world.Project.ProjectId, null, null);
        Assert.Equal(first.ClientId, page.Items.Single(message => message.MessageId == first.Id).ClientMessageId);
        Assert.Equal(second.ClientId, page.Items.Single(message => message.MessageId == second.Id).ClientMessageId);
        Assert.DoesNotContain(page.Items, message => message.MessageId == reply.Id);
        var timeline = await queries.GetTimelineMessagesAsync(world.Project.ProjectId, world.Project.ActiveBranchId, null);
        var timelineReply = Assert.Single(timeline.Items, message => message.MessageId == reply.Id);
        Assert.Equal(reply.ClientId, timelineReply.ClientMessageId);
        Assert.Equal(first.Id, timelineReply.ReplyToMessageId);
        Assert.Equal("synthetic.png", Assert.Single(timelineReply.Attachments).Name);
        var replies = await queries.GetMessagesAsync(world.Project.ProjectId, null, first.Id);
        Assert.Equal(reply.ClientId, replies.Items.Single(message => message.MessageId == reply.Id).ClientMessageId);
        Assert.Equal(first.ClientId, (await queries.GetMessageAsync(world.Project.ProjectId, first.Id)).ClientMessageId);

        // Public business JSON keeps its original strict shape even though the in-process view has a receipt identity.
        var inProcess = await fixture.GetService<IQueryService>().GetMessageAsync(world.Project.ProjectId, first.Id);
        Assert.Equal(first.ClientId, inProcess.ClientMessageId);
        var publicJson = JsonSerializer.SerializeToElement(inProcess, HarnessJson.Options);
        Assert.False(publicJson.TryGetProperty("client_message_id", out _));
        using var response = await world.Lead.Client.GetAsync($"/api/v1/projects/{world.Project.ProjectId}/messages/{first.Id}");
        response.EnsureSuccessStatusCode();
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        Assert.False(document.RootElement.GetProperty("data").TryGetProperty("client_message_id", out _));

        // A desktop client without the capability header still receives the original MessageView, no envelope.
        using var request = new HttpRequestMessage(HttpMethod.Post, "/desktop/v1/rpc/queries");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
        request.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        request.Content = JsonContent.Create(new DesktopCall
        {
            Method = DesktopProtocol.MethodKey(typeof(IQueryService).GetMethod(nameof(IQueryService.GetMessageAsync))!),
            Arguments = [JsonSerializer.SerializeToElement(world.Project.ProjectId, HarnessJson.Options),
                JsonSerializer.SerializeToElement(first.Id, HarnessJson.Options)]
        }, options: HarnessJson.Options);
        using var legacyResponse = await client.SendAsync(request);
        legacyResponse.EnsureSuccessStatusCode();
        var legacy = await legacyResponse.Content.ReadFromJsonAsync<MessageView>(HarnessJson.Options);
        Assert.Equal(first.Id, legacy!.MessageId);
        Assert.Null(legacy.ClientMessageId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task New_remote_accepts_legacy_server_message_and_page_shapes(bool page)
    {
        var message = SyntheticMessage();
        var value = page ? JsonSerializer.SerializeToElement(new PageResult<MessageView> { Items = [message] }, HarnessJson.Options)
            : JsonSerializer.SerializeToElement(message, HarnessJson.Options);
        using var handler = new ReplyHandler(request =>
        {
            Assert.Equal(DesktopMessageReceipts.Version, request.Headers.GetValues(DesktopMessageReceipts.Header).Single());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(value, options: HarnessJson.Options) };
        });
        using var client = new HttpClient(handler);
        using var remote = Factory(client);
        var queries = remote.Create<IQueryService>();
        var read = page ? Assert.Single((await queries.GetMessagesAsync(message.ProjectId, null, null)).Items)
            : await queries.GetMessageAsync(message.ProjectId, message.MessageId);
        Assert.Equal(message.MessageId, read.MessageId);
        Assert.Null(read.ClientMessageId);
    }

    [Fact]
    public async Task Unknown_receipt_versions_fail_as_incompatible_instead_of_claiming_confirmation()
    {
        var message = SyntheticMessage();
        using var handler = new ReplyHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new DesktopMessageReadResult<MessageView>
            {
                Version = "unsupported-future-version", Data = message,
                ClientMessageIds = new Dictionary<Guid, string> { [message.MessageId] = Guid.NewGuid().ToString("N") }
            }, options: HarnessJson.Options)
        });
        using var client = new HttpClient(handler);
        using var remote = Factory(client);
        var error = await Assert.ThrowsAsync<HarnessHubBusinessException>(() =>
            remote.Create<IQueryService>().GetMessageAsync(message.ProjectId, message.MessageId));
        Assert.Equal(BusinessErrorCodes.UnsupportedContractVersion, error.Code);
    }

    private static MessageView SyntheticMessage() => new()
    {
        MessageId = Guid.NewGuid(), ProjectId = Guid.NewGuid(), ThreadId = Guid.NewGuid(),
        AuthorPrincipalId = "synthetic-user", Kind = "text", Body = "Fixed synthetic receipt", Mentions = [],
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static RemoteServiceFactory Factory(HttpClient client) => new(new DesktopConnectionOptions
    {
        ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken
    }, client);

    private sealed class ReplyHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(reply(request));
    }
}
