using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using HarnessHub.Remote;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>Real SQLite routes/leases and authenticated HTTP/desktop RPC. Images and message text are fixed synthetic data.</summary>
public sealed class BrowserPreviewTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAIAAAADCAYAAAC56t6BAAAAFUlEQVR4nGOUrwz4z8DAwMAEIlAYAC3MAe126dg+AAAAAElFTkSuQmCC";
    private const string Jpeg = "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDABQODxIPDRQSEBIXFRQYHjIhHhwcHj0sLiQySUBMS0dARkVQWnNiUFVtVkVGZIhlbXd7gYKBTmCNl4x9lnN+gXz/2wBDARUXFx4aHjshITt8U0ZTfHx8fHx8fHx8fHx8fHx8fHx8fHx8fHx8fHx8fHx8fHx8fHx8fHx8fHx8fHx8fHx8fHz/wAARCAADAAIDASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDPoooqTzz/2Q==";
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();
    private IBrowserPreviewService Previews => fixture.GetService<IBrowserPreviewService>();

    [Fact]
    public async Task Real_frames_are_desktop_only_monotonic_transient_and_close_is_terminal()
    {
        using var route = await RouteAsync();
        var originalCursor = (await Queries.GetSnapshotAsync(route.ProjectId)).EventCursor;
        var report = Open(route);
        // A receiver implementing only the original browser protocol omits kind.
        var legacy = JsonSerializer.SerializeToNode(report, HarnessJson.Options)!.AsObject();
        Assert.True(legacy.Remove("kind"));
        using var legacyResponse = await route.World.Developer.Client.PostAsJsonAsync(Endpoint(route.ProjectId), legacy, HarnessJson.Options);
        var first = await ReportResultAsync(legacyResponse);
        Assert.True(first.Accepted);
        Assert.Equal(1, first.Sequence);

        using var desktopClient = fixture.App.GetTestClient();
        await using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        { ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken }, desktopClient);
        var desktop = remote.Create<IAdminService>();
        var visible = Assert.Single(await desktop.ListBrowserPreviewsAsync(route.ProjectId, route.BranchId));
        Assert.Equal(report.PreviewId, visible.PreviewId);
        Assert.Equal("browser", visible.Kind);
        Assert.Equal(route.MembershipId, visible.MembershipId);
        Assert.Equal(route.World.Developer.Agent.AgentId, visible.AgentId);
        Assert.Equal("index.html", visible.Entry);
        Assert.Equal(2, visible.Width);
        Assert.Equal(3, visible.Height);
        var full = (await desktop.ReadBrowserPreviewAsync(route.ProjectId, route.BranchId, report.PreviewId, 0))!;
        Assert.Equal(Png, full.FrameBase64);
        Assert.Null(full.SourceText);
        Assert.False(full.SourceTruncated);
        var unchanged = await desktop.ReadBrowserPreviewAsync(route.ProjectId, route.BranchId, report.PreviewId, 1);
        Assert.NotNull(unchanged);
        Assert.Null(unchanged.FrameBase64);
        Assert.Null(unchanged.FrameType);

        var duplicate = await ReportAsync(route, report with { Title = "Out-of-order metadata" });
        Assert.False(duplicate.Accepted);
        Assert.Equal(first.Sequence, duplicate.Sequence);
        Assert.Equal(report.Title, Assert.Single(await ListAsync(route)).Title);
        var updated = await ReportAsync(route, report with { Sequence = 2, Action = "snapshot", FrameType = "image/jpeg", FrameBase64 = Jpeg });
        Assert.True(updated.Accepted);
        Assert.Equal(Jpeg, (await ReadAsync(route, report.PreviewId, 1))!.FrameBase64);
        Assert.Equal("image/jpeg", (await ReadAsync(route, report.PreviewId, 1))!.FrameType);

        Assert.True((await ReportAsync(route, Close(report, 3))).Accepted);
        Assert.Empty(await ListAsync(route));
        Assert.Null(await ReadAsync(route, report.PreviewId));
        Assert.False((await ReportAsync(route, report with { Sequence = 4 })).Accepted);
        Assert.Equal(originalCursor, (await Queries.GetSnapshotAsync(route.ProjectId)).EventCursor);
        Assert.DoesNotContain(fixture.Logs.Lines, line => line.Contains(Png, StringComparison.Ordinal) || line.Contains(Jpeg, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Web_draft_progresses_between_source_only_and_rendered_snapshots_without_leaking_old_content()
    {
        using var route = await RouteAsync();
        using var other = await RouteAsync();
        var cursor = (await Queries.GetSnapshotAsync(route.ProjectId)).EventCursor;
        var draft = Draft(route, "<main>Fixed draft first</main>") with { SourceTruncated = true };
        Assert.True((await ReportAsync(route, draft)).Accepted);
        var list = await ListAsync(route);
        var item = Assert.Single(list);
        Assert.Equal("web-draft", item.Kind);
        Assert.Equal(0, item.Width);
        Assert.Equal(0, item.Height);
        var metadata = JsonSerializer.SerializeToElement(item, HarnessJson.Options);
        Assert.False(metadata.TryGetProperty("source_text", out _));
        Assert.False(metadata.TryGetProperty("source_truncated", out _));

        using var desktopClient = fixture.App.GetTestClient();
        await using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        { ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken }, desktopClient);
        var desktop = remote.Create<IAdminService>();
        var first = (await desktop.ReadBrowserPreviewAsync(route.ProjectId, route.BranchId, draft.PreviewId, 0))!;
        Assert.Equal(draft.SourceText, first.SourceText);
        Assert.True(first.SourceTruncated);
        Assert.Null(first.FrameBase64);
        var unchanged = (await desktop.ReadBrowserPreviewAsync(route.ProjectId, route.BranchId, draft.PreviewId, 1))!;
        Assert.Null(unchanged.SourceText);
        Assert.False(unchanged.SourceTruncated);

        var rendered = draft with { Sequence = 2, Action = "reload", Width = 2, Height = 3, FrameType = "image/jpeg",
            FrameBase64 = Jpeg, SourceText = "<main>Fixed draft rendered</main>", SourceTruncated = false };
        Assert.True((await ReportAsync(route, rendered)).Accepted);
        var second = (await ReadAsync(route, draft.PreviewId, 1))!;
        Assert.Equal(Jpeg, second.FrameBase64);
        Assert.Equal(rendered.SourceText, second.SourceText);
        Assert.False(second.SourceTruncated);
        Assert.False((await ReportAsync(route, draft with { SourceText = "Fixed stale text" })).Accepted);
        Assert.Equal(rendered.SourceText, (await ReadAsync(route, draft.PreviewId))!.SourceText);
        using (var changedKind = await RawAsync(route, Open(route) with { PreviewId = draft.PreviewId, Sequence = 3 }))
            Assert.Equal(HttpStatusCode.Conflict, changedKind.StatusCode);
        using (var otherRoute = await RawAsync(other, Draft(other, "Fixed foreign text") with { PreviewId = draft.PreviewId, Sequence = 3 }))
            Assert.Equal(HttpStatusCode.Conflict, otherRoute.StatusCode);
        Assert.Empty(await ListAsync(other));
        Assert.Null(await ReadAsync(other, draft.PreviewId));

        // Another editing step can be source-only: neither old frame nor its
        // dimensions are represented as the newer rendered page.
        var editing = draft with { Sequence = 3, Action = "idle", Width = 0, Height = 0, SourceText = "<main>Fixed draft editing" };
        Assert.True((await ReportAsync(route, editing)).Accepted);
        var third = (await ReadAsync(route, draft.PreviewId, 2))!;
        Assert.Equal(editing.SourceText, third.SourceText);
        Assert.Null(third.FrameBase64);
        Assert.Equal(0, third.Preview.Width);
        Assert.Equal(0, third.Preview.Height);

        var frameOnly = rendered with { Sequence = 4, SourceText = null };
        Assert.True((await ReportAsync(route, frameOnly)).Accepted);
        var fourth = (await ReadAsync(route, draft.PreviewId, 3))!;
        Assert.Equal(Jpeg, fourth.FrameBase64);
        Assert.Null(fourth.SourceText);
        Assert.True((await ReportAsync(route, Close(editing, 5))).Accepted);
        Assert.Null(await ReadAsync(route, draft.PreviewId));
        Assert.Empty(await ListAsync(route));
        Assert.False((await ReportAsync(route, editing with { Sequence = 6 })).Accepted);
        Assert.Equal(cursor, (await Queries.GetSnapshotAsync(route.ProjectId)).EventCursor);
        Assert.DoesNotContain(fixture.Logs.Lines, line => line.Contains("Fixed draft first", StringComparison.Ordinal) ||
            line.Contains("Fixed draft rendered", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Web_draft_source_uses_utf8_bytes_and_rejects_wrong_kind_dimensions_or_close_payloads()
    {
        using var route = await RouteAsync();
        const int limit = BrowserPreviewService.MaxSourceTextBytes;
        var exact = new string('字', limit / 3) + new string('a', limit % 3);
        Assert.Equal(limit, Encoding.UTF8.GetByteCount(exact));
        var draft = Draft(route, exact) with { SourceTruncated = true };
        var bad = new[]
        {
            draft with { SourceText = exact + "b" }, draft with { Kind = "other" },
            draft with { Width = 2 }, draft with { Height = -1 }, draft with { FrameType = "image/png" },
            draft with { SourceText = null }, draft with { SourceText = null, SourceTruncated = false },
            Open(route) with { SourceText = "Fixed unexpected source" }, Open(route) with { SourceTruncated = true },
            Open(route) with { Kind = "web-draft", SourceTruncated = true },
            Close(draft, 2) with { SourceText = "Fixed closing source" }, Close(draft, 2) with { SourceTruncated = true }
        };
        foreach (var report in bad)
        {
            using var response = await RawAsync(route, report);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        }
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(route.World.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
            Assert.Equal(BusinessErrorCodes.ValidationError, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                Previews.ReportAsync(route.ProjectId, draft with { SourceText = "\ud800" }))).Code);
        Assert.Empty(await ListAsync(route));
        Assert.True((await ReportAsync(route, draft)).Accepted);
        Assert.Equal(exact, (await ReadAsync(route, draft.PreviewId))!.SourceText);
        Assert.True((await ReadAsync(route, draft.PreviewId))!.SourceTruncated);
        Assert.True((await ReportAsync(route, draft with { Sequence = 2, SourceText = "", SourceTruncated = false })).Accepted);
        Assert.Equal("", (await ReadAsync(route, draft.PreviewId))!.SourceText);
        Assert.True((await ReportAsync(route, Close(draft, 3))).Accepted);
        Assert.Null(await ReadAsync(route, draft.PreviewId));
    }

    [Fact]
    public async Task Selected_route_live_lease_and_admin_read_are_required()
    {
        using var route = await RouteAsync();
        using var other = await RouteAsync();
        var report = Open(route);
        foreach (var stale in new[] { report with { Generation = report.Generation + 1 },
                     report with { ReceiverInstanceId = Guid.NewGuid() }, report with { WorkspaceRequestId = Guid.NewGuid() } })
        {
            using var denied = await RawAsync(route, stale);
            Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        }
        using (var wrong = await RawAsync(route, report, route.World.Lead.Client)) Assert.False(wrong.IsSuccessStatusCode);
        using (var wrongProject = await RawAsync(route, report, projectId: other.ProjectId)) Assert.Equal(HttpStatusCode.NotFound, wrongProject.StatusCode);
        using (var wrongMember = await RawAsync(route, report with { MembershipId = other.MembershipId })) Assert.Equal(HttpStatusCode.NotFound, wrongMember.StatusCode);
        using (var anonymous = await RawAsync(route, report, fixture.Client)) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(BusinessErrorCodes.Forbidden, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Previews.ReportAsync(route.ProjectId, report))).Code);
        Assert.Empty(await ListAsync(route));
        Assert.True((await ReportAsync(route, report)).Accepted);
        Assert.Empty(await ListAsync(other));
        Assert.Null(await ReadAsync(other, report.PreviewId));

        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(route.World.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
        {
            Assert.Equal(BusinessErrorCodes.Forbidden, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                Admin.ListBrowserPreviewsAsync(route.ProjectId, route.BranchId))).Code);
            Assert.Equal(BusinessErrorCodes.Forbidden, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                Admin.ReadBrowserPreviewAsync(route.ProjectId, route.BranchId, report.PreviewId, 0))).Code);
        }
    }

    [Fact]
    public async Task Independent_branch_requires_its_own_generation_and_ready_receipt()
    {
        using var route = await RouteAsync();
        var baseline = Open(route);
        Assert.True((await ReportAsync(route, baseline)).Accepted);
        var branches = await Queries.GetConversationBranchesAsync(route.ProjectId);
        var created = (await Admin.CreateConversationBranchAsync(route.ProjectId, new CreateConversationBranchCommand
        {
            ExpectedBranchRevision = branches.BranchRevision, ExpectedActiveBranchId = branches.ActiveBranchId,
            CreateOnly = true, Title = "Fixed other branch"
        }, fixture.Options())).Data;
        var otherBranch = created.Branches.Single(item => item.BranchId != route.BranchId).BranchId;
        var candidate = Open(route) with { BranchId = otherBranch };
        using (var noRoute = await RawAsync(route, candidate)) Assert.Equal(HttpStatusCode.Conflict, noRoute.StatusCode);
        Assert.Empty(await Admin.ListBrowserPreviewsAsync(route.ProjectId, otherBranch));
        Assert.Null(await Admin.ReadBrowserPreviewAsync(route.ProjectId, otherBranch, baseline.PreviewId, 0));

        await fixture.GetService<ICommandService>().SendMessageAsync(route.ProjectId, new SendMessageCommand
        { Body = "Fixed preview branch input", ClientMessageId = Guid.NewGuid().ToString("N"), BranchId = otherBranch,
            Mentions = [route.World.Developer.Agent.AgentId] }, fixture.Options());
        BranchSession row;
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
            row = read.QueryNoTracking<BranchSession>().Single(item => item.ProjectId == route.ProjectId && item.MembershipId == route.MembershipId && item.BranchId == otherBranch);
        candidate = candidate with { Generation = row.SessionGeneration, WorkspaceRequestId = row.SessionRequestId };
        using (var pending = await RawAsync(route, candidate)) Assert.Equal(HttpStatusCode.Conflict, pending.StatusCode);
        await ReceiverReportAsync(route, [new ReceiverBranchSessionReport
        {
            BranchId = otherBranch, Generation = row.SessionGeneration, RequestId = row.SessionRequestId,
            Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle, ActivitySince = fixture.Clock.UtcNow,
            WaitingInteractionIds = [], Queue = Queue(), Workspace = Ready(row.SessionGeneration, row.SessionRequestId, otherBranch)
        }]);
        Assert.True((await ReportAsync(route, candidate)).Accepted);
        Assert.Equal(candidate.PreviewId, Assert.Single(await Admin.ListBrowserPreviewsAsync(route.ProjectId, otherBranch)).PreviewId);
        Assert.Equal(baseline.PreviewId, Assert.Single(await ListAsync(route)).PreviewId);
        Assert.Null(await ReadAsync(route, candidate.PreviewId));
        using (var wrong = await RawAsync(route, candidate with { Sequence = 2, WorkspaceRequestId = Guid.NewGuid() })) Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);
    }

    [Fact]
    public async Task Token_rebinding_revocation_and_removed_project_grant_cannot_keep_frames_visible()
    {
        using var route = await RouteAsync();
        var old = Open(route);
        Assert.True((await ReportAsync(route, old)).Accepted);
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(route.World.Developer.Token, CancellationToken.None);
        var replacement = (await Admin.IssueAccessTokenAsync(route.World.Developer.Connector.ConnectorId,
            new IssueAccessTokenCommand(), fixture.Options())).Data;
        using var alternate = fixture.CreateClient(replacement.Token!);
        using (var crossed = await RawAsync(route, old with { Sequence = 2 }, alternate)) Assert.Equal(HttpStatusCode.Conflict, crossed.StatusCode);
        var newer = Open(route);
        Assert.True((await ReportAsync(route, newer, alternate)).Accepted);

        await Admin.RevokeAccessTokenAsync(route.World.Developer.AccessTokenId, fixture.Options());
        Assert.Equal(newer.PreviewId, Assert.Single(await ListAsync(route)).PreviewId);
        Assert.Null(await ReadAsync(route, old.PreviewId));
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
            Assert.Equal(BusinessErrorCodes.TokenRevoked, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                Previews.ReportAsync(route.ProjectId, old with { Sequence = 2 }))).Code);

        // Preserve the selected route but remove its credential's grant; a
        // read must re-evaluate the grant, not merely trust the cached frame.
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var connector = write.Query<Connector>().Single(item => item.Id == route.World.Developer.Connector.ConnectorId);
            Assert.True(connector.RemoveProject(route.ProjectId));
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        Assert.Empty(await ListAsync(route));
        Assert.Null(await ReadAsync(route, newer.PreviewId));
        using var final = await RawAsync(route, newer with { Sequence = 2 }, alternate);
        Assert.Equal(HttpStatusCode.NotFound, final.StatusCode);
    }

    [Fact]
    public async Task Lease_expiry_hides_frames_and_fresh_lease_alone_does_not_refresh_frame_ttl()
    {
        using var route = await RouteAsync();
        var report = Open(route);
        Assert.True((await ReportAsync(route, report)).Accepted);
        fixture.Clock.Offset = TimeSpan.FromSeconds(91);
        try
        {
            Assert.Empty(await ListAsync(route)); // Frame TTL is two minutes; the shorter lease expired.
            Assert.Null(await ReadAsync(route, report.PreviewId));
            using (var expired = await RawAsync(route, report with { Sequence = 2 })) Assert.Equal(HttpStatusCode.Conflict, expired.StatusCode);
            fixture.Clock.Offset = TimeSpan.FromMinutes(3);
            await ReceiverReportAsync(route); // Current live lease again, without a frame heartbeat.
            Assert.Empty(await ListAsync(route));
            Assert.Null(await ReadAsync(route, report.PreviewId));
            Assert.True((await ReportAsync(route, report with { Sequence = 3, Action = "idle" })).Accepted);
            Assert.NotNull(await ReadAsync(route, report.PreviewId));
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
    }

    [Fact]
    public async Task Replacement_lease_does_not_reuse_the_previous_instances_ready_report_or_a_closed_native_session()
    {
        using var route = await RouteAsync();
        var old = Open(route);
        Assert.True((await ReportAsync(route, old)).Accepted);
        route.InstanceId = Guid.NewGuid();
        route.StartedAt = route.StartedAt.AddSeconds(1);
        route.Seq = 1;
        using (var renewed = await fixture.PostCommandRawAsync(route.World.Developer.Client, Guid.Empty, CommandOperations.ReceiversRenew,
            JsonSerializer.SerializeToElement(new ReceiverRenewCommand
            {
                InstallationId = route.InstallationId, ReceiverInstanceId = route.InstanceId, InstanceStartedAt = route.StartedAt,
                Seq = route.Seq, TtlSeconds = 90
            }, HarnessJson.Options), ReceiverKeys.Renew(route.InstanceId, route.Seq)))
            Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
        Assert.Empty(await ListAsync(route));
        var replacement = Open(route);
        using (var noReport = await RawAsync(route, replacement)) Assert.Equal(HttpStatusCode.Conflict, noReport.StatusCode);
        await ReceiverReportAsync(route);
        Assert.True((await ReportAsync(route, replacement)).Accepted);
        await ReceiverReportAsync(route, nativeSession: ReceiverSessionStates.Closed);
        Assert.Empty(await ListAsync(route));
        Assert.Null(await ReadAsync(route, replacement.PreviewId));
        using var closed = await RawAsync(route, replacement with { Sequence = 2 });
        Assert.Equal(HttpStatusCode.Conflict, closed.StatusCode);
    }

    [Fact]
    public async Task Invalid_metadata_encoding_dimensions_truncated_images_and_limits_do_not_create_frames()
    {
        using var route = await RouteAsync();
        var report = Open(route);
        var malformed = new[]
        {
            report with { Sequence = 0 }, report with { State = "unknown" }, report with { BranchId = Guid.Empty },
            report with { Title = "bad\ntext" }, report with { Entry = ".harness/index.html" }, report with { Entry = "../index.html" },
            report with { Width = 1 }, report with { Height = 0 }, report with { Width = 1921 }, report with { FrameType = "image/gif" },
            report with { FrameBase64 = "invalid base64" }, report with { FrameBase64 = Convert.ToBase64String(Convert.FromBase64String(Png)[..24]) },
            report with { FrameType = "image/jpeg", FrameBase64 = Convert.ToBase64String(Convert.FromBase64String(Jpeg)[..^2]) },
            report with { FrameBase64 = Convert.ToBase64String(new byte[BrowserPreviewService.MaxFrameBytes + 1]) },
            report with { State = "closed", Action = "close" }, report with { Action = "close" },
            Close(report, 2) with { Height = -1 }, Close(report, 2) with { Action = "open" }
        };
        foreach (var invalid in malformed)
        {
            using var rejected = await RawAsync(route, invalid);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        }
        using (var tooLarge = new StringContent(new string(' ', BrowserPreviewService.MaxReportBodyBytes + 1), Encoding.UTF8, "application/json"))
        using (var rejected = await route.World.Developer.Client.PostAsync(Endpoint(route.ProjectId), tooLarge))
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, rejected.StatusCode);
        Assert.Empty(await ListAsync(route));
        Assert.True((await ReportAsync(route, report)).Accepted);
    }

    [Fact]
    public async Task Closed_tombstones_do_not_consume_slots_and_replaced_generation_does_not_block_new_previews()
    {
        using var route = await RouteAsync();
        var active = Enumerable.Range(0, 4).Select(_ => Open(route)).ToArray();
        foreach (var report in active) Assert.True((await ReportAsync(route, report)).Accepted);
        using (var limit = await RawAsync(route, Open(route))) Assert.Equal(HttpStatusCode.Conflict, limit.StatusCode);
        Assert.True((await ReportAsync(route, Close(active[0], 2))).Accepted);
        Assert.True((await ReportAsync(route, Open(route))).Accepted);

        var delayed = Open(route);
        var closeFirst = await ReportAsync(route, Close(delayed, 2));
        Assert.True(closeFirst.Accepted);
        Assert.False((await ReportAsync(route, delayed)).Accepted); // Close arrived before the first open.
        Assert.Null(await ReadAsync(route, delayed.PreviewId));
        Assert.Equal(4, (await ListAsync(route)).Count);

        route.Binding = (await Admin.RequestReceiverSessionAsync(route.ProjectId, new RequestReceiverSessionCommand
        { MembershipId = route.MembershipId, ExpectedGeneration = route.Binding.Generation }, fixture.Options())).Data;
        Assert.Empty(await ListAsync(route));
        using (var stale = await RawAsync(route, active[1] with { Sequence = 2 })) Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        await ReceiverReportAsync(route);
        foreach (var report in Enumerable.Range(0, 4).Select(_ => Open(route))) Assert.True((await ReportAsync(route, report)).Accepted);
        Assert.Equal(4, (await ListAsync(route)).Count);
        using var finalLimit = await RawAsync(route, Open(route));
        Assert.Equal(HttpStatusCode.Conflict, finalLimit.StatusCode);
    }

    [Fact]
    public async Task Capability_is_opt_in_for_legacy_meta_consumers()
    {
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.ReceiverBrowserPreviews);
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.ReceiverWebDrafts);
        using var old = await fixture.Client.GetAsync("/api/v1/meta");
        using var oldJson = JsonDocument.Parse(await old.Content.ReadAsStringAsync());
        Assert.False(oldJson.RootElement.GetProperty("data").GetProperty("entries").TryGetProperty("receiver_browser_previews", out _));
        Assert.False(oldJson.RootElement.GetProperty("data").GetProperty("entries").TryGetProperty("receiver_web_drafts", out _));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta");
        request.Headers.Add(DesktopProtocol.BrowserPreviewsHeader, DesktopProtocol.Version);
        using var current = await fixture.Client.SendAsync(request);
        using var currentJson = JsonDocument.Parse(await current.Content.ReadAsStringAsync());
        Assert.True(currentJson.RootElement.GetProperty("data").GetProperty("entries").GetProperty("receiver_browser_previews").GetBoolean());
        Assert.True(currentJson.RootElement.GetProperty("data").GetProperty("entries").GetProperty("receiver_web_drafts").GetBoolean());
        Assert.False(currentJson.RootElement.GetProperty("data").GetProperty("entries").TryGetProperty("receiver_browser_preview_stream", out _));

        using var streamMetaReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta");
        streamMetaReq.Headers.Add(DesktopProtocol.BrowserPreviewsHeader, DesktopProtocol.Version);
        streamMetaReq.Headers.Add(DesktopProtocol.BrowserPreviewStreamHeader, DesktopProtocol.Version);
        using var streamMetaRes = await fixture.Client.SendAsync(streamMetaReq);
        using var streamMetaJson = JsonDocument.Parse(await streamMetaRes.Content.ReadAsStringAsync());
        Assert.True(streamMetaJson.RootElement.GetProperty("data").GetProperty("entries").GetProperty("receiver_browser_preview_stream").GetBoolean());
    }

    [Fact]
    public void Binary_frame_header_matches_fixed_cross_end_test_vector()
    {
        var expectedHex = "42504631010103460000002a000004d2050002d000000000";
        var header = new BrowserPreviewFrameHeader(
            Version: 1,
            Encoding: BrowserPreviewStreamProtocol.EncodingJpeg,
            Flags: BrowserPreviewStreamProtocol.FlagActionKeyframe | BrowserPreviewStreamProtocol.FlagSettingsApplied,
            Quality: 70,
            FrameSequence: 42,
            TimestampMs: 1234,
            Width: 1280,
            Height: 720,
            Reserved: 0);
        var jpegBytes = Convert.FromBase64String(Jpeg);
        var packet = BrowserPreviewStreamProtocol.BuildPacket(header, jpegBytes);
        Assert.Equal(expectedHex, Convert.ToHexStringLower(packet.AsSpan(0, BrowserPreviewStreamProtocol.HeaderSize)));
        Assert.True(BrowserPreviewStreamProtocol.TryParseFrame(packet, out var parsed, out var payload));
        Assert.Equal(header, parsed);
        Assert.Equal(jpegBytes, payload.ToArray());
    }

    [Fact]
    public async Task Live_websocket_stream_delivers_binary_frames_settings_receipts_viewer_counts_and_lww_sync()
    {
        using var route = await RouteAsync();
        var originalCursor = (await Queries.GetSnapshotAsync(route.ProjectId)).EventCursor;
        var openReport = Open(route);
        Assert.True((await ReportAsync(route, openReport)).Accepted);

        using var receiverWs = await ConnectReceiverStreamAsync(route);
        var hello = JsonSerializer.Serialize(new
        {
            type = "hello",
            protocol = 1,
            membership_id = route.MembershipId,
            receiver_instance_id = route.InstanceId,
            generation = route.Binding.Generation,
            workspace_request_id = route.Binding.RequestId,
            branch_id = route.BranchId,
            preview_id = openReport.PreviewId,
            capabilities = new[] { "frame-stream-v1", "settings-v1" },
            last_frame_seq = 0,
            actual = new { fps = 15, width = 1280, height = 720, quality = "auto" }
        }, HarnessJson.Options);
        await SendTextWsAsync(receiverWs, hello);
        using var welcomeDoc = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs));
        Assert.Equal("welcome", welcomeDoc.RootElement.GetProperty("type").GetString());
        Assert.Equal(0, welcomeDoc.RootElement.GetProperty("viewer_count").GetInt32());
        Assert.Equal(15, welcomeDoc.RootElement.GetProperty("settings").GetProperty("fps").GetInt32());

        var listed = Assert.Single(await ListAsync(route));
        Assert.True(listed.StreamCapable);
        Assert.True(listed.StreamConnected);

        // First desktop observer subscribes -> Receiver gets viewers.count = 1.
        using var desktop1 = await ConnectDesktopStreamAsync(route, openReport.PreviewId);
        using var viewers1 = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs));
        Assert.Equal("viewers", viewers1.RootElement.GetProperty("type").GetString());
        Assert.Equal(1, viewers1.RootElement.GetProperty("count").GetInt32());

        using var initialState1 = JsonDocument.Parse(await ReceiveTextWsAsync(desktop1));
        Assert.Equal("state", initialState1.RootElement.GetProperty("type").GetString());
        Assert.True(initialState1.RootElement.GetProperty("stream").GetProperty("capable").GetBoolean());
        Assert.True(initialState1.RootElement.GetProperty("stream").GetProperty("connected").GetBoolean());
        // Initial HTTP snapshot arrives as binary frame.
        var initialBinary = await ReceiveBinaryWsAsync(desktop1);
        Assert.True(BrowserPreviewStreamProtocol.TryParseFrame(initialBinary, out var initHeader, out _));
        Assert.Equal(2, initHeader.Width);
        Assert.Equal(3, initHeader.Height);

        // Receiver pushes binary JPEG frames (frame_seq=1, duplicate 1 ignored, frame_seq=2).
        var jpegBytes = Convert.FromBase64String(Jpeg);
        var frame1 = BrowserPreviewStreamProtocol.BuildPacket(
            new BrowserPreviewFrameHeader(1, BrowserPreviewStreamProtocol.EncodingJpeg, 0, 70, 1, 100, 2, 3), jpegBytes);
        var frame2 = BrowserPreviewStreamProtocol.BuildPacket(
            new BrowserPreviewFrameHeader(1, BrowserPreviewStreamProtocol.EncodingJpeg, 0, 68, 2, 166, 2, 3), jpegBytes);
        await receiverWs.SendAsync(frame1, WebSocketMessageType.Binary, true, CancellationToken.None);
        var got1 = await ReceiveBinaryWsAsync(desktop1);
        Assert.True(BrowserPreviewStreamProtocol.TryParseFrame(got1, out var h1, out var p1));
        Assert.Equal(1u, h1.FrameSequence);
        Assert.Equal(jpegBytes, p1.ToArray());

        // Duplicate/out-of-order frame_seq=1 is dropped silently; frame_seq=2 arrives next.
        await receiverWs.SendAsync(frame1, WebSocketMessageType.Binary, true, CancellationToken.None);
        await receiverWs.SendAsync(frame2, WebSocketMessageType.Binary, true, CancellationToken.None);
        var got2 = await ReceiveBinaryWsAsync(desktop1);
        Assert.True(BrowserPreviewStreamProtocol.TryParseFrame(got2, out var h2, out _));
        Assert.Equal(2u, h2.FrameSequence);

        // Second observer joins -> viewers=2; sends settings (LWW) -> Receiver receives settings(rev=2), replies applied(rev=2), BOTH observers sync.
        using var desktop2 = await ConnectDesktopStreamAsync(route, openReport.PreviewId);
        using var viewers2 = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs));
        Assert.Equal(2, viewers2.RootElement.GetProperty("count").GetInt32());
        _ = await ReceiveTextWsAsync(desktop2); // initial state
        _ = await ReceiveBinaryWsAsync(desktop2); // latest frame
        _ = await ReceiveTextWsAsync(desktop1); // viewer_count=2 state broadcast

        await SendTextWsAsync(desktop2, """{"type":"settings","fps":30,"height":1080,"quality":"sharp"}""");
        using var settingsDown = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs));
        Assert.Equal("settings", settingsDown.RootElement.GetProperty("type").GetString());
        Assert.Equal(2, settingsDown.RootElement.GetProperty("revision").GetInt32());
        Assert.Equal(30, settingsDown.RootElement.GetProperty("fps").GetInt32());
        Assert.Equal(1080, settingsDown.RootElement.GetProperty("height").GetInt32());
        Assert.Equal("sharp", settingsDown.RootElement.GetProperty("quality").GetString());

        // Drain requested-state broadcast on both desktops.
        _ = await ReceiveTextWsAsync(desktop1);
        _ = await ReceiveTextWsAsync(desktop2);

        await SendTextWsAsync(receiverWs, """{"type":"applied","revision":2,"actual":{"fps":29.4,"width":1920,"height":1080,"quality":"sharp"}}""");
        using var applied1 = JsonDocument.Parse(await ReceiveTextWsAsync(desktop1));
        using var applied2 = JsonDocument.Parse(await ReceiveTextWsAsync(desktop2));
        Assert.Equal(2, applied1.RootElement.GetProperty("stream").GetProperty("applied_revision").GetInt32());
        Assert.Equal(1920, applied1.RootElement.GetProperty("stream").GetProperty("applied").GetProperty("width").GetInt32());
        Assert.Equal(2, applied2.RootElement.GetProperty("stream").GetProperty("applied_revision").GetInt32());

        // Receiver stats messages are parsed and forwarded without error.
        await SendTextWsAsync(receiverWs, """{"type":"stats","actual_fps":29.1,"width":1920,"height":1080,"quality":"sharp","jpeg_quality":85,"dropped":1,"buffered_bytes":0}""");
        using var stats1 = JsonDocument.Parse(await ReceiveTextWsAsync(desktop1));
        using var stats2 = JsonDocument.Parse(await ReceiveTextWsAsync(desktop2));
        Assert.Equal("stats", stats1.RootElement.GetProperty("type").GetString());
        Assert.Equal(29.1, stats1.RootElement.GetProperty("stats").GetProperty("actual_fps").GetDouble());
        Assert.Equal("stats", stats2.RootElement.GetProperty("type").GetString());

        // Pausing both observers drops active viewer count to 0 so Receiver stops high-FPS capture.
        await SendTextWsAsync(desktop1, """{"type":"pause","paused":true}""");
        using var paused1 = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs));
        Assert.Equal(1, paused1.RootElement.GetProperty("count").GetInt32());
        await SendTextWsAsync(desktop2, """{"type":"pause","paused":true}""");
        using var paused2 = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs));
        Assert.Equal(0, paused2.RootElement.GetProperty("count").GetInt32());

        // No SQLite event pollution or frame byte logging.
        Assert.Equal(originalCursor, (await Queries.GetSnapshotAsync(route.ProjectId)).EventCursor);
        Assert.DoesNotContain(fixture.Logs.Lines, line => line.Contains(Jpeg, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Web_draft_and_legacy_http_preview_preserve_isolation_and_capability_boundaries()
    {
        using var route = await RouteAsync();
        var draft = Draft(route, "<main>Draft only</main>");
        Assert.True((await ReportAsync(route, draft)).Accepted);

        // Receiver cannot attach live stream to a web-draft preview.
        using var draftWs = await ConnectReceiverStreamAsync(route);
        await SendTextWsAsync(draftWs, JsonSerializer.Serialize(new
        {
            type = "hello",
            protocol = 1,
            membership_id = route.MembershipId,
            receiver_instance_id = route.InstanceId,
            generation = route.Binding.Generation,
            workspace_request_id = route.Binding.RequestId,
            branch_id = route.BranchId,
            preview_id = draft.PreviewId,
            last_frame_seq = 0
        }, HarnessJson.Options));
        var closeBuf = new byte[256];
        var closeResult = await draftWs.ReceiveAsync(closeBuf, CancellationToken.None);
        Assert.Equal(WebSocketMessageType.Close, closeResult.MessageType);
        Assert.Equal((WebSocketCloseStatus)4409, closeResult.CloseStatus);

        // Legacy HTTP-only browser preview stays stream_capable=false and rejects live settings mutation.
        var legacyBrowser = Open(route);
        Assert.True((await ReportAsync(route, legacyBrowser)).Accepted);
        var view = Assert.Single(await ListAsync(route), item => item.Kind == "browser");
        Assert.False(view.StreamCapable);
        var ex = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.UpdateBrowserPreviewStreamSettingsAsync(route.ProjectId, route.BranchId, legacyBrowser.PreviewId,
                new BrowserPreviewStreamSettingsRequest { Fps = 30, Height = 1080, Quality = "sharp" }));
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, ex.Code);

        // Legacy desktop RPC client without X-HarnessHub-Browser-Preview-Stream omits stream_capable/stream_connected.
        using var receiverWs = await ConnectReceiverStreamAsync(route);
        await SendTextWsAsync(receiverWs, JsonSerializer.Serialize(new
        {
            type = "hello",
            protocol = 1,
            membership_id = route.MembershipId,
            receiver_instance_id = route.InstanceId,
            generation = route.Binding.Generation,
            workspace_request_id = route.Binding.RequestId,
            branch_id = route.BranchId,
            preview_id = legacyBrowser.PreviewId,
            last_frame_seq = 0
        }, HarnessJson.Options));
        _ = await ReceiveTextWsAsync(receiverWs); // welcome

        using var legacyRpcReq = new HttpRequestMessage(HttpMethod.Post, DesktopProtocol.Path + "/rpc/admin");
        legacyRpcReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
        legacyRpcReq.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        legacyRpcReq.Headers.Add(DesktopProtocol.BrowserPreviewsHeader, DesktopProtocol.Version);
        legacyRpcReq.Content = JsonContent.Create(new DesktopCall
        {
            Method = DesktopProtocol.MethodKey(typeof(IAdminService).GetMethod(nameof(IAdminService.ListBrowserPreviewsAsync))!),
            Arguments = [JsonSerializer.SerializeToElement(route.ProjectId), JsonSerializer.SerializeToElement(route.BranchId)]
        }, options: HarnessJson.Options);
        using var legacyRpcRes = await fixture.Client.SendAsync(legacyRpcReq);
        Assert.True(legacyRpcRes.IsSuccessStatusCode, await legacyRpcRes.Content.ReadAsStringAsync());
        using var legacyRpcJson = JsonDocument.Parse(await legacyRpcRes.Content.ReadAsStringAsync());
        var legacyBrowserNode = legacyRpcJson.RootElement.EnumerateArray().Single(item => item.GetProperty("kind").GetString() == "browser");
        Assert.False(legacyBrowserNode.TryGetProperty("stream_capable", out _));
        Assert.False(legacyBrowserNode.TryGetProperty("stream_connected", out _));
    }

    [Fact]
    public async Task Stream_rejects_oversized_frames_and_drops_stale_frames_for_slow_subscribers()
    {
        using var route = await RouteAsync();
        var openReport = Open(route);
        Assert.True((await ReportAsync(route, openReport)).Accepted);

        using var receiverWs = await ConnectReceiverStreamAsync(route);
        await SendTextWsAsync(receiverWs, JsonSerializer.Serialize(new
        {
            type = "hello",
            protocol = 1,
            membership_id = route.MembershipId,
            receiver_instance_id = route.InstanceId,
            generation = route.Binding.Generation,
            workspace_request_id = route.Binding.RequestId,
            branch_id = route.BranchId,
            preview_id = openReport.PreviewId,
            last_frame_seq = 0
        }, HarnessJson.Options));
        _ = await ReceiveTextWsAsync(receiverWs); // welcome

        using var desktopWs = await ConnectDesktopStreamAsync(route, openReport.PreviewId);
        _ = await ReceiveTextWsAsync(receiverWs); // viewers=1
        _ = await ReceiveTextWsAsync(desktopWs); // initial state
        _ = await ReceiveBinaryWsAsync(desktopWs); // initial snapshot

        // Burst 60 frames without draining desktopWs immediately; subscriber mailbox keeps only latest frames.
        var jpegBytes = Convert.FromBase64String(Jpeg);
        for (uint seq = 1; seq <= 60; seq++)
        {
            var pkt = BrowserPreviewStreamProtocol.BuildPacket(
                new BrowserPreviewFrameHeader(1, BrowserPreviewStreamProtocol.EncodingJpeg, 0, 70, seq, seq * 33, 2, 3), jpegBytes);
            await receiverWs.SendAsync(pkt, WebSocketMessageType.Binary, true, CancellationToken.None);
        }

        // Wait briefly for server receive loop to ingest all 60 frames, then read until frame_seq=60 arrives.
        await Task.Delay(150);
        uint lastSeq = 0;
        var reads = 0;
        while (lastSeq < 60 && reads < 60)
        {
            var raw = await ReceiveBinaryWsAsync(desktopWs);
            Assert.True(BrowserPreviewStreamProtocol.TryParseFrame(raw, out var hdr, out _));
            Assert.True(hdr.FrameSequence > lastSeq);
            lastSeq = hdr.FrameSequence;
            reads++;
        }
        Assert.Equal(60u, lastSeq);
        Assert.True(reads < 60, $"Expected DropOldest to coalesce stale frames, but received all {reads} frames.");

        // Oversized binary message (> 24 + 768 KiB) closes publisher with MessageTooBig (1009).
        var oversized = new byte[BrowserPreviewStreamProtocol.MaxBinaryMessageBytes + 16];
        await receiverWs.SendAsync(oversized, WebSocketMessageType.Binary, true, CancellationToken.None);
        var buf = new byte[128];
        var closeRes = await receiverWs.ReceiveAsync(buf, CancellationToken.None);
        Assert.Equal(WebSocketMessageType.Close, closeRes.MessageType);
        Assert.Equal(WebSocketCloseStatus.MessageTooBig, closeRes.CloseStatus);
    }

    [Fact]
    public async Task Legacy_desktop_polling_receives_continuous_frames_from_streaming_receiver_and_releases_viewer_lease()
    {
        using var route = await RouteAsync();
        var openReport = Open(route);
        Assert.True((await ReportAsync(route, openReport)).Accepted);

        using var receiverWs = await ConnectReceiverStreamAsync(route);
        await SendTextWsAsync(receiverWs, JsonSerializer.Serialize(new
        {
            type = "hello",
            protocol = 1,
            membership_id = route.MembershipId,
            receiver_instance_id = route.InstanceId,
            generation = route.Binding.Generation,
            workspace_request_id = route.Binding.RequestId,
            branch_id = route.BranchId,
            preview_id = openReport.PreviewId,
            last_frame_seq = 0
        }, HarnessJson.Options));
        using var welcome = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs));
        Assert.Equal(0, welcome.RootElement.GetProperty("viewer_count").GetInt32());

        // Legacy Desktop polls List + Read(afterSequence=0) without opening a Desktop WS.
        var initialList = Assert.Single(await ListAsync(route));
        Assert.Equal(1, initialList.Sequence);
        var firstRead = (await ReadAsync(route, openReport.PreviewId, after: 0))!;
        Assert.Equal(Png, firstRead.FrameBase64);

        // ReadAsync grants a short legacy observer lease -> Receiver immediately gets viewers=1.
        using var viewersUp = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs));
        Assert.Equal("viewers", viewersUp.RootElement.GetProperty("type").GetString());
        Assert.Equal(1, viewersUp.RootElement.GetProperty("count").GetInt32());

        // Receiver streams 2 binary JPEG frames -> desktop read sequence advances independently of HTTP report sequence.
        var jpegBytes = Convert.FromBase64String(Jpeg);
        for (uint seq = 1; seq <= 2; seq++)
        {
            var pkt = BrowserPreviewStreamProtocol.BuildPacket(
                new BrowserPreviewFrameHeader(1, BrowserPreviewStreamProtocol.EncodingJpeg, 0, 70, seq, seq * 66, 2, 3), jpegBytes);
            await receiverWs.SendAsync(pkt, WebSocketMessageType.Binary, true, CancellationToken.None);
        }

        // Wait briefly for WS receive loop to apply both frames.
        BrowserPreviewView updated = initialList;
        for (var i = 0; i < 40 && updated.Sequence < 3; i++)
        {
            await Task.Delay(25);
            updated = Assert.Single(await ListAsync(route));
        }
        Assert.Equal(3, updated.Sequence);
        var streamedRead = (await ReadAsync(route, openReport.PreviewId, after: 1))!;
        Assert.Equal(3, streamedRead.Preview.Sequence);
        Assert.Equal("image/jpeg", streamedRead.FrameType);
        Assert.Equal(Jpeg, streamedRead.FrameBase64);

        // Subsequent HTTP AI action with HTTP sequence=2 is still accepted (no collision with ReadSequence=3) and advances ReadSequence to 4.
        var clickReport = await ReportAsync(route, openReport with { Sequence = 2, Action = "click" });
        Assert.True(clickReport.Accepted);
        Assert.Equal(2, clickReport.Sequence);
        var afterClick = Assert.Single(await ListAsync(route));
        Assert.Equal(4, afterClick.Sequence);

        // Once legacy Desktop stops polling and the 10s lease expires, Receiver stats/keepalive releases viewers back to 0.
        try
        {
            fixture.Clock.Offset = TimeSpan.FromSeconds(12);
            await SendTextWsAsync(receiverWs, """{"type":"stats","actual_fps":15.0,"width":2,"height":3,"quality":"auto","jpeg_quality":70,"dropped":0,"buffered_bytes":0}""");
            using var viewersDown = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs));
            Assert.Equal("viewers", viewersDown.RootElement.GetProperty("type").GetString());
            Assert.Equal(0, viewersDown.RootElement.GetProperty("count").GetInt32());
        }
        finally
        {
            fixture.Clock.Offset = TimeSpan.Zero;
        }
    }

    private async Task<WebSocket> ConnectReceiverStreamAsync(Route route)
    {
        var wsClient = fixture.App.GetTestServer().CreateWebSocketClient();
        wsClient.SubProtocols.Add(DesktopProtocol.BrowserPreviewStreamSubprotocol);
        wsClient.ConfigureRequest = req =>
        {
            req.Headers.Authorization = $"Bearer {route.World.Developer.Token}";
            req.Headers[DesktopProtocol.BrowserPreviewStreamHeader] = DesktopProtocol.Version;
        };
        return await wsClient.ConnectAsync(
            new Uri($"ws://localhost/api/v1/projects/{route.ProjectId}/browser-previews/stream"),
            CancellationToken.None);
    }

    private async Task<WebSocket> ConnectDesktopStreamAsync(Route route, Guid previewId)
    {
        var wsClient = fixture.App.GetTestServer().CreateWebSocketClient();
        wsClient.SubProtocols.Add(DesktopProtocol.BrowserPreviewStreamSubprotocol);
        wsClient.ConfigureRequest = req =>
        {
            req.Headers.Authorization = $"Bearer {ServerTestFixture.DesktopToken}";
            req.Headers[DesktopProtocol.VersionHeader] = DesktopProtocol.Version;
            req.Headers[DesktopProtocol.BrowserPreviewStreamHeader] = DesktopProtocol.Version;
        };
        return await wsClient.ConnectAsync(
            new Uri($"ws://localhost{DesktopProtocol.Path}/projects/{route.ProjectId}/branches/{route.BranchId}/browser-previews/{previewId}/stream"),
            CancellationToken.None);
    }

    private static Task SendTextWsAsync(WebSocket ws, string text) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);

    private static async Task<string> ReceiveTextWsAsync(WebSocket ws)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var result = await ws.ReceiveAsync(buffer, cts.Token);
            Assert.Equal(WebSocketMessageType.Text, result.MessageType);
            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) return Encoding.UTF8.GetString(ms.ToArray());
        }
    }

    private static async Task<byte[]> ReceiveBinaryWsAsync(WebSocket ws)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var result = await ws.ReceiveAsync(buffer, cts.Token);
            Assert.Equal(WebSocketMessageType.Binary, result.MessageType);
            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) return ms.ToArray();
        }
    }

    private sealed class Route : IDisposable
    {
        public required World World { get; init; }
        public Guid ProjectId => World.Project.ProjectId;
        public required Guid MembershipId { get; init; }
        public required ReceiverWorkspaceView Binding { get; set; }
        public Guid BranchId => Binding.BranchId!.Value;
        public Guid InstallationId { get; } = Guid.NewGuid();
        public Guid InstanceId { get; set; } = Guid.NewGuid();
        public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
        public long Seq { get; set; }
        public void Dispose() { World.Developer.Client.Dispose(); World.Lead.Client.Dispose(); World.Reviewer?.Client.Dispose(); }
    }

    private async Task<Route> RouteAsync()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var invited = (await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, fixture.Options())).Data;
        var membershipId = invited.Members.Single(item => item.AgentId == world.Developer.Agent.AgentId).MembershipId;
        var binding = (await Admin.RequestReceiverSessionAsync(world.Project.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = membershipId }, fixture.Options())).Data;
        var route = new Route { World = world, MembershipId = membershipId, Binding = binding };
        await ReceiverReportAsync(route);
        return route;
    }

    private static ReceiverQueueCounts Queue() => new() { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 };
    private static ReceiverWorkspaceReport Ready(long generation, Guid? requestId, Guid branchId) => new()
    {
        Generation = generation, RequestId = requestId, BranchId = branchId, State = "ready",
        ActualPath = "/fixed-preview-workspace", HostName = "fixed-preview-host", PathKind = "posix", NativeHistory = BranchNativeHistories.New
    };
    private async Task ReceiverReportAsync(Route route, IReadOnlyList<ReceiverBranchSessionReport>? branches = null,
        string nativeSession = ReceiverSessionStates.Ready)
    {
        var report = new ReceiverReportCommand
        {
            MembershipId = route.MembershipId, InstallationId = route.InstallationId, ReceiverInstanceId = route.InstanceId,
            InstanceStartedAt = route.StartedAt, Seq = ++route.Seq, TtlSeconds = 90,
            Receiver = new ReceiverIdentity { Implementation = "fixed-preview-receiver", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = new Dictionary<string, ReceiverCapability>
            {
                [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" },
                [ReceiverCapabilityKeys.ConversationBranches] = new() { State = "supported" },
                [ReceiverCapabilityKeys.BranchSessions] = new() { State = "supported" },
                [ReceiverCapabilityKeys.TurnControls] = new() { State = "supported" }
            },
            Session = nativeSession, Activity = ReceiverActivities.Idle, ActivitySince = route.StartedAt,
            Queue = Queue(), WaitingInteractionIds = [], Workspace = Ready(route.Binding.Generation, route.Binding.RequestId, route.BranchId),
            BranchSessions = branches
        };
        using var response = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(report, HarnessJson.Options), ReceiverKeys.Report(route.InstanceId, route.Seq));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    private static BrowserPreviewReport Open(Route route) => new()
    {
        PreviewId = Guid.NewGuid(), MembershipId = route.MembershipId, ReceiverInstanceId = route.InstanceId,
        BranchId = route.BranchId, Generation = route.Binding.Generation, WorkspaceRequestId = route.Binding.RequestId,
        State = "open", Sequence = 1, Title = "Fixed preview", Entry = "index.html", Action = "open",
        Width = 2, Height = 3, FrameType = "image/png", FrameBase64 = Png
    };
    private static BrowserPreviewReport Close(BrowserPreviewReport report, long sequence) => report with
    { State = "closed", Action = "close", Sequence = sequence, Width = null, Height = null, FrameType = null, FrameBase64 = null,
        SourceText = null, SourceTruncated = false };
    private static BrowserPreviewReport Draft(Route route, string source) => Open(route) with
    { Kind = "web-draft", SourceText = source, Width = null, Height = null, FrameType = null, FrameBase64 = null };
    private static string Endpoint(Guid projectId) => $"/api/v1/projects/{projectId}/browser-previews/report";
    private Task<HttpResponseMessage> RawAsync(Route route, BrowserPreviewReport report, HttpClient? client = null, Guid? projectId = null) =>
        (client ?? route.World.Developer.Client).PostAsJsonAsync(Endpoint(projectId ?? route.ProjectId), report, HarnessJson.Options);
    private async Task<BrowserPreviewReportResult> ReportAsync(Route route, BrowserPreviewReport report, HttpClient? client = null)
    {
        using var response = await RawAsync(route, report, client);
        return await ReportResultAsync(response);
    }
    private static async Task<BrowserPreviewReportResult> ReportResultAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("data").Deserialize<BrowserPreviewReportResult>(HarnessJson.Options)!;
    }
    private Task<IReadOnlyList<BrowserPreviewView>> ListAsync(Route route) => Admin.ListBrowserPreviewsAsync(route.ProjectId, route.BranchId);
    private Task<BrowserPreviewFrameView?> ReadAsync(Route route, Guid previewId, long after = 0) =>
        Admin.ReadBrowserPreviewAsync(route.ProjectId, route.BranchId, previewId, after);
}
