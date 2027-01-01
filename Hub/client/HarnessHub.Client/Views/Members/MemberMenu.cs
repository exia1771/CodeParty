using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Members;

/// <summary>
/// The friend avatar context menu shared across chat avatars, member lists and activity surfaces.
/// Built when the menu opens so the session state is current.
/// </summary>
public static class MemberMenu
{
    public static void Build(ContextMenu menu, GroupViewModel? group, MemberViewModel member, ICommand? openDetail = null,
        Action<bool>? restarted = null, Action? openModelPicker = null, Guid? sourceMessageId = null,
        bool includeConversationShortcuts = true, bool allowRemoval = true)
    {
        menu.Items.Clear();
        var currentMember = group?.FindCurrentMember(member);
        var resolved = currentMember ?? member;
        var chatView = ResolveChatView(menu.PlacementTarget);
        var notifyRestarted = restarted
            ?? (chatView is not null && chatView.IsObserving(group) ? chatView.NotifySessionFeedback : null);

        var failure = FindWorkspaceFailure(group, resolved);
        if (group is not null)
        {
            if (includeConversationShortcuts) AddActivityToggle(menu, chatView, group, resolved);
            AddSideQuestion(menu, group, resolved, sourceMessageId);
            AddWorkspaceFolderPicker(menu, group, failure);
            AddCloneAction(menu, group, resolved);
        }

        AddRestart(menu, group, resolved, failure, notifyRestarted);

        if (allowRemoval && group is not null && group.CanRemoveMember(resolved))
        {
            menu.Items.Add(new Separator());
            var removeItem = new MenuItem
            {
                Header = Loc.T("Chat.MenuRemoveFromGroup"),
                Icon = new HubIcon { Kind = "Close", Width = 14, Height = 14 },
                ToolTip = resolved.IsClone
                    ? Loc.F("Chat.MenuRemoveFromGroupCloneTip", resolved.Name)
                    : Loc.F("Chat.MenuRemoveFromGroupTip", resolved.Name, group.Name)
            };
            AutomationProperties.SetName(removeItem, Loc.F("Chat.0520", resolved.Name));
            removeItem.Click += async (_, _) =>
            {
                if (!group.CanRemoveMember(resolved)) return;
                var owner = menu.PlacementTarget is DependencyObject target ? Window.GetWindow(target) : null;
                var effect = resolved.IsClone ? Loc.T("Chat.0528") : Loc.T("Chat.MenuRemoveFromGroupConfirmBody");
                await Shell.ConfirmWindow.AskAsync(owner, new ConfirmRequest(
                    Loc.T("Chat.MenuRemoveFromGroup"),
                    Loc.F("Chat.0530", resolved.Name, group.Name, effect),
                    Loc.T("Chat.0531"),
                    () => group.RemoveMemberAsync(resolved),
                    Loc.T("Chat.0532")));
            };
            menu.Items.Add(removeItem);
        }
    }

    private static void AddRestart(ContextMenu menu, GroupViewModel? group, MemberViewModel member,
        WorkspaceFailureRow? failure, Action<bool>? notify)
    {
        var action = MemberSessionAction.For(group, member);
        var offlineClone = action.IsOfflineClone || (member.IsClone && !member.Receiver.IsLive);
        var tip = offlineClone ? action.RetryResumeReason : action.Reason;
        Func<bool>? run = null;
        // Prefer a fresh session. Offline clones must go through the Hub's reconnect capability.
        if (!offlineClone && action.CanRestart)
            run = action.Restart;
        else if (action.CanRetryResume && (!offlineClone || action.IsOfflineClone))
        {
            tip = action.RetryResumeReason;
            run = action.RetryResume;
        }
        else if (!offlineClone && group is { IsTaskConversation: false } && group.WorkspaceSessions?.IsBusy != true
            && failure is { CanRetryBranch: true })
        {
            tip = Loc.T("Work.0057");
            run = () =>
            {
                if (!group.WorkspaceFailures.Contains(failure) || !failure.CanRetryBranch) return false;
                failure.RetryCommand.Execute(null);
                return true;
            };
        }

        var restart = new MenuItem
        {
            Header = MemberSessionAction.Title, IsEnabled = run is not null, ToolTip = tip,
            Icon = new HubIcon { Kind = "Refresh", Width = 14, Height = 14 }
        };
        ToolTipService.SetShowOnDisabled(restart, true);
        AutomationProperties.SetName(restart, Loc.F("Member.0565", member.Name));
        AutomationProperties.SetHelpText(restart, tip ?? string.Empty);
        var branch = group?.Branches?.ViewedBranchId;
        var workspace = group?.WorkspaceSessions;
        restart.Click += (_, _) =>
        {
            if (run is null || group?.Branches?.ViewedBranchId != branch || group?.WorkspaceSessions != workspace
                || group?.FindCurrentMember(member) != member) return;
            var started = run();
            notify?.Invoke(started);
        };
        menu.Items.Add(restart);
    }

