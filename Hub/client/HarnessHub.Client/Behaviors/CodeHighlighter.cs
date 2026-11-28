using System.Text.RegularExpressions;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Behaviors;

public enum CodeTokenKind
{
    Keyword,
    String,
    Comment,
    Number,
    Type,
    Tag,
    Attribute
}

public readonly record struct CodeToken(int Start, int Length, CodeTokenKind Kind);

/// <summary>
/// A small lexical highlighter for message code blocks. It only classifies characters for
/// coloring; the code is never parsed for meaning, evaluated or rewritten, and the token
/// spans always cover the original text exactly once in order.
/// </summary>
public static partial class CodeHighlighter
{
    /// <summary>Text beyond this is shown plain, keeping long pastes cheap to lay out.</summary>
    public const int MaxHighlightedChars = 40_000;

    private sealed record Spec(
        HashSet<string> Keywords,
        HashSet<string> Types,
        string[] LineComments,
        (string Open, string Close)[] BlockComments,
        string Quotes,
        bool HashNeedsBoundary = false,
        bool Variables = false,
        bool Decorators = false,
        bool TripleQuotes = false,
        bool BackslashEscapes = true,
        bool JsonKeys = false,
        bool YamlKeys = false,
        bool Cmdlets = false);

    private static readonly StringComparer Sensitive = StringComparer.Ordinal;
    private static readonly StringComparer Insensitive = StringComparer.OrdinalIgnoreCase;

    private static HashSet<string> Words(string words, StringComparer comparer)
        => new(words.Split(' ', StringSplitOptions.RemoveEmptyEntries), comparer);

    private static readonly Spec CSharp = new(
        Words("abstract as async await base break case catch checked class const continue default delegate do else enum event explicit extern false finally fixed for foreach get goto if implicit in init interface internal is lock namespace new null operator out override params partial private protected public readonly record ref required return sealed set sizeof stackalloc static struct switch this throw true try typeof unchecked unsafe using value var virtual void volatile when where while with yield", Sensitive),
        Words("bool byte char decimal double dynamic float int long nint nuint object sbyte short string uint ulong ushort Task List Dictionary IEnumerable Span", Sensitive),
        ["//"], [("/*", "*/")], "\"'", TripleQuotes: true);

    private static readonly Spec JavaScript = new(
        Words("abstract as async await break case catch class const constructor continue debugger declare default delete do else enum export extends false finally for from function get if implements import in instanceof interface let new null of private protected public readonly return satisfies set static super switch this throw true try type typeof undefined var void while with yield", Sensitive),
        Words("any bigint boolean never number object string symbol unknown Array Promise Map Set Record", Sensitive),
        ["//"], [("/*", "*/")], "\"'`");

    private static readonly Spec Json = new(
        Words("true false null", Sensitive), Words("", Sensitive), ["//"], [("/*", "*/")], "\"", JsonKeys: true);

    private static readonly Spec Python = new(
        Words("and as assert async await break class continue def del elif else except False finally for from global if import in is lambda None nonlocal not or pass raise return self True try while with yield match case", Sensitive),
        Words("bool bytes dict float int list object set str tuple", Sensitive),
        ["#"], [], "\"'", Decorators: true, TripleQuotes: true);

    private static readonly Spec Shell = new(
        Words("if then else elif fi for in do done case esac while until function return export local readonly declare unset shift exit break continue source alias echo cd set trap eval exec sudo", Sensitive),
        Words("", Sensitive), ["#"], [], "\"'", HashNeedsBoundary: true, Variables: true);

    private static readonly Spec PowerShell = new(
        Words("begin break catch class continue data do dynamicparam else elseif end enum exit filter finally for foreach function if in param process return switch throw trap try until using while -and -or -not -eq -ne -gt -ge -lt -le -like -match -contains -in", Insensitive),
        Words("", Insensitive), ["#"], [("<#", "#>")], "\"'", HashNeedsBoundary: true, Variables: true, BackslashEscapes: false, Cmdlets: true);

