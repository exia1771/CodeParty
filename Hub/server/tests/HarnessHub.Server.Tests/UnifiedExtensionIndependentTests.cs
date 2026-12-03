using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>Behavioral tests for the Hub-owned, versioned directory and structured extension references.</summary>
public sealed class UnifiedExtensionTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Skill_bundle_is_central_versioned_and_enable_does_not_change_content_identity()
    {
        var team = (await Admin.CreateTeamAsync(new CreateTeamCommand { Name = "Unified skill fixture" }, fixture.Options())).Data;
        var input = Skill("Review fixture");
        var key = fixture.Options();
        var created = await Admin.CreateSharedSkillAsync(team.TeamId, input, key);
        var row = created.Data;
        Assert.Equal(team.TeamId, row.TeamId);
        Assert.Equal(1, row.Version);
        Assert.True(row.Enabled);
        Assert.Equal($"shared-skill-{row.SkillId:N}-v1", row.ExtensionId);
        AssertDigest(row.DefinitionVersion);
        // Fixed cross-platform digest over exact UTF-8 paths and file hashes.
        Assert.Equal("090894702053d34d9eb7f8fe5a28e08ede74b5096ede695e30fddbdcbfbefb05", row.DefinitionVersion);
        Assert.Equal(2, row.FileCount);
        Assert.Equal(created.CommandId, (await Admin.CreateSharedSkillAsync(team.TeamId, input, key)).CommandId);
        Assert.Equal(row.SkillId, Assert.Single((await Admin.GetSharedSkillsAsync(team.TeamId)).Entries).SkillId);

        var detail = await Admin.GetSharedSkillAsync(row.SkillId);
        Assert.Equal(row.DefinitionVersion, detail.Skill.DefinitionVersion);
        Assert.Equal(input.Files.Count, detail.Files.Count);
        foreach (var expected in input.Files)
        {
            var file = Assert.Single(detail.Files, item => item.Path == expected.Path);
            var bytes = Convert.FromBase64String(expected.ContentBase64);
            Assert.Equal(bytes, Convert.FromBase64String(file.ContentBase64));
            Assert.Equal(bytes.Length, file.ByteSize);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), file.Sha256);
        }
        Assert.Equal(detail.Files.Sum(file => file.ByteSize), row.TotalBytes);

        var disabled = (await Admin.SetSharedSkillEnabledAsync(row.SkillId,
            new SetSharedSkillEnabledCommand { ExpectedVersion = row.Version, Enabled = false }, fixture.Options())).Data;
        Assert.False(disabled.Enabled);
        Assert.Equal(row.Version + 1, disabled.Version);
        Assert.Equal(row.DefinitionVersion, disabled.DefinitionVersion);
        var conflict = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.SetSharedSkillEnabledAsync(row.SkillId,
            new SetSharedSkillEnabledCommand { ExpectedVersion = row.Version, Enabled = true }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, conflict.Code);

        // Changing file order does not change the canonical bundle. A changed filename or content does.
        var reordered = (await Admin.UpdateSharedSkillAsync(row.SkillId, new UpdateSharedSkillCommand
        {
            ExpectedVersion = disabled.Version, DisplayName = disabled.DisplayName, Description = disabled.Description,
            Files = input.Files.Reverse().ToArray()
        }, fixture.Options())).Data;
        Assert.False(reordered.Enabled);
        Assert.Equal(row.DefinitionVersion, reordered.DefinitionVersion);
        var changed = (await Admin.UpdateSharedSkillAsync(row.SkillId, new UpdateSharedSkillCommand
        {
            ExpectedVersion = reordered.Version, DisplayName = reordered.DisplayName,
            Files = [File("SKILL.md", "# Updated synthetic guidance\nUse the fixture only."), input.Files[1]]
        }, fixture.Options())).Data;
        Assert.False(changed.Enabled);
        Assert.NotEqual(row.DefinitionVersion, changed.DefinitionVersion);
        var enabled = (await Admin.SetSharedSkillEnabledAsync(row.SkillId,
            new SetSharedSkillEnabledCommand { ExpectedVersion = changed.Version, Enabled = true }, fixture.Options())).Data;
        Assert.True(enabled.Enabled);
        Assert.Equal(changed.DefinitionVersion, enabled.DefinitionVersion);
        await Admin.DeleteSharedSkillAsync(row.SkillId, new DeleteSharedSkillCommand { ExpectedVersion = enabled.Version }, fixture.Options());
        Assert.Empty((await Admin.GetSharedSkillsAsync(team.TeamId)).Entries);
    }

    [Fact]
    public async Task Skill_import_requires_a_safe_unique_relative_bundle_with_root_skill_file()
    {
        var team = (await Admin.CreateTeamAsync(new CreateTeamCommand { Name = "Skill path fixture" }, fixture.Options())).Data;
        var valid = File("SKILL.md", "# Safe synthetic file");
        IReadOnlyList<SharedSkillFileInput>[] invalid =
        [
            [File("references/SKILL.md", "No root file")],
            [valid, File("../outside.md", "Synthetic")],
            [valid, File("/absolute.md", "Synthetic")],
            [valid, File("D:/absolute.md", "Synthetic")],
            [valid, File("references/../outside.md", "Synthetic")],
            [valid, File("references\\outside.md", "Synthetic")],
            [valid, File("SKILL.md", "Duplicate")],
            [valid, File("skill.md", "Case collision")],
            [valid, File("references/one.md", "One"), File("References/two.md", "Two")],
            [valid, File("references/CON.txt", "Non-portable reserved name")],
            [valid, File("references/invalid?.md", "Non-portable character")],
            [valid, new SharedSkillFileInput { Path = "references/invalid.md", ContentBase64 = "not base64!" }]
        ];
        foreach (var files in invalid)
        {
            var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.CreateSharedSkillAsync(team.TeamId,
                Skill("Invalid bundle") with { Files = files }, fixture.Options()));
            Assert.Equal(BusinessErrorCodes.ValidationError, error.Code);
        }
        Assert.Empty((await Admin.GetSharedSkillsAsync(team.TeamId)).Entries);
    }

    [Fact]
    public async Task Mcp_enable_is_a_versioned_state_change_and_legacy_edit_does_not_reenable()
    {
        var team = (await Admin.CreateTeamAsync(new CreateTeamCommand { Name = "MCP enabled fixture" }, fixture.Options())).Data;
        var create = Mcp("Shared MCP");
        var row = (await Admin.CreateSharedMcpAsync(team.TeamId, create, fixture.Options())).Data;
        Assert.True(row.IsEnabled);
        AssertDigest(row.DefinitionVersion);
        var disabled = (await Admin.SetSharedMcpEnabledAsync(row.McpId,
            new SetSharedMcpEnabledCommand { ExpectedVersion = row.Version, Enabled = false }, fixture.Options())).Data;
        Assert.False(disabled.IsEnabled);
        Assert.Equal(row.DefinitionVersion, disabled.DefinitionVersion);
        Assert.Equal(row.Version + 1, disabled.Version);
        var current = (await Admin.UpdateSharedMcpAsync(row.McpId, new UpdateSharedMcpCommand
        {
            ExpectedVersion = disabled.Version, DisplayName = "Legacy edited name", Mcp = disabled.Mcp
        }, fixture.Options())).Data;
        Assert.False(current.IsEnabled); // Legacy command omitted the new Enabled field.
        Assert.Equal(disabled.DefinitionVersion, current.DefinitionVersion);
        var changed = (await Admin.UpdateSharedMcpAsync(row.McpId, new UpdateSharedMcpCommand
        {
            ExpectedVersion = current.Version, DisplayName = current.DisplayName,
            Mcp = current.Mcp with { Url = "https://example.invalid/updated" }
        }, fixture.Options())).Data;
        Assert.False(changed.IsEnabled);
        Assert.NotEqual(current.DefinitionVersion, changed.DefinitionVersion);
        var reenabled = (await Admin.SetSharedMcpEnabledAsync(row.McpId,
            new SetSharedMcpEnabledCommand { ExpectedVersion = changed.Version, Enabled = true }, fixture.Options())).Data;
        Assert.True(reenabled.IsEnabled);
        Assert.Equal(changed.DefinitionVersion, reenabled.DefinitionVersion);
    }

    [Fact]
    public async Task Extension_mentions_store_immutable_identity_without_waking_same_named_friend()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        {
            Members = [new() { AgentId = world.Lead.Agent.AgentId, ConnectorId = world.Lead.Connector.ConnectorId },
                new() { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }]
        }, fixture.Options());
        var name = world.Lead.Agent.Name;
        var skill = (await Admin.CreateSharedSkillAsync(world.Team.TeamId, Skill(name), fixture.Options())).Data;
        var mcp = (await Admin.CreateSharedMcpAsync(world.Team.TeamId, Mcp(name), fixture.Options())).Data;
        var legacy = new SendMessageCommand { Body = "Ordinary reference-free synthetic input", ClientMessageId = Guid.NewGuid().ToString("N") };
        Assert.False(JsonSerializer.SerializeToElement(legacy, HarnessJson.Options).TryGetProperty("extension_mentions", out _));
        var command = legacy with
        {
            Body = "Use the two explicitly selected synthetic extensions.",
            Mentions = [world.Developer.Agent.AgentId],
            ExtensionMentions =
            [
                new() { Kind = "skill", Id = skill.SkillId, Version = skill.Version, DefinitionVersion = skill.DefinitionVersion },
                new() { Kind = "mcp", Id = mcp.McpId, Version = mcp.Version, DefinitionVersion = mcp.DefinitionVersion }
            ]
        };
        var key = fixture.Options();
        var sent = await Commands.SendMessageAsync(world.Project.ProjectId, command, key);
        Assert.Equal(sent.Data.MessageId, (await Commands.SendMessageAsync(world.Project.ProjectId, command, key)).Data.MessageId);
        var message = (await Queries.GetMessagesAsync(world.Project.ProjectId, null, null)).Items.Single(item => item.MessageId == sent.Data.MessageId);
        Assert.NotNull(message.ExtensionMentions);
        Assert.Equal(2, message.ExtensionMentions.Count);
        Assert.Equal(skill.SkillId, Assert.Single(message.ExtensionMentions, item => item.Kind == "skill").Id);
        Assert.Equal(mcp.McpId, Assert.Single(message.ExtensionMentions, item => item.Kind == "mcp").Id);
        Assert.All(message.ExtensionMentions, item => Assert.Equal(name, item.DisplayName));
        Assert.Equal([world.Developer.Agent.AgentId], message.Mentions);
        Assert.Equal(0, await InboxCountAsync(world.Lead, world.Project.ProjectId, sent.Data.MessageId));
        Assert.Equal(1, await InboxCountAsync(world.Developer, world.Project.ProjectId, sent.Data.MessageId));

        await Admin.SetSharedSkillEnabledAsync(skill.SkillId, new SetSharedSkillEnabledCommand
        { ExpectedVersion = skill.Version, Enabled = false }, fixture.Options());
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.SendMessageAsync(world.Project.ProjectId,
            command with { ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options()));
        var historical = (await Queries.GetMessagesAsync(world.Project.ProjectId, null, null)).Items.Single(item => item.MessageId == sent.Data.MessageId);
        Assert.Equal(skill.Version, Assert.Single(historical.ExtensionMentions!, item => item.Kind == "skill").Version);
    }

    [Fact]
    public async Task Unified_sync_is_metadata_only_and_bundle_download_requires_enabled_current_team_and_live_lease()
    {
        var route = await RouteAsync();
        var outside = await RouteAsync();
        var teamId = route.World.Team.TeamId;
        var local = (await Admin.CreateSharedSkillAsync(teamId, Skill("Synthetic local"), fixture.Options())).Data;
        var foreign = (await Admin.CreateSharedSkillAsync(outside.World.Team.TeamId, Skill("Synthetic foreign"), fixture.Options())).Data;
        var mcp = (await Admin.CreateSharedMcpAsync(teamId, Mcp("Enabled MCP"), fixture.Options())).Data;
        var disabledMcp = (await Admin.CreateSharedMcpAsync(teamId, Mcp("Disabled MCP"), fixture.Options())).Data;
        await Admin.SetSharedMcpEnabledAsync(disabledMcp.McpId, new SetSharedMcpEnabledCommand
        { ExpectedVersion = disabledMcp.Version, Enabled = false }, fixture.Options());

        using (var old = await SyncAsync(route, unified: null))
        {
            var data = await DataAsync(old);
            Assert.False(data.TryGetProperty("shared_skills", out _));
            var item = Assert.Single(data.GetProperty("shared_mcp").EnumerateArray());
            Assert.Equal(mcp.McpId, item.GetProperty("mcp_id").GetGuid());
            Assert.False(item.TryGetProperty("enabled", out _));
            Assert.False(item.TryGetProperty("definition_version", out _));
        }
        using (var modern = await SyncAsync(route, unified: true))
        {
            var data = await DataAsync(modern);
            var skills = data.GetProperty("shared_skills").EnumerateArray().ToArray();
            var item = Assert.Single(skills);
            Assert.Equal(local.SkillId, item.GetProperty("skill_id").GetGuid());
            Assert.False(item.TryGetProperty("files", out _));
            Assert.False(item.TryGetProperty("content_base64", out _));
            Assert.Equal(local.DefinitionVersion, item.GetProperty("definition_version").GetString());
            var mcpRows = data.GetProperty("shared_mcp").EnumerateArray().ToArray();
            Assert.Equal(2, mcpRows.Length);
            Assert.True(mcpRows.Single(row => row.GetProperty("mcp_id").GetGuid() == mcp.McpId).GetProperty("enabled").GetBoolean());
            Assert.False(mcpRows.Single(row => row.GetProperty("mcp_id").GetGuid() == disabledMcp.McpId).GetProperty("enabled").GetBoolean());
        }

        using (var success = await BundleAsync(route, local.SkillId, local.Version))
        {
            var data = await DataAsync(success);
            var detail = data.Deserialize<SharedSkillDetailView>(HarnessJson.Options)!;
            Assert.Equal(local.DefinitionVersion, detail.Skill.DefinitionVersion);
            Assert.Equal(2, detail.Files.Count);
        }
        using (var wrongInstance = await BundleAsync(route, local.SkillId, local.Version, Guid.NewGuid()))
            Assert.False(wrongInstance.IsSuccessStatusCode);
        using (var differentTeam = await BundleAsync(route, foreign.SkillId, foreign.Version))
            Assert.False(differentTeam.IsSuccessStatusCode);
        using (var wrongVersion = await BundleAsync(route, local.SkillId, local.Version + 1))
            Assert.False(wrongVersion.IsSuccessStatusCode);
        using (var anonymous = await fixture.Client.GetAsync(BundlePath(local.SkillId, local.Version, route.InstanceId)))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        var disabled = (await Admin.SetSharedSkillEnabledAsync(local.SkillId, new SetSharedSkillEnabledCommand
        { ExpectedVersion = local.Version, Enabled = false }, fixture.Options())).Data;
        using (var denied = await BundleAsync(route, local.SkillId, disabled.Version))
            Assert.False(denied.IsSuccessStatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Legacy_desktop_context_omits_new_fields_even_inside_nested_message_dtos(bool receiverGroupWorkflowHeader)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var skill = (await Admin.CreateSharedSkillAsync(world.Team.TeamId, Skill("Synthetic context skill"), fixture.Options())).Data;
        var message = (await Commands.SendMessageAsync(world.Project.ProjectId, new SendMessageCommand
        {
            Body = "Synthetic nested context reference", ClientMessageId = Guid.NewGuid().ToString("N"),
            ExtensionMentions = [new() { Kind = "skill", Id = skill.SkillId, Version = skill.Version, DefinitionVersion = skill.DefinitionVersion }]
        }, fixture.Options())).Data;
        var method = typeof(IQueryService).GetMethod(nameof(IQueryService.GetMessageContextAsync))!;
        foreach (var modern in new[] { false, true })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/desktop/v1/rpc/queries");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
            request.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
            if (receiverGroupWorkflowHeader) request.Headers.Add(DesktopProtocol.ReceiverGroupWorkflowsHeader, DesktopProtocol.Version);
            if (modern) request.Headers.Add(DesktopProtocol.UnifiedExtensionsHeader, DesktopProtocol.Version);
            request.Content = JsonContent.Create(new DesktopCall
            {
                Method = DesktopProtocol.MethodKey(method),
                Arguments = [JsonSerializer.SerializeToElement(world.Project.ProjectId, HarnessJson.Options),
                    JsonSerializer.SerializeToElement(message.MessageId, HarnessJson.Options),
                    JsonSerializer.SerializeToElement(true, HarnessJson.Options),
                    JsonSerializer.SerializeToElement<string?>(null, HarnessJson.Options)]
            }, options: HarnessJson.Options);
            using var response = await fixture.Client.SendAsync(request);
            var raw = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, raw);
            using var doc = JsonDocument.Parse(raw);
            Assert.Contains(message.MessageId.ToString(), raw, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(modern, ContainsProperty(doc.RootElement, "extension_mentions"));
        }
    }

    private static bool ContainsProperty(JsonElement node, string name) => node.ValueKind switch
    {
        JsonValueKind.Object => node.EnumerateObject().Any(property => property.NameEquals(name) || ContainsProperty(property.Value, name)),
        JsonValueKind.Array => node.EnumerateArray().Any(item => ContainsProperty(item, name)),
        _ => false
    };

    private sealed record Route(World World, Member Member, Guid MembershipId, Guid InstanceId);

    private async Task<Route> RouteAsync()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var member = world.Developer;
        var invited = (await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        { Members = [new() { AgentId = member.Agent.AgentId, ConnectorId = member.Connector.ConnectorId }] }, fixture.Options())).Data;
        var membership = invited.Members.Single(row => row.AgentId == member.Agent.AgentId).MembershipId;
        var instance = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var report = new ReceiverReportCommand
        {
            MembershipId = membership, InstallationId = Guid.NewGuid(), ReceiverInstanceId = instance,
            InstanceStartedAt = now, Seq = 1, TtlSeconds = 90,
            Receiver = new ReceiverIdentity { Implementation = "unified-extensions-fixture", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = new Dictionary<string, ReceiverCapability> { [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" } },
            Session = "ready", Activity = "idle", ActivitySince = now,
            Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
            Workspace = new ReceiverWorkspaceReport { Generation = 0, State = "ready", ActualPath = "D:\\synthetic-unified-workspace", HostName = "synthetic-host", PathKind = "windows" }
        };
        using var response = await fixture.PostCommandRawAsync(member.Client, world.Project.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(report, HarnessJson.Options), ReceiverKeys.Report(instance, report.Seq));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return new Route(world, member, membership, instance);
    }

    private static ReceiverExtensionCatalog EmptyCatalog() => new()
    {
        Version = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("receiver-extensions-v1\n1:0:"))),
        ExclusiveSelection = true, Entries = []
    };

    private static Task<HttpResponseMessage> SyncAsync(Route route, bool? unified) => route.Member.Client.PostAsync("/api/v1/receiver-extensions/sync",
        new StringContent(JsonSerializer.Serialize(new ReceiverExtensionsSync
        { ReceiverInstanceId = route.InstanceId, Catalog = EmptyCatalog(), IncludeSharedMcp = true, IncludeUnifiedExtensions = unified }, HarnessJson.Options), Encoding.UTF8, "application/json"));

    private static string BundlePath(Guid skill, int version, Guid instance) =>
        $"/api/v1/receiver-shared-skills/{skill}/bundle?version={version}&receiver_instance_id={instance}";
    private static Task<HttpResponseMessage> BundleAsync(Route route, Guid skill, int version, Guid? instance = null) =>
        route.Member.Client.GetAsync(BundlePath(skill, version, instance ?? route.InstanceId));

    private static async Task<JsonElement> DataAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("data").Clone();
    }

    private async Task<int> InboxCountAsync(Member recipient, Guid projectId, Guid messageId)
    {
        var principal = await fixture.GetService<IConnectorAuthenticator>().AuthenticateAsync(recipient.Token, CancellationToken.None);
        using (fixture.GetService<IPrincipalAccessor>().Push(principal))
            return (await Queries.GetInboxAsync(projectId, 0)).Items.Count(item => item.EventType == "message.created" && item.EntityId == messageId);
    }

    private static void AssertDigest(string? digest)
    {
        Assert.NotNull(digest);
        Assert.Matches("^[0-9a-f]{64}$", digest);
    }

    private static SharedSkillFileInput File(string path, string content) => new()
    { Path = path, ContentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(content)) };
    private static CreateSharedSkillCommand Skill(string name) => new()
    { DisplayName = name, Enabled = true, Files = [File("SKILL.md", "---\nname: fixture\ndescription: Synthetic testing only\n---\n# Synthetic skill"), File("references/说明.md", "相对资源\nFixture only.")] };
    private static CreateSharedMcpCommand Mcp(string name) => new()
    { DisplayName = name, Mcp = new() { Transport = "http", Url = "https://example.invalid/mcp" } };
}

