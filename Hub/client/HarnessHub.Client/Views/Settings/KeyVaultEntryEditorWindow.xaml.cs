using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.ViewModels.KeyVault;

namespace HarnessHub.Client.Views.Settings;

/// <summary>其他凭据的新建/编辑/轮换弹窗；秘密只写，关闭时清除草稿。</summary>
public partial class KeyVaultEntryEditorWindow : Window
{
    private readonly KeyVaultViewModel model;

    public KeyVaultEntryEditorWindow(KeyVaultViewModel model)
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

        if (model.Editor is { IsSaving: true })
        {
            e.Handled = true;
            return;
        }

        e.Handled = true;
        if (model.CancelEditorCommand.CanExecute(null))
            model.CancelEditorCommand.Execute(null);
        else
            Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (model.Editor is { IsSaving: true })
        {
            e.Cancel = true;
            return;
        }

        ClearPasswordBoxes();
        if (!e.Cancel) OwnedWindowFocus.ReturnToOwner(this);
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        PreviewKeyDown -= OnWindowPreviewKeyDown;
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
