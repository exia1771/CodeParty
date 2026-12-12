using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels;
using Microsoft.Win32;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Shell;

public partial class GroupSettingsDialog : UserControl
{
    private MainWindowViewModel? shell;

    public GroupSettingsDialog()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (DataContext is not MainWindowViewModel main) return;
            shell = main;
            main.AllSettings.DecisionApiEnabledChanged += UpdateRules;
            UpdateRules();
        };
        Unloaded += (_, _) =>
        {
            if (shell is not null) shell.AllSettings.DecisionApiEnabledChanged -= UpdateRules;
            shell = null;
            RulesHost.Content = null;
        };
    }

    internal Action<Window>? ApplyTitleBar { get; init; }

    private void UpdateRules()
    {
        if (DataContext is MainWindowViewModel { GroupSettings.Conversation: { } group } main)
        {
            RulesHost.Content = main.CreateDecisionProjectRules(group) is { } rules
                ? new Decisions.DecisionProjectRulesPanel(rules, ApplyTitleBar)
                : null;
        }
    }

    public void FocusFirst()
    {
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private async void OnPickAvatar(object sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is not MainWindowViewModel { GroupSettings: { CanPickAvatar: true, IsImporting: false } form })
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = Loc.T("Settings.0522"),
            Filter = Loc.T("Member.0610"),
            Multiselect = false,
            CheckFileExists = true
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        await form.PickAvatarAsync(dialog.FileName);
        PickAvatarButton.Focus();
    }

    private void OnRecover(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: WorkspaceFailureRow row } &&
            DataContext is MainWindowViewModel { GroupSettings.Conversation: { } group } main)
        {
            row.OpenPrimaryRecovery(Window.GetWindow(this), () => IsLoaded && main.GroupSettings.Conversation == group
                && group.WorkspaceFailures.Contains(row));
        }
    }

    private async void OnChooseFolder(object sender, RoutedEventArgs args)
    {
        if (DataContext is not MainWindowViewModel { GroupSettings: { Conversation: { ViewedFolderLockReason: null } group } form }) return;
        var branch = group.ViewedWorkspaceBranch;
        var picker = new OpenFolderDialog
        {
            Title = Loc.T(branch is null ? "Work.0193" : "Work.0191"),
            Multiselect = false
        };
        var initial = group.Resources.IsRemote ? null : branch is null ? form.Folder : group.ResourceFolder;
        if (System.IO.Directory.Exists(initial)) picker.InitialDirectory = initial;
        if (picker.ShowDialog(Window.GetWindow(this)) != true || !IsLoaded || form.Conversation != group
            || branch != group.ViewedWorkspaceBranch || group.ViewedFolderLockReason is not null) return;
        if (branch is null)
            form.Folder = picker.FolderName;
        else if (group.WorkspaceSessions is { CanChangeFolder: true } workspace)
            await workspace.ChangeFolderAsync(picker.FolderName);
    }
}
