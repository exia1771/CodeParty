using System.Diagnostics;
using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Diagnostics;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Errors;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HarnessHub.Infrastructure.Storage;

public sealed class SqliteDataSessionFactory : IDataSessionFactory
{
    private readonly HarnessHubServerOptions options;
    private readonly RequestDiagnostics diagnostics;
    private readonly string connectionString;
    // Serialize in-process write transactions in FIFO order so writers wake immediately
    // on commit/rollback instead of burning SQLite's polling busy_timeout.
    private readonly SemaphoreSlim writeGate = new(1, 1);

    public SqliteDataSessionFactory(HarnessHubServerOptions options, RequestDiagnostics diagnostics)
    {
        this.options = options;
        this.diagnostics = diagnostics;
        var path = options.ResolveDatabasePath();
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            ForeignKeys = true,
            DefaultTimeout = 5
        };

        connectionString = builder.ToString();
    }

    public Task<IDataSession> BeginReadAsync(CancellationToken cancellationToken) =>
        BeginAsync(isWrite: false, cancellationToken);

    public Task<IDataSession> BeginWriteAsync(CancellationToken cancellationToken) =>
        BeginAsync(isWrite: true, cancellationToken);

    private async Task<IDataSession> BeginAsync(bool isWrite, CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(connectionString);
        var phase = "open";
        SemaphoreSlim? heldWriteGate = null;
        SqliteTransaction? transaction = null;
        try
        {
            var openedAt = Stopwatch.GetTimestamp();
            await connection.OpenAsync(cancellationToken);
            await ExecutePragmaAsync(connection, "PRAGMA foreign_keys = ON;", cancellationToken);
            await ExecutePragmaAsync(connection, "PRAGMA busy_timeout = 5000;", cancellationToken);
            diagnostics.RecordOpen(RequestDiagnostics.Microseconds(openedAt, Stopwatch.GetTimestamp()));

            phase = "begin";
            var beganAt = Stopwatch.GetTimestamp();
            try
            {
                if (isWrite)
                {
                    await writeGate.WaitAsync(cancellationToken);
                    heldWriteGate = writeGate;
                }

                // WAL readers can see a committed snapshot while a writer is active.
                transaction = connection.BeginTransaction(deferred: !isWrite);
            }
            finally
            {
                diagnostics.RecordBegin(RequestDiagnostics.Microseconds(beganAt, Stopwatch.GetTimestamp()));
            }

            var context = new HarnessHubDbContext(
                new DbContextOptionsBuilder<HarnessHubDbContext>()
                    .UseSqlite(connection)
                    .Options);

            // EF must not open a second (nested) transaction; the session owns this one.
            context.Database.UseTransaction(transaction);

            var gate = heldWriteGate;
            heldWriteGate = null;
            return new EfDataSession(context, connection, transaction, diagnostics, gate);
        }
        catch (Exception exception) when (FindBusy(exception) is { } busy)
        {
            diagnostics.RecordBusy(busy.SqliteErrorCode, phase);
            await CleanupFailedBeginAsync(transaction, connection, heldWriteGate);
            throw new BusinessException(
                BusinessErrorCodes.StorageBusy,
                "The local database is busy; retry shortly.",
                retryable: true,
                innerException: exception);
        }
        catch
        {
            await CleanupFailedBeginAsync(transaction, connection, heldWriteGate);
            throw;
        }
    }

    private static async Task CleanupFailedBeginAsync(
        SqliteTransaction? transaction,
        SqliteConnection connection,
        SemaphoreSlim? heldWriteGate)
    {
        try
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync();
            }

            await connection.DisposeAsync();
        }
        finally
        {
            heldWriteGate?.Release();
        }
    }

    private static async Task ExecutePragmaAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static bool IsBusy(SqliteException exception) =>
        exception.SqliteErrorCode is 5 or 6;

    internal static SqliteException? FindBusy(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqlite && IsBusy(sqlite)) return sqlite;
        }

        return null;
    }
}

internal sealed class EfDataSession : IDataSession
{
    private readonly HarnessHubDbContext context;
    private readonly SqliteConnection connection;
    private readonly SqliteTransaction transaction;
    private readonly RequestDiagnostics diagnostics;
    private SemaphoreSlim? writeGate;
    private bool disposed;

    public EfDataSession(
        HarnessHubDbContext context,
        SqliteConnection connection,
        SqliteTransaction transaction,
        RequestDiagnostics diagnostics,
        SemaphoreSlim? writeGate)
    {
        this.context = context;
        this.connection = connection;
        this.transaction = transaction;
        this.diagnostics = diagnostics;
        this.writeGate = writeGate;
    }

    public IQueryable<T> Query<T>() where T : class => context.Set<T>();

    public IQueryable<T> QueryNoTracking<T>() where T : class => context.Set<T>().AsNoTracking();

    public void Add<T>(T entity) where T : class => context.Add(entity);

    public void Remove<T>(T entity) where T : class => context.Remove(entity);

    public async Task SaveChangesAsync(CancellationToken cancellationToken)
    {
        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (SqliteDataSessionFactory.FindBusy(exception) is { } busy)
        {
            diagnostics.RecordBusy(busy.SqliteErrorCode, "save");
            throw;
        }
        finally
        {
            diagnostics.RecordSave(RequestDiagnostics.Microseconds(startedAt, Stopwatch.GetTimestamp()));
        }
    }

    public async Task CommitAsync(CancellationToken cancellationToken)
    {
        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception exception) when (SqliteDataSessionFactory.FindBusy(exception) is { } busy)
        {
            diagnostics.RecordBusy(busy.SqliteErrorCode, "commit");
            throw;
        }
        finally
        {
            diagnostics.RecordCommit(RequestDiagnostics.Microseconds(startedAt, Stopwatch.GetTimestamp()));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        try
        {
            await transaction.DisposeAsync();
            await context.DisposeAsync();
            await connection.DisposeAsync();
        }
        finally
        {
            Interlocked.Exchange(ref writeGate, null)?.Release();
        }
    }
}
