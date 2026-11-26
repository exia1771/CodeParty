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
    public async Task Shared_definition_CRUD_is_durable_versioned_CAS_and_idempotent()
    {
        var team = (await Admin.CreateTeamAsync(new CreateTeamCommand { Name = "Fixed shared MCP team" }, fixture.Options())).Data;
        var command = Create();
        var createKey = fixture.Options();
        var created = await Admin.CreateSharedMcpAsync(team.TeamId, command, createKey);
        var original = created.Data;
        Assert.Equal(1, original.Version);
        Assert.Equal($"shared-mcp-{original.McpId:N}-v1", original.ExtensionId);
        Assert.Equal(team.TeamId, original.TeamId);
        Assert.Equal(created.CommandId, (await Admin.CreateSharedMcpAsync(team.TeamId, command, createKey)).CommandId);
        Assert.Equal(original.McpId, Assert.Single((await Admin.GetSharedMcpsAsync(team.TeamId)).Entries).McpId);
        var update = new UpdateSharedMcpCommand { ExpectedVersion = 1, DisplayName = "Fixed changed MCP", Description = "Fixed description", Mcp = Http("https://example.invalid/changed") };
        var updateKey = fixture.Options();
        var changed = await Admin.UpdateSharedMcpAsync(original.McpId, update, updateKey);
        Assert.Equal(2, changed.Data.Version);
        Assert.Equal($"shared-mcp-{original.McpId:N}-v2", changed.Data.ExtensionId);
        Assert.Equal(changed.CommandId, (await Admin.UpdateSharedMcpAsync(original.McpId, update, updateKey)).CommandId);
        var stale = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.UpdateSharedMcpAsync(original.McpId, update, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, stale.Code);
        var deleteKey = fixture.Options();
        var remove = new DeleteSharedMcpCommand { ExpectedVersion = 2 };
        var deleted = await Admin.DeleteSharedMcpAsync(original.McpId, remove, deleteKey);
        Assert.True(deleted.Data.Ok);
        Assert.Equal(deleted.CommandId, (await Admin.DeleteSharedMcpAsync(original.McpId, remove, deleteKey)).CommandId);
        Assert.Empty((await Admin.GetSharedMcpsAsync(team.TeamId)).Entries);
        var next = (await Admin.CreateSharedMcpAsync(team.TeamId, command, fixture.Options())).Data;
        Assert.NotEqual(original.McpId, next.McpId);
        await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        var historical = read.QueryNoTracking<SharedMcp>().Single(row => row.Id == original.McpId);
        Assert.NotNull(historical.DeletedAt);
        Assert.Equal(3, historical.Version);
    }

    [Fact]
    public async Task Receiver_opt_in_returns_same_team_definition_to_multiple_friends_without_exposing_other_team()
    {
        var route = await RouteAsync();
        var shared = (await Admin.CreateSharedMcpAsync(route.TeamId, Create(), fixture.Options())).Data;
        var other = await RouteAsync(route.World, route.World.Lead);
        var outside = await RouteAsync();
        var foreign = (await Admin.CreateSharedMcpAsync(outside.TeamId, Create("Foreign fixed definition"), fixture.Options())).Data;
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
        Assert.Equal(shared.ExtensionId, Assert.Single(first.SharedMcp!).ExtensionId);
        Assert.Equal(shared.ExtensionId, Assert.Single(second.SharedMcp!).ExtensionId);
        Assert.DoesNotContain(first.SharedMcp!, item => item.McpId == foreign.McpId);
        Assert.Null((await Admin.GetReceiverExtensionsAsync(route.ConnectorId)).SharedMcp);
        Assert.Equal(foreign.ExtensionId, Assert.Single((await AcceptSyncAsync(outside, catalog, true)).SharedMcp!).ExtensionId);
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.ReceiverSharedMcp);
    }

    [Fact]
    public async Task Connector_cannot_invoke_shared_administration_even_with_a_known_idempotency_key()
    {
        var route = await RouteAsync();
        var key = fixture.Options();
        var command = Create();
        var existing = (await Admin.CreateSharedMcpAsync(route.TeamId, command, key)).Data;
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(route.Member.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
        {
            foreach (var action in new Func<Task>[] {
                async () => { _ = await Admin.GetSharedMcpsAsync(route.TeamId); },
                async () => { _ = await Admin.CreateSharedMcpAsync(route.TeamId, command, key); },
                async () => { _ = await Admin.UpdateSharedMcpAsync(existing.McpId, new UpdateSharedMcpCommand { ExpectedVersion = existing.Version, DisplayName = existing.DisplayName, Mcp = existing.Mcp }, fixture.Options()); },
                async () => { _ = await Admin.DeleteSharedMcpAsync(existing.McpId, new DeleteSharedMcpCommand { ExpectedVersion = existing.Version }, fixture.Options()); }
            })
            {
                var denied = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(action);
                Assert.Equal(BusinessErrorCodes.Forbidden, denied.Code);
            }
        }
        Assert.Single((await Admin.GetSharedMcpsAsync(route.TeamId)).Entries);
    }

    [Fact]
    public async Task Shared_stdio_supports_portable_binding_and_credentials_are_names_only()
    {
        var route = await RouteAsync();
        var configuration = new McpConfiguration { Transport = "stdio", Args = ["--stdio", "fixed-argument"], Env = new Dictionary<string, string> { ["SERVER_TOKEN"] = "FIXED_RECEIVER_SECRET" } };
        var unbound = (await Admin.CreateSharedMcpAsync(route.TeamId, Create() with { Mcp = configuration }, fixture.Options())).Data;
        Assert.Null(unbound.Mcp.Command);
        foreach (var path in new[] { "/opt/fixed/mcp", "D:\\Fixed MCP\\server.exe", "\\\\fixed-machine\\tools\\server.exe" })
        {
            var saved = (await Admin.CreateSharedMcpAsync(route.TeamId, Create() with { Mcp = configuration with { Command = path } }, fixture.Options())).Data;
            Assert.Equal(path, saved.Mcp.Command);
        }
        var response = await AcceptSyncAsync(route, Catalog(), true);
        Assert.Equal("FIXED_RECEIVER_SECRET", response.SharedMcp!.Single(item => item.McpId == unbound.McpId).Mcp.Env["SERVER_TOKEN"]);
    }

    [Fact]
    public async Task Invalid_configuration_and_names_are_rejected_without_echoing_values()
    {
        const string privateValue = "PRIVATE_LITERAL_SECRET_VALUE";
        var route = await RouteAsync();
        var good = Http();
        var invalid = new McpConfiguration[] {
            good with { Transport = "sse" }, good with { Url = "https://user:" + privateValue + "@example.invalid/mcp" },
            good with { Url = "https://example.invalid/mcp?token=" + privateValue }, good with { Url = "https://example.invalid/mcp#" + privateValue },
            good with { Url = "file:///fixed/mcp" }, good with { Url = "https://example.invalid/\n" },
            good with { BearerTokenEnv = "Bearer " + privateValue }, good with { BearerTokenEnv = "FIXED_TOKEN\n" },
            good with { HeadersEnv = new Dictionary<string, string> { ["Authorization"] = "Bearer " + privateValue } },
            good with { HeadersEnv = new Dictionary<string, string> { ["Authorization"] = "FIXED_ONE", ["authorization"] = "FIXED_TWO" } },
            good with { BearerTokenEnv = "FIXED_TOKEN", HeadersEnv = new Dictionary<string, string> { ["Authorization"] = "FIXED_OTHER" } },
            good with { Command = "/opt/fixed/server" }, good with { Args = ["--stdio"] }, good with { Env = new Dictionary<string, string> { ["KEY"] = "FIXED_REF" } },
            new() { Transport = "stdio", Command = "npx" }, new() { Transport = "stdio", Url = "https://example.invalid/mcp" },
            new() { Transport = "stdio", Env = new Dictionary<string, string> { ["BAD NAME"] = "FIXED_REF" } },
            new() { Transport = "stdio", Env = new Dictionary<string, string> { ["KEY"] = "literal " + privateValue } },
            new() { Transport = "stdio", Args = ["fixed\nargument"] }, new() { Transport = "stdio", Args = ["\ud800"] },
            new() { Transport = "stdio", Args = Enumerable.Repeat("fixed", 65).ToArray() }
        };
        foreach (var configuration in invalid)
        {
            var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.CreateSharedMcpAsync(route.TeamId, Create() with { Mcp = configuration! }, fixture.Options()));
            Assert.Equal(BusinessErrorCodes.ValidationError, error.Code);
            Assert.DoesNotContain(privateValue, error.Message);
        }
        // The strict contract serializer rejects annotated non-null fields before request hashing.
        foreach (var malformed in new[] { Create() with { Mcp = null! }, Create() with { Mcp = good with { Args = null! } },
            Create() with { Mcp = good with { HeadersEnv = null! } }, Create() with { Mcp = good with { Env = null! } } })
            await Assert.ThrowsAsync<JsonException>(() => Admin.CreateSharedMcpAsync(route.TeamId, malformed, fixture.Options()));
        foreach (var name in new[] { "", "fixed\nname", "\ud800", new string('x', 201) })
        {
            var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.CreateSharedMcpAsync(route.TeamId, Create(name), fixture.Options()));
            Assert.Equal(BusinessErrorCodes.ValidationError, error.Code);
        }
        Assert.Empty((await Admin.GetSharedMcpsAsync(route.TeamId)).Entries);
        Assert.DoesNotContain(fixture.Logs.Lines, line => line.Contains(privateValue, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reserved_shared_ids_reject_foreign_unknown_future_and_noncanonical_advertisements()
    {
        var route = await RouteAsync();
        var current = (await Admin.CreateSharedMcpAsync(route.TeamId, Create(), fixture.Options())).Data;
        var other = await RouteAsync();
        var foreign = (await Admin.CreateSharedMcpAsync(other.TeamId, Create(), fixture.Options())).Data;
        foreach (var option in new[] { Entry(foreign), Entry(current) with { ExtensionId = $"shared-mcp-{Guid.NewGuid():N}-v1" },
            Entry(current) with { ExtensionId = $"shared-mcp-{current.McpId:N}-v2" }, Entry(current) with { ExtensionId = $"shared-mcp-{current.McpId:N}-v01" },
            Entry(current) with { ExtensionId = current.ExtensionId.ToUpperInvariant() }, Entry(current) with { Kind = "skill" } })
        {
            using var rejected = await SyncAsync(route, Catalog(option), true);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        }
        await AcceptSyncAsync(route, Catalog(Entry(current)), true);
    }

    [Fact]
    public async Task Stale_own_catalog_can_fetch_replacement_and_deletion_without_bootstrap_deadlock()
    {
        var route = await RouteAsync();
        var current = (await Admin.CreateSharedMcpAsync(route.TeamId, Create(), fixture.Options())).Data;
        var oldCatalog = Catalog(Entry(current));
        await AcceptSyncAsync(route, oldCatalog, true);
        var changed = (await Admin.UpdateSharedMcpAsync(current.McpId,
            new UpdateSharedMcpCommand { ExpectedVersion = current.Version, DisplayName = current.DisplayName, Mcp = Http("https://example.invalid/changed") }, fixture.Options())).Data;
        var refresh = await AcceptSyncAsync(route, oldCatalog, true);
        Assert.Equal(changed.ExtensionId, Assert.Single(refresh.SharedMcp!).ExtensionId);
        var stale = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.RequestReceiverExtensionsAsync(route.ProjectId,
            Request(route, oldCatalog, [current.ExtensionId]), fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, stale.Code);
        await Admin.DeleteSharedMcpAsync(changed.McpId, new DeleteSharedMcpCommand { ExpectedVersion = changed.Version }, fixture.Options());
        Assert.Empty((await AcceptSyncAsync(route, oldCatalog, true)).SharedMcp!);
    }

    [Fact]
    public async Task Unselected_add_or_edit_keeps_selected_session_valid_but_selected_edit_freezes_it()
    {
        var route = await RouteAsync();
        var first = (await Admin.CreateSharedMcpAsync(route.TeamId, Create("Fixed selected"), fixture.Options())).Data;
        var catalog = Catalog(Entry(first));
        await AcceptSyncAsync(route, catalog, true);
        var selected = (await Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, catalog, [first.ExtensionId]), fixture.Options())).Data;
        Assert.Equal(Entry(first).DefinitionVersion, selected.Extensions!.DefinitionVersions![first.ExtensionId]);
        await AcceptReportAsync(route, Ready(selected, Report(selected.Extensions)));
        var second = (await Admin.CreateSharedMcpAsync(route.TeamId, Create("Fixed unselected"), fixture.Options())).Data;
        var withSecond = Catalog(Entry(first), Entry(second));
        await AcceptSyncAsync(route, withSecond, true);
        await AcceptReportAsync(route, Ready(selected, Report(selected.Extensions)));
        var changedSecond = (await Admin.UpdateSharedMcpAsync(second.McpId,
            new UpdateSharedMcpCommand { ExpectedVersion = second.Version, DisplayName = second.DisplayName, Mcp = Http("https://example.invalid/second-changed") }, fixture.Options())).Data;
        var withChangedSecond = Catalog(Entry(first), Entry(changedSecond));
        await AcceptSyncAsync(route, withChangedSecond, true);
        await AcceptReportAsync(route, Ready(selected, Report(selected.Extensions)));
        var changedFirst = (await Admin.UpdateSharedMcpAsync(first.McpId,
            new UpdateSharedMcpCommand { ExpectedVersion = first.Version, DisplayName = first.DisplayName, Mcp = Http("https://example.invalid/first-changed") }, fixture.Options())).Data;
        using (var invalid = await ReportAsync(route, Ready(selected, Report(selected.Extensions)))) Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        await AcceptReportAsync(route, Failed(selected, "catalog_changed"));
        Assert.Equal("failed", (await WorkspaceAsync(route)).State);
        var freshCatalog = Catalog(Entry(changedFirst), Entry(changedSecond));
        await AcceptSyncAsync(route, freshCatalog, true);
        var retry = (await Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, freshCatalog, [changedFirst.ExtensionId], selected.Generation), fixture.Options())).Data;
        await AcceptReportAsync(route, Ready(retry, Report(retry.Extensions!)));
        await Admin.DeleteSharedMcpAsync(changedFirst.McpId, new DeleteSharedMcpCommand { ExpectedVersion = changedFirst.Version }, fixture.Options());
        using (var removed = await ReportAsync(route, Ready(retry, Report(retry.Extensions!)))) Assert.Equal(HttpStatusCode.UnprocessableEntity, removed.StatusCode);
        await AcceptReportAsync(route, Failed(retry, "catalog_changed"));
    }

    [Fact]
    public async Task Persisted_foreign_catalog_cannot_bypass_request_or_ready_checks()
    {
        var route = await RouteAsync();
        var other = await RouteAsync();
        var foreign = (await Admin.CreateSharedMcpAsync(other.TeamId, Create(), fixture.Options())).Data;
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
        var first = (await Admin.CreateSharedMcpAsync(route.TeamId, Create(), fixture.Options())).Data;
        var catalog = Catalog(Entry(first));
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
        var second = (await Admin.CreateSharedMcpAsync(route.TeamId, Create("Fixed other"), fixture.Options())).Data;
        await AcceptSyncAsync(route, Catalog(Entry(first), Entry(second)));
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
        var shared = (await Admin.CreateSharedMcpAsync(route.TeamId, Create(), fixture.Options())).Data;
        var withOne = Catalog(Entry(shared));
        await AcceptSyncAsync(route, withOne);
        await AcceptReportAsync(route, defaults);
        var explicitEmpty = (await Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, withOne, []), fixture.Options())).Data;
        Assert.Empty(explicitEmpty.Extensions!.DefinitionVersions!);
        await AcceptReportAsync(route, Ready(explicitEmpty, Report(explicitEmpty.Extensions!)));
        await Admin.DeleteSharedMcpAsync(shared.McpId, new DeleteSharedMcpCommand { ExpectedVersion = shared.Version }, fixture.Options());
        await AcceptSyncAsync(route, Catalog());
        await AcceptReportAsync(route, Ready(explicitEmpty, Report(explicitEmpty.Extensions!)));
    }

    [Fact]
    public async Task Team_limit_counts_only_live_definitions_and_nullable_opt_in_preserves_legacy_json()
    {
        var route = await RouteAsync();
        var first = (await Admin.CreateSharedMcpAsync(route.TeamId, Create("Fixed 0"), fixture.Options())).Data;
        for (var index = 1; index < 128; index++) await Admin.CreateSharedMcpAsync(route.TeamId, Create("Fixed " + index), fixture.Options());
        var tooMany = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.CreateSharedMcpAsync(route.TeamId, Create(), fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, tooMany.Code);
        await Admin.DeleteSharedMcpAsync(first.McpId, new DeleteSharedMcpCommand { ExpectedVersion = first.Version }, fixture.Options());
        await Admin.CreateSharedMcpAsync(route.TeamId, Create("Fixed replacement"), fixture.Options());
        Assert.Equal(128, (await Admin.GetSharedMcpsAsync(route.TeamId)).Entries.Count);
        var legacy = JsonSerializer.Serialize(new ReceiverExtensionsSync { ReceiverInstanceId = route.InstanceId, Catalog = Catalog() }, HarnessJson.Options);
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
        var shared = (await Admin.CreateSharedMcpAsync(route.TeamId, Create(), fixture.Options())).Data;
        var option = Entry(shared);
        var original = Catalog(option);
        await AcceptSyncAsync(route, original);
        var selected = (await Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, original, [shared.ExtensionId]), fixture.Options())).Data;
        await AcceptReportAsync(route, Ready(selected, Report(selected.Extensions!)));
        await AcceptSyncAsync(route, Catalog(option with { DefinitionVersion = new string('b', 64) }));
        using (var changed = await ReportAsync(route, Ready(selected, Report(selected.Extensions!))))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, changed.StatusCode);
        await AcceptReportAsync(route, Failed(selected, "catalog_changed"));
    }

    [Fact]
    public async Task Shared_definition_delivery_requires_the_current_live_authenticated_receiver()
    {
        var route = await RouteAsync();
        await Admin.CreateSharedMcpAsync(route.TeamId, Create(), fixture.Options());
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

    [Fact]
    public async Task Reserved_receiver_references_cannot_poison_the_team_library_and_header_names_remain_literal()
    {
        var route = await RouteAsync();
        var good = (await Admin.CreateSharedMcpAsync(route.TeamId, Create() with
        { Mcp = Http() with { HeadersEnv = new Dictionary<string, string> { ["PATH"] = "FIXED_HEADER_VALUE" } } }, fixture.Options())).Data;
        var catalog = Catalog(Entry(good));
        await AcceptSyncAsync(route, catalog, true);
        string[] reserved = ["HARNESSHUB_TOKEN", "HARNESSHUB_RECEIVER_CREDENTIAL", "HARNESSHUB_CODEX_TOKEN", "CODEX_HOME", "DSH_HOME", "WSLENV",
            "PATH", "HOME", "USERPROFILE", "NODE_OPTIONS", "NODE_PATH", "SHELL", "COMSPEC", "SYSTEMROOT"];
        foreach (var name in reserved)
        foreach (var invalid in new[] {
            Http() with { BearerTokenEnv = name.ToLowerInvariant() },
            Http() with { BearerTokenEnv = null, HeadersEnv = new Dictionary<string, string> { ["X-Fixed-Header"] = name.ToLowerInvariant() } },
            new McpConfiguration { Transport = "stdio", Env = new Dictionary<string, string> { [name.ToLowerInvariant()] = "FIXED_SOURCE" } },
            new McpConfiguration { Transport = "stdio", Env = new Dictionary<string, string> { ["FIXED_TARGET"] = name.ToLowerInvariant() } }
        })
        {
            var rejected = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.CreateSharedMcpAsync(route.TeamId, Create() with { Mcp = invalid }, fixture.Options()));
            Assert.Equal(BusinessErrorCodes.ValidationError, rejected.Code);
            Assert.DoesNotContain(name, rejected.Message, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(good.McpId, Assert.Single((await Admin.GetSharedMcpsAsync(route.TeamId)).Entries).McpId);
        var continued = await AcceptSyncAsync(route, catalog, true);
        Assert.Equal(good.ExtensionId, Assert.Single(continued.SharedMcp!).ExtensionId);
        Assert.Equal("FIXED_HEADER_VALUE", continued.SharedMcp![0].Mcp.HeadersEnv["PATH"]);
        var member = (await Queries.GetMembersAsync(route.ProjectId)).Members.Single(item => item.MembershipId == route.MembershipId);
        Assert.Equal("ready", member.Workspace!.State);
        Assert.Equal(0, member.Receiver!.Queue!.Unknown);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Selected_edit_or_delete_preserves_only_the_previously_accepted_active_turn_heartbeat(bool delete)
    {
        var route = await RouteAsync();
        var shared = (await Admin.CreateSharedMcpAsync(route.TeamId, Create(), fixture.Options())).Data;
        var original = Catalog(Entry(shared));
        await AcceptSyncAsync(route, original);
        var requested = (await Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, original, [shared.ExtensionId]), fixture.Options())).Data;
        var oldReady = Ready(requested, Report(requested.Extensions!));
        await AcceptReportAsync(route, oldReady);
        var active = await NewActiveTurnAsync(route);
        using (var accepted = await ReportAsync(route, oldReady, active)) Assert.True(accepted.IsSuccessStatusCode, await accepted.Content.ReadAsStringAsync());
        if (delete)
        {
            await Admin.DeleteSharedMcpAsync(shared.McpId, new DeleteSharedMcpCommand { ExpectedVersion = shared.Version }, fixture.Options());
            await AcceptSyncAsync(route, Catalog(), true);
        }
        else
        {
            var changed = (await Admin.UpdateSharedMcpAsync(shared.McpId, new UpdateSharedMcpCommand
            { ExpectedVersion = shared.Version, DisplayName = shared.DisplayName, Mcp = Http("https://example.invalid/changed-during-turn") }, fixture.Options())).Data;
            await AcceptSyncAsync(route, Catalog(Entry(changed)), true);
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
        var shared = (await Admin.CreateSharedMcpAsync(route.TeamId, Create(), fixture.Options())).Data;
        var option = Entry(shared);
        var original = Catalog(option);
        await AcceptSyncAsync(route, original);
        var selected = (await Admin.RequestReceiverExtensionsAsync(route.ProjectId, Request(route, original, [shared.ExtensionId]), fixture.Options())).Data;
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
