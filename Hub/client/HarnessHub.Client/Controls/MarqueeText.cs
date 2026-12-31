using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using HarnessHub.Client.Behaviors;

namespace HarnessHub.Client.Controls;

/// <summary>
/// Marquee decorator for overflowing content: horizontal single-line names (2026-11-24 Exia: workspace folder names)
/// or vertical multi-line previews with a max height. The child keeps its natural extent along the scrolling axis and
/// is clipped to this decorator. While the child fits nothing happens. When it overflows, the trailing edge fades out
/// at rest; while active, hovered, or keyboard-focused the child glides to reveal its end, pauses, and repeats.
/// Leaving resets it to the start. Reduced motion keeps the faded rest state.
/// </summary>
public sealed class MarqueeText : Decorator
{
    public static readonly DependencyProperty OrientationProperty = DependencyProperty.Register(
        nameof(Orientation), typeof(Orientation), typeof(MarqueeText),
        new FrameworkPropertyMetadata(Orientation.Horizontal,
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange,
            (target, _) => ((MarqueeText)target).Reset()));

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
    private double naturalExtent;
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

    /// <summary>Scrolling axis: horizontal (default, single-line) or vertical (wrapped text capped by MaxHeight).</summary>
    public Orientation Orientation { get => (Orientation)GetValue(OrientationProperty); set => SetValue(OrientationProperty, value); }

    /// <summary>Scroll speed in DIP per second.</summary>
    public double Speed { get => (double)GetValue(SpeedProperty); set => SetValue(SpeedProperty, value); }

    /// <summary>Length of the fade on the trailing edge while overflowing content rests.</summary>
    public double FadeWidth { get => (double)GetValue(FadeWidthProperty); set => SetValue(FadeWidthProperty, value); }

    /// <summary>Optional host-driven activation (e.g. parent row hover or focus) in addition to direct hover/focus.</summary>
    public bool IsActive { get => (bool)GetValue(IsActiveProperty); set => SetValue(IsActiveProperty, value); }

    /// <summary>True while the child exceeds the space it was given along <see cref="Orientation"/>.</summary>
    public bool IsOverflowing => (bool)GetValue(IsOverflowingProperty);

    /// <summary>True while the marquee animation runs.</summary>
    public bool IsScrolling => (bool)GetValue(IsScrollingProperty);

    /// <summary>Stops any running animation, resets the offset to zero and forces fresh overflow measurement.</summary>
    internal void Reset()
    {
        Stop();
        overflow = 0;
        if (IsOverflowing) SetValue(IsOverflowingKey, false);
        UpdateMask(RenderSize);
        InvalidateMeasure();
        InvalidateArrange();
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child is null) return default;
        if (Orientation == Orientation.Vertical)
        {
            Child.Measure(new Size(constraint.Width, double.PositiveInfinity));
            naturalExtent = Child.DesiredSize.Height;
            return new Size(Math.Min(Child.DesiredSize.Width, constraint.Width), Math.Min(naturalExtent, constraint.Height));
        }
        Child.Measure(new Size(double.PositiveInfinity, constraint.Height));
        naturalExtent = Child.DesiredSize.Width;
        return new Size(Math.Min(naturalExtent, constraint.Width), Child.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        if (Child is null) return arrangeSize;
        Child.RenderTransform = shift;
        double nextOverflow;
        if (Orientation == Orientation.Vertical)
        {
            Child.Arrange(new Rect(0, 0, arrangeSize.Width, Math.Max(arrangeSize.Height, naturalExtent)));
            nextOverflow = Math.Max(0, naturalExtent - arrangeSize.Height);
        }
        else
        {
            Child.Arrange(new Rect(0, 0, Math.Max(arrangeSize.Width, naturalExtent), arrangeSize.Height));
            nextOverflow = Math.Max(0, naturalExtent - arrangeSize.Width);
        }
        var changed = Math.Abs(nextOverflow - overflow) > 0.5;
        overflow = nextOverflow;
        var overflowing = overflow > 0.5;
        if (IsOverflowing != overflowing) SetValue(IsOverflowingKey, overflowing);
        if (changed && IsScrolling) Stop();
        UpdateMask(arrangeSize);
        UpdateMotion();
        return arrangeSize;
    }

    private void UpdateMotion()
    {
        var wanted = overflow > 0.5 && IsVisible && (IsActive || IsMouseOver || IsKeyboardFocusWithin) && !Motion.IsReduced;
        if (wanted == IsScrolling) return;
        if (wanted) Start();
        else Stop();
        UpdateMask(RenderSize);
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
        shift.BeginAnimation(Orientation == Orientation.Vertical ? TranslateTransform.YProperty : TranslateTransform.XProperty, animation);
    }

    private void Stop()
    {
        shift.BeginAnimation(TranslateTransform.XProperty, null);
        shift.BeginAnimation(TranslateTransform.YProperty, null);
        shift.X = 0;
        shift.Y = 0;
        if (IsScrolling) SetValue(IsScrollingKey, false);
    }

    private void UpdateMask(Size size)
    {
        var vertical = Orientation == Orientation.Vertical;
        var extent = vertical ? size.Height : size.Width;
        if (overflow <= 0.5 || IsScrolling || extent <= FadeWidth)
        {
            if (OpacityMask is not null) OpacityMask = null;
            return;
        }

        var start = vertical ? new Point(0, extent - FadeWidth) : new Point(extent - FadeWidth, 0);
        var end = vertical ? new Point(0, extent) : new Point(extent, 0);
        if (OpacityMask is LinearGradientBrush { IsFrozen: true } mask
            && mask.StartPoint == start && mask.EndPoint == end) return;
        var fade = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = start,
            EndPoint = end,
            GradientStops = { new GradientStop(Colors.Black, 0), new GradientStop(Colors.Transparent, 1) }
        };
        fade.Freeze();
        OpacityMask = fade;
    }
}
