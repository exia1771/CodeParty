using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Diagnostics;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Domain;
using HarnessHub.Infrastructure.Storage;
using HarnessHub.Remote;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using Xunit.Abstractions;

namespace HarnessHub.Server.Tests;

[CollectionDefinition("HubScaleBaseline", DisableParallelization = true)]
public sealed class HubScaleBaselineCollection
{
}

/// <summary>
/// UX-04.05 isolated real SQLite + TestServer baseline benchmarks across 1 / 10 / 50 scale.
/// Uses synthetic fixtures and temporary SQLite databases only; production Hub logic is unmodified.
/// </summary>
[Collection("HubScaleBaseline")]
public sealed class HubReportAndQueryScaleBaselineTests(ITestOutputHelper output)
{
    private const string BenchIdHeader = "X-Bench-Call-Id";

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(50)]
    public async Task Measure_branch_scale_report_and_queries(int branchCount)
    {
        await using var harness = await BenchHarness.CreateAsync();
        var setup = await harness.SetupBranchWorldAsync(branchCount, seedPrimaryMessages: 50);

        using var desktopHttp = harness.CreateTaggedHttpClient();
        using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        {
            ServerUrl = "http://localhost",
            AccessToken = ServerTestFixture.DesktopToken
        }, desktopHttp);
        var queries = remote.Create<IQueryService>();

        const int warmup = 2;
        const int trials = 15;
        long reportCount = 0;

        // 1a. Steady receivers.report (workspace receipt only, runtime omitted)
        for (var i = 0; i < warmup; i++)
            await harness.SendAggregateReportAsync(setup, includeRuntime: false);
        var steadyStats = new List<CallSample>(trials);
        for (var i = 0; i < trials; i++)
        {
            var sample = await harness.MeasureCallAsync(() => harness.SendAggregateReportAsync(setup, includeRuntime: false));
            steadyStats.Add(sample);
            reportCount++;
        }

        // 1b. Active runtime receivers.report (updated Runtime across all branches -> Schema validation + snapshots + events)
        for (var i = 0; i < warmup; i++)
            await harness.SendAggregateReportAsync(setup, includeRuntime: true);
        var runtimeStats = new List<CallSample>(trials);
        for (var i = 0; i < trials; i++)
        {
            var sample = await harness.MeasureCallAsync(() => harness.SendAggregateReportAsync(setup, includeRuntime: true));
            runtimeStats.Add(sample);
            reportCount++;
        }

        // 2. messages.send baseline on the same project
        for (var i = 0; i < warmup; i++)
            await harness.SendMessageHttpAsync(setup.LeadTaggedClient, setup.ProjectId, setup.BaseBranchId, $"warm-{i}");
        var msgStats = new List<CallSample>(trials);
        for (var i = 0; i < trials; i++)
        {
            msgStats.Add(await harness.MeasureCallAsync(() =>
                harness.SendMessageHttpAsync(setup.LeadTaggedClient, setup.ProjectId, setup.BaseBranchId, $"msg-{i:D2}")));
        }

        // 3a. participation/context on base branch (SessionGeneration == 0 -> reads RecentMessages)
        var ctxBaseUrl = $"/api/v1/projects/{setup.ProjectId}/participation/context?membership_id={setup.MembershipId}&branch_id={setup.BaseBranchId}";
        for (var i = 0; i < warmup; i++)
            await harness.GetSuccessAsync(setup.DeveloperTaggedClient, ctxBaseUrl);
        var ctxBaseStats = new List<CallSample>(trials);
        for (var i = 0; i < trials; i++)
            ctxBaseStats.Add(await harness.MeasureCallAsync(() => harness.GetSuccessAsync(setup.DeveloperTaggedClient, ctxBaseUrl)));

        // 3b. participation/context on opened branch (SessionGeneration > 0 -> returns empty RecentMessages)
        var genBranchId = branchCount > 1 ? setup.BranchSessions[^1].BranchId : setup.BaseBranchId;
        var ctxGenUrl = $"/api/v1/projects/{setup.ProjectId}/participation/context?membership_id={setup.MembershipId}&branch_id={genBranchId}";
        for (var i = 0; i < warmup; i++)
            await harness.GetSuccessAsync(setup.DeveloperTaggedClient, ctxGenUrl);
        var ctxGenStats = new List<CallSample>(trials);
        for (var i = 0; i < trials; i++)
            ctxGenStats.Add(await harness.MeasureCallAsync(() => harness.GetSuccessAsync(setup.DeveloperTaggedClient, ctxGenUrl)));

        // 4. inbox steady poll (after reading current cursor)
        var headSeq = await harness.GetMaxEventSeqAsync(setup.ProjectId);
        var inboxUrl = $"/api/v1/projects/{setup.ProjectId}/inbox?after={headSeq}";
        for (var i = 0; i < warmup; i++)
            await harness.GetSuccessAsync(setup.DeveloperTaggedClient, inboxUrl);
        var inboxStats = new List<CallSample>(trials);
        for (var i = 0; i < trials; i++)
            inboxStats.Add(await harness.MeasureCallAsync(() => harness.GetSuccessAsync(setup.DeveloperTaggedClient, inboxUrl)));

        // 5. GET /api/v1/receiver-workspaces
        var wsUrl = $"/api/v1/receiver-workspaces?receiver_instance_id={setup.InstanceId:D}";
        for (var i = 0; i < warmup; i++)
            await harness.GetSuccessAsync(setup.DeveloperTaggedClient, wsUrl);
        var wsStats = new List<CallSample>(trials);
        for (var i = 0; i < trials; i++)
            wsStats.Add(await harness.MeasureCallAsync(() => harness.GetSuccessAsync(setup.DeveloperTaggedClient, wsUrl)));

        // 6. Desktop GetConversationBranchesAsync (also called on Desktop SSE connect)
        for (var i = 0; i < warmup; i++)
            _ = await queries.GetConversationBranchesAsync(setup.ProjectId);
        var branchesStats = new List<CallSample>(trials);
        for (var i = 0; i < trials; i++)
        {
            branchesStats.Add(await harness.MeasureCallAsync(async () =>
            {
                var view = await queries.GetConversationBranchesAsync(setup.ProjectId);
                Assert.Equal(branchCount, view.Branches.Count);
            }));
        }

        // 7a. Desktop GetSnapshotAsync (0 historical runs)
        for (var i = 0; i < warmup; i++)
            _ = await queries.GetSnapshotAsync(setup.ProjectId);
        var snap0Stats = new List<CallSample>(trials);
        for (var i = 0; i < trials; i++)
        {
            snap0Stats.Add(await harness.MeasureCallAsync(async () =>
            {
                var snap = await queries.GetSnapshotAsync(setup.ProjectId);
                Assert.Equal(setup.ProjectId, snap.Project.ProjectId);
            }));
        }

        // 7b. Seed 50 completed historical runs (2 spans + 2 telemetry reports each) -> re-measure GetSnapshotAsync
        const int historicalRuns = 50;
        await harness.SeedCompletedHistoricalRunsAsync(setup.World, historicalRuns);
        for (var i = 0; i < warmup; i++)
            _ = await queries.GetSnapshotAsync(setup.ProjectId);
        const int snapRunsTrials = 10;
        var snap50Stats = new List<CallSample>(snapRunsTrials);
        for (var i = 0; i < snapRunsTrials; i++)
        {
            snap50Stats.Add(await harness.MeasureCallAsync(async () =>
            {
                var snap = await queries.GetSnapshotAsync(setup.ProjectId);
                Assert.Equal(setup.ProjectId, snap.Project.ProjectId);
            }));
        }

        var reqDiag = harness.Fixture.GetService<RequestDiagnostics>();
        var dbStats = await harness.ReadDatabaseFootprintAsync();
        Assert.Equal(0, reqDiag.BusyTotal);
        Assert.Equal(0, reqDiag.LockedTotal);

        output.WriteLine($"=== UX-04.05 HUB BRANCH SCALE (branches={branchCount}, branchSessions={setup.BranchSessions.Count}, timedReports={reportCount}) ===");
        output.WriteLine(FormatLine("receivers.report(steady)", steadyStats));
        output.WriteLine(FormatLine("receivers.report(runtime)", runtimeStats));
        output.WriteLine(FormatLine("messages.send", msgStats));
        output.WriteLine(FormatLine("participation/context(base,gen=0)", ctxBaseStats));
        output.WriteLine(FormatLine($"participation/context(branch,gen={(branchCount > 1 ? 1 : 0)})", ctxGenStats));
        output.WriteLine(FormatLine("inbox(empty-poll)", inboxStats));
        output.WriteLine(FormatLine("GET receiver-workspaces", wsStats));
        output.WriteLine(FormatLine("RPC GetConversationBranchesAsync", branchesStats));
        output.WriteLine(FormatLine("RPC GetSnapshotAsync(0runs)", snap0Stats));
        output.WriteLine(FormatLine($"RPC GetSnapshotAsync({historicalRuns}runs)", snap50Stats));
        output.WriteLine(
            $"SQLITE FOOTPRINT: dbBytes={dbStats.DbBytes} walBytes={dbStats.WalBytes} totalBytes={dbStats.DbBytes + dbStats.WalBytes} | " +
            $"rows: commands={dbStats.CommandRows} (report={dbStats.ReportCommandRows}) events={dbStats.EventRows} " +
            $"branch_sessions={dbStats.BranchSessionRows} runs={dbStats.RunRows} spans={dbStats.SpanRows} telemetry={dbStats.TelemetryRows} | " +
            $"busy={reqDiag.BusyTotal} locked={reqDiag.LockedTotal}");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(50)]
    public async Task Measure_concurrent_receivers_lock_contention_and_workspace_sse_fanout(int receiverCount)
    {
        await using var harness = await BenchHarness.CreateAsync();
        var routes = await harness.SetupMultiReceiverWorldAsync(receiverCount, seedMessagesPerProject: 10);

        using var desktopHttp = harness.CreateTaggedHttpClient();
        using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        {
            ServerUrl = "http://localhost",
            AccessToken = ServerTestFixture.DesktopToken
        }, desktopHttp);
        var queries = remote.Create<IQueryService>();

        // Warm once sequentially so EF LINQ query plans & auth caches are compiled before contention timing.
        await harness.SendRouteReportAsync(routes[0], includeRuntime: true);
        _ = await queries.GetSnapshotAsync(routes[0].ProjectId);
        await harness.GetSuccessAsync(routes[0].DeveloperTaggedClient,
            $"/api/v1/projects/{routes[0].ProjectId}/participation/context?membership_id={routes[0].MembershipId}&branch_id={routes[0].BaseBranchId}");

        // Part A: Simultaneous waves of N concurrent receivers.report + interleaved messages.send + Snapshot + Context
        const int waves = 5;
        var reportSamples = new ConcurrentBag<CallSample>();
        var messageSamples = new ConcurrentBag<CallSample>();
        var snapshotSamples = new ConcurrentBag<CallSample>();
        var contextSamples = new ConcurrentBag<CallSample>();
        var waveWallMs = new List<double>(waves);
        var http503Count = 0;

        for (var w = 0; w < waves; w++)
        {
            var waveStart = Stopwatch.GetTimestamp();
            var tasks = new List<Task>(receiverCount + 6);

            for (var r = 0; r < receiverCount; r++)
            {
                var route = routes[r];
                tasks.Add(Task.Run(async () =>
                {
                    var sample = await harness.MeasureCallAsync(() => harness.SendRouteReportAsync(route, includeRuntime: true), allowBusy: true);
                    if (sample.HttpStatus == 503) Interlocked.Increment(ref http503Count);
                    else Assert.Equal(200, sample.HttpStatus);
                    reportSamples.Add(sample);
                }));
            }

            // Interleave foreground chat writes and reads against the exact same SQLite worker DB.
            for (var m = 0; m < 3; m++)
            {
                var target = routes[m % receiverCount];
                var waveIdx = w;
                var msgIdx = m;
                tasks.Add(Task.Run(async () =>
                {
                    var sample = await harness.MeasureCallAsync(() =>
                        harness.SendMessageHttpAsync(target.LeadTaggedClient, target.ProjectId, target.BaseBranchId, $"wave-{waveIdx}-msg-{msgIdx}"), allowBusy: true);
                    if (sample.HttpStatus == 503) Interlocked.Increment(ref http503Count);
                    else Assert.Equal(200, sample.HttpStatus);
                    messageSamples.Add(sample);
                }));
            }

            for (var s = 0; s < 3; s++)
            {
                var target = routes[s % receiverCount];
                tasks.Add(Task.Run(async () =>
                {
                    var sample = await harness.MeasureCallAsync(async () =>
                    {
                        var snap = await queries.GetSnapshotAsync(target.ProjectId);
                        Assert.Equal(target.ProjectId, snap.Project.ProjectId);
                    });
                    snapshotSamples.Add(sample);
                }));
            }

            for (var c = 0; c < 3; c++)
            {
                var target = routes[c % receiverCount];
                tasks.Add(Task.Run(async () =>
                {
                    var sample = await harness.MeasureCallAsync(() => harness.GetSuccessAsync(
                        target.DeveloperTaggedClient,
                        $"/api/v1/projects/{target.ProjectId}/participation/context?membership_id={target.MembershipId}&branch_id={target.BaseBranchId}"));
                    contextSamples.Add(sample);
                }));
            }

            await Task.WhenAll(tasks);
            waveWallMs.Add(BenchHarness.ElapsedMs(waveStart, Stopwatch.GetTimestamp()));
        }

        // Part B: ReceiverWorkspaceChannel global broadcast fan-out with K open SSE clients.
        var sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var sseClients = new List<(HttpResponseMessage Response, StreamReader Reader)>(receiverCount);
        var deliveredEvents = 0;

        for (var r = 0; r < receiverCount; r++)
        {
            var route = routes[r];
            var req = new HttpRequestMessage(HttpMethod.Get,
                $"/api/v1/receiver-workspaces/events?receiver_instance_id={route.InstanceId:D}&inbox_wake=true");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", route.DeveloperToken);
            var resp = await route.DeveloperTaggedClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, sseCts.Token);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(sseCts.Token));
            var initTask = ReadNextSseEventNameAsync(reader, sseCts.Token);
            Assert.Equal("workspace_intents", await initTask);
            sseClients.Add((resp, reader));
        }

        // Arm SSE wake window before triggering ONE branch creation in routes[0] ONLY.
        var wakeCollector = harness.BeginSseWakeCollection();
        var readerTasks = sseClients.Select((entry, idx) => Task.Run(async () =>
        {
            while (!sseCts.IsCancellationRequested)
            {
                var ev = await ReadNextSseEventNameAsync(entry.Reader, sseCts.Token);
                if (ev is null) break;
                if (ev == "workspace_intents")
                    Interlocked.Increment(ref deliveredEvents);
            }
        })).ToArray();

        var view0 = await queries.GetConversationBranchesAsync(routes[0].ProjectId);
        var adminStart = Stopwatch.GetTimestamp();
        var branchCreateSample = await harness.MeasureCallAsync(async () =>
        {
            await harness.Fixture.GetService<IAdminService>().CreateConversationBranchAsync(
                routes[0].ProjectId,
                new CreateConversationBranchCommand
                {
                    ExpectedBranchRevision = view0.BranchRevision,
                    ExpectedActiveBranchId = view0.ActiveBranchId,
                    CreateOnly = true
                },
                harness.Fixture.Options(),
                sseCts.Token);
        });

        var deadline = Stopwatch.GetTimestamp() + (long)(10.0 * Stopwatch.Frequency);
        while ((wakeCollector.CompletedGetReadSessions + wakeCollector.CompletedWriteSessions) < receiverCount && Stopwatch.GetTimestamp() < deadline)
            await Task.Delay(10, sseCts.Token);

        var fanoutWallMs = BenchHarness.ElapsedMs(adminStart, wakeCollector.LastSessionCompletedAt == 0 ? Stopwatch.GetTimestamp() : wakeCollector.LastSessionCompletedAt);
        var wakeSnapshot = harness.EndSseWakeCollection();

        sseCts.Cancel();
        foreach (var entry in sseClients)
        {
            entry.Reader.Dispose();
            entry.Response.Dispose();
        }
        try { await Task.WhenAll(readerTasks); } catch (OperationCanceledException) { }

        Assert.True(wakeSnapshot.CompletedGetReadSessions + wakeSnapshot.CompletedWriteSessions >= receiverCount,
            $"Expected all {receiverCount} workspace SSE streams to complete GetAsync, got read={wakeSnapshot.CompletedGetReadSessions}, write={wakeSnapshot.CompletedWriteSessions}.");

        var dbStats = await harness.ReadDatabaseFootprintAsync();

        output.WriteLine($"=== UX-04.05 CONCURRENT RECEIVERS & SSE FAN-OUT (receivers={receiverCount}, waves={waves}, 503={http503Count}) ===");
        output.WriteLine($"WAVE WALL (p50={Pct(waveWallMs, 0.5):F2}ms p95={Pct(waveWallMs, 0.95):F2}ms max={waveWallMs.Max():F2}ms)");
        output.WriteLine(FormatLine($"concurrent receivers.report (N={reportSamples.Count})", reportSamples.ToList()));
        output.WriteLine(FormatLine($"interleaved messages.send (N={messageSamples.Count})", messageSamples.ToList()));
        output.WriteLine(FormatLine($"concurrent GetSnapshotAsync (N={snapshotSamples.Count})", snapshotSamples.ToList()));
        output.WriteLine(FormatLine($"concurrent participation/context (N={contextSamples.Count})", contextSamples.ToList()));
        output.WriteLine(FormatLine("admin.branches.create (trigger)", [branchCreateSample]));
        output.WriteLine(
            $"WORKSPACE SSE BROADCAST STORM (1 unrelated branch create -> {receiverCount} SSE streams): " +
            $"wakeReadTx={wakeSnapshot.CompletedGetReadSessions} (totalReads={wakeSnapshot.TotalReadSessions}) wakeWriteTx={wakeSnapshot.CompletedWriteSessions} fanoutWall={fanoutWallMs:F2}ms " +
            $"rAcq(p50={Pct(wakeSnapshot.ReadAcquireMs, 0.5):F2}ms p95={Pct(wakeSnapshot.ReadAcquireMs, 0.95):F2}ms) " +
            $"rHold(p50={Pct(wakeSnapshot.ReadHoldMs, 0.5):F2}ms p95={Pct(wakeSnapshot.ReadHoldMs, 0.95):F2}ms) " +
            $"wAcq(p50={Pct(wakeSnapshot.WriteAcquireMs, 0.5):F2}ms p95={Pct(wakeSnapshot.WriteAcquireMs, 0.95):F2}ms) " +
            $"wHold(p50={Pct(wakeSnapshot.WriteHoldMs, 0.5):F2}ms p95={Pct(wakeSnapshot.WriteHoldMs, 0.95):F2}ms) " +
            $"totalSql={wakeSnapshot.SqlCommands} (inLock={wakeSnapshot.SqlInWriteLock}) " +
            $"totalSave={wakeSnapshot.SaveChangesCount} totalCommit={wakeSnapshot.CommitCount} sseFramesEmitted={deliveredEvents}");
        var reqDiag = harness.Fixture.GetService<RequestDiagnostics>();
        output.WriteLine(
            $"SQLITE FOOTPRINT: dbBytes={dbStats.DbBytes} walBytes={dbStats.WalBytes} | " +
            $"busy={reqDiag.BusyTotal} locked={reqDiag.LockedTotal}");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    public async Task Measure_runtime_snapshot_load_with_historical_generations(int branchCount)
    {
        await using var harness = await BenchHarness.CreateAsync();
        var setup = await harness.SetupBranchWorldAsync(branchCount, seedPrimaryMessages: 5);

        // 1. Baseline runtime report with zero historical generations.
        var baselineSample = await harness.MeasureCallAsync(() => harness.SendAggregateReportAsync(setup, includeRuntime: true));
        Assert.Equal(200, baselineSample.HttpStatus);
        Assert.Equal(1, baselineSample.SnapshotSelectCount);
        Assert.Equal(branchCount, baselineSample.SnapshotMaterializedRows);
        Assert.True(baselineSample.SnapshotMaterializedBytes > 0);

        // 2. Seed synthetic historical generations/requests on the exact same route without deleting/migrating history.
        const int historicalGenerationsPerBranch = 20;
        var historicalRows = await harness.SeedHistoricalRuntimeSnapshotsAsync(setup, historicalGenerationsPerBranch, payloadPaddingBytes: 4096);
        var historicalBytes = historicalRows.Sum(item => Encoding.UTF8.GetByteCount(item.RuntimeJson));

        // 3. Re-measure aggregate runtime report with history present: SQL count and materialized rows must stay O(active keys).
        var withHistorySample = await harness.MeasureCallAsync(() => harness.SendAggregateReportAsync(setup, includeRuntime: true));
        Assert.Equal(200, withHistorySample.HttpStatus);
        Assert.Equal(baselineSample.SqlSelect, withHistorySample.SqlSelect);
        Assert.Equal(baselineSample.SqlSelectInWriteLock, withHistorySample.SqlSelectInWriteLock);
        Assert.Equal(1, withHistorySample.SnapshotSelectCount);
        Assert.Equal(branchCount, withHistorySample.SnapshotMaterializedRows);
        Assert.True(Math.Abs(withHistorySample.SnapshotMaterializedBytes - baselineSample.SnapshotMaterializedBytes) <= 64,
            $"Expected materialized RuntimeJson bytes near baseline {baselineSample.SnapshotMaterializedBytes}B (not historical {historicalBytes}B), got {withHistorySample.SnapshotMaterializedBytes}B.");

        // Verify current active snapshots updated while every seeded historical snapshot stayed untouched.
        var currentExpectedTokens = 1000 + setup.RuntimeTick;
        await using (var read = await harness.Fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            var allSnapshots = await read.QueryNoTracking<ReceiverRuntimeSnapshot>()
                .Where(item => item.ProjectId == setup.ProjectId && item.MembershipId == setup.MembershipId)
                .ToListAsync();
            Assert.Equal(historicalRows.Count + branchCount, allSnapshots.Count);

            var byKey = allSnapshots.ToDictionary(item => (item.BranchId, item.Generation, item.SessionKey));
            foreach (var seeded in historicalRows)
            {
                var actual = byKey[(seeded.BranchId, seeded.Generation, seeded.SessionKey)];
                Assert.Equal(seeded.ObservedAt, actual.ObservedAt);
                Assert.Equal(seeded.RuntimeJson, actual.RuntimeJson);
            }

            var currentActive = allSnapshots.Where(item => item.SessionKey.StartsWith("legacy-", StringComparison.Ordinal) ||
                setup.BranchSessions.Any(bs => bs.BranchId == item.BranchId && bs.SessionGeneration == item.Generation && bs.SessionRequestId?.ToString("N") == item.SessionKey)).ToList();
            Assert.Equal(branchCount, currentActive.Count);
            Assert.All(currentActive, row => Assert.Contains(currentExpectedTokens.ToString(CultureInfo.InvariantCulture), row.RuntimeJson));
        }

        // 4. For multi-branch routes, a base-only runtime report uses the single-key lookup without materializing extra branch rows.
        CallSample? baseOnlySample = null;
        if (branchCount > 1)
        {
            baseOnlySample = await harness.MeasureCallAsync(() => harness.SendAggregateReportAsync(setup, includeRuntime: true, includeBranchRuntime: false));
            Assert.Equal(200, baseOnlySample.HttpStatus);
            Assert.Equal(1, baseOnlySample.SnapshotSelectCount);
            Assert.Equal(1, baseOnlySample.SnapshotMaterializedRows);
        }

        // 5. Verify update / atomic rollback equivalence under long history: mid-report 409 rolls back base/branch/snapshots/lease, then same seq succeeds.
        var failedSeq = setup.Seq + 1;
        var failedCmd = harness.BuildAggregateReportCommand(
            setup,
            failedSeq,
            includeRuntime: true,
            includeBranchRuntime: true,
            runtimeTokenOverride: 999_999,
            corruptBranchIndex: branchCount > 1 ? 1 : null,
            corruptBaseWorkspace: branchCount == 1);
        using (var failedResp = await harness.SendRawReportCommandAsync(setup, failedCmd))
        {
            Assert.Equal(HttpStatusCode.Conflict, failedResp.StatusCode);
        }

        await using (var read = await harness.Fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            var lease = await read.QueryNoTracking<ReceiverLease>().SingleAsync(item => item.ConnectorId == setup.World.Developer.Connector.ConnectorId);
            Assert.Equal(setup.Seq, lease.MaxSeq);
            var routeSnapshots = await read.QueryNoTracking<ReceiverRuntimeSnapshot>()
                .Where(item => item.ProjectId == setup.ProjectId && item.MembershipId == setup.MembershipId)
                .ToListAsync();
            Assert.Equal(historicalRows.Count + branchCount, routeSnapshots.Count);
            Assert.DoesNotContain(routeSnapshots, item => item.RuntimeJson.Contains("999999", StringComparison.Ordinal));
        }

        var recoveredCmd = harness.BuildAggregateReportCommand(setup, failedSeq, includeRuntime: true, includeBranchRuntime: true, runtimeTokenOverride: 888_888);
        using (var recoveredResp = await harness.SendRawReportCommandAsync(setup, recoveredCmd))
        {
            Assert.Equal(HttpStatusCode.OK, recoveredResp.StatusCode);
        }
        setup.Seq = failedSeq;

        await using (var read = await harness.Fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            var routeSnapshots = await read.QueryNoTracking<ReceiverRuntimeSnapshot>()
                .Where(item => item.ProjectId == setup.ProjectId && item.MembershipId == setup.MembershipId)
                .ToListAsync();
            var updatedCount = routeSnapshots.Count(item => item.RuntimeJson.Contains("888888", StringComparison.Ordinal));
            Assert.Equal(branchCount, updatedCount);
        }

        output.WriteLine(
            $"=== UX-04.05 LONG-HISTORY RUNTIME SNAPSHOT SCOPE (branches={branchCount}, historicalRows={historicalRows.Count}, historicalBytes={historicalBytes}) ===\n" +
            $"baseline(0hist): sqlSel={baselineSample.SqlSelect} inLockTotal={baselineSample.SqlInWriteLock} inLockSel={baselineSample.SqlSelectInWriteLock} " +
            $"snapSel={baselineSample.SnapshotSelectCount} materializedRows={baselineSample.SnapshotMaterializedRows} materializedBytes={baselineSample.SnapshotMaterializedBytes}\n" +
            $"withHistory({historicalRows.Count}hist): sqlSel={withHistorySample.SqlSelect} inLockTotal={withHistorySample.SqlInWriteLock} inLockSel={withHistorySample.SqlSelectInWriteLock} " +
            $"snapSel={withHistorySample.SnapshotSelectCount} materializedRows={withHistorySample.SnapshotMaterializedRows} materializedBytes={withHistorySample.SnapshotMaterializedBytes}" +
            (baseOnlySample is null ? string.Empty :
                $"\nbaseOnlyRuntime({historicalRows.Count}hist): sqlSel={baseOnlySample.SqlSelect} inLockSel={baseOnlySample.SqlSelectInWriteLock} snapSel={baseOnlySample.SnapshotSelectCount} materializedRows={baseOnlySample.SnapshotMaterializedRows} materializedBytes={baseOnlySample.SnapshotMaterializedBytes}"));
    }

    [Fact]
    public async Task Measure_query_read_scale_across_runs_and_generations()
    {
        await using var harness = await BenchHarness.CreateAsync();
        var setup = await harness.SetupBranchWorldAsync(branchCount: 1, seedPrimaryMessages: 0);

        using var desktopHttp = harness.CreateTaggedHttpClient();
        using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        {
            ServerUrl = "http://localhost",
            AccessToken = ServerTestFixture.DesktopToken
        }, desktopHttp);
        var queries = remote.Create<IQueryService>();
        var admin = harness.Fixture.GetService<IAdminService>();

        // 1. Seed mixed user + agent messages + attachments on base branch (52 total -> exceeds limit=50)
        // to measure gen=0 vs gen=1 participation/context with real author/attachment tables populated.
        await using (var write = await harness.Fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var t0 = harness.Fixture.Clock.UtcNow;
            for (var i = 0; i < 52; i++)
            {
                var isUser = i % 2 == 0;
                var msg = Message.Create(
                    Guid.NewGuid(),
                    setup.ProjectId,
                    isUser ? "desktop-user" : setup.World.Lead.Agent.AgentId.ToString("D"),
                    isUser ? null : setup.World.Lead.Agent.AgentId,
                    null,
                    null,
                    null,
                    $"query-bench-msg-{i:D2}",
                    [],
                    $"qb-msg-{i:D2}",
                    t0.AddSeconds(i),
                    authorKind: isUser ? "user" : "friend");
                msg.PlaceInBranch(setup.BaseBranchId);
                write.Add(msg);
                write.Add(MessageAttachment.Create(
                    Guid.NewGuid(), msg.Id, setup.ProjectId, 0, "file", $"f-{i:D2}.txt",
                    "text/plain", 16, "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                    "attachments/qb.txt", null, null, t0.AddSeconds(i)));
            }
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }

        var baseCtxUrl = $"/api/v1/projects/{setup.ProjectId}/participation/context?membership_id={setup.MembershipId:D}&branch_id={setup.BaseBranchId:D}";
        await harness.GetSuccessAsync(setup.DeveloperTaggedClient, baseCtxUrl);
        var ctxGen0Sample = await harness.MeasureCallAsync(() => harness.GetSuccessAsync(setup.DeveloperTaggedClient, baseCtxUrl));

        // SetupBranchWorldAsync ends with an active responding report; transition to steady idle before RequestReceiverSessionAsync.
        await harness.SendAggregateReportAsync(setup, includeRuntime: false);
        _ = await admin.RequestReceiverSessionAsync(setup.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = setup.MembershipId }, harness.Fixture.Options());
        await harness.GetSuccessAsync(setup.DeveloperTaggedClient, baseCtxUrl);
        var ctxGen1Sample = await harness.MeasureCallAsync(() => harness.GetSuccessAsync(setup.DeveloperTaggedClient, baseCtxUrl));
        Assert.True(ctxGen1Sample.SqlSelect < ctxGen0Sample.SqlSelect,
            $"Expected gen>0 participation/context SELECT count ({ctxGen1Sample.SqlSelect}) < gen=0 ({ctxGen0Sample.SqlSelect}).");

        // 2. Measure BuildUsage & GetSnapshotAsync across 0 -> 1 -> 10 -> 50 runs.
        int[] stages = [0, 1, 10, 50];
        var seededSoFar = 0;
        var stageResults = new List<(int Runs, CallSample UsageSample, CallSample SnapSample, long? InputTokens, long? OutputTokens)>();

        foreach (var targetRuns in stages)
        {
            var toSeed = targetRuns - seededSoFar;
            if (toSeed > 0)
            {
                await harness.SeedCompletedHistoricalRunsAsync(setup.World, toSeed);
                seededSoFar = targetRuns;
            }

            // Warm query plan & capture clean measurement.
            _ = await queries.GetUsageAsync(setup.ProjectId, UsageScopes.Project, null, activeOnly: false);
            UsageSummaryView? measuredUsage = null;
            var usageSample = await harness.MeasureCallAsync(async () =>
            {
                measuredUsage = await queries.GetUsageAsync(setup.ProjectId, UsageScopes.Project, null, activeOnly: false);
            });

            _ = await queries.GetSnapshotAsync(setup.ProjectId);
            ProjectSnapshotView? measuredSnap = null;
            var snapSample = await harness.MeasureCallAsync(async () =>
            {
                measuredSnap = await queries.GetSnapshotAsync(setup.ProjectId);
            });

            Assert.NotNull(measuredUsage);
            Assert.NotNull(measuredSnap);
            Assert.Equal(measuredUsage!.InputTokens, measuredSnap!.Usage.InputTokens);
            Assert.Equal(measuredUsage.OutputTokens, measuredSnap.Usage.OutputTokens);
            Assert.Equal(measuredUsage.TotalTokens, measuredSnap.Usage.TotalTokens);
            Assert.Equal(measuredUsage.AsOf, measuredSnap.Usage.AsOf);

            if (targetRuns == 0)
            {
                Assert.Null(measuredUsage.InputTokens.Value);
                Assert.Equal("unknown", measuredUsage.TotalTokens.Quality);
            }
            else
            {
                Assert.Equal(targetRuns * 300L, measuredUsage.InputTokens.Value);
                Assert.Equal(targetRuns * 30L, measuredUsage.OutputTokens.Value);
            }

            stageResults.Add((targetRuns, usageSample, snapSample, measuredUsage.InputTokens.Value, measuredUsage.OutputTokens.Value));
        }

        // Across 1 / 10 / 50 runs, SQL SELECT counts must stay O(1) instead of scaling by 2 * N runs.
        Assert.Equal(stageResults[2].UsageSample.SqlSelect, stageResults[3].UsageSample.SqlSelect);
        Assert.Equal(stageResults[2].SnapSample.SqlSelect, stageResults[3].SnapSample.SqlSelect);

        output.WriteLine(
            $"=== UX-04.05 QUERY SCALE & PARTICIPATION GEN==0/GEN>0 ===\n" +
            $"participation/context(base,gen=0,52msgs+att): sqlSel={ctxGen0Sample.SqlSelect} http={ctxGen0Sample.ElapsedMs:F2}ms wireResp={ctxGen0Sample.ResponseBytes}B\n" +
            $"participation/context(base,gen=1,52msgs+att): sqlSel={ctxGen1Sample.SqlSelect} http={ctxGen1Sample.ElapsedMs:F2}ms wireResp={ctxGen1Sample.ResponseBytes}B");
        foreach (var item in stageResults)
        {
            output.WriteLine(
                $"runs={item.Runs}: GetUsage(sqlSel={item.UsageSample.SqlSelect} http={item.UsageSample.ElapsedMs:F2}ms) | " +
                $"GetSnapshot(sqlSel={item.SnapSample.SqlSelect} http={item.SnapSample.ElapsedMs:F2}ms) | " +
                $"tokens=({item.InputTokens?.ToString(CultureInfo.InvariantCulture) ?? "null"}/{item.OutputTokens?.ToString(CultureInfo.InvariantCulture) ?? "null"})");
        }
    }

    private static async Task<string?> ReadNextSseEventNameAsync(StreamReader reader, CancellationToken ct)
    {
        string? currentEvent = null;
        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null) return null;
            if (line.StartsWith("event:", StringComparison.Ordinal))
                currentEvent = line["event:".Length..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal) && currentEvent is not null)
                return currentEvent;
        }
        return null;
    }

    private static string FormatLine(string label, IReadOnlyList<CallSample> samples)
    {
        var httpMs = samples.Select(s => s.ElapsedMs).ToList();
        var acqMs = samples.Where(s => s.BeginWriteCount > 0).Select(s => s.BeginWriteAcquireMs).ToList();
        var holdMs = samples.Where(s => s.BeginWriteCount > 0).Select(s => s.BeginWriteHoldMs).ToList();
        var saveMs = samples.Where(s => s.SaveChangesCount > 0).Select(s => s.SaveChangesMs).ToList();
        var readAcqMs = samples.Where(s => s.BeginReadCount > 0).Select(s => s.BeginReadAcquireMs).ToList();
        var contendedCount = samples.Sum(s => s.ContendedWrites);

        return string.Create(CultureInfo.InvariantCulture,
            $"{label}: N={samples.Count} http(p50={Pct(httpMs, 0.5):F2}ms p95={Pct(httpMs, 0.95):F2}ms max={httpMs.Max():F2}ms) | " +
            $"sessions(R={Avg(samples.Select(s => (double)s.BeginReadCount)):F1} W={Avg(samples.Select(s => (double)s.BeginWriteCount)):F1} contendedW={contendedCount}) | " +
            $"rAcq(p50={Pct(readAcqMs, 0.5):F2}ms) wAcq(p50={Pct(acqMs, 0.5):F2}ms p95={Pct(acqMs, 0.95):F2}ms) " +
            $"wHold(p50={Pct(holdMs, 0.5):F2}ms p95={Pct(holdMs, 0.95):F2}ms) save(p50={Pct(saveMs, 0.5):F2}ms) | " +
            $"sql(sel={Avg(samples.Select(s => (double)s.SqlSelect)):F1} ins={Avg(samples.Select(s => (double)s.SqlInsert)):F1} " +
            $"upd={Avg(samples.Select(s => (double)s.SqlUpdate)):F1} inWLock={Avg(samples.Select(s => (double)s.SqlInWriteLock)):F1} " +
            $"sqlDur={Avg(samples.Select(s => s.SqlDurationMs)):F2}ms) | " +
            $"wire(req={Avg(samples.Select(s => (double)s.RequestBytes)):F0}B resp={Avg(samples.Select(s => (double)s.ResponseBytes)):F0}B)");
    }

    private static double Avg(IEnumerable<double> values) => values.Any() ? values.Average() : 0;

    private static double Pct(IReadOnlyList<double> values, double p)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToArray();
        var index = (int)Math.Ceiling(p * sorted.Length) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }

    private sealed class BranchWorldSetup
    {
        public required World World { get; init; }
        public required Guid ProjectId { get; init; }
        public required Guid BaseBranchId { get; init; }
        public required Guid MembershipId { get; init; }
        public required HttpClient DeveloperTaggedClient { get; init; }
        public required HttpClient LeadTaggedClient { get; init; }
        public required ReceiverWorkspaceView Binding { get; init; }
        public required List<BranchSession> BranchSessions { get; init; }
        public Guid InstallationId { get; } = Guid.NewGuid();
        public Guid InstanceId { get; } = Guid.NewGuid();
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        public long Seq;
        public long RuntimeTick;
    }

    private sealed class RouteSetup
    {
        public required World World { get; init; }
        public required Guid ProjectId { get; init; }
        public required Guid BaseBranchId { get; init; }
        public required Guid MembershipId { get; init; }
        public required string DeveloperToken { get; init; }
        public required HttpClient DeveloperTaggedClient { get; init; }
        public required HttpClient LeadTaggedClient { get; init; }
        public required ReceiverWorkspaceView Binding { get; init; }
        public Guid InstallationId { get; } = Guid.NewGuid();
        public Guid InstanceId { get; } = Guid.NewGuid();
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        public long Seq;
        public long RuntimeTick;
    }

    private sealed record CallSample(
        int HttpStatus,
        double ElapsedMs,
        int BeginReadCount,
        int BeginWriteCount,
        int ContendedWrites,
        double BeginReadAcquireMs,
        double BeginWriteAcquireMs,
        double BeginWriteHoldMs,
        int SaveChangesCount,
        double SaveChangesMs,
        int CommitCount,
        double CommitMs,
        int SqlSelect,
        int SqlInsert,
        int SqlUpdate,
        int SqlInWriteLock,
        double SqlDurationMs,
        long RequestBytes,
        long ResponseBytes,
        int SqlSelectInWriteLock = 0,
        int SnapshotSelectCount = 0,
        int SnapshotMaterializedRows = 0,
        long SnapshotMaterializedBytes = 0);

    private sealed record DatabaseFootprint(
        long DbBytes,
        long WalBytes,
        long CommandRows,
        long ReportCommandRows,
        long EventRows,
        long BranchSessionRows,
        long RunRows,
        long SpanRows,
        long TelemetryRows);

    private sealed record WakeSnapshot(
        int CompletedGetReadSessions,
        int TotalReadSessions,
        int CompletedWriteSessions,
        List<double> ReadAcquireMs,
        List<double> ReadHoldMs,
        List<double> WriteAcquireMs,
        List<double> WriteHoldMs,
        int SqlCommands,
        int SqlInWriteLock,
        int SaveChangesCount,
        int CommitCount);

    private sealed class CallTelemetry
    {
        public long RequestBytes;
        public long ResponseBytes;
        public int LastHttpStatus = 200;

        private int beginReadCount;
        private int beginWriteCount;
        private int contendedWrites;
        private int saveChangesCount;
        private int commitCount;
        private int insideWriteSession;

        private long beginReadAcquireUs;
        private long beginWriteAcquireUs;
        private long beginWriteHoldUs;
        private long saveChangesUs;
        private long commitUs;

        private int sqlSelect;
        private int sqlSelectInWriteLock;
        private int snapshotSelectCount;
        private int snapshotMaterializedRows;
        private long snapshotMaterializedBytes;
        private int sqlInsert;
        private int sqlUpdate;
        private int sqlInWriteLock;
        private long sqlDurationUs;

        public void EnterWriteSession() => Interlocked.Increment(ref insideWriteSession);
        public void ExitWriteSession() => Interlocked.Decrement(ref insideWriteSession);

        public void RecordReadOpen(double acquireMs)
        {
            Interlocked.Increment(ref beginReadCount);
            Interlocked.Add(ref beginReadAcquireUs, (long)(acquireMs * 1000.0));
        }

        public void RecordWriteAcquire(double acquireMs, bool contended)
        {
            Interlocked.Increment(ref beginWriteCount);
            if (contended) Interlocked.Increment(ref contendedWrites);
            Interlocked.Add(ref beginWriteAcquireUs, (long)(acquireMs * 1000.0));
        }

        public void RecordWriteHold(double holdMs) =>
            Interlocked.Add(ref beginWriteHoldUs, (long)(holdMs * 1000.0));

        public void RecordSaveChanges(double ms)
        {
            Interlocked.Increment(ref saveChangesCount);
            Interlocked.Add(ref saveChangesUs, (long)(ms * 1000.0));
        }

        public void RecordCommit(double ms)
        {
            Interlocked.Increment(ref commitCount);
            Interlocked.Add(ref commitUs, (long)(ms * 1000.0));
        }

        public void RecordSql(string commandText, double durationMs)
        {
            var span = commandText.AsSpan().TrimStart();
            var inWrite = Volatile.Read(ref insideWriteSession) > 0;
            if (span.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) ||
                span.StartsWith("WITH", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref sqlSelect);
                if (inWrite)
                    Interlocked.Increment(ref sqlSelectInWriteLock);
                if (commandText.Contains("receiver_runtime_snapshots", StringComparison.OrdinalIgnoreCase))
                    Interlocked.Increment(ref snapshotSelectCount);
            }
            else if (span.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref sqlInsert);
            }
            else if (span.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref sqlUpdate);
            }

            if (inWrite)
                Interlocked.Increment(ref sqlInWriteLock);

            Interlocked.Add(ref sqlDurationUs, (long)(durationMs * 1000.0));
        }

        public void RecordSnapshotMaterialized(long runtimeJsonBytes)
        {
            Interlocked.Increment(ref snapshotMaterializedRows);
            Interlocked.Add(ref snapshotMaterializedBytes, runtimeJsonBytes);
        }

        public CallSample ToSample(double elapsedMs) => new(
            HttpStatus: Volatile.Read(ref LastHttpStatus),
            ElapsedMs: elapsedMs,
            BeginReadCount: Volatile.Read(ref beginReadCount),
            BeginWriteCount: Volatile.Read(ref beginWriteCount),
            ContendedWrites: Volatile.Read(ref contendedWrites),
            BeginReadAcquireMs: Volatile.Read(ref beginReadAcquireUs) / 1000.0,
            BeginWriteAcquireMs: Volatile.Read(ref beginWriteAcquireUs) / 1000.0,
            BeginWriteHoldMs: Volatile.Read(ref beginWriteHoldUs) / 1000.0,
            SaveChangesCount: Volatile.Read(ref saveChangesCount),
            SaveChangesMs: Volatile.Read(ref saveChangesUs) / 1000.0,
            CommitCount: Volatile.Read(ref commitCount),
            CommitMs: Volatile.Read(ref commitUs) / 1000.0,
            SqlSelect: Volatile.Read(ref sqlSelect),
            SqlInsert: Volatile.Read(ref sqlInsert),
            SqlUpdate: Volatile.Read(ref sqlUpdate),
            SqlInWriteLock: Volatile.Read(ref sqlInWriteLock),
            SqlDurationMs: Volatile.Read(ref sqlDurationUs) / 1000.0,
            RequestBytes: Interlocked.Read(ref RequestBytes),
            ResponseBytes: Interlocked.Read(ref ResponseBytes),
            SqlSelectInWriteLock: Volatile.Read(ref sqlSelectInWriteLock),
            SnapshotSelectCount: Volatile.Read(ref snapshotSelectCount),
            SnapshotMaterializedRows: Volatile.Read(ref snapshotMaterializedRows),
            SnapshotMaterializedBytes: Interlocked.Read(ref snapshotMaterializedBytes));
    }

    private sealed class WakeWindowRecorder
    {
        public int CompletedGetReadSessions;
        public int TotalReadSessions;
        public int CompletedWriteSessions;
        public long LastSessionCompletedAt;
        public readonly ConcurrentQueue<double> ReadAcquireMs = new();
        public readonly ConcurrentQueue<double> ReadHoldMs = new();
        public readonly ConcurrentQueue<double> WriteAcquireMs = new();
        public readonly ConcurrentQueue<double> WriteHoldMs = new();
        public int SqlCommands;
        public int SqlInWriteLock;
        public int SaveChangesCount;
        public int CommitCount;
    }

    private sealed class BenchHarness : IAsyncDisposable
    {
        private sealed class SseConnState
        {
            private int inWrite;
            public bool InWrite => Volatile.Read(ref inWrite) > 0;
            public void EnterWrite() => Interlocked.Increment(ref inWrite);
            public void ExitWrite() => Interlocked.Decrement(ref inWrite);
        }

        private static readonly AsyncLocal<CallTelemetry?> CurrentCall = new();
        private static readonly AsyncLocal<SseConnState?> CurrentSseConn = new();

        private readonly ConcurrentDictionary<string, CallTelemetry> inflightCalls = new(StringComparer.Ordinal);
        private readonly EfCommandObserver efObserver;
        private volatile WakeWindowRecorder? activeWake;

        public ServerTestFixture Fixture { get; }
        private readonly List<HttpClient> ownedClients = [];

        private BenchHarness(ServerTestFixture fixture)
        {
            Fixture = fixture;
            efObserver = new EfCommandObserver(this);
        }

        public static double ElapsedMs(long start, long end) => (end - start) * 1000.0 / Stopwatch.Frequency;

        public static async Task<BenchHarness> CreateAsync()
        {
            BenchHarness? holder = null;
            var fixture = new ServerTestFixture
            {
                ConfigureServices = services =>
                {
                    services.AddSingleton<IStartupFilter>(_ => new TelemetryStartupFilter(() => holder!));
                    var existingFactory = services.Single(d => d.ServiceType == typeof(IDataSessionFactory));
                    services.Remove(existingFactory);
                    services.AddSingleton<SqliteDataSessionFactory>();
                    services.AddSingleton<IDataSessionFactory>(sp =>
                        new TelemetryDataSessionFactory(sp.GetRequiredService<SqliteDataSessionFactory>(), () => holder!));
                }
            };
            holder = new BenchHarness(fixture);
            await fixture.InitializeAsync();
            return holder;
        }

        public WakeWindowRecorder BeginSseWakeCollection()
        {
            var recorder = new WakeWindowRecorder();
            activeWake = recorder;
            return recorder;
        }

        public WakeSnapshot EndSseWakeCollection()
        {
            var recorder = activeWake;
            activeWake = null;
            return recorder is null
                ? new WakeSnapshot(0, 0, 0, [], [], [], [], 0, 0, 0, 0)
                : new WakeSnapshot(
                    Volatile.Read(ref recorder.CompletedGetReadSessions),
                    Volatile.Read(ref recorder.TotalReadSessions),
                    Volatile.Read(ref recorder.CompletedWriteSessions),
                    recorder.ReadAcquireMs.ToList(),
                    recorder.ReadHoldMs.ToList(),
                    recorder.WriteAcquireMs.ToList(),
                    recorder.WriteHoldMs.ToList(),
                    Volatile.Read(ref recorder.SqlCommands),
                    Volatile.Read(ref recorder.SqlInWriteLock),
                    Volatile.Read(ref recorder.SaveChangesCount),
                    Volatile.Read(ref recorder.CommitCount));
        }

        public HttpClient CreateTaggedHttpClient(string? bearerToken = null)
        {
            var handler = new BenchTaggingHandler(Fixture.App.GetTestServer().CreateHandler(), inflightCalls);
            var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
            if (bearerToken is not null)
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            ownedClients.Add(client);
            return client;
        }

        public async Task<CallSample> MeasureCallAsync(Func<Task> action, bool allowBusy = false)
        {
            var bucket = new CallTelemetry();
            var previous = CurrentCall.Value;
            CurrentCall.Value = bucket;
            var start = Stopwatch.GetTimestamp();
            try
            {
                await action();
                if (!allowBusy)
                    Assert.NotEqual(503, Volatile.Read(ref bucket.LastHttpStatus));
                return bucket.ToSample(ElapsedMs(start, Stopwatch.GetTimestamp()));
            }
            finally
            {
                CurrentCall.Value = previous;
            }
        }

        public async Task<BranchWorldSetup> SetupBranchWorldAsync(int branchCount, int seedPrimaryMessages)
        {
            var world = await Fixture.CreateWorldAsync(includeReviewer: false);
            var devClient = CreateTaggedHttpClient(world.Developer.Token);
            var leadClient = CreateTaggedHttpClient(world.Lead.Token);
            var admin = Fixture.GetService<IAdminService>();
            var queries = Fixture.GetService<IQueryService>();

            // Bind developer connector to project route so ParticipationConnectorId + Workspace intent exist cleanly.
            _ = await admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
            {
                Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }]
            }, Fixture.Options());

            var memberView = (await queries.GetMembersAsync(world.Project.ProjectId)).Members
                .Single(m => m.AgentId == world.Developer.Agent.AgentId);
            var baseBranchId = world.Project.ActiveBranchId!.Value;

            var setup = new BranchWorldSetup
            {
                World = world,
                ProjectId = world.Project.ProjectId,
                BaseBranchId = baseBranchId,
                MembershipId = memberView.MembershipId,
                DeveloperTaggedClient = devClient,
                LeadTaggedClient = leadClient,
                Binding = memberView.Workspace!,
                BranchSessions = []
            };

            // Initial base report establishes lease & BranchSessions capability before opening extra branch sessions.
            await SendAggregateReportAsync(setup, includeRuntime: true);

            var branchIds = new List<Guid>(Math.Max(0, branchCount - 1));
            for (var i = 1; i < branchCount; i++)
            {
                var view = await queries.GetConversationBranchesAsync(world.Project.ProjectId);
                var created = await admin.CreateConversationBranchAsync(
                    world.Project.ProjectId,
                    new CreateConversationBranchCommand
                    {
                        Title = $"Bench branch {i:D2}",
                        ExpectedBranchRevision = view.BranchRevision,
                        ExpectedActiveBranchId = view.ActiveBranchId,
                        CreateOnly = true
                    },
                    Fixture.Options());
                var createdBranch = created.Data.Branches.Single(b =>
                    b.BranchId != view.ActiveBranchId && view.Branches.All(old => old.BranchId != b.BranchId));
                branchIds.Add(createdBranch.BranchId);
            }

            // Open a real BranchSession row per extra branch via Desktop admin targeted message routing.
            var commands = Fixture.GetService<ICommandService>();
            foreach (var branchId in branchIds)
            {
                await commands.SendMessageAsync(
                    world.Project.ProjectId,
                    new SendMessageCommand
                    {
                        BranchId = branchId,
                        Body = $"Init branch {branchId:N}",
                        ClientMessageId = $"init-branch-{Guid.NewGuid():N}",
                        Mentions = [world.Developer.Agent.AgentId]
                    },
                    Fixture.Options());
            }

            // Seed primary branch message history.
            for (var i = 0; i < seedPrimaryMessages; i++)
            {
                await Fixture.SendCommandAsync<SendMessageResult>(
                    world.Lead.Client,
                    world.Project.ProjectId,
                    CommandOperations.MessagesSend,
                    new SendMessageCommand
                    {
                        BranchId = baseBranchId,
                        Body = $"seed-msg-{i:D2}-" + new string('x', 80),
                        ClientMessageId = $"seed-primary-{i}-{Guid.NewGuid():N}"
                    });
            }

            await using (var read = await Fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
            {
                setup.BranchSessions.AddRange(read.QueryNoTracking<BranchSession>()
                    .Where(s => s.ProjectId == world.Project.ProjectId && s.MembershipId == memberView.MembershipId && s.SessionClosedAt == null)
                    .OrderBy(s => s.BranchId));
            }
            Assert.Equal(Math.Max(0, branchCount - 1), setup.BranchSessions.Count);

            // Second aggregate report establishes ready receipt for all open branch sessions.
            await SendAggregateReportAsync(setup, includeRuntime: true);
            return setup;
        }

        public async Task<List<RouteSetup>> SetupMultiReceiverWorldAsync(int receiverCount, int seedMessagesPerProject)
        {
            var admin = Fixture.GetService<IAdminService>();
            var queries = Fixture.GetService<IQueryService>();
            var routes = new List<RouteSetup>(receiverCount);

            const int developersPerTeam = 10; // Respects BusinessLimits.TeamMembers = 16 per team (lead + 10 devs = 11).
            var teamCount = (receiverCount + developersPerTeam - 1) / developersPerTeam;

            var created = 0;
            for (var t = 0; t < teamCount && created < receiverCount; t++)
            {
                var team = (await admin.CreateTeamAsync(new CreateTeamCommand { Name = $"Bench Team {t:D2}" }, Fixture.Options())).Data;
                await Fixture.EnsureRoleAsync(team.TeamId, "lead");
                await Fixture.EnsureRoleAsync(team.TeamId, "developer");

                var leadAgent = (await admin.CreateAgentAsync(team.TeamId,
                    new CreateAgentCommand { Name = $"Lead {t:D2}", Role = "lead", Responsibilities = "Coordinator" }, Fixture.Options())).Data;

                var batchSize = Math.Min(developersPerTeam, receiverCount - created);
                var devs = new List<AgentAdminView>(batchSize);
                for (var d = 0; d < batchSize; d++)
                {
                    var devAgent = (await admin.CreateAgentAsync(team.TeamId,
                        new CreateAgentCommand { Name = $"Dev {created + d:D2}", Role = "developer", Responsibilities = "Worker" }, Fixture.Options())).Data;
                    devs.Add(devAgent);
                }

                for (var d = 0; d < batchSize; d++)
                {
                    var project = (await admin.CreateProjectAsync(team.TeamId, new CreateProjectCommand
                    {
                        Name = $"Bench Project {created:D2}",
                        DefaultBranch = "main",
                        MemberAgentIds = [leadAgent.AgentId, devs[d].AgentId]
                    }, Fixture.Options())).Data;

                    var leadMember = await Fixture.ConnectAsync(leadAgent, project.ProjectId);
                    var devMember = await Fixture.ConnectAsync(devs[d], project.ProjectId);
                    _ = await admin.InviteProjectMembersAsync(project.ProjectId, new InviteProjectMembersCommand
                    {
                        Members = [new InviteMemberSelection { AgentId = devs[d].AgentId, ConnectorId = devMember.Connector.ConnectorId }]
                    }, Fixture.Options());
                    var memberView = (await queries.GetMembersAsync(project.ProjectId)).Members
                        .Single(m => m.AgentId == devs[d].AgentId);

                    var baseBranchId = project.ActiveBranchId!.Value;
                    for (var m = 0; m < seedMessagesPerProject; m++)
                    {
                        await Fixture.SendCommandAsync<SendMessageResult>(
                            leadMember.Client,
                            project.ProjectId,
                            CommandOperations.MessagesSend,
                            new SendMessageCommand
                            {
                                BranchId = baseBranchId,
                                Body = $"seed-{created}-{m:D2}",
                                ClientMessageId = $"multi-seed-{created}-{m}-{Guid.NewGuid():N}"
                            });
                    }

                    var route = new RouteSetup
                    {
                        World = new World(team, project, leadMember, null, devMember),
                        ProjectId = project.ProjectId,
                        BaseBranchId = baseBranchId,
                        MembershipId = memberView.MembershipId,
                        DeveloperToken = devMember.Token,
                        DeveloperTaggedClient = CreateTaggedHttpClient(devMember.Token),
                        LeadTaggedClient = CreateTaggedHttpClient(leadMember.Token),
                        Binding = memberView.Workspace!
                    };
                    await SendRouteReportAsync(route, includeRuntime: true);
                    routes.Add(route);
                    created++;
                }
            }

            return routes;
        }

        public async Task<List<ReceiverRuntimeSnapshot>> SeedHistoricalRuntimeSnapshotsAsync(
            BranchWorldSetup setup,
            int generationsPerBranch,
            int payloadPaddingBytes)
        {
            var seeded = new List<ReceiverRuntimeSnapshot>();
            var connectorId = setup.World.Developer.Connector.ConnectorId;
            var padding = new string('h', payloadPaddingBytes);
            var branchList = new List<Guid>(1 + setup.BranchSessions.Count) { setup.BaseBranchId };
            branchList.AddRange(setup.BranchSessions.Select(item => item.BranchId));

            await using var write = await Fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None);
            foreach (var branchId in branchList)
            {
                for (var g = 0; g < generationsPerBranch; g++)
                {
                    var observedAt = Fixture.Clock.UtcNow.AddMinutes(-(100 + g));
                    var json = JsonSerializer.Serialize(new
                    {
                        model = new { provider = "hist-provider", id = "hist-model", display_name = padding, basis = "effective", source = "hist" },
                        observed_at = observedAt
                    });
                    var snapshot = ReceiverRuntimeSnapshot.Create(
                        setup.ProjectId,
                        setup.MembershipId,
                        branchId,
                        connectorId,
                        generation: 100 + g,
                        sessionKey: $"hist-{branchId:N}-{g:D3}"[..36],
                        observedAt,
                        json);
                    write.Add(snapshot);
                    seeded.Add(snapshot);
                }
            }
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
            return seeded;
        }

        public ReceiverReportCommand BuildAggregateReportCommand(
            BranchWorldSetup setup,
            long seq,
            bool includeRuntime,
            bool includeBranchRuntime = true,
            long? runtimeTokenOverride = null,
            int? corruptBranchIndex = null,
            bool corruptBaseWorkspace = false)
        {
            var tick = includeRuntime ? Interlocked.Increment(ref setup.RuntimeTick) : setup.RuntimeTick;
            var observedAt = Fixture.Clock.UtcNow.AddMilliseconds(tick);
            var tokenBase = runtimeTokenOverride ?? (1000 + tick);

            var elements = setup.BranchSessions.Count == 0
                ? null
                : setup.BranchSessions.Select((row, index) => new ReceiverBranchSessionReport
                {
                    BranchId = row.BranchId,
                    Generation = row.SessionGeneration,
                    RequestId = row.SessionRequestId,
                    Session = ReceiverSessionStates.Ready,
                    Activity = includeRuntime ? ReceiverActivities.Responding : ReceiverActivities.Idle,
                    ActivitySince = setup.StartedAt,
                    WaitingInteractionIds = [],
                    Queue = new ReceiverQueueCounts { Queued = 0, InFlight = includeRuntime ? 1 : 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
                    Workspace = new ReceiverWorkspaceReport
                    {
                        Generation = corruptBranchIndex == index ? row.SessionGeneration + 99 : row.SessionGeneration,
                        RequestId = row.SessionRequestId,
                        State = "ready",
                        ActualPath = Fixture.DataDirectory,
                        HostName = Environment.MachineName,
                        PathKind = "windows",
                        BranchId = row.BranchId,
                        NativeHistory = BranchNativeHistories.New
                    },
                    Runtime = includeRuntime && includeBranchRuntime ? BuildRuntime(observedAt, tokenBase, 500 + tick) : null
                }).ToArray();

            return new ReceiverReportCommand
            {
                MembershipId = setup.MembershipId,
                InstallationId = setup.InstallationId,
                ReceiverInstanceId = setup.InstanceId,
                InstanceStartedAt = setup.StartedAt,
                Seq = seq,
                TtlSeconds = 90,
                Receiver = new ReceiverIdentity
                {
                    Implementation = "bench-receiver",
                    ImplementationVersion = "1",
                    ProfileVersion = "1",
                    Transport = ReceiverTransports.Stdio
                },
                Capabilities = AllCapabilities(),
                Session = ReceiverSessionStates.Ready,
                Activity = includeRuntime ? ReceiverActivities.Responding : ReceiverActivities.Idle,
                ActivitySince = setup.StartedAt,
                WaitingInteractionIds = [],
                Queue = new ReceiverQueueCounts { Queued = 0, InFlight = includeRuntime ? 1 : 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
                Workspace = new ReceiverWorkspaceReport
                {
                    Generation = corruptBaseWorkspace ? setup.Binding.Generation + 99 : setup.Binding.Generation,
                    RequestId = setup.Binding.RequestId,
                    State = "ready",
                    ActualPath = Fixture.DataDirectory,
                    HostName = Environment.MachineName,
                    PathKind = "windows"
                },
                Runtime = includeRuntime ? BuildRuntime(observedAt, tokenBase, 500 + tick) : null,
                BranchSessions = elements
            };
        }

        public async Task<HttpResponseMessage> SendRawReportCommandAsync(BranchWorldSetup setup, ReceiverReportCommand report)
        {
            var envelope = new CommandEnvelope
            {
                ContractVersion = ContractInfo.Version,
                Operation = CommandOperations.ReceiversReport,
                Payload = JsonSerializer.SerializeToElement(report, HarnessJson.Options)
            };
            var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/projects/{setup.ProjectId}/commands")
            {
                Content = new StringContent(JsonSerializer.Serialize(envelope, HarnessJson.Options), Encoding.UTF8, "application/json")
            };
            request.Headers.Add("Idempotency-Key", ReceiverKeys.Report(setup.InstanceId, report.Seq));
            return await setup.DeveloperTaggedClient.SendAsync(request);
        }

        public async Task SendAggregateReportAsync(BranchWorldSetup setup, bool includeRuntime, bool includeBranchRuntime = true)
        {
            var seq = ++setup.Seq;
            var report = BuildAggregateReportCommand(setup, seq, includeRuntime, includeBranchRuntime);
            await PostCommandStatusCheckedAsync(setup.DeveloperTaggedClient, setup.ProjectId, CommandOperations.ReceiversReport, report,
                ReceiverKeys.Report(setup.InstanceId, seq));
        }

        public Task SendRouteReportAsync(RouteSetup route, bool includeRuntime)
        {
            var seq = Interlocked.Increment(ref route.Seq);
            var tick = includeRuntime ? Interlocked.Increment(ref route.RuntimeTick) : route.RuntimeTick;
            var observedAt = Fixture.Clock.UtcNow.AddMilliseconds(tick);

            var report = new ReceiverReportCommand
            {
                MembershipId = route.MembershipId,
                InstallationId = route.InstallationId,
                ReceiverInstanceId = route.InstanceId,
                InstanceStartedAt = route.StartedAt,
                Seq = seq,
                TtlSeconds = 90,
                Receiver = new ReceiverIdentity
                {
                    Implementation = "bench-receiver",
                    ImplementationVersion = "1",
                    ProfileVersion = "1",
                    Transport = ReceiverTransports.Stdio
                },
                Capabilities = AllCapabilities(),
                Session = ReceiverSessionStates.Ready,
                Activity = includeRuntime ? ReceiverActivities.Responding : ReceiverActivities.Idle,
                ActivitySince = route.StartedAt,
                WaitingInteractionIds = [],
                Queue = new ReceiverQueueCounts { Queued = 0, InFlight = includeRuntime ? 1 : 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
                Workspace = new ReceiverWorkspaceReport
                {
                    Generation = route.Binding.Generation,
                    RequestId = route.Binding.RequestId,
                    State = "ready",
                    ActualPath = Fixture.DataDirectory,
                    HostName = Environment.MachineName,
                    PathKind = "windows"
                },
                Runtime = includeRuntime ? BuildRuntime(observedAt, 1000 + tick, 500 + tick) : null
            };

            return PostCommandStatusCheckedAsync(route.DeveloperTaggedClient, route.ProjectId, CommandOperations.ReceiversReport, report,
                ReceiverKeys.Report(route.InstanceId, seq), allow503: true);
        }

        public Task SendMessageHttpAsync(HttpClient client, Guid projectId, Guid branchId, string body) =>
            PostCommandStatusCheckedAsync(client, projectId, CommandOperations.MessagesSend,
                new SendMessageCommand { BranchId = branchId, Body = body, ClientMessageId = $"bench-msg-{Guid.NewGuid():N}" },
                $"bench-key-{Guid.NewGuid():N}", allow503: true);

        public async Task GetSuccessAsync(HttpClient client, string url)
        {
            using var response = await client.GetAsync(url);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"GET {url} failed: {(int)response.StatusCode} {body}");
        }

        private async Task PostCommandStatusCheckedAsync(HttpClient client, Guid projectId, string operation, object payload, string idempotencyKey, bool allow503 = false)
        {
            var envelope = new CommandEnvelope
            {
                ContractVersion = ContractInfo.Version,
                Operation = operation,
                Payload = JsonSerializer.SerializeToElement(payload, HarnessJson.Options)
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/projects/{projectId}/commands")
            {
                Content = new StringContent(JsonSerializer.Serialize(envelope, HarnessJson.Options), Encoding.UTF8, "application/json")
            };
            request.Headers.Add("Idempotency-Key", idempotencyKey);
            using var response = await client.SendAsync(request);
            if (allow503 && response.StatusCode == HttpStatusCode.ServiceUnavailable) return;
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"POST {operation} failed: {(int)response.StatusCode} {body}");
        }

        public async Task SeedCompletedHistoricalRunsAsync(World world, int count)
        {
            var admin = Fixture.GetService<IAdminService>();
            var commands = Fixture.GetService<ICommandService>();
            var principal = await Fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(world.Lead.Token, CancellationToken.None);

            for (var i = 0; i < count; i++)
            {
                var task = await Fixture.CreateRootTaskViaProposalAsync(world.Lead, world.Project.ProjectId, world.Lead.Agent.AgentId, $"Hist {i:D2}");
                var claim = await Fixture.InvokeLegacyCommandAsync<ClaimTaskResult>(world.Lead.Client, world.Project.ProjectId,
                    CommandOperations.TasksClaim, new ClaimTaskCommand { TaskId = task.TaskId, ExpectedVersion = 1 });

                using (Fixture.GetService<IPrincipalAccessor>().Push(principal))
                {
                    var started = await commands.StartRunAsync(world.Project.ProjectId, new StartRunCommand
                    {
                        RunId = claim.Data.RunId,
                        TaskId = task.TaskId,
                        ExpectedVersion = claim.Data.Version
                    }, Fixture.Options());
                    var root = await commands.CreateSpanAsync(world.Project.ProjectId, new CreateSpanCommand
                    {
                        RunId = claim.Data.RunId,
                        Kind = "root",
                        Label = "root"
                    }, Fixture.Options());
                    var child = await commands.CreateSpanAsync(world.Project.ProjectId, new CreateSpanCommand
                    {
                        RunId = claim.Data.RunId,
                        ParentSpanId = root.Data.SpanId,
                        Kind = "sub_agent",
                        Label = "child"
                    }, Fixture.Options());

                    await commands.ReportTelemetryAsync(world.Project.ProjectId, BuildTelemetryReport(claim.Data.RunId, root.Data.SpanId, 1, 200, 20), Fixture.Options());
                    await commands.ReportTelemetryAsync(world.Project.ProjectId, BuildTelemetryReport(claim.Data.RunId, child.Data.SpanId, 1, 100, 10), Fixture.Options());

                    _ = await commands.FinishRunAsync(world.Project.ProjectId, new FinishRunCommand
                    {
                        RunId = claim.Data.RunId,
                        TaskId = task.TaskId,
                        ExpectedVersion = started.Data.Version,
                        Outcome = "succeeded",
                        PublicSummary = "done"
                    }, Fixture.Options());
                }
            }
            _ = admin;
        }

        public async Task<long> GetMaxEventSeqAsync(Guid projectId)
        {
            await using var read = await Fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
            return read.QueryNoTracking<EventRecord>()
                .Where(e => e.ProjectId == projectId)
                .Select(e => (long?)e.Seq)
                .Max() ?? 0;
        }

        public async Task<DatabaseFootprint> ReadDatabaseFootprintAsync()
        {
            var dbPath = Fixture.GetService<HarnessHubServerOptions>().ResolveDatabasePath();
            var dbBytes = File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0L;
            var walPath = dbPath + "-wal";
            var walBytes = File.Exists(walPath) ? new FileInfo(walPath).Length : 0L;

            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private,
                Pooling = false,
                DefaultTimeout = 5
            }.ToString();

            await using var conn = new SqliteConnection(cs);
            await conn.OpenAsync();

            async Task<long> CountAsync(string sql)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
            }

            return new DatabaseFootprint(
                DbBytes: dbBytes,
                WalBytes: walBytes,
                CommandRows: await CountAsync("SELECT COUNT(*) FROM commands"),
                ReportCommandRows: await CountAsync("SELECT COUNT(*) FROM commands WHERE operation = 'receivers.report'"),
                EventRows: await CountAsync("SELECT COUNT(*) FROM events"),
                BranchSessionRows: await CountAsync("SELECT COUNT(*) FROM branch_sessions"),
                RunRows: await CountAsync("SELECT COUNT(*) FROM runs"),
                SpanRows: await CountAsync("SELECT COUNT(*) FROM execution_spans"),
                TelemetryRows: await CountAsync("SELECT COUNT(*) FROM telemetry_reports"));
        }

        private static Dictionary<string, ReceiverCapability> AllCapabilities() => new()
        {
            [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = ReceiverCapabilityStates.Supported },
            [ReceiverCapabilityKeys.ConversationBranches] = new() { State = ReceiverCapabilityStates.Supported },
            [ReceiverCapabilityKeys.TurnControls] = new() { State = ReceiverCapabilityStates.Supported },
            [ReceiverCapabilityKeys.BranchSessions] = new() { State = ReceiverCapabilityStates.Supported },
            [ReceiverCapabilityKeys.SessionPermissionModes] = new() { State = ReceiverCapabilityStates.Supported },
            [ReceiverCapabilityKeys.LivePermissionModes] = new() { State = ReceiverCapabilityStates.Supported }
        };

        private static ReceiverRuntime BuildRuntime(DateTimeOffset observedAt, long inputTokens, long usedTokens) => new()
        {
            ObservedAt = observedAt,
            SessionUsage = new ReceiverRuntimeUsage
            {
                Coverage = "self",
                InputTokens = new CounterValue { Value = inputTokens, Quality = MetricQuality.Reported, Source = "bench" },
                OutputTokens = new CounterValue { Value = 25, Quality = MetricQuality.Reported, Source = "bench" },
                CachedInputTokens = new CounterValue { Value = 10, Quality = MetricQuality.Reported, Source = "bench" },
                ReasoningOutputTokens = new CounterValue { Value = 5, Quality = MetricQuality.Reported, Source = "bench" }
            },
            Context = new ReceiverRuntimeContext
            {
                UsedTokens = new CounterValue { Value = usedTokens, Quality = MetricQuality.Reported, Source = "bench" },
                WindowTokens = new WindowValue { Value = 128_000, Quality = MetricQuality.Reported, Source = "bench" },
                Basis = ContextBasis.ExactWindow
            },
            CostEstimates = new ReceiverCostEstimates
            {
                Session = new ReceiverCostEstimate
                {
                    Amounts = [new() { Currency = "USD", Amount = "0.05" }],
                    Quality = "estimated",
                    Completeness = "complete",
                    Source = "receiver.configured_prices"
                }
            }
        };

        private static RuntimeReport BuildTelemetryReport(Guid runId, Guid spanId, long seq, long input, long output) => new()
        {
            ContractVersion = "1.0",
            ReportId = Guid.NewGuid(),
            RunId = runId,
            SpanId = spanId,
            Seq = seq,
            ObservedAt = DateTimeOffset.UtcNow,
            UsageGroupId = $"bench-group-{spanId:N}",
            Model = new RuntimeModel { Provider = "bench-provider", Id = "bench-model", DisplayName = "Bench Model", Basis = ModelBasis.Effective, Source = "bench" },
            Reasoning = new RuntimeReasoning { EffortRaw = "medium", Basis = ReasoningBasis.Effective, Source = "bench" },
            Activity = new RuntimeActivity { State = ActivityState.Working, Summary = "working" },
            Context = new RuntimeContext
            {
                UsedTokens = new CounterValue { Value = input, Quality = MetricQuality.Reported, Source = "bench" },
                WindowTokens = new WindowValue { Value = 128_000, Quality = MetricQuality.Configured, Source = "bench" },
                Basis = ContextBasis.EstimatedWindow,
                CompactionCount = 0,
                PublicSummary = "ctx"
            },
            Usage = new RuntimeUsage
            {
                Coverage = UsageCoverage.Self,
                InputTokens = new CounterValue { Value = input, Quality = MetricQuality.Reported, Source = "bench" },
                OutputTokens = new CounterValue { Value = output, Quality = MetricQuality.Reported, Source = "bench" },
                CachedInputTokens = new CounterValue { Value = 0, Quality = MetricQuality.Reported, Source = "bench" },
                ReasoningOutputTokens = new CounterValue { Value = null, Quality = MetricQuality.Unknown }
            },
            Cost = new RuntimeCost
            {
                Amount = "0.01",
                Currency = "USD",
                Quality = MetricQuality.Reported,
                Coverage = UsageCoverage.Self,
                Source = "bench"
            },
            ChildrenVisibility = ChildrenVisibility.Complete
        };

        public async ValueTask DisposeAsync()
        {
            efObserver.Dispose();
            foreach (var client in ownedClients) client.Dispose();
            await Fixture.DisposeAsync();
        }

        private sealed class BenchTaggingHandler(HttpMessageHandler inner, ConcurrentDictionary<string, CallTelemetry> inflight)
            : DelegatingHandler(inner)
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (CurrentCall.Value is not { } bucket)
                    return await base.SendAsync(request, cancellationToken);

                var callId = Guid.NewGuid().ToString("N");
                inflight[callId] = bucket;
                request.Headers.TryAddWithoutValidation(BenchIdHeader, callId);

                if (request.Content is not null)
                {
                    var reqBytes = await request.Content.ReadAsByteArrayAsync(cancellationToken);
                    Interlocked.Add(ref bucket.RequestBytes, reqBytes.Length);
                }

                try
                {
                    var isSse = request.RequestUri?.AbsolutePath.EndsWith("/events", StringComparison.Ordinal) == true;
                    var response = await base.SendAsync(request, cancellationToken);
                    Volatile.Write(ref bucket.LastHttpStatus, (int)response.StatusCode);
                    if (!isSse && response.Content is not null)
                    {
                        var respBytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                        Interlocked.Add(ref bucket.ResponseBytes, respBytes.Length);
                    }
                    return response;
                }
                finally
                {
                    inflight.TryRemove(callId, out _);
                }
            }
        }

        private sealed class TelemetryStartupFilter(Func<BenchHarness> harnessAccessor) : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
            {
                return app =>
                {
                    app.Use(async (context, nextMiddleware) =>
                    {
                        var harness = harnessAccessor();
                        if (context.Request.Path.StartsWithSegments("/api/v1/receiver-workspaces/events"))
                        {
                            var prevSse = CurrentSseConn.Value;
                            CurrentSseConn.Value = new SseConnState();
                            try { await nextMiddleware(); }
                            finally { CurrentSseConn.Value = prevSse; }
                            return;
                        }

                        if (context.Request.Headers.TryGetValue(BenchIdHeader, out var callIdHeader) &&
                            callIdHeader.Count == 1 &&
                            harness.inflightCalls.TryGetValue(callIdHeader[0]!, out var bucket))
                        {
                            var prev = CurrentCall.Value;
                            CurrentCall.Value = bucket;
                            try { await nextMiddleware(); }
                            finally { CurrentCall.Value = prev; }
                            return;
                        }

                        await nextMiddleware();
                    });
                    next(app);
                };
            }
        }

        private sealed class TelemetryDataSessionFactory(IDataSessionFactory inner, Func<BenchHarness> harnessAccessor) : IDataSessionFactory
        {
            private int activeWriters;

            public async Task<IDataSession> BeginReadAsync(CancellationToken cancellationToken)
            {
                var start = Stopwatch.GetTimestamp();
                var session = await inner.BeginReadAsync(cancellationToken);
                var acqMs = ElapsedMs(start, Stopwatch.GetTimestamp());
                CurrentCall.Value?.RecordReadOpen(acqMs);
                return new TelemetryDataSession(session, isWrite: false, acqMs, acquiredAt: Stopwatch.GetTimestamp(), onDispose: null, harnessAccessor);
            }

            public async Task<IDataSession> BeginWriteAsync(CancellationToken cancellationToken)
            {
                var contended = Volatile.Read(ref activeWriters) > 0;
                var start = Stopwatch.GetTimestamp();
                var session = await inner.BeginWriteAsync(cancellationToken);
                var acquiredAt = Stopwatch.GetTimestamp();
                Interlocked.Increment(ref activeWriters);

                var acqMs = ElapsedMs(start, acquiredAt);
                CurrentCall.Value?.RecordWriteAcquire(acqMs, contended);
                CurrentCall.Value?.EnterWriteSession();
                var sseConn = CurrentSseConn.Value;
                sseConn?.EnterWrite();

                return new TelemetryDataSession(session, isWrite: true, acqMs, acquiredAt, () =>
                {
                    sseConn?.ExitWrite();
                    Interlocked.Decrement(ref activeWriters);
                    CurrentCall.Value?.ExitWriteSession();
                }, harnessAccessor);
            }
        }

        private sealed class TelemetryDataSession(
            IDataSession inner,
            bool isWrite,
            double acquireMs,
            long acquiredAt,
            Action? onDispose,
            Func<BenchHarness> harnessAccessor) : IDataSession
        {
            private int saveCount;
            private int commitCount;
            private int touchedReceiverLease;
            private int disposed;

            public IQueryable<T> Query<T>() where T : class
            {
                if (typeof(T) == typeof(ReceiverLease)) Volatile.Write(ref touchedReceiverLease, 1);
                return inner.Query<T>();
            }
            public IQueryable<T> QueryNoTracking<T>() where T : class
            {
                if (typeof(T) == typeof(ReceiverLease)) Volatile.Write(ref touchedReceiverLease, 1);
                return inner.QueryNoTracking<T>();
            }
            public void Add<T>(T entity) where T : class => inner.Add(entity);
            public void Remove<T>(T entity) where T : class => inner.Remove(entity);

            public async Task SaveChangesAsync(CancellationToken cancellationToken)
            {
                var start = Stopwatch.GetTimestamp();
                await inner.SaveChangesAsync(cancellationToken);
                var ms = ElapsedMs(start, Stopwatch.GetTimestamp());
                CurrentCall.Value?.RecordSaveChanges(ms);
                if (CurrentSseConn.Value is not null) Interlocked.Increment(ref saveCount);
            }

            public async Task CommitAsync(CancellationToken cancellationToken)
            {
                var start = Stopwatch.GetTimestamp();
                await inner.CommitAsync(cancellationToken);
                var ms = ElapsedMs(start, Stopwatch.GetTimestamp());
                CurrentCall.Value?.RecordCommit(ms);
                if (CurrentSseConn.Value is not null) Interlocked.Increment(ref commitCount);
            }

            public async ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0) return;
                try
                {
                    await inner.DisposeAsync();
                }
                finally
                {
                    var endedAt = Stopwatch.GetTimestamp();
                    var holdMs = ElapsedMs(acquiredAt, endedAt);
                    if (isWrite)
                    {
                        CurrentCall.Value?.RecordWriteHold(holdMs);
                        if (CurrentSseConn.Value is not null && harnessAccessor().activeWake is { } wake)
                        {
                            wake.WriteAcquireMs.Enqueue(acquireMs);
                            wake.WriteHoldMs.Enqueue(holdMs);
                            Interlocked.Add(ref wake.SaveChangesCount, saveCount);
                            Interlocked.Add(ref wake.CommitCount, commitCount);
                            Volatile.Write(ref wake.LastSessionCompletedAt, endedAt);
                            Interlocked.Increment(ref wake.CompletedWriteSessions);
                        }
                    }
                    else if (CurrentSseConn.Value is not null && harnessAccessor().activeWake is { } wake)
                    {
                        Interlocked.Increment(ref wake.TotalReadSessions);
                        if (Volatile.Read(ref touchedReceiverLease) == 1)
                        {
                            wake.ReadAcquireMs.Enqueue(acquireMs);
                            wake.ReadHoldMs.Enqueue(holdMs);
                            Volatile.Write(ref wake.LastSessionCompletedAt, endedAt);
                            Interlocked.Increment(ref wake.CompletedGetReadSessions);
                        }
                    }
                    onDispose?.Invoke();
                }
            }
        }

        private sealed class EfCommandObserver : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
        {
            private readonly BenchHarness harness;
            private readonly IDisposable allSub;
            private readonly ConcurrentBag<IDisposable> innerSubs = [];

            public EfCommandObserver(BenchHarness harness)
            {
                this.harness = harness;
                allSub = DiagnosticListener.AllListeners.Subscribe(this);
            }

            public void OnCompleted() { }
            public void OnError(Exception error) { }

            public void OnNext(DiagnosticListener listener)
            {
                if (listener.Name == DbLoggerCategory.Name)
                    innerSubs.Add(listener.Subscribe(this));
            }

            public void OnNext(KeyValuePair<string, object?> value)
            {
                if (value.Key == CoreEventId.StartedTracking.Name &&
                    value.Value is EntityEntryEventData tracked &&
                    tracked.EntityEntry.Entity is ReceiverRuntimeSnapshot snap &&
                    tracked.EntityEntry.State == EntityState.Unchanged &&
                    CurrentCall.Value is { } trackingCall)
                {
                    trackingCall.RecordSnapshotMaterialized(Encoding.UTF8.GetByteCount(snap.RuntimeJson));
                    return;
                }

                if (value.Key != RelationalEventId.CommandExecuted.Name ||
                    value.Value is not CommandExecutedEventData executed)
                {
                    return;
                }

                if (CurrentCall.Value is { } call)
                    call.RecordSql(executed.Command.CommandText, executed.Duration.TotalMilliseconds);

                if (CurrentSseConn.Value is { } sseConn && harness.activeWake is { } wake)
                {
                    Interlocked.Increment(ref wake.SqlCommands);
                    if (sseConn.InWrite)
                        Interlocked.Increment(ref wake.SqlInWriteLock);
                }
            }

            public void Dispose()
            {
                allSub.Dispose();
                foreach (var sub in innerSubs) sub.Dispose();
            }
        }
    }
}
