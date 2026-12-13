using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class ReceiverEndpointProfilesTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private const string Endpoint = "/api/v1/receiver-endpoint/sync";
    private const string Root = "/fixture/projects";
    private IAdminService Admin => fixture.GetService<IAdminService>();

    [Fact]
    public async Task Only_a_capable_http_client_receives_the_endpoint_profile_meta_entry()
    {
        using var legacy = JsonDocument.Parse(await fixture.Client.GetStringAsync("/api/v1/meta"));
        Assert.False(legacy.RootElement.GetProperty("data").GetProperty("entries").TryGetProperty("receiver_endpoint_profiles", out _));
        Assert.False(legacy.RootElement.GetProperty("data").GetProperty("entries").TryGetProperty("receiver_directory_verify", out _));

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta");
        request.Headers.Add(DesktopProtocol.ReceiverGroupWorkflowsHeader, "1");
        using var response = await fixture.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using var updated = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(updated.RootElement.GetProperty("data").GetProperty("entries").GetProperty("receiver_endpoint_profiles").GetBoolean());
        Assert.True(updated.RootElement.GetProperty("data").GetProperty("entries").GetProperty("receiver_directory_verify").GetBoolean());
        Assert.False(updated.RootElement.GetProperty("data").GetProperty("entries").TryGetProperty("receiver_directory_absolute", out _));
        Assert.False(updated.RootElement.GetProperty("data").GetProperty("entries").TryGetProperty("receiver_endpoint_wait", out _));

        using var directoryV2 = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta");
        directoryV2.Headers.Add(DesktopProtocol.ReceiverGroupWorkflowsHeader, "1");
        directoryV2.Headers.Add(DesktopProtocol.ReceiverDirectoryV2Header, "1");
        using var directoryResponse = await fixture.Client.SendAsync(directoryV2);
        directoryResponse.EnsureSuccessStatusCode();
        using var directoryMeta = JsonDocument.Parse(await directoryResponse.Content.ReadAsStringAsync());
        var entries = directoryMeta.RootElement.GetProperty("data").GetProperty("entries");
        Assert.True(entries.GetProperty("receiver_directory_absolute").GetBoolean());
        Assert.True(entries.GetProperty("receiver_endpoint_wait").GetBoolean());
    }

    [Fact]
    public async Task Pairing_registers_a_ready_endpoint_before_group_creation_and_fences_installation()
    {
        var (team, friend) = await CreateFriendAsync();
        var options = fixture.Options();
        var token = (await Admin.IssueReceiverPairingAsync(friend, options)).Data;
        Assert.NotNull(token.Token);
        Assert.Null((await Admin.IssueReceiverPairingAsync(friend, options)).Data.Token);

        var connector = Assert.Single((await Admin.GetTeamConnectorsAsync(team)).Connectors);
        Assert.True(connector.ReceiverPending);
        Assert.False(connector.CanInvite);
        Assert.Empty(connector.ProjectAllowlist);

        using var device = fixture.CreateClient(token.Token);
        var profile = Setup(Guid.NewGuid(), Guid.NewGuid());
        profile = profile with
        {
            Profile = profile.Profile with
            {
                BrowseRoots = [Root, .. Enumerable.Range(1, 15).Select(index => $"{Root}-{index}")]
            }
        };
        using var missingLease = await Sync(device, profile);
        Assert.Equal(HttpStatusCode.Conflict, missingLease.StatusCode);
        using var renewed = await Renew(device, profile, 1);
        Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
        Assert.False(Assert.Single((await Admin.GetTeamConnectorsAsync(team)).Connectors).CanInvite);

        using var registered = await Sync(device, profile);
        Assert.Equal(HttpStatusCode.OK, registered.StatusCode);
        var ready = Assert.Single((await Admin.GetTeamConnectorsAsync(team)).Connectors);
        Assert.Equal(connector.ConnectorId, ready.ConnectorId);
        Assert.True(ready.CanInvite);
        Assert.False(ready.ReceiverPending);
        Assert.Equal("Fixture receiver", ready.DisplayName);
        Assert.Equal(Root, ready.ReceiverDefaultWorkspace);
        Assert.Equal("posix", ready.ReceiverPathKind);
        Assert.Equal(profile.Profile.BrowseRoots, ready.ReceiverBrowseRoots);

        var copied = Setup(Guid.NewGuid(), Guid.NewGuid());
        using var rejected = await Renew(device, copied, 1);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.True(Assert.Single((await Admin.GetTeamConnectorsAsync(team)).Connectors).CanInvite);

        var offset = fixture.Clock.Offset;
        try
        {
            fixture.Clock.Offset += TimeSpan.FromMinutes(2);
            Assert.False(Assert.Single((await Admin.GetTeamConnectorsAsync(team)).Connectors).CanInvite);
            using var expiredLeaseRejection = await Renew(device, copied, 2);
            Assert.Equal(HttpStatusCode.Conflict, expiredLeaseRejection.StatusCode);
        }
        finally
        {
            fixture.Clock.Offset = offset;
        }
    }

    [Fact]
    public async Task Unchanged_endpoint_polls_do_not_wait_for_the_tenants_writer()
    {
        var (_, friend) = await CreateFriendAsync();
        using var device = fixture.CreateClient((await Admin.IssueReceiverPairingAsync(friend, fixture.Options())).Data.Token!);
        var profile = Setup(Guid.NewGuid(), Guid.NewGuid());
        using var renewed = await Renew(device, profile, 1);
        renewed.EnsureSuccessStatusCode();
        using var registered = await Sync(device, profile);
        registered.EnsureSuccessStatusCode();

        await using var writer = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None);
        using var unchanged = await Sync(device, profile).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.OK, unchanged.StatusCode);
    }

    [Fact]
    public async Task Directory_preview_reaches_only_the_selected_ready_endpoint_and_only_its_advertised_roots()
    {
        var (team, friend) = await CreateFriendAsync();
        using var selected = fixture.CreateClient((await Admin.IssueReceiverPairingAsync(friend, fixture.Options())).Data.Token!);
        using var other = fixture.CreateClient((await Admin.IssueReceiverPairingAsync(friend, fixture.Options())).Data.Token!);
        var current = Setup(Guid.NewGuid(), Guid.NewGuid());
        var second = Setup(Guid.NewGuid(), Guid.NewGuid()) with { Profile = current.Profile with { DisplayName = "Other receiver" } };
        using var renewCurrent = await Renew(selected, current, 1);
        using var renewOther = await Renew(other, second, 1);
        using var registerCurrent = await Sync(selected, current);
        using var registerOther = await Sync(other, second);
        Assert.Equal(HttpStatusCode.OK, registerCurrent.StatusCode);
        Assert.Equal(HttpStatusCode.OK, registerOther.StatusCode);
        var connector = (await Admin.GetTeamConnectorsAsync(team)).Connectors.Single(item => item.DisplayName == "Fixture receiver");

        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.BrowseReceiverDirectoriesAsync(connector.ConnectorId, new() { Root = "/outside" }));
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
            Admin.BrowseReceiverDirectoriesAsync(connector.ConnectorId, new() { Root = Root, RelativePath = "../outside" }));

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var browse = Admin.BrowseReceiverDirectoriesAsync(connector.ConnectorId, new() { Root = Root, RelativePath = "parent" }, deadline.Token);
        var request = await WaitForDirectoryRequest(selected, current, deadline.Token);
        Assert.Equal("parent", request.RelativePath);
        Assert.Null((await ReadSync(other, second with
        {
            Receipt = new ReceiverDirectoryReceipt { RequestId = request.RequestId, State = "ready" }
        })).Request);
        Assert.False(browse.IsCompleted);

        using var confirmed = await Sync(selected, current with
        {
            Receipt = new ReceiverDirectoryReceipt
            {
                RequestId = request.RequestId,
                State = "ready",
                Entries = [new ReceiverDirectoryEntry { Name = "子目录", RelativePath = "parent/子目录" }]
            }
        });
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        var result = await browse;
        Assert.Equal("ready", result.State);
        Assert.Equal("parent/子目录", Assert.Single(result.Entries).RelativePath);
    }

    [Fact]
    public async Task Absolute_browse_wakes_a_waiting_receiver_without_a_poll_cycle()
    {
        var (team, friend) = await CreateFriendAsync();
        using var client = fixture.CreateClient((await Admin.IssueReceiverPairingAsync(friend, fixture.Options())).Data.Token!);
        var setup = Setup(Guid.NewGuid(), Guid.NewGuid());
        using var renewed = await Renew(client, setup, 1);
        using var original = await Sync(client, setup);
        Assert.Equal(HttpStatusCode.OK, original.StatusCode);
        var connector = Assert.Single((await Admin.GetTeamConnectorsAsync(team)).Connectors);
        var query = new ReceiverDirectoryQuery { Root = "", AbsolutePath = "/elsewhere" };
        Assert.Equal("browse_unsupported", (await Admin.BrowseReceiverDirectoriesAsync(connector.ConnectorId, query)).ErrorCode);

        var modern = setup with { Profile = setup.Profile with { SupportsAbsoluteBrowse = true } };
        using var registered = await Sync(client, modern);
        Assert.Equal(HttpStatusCode.OK, registered.StatusCode);
        Assert.Equal("private_directory", (await Admin.BrowseReceiverDirectoriesAsync(
            connector.ConnectorId, query with { AbsolutePath = "/elsewhere/.harness/token" })).ErrorCode);
        Assert.Equal("invalid_path", (await Admin.BrowseReceiverDirectoriesAsync(
            connector.ConnectorId, query with { AbsolutePath = "//?/C:/elsewhere" })).ErrorCode);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var receive = ReadSync(client, modern with { WaitMs = 5000 });
        await Task.Delay(100, deadline.Token);
        Assert.False(receive.IsCompleted);

        var browse = Admin.BrowseReceiverDirectoriesAsync(connector.ConnectorId, query, deadline.Token);
        var request = Assert.IsType<ReceiverDirectoryRequest>((await receive.WaitAsync(TimeSpan.FromSeconds(2))).Request);
        Assert.Equal("/elsewhere", request.AbsolutePath);
        Assert.Equal("", request.Root);
        Assert.Equal("", request.RelativePath);

        const string posixName = "项目:a\\b";
        using var receipt = await Sync(client, modern with
        {
            WaitMs = 5000,
            Receipt = new ReceiverDirectoryReceipt
            {
                RequestId = request.RequestId,
                State = "ready",
                CanonicalPath = "/canonical/elsewhere",
                Entries = [new ReceiverDirectoryEntry { Name = posixName, RelativePath = posixName }]
            }
        }).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(HttpStatusCode.OK, receipt.StatusCode);
        var result = await browse;
        Assert.Equal("ready", result.State);
        Assert.Equal("/canonical/elsewhere", result.CanonicalPath);
        Assert.Equal(posixName, Assert.Single(result.Entries).RelativePath);
        Assert.Equal(new[] { Root }, Assert.Single((await Admin.GetTeamConnectorsAsync(team)).Connectors).ReceiverBrowseRoots);

        var invalid = Admin.BrowseReceiverDirectoriesAsync(connector.ConnectorId, query, deadline.Token);
        var invalidRequest = await WaitForDirectoryRequest(client, modern, deadline.Token);
        using var invalidReceipt = await Sync(client, modern with
        {
            Receipt = new ReceiverDirectoryReceipt
            {
                RequestId = invalidRequest.RequestId, State = "ready", CanonicalPath = "/canonical/.harness",
                Entries = []
            }
        });
        Assert.Equal("invalid_receipt", (await invalid).ErrorCode);
    }

    [Fact]
    public async Task Directory_verify_checks_outside_roots_without_mutating_roots_and_handles_legacy_and_root_changed()
    {
        var (team, friend) = await CreateFriendAsync();
        using var modernClient = fixture.CreateClient((await Admin.IssueReceiverPairingAsync(friend, fixture.Options())).Data.Token!);
        using var legacyClient = fixture.CreateClient((await Admin.IssueReceiverPairingAsync(friend, fixture.Options())).Data.Token!);

        var modern = Setup(Guid.NewGuid(), Guid.NewGuid()) with
        {
            Profile = new ReceiverEndpointProfile
            {
                DisplayName = "Modern receiver",
                PathKind = "posix",
                DefaultWorkspace = Root,
                BrowseRoots = [Root],
                SupportsDirectoryVerify = true
            }
        };
        var legacy = Setup(Guid.NewGuid(), Guid.NewGuid()) with
        {
            Profile = new ReceiverEndpointProfile
            {
                DisplayName = "Legacy receiver",
                PathKind = "posix",
                DefaultWorkspace = Root,
                BrowseRoots = [Root],
                SupportsDirectoryVerify = false
            }
        };

        using var renewModern = await Renew(modernClient, modern, 1);
        using var renewLegacy = await Renew(legacyClient, legacy, 1);
        Assert.Equal(HttpStatusCode.OK, (await Sync(modernClient, modern)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Sync(legacyClient, legacy)).StatusCode);

        var connectors = (await Admin.GetTeamConnectorsAsync(team)).Connectors;
        var modernConnector = connectors.Single(item => item.DisplayName == "Modern receiver");
        var legacyConnector = connectors.Single(item => item.DisplayName == "Legacy receiver");

        // Local syntax / .harness / relative path checks fail immediately without dispatching.
        var relative = await Admin.VerifyReceiverDirectoryAsync(modernConnector.ConnectorId, new() { Path = "relative/path" });
        Assert.Equal("failed", relative.State);
        Assert.Equal("invalid_path", relative.ErrorCode);
        var privateDir = await Admin.VerifyReceiverDirectoryAsync(modernConnector.ConnectorId, new() { Path = "/outside/.harness" });
        Assert.Equal("failed", privateDir.State);
        Assert.Equal("private_directory", privateDir.ErrorCode);

        // Legacy receiver immediately returns unsupported without waiting for timeout.
        var legacyResult = await Admin.VerifyReceiverDirectoryAsync(legacyConnector.ConnectorId, new() { Path = "/outside/work" });
        Assert.Equal("failed", legacyResult.State);
        Assert.Equal("unsupported", legacyResult.ErrorCode);

        // Root mismatch before dispatch returns root_changed with fresh browse_roots.
        var staleRoots = await Admin.VerifyReceiverDirectoryAsync(modernConnector.ConnectorId, new()
        {
            Path = "/outside/work",
            ExpectedBrowseRoots = ["/other/root"]
        });
        Assert.Equal("failed", staleRoots.State);
        Assert.Equal("root_changed", staleRoots.ErrorCode);
        Assert.Equal([Root], staleRoots.BrowseRoots);

        // Capable receiver verifies an out-of-root directory; Hub recomputes InBrowseRoots=false server-side and never adds it to BrowseRoots.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var verify = Admin.VerifyReceiverDirectoryAsync(modernConnector.ConnectorId, new()
        {
            Path = "/outside/work",
            ExpectedBrowseRoots = [Root]
        }, deadline.Token);
        var verifyRequest = await WaitForVerifyRequest(modernClient, modern, deadline.Token);
        Assert.Equal("/outside/work", verifyRequest.Path);

        using var confirmed = await Sync(modernClient, modern with
        {
            VerifyReceipt = new ReceiverDirectoryVerifyReceipt
            {
                RequestId = verifyRequest.RequestId,
                State = "ready",
                CanonicalPath = "/outside/work",
                PathKind = "posix",
                // Even if receipt claims true, Hub recomputes against published BrowseRoots.
                InBrowseRoots = true
            }
        });
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        var verified = await verify;
        Assert.Equal("ready", verified.State);
        Assert.Equal("/outside/work", verified.CanonicalPath);
        Assert.False(verified.InBrowseRoots);
        Assert.Equal(modern.ReceiverInstanceId, verified.ReceiverInstanceId);
        Assert.Equal([Root], verified.BrowseRoots);
        var afterConnector = (await Admin.GetTeamConnectorsAsync(team)).Connectors.Single(item => item.ConnectorId == modernConnector.ConnectorId);
        Assert.Equal([Root], afterConnector.ReceiverBrowseRoots);

        // ExpectedReceiverInstanceId mismatch immediately returns instance_changed.
        var instanceMismatch = await Admin.VerifyReceiverDirectoryAsync(modernConnector.ConnectorId, new()
        {
            Path = "/outside/work",
            ExpectedBrowseRoots = [Root],
            ExpectedReceiverInstanceId = Guid.NewGuid()
        });
        Assert.Equal("failed", instanceMismatch.State);
        Assert.Equal("instance_changed", instanceMismatch.ErrorCode);
        Assert.Equal(modern.ReceiverInstanceId, instanceMismatch.ReceiverInstanceId);

        // POSIX backslash in directory name is preserved verbatim and never equated to '/'.
        var backslashVerify = Admin.VerifyReceiverDirectoryAsync(modernConnector.ConnectorId, new()
        {
            Path = Root + @"\sibling",
            ExpectedBrowseRoots = [Root]
        }, deadline.Token);
        var backslashReq = await WaitForVerifyRequest(modernClient, modern, deadline.Token);
        using var backslashReply = await Sync(modernClient, modern with
        {
            VerifyReceipt = new ReceiverDirectoryVerifyReceipt
            {
                RequestId = backslashReq.RequestId,
                State = "ready",
                CanonicalPath = Root + @"\sibling",
                PathKind = "posix",
                InBrowseRoots = false
            }
        });
        Assert.Equal(HttpStatusCode.OK, backslashReply.StatusCode);
        var backslashResult = await backslashVerify;
        Assert.Equal("ready", backslashResult.State);
        Assert.False(backslashResult.InBrowseRoots);

        // Distinct receiver failure codes (not_found vs permission_denied) are preserved faithfully.
        var missingVerify = Admin.VerifyReceiverDirectoryAsync(modernConnector.ConnectorId, new() { Path = "/outside/missing" }, deadline.Token);
        var missingRequest = await WaitForVerifyRequest(modernClient, modern, deadline.Token);
        using var missingReply = await Sync(modernClient, modern with
        {
            VerifyReceipt = new ReceiverDirectoryVerifyReceipt
            {
                RequestId = missingRequest.RequestId,
                State = "failed",
                ErrorCode = "not_found"
            }
        });
        Assert.Equal(HttpStatusCode.OK, missingReply.StatusCode);
        var missingResult = await missingVerify;
        Assert.Equal("failed", missingResult.State);
        Assert.Equal("not_found", missingResult.ErrorCode);
    }

    [Fact]
    public async Task Windows_browse_matches_published_root_with_or_without_trailing_separator()
    {
        var (team, friend) = await CreateFriendAsync();
        using var winClient = fixture.CreateClient((await Admin.IssueReceiverPairingAsync(friend, fixture.Options())).Data.Token!);
        const string winRoot = @"D:\Work";
        var profile = Setup(Guid.NewGuid(), Guid.NewGuid()) with
        {
            Profile = new ReceiverEndpointProfile
            {
                DisplayName = "Windows receiver",
                PathKind = "windows",
                DefaultWorkspace = winRoot,
                BrowseRoots = [winRoot]
            }
        };
        using var renewed = await Renew(winClient, profile, 1);
        Assert.Equal(HttpStatusCode.OK, (await Sync(winClient, profile)).StatusCode);
        var connector = Assert.Single((await Admin.GetTeamConnectorsAsync(team)).Connectors);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var browse = Admin.BrowseReceiverDirectoriesAsync(connector.ConnectorId, new() { Root = @"d:\work\", RelativePath = "" }, deadline.Token);
        var req = await WaitForDirectoryRequest(winClient, profile, deadline.Token);
        Assert.Equal(winRoot, req.Root);
        using var reply = await Sync(winClient, profile with
        {
            Receipt = new ReceiverDirectoryReceipt { RequestId = req.RequestId, State = "ready", Entries = [] }
        });
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        Assert.Equal("ready", (await browse).State);
    }

    private async Task<(Guid TeamId, Guid FriendId)> CreateFriendAsync()
    {
        var team = (await Admin.CreateTeamAsync(new CreateTeamCommand { Name = "Receiver pairing fixture" }, fixture.Options())).Data.TeamId;
        await fixture.EnsureRoleAsync(team, "developer");
        var friend = (await Admin.CreateAgentAsync(team, new CreateAgentCommand
        {
            Name = "Pairing friend", Role = "developer", Responsibilities = "Fixture"
        }, fixture.Options())).Data.AgentId;
        return (team, friend);
    }

    private static ReceiverEndpointSync Setup(Guid installation, Guid instance) => new()
    {
        InstallationId = installation, ReceiverInstanceId = instance,
        Profile = new ReceiverEndpointProfile { DisplayName = "Fixture receiver", PathKind = "posix", DefaultWorkspace = Root, BrowseRoots = [Root] }
    };

    private Task<HttpResponseMessage> Renew(HttpClient client, ReceiverEndpointSync profile, long seq) => fixture.PostCommandRawAsync(
        client, Guid.Empty, CommandOperations.ReceiversRenew, JsonSerializer.SerializeToElement(new ReceiverRenewCommand
        {
            InstallationId = profile.InstallationId, ReceiverInstanceId = profile.ReceiverInstanceId,
            InstanceStartedAt = fixture.Clock.UtcNow, Seq = seq, TtlSeconds = 90
        }, HarnessJson.Options), ReceiverKeys.Renew(profile.ReceiverInstanceId, seq));

    private static Task<HttpResponseMessage> Sync(HttpClient client, ReceiverEndpointSync profile) =>
        client.PostAsJsonAsync(Endpoint, profile, HarnessJson.Options);

    private static async Task<ReceiverEndpointSyncResult> ReadSync(HttpClient client, ReceiverEndpointSync profile)
    {
        using var response = await Sync(client, profile);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("data").Deserialize<ReceiverEndpointSyncResult>(HarnessJson.Options)!;
    }

    private static async Task<ReceiverDirectoryRequest> WaitForDirectoryRequest(HttpClient client, ReceiverEndpointSync profile,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if ((await ReadSync(client, profile)).Request is { } request) return request;
            await Task.Delay(25, cancellationToken);
        }
        throw new TimeoutException("No directory request reached the fixture receiver.");
    }

    private static async Task<ReceiverDirectoryVerifyRequest> WaitForVerifyRequest(HttpClient client, ReceiverEndpointSync profile,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if ((await ReadSync(client, profile)).VerifyRequest is { } request) return request;
            await Task.Delay(25, cancellationToken);
        }
        throw new TimeoutException("No directory verify request reached the fixture receiver.");
    }
}
