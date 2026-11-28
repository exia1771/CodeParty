using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Controls;

/// <summary>
/// Interactive two-segment donut chart showing Input vs Output token share around a centered total readout.
/// Supports hovering the Input arc, Output arc, or center readout for segment highlight and structured tooltip details.
/// Draws only the neutral track when either side is missing (NaN) or zero total so unknown splits are never guessed.
/// </summary>
public sealed class UsageDonutChart : FrameworkElement
{
    private enum DonutHoverPart
    {
        None,
        Input,
        Output,
        Summary
    }

    public static readonly DependencyProperty InputValueProperty = DependencyProperty.Register(
        nameof(InputValue), typeof(double), typeof(UsageDonutChart),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender, OnDataChanged));

    public static readonly DependencyProperty OutputValueProperty = DependencyProperty.Register(
        nameof(OutputValue), typeof(double), typeof(UsageDonutChart),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender, OnDataChanged));

    public static readonly DependencyProperty TotalTextProperty = DependencyProperty.Register(
        nameof(TotalText), typeof(string), typeof(UsageDonutChart),
        new FrameworkPropertyMetadata("—", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CaptionTextProperty = DependencyProperty.Register(
        nameof(CaptionText), typeof(string), typeof(UsageDonutChart),
        new FrameworkPropertyMetadata("Token", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty InputBrushProperty = DependencyProperty.Register(
        nameof(InputBrush), typeof(Brush), typeof(UsageDonutChart),
        new FrameworkPropertyMetadata(Brushes.SeaGreen, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty OutputBrushProperty = DependencyProperty.Register(
        nameof(OutputBrush), typeof(Brush), typeof(UsageDonutChart),
        new FrameworkPropertyMetadata(Brushes.DarkOrange, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush), typeof(Brush), typeof(UsageDonutChart),
        new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TextBrushProperty = DependencyProperty.Register(
        nameof(TextBrush), typeof(Brush), typeof(UsageDonutChart),
        new FrameworkPropertyMetadata(Brushes.Black, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MutedBrushProperty = DependencyProperty.Register(
        nameof(MutedBrush), typeof(Brush), typeof(UsageDonutChart),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty InputTooltipProperty = DependencyProperty.Register(
        nameof(InputTooltip), typeof(ChartTooltipModel), typeof(UsageDonutChart),
        new PropertyMetadata(null));

    public static readonly DependencyProperty OutputTooltipProperty = DependencyProperty.Register(
        nameof(OutputTooltip), typeof(ChartTooltipModel), typeof(UsageDonutChart),
        new PropertyMetadata(null));

    public static readonly DependencyProperty SummaryTooltipProperty = DependencyProperty.Register(
        nameof(SummaryTooltip), typeof(ChartTooltipModel), typeof(UsageDonutChart),
        new PropertyMetadata(null));

    private const double StartAngleDeg = -45d;
    private DonutHoverPart hoveredPart = DonutHoverPart.None;
    private Point lastCenter;
    private double lastRadius;
    private double lastThickness;
    private double lastInputSweep;
    private bool lastValidSplit;

    private static void OnDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is UsageDonutChart chart)
            chart.ClearHover();
    }

    public double InputValue { get => (double)GetValue(InputValueProperty); set => SetValue(InputValueProperty, value); }
    public double OutputValue { get => (double)GetValue(OutputValueProperty); set => SetValue(OutputValueProperty, value); }
    public string TotalText { get => (string)GetValue(TotalTextProperty); set => SetValue(TotalTextProperty, value); }
    public string CaptionText { get => (string)GetValue(CaptionTextProperty); set => SetValue(CaptionTextProperty, value); }
    public Brush InputBrush { get => (Brush)GetValue(InputBrushProperty); set => SetValue(InputBrushProperty, value); }
    public Brush OutputBrush { get => (Brush)GetValue(OutputBrushProperty); set => SetValue(OutputBrushProperty, value); }
    public Brush TrackBrush { get => (Brush)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public Brush TextBrush { get => (Brush)GetValue(TextBrushProperty); set => SetValue(TextBrushProperty, value); }
    public Brush MutedBrush { get => (Brush)GetValue(MutedBrushProperty); set => SetValue(MutedBrushProperty, value); }
    public ChartTooltipModel? InputTooltip { get => (ChartTooltipModel?)GetValue(InputTooltipProperty); set => SetValue(InputTooltipProperty, value); }
    public ChartTooltipModel? OutputTooltip { get => (ChartTooltipModel?)GetValue(OutputTooltipProperty); set => SetValue(OutputTooltipProperty, value); }
    public ChartTooltipModel? SummaryTooltip { get => (ChartTooltipModel?)GetValue(SummaryTooltipProperty); set => SetValue(SummaryTooltipProperty, value); }

    internal string HoveredPartName => hoveredPart.ToString();

    internal Point GetPartSamplePoint(string part)
    {
        if (lastRadius <= 1) return new Point(ActualWidth / 2d, ActualHeight / 2d);
        if (string.Equals(part, "input", StringComparison.OrdinalIgnoreCase) && lastValidSplit && lastInputSweep > 0.5)
            return Polar(lastCenter, lastRadius, StartAngleDeg + lastInputSweep / 2d);
        if (string.Equals(part, "output", StringComparison.OrdinalIgnoreCase) && lastValidSplit && lastInputSweep < 359.5)
            return Polar(lastCenter, lastRadius, StartAngleDeg + lastInputSweep + (360d - lastInputSweep) / 2d);
        return lastCenter;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        UpdateHoverAt(e.GetPosition(this));
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        ClearHover();
    }

    internal void UpdateHoverAt(Point point)
    {
        var part = HitTestPart(point);
        var changed = part != hoveredPart;
        hoveredPart = part;

        if (part != DonutHoverPart.None)
        {
            var model = ResolveTooltipModel(part);
            if (ChartHover.GetIsOverlayHost(this))
            {
                ToolTip = null;
                ChartHover.RaiseHover(this, model, lastCenter, ChartTooltipPlacement.OutsideElement);
            }
            else if (changed)
            {
                ToolTip = model is not null
                    ? $"{model.Title}\n{string.Join(Environment.NewLine, model.Entries.Select(en => $"{en.Label}: {en.Value}"))}"
                    : null;
            }
        }
        else if (changed)
        {
            ToolTip = null;
            if (ChartHover.GetIsOverlayHost(this))
                ChartHover.RaiseHover(this, null, point);
        }

        if (changed) InvalidateVisual();
    }

    internal void ClearHover()
    {
        if (hoveredPart == DonutHoverPart.None) return;
        hoveredPart = DonutHoverPart.None;
        ToolTip = null;
        if (ChartHover.GetIsOverlayHost(this))
            ChartHover.RaiseHover(this, null, default);
        InvalidateVisual();
    }

    private DonutHoverPart HitTestPart(Point p)
    {
        if (lastRadius <= 2) return DonutHoverPart.None;
        var dx = p.X - lastCenter.X;
        var dy = p.Y - lastCenter.Y;
        var dist = Math.Sqrt(dx * dx + dy * dy);
        var outerR = lastRadius + lastThickness * 0.85;
        var innerR = Math.Max(4d, lastRadius - lastThickness * 0.85);
        if (dist > outerR) return DonutHoverPart.None;
        if (dist < innerR || !lastValidSplit) return DonutHoverPart.Summary;

        // Polar uses (degrees - 90) so 0° is top (12 o'clock) moving clockwise.
        var deg = Math.Atan2(dy, dx) * (180d / Math.PI) + 90d;
        var rel = ((deg - StartAngleDeg) % 360d + 360d) % 360d;
        if (lastInputSweep >= 359.5) return DonutHoverPart.Input;
        if (lastInputSweep <= 0.5) return DonutHoverPart.Output;
        return rel <= lastInputSweep ? DonutHoverPart.Input : DonutHoverPart.Output;
    }

    private ChartTooltipModel? ResolveTooltipModel(DonutHoverPart part)
    {
        var explicitModel = part switch
        {
            DonutHoverPart.Input => InputTooltip,
            DonutHoverPart.Output => OutputTooltip,
            DonutHoverPart.Summary => SummaryTooltip,
            _ => null
        };
        if (explicitModel is not null) return explicitModel;

        if (!lastValidSplit)
            return new ChartTooltipModel(Loc.T("Usage.0007"), CaptionText, [new ChartTooltipEntry(Loc.T("Usage.0006"), TotalText ?? "—", ChartSwatchRole.Neutral)]);

        var total = InputValue + OutputValue;
        var inPct = (InputValue * 100d / total).ToString("0.0", CultureInfo.InvariantCulture) + "%";
        var outPct = (OutputValue * 100d / total).ToString("0.0", CultureInfo.InvariantCulture) + "%";
        return part switch
        {
            DonutHoverPart.Input => new ChartTooltipModel(
                Loc.T("Usage.0008"),
                inPct,
                [
                    new ChartTooltipEntry(Loc.T("Usage.0002"), MetricText.Readable((long)Math.Round(InputValue)), ChartSwatchRole.Input, inPct, IsEmphasized: true),
                    new ChartTooltipEntry(Loc.T("Usage.0003"), MetricText.Readable((long)Math.Round(OutputValue)), ChartSwatchRole.Output, outPct),
                    new ChartTooltipEntry(Loc.T("Usage.0006"), TotalText ?? "—", ChartSwatchRole.Neutral)
                ]),
            DonutHoverPart.Output => new ChartTooltipModel(
                Loc.T("Usage.0009"),
                outPct,
                [
                    new ChartTooltipEntry(Loc.T("Usage.0003"), MetricText.Readable((long)Math.Round(OutputValue)), ChartSwatchRole.Output, outPct, IsEmphasized: true),
                    new ChartTooltipEntry(Loc.T("Usage.0002"), MetricText.Readable((long)Math.Round(InputValue)), ChartSwatchRole.Input, inPct),
                    new ChartTooltipEntry(Loc.T("Usage.0006"), TotalText ?? "—", ChartSwatchRole.Neutral)
                ]),
            _ => new ChartTooltipModel(
                Loc.T("Usage.0007"),
                null,
                [
                    new ChartTooltipEntry(Loc.T("Usage.0002"), MetricText.Readable((long)Math.Round(InputValue)), ChartSwatchRole.Input, inPct),
                    new ChartTooltipEntry(Loc.T("Usage.0003"), MetricText.Readable((long)Math.Round(OutputValue)), ChartSwatchRole.Output, outPct),
                    new ChartTooltipEntry(Loc.T("Usage.0006"), TotalText ?? "—", ChartSwatchRole.Neutral)
                ])
        };
    }

    protected override void OnRender(DrawingContext drawing)
    {
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));

        var size = Math.Min(ActualWidth, ActualHeight);
        if (size < 24) return;

        var thickness = Math.Clamp(size * 0.14, 7, 14);
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var radius = (size - thickness) / 2 - 2.5;
        if (radius <= 2) return;

        lastCenter = center;
        lastRadius = radius;
        lastThickness = thickness;

        var trackPen = new Pen(TrackBrush ?? Brushes.LightGray, thickness);
        trackPen.Freeze();
        drawing.DrawEllipse(null, trackPen, center, radius, radius);

        var input = InputValue;
        var output = OutputValue;
        var validSplit = !double.IsNaN(input) && !double.IsNaN(output) && input >= 0 && output >= 0 && (input + output) > 0;
        lastValidSplit = validSplit;
        lastInputSweep = 0d;

        if (validSplit)
        {
            var total = input + output;
            var inputSweep = 360d * (input / total);
            lastInputSweep = inputSweep;
            var outputSweep = 360d - inputSweep;
            var bothPresent = input > 0 && output > 0;
            // Two adjacent round caps extend by half a stroke width each (~thickness total along circumference).
            var roundGap = bothPresent ? (thickness / Math.Max(1d, radius)) * (180d / Math.PI) + 4d : 0d;
            var useRoundCaps = !bothPresent || (inputSweep > roundGap + 4d && outputSweep > roundGap + 4d);
            var gap = !bothPresent ? 0d : useRoundCaps ? roundGap : 4d;
            var cap = useRoundCaps ? PenLineCap.Round : PenLineCap.Flat;

            var inputThick = hoveredPart == DonutHoverPart.Input ? thickness + 2.5 : thickness;
            var outputThick = hoveredPart == DonutHoverPart.Output ? thickness + 2.5 : thickness;
            var inputOpacity = hoveredPart == DonutHoverPart.Output ? 0.42 : 1.0;
            var outputOpacity = hoveredPart == DonutHoverPart.Input ? 0.42 : 1.0;

            if (inputSweep > gap + 0.5)
            {
                if (inputOpacity < 1.0) drawing.PushOpacity(inputOpacity);
                DrawArc(drawing, center, radius, inputThick, InputBrush ?? Brushes.SeaGreen, StartAngleDeg + gap / 2, inputSweep - gap, cap);
                if (inputOpacity < 1.0) drawing.Pop();
            }
            if (outputSweep > gap + 0.5)
            {
                if (outputOpacity < 1.0) drawing.PushOpacity(outputOpacity);
                DrawArc(drawing, center, radius, outputThick, OutputBrush ?? Brushes.DarkOrange, StartAngleDeg + inputSweep + gap / 2, outputSweep - gap, cap);
                if (outputOpacity < 1.0) drawing.Pop();
            }
        }

        if (hoveredPart == DonutHoverPart.Summary)
        {
            var ringPen = new Pen(InputBrush ?? Brushes.SeaGreen, 1.25);
            ringPen.Freeze();
            drawing.PushOpacity(0.35);
            drawing.DrawEllipse(null, ringPen, center, Math.Max(2, radius - thickness * 0.65), Math.Max(2, radius - thickness * 0.65));
            drawing.Pop();
        }

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var totalFont = new Typeface(new FontFamily("Segoe UI Variable Display, Microsoft YaHei UI, Segoe UI"),
            FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        var captionFont = new Typeface(new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI"),
            FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

        var primary = new FormattedText(TotalText ?? "—", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            totalFont, Math.Clamp(size * 0.165, 11, 18), TextBrush ?? Brushes.Black, dpi)
        {
            MaxTextWidth = radius * 1.45,
            Trimming = TextTrimming.CharacterEllipsis
        };
        var caption = new FormattedText(CaptionText ?? string.Empty, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            captionFont, Math.Clamp(size * 0.105, 9, 12), MutedBrush ?? Brushes.Gray, dpi);

        var totalH = primary.Height + (string.IsNullOrWhiteSpace(CaptionText) ? 0 : caption.Height - 1);
        var topY = center.Y - totalH / 2;
        drawing.DrawText(primary, new Point(center.X - primary.Width / 2, topY));
        if (!string.IsNullOrWhiteSpace(CaptionText))
            drawing.DrawText(caption, new Point(center.X - caption.Width / 2, topY + primary.Height - 1));
    }

    private static void DrawArc(DrawingContext drawing, Point center, double radius, double thickness, Brush brush, double startDeg, double sweepDeg, PenLineCap cap)
    {
        var pen = new Pen(brush, thickness) { StartLineCap = cap, EndLineCap = cap };
        pen.Freeze();
        if (sweepDeg >= 359.5)
        {
            drawing.DrawEllipse(null, pen, center, radius, radius);
            return;
        }
        var p0 = Polar(center, radius, startDeg);
        var p1 = Polar(center, radius, startDeg + sweepDeg);
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(p0, false, false);
            ctx.ArcTo(p1, new Size(radius, radius), 0, sweepDeg > 180d, SweepDirection.Clockwise, true, false);
        }
        geo.Freeze();
        drawing.DrawGeometry(null, pen, geo);
    }

    private static Point Polar(Point center, double radius, double degrees)
    {
        var rad = (degrees - 90d) * Math.PI / 180d;
        return new Point(center.X + radius * Math.Cos(rad), center.Y + radius * Math.Sin(rad));
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new DonutAutomationPeer(this);

    private sealed class DonutAutomationPeer(UsageDonutChart owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        protected override string GetClassNameCore() => nameof(UsageDonutChart);
    }
}
