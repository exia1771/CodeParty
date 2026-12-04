using System.IO;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Members;

/// <summary>
/// One row in the "@" list: a friend of the group, an enabled team MCP/Skill, a non-active branch,
/// or a file under the group's folder.
/// </summary>
public sealed class MentionCandidate
{
    private MentionCandidate(
        MemberViewModel? member,
        string? relativePath,
        Branches.ConversationBranchItemViewModel? branch = null,
        ExtensionReferenceViewModel? extension = null,
        bool duplicateExtensionName = false,
        bool isKeyVaultShortcut = false,
        string? keyVaultShortcutLabel = null)
    {
        Member = member;
        RelativePath = relativePath;
        Branch = branch;
        Extension = extension;
        DuplicateExtensionName = duplicateExtensionName;
        IsKeyVaultShortcut = isKeyVaultShortcut;
        KeyVaultShortcutLabel = keyVaultShortcutLabel;
    }

    public static MentionCandidate Friend(MemberViewModel member) => new(member, null);

    public static MentionCandidate File(string relativePath) => new(null, relativePath);

    /// <summary>A non-active conversation branch (conversation-branches §7.1): picked as a chip, not as text.</summary>
    public static MentionCandidate ForBranch(Branches.ConversationBranchItemViewModel branch, bool firstOfGroup) =>
        new(null, null, branch) { StartsBranchGroup = firstOfGroup };

    /// <summary>An enabled Hub-managed MCP, Skill, or built-in capability: picked as a structured chip (id + version), never waking friends.</summary>
    public static MentionCandidate ForExtension(ExtensionReferenceViewModel extension, bool firstOfGroup, bool duplicateName = false) =>
        new(null, null, null, extension, duplicateName)
        {
            StartsBuiltinGroup = firstOfGroup && extension.IsBuiltin,
            StartsMcpGroup = firstOfGroup && extension.IsMcp,
            StartsSkillGroup = firstOfGroup && extension.IsSkill
        };

    /// <summary>A desktop-local Key Vault website settings shortcut ("@key_vault" / "@key_vault.&lt;label&gt;").</summary>
    public static MentionCandidate ForKeyVaultShortcut(string? label, bool firstOfGroup = true) =>
        new(null, null, isKeyVaultShortcut: true, keyVaultShortcutLabel: label)
        {
            StartsKeyVaultShortcutGroup = firstOfGroup
        };

    public Branches.ConversationBranchItemViewModel? Branch { get; }
    public ExtensionReferenceViewModel? Extension { get; }
    public bool DuplicateExtensionName { get; }
    public string? KeyVaultShortcutLabel { get; }

    public bool IsBranch => Branch is not null;
    public bool IsExtension => Extension is not null;
    public bool IsMcp => Extension?.IsMcp == true;
    public bool IsSkill => Extension?.IsSkill == true;
    public bool IsBuiltin => Extension?.IsBuiltin == true;
    public bool IsKeyVaultShortcut { get; }

    /// <summary>The first branch row carries the "会话分支" group label.</summary>
    public bool StartsBranchGroup { get; private init; }
    public bool StartsBuiltinGroup { get; private init; }
    public bool StartsMcpGroup { get; private init; }
    public bool StartsSkillGroup { get; private init; }
    public bool StartsKeyVaultShortcutGroup { get; private init; }

    public MemberViewModel? Member { get; }

    /// <summary>Forward-slash path relative to the group's folder; null for a friend.</summary>
    public string? RelativePath { get; }

    public bool IsFile => RelativePath is not null;

    public bool IsFriend => Member is not null;

    /// <summary>What shows in bold: the friend's name, extension name, branch title, shortcut action, or file name.</summary>
    public string Title => IsKeyVaultShortcut
        ? (KeyVaultShortcutLabel is { Length: > 0 } label ? Loc.F("Chat.0801", label) : Loc.T("Chat.0802"))
        : Member?.Name ?? Extension?.DisplayName ?? Branch?.Title ?? Path.GetFileName(RelativePath!.TrimEnd('/'));

    /// <summary>The second line: connection state, extension description/disambiguator, branch subtitle, shortcut hint, or directory.</summary>
    public string? Subtitle
    {
        get
        {
            if (IsKeyVaultShortcut)
            {
                return KeyVaultShortcutLabel is { Length: > 0 } label
                    ? Loc.F("Chat.0803", label)
                    : Loc.T("Chat.0804");
            }
            if (Member is not null) return Member.ConnectionText;
            if (Extension is { } ext)
            {
                if (ext.IsBuiltin)
                {
                    return string.IsNullOrWhiteSpace(ext.Description) ? ext.ExtensionId : $"{ext.Description} · {ext.ExtensionId}";
                }

                var shortDigest = ext.DefinitionVersion is { Length: >= 8 } ? ext.DefinitionVersion[..8] : ext.Id.ToString("N")[..6];
                var meta = !string.IsNullOrWhiteSpace(ext.SourceLabel)
                    ? (DuplicateExtensionName ? $"{ext.SourceLabel} · #{shortDigest}" : ext.SourceLabel)
                    : (DuplicateExtensionName ? $"{ext.ExtensionId} · #{shortDigest}" : ext.ExtensionId);
                return string.IsNullOrWhiteSpace(ext.Description) ? meta : $"{ext.Description} · {meta}";
            }
            if (Branch is not null) return Branch.ReferenceSubtitle;
            return Path.GetDirectoryName(RelativePath!.TrimEnd('/')) is { Length: > 0 } directory ? directory.Replace('\\', '/') : Loc.T("Member.0335");
        }
    }

    /// <summary>Text written into the composer after "@".</summary>
    public string InsertText => IsKeyVaultShortcut
        ? (KeyVaultShortcutLabel is { Length: > 0 } label ? $"{KeyVaultShortcutText.Namespace}.{label}" : KeyVaultShortcutText.Namespace)
        : Member?.Name ?? Extension?.DisplayName ?? Branch?.Title ?? RelativePath!;

    public string AccessibleName => IsKeyVaultShortcut ? Loc.F("Chat.0805", Title, Subtitle ?? string.Empty)
        : Member is not null ? Loc.F("Member.0336", Member.Name)
        : Extension is not null ? Extension.AccessibleName
        : Branch is not null ? Loc.F("Member.0337", Branch.Title, Branch.MetaText)
        : $"{(RelativePath!.EndsWith('/') ? Loc.T("Member.0338") : Loc.T("Background.0052"))} {RelativePath}";

    public string Glyph => Extension is not null ? Extension.Glyph
        : Member is not null || Branch is not null ? string.Empty
        : GlyphFor(RelativePath!);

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
