using HarnessHub.Application.Errors;

namespace HarnessHub.Application.Services;

/// <summary>
/// Shared keyword rules of the desktop searches (conversation-search.md, receiver-background-tasks.md §6):
/// query validation, ASCII-only case folding and the 320-unit excerpt. Errors never echo the query.
/// </summary>
internal static class SearchText
{
    public const int ExcerptLength = 320;
    private const int LeadingContext = 60;

    public static void ValidateQuery(string? query)
    {
        if (query is null || query.Length is < 1 or > 200 || string.IsNullOrWhiteSpace(query) || query.Contains('\0'))
            throw Fail.Validation("query must contain 1 to 200 valid text units.", "query");
        for (var index = 0; index < query.Length; index++)
        {
            if (!char.IsSurrogate(query[index])) continue;
            if (!char.IsHighSurrogate(query[index]) || index + 1 == query.Length || !char.IsLowSurrogate(query[++index]))
                throw Fail.Validation("query must contain valid Unicode text.", "query");
        }
    }

    /// <summary>Folds A-Z only, like SQLite lower(); the length never changes, so indexes map back to the original.</summary>
    public static string FoldAscii(string value) => string.Create(value.Length, value, (destination, source) =>
    {
        for (var index = 0; index < source.Length; index++) destination[index] = source[index] is >= 'A' and <= 'Z'
            ? (char)(source[index] + ('a' - 'A')) : source[index];
    });

    /// <summary>Whether <paramref name="text"/> contains the folded query (ordinal after ASCII folding).</summary>
    public static bool Contains(string? text, string normalized) =>
        !string.IsNullOrEmpty(text) && FoldAscii(text).Contains(normalized, StringComparison.Ordinal);

    /// <summary>At most 320 UTF-16 units around the first match, never splitting a surrogate pair.</summary>
    public static (string Excerpt, int MatchStart) Excerpt(string body, string normalized)
    {
        var match = FoldAscii(body).IndexOf(normalized, StringComparison.Ordinal);
        var start = Math.Max(0, match - LeadingContext);
        if (start > 0 && char.IsLowSurrogate(body[start])) start--;
        var end = Math.Min(body.Length, start + ExcerptLength);
        if (end < body.Length && char.IsLowSurrogate(body[end])) end--;
        return (body[start..end], match - start);
    }
}
