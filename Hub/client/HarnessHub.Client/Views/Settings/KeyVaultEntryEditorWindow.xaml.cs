using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels.KeyVault;

namespace HarnessHub.Client.Views.Settings;

/// <summary>其他凭据的新建/编辑/轮换弹窗；秘密只写，关闭时清除草稿。</summary>
public partial class KeyVaultEntryEditorWindow : SettingsEditorPopup
{
    private readonly KeyVaultViewModel model;

    public KeyVaultEntryEditorWindow(KeyVaultViewModel model)
    {
        this.model = model;
        InitializeComponent();
        DataContext = model;
        model.PropertyChanged += OnModelChanged;
        Loaded += (_, _) => FocusDefaultField();
        Closing += (_, args) => args.Cancel = model.Editor is { IsSaving: true };
        Closed += OnClosed;
    }

    internal void FocusDefaultField()
    {
        if (DisplayNameBox.IsVisible && DisplayNameBox.IsEnabled)
        {
            DisplayNameBox.Focus();
            DisplayNameBox.CaretIndex = DisplayNameBox.Text?.Length ?? 0;
        }
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(KeyVaultViewModel.IsEditorOpen) or nameof(KeyVaultViewModel.Editor)
            && !model.IsEditorOpen)
        {
            Close();
        }
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        model.PropertyChanged -= OnModelChanged;
        ClearPasswordBoxes();
        model.ClearSensitiveDraft();
    }

    private void OnSecretChanged(object sender, RoutedEventArgs args)
    {
        if (model.Editor is not { } editor || sender is not PasswordBox box || box.Tag is not string field) return;
        switch (field)
        {
            case "token": editor.Token = box.Password; break;
            case "api_key": editor.ApiKey = box.Password; break;
            case "username": editor.Username = box.Password; break;
            case "password": editor.Password = box.Password; break;
        }
    }

    private void ClearPasswordBoxes()
    {
        if (TokenBox.Password.Length > 0) TokenBox.Clear();
        if (ApiKeyBox.Password.Length > 0) ApiKeyBox.Clear();
        if (UsernameBox.Password.Length > 0) UsernameBox.Clear();
        if (PasswordBox.Password.Length > 0) PasswordBox.Clear();
    }
}
