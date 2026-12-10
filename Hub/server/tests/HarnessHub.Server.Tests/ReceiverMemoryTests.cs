using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class ReceiverMemoryTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IReceiverMemoryService Memory => fixture.GetService<IReceiverMemoryService>();
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private static string RootId => new('a', 64);
    private const string FixedKey = "fixture-note";
    private const string FixedBody = "synthetic memory test text";
    private static string Endpoint(Guid projectId) => $"/api/v1/projects/{projectId}/receiver-memory/sync";

    [Fact]
    public async Task Directory_and_explicit_view_are_transient_and_keep_scope_store_and_revision()
    {
        var route = await RouteAsync();
        var cursor = (await fixture.GetService<IQueryService>().GetSnapshotAsync(route.ProjectId)).EventCursor;
        var query = Query(route) with { Scope = "friend" };
        var directory = Memory.ListAsync(route.ProjectId, query);
        var request = await PollRequestAsync(route);
        Assert.Equal("list", request.Operation);
        Assert.Equal("friend", request.Scope);
        Assert.Null(request.Key);
        Assert.Null(request.RootId);
        var expected = ListResult(request, canView: true) with { Partial = true };
        using (var response = await SyncRawAsync(route, Sync(route) with { Receipt = expected }))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var listed = await directory;
        Assert.Equal(RootId, listed.RootId);
        Assert.True(listed.Partial);
        Assert.Equal(FixedKey, Assert.Single(listed.Entries!).Key);
        Assert.True(Assert.Single(listed.Entries!).CanView);
        Assert.Null(listed.Content);

        var viewing = Memory.ReadAsync(route.ProjectId, query with
        {
            Key = FixedKey, ExpectedRevision = 3, RootId = listed.RootId
        });
        request = await PollRequestAsync(route);
        Assert.Equal("read", request.Operation);
        Assert.Equal("friend", request.Scope);
        Assert.Equal(FixedKey, request.Key);
        Assert.Equal(3L, request.ExpectedRevision);
        Assert.Equal(RootId, request.RootId);
        var receipt = ReadResult(request);
        using (var response = await SyncRawAsync(route, Sync(route) with { Receipt = receipt }))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.DoesNotContain(FixedBody, await response.Content.ReadAsStringAsync());
        }
        using (var response = await SyncRawAsync(route, Sync(route) with { Receipt = receipt }))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(FixedBody, (await viewing).Content);
        Assert.Equal(cursor, (await fixture.GetService<IQueryService>().GetSnapshotAsync(route.ProjectId)).EventCursor);
        Assert.DoesNotContain(fixture.Logs.Lines, line => line.Contains(FixedBody, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Actual_desktop_rpc_returns_only_requested_body_and_disables_caching()
    {
        var route = await RouteAsync();
        using var call = new HttpRequestMessage(HttpMethod.Post, DesktopProtocol.Path + "/rpc/memory");
        call.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
        call.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        call.Headers.Add(DesktopProtocol.MemoryManagementHeader, DesktopProtocol.Version);
        call.Content = JsonContent.Create(new DesktopCall
        {
            Method = DesktopProtocol.MethodKey(typeof(IReceiverMemoryService).GetMethod(nameof(IReceiverMemoryService.ReadAsync))!),
            Arguments = [JsonSerializer.SerializeToElement(route.ProjectId, HarnessJson.Options),
                JsonSerializer.SerializeToElement(ViewQuery(route), HarnessJson.Options)]
        }, options: HarnessJson.Options);
        var waiting = fixture.Client.SendAsync(call);
        var request = await PollRequestAsync(route);
        using var receipt = await SyncRawAsync(route, Sync(route) with { Receipt = ReadResult(request) });
        Assert.Equal(HttpStatusCode.OK, receipt.StatusCode);
        Assert.True(receipt.Headers.CacheControl?.NoStore);
        Assert.DoesNotContain(FixedBody, await receipt.Content.ReadAsStringAsync());
        using var response = await waiting;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadFromJsonAsync<ReceiverMemoryResult>(HarnessJson.Options);
        Assert.Equal(FixedBody, Assert.IsType<ReceiverMemoryResult>(body).Content);
        Assert.DoesNotContain(fixture.Logs.Lines, line => line.Contains(FixedBody, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Default_denial_of_body_can_coexist_with_directory_and_permission_is_rechecked_for_view()
    {
        var route = await RouteAsync();
        var list = Memory.ListAsync(route.ProjectId, Query(route));
        var request = await PollRequestAsync(route);
        using (var response = await SyncRawAsync(route, Sync(route) with { Receipt = ListResult(request, canView: false) }))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(Assert.Single((await list).Entries!).CanView);

        // A desktop caller can request a View; only the Receiver's explicit approval can produce content.
        var view = Memory.ReadAsync(route.ProjectId, ViewQuery(route));
        request = await PollRequestAsync(route);
        using (var denied = await SyncRawAsync(route, Sync(route) with
        {
            Receipt = new ReceiverMemoryResult { RequestId = request.RequestId, State = "failed", ErrorCode = "forbidden" }
        }))
            Assert.Equal(HttpStatusCode.OK, denied.StatusCode);
        var result = await view;
        Assert.Equal("forbidden", result.ErrorCode);
        Assert.Null(result.Content);
    }

    [Fact]
    public async Task Scope_and_root_are_exact_and_directory_cannot_contain_body()
    {
        var route = await RouteAsync();
        var list = Memory.ListAsync(route.ProjectId, Query(route));
        var request = await PollRequestAsync(route);
        foreach (var invalid in new[]
        {
            ListResult(request) with { Scope = "global" },
            ListResult(request) with { Content = FixedBody },
            ListResult(request) with { Key = FixedKey },
            ListResult(request) with { RootId = "/private/memory" },
            ListResult(request) with { Partial = null },
            ListResult(request) with { Entries =
                [new ReceiverMemoryEntry { Key = "../forbidden", Revision = 1, UpdatedAt = DateTimeOffset.UtcNow, CanView = false }] },
            ListResult(request) with { Entries =
                [new ReceiverMemoryEntry { Key = FixedKey, Revision = 0, UpdatedAt = DateTimeOffset.UtcNow, CanView = false }] },
            ListResult(request) with { Entries =
                [new ReceiverMemoryEntry { Key = FixedKey, Revision = 1, UpdatedAt = DateTimeOffset.UtcNow, CanView = false },
                 new ReceiverMemoryEntry { Key = FixedKey, Revision = 2, UpdatedAt = DateTimeOffset.UtcNow, CanView = false }] }
        })
        {
            using var bad = await SyncRawAsync(route, Sync(route) with { Receipt = invalid });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
            Assert.False(list.IsCompleted);
        }
        using (var good = await SyncRawAsync(route, Sync(route) with { Receipt = ListResult(request) }))
            Assert.Equal(HttpStatusCode.OK, good.StatusCode);
        Assert.Single((await list).Entries!);

        var view = Memory.ReadAsync(route.ProjectId, ViewQuery(route));
        request = await PollRequestAsync(route);
        foreach (var invalid in new[]
        {
            ReadResult(request) with { Scope = "global" },
            ReadResult(request) with { Key = "another-key" },
            ReadResult(request) with { Revision = 4 },
            ReadResult(request) with { RootId = new string('b', 64) },
            ReadResult(request) with { Content = new string('x', 4097) },
            ReadResult(request) with { Entries = [], Partial = false },
            new ReceiverMemoryResult { RequestId = request.RequestId, State = "failed", ErrorCode = "forbidden", Content = FixedBody }
        })
        {
            using var bad = await SyncRawAsync(route, Sync(route) with { Receipt = invalid });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
            Assert.False(view.IsCompleted);
        }
        using (var good = await SyncRawAsync(route, Sync(route) with { Receipt = ReadResult(request) }))
            Assert.Equal(HttpStatusCode.OK, good.StatusCode);
        Assert.Equal(FixedBody, (await view).Content);
    }

    [Fact]
    public async Task Only_authenticated_desktop_can_request_and_other_connector_cannot_complete()
    {
        var route = await RouteAsync();
        var principal = await fixture.GetService<IConnectorAuthenticator>()
            .AuthenticateAsync(route.World.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
        {
            Assert.Equal(BusinessErrorCodes.Forbidden, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                Memory.ListAsync(route.ProjectId, Query(route)))).Code);
            Assert.Equal(BusinessErrorCodes.Forbidden, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                Memory.ReadAsync(route.ProjectId, ViewQuery(route)))).Code);
        }
        Assert.Equal(BusinessErrorCodes.Forbidden, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Memory.SyncAsync(route.ProjectId, Sync(route)))).Code);
        Assert.True(DesktopProtocol.IsDesktopMethod(typeof(IReceiverMemoryService).GetMethod(nameof(IReceiverMemoryService.ListAsync))!));
        Assert.True(DesktopProtocol.IsDesktopMethod(typeof(IReceiverMemoryService).GetMethod(nameof(IReceiverMemoryService.ReadAsync))!));
        Assert.False(DesktopProtocol.IsDesktopMethod(typeof(IReceiverMemoryService).GetMethod(nameof(IReceiverMemoryService.SyncAsync))!));

        using var cancellation = new CancellationTokenSource();
        var view = Memory.ReadAsync(route.ProjectId, ViewQuery(route), cancellation.Token);
        var request = await PollRequestAsync(route);
        var other = await RouteAsync();
        using (var wrong = await SyncRawAsync(other, Sync(other) with { Receipt = ReadResult(request) }))
            Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);
        Assert.False(view.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => view);
    }

    [Fact]
    public async Task Old_capability_and_stale_routes_cannot_dispatch_and_pending_route_switch_is_fenced()
    {
        var old = await RouteAsync(memorySupported: false);
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Memory.ListAsync(old.ProjectId, Query(old)))).Code);
        var route = await RouteAsync();
        foreach (var query in new[] { Query(route) with { Generation = 1 },
            Query(route) with { WorkspaceRequestId = Guid.NewGuid() },
            Query(route) with { ConnectorId = route.World.Lead.Connector.ConnectorId },
            Query(route) with { ReceiverInstanceId = Guid.NewGuid() } })
            Assert.Equal(BusinessErrorCodes.ParticipationStale, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                Memory.ListAsync(route.ProjectId, query))).Code);
        using var cancellation = new CancellationTokenSource();
        var view = Memory.ReadAsync(route.ProjectId, ViewQuery(route), cancellation.Token);
        var request = await PollRequestAsync(route);
        await Admin.RequestReceiverSessionAsync(route.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = route.MembershipId }, fixture.Options());
        using (var stale = await SyncRawAsync(route, Sync(route) with { Receipt = ReadResult(request) }))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => view);
    }

    [Fact]
    public async Task Expiry_and_cancellation_drop_pending_requests_and_late_body_receipts()
    {
        var route = await RouteAsync();
        var view = Memory.ReadAsync(route.ProjectId, ViewQuery(route));
        var request = await PollRequestAsync(route);
        fixture.Clock.Offset = TimeSpan.FromSeconds(21);
        try
        {
            using var late = await SyncRawAsync(route, Sync(route) with { Receipt = ReadResult(request) });
            Assert.Equal(HttpStatusCode.OK, late.StatusCode);
            Assert.Equal("unavailable", (await view).ErrorCode);
            Assert.Null((await view).Content);
            using var json = JsonDocument.Parse(await late.Content.ReadAsStringAsync());
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("data").GetProperty("request").ValueKind);
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }

        using var cancellation = new CancellationTokenSource();
        var cancelled = Memory.ReadAsync(route.ProjectId, ViewQuery(route), cancellation.Token);
        request = await PollRequestAsync(route);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        using var repeated = await SyncRawAsync(route, Sync(route) with { Receipt = ReadResult(request) });
        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        using var polled = JsonDocument.Parse(await repeated.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Null, polled.RootElement.GetProperty("data").GetProperty("request").ValueKind);
    }

    [Fact]
    public async Task Revoked_connector_cannot_request_or_deliver_memory_data()
    {
        var route = await RouteAsync();
        using var cancellation = new CancellationTokenSource();
        var view = Memory.ReadAsync(route.ProjectId, ViewQuery(route), cancellation.Token);
        var request = await PollRequestAsync(route);
        await Admin.RevokeAccessTokenAsync(route.World.Developer.AccessTokenId, fixture.Options());
        using var rejected = await SyncRawAsync(route, Sync(route) with { Receipt = ReadResult(request) });
        Assert.False(rejected.IsSuccessStatusCode);
        Assert.Equal(BusinessErrorCodes.ParticipationStale, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Memory.ListAsync(route.ProjectId, Query(route)))).Code);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => view);
    }

    private static ReceiverMemoryResult ListResult(ReceiverMemoryRequest request, bool canView = false) => new()
    {
        RequestId = request.RequestId, State = "ready", Scope = request.Scope, RootId = RootId, Partial = false,
        Entries = [new ReceiverMemoryEntry { Key = FixedKey, Revision = 3, UpdatedAt = DateTimeOffset.UtcNow, CanView = canView }]
    };

    private static ReceiverMemoryResult ReadResult(ReceiverMemoryRequest request) => new()
    {
        RequestId = request.RequestId, State = "ready", Scope = request.Scope, RootId = request.RootId,
        Key = request.Key, Revision = request.ExpectedRevision, Content = FixedBody
    };

    private sealed record Route(World World, Guid ProjectId, Guid MembershipId, Guid InstanceId);

    private async Task<Route> RouteAsync(bool memorySupported = true)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var members = (await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        {
            Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }]
        }, fixture.Options())).Data.Members;
        var membership = members.Single(row => row.AgentId == world.Developer.Agent.AgentId).MembershipId;
        var instance = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var report = new ReceiverReportCommand
        {
            MembershipId = membership, InstallationId = Guid.NewGuid(), ReceiverInstanceId = instance, InstanceStartedAt = now,
            Seq = 1, TtlSeconds = 90, Receiver = new ReceiverIdentity
            { Implementation = "fixed-memory-receiver", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = new Dictionary<string, ReceiverCapability>
            {
                [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" },
                [ReceiverCapabilityKeys.MemoryManagement] = new() { State = memorySupported ? "supported" : "unsupported",
                    Reason = memorySupported ? null : "not_implemented" }
            },
            Session = "ready", Activity = "idle", ActivitySince = now,
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
            Workspace = new ReceiverWorkspaceReport
            { Generation = 0, State = "ready", ActualPath = "/fixed-memory-workspace", HostName = "fixed-remote-machine", PathKind = "posix" }
        };
        using var response = await fixture.PostCommandRawAsync(world.Developer.Client, world.Project.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(report, HarnessJson.Options), ReceiverKeys.Report(instance, 1));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return new Route(world, world.Project.ProjectId, membership, instance);
    }

    private static ReceiverMemoryQuery Query(Route route) => new()
    {
        MembershipId = route.MembershipId, ConnectorId = route.World.Developer.Connector.ConnectorId,
        ReceiverInstanceId = route.InstanceId, Generation = 0, Scope = "conversation"
    };

    private static ReceiverMemoryQuery ViewQuery(Route route) => Query(route) with { Key = FixedKey, ExpectedRevision = 3, RootId = RootId };
    private static ReceiverMemorySync Sync(Route route) => new()
    { MembershipId = route.MembershipId, ReceiverInstanceId = route.InstanceId, Generation = 0 };

    private Task<HttpResponseMessage> SyncRawAsync(Route route, ReceiverMemorySync command) => route.World.Developer.Client.PostAsJsonAsync(
        Endpoint(route.ProjectId), command, HarnessJson.Options);

    private async Task<ReceiverMemoryRequest> PollRequestAsync(Route route)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            using var response = await SyncRawAsync(route, Sync(route));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var request = json.RootElement.GetProperty("data").GetProperty("request");
            if (request.ValueKind != JsonValueKind.Null)
                return request.Deserialize<ReceiverMemoryRequest>(HarnessJson.Options)!;
            await Task.Delay(10);
        }
        throw new InvalidOperationException("The fixed memory request was not dispatched.");
    }
}
