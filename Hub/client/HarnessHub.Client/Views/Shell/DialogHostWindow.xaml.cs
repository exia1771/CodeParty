using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;

namespace HarnessHub.Client.Views.Shell;

/// <summary>
/// Reusable bi-directionally resizable HubWindow host for form, detail, and confirmation dialogs.
/// </summary>
public partial class DialogHostWindow : Window
{
    private readonly Func<bool>? canClose;
    private readonly Action? onUserClose;
    private readonly Action? focusInitial;
    private bool forceClosing;
    private bool isClosing;
    private bool isClosed;

    public DialogHostWindow(
        Window? owner,
        string title,
        UIElement content,
        object dataContext,
        double width,
        double height,
        double minWidth,
        double minHeight,
        Func<bool>? canClose = null,
        Action? onUserClose = null,
        Action? focusInitial = null)
    {
        InitializeComponent();
        this.canClose = canClose;
        this.onUserClose = onUserClose;
        this.focusInitial = focusInitial;

        Title = title;
        HubWindowChrome.SetTitleIcon(this, HubWindowChrome.GetTitleIcon(content));
        Width = width;
        Height = height;
        MinWidth = minWidth;
        MinHeight = minHeight;
        DataContext = dataContext;
        ContentHost.Content = content;

        if (owner is { IsLoaded: true, IsVisible: true, WindowState: not WindowState.Minimized })
        {
            Owner = owner;
            ShowActivated = owner.ShowActivated;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        Loaded += OnLoaded;
        Closing += OnClosing;
        Closed += OnClosed;
        PreviewKeyDown += OnPreviewKeyDown;
    }

    public void ForceClose()
    {
        forceClosing = true;
        if (isClosing || isClosed)
        {
            return;
        }

        Close();
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (focusInitial is not null)
        {
            OwnedWindowFocus.ActivateAndFocus(this, Owner, focusInitial);
        }
    }

    private void OnClosing(object? sender, CancelEventArgs args)
    {
        if (forceClosing)
        {
            isClosing = true;
            OwnedWindowFocus.ReturnToOwner(this);
            return;
        }

        if (canClose is not null && !canClose())
        {
            args.Cancel = true;
            return;
        }

        // Mark as closing before notifying the view model so any property-change handler
        // that responds with ForceClose() does not call Close() again during Closing.
        isClosing = true;
        OwnedWindowFocus.ReturnToOwner(this);
        onUserClose?.Invoke();
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        isClosed = true;
        isClosing = false;
        ContentHost.Content = null;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape || isClosing || isClosed)
        {
            return;
        }

        if (Keyboard.FocusedElement is TextBox composer && MentionPicker.GetIsOpen(composer))
        {
            return;
        }

        if (Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true }
            || (Keyboard.FocusedElement is ComboBoxItem item && ItemsControl.ItemsControlFromItemContainer(item) is ComboBox { IsDropDownOpen: true }))
        {
            return;
        }

        if (ContentHost.Content is EditFriendDialog editor && editor.TryHandleEscape())
        {
            args.Handled = true;
            return;
        }

        if (canClose is not null && !canClose())
        {
            args.Handled = true;
            return;
        }

        args.Handled = true;
        Close();
    }
}
