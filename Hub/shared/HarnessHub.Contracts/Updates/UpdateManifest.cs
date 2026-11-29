using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Updates;

/// <summary>
/// Pinned official GitHub Releases source and URL builders for Code Party desktop updates.
/// Clients must never accept arbitrary download URLs or repository locations from manifests or servers.
/// </summary>
public static class OfficialUpdateSource
{
    public const string Owner = "exia1771";
    public const string Repository = "CodeParty";
    public const string GitHubHost = "github.com";
    public const string OriginUrl = "https://github.com";
    public const string ReleasesBasePath = "/exia1771/CodeParty/releases";
    public const string ReleasesPageUrl = "https://github.com/exia1771/CodeParty/releases";
    public const string LatestReleasePageUrl = "https://github.com/exia1771/CodeParty/releases/latest";
    public const string InstallerAssetManifestName = "latest.json";
    public const string PortableAssetManifestName = "portable-latest.json";

    public static IReadOnlyList<string> AllowedDownloadHosts { get; } =
    [
        GitHubHost,
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com"
    ];

    public static Uri GetLatestManifestUri(bool portable)
    {
        var assetName = portable ? PortableAssetManifestName : InstallerAssetManifestName;
        return new Uri($"{ReleasesPageUrl}/latest/download/{assetName}", UriKind.Absolute);
    }

    public static Uri GetReleasePageUri(string? coreAndPreReleaseVersion = null)
    {
        if (!TryValidateTagSegment(coreAndPreReleaseVersion, out var cleanVersion))
        {
            return new Uri(LatestReleasePageUrl, UriKind.Absolute);
        }

        var candidate = new Uri($"{ReleasesPageUrl}/tag/v{cleanVersion}", UriKind.Absolute);
        return IsOfficialReleasePageUri(candidate)
            ? candidate
            : new Uri(LatestReleasePageUrl, UriKind.Absolute);
    }

    public static bool TryGetVersionAssetUri(string? coreAndPreReleaseVersion, string? fileName, out Uri assetUri)
    {
        assetUri = null!;
        if (!TryValidateTagSegment(coreAndPreReleaseVersion, out var cleanVersion) ||
            !TryValidateAssetFileName(fileName, out var cleanFileName))
        {
            return false;
        }

        var candidate = new Uri($"{ReleasesPageUrl}/download/v{cleanVersion}/{cleanFileName}", UriKind.Absolute);
        if (!IsAllowedDownloadUri(candidate))
        {
            return false;
        }

        assetUri = candidate;
        return true;
    }

    public static bool IsOfficialReleasePageUri(Uri? uri) =>
        uri is { IsAbsoluteUri: true, IsDefaultPort: true } &&
        string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
        string.IsNullOrEmpty(uri.UserInfo) &&
        string.IsNullOrEmpty(uri.Query) &&
        string.IsNullOrEmpty(uri.Fragment) &&
        string.Equals(uri.Host, GitHubHost, StringComparison.OrdinalIgnoreCase) &&
        IsSafeReleasePath(uri.AbsolutePath);

    public static bool IsAllowedDownloadUri(Uri? uri)
    {
        if (uri is not { IsAbsoluteUri: true, IsDefaultPort: true } ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        var host = uri.Host;
        if (string.Equals(host, GitHubHost, StringComparison.OrdinalIgnoreCase))
        {
            return IsSafeReleasePath(uri.AbsolutePath);
        }

        for (var i = 1; i < AllowedDownloadHosts.Count; i++)
        {
            if (string.Equals(host, AllowedDownloadHosts[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSafeReleasePath(string absolutePath)
    {
        if (string.IsNullOrEmpty(absolutePath) ||
            absolutePath.Contains('\\') ||
            (!string.Equals(absolutePath, ReleasesBasePath, StringComparison.Ordinal) &&
             !absolutePath.StartsWith(ReleasesBasePath + "/", StringComparison.Ordinal)))
        {
            return false;
        }

        foreach (var segment in absolutePath.Split('/'))
        {
            if (segment is "." or ".." || segment.Contains("..", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryValidateTagSegment(string? raw, out string clean)
    {
        clean = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.Trim();
        if (trimmed.Length > 64 || trimmed.Contains("..", StringComparison.Ordinal)) return false;
        foreach (var ch in trimmed)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '-'))
            {
                return false;
            }
        }

        clean = trimmed;
        return true;
    }

    private static bool TryValidateAssetFileName(string? raw, out string clean)
    {
        clean = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.Trim();
        if (trimmed.Length > 128 || !char.IsAsciiLetterOrDigit(trimmed[0]) || trimmed.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var ch in trimmed)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '_' or '-'))
            {
                return false;
            }
        }

        clean = trimmed;
        return true;
    }
}

/// <summary>
/// Public update manifest served by the installer and portable update routes. It is intentionally
/// small and transport-neutral: <see cref="UpdatePackage.DownloadPath"/> is relative to the
/// Hub origin so the same release can be served from localhost, HTTPS tunnels or a proxy.
/// </summary>
public sealed record UpdateManifest
{
    public const int CurrentSchemaVersion = 1;
    public const string InstallerPath = "/updates/latest.json";
    public const string PortablePath = "/updates/portable/latest.json";

    [JsonPropertyName("schema_version")]
    [JsonRequired]
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    [JsonPropertyName("product")]
    public string? Product { get; init; }

    [JsonPropertyName("channel")]
    public string? Channel { get; init; }

    [JsonPropertyName("version")]
    public string? Version { get; init; }

    [JsonPropertyName("released_at")]
    public DateTimeOffset ReleasedAt { get; init; }

    [JsonPropertyName("release_notes")]
    public string? ReleaseNotes { get; init; }

    /// <summary>Oldest recommended desktop version.</summary>
    [JsonPropertyName("minimum_supported_version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MinimumSupportedVersion { get; init; }

    [JsonPropertyName("package")]
    public UpdatePackage? Package { get; init; }
}

public sealed record UpdatePackage
{
    public const long MaximumSizeBytes = 512L * 1024 * 1024;
    public const string RoutePrefix = "/updates/packages/";

    [JsonPropertyName("file_name")]
    public string? FileName { get; init; }

    /// <summary>Always <c>/updates/packages/{file_name}</c>; never an absolute or redirecting URL.</summary>
    [JsonPropertyName("download_path")]
    public string? DownloadPath { get; init; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; init; }

    [JsonPropertyName("size_bytes")]
    public long SizeBytes { get; init; }

    [JsonPropertyName("content_type")]
    public string? ContentType { get; init; }

    [JsonPropertyName("install")]
    public UpdateInstall? Install { get; init; }
}

public sealed record UpdateInstall
{
    public const string InnoSetupKind = "inno-setup";
    public const string PortableKind = "portable-zip";

    /// <summary>
    /// The only silent argument set this product installs with. Clients must use this local
    /// constant, never manifest-supplied arguments; the manifest value is checked for equality.
    /// </summary>
    public const string DefaultSilentArguments =
        "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS";

    /// <summary>The Windows desktop package is either an Inno Setup installer or a portable ZIP.</summary>
    [JsonPropertyName("kind")]
    public string? Kind { get; init; }

    [JsonPropertyName("silent_arguments")]
    public string? SilentArguments { get; init; }

    [JsonPropertyName("requires_elevation")]
    public bool RequiresElevation { get; init; }

    [JsonPropertyName("restart_application")]
    public bool RestartApplication { get; init; }
}
