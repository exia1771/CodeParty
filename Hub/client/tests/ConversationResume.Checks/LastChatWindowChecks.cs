using System.IO;
using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.Data.Local;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Queries;

internal static partial class Program
{
    private static async Task CheckLastChatWindowAsync()
    {
        foreach (var kind in Enum.GetValues<UiStateStore.ChatWindowKind>())
            await CheckLastChatWindowAsync(kind);
        await CheckLastChatWindowAsync(UiStateStore.ChatWindowKind.Branch, branchExists: false);
        await CheckIndependentWindowsAsync(sameProject: false);
        await CheckIndependentWindowsAsync(sameProject: true);
        await CheckRestoreDisabledAsync();
    }

    private static async Task CheckIndependentWindowsAsync(bool sameProject)
    {
        var directory = Path.Combine(Path.GetTempPath(), "HarnessHub-window-pair-" + Guid.NewGuid().ToString("N"));
        var primary = Guid.NewGuid();
        var other = Guid.NewGuid();
        var third = Guid.NewGuid();
        var removed = Guid.NewGuid();
        List<ProjectData>? projects = null;
        try
        {
            for (var start = 0; start < 3; start++)
            {
                await using var state = new UiStateStore(directory);
                using var fixture = new Fixture(uiState: state, existingData: projects);
                projects = fixture.Data;
                var shell = fixture.Shell;
                var source = fixture.Groups[1];
                var target = fixture.Groups[sameProject ? 1 : 2];
                var data = fixture.Data[1];
                data.Project = data.Project with { ActiveBranchId = primary, BranchRevision = 1 };
                var id = data.Project.ProjectId;
                var branches = new ConversationBranchesView
                {
                    ProjectId = id, ActiveBranchId = primary, BranchRevision = 1,
                    Branches = new[] { primary, other, third, removed }.Where(branch => start == 0 || branch != removed)
                        .Select((branch, index) => new ConversationBranchView
                    {
                        BranchId = branch, ProjectId = id, Ordinal = index + 1, Title = $"Fixed branch {index}",
                        IsActive = branch == primary, MessageCount = 0, CreatedAt = data.Project.CreatedAt,
                        LastActiveAt = data.Project.CreatedAt, Version = 1
                    }).ToArray()
                };
                fixture.QueryOverride = (method, args) => (method, args) switch
                {
                    ("GetConversationBranchesAsync", [Guid project, ..]) when project == id => Task.FromResult(branches),
                    ("GetBranchMessagesAsync", [Guid project, ..]) when project == id =>
                        Task.FromResult(new PageResult<MessageView> { Items = [] }),
                    _ => null
                };
                var main = new MainWindow(shell) { ShowActivated = false, ShowInTaskbar = false };
                var extra = fixture.Groups[3];
                main.Show();
                try
                {
                    await Until(() => !shell.IsLoading && shell.SelectedGroup is not null);
                    if (start == 0)
                    {
                        if (!sameProject) shell.PopOutCommand.Execute(target);
                        shell.OpenConversation(source);
                        await Until(() => source.Branches?.IsListLoaded == true);
                        source.Branches!.ViewFromRail(source.Branches.Branches.Single(row => row.BranchId == other));
                        if (sameProject)
                        {
                            shell.OpenBranchWindow(target, primary);
                            shell.OpenBranchWindow(target, removed);
                            shell.OpenBranchWindow(target, third);
                        }
                        shell.PopOutCommand.Execute(extra);
                        shell.PopOutCommand.Execute(fixture.Groups[4]);
                        Application.Current.Windows.OfType<ChatWindow>().Single(w => w.ViewModel.SelectedGroup == fixture.Groups[4]).Close();
                    }
                    Assert(shell.SelectedGroup == source, "restoring the pop-out replaced the main conversation");
                    await Until(() => source.Branches?.IsListLoaded == true);
                    Assert(source.Branches!.ViewedBranchId == other, "the main window lost its previous branch");
                    if (start == 2)
                    {
                        Assert(!Application.Current.Windows.OfType<ChatWindow>().Any(),
                            "restarting reopened a manually closed chat window");
                        continue;
                    }
                    ChatWindow[] Windows() => Application.Current.Windows.OfType<ChatWindow>().ToArray();
                    Assert(Windows().Length == (sameProject ? (start == 0 ? 4 : 3) : 2),
                        "restart lost a window or reopened a deleted branch");
                    var extraWindow = Windows().Single(w => w.ViewModel.SelectedGroup == extra);
                    if (start == 1)
                    {
                        extraWindow.Close();
                        await ReturnFromTrayAsync(main);
                        Assert(Windows().Length == (sameProject ? 2 : 1) && Windows().All(w => w.ViewModel.SelectedGroup != extra),
                            "tray restore lost a window or reopened the manually closed one");
                    }
                    var pop = Windows().Single(w => w.ViewModel.SelectedGroup.ProjectId == target.ProjectId &&
                        w.ViewModel.SelectedGroup.PinnedBranchId == (sameProject ? primary : null));
                    if (sameProject)
                    {
                        var sibling = Windows().Single(w => w.ViewModel.SelectedGroup.ProjectId == target.ProjectId &&
                            w.ViewModel.SelectedGroup.PinnedBranchId == third);
                        await Until(() => pop.ViewModel.SelectedGroup.Branches?.IsListLoaded == true);
                        Assert(pop.ViewModel.SelectedGroup.HeaderTitle != source.HeaderTitle, "both windows show the same branch");
                        if (start == 1) sibling.Close();
                    }
                    if (start == 1) pop.Close();
                    ClickMainClose(main);
                }
                finally { if (main.IsLoaded) main.Close(); }
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static async Task CheckRestoreDisabledAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "HarnessHub-no-restore-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var state = new UiStateStore(directory);
            using var fixture = new Fixture(uiState: state);
            var shell = fixture.Shell;
            var selected = fixture.Groups[1];
            var extra = fixture.Groups[2];
            var savedMain = new UiStateStore.ChatWindowState(selected.ProjectId!.Value, null, UiStateStore.ChatWindowKind.Main);
            await using (var seed = new UiStateStore(directory))
                seed.SetChatWindows(savedMain, [new(extra.ProjectId!.Value, null, UiStateStore.ChatWindowKind.PopOut)]);
            shell.Settings.RestorePopOuts = false;
            var main = new MainWindow(shell) { ShowActivated = false, ShowInTaskbar = false };
            main.Show();
            try
            {
                await Until(() => !shell.IsLoading && shell.SelectedGroup is not null);
                Assert(shell.SelectedGroup == selected && !Application.Current.Windows.OfType<ChatWindow>().Any(),
                    "disabled restore must retain the main selection only");
                shell.PopOutCommand.Execute(extra);
                Assert(Application.Current.Windows.OfType<ChatWindow>().Single().ViewModel.SelectedGroup == extra,
                    "disabled restore blocked manually opening a window");
                await ReturnFromTrayAsync(main);
                Assert(shell.SelectedGroup == selected && !Application.Current.Windows.OfType<ChatWindow>().Any(),
                    "tray ignored the disabled restore preference");
                shell.PopOutCommand.Execute(extra);
                ClickMainClose(main);
            }
            finally { if (main.IsLoaded) main.Close(); }
            await state.DisposeAsync();
            var next = await state.LoadAsync();
            Assert(next.LastWindow == savedMain && next.PopOuts.Count == 0, "disabled restore left stale pop-outs on disk");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static async Task ReturnFromTrayAsync(MainWindow main)
    {
        void HideToTray(object? sender, System.ComponentModel.CancelEventArgs args)
        {
            args.Cancel = true;
            main.Hide();
        }
        main.Closing += HideToTray;
        try { ClickMainClose(main); }
        finally { main.Closing -= HideToTray; }
        Assert(!main.IsVisible, "main window did not hide to tray");
        main.Show();
        await main.RestoreLastChatWindowAsync();
    }

    private static void ClickMainClose(MainWindow main)
    {
        var previous = ConfirmWindow.Present;
        try
        {
            ConfirmWindow.Present = _ => true;
            ((Button)main.FindName("CloseButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert(!Application.Current.Windows.OfType<ChatWindow>().Any(), "closing main left the pop-out open");
        }
        finally { ConfirmWindow.Present = previous; }
    }

    private static async Task CheckLastChatWindowAsync(UiStateStore.ChatWindowKind kind, bool branchExists = true)
    {
        var directory = Path.Combine(Path.GetTempPath(), "HarnessHub-window-reopen-" + Guid.NewGuid().ToString("N"));
        await using var state = new UiStateStore(directory);
        using var fixture = new Fixture(uiState: state);
        var project = fixture.Data[1].Project;
        var branchId = Guid.NewGuid();
        var primaryId = Guid.NewGuid();
        fixture.QueryOverride = (method, args) => method == "GetConversationBranchesAsync" && (Guid)args![0]! == project.ProjectId
            ? Task.FromResult(new ConversationBranchesView
            {
                ProjectId = project.ProjectId, ActiveBranchId = primaryId, BranchRevision = 1,
                Branches = (branchExists ? new[] { primaryId, branchId } : [primaryId]).Select((id, index) => new ConversationBranchView
                {
                    BranchId = id, ProjectId = project.ProjectId, Ordinal = index + 1, Title = $"Fixed branch {index}",
                    IsActive = id == primaryId, MessageCount = 0, CreatedAt = project.CreatedAt, LastActiveAt = project.CreatedAt, Version = 1
                }).ToArray()
            }) : null;
        var saved = new UiStateStore.ChatWindowState(project.ProjectId,
            kind == UiStateStore.ChatWindowKind.Branch ? branchId : null, kind);
        await using (var seed = new UiStateStore(directory))
        {
            if (kind == UiStateStore.ChatWindowKind.Main) seed.SetChatWindows(saved, []);
            else seed.SetChatWindows(null, [saved]);
        }
        var main = new MainWindow(fixture.Shell) { ShowActivated = false, ShowInTaskbar = false };
        var expectedPopOut = kind != UiStateStore.ChatWindowKind.Main && branchExists;
        main.Show();
        try
        {
            await Until(() => fixture.Shell.SelectedGroup?.ProjectId == project.ProjectId && !fixture.Shell.IsLoading);
            var popOut = Application.Current.Windows.OfType<ChatWindow>().SingleOrDefault();
            Assert((popOut is not null) == expectedPopOut, "startup did not restore the correct chat window type");
            if (popOut is not null)
            {
                Assert(popOut.ViewModel.SelectedGroup.ProjectId == project.ProjectId, "startup pop-out opened another conversation");
                Assert(popOut.ViewModel.SelectedGroup.PinnedBranchId == saved.BranchId, "startup pop-out opened another branch");
                await ReturnFromTrayAsync(main);
                var reopened = Application.Current.Windows.OfType<ChatWindow>().Single();
                Assert(reopened.ViewModel.SelectedGroup.PinnedBranchId == saved.BranchId,
                    "return from the tray did not reopen the same chat window");
                reopened.Close();
                await ReturnFromTrayAsync(main);
                Assert(!Application.Current.Windows.OfType<ChatWindow>().Any(),
                    "return from the tray reopened a manually closed chat window");
            }
        }
        finally { main.Close(); }

        await state.DisposeAsync();
        var next = (await state.LoadAsync()).LastWindow;
        Assert(next?.Kind == UiStateStore.ChatWindowKind.Main && next.ProjectId == project.ProjectId,
            "closing did not persist the main conversation alone");
        if (!branchExists || kind == UiStateStore.ChatWindowKind.Main)
            Assert(next!.BranchId is null, "closing persisted an unexpected branch");
        Directory.Delete(directory, recursive: true);
    }
}
