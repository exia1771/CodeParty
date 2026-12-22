using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HarnessHub.Client.Views.Shell;

public partial class FriendsDialog : UserControl
{
    public FriendsDialog()
    {
        InitializeComponent();
    }

    public void FocusFirst() => Body.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));

    private void OnMoreClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.IsOpen = true;
        menu.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private void OnNameBoxShown(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is TextBox box && box.IsVisible)
        {
            box.Focus();
            box.SelectAll();
        }
    }
}
