using System.IO;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace HarnessHub.Client.Data.Local;

/// <summary>
/// Per-conversation UI state that only this computer keeps (2026-11-08 Exia: chats stay on each client):
/// the composer draft, how far the user has read (event sequence) and the conversation branch they chose
/// to look at. Stored in <c>&lt;client&gt;/data/ui-state.db</c> (SQLite), never sent to the service.
/// <para>
/// Everything is read once at start (<see cref="LoadAsync"/>) off the Dispatcher; later changes are queued
/// and written by a single background writer, drafts debounced so typing never waits on the disk. A broken
/// or locked database only loses these conveniences: reads fall back to empty, failed writes are dropped.
/// Draft text is user content: it is written to this local file only, never logged.
/// </para>
/// </summary>
public sealed class UiStateStore : IAsyncDisposable
{
    public const string FileName = "ui-state.db";
    private const int SchemaVersion = 6;
    private static readonly TimeSpan DraftDelay = TimeSpan.FromMilliseconds(600);

    private readonly string connectionString;
    private readonly Channel<Change> changes = Channel.CreateUnbounded<Change>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Dictionary<(Guid ProjectId, Guid? BranchId), CancellationTokenSource> pendingDrafts = [];
    private readonly Lock draftGate = new();
    private readonly Task writer;
    private bool broken;

    /// <param name="directory">The client's own data directory (<c>&lt;client&gt;/data</c>).</param>
    public UiStateStore(string directory)
    {
        FilePath = Path.Combine(directory, FileName);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = FilePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();
        writer = Task.Run(WriteLoopAsync);
    }

    public string FilePath { get; }

    public enum ChatWindowKind { Main, PopOut, Branch }

    public sealed record ChatWindowState(Guid ProjectId, Guid? BranchId, ChatWindowKind Kind);

    /// <summary>What was saved for each conversation, read once at start.</summary>
    public sealed record Snapshot(
        IReadOnlyDictionary<Guid, string> Drafts,
        IReadOnlyDictionary<Guid, long> ReadThrough,
        IReadOnlyDictionary<Guid, Guid> ViewedBranches)
    {
        public static Snapshot Empty { get; } = new(new Dictionary<Guid, string>(), new Dictionary<Guid, long>(), new Dictionary<Guid, Guid>());
        /// <summary>Text drafts saved for branch windows, keyed by conversation and branch. Never falls back to the conversation draft.</summary>
        public IReadOnlyDictionary<(Guid ProjectId, Guid BranchId), string> BranchDrafts { get; init; } = new Dictionary<(Guid, Guid), string>();
        public IReadOnlyDictionary<(Guid ProjectId, Guid BranchId), long> BranchReadThrough { get; init; } = new Dictionary<(Guid, Guid), long>();
        public ChatWindowState? LastWindow { get; init; }
        public ChatWindowState? MainWindow { get; init; }
        public IReadOnlyList<ChatWindowState> PopOuts { get; init; } = [];
    }

