using HarnessHub.Application;
using HarnessHub.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>conversation-branches.md §12: every existing conversation gets its initial branch with all of its history.</summary>
public sealed class ConversationBranchMigrationTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "harnesshub-tests", Guid.NewGuid().ToString("N"));

    public ConversationBranchMigrationTests() => Directory.CreateDirectory(directory);

    [Fact]
    public async Task Upgrade_backfills_initial_branches_messages_counts_and_automatic_titles()
    {
        var options = new HarnessHubServerOptions { AppDataDirectory = directory };
        var group = Guid.NewGuid();
        var empty = Guid.NewGuid();
        var root = Guid.NewGuid();
        await using (var connection = new SqliteConnection($"Data Source={options.ResolveDatabasePath()};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var context = new HarnessHubDbContext(new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);
            await context.GetService<IMigrator>().MigrateAsync("20261103142045_AddReceiverWork");
            await using var seed = connection.CreateCommand();
            seed.CommandText = """
                PRAGMA foreign_keys = OFF;
                INSERT INTO projects (id, team_id, name, repository, default_branch, dispatch_paused, version, created_at, conversation_kind, direct_agent_id, execution_approval, review_policy) VALUES
                    ($group, $team, 'Old group', NULL, 'main', 0, 4, '2026-11-01T08:00:00.000Z', 'group', NULL, 'not_required', 'flexible'),
                    ($empty, $team, 'Old empty', NULL, 'main', 0, 1, '2026-11-01T09:00:00.000Z', 'group', NULL, 'not_required', 'flexible');
                INSERT INTO messages (id, project_id, author_principal_id, author_agent_id, parent_message_id, reply_to_message_id, task_id, kind, body, mentions_json, client_message_id, created_at) VALUES
                    ($card, $group, 'admin', NULL, NULL, NULL, NULL, 'proposal', 'Fixed card first', '[]', 'c0', '2026-11-01T08:00:30.000Z'),
                    ($root, $group, 'admin', NULL, NULL, NULL, NULL, 'text', '   ' || char(10) || '  Fixed   old  title  ' || char(10) || 'more', '[]', 'c1', '2026-11-01T08:01:00.000Z'),
                    ($reply, $group, 'admin', NULL, $root, $root, NULL, 'text', 'Fixed reply', '[]', 'c2', '2026-11-01T08:02:00.000Z');
                """;
            seed.Parameters.AddWithValue("$group", group.ToString());
            seed.Parameters.AddWithValue("$empty", empty.ToString());
            seed.Parameters.AddWithValue("$team", Guid.NewGuid().ToString());
            seed.Parameters.AddWithValue("$card", Guid.NewGuid().ToString());
            seed.Parameters.AddWithValue("$root", root.ToString());
            seed.Parameters.AddWithValue("$reply", Guid.NewGuid().ToString());
            await seed.ExecuteNonQueryAsync();
        }

        // The real startup path: migrate, then apply the C# automatic-title rule.
        await new StorageInitializer(options).InitializeAsync(CancellationToken.None);

        await using (var connection = new SqliteConnection($"Data Source={options.ResolveDatabasePath()};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var context = new HarnessHubDbContext(new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);
            Assert.Empty(await context.Database.GetPendingMigrationsAsync());
            var projects = await context.Projects.AsNoTracking().ToDictionaryAsync(item => item.Id);
            Assert.All(projects.Values, project => Assert.False(project.SwitchHarnessOnBranchView));
            var branches = await context.ConversationBranches.AsNoTracking().ToDictionaryAsync(item => item.ProjectId);
            Assert.Equal(2, branches.Count);
            Assert.All(branches.Values, row =>
            {
                Assert.Null(row.SideQuestionSourceBranchId);
                Assert.Null(row.SideQuestionSourceMessageId);
                Assert.Null(row.SideQuestionRecipientAgentId);
            });
            var initial = branches[group];
            Assert.Equal(1, initial.Ordinal);
            Assert.Equal(3, initial.MessageCount);
            Assert.Equal(DateTimeOffset.Parse("2026-11-01T08:02:00.000Z"), initial.LastMessageAt);
            Assert.Equal(DateTimeOffset.Parse("2026-11-01T08:00:00.000Z"), initial.CreatedAt);
            Assert.Equal("Fixed old title", initial.Title);
            Assert.Equal(initial.BranchId, projects[group].ActiveBranchId);
            Assert.Equal(1, projects[group].BranchRevision);
            Assert.Equal(4, projects[group].Version);
            Assert.All(await context.Messages.AsNoTracking().ToListAsync(), message => Assert.Equal(initial.BranchId, message.BranchId));
            Assert.Equal(0, branches[empty].MessageCount);
            Assert.Null(branches[empty].LastMessageAt);
            Assert.Equal("会话 1", branches[empty].Title);
            Assert.Equal(branches[empty].BranchId, projects[empty].ActiveBranchId);
            Assert.NotEqual(initial.BranchId, branches[empty].BranchId);
            Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", initial.BranchId.ToString());
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(directory, recursive: true); }
        catch (IOException) { }
    }
}
