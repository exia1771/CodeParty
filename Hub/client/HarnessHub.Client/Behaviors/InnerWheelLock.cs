using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace HarnessHub.Client.Behaviors;

/// <summary>
/// Keeps the wheel inside a multiline preview while it can scroll, including at its top/bottom
/// boundary, so the surrounding settings page does not jump underneath it. A preview without
/// scrollable content leaves the wheel to the page.
/// </summary>
public static class InnerWheelLock
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(InnerWheelLock), new PropertyMetadata(false, OnChanged));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    private static void OnChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not UIElement view) return;
        view.PreviewMouseWheel -= OnWheel;
        if (args.NewValue is true) view.PreviewMouseWheel += OnWheel;
    }

    private static void OnWheel(object sender, MouseWheelEventArgs args)
    {
        if (args.Handled || sender is not DependencyObject source) return;
        var viewer = Descendants(source).OfType<ScrollViewer>().FirstOrDefault();
        if (viewer is null || viewer.ScrollableHeight <= 0.5) return;
        args.Handled = true;
        var step = Math.Max(1, SystemParameters.WheelScrollLines) * 16;
        viewer.ScrollToVerticalOffset(Math.Clamp(viewer.VerticalOffset - args.Delta / 120d * step, 0, viewer.ScrollableHeight));
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
}
