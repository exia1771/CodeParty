using System.Text.RegularExpressions;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// Spots destructive or hard-to-undo fragments in a command a friend asks to run (2026-11-10 一期 R8：“部分危险指令高亮提示例如 rm”).
/// Only a visual hint for the approval card — it never blocks, approves or rejects anything; the user decides.
/// </summary>
public static partial class DangerousCommand
{
    public sealed record Hit(int Start, int Length, string Reason);

    private static readonly (Regex Pattern, string Reason)[] Rules =
    [
        (Rm(), Loc.T("Chat.0182")),
        (WinDelete(), Loc.T("Chat.0183")),
        (RemoveItem(), Loc.T("Chat.0184")),
        (GitReset(), Loc.T("Chat.0185")),
        (GitClean(), Loc.T("Chat.0186")),
        (GitForcePush(), Loc.T("Chat.0187")),
        (GitBranchDelete(), Loc.T("Chat.0188")),
        (Disk(), Loc.T("Chat.0189")),
        (Chmod(), Loc.T("Chat.0190")),
        (PipeToShell(), Loc.T("Chat.0191")),
        (Power(), Loc.T("Chat.0192")),
        (SqlDrop(), Loc.T("Chat.0193")),
        (Kill(), Loc.T("Chat.0194")),
    ];

    public static IReadOnlyList<Hit> Find(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return [];
        var hits = new List<Hit>();
        foreach (var (pattern, reason) in Rules)
        {
            foreach (Match match in pattern.Matches(command))
            {
                if (hits.Any(hit => match.Index < hit.Start + hit.Length && hit.Start < match.Index + match.Length)) continue;
                hits.Add(new Hit(match.Index, match.Length, reason));
            }
        }
        return hits.OrderBy(hit => hit.Start).ToArray();
    }

    /// <summary>"包含危险操作：删除文件（rm）、强制推送…" or null.</summary>
    public static string? Describe(string? command)
    {
        var reasons = Find(command).Select(hit => hit.Reason).Distinct().ToArray();
        return reasons.Length == 0 ? null : Loc.T("Chat.0195") + string.Join("、", reasons);
    }

    [GeneratedRegex(@"(?<![\w-])rm(\s+-[a-zA-Z]+)*(?=\s)", RegexOptions.CultureInvariant)]
    private static partial Regex Rm();

    [GeneratedRegex(@"(?<![\w-])(del|erase|rd|rmdir)\s+(/[sqf]\s*)+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WinDelete();

    [GeneratedRegex(@"\b(Remove-Item|ri)\b[^|;&\n]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RemoveItem();

    [GeneratedRegex(@"\bgit\s+reset\s+--hard\b", RegexOptions.CultureInvariant)]
    private static partial Regex GitReset();

    [GeneratedRegex(@"\bgit\s+clean\s+-[a-zA-Z]*[fdx][a-zA-Z]*", RegexOptions.CultureInvariant)]
    private static partial Regex GitClean();

    [GeneratedRegex(@"\bgit\s+push\b[^|;&\n]*(--force\b|--force-with-lease\b|\s-f\b)", RegexOptions.CultureInvariant)]
    private static partial Regex GitForcePush();

    [GeneratedRegex(@"\bgit\s+branch\s+-D\b", RegexOptions.CultureInvariant)]
    private static partial Regex GitBranchDelete();

    [GeneratedRegex(@"\b(mkfs(\.\w+)?|format\s+[a-zA-Z]:|diskpart|dd\s+[^|;&\n]*of=/dev/)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Disk();

    [GeneratedRegex(@"\b(chmod|chown)\s+-R\b[^|;&\n]*", RegexOptions.CultureInvariant)]
    private static partial Regex Chmod();

    [GeneratedRegex(@"\b(curl|wget|iwr|Invoke-WebRequest)\b[^|\n]*\|\s*(sudo\s+)?(sh|bash|zsh|iex|Invoke-Expression|pwsh|powershell)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PipeToShell();

    [GeneratedRegex(@"\b(shutdown|reboot|Stop-Computer|Restart-Computer)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Power();

    [GeneratedRegex(@"\b(DROP\s+(TABLE|DATABASE|SCHEMA)|TRUNCATE\s+TABLE|DELETE\s+FROM\s+\w+\s*(;|$))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SqlDrop();

    [GeneratedRegex(@"\b(kill\s+-9|pkill|killall|taskkill\s+[^|;&\n]*/F)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Kill();
}
