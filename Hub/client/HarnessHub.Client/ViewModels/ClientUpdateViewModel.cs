using System.Globalization;
using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.Data.Updates;
using HarnessHub.Client.Mvvm;
using HarnessHub.Remote;

namespace HarnessHub.Client.ViewModels;

public enum UpdateUiState
{
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    ReadyToInstall,
    Installing,
    UnsupportedByServer,
    NotConfigured,
    Error
}

/// <summary>
/// 全部设置 → 应用更新: checks <c>/updates/latest.json</c>, streams and SHA-256 verifies the installer
/// under the client directory, and coordinates exit + elevated install + restart.
/// </summary>
public sealed class ClientUpdateViewModel : ObservableObject
{
    private readonly ClientUpdateService service;
    private readonly Func<ServerEndpoint?> endpointProvider;
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private Action? exitApplication;

    private UpdateUiState state = UpdateUiState.Idle;
    private bool autoCheckEnabled;
    private ValidatedUpdateManifest? manifest;
    private bool isBelowMinimumSupported;
    private bool hasPartialDownload;
    private string? verifiedPackagePath;
    private string statusText = "点击“检查更新”查看是否有可用的新版本。";
    private string? lastCheckedText;
    private string? errorText;
    private string? outcomeNoticeText;
    private double downloadProgress;
    private string? downloadProgressText;
    private long lastReportedBytes = -1;
    private long checkGeneration;
    private string? lastAutoCheckedServerUrl;
    private CancellationTokenSource? checkCancellation;
    private CancellationTokenSource? downloadCancellation;

    public ClientUpdateViewModel(
        ClientUpdateService service,
        Func<ServerEndpoint?> endpointProvider,
        Action? exitApplication = null)
    {
        this.service = service;
        this.endpointProvider = endpointProvider;
        this.exitApplication = exitApplication;

        autoCheckEnabled = service.LoadPreferences().AutoCheck;
        checkCommand = new UpdateCommand(() => _ = CheckAsync(), () => CanCheck);
        downloadCommand = new UpdateCommand(() => _ = DownloadAsync(forceRedownload: false), () => CanDownload);
        redownloadCommand = new UpdateCommand(() => _ = DownloadAsync(forceRedownload: true), () => CanRedownload);
        cancelDownloadCommand = new UpdateCommand(CancelDownload, () => IsDownloading);
        installCommand = new UpdateCommand(() => _ = InstallAsync(), () => CanInstall);
        dismissErrorCommand = new UpdateCommand(() => ErrorText = null, () => HasError);
        dismissOutcomeCommand = new UpdateCommand(() => OutcomeNoticeText = null, () => HasOutcomeNotice);

        ApplyStartupRecovery();
    }

    private readonly UpdateCommand checkCommand;
    private readonly UpdateCommand downloadCommand;
    private readonly UpdateCommand redownloadCommand;
    private readonly UpdateCommand cancelDownloadCommand;
    private readonly UpdateCommand installCommand;
    private readonly UpdateCommand dismissErrorCommand;
    private readonly UpdateCommand dismissOutcomeCommand;

    public string CurrentVersionText => service.VersionSnapshot.HasUnversionedCommit
        ? $"未标定版本（提交 {(service.VersionSnapshot.CommitSha is { Length: > 7 } sha ? sha[..7] : service.VersionSnapshot.CommitSha ?? "unknown")}）"
        : service.CurrentVersion.CoreAndPreRelease;

