using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Remote;
using Microsoft.AspNetCore.TestHost;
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
        using var sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var sseReq = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/projects/{projectId}/events");
        sseReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", world.Lead.Token);
        sseReq.Headers.Add("Last-Event-ID", cursor.ToString(CultureInfo.InvariantCulture));
        using var sseResp = await world.Lead.Client.SendAsync(sseReq, HttpCompletionOption.ResponseHeadersRead, sseCts.Token);
        Assert.True(sseResp.IsSuccessStatusCode);
        await using var sseBody = await sseResp.Content.ReadAsStreamAsync(sseCts.Token);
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

            Guid? receivedEntity = null;
            string? currentEventType = null;
            while (!sseCts.IsCancellationRequested)
            {
                var line = await sseReader.ReadLineAsync(sseCts.Token);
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

    private static double ElapsedMs(long startTicks, long endTicks) =>
        (endTicks - startTicks) * 1000.0 / Stopwatch.Frequency;

    private static double Pct(List<double> values, double p)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        var index = (int)Math.Ceiling(p * sorted.Length) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }
}
