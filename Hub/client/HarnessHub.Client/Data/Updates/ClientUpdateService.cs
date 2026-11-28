using System.IO;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Updates;
using HarnessHub.Remote;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Data.Updates;

public enum UpdateCheckKind
{
    NotConfigured,
    UnsupportedByServer,
    UpToDate,
    Available
}

public sealed record UpdateCheckOutcome(
    UpdateCheckKind Kind,
    ValidatedUpdateManifest? Manifest,
    bool IsBelowMinimumSupported,
    bool IsAlreadyDownloaded,
    bool HasPartialDownload,
    string? VerifiedPackagePath,
    string Message);

public sealed record StartupUpdateRecovery(
    bool Succeeded,
    bool ShouldOpenUpdateSettings,
    string? NoticeMessage,
    string? ErrorMessage,
    string? RetainedPackagePath,
    SemVer? TargetVersion);

public sealed class ClientUpdateService
{
    private static readonly JsonSerializerOptions ManifestJson = new(HarnessJson.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip
    };
    public const string ManifestRelativePath = UpdateManifest.InstallerPath;

    private readonly IUpdateHttpTransport transport;
    private readonly IUpdateInstallerLauncher? installerLauncher;

    public ClientUpdateService(
        string clientDirectory,
        ClientVersionSnapshot? currentVersion = null,
        IUpdateHttpTransport? transport = null,
        IUpdateInstallerLauncher? installerLauncher = null)
    {
        ClientDirectory = clientDirectory;
        VersionSnapshot = currentVersion ?? ClientVersionInfo.Resolve();
        this.transport = transport ?? new RemoteUpdateHttpTransport();
        this.installerLauncher = installerLauncher;
    }

    public string ClientDirectory { get; }
    public ClientVersionSnapshot VersionSnapshot { get; }
    public SemVer CurrentVersion => VersionSnapshot.Version;

    public UpdatePreferences LoadPreferences() => UpdateStorage.LoadPreferences(ClientDirectory);

    public void SavePreferences(UpdatePreferences preferences) => UpdateStorage.SavePreferences(ClientDirectory, preferences);

    public StartupUpdateRecovery? ConsumeStartupRecovery()
    {
        var pending = UpdateStorage.LoadPendingInstall(ClientDirectory);
        if (pending is null) return null;

        var hasTargetVersion = SemVer.TryParse(pending.TargetVersion, out var targetVersion);
        if (string.Equals(pending.Status, "succeeded", StringComparison.OrdinalIgnoreCase))
        {
            UpdateStorage.ClearPendingInstall(ClientDirectory);
            if (hasTargetVersion && CurrentVersion >= targetVersion)
            {
                UpdateStorage.CleanupOtherVersionDirectories(ClientDirectory);
                var restartMarker = Path.Combine(AppContext.BaseDirectory, "service-restart-failed.txt");
                var serverNeedsRestart = File.GetLastWriteTimeUtc(restartMarker) >= pending.StartedAtUtc.UtcDateTime;
                var notice = Loc.F("Update.0001", CurrentVersion.CoreAndPreRelease);
                if (serverNeedsRestart) notice += Loc.T("Update.0002");
                return new StartupUpdateRecovery(
                    Succeeded: true,
                    ShouldOpenUpdateSettings: serverNeedsRestart,
                    NoticeMessage: notice,
                    ErrorMessage: null,
                    RetainedPackagePath: null,
                    TargetVersion: targetVersion);
            }

            return new StartupUpdateRecovery(
                Succeeded: false,
                ShouldOpenUpdateSettings: true,
                NoticeMessage: null,
                ErrorMessage: Loc.F("Update.0003", CurrentVersion.CoreAndPreRelease, pending.TargetVersion),
                RetainedPackagePath: File.Exists(pending.PackagePath) ? pending.PackagePath : null,
                TargetVersion: hasTargetVersion ? targetVersion : null);
        }

        if (string.Equals(pending.Status, "cancelled", StringComparison.OrdinalIgnoreCase))
        {
            UpdateStorage.ClearPendingInstall(ClientDirectory);
            return new StartupUpdateRecovery(
                Succeeded: false,
                ShouldOpenUpdateSettings: true,
                NoticeMessage: null,
                ErrorMessage: string.IsNullOrWhiteSpace(pending.ErrorMessage)
                    ? Loc.T("Update.0004")
                    : pending.ErrorMessage + Loc.T("Update.0005"),
                RetainedPackagePath: File.Exists(pending.PackagePath) ? pending.PackagePath : null,
                TargetVersion: hasTargetVersion ? targetVersion : null);
        }

        if (string.Equals(pending.Status, "failed", StringComparison.OrdinalIgnoreCase))
        {
            UpdateStorage.ClearPendingInstall(ClientDirectory);
            var detail = string.IsNullOrWhiteSpace(pending.ErrorMessage)
                ? (pending.ExitCode is { } code ? Loc.F("Update.0006", code) : Loc.T("Update.0007"))
                : pending.ErrorMessage;
            return new StartupUpdateRecovery(
                Succeeded: false,
                ShouldOpenUpdateSettings: true,
                NoticeMessage: null,
                ErrorMessage: Loc.F("Update.0008", detail),
                RetainedPackagePath: File.Exists(pending.PackagePath) ? pending.PackagePath : null,
                TargetVersion: hasTargetVersion ? targetVersion : null);
        }

        // Leftover "pending" from an interrupted launch: clear stale marker so it won't loop.
        if (DateTimeOffset.UtcNow - pending.StartedAtUtc > TimeSpan.FromMinutes(10))
        {
            UpdateStorage.ClearPendingInstall(ClientDirectory);
        }

        return null;
    }