    private static readonly Spec Sql = new(
        Words("add all alter and as asc begin between by case check column commit constraint create cross database default delete desc distinct drop else end exists foreign from full group having if in index inner insert into is join key left like limit not null offset on or order outer primary references returning right rollback select set table then top transaction truncate union unique update values view when where with", Insensitive),
        Words("bigint bit blob boolean char date datetime decimal float int integer nvarchar real smallint text timestamp varchar", Insensitive),
        ["--"], [("/*", "*/")], "'\"", BackslashEscapes: false);

    private static readonly Spec Yaml = new(
        Words("true false null yes no on off", Insensitive), Words("", Sensitive), ["#"], [], "\"'", HashNeedsBoundary: true, YamlKeys: true);

    /// <summary>Canonical language for a fenced info string or "language-x" class, or null when unsupported.</summary>
    public static string? Normalize(string? info)
    {
        var value = FirstWord(info)?.ToLowerInvariant();
        return value switch
        {
            "cs" or "c#" or "csharp" or "cake" => "csharp",
            "js" or "javascript" or "jsx" or "mjs" or "cjs" or "ts" or "typescript" or "tsx" => "javascript",
            "json" or "jsonc" or "json5" => "json",
            "py" or "python" or "python3" => "python",
            "sh" or "bash" or "shell" or "zsh" or "console" or "shellscript" => "shell",
            "ps" or "ps1" or "powershell" or "pwsh" => "powershell",
            "xml" or "html" or "htm" or "xhtml" or "xaml" or "svg" or "csproj" or "props" or "vue" => "markup",
            "sql" or "sqlite" or "tsql" or "mysql" or "postgres" or "postgresql" => "sql",
            "yaml" or "yml" => "yaml",
            _ => null
        };
    }

    /// <summary>The label shown above a code block: the author's own language word, or "代码".</summary>
    public static string Label(string? info)
    {
        var value = FirstWord(info);
        if (string.IsNullOrEmpty(value)) return Loc.T("Ui.0001");
        return value.Length > 24 ? value[..24] : value;
    }

    private static string? FirstWord(string? info)
    {
        if (string.IsNullOrWhiteSpace(info)) return null;
        var trimmed = info.Trim();
        var end = 0;
        while (end < trimmed.Length && !char.IsWhiteSpace(trimmed[end]) && trimmed[end] != '{' && trimmed[end] != ',') end++;
        var word = trimmed[..end];
        return word.All(c => !char.IsControl(c)) ? word : null;
    }

    public static IReadOnlyList<CodeToken> Tokenize(string code, string? language)
    {
        var tokens = new List<CodeToken>();
        if (string.IsNullOrEmpty(code)) return tokens;
        var length = Math.Min(code.Length, MaxHighlightedChars);
        switch (Normalize(language))
        {
            case "markup": TokenizeMarkup(code, length, tokens); break;
            case "csharp": TokenizeGeneric(code, length, CSharp, tokens); break;
            case "javascript": TokenizeGeneric(code, length, JavaScript, tokens); break;
            case "json": TokenizeGeneric(code, length, Json, tokens); break;
            case "python": TokenizeGeneric(code, length, Python, tokens); break;
            case "shell": TokenizeGeneric(code, length, Shell, tokens); break;
            case "powershell": TokenizeGeneric(code, length, PowerShell, tokens); break;
            case "sql": TokenizeGeneric(code, length, Sql, tokens); break;
            case "yaml": TokenizeGeneric(code, length, Yaml, tokens); break;
        }
        return tokens;
    }

    [GeneratedRegex(@"\G[ \t]*(?:-[ \t]+)?(?<key>[^\s#:'""\-][^:#\r\n]*?|""[^""\r\n]*""|'[^'\r\n]*')[ \t]*:(?=[ \t]|\r?$|\n|$)", RegexOptions.CultureInvariant)]
    private static partial Regex YamlKey();

    [GeneratedRegex(@"\G(?:0[xX][0-9a-fA-F_]+|0[bB][01_]+|(?:\d[\d_]*(?:\.\d[\d_]*)?|\.\d[\d_]*)(?:[eE][+-]?\d+)?)[a-zA-Z]{0,3}", RegexOptions.CultureInvariant)]
    private static partial Regex NumberPattern();

