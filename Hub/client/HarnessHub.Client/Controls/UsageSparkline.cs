using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace HarnessHub.Client.Controls;

/// <summary>One interactive point on a KPI card <see cref="UsageSparkline"/>.</summary>
public sealed record UsageSparklinePoint(double Value, ChartTooltipModel Tooltip);

/// <summary>
/// Compact interactive area+line sparkline for KPI summary cards. Renders nothing when fewer than two daily points
/// exist or all values are NaN, so missing history never appears as a synthetic wave.
/// </summary>
public sealed class UsageSparkline : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(IReadOnlyList<double>), typeof(UsageSparkline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnDataChanged));

    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(
        nameof(Points), typeof(IReadOnlyList<UsageSparklinePoint>), typeof(UsageSparkline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnDataChanged));

    public static readonly DependencyProperty StrokeBrushProperty = DependencyProperty.Register(
        nameof(StrokeBrush), typeof(Brush), typeof(UsageSparkline),
        new FrameworkPropertyMetadata(Brushes.SeaGreen, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SurfaceBrushProperty = DependencyProperty.Register(
        nameof(SurfaceBrush), typeof(Brush), typeof(UsageSparkline),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    private const double HorizontalPadding = 2d;
    private Point?[] renderedPoints = [];
    private int? hoveredSourceIndex;

    private static void OnDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is UsageSparkline spark)
            spark.ClearHover();
    }

    public IReadOnlyList<double>? Values
    {
        get => (IReadOnlyList<double>?)GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public IReadOnlyList<UsageSparklinePoint>? Points
    {
        get => (IReadOnlyList<UsageSparklinePoint>?)GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    public Brush StrokeBrush
    {
        get => (Brush)GetValue(StrokeBrushProperty);
        set => SetValue(StrokeBrushProperty, value);
    }

    public Brush SurfaceBrush
    {
        get => (Brush)GetValue(SurfaceBrushProperty);
        set => SetValue(SurfaceBrushProperty, value);
    }

    internal int? HoveredIndex => hoveredSourceIndex;

    internal Point? GetPointPosition(int sourceIndex) =>
        sourceIndex >= 0 && sourceIndex < renderedPoints.Length ? renderedPoints[sourceIndex] : null;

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
        var pts = Points;
        if (pts is null || renderedPoints.Length < 2 || pts.Count != renderedPoints.Length)
        {
            ClearHover();
            return;
        }

        if (point.X < -2 || point.X > ActualWidth + 2 || point.Y < -2 || point.Y > ActualHeight + 2)
        {
            ClearHover();
            return;
        }

        var last = pts.Count - 1;
        var plotWidth = Math.Max(1, ActualWidth - HorizontalPadding * 2);
        var fraction = Math.Clamp((point.X - HorizontalPadding) / plotWidth, 0d, 1d);
        var index = (int)Math.Round(fraction * last);
        var changed = index != hoveredSourceIndex;
        hoveredSourceIndex = index;
        var model = pts[index].Tooltip;
        if (ChartHover.GetIsOverlayHost(this))
        {
            ToolTip = null;
            var anchor = renderedPoints[index] ?? new Point(HorizontalPadding + plotWidth * index / last, ActualHeight / 2d);
            ChartHover.RaiseHover(this, model, new Point(anchor.X, Math.Max(0, anchor.Y - 4d)));
        }
        else if (changed)
        {
            ToolTip = $"{model.Title}\n{string.Join(Environment.NewLine, model.Entries.Select(en => $"{en.Label}: {en.Value}"))}";
        }

        if (changed) InvalidateVisual();
    }

    internal void ClearHover()
    {
        if (hoveredSourceIndex is null) return;
        hoveredSourceIndex = null;
        ToolTip = null;
        if (ChartHover.GetIsOverlayHost(this))
            ChartHover.RaiseHover(this, null, default);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        renderedPoints = [];
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));

        var richPts = Points;
        var rawCount = richPts?.Count ?? Values?.Count ?? 0;
        if (rawCount < 2 || ActualWidth < 8 || ActualHeight < 8) return;

        var valid = new List<(int Index, double Value)>(rawCount);
        var max = 0d;
        for (var i = 0; i < rawCount; i++)
        {
            var v = richPts is not null ? richPts[i].Value : Values![i];
            if (double.IsNaN(v) || double.IsInfinity(v) || v < 0) continue;
            valid.Add((i, v));
            if (v > max) max = v;
        }
        if (valid.Count == 0) return;

        const double padTop = 3;
        const double padBottom = 2;
        var plotW = Math.Max(1, ActualWidth - HorizontalPadding * 2);
        var plotH = Math.Max(1, ActualHeight - padTop - padBottom);
        var scaleMax = max > 0 ? max : 1d;

        renderedPoints = new Point?[rawCount];
        foreach (var (index, value) in valid)
        {
            var x = HorizontalPadding + plotW * index / (rawCount - 1);
            var y = padTop + plotH * (1d - value / scaleMax);
            renderedPoints[index] = new Point(x, y);
        }

        var stroke = StrokeBrush ?? Brushes.SeaGreen;
        Brush? fill = null;
        if (!UsageTrendChart.IsHighContrastActive(this) && stroke is SolidColorBrush solid && max > 0)
        {
            fill = new LinearGradientBrush(
                Color.FromArgb(72, solid.Color.R, solid.Color.G, solid.Color.B),
                Color.FromArgb(4, solid.Color.R, solid.Color.G, solid.Color.B),
                new Point(0, 0), new Point(0, 1));
            fill.Freeze();

        }

        var pen = new Pen(stroke, 1.75) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        pen.Freeze();

        for (var first = 0; first < rawCount; first++)
        {
            if (renderedPoints[first] is null) continue;
            var end = first + 1;
            while (end < rawCount && renderedPoints[end] is not null) end++;
            DrawSegment(drawing, first, end, fill, pen, padTop + plotH);
            first = end - 1;
        }

        if (hoveredSourceIndex is { } active && active < rawCount && renderedPoints[active] is { } ap)
        {
            var guidePen = new Pen(stroke, 1) { DashStyle = DashStyles.Dot };
            guidePen.Freeze();
            drawing.PushOpacity(0.55);
            drawing.DrawLine(guidePen, new Point(ap.X, padTop), new Point(ap.X, padTop + plotH));
            drawing.Pop();

            var dotStroke = new Pen(SurfaceBrush ?? Brushes.White, 1.5);
            dotStroke.Freeze();
            drawing.DrawEllipse(stroke, dotStroke, ap, 3.2, 3.2);
        }
    }

    private void DrawSegment(DrawingContext drawing, int first, int end, Brush? fill, Pen pen, double baseline)
    {
        var startPoint = renderedPoints[first]!.Value;
        if (end == first + 1)
        {
            drawing.DrawEllipse(pen.Brush, null, startPoint, 1.25, 1.25);
            return;
        }

        if (fill is not null)
        {
            var area = new StreamGeometry();
            using (var context = area.Open())
            {
                context.BeginFigure(new Point(startPoint.X, baseline), true, true);
                for (var i = first; i < end; i++) context.LineTo(renderedPoints[i]!.Value, false, false);
                context.LineTo(new Point(renderedPoints[end - 1]!.Value.X, baseline), false, false);
            }
            area.Freeze();
            drawing.DrawGeometry(fill, null, area);
        }

        var line = new StreamGeometry();
        using (var context = line.Open())
        {
            context.BeginFigure(startPoint, false, false);
            for (var i = first + 1; i < end; i++) context.LineTo(renderedPoints[i]!.Value, true, true);
        }
        line.Freeze();
        drawing.DrawGeometry(null, pen, line);
    }
}