    public string InstallSourceText => service.VersionSnapshot.SourceLabel;
    public bool IsPortableBuild => !service.VersionSnapshot.IsInstalledBuild;
    public string PortableMigrationNotice => service.VersionSnapshot.UsesPortableUpdates
        ? "绿色版在当前目录内更新。当前用户拥有目录写入权限时，更新无需管理员授权。"
        : IsPortableBuild
        ? "当前正从便携版/未安装目录运行。首次安装更新将会安装到本机桌面应用目录并转为安装版，完成后自动启动安装目录中的新版本（不再重启旧目录文件），以后升级均原地完成。"
        : string.Empty;
    public string InstallActionText => service.VersionSnapshot.UsesPortableUpdates ? "更新并重启"
        : IsPortableBuild ? "安装并转为安装版" : "立即安装并重启";
    public string InstallHintText => service.VersionSnapshot.UsesPortableUpdates
        ? "更新包已校验。程序将退出，在当前目录完成更新后自动重启。"
        : IsPortableBuild
        ? "已校验 SHA-256 摘要。当前为便携版：安装时将请求管理员权限（UAC）并退出旧目录程序，安装为桌面版后从安装目录启动新版本。"
        : "已校验 SHA-256 摘要。安装将请求管理员权限（UAC）并退出当前客户端，安装完成后自动重新打开。";

    public string ServerTargetText
    {
        get
        {
            var url = endpointProvider()?.ServerUrl;
            return string.IsNullOrWhiteSpace(url) ? "尚未配置服务地址" : $"更新源：{url}";
        }
    }

    public bool AutoCheckEnabled
    {
        get => autoCheckEnabled;
        set
        {
            if (SetProperty(ref autoCheckEnabled, value))
            {
                service.SavePreferences(new UpdatePreferences { AutoCheck = value });
            }
        }
    }

    public UpdateUiState State
    {
        get => state;
        private set
        {
            if (SetProperty(ref state, value))
            {
                RaiseComputedState();
            }
        }
    }

    public ValidatedUpdateManifest? Manifest
    {
        get => manifest;
        private set
        {
            if (SetProperty(ref manifest, value))
            {
                RaiseManifestProperties();
            }
        }
    }

    public bool IsBelowMinimumSupported
    {
        get => isBelowMinimumSupported;
        private set
        {
            if (SetProperty(ref isBelowMinimumSupported, value))
            {
                OnPropertyChanged(nameof(MinimumSupportedWarningText));
                OnPropertyChanged(nameof(ShowMinimumSupportedBanner));
            }
        }
    }

    public bool ShowMinimumSupportedBanner => IsBelowMinimumSupported && Manifest is not null;

    public string? MinimumSupportedWarningText => Manifest?.MinimumSupportedVersion is { } min
        ? $"当前版本（{CurrentVersionText}）低于服务端建议的最低版本（{min.CoreAndPreRelease}），建议尽快更新。"
        : null;

    public bool HasPartialDownload
    {
        get => hasPartialDownload;
        private set
        {
            if (!SetProperty(ref hasPartialDownload, value)) return;
            OnPropertyChanged(nameof(DownloadButtonText));
            OnPropertyChanged(nameof(CanRedownload));
            RaiseCommandStates();
        }
    }

    public string? VerifiedPackagePath
    {
        get => verifiedPackagePath;
        private set
        {
            if (SetProperty(ref verifiedPackagePath, value))
            {
                RaiseComputedState();
            }
        }
    }

    public string StatusText
    {
        get => statusText;
        private set => SetProperty(ref statusText, value);
    }

    public string? LastCheckedText
    {
        get => lastCheckedText;
        private set
        {
            if (SetProperty(ref lastCheckedText, value))
            {
                OnPropertyChanged(nameof(HasLastChecked));
            }
        }
    }

    public bool HasLastChecked => !string.IsNullOrWhiteSpace(LastCheckedText);

