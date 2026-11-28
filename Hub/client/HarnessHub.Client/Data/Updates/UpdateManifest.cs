using HarnessHub.Contracts;
using HarnessHub.Contracts.Updates;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Data.Updates;

public sealed record ValidatedUpdateManifest(
    int SchemaVersion,
    string Product,
    string Channel,
    SemVer Version,
    DateTimeOffset? ReleasedAt,
    string ReleaseNotes,
    SemVer? MinimumSupportedVersion,
    string FileName,
    string DownloadPath,
    string Sha256Hex,
    long SizeBytes,
    string InstallKind,
    IReadOnlyList<string> SilentArguments,
    bool RequiresElevation,
    bool RestartApplication)
{
    public bool IsPortable => InstallKind == UpdateInstall.PortableKind;
}

public static class UpdateManifestValidator
{
    public const int SupportedSchemaVersion = UpdateManifest.CurrentSchemaVersion;
    public const string PackagesPathPrefix = UpdatePackage.RoutePrefix;
    public const long MaxPackageBytes = UpdatePackage.MaximumSizeBytes;

    public static IReadOnlyList<string> DefaultSilentArguments { get; } =
        Array.AsReadOnly(UpdateInstall.DefaultSilentArguments.Split(' '));

    public static bool TryValidate(
        UpdateManifest? manifest,
        string serverBaseUrl,
        out ValidatedUpdateManifest? validated,
        out string? error)
    {
        validated = null;
        error = null;

        if (manifest is null)
        {
            error = Loc.T("Update.0047");
            return false;
        }

        if (manifest.SchemaVersion != SupportedSchemaVersion)
        {
            error = Loc.F("Update.0048", manifest.SchemaVersion);
            return false;
        }

        var product = string.IsNullOrWhiteSpace(manifest.Product) ? ContractInfo.ProductName : manifest.Product.Trim();
        if (!ContractInfo.IsCompatibleProductName(product))
        {
            error = Loc.F("Update.0049", product);
            return false;
        }

        if (!SemVer.TryParse(manifest.Version, out var version))
        {
            error = Loc.T("Update.0050");
            return false;
        }

        SemVer? minSupported = null;
        if (!string.IsNullOrWhiteSpace(manifest.MinimumSupportedVersion))
        {
            if (!SemVer.TryParse(manifest.MinimumSupportedVersion, out var parsedMin))
            {
                error = Loc.T("Update.0051");
                return false;
            }
            minSupported = parsedMin;
        }

        var package = manifest.Package;
        if (package is null)
        {
            error = Loc.T("Update.0052");
            return false;
        }

        if (!TryValidateFileName(package.FileName, out var fileName))
        {
            error = Loc.T("Update.0053");
            return false;
        }

        if (!TryValidateDownloadPath(package.DownloadPath, serverBaseUrl, out var downloadPath)
            || !string.Equals(downloadPath, PackagesPathPrefix + fileName, StringComparison.Ordinal))
        {
            error = Loc.T("Update.0054");
            return false;
        }

        if (!TryNormalizeSha256(package.Sha256, out var sha256))
        {
            error = Loc.T("Update.0055");
            return false;
        }

        if (package.SizeBytes <= 0 || package.SizeBytes > MaxPackageBytes)
        {
            error = Loc.T("Update.0056");
            return false;
        }

        var install = package.Install;
        var portable = install?.Kind == UpdateInstall.PortableKind;
        if (install is null || (!portable && install.Kind != UpdateInstall.InnoSetupKind))
        {
            error = Loc.F("Update.0058", install?.Kind ?? Loc.T("Update.0057"));
            return false;
        }

        IReadOnlyList<string> args = [];
        var validInstall = portable
            ? !install.RequiresElevation && install.RestartApplication && string.IsNullOrEmpty(install.SilentArguments)
                && !version.IsPreRelease && manifest.Version == version.CoreAndPreRelease
                && fileName == $"HarnessHub-Portable-{version.CoreAndPreRelease}-win-x64.zip"
                && package.ContentType == "application/zip"
            : install.RequiresElevation && fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && TryParseSilentArguments(install.SilentArguments, out args);
        if (!validInstall)
        {
            error = Loc.T("Update.0059");
            return false;
        }

        var channel = string.IsNullOrWhiteSpace(manifest.Channel) ? "stable" : manifest.Channel.Trim();
        var notes = manifest.ReleaseNotes?.Trim() ?? string.Empty;

        validated = new ValidatedUpdateManifest(
            manifest.SchemaVersion,
            ContractInfo.ProductName,
            channel,
            version,
            manifest.ReleasedAt == default ? null : manifest.ReleasedAt,
            notes,
            minSupported,
            fileName,
            downloadPath,
            sha256,
            package.SizeBytes,
            install.Kind!,
            args,
            install.RequiresElevation,
            install.RestartApplication);
        return true;
    }

    public static bool TryValidateFileName(string? raw, out string fileName)
    {
        fileName = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.Trim();
        if (trimmed.Length > 128 || !char.IsAsciiLetterOrDigit(trimmed[0]) ||
            trimmed.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-')) ||
            trimmed.Contains("..", StringComparison.Ordinal) ||
            !(trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
              trimmed.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        fileName = trimmed;
        return true;
    }

    public static bool TryValidateDownloadPath(string? raw, string serverBaseUrl, out string downloadPath)
    {
        downloadPath = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.Trim();
        if (!trimmed.StartsWith(PackagesPathPrefix, StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.Contains('\\') ||
            trimmed.Contains('?') ||
            trimmed.Contains('#') ||
            trimmed.Any(char.IsControl))
        {
            return false;
        }

        var tail = trimmed[PackagesPathPrefix.Length..];
        if (string.IsNullOrEmpty(tail) ||
            tail.Split('/').Any(seg => string.IsNullOrEmpty(seg) || seg is "." or ".." || seg.Contains("..", StringComparison.Ordinal)))
        {
            return false;
        }

        if (!Uri.TryCreate(serverBaseUrl, UriKind.Absolute, out var baseUri) ||
            !Uri.TryCreate(baseUri, trimmed, out var resolved) ||
            !string.Equals(resolved.GetLeftPart(UriPartial.Authority), baseUri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        downloadPath = trimmed;
        return true;
    }

    public static bool TryNormalizeSha256(string? raw, out string hexLower)
    {
        hexLower = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.Trim();
        if (trimmed.Length != 64 || !trimmed.All(char.IsAsciiHexDigit)) return false;
        hexLower = trimmed.ToLowerInvariant();
        return true;
    }

    public static bool TryParseSilentArguments(string? raw, out IReadOnlyList<string> arguments)
    {
        var matches = string.Equals(raw, UpdateInstall.DefaultSilentArguments, StringComparison.Ordinal);
        arguments = matches ? DefaultSilentArguments : [];
        return matches;
    }
}
