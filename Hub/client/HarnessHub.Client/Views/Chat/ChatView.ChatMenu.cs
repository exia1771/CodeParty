using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Overview;
using HarnessHub.Client.Views.Shell;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// The chat area's own context menu (2026-11-10 一期 R10：“增加聊天区域右键上下文，1. 清除聊天记录，2. 清除当前所有当前分支下连接好友的
/// 上下文(也就是全部重开会话)，3. 弹出当前窗口”). A message's own menu still wins when right-clicking a message.
/// </summary>
public partial class ChatView
{
    private void OnChatMenuOpening(object sender, ContextMenuEventArgs args)
    {
        // Right-clicking a message opens that message's menu; only build ours when it is the one opening.
        if (FindMenuOwner(args.OriginalSource as DependencyObject) is { } owner && !ReferenceEquals(owner, MessageHistory)) return;
        BuildChatMenu();
    }

    private static FrameworkElement? FindMenuOwner(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is FrameworkElement { ContextMenu: not null } element) return element;
            node = node is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        return null;
    }

    private void BuildChatMenu()
    {
        ChatMenu.Items.Clear();
        var group = ObservedGroup;
        var canManage = group is { ProjectId: not null, CanManageConversation: true };

        var popOut = Item("在新窗口打开", "PopOut", group is not null && MessageHistory.PopOutCommand?.CanExecute(group) == true,
            () => MessageHistory.PopOutCommand?.Execute(group));
        ChatMenu.Items.Add(popOut);

        var branchId = group?.Branches is { IsSupported: true, ViewedBranchId: { } viewed } ? viewed : (Guid?)null;
        var clear = Item("清除聊天记录", "Trash", canManage && branchId is not null, () => _ = ClearHistoryAsync(group!, branchId!.Value));
        clear.SetResourceReference(Control.ForegroundProperty, "Brush.Danger");
        if (branchId is null) clear.ToolTip = "这个会话不支持清除聊天记录";
        ToolTipService.SetShowOnDisabled(clear, true);
        ChatMenu.Items.Add(clear);

        var friends = group?.Members.Where(member => MemberSessionAction.For(group, member).CanRestart).ToArray() ?? [];
        var reopen = Item("清除所有好友的上下文", "Refresh", canManage && friends.Length > 0 && branchId is not null, () => _ = ReopenAllAsync(group!, branchId!.Value));
        reopen.SetResourceReference(Control.ForegroundProperty, "Brush.Danger");
        if (friends.Length == 0) reopen.ToolTip = "这个会话里没有可以重开的好友会话";
        ToolTipService.SetShowOnDisabled(reopen, true);
        ChatMenu.Items.Add(reopen);

    }

    /// <summary>The simplified approval card's copy button (R8): the command text as shown.</summary>
    private void OnCopyApprovalCommand(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: ViewModels.Chat.InteractionCardViewModel card } && card.HasActionCommandText)
            Presentation.ClipboardText.TrySet(card.ActionCommandText);
    }

    private static MenuItem Item(string header, string icon, bool enabled, Action action)
    {
        var item = new MenuItem { Header = header, IsEnabled = enabled, Icon = new HubIcon { Kind = icon, Width = 14, Height = 14 } };
        item.Click += (_, _) => action();
        return item;
    }

    private async Task ClearHistoryAsync(GroupViewModel group, Guid branchId)
    {
        if (group.Branches is not { } branches) return;
        var title = branches.TitleOf(branchId) is { } branch ? $"「{branch}」" : "这个会话";
        await ConfirmWindow.AskAsync(Window.GetWindow(this), new ViewModels.ConfirmRequest(
            "清除聊天记录", $"清除{title}的全部聊天记录？清除后好友和搜索都看不到这些记录，这个操作不能撤销。", "清除",
            () => branches.ClearHistoryAsync(branchId), "正在清除…"));
    }

    /// <summary>Restarts every friend's native session in the viewed branch with a fresh context (C5 batch command).</summary>
    private async Task ReopenAllAsync(GroupViewModel group, Guid branchId)
    {
        if (group.Branches is not { } branches) return;
        var count = group.Members.Count(member => MemberSessionAction.For(group, member).CanRestart);
        await ConfirmWindow.AskAsync(Window.GetWindow(this), new ViewModels.ConfirmRequest(
            "清除所有好友的上下文", $"为这个会话里的 {count} 位好友重开原生会话？他们会从空白上下文开始，聊天记录保留。", "全部重开",
            () => branches.ReopenAllSessionsAsync(branchId), "正在重开…"));
    }
}
