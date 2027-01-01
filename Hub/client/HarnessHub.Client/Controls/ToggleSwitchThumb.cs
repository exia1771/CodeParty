using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HarnessHub.Client.Behaviors;

namespace HarnessHub.Client.Controls;

/// <summary>One progress value drives the thumb position and both theme-aware crossfades.</summary>
public sealed class ToggleSwitchThumb : Border
{
    private readonly TranslateTransform slide = new();

    public static readonly DependencyProperty IsCheckedProperty = DependencyProperty.Register(
        nameof(IsChecked), typeof(bool?), typeof(ToggleSwitchThumb),
        new PropertyMetadata(false, (target, _) => ((ToggleSwitchThumb)target).UpdatePosition()));

    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress), typeof(double), typeof(ToggleSwitchThumb),
        new PropertyMetadata(0d, (target, args) => ((ToggleSwitchThumb)target).slide.X = 18 * (double)args.NewValue));

    public bool? IsChecked
    {
        get => (bool?)GetValue(IsCheckedProperty);
        set => SetValue(IsCheckedProperty, value);
    }

    public double Progress => (double)GetValue(ProgressProperty);

    public ToggleSwitchThumb()
    {
        RenderTransform = slide;
        Loaded += (_, _) => Motion.ReducedMotionChanged += Snap;
        Unloaded += (_, _) =>
        {
            Motion.ReducedMotionChanged -= Snap;
            Snap();
        };
        IsVisibleChanged += (_, _) => Snap();
    }

    private void UpdatePosition() =>
        Motion.To(this, ProgressProperty, IsChecked == true ? 1 : 0, IsLoaded && IsVisible ? Motion.Expand : TimeSpan.Zero);

    private void Snap() => Motion.To(this, ProgressProperty, IsChecked == true ? 1 : 0, TimeSpan.Zero);
}
