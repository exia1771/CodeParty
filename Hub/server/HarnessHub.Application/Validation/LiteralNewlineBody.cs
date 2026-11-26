using System.Text;

namespace HarnessHub.Application.Validation;

/// <summary>Conservative repair for double-escaped model prose, preserving Markdown code and path/regex examples.</summary>
public static class LiteralNewlineBody
{
    public static string? Normalize(string? body)
    {
        if (string.IsNullOrEmpty(body) || body.IndexOfAny(['\r', '\n']) >= 0 || !body.Contains("\\n", StringComparison.Ordinal)) return body;
        var protectedCode = new bool[body.Length];
        // The input is a single physical line. Matching Markdown delimiters still
        // protect their entire content, including escaped line endings in fences.
        for (var index = 0; index < body.Length; index++)
        {
            if (body[index] is not ('`' or '~') || index > 0 && body[index - 1] == '\\') continue;
            var marker = body[index];
            var count = 1;
            while (index + count < body.Length && body[index + count] == marker) count++;
            if (marker == '~' && count < 3) { index += count - 1; continue; }
            var delimiter = new string(marker, count);
            var end = body.IndexOf(delimiter, index + count, StringComparison.Ordinal);
            end = end < 0 ? body.Length : end + count;
            Array.Fill(protectedCode, true, index, end - index);
            index = end - 1;
        }
        // Regex/tutorial prose stays literal when another regex escape occurs.
        for (var index = 0; index + 1 < body.Length; index++)
            if (!protectedCode[index] && body[index] == '\\' && "dDsSwWbBrtvfpPAGZz".Contains(body[index + 1])) return body;
        StringBuilder? result = null;
        var copied = 0;
        for (var index = 0; index + 1 < body.Length; index++)
        {
            if (body[index] != '\\' || body[index + 1] != 'n' || protectedCode[index] ||
                index > 0 && body[index - 1] == '\\' || IsPath(body, index)) continue;
            result ??= new StringBuilder(body.Length);
            result.Append(body, copied, index - copied).Append('\n');
            copied = index + 2;
            index++;
        }
        return result is null ? body : result.Append(body, copied, body.Length - copied).ToString();
    }

    private static bool IsPath(string body, int index)
    {
        var start = index;
        while (start > 0 && !char.IsWhiteSpace(body[start - 1]) && body[start - 1] is not ('"' or '\'' or '(' or '[' or '{' or '<' or '`')) start--;
        var prefix = body[start..index].Replace("\\n", string.Empty, StringComparison.Ordinal);
        return prefix.Length >= 2 && char.IsAsciiLetter(prefix[0]) && prefix[1] == ':' ||
            prefix.StartsWith("\\\\", StringComparison.Ordinal) || prefix.Contains('/') || prefix.Contains('\\');
    }
}
