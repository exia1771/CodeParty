using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Members;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;

/// <summary>
/// 2026-11-16 dual rail: the persistent 72 DIP avatar strip carries one identity per group / friend (44 DIP avatars),
/// direct conversations never get a second avatar, the context menu is <c>RailEntryMenu</c> and still acts on the
/// clicked entry without switching the open chat. The second-level branch rows live in GroupRailDetails.
/// </summary>
internal static class RailAvatarChecks
{
    private static readonly Color[] Palette = [Colors.CadetBlue, Colors.SteelBlue];

    public static void Run(string? output)
    {
        var working = Member("固定好友甲", Presence.Working, "正在改登录页");
        var idle = Member("固定好友乙", Presence.Idle, "");
        var group = new GroupViewModel("固定冒险群", "群聊", Palette, [idle, working], new Channel()) { ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid() };
        var direct = new GroupViewModel(working.Name, "私聊", Palette, [], new Channel())
        {
            ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid(), IsDirect = true, DirectAgentId = working.AgentId
        };
        direct.DirectPeer = working;

        var shell = Shell(working, idle);
        shell.Groups.Add(group);
        shell.Groups.Add(direct);
        shell.SelectedGroup = group;

        CheckLayout(shell, group, working, output);
        CheckViewportBatches(output);
        CheckTips(group, direct, working, output);
        CheckFriendTipStable(group, direct, working, output);
        CheckLazyMembers(output);
        CheckContextMenus(output);
        CheckRightClickKeepsSelection();
        CheckCloneBlockedFromGroupAndDirectCommands();
    }

    private static void CheckCloneBlockedFromGroupAndDirectCommands()
    {
        var ordinary = Member("普通好友", Presence.Idle, "");
        var clone = Member("临时克隆好友", Presence.Idle, "");
        clone.UpdateCloneState(Guid.NewGuid(), ordinary.AgentId, FriendCloneStartStates.Ready, null);
        var shell = Shell(ordinary);
        try
        {
            Assert(shell.PopOutCommand.CanExecute(ordinary), "ordinary friend pop-out command should be enabled");
            Assert(shell.OpenCreateGroupForFriendCommand.CanExecute(ordinary), "ordinary friend create-group command should be enabled");
            Assert(shell.OpenDirectChatCommand.CanExecute(ordinary), "ordinary friend direct-chat command should be enabled");

            Assert(!shell.PopOutCommand.CanExecute(clone), "clone avatar double-click / pop-out must be disabled");
            Assert(!shell.OpenCreateGroupForFriendCommand.CanExecute(clone), "clone create-group command must be disabled");
            Assert(!shell.OpenDirectChatCommand.CanExecute(clone), "clone direct-chat command must be disabled");

            shell.PopOutCommand.Execute(clone);
            shell.OpenCreateGroupForFriendCommand.Execute(clone);
            shell.OpenDirectChatCommand.Execute(clone);
            Drain();
            Assert(!shell.IsCreateGroupOpen && shell.CreateGroup.Choices.All(item => item.Friend.AgentId != clone.AgentId),
                "temporary branch clone leaked into create-group dialog");
        }
        finally
        {
            shell.Shutdown();
        }
    }