    private static void TokenizeGeneric(string code, int length, Spec spec, List<CodeToken> tokens)
    {
        var i = 0;
        var lineStart = true;
        while (i < length)
        {
            var c = code[i];
            if (spec.YamlKeys && lineStart)
            {
                lineStart = false;
                var key = YamlKey().Match(code, i);
                if (key.Success && key.Index + key.Length <= length)
                {
                    var group = key.Groups["key"];
                    tokens.Add(new CodeToken(group.Index, group.Length, CodeTokenKind.Attribute));
                    i = group.Index + group.Length;
                    continue;
                }
            }
            if (c == '\n') { lineStart = true; i++; continue; }

            var block = spec.BlockComments.FirstOrDefault(pair => string.CompareOrdinal(code, i, pair.Open, 0, pair.Open.Length) == 0);
            if (block.Open is not null)
            {
                var close = code.IndexOf(block.Close, i + block.Open.Length, StringComparison.Ordinal);
                var end = close < 0 ? length : Math.Min(length, close + block.Close.Length);
                tokens.Add(new CodeToken(i, end - i, CodeTokenKind.Comment));
                i = end;
                continue;
            }
            var line = spec.LineComments.FirstOrDefault(prefix => string.CompareOrdinal(code, i, prefix, 0, prefix.Length) == 0);
            if (line is not null && (!spec.HashNeedsBoundary || i == 0 || char.IsWhiteSpace(code[i - 1])))
            {
                var end = code.IndexOf('\n', i);
                end = end < 0 ? length : Math.Min(end, length);
                tokens.Add(new CodeToken(i, end - i, CodeTokenKind.Comment));
                i = end;
                continue;
            }
            if (spec.Quotes.Contains(c) || (c is '@' or '$' && i + 1 < length && code[i + 1] == '"' && ReferenceEquals(spec, CSharp)))
            {
                var end = ReadString(code, i, length, spec);
                var kind = CodeTokenKind.String;
                if (spec.JsonKeys)
                {
                    var next = end;
                    while (next < length && code[next] is ' ' or '\t') next++;
                    if (next < length && code[next] == ':') kind = CodeTokenKind.Attribute;
                }
                tokens.Add(new CodeToken(i, end - i, kind));
                i = end;
                continue;
            }
            if (char.IsDigit(c) || (c == '.' && i + 1 < length && char.IsDigit(code[i + 1])))
            {
                if (i > 0 && (char.IsLetterOrDigit(code[i - 1]) || code[i - 1] == '_'))
                {
                    i++;
                    continue;
                }
                var number = NumberPattern().Match(code, i);
                if (number.Success && number.Length > 0)
                {
                    var end = Math.Min(length, i + number.Length);
                    tokens.Add(new CodeToken(i, end - i, CodeTokenKind.Number));
                    i = end;
                    continue;
                }
            }
            if (spec.Variables && c == '$' && i + 1 < length && (char.IsLetter(code[i + 1]) || code[i + 1] is '_' or '{' or '(' ))
            {
                var end = i + 1;
                if (code[end] == '{')
                {
                    var close = code.IndexOf('}', end);
                    end = close < 0 || close >= length ? end + 1 : close + 1;
                }
                else if (code[end] != '(')
                {
                    while (end < length && (char.IsLetterOrDigit(code[end]) || code[end] is '_' or ':')) end++;
                }
                else end++;
                tokens.Add(new CodeToken(i, end - i, CodeTokenKind.Attribute));
                i = end;
                continue;
            }
            if (spec.Decorators && c == '@' && i + 1 < length && char.IsLetter(code[i + 1]) && (i == 0 || char.IsWhiteSpace(code[i - 1])))
            {
                var end = i + 1;
                while (end < length && (char.IsLetterOrDigit(code[end]) || code[end] is '_' or '.')) end++;
                tokens.Add(new CodeToken(i, end - i, CodeTokenKind.Type));
                i = end;
                continue;
            }
            if (char.IsLetter(c) || c == '_' || (spec.Cmdlets && c == '-' && i + 1 < length && char.IsLetter(code[i + 1]) && (i == 0 || !char.IsLetterOrDigit(code[i - 1]))))
            {
                if (i > 0 && (char.IsLetterOrDigit(code[i - 1]) || code[i - 1] == '_'))
                {
                    i++;
                    continue;
                }
                var end = i + 1;
                while (end < length && (char.IsLetterOrDigit(code[end]) || code[end] == '_' || (spec.Cmdlets && code[end] == '-' && end + 1 < length && char.IsLetter(code[end + 1]))))
                    end++;
                var word = code[i..end];
                if (spec.Keywords.Contains(word)) tokens.Add(new CodeToken(i, end - i, CodeTokenKind.Keyword));
                else if (spec.Types.Contains(word)) tokens.Add(new CodeToken(i, end - i, CodeTokenKind.Type));
                else if (spec.Cmdlets && word.IndexOf('-') > 0 && char.IsUpper(word[0])) tokens.Add(new CodeToken(i, end - i, CodeTokenKind.Type));
                i = end;
                continue;
            }
            i++;
        }
    }