    public async Task<UpdateCheckOutcome> CheckAsync(
        ServerEndpoint? endpoint,
        CancellationToken cancellationToken = default)
    {
        if (endpoint is null || string.IsNullOrWhiteSpace(endpoint.ServerUrl))
        {
            return new UpdateCheckOutcome(
                UpdateCheckKind.NotConfigured,
                null,
                false,
                false,
                false,
                null,
                Loc.T("Update.0009"));
        }

        if (endpoint.HasProxyProblem)
        {
            throw new InvalidOperationException(ServerConnectionStore.ProxyProblemText);
        }

        var portable = VersionSnapshot.UsesPortableUpdates;
        var response = await transport.FetchManifestAsync(endpoint,
            portable ? UpdateManifest.PortablePath : ManifestRelativePath, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new UpdateCheckOutcome(
                UpdateCheckKind.UnsupportedByServer,
                null,
                false,
                false,
                false,
                null,
                portable ? Loc.T("Update.0010") : Loc.T("Update.0011"));
        }

        UpdateManifest? raw;
        try
        {
            raw = JsonSerializer.Deserialize<UpdateManifest>(response.JsonBody ?? string.Empty, ManifestJson);
        }
        catch (JsonException)
        {
            throw new InvalidDataException(Loc.T("Update.0012"));
        }

        if (!UpdateManifestValidator.TryValidate(raw, endpoint.ServerUrl, out var validated, out var validationError) || validated is null)
        {
            throw new InvalidDataException(validationError ?? Loc.T("Update.0013"));
        }
        RequireMatchingPackage(validated);

        var belowMin = validated.MinimumSupportedVersion is { } minVersion && CurrentVersion < minVersion;
        if (validated.Version <= CurrentVersion)
        {
            return new UpdateCheckOutcome(
                UpdateCheckKind.UpToDate,
                validated,
                belowMin,
                false,
                false,
                null,
                Loc.F("Update.0014", CurrentVersion.CoreAndPreRelease));
        }

        var finalPath = UpdateStorage.PackagePath(ClientDirectory, validated);
        var partPath = UpdateStorage.PartPackagePath(ClientDirectory, validated);
        var verified = await UpdateStorage.IsPackageVerifiedAsync(finalPath, validated.SizeBytes, validated.Sha256Hex, cancellationToken);
        var hasPartial = !verified && File.Exists(partPath);

        return new UpdateCheckOutcome(
            UpdateCheckKind.Available,
            validated,
            belowMin,
            verified,
            hasPartial,
            verified ? finalPath : null,
            verified
                ? Loc.F("Update.0015", validated.Version.CoreAndPreRelease)
                : Loc.F("Update.0016", validated.Version.CoreAndPreRelease));
    }

