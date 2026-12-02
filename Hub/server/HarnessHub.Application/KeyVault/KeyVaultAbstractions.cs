using System.Runtime.InteropServices;
using System.Security.Cryptography;
using HarnessHub.Contracts.Errors;

namespace HarnessHub.Application.KeyVault;

/// <summary>
/// Persists encrypted Key Vault field ciphertexts using an isolated tenant key file outside
/// both the tenant SQLite database and Decision API keys.
/// </summary>
public interface IKeyVaultSecretProtector
{
    string Protect(Guid entryId, int secretVersion, string fieldKey, string plaintext);
    string Unprotect(Guid entryId, int secretVersion, string fieldKey, string ciphertext);
}

public sealed class KeyVaultSecretException : Exception
{
    public KeyVaultSecretException(string code, string message) : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}

/// <summary>Decrypted secret material passed strictly inside a trusted server-side consumer boundary.</summary>
public sealed class KeyVaultResolvedSecret : IDisposable
{
    private char[]? tokenChars;
    private char[]? apiKeyChars;
    private char[]? usernameChars;
    private char[]? passwordChars;
    private bool disposed;

    internal KeyVaultResolvedSecret(string kind, string? token, string? apiKey, string? username, string? password)
    {
        Kind = kind;
        tokenChars = token?.ToCharArray();
        apiKeyChars = apiKey?.ToCharArray();
        usernameChars = username?.ToCharArray();
        passwordChars = password?.ToCharArray();
    }

    public string Kind { get; }

    public ReadOnlySpan<char> Token
    {
        get { ObjectDisposedException.ThrowIf(disposed, this); return tokenChars ?? ReadOnlySpan<char>.Empty; }
    }

    public ReadOnlySpan<char> ApiKey
    {
        get { ObjectDisposedException.ThrowIf(disposed, this); return apiKeyChars ?? ReadOnlySpan<char>.Empty; }
    }

    public ReadOnlySpan<char> Username
    {
        get { ObjectDisposedException.ThrowIf(disposed, this); return usernameChars ?? ReadOnlySpan<char>.Empty; }
    }

    public ReadOnlySpan<char> Password
    {
        get { ObjectDisposedException.ThrowIf(disposed, this); return passwordChars ?? ReadOnlySpan<char>.Empty; }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Clear(tokenChars);
        Clear(apiKeyChars);
        Clear(usernameChars);
        Clear(passwordChars);
        tokenChars = null;
        apiKeyChars = null;
        usernameChars = null;
        passwordChars = null;
    }

    private static void Clear(char[]? chars)
    {
        if (chars is not null) CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(chars.AsSpan()));
    }
}

public sealed record KeyVaultConsumerDescriptor
{
    public required string ConsumerKey { get; init; }
    public required string DisplayName { get; init; }
    public required IReadOnlyList<string> SupportedKinds { get; init; }
    public required IReadOnlyList<string> SupportedPurposes { get; init; }
    public IReadOnlyList<string>? SupportedCategories { get; init; }
}

public sealed record KeyVaultExecutionContext
{
    public required Guid UsageId { get; init; }
    public required Guid EntryId { get; init; }
    public required int SecretVersion { get; init; }
    public required Guid GrantId { get; init; }
    public required Guid AgentId { get; init; }
    public Guid? MembershipId { get; init; }
    public Guid? ConnectorId { get; init; }
    public Guid? ProjectId { get; init; }
    public Guid? BranchId { get; init; }
    public string? NativeSessionRef { get; init; }
    public required string Purpose { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
}

public sealed record KeyVaultConsumerOutcome
{
    public bool Succeeded { get; init; }
    public string? OutcomeCode { get; init; }
    public string? SafeSummary { get; init; }
}

/// <summary>
/// A verified Hub-side business integration allowed to consume decrypted Key Vault secrets
/// in memory without returning plaintext to callers or proxies.
/// </summary>
public interface IKeyVaultConsumer
{
    KeyVaultConsumerDescriptor Descriptor { get; }
    Task<KeyVaultConsumerOutcome> ExecuteAsync(
        KeyVaultResolvedSecret secret,
        KeyVaultExecutionContext execution,
        CancellationToken cancellationToken);
}

public sealed record KeyVaultConsumeRequest
{
    public required Guid EntryId { get; init; }
    public required string ConsumerKey { get; init; }
    public required string Purpose { get; init; }
    public Guid? ProjectId { get; init; }
    public Guid? BranchId { get; init; }
    public string? NativeSessionRef { get; init; }
    public string? Note { get; init; }
    public int? LeaseSeconds { get; init; }
}

public sealed record KeyVaultConsumeResult
{
    public required Guid UsageId { get; init; }
    public required string Status { get; init; }
    public string? OutcomeCode { get; init; }
    public string? SafeSummary { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
}
