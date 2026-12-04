using System.Security.Cryptography;
using System.Text;

namespace HarnessHub.Contracts.Receivers;

/// <summary>
/// Deterministic RFC 4122 v5-shaped UUID for Receiver-installed local MCP/Skill extensions.
/// Keeps <see cref="MessageExtensionMentionInput"/> and <see cref="MessageExtensionMentionView"/>
/// wire schemas strictly unchanged for legacy clients using <c>UnmappedMemberHandling.Disallow</c>.
/// </summary>
public static class LocalExtensionIds
{
    public const int DefaultVersion = 1;

    public static Guid ComputeId(string kind, string extensionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(extensionId);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"harnesshub:local-extension:v1:{kind}:{extensionId}"));
        Span<byte> bytes = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(bytes);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }

    public static bool IsLegacySharedId(string? extensionId) =>
        !string.IsNullOrEmpty(extensionId) &&
        (extensionId.StartsWith("shared-mcp-", StringComparison.OrdinalIgnoreCase) ||
         extensionId.StartsWith("shared-skill-", StringComparison.OrdinalIgnoreCase));
}
