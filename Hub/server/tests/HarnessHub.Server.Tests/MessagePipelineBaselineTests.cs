using System.Diagnostics;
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

        var commitToSseMs = new List<double>();
        var pointReadMs = new List<double>();
        var pageReadMs = new List<double>();
        var pointE2EMs = new List<double>();
        var pageE2EMs = new List<double>();

        const int trials = 20;
        for (var i = 0; i < trials; i++)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var enumerator = stream.ReadAsync(projectId, cursor, cts.Token).GetAsyncEnumerator();
            var nextTask = enumerator.MoveNextAsync().AsTask();

            var commitStart = Stopwatch.GetTimestamp();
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
            var sseRecv = Stopwatch.GetTimestamp();
            Assert.NotNull(created);

            var t0 = Stopwatch.GetTimestamp();
            var single = await queries.GetMessageAsync(projectId, sent.Data.MessageId);
            var t1 = Stopwatch.GetTimestamp();
            Assert.Equal(sent.Data.MessageId, single.MessageId);

            var t2 = Stopwatch.GetTimestamp();
            var page = await queries.GetBranchMessagesAsync(projectId, branchId, null, null);
            var t3 = Stopwatch.GetTimestamp();
            Assert.Contains(page.Items, m => m.MessageId == sent.Data.MessageId);

            commitToSseMs.Add(ElapsedMs(commitStart, sseRecv));
            pointReadMs.Add(ElapsedMs(t0, t1));
            pageReadMs.Add(ElapsedMs(t2, t3));
            pointE2EMs.Add(ElapsedMs(commitStart, sseRecv) + ElapsedMs(t0, t1));
            pageE2EMs.Add(ElapsedMs(commitStart, sseRecv) + ElapsedMs(t2, t3));
        }

        output.WriteLine(
            $"STAGE0 SERVER BASELINE (N={trials}, seed=50): " +
            $"commit+sse(p50={Pct(commitToSseMs, 0.5):F2}ms p95={Pct(commitToSseMs, 0.95):F2}ms) | " +
            $"GetMessageAsync(p50={Pct(pointReadMs, 0.5):F2}ms p95={Pct(pointReadMs, 0.95):F2}ms p99={Pct(pointReadMs, 0.99):F2}ms) | " +
            $"GetBranchMessagesAsync50(p50={Pct(pageReadMs, 0.5):F2}ms p95={Pct(pageReadMs, 0.95):F2}ms p99={Pct(pageReadMs, 0.99):F2}ms) | " +
            $"total_point(p50={Pct(pointE2EMs, 0.5):F2}ms p95={Pct(pointE2EMs, 0.95):F2}ms) | " +
            $"total_page50(p50={Pct(pageE2EMs, 0.5):F2}ms p95={Pct(pageE2EMs, 0.95):F2}ms)");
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
