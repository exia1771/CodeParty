using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using HarnessHub.Client.Behaviors;

namespace HarnessHub.Client.Controls;

/// <summary>
/// Context-window ring drawn around a friend's avatar in the activity pill (2026-11-10 一期 UI：
/// “将上下文作为好友头像外部圆形边框进度条提示，从绿色到红色的渐变”).
/// The arc starts at twelve o'clock and runs clockwise; its colour follows the position along the
/// ring (green → yellow → red), so a nearly full window ends in red while a light one stays green.
/// NaN means the receiver did not report context: only the faint track is drawn, never a fake 0%.
/// High contrast swaps the gradient for the theme's foreground brush so the fill still reads.
/// </summary>
public sealed class ContextRing : FrameworkElement
{
    private const int Segments = 48;

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(ContextRing),
        new FrameworkPropertyMetadata(double.NaN, OnValueChanged));

    public static readonly DependencyProperty ThicknessProperty = DependencyProperty.Register(
        nameof(Thickness), typeof(double), typeof(ContextRing),
        new FrameworkPropertyMetadata(2.5d, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush), typeof(Brush), typeof(ContextRing),
        new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>When set (high contrast), the arc uses this single brush instead of the green→red gradient.</summary>
    public static readonly DependencyProperty SolidBrushProperty = DependencyProperty.Register(
        nameof(SolidBrush), typeof(Brush), typeof(ContextRing),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsSwitchingModelProperty = DependencyProperty.Register(
        nameof(IsSwitchingModel), typeof(bool), typeof(ContextRing),
        new FrameworkPropertyMetadata(false, (target, _) => ((ContextRing)target).UpdateSwitchAnimation()));

    public static readonly DependencyProperty SwitchBrushProperty = DependencyProperty.Register(
        nameof(SwitchBrush), typeof(Brush), typeof(ContextRing),
        new FrameworkPropertyMetadata(Brushes.Teal, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly DependencyProperty SweepProperty = DependencyProperty.Register(
        "Sweep", typeof(double), typeof(ContextRing),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly DependencyProperty SwitchPhaseProperty = DependencyProperty.Register(
        "SwitchPhase", typeof(double), typeof(ContextRing),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly DependencyProperty SwitchBlendProperty = DependencyProperty.Register(
        "SwitchBlend", typeof(double), typeof(ContextRing),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Color Green = Color.FromRgb(0x34, 0xC7, 0x7B);
    private static readonly Color Yellow = Color.FromRgb(0xF5, 0xB8, 0x3D);
    private static readonly Color Red = Color.FromRgb(0xEF, 0x4E, 0x5A);

    private DrawingGroup? gradient;
    private (Point Center, double Radius, double Thickness, int Segments) gradientKey;
    private bool phaseRunning;
    private bool switchBlendTarget;

    public ContextRing()
    {
        Loaded += (_, _) =>
        {
            Motion.ReducedMotionChanged += OnMotionChanged;
            UpdateSwitchAnimation();
        };
        Unloaded += (_, _) =>
        {
            Motion.ReducedMotionChanged -= OnMotionChanged;
            UpdateSwitchAnimation();
        };
        IsVisibleChanged += (_, _) => UpdateSwitchAnimation();
    }

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public double Thickness
    {
        get => (double)GetValue(ThicknessProperty);
        set => SetValue(ThicknessProperty, value);
    }

    public Brush TrackBrush
    {
        get => (Brush)GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public Brush? SolidBrush
    {
        get => (Brush?)GetValue(SolidBrushProperty);
        set => SetValue(SolidBrushProperty, value);
    }

    public bool IsSwitchingModel
    {
        get => (bool)GetValue(IsSwitchingModelProperty);
        set => SetValue(IsSwitchingModelProperty, value);
    }

    public Brush SwitchBrush
    {
        get => (Brush)GetValue(SwitchBrushProperty);
        set => SetValue(SwitchBrushProperty, value);
    }

    /// <summary>Colour at a position along the ring (0 = start, 1 = full): green → yellow at 55% → red.</summary>
    public static Color ColorAt(double position)
    {
        position = Math.Clamp(position, 0, 1);
        return position < 0.55
            ? Lerp(Green, Yellow, position / 0.55)
            : Lerp(Yellow, Red, (position - 0.55) / 0.45);
    }

    private static Color Lerp(Color from, Color to, double t) => Color.FromRgb(
        (byte)(from.R + (to.R - from.R) * t),
        (byte)(from.G + (to.G - from.G) * t),
        (byte)(from.B + (to.B - from.B) * t));

    private static void OnValueChanged(DependencyObject element, DependencyPropertyChangedEventArgs eventArgs)
    {
        var ring = (ContextRing)element;
        var value = (double)eventArgs.NewValue;
        var target = double.IsNaN(value) ? 0 : Math.Clamp(value, 0, 1);
        // Consecutive token samples usually move the tip by less than one pixel.
        // Paint the exact new value once instead of restarting an animation each time.
        var arcPixels = Math.Abs(target - (double)ring.GetValue(SweepProperty)) * Math.PI
            * Math.Min(ring.ActualWidth, ring.ActualHeight) * VisualTreeHelper.GetDpi(ring).PixelsPerDip;
        var animate = ring.IsVisible && !double.IsNaN(value) && arcPixels >= 1;
        Motion.To(ring, SweepProperty, target, animate ? Motion.Expand * 2 : TimeSpan.Zero);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        var thickness = Math.Min(Thickness, size / 2);
        if (size <= 0 || thickness <= 0) return;

        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var radius = (size - thickness) / 2;
        drawingContext.DrawEllipse(null, new Pen(TrackBrush, thickness), center, radius, radius);

        var blend = (double)GetValue(SwitchBlendProperty);
        var sweep = (double)GetValue(SweepProperty);
        if (!double.IsNaN(Value) && sweep > 0.001)
        {
            var solid = SolidBrush ?? (SystemParameters.HighContrast ? SystemColors.HighlightBrush : null);
            drawingContext.PushOpacity(1 - 0.78 * blend);
            DrawContextArc(drawingContext, center, radius, thickness, sweep, solid);
            drawingContext.Pop();
        }

        if (blend > 0.001) DrawSwitchArc(drawingContext, center, radius, thickness, blend);
    }

    private void OnMotionChanged()
    {
        if (Dispatcher.CheckAccess()) UpdateSwitchAnimation();
        else _ = Dispatcher.BeginInvoke(UpdateSwitchAnimation);
    }

    private void UpdateSwitchAnimation()
    {
        var visible = IsLoaded && IsVisible;
        var switching = visible && IsSwitchingModel;
        var animate = switching && !Motion.IsReduced;
        if (animate != phaseRunning)
        {
            phaseRunning = animate;
            if (animate) Motion.LoopPhase(this, SwitchPhaseProperty, TimeSpan.FromSeconds(1.9));
            else
            {
                var phase = (double)GetValue(SwitchPhaseProperty);
                BeginAnimation(SwitchPhaseProperty, null);
                SetValue(SwitchPhaseProperty, phase);
            }
        }
        if (switching != switchBlendTarget || !visible || Motion.IsReduced)
        {
            switchBlendTarget = switching;
            Motion.To(this, SwitchBlendProperty, switching ? 1 : 0, visible ? Motion.Feedback : TimeSpan.Zero);
        }
    }

    private void DrawSwitchArc(DrawingContext drawingContext, Point center, double radius, double thickness, double blend)
    {
        var reduced = Motion.IsReduced;
        var phase = reduced ? 0.12 : (double)GetValue(SwitchPhaseProperty);
        var breath = reduced ? 0.45 : (1 - Math.Cos(phase * Math.Tau)) / 2;
        var sweep = 0.17 + 0.22 * breath;
        var head = phase + 0.10 * breath;
        var tail = head - sweep;
        var pen = new Pen(SystemParameters.HighContrast ? SystemColors.HighlightBrush : SwitchBrush, thickness)
            { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        const int tailSegments = 5;
        for (var segment = 0; segment < tailSegments; segment++)
        {
            var start = (double)segment / tailSegments;
            var end = (segment + 1d) / tailSegments;
            drawingContext.PushOpacity(blend * (0.16 + 0.84 * end * end));
            DrawArc(drawingContext, pen, center, radius, tail + sweep * start, tail + sweep * end);
            drawingContext.Pop();
        }
    }

    private void DrawContextArc(DrawingContext drawingContext, Point center, double radius, double thickness, double sweep, Brush? solid)
    {
        if (solid is not null)
        {
            DrawArc(drawingContext, new Pen(solid, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
                center, radius, 0, sweep);
            return;
        }

        // Paint the arc as short segments, each coloured by its position on the ring, so the
        // gradient follows the circle (a LinearGradientBrush would run straight across it).
        // Keep the full segments fixed as the tip advances. Only the final
        // partial segment and round cap move between segment boundaries.
        const double step = 1d / Segments;
        var count = (int)Math.Ceiling(sweep * Segments) - 1;
        var key = (center, radius, thickness, count);
        if (gradient is null || gradientKey != key)
        {
            gradient = new DrawingGroup();
            using (var layer = gradient.Open())
            {
                for (var index = 0; index < count; index++)
                {
                    var from = index * step;
                    DrawArc(layer, PenFor(from + step / 2, thickness), center, radius, from, from + step + 0.004);
                }
                var tail = PointOnCircle(center, radius, 0);
                layer.DrawEllipse(new SolidColorBrush(Green), null, tail, thickness / 2, thickness / 2);
            }
            gradient.Freeze();
            gradientKey = key;
        }
        drawingContext.DrawDrawing(gradient);
        var start = count * step;
        DrawArc(drawingContext, PenFor((start + sweep) / 2, thickness), center, radius, start, sweep);

        // Round cap at the head so the fill ends softly.
        var head = PointOnCircle(center, radius, sweep * 360);
        drawingContext.DrawEllipse(new SolidColorBrush(ColorAt(sweep)), null, head, thickness / 2, thickness / 2);
    }

    private static Pen PenFor(double position, double thickness)
    {
        var brush = new SolidColorBrush(ColorAt(position));
        brush.Freeze();
        var pen = new Pen(brush, thickness);
        pen.Freeze();
        return pen;
    }

    private static void DrawArc(DrawingContext drawingContext, Pen pen, Point center, double radius, double from, double to)
    {
        if (to - from >= 0.999)
        {
            drawingContext.DrawEllipse(null, pen, center, radius, radius);
            return;
        }

        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(PointOnCircle(center, radius, from * 360), false, false);
            context.ArcTo(PointOnCircle(center, radius, to * 360), new Size(radius, radius), 0, to - from > 0.5,
                SweepDirection.Clockwise, true, false);
        }

        geometry.Freeze();
        drawingContext.DrawGeometry(null, pen, geometry);
    }

    private static Point PointOnCircle(Point center, double radius, double degrees)
    {
        var radians = (degrees - 90) * Math.PI / 180;
        return new Point(center.X + radius * Math.Cos(radians), center.Y + radius * Math.Sin(radians));
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ContextRingAutomationPeer(this);

    private sealed class ContextRingAutomationPeer(ContextRing owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ProgressBar;

        protected override string GetClassNameCore() => nameof(ContextRing);
    }
}
