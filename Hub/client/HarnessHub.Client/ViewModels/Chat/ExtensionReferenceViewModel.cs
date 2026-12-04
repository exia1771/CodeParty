using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>One structured @mcp, @skill, or @builtin reference attached to a composer chip or message bubble.</summary>
public sealed class ExtensionReferenceViewModel(
    string kind,
    Guid id,
    int version,
    string definitionVersion,
    string extensionId,
    string displayName,
    string? description = null,
    string? sourceLabel = null)
{
    public string Kind { get; } = kind;
    public Guid Id { get; } = id;
    public int Version { get; } = version;
    public string DefinitionVersion { get; } = definitionVersion;
    public string ExtensionId { get; } = extensionId;
    public string DisplayName { get; } = displayName;
    public string? Description { get; } = description;
    public string? SourceLabel { get; } = sourceLabel;

    public bool IsMcp => string.Equals(Kind, "mcp", StringComparison.Ordinal);
    public bool IsSkill => string.Equals(Kind, "skill", StringComparison.Ordinal);
    public bool IsBuiltin => string.Equals(Kind, BuiltinExtensions.Kind, StringComparison.Ordinal);
    public string KindLabel => IsMcp ? "MCP" : IsBuiltin ? Loc.T("Chat.0811") : "Skill";
    public string Glyph => IsMcp ? "\uE943" : IsBuiltin ? "\uE774" : "\uE8A5";
    public string ShortDigest => DefinitionVersion is { Length: >= 8 } ? DefinitionVersion[..8] : DefinitionVersion;
    public string ShortTag => IsBuiltin
        ? $"{KindLabel} · v{Version}"
        : !string.IsNullOrWhiteSpace(SourceLabel)
            ? $"{KindLabel} · {SourceLabel}"
            : !string.IsNullOrWhiteSpace(ShortDigest)
                ? $"{KindLabel} · #{ShortDigest}"
                : $"{KindLabel} · v{Version}";
    public string AccessibleName => Loc.F("Settings.0245", KindLabel, DisplayName, Version);

    public MessageExtensionMentionInput ToInput() => new()
    {
        Kind = Kind,
        Id = Id,
        Version = Version,
        DefinitionVersion = DefinitionVersion
    };

    public static ExtensionReferenceViewModel FromView(MessageExtensionMentionView view) =>
        new(view.Kind, view.Id, view.Version, view.DefinitionVersion, view.ExtensionId, view.DisplayName);

    public static ExtensionReferenceViewModel FromInstalled(ReceiverExtensionOption option, string? sourceLabel = null) =>
        new(
            option.Kind,
            LocalExtensionIds.ComputeId(option.Kind, option.ExtensionId),
            LocalExtensionIds.DefaultVersion,
            option.DefinitionVersion,
            option.ExtensionId,
            option.DisplayName,
            option.Description,
            sourceLabel);

    public static ExtensionReferenceViewModel BuiltinWebArtifacts() => new(
        BuiltinExtensions.Kind,
        BuiltinExtensions.WebArtifactsId,
        BuiltinExtensions.WebArtifactsVersion,
        BuiltinExtensions.WebArtifactsDefinitionVersion,
        BuiltinExtensions.WebArtifactsExtensionId,
        Loc.T("Chat.0812"),
        Loc.T("Chat.0813"));

    public static IReadOnlyList<ExtensionReferenceViewModel> BuiltinCandidates() =>
        [BuiltinWebArtifacts()];
}
