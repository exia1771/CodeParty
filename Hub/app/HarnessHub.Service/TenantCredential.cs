using System.Security.Cryptography;
using System.Text;
using HarnessHub.Application.Security;

namespace HarnessHub.Service;

internal static class TenantCredential
{
    public const string ChatSendHeader = "X-HarnessHub-Worker-Chat-Send";
    public const string LinkedHeader = "X-HarnessHub-Worker-Linked-Device";
    public const string WorkerHeader = "X-HarnessHub-Worker-Key";
    public const string WorkerKeyEnvironment = "HARNESSHUB_WORKER_KEY";

    public static bool TryRead(string token, string prefix, out Guid tenantId)
    {
        tenantId = default;
        var parts = token.Split('.');
        return parts.Length == 3 && parts[0] == prefix && parts[1].Length == 32 &&
            Guid.TryParseExact(parts[1], "N", out tenantId) && tenantId != Guid.Empty &&
            parts[2].Length >= 32 && parts[2].Length <= 128 &&
            parts[2].All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
    }

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static bool Matches(string token, string expectedHash)
    {
        if (token.Length > 512) return false;
        var computed = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        var expected = Convert.FromHexString(expectedHash);
        return CryptographicOperations.FixedTimeEquals(computed, expected);
    }
}

internal sealed class TenantAccessTokenGenerator(Guid tenantId) : IAccessTokenGenerator
{
    public string CreateToken() => $"hhc.{tenantId:N}.{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))}";
}
