using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace HarnessHub.Service;

/// <summary>A dedicated desktop administrator credential, separate from Connector tokens.</summary>
internal static class DesktopTokenFile
{
    public static string ReadOrCreate(string path, Func<string>? createToken = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path))
        {
            var token = createToken?.Invoke() ?? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            // Set permissions when creating the empty file, before writing any secret bytes.
            using var stream = OperatingSystem.IsWindows()
                ? CreateWindowsFile(path)
                : new FileStream(path, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                });
            var bytes = Encoding.UTF8.GetBytes(token);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
            return token;
        }

        if (new FileInfo(path).Length > 260)
            throw new InvalidOperationException("The desktop credential file is invalid.");
        ValidatePermissions(path);
        var existing = File.ReadAllText(path).Trim();
        if (existing.Length < 64 || existing.Length > 256 || existing.Any(char.IsWhiteSpace))
            throw new InvalidOperationException("The desktop credential file is invalid; it must contain a random token of at least 64 characters.");
        return existing;
    }

    public static async Task WriteProtectedAsync(string path, string contents)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = OperatingSystem.IsWindows()
                ? CreateWindowsFile(temporary)
                : new FileStream(temporary, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                }))
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(contents));
                await stream.FlushAsync();
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static void ValidatePermissions(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var security = new FileInfo(path).GetAccessControl();
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow ||
                    (rule.FileSystemRights & (FileSystemRights.ReadData | FileSystemRights.WriteData | FileSystemRights.ChangePermissions)) == 0) continue;
                var sid = (SecurityIdentifier)rule.IdentityReference;
                if (sid.IsWellKnown(WellKnownSidType.WorldSid) ||
                    sid.IsWellKnown(WellKnownSidType.AuthenticatedUserSid) ||
                    sid.IsWellKnown(WellKnownSidType.BuiltinUsersSid))
                    throw new InvalidOperationException("The desktop credential file must not be accessible by all users.");
            }
        }
        else if ((File.GetUnixFileMode(path) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
        {
            throw new InvalidOperationException("The desktop credential file must not be readable by other users.");
        }
    }

    [SupportedOSPlatform("windows")]
    private static FileStream CreateWindowsFile(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            identity.User ?? throw new InvalidOperationException("The server account has no SID."),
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
