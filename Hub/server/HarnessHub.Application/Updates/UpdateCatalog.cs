using System.Text.Json;
using System.Text.RegularExpressions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Updates;

namespace HarnessHub.Application.Updates;

/// <summary>
/// Reads the immutable update manifest and package files from disk. Files are re-read on every
/// request so a release can be dropped into place without restarting the gateway or its workers.
/// </summary>
public sealed partial class UpdateCatalog
{
    public const string ManifestFileName = "latest.json";
    public const string PackagesFolderName = "packages";
    public const string PackagesRoutePrefix = UpdatePackage.RoutePrefix;

    private const int MaximumManifestBytes = 128 * 1024;

    private readonly HarnessHubServerOptions options;

    public UpdateCatalog(HarnessHubServerOptions options)
    {
        this.options = options;
    }

    public string DirectoryPath => options.ResolveUpdatesDirectory();

    public string ManifestPath => Path.Combine(DirectoryPath, ManifestFileName);

    public string PackagesPath => Path.Combine(DirectoryPath, PackagesFolderName);

    /// <summary>Reads and validates the manifest. A missing or malformed file is treated as "not configured".</summary>
    public bool TryReadManifest(out UpdateManifest manifest, out string error, bool portable = false)
    {
        manifest = null!;
        error = string.Empty;
        try
        {
            var manifestPath = portable ? Path.Combine(DirectoryPath, "portable", ManifestFileName) : ManifestPath;
            if (!File.Exists(manifestPath))
            {
                error = "update_manifest_missing";
                return false;
            }

            using var stream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > MaximumManifestBytes)
                throw new InvalidDataException("The update manifest exceeds its size limit.");
            var parsed = JsonSerializer.Deserialize<UpdateManifest>(stream, HarnessJson.Options);
            if (parsed is null)
            {
                error = "update_manifest_empty";
                return false;
            }

            UpdateManifestRules.Validate(parsed, portable);
            if (!TryGetPackageFile(parsed.Package!.FileName!, out var file) || file.Length != parsed.Package.SizeBytes)
            {
                error = "update_package_unavailable";
                return false;
            }
            manifest = parsed;
            return true;
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            error = exception is JsonException ? "update_manifest_invalid_json" : "update_manifest_unavailable";
            return false;
        }
    }

    /// <summary>Resolves a package strictly below <see cref="PackagesPath"/>; traversal is rejected.</summary>
    public bool TryResolvePackage(string fileName, out UpdatePackageFile file)
    {
        file = default;
        if (!TryGetPackageFile(fileName, out var info)) return false;
        file = new UpdatePackageFile(info.FullName, info.Length,
            new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero), ContentType(fileName));
        return true;
    }

    private bool TryGetPackageFile(string fileName, out FileInfo info)
    {
        info = null!;
        if (string.IsNullOrWhiteSpace(fileName) ||
            !string.Equals(fileName, Path.GetFileName(fileName), StringComparison.Ordinal) ||
            fileName.Length > 128 ||
            !SafeFileName().IsMatch(fileName) ||
            !(fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || UpdateManifestRules.IsPortablePackageFileName(fileName)))
        {
            return false;
        }

        try
        {
            var root = Path.GetFullPath(PackagesPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var path = Path.GetFullPath(Path.Combine(root, fileName));
            info = new FileInfo(path);
            return path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && info.Exists && !info.Attributes.HasFlag(FileAttributes.ReparsePoint)
                && info.Length is > 0 and <= UpdatePackage.MaximumSizeBytes;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Content type from the current manifest when the file is the advertised package.</summary>
    private string ContentType(string fileName)
    {
        if (UpdateManifestRules.IsPortablePackageFileName(fileName))
            return "application/zip";

        if (TryReadManifest(out var manifest, out _) &&
            manifest.Package is { } package &&
            string.Equals(package.FileName, fileName, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(package.ContentType))
        {
            return package.ContentType;
        }

        return "application/octet-stream";
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeFileName();
}

public readonly record struct UpdatePackageFile(string Path, long Size, DateTimeOffset LastModified, string ContentType);

public static class UpdateManifestRules
{
    private static readonly Regex VersionPattern = new(
        "^[0-9]+(\\.[0-9]+){1,3}(-[0-9A-Za-z.-]+)?$",
        RegexOptions.CultureInvariant);

    private static readonly Regex ChannelPattern = new(
        "^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$",
        RegexOptions.CultureInvariant);

    private static readonly Regex Sha256Pattern = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

    private static readonly Regex PortablePackagePattern = new(
        @"\AHarnessHub-Portable-(?:0|[1-9][0-9]{0,4})(?:\.(?:0|[1-9][0-9]{0,4})){2}-win-x64\.zip\z",
        RegexOptions.CultureInvariant);

    internal static bool IsPortablePackageFileName(string fileName) => PortablePackagePattern.IsMatch(fileName);

    public static void Validate(UpdateManifest manifest, bool portable = false)
    {
        if (manifest.SchemaVersion != UpdateManifest.CurrentSchemaVersion)
            throw new InvalidDataException("Unsupported update manifest schema version.");
        if (!ContractInfo.IsCompatibleProductName(manifest.Product, StringComparison.Ordinal))
            throw new InvalidDataException("The update manifest product is invalid.");
        if (string.IsNullOrWhiteSpace(manifest.Channel) || !ChannelPattern.IsMatch(manifest.Channel))
            throw new InvalidDataException("The update manifest channel is invalid.");
        if (!IsVersion(manifest.Version))
            throw new InvalidDataException("The update manifest version is invalid.");
        if (manifest.ReleasedAt == default)
            throw new InvalidDataException("The update manifest released_at is required.");
        if (manifest.ReleaseNotes is { Length: > 64 * 1024 })
            throw new InvalidDataException("The update manifest release notes are too long.");
        if (manifest.MinimumSupportedVersion is not null && !IsVersion(manifest.MinimumSupportedVersion))
            throw new InvalidDataException("The update manifest minimum_supported_version is invalid.");

        var package = manifest.Package ?? throw new InvalidDataException("The update manifest package is required.");
        if (string.IsNullOrWhiteSpace(package.FileName) ||
            package.FileName.Length > 128 ||
            !string.Equals(package.FileName, System.IO.Path.GetFileName(package.FileName), StringComparison.Ordinal) ||
            !Regex.IsMatch(package.FileName, "^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant) ||
            (portable ? !IsPortablePackageFileName(package.FileName) : !package.FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("The update package file name is invalid.");
        }
        if (!string.Equals(package.DownloadPath, UpdateCatalog.PackagesRoutePrefix + package.FileName, StringComparison.Ordinal))
            throw new InvalidDataException("The update package download_path must be /updates/packages/{file_name}.");
        if (package.Sha256 is null || !Sha256Pattern.IsMatch(package.Sha256))
            throw new InvalidDataException("The update package sha256 must be 64 lowercase hex characters.");
        if (package.SizeBytes is <= 0 or > UpdatePackage.MaximumSizeBytes)
            throw new InvalidDataException("The update package size_bytes is out of range.");
        if (string.IsNullOrWhiteSpace(package.ContentType) ||
            package.ContentType.Length > 128 ||
            package.ContentType.Any(char.IsControl))
        {
            throw new InvalidDataException("The update package content_type is invalid.");
        }

        var install = package.Install ?? throw new InvalidDataException("The update package install instructions are required.");
        if (portable)
        {
            if (package.FileName != $"HarnessHub-Portable-{manifest.Version}-win-x64.zip" ||
                package.ContentType != "application/zip" || install.Kind != UpdateInstall.PortableKind ||
                install.RequiresElevation || !string.IsNullOrEmpty(install.SilentArguments) || !install.RestartApplication)
                throw new InvalidDataException("The portable update package is invalid.");
            return;
        }

        if (!install.RequiresElevation || !string.Equals(install.Kind, UpdateInstall.InnoSetupKind, StringComparison.Ordinal))
            throw new InvalidDataException("Only inno-setup update packages are supported.");
        // The installer is elevated; never accept arbitrary manifest-supplied arguments.
        if (!string.Equals(install.SilentArguments, UpdateInstall.DefaultSilentArguments, StringComparison.Ordinal))
            throw new InvalidDataException("The update installer silent_arguments must use the product default.");
    }

    private static bool IsVersion(string? value) =>
        value is { Length: <= 64 } && VersionPattern.IsMatch(value);
}
