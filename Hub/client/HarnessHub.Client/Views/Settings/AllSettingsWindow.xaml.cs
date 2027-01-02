using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Decisions;
using HarnessHub.Client.ViewModels.Settings;
using HarnessHub.Client.Views.Decisions;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Client.Views.Chat;

namespace HarnessHub.Client.Views.Settings;

/// <summary>
/// The independent "全部设置" window shares the main view model, so a
/// change here applies at once; Esc closes it (or first clears the navigation search); Ctrl+F focuses the search.
/// Editors and confirmations share the settings window and its popup layer.
/// </summary>
public partial class AllSettingsWindow : Window
{
    internal Func<string, bool> CopyIdentityText { get; set; } = Presentation.ClipboardText.TrySet;
    private int copySequence;

    private async void OnCopyIdentity(object sender, RoutedEventArgs args)
    {
        if (viewModel.AllSettings.Server is not { } server) return;
        var id = sender == CopyTenantId ? server.TenantIdText : server.ClientIdText;
        if (id is null) return;

        var sequence = ++copySequence;
        IdentityNotice.Text = CopyIdentityText(id) ? Loc.T("Chat.0028") : Presentation.ClipboardText.BusyMessage;
        await Task.Delay(TimeSpan.FromSeconds(2));
        if (sequence == copySequence) IdentityNotice.Text = string.Empty;
    }

    private void ClearPresetFilter(object sender, RoutedEventArgs args)
    {
        PresetSearchBox.Clear();
        PresetSearchBox.Focus();
    }

    private void OnCallNameLostFocus(object sender, KeyboardFocusChangedEventArgs args)
        => _ = viewModel.AllSettings.Profile.CommitPendingAsync();

