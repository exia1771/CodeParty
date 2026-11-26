using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels;
using Microsoft.Win32;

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
            Title = "选择头像图片",
            Filter = "图片（PNG、JPEG）|*.png;*.jpg;*.jpeg|所有文件|*.*",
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
