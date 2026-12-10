using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.ViewModels.KeyVault;

namespace HarnessHub.Client.Views.Settings;

public partial class WebsiteAccountEditorWindow : Window
{
    private readonly KeyVaultWebsiteViewModel model;

    public WebsiteAccountEditorWindow(KeyVaultWebsiteViewModel model)
    {
        this.model = model;
        InitializeComponent();
        ShowActivated = true;
        DataContext = model;
        model.PropertyChanged += OnModelChanged;
        PreviewKeyDown += OnWindowPreviewKeyDown;
        Closed += OnClosed;
    }

    internal void FocusDefaultField()
    {
        if (SiteOriginBox.IsVisible && SiteOriginBox.IsEnabled)
        {
            SiteOriginBox.Focus();
            SiteOriginBox.CaretIndex = SiteOriginBox.Text?.Length ?? 0;
        }
        else if (DisplayNameBox.IsVisible && DisplayNameBox.IsEnabled)
        {
            DisplayNameBox.Focus();
            DisplayNameBox.CaretIndex = DisplayNameBox.Text?.Length ?? 0;
        }
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(KeyVaultWebsiteViewModel.IsAccountEditorOpen) or nameof(KeyVaultWebsiteViewModel.AccountEditor)
            && !model.IsAccountEditorOpen)
        {
            Close();
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        for (var current = e.OriginalSource as DependencyObject; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is ComboBox { IsDropDownOpen: true } comboBox)
            {
                comboBox.IsDropDownOpen = false;
                e.Handled = true;
                return;
            }
        }

        if (model.AccountEditor is { IsSaving: true })
        {
            e.Handled = true;
            return;
        }

        e.Handled = true;
        if (model.CancelAccountCommand.CanExecute(null))
            model.CancelAccountCommand.Execute(null);
        else
            Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (model.AccountEditor is { IsSaving: true })
        {
            e.Cancel = true;
            return;
        }

        ClearPasswordBoxes(this);
        if (!e.Cancel) OwnedWindowFocus.ReturnToOwner(this);
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        PreviewKeyDown -= OnWindowPreviewKeyDown;
        model.PropertyChanged -= OnModelChanged;
        ClearPasswordBoxes(this);
        model.ClearSensitiveDraft();
    }

    private void OnSecretChanged(object sender, RoutedEventArgs args)
    {
        if (sender is PasswordBox box && box.DataContext is KeyVaultWebsiteCredentialRow row)
        {
            row.Password = box.Password;
        }
    }

    private void OnPasswordBoxUnloaded(object sender, RoutedEventArgs args)
    {
        if (sender is PasswordBox box && box.Password.Length > 0)
            box.Clear();
    }

    private static void ClearPasswordBoxes(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is PasswordBox box)
            {
                if (box.Password.Length > 0) box.Clear();
                continue;
            }
            ClearPasswordBoxes(child);
        }
    }
}
