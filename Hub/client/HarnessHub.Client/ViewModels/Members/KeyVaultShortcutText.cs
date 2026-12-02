using HarnessHub.Contracts.Queries;

namespace HarnessHub.Client.ViewModels.Members;

/// <summary>
/// Recognizes the desktop-local "@key_vault" / "@key_vault.&lt;label&gt;" shortcut namespace in composer
/// text. Never acts as a friend, file, branch, or model mention.
/// </summary>
public static class KeyVaultShortcutText
{
    public const string Namespace = "key_vault";

    /// <summary>True while typing a strict prefix of "@key_vault" ("key", "key_", ...), before ".".</summary>
    public static bool IsPrefixQuery(string? query) =>
        !string.IsNullOrEmpty(query)
        && query.Length >= 3
        && query.Length < Namespace.Length
        && Namespace.StartsWith(query, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="query"/> is inside the "@key_vault" namespace ("key_vault" or "key_vault.&lt;label&gt;").</summary>
    public static bool TryParseQuery(string? query, out string? label)
    {
        if (!string.IsNullOrEmpty(query))
        {
            if (string.Equals(query, Namespace, StringComparison.OrdinalIgnoreCase))
            {
                label = null;
                return true;
            }

            if (query.Length > Namespace.Length
                && query.StartsWith(Namespace, StringComparison.OrdinalIgnoreCase)
                && query[Namespace.Length] == '.')
            {
                var raw = query[(Namespace.Length + 1)..].Trim();
                label = raw.Length > 0 ? raw : null;
                return true;
            }
        }

        label = null;
        return false;
    }

    /// <summary>True when <paramref name="text"/> still contains an unhandled "@key_vault" shortcut token.</summary>
    public static bool ContainsCommand(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;

        for (var at = text.IndexOf('@'); at >= 0; at = text.IndexOf('@', at + 1))
        {
            if (!SelfMention.CanStartAt(text, at) || at + 1 >= text.Length) continue;

            if (text[at + 1] == '"')
            {
                var innerStart = at + 2;
                if (innerStart + Namespace.Length <= text.Length
                    && string.Compare(text, innerStart, Namespace, 0, Namespace.Length, StringComparison.OrdinalIgnoreCase) == 0)
                {
                    var after = innerStart + Namespace.Length;
                    if (after == text.Length || text[after] is '.' or '"' || char.IsWhiteSpace(text[after]))
                        return true;
                }
                continue;
            }

            if (at + 1 + Namespace.Length <= text.Length
                && string.Compare(text, at + 1, Namespace, 0, Namespace.Length, StringComparison.OrdinalIgnoreCase) == 0)
            {
                var after = at + 1 + Namespace.Length;
                if (after == text.Length || text[after] == '.' || char.IsWhiteSpace(text[after]))
                    return true;
            }
        }

        return false;
    }
}
