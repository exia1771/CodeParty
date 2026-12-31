using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.ViewModels.Members;

namespace HarnessHub.Client.Views.Members;

public partial class ReceiverPairingWindow : Window
{
    private readonly ReceiverPairingViewModel model;

    public ReceiverPairingWindow(Window? owner, ReceiverPairingViewModel model)
    {
        InitializeComponent();
        this.model = model;
        DataContext = model;
        WindowDrag.SetIsEnabled(PairingCard.Header, true);
        PairingCard.MinimizeButton.Visibility = Visibility.Visible;
        PairingCard.CloseRequested += (_, _) => Close();
        PairingCard.IssuedTokenCard.IsVisibleChanged += (_, args) =>
        {
            if (IsLoaded && args.NewValue is true && WindowState == WindowState.Normal && Height < 340) Height = 340;
        };
        Loaded += (_, _) => PairingCard.FocusFirst();
        if (owner is not null && owner.IsLoaded)
        {
            Owner = owner;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        Closing += OnClosing;
        Closed += (_, _) => model.Dispose();
    }

    private void OnClosing(object? sender, CancelEventArgs args)
    {
        if (model.IsBusy)
        {
            args.Cancel = true;
            return;
        }
        OwnedWindowFocus.ReturnToOwner(this);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape)
        {
            e.Handled = true;
            if (!model.IsBusy) Close();
        }
    }
}
