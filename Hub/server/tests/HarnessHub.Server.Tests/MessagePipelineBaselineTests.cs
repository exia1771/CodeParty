using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Diagnostics;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using HarnessHub.Remote;
using HarnessHub.Transports;
using HarnessHub.Transports.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace HarnessHub.Server.Tests;

public sealed class MessagePipelineBaselineTests(ServerTestFixture fixture, ITestOutputHelper output)
    : IClassFixture<ServerTestFixture>
{
    [Fact]
    public async Task Measure_sqlite_commit_sse_wake_and_point_vs_page_read_latency()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: true);
        var projectId = world.Project.ProjectId;
        var branchId = world.Project.ActiveBranchId!.Value;

        // Seed 50 root messages so 50-row page reads reflect realistic first-page weight.
        for (var i = 0; i < 50; i++)
        {
            _ = await fixture.SendCommandAsync<SendMessageResult>(
                world.Reviewer!.Client,
                projectId,
                CommandOperations.MessagesSend,
                new SendMessageCommand
                {
                    BranchId = branchId,
                    Body = $"seed-{i:D2}-" + new string('x', 120),
                    ClientMessageId = $"seed-{i}-{Guid.NewGuid():N}"
                });
        }

        using var desktopClient = fixture.App.GetTestClient();
        using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        {
            ServerUrl = "http://localhost",
            AccessToken = ServerTestFixture.DesktopToken
        }, desktopClient);
        var queries = remote.Create<IQueryService>();
        var stream = fixture.GetService<IEventStreamService>();

        var snapBefore = await queries.GetSnapshotAsync(projectId);
        var cursor = snapBefore.EventCursor;

        // Part A: In-process TestServer commit -> IEventStreamService wake -> point vs batch vs 50-row page read.
        var sendPlusInprocStreamMs = new List<double>();
        var postCommitInprocWakeMs = new List<double>();
        var pointReadMs = new List<double>();
        var batchReadMs = new List<double>();
        var pageReadMs = new List<double>();
        var totalPointMs = new List<double>();
        var totalPageMs = new List<double>();

        const int trials = 20;
        for (var i = 0; i < trials; i++)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var enumerator = stream.ReadAsync(projectId, cursor, cts.Token).GetAsyncEnumerator();
            var nextTask = enumerator.MoveNextAsync().AsTask();

            var reqStart = Stopwatch.GetTimestamp();
            var sent = await fixture.SendCommandAsync<SendMessageResult>(
                world.Reviewer!.Client,
                projectId,
                CommandOperations.MessagesSend,
                new SendMessageCommand
                {
                    BranchId = branchId,
                    Body = $"trial-{i:D2}-" + new string('y', 80),
                    ClientMessageId = $"trial-{i}-{Guid.NewGuid():N}"
                });
            var postReturn = Stopwatch.GetTimestamp();

            ProjectEventView? created = null;
            while (await nextTask)
            {
                var current = enumerator.Current;
                cursor = current.Seq;
                if (current.Type == "message.created" && current.EntityId == sent.Data.MessageId)
                {
                    created = current;
                    break;
                }
                nextTask = enumerator.MoveNextAsync().AsTask();
            }
            var inprocWake = Stopwatch.GetTimestamp();
            Assert.NotNull(created);

            var t0 = Stopwatch.GetTimestamp();
            var single = await queries.GetMessageAsync(projectId, sent.Data.MessageId);
            var t1 = Stopwatch.GetTimestamp();
            Assert.Equal(sent.Data.MessageId, single.MessageId);

            var tb0 = Stopwatch.GetTimestamp();
            var batch = await queries.GetMessagesByIdsAsync(projectId, [sent.Data.MessageId]);
            var tb1 = Stopwatch.GetTimestamp();
            Assert.Single(batch.Items, m => m.MessageId == sent.Data.MessageId);
            Assert.NotNull(batch.EventCursor);

            var t2 = Stopwatch.GetTimestamp();
            var page = await queries.GetBranchMessagesAsync(projectId, branchId, null, null);
            var t3 = Stopwatch.GetTimestamp();
            Assert.Contains(page.Items, m => m.MessageId == sent.Data.MessageId);
            Assert.NotNull(page.EventCursor);

            sendPlusInprocStreamMs.Add(ElapsedMs(reqStart, inprocWake));
            postCommitInprocWakeMs.Add(Math.Max(0, ElapsedMs(postReturn, inprocWake)));
            pointReadMs.Add(ElapsedMs(t0, t1));
            batchReadMs.Add(ElapsedMs(tb0, tb1));
            pageReadMs.Add(ElapsedMs(t2, t3));
            totalPointMs.Add(ElapsedMs(reqStart, inprocWake) + ElapsedMs(t0, t1));
            totalPageMs.Add(ElapsedMs(reqStart, inprocWake) + ElapsedMs(t2, t3));
        }

        // Part B: Real HTTP SSE (/api/v1/projects/{id}/events) over TestServer streaming transport -> point read.
        var httpSsePostToEventMs = new List<double>();
        var httpSsePointTotalMs = new List<double>();
        using var sseConnectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var sseReq = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/projects/{projectId}/events");
        sseReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", world.Lead.Token);
        sseReq.Headers.Add("Last-Event-ID", cursor.ToString(CultureInfo.InvariantCulture));
        using var sseResp = await world.Lead.Client.SendAsync(sseReq, HttpCompletionOption.ResponseHeadersRead, sseConnectTimeout.Token);
        Assert.True(sseResp.IsSuccessStatusCode);
        await using var sseBody = await sseResp.Content.ReadAsStreamAsync(sseConnectTimeout.Token);
        sseConnectTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
        using var sseReader = new StreamReader(sseBody);

        const int sseTrials = 10;
        for (var i = 0; i < sseTrials; i++)
        {
            var sent = await fixture.SendCommandAsync<SendMessageResult>(
                world.Reviewer!.Client,
                projectId,
                CommandOperations.MessagesSend,
                new SendMessageCommand
                {
                    BranchId = branchId,
                    Body = $"http-sse-{i:D2}-" + new string('z', 80),
                    ClientMessageId = $"http-sse-{i}-{Guid.NewGuid():N}"
                });
            var committedAt = Stopwatch.GetTimestamp();

            // Bound each receive independently so earlier samples cannot use up its deadline.
            using var receiveTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Guid? receivedEntity = null;
            string? currentEventType = null;
            while (!receiveTimeout.IsCancellationRequested)
            {
                var line = await sseReader.ReadLineAsync(receiveTimeout.Token);
                if (line is null) break;
                if (line.StartsWith("event:", StringComparison.Ordinal))
                    currentEventType = line["event:".Length..].Trim();
                else if (line.StartsWith("data:", StringComparison.Ordinal) && currentEventType == "message.created")
                {
                    using var doc = JsonDocument.Parse(line["data:".Length..]);
                    var entityId = doc.RootElement.GetProperty("entity_id").GetGuid();
                    if (entityId == sent.Data.MessageId)
                    {
                        receivedEntity = entityId;
                        break;
                    }
                }
            }
            var sseLineArrived = Stopwatch.GetTimestamp();
            Assert.Equal(sent.Data.MessageId, receivedEntity);

            var pt0 = Stopwatch.GetTimestamp();
            var fetched = await queries.GetMessageAsync(projectId, sent.Data.MessageId);
            var pt1 = Stopwatch.GetTimestamp();
            Assert.Equal(sent.Data.MessageId, fetched.MessageId);

            httpSsePostToEventMs.Add(ElapsedMs(committedAt, sseLineArrived));
            httpSsePointTotalMs.Add(ElapsedMs(committedAt, sseLineArrived) + ElapsedMs(pt0, pt1));
        }

        output.WriteLine(
            $"STAGE2 SERVER METRICS (inproc N={trials}, seed=50): " +
            $"req+inproc_stream(p50={Pct(sendPlusInprocStreamMs, 0.5):F2}ms p95={Pct(sendPlusInprocStreamMs, 0.95):F2}ms) | " +
            $"post_commit_inproc_wake(p50={Pct(postCommitInprocWakeMs, 0.5):F2}ms p95={Pct(postCommitInprocWakeMs, 0.95):F2}ms) | " +
            $"GetMessageAsync(p50={Pct(pointReadMs, 0.5):F2}ms p95={Pct(pointReadMs, 0.95):F2}ms) | " +
            $"GetMessagesByIdsAsync(p50={Pct(batchReadMs, 0.5):F2}ms p95={Pct(batchReadMs, 0.95):F2}ms) | " +
            $"GetBranchMessagesAsync50(p50={Pct(pageReadMs, 0.5):F2}ms p95={Pct(pageReadMs, 0.95):F2}ms) | " +
            $"inproc_point_total(p50={Pct(totalPointMs, 0.5):F2}ms p95={Pct(totalPointMs, 0.95):F2}ms) vs " +
            $"inproc_page50_total(p50={Pct(totalPageMs, 0.5):F2}ms p95={Pct(totalPageMs, 0.95):F2}ms)");
        output.WriteLine(
            $"STAGE2 HTTP-SSE TESTCLIENT METRICS (N={sseTrials}): " +
            $"http_sse_post_to_event(p50={Pct(httpSsePostToEventMs, 0.5):F2}ms p95={Pct(httpSsePostToEventMs, 0.95):F2}ms) | " +
            $"http_sse+point_total(p50={Pct(httpSsePointTotalMs, 0.5):F2}ms p95={Pct(httpSsePointTotalMs, 0.95):F2}ms)");
    }

    [Fact]
    public async Task Verify_kestrel_commit_sse_query_correlation_consistency_and_privacy()
    {
        var directory = Path.Combine(Path.GetTempPath(), "harnesshub-kestrel-readiness", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var logs = new CapturingLoggerProvider();
        var diagnostics = new CapturingDiagnosticSink();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Microsoft.Extensions.Hosting.Environments.Development
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        builder.Logging.AddProvider(logs);
        builder.Services.AddHarnessHubServer(options =>
        {
            options.AppDataDirectory = directory;
            options.UpdatesDirectory = Path.Combine(directory, "updates");
            options.AdminPrincipalId = "test-admin";
            options.TelemetryRateLimitEnabled = false;
            options.EventPollMilliseconds = 5_000;
        });
        builder.Services.AddSingleton<IRequestDiagnosticSink>(diagnostics);
        builder.Services.AddHarnessHubDesktopServer(ServerTestFixture.DesktopToken);

        await using var app = builder.Build();
        app.UseRouting();
        app.UseHarnessHubRequestDiagnostics();
        app.MapHarnessHubEndpoints();
        app.MapHarnessHubDesktopEndpoints();
        await app.Services.InitializeHarnessHubStorageAsync();
        await app.StartAsync();

        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var admin = app.Services.GetRequiredService<IAdminService>();

            var team = await admin.CreateTeamAsync(new CreateTeamCommand { Name = "Kestrel Team" }, fixture.Options());
            var leadAgent = await admin.CreateAgentAsync(team.Data.TeamId, new CreateAgentCommand
            { Name = "Lead", Role = null, Responsibilities = "" }, fixture.Options());
            var devAgent = await admin.CreateAgentAsync(team.Data.TeamId, new CreateAgentCommand
            { Name = "Developer", Role = null, Responsibilities = "" }, fixture.Options());
            var outsiderAgent = await admin.CreateAgentAsync(team.Data.TeamId, new CreateAgentCommand
            { Name = "Outsider", Role = null, Responsibilities = "" }, fixture.Options());

            var project = await admin.CreateProjectAsync(team.Data.TeamId, new CreateProjectCommand
            {
                Name = "Kestrel Pipeline",
                DefaultBranch = "main",
                MemberAgentIds = [leadAgent.Data.AgentId, devAgent.Data.AgentId]
            }, fixture.Options());
            var projectId = project.Data.ProjectId;
            var mainBranchId = project.Data.ActiveBranchId!.Value;

            async Task<string> IssueTokenAsync(Guid agentId, Guid[] allowlist)
            {
                var connector = await admin.CreateConnectorAsync(agentId, new CreateConnectorCommand
                {
                    EntryType = "http",
                    ProjectAllowlist = allowlist
                }, fixture.Options());
                var token = await admin.IssueAccessTokenAsync(connector.Data.ConnectorId, new IssueAccessTokenCommand(), fixture.Options());
                return Assert.IsType<string>(token.Data.Token);
            }

            var leadToken = await IssueTokenAsync(leadAgent.Data.AgentId, [projectId]);
            var devToken = await IssueTokenAsync(devAgent.Data.AgentId, [projectId]);
            var outsiderToken = await IssueTokenAsync(outsiderAgent.Data.AgentId, []);

            using var leadClient = new HttpClient { BaseAddress = new Uri(address) };
            leadClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", leadToken);
            using var devClient = new HttpClient { BaseAddress = new Uri(address) };
            devClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", devToken);
            using var outsiderClient = new HttpClient { BaseAddress = new Uri(address) };
            outsiderClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", outsiderToken);

            // Real TCP loopback RemoteServiceFactory without injecting an in-memory TestServer handler.
            using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
            {
                ServerUrl = address,
                AccessToken = ServerTestFixture.DesktopToken
            });
            var queries = remote.Create<IQueryService>();

            // Create a secondary branch, post an isolated message there, and switch back to main.
            var initialBranches = await queries.GetConversationBranchesAsync(projectId);
            var sideCreated = await admin.CreateConversationBranchAsync(
                projectId,
                new CreateConversationBranchCommand
                {
                    ExpectedBranchRevision = initialBranches.BranchRevision,
                    ExpectedActiveBranchId = mainBranchId,
                    Title = "side"
                },
                fixture.Options());
            var sideBranchId = sideCreated.Data.ActiveBranchId;
            Assert.NotEqual(mainBranchId, sideBranchId);

            var privateMarker = "PRIVATE_KESTREL_" + Guid.NewGuid().ToString("N");
            var (_, sideMsg, _, _) = await PostConnectorSendAsync(
                leadClient,
                projectId,
                new SendMessageCommand
                {
                    Body = $"{privateMarker}-side",
                    ClientMessageId = "side-" + Guid.NewGuid().ToString("N")
                });
            _ = await admin.SwitchConversationBranchAsync(
                projectId,
                new SwitchConversationBranchCommand
                {
                    ExpectedBranchRevision = sideCreated.Data.BranchRevision,
                    ExpectedActiveBranchId = sideBranchId,
                    BranchId = mainBranchId
                },
                fixture.Options());

            var beforeSnap = await queries.GetSnapshotAsync(projectId);
            var startCursor = beforeSnap.EventCursor;

            using var streamCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var connectorSseReq = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/projects/{projectId}/events");
            connectorSseReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", leadToken);
            connectorSseReq.Headers.Add("Last-Event-ID", startCursor.ToString(CultureInfo.InvariantCulture));
            using var connectorSseResp = await leadClient.SendAsync(
                connectorSseReq, HttpCompletionOption.ResponseHeadersRead, streamCts.Token);
            Assert.Equal(HttpStatusCode.OK, connectorSseResp.StatusCode);
            await using var connectorSseStream = await connectorSseResp.Content.ReadAsStreamAsync(streamCts.Token);
            using var connectorSseReader = new StreamReader(connectorSseStream);
            await ReadConnectedAsync(connectorSseReader, streamCts.Token);

            await using var desktopEnumerator = remote.Events
                .ReadAsync(projectId, startCursor, streamCts.Token)
                .GetAsyncEnumerator(streamCts.Token);
            var nextDesktopTask = desktopEnumerator.MoveNextAsync().AsTask();

            // Settle both live TCP Kestrel SSE listeners before writing (vs 5000ms fallback poll).
            await Task.Delay(150, streamCts.Token);

            var clientKey1 = "k1-" + Guid.NewGuid().ToString("N");
            var clientKey2 = "k2-" + Guid.NewGuid().ToString("N");
            var clientKey3 = "k3-" + Guid.NewGuid().ToString("N");
            var (reqId1, m1, m1HttpStart, m1HttpEnd) = await PostConnectorSendAsync(
                leadClient,
                projectId,
                new SendMessageCommand { Body = $"{privateMarker}-m1", ClientMessageId = clientKey1 });
            var (reqId2, m2, _, _) = await PostConnectorSendAsync(
                devClient,
                projectId,
                new SendMessageCommand
                {
                    Body = $"{privateMarker}-m2",
                    ClientMessageId = clientKey2,
                    ParentMessageId = m1.Data.MessageId
                });
            var (reqId3, m3, _, m3HttpEnd) = await PostConnectorSendAsync(
                leadClient,
                projectId,
                new SendMessageCommand { Body = $"{privateMarker}-m3", ClientMessageId = clientKey3 });

            using var wakeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3.5));
            var desktopSeen = new List<ProjectEventView>(3);
            while (desktopSeen.Count < 3)
            {
                using var reg = wakeTimeout.Token.Register(() => streamCts.Cancel());
                Assert.True(await nextDesktopTask);
                var ev = desktopEnumerator.Current;
                if (ev.Type == "message.created")
                {
                    desktopSeen.Add(ev);
                }
                if (desktopSeen.Count < 3)
                {
                    nextDesktopTask = desktopEnumerator.MoveNextAsync().AsTask();
                }
            }
            var sseDrainedAt = Stopwatch.GetTimestamp();

            var connectorSeen = new List<ProjectEventView>(3);
            while (connectorSeen.Count < 3)
            {
                var ev = await ReadNextSseEventAsync(connectorSseReader, wakeTimeout.Token);
                if (ev.Type == "message.created")
                {
                    connectorSeen.Add(ev);
                }
            }

            Assert.Equal([m1.Data.MessageId, m2.Data.MessageId, m3.Data.MessageId], desktopSeen.Select(e => e.EntityId).ToArray());
            Assert.Equal([m1.EventCursor, m2.EventCursor, m3.EventCursor], desktopSeen.Select(e => e.Seq).ToArray());
            Assert.Equal(desktopSeen.Select(e => e.EventId).ToArray(), connectorSeen.Select(e => e.EventId).ToArray());

            // Query parity & correlation checks across point, batch, branch page, thread, snapshot, and public HTTP.
            var pointQueryStart = Stopwatch.GetTimestamp();
            var pointM2 = await queries.GetMessageAsync(projectId, m2.Data.MessageId);
            var pointQueryEnd = Stopwatch.GetTimestamp();
            Assert.Equal(m2.Data.MessageId, pointM2.MessageId);
            Assert.Equal(m1.Data.MessageId, pointM2.ReplyToMessageId);
            Assert.Equal(m1.Data.ThreadId, pointM2.ThreadId);
            Assert.Equal(clientKey2, pointM2.ClientMessageId);

            var batch = await queries.GetMessagesByIdsAsync(
                projectId,
                [m3.Data.MessageId, m1.Data.MessageId, Guid.Empty, Guid.NewGuid(), m1.Data.MessageId]);
            Assert.Equal(2, batch.Items.Count);
            Assert.NotNull(batch.EventCursor);
            Assert.True(batch.EventCursor >= m3.EventCursor);
            Assert.Contains(batch.Items, item => item.MessageId == m1.Data.MessageId && item.ClientMessageId == clientKey1);
            Assert.Contains(batch.Items, item => item.MessageId == m3.Data.MessageId && item.ClientMessageId == clientKey3);

            var mainPage = await queries.GetBranchMessagesAsync(projectId, mainBranchId, null, null);
            Assert.NotNull(mainPage.EventCursor);
            Assert.True(mainPage.EventCursor >= m3.EventCursor);
            Assert.Contains(mainPage.Items, item => item.MessageId == m1.Data.MessageId);
            Assert.Contains(mainPage.Items, item => item.MessageId == m3.Data.MessageId);
            Assert.DoesNotContain(mainPage.Items, item => item.MessageId == sideMsg.Data.MessageId);

            var sidePage = await queries.GetBranchMessagesAsync(projectId, sideBranchId, null, null);
            var sideOnly = Assert.Single(sidePage.Items);
            Assert.Equal(sideMsg.Data.MessageId, sideOnly.MessageId);

            var threadPage = await queries.GetBranchMessagesAsync(projectId, mainBranchId, null, m1.Data.MessageId);
            Assert.Equal(2, threadPage.Items.Count);
            Assert.Contains(threadPage.Items, item => item.MessageId == m1.Data.MessageId);
            Assert.Contains(threadPage.Items, item => item.MessageId == m2.Data.MessageId);

            var snapAfter = await queries.GetSnapshotAsync(projectId);
            Assert.True(snapAfter.EventCursor >= m3.EventCursor);
            Assert.Contains(snapAfter.RecentMessages, item => item.MessageId == m1.Data.MessageId);
            Assert.Contains(snapAfter.RecentMessages, item => item.MessageId == m3.Data.MessageId);
            Assert.DoesNotContain(snapAfter.RecentMessages, item => item.MessageId == sideMsg.Data.MessageId);

            using (var publicResp = await leadClient.GetAsync($"/api/v1/projects/{projectId}/messages/{m1.Data.MessageId}"))
            {
                Assert.Equal(HttpStatusCode.OK, publicResp.StatusCode);
                using var publicDoc = JsonDocument.Parse(await publicResp.Content.ReadAsStringAsync());
                var data = publicDoc.RootElement.GetProperty("data");
                Assert.Equal(m1.Data.MessageId, data.GetProperty("message_id").GetGuid());
                Assert.False(data.TryGetProperty("client_message_id", out _));
                Assert.False(data.TryGetProperty("desktop_interaction", out _));
            }

            // Local test-process HTTP/SSE observation windows (not SQLite commit instants or true commit->SSE write intervals).
            Assert.True(m1HttpEnd >= m1HttpStart);
            Assert.True(sseDrainedAt >= m3HttpEnd);
            Assert.True(pointQueryEnd >= pointQueryStart);
            Assert.NotEqual(reqId1, reqId2);
            Assert.NotEqual(reqId2, reqId3);
            output.WriteLine(
                $"KESTREL SYNTHETIC SMOKE TIMINGS (poll=5000ms, HTTP/client clock only): " +
                $"m1_http_roundtrip={ElapsedMs(m1HttpStart, m1HttpEnd):F2}ms | " +
                $"post_third_http_to_sse_drain={ElapsedMs(m3HttpEnd, sseDrainedAt):F2}ms | " +
                $"point_query={ElapsedMs(pointQueryStart, pointQueryEnd):F2}ms");

            // Permission boundaries over real TCP Kestrel.
            using (var outsiderRead = await outsiderClient.GetAsync($"/api/v1/projects/{projectId}/messages/{m1.Data.MessageId}"))
            {
                Assert.Equal(HttpStatusCode.NotFound, outsiderRead.StatusCode);
            }
            using (var wrongTokenDesktop = new HttpRequestMessage(HttpMethod.Post, "/desktop/v1/rpc/queries"))
            {
                wrongTokenDesktop.Headers.Authorization = new AuthenticationHeaderValue("Bearer", leadToken);
                wrongTokenDesktop.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
                wrongTokenDesktop.Content = new StringContent(
                    "{\"method\":\"GetSnapshotAsync\",\"arguments\":[]}", Encoding.UTF8, "application/json");
                using var wrongResp = await leadClient.SendAsync(wrongTokenDesktop);
                Assert.Equal(HttpStatusCode.Unauthorized, wrongResp.StatusCode);
            }

            // Concurrent WAL writes vs branch-page/batch reads: deterministically barriered mid-write snapshot
            // plus concurrent reads verifying same-tx (Items, EventCursor) snapshot consistency without adding a post-write fallback snapshot.
            var capturedSnapshots = new System.Collections.Concurrent.ConcurrentBag<(bool IsMidWrite, long Cursor, Guid[] RootIds)>();
            var firstHalfIds = new List<Guid>(5);
            long midWriteCursor = 0;
            long lastWriteCursor = 0;
            using var concurrentTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var readerStop = CancellationTokenSource.CreateLinkedTokenSource(concurrentTimeout.Token);
            var midWritesCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var midReadCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var writerTask = Task.Run(async () =>
            {
                for (var i = 0; i < 10; i++)
                {
                    var (_, sent, _, _) = await PostConnectorSendAsync(
                        devClient,
                        projectId,
                        new SendMessageCommand
                        {
                            Body = $"{privateMarker}-concurrent-{i}",
                            ClientMessageId = $"conc-{i}-{Guid.NewGuid():N}"
                        },
                        concurrentTimeout.Token);

                    if (i < 5)
                    {
                        firstHalfIds.Add(sent.Data.MessageId);
                    }
                    if (i == 4)
                    {
                        midWriteCursor = sent.EventCursor;
                        midWritesCommitted.TrySetResult();
                        await midReadCompleted.Task.WaitAsync(concurrentTimeout.Token);
                    }
                    if (i == 9)
                    {
                        lastWriteCursor = sent.EventCursor;
                    }
                }
            });

            var readerTask = Task.Run(async () =>
            {
                await midWritesCommitted.Task.WaitAsync(readerStop.Token);

                var midPage = await queries.GetBranchMessagesAsync(projectId, mainBranchId, null, null, readerStop.Token);
                var midCursor = Assert.IsType<long>(midPage.EventCursor);
                var midRootIds = midPage.Items.Select(item => item.MessageId).ToArray();
                Assert.True(midCursor >= midWriteCursor);
                Assert.Equal(7, midRootIds.Length);
                foreach (var expectedId in firstHalfIds)
                {
                    Assert.Contains(expectedId, midRootIds);
                }
                var midBatch = await queries.GetMessagesByIdsAsync(projectId, firstHalfIds, readerStop.Token);
                Assert.Equal(5, midBatch.Items.Count);
                Assert.True(midBatch.EventCursor >= midCursor);
                capturedSnapshots.Add((true, midCursor, midRootIds));

                midReadCompleted.TrySetResult();

                while (!readerStop.IsCancellationRequested)
                {
                    var page = await queries.GetBranchMessagesAsync(projectId, mainBranchId, null, null, readerStop.Token);
                    var cursor = Assert.IsType<long>(page.EventCursor);
                    var rootIds = page.Items.Select(item => item.MessageId).ToArray();
                    capturedSnapshots.Add((false, cursor, rootIds));

                    var ids = rootIds.Take(5).ToArray();
                    if (ids.Length > 0)
                    {
                        var batchCheck = await queries.GetMessagesByIdsAsync(projectId, ids, readerStop.Token);
                        Assert.True(batchCheck.EventCursor >= cursor);
                        Assert.Equal(ids.Length, batchCheck.Items.Count);
                    }
                }
            });

            try
            {
                var firstFinished = await Task.WhenAny(writerTask, readerTask);
                if (firstFinished == readerTask)
                {
                    concurrentTimeout.Cancel();
                    await readerTask;
                }

                await writerTask;
                readerStop.Cancel();
                try { await readerTask; }
                catch (OperationCanceledException) when (readerStop.IsCancellationRequested) { }
            }
            finally
            {
                readerStop.Cancel();
                concurrentTimeout.Cancel();
                midWritesCommitted.TrySetCanceled();
                midReadCompleted.TrySetCanceled();
                try { await Task.WhenAll(writerTask, readerTask); }
                catch when (writerTask.IsFaulted || readerTask.IsFaulted || writerTask.IsCanceled || readerTask.IsCanceled) { }
            }

            var finalPage = await queries.GetBranchMessagesAsync(projectId, mainBranchId, null, null);
            Assert.Equal(12, finalPage.Items.Count);
            Assert.True(finalPage.EventCursor >= lastWriteCursor);

            await using (var db = await app.Services.GetRequiredService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
            {
                var mainRootEvents = (from ev in db.QueryNoTracking<EventRecord>()
                                      join msg in db.QueryNoTracking<Message>() on ev.EntityId equals msg.Id
                                      where ev.ProjectId == projectId
                                            && ev.Type == "message.created"
                                            && msg.BranchId == mainBranchId
                                            && msg.ParentMessageId == null
                                      select new { msg.Id, ev.Seq })
                    .ToDictionary(row => row.Id, row => row.Seq);

                Assert.Equal(12, mainRootEvents.Count);
                Assert.Contains(capturedSnapshots, s => s.IsMidWrite && s.Cursor < lastWriteCursor && s.RootIds.Length == 7);
                foreach (var (_, cursor, rootIds) in capturedSnapshots)
                {
                    foreach (var visibleId in rootIds)
                    {
                        Assert.True(
                            mainRootEvents[visibleId] <= cursor,
                            $"Torn snapshot: message {visibleId} (seq {mainRootEvents[visibleId]}) visible at cursor {cursor}.");
                    }

                    foreach (var (msgId, seq) in mainRootEvents)
                    {
                        if (seq <= cursor)
                        {
                            Assert.Contains(msgId, rootIds);
                        }
                    }
                }
            }

            // Dispose client SSE readers and stop the Kestrel host so both TCP SSE handlers unwind and record stream telemetry.
            streamCts.Cancel();
            connectorSseReader.Dispose();
            await connectorSseStream.DisposeAsync();
            connectorSseResp.Dispose();
            await desktopEnumerator.DisposeAsync();
            await app.StopAsync();

            for (var attempt = 0; attempt < 50 && diagnostics.Streams.Count < 2; attempt++)
            {
                await Task.Delay(20);
            }
            Assert.Equal(2, diagnostics.Streams.Count);
            Assert.All(diagnostics.Streams, record => Assert.True(record.Stream));
            Assert.Contains(diagnostics.Streams, record => record.Route == "/api/v1/projects/{projectId:guid}/events");
            Assert.Contains(diagnostics.Streams, record => record.Route == "/desktop/v1/projects/{projectId:guid}/events");

            var diagJson = JsonSerializer.Serialize(diagnostics.Records);
            foreach (var secret in new[] { privateMarker, leadToken, devToken, outsiderToken, ServerTestFixture.DesktopToken })
            {
                Assert.DoesNotContain(secret, diagJson, StringComparison.Ordinal);
                Assert.DoesNotContain(logs.Lines, line => line.Contains(secret, StringComparison.Ordinal));
            }
        }
        finally
        {
            await app.StopAsync();
            if (Directory.Exists(directory))
            {
                try { Directory.Delete(directory, recursive: true); }
                catch (IOException) { }
            }
        }
    }

    private static async Task<(string RequestId, CommandResult<SendMessageResult> Result, long HttpStartTicks, long HttpEndTicks)> PostConnectorSendAsync(
        HttpClient client,
        Guid projectId,
        SendMessageCommand command,
        CancellationToken cancellationToken = default)
    {
        var envelope = new CommandEnvelope
        {
            ContractVersion = ContractInfo.Version,
            Operation = CommandOperations.MessagesSend,
            Payload = JsonSerializer.SerializeToElement(command, HarnessJson.Options)
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/projects/{projectId}/commands")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(envelope, HarnessJson.Options),
                Encoding.UTF8,
                "application/json")
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

        var httpStart = Stopwatch.GetTimestamp();
        using var response = await client.SendAsync(request, cancellationToken);
        var httpEnd = Stopwatch.GetTimestamp();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var headerRequestId = response.Headers.GetValues("X-Request-Id").Single();
        var result = await response.Content.ReadFromJsonAsync<CommandResult<SendMessageResult>>(HarnessJson.Options, cancellationToken);
        Assert.NotNull(result);
        Assert.Equal(headerRequestId, result.RequestId);
        return (headerRequestId, result, httpStart, httpEnd);
    }

    private static async Task ReadConnectedAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var sawConnected = false;
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null) throw new InvalidOperationException("SSE closed before ': connected'.");
            if (line == ": connected") { sawConnected = true; continue; }
            if (line.Length == 0 && sawConnected) return;
        }
    }

    private static async Task<ProjectEventView> ReadNextSseEventAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        string? data = null;
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null) throw new InvalidOperationException("SSE closed before next event.");
            if (line.StartsWith(":", StringComparison.Ordinal)) continue;
            if (line.Length == 0)
            {
                if (data is not null)
                {
                    return JsonSerializer.Deserialize<ProjectEventView>(data, HarnessJson.Options)
                        ?? throw new InvalidOperationException("Empty SSE event data.");
                }
                continue;
            }
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                data = line["data:".Length..].Trim();
            }
        }
    }

    private static double ElapsedMs(long startTicks, long endTicks) =>
        (endTicks - startTicks) * 1000.0 / Stopwatch.Frequency;

    private static double Pct(List<double> values, double p)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        var index = (int)Math.Ceiling(p * sorted.Length) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }
}
