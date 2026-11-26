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

public sealed class BranchPermissionPolicyMigrationTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    [Fact]
    public async Task Legacy_explicit_base_and_closed_branch_modes_become_overrides_without_touching_native_identity()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var admin = fixture.GetService<IAdminService>();
        var queries = fixture.GetService<IQueryService>();
        var projectId = world.Project.ProjectId;
        var initial = await queries.GetConversationBranchesAsync(projectId);
        var branches = (await admin.CreateConversationBranchAsync(projectId, new CreateConversationBranchCommand
        { ExpectedActiveBranchId = initial.ActiveBranchId, ExpectedBranchRevision = initial.BranchRevision, CreateOnly = true }, fixture.Options())).Data;
        var other = branches.Branches.Single(item => item.BranchId != initial.ActiveBranchId).BranchId;
        var members = (await queries.GetMembersAsync(projectId)).Members;
        var developer = members.Single(item => item.AgentId == world.Developer.Agent.AgentId);
        var lead = members.Single(item => item.AgentId == world.Lead.Agent.AgentId);
        var database = new HarnessHubServerOptions { AppDataDirectory = fixture.DataDirectory }.ResolveDatabasePath();
        await using var connection = new SqliteConnection($"Data Source={database};Pooling=False");
        await connection.OpenAsync();
        await using var context = new HarnessHubDbContext(new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261111120334_AddReceiverEventFailures");
        await using (var seed = connection.CreateCommand())
        {
            seed.CommandText = """
                UPDATE project_members SET permission_mode='full_access',permission_revision=7,session_branch_id=$base
                    WHERE project_id=$project AND membership_id=$developer;
                UPDATE project_members SET permission_mode='workspace_write',permission_revision=4,session_branch_id=NULL
                    WHERE project_id=$project AND membership_id=$lead;
                """;
            seed.Parameters.AddWithValue("$project", projectId.ToString());
            seed.Parameters.AddWithValue("$developer", developer.MembershipId.ToString());
            seed.Parameters.AddWithValue("$lead", lead.MembershipId.ToString());
            seed.Parameters.AddWithValue("$base", initial.ActiveBranchId.ToString());
            await seed.ExecuteNonQueryAsync();
        }
        var oldBranch = BranchSession.Create(projectId, developer.AgentId, developer.MembershipId, other, world.Developer.Connector.ConnectorId, DateTimeOffset.UtcNow);
        oldBranch.RequestSession(Guid.NewGuid(), null, 19, other, "fresh", "workspace_write");
        oldBranch.RequestPermissionMode("workspace_write");
        oldBranch.CloseSession("user", DateTimeOffset.UtcNow);
        context.BranchSessions.Add(oldBranch);
        await context.SaveChangesAsync();
        var generation = oldBranch.SessionGeneration;
        var request = oldBranch.SessionRequestId;
        await migrator.MigrateAsync();
        context.ChangeTracker.Clear();
        var settings = await context.BranchPermissionOverrides.AsNoTracking().Where(item => item.ProjectId == projectId).ToListAsync();
        Assert.Equal(3, settings.Count);
        Assert.Equal("full_access", settings.Single(item => item.BranchId == initial.ActiveBranchId && item.MembershipId == developer.MembershipId).PermissionMode);
        Assert.Equal("workspace_write", settings.Single(item => item.BranchId == initial.ActiveBranchId && item.MembershipId == lead.MembershipId).PermissionMode);
        Assert.Equal("workspace_write", settings.Single(item => item.BranchId == other && item.MembershipId == developer.MembershipId).PermissionMode);
        var stored = await context.BranchSessions.AsNoTracking().SingleAsync(item => item.MembershipId == developer.MembershipId);
        Assert.Equal(generation, stored.SessionGeneration);
        Assert.Equal(request, stored.SessionRequestId);
        Assert.Equal(19, stored.HistoryAfterEventSeq);
        Assert.NotNull(stored.SessionClosedAt);
        Assert.Equal(7, (await context.ProjectMembers.AsNoTracking().SingleAsync(item => item.MembershipId == developer.MembershipId)).PermissionRevision);
    }
}
