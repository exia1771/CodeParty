using System.Windows;
using System.Windows.Media;

namespace HarnessHub.Client.Controls;

/// <summary>Optional see-through glass outline; chart interiors use their original flat palette.</summary>
internal static class MetricGlass
{
    private static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(MetricGlass),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    // A dynamic resource invalidates existing charts when the appearance changes, even if their data stays unchanged.
    public static void Attach(FrameworkElement element) =>
        element.SetResourceReference(IsEnabledProperty, "Appearance.SeeThroughActive");

    private static readonly Pen OuterRim = Frozen(new Pen(Frozen(new SolidColorBrush(Color.FromArgb(0x4C, 0xFF, 0xFF, 0xFF))), 2));
    private static readonly Pen InnerRim = Frozen(new Pen(Frozen(new LinearGradientBrush(
        new GradientStopCollection
        {
            new(Color.FromArgb(0xD4, 0xFF, 0xFF, 0xFF), 0),
            new(Color.FromArgb(0x72, 0xFF, 0xFF, 0xFF), 0.55),
            new(Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF), 1)
        }, new Point(0, 0), new Point(0, 1))), 1.4));

    private static readonly Pen SlimRim = Frozen(new Pen(Frozen(new SolidColorBrush(Color.FromArgb(0x73, 0xFF, 0xFF, 0xFF))), 1));
    private static readonly Brush SlimGloss = Frozen(new LinearGradientBrush(
        new GradientStopCollection
        {
            new(Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF), 0),
            new(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF), 0.5),
            new(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.62)
        }, new Point(0, 0), new Point(0, 1)));

    public static bool IsActive(FrameworkElement element) => (bool)element.GetValue(IsEnabledProperty) && !SystemParameters.HighContrast;

    /// <summary>iOS-style gloss on a slim capsule (or one segment of it): a bright upper half, see-through glass only.</summary>
    public static void DrawGloss(FrameworkElement element, DrawingContext drawing, Rect rect, double radius)
    {
        if (!IsActive(element) || rect.Width < 1 || rect.Height < 1) return;
        drawing.DrawRoundedRectangle(SlimGloss, null, rect, radius, radius);
    }

    public static void DrawRim(FrameworkElement element, DrawingContext drawing, Rect rect, double radius)
    {
        if (!IsActive(element)) return;
        if (rect.Height < 16)
        {
            // Slim bars (2026-11-10): a single hairline rim; the double rim would cover half of a 12 px capsule.
            drawing.DrawRoundedRectangle(null, SlimRim, Inset(rect, 0.5), Math.Max(0, radius - 0.5), Math.Max(0, radius - 0.5));
            return;
        }
        drawing.DrawRoundedRectangle(null, OuterRim, Inset(rect, 0.8), Math.Max(0, radius - 0.8), Math.Max(0, radius - 0.8));
        drawing.DrawRoundedRectangle(null, InnerRim, Inset(rect, 2), Math.Max(0, radius - 2), Math.Max(0, radius - 2));
    }

    private static Rect Inset(Rect rect, double amount) =>
        new(rect.X + amount, rect.Y + amount, Math.Max(0, rect.Width - amount * 2), Math.Max(0, rect.Height - amount * 2));

    private static T Frozen<T>(T value) where T : Freezable
    {
        value.Freeze();
        return value;
    }
}
