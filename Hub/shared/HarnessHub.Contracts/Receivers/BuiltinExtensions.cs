using System.Security.Cryptography;
using HarnessHub.Contracts.Localization;

namespace HarnessHub.Contracts.Receivers;

/// <summary>Reserved Hub built-in capabilities selectable via @ in chat, separate from team-uploaded SharedMcp and SharedSkill entries.</summary>
public static class BuiltinExtensions
{
    public const string Kind = "builtin";

    public static readonly Guid WebArtifactsId = new("b17e0001-7e5b-4a8a-9c00-000000000001");
    public const string WebArtifactsExtensionId = "builtin-web-artifacts";
    public const int WebArtifactsVersion = 1;
    public static readonly string WebArtifactsDefinitionVersion =
        Convert.ToHexStringLower(SHA256.HashData("harnesshub:builtin-web-artifacts:v1"u8));

    public static IReadOnlyList<BuiltinExtensionDefinition> All { get; } =
    [
        new(
            WebArtifactsId,
            WebArtifactsExtensionId,
            WebArtifactsVersion,
            WebArtifactsDefinitionVersion,
            "网页草稿与作品",
            "Web Drafts & Artifacts",
            "打开/关闭网页草稿，发布/接收 .hhweb 网页作品（web-artifacts）",
            "Open/close web drafts; publish/receive .hhweb web artifacts")
    ];

    public static bool TryFind(Guid id, out BuiltinExtensionDefinition definition)
    {
        foreach (var item in All)
        {
            if (item.Id == id)
            {
                definition = item;
                return true;
            }
        }

        definition = null!;
        return false;
    }
}

public sealed record BuiltinExtensionDefinition(
    Guid Id,
    string ExtensionId,
    int Version,
    string DefinitionVersion,
    string ZhDisplayName,
    string EnDisplayName,
    string ZhDescription,
    string EnDescription)
{
    public string DisplayNameFor(string? language) =>
        HarnessLanguage.IsChinese(language) ? ZhDisplayName : EnDisplayName;

    public string DescriptionFor(string? language) =>
        HarnessLanguage.IsChinese(language) ? ZhDescription : EnDescription;
}
