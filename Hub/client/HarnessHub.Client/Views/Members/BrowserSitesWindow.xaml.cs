using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.ViewModels.Members;

namespace HarnessHub.Client.Views.Members;

public partial class BrowserSitesWindow : Window
{
    private static readonly Dictionary<(object ScopeIdentity, Guid ProjectId, Guid? BranchId, long Generation), BrowserSitesWindow> Windows = [];
    private readonly BrowserSitesViewModel model;

    internal BrowserSitesWindow(Window? owner, BrowserSitesViewModel model)
    {
        InitializeComponent();
        if (owner is { IsLoaded: true })
        {
            Owner = owner;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        // Opening approved sites is always user-initiated, so activate it even if the preview window opened silently.
        ShowActivated = true;
        this.model = model;
        DataContext = model;
        model.EditorRequested += OnEditorRequested;
        Loaded += OnLoaded;
        PreviewKeyDown += OnWindowPreviewKeyDown;
    }

    internal static BrowserSitesWindow Open(Window? owner, BrowserSitesViewModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var key = (model.ScopeIdentity, model.ProjectId, model.BranchId, model.Generation);
        if (Windows.TryGetValue(key, out var existing))
        {
            model.Dispose();
            if (owner is { IsLoaded: true } && !ReferenceEquals(owner, existing) && !IsOwnedDescendant(existing, owner))
                existing.Owner = owner;

            existing.ShowActivated = true;
            OwnedWindowFocus.ActivateAndFocus(existing, owner, existing.FocusDefaultTarget);
            if (!existing.model.IsBusy)
                _ = existing.model.LoadAsync();
            return existing;
        }

        var window = new BrowserSitesWindow(owner, model);
        Windows[key] = window;
        window.Closed += (_, _) =>
        {
            if (Windows.TryGetValue(key, out var tracked) && ReferenceEquals(tracked, window))
                Windows.Remove(key);
        };

        window.Show();
        OwnedWindowFocus.ActivateAndFocus(window, owner, window.FocusDefaultTarget);
        return window;
    }

    internal BrowserSitesViewModel ViewModelForTest => model;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        await model.LoadAsync();
        FocusDefaultTarget();
    }

    private void OnEditorRequested(BrowserSiteEditorViewModel editor)
    {
        if (!IsLoaded) return;
        if (OwnedWindows.OfType<BrowserSiteEditorWindow>().FirstOrDefault(window => window.IsVisible) is { } existing)
        {
            OwnedWindowFocus.ActivateAndFocus(existing, this, existing.FocusDefaultField);
            return;
        }

        var dialog = new BrowserSiteEditorWindow(editor) { Owner = this };
        dialog.Show();
        OwnedWindowFocus.ActivateAndFocus(dialog, this, dialog.FocusDefaultField);
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (IsInsideOpenComboBox(e.OriginalSource as DependencyObject)) return;
        if (model.IsSaving)
        {
            e.Handled = true;
            return;
        }

        e.Handled = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (model.IsSaving || model.SiteEditor is { IsSaving: true })
        {
            e.Cancel = true;
            return;
        }

        foreach (var child in OwnedWindows.OfType<BrowserSiteEditorWindow>().ToArray())
        {
            if (child.IsVisible) child.Close();
        }

        model.EditorRequested -= OnEditorRequested;
        if (!e.Cancel) OwnedWindowFocus.ReturnToOwner(this);
    }

    protected override void OnClosed(EventArgs e)
    {
        PreviewKeyDown -= OnWindowPreviewKeyDown;
        model.EditorRequested -= OnEditorRequested;
        _ = model.CancelAsync();
        model.Dispose();
        base.OnClosed(e);
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e)
    {
        if (model.IsSaving) return;
        Close();
    }

    private void FocusDefaultTarget()
    {
        if (AddSiteButton.IsVisible && AddSiteButton.IsEnabled)
            AddSiteButton.Focus();
        else if (ReloadButton.IsVisible && ReloadButton.IsEnabled)
            ReloadButton.Focus();
        else
            CloseButton.Focus();
    }

    private static bool IsOwnedDescendant(Window potentialParent, Window candidate)
    {
        for (var current = candidate.Owner; current is not null; current = current.Owner)
        {
            if (ReferenceEquals(current, potentialParent)) return true;
        }
        return false;
    }

    private static bool IsInsideOpenComboBox(DependencyObject? source)
    {
        for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is ComboBox { IsDropDownOpen: true }) return true;
        }
        return false;
    }
}