    private static int ReadString(string code, int start, int length, Spec spec)
    {
        var i = start;
        var verbatim = false;
        if (code[i] is '@' or '$')
        {
            verbatim = code[i] == '@';
            i++;
        }
        var quote = code[i];
        if (spec.TripleQuotes && i + 2 < length && code[i + 1] == quote && code[i + 2] == quote)
        {
            var delimiter = new string(quote, 3);
            var close = code.IndexOf(delimiter, i + 3, StringComparison.Ordinal);
            return close < 0 ? length : Math.Min(length, close + 3);
        }
        var multiline = quote == '`' || verbatim;
        i++;
        while (i < length)
        {
            var c = code[i];
            if (c == '\n' && !multiline) return i;
            if (c == '\\' && spec.BackslashEscapes && !verbatim) { i += 2; continue; }
            if (c == '`' && spec.Cmdlets && quote == '"') { i += 2; continue; }
            if (c == quote)
            {
                // SQL, PowerShell and C# verbatim strings escape a quote by doubling it.
                if ((verbatim || !spec.BackslashEscapes) && i + 1 < length && code[i + 1] == quote) { i += 2; continue; }
                return i + 1;
            }
            i++;
        }
        return Math.Min(i, length);
    }

    private static void TokenizeMarkup(string code, int length, List<CodeToken> tokens)
    {
        var i = 0;
        while (i < length)
        {
            if (string.CompareOrdinal(code, i, "<!--", 0, 4) == 0)
            {
                var close = code.IndexOf("-->", i + 4, StringComparison.Ordinal);
                var end = close < 0 ? length : Math.Min(length, close + 3);
                tokens.Add(new CodeToken(i, end - i, CodeTokenKind.Comment));
                i = end;
                continue;
            }
            if (code[i] == '<' && i + 1 < length && (char.IsLetter(code[i + 1]) || code[i + 1] is '/' or '?' or '!'))
            {
                var nameEnd = i + 1;
                if (code[nameEnd] is '/' or '?' or '!') nameEnd++;
                while (nameEnd < length && (char.IsLetterOrDigit(code[nameEnd]) || code[nameEnd] is ':' or '-' or '_' or '.')) nameEnd++;
                tokens.Add(new CodeToken(i, nameEnd - i, CodeTokenKind.Tag));
                i = nameEnd;
                // Attributes until the end of the tag.
                while (i < length && code[i] != '>' && code[i] != '<')
                {
                    var c = code[i];
                    if (c is '"' or '\'')
                    {
                        var close = code.IndexOf(c, i + 1);
                        var end = close < 0 || close >= length ? length : close + 1;
                        tokens.Add(new CodeToken(i, end - i, CodeTokenKind.String));
                        i = end;
                        continue;
                    }
                    if (char.IsLetter(c) || c == '_' || c == ':')
                    {
                        var end = i + 1;
                        while (end < length && (char.IsLetterOrDigit(code[end]) || code[end] is ':' or '-' or '_' or '.')) end++;
                        tokens.Add(new CodeToken(i, end - i, CodeTokenKind.Attribute));
                        i = end;
                        continue;
                    }
                    if (c is '/' or '?' && i + 1 < length && code[i + 1] == '>')
                    {
                        tokens.Add(new CodeToken(i, 2, CodeTokenKind.Tag));
                        i += 2;
                        goto closed;
                    }
                    i++;
                }
                if (i < length && code[i] == '>')
                {
                    tokens.Add(new CodeToken(i, 1, CodeTokenKind.Tag));
                    i++;
                }
                closed:
                continue;
            }
            i++;
        }
    }
}