    private static void AddActivityToggle(ContextMenu menu, Chat.ChatView? chat, GroupViewModel group, MemberViewModel member)
    {
        if (chat?.MemberPanel is null || chat.FindMemberActivity(group, member)?.ActivityRow is not { } row) return;
        var branch = group.Branches?.ViewedBranchId;
        var anchor = menu.PlacementTarget;
        var item = new MenuItem
        {
            Header = Loc.T("Chat.Activity.JumpToBubble"),
            IsCheckable = true,
            IsChecked = chat.IsViewingMemberActivity(row)
        };
        void SetVisible(object sender, RoutedEventArgs args)
        {
            if (group.Branches?.ViewedBranchId == branch && chat.FindMemberActivity(group, member)?.ActivityRow == row)
                chat.SetMemberActivityVisible(row, item.IsChecked, anchor);
        }
        item.Checked += SetVisible;
        item.Unchecked += SetVisible;
        menu.Items.Add(item);
    }

    private static Chat.ChatView? ResolveChatView(DependencyObject? target)
    {
        var owner = target is not null ? Window.GetWindow(target) : null;
        for (var current = target; current is not null;
             current = VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current))
        {
            if (current is Chat.ChatView chat) return chat;
            if (current is Chat.ActivityOverflowView { FallbackHostWindow: { } host }) owner = host;
        }
        for (var window = owner; window is not null; window = window.Owner)
        {
            if (window is MainWindow main) return main.ChatView;
            if (window is Chat.ChatWindow conversation) return conversation.Chat;
        }
        return null;
    }

    private static void AddSideQuestion(ContextMenu menu, GroupViewModel group, MemberViewModel member, Guid? sourceMessageId)
    {
        if (group.Branches is not { CanStartSideQuestion: true, ViewedBranchId: { } source } branches
            || member.AgentId is null) return;

        var target = group.FindCurrentMember(member);
        var reason = target is null || target.ScopeBranchId is { } scope && scope != source
            ? Loc.T("Chat.SideQuestion.Unavailable") : null;
        var item = new MenuItem
        {
            Header = Loc.T("Chat.SideQuestion"), IsEnabled = reason is null, ToolTip = reason,
            Icon = new HubIcon { Kind = "Chat", Width = 14, Height = 14 }
        };
        ToolTipService.SetShowOnDisabled(item, true);
        AutomationProperties.SetHelpText(item, reason ?? string.Empty);
        item.Click += (_, _) =>
        {
            var chat = ResolveChatView(menu.PlacementTarget);
            var hostWindow = chat is null ? null : Window.GetWindow(chat);
            void Start()
            {
                if (branches != group.Branches || branches.ViewedBranchId != source || !branches.CanStartSideQuestion) return;
                if (target is null || group.FindCurrentMember(target) is not { } current) return;
                if (hostWindow is MainWindow { DataContext: MainWindowViewModel main } && !group.IsBranchView && !chat!.IsObserving(group))
                    main.OpenConversation(group);
                if (hostWindow is not null && chat?.IsObserving(group) == true)
                    Chat.ConversationBranchesWindow.CloseFor(branches, hostWindow);
                group.StartSideQuestion(current, source, sourceMessageId);
                if (chat?.IsObserving(group) == true)
                {
                    if (chat.DataContext is IChatHost host) host.HideMembersTile();
                    hostWindow?.Activate();
                    chat.FocusComposer();
                }
            }

            if (ManagementFor(menu.PlacementTarget) is { } settings) settings.RequestClose(Start);
            else Start();
        };
        menu.Items.Add(item);
    }

    internal static void AddCloneAction(ContextMenu menu, GroupViewModel? group, MemberViewModel member)
    {
        if (group is null || !group.CanCloneMember(member)) return;
        var item = new System.Windows.Controls.MenuItem { Header = Loc.T("Member.0567") };
        System.Windows.Automation.AutomationProperties.SetName(item, Loc.F("Member.0568", member.Name));
        item.Click += (_, _) =>
        {
            var owner = menu.PlacementTarget is System.Windows.DependencyObject target
                ? System.Windows.Window.GetWindow(target)
                : null;
            HarnessHub.Client.Views.Shell.CloneFriendWindow.Open(owner, group, member);
        };
        menu.Items.Add(item);
    }

    internal static void AddWorkspaceFolderPicker(ContextMenu menu, GroupViewModel group, WorkspaceFailureRow? failure)
    {
        if (failure is not { CanChooseFolder: true }) return;
        var item = new MenuItem
        {
            Header = Loc.T("Chat.0791"),
            IsEnabled = !failure.IsBusy,
            ToolTip = failure.Detail,
            Icon = new HubIcon { Kind = "Folder", Width = 14, Height = 14 }
        };
        item.Click += async (_, _) =>
        {
            if (menu.PlacementTarget is not DependencyObject target || failure.IsBusy) return;
            var owner = Window.GetWindow(target);
            await failure.RecoverChooseFolderAsync(
                (gateway, option, displayTarget, initialPath) =>
                    ConversationReceiverWindow.PickConnectorDirectory(owner, gateway, option, displayTarget, initialPath),
                CaptureHostScope(target, group));
        };
        menu.Items.Add(item);
    }

    internal static WorkspaceFailureRow? FindWorkspaceFailure(GroupViewModel? group, MemberViewModel? member)
    {
        if (group is null || member is null) return null;
        var current = group.FindCurrentMember(member);
        if (current is null) return null;
        return group.WorkspaceFailures.FirstOrDefault(item =>
            (current.MembershipId is { } mid && mid != Guid.Empty && item.MembershipId == mid)
            || ReferenceEquals(item.Member, current));
    }

    private static Shell.GroupSettingsDialog? ManagementFor(DependencyObject? target) =>
        target is not null && Window.GetWindow(target) is { } owner
        && Shell.PopupSurface.Find<Shell.GroupSettingsDialog>(owner) is { } settings && settings.IsAncestorOf(target)
            ? settings : null;

    internal static Func<bool>? CaptureHostScope(DependencyObject? target, GroupViewModel group)
    {
        if (target is null) return null;
        if (ManagementFor(target) is { DataContext: MainWindowViewModel main } settings)
        {
            var key = main.GroupSettings.Key;
            return () => settings.IsOpen && main.GroupSettings.Key == key && main.GroupSettings.Conversation == group;
        }
        for (var current = target; current is not null;
             current = VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current))
        {
            if (current is Chat.ActivityOverflowView overflow)
            {
                return () =>
                {
                    overflow.Dispatcher.VerifyAccess();
                    return ReferenceEquals(overflow.EffectiveGroup, group);
                };
            }
            if (current is Chat.ActivityDetailWindow detailWindow)
            {
                return () =>
                {
                    detailWindow.Dispatcher.VerifyAccess();
                    return detailWindow.IsLoaded;
                };
            }
            if (current is FrameworkElement { DataContext: IChatHost } hostElement)
            {
                return () =>
                {
                    hostElement.Dispatcher.VerifyAccess();
                    return hostElement.DataContext is IChatHost host && ReferenceEquals(host.SelectedGroup, group);
                };
            }
        }
        return null;
    }
}
