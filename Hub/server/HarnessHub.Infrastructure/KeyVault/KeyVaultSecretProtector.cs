using System.Text;
using HarnessHub.Application.KeyVault;
using HarnessHub.Contracts.Errors;
using HarnessHub.Infrastructure.Security;

namespace HarnessHub.Infrastructure.KeyVault;

/// <summary>
/// Authenticated encryption for Key Vault secret fields. Uses its own private key file separate
/// from both the tenant database and Decision API keys, and binds AAD to entryId + secretVersion + fieldKey.
/// </summary>
public sealed class KeyVaultSecretProtector : IKeyVaultSecretProtector
{
    private readonly PrivateFileAesGcmKeyStore store;

    public KeyVaultSecretProtector(string keyFilePath)
    {
        store = new PrivateFileAesGcmKeyStore(
            keyFilePath,
            "A Key Vault protection key file path is required.",
            MissingKey,
            InvalidKeyFile,
            Unreadable);
    }

    public string Protect(Guid entryId, int secretVersion, string fieldKey, string plaintext) =>
        store.Protect(BuildAssociatedData(entryId, secretVersion, fieldKey), plaintext);

    public string Unprotect(Guid entryId, int secretVersion, string fieldKey, string ciphertext) =>
        store.Unprotect(BuildAssociatedData(entryId, secretVersion, fieldKey), ciphertext);

    private static byte[] BuildAssociatedData(Guid entryId, int secretVersion, string fieldKey)
    {
        if (entryId == Guid.Empty)
            throw new ArgumentException("A Key Vault entry id is required.", nameof(entryId));
        if (secretVersion < 1)
            throw new ArgumentOutOfRangeException(nameof(secretVersion), "Secret version must be positive.");
        if (string.IsNullOrEmpty(fieldKey) || fieldKey.Length > 64 || fieldKey.Any(char.IsControl))
            throw new ArgumentException("A valid Key Vault field key is required.", nameof(fieldKey));

        return Encoding.UTF8.GetBytes($"harnesshub.key-vault.secret.v1\n{entryId:N}\n{secretVersion}\n{fieldKey}");
    }

    private static KeyVaultSecretException MissingKey() => new(
        BusinessErrorCodes.KeyVaultSecretUnreadable,
        "The Key Vault protection key is unavailable.");

    private static KeyVaultSecretException InvalidKeyFile() => new(
        BusinessErrorCodes.KeyVaultSecretUnreadable,
        "The Key Vault protection key file is missing, invalid or accessible by other users.");

    private static KeyVaultSecretException Unreadable() => new(
        BusinessErrorCodes.KeyVaultSecretUnreadable,
        "The stored Key Vault secret is unreadable with the current protection key.");
}
