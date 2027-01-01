using System.Windows;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.Views.Chat;

public partial class ChatView
{
    // The toolbar shows the entire panel. An avatar shortcut additionally targets a particular row.
    private ActivityRowViewModel? viewedActivityRow;

    internal bool IsViewingMemberActivity(ActivityRowViewModel row) =>
        DataContext is IChatHost { IsMembersTileVisible: true } && IsMembersPageVisible
        && (viewedActivityRow is null || viewedActivityRow == row);

    internal void SetMemberActivityVisible(ActivityRowViewModel row, bool visible, UIElement? anchor)
    {
        if (DataContext is not IChatHost host || MemberPanel is not { } panel || ObservedGroup is not { } group) return;
        if (!visible)
        {
            if (!IsViewingMemberActivity(row)) return;
            host.HideMembersTile();
            if (anchor is { IsVisible: true, Focusable: true }) anchor.Focus();
            else MembersAndTasksButton.Focus();
            return;
        }

        ListFilterPopup.IsOpen = false;
        SearchPalette.Close(restoreFocus: false);
        host.ShowMembersTile();
        panel.ShowMembers(restoreFocus: false, animate: false);
        viewedActivityRow = row;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (IsLoaded && MemberPanel == panel && panel.EffectiveGroup == group
                && viewedActivityRow == row && IsViewingMemberActivity(row))
                panel.FocusMember(row);
        });
    }
}
