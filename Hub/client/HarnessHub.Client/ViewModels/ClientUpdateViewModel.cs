using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.Data.Updates;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Updates;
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
    NoReleasePublished,
    NotConfigured,
    Error
}

/// <summary>
/// 全部设置 → 应用更新: checks either official GitHub Releases or the connected Hub's
/// <c>/updates/</c> endpoints, streams and SHA-256 verifies the package under the client directory,
/// coordinates exit + install/portable replacement + restart, and offers safe Release page jumps.
/// </summary>
public sealed class ClientUpdateViewModel : ObservableObject
{
    private readonly ClientUpdateService service;
    private readonly Func<ServerEndpoint?> endpointProvider;
    private readonly Action<Uri> releasePageLauncher;
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private Action? exitApplication;

    private UpdateUiState state = UpdateUiState.Idle;
    private bool autoCheckEnabled;
    private UpdateSourceMode source;
    private UpdateSourceMode? activeManifestSource;
    private ValidatedUpdateManifest? manifest;
    private bool isBelowMinimumSupported;
    private bool hasPartialDownload;
    private string? verifiedPackagePath;
    private string statusText = Loc.T("Update.0060");
    private DateTimeOffset? lastCheckedAt;
    private string? errorText;
    private string? outcomeNoticeText;
    private double downloadProgress;
    private string? downloadProgressText;
    private long lastReportedBytes = -1;
    private long checkGeneration;
    private string? lastAutoCheckedServerUrl;
    private bool hasAutoCheckedGitHub;
    private CancellationTokenSource? checkCancellation;
    private CancellationTokenSource? downloadCancellation;

    public ClientUpdateViewModel(
        ClientUpdateService service,
        Func<ServerEndpoint?> endpointProvider,
        Action? exitApplication = null,
        Action<Uri>? releasePageLauncher = null)
    {
        this.service = service;
        this.endpointProvider = endpointProvider;
        this.exitApplication = exitApplication;
        this.releasePageLauncher = releasePageLauncher ?? LaunchOfficialReleasePage;

        var preferences = service.LoadPreferences();
        autoCheckEnabled = preferences.AutoCheck;
        source = preferences.Source;

        checkCommand = new UpdateCommand(() => _ = CheckAsync(), () => CanCheck);
        downloadCommand = new UpdateCommand(() => _ = DownloadAsync(forceRedownload: false), () => CanDownload);
        redownloadCommand = new UpdateCommand(() => _ = DownloadAsync(forceRedownload: true), () => CanRedownload);
        cancelDownloadCommand = new UpdateCommand(CancelDownload, () => IsDownloading);
        installCommand = new UpdateCommand(() => _ = InstallAsync(), () => CanInstall);
        openReleasePageCommand = new UpdateCommand(OpenReleasePage, () => CanOpenReleasePage);
        dismissErrorCommand = new UpdateCommand(() => ErrorText = null, () => HasError);
        dismissOutcomeCommand = new UpdateCommand(() => OutcomeNoticeText = null, () => HasOutcomeNotice);

        ApplyStartupRecovery();
        ObserveLanguage();
    }

    private readonly UpdateCommand checkCommand;
    private readonly UpdateCommand downloadCommand;
    private readonly UpdateCommand redownloadCommand;
    private readonly UpdateCommand cancelDownloadCommand;
    private readonly UpdateCommand installCommand;
    private readonly UpdateCommand openReleasePageCommand;
    private readonly UpdateCommand dismissErrorCommand;
    private readonly UpdateCommand dismissOutcomeCommand;

    public string CurrentVersionText => service.VersionSnapshot.IsDevelopmentBuild
        ? (service.VersionSnapshot.CommitSha is { } commit
            ? Loc.F("Update.0061", commit.Length > 7 ? commit[..7] : commit)
            : Loc.T("Update.0028"))
        : service.VersionSnapshot.HasUnversionedCommit
        ? Loc.F("Update.0061", (service.VersionSnapshot.CommitSha is { Length: > 7 } sha ? sha[..7] : service.VersionSnapshot.CommitSha ?? "unknown"))
        : service.CurrentVersion.CoreAndPreRelease;

