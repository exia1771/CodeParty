using System.Net;
using System.Net.Http.Json;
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
