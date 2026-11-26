using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace HarnessHub.Client.Behaviors;

/// <summary>Uses existing content headings as drag handles without adding window chrome.</summary>
public static class WindowDrag
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(WindowDrag), new PropertyMetadata(false, OnChanged));
    public static bool GetIsEnabled(DependencyObject target) => (bool)target.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject target, bool value) => target.SetValue(IsEnabledProperty, value);

    private static void OnChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not FrameworkElement element) return;
        if ((bool)args.NewValue) element.MouseLeftButtonDown += OnMouseDown;
        else element.MouseLeftButtonDown -= OnMouseDown;
    }

    private static void OnMouseDown(object sender, MouseButtonEventArgs args)
    {
        if (sender is not FrameworkElement handle || Window.GetWindow(handle) is not { } window) return;
        for (var node = args.OriginalSource as DependencyObject; node is not null && node != handle;)
        {
            if (node is ButtonBase or TextBoxBase or Selector) return;
            node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        if (args.ClickCount == 2)
            window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        else if (args.LeftButton == MouseButtonState.Pressed)
            window.DragMove();
        args.Handled = true;
    }
}
