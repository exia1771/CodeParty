using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Updates;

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
