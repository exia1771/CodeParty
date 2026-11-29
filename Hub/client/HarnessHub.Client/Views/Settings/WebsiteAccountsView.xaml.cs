using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels.KeyVault;

namespace HarnessHub.Client.Views.Settings;

public partial class WebsiteAccountsView : UserControl
{
    private KeyVaultWebsiteViewModel? model;

    public WebsiteAccountsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) model?.ClearSensitiveDraft();
        };
        Unloaded += (_, _) =>
        {
            model?.ClearSensitiveDraft();
            Detach();
        };
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        model?.ClearSensitiveDraft();
        Detach();
        model = args.NewValue as KeyVaultWebsiteViewModel;
        if (model is null) return;
        model.PropertyChanged += OnModelChanged;
        ClearSecrets();
    }

    private void Detach()
    {
        if (model is null) return;
        model.PropertyChanged -= OnModelChanged;
        model = null;
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(KeyVaultWebsiteViewModel.IsAccountEditorOpen) or nameof(KeyVaultWebsiteViewModel.AccountEditor))
            ClearSecrets();
    }

    private void ClearSecrets()
    {
        WebsiteUsernameBox.Clear();
        WebsitePasswordBox.Clear();
    }

    private void OnSecretChanged(object sender, RoutedEventArgs args)
    {
        if (model?.AccountEditor is not { } editor || sender is not PasswordBox box || box.Tag is not string field) return;
        switch (field)
        {
            case "username": editor.Username = box.Password; break;
            case "password": editor.Password = box.Password; break;
        }
    }
}
