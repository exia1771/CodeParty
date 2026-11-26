using System.IO;

namespace HarnessHub.Client.Data.Connection;

/// <summary>
/// Where the desktop client keeps its own local files: the server connection, layout, window placement
/// and the avatar / attachment caches. It is never the service's data directory — the service may run as
/// another account or on another machine — so nothing here depends on HARNESSHUB_DATA_DIR.
/// HARNESSHUB_CLIENT_DIR isolates a trial or check run; unset uses %LOCALAPPDATA%\HarnessHub\Client.
/// </summary>
public static class ClientDataPaths
{
    public const string DirectoryVariable = "HARNESSHUB_CLIENT_DIR";

    /// <summary>Local preference files the single-process app kept in %LOCALAPPDATA%\HarnessHub; copied once.</summary>
    private static readonly string[] LegacyPreferenceFiles =
    [
        ShellLayoutStore.FileName,
        "window-placement.json",
        "window-preferences.json"
    ];

    public static string ResolveDirectory()
    {
        var configured = Environment.GetEnvironmentVariable(DirectoryVariable);
        return !string.IsNullOrWhiteSpace(configured)
            ? configured
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "HarnessHub",
                "Client");
    }

    public static string AvatarCache(string clientDirectory) => Path.Combine(clientDirectory, "cache", "avatars");

    public static string AttachmentCache(string clientDirectory) => Path.Combine(clientDirectory, "cache", "attachments");

    /// <summary>
    /// Creates the client directory and, the first time only, copies the layout / window preferences the
    /// previous single-process version saved under %LOCALAPPDATA%\HarnessHub. Only for the default location:
    /// an isolated HARNESSHUB_CLIENT_DIR starts clean. Failures are ignored; defaults are used instead.
    /// </summary>
    public static string Prepare()
    {
        var directory = ResolveDirectory();
        try
        {
            Directory.CreateDirectory(directory);
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DirectoryVariable)))
            {
                var legacy = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "HarnessHub");
                foreach (var name in LegacyPreferenceFiles)
                {
                    var target = Path.Combine(directory, name);
                    var source = Path.Combine(legacy, name);
                    if (!File.Exists(target) && File.Exists(source))
                    {
                        File.Copy(source, target, overwrite: false);
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Preferences are optional; the app still starts with defaults.
        }

        return directory;
    }
}
