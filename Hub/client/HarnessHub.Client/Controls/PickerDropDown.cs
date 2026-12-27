using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace HarnessHub.Client.Controls;

public static class PickerDropDown
{
    public static readonly DependencyProperty IsJoinedProperty = DependencyProperty.RegisterAttached(
        "IsJoined", typeof(bool), typeof(PickerDropDown), new PropertyMetadata(false, OnJoinedChanged));
    public static bool GetIsJoined(DependencyObject element) => (bool)element.GetValue(IsJoinedProperty);
    public static void SetIsJoined(DependencyObject element, bool value) => element.SetValue(IsJoinedProperty, value);

    private static readonly DependencyPropertyKey IsAbovePropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "IsAbove", typeof(bool), typeof(PickerDropDown), new PropertyMetadata(false));
    public static readonly DependencyProperty IsAboveProperty = IsAbovePropertyKey.DependencyProperty;
    public static bool GetIsAbove(DependencyObject element) => (bool)element.GetValue(IsAboveProperty);

    private static readonly DependencyProperty WatchingProperty = DependencyProperty.RegisterAttached(
        "Watching", typeof(bool), typeof(PickerDropDown), new PropertyMetadata(false));

    private static void OnJoinedChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var combo = (ComboBox)sender;
        if ((bool)args.NewValue) combo.DropDownOpened += OnOpened;
        else combo.DropDownOpened -= OnOpened;
    }

    private static void OnOpened(object? sender, EventArgs args)
    {
        if (sender is ComboBox combo && combo.Template.FindName("PART_Popup", combo) is Popup popup)
            Watch(combo, popup, () => combo.SetCurrentValue(ComboBox.IsDropDownOpenProperty, false));
    }

    // Focus may move between two HWNDs when entering the popup. Check both after the transfer.
    internal static void Watch(FrameworkElement field, Popup popup, Action close)
    {
        // Reopening before WPF finishes hiding the native popup can cancel its pending Closed event.
        if ((bool)popup.GetValue(WatchingProperty)) return;
        popup.SetValue(WatchingProperty, true);
        var window = Window.GetWindow(field);
        var scroll = VisualTreeHelper.GetParent(field);
        while (scroll is not null and not ScrollViewer) scroll = VisualTreeHelper.GetParent(scroll);
        var viewer = scroll as ScrollViewer;
        var panel = popup.Child;
        panel.LayoutUpdated += UpdateDirection;
        UpdateDirection(null, EventArgs.Empty);
        field.LostKeyboardFocus += OnFocusLost;
        field.PreviewMouseWheel += OnWheel;
        panel.LostKeyboardFocus += OnFocusLost;
        if (window is not null) window.Deactivated += OnDeactivated;
        if (viewer is not null) viewer.ScrollChanged += OnScroll;
        popup.Closed += OnClosed;

        void UpdateDirection(object? sender, EventArgs args)
        {
            if (PresentationSource.FromVisual(panel) is null || PresentationSource.FromVisual(field) is null) return;
            var above = panel.PointToScreen(new Point()).Y < field.PointToScreen(new Point()).Y;
            if (above != GetIsAbove(field)) field.SetValue(IsAbovePropertyKey, above);
        }

        void OnFocusLost(object sender, KeyboardFocusChangedEventArgs args) =>
            field.Dispatcher.BeginInvoke(() =>
            {
                if (popup.IsOpen && !field.IsKeyboardFocusWithin && !panel.IsKeyboardFocusWithin) close();
            });

        void OnDeactivated(object? sender, EventArgs args) => close();

        void OnWheel(object sender, MouseWheelEventArgs args)
        {
            // ComboBox captures the mouse while open and would swallow a wheel over the field.
            if (args.OriginalSource is Visual source && PresentationSource.FromVisual(source) == PresentationSource.FromVisual(panel))
                return;
            args.Handled = true;
            close();
            viewer?.RaiseEvent(new MouseWheelEventArgs(args.MouseDevice, args.Timestamp, args.Delta)
                { RoutedEvent = UIElement.MouseWheelEvent });
        }

        void OnScroll(object sender, ScrollChangedEventArgs args)
        {
            if (args.OriginalSource == viewer && (args.VerticalChange != 0 || args.HorizontalChange != 0)) close();
        }

        void OnClosed(object? sender, EventArgs args)
        {
            popup.ClearValue(WatchingProperty);
            field.ClearValue(IsAbovePropertyKey);
            field.PreviewMouseWheel -= OnWheel;
            panel.LayoutUpdated -= UpdateDirection;
            field.LostKeyboardFocus -= OnFocusLost;
            panel.LostKeyboardFocus -= OnFocusLost;
            if (window is not null) window.Deactivated -= OnDeactivated;
            if (viewer is not null) viewer.ScrollChanged -= OnScroll;
            popup.Closed -= OnClosed;
        }
    }
}
