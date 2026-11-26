using HarnessHub.Application;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Branches;
using HarnessHub.Domain;
using HarnessHub.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class BranchRouteModelMigrationTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    [Fact]
    public async Task Legacy_route_overrides_migrate_to_the_pinned_or_active_branch_without_resetting_revision()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var admin = fixture.GetService<IAdminService>();
        var queries = fixture.GetService<IQueryService>();
        var projectId = world.Project.ProjectId;
        var initial = await queries.GetConversationBranchesAsync(projectId);
        var branches = (await admin.CreateConversationBranchAsync(projectId, new CreateConversationBranchCommand
        { ExpectedActiveBranchId = initial.ActiveBranchId, ExpectedBranchRevision = initial.BranchRevision, CreateOnly = true }, fixture.Options())).Data;
        var pinned = branches.Branches.Single(row => !row.IsActive).BranchId;
        var members = (await queries.GetMembersAsync(projectId)).Members;
        var developer = members.Single(row => row.AgentId == world.Developer.Agent.AgentId);
        var lead = members.Single(row => row.AgentId == world.Lead.Agent.AgentId);
        var database = new HarnessHubServerOptions { AppDataDirectory = fixture.DataDirectory }.ResolveDatabasePath();
        await using var connection = new SqliteConnection($"Data Source={database};Pooling=False");
        await connection.OpenAsync();
        await using var context = new HarnessHubDbContext(new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261108160532_AddProjectAvatar");
        await using (var seed = connection.CreateCommand())
        {
            seed.CommandText = """
                UPDATE project_members SET model_route_revision = 7, model_override_json = $override,
                    participation_connector_id = $developerConnector, session_branch_id = $pinned
                    WHERE project_id = $project AND membership_id = $developer;
                UPDATE project_members SET model_route_revision = 4, model_override_json = $override,
                    participation_connector_id = $leadConnector, session_branch_id = NULL
                    WHERE project_id = $project AND membership_id = $lead;
                """;
            seed.Parameters.AddWithValue("$override", "{\"model_id\":\"synthetic-model\",\"reasoning_effort\":null}");
            seed.Parameters.AddWithValue("$project", projectId.ToString());
            seed.Parameters.AddWithValue("$developer", developer.MembershipId.ToString());
            seed.Parameters.AddWithValue("$lead", lead.MembershipId.ToString());
            seed.Parameters.AddWithValue("$developerConnector", world.Developer.Connector.ConnectorId.ToString());
            seed.Parameters.AddWithValue("$leadConnector", world.Lead.Connector.ConnectorId.ToString());
            seed.Parameters.AddWithValue("$pinned", pinned.ToString());
            await seed.ExecuteNonQueryAsync();
        }
        await migrator.MigrateAsync();
        var settings = await context.Set<BranchRouteModelSetting>().AsNoTracking().Where(row => row.ProjectId == projectId).ToListAsync();
        Assert.Equal(2, settings.Count);
        var developerSetting = settings.Single(row => row.MembershipId == developer.MembershipId);
        Assert.Equal(pinned, developerSetting.BranchId);
        Assert.Equal(7, developerSetting.Revision);
        Assert.Contains("synthetic-model", developerSetting.OverrideJson);
        var leadSetting = settings.Single(row => row.MembershipId == lead.MembershipId);
        Assert.Equal(initial.ActiveBranchId, leadSetting.BranchId);
        Assert.Equal(4, leadSetting.Revision);
        Assert.All(await context.ConversationBranches.AsNoTracking().Where(row => row.ProjectId == projectId).ToListAsync(),
            row => Assert.Equal(0, row.HistoryClearedAfterSeq));
    }
}
