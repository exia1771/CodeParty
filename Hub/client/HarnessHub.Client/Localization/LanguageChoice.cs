using System.Globalization;

namespace HarnessHub.Client.Localization;

public enum LanguageChoice
{
    System,
    ZhCn,
    EnUs
}

public static class LanguageChoiceCodec
{
    public const string SystemValue = "system";
    public const string Chinese = "zh-CN";
    public const string English = "en-US";

    public static string ToStorageValue(LanguageChoice choice) => choice switch
    {
        LanguageChoice.ZhCn => Chinese,
        LanguageChoice.EnUs => English,
        _ => SystemValue
    };

    public static bool TryParse(string? raw, out LanguageChoice choice)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            choice = LanguageChoice.System;
            return false;
        }

        var normalized = raw.Trim();
        if (normalized.Equals(SystemValue, StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            choice = LanguageChoice.System;
            return true;
        }

        if (IsChineseCultureName(normalized))
        {
            choice = LanguageChoice.ZhCn;
            return true;
        }

        if (normalized.Equals("en", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("en-", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("en_", StringComparison.OrdinalIgnoreCase))
        {
            choice = LanguageChoice.EnUs;
            return true;
        }

        choice = LanguageChoice.System;
        return false;
    }

    public static string ResolveEffectiveLanguage(LanguageChoice choice, CultureInfo? systemCulture = null) => choice switch
    {
        LanguageChoice.ZhCn => Chinese,
        LanguageChoice.EnUs => English,
        _ => IsChineseCulture(systemCulture ?? AppLocalization.InitialSystemCulture) ? Chinese : English
    };

    public static bool IsChineseCulture(CultureInfo? culture)
    {
        if (culture is null) return false;
        return IsChineseCultureName(culture.Name)
            || culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsChineseCultureName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var trimmed = name.Trim();
        return trimmed.Equals("zh", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("zh-", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("zh_", StringComparison.OrdinalIgnoreCase);
    }
}
