using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;

namespace HarnessHub.Client.Localization;

/// <summary>
/// XAML localization markup extension: <c>{loc:T Settings.Title}</c>.
/// Binds to <see cref="AppLocalization.Current"/> so all open windows update immediately on language change.
/// </summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class TExtension : MarkupExtension
{
    public TExtension() { }

    public TExtension(string key) => Key = key;

    [ConstructorArgument("key")]
    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new Binding($"[{Key}]")
        {
            Source = AppLocalization.Current,
            Mode = BindingMode.OneWay
        };
        return binding.ProvideValue(serviceProvider);
    }
}

/// <summary>
/// XAML formatted localization markup extension: <c>{loc:F Extensions.EditMcpAccessible, Path=Name}</c>.
/// Updates immediately when either the active language or any bound argument changes.
/// </summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class FExtension : MarkupExtension
{
    public FExtension() { }

    public FExtension(string key) => Key = key;

    public FExtension(string key, string path)
    {
        Key = key;
        Path = path;
    }

    [ConstructorArgument("key")]
    public string Key { get; set; } = string.Empty;

    [ConstructorArgument("path")]
    public string? Path { get; set; }

    public BindingBase? Arg { get; set; }

    public BindingBase? Arg2 { get; set; }

    public string? NullKey { get; set; }

    public string? FallbackKey { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var multi = new MultiBinding { Converter = LocFormatConverter.Instance };
        multi.Bindings.Add(new Binding($"[{Key}]")
        {
            Source = AppLocalization.Current,
            Mode = BindingMode.OneWay
        });
        if (Arg is not null)
        {
            multi.Bindings.Add(Arg);
        }
        else if (!string.IsNullOrEmpty(Path))
        {
            multi.Bindings.Add(new Binding(Path));
        }

        if (Arg2 is not null)
        {
            multi.Bindings.Add(Arg2);
        }

        if (!string.IsNullOrEmpty(NullKey) || !string.IsNullOrEmpty(FallbackKey))
        {
            multi.Converter = new LocFormatWithFallbackConverter(NullKey, FallbackKey);
            multi.Bindings.Add(new Binding($"[{NullKey ?? FallbackKey}]")
            {
                Source = AppLocalization.Current,
                Mode = BindingMode.OneWay
            });
            if (!string.IsNullOrEmpty(NullKey) && !string.IsNullOrEmpty(FallbackKey))
            {
                multi.Bindings.Add(new Binding($"[{FallbackKey}]")
                {
                    Source = AppLocalization.Current,
                    Mode = BindingMode.OneWay
                });
            }
        }

        return multi.ProvideValue(serviceProvider);
    }
}

/// <summary>
/// XAML localization markup extension for bindings that need localized <c>TargetNullValue</c>
/// and/or <c>FallbackValue</c> that switch live when the active language changes.
/// </summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class FallbackExtension : MarkupExtension
{
    public FallbackExtension() { }

    public BindingBase? Value { get; set; }

    public string? Path { get; set; }

    public string? NullKey { get; set; }

    public string? FallbackKey { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var multi = new MultiBinding { Converter = new LocFallbackConverter(NullKey is not null, FallbackKey is not null) };
        if (Value is not null)
        {
            multi.Bindings.Add(Value);
        }
        else if (!string.IsNullOrEmpty(Path))
        {
            multi.Bindings.Add(new Binding(Path));
        }
        else
        {
            multi.Bindings.Add(new Binding());
        }

        if (!string.IsNullOrEmpty(NullKey))
        {
            multi.Bindings.Add(new Binding($"[{NullKey}]")
            {
                Source = AppLocalization.Current,
                Mode = BindingMode.OneWay
            });
        }

        if (!string.IsNullOrEmpty(FallbackKey))
        {
            multi.Bindings.Add(new Binding($"[{FallbackKey}]")
            {
                Source = AppLocalization.Current,
                Mode = BindingMode.OneWay
            });
        }

        return multi.ProvideValue(serviceProvider);
    }
}

/// <summary>Formats <c>values[0]</c> (a localized format string) with <c>values[1..]</c>.</summary>
public sealed class LocFormatConverter : IMultiValueConverter
{
    public static LocFormatConverter Instance { get; } = new();

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values is null || values.Length == 0 || values[0] is not string format) return string.Empty;
        if (values.Length == 1) return format;
        var args = new object?[values.Length - 1];
        for (var index = 1; index < values.Length; index++)
        {
            args[index - 1] = values[index] == DependencyProperty.UnsetValue ? string.Empty : values[index];
        }

        try
        {
            return string.Format(AppLocalization.Current.Culture, format, args);
        }
        catch (FormatException)
        {
            return format;
        }
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

internal sealed class LocFormatWithFallbackConverter(string? nullKey, string? fallbackKey) : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values is null || values.Length < 3 || values[0] is not string format) return string.Empty;
        var trailing = (!string.IsNullOrEmpty(nullKey) ? 1 : 0) + (!string.IsNullOrEmpty(fallbackKey) ? 1 : 0);
        var argCount = values.Length - 1 - trailing;
        if (argCount <= 0) return format;
        var primary = values[1];
        if (primary == DependencyProperty.UnsetValue)
        {
            var fbIndex = values.Length - 1;
            return !string.IsNullOrEmpty(fallbackKey) && values[fbIndex] is string fb ? fb : string.Empty;
        }

        if (primary is null)
        {
            var nullIndex = 1 + argCount;
            if (!string.IsNullOrEmpty(nullKey) && values[nullIndex] is string nv) return nv;
        }

        var args = new object?[argCount];
        for (var i = 0; i < argCount; i++)
        {
            args[i] = values[1 + i] == DependencyProperty.UnsetValue ? string.Empty : values[1 + i];
        }

        try
        {
            return string.Format(AppLocalization.Current.Culture, format, args);
        }
        catch (FormatException)
        {
            return format;
        }
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

internal sealed class LocFallbackConverter(bool hasNull, bool hasFallback) : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values is null || values.Length == 0) return string.Empty;
        var primary = values[0];
        if (primary == DependencyProperty.UnsetValue)
        {
            if (hasFallback)
            {
                var idx = 1 + (hasNull ? 1 : 0);
                if (idx < values.Length && values[idx] is string fb) return fb;
            }
            return string.Empty;
        }

        if (primary is null)
        {
            if (hasNull && values.Length > 1 && values[1] is string nv) return nv;
            return string.Empty;
        }

        return primary;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
