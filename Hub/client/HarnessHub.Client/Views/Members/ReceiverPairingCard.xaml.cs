using System.Windows;
using System.Windows.Controls;

namespace HarnessHub.Client.Views.Members;

public partial class ReceiverPairingCard : UserControl
{
    public ReceiverPairingCard() => InitializeComponent();

    internal event EventHandler? CloseRequested;

    internal void FocusFirst() => (CopyTokenButton.IsVisible ? CopyTokenButton : IssueTokenButton).Focus();

    private void OnCopyVisible(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (IsLoaded && args.NewValue is true) CopyTokenButton.Focus();
    }

    private void OnClose(object sender, RoutedEventArgs args) => CloseRequested?.Invoke(this, EventArgs.Empty);
}
