using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HarnessHub.Client.ViewModels.KeyVault;

namespace HarnessHub.Client.Views.Settings;

public partial class WebsiteAccountEditorWindow : SettingsEditorPopup
{
    private readonly KeyVaultWebsiteViewModel model;

    public WebsiteAccountEditorWindow(KeyVaultWebsiteViewModel model)
    {
        this.model = model;
        InitializeComponent();
        DataContext = model;
        model.PropertyChanged += OnModelChanged;
        Loaded += (_, _) => FocusDefaultField();
        Closing += (_, args) => args.Cancel = model.AccountEditor is { IsSaving: true };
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

    private void OnClosed(object? sender, EventArgs args)
    {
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
