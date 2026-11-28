using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels;
using Microsoft.Win32;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Shell;

public partial class EditFriendDialog : UserControl
{
    public EditFriendDialog()
    {
        InitializeComponent();
    }

    public void FocusFirst() => NameBox.Focus();

    /// <summary>The picker belongs to the view; the form only receives the chosen path and does the rest off the UI thread.</summary>
    private async void OnPickAvatar(object sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is not MainWindowViewModel { EditFriend: { CanPickAvatar: true, IsImporting: false } form })
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = Loc.T("Member.0601"),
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
}
