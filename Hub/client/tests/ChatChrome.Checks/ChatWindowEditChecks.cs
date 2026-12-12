using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;

internal static class ChatWindowEditChecks
{
    public static void Run()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckPopOutChatWindowEditDoesNotMinimizeOrActivateMain();
        CheckBranchChatWindowEditOwnedByBranchAndPreservesMainFlow();
        CheckDialogHostIgnoresMinimizedOwner();
        Console.WriteLine("PASS: pop-out & branch ChatWindow EditGroupButton keeps source ChatWindow visible/unminimized, sets Owner to invoking ChatWindow without activating MainWindow, preserves non-modal/modal & focus return");
    }

    private static void CheckPopOutChatWindowEditDoesNotMinimizeOrActivateMain()
    {
        var dataDir = TempDir();
        try
        {
            var (mainWindow, vm, groupA, groupB) = CreateMainWithTwoGroups(dataDir);
            try
            {
                var activateRequests = 0;
                vm.ActivateRequested += () => activateRequests++;

                // MainWindow is viewing groupA; open groupB in an independent pop-out ChatWindow.
                vm.SelectedGroup = groupA;
                Drain();
                vm.PopOutCommand.Execute(groupB);
                Drain();
                var chatWindow = mainWindow.FindOpenChatWindow(groupB)
                    ?? throw new InvalidOperationException("pop-out ChatWindow did not open");
                Assert(chatWindow.IsVisible, "pop-out ChatWindow did not open");

                // Verify EditGroupButton never overlaps MinimizeButton in ChatWindow chrome.
                VerifyEditDoesNotOverlapMinimize(chatWindow);

                // Minimize MainWindow to prove clicking Edit in ChatWindow neither minimizes ChatWindow nor wakes MainWindow.
                mainWindow.WindowState = WindowState.Minimized;
                Drain();
                Assert(mainWindow.WindowState == WindowState.Minimized, "MainWindow setup minimized");
                Assert(chatWindow.WindowState != WindowState.Minimized && chatWindow.IsVisible, "ChatWindow stays visible while MainWindow is minimized");

                var editButton = FindEditGroupButton(chatWindow);
                Assert(editButton.IsVisible && editButton.IsEnabled, "EditGroupButton must be visible and enabled on pop-out group window");
                InvokeButton(editButton);
                WaitUntil(() => mainWindow.FindOpenDialogWindow("group-settings") is not null);
                Drain();

                var dialog = mainWindow.FindOpenDialogWindow("group-settings")!;
                Assert(activateRequests == 0, $"clicking Edit in pop-out ChatWindow must not raise ActivateRequested (got {activateRequests})");
                Assert(mainWindow.WindowState == WindowState.Minimized, "MainWindow must stay minimized when editing from pop-out ChatWindow");
                Assert(ReferenceEquals(vm.SelectedGroup, groupA), "MainWindow SelectedGroup must not be hijacked");
                Assert(chatWindow.IsVisible && chatWindow.WindowState != WindowState.Minimized, "pop-out ChatWindow must stay visible and un-minimized");
                Assert(ReferenceEquals(dialog.Owner, chatWindow), "GroupSettings dialog must be owned by the invoking pop-out ChatWindow");
                Assert(dialog.ShowInTaskbar, "GroupSettings dialog must remain non-modal (ShowInTaskbar=true)");
                Assert(ReferenceEquals(vm.GroupSettings.Group, groupB), "GroupSettings must load the pop-out ChatWindow's group");

                // Closing GroupSettings dialog cleans up without waking MainWindow or minimizing ChatWindow.
                dialog.Close();
                WaitUntil(() => mainWindow.FindOpenDialogWindow("group-settings") is null && !vm.IsGroupSettingsOpen);
                Drain();
                Assert(chatWindow.IsVisible && chatWindow.WindowState != WindowState.Minimized, "pop-out ChatWindow stays visible after closing GroupSettings");
                Assert(mainWindow.WindowState == WindowState.Minimized, "MainWindow stays minimized after closing GroupSettings owned by ChatWindow");

                chatWindow.Close();
                Drain();
            }
            finally
            {
                mainWindow.Close();
                Drain();
            }
        }
        finally
        {
            CleanupDir(dataDir);
        }
    }

    private static void CheckBranchChatWindowEditOwnedByBranchAndPreservesMainFlow()
    {
        var dataDir = TempDir();
        try
        {
            var (mainWindow, vm, groupA, groupB) = CreateMainWithTwoGroups(dataDir);
            try
            {
                var activateRequests = 0;
                vm.ActivateRequested += () => activateRequests++;
                vm.SelectedGroup = groupA;
                Drain();

                // Open an independent branch ChatWindow pinned to a branch of groupB.
                var branchId = Guid.NewGuid();
                var branchGroup = new GroupViewModel(groupB.Name, "分支会话", [Colors.CadetBlue, Colors.SteelBlue], [], new NullChannel())
                {
                    TeamId = groupB.TeamId,
                    ProjectId = groupB.ProjectId,
                    BranchViewSource = groupB,
                    PinnedBranchId = branchId
                };
                vm.PopOutCommand.Execute(branchGroup);
                Drain();
                var branchWindow = mainWindow.FindOpenChatWindow(branchGroup)
                    ?? throw new InvalidOperationException("branch ChatWindow did not open");
                Assert(branchWindow.IsVisible, "branch ChatWindow did not open");
                branchWindow.Width = branchWindow.MinWidth;
                Drain();
                var branchChat = (ChatView)branchWindow.FindName("Chat");
                FlatShellChecks.AssertHeaderHitTargets(branchWindow, branchChat);
                var input = (FrameworkElement)branchChat.FindName("ComposerCardHost");
                Assert(Math.Abs(input.ActualWidth - branchChat.ChatColumnWidth) <= 1,
                    "minimum-width branch pop-out lost usable input width");
                VerifyEditDoesNotOverlapMinimize(branchWindow);

                var editButton = FindEditGroupButton(branchWindow);
                Assert(editButton.IsVisible && editButton.IsEnabled, "EditGroupButton must be visible and enabled on branch window");
                InvokeButton(editButton);
                WaitUntil(() => mainWindow.FindOpenDialogWindow("group-settings") is not null);
                Drain();

                var dialog = mainWindow.FindOpenDialogWindow("group-settings")!;
                Assert(activateRequests == 0, $"clicking Edit in branch ChatWindow must not raise ActivateRequested (got {activateRequests})");
                Assert(ReferenceEquals(vm.SelectedGroup, groupA), "MainWindow SelectedGroup must stay on groupA");
                Assert(branchWindow.IsVisible && branchWindow.WindowState != WindowState.Minimized, "branch ChatWindow must not be minimized");
                Assert(ReferenceEquals(dialog.Owner, branchWindow), "GroupSettings dialog must be owned by the invoking branch ChatWindow");
                Assert(ReferenceEquals(vm.GroupSettings.Group, groupB), "GroupSettings must edit the branch window's listed group");

                // Re-clicking Edit in branch ChatWindow reuses the same dialog without losing Owner or activating MainWindow.
                InvokeButton(editButton);
                Drain();
                Assert(ReferenceEquals(mainWindow.FindOpenDialogWindow("group-settings"), dialog), "re-clicking Edit reuses the open dialog");
                Assert(ReferenceEquals(dialog.Owner, branchWindow) && activateRequests == 0, "re-clicking Edit keeps branchWindow Owner");

                dialog.Close();
                WaitUntil(() => mainWindow.FindOpenDialogWindow("group-settings") is null && !vm.IsGroupSettingsOpen);
                Drain();

                // Opening GroupSettings from MainWindow afterward still uses MainWindow as Owner.
                vm.OpenGroupSettingsCommand.Execute(groupA);
                WaitUntil(() => mainWindow.FindOpenDialogWindow("group-settings") is not null);
                Drain();
                var mainDialog = mainWindow.FindOpenDialogWindow("group-settings")!;
                Assert(ReferenceEquals(mainDialog.Owner, mainWindow), "GroupSettings opened from MainWindow must still be owned by MainWindow");
                Assert(ReferenceEquals(vm.GroupSettings.Group, groupA), "GroupSettings opened from MainWindow loads groupA");

                // Clicking Edit in branchWindow while dialog is already open from MainWindow re-parents cleanly to branchWindow.
                InvokeButton(editButton);
                Drain();
                Assert(ReferenceEquals(mainDialog.Owner, branchWindow), "re-invoking from branchWindow re-parents open non-modal dialog to branchWindow");
                Assert(branchWindow.IsVisible && branchWindow.WindowState != WindowState.Minimized, "branchWindow stays visible after re-parent");

                mainDialog.Close();
                WaitUntil(() => mainWindow.FindOpenDialogWindow("group-settings") is null);
                branchWindow.Close();
                Drain();
            }
            finally
            {
                mainWindow.Close();
                Drain();
            }
        }
        finally
        {
            CleanupDir(dataDir);
        }
    }

    private static void CheckDialogHostIgnoresMinimizedOwner()
    {
        var minimizedOwner = new Window { Width = 320, Height = 240, ShowActivated = false, ShowInTaskbar = false };
        minimizedOwner.Show();
        try
        {
            minimizedOwner.WindowState = WindowState.Minimized;
            Drain();
            var host = new DialogHostWindow(minimizedOwner, "测试窗口", new Border(), new object(), 360, 260, 300, 200)
            {
                ShowActivated = false,
                ShowInTaskbar = false
            };
            try
            {
                Assert(host.Owner is null, "DialogHostWindow must not bind Owner to a minimized window");
                Assert(host.WindowStartupLocation == WindowStartupLocation.CenterScreen, "DialogHostWindow falls back to CenterScreen when owner is minimized");
            }
            finally
            {
                host.ForceClose();
            }
        }
        finally
        {
            minimizedOwner.Close();
            Drain();
        }
    }

    private static Button FindEditGroupButton(ChatWindow chatWindow)
    {
        var chatView = (ChatView)chatWindow.FindName("Chat");
        return (Button)chatView.FindName("EditGroupButton");
    }

    private static void VerifyEditDoesNotOverlapMinimize(ChatWindow chatWindow)
    {
        chatWindow.UpdateLayout();
        Drain();
        var minBtn = (Button)chatWindow.FindName("MinimizeButton");
        var editBtn = FindEditGroupButton(chatWindow);
        if (!minBtn.IsVisible || !editBtn.IsVisible) return;
        var minRect = new Rect(minBtn.TranslatePoint(new Point(0, 0), chatWindow), new Size(minBtn.ActualWidth, minBtn.ActualHeight));
        var editRect = new Rect(editBtn.TranslatePoint(new Point(0, 0), chatWindow), new Size(editBtn.ActualWidth, editBtn.ActualHeight));
        Assert(!minRect.IntersectsWith(editRect), $"EditGroupButton ({editRect}) must not intersect MinimizeButton ({minRect})");
    }

    private static void InvokeButton(Button button)
    {
        var peer = new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static (MainWindow Window, MainWindowViewModel ViewModel, GroupViewModel GroupA, GroupViewModel GroupB) CreateMainWithTwoGroups(string dataDir)
    {
        var teamId = Guid.NewGuid();
        var projectA = Guid.NewGuid();
        var projectB = Guid.NewGuid();
        var admin = SearchChecksProxy.Make<IAdminService>((method, _) =>
        {
            if (method.Name == nameof(IAdminService.GetTeamsAsync))
                return Task.FromResult(new TeamsResult { Teams = [new TeamView { TeamId = teamId, Name = "合成团队", CreatedAt = DateTimeOffset.UtcNow }] });
            if (method.Name == nameof(IAdminService.GetTeamAgentsAsync))
                return Task.FromResult(new AgentsResult { Agents = [] });
            if (method.Name == nameof(IAdminService.GetTeamConnectorsAsync))
                return Task.FromResult(new ConnectorsResult { Connectors = [] });
            if (method.Name == nameof(IAdminService.GetTeamRolesAsync))
                return Task.FromResult(new TeamRolesResult { Roles = [] });
            throw new NotSupportedException(method.Name);
        });
        var queries = SearchChecksProxy.Make<IQueryService>((method, _) =>
        {
            if (method.Name == nameof(IQueryService.GetProjectsAsync))
                return Task.FromResult(new ProjectsResult { Projects = [] });
            throw new NotSupportedException(method.Name);
        });
        var commands = SearchChecksProxy.Make<ICommandService>((_, _) => throw new NotSupportedException());
        var events = SearchChecksProxy.Make<IEventStreamService>((_, _) => throw new NotSupportedException());

        var vm = new MainWindowViewModel(new Info(), queries, commands, admin, events, new AvatarStore(dataDir));
        var groupA = CreateGroup(teamId, projectA, "群聊 A");
        var groupB = CreateGroup(teamId, projectB, "群聊 B");

        var window = new MainWindow(vm) { ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        Drain();
        return (window, vm, groupA, groupB);
    }

    private static GroupViewModel CreateGroup(Guid teamId, Guid projectId, string name)
    {
        var group = new GroupViewModel(name, "合成会话", [Colors.CadetBlue, Colors.SteelBlue], [], new NullChannel())
        {
            TeamId = teamId,
            ProjectId = projectId
        };
        group.SetUserCallName("Exia");
        return group;
    }

    private static string TempDir() => Path.Combine(Path.GetTempPath(), "HarnessHub-chat-edit-" + Guid.NewGuid().ToString("N"));
    private static void CleanupDir(string dir) { try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { } }

    private static void WaitUntil(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new InvalidOperationException("Timed out waiting for condition.");
            Drain();
            Thread.Sleep(15);
        }
        Drain();
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("ChatWindowEditChecks failed: " + message);
    }

    private sealed class Info : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new("Code Party", ContractInfo.Version);
    }

    private sealed class NullChannel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
