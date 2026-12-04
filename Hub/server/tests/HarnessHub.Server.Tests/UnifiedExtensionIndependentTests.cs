using System.Globalization;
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
using HarnessHub.Domain;
using HarnessHub.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>Behavioral tests for read-only Hub extension inventory, retired shared distribution, and structured local extension references.</summary>
public sealed class UnifiedExtensionTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public async Task Shared_extension_writes_are_retired_and_historical_rows_are_not_distributed_on_sync()
    {
        var route = await RouteAsync();
        var teamId = route.World.Team.TeamId;

        var mcpErr = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.CreateSharedMcpAsync(teamId, Mcp("Retired MCP"), fixture.Options()));
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, mcpErr.Code);
        var skillErr = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.CreateSharedSkillAsync(teamId, Skill("Retired Skill"), fixture.Options()));
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, skillErr.Code);

        // Seed historical SharedMcp and SharedSkill rows directly to prove Hub preserves DB data without auto-distributing them.
        var skillId = Guid.NewGuid();
        var skillBytes = Encoding.UTF8.GetBytes("# Historical Skill");
        var mcpRow = SharedMcp.Create(Guid.NewGuid(), teamId, "Historical MCP", null,
            JsonSerializer.Serialize(new McpConfiguration { Transport = "http", Url = "https://example.invalid/mcp" }, HarnessJson.Options),
            fixture.Clock.UtcNow, enabled: true);
        var skillRow = SharedSkill.Create(skillId, teamId, "Historical Skill", null, new string('d', 64), 1, skillBytes.Length, enabled: true, fixture.Clock.UtcNow);
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            write.Add(mcpRow);
            write.Add(skillRow);
            write.Add(SharedSkillFile.Create(skillId, "SKILL.md", Convert.ToBase64String(skillBytes), skillBytes.Length, Convert.ToHexStringLower(SHA256.HashData(skillBytes))));
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }

        Assert.Single((await Admin.GetSharedMcpsAsync(teamId)).Entries);
        Assert.Single((await Admin.GetSharedSkillsAsync(teamId)).Entries);

        using (var old = await SyncAsync(route, unified: null))
        {
            var data = await DataAsync(old);
            Assert.False(data.TryGetProperty("shared_skills", out _));
            Assert.Empty(data.GetProperty("shared_mcp").EnumerateArray());
        }
        using (var modern = await SyncAsync(route, unified: true))
        {
            var data = await DataAsync(modern);
            Assert.Empty(data.GetProperty("shared_skills").EnumerateArray());
            Assert.Empty(data.GetProperty("shared_mcp").EnumerateArray());
        }

        using (var wrongInstance = await BundleAsync(route, skillId, 1, Guid.NewGuid()))
            Assert.Equal(HttpStatusCode.Conflict, wrongInstance.StatusCode);
        using (var anonymous = await fixture.Client.GetAsync(BundlePath(skillId, 1, route.InstanceId)))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using (var retired = await BundleAsync(route, skillId, 1))
        {
            Assert.False(retired.IsSuccessStatusCode);
            using var doc = JsonDocument.Parse(await retired.Content.ReadAsStringAsync());
            Assert.Equal(BusinessErrorCodes.UnsupportedCapability, doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task Extension_mentions_store_immutable_identity_without_waking_same_named_friend()
    {
        var route = await RouteAsync();
        var world = route.World;
        await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        {
            Members = [new() { AgentId = world.Lead.Agent.AgentId, ConnectorId = world.Lead.Connector.ConnectorId }]
        }, fixture.Options());
        var name = world.Lead.Agent.Name;
        var skillDigest = new string('a', 64);
        var mcpDigest = new string('b', 64);
        var skillEntry = new ReceiverExtensionOption { ExtensionId = "local-skill", Kind = "skill", DisplayName = name, DefinitionVersion = skillDigest };
        var mcpEntry = new ReceiverExtensionOption { ExtensionId = "local-mcp", Kind = "mcp", DisplayName = name, DefinitionVersion = mcpDigest };
        using (var sync = await SyncAsync(route, unified: true, Catalog(skillEntry, mcpEntry)))
            Assert.True(sync.IsSuccessStatusCode, await sync.Content.ReadAsStringAsync());

        var skillId = LocalExtensionIds.ComputeId("skill", skillEntry.ExtensionId);
        var mcpId = LocalExtensionIds.ComputeId("mcp", mcpEntry.ExtensionId);
        var legacy = new SendMessageCommand { Body = "Ordinary reference-free synthetic input", ClientMessageId = Guid.NewGuid().ToString("N") };
        Assert.False(JsonSerializer.SerializeToElement(legacy, HarnessJson.Options).TryGetProperty("extension_mentions", out _));
        var command = legacy with
        {
            Body = "Use the two explicitly selected synthetic extensions.",
            Mentions = [world.Developer.Agent.AgentId],
            ExtensionMentions =
            [
                new() { Kind = "skill", Id = skillId, Version = LocalExtensionIds.DefaultVersion, DefinitionVersion = skillDigest },
                new() { Kind = "mcp", Id = mcpId, Version = LocalExtensionIds.DefaultVersion, DefinitionVersion = mcpDigest }
            ]
        };
        var key = fixture.Options();
        var sent = await Commands.SendMessageAsync(world.Project.ProjectId, command, key);
        Assert.Equal(sent.Data.MessageId, (await Commands.SendMessageAsync(world.Project.ProjectId, command, key)).Data.MessageId);
        var message = (await Queries.GetMessagesAsync(world.Project.ProjectId, null, null)).Items.Single(item => item.MessageId == sent.Data.MessageId);
        Assert.NotNull(message.ExtensionMentions);
        Assert.Equal(2, message.ExtensionMentions.Count);
        Assert.Equal(skillId, Assert.Single(message.ExtensionMentions, item => item.Kind == "skill").Id);
        Assert.Equal(mcpId, Assert.Single(message.ExtensionMentions, item => item.Kind == "mcp").Id);
        Assert.All(message.ExtensionMentions, item => Assert.Equal(name, item.DisplayName));
        Assert.Equal([world.Developer.Agent.AgentId], message.Mentions);
        Assert.Equal(0, await InboxCountAsync(world.Lead, world.Project.ProjectId, sent.Data.MessageId));
        Assert.Equal(1, await InboxCountAsync(world.Developer, world.Project.ProjectId, sent.Data.MessageId));

        // Removing the local skill from Receiver catalog blocks new mentions, while historical snapshot stays intact.
        using (var removed = await SyncAsync(route, unified: true, Catalog(mcpEntry)))
            Assert.True(removed.IsSuccessStatusCode, await removed.Content.ReadAsStringAsync());
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.SendMessageAsync(world.Project.ProjectId,
            command with { ClientMessageId = Guid.NewGuid().ToString("N") }, fixture.Options()));
        var historical = (await Queries.GetMessagesAsync(world.Project.ProjectId, null, null)).Items.Single(item => item.MessageId == sent.Data.MessageId);
        Assert.Equal(LocalExtensionIds.DefaultVersion, Assert.Single(historical.ExtensionMentions!, item => item.Kind == "skill").Version);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Legacy_desktop_context_omits_new_fields_even_inside_nested_message_dtos(bool receiverGroupWorkflowHeader)
    {
        var route = await RouteAsync();
        var world = route.World;
        var skillDigest = new string('c', 64);
        var skillEntry = new ReceiverExtensionOption { ExtensionId = "context-skill", Kind = "skill", DisplayName = "Synthetic context skill", DefinitionVersion = skillDigest };
        using (var sync = await SyncAsync(route, unified: true, Catalog(skillEntry)))
            Assert.True(sync.IsSuccessStatusCode, await sync.Content.ReadAsStringAsync());
        var skillId = LocalExtensionIds.ComputeId("skill", skillEntry.ExtensionId);
        var message = (await Commands.SendMessageAsync(world.Project.ProjectId, new SendMessageCommand
        {
            Body = "Synthetic nested context reference", ClientMessageId = Guid.NewGuid().ToString("N"),
            ExtensionMentions = [new() { Kind = "skill", Id = skillId, Version = LocalExtensionIds.DefaultVersion, DefinitionVersion = skillDigest }]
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

    private static ReceiverExtensionCatalog Catalog(params ReceiverExtensionOption[] entries)
    {
        var text = new StringBuilder("receiver-extensions-v1\n1:").Append(entries.Length.ToString(CultureInfo.InvariantCulture)).Append(':');
        foreach (var entry in entries.OrderBy(item => item.ExtensionId, StringComparer.Ordinal))
        {
            Part(entry.ExtensionId);
            Part(entry.Kind);
            Part(entry.DefinitionVersion);
            Part(entry.DisplayName);
            Part(entry.Description ?? string.Empty);
        }
        return new ReceiverExtensionCatalog
        {
            Version = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))),
            ExclusiveSelection = true,
            Entries = entries
        };
        void Part(string value) => text.Append(Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
    }

    private static Task<HttpResponseMessage> SyncAsync(Route route, bool? unified, ReceiverExtensionCatalog? catalog = null) => route.Member.Client.PostAsync("/api/v1/receiver-extensions/sync",
        new StringContent(JsonSerializer.Serialize(new ReceiverExtensionsSync
        { ReceiverInstanceId = route.InstanceId, Catalog = catalog ?? Catalog(), IncludeSharedMcp = true, IncludeUnifiedExtensions = unified }, HarnessJson.Options), Encoding.UTF8, "application/json"));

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
        var mcpConfig = new McpConfiguration { Transport = "http", Url = "https://example.invalid/legacy" };
        var seeded = SharedMcp.Create(Guid.NewGuid(), world.Team.TeamId, "Existing synthetic MCP", null,
            JsonSerializer.Serialize(mcpConfig, HarnessJson.Options), fixture.Clock.UtcNow, enabled: true);
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            write.Add(seeded);
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }
        var mcp = Assert.Single((await admin.GetSharedMcpsAsync(world.Team.TeamId)).Entries);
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
