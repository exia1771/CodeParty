using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using AngleSharp.Dom;

namespace HarnessHub.Client.Behaviors;

public static partial class RichText
{
    // This is a small value whitelist, not a CSS interpreter. No selectors, external
    // sheets, expressions, URLs or layout declarations are evaluated.
    private static void ApplyHtmlTextStyles(IElement source, TextElement target)
    {
        for (IElement? element = source; element is not null; element = element.ParentElement)
        {
            if (ReadHtmlFontWeight(element) is not { } weight) continue;
            target.FontWeight = weight;
            break;
        }
        for (IElement? element = source; element is not null; element = element.ParentElement)
        {
            if (ReadHtmlFontStyle(element) is not { } style) continue;
            target.FontStyle = style;
            break;
        }
        if (source.LocalName == "kbd") target.SetResourceReference(TextElement.FontFamilyProperty, "Font.Code");
        if (source.LocalName is "small" or "big") target.FontSize = HtmlRelativeFontSize(source);
    }

    private static void ApplyHtmlBlockStyles(IElement source, TextElement target)
    {
        ApplyHtmlTextStyles(source, target);
        if (ReadHtmlAlignment(source) is { } alignment)
            target.SetValue(Block.TextAlignmentProperty, alignment);
    }

    private static FontWeight? ReadHtmlFontWeight(IElement source)
    {
        var value = ReadHtmlPresentationValue(source, "font-weight", candidate => TryHtmlFontWeight(candidate, out _));
        if (value is not null && TryHtmlFontWeight(value, out var weight)) return weight;
        return source.LocalName switch
        {
            "b" or "strong" => FontWeights.Bold,
            "kbd" or "th" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" => FontWeights.SemiBold,
            _ => null
        };
    }

    private static bool TryHtmlFontWeight(string value, out FontWeight weight)
    {
        if (value.Equals("normal", StringComparison.OrdinalIgnoreCase)) { weight = FontWeights.Normal; return true; }
        if (value.Equals("bold", StringComparison.OrdinalIgnoreCase)) { weight = FontWeights.Bold; return true; }
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number is >= 100 and <= 900)
        {
            weight = FontWeight.FromOpenTypeWeight(number);
            return true;
        }
        weight = default;
        return false;
    }

    private static FontStyle? ReadHtmlFontStyle(IElement source)
    {
        var value = ReadHtmlPresentationValue(source, "font-style", candidate => TryHtmlFontStyle(candidate, out _));
        if (value is not null && TryHtmlFontStyle(value, out var style)) return style;
        return source.LocalName is "i" or "em" ? FontStyles.Italic : null;
    }

    private static bool TryHtmlFontStyle(string value, out FontStyle style)
    {
        switch (value.ToLowerInvariant())
        {
            case "normal": style = FontStyles.Normal; return true;
            case "italic": style = FontStyles.Italic; return true;
            case "oblique": style = FontStyles.Oblique; return true;
            default: style = default; return false;
        }
    }

    private static TextAlignment? ReadHtmlAlignment(IElement source)
    {
        for (IElement? element = source; element is not null; element = element.ParentElement)
        {
            var value = ReadHtmlPresentationValue(element, "text-align", candidate => TryHtmlAlignment(candidate, out _));
            if (value is not null && TryHtmlAlignment(value, out var styled)) return styled;
            if (TryHtmlAlignment(element.GetAttribute("align")?.Trim(), out var legacy)) return legacy;
        }
        return null;
    }

    private static bool TryHtmlAlignment(string? value, out TextAlignment alignment)
    {
        switch (value?.ToLowerInvariant())
        {
            case "left": alignment = TextAlignment.Left; return true;
            case "center": alignment = TextAlignment.Center; return true;
            case "right": alignment = TextAlignment.Right; return true;
            case "justify": alignment = TextAlignment.Justify; return true;
            default: alignment = default; return false;
        }
    }

    private static string? ReadHtmlPresentationValue(IElement source, string name, Func<string, bool> accepts)
    {
        string? result = null;
        var resultImportant = false;
        foreach (var declaration in (source.GetAttribute("style") ?? string.Empty).Split(';'))
        {
            var colon = declaration.IndexOf(':');
            if (colon < 0 || !declaration[..colon].Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            var value = declaration[(colon + 1)..].Trim();
            var important = HtmlImportant().IsMatch(value);
            if (important) value = HtmlImportant().Replace(value, string.Empty).Trim();
            if (!accepts(value) || resultImportant && !important) continue;
            result = value;
            resultImportant = important;
        }
        return result;
    }

    private static double HtmlRelativeFontSize(IElement source)
    {
        var ancestors = new Stack<IElement>();
        for (IElement? element = source; element is not null; element = element.ParentElement) ancestors.Push(element);
        var size = 14d;
        while (ancestors.TryPop(out var element))
        {
            size = element.LocalName switch
            {
                "h1" => 23, "h2" => 20, "h3" => 17,
                "h4" or "h5" or "h6" => 15,
                "sub" or "sup" => 11,
                "small" => size * (12d / 14),
                "big" => size * (17d / 14),
                _ => size
            };
            size = Math.Clamp(size, 6, 96);
        }
        return size;
    }
}
