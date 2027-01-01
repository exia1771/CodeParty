using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HarnessHub.Client.ViewModels.KeyVault;

namespace HarnessHub.Client.Views.Settings;

/// <summary>其他凭据的新建、编辑与轮换。已保存的用户名只用于显示，关闭时清除本次输入。</summary>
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

    private PasswordBox ActiveSecret => model.Editor?.Kind switch
    {
        KeyVaultKinds.ApiKey => ApiKeyBox,
        KeyVaultKinds.UsernamePassword => PasswordBox,
        _ => TokenBox
    };

    internal void FocusDefaultField()
    {
        if (model.Editor is { IsRotate: true })
        {
            if (UsernameBox.IsVisible) UsernameBox.Focus();
            else ActiveSecret.Focus();
        }
        else if (DisplayNameBox.IsVisible && DisplayNameBox.IsEnabled)
        {
            DisplayNameBox.Focus();
            DisplayNameBox.CaretIndex = DisplayNameBox.Text.Length;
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
        ClearInputs();
        model.ClearSensitiveDraft();
    }

    private void OnKindChecked(object sender, RoutedEventArgs args)
    {
        if (IsLoaded) ClearInputs();
    }

    private void OnKindKeyDown(object sender, KeyEventArgs args)
    {
        if (args.OriginalSource is not RadioButton { IsEnabled: true } current || Keyboard.Modifiers != ModifierKeys.None) return;
        var options = KindOptions.Children;
        var index = options.IndexOf(current);
        var target = args.Key switch
        {
            Key.Left or Key.Up => (index + options.Count - 1) % options.Count,
            Key.Right or Key.Down => (index + 1) % options.Count,
            Key.Home => 0,
            Key.End => options.Count - 1,
            _ => -1
        };
        if (target < 0) return;
        args.Handled = true;
        var selected = (RadioButton)options[target];
        selected.SetCurrentValue(RadioButton.IsCheckedProperty, true);
        selected.Focus();
    }

    private void OnSecretChanged(object sender, RoutedEventArgs args)
    {
        if (model.Editor is not { } editor || sender is not PasswordBox box || box != ActiveSecret) return;
        var value = box.Password;
        if (box == TokenBox) editor.Token = value;
        else if (box == ApiKeyBox) editor.ApiKey = value;
        else editor.Password = value;
        ClearSecretButton.Visibility = value.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnClearSecret(object sender, RoutedEventArgs args)
    {
        ActiveSecret.Clear();
        ActiveSecret.Focus();
    }

    private void ClearInputs()
    {
        TokenBox.Clear();
        ApiKeyBox.Clear();
        UsernameBox.Clear();
        PasswordBox.Clear();
        ClearSecretButton.Visibility = Visibility.Collapsed;
    }

    private void OnPurposeKeyDown(object sender, KeyEventArgs args)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (args.Key == Key.Enter)
        {
            args.Handled = true;
            CommitPurposes();
        }
        else if (args.Key == Key.Back && PurposeInput.Text.Length == 0 && model.Editor is { Purposes.Count: > 0 } editor)
        {
            args.Handled = true;
            editor.RemovePurpose(editor.Purposes[^1]);
        }
    }

    private void OnPurposeTextInput(object sender, TextCompositionEventArgs args)
    {
        // Handle completed text, including full-width punctuation from Chinese input methods.
        if (!args.Text.Any(KeyVaultEntryEditor.PurposeSeparators.Contains)) return;
        args.Handled = true;
        if (args.Text.Length > 1) PurposeInput.SelectedText = args.Text.ReplaceLineEndings(",");
        CommitPurposes();
    }

    private void OnPurposePaste(object sender, DataObjectPastingEventArgs args)
    {
        if (args.DataObject.GetData(DataFormats.UnicodeText) is not string text
            || !text.Any(KeyVaultEntryEditor.PurposeSeparators.Contains)) return;

        // A single-line TextBox would otherwise truncate the paste at the first newline.
        args.CancelCommand();
        PurposeInput.SelectedText = text.ReplaceLineEndings(",");
        CommitPurposes();
    }

    private void OnAddPurpose(object sender, RoutedEventArgs args) => CommitPurposes();

    private void CommitPurposes()
    {
        PurposeInput.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        model.Editor?.CommitPurposes();
        PurposeInput.Focus();
        PurposeInput.BringIntoView();
    }

    private void OnRemovePurpose(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: string purpose }) model.Editor?.RemovePurpose(purpose);
        PurposeInput.Focus();
    }

    private void OnPurposeAreaClick(object sender, MouseButtonEventArgs args) => PurposeInput.Focus();
}
