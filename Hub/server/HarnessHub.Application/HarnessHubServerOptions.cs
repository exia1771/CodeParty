using HarnessHub.Domain;

namespace HarnessHub.Application;

public sealed class HarnessHubServerOptions
{
    /// <summary>
    /// Root for the local database. Defaults to %LOCALAPPDATA%/HarnessHub on Windows and
    /// the platform local application data directory elsewhere. Never the repository.
    /// </summary>
    public string? AppDataDirectory { get; set; }

    /// <summary>
    /// Directory holding <c>latest.json</c> and <c>packages/</c>. Defaults to the deployed
    /// application's <c>updates</c> folder so a release can be copied next to the service.
    /// </summary>
    public string? UpdatesDirectory { get; set; }

    /// <summary>
    /// Explicit path to this tenant's Decision credential protection key. When omitted,
    /// the key lives beside (not inside) the data directory so database backups do not
    /// contain the key material.
    /// </summary>
    public string? DecisionSecretKeyFile { get; set; }

    /// <summary>
    /// Explicit path to this tenant's Key Vault protection key. Separate from both the tenant
    /// data directory and the Decision key path; never shares key material with Decision API.
    /// </summary>
    public string? KeyVaultSecretKeyFile { get; set; }

    public string DatabaseFileName { get; set; } = "harnesshub.db";

    /// <summary>Stable identity used for desktop administrator commands and idempotency.</summary>
    public string AdminPrincipalId { get; set; } = "local-user";

    public int PageSize { get; set; } = BusinessLimits.DefaultPageSize;

    public int PageSizeEffective => Math.Clamp(PageSize, 1, BusinessLimits.MaxPageSize);

    public int TelemetryStaleSeconds { get; set; } = 30;

    public int TelemetryUnavailableSeconds { get; set; } = 90;

    /// <summary>Maximum events fetched per database read while streaming.</summary>
    public int EventBatchSize { get; set; } = 200;

    /// <summary>Fallback polling interval for event readers, in milliseconds.</summary>
    public int EventPollMilliseconds { get; set; } = 2000;

    public bool TelemetryRateLimitEnabled { get; set; } = true;

    public int TelemetryMaxPerSpanPerSecond { get; set; } = 1;

    public int TelemetryMaxPerConnectorPerSecond { get; set; } = 10;

    public bool EventStreamEnabled { get; set; }

    public bool McpEnabled { get; set; } = true;

    /// <summary>Disabled by default; set true only in synthetic test harnesses to allow loopback HTTP browser origins.</summary>
    public bool AllowLoopbackBrowserOrigins { get; set; }

    /// <summary>MCP protocol revisions supported by the locked SDK; filled by the transport registration.</summary>
    public IReadOnlyList<string> McpProtocolVersions { get; set; } = Array.Empty<string>();

    public IReadOnlyList<string> AllowedHosts { get; set; } = new[] { "127.0.0.1", "localhost", "[::1]" };

    public IReadOnlyList<string> AllowedOrigins { get; set; } = Array.Empty<string>();

    public string ResolveDataDirectory()
    {
        if (!string.IsNullOrWhiteSpace(AppDataDirectory))
        {
            return Path.GetFullPath(AppDataDirectory);
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local))
        {
            local = Path.Combine(Path.GetTempPath(), "HarnessHub");
        }

        return Path.Combine(local, "HarnessHub");
    }

    public string ResolveDatabasePath() => Path.Combine(ResolveDataDirectory(), DatabaseFileName);

    /// <summary>
    /// Resolve the tenant-local Decision credential key path. The default is a sibling
    /// directory of the tenant data directory, never the database directory itself.
    /// An explicit path inside the tenant data directory is rejected so a database or
    /// database-directory backup cannot silently include the key.
    /// </summary>
    public string ResolveDecisionSecretKeyPath() =>
        ResolveSiblingKeyPath(
            DecisionSecretKeyFile,
            "harnesshub-decision-keys",
            "The Decision credential key");

    /// <summary>
    /// Resolve the tenant-local Key Vault protection key path. Strictly separated from both the
    /// tenant data directory and the Decision credential key path/directory.
    /// </summary>
    public string ResolveKeyVaultSecretKeyPath()
    {
        var dataDirectory = RequireDataDirectoryParent();
        var path = ResolveSiblingKeyPath(
            KeyVaultSecretKeyFile,
            "harnesshub-key-vault-keys",
            "The Key Vault protection key");

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var parent = Path.GetDirectoryName(dataDirectory)!;
        var defaultDecisionDirectory = Path.Combine(parent, "harnesshub-decision-keys");
        if (IsInsideDirectory(path, defaultDecisionDirectory))
        {
            throw new InvalidOperationException(
                "The Key Vault protection key must be separate from Decision credential keys.");
        }

        if (!string.IsNullOrWhiteSpace(DecisionSecretKeyFile))
        {
            var decisionPath = Path.GetFullPath(DecisionSecretKeyFile);
            if (string.Equals(path, decisionPath, comparison) ||
                IsInsideDirectory(path, decisionPath) ||
                IsInsideDirectory(decisionPath, path))
            {
                throw new InvalidOperationException(
                    "The Key Vault protection key must not share a file with Decision credentials.");
            }
        }

        return path;
    }

    private string RequireDataDirectoryParent()
    {
        var dataDirectory = Path.GetFullPath(ResolveDataDirectory());
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var root = Path.GetPathRoot(dataDirectory);
        if (root is null || string.Equals(
                dataDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                comparison) ||
            string.IsNullOrEmpty(Path.GetDirectoryName(dataDirectory)))
        {
            throw new InvalidOperationException(
                "Secret protection keys require a tenant data directory with a parent directory.");
        }

        return dataDirectory;
    }

    private string ResolveSiblingKeyPath(string? explicitFile, string defaultFolderName, string label)
    {
        var dataDirectory = RequireDataDirectoryParent();

        if (!string.IsNullOrWhiteSpace(explicitFile))
        {
            var explicitPath = Path.GetFullPath(explicitFile);
            if (IsInsideDirectory(explicitPath, dataDirectory))
            {
                throw new InvalidOperationException(
                    $"{label} must be stored outside the tenant data directory.");
            }

            return explicitPath;
        }

        var parent = Path.GetDirectoryName(dataDirectory)!;
        var name = new DirectoryInfo(dataDirectory).Name;
        if (string.IsNullOrEmpty(name)) name = "harnesshub";
        var path = Path.Combine(parent, defaultFolderName, name + ".key");
        if (IsInsideDirectory(path, dataDirectory))
        {
            throw new InvalidOperationException(
                $"{label} must be stored outside the tenant data directory.");
        }

        return path;
    }

    private static bool IsInsideDirectory(string path, string directory)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var normalizedDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        return string.Equals(normalizedPath, normalizedDirectory, comparison) ||
               normalizedPath.StartsWith(normalizedDirectory + Path.DirectorySeparatorChar, comparison);
    }

    public string ResolveUpdatesDirectory()
    {
        if (!string.IsNullOrWhiteSpace(UpdatesDirectory))
        {
            return Path.GetFullPath(UpdatesDirectory);
        }

        return Path.Combine(AppContext.BaseDirectory, "updates");
    }
}
