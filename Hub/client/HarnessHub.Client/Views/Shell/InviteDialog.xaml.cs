using System.IO;
using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels;
using Microsoft.Win32;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Shell;

public partial class InviteDialog : UserControl
{
    public InviteDialog()
    {
        InitializeComponent();
    }

    public void FocusFirst() => CancelButton.Focus();

    private void OnBrowseMemberWorkspace(object sender, RoutedEventArgs eventArgs)
    {
        if (sender is not FrameworkElement { DataContext: FriendChoice { CanBrowseWorkspace: true, SelectedConnector: { } connector } choice })
        {
            return;
        }

        if (connector.IsLocalWindows)
        {
            var dialog = new OpenFolderDialog { Title = Loc.F("Shell.0173", choice.Friend.Name), Multiselect = false };
            if (!string.IsNullOrWhiteSpace(choice.WorkspacePath) && Directory.Exists(choice.WorkspacePath))
            {
                dialog.InitialDirectory = choice.WorkspacePath;
            }
            else if (!string.IsNullOrWhiteSpace(connector.DefaultWorkspace) && Directory.Exists(connector.DefaultWorkspace))
            {
                dialog.InitialDirectory = connector.DefaultWorkspace;
            }

            if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            {
                choice.WorkspacePath = dialog.FolderName;
            }

            return;
        }

        if (DataContext is not MainWindowViewModel main)
        {
            return;
        }

        var picker = main.CreateRemoteDirectoryPicker(connector, choice.WorkspacePath);
        var window = new RemoteDirectoryPickerWindow(Window.GetWindow(this), picker);
        if (window.ShowDialog() == true && !string.IsNullOrWhiteSpace(window.SelectedPath))
        {
            choice.ApplyRemotePickedWorkspace(connector.ConnectorId, window.SelectedPath);
        }
    }
}
