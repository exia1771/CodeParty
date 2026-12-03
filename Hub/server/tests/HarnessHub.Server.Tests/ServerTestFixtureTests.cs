using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>Verifies <see cref="ServerTestFixture"/> startup ordering matches production storage-first initialization.</summary>
public sealed class ServerTestFixtureTests
{
    [Fact]
    public async Task Repeated_fixture_startup_initializes_wal_and_schema_before_background_sweeps()
    {
        for (var iteration = 0; iteration < 5; iteration++)
        {
            await using var fixture = new ServerTestFixture();
            await fixture.InitializeAsync();

            var initializer = fixture.GetService<IStorageInitializer>();
            Assert.True(initializer.IsInitialized);
            Assert.NotNull(initializer.HubInstanceId);

            var options = fixture.GetService<HarnessHubServerOptions>();
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = options.ResolveDatabasePath(),
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private,
                Pooling = false
            }.ToString();

            await using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var pragma = connection.CreateCommand();
                pragma.CommandText = "PRAGMA journal_mode;";
                Assert.Equal("wal", Assert.IsType<string>(await pragma.ExecuteScalarAsync()));

                await using var context = new HarnessHubDbContext(
                    new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);
                Assert.Empty(await context.Database.GetPendingMigrationsAsync());
            }

            var world = await fixture.CreateWorldAsync(includeReviewer: false);
            Assert.NotEqual(Guid.Empty, world.Project.ProjectId);

            Assert.DoesNotContain(
                fixture.Logs.Lines,
                line => line.Contains("Branch session restart close failed", StringComparison.Ordinal));
        }
    }
}
