using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels.KeyVault;

namespace HarnessHub.Client.Views.Settings;

public partial class KeyVaultView : UserControl
{
    private KeyVaultViewModel? model;

    public KeyVaultView()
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
        model = args.NewValue as KeyVaultViewModel;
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
        if (args.PropertyName is nameof(KeyVaultViewModel.IsEditorOpen) or nameof(KeyVaultViewModel.Editor))
            ClearSecrets();
    }

    private void ClearSecrets()
    {
        TokenBox.Clear();
        ApiKeyBox.Clear();
        UsernameBox.Clear();
        PasswordBox.Clear();
    }

    private void OnSecretChanged(object sender, RoutedEventArgs args)
    {
        if (model?.Editor is not { } editor || sender is not PasswordBox box || box.Tag is not string field) return;
        switch (field)
        {
            case "token": editor.Token = box.Password; break;
            case "api_key": editor.ApiKey = box.Password; break;
            case "username": editor.Username = box.Password; break;
            case "password": editor.Password = box.Password; break;
        }
    }
}
