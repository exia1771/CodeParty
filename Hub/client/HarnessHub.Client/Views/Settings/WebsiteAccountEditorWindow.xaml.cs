using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels.KeyVault;

namespace HarnessHub.Client.Views.Settings;

/// <summary>网站账号的新建/编辑弹窗；凭据只写，关闭时清除草稿。</summary>
public partial class WebsiteAccountEditorWindow : Window
{
    private readonly KeyVaultWebsiteViewModel model;

    public WebsiteAccountEditorWindow(KeyVaultWebsiteViewModel model)
    {
        this.model = model;
        InitializeComponent();
        DataContext = model;
        model.PropertyChanged += OnModelChanged;
        Closed += OnClosed;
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
        model.ClearSensitiveDraft();
    }

    private void OnSecretChanged(object sender, RoutedEventArgs args)
    {
        if (model.AccountEditor is not { } editor || sender is not PasswordBox box || box.Tag is not string field) return;
        switch (field)
        {
            case "username": editor.Username = box.Password; break;
            case "password": editor.Password = box.Password; break;
        }
    }
}
