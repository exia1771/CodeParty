using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace HarnessHub.Client.Views;

/// <summary>Half of a control's measured height, for a circular border that follows a compact button.</summary>
public sealed class HalfCornerRadiusConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is double height && height > 0 ? new CornerRadius(height / 2) : new CornerRadius(0);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>Visible when the value is true, a non-empty string, a positive number or any other non-null object.</summary>
public sealed class VisibleWhenConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var visible = value switch
        {
            null => false,
            bool flag => flag,
            string text => text.Length > 0,
            int number => number > 0,
            _ => true
        };
        return visible != Invert ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class NotConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
}

/// <summary>A soft wash of a member's color for their chat bubbles; works on light and dark bases.</summary>
public sealed class TintConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not Color color || SystemParameters.HighContrast)
        {
            return Brushes.Transparent;
        }

        // ConverterParameter="strong": the rail's selected wash (2026-11-10 第三轮：浅色模式下看不清，加深).
        var strong = parameter as string == "strong";
        var brush = new LinearGradientBrush(
            Color.FromArgb(strong ? (byte)0x6A : (byte)0x38, color.R, color.G, color.B),
            Color.FromArgb(strong ? (byte)0x2A : (byte)0x10, color.R, color.G, color.B),
            new Point(0, 0),
            new Point(1, 1));
        brush.Freeze();
        return brush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// The chat header's right-hand tools sit below the window caption buttons when the header reaches the window corner
/// (2026-11-10 第四轮：“右对齐，并与上下有间距”): a caption inset &gt; 0 becomes a top spacer of the caption height.
/// </summary>
public sealed class CaptionSpacerConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is double inset && inset > 0 ? 30d : 0d;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>A friend's own color as a thin outline (the activity bar's per-friend pills); neutral without a color or in high contrast.</summary>
public sealed class IdentityStrokeConverter : IValueConverter
{
    private static readonly Brush Neutral = Frozen(new SolidColorBrush(Color.FromArgb(0x40, 0x80, 0x80, 0x80)));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (SystemParameters.HighContrast) return SystemColors.WindowTextBrush;
        // ConverterParameter="strong": the rail branch tree lines (2026-11-10 第四轮：“垂直线也加深颜色，现在很淡”).
        var alpha = parameter as string == "strong" ? (byte)0xC8 : (byte)0x70;
        return value is Color color ? Frozen(new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B))) : Neutral;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}

/// <summary>Multiplies a number by the converter parameter, e.g. avatar size to font size.</summary>
/// <summary>
/// A share of a measured width as a MaxWidth (parameter = share, e.g. 0.85). Before the width is known (0) it does not cap,
/// so the first layout pass never squeezes content to nothing and then jumps.
/// </summary>
public sealed class ShareOfWidthConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var share = double.Parse(parameter as string ?? "1", CultureInfo.InvariantCulture);
        return value is double width && width > 0 && !double.IsNaN(width) ? Math.Floor(width * share) : double.PositiveInfinity;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Height for a fixed-aspect image after the actual (possibly narrowed) width is known.</summary>
public sealed class AspectHeightConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 3 || values[1] is not double displayWidth || values[2] is not double displayHeight
            || displayWidth <= 0 || displayHeight <= 0)
        {
            return DependencyProperty.UnsetValue;
        }

        var width = values[0] is double actual && actual > 0 ? actual : displayWidth;
        return width * displayHeight / displayWidth;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class ScaleConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var factor = double.Parse(parameter as string ?? "1", CultureInfo.InvariantCulture);
        return value is double number ? number * factor : DependencyProperty.UnsetValue;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// “提及你” on a friend's message that writes “@称呼” (2026-11-07 user: “怎么让好友称呼我，这样就能让好友@我了”).
/// Values: message body, whether the message is the user's own, the group's user call name (null → “用户”).
/// </summary>
public sealed class MentionsSelfVisibleConverter : IMultiValueConverter
{
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture) =>
        values.Length >= 3 && values[0] is string body && values[1] is false
            && HarnessHub.Client.ViewModels.Members.MentionText.MentionsSelf(body, values[2] as string)
            ? Visibility.Visible : Visibility.Collapsed;

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Mute the identity color while keeping small white initials readable.</summary>
public sealed class AvatarBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not Color source || SystemParameters.HighContrast) return SystemColors.WindowBrush;
        // Normalize linear luminance to 0.18 (white contrast > 4.5:1), retaining the hue.
        var light = .2126f * source.ScR + .7152f * source.ScG + .0722f * source.ScB;
        var scale = Math.Min(.72f, .18f / Math.Max(.18f, light));
        float Tone(float channel) => .18f + scale * (channel - light);
        var result = new SolidColorBrush(Color.FromScRgb(1, Tone(source.ScR), Tone(source.ScG), Tone(source.ScB)));
        result.Freeze();
        return result;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Reserves a stable width for a value whose digits change while it updates
/// (2026-12-13 用户：“第二行状态由于内部数字会发生变化，导致宽度不断变化”).
/// Values: the text, then the element's own FontFamily, FontSize and FontWeight. ConverterParameter = the minimum digits of
/// every number in the text (default 2). The reserve is the same text with every digit replaced by '9' and padded to that
/// minimum, measured with the element's real font, so 9→10 and 99→100 (parameter 3) keep the same width. A missing text
/// reserves nothing, so a badge that only shows an icon stays icon-wide.
/// </summary>
public sealed class DigitSlotConverter : IMultiValueConverter
{
    private const int MaxCacheEntries = 256;
    private static readonly object CacheGate = new();
    private static readonly Dictionary<(string Reserved, string CultureName, FontFamily Family, double Size, FontWeight Weight), double> WidthCache = [];

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var text = values.Length > 0 ? values[0]?.ToString() : null;
        if (string.IsNullOrEmpty(text)) return 0d;
        var minimum = int.TryParse(parameter as string, NumberStyles.Integer, CultureInfo.InvariantCulture, out var digits)
            ? Math.Max(1, digits) : 2;
        var family = values.Length > 1 && values[1] is FontFamily font ? font : SystemFonts.MessageFontFamily;
        var size = values.Length > 2 && values[2] is double emSize && emSize > 0 ? emSize : SystemFonts.MessageFontSize;
        var weight = values.Length > 3 && values[3] is FontWeight fontWeight ? fontWeight : FontWeights.Normal;
        var resolvedCulture = culture ?? CultureInfo.InvariantCulture;
        var reserved = Reserve(text, minimum);
        var key = (reserved, resolvedCulture.Name, family, size, weight);
        lock (CacheGate)
        {
            if (WidthCache.TryGetValue(key, out var cached)) return cached;
        }

        var measured = new FormattedText(reserved, resolvedCulture, FlowDirection.LeftToRight,
            new Typeface(family, FontStyles.Normal, weight, FontStretches.Normal), size, Brushes.Black, 1.0);
        var width = Math.Ceiling(measured.Width * 2) / 2;
        lock (CacheGate)
        {
            if (WidthCache.Count >= MaxCacheEntries) WidthCache.Clear();
            WidthCache[key] = width;
        }
        return width;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static string Reserve(string text, int minimum)
    {
        var builder = new System.Text.StringBuilder(text.Length + 4);
        for (var index = 0; index < text.Length;)
        {
            if (!char.IsDigit(text[index]))
            {
                builder.Append(text[index++]);
                continue;
            }

            var start = index;
            while (index < text.Length && char.IsDigit(text[index])) index++;
            builder.Append('9', Math.Max(minimum, index - start));
        }

        return builder.ToString();
    }
}
