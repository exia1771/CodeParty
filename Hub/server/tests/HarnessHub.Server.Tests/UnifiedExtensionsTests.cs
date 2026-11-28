using System.Net;
using System.Text;
using System.Text.Json;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class UnifiedExtensionsTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private IAdminService Admin => fixture.GetService<IAdminService>();
    private ICommandService Commands => fixture.GetService<ICommandService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    private static SharedSkillFileInput SkillFile(string path, string content) => new()
    {
        Path = path,
        ContentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(content))
    };

    [Fact]
    public async Task Shared_skill_CRUD_enable_toggle_validation_and_tenant_isolation()
    {
        var teamA = (await Admin.CreateTeamAsync(new CreateTeamCommand { Name = "Unified Team A" }, fixture.Options())).Data;
        var teamB = (await Admin.CreateTeamAsync(new CreateTeamCommand { Name = "Unified Team B" }, fixture.Options())).Data;

        // Invalid bundles rejected: missing SKILL.md, path traversal, case collision.
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.CreateSharedSkillAsync(teamA.TeamId,
            new CreateSharedSkillCommand { DisplayName = "Missing", Files = [SkillFile("README.md", "hi")] }, fixture.Options()));
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.CreateSharedSkillAsync(teamA.TeamId,
            new CreateSharedSkillCommand { DisplayName = "Traversal", Files = [SkillFile("SKILL.md", "ok"), SkillFile("../escape.txt", "bad")] }, fixture.Options()));
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.CreateSharedSkillAsync(teamA.TeamId,
            new CreateSharedSkillCommand { DisplayName = "CaseClash", Files = [SkillFile("SKILL.md", "ok"), SkillFile("skill.md", "dup")] }, fixture.Options()));

        // Reject parent directory segment case conflict and Windows reserved/invalid filenames.
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.CreateSharedSkillAsync(teamA.TeamId, new CreateSharedSkillCommand
        {
            DisplayName = "Dir Case Conflict",
            Files = [SkillFile("SKILL.md", "# Bad"), SkillFile("Ref/a.md", "1"), SkillFile("ref/b.md", "2")]
        }, fixture.Options()));
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.CreateSharedSkillAsync(teamA.TeamId, new CreateSharedSkillCommand
        {
            DisplayName = "Windows Reserved",
            Files = [SkillFile("SKILL.md", "# Bad"), SkillFile("scripts/CON.txt", "1")]
        }, fixture.Options()));
        await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.CreateSharedSkillAsync(teamA.TeamId, new CreateSharedSkillCommand
        {
            DisplayName = "Windows Invalid Char",
            Files = [SkillFile("SKILL.md", "# Bad"), SkillFile("scripts/bad<file>.txt", "1")]
        }, fixture.Options()));

        var created = (await Admin.CreateSharedSkillAsync(teamA.TeamId, new CreateSharedSkillCommand
        {
            DisplayName = "Deploy Guide",
            Description = "Synthetic skill bundle",
            Files = [SkillFile("SKILL.md", "# Deploy"), SkillFile("scripts/check.txt", "ok")]
        }, fixture.Options())).Data;

        Assert.Equal(1, created.Version);
        Assert.True(created.Enabled);
        Assert.Equal($"shared-skill-{created.SkillId:N}-v1", created.ExtensionId);
        Assert.Equal(2, created.FileCount);
        Assert.Equal(64, created.DefinitionVersion.Length);

        // Toggle off keeps definition_version stable while bumping row version for CAS.
        var disabled = (await Admin.SetSharedSkillEnabledAsync(created.SkillId,
            new SetSharedSkillEnabledCommand { ExpectedVersion = 1, Enabled = false }, fixture.Options())).Data;
        Assert.Equal(2, disabled.Version);
        Assert.False(disabled.Enabled);
        Assert.Equal(created.DefinitionVersion, disabled.DefinitionVersion);

        // Team B cannot see Team A's skill.
        Assert.Empty((await Admin.GetSharedSkillsAsync(teamB.TeamId)).Entries);

        // Detail returns files.
        var detail = await Admin.GetSharedSkillAsync(created.SkillId);
        Assert.Equal(2, detail.Files.Count);
        Assert.Contains(detail.Files, f => f.Path == "SKILL.md");

        // Delete succeeds with CAS and removes from catalog.
        var deleted = (await Admin.DeleteSharedSkillAsync(created.SkillId,
            new DeleteSharedSkillCommand { ExpectedVersion = 2 }, fixture.Options())).Data;
        Assert.True(deleted.Ok);
        Assert.Empty((await Admin.GetSharedSkillsAsync(teamA.TeamId)).Entries);
    }

    [Fact]
    public async Task Shared_mcp_enable_toggle_preserves_definition_version()
    {
        var team = (await Admin.CreateTeamAsync(new CreateTeamCommand { Name = "MCP Toggle Team" }, fixture.Options())).Data;
        var created = (await Admin.CreateSharedMcpAsync(team.TeamId, new CreateSharedMcpCommand
        {
            DisplayName = "Docs MCP",
            Description = "HTTP docs",
            Mcp = new McpConfiguration { Transport = "http", Url = "https://example.invalid/docs" }
        }, fixture.Options())).Data;

        Assert.True(created.IsEnabled);
        Assert.NotNull(created.DefinitionVersion);

        var disabled = (await Admin.SetSharedMcpEnabledAsync(created.McpId,
            new SetSharedMcpEnabledCommand { ExpectedVersion = 1, Enabled = false }, fixture.Options())).Data;
        Assert.Equal(2, disabled.Version);
        Assert.False(disabled.IsEnabled);
        Assert.Equal(created.DefinitionVersion, disabled.DefinitionVersion);

        // Legacy UpdateSharedMcpCommand without Enabled must preserve disabled state.
        var updatedWhileDisabled = (await Admin.UpdateSharedMcpAsync(created.McpId, new UpdateSharedMcpCommand
        {
            ExpectedVersion = 2,
            DisplayName = "Docs MCP Renamed",
            Description = "HTTP docs",
            Mcp = new McpConfiguration { Transport = "http", Url = "https://example.invalid/docs" }
        }, fixture.Options())).Data;
        Assert.Equal(3, updatedWhileDisabled.Version);
        Assert.False(updatedWhileDisabled.IsEnabled);

        var reenabled = (await Admin.SetSharedMcpEnabledAsync(created.McpId,
            new SetSharedMcpEnabledCommand { ExpectedVersion = 3, Enabled = true }, fixture.Options())).Data;
        Assert.Equal(4, reenabled.Version);
        Assert.True(reenabled.IsEnabled);
        Assert.Equal(created.DefinitionVersion, reenabled.DefinitionVersion);
    }

    [Fact]
    public async Task Message_extension_mentions_validate_enabled_version_normalize_snapshot_and_never_wake_friends()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var teamId = world.Team.TeamId;
        var projectId = world.Project.ProjectId;
        var mcp = (await Admin.CreateSharedMcpAsync(teamId, new CreateSharedMcpCommand
        {
            DisplayName = "Lead",
            Mcp = new McpConfiguration { Transport = "http", Url = "https://example.invalid/mcp" }
        }, fixture.Options())).Data;
        var skill = (await Admin.CreateSharedSkillAsync(teamId, new CreateSharedSkillCommand
        {
            DisplayName = "Code Review",
            Files = [SkillFile("SKILL.md", "# Review")]
        }, fixture.Options())).Data;

        var send = new SendMessageCommand
        {
            Body = "Check this with extensions",
            ClientMessageId = Guid.NewGuid().ToString("N"),
            ExtensionMentions =
            [
                new MessageExtensionMentionInput { Kind = "mcp", Id = mcp.McpId, Version = mcp.Version, DefinitionVersion = mcp.DefinitionVersion },
                new MessageExtensionMentionInput { Kind = "skill", Id = skill.SkillId, Version = skill.Version, DefinitionVersion = skill.DefinitionVersion }
            ]
        };

        var sent = (await Commands.SendMessageAsync(projectId, send, fixture.Options())).Data;
        var stored = await Queries.GetMessageAsync(projectId, sent.MessageId);
        Assert.Empty(stored.Mentions);
        Assert.NotNull(stored.ExtensionMentions);
        Assert.Equal(2, stored.ExtensionMentions!.Count);
        Assert.Equal("Lead", stored.ExtensionMentions[0].DisplayName);
        Assert.Equal(mcp.ExtensionId, stored.ExtensionMentions[0].ExtensionId);
        Assert.Equal("Code Review", stored.ExtensionMentions[1].DisplayName);
        Assert.Equal(skill.ExtensionId, stored.ExtensionMentions[1].ExtensionId);

        // Disabling the skill blocks new mentions of it, while historical message keeps its immutable snapshot.
        _ = await Admin.SetSharedSkillEnabledAsync(skill.SkillId,
            new SetSharedSkillEnabledCommand { ExpectedVersion = skill.Version, Enabled = false }, fixture.Options());

        var staleSend = new SendMessageCommand
        {
            Body = "Try disabled skill",
            ClientMessageId = Guid.NewGuid().ToString("N"),
            ExtensionMentions =
            [
                new MessageExtensionMentionInput { Kind = "skill", Id = skill.SkillId, Version = skill.Version }
            ]
        };
        var conflict = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.SendMessageAsync(projectId, staleSend, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, conflict.Code);

        var historical = await Queries.GetMessageAsync(projectId, sent.MessageId);
        Assert.Equal(2, historical.ExtensionMentions!.Count);
    }

    [Fact]
    public async Task Meta_negotiates_unified_extensions_only_on_opt_in_header()
    {
        using var legacy = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta");
        using var legacyResponse = await fixture.Client.SendAsync(legacy);
        Assert.Equal(HttpStatusCode.OK, legacyResponse.StatusCode);
        using (var doc = JsonDocument.Parse(await legacyResponse.Content.ReadAsStringAsync()))
        {
            var entries = doc.RootElement.GetProperty("data").GetProperty("entries");
            Assert.False(entries.TryGetProperty("unified_extensions", out _));
            Assert.False(entries.TryGetProperty("message_extension_mentions", out _));
        }

        using var modern = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta");
        modern.Headers.Add(DesktopProtocol.UnifiedExtensionsHeader, DesktopProtocol.Version);
        using var modernResponse = await fixture.Client.SendAsync(modern);
        Assert.Equal(HttpStatusCode.OK, modernResponse.StatusCode);
        using (var doc = JsonDocument.Parse(await modernResponse.Content.ReadAsStringAsync()))
        {
            var entries = doc.RootElement.GetProperty("data").GetProperty("entries");
            Assert.True(entries.GetProperty("unified_extensions").GetBoolean());
            Assert.True(entries.GetProperty("message_extension_mentions").GetBoolean());
        }
    }
}
