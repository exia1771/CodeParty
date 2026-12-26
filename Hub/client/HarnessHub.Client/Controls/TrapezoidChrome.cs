using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace HarnessHub.Client.Controls;

/// <summary>
/// Renders an inverted trapezoid tab attached flush to a top edge (header divider or roll-down shade bottom),
/// keeping a constant side slope regardless of label width or DPI scaling.
/// </summary>
public sealed class TrapezoidChrome : Decorator
{
    public static readonly DependencyProperty BackgroundProperty = DependencyProperty.Register(
        nameof(Background), typeof(Brush), typeof(TrapezoidChrome),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BorderBrushProperty = DependencyProperty.Register(
        nameof(BorderBrush), typeof(Brush), typeof(TrapezoidChrome),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BorderThicknessProperty = DependencyProperty.Register(
        nameof(BorderThickness), typeof(double), typeof(TrapezoidChrome),
        new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsArrange | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SlopeProperty = DependencyProperty.Register(
        nameof(Slope), typeof(double), typeof(TrapezoidChrome),
        new FrameworkPropertyMetadata(12d, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(
        nameof(CornerRadius), typeof(double), typeof(TrapezoidChrome),
        new FrameworkPropertyMetadata(7d, FrameworkPropertyMetadataOptions.AffectsArrange | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PaddingProperty = DependencyProperty.Register(
        nameof(Padding), typeof(Thickness), typeof(TrapezoidChrome),
        new FrameworkPropertyMetadata(new Thickness(0), FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public Brush? Background
    {
        get => (Brush?)GetValue(BackgroundProperty);
        set => SetValue(BackgroundProperty, value);
    }

    public Brush? BorderBrush
    {
        get => (Brush?)GetValue(BorderBrushProperty);
        set => SetValue(BorderBrushProperty, value);
    }

    public double BorderThickness
    {
        get => (double)GetValue(BorderThicknessProperty);
        set => SetValue(BorderThicknessProperty, value);
    }

    public double Slope
    {
        get => (double)GetValue(SlopeProperty);
        set => SetValue(SlopeProperty, value);
    }

    public double CornerRadius
    {
        get => (double)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public Thickness Padding
    {
        get => (Thickness)GetValue(PaddingProperty);
        set => SetValue(PaddingProperty, value);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        var pad = Padding;
        var extraHorizontal = pad.Left + pad.Right;
        var extraVertical = pad.Top + pad.Bottom;
        if (Child is null) return new Size(Math.Max(0, extraHorizontal), Math.Max(0, extraVertical));

        var inner = new Size(
            Math.Max(0, constraint.Width - extraHorizontal),
            Math.Max(0, constraint.Height - extraVertical));
        Child.Measure(inner);
        return new Size(Child.DesiredSize.Width + extraHorizontal, Child.DesiredSize.Height + extraVertical);
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        if (Child is not null)
        {
            var pad = Padding;
            Child.Arrange(new Rect(
                pad.Left,
                pad.Top,
                Math.Max(0, arrangeSize.Width - pad.Left - pad.Right),
                Math.Max(0, arrangeSize.Height - pad.Top - pad.Bottom)));
            Child.Clip = BuildInteriorClipGeometry(arrangeSize, pad);
        }
        return arrangeSize;
    }

    /// <summary>
    /// Clips child visuals and hit-testing strictly inside the trapezoid stroke (left/right slopes and bottom corners)
    /// so hover/pressed fills never bleed over or outside the border.
    /// </summary>
    internal Geometry? BuildInteriorClipGeometry(Size size, Thickness pad)
    {
        var width = size.Width;
        var height = size.Height;
        if (width <= 2 || height <= 2) return null;

        var stroke = Math.Max(0, BorderThickness);
        var half = stroke * 0.5;
        var slope = Math.Clamp(Slope, 0, Math.Max(0, width * 0.35));
        var bottomWidth = Math.Max(0, width - 2 * slope);
        var radius = Math.Clamp(CornerRadius, 0, Math.Min(height - stroke, bottomWidth * 0.5));

        var strokeBottomY = Math.Max(1d, height - half);
        var sideLength = Math.Sqrt(slope * slope + strokeBottomY * strokeBottomY);
        var horizontalInset = stroke > 0 ? half + half * sideLength / strokeBottomY : 0;
        var verticalInset = stroke;
        var clipBottomY = Math.Max(0, height - verticalInset);
        var innerSlope = slope * clipBottomY / strokeBottomY;
        var innerRadius = Math.Max(0, radius - half);
        if (width - 2 * horizontalInset <= 1 || clipBottomY <= 1) return null;

        var geometry = BuildGeometry(width, height, innerSlope, innerRadius, horizontalInset, verticalInset, closedTop: true, offsetX: -pad.Left, offsetY: -pad.Top);
        return geometry;
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 2 || height <= 2) return;

        var stroke = Math.Max(0, BorderThickness);
        var half = stroke * 0.5;
        var slope = Math.Clamp(Slope, 0, Math.Max(0, width * 0.35));
        var bottomWidth = Math.Max(0, width - 2 * slope);
        var radius = Math.Clamp(CornerRadius, 0, Math.Min(height - stroke, bottomWidth * 0.5));

        var fillGeometry = BuildGeometry(width, height, slope, radius, inset: half, closedTop: true);
        if (Background is { } fill)
        {
            drawing.DrawGeometry(fill, null, fillGeometry);
        }

        if (stroke > 0 && BorderBrush is { } border)
        {
            var strokeGeometry = BuildGeometry(width, height, slope, radius, inset: half, closedTop: false);
            var pen = new Pen(border, stroke)
            {
                LineJoin = PenLineJoin.Round,
                StartLineCap = PenLineCap.Flat,
                EndLineCap = PenLineCap.Flat
            };
            pen.Freeze();
            drawing.DrawGeometry(null, pen, strokeGeometry);
        }
    }

    private static StreamGeometry BuildGeometry(double width, double height, double slope, double radius, double inset, bool closedTop) =>
        BuildGeometry(width, height, slope, radius, horizontalInset: inset, verticalInset: inset, closedTop, offsetX: 0, offsetY: 0);

    private static StreamGeometry BuildGeometry(double width, double height, double slope, double radius,
        double horizontalInset, double verticalInset, bool closedTop, double offsetX, double offsetY)
    {
        var leftTopX = horizontalInset + offsetX;
        var rightTopX = width - horizontalInset + offsetX;
        var topY = offsetY;
        var bottomY = height - verticalInset + offsetY;
        var leftBottomX = slope + horizontalInset + offsetX;
        var rightBottomX = width - slope - horizontalInset + offsetX;

        // Compute the tangent points on the left/right sloped sides so the rounded corners join seamlessly.
        var sideHeight = Math.Max(0, height - verticalInset);
        var sideLength = Math.Sqrt(slope * slope + sideHeight * sideHeight);
        var cornerOffset = sideLength > 0.001 ? Math.Min(radius, sideLength * 0.45) : 0;
        var dx = sideLength > 0.001 ? slope / sideLength * cornerOffset : 0;
        var dy = sideLength > 0.001 ? sideHeight / sideLength * cornerOffset : 0;
        var flatCorner = Math.Min(cornerOffset, Math.Max(0, (rightBottomX - leftBottomX) * 0.5));

        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(new Point(leftTopX, topY), isFilled: closedTop, isClosed: closedTop);
            if (flatCorner > 0.25)
            {
                context.LineTo(new Point(leftBottomX - dx, bottomY - dy), isStroked: true, isSmoothJoin: true);
                context.QuadraticBezierTo(new Point(leftBottomX, bottomY), new Point(leftBottomX + flatCorner, bottomY), isStroked: true, isSmoothJoin: true);
                context.LineTo(new Point(rightBottomX - flatCorner, bottomY), isStroked: true, isSmoothJoin: true);
                context.QuadraticBezierTo(new Point(rightBottomX, bottomY), new Point(rightBottomX + dx, bottomY - dy), isStroked: true, isSmoothJoin: true);
                context.LineTo(new Point(rightTopX, topY), isStroked: true, isSmoothJoin: false);
            }
            else
            {
                context.LineTo(new Point(leftBottomX, bottomY), isStroked: true, isSmoothJoin: true);
                context.LineTo(new Point(rightBottomX, bottomY), isStroked: true, isSmoothJoin: true);
                context.LineTo(new Point(rightTopX, topY), isStroked: true, isSmoothJoin: false);
            }
        }
        geometry.Freeze();
        return geometry;
    }
}
