using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels.Members;

namespace HarnessHub.Client.Views.Members;

public partial class FriendReceiversPanel : UserControl
{
    private ReceiverPairingWindow? pairingWindow;
    public FriendReceiversPanel() => InitializeComponent();

    private void OnOpenPairingClick(object sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is not FriendReceiversViewModel viewModel)
        {
            return;
        }

        if (pairingWindow is { } existing)
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        if (viewModel.CreatePairingViewModel() is not { } pairing)
        {
            return;
        }

        var window = new ReceiverPairingWindow(Window.GetWindow(this), pairing);
        pairingWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(pairingWindow, window)) pairingWindow = null;
            _ = viewModel.PairingClosedAsync(pairing);
        };
        window.Show();
    }
}
