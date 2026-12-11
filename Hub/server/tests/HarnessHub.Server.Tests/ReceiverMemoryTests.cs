using System.Net;
using System.Net.Http.Json;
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
    private const string Endpoint = "/api/v1/receiver-memory/settings/sync";

    [Fact]
    public async Task Get_returns_the_receivers_current_switches_without_any_note_fields()
    {
        var route = await RouteAsync();
        var reading = Memory.GetSettingsAsync(route.ConnectorId, route.InstanceId);
        using var response = await SyncRawAsync(route, Sync(route, State(0)));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var result = await reading;
        Assert.Equal("ready", result.State);
        Assert.Equal(0, result.Settings!.Revision);
        Assert.True(result.Settings.Enabled);
        Assert.True(result.Settings.Scopes.Conversation);
        Assert.True(result.Settings.Scopes.Friend);
        Assert.True(result.Settings.Scopes.Global);
        var wire = JsonSerializer.Serialize(result, HarnessJson.Options);
        Assert.DoesNotContain("\"key\"", wire, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"content\"", wire, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"source\"", wire, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Update_is_delivered_once_and_completes_only_after_a_matching_receipt()
    {
        var route = await RouteAsync();
        await PrimeAsync(route);
        var update = new ReceiverMemorySettingsUpdate
        {
            ExpectedRevision = 0,
            Enabled = false,
            Scopes = new ReceiverMemoryScopeSettings { Conversation = true, Friend = false, Global = true }
        };
        var updating = Memory.UpdateSettingsAsync(route.ConnectorId, route.InstanceId, update);
        var request = await PollRequestAsync(route);
        Assert.Equal("update", request.Operation);
        Assert.Equal(0, request.ExpectedRevision);
        Assert.False(request.Enabled);
        Assert.True(request.Scopes.Conversation);
        Assert.False(request.Scopes.Friend);
        Assert.True(request.Scopes.Global);
        Assert.False(updating.IsCompleted, "the switch change is not applied until the receiver answers");
        using (var repeated = await SyncRawAsync(route, Sync(route, State(1, false, true, false, true))))
        {
            using var json = JsonDocument.Parse(await repeated.Content.ReadAsStringAsync());
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("data").GetProperty("request").ValueKind);
        }
        var receipt = new ReceiverMemorySettingsReceipt
        {
            RequestId = request.RequestId,
            State = "ready",
            Settings = State(1, false, true, false, true)
        };
        using (var accepted = await SyncRawAsync(route, Sync(route, receipt.Settings, receipt)))
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var saved = await updating;
        Assert.Equal("ready", saved.State);
        Assert.Equal(1, saved.Settings!.Revision);
        Assert.False(saved.Settings.Enabled);
        Assert.False(saved.Settings.AllowsFriend);
        Assert.True(saved.Settings.Scopes.Global);
    }

    [Fact]
    public async Task Stale_revision_and_mismatched_receipt_do_not_report_success()
    {
        var route = await RouteAsync();
        await PrimeAsync(route);
        var stale = await Memory.UpdateSettingsAsync(route.ConnectorId, route.InstanceId, new ReceiverMemorySettingsUpdate
        {
            ExpectedRevision = 9,
            Enabled = false,
            Scopes = new ReceiverMemoryScopeSettings { Conversation = true, Friend = true, Global = true }
        });
        Assert.Equal("failed", stale.State);
        Assert.Equal("conflict", stale.ErrorCode);

        var updating = Memory.UpdateSettingsAsync(route.ConnectorId, route.InstanceId, new ReceiverMemorySettingsUpdate
        {
            ExpectedRevision = 0,
            Enabled = false,
            Scopes = new ReceiverMemoryScopeSettings { Conversation = true, Friend = true, Global = true }
        });
        var request = await PollRequestAsync(route);
        var bad = new ReceiverMemorySettingsReceipt
        {
            RequestId = request.RequestId,
            State = "ready",
            Settings = State(2, false, true, true, true)
        };
        using (var rejected = await SyncRawAsync(route, Sync(route, State(1, false, true, true, true), bad)))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.False(updating.IsCompleted);
        using (var failed = await SyncRawAsync(route, Sync(route, State(0), new ReceiverMemorySettingsReceipt
               {
                   RequestId = request.RequestId, State = "failed", ErrorCode = "busy"
               })))
            Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
        var result = await updating;
        Assert.Equal("failed", result.State);
        Assert.Equal("busy", result.ErrorCode);
        Assert.Null(result.Settings);
    }

    [Fact]
    public async Task Concurrent_and_cancelled_updates_never_report_success()
    {
        var route = await RouteAsync();
        await PrimeAsync(route);
        using var cancellation = new CancellationTokenSource();
        var first = Memory.UpdateSettingsAsync(route.ConnectorId, route.InstanceId, new ReceiverMemorySettingsUpdate
        {
            ExpectedRevision = 0,
            Enabled = false,
            Scopes = new ReceiverMemoryScopeSettings { Conversation = true, Friend = true, Global = true }
        }, cancellation.Token);
        await PollRequestAsync(route);
        var second = await Memory.UpdateSettingsAsync(route.ConnectorId, route.InstanceId, new ReceiverMemorySettingsUpdate
        {
            ExpectedRevision = 0,
            Enabled = true,
            Scopes = new ReceiverMemoryScopeSettings { Conversation = false, Friend = false, Global = false }
        });
        Assert.Equal("failed", second.State);
        Assert.Equal("busy", second.ErrorCode);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(first.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Wire_request_and_cross_end_fixture_carry_the_receiver_instance()
    {
        var route = await RouteAsync();
        await PrimeAsync(route);
        var updating = Memory.UpdateSettingsAsync(route.ConnectorId, route.InstanceId, new ReceiverMemorySettingsUpdate
        {
            ExpectedRevision = 0,
            Enabled = false,
            Scopes = new ReceiverMemoryScopeSettings { Conversation = true, Friend = false, Global = true }
        });
        using var response = await SyncRawAsync(route, Sync(route, State(0)));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var requestElement = json.RootElement.GetProperty("data").GetProperty("request").Clone();
        Assert.Equal(route.InstanceId, requestElement.GetProperty("receiver_instance_id").GetGuid());
        var request = requestElement.Deserialize<ReceiverMemorySettingsRequest>(HarnessJson.Options)!;
        Assert.Equal(route.InstanceId, request.ReceiverInstanceId);

        var fixturePath = LocateRepoFile("Receiver/common/test/fixtures/hub-memory-settings-request.json");
        using var fixtureDocument = JsonDocument.Parse(File.ReadAllText(fixturePath));
        var fixture = fixtureDocument.RootElement.Deserialize<ReceiverMemorySettingsRequest>(HarnessJson.Options)!;
        Assert.Equal(Guid.Parse("00000000-0000-4000-8000-000000000009"), fixture.ReceiverInstanceId);
        Assert.Equal("update", fixture.Operation);
        Assert.Equal(0, fixture.ExpectedRevision);
        Assert.False(fixture.Enabled);
        Assert.True(fixture.Scopes.Conversation);
        Assert.False(fixture.Scopes.Friend);
        Assert.True(fixture.Scopes.Global);
        var serialized = JsonSerializer.SerializeToElement(fixture, HarnessJson.Options);
        foreach (var property in fixtureDocument.RootElement.EnumerateObject())
        {
            Assert.True(serialized.TryGetProperty(property.Name, out var actual),
                $"The Hub request contract is missing '{property.Name}' from the cross-end fixture.");
            Assert.True(JsonElement.DeepEquals(property.Value, actual),
                $"The Hub request contract changed '{property.Name}' without the cross-end fixture.");
        }

        using (var accepted = await SyncRawAsync(route, Sync(route, State(1, false, true, false, true),
                   new ReceiverMemorySettingsReceipt
                   {
                       RequestId = request.RequestId,
                       State = "ready",
                       Settings = State(1, false, true, false, true)
                   })))
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal("ready", (await updating).State);
    }

    [Fact]
    public async Task Wrong_instance_capability_and_old_directory_surface_are_refused()
    {
        var route = await RouteAsync();
        var otherInstance = Guid.NewGuid();
        using (var wrong = await SyncRawAsync(route, Sync(route with { InstanceId = otherInstance }, State(0))))
            Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);
        var old = await RouteAsync(memorySupported: false);
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Memory.GetSettingsAsync(old.ConnectorId, old.InstanceId))).Code);
        using var retired = await route.World.Developer.Client.PostAsJsonAsync(
            $"/api/v1/projects/{route.ProjectId}/receiver-memory/sync", new { }, HarnessJson.Options);
        Assert.Equal(HttpStatusCode.NotFound, retired.StatusCode);
        using var retiredDesktop = new HttpRequestMessage(HttpMethod.Post, DesktopProtocol.Path + "/rpc/memory");
        retiredDesktop.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", ServerTestFixture.DesktopToken);
        retiredDesktop.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        retiredDesktop.Headers.Add(DesktopProtocol.MemorySettingsHeader, DesktopProtocol.Version);
        retiredDesktop.Content = JsonContent.Create(new DesktopCall
        {
            Method = "ListAsync", Arguments = []
        }, options: HarnessJson.Options);
        using var rejected = await fixture.Client.SendAsync(retiredDesktop);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, await ErrorCodeAsync(rejected));
    }

    [Fact]
    public async Task Connector_principal_cannot_read_switches_and_admin_cannot_sync_them()
    {
        var route = await RouteAsync();
        var principal = await fixture.GetService<IConnectorAuthenticator>()
            .AuthenticateAsync(route.World.Developer.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
        {
            Assert.Equal(BusinessErrorCodes.Forbidden, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                Memory.GetSettingsAsync(route.ConnectorId, route.InstanceId))).Code);
        }
        Assert.Equal(BusinessErrorCodes.Forbidden, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Memory.SyncSettingsAsync(Sync(route, State(0))))).Code);
        Assert.True(DesktopProtocol.IsDesktopMethod(typeof(IReceiverMemoryService)
            .GetMethod(nameof(IReceiverMemoryService.GetSettingsAsync))!));
        Assert.True(DesktopProtocol.IsDesktopMethod(typeof(IReceiverMemoryService)
            .GetMethod(nameof(IReceiverMemoryService.UpdateSettingsAsync))!));
        Assert.False(DesktopProtocol.IsDesktopMethod(typeof(IReceiverMemoryService)
            .GetMethod(nameof(IReceiverMemoryService.SyncSettingsAsync))!));
    }

    [Fact]
    public async Task Revoked_connector_cannot_read_or_deliver_switches()
    {
        var route = await RouteAsync();
        await PrimeAsync(route);
        await Admin.RevokeAccessTokenAsync(route.World.Developer.AccessTokenId, fixture.Options());
        Assert.Equal(BusinessErrorCodes.ParticipationStale, (await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Memory.GetSettingsAsync(route.ConnectorId, route.InstanceId))).Code);
        using var rejected = await SyncRawAsync(route, Sync(route, State(0)));
        Assert.False(rejected.IsSuccessStatusCode);
    }

    private static ReceiverMemorySettingsState State(long revision, bool enabled = true,
        bool conversation = true, bool friend = true, bool global = true) => new()
    {
        Revision = revision,
        Enabled = enabled,
        Scopes = new ReceiverMemoryScopeSettings { Conversation = conversation, Friend = friend, Global = global }
    };

    private static ReceiverMemorySettingsSync Sync(Route route, ReceiverMemorySettingsState? state = null,
        ReceiverMemorySettingsReceipt? receipt = null) => new()
    {
        ReceiverInstanceId = route.InstanceId,
        State = state,
        Receipt = receipt
    };

    private async Task PrimeAsync(Route route)
    {
        var reading = Memory.GetSettingsAsync(route.ConnectorId, route.InstanceId);
        using var response = await SyncRawAsync(route, Sync(route, State(0)));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ready", (await reading).State);
    }

    private Task<HttpResponseMessage> SyncRawAsync(Route route, ReceiverMemorySettingsSync command) =>
        route.World.Developer.Client.PostAsJsonAsync(Endpoint, command, HarnessJson.Options);

    private async Task<ReceiverMemorySettingsRequest> PollRequestAsync(Route route)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            using var response = await SyncRawAsync(route, Sync(route, State(0)));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var request = json.RootElement.GetProperty("data").GetProperty("request");
            if (request.ValueKind != JsonValueKind.Null)
                return request.Deserialize<ReceiverMemorySettingsRequest>(HarnessJson.Options)!;
            await Task.Delay(10);
        }
        throw new InvalidOperationException("The fixed memory settings request was not dispatched.");
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.TryGetProperty("error", out var error) &&
               error.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    private static string LocateRepoFile(string relativePath)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException(relativePath);
    }

    private sealed record Route(World World, Guid ProjectId, Guid ConnectorId, Guid InstanceId);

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
                [ReceiverCapabilityKeys.MemorySettings] = new() { State = memorySupported ? "supported" : "unsupported",
                    Reason = memorySupported ? null : "not_implemented" }
            },
            Session = "ready", Activity = "idle", ActivitySince = now,
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
            Workspace = new ReceiverWorkspaceReport
            { Generation = 0, State = "ready", ActualPath = "/fixed-memory-workspace", HostName = "fixed-remote-machine", PathKind = "posix" }
        };
        using var response = await fixture.PostCommandRawAsync(world.Developer.Client, world.Project.ProjectId,
            CommandOperations.ReceiversReport, JsonSerializer.SerializeToElement(report, HarnessJson.Options),
            ReceiverKeys.Report(instance, 1));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return new Route(world, world.Project.ProjectId, world.Developer.Connector.ConnectorId, instance);
    }
}
