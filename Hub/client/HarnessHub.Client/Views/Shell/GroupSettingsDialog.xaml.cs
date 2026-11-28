using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels;
using Microsoft.Win32;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Shell;

public partial class GroupSettingsDialog : UserControl
{
    public GroupSettingsDialog()
    {
        InitializeComponent();
    }

    public void FocusFirst()
    {
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private async void OnPickAvatar(object sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is not MainWindowViewModel { GroupSettings: { CanPickAvatar: true, IsImporting: false } form })
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = Loc.T("Settings.0522"),
            Filter = Loc.T("Member.0610"),
            Multiselect = false,
            CheckFileExists = true
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        await form.PickAvatarAsync(dialog.FileName);
        PickAvatarButton.Focus();
    }

    private void OnBrowseFolder(object sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is not MainWindowViewModel { GroupSettings: { CanEditFolder: true } form })
        {
            return;
        }

        var dialog = new OpenFolderDialog { Title = Loc.T("Settings.0537"), Multiselect = false };
        if (!string.IsNullOrWhiteSpace(form.Folder) && System.IO.Directory.Exists(form.Folder))
        {
            dialog.InitialDirectory = form.Folder;
        }

        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
        {
            form.Folder = dialog.FolderName;
        }
    }
}
