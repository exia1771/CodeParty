using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HarnessHub.Client.Behaviors;

namespace HarnessHub.Client.Controls;

/// <summary>
/// Animated double-bubble Code Party app icon used for the top-left sidebar toggle.
/// Collapsed brings the two speech bubbles together; expanded splits them apart along the diagonal.
/// </summary>
public sealed class BrandToggleIcon : Control
{
    public static readonly DependencyProperty IsExpandedProperty = DependencyProperty.Register(
        nameof(IsExpanded), typeof(bool), typeof(BrandToggleIcon),
        new FrameworkPropertyMetadata(false, OnIsExpandedChanged));

    public static readonly DependencyProperty ExpansionProgressProperty = DependencyProperty.Register(
        nameof(ExpansionProgress), typeof(double), typeof(BrandToggleIcon),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush SquircleFill = CreateSquircleFill();
    private static readonly Brush BackBubbleFill = Freeze(new SolidColorBrush(Color.FromRgb(0x7E, 0xCC, 0xFF)));
    private static readonly Brush FrontBubbleFill = Freeze(new SolidColorBrush(Colors.White));
    private static readonly Brush FrontBubbleShadow = Freeze(new SolidColorBrush(Color.FromArgb(42, 0x05, 0x1A, 0x52)));
    private static readonly Pen CodeGlyphPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(0x0B, 0x1E, 0x4E))), 5.6)
    {
        StartLineCap = PenLineCap.Round,
        EndLineCap = PenLineCap.Round,
        LineJoin = PenLineJoin.Round
    });

    private static readonly Geometry FrontBubbleGeometry = CreateFrontBubble();
    private static readonly Geometry BackBubbleGeometry = CreateBackBubble();
    private static readonly Geometry CodeGlyphGeometry = CreateCodeGlyph();

    static BrandToggleIcon()
    {
        WidthProperty.OverrideMetadata(typeof(BrandToggleIcon), new FrameworkPropertyMetadata(32d));
        HeightProperty.OverrideMetadata(typeof(BrandToggleIcon), new FrameworkPropertyMetadata(32d));
        FocusableProperty.OverrideMetadata(typeof(BrandToggleIcon), new FrameworkPropertyMetadata(false));
        IsHitTestVisibleProperty.OverrideMetadata(typeof(BrandToggleIcon), new FrameworkPropertyMetadata(false));
    }

    public BrandToggleIcon()
    {
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public bool IsExpanded
    {
        get => (bool)GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    /// <summary>0 = collapsed (bubbles nested together), 1 = expanded (bubbles split apart).</summary>
    public double ExpansionProgress
    {
        get => (double)GetValue(ExpansionProgressProperty);
        set => SetValue(ExpansionProgressProperty, value);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
        BeginAnimation(ExpansionProgressProperty, null);
        ExpansionProgress = IsExpanded ? 1d : 0d;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
        BeginAnimation(ExpansionProgressProperty, null);
    }

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast)) InvalidateVisual();
    }

    private static void OnIsExpandedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not BrandToggleIcon icon) return;
        var target = (bool)e.NewValue ? 1d : 0d;
        if (!icon.IsLoaded)
        {
            icon.BeginAnimation(ExpansionProgressProperty, null);
            icon.ExpansionProgress = target;
            return;
        }

        Motion.To(icon, ExpansionProgressProperty, target, Motion.Expand, Motion.EaseOut);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 0) return;

        var p = Math.Clamp(ExpansionProgress, 0d, 1d);
        var highContrast = SystemParameters.HighContrast;

        drawing.PushTransform(new TranslateTransform((ActualWidth - size) / 2d, (ActualHeight - size) / 2d));
        drawing.PushTransform(new ScaleTransform(size / 100d, size / 100d));

        // Rounded squircle app icon frame.
        var bgBrush = highContrast ? SystemColors.HighlightBrush : SquircleFill;
        var bgPen = highContrast ? new Pen(SystemColors.WindowTextBrush, 2.5) : null;
        drawing.DrawRoundedRectangle(bgBrush, bgPen, new Rect(2, 2, 96, 96), 23, 23);

        var bubbleScale = Lerp(1.0, 0.92, p);

        // Back speech bubble (sky-blue, bottom-right tail): tucked tightly behind front when collapsed, slides down-right when expanded.
        var backX = Lerp(25.5, 42.0, p);
        var backY = Lerp(28.0, 44.0, p);
        var backFill = highContrast ? SystemColors.WindowBrush : BackBubbleFill;
        var backPen = highContrast ? new Pen(SystemColors.HighlightTextBrush, 2.6) : null;
        drawing.PushTransform(new TranslateTransform(backX, backY));
        drawing.PushTransform(new ScaleTransform(bubbleScale, bubbleScale));
        drawing.DrawGeometry(backFill, backPen, BackBubbleGeometry);
        drawing.Pop();
        drawing.Pop();

        // Front speech bubble (white with </> glyph, bottom-left tail): centered when collapsed, glides top-left when expanded.
        var frontX = Lerp(20.5, 9.5, p);
        var frontY = Lerp(23.5, 13.5, p);
        var frontFill = highContrast ? SystemColors.WindowBrush : FrontBubbleFill;
        var frontPen = highContrast ? new Pen(SystemColors.WindowTextBrush, 2.6) : null;

        if (!highContrast)
        {
            drawing.PushTransform(new TranslateTransform(frontX + 1.4, frontY + 2.2));
            drawing.PushTransform(new ScaleTransform(bubbleScale, bubbleScale));
            drawing.DrawGeometry(FrontBubbleShadow, null, FrontBubbleGeometry);
            drawing.Pop();
            drawing.Pop();
        }

        drawing.PushTransform(new TranslateTransform(frontX, frontY));
        drawing.PushTransform(new ScaleTransform(bubbleScale, bubbleScale));
        drawing.DrawGeometry(frontFill, frontPen, FrontBubbleGeometry);
        var glyphPen = highContrast
            ? new Pen(SystemColors.WindowTextBrush, 5.6)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            }
            : CodeGlyphPen;
        drawing.DrawGeometry(null, glyphPen, CodeGlyphGeometry);
        drawing.Pop();
        drawing.Pop();

        drawing.Pop();
        drawing.Pop();
    }

    private static double Lerp(double from, double to, double t) => from + (to - from) * t;

    private static Brush CreateSquircleFill()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0.1, 0.0),
            EndPoint = new Point(0.9, 1.0)
        };
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x0D, 0x62, 0xF2), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x00, 0x45, 0xCD), 1.0));
        brush.Freeze();
        return brush;
    }

    /// <summary>Rounded speech bubble (56x43) with bottom-left tail.</summary>
    private static Geometry CreateFrontBubble()
    {
        var g = Geometry.Parse(
            "M 15,0 H 41 C 49.3,0 56,6.7 56,15 V 28 C 56,36.3 49.3,43 41,43 H 21.5 L 11.2,52.2 C 9.8,53.4 7.8,52.4 7.8,50.5 V 41.2 C 3.1,38.7 0,33.7 0,28 V 15 C 0,6.7 6.7,0 15,0 Z");
        g.Freeze();
        return g;
    }

    /// <summary>Rounded speech bubble (50x38) with bottom-right tail.</summary>
    private static Geometry CreateBackBubble()
    {
        var g = Geometry.Parse(
            "M 13,0 H 37 C 44.2,0 50,5.8 50,13 V 25 C 50,30.1 47.0,34.6 42.6,36.8 V 45.0 C 42.6,46.7 40.7,47.6 39.4,46.5 L 30.2,38 H 13 C 5.8,38 0,32.2 0,25 V 13 C 0,5.8 5.8,0 13,0 Z");
        g.Freeze();
        return g;
    }

    /// <summary>Centered &lt;/&gt; glyph inside the 56x43 front bubble.</summary>
    private static Geometry CreateCodeGlyph()
    {
        var g = Geometry.Parse(
            "M 18.8,14.5 L 11.4,21.5 L 18.8,28.5 M 37.2,14.5 L 44.6,21.5 L 37.2,28.5 M 31.2,11.5 L 24.8,31.5");
        g.Freeze();
        return g;
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
