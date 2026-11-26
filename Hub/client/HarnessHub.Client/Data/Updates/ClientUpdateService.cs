using System.IO;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Updates;
using HarnessHub.Remote;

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
                var notice = $"已更新至 {CurrentVersion.CoreAndPreRelease}。";
                if (serverNeedsRestart) notice += " 本机 HarnessHub 服务未能自动恢复。";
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
                ErrorMessage: $"上次更新尝试完成，但当前运行版本仍为 {CurrentVersion.CoreAndPreRelease}（目标 {pending.TargetVersion}）。如果刚更新了已安装版本，请从桌面或开始菜单启动新版本。",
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
                    ? "已取消管理员授权，未安装更新。已保留安装包，可随时重试。"
                    : pending.ErrorMessage + " 已保留安装包，可随时重试。",
                RetainedPackagePath: File.Exists(pending.PackagePath) ? pending.PackagePath : null,
                TargetVersion: hasTargetVersion ? targetVersion : null);
        }

        if (string.Equals(pending.Status, "failed", StringComparison.OrdinalIgnoreCase))
        {
            UpdateStorage.ClearPendingInstall(ClientDirectory);
            var detail = string.IsNullOrWhiteSpace(pending.ErrorMessage)
                ? (pending.ExitCode is { } code ? $"安装程序返回退出码 {code}" : "安装过程未完成")
                : pending.ErrorMessage;
            return new StartupUpdateRecovery(
                Succeeded: false,
                ShouldOpenUpdateSettings: true,
                NoticeMessage: null,
                ErrorMessage: $"上次安装失败（{detail}）。已保留安装包，可点击重试。",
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
                "还没有配置服务地址，请先在「连接服务」填写服务地址。");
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
                portable ? "当前服务尚未发布绿色版更新包。" : "当前服务未配置应用内更新清单。");
        }

        UpdateManifest? raw;
        try
        {
            raw = JsonSerializer.Deserialize<UpdateManifest>(response.JsonBody ?? string.Empty, ManifestJson);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("服务端返回的更新清单不是合法 JSON。");
        }

        if (!UpdateManifestValidator.TryValidate(raw, endpoint.ServerUrl, out var validated, out var validationError) || validated is null)
        {
            throw new InvalidDataException(validationError ?? "服务端返回的更新清单无效。");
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
                $"当前已是最新版本（{CurrentVersion.CoreAndPreRelease}）。");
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
                ? $"发现新版本 {validated.Version.CoreAndPreRelease}，安装包已就绪并校验通过。"
                : $"发现新版本 {validated.Version.CoreAndPreRelease}。");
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
            throw new InvalidDataException("下载完成的安装包大小与更新清单不一致，已清除，请重新下载。");
        }

        var actualHash = await UpdateStorage.ComputeSha256HexAsync(partPath, cancellationToken);
        if (!string.Equals(actualHash, manifest.Sha256Hex, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(partPath); } catch (IOException) { }
            throw new InvalidDataException("安装包 SHA-256 校验失败，已清除损坏文件，请重新下载。");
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
            throw new InvalidOperationException("当前运行环境不支持直接启动安装程序。");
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
            throw new InvalidDataException("更新包类型与当前客户端不匹配。");
    }

    public static string DescribeFailure(Exception exception) => exception switch
    {
        DesktopTransportException transport => ServerConnection.DescribeTransport(transport),
        DesktopPublicHttpException http => $"更新服务返回 HTTP {(int)http.StatusCode}，请稍后再试。",
        InvalidDataException data => data.Message,
        InvalidOperationException op => op.Message,
        ArgumentException arg => arg.Message,
        IOException io => $"读写本地更新文件失败：{io.Message}",
        UnauthorizedAccessException => "没有写入本地更新目录的权限。",
        _ => "检查或下载更新失败，请稍后重试。"
    };
}
