using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using AngleSharp.Dom;
using HarnessHub.Client.Controls;

namespace HarnessHub.Client.Behaviors;

public static partial class RichText
{
    private static readonly DependencyProperty InlineBoxProperty = DependencyProperty.RegisterAttached(
        "InlineBox", typeof(InlineMessageBox), typeof(RichText), new PropertyMetadata(null));

    internal static InlineMessageBox? GetInlineBox(Span span) => (InlineMessageBox?)span.GetValue(InlineBoxProperty);

    private static void DecorateHtmlInline(IElement source, Span span)
    {
        var keyboard = source.LocalName == "kbd";
        var padding = keyboard ? new Thickness(4, 1, 4, 1) : new Thickness(0);
        var radius = keyboard ? 3d : 0;
        var paddingImportant = false;
        var radiusImportant = false;
        foreach (var declaration in (source.GetAttribute("style") ?? string.Empty).Split(';'))
        {
            var colon = declaration.IndexOf(':');
            if (colon < 0) continue;
            var name = declaration[..colon].Trim();
            var value = declaration[(colon + 1)..].Trim();
            var important = HtmlImportant().IsMatch(value);
            if (important) value = HtmlImportant().Replace(value, string.Empty);
            if (name.Equals("padding", StringComparison.OrdinalIgnoreCase) && (!paddingImportant || important) && TryHtmlPadding(value, out var parsed))
            {
                padding = parsed;
                paddingImportant = important;
            }
            else if (name.Equals("border-radius", StringComparison.OrdinalIgnoreCase) && (!radiusImportant || important) && TryHtmlPixels(value, out var corner))
            {
                radius = corner;
                radiusImportant = important;
            }
        }
        if (!keyboard && padding == new Thickness(0) && radius == 0) return;
        var color = ReadHtmlColors(source).Background;
        var box = new InlineMessageBox(padding, radius, color is { } fill ? ColorBrush(fill) : null, keyboard);
        span.SetValue(InlineBoxProperty, box);
        // The control paints the rounded fill behind the original selectable runs. A native
        // Span background would paint another square layer over that rounded rectangle.
        span.Background = Brushes.Transparent;
        if (keyboard)
        {
            span.SetResourceReference(TextElement.FontFamilyProperty, "Font.Code");
            var hasForeground = false;
            for (IElement? ancestor = source; ancestor is not null; ancestor = ancestor.ParentElement)
                hasForeground |= ReadHtmlColors(ancestor).Foreground is not null;
            if (!hasForeground)
            {
                var style = new Style(typeof(Span), span.Style);
                style.Setters.Add(new Setter(TextElement.ForegroundProperty, new DynamicResourceExtension("Brush.Text")));
                var contrast = new Trigger { Property = HtmlHighContrastProperty, Value = true };
                contrast.Setters.Add(new Setter(TextElement.ForegroundProperty, new DynamicResourceExtension(SystemColors.WindowTextBrushKey)));
                style.Triggers.Add(contrast);
                span.SetResourceReference(HtmlHighContrastProperty, SystemParameters.HighContrastKey);
                span.Style = style;
            }
        }
        if (padding == new Thickness(0)) return;
        var height = span.FontSize * 1.5 + padding.Top + padding.Bottom;
        if (span.Inlines.FirstInline is { } first) span.Inlines.InsertBefore(first, Spacer(padding.Left, height));
        else span.Inlines.Add(Spacer(padding.Left, height));
        span.Inlines.Add(Spacer(padding.Right, height));
    }

    private static InlineUIContainer Spacer(double width, double height) => new(new InlineMessageSpacer(width, height))
    {
        BaselineAlignment = BaselineAlignment.Center,
        Focusable = false
    };

    private static bool TryHtmlPadding(string value, out Thickness padding)
    {
        padding = default;
        var parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 1 or > 4) return false;
        var pixels = new double[parts.Length];
        for (var i = 0; i < parts.Length; i++) if (!TryHtmlPixels(parts[i], out pixels[i])) return false;
        var top = pixels[0];
        var right = pixels.Length > 1 ? pixels[1] : top;
        var bottom = pixels.Length > 2 ? pixels[2] : top;
        var left = pixels.Length > 3 ? pixels[3] : right;
        padding = new Thickness(left, top, right, bottom);
        return true;
    }

    private static bool TryHtmlPixels(string value, out double pixels)
    {
        pixels = 0;
        var unit = value.EndsWith("px", StringComparison.OrdinalIgnoreCase);
        if (unit) value = value[..^2];
        return double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out pixels) &&
            double.IsFinite(pixels) && pixels is >= 0 and <= 32 && (unit || pixels == 0);
    }
}
