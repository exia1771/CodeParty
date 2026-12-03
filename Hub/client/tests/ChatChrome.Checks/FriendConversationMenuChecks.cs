using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;

internal static class FriendConversationMenuChecks
{
    public static void Run()
    {
        var friendA = Friend("固定好友甲", 2);
        var friendB = Friend("固定好友乙", 7);
        var admin = ContextMenuServiceProxy.Make<IAdminService>((method, _) => method.Name switch
        {
            nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(new ConnectorsResult { Connectors = [] }),
            nameof(IAdminService.GetTeamRolesAsync) => Task.FromResult(new TeamRolesResult { Roles = [] }),
            nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult { Teams = [] }),
            _ => throw new NotSupportedException(method.Name)
        });
        var shell = new MainWindowViewModel(new Info(),
            ContextMenuServiceProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)), admin,
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(System.IO.Path.GetTempPath()));
        typeof(MainWindowViewModel).GetField("teamFriends", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(shell, new[] { friendA, friendB });

        var selected = Conversation(friendA, true);
        var rightClicked = Conversation(friendB, true);
        var group = new GroupViewModel("固定群聊", "群聊", [Colors.CadetBlue, Colors.SteelBlue], [], new Channel())
        {
            ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid()
        };
        shell.Groups.Add(group);
        shell.Groups.Add(selected);
        shell.Groups.Add(rightClicked);
        shell.SelectedFriend = friendA;
        typeof(MainWindowViewModel).GetField("selectedGroup", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(shell, selected);

        var rail = new GroupRail { DataContext = shell };
        var friendEntry = shell.RailEntries.Single(entry => entry.Friend?.AgentId == friendB.AgentId);
        var groupEntry = shell.RailEntries.Single(entry => ReferenceEquals(entry.Group, group));

        try
        {
            WithMenu(rail, groupEntry, menu =>
            {
                Assert(VisibleItemOrNull(menu, "编辑群信息") is { IsEnabled: true }, "group entry lost 编辑群信息");
                Assert(VisibleItemOrNull(menu, "删除群聊") is { IsEnabled: true }, "group entry lost 删除群聊");
                Assert(VisibleItemOrNull(menu, "编辑好友资料") is null, "group entry offered friend editing");
                Assert(VisibleItemOrNull(menu, "查看详情") is { IsEnabled: true }, "group entry lost 查看详情");
            });

            WithMenu(rail, friendEntry, menu =>
            {
                Assert(VisibleItemOrNull(menu, "编辑群信息") is null, "friend entry offered group editing");
                var edit = VisibleItem(menu, "编辑好友资料");
                Assert(VisibleItemOrNull(menu, "删除好友") is { IsEnabled: true }, "friend entry lost 删除好友");
                Assert(VisibleItemOrNull(menu, "置顶会话") is { IsEnabled: true }, "friend entry lost 置顶会话");
                Assert(VisibleItemOrNull(menu, "隐藏会话（保留历史）") is { IsEnabled: true }, "friend entry lost 隐藏会话");
                Assert(ReferenceEquals(edit.CommandParameter, friendB), "friend entry passed the selected friend instead of the clicked friend");
                var peer = new MenuItemAutomationPeer(edit);
                Assert(peer.GetName().Contains("编辑好友资料", StringComparison.Ordinal),
                    "friend edit entry lost its accessible name");
                ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)!).Invoke();
                Drain();
                Assert(shell.IsEditFriendOpen && shell.EditFriend.AgentId == friendB.AgentId && shell.EditFriend.ExpectedVersion == 7,
                    "right-clicking friend B edited selected friend A or used stale member data");
                Assert(ReferenceEquals(shell.SelectedFriend, friendA) && ReferenceEquals(shell.SelectedGroup, selected),
                    "editing a context row unexpectedly changed the active conversation or friend selection");
            });
            shell.CloseEditFriendCommand.Execute(null);

            var staleFriendB = new MemberViewModel("固定旧资料乙", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
            {
                AgentId = friendB.AgentId, Version = 1
            };
            Assert(shell.OpenContextFriendEditorCommand.CanExecute(staleFriendB), "a stale friend row lost the edit command");
            shell.OpenContextFriendEditorCommand.Execute(staleFriendB);
            Drain();
            Assert(shell.EditFriend.AgentId == friendB.AgentId && shell.EditFriend.Name == friendB.Name && shell.EditFriend.ExpectedVersion == 7,
                "friend menu trusted stale row data instead of the current team profile");
            shell.CloseEditFriendCommand.Execute(null);

            foreach (var invalid in new object?[] { null, new object(), group, new RailEntryViewModel("empty") })
            {
                Assert(!shell.OpenContextFriendEditorCommand.CanExecute(invalid), "invalid context inherited the selected friend's edit capability");
                shell.OpenContextFriendEditorCommand.Execute(invalid);
                Assert(!shell.IsEditFriendOpen, "executing an invalid context opened the selected friend's editor");
            }
        }
        finally { shell.Shutdown(); }
        CheckPillAvatarRemovalVsGlobalDelete();
        Console.WriteLine("PASS: dual-rail friend context menu (RailEntryMenu target binding, group/friend visibility, stale-profile resolve, invalid contexts)");
    }

    private static void CheckPillAvatarRemovalVsGlobalDelete()
    {
        var teamId = Guid.NewGuid();
        var groupProjectId = Guid.NewGuid();
        var directProjectId = Guid.NewGuid();
        var liveMember = new MemberViewModel(" pill好友", "开发者", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        { AgentId = Guid.NewGuid(), Version = 3, RoleKey = "developer", MembershipId = Guid.NewGuid() };
        var cloneMember = new MemberViewModel("pill好友·克隆", "开发者", Colors.Teal, Colors.SeaGreen, Presence.Idle, "", [])
        { AgentId = Guid.NewGuid(), ScopeBranchId = Guid.NewGuid(), SourceAgentId = liveMember.AgentId, MembershipId = Guid.NewGuid() };
        var historicalAuthor = new MemberViewModel("已离开老成员", "开发者", Colors.SlateGray, Colors.Gray, Presence.Idle, "", [])
        { AgentId = liveMember.AgentId, Version = 3 };

        var removedAgents = new List<Guid>();
        var archivedAgents = new List<(Guid AgentId, bool? Archived)>();
        var admin = ContextMenuServiceProxy.Make<IAdminService>((method, args) => method.Name switch
        {
            nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(new ConnectorsResult { Connectors = [] }),
            nameof(IAdminService.GetTeamRolesAsync) => Task.FromResult(new TeamRolesResult { Roles = [] }),
            nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult
            {
                Teams = [new TeamView { TeamId = teamId, Name = "Team", CreatedAt = DateTimeOffset.UtcNow }]
            }),
            nameof(IAdminService.UpdateAgentAsync) => Task.FromResult(new CommandResult<AgentAdminView>
            {
                RequestId = "archive", CommandId = Guid.NewGuid(),
                Data = ((Func<AgentAdminView>)(() =>
                {
                    var id = (Guid)args![0]!;
                    var cmd = (UpdateAgentCommand)args[1]!;
                    archivedAgents.Add((id, cmd.Archived));
                    return new AgentAdminView { AgentId = id, TeamId = teamId, Name = liveMember.Name, Role = "developer", Responsibilities = "", Permissions = [], Archived = cmd.Archived == true, Version = 4 };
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
            new AvatarStore(System.IO.Path.GetTempPath()));
        typeof(MainWindowViewModel).GetField("teamFriends", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(shell, new[] { liveMember });

        GroupViewModel? group = null;
        group = new GroupViewModel("pill语义测试群", "群聊", [Colors.CadetBlue, Colors.SteelBlue], [liveMember, cloneMember], new Channel())
        {
            ProjectId = groupProjectId, TeamId = teamId, IsDirect = false,
            RemoveMemberHandler = id =>
            {
                removedAgents.Add(id);
                group!.Members = group.Members.Where(x => x.AgentId != id).ToArray();
                return Task.FromResult<string?>(null);
            }
        };
        group.ApplyReadOnly(false, null);
        group.Thinking.Update([liveMember, cloneMember]);

        var direct = new GroupViewModel(liveMember.Name, "私聊", [Colors.CadetBlue, Colors.SteelBlue], [liveMember], new Channel())
        {
            ProjectId = directProjectId, TeamId = teamId, IsDirect = true, DirectAgentId = liveMember.AgentId
        };
        direct.Thinking.Update([liveMember]);

        shell.Groups.Add(group);
        shell.Groups.Add(direct);
        typeof(MainWindowViewModel).GetField("selectedGroup", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(shell, group);

        var chat = new ChatView { DataContext = shell };
        var window = new Window { Content = chat, Width = 1080, Height = 640, ShowActivated = false, ShowInTaskbar = false };
        var originalChoice = AppLocalization.Current.Choice;
        var previousPresent = ConfirmWindow.Present;
        try
        {
            AppLocalization.Current.Apply(LanguageChoice.ZhCn);
            window.Show();
            Drain();

            // 1. Real pill avatar right-click in group chat exposes explicit "移出当前群聊" AND red "全局删除好友".
            var activityRows = (ItemsControl)chat.FindName("ActivityRows");
            var pillWhoButtons = FindVisualChildren<Button>(activityRows, b => b.Name == "ActivityWho").ToArray();
            Assert(pillWhoButtons.Length == 2, $"expected 2 pill avatar buttons in ChatView, got {pillWhoButtons.Length}");

            var liveBtn = pillWhoButtons.Single(b => ReferenceEquals(((ActivityRowViewModel)b.DataContext).Member, liveMember));
            var liveMenu = ContextMenuService.GetContextMenu(liveBtn)!;
            liveMenu.PlacementTarget = liveBtn;
            liveMenu.IsOpen = true;
            Drain();
            try
            {
                var removeItem = VisibleItem(liveMenu, "移出当前群聊");
                var globalDeleteItem = VisibleItem(liveMenu, "全局删除好友");
                Assert((removeItem.ToolTip as string)?.Contains("不会删除好友", StringComparison.Ordinal) == true
                    && (globalDeleteItem.ToolTip as string)?.Contains("好友列表和所有群里消失", StringComparison.Ordinal) == true,
                    "pill avatar remove vs global delete tooltips did not distinguish scope cleanly");
                Assert(Equals(globalDeleteItem.Foreground, Application.Current.FindResource("Brush.Danger")),
                    "global delete menu item was not highlighted with Brush.Danger");

                ConfirmWindow.Present = confirm =>
                {
                    Assert(confirm.Model.Title == "移出当前群聊"
                        && confirm.Model.Message.Contains("仅移出当前群，不会删除好友或私聊", StringComparison.Ordinal),
                        $"unexpected group remove confirmation: '{confirm.Model.Title}' / '{confirm.Model.Message}'");
                    confirm.Model.SubmitCommand.Execute(null);
                    Drain();
                    return true;
                };
                removeItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Drain();
                Assert(removedAgents.SequenceEqual([liveMember.AgentId!.Value]) && archivedAgents.Count == 0,
                    "移出当前群聊 should only remove from group without archiving global friend");

                // Re-add member to verify clone vs pop-out window & global delete.
                group.Members = [liveMember, cloneMember];
                group.Thinking.Update([liveMember, cloneMember]);
                Drain();
            }
            finally
            {
                liveMenu.IsOpen = false;
            }

            // 2. Clone pill exposes ONLY "移出当前群聊", NEVER "全局删除好友".
            var cloneBtn = FindVisualChildren<Button>(activityRows, b => b.Name == "ActivityWho")
                .Single(b => ReferenceEquals(((ActivityRowViewModel)b.DataContext).Member, cloneMember));
            var cloneMenu = ContextMenuService.GetContextMenu(cloneBtn)!;
            cloneMenu.PlacementTarget = cloneBtn;
            cloneMenu.IsOpen = true;
            Drain();
            try
            {
                Assert(VisibleItemOrNull(cloneMenu, "移出当前群聊") is not null
                    && VisibleItemOrNull(cloneMenu, "全局删除好友") is null,
                    "clone pill exposed global delete friend instead of group-only removal");
            }
            finally { cloneMenu.IsOpen = false; }

            // 3. Direct chat pill exposes ONLY "全局删除好友", NEVER "移出当前群聊".
            typeof(MainWindowViewModel).GetField("selectedGroup", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(shell, direct);
            var directChat = new ChatView { DataContext = new ChatWindowViewModel(shell, direct) };
            var directWindow = new Window { Content = directChat, Width = 860, Height = 580, ShowActivated = false, ShowInTaskbar = false };
            directWindow.Show();
            try
            {
                Drain();
                var directPill = FindVisualChildren<Button>(directChat, b => b.Name == "ActivityWho").Single();
                var directMenu = ContextMenuService.GetContextMenu(directPill)!;
                directMenu.PlacementTarget = directPill;
                directMenu.IsOpen = true;
                Drain();
                try
                {
                    Assert(VisibleItemOrNull(directMenu, "移出当前群聊") is null
                        && VisibleItemOrNull(directMenu, "全局删除好友") is not null,
                        "direct chat pill offered group removal or hid global friend deletion");
                    VisibleItem(directMenu, "全局删除好友").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    Drain();
                    Assert(shell.IsDeleteConfirmOpen && shell.DeleteConfirm.Target is Guid g && g == liveMember.AgentId,
                        "clicking global friend delete on direct pill did not open main DeleteConfirm");
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    var submitTask = shell.DeleteConfirm.Submit!();
                    while (!submitTask.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(5)) { Drain(); Thread.Sleep(1); }
                    submitTask.GetAwaiter().GetResult();
                    Assert(archivedAgents.SequenceEqual([(liveMember.AgentId!.Value, (bool?)true)]),
                        "confirming global delete from pill did not archive friend");
                }
                finally { directMenu.IsOpen = false; }
            }
            finally { directWindow.Close(); }

            // 4. Historical non-member author does not expose group removal or global friend deletion; EN localization works.
            var histMenu = new ContextMenu();
            HarnessHub.Client.Views.Members.MemberMenu.Build(histMenu, group, historicalAuthor, null, host: shell);
            Assert(VisibleItemOrNull(histMenu, "移出当前群聊") is null
                && VisibleItemOrNull(histMenu, "全局删除好友") is null,
                "historical author menu exposed group removal or global delete");

            AppLocalization.Current.Apply(LanguageChoice.EnUs);
            var enMenu = new ContextMenu();
            group.Members = [liveMember, cloneMember];
            typeof(MainWindowViewModel).GetField("teamFriends", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(shell, new[] { liveMember });
            HarnessHub.Client.Views.Members.MemberMenu.Build(enMenu, group, liveMember, null, host: shell);
            Assert(VisibleItemOrNull(enMenu, "Remove from this group") is not null
                && VisibleItemOrNull(enMenu, "Delete Friend (Global)") is not null,
                "English menu headers missing for group removal / global delete");
        }
        finally
        {
            ConfirmWindow.Present = previousPresent;
            AppLocalization.Current.Apply(originalChoice);
            window.Close();
            shell.Shutdown();
        }
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root, Func<T, bool>? predicate = null) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed && (predicate is null || predicate(typed))) yield return typed;
            foreach (var nested in FindVisualChildren(child, predicate)) yield return nested;
        }
    }

    private static MemberViewModel Friend(string name, int version) =>
        new(name, "开发者", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", [])
        { AgentId = Guid.NewGuid(), Version = version, RoleKey = "developer" };

    private static GroupViewModel Conversation(MemberViewModel friend, bool direct) =>
        new(friend.Name, direct ? "私聊" : "群聊", [Colors.CadetBlue, Colors.SteelBlue], [friend], new Channel())
        { ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid(), IsDirect = direct, DirectAgentId = direct ? friend.AgentId : null };

    private static void WithMenu(GroupRail rail, RailEntryViewModel entry, Action<ContextMenu> check)
    {
        var window = new Window
        {
            Content = rail, Width = 280, Height = 480, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic dual-rail context menu check"
        };
        ContextMenu? menu = null;
        try
        {
            window.Show();
            var list = (ListBox)rail.FindName("RailList");
            list.ScrollIntoView(entry);
            Drain();
            var target = list.ItemContainerGenerator.ContainerFromItem(entry) as ListBoxItem
                ?? throw new InvalidOperationException("Rail entry did not create its list item.");
            menu = ContextMenuService.GetContextMenu(target)
                ?? throw new InvalidOperationException("Rail entry did not provide its context menu.");
            menu.PlacementTarget = target;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
            Drain();
            check(menu);
        }
        finally
        {
            if (menu is not null) menu.IsOpen = false;
            window.Content = null;
            window.Close();
            Drain();
        }
    }

    private static MenuItem VisibleItem(ContextMenu menu, string header) =>
        menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, header) && item.Visibility == Visibility.Visible);

    private static MenuItem? VisibleItemOrNull(ContextMenu menu, string header) =>
        menu.Items.OfType<MenuItem>().FirstOrDefault(item => Equals(item.Header, header) && item.Visibility == Visibility.Visible);

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class Info : IApplicationInfoQuery { public ApplicationInfo GetApplicationInfo() => new("Synthetic", "1.0"); }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}

public class ContextMenuServiceProxy : DispatchProxy
{
    public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = null!;
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Handler(targetMethod!, args);
    public static T Make<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        var proxy = Create<T, ContextMenuServiceProxy>();
        ((ContextMenuServiceProxy)(object)proxy).Handler = handler;
        return proxy;
    }
}
