using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels.Settings;

namespace HarnessHub.Client.Views.Settings;

public partial class ReceiverMemoryContentWindow : Window
{
    private readonly ReceiverMemoryViewerViewModel viewModel;

    public ReceiverMemoryContentWindow(ReceiverMemoryViewerViewModel viewModel)
    {
        InitializeComponent();
        AppLocalization.Current.SyncWindowLanguage(this);
        this.viewModel = viewModel;
        DataContext = viewModel;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel)
            OwnedWindowFocus.ReturnToTarget(this, Owner);
    }

    protected override void OnClosed(EventArgs e)
    {
        viewModel.ReleaseAndClose();
        base.OnClosed(e);
    }
}
