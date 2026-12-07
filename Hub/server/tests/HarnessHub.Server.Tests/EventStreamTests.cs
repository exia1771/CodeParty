using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using HarnessHub.Remote;
using Microsoft.Extensions.DependencyInjection;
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

    [Fact]
    public async Task Live_connector_and_desktop_sse_push_wake_correlate_ids_and_reconnect()
    {
        var slowPollFixture = new ServerTestFixture
        {
            ConfigureServices = services =>
            {
                var options = (HarnessHubServerOptions)services
                    .Single(d => d.ServiceType == typeof(HarnessHubServerOptions))
                    .ImplementationInstance!;
                options.EventPollMilliseconds = 10_000;
            }
        };
        await slowPollFixture.InitializeAsync();
        try
        {
            var world = await slowPollFixture.CreateWorldAsync();
            var projectId = world.Project.ProjectId;
            var branchId = world.Project.ActiveBranchId!.Value;

            using var before = await slowPollFixture.GetJsonAsync(
                world.Lead.Client,
                $"/api/v1/projects/{projectId}/snapshot");
            var cursor = before.RootElement.GetProperty("data").GetProperty("event_cursor").GetInt64();

            using var streamCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            using var connectorReq = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/projects/{projectId}/events");
            connectorReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", world.Lead.Token);
            connectorReq.Headers.Add("Last-Event-ID", cursor.ToString(CultureInfo.InvariantCulture));
            using var connectorResp = await world.Lead.Client.SendAsync(
                connectorReq, HttpCompletionOption.ResponseHeadersRead, streamCts.Token);
            Assert.True(connectorResp.IsSuccessStatusCode);
            await using var connectorBody = await connectorResp.Content.ReadAsStreamAsync(streamCts.Token);
            using var connectorReader = new StreamReader(connectorBody);

            using var desktopClient = slowPollFixture.CreateClient(ServerTestFixture.DesktopToken);
            using var desktopReq = new HttpRequestMessage(
                HttpMethod.Get,
                $"/desktop/v1/projects/{projectId}/events?after={cursor}");
            desktopReq.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
            using var desktopResp = await desktopClient.SendAsync(
                desktopReq, HttpCompletionOption.ResponseHeadersRead, streamCts.Token);
            Assert.True(desktopResp.IsSuccessStatusCode);
            await using var desktopBody = await desktopResp.Content.ReadAsStreamAsync(streamCts.Token);
            using var desktopReader = new StreamReader(desktopBody);

            await ReadConnectedAsync(connectorReader, streamCts.Token);
            await ReadConnectedAsync(desktopReader, streamCts.Token);

            // Allow both SSE iterators to finish their initial empty DB scan and park on EventNotifier.
            await Task.Delay(120, streamCts.Token);

            var root = await slowPollFixture.SendCommandAsync<SendMessageResult>(
                world.Developer.Client,
                projectId,
                CommandOperations.MessagesSend,
                new SendMessageCommand
                {
                    BranchId = branchId,
                    Body = "sse-root",
                    ClientMessageId = "sse-root-" + Guid.NewGuid().ToString("N")
                });
            var reply = await slowPollFixture.SendCommandAsync<SendMessageResult>(
                world.Reviewer!.Client,
                projectId,
                CommandOperations.MessagesSend,
                new SendMessageCommand
                {
                    BranchId = branchId,
                    ParentMessageId = root.Data.MessageId,
                    Body = "sse-reply",
                    ClientMessageId = "sse-reply-" + Guid.NewGuid().ToString("N")
                });
            var committedAt = Stopwatch.GetTimestamp();

            // Must wake far sooner than the 10s fallback poll via in-memory EventNotifier push.
            using var wakeCts = new CancellationTokenSource(TimeSpan.FromSeconds(3.5));
            var connectorEventsTask = Task.Run(async () => new[]
            {
                await ReadNextSseEventAsync(connectorReader, wakeCts.Token),
                await ReadNextSseEventAsync(connectorReader, wakeCts.Token)
            }, wakeCts.Token);
            var desktopEventsTask = Task.Run(async () => new[]
            {
                await ReadNextSseEventAsync(desktopReader, wakeCts.Token),
                await ReadNextSseEventAsync(desktopReader, wakeCts.Token)
            }, wakeCts.Token);

            var connectorEvents = await connectorEventsTask;
            var desktopEvents = await desktopEventsTask;
            var deliveredMs = (Stopwatch.GetTimestamp() - committedAt) * 1000.0 / Stopwatch.Frequency;
            Assert.True(deliveredMs < 3_500, $"Expected push wake < 3500ms against 10000ms poll, took {deliveredMs:F1}ms.");

            AssertEventMatches(connectorEvents[0], projectId, branchId, root, replyToMessageId: null);
            AssertEventMatches(connectorEvents[1], projectId, branchId, reply, replyToMessageId: root.Data.MessageId);
            AssertEventMatches(desktopEvents[0], projectId, branchId, root, replyToMessageId: null);
            AssertEventMatches(desktopEvents[1], projectId, branchId, reply, replyToMessageId: root.Data.MessageId);
            Assert.Equal(connectorEvents[0].View.EventId, desktopEvents[0].View.EventId);
            Assert.Equal(connectorEvents[1].View.EventId, desktopEvents[1].View.EventId);

            await using (var db = await slowPollFixture.GetService<IDataSessionFactory>().BeginReadAsync(streamCts.Token))
            {
                var persisted = db.QueryNoTracking<EventRecord>()
                    .Where(item => item.ProjectId == projectId && item.Seq >= root.EventCursor)
                    .OrderBy(item => item.Seq)
                    .ToList();
                Assert.Contains(persisted, item =>
                    item.Seq == root.EventCursor &&
                    item.EventId == connectorEvents[0].View.EventId &&
                    item.EntityId == root.Data.MessageId &&
                    item.CausedByCommandId == root.CommandId);
                Assert.Contains(persisted, item =>
                    item.Seq == reply.EventCursor &&
                    item.EventId == connectorEvents[1].View.EventId &&
                    item.EntityId == reply.Data.MessageId &&
                    item.CausedByCommandId == reply.CommandId);
            }

            // Close streams, commit while disconnected, and verify Last-Event-ID overrides after on reconnect.
            streamCts.Cancel();
            var offline = await slowPollFixture.SendCommandAsync<SendMessageResult>(
                world.Developer.Client,
                projectId,
                CommandOperations.MessagesSend,
                new SendMessageCommand
                {
                    BranchId = branchId,
                    Body = "sse-offline",
                    ClientMessageId = "sse-offline-" + Guid.NewGuid().ToString("N")
                });

            using var reconnectCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var reconnReq = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/projects/{projectId}/events?after=0");
            reconnReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", world.Lead.Token);
            reconnReq.Headers.Add("Last-Event-ID", reply.EventCursor.ToString(CultureInfo.InvariantCulture));
            using var reconnResp = await world.Lead.Client.SendAsync(
                reconnReq, HttpCompletionOption.ResponseHeadersRead, reconnectCts.Token);
            await using var reconnBody = await reconnResp.Content.ReadAsStreamAsync(reconnectCts.Token);
            using var reconnReader = new StreamReader(reconnBody);
            await ReadConnectedAsync(reconnReader, reconnectCts.Token);
            var replayedConnector = await ReadNextSseEventAsync(reconnReader, reconnectCts.Token);
            AssertEventMatches(replayedConnector, projectId, branchId, offline, replyToMessageId: null);

            using var remoteClient = slowPollFixture.CreateClient(ServerTestFixture.DesktopToken);
            using var remote = new RemoteServiceFactory(
                new DesktopConnectionOptions { ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken },
                remoteClient);
            var replayedDesktop = await ReadOneAsync(remote.Events, projectId, reply.EventCursor);
            Assert.Equal(offline.EventCursor, replayedDesktop.Seq);
            Assert.Equal(offline.Data.MessageId, replayedDesktop.EntityId);
        }
        finally
        {
            await slowPollFixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Open_sse_streams_close_cleanly_on_connector_revocation_and_project_archive()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        var admin = fixture.GetService<IAdminService>();
        var queries = fixture.GetService<IQueryService>();
        var snap = await queries.GetSnapshotAsync(projectId);
        var cursor = snap.EventCursor;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using var leadSseReq = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/projects/{projectId}/events");
        leadSseReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", world.Lead.Token);
        leadSseReq.Headers.Add("Last-Event-ID", cursor.ToString(CultureInfo.InvariantCulture));
        using var leadSseResp = await world.Lead.Client.SendAsync(
            leadSseReq, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        await using var leadBody = await leadSseResp.Content.ReadAsStreamAsync(cts.Token);
        using var leadReader = new StreamReader(leadBody);

        using var desktopClient = fixture.CreateClient(ServerTestFixture.DesktopToken);
        using var desktopSseReq = new HttpRequestMessage(
            HttpMethod.Get,
            $"/desktop/v1/projects/{projectId}/events?after={cursor}");
        desktopSseReq.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        using var desktopSseResp = await desktopClient.SendAsync(
            desktopSseReq, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        await using var desktopBody = await desktopSseResp.Content.ReadAsStreamAsync(cts.Token);
        using var desktopReader = new StreamReader(desktopBody);

        await ReadConnectedAsync(leadReader, cts.Token);
        await ReadConnectedAsync(desktopReader, cts.Token);

        await admin.RevokeAccessTokenAsync(world.Lead.AccessTokenId, fixture.Options(), cts.Token);
        using (var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
        {
            await WaitForStreamEofAsync(leadReader, closeCts.Token);
        }

        // Desktop stream stays open after connector token revocation and receives subsequent writes.
        var afterRevoke = await fixture.SendCommandAsync<SendMessageResult>(
            world.Developer.Client,
            projectId,
            CommandOperations.MessagesSend,
            new SendMessageCommand
            {
                Body = "still-alive-desktop",
                ClientMessageId = "alive-" + Guid.NewGuid().ToString("N")
            });
        var liveDesktopEvent = await ReadNextSseEventAsync(desktopReader, cts.Token);
        Assert.Equal(afterRevoke.EventCursor, liveDesktopEvent.View.Seq);

        using var devSseReq = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/v1/projects/{projectId}/events?after={afterRevoke.EventCursor}");
        devSseReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", world.Developer.Token);
        using var devSseResp = await world.Developer.Client.SendAsync(
            devSseReq, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        await using var devBody = await devSseResp.Content.ReadAsStreamAsync(cts.Token);
        using var devReader = new StreamReader(devBody);
        await ReadConnectedAsync(devReader, cts.Token);

        var current = (await queries.GetSnapshotAsync(projectId, cts.Token)).Project;
        await admin.ArchiveProjectAsync(
            projectId,
            new ArchiveProjectCommand { ExpectedVersion = current.Version },
            fixture.Options(),
            cts.Token);

        using var archiveCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await Task.WhenAll(
            WaitForStreamEofAsync(devReader, archiveCts.Token),
            WaitForStreamEofAsync(desktopReader, archiveCts.Token));
    }

    private static void AssertEventMatches(
        (string Id, string EventType, ProjectEventView View) sse,
        Guid projectId,
        Guid branchId,
        CommandResult<SendMessageResult> sent,
        Guid? replyToMessageId)
    {
        Assert.Equal(sent.EventCursor.ToString(CultureInfo.InvariantCulture), sse.Id);
        Assert.Equal("message.created", sse.EventType);
        Assert.NotEqual(Guid.Empty, sse.View.EventId);
        Assert.Equal(projectId, sse.View.ProjectId);
        Assert.Equal(sent.EventCursor, sse.View.Seq);
        Assert.Equal("message.created", sse.View.Type);
        Assert.Equal(sent.Data.MessageId, sse.View.EntityId);
        Assert.Equal(sent.Data.MessageId, sse.View.Payload.GetProperty("message_id").GetGuid());
        Assert.Equal(sent.Data.ThreadId, sse.View.Payload.GetProperty("thread_id").GetGuid());
        Assert.Equal(branchId, sse.View.Payload.GetProperty("branch_id").GetGuid());
        if (replyToMessageId is Guid expectedReply)
        {
            Assert.Equal(expectedReply, sse.View.Payload.GetProperty("reply_to_message_id").GetGuid());
        }
    }

    private static async Task ReadConnectedAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var sawConnected = false;
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null) throw new InvalidOperationException("The SSE stream closed before ': connected'.");
            if (line == ": connected") { sawConnected = true; continue; }
            if (line.Length == 0 && sawConnected) return;
        }
    }

    private static async Task<(string Id, string EventType, ProjectEventView View)> ReadNextSseEventAsync(
        StreamReader reader,
        CancellationToken cancellationToken)
    {
        string? id = null;
        string? eventType = null;
        string? data = null;
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null) throw new InvalidOperationException("The SSE stream closed before delivering the expected event.");
            if (line.StartsWith(":", StringComparison.Ordinal)) continue;
            if (line.Length == 0)
            {
                if (data is not null)
                {
                    var view = JsonSerializer.Deserialize<ProjectEventView>(data, HarnessJson.Options)
                        ?? throw new InvalidOperationException("The SSE event data payload was empty.");
                    return (id ?? string.Empty, eventType ?? string.Empty, view);
                }
                continue;
            }

            if (line.StartsWith("id:", StringComparison.Ordinal)) id = line["id:".Length..].Trim();
            else if (line.StartsWith("event:", StringComparison.Ordinal)) eventType = line["event:".Length..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal)) data = line["data:".Length..].Trim();
        }
    }

    private static async Task WaitForStreamEofAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        while (await reader.ReadLineAsync(cancellationToken) is not null)
        {
        }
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
