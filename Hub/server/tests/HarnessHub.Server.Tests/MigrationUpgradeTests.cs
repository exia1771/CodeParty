using HarnessHub.Contracts.Security;
using HarnessHub.Domain;
using HarnessHub.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>Upgrades databases created by earlier releases, with the rows they already hold.</summary>
public sealed class MigrationUpgradeTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "harnesshub-tests", Guid.NewGuid().ToString("N"));

    public MigrationUpgradeTests()
    {
        Directory.CreateDirectory(directory);
    }

    [Fact]
    public async Task Existing_model_intents_keep_their_receipts_and_start_without_a_new_conversation_speed()
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "receiver-speeds.db")};Pooling=False");
        await connection.OpenAsync();
        await using var context = new HarnessHubDbContext(new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);
        await context.GetService<IMigrator>().MigrateAsync("20261227063000_AddAgentRolePromptSnapshot");
        await using (var seed = connection.CreateCommand())
        {
            seed.CommandText = """
                PRAGMA foreign_keys = OFF;
                INSERT INTO receiver_model_settings (connector_id, installation_id, receiver_instance_id, access_token_id,
                    catalog_version, catalog_json, revision, desired_json, receipt_json, updated_at, route_overrides_instance_id)
                VALUES ($id, $id, $id, $id, 'version', '{}', 7, '{"revision":7}', '{"state":"applied"}', '2026-12-30T01:00:00.000Z', $id);
                """;
            seed.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
            await seed.ExecuteNonQueryAsync();
        }
        await context.Database.MigrateAsync();
        var row = await context.ReceiverModelSettings.SingleAsync();
        Assert.True(row.SupportsRouteOverrides);
        Assert.False(row.SupportsServiceTiers);
        Assert.Null(row.NewConversationServiceTier);
        Assert.Equal(0, row.NewConversationServiceTierRevision);
        Assert.Equal(7, row.Revision);
        Assert.Equal("""{"revision":7}""", row.DesiredJson);
        Assert.Equal("""{"state":"applied"}""", row.ReceiptJson);
        Assert.False(context.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task Chat_anchor_history_upgrade_preserves_the_existing_single_receipt()
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "chat-anchors.db")};Pooling=False");
        await connection.OpenAsync();
        await using var context = new HarnessHubDbContext(new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);
        await context.GetService<IMigrator>().MigrateAsync("20261213051412_AddChatDisplayAnchor");
        var anchor = Guid.NewGuid();
        await using (var seed = connection.CreateCommand())
        {
            seed.CommandText = """
                PRAGMA foreign_keys = OFF;
                INSERT INTO chat_activity_turns (project_id, branch_id, membership_id, agent_id, connector_id, source_event_id,
                    observed_at, display_anchor_message_id, display_anchor_received_at)
                VALUES ($id, $id, $id, $id, $id, $id, '2026-12-13T01:02:04.000Z', $anchor, '2026-12-13T01:02:03.000Z');
                """;
            seed.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
            seed.Parameters.AddWithValue("$anchor", anchor.ToString());
            await seed.ExecuteNonQueryAsync();
        }
        await context.Database.MigrateAsync();
        var turn = await context.ChatActivityTurns.SingleAsync();
        Assert.Equal(anchor, turn.DisplayAnchorMessageId);
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 1, 2, 3, TimeSpan.Zero), turn.DisplayAnchorReceivedAt);
        Assert.Null(turn.PreviousDisplayAnchorsJson);
    }

    [Fact]
    public async Task Existing_groups_keep_ambient_notifications_disabled_when_upgrading()
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "group-notifications.db")};Pooling=False");
        await connection.OpenAsync();
        await using var context = new HarnessHubDbContext(new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);
        await context.GetService<IMigrator>().MigrateAsync("20261031063206_AddInteractionOperationApprovals");
        await using (var seed = connection.CreateCommand())
        {
            seed.CommandText = """
                PRAGMA foreign_keys = OFF;
                INSERT INTO projects (id, team_id, name, repository, default_branch, dispatch_paused, version, created_at, conversation_kind, direct_agent_id, execution_approval, review_policy)
                VALUES ($project, $team, 'Old group', NULL, 'main', 0, 7, '2026-10-31T00:00:00.000Z', 'group', NULL, 'not_required', 'flexible');
                """;
            seed.Parameters.AddWithValue("$project", Guid.NewGuid().ToString());
            seed.Parameters.AddWithValue("$team", Guid.NewGuid().ToString());
            await seed.ExecuteNonQueryAsync();
        }
        await context.Database.MigrateAsync();
        var project = await context.Projects.SingleAsync();
        Assert.False(project.NotifyUnmentionedMembers);
        Assert.False((await context.ConversationBranches.SingleAsync()).NotifyUnmentionedMembers);
        Assert.Equal(7, project.Version);
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
    }

    [Fact]
    public async Task Group_notification_migration_copies_the_legacy_value_to_each_existing_live_branch()
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "branch-notifications.db")};Pooling=False");
        await connection.OpenAsync();
        await using var context = new HarnessHubDbContext(new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);
        await context.GetService<IMigrator>().MigrateAsync("20261105130849_AddBranchSessions");
        var enabled = Guid.NewGuid();
        var disabled = Guid.NewGuid();
        var primary = Guid.NewGuid();
        var second = Guid.NewGuid();
        var deleted = Guid.NewGuid();
        var other = Guid.NewGuid();
        await using (var seed = connection.CreateCommand())
        {
            seed.CommandText = """
                PRAGMA foreign_keys = OFF;
                INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at, execution_approval, review_policy,
                                      active_branch_id, branch_revision, notify_unmentioned_members) VALUES
                    ($enabled, $team, 'Fixed enabled group', 0, 7, $now, 'not_required', 'flexible', $primary, 4, 1),
                    ($disabled, $team, 'Fixed disabled group', 0, 1, $now, 'not_required', 'flexible', $other, 1, 0);
                INSERT INTO conversation_branches (branch_id, project_id, ordinal, created_at, created_by_principal_id,
                                                   activated_at, message_count, version, deleted_at) VALUES
                    ($primary, $enabled, 1, $now, 'test', $now, 0, 1, NULL),
                    ($second, $enabled, 2, $now, 'test', $now, 0, 1, NULL),
                    ($deleted, $enabled, 3, $now, 'test', $now, 0, 2, $now),
                    ($other, $disabled, 1, $now, 'test', $now, 0, 1, NULL);
                """;
            seed.Parameters.AddWithValue("$enabled", enabled.ToString());
            seed.Parameters.AddWithValue("$disabled", disabled.ToString());
            seed.Parameters.AddWithValue("$primary", primary.ToString());
            seed.Parameters.AddWithValue("$second", second.ToString());
            seed.Parameters.AddWithValue("$deleted", deleted.ToString());
            seed.Parameters.AddWithValue("$other", other.ToString());
            seed.Parameters.AddWithValue("$team", Guid.NewGuid().ToString());
            seed.Parameters.AddWithValue("$now", "2026-11-05T08:00:00.000Z");
            await seed.ExecuteNonQueryAsync();
        }

        await context.Database.MigrateAsync();
        var branches = await context.ConversationBranches.AsNoTracking().ToDictionaryAsync(item => item.BranchId);
        Assert.True(branches[primary].NotifyUnmentionedMembers);
        Assert.True(branches[second].NotifyUnmentionedMembers);
        Assert.False(branches[deleted].NotifyUnmentionedMembers);
        Assert.False(branches[other].NotifyUnmentionedMembers);
        Assert.Equal(1, branches[second].Version);
        Assert.Equal(7, (await context.Projects.AsNoTracking().SingleAsync(item => item.Id == enabled)).Version);
    }

    [Fact]
    public async Task Existing_members_start_without_a_session_request_when_workspace_bindings_are_added()
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "workspace-upgrade.db")};Pooling=False");
        await connection.OpenAsync();
        await using var context = new HarnessHubDbContext(new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);
        await context.GetService<IMigrator>().MigrateAsync("20261025060702_AddMessageAttachments");
        await using (var seed = connection.CreateCommand())
        {
            seed.CommandText = """
                PRAGMA foreign_keys = OFF;
                INSERT INTO project_members (project_id, agent_id, membership_id, participation_connector_id, joined_at, added_by_principal_id)
                VALUES ($project, $agent, $membership, NULL, '2026-10-29T00:00:00.000Z', 'migration');
                """;
            seed.Parameters.AddWithValue("$project", Guid.NewGuid().ToString());
            seed.Parameters.AddWithValue("$agent", Guid.NewGuid().ToString());
            seed.Parameters.AddWithValue("$membership", Guid.NewGuid().ToString());
            await seed.ExecuteNonQueryAsync();
        }
        await context.Database.MigrateAsync();
        var member = await context.ProjectMembers.SingleAsync();
        Assert.Equal(0, member.SessionGeneration);
        Assert.Equal(0, member.HistoryAfterEventSeq);
        Assert.Null(member.SessionRequestId);
        Assert.Null(member.RequestedWorkspace);
        Assert.Null(member.WorkspaceReceiptJson);
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
    }

    [Fact]
    public async Task Existing_members_each_get_their_own_membership_id_when_upgrading()
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "upgrade.db")};Pooling=False");
        await connection.OpenAsync();
        await using var context = new HarnessHubDbContext(
            new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);

        await context.GetService<IMigrator>().MigrateAsync("20261021154815_AddProjectMembers");

        // Members as an older release left them; parents are irrelevant to this migration step.
        await using (var seed = connection.CreateCommand())
        {
            seed.CommandText = """
                PRAGMA foreign_keys = OFF;
                INSERT INTO project_members (project_id, agent_id, joined_at, added_by_principal_id) VALUES
                    ($project, $first, '2026-10-21T18:17:03.895Z', 'migration'),
                    ($project, $second, '2026-10-21T18:17:03.895Z', 'migration');
                """;
            seed.Parameters.AddWithValue("$project", Guid.NewGuid().ToString());
            seed.Parameters.AddWithValue("$first", Guid.NewGuid().ToString());
            seed.Parameters.AddWithValue("$second", Guid.NewGuid().ToString());
            await seed.ExecuteNonQueryAsync();
        }

        await context.Database.MigrateAsync();

        var ids = new List<string>();
        await using (var read = connection.CreateCommand())
        {
            read.CommandText = "SELECT membership_id FROM project_members;";
            await using var reader = await read.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                ids.Add(reader.GetString(0));
            }
        }

        Assert.Equal(2, ids.Count);
        Assert.Equal(2, ids.Distinct().Count());
        Assert.All(ids, id =>
        {
            Assert.True(Guid.TryParseExact(id, "D", out var parsed));
            Assert.NotEqual(Guid.Empty, parsed);
            Assert.Equal(parsed.ToString(), id);
        });
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
    }

    [Fact]
    public async Task Existing_groups_keep_their_review_rules_and_old_rows_still_load_after_free_collaboration()
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "free.db")};Pooling=False");
        await connection.OpenAsync();
        await using var context = new HarnessHubDbContext(
            new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);

        await context.GetService<IMigrator>().MigrateAsync("20261022123324_AddDirectConversations");

        var teamId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var authorId = Guid.NewGuid();
        var reviewerId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var artifactId = Guid.NewGuid();
        var selfReviewId = Guid.NewGuid();
        var otherReviewId = Guid.NewGuid();
        await using (var seed = connection.CreateCommand())
        {
            // A group, a finished run with an artifact, and two reviews as an older release left them.
            seed.CommandText = """
                PRAGMA foreign_keys = OFF;
                INSERT INTO teams (id, name, created_at) VALUES ($team, 'Team', '2026-10-22T08:00:00.000Z');
                INSERT INTO agents (id, team_id, name, role, responsibilities, avatar_ref, permissions_json, archived, version) VALUES
                    ($author, $team, 'Author', 'developer', '', NULL, '["runs.execute"]', 0, 1),
                    ($reviewer, $team, 'Reviewer', 'reviewer', '', NULL, '["reviews.submit"]', 0, 1);
                INSERT INTO projects (id, team_id, name, repository, default_branch, dispatch_paused, version, created_at, conversation_kind, direct_agent_id)
                    VALUES ($project, $team, 'Old group', NULL, 'main', 0, 3, '2026-10-22T08:00:00.000Z', 'group', NULL);
                INSERT INTO tasks (id, project_id, parent_task_id, root_task_id, title, description, acceptance_json, owner_agent_id, state, version, blocking_reason, current_artifact_id, required_checks_json, created_by, created_at)
                    VALUES ($task, $project, NULL, $task, 'Old task', '', '["Done"]', $author, 'InReview', 5, NULL, $artifact, '[]', 'admin', '2026-10-22T08:00:00.000Z');
                INSERT INTO runs (id, task_id, agent_id, reporter_connector_id, attempt_number, execution_state, external_reference, resource_id, base_artifact_id, confirmation_source, started_at, ended_at, public_summary)
                    VALUES ($run, $task, $author, $run, 1, 'Succeeded', NULL, NULL, NULL, 'Harness', NULL, NULL, NULL);
                INSERT INTO artifacts (id, task_id, run_id, revision_digest, base_revision, repository, location, evidence_json, created_at)
                    VALUES ($artifact, $task, $run, 'rev-1', 'base-1', NULL, 'workspace://old', '[]', '2026-10-22T08:00:00.000Z');
                INSERT INTO reviews (id, task_id, artifact_id, reviewer_agent_id, state, verdict, findings_json, version, created_at, submitted_at) VALUES
                    ($self, $task, $artifact, $author, 'Approved', 'Approve', '[]', 2, '2026-10-22T08:00:00.000Z', '2026-10-22T08:01:00.000Z'),
                    ($other, $task, $artifact, $reviewer, 'Pending', NULL, '[]', 1, '2026-10-22T08:02:00.000Z', NULL);
                PRAGMA foreign_keys = ON;
                """;
            seed.Parameters.AddWithValue("$team", teamId.ToString());
            seed.Parameters.AddWithValue("$project", projectId.ToString());
            seed.Parameters.AddWithValue("$author", authorId.ToString());
            seed.Parameters.AddWithValue("$reviewer", reviewerId.ToString());
            seed.Parameters.AddWithValue("$task", taskId.ToString());
            seed.Parameters.AddWithValue("$run", runId.ToString());
            seed.Parameters.AddWithValue("$artifact", artifactId.ToString());
            seed.Parameters.AddWithValue("$self", selfReviewId.ToString());
            seed.Parameters.AddWithValue("$other", otherReviewId.ToString());
            await seed.ExecuteNonQueryAsync();
        }

        await context.Database.MigrateAsync();
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());

        var project = await context.Projects.AsNoTracking().SingleAsync(item => item.Id == projectId);
        Assert.Equal("not_required", project.ExecutionApproval);
        Assert.Equal("independent", project.ReviewPolicy);
        Assert.Equal(3, project.Version);

        var reviews = await context.Reviews.AsNoTracking().ToDictionaryAsync(item => item.Id);
        Assert.True(reviews[selfReviewId].SelfReview);
        Assert.False(reviews[otherReviewId].SelfReview);

        var artifact = await context.Artifacts.AsNoTracking().SingleAsync(item => item.Id == artifactId);
        Assert.Null(artifact.Summary);
        Assert.Empty(artifact.OpenItems);
        Assert.Equal("rev-1", artifact.RevisionDigest);

        // New groups take the entity defaults; the old-row column default never leaks into them.
        var fresh = Project.Create(Guid.NewGuid(), teamId, "New group", null, "main", DateTimeOffset.UtcNow);
        context.Projects.Add(fresh);
        await context.SaveChangesAsync();
        await using var read = connection.CreateCommand();
        read.CommandText = "SELECT execution_approval, review_policy FROM projects WHERE id = $id;";
        read.Parameters.AddWithValue("$id", fresh.Id.ToString());
        await using var reader = await read.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("not_required", reader.GetString(0));
        Assert.Equal("flexible", reader.GetString(1));
    }

    [Fact]
    public async Task Stored_model_keys_are_dropped_and_discovery_tables_are_added_when_upgrading()
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "discovery.db")};Pooling=False");
        await connection.OpenAsync();
        await using var context = new HarnessHubDbContext(
            new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);

        await context.GetService<IMigrator>().MigrateAsync("20261023130742_AddConnectorSecrets");

        var teamId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var connectorId = Guid.NewGuid();
        await using (var seed = connection.CreateCommand())
        {
            // A connector with a saved model key, as the previous release left it.
            seed.CommandText = """
                INSERT INTO teams (id, name, created_at) VALUES ($team, 'Team', '2026-10-23T08:00:00.000Z');
                INSERT INTO agents (id, team_id, name, role, responsibilities, avatar_ref, permissions_json, archived, version)
                    VALUES ($agent, $team, 'Friend', 'developer', '', NULL, '["runs.execute"]', 0, 1);
                INSERT INTO connectors (id, agent_id, project_allowlist_json, entry_type, capabilities_json, harness_name, harness_version, last_seen_at, revoked_at)
                    VALUES ($connector, $agent, '[]', 'acp', '[]', 'DeepSeek Harness', '0.2', NULL, NULL);
                INSERT INTO connector_secrets (connector_id, name, ciphertext, created_at, updated_at, last_read_at)
                    VALUES ($connector, 'DEEPSEEK_API_KEY', zeroblob(64), '2026-10-23T08:00:00.000Z', '2026-10-23T08:00:00.000Z', NULL);
                """;
            seed.Parameters.AddWithValue("$team", teamId.ToString());
            seed.Parameters.AddWithValue("$agent", agentId.ToString());
            seed.Parameters.AddWithValue("$connector", connectorId.ToString());
            await seed.ExecuteNonQueryAsync();
        }

        await context.Database.MigrateAsync();
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());

        var tables = new List<string>();
        await using (var read = connection.CreateCommand())
        {
            read.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
            await using var reader = await read.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        Assert.DoesNotContain("connector_secrets", tables);
        Assert.Contains("receiver_credentials", tables);
        Assert.Contains("discovered_receivers", tables);

        var connector = await context.Connectors.AsNoTracking().SingleAsync(item => item.Id == connectorId);
        Assert.Equal("DeepSeek Harness", connector.HarnessName);
        Assert.Null(connector.RevokedAt);

        // The new tables take rows with their unique indexes in place.
        var credential = ReceiverCredential.Create(Guid.NewGuid(), teamId, "This PC", new string('a', 64), DateTimeOffset.UtcNow);
        context.ReceiverCredentials.Add(credential);
        await context.SaveChangesAsync();
        context.ReceiverCredentials.Add(ReceiverCredential.Create(Guid.NewGuid(), teamId, "Copy", new string('a', 64), DateTimeOffset.UtcNow));
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    [Fact]
    public async Task Existing_conversations_stay_live_unpinned_and_shown_after_the_list_state_columns_are_added()
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "archive.db")};Pooling=False");
        await connection.OpenAsync();
        await using var context = new HarnessHubDbContext(
            new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);

        await context.GetService<IMigrator>().MigrateAsync("20261023175846_AddReceiverDiscovery");

        var teamId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var groupId = Guid.NewGuid();
        var directId = Guid.NewGuid();
        await using (var seed = connection.CreateCommand())
        {
            // A group and a direct conversation as the previous release left them.
            seed.CommandText = """
                INSERT INTO teams (id, name, created_at) VALUES ($team, 'Team', '2026-10-24T08:00:00.000Z');
                INSERT INTO agents (id, team_id, name, role, responsibilities, avatar_ref, permissions_json, archived, version)
                    VALUES ($agent, $team, 'Friend', 'developer', '', NULL, '["messages.send"]', 0, 1);
                INSERT INTO projects (id, team_id, name, repository, default_branch, dispatch_paused, version, created_at, conversation_kind, direct_agent_id, execution_approval, review_policy) VALUES
                    ($group, $team, 'Old group', NULL, 'main', 0, 4, '2026-10-24T08:00:00.000Z', 'group', NULL, 'not_required', 'flexible'),
                    ($direct, $team, 'Friend', NULL, NULL, 0, 1, '2026-10-24T08:01:00.000Z', 'direct', $agent, 'not_required', 'flexible');
                """;
            seed.Parameters.AddWithValue("$team", teamId.ToString());
            seed.Parameters.AddWithValue("$agent", agentId.ToString());
            seed.Parameters.AddWithValue("$group", groupId.ToString());
            seed.Parameters.AddWithValue("$direct", directId.ToString());
            await seed.ExecuteNonQueryAsync();
        }

        await context.Database.MigrateAsync();
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());

        var projects = await context.Projects.AsNoTracking().ToDictionaryAsync(item => item.Id);
        Assert.All(projects.Values, project =>
        {
            Assert.Null(project.ArchivedAt);
            Assert.Null(project.PinnedAt);
            Assert.Null(project.HiddenAt);
        });
        Assert.Equal(4, projects[groupId].Version);

        // The new columns round-trip, and the one-direct-per-friend index still holds.
        var group = await context.Projects.SingleAsync(item => item.Id == groupId);
        var archivedAt = DateTimeOffset.Parse("2026-10-24T09:00:00.123Z");
        group.Archive(archivedAt);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        var reloaded = await context.Projects.AsNoTracking().SingleAsync(item => item.Id == groupId);
        Assert.Equal(archivedAt, reloaded.ArchivedAt);
        Assert.Equal(5, reloaded.Version);

        context.Projects.Add(Project.CreateDirect(Guid.NewGuid(), teamId, "Friend", agentId, DateTimeOffset.UtcNow));
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    [Fact]
    public async Task Upgrading_removes_built_in_roles_keeps_friend_permissions_and_preserves_personalized_text()
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "roles.db")};Pooling=False");
        await connection.OpenAsync();
        await using var context = new HarnessHubDbContext(
            new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);

        await context.GetService<IMigrator>().MigrateAsync("20261024045119_AddProjectArchiveAndPin");

        var firstTeam = Guid.NewGuid();
        var secondTeam = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        await using (var seed = connection.CreateCommand())
        {
            // Two teams and a friend as the previous release left them.
            seed.CommandText = """
                INSERT INTO teams (id, name, created_at) VALUES
                    ($first, 'First', '2026-10-24T08:00:00.000Z'),
                    ($second, 'Second', '2026-10-24T09:00:00.000Z');
                INSERT INTO agents (id, team_id, name, role, responsibilities, avatar_ref, permissions_json, archived, version)
                    VALUES ($agent, $first, 'Friend', 'reviewer', 'old preference', NULL, '["messages.send","reviews.submit"]', 0, 3);
                """;
            seed.Parameters.AddWithValue("$first", firstTeam.ToString());
            seed.Parameters.AddWithValue("$second", secondTeam.ToString());
            seed.Parameters.AddWithValue("$agent", agentId.ToString());
            await seed.ExecuteNonQueryAsync();
        }

        // The role migration that seeded lead/developer/reviewer, then a user renames the reviewer
        // role and writes a prompt. The new migration must keep that text as a custom role.
        await context.GetService<IMigrator>().MigrateAsync("20261024053558_AddTeamRoles");
        await using (var customize = connection.CreateCommand())
        {
            customize.CommandText = """
                UPDATE team_roles SET display_name = '旧评审', prompt = '保留这段提示词' WHERE team_id = $team AND role_key = 'reviewer';
                """;
            customize.Parameters.AddWithValue("$team", firstTeam.ToString());
            await customize.ExecuteNonQueryAsync();
        }

        await context.Database.MigrateAsync();
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());

        var roles = await context.TeamRoles.AsNoTracking().ToListAsync();
        Assert.DoesNotContain(roles, role => role.RoleKey is "lead" or "developer" or "reviewer");
        Assert.DoesNotContain(roles, role => role.TeamId == secondTeam);

        var kept = Assert.Single(roles, role => role.TeamId == firstTeam);
        Assert.StartsWith("custom-", kept.RoleKey, StringComparison.Ordinal);
        Assert.Equal("旧评审", kept.DisplayName);
        Assert.Equal("保留这段提示词", kept.Prompt);
        Assert.Equal(new[] { "messages.send", "reviews.submit" }, kept.Permissions);

        var agent = await context.Agents.AsNoTracking().SingleAsync(item => item.Id == agentId);
        Assert.Equal(kept.RoleKey, agent.Role);
        Assert.Equal("旧评审", agent.RoleDisplayName);
        Assert.Equal("保留这段提示词", agent.RolePrompt);
        Assert.Equal(new[] { "messages.send", "reviews.submit" }, agent.Permissions);
        Assert.Equal(3, agent.Version);

        // Display names stay unique per team.
        context.TeamRoles.Add(TeamRole.Create(firstTeam, "custom-0000abcd", "旧评审", string.Empty,
            [PermissionNames.MessagesSend], DateTimeOffset.UtcNow));
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    [Fact]
    public async Task A_friend_whose_built_in_role_was_not_customized_becomes_no_role_and_keeps_permissions()
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "roles-default.db")};Pooling=False");
        await connection.OpenAsync();
        await using var context = new HarnessHubDbContext(
            new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);

        await context.GetService<IMigrator>().MigrateAsync("20261024053558_AddTeamRoles");
        var teamId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        await using (var seed = connection.CreateCommand())
        {
            seed.CommandText = """
                INSERT INTO teams (id, name, created_at) VALUES ($team, 'Team', '2026-10-24T08:00:00.000Z');
                INSERT INTO agents (id, team_id, name, role, responsibilities, avatar_ref, permissions_json, archived, version)
                    VALUES ($agent, $team, 'Friend', 'developer', '', NULL, '["messages.send","runs.execute"]', 0, 2);
                """;
            seed.Parameters.AddWithValue("$team", teamId.ToString());
            seed.Parameters.AddWithValue("$agent", agentId.ToString());
            await seed.ExecuteNonQueryAsync();
        }

        await context.Database.MigrateAsync();
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
        Assert.Empty(await context.TeamRoles.AsNoTracking().Where(role => role.TeamId == teamId).ToListAsync());

        var agent = await context.Agents.AsNoTracking().SingleAsync(item => item.Id == agentId);
        Assert.Equal(string.Empty, agent.Role);
        Assert.Null(agent.RoleDisplayName);
        Assert.Equal(string.Empty, agent.RolePrompt);
        Assert.Equal(0, agent.RoleVersion);
        Assert.Equal(new[] { "messages.send", "runs.execute" }, agent.Permissions);
        Assert.Equal(2, agent.Version);
    }

    [Fact]
    public async Task Upgrading_backfills_copied_role_prompt_snapshot_and_model_has_no_pending_changes()
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "role-snapshot.db")};Pooling=False");
        await connection.OpenAsync();
        await using var context = new HarnessHubDbContext(
            new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);

        await context.GetService<IMigrator>().MigrateAsync("20261224062917_AddMemberTurnSnapshots");

        var teamId = Guid.NewGuid();
        var activeWithRole = Guid.NewGuid();
        var activeNoRole = Guid.NewGuid();
        var archivedOrphanRole = Guid.NewGuid();
        await using (var seed = connection.CreateCommand())
        {
            seed.CommandText = """
                INSERT INTO teams (id, name, created_at) VALUES ($team, 'SnapshotTeam', '2026-12-24T08:00:00.000Z');
                INSERT INTO team_roles (team_id, role_key, display_name, prompt, permissions, version, created_at, updated_at)
                    VALUES ($team, 'custom-aabbccdd', '测试审查', '老库里的提示词', '["messages.send","runs.execute"]', 3, '2026-12-24T08:00:00.000Z', '2026-12-24T08:00:00.000Z');
                INSERT INTO agents (id, team_id, name, role, responsibilities, avatar_ref, permissions_json, archived, show_thoughts, version)
                    VALUES
                        ($withRole, $team, 'Assigned', 'custom-aabbccdd', 'extra', NULL, '["messages.send","runs.execute"]', 0, 1, 2),
                        ($noRole, $team, 'Plain', '', '', NULL, '["messages.send","runs.execute"]', 0, 1, 1),
                        ($orphan, $team, 'Archived', 'custom-deadbeef', '', NULL, '["messages.send"]', 1, 1, 4);
                """;
            seed.Parameters.AddWithValue("$team", teamId.ToString());
            seed.Parameters.AddWithValue("$withRole", activeWithRole.ToString());
            seed.Parameters.AddWithValue("$noRole", activeNoRole.ToString());
            seed.Parameters.AddWithValue("$orphan", archivedOrphanRole.ToString());
            await seed.ExecuteNonQueryAsync();
        }

        await context.Database.MigrateAsync();
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
        Assert.False(context.Database.HasPendingModelChanges());

        var agents = await context.Agents.AsNoTracking().ToDictionaryAsync(item => item.Id);
        Assert.Equal("测试审查", agents[activeWithRole].RoleDisplayName);
        Assert.Equal("老库里的提示词", agents[activeWithRole].RolePrompt);
        Assert.Equal(3, agents[activeWithRole].RoleVersion);
        Assert.True(agents[activeWithRole].HasRoleSnapshot);

        Assert.Null(agents[activeNoRole].RoleDisplayName);
        Assert.Equal(string.Empty, agents[activeNoRole].RolePrompt);
        Assert.Equal(0, agents[activeNoRole].RoleVersion);
        Assert.False(agents[activeNoRole].HasRoleSnapshot);

        Assert.Null(agents[archivedOrphanRole].RoleDisplayName);
        Assert.Equal(string.Empty, agents[archivedOrphanRole].RolePrompt);
        Assert.Equal(0, agents[archivedOrphanRole].RoleVersion);
        Assert.False(agents[archivedOrphanRole].HasRoleSnapshot);
    }

    [Fact]
    public async Task Existing_friends_show_thoughts_and_thoughts_and_runtime_storage_are_added_when_upgrading()
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "thoughts.db")};Pooling=False");
        await connection.OpenAsync();
        await using var context = new HarnessHubDbContext(
            new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);

        await context.GetService<IMigrator>().MigrateAsync("20261024053558_AddTeamRoles");

        var teamId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        await using (var seed = connection.CreateCommand())
        {
            // A friend as the previous release left it.
            seed.CommandText = """
                INSERT INTO teams (id, name, created_at) VALUES ($team, 'Team', '2026-10-24T08:00:00.000Z');
                INSERT INTO agents (id, team_id, name, role, responsibilities, avatar_ref, permissions_json, archived, version)
                    VALUES ($agent, $team, 'Friend', 'developer', '', NULL, '["messages.send"]', 0, 2);
                """;
            seed.Parameters.AddWithValue("$team", teamId.ToString());
            seed.Parameters.AddWithValue("$agent", agentId.ToString());
            await seed.ExecuteNonQueryAsync();
        }

        await context.Database.MigrateAsync();
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());

        var agent = await context.Agents.SingleAsync(item => item.Id == agentId);
        Assert.True(agent.ShowThoughts);
        Assert.Equal(2, agent.Version);

        // The switch round-trips, and a new friend writes its own value rather than the column default.
        agent.UpdateProfile(null, null, null, null, showThoughts: false);
        var now = DateTimeOffset.UtcNow;
        var project = Project.Create(Guid.NewGuid(), teamId, "Group", null, "main", now);
        var message = Message.Create(Guid.NewGuid(), project.Id, "admin", null, null, null, null, "reply", [], "client-1", now);
        context.Projects.Add(project);
        context.Messages.Add(message);
        context.MessageThoughts.Add(MessageThought.Create(message.Id, project.Id, agentId, "fixed fake text", 1, false, now));
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        Assert.False((await context.Agents.AsNoTracking().SingleAsync(item => item.Id == agentId)).ShowThoughts);
        Assert.Equal(1, await context.MessageThoughts.CountAsync());

        // Receiver reports carry the runtime columns (empty for old rows).
        var columns = new List<string>();
        await using (var read = connection.CreateCommand())
        {
            read.CommandText = "SELECT name FROM pragma_table_info('receiver_reports');";
            await using var reader = await read.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                columns.Add(reader.GetString(0));
            }
        }

        Assert.Contains("runtime_json", columns);
        Assert.Contains("runtime_observed_at", columns);

        // A thought goes with its message.
        await using (var delete = connection.CreateCommand())
        {
            delete.CommandText = "PRAGMA foreign_keys = ON; DELETE FROM messages WHERE id = $id;";
            delete.Parameters.AddWithValue("$id", message.Id.ToString());
            await delete.ExecuteNonQueryAsync();
        }

        Assert.Equal(0, await context.MessageThoughts.CountAsync());
    }

    [Fact]
    public async Task Existing_messages_stay_plain_and_attachment_storage_is_added_when_upgrading()
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "attachments.db")};Pooling=False");
        await connection.OpenAsync();
        await using var context = new HarnessHubDbContext(
            new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);

        await context.GetService<IMigrator>().MigrateAsync("20261024060317_AddReceiverRuntimeAndThoughts");

        var teamId = Guid.NewGuid();
        await using (var seed = connection.CreateCommand())
        {
            seed.CommandText = "INSERT INTO teams (id, name, created_at) VALUES ($team, 'Team', '2026-10-25T08:00:00.000Z');";
            seed.Parameters.AddWithValue("$team", teamId.ToString());
            await seed.ExecuteNonQueryAsync();
        }

        await context.Database.MigrateAsync();
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
        Assert.Equal(0, await context.MessageAttachments.CountAsync());

        var now = DateTimeOffset.UtcNow;
        var project = Project.Create(Guid.NewGuid(), teamId, "Group", null, "main", now);
        var message = Message.Create(Guid.NewGuid(), project.Id, "admin", null, null, null, null, "", [], "client-1", now);
        var sha = new string('a', 64);
        context.Projects.Add(project);
        context.Messages.Add(message);
        context.MessageAttachments.Add(MessageAttachment.Create(
            Guid.NewGuid(), message.Id, project.Id, 0, "image", "shot.png", "image/png", 12, sha, $"attachments/{sha}.png", 2, 2, now));
        context.MessageAttachments.Add(MessageAttachment.Create(
            Guid.NewGuid(), message.Id, project.Id, 1, "file", "notes.txt", "text/plain", 5, sha, $"attachments/{sha}.txt", null, null, now));
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var stored = await context.MessageAttachments.AsNoTracking().OrderBy(a => a.Ordinal).ToListAsync();
        Assert.Equal(["image", "file"], stored.Select(a => a.Kind));
        Assert.Equal(2, stored[0].Width);
        Assert.Null(stored[1].Width);

        // One position per message; the index, not only the handler, refuses a duplicate.
        context.MessageAttachments.Add(MessageAttachment.Create(
            Guid.NewGuid(), message.Id, project.Id, 1, "file", "dup.txt", "text/plain", 5, sha, $"attachments/{sha}.txt", null, null, now));
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        context.ChangeTracker.Clear();

        // Attachments go with their message.
        await using (var delete = connection.CreateCommand())
        {
            delete.CommandText = "PRAGMA foreign_keys = ON; DELETE FROM messages WHERE id = $id;";
            delete.Parameters.AddWithValue("$id", message.Id.ToString());
            await delete.ExecuteNonQueryAsync();
        }

        Assert.Equal(0, await context.MessageAttachments.CountAsync());
    }

    [Fact]
    public async Task Existing_databases_upgrade_cleanly_to_include_member_connector_workspaces()
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "member-workspaces.db")};Pooling=False");
        await connection.OpenAsync();
        await using var context = new HarnessHubDbContext(
            new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);

        await context.GetService<IMigrator>().MigrateAsync("20261129210000_AddKeyVaultWebsiteAccountHints");
        var teamId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var membershipId = Guid.NewGuid();
        var connectorId = Guid.NewGuid();
        await using (var seed = connection.CreateCommand())
        {
            seed.CommandText = """
                PRAGMA foreign_keys = OFF;
                INSERT INTO teams (id, name, created_at) VALUES ($team, 'Team', '2026-11-30T08:00:00.000Z');
                INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at, execution_approval, review_policy,
                                      active_branch_id, branch_revision, idle_close_minutes) VALUES
                    ($project, $team, 'Existing chat', 0, 1, '2026-11-30T08:00:00.000Z', 'not_required', 'flexible', $branch, 1, 30);
                """;
            seed.Parameters.AddWithValue("$team", teamId.ToString());
            seed.Parameters.AddWithValue("$project", projectId.ToString());
            seed.Parameters.AddWithValue("$branch", Guid.NewGuid().ToString());
            await seed.ExecuteNonQueryAsync();
        }

        await context.Database.MigrateAsync();
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
        Assert.Equal(0, await context.MemberConnectorWorkspaces.CountAsync());

        var now = DateTimeOffset.UtcNow;
        context.MemberConnectorWorkspaces.Add(MemberConnectorWorkspace.Create(
            projectId, membershipId, connectorId, Guid.Empty, @"D:\UpgradeKeep", now));
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var saved = await context.MemberConnectorWorkspaces.AsNoTracking().SingleAsync();
        Assert.Equal(@"D:\UpgradeKeep", saved.WorkspacePath);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // A temp folder left behind must not fail the test.
        }
    }
}
