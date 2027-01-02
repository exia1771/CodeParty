using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using Microsoft.Win32;

namespace HarnessHub.Client.Views.Shell;

public partial class EditFriendDialog : UserControl
{
    public EditFriendDialog()
    {
        InitializeComponent();
        IsEmbedded = false;
        ModelSettings.RefreshButton.Visibility = Visibility.Collapsed;
        ReceiverSettings.RefreshReceiversButton.Visibility = Visibility.Collapsed;
    }

    public event EventHandler? BackRequested;
    public event EventHandler? ResetRequested;
    public event EventHandler? CloseRequested;

    public bool IsEmbedded
    {
        get => ProfileTitle.Visibility == Visibility.Visible;
        set
        {
            ProfileTitle.Visibility = ProfileMove.Visibility = ProfileActionDivider.Visibility = CloseButton.Visibility =
                value ? Visibility.Visible : Visibility.Collapsed;
            if (value) ProfileHeader.ClearValue(HeightProperty);
            else ProfileHeader.Height = 48;
        }
    }

    public bool ShowBackButton
    {
        get => BackButton.Visibility == Visibility.Visible;
        set => BackButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    public bool HasChanges
    {
        get => ResetButton.Visibility == Visibility.Visible;
        set => ResetButton.Visibility = DirtyDot.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    public void FocusFirst()
    {
        if (PromptSheet.IsVisible)
        {
            ExpandedPromptBox.Focus();
            return;
        }

        ProfileScroll.ScrollToTop();
        NameBox.Focus();
    }

    private void OnBack(object sender, RoutedEventArgs args) => BackRequested?.Invoke(this, EventArgs.Empty);

    private void OnReset(object sender, RoutedEventArgs args) => ResetRequested?.Invoke(this, EventArgs.Empty);

    private void OnClose(object sender, RoutedEventArgs args) => CloseRequested?.Invoke(this, EventArgs.Empty);

    private void OnRoleConfirmationShown(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is true) ProfileScroll.ScrollToTop();
    }

    private void OnEditorKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape)
        {
            args.Handled = TryHandleEscape();
            return;
        }

        if (args.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control) return;
        args.Handled = true;
        if (args.IsRepeat) return;
        if (PromptSheet.IsVisible)
        {
            ClosePrompt(apply: true);
        }
        else if (SaveButton.Command is { } submit && submit.CanExecute(null))
        {
            submit.Execute(null);
        }
    }

    public bool TryHandleEscape()
    {
        if (ModelSettings.TryHandleEscape()) return true;
        if (ConversationReceiverSettings.ReceiverChoiceBox.IsDropDownOpen)
        {
            ConversationReceiverSettings.ReceiverChoiceBox.IsDropDownOpen = false;
            return true;
        }
        if (RoleBox.IsDropDownOpen)
        {
            RoleBox.IsDropDownOpen = false;
            return true;
        }

        if (!PromptSheet.IsVisible) return false;
        ClosePrompt(apply: false);
        return true;
    }

    private void OnExpandPrompt(object sender, RoutedEventArgs args)
    {
        if (PromptBox.DataContext is not EditFriendViewModel form) return;
        ExpandedPromptBox.Text = form.ExtraPrompt;
        ExpandedPromptBox.Select(PromptBox.SelectionStart, PromptBox.SelectionLength);
        form.IsExtraPromptExpanded = true;
        ExpandedPromptBox.Focus();
    }

    private void OnCancelPrompt(object sender, RoutedEventArgs args) => ClosePrompt(apply: false);

    private void OnApplyPrompt(object sender, RoutedEventArgs args) => ClosePrompt(apply: true);

    private void ClosePrompt(bool apply)
    {
        if (PromptBox.DataContext is not EditFriendViewModel { IsExtraPromptExpanded: true } form) return;
        if (apply) form.ExtraPrompt = ExpandedPromptBox.Text;
        form.IsExtraPromptExpanded = false;
        PromptBox.Focus();
        if (apply) PromptBox.Select(ExpandedPromptBox.SelectionStart, ExpandedPromptBox.SelectionLength);
        ExpandedPromptBox.Clear();
    }

    private async void OnPickAvatar(object sender, RoutedEventArgs eventArgs)
    {
        if (PickAvatarButton.DataContext is not EditFriendViewModel { CanPickAvatar: true, IsImporting: false } form)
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
