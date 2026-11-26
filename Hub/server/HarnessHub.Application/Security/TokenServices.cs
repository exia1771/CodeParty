using System.Security.Cryptography;
using System.Text;

namespace HarnessHub.Application.Security;

public interface ITokenHasher
{
    string Hash(string token);
}

public sealed class Sha256TokenHasher : ITokenHasher
{
    public string Hash(string token)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return Convert.ToHexStringLower(bytes);
    }
}

public interface IAccessTokenGenerator
{
    string CreateToken();
}

public sealed class AccessTokenGenerator : IAccessTokenGenerator
{
    public string CreateToken()
    {
        Span<byte> buffer = stackalloc byte[32];
        RandomNumberGenerator.Fill(buffer);
        return Convert.ToBase64String(buffer)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }
}
