using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.ViewModels.Members;

namespace HarnessHub.Client.Views.Members;

public partial class BrowserSiteEditorWindow : Window
{
    private readonly BrowserSiteEditorViewModel model;
    private bool isClosed;

    internal BrowserSiteEditorWindow(BrowserSiteEditorViewModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        this.model = model;
        InitializeComponent();
        DataContext = model;
        ShowActivated = true;
        model.CloseRequested += OnCloseRequested;
        PreviewKeyDown += OnWindowPreviewKeyDown;
    }

    internal void FocusDefaultField()
    {
        if (OriginBox.IsVisible && OriginBox.IsEnabled)
        {
            OriginBox.Focus();
            OriginBox.CaretIndex = OriginBox.Text?.Length ?? 0;
        }
        else if (FriendComboBox.IsVisible && FriendComboBox.IsEnabled)
        {
            FriendComboBox.Focus();
        }
    }

    private void OnCloseRequested()
    {
        if (isClosed || (!IsLoaded && !IsVisible)) return;
        Close();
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

        e.Handled = true;
        model.RequestCancel();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (model.IsSaving)
        {
            e.Cancel = true;
            return;
        }

        if (!e.Cancel) OwnedWindowFocus.ReturnToOwner(this);
    }

    protected override void OnClosed(EventArgs e)
    {
        isClosed = true;
        model.CloseRequested -= OnCloseRequested;
        PreviewKeyDown -= OnWindowPreviewKeyDown;
        model.RequestCancel();
        base.OnClosed(e);
    }
}
