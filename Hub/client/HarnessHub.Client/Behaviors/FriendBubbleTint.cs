using System.Windows;
using System.Windows.Media;

namespace HarnessHub.Client.Behaviors;

/// <summary>
/// Theme holders used by <see cref="Views.FriendBubbleTintConverter"/>: the current bubble base brush and the
/// palette sentinel follow dynamic resources, so switching light/dark/high-contrast recomputes the friend tint.
/// </summary>
public static class FriendBubbleTint
{
    public static readonly DependencyProperty BaseBrushProperty = DependencyProperty.RegisterAttached(
        "BaseBrush", typeof(Brush), typeof(FriendBubbleTint), new PropertyMetadata(null));

    public static Brush? GetBaseBrush(DependencyObject element) => (Brush?)element.GetValue(BaseBrushProperty);

    public static void SetBaseBrush(DependencyObject element, Brush? value) => element.SetValue(BaseBrushProperty, value);

    public static readonly DependencyProperty ThemeKeyProperty = DependencyProperty.RegisterAttached(
        "ThemeKey", typeof(Color), typeof(FriendBubbleTint), new PropertyMetadata(Colors.Transparent));

    public static Color GetThemeKey(DependencyObject element) => (Color)element.GetValue(ThemeKeyProperty);

    public static void SetThemeKey(DependencyObject element, Color value) => element.SetValue(ThemeKeyProperty, value);
}
