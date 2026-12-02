using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Shell;
using Microsoft.Win32;

namespace HarnessHub.Client.Views.Members;

public partial class ConversationReceiverWindow : Window
{
    private static readonly Dictionary<(Guid ProjectId, Guid MembershipId, Guid? BranchId, long Generation), ConversationReceiverWindow> Windows = [];
    private readonly ConversationReceiverPickerViewModel model;

    internal ConversationReceiverWindow(Window? owner, ConversationReceiverPickerViewModel model)
    {
        InitializeComponent();
        if (owner is { IsLoaded: true })
        {
            Owner = owner;
            ShowActivated = owner.ShowActivated;
        }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        this.model = model;
        DataContext = model;
        model.PickDirectoryRequested += OnPickDirectoryRequested;
        Loaded += (_, _) => _ = model.LoadAsync();
    }

    internal static void Open(Window owner, ConversationReceiverPickerViewModel model)
    {
        var key = model.ScopeKey;
        if (Windows.TryGetValue(key, out var existing))
        {
            if (existing.model.IsScopeCurrent || existing.model.IsSaving)
            {
                model.Dispose();
                OwnedWindowFocus.ActivateAndFocus(existing, owner);
                return;
            }
            existing.Close();
        }
        var window = new ConversationReceiverWindow(owner, model);
        Windows[key] = window;
        window.Closed += (_, _) =>
        {
            if (Windows.TryGetValue(key, out var current) && ReferenceEquals(current, window)) Windows.Remove(key);
            model.PickDirectoryRequested -= window.OnPickDirectoryRequested;
            model.Dispose();
        };
        window.Show();
        OwnedWindowFocus.ActivateAndFocus(window, owner);
    }

    private void OnPickDirectoryRequested(ConversationReceiverPickerViewModel picker)
    {
        if (picker.SelectedConnectorOption is not { } option) return;
        var picked = PickConnectorDirectory(this, picker.Gateway, option, picker.ConversationMember, picker.SelectedWorkspacePath);
        if (!string.IsNullOrWhiteSpace(picked))
            _ = picker.ApplyPickedDirectoryAsync(picked);
    }

    internal static string? PickConnectorDirectory(
        Window? owner,
        ServiceGateway gateway,
        ConnectorOption option,
        string displayTarget,
        string? initialPath = null)
    {
        if (option.IsLocalWindows)
        {
            var dialog = new OpenFolderDialog { Title = Loc.F("Shell.0173", displayTarget), Multiselect = false };
            var start = !string.IsNullOrWhiteSpace(initialPath) ? initialPath : option.DefaultWorkspace;
            if (!string.IsNullOrWhiteSpace(start) && Directory.Exists(start))
                dialog.InitialDirectory = start;
            return dialog.ShowDialog(owner) == true ? dialog.FolderName : null;
        }

        var remotePicker = new RemoteDirectoryPickerViewModel(gateway, option, initialPath);
        var remoteWindow = new RemoteDirectoryPickerWindow(owner, remotePicker);
        return remoteWindow.ShowDialog() == true && !string.IsNullOrWhiteSpace(remoteWindow.SelectedPath)
            ? remoteWindow.SelectedPath
            : null;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || e.Key != Key.Escape || Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true }) return;
        e.Handled = true;
        if (!model.IsSaving) Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (model.IsSaving) e.Cancel = true;
        if (!e.Cancel) OwnedWindowFocus.ReturnToOwner(this);
    }

    protected override void OnClosed(EventArgs e)
    {
        model.Dispose();
        base.OnClosed(e);
    }
}
