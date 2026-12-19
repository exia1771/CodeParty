using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace HarnessHub.Client.Controls;

/// <summary>
/// A readable glass surface for cards and floating content. Decorative paint stays behind the child;
/// no child opacity, effects, layout animations or background sampling are involved. Palette brushes
/// supply a solid, unlit fallback for high contrast and disabled materials.
/// </summary>
public sealed class LiquidBorder : Border
{
    public static readonly DependencyProperty SheenProperty = Paint(nameof(Sheen));
    public static readonly DependencyProperty CausticProperty = Paint(nameof(Caustic));
    public static readonly DependencyProperty LensProperty = Paint(nameof(Lens));
    public static readonly DependencyProperty InnerRimProperty = Paint(nameof(InnerRim));

    private static DependencyProperty Paint(string name) => DependencyProperty.Register(name, typeof(Brush), typeof(LiquidBorder),
        new FrameworkPropertyMetadata(Brushes.Transparent, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush Sheen { get => (Brush)GetValue(SheenProperty); set => SetValue(SheenProperty, value); }
    public Brush Caustic { get => (Brush)GetValue(CausticProperty); set => SetValue(CausticProperty, value); }
    public Brush Lens { get => (Brush)GetValue(LensProperty); set => SetValue(LensProperty, value); }
    public Brush InnerRim { get => (Brush)GetValue(InnerRimProperty); set => SetValue(InnerRimProperty, value); }

    /// <summary>
    /// A list row inside a liquid panel (2026-11-10 Exia: rows could not be told apart). Rows take the brighter
    /// <c>Brush.Liquid.Row*</c> surface with a short top gloss and no lens / caustic / inner rim, so each row reads
    /// as its own frosted slab against the more transparent panel. Set Background / BorderBrush to the Row brushes too.
    /// </summary>
    public static readonly DependencyProperty IsRowProperty = DependencyProperty.Register(nameof(IsRow), typeof(bool), typeof(LiquidBorder),
        new FrameworkPropertyMetadata(false, (d, _) => ((LiquidBorder)d).BindOptics()));

    public bool IsRow { get => (bool)GetValue(IsRowProperty); set => SetValue(IsRowProperty, value); }

    /// <summary>
    /// Optional slab painted under <see cref="Border.Background"/> and a 1 px edge painted on top. Rows whose Background
    /// only carries hover / pressed tints bind these to <c>Brush.Liquid.RowSlab</c> / <c>RowEdge</c>, which are transparent
    /// in ordinary mode (no per-row border, 2026-11-09) and a frosted white slab with a hairline in see-through glass.
    /// </summary>
    public static readonly DependencyProperty SlabProperty = Paint(nameof(Slab));
    public static readonly DependencyProperty EdgeProperty = Paint(nameof(Edge));

    public Brush Slab { get => (Brush)GetValue(SlabProperty); set => SetValue(SlabProperty, value); }
    public Brush Edge { get => (Brush)GetValue(EdgeProperty); set => SetValue(EdgeProperty, value); }

    public LiquidBorder() => BindOptics();

    private void BindOptics()
    {
        SetResourceReference(SheenProperty, IsRow ? "Brush.Liquid.RowSheen" : "Brush.Liquid.Sheen");
        SetResourceReference(CausticProperty, IsRow ? "Brush.Liquid.Clear" : "Brush.Liquid.Caustic");
        SetResourceReference(LensProperty, IsRow ? "Brush.Liquid.Clear" : "Brush.Liquid.Lens");
        SetResourceReference(InnerRimProperty, IsRow ? "Brush.Liquid.Clear" : "Brush.Liquid.InnerRim");
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var rect = new Rect(0, 0, ActualWidth, ActualHeight);
        Geometry? outline = null;
        if (Visible(Slab) && ActualWidth >= 2 && ActualHeight >= 2)
        {
            outline = Outline(rect, CornerRadius);
            drawing.DrawGeometry(Slab, null, outline);
        }
        base.OnRender(drawing);
        if (ActualWidth < 2 || ActualHeight < 2) return;

        // Ordinary and high-contrast palettes turn off the decorative layers.
        // Avoid allocating a rounded clip and pens for transparent brushes.
        var sheen = Visible(Sheen);
        var lens = !IsRow && Visible(Lens);
        var caustic = !IsRow && Visible(Caustic);
        if (sheen || lens || caustic)
        {
            drawing.PushClip(outline ?? Outline(rect, CornerRadius));
            if (sheen) drawing.DrawRectangle(Sheen, null, rect);
            if (lens) drawing.DrawEllipse(Lens, null, new Point(ActualWidth * .77, 0),
                ActualWidth * .36, Math.Min(ActualHeight * .2, 48));
            if (caustic) drawing.DrawEllipse(Caustic, null, new Point(ActualWidth * .68, ActualHeight + 3),
                Math.Min(ActualWidth * .46, 160), Math.Min(ActualHeight * .26, 30));
            drawing.Pop();
        }
        if (IsRow)
        {
            if (Visible(Edge))
            {
                var edge = new Rect(0, 0, Math.Max(0, ActualWidth - 1), Math.Max(0, ActualHeight - 1));
                var corners = new CornerRadius(Math.Max(0, CornerRadius.TopLeft - .5), Math.Max(0, CornerRadius.TopRight - .5),
                    Math.Max(0, CornerRadius.BottomRight - .5), Math.Max(0, CornerRadius.BottomLeft - .5));
                drawing.PushTransform(new TranslateTransform(.5, .5));
                drawing.DrawGeometry(null, new Pen(Edge, 1), Outline(edge, corners));
                drawing.Pop();
            }
            return;
        }
        if (ActualWidth > 8 && ActualHeight > 8 && Visible(InnerRim))
        {
            // A second, inner specular edge just inside the rim: the double highlight is what makes iOS glass read as thick.
            drawing.PushTransform(new TranslateTransform(1.6, 1.6));
            var inset = new CornerRadius(Math.Max(0, CornerRadius.TopLeft - 1.6), Math.Max(0, CornerRadius.TopRight - 1.6),
                Math.Max(0, CornerRadius.BottomRight - 1.6), Math.Max(0, CornerRadius.BottomLeft - 1.6));
            drawing.DrawGeometry(null, new Pen(InnerRim, 1.1), Outline(new Rect(0, 0, ActualWidth - 3.2, ActualHeight - 3.2), inset));
            drawing.Pop();
        }
    }

    private static bool Visible(Brush? brush) => brush is not null
        && (brush.HasAnimatedProperties || brush.Opacity > 0 && brush is not SolidColorBrush { Color.A: 0 });

    private static Geometry Outline(Rect rect, CornerRadius corners)
    {
        var limit = Math.Min(rect.Width, rect.Height) / 2;
        var tl = Math.Min(corners.TopLeft, limit);
        var tr = Math.Min(corners.TopRight, limit);
        var br = Math.Min(corners.BottomRight, limit);
        var bl = Math.Min(corners.BottomLeft, limit);
        var shape = new StreamGeometry();
        using (var pen = shape.Open())
        {
            pen.BeginFigure(new Point(tl, 0), true, true);
            pen.LineTo(new Point(rect.Width - tr, 0), true, false);
            Corner(new Point(rect.Width, tr), tr);
            pen.LineTo(new Point(rect.Width, rect.Height - br), true, false);
            Corner(new Point(rect.Width - br, rect.Height), br);
            pen.LineTo(new Point(bl, rect.Height), true, false);
            Corner(new Point(0, rect.Height - bl), bl);
            pen.LineTo(new Point(0, tl), true, false);
            Corner(new Point(tl, 0), tl);

            void Corner(Point end, double radius)
            {
                if (radius <= 0) pen.LineTo(end, true, false);
                else pen.ArcTo(end, new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
            }
        }
        shape.Freeze();
        return shape;
    }
}