    public string InstallSourceText => service.VersionSnapshot.IsDevelopmentBuild
        ? Loc.T("Update.0030")
        : service.VersionSnapshot.SourceLabel;
    public bool IsPortableBuild => !service.VersionSnapshot.IsInstalledBuild;
    public string PortableMigrationNotice => service.VersionSnapshot.UsesPortableUpdates
        ? Loc.T("Update.0062")
        : IsPortableBuild
        ? Loc.T("Update.0063")
        : string.Empty;
    public string InstallActionText => service.VersionSnapshot.UsesPortableUpdates ? Loc.T("Update.0064")
        : IsPortableBuild ? Loc.T("Update.0065") : Loc.T("Update.0066");
    public string InstallHintText => service.VersionSnapshot.UsesPortableUpdates
        ? Loc.T("Update.0067")
        : IsPortableBuild
        ? Loc.T("Update.0068")
        : Loc.T("Update.0069");

    public UpdateSourceMode Source
    {
        get => source;
        set
        {
            if (!SetProperty(ref source, value)) return;

            service.SavePreferences(new UpdatePreferences
            {
                AutoCheck = autoCheckEnabled,
                Source = value
            });

            ResetCheckAndDownloadState();
            OnPropertyChanged(nameof(IsGitHubReleasesSource));
            OnPropertyChanged(nameof(IsHubServerSource));
            OnPropertyChanged(nameof(ServerTargetText));
            OnPropertyChanged(nameof(CheckButtonToolTip));
            OnPropertyChanged(nameof(AutoCheckHelpText));
            RaiseCommandStates();
        }
    }

    public bool IsGitHubReleasesSource
    {
        get => Source == UpdateSourceMode.GitHubReleases;
        set
        {
            if (value) Source = UpdateSourceMode.GitHubReleases;
        }
    }

    public bool IsHubServerSource
    {
        get => Source == UpdateSourceMode.HubServer;
        set
        {
            if (value) Source = UpdateSourceMode.HubServer;
        }
    }

    public string ServerTargetText
    {
        get
        {
            if (Source == UpdateSourceMode.GitHubReleases)
            {
                return Loc.T("Update.0097");
            }

            var url = endpointProvider()?.ServerUrl;
            return string.IsNullOrWhiteSpace(url) ? Loc.T("Update.0070") : Loc.F("Update.0071", url);
        }
    }

    public string CheckButtonToolTip => Source == UpdateSourceMode.GitHubReleases
        ? Loc.T("Update.0102")
        : Loc.T("Settings.0457");

    public string AutoCheckHelpText => Source == UpdateSourceMode.GitHubReleases
        ? Loc.T("Update.0103")
        : Loc.T("Settings.0458");

    public bool AutoCheckEnabled
    {
        get => autoCheckEnabled;
        set
        {
            if (SetProperty(ref autoCheckEnabled, value))
            {
                service.SavePreferences(new UpdatePreferences
                {
                    AutoCheck = value,
                    Source = source
                });
            }
        }
    }

    internal bool ShouldAutoCheckWithoutServer =>
        AutoCheckEnabled && Source == UpdateSourceMode.GitHubReleases && service.VersionSnapshot.IsPackagedBuild;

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
        ? Loc.F("Update.0072", CurrentVersionText, min.CoreAndPreRelease)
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

    public string? LastCheckedText => lastCheckedAt is { } when ? FormatCheckedTime(when) : null;
    public bool HasLastChecked => lastCheckedAt.HasValue;

    private void MarkChecked()
    {
        lastCheckedAt = DateTimeOffset.Now;
        OnPropertyChanged(nameof(LastCheckedText));
        OnPropertyChanged(nameof(HasLastChecked));
    }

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
    public bool IsNoReleasePublished => State == UpdateUiState.NoReleasePublished;
    public string NoReleasePublishedText => service.VersionSnapshot.UsesPortableUpdates
        ? Loc.T("Update.0095")
        : Loc.T("Update.0096");

    public bool CanCheck => State is not (UpdateUiState.Checking or UpdateUiState.Downloading or UpdateUiState.Installing);
    public bool CanDownload => HasNewerManifest && State is UpdateUiState.Available or UpdateUiState.Error && !IsReadyToInstall;
    public bool CanRedownload => CanCheck && HasNewerManifest && (IsReadyToInstall || HasPartialDownload);
    public bool CanInstall => HasNewerManifest && IsReadyToInstall && exitApplication is not null;
    public bool CanOpenReleasePage => true;

