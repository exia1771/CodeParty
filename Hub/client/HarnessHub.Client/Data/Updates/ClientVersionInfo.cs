using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using HarnessHub.Contracts;
using Microsoft.Win32;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Data.Updates;

public sealed record ClientVersionSnapshot(
    SemVer Version,
    bool IsPackagedBuild,
    string SourceLabel,
    string? InstalledLocation,
    bool IsInstalledBuild = false,
    string? CommitSha = null)
{
    public bool HasUnversionedCommit => Version.Major == 0 && Version.Minor == 0 && Version.Patch == 0 && Version.PreRelease is null;
    public bool UsesPortableUpdates => IsPackagedBuild && !IsInstalledBuild;
}

public static class ClientVersionInfo
{
    private const string BuildInfoFileName = "build-info.json";
    private const string UninstallSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{9ED045E4-1505-49D8-8DFD-416F08AEB3BA}_is1";
    private const string Wow64UninstallSubKey = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\{9ED045E4-1505-49D8-8DFD-416F08AEB3BA}_is1";

    private sealed record BuildInfoDto(
        [property: JsonPropertyName("product")] string? Product,
        [property: JsonPropertyName("version")] string? Version,
        [property: JsonPropertyName("self_contained")] bool? SelfContained,
        [property: JsonPropertyName("commit")] string? Commit);

    public static ClientVersionSnapshot Resolve(string? baseDirectory = null, Assembly? entryAssembly = null) =>
        ResolveCore(baseDirectory, entryAssembly, TryFindInstalledExecutablePath());

    internal static ClientVersionSnapshot ResolveForTest(
        string? baseDirectory,
        Assembly? entryAssembly,
        string? installedLocationOverride) =>
        ResolveCore(baseDirectory, entryAssembly, installedLocationOverride);

