using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Decisions;
using HarnessHub.Client.ViewModels.Settings;
using HarnessHub.Client.Views.Decisions;

namespace HarnessHub.Client.Views.Settings;

/// <summary>
/// The separate "全部设置" window, owned by the main window. It shares the main view model, so a
/// change here applies at once; Esc closes it (or first clears the navigation search); Ctrl+F focuses the search.
/// 角色管理、扩展与 Decision API open their edit windows from here.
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

    private void OnCallNameLostFocus(object sender, KeyboardFocusChangedEventArgs args)
        => _ = viewModel.AllSettings.Profile.CommitPendingAsync();

    private void OnCallNameKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter) return;
        args.Handled = true;
        _ = viewModel.AllSettings.Profile.CommitPendingAsync();
    }

    private static WeakReference<Window>? pendingReturnFocus;
    private readonly Action<Window> applyTitleBar;
    private readonly MainWindowViewModel viewModel;
    private WeakReference<Window>? returnFocusTarget;
    private readonly Dictionary<RoleEditorViewModel, RoleEditWindow> roleWindows = [];
    private readonly Dictionary<DecisionProviderEditorViewModel, DecisionProviderEditWindow> decisionProviderWindows = [];
    private readonly Dictionary<DecisionRuleSetEditorViewModel, DecisionRuleSetEditWindow> decisionPresetWindows = [];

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

    internal void SetReturnFocusTarget(Window? target)
    {
        returnFocusTarget = target is null || ReferenceEquals(target, this)
            ? null
            : new WeakReference<Window>(target);
    }

    private Window? ResolveReturnFocusTarget() =>
        returnFocusTarget is not null && returnFocusTarget.TryGetTarget(out var target) ? target : Owner;

    /// <param name="applyTitleBar">Themes a window's title bar (dark or light) once it has a handle.</param>
    public AllSettingsWindow(MainWindowViewModel viewModel, Action<Window> applyTitleBar)
    {
        InitializeComponent();
        AppLocalization.Current.SyncWindowLanguage(this);
        this.applyTitleBar = applyTitleBar;
        this.viewModel = viewModel;
        DataContext = viewModel;
        SizeChanged += (_, _) => ApplyResponsiveLayout();
        PreviewKeyDown += (_, e) =>
        {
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
                    || e.OriginalSource is System.Windows.Media.Visual target
                    && PresentationSource.FromVisual(target) != PresentationSource.FromVisual(this)) return;
                e.Handled = true;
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

            if (decisionProviderWindows.Count > 0
                || decisionPresetWindows.Count > 0
                || OwnedWindows.OfType<WebsiteAccountEditorWindow>().Any(w => w.IsVisible)
                || OwnedWindows.OfType<KeyVaultEntryEditorWindow>().Any(w => w.IsVisible))
                return;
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
            if (viewModel.AllSettings.KeyVault is { } closingKeyVault)
            {
                closingKeyVault.ClearSensitiveDraft();
                closingKeyVault.MarkClosed();
            }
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
        if (viewModel.AllSettings.KeyVault is { } keyVault
            && (keyVault.Editor is { IsSaving: true } || keyVault.Websites.AccountEditor is { IsSaving: true }))
        {
            e.Cancel = true;
            return;
        }

        if (!e.Cancel)
        {
            _ = viewModel.AllSettings.Profile.CommitPendingAsync();
            OwnedWindowFocus.ReturnToTarget(this, ResolveReturnFocusTarget());
        }
    }

    private void ShowDecisionProviderEditor(DecisionProviderEditorViewModel editor)
    {
        if (decisionProviderWindows.TryGetValue(editor, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var window = new DecisionProviderEditWindow(editor) { Owner = this };
        window.SourceInitialized += (_, _) => applyTitleBar(window);
        window.Closed += (_, _) =>
        {
            decisionProviderWindows.Remove(editor);
        };
        decisionProviderWindows[editor] = window;
        window.Show();
    }

    private void ShowDecisionPresetEditor(DecisionRuleSetEditorViewModel editor)
    {
        if (decisionPresetWindows.TryGetValue(editor, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var window = new DecisionRuleSetEditWindow(editor) { Owner = this };
        window.SourceInitialized += (_, _) => applyTitleBar(window);
        window.Closed += (_, _) =>
        {
            decisionPresetWindows.Remove(editor);
        };
        decisionPresetWindows[editor] = window;
        window.Show();
    }
    private void ShowWebsiteAccountEditor()
    {
        if (!IsLoaded
            || DataContext is not MainWindowViewModel vm
            || vm.AllSettings.KeyVault?.Websites is not { } websites) return;
        if (OwnedWindows.OfType<WebsiteAccountEditorWindow>().FirstOrDefault() is { } existing)
        {
            OwnedWindowFocus.ActivateAndFocus(existing, this, existing.FocusDefaultField);
            return;
        }

        var window = new WebsiteAccountEditorWindow(websites) { Owner = this };
        window.SourceInitialized += (_, _) => applyTitleBar(window);
        window.Show();
        OwnedWindowFocus.ActivateAndFocus(window, this, window.FocusDefaultField);
    }

    private void ShowKeyVaultEntryEditor()
    {
        if (!IsLoaded
            || DataContext is not MainWindowViewModel vm
            || vm.AllSettings.KeyVault is not { } keyVault) return;
        if (OwnedWindows.OfType<KeyVaultEntryEditorWindow>().FirstOrDefault() is { } existing)
        {
            OwnedWindowFocus.ActivateAndFocus(existing, this, existing.FocusDefaultField);
            return;
        }

        var window = new KeyVaultEntryEditorWindow(keyVault) { Owner = this };
        window.SourceInitialized += (_, _) => applyTitleBar(window);
        window.Show();
        OwnedWindowFocus.ActivateAndFocus(window, this, window.FocusDefaultField);
    }

    /// <summary>One window per role (and one for "新建角色"); asking again brings it to the front.</summary>
    private void ShowRoleEditor(RoleEditorViewModel editor)
    {
        if (roleWindows.TryGetValue(editor, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized)
            {
                existing.WindowState = WindowState.Normal;
            }

            existing.Activate();
            return;
        }

        var window = new RoleEditWindow(editor) { Owner = this };
        window.SourceInitialized += (_, _) => applyTitleBar(window);
        window.Closed += (_, _) =>
        {
            roleWindows.Remove(editor);
        };
        roleWindows[editor] = window;
        window.Show();
    }

    private void ApplyResponsiveLayout()
    {
        var narrow = ActualWidth > 0 && ActualWidth < 680;
        NavColumn.Width = new GridLength(narrow ? 156 : 206);
        NavRail.Padding = narrow ? new Thickness(8, 10, 8, 12) : new Thickness(10, 12, 10, 14);
        ContentScroll.Padding = narrow ? new Thickness(18, 10, 18, 16) : new Thickness(24, 12, 24, 24);
        var selectorRowPadding = narrow ? new Thickness(9, 14, 9, 14) : new Thickness(18, 14, 18, 14);
        AppearanceThemeRow.Padding = selectorRowPadding;
        AppearanceLanguageRow.Padding = selectorRowPadding;
        FontOptions.Tag = ActualWidth < 820;
        PasteLimits.Columns = ActualWidth < 800 ? 1 : 2;
        foreach (var actions in new[] { ProviderActions, PresetActions })
        {
            System.Windows.Controls.DockPanel.SetDock(actions, narrow ? System.Windows.Controls.Dock.Bottom : System.Windows.Controls.Dock.Right);
            actions.Margin = narrow ? new Thickness(0, 8, 0, 0) : new Thickness(10, 0, 0, 0);
        }
        ServerIdentityCard.Tag = narrow;
        System.Windows.Controls.DockPanel.SetDock(UpdateHeaderActions, narrow ? System.Windows.Controls.Dock.Bottom : System.Windows.Controls.Dock.Right);
        UpdateHeaderActions.Margin = narrow ? new Thickness(0, 8, 0, 0) : new Thickness(14, 0, 0, 0);
        System.Windows.Controls.DockPanel.SetDock(UpdateSourceSegment, narrow ? System.Windows.Controls.Dock.Bottom : System.Windows.Controls.Dock.Right);
        UpdateSourceSegment.Width = narrow ? double.NaN : 312;
        UpdateSourceSegment.HorizontalAlignment = narrow ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        UpdateSourceSegment.Margin = narrow ? new Thickness(0, 6, 0, 0) : new Thickness(14, 0, 0, 0);
    }
}
