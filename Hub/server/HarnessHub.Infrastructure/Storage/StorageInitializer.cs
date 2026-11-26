using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Domain;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HarnessHub.Infrastructure.Storage;

public sealed class StorageInitializer : IStorageInitializer
{
    private readonly HarnessHubServerOptions options;
    private readonly SemaphoreSlim gate = new(1, 1);
    private Task? initialization;

    public StorageInitializer(HarnessHubServerOptions options)
    {
        this.options = options;
    }

    public bool IsInitialized => initialization is { IsCompletedSuccessfully: true };

    public Guid? HubInstanceId { get; private set; }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (initialization is { IsCompletedSuccessfully: true })
        {
            return;
        }

        await gate.WaitAsync(cancellationToken);
        try
        {
            if (initialization is { IsCompletedSuccessfully: true })
            {
                return;
            }

            initialization = InitializeCoreAsync(cancellationToken);
            try
            {
                await initialization;
            }
            catch
            {
                initialization = null;
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await InitializeAsync(cancellationToken);
        }
        catch
        {
            return false;
        }

        await using var connection = new SqliteConnection(BuildConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var context = new HarnessHubDbContext(
            new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);

        if (!await context.Database.CanConnectAsync(cancellationToken))
        {
            return false;
        }

        var pending = await context.Database.GetPendingMigrationsAsync(cancellationToken);
        return !pending.Any();
    }

    public string BuildConnectionString()
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = options.ResolveDatabasePath(),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            ForeignKeys = true,
            DefaultTimeout = 5
        };

        return builder.ToString();
    }

    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        var directory = options.ResolveDataDirectory();
        Directory.CreateDirectory(directory);

        await using var connection = new SqliteConnection(BuildConnectionString());
        await connection.OpenAsync(cancellationToken);

        await using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode = WAL;";
            await pragma.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA synchronous = NORMAL;";
            await pragma.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var context = new HarnessHubDbContext(
            new DbContextOptionsBuilder<HarnessHubDbContext>().UseSqlite(connection).Options);

        await context.Database.MigrateAsync(cancellationToken);

        var legacyMembers = await context.ProjectMembers
            .Where(member => member.MembershipId == Guid.Empty)
            .ToListAsync(cancellationToken);
        foreach (var member in legacyMembers)
        {
            member.AssignMembershipId(Guid.NewGuid());
        }

        if (legacyMembers.Count > 0)
        {
            await context.SaveChangesAsync(cancellationToken);
        }

        // conversation-branches.md §12: the migration cannot apply the title rule in SQL, so the initial
        // branches of upgraded conversations take their automatic title from the first top-level text here.
        var untitled = await context.ConversationBranches
            .Where(branch => branch.DeletedAt == null && branch.Ordinal == 1 && branch.AutoTitle == null && branch.MessageCount > 0)
            .ToListAsync(cancellationToken);
        foreach (var branch in untitled)
        {
            var bodies = await context.Messages
                .Where(message => message.BranchId == branch.BranchId && message.ParentMessageId == null && message.Kind == "text")
                .OrderBy(message => message.CreatedAt).ThenBy(message => message.Id)
                .Select(message => message.Body)
                .Take(50)
                .ToListAsync(cancellationToken);
            foreach (var body in bodies)
            {
                if (branch.BackfillAutoTitle(body)) break;
            }
        }

        if (untitled.Count > 0)
        {
            await context.SaveChangesAsync(cancellationToken);
        }

        // Receivers key cursors and sessions by this id, so it is created once per data directory
        // and never regenerated (docs/contracts/acp-participation.md §3).
        var instance = await context.HubInstances.SingleOrDefaultAsync(cancellationToken);
        if (instance is null)
        {
            instance = HubInstance.Create(Guid.NewGuid(), DateTimeOffset.UtcNow);
            context.HubInstances.Add(instance);
            await context.SaveChangesAsync(cancellationToken);
        }

        HubInstanceId = instance.InstanceId;
    }
}
