using HarnessHub.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace HarnessHub.Infrastructure.Storage;

/// <summary>Used only by `dotnet ef`; the application always supplies its own options.</summary>
public sealed class HarnessHubDbContextFactory : IDesignTimeDbContextFactory<HarnessHubDbContext>
{
    public HarnessHubDbContext CreateDbContext(string[] args)
    {
        var path = Path.Combine(Path.GetTempPath(), "harnesshub-design.db");
        var connectionString = $"Data Source={path}";
        var options = new DbContextOptionsBuilder<HarnessHubDbContext>()
            .UseSqlite(connectionString)
            .Options;

        return new HarnessHubDbContext(options);
    }
}
