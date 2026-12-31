using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels;

namespace HarnessHub.Client.Views.Members;

public partial class FriendReceiversPanel : UserControl
{
    private ReceiverPairingWindow? pairingWindow;
    internal event Action<ReceiverPairingViewModel>? PairingRequested;

    public FriendReceiversPanel()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            DetachConfirm(e.OldValue);
            if (IsLoaded) AttachConfirm();
        };
        Loaded += (_, _) => AttachConfirm();
        Unloaded += (_, _) => DetachConfirm(DataContext);
    }

    private void AttachConfirm()
    {
        if (DataContext is FriendReceiversViewModel viewModel)
            viewModel.ConfirmDelete ??= ConfirmDelete;
    }

    private void DetachConfirm(object? data)
    {
        if (data is FriendReceiversViewModel vm && vm.ConfirmDelete == ConfirmDelete)
            vm.ConfirmDelete = null;
    }

    private Task<bool> ConfirmDelete(ConfirmRequest request) =>
        Shell.ConfirmWindow.AskAsync(Window.GetWindow(this), request);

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

        if (PairingRequested is { } showEmbedded)
        {
            showEmbedded(pairing);
            return;
        }

        // Editors owned by a detached chat keep a resizable window with the same card.
        var window = new ReceiverPairingWindow(Window.GetWindow(this), pairing);
        pairingWindow = window;
        // The popup can change friends without closing the main window that owns this token window.
        void OnPairingChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (pairing.IsDisposed && window.IsVisible) window.Close();
        }
        pairing.PropertyChanged += OnPairingChanged;
        window.Closed += (_, _) =>
        {
            pairing.PropertyChanged -= OnPairingChanged;
            if (ReferenceEquals(pairingWindow, window)) pairingWindow = null;
            _ = viewModel.PairingClosedAsync(pairing);
        };
        window.Show();
    }
}
