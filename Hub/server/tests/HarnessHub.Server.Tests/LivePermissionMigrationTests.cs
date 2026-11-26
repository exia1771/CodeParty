using HarnessHub.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class LivePermissionMigrationTests
{
    [Fact]
    public void Live_permission_migration_snapshot_matches_the_current_runtime_model()
    {
        using var context = new HarnessHubDbContextFactory().CreateDbContext([]);
        // The relational model comparison does not connect to a database or run migrations.
        Assert.False(context.Database.HasPendingModelChanges());
    }
}
