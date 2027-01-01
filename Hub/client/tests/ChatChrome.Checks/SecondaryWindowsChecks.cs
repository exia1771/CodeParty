using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Members;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

internal static partial class SecondaryWindowsChecks
{
    public static void Run(string? screenshots)
    {
        CheckCreateGroupDialog(screenshots);
        CheckFriendsDialog(screenshots);
        CheckFriendsDialog(screenshots, popup: true);
        CheckMemberDetailDialog(screenshots);
        CheckAllSettingsWindow(screenshots);
        CheckBatch2RepresentativeDialogs(screenshots);
        CheckOwnedChildWindowCloseAndReopen();
        CheckMainChatComparison(screenshots);
        Console.WriteLine("PASS: secondary windows design system (white-dominant reading baseline, CreateGroup, Friends, MemberDetail, AllSettings, EditFriend, GroupSettings, Confirm, owned child close/reopen, MainChat comparison)");
    }

    private static void CheckOwnedChildWindowCloseAndReopen()
    {
        var shell = CreateShell();
        var owner = new Window
        {
            Width = 820,
            Height = 600,
            ShowActivated = false,
            ShowInTaskbar = false,
            Title = "Owned child reopen host"
        };
        owner.Show();
        try
        {
            Drain();
            // Rapidly open, close, and reopen DialogHostWindow (both normal Close and ForceClose) with an owner.
            for (var round = 0; round < 3; round++)
            {
                var view = new FriendsDialog();
                var host = new DialogHostWindow(owner, "好友与发现", view, shell, 560, 620, 440, 420)
                {
                    ShowInTaskbar = false
                };
                Assert(host.ShowActivated == owner.ShowActivated,
                    "DialogHostWindow did not inherit owner's ShowActivated setting");
                host.Show();
                Drain();
                Assert(host.IsVisible && ReferenceEquals(host.Owner, owner),
                    $"DialogHostWindow round {round} failed to show with owner");
                if (round % 2 == 0) host.Close();
                else host.ForceClose();
                Drain();
                Assert(!host.IsVisible, $"DialogHostWindow round {round} did not close cleanly");
            }

            // Open, close, and reopen AllSettingsWindow owned by host.
            for (var round = 0; round < 2; round++)
            {
                var settings = new AllSettingsWindow(shell, _ => { })
                {
                    Owner = owner,
                    ShowActivated = false,
                    ShowInTaskbar = false
                };
                settings.Show();
                Drain();
                Assert(settings.IsVisible, $"AllSettingsWindow round {round} failed to show");
                settings.Close();
                Drain();
                Assert(!settings.IsVisible, $"AllSettingsWindow round {round} did not close cleanly");
            }
        }
        finally
        {
            owner.Close();
            Drain();
        }
        Console.WriteLine("PASS: owned child windows inherit activation policy and survive rapid close/reopen cleanly");
    }

    private static void CheckMoveHandle(Thumb handle, Button action, string? screenshots = null)
    {
        var window = Window.GetWindow(handle)!;
        bool Hit(FrameworkElement element, double x) =>
            window.InputHitTest(element.TranslatePoint(new Point(x, element.ActualHeight / 2), window)) is DependencyObject hit
                && (hit == element || element.IsAncestorOf(hit));
        Assert(handle.IsVisible && handle.Cursor == Cursors.SizeAll && !handle.Focusable
            && Equals(handle.ToolTip, Loc.T("Shell.Popup.Move")) && Hit(handle, 64) && Hit(handle, handle.ActualWidth / 2),
            $"title and background should both offer a drag hint on {handle.Name}");
        Assert(Hit(action, action.ActualWidth / 2), $"the move handle intercepted {action.Name}");
        var hover = (DependencyPropertyKey)typeof(UIElement).GetField("IsMouseOverPropertyKey",
            BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var previous = handle.IsMouseOver;
        try
        {
            var grip = (Border)handle.Template.FindName("Grip", handle);
            handle.SetValue(hover, false);
            Assert(grip.Opacity == 0, "the grip should be hidden at rest");
            handle.SetValue(hover, true);
            Drain();
            Assert(grip.IsVisible && grip.Opacity > 0 && grip.ActualWidth > 0, "missing hover grip");
            if (screenshots is not null) Save(window, screenshots, $"popup-{handle.Name}-hover.png");
        }
        finally { handle.SetValue(hover, previous); }
    }

    private static (List<MemberViewModel> Friends, List<ConnectorView> Connectors) FriendChoices()
    {
        var friends = new List<MemberViewModel>();
        var connectors = new List<ConnectorView>();
        void Add(string name, string harness, string version, string color, string hostName, string path)
        {
            var shade = (Color)ColorConverter.ConvertFromString(color);
            var friend = new MemberViewModel(name, "developer", shade, shade, Presence.Idle, "", []) { AgentId = Guid.NewGuid() };
            friend.UpdateConnection(1, DateTimeOffset.Now.AddSeconds(-8), null);
            friends.Add(friend);
            connectors.Add(new ConnectorView
            {
                ConnectorId = Guid.NewGuid(), AgentId = friend.AgentId!.Value, EntryType = "receiver", HarnessName = harness,
                HarnessVersion = version, DisplayName = hostName, LocalWorkspaceRoot = path, ReceiverDefaultWorkspace = path,
                ReceiverPathKind = "posix", ReceiverBrowseRoots = [path], IsReceiverOnline = true, CanInvite = true,
                ProjectAllowlist = [], Capabilities = ["http"], ActiveTokenCount = 1, LastSeenAt = DateTimeOffset.Now.AddSeconds(-8)
            });
        }
        Add("Codex", "Codex", "0.172.0", "#AF6857", "Studio-PC", "/home/demo/workspace/code-party");
        Add("哈基米", "Antigravity", "1.5.18", "#2B8778", "Design-Book", "/home/demo/projects/design");
        Add("大肥鱼", "DeepSeek", "0.2.2-rc.5", "#547F99", "Dev-Box", "/srv/projects/review");
        Add("Astra", "Codex", "0.172.0", "#8069A4", "Studio-PC", "/home/demo/workspace");
        Add("小海螺", "MiniMax", "0.8.2", "#B58049", "Dev-Box", "/srv/projects");
        Add("Nova", "Antigravity", "1.5.18", "#5975AD", "Studio-PC", "/home/demo/web");
        var codexConnector = connectors[0];
        connectors.Add(codexConnector with
        {
            ConnectorId = Guid.NewGuid(), ReceiverPathKind = "windows", ReceiverDefaultWorkspace = @"D:\Projects",
            ReceiverBrowseRoots = [@"D:\Projects"]
        });
        connectors.Add(codexConnector with { ConnectorId = Guid.NewGuid(), DisplayName = "Dev-Box" });

        return (friends, connectors);
    }

    internal static void CheckCreateGroupDialog(string? screenshots)
    {
        var (friends, connectors) = FriendChoices();
        var codex = friends[0];
        var gemini = friends[1];
        var codexConnector = connectors[0];
        var geminiConnector = connectors[1];
        var shell = CreateShell(connectors, friends.ToArray());
        var host = new MainWindow(shell) { ShowActivated = false, ShowInTaskbar = false, Width = 1270, Height = 806 };
        host.Show();
        void Click(Button button)
        {
            Assert(button.IsVisible && button.IsEnabled, $"disabled action {button.Name}");
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
        }
        void OpenCard(Button launcher)
        {
            Click(launcher);
            var stop = DateTime.UtcNow.AddSeconds(5);
            while (host.CreateGroupSurface is not { IsVisible: true } && DateTime.UtcNow < stop)
            {
                Drain();
                Thread.Sleep(10);
            }
            Drain();
            Assert(host.CreateGroupSurface is { IsVisible: true } && host.FindOpenDialogWindow("create-group") is null,
                "main rail did not open a new conversation in the main window");
        }
        void Escape()
        {
            host.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(host)!, Environment.TickCount, Key.Escape)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Drain();
        }
        try
        {
            Drain();
            var launch = FindDescendants<Button>(host).Single(b => b.Name == "AddAction");
            OpenCard(launch);
            var view = host.CreateGroupSurface!;
            PopupMotionChecks.WaitForRest(view, view.Card);
            Assert(shell.CreateGroup.Choices.Count == 6 && shell.CreateGroup.SelectedCount == 6,
                $"opening from the rail should preselect the available receivers ({shell.CreateGroup.Choices.Count}, {shell.CreateGroup.Error})");
            shell.CreateGroup.Name = "桌面端改版";
            foreach (var row in shell.CreateGroup.Choices.Skip(3)) row.IsSelected = false;
            Drain();
            var submitBtn = view.CreateSubmitButton;
            Assert(view.FriendChoicesList.Items.Count == 6 && view.WorkspaceList.Items.Count == 3,
                $"expected 6 friends, 3 selected, got {view.FriendChoicesList.Items.Count}/{view.WorkspaceList.Items.Count}");
            Assert(view.NameBox.IsVisible && view.DefaultFolderBox.IsVisible && submitBtn.IsVisible
                && view.Card.Children.OfType<ResizeHandles>().Single().Children.Count == 8 && view.LeftMove.IsVisible && view.RightMove.IsVisible,
                "essential inputs, resize grips or title handles missing");
            Assert(Equals(submitBtn.Background, Application.Current.FindResource("Brush.AccentStrong")),
                "CreateGroup primary CTA should use Brush.AccentStrong");
            Save(host, screenshots, "create-group-light.png");
            Assert(view.FormScroll.ScrollableHeight < 1, "three workspaces should fit without scrolling");
            Assert(view.FindName("ThemeLeft") is null && view.FindName("ThemeRight") is null,
                "the conversation dialog must not have a local theme switch");
            CheckMoveHandle(view.RightMove, view.CloseButton, screenshots);
            var originalTheme = shell.Settings.Theme;
            try
            {
                shell.Settings.Theme = ThemeChoice.Dark;
                Drain();
                Assert(((Border)view.Card.Children[0]).Background == host.FindResource("Brush.Surface.Card"),
                    "conversation popup did not follow the global theme");
                Save(host, screenshots, "create-group-dark.png");
            }
            finally
            {
                shell.Settings.Theme = originalTheme;
                Drain();
            }
            Click(view.Find);
            view.SearchBox.Text = "Antigravity";
            Drain();
            Assert(view.FriendChoicesList.Items.Count == 2 && view.WorkspaceList.Items.Count == 3,
                "the search filter leaked into the selected workspaces");
            Click(view.ToggleAll);
            Assert(view.WorkspaceList.Items.Count == 4, "select all should only affect matching friends");
            Click(view.ToggleAll);
            Assert(view.WorkspaceList.Items.Count == 2, "clearing filtered selection affected unrelated friends");
            Escape();
            Assert(view.FriendChoicesList.Items.Count == 6 && !view.SearchFrame.IsVisible, "Esc did not exit only search");
            shell.CreateGroup.Choices[1].IsSelected = true;
            Drain();
            var combo = FindDescendants<ComboBox>(view.WorkspaceList).First();
            combo.IsDropDownOpen = true;
            Drain();
            var drop = (Popup)combo.Template.FindName("PART_Popup", combo);
            Assert(drop.IsOpen && combo.ItemContainerStyle == combo.FindResource("FriendsComboBoxItem"), "unthemed receiver menu");
            Phase1MainWindowFixture.SaveElement((FrameworkElement)drop.Child, screenshots, "create-group-receivers.png");
            combo.IsDropDownOpen = false;
            var first = shell.CreateGroup.Choices[0];
            first.WorkspacePath = "/home/demo/custom";
            combo.SelectedIndex = 1;
            Drain();
            Assert(first.SelectedConnector == first.Connectors[1] && first.WorkspacePath.Length == 0, "path leaked across connectors");
            combo.SelectedIndex = 0;
            Drain();
            Assert(first.WorkspacePath == "/home/demo/custom" && first.RequiresRemoteDirectoryVerification,
                "returning to a connector must restore and verify its draft");
            first.ResetWorkspace();
            Assert(first.EffectiveWorkspacePath is null, "the default workspace could not be restored");
            var confirmSubmits = 0;
            var previousSubmit = shell.CreateGroup.Submit;
            shell.CreateGroup.Submit = () => { confirmSubmits++; return Task.FromResult<string?>(null); };
            var confirmation = new OutsideRootConfirmation
            {
                Items =
                [
                    new OutsideRootConfirmationItem(codex.AgentId!.Value, codexConnector.ConnectorId, codex.Name, "本机 WSL", "/mnt/d/projects/code-party/Hub", "/mnt/d/projects/code-party/Hub", true, ["/home/dev"]),
                    new OutsideRootConfirmationItem(gemini.AgentId!.Value, geminiConnector.ConnectorId, gemini.Name, "远程 Linux", "/mnt/d/projects/code-party", "/mnt/d/projects/code-party", true, ["/home/dev"])
                ],
                Fingerprint = OutsideRootConfirmation.ComputeFingerprint(shell.CreateGroup.Choices),
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
            };
            shell.CreateGroup.SetOutsideRootConfirmation(confirmation);
            Drain();
            PopupMotionChecks.WaitForRest(view.ConfirmPanel, view.ConfirmDialog);
            Assert(view.ConfirmPanel.IsVisible && view.ConfirmCreate.IsEnabled && !view.CreateSubmitButton.IsEnabled,
                "a separate confirmation must be required for outside-root paths");
            Save(host, screenshots, "create-group-confirm.png");
            Escape();
            Assert(!view.ConfirmPanel.IsVisible && shell.IsCreateGroupOpen && confirmSubmits == 0, "Esc confirmed or closed the form");
            shell.CreateGroup.SetOutsideRootConfirmation(confirmation);
            Drain();
            Click(view.ConfirmCreate);
            Assert(confirmSubmits == 1, "outside-root confirmation did not execute SubmitCommand exactly once");
            shell.CreateGroup.ClearOutsideRootConfirmation();
            shell.CreateGroup.Submit = previousSubmit;
            host.Width = 700;
            host.Height = 800;
            Drain();
            Save(host, screenshots, "create-group-700.png");
            host.Width = 570;
            host.Height = 665;
            Drain();
            Assert(view.ChooseButton.IsVisible && !view.RosterPane.IsVisible && submitBtn.IsVisible, "compact form is clipped");
            CheckMoveHandle(view.RightMove, view.CloseButton);
            Save(host, screenshots, "create-group-narrow.png");
            Click(view.ChooseButton);
            Assert(view.RosterPane.IsVisible && !view.FormPane.IsVisible, "compact friends entry did not open");
            CheckMoveHandle(view.LeftMove, view.DoneChoosing);
            Escape();
            Assert(view.FormPane.IsVisible && shell.IsCreateGroupOpen, "back from compact selection closed the form");
            Click(view.CloseButton);
            Assert(!shell.IsCreateGroupOpen && host.CreateGroupSurface is null, "manual close left the popup active");
            OpenCard(launch);
            Escape();
            Assert(!shell.IsCreateGroupOpen && host.CreateGroupSurface is null, "Esc left the popup active");
            Console.WriteLine("PASS: conversation popup, directory drafts, theme, selection, confirmation and compact layout");
        }
        finally
        {
            host.Close();
            shell.Shutdown();
            Drain();
        }
    }

