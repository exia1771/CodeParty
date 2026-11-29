using System.Text;
using HarnessHub.Application.Decisions;
using HarnessHub.Contracts.Errors;
using HarnessHub.Infrastructure.Security;

namespace HarnessHub.Infrastructure.Decisions;

/// <summary>
/// Authenticated encryption for Decision credentials. The long-term key is a private file
/// outside the tenant database, so a leaked database or database backup does not expose it.
/// This protects data at rest only; it cannot defend against a compromised service process.
/// </summary>
public sealed class DecisionSecretProtector : IDecisionSecretProtector
{
    private readonly PrivateFileAesGcmKeyStore store;

    public DecisionSecretProtector(string keyFilePath)
    {
        store = new PrivateFileAesGcmKeyStore(
            keyFilePath,
            "A Decision credential key file path is required.",
            MissingKey,
            InvalidKeyFile,
            Unreadable);
    }

    public string Protect(Guid providerId, string fieldKey, string plaintext) =>
        store.Protect(BuildAssociatedData(providerId, fieldKey), plaintext);

    public string Unprotect(Guid providerId, string fieldKey, string ciphertext) =>
        store.Unprotect(BuildAssociatedData(providerId, fieldKey), ciphertext);

    private static byte[] BuildAssociatedData(Guid providerId, string fieldKey)
    {
        if (providerId == Guid.Empty)
            throw new ArgumentException("A provider id is required.", nameof(providerId));
        if (string.IsNullOrEmpty(fieldKey) || fieldKey.Length > 128 || fieldKey.Any(char.IsControl))
            throw new ArgumentException("A valid credential field key is required.", nameof(fieldKey));

        return Encoding.UTF8.GetBytes($"harnesshub.decision.credential.v1\n{providerId:N}\n{fieldKey}");
    }

    private static DecisionProviderException MissingKey() => new(
        BusinessErrorCodes.DecisionProviderConfigError,
        "The Decision credential protection key is unavailable.");

    private static DecisionProviderException InvalidKeyFile() => new(
        BusinessErrorCodes.DecisionProviderConfigError,
        "The Decision credential protection key file is missing, invalid or accessible by other users.");

    private static DecisionProviderException Unreadable() => new(
        BusinessErrorCodes.DecisionProviderConfigError,
        "The stored Decision credential is unreadable with the current protection key.");
}
