using System.Net.Http.Headers;
using System.Text.Json;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Serialization;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class EventStreamTests : IClassFixture<ServerTestFixture>
{
    private readonly ServerTestFixture fixture;

    public EventStreamTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
    }

    [Fact]
    public async Task Snapshot_cursor_replays_events_after_a_later_write()
    {
        var world = await fixture.CreateWorldAsync();

        using var before = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/snapshot");
        var cursor = before.RootElement.GetProperty("data").GetProperty("event_cursor").GetInt64();

        var message = await fixture.SendCommandAsync<SendMessageResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.MessagesSend,
            new SendMessageCommand
            {
                Body = "after snapshot",
                ClientMessageId = "snapshot-" + Guid.NewGuid().ToString("N")
            });

        var stream = fixture.GetService<IEventStreamService>();
        var first = await ReadOneAsync(stream, world.Project.ProjectId, cursor);
        Assert.Equal("message.created", first.Type);
        Assert.Equal(message.Data.MessageId, first.EntityId);
        Assert.True(first.Seq > cursor);

        var replay = await ReadOneAsync(stream, world.Project.ProjectId, cursor);
        Assert.Equal(first.EventId, replay.EventId);
        Assert.Equal(first.Seq, replay.Seq);

        using var after = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/snapshot");
        var data = after.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("event_cursor").GetInt64() > cursor);
        Assert.Contains(
            data.GetProperty("recent_messages").EnumerateArray(),
            item => item.GetProperty("message_id").GetGuid() == message.Data.MessageId);
    }

    [Fact]
    public async Task External_sse_replays_persisted_events_with_ids()
    {
        var world = await fixture.CreateWorldAsync();

        using var before = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/snapshot");
        var cursor = before.RootElement.GetProperty("data").GetProperty("event_cursor").GetInt64();

        var message = await fixture.SendCommandAsync<SendMessageResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.MessagesSend,
            new SendMessageCommand
            {
                Body = "sse event",
                ClientMessageId = "sse-" + Guid.NewGuid().ToString("N")
            });

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/v1/projects/{world.Project.ProjectId}/events");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", world.Lead.Token);
        request.Headers.Add("Last-Event-ID", cursor.ToString(System.Globalization.CultureInfo.InvariantCulture));

        using var response = await world.Lead.Client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellation.Token);

        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        await using var body = await response.Content.ReadAsStreamAsync(cancellation.Token);
        using var reader = new StreamReader(body);

        string? idLine = null;
        string? eventLine = null;
        string? dataLine = null;
        while (!cancellation.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellation.Token);
            if (line is null)
            {
                break;
            }

            if (line.StartsWith("id:", StringComparison.Ordinal))
            {
                idLine = line;
            }
            else if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                eventLine = line;
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                dataLine = line;
                break;
            }
        }

        Assert.NotNull(idLine);
        Assert.Equal("event: message.created", eventLine);
        Assert.NotNull(dataLine);

        var json = dataLine!["data:".Length..];
        using var document = JsonDocument.Parse(json);
        Assert.Equal(message.Data.MessageId, document.RootElement.GetProperty("entity_id").GetGuid());
        Assert.True(document.RootElement.GetProperty("seq").GetInt64() > cursor);
    }

    private static async Task<ProjectEventView> ReadOneAsync(
        IEventStreamService stream,
        Guid projectId,
        long after)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var projectEvent in stream.ReadAsync(projectId, after, cancellation.Token))
        {
            return projectEvent;
        }

        throw new InvalidOperationException("The event stream ended without an event.");
    }
}
