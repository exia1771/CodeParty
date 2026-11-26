using System.Windows;
using HarnessHub.Client.ViewModels;

namespace HarnessHub.Client.Views.Shell;

/// <summary>
/// A group's detail window, opened from the rail's context menu (2026-11-07). Non-modal and owned by the main window;
/// the members come from <see cref="GroupViewModel.DetailMembers"/> (live when the group is open, read on demand
/// otherwise). "编辑群信息…" opens the group form for this group without switching the chat.
/// </summary>
public partial class GroupDetailWindow : Window
{
    private readonly MainWindowViewModel? shell;

    public GroupDetailWindow(GroupViewModel group, MainWindowViewModel? shell, Window? owner)
    {
        InitializeComponent();
        this.shell = shell;
        DataContext = group;
        if (owner is { IsLoaded: true }) Owner = owner;
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        EditButton.Visibility = shell is not null && shell.OpenGroupSettingsCommand.CanExecute(group) ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) => CloseButton.Focus();
    }

    public GroupViewModel Group => (GroupViewModel)DataContext;

    private void OnEdit(object sender, RoutedEventArgs args)
    {
        if (shell is null || !shell.OpenGroupSettingsCommand.CanExecute(Group)) return;
        shell.OpenGroupSettingsCommand.Execute(Group);
        // Hand over to the editor without re-activating the main window behind it.
        Close();
    }

    private void OnClose(object sender, RoutedEventArgs args) => Close();
}
