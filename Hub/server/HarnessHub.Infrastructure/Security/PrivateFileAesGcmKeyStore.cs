using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace HarnessHub.Infrastructure.Security;

/// <summary>
/// Authenticated encryption helper backed by a single private 32-byte key file outside the tenant
/// database directory. Callers supply distinct AAD contexts and failure factories so Decision API
/// and Key Vault never share ciphertexts or error surfaces.
/// </summary>
internal sealed class PrivateFileAesGcmKeyStore
{
    private const string Prefix = "v1.";
    private const int KeyBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int MaxCiphertextChars = 64 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly object gate = new();
    private readonly string keyFilePath;
    private readonly Func<Exception> missingKeyError;
    private readonly Func<Exception> invalidKeyFileError;
    private readonly Func<Exception> unreadableError;
    private byte[]? key;

    public PrivateFileAesGcmKeyStore(
        string keyFilePath,
        string missingPathMessage,
        Func<Exception> missingKeyError,
        Func<Exception> invalidKeyFileError,
        Func<Exception> unreadableError)
    {
        if (string.IsNullOrWhiteSpace(keyFilePath))
            throw new ArgumentException(missingPathMessage, nameof(keyFilePath));
        this.keyFilePath = Path.GetFullPath(keyFilePath);
        this.missingKeyError = missingKeyError;
        this.invalidKeyFileError = invalidKeyFileError;
        this.unreadableError = unreadableError;
    }

    public string Protect(byte[] associatedData, string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        var encryptionKey = GetKey(create: true);
        var plain = StrictUtf8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagBytes];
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

    public string Unprotect(byte[] associatedData, string ciphertext)
    {
        if (string.IsNullOrEmpty(ciphertext) || ciphertext.Length > MaxCiphertextChars ||
            !ciphertext.StartsWith(Prefix, StringComparison.Ordinal))
        {
            CryptographicOperations.ZeroMemory(associatedData);
            throw unreadableError();
        }

        byte[] payload;
        try
        {
            payload = Convert.FromBase64String(ciphertext[Prefix.Length..]);
        }
        catch (FormatException)
        {
            CryptographicOperations.ZeroMemory(associatedData);
            throw unreadableError();
        }

        if (payload.Length < NonceBytes + TagBytes)
        {
            CryptographicOperations.ZeroMemory(associatedData);
            throw unreadableError();
        }

        var nonce = payload.AsSpan(0, NonceBytes);
        var tag = payload.AsSpan(NonceBytes, TagBytes);
        var cipher = payload.AsSpan(NonceBytes + TagBytes);
        if (cipher.Length > MaxCiphertextChars)
        {
            CryptographicOperations.ZeroMemory(associatedData);
            throw unreadableError();
        }

        byte[] encryptionKey;
        try
        {
            encryptionKey = GetKey(create: false);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(associatedData);
            throw;
        }

        var plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(encryptionKey, TagBytes);
            aes.Decrypt(nonce, cipher, tag, plain, associatedData);
            return StrictUtf8.GetString(plain);
        }
        catch (CryptographicException)
        {
            throw unreadableError();
        }
        catch (DecoderFallbackException)
        {
            throw unreadableError();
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

            if (!create) throw missingKeyError();
            key = CreateKeyFile();
            return key.ToArray();
        }
    }

    private byte[] ReadKeyFile()
    {
        ValidatePermissions(keyFilePath);
        var length = new FileInfo(keyFilePath).Length;
        if (length is < KeyBytes * 2 or > KeyBytes * 2 + 8) throw invalidKeyFileError();

        string text;
        try
        {
            text = File.ReadAllText(keyFilePath).Trim();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw invalidKeyFileError();
        }

        if (text.Length != KeyBytes * 2 || !text.All(char.IsAsciiHexDigit)) throw invalidKeyFileError();

        var bytes = Convert.FromHexString(text);
        if (bytes.Length != KeyBytes)
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw invalidKeyFileError();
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
        if (string.IsNullOrEmpty(directory)) throw invalidKeyFileError();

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

    private void ValidatePermissions(string path)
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
                throw invalidKeyFileError();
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
                    throw invalidKeyFileError();
                }
            }
        }
        else if ((File.GetUnixFileMode(path) &
                  (UnixFileMode.GroupRead | UnixFileMode.OtherRead | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
        {
            throw invalidKeyFileError();
        }
    }

    [SupportedOSPlatform("windows")]
    private void CreateWindowsDirectory(string path)
    {
        if (Directory.Exists(path)) return;
        using var identity = WindowsIdentity.GetCurrent();
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[]
                 {
                     identity.User ?? throw invalidKeyFileError(),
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
    private FileStream CreateWindowsFile(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            identity.User ?? throw invalidKeyFileError(),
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
}