    public Task<Snapshot> LoadAsync() => Task.Run(() =>
    {
        try
        {
            using var connection = Open();
            var drafts = new Dictionary<Guid, string>();
            var read = new Dictionary<Guid, long>();
            var branches = new Dictionary<Guid, Guid>();
            var branchRead = new Dictionary<(Guid, Guid), long>();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT project_id, text FROM drafts";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    if (Guid.TryParse(reader.GetString(0), out var id)) drafts[id] = reader.GetString(1);
                }
            }

            var branchDrafts = new Dictionary<(Guid, Guid), string>();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT project_id, branch_id, text FROM branch_drafts";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    if (Guid.TryParse(reader.GetString(0), out var project) && Guid.TryParse(reader.GetString(1), out var branch))
                        branchDrafts[(project, branch)] = reader.GetString(2);
                }
            }

            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT project_id, read_through_seq FROM read_state";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    if (Guid.TryParse(reader.GetString(0), out var id)) read[id] = reader.GetInt64(1);
                }
            }

            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT project_id, branch_id FROM viewed_branch";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    if (Guid.TryParse(reader.GetString(0), out var id) && Guid.TryParse(reader.GetString(1), out var branch)) branches[id] = branch;
                }
            }

            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT project_id, branch_id, read_through_seq FROM branch_read_state";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                    if (Guid.TryParse(reader.GetString(0), out var project) && Guid.TryParse(reader.GetString(1), out var branch))
                        branchRead[(project, branch)] = reader.GetInt64(2);
            }
            ChatWindowState? lastWindow = null;
            var popOuts = new List<ChatWindowState>();
            using (var command = connection.CreateCommand())
            {
                // The last window remains in the v5 slot, so older databases need no data migration.
                command.CommandText = "SELECT project_id, branch_id, kind, 0 AS is_last, position FROM additional_chat_windows " +
                    "UNION ALL SELECT project_id, branch_id, kind, 1, 0 FROM last_chat_window WHERE id = 1 ORDER BY is_last, position";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    if (!Guid.TryParse(reader.GetString(0), out var project)) continue;
                    var branch = !reader.IsDBNull(1) && Guid.TryParse(reader.GetString(1), out var id) ? id : (Guid?)null;
                    var kind = (ChatWindowKind)reader.GetInt32(2);
                    if (!Enum.IsDefined(kind) || (kind == ChatWindowKind.Branch && !branch.HasValue)) continue;
                    var window = new ChatWindowState(project, branch, kind);
                    if (reader.GetInt32(3) == 1) lastWindow = window;
                    if (kind != ChatWindowKind.Main) popOuts.Add(window);
                }
            }
            ChatWindowState? mainWindow = null;
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT project_id, branch_id FROM main_chat_window WHERE id = 1";
                using var reader = command.ExecuteReader();
                if (reader.Read() && Guid.TryParse(reader.GetString(0), out var project))
                {
                    var branch = !reader.IsDBNull(1) && Guid.TryParse(reader.GetString(1), out var id) ? id : (Guid?)null;
                    mainWindow = new ChatWindowState(project, branch, ChatWindowKind.Main);
                }
            }
            return new Snapshot(drafts, read, branches)
            {
                BranchDrafts = branchDrafts, BranchReadThrough = branchRead, LastWindow = lastWindow, MainWindow = mainWindow,
                PopOuts = popOuts
            };
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException)
        {
            broken = true;
            return Snapshot.Empty;
        }
    });

    /// <summary>Saves the main-window composer text after a short pause; empty text removes it.</summary>
    public void SetDraft(Guid projectId, string? text) => QueueDraft((projectId, null), projectId, null, text);

    /// <summary>Saves a branch window's own text after a short pause; never touches the conversation draft.</summary>
    public void SetBranchDraft(Guid projectId, Guid branchId, string? text) => QueueDraft((projectId, branchId), projectId, branchId, text);

    private void QueueDraft((Guid ProjectId, Guid? BranchId) key, Guid projectId, Guid? branchId, string? text)
    {
        CancellationTokenSource delay;
        lock (draftGate)
        {
            if (pendingDrafts.Remove(key, out var previous)) previous.Cancel();
            delay = pendingDrafts[key] = new CancellationTokenSource();
        }

        var value = string.IsNullOrWhiteSpace(text) ? null : text;
        _ = Task.Delay(DraftDelay, delay.Token).ContinueWith(task =>
        {
            lock (draftGate)
            {
                if (pendingDrafts.TryGetValue(key, out var current) && ReferenceEquals(current, delay)) pendingDrafts.Remove(key);
            }

            if (!task.IsCanceled)
                changes.Writer.TryWrite(new Change(branchId is null ? ChangeKind.Draft : ChangeKind.BranchDraft, projectId, value, 0, branchId));
        }, TaskScheduler.Default);
    }

    /// <summary>Remembers how far the user has read; only ever moves forward.</summary>
    public void SetReadThrough(Guid projectId, long seq) =>
        changes.Writer.TryWrite(new Change(ChangeKind.ReadThrough, projectId, null, seq, null));

    public void SetBranchReadThrough(Guid projectId, Guid branchId, long seq) =>
        changes.Writer.TryWrite(new Change(ChangeKind.BranchReadThrough, projectId, null, seq, branchId));

    public void ForgetBranchReadThrough(Guid projectId, Guid branchId) =>
        changes.Writer.TryWrite(new Change(ChangeKind.ForgetBranchReadThrough, projectId, null, 0, branchId));

    /// <summary>The branch the user chose to look at; null forgets it (e.g. it was deleted).</summary>
    public void SetViewedBranch(Guid projectId, Guid? branchId) =>
        changes.Writer.TryWrite(new Change(ChangeKind.ViewedBranch, projectId, null, 0, branchId));

    public void SetChatWindows(ChatWindowState? main, IReadOnlyList<ChatWindowState> popOuts)
    {
        var last = popOuts.LastOrDefault() ?? main;
        if (last is null) return;
        changes.Writer.TryWrite(new Change(ChangeKind.ChatWindows, last.ProjectId, null, 0, last.BranchId, last.Kind,
            popOuts.Count == 0 ? null : main, popOuts.SkipLast(1).ToArray()));
    }

    /// <summary>A deleted branch's window draft must not reappear if a branch with the same id is ever restored.</summary>
    public void ForgetBranchDraft(Guid projectId, Guid branchId)
    {
        lock (draftGate)
        {
            if (pendingDrafts.Remove((projectId, branchId), out var previous)) previous.Cancel();
        }

        changes.Writer.TryWrite(new Change(ChangeKind.ForgetBranchDraft, projectId, null, 0, branchId));
    }

    /// <summary>The conversation is gone (deleted, or belongs to another server): its local UI state goes too.</summary>
    public void Forget(Guid projectId)
    {
        lock (draftGate)
        {
            foreach (var key in pendingDrafts.Keys.Where(key => key.ProjectId == projectId).ToArray())
                if (pendingDrafts.Remove(key, out var previous)) previous.Cancel();
        }

        changes.Writer.TryWrite(new Change(ChangeKind.Forget, projectId, null, 0, null));
    }

    private enum ChangeKind { Draft, BranchDraft, ReadThrough, BranchReadThrough, ForgetBranchReadThrough, ForgetBranchDraft, ViewedBranch, ChatWindows, Forget }

    private sealed record Change(ChangeKind Kind, Guid ProjectId, string? Text, long Seq, Guid? BranchId,
        ChatWindowKind WindowKind = ChatWindowKind.Main, ChatWindowState? MainWindow = null, ChatWindowState[]? AdditionalWindows = null);

    private async Task WriteLoopAsync()
    {
        await foreach (var change in changes.Reader.ReadAllAsync())
        {
            if (broken) continue;
            try
            {
                using var connection = Open();
                using var command = connection.CreateCommand();
                var id = change.ProjectId.ToString("D");
                var now = DateTimeOffset.UtcNow.ToString("O");
                command.Parameters.AddWithValue("$id", id);
                command.Parameters.AddWithValue("$now", now);
                switch (change.Kind)
                {
                    case ChangeKind.Draft when change.Text is null:
                        command.CommandText = "DELETE FROM drafts WHERE project_id = $id";
                        break;
                    case ChangeKind.Draft:
                        command.CommandText = "INSERT INTO drafts(project_id, text, updated_at) VALUES($id, $text, $now) " +
                            "ON CONFLICT(project_id) DO UPDATE SET text = excluded.text, updated_at = excluded.updated_at";
                        command.Parameters.AddWithValue("$text", change.Text);
                        break;
                    case ChangeKind.BranchDraft when change.Text is null:
                        command.CommandText = "DELETE FROM branch_drafts WHERE project_id = $id AND branch_id = $branch";
                        command.Parameters.AddWithValue("$branch", change.BranchId!.Value.ToString("D"));
                        break;
                    case ChangeKind.BranchDraft:
                        command.CommandText = "INSERT INTO branch_drafts(project_id, branch_id, text, updated_at) VALUES($id, $branch, $text, $now) " +
                            "ON CONFLICT(project_id, branch_id) DO UPDATE SET text = excluded.text, updated_at = excluded.updated_at";
                        command.Parameters.AddWithValue("$branch", change.BranchId!.Value.ToString("D"));
                        command.Parameters.AddWithValue("$text", change.Text);
                        break;
                    case ChangeKind.ForgetBranchDraft:
                        command.CommandText = "DELETE FROM branch_drafts WHERE project_id = $id AND branch_id = $branch";
                        command.Parameters.AddWithValue("$branch", change.BranchId!.Value.ToString("D"));
                        break;
                    case ChangeKind.ReadThrough:
                        command.CommandText = "INSERT INTO read_state(project_id, read_through_seq, updated_at) VALUES($id, $seq, $now) " +
                            "ON CONFLICT(project_id) DO UPDATE SET read_through_seq = MAX(read_through_seq, excluded.read_through_seq), updated_at = excluded.updated_at";
                        command.Parameters.AddWithValue("$seq", change.Seq);
                        break;
                    case ChangeKind.ViewedBranch when change.BranchId is null:
                        command.CommandText = "DELETE FROM viewed_branch WHERE project_id = $id";
                        break;
                    case ChangeKind.BranchReadThrough:
                        command.CommandText = "INSERT INTO branch_read_state(project_id, branch_id, read_through_seq, updated_at) VALUES($id, $branch, $seq, $now) " +
                            "ON CONFLICT(project_id, branch_id) DO UPDATE SET read_through_seq = MAX(read_through_seq, excluded.read_through_seq), updated_at = excluded.updated_at";
                        command.Parameters.AddWithValue("$branch", change.BranchId!.Value.ToString("D"));
                        command.Parameters.AddWithValue("$seq", change.Seq);
                        break;
                    case ChangeKind.ForgetBranchReadThrough:
                        command.CommandText = "DELETE FROM branch_read_state WHERE project_id = $id AND branch_id = $branch";
                        command.Parameters.AddWithValue("$branch", change.BranchId!.Value.ToString("D"));
                        break;
                    case ChangeKind.ViewedBranch:
                        command.CommandText = "INSERT INTO viewed_branch(project_id, branch_id, updated_at) VALUES($id, $branch, $now) " +
                            "ON CONFLICT(project_id) DO UPDATE SET branch_id = excluded.branch_id, updated_at = excluded.updated_at";
                        command.Parameters.AddWithValue("$branch", change.BranchId.Value.ToString("D"));
                        break;
                    case ChangeKind.ChatWindows:
                    {
                        using var transaction = connection.BeginTransaction();
                        command.Transaction = transaction;
                        command.CommandText = "INSERT INTO last_chat_window(id, project_id, branch_id, kind) VALUES(1, $id, $branch, $kind) " +
                            "ON CONFLICT(id) DO UPDATE SET project_id = excluded.project_id, branch_id = excluded.branch_id, kind = excluded.kind; " +
                            "DELETE FROM main_chat_window; " +
                            "INSERT INTO main_chat_window(id, project_id, branch_id) SELECT 1, $main, $mainBranch WHERE $main IS NOT NULL; " +
                            "DELETE FROM additional_chat_windows";
                        command.Parameters.AddWithValue("$main", (object?)change.MainWindow?.ProjectId.ToString("D") ?? DBNull.Value);
                        command.Parameters.AddWithValue("$mainBranch", (object?)change.MainWindow?.BranchId?.ToString("D") ?? DBNull.Value);
                        command.Parameters.AddWithValue("$branch", (object?)change.BranchId?.ToString("D") ?? DBNull.Value);
                        command.Parameters.AddWithValue("$kind", (int)change.WindowKind);
                        command.ExecuteNonQuery();
                        command.CommandText = "INSERT INTO additional_chat_windows(project_id, branch_id, kind) VALUES($id, $branch, $kind)";
                        foreach (var window in change.AdditionalWindows!)
                        {
                            command.Parameters["$id"].Value = window.ProjectId.ToString("D");
                            command.Parameters["$branch"].Value = (object?)window.BranchId?.ToString("D") ?? DBNull.Value;
                            command.Parameters["$kind"].Value = (int)window.Kind;
                            command.ExecuteNonQuery();
                        }
                        transaction.Commit();
                        continue;
                    }
                    case ChangeKind.Forget:
                        command.CommandText =
                            "DELETE FROM drafts WHERE project_id = $id; DELETE FROM branch_drafts WHERE project_id = $id; DELETE FROM read_state WHERE project_id = $id; DELETE FROM viewed_branch WHERE project_id = $id; " +
                            "DELETE FROM branch_read_state WHERE project_id = $id; DELETE FROM last_chat_window WHERE project_id = $id; " +
                            "DELETE FROM main_chat_window WHERE project_id = $id; DELETE FROM additional_chat_windows WHERE project_id = $id";
                        break;
                }

                command.ExecuteNonQuery();
            }
            catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException)
            {
                // A busy or broken file only loses this convenience; the next change tries again.
            }
        }
    }

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var setup = connection.CreateCommand();
        setup.CommandText =
            "PRAGMA journal_mode = WAL; PRAGMA busy_timeout = 2000;" +
            "CREATE TABLE IF NOT EXISTS schema_info(version INTEGER NOT NULL);" +
            "CREATE TABLE IF NOT EXISTS drafts(project_id TEXT PRIMARY KEY, text TEXT NOT NULL, updated_at TEXT NOT NULL);" +
            "CREATE TABLE IF NOT EXISTS branch_drafts(project_id TEXT NOT NULL, branch_id TEXT NOT NULL, text TEXT NOT NULL, updated_at TEXT NOT NULL, PRIMARY KEY(project_id, branch_id));" +
            "CREATE TABLE IF NOT EXISTS read_state(project_id TEXT PRIMARY KEY, read_through_seq INTEGER NOT NULL, updated_at TEXT NOT NULL);" +
            "CREATE TABLE IF NOT EXISTS branch_read_state(project_id TEXT NOT NULL, branch_id TEXT NOT NULL, read_through_seq INTEGER NOT NULL, updated_at TEXT NOT NULL, PRIMARY KEY(project_id, branch_id));" +
            "CREATE TABLE IF NOT EXISTS viewed_branch(project_id TEXT PRIMARY KEY, branch_id TEXT NOT NULL, updated_at TEXT NOT NULL);" +
            "CREATE TABLE IF NOT EXISTS last_chat_window(id INTEGER PRIMARY KEY CHECK(id = 1), project_id TEXT NOT NULL, branch_id TEXT, kind INTEGER NOT NULL);" +
            "CREATE TABLE IF NOT EXISTS main_chat_window(id INTEGER PRIMARY KEY CHECK(id = 1), project_id TEXT NOT NULL, branch_id TEXT);" +
            "CREATE TABLE IF NOT EXISTS additional_chat_windows(position INTEGER PRIMARY KEY, project_id TEXT NOT NULL, branch_id TEXT, kind INTEGER NOT NULL);" +
            $"INSERT INTO schema_info(version) SELECT {SchemaVersion} WHERE NOT EXISTS (SELECT 1 FROM schema_info);" +
            $"UPDATE schema_info SET version = {SchemaVersion} WHERE version < {SchemaVersion};";
        setup.ExecuteNonQuery();
        return connection;
    }

    /// <summary>Writes what is queued (pending drafts immediately) before the client exits.</summary>
    public async ValueTask DisposeAsync()
    {
        List<CancellationTokenSource> pending;
        lock (draftGate)
        {
            pending = [.. pendingDrafts.Values];
            pendingDrafts.Clear();
        }

        foreach (var delay in pending) delay.Cancel();
        changes.Writer.TryComplete();
        // No UI context: a caller that blocks the Dispatcher on this (exit path, checks) must not deadlock.
        await writer.ConfigureAwait(false);
    }

    /// <summary>Flushes a draft right away (closing the client must not lose the last typed text).</summary>
    public void FlushDraft(Guid projectId, string? text) => FlushDraft(projectId, null, text);

    /// <summary>Flushes a branch window's draft; closing one window must not disturb another branch's text.</summary>
    public void FlushBranchDraft(Guid projectId, Guid branchId, string? text) => FlushDraft(projectId, branchId, text);

    private void FlushDraft(Guid projectId, Guid? branchId, string? text)
    {
        var key = (projectId, branchId);
        lock (draftGate)
        {
            if (pendingDrafts.Remove(key, out var previous)) previous.Cancel();
        }

        changes.Writer.TryWrite(new Change(branchId is null ? ChangeKind.Draft : ChangeKind.BranchDraft, projectId,
            string.IsNullOrWhiteSpace(text) ? null : text, 0, branchId));
    }
}
