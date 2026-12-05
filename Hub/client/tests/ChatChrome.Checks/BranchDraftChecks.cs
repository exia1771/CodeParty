using System.IO;
using System.Windows;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Data.Local;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts;

internal static class BranchDraftChecks
{
    public static void Run()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var directory = Path.Combine(Path.GetTempPath(), "HarnessHub-branch-draft-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var hub = new ConversationBranchChecks.BranchHub();
        var store = new UiStateStore(directory);
        var model = new MainWindowViewModel(new Info(), hub.Queries, hub.Commands, hub.Admin, hub.Events,
            new AvatarStore(Path.Combine(directory, "avatars"))) { UiState = store };
        var main = new MainWindow(model) { Width = 1200, Height = 800, ShowActivated = false, ShowInTaskbar = false };
        main.Show();
        try
        {
            WaitFor(() => !model.IsLoading, 10000);
            var group = new GroupViewModel("分支草稿", "合成数据", [], [],
                new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
            model.Groups.Add(group);
            model.SelectedGroup = group;
            WaitFor(() => group.Branches is { IsListLoaded: true }, 10000);
            group.Draft = "普通会话草稿";

            var b2 = Open(hub.B2);
            Assert(b2.Draft.Length == 0 && b2.IsBranchView, "a new branch window inherited the normal conversation draft");
            b2.Draft = "B2 草稿";
            Close(b2);
            var b2Again = Open(hub.B2);
            Assert(b2Again.Draft == "B2 草稿", "branch close/reopen lost its own text draft");
            Close(b2Again);

            var b3 = Open(hub.B3);
            Assert(b3.Draft.Length == 0, "opening another branch inherited B2's draft");
            b3.Draft = "B3 草稿";
            Close(b3);
            var b3Again = Open(hub.B3);
            Assert(b3Again.Draft == "B3 草稿" && group.Draft == "普通会话草稿", "branch switching mixed drafts or touched the normal conversation draft");
            Close(b3Again);

            var b2Reopen = Open(hub.B2);
            b2Reopen.Draft = "失败后保留";
            hub.RejectNextSend = true;
            b2Reopen.SendCommand.Execute(null);
            WaitFor(() => b2Reopen.Draft == "失败后保留" && b2Reopen.HasBranchNotice, 10000);
            Close(b2Reopen);
            var afterFailure = Open(hub.B2);
            Assert(afterFailure.Draft == "失败后保留", "a failed branch send did not retain and persist the draft");

            hub.RejectNextSend = false;
            afterFailure.Draft = "成功后清空";
            afterFailure.DismissBranchNoticeCommand.Execute(null);
            afterFailure.SendCommand.Execute(null);
            WaitFor(() => afterFailure.Draft.Length == 0, 10000);
            Close(afterFailure);
            var afterSuccess = Open(hub.B2);
            Assert(afterSuccess.Draft.Length == 0, "a successful branch send left the branch draft behind");
            Assert(group.Draft == "普通会话草稿", "branch send cleared or changed the normal conversation draft");
            Close(afterSuccess);

            main.Close();
            store.DisposeAsync().AsTask().GetAwaiter().GetResult();
            var reopened = new UiStateStore(directory);
            var saved = reopened.LoadAsync().GetAwaiter().GetResult();
            Assert(saved.BranchDrafts.GetValueOrDefault((hub.ProjectId, hub.B3)) == "B3 草稿"
                && !saved.BranchDrafts.ContainsKey((hub.ProjectId, hub.B2)),
                "branch drafts did not survive a store restart or a successful send left one behind");
            Assert(saved.Drafts.GetValueOrDefault(hub.ProjectId) == "普通会话草稿",
                "the normal conversation draft did not survive branch-window activity");
            reopened.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Console.WriteLine("PASS: branch window text drafts are isolated by project/branch, survive close/reopen and restart, retain after failure, clear after success, and never touch the normal conversation draft");
        }
        finally
        {
            foreach (var window in Application.Current.Windows.OfType<ChatWindow>().ToArray()) window.Close();
            main.Close();
            store.DisposeAsync().AsTask().GetAwaiter().GetResult();
            try { Directory.Delete(directory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static GroupViewModel Open(Guid branchId)
    {
        var model = (MainWindowViewModel)Application.Current.Windows.OfType<MainWindow>().Single().DataContext;
        model.OpenBranchWindow(model.SelectedGroup!, branchId);
        WaitFor(() => Application.Current.Windows.OfType<ChatWindow>().Count() == 1, 10000);
        var window = Application.Current.Windows.OfType<ChatWindow>().Single();
        return window.ViewModel.SelectedGroup ?? throw new InvalidOperationException("branch window has no selected group");
    }

    private static void Close(GroupViewModel branch)
    {
        var window = Application.Current.Windows.OfType<ChatWindow>().Single(item => ReferenceEquals(item.ViewModel.SelectedGroup, branch));
        window.Close();
        WaitFor(() => !Application.Current.Windows.OfType<ChatWindow>().Any(), 10000);
    }

    private static void WaitFor(Func<bool> condition, int timeoutMs)
    {
        var until = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > until) throw new InvalidOperationException("branch draft check timed out");
            Thread.Sleep(10);
            Drain();
        }
        Drain();
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + message);
    }

    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private sealed class Info : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new("Synthetic", "1.0");
    }
}
