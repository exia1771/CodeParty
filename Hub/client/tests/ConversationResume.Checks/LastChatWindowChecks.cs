using System.IO;
using System.Windows;
using HarnessHub.Client.Data.Local;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Branches;

internal static partial class Program
{
    private static async Task CheckLastChatWindowAsync()
    {
        foreach (var kind in Enum.GetValues<UiStateStore.ChatWindowKind>())
            await CheckLastChatWindowAsync(kind);
        await CheckLastChatWindowAsync(UiStateStore.ChatWindowKind.Branch, branchExists: false);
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
                // Explicitly closing the last opened pop-out still remembers it on the next start.
                popOut.Close();
                main.Hide();
                main.Show();
                await main.RestoreLastChatWindowAsync();
                var reopened = Application.Current.Windows.OfType<ChatWindow>().Single();
                Assert(reopened.ViewModel.SelectedGroup.PinnedBranchId == saved.BranchId,
                    "return from the tray did not reopen the same chat window");
                reopened.Close();
            }
        }
        finally { main.Close(); }

        await state.DisposeAsync();
        var next = (await state.LoadAsync()).LastWindow;
        Assert(next == (branchExists ? saved : saved with { Kind = UiStateStore.ChatWindowKind.Main, BranchId = null }),
            "closing did not persist the restored window or the safe fallback");
        Directory.Delete(directory, recursive: true);
    }
}
