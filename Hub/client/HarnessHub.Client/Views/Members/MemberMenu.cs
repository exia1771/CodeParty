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
/// The friend avatar context menu shared by the overview dock and the input-area activity pills
/// (2026-11-10 一期：“将右下角头像功能也同步到这里保持一致”): 查看详情 / 模型 / 重开原生会话 + 真实会话状态.
/// Built when the menu opens so the session state is current.
/// </summary>
public static class MemberMenu
{
    public static void Build(ContextMenu menu, GroupViewModel? group, MemberViewModel member, ICommand? openDetail,
        Action<bool>? restarted = null, Action? openModelPicker = null, IChatHost? host = null, Guid? sourceMessageId = null,
        bool includeConversationShortcuts = true)
    {
        menu.Items.Clear();
        var currentMember = group?.FindCurrentMember(member);
        var resolved = currentMember ?? member;
        var chatView = ResolveChatView(menu.PlacementTarget);
        var notifyRestarted = restarted
            ?? (chatView is not null && chatView.IsObserving(group) ? chatView.NotifySessionFeedback : null);

        menu.Items.Add(new MenuItem
        {
            Header = Loc.T("Member.0564"), Command = openDetail, CommandParameter = resolved,
            Icon = new HubIcon { Kind = "Person", Width = 14, Height = 14 }
        });

        var failure = FindWorkspaceFailure(group, resolved);
        if (group is not null)
        {
            if (includeConversationShortcuts) AddJumpToActivity(menu, group, resolved);
            AddSideQuestion(menu, group, resolved, sourceMessageId);
            if (includeConversationShortcuts) AddModelPicker(menu, group, resolved, openModelPicker);
            AddReceiverPicker(menu, group, resolved, failure);
            AddWorkspaceFolderPicker(menu, group, failure);
            if (includeConversationShortcuts) AddBrowserSitesAction(menu, group, resolved);
            AddCloneAction(menu, group, resolved);
        }

        var action = MemberSessionAction.For(group, resolved);
        // The failed-workspace fallback starts a fresh native session. An offline
        // clone can only be restarted through the Hub's explicit reconnect capability.
        var offlineClone = action.IsOfflineClone || (resolved.IsClone && !resolved.Receiver.IsLive);
        var useFailureRetry = !offlineClone && !action.CanRetryResume && failure is { HasReceiptFailure: true, CanRetry: true };
        var retryTip = !offlineClone && failure is { HasReceiptFailure: true } ? failure.AccessibleText : action.RetryResumeReason;
        var retryResume = new MenuItem
        {
            Header = MemberSessionAction.RetryResumeTitle,
            IsEnabled = action.CanRetryResume || (useFailureRetry && failure!.RetryCommand.CanExecute(null)),
            ToolTip = retryTip,
            Icon = new HubIcon { Kind = "Refresh", Width = 14, Height = 14 }
        };
        ToolTipService.SetShowOnDisabled(retryResume, true);
        AutomationProperties.SetName(retryResume, Loc.F("Member.0565", resolved.Name));
        AutomationProperties.SetHelpText(retryResume, retryTip ?? string.Empty);
        retryResume.Click += (_, _) =>
        {
            if (action.CanRetryResume)
            {
                var started = action.RetryResume();
                notifyRestarted?.Invoke(started);
            }
            else if (useFailureRetry && failure!.RetryCommand.CanExecute(null))
            {
                failure.RetryCommand.Execute(null);
                notifyRestarted?.Invoke(true);
            }
        };
        menu.Items.Add(retryResume);

        var restart = new MenuItem
        {
            Header = MemberSessionAction.Title, IsEnabled = action.CanRestart, ToolTip = action.Reason,
            Icon = new HubIcon { Kind = "Refresh", Width = 14, Height = 14 }
        };
        ToolTipService.SetShowOnDisabled(restart, true);
        AutomationProperties.SetHelpText(restart, action.Reason ?? string.Empty);
        restart.Click += (_, _) =>
        {
            var started = action.Restart();
            notifyRestarted?.Invoke(started);
        };
        menu.Items.Add(restart);

        var resolvedHost = host ?? ResolveChatHost(menu.PlacementTarget);
        var canRemoveFromGroup = group is not null && group.CanRemoveMember(resolved);
        var isLiveParticipant = group is not null
            && (currentMember is not null
                || ReferenceEquals(group.DirectFriend, resolved)
                || (group.IsDirect && resolved.AgentId is { } directId && group.DirectAgentId == directId));
        var canDeleteFriend = (group is null || (!group.IsTaskConversation && isLiveParticipant))
            && !resolved.IsClone
            && resolved.AgentId is not null
            && resolvedHost?.CanDeleteFriend(resolved) == true;
        if (canRemoveFromGroup || canDeleteFriend)
        {
            menu.Items.Add(new Separator());
            if (canRemoveFromGroup)
            {
                var removeItem = new MenuItem
                {
                    Header = Loc.T("Chat.MenuRemoveFromGroup"),
                    Icon = new HubIcon { Kind = "Close", Width = 14, Height = 14 },
                    ToolTip = resolved.IsClone
                        ? Loc.F("Chat.MenuRemoveFromGroupCloneTip", resolved.Name)
                        : Loc.F("Chat.MenuRemoveFromGroupTip", resolved.Name, group!.Name)
                };
                AutomationProperties.SetName(removeItem, Loc.F("Chat.0520", resolved.Name));
                removeItem.Click += async (_, _) =>
                {
                    if (!group!.CanRemoveMember(resolved)) return;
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

            if (canDeleteFriend)
            {
                var deleteItem = new MenuItem
                {
                    Header = Loc.T("Member.MenuDeleteFriendGlobal"),
                    Icon = new HubIcon { Kind = "Trash", Width = 14, Height = 14 },
                    ToolTip = Loc.T("Shell.0090") + Loc.T("Shell.0091")
                };
                deleteItem.SetResourceReference(Control.ForegroundProperty, "Brush.Danger");
                AutomationProperties.SetName(deleteItem, Loc.F("Member.0516", resolved.Name));
                deleteItem.Click += (_, _) =>
                {
                    if (resolvedHost!.CanDeleteFriend(resolved))
                    {
                        resolvedHost.RequestDeleteFriend(resolved);
                    }
                };
                menu.Items.Add(deleteItem);
            }
        }
    }

    private static void AddJumpToActivity(ContextMenu menu, GroupViewModel group, MemberViewModel member)
    {
        var chat = ResolveChatView(menu.PlacementTarget);
        if (chat?.FindMemberActivity(group, member) is null) return;

        var branch = group.Branches?.ViewedBranchId;
        var item = new MenuItem
        {
            Header = Loc.T("Chat.Activity.JumpToBubble"),
            Icon = new HubIcon { Kind = "JumpToEnd", Width = 14, Height = 14 }
        };
        item.Click += async (_, _) =>
        {
            if (group.Branches?.ViewedBranchId == branch)
                await chat.JumpToMemberActivityAsync(group, member);
        };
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
        var reason = member.ScopeBranchId.HasValue || target?.ScopeBranchId is not null
            ? Loc.T("Chat.SideQuestion.BranchOnly")
            : target is null ? Loc.T("Chat.SideQuestion.Unavailable") : null;
        var item = new MenuItem
        {
            Header = Loc.T("Chat.SideQuestion"), IsEnabled = reason is null, ToolTip = reason,
            Icon = new HubIcon { Kind = "Chat", Width = 14, Height = 14 }
        };
        ToolTipService.SetShowOnDisabled(item, true);
        AutomationProperties.SetHelpText(item, reason ?? string.Empty);
        var owner = menu.PlacementTarget is DependencyObject placement ? Window.GetWindow(placement) : null;
        item.Click += (_, _) =>
        {
            if (branches != group.Branches || branches.ViewedBranchId != source || !branches.CanStartSideQuestion) return;
            Chat.SideQuestionWindow.Open(owner, branches, target ?? member, source, sourceMessageId);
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

    internal static void AddModelPicker(ContextMenu menu, GroupViewModel group, MemberViewModel member, Action? open = null)
    {
        var resolved = group.ResolveCurrentMember(member);
        if (group.GetMemberModelPicker(resolved) is not { } picker) return;
        var entry = new MenuItem { Header = Loc.T("Chat.0345") };
        AutomationProperties.SetName(entry, picker.MenuAccessibleName);
        entry.Click += (_, _) =>
        {
            if (open is not null)
                open();
            else if (ResolveChatView(menu.PlacementTarget) is { } chat && chat.IsObserving(group))
                chat.OpenModelPickerPopup(resolved);
            else if (menu.PlacementTarget is FrameworkElement target && Window.GetWindow(target) is { } owner)
                Chat.ModelPickerPopupHost.OpenForMember(owner, group, resolved, target);
        };
        menu.Items.Add(entry);
    }

    internal static void AddReceiverPicker(ContextMenu menu, GroupViewModel group, MemberViewModel member, WorkspaceFailureRow? failure = null)
    {
        if (group.Branches?.CanConfigureReceiver(member) != true) return;
        var locked = group.ReceiversLocked;
        var entry = new MenuItem
        {
            Header = locked ? Loc.T("Member.0569") : Loc.T("Member.0486"),
            Icon = new HubIcon { Kind = "Link", Width = 14, Height = 14 }
        };
        AutomationProperties.SetName(entry, locked
            ? Loc.F("Member.0570", member.Name)
            : Loc.F("Member.0571", member.Name));
        entry.Click += (_, _) =>
        {
            if (menu.PlacementTarget is not FrameworkElement target || Window.GetWindow(target) is not { } owner) return;
            var hostScope = CaptureHostScope(target, group);
            var model = failure?.CreateRecoveryPicker(hostScope) ?? group.Branches?.CreateReceiverPicker(member);
            if (model is not null)
                ConversationReceiverWindow.Open(owner, model);
        };
        menu.Items.Add(entry);
    }

    internal static void AddBrowserSitesAction(ContextMenu menu, GroupViewModel group, MemberViewModel member)
    {
        if (group.Branches?.CanConfigureBrowserSites(member) != true) return;
        var entry = new MenuItem
        {
            Header = Loc.T("Preview.0266"),
            Icon = new HubIcon { Kind = "Globe", Width = 14, Height = 14 }
        };
        AutomationProperties.SetName(entry, Loc.F("Preview.0267", member.Name));
        entry.Click += (_, _) =>
        {
            if (menu.PlacementTarget is FrameworkElement target && Window.GetWindow(target) is { } owner
                && group.Branches?.CreateBrowserSites(member) is { } model)
                BrowserSitesWindow.Open(owner, model);
        };
        menu.Items.Add(entry);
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

    internal static Func<bool>? CaptureHostScope(DependencyObject? target, GroupViewModel group)
    {
        if (target is null) return null;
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

    private static IChatHost? ResolveChatHost(DependencyObject? target)
    {
        for (var current = target; current is not null;
             current = VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current))
        {
            if (current is FrameworkElement { DataContext: IChatHost host }) return host;
            if (current is Chat.ActivityOverflowView { EffectiveHost: IChatHost overflowHost }) return overflowHost;
        }
        return null;
    }

}
