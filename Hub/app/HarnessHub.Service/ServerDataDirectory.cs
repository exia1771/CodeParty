using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace HarnessHub.Service;

internal static class ServerDataDirectory
{
    /// <summary>Create private server state on Unix without silently changing existing directory permissions.</summary>
    public static void EnsureExists(string path)
    {
        if (OperatingSystem.IsWindows())
            CreateWindowsDirectory(path);
        else
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [SupportedOSPlatform("windows")]
    private static void CreateWindowsDirectory(string path)
    {
        if (Directory.Exists(path)) return;
        using var identity = WindowsIdentity.GetCurrent();
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[]
        {
            identity.User ?? throw new InvalidOperationException("No server identity."),
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
        })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(security);
    }
}
