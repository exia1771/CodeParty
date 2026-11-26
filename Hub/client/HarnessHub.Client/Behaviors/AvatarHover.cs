using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace HarnessHub.Client.Behaviors;

/// <summary>Enlarges the complete avatar and its ring together, without changing layout.</summary>
public static class AvatarHover
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(AvatarHover), new PropertyMetadata(false, Changed));

    public static bool GetIsEnabled(DependencyObject value) => (bool)value.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject value, bool enabled) => value.SetValue(IsEnabledProperty, enabled);

    private static void Changed(DependencyObject value, DependencyPropertyChangedEventArgs args)
    {
        if (value is not UIElement element) return;
        element.MouseEnter -= Update;
        element.MouseLeave -= Update;
        element.IsKeyboardFocusWithinChanged -= FocusChanged;
        if (args.NewValue is true)
        {
            element.MouseEnter += Update;
            element.MouseLeave += Update;
            element.IsKeyboardFocusWithinChanged += FocusChanged;
        }
        Animate(element);
    }

    private static void Update(object sender, MouseEventArgs args) => Animate((UIElement)sender);
    private static void FocusChanged(object sender, DependencyPropertyChangedEventArgs args) => Animate((UIElement)sender);
    private static void Animate(UIElement element)
    {
        var scale = Motion.EnsureScale(element);
        var target = !Motion.IsReduced && GetIsEnabled(element) && (element.IsMouseOver || element.IsKeyboardFocusWithin) ? 1.08 : 1;
        Motion.To(scale, ScaleTransform.ScaleXProperty, target, Motion.Feedback);
        Motion.To(scale, ScaleTransform.ScaleYProperty, target, Motion.Feedback);
    }
}