    public string DownloadButtonText => HasPartialDownload ? Loc.T("Update.0073") : Loc.T("Update.0074");
    public string LatestVersionText => Manifest is { } m ? Loc.F("Update.0075", m.Version.CoreAndPreRelease) : string.Empty;
    public string ChannelText => Manifest?.Channel ?? string.Empty;
    public string PackageFileName => Manifest?.FileName ?? string.Empty;
    public string PackageSizeText => Manifest is { } m ? FormatBytes(m.SizeBytes) : string.Empty;
    public string ReleasedAtText => Manifest?.ReleasedAt is { } at
        ? Loc.F("Update.0076", at.ToLocalTime())
        : string.Empty;
    public string ReleaseNotesText => string.IsNullOrWhiteSpace(Manifest?.ReleaseNotes)
        ? Loc.T("Update.0077")
        : Manifest!.ReleaseNotes;

    public bool ShouldOpenOnStartup { get; private set; }

    public ICommand CheckCommand => checkCommand;
    public ICommand DownloadCommand => downloadCommand;
    public ICommand RedownloadCommand => redownloadCommand;
    public ICommand CancelDownloadCommand => cancelDownloadCommand;
    public ICommand InstallCommand => installCommand;
    public ICommand OpenReleasePageCommand => openReleasePageCommand;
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

        if (Source == UpdateSourceMode.GitHubReleases)
        {
            if (hasAutoCheckedGitHub) return;
            hasAutoCheckedGitHub = true;
            _ = CheckCoreAsync(userInitiated: false);
            return;
        }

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

        lastAutoCheckedServerUrl = null;
        if (Source != UpdateSourceMode.HubServer) return;