    internal static void CheckFriendsDialog(string? screenshots, bool popup = false, bool measureEntrance = false)
    {
        var now = DateTimeOffset.UtcNow;
        var team = Guid.NewGuid();
        var agents = new List<AgentAdminView>();
        var connectors = new List<ConnectorView>();
        var credentials = new List<ReceiverCredentialView>
        {
            new() { CredentialId = Guid.NewGuid(), TeamId = team, Label = "这台电脑", CreatedAt = now.AddDays(-5), LastUsedAt = now.AddMinutes(-3) }
        };
        DiscoveredReceiverView? request = new()
        {
            DiscoveryId = Guid.NewGuid(), InstallationId = Guid.NewGuid(), Status = DiscoveryStatuses.Pending,
            CredentialId = credentials[0].CredentialId, CredentialLabel = credentials[0].Label,
            HarnessName = "Code CLI", HarnessVersion = "3.0", Host = "GN-002", SuggestedName = "小助手",
            FirstSeenAt = now, LastSeenAt = now, EntryType = "http", Capabilities = []
        };
        void AddFriend(string name, string? harness, string? version, DateTimeOffset seen)
        {
            var agent = new AgentAdminView
            {
                AgentId = Guid.NewGuid(), TeamId = team, Name = name, Role = "", Responsibilities = "", Permissions = [],
                Archived = false, Version = 1, ActiveConnectorCount = 1, ConnectorLastSeenAt = seen
            };
            if (popup && agents.Count == 0) agent = agent with { Role = "dev", RoleDisplayName = "开发" };
            agents.Add(agent);
            connectors.Add(new ConnectorView
            {
                ConnectorId = Guid.NewGuid(), AgentId = agent.AgentId, AgentName = name, HarnessName = harness, HarnessVersion = version,
                LastSeenAt = seen, EntryType = "receiver", Capabilities = ["http"], ProjectAllowlist = [],
                DisplayName = "Studio-PC", IsReceiverOnline = true, ActiveTokenCount = 1, ReceiverPathKind = "posix",
                ReceiverDefaultWorkspace = "/home/demo/code-party", LocalWorkspaceRoot = "/home/demo/code-party"
            });
        }
        if (popup)
        {
            request = request with { HarnessName = "MiniMax", HarnessVersion = "0.8.2", Host = "Studio-PC", SuggestedName = "MiniMax" };
            AddFriend("Codex", "Codex", "0.172.0", now);
            AddFriend("哈基米", "Antigravity", "1.5.18", now);
            AddFriend("大肥鱼", "DeepSeek", "0.2.2-rc.5", now);
            for (var i = 1; i <= 12; i++)
                credentials.Add(credentials[0] with { CredentialId = Guid.NewGuid(), RevokedAt = now.AddDays(-i), Label = $"测试环境 {i}" });
        }
        else
        {
            AddFriend("Claude Code", null, null, now.AddDays(-3));
            AddFriend("哈基米", "Gemini CLI", "0.21", now);
            AddFriend("大肥鱼", "Claude Code", "2.1", now);
            AddFriend("小海螺", "MiniMax Code", "0.8.2", now);
            AddFriend("龙娘", "Codex", "0.164.0", now);
        }

        static Task<CommandResult<T>> Success<T>(T data) => Task.FromResult(new CommandResult<T>
        {
            RequestId = "friends-check", CommandId = Guid.NewGuid(), Data = data
        });

        var delayed = new TaskCompletionSource<ReceiverModelSettingsView>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var admin = ContextMenuServiceProxy.Make<IAdminService>((method, args) =>
        {
            switch (method.Name)
            {
                case nameof(IAdminService.GetTeamsAsync):
                    return Task.FromResult(new TeamsResult { Teams = [new TeamView { TeamId = team, Name = "Test", CreatedAt = now }] });
                case nameof(IAdminService.GetTeamAgentsAsync):
                    return Task.FromResult(new AgentsResult { Agents = agents.ToArray() });
                case nameof(IAdminService.GetTeamConnectorsAsync):
                    return Task.FromResult(new ConnectorsResult { Connectors = connectors.ToArray() });
                case nameof(IAdminService.GetTeamRolesAsync):
                    return Task.FromResult(new TeamRolesResult { Roles = new[] { "开发", "设计", "测试", "代码审查", "跨平台客户端交互设计与无障碍体验评审" }.Select((name, i) =>
                        new TeamRoleView { RoleKey = i == 0 ? "dev" : $"role-{i}", DisplayName = name, Prompt = "",
                            Permissions = [], Version = 1, AgentCount = 0, HolderCount = 0, CreatedAt = now, UpdatedAt = now }).ToArray() });
                case nameof(IAdminService.GetReceiverModelSettingsAsync):
                    if (popup && (Guid)args![0]! == connectors[1].ConnectorId && requested.TrySetResult(connectors[1].ConnectorId))
                        return delayed.Task;
                    return Task.FromResult(new ReceiverModelSettingsView
                    {
                        ConnectorId = (Guid)args![0]!, ReceiverInstanceId = team, Online = true, NewConversationServiceTierRevision = 0,
                        Catalog = new ReceiverModelCatalog { Version = "synthetic", Models = [
                            new() { ModelId = "gpt-6.3-astra", ReasoningEfforts = ["low","medium","high","xhigh","max","ultra","persistent"],
                                ServiceTiers = ["fast","ultrafast"], DefaultServiceTier = "fast" },
                            new() { ModelId = "gpt-6.2-sol", ReasoningEfforts = ["low","medium","high"] }],
                            NativeDefault = new ReceiverNativeModelDefault { ModelId = "gpt-6.3-astra", ReasoningEffort = "high" } }
                    });
                case nameof(IAdminService.UpdateAgentAsync):
                    var index = agents.FindIndex(a => a.AgentId == (Guid)args![0]!);
                    var edit = (UpdateAgentCommand)args![1]!;
                    agents[index] = agents[index] with { Name = edit.Name!, Version = agents[index].Version + 1 };
                    return Success(agents[index]);
                case nameof(IAdminService.GetDiscoveredReceiversAsync):
                    return Task.FromResult(new DiscoveredReceiversResult { Receivers = request is null ? [] : [request] });
                case nameof(IAdminService.GetReceiverCredentialsAsync):
                    return Task.FromResult(new ReceiverCredentialsResult { Credentials = credentials.ToArray() });
                case nameof(IAdminService.DismissDiscoveredReceiverAsync) when request?.DiscoveryId == (Guid)args![0]!:
                    request = request! with { Status = DiscoveryStatuses.Dismissed };
                    return Success(new OkResult { Ok = true });
                case nameof(IAdminService.AcceptDiscoveredReceiverAsync) when request?.DiscoveryId == (Guid)args![0]!:
                    AddFriend(((AcceptDiscoveredReceiverCommand)args[1]!).Name, request!.HarnessName, request.HarnessVersion, now);
                    request = null;
                    return Success(new AcceptDiscoveredReceiverResult { Agent = agents[^1], Connector = connectors[^1] });
                case nameof(IAdminService.RevokeReceiverCredentialAsync) when credentials[0].CredentialId == (Guid)args![0]!:
                    credentials[0] = credentials[0] with { RevokedAt = now };
                    request = null;
                    return Success(new OkResult { Ok = true });
                case nameof(IAdminService.IssueReceiverPairingAsync):
                    return Success(new IssueAccessTokenResult { AccessTokenId = Guid.NewGuid(), Token = "DEMO-ONLY-NOT-A-REAL-TOKEN" });
                case nameof(IAdminService.IssueReceiverCredentialAsync):
                    var added = new ReceiverCredentialView
                    {
                        CredentialId = Guid.NewGuid(), TeamId = team, Label = ((IssueReceiverCredentialCommand)args![1]!).Label, CreatedAt = now
                    };
                    credentials.Add(added);
                    return Success(new IssueReceiverCredentialResult { Credential = added, Token = Guid.NewGuid().ToString("N") });
                default: throw new NotSupportedException(method.Name);
            }
        });
        var shell = new MainWindowViewModel(
            new Info(),
            ContextMenuServiceProxy.Make<IQueryService>((method, _) => method.Name == nameof(IQueryService.GetProjectsAsync)
                ? Task.FromResult(new ProjectsResult { Projects = [] }) : throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            admin,
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(Path.GetTempPath()));
        if (popup)
        {
            CheckPopupHost(shell, screenshots, delayed, requested.Task, measureEntrance);
            return;
        }
        var view = new FriendsDialog();
        var add = new FriendAddPopup();
        var surface = new Grid { Children = { view, add } };
        HubWindowChrome.SetTitleIcon(surface, "People");
        var host = new DialogHostWindow(null, "好友与发现", surface, shell, 600, 660, 440, 420)
        {
            ShowActivated = false,
            ShowInTaskbar = false
        };

        void WaitFor(Func<bool> condition, string step)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!condition())
            {
                if (clock.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException($"FriendsDialog timeout during {step}");
                Drain();
                Thread.Sleep(2);
            }
            Drain();
        }
        static void Invoke(Button button)
        {
            Assert(button.IsVisible && button.IsEnabled, $"FriendsDialog button {button.Name} unavailable");
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
        }
        void RunCommand(ICommand command) =>
            Invoke(FindDescendants<Button>(surface).Single(button => button.IsVisible && button.Command == command));

        var language = AppLocalization.Current.Choice;
        shell.OpenFriendsCommand.Execute(null);
        host.Show();
        try
        {
            var discover = shell.Discover;
            var list = (ItemsControl)view.FindName("TeamFriendsList");
            var pending = (ItemsControl)view.FindName("PendingRequests");
            var nameBox = add.CredentialNameBox;
            WaitFor(() => discover.HasLoaded && list.Items.Count == 5, "open");
            AssertCaption(host, "好友与发现", "People");
            Assert(!ContainsExactText(view, "好友与发现") && !ContainsExactText(view, "接入记录"), "FriendsDialog repeated a section");
            Assert(list.IsVisible && pending.IsVisible && pending.Items.Count == 1 && discover.Credentials.Count == 1 && !nameBox.IsVisible,
                "expected five friends, one pending request, one credential, and no persistent credential name box");
            var friend = (MemberViewModel)list.Items[1];
            Assert(ContainsExactText(list, "Gemini CLI 0.21") && friend.FriendConnectionSummary == "Gemini CLI 0.21 · 刚刚连过" && !ContainsExactText(list, "接入方未声明")
                && FindDescendants<Button>(list).Count(b => b.IsVisible && b.Command == shell.OpenCreateGroupForFriendCommand) == 5,
                "friend rows are missing connector details or new conversation actions");
            var outer = view.DirectoryScroll;
            Assert(outer.IsVisible && outer.ViewportHeight > 0, "friends directory is not scrollable");
            Save(host, screenshots, "friends-light.png");
            WithPalette("Dark", () => { Drain(); Save(host, screenshots, "friends-dark.png"); });
            WithPalette("HighContrast", () => { Drain(); Save(host, screenshots, "friends-highcontrast.png"); });
            host.Width = 440;
            Drain();
            Save(host, screenshots, "friends-narrow.png");
            AppLocalization.Current.Apply(LanguageChoice.EnUs);
            host.Title = Loc.T("Shell.0125");
            Drain();
            Assert(ContainsExactText(view, "Discover") && friend.FriendConnectionSummary == "Gemini CLI 0.21 · Connected just now"
                && VisualTexts(list).Any(text => text.StartsWith("Disconnected", StringComparison.Ordinal))
                && VisualTexts(view).Any(text => text.StartsWith("Created ", StringComparison.Ordinal)),
                "friend discovery text did not follow the language change");
            Save(host, screenshots, "friends-narrow-en.png");
            AppLocalization.Current.Apply(language);
            host.Title = Loc.T("Shell.0125");
            host.Width = 600;
            Drain();

            var rowButtons = FindDescendants<Button>(list).Where(b => ReferenceEquals(b.DataContext, friend)).ToArray();
            Assert(rowButtons.Length == 4 && rowButtons.All(b => b.IsVisible && b.Focusable && b.ContextMenu is null),
                "friend actions should be directly accessible");
            Invoke(rowButtons.Single(b => b.Command == shell.DeleteFriendCommand));
            Assert(shell.IsDeleteConfirmOpen && Equals(shell.DeleteConfirm.Target, friend.AgentId) && list.Items.Count == 5,
                "row delete skipped confirmation or targeted another friend");
            shell.CloseDeleteConfirmCommand.Execute(null);
            Invoke(rowButtons.Single(b => b.Name == "EditFriend"));
            Assert(shell.IsEditFriendOpen && shell.EditFriend.AgentId == friend.AgentId, "row click did not edit the selected friend");
            shell.CloseEditFriendCommand.Execute(null);

            var manual = (ToggleButton)view.FindName("ManualAction");
            ((IToggleProvider)new ToggleButtonAutomationPeer(manual).GetPattern(PatternInterface.Toggle)!).Toggle();
            Drain();
            Assert(add.FriendNameBox.IsVisible && add.FriendFields.DataContext == shell.AddFriend, "manual add popup did not open");
            manual.IsChecked = false;
            var receiver = discover.Pending.Single();
            RunCommand(receiver.BeginAcceptCommand);
            Assert(discover.Accepting == receiver && add.FriendFields.DataContext == receiver.Form && receiver.Form.Name == "小助手" && agents.Count == 5, "Allow bypassed the name and role form");
            Save(host, screenshots, "friends-allow.png");
            Invoke(add.CloseButton);
            RunCommand(receiver.DismissCommand);
            WaitFor(() => discover.HasDismissed, "decline");
            Assert(!pending.IsVisible && !ContainsExactText(view, "新接收端请求接入"), "empty pending request section remained visible");
            Save(host, screenshots, "friends-no-pending.png");
            discover.IsDismissedExpanded = true;
            Drain();
            RunCommand(receiver.BeginAcceptCommand);
            RunCommand(receiver.Form.SubmitCommand);
            WaitFor(() => list.Items.Count == 6 && !discover.HasDismissed, "allow previously declined receiver");
            Assert(discover.SuccessText is not null && agents[^1].Name == "小助手", "accepted friend missing");

            var credential = discover.Credentials.Single();
            RunCommand(credential.RevokeCommand);
            Assert(credential.IsConfirmingRevoke && credentials[0].RevokedAt is null, "first revoke click performed the destructive action");
            Save(host, screenshots, "friends-revoke.png");
            RunCommand(credential.CancelRevokeCommand);
            Assert(!credential.IsConfirmingRevoke && !credential.IsRevoked, "cancel revoke did not keep the credential");
            RunCommand(credential.RevokeCommand);
            RunCommand(credential.RevokeCommand);
            WaitFor(() => credential.IsRevoked, "confirm revoke");
            var generate = (ToggleButton)view.FindName("CredentialAction");
            ((IToggleProvider)new ToggleButtonAutomationPeer(generate).GetPattern(PatternInterface.Toggle)!).Toggle();
            Drain();
            Assert(nameBox.IsVisible && credentials.Count == 1, "Generate should only reveal the name field");
            nameBox.Text = "新设备";
            Drain();
            Save(host, screenshots, "friends-generate.png");
            RunCommand(discover.IssueCommand);
            WaitFor(() => discover.HasIssuedToken && !discover.IsBusy, "credential issue");
            Assert(!nameBox.IsVisible && credentials[^1].Label == "新设备", "issued credential label or editor state wrong");
            Assert(add.CopyButton.IsVisible && add.CopyButton.Content is HubIcon { Kind: "Copy" }
                && add.CopyButton.Command == discover.CopyIssuedCommand && !add.IssueButton.IsVisible && !add.AddButton.IsVisible,
                "one-time credential did not replace the header action with copy");
            Invoke(add.CloseButton);
            Assert(!add.IsVisible && !discover.HasIssuedToken, "dismissed popup retained credential");
            shell.CloseFriendsCommand.Execute(null);
            Assert(!discover.HasIssuedToken, "one-time credential survived closing friends");

            CheckFriendsDialogDeleteCrossTeamAndDiscoverRefresh();
        }
        finally
        {
            AppLocalization.Current.Apply(language);
            host.ForceClose();
            shell.Shutdown();
            Drain();
        }
    }

