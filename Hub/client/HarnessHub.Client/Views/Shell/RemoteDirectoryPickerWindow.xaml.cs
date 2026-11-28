using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.ViewModels;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.Views.Shell;

public partial class RemoteDirectoryPickerWindow : Window
{
    private readonly RemoteDirectoryPickerViewModel model;

    public RemoteDirectoryPickerWindow(Window? owner, RemoteDirectoryPickerViewModel model)
    {
        InitializeComponent();
        this.model = model;
        DataContext = model;
        if (owner is not null && owner.IsLoaded)
        {
            Owner = owner;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        Loaded += (_, _) => _ = model.LoadAsync();
        Closed += (_, _) => model.Dispose();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel) OwnedWindowFocus.ReturnToOwner(this);
    }

    public string? SelectedPath { get; private set; }

    private void OnConfirmClick(object sender, RoutedEventArgs args)
    {
        if (!model.CanConfirm)
        {
            return;
        }

        SelectedPath = model.ChosenFullPath;
        DialogResult = true;
        Close();
    }

    private void OnDirectoryDoubleClick(object sender, MouseButtonEventArgs args)
    {
        if (DirectoryList.SelectedItem is ReceiverDirectoryEntry entry)
        {
            _ = model.EnterEntryAsync(entry);
        }
    }

    private void OnDirectoryKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter && DirectoryList.SelectedItem is ReceiverDirectoryEntry entry)
        {
            args.Handled = true;
            _ = model.EnterEntryAsync(entry);
        }
    }

    private void OnAddressPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter)
        {
            // Intercept before ConfirmButton (IsDefault=True) so Enter navigates to the typed/pasted path.
            args.Handled = true;
            _ = model.NavigateToAddressAsync();
            return;
        }

        if (args.Key == Key.Escape && model.RevertAddressInput())
        {
            args.Handled = true;
        }
    }
}
