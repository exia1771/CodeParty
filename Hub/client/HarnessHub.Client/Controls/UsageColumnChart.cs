using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.Presentation;

namespace HarnessHub.Client.Controls;

/// <summary>
/// One UTC daily (or aggregated period) bar item for <see cref="UsageColumnChart"/>.
/// Nullable primary/secondary values distinguish unknown split sides from explicit zero.
/// </summary>
public sealed record UsageColumnPoint(
    DateOnly Date,
    double? PrimaryValue,
    double? SecondaryValue,
    bool IsPartial,
    bool IsSelected,
    string TooltipText,
    DateOnly? RangeEndDate = null,
    bool HasUnattributedTotal = false,
    ChartTooltipModel? RichTooltip = null);

/// <summary>
/// Interactive UTC vertical column chart supporting both single-series columns (e.g. turns / runs)
/// and multi-segment stacked columns (e.g. Input + Output token composition). Unknown split sides are
/// never coerced to zero or attributed to Input.
/// </summary>
public sealed class UsageColumnChart : FrameworkElement
{
    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(
        nameof(Points), typeof(IReadOnlyList<UsageColumnPoint>), typeof(UsageColumnChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnDataChanged));

    public static readonly DependencyProperty IsStackedProperty = DependencyProperty.Register(
        nameof(IsStacked), typeof(bool), typeof(UsageColumnChart),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PrimaryBrushProperty = DependencyProperty.Register(
        nameof(PrimaryBrush), typeof(Brush), typeof(UsageColumnChart),
        new FrameworkPropertyMetadata(Brushes.SeaGreen, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SecondaryBrushProperty = DependencyProperty.Register(
        nameof(SecondaryBrush), typeof(Brush), typeof(UsageColumnChart),
        new FrameworkPropertyMetadata(Brushes.DarkOrange, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GridBrushProperty = DependencyProperty.Register(
        nameof(GridBrush), typeof(Brush), typeof(UsageColumnChart),
        new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TextBrushProperty = DependencyProperty.Register(
        nameof(TextBrush), typeof(Brush), typeof(UsageColumnChart),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SelectionBrushProperty = DependencyProperty.Register(
        nameof(SelectionBrush), typeof(Brush), typeof(UsageColumnChart),
        new FrameworkPropertyMetadata(Brushes.Teal, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SelectPointCommandProperty = DependencyProperty.Register(
        nameof(SelectPointCommand), typeof(ICommand), typeof(UsageColumnChart),
        new PropertyMetadata(null));

    private int? hoveredIndex;
    private Rect lastPlotRect;
    private double lastAxisMax = 4d;

    public UsageColumnChart()
    {
        Cursor = Cursors.Hand;
    }

    private static void OnDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is UsageColumnChart chart)
            chart.ClearHover();
    }

    public IReadOnlyList<UsageColumnPoint>? Points
    {
        get => (IReadOnlyList<UsageColumnPoint>?)GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    public bool IsStacked
    {
        get => (bool)GetValue(IsStackedProperty);
        set => SetValue(IsStackedProperty, value);
    }

    public Brush PrimaryBrush { get => (Brush)GetValue(PrimaryBrushProperty); set => SetValue(PrimaryBrushProperty, value); }
    public Brush SecondaryBrush { get => (Brush)GetValue(SecondaryBrushProperty); set => SetValue(SecondaryBrushProperty, value); }
    public Brush GridBrush { get => (Brush)GetValue(GridBrushProperty); set => SetValue(GridBrushProperty, value); }
    public Brush TextBrush { get => (Brush)GetValue(TextBrushProperty); set => SetValue(TextBrushProperty, value); }
    public Brush SelectionBrush { get => (Brush)GetValue(SelectionBrushProperty); set => SetValue(SelectionBrushProperty, value); }
    public ICommand? SelectPointCommand { get => (ICommand?)GetValue(SelectPointCommandProperty); set => SetValue(SelectPointCommandProperty, value); }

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

    internal int? HoveredIndex => hoveredIndex;

    internal Point? GetSlotCenter(int index)
    {
        var pts = Points;
        if (pts is null || index < 0 || index >= pts.Count || lastPlotRect.Width <= 1) return null;
        var slotW = lastPlotRect.Width / pts.Count;
        var x = lastPlotRect.Left + (index + 0.5) * slotW;
        return new Point(x, lastPlotRect.Top + lastPlotRect.Height * 0.5);
    }

    private Point GetSlotAnchor(int index)
    {
        var pts = Points!;
        var slotW = lastPlotRect.Width / pts.Count;
        var x = lastPlotRect.Left + (index + 0.5) * slotW;
        var pt = pts[index];
        var total = IsStacked
            ? Math.Max(0d, pt.PrimaryValue ?? 0d) + Math.Max(0d, pt.SecondaryValue ?? 0d)
            : Math.Max(0d, pt.PrimaryValue ?? 0d);
        var h = total > 0 && lastAxisMax > 0
            ? Math.Max(2d, Math.Clamp(total / lastAxisMax, 0d, 1d) * lastPlotRect.Height)
            : 6d;
        return new Point(x, Math.Max(lastPlotRect.Top, lastPlotRect.Bottom - h - 2d));
    }

    internal void UpdateHoverAt(Point point)
    {
        var idx = HitTestIndex(point);
        var changed = idx != hoveredIndex;
        hoveredIndex = idx;

        if (idx is { } i && Points is { } pts && i < pts.Count)
        {
            var pt = pts[i];
            if (ChartHover.GetIsOverlayHost(this))
            {
                ToolTip = null;
                var model = pt.RichTooltip ?? ChartHover.FromPlainText(pt.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), pt.TooltipText);
                ChartHover.RaiseHover(this, model, GetSlotAnchor(i), ChartTooltipPlacement.PreferSide);
            }
            else if (changed)
            {
                ToolTip = pt.TooltipText;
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
        if (hoveredIndex is null) return;
        hoveredIndex = null;
        ToolTip = null;
        if (ChartHover.GetIsOverlayHost(this))
            ChartHover.RaiseHover(this, null, default);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        var idx = HitTestIndex(e.GetPosition(this));
        if (idx is { } i && Points is { } pts && i < pts.Count && SelectPointCommand?.CanExecute(pts[i]) == true)
            SelectPointCommand.Execute(pts[i]);
    }

    private int? HitTestIndex(Point p)
    {
        var pts = Points;
        if (pts is null || pts.Count == 0 || lastPlotRect.Width <= 1) return null;
        if (p.X < lastPlotRect.Left - 4 || p.X > lastPlotRect.Right + 4 || p.Y < lastPlotRect.Top - 6 || p.Y > lastPlotRect.Bottom + 14)
            return null;
        var slotW = lastPlotRect.Width / pts.Count;
        var idx = (int)Math.Floor((p.X - lastPlotRect.Left) / slotW);
        return Math.Clamp(idx, 0, pts.Count - 1);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));

        var pts = Points;
        if (pts is null || pts.Count == 0 || ActualWidth < 80 || ActualHeight < 64) return;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var typeface = new Typeface(new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI"),
            FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var highContrast = UsageTrendChart.IsHighContrastActive(this);

        var maxData = 0d;
        foreach (var pt in pts)
        {
            var total = IsStacked
                ? Math.Max(0d, pt.PrimaryValue ?? 0d) + Math.Max(0d, pt.SecondaryValue ?? 0d)
                : Math.Max(0d, pt.PrimaryValue ?? 0d);
            if (total > maxData) maxData = total;
        }
        var axisMax = NiceAxisCeiling(maxData);
        lastAxisMax = axisMax;
        const int tickCount = 4;

        const double leftPad = 38d;
        const double rightPad = 8d;
        const double topPad = 8d;
        const double bottomPad = 20d;
        var plot = new Rect(leftPad, topPad, Math.Max(20, ActualWidth - leftPad - rightPad), Math.Max(20, ActualHeight - topPad - bottomPad));
        lastPlotRect = plot;

        var gridPen = new Pen(GridBrush ?? Brushes.LightGray, 1);
        gridPen.Freeze();
        var textBrush = TextBrush ?? Brushes.Gray;

        for (var step = 0; step <= tickCount; step++)
        {
            var ratio = (double)step / tickCount;
            var y = Math.Round(plot.Bottom - ratio * plot.Height) + 0.5;
            if (step > 0 && !highContrast)
            {
                drawing.PushOpacity(0.5);
                drawing.DrawLine(gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
                drawing.Pop();
            }
            else
            {
                drawing.DrawLine(gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            }

            var val = (long)Math.Round(axisMax * ratio);
            var ft = new FormattedText(MetricText.Readable(val), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                typeface, 10d, textBrush, dpi);
            drawing.DrawText(ft, new Point(Math.Max(0, leftPad - ft.Width - 6d), y - ft.Height / 2d));
        }

        var slotW = plot.Width / pts.Count;
        var barW = Math.Clamp(slotW * 0.64, 3d, 26d);
        var primaryBrush = PrimaryBrush ?? Brushes.SeaGreen;
        var secondaryBrush = SecondaryBrush ?? Brushes.DarkOrange;
        var selBrush = SelectionBrush ?? primaryBrush;
        Pen? hcSecondaryPen = null;
        if (highContrast)
        {
            hcSecondaryPen = new Pen(SystemColors.WindowTextBrush, 1);
            hcSecondaryPen.Freeze();
        }

        var hoverOutlinePen = new Pen(selBrush, 1.5);
        hoverOutlinePen.Freeze();

        for (var i = 0; i < pts.Count; i++)
        {
            var pt = pts[i];
            var slotLeft = plot.Left + i * slotW;
            var centerX = slotLeft + slotW / 2d;
            var isHovered = i == hoveredIndex;

            if (isHovered || pt.IsSelected)
            {
                drawing.PushOpacity(pt.IsSelected ? 0.18 : 0.14);
                drawing.DrawRoundedRectangle(selBrush, null, new Rect(slotLeft + 1, plot.Top, Math.Max(2, slotW - 2), plot.Height), 3, 3);
                drawing.Pop();
            }

            var barLeft = centerX - barW / 2d;
            var primary = pt.PrimaryValue is { } pv && pv > 0 ? pv : 0d;
            var secondary = IsStacked && pt.SecondaryValue is { } sv && sv > 0 ? sv : 0d;

            if (!IsStacked)
            {
                if (primary <= 0) continue;
                var h = Math.Max(2d, Math.Clamp(primary / axisMax, 0d, 1d) * plot.Height);
                var rect = new Rect(barLeft, plot.Bottom - h, barW, h);
                var r = Math.Min(3d, Math.Min(barW / 2d, h / 2d));
                DrawTopRoundedBar(drawing, rect, r, primaryBrush, isHovered ? hoverOutlinePen : null);
            }
            else
            {
                var total = primary + secondary;
                if (total <= 0)
                {
                    if (pt.HasUnattributedTotal)
                    {
                        // Subtle neutral baseline marker for buckets whose total is known without input/output split.
                        drawing.PushOpacity(highContrast ? 0.85 : isHovered ? 0.72 : 0.42);
                        drawing.DrawRoundedRectangle(textBrush, isHovered ? hoverOutlinePen : null, new Rect(barLeft, plot.Bottom - 3d, barW, 3d), 1.2, 1.2);
                        drawing.Pop();
                    }
                    continue;
                }

                var totalH = Math.Max(2d, Math.Clamp(total / axisMax, 0d, 1d) * plot.Height);
                var primaryH = primary > 0 ? Math.Max(secondary > 0 ? 1.5d : 2d, totalH * (primary / total)) : 0d;
                var secondaryH = secondary > 0 ? Math.Max(1.5d, totalH - primaryH) : 0d;
                if (primaryH + secondaryH > plot.Height)
                {
                    var scale = plot.Height / (primaryH + secondaryH);
                    primaryH *= scale;
                    secondaryH *= scale;
                }

                var segGap = primaryH > 0 && secondaryH > 0 && (primaryH + secondaryH) > 6d ? 1d : 0d;
                if (primaryH > 0)
                {
                    var pRect = new Rect(barLeft, plot.Bottom - primaryH, barW, primaryH);
                    if (secondaryH <= 0)
                    {
                        var r = Math.Min(3d, Math.Min(barW / 2d, primaryH / 2d));
                        DrawTopRoundedBar(drawing, pRect, r, primaryBrush, isHovered ? hoverOutlinePen : null);
                    }
                    else
                    {
                        drawing.DrawRectangle(primaryBrush, isHovered ? hoverOutlinePen : null, pRect);
                    }
                }

                if (secondaryH > 0)
                {
                    var topH = Math.Max(1.5d, secondaryH - segGap);
                    var sRect = new Rect(barLeft, plot.Bottom - primaryH - segGap - topH, barW, topH);
                    var r = Math.Min(3d, Math.Min(barW / 2d, topH / 2d));
                    DrawTopRoundedBar(drawing, sRect, r, secondaryBrush, isHovered ? hoverOutlinePen : hcSecondaryPen);
                }
            }
        }

        // Non-overlapping X-axis date ticks aligned to bar centers.
        var spansYears = pts[0].Date.Year != pts[^1].Date.Year;
        var maxLabels = Math.Max(2, (int)Math.Floor(plot.Width / (spansYears ? 68d : 58d)));
        var labelStep = pts.Count <= maxLabels ? 1 : (int)Math.Ceiling((double)(pts.Count - 1) / (maxLabels - 1));
        for (var i = 0; i < pts.Count; i++)
        {
            var isLast = i == pts.Count - 1;
            if (i % labelStep != 0 && !isLast) continue;
            if (!isLast && pts.Count - 1 - i < labelStep * 0.55) continue;

            var cx = plot.Left + (i + 0.5) * slotW;
            var labelDate = isLast && pts[i].RangeEndDate is { } endD ? endD : pts[i].Date;
            var labelText = labelDate.ToString(spansYears ? "yy-MM-dd" : "MM-dd", CultureInfo.InvariantCulture);
            var ft = new FormattedText(labelText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 10d, textBrush, dpi);
            var tx = Math.Clamp(cx - ft.Width / 2d, plot.Left, Math.Max(plot.Left, plot.Right - ft.Width));
            drawing.DrawText(ft, new Point(tx, plot.Bottom + 4d));
        }
    }

    private static void DrawTopRoundedBar(DrawingContext drawing, Rect rect, double radius, Brush fill, Pen? stroke)
    {
        if (radius < 0.8 || rect.Height <= radius * 1.2)
        {
            drawing.DrawRectangle(fill, stroke, rect);
            return;
        }

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(rect.Left, rect.Bottom), true, true);
            ctx.LineTo(new Point(rect.Left, rect.Top + radius), true, false);
            ctx.ArcTo(new Point(rect.Left + radius, rect.Top), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
            ctx.LineTo(new Point(rect.Right - radius, rect.Top), true, false);
            ctx.ArcTo(new Point(rect.Right, rect.Top + radius), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
            ctx.LineTo(new Point(rect.Right, rect.Bottom), true, false);
        }
        geo.Freeze();
        drawing.DrawGeometry(fill, stroke, geo);
    }

    private static double NiceAxisCeiling(double rawMax)
    {
        if (rawMax <= 0) return 4;
        var roughStep = rawMax / 4d;
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(roughStep)));
        var residual = roughStep / magnitude;
        var niceStep = residual switch
        {
            <= 1.0 => 1.0,
            <= 1.5 => 1.5,
            <= 2.0 => 2.0,
            <= 2.5 => 2.5,
            <= 5.0 => 5.0,
            _ => 10.0
        } * magnitude;
        return Math.Max(4, niceStep * 4);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ColumnChartAutomationPeer(this);

    private sealed class ColumnChartAutomationPeer(UsageColumnChart owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        protected override string GetClassNameCore() => nameof(UsageColumnChart);
    }
}
