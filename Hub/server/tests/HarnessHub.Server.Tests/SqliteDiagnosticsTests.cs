using HarnessHub.Application;
using HarnessHub.Application.Diagnostics;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Errors;
using HarnessHub.Domain;
using HarnessHub.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class SqliteDiagnosticsTests
{
    [Fact]
    public async Task Wal_reader_can_read_a_committed_snapshot_while_a_writer_holds_the_write_lock()
    {
        var directory = TempDirectory();
        try
        {
            var options = Options(directory);
            var sink = new CapturingDiagnosticSink();
            var factory = new SqliteDataSessionFactory(options, new RequestDiagnostics(sink));
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, options.DatabaseFileName),
                Cache = SqliteCacheMode.Private,
                Pooling = false
            }.ToString();
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode = WAL;";
            Assert.Equal("wal", await command.ExecuteScalarAsync());
            command.CommandText = "CREATE TABLE teams (id INTEGER PRIMARY KEY);";
            await command.ExecuteNonQueryAsync();

            await using var writer = connection.BeginTransaction(deferred: false);
            command.Transaction = writer;
            command.CommandText = "INSERT INTO teams VALUES (1);";
            await command.ExecuteNonQueryAsync();

            await using (var reader = await factory.BeginReadAsync(CancellationToken.None))
            {
                Assert.Equal(0, await reader.QueryNoTracking<Team>().CountAsync());
                await writer.CommitAsync();
                Assert.Equal(0, await reader.QueryNoTracking<Team>().CountAsync());
            }

            await using var nextReader = await factory.BeginReadAsync(CancellationToken.None);
            Assert.Equal(1, await nextReader.QueryNoTracking<Team>().CountAsync());
        }
        finally
        {
            Delete(directory);
        }
    }

    [Fact]
    public async Task Write_session_records_each_phase()
    {
        var directory = TempDirectory();
        try
        {
            var options = Options(directory);
            var sink = new CapturingDiagnosticSink();
            var diagnostics = new RequestDiagnostics(sink);
            var factory = new SqliteDataSessionFactory(options, diagnostics);

            using (var scope = diagnostics.Begin("req-sqlite", "POST", "/test/sqlite"))
            {
                await using (var session = await factory.BeginWriteAsync(CancellationToken.None))
                {
                    await session.SaveChangesAsync(CancellationToken.None);
                    await session.CommitAsync(CancellationToken.None);
                }

                await Task.Delay(550);
                scope.Complete(200, "OK", stream: false, aborted: false);
            }

            var record = Assert.Single(sink.Requests);
            Assert.True(record.ElapsedMs >= RequestDiagnostics.SlowRequestMilliseconds);
            Assert.True(record.OpenMs >= 0);
            Assert.True(record.BeginMs >= 0);
            Assert.True(record.SaveMs >= 0);
            Assert.True(record.CommitMs >= 0);
            Assert.Equal(0L, record.Busy);
            Assert.Equal(0L, record.Locked);
        }
        finally
        {
            Delete(directory);
        }
    }

    [Fact]
    public async Task Busy_write_records_code_phase_and_counters()
    {
        var directory = TempDirectory();
        try
        {
            var options = Options(directory);
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, options.DatabaseFileName),
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Shared,
                Pooling = false,
                ForeignKeys = true
            }.ToString();

            await using (var initialization = new SqliteConnection(connectionString))
            {
                await initialization.OpenAsync();
                await using var command = initialization.CreateCommand();
                command.CommandText = "CREATE TABLE IF NOT EXISTS lock_probe (id INTEGER);";
                await command.ExecuteNonQueryAsync();
            }

            await using var locked = new SqliteConnection(connectionString);
            await locked.OpenAsync();
            using var transaction = locked.BeginTransaction(deferred: false);

            var sink = new CapturingDiagnosticSink();
            var diagnostics = new RequestDiagnostics(sink);
            var factory = new SqliteDataSessionFactory(options, diagnostics);

            using (var scope = diagnostics.Begin("req-busy", "POST", "/test/busy"))
            {
                var exception = await Assert.ThrowsAsync<BusinessException>(
                    () => factory.BeginWriteAsync(CancellationToken.None));
                Assert.Equal(BusinessErrorCodes.StorageBusy, exception.Code);
                scope.Complete(503, exception.Code, stream: false, aborted: false);
            }

            Assert.Equal(1L, diagnostics.BusyTotal + diagnostics.LockedTotal);
            var busy = Assert.Single(sink.Busy);
            Assert.Contains(busy.Code, new[] { 5, 6 });
            Assert.Equal("begin", busy.Phase);
            Assert.Equal("req-busy", busy.RequestId);

            var record = Assert.Single(sink.Requests);
            Assert.Equal(503, record.Status);
            Assert.Equal(BusinessErrorCodes.StorageBusy, record.ResultCode);
            Assert.True(record.BeginMs > 0);
            Assert.Equal(1L, record.Busy + record.Locked);

            await transaction.DisposeAsync();
            await using var recovered = await factory.BeginWriteAsync(CancellationToken.None);
            await recovered.CommitAsync(CancellationToken.None);
        }
        finally
        {
            Delete(directory);
        }
    }

    [Fact]
    public async Task Concurrent_writes_queue_in_process_without_busy_failures_and_preserve_wal_reads()
    {
        var directory = TempDirectory();
        try
        {
            var options = Options(directory);
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, options.DatabaseFileName),
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private,
                Pooling = false
            }.ToString();
            await using (var initialization = new SqliteConnection(connectionString))
            {
                await initialization.OpenAsync();
                await using var command = initialization.CreateCommand();
                command.CommandText = "PRAGMA journal_mode = WAL; CREATE TABLE IF NOT EXISTS teams (id INTEGER PRIMARY KEY);";
                await command.ExecuteNonQueryAsync();
            }

            var sink = new CapturingDiagnosticSink();
            var diagnostics = new RequestDiagnostics(sink);
            var factory = new SqliteDataSessionFactory(options, diagnostics);

            var first = await factory.BeginWriteAsync(CancellationToken.None);
            var secondTask = factory.BeginWriteAsync(CancellationToken.None);
            await Task.Delay(30);
            Assert.False(secondTask.IsCompleted);

            // WAL read sessions remain concurrent while a writer holds the in-process write gate.
            await using (var reader = await factory.BeginReadAsync(CancellationToken.None))
            {
                Assert.Equal(0, await reader.QueryNoTracking<Team>().CountAsync());
            }

            // Cancelling a queued writer must leave the write gate intact.
            using var cancelled = new CancellationTokenSource();
            var cancelledTask = factory.BeginWriteAsync(cancelled.Token);
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledTask);

            // Disposing without committing must also release the write gate cleanly.
            await first.DisposeAsync();

            var second = await secondTask;
            await second.CommitAsync(CancellationToken.None);
            await second.DisposeAsync();

            var activeWriters = 0;
            var maxConcurrentWriters = 0;
            var writeTasks = Enumerable.Range(0, 6).Select(async _ =>
            {
                await using var session = await factory.BeginWriteAsync(CancellationToken.None);
                var current = Interlocked.Increment(ref activeWriters);
                UpdateMax(ref maxConcurrentWriters, current);
                await Task.Delay(10);
                await session.SaveChangesAsync(CancellationToken.None);
                await session.CommitAsync(CancellationToken.None);
                Interlocked.Decrement(ref activeWriters);
            });
            await Task.WhenAll(writeTasks);

            Assert.Equal(1, maxConcurrentWriters);
            Assert.Equal(0L, diagnostics.BusyTotal);
            Assert.Equal(0L, diagnostics.LockedTotal);
        }
        finally
        {
            Delete(directory);
        }
    }

    private static void UpdateMax(ref int target, int candidate)
    {
        int current;
        while (candidate > (current = Volatile.Read(ref target)))
        {
            if (Interlocked.CompareExchange(ref target, candidate, current) == current)
            {
                return;
            }
        }
    }

    private static HarnessHubServerOptions Options(string directory) => new()
    {
        AppDataDirectory = directory,
        DatabaseFileName = "harnesshub.db"
    };

    private static string TempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "harnesshub-sqlite-diagnostics", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void Delete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