    public string? ErrorText
    {
        get => errorText;
        private set
        {
            if (SetProperty(ref errorText, value))
            {
                OnPropertyChanged(nameof(HasError));
                RaiseCommandStates();
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);

    public string? OutcomeNoticeText
    {
        get => outcomeNoticeText;
        private set
        {
            if (SetProperty(ref outcomeNoticeText, value))
            {
                OnPropertyChanged(nameof(HasOutcomeNotice));
                RaiseCommandStates();
            }
        }
    }

    public bool HasOutcomeNotice => !string.IsNullOrWhiteSpace(OutcomeNoticeText);

    public double DownloadProgress
    {
        get => downloadProgress;
        private set => SetProperty(ref downloadProgress, value);
    }

    public string? DownloadProgressText
    {
        get => downloadProgressText;
        private set => SetProperty(ref downloadProgressText, value);
    }

    public bool HasNewerManifest => Manifest is not null && Manifest.Version > service.CurrentVersion;
    public bool HasAvailableUpdate => HasNewerManifest && State is UpdateUiState.Available or UpdateUiState.Downloading or UpdateUiState.ReadyToInstall or UpdateUiState.Installing or UpdateUiState.Error;
    public bool ShowUpdateCard => HasNewerManifest;
    public bool IsChecking => State == UpdateUiState.Checking;
    public bool IsDownloading => State == UpdateUiState.Downloading;
    public bool IsReadyToInstall => State == UpdateUiState.ReadyToInstall && !string.IsNullOrWhiteSpace(VerifiedPackagePath);
    public bool IsInstalling => State == UpdateUiState.Installing;
    public bool IsUpToDate => State == UpdateUiState.UpToDate;
    public bool IsUnsupportedByServer => State == UpdateUiState.UnsupportedByServer;

    public bool CanCheck => State is not (UpdateUiState.Checking or UpdateUiState.Downloading or UpdateUiState.Installing);
    public bool CanDownload => HasNewerManifest && State is UpdateUiState.Available or UpdateUiState.Error && !IsReadyToInstall;
    public bool CanRedownload => CanCheck && HasNewerManifest && (IsReadyToInstall || HasPartialDownload);
    public bool CanInstall => HasNewerManifest && IsReadyToInstall && exitApplication is not null;

    public string DownloadButtonText => HasPartialDownload ? "继续下载" : "下载更新";
    public string LatestVersionText => Manifest is { } m ? $"新版本 {m.Version.CoreAndPreRelease}" : string.Empty;
    public string ChannelText => Manifest?.Channel ?? string.Empty;
    public string PackageFileName => Manifest?.FileName ?? string.Empty;
    public string PackageSizeText => Manifest is { } m ? FormatBytes(m.SizeBytes) : string.Empty;
    public string ReleasedAtText => Manifest?.ReleasedAt is { } at
        ? $"发布于 {at.ToLocalTime():yyyy-MM-dd HH:mm}"
        : string.Empty;
    public string ReleaseNotesText => string.IsNullOrWhiteSpace(Manifest?.ReleaseNotes)
        ? "暂无更新说明。"
        : Manifest!.ReleaseNotes;

    public bool ShouldOpenOnStartup { get; private set; }

    public ICommand CheckCommand => checkCommand;
    public ICommand DownloadCommand => downloadCommand;
    public ICommand RedownloadCommand => redownloadCommand;
    public ICommand CancelDownloadCommand => cancelDownloadCommand;
    public ICommand InstallCommand => installCommand;
    public ICommand DismissErrorCommand => dismissErrorCommand;
    public ICommand DismissOutcomeCommand => dismissOutcomeCommand;

    public void SetExitHandler(Action? handler)
    {
        exitApplication = handler;
        OnPropertyChanged(nameof(CanInstall));
        RaiseCommandStates();
    }

    public void Open()
    {
        OnPropertyChanged(nameof(ServerTargetText));
    }

    public void ScheduleAutoCheckIfNeeded()
    {
        if (!AutoCheckEnabled) return;
        if (IsDownloading || IsInstalling || IsChecking) return;

        var endpoint = endpointProvider();
        if (endpoint is null || string.IsNullOrWhiteSpace(endpoint.ServerUrl) || endpoint.HasProxyProblem)
            return;

        if (string.Equals(lastAutoCheckedServerUrl, endpoint.ServerUrl, StringComparison.OrdinalIgnoreCase))
            return;

        lastAutoCheckedServerUrl = endpoint.ServerUrl;
        _ = CheckCoreAsync(userInitiated: false);
    }

    public void OnServerChanged(bool serverAddressChanged)
    {
        OnPropertyChanged(nameof(ServerTargetText));
        if (!serverAddressChanged) return;

        checkGeneration++;
        checkCancellation?.Cancel();
        downloadCancellation?.Cancel();
        lastAutoCheckedServerUrl = null;
        Manifest = null;
        VerifiedPackagePath = null;
        IsBelowMinimumSupported = false;
        HasPartialDownload = false;
        DownloadProgress = 0;
        DownloadProgressText = null;
        ErrorText = null;
        State = UpdateUiState.Idle;
        StatusText = "点击“检查更新”查看是否有可用的新版本。";
    }

    public void Dispose()
    {
        checkGeneration++;
        checkCancellation?.Cancel();
        checkCancellation?.Dispose();
        checkCancellation = null;
        downloadCancellation?.Cancel();
        downloadCancellation?.Dispose();
        downloadCancellation = null;
    }

    public Task CheckAsync() => CheckCoreAsync(userInitiated: true);

    private async Task CheckCoreAsync(bool userInitiated)
    {
        if (!CanCheck) return;

        var endpoint = endpointProvider();
        var generation = ++checkGeneration;
        checkCancellation?.Cancel();
        checkCancellation?.Dispose();
        var cts = checkCancellation = new CancellationTokenSource();

        if (userInitiated)
        {
            ErrorText = null;
            State = UpdateUiState.Checking;
            StatusText = "正在检查更新…";
        }

        try
        {
            OnPropertyChanged(nameof(ServerTargetText));
            var outcome = await service.CheckAsync(endpoint, cts.Token);
            if (generation != checkGeneration || cts.IsCancellationRequested) return;

            switch (outcome.Kind)
            {
                case UpdateCheckKind.NotConfigured:
                    if (userInitiated)
                    {
                        Manifest = null;
                        VerifiedPackagePath = null;
                        IsBelowMinimumSupported = false;
                        HasPartialDownload = false;
                        State = UpdateUiState.NotConfigured;
                        StatusText = outcome.Message;
                    }
                    break;

                case UpdateCheckKind.UnsupportedByServer:
                    Manifest = null;
                    VerifiedPackagePath = null;
                    IsBelowMinimumSupported = false;
                    HasPartialDownload = false;
                    if (userInitiated)
                    {
                        LastCheckedText = FormatCheckedTime(DateTimeOffset.Now);
                        State = UpdateUiState.UnsupportedByServer;
                        StatusText = outcome.Message;
                    }
                    else
                    {
                        State = UpdateUiState.Idle;
                    }
                    break;

                case UpdateCheckKind.UpToDate:
                    Manifest = outcome.Manifest;
                    VerifiedPackagePath = null;
                    IsBelowMinimumSupported = outcome.IsBelowMinimumSupported;
                    HasPartialDownload = false;
                    LastCheckedText = FormatCheckedTime(DateTimeOffset.Now);
                    State = UpdateUiState.UpToDate;
                    StatusText = outcome.Message;
                    break;

                case UpdateCheckKind.Available:
                    Manifest = outcome.Manifest;
                    IsBelowMinimumSupported = outcome.IsBelowMinimumSupported;
                    HasPartialDownload = outcome.HasPartialDownload;
                    VerifiedPackagePath = outcome.VerifiedPackagePath;
                    LastCheckedText = FormatCheckedTime(DateTimeOffset.Now);
                    State = outcome.IsAlreadyDownloaded ? UpdateUiState.ReadyToInstall : UpdateUiState.Available;
                    StatusText = outcome.Message;
                    break;
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Cancelled due to server switch or shutdown.
        }
        catch (Exception ex)
        {
            if (generation != checkGeneration || cts.IsCancellationRequested) return;
            if (userInitiated)
            {
                State = UpdateUiState.Error;
                StatusText = "检查更新失败";
                ErrorText = ClientUpdateService.DescribeFailure(ex);
            }
        }
        finally
        {
            if (ReferenceEquals(checkCancellation, cts))
            {
                checkCancellation = null;
            }
            cts.Dispose();
        }
    }

    public async Task DownloadAsync(bool forceRedownload = false)
    {
        if (Manifest is not { } currentManifest) return;
        if (IsDownloading || IsInstalling || IsChecking) return;

        var endpoint = endpointProvider();
        if (endpoint is null || string.IsNullOrWhiteSpace(endpoint.ServerUrl))
        {
            ErrorText = "尚未配置服务地址，请先在「连接服务」填写地址。";
            State = UpdateUiState.Error;
            return;
        }

        ErrorText = null;
        VerifiedPackagePath = null;
        downloadCancellation?.Cancel();
        downloadCancellation?.Dispose();
        var cts = downloadCancellation = new CancellationTokenSource();

        lastReportedBytes = -1;
        DownloadProgress = 0;
        DownloadProgressText = $"准备下载 {currentManifest.FileName}（{FormatBytes(currentManifest.SizeBytes)}）…";
        State = UpdateUiState.Downloading;
        StatusText = $"正在下载 {currentManifest.Version.CoreAndPreRelease}…";

        var progress = new Progress<DesktopDownloadProgress>(OnDownloadProgress);
        try
        {
            var finalPath = await service.DownloadAsync(endpoint, currentManifest, progress, forceRedownload, cts.Token);
            if (cts.IsCancellationRequested) return;

            HasPartialDownload = false;
            VerifiedPackagePath = finalPath;
            DownloadProgress = 1.0;
            DownloadProgressText = $"已下载 {FormatBytes(currentManifest.SizeBytes)} / {FormatBytes(currentManifest.SizeBytes)} · 100%";
            State = UpdateUiState.ReadyToInstall;
            StatusText = $"安装包已就绪（{currentManifest.Version.CoreAndPreRelease}，已通过 SHA-256 校验）。";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            HasPartialDownload = File.Exists(UpdateStorage.PartPackagePath(service.ClientDirectory, currentManifest));
            State = UpdateUiState.Available;
            StatusText = HasPartialDownload ? "已暂停下载（保留断点续传进度）" : "已取消下载";
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested) return;
            HasPartialDownload = File.Exists(UpdateStorage.PartPackagePath(service.ClientDirectory, currentManifest));
            State = UpdateUiState.Error;
            StatusText = "下载更新失败";
            ErrorText = ClientUpdateService.DescribeFailure(ex);
        }
        finally
        {
            if (ReferenceEquals(downloadCancellation, cts))
            {
                downloadCancellation = null;
            }
            cts.Dispose();
        }
    }

    public void CancelDownload()
    {
        downloadCancellation?.Cancel();
    }

    public async Task InstallAsync()
    {
        if (Manifest is not { } currentManifest) return;
        if (string.IsNullOrWhiteSpace(VerifiedPackagePath)) return;
        if (exitApplication is null)
        {
            ErrorText = "当前环境不支持直接重启安装。";
            State = UpdateUiState.Error;
            return;
        }

        ErrorText = null;
        State = UpdateUiState.Installing;
        StatusText = "正在校验安装包并准备启动安装程序…";

        try
        {
            await service.InstallAsync(currentManifest, VerifiedPackagePath, exitApplication, CancellationToken.None);
        }
        catch (Exception ex)
        {
            var stillExists = File.Exists(VerifiedPackagePath);
            if (!stillExists)
            {
                VerifiedPackagePath = null;
            }

            State = stillExists ? UpdateUiState.ReadyToInstall : UpdateUiState.Error;
            StatusText = "无法启动安装程序";
            ErrorText = ClientUpdateService.DescribeFailure(ex);
        }
    }

    private void ApplyStartupRecovery()
    {
        var recovery = service.ConsumeStartupRecovery();
        if (recovery is null) return;

        ShouldOpenOnStartup = recovery.ShouldOpenUpdateSettings;
        if (recovery.Succeeded)
        {
            OutcomeNoticeText = recovery.NoticeMessage;
            ErrorText = recovery.ErrorMessage;
            StatusText = string.IsNullOrWhiteSpace(recovery.ErrorMessage)
                ? (recovery.NoticeMessage ?? StatusText)
                : $"{recovery.NoticeMessage}（后台服务未自动恢复）";
            State = UpdateUiState.UpToDate;
        }
        else
        {
            ErrorText = recovery.ErrorMessage;
            if (!string.IsNullOrWhiteSpace(recovery.RetainedPackagePath))
            {
                StatusText = "上次安装未完成，已保留本地安装包。可点击“检查更新”或重试安装。";
            }
        }
    }

    private void OnDownloadProgress(DesktopDownloadProgress progress)
    {
        if (State != UpdateUiState.Downloading || progress.TotalBytes <= 0) return;

        if (lastReportedBytes >= 0 &&
            progress.BytesReceived < progress.TotalBytes &&
            progress.BytesReceived - lastReportedBytes < 128 * 1024)
        {
            return;
        }

        lastReportedBytes = progress.BytesReceived;
        var ratio = Math.Clamp((double)progress.BytesReceived / progress.TotalBytes, 0.0, 1.0);
        DownloadProgress = ratio;
        var pct = (int)Math.Round(ratio * 100);
        DownloadProgressText = $"已下载 {FormatBytes(progress.BytesReceived)} / {FormatBytes(progress.TotalBytes)} · {pct}%";
    }

    private void RaiseComputedState()
    {
        OnPropertyChanged(nameof(HasNewerManifest));
        OnPropertyChanged(nameof(HasAvailableUpdate));
        OnPropertyChanged(nameof(ShowUpdateCard));
        OnPropertyChanged(nameof(IsChecking));
        OnPropertyChanged(nameof(IsDownloading));
        OnPropertyChanged(nameof(IsReadyToInstall));
        OnPropertyChanged(nameof(IsInstalling));
        OnPropertyChanged(nameof(IsUpToDate));
        OnPropertyChanged(nameof(IsUnsupportedByServer));
        OnPropertyChanged(nameof(CanCheck));
        OnPropertyChanged(nameof(CanDownload));
        OnPropertyChanged(nameof(CanRedownload));
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(DownloadButtonText));
        RaiseCommandStates();
    }

    private void RaiseManifestProperties()
    {
        OnPropertyChanged(nameof(HasNewerManifest));
        OnPropertyChanged(nameof(HasAvailableUpdate));
        OnPropertyChanged(nameof(ShowUpdateCard));
        OnPropertyChanged(nameof(ShowMinimumSupportedBanner));
        OnPropertyChanged(nameof(MinimumSupportedWarningText));
        OnPropertyChanged(nameof(LatestVersionText));
        OnPropertyChanged(nameof(ChannelText));
        OnPropertyChanged(nameof(PackageFileName));
        OnPropertyChanged(nameof(PackageSizeText));
        OnPropertyChanged(nameof(ReleasedAtText));
        OnPropertyChanged(nameof(ReleaseNotesText));
        OnPropertyChanged(nameof(CanDownload));
        OnPropertyChanged(nameof(CanRedownload));
        OnPropertyChanged(nameof(CanInstall));
        RaiseCommandStates();
    }

    private void RaiseCommandStates()
    {
        if (!dispatcher.CheckAccess())
        {
            if (!dispatcher.HasShutdownStarted) _ = dispatcher.InvokeAsync(RaiseCommandStates);
            return;
        }

        checkCommand.RaiseCanExecuteChanged();
        downloadCommand.RaiseCanExecuteChanged();
        redownloadCommand.RaiseCanExecuteChanged();
        cancelDownloadCommand.RaiseCanExecuteChanged();
        installCommand.RaiseCanExecuteChanged();
        dismissErrorCommand.RaiseCanExecuteChanged();
        dismissOutcomeCommand.RaiseCanExecuteChanged();
    }

    private sealed class UpdateCommand(Action execute, Func<bool>? canExecute = null) : ICommand
    {
        public event EventHandler? CanExecuteChanged;

        public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;

        public void Execute(object? parameter) => execute();

        public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }

    private static string FormatCheckedTime(DateTimeOffset when) =>
        $"上次检查：{when.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}";

    internal static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024d:F1} KiB";
        return $"{bytes / (1024d * 1024d):F1} MiB";
    }
}
