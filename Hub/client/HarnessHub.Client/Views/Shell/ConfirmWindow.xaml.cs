using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Shell;

/// <summary>
/// The popup confirmation window every confirmation uses (2026-11-06 user rule: confirmations are popup windows, never
/// inline). Modal over its owner; the request's submit runs on 确认 and decides: null closes the window as confirmed, a
/// message stays in the window. It cannot be closed while the submit runs, so nothing is half-confirmed.
/// </summary>
public partial class ConfirmWindow : Window
{
    private readonly DeleteConfirmViewModel model;
    private readonly ConfirmRequest request;
    private bool succeeded;

    /// <summary>Tests (and anything without a desktop) replace the modal presentation; production shows the window.</summary>
    public static Func<ConfirmWindow, bool?> Present { get; set; } = window => window.ShowDialog();

    private ConfirmWindow(ConfirmRequest request, Window? owner)
    {
        InitializeComponent();
        this.request = request;
        model = new DeleteConfirmViewModel();
        model.Start(request, request.Title, request.Message, request.ConfirmText, SubmitAsync);
        DataContext = model;
        if (owner is { IsLoaded: true }) Owner = owner;
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        model.PropertyChanged += OnModelChanged;
        Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Input, () => CancelButton.Focus());
        Closing += OnClosing;
    }

    public DeleteConfirmViewModel Model => model;

    /// <summary>Shows the confirmation over <paramref name="owner"/>; true once the user confirmed and the submit succeeded.</summary>
    public static Task<bool> AskAsync(Window? owner, ConfirmRequest request)
    {
        var window = new ConfirmWindow(request, owner);
        var shown = Present(window);
        return Task.FromResult(shown == true || window.succeeded);
    }

    private async Task<string?> SubmitAsync()
    {
        var error = await request.Submit();
        if (error is null)
        {
            succeeded = true;
            // The busy flag clears after this returns; close right after so Closing is not refused.
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (!IsVisible) return;
                try { DialogResult = true; } catch (InvalidOperationException) { Close(); }
            });
        }
        return error;
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(DeleteConfirmViewModel.IsBusy)) return;
        ConfirmButtonText.Text = model.IsBusy ? (request.BusyText ?? Loc.T("Ui.0157")) : request.ConfirmText;
    }

    private void OnCancel(object sender, RoutedEventArgs args)
    {
        if (model.IsBusy) return;
        try { DialogResult = false; } catch (InvalidOperationException) { Close(); }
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
}
