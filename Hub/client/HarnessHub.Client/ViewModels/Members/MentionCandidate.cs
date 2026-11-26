using System.IO;

namespace HarnessHub.Client.ViewModels.Members;

/// <summary>
/// One row in the "@" list: a friend of the group, or a file under the group's folder. Friends come
/// first; files are offered once the user types something to narrow them down.
/// </summary>
public sealed class MentionCandidate
{
    private MentionCandidate(MemberViewModel? member, string? relativePath, Branches.ConversationBranchItemViewModel? branch = null)
    {
        Member = member;
        RelativePath = relativePath;
        Branch = branch;
    }

    public static MentionCandidate Friend(MemberViewModel member) => new(member, null);

    public static MentionCandidate File(string relativePath) => new(null, relativePath);

    /// <summary>A non-active conversation branch (conversation-branches §7.1): picked as a chip, not as text.</summary>
    public static MentionCandidate ForBranch(Branches.ConversationBranchItemViewModel branch, bool firstOfGroup) =>
        new(null, null, branch) { StartsBranchGroup = firstOfGroup };

    public Branches.ConversationBranchItemViewModel? Branch { get; }

    public bool IsBranch => Branch is not null;

    /// <summary>The first branch row carries the "会话分支" group label.</summary>
    public bool StartsBranchGroup { get; private init; }

    public MemberViewModel? Member { get; }

    /// <summary>Forward-slash path relative to the group's folder; null for a friend.</summary>
    public string? RelativePath { get; }

    public bool IsFile => RelativePath is not null;

    public bool IsFriend => Member is not null;

    /// <summary>What shows in bold: the friend's name or the file name.</summary>
    public string Title => Member?.Name ?? Branch?.Title ?? Path.GetFileName(RelativePath!.TrimEnd('/'));

    /// <summary>The second line: a friend's connection state, or the file's directory.</summary>
    public string? Subtitle => Member is not null
        ? Member.ConnectionText
        : Branch is not null ? Branch.ReferenceSubtitle
        : Path.GetDirectoryName(RelativePath!.TrimEnd('/')) is { Length: > 0 } directory ? directory.Replace('\\', '/') : "文件夹根目录";

    /// <summary>Text written into the composer after "@".</summary>
    public string InsertText => Member?.Name ?? Branch?.Title ?? RelativePath!;

    public string AccessibleName => Member is not null ? $"好友 {Member.Name}" : Branch is not null ? $"会话分支 {Branch.Title}，{Branch.MetaText}" : $"{(RelativePath!.EndsWith('/') ? "文件夹" : "文件")} {RelativePath}";

    public string Glyph => Member is not null || Branch is not null ? string.Empty : GlyphFor(RelativePath!);

    private static string GlyphFor(string path)
    {
        if (path.EndsWith('/'))
        {
            return "";
        }

        var extension = Path.GetExtension(path).ToLowerInvariant();
        return extension switch
        {
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".svg" or ".ico" => "",
            ".md" or ".txt" or ".rst" or ".adoc" => "",
            ".json" or ".xml" or ".yaml" or ".yml" or ".toml" or ".ini" or ".config" or ".props" or ".targets" => "",
            ".cs" or ".xaml" or ".js" or ".mjs" or ".ts" or ".tsx" or ".py" or ".rs" or ".go" or ".java" or ".kt" or ".c" or ".cpp" or ".h" or ".sh" or ".ps1" => "",
            ".csproj" or ".sln" or ".slnx" => "",
            _ => ""
        };
    }
}
