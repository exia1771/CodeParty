using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using HarnessHub.Contracts;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Data.Updates;

internal sealed record PortableUpdateFile(
    [property: JsonPropertyName("relative_path")] string RelativePath,
    [property: JsonPropertyName("size_bytes")] long SizeBytes,
    [property: JsonPropertyName("sha256")] string Sha256);

/// <summary>Prepares verified replacement files on the installation volume while the desktop is still running.</summary>
internal sealed record PortableUpdateStage(string DirectoryPath, IReadOnlyList<PortableUpdateFile> Files)
{
    internal const string ExecutableName = "HarnessHub.Host.exe";
    private const string TransactionPrefix = ".harnesshub-update-";
    private const string BuildInfoFile = "build-info.json";
    private const int MaxEntries = 2048;
    private const int MaxBuildInfoBytes = 128 * 1024;
    private static readonly Regex LocaleName = new(@"\A[a-z]{2,3}(?:-[a-z0-9]{2,8})*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> RequiredFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ExecutableName, "HarnessHub.Host.dll", "HarnessHub.Host.deps.json",
        "HarnessHub.Host.runtimeconfig.json", "HarnessHub.Client.dll", "coreclr.dll", BuildInfoFile
    };

    internal static async Task<PortableUpdateStage> PrepareAsync(
        string executablePath, string packagePath, ValidatedUpdateManifest manifest, CancellationToken cancellationToken)
    {
        executablePath = Path.GetFullPath(executablePath);
        if (!Path.GetFileName(executablePath).Equals(ExecutableName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(Loc.T("Update.0033"));

        var installDirectory = Path.GetDirectoryName(executablePath)!;
        for (var path = installDirectory; path is not null; path = Path.GetDirectoryName(path))
            CheckPath(path, isDirectory: true, required: true);
        CheckPath(executablePath, isDirectory: false, required: true);

        // Verify and unpack through the same handle so the verified archive cannot be swapped between those steps.
        await using var package = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (package.Length != manifest.SizeBytes || !string.Equals(
            Convert.ToHexStringLower(await SHA256.HashDataAsync(package, cancellationToken)),
            manifest.Sha256Hex, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(Loc.T("Update.0034"));
        package.Position = 0;

        var transactionDirectory = Path.Combine(installDirectory, TransactionPrefix + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(transactionDirectory);
            var newDirectory = Path.Combine(transactionDirectory, "new");
            Directory.CreateDirectory(newDirectory);
            Directory.CreateDirectory(Path.Combine(transactionDirectory, "backup"));

            using var archive = new ZipArchive(package, ZipArchiveMode.Read);
            var entries = ReadEntries(archive);
            var checkedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files = new List<PortableUpdateFile>(entries.Count);
            foreach (var (entry, relativePath) in entries.OrderBy(item =>
                item.RelativePath.Equals(ExecutableName, StringComparison.OrdinalIgnoreCase)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destination = Path.Combine(installDirectory, relativePath);
                var parent = Path.GetDirectoryName(destination)!;
                if (checkedDirectories.Add(parent) && CheckPath(parent, isDirectory: true))
                {
                    // Existing locale directories can have different permissions from the install root.
                    using var probe = new FileStream(Path.Combine(parent, TransactionPrefix + Guid.NewGuid().ToString("N")),
                        FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
                }
                CheckPath(destination, isDirectory: false);

                var stagedPath = Path.Combine(newDirectory, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(stagedPath)!);
                files.Add(await CopyEntryAsync(entry, relativePath, stagedPath, cancellationToken));
            }
            CheckBuildInfo(Path.Combine(newDirectory, BuildInfoFile), manifest);
            return new PortableUpdateStage(transactionDirectory, files);
        }
        catch (UnauthorizedAccessException exception)
        {
            Discard(transactionDirectory);
            throw new InvalidOperationException(Loc.T("Update.0035"), exception);
        }
        catch
        {
            Discard(transactionDirectory);
            throw;
        }
    }

    internal static void Discard(string directory)
    {
        try
        {
            if (TryGetAttributes(directory) is { } attributes && !attributes.HasFlag(FileAttributes.ReparsePoint))
                Directory.Delete(directory, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static List<(ZipArchiveEntry Entry, string RelativePath)> ReadEntries(ZipArchive archive)
    {
        if (archive.Entries.Count > MaxEntries)
            throw new InvalidDataException(Loc.T("Update.0036"));
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<(ZipArchiveEntry Entry, string RelativePath)>();
        long totalBytes = 0;
        foreach (var entry in archive.Entries)
        {
            var isDirectory = entry.FullName.EndsWith('/');
            var path = isDirectory ? entry.FullName[..^1] : entry.FullName;
            var parts = path.Split('/');
            if (path.Length > 180 || parts.Length > 2 || parts.Any(part => !IsSafePathPart(part)) ||
                !names.Add(path) || !IsOrdinaryEntry(entry, isDirectory))
                throw new InvalidDataException(Loc.T("Update.0037"));

            if (isDirectory)
            {
                if (parts.Length != 1 || !IsLocale(parts[0]) || entry.Length != 0)
                    throw new InvalidDataException(Loc.T("Update.0038"));
                continue;
            }

            if (!IsProductFile(parts))
                throw new InvalidDataException(Loc.T("Update.0039"));
            if (entry.Length < 0 || entry.Length > UpdateManifestValidator.MaxPackageBytes ||
                (totalBytes += entry.Length) > 4 * UpdateManifestValidator.MaxPackageBytes ||
                path.Equals(BuildInfoFile, StringComparison.OrdinalIgnoreCase) && entry.Length > MaxBuildInfoBytes)
                throw new InvalidDataException(Loc.T("Update.0040"));
            entries.Add((entry, path));
            files.Add(path);
        }
        if (!RequiredFiles.IsSubsetOf(files))
            throw new InvalidDataException(Loc.T("Update.0041"));
        return entries;
    }

    private static bool IsSafePathPart(string part)
    {
        if (part.Length is 0 or > 128 || !char.IsAsciiLetterOrDigit(part[0]) || part.EndsWith('.') ||
            part.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '.')))
            return false;

        var stem = part.Split('.')[0].ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL") &&
            !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsAsciiDigit(stem[3]));
    }

    private static bool IsOrdinaryEntry(ZipArchiveEntry entry, bool isDirectory)
    {
        var windows = (FileAttributes)(entry.ExternalAttributes & 0xffff);
        var unix = (entry.ExternalAttributes >> 16) & 0xf000;
        return (windows & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 &&
            (unix == 0 || unix == (isDirectory ? 0x4000 : 0x8000)) &&
            (isDirectory || !windows.HasFlag(FileAttributes.Directory));
    }

    private static bool IsLocale(string part) => LocaleName.IsMatch(part);

    private static bool IsProductFile(string[] parts)
    {
        if (parts.Length == 2)
            return IsLocale(parts[0]) && parts[1].EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase);
        var name = parts[0];
        return RequiredFiles.Contains(name) || name.Equals("ThirdPartyNotices.txt", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
            !name.StartsWith("HarnessHub.Service", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<PortableUpdateFile> CopyEntryAsync(
        ZipArchiveEntry entry, string relativePath, string stagedPath, CancellationToken cancellationToken)
    {
        using var source = entry.Open();
        await using var target = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        long copied = 0;
        try
        {
            int count;
            while ((count = await source.ReadAsync(buffer.AsMemory(), cancellationToken)) != 0)
            {
                copied += count;
                if (copied > entry.Length) throw new InvalidDataException(Loc.T("Update.0042"));
                sha256.AppendData(buffer, 0, count);
                await target.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        if (copied != entry.Length) throw new InvalidDataException(Loc.T("Update.0042"));
        return new PortableUpdateFile(relativePath, copied, Convert.ToHexStringLower(sha256.GetHashAndReset()));
    }

    private static void CheckBuildInfo(string path, ValidatedUpdateManifest manifest)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var info = document.RootElement;
        if (info.ValueKind != JsonValueKind.Object ||
            !info.TryGetProperty("product", out var product) || product.ValueKind != JsonValueKind.String ||
            !ContractInfo.IsCompatibleProductName(product.GetString(), StringComparison.Ordinal) ||
            !MetadataIs(info, "version", manifest.Version.CoreAndPreRelease) ||
            !MetadataIs(info, "update_mode", "portable") || !MetadataIs(info, "runtime", "win-x64") ||
            !info.TryGetProperty("self_contained", out var selfContained) || selfContained.ValueKind != JsonValueKind.True)
            throw new InvalidDataException(Loc.T("Update.0043"));
    }

    private static bool MetadataIs(JsonElement info, string key, string expected) =>
        info.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
        string.Equals(value.GetString(), expected, StringComparison.Ordinal);

    private static FileAttributes? TryGetAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static bool CheckPath(string path, bool isDirectory, bool required = false)
    {
        if (TryGetAttributes(path) is not { } attributes)
        {
            if (required) throw new InvalidOperationException(Loc.T("Update.0044"));
            return false;
        }
        if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) != isDirectory)
            throw new InvalidOperationException(Loc.T("Update.0045"));
        if (!isDirectory && attributes.HasFlag(FileAttributes.ReadOnly))
            throw new InvalidOperationException(Loc.T("Update.0046"));
        return true;
    }
}
