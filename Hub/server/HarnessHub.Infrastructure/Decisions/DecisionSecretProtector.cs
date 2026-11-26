using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using HarnessHub.Application.Decisions;
using HarnessHub.Contracts.Errors;

namespace HarnessHub.Infrastructure.Decisions;

/// <summary>
/// Authenticated encryption for Decision credentials. The long-term key is a private file
/// outside the tenant database, so a leaked database or database backup does not expose it.
/// This protects data at rest only; it cannot defend against a compromised service process.
/// </summary>
public sealed class DecisionSecretProtector : IDecisionSecretProtector
{
    private const string Prefix = "v1.";
    private const int KeyBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int MaxCiphertextChars = 64 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly object gate = new();
    private readonly string keyFilePath;
    private byte[]? key;

    public DecisionSecretProtector(string keyFilePath)
    {
        if (string.IsNullOrWhiteSpace(keyFilePath))
            throw new ArgumentException("A Decision credential key file path is required.", nameof(keyFilePath));
        this.keyFilePath = Path.GetFullPath(keyFilePath);
    }

    public string Protect(Guid providerId, string fieldKey, string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        var encryptionKey = GetKey(create: true);
        var plain = StrictUtf8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagBytes];
        var associatedData = BuildAssociatedData(providerId, fieldKey);
        try
        {
            using var aes = new AesGcm(encryptionKey, TagBytes);
            aes.Encrypt(nonce, plain, cipher, tag, associatedData);

            var payload = new byte[NonceBytes + TagBytes + cipher.Length];
            nonce.CopyTo(payload, 0);
            tag.CopyTo(payload, NonceBytes);
            cipher.CopyTo(payload, NonceBytes + TagBytes);
            return Prefix + Convert.ToBase64String(payload);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            CryptographicOperations.ZeroMemory(encryptionKey);
            CryptographicOperations.ZeroMemory(associatedData);
        }
    }

    public string Unprotect(Guid providerId, string fieldKey, string ciphertext)
    {
        if (string.IsNullOrEmpty(ciphertext) || ciphertext.Length > MaxCiphertextChars ||
            !ciphertext.StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw Unreadable();
        }

        byte[] payload;
        try
        {
            payload = Convert.FromBase64String(ciphertext[Prefix.Length..]);
        }
        catch (FormatException)
        {
            throw Unreadable();
        }

        if (payload.Length < NonceBytes + TagBytes) throw Unreadable();

        var nonce = payload.AsSpan(0, NonceBytes);
        var tag = payload.AsSpan(NonceBytes, TagBytes);
        var cipher = payload.AsSpan(NonceBytes + TagBytes);
        if (cipher.Length > MaxCiphertextChars) throw Unreadable();

        var encryptionKey = GetKey(create: false);
        var plain = new byte[cipher.Length];
        var associatedData = BuildAssociatedData(providerId, fieldKey);
        try
        {
            using var aes = new AesGcm(encryptionKey, TagBytes);
            aes.Decrypt(nonce, cipher, tag, plain, associatedData);
            return StrictUtf8.GetString(plain);
        }
        catch (CryptographicException)
        {
            throw Unreadable();
        }
        catch (DecoderFallbackException)
        {
            throw Unreadable();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            CryptographicOperations.ZeroMemory(encryptionKey);
            CryptographicOperations.ZeroMemory(associatedData);
        }
    }

    private byte[] GetKey(bool create)
    {
        lock (gate)
        {
            if (key is not null) return key.ToArray();

            if (File.Exists(keyFilePath))
            {
                key = ReadKeyFile();
                return key.ToArray();
            }

            if (!create) throw MissingKey();
            key = CreateKeyFile();
            return key.ToArray();
        }
    }

    private byte[] ReadKeyFile()
    {
        ValidatePermissions(keyFilePath);
        var length = new FileInfo(keyFilePath).Length;
        if (length is < KeyBytes * 2 or > KeyBytes * 2 + 8) throw InvalidKeyFile();

        string text;
        try
        {
            text = File.ReadAllText(keyFilePath).Trim();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw InvalidKeyFile();
        }

        if (text.Length != KeyBytes * 2 || !text.All(char.IsAsciiHexDigit)) throw InvalidKeyFile();

        var bytes = Convert.FromHexString(text);
        if (bytes.Length != KeyBytes)
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw InvalidKeyFile();
        }

        return bytes;
    }

    private byte[] CreateKeyFile()
    {
        EnsurePrivateDirectory();
        var generated = RandomNumberGenerator.GetBytes(KeyBytes);
        var text = Convert.ToHexStringLower(generated);
        var temporary = keyFilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = CreatePrivateFile(temporary))
            {
                var bytes = Encoding.ASCII.GetBytes(text);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            try
            {
                File.Move(temporary, keyFilePath, overwrite: false);
            }
            catch (IOException) when (File.Exists(keyFilePath))
            {
                // Another process created the key first; use its key rather than replacing it.
                CryptographicOperations.ZeroMemory(generated);
                return ReadKeyFile();
            }

            return generated;
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private void EnsurePrivateDirectory()
    {
        var directory = Path.GetDirectoryName(keyFilePath);
        if (string.IsNullOrEmpty(directory)) throw InvalidKeyFile();

        if (OperatingSystem.IsWindows()) CreateWindowsDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private FileStream CreatePrivateFile(string path) =>
        OperatingSystem.IsWindows()
            ? CreateWindowsFile(path)
            : new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });

    private static void ValidatePermissions(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            FileSecurity security;
            try
            {
                security = new FileInfo(path).GetAccessControl();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw InvalidKeyFile();
            }

            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow ||
                    (rule.FileSystemRights & (FileSystemRights.ReadData | FileSystemRights.WriteData | FileSystemRights.ChangePermissions)) == 0)
                {
                    continue;
                }

                var sid = (SecurityIdentifier)rule.IdentityReference;
                if (sid.IsWellKnown(WellKnownSidType.WorldSid) ||
                    sid.IsWellKnown(WellKnownSidType.AuthenticatedUserSid) ||
                    sid.IsWellKnown(WellKnownSidType.BuiltinUsersSid))
                {
                    throw InvalidKeyFile();
                }
            }
        }
        else if ((File.GetUnixFileMode(path) &
                  (UnixFileMode.GroupRead | UnixFileMode.OtherRead | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
        {
            throw InvalidKeyFile();
        }
    }

    [SupportedOSPlatform("windows")]
    private static void CreateWindowsDirectory(string path)
    {
        if (Directory.Exists(path)) return;
        using var identity = WindowsIdentity.GetCurrent();
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[]
                 {
                     identity.User ?? throw InvalidKeyFile(),
                     new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                     new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
                 })
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
        }

        new DirectoryInfo(path).Create(security);
    }

    [SupportedOSPlatform("windows")]
    private static FileStream CreateWindowsFile(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            identity.User ?? throw InvalidKeyFile(),
            FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(
            FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None,
            4096, FileOptions.None, security);
    }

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
