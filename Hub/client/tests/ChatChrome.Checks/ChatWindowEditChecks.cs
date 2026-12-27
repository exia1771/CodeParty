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
using HarnessHub.Client.Views.Preview;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

internal static partial class ChatWindowEditChecks
{
    public static void Run(string? output)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckMemberPanel(output);
        CheckPopOutChatWindowEditDoesNotMinimizeOrActivateMain();
        CheckBranchChatWindowEditOwnedByBranchAndPreservesMainFlow();
        CheckMemberDetailWindowIsolationAndFocus();
        CheckFriendEditorOpensInTheInvokingPopOutWindow(output);
        CheckFriendEditorKeepsItsWindowAndSurvivesOwnerClose(output);
        CheckSharedWindowsOpenInTheInvokingPopOutWindow();
        CheckSettingsFromPreviewSurvivesSessionClose();
        CheckSharedWindowSizes();
        CheckDialogHostIgnoresMinimizedOwner();
        Console.WriteLine("PASS: conversation list opens group settings, pop-out and branch settings commands preserve ownership and focus; the friend editor opens in the invoking window, keeps it while open and recovers after its owner closes; settings and usage are independent windows with caller focus return");
    }

    /// <summary>Only the friend-editor window ownership checks; they wait for real window activation, so they can be run alone.</summary>
    public static void RunFriendEditor(string? output, bool realMouse)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckFriendEditorOpensInTheInvokingPopOutWindow(output, realMouse);
        CheckFriendEditorKeepsItsWindowAndSurvivesOwnerClose(output);
        Console.WriteLine("PASS: the friend editor opens in the invoking window, keeps it while open and recovers after its owner closes");
    }

    private static bool IsIndependent(Window window, Window caller) =>
        window.Owner is null && window.ShowInTaskbar && OwnedWindowFocus.GetReturnTarget(window) == caller;

    private static void CheckIndependentMinimize(Window window, Window caller)
    {
        caller.WindowState = WindowState.Minimized;
        Drain();
        Assert(window.IsVisible && window.WindowState != WindowState.Minimized,
            $"{window.GetType().Name} was minimized with its caller");
        caller.WindowState = WindowState.Normal;
        caller.Activate();
        WaitUntilActive(caller, "return to conversation");
        window.Activate();
        WaitUntilActive(window, "reactivate independent window");
        Assert(!caller.IsActive && window.Owner is null, "reactivating the window selected its caller");
    }

    /// <summary>Check activation and independent lifetime on the Windows desktop.</summary>
    public static void RunSharedWindows()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckSharedWindowSizes();
        CheckSharedWindowsOpenInTheInvokingPopOutWindow();
        CheckSettingsFromPreviewSurvivesSessionClose();
        Console.WriteLine("PASS: settings, usage and Browser Use activate independently, return focus to their caller and respect session lifetime");
    }

    private static void CheckSharedWindowSizes()
    {
        var directory = TempDir();
        try
        {
            for (var start = 0; start < 2; start++)
            {
                var (main, vm, _, _) = CreateMainWithTwoGroups(directory);
                try
                {
                    vm.OpenAllSettingsCommand.Execute(null);
                    Check(CurrentSettings(), 728, 528, WindowState.Normal);
                    vm.OpenUsageDashboardCommand.Execute(null);
                    Check(CurrentUsage(), 784, 560, WindowState.Maximized);
                    var preview = BrowserPreviewWindow.OpenWithSource(new WebsiteSettingsPreviewSource(() => { }),
                        Guid.NewGuid(), Guid.NewGuid(), "合成预览", main, autoPoll: false);
                    Check(preview, 680, 504, WindowState.Minimized);
                }
                finally
                {
                    main.Close();
                    Drain();
                    vm.WaitForPreferenceSavesAsync().GetAwaiter().GetResult();
                }

                void Check(Window window, double width, double height, WindowState closeState)
                {
                    if (start == 0)
                    {
                        window.Width = width;
                        window.Height = height;
                    }
                    Drain();
                    Assert(window.WindowState == WindowState.Normal && Math.Abs(window.ActualWidth - width) <= 1
                        && Math.Abs(window.ActualHeight - height) <= 1,
                        $"{window.GetType().Name} size on start {start}: expected {width}x{height}, got {window.ActualWidth}x{window.ActualHeight}");
                    if (start == 0) window.WindowState = closeState;
                    Drain();
                    window.Close();
                    Drain();
                }
            }
            Console.WriteLine("PASS: settings, usage and Browser Use restore distinct normal sizes after restart");
        }
        finally { CleanupDir(directory); }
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

    private static void CheckMemberDetailWindowIsolationAndFocus()
    {
        var dataDir = TempDir();
        try
        {
            var (mainWindow, vm, groupA, groupB) = CreateMainWithTwoGroups(dataDir, activate: true);
            var alice = groupB.Members[0];
            var bob = new MemberViewModel("后端好友", "developer", Colors.SeaGreen, Colors.Teal, Presence.Idle, "", [])
            {
                AgentId = Guid.NewGuid(),
                MembershipId = Guid.NewGuid(),
                Version = 1
            };
            groupB.Members = [alice, bob];
            var mainMember = groupA.Members[0];

            // Wire real MainWindowViewModel OpenMember delegate on both groups to prove the fallback would
            // have activated MainWindow if ChatHistoryHost did not route through the invoking window's host.
            groupA.OpenMember = member => vm.DetailMember = member;
            groupB.OpenMember = member => vm.DetailMember = member;

            var now = DateTimeOffset.UtcNow;
            groupA.Append(new MessageItemViewModel(mainMember, "主窗合成消息", now) { MessageId = Guid.NewGuid() });
            groupB.Append(new MessageItemViewModel(alice, "独立窗合成消息 A", now) { MessageId = Guid.NewGuid() });
            groupB.Append(new MessageItemViewModel(bob, "独立窗合成消息 B", now.AddSeconds(1)) { MessageId = Guid.NewGuid() });
            var card = new InteractionCardViewModel(Guid.NewGuid(), Guid.NewGuid(), bob, "独立窗合成交互卡", now.AddSeconds(2), (_, _) => Task.CompletedTask);
            card.Apply(new InteractionView
            {
                InteractionId = card.InteractionId,
                MessageId = card.MessageId,
                ProjectId = groupB.ProjectId!.Value,
                RequesterAgentId = bob.AgentId!.Value,
                RequesterConnectorId = Guid.NewGuid(),
                Kind = InteractionKinds.Confirm,
                Title = "确认合成步骤",
                Body = "检查独立会话窗交互卡头像点击",
                Options = [],
                AllowText = false,
                State = InteractionStates.Pending,
                Version = 1,
                CreatedAt = now.AddSeconds(2),
                ExpiresAt = now.AddHours(1)
            });
            groupB.Append(card);

            try
            {
                vm.SelectedGroup = groupA;
                mainWindow.Activate();
                WaitUntil(() => mainWindow.IsActive);

                var mainActivatedCount = 0;
                var activateRequests = 0;
                mainWindow.Activated += (_, _) => mainActivatedCount++;
                vm.ActivateRequested += () => activateRequests++;

                // 1. Open pop-out ChatWindow for groupB while MainWindow stays visible behind it.
                vm.PopOutCommand.Execute(groupB);
                WaitUntil(() => mainWindow.FindOpenChatWindow(groupB) is { IsLoaded: true });
                var popWindow = mainWindow.FindOpenChatWindow(groupB)!;
                popWindow.ShowActivated = true;
                popWindow.Activate();
                WaitUntil(() => popWindow.IsActive);
                var popChat = (ChatView)popWindow.FindName("Chat");
                var popHistory = (ChatHistoryHost)popChat.FindName("MessageHistory");
                WaitUntil(() => !popHistory.IsPreparing && popHistory.ActiveList is { IsLoaded: true });

                Button FindMessageAvatar(ChatHistoryHost history, MemberViewModel target) =>
                    Descendants<Button>(history.ActiveList!)
                        .First(b => b.Name == "Avatar" && b.CommandParameter is MemberViewModel m && m.AgentId == target.AgentId);

                var aliceAvatar = FindMessageAvatar(popHistory, alice);
                var bobAvatar = FindMessageAvatar(popHistory, bob);
                var cardAvatar = Descendants<Button>(popHistory.ActiveList!)
                    .First(b => b.Name == "RequesterAvatar" && b.CommandParameter is MemberViewModel m && m.AgentId == bob.AgentId);

                var popActivatedCount = 0;
                popWindow.Activated += (_, _) => popActivatedCount++;

                // 1a. Click message avatar in pop-out ChatWindow -> opens detail owned by popWindow, NEVER activates MainWindow.
                mainActivatedCount = 0;
                activateRequests = 0;
                aliceAvatar.Focus();
                Drain();
                InvokeButton(aliceAvatar);
                WaitUntil(() => popWindow.ViewModel.IsMemberDetailOpen && popWindow.MemberDetailWindow is { IsVisible: true, IsActive: true });
                var popDetail = popWindow.MemberDetailWindow!;
                Assert(ReferenceEquals(popDetail.Owner, popWindow), "pop-out member detail must be owned by popWindow");
                Assert(ReferenceEquals(popWindow.ViewModel.DetailMember, alice), "pop-out member detail opened wrong member");
                Assert(!vm.IsMemberDetailOpen && mainWindow.FindOpenDialogWindow("member-detail") is null,
                    "pop-out avatar click leaked into MainWindow DetailMember");
                Assert(mainActivatedCount == 0 && activateRequests == 0 && !mainWindow.IsActive,
                    $"pop-out avatar click activated MainWindow (activated={mainActivatedCount}, requested={activateRequests})");
                WaitUntil(() => popDetail.IsKeyboardFocusWithin);

                // 1b. Minimize detail and re-click the SAME avatar -> restores & activates popDetail without waking MainWindow.
                popDetail.WindowState = WindowState.Minimized;
                Drain();
                popWindow.Activate();
                WaitUntil(() => popWindow.IsActive);
                mainActivatedCount = 0;
                InvokeButton(aliceAvatar);
                WaitUntil(() => popDetail.WindowState == WindowState.Normal && popDetail.IsActive);
                Assert(mainActivatedCount == 0 && !mainWindow.IsActive,
                    "re-clicking same avatar in pop-out activated MainWindow");

                // 1c. Click RequesterAvatar on interaction card -> switches DetailMember in place on popWindow without waking MainWindow.
                popWindow.Activate();
                WaitUntil(() => popWindow.IsActive);
                mainActivatedCount = 0;
                InvokeButton(cardAvatar);
                WaitUntil(() => ReferenceEquals(popWindow.ViewModel.DetailMember, bob) && popDetail.IsActive);
                Assert(ReferenceEquals(popWindow.MemberDetailWindow, popDetail) && !vm.IsMemberDetailOpen
                    && mainActivatedCount == 0 && !mainWindow.IsActive,
                    "interaction card avatar click in pop-out activated MainWindow or leaked to main detail");

                // 1d. Esc inside popDetail closes it and returns activation & keyboard focus to popWindow (never MainWindow).
                mainActivatedCount = 0;
                PressEscape(popDetail);
                WaitUntil(() => !popWindow.ViewModel.IsMemberDetailOpen && popWindow.MemberDetailWindow is null && popWindow.IsActive);
                Drain();
                Assert(mainActivatedCount == 0 && !mainWindow.IsActive,
                    "closing pop-out member detail via Esc activated MainWindow");
                Assert(Keyboard.FocusedElement is DependencyObject focusedAfterEsc && popWindow.IsAncestorOf(focusedAfterEsc),
                    "closing pop-out member detail via Esc did not return keyboard focus to popWindow");

                // 1e. Close via Close() while MainWindow is minimized -> keeps MainWindow minimized and returns focus to popWindow.
                mainWindow.WindowState = WindowState.Minimized;
                Drain();
                popWindow.Activate();
                WaitUntil(() => popWindow.IsActive);
                mainActivatedCount = 0;
                bobAvatar.Focus();
                Drain();
                InvokeButton(bobAvatar);
                WaitUntil(() => popWindow.MemberDetailWindow is { IsVisible: true, IsActive: true });
                popWindow.MemberDetailWindow!.Close();
                WaitUntil(() => !popWindow.ViewModel.IsMemberDetailOpen && popWindow.MemberDetailWindow is null && popWindow.IsActive);
                Drain();
                Assert(mainWindow.WindowState == WindowState.Minimized && mainActivatedCount == 0 && !mainWindow.IsActive,
                    "pop-out detail open/close woke minimized MainWindow");
                Assert(Keyboard.FocusedElement is DependencyObject focusedAfterClose && popWindow.IsAncestorOf(focusedAfterClose),
                    "closing pop-out member detail did not return keyboard focus to popWindow");

                // 1f. Pop-out floating member panel (ActivityOverflowView) in-place MemberDetailPopup:
                //     opening, Esc closing, and MainWindow group switch isolation must never activate MainWindow.
                mainWindow.WindowState = WindowState.Normal;
                Drain();
                popWindow.Activate();
                WaitUntil(() => popWindow.IsActive);
                var popMembersBtn = (Button)popChat.FindName("MembersAndTasksButton");
                InvokeButton(popMembersBtn);
                var popOverview = (OverviewPanel)popWindow.FindName("OverviewPane");
                var popFriends = (ActivityOverflowView)popOverview.FindName("FriendsList");
                WaitUntil(() => popFriends.IsShown);
                var popAliceWho = Descendants<Button>(popFriends)
                    .First(b => b.Name == "OverflowWho" && b.DataContext is ActivityRowViewModel r && ReferenceEquals(r.Member, alice));
                mainActivatedCount = 0;
                InvokeButton(popAliceWho);
                WaitUntil(() => popFriends.MemberDetailPopup.IsOpen && ReferenceEquals(popFriends.MemberDetailPopup.Member, alice));
                Assert(popFriends.MemberDetailPopup.ContentElement is { IsKeyboardFocusWithin: true }
                    && popWindow.IsActive && !mainWindow.IsActive && mainActivatedCount == 0
                    && !vm.IsMemberDetailOpen && !popWindow.ViewModel.IsMemberDetailOpen,
                    "pop-out member panel detail popup activated MainWindow or missed keyboard focus");

                // Switching MainWindow away from groupB (shared group) must NOT close popWindow's open MemberDetailPopup.
                vm.SelectedGroup = groupB;
                Drain();
                vm.SelectedGroup = groupA;
                Drain();
                Assert(popFriends.MemberDetailPopup.IsOpen && ReferenceEquals(popFriends.MemberDetailPopup.Member, alice),
                    "MainWindow conversation switch closed pop-out ChatWindow's MemberDetailPopup");

                PressEscape(popFriends.MemberDetailPopup.ContentElement!);
                WaitUntil(() => !popFriends.MemberDetailPopup.IsOpen);
                Drain();
                Assert(!popWindow.IsClosed && popWindow.IsActive && !mainWindow.IsActive && mainActivatedCount == 0,
                    "Esc on pop-out MemberDetailPopup closed popWindow or activated MainWindow");
                Assert(ReferenceEquals(Keyboard.FocusedElement, popAliceWho),
                    "Esc on pop-out MemberDetailPopup did not restore focus to the invoking avatar button");
                InvokeButton(popMembersBtn);
                WaitUntil(() => !popFriends.IsShown);

                // 2. Independent branch ChatWindow: message avatar AND GroupViewModel.OpenMemberCommand route to branchWindow only.
                var branchId = Guid.NewGuid();
                var branchMember = new MemberViewModel("分支助手", "developer", Colors.MediumPurple, Colors.SlateBlue, Presence.Idle, "", [])
                {
                    AgentId = Guid.NewGuid(),
                    MembershipId = Guid.NewGuid(),
                    Version = 1
                };
                var branchGroup = new GroupViewModel(groupB.Name, "分支会话", [Colors.CadetBlue, Colors.SteelBlue], [branchMember], new NullChannel())
                {
                    TeamId = groupB.TeamId,
                    ProjectId = groupB.ProjectId,
                    BranchViewSource = groupB,
                    PinnedBranchId = branchId,
                    OpenMember = member => vm.DetailMember = member
                };
                branchGroup.Append(new MessageItemViewModel(branchMember, "分支窗合成消息", now.AddSeconds(3)) { MessageId = Guid.NewGuid() });
                vm.PopOutCommand.Execute(branchGroup);
                WaitUntil(() => mainWindow.FindOpenChatWindow(branchGroup) is { IsLoaded: true });
                var branchWindow = mainWindow.FindOpenChatWindow(branchGroup)!;
                branchWindow.ShowActivated = true;
                branchWindow.Activate();
                WaitUntil(() => branchWindow.IsActive);
                var branchChat = (ChatView)branchWindow.FindName("Chat");
                var branchHistory = (ChatHistoryHost)branchChat.FindName("MessageHistory");
                WaitUntil(() => !branchHistory.IsPreparing && branchHistory.ActiveList is { IsLoaded: true });
                var branchAvatar = FindMessageAvatar(branchHistory, branchMember);

                mainActivatedCount = 0;
                activateRequests = 0;
                InvokeButton(branchAvatar);
                WaitUntil(() => branchWindow.ViewModel.IsMemberDetailOpen && branchWindow.MemberDetailWindow is { IsVisible: true, IsActive: true });
                Assert(ReferenceEquals(branchWindow.MemberDetailWindow!.Owner, branchWindow)
                    && !vm.IsMemberDetailOpen && mainWindow.FindOpenDialogWindow("member-detail") is null
                    && mainActivatedCount == 0 && activateRequests == 0 && !mainWindow.IsActive,
                    "branch ChatWindow avatar click activated MainWindow or opened detail on MainWindow");
                PressEscape(branchWindow.MemberDetailWindow!);
                WaitUntil(() => !branchWindow.ViewModel.IsMemberDetailOpen && branchWindow.MemberDetailWindow is null && branchWindow.IsActive);
                Drain();
                Assert(mainActivatedCount == 0 && !mainWindow.IsActive
                    && Keyboard.FocusedElement is DependencyObject branchFocused && branchWindow.IsAncestorOf(branchFocused),
                    "closing branch detail did not keep focus in branchWindow");

                // Direct fallback through branchGroup.OpenMemberCommand must also stay inside branchWindow.
                mainActivatedCount = 0;
                branchGroup.OpenMemberCommand.Execute(branchMember);
                WaitUntil(() => branchWindow.ViewModel.IsMemberDetailOpen && branchWindow.MemberDetailWindow is { IsVisible: true, IsActive: true });
                Assert(!vm.IsMemberDetailOpen && mainActivatedCount == 0 && !mainWindow.IsActive,
                    "branchGroup.OpenMemberCommand leaked to MainWindow");
                branchWindow.MemberDetailWindow!.Close();
                WaitUntil(() => !branchWindow.ViewModel.IsMemberDetailOpen && branchWindow.MemberDetailWindow is null);

                // 3. MainWindow own friend detail open/close & focus return without activating popWindow.
                mainWindow.Activate();
                WaitUntil(() => mainWindow.IsActive);
                var mainChat = (ChatView)mainWindow.FindName("ChatView");
                var mainHistory = (ChatHistoryHost)mainChat.FindName("MessageHistory");
                WaitUntil(() => !mainHistory.IsPreparing && mainHistory.ActiveList is { IsLoaded: true });
                var mainAvatar = FindMessageAvatar(mainHistory, mainMember);

                popActivatedCount = 0;
                mainAvatar.Focus();
                Drain();
                InvokeButton(mainAvatar);
                WaitUntil(() => vm.IsMemberDetailOpen && mainWindow.FindOpenDialogWindow("member-detail") is { IsVisible: true, IsActive: true });
                var mainDetail = mainWindow.FindOpenDialogWindow("member-detail")!;
                Assert(ReferenceEquals(mainDetail.Owner, mainWindow) && ReferenceEquals(vm.DetailMember, mainMember)
                    && popActivatedCount == 0 && !popWindow.IsActive,
                    "MainWindow avatar click did not open detail owned by MainWindow or activated popWindow");
                WaitUntil(() => mainDetail.IsKeyboardFocusWithin);

                PressEscape(mainDetail);
                WaitUntil(() => !vm.IsMemberDetailOpen && mainWindow.FindOpenDialogWindow("member-detail") is null && mainWindow.IsActive);
                Drain();
                Assert(popActivatedCount == 0 && !popWindow.IsActive
                    && Keyboard.FocusedElement is DependencyObject mainFocused && mainWindow.IsAncestorOf(mainFocused),
                    "closing MainWindow member detail via Esc did not return activation and focus to MainWindow");

                branchWindow.Close();
                popWindow.Close();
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

    private static void CheckFriendEditorOpensInTheInvokingPopOutWindow(string? output, bool realMouse = false)
    {
        var dataDir = TempDir();
        try
        {
            var (mainWindow, vm, groupA, groupB) = CreateMainWithTwoGroups(dataDir, activate: true);
            var alice = groupB.Members[0];
            var bob = new MemberViewModel("后端好友", "developer", Colors.SeaGreen, Colors.Teal, Presence.Idle, "", [])
            {
                AgentId = Guid.NewGuid(),
                MembershipId = Guid.NewGuid(),
                Version = 1
            };
            groupB.Members = [alice, bob];
            var now = DateTimeOffset.UtcNow;
            groupA.Append(new MessageItemViewModel(groupA.Members[0], "主窗合成消息", now) { MessageId = Guid.NewGuid() });
            groupB.Append(new MessageItemViewModel(alice, "独立窗合成消息 A", now.AddSeconds(1)) { MessageId = Guid.NewGuid() });
            groupB.Append(new MessageItemViewModel(bob, "独立窗合成消息 B", now.AddSeconds(2)) { MessageId = Guid.NewGuid() });

            try
            {
                vm.SelectedGroup = groupA;
                mainWindow.Activate();
                WaitUntil(() => mainWindow.IsActive);

                var mainActivatedCount = 0;
                var activateRequests = 0;
                mainWindow.Activated += (_, _) => mainActivatedCount++;
                vm.ActivateRequested += () => activateRequests++;

                vm.PopOutCommand.Execute(groupB);
                WaitUntil(() => mainWindow.FindOpenChatWindow(groupB) is { IsLoaded: true });
                var popWindow = mainWindow.FindOpenChatWindow(groupB)!;
                popWindow.ShowActivated = true;
                popWindow.Activate();
                WaitUntil(() => popWindow.IsActive);
                var popChat = (ChatView)popWindow.FindName("Chat");
                var popHistory = (ChatHistoryHost)popChat.FindName("MessageHistory");
                WaitUntil(() => !popHistory.IsPreparing && popHistory.ActiveList is { IsLoaded: true });

                Button FindMessageAvatar(ChatHistoryHost history, MemberViewModel target) =>
                    Descendants<Button>(history.ActiveList!)
                        .First(b => b.Name == "Avatar" && b.CommandParameter is MemberViewModel m && m.AgentId == target.AgentId);

                void AssertEditorInPopOut(MemberViewModel expected, string source)
                {
                    WaitUntil(() => vm.IsEditFriendOpen && mainWindow.FindOpenDialogWindow("edit-friend") is { IsVisible: true });
                    Drain();
                    var editor = mainWindow.FindOpenDialogWindow("edit-friend")!;
                    FlatShellChecks.Save(editor, output, source.Replace(' ', '-') + "-friend-editor.png");
                    Assert(ReferenceEquals(editor.Owner, popWindow), $"{source}: friend editor must be owned by the invoking pop-out window");
                    Assert(vm.EditFriend.AgentId == expected.AgentId && vm.EditFriend.Name == expected.Name,
                        $"{source}: friend editor must edit the clicked member");
                    Assert(ReferenceEquals(vm.SelectedGroup, groupA), $"{source}: main window must keep its own conversation");
                    Assert(activateRequests == 0 && mainActivatedCount == 0 && !mainWindow.IsActive,
                        $"{source}: opening the editor must not activate the main window");
                    Assert(!vm.IsMemberDetailOpen && mainWindow.FindOpenDialogWindow("member-detail") is null,
                        $"{source}: main window must not open its own member detail");
                }

                void CancelAndAssertFocus(string source)
                {
                    WaitUntil(() => vm.CloseEditFriendCommand.CanExecute(null));
                    var editor = mainWindow.FindOpenDialogWindow("edit-friend")!;
                    PressEscape(editor);
                    WaitUntil(() => !vm.IsEditFriendOpen && mainWindow.FindOpenDialogWindow("edit-friend") is null);
                    Drain();
                    Assert(ReferenceEquals(vm.SelectedGroup, groupA) && activateRequests == 0 && mainActivatedCount == 0 && !mainWindow.IsActive,
                        $"{source}: cancelling must keep the main window on its own conversation");
                    Assert(Keyboard.FocusedElement is DependencyObject focused && popWindow.IsAncestorOf(focused),
                        $"{source}: cancelling must return keyboard focus to the invoking pop-out window");
                }

                // 1. 成员详情右上角的编辑图标：编辑界面直接在独立会话窗打开。
                var bobAvatar = FindMessageAvatar(popHistory, bob);
                var tip = (ToolTip)bobAvatar.ToolTip;
                using var mouse = realMouse ? new CheckMouse() : null;
                if (mouse is not null)
                {
                    var area = SystemParameters.WorkArea;
                    popWindow.Topmost = true;
                    popWindow.Left = area.Left + 12;
                    popWindow.Top = area.Top + 12;
                    popWindow.Width = Math.Min(1160, area.Width - 24);
                    popWindow.Height = Math.Min(760, area.Height - 24);
                    CheckMouse.Pump(350);
                    mouse.Move(bobAvatar);
                    WaitUntil(() => tip.IsOpen);
                    mouse.Click(bobAvatar);
                    popWindow.Topmost = false;
                }
                else
                {
                    bobAvatar.Focus();
                    InvokeButton(bobAvatar);
                }
                WaitUntil(() => popWindow.ViewModel.IsMemberDetailOpen && popWindow.MemberDetailWindow is { IsVisible: true, IsActive: true });
                Assert(!tip.IsOpen, "avatar hint stayed open behind member details");
                // Count openings: testing only IsOpen after the editor appears misses a single-frame flash.
                var openings = 0;
                tip.Opened += (_, _) => openings++;
                if (mouse is not null)
                {
                    // The pointer is still on the exact pixel that opened the detail window.
                    var detail = popWindow.MemberDetailWindow!;
                    popWindow.Activate();
                    WaitUntilActive(popWindow, "detail focus away");
                    CheckMouse.Pump(450);
                    Assert(openings == 0, "restoring chat focus from member details reopened the avatar hint");
                    detail.Activate();
                    WaitUntilActive(detail, "return to member details");
                }
                var detailView = Child<HarnessHub.Client.Views.Members.MemberDetailView>(popWindow.MemberDetailWindow!);
                var editButton = (Button)detailView.FindName("EditFriendButton");
                if (mouse is null) InvokeButton(editButton);
                else mouse.Click(editButton);
                AssertEditorInPopOut(bob, "detail edit icon");
                Assert(!popWindow.ViewModel.IsMemberDetailOpen && popWindow.MemberDetailWindow is null,
                    "detail edit icon: the pop-out member detail should close when the editor opens");
                Assert(openings == 0, "avatar hint flashed during the handoff to the editor");
                var friendEditor = mainWindow.FindOpenDialogWindow("edit-friend")!;
                WaitUntilActive(friendEditor, "detail edit icon");
                mouse?.Move(bobAvatar);
                if (mouse is not null) CheckMouse.Pump(450);
                Assert(openings == 0, "inactive chat showed an avatar hint while editing");
                popWindow.Activate();
                WaitUntilActive(popWindow, "return to chat from editor");
                if (mouse is not null) CheckMouse.Pump(450);
                Assert(openings == 0, "restoring chat focus reopened the avatar hint");
                friendEditor.Activate();
                WaitUntilActive(friendEditor, "resume editing");
                CancelAndAssertFocus("detail edit icon");
                Assert(openings == 0, "closing the editor reopened the avatar hint");
                if (mouse is not null)
                {
                    mouse.Move((TextBox)popChat.FindName("Composer"));
                    mouse.Move(bobAvatar);
                    WaitUntil(() => tip.IsOpen);
                    mouse.Move((TextBox)popChat.FindName("Composer"));
                    WaitUntil(() => !tip.IsOpen);
                }
                Assert(bobAvatar.Focus() && bobAvatar.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous)),
                    "cannot reach the preceding tab stop");
                var previous = (UIElement)Keyboard.FocusedElement;
                InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(previous),
                    Environment.TickCount, Key.Tab) { RoutedEvent = Keyboard.PreviewKeyDownEvent, Source = previous });
                WaitUntil(() => bobAvatar.IsKeyboardFocused && tip.IsOpen);
                PressEscape(bobAvatar);
                Assert(!tip.IsOpen && !popWindow.IsClosed, "Escape should dismiss only the avatar hint");

                // 2. 头像右键菜单的「编辑好友」：同一个入口，同样按发起窗口打开。
                popWindow.Activate();
                WaitUntil(() => popWindow.IsActive);
                var aliceAvatar = FindMessageAvatar(popHistory, alice);
                var menu = aliceAvatar.ContextMenu!;
                menu.PlacementTarget = aliceAvatar;
                menu.IsOpen = true;
                Drain();
                var edit = menu.Items.OfType<MenuItem>().Single(item => item.Header as string == "编辑好友");
                Assert(edit.IsEnabled, "avatar context menu: 编辑好友 entry is disabled");
                ((IInvokeProvider)new MenuItemAutomationPeer(edit).GetPattern(PatternInterface.Invoke)!).Invoke();
                menu.IsOpen = false;
                Drain();
                AssertEditorInPopOut(alice, "avatar context menu");
                CancelAndAssertFocus("avatar context menu");

                // 3. 主窗口自己的入口仍然归主窗口。
                var mainFriend = new MemberViewModel("主窗好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
                {
                    AgentId = Guid.NewGuid(),
                    Version = 1
                };
                typeof(MainWindowViewModel).GetField("teamFriends", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .SetValue(vm, new[] { mainFriend });
                mainWindow.Activate();
                WaitUntil(() => mainWindow.IsActive);
                vm.OpenContextFriendEditorCommand.Execute(mainFriend);
                WaitUntil(() => vm.IsEditFriendOpen && mainWindow.FindOpenDialogWindow("edit-friend") is { IsVisible: true });
                Drain();
                var mainEditor = mainWindow.FindOpenDialogWindow("edit-friend")!;
                Assert(ReferenceEquals(mainEditor.Owner, mainWindow), "main window's own entry must stay owned by the main window");
                Assert(vm.EditFriend.AgentId == mainFriend.AgentId, "main window's own entry must edit its own friend");
                WaitUntil(() => vm.CloseEditFriendCommand.CanExecute(null));
                PressEscape(mainEditor);
                WaitUntil(() => !vm.IsEditFriendOpen && mainWindow.FindOpenDialogWindow("edit-friend") is null);

                popWindow.Close();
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

    private static void CheckFriendEditorKeepsItsWindowAndSurvivesOwnerClose(string? output)
    {
        var dataDir = TempDir();
        try
        {
            var (mainWindow, vm, groupA, groupB) = CreateMainWithTwoGroups(dataDir, activate: true);
            var alice = groupB.Members[0];
            var bob = new MemberViewModel("后端好友", "developer", Colors.SeaGreen, Colors.Teal, Presence.Idle, "", [])
            {
                AgentId = Guid.NewGuid(),
                MembershipId = Guid.NewGuid(),
                Version = 1
            };
            groupB.Members = [alice, bob];
            var memberA = groupA.Members[0];
            var now = DateTimeOffset.UtcNow;
            groupA.Append(new MessageItemViewModel(memberA, "会话 A 合成消息", now) { MessageId = Guid.NewGuid() });
            groupB.Append(new MessageItemViewModel(bob, "会话 B 合成消息", now.AddSeconds(1)) { MessageId = Guid.NewGuid() });

            try
            {
                vm.SelectedGroup = groupA;
                mainWindow.Activate();
                WaitUntil(() => mainWindow.IsActive);

                vm.PopOutCommand.Execute(groupB);
                WaitUntil(() => mainWindow.FindOpenChatWindow(groupB) is { IsLoaded: true });
                var popB = mainWindow.FindOpenChatWindow(groupB)!;
                popB.ShowActivated = true;
                popB.Activate();
                WaitUntil(() => popB.IsActive);

                vm.PopOutCommand.Execute(groupA);
                WaitUntil(() => mainWindow.FindOpenChatWindow(groupA) is { IsLoaded: true });
                var popA = mainWindow.FindOpenChatWindow(groupA)!;
                popA.ShowActivated = true;
                popA.Activate();
                WaitUntil(() => popA.IsActive);

                ChatHistoryHost History(ChatWindow window) =>
                    (ChatHistoryHost)((ChatView)window.FindName("Chat")).FindName("MessageHistory");

                Button FindMessageAvatar(ChatHistoryHost history, MemberViewModel target) =>
                    Descendants<Button>(history.ActiveList!)
                        .First(b => b.Name == "Avatar" && b.CommandParameter is MemberViewModel m && m.AgentId == target.AgentId);

                (ContextMenu Menu, MenuItem Item) OpenEditFriendMenuItem(Button avatar)
                {
                    var menu = avatar.ContextMenu!;
                    menu.PlacementTarget = avatar;
                    menu.IsOpen = true;
                    Drain();
                    var item = menu.Items.OfType<MenuItem>().Single(entry => entry.Header as string == "编辑好友");
                    Assert(item.IsEnabled, "编辑好友 entry is disabled");
                    return (menu, item);
                }

                var historyB = History(popB);
                WaitUntil(() => !historyB.IsPreparing && historyB.ActiveList is { IsLoaded: true });
                var historyA = History(popA);
                WaitUntil(() => !historyA.IsPreparing && historyA.ActiveList is { IsLoaded: true });

                // 1. 会话 B 的独立窗打开编辑器（编辑 bob），并留下未保存输入。
                popB.Activate();
                WaitUntil(() => popB.IsActive);
                InvokeButton(FindMessageAvatar(historyB, bob));
                WaitUntil(() => popB.ViewModel.IsMemberDetailOpen && popB.MemberDetailWindow is { IsVisible: true, IsActive: true });
                InvokeButton((Button)Child<HarnessHub.Client.Views.Members.MemberDetailView>(popB.MemberDetailWindow!).FindName("EditFriendButton"));
                WaitUntil(() => vm.IsEditFriendOpen && mainWindow.FindOpenDialogWindow("edit-friend") is { IsVisible: true });
                Drain();
                var editor = mainWindow.FindOpenDialogWindow("edit-friend")!;
                Assert(ReferenceEquals(editor.Owner, popB) && vm.EditFriend.AgentId == bob.AgentId,
                    "the editor must open in window B for bob");
                vm.EditFriend.Name = "未保存草稿";
                FlatShellChecks.Save(editor, output, "friend-editor-before-second-request.png");

                // 2. 在另一个独立窗（会话 A）点「编辑好友」：旧编辑器留在原窗口、保留草稿，不被当作 memberA 的界面。
                popA.Activate();
                WaitUntil(() => popA.IsActive);
                var avatarA = FindMessageAvatar(historyA, memberA);
                var (menuA, edit) = OpenEditFriendMenuItem(avatarA);
                ((IInvokeProvider)new MenuItemAutomationPeer(edit).GetPattern(PatternInterface.Invoke)!).Invoke();
                menuA.IsOpen = false;
                Drain();
                WaitUntil(() => mainWindow.FindOpenDialogWindow("edit-friend") is { IsVisible: true });
                Assert(ReferenceEquals(mainWindow.FindOpenDialogWindow("edit-friend"), editor),
                    "a second request must reuse the open editor, not replace it");
                Assert(ReferenceEquals(editor.Owner, popB),
                    "an open editor must not be re-parented to the requesting window");
                Assert(vm.EditFriend.AgentId == bob.AgentId && vm.EditFriend.Name == "未保存草稿",
                    "a second request must not retarget the open editor or discard its unsaved input");
                Assert(ReferenceEquals(vm.SelectedGroup, groupA), "main window must keep its own conversation");

                // 3. 关闭拥有编辑器的独立窗：编辑状态随之清理。
                popB.Close();
                WaitUntil(() => !vm.IsEditFriendOpen && mainWindow.FindOpenDialogWindow("edit-friend") is null);
                Drain();

                // 4. 再从会话 A 的独立窗编辑另一个好友：对象与 owner 都属于新请求。
                popA.Activate();
                WaitUntil(() => popA.IsActive);
                var (menuA2, edit2) = OpenEditFriendMenuItem(avatarA);
                ((IInvokeProvider)new MenuItemAutomationPeer(edit2).GetPattern(PatternInterface.Invoke)!).Invoke();
                menuA2.IsOpen = false;
                Drain();
                WaitUntil(() => vm.IsEditFriendOpen && mainWindow.FindOpenDialogWindow("edit-friend") is { IsVisible: true });
                Drain();
                var editor2 = mainWindow.FindOpenDialogWindow("edit-friend")!;
                Assert(ReferenceEquals(editor2.Owner, popA),
                    "after the owner window closed, a new editor must be owned by the requesting window");
                Assert(vm.EditFriend.AgentId == memberA.AgentId && vm.EditFriend.Name == memberA.Name,
                    "after the owner window closed, the new editor must edit the newly requested friend");
                FlatShellChecks.Save(editor2, output, "friend-editor-after-owner-close.png");
                WaitUntil(() => vm.CloseEditFriendCommand.CanExecute(null));
                PressEscape(editor2);
                WaitUntil(() => !vm.IsEditFriendOpen && mainWindow.FindOpenDialogWindow("edit-friend") is null);

                popA.Close();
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

    private static void PressEscape(UIElement target)
    {
        var source = PresentationSource.FromVisual(target)
            ?? throw new InvalidOperationException("Escape target has no PresentationSource.");
        var key = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape)
        {
            RoutedEvent = UIElement.PreviewKeyDownEvent
        };
        target.RaiseEvent(key);
        if (key.Handled) return;
        key.RoutedEvent = UIElement.KeyDownEvent;
        target.RaiseEvent(key);
    }

    /// <summary>
    /// 全部设置 and 用量 are shared windows: they must open in the window that asked for them (first open, a second
    /// request from another conversation window, an explicit caller), return focus there on close, survive that
    /// window's close, and keep independent native stacking and minimization.
    /// </summary>
    private static void CheckSharedWindowsOpenInTheInvokingPopOutWindow()
    {
        var dataDir = TempDir();
        try
        {
            var (mainWindow, vm, groupA, groupB) = CreateMainWithTwoGroups(dataDir, activate: true);
            try
            {
                vm.SelectedGroup = groupA;
                mainWindow.Activate();
                WaitUntil(() => mainWindow.IsActive);

                var mainActivatedCount = 0;
                var activateRequests = 0;
                mainWindow.Activated += (_, _) => mainActivatedCount++;
                vm.ActivateRequested += () => activateRequests++;

                vm.PopOutCommand.Execute(groupB);
                WaitUntil(() => mainWindow.FindOpenChatWindow(groupB) is { IsLoaded: true });
                var popB = mainWindow.FindOpenChatWindow(groupB)!;
                popB.ShowActivated = true;
                popB.Activate();
                WaitUntil(() => popB.IsActive);

                vm.PopOutCommand.Execute(groupA);
                WaitUntil(() => mainWindow.FindOpenChatWindow(groupA) is { IsLoaded: true });
                var popA = mainWindow.FindOpenChatWindow(groupA)!;
                popA.ShowActivated = true;
                popA.Activate();
                WaitUntil(() => popA.IsActive);

                void AssertMainStayedBehind(string source) =>
                    Assert(mainActivatedCount == 0 && activateRequests == 0 && !mainWindow.IsActive,
                        $"{source}: the main window must not be brought to the front");

                // 1. 首次打开：在会话 B 的独立窗里发起，全部设置直接归 B。
                popB.Activate();
                WaitUntil(() => popB.IsActive);
                var rail = (GroupRail)mainWindow.FindName("Rail");
                var gear = (ToggleButton)rail.FindName("SettingsAction");
                var toggle = (IToggleProvider)new ToggleButtonAutomationPeer(gear).GetPattern(PatternInterface.Toggle)!;
                toggle.Toggle();
                WaitUntil(() => vm.IsSettingsOpen);
                PressEscape(popB.Chat);
                WaitUntil(() => !vm.IsSettingsOpen);
                Assert(popB.IsActive && popB.IsVisible, "Escape must dismiss quick settings without closing the chat");
                toggle.Toggle();
                WaitUntil(() => vm.IsSettingsOpen);
                var quick = (SettingsView)mainWindow.FindName("Settings");
                InvokeButton((Button)quick.FindName("AllSettingsAction"));
                var settings = CurrentSettings();
                Assert(IsIndependent(settings, popB), "settings must retain the caller without native ownership");
                WaitUntilActive(settings, "first open");
                AssertMainStayedBehind("first open");

                // 2. 已开时再次唤起：以实际操作的窗口（会话 A 的独立窗）为准。
                popA.Activate();
                WaitUntil(() => popA.IsActive);
                vm.OpenAllSettingsCommand.Execute(null);
                Drain();
                Assert(ReferenceEquals(CurrentSettings(), settings), "a second request must reuse the open settings window");
                Assert(IsIndependent(settings, popA), "settings must follow the latest caller without native ownership");
                WaitUntilActive(settings, "second request");
                AssertMainStayedBehind("second request");

                // 3. 关闭后焦点回到调用窗口。
                PressEscape(settings);
                WaitUntil(() => !vm.IsAllSettingsOpen && !settings.IsVisible);
                WaitUntil(() => popA.IsActive);
                Assert(Keyboard.FocusedElement is DependencyObject focused && popA.IsAncestorOf(focused),
                    "closing all settings must return keyboard focus to the invoking pop-out window");
                AssertMainStayedBehind("after close");

                // 4. 显式调用方（@KeyVault 候选 / 浏览器预览窗）优先于当前活动窗口。
                AllSettingsWindow.SetPendingReturnFocusWindow(popB);
                vm.OpenAllSettingsCommand.Execute(null);
                settings = CurrentSettings();
                Assert(IsIndependent(settings, popB) && settings.IsVisible, "settings did not track the explicit caller");
                // The explicit caller is not the active window here, so only the return target is asserted: activation
                // follows the active window, and the caller a user clicks in is the one they are working in.
                AssertMainStayedBehind("explicit caller");

                // 5. 调用窗口关闭后设置窗继续独立显示。
                popB.Close();
                WaitUntil(() => mainWindow.FindOpenChatWindow(groupB) is null);
                Drain();
                Assert(settings.IsVisible && settings.Owner is null,
                    "closing the invoking pop-out window must not close the shared settings window");
                settings.Close();
                WaitUntil(() => !vm.IsAllSettingsOpen && !settings.IsVisible);

                // 6. 从主窗口启动也保持独立。
                mainWindow.Activate();
                WaitUntil(() => mainWindow.IsActive);
                mainActivatedCount = 0;
                vm.OpenAllSettingsCommand.Execute(null);
                settings = CurrentSettings();
                Assert(IsIndependent(settings, mainWindow), "settings opened from main must stay independent");
                CheckIndependentMinimize(settings, mainWindow);
                settings.Close();
                WaitUntil(() => !vm.IsAllSettingsOpen && !settings.IsVisible);

                // 7. 用量窗口走同一条路径。
                Assert(mainWindow.FindOpenChatWindow(groupA) is not null && popA.IsVisible,
                    "the other pop-out window must still be open before the usage dashboard check");
                popA.Activate();
                WaitUntilActive(popA, "pop-out before the usage dashboard");
                // Step 6's own close returned activation to the main window; count from here.
                mainActivatedCount = 0;
                vm.OpenUsageDashboardCommand.Execute(null);
                var usage = CurrentUsage();
                Assert(IsIndependent(usage, popA), "usage must stay independent of the caller");
                WaitUntilActive(usage, "usage dashboard");
                CheckIndependentMinimize(usage, popA);
                AssertMainStayedBehind("usage dashboard");
                usage.Close();
                WaitUntil(() => !vm.IsUsageDashboardOpen && !usage.IsVisible);
                WaitUntil(() => popA.IsActive);
                AssertMainStayedBehind("after closing the usage dashboard");

                // Branch management is also shared for a conversation shown in both windows.
                groupA.Branches!.ApplyProject(Guid.NewGuid(), 1);
                var branches = mainWindow.ChatView.OpenBranches()!;
                WaitUntilActive(branches, "branch management from main");
                popA.Activate();
                WaitUntilActive(popA, "pop-out before branch management");
                mainActivatedCount = 0;
                Assert(popA.Chat.OpenBranches() == branches && branches.Owner == popA, "branch management kept its first caller");
                WaitUntilActive(branches, "branch management from pop-out");
                branches.Close();
                WaitUntilActive(popA, "return from branch management");
                AssertMainStayedBehind("branch management reuse");

                popA.Close();
                Drain();
            }
            finally { mainWindow.Close(); Drain(); }
        }
        finally { CleanupDir(dataDir); }
    }

    /// <summary>
    /// Closing the independent session window closes its preview. Settings opened from
    /// 「网站账号」 and the draft typed into it must stay.
    /// </summary>
    private static void CheckSettingsFromPreviewSurvivesSessionClose()
    {
        var dataDir = TempDir();
        BrowserPreviewWindow? preview = null;
        try
        {
            var (mainWindow, vm, groupA, groupB) = CreateMainWithTwoGroups(dataDir, activate: true);
            try
            {
                vm.SelectedGroup = groupA;
                mainWindow.Activate();
                WaitUntil(() => mainWindow.IsActive);

                vm.PopOutCommand.Execute(groupB);
                WaitUntil(() => mainWindow.FindOpenChatWindow(groupB) is { IsLoaded: true });
                var popB = mainWindow.FindOpenChatWindow(groupB)!;
                popB.ShowActivated = true;
                popB.Activate();
                WaitUntil(() => popB.IsActive);

                var source = new WebsiteSettingsPreviewSource(() => vm.OpenAllSettingsCommand.Execute(null));
                var project = Guid.NewGuid();
                var branch = Guid.NewGuid();
                var opened = BrowserPreviewWindow.OpenWithSource(
                    source, project, branch, "合成预览", owner: popB, autoPoll: false);
                preview = opened;
                WaitUntil(() => opened.IsLoaded && opened.IsVisible);
                Assert(IsIndependent(opened, popB), "the preview must be independent of its chat");
                CheckIndependentMinimize(opened, popB);

                // The real 「网站账号」 handler names the preview as the caller and asks for all settings.
                opened.OpenWebsiteAccountsForTest();
                var settings = CurrentSettings();
                Assert(IsIndependent(settings, opened), "settings must be independent of the preview");
                WaitUntilActive(settings, "settings from the preview");

                var search = (TextBox)settings.FindName("SettingsSearchBox");
                search.Text = "未保存草稿";
                Drain();
                Assert(vm.AllSettings.SearchText == "未保存草稿", "the settings draft did not reach the shared preferences");

                var passive = BrowserPreviewWindow.OpenAutoPopupWithSource(
                    source, project, branch, "合成预览", Guid.NewGuid(), owner: mainWindow, autoPoll: false);
                Assert(passive == opened && IsIndependent(passive, popB) && settings.IsActive,
                    "a passive update stole the preview or activated it over settings");
                vm.PopOutCommand.Execute(groupA);
                WaitUntil(() => mainWindow.FindOpenChatWindow(groupA) is { IsLoaded: true });
                var popA = mainWindow.FindOpenChatWindow(groupA)!;
                var reopened = BrowserPreviewWindow.OpenWithSource(
                    source, project, branch, "合成预览", owner: popA, autoPoll: false);
                Assert(reopened == opened && IsIndependent(reopened, popA), "explicit preview reuse must follow its new caller");
                popB.Close();
                WaitUntil(() => mainWindow.FindOpenChatWindow(groupB) is null);
                Assert(opened.IsVisible && IsIndependent(settings, opened), "the previous caller affected settings or preview");
                popA.Close();
                WaitUntil(() => mainWindow.FindOpenChatWindow(groupA) is null);
                Drain();

                Assert(!opened.IsVisible, "closing the session window must still close its preview window");
                Assert(settings.IsVisible && vm.IsAllSettingsOpen && settings.Owner is null,
                    "closing the session window must not close the settings window opened from the preview");
                Assert(search.Text == "未保存草稿" && vm.AllSettings.SearchText == "未保存草稿",
                    "the draft typed into all settings was lost with the preview window");

                settings.Close();
                WaitUntil(() => !vm.IsAllSettingsOpen && !settings.IsVisible);
            }
            finally { mainWindow.Close(); Drain(); }
        }
        finally
        {
            if (preview is { IsVisible: true }) preview.Close();
            CleanupDir(dataDir);
        }
    }

    /// <summary>A preview source that only offers 「网站账号」, so the settings chain is checked without a live preview.</summary>
    private sealed class WebsiteSettingsPreviewSource(Action openSettings) : IBrowserPreviewSource
    {
        public object ScopeIdentity => this;
        public long Generation => 1;
        public bool SupportsWebsiteSettings => true;
        public void OpenWebsiteSettings(string? siteOrigin) => openSettings();
        public Task<IReadOnlyList<BrowserPreviewView>> ListAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<BrowserPreviewView>>([]);
        public Task<BrowserPreviewFrameView?> ReadAsync(Guid projectId, Guid branchId, Guid previewId, long afterSequence, CancellationToken cancellationToken) =>
            Task.FromResult<BrowserPreviewFrameView?>(null);
    }

    /// <summary>Waits for a real activation and says what the window looked like when it never came.</summary>
    private static void WaitUntilActive(Window window, string source, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!window.IsActive)
        {
            if (Environment.TickCount64 > deadline)
                throw new InvalidOperationException(
                    $"ChatWindowEditChecks failed: {source}: the window never became active (visible={window.IsVisible}, state={window.WindowState}, owner={window.Owner?.GetType().Name}, showActivated={window.ShowActivated})");
            Drain();
            Thread.Sleep(15);
        }

        Drain();
    }

    private static AllSettingsWindow CurrentSettings()
    {
        WaitUntil(() => Application.Current.Windows.OfType<AllSettingsWindow>().Any(window => window.IsVisible));
        return Application.Current.Windows.OfType<AllSettingsWindow>().Single(window => window.IsVisible);
    }

    private static UsageDashboardWindow CurrentUsage()
    {
        WaitUntil(() => Application.Current.Windows.OfType<UsageDashboardWindow>().Any(window => window.IsVisible));
        return Application.Current.Windows.OfType<UsageDashboardWindow>().Single(window => window.IsVisible);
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

    private static (MainWindow Window, MainWindowViewModel ViewModel, GroupViewModel GroupA, GroupViewModel GroupB) CreateMainWithTwoGroups(string dataDir, bool activate = false, bool browser = false)
    {
        var teamId = Guid.NewGuid();
        var candidate = Guid.NewGuid();
        var connector = Guid.NewGuid();
        var projectA = Guid.NewGuid();
        var projectB = Guid.NewGuid();
        var admin = SearchChecksProxy.Make<IAdminService>((method, _) =>
        {
            if (browser && method.Name == nameof(IAdminService.ListBrowserPreviewsAsync))
                return Task.FromResult<IReadOnlyList<BrowserPreviewView>>([]);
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

        var vm = new MainWindowViewModel(new Info(), queries, commands, admin, events, new AvatarStore(dataDir),
            entries: browser ? new MetaEntriesView { Http = true, Mcp = true, A2a = false, EventStream = true,
                ReceiverBrowserPreviews = true, KeyVault = true, KeyVaultWebsiteAccounts = true } : null);
        var groupA = CreateGroup(teamId, projectA, "群聊 A");
        var groupB = CreateGroup(teamId, projectB, "群聊 B");

        var window = new MainWindow(vm) { ShowActivated = activate, ShowInTaskbar = false };
        window.Show();
        Drain();
        vm.Groups.Add(groupA);
        vm.Groups.Add(groupB);
        return (window, vm, groupA, groupB);
    }

    private static GroupViewModel CreateGroup(Guid teamId, Guid? projectId, string name)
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
