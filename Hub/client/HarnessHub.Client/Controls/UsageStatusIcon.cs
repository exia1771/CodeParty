using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace HarnessHub.Client.Controls;

public enum UsageStatusKind
{
    Complete,
    Partial,
    Zero,
    Unknown
}

/// <summary>
/// Crisp 15px circular status indicator shared by the detail table legend and status column:
/// Partial (half-filled circle), Complete (check circle), Zero (hollow ring), Unknown (question circle).
/// </summary>
public sealed class UsageStatusIcon : FrameworkElement
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(UsageStatusKind), typeof(UsageStatusIcon),
        new FrameworkPropertyMetadata(UsageStatusKind.Unknown, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AccentBrushProperty = DependencyProperty.Register(
        nameof(AccentBrush), typeof(Brush), typeof(UsageStatusIcon),
        new FrameworkPropertyMetadata(Brushes.SeaGreen, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MutedBrushProperty = DependencyProperty.Register(
        nameof(MutedBrush), typeof(Brush), typeof(UsageStatusIcon),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public UsageStatusIcon()
    {
        Width = 15;
        Height = 15;
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = HorizontalAlignment.Center;
    }

    public UsageStatusKind Kind
    {
        get => (UsageStatusKind)GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public Brush AccentBrush
    {
        get => (Brush)GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public Brush MutedBrush
    {
        get => (Brush)GetValue(MutedBrushProperty);
        set => SetValue(MutedBrushProperty, value);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size < 8) return;

        var center = new Point(ActualWidth / 2d, ActualHeight / 2d);
        var strokeWidth = 1.35;
        var radius = (size - strokeWidth) / 2d - 0.5;
        if (radius <= 2) return;

        var accent = AccentBrush ?? Brushes.SeaGreen;
        var muted = MutedBrush ?? Brushes.Gray;

        switch (Kind)
        {
            case UsageStatusKind.Partial:
            {
                var leftHalf = new StreamGeometry();
                using (var ctx = leftHalf.Open())
                {
                    ctx.BeginFigure(new Point(center.X, center.Y - radius), true, true);
                    ctx.ArcTo(new Point(center.X, center.Y + radius), new Size(radius, radius), 0, false, SweepDirection.Counterclockwise, true, false);
                }
                leftHalf.Freeze();
                drawing.DrawGeometry(accent, null, leftHalf);

                var pen = new Pen(accent, strokeWidth);
                pen.Freeze();
                drawing.DrawEllipse(null, pen, center, radius, radius);
                break;
            }
            case UsageStatusKind.Complete:
            {
                var pen = new Pen(accent, strokeWidth);
                pen.Freeze();
                drawing.DrawEllipse(null, pen, center, radius, radius);

                var check = new StreamGeometry();
                using (var ctx = check.Open())
                {
                    ctx.BeginFigure(new Point(center.X - radius * 0.44, center.Y + radius * 0.02), false, false);
                    ctx.LineTo(new Point(center.X - radius * 0.10, center.Y + radius * 0.36), true, true);
                    ctx.LineTo(new Point(center.X + radius * 0.46, center.Y - radius * 0.30), true, true);
                }
                check.Freeze();
                var checkPen = new Pen(accent, 1.45)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                    LineJoin = PenLineJoin.Round
                };
                checkPen.Freeze();
                drawing.DrawGeometry(null, checkPen, check);
                break;
            }
            case UsageStatusKind.Zero:
            {
                var pen = new Pen(muted, strokeWidth);
                pen.Freeze();
                drawing.DrawEllipse(null, pen, center, radius, radius);
                break;
            }
            default:
            {
                var pen = new Pen(muted, strokeWidth);
                pen.Freeze();
                drawing.DrawEllipse(null, pen, center, radius, radius);

                var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
                var tf = new Typeface(new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI"),
                    FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
                var ft = new FormattedText("?", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    tf, Math.Max(8.5, size * 0.62), muted, dpi);
                drawing.DrawText(ft, new Point(center.X - ft.Width / 2d, center.Y - ft.Height / 2d - 0.3));
                break;
            }
        }
    }
}
