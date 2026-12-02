using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
            ShowActivated = owner.ShowActivated;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        this.model = model;
        DataContext = model;
        Loaded += (_, _) => _ = model.LoadAsync();
    }

    internal static BrowserSitesWindow Open(Window? owner, BrowserSitesViewModel model)
    {
        var key = model.ScopeKey;
        if (Windows.TryGetValue(key, out var existing))
        {
            var targetMember = model.SelectedMember?.MembershipId;
            model.Dispose();
            if (!existing.model.IsSaving && !existing.model.HasChanges && targetMember is { } memberId)
            {
                _ = existing.model.SelectMemberAsync(memberId);
            }
            if (owner is { IsLoaded: true })
            {
                OwnedWindowFocus.ActivateAndFocus(existing, owner);
            }
            else
            {
                existing.Activate();
            }
            return existing;
        }

        var window = new BrowserSitesWindow(owner, model);
        Windows[key] = window;
        window.Closed += (_, _) =>
        {
            if (Windows.TryGetValue(key, out var current) && ReferenceEquals(current, window))
            {
                Windows.Remove(key);
            }
        };
        window.Show();
        if (owner is { IsLoaded: true })
        {
            OwnedWindowFocus.ActivateAndFocus(window, owner);
        }
        return window;
    }

    internal BrowserSitesViewModel ViewModelForTest => model;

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