        ResetCheckAndDownloadState();
    }

    private void ResetCheckAndDownloadState()
    {
        checkGeneration++;
        checkCancellation?.Cancel();
        downloadCancellation?.Cancel();
        activeManifestSource = null;
        Manifest = null;
        VerifiedPackagePath = null;
        IsBelowMinimumSupported = false;
        HasPartialDownload = false;
        DownloadProgress = 0;
        DownloadProgressText = null;
        ErrorText = null;
        State = UpdateUiState.Idle;
        StatusText = Loc.T("Update.0060");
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

        var currentSource = Source;
        var endpoint = endpointProvider();
        var generation = ++checkGeneration;
        checkCancellation?.Cancel();
        checkCancellation?.Dispose();
        var cts = checkCancellation = new CancellationTokenSource();

        if (userInitiated)
        {
            ErrorText = null;
            State = UpdateUiState.Checking;
            StatusText = Loc.T("Update.0078");
        }

        try
        {
            OnPropertyChanged(nameof(ServerTargetText));
            var outcome = await service.CheckAsync(endpoint, currentSource, cts.Token);
            if (generation != checkGeneration || cts.IsCancellationRequested) return;

            switch (outcome.Kind)
            {
                case UpdateCheckKind.NotConfigured:
                    if (userInitiated)
                    {
                        activeManifestSource = null;
                        Manifest = null;
                        VerifiedPackagePath = null;
                        IsBelowMinimumSupported = false;
                        HasPartialDownload = false;
                        State = UpdateUiState.NotConfigured;
                        StatusText = outcome.Message;
                    }
                    break;

                case UpdateCheckKind.UnsupportedByServer:
                    activeManifestSource = null;
                    Manifest = null;
                    VerifiedPackagePath = null;
                    IsBelowMinimumSupported = false;
                    HasPartialDownload = false;
                    if (userInitiated)
                    {
                        MarkChecked();
                        State = UpdateUiState.UnsupportedByServer;
                        StatusText = outcome.Message;
                    }
                    else
                    {
                        State = UpdateUiState.Idle;
                    }
                    break;

                case UpdateCheckKind.NoReleasePublished:
                    activeManifestSource = null;
                    Manifest = null;
                    VerifiedPackagePath = null;
                    IsBelowMinimumSupported = false;
                    HasPartialDownload = false;
                    if (userInitiated)
                    {
                        MarkChecked();
                        State = UpdateUiState.NoReleasePublished;
                        StatusText = outcome.Message;
                    }
                    else
                    {
                        State = UpdateUiState.Idle;
                    }
                    break;

                case UpdateCheckKind.UpToDate:
                    activeManifestSource = outcome.Source;
                    Manifest = outcome.Manifest;
                    VerifiedPackagePath = null;
                    IsBelowMinimumSupported = outcome.IsBelowMinimumSupported;
                    HasPartialDownload = false;
                    MarkChecked();
                    State = UpdateUiState.UpToDate;
                    StatusText = outcome.Message;
                    break;

                case UpdateCheckKind.Available:
                    activeManifestSource = outcome.Source;
                    Manifest = outcome.Manifest;
                    IsBelowMinimumSupported = outcome.IsBelowMinimumSupported;
                    HasPartialDownload = outcome.HasPartialDownload;
                    VerifiedPackagePath = outcome.VerifiedPackagePath;
                    MarkChecked();
                    State = outcome.IsAlreadyDownloaded ? UpdateUiState.ReadyToInstall : UpdateUiState.Available;
                    // The release card names the new version. Keep any additional verification feedback.
                    StatusText = ShowUpdateCard && !outcome.IsAlreadyDownloaded ? string.Empty : outcome.Message;
                    break;
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Cancelled due to server/source switch or shutdown.
        }
        catch (Exception ex)
        {
            if (generation != checkGeneration || cts.IsCancellationRequested) return;
            if (userInitiated)
            {
                State = UpdateUiState.Error;
                StatusText = Loc.T("Update.0079");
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

        var downloadSource = activeManifestSource ?? Source;
        var endpoint = endpointProvider();
        if (downloadSource == UpdateSourceMode.HubServer &&
            (endpoint is null || string.IsNullOrWhiteSpace(endpoint.ServerUrl)))
        {
            ErrorText = Loc.T("Update.0080");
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
        DownloadProgressText = Loc.F("Update.0081", currentManifest.FileName, FormatBytes(currentManifest.SizeBytes));
        State = UpdateUiState.Downloading;
        StatusText = Loc.F("Update.0082", currentManifest.Version.CoreAndPreRelease);

        var progress = new Progress<DesktopDownloadProgress>(OnDownloadProgress);
        try
        {
            var finalPath = await service.DownloadAsync(endpoint, currentManifest, progress, forceRedownload, downloadSource, cts.Token);
            if (cts.IsCancellationRequested) return;

            HasPartialDownload = false;
            VerifiedPackagePath = finalPath;
            DownloadProgress = 1.0;
            DownloadProgressText = Loc.F("Update.0083", FormatBytes(currentManifest.SizeBytes), FormatBytes(currentManifest.SizeBytes));
            State = UpdateUiState.ReadyToInstall;
            StatusText = Loc.F("Update.0084", currentManifest.Version.CoreAndPreRelease);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            HasPartialDownload = File.Exists(UpdateStorage.PartPackagePath(service.ClientDirectory, currentManifest));
            State = UpdateUiState.Available;
            StatusText = HasPartialDownload ? Loc.T("Update.0085") : Loc.T("Update.0086");
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested) return;
            HasPartialDownload = File.Exists(UpdateStorage.PartPackagePath(service.ClientDirectory, currentManifest));
            State = UpdateUiState.Error;
            StatusText = Loc.T("Update.0087");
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
            ErrorText = Loc.T("Update.0088");
            State = UpdateUiState.Error;
            return;
        }

        ErrorText = null;
        State = UpdateUiState.Installing;
        StatusText = Loc.T("Update.0089");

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
            StatusText = Loc.T("Update.0090");
            ErrorText = ClientUpdateService.DescribeFailure(ex);
        }
    }

    public void OpenReleasePage()
    {
        var manifestForTag = activeManifestSource == UpdateSourceMode.GitHubReleases ? Manifest : null;
        var uri = service.GetReleasePageUri(manifestForTag);
        if (!OfficialUpdateSource.IsOfficialReleasePageUri(uri))
        {
            ErrorText = Loc.T("Update.0099");
            return;
        }

        try
        {
            releasePageLauncher(uri);
        }
        catch
        {
            ErrorText = Loc.T("Update.0099");
        }
    }

    private static void LaunchOfficialReleasePage(Uri uri)
    {
        if (!OfficialUpdateSource.IsOfficialReleasePageUri(uri))
        {
            throw new InvalidOperationException(Loc.T("Update.0099"));
        }

        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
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
                : Loc.F("Update.0091", recovery.NoticeMessage);
            State = UpdateUiState.UpToDate;
        }
        else
        {
            ErrorText = recovery.ErrorMessage;
            if (!string.IsNullOrWhiteSpace(recovery.RetainedPackagePath))
            {
                StatusText = Loc.T("Update.0092");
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
        DownloadProgressText = Loc.F("Update.0093", FormatBytes(progress.BytesReceived), FormatBytes(progress.TotalBytes), pct);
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
        OnPropertyChanged(nameof(IsNoReleasePublished));
        OnPropertyChanged(nameof(NoReleasePublishedText));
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
        openReleasePageCommand.RaiseCanExecuteChanged();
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
        Loc.F("Update.0094", when.ToString("HH:mm:ss", CultureInfo.InvariantCulture));

    internal static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024d:F1} KiB";
        return $"{bytes / (1024d * 1024d):F1} MiB";
    }
}
