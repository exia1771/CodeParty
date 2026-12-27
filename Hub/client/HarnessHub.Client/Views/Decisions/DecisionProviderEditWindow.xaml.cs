using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Navigation;
using HarnessHub.Client.ViewModels.Decisions;

namespace HarnessHub.Client.Views.Decisions;

/// <summary>
/// Provider create / edit window. Credential boxes are PasswordBoxes: each change is copied into its field's write-only
/// draft and nothing is bound back; the boxes are emptied when the field asks (清除 / after save / on close).
/// </summary>
public partial class DecisionProviderEditWindow : Window
{
    private readonly DecisionProviderEditorViewModel model;
    private readonly Dictionary<PasswordBox, Action> clearHandlers = [];

    public DecisionProviderEditWindow(DecisionProviderEditorViewModel model)
    {
        InitializeComponent();
        this.model = model;
        DataContext = model;
        Height = Math.Min(720, SystemParameters.WorkArea.Height - 48);
        Loaded += (_, _) => ProviderNameBox.Focus();
        model.CloseRequested += Close;
        Closing += (_, args) =>
        {
            if (!model.TryClose()) args.Cancel = true;
        };
        Closed += (_, _) =>
        {
            model.CloseRequested -= Close;
            model.Closed();
        };
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && args.OriginalSource is not ComboBox { IsDropDownOpen: true })
            {
                args.Handled = true;
                Close();
            }
        };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel) OwnedWindowFocus.ReturnToOwner(this);
    }

    private void OnCancel(object sender, RoutedEventArgs args) => Close();

    private void OnSecretChanged(object sender, RoutedEventArgs args)
    {
        if (sender is PasswordBox { DataContext: DecisionFieldViewModel field } box) field.SecretDraft = box.Password;
    }

    private void OnSecretBoxLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is not PasswordBox { DataContext: DecisionFieldViewModel field } box || clearHandlers.ContainsKey(box)) return;
        void Clear()
        {
            if (box.Password.Length > 0) box.Clear();
        }

        clearHandlers[box] = Clear;
        field.ClearRequested += Clear;
    }

    private void OnSecretBoxUnloaded(object sender, RoutedEventArgs args)
    {
        if (sender is PasswordBox { DataContext: DecisionFieldViewModel field } box && clearHandlers.Remove(box, out var handler))
        {
            field.ClearRequested -= handler;
            box.Clear();
        }
    }

    private void OnLink(object sender, RequestNavigateEventArgs args)
    {
        args.Handled = true;
        if (args.Uri is { IsAbsoluteUri: true, Scheme: "https" or "http" } uri)
        {
            try
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception)
            {
                // No browser registered: nothing else to do from a settings window.
            }
        }
    }
}
