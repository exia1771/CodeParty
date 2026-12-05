using System.Net;
using System.Text.Json;
using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed partial class BranchSessionTests
{
    [Fact]
    public async Task Aggregate_multi_branch_report_preserves_batch_semantics_across_stale_closed_omitted_permissions_and_downgrade()
    {
        var route = await RouteAsync(branchSessions: true);
        route.PermissionModes = true;
        route.LivePermissionModes = true;
        var baseBranchId = route.Binding.BranchId!.Value;

        var branchValid = await CreateBranchAsync(route.ProjectId);
        var branchStale = await CreateBranchAsync(route.ProjectId);
        var branchClosed = await CreateBranchAsync(route.ProjectId);
        var branchOmitted = await CreateBranchAsync(route.ProjectId);

        // Open branchClosed first, close it cleanly for restart, then open the remaining three branches.
        await SendAsync(route, "Fixed message in branchClosed", branchClosed);
        await Admin.CloseBranchSessionsForRestartAsync();
        await SendAsync(route, "Fixed message in branchValid", branchValid);
        await SendAsync(route, "Fixed message in branchStale", branchStale);
        await SendAsync(route, "Fixed message in branchOmitted", branchOmitted);

        var rowsByBranch = (await RowsAsync(route)).ToDictionary(item => item.BranchId);
        Assert.False(rowsByBranch[branchClosed].IsOpen);
        Assert.True(rowsByBranch[branchValid].IsOpen);
        Assert.True(rowsByBranch[branchStale].IsOpen);
        Assert.True(rowsByBranch[branchOmitted].IsOpen);

        // Configure policies across default, override, and closed branches before reporting.
        await Admin.SetBranchPermissionDefaultAsync(route.ProjectId, new SetBranchPermissionDefaultCommand
        { BranchId = baseBranchId, PermissionMode = ReceiverPermissionModes.FullAccess, ExpectedVersion = 0 }, fixture.Options());
        await Admin.SetBranchPermissionDefaultAsync(route.ProjectId, new SetBranchPermissionDefaultCommand
        { BranchId = branchValid, PermissionMode = ReceiverPermissionModes.FullAccess, ExpectedVersion = 0 }, fixture.Options());
        await Admin.SetBranchMemberPermissionOverrideAsync(route.ProjectId, new SetBranchMemberPermissionOverrideCommand
        { BranchId = branchOmitted, MembershipId = route.MembershipId, PermissionMode = ReceiverPermissionModes.FullAccess, ExpectedVersion = 0 }, fixture.Options());
        await Admin.SetBranchPermissionDefaultAsync(route.ProjectId, new SetBranchPermissionDefaultCommand
        { BranchId = branchClosed, PermissionMode = ReceiverPermissionModes.FullAccess, ExpectedVersion = 0 }, fixture.Options());

        // Seed initial receipts + runtime snapshots across base and all three open branches.
        var t0 = fixture.Clock.UtcNow;
        using (var seedResp = await SendExplicitReportAsync(
            route,
            ++route.Seq,
            includeBranchSessions: true,
            runtime: TestRuntime(t0, 100),
            reportWorkspace: BasePermissionReceipt(route, ReceiverPermissionModes.WorkspaceWrite),
            elements:
            [
                Element(rowsByBranch[branchValid], branchValid) with { Runtime = TestRuntime(t0, 101) },
                Element(rowsByBranch[branchStale], branchStale) with { Runtime = TestRuntime(t0, 102) },
                Element(rowsByBranch[branchOmitted], branchOmitted) with { Runtime = TestRuntime(t0, 103) }
            ]))
        {
            Assert.Equal(HttpStatusCode.OK, seedResp.StatusCode);
        }

        // Initial report must have pushed permission revisions to base, branchValid (default), branchOmitted (override),
        // and preset closed branchClosed without reopening it or emitting a closed workspace intent; untouched branchStale stays at 0.
        rowsByBranch = (await RowsAsync(route)).ToDictionary(item => item.BranchId);
        Assert.Equal(1, rowsByBranch[branchValid].PermissionRevision);
        Assert.Equal(1, rowsByBranch[branchOmitted].PermissionRevision);
        Assert.Equal(0, rowsByBranch[branchStale].PermissionRevision);
        Assert.Null(rowsByBranch[branchStale].PermissionMode);
        Assert.Equal(1, rowsByBranch[branchClosed].PermissionRevision);
        Assert.Equal(ReceiverPermissionModes.FullAccess, rowsByBranch[branchClosed].PermissionMode);
        Assert.False(rowsByBranch[branchClosed].IsOpen);
        Assert.DoesNotContain(await IntentsAsync(route), item => item.Workspace.BranchId == branchClosed);

        var maxSeqBeforeBatch = await MaxEventSeqAsync(route.ProjectId);

        // Single batch report combining:
        // (1) base + branchValid updated runtime and branchValid permission confirmation,
        // (2) branchStale with stale generation (ignored),
        // (3) branchClosed element (ignored),
        // (4) branchOmitted omitted (becomes unknown while retaining same-instance runtime/receipt).
        var t1 = t0.AddSeconds(1);
        var validConfirm = Element(rowsByBranch[branchValid], branchValid) with
        {
            Runtime = TestRuntime(t1, 201),
            Workspace = Element(rowsByBranch[branchValid], branchValid).Workspace! with
            {
                PermissionMode = ReceiverPermissionModes.FullAccess,
                PermissionChange = new ReceiverPermissionChange
                {
                    Revision = rowsByBranch[branchValid].PermissionRevision,
                    State = "applied",
                    PermissionMode = ReceiverPermissionModes.FullAccess
                }
            }
        };
        var batchPayload = BuildReportCommand(
            route,
            ++route.Seq,
            includeBranchSessions: true,
            runtime: TestRuntime(t1, 200),
            reportWorkspace: BasePermissionReceipt(route, ReceiverPermissionModes.WorkspaceWrite),
            elements:
            [
                validConfirm,
                Element(rowsByBranch[branchStale], branchStale) with { Generation = rowsByBranch[branchStale].SessionGeneration + 50, Runtime = TestRuntime(t1, 999) },
                Element(rowsByBranch[branchClosed], branchClosed) with { Runtime = TestRuntime(t1, 998) }
            ]);
        var batchKey = ReceiverKeys.Report(route.InstanceId, batchPayload.Seq);
        using (var batchResp = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId,
            CommandOperations.ReceiversReport, JsonSerializer.SerializeToElement(batchPayload, HarnessJson.Options), batchKey))
        {
            Assert.Equal(HttpStatusCode.OK, batchResp.StatusCode);
        }

        var batchEvents = await EventsAfterAsync(route.ProjectId, maxSeqBeforeBatch);
        Assert.NotEmpty(batchEvents);
        Assert.Equal("receiver.reported", batchEvents[^1].Type);
        Assert.Equal(2, batchEvents.Count(ev => ev.Type == "conversation.branch_updated"));
        Assert.All(batchEvents.Take(batchEvents.Count - 1), ev => Assert.NotEqual("receiver.reported", ev.Type));

        // Verify per-branch state equivalence after batch processing.
        rowsByBranch = (await RowsAsync(route)).ToDictionary(item => item.BranchId);
        Assert.NotNull(rowsByBranch[branchValid].ReportJson);
        Assert.Contains("201", rowsByBranch[branchValid].RuntimeJson);
        Assert.Equal(ReceiverPermissionModes.FullAccess, JsonDocument.Parse(rowsByBranch[branchValid].WorkspaceReceiptJson!).RootElement.GetProperty("permission_mode").GetString());
        Assert.Equal("applied", (await Admin.GetBranchPermissionSettingsAsync(route.ProjectId, branchValid)).Members.Single(m => m.MembershipId == route.MembershipId).State);

        Assert.Null(rowsByBranch[branchStale].ReportJson);
        Assert.Contains("102", rowsByBranch[branchStale].RuntimeJson);

        Assert.False(rowsByBranch[branchClosed].IsOpen);
        Assert.Null(rowsByBranch[branchClosed].ReportJson);
        Assert.Null(rowsByBranch[branchClosed].RuntimeJson);
        Assert.Null(rowsByBranch[branchClosed].WorkspaceReceiptJson);

        Assert.Null(rowsByBranch[branchOmitted].ReportJson);
        Assert.Contains("103", rowsByBranch[branchOmitted].RuntimeJson);
        Assert.NotNull(rowsByBranch[branchOmitted].WorkspaceReceiptJson);

        // Verify ReceiverRuntimeSnapshot rows reflect exact batch updates (no stale overwrite on branchStale or branchClosed).
        var snapshots = await RuntimeSnapshotsAsync(route.ProjectId, route.MembershipId);
        Assert.Contains("200", snapshots.Single(s => s.BranchId == baseBranchId).RuntimeJson);
        Assert.Contains("201", snapshots.Single(s => s.BranchId == branchValid).RuntimeJson);
        Assert.Contains("102", snapshots.Single(s => s.BranchId == branchStale).RuntimeJson);
        Assert.Contains("103", snapshots.Single(s => s.BranchId == branchOmitted).RuntimeJson);
        Assert.DoesNotContain(snapshots, s => s.BranchId == branchClosed);

        // Idempotent replay with identical key & payload emits zero new events; conflicting payload returns 409.
        var maxSeqBeforeReplay = await MaxEventSeqAsync(route.ProjectId);
        using (var replayResp = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId,
            CommandOperations.ReceiversReport, JsonSerializer.SerializeToElement(batchPayload, HarnessJson.Options), batchKey))
        {
            Assert.Equal(HttpStatusCode.OK, replayResp.StatusCode);
        }
        Assert.Empty(await EventsAfterAsync(route.ProjectId, maxSeqBeforeReplay));

        var conflictPayload = batchPayload with { Activity = ReceiverActivities.Responding };
        using (var conflictResp = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId,
            CommandOperations.ReceiversReport, JsonSerializer.SerializeToElement(conflictPayload, HarnessJson.Options), batchKey))
        {
            Assert.Equal(HttpStatusCode.Conflict, conflictResp.StatusCode);
        }

        // New receiver instance (same installation, restarted instance) omitting branchOmitted clears branchOmitted.RuntimeJson
        // while preserving ReceiverRuntimeSnapshot.
        var replacementInstanceId = Guid.NewGuid();
        var replacementStartedAt = route.StartedAt.AddSeconds(5);
        var replacementSeq = 1L;
        var t2 = t1.AddSeconds(1);
        using (var replaceResp = await SendExplicitReportAsync(
            route,
            replacementSeq,
            includeBranchSessions: true,
            runtime: null,
            reportWorkspace: BasePermissionReceipt(route, ReceiverPermissionModes.WorkspaceWrite),
            elements: [Element(rowsByBranch[branchValid], branchValid) with { Runtime = TestRuntime(t2, 301) }],
            instanceId: replacementInstanceId,
            startedAt: replacementStartedAt))
        {
            Assert.Equal(HttpStatusCode.OK, replaceResp.StatusCode);
        }
        rowsByBranch = (await RowsAsync(route)).ToDictionary(item => item.BranchId);
        Assert.Null(rowsByBranch[branchOmitted].RuntimeJson);
        Assert.Contains("301", rowsByBranch[branchValid].RuntimeJson);
        Assert.Contains("103", (await RuntimeSnapshotsAsync(route.ProjectId, route.MembershipId)).Single(s => s.BranchId == branchOmitted).RuntimeJson);

        // Switch primary branch to branchValid (keeping capable base + extra sessions), then trigger capability downgrade:
        // closes remaining open branch sessions, rebinds legacy base cleanly, preserves snapshots, and emits receiver.reported last.
        var branchesView = await Queries.GetConversationBranchesAsync(route.ProjectId);
        await Admin.SwitchConversationBranchAsync(route.ProjectId, new SwitchConversationBranchCommand
        {
            BranchId = branchValid,
            ExpectedActiveBranchId = branchesView.ActiveBranchId,
            ExpectedBranchRevision = branchesView.BranchRevision
        }, fixture.Options());
        var preDowngradeSeq = await MaxEventSeqAsync(route.ProjectId);
        using (var downgradeResp = await SendExplicitReportAsync(
            route,
            ++replacementSeq,
            includeBranchSessions: false,
            runtime: TestRuntime(t2.AddSeconds(1), 400),
            reportWorkspace: BasePermissionReceipt(route, ReceiverPermissionModes.WorkspaceWrite),
            instanceId: replacementInstanceId,
            startedAt: replacementStartedAt))
        {
            Assert.Equal(HttpStatusCode.OK, downgradeResp.StatusCode);
        }

        var downgradeEvents = await EventsAfterAsync(route.ProjectId, preDowngradeSeq);
        Assert.Equal(3, downgradeEvents.Count(ev => ev.Type == "receiver.session_closed"));
        Assert.Contains(downgradeEvents, ev => ev.Type == "receiver.session_requested");
        Assert.Equal("receiver.reported", downgradeEvents[^1].Type);
        Assert.True(downgradeEvents.FindIndex(ev => ev.Type == "receiver.session_closed") < downgradeEvents.Count - 1);
        Assert.All(await RowsAsync(route), row => Assert.False(row.IsOpen));
        Assert.Equal(4, (await RuntimeSnapshotsAsync(route.ProjectId, route.MembershipId)).Count);
    }

    [Fact]
    public async Task Aggregate_multi_branch_report_validation_precedence_and_atomic_rollback_on_later_branch_failure()
    {
        var route = await RouteAsync(branchSessions: true);
        var baseBranchId = route.Binding.BranchId!.Value;
        var branch0 = await CreateBranchAsync(route.ProjectId);
        var branch1 = await CreateBranchAsync(route.ProjectId);
        var branchClosed = await CreateBranchAsync(route.ProjectId);

        await SendAsync(route, "Fixed closed branch setup", branchClosed);
        await Admin.CloseBranchSessionsForRestartAsync();
        await SendAsync(route, "Fixed branch0 setup", branch0);
        await SendAsync(route, "Fixed branch1 setup", branch1);

        var rows = (await RowsAsync(route)).ToDictionary(item => item.BranchId);
        var t0 = fixture.Clock.UtcNow;
        using (var seed = await SendExplicitReportAsync(
            route,
            ++route.Seq,
            includeBranchSessions: true,
            runtime: TestRuntime(t0, 100),
            elements:
            [
                Element(rows[branch0], branch0) with { Runtime = TestRuntime(t0, 101) },
                Element(rows[branch1], branch1) with { Runtime = TestRuntime(t0, 102) }
            ]))
        {
            Assert.Equal(HttpStatusCode.OK, seed.StatusCode);
        }

        // Validation precedence: an invalid runtime on a CLOSED branch element still fails 422 before skipping closed entries.
        var badRuntime = TestRuntime(t0.AddSeconds(1), -1);
        using (var invalidClosed = await SendExplicitReportAsync(
            route,
            route.Seq + 1,
            includeBranchSessions: true,
            elements: [Element(rows[branchClosed], branchClosed) with { Runtime = badRuntime }]))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, invalidClosed.StatusCode);
        }

        // Validation precedence: naming the base branch inside branch_sessions[] fails 422 before skipping stale generations.
        using (var invalidBaseElement = await SendExplicitReportAsync(
            route,
            route.Seq + 1,
            includeBranchSessions: true,
            elements: [Element(rows[branch0], baseBranchId) with { Generation = 999 }]))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, invalidBaseElement.StatusCode);
        }

        // Capture full pre-failure state before a mid-batch failure where base & branch0 mutate in memory prior to branch1 failing 409.
        var preState = await CaptureReportStateAsync(route.World.Developer.Connector.ConnectorId, route.ProjectId, route.MembershipId, branch0);
        var failedSeq = route.Seq + 1;
        var tFail = t0.AddSeconds(2);
        var badWorkspace = Element(rows[branch1], branch1).Workspace! with { Generation = rows[branch1].SessionGeneration + 99 };

        using (var midBatchConflict = await SendExplicitReportAsync(
            route,
            failedSeq,
            includeBranchSessions: true,
            runtime: TestRuntime(tFail, 9999),
            elements:
            [
                Element(rows[branch0], branch0) with { Runtime = TestRuntime(tFail, 8888) },
                Element(rows[branch1], branch1) with { Workspace = badWorkspace, Runtime = TestRuntime(tFail, 7777) }
            ]))
        {
            Assert.Equal(HttpStatusCode.Conflict, midBatchConflict.StatusCode);
        }

        // Verify entire SQLite transaction rolled back atomically.
        var postState = await CaptureReportStateAsync(route.World.Developer.Connector.ConnectorId, route.ProjectId, route.MembershipId, branch0);
        Assert.Equal(preState.LeaseMaxSeq, postState.LeaseMaxSeq);
        Assert.Equal(preState.BaseReportSeq, postState.BaseReportSeq);
        Assert.Equal(preState.BaseRuntimeJson, postState.BaseRuntimeJson);
        Assert.Equal(preState.Branch0ReportJson, postState.Branch0ReportJson);
        Assert.Equal(preState.Branch0RuntimeJson, postState.Branch0RuntimeJson);
        Assert.Equal(preState.Branch0WorkspaceReceiptJson, postState.Branch0WorkspaceReceiptJson);
        Assert.Equal(preState.SnapshotDigest, postState.SnapshotDigest);
        Assert.Equal(preState.CommandCount, postState.CommandCount);
        Assert.Equal(preState.MaxEventSeq, postState.MaxEventSeq);

        // Retrying the EXACT SAME seq with valid branch1 commits cleanly now that lease MaxSeq was rolled back.
        using (var recovery = await SendExplicitReportAsync(
            route,
            failedSeq,
            includeBranchSessions: true,
            runtime: TestRuntime(tFail, 9999),
            elements:
            [
                Element(rows[branch0], branch0) with { Runtime = TestRuntime(tFail, 8888) },
                Element(rows[branch1], branch1) with { Runtime = TestRuntime(tFail, 7777) }
            ]))
        {
            Assert.Equal(HttpStatusCode.OK, recovery.StatusCode);
        }

        route.Seq = failedSeq;
        var recoveredState = await CaptureReportStateAsync(route.World.Developer.Connector.ConnectorId, route.ProjectId, route.MembershipId, branch0);
        Assert.Equal(failedSeq, recoveredState.LeaseMaxSeq);
        Assert.Contains("8888", recoveredState.Branch0RuntimeJson);
        Assert.Contains("9999", recoveredState.BaseRuntimeJson);
    }

    [Fact]
    public async Task Historical_same_generation_and_cross_session_snapshots_are_never_overwritten()
    {
        var route = await RouteAsync(branchSessions: true);
        var branch0 = await CreateBranchAsync(route.ProjectId);
        var branch1 = await CreateBranchAsync(route.ProjectId);
        await SendAsync(route, "Fixed branch0 init", branch0);
        await SendAsync(route, "Fixed branch1 init", branch1);

        var rows = (await RowsAsync(route)).ToDictionary(item => item.BranchId);
        var row0 = rows[branch0];
        var row1 = rows[branch1];
        var connectorId = route.World.Developer.Connector.ConnectorId;
        var historicalObservedAt = fixture.Clock.UtcNow.AddHours(-1);

        // Seed (a) same generation on branch0 with old session_key and (b) SQL cross-product (branch0, gen1, branch1.RequestId).
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            write.Add(ReceiverRuntimeSnapshot.Create(route.ProjectId, route.MembershipId, branch0, connectorId,
                row0.SessionGeneration, "old-request-key", historicalObservedAt, "{\"hist\":\"same-gen\"}"));
            write.Add(ReceiverRuntimeSnapshot.Create(route.ProjectId, route.MembershipId, branch0, connectorId,
                row1.SessionGeneration, row1.SessionRequestId!.Value.ToString("N"), historicalObservedAt, "{\"hist\":\"cross-session\"}"));
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }

        var tNow = fixture.Clock.UtcNow;
        using (var resp = await SendExplicitReportAsync(
            route,
            ++route.Seq,
            includeBranchSessions: true,
            runtime: TestRuntime(tNow, 500),
            elements:
            [
                Element(row0, branch0) with { Runtime = TestRuntime(tNow, 501) },
                Element(row1, branch1) with { Runtime = TestRuntime(tNow, 502) }
            ]))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        var snapshots = await RuntimeSnapshotsAsync(route.ProjectId, route.MembershipId);
        Assert.Equal(5, snapshots.Count);
        Assert.Contains("501", snapshots.Single(s => s.BranchId == branch0 && s.SessionKey == row0.SessionRequestId!.Value.ToString("N")).RuntimeJson);
        Assert.Contains("502", snapshots.Single(s => s.BranchId == branch1 && s.SessionKey == row1.SessionRequestId!.Value.ToString("N")).RuntimeJson);
        Assert.Equal("{\"hist\":\"same-gen\"}", snapshots.Single(s => s.BranchId == branch0 && s.SessionKey == "old-request-key").RuntimeJson);
        Assert.Equal("{\"hist\":\"cross-session\"}", snapshots.Single(s => s.BranchId == branch0 && s.SessionKey == row1.SessionRequestId!.Value.ToString("N")).RuntimeJson);
    }

    private ReceiverReportCommand BuildReportCommand(
        Route route,
        long seq,
        bool includeBranchSessions,
        ReceiverRuntime? runtime = null,
        ReceiverWorkspaceReport? reportWorkspace = null,
        IReadOnlyList<ReceiverBranchSessionReport>? elements = null,
        Guid? instanceId = null,
        DateTimeOffset? startedAt = null)
    {
        var capabilities = new Dictionary<string, ReceiverCapability>
        {
            [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = ReceiverCapabilityStates.Supported },
            [ReceiverCapabilityKeys.ConversationBranches] = new() { State = ReceiverCapabilityStates.Supported },
            [ReceiverCapabilityKeys.TurnControls] = new() { State = ReceiverCapabilityStates.Supported }
        };
        if (includeBranchSessions)
            capabilities[ReceiverCapabilityKeys.BranchSessions] = new() { State = ReceiverCapabilityStates.Supported };
        if (route.PermissionModes)
            capabilities[ReceiverCapabilityKeys.SessionPermissionModes] = new() { State = ReceiverCapabilityStates.Supported };
        if (route.LivePermissionModes)
            capabilities[ReceiverCapabilityKeys.LivePermissionModes] = new() { State = ReceiverCapabilityStates.Supported };

        var effectiveStartedAt = startedAt ?? route.StartedAt;
        return new ReceiverReportCommand
        {
            MembershipId = route.MembershipId,
            InstallationId = route.InstallationId,
            ReceiverInstanceId = instanceId ?? route.InstanceId,
            InstanceStartedAt = effectiveStartedAt,
            Seq = seq,
            TtlSeconds = 90,
            Receiver = new ReceiverIdentity
            {
                Implementation = "test-receiver",
                ImplementationVersion = "1",
                ProfileVersion = "1",
                Transport = ReceiverTransports.Stdio
            },
            Capabilities = capabilities,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Idle,
            ActivitySince = effectiveStartedAt,
            WaitingInteractionIds = [],
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
            Workspace = reportWorkspace ?? new ReceiverWorkspaceReport
            {
                Generation = route.Binding.Generation,
                RequestId = route.Binding.RequestId,
                State = "ready",
                ActualPath = fixture.DataDirectory,
                HostName = Environment.MachineName,
                PathKind = "windows"
            },
            Runtime = runtime,
            BranchSessions = elements
        };
    }

    private Task<HttpResponseMessage> SendExplicitReportAsync(
        Route route,
        long seq,
        bool includeBranchSessions,
        ReceiverRuntime? runtime = null,
        ReceiverWorkspaceReport? reportWorkspace = null,
        IReadOnlyList<ReceiverBranchSessionReport>? elements = null,
        Guid? instanceId = null,
        DateTimeOffset? startedAt = null)
    {
        var effectiveInstanceId = instanceId ?? route.InstanceId;
        var cmd = BuildReportCommand(route, seq, includeBranchSessions, runtime, reportWorkspace, elements, effectiveInstanceId, startedAt);
        return fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(cmd, HarnessJson.Options), ReceiverKeys.Report(effectiveInstanceId, seq));
    }

    private static ReceiverRuntime TestRuntime(DateTimeOffset observedAt, long inputTokens) => new()
    {
        ObservedAt = observedAt,
        SessionUsage = new ReceiverRuntimeUsage
        {
            Coverage = "self",
            InputTokens = new CounterValue { Value = inputTokens, Quality = MetricQuality.Reported, Source = "test" },
            OutputTokens = new CounterValue { Value = 10, Quality = MetricQuality.Reported, Source = "test" },
            CachedInputTokens = new CounterValue { Value = 0, Quality = MetricQuality.Reported, Source = "test" },
            ReasoningOutputTokens = new CounterValue { Value = 0, Quality = MetricQuality.Reported, Source = "test" }
        }
    };

    private async Task<long> MaxEventSeqAsync(Guid projectId)
    {
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        return await read.QueryNoTracking<EventRecord>()
            .Where(ev => ev.ProjectId == projectId)
            .Select(ev => (long?)ev.Seq)
            .MaxAsync() ?? 0;
    }

    private async Task<List<EventRecord>> EventsAfterAsync(Guid projectId, long afterSeq)
    {
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        return await read.QueryNoTracking<EventRecord>()
            .Where(ev => ev.ProjectId == projectId && ev.Seq > afterSeq)
            .OrderBy(ev => ev.Seq)
            .ToListAsync();
    }

    private async Task<List<ReceiverRuntimeSnapshot>> RuntimeSnapshotsAsync(Guid projectId, Guid membershipId)
    {
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        return await read.QueryNoTracking<ReceiverRuntimeSnapshot>()
            .Where(item => item.ProjectId == projectId && item.MembershipId == membershipId)
            .ToListAsync();
    }

    private sealed record ReportRollbackSnapshot(
        long LeaseMaxSeq,
        long BaseReportSeq,
        string? BaseRuntimeJson,
        string? Branch0ReportJson,
        string? Branch0RuntimeJson,
        string? Branch0WorkspaceReceiptJson,
        string SnapshotDigest,
        int CommandCount,
        long MaxEventSeq);

    private async Task<ReportRollbackSnapshot> CaptureReportStateAsync(Guid connectorId, Guid projectId, Guid membershipId, Guid branch0)
    {
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var lease = await read.QueryNoTracking<ReceiverLease>().SingleAsync(item => item.ConnectorId == connectorId);
        var report = await read.QueryNoTracking<ReceiverReport>().SingleAsync(item => item.ProjectId == projectId && item.MembershipId == membershipId);
        var row0 = await read.QueryNoTracking<BranchSession>().SingleAsync(item => item.ProjectId == projectId && item.MembershipId == membershipId && item.BranchId == branch0);
        var snapshots = await read.QueryNoTracking<ReceiverRuntimeSnapshot>()
            .Where(item => item.ProjectId == projectId && item.MembershipId == membershipId)
            .OrderBy(item => item.BranchId).ThenBy(item => item.Generation).ThenBy(item => item.SessionKey)
            .Select(item => $"{item.BranchId:N}:{item.Generation}:{item.SessionKey}:{item.ObservedAt.UtcTicks}:{item.RuntimeJson}")
            .ToListAsync();
        var cmdCount = await read.QueryNoTracking<CommandRecord>().CountAsync(item => item.ProjectId == projectId);
        var maxEventSeq = await read.QueryNoTracking<EventRecord>()
            .Where(item => item.ProjectId == projectId)
            .Select(item => (long?)item.Seq)
            .MaxAsync() ?? 0;

        return new ReportRollbackSnapshot(
            lease.MaxSeq,
            report.Seq,
            report.RuntimeJson,
            row0.ReportJson,
            row0.RuntimeJson,
            row0.WorkspaceReceiptJson,
            string.Join("|", snapshots),
            cmdCount,
            maxEventSeq);
    }
}
