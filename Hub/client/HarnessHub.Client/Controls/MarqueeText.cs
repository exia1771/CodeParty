using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using HarnessHub.Client.Behaviors;

namespace HarnessHub.Client.Controls;

/// <summary>
/// Single-line marquee for a long name (2026-11-24 Exia: the right panel's workspace row scrolls a long folder name).
/// The child keeps its natural width and is clipped to this decorator. While the child fits nothing happens. When it
/// overflows, the right edge fades out at rest; only while the mouse is over it or keyboard focus is inside it does the
/// child glide left to show its end, pause, and start again. Leaving resets it to the start. Reduced motion (system
/// setting or the app's own switch) keeps the faded rest state; the host shows the full text in a tooltip either way.
/// </summary>
public sealed class MarqueeText : Decorator
{
    public static readonly DependencyProperty SpeedProperty = DependencyProperty.Register(
        nameof(Speed), typeof(double), typeof(MarqueeText), new FrameworkPropertyMetadata(40d));

    public static readonly DependencyProperty FadeWidthProperty = DependencyProperty.Register(
        nameof(FadeWidth), typeof(double), typeof(MarqueeText), new FrameworkPropertyMetadata(18d, FrameworkPropertyMetadataOptions.AffectsArrange));

    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(MarqueeText),
        new FrameworkPropertyMetadata(false, (target, _) => ((MarqueeText)target).UpdateMotion()));

    private static readonly DependencyPropertyKey IsOverflowingKey = DependencyProperty.RegisterReadOnly(
        nameof(IsOverflowing), typeof(bool), typeof(MarqueeText), new FrameworkPropertyMetadata(false));

    public static readonly DependencyProperty IsOverflowingProperty = IsOverflowingKey.DependencyProperty;

    private static readonly DependencyPropertyKey IsScrollingKey = DependencyProperty.RegisterReadOnly(
        nameof(IsScrolling), typeof(bool), typeof(MarqueeText), new FrameworkPropertyMetadata(false));

    public static readonly DependencyProperty IsScrollingProperty = IsScrollingKey.DependencyProperty;

    private static readonly TimeSpan StartPause = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan EndPause = TimeSpan.FromMilliseconds(1200);

    private readonly TranslateTransform shift = new();
    private double naturalWidth;
    private double overflow;

    public MarqueeText()
    {
        ClipToBounds = true;
        MouseEnter += (_, _) => UpdateMotion();
        MouseLeave += (_, _) => UpdateMotion();
        IsKeyboardFocusWithinChanged += (_, _) => UpdateMotion();
        IsVisibleChanged += (_, _) => UpdateMotion();
        Loaded += (_, _) =>
        {
            Motion.ReducedMotionChanged += OnReducedMotionChanged;
            UpdateMotion();
        };
        Unloaded += (_, _) =>
        {
            Motion.ReducedMotionChanged -= OnReducedMotionChanged;
            Stop();
        };
    }

    private void OnReducedMotionChanged() => UpdateMotion();

    /// <summary>Scroll speed in DIP per second.</summary>
    public double Speed { get => (double)GetValue(SpeedProperty); set => SetValue(SpeedProperty, value); }

    /// <summary>Width of the fade on the right edge while an overflowing text rests.</summary>
    public double FadeWidth { get => (double)GetValue(FadeWidthProperty); set => SetValue(FadeWidthProperty, value); }

    /// <summary>Optional host-driven activation (e.g. parent row hover or focus) in addition to direct hover/focus.</summary>
    public bool IsActive { get => (bool)GetValue(IsActiveProperty); set => SetValue(IsActiveProperty, value); }

    /// <summary>True while the child is wider than the space it was given.</summary>
    public bool IsOverflowing => (bool)GetValue(IsOverflowingProperty);

    /// <summary>True while the marquee animation runs.</summary>
    public bool IsScrolling => (bool)GetValue(IsScrollingProperty);

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child is null) return default;
        Child.Measure(new Size(double.PositiveInfinity, constraint.Height));
        naturalWidth = Child.DesiredSize.Width;
        return new Size(Math.Min(naturalWidth, constraint.Width), Child.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        if (Child is null) return arrangeSize;
        Child.RenderTransform = shift;
        Child.Arrange(new Rect(0, 0, Math.Max(arrangeSize.Width, naturalWidth), arrangeSize.Height));
        var nextOverflow = Math.Max(0, naturalWidth - arrangeSize.Width);
        var changed = Math.Abs(nextOverflow - overflow) > 0.5;
        overflow = nextOverflow;
        var overflowing = overflow > 0.5;
        if (IsOverflowing != overflowing) SetValue(IsOverflowingKey, overflowing);
        if (changed && IsScrolling) Stop();
        UpdateMask(arrangeSize.Width);
        UpdateMotion();
        return arrangeSize;
    }

    private void UpdateMotion()
    {
        var wanted = overflow > 0.5 && IsVisible && (IsActive || IsMouseOver || IsKeyboardFocusWithin) && !Motion.IsReduced;
        if (wanted == IsScrolling) return;
        if (wanted) Start();
        else Stop();
        UpdateMask(RenderSize.Width);
    }

    private void Start()
    {
        var travel = TimeSpan.FromSeconds(overflow / Math.Max(1, Speed));
        var animation = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(StartPause)));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(-overflow, KeyTime.FromTimeSpan(StartPause + travel)));
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(-overflow, KeyTime.FromTimeSpan(StartPause + travel + EndPause)));
        animation.Freeze();
        SetValue(IsScrollingKey, true);
        shift.BeginAnimation(TranslateTransform.XProperty, animation);
    }

    private void Stop()
    {
        shift.BeginAnimation(TranslateTransform.XProperty, null);
        shift.X = 0;
        if (IsScrolling) SetValue(IsScrollingKey, false);
    }

    private void UpdateMask(double width)
    {
        if (overflow <= 0.5 || IsScrolling || width <= FadeWidth)
        {
            if (OpacityMask is not null) OpacityMask = null;
            return;
        }

        if (OpacityMask is LinearGradientBrush { IsFrozen: true } mask
            && mask.StartPoint.X == width - FadeWidth && mask.EndPoint.X == width) return;
        var fade = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(width - FadeWidth, 0),
            EndPoint = new Point(width, 0),
            GradientStops = { new GradientStop(Colors.Black, 0), new GradientStop(Colors.Transparent, 1) }
        };
        fade.Freeze();
        OpacityMask = fade;
    }
}
