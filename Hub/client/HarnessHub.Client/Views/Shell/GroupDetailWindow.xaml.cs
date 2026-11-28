using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Members;

namespace HarnessHub.Client.Views.Shell;

/// <summary>
/// A group's detail window, opened from the rail's context menu (2026-11-07). Non-modal and owned by the main window;
/// the members come from <see cref="GroupViewModel.DetailMembers"/> (live when the group is open, read on demand
/// otherwise). "编辑群信息…" opens the group form for this group without switching the chat.
/// </summary>
public partial class GroupDetailWindow : Window
{
    private readonly MainWindowViewModel? shell;
    private bool handingOffToEditor;

    public GroupDetailWindow(GroupViewModel group, MainWindowViewModel? shell, Window? owner)
    {
        InitializeComponent();
        this.shell = shell;
        DataContext = group;
        if (owner is { IsLoaded: true })
        {
            Owner = owner;
            ShowActivated = owner.ShowActivated;
        }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        EditButton.Visibility = shell is not null && shell.OpenGroupSettingsCommand.CanExecute(group) ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) => CloseButton.Focus();
    }

    public GroupViewModel Group => (GroupViewModel)DataContext;

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel && !handingOffToEditor) OwnedWindowFocus.ReturnToOwner(this);
    }

    private void OnMemberMenuOpened(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu { PlacementTarget: FrameworkElement { DataContext: MemberViewModel member } } menu)
            return;
        Members.MemberMenu.Build(menu, Group, member, shell?.OpenMemberCommand ?? Group.OpenMemberCommand);
    }

    private void OnEdit(object sender, RoutedEventArgs args)
    {
        if (shell is null || !shell.OpenGroupSettingsCommand.CanExecute(Group)) return;
        handingOffToEditor = true;
        shell.OpenGroupSettingsCommand.Execute(Group);
        // Hand over to the editor without re-activating the main window behind it.
        Close();
    }

    private void OnClose(object sender, RoutedEventArgs args) => Close();
}
