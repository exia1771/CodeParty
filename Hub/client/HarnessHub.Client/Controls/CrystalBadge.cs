using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using HarnessHub.Client.Behaviors;

namespace HarnessHub.Client.Controls;

/// <summary>
/// A small glossy app-icon style badge: a gradient tile with a glass gloss, a light rim and a faceted
/// mana crystal inside (2026-11-09 Exia: the session card icon "too flat, not cool at all").
/// Pointer hover sweeps a light band across the tile and makes the sparkle twinkle; reduced motion
/// skips the sweep. Colors come from the palette (Brush.Badge.*), so high contrast falls back to
/// system colors with no gloss or glow. Decorative only: the neighbouring text carries the meaning.
/// </summary>
public sealed class CrystalBadge : FrameworkElement
{
    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(Brush), typeof(CrystalBadge),
        new FrameworkPropertyMetadata(Brushes.SeaGreen, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(Brush), typeof(CrystalBadge),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SheenProperty = DependencyProperty.Register(
        nameof(Sheen), typeof(Color), typeof(CrystalBadge),
        new FrameworkPropertyMetadata(Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF), FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>0..1 position of the hover light sweep; values outside that range draw nothing.</summary>
    public static readonly DependencyProperty SweepProperty = DependencyProperty.Register(
        nameof(Sweep), typeof(double), typeof(CrystalBadge),
        new FrameworkPropertyMetadata(-1d, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>0..1 extra sparkle brightness, raised while the pointer is over the badge.</summary>
    public static readonly DependencyProperty TwinkleProperty = DependencyProperty.Register(
        nameof(Twinkle), typeof(double), typeof(CrystalBadge),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    // 24-unit design grid. A brilliant-cut gem: table, two crown facets, three pavilion facets.
    private static readonly (Point[] Points, double Opacity)[] Facets =
    [
        ([new(8, 6.5), new(16, 6.5), new(14, 10), new(10, 10)], 1.0),
        ([new(8, 6.5), new(10, 10), new(4.5, 10)], 0.78),
        ([new(16, 6.5), new(19.5, 10), new(14, 10)], 0.6),
        ([new(4.5, 10), new(10, 10), new(12, 19)], 0.72),
        ([new(10, 10), new(14, 10), new(12, 19)], 0.94),
        ([new(14, 10), new(19.5, 10), new(12, 19)], 0.52)
    ];

    private static readonly Geometry[] FacetGeometries = Facets.Select(facet => Polygon(facet.Points)).ToArray();

    static CrystalBadge()
    {
        WidthProperty.OverrideMetadata(typeof(CrystalBadge), new FrameworkPropertyMetadata(24d));
        HeightProperty.OverrideMetadata(typeof(CrystalBadge), new FrameworkPropertyMetadata(24d));
        FocusableProperty.OverrideMetadata(typeof(CrystalBadge), new FrameworkPropertyMetadata(false));
        SnapsToDevicePixelsProperty.OverrideMetadata(typeof(CrystalBadge), new FrameworkPropertyMetadata(false));
    }

    public CrystalBadge()
    {
        SetResourceReference(FillProperty, "Brush.Badge.Fill");
        SetResourceReference(GlyphProperty, "Brush.Badge.Glyph");
        SetResourceReference(SheenProperty, "Color.Glass.Sheen");
        SetResourceReference(EffectProperty, "Effect.BadgeGlow");
    }

    public Brush? Fill { get => (Brush?)GetValue(FillProperty); set => SetValue(FillProperty, value); }

    public Brush? Glyph { get => (Brush?)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }

    public Color Sheen { get => (Color)GetValue(SheenProperty); set => SetValue(SheenProperty, value); }

    public double Sweep { get => (double)GetValue(SweepProperty); set => SetValue(SweepProperty, value); }

    public double Twinkle { get => (double)GetValue(TwinkleProperty); set => SetValue(TwinkleProperty, value); }

    protected override void OnMouseEnter(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        Motion.To(this, TwinkleProperty, 1, Motion.Feedback);
        if (Motion.IsReduced || Sheen.A == 0)
        {
            return;
        }

        var sweep = new DoubleAnimation(-0.2, 1.2, new Duration(TimeSpan.FromMilliseconds(650)))
        {
            EasingFunction = Motion.EaseOut,
            FillBehavior = FillBehavior.Stop
        };
        BeginAnimation(SweepProperty, sweep);
    }

    protected override void OnMouseLeave(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        Motion.To(this, TwinkleProperty, 0, Motion.Expand);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 0)
        {
            return;
        }

        drawing.PushTransform(new TranslateTransform((ActualWidth - size) / 2, (ActualHeight - size) / 2));
        drawing.PushTransform(new ScaleTransform(size / 24, size / 24));

        var tile = new RectangleGeometry(new Rect(0, 0, 24, 24), 7.5, 7.5);
        drawing.DrawGeometry(Fill, null, tile);

        var glossy = Sheen.A > 0;
        if (glossy)
        {
            drawing.PushClip(tile);

            // Upper gloss: a soft elliptical highlight, the classic glass-candy look.
            var gloss = new LinearGradientBrush(WithAlpha(Sheen, 0.6), WithAlpha(Sheen, 0.04), new Point(0, 0), new Point(0, 1));
            drawing.DrawEllipse(gloss, null, new Point(12, -1.5), 16, 9.5);

            // Bottom inner glow so the tile looks lit from within.
            var glow = new RadialGradientBrush(WithAlpha(Sheen, 0.3), WithAlpha(Sheen, 0))
            {
                Center = new Point(0.5, 1),
                GradientOrigin = new Point(0.5, 1),
                RadiusX = 0.6,
                RadiusY = 0.45
            };
            drawing.DrawRectangle(glow, null, new Rect(0, 0, 24, 24));

            var sweep = Sweep;
            if (sweep is > -0.3 and < 1.3)
            {
                var x = -12 + sweep * 48;
                var band = new LinearGradientBrush
                {
                    StartPoint = new Point(0, 0.5),
                    EndPoint = new Point(1, 0.5),
                    GradientStops =
                    {
                        new GradientStop(WithAlpha(Sheen, 0), 0),
                        new GradientStop(WithAlpha(Sheen, 0.9), 0.5),
                        new GradientStop(WithAlpha(Sheen, 0), 1)
                    }
                };
                drawing.PushTransform(new RotateTransform(25, 12, 12));
                drawing.DrawRectangle(band, null, new Rect(x - 4, -8, 8, 40));
                drawing.Pop();
            }

            drawing.Pop();

            // Rim light: bright on top, fading toward the bottom edge.
            var rim = new Pen(new LinearGradientBrush(WithAlpha(Sheen, 1), WithAlpha(Sheen, 0.12), new Point(0, 0), new Point(0, 1)), 0.9);
            drawing.DrawRoundedRectangle(null, rim, new Rect(0.45, 0.45, 23.1, 23.1), 7.1, 7.1);
        }

        if (Glyph is SolidColorBrush glyph)
        {
            for (var index = 0; index < Facets.Length; index++)
            {
                var brush = glossy ? new SolidColorBrush(WithAlpha(glyph.Color, Facets[index].Opacity)) : glyph;
                drawing.DrawGeometry(brush, null, FacetGeometries[index]);
            }

            // Four-point sparkle at the upper right of the crystal.
            var twinkle = Twinkle;
            var sparkleSize = 2.6 + twinkle * 1.2;
            var sparkle = Sparkle(new Point(18.6, 5.2), sparkleSize);
            drawing.DrawGeometry(new SolidColorBrush(WithAlpha(glyph.Color, 0.75 + twinkle * 0.25)), null, sparkle);
        }
        else if (Glyph is not null)
        {
            foreach (var geometry in FacetGeometries)
            {
                drawing.DrawGeometry(Glyph, null, geometry);
            }
        }

        drawing.Pop();
        drawing.Pop();
    }

    private static Color WithAlpha(Color color, double factor) =>
        Color.FromArgb((byte)Math.Clamp(color.A * factor, 0, 255), color.R, color.G, color.B);

    private static Geometry Polygon(Point[] points)
    {
        var figure = new PathFigure { StartPoint = points[0], IsClosed = true, IsFilled = true };
        figure.Segments.Add(new PolyLineSegment(points.Skip(1), isStroked: false));
        var geometry = new PathGeometry([figure]);
        geometry.Freeze();
        return geometry;
    }

    private static Geometry Sparkle(Point center, double radius)
    {
        var waist = radius * 0.28;
        var figure = new PathFigure { StartPoint = new Point(center.X, center.Y - radius), IsClosed = true, IsFilled = true };
        figure.Segments.Add(new PolyLineSegment(
        [
            new Point(center.X + waist, center.Y - waist), new Point(center.X + radius, center.Y),
            new Point(center.X + waist, center.Y + waist), new Point(center.X, center.Y + radius),
            new Point(center.X - waist, center.Y + waist), new Point(center.X - radius, center.Y),
            new Point(center.X - waist, center.Y - waist)
        ], isStroked: false));
        return new PathGeometry([figure]);
    }
}
