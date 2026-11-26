namespace HarnessHub.Contracts.Queries;

public static class SelfMention
{
    public static string Name(string? callName) => string.IsNullOrWhiteSpace(callName) ? "用户" : callName.Trim();

    public static bool Matches(string? text, string? callName)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var name = Name(callName);
        for (var at = text.IndexOf('@'); at >= 0; at = text.IndexOf('@', at + 1))
        {
            if (CanStartAt(text, at) && text.AsSpan(at + 1).StartsWith(name, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public static bool CanStartAt(string text, int at) => at == 0 || !(char.IsLetterOrDigit(text[at - 1]) || text[at - 1] == '_');
}
