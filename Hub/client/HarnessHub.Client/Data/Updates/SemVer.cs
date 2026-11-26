using System.Globalization;

namespace HarnessHub.Client.Data.Updates;

/// <summary>
/// Semantic Versioning 2.0.0 parser and precedence comparator used for client update comparisons.
/// Build metadata (<c>+...</c>) is preserved for display if present, and ignored when comparing precedence.
/// </summary>
public readonly record struct SemVer : IComparable<SemVer>
{
    private readonly string[] preReleaseParts;

    public SemVer(int major, int minor, int patch, string? preRelease = null, string? buildMetadata = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(major);
        ArgumentOutOfRangeException.ThrowIfNegative(minor);
        ArgumentOutOfRangeException.ThrowIfNegative(patch);

        Major = major;
        Minor = minor;
        Patch = patch;
        PreRelease = string.IsNullOrWhiteSpace(preRelease) ? null : preRelease;
        BuildMetadata = string.IsNullOrWhiteSpace(buildMetadata) ? null : buildMetadata;
        if (PreRelease is not null && !TryValidatePreRelease(PreRelease))
            throw new ArgumentException("Invalid semantic version prerelease.", nameof(preRelease));
        preReleaseParts = PreRelease is null ? [] : PreRelease.Split('.');
    }

    public int Major { get; }
    public int Minor { get; }
    public int Patch { get; }
    public string? PreRelease { get; }
    public string? BuildMetadata { get; }

    public bool IsPreRelease => PreRelease is not null;

    /// <summary>Normalized <c>MAJOR.MINOR.PATCH[-PRERELEASE]</c> without build metadata.</summary>
    public string CoreAndPreRelease => PreRelease is null
        ? $"{Major.ToString(CultureInfo.InvariantCulture)}.{Minor.ToString(CultureInfo.InvariantCulture)}.{Patch.ToString(CultureInfo.InvariantCulture)}"
        : $"{Major.ToString(CultureInfo.InvariantCulture)}.{Minor.ToString(CultureInfo.InvariantCulture)}.{Patch.ToString(CultureInfo.InvariantCulture)}-{PreRelease}";

    public override string ToString() => BuildMetadata is null
        ? CoreAndPreRelease
        : $"{CoreAndPreRelease}+{BuildMetadata}";

    public static bool TryParse(string? text, out SemVer version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var span = text.Trim().AsSpan();
        if (span.Length > 1 && span[0] is 'v' or 'V')
        {
            span = span[1..];
        }

        string? build = null;
        var plusIndex = span.IndexOf('+');
        if (plusIndex >= 0)
        {
            var buildSpan = span[(plusIndex + 1)..];
            if (!TryValidateMetadata(buildSpan)) return false;
            build = buildSpan.ToString();
            span = span[..plusIndex];
        }

        string? preRelease = null;
        var dashIndex = span.IndexOf('-');
        if (dashIndex >= 0)
        {
            var preSpan = span[(dashIndex + 1)..];
            if (!TryValidatePreRelease(preSpan)) return false;
            preRelease = preSpan.ToString();
            span = span[..dashIndex];
        }

        var coreText = span.ToString();
        var coreParts = coreText.Split('.');
        if (coreParts.Length != 3) return false;
        if (!TryParseNonNegativeCoreInt(coreParts[0], out var major) ||
            !TryParseNonNegativeCoreInt(coreParts[1], out var minor) ||
            !TryParseNonNegativeCoreInt(coreParts[2], out var patch))
        {
            return false;
        }

        version = new SemVer(major, minor, patch, preRelease, build);
        return true;
    }

    public int CompareTo(SemVer other)
    {
        var majorCmp = Major.CompareTo(other.Major);
        if (majorCmp != 0) return majorCmp;
        var minorCmp = Minor.CompareTo(other.Minor);
        if (minorCmp != 0) return minorCmp;
        var patchCmp = Patch.CompareTo(other.Patch);
        if (patchCmp != 0) return patchCmp;

        var leftPre = preReleaseParts ?? [];
        var rightPre = other.preReleaseParts ?? [];
        if (leftPre.Length == 0 && rightPre.Length == 0) return 0;
        if (leftPre.Length == 0) return 1;
        if (rightPre.Length == 0) return -1;

        var count = Math.Min(leftPre.Length, rightPre.Length);
        for (var i = 0; i < count; i++)
        {
            var left = leftPre[i];
            var right = rightPre[i];
            var leftNum = IsAsciiDigits(left);
            var rightNum = IsAsciiDigits(right);
            if (leftNum && rightNum)
            {
                var numCmp = CompareNumericStrings(left, right);
                if (numCmp != 0) return numCmp;
            }
            else if (leftNum != rightNum)
            {
                // SemVer 2.0 §11.4.3: numeric identifiers always have lower precedence than non-numeric.
                return leftNum ? -1 : 1;
            }
            else
            {
                var strCmp = string.CompareOrdinal(left, right);
                if (strCmp != 0) return strCmp;
            }
        }

        return leftPre.Length.CompareTo(rightPre.Length);
    }

    public static bool operator <(SemVer left, SemVer right) => left.CompareTo(right) < 0;
    public static bool operator >(SemVer left, SemVer right) => left.CompareTo(right) > 0;
    public static bool operator <=(SemVer left, SemVer right) => left.CompareTo(right) <= 0;
    public static bool operator >=(SemVer left, SemVer right) => left.CompareTo(right) >= 0;

    public bool Equals(SemVer other) => CompareTo(other) == 0;

    public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch, PreRelease);

    private static bool TryParseNonNegativeCoreInt(string part, out int value)
    {
        value = 0;
        if (part.Length == 0 || (part.Length > 1 && part[0] == '0') || !IsAsciiDigits(part))
            return false;
        return int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryValidatePreRelease(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty) return false;
        foreach (var range in span.Split('.'))
        {
            var id = span[range];
            if (id.IsEmpty || !AllIdentifierChars(id)) return false;
            if (IsAsciiDigits(id) && id.Length > 1 && id[0] == '0') return false;
        }
        return true;
    }

    private static bool TryValidateMetadata(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty) return false;
        foreach (var range in span.Split('.'))
        {
            var id = span[range];
            if (id.IsEmpty || !AllIdentifierChars(id)) return false;
        }
        return true;
    }

    private static bool AllIdentifierChars(ReadOnlySpan<char> span)
    {
        foreach (var ch in span)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch == '-')) return false;
        }
        return true;
    }

    private static bool IsAsciiDigits(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty) return false;
        foreach (var ch in span)
        {
            if (!char.IsAsciiDigit(ch)) return false;
        }
        return true;
    }

    private static int CompareNumericStrings(string left, string right)
    {
        var a = left.TrimStart('0');
        var b = right.TrimStart('0');
        var lenCmp = a.Length.CompareTo(b.Length);
        return lenCmp != 0 ? lenCmp : string.CompareOrdinal(a, b);
    }
}
