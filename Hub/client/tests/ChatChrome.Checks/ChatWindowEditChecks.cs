using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Client.Views.Overview;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;

internal static class ChatWindowEditChecks
{
    public static void Run(string? output)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckMemberPanel(output);
        CheckPopOutChatWindowEditDoesNotMinimizeOrActivateMain();
        CheckBranchChatWindowEditOwnedByBranchAndPreservesMainFlow();
        CheckDialogHostIgnoresMinimizedOwner();
        Console.WriteLine("PASS: conversation list opens group settings, pop-out and branch settings commands preserve ownership and focus");
    }

    private static T Child<T>(DependencyObject parent) where T : DependencyObject =>
        Descendants<T>(parent).First();

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void VerifyInvite(MainWindow main, Window owner, Button source, GroupViewModel target, string? output, string name)
    {
        owner.Activate();
        source.Focus();
        InvokeButton(source);
        WaitUntil(() => main.FindOpenDialogWindow("invite") is not null);
        var dialog = main.FindOpenDialogWindow("invite")!;
        var model = (MainWindowViewModel)main.DataContext;
        Assert(dialog.Owner == owner && model.InviteTargetName == target.Name, "invite must use the invoking window and group");
        var view = Child<InviteDialog>(dialog);
        Assert(((System.Windows.Documents.Run)view.FindName("InviteTarget")).Text == target.Name,
            "invite heading names a different conversation");
        var choice = Child<CheckBox>(view);
        ((IToggleProvider)new CheckBoxAutomationPeer(choice).GetPattern(PatternInterface.Toggle)).Toggle();
        Drain();
        Assert(model.InviteFriends.SelectedIds.Count == 1, "invite selection did not update");
        FlatShellChecks.Save(dialog, output, name + "-invite.png");
        InvokeButton((Button)view.FindName("CancelButton"));
        WaitUntil(() => !model.IsInviteOpen && !dialog.IsVisible);
        Assert(owner.IsVisible && owner.WindowState != WindowState.Minimized && owner.IsActive, "cancel did not return to source");
    }

    private static void CheckHeaderPanels(Window owner, ChatView chat)
    {
        Assert(chat.FindName("SearchButton") is null, "duplicate search action in header");
        var members = (Button)chat.FindName("MembersAndTasksButton");
        var filter = (ToggleButton)chat.FindName("ListFilterButton");
        var palette = (SearchPalette)chat.FindName("SearchPalette");
        var popup = (Popup)chat.FindName("ListFilterPopup");
        var panel = chat.MemberPanel!;

        void Click(ButtonBase button)
        {
            var center = button.TranslatePoint(new Point(button.ActualWidth / 2, button.ActualHeight / 2), owner);
            Assert(button.IsEnabled && button.IsVisible && owner.InputHitTest(center) is Visual hit
                && (hit == button || button.IsAncestorOf(hit)), $"{button.Name} is blocked in {owner.GetType().Name}");
            if (button is ToggleButton toggle)
            {
                toggle.IsChecked = !toggle.IsChecked;
                toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            }
            else InvokeButton((Button)button);
            Drain();
        }

        chat.SetListMode(true);
        Drain();
        Click(members);
        Assert(panel.IsShown, "member panel did not open");
        Click(members);
        Assert(!panel.IsShown, "second member click did not close the panel");
        if (owner is MainWindow main)
            Click((Button)((GroupRail)main.FindName("Rail")).FindName("RailSearchButton"));
        else
            ApplicationCommands.Find.Execute(null, chat);
        Drain();
        Assert(palette.IsOpen, "search did not open");
        ApplicationCommands.Find.Execute(null, chat);
        Drain();
        Assert(palette.IsOpen, "Ctrl+F toggled the open search palette");
        Click(Descendants<Button>(palette).Single(button => button.IsVisible && button.Content is HubIcon { Kind: "Close" }));
        WaitUntil(() => !palette.IsVisible);
        Assert(!palette.IsOpen, "search did not close");
        Click(filter);
        Assert(popup.IsOpen, "filter did not open");
        Click(filter);
        Assert(!popup.IsOpen && filter.IsChecked == false, "second filter click did not close the popup");

        Click(members);
        ApplicationCommands.Find.Execute(null, chat);
        Drain();
        Assert(!panel.IsShown && palette.IsOpen, "search left the members panel open");
        Click(members);
        Assert(!palette.IsOpen && panel.IsShown, "members left search open");
        Click(members);
        Assert(!panel.IsShown, "second members click did not close the panel");
        Click(filter);
        Assert(popup.IsOpen, "filter did not reopen");
        Click(members);
        Assert(!popup.IsOpen && panel.IsShown, "members left the filter open");
        Click(members);
        chat.SetListMode(false);
        Drain();
    }

    private static void CheckMemberPanel(string? output)
    {
        var directory = TempDir();
        try
        {
            Rect expected = Rect.Empty;
            for (int pass = 0; pass < 2; pass++)
            {
                var (main, model, a, b) = CreateMainWithTwoGroups(directory);
                try
                {
                    model.SelectedGroup = a;
                    main.Width = 1280;
                    main.Height = 780;
                    main.Activate();
                    Drain();
                    var pane = (OverviewPanel)main.FindName("OverviewPane");
                    var layout = (OverviewTileLayout)pane.FindName("Tiles");
                    var panel = (ActivityOverflowView)pane.FindName("FriendsList");
                    var chat = (ChatView)main.FindName("ChatView");
                    if (pass == 0) CheckHeaderPanels(main, chat);
                    var open = (Button)chat.FindName("MembersAndTasksButton");
                    InvokeButton(open);
                    WaitUntil(() => panel.IsShown);
                    const OverviewTileRole role = OverviewTileRole.Friends;
                    Assert(panel.EffectiveGroup == a && panel.Layout == chat.ActivityLayout
                        && !((FrameworkElement)pane.FindName("WorkspaceFilesTile")).IsVisible, "member overlay is not scoped to chat");
                    if (pass > 0)
                    {
                        Assert(layout.GetTileRect(role) == expected, "recreating the desktop did not restore member placement");
                        break;
                    }
                    layout.PreviewDrag(role, layout.BeginInteraction(role), -180, 70);
                    layout.CommitInteractionAsync(role).GetAwaiter().GetResult();
                    Drain();
                    layout.PreviewResize(role, layout.BeginInteraction(role), TileResizeEdge.BottomLeft, -44, -160);
                    layout.CommitInteractionAsync(role).GetAwaiter().GetResult();
                    Drain();
                    expected = layout.GetTileRect(role);
                    FlatShellChecks.Save(main, output, "main-members.png");
                    VerifyInvite(main, main, (Button)panel.FindName("InviteButton"), a, output, "main");
                    InvokeButton((Button)panel.FindName("OverflowClose"));
                    WaitUntil(() => !panel.IsVisible);
                    InvokeButton(open);
                    WaitUntil(() => panel.IsVisible);
                    Assert(layout.GetTileRect(role) == expected, "reopening lost placement");
                    OpenSettingsFromRail(main, a);
                    WaitUntil(() => main.FindOpenDialogWindow("group-settings") is not null);
                    var mainEditor = main.FindOpenDialogWindow("group-settings")!;
                    VerifyInvite(main, mainEditor, (Button)Child<GroupSettingsDialog>(mainEditor).FindName("InviteButton"), a, output, "main-editor");
                    mainEditor.Close();
                    Drain();
                    model.PopOutCommand.Execute(b);
                    WaitUntil(() => main.FindOpenChatWindow(b) is not null);
                    var pop = main.FindOpenChatWindow(b)!;
                    pop.Width = pop.MinWidth;
                    pop.Height = 560;
                    main.WindowState = WindowState.Minimized;
                    Drain();
                    var popChat = (ChatView)pop.FindName("Chat");
                    CheckHeaderPanels(pop, popChat);
                    Assert(model.IsMembersTileVisible, "pop-out toggles changed the main window's panel");
                    InvokeButton((Button)popChat.FindName("MembersAndTasksButton"));
                    var narrow = (OverviewPanel)pop.FindName("OverviewPane");
                    var narrowPanel = (ActivityOverflowView)narrow.FindName("FriendsList");
                    WaitUntil(() => narrowPanel.IsShown);
                    var bounds = ((OverviewTileLayout)narrow.FindName("Tiles")).GetTileRect(role);
                    Assert(new Rect(narrow.RenderSize).Contains(bounds) && narrowPanel.EffectiveGroup == b, "members escaped narrow chat");
                    FlatShellChecks.Save(pop, output, "pop-members.png");
                    VerifyInvite(main, pop, (Button)narrowPanel.FindName("InviteButton"), b, output, "pop");
                    pop.ViewModel.OpenGroupSettingsCommand.Execute(null);
                    WaitUntil(() => main.FindOpenDialogWindow("group-settings") is not null);
                    var editor = main.FindOpenDialogWindow("group-settings")!;
                    var settings = Child<GroupSettingsDialog>(editor);
                    FlatShellChecks.Save(editor, output, "pop-edit.png");
                    VerifyInvite(main, editor, (Button)settings.FindName("InviteButton"), b, output, "pop-editor");
                    editor.Close();
                    Drain();
                    Assert(main.WindowState == WindowState.Minimized && model.SelectedGroup == a, "invite activated main or switched group");
                    pop.Close();
                    Drain();
                }
                finally { main.Close(); Drain(); }
            }
            Console.WriteLine($"PASS: member panel bounds, persisted {expected}, selection, cancellation and return focus");
        }
        finally { CleanupDir(directory); }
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

                VerifyGroupHeader(chatWindow);

                // Exercise the window command independently of the removed toolbar entry.
                mainWindow.WindowState = WindowState.Minimized;
                Drain();
                Assert(mainWindow.WindowState == WindowState.Minimized, "MainWindow setup minimized");
                Assert(chatWindow.WindowState != WindowState.Minimized && chatWindow.IsVisible, "ChatWindow stays visible while MainWindow is minimized");

                chatWindow.ViewModel.OpenGroupSettingsCommand.Execute(null);
                WaitUntil(() => mainWindow.FindOpenDialogWindow("group-settings") is not null);
                Drain();

                var dialog = mainWindow.FindOpenDialogWindow("group-settings")!;
                Assert(activateRequests == 0, $"pop-out settings must not raise ActivateRequested (got {activateRequests})");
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
                VerifyGroupHeader(branchWindow);

                var settings = branchWindow.ViewModel.OpenGroupSettingsCommand;
                settings.Execute(null);
                WaitUntil(() => mainWindow.FindOpenDialogWindow("group-settings") is not null);
                Drain();

                var dialog = mainWindow.FindOpenDialogWindow("group-settings")!;
                Assert(activateRequests == 0, $"branch settings must not raise ActivateRequested (got {activateRequests})");
                Assert(ReferenceEquals(vm.SelectedGroup, groupA), "MainWindow SelectedGroup must stay on groupA");
                Assert(branchWindow.IsVisible && branchWindow.WindowState != WindowState.Minimized, "branch ChatWindow must not be minimized");
                Assert(ReferenceEquals(dialog.Owner, branchWindow), "GroupSettings dialog must be owned by the invoking branch ChatWindow");
                Assert(ReferenceEquals(vm.GroupSettings.Group, groupB), "GroupSettings must edit the branch window's listed group");

                settings.Execute(null);
                Drain();
                Assert(ReferenceEquals(mainWindow.FindOpenDialogWindow("group-settings"), dialog), "reopening settings reuses the open dialog");
                Assert(ReferenceEquals(dialog.Owner, branchWindow) && activateRequests == 0, "reopening settings keeps branchWindow Owner");

                dialog.Close();
                WaitUntil(() => mainWindow.FindOpenDialogWindow("group-settings") is null && !vm.IsGroupSettingsOpen);
                Drain();

                // Opening GroupSettings from MainWindow afterward still uses MainWindow as Owner.
                OpenSettingsFromRail(mainWindow, groupA);
                WaitUntil(() => mainWindow.FindOpenDialogWindow("group-settings") is not null);
                Drain();
                var mainDialog = mainWindow.FindOpenDialogWindow("group-settings")!;
                Assert(ReferenceEquals(mainDialog.Owner, mainWindow), "GroupSettings opened from MainWindow must still be owned by MainWindow");
                Assert(ReferenceEquals(vm.GroupSettings.Group, groupA), "GroupSettings opened from MainWindow loads groupA");

                settings.Execute(null);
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

    private static void OpenSettingsFromRail(MainWindow main, GroupViewModel group)
    {
        var model = (MainWindowViewModel)main.DataContext;
        var rail = (GroupRail)main.FindName("Rail");
        var list = (ListBox)rail.FindName("RailList");
        var entry = model.RailEntries.Single(item => item.Group == group);
        var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(entry);
        var menu = row.ContextMenu!;
        menu.PlacementTarget = row;
        menu.IsOpen = true;
        Drain();
        var edit = menu.Items.OfType<MenuItem>().Single(item => item.Command == model.OpenGroupSettingsCommand);
        Assert(edit.IsVisible && edit.IsEnabled && edit.CommandParameter == group, "group row lost its edit action");
        ((IInvokeProvider)new MenuItemAutomationPeer(edit).GetPattern(PatternInterface.Invoke)!).Invoke();
        Drain();
        menu.IsOpen = false;
    }

    private static void VerifyGroupHeader(ChatWindow chatWindow)
    {
        chatWindow.UpdateLayout();
        Drain();
        var chat = (ChatView)chatWindow.FindName("Chat");
        var members = (Button)chat.FindName("MembersAndTasksButton");
        Assert(chat.FindName("EditGroupButton") is null && members.IsVisible && members.IsEnabled,
            "ordinary group windows should expose members without an edit button");
        var minBtn = (Button)chatWindow.FindName("MinimizeButton");
        var minRect = new Rect(minBtn.TranslatePoint(new Point(0, 0), chatWindow), new Size(minBtn.ActualWidth, minBtn.ActualHeight));
        var membersRect = new Rect(members.TranslatePoint(default, chatWindow), members.RenderSize);
        Assert(!minRect.IntersectsWith(membersRect), $"members ({membersRect}) must not intersect minimize ({minRect})");
    }

    private static void InvokeButton(Button button)
    {
        var peer = new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static (MainWindow Window, MainWindowViewModel ViewModel, GroupViewModel GroupA, GroupViewModel GroupB) CreateMainWithTwoGroups(string dataDir)
    {
        var teamId = Guid.NewGuid();
        var candidate = Guid.NewGuid();
        var connector = Guid.NewGuid();
        var projectA = Guid.NewGuid();
        var projectB = Guid.NewGuid();
        var admin = SearchChecksProxy.Make<IAdminService>((method, _) =>
        {
            if (method.Name == nameof(IAdminService.GetTeamsAsync))
                return Task.FromResult(new TeamsResult { Teams = [new TeamView { TeamId = teamId, Name = "合成团队", CreatedAt = DateTimeOffset.UtcNow }] });
            if (method.Name == nameof(IAdminService.GetTeamAgentsAsync))
                return Task.FromResult(new AgentsResult { Agents = [new AgentAdminView
                {
                    AgentId = candidate, TeamId = teamId, Name = "合成好友", Role = "developer", Responsibilities = "",
                    Permissions = [], Archived = false, DefaultConnectorId = connector, Version = 1
                }] });
            if (method.Name == nameof(IAdminService.GetTeamConnectorsAsync))
                return Task.FromResult(new ConnectorsResult { Connectors = [new ConnectorView
                {
                    ConnectorId = connector, AgentId = candidate, EntryType = "receiver", HarnessName = "Mock",
                    DisplayName = "合成接收端", IsReceiverOnline = true, CanInvite = true, ProjectAllowlist = [],
                    Capabilities = ["http"], ActiveTokenCount = 1
                }] });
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
        vm.Groups.Add(groupA);
        vm.Groups.Add(groupB);
        return (window, vm, groupA, groupB);
    }

    private static GroupViewModel CreateGroup(Guid teamId, Guid projectId, string name)
    {
        var group = new GroupViewModel(name, "合成会话", [Colors.CadetBlue, Colors.SteelBlue],
            [new MemberViewModel("项目助手", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
                { AgentId = Guid.NewGuid(), Version = 1 }], new NullChannel())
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
