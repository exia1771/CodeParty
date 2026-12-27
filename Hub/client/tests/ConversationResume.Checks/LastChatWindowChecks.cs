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
    }

    private static async Task CheckIndependentWindowsAsync(bool sameProject)
    {
        var directory = Path.Combine(Path.GetTempPath(), "HarnessHub-window-pair-" + Guid.NewGuid().ToString("N"));
        var primary = Guid.NewGuid();
        var other = Guid.NewGuid();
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
                    Branches = new[] { primary, other }.Select((branch, index) => new ConversationBranchView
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
                            // Closing the newest pop-out must leave the pinned window eligible for restore.
                            var extra = fixture.Groups[2];
                            shell.PopOutCommand.Execute(extra);
                            Application.Current.Windows.OfType<ChatWindow>().Single(w => w.ViewModel.SelectedGroup == extra).Close();
                        }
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
                    var pop = Application.Current.Windows.OfType<ChatWindow>().Single();
                    Assert(pop.ViewModel.SelectedGroup.ProjectId == target.ProjectId &&
                        pop.ViewModel.SelectedGroup.PinnedBranchId == (sameProject ? primary : null),
                        "the pop-out lost its own conversation or branch");
                    if (sameProject)
                    {
                        await Until(() => pop.ViewModel.SelectedGroup.Branches?.IsListLoaded == true);
                        Assert(pop.ViewModel.SelectedGroup.HeaderTitle != source.HeaderTitle, "both windows show the same branch");
                    }
                    if (start == 1) pop.Close();
                    ClickMainClose(main);
                }
                finally { if (main.IsLoaded) main.Close(); }
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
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
        await using (var seed = new UiStateStore(directory)) { seed.SetLastWindow(saved); }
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
                void HideToTray(object? sender, System.ComponentModel.CancelEventArgs args)
                {
                    args.Cancel = true;
                    main.Hide();
                }
                main.Closing += HideToTray;
                ClickMainClose(main);
                Assert(!main.IsVisible, "main window did not hide to tray");
                main.Show();
                await main.RestoreLastChatWindowAsync();
                var reopened = Application.Current.Windows.OfType<ChatWindow>().Single();
                Assert(reopened.ViewModel.SelectedGroup.PinnedBranchId == saved.BranchId,
                    "return from the tray did not reopen the same chat window");
                reopened.Close();
                ClickMainClose(main);
                main.Closing -= HideToTray;
                Assert(!main.IsVisible, "main window did not hide after the pop-out was closed");
                main.Show();
                await main.RestoreLastChatWindowAsync();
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
