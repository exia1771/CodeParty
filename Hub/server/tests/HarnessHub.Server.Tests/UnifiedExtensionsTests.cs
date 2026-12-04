using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Attachments;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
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

    private static ReceiverExtensionCatalog BuildCatalog(params ReceiverExtensionOption[] entries)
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

    private async Task<Guid> ReportAndSyncLocalCatalogAsync(
        Member member,
        Guid projectId,
        Guid membershipId,
        ReceiverExtensionCatalog catalog,
        Guid? existingInstanceId = null)
    {
        var instanceId = existingInstanceId ?? Guid.NewGuid();
        var now = fixture.Clock.UtcNow;
        if (existingInstanceId is null)
        {
            var report = new ReceiverReportCommand
            {
                MembershipId = membershipId,
                InstallationId = Guid.NewGuid(),
                ReceiverInstanceId = instanceId,
                InstanceStartedAt = now,
                Seq = 1,
                TtlSeconds = 90,
                Receiver = new ReceiverIdentity { Implementation = "local-ext-test", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
                Capabilities = new Dictionary<string, ReceiverCapability> { [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" } },
                Session = "ready",
                Activity = ReceiverActivities.Idle,
                ActivitySince = now,
                Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
                Workspace = new ReceiverWorkspaceReport { Generation = 0, State = "ready", ActualPath = "D:\\local-ext-workspace", HostName = "local-host", PathKind = "windows" }
            };
            using var reportRes = await fixture.PostCommandRawAsync(member.Client, projectId, CommandOperations.ReceiversReport,
                JsonSerializer.SerializeToElement(report, HarnessJson.Options), ReceiverKeys.Report(instanceId, 1));
            Assert.True(reportRes.IsSuccessStatusCode, await reportRes.Content.ReadAsStringAsync());
        }

        using var syncRes = await member.Client.PostAsync("/api/v1/receiver-extensions/sync",
            new StringContent(JsonSerializer.Serialize(new ReceiverExtensionsSync
            {
                ReceiverInstanceId = instanceId,
                Catalog = catalog,
                IncludeSharedMcp = true,
                IncludeUnifiedExtensions = true
            }, HarnessJson.Options), Encoding.UTF8, "application/json"));
        Assert.True(syncRes.IsSuccessStatusCode, await syncRes.Content.ReadAsStringAsync());
        return instanceId;
    }

    [Fact]
    public async Task Shared_skill_write_paths_and_bundle_download_are_retired_while_historical_reads_stay_compatible()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var teamA = world.Team;
        var teamB = (await Admin.CreateTeamAsync(new CreateTeamCommand { Name = "Unified Team B" }, fixture.Options())).Data;

        var create = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Admin.CreateSharedSkillAsync(teamA.TeamId, new CreateSharedSkillCommand
        {
            DisplayName = "Deploy Guide",
            Description = "Synthetic skill bundle",
            Files = [SkillFile("SKILL.md", "# Deploy"), SkillFile("scripts/check.txt", "ok")]
        }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.UnsupportedCapability, create.Code);
        Assert.Empty((await Admin.GetSharedSkillsAsync(teamA.TeamId)).Entries);

        // Seed a historical SharedSkill directly in storage to prove read-only compatibility and tenant isolation.
        var skillId = Guid.NewGuid();
        var skillMdBytes = Encoding.UTF8.GetBytes("# Historical Deploy");
        var checkBytes = Encoding.UTF8.GetBytes("ok");
        var defVersion = new string('d', 64);
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            write.Add(SharedSkill.Create(skillId, teamA.TeamId, "Historical Deploy Guide", "Legacy bundle", defVersion, 2, skillMdBytes.Length + checkBytes.Length, true, fixture.Clock.UtcNow));
            write.Add(SharedSkillFile.Create(skillId, "SKILL.md", Convert.ToBase64String(skillMdBytes), skillMdBytes.Length, Convert.ToHexStringLower(SHA256.HashData(skillMdBytes))));
            write.Add(SharedSkillFile.Create(skillId, "scripts/check.txt", Convert.ToBase64String(checkBytes), checkBytes.Length, Convert.ToHexStringLower(SHA256.HashData(checkBytes))));
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }

        // Team A reads historical skill & files; Team B cannot see Team A's historical skill.
        var listed = Assert.Single((await Admin.GetSharedSkillsAsync(teamA.TeamId)).Entries);
        Assert.Equal(skillId, listed.SkillId);
        Assert.Equal(defVersion, listed.DefinitionVersion);
        Assert.Empty((await Admin.GetSharedSkillsAsync(teamB.TeamId)).Entries);
        var detail = await Admin.GetSharedSkillAsync(skillId);
        Assert.Equal(2, detail.Files.Count);
        Assert.Contains(detail.Files, f => f.Path == "SKILL.md");

        // All write operations fail with UNSUPPORTED_CAPABILITY without mutating historical data.
        foreach (var retiredWrite in new Func<Task>[]
        {
            () => Admin.UpdateSharedSkillAsync(skillId, new UpdateSharedSkillCommand { ExpectedVersion = 1, DisplayName = "Renamed", Files = [SkillFile("SKILL.md", "# Changed")] }, fixture.Options()),
            () => Admin.SetSharedSkillEnabledAsync(skillId, new SetSharedSkillEnabledCommand { ExpectedVersion = 1, Enabled = false }, fixture.Options()),
            () => Admin.DeleteSharedSkillAsync(skillId, new DeleteSharedSkillCommand { ExpectedVersion = 1 }, fixture.Options())
        })
        {
            var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(retiredWrite);
            Assert.Equal(BusinessErrorCodes.UnsupportedCapability, error.Code);
        }

        // Receiver bundle download is retired (returns UNSUPPORTED_CAPABILITY after auth + live-lease check).
        var invited = (await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        {
            Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }]
        }, fixture.Options())).Data;
        var membershipId = invited.Members.Single(item => item.AgentId == world.Developer.Agent.AgentId).MembershipId;
        var instanceId = await ReportAndSyncLocalCatalogAsync(world.Developer, world.Project.ProjectId, membershipId, BuildCatalog());

        using (var anonymous = await fixture.Client.GetAsync($"/api/v1/receiver-shared-skills/{skillId}/bundle?version=1&receiver_instance_id={instanceId}"))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using (var wrongLease = await world.Developer.Client.GetAsync($"/api/v1/receiver-shared-skills/{skillId}/bundle?version=1&receiver_instance_id={Guid.NewGuid()}"))
            Assert.Equal(HttpStatusCode.Conflict, wrongLease.StatusCode);
        using (var retiredBundle = await world.Developer.Client.GetAsync($"/api/v1/receiver-shared-skills/{skillId}/bundle?version=1&receiver_instance_id={instanceId}"))
        {
            Assert.False(retiredBundle.IsSuccessStatusCode);
            using var doc = JsonDocument.Parse(await retiredBundle.Content.ReadAsStringAsync());
            Assert.Equal(BusinessErrorCodes.UnsupportedCapability, doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task Local_installed_extension_mentions_disambiguate_by_digest_and_enforce_project_branch_and_active_scope()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var members = (await Admin.InviteProjectMembersAsync(projectId, new InviteProjectMembersCommand
        {
            Members =
            [
                new InviteMemberSelection { AgentId = world.Lead.Agent.AgentId, ConnectorId = world.Lead.Connector.ConnectorId },
                new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }
            ]
        }, fixture.Options())).Data.Members;
        var leadMembership = members.Single(item => item.AgentId == world.Lead.Agent.AgentId).MembershipId;
        var devMembership = members.Single(item => item.AgentId == world.Developer.Agent.AgentId).MembershipId;

        var digestA = new string('a', 64);
        var digestB = new string('b', 64);
        var skillDigest = new string('c', 64);
        await ReportAndSyncLocalCatalogAsync(world.Lead, projectId, leadMembership, BuildCatalog(
            new ReceiverExtensionOption { ExtensionId = "docs", Kind = "mcp", DisplayName = "Docs (Lead)", DefinitionVersion = digestA }));
        await ReportAndSyncLocalCatalogAsync(world.Developer, projectId, devMembership, BuildCatalog(
            new ReceiverExtensionOption { ExtensionId = "docs", Kind = "mcp", DisplayName = "Docs (Dev)", DefinitionVersion = digestB },
            new ReceiverExtensionOption { ExtensionId = "review-skill", Kind = "skill", DisplayName = "Code Review", DefinitionVersion = skillDigest }));

        var docsId = LocalExtensionIds.ComputeId("mcp", "docs");
        var skillId = LocalExtensionIds.ComputeId("skill", "review-skill");

        // Same (kind, extension_id) on two Receivers with different digests resolves unambiguously by exact definition_version.
        var clientKey = Guid.NewGuid().ToString("N");
        var sendA = new SendMessageCommand
        {
            Body = "Use Lead docs digest",
            ClientMessageId = clientKey,
            ExtensionMentions =
            [
                new MessageExtensionMentionInput { Kind = "mcp", Id = docsId, Version = LocalExtensionIds.DefaultVersion, DefinitionVersion = digestA }
            ]
        };
        var optKey = fixture.Options();
        var msgA = (await Commands.SendMessageAsync(projectId, sendA, optKey)).Data;
        var storedA = await Queries.GetMessageAsync(projectId, msgA.MessageId);
        var mentionA = Assert.Single(storedA.ExtensionMentions!);
        Assert.Equal("Docs (Lead)", mentionA.DisplayName);
        Assert.Equal("docs", mentionA.ExtensionId);
        Assert.Equal(digestA, mentionA.DefinitionVersion);
        Assert.Equal(LocalExtensionIds.DefaultVersion, mentionA.Version);

        // Idempotent replay with exact same definition_version succeeds; changing definition_version on same key fails IdempotencyConflict.
        Assert.Equal(msgA.MessageId, (await Commands.SendMessageAsync(projectId, sendA, optKey)).Data.MessageId);
        var conflict = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.SendMessageAsync(projectId, sendA with
        {
            ExtensionMentions = [new MessageExtensionMentionInput { Kind = "mcp", Id = docsId, Version = LocalExtensionIds.DefaultVersion, DefinitionVersion = digestB }]
        }, optKey));
        Assert.Equal(BusinessErrorCodes.IdempotencyConflict, conflict.Code);

        var msgB = (await Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = "Use Dev docs digest",
            ClientMessageId = Guid.NewGuid().ToString("N"),
            ExtensionMentions =
            [
                new MessageExtensionMentionInput { Kind = "mcp", Id = docsId, Version = LocalExtensionIds.DefaultVersion, DefinitionVersion = digestB }
            ]
        }, fixture.Options())).Data;
        var mentionB = Assert.Single((await Queries.GetMessageAsync(projectId, msgB.MessageId)).ExtensionMentions!);
        Assert.Equal("Docs (Dev)", mentionB.DisplayName);
        Assert.Equal(digestB, mentionB.DefinitionVersion);

        // Missing or malformed definition_version fails ValidationError; wrong digest or non-1 version fails VersionConflict.
        var missingDigest = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = "Missing digest",
            ClientMessageId = Guid.NewGuid().ToString("N"),
            ExtensionMentions = [new MessageExtensionMentionInput { Kind = "mcp", Id = docsId, Version = 1 }]
        }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, missingDigest.Code);

        var badDigest = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = "Bad digest",
            ClientMessageId = Guid.NewGuid().ToString("N"),
            ExtensionMentions = [new MessageExtensionMentionInput { Kind = "mcp", Id = docsId, Version = 1, DefinitionVersion = "not-a-sha256" }]
        }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, badDigest.Code);

        var wrongDigest = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = "Wrong digest",
            ClientMessageId = Guid.NewGuid().ToString("N"),
            ExtensionMentions = [new MessageExtensionMentionInput { Kind = "mcp", Id = docsId, Version = 1, DefinitionVersion = new string('f', 64) }]
        }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, wrongDigest.Code);

        var wrongVersion = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = "Wrong version",
            ClientMessageId = Guid.NewGuid().ToString("N"),
            ExtensionMentions = [new MessageExtensionMentionInput { Kind = "mcp", Id = docsId, Version = 2, DefinitionVersion = digestA }]
        }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, wrongVersion.Code);

        // Extensions from another project cannot be mentioned in this project.
        var otherWorld = await fixture.CreateWorldAsync(includeReviewer: false);
        var otherInvited = (await Admin.InviteProjectMembersAsync(otherWorld.Project.ProjectId, new InviteProjectMembersCommand
        {
            Members = [new InviteMemberSelection { AgentId = otherWorld.Developer.Agent.AgentId, ConnectorId = otherWorld.Developer.Connector.ConnectorId }]
        }, fixture.Options())).Data.Members.Single(item => item.AgentId == otherWorld.Developer.Agent.AgentId);
        var foreignDigest = new string('9', 64);
        await ReportAndSyncLocalCatalogAsync(otherWorld.Developer, otherWorld.Project.ProjectId, otherInvited.MembershipId, BuildCatalog(
            new ReceiverExtensionOption { ExtensionId = "foreign-only", Kind = "mcp", DisplayName = "Foreign MCP", DefinitionVersion = foreignDigest }));
        var crossProject = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = "Cross-project mention",
            ClientMessageId = Guid.NewGuid().ToString("N"),
            ExtensionMentions = [new MessageExtensionMentionInput { Kind = "mcp", Id = LocalExtensionIds.ComputeId("mcp", "foreign-only"), Version = 1, DefinitionVersion = foreignDigest }]
        }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, crossProject.Code);

        // Archiving the friend blocks mentioning its local extensions in new messages while preserving historical message snapshots.
        await Admin.UpdateAgentAsync(world.Developer.Agent.AgentId, new UpdateAgentCommand
        {
            Archived = true,
            ExpectedVersion = world.Developer.Agent.Version
        }, fixture.Options());
        var archivedSend = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = "Archived friend skill",
            ClientMessageId = Guid.NewGuid().ToString("N"),
            ExtensionMentions = [new MessageExtensionMentionInput { Kind = "skill", Id = skillId, Version = 1, DefinitionVersion = skillDigest }]
        }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, archivedSend.Code);

        // Historical message still keeps its immutable snapshot.
        var historicalB = await Queries.GetMessageAsync(projectId, msgB.MessageId);
        Assert.Equal("Docs (Dev)", Assert.Single(historicalB.ExtensionMentions!).DisplayName);
    }

    [Fact]
    public async Task Extension_mention_idempotency_replay_preserves_legacy_shared_omitted_digest_and_requires_exact_digest_for_local()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var invited = (await Admin.InviteProjectMembersAsync(projectId, new InviteProjectMembersCommand
        {
            Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }]
        }, fixture.Options())).Data.Members;
        var devMembership = invited.Single(item => item.AgentId == world.Developer.Agent.AgentId).MembershipId;

        // 1) Historical legacy shared-mcp / shared-skill message stored before read-only retirement:
        //    replaying the same client_message_id with a new command idempotency key and omitted definition_version
        //    must continue returning the original message id (while a mismatched non-null digest still conflicts).
        var legacyMcpId = Guid.NewGuid();
        var legacySkillId = Guid.NewGuid();
        var legacyMcpDigest = new string('1', 64);
        var legacySkillDigest = new string('2', 64);
        var legacyMessageId = Guid.NewGuid();
        var legacyClientKey = $"legacy-replay-{Guid.NewGuid():N}";
        const string legacyBody = "Historical shared extension message";
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var project = write.Query<Project>().Single(item => item.Id == projectId);
            var historical = Message.Create(
                legacyMessageId, projectId, "test-admin", null, null, null, null,
                legacyBody, [], legacyClientKey, fixture.Clock.UtcNow, authorKind: MessageAuthorKinds.User);
            historical.PlaceInBranch(project.ActiveBranchId);
            historical.ReferenceExtensions(JsonSerializer.Serialize(new[]
            {
                new MessageExtensionMentionView
                {
                    Kind = "mcp",
                    Id = legacyMcpId,
                    Version = 2,
                    ExtensionId = $"shared-mcp-{legacyMcpId:N}-v2",
                    DisplayName = "Legacy Shared MCP",
                    DefinitionVersion = legacyMcpDigest
                },
                new MessageExtensionMentionView
                {
                    Kind = "skill",
                    Id = legacySkillId,
                    Version = 1,
                    ExtensionId = $"shared-skill-{legacySkillId:N}-v1",
                    DisplayName = "Legacy Shared Skill",
                    DefinitionVersion = legacySkillDigest
                }
            }, HarnessJson.Options));
            write.Add(historical);
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }

        var legacyOmittedDigestReplay = (await Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = legacyBody,
            ClientMessageId = legacyClientKey,
            ExtensionMentions =
            [
                new MessageExtensionMentionInput { Kind = "mcp", Id = legacyMcpId, Version = 2, DefinitionVersion = null },
                new MessageExtensionMentionInput { Kind = "skill", Id = legacySkillId, Version = 1, DefinitionVersion = null }
            ]
        }, fixture.Options())).Data;
        Assert.Equal(legacyMessageId, legacyOmittedDigestReplay.MessageId);

        var legacyExactDigestReplay = (await Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = legacyBody,
            ClientMessageId = legacyClientKey,
            ExtensionMentions =
            [
                new MessageExtensionMentionInput { Kind = "mcp", Id = legacyMcpId, Version = 2, DefinitionVersion = legacyMcpDigest },
                new MessageExtensionMentionInput { Kind = "skill", Id = legacySkillId, Version = 1, DefinitionVersion = legacySkillDigest }
            ]
        }, fixture.Options())).Data;
        Assert.Equal(legacyMessageId, legacyExactDigestReplay.MessageId);

        var legacyWrongDigestReplay = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = legacyBody,
            ClientMessageId = legacyClientKey,
            ExtensionMentions =
            [
                new MessageExtensionMentionInput { Kind = "mcp", Id = legacyMcpId, Version = 2, DefinitionVersion = new string('9', 64) },
                new MessageExtensionMentionInput { Kind = "skill", Id = legacySkillId, Version = 1, DefinitionVersion = legacySkillDigest }
            ]
        }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.IdempotencyConflict, legacyWrongDigestReplay.Code);

        // 2) New local @ message: exact digest replay succeeds even with a fresh command idempotency key,
        //    whereas omitting definition_version OR sending a different digest fails with IDEMPOTENCY_CONFLICT.
        var localDigest = new string('a', 64);
        var localOtherDigest = new string('b', 64);
        var localEntry = new ReceiverExtensionOption { ExtensionId = "docs", Kind = "mcp", DisplayName = "Docs", DefinitionVersion = localDigest };
        await ReportAndSyncLocalCatalogAsync(world.Developer, projectId, devMembership, BuildCatalog(localEntry));
        var localId = LocalExtensionIds.ComputeId("mcp", localEntry.ExtensionId);
        var localClientKey = $"local-replay-{Guid.NewGuid():N}";
        const string localBody = "New local extension message";

        var sentLocal = (await Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = localBody,
            ClientMessageId = localClientKey,
            ExtensionMentions =
            [
                new MessageExtensionMentionInput { Kind = "mcp", Id = localId, Version = LocalExtensionIds.DefaultVersion, DefinitionVersion = localDigest }
            ]
        }, fixture.Options())).Data;

        var localExactReplay = (await Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = localBody,
            ClientMessageId = localClientKey,
            ExtensionMentions =
            [
                new MessageExtensionMentionInput { Kind = "mcp", Id = localId, Version = LocalExtensionIds.DefaultVersion, DefinitionVersion = localDigest }
            ]
        }, fixture.Options())).Data;
        Assert.Equal(sentLocal.MessageId, localExactReplay.MessageId);

        var localOmittedDigestReplay = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = localBody,
            ClientMessageId = localClientKey,
            ExtensionMentions =
            [
                new MessageExtensionMentionInput { Kind = "mcp", Id = localId, Version = LocalExtensionIds.DefaultVersion, DefinitionVersion = null }
            ]
        }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.IdempotencyConflict, localOmittedDigestReplay.Code);

        var localWrongDigestReplay = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = localBody,
            ClientMessageId = localClientKey,
            ExtensionMentions =
            [
                new MessageExtensionMentionInput { Kind = "mcp", Id = localId, Version = LocalExtensionIds.DefaultVersion, DefinitionVersion = localOtherDigest }
            ]
        }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.IdempotencyConflict, localWrongDigestReplay.Code);
    }

    [Fact]
    public async Task Message_extension_mentions_validate_local_catalog_normalize_snapshot_and_never_wake_friends()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var invited = (await Admin.InviteProjectMembersAsync(projectId, new InviteProjectMembersCommand
        {
            Members =
            [
                new InviteMemberSelection { AgentId = world.Lead.Agent.AgentId, ConnectorId = world.Lead.Connector.ConnectorId },
                new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }
            ]
        }, fixture.Options())).Data.Members;
        var devMembership = invited.Single(item => item.AgentId == world.Developer.Agent.AgentId).MembershipId;

        var mcpDigest = new string('1', 64);
        var skillDigest = new string('2', 64);
        var mcpEntry = new ReceiverExtensionOption { ExtensionId = "lead-mcp", Kind = "mcp", DisplayName = "Lead", DefinitionVersion = mcpDigest };
        var skillEntry = new ReceiverExtensionOption { ExtensionId = "code-review", Kind = "skill", DisplayName = "Code Review", DefinitionVersion = skillDigest };
        var instanceId = await ReportAndSyncLocalCatalogAsync(world.Developer, projectId, devMembership, BuildCatalog(mcpEntry, skillEntry));

        var mcpId = LocalExtensionIds.ComputeId("mcp", mcpEntry.ExtensionId);
        var skillId = LocalExtensionIds.ComputeId("skill", skillEntry.ExtensionId);

        var send = new SendMessageCommand
        {
            Body = "Check this with extensions",
            ClientMessageId = Guid.NewGuid().ToString("N"),
            ExtensionMentions =
            [
                new MessageExtensionMentionInput { Kind = "mcp", Id = mcpId, Version = LocalExtensionIds.DefaultVersion, DefinitionVersion = mcpDigest },
                new MessageExtensionMentionInput { Kind = "skill", Id = skillId, Version = LocalExtensionIds.DefaultVersion, DefinitionVersion = skillDigest }
            ]
        };

        var sent = (await Commands.SendMessageAsync(projectId, send, fixture.Options())).Data;
        var stored = await Queries.GetMessageAsync(projectId, sent.MessageId);
        Assert.Empty(stored.Mentions);
        Assert.NotNull(stored.ExtensionMentions);
        Assert.Equal(2, stored.ExtensionMentions!.Count);
        Assert.Equal("Lead", stored.ExtensionMentions[0].DisplayName);
        Assert.Equal("lead-mcp", stored.ExtensionMentions[0].ExtensionId);
        Assert.Equal("Code Review", stored.ExtensionMentions[1].DisplayName);
        Assert.Equal("code-review", stored.ExtensionMentions[1].ExtensionId);

        // Removing the skill from Receiver's local catalog blocks new mentions of it, while historical message keeps its immutable snapshot.
        await ReportAndSyncLocalCatalogAsync(world.Developer, projectId, devMembership, BuildCatalog(mcpEntry), instanceId);

        var staleSend = new SendMessageCommand
        {
            Body = "Try removed skill",
            ClientMessageId = Guid.NewGuid().ToString("N"),
            ExtensionMentions =
            [
                new MessageExtensionMentionInput { Kind = "skill", Id = skillId, Version = LocalExtensionIds.DefaultVersion, DefinitionVersion = skillDigest }
            ]
        };
        var conflict = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.SendMessageAsync(projectId, staleSend, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, conflict.Code);

        var historical = await Queries.GetMessageAsync(projectId, sent.MessageId);
        Assert.Equal(2, historical.ExtensionMentions!.Count);
    }

    [Fact]
    public async Task Meta_negotiates_unified_extensions_only_on_opt_in_header_and_disables_receiver_shared_mcp()
    {
        using var legacy = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta");
        using var legacyResponse = await fixture.Client.SendAsync(legacy);
        Assert.Equal(HttpStatusCode.OK, legacyResponse.StatusCode);
        using (var doc = JsonDocument.Parse(await legacyResponse.Content.ReadAsStringAsync()))
        {
            var entries = doc.RootElement.GetProperty("data").GetProperty("entries");
            Assert.True(entries.GetProperty("receiver_extensions").GetBoolean());
            Assert.False(entries.GetProperty("receiver_shared_mcp").GetBoolean());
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
            Assert.True(entries.GetProperty("receiver_extensions").GetBoolean());
            Assert.False(entries.GetProperty("receiver_shared_mcp").GetBoolean());
            Assert.True(entries.GetProperty("unified_extensions").GetBoolean());
            Assert.True(entries.GetProperty("message_extension_mentions").GetBoolean());
        }
    }

    [Fact]
    public async Task Builtin_extension_mentions_validate_coexist_with_same_named_skill_and_classify_author_kind()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var invited = (await Admin.InviteProjectMembersAsync(projectId, new InviteProjectMembersCommand
        {
            Members =
            [
                new InviteMemberSelection { AgentId = world.Lead.Agent.AgentId, ConnectorId = world.Lead.Connector.ConnectorId },
                new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }
            ]
        }, fixture.Options())).Data.Members;
        var devMembership = invited.Single(item => item.AgentId == world.Developer.Agent.AgentId).MembershipId;

        // A local Receiver skill with the same display name keeps its own skill identity distinct from the built-in entry.
        var localSameNameDigest = new string('e', 64);
        var localSameNameEntry = new ReceiverExtensionOption
        {
            ExtensionId = "custom-html-preview",
            Kind = "skill",
            DisplayName = BuiltinExtensions.All[0].ZhDisplayName,
            DefinitionVersion = localSameNameDigest
        };
        await ReportAndSyncLocalCatalogAsync(world.Developer, projectId, devMembership, BuildCatalog(localSameNameEntry));
        var localSameNameId = LocalExtensionIds.ComputeId("skill", localSameNameEntry.ExtensionId);

        var sentBuiltin = (await Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = "把 ./site 发布为 HTML 文件预览",
            ClientMessageId = Guid.NewGuid().ToString("N"),
            ExtensionMentions =
            [
                new MessageExtensionMentionInput
                {
                    Kind = BuiltinExtensions.Kind,
                    Id = BuiltinExtensions.WebArtifactsId,
                    Version = BuiltinExtensions.WebArtifactsVersion,
                    DefinitionVersion = BuiltinExtensions.WebArtifactsDefinitionVersion
                },
                new MessageExtensionMentionInput
                {
                    Kind = "skill",
                    Id = localSameNameId,
                    Version = LocalExtensionIds.DefaultVersion,
                    DefinitionVersion = localSameNameDigest
                }
            ]
        }, fixture.Options())).Data;

        var loaded = await Queries.GetMessageAsync(projectId, sentBuiltin.MessageId);
        Assert.Equal(MessageAuthorKinds.User, loaded.AuthorKind);
        Assert.Null(loaded.AuthorAgentId);
        Assert.Empty(loaded.Mentions);
        Assert.NotNull(loaded.ExtensionMentions);
        Assert.Equal(2, loaded.ExtensionMentions!.Count);
        Assert.Equal(BuiltinExtensions.Kind, loaded.ExtensionMentions[0].Kind);
        Assert.Equal(BuiltinExtensions.WebArtifactsId, loaded.ExtensionMentions[0].Id);
        Assert.Equal(BuiltinExtensions.WebArtifactsExtensionId, loaded.ExtensionMentions[0].ExtensionId);
        Assert.Equal("skill", loaded.ExtensionMentions[1].Kind);
        Assert.Equal(localSameNameId, loaded.ExtensionMentions[1].Id);
        Assert.Equal(localSameNameEntry.ExtensionId, loaded.ExtensionMentions[1].ExtensionId);

        // Built-in validation: unknown id fails validation; stale version/digest fails VersionConflict.
        var unknownBuiltin = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = "Unknown builtin",
            ClientMessageId = Guid.NewGuid().ToString("N"),
            ExtensionMentions = [new() { Kind = BuiltinExtensions.Kind, Id = Guid.NewGuid(), Version = 1 }]
        }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, unknownBuiltin.Code);

        var staleBuiltin = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = "Stale builtin version",
            ClientMessageId = Guid.NewGuid().ToString("N"),
            ExtensionMentions = [new() { Kind = BuiltinExtensions.Kind, Id = BuiltinExtensions.WebArtifactsId, Version = 99 }]
        }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, staleBuiltin.Code);

        const string SharedAcceptanceBody = "把 ./site 发布为网页作品\n\n请把 ./site 发布为网页作品。\n\n验收要求：\n- 生成 .hhweb 网页作品";
        // Same task conversation, identical body with "验收要求：": Hub synthesis ("system") vs direct user command ("user", even with spoofed prefix) vs friend ("friend").
        var scopeId = Guid.NewGuid();
        var rootTaskId = Guid.NewGuid();
        var introId = Guid.NewGuid();
        var resumeId = Guid.NewGuid();
        var unknownId = Guid.NewGuid();
        var leadScopeMembershipId = Guid.Empty;
        await using (var write = await fixture.GetService<IDataSessionFactory>().BeginWriteAsync(CancellationToken.None))
        {
            var group = write.Query<Project>().Single(item => item.Id == projectId);
            var scope = Project.CreateTaskConversation(scopeId, group, rootTaskId, "把 ./site 发布为网页作品", "Synthetic historical delegation", "/synthetic-task-workspace", fixture.Clock.UtcNow);
            write.Add(scope);
            write.Add(TaskItem.Create(rootTaskId, scopeId, null, rootTaskId, "把 ./site 发布为网页作品", "Synthetic description", ["生成 .hhweb 网页作品"], world.Developer.Agent.AgentId, TaskState.Ready, Array.Empty<TaskCheckDefinition>(), "test-admin", fixture.Clock.UtcNow));
            var devMember = ProjectMember.Create(scopeId, world.Developer.Agent.AgentId, fixture.Clock.UtcNow, "test-admin");
            devMember.SelectParticipationConnector(world.Developer.Connector.ConnectorId);
            write.Add(devMember);
            write.Query<Connector>().Single(item => item.Id == world.Developer.Connector.ConnectorId).AddProject(scopeId);
            var leadMember = ProjectMember.Create(scopeId, world.Lead.Agent.AgentId, fixture.Clock.UtcNow, "test-admin");
            leadMember.SelectParticipationConnector(world.Lead.Connector.ConnectorId);
            leadScopeMembershipId = leadMember.MembershipId;
            write.Add(leadMember);
            write.Query<Connector>().Single(item => item.Id == world.Lead.Connector.ConnectorId).AddProject(scopeId);
            var intro = Message.Create(introId, scopeId, "test-admin", null, null, null, rootTaskId, SharedAcceptanceBody, [world.Developer.Agent.AgentId], $"task-introduction:{rootTaskId:N}", fixture.Clock.UtcNow, authorKind: MessageAuthorKinds.System);
            intro.PlaceInBranch(scope.ActiveBranchId);
            write.Add(intro);
            var resume = Message.Create(resumeId, scopeId, "test-admin", null, null, null, rootTaskId, "继续刚才暂停的工作。", [world.Developer.Agent.AgentId], $"resume-stop:{Guid.NewGuid():N}", fixture.Clock.UtcNow, authorKind: MessageAuthorKinds.System);
            resume.PlaceInBranch(scope.ActiveBranchId);
            write.Add(resume);
            // Historical / unattributed row with no creation-time author_kind keeps unknown (null) even if client_message_id resembles a system prefix.
            var unknown = Message.Create(unknownId, scopeId, "test-admin", null, null, null, rootTaskId, SharedAcceptanceBody, [world.Developer.Agent.AgentId], "resume-stop:legacy-untracked", fixture.Clock.UtcNow);
            unknown.PlaceInBranch(scope.ActiveBranchId);
            write.Add(unknown);
            await write.SaveChangesAsync(CancellationToken.None);
            await write.CommitAsync(CancellationToken.None);
        }

        var builtinOnlyInput = new[]
        {
            new MessageExtensionMentionInput
            {
                Kind = BuiltinExtensions.Kind,
                Id = BuiltinExtensions.WebArtifactsId,
                Version = BuiltinExtensions.WebArtifactsVersion,
                DefinitionVersion = BuiltinExtensions.WebArtifactsDefinitionVersion
            }
        };

        var taskUserSend = (await Commands.SendMessageAsync(scopeId, new SendMessageCommand
        {
            Body = SharedAcceptanceBody,
            ClientMessageId = Guid.NewGuid().ToString("N"),
            ExtensionMentions = builtinOnlyInput
        }, fixture.Options())).Data;

        // Caller-supplied client_message_id prefixes (including legal keys like "client-note-review" vs "resume-stop:client-note-review") never alter creation origin.
        var ordinaryNoteSend = (await Commands.SendMessageAsync(scopeId, new SendMessageCommand
        {
            Body = "Synthetic meeting notes.",
            ClientMessageId = "client-note-review"
        }, fixture.Options())).Data;
        var legalPrefixedNoteSend = (await Commands.SendMessageAsync(scopeId, new SendMessageCommand
        {
            Body = "Synthetic meeting notes.",
            ClientMessageId = "resume-stop:client-note-review"
        }, fixture.Options())).Data;
        var spoofedUserIntroPrefixSend = (await Commands.SendMessageAsync(scopeId, new SendMessageCommand
        {
            Body = SharedAcceptanceBody,
            ClientMessageId = $"task-introduction:{Guid.NewGuid():N}",
            ExtensionMentions = builtinOnlyInput
        }, fixture.Options())).Data;
        var spoofedUserResumePrefixSend = (await Commands.SendMessageAsync(scopeId, new SendMessageCommand
        {
            Body = SharedAcceptanceBody,
            ClientMessageId = $"resume-stop:{Guid.NewGuid():N}"
        }, fixture.Options())).Data;
        var spoofedUserRequestPrefixSend = (await Commands.SendMessageAsync(scopeId, new SendMessageCommand
        {
            Body = SharedAcceptanceBody,
            ClientMessageId = $"task-request:{Guid.NewGuid():N}"
        }, fixture.Options())).Data;

        var friendSend = await fixture.SendCommandAsync<SendMessageResult>(
            world.Lead.Client,
            scopeId,
            CommandOperations.MessagesSend,
            new SendMessageCommand
            {
                Body = SharedAcceptanceBody,
                ClientMessageId = $"task-introduction:{Guid.NewGuid():N}",
                Mentions = [world.Developer.Agent.AgentId],
                MembershipId = leadScopeMembershipId
            });

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Message.Create(Guid.NewGuid(), scopeId, "test-admin", null, null, null, null, "invalid origin", [], Guid.NewGuid().ToString("N"), fixture.Clock.UtcNow, authorKind: "spoofed"));

        async Task<JsonDocument> GetOptedInApiAsync(string path)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, path);
            req.Headers.Add(DesktopProtocol.BuiltinExtensionMentionsHeader, DesktopProtocol.Version);
            using var res = await world.Developer.Client.SendAsync(req);
            res.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        }

        // Opted-in Receiver HTTP GET /messages/{id} projects user / system / friend and omits author_kind on unknown rows.
        foreach (var userMessageId in new[]
        {
            taskUserSend.MessageId, ordinaryNoteSend.MessageId, legalPrefixedNoteSend.MessageId,
            spoofedUserIntroPrefixSend.MessageId, spoofedUserResumePrefixSend.MessageId, spoofedUserRequestPrefixSend.MessageId
        })
        {
            using var doc = await GetOptedInApiAsync($"/api/v1/projects/{scopeId}/messages/{userMessageId}");
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal(rootTaskId, data.GetProperty("task_id").GetGuid());
            Assert.Equal(JsonValueKind.Null, data.GetProperty("author_agent_id").ValueKind);
            Assert.Equal(MessageAuthorKinds.User, data.GetProperty("author_kind").GetString());
        }
        using (var introHttp = await GetOptedInApiAsync($"/api/v1/projects/{scopeId}/messages/{introId}"))
        {
            var data = introHttp.RootElement.GetProperty("data");
            Assert.Equal(rootTaskId, data.GetProperty("task_id").GetGuid());
            Assert.Equal(JsonValueKind.Null, data.GetProperty("author_agent_id").ValueKind);
            Assert.Equal(MessageAuthorKinds.System, data.GetProperty("author_kind").GetString());
        }
        using (var resumeHttp = await GetOptedInApiAsync($"/api/v1/projects/{scopeId}/messages/{resumeId}"))
        {
            var data = resumeHttp.RootElement.GetProperty("data");
            Assert.Equal(JsonValueKind.Null, data.GetProperty("author_agent_id").ValueKind);
            Assert.Equal(MessageAuthorKinds.System, data.GetProperty("author_kind").GetString());
        }
        using (var friendHttp = await GetOptedInApiAsync($"/api/v1/projects/{scopeId}/messages/{friendSend.Data.MessageId}"))
        {
            var data = friendHttp.RootElement.GetProperty("data");
            Assert.Equal(world.Lead.Agent.AgentId, data.GetProperty("author_agent_id").GetGuid());
            Assert.Equal(MessageAuthorKinds.Friend, data.GetProperty("author_kind").GetString());
        }
        using (var unknownHttp = await GetOptedInApiAsync($"/api/v1/projects/{scopeId}/messages/{unknownId}"))
        {
            var data = unknownHttp.RootElement.GetProperty("data");
            Assert.Equal(JsonValueKind.Null, data.GetProperty("author_agent_id").ValueKind);
            Assert.False(data.TryGetProperty("author_kind", out _));
        }

        // Opted-in history list /api/v1/projects/{scopeId}/messages projects all 4 origins consistently.
        using (var optedInList = await GetOptedInApiAsync($"/api/v1/projects/{scopeId}/messages"))
        {
            var byId = optedInList.RootElement.GetProperty("data").GetProperty("items").EnumerateArray()
                .ToDictionary(item => item.GetProperty("message_id").GetGuid());
            Assert.Equal(MessageAuthorKinds.User, byId[taskUserSend.MessageId].GetProperty("author_kind").GetString());
            Assert.Equal(MessageAuthorKinds.User, byId[ordinaryNoteSend.MessageId].GetProperty("author_kind").GetString());
            Assert.Equal(MessageAuthorKinds.User, byId[legalPrefixedNoteSend.MessageId].GetProperty("author_kind").GetString());
            Assert.Equal(MessageAuthorKinds.System, byId[introId].GetProperty("author_kind").GetString());
            Assert.Equal(MessageAuthorKinds.Friend, byId[friendSend.Data.MessageId].GetProperty("author_kind").GetString());
            Assert.False(byId[unknownId].TryGetProperty("author_kind", out _));
        }

        // Inbox event payload shares the exact same persisted origin across ordinary, prefixed-user, and friend sends.
        using (var inboxRes = await world.Developer.Client.GetAsync($"/api/v1/projects/{scopeId}/inbox?after=0"))
        {
            inboxRes.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await inboxRes.Content.ReadAsStringAsync());
            var items = doc.RootElement.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
            foreach (var userMessageId in new[] { taskUserSend.MessageId, ordinaryNoteSend.MessageId, legalPrefixedNoteSend.MessageId, spoofedUserIntroPrefixSend.MessageId })
            {
                var userEvent = items.Single(item => item.GetProperty("entity_id").GetGuid() == userMessageId);
                using var userPayload = JsonDocument.Parse(userEvent.GetProperty("payload").GetString()!);
                Assert.Equal(MessageAuthorKinds.User, userPayload.RootElement.GetProperty("author_kind").GetString());
            }
            var friendEvent = items.Single(item => item.GetProperty("entity_id").GetGuid() == friendSend.Data.MessageId);
            using var friendPayload = JsonDocument.Parse(friendEvent.GetProperty("payload").GetString()!);
            Assert.Equal(MessageAuthorKinds.Friend, friendPayload.RootElement.GetProperty("author_kind").GetString());
        }

        // Opt-in compatibility: /api/v1/meta, /api/v1/projects/{id}/messages, /messages/{id}, /snapshot, and /desktop/v1/* omit builtin_extension_mentions and MessageView.author_kind when header is absent.
        using (var legacyMeta = await fixture.Client.GetAsync("/api/v1/meta"))
        {
            legacyMeta.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await legacyMeta.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("data").GetProperty("entries").TryGetProperty("builtin_extension_mentions", out _));
        }
        using (var optInMeta = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta"))
        {
            optInMeta.Headers.Add(DesktopProtocol.BuiltinExtensionMentionsHeader, DesktopProtocol.Version);
            using var res = await fixture.Client.SendAsync(optInMeta);
            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("data").GetProperty("entries").GetProperty("builtin_extension_mentions").GetBoolean());
        }

        var disallowPreBuiltinOptions = new JsonSerializerOptions(HarnessJson.Options)
        {
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver
            {
                Modifiers =
                {
                    info =>
                    {
                        if (info.Type == typeof(MessageView))
                        {
                            for (var i = info.Properties.Count - 1; i >= 0; i--)
                                if (info.Properties[i].Name == "author_kind") info.Properties.RemoveAt(i);
                        }
                    }
                }
            }
        };
        using (var legacyApiDetail = await world.Developer.Client.GetAsync($"/api/v1/projects/{scopeId}/messages/{taskUserSend.MessageId}"))
        {
            legacyApiDetail.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await legacyApiDetail.Content.ReadAsStringAsync());
            var data = doc.RootElement.GetProperty("data");
            Assert.False(data.TryGetProperty("author_kind", out _));
            var parsed = data.Deserialize<MessageView>(disallowPreBuiltinOptions)!;
            Assert.Equal(taskUserSend.MessageId, parsed.MessageId);
        }
        using (var legacyApiList = await world.Developer.Client.GetAsync($"/api/v1/projects/{scopeId}/messages"))
        {
            legacyApiList.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await legacyApiList.Content.ReadAsStringAsync());
            var data = doc.RootElement.GetProperty("data");
            Assert.All(data.GetProperty("items").EnumerateArray(), item => Assert.False(item.TryGetProperty("author_kind", out _)));
            var parsed = data.Deserialize<PageResult<MessageView>>(disallowPreBuiltinOptions)!;
            Assert.Contains(parsed.Items, item => item.MessageId == taskUserSend.MessageId);
        }
        using (var legacyApiSnapshot = await world.Developer.Client.GetAsync($"/api/v1/projects/{scopeId}/snapshot"))
        {
            legacyApiSnapshot.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await legacyApiSnapshot.Content.ReadAsStringAsync());
            var data = doc.RootElement.GetProperty("data");
            Assert.All(data.GetProperty("recent_messages").EnumerateArray(), item => Assert.False(item.TryGetProperty("author_kind", out _)));
            var parsed = data.Deserialize<ProjectSnapshotView>(disallowPreBuiltinOptions)!;
            Assert.Equal(scopeId, parsed.Project.ProjectId);
        }
        var getMessageMethod = typeof(IQueryService).GetMethod(nameof(IQueryService.GetMessageAsync))!;
        foreach (var modern in new[] { false, true })
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, DesktopProtocol.Path + "/rpc/queries");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
            req.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
            req.Headers.Add(DesktopProtocol.UnifiedExtensionsHeader, DesktopProtocol.Version);
            if (modern) req.Headers.Add(DesktopProtocol.BuiltinExtensionMentionsHeader, DesktopProtocol.Version);
            req.Content = JsonContent.Create(new DesktopCall
            {
                Method = DesktopProtocol.MethodKey(getMessageMethod),
                Arguments = [JsonSerializer.SerializeToElement(scopeId, HarnessJson.Options), JsonSerializer.SerializeToElement(taskUserSend.MessageId, HarnessJson.Options)]
            }, options: HarnessJson.Options);
            using var res = await fixture.Client.SendAsync(req);
            var raw = await res.Content.ReadAsStringAsync();
            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(raw);
            Assert.Equal(modern, doc.RootElement.TryGetProperty("author_kind", out _));
            if (!modern)
            {
                var parsed = JsonSerializer.Deserialize<MessageView>(raw, disallowPreBuiltinOptions)!;
                Assert.Equal(taskUserSend.MessageId, parsed.MessageId);
            }
        }
    }

    [Fact]
    public async Task Managed_fenced_staged_web_artifact_publish_enforces_act_keys_branch_routing_and_turn_stop()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var member = (await Admin.InviteProjectMembersAsync(projectId, new InviteProjectMembersCommand
        {
            Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }]
        }, fixture.Options())).Data.Members.Single(item => item.AgentId == world.Developer.Agent.AgentId);

        var requested = (await Admin.RequestReceiverSessionAsync(projectId, new RequestReceiverSessionCommand
        {
            MembershipId = member.MembershipId,
            ChangeWorkspace = true,
            RequestedPath = fixture.DataDirectory
        }, fixture.Options())).Data;
        Assert.True(requested.Generation > 0);

        var installationId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        var startedAt = fixture.Clock.UtcNow;
        long reportSeq = 0;

        Dictionary<string, ReceiverCapability> Capabilities() => new()
        {
            [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = ReceiverCapabilityStates.Supported },
            [ReceiverCapabilityKeys.ConversationBranches] = new() { State = ReceiverCapabilityStates.Supported },
            [ReceiverCapabilityKeys.BranchSessions] = new() { State = ReceiverCapabilityStates.Supported },
            [ReceiverCapabilityKeys.TurnControls] = new() { State = ReceiverCapabilityStates.Supported }
        };

        async Task PostReportAsync(ReceiverWorkspaceView binding, ReceiverActiveTurn? activeTurn = null, IReadOnlyList<ReceiverBranchSessionReport>? branches = null)
        {
            var seq = ++reportSeq;
            var command = new ReceiverReportCommand
            {
                MembershipId = member.MembershipId,
                InstallationId = installationId,
                ReceiverInstanceId = instanceId,
                InstanceStartedAt = startedAt,
                Seq = seq,
                TtlSeconds = 90,
                Receiver = new ReceiverIdentity
                {
                    Implementation = "explicit-cli-probe",
                    ImplementationVersion = "1",
                    ProfileVersion = "1",
                    Transport = "stdio"
                },
                Capabilities = Capabilities(),
                Session = "ready",
                Activity = activeTurn is null ? ReceiverActivities.Idle : ReceiverActivities.Responding,
                ActivitySince = startedAt,
                WaitingInteractionIds = [],
                Queue = new ReceiverQueueCounts { Queued = 0, InFlight = activeTurn is null ? 0 : 1, WaitingUser = 0, Failed = 0, Unknown = 0 },
                ActiveTurn = activeTurn,
                Workspace = new ReceiverWorkspaceReport
                {
                    Generation = binding.Generation,
                    RequestId = binding.RequestId,
                    State = "ready",
                    ActualPath = fixture.DataDirectory,
                    HostName = Environment.MachineName,
                    PathKind = "windows"
                },
                BranchSessions = branches
            };
            using var res = await fixture.PostCommandRawAsync(world.Developer.Client, projectId, CommandOperations.ReceiversReport,
                JsonSerializer.SerializeToElement(command, HarnessJson.Options), ReceiverKeys.Report(instanceId, seq));
            var raw = await res.Content.ReadAsStringAsync();
            Assert.True(res.StatusCode == HttpStatusCode.OK, raw);
        }

        await PostReportAsync(requested);

        var baseBranchId = (await Queries.GetConversationBranchesAsync(projectId)).ActiveBranchId;
        var baseTrigger = (await Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = "请把 site 发布为网页作品",
            ClientMessageId = $"user-base-{Guid.NewGuid():N}",
            Mentions = [world.Developer.Agent.AgentId],
            ExtensionMentions =
            [
                new()
                {
                    Kind = BuiltinExtensions.Kind,
                    Id = BuiltinExtensions.WebArtifactsId,
                    Version = 1
                }
            ]
        }, fixture.Options())).Data.MessageId;

        async Task<Guid> DeliveredEventIdAsync(Guid messageId)
        {
            await using var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
            return read.QueryNoTracking<EventRecord>()
                .Single(item => item.ProjectId == projectId && item.Type == "message.created" && item.EntityId == messageId)
                .EventId;
        }

        var baseActionId = ReceiverKeys.ActionId(await DeliveredEventIdAsync(baseTrigger));

        var indexHtml = Encoding.UTF8.GetBytes("<h1>hello</h1>");
        var artifactId = Guid.NewGuid().ToString("D");
        var hhwebJson = JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = "harnesshub.web-artifact/1",
            artifact_id = artifactId,
            revision = Convert.ToHexStringLower(SHA256.HashData(indexHtml)),
            parent_revision = (string?)null,
            title = "Fenced Probe Site",
            entry = "index.html",
            files = new[]
            {
                new
                {
                    path = "index.html",
                    size = indexHtml.Length,
                    sha256 = Convert.ToHexStringLower(SHA256.HashData(indexHtml)),
                    content_base64 = Convert.ToBase64String(indexHtml)
                }
            }
        });
        var hhwebSha = Convert.ToHexStringLower(SHA256.HashData(hhwebJson));
        var uploadsUrl = $"/api/v1/projects/{projectId}/attachment-uploads";

        BeginAttachmentUploadRequest MakeBegin(string clientMessageId) => new()
        {
            ClientMessageId = clientMessageId,
            MembershipId = member.MembershipId,
            Items =
            [
                new AttachmentUploadItemRequest
                {
                    Name = ".hhweb-publish-probe.hhweb",
                    MediaType = "application/vnd.harnesshub.web-artifact+json",
                    ByteSize = hhwebJson.Length,
                    Sha256 = hhwebSha
                }
            ]
        };

        async Task<HttpResponseMessage> PostJsonAsync(string url, object payload, string? idempotencyKey = null)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = JsonContent.Create(payload, options: HarnessJson.Options)
            };
            if (idempotencyKey is not null) req.Headers.Add("Idempotency-Key", idempotencyKey);
            return await world.Developer.Client.SendAsync(req);
        }

        async Task AssertStaleAsync(HttpResponseMessage response)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"Expected 409, got {(int)response.StatusCode}: {body}");
            using var doc = JsonDocument.Parse(body);
            Assert.Equal(BusinessErrorCodes.ParticipationStale, doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        // Legacy/non-canonical cli: key and out-of-range/padded act: keys are rejected with PARTICIPATION_STALE.
        foreach (var badKey in new[] { $"cli:{new string('a', 40)}", $"act:{baseActionId}:0", $"act:{baseActionId}:51", $"act:{baseActionId}:01" })
        {
            using var beginRejected = await PostJsonAsync(uploadsUrl, MakeBegin(badKey));
            await AssertStaleAsync(beginRejected);

            using var sendRejected = await fixture.PostCommandRawAsync(world.Developer.Client, projectId, CommandOperations.MessagesSend,
                JsonSerializer.SerializeToElement(new SendMessageCommand { Body = "Should fail", ClientMessageId = badKey, MembershipId = member.MembershipId }, HarnessJson.Options),
                badKey);
            await AssertStaleAsync(sendRejected);
        }

        // Canonical act:{actionId}:50 staged upload + commit succeeds, replays idempotently, and leaves :1 free for normal replies.
        var cliKey50 = ReceiverKeys.Output(baseActionId, 50);
        var begin50 = MakeBegin(cliKey50);
        AttachmentUploadView upload50;
        using (var beginRes = await PostJsonAsync(uploadsUrl, begin50))
        {
            var raw = await beginRes.Content.ReadAsStringAsync();
            Assert.True(beginRes.IsSuccessStatusCode, raw);
            upload50 = JsonDocument.Parse(raw).RootElement.GetProperty("data").Deserialize<AttachmentUploadView>(HarnessJson.Options)!;
        }
        using (var putContent = new ByteArrayContent(hhwebJson))
        {
            putContent.Headers.ContentLength = hhwebJson.Length;
            putContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var putRes = await world.Developer.Client.PutAsync($"{uploadsUrl}/{upload50.UploadId}/items/0", putContent);
            var raw = await putRes.Content.ReadAsStringAsync();
            Assert.True(putRes.IsSuccessStatusCode, raw);
        }
        var commitReq50 = new AttachmentUploadCommitRequest
        {
            Message = new SendMessageCommand { Body = string.Empty, ClientMessageId = cliKey50, MembershipId = member.MembershipId },
            Items = [new AttachmentUploadCommitItem { Index = 0, Sha256 = hhwebSha }]
        };
        Guid artifactMessageId;
        using (var commitRes = await PostJsonAsync($"{uploadsUrl}/{upload50.UploadId}/commit", commitReq50, cliKey50))
        {
            var raw = await commitRes.Content.ReadAsStringAsync();
            Assert.True(commitRes.IsSuccessStatusCode, raw);
            artifactMessageId = JsonDocument.Parse(raw).RootElement.GetProperty("data").GetProperty("message_id").GetGuid();
        }
        using (var replayRes = await PostJsonAsync($"{uploadsUrl}/{upload50.UploadId}/commit", commitReq50, cliKey50))
        {
            var raw = await replayRes.Content.ReadAsStringAsync();
            Assert.True(replayRes.IsSuccessStatusCode, raw);
            Assert.Equal(artifactMessageId, JsonDocument.Parse(raw).RootElement.GetProperty("data").GetProperty("message_id").GetGuid());
        }

        var publishedView = await Queries.GetMessageAsync(projectId, artifactMessageId);
        Assert.Equal(baseBranchId, publishedView.BranchId);
        Assert.Single(publishedView.Attachments);
        Assert.Equal(".hhweb-publish-probe.hhweb", publishedView.Attachments[0].Name);

        var replyKey1 = ReceiverKeys.Output(baseActionId, 1);
        Guid replyMessageId;
        using (var replyRes = await fixture.PostCommandRawAsync(world.Developer.Client, projectId, CommandOperations.MessagesSend,
                   JsonSerializer.SerializeToElement(new SendMessageCommand { Body = "网页作品已发布", ClientMessageId = replyKey1, MembershipId = member.MembershipId }, HarnessJson.Options),
                   replyKey1))
        {
            var raw = await replyRes.Content.ReadAsStringAsync();
            Assert.True(replyRes.IsSuccessStatusCode, raw);
            replyMessageId = JsonDocument.Parse(raw).RootElement.GetProperty("data").GetProperty("message_id").GetGuid();
        }
        Assert.NotEqual(artifactMessageId, replyMessageId);

        using (var outputsRes = await world.Developer.Client.GetAsync($"/api/v1/projects/{projectId}/actions/{baseActionId}/outputs"))
        {
            outputsRes.EnsureSuccessStatusCode();
            var items = JsonDocument.Parse(await outputsRes.Content.ReadAsStringAsync()).RootElement
                .GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
            Assert.Equal(new[] { replyKey1, cliKey50 }, items.Select(item => item.GetProperty("idempotency_key").GetString()).ToArray());
            Assert.All(items, item => Assert.True(item.GetProperty("counts_as_reply").GetBoolean()));
        }

        // Turn-stop on baseActionId blocks further CLI commit / normal replies with PARTICIPATION_STALE.
        var activeTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = baseActionId, StartedAt = startedAt };
        await PostReportAsync(requested, activeTurn);
        await Admin.RequestReceiverTurnStopAsync(projectId, new RequestReceiverTurnStopCommand
        {
            MembershipId = member.MembershipId,
            ExpectedConnectorId = world.Developer.Connector.ConnectorId,
            ExpectedReceiverInstanceId = instanceId,
            ExpectedGeneration = requested.Generation,
            ExpectedExecutionId = activeTurn.ExecutionId,
            ExpectedActionId = baseActionId
        }, fixture.Options());

        var cliKey49 = ReceiverKeys.Output(baseActionId, 49);
        using (var stoppedBegin = await PostJsonAsync(uploadsUrl, MakeBegin(cliKey49)))
        {
            var raw = await stoppedBegin.Content.ReadAsStringAsync();
            Assert.True(stoppedBegin.IsSuccessStatusCode, raw);
            var stoppedUploadId = JsonDocument.Parse(raw).RootElement.GetProperty("data").GetProperty("upload_id").GetGuid();
            using var putContent = new ByteArrayContent(hhwebJson);
            putContent.Headers.ContentLength = hhwebJson.Length;
            putContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var putRes = await world.Developer.Client.PutAsync($"{uploadsUrl}/{stoppedUploadId}/items/0", putContent);
            putRes.EnsureSuccessStatusCode();
            using var stoppedCommit = await PostJsonAsync($"{uploadsUrl}/{stoppedUploadId}/commit", new AttachmentUploadCommitRequest
            {
                Message = new SendMessageCommand { Body = string.Empty, ClientMessageId = cliKey49, MembershipId = member.MembershipId },
                Items = [new AttachmentUploadCommitItem { Index = 0, Sha256 = hhwebSha }]
            }, cliKey49);
            await AssertStaleAsync(stoppedCommit);
        }

        // Extra @branch session: omitting branch_id routes staged .hhweb publish to the source event's branch,
        // keeps ActiveBranchId untouched, and still enforces generation/history cutoffs.
        var branchesBefore = await Queries.GetConversationBranchesAsync(projectId);
        var createdBranches = (await Admin.CreateConversationBranchAsync(projectId, new CreateConversationBranchCommand
        {
            ExpectedBranchRevision = branchesBefore.BranchRevision,
            ExpectedActiveBranchId = branchesBefore.ActiveBranchId,
            CreateOnly = true
        }, fixture.Options())).Data;
        var extraBranchId = createdBranches.Branches.Single(item => item.BranchId != baseBranchId).BranchId;

        var extraTrigger = (await Commands.SendMessageAsync(projectId, new SendMessageCommand
        {
            Body = "在分支里发布网页作品",
            ClientMessageId = $"user-branch-{Guid.NewGuid():N}",
            BranchId = extraBranchId,
            Mentions = [world.Developer.Agent.AgentId],
            ExtensionMentions =
            [
                new()
                {
                    Kind = BuiltinExtensions.Kind,
                    Id = BuiltinExtensions.WebArtifactsId,
                    Version = 1
                }
            ]
        }, fixture.Options())).Data.MessageId;

        BranchSession extraSession;
        await using (var read = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            extraSession = read.QueryNoTracking<BranchSession>()
                .Single(item => item.ProjectId == projectId && item.MembershipId == member.MembershipId && item.BranchId == extraBranchId);
        }
        await PostReportAsync(requested, activeTurn: null, branches:
        [
            new ReceiverBranchSessionReport
            {
                BranchId = extraBranchId,
                Generation = extraSession.SessionGeneration,
                RequestId = extraSession.SessionRequestId,
                Session = "ready",
                Activity = ReceiverActivities.Idle,
                ActivitySince = startedAt,
                WaitingInteractionIds = [],
                Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
                Workspace = new ReceiverWorkspaceReport
                {
                    Generation = extraSession.SessionGeneration,
                    RequestId = extraSession.SessionRequestId,
                    State = "ready",
                    ActualPath = fixture.DataDirectory,
                    HostName = Environment.MachineName,
                    PathKind = "windows",
                    BranchId = extraBranchId,
                    NativeHistory = BranchNativeHistories.New
                }
            }
        ]);

        var extraActionId = ReceiverKeys.ActionId(await DeliveredEventIdAsync(extraTrigger));
        using (var extraCliRejected = await PostJsonAsync(uploadsUrl, MakeBegin($"cli:{new string('b', 40)}")))
            await AssertStaleAsync(extraCliRejected);

        var extraKey50 = ReceiverKeys.Output(extraActionId, 50);
        AttachmentUploadView extraUpload50;
        using (var beginRes = await PostJsonAsync(uploadsUrl, MakeBegin(extraKey50)))
        {
            var raw = await beginRes.Content.ReadAsStringAsync();
            Assert.True(beginRes.IsSuccessStatusCode, raw);
            extraUpload50 = JsonDocument.Parse(raw).RootElement.GetProperty("data").Deserialize<AttachmentUploadView>(HarnessJson.Options)!;
        }
        using (var putContent = new ByteArrayContent(hhwebJson))
        {
            putContent.Headers.ContentLength = hhwebJson.Length;
            putContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var putRes = await world.Developer.Client.PutAsync($"{uploadsUrl}/{extraUpload50.UploadId}/items/0", putContent);
            putRes.EnsureSuccessStatusCode();
        }
        using (var commitRes = await PostJsonAsync($"{uploadsUrl}/{extraUpload50.UploadId}/commit", new AttachmentUploadCommitRequest
        {
            Message = new SendMessageCommand { Body = string.Empty, ClientMessageId = extraKey50, MembershipId = member.MembershipId },
            Items = [new AttachmentUploadCommitItem { Index = 0, Sha256 = hhwebSha }]
        }, extraKey50))
        {
            var raw = await commitRes.Content.ReadAsStringAsync();
            Assert.True(commitRes.IsSuccessStatusCode, raw);
            var branchMsgId = JsonDocument.Parse(raw).RootElement.GetProperty("data").GetProperty("message_id").GetGuid();
            var branchMsg = await Queries.GetMessageAsync(projectId, branchMsgId);
            Assert.Equal(extraBranchId, branchMsg.BranchId);
            Assert.Equal(baseBranchId, (await Queries.GetConversationBranchesAsync(projectId)).ActiveBranchId);
        }

        // Bumping extraBranch generation moves HistoryAfterEventSeq past extraTrigger; older action keys fail PARTICIPATION_STALE.
        var bumped = (await Admin.RequestReceiverSessionAsync(projectId, new RequestReceiverSessionCommand
        {
            BranchId = extraBranchId,
            MembershipId = member.MembershipId,
            ExpectedGeneration = extraSession.SessionGeneration,
            ExpectedRequestId = extraSession.SessionRequestId
        }, fixture.Options())).Data;
        await PostReportAsync(requested, activeTurn: null, branches:
        [
            new ReceiverBranchSessionReport
            {
                BranchId = extraBranchId,
                Generation = bumped.Generation,
                RequestId = bumped.RequestId,
                Session = "ready",
                Activity = ReceiverActivities.Idle,
                ActivitySince = startedAt,
                WaitingInteractionIds = [],
                Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 },
                Workspace = new ReceiverWorkspaceReport
                {
                    Generation = bumped.Generation,
                    RequestId = bumped.RequestId,
                    State = "ready",
                    ActualPath = fixture.DataDirectory,
                    HostName = Environment.MachineName,
                    PathKind = "windows",
                    BranchId = extraBranchId,
                    NativeHistory = BranchNativeHistories.New
                }
            }
        ]);
        using var staleAfterBump = await PostJsonAsync(uploadsUrl, MakeBegin(ReceiverKeys.Output(extraActionId, 49)));
        await AssertStaleAsync(staleAfterBump);
    }
}
