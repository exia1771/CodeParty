using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.ViewModels;

namespace HarnessHub.Client.Views.Shell;

public partial class FriendAddPopup : UserControl
{
    private IInputElement? previousFocus;

    public FriendAddPopup()
    {
        InitializeComponent();
        Motion.AttachDialog(this, Card);
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                previousFocus = Keyboard.FocusedElement;
                Dispatcher.BeginInvoke(DispatcherPriority.Input, FocusFirst);
            }
            else
            {
                var target = previousFocus;
                previousFocus = null;
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    if (!IsVisible && target is UIElement { IsVisible: true, IsEnabled: true } element) element.Focus();
                });
            }
        };
    }

    internal void FocusFirst()
    {
        if (!IsVisible) return;
        var box = CredentialNameBox.IsVisible ? CredentialNameBox : FriendNameBox;
        box.Focus();
        box.SelectAll();
    }

    private void OnCopyVisible(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is true) CopyButton.Focus();
    }

    private void OnClose(object sender, RoutedEventArgs args) => Dismiss();

    internal void Dismiss()
    {
        if (RoleBox.IsDropDownOpen) RoleBox.IsDropDownOpen = false;
        else if (DataContext is MainWindowViewModel { AddFriend.IsBusy: false } shell) shell.Discover.CancelAdd();
    }
}
