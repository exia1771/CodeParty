using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using Microsoft.Win32;

namespace HarnessHub.Client.Views.Shell;

/// <summary>Friend rows and workspace editors shared by new conversations and invitations.</summary>
public partial class InviteFriendFields : ResourceDictionary
{
    public InviteFriendFields() => InitializeComponent();

    private static UserControl? Dialog(DependencyObject? element)
    {
        while (element is not null && element is not UserControl)
            element = VisualTreeHelper.GetParent(element);
        return element as UserControl;
    }

    private void OnChoose(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: FriendChoice { IsSelected: true } row } box
            || Dialog(box)?.FindName("WorkspaceList") is not ItemsControl list) return;
        list.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (list.ItemContainerGenerator.ContainerFromItem(row) is FrameworkElement { IsVisible: true } current)
                current.BringIntoView();
        });
    }

    private void OnResetWorkspace(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: FriendChoice row }) row.ResetWorkspace();
    }

    private void OnDeviceLabelLoaded(object sender, RoutedEventArgs e)
    {
        // The flyout includes the connector ID to disambiguate two installations on one host.
        if (sender is TextBlock label)
            label.Visibility = ItemsControl.ContainerFromElement(null, label) is ComboBoxItem ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnBrowseMemberWorkspace(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: FriendChoice { CanBrowseWorkspace: true, SelectedConnector: { } connector } choice } button
            || Dialog(button) is not { } dialog) return;

        // A modal folder picker can outlive the row when receivers or the dialog scope change.
        bool StillCurrent() => button.IsLoaded && button.DataContext == choice && choice.SelectedConnector == connector
            && choice.IsSelected && dialog.FindName("WorkspaceList") is ItemsControl list && list.Items.Contains(choice);

        var owner = Window.GetWindow(dialog);
        if (connector.IsLocalWindows)
        {
            var picker = new OpenFolderDialog { Title = Loc.F("Shell.0173", choice.Friend.Name), Multiselect = false };
            if (Directory.Exists(choice.WorkspacePath))
                picker.InitialDirectory = choice.WorkspacePath;
            else if (Directory.Exists(connector.DefaultWorkspace))
                picker.InitialDirectory = connector.DefaultWorkspace;

            if (picker.ShowDialog(owner) == true && StillCurrent())
                choice.WorkspacePath = picker.FolderName;
            return;
        }

        if (dialog.DataContext is not MainWindowViewModel main) return;
        var model = main.CreateRemoteDirectoryPicker(connector, choice.WorkspacePath);
        var window = new RemoteDirectoryPickerWindow(owner, model);
        if (window.ShowDialog() == true && !string.IsNullOrWhiteSpace(window.SelectedPath) && StillCurrent())
            choice.ApplyRemotePickedWorkspace(connector.ConnectorId, window.SelectedPath);
    }
}
