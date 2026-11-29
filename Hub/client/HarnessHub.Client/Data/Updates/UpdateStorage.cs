using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HarnessHub.Client.Data.Updates;

public enum UpdateSourceMode
{
    GitHubReleases = 0,
    HubServer = 1
}

internal sealed class UpdateSourceModeJsonConverter : JsonConverter<UpdateSourceMode>
{
    public override UpdateSourceMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var value = reader.GetString()?.Trim();
            return value?.ToLowerInvariant() switch
            {
                "hub_server" or "hubserver" or "hub" => UpdateSourceMode.HubServer,
                "github_releases" or "githubreleases" or "github" => UpdateSourceMode.GitHubReleases,
                _ => UpdateSourceMode.GitHubReleases
            };
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number))
        {
            return number == (int)UpdateSourceMode.HubServer
                ? UpdateSourceMode.HubServer
                : UpdateSourceMode.GitHubReleases;
        }

        return UpdateSourceMode.GitHubReleases;
    }

    public override void Write(Utf8JsonWriter writer, UpdateSourceMode value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value == UpdateSourceMode.HubServer ? "hub_server" : "github_releases");
}

public sealed record UpdatePreferences
{
    [JsonPropertyName("auto_check")]
    public bool AutoCheck { get; init; } = true;

    [JsonPropertyName("source")]
    [JsonConverter(typeof(UpdateSourceModeJsonConverter))]
    public UpdateSourceMode Source { get; init; } = UpdateSourceMode.GitHubReleases;
}

public sealed record PendingUpdateInstall
{
    [JsonPropertyName("target_version")]
    public required string TargetVersion { get; init; }

    [JsonPropertyName("previous_version")]
    public required string PreviousVersion { get; init; }

    [JsonPropertyName("package_path")]
    public required string PackagePath { get; init; }

    [JsonPropertyName("expected_sha256")]
    public required string ExpectedSha256 { get; init; }

    [JsonPropertyName("expected_size_bytes")]
    public required long ExpectedSizeBytes { get; init; }

    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("exit_code")]
    public int? ExitCode { get; init; }

    [JsonPropertyName("error_message")]
    public string? ErrorMessage { get; init; }

    [JsonPropertyName("started_at_utc")]
    public DateTimeOffset StartedAtUtc { get; init; }

    [JsonPropertyName("finished_at_utc")]
    public DateTimeOffset? FinishedAtUtc { get; init; }
}

public static class UpdateStorage
{
    private const string PreferencesFileName = "update-preferences.json";
    private const string PendingFileName = "pending-install.json";

    public static string UpdatesDirectory(string clientDirectory) =>
        Path.Combine(clientDirectory, "updates");

    public static string VersionDirectory(string clientDirectory, SemVer version) =>
        Path.Combine(UpdatesDirectory(clientDirectory), SanitizePathSegment(version.CoreAndPreRelease));

    public static string PackagePath(string clientDirectory, ValidatedUpdateManifest manifest) =>
        Path.Combine(VersionDirectory(clientDirectory, manifest.Version), manifest.FileName);

    public static string PartPackagePath(string clientDirectory, ValidatedUpdateManifest manifest) =>
        PackagePath(clientDirectory, manifest) + ".part";

    public static string PendingInstallPath(string clientDirectory) =>
        Path.Combine(UpdatesDirectory(clientDirectory), PendingFileName);

    public static UpdatePreferences LoadPreferences(string clientDirectory, UpdateSourceMode? defaultSource = null)
    {
        var fallbackSource = defaultSource ?? UpdateSourceMode.GitHubReleases;
        try
        {
            var path = Path.Combine(clientDirectory, PreferencesFileName);
            if (!File.Exists(path)) return new UpdatePreferences { Source = fallbackSource };
            return JsonSerializer.Deserialize<UpdatePreferences>(File.ReadAllText(path))
                ?? new UpdatePreferences { Source = fallbackSource };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new UpdatePreferences { Source = fallbackSource };
        }
    }

    public static void SavePreferences(string clientDirectory, UpdatePreferences preferences)
    {
        try
        {
            Directory.CreateDirectory(clientDirectory);
            var path = Path.Combine(clientDirectory, PreferencesFileName);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(preferences), new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Non-fatal preference write failure.
        }
    }

    public static PendingUpdateInstall? LoadPendingInstall(string clientDirectory)
    {
        try
        {
            var path = PendingInstallPath(clientDirectory);
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<PendingUpdateInstall>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static void SavePendingInstall(string clientDirectory, PendingUpdateInstall pending)
    {
        var path = PendingInstallPath(clientDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        var json = JsonSerializer.Serialize(pending, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    public static void ClearPendingInstall(string clientDirectory)
    {
        try
        {
            var path = PendingInstallPath(clientDirectory);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static void CleanupOtherVersionDirectories(string clientDirectory, string? keepVersionFolderName = null)
    {
        try
        {
            var root = UpdatesDirectory(clientDirectory);
            if (!Directory.Exists(root)) return;
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var name = Path.GetFileName(dir);
                if (!string.IsNullOrEmpty(keepVersionFolderName) &&
                    string.Equals(name, keepVersionFolderName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try { Directory.Delete(dir, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static async Task<string> ComputeSha256HexAsync(string filePath, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexStringLower(hash);
    }

    public static async Task<bool> IsPackageVerifiedAsync(string filePath, long expectedSizeBytes, string expectedSha256Hex, CancellationToken cancellationToken)
    {
        if (!File.Exists(filePath)) return false;
        var info = new FileInfo(filePath);
        if (info.Length != expectedSizeBytes) return false;
        var actualHash = await ComputeSha256HexAsync(filePath, cancellationToken);
        return string.Equals(actualHash, expectedSha256Hex, StringComparison.OrdinalIgnoreCase);
    }

    private static string SanitizePathSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
        return new string(chars);
    }
}
