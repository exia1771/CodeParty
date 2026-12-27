using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Effects;

namespace HarnessHub.Client.Controls;

/// <summary>
/// Compatibility surface for existing views. Docked content is flat; floating content gets
/// an opaque fill and a single separator. Legacy material properties remain source compatible.
/// </summary>
public sealed class GlassCard : ContentControl
{
    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(
        nameof(CornerRadius), typeof(CornerRadius), typeof(GlassCard),
        new FrameworkPropertyMetadata(new CornerRadius(0)));
    public static readonly DependencyProperty HasShadowProperty = DependencyProperty.Register(
        nameof(HasShadow), typeof(bool), typeof(GlassCard), new FrameworkPropertyMetadata(false));
    public static readonly DependencyProperty ShadowEffectProperty = DependencyProperty.Register(
        nameof(ShadowEffect), typeof(Effect), typeof(GlassCard));
    public static readonly DependencyProperty SheenEnabledProperty = DependencyProperty.Register(
        nameof(SheenEnabled), typeof(bool), typeof(GlassCard), new FrameworkPropertyMetadata(false));
    public static bool MaterialEffectsEnabled { get; set; }

    static GlassCard() => DefaultStyleKeyProperty.OverrideMetadata(typeof(GlassCard), new FrameworkPropertyMetadata(typeof(GlassCard)));

    public CornerRadius CornerRadius { get => (CornerRadius)GetValue(CornerRadiusProperty); set => SetValue(CornerRadiusProperty, value); }
    public bool HasShadow { get => (bool)GetValue(HasShadowProperty); set => SetValue(HasShadowProperty, value); }
    public Effect? ShadowEffect
    {
        get => (Effect?)GetValue(ShadowEffectProperty);
        set => SetValue(ShadowEffectProperty, value);
    }
    public bool SheenEnabled { get => (bool)GetValue(SheenEnabledProperty); set => SetValue(SheenEnabledProperty, value); }
}
