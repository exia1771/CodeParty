using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HarnessHub.Client.ViewModels.Members;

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
        };
        window.Show();
        OwnedWindowFocus.ActivateAndFocus(window, owner);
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
