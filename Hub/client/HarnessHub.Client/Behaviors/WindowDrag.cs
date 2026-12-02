using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace HarnessHub.Client.Behaviors;

/// <summary>Uses existing content headings as drag handles without adding window chrome.</summary>
public static class WindowDrag
{
    private const uint NonClientLeftButtonDown = 0x00A1;
    private const int CaptionHit = 2;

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
        if (!IsDragSurface(handle, args.OriginalSource as DependencyObject)) return;
        args.Handled = true;
        if (args.ClickCount == 2)
            window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        else if (args.LeftButton == MouseButtonState.Pressed)
            BeginMove(window, handle.PointToScreen(args.GetPosition(handle)));
    }

    internal static bool IsDragSurface(FrameworkElement handle, DependencyObject? source)
    {
        for (var node = source; node is not null;)
        {
            if (node == handle) return true;
            if (node is ButtonBase or TextBoxBase or Selector) return false;
            node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    internal static void BeginMove(Window window, Point screenPoint)
    {
        if (window.WindowState == WindowState.Normal)
        {
            window.DragMove();
            return;
        }
        if (window.WindowState != WindowState.Maximized) return;

        // WPF DragMove only starts a move in the normal state. Let Windows handle a caption drag
        // from maximized (including restoring under the pointer and snapping on the current monitor).
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        var coordinates = unchecked(((int)screenPoint.Y & 0xffff) << 16 | ((int)screenPoint.X & 0xffff));
        SendMessage(hwnd, NonClientLeftButtonDown, (IntPtr)CaptionHit, (IntPtr)coordinates);
    }

    [DllImport("user32.dll", ExactSpelling = true, EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
}
