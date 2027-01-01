using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Members;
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
                Assert(VisibleItemOrNull(menu, "编辑好友资料") is null, "friend entry offered global editing");
                Assert(VisibleItemOrNull(menu, "删除好友") is null, "rail menu offered global deletion");
                Assert(VisibleItemOrNull(menu, "置顶会话") is { IsEnabled: true }, "friend entry lost 置顶会话");
                Assert(VisibleItemOrNull(menu, "隐藏会话（保留历史）") is { IsEnabled: true }, "friend entry lost 隐藏会话");
                Assert(menu.Items.OfType<Control>().First(c => c.Visibility == Visibility.Visible) is MenuItem,
                    "friend menu starts with a separator");
                var detail = VisibleItem(menu, "查看详情");
                ((IInvokeProvider)new MenuItemAutomationPeer(detail).GetPattern(PatternInterface.Invoke)!).Invoke();
                Drain();
                Assert(ReferenceEquals(shell.DetailMember, friendB) && !shell.IsEditFriendOpen,
                    "right-clicking friend B opened the wrong details or edited the friend");
                Assert(ReferenceEquals(shell.SelectedFriend, friendA) && ReferenceEquals(shell.SelectedGroup, selected),
                    "viewing a context row unexpectedly changed the active conversation or friend selection");
            });
            shell.CloseMemberCommand.Execute(null);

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

            CheckMemberMenu(shell, friendA, friendB);
        }
        finally { shell.Shutdown(); }
        CheckActivityToggle();
        Console.WriteLine("PASS: dual-rail friend context menu (RailEntryMenu target binding, group/friend visibility, stale-profile resolve, invalid contexts) and member menu permissions");
    }

    private static void CheckMemberMenu(MainWindowViewModel shell, MemberViewModel member, MemberViewModel historicalAuthor)
    {
        var group = Conversation(member, direct: false);
        group.RemoveMemberHandler = _ => throw new InvalidOperationException("Menu construction must not remove members.");
        group.ApplyReadOnly(false, null);
        var originalChoice = AppLocalization.Current.Choice;
        try
        {
            AppLocalization.Current.Apply(LanguageChoice.ZhCn);
            var directMenu = new ContextMenu();
            MemberMenu.Build(directMenu, Conversation(member, true), member);
            Assert(VisibleItemOrNull(directMenu, "移出当前群聊") is null
                && VisibleItemOrNull(directMenu, "全局删除好友") is null
                && VisibleItemOrNull(directMenu, "删除好友") is null
                && VisibleItemOrNull(directMenu, "编辑好友") is null
                && VisibleItemOrNull(directMenu, "重开原生会话") is not null
                && VisibleItemOrNull(directMenu, "重试恢复") is null,
                "direct friend menu exposed removal or lost the single restart action");
            foreach (var target in new MemberViewModel?[] { null, member })
            {
                Assert(!shell.DeleteFriendCommand.CanExecute(target), "delete command available outside Friends & discovery");
                shell.DeleteFriendCommand.Execute(target);
                Assert(!shell.IsDeleteConfirmOpen, "delete command used a friend outside Friends & discovery");
            }
            var histMenu = new ContextMenu();
            MemberMenu.Build(histMenu, group, historicalAuthor);
            Assert(VisibleItemOrNull(histMenu, "移出当前群聊") is null
                && VisibleItemOrNull(histMenu, "全局删除好友") is null,
                "historical author menu exposed group removal or global delete");

            AppLocalization.Current.Apply(LanguageChoice.EnUs);
            var enMenu = new ContextMenu();
            MemberMenu.Build(enMenu, group, member);
            Assert(VisibleItemOrNull(enMenu, "Remove from this group") is not null
                && VisibleItemOrNull(enMenu, "Delete Friend (Global)") is null
                && VisibleItemOrNull(enMenu, "Delete Friend") is null
                && VisibleItemOrNull(enMenu, "Edit friend") is null
                && VisibleItemOrNull(enMenu, "Restart native session") is not null
                && VisibleItemOrNull(enMenu, "Retry restore") is null,
                "English group menu exposed global deletion or lost group removal / unified restart");
        }
        finally { AppLocalization.Current.Apply(originalChoice); }
    }

    private static void CheckActivityToggle()
    {
        using var fixture = Phase1MainWindowFixture.Open();
        var chat = fixture.ChatView;
        var panel = chat.MemberPanel!;
        fixture.Shell.HideMembersTile();
        fixture.Window.Activate();
        var list = ((ChatHistoryHost)chat.FindName("MessageHistory")).ActiveList!;
        static IEnumerable<Button> Buttons(DependencyObject parent)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is Button button) yield return button;
                foreach (var nested in Buttons(child)) yield return nested;
            }
        }
        Button Toggle(MemberViewModel member, bool expected)
        {
            var message = new MessageItemViewModel(member, "活动开关", DateTimeOffset.UtcNow) { MessageId = Guid.NewGuid() };
            fixture.Group.AppendTimeline(message, message.CreatedAt);
            Drain();
            list.ScrollIntoView(message);
            Drain();
            var avatar = Buttons(list).First(b => b.Name == "Avatar" && b.IsVisible
                && b.CommandParameter is MemberViewModel target && target.AgentId == member.AgentId);
            var menu = avatar.ContextMenu!;
            menu.PlacementTarget = avatar;
            menu.IsOpen = true;
            Drain();
            var action = VisibleItem(menu, Loc.T("Chat.Activity.JumpToBubble"));
            Assert(action.IsCheckable && action.IsChecked == expected, "activity toggle state does not match the viewed member");
            var peer = new MenuItemAutomationPeer(action);
            ((IToggleProvider)peer.GetPattern(PatternInterface.Toggle)!).Toggle();
            menu.IsOpen = false;
            Drain();
            return avatar;
        }
        Toggle(fixture.Alice, false);
        Assert(panel.IsMembersPageVisible && Buttons(panel).Any(b => b.Name == "OverflowWho"
            && b.DataContext is ActivityRowViewModel row && row.Member == fixture.Alice && b.IsKeyboardFocused),
            "opening activity did not focus the selected member");
        Toggle(fixture.Bob, false);
        Assert(panel.IsMembersPageVisible && Buttons(panel).Any(b => b.Name == "OverflowWho"
            && b.DataContext is ActivityRowViewModel row && row.Member == fixture.Bob && b.IsKeyboardFocused),
            "switching member closed the panel or focused the wrong row");
        var anchor = Toggle(fixture.Bob, true);
        Assert(!panel.IsVisible && anchor.IsKeyboardFocused, "closing activity did not restore the message avatar focus");
        fixture.Shell.ShowMembersTile();
        Drain();
        Toggle(fixture.Alice, true);
        Assert(!fixture.Shell.IsMembersTileVisible, "the menu lost the toolbar panel state");
        Console.WriteLine("PASS: message avatar activity switch, member targeting, toolbar state and focus return");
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
