using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using AngleSharp.Dom;

namespace HarnessHub.Client.Behaviors;

public static partial class RichText
{
    private static readonly DependencyProperty HtmlHighContrastProperty = DependencyProperty.RegisterAttached(
        "HtmlHighContrast", typeof(bool), typeof(RichText), new PropertyMetadata(false));

    private static readonly IReadOnlyDictionary<string, Color> HtmlNamedColors = typeof(Colors)
        .GetProperties(BindingFlags.Public | BindingFlags.Static)
        .Where(property => property.PropertyType == typeof(Color))
        .ToDictionary(property => property.Name, property => (Color)property.GetValue(null)!, StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"\s*!\s*important\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex HtmlImportant();

    [GeneratedRegex(@"^rgba?\(([^()]*)\)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex HtmlRgb();

    private static void ApplyHtmlColors(IElement source, TextElement target)
    {
        var colors = ReadHtmlColors(source);
        var foreground = colors.Foreground;
        var background = colors.Background;
        for (var ancestor = source.ParentElement; foreground is null && ancestor is not null; ancestor = ancestor.ParentElement)
            foreground = ReadHtmlColors(ancestor).Foreground;
        if (foreground is null && background is { A: 255 } opaque)
        {
            // A new opaque fill replaces the message bubble's surface. Keep its default
            // text readable in both themes unless the HTML specifies a text color.
            static double Linear(byte channel)
            {
                var value = channel / 255d;
                return value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
            }
            var luminance = .2126 * Linear(opaque.R) + .7152 * Linear(opaque.G) + .0722 * Linear(opaque.B);
            foreground = luminance > .179 ? Colors.Black : Colors.White;
        }
        if (foreground is null && background is null) return;
        var style = new Style(typeof(TextElement));
        if (foreground is { } textColor)
        {
            target.ClearValue(TextElement.ForegroundProperty);
            style.Setters.Add(new Setter(TextElement.ForegroundProperty, ColorBrush(textColor)));
        }
        if (background is { } fillColor)
        {
            target.ClearValue(TextElement.BackgroundProperty);
            style.Setters.Add(new Setter(TextElement.BackgroundProperty, ColorBrush(fillColor)));
        }
        // A dynamic system resource keeps existing documents readable if Windows changes
        // high contrast while a conversation is open. No per-message static event handler.
        target.SetResourceReference(HtmlHighContrastProperty, SystemParameters.HighContrastKey);
        var contrast = new Trigger { Property = HtmlHighContrastProperty, Value = true };
        contrast.Setters.Add(new Setter(TextElement.ForegroundProperty, new DynamicResourceExtension(SystemColors.WindowTextBrushKey)));
        contrast.Setters.Add(new Setter(TextElement.BackgroundProperty, new DynamicResourceExtension(SystemColors.WindowBrushKey)));
        style.Triggers.Add(contrast);
        target.Style = style;
    }

    private static (Color? Foreground, Color? Background) ReadHtmlColors(IElement source)
    {
        Color? foreground = null;
        Color? background = null;
        var foregroundImportant = false;
        var backgroundImportant = false;
        if (source.LocalName == "mark")
        {
            foreground = Colors.Black;
            background = Colors.Yellow;
        }
        if (source.LocalName == "font" && TryHtmlColor(source.GetAttribute("color"), out var legacy)) foreground = legacy;
        foreach (var declaration in (source.GetAttribute("style") ?? string.Empty).Split(';'))
        {
            var colon = declaration.IndexOf(':');
            if (colon < 0) continue;
            var property = declaration[..colon].Trim();
            if (!property.Equals("color", StringComparison.OrdinalIgnoreCase) &&
                !property.Equals("background-color", StringComparison.OrdinalIgnoreCase)) continue;
            var value = declaration[(colon + 1)..].Trim();
            var important = HtmlImportant().IsMatch(value);
            if (important) value = HtmlImportant().Replace(value, string.Empty);
            if (!TryHtmlColor(value, out var color)) continue;
            if (property.Equals("color", StringComparison.OrdinalIgnoreCase))
            {
                if (foregroundImportant && !important) continue;
                foreground = color;
                foregroundImportant = important;
            }
            else
            {
                if (backgroundImportant && !important) continue;
                background = color;
                backgroundImportant = important;
            }
        }
        return (foreground, background);
    }

    private static SolidColorBrush ColorBrush(Color color)
    {
        var result = new SolidColorBrush(color);
        result.Freeze();
        return result;
    }

    /// <summary>The same literal color whitelist, shared with the SVG converter.</summary>
    internal static bool TryParseCssColor(string? value, out Color color) => TryHtmlColor(value, out color);

    private static bool TryHtmlColor(string? value, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        value = value.Trim();
        if (value.Equals("transparent", StringComparison.OrdinalIgnoreCase)) return true;
        if (value.Equals("rebeccapurple", StringComparison.OrdinalIgnoreCase)) { color = Color.FromRgb(102, 51, 153); return true; }
        if (HtmlNamedColors.TryGetValue(value.Replace("grey", "gray", StringComparison.OrdinalIgnoreCase), out color)) return true;
        if (value.StartsWith('#'))
        {
            var digits = value[1..];
            if (digits.Length is not (3 or 4 or 6 or 8) || !digits.All(Uri.IsHexDigit)) return false;
            if (digits.Length <= 4) digits = string.Concat(digits.Select(character => new string(character, 2)));
            // CSS alpha is last (#RGBA / #RRGGBBAA), unlike WPF's #AARRGGBB.
            byte Channel(int offset) => byte.Parse(digits.AsSpan(offset, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            color = Color.FromArgb(digits.Length == 8 ? Channel(6) : (byte)255, Channel(0), Channel(2), Channel(4));
            return true;
        }
        var function = HtmlRgb().Match(value);
        if (!function.Success) return false;
        var arguments = function.Groups[1].Value;
        string[] channels;
        if (arguments.Contains(','))
        {
            if (arguments.Contains('/')) return false;
            channels = arguments.Split(',').Select(part => part.Trim()).ToArray();
            var expected = value.StartsWith("rgba", StringComparison.OrdinalIgnoreCase) ? 4 : 3;
            if (channels.Length != expected) return false;
        }
        else
        {
            var parts = arguments.Split('/');
            if (parts.Length > 2) return false;
            channels = parts[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (channels.Length != 3) return false;
            if (parts.Length == 2) channels = [.. channels, parts[1].Trim()];
        }
        if (!TryColorChannel(channels[0], false, out var red) || !TryColorChannel(channels[1], false, out var green) ||
            !TryColorChannel(channels[2], false, out var blue)) return false;
        var alpha = (byte)255;
        if (channels.Length == 4 && !TryColorChannel(channels[3], true, out alpha)) return false;
        color = Color.FromArgb(alpha, red, green, blue);
        return true;
    }

    private static bool TryColorChannel(string value, bool alpha, out byte result)
    {
        result = 0;
        var percent = value.EndsWith('%');
        if (percent) value = value[..^1];
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number)) return false;
        var scaled = percent ? Math.Clamp(number, 0, 100) / 100 * 255 : alpha ? Math.Clamp(number, 0, 1) * 255 : Math.Clamp(number, 0, 255);
        result = (byte)Math.Round(scaled, MidpointRounding.AwayFromZero);
        return true;
    }
}
