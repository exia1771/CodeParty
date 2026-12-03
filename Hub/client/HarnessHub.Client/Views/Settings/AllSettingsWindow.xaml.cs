using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Decisions;
using HarnessHub.Client.Views.Decisions;

namespace HarnessHub.Client.Views.Settings;

/// <summary>
/// The separate "全部设置" window, owned by the main window. It shares the main view model, so a
/// change here applies at once; Esc closes it (or first clears the navigation search); Ctrl+F focuses the search.
/// 角色管理、扩展与 Decision API open their edit windows from here.
/// </summary>
public partial class AllSettingsWindow : Window
{
    private readonly Action<Window> applyTitleBar;
    private readonly MainWindowViewModel viewModel;
    private readonly Dictionary<RoleEditorViewModel, RoleEditWindow> roleWindows = [];
    private readonly Dictionary<SharedMcpEditorViewModel, SharedMcpEditWindow> mcpWindows = [];
    private readonly Dictionary<SharedSkillEditorViewModel, SharedSkillEditWindow> sharedSkillWindows = [];
    private readonly Dictionary<AddSkillViewModel, AddSkillWindow> skillWindows = [];
    private readonly Dictionary<DecisionProviderEditorViewModel, DecisionProviderEditWindow> decisionProviderWindows = [];
    private readonly Dictionary<DecisionRuleSetEditorViewModel, DecisionRuleSetEditWindow> decisionPresetWindows = [];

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
            }
            else if (viewModel.AllSettings.IsKeyVaultCredentialsCategory)
            {
                KeyVaultCredentialsCategory.Focus();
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

            if (decisionProviderWindows.Count > 0 || decisionPresetWindows.Count > 0) return;
            if (viewModel.AllSettings.IsDecisionProvidersCategory) _ = viewModel.AllSettings.DecisionProviders?.RefreshAsync();
            else if (viewModel.AllSettings.IsDecisionPresetsCategory) _ = viewModel.AllSettings.DecisionPresets?.RefreshAsync();
            else if (viewModel.AllSettings.IsProxyCategory) _ = viewModel.AllSettings.ServerProxy?.RefreshIfCleanAsync();
        };
        Closed += (_, _) =>
        {
            viewModel.AllSettings.Extensions.Close();
            viewModel.AllSettings.Server?.Close();
            viewModel.AllSettings.DecisionProviders?.Close();
            viewModel.AllSettings.DecisionPresets?.Close();
            viewModel.AllSettings.ServerProxy?.Close();
            viewModel.AllSettings.KeyVault?.ClearSensitiveDraft();
        };

        // The token is typed into a PasswordBox: it is copied to the view model on change and never bound
        // or displayed; after a successful save the box is cleared.
        if (viewModel.AllSettings.Server is { } connection)
        {
            ServerTokenBox.PasswordChanged += (_, _) => connection.TokenDraft = ServerTokenBox.Password;
            void ClearToken() => ServerTokenBox.Clear();
            connection.TokenCleared += ClearToken;
            Closed += (_, _) =>
            {
                connection.TokenCleared -= ClearToken;
                connection.TokenDraft = string.Empty;
            };
        }

        var roles = viewModel.AllSettings.Roles;
        roles.EditorRequested += ShowRoleEditor;
        Closed += (_, _) => roles.EditorRequested -= ShowRoleEditor;
        viewModel.AllSettings.Extensions.EditorRequested += ShowMcpEditor;
        Closed += (_, _) => viewModel.AllSettings.Extensions.EditorRequested -= ShowMcpEditor;
        viewModel.AllSettings.Extensions.SharedSkillEditorRequested += ShowSharedSkillEditor;
        Closed += (_, _) => viewModel.AllSettings.Extensions.SharedSkillEditorRequested -= ShowSharedSkillEditor;
        viewModel.AllSettings.Extensions.SkillEditorRequested += ShowSkillEditor;
        Closed += (_, _) => viewModel.AllSettings.Extensions.SkillEditorRequested -= ShowSkillEditor;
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
        if (!e.Cancel) OwnedWindowFocus.ReturnToOwner(this);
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
        if (DataContext is not MainWindowViewModel viewModel
            || viewModel.AllSettings.KeyVault?.Websites is not { } websites) return;
        if (OwnedWindows.OfType<WebsiteAccountEditorWindow>().FirstOrDefault() is { } existing)
        {
            existing.Activate();
            return;
        }
        new WebsiteAccountEditorWindow(websites) { Owner = this }.Show();
    }

    private void ShowKeyVaultEntryEditor()
    {
        if (DataContext is not MainWindowViewModel viewModel
            || viewModel.AllSettings.KeyVault is not { } keyVault) return;
        if (OwnedWindows.OfType<KeyVaultEntryEditorWindow>().FirstOrDefault() is { } existing)
        {
            existing.Activate();
            return;
        }
        new KeyVaultEntryEditorWindow(keyVault) { Owner = this }.Show();
    }

    private void ShowSharedSkillEditor(SharedSkillEditorViewModel model)
    {
        if (sharedSkillWindows.TryGetValue(model, out var existing)) { if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal; existing.Activate(); return; }
        var window = new SharedSkillEditWindow(model) { Owner = this };
        window.SourceInitialized += (_, _) => applyTitleBar(window);
        window.Closed += (_, _) => sharedSkillWindows.Remove(model);
        sharedSkillWindows.Add(model, window); window.Show();
    }
    private void ShowSkillEditor(AddSkillViewModel model)
    {
        if (skillWindows.TryGetValue(model, out var existing)) { if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal; existing.Activate(); return; }
        var window = new AddSkillWindow(model) { Owner = this };
        window.SourceInitialized += (_, _) => applyTitleBar(window);
        window.Closed += (_, _) => skillWindows.Remove(model);
        skillWindows.Add(model, window); window.Show();
    }
    private void ShowMcpEditor(SharedMcpEditorViewModel model)
    {
        if (mcpWindows.TryGetValue(model, out var existing)) { if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal; existing.Activate(); return; }
        var window = new SharedMcpEditWindow(model) { Owner = this };
        window.SourceInitialized += (_, _) => applyTitleBar(window);
        window.Closed += (_, _) => mcpWindows.Remove(model);
        mcpWindows.Add(model, window); window.Show();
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
        NavRail.Padding = narrow ? new Thickness(8, 8, 8, 12) : new Thickness(12, 10, 12, 14);
        ContentScroll.Padding = narrow ? new Thickness(18, 8, 18, 16) : new Thickness(28, 10, 28, 22);
    }

    /// <summary>File drops are only meaningful on the unified Skill page; other pages keep normal drag behavior.</summary>
    private bool IsSkillDropPage => viewModel.AllSettings.IsSkillsCategory &&
        viewModel.AllSettings.Extensions.SupportsUnifiedExtensions;

    private bool AcceptsSkillDrop(DragEventArgs args) =>
        IsSkillDropPage && args.Data.GetDataPresent(DataFormats.FileDrop);

    internal bool ImportSkillDrop(IReadOnlyList<string> paths) =>
        IsSkillDropPage && viewModel.AllSettings.Extensions.ImportDroppedSkill(paths);

    private void OnContentDragEnterOrOver(object sender, DragEventArgs args)
    {
        if (AcceptsSkillDrop(args))
        {
            args.Effects = DragDropEffects.Copy;
            SkillDropHint.Visibility = Visibility.Visible;
            args.Handled = true;
            return;
        }

        SkillDropHint.Visibility = Visibility.Collapsed;
        // Reject file drops outside the Skill page, but leave text drags inside settings fields alone.
        if (!args.Data.GetDataPresent(DataFormats.FileDrop)) return;
        args.Effects = DragDropEffects.None;
        args.Handled = true;
    }

    private void OnContentDragLeave(object sender, DragEventArgs args) =>
        SkillDropHint.Visibility = Visibility.Collapsed;

    private void OnContentDrop(object sender, DragEventArgs args)
    {
        SkillDropHint.Visibility = Visibility.Collapsed;
        if (!AcceptsSkillDrop(args)) return;
        args.Handled = true;
        if (args.Data.GetData(DataFormats.FileDrop) is string[] paths) ImportSkillDrop(paths);
    }
}