    private static ClientVersionSnapshot ResolveCore(
        string? baseDirectory,
        Assembly? entryAssembly,
        string? installedLocation)
    {
        var directory = baseDirectory ?? AppContext.BaseDirectory;
        var assembly = entryAssembly ?? Assembly.GetEntryAssembly() ?? typeof(ClientVersionInfo).Assembly;
        var isInstalledProcess = IsRunningFromInstalledDirectory(directory, installedLocation);

        var buildInfoPath = Path.Combine(directory, BuildInfoFileName);
        if (File.Exists(buildInfoPath))
        {
            try
            {
                var info = JsonSerializer.Deserialize<BuildInfoDto>(File.ReadAllText(buildInfoPath));
                if (info is not null &&
                    (string.IsNullOrWhiteSpace(info.Product) ||
                     ContractInfo.IsCompatibleProductName(info.Product.Trim()) ||
                     string.Equals(info.Product.Trim(), "HarnessHub", StringComparison.OrdinalIgnoreCase)))
                {
                    var commit = NormalizeCommit(info.Commit);
                    if (SemVer.TryParse(info.Version, out var packagedVersion))
                    {
                        var flavor = BuildSourceLabel(isInstalledProcess, info.SelfContained == true);
                        return new ClientVersionSnapshot(packagedVersion, true, flavor, installedLocation, isInstalledProcess, commit ?? NormalizeCommit(packagedVersion.BuildMetadata));
                    }

                    // Recent portable builds may ship commit-only metadata without a SemVer desktop version.
                    var fallbackCommit = commit ?? NormalizeCommit(info.Version);
                    if (!string.IsNullOrWhiteSpace(fallbackCommit))
                    {
                        var unversioned = new SemVer(0, 0, 0, null, fallbackCommit);
                        var label = isInstalledProcess
                            ? Loc.F("Update.0025", ShortCommit(fallbackCommit))
                            : Loc.F("Update.0026", ShortCommit(fallbackCommit));
                        return new ClientVersionSnapshot(unversioned, true, label, installedLocation, isInstalledProcess, fallbackCommit);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Fall back to assembly / contract version.
            }
        }

        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var isSelfContainedPublish = File.Exists(Path.Combine(directory, "HarnessHub.Host.exe"))
            && File.Exists(Path.Combine(directory, "coreclr.dll"));
        if (SemVer.TryParse(informational, out var infoVersion))
        {
            var commit = NormalizeCommit(infoVersion.BuildMetadata);
            var label = BuildSourceLabel(isInstalledProcess, isSelfContainedPublish, File.Exists(Path.Combine(directory, "HarnessHub.Host.exe")));
            return new ClientVersionSnapshot(
                new SemVer(infoVersion.Major, infoVersion.Minor, infoVersion.Patch, infoVersion.PreRelease, infoVersion.BuildMetadata),
                isSelfContainedPublish,
                label,
                installedLocation,
                isInstalledProcess,
                commit);
        }

        var rawCommit = NormalizeCommit(informational);
        if (!string.IsNullOrWhiteSpace(rawCommit))
        {
            var label = isInstalledProcess
                ? Loc.F("Update.0025", ShortCommit(rawCommit))
                : Loc.F("Update.0026", ShortCommit(rawCommit));
            return new ClientVersionSnapshot(new SemVer(0, 0, 0, null, rawCommit), isSelfContainedPublish, label, installedLocation, isInstalledProcess, rawCommit);
        }

        SemVer.TryParse(ContractInfo.ApplicationVersion, out var fallback);
        return new ClientVersionSnapshot(fallback, false, isInstalledProcess ? Loc.T("Update.0027") : Loc.T("Update.0028"), installedLocation, isInstalledProcess, null);
    }

    private static bool IsRunningFromInstalledDirectory(string currentDirectory, string? installedExecutablePath)
    {
        if (string.IsNullOrWhiteSpace(installedExecutablePath)) return false;
        var installedDir = Path.GetDirectoryName(installedExecutablePath);
        if (string.IsNullOrWhiteSpace(installedDir)) return false;
        var normalizedCurrent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentDirectory));
        var normalizedInstalled = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installedDir));
        return string.Equals(normalizedCurrent, normalizedInstalled, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildSourceLabel(bool isInstalledProcess, bool selfContained, bool hasHostExe = true)
    {
        if (isInstalledProcess)
        {
            return selfContained ? Loc.T("Update.0029") : Loc.T("Update.0027");
        }

        if (!hasHostExe)
        {
            return Loc.T("Update.0030");
        }

        return selfContained ? Loc.T("Update.0031") : Loc.T("Update.0032");
    }

    private static string? NormalizeCommit(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        var sha = trimmed.Split('.', '+').FirstOrDefault(part => part.Length >= 7 && part.All(char.IsAsciiHexDigit));
        if (!string.IsNullOrWhiteSpace(sha)) return sha.ToLowerInvariant();
        return trimmed.Length >= 7 && trimmed.All(char.IsAsciiHexDigit) ? trimmed.ToLowerInvariant() : null;
    }

    private static string ShortCommit(string commit) => commit.Length > 7 ? commit[..7] : commit;

    public static string? TryFindInstalledExecutablePath()
    {
        if (!OperatingSystem.IsWindows()) return null;
        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            foreach (var subKey in new[] { UninstallSubKey, Wow64UninstallSubKey })
            {
                try
                {
                    using var key = root.OpenSubKey(subKey, writable: false);
                    var location = key?.GetValue("InstallLocation") as string;
                    if (string.IsNullOrWhiteSpace(location)) location = key?.GetValue("Inno Setup: App Path") as string;
                    if (string.IsNullOrWhiteSpace(location)) continue;
                    var candidate = Path.Combine(location.Trim(), "HarnessHub.Host.exe");
                    if (File.Exists(candidate)) return candidate;
                }
                catch
                {
                    // Registry access is best-effort.
                }
            }
        }

        return null;
    }
}