    private static void CheckViewportBatches(string? output)
    {
        var friend = Member("合成容量好友", Presence.Idle, "");
        var group = new GroupViewModel("合成容量群", "", Palette, [friend], new Channel()) { ProjectId = Guid.NewGuid() };
        var shell = Shell(friend);
        shell.Groups.Add(group);
        shell.SelectedGroup = group;
        var project = group.ProjectId!.Value;
        group.ApplyRailBranches(new ConversationBranchesView
        {
            ProjectId = project, ActiveBranchId = Guid.NewGuid(), BranchRevision = 1,
            Branches = Enumerable.Range(1, 16).Select(index => Branch(project, index, $"合成会话 {index}", false, index, null)).ToArray()
        }, DateTimeOffset.UtcNow);
        var details = new GroupRailDetails { DataContext = shell };
        var window = Show(details, 340, 420, "HarnessHub synthetic branch viewport batches");
        try
        {
            Drain();
            var initial = group.RailBranchesShown.Count;
            Assert(initial > 0 && initial < 16 && group.ShowsRailMore, "a short list viewport did not expose more branches on demand");
            Assert(!Descendants<TextBlock>(details).Any(text => text.IsVisible && text.Text == "收起"),
                "the retired collapse controls remain in the branch list");
            var more = Descendants<Button>(details).Single(button => button.Content is TextBlock { Text: "显示更多" });
            ((IInvokeProvider)new ButtonAutomationPeer(more).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(group.RailBranchesShown.Count == Math.Min(16, initial + GroupViewModel.RailBranchBatch),
                "show more expanded everything instead of one branch batch");
            var scroll = (ScrollViewer)details.FindName("DetailScroll");
            Assert(scroll.ScrollableHeight > 0, "expanded branch rows cannot scroll");
            Save(window, output, "rail-viewport-batches.png");
            window.Height = 1600;
            Drain();
            Assert(group.RailBranchesShown.Count == 16 && !group.ShowsRailMore && !more.IsVisible,
                $"a tall viewport still hid branches (shown {group.RailBranchesShown.Count}, viewport {scroll.ViewportHeight}, window {window.ActualHeight})");
        }
        finally { window.Close(); shell.Shutdown(); }
    }

    private static void CheckLayout(MainWindowViewModel shell, GroupViewModel group, MemberViewModel friend, string? output)
    {
        var project = group.ProjectId!.Value;
        group.ApplyRailBranches(new ConversationBranchesView
        {
            ProjectId = project, ActiveBranchId = Guid.NewGuid(), BranchRevision = 1,
            Branches =
            [
                Branch(project, 1, "固定会话 · 需求梳理", true, 180, null),
                Branch(project, 2, "固定会话 · 界面重绘", false, 2, 12_345, running: 1),
                Branch(project, 3, "固定会话 · 一段很长很长的标题用来检查省略号", false, 45, 980)
            ]
        }, DateTimeOffset.UtcNow);

        var rail = new GroupRail { DataContext = shell };
        var details = new GroupRailDetails { DataContext = shell };
        var host = new Grid { Width = 372, Height = 640 };
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
        Grid.SetColumn(details, 1);
        host.Children.Add(rail);
        host.Children.Add(details);
        var window = Show(host, 372, 640, "HarnessHub synthetic rail avatars");
        try
        {
            Drain();
            Assert(Math.Abs(rail.ActualWidth - 72) < 0.5, $"the avatar rail is not 72 DIP ({rail.ActualWidth})");
            Assert(!Descendants<GlassCard>(rail).Any(), "the avatar rail still contains a floating card");
            var items = Descendants<ListBoxItem>(rail).Where(item => item.IsVisible).ToArray();
            Assert(items.Length == 2, $"the rail showed {items.Length} identities instead of 2 (group + existing direct conversation; friend without direct chat omitted)");
            Assert(!items.Any(item => item.DataContext is RailEntryViewModel { Group: { IsDirect: true } }),
                "a direct conversation got its own avatar instead of attaching to the friend");
            foreach (var item in items)
            {
                var entry = (RailEntryViewModel)item.DataContext;
                Assert(item.FocusVisualStyle is null, "rail row still draws a focus ring around the avatar");
                FrameworkElement avatar = entry.IsGroup
                    ? Descendants<GroupAvatar>(item).First(element => element.IsVisible)
                    : Descendants<Avatar>(item).First(element => element.IsVisible);
                Assert(Math.Abs(avatar.ActualWidth - 44) < 0.5 && Math.Abs(avatar.ActualHeight - 44) < 0.5,
                    $"rail avatar is {avatar.ActualWidth}x{avatar.ActualHeight}, expected 44");
                var bounds = avatar.TransformToAncestor(item).TransformBounds(new Rect(avatar.RenderSize));
                Assert(bounds.Top >= 0 && bounds.Bottom <= item.ActualHeight, $"rail avatar spills outside its row: {bounds} in {item.ActualHeight}");
            }

            var groupItem = items.Single(item => ((RailEntryViewModel)item.DataContext).Group == group);
            Assert(groupItem.IsSelected && ReferenceEquals(shell.SelectedRailEntry?.Group, group), "the selected group did not stay aligned in the rail");
            var rows = Descendants<Button>(details).Where(button => button.Name == "BranchMain").ToArray();
            Assert(rows.Length == 3 && rows.All(row => row.ActualWidth > 150 && row.Focusable),
                $"GroupRailDetails showed {rows.Length} branch rows or lost focusable rows");
            var title = Descendants<TextBlock>(details).Single(text => text.Name == "BranchTitle" && text.Text.Contains("很长", StringComparison.Ordinal));
            Assert(title.TextTrimming == TextTrimming.CharacterEllipsis && Bounds(title, details).Right <= details.ActualWidth,
                "a long branch title overflowed the details column");
            var expand = (ToggleButton)rail.FindName("ExpandAction");
            var search = (Button)rail.FindName("RailSearchButton");
            var list = (ListBox)rail.FindName("RailList");
            Assert(expand.IsChecked == shell.IsRailExpanded, "ExpandAction is not bound to IsRailExpanded");
            Assert(Bounds(expand, rail).Bottom <= Bounds(list, rail).Top + 1 && Bounds(search, rail).Bottom <= Bounds(list, rail).Top + 1,
                "search / expand are not above the avatar list");
            var groupName = Descendants<TextBlock>(groupItem).Single(text => text.Text == group.Name);
            Assert(groupName.FontSize >= 12 && groupName.FontSize <= 13, $"avatar name font is {groupName.FontSize}, expected 12–13");
            Assert(groupItem.ActualHeight >= 80, $"avatar row is {groupItem.ActualHeight} high, expected a readable two-line row");
            var newBranch = Descendants<Button>(details).Single(button => AutomationProperties.GetName(button) == "新建会话");
            var editGroup = Descendants<Button>(details).Single(button => AutomationProperties.GetName(button) == "编辑群信息");
            Assert(newBranch.IsVisible, "the details title lost 新建会话");
            Assert(Bounds(newBranch, details).Left >= Bounds(editGroup, details).Right - 1,
                "新建会话 is not to the right of 编辑群信息");
            Assert(Descendants<TextBlock>(details).All(text => text.Text != "查看资料"), "the obsolete 查看资料 row is still present");
            Save(host, output, "rail-avatars.png");
        }
        finally { window.Close(); Drain(); }
    }

    private static void CheckTips(GroupViewModel group, GroupViewModel direct, MemberViewModel friend, string? output)
    {
        var rail = new GroupRail();
        var anchor = new Border { Width = 44, Height = 44 };
        var window = new Window { Content = anchor, Width = 120, Height = 120, ShowInTaskbar = false, ShowActivated = false };
        window.Show();
        try
        {
            WithTip(rail, "ConversationRailTip", group, anchor, tip =>
            {
                var texts = Visible(tip);
                Assert(texts.Contains("固定冒险群") && texts.Contains("2 位好友 · 1 位在忙"), "group hover card lost its name or friend count: " + string.Join(" | ", texts));
                var names = texts.Where(text => text is "固定好友甲" or "固定好友乙").ToArray();
                Assert(names.SequenceEqual(["固定好友甲", "固定好友乙"]), "group hover card did not list busy friends first: " + string.Join(" | ", texts));
                Assert(texts.Contains("正在改登录页"), "group hover card dropped what a friend is doing");
                Save(tip, output, "rail-tip-group.png");
            });
            WithTip(rail, "ConversationRailTip", direct, anchor, tip =>
            {
                var texts = Visible(tip);
                Assert(texts.Contains(friend.Name) && !texts.Contains("固定冒险群"), "direct hover card did not describe the friend: " + string.Join(" | ", texts));
                var runtime = (DataTemplate)Application.Current.FindResource("MemberRuntimeTipTemplate");
                Assert(Descendants<ContentPresenter>(tip).Any(presenter => presenter.IsVisible && presenter.ContentTemplate == runtime && presenter.Content == friend),
                    "direct hover card does not reuse the chat's friend runtime section");
                Save(tip, output, "rail-tip-direct.png");
            });
            WithTip(rail, "FriendRailTip", friend, anchor, tip =>
                Assert(Visible(tip).Contains("正在改登录页"), "friend hover card lost the runtime status"));
        }
        finally { window.Close(); Drain(); }
    }

    /// <summary>
    /// Selecting a group that contains the same friend must not change the private-chat hover card: header stays
    /// on the latest Friend instance while the runtime section stays on the direct conversation's stable peer.
    /// </summary>
    private static void CheckFriendTipStable(GroupViewModel group, GroupViewModel direct, MemberViewModel friend, string? output)
    {
        var privatePeer = new MemberViewModel(friend.Name, "developer", Colors.CadetBlue, Colors.SteelBlue,
            Presence.Working, "Synthetic private activity", []) { AgentId = friend.AgentId, Version = friend.Version };
        direct.Members = [privatePeer];
        var shell = Shell(friend);
        shell.Groups.Add(group);
        shell.Groups.Add(direct);
        shell.SelectedGroup = direct;
        var rail = new GroupRail { DataContext = shell };
        var entry = shell.RailEntries.Single(item => item.Friend?.AgentId == friend.AgentId);
        var runtimeTemplate = (DataTemplate)Application.Current.FindResource("MemberRuntimeTipTemplate");

        WithTip(rail, "FriendRailTip", entry, new Border { Width = 44, Height = 44 }, tip =>
        {
            var presenter = Descendants<ContentPresenter>(tip).First(item => item.ContentTemplate == runtimeTemplate);
            Assert(ReferenceEquals(presenter.Content, privatePeer), "friend tip did not prefer the private conversation's scoped runtime");
            Assert(Descendants<TextBlock>(tip).Any(text => text.Text == friend.Name), "friend tip header lost the latest friend name");
        });

        // A group containing the same AgentId but a distinct live MemberViewModel; selecting it replaces the rail's
        // Friend through the 30 s refresh path. The runtime must stay on the direct conversation's stable peer.
        var live = new MemberViewModel(friend.Name + "·最新", "开发者", Colors.CadetBlue, Colors.SteelBlue, Presence.Working, "正在群里执行", [])
        {
            AgentId = friend.AgentId, Version = friend.Version, RoleKey = "developer"
        };
        var containingGroup = new GroupViewModel("固定同好友群", "群聊", Palette, [live], new Channel())
        {
            ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid()
        };
        shell.Groups.Add(containingGroup);
        shell.SelectedGroup = containingGroup;
        var rebuild = typeof(MainWindowViewModel).GetMethod("RebuildRailEntries", BindingFlags.Instance | BindingFlags.NonPublic)!;
        rebuild.Invoke(shell, null);
        Drain();
        var refreshed = shell.RailEntries.Single(item => item.Friend?.AgentId == friend.AgentId);
        Assert(!ReferenceEquals(refreshed.Friend, friend), "test did not exercise the live member replacement");
        WithTip(rail, "FriendRailTip", refreshed, new Border { Width = 44, Height = 44 }, tip =>
        {
            var presenter = Descendants<ContentPresenter>(tip).First(item => item.ContentTemplate == runtimeTemplate);
            Assert(ReferenceEquals(presenter.Content, privatePeer),
                "runtime changed after selecting a group containing the friend");
            Assert(Descendants<TextBlock>(tip).Any(text => text.Text == live.Name), "header did not use the latest friend instance");
            Save(tip, output, "rail-tip-friend-stable.png");
        });
        direct.Members = [];
        direct.DirectPeer = null;
        WithTip(rail, "FriendRailTip", refreshed, new Border { Width = 44, Height = 44 }, tip =>
        {
            var presenter = Descendants<ContentPresenter>(tip).First(item => item.ContentTemplate == runtimeTemplate);
            Assert(ReferenceEquals(presenter.Content, refreshed.Friend), "an empty direct peer prevented the friend runtime fallback");
        });
    }

    private static void CheckLazyMembers(string? output)
    {
        var calls = 0;
        var queries = ContextMenuServiceProxy.Make<IQueryService>((method, _) =>
        {
            if (method.Name != nameof(IQueryService.GetMembersAsync)) throw new NotSupportedException(method.Name);
            calls++;
            var first = View("固定读到的甲", 1);
            var temporary = View("固定临时克隆", 1) with
            {
                ScopeBranchId = Guid.NewGuid(),
                SourceAgentId = first.AgentId
            };
            return Task.FromResult(new MembersResult { Members = [first, View("固定读到的乙", 0), temporary] });
        });
        var shell = new MainWindowViewModel(new Info(), queries,
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)), Admin(),
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(Path.GetTempPath()));
        var closed = new GroupViewModel("固定未打开的群", "群聊", Palette, [], new Channel()) { ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid() };
        ((ObservableCollection<GroupViewModel>)shell.Groups).Add(closed);
        Prepare(shell, closed);
        WaitFor(() => closed.RailTipMembers.Count > 0);
        Assert(calls == 1 && closed.RailTipSummary == "2 位好友", "hover did not read the closed group's friends");
        Prepare(shell, closed);
        Drain();
        Assert(calls == 1, "a fresh hover card re-read the members");
        var rail = new GroupRail();
        var anchor = new Border { Width = 44, Height = 44 };
        var window = new Window { Content = anchor, Width = 120, Height = 120, ShowInTaskbar = false, ShowActivated = false };
        window.Show();
        try
        {
            WithTip(rail, "ConversationRailTip", closed, anchor, tip =>
            {
                Assert(Visible(tip).Contains("固定读到的甲"), "closed group card did not show the read friends");
                Assert(!Visible(tip).Contains("固定临时克隆") && closed.DetailMembers.Count == 2,
                    "closed group hover/detail leaked a temporary branch clone");
                Save(tip, output, "rail-tip-closed-group.png");
            });
        }
        finally { window.Close(); Drain(); }
    }

    private static void CheckContextMenus(string? output)
    {
        var updates = new List<(Guid ProjectId, UpdateProjectCommand Command)>();
        var admin = ContextMenuServiceProxy.Make<IAdminService>((method, args) => method.Name switch
        {
            nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(new ConnectorsResult { Connectors = [] }),
            nameof(IAdminService.GetTeamRolesAsync) => Task.FromResult(new TeamRolesResult { Roles = [] }),
            nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult { Teams = [] }),
            nameof(IAdminService.UpdateProjectAsync) => Update((Guid)args![0]!, (UpdateProjectCommand)args[1]!),
            _ => throw new NotSupportedException(method.Name)
        });
        Task<CommandResult<ProjectView>> Update(Guid projectId, UpdateProjectCommand command)
        {
            updates.Add((projectId, command));
            return Task.FromResult(new CommandResult<ProjectView>
            {
                RequestId = "fixed", CommandId = Guid.NewGuid(),
                Data = new ProjectView { ProjectId = projectId, TeamId = Guid.NewGuid(), Name = command.Name ?? "固定", DispatchPaused = false, Version = 2, CreatedAt = DateTimeOffset.UtcNow }
            });
        }

        var friend = Member("固定私聊好友", Presence.Idle, "");
        var shown = new GroupViewModel("固定当前群", "群聊", Palette, [], new Channel()) { ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid() };
        var other = new GroupViewModel("固定右键群", "群聊", Palette, [], new Channel()) { ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid() };
        var direct = new GroupViewModel(friend.Name, "私聊", Palette, [], new Channel())
        {
            ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid(), IsDirect = true, DirectAgentId = friend.AgentId
        };
        direct.DirectPeer = friend;
        var shell = new MainWindowViewModel(new Info(),
            ContextMenuServiceProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)), admin,
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(Path.GetTempPath()));
        typeof(MainWindowViewModel).GetField("teamFriends", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(shell, new[] { friend });
        foreach (var group in new[] { shown, other }) shell.Groups.Add(group);
        shell.Groups.Add(direct);
        typeof(MainWindowViewModel).GetField("selectedGroup", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(shell, shown);
        var rail = new GroupRail { DataContext = shell };
        var groupEntry = shell.RailEntries.Single(entry => ReferenceEquals(entry.Group, other));
        var friendEntry = shell.RailEntries.Single(entry => entry.IsFriend);

        WithMenu(rail, groupEntry, menu =>
        {
            var detail = VisibleItem(menu, "查看详情");
            GroupViewModel? requested = null;
            shell.GroupDetailRequested += group => requested = group;
            Assert(detail.IsEnabled, "group entry lost 查看详情");
            Invoke(detail);
            Assert(ReferenceEquals(requested, other) && ReferenceEquals(shell.SelectedGroup, shown), "group 查看详情 opened the wrong group or switched the chat");
            var edit = VisibleItem(menu, "编辑群信息");
            Invoke(edit);
            Assert(shell.IsGroupSettingsOpen && shell.GroupSettings.Name == "固定右键群" && ReferenceEquals(shell.SelectedGroup, shown),
                "编辑群信息 edited the shown group or switched the chat");
            Assert(VisibleItemOrNull(menu, "编辑好友资料") is null, "a group entry offered 编辑好友资料");
        });
        shell.CloseGroupSettingsCommand.Execute(null);

        WithMenu(rail, friendEntry, menu =>
        {
            Assert(VisibleItemOrNull(menu, "编辑群信息") is null, "a friend entry offered 编辑群信息");
            var edit = VisibleItem(menu, "编辑好友资料");
            Assert(ReferenceEquals(edit.CommandParameter, friend), "friend entry passed the selected friend instead of the clicked friend");
            Invoke(edit);
            Assert(shell.IsEditFriendOpen && shell.EditFriend.AgentId == friend.AgentId, "right-clicking a friend edited another friend");
            Assert(ReferenceEquals(shell.SelectedGroup, shown), "friend menu unexpectedly switched the active conversation");
        });
        shell.CloseEditFriendCommand.Execute(null);

        WithMenu(rail, friendEntry, menu =>
        {
            var hide = VisibleItem(menu, "隐藏会话（保留历史）");
            Assert(ReferenceEquals(hide.CommandParameter, direct), "隐藏会话 did not target the friend's direct conversation");
            var detail = VisibleItem(menu, "查看详情");
            Invoke(detail);
            Assert(ReferenceEquals(shell.DetailMember, friend), "friend 查看详情 opened the wrong member");
        });
        shell.CloseMemberCommand.Execute(null);
        CheckDetailEditButton(shell, friend, output);
        CheckGroupDetailWindow(shell, other, output);
    }

    /// <summary>The friend detail overlay must offer editing the displayed friend without switching the chat.</summary>
    private static void CheckDetailEditButton(MainWindowViewModel shell, MemberViewModel friend, string? output)
    {
        shell.SelectedGroup = shell.Groups.Single(group => group.IsDirect && group.DirectAgentId == friend.AgentId);
        var shown = shell.SelectedGroup;
        var railDetails = new GroupRailDetails { DataContext = shell };
        var railWindow = Show(railDetails, 300, 520, "HarnessHub synthetic friend info action");
        try
        {
            Drain();
            var info = Descendants<Button>(railDetails).Single(button => AutomationProperties.GetName(button) == "查看好友信息");
            ((IInvokeProvider)new ButtonAutomationPeer(info).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(ReferenceEquals(shell.DetailMember, friend) && ReferenceEquals(shell.SelectedGroup, shown),
                "the title info action edited the friend or switched the active chat");
            Save(railDetails, output, "rail-friend-info-action.png");
        }
        finally { railWindow.Close(); Drain(); }
        var detail = new MemberDetailView { DataContext = shell };
        var window = Show(detail, 620, 720, "HarnessHub synthetic friend detail edit");
        try
        {
            Drain();
            var edit = Descendants<Button>(detail).Single(button => AutomationProperties.GetName(button) == "编辑好友资料");
            Assert(edit.IsVisible, "friend detail overlay lost the edit button");
            var editOrigin = edit.TranslatePoint(new Point(0, 0), detail);
            Assert(editOrigin.Y >= 104 && editOrigin.Y + edit.ActualHeight <= 150,
                $"detail edit button must sit below the 104 DIP banner inside the header strip (top={editOrigin.Y:0.#}, bottom={editOrigin.Y + edit.ActualHeight:0.#})");
            Assert(editOrigin.X > detail.ActualWidth * 0.6,
                $"detail edit button must sit on the right side of the header (x={editOrigin.X:0.#}, width={detail.ActualWidth:0.#})");
            var accentStrong = (Brush)Application.Current.FindResource("Brush.AccentStrong");
            var onAccent = (Brush)Application.Current.FindResource("Brush.OnAccent");
            Assert(Equals(edit.Background, accentStrong) && Equals(edit.Foreground, onAccent),
                "detail edit button did not use green theme accent colors (Brush.AccentStrong / Brush.OnAccent)");
            var editIcon = Descendants<HubIcon>(edit).SingleOrDefault(icon => string.Equals(icon.Kind, "Edit", StringComparison.OrdinalIgnoreCase));
            var editLabel = Descendants<TextBlock>(edit).SingleOrDefault(tb => tb.Text == "编辑好友");
            Assert(editIcon is not null && editLabel is not null,
                "detail edit button must contain an Edit HubIcon and the '编辑好友' label");
            var iconX = editIcon!.TranslatePoint(new Point(0, 0), edit).X;
            var labelX = editLabel!.TranslatePoint(new Point(0, 0), edit).X;
            Assert(iconX + editIcon.ActualWidth <= labelX + 0.5,
                $"detail edit icon must appear to the left of the text (iconRight={iconX + editIcon.ActualWidth:0.#}, labelLeft={labelX:0.#})");
            Save(detail, output, "member-detail-edit.png");

            foreach (var (palette, file) in new[] { ("Dark", "member-detail-edit-dark.png"), ("HighContrast", "member-detail-edit-hc.png") })
            {
                var dict = new ResourceDictionary { Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml") };
                Application.Current.Resources.MergedDictionaries.Add(dict);
                Drain();
                var themedAccent = (Brush)Application.Current.FindResource("Brush.AccentStrong");
                var themedOnAccent = (Brush)Application.Current.FindResource("Brush.OnAccent");
                Assert(Equals(edit.Background, themedAccent) && Equals(edit.Foreground, themedOnAccent),
                    $"detail edit button did not adapt theme brushes in {palette}");
                Save(detail, output, file);
                Application.Current.Resources.MergedDictionaries.Remove(dict);
                Drain();
            }

            var selectedBefore = shell.SelectedGroup;
            ((IInvokeProvider)new ButtonAutomationPeer(edit).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(shell.IsEditFriendOpen && shell.EditFriend.AgentId == friend.AgentId,
                "detail edit button did not target the displayed friend");
            Assert(ReferenceEquals(shell.SelectedGroup, selectedBefore), "detail edit button switched the active chat");
        }
        finally { shell.CloseEditFriendCommand.Execute(null); shell.CloseMemberCommand.Execute(null); window.Close(); Drain(); }
    }

    /// <summary>Right-clicking a row that is not selected leaves the selection (and the chat) alone.</summary>
    private static void CheckRightClickKeepsSelection()
    {
        var first = new GroupViewModel("固定选中群", "群聊", Palette, [], new Channel()) { ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid() };
        var second = new GroupViewModel("固定右键群", "群聊", Palette, [], new Channel()) { ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid() };
        var shell = Shell();
        shell.Groups.Add(first);
        shell.Groups.Add(second);
        typeof(MainWindowViewModel).GetField("selectedGroup", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(shell, first);
        var rail = new GroupRail { DataContext = shell, Width = 72 };
        var window = new Window
        {
            Content = rail, SizeToContent = SizeToContent.Width, Height = 520, ShowInTaskbar = false, ShowActivated = false
        };
        window.Show();
        try
        {
            Drain();
            var item = Descendants<ListBoxItem>(rail).First(row => row.IsVisible && row.DataContext is RailEntryViewModel entry && ReferenceEquals(entry.Group, second));
            var press = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right) { RoutedEvent = UIElement.PreviewMouseRightButtonDownEvent };
            item.RaiseEvent(press);
            press.RoutedEvent = UIElement.MouseRightButtonDownEvent;
            item.RaiseEvent(press);
            Drain();
            Assert(press.Handled && !item.IsSelected && ReferenceEquals(shell.SelectedGroup, first),
                "right-click selected the row and switched the chat");
        }
        finally { window.Close(); Drain(); }
    }

    private static void CheckGroupDetailWindow(MainWindowViewModel shell, GroupViewModel unopened, string? output)
    {
        var friends = Enumerable.Range(1, 10).Select(index => Member($"固定群友{index:00}", index == 3 ? Presence.Working : Presence.Idle, index == 3 ? "正在写测试" : "")).ToArray();
        var group = new GroupViewModel("固定详情群", "群聊", Palette, friends, new Channel()) { ProjectId = Guid.NewGuid(), TeamId = Guid.NewGuid() };
        var window = new GroupDetailWindow(group, shell, null) { ShowActivated = false };
        window.Show();
        try
        {
            Drain();
            var texts = Visible(window);
            var names = texts.Where(text => text.StartsWith("固定群友", StringComparison.Ordinal)).ToArray();
            Assert(texts.Contains("固定详情群") && texts.Contains("群聊 · 10 位好友 · 1 位在忙") && names.Length == 10,
                "group detail window lost its name, count or friend list");
            Save((FrameworkElement)window.Content, output, "group-detail-window.png");
        }
        finally { window.Close(); Drain(); }
    }

    private static MenuItem VisibleItem(ContextMenu menu, string header) =>
        menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, header) && item.Visibility == Visibility.Visible);

    private static MenuItem? VisibleItemOrNull(ContextMenu menu, string header) =>
        menu.Items.OfType<MenuItem>().FirstOrDefault(item => Equals(item.Header, header) && item.Visibility == Visibility.Visible);

    private static void Invoke(MenuItem item)
    {
        ((IInvokeProvider)new MenuItemAutomationPeer(item).GetPattern(PatternInterface.Invoke)!).Invoke();
        Drain();
    }

    private static void WithMenu(GroupRail rail, RailEntryViewModel entry, Action<ContextMenu> check)
    {
        var menu = (ContextMenu)rail.Resources["RailEntryMenu"];
        var shell = (MainWindowViewModel)rail.DataContext;
        var target = new Button { Content = "固定菜单目标", DataContext = entry, Tag = shell, ContextMenu = menu };
        var window = new Window { Content = target, Width = 280, Height = 140, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            menu.PlacementTarget = target;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
            Drain();
            check(menu);
        }
        finally { menu.IsOpen = false; window.Close(); Drain(); }
    }

    private static void Prepare(MainWindowViewModel shell, GroupViewModel group)
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(() => { shell.PrepareRailTip(group); frame.Continue = false; });
        Dispatcher.PushFrame(frame);
    }

    private static void WithTip(GroupRail rail, string key, object data, FrameworkElement anchor, Action<ToolTip> check)
    {
        var entry = data as RailEntryViewModel
            ?? (data is GroupViewModel group
                ? new RailEntryViewModel("tip", group: group)
                : new RailEntryViewModel("tip", friend: (MemberViewModel)data));
        anchor.DataContext = entry;

        // A ToolTip needs a presenter host to build its content. Callers that already show the anchor inside a
        // window keep that window; a detached anchor is hosted in a temporary synthetic window for the read.
        Window? host = null;
        if (!anchor.IsLoaded && anchor.Parent is null)
        {
            host = new Window
            {
                Content = anchor, Width = 140, Height = 140, ShowInTaskbar = false, ShowActivated = false,
                Title = "HarnessHub synthetic rail tip host"
            };
            host.Show();
            Drain();
        }

        var tip = (ToolTip)rail.Resources[key];
        tip.PlacementTarget = anchor;
        tip.IsOpen = true;
        try
        {
            Drain();
            check(tip);
        }
        finally
        {
            tip.IsOpen = false;
            host?.Close();
            Drain();
        }
    }

    private static string[] Visible(DependencyObject root) =>
        Descendants<TextBlock>(root).Where(block => block.IsVisible && !string.IsNullOrEmpty(block.Text)).Select(block => block.Text).ToArray();

    private static MainWindowViewModel Shell(params MemberViewModel[] friends)
    {
        var shell = new MainWindowViewModel(new Info(),
            ContextMenuServiceProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)), Admin(),
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(Path.GetTempPath()));
        if (friends.Length > 0)
        {
            typeof(MainWindowViewModel).GetField("teamFriends", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(shell, friends);
        }
        return shell;
    }

    private static IAdminService Admin() => ContextMenuServiceProxy.Make<IAdminService>((method, _) => method.Name switch
    {
        nameof(IAdminService.GetTeamConnectorsAsync) => Task.FromResult(new ConnectorsResult { Connectors = [] }),
        nameof(IAdminService.GetTeamRolesAsync) => Task.FromResult(new TeamRolesResult { Roles = [] }),
        nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult { Teams = [] }),
        _ => throw new NotSupportedException(method.Name)
    });

    private static ConversationBranchView Branch(Guid projectId, int ordinal, string title, bool active, int minutesAgo, long? tokens, int running = 0) => new()
    {
        BranchId = Guid.NewGuid(), ProjectId = projectId, Ordinal = ordinal, Title = title, TitleIsCustom = true, IsActive = active,
        MessageCount = 3 * ordinal, EstimatedTokens = tokens, CreatedAt = DateTimeOffset.UtcNow.AddDays(-1),
        LastActiveAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo), Version = 1,
        SessionSummary = new BranchSessionSummaryView { OpenMembers = running, RunningMembers = running, UnsupportedMembers = 0 }
    };

    private static MemberViewModel Member(string name, Presence presence, string status) =>
        new(name, "开发者", Colors.CadetBlue, Colors.SteelBlue, presence, status, []) { AgentId = Guid.NewGuid(), Version = 1, RoleKey = "developer" };

    private static MemberView View(string name, int activeRuns) => new()
    {
        AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid(), Name = name, Role = "developer", Responsibilities = "", Permissions = [],
        Archived = false, Version = 1, ActiveRunCount = activeRuns
    };

    private static void WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Drain();
            Thread.Sleep(10);
        }
    }

    private static Window Show(FrameworkElement view, double width, double height, string title)
    {
        var window = new Window
        {
            Content = view, Width = width, Height = height, ShowInTaskbar = false, ShowActivated = false, Title = title
        };
        window.Show();
        return window;
    }

    private static void Save(FrameworkElement? view, string? directory, string name)
    {
        if (directory is null || view is null) return;
        view.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(view.ActualWidth), (int)Math.Ceiling(view.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, name));
        encoder.Save(stream);
    }

    private static Rect Bounds(FrameworkElement element, Visual ancestor) =>
        element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T value) yield return value;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Info : IApplicationInfoQuery { public ApplicationInfo GetApplicationInfo() => new("Synthetic", "1.0"); }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
