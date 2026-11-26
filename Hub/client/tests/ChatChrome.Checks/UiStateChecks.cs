using System.IO;
using HarnessHub.Client.Data.Local;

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
        try
        {
            var store = new UiStateStore(directory);
            Assert(Wait(store.LoadAsync()).Drafts.Count == 0, "a new store is empty");
            store.SetDraft(a, "固定测试草稿");
            store.SetReadThrough(a, 40);
            store.SetReadThrough(a, 12);
            store.SetViewedBranch(a, branch);
            store.SetDraft(b, "很快被清空");
            store.SetDraft(b, "");
            store.FlushDraft(b, "关闭前最后一句");
            Wait(store.DisposeAsync().AsTask());

            var reopened = new UiStateStore(directory);
            var saved = Wait(reopened.LoadAsync());
            Assert(saved.ReadThrough.GetValueOrDefault(a) == 40, "the read position only moves forward and survives a restart");
            Assert(saved.ViewedBranches.GetValueOrDefault(a) == branch, "the chosen branch survives a restart");
            Assert(saved.Drafts.GetValueOrDefault(b) == "关闭前最后一句", "a flushed draft is written even when closing before the debounce");
            // The debounced draft of `a` was cancelled by DisposeAsync; the window flushes every draft on shutdown instead.

            reopened.SetViewedBranch(a, null);
            reopened.Forget(b);
            Wait(reopened.DisposeAsync().AsTask());
            var checking = new UiStateStore(directory);
            var cleared = Wait(checking.LoadAsync());
            Wait(checking.DisposeAsync().AsTask());
            Assert(!cleared.ViewedBranches.ContainsKey(a) && !cleared.Drafts.ContainsKey(b) && cleared.ReadThrough.ContainsKey(a),
                "forgetting a branch / a conversation removes only that state");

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
