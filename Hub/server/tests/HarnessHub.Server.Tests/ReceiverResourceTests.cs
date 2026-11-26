using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class ReceiverResourceTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IReceiverResourceService Resources => fixture.GetService<IReceiverResourceService>();
    private IAdminService Admin => fixture.GetService<IAdminService>();

    [Fact]
    public async Task Directory_and_file_data_return_only_to_the_requesting_desktop_without_persistent_events()
    {
        var route = await RouteAsync();
        var cursor = (await fixture.GetService<IQueryService>().GetSnapshotAsync(route.ProjectId)).EventCursor;
        var query = Query(route) with { RelativePath = "nested" };
        var waiting = Resources.BrowseAsync(route.ProjectId, query);
        var request = await PollRequestAsync(route);
        Assert.Equal("/fixed-resource-root", request.ActualPath);
        Assert.Equal("nested", request.RelativePath);
        Assert.Equal(route.InstanceId, request.ReceiverInstanceId);
        using var acknowledged = await SyncRawAsync(route, Sync(route) with { Receipt = new ReceiverResourceResult
        {
            RequestId = request.RequestId, State = "ready", Entries = [new ReceiverResourceEntry
            { Name = "fixed.txt", RelativePath = "nested/fixed.txt", IsDirectory = false, SizeBytes = 17 }]
        } });
        Assert.Equal(HttpStatusCode.OK, acknowledged.StatusCode);
        Assert.Equal("fixed.txt", Assert.Single((await waiting).Entries!).Name);

        var file = Resources.BrowseAsync(route.ProjectId, Query(route) with { Operation = "read", RelativePath = "nested/fixed.txt" });
        request = await PollRequestAsync(route);
        const string source = "fixed resource test text";
        var receipt = new ReceiverResourceResult { RequestId = request.RequestId, State = "ready", ContentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(source)) };
        using (var response = await SyncRawAsync(route, Sync(route) with { Receipt = receipt })) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using (var repeated = await SyncRawAsync(route, Sync(route) with { Receipt = receipt })) Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        Assert.Equal(source, Encoding.UTF8.GetString(Convert.FromBase64String((await file).ContentBase64!)));
        Assert.Equal(cursor, (await fixture.GetService<IQueryService>().GetSnapshotAsync(route.ProjectId)).EventCursor);
        Assert.DoesNotContain(fixture.Logs.Lines, line => line.Contains(source, StringComparison.Ordinal));
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.ReceiverWorkspaceResources);
    }

    [Fact]
    public async Task Canonical_paths_and_private_state_are_rejected_before_dispatch()
    {
        var route = await RouteAsync();
        foreach (var value in new[] { "../other", "/absolute", "D:/absolute", "a\\b", ".git/config", "nested/.HARNESS/state", "nested//file", "a/./b", ".git.", "a\0b" })
            Assert.Equal(BusinessErrorCodes.ValidationError, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                Resources.BrowseAsync(route.ProjectId, Query(route) with { RelativePath = value }))).Code);
        using var response = await SyncRawAsync(route, Sync(route));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("data").GetProperty("request").ValueKind);
    }

    [Fact]
    public async Task Only_desktop_can_browse_and_only_selected_connector_can_submit_a_receipt()
    {
        var route = await RouteAsync();
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(route.World.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
            Assert.Equal(BusinessErrorCodes.Forbidden, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Resources.BrowseAsync(route.ProjectId, Query(route)))).Code);
        Assert.Equal(BusinessErrorCodes.Forbidden, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Resources.SyncAsync(route.ProjectId, Sync(route)))).Code);
        using var cancel = new CancellationTokenSource();
        var browse = Resources.BrowseAsync(route.ProjectId, Query(route), cancel.Token);
        var request = await PollRequestAsync(route);
        using (var wrong = await route.World.Lead.Client.PostAsJsonAsync($"/api/v1/projects/{route.ProjectId}/receiver-resources/sync",
            Sync(route) with { Receipt = new ReceiverResourceResult { RequestId = request.RequestId, State = "failed", ErrorCode = "unavailable" } }, HarnessJson.Options))
            Assert.False(wrong.IsSuccessStatusCode);
        Assert.False(browse.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => browse);
    }

    [Fact]
    public async Task Stale_instance_generation_connector_and_workspace_CAS_never_dispatch()
    {
        var route = await RouteAsync();
        foreach (var query in new[] { Query(route) with { Generation = 1 }, Query(route) with { WorkspaceRequestId = Guid.NewGuid() },
            Query(route) with { ConnectorId = route.World.Lead.Connector.ConnectorId }, Query(route) with { ReceiverInstanceId = Guid.NewGuid() } })
            Assert.Equal(BusinessErrorCodes.ParticipationStale, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Resources.BrowseAsync(route.ProjectId, query))).Code);
        using var cancelled = new CancellationTokenSource();
        var old = Resources.BrowseAsync(route.ProjectId, Query(route), cancelled.Token);
        var request = await PollRequestAsync(route);
        await Admin.RequestReceiverSessionAsync(route.ProjectId, new RequestReceiverSessionCommand { MembershipId = route.MembershipId }, fixture.Options());
        using var stale = await SyncRawAsync(route, Sync(route) with { Receipt = new ReceiverResourceResult
        { RequestId = request.RequestId, State = "ready", Entries = [] } });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => old);
    }

    [Fact]
    public async Task Directory_results_cannot_smuggle_other_paths_private_state_or_file_payloads()
    {
        var route = await RouteAsync();
        var waiting = Resources.BrowseAsync(route.ProjectId, Query(route));
        var request = await PollRequestAsync(route);
        foreach (var entry in new[]
        {
            new ReceiverResourceEntry { Name = "fixed.txt", RelativePath = "../fixed.txt", IsDirectory = false, SizeBytes = 1 },
            new ReceiverResourceEntry { Name = ".git", RelativePath = ".git", IsDirectory = true },
            new ReceiverResourceEntry { Name = "fixed.txt", RelativePath = "fixed.txt", IsDirectory = false, SizeBytes = -1 }
        })
        {
            using var bad = await SyncRawAsync(route, Sync(route) with { Receipt = new ReceiverResourceResult
            { RequestId = request.RequestId, State = "ready", Entries = [entry] } });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
            Assert.False(waiting.IsCompleted);
        }
        using var failure = await SyncRawAsync(route, Sync(route) with { Receipt = new ReceiverResourceResult
        { RequestId = request.RequestId, State = "failed", ErrorCode = "unavailable" } });
        Assert.Equal(HttpStatusCode.OK, failure.StatusCode);
        Assert.Equal("unavailable", (await waiting).ErrorCode);
    }

    [Fact]
    public async Task File_payload_limit_is_one_MiB_and_encoding_is_validated()
    {
        var route = await RouteAsync();
        var waiting = Resources.BrowseAsync(route.ProjectId, Query(route) with { Operation = "read", RelativePath = "fixed.bin" });
        var request = await PollRequestAsync(route);
        foreach (var base64 in new[] { "%%invalid%%", Convert.ToBase64String(new byte[1024 * 1024 + 1]) })
        {
            using var invalid = await SyncRawAsync(route, Sync(route) with { Receipt = new ReceiverResourceResult
            { RequestId = request.RequestId, State = "ready", ContentBase64 = base64 } });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        }
        var content = Convert.ToBase64String(new byte[1024 * 1024]);
        using var success = await SyncRawAsync(route, Sync(route) with { Receipt = new ReceiverResourceResult
        { RequestId = request.RequestId, State = "ready", ContentBase64 = content } });
        Assert.Equal(HttpStatusCode.OK, success.StatusCode);
        Assert.Equal(content, (await waiting).ContentBase64);
    }

    [Fact]
    public async Task Expired_requests_and_cancelled_views_are_removed_and_late_receipts_do_not_reappear()
    {
        var route = await RouteAsync();
        var waiting = Resources.BrowseAsync(route.ProjectId, Query(route));
        var request = await PollRequestAsync(route);
        fixture.Clock.Offset = TimeSpan.FromSeconds(21);
        try
        {
            using var late = await SyncRawAsync(route, Sync(route) with { Receipt = new ReceiverResourceResult
            { RequestId = request.RequestId, State = "ready", Entries = [] } });
            Assert.Equal(HttpStatusCode.OK, late.StatusCode);
            Assert.Equal("unavailable", (await waiting).ErrorCode);
            using var json = JsonDocument.Parse(await late.Content.ReadAsStringAsync());
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("data").GetProperty("request").ValueKind);
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
        using var cancellation = new CancellationTokenSource();
        var cancelled = Resources.BrowseAsync(route.ProjectId, Query(route), cancellation.Token);
        await PollRequestAsync(route);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        using var poll = await SyncRawAsync(route, Sync(route));
        using var polled = JsonDocument.Parse(await poll.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Null, polled.RootElement.GetProperty("data").GetProperty("request").ValueKind);
    }

    [Fact]
    public async Task Resource_endpoint_limits_both_known_length_and_chunked_bodies()
    {
        var route = await RouteAsync();
        foreach (var known in new[] { true, false })
        {
            using var content = new OversizedContent(known);
            using var result = await route.World.Developer.Client.PostAsync($"/api/v1/projects/{route.ProjectId}/receiver-resources/sync", content);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, result.StatusCode);
            using var json = JsonDocument.Parse(await result.Content.ReadAsStringAsync());
            Assert.Equal(1536 * 1024, json.RootElement.GetProperty("error").GetProperty("details").GetProperty("limit_bytes").GetInt32());
        }
    }

    [Fact]
    public async Task A_receipt_from_another_valid_route_cannot_complete_the_request()
    {
        var route = await RouteAsync();
        var other = await RouteAsync();
        using var cancellation = new CancellationTokenSource();
        var waiting = Resources.BrowseAsync(route.ProjectId, Query(route), cancellation.Token);
        var request = await PollRequestAsync(route);
        using var response = await SyncRawAsync(other, Sync(other) with { Receipt = new ReceiverResourceResult
        { RequestId = request.RequestId, State = "ready", Entries = [] } });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.False(waiting.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    [Fact]
    public async Task Revoked_credentials_and_expired_leases_cannot_dispatch_desktop_reads()
    {
        var route = await RouteAsync();
        await Admin.RevokeAccessTokenAsync(route.World.Developer.AccessTokenId, fixture.Options());
        Assert.Equal(BusinessErrorCodes.ParticipationStale, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Resources.BrowseAsync(route.ProjectId, Query(route)))).Code);
        var expiring = await RouteAsync();
        fixture.Clock.Offset = TimeSpan.FromMinutes(2);
        try
        {
            Assert.Equal(BusinessErrorCodes.ParticipationStale, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                Resources.BrowseAsync(expiring.ProjectId, Query(expiring)))).Code);
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
    }

    [Fact]
    public async Task An_unadvertised_capability_cannot_be_treated_as_resource_support()
    {
        var route = await RouteAsync(resourceSupported: false);
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Resources.BrowseAsync(route.ProjectId, Query(route)))).Code);
    }

    private sealed class OversizedContent(bool known) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 1536 * 1024 + 1; return known; }
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            // Leading JSON whitespace forces streaming parsers to consume the full bounded input.
            var buffer = Enumerable.Repeat((byte)' ', 8192).ToArray();
            var remaining = 1536 * 1024 + 1;
            while (remaining > 0) { var count = Math.Min(remaining, buffer.Length); await stream.WriteAsync(buffer.AsMemory(0, count)); remaining -= count; }
        }
    }

    private sealed record Route(World World, Guid ProjectId, Guid MembershipId, Guid InstanceId);

    private async Task<Route> RouteAsync(bool resourceSupported = true)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var members = (await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, fixture.Options())).Data.Members;
        var membership = members.Single(row => row.AgentId == world.Developer.Agent.AgentId).MembershipId;
        var instance = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var report = new ReceiverReportCommand
        {
            MembershipId = membership, InstallationId = Guid.NewGuid(), ReceiverInstanceId = instance, InstanceStartedAt = now,
            Seq = 1, TtlSeconds = 90, Receiver = new ReceiverIdentity
            { Implementation = "fixed-resource-receiver", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = new Dictionary<string, ReceiverCapability>
            {
                [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" },
                [ReceiverCapabilityKeys.WorkspaceResources] = new() { State = resourceSupported ? "supported" : "unsupported",
                    Reason = resourceSupported ? null : "not_implemented" }
            },
            Session = "ready", Activity = "idle", ActivitySince = now,
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
            Workspace = new ReceiverWorkspaceReport { Generation = 0, State = "ready", ActualPath = "/fixed-resource-root", HostName = "fixed-remote-machine", PathKind = "posix" }
        };
        using var response = await fixture.PostCommandRawAsync(world.Developer.Client, world.Project.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(report, HarnessJson.Options), ReceiverKeys.Report(instance, 1));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return new Route(world, world.Project.ProjectId, membership, instance);
    }

    private static ReceiverResourceQuery Query(Route route) => new()
    {
        MembershipId = route.MembershipId, ConnectorId = route.World.Developer.Connector.ConnectorId,
        ReceiverInstanceId = route.InstanceId, Generation = 0, Operation = "list"
    };
    private static ReceiverResourceSync Sync(Route route) => new() { MembershipId = route.MembershipId, ReceiverInstanceId = route.InstanceId, Generation = 0 };
    private Task<HttpResponseMessage> SyncRawAsync(Route route, ReceiverResourceSync command) => route.World.Developer.Client.PostAsJsonAsync(
        $"/api/v1/projects/{route.ProjectId}/receiver-resources/sync", command, HarnessJson.Options);

    private async Task<ReceiverResourceRequest> PollRequestAsync(Route route)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            using var response = await SyncRawAsync(route, Sync(route));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var request = json.RootElement.GetProperty("data").GetProperty("request");
            if (request.ValueKind != JsonValueKind.Null) return request.Deserialize<ReceiverResourceRequest>(HarnessJson.Options)!;
            await Task.Delay(10);
        }
        throw new InvalidOperationException("The fixed resource request was not dispatched.");
    }
}