    public async Task<string> DownloadAsync(
        ServerEndpoint endpoint,
        ValidatedUpdateManifest manifest,
        IProgress<DesktopDownloadProgress>? progress,
        bool forceRedownload,
        CancellationToken cancellationToken)
    {
        RequireMatchingPackage(manifest);
        if (endpoint.HasProxyProblem)
        {
            throw new InvalidOperationException(ServerConnectionStore.ProxyProblemText);
        }

        var finalPath = UpdateStorage.PackagePath(ClientDirectory, manifest);
        var partPath = UpdateStorage.PartPackagePath(ClientDirectory, manifest);

        if (forceRedownload)
        {
            try { if (File.Exists(finalPath)) File.Delete(finalPath); } catch (IOException) { }
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch (IOException) { }
        }
        else if (await UpdateStorage.IsPackageVerifiedAsync(finalPath, manifest.SizeBytes, manifest.Sha256Hex, cancellationToken))
        {
            progress?.Report(new DesktopDownloadProgress(manifest.SizeBytes, manifest.SizeBytes));
            return finalPath;
        }

        await transport.DownloadPackageAsync(endpoint, manifest.DownloadPath, partPath, manifest.SizeBytes, progress, cancellationToken);

        if (!File.Exists(partPath) || new FileInfo(partPath).Length != manifest.SizeBytes)
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch (IOException) { }
            throw new InvalidDataException(Loc.T("Update.0017"));
        }

        var actualHash = await UpdateStorage.ComputeSha256HexAsync(partPath, cancellationToken);
        if (!string.Equals(actualHash, manifest.Sha256Hex, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(partPath); } catch (IOException) { }
            throw new InvalidDataException(Loc.T("Update.0018"));
        }

        File.Move(partPath, finalPath, overwrite: true);
        UpdateStorage.CleanupOtherVersionDirectories(ClientDirectory, Path.GetFileName(UpdateStorage.VersionDirectory(ClientDirectory, manifest.Version)));
        return finalPath;
    }

    public async Task InstallAsync(
        ValidatedUpdateManifest manifest,
        string verifiedPackagePath,
        Action requestAppExit,
        CancellationToken cancellationToken)
    {
        RequireMatchingPackage(manifest);
        if (installerLauncher is null)
        {
            throw new InvalidOperationException(Loc.T("Update.0019"));
        }

        await installerLauncher.LaunchAndExitAsync(
            manifest,
            verifiedPackagePath,
            ClientDirectory,
            CurrentVersion,
            requestAppExit,
            cancellationToken);
    }

    private void RequireMatchingPackage(ValidatedUpdateManifest manifest)
    {
        if (manifest.IsPortable != VersionSnapshot.UsesPortableUpdates)
            throw new InvalidDataException(Loc.T("Update.0020"));
    }

    public static string DescribeFailure(Exception exception) => exception switch
    {
        DesktopTransportException transport => ServerConnection.DescribeTransport(transport),
        DesktopPublicHttpException http => Loc.F("Update.0021", (int)http.StatusCode),
        InvalidDataException data => data.Message,
        InvalidOperationException op => op.Message,
        ArgumentException arg => arg.Message,
        IOException io => Loc.F("Update.0022", io.Message),
        UnauthorizedAccessException => Loc.T("Update.0023"),
        _ => Loc.T("Update.0024")
    };
}