    private void OnCallNameKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter) return;
        args.Handled = true;
        _ = viewModel.AllSettings.Profile.CommitPendingAsync();
    }

    private static WeakReference<Window>? pendingReturnFocus;
    private readonly MainWindowViewModel viewModel;

    internal static void SetPendingReturnFocusWindow(Window? target)
    {
        pendingReturnFocus = target is null ? null : new WeakReference<Window>(target);
    }

    internal static Window? ConsumePendingReturnFocusWindow()
    {
        var reference = pendingReturnFocus;
        pendingReturnFocus = null;
        return reference is not null && reference.TryGetTarget(out var target) && target.IsLoaded
            ? target
            : null;
    }

    public AllSettingsWindow(MainWindowViewModel viewModel, Action<Window> applyTitleBar)
    {
        InitializeComponent();
        AppLocalization.Current.SyncWindowLanguage(this);
        this.viewModel = viewModel;
        DataContext = viewModel;
        SizeChanged += (_, _) => ApplyResponsiveLayout();
        viewModel.AllSettings.PropertyChanged += OnCategoryChanged;
        Closed += (_, _) => viewModel.AllSettings.PropertyChanged -= OnCategoryChanged;
        PreviewKeyDown += (_, e) =>
        {
            if (PopupSurface.Find<PopupSurface>(this) is not null)
            {
                // Leave Escape to the foremost dropdown or form. Do not send shortcuts to the page behind it.
                if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.F or Key.R) e.Handled = true;
                return;
            }

            // Ctrl+F 聚焦左栏搜索；搜索框有内容时 Esc 先清空搜索，否则关闭窗口。
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                SettingsSearchBox.Focus();
                SettingsSearchBox.SelectAll();
                return;
            }

            if (e.Key == Key.Escape)
            {
                // Let the open drop-down handle cancellation before closing its owner.
                if (e.OriginalSource is System.Windows.Controls.ComboBox { IsDropDownOpen: true }
                    || e.OriginalSource is FrameworkElement { Name: "FontSearchBox" }
                    || e.OriginalSource is System.Windows.Media.Visual target
                    && PresentationSource.FromVisual(target) != PresentationSource.FromVisual(this)) return;
                e.Handled = true;
                if (PresetSearchBox.IsKeyboardFocusWithin && PresetSearchBox.Text.Length > 0)
                {
                    PresetSearchBox.Clear();
                    return;
                }
                if (SettingsSearchBox.IsKeyboardFocusWithin && viewModel.AllSettings.HasSearchText)
                {
                    viewModel.AllSettings.SearchText = string.Empty;
                    return;
                }

                Close();
            }
        };
        Loaded += (_, _) =>
        {
            ApplyResponsiveLayout();
            if (AllSettingsViewModel.IsConnectionPage(viewModel.AllSettings.Category) && viewModel.AllSettings.Server is { } server)
            {
                server.Open();
                if (viewModel.AllSettings.IsProxyCategory)
                {
                    _ = viewModel.AllSettings.ServerProxy?.OpenAsync();
                    ProxyCategory.Focus();
                }
                else
                {
                    ServerCategory.Focus();
                }
            }
            else if (viewModel.AllSettings.IsDecisionProvidersCategory)
            {
                _ = viewModel.AllSettings.DecisionProviders?.OpenAsync();
                DecisionProvidersCategory.Focus();
            }
            else if (viewModel.AllSettings.IsDecisionPresetsCategory)
            {
                _ = viewModel.AllSettings.DecisionPresets?.OpenAsync();
                DecisionPresetsCategory.Focus();
            }
            else if (viewModel.AllSettings.IsUpdateCategory && viewModel.AllSettings.Update is { } update)
            {
                update.Open();
                UpdateCategory.Focus();
            }
            else if (viewModel.AllSettings.IsLabCategory)
            {
                LabCategory.Focus();
            }
            else if (viewModel.AllSettings.IsMemoryCategory)
            {
                _ = viewModel.AllSettings.Memory?.OpenAsync();
                MemoryCategory.Focus();
            }
            else if (viewModel.AllSettings.IsExtensionsCategory)
            {
                McpCategory.Focus();
            }
            else if (viewModel.AllSettings.IsSkillsCategory)
            {
                SkillCategory.Focus();
            }
            else if (viewModel.AllSettings.IsKeyVaultWebsiteCategory)
            {
                KeyVaultWebsiteCategory.Focus();
                if (viewModel.AllSettings.KeyVault?.Websites is { IsBusy: false } websites)
                    _ = websites.OpenAsync();
            }
            else if (viewModel.AllSettings.IsKeyVaultCredentialsCategory)
            {
                KeyVaultCredentialsCategory.Focus();
                if (viewModel.AllSettings.KeyVault is { IsBusy: false } kv)
                    _ = kv.OpenAsync();
            }
            else if (viewModel.AllSettings.IsProfileCategory)
            {
                ProfileCategory.Focus();
            }
            else
            {
                FirstCategory.Focus();
            }

            if (viewModel.AllSettings.IsExtensionsGroup) _ = viewModel.AllSettings.Extensions.OpenAsync();
        };
        var firstActivation = true;
        Activated += (_, _) =>
        {
            if (firstActivation)
            {
                firstActivation = false;
                return;
            }

            if (PopupSurface.Find<PopupSurface>(this) is not null) return;
            if (viewModel.AllSettings.IsDecisionProvidersCategory) _ = viewModel.AllSettings.DecisionProviders?.RefreshAsync();
            else if (viewModel.AllSettings.IsDecisionPresetsCategory) _ = viewModel.AllSettings.DecisionPresets?.RefreshAsync();
            else if (viewModel.AllSettings.IsProxyCategory) _ = viewModel.AllSettings.ServerProxy?.RefreshIfCleanAsync();
        };
        Closed += (_, _) =>
        {
            viewModel.AllSettings.Extensions.Close();
            viewModel.AllSettings.Memory?.Close();
            viewModel.AllSettings.Server?.Close();
            viewModel.AllSettings.DecisionProviders?.Close();
            viewModel.AllSettings.DecisionPresets?.Close();
            viewModel.AllSettings.ServerProxy?.Close();
            viewModel.AllSettings.KeyVault?.MarkClosed();
        };

        // The token is typed into a PasswordBox (or filled into it by 初始化 from an authorized token file):
        // it stays inside the credential control and view-model draft, is never displayed or logged, and is cleared on save/close.
        if (viewModel.AllSettings.Server is { } connection)
        {
            var syncingTokenBox = false;
            ServerTokenBox.PasswordChanged += (_, _) =>
            {
                if (!syncingTokenBox) connection.TokenDraft = ServerTokenBox.Password;
                ServerTokenHint.Visibility = connection.TokenDraft.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            };
            void ClearToken()
            {
                syncingTokenBox = true;
                try { ServerTokenBox.Clear(); }
                finally { syncingTokenBox = false; }
            }
            void FillToken(string token)
            {
                syncingTokenBox = true;
                try { ServerTokenBox.Password = token; }
                finally { syncingTokenBox = false; }
            }
            string? PickAuthorizedTokenFile()
            {
                var dialog = new Microsoft.Win32.OpenFileDialog
                {
                    Title = Loc.T("Settings.Server.PickTokenFileTitle"),
                    Filter = Loc.T("Settings.Server.PickTokenFileFilter"),
                    CheckFileExists = true,
                    Multiselect = false,
                    DereferenceLinks = true
                };
                return dialog.ShowDialog(this) == true ? dialog.FileName : null;
            }
            Func<string?> picker = PickAuthorizedTokenFile;
            var previousPicker = connection.TokenFilePicker;
            if (previousPicker is null)
            {
                connection.TokenFilePicker = picker;
            }
            connection.TokenCleared += ClearToken;
            connection.TokenFilled += FillToken;
            Closed += (_, _) =>
            {
                connection.TokenCleared -= ClearToken;
                connection.TokenFilled -= FillToken;
                if (ReferenceEquals(connection.TokenFilePicker, picker))
                {
                    connection.TokenFilePicker = previousPicker;
                }
                ClearToken();
                connection.TokenDraft = string.Empty;
            };
        }

        var roles = viewModel.AllSettings.Roles;
        roles.EditorRequested += ShowRoleEditor;
        Closed += (_, _) => roles.EditorRequested -= ShowRoleEditor;
        if (viewModel.AllSettings.KeyVault is { } keyVault)
        {
            keyVault.Websites.EditorRequested += ShowWebsiteAccountEditor;
            keyVault.EditorRequested += ShowKeyVaultEntryEditor;
            Closed += (_, _) =>
            {
                keyVault.Websites.EditorRequested -= ShowWebsiteAccountEditor;
                keyVault.EditorRequested -= ShowKeyVaultEntryEditor;
            };
        }
        if (viewModel.AllSettings.DecisionProviders is { } decisionProviders)
        {
            decisionProviders.EditorRequested += ShowDecisionProviderEditor;
            Closed += (_, _) => decisionProviders.EditorRequested -= ShowDecisionProviderEditor;
        }
        if (viewModel.AllSettings.DecisionPresets is { } decisionPresets)
        {
            decisionPresets.EditorRequested += ShowDecisionPresetEditor;
            Closed += (_, _) => decisionPresets.EditorRequested -= ShowDecisionPresetEditor;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;
        if (PopupSurface.Find<PopupSurface>(this) is { } popup)
        {
            if (popup is BranchForm confirm) confirm.Cancel();
            else popup.Close();
            if (PopupSurface.Find<PopupSurface>(this) is not null)
            {
                e.Cancel = true;
                return;
            }
        }

        if (viewModel.AllSettings.KeyVault is { } keyVault
            && (keyVault.Editor is { IsSaving: true } || keyVault.Websites.AccountEditor is { IsSaving: true }))
        {
            e.Cancel = true;
            return;
        }

        if (!e.Cancel)
        {
            _ = viewModel.AllSettings.Profile.CommitPendingAsync();
            OwnedWindowFocus.ReturnToOwner(this);
        }
    }

    private void ShowDecisionProviderEditor(DecisionProviderEditorViewModel editor) =>
        ShowEditor(editor, () => new DecisionProviderEditWindow(editor));

    private void ShowDecisionPresetEditor(DecisionRuleSetEditorViewModel editor) =>
        ShowEditor(editor, () => new DecisionRuleSetEditWindow(editor));

    private void ShowRoleEditor(RoleEditorViewModel editor) =>
        ShowEditor(editor, () => new RoleEditWindow(editor));

    private void ShowWebsiteAccountEditor()
    {
        if (viewModel.AllSettings.KeyVault?.Websites is { } websites)
            ShowEditor(websites, () => new WebsiteAccountEditorWindow(websites));
    }

    private void ShowKeyVaultEntryEditor()
    {
        if (viewModel.AllSettings.KeyVault is { } keyVault)
            ShowEditor(keyVault, () => new KeyVaultEntryEditorWindow(keyVault));
    }

    private void OnManageDevices(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ServerConnectionViewModel server } &&
            server.Connection.IsConnected && server.Connection.Endpoint is { HasProxyProblem: false } endpoint)
            ShowEditor(server, () => new LinkedDevicesPopup(server, endpoint));
    }

    private void ShowEditor<T>(object model, Func<T> create) where T : SettingsEditorPopup
    {
        if (!IsLoaded) return;
        var open = PopupSurface.Find<T>(this);
        if (open is not null && ReferenceEquals(open.DataContext, model))
        {
            open.Show(this);
            return;
        }
        create().Show(this);
    }

    private async void OnDelete(object sender, RoutedEventArgs e)
    {
        if (PopupSurface.Find<PopupSurface>(this) is not null || sender is not Button button) return;
        var settings = viewModel.AllSettings;
        switch (button.DataContext)
        {
            case RoleItem role when settings.Roles.Items.Contains(role):
                await AskAsync(role.DeleteAccessibleName, Loc.T("Settings.0450"), role.DeleteCommand, role.CancelDeleteCommand,
                    () => role.IsConfirmingDelete && settings.Roles.Items.Contains(role), role.DeleteAsync, () => role.Error);
                break;
            case DecisionProviderItem item when settings.DecisionProviders is { } providers && providers.Items.Contains(item):
                await AskAsync(Loc.T("Settings.0104"), item.DeleteConfirmationText, item.DeleteCommand, item.CancelDeleteCommand,
                    () => item.IsConfirmingDelete && providers.Items.Contains(item), () => providers.DeleteAsync(item), () => item.Error);
                break;
            case DecisionPresetItem preset when settings.DecisionPresets is { } presets && presets.Items.Contains(preset):
                await AskAsync(Loc.T("Settings.0104"), preset.DeleteConfirmationText, preset.DeleteCommand, preset.CancelDeleteCommand,
                    () => preset.IsConfirmingDelete && presets.Items.Contains(preset), () => presets.DeleteAsync(preset), () => preset.Error);
                break;
        }

        // The first command only arms the row. Preserve its request key on retry and never
        // submit a stale confirmation after a catalog refresh or a connection change.
        async Task AskAsync(string title, string body, ICommand begin, ICommand cancel,
            Func<bool> pending, Func<Task> submit, Func<string?> error)
        {
            if (!begin.CanExecute(null) || pending()) return;
            begin.Execute(null);
            if (!pending()) return;
            try
            {
                await BranchForm.AskDeleteAsync(this, new ConfirmRequest(title, body, Loc.T("Settings.0104"), async () =>
                {
                    if (!pending() || !begin.CanExecute(null)) return null;
                    await submit();
                    return pending() ? error() : null;
                }));
            }
            finally
            {
                if (cancel.CanExecute(null)) cancel.Execute(null);
            }
        }
    }

    private void OnCategoryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AllSettingsViewModel.Category)) ContentScroll.ScrollToTop();
    }

    private void ResetTextFonts(object sender, RoutedEventArgs e)
    {
        foreach (var font in viewModel.Settings.TextFonts)
        {
            font.Family = string.Empty;
            font.ChineseFamily = string.Empty;
            font.ResetSize.Execute(null);
        }
    }

    private void ApplyResponsiveLayout()
    {
        var narrow = ActualWidth > 0 && ActualWidth < 680;
        NavColumn.Width = new GridLength(narrow ? 156 : 206);
        NavRail.Padding = narrow ? new Thickness(8, 10, 8, 12) : new Thickness(10, 12, 10, 14);
        ContentScroll.Padding = narrow ? new Thickness(18, 14, 18, 16) : new Thickness(24, 18, 24, 24);
        var stacked = ActualWidth < 750;
        DockPanel.SetDock(LanguageHeading, stacked ? Dock.Top : Dock.Left);
        LanguageHeading.Margin = stacked ? new Thickness(0, 0, 0, 8) : default;
        LanguageSelectorGroup.Width = stacked ? double.NaN : 348;
        LanguageSelectorGroup.HorizontalAlignment = stacked ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        FontOptions.Tag = ActualWidth < 820;
        PasteLimits.Columns = ActualWidth < 800 ? 1 : 2;
        ServerIdentityCard.Tag = narrow;
        DockPanel.SetDock(UpdateSourceSegment, narrow ? Dock.Bottom : Dock.Right);
        UpdateSourceSegment.Width = narrow ? double.NaN : 312;
        UpdateSourceSegment.HorizontalAlignment = narrow ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        UpdateSourceSegment.Margin = narrow ? new Thickness(0, 6, 0, 0) : new Thickness(14, 0, 0, 0);
    }
}
