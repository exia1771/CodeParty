using System.Globalization;

namespace HarnessHub.Contracts.Localization;

/// <summary>Canonical wire language selection (zh-CN / en) with explicit opt-in semantics.</summary>
public static class HarnessLanguage
{
    public const string ZhCn = "zh-CN";
    public const string En = "en";

    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var token = value.Trim();
        if (string.Equals(token, "system", StringComparison.OrdinalIgnoreCase)) return null;
        var primary = token.Split(['-', '_'], 2)[0];
        if (string.Equals(primary, "zh", StringComparison.OrdinalIgnoreCase)) return ZhCn;
        if (string.Equals(primary, "en", StringComparison.OrdinalIgnoreCase)) return En;
        return null;
    }

    public static bool IsChinese(string? value) => Normalize(value) == ZhCn;

    /// <summary>
    /// Parses HTTP Accept-Language into zh-CN or en. Empty or missing headers return null so legacy
    /// callers keep default behavior; explicit non-zh locales map to en.
    /// </summary>
    public static string? ParseAcceptLanguage(string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue)) return null;

        string? best = null;
        var bestQ = -1.0;
        var bestOrder = int.MaxValue;

        var parts = headerValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            var segments = parts[i].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (segments.Length == 0) continue;
            var tag = segments[0];
            if (string.IsNullOrWhiteSpace(tag) || tag == "*") continue;

            var q = 1.0;
            var validQ = true;
            for (var s = 1; s < segments.Length; s++)
            {
                if (!segments[s].StartsWith("q=", StringComparison.OrdinalIgnoreCase)) continue;
                if (!double.TryParse(segments[s].AsSpan(2), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out q) ||
                    q < 0.0 || q > 1.0)
                {
                    validQ = false;
                }
                break;
            }
            if (!validQ || q <= 0.0) continue;

            var primary = tag.Split(['-', '_'], 2)[0];
            if (string.IsNullOrWhiteSpace(primary) || !char.IsAsciiLetter(primary[0])) continue;
            if (string.Equals(primary, "system", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(primary, "auto", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(primary, "default", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var resolved = string.Equals(primary, "zh", StringComparison.OrdinalIgnoreCase) ? ZhCn : En;
            if (q > bestQ || (Math.Abs(q - bestQ) < 1e-9 && i < bestOrder))
            {
                best = resolved;
                bestQ = q;
                bestOrder = i;
            }
        }

        return best;
    }

    public static string Pick(string? language, string zhCn, string en) => IsChinese(language) ? zhCn : en;

    public static string PickOrBaseline(string? language, string baseline, string zhCn, string en) => Normalize(language) switch
    {
        ZhCn => zhCn,
        En => en,
        _ => baseline
    };
}
