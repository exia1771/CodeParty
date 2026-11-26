using System.Net;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed partial class BranchSessionTests
{
    private static RequestReceiverPermissionModeCommand PermissionRequest(Route route, ReceiverWorkspaceView workspace, string mode) => new()
    {
        MembershipId = route.MembershipId, BranchId = workspace.BranchId!.Value, PermissionMode = mode,
        ExpectedGeneration = workspace.Generation, ExpectedRequestId = workspace.RequestId,
        ExpectedConnectorId = route.World.Developer.Connector.ConnectorId, ExpectedReceiverInstanceId = route.InstanceId,
        ExpectedPermissionRevision = workspace.PermissionRevision
    };

    private ReceiverWorkspaceReport BasePermissionReceipt(Route route, string? mode, ReceiverPermissionChange? change = null) => new()
    {
        Generation = route.Binding.Generation, RequestId = route.Binding.RequestId, State = "ready",
        ActualPath = fixture.DataDirectory, HostName = Environment.MachineName, PathKind = "windows",
        PermissionMode = mode, PermissionChange = change
    };

    private async Task PermissionReportAsync(Route route, string? mode, ReceiverPermissionChange? change = null)
    {
        using var response = await ReportRawAsync(route, true, reportWorkspace: BasePermissionReceipt(route, mode, change));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closed_session_permissions_preset_the_next_opening_without_reopening_or_weakening_identity_checks(bool extra)
    {
        var route = await RouteAsync(true);
        route.LivePermissionModes = true;
        route.PermissionModes = true;
        var branch = route.Binding.BranchId!.Value;
        if (extra)
        {
            branch = await CreateBranchAsync(route.ProjectId);
            await SendAsync(route, "Fixed closed session input", branch);
            await ReportAsync(route, true, [Element(Assert.Single(await RowsAsync(route)), branch)]);
        }
        else
        {
            route.Binding = (await Admin.RequestReceiverSessionAsync(route.ProjectId, new RequestReceiverSessionCommand
            {
                MembershipId = route.MembershipId, BranchId = branch, ExpectedGeneration = route.Binding.Generation
            }, fixture.Options())).Data;
            await PermissionReportAsync(route, ReceiverPermissionModes.WorkspaceWrite);
        }
        await Admin.CloseBranchSessionsForRestartAsync();
        // No native branch report survives closure. The latest route capability and
        // lease still authenticate a next-open preference without inventing a session.
        var closed = Assert.Single((await Admin.GetBranchSessionsAsync(route.ProjectId)).Items,
            item => item.MembershipId == route.MembershipId && item.BranchId == branch);
        Assert.Equal("closed", closed.State);
        Assert.Null(closed.ReceiverInstanceId);
        var request = PermissionRequest(route, closed.Workspace, ReceiverPermissionModes.FullAccess);
        await ErrorAsync(BusinessErrorCodes.ParticipationStale, () => Admin.RequestReceiverPermissionModeAsync(route.ProjectId,
            request with { ExpectedReceiverInstanceId = Guid.NewGuid() }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.ParticipationStale, () => Admin.RequestReceiverPermissionModeAsync(route.ProjectId,
            request with { ExpectedConnectorId = Guid.NewGuid() }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.ParticipationStale, () => Admin.RequestReceiverPermissionModeAsync(route.ProjectId,
            request with { ExpectedGeneration = request.ExpectedGeneration + 1 }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.ParticipationStale, () => Admin.RequestReceiverPermissionModeAsync(route.ProjectId,
            request with { ExpectedRequestId = Guid.NewGuid() }, fixture.Options()));

        var preset = (await Admin.RequestReceiverPermissionModeAsync(route.ProjectId, request, fixture.Options())).Data;
        Assert.Equal(ReceiverPermissionModes.FullAccess, preset.PermissionMode);
        Assert.Equal(1, preset.PermissionRevision);
        Assert.Equal("pending", preset.PermissionChange?.State);
        Assert.Equal(closed.Workspace.Generation, preset.Generation);
        Assert.Equal(closed.Workspace.RequestId, preset.RequestId);
        Assert.Equal(closed.Workspace.HistoryAfterEventSeq, preset.HistoryAfterEventSeq);
        var unchanged = Assert.Single((await Admin.GetBranchSessionsAsync(route.ProjectId)).Items,
            item => item.MembershipId == route.MembershipId && item.BranchId == branch);
        Assert.Equal("closed", unchanged.State);
        Assert.Equal(closed.CloseReason, unchanged.CloseReason);
        Assert.Null(unchanged.ReceiverInstanceId);
        Assert.DoesNotContain(await IntentsAsync(route), item => item.Workspace.BranchId == branch);
        await ErrorAsync(BusinessErrorCodes.VersionConflict, () => Admin.RequestReceiverPermissionModeAsync(route.ProjectId, request, fixture.Options()));

        // A later user message opens normally and carries the preset into its new
        // generation. Merely saving the preference above never performed this step.
        await SendAsync(route, "Fixed explicit reopening input", branch);
        var reopened = Assert.Single(await IntentsAsync(route), item => item.Workspace.BranchId == branch).Workspace;
        Assert.Equal(closed.Workspace.Generation + 1, reopened.Generation);
        Assert.NotEqual(closed.Workspace.RequestId, reopened.RequestId);
        Assert.Equal(ReceiverPermissionModes.FullAccess, reopened.PermissionMode);
        Assert.Equal(0, reopened.PermissionRevision);
        Assert.Null(reopened.Applied);
        await ErrorAsync(BusinessErrorCodes.ParticipationStale, () => Admin.RequestReceiverPermissionModeAsync(route.ProjectId,
            request with { ExpectedPermissionRevision = preset.PermissionRevision }, fixture.Options()));
    }

    [Fact]
    public async Task Live_permissions_are_accepted_during_a_turn_without_changing_any_session_identity_or_history()
    {
        var route = await RouteAsync(true);
        route.LivePermissionModes = true;
        route.PermissionModes = true;
        var message = await SendAsync(route, "Fixed in-flight permission input", route.Binding.BranchId);
        var turn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = ReceiverKeys.ActionId(await EventIdAsync(route.ProjectId, message)), StartedAt = DateTimeOffset.UtcNow };
        using (var response = await ReportRawAsync(route, true, baseTurn: turn,
            reportWorkspace: BasePermissionReceipt(route, ReceiverPermissionModes.WorkspaceWrite)))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var old = (await IntentsAsync(route)).Single().Workspace;
        var requested = (await Admin.RequestReceiverPermissionModeAsync(route.ProjectId,
            PermissionRequest(route, old, ReceiverPermissionModes.FullAccess), fixture.Options())).Data;
        Assert.True(fixture.GetService<HarnessHub.Contracts.IMetaQuery>().GetMeta().Entries.LivePermissionModes);
        Assert.Equal(old.Generation, requested.Generation);
        Assert.Equal(old.RequestId, requested.RequestId);
        Assert.Equal(old.HistoryAfterEventSeq, requested.HistoryAfterEventSeq);
        Assert.Equal(old.RequestedPath, requested.RequestedPath);
        Assert.Equal(old.SessionMode, requested.SessionMode);
        Assert.Equal("ready", requested.State);
        Assert.Equal(1, requested.PermissionRevision);
        Assert.Equal("pending", requested.PermissionChange?.State);
        Assert.Equal(ReceiverPermissionModes.WorkspaceWrite, requested.Applied?.PermissionMode);
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var report = read.QueryNoTracking<ReceiverReport>().Single(item => item.ProjectId == route.ProjectId && item.MembershipId == route.MembershipId);
        Assert.Contains(turn.ExecutionId.ToString(), report.StateJson);
        Assert.Empty(read.QueryNoTracking<ReceiverTurnStop>().Where(item => item.ProjectId == route.ProjectId));
    }

    [Fact]
    public async Task Live_permission_requests_require_capability_current_receiver_and_revision_compare_and_set()
    {
        var route = await RouteAsync(true);
        await PermissionReportAsync(route, ReceiverPermissionModes.WorkspaceWrite);
        var request = PermissionRequest(route, route.Binding, ReceiverPermissionModes.FullAccess);
        await ErrorAsync(BusinessErrorCodes.UnsupportedCapability, () => Admin.RequestReceiverPermissionModeAsync(route.ProjectId, request, fixture.Options()));
        route.LivePermissionModes = true;
        await PermissionReportAsync(route, ReceiverPermissionModes.WorkspaceWrite);
        await ErrorAsync(BusinessErrorCodes.ParticipationStale, () => Admin.RequestReceiverPermissionModeAsync(route.ProjectId,
            request with { ExpectedReceiverInstanceId = Guid.NewGuid() }, fixture.Options()));
        await ErrorAsync(BusinessErrorCodes.ParticipationStale, () => Admin.RequestReceiverPermissionModeAsync(route.ProjectId,
            request with { ExpectedGeneration = 1 }, fixture.Options()));
        var options = fixture.Options();
        var first = await Admin.RequestReceiverPermissionModeAsync(route.ProjectId, request, options);
        var replay = await Admin.RequestReceiverPermissionModeAsync(route.ProjectId, request, options);
        Assert.Equal(first.Data.PermissionRevision, replay.Data.PermissionRevision);
        await ErrorAsync(BusinessErrorCodes.VersionConflict, () => Admin.RequestReceiverPermissionModeAsync(route.ProjectId, request, fixture.Options()));
        Assert.Equal(1, (await IntentsAsync(route)).Single().Workspace.PermissionRevision);
    }

    [Fact]
    public async Task Live_permission_receipts_keep_actual_until_matching_ack_and_never_rollback_on_old_heartbeats()
    {
        var route = await RouteAsync(true);
        route.LivePermissionModes = true;
        await PermissionReportAsync(route, ReceiverPermissionModes.WorkspaceWrite);
        var full = (await Admin.RequestReceiverPermissionModeAsync(route.ProjectId,
            PermissionRequest(route, route.Binding, ReceiverPermissionModes.FullAccess), fixture.Options())).Data;
        var deferred = new ReceiverPermissionChange { Revision = 1, State = "deferred", PermissionMode = ReceiverPermissionModes.WorkspaceWrite };
        await PermissionReportAsync(route, ReceiverPermissionModes.WorkspaceWrite, deferred);
        Assert.Equal("deferred", (await IntentsAsync(route)).Single().Workspace.PermissionChange?.State);
        var applied = deferred with { State = "applied", PermissionMode = ReceiverPermissionModes.FullAccess };
        await PermissionReportAsync(route, ReceiverPermissionModes.FullAccess, applied);
        await PermissionReportAsync(route, ReceiverPermissionModes.WorkspaceWrite);
        await PermissionReportAsync(route, ReceiverPermissionModes.WorkspaceWrite, deferred);
        var current = (await IntentsAsync(route)).Single().Workspace;
        Assert.Equal("applied", current.PermissionChange?.State);
        Assert.Equal(ReceiverPermissionModes.FullAccess, current.Applied?.PermissionMode);
        var next = (await Admin.RequestReceiverPermissionModeAsync(route.ProjectId,
            PermissionRequest(route, full, ReceiverPermissionModes.WorkspaceWrite), fixture.Options())).Data;
        Assert.Equal(2, next.PermissionRevision);
        await PermissionReportAsync(route, ReceiverPermissionModes.FullAccess, applied);
        Assert.Equal("pending", (await IntentsAsync(route)).Single().Workspace.PermissionChange?.State);
        var unknown = new ReceiverPermissionChange { Revision = 2, State = "failed", PermissionMode = null, ErrorCode = "native_unconfirmed" };
        await PermissionReportAsync(route, null, unknown);
        await PermissionReportAsync(route, ReceiverPermissionModes.FullAccess, applied);
        current = (await IntentsAsync(route)).Single().Workspace;
        Assert.Equal("failed", current.PermissionChange?.State);
        Assert.Null(current.PermissionChange?.PermissionMode);
        Assert.Null(current.Applied?.PermissionMode);
        using var future = await ReportRawAsync(route, true, reportWorkspace: BasePermissionReceipt(route, null, unknown with { Revision = 3 }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, future.StatusCode);
    }

    [Fact]
    public async Task Live_permission_update_is_branch_local_and_preserves_work_and_session_tasks()
    {
        var route = await RouteAsync(true);
        route.LivePermissionModes = true;
        var other = await CreateBranchAsync(route.ProjectId);
        await SendAsync(route, "Fixed branch permission input", other);
        var row = Assert.Single(await RowsAsync(route));
        var ready = Element(row, other);
        await ReportAsync(route, true, [ready]);
        var work = new ReceiverWorkSyncCommand
        {
            MembershipId = route.MembershipId, ReceiverInstanceId = route.InstanceId, Generation = row.SessionGeneration,
            BranchId = other, SessionKey = "fixed-live-permission-session", Revision = 1,
            Snapshot = new ReceiverWorkSnapshot { UpdatedAt = DateTimeOffset.UtcNow, Files = [], Steps = [],
                Plan = [new ReceiverWorkPlanEntry { Id = "fixed-plan", Text = "Fixed live permission task", Status = "in_progress" }] }
        };
        using (var response = await PostJsonAsync(route, $"/api/v1/projects/{route.ProjectId}/receiver-work/sync", work))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var old = (await IntentsAsync(route)).Single(item => item.Workspace.BranchId == other).Workspace;
        var requested = (await Admin.RequestReceiverPermissionModeAsync(route.ProjectId,
            PermissionRequest(route, old, ReceiverPermissionModes.FullAccess), fixture.Options())).Data;
        Assert.Equal(row.SessionGeneration, requested.Generation);
        Assert.Equal(row.SessionRequestId, requested.RequestId);
        Assert.Equal(row.HistoryAfterEventSeq, requested.HistoryAfterEventSeq);
        Assert.Equal(0, (await IntentsAsync(route)).Single(item => item.Workspace.BranchId == route.Binding.BranchId).Workspace.PermissionRevision);
        Assert.Equal("fixed-live-permission-session", Assert.Single((await Admin.GetBranchReceiverWorkAsync(route.ProjectId, other)).Items).SessionKey);
        Assert.Equal("Fixed live permission task", Assert.Single((await Admin.GetSessionTasksAsync(route.ProjectId, other)).Items).Title);
        var applied = ready with { Workspace = ready.Workspace! with { PermissionMode = ReceiverPermissionModes.FullAccess,
            PermissionChange = new ReceiverPermissionChange { Revision = 1, State = "applied", PermissionMode = ReceiverPermissionModes.FullAccess } } };
        await ReportAsync(route, true, [applied]);
        Assert.Equal("applied", (await IntentsAsync(route)).Single(item => item.Workspace.BranchId == other).Workspace.PermissionChange?.State);
    }
}
