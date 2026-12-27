using System.IO;
using HarnessHub.Client.Data.Local;
using Microsoft.Data.Sqlite;

/// <summary>
/// Local per-conversation UI state (draft, read position, chosen branch) survives a restart, the read position
/// only moves forward, a flushed draft is kept even when the client closes before the debounce, and a broken
/// file degrades to "nothing saved" instead of failing start-up. Temporary directory only; fixed fake text.
/// </summary>
internal static class UiStateChecks
{
    public static void Run()
    {
        var directory = Path.Combine(Path.GetTempPath(), "HarnessHub-ui-state-checks-" + Guid.NewGuid().ToString("N"));
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var branch = Guid.NewGuid();
        var branchA = Guid.NewGuid();
        var branchB = Guid.NewGuid();
        var branchC = Guid.NewGuid();
        try
        {
            var store = new UiStateStore(directory);
            Assert(Wait(store.LoadAsync()).Drafts.Count == 0, "a new store is empty");
            store.SetDraft(a, "固定测试草稿");
            store.SetReadThrough(a, 40);
            store.SetReadThrough(a, 12);
            store.SetViewedBranch(a, branch);
            store.FlushDraft(a, "普通会话草稿");
            store.FlushBranchDraft(a, branchA, "分支 A 草稿");
            store.FlushBranchDraft(a, branchB, "分支 B 草稿");
            store.FlushBranchDraft(b, branchC, "另一项目分支草稿");
            store.SetDraft(b, "很快被清空");
            store.SetDraft(b, "");
            store.FlushDraft(b, "关闭前最后一句");
            var main = new UiStateStore.ChatWindowState(a, branch, UiStateStore.ChatWindowKind.Main);
            var popOut = new UiStateStore.ChatWindowState(b, branchC, UiStateStore.ChatWindowKind.Branch);
            var pinned = new UiStateStore.ChatWindowState(a, branchA, UiStateStore.ChatWindowKind.Branch);
            var ordinary = new UiStateStore.ChatWindowState(b, null, UiStateStore.ChatWindowKind.PopOut);
            store.SetChatWindows(main, [pinned, ordinary, popOut]);
            Wait(store.DisposeAsync().AsTask());

            var reopened = new UiStateStore(directory);
            var saved = Wait(reopened.LoadAsync());
            Assert(saved.MainWindow == main && saved.LastWindow == popOut && saved.PopOuts.SequenceEqual([pinned, ordinary, popOut]),
                "the independent windows or their order did not survive restart");
            Assert(saved.ReadThrough.GetValueOrDefault(a) == 40, "the read position only moves forward and survives a restart");
            Assert(saved.ViewedBranches.GetValueOrDefault(a) == branch, "the chosen branch survives a restart");
            Assert(saved.Drafts.GetValueOrDefault(b) == "关闭前最后一句", "a flushed draft is written even when closing before the debounce");
            Assert(saved.Drafts.GetValueOrDefault(a) == "普通会话草稿", "branch draft overwrote the normal conversation draft");
            Assert(saved.BranchDrafts.GetValueOrDefault((a, branchA)) == "分支 A 草稿"
                && saved.BranchDrafts.GetValueOrDefault((a, branchB)) == "分支 B 草稿",
                "branch drafts were not isolated by project and branch");
            Assert(!saved.BranchDrafts.ContainsKey((b, branchA)) && saved.BranchDrafts.GetValueOrDefault((b, branchC)) == "另一项目分支草稿",
                "a different project leaked a branch draft");
            // The debounced draft of `a` was cancelled by DisposeAsync; the window flushes every draft on shutdown instead.

            reopened.ForgetBranchDraft(a, branchA);
            reopened.SetViewedBranch(a, null);
            reopened.Forget(b);
            Wait(reopened.DisposeAsync().AsTask());
            var checking = new UiStateStore(directory);
            var cleared = Wait(checking.LoadAsync());
            Assert(cleared.MainWindow == main && cleared.LastWindow is null && cleared.PopOuts.SequenceEqual([pinned]),
                "forgetting a project did not preserve the other windows");
            checking.SetChatWindows(main, []);
            Wait(checking.DisposeAsync().AsTask());
            var mainOnly = Wait(checking.LoadAsync());
            Assert(mainOnly.MainWindow is null && mainOnly.LastWindow == main && mainOnly.PopOuts.Count == 0,
                "saving only the main chat retained a companion selection");
            Assert(!cleared.ViewedBranches.ContainsKey(a) && !cleared.Drafts.ContainsKey(b) && cleared.ReadThrough.ContainsKey(a),
                "forgetting a branch / a conversation removes only that state");
            Assert(!cleared.BranchDrafts.ContainsKey((a, branchA)) && cleared.BranchDrafts.ContainsKey((a, branchB))
                && !cleared.BranchDrafts.ContainsKey((b, branchC)),
                "forgetting one branch removed the wrong branch draft or conversation cleanup left one behind");
            Assert(cleared.Drafts.GetValueOrDefault(a) == "普通会话草稿", "branch cleanup removed the normal conversation draft");

            // A v3 database has no branch_drafts table: opening it must migrate in place and keep the old normal draft.
            var legacyDirectory = Path.Combine(Path.GetTempPath(), "HarnessHub-ui-state-legacy-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(legacyDirectory);
            try
            {
                using (var legacy = new SqliteConnection(new SqliteConnectionStringBuilder
                    { DataSource = Path.Combine(legacyDirectory, UiStateStore.FileName), Pooling = false }.ToString()))
                {
                    legacy.Open();
                    using var command = legacy.CreateCommand();
                    command.CommandText =
                        "CREATE TABLE schema_info(version INTEGER NOT NULL); INSERT INTO schema_info(version) VALUES(3);" +
                        "CREATE TABLE drafts(project_id TEXT PRIMARY KEY, text TEXT NOT NULL, updated_at TEXT NOT NULL);" +
                        $"INSERT INTO drafts(project_id, text, updated_at) VALUES('{a:D}', '旧库普通草稿', '2026-01-01T00:00:00Z');";
                    command.ExecuteNonQuery();
                }
                var migrated = new UiStateStore(legacyDirectory);
                var old = Wait(migrated.LoadAsync());
                Assert(old.Drafts.GetValueOrDefault(a) == "旧库普通草稿" && old.BranchDrafts.Count == 0,
                    "v3 migration lost the normal draft or invented a branch draft");
                migrated.FlushBranchDraft(a, branchB, "迁移后分支草稿");
                Wait(migrated.DisposeAsync().AsTask());
                var afterMigration = new UiStateStore(legacyDirectory);
                var after = Wait(afterMigration.LoadAsync());
                Wait(afterMigration.DisposeAsync().AsTask());
                Assert(after.Drafts.GetValueOrDefault(a) == "旧库普通草稿" && after.BranchDrafts.GetValueOrDefault((a, branchB)) == "迁移后分支草稿",
                    "v3 database did not migrate branch_drafts while preserving the project draft");
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                try { Directory.Delete(legacyDirectory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }

            // A damaged file reads as empty instead of failing.
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.WriteAllText(Path.Combine(directory, UiStateStore.FileName), "not a database");
            foreach (var extra in new[] { "-wal", "-shm" }) File.Delete(Path.Combine(directory, UiStateStore.FileName + extra));
            var broken = new UiStateStore(directory);
            Assert(Wait(broken.LoadAsync()).Drafts.Count == 0, "a damaged state file degrades to empty");
            broken.SetDraft(a, "不会崩溃");
            Wait(broken.DisposeAsync().AsTask());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        Console.WriteLine("PASS: local UI state (draft, read position, chosen branch) persistence");
    }

    // Blocking waits on the Dispatcher thread: the store never resumes on the UI context, so this cannot deadlock;
    // a generous timeout turns a regression into a failure instead of a hung check run.
    private static T Wait<T>(Task<T> task)
    {
        if (!task.Wait(TimeSpan.FromSeconds(20))) throw new InvalidOperationException("FAIL: UiStateStore operation timed out");
        return task.GetAwaiter().GetResult();
    }

    private static void Wait(Task task)
    {
        if (!task.Wait(TimeSpan.FromSeconds(20))) throw new InvalidOperationException("FAIL: UiStateStore operation timed out");
        task.GetAwaiter().GetResult();
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + message);
    }
}