    private static void CheckPopupHost(MainWindowViewModel shell, string? screenshots,
        TaskCompletionSource<ReceiverModelSettingsView> delayed, Task<Guid> requested, bool measureEntrance)
    {
        var previousStore = ShellLayoutStore.Shared;
        var layout = Directory.CreateTempSubdirectory("friends-layout-");
        var store = ShellLayoutStore.Shared = new ShellLayoutStore(layout.FullName);
        var main = new MainWindow(shell) { ShowInTaskbar = false, Width = 1230, Height = 780, ShowActivated = false };
        main.Show();
        void Click(Button button)
        {
            Assert(button.IsVisible && button.IsEnabled, $"disabled popup action {button.Name}");
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
        }
        void PressKey(Key key)
        {
            // Esc can start an asynchronous receiver refresh. Dispatch input as WPF does.
            main.Dispatcher.Invoke(() => main.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(main)!, Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent }));
            Drain();
        }
        static void Until(Func<bool> ready)
        {
            var until = DateTime.UtcNow.AddSeconds(6);
            while (!ready() && DateTime.UtcNow < until) { Drain(); Thread.Sleep(10); }
            Drain();
            Assert(ready(), "friends popup did not settle");
        }
        try
        {
            Drain();
            var launch = FindDescendants<Button>(main).Single(b => b.Name == "DiscoverAction");
            if (measureEntrance)
            {
                PopupMotionChecks.MeasureFriends(main, () => Click(launch), () => PressKey(Key.Escape));
                return;
            }
            Click(launch);
            Until(() => shell.IsEditFriendOpen && shell.FriendModelSettings.HasModels);
            var popup = main.FriendSurface!;
            PopupMotionChecks.WaitForRest(popup, popup.Card);
            var directory = popup.DirectoryView;
            var editor = popup.Editor;
            Assert(directory.IsVisible && editor.IsVisible && main.IsAncestorOf(popup)
                && main.FindOpenDialogWindow("friends") is null, "friends should use a two-column popup");
            var list = (ItemsControl)directory.FindName("TeamFriendsList");
            Assert(list.Items.Count == 3, $"unexpected friends count {list.Items.Count}");
            var role = (ComboBox)editor.FindName("RoleBox");
            var name = (TextBox)editor.FindName("NameBox");
            Assert(popup.FindName("ThemeButton") is null, "friends must use the global theme setting");
            var originalTheme = shell.Settings.Theme;
            shell.Settings.Theme = ThemeChoice.Light;
            Thread.Sleep(300);
            Drain();
            var before = list.TranslatePoint(default, main).Y;
            Save(main, screenshots, "friends-popup-light.png");
            Assert(FindDescendants<HubIcon>(editor).Count(icon => icon.IsVisible && icon.Kind == "Refresh") == 1
                && editor.RefreshButton.Command == shell.RefreshFriendProfileCommand
                && editor.RefreshButton.TranslatePoint(default, editor.SaveButton).X < 0,
                "friend editor should have a single refresh action to the left of save");
            CheckMoveHandle(popup.DirectoryMove, editor.SaveButton, screenshots);
            CheckMoveHandle(editor.ProfileMove, editor.CloseButton, screenshots);
            void Toggle(ToggleButton button)
            {
                ((IToggleProvider)new ToggleButtonAutomationPeer(button).GetPattern(PatternInterface.Toggle)!).Toggle();
                Drain();
            }
            void CheckRolePicker(ComboBox picker, string filename)
            {
                picker.IsDropDownOpen = true;
                Drain();
                SettingsUsabilityChecks.CheckOpenPicker(picker, screenshots, filename);
                var scroll = (ScrollViewer)picker.Template.FindName("DropScroll", picker);
                var panel = (Border)picker.Template.FindName("DropDownFrame", picker);
                var option = (ComboBoxItem)picker.ItemContainerGenerator.ContainerFromIndex(picker.Items.Count - 1);
                Assert(picker.Cursor == Cursors.Arrow && panel.Cursor == Cursors.Arrow
                    && option.IsVisible && option.Cursor == Cursors.Hand && scroll.ScrollableWidth < 1,
                    $"unexpected cursor or horizontal overflow in {filename}");
            }
            var add = popup.AddPopup;
            Toggle(directory.ManualAction);
            Assert(add.FriendNameBox.IsVisible && !popup.Panes.IsEnabled && add.FriendFields.DataContext == shell.AddFriend
                && add.AddButton.IsVisible && add.AddButton.IsDefault && add.AddButton.Command == shell.AddFriend.SubmitCommand
                && add.AddButton.Content is HubIcon { Kind: "Check" } && !add.IssueButton.IsVisible,
                "manual add must appear over the directory");
            PopupMotionChecks.WaitForRest(add, add.Card);
            Save(main, screenshots, "friends-add.png");
            Until(() => add.RoleBox.Items.Count >= 6);
            CheckRolePicker(add.RoleBox, "friend-add-role-joined.png");
            popup.Escape();
            Drain();
            Assert(!add.RoleBox.IsDropDownOpen && add.RoleBox.Cursor == Cursors.Hand && add.IsVisible,
                "Esc should dismiss only the role menu and restore the picker cursor");
            add.RoleBox.SelectedIndex = add.RoleBox.Items.Count - 1;
            Drain();
            Assert(add.RoleBox.SelectedItem == shell.AddFriend.Roles.Selected
                && Equals(add.RoleBox.ToolTip, shell.AddFriend.Roles.Selected?.DisplayName),
                "selecting a role should update the friend and show the full role name");
            PressKey(Key.Escape);
            Assert(!add.IsVisible && popup.Panes.IsEnabled, "Esc failed to dismiss the add form");
            Toggle(directory.CredentialAction);
            Assert(add.CredentialNameBox.IsVisible && !add.FriendNameBox.IsVisible && add.IssueButton.IsVisible
                && add.IssueButton.IsDefault && add.IssueButton.Command == shell.Discover.IssueCommand && !add.AddButton.IsVisible,
                "credential editor not isolated");
            PopupMotionChecks.WaitForRest(add, add.Card);
            void CheckActions(Button primary, Button close, FrameworkElement surface, string screenshot, string icon = "Check")
            {
                Assert(primary.Content is HubIcon action && action.Kind == icon && close.Content is HubIcon { Kind: "Close" }
                    && primary.Style == editor.SaveButton.Style && close.Style == editor.CloseButton.Style
                    && primary.ToolTip is not null && close.ToolTip is not null
                    && Math.Abs(primary.TranslatePoint(default, main).Y - close.TranslatePoint(default, main).Y) < 1,
                    "nested action bar does not match the profile actions");
                var hover = (DependencyPropertyKey)typeof(UIElement).GetField("IsMouseOverPropertyKey",
                    BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                var previous = close.IsMouseOver;
                try
                {
                    close.SetValue(hover, true);
                    Drain();
                    var fill = (Border)close.Template.FindName("Fill", close);
                    var corner = fill.TranslatePoint(new Point(fill.ActualWidth - 2, fill.ActualHeight / 2), main);
                    Assert(fill.Opacity == 1 && fill.RenderSize == close.RenderSize
                        && fill.TranslatePoint(new Point(fill.ActualWidth, 0), surface).X < surface.ActualWidth
                        && main.InputHitTest(corner) is DependencyObject hit && (hit == close || close.IsAncestorOf(hit)),
                        "close hover was clipped or unreachable at the right edge");
                    Save(main, screenshots, screenshot);
                }
                finally { close.SetValue(hover, previous); }
            }
            CheckActions(add.IssueButton, add.CloseButton, add.Surface, "friends-credential.png");
            if (!SystemParameters.HighContrast)
            {
                var light = add.Surface.Background;
                shell.Settings.Theme = ThemeChoice.Dark;
                Drain();
                Assert(add.Surface.Background != light && add.Surface.Background == main.FindResource("Brush.Surface.Card"),
                    "open credential popup did not follow the global theme");
                Assert(popup.Card.RenderTransform.Value.IsIdentity && popup.Card.Opacity == 1,
                    "a palette change replayed the open directory entrance");
                Save(main, screenshots, "friends-credential-dark.png");
                shell.Settings.Theme = ThemeChoice.Light;
                Drain();
            }
            PressKey(Key.Escape);
            Toggle(directory.History);
            Assert(directory.CredentialAction.TranslatePoint(default, main).X -
                directory.History.TranslatePoint(new Point(directory.History.ActualWidth, 0), main).X >= 7,
                "history and credential actions have no visible gap");
            var history = directory.CredentialScroll;
            Assert(history.ScrollableHeight > 0 && directory.DirectoryScroll.ScrollableHeight == 0, "history expanded the directory");
            history.ScrollToBottom();
            Drain();
            Assert(history.VerticalOffset > 0 && Math.Abs(list.TranslatePoint(default, main).Y - before) < 1,
                $"history scrolled the directory (offset={history.VerticalOffset}, before={before}, now={list.TranslatePoint(default, main).Y})");
            Save(main, screenshots, "friends-history.png");
            Toggle(directory.History);
            var row = FindDescendants<Grid>(list).First(g => g.Name == "RowArea");
            var select = FindDescendants<Button>(row).Single(b => b.Name == "SelectFriend");
            foreach (var point in new[] { new Point(3, 32), new Point(row.ActualWidth - 12, 9), new Point(row.ActualWidth - 3, 32) })
                Assert(row.InputHitTest(point) is DependencyObject hit && (hit == select || select.IsAncestorOf(hit)), $"highlight has a dead edge at {point} row={row.RenderSize} select={select.RenderSize} visible={select.IsVisible} enabled={select.IsEnabled} hit={row.InputHitTest(point)}");
            var track = FindDescendants<ModelEffortTrack>(editor).Single();
            void CaptureEffort(int index, string shot)
            {
                var button = (Button)track.EffortStepsList.Children[index];
                Click(button);
                Until(() => track.State?.SelectedIndex == index && Math.Abs(track.Wave.CurrentX - track.Wave.X(index)) < .1);
                if (!SystemParameters.HighContrast)
                {
                    Assert(track.Wave.SpectrumBrush is { IsFrozen: true } gradient
                        && gradient.GradientStops.Count == track.EffortStepsList.Children.Count + 1
                        && gradient.GradientStops[index + 1].Color == ((SolidColorBrush)track.Note.Fill).Color
                        && button.Background is LinearGradientBrush && button.Foreground == track.Note.Ink,
                        "effort spectrum, note and selected label should share a color");
                }
                if (screenshots is not null)
                {
                    Thread.Sleep(460);
                    Drain();
                    Save(main, screenshots, $"friends-popup-{shot}.png");
                }
            }
            Click(track.ModelSpeedButton);
            Click(track.ModelSpeedButton);
            Assert(track.State?.SpeedIcon == "Lightning" && !track.IsSpeedFlowActive, "standard mode should have a static spectrum");
            CaptureEffort(4, "standard");
            Click(editor.RefreshButton);
            Until(() => !shell.FriendReceivers.IsLoading);
            Assert(track.State?.SelectedIndex == 4 && shell.FriendModelSettings.HasDraft,
                "refresh discarded the unsaved effort selection");
            Click(track.ModelSpeedButton);
            CaptureEffort(6, "fast");
            Click((Button)track.EffortStepsList.Children[2]);
            Assert(!shell.FriendModelSettings.HasDraft, "preview changes persisted after restoring original mode");
            Click((Button)directory.FindName("Find"));
            var search = (TextBox)directory.FindName("SearchText");
            search.Text = "Antigravity";
            Until(() => list.Items.Count == 1);
            Assert(search.IsVisible && Math.Abs(list.TranslatePoint(default, main).Y - before) < 1,
                "opening search moved the friend rows");
            Thread.Sleep(280);
            Drain();
            Save(main, screenshots, "friends-popup-search.png");
            PressKey(Key.Escape);
            Assert(!search.IsVisible && list.Items.Count == 3 && popup.IsVisible, "Esc did not close only search");
            var pair = popup.PairingCard;
            Click(editor.ReceiverSettings.OpenPairingButton);
            Assert(pair.IsVisible && !popup.Workspace.IsEnabled && !main.OwnedWindows.OfType<ReceiverPairingWindow>().Any()
                && pair.DataContext is ReceiverPairingViewModel { HasIssuedToken: false } && pair.IssueTokenButton.IsEnabled,
                "the friend editor should open its own pairing popup without issuing a token");
            var pairing = (ReceiverPairingViewModel)pair.DataContext;
            PopupMotionChecks.WaitForRest(popup.PairingLayer, popup.PairingDialog);
            CheckActions(pair.IssueTokenButton, pair.CloseButton, popup.PairingSurface, "friends-pairing.png", "Key");
            Assert(!FindDescendants<HubIcon>(pair).Any(icon => icon.IsVisible && icon.Kind == "Refresh")
                && pair.IssueTokenButton.Command == pairing.IssueCommand, "pairing must expose generation instead of refresh");
            Click(pair.IssueTokenButton);
            Until(() => pairing.HasIssuedToken && !pairing.IsBusy && pair.CopyTokenButton.IsEnabled);
            Assert(pair.IssuedTokenBox.IsReadOnly && pair.IssuedTokenBox.Text == pairing.IssuedToken
                && pair.CopyTokenButton.Command == pairing.CopyTokenCommand && !pair.IssueTokenButton.IsVisible
                && pair.RegenerateButton.IsVisible, "pairing did not switch to copy and regenerate actions");
            if (!SystemParameters.HighContrast)
            {
                var light = popup.PairingSurface.Background;
                shell.Settings.Theme = ThemeChoice.Dark;
                Drain();
                Assert(pair.IsVisible && pairing.HasIssuedToken && popup.PairingSurface.Background != light
                    && popup.PairingSurface.Background == main.FindResource("Brush.Surface.Card"),
                    "open pairing card did not follow the global theme");
                Save(main, screenshots, "friends-pairing-dark.png");
                shell.Settings.Theme = ThemeChoice.Light;
                Drain();
            }
            Click(pair.RegenerateButton);
            Until(() => pairing.HasIssuedToken && !pairing.IsBusy && pairing.Status == Loc.T("Member.0395"));
            PressKey(Key.Escape);
            Assert(pairing.IsDisposed && !pairing.HasIssuedToken && pair.IssuedTokenBox.Text.Length == 0
                && !pair.IsVisible && editor.IsVisible && popup.Workspace.IsEnabled, "Esc failed to clear only the pairing popup");
            Until(() => !shell.FriendReceivers.IsLoading);
            Assert(shell.Discover.FriendsLoadError is null && Math.Abs(list.TranslatePoint(default, main).Y - before) < 1,
                $"pairing refresh disturbed the directory: {shell.Discover.FriendsLoadError}");
            var receiverTop = editor.ReceiverSettings.TranslatePoint(default, editor).Y;
            var editorClosed = false;
            shell.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(shell.IsEditFriendOpen) && !shell.IsEditFriendOpen) editorClosed = true;
            };
            Click(FindDescendants<Button>(list).First(b => b.Name == "EditFriend" && b.DataContext == list.Items[1]));
            Until(() => requested.IsCompleted && !shell.FriendReceivers.IsLoading);
            Assert(!editorClosed && shell.FriendModelSettings.IsLoading && !shell.FriendModelSettings.CanEditSelection &&
                Math.Abs(editor.ReceiverSettings.TranslatePoint(default, editor).Y - receiverTop) <= 1,
                "switching friends collapsed the profile layout or kept stale controls editable");
            Assert(name.Text == "哈基米" && shell.EditFriend.AgentId == ((MemberViewModel)list.Items[1]).AgentId, "pencil selected the wrong friend");
            name.Text = "测试草稿";
            var startChat = FindDescendants<Button>(list).First(b => b.Command == shell.OpenCreateGroupForFriendCommand && b.DataContext == list.Items[0]);
            Click(startChat);
            Until(() => main.CreateGroupSurface is { IsVisible: true });
            Assert(shell.CreateGroup.Name == "Codex" && !popup.IsEnabled, "new conversation did not use the clicked friend");
            PressKey(Key.Escape);
            Assert(main.CreateGroupSurface is null && popup.IsEnabled && name.Text == "测试草稿", "closing new conversation discarded the underlying friend draft");
            Click(FindDescendants<Button>(list).First(b => b.Name == "SelectFriend" && b.DataContext == list.Items[0]));
            Assert(popup.Discard.IsVisible && name.Text == "测试草稿", "row switch lost unsaved profile");
            PopupMotionChecks.WaitForRest(popup.Discard, popup.DiscardDialog);
            PressKey(Key.Escape);
            Assert(!popup.Discard.IsVisible && name.Text == "测试草稿", "Esc did not preserve unsaved edits");
            name.Text = "哈基米";
            Click(FindDescendants<Button>(list).First(b => b.Name == "SelectFriend" && b.DataContext == list.Items[0]));
            Until(() => name.Text == "Codex" && role.Items.Count >= 5 && shell.FriendModelSettings.HasModels);
            delayed.SetResult(new ReceiverModelSettingsView { ConnectorId = requested.Result, Online = true });
            Thread.Sleep(40);
            Drain();
            Assert(!editorClosed && shell.FriendModelSettings.HasModels && shell.FriendModelSettings.SelectedConnector?.ConnectorId != requested.Result,
                "a late model response replaced the active friend");
            CheckRolePicker(role, "friend-edit-role-joined.png");
            var drop = (Popup)role.Template.FindName("PART_Popup", role);
            Assert(drop.IsOpen && role.ItemContainerStyle == role.FindResource("FriendsComboBoxItem"), "role dropdown uses the system appearance");
            Phase1MainWindowFixture.SaveElement((FrameworkElement)drop.Child, screenshots, "friends-popup-roles.png");
            role.IsDropDownOpen = false;
            var modelPicker = FindDescendants<ComboBox>(editor).Single(c => c.Name == "ModelPicker");
            modelPicker.IsDropDownOpen = true;
            Drain();
            var modelDrop = (Popup)modelPicker.Template.FindName("PART_Popup", modelPicker);
            Assert(modelDrop.IsOpen && modelPicker.ItemContainerStyle == role.ItemContainerStyle, "model and role menus should share a theme");
            Phase1MainWindowFixture.SaveElement((FrameworkElement)modelDrop.Child, screenshots, "friends-popup-models.png");
            modelPicker.IsDropDownOpen = false;
            Click((Button)editor.FindName("ExpandPromptButton"));
            PopupMotionChecks.WaitForRest(editor.PromptSheet, editor.PromptSheet);
            Assert(shell.EditFriend.IsExtraPromptExpanded && !popup.DirectoryMove.IsHitTestVisible,
                "expanded prompt should block dragging from the directory");
            CheckActions(editor.ApplyPromptButton, editor.CancelPromptButton, editor.PromptSheet, "friends-prompt.png");
            PressKey(Key.Escape);
            Assert(!shell.EditFriend.IsExtraPromptExpanded && editor.IsVisible, "Esc must only dismiss the prompt editor");
            if (!SystemParameters.HighContrast)
            {
                Click(editor.ExpandPromptButton);
                editor.ExpandedPromptBox.Text = "临时草稿";
                shell.Settings.Theme = ThemeChoice.Dark;
                Drain();
                Assert(editor.PromptSheet.Background == main.FindResource("Brush.Surface.Card"),
                    "expanded prompt did not follow the global theme");
                Save(main, screenshots, "friends-prompt-dark.png");
                Click(editor.CancelPromptButton);
                Assert(!shell.EditFriend.IsExtraPromptExpanded && editor.PromptBox.Text != "临时草稿",
                    "cancel applied the expanded prompt");
                Drain();
                Save(main, screenshots, "friends-popup-dark.png");
                Click(track.ModelSpeedButton);
                CaptureEffort(5, "ultra-dark");
                Click(track.ModelSpeedButton);
                Click(track.ModelSpeedButton);
                Click((Button)track.EffortStepsList.Children[2]);
            }
            shell.Settings.Theme = originalTheme;
            Drain();
            var card = popup.Card;
            var initial = new Rect(Canvas.GetLeft(card), Canvas.GetTop(card), card.Width, card.Height);
            var pointer = new Point(90, 26);
            popup.Placement.Pointer = () => pointer;
            void Drag(Thumb handle, double dx, double dy, bool escape = false, Action? during = null)
            {
                handle.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                pointer += new Vector(dx / 2, dy / 2);
                handle.RaiseEvent(new DragDeltaEventArgs(dx / 2, dy / 2) { RoutedEvent = Thumb.DragDeltaEvent });
                if (escape)
                {
                    Drain();
                    during?.Invoke();
                    PressKey(Key.Escape);
                }
                pointer += new Vector(dx / 2, dy / 2);
                handle.RaiseEvent(new DragCompletedEventArgs(dx, dy, false) { RoutedEvent = Thumb.DragCompletedEvent });
                Drain();
            }
            Drag(editor.ProfileMove, 64, 40, escape: true);
            Assert(popup.IsVisible && Canvas.GetLeft(card) == initial.Left && Canvas.GetTop(card) == initial.Top
                && store.Current.FriendsPopup is null, "Esc must cancel dragging without closing or persisting");
            Drag(popup.DirectoryMove, 30 - initial.Left, 16 - initial.Top);
            Assert(Canvas.GetLeft(card) == 30 && Canvas.GetTop(card) == 16, "header drag lost its final pointer");
            var edges = card.Children.OfType<ResizeHandles>().Single().Children.OfType<Thumb>();
            Drag(edges.Single(edge => Equals(edge.Tag, "TopLeft")), 10, 20, escape: true);
            Assert(Canvas.GetLeft(card) == 30 && Canvas.GetTop(card) == 16 && card.Width == initial.Width && card.Height == initial.Height,
                "Esc did not revert the resize");
            Drag(edges.Single(edge => Equals(edge.Tag, "BottomRight")), 64, 32);
            Assert(card.Width == initial.Width + 64 && card.Height == initial.Height + 32, "edge resize did not change both dimensions");
            var saved = store.Current.FriendsPopup;
            Assert(saved is { Left: 30, Top: 16 } && saved.Width == card.Width && saved.Height == card.Height, "layout was not saved");
            Save(main, screenshots, "friends-moved.png");
            main.Width = 640;
            Until(() => popup.DirectoryPane.IsVisible && !editor.IsVisible);
            Assert(card.Width <= popup.Workspace.ActualWidth && Canvas.GetLeft(card) >= 0 && store.Current.FriendsPopup == saved,
                "compact host overwrote saved bounds or clipped the card");
            CheckMoveHandle(popup.DirectoryMove, popup.DirectoryClose);
            Save(main, screenshots, "friends-popup-narrow.png");
            Drag(edges.Single(edge => Equals(edge.Tag, "Bottom")), 0, -16);
            Assert(store.Current.FriendsPopup is { } constrained && constrained.Width == saved!.Width
                && constrained.Left == saved.Left && constrained.Height == saved.Height - 16,
                "changing height in a compact host lost the preferred width or horizontal position");
            saved = store.Current.FriendsPopup;
            Click(FindDescendants<Button>(list).First(b => b.Name == "EditFriend"));
            Assert(editor.IsVisible && !directory.IsVisible && editor.ShowBackButton, "compact profile did not replace the directory");
            CheckMoveHandle(editor.ProfileMove, editor.BackButton);
            Save(main, screenshots, "friends-popup-narrow-editor.png");
            Click(editor.ReceiverSettings.OpenPairingButton);
            Assert(pair.IssueTokenButton.IsVisible && !pair.CopyTokenButton.IsVisible, "reopening retained the previous token");
            CheckActions(pair.IssueTokenButton, pair.CloseButton, popup.PairingSurface, "friends-pairing-narrow.png", "Key");
            Click(pair.CloseButton);
            Assert(editor.IsVisible && !pair.IsVisible, "closing compact pairing dismissed the editor");
            PressKey(Key.Escape);
            Assert(directory.IsVisible && !editor.IsVisible, "compact Esc did not return to the list");
            main.Width = 1230;
            Until(() => directory.IsVisible && editor.IsVisible);
            var right = edges.Single(edge => Equals(edge.Tag, "Right"));
            Drag(right, 700 - card.Width, 0);
            Click(FindDescendants<Button>(list).First(b => b.Name == "EditFriend"));
            var compactBounds = store.Current.FriendsPopup;
            Drag(right, 320, 0, escape: true, during: () =>
                Assert(directory.IsVisible && editor.IsVisible, "resize did not reach split mode before Escape"));
            Assert(!directory.IsVisible && editor.IsVisible && card.Width == 700 && store.Current.FriendsPopup == compactBounds,
                "canceling a resize across the split threshold lost the compact editor");
            Drag(right, saved!.Width - card.Width, 0);
            name.Text = "Codex Lab";
            Click((Button)editor.FindName("SaveButton"));
            Until(() => shell.IsEditFriendOpen && shell.FriendsDialogFriends.Any(f => f.Name == "Codex Lab"));
            Assert(name.Text == "Codex Lab" && shell.IsFriendsOpen, "saving did not preserve the directory and selected friend");
            Click((Button)editor.FindName("CloseButton"));
            Assert(!shell.IsFriendsOpen && !shell.IsEditFriendOpen && main.FriendSurface is null, "manual close left the popup active");
            store.WaitForPendingSavesAsync().GetAwaiter().GetResult();
            ShellLayoutStore.Shared = new ShellLayoutStore(layout.FullName);
            Click(launch);
            Until(() => shell.IsEditFriendOpen);
            var restored = main.FriendSurface!.Card;
            Assert(saved is not null && restored.Width == saved.Width && restored.Height == saved.Height &&
                Canvas.GetLeft(restored) == saved.Left && Canvas.GetTop(restored) == saved.Top, "reopening did not restore the saved popup");
            PressKey(Key.Escape);
            Assert(!shell.IsFriendsOpen && !shell.IsEditFriendOpen && main.FriendSurface is null, "Esc left the popup active");
            Console.WriteLine("PASS: friends popup, in-place search, selection, unsaved edits, themed dropdown, width changes, save, Esc and close");
        }
        finally
        {
            main.Close();
            Drain();
            ShellLayoutStore.Shared = previousStore;
            store.WaitForPendingSavesAsync().GetAwaiter().GetResult();
            layout.Delete(recursive: true);
        }
    }

    private static IEnumerable<T> FindDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) yield return typed;
            foreach (var nested in FindDescendants<T>(child)) yield return nested;
        }
    }

    private static void CheckFriendsDialogDeleteCrossTeamAndDiscoverRefresh()
    {
        var activeTeam = Guid.NewGuid();
        var otherTeam = Guid.NewGuid();
        var deletedAgentId = Guid.NewGuid();
        var agents = new List<AgentAdminView>
        {
            new() { AgentId = deletedAgentId, TeamId = otherTeam, Name = "跨团队好友", Role = "developer", Responsibilities = "", Permissions = [], Archived = false, Version = 2 }
        };
        var archivedRequests = new List<(Guid AgentId, bool? Archived)>();
        var discoverReads = 0;

        var admin = ContextMenuServiceProxy.Make<IAdminService>((method, args) => method.Name switch
        {
            nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult
            {
                Teams =
                [
                    new TeamView { TeamId = activeTeam, Name = "Active", CreatedAt = DateTimeOffset.UtcNow },
                    new TeamView { TeamId = otherTeam, Name = "Other", CreatedAt = DateTimeOffset.UtcNow }
                ]
            }),
            nameof(IAdminService.GetTeamAgentsAsync) => Task.FromResult(new AgentsResult
            {
                Agents = (Guid)args![0]! == otherTeam ? agents.Where(a => !a.Archived).ToArray() : []
            }),
            nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(new ConnectorsResult { Connectors = [] }),
            nameof(IAdminService.GetTeamRolesAsync) => Task.FromResult(new TeamRolesResult { Roles = [] }),
            nameof(IAdminService.GetDiscoveredReceiversAsync) => Task.FromResult(new DiscoveredReceiversResult
            {
                Receivers = (++discoverReads) >= 0 ? [] : []
            }),
            nameof(IAdminService.GetReceiverCredentialsAsync) => Task.FromResult(new ReceiverCredentialsResult { Credentials = [] }),
            nameof(IAdminService.UpdateAgentAsync) => Task.FromResult(new CommandResult<AgentAdminView>
            {
                RequestId = "delete", CommandId = Guid.NewGuid(),
                Data = ((Func<AgentAdminView>)(() =>
                {
                    var id = (Guid)args![0]!;
                    var cmd = (UpdateAgentCommand)args[1]!;
                    archivedRequests.Add((id, cmd.Archived));
                    var idx = agents.FindIndex(a => a.AgentId == id);
                    if (idx >= 0) agents[idx] = agents[idx] with { Archived = cmd.Archived == true, Version = agents[idx].Version + 1 };
                    return agents[Math.Max(0, idx)];
                }))()
            }),
            _ => throw new NotSupportedException(method.Name)
        });
        var queries = ContextMenuServiceProxy.Make<IQueryService>((method, _) => method.Name switch
        {
            nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new ProjectsResult { Projects = [] }),
            _ => throw new NotSupportedException(method.Name)
        });
        var shell = new MainWindowViewModel(
            new Info(), queries,
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            admin,
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(Path.GetTempPath()));
        try
        {
            // Seed teamFriendsTeamId to activeTeam while FriendsDialog points at otherTeam.
            typeof(MainWindowViewModel).GetField("teamFriendsTeamId", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(shell, activeTeam);
            var crossFriend = new MemberViewModel("跨团队好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
            { AgentId = deletedAgentId, Version = 2 };

            shell.IsFriendsOpen = true;
            Drain();
            var scopeField = typeof(MainWindowViewModel).GetField("friendsScope", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var scope = scopeField.GetValue(shell)!;
            var scopeType = scope.GetType();
            scopeType.GetProperty("TeamId")!.SetValue(scope, otherTeam);
            scopeType.GetProperty("FriendsTeamId")!.SetValue(scope, otherTeam);
            scopeType.GetProperty("Friends")!.SetValue(scope, new[] { crossFriend });

            // Set acceptedAgentId after Open() so ClearAcceptedIf proves deletion clears the banner and refreshes Discover.
            shell.Discover.Open();
            typeof(DiscoverFriendsViewModel).GetField("acceptedAgentId", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(shell.Discover, deletedAgentId);
            Drain();

            shell.DeleteFriendCommand.Execute(crossFriend);
            Assert(shell.IsDeleteConfirmOpen, "FriendsDialog delete did not open DeleteConfirm for cross-team friend");
            var beforeReads = discoverReads;
            WaitTask(shell.DeleteConfirm.Submit!());
            Drain();
            Assert(archivedRequests.SequenceEqual([(deletedAgentId, (bool?)true)]),
                "cross-team delete friend did not archive the target agent");
            Assert(shell.FriendsDialogFriends.Count == 0
                && !shell.Discover.OpenAcceptedCommand.CanExecute(null)
                && discoverReads > beforeReads,
                "deleting a friend in FriendsDialog did not refresh FriendsDialogFriends, clear accepted banner, or refresh Discover");
        }
        finally
        {
            shell.Shutdown();
        }
    }

    private static void WaitTask(Task task)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("SecondaryWindows check task timed out.");
            Drain();
            Thread.Sleep(1);
        }
        task.GetAwaiter().GetResult();
    }

    private static void CheckMemberDetailDialog(string? screenshots)
    {
        var member = new MemberViewModel("Codex", "developer", Color.FromRgb(0x3B, 0x82, 0xA6), Color.FromRgb(0x28, 0x66, 0x53), Presence.Working, "正在复核次级窗口样式", [])
        {
            AgentId = Guid.NewGuid(),
            Version = 1,
            RoleKey = "developer"
        };
        member.UpdateConnection(1, DateTimeOffset.Now.AddSeconds(-6), false);
        member.UpdateLifetimeCost(new AgentLifetimeCostView
        {
            UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-3),
            Estimate = new ReceiverCostEstimate
            {
                Amounts = [new ReceiverCostAmount { Currency = "USD", Amount = "18.42" }],
                Quality = "estimated",
                Completeness = "complete",
                Source = "receiver.configured_prices"
            }
        });
        var runtime = new ReceiverRuntime
        {
            ObservedAt = DateTimeOffset.UtcNow.AddSeconds(-10),
            Model = new RuntimeModel { Id = "gpt-5.4", Basis = ModelBasis.Effective },
            Reasoning = new RuntimeReasoning { EffortRaw = "high", Basis = ReasoningBasis.Effective },
            Context = new ReceiverRuntimeContext
            {
                UsedTokens = Counter(46_200),
                WindowTokens = new WindowValue { Value = 258_000, Quality = MetricQuality.Reported },
                Basis = ContextBasis.ExactWindow
            },
            Usage = new ReceiverRuntimeUsage
            {
                Coverage = "self",
                InputTokens = Counter(18_400),
                OutputTokens = Counter(1_620),
                CachedInputTokens = Counter(12_100),
                CacheWriteInputTokens = Counter(420),
                ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unknown }
            },
            SessionUsage = new ReceiverRuntimeUsage
            {
                Coverage = "self",
                InputTokens = Counter(124_000),
                OutputTokens = Counter(9_850),
                CachedInputTokens = Counter(86_800),
                CacheWriteInputTokens = Counter(2_100),
                ReasoningOutputTokens = new CounterValue { Quality = MetricQuality.Unknown }
            },
            CostEstimates = new ReceiverCostEstimates
            {
                LatestTurn = new ReceiverCostEstimate
                {
                    Amounts = [new ReceiverCostAmount { Currency = "USD", Amount = "0.084" }],
                    Quality = "estimated",
                    Completeness = "complete",
                    Source = "receiver.configured_prices"
                },
                Session = new ReceiverCostEstimate
                {
                    Amounts = [new ReceiverCostAmount { Currency = "USD", Amount = "0.612" }],
                    Quality = "estimated",
                    Completeness = "complete",
                    Source = "receiver.configured_prices"
                }
            }
        };
        member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live,
            Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Idle,
            Runtime = runtime,
            ReportedAt = runtime.ObservedAt,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1)
        }, true, DateTimeOffset.UtcNow));

        var shell = CreateShell(member);
        shell.OpenMemberCommand.Execute(member);
        var view = new MemberDetailView();
        var host = new DialogHostWindow(null, "好友详情", view, shell, 432, 640, 360, 380)
        {
            ShowActivated = false,
            ShowInTaskbar = false
        };
        host.Show();
        try
        {
            Drain();
            AssertCaption(host, "好友详情", "Person");
            Assert(view.FindName("MemberBanner") is null, "MemberDetail must not show the retired gradient banner");
            var status = (TextBlock)view.FindName("CompactStatusLineText");
            Assert(status.IsVisible && status.TextWrapping == TextWrapping.NoWrap &&
                status.Text == member.RuntimeCard.StatusLine && status.Text == Loc.T("Member.0222"),
                "friend details did not use the single canonical connected/standby status");
            Assert(view.FindName("EditFriendButton") is null, "member details exposed a profile editor");
            void AssertHeaderGeometry()
            {
                Rect Box(FrameworkElement element) => new(element.TranslatePoint(new Point(), view), element.RenderSize);
                var avatar = Box((FrameworkElement)view.FindName("MemberAvatar"));
                var identity = Box((StackPanel)view.FindName("MemberNameStatusGroup"));
                var name = Box((TextBlock)view.FindName("MemberNameText"));
                var state = Box(status);
                Assert(Math.Abs(avatar.Width - 60) <= 0.5 && Math.Abs(avatar.Height - 60) <= 0.5,
                    $"avatar size expected 60x60 ({avatar})");
                Assert(identity.Left >= avatar.Right + 8 && identity.Right <= view.ActualWidth
                    && state.Right <= identity.Right + 0.5 && state.Top >= name.Bottom - 0.5,
                    $"name/status group overlaps avatar or extends outside card (group={identity}, avatar={avatar})");
            }
            AssertHeaderGeometry();
            var summary = (FrameworkElement)view.FindName("SummaryStatsCard");
            var lifetime = (TextBlock)view.FindName("MemberLifetimeCostValue");
            var sessionTokens = (TextBlock)view.FindName("MemberSessionTokensValue");
            var turnCount = (TextBlock)view.FindName("MemberTurnCountValue");
            var turns = (FrameworkElement)view.FindName("MemberTurnsSection");
            Assert(summary.IsVisible && lifetime.IsVisible && lifetime.Text == "$18.42"
                && sessionTokens.IsVisible && !turnCount.IsVisible && turns.IsVisible,
                "MemberDetail summary (lifetime + session tokens, unsourced turn count hidden) and latest turn must be visible");
            Assert(view.FindName("ChatCostValue") is null && view.FindName("CacheHitBar") is null,
                "MemberDetail must not carry hover-card context/model/cache standalone cards");
            Save(host, screenshots, "member-detail-light.png");

            WithPalette("Dark", () =>
            {
                Drain();
                Save(host, screenshots, "member-detail-dark.png");
            });

            host.Width = 372;
            host.Height = 600;
            Drain();
            Save(host, screenshots, "member-detail-narrow.png");
            AssertHeaderGeometry();
            Assert(status.IsVisible && status.Text == member.CompactStatusLine,
                "narrow friend details lost access to status");

        }
        finally
        {
            shell.CloseMemberCommand.Execute(null);
            host.ForceClose();
            Drain();
        }
    }

    private static void CheckAllSettingsWindow(string? screenshots)
    {
        var shell = CreateShell();
        shell.AllSettings.IsAppearance = true;
        var window = new AllSettingsWindow(shell, _ => { })
        {
            ShowActivated = false,
            ShowInTaskbar = false
        };
        window.Show();
        try
        {
            Drain();
            Thread.Sleep(280);
            Drain();
            AssertCaption(window, "全部设置", "SettingsGear");
            Assert(window.Template.FindName("MinimizeButton", window) is Button { IsVisible: true, IsEnabled: true },
                "settings needs minimize even when hosted without a taskbar entry");
            Assert(!ContainsExactText((Border)window.FindName("NavRail"), "全部设置"),
                "AllSettings still repeats its window title in the navigation rail");
            var readingSolid = (Brush)Application.Current.FindResource("Brush.Surface.ReadingSolid");
            Assert(Equals(window.Background, readingSolid) && !HubWindowChrome.GetUseBackdrop(window),
                "AllSettingsWindow must stay white-dominant (Brush.Surface.ReadingSolid) with UseBackdrop=False");
            var navCol = (ColumnDefinition)window.FindName("NavColumn");
            var firstCat = (RadioButton)window.FindName("FirstCategory");
            Assert(firstCat.IsChecked == true && Math.Abs(navCol.Width.Value - 206) < 0.5,
                $"AllSettings wide nav column expected 206, got {navCol.Width.Value}");
            Save(window, screenshots, "all-settings-light.png");
            var close = (Button)window.Template.FindName("CloseButton", window);
            var hover = (DependencyPropertyKey)typeof(UIElement).GetField("IsMouseOverPropertyKey",
                BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            var wasOver = close.IsMouseOver;
            try
            {
                close.SetValue(hover, true);
                Drain();
                var fill = (Border)close.Template.FindName("Fill", close);
                Assert(fill.Opacity == 1 && fill.Background == close.FindResource("Brush.Caption.CloseHover"),
                    "Close button did not show its hover background");
                Save(window, screenshots, "all-settings-close-hover.png");
            }
            finally
            {
                close.SetValue(hover, wasOver);
            }

            WithPalette("Dark", () =>
            {
                Drain();
                AssertCaption(window, "全部设置", "SettingsGear");
                Save(window, screenshots, "all-settings-dark.png");
            });

            WithPalette("HighContrast", () =>
            {
                Drain();
                AssertCaption(window, "全部设置", "SettingsGear");
                Save(window, screenshots, "all-settings-hc.png");
            });

            window.Width = 580;
            window.Height = 620;
            Drain();
            AssertCaption(window, "全部设置", "SettingsGear");
            Assert(Math.Abs(navCol.Width.Value - 156) < 0.5,
                $"AllSettings narrow nav column expected 156, got {navCol.Width.Value}");
            Save(window, screenshots, "all-settings-narrow.png");
            shell.AllSettings.IsInput = true;
            Drain();
            var attachLong = (CheckBox)window.FindName("AttachLongPastes");
            var charLimit = (ComboBox)window.FindName("PasteCharacterLimit");
            var lineLimit = (ComboBox)window.FindName("PasteLineLimit");
            Assert(attachLong.IsVisible && attachLong.IsChecked == true && (int)charLimit.SelectedItem == 1000 && (int)lineLimit.SelectedItem == 50,
                "long text paste settings have no visible defaults");
            charLimit.SelectedItem = 2000;
            lineLimit.SelectedItem = 100;
            Drain();
            Assert(shell.Settings.PasteCharacterLimit == 2000 && shell.Settings.PasteLineLimit == 100, "long paste settings were not bound two-way");
            attachLong.IsChecked = false;
            Drain();
            Assert(!shell.Settings.AttachLongPastes && !charLimit.IsEnabled && !lineLimit.IsEnabled, "turning off long paste did not disable limits");
        }
        finally
        {
            window.Close();
            Drain();
        }
    }

    private static void CheckBatch2RepresentativeDialogs(string? screenshots)
    {
        var codex = new MemberViewModel("Codex", "developer", Color.FromRgb(0x3B, 0x82, 0xA6), Color.FromRgb(0x28, 0x66, 0x53), Presence.Working, "正在复核", [])
        {
            AgentId = Guid.NewGuid(),
            Version = 1,
            RoleKey = "developer"
        };
        var shell = CreateShell(codex);
        var group = new GroupViewModel("HarnessHub 研发群", "群聊", [Color.FromRgb(0x28, 0x66, 0x53), Color.FromRgb(0x3B, 0x82, 0xA6)], [codex], new StubChannel())
        {
            ProjectId = Guid.NewGuid(),
            TeamId = Guid.NewGuid()
        };
        shell.Groups.Add(group);
        shell.SelectedGroup = group;

        // 1. EditFriendDialog
        shell.OpenContextFriendEditorCommand.Execute(codex);
        var editView = new EditFriendDialog();
        var editHost = new DialogHostWindow(null, "编辑好友资料", editView, shell, 520, 680, 420, 440)
        {
            ShowActivated = false,
            ShowInTaskbar = false
        };
        editHost.Show();
        try
        {
            Drain();
            AssertCaption(editHost, "编辑好友资料", "Person");
            Assert(!ContainsExactText(editView, "编辑好友资料"), "EditFriend repeats its title inside the form");
            Assert(((TextBox)editView.FindName("NameBox")).IsVisible, "EditFriendDialog NameBox not visible");
            Save(editHost, screenshots, "edit-friend-light.png");
        }
        finally
        {
            shell.CloseEditFriendCommand.Execute(null);
            editHost.ForceClose();
            Drain();
        }

        // 2. GroupSettingsDialog
        shell.OpenGroupSettingsCommand.Execute(null);
        var groupView = new GroupSettingsDialog();
        var groupHost = new Window { Width = 1040, Height = 720, Content = new Grid(), ShowActivated = false, ShowInTaskbar = false };
        groupHost.Show();
        groupView.Open(groupHost, shell);
        try
        {
            Drain();
            Assert(groupView.IsOpen && ContainsExactText(groupView, "群管理"), "group management title missing");
            Assert(((TextBox)groupView.FindName("NameBox")).IsVisible && ((ComboBox)groupView.FindName("IdleClosePicker")).IsVisible,
                "GroupSettingsDialog NameBox or IdleClosePicker not visible");
            Save(groupHost, screenshots, "group-settings-light.png");
        }
        finally
        {
            shell.CloseGroupSettingsCommand.Execute(null);
            groupHost.Close();
            Drain();
        }

        // 3. ConfirmWindow
        var previousPresent = ConfirmWindow.Present;
        ConfirmWindow.Present = confirm =>
        {
            confirm.ShowActivated = false;
            confirm.ShowInTaskbar = false;
            confirm.Show();
            try
            {
                Drain();
                AssertCaption(confirm, "确认删除群聊", "Question");
                Assert(((Button)confirm.FindName("CancelButton")).IsVisible && ((Button)confirm.FindName("ConfirmButton")).IsVisible,
                    "ConfirmWindow buttons not visible");
                Save(confirm, screenshots, "confirm-light.png");
            }
            finally
            {
                confirm.Close();
                Drain();
            }

            return false;
        };
        try
        {
            _ = ConfirmWindow.AskAsync(null, new ConfirmRequest(
                "确认删除群聊",
                "删除后消息与文件仍留在本机，可在「全部设置 → 已删除」中恢复。",
                "删除群聊",
                () => Task.FromResult<string?>(null),
                "正在删除…"));
        }
        finally
        {
            ConfirmWindow.Present = previousPresent;
        }
    }

    private static void CheckMainChatComparison(string? screenshots)
    {
        if (string.IsNullOrWhiteSpace(screenshots))
        {
            return;
        }

        var codexId = Guid.NewGuid();
        var codex = new MemberViewModel("Codex", "developer", Color.FromRgb(0x3B, 0x82, 0xA6), Color.FromRgb(0x28, 0x66, 0x53), Presence.Working, "正在复核背景层级", [])
        {
            AgentId = codexId
        };
        codex.UpdateConnection(1, DateTimeOffset.Now.AddSeconds(-8), true);
        var group = new GroupViewModel("HarnessHub", "群聊", [Color.FromRgb(0x28, 0x66, 0x53), Color.FromRgb(0x3B, 0x82, 0xA6)], [codex], new StubChannel())
        {
            ProjectId = Guid.NewGuid(),
            TeamId = Guid.NewGuid()
        };
        group.Items.Add(new MessageItemViewModel(codex, "主聊天阅读底色是 Brush.Surface.ReadingSolid（浅色 #FAFBF9 / 深色 #1D211E），次级窗口与主聊天保持同一白底为主层级。", DateTimeOffset.Now.AddMinutes(-1)));

        var shell = CreateShell(codex);
        shell.Groups.Add(group);
        shell.SelectedGroup = group;
        var connector = new ConnectorView
        {
            ConnectorId = Guid.NewGuid(),
            AgentId = codexId,
            EntryType = "receiver",
            HarnessName = "Codex CLI",
            DisplayName = "工作站 WSL",
            LocalWorkspaceRoot = "/mnt/d/projects/code-party/Hub",
            ReceiverDefaultWorkspace = "/mnt/d/projects/code-party/Hub",
            ReceiverPathKind = "posix",
            ReceiverBrowseRoots = ["/mnt/d/projects/code-party"],
            IsReceiverOnline = true,
            CanInvite = true,
            ProjectAllowlist = [],
            Capabilities = ["http"],
            ActiveTokenCount = 1,
            LastSeenAt = DateTimeOffset.Now.AddSeconds(-8)
        };
        shell.CreateGroup.Offer([codex], [connector]);
        shell.CreateGroup.Name = "次级窗口白底对齐验证";
        shell.CreateGroup.Folder = @"D:\projects\code-party";
        shell.CreateGroup.Choices[0].IsSelected = true;

        var grid = new Grid { Background = (Brush)Application.Current.FindResource("Brush.Border") };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(560) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(520) });

        var chatView = new ChatView { DataContext = shell };
        Grid.SetColumn(chatView, 0);
        grid.Children.Add(chatView);

        var secondaryView = new CreateGroupDialog { DataContext = shell };
        Grid.SetColumn(secondaryView, 2);
        grid.Children.Add(secondaryView);

        var window = new Window
        {
            Content = grid,
            Width = 1081,
            Height = 620,
            WindowStyle = WindowStyle.None,
            ShowActivated = false,
            ShowInTaskbar = false,
            FontFamily = (FontFamily)Application.Current.FindResource("Font.Ui"),
            Foreground = (Brush)Application.Current.FindResource("Brush.Text"),
            Background = (Brush)Application.Current.FindResource("Brush.Surface.ReadingSolid"),
            UseLayoutRounding = true
        };
        window.Show();
        try
        {
            Drain();
            Save(window, screenshots, "comparison-chat-vs-secondary-light.png");

            WithPalette("Dark", () =>
            {
                window.Background = (Brush)Application.Current.FindResource("Brush.Surface.ReadingSolid");
                window.Foreground = (Brush)Application.Current.FindResource("Brush.Text");
                grid.Background = (Brush)Application.Current.FindResource("Brush.Border");
                Drain();
                Save(window, screenshots, "comparison-chat-vs-secondary-dark.png");
            });
        }
        finally
        {
            window.Close();
            Drain();
        }
    }

    internal static void AssertCaption(Window window, string expectedTitle, string expectedIcon)
    {
        window.UpdateLayout();
        var bar = window.Template.FindName("TitleBar", window) as FrameworkElement;
        var badge = window.Template.FindName("WindowTitleBadge", window) as ContentControl;
        var buttons = window.Template.FindName("WindowCaptionButtons", window) as FrameworkElement;
        Assert(bar is not null && badge is not null && buttons is not null,
            "HubWindow did not render the shared compact caption");
        Assert(System.Windows.Shell.WindowChrome.GetWindowChrome(window) is { CaptionHeight: 40 },
            "HubWindow caption drag height changed from its physical title row");
        AssertCaptionVisuals(bar!, badge!, buttons!, expectedTitle, expectedIcon);
    }

    internal static void AssertCaptionVisuals(FrameworkElement bar, ContentControl badge,
        FrameworkElement buttons, string expectedTitle, string expectedIcon)
    {
        badge.ApplyTemplate();
        var title = badge.Template.FindName("CaptionTitleText", badge) as TextBlock
            ?? throw new InvalidOperationException("Missing caption title text");
        var icon = badge.Template.FindName("CaptionTitleIcon", badge) as HubIcon
            ?? throw new InvalidOperationException("Missing caption title icon");
        Assert(!string.IsNullOrWhiteSpace(expectedTitle) && title.IsVisible && icon.IsVisible
            && title.Text == expectedTitle && icon.Kind == expectedIcon,
            $"Caption expected visible icon/title {expectedIcon}/{expectedTitle}");
        Assert(Math.Abs(bar.ActualHeight - 40) < 1 && Math.Abs(title.FontSize - 15) < 0.1
            && Math.Abs(icon.ActualWidth - 18) < 0.5 && Math.Abs(icon.ActualHeight - 18) < 0.5,
            "Caption must use the enlarged shared 40 DIP row, 15 DIP title and 18 DIP icon");
        Assert(Equals(title.Foreground, Application.Current.FindResource("Brush.Text"))
            && Equals(icon.Foreground, Application.Current.FindResource("Brush.AccentStrong")),
            "Caption title or icon did not follow the current palette");
        var center = badge.TranslatePoint(new Point(0, badge.ActualHeight / 2), bar).Y;
        var iconCenter = icon.TranslatePoint(new Point(0, icon.ActualHeight / 2), bar).Y;
        var textCenter = title.TranslatePoint(new Point(0, title.ActualHeight / 2), bar).Y;
        Assert(Math.Abs(iconCenter - center) < 1.5 && Math.Abs(textCenter - center) < 1.5,
            "Caption icon and title are not aligned");
        if (buttons is Panel panel && buttons.IsVisible)
        {
            var right = badge.TranslatePoint(new Point(badge.ActualWidth, 0), bar).X;
            var left = buttons.TranslatePoint(new Point(0, 0), bar).X;
            Assert(right <= left + 0.5, "Caption title overlaps window controls at this width");
            AssertCaptionFills(bar, panel);
        }
    }

    internal static void AssertCaptionFills(FrameworkElement bar, Panel buttons)
    {
        // Exclude the separator below the shared title row.
        var row = bar is Border { Child: FrameworkElement child } ? child : bar;
        var right = row.ActualWidth;
        foreach (var button in buttons.Children.OfType<Button>().Where(item => item.IsVisible).Reverse())
        {
            var fill = (Border)button.Template.FindName("Fill", button);
            var origin = fill.TranslatePoint(new Point(), row);
            Assert(button.ActualWidth >= 44 && Math.Abs(fill.ActualWidth - button.ActualWidth) < 0.5
                && Math.Abs(origin.X + fill.ActualWidth - right) < 0.5
                && Math.Abs(origin.Y) < 0.5 && Math.Abs(fill.ActualHeight - row.ActualHeight) < 0.5,
                $"{button.Name} highlight must fill the caption without gaps (top={origin.Y}, height={fill.ActualHeight}/{row.ActualHeight})");
            right = origin.X;
        }
    }

    private static bool ContainsExactText(DependencyObject root, string expected)
    {
        if (root is TextBlock text && text.IsVisible && text.Text == expected) return true;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (ContainsExactText(VisualTreeHelper.GetChild(root, index), expected)) return true;
        return false;
    }

    private static IEnumerable<string> VisualTexts(DependencyObject root)
    {
        if (root is TextBlock text && text.IsVisible && !string.IsNullOrEmpty(text.Text)) yield return text.Text;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var childText in VisualTexts(VisualTreeHelper.GetChild(root, index)))
                yield return childText;
    }

    private static CounterValue Counter(long value) =>
        new() { Value = value, Quality = MetricQuality.Reported, Source = "synthetic.test" };

    private static MainWindowViewModel CreateShell(params MemberViewModel[] friends) => CreateShell([], friends);

    private static MainWindowViewModel CreateShell(IReadOnlyList<ConnectorView> connectors, MemberViewModel[] friends, string? dataDir = null)
    {
        var team = new TeamView { TeamId = Guid.NewGuid(), Name = "Demo", CreatedAt = DateTimeOffset.UtcNow };
        var admin = ContextMenuServiceProxy.Make<IAdminService>((method, _) => method.Name switch
        {
            nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(new ConnectorsResult { Connectors = connectors.ToArray() }),
            nameof(IAdminService.GetTeamAgentsAsync) => Task.FromResult(new AgentsResult
            {
                Agents = friends.Select(f => new AgentAdminView
                {
                    AgentId = f.AgentId!.Value, TeamId = team.TeamId, Name = f.Name, Role = "developer", Version = 1,
                    Responsibilities = "", Permissions = [], Archived = false,
                    ActiveConnectorCount = connectors.Count(c => c.AgentId == f.AgentId),
                    ConnectorLastSeenAt = DateTimeOffset.UtcNow,
                    DefaultConnectorId = connectors.FirstOrDefault(c => c.AgentId == f.AgentId)?.ConnectorId
                }).ToArray()
            }),
            nameof(IAdminService.GetTeamRolesAsync) => Task.FromResult(new TeamRolesResult { Roles = [] }),
            nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult { Teams = connectors.Count > 0 ? [team] : [] }),
            _ => throw new NotSupportedException(method.Name)
        });
        var shell = new MainWindowViewModel(
            new Info(),
            ContextMenuServiceProxy.Make<IQueryService>((method, _) => method.Name == nameof(IQueryService.GetProjectsAsync)
                ? Task.FromResult(new ProjectsResult { Projects = [] }) : throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            admin,
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(dataDir ?? Path.GetTempPath()));
        if (friends.Length > 0)
        {
            typeof(MainWindowViewModel).GetField("teamFriends", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(shell, friends);
        }

        return shell;
    }

    private static void WithPalette(string palette, Action action)
    {
        var dict = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml")
        };
        Application.Current.Resources.MergedDictionaries.Add(dict);
        try
        {
            action();
        }
        finally
        {
            Application.Current.Resources.MergedDictionaries.Remove(dict);
            Drain();
        }
    }

    private static void Save(Window window, string? screenshots, string fileName)
    {
        if (string.IsNullOrWhiteSpace(screenshots))
        {
            return;
        }

        Directory.CreateDirectory(screenshots);
        window.UpdateLayout();
        var width = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(screenshots, fileName));
        encoder.Save(stream);
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class Info : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new("Synthetic", "1.0");
    }

    private sealed class StubChannel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