// Separate fixture because the migration intentionally changes the schema of its own temporary database.
public sealed class UnifiedExtensionMigrationTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    [Fact]
    public async Task Legacy_mcp_and_chat_data_survive_upgrading_to_unified_extensions()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var admin = fixture.GetService<IAdminService>();
        var commands = fixture.GetService<ICommandService>();
        var queries = fixture.GetService<IQueryService>();
        var mcp = (await admin.CreateSharedMcpAsync(world.Team.TeamId, new CreateSharedMcpCommand
        {
            DisplayName = "Existing synthetic MCP",
            Mcp = new() { Transport = "http", Url = "https://example.invalid/legacy" }
        }, fixture.Options())).Data;
        var existing = (await commands.SendMessageAsync(world.Project.ProjectId, new SendMessageCommand
        {
            Body = "Synthetic pre-migration message", ClientMessageId = Guid.NewGuid().ToString("N")
        }, fixture.Options())).Data;
        var database = new HarnessHubServerOptions { AppDataDirectory = fixture.DataDirectory }.ResolveDatabasePath();
        await using var connection = new SqliteConnection($"Data Source={database};Pooling=False");
        await connection.OpenAsync();
        await using var context = new HarnessHubDbContext(new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261126145730_AddDecisionApi");
        await migrator.MigrateAsync();

        var restored = Assert.Single((await admin.GetSharedMcpsAsync(world.Team.TeamId)).Entries);
        Assert.Equal(mcp.McpId, restored.McpId);
        Assert.Equal(mcp.Version, restored.Version);
        Assert.Equal(mcp.Mcp.Url, restored.Mcp.Url);
        Assert.True(restored.IsEnabled);
        Assert.Equal(mcp.DefinitionVersion, restored.DefinitionVersion);
        var stored = await queries.GetMessageAsync(world.Project.ProjectId, existing.MessageId);
        Assert.Equal("Synthetic pre-migration message", stored.Body);
        Assert.Null(stored.ExtensionMentions);
        Assert.Empty((await admin.GetSharedSkillsAsync(world.Team.TeamId)).Entries);
    }

    [Theory]
    [InlineData("20261202020000_AddKeyVaultBrowserLoginDevices", false)]
    [InlineData("20261203120000_AddAgentDefaultConnector", true)]
    public async Task Author_kind_migration_has_no_pending_model_changes_and_leaves_legacy_rows_unknown(
        string baselineMigration,
        bool hasDefaultConnector)
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"hub-author-kind-mig-{Guid.NewGuid():N}.db");
        try
        {
            await using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
            await connection.OpenAsync();
            await using var context = new HarnessHubDbContext(new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);

            Assert.False(context.Database.HasPendingModelChanges());

            var migrator = context.GetService<IMigrator>();
            await migrator.MigrateAsync(baselineMigration);

            var teamId = Guid.NewGuid();
            var projectId = Guid.NewGuid();
            var branchId = Guid.NewGuid();
            var agentId = Guid.NewGuid();
            var defaultConnectorId = Guid.NewGuid();
            var introId = Guid.NewGuid();
            var resumeId = Guid.NewGuid();
            var requestId = Guid.NewGuid();
            var userId = Guid.NewGuid();
            var friendId = Guid.NewGuid();
            await using (var seed = connection.CreateCommand())
            {
                var agentSql = hasDefaultConnector
                    ? """
                      INSERT INTO agents (id, team_id, name, role, responsibilities, permissions_json, archived, show_thoughts, default_connector_id, version)
                          VALUES ($agent, $team, 'Legacy Friend', 'developer', '', '[]', 0, 1, $defaultConnector, 1);
                      """
                    : """
                      INSERT INTO agents (id, team_id, name, role, responsibilities, permissions_json, archived, show_thoughts, version)
                          VALUES ($agent, $team, 'Legacy Friend', 'developer', '', '[]', 0, 1, 1);
                      """;
                seed.CommandText = $"""
                    PRAGMA foreign_keys = OFF;
                    INSERT INTO teams (id, name, created_at) VALUES ($team, 'Legacy Team', '2026-12-01T00:00:00.000Z');
                    {agentSql}
                    INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at, execution_approval, review_policy,
                                          active_branch_id, branch_revision, idle_close_minutes)
                        VALUES ($project, $team, 'Legacy Task Scope', 0, 1, '2026-12-01T00:00:00.000Z', 'not_required', 'flexible', $branch, 1, 30);
                    INSERT INTO messages (id, project_id, author_principal_id, author_agent_id, kind, body, mentions_json, client_message_id, created_at, branch_id) VALUES
                        ($intro, $project, 'admin', NULL, 'text', 'legacy intro', '[]', 'task-introduction:0001', '2026-12-01T00:01:00.000Z', $branch),
                        ($resume, $project, 'admin', NULL, 'text', 'legacy resume', '[]', 'resume-stop:0002', '2026-12-01T00:02:00.000Z', $branch),
                        ($request, $project, 'admin', NULL, 'text', 'legacy request', '[]', 'task-request:0003', '2026-12-01T00:03:00.000Z', $branch),
                        ($user, $project, 'admin', NULL, 'text', 'legacy user', '[]', 'desktop-msg-0004', '2026-12-01T00:04:00.000Z', $branch),
                        ($friend, $project, 'agent-1', $agent, 'text', 'legacy friend', '[]', 'agent-msg-0005', '2026-12-01T00:05:00.000Z', $branch);
                    """;
                seed.Parameters.AddWithValue("$team", teamId.ToString());
                seed.Parameters.AddWithValue("$project", projectId.ToString());
                seed.Parameters.AddWithValue("$branch", branchId.ToString());
                seed.Parameters.AddWithValue("$agent", agentId.ToString());
                if (hasDefaultConnector) seed.Parameters.AddWithValue("$defaultConnector", defaultConnectorId.ToString());
                seed.Parameters.AddWithValue("$intro", introId.ToString());
                seed.Parameters.AddWithValue("$resume", resumeId.ToString());
                seed.Parameters.AddWithValue("$request", requestId.ToString());
                seed.Parameters.AddWithValue("$user", userId.ToString());
                seed.Parameters.AddWithValue("$friend", friendId.ToString());
                await seed.ExecuteNonQueryAsync();
            }

            await context.Database.MigrateAsync();
            Assert.Empty(await context.Database.GetPendingMigrationsAsync());

            var agent = await context.Agents.AsNoTracking().SingleAsync(a => a.Id == agentId);
            Assert.Equal(hasDefaultConnector ? defaultConnectorId : null, agent.DefaultConnectorId);

            var origins = await context.Messages
                .AsNoTracking()
                .Where(m => m.ProjectId == projectId)
                .ToDictionaryAsync(m => m.Id, m => m.AuthorKind);

            Assert.Null(origins[introId]);
            Assert.Null(origins[resumeId]);
            Assert.Null(origins[requestId]);
            Assert.Null(origins[userId]);
            Assert.Null(origins[friendId]);

            if (hasDefaultConnector)
            {
                // Verify bidirectional downgrade/re-upgrade between 20261203120000_AddAgentDefaultConnector and head.
                await migrator.MigrateAsync("20261203120000_AddAgentDefaultConnector");
                await using (var check = connection.CreateCommand())
                {
                    check.CommandText = "SELECT name FROM pragma_table_info('messages') WHERE name = 'author_kind';";
                    Assert.Null(await check.ExecuteScalarAsync());
                }
                await using (var checkAgent = connection.CreateCommand())
                {
                    checkAgent.CommandText = "SELECT default_connector_id FROM agents WHERE id = $agent;";
                    checkAgent.Parameters.AddWithValue("$agent", agentId.ToString());
                    Assert.Equal(defaultConnectorId.ToString(), (string?)await checkAgent.ExecuteScalarAsync());
                }

                await migrator.MigrateAsync();
                Assert.Empty(await context.Database.GetPendingMigrationsAsync());
                var reupgradedOrigins = await context.Messages
                    .AsNoTracking()
                    .Where(m => m.ProjectId == projectId)
                    .ToDictionaryAsync(m => m.Id, m => m.AuthorKind);
                Assert.Null(reupgradedOrigins[introId]);
                Assert.Null(reupgradedOrigins[userId]);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
            {
                try { File.Delete(dbPath); } catch (IOException) { }
            }
        }
    }
}
