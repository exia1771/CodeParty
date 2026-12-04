using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class SharedMcpTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private const string Endpoint = "/api/v1/receiver-extensions/sync";
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Shared_mcp_write_paths_are_retired_and_historical_rows_remain_readable_only()
    {
        var team = (await Admin.CreateTeamAsync(new CreateTeamCommand { Name = "Fixed shared MCP team" }, fixture.Options())).Data;
        var create = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.CreateSharedMcpAsync(team.TeamId, Create(), fixture.Options()));
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, create.Code);
        Assert.Empty((await Admin.GetSharedMcpsAsync(team.TeamId)).Entries);

        // Seed a historical shared_mcps row directly to prove read-only compatibility without mutating or deleting stored rows.
        var historical = await SeedHistoricalSharedMcpAsync(team.TeamId, "Historical shared MCP", Http("https://example.invalid/historical"));
        var listed = Assert.Single((await Admin.GetSharedMcpsAsync(team.TeamId)).Entries);
        Assert.Equal(historical.Id, listed.McpId);
        Assert.Equal(1, listed.Version);
        Assert.Equal($"shared-mcp-{historical.Id:N}-v1", listed.ExtensionId);
        Assert.Equal("https://example.invalid/historical", listed.Mcp.Url);

        var update = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.UpdateSharedMcpAsync(historical.Id,
            new UpdateSharedMcpCommand { ExpectedVersion = 1, DisplayName = "Changed", Mcp = Http("https://example.invalid/changed") }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, update.Code);

        var toggle = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.SetSharedMcpEnabledAsync(historical.Id,
            new SetSharedMcpEnabledCommand { ExpectedVersion = 1, Enabled = false }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, toggle.Code);

        var delete = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.DeleteSharedMcpAsync(historical.Id,
            new DeleteSharedMcpCommand { ExpectedVersion = 1 }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, delete.Code);

        // Historical row remains intact and readable.
        var stillThere = Assert.Single((await Admin.GetSharedMcpsAsync(team.TeamId)).Entries);
        Assert.Equal(historical.Id, stillThere.McpId);
        Assert.Equal(1, stillThere.Version);
        Assert.True(stillThere.IsEnabled);
    }

    [Fact]
    public async Task Receiver_sync_does_not_distribute_historical_shared_definitions_and_advertises_capability_false()
    {
        var route = await RouteAsync();
        await SeedHistoricalSharedMcpAsync(route.TeamId, "Historical team MCP");
        var other = await RouteAsync(route.World, route.World.Lead);
        var outside = await RouteAsync();
        await SeedHistoricalSharedMcpAsync(outside.TeamId, "Foreign historical MCP");
        var catalog = Catalog();

        using (var legacy = await SyncAsync(route, catalog))
        {
            Assert.True(legacy.IsSuccessStatusCode);
            using var json = JsonDocument.Parse(await legacy.Content.ReadAsStringAsync());
            Assert.False(json.RootElement.GetProperty("data").TryGetProperty("shared_mcp", out _));
        }

        Assert.Null((await AcceptSyncAsync(route, catalog, false)).SharedMcp);
        var first = await AcceptSyncAsync(route, catalog, true);
        var second = await AcceptSyncAsync(other, catalog, true);
        var outsideSync = await AcceptSyncAsync(outside, catalog, true);
        Assert.NotNull(first.SharedMcp);
        Assert.Empty(first.SharedMcp);
        Assert.NotNull(second.SharedMcp);
        Assert.Empty(second.SharedMcp);
        Assert.NotNull(outsideSync.SharedMcp);
        Assert.Empty(outsideSync.SharedMcp);
        Assert.Null((await Admin.GetReceiverExtensionsAsync(route.ConnectorId)).SharedMcp);

        var entries = fixture.GetService<IMetaQuery>().GetMeta().Entries;
        Assert.True(entries.ReceiverExtensions);
        Assert.False(entries.ReceiverSharedMcp);
    }

    [Fact]
    public async Task Connector_cannot_invoke_shared_administration()
    {
        var route = await RouteAsync();
        var existing = await SeedHistoricalSharedMcpAsync(route.TeamId, "Historical admin guard");
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(route.Member.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
        {
            foreach (var action in new Func<Task>[] {
                async () => { _ = await Admin.GetSharedMcpsAsync(route.TeamId); },
                async () => { _ = await Admin.CreateSharedMcpAsync(route.TeamId, Create(), fixture.Options()); },
                async () => { _ = await Admin.UpdateSharedMcpAsync(existing.Id, new UpdateSharedMcpCommand { ExpectedVersion = existing.Version, DisplayName = existing.DisplayName, Mcp = Http() }, fixture.Options()); },
                async () => { _ = await Admin.SetSharedMcpEnabledAsync(existing.Id, new SetSharedMcpEnabledCommand { ExpectedVersion = existing.Version, Enabled = false }, fixture.Options()); },
                async () => { _ = await Admin.DeleteSharedMcpAsync(existing.Id, new DeleteSharedMcpCommand { ExpectedVersion = existing.Version }, fixture.Options()); }
            })
            {
                var denied = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(action);
                Assert.Equal(BusinessErrorCodes.Forbidden, denied.Code);
            }
        }
        Assert.Single((await Admin.GetSharedMcpsAsync(route.TeamId)).Entries);
    }

    [Fact]
    public async Task Reserved_shared_ids_reject_foreign_unknown_future_and_noncanonical_advertisements()
    {
        var route = await RouteAsync();
        var current = await SeedHistoricalSharedMcpAsync(route.TeamId, "Historical current");
        var currentView = Assert.Single((await Admin.GetSharedMcpsAsync(route.TeamId)).Entries);
        var other = await RouteAsync();
        await SeedHistoricalSharedMcpAsync(other.TeamId, "Historical foreign");
        var foreignView = Assert.Single((await Admin.GetSharedMcpsAsync(other.TeamId)).Entries);

        foreach (var option in new[] {
            Entry(foreignView),
            Entry(currentView) with { ExtensionId = $"shared-mcp-{Guid.NewGuid():N}-v1" },
            Entry(currentView) with { ExtensionId = $"shared-mcp-{current.Id:N}-v2" },
            Entry(currentView) with { ExtensionId = $"shared-mcp-{current.Id:N}-v01" },
            Entry(currentView) with { ExtensionId = currentView.ExtensionId.ToUpperInvariant() },
            Entry(currentView) with { Kind = "skill" }
        })
        {
            using var rejected = await SyncAsync(route, Catalog(option), true);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        }
        await AcceptSyncAsync(route, Catalog(Entry(currentView)), true);
    }

    [Fact]
    public async Task Persisted_foreign_catalog_cannot_bypass_request_or_ready_checks()
    {
        var route = await RouteAsync();
        var other = await RouteAsync();
        await SeedHistoricalSharedMcpAsync(other.TeamId, "Foreign shared MCP");
        var foreign = Assert.Single((await Admin.GetSharedMcpsAsync(other.TeamId)).Entries);
        var catalog = Catalog(Entry(foreign));
        // Simulate a pre-feature or externally restored catalog containing the reserved prefix.
        await AcceptSyncAsync(route, Catalog());
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var row = write.Query<ReceiverExtensionCatalogState>().Single(item => item.ConnectorId == route.ConnectorId);
            row.Observe(route.InstallationId, route.InstanceId, route.Member.AccessTokenId, catalog.Version, JsonSerializer.Serialize(catalog, HarnessJson.Options), false, fixture.Clock.UtcNow);
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        var request = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, catalog, [foreign.ExtensionId]), fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, request.Code);
        // An unconfigured non-empty receipt is rejected independently of directory publishing.
        using var forged = await ReportAsync(route, Ready() with { Extensions = new ReceiverExtensionReport { CatalogVersion = catalog.Version, ExtensionIds = [foreign.ExtensionId], State = "applied" } });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, forged.StatusCode);
    }

    [Fact]
    public async Task Legacy_selection_without_digest_snapshot_keeps_whole_catalog_semantics()
    {
        var route = await RouteAsync();
        var first = LocalMcp("local-mcp-one", "Local One", 'a');
        var catalog = Catalog(first);
        await AcceptSyncAsync(route, catalog);
        var selected = (await Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, catalog, [first.ExtensionId]), fixture.Options())).Data;
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var member = write.Query<ProjectMember>().Single(item => item.MembershipId == route.MembershipId);
            member.SelectExtensions(JsonSerializer.Serialize(selected.Extensions! with { DefinitionVersions = null }, HarnessJson.Options));
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        await AcceptReportAsync(route, Ready(selected, Report(selected.Extensions!)));
        var second = LocalMcp("local-mcp-two", "Local Two", 'b');
        await AcceptSyncAsync(route, Catalog(first, second));
        using var stale = await ReportAsync(route, Ready(selected, Report(selected.Extensions!)));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, stale.StatusCode);
    }

    [Fact]
    public async Task Empty_default_and_explicit_empty_receipts_survive_unrelated_catalog_updates()
    {
        var route = await RouteAsync();
        var empty = Catalog();
        await AcceptSyncAsync(route, empty);
        var defaults = Ready() with { Extensions = new ReceiverExtensionReport { CatalogVersion = empty.Version, ExtensionIds = [], State = "applied" } };
        await AcceptReportAsync(route, defaults);
        var first = LocalMcp("local-mcp-one", "Local One", 'a');
        var withOne = Catalog(first);
        await AcceptSyncAsync(route, withOne);
        await AcceptReportAsync(route, defaults);
        var explicitEmpty = (await Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, withOne, []), fixture.Options())).Data;
        Assert.Empty(explicitEmpty.Extensions!.DefinitionVersions!);
        await AcceptReportAsync(route, Ready(explicitEmpty, Report(explicitEmpty.Extensions!)));
        await AcceptSyncAsync(route, Catalog());
        await AcceptReportAsync(route, Ready(explicitEmpty, Report(explicitEmpty.Extensions!)));
    }

    [Fact]
    public void Nullable_opt_in_and_strict_json_preserve_legacy_wire_format()
    {
        var legacy = JsonSerializer.Serialize(new ReceiverExtensionsSync { ReceiverInstanceId = Guid.NewGuid(), Catalog = Catalog() }, HarnessJson.Options);
        Assert.DoesNotContain("include_shared_mcp", legacy);
        var selection = JsonSerializer.Serialize(new ReceiverExtensionSelection { CatalogVersion = new string('a', 64), ExtensionIds = [] }, HarnessJson.Options);
        Assert.DoesNotContain("definition_versions", selection);
        foreach (var json in new[] {
            "{\"transport\":\"stdio\",\"env\":{\"UPPER_ENV\":\"FIXED_A\",\"UPPER_ENV\":\"FIXED_B\"}}",
            "{\"transport\":\"http\",\"url\":\"https://example.invalid/mcp\",\"headers_env\":{\"X-Fixed-Header\":\"FIXED_A\",\"X-Fixed-Header\":\"FIXED_B\"}}",
            "{\"transport\":\"stdio\",\"env\":{\"UPPER_ENV\":null}}",
            "{\"transport\":\"stdio\",\"env\":null}",
            "{\"transport\":\"http\",\"url\":\"https://example.invalid/mcp\",\"headers_env\":null}"
        }) Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<McpConfiguration>(json, HarnessJson.Options));
        var duplicateSnapshot = "{\"catalog_version\":\"" + new string('a', 64) + "\",\"extension_ids\":[\"MCP.One\"],\"definition_versions\":{\"MCP.One\":\"" +
            new string('a', 64) + "\",\"MCP.One\":\"" + new string('b', 64) + "\"}}";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ReceiverExtensionSelection>(duplicateSnapshot, HarnessJson.Options));
    }

    [Fact]
    public async Task Changed_receiver_binding_digest_invalidates_only_the_selected_definition()
    {
        var route = await RouteAsync();
        var option = LocalMcp("local-mcp-one", "Local One", 'a');
        var original = Catalog(option);
        await AcceptSyncAsync(route, original);
        var selected = (await Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, original, [option.ExtensionId]), fixture.Options())).Data;
        await AcceptReportAsync(route, Ready(selected, Report(selected.Extensions!)));
        await AcceptSyncAsync(route, Catalog(option with { DefinitionVersion = new string('b', 64) }));
        using (var changed = await ReportAsync(route, Ready(selected, Report(selected.Extensions!))))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, changed.StatusCode);
        await AcceptReportAsync(route, Failed(selected, "catalog_changed"));
    }

    [Fact]
    public async Task Receiver_extension_sync_requires_the_current_live_authenticated_receiver()
    {
        var route = await RouteAsync();
        var command = new ReceiverExtensionsSync { ReceiverInstanceId = route.InstanceId, Catalog = Catalog(), IncludeSharedMcp = true };
        using (var anonymous = await fixture.Client.PostAsync(Endpoint, new StringContent(JsonSerializer.Serialize(command, HarnessJson.Options), Encoding.UTF8, "application/json")))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        fixture.Clock.Offset = TimeSpan.FromMinutes(5);
        try
        {
            using var expired = await SyncAsync(route, Catalog(), true);
            Assert.Equal(HttpStatusCode.Conflict, expired.StatusCode);
            Assert.DoesNotContain("shared_mcp", await expired.Content.ReadAsStringAsync());
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
        await Admin.RevokeAccessTokenAsync(route.Member.AccessTokenId, fixture.Options());
        using var revoked = await SyncAsync(route, Catalog(), true);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Selected_edit_or_delete_preserves_only_the_previously_accepted_active_turn_heartbeat(bool delete)
    {
        var route = await RouteAsync();
        var option = LocalMcp("local-mcp-active", "Local Active MCP", 'a');
        var original = Catalog(option);
        await AcceptSyncAsync(route, original);
        var requested = (await Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, original, [option.ExtensionId]), fixture.Options())).Data;
        var oldReady = Ready(requested, Report(requested.Extensions!));
        await AcceptReportAsync(route, oldReady);
        var active = await NewActiveTurnAsync(route);
        using (var accepted = await ReportAsync(route, oldReady, active)) Assert.True(accepted.IsSuccessStatusCode, await accepted.Content.ReadAsStringAsync());
        if (delete)
        {
            await AcceptSyncAsync(route, Catalog(), true);
        }
        else
        {
            await AcceptSyncAsync(route, Catalog(option with { DefinitionVersion = new string('c', 64) }), true);
        }
        for (var count = 0; count < 2; count++)
        {
            using var heartbeat = await ReportAsync(route, oldReady, active);
            Assert.True(heartbeat.IsSuccessStatusCode, await heartbeat.Content.ReadAsStringAsync());
        }
        foreach (var altered in new[] { active with { ExecutionId = Guid.NewGuid() }, active with { StartedAt = active.StartedAt.AddSeconds(1) },
            active with { ActionId = (await NewActiveTurnAsync(route)).ActionId } })
        {
            using var rejected = await ReportAsync(route, oldReady, altered);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        }
        using (var newInstance = await ReportAsync(route, oldReady, active, Guid.NewGuid())) Assert.Equal(HttpStatusCode.UnprocessableEntity, newInstance.StatusCode);
        using (var changedDirectory = await ReportAsync(route, oldReady with { ActualPath = "D:\\different-fixed-scope" }, active)) Assert.Equal(HttpStatusCode.UnprocessableEntity, changedDirectory.StatusCode);
        using (var newIdleReady = await ReportAsync(route, oldReady)) Assert.Equal(HttpStatusCode.UnprocessableEntity, newIdleReady.StatusCode);
        var stop = (await Admin.RequestReceiverTurnStopAsync(route.ProjectId, new RequestReceiverTurnStopCommand
        { MembershipId = route.MembershipId, ExpectedConnectorId = route.ConnectorId, ExpectedReceiverInstanceId = route.InstanceId,
            ExpectedGeneration = requested.Generation, ExpectedExecutionId = active.ExecutionId, ExpectedActionId = active.ActionId }, fixture.Options())).Data;
        var stopped = new ReceiverTurnControlSyncCommand { MembershipId = route.MembershipId, ReceiverInstanceId = route.InstanceId, Generation = requested.Generation,
            Receipt = new ReceiverTurnStopReceipt { RequestId = stop.RequestId, ExecutionId = active.ExecutionId, ActionId = active.ActionId, State = "interrupted" } };
        using (var terminal = await route.Member.Client.PostAsync($"/api/v1/projects/{route.ProjectId}/receiver-turn-controls/sync",
            new StringContent(JsonSerializer.Serialize(stopped, HarnessJson.Options), Encoding.UTF8, "application/json")))
            Assert.True(terminal.IsSuccessStatusCode, await terminal.Content.ReadAsStringAsync());
        using (var afterStop = await ReportAsync(route, oldReady, active)) Assert.Equal(HttpStatusCode.UnprocessableEntity, afterStop.StatusCode);
        await AcceptReportAsync(route, Failed(requested, "catalog_changed"));
        using (var afterFailure = await ReportAsync(route, oldReady, active)) Assert.Equal(HttpStatusCode.UnprocessableEntity, afterFailure.StatusCode);
        var next = (await Admin.RequestReceiverSessionAsync(route.ProjectId, new RequestReceiverSessionCommand { MembershipId = route.MembershipId }, fixture.Options())).Data;
        using (var oldGeneration = await ReportAsync(route, oldReady, active)) Assert.Equal(HttpStatusCode.Conflict, oldGeneration.StatusCode);
        using (var newGenerationWithOldSnapshot = await ReportAsync(route, Ready(next, Report(next.Extensions!)), active))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, newGenerationWithOldSnapshot.StatusCode);
    }

    [Fact]
    public async Task Failed_managed_generation_cannot_revive_even_if_the_selected_definition_returns()
    {
        var route = await RouteAsync();
        var option = LocalMcp("local-mcp-revive", "Local Revive MCP", 'a');
        var original = Catalog(option);
        await AcceptSyncAsync(route, original);
        var selected = (await Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, original, [option.ExtensionId]), fixture.Options())).Data;
        await AcceptReportAsync(route, Ready(selected, Report(selected.Extensions!)));
        await AcceptSyncAsync(route, Catalog(option with { DefinitionVersion = new string('b', 64) }));
        await AcceptReportAsync(route, Failed(selected, "catalog_changed"));
        await AcceptSyncAsync(route, original);
        using var resurrected = await ReportAsync(route, Ready(selected, Report(selected.Extensions!)));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, resurrected.StatusCode);
        Assert.Equal("failed", (await WorkspaceAsync(route)).State);
    }

    private sealed class Route(World world, Member member, Guid membershipId)
    {
        public World World { get; } = world;
        public Member Member { get; } = member;
        public Guid TeamId => World.Team.TeamId;
        public Guid ProjectId => World.Project.ProjectId;
        public Guid ConnectorId => Member.Connector.ConnectorId;
        public Guid MembershipId { get; } = membershipId;
        public Guid InstallationId { get; } = Guid.NewGuid();
        public Guid InstanceId { get; } = Guid.NewGuid();
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        public long Seq { get; set; }
    }

    private async Task<SharedMcp> SeedHistoricalSharedMcpAsync(Guid teamId, string displayName, McpConfiguration? configuration = null, bool enabled = true)
    {
        var configJson = JsonSerializer.Serialize(configuration ?? Http(), HarnessJson.Options);
        var row = SharedMcp.Create(Guid.NewGuid(), teamId, displayName, "Historical description", configJson, fixture.Clock.UtcNow, enabled);
        await using var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None);
        write.Add(row);
        await write.SaveChangesAsync(CancellationToken.None);
        await write.CommitAsync(CancellationToken.None);
        return row;
    }

    private async Task<Route> RouteAsync(World? existing = null, Member? selected = null)
    {
        var world = existing ?? await fixture.CreateWorldAsync(includeReviewer: false);
        var peer = selected ?? world.Developer;
        var result = (await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        { Members = [new() { AgentId = peer.Agent.AgentId, ConnectorId = peer.Connector.ConnectorId }] }, fixture.Options())).Data;
        var route = new Route(world, peer, result.Members.Single(item => item.AgentId == peer.Agent.AgentId).MembershipId);
        await AcceptReportAsync(route, Ready());
        return route;
    }

    private async Task<ReceiverWorkspaceView> WorkspaceAsync(Route route) =>
        (await Queries.GetMembersAsync(route.ProjectId)).Members.Single(member => member.MembershipId == route.MembershipId).Workspace!;

    private Task<HttpResponseMessage> SyncAsync(Route route, ReceiverExtensionCatalog catalog, bool? include = null) =>
        route.Member.Client.PostAsync(Endpoint, new StringContent(JsonSerializer.Serialize(new ReceiverExtensionsSync
        { ReceiverInstanceId = route.InstanceId, Catalog = catalog, IncludeSharedMcp = include }, HarnessJson.Options), Encoding.UTF8, "application/json"));

    private async Task<ReceiverExtensionsView> AcceptSyncAsync(Route route, ReceiverExtensionCatalog catalog, bool? include = null)
    {
        using var response = await SyncAsync(route, catalog, include);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        using var json = JsonDocument.Parse(text);
        return json.RootElement.GetProperty("data").Deserialize<ReceiverExtensionsView>(HarnessJson.Options)!;
    }

    private Task<HttpResponseMessage> ReportAsync(Route route, ReceiverWorkspaceReport workspace, ReceiverActiveTurn? active = null, Guid? receiverInstanceId = null)
    {
        var seq = ++route.Seq;
        var instanceId = receiverInstanceId ?? route.InstanceId;
        var command = new ReceiverReportCommand
        {
            MembershipId = route.MembershipId, InstallationId = route.InstallationId, ReceiverInstanceId = instanceId, InstanceStartedAt = route.StartedAt,
            Seq = seq, TtlSeconds = 90, Receiver = new ReceiverIdentity { Implementation = "shared-mcp-fixture", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = new Dictionary<string, ReceiverCapability> { [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" }, [ReceiverCapabilityKeys.TurnControls] = new() { State = "supported" } },
            Session = "ready", Activity = active is null ? "idle" : "responding", ActivitySince = route.StartedAt,
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = active is null ? 0 : 1, WaitingUser = 0, Failed = 0, Unknown = 0 }, Workspace = workspace, ActiveTurn = active
        };
        return fixture.PostCommandRawAsync(route.Member.Client, route.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(command, HarnessJson.Options), ReceiverKeys.Report(instanceId, seq));
    }

    private async Task<ReceiverActiveTurn> NewActiveTurnAsync(Route route)
    {
        var input = (await fixture.GetService<ICommandService>().SendMessageAsync(route.ProjectId, new SendMessageCommand
        { Body = "Fixed native heartbeat input", ClientMessageId = Guid.NewGuid().ToString("N"), Mentions = [route.Member.Agent.AgentId] }, fixture.Options())).Data;
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var source = read.QueryNoTracking<EventRecord>().Single(row => row.EntityId == input.MessageId && row.Type == "message.created");
        return new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = ReceiverKeys.ActionId(source.EventId), StartedAt = fixture.Clock.UtcNow };
    }

    private async Task AcceptReportAsync(Route route, ReceiverWorkspaceReport workspace)
    {
        using var response = await ReportAsync(route, workspace);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    private static ReceiverWorkspaceReport Ready(ReceiverWorkspaceView? requested = null, ReceiverExtensionReport? extensions = null) => new()
    { Generation = requested?.Generation ?? 0, RequestId = requested?.RequestId, State = "ready", ActualPath = "D:\\fixed-shared-mcp-workspace", HostName = "fixed-machine", PathKind = "windows", Extensions = extensions };
    private static ReceiverWorkspaceReport Failed(ReceiverWorkspaceView requested, string error) => new()
    { Generation = requested.Generation, RequestId = requested.RequestId, State = "failed", ErrorCode = "native_start_failed", Extensions = Report(requested.Extensions!) with { State = "failed", ErrorCode = error } };
    private static ReceiverExtensionReport Report(ReceiverExtensionSelection desired) => new() { CatalogVersion = desired.CatalogVersion, ExtensionIds = desired.ExtensionIds, State = "applied" };
    private static RequestReceiverExtensionsCommand Request(Route route, ReceiverExtensionCatalog catalog, string[] ids, long generation = 0) => new()
    { MembershipId = route.MembershipId, ExpectedGeneration = generation, ExpectedConnectorId = route.ConnectorId, ExpectedReceiverInstanceId = route.InstanceId, ExpectedCatalogVersion = catalog.Version, ExtensionIds = ids };
    private static CreateSharedMcpCommand Create(string displayName = "Fixed shared MCP") => new() { DisplayName = displayName, Description = "Fixed description", Mcp = Http() };
    private static McpConfiguration Http(string url = "https://example.invalid/mcp") => new() { Transport = "http", Url = url, BearerTokenEnv = "FIXED_MCP_TOKEN" };
    private static ReceiverExtensionOption LocalMcp(string id, string displayName, char digestChar) => new()
    { ExtensionId = id, Kind = "mcp", DisplayName = displayName, Description = "Local MCP", DefinitionVersion = new string(digestChar, 64) };
    private static ReceiverExtensionOption Entry(SharedMcpView definition) => new()
    { ExtensionId = definition.ExtensionId, Kind = "mcp", DisplayName = definition.DisplayName, Description = definition.Description,
        DefinitionVersion = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(definition.Mcp, HarnessJson.Options)))) };
    private static ReceiverExtensionCatalog Catalog(params ReceiverExtensionOption[] entries)
    {
        var text = new StringBuilder("receiver-extensions-v1\n1:").Append(entries.Length.ToString(CultureInfo.InvariantCulture)).Append(':');
        foreach (var entry in entries.OrderBy(item => item.ExtensionId, StringComparer.Ordinal))
        { Part(entry.ExtensionId); Part(entry.Kind); Part(entry.DefinitionVersion); Part(entry.DisplayName); Part(entry.Description ?? ""); }
        return new ReceiverExtensionCatalog { Version = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))), Entries = entries, ExclusiveSelection = true };
        void Part(string value) => text.Append(Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
    }
}
