using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.Views.Preview;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Preview;

/// <summary>
/// ViewModel for the reusable standalone non-modal <see cref="WebPreviewWindow"/>.
/// Handles single HTML files, verified <c>.hhweb</c> multi-file artifacts, pre-verified artifact directories,
/// and reserves an explicit read-only status path for future Receiver live browser sessions.
/// </summary>
public sealed class WebPreviewViewModel : ObservableObject
{
    public const double NarrowViewportWidth = 390;

    private readonly WebPreviewTarget target;
    private CancellationTokenSource? loadCts;
    private MaterializedWebPreview? materialized;
    private ParsedWebArtifact? parsedArtifact;
    private string? resolvedPackageOrFilePath;
    private string? transientDirectoryToDelete;
    private bool cleanedUp;

    private string title;
    private string? revisionBadge;
    private string? subtitleText;
    private WebPreviewTab activeTab;
    private WebPreviewViewport viewport;
    private bool isInteractiveMode;
    private bool isLoading;
    private string? errorMessage;
    private bool isRuntimeAvailable = true;
    private string? runtimeVersion;
    private string? runtimeFallbackNotice;
    private string? blockedExternalUri;
    private int blockedNetworkCount;
    private string? actionFeedback;
    private IReadOnlyList<WebPreviewSourceFile> files = [];
    private WebPreviewSourceFile? selectedFile;
    private string sourceText = string.Empty;
    private string? sourceNotice;
    private string sourceSummaryText = string.Empty;
    private string? currentEntryRelativePath;

    public WebPreviewViewModel(WebPreviewTarget target, WebPreviewOpenOptions options)
    {
        this.target = target ?? throw new ArgumentNullException(nameof(target));
        title = target.Title;
        activeTab = options.InitialTab;
        viewport = options.InitialViewport;
        isInteractiveMode = options.Interactive;

        SelectPreviewTabCommand = new RelayCommand(() => ActiveTab = WebPreviewTab.Preview, () => CanShowPreviewSurface);
        SelectSourceTabCommand = new RelayCommand(() => ActiveTab = WebPreviewTab.Source, () => CanShowSourceSurface);
        SelectDesktopViewportCommand = new RelayCommand(() => Viewport = WebPreviewViewport.Desktop);
        SelectNarrowViewportCommand = new RelayCommand(() => Viewport = WebPreviewViewport.Narrow);
        ToggleInteractiveCommand = new RelayCommand(ToggleInteractiveMode, () => CanToggleInteractive);
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        CopySourceCommand = new RelayCommand(CopySource, () => !string.IsNullOrEmpty(SourceText));
        OpenBlockedUriCommand = new RelayCommand(OpenBlockedUri, () => HasSafeBlockedExternalUri);
        CopyBlockedUriCommand = new RelayCommand(CopyBlockedUri, () => HasBlockedExternalUri);
        DismissBlockedUriCommand = new RelayCommand(() => BlockedExternalUri = null, () => HasBlockedExternalUri);
        OpenExternalCommand = new RelayCommand(OpenExternal, () => CanOpenExternal);

        ApplyInitialRuntimeProbe();
    }

    public event Action? PreviewReloadRequested;

    public WebPreviewTarget Target => target;

    public MaterializedWebPreview? Materialized => materialized;

    public string Title
    {
        get => title;
        private set
        {
            if (SetProperty(ref title, value))
            {
                OnPropertyChanged(nameof(WindowTitle));
            }
        }
    }

    public string WindowTitle => string.IsNullOrWhiteSpace(RevisionBadge)
        ? Loc.F("Preview.0080", Title)
        : Loc.F("Preview.0081", Title, RevisionBadge);

    public string? RevisionBadge
    {
        get => revisionBadge;
        private set
        {
            if (SetProperty(ref revisionBadge, value))
            {
                OnPropertyChanged(nameof(HasRevisionBadge));
                OnPropertyChanged(nameof(WindowTitle));
            }
        }
    }

    public bool HasRevisionBadge => !string.IsNullOrWhiteSpace(RevisionBadge);

    public string? SubtitleText
    {
        get => subtitleText;
        private set
        {
            if (SetProperty(ref subtitleText, value))
            {
                OnPropertyChanged(nameof(HasSubtitleText));
            }
        }
    }

    public bool HasSubtitleText => !string.IsNullOrWhiteSpace(SubtitleText);

    public WebPreviewTab ActiveTab
    {
        get => activeTab;
        set
        {
            if (value == WebPreviewTab.Preview && !CanShowPreviewSurface)
            {
                value = WebPreviewTab.Source;
            }

            if (SetProperty(ref activeTab, value))
            {
                NotifyTabProperties();
                if (activeTab == WebPreviewTab.Preview && materialized is not null && IsRuntimeAvailable)
                {
                    PreviewReloadRequested?.Invoke();
                }
            }
        }
    }

    public bool IsPreviewTab
    {
        get => activeTab == WebPreviewTab.Preview;
        set
        {
            if (value) ActiveTab = WebPreviewTab.Preview;
        }
    }

    public bool IsSourceTab
    {
        get => activeTab == WebPreviewTab.Source;
        set
        {
            if (value) ActiveTab = WebPreviewTab.Source;
        }
    }

    public WebPreviewViewport Viewport
    {
        get => viewport;
        set
        {
            if (SetProperty(ref viewport, value))
            {
                OnPropertyChanged(nameof(IsDesktopViewport));
                OnPropertyChanged(nameof(IsNarrowViewport));
                OnPropertyChanged(nameof(ViewportFrameWidth));
            }
        }
    }

    public bool IsDesktopViewport
    {
        get => viewport == WebPreviewViewport.Desktop;
        set
        {
            if (value) Viewport = WebPreviewViewport.Desktop;
        }
    }

    public bool IsNarrowViewport
    {
        get => viewport == WebPreviewViewport.Narrow;
        set
        {
            if (value) Viewport = WebPreviewViewport.Narrow;
        }
    }

    public double ViewportFrameWidth => viewport == WebPreviewViewport.Narrow ? NarrowViewportWidth : double.NaN;

    public bool IsInteractiveMode
    {
        get => isInteractiveMode;
        private set
        {
            if (SetProperty(ref isInteractiveMode, value))
            {
                OnPropertyChanged(nameof(SecurityModeLabel));
                OnPropertyChanged(nameof(SecurityModeTooltip));
                OnPropertyChanged(nameof(SecurityModeButtonText));
            }
        }
    }

    public bool CanShowSourceSurface => true;

    public bool CanShowPreviewSurface => IsRuntimeAvailable && !HasError;

    public bool CanToggleInteractive => IsRuntimeAvailable && materialized is not null;

    public string SecurityModeLabel => IsInteractiveMode ? Loc.T("Preview.0082") : Loc.T("Preview.0083");

    public string SecurityModeButtonText => IsInteractiveMode ? Loc.T("Preview.0084") : Loc.T("Preview.0085");

    public string SecurityModeTooltip => IsInteractiveMode
        ? Loc.T("Preview.0086")
        : Loc.T("Preview.0087");

    public bool IsLoading
    {
        get => isLoading;
        private set
        {
            if (SetProperty(ref isLoading, value))
            {
                OnPropertyChanged(nameof(ShowWebViewSurface));
                OnPropertyChanged(nameof(ShowSourceSurface));
            }
        }
    }

    public string? ErrorMessage
    {
        get => errorMessage;
        private set
        {
            if (SetProperty(ref errorMessage, value))
            {
                OnPropertyChanged(nameof(HasError));
                OnPropertyChanged(nameof(CanShowPreviewSurface));
                OnPropertyChanged(nameof(ShowWebViewSurface));
                OnPropertyChanged(nameof(ShowSourceSurface));
                RaiseCommandStates();
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool IsRuntimeAvailable
    {
        get => isRuntimeAvailable;
        private set
        {
            if (SetProperty(ref isRuntimeAvailable, value))
            {
                OnPropertyChanged(nameof(IsRuntimeUnavailable));
                OnPropertyChanged(nameof(CanShowPreviewSurface));
                OnPropertyChanged(nameof(CanToggleInteractive));
                OnPropertyChanged(nameof(ShowWebViewSurface));
                RaiseCommandStates();
            }
        }
    }

    public bool IsRuntimeUnavailable => !IsRuntimeAvailable;

    public string? RuntimeVersion
    {
        get => runtimeVersion;
        private set => SetProperty(ref runtimeVersion, value);
    }

    public string? RuntimeFallbackNotice
    {
        get => runtimeFallbackNotice;
        private set
        {
            if (SetProperty(ref runtimeFallbackNotice, value))
            {
                OnPropertyChanged(nameof(HasRuntimeFallbackNotice));
            }
        }
    }

    public bool HasRuntimeFallbackNotice => !string.IsNullOrWhiteSpace(RuntimeFallbackNotice);

    public string? BlockedExternalUri
    {
        get => blockedExternalUri;
        private set
        {
            if (SetProperty(ref blockedExternalUri, value))
            {
                OnPropertyChanged(nameof(HasBlockedExternalUri));
                OnPropertyChanged(nameof(HasSafeBlockedExternalUri));
                OnPropertyChanged(nameof(BlockedExternalNoticeText));
                RaiseCommandStates();
            }
        }
    }

    public bool HasBlockedExternalUri => !string.IsNullOrWhiteSpace(BlockedExternalUri);

    public bool HasSafeBlockedExternalUri => WebPreviewRuntime.IsSafeExternalHttpUri(BlockedExternalUri, out _);

    public string BlockedExternalNoticeText => HasBlockedExternalUri
        ? Loc.F("Preview.0088", BlockedExternalUri)
        : string.Empty;

    public int BlockedNetworkCount
    {
        get => blockedNetworkCount;
        private set
        {
            if (SetProperty(ref blockedNetworkCount, value))
            {
                OnPropertyChanged(nameof(HasBlockedNetworkRequests));
                OnPropertyChanged(nameof(BlockedNetworkBadgeText));
            }
        }
    }

    public bool HasBlockedNetworkRequests => BlockedNetworkCount > 0;

    public string BlockedNetworkBadgeText => BlockedNetworkCount > 0 ? Loc.F("Preview.0089", BlockedNetworkCount) : string.Empty;

    public string? ActionFeedback
    {
        get => actionFeedback;
        private set
        {
            if (SetProperty(ref actionFeedback, value))
            {
                OnPropertyChanged(nameof(HasActionFeedback));
            }
        }
    }

    public bool HasActionFeedback => !string.IsNullOrWhiteSpace(ActionFeedback);

    public IReadOnlyList<WebPreviewSourceFile> Files
    {
        get => files;
        private set
        {
            if (SetProperty(ref files, value))
            {
                OnPropertyChanged(nameof(HasMultipleFiles));
            }
        }
    }

    public bool HasMultipleFiles => Files.Count > 1;

    public WebPreviewSourceFile? SelectedFile
    {
        get => selectedFile;
        set
        {
            if (SetProperty(ref selectedFile, value))
            {
                LoadSelectedFileSource();
            }
        }
    }

    public string SourceText
    {
        get => sourceText;
        private set
        {
            if (SetProperty(ref sourceText, value))
            {
                OnPropertyChanged(nameof(HasSourceText));
                RaiseCommandStates();
            }
        }
    }

    public bool HasSourceText => !string.IsNullOrEmpty(SourceText);

    public string? SourceNotice
    {
        get => sourceNotice;
        private set
        {
            if (SetProperty(ref sourceNotice, value))
            {
                OnPropertyChanged(nameof(HasSourceNotice));
            }
        }
    }

    public bool HasSourceNotice => !string.IsNullOrWhiteSpace(SourceNotice);

    public string SourceSummaryText
    {
        get => sourceSummaryText;
        private set => SetProperty(ref sourceSummaryText, value);
    }

    public bool ShowWebViewSurface =>
        !IsLoading && !HasError && IsPreviewTab && IsRuntimeAvailable && materialized is not null;

    public bool ShowSourceSurface =>
        !IsLoading && !HasError && IsSourceTab;

    public bool CanOpenExternal =>
        target.Kind == WebPreviewKind.SingleHtml && !string.IsNullOrWhiteSpace(resolvedPackageOrFilePath) && File.Exists(resolvedPackageOrFilePath);

    public bool ShowSavePrimary => target.Kind != WebPreviewKind.TransientHtml;

    public bool CanSavePrimary =>
        target.Kind switch
        {
            WebPreviewKind.SingleHtml => !string.IsNullOrWhiteSpace(resolvedPackageOrFilePath) && File.Exists(resolvedPackageOrFilePath),
            WebPreviewKind.TransientHtml => false,
            WebPreviewKind.WebArtifactPackage => parsedArtifact is not null || materialized is not null,
            WebPreviewKind.VerifiedDirectory => materialized is not null,
            _ => false
        };

    public string SavePrimaryLabel => target.Kind == WebPreviewKind.SingleHtml ? Loc.T("Ui.0014") : Loc.T("Preview.0090");

    public string SavePrimaryTooltip => target.Kind == WebPreviewKind.SingleHtml
        ? Loc.T("Preview.0091")
        : Loc.T("Preview.0092");

    public string? EntryRelativePath => currentEntryRelativePath;

    public ICommand SelectPreviewTabCommand { get; }
    public ICommand SelectSourceTabCommand { get; }
    public ICommand SelectDesktopViewportCommand { get; }
    public ICommand SelectNarrowViewportCommand { get; }
    public ICommand ToggleInteractiveCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand CopySourceCommand { get; }
    public ICommand OpenBlockedUriCommand { get; }
    public ICommand CopyBlockedUriCommand { get; }
    public ICommand DismissBlockedUriCommand { get; }
    public ICommand OpenExternalCommand { get; }

    public void ApplyOpenOptions(WebPreviewOpenOptions options)
    {
        Viewport = options.InitialViewport;
        if (options.Interactive && CanToggleInteractive && !IsInteractiveMode)
        {
            IsInteractiveMode = true;
            PreviewReloadRequested?.Invoke();
        }

        if (options.InitialTab == WebPreviewTab.Source && CanShowSourceSurface)
        {
            ActiveTab = WebPreviewTab.Source;
        }
        else if (options.InitialTab == WebPreviewTab.Preview && CanShowPreviewSurface)
        {
            ActiveTab = WebPreviewTab.Preview;
        }
    }

    public async Task LoadAsync()
    {
        loadCts?.Cancel();
        loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        loadCts = cts;
        var token = cts.Token;

        IsLoading = true;
        ErrorMessage = null;
        BlockedExternalUri = null;
        BlockedNetworkCount = 0;

        try
        {
            switch (target)
            {
                case SingleHtmlPreviewTarget single:
                    await LoadSingleHtmlAsync(single, token).ConfigureAwait(true);
                    break;
                case TransientHtmlPreviewTarget transient:
                    await LoadTransientHtmlAsync(transient, token).ConfigureAwait(true);
                    break;
                case WebArtifactPackagePreviewTarget package:
                    await LoadPackageAsync(package, token).ConfigureAwait(true);
                    break;
                case VerifiedDirectoryPreviewTarget directory:
                    await LoadVerifiedDirectoryAsync(directory, token).ConfigureAwait(true);
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (WebArtifactException exception)
        {
            ErrorMessage = exception.Message;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ErrorMessage = Loc.F("Preview.0093", exception.Message);
        }
        finally
        {
            if (ReferenceEquals(loadCts, cts))
            {
                IsLoading = false;
                NotifyTabProperties();
                OnPropertyChanged(nameof(CanToggleInteractive));
                OnPropertyChanged(nameof(CanOpenExternal));
                OnPropertyChanged(nameof(CanSavePrimary));
                RaiseCommandStates();
            }
        }

        if (!token.IsCancellationRequested && ShowWebViewSurface)
        {
            PreviewReloadRequested?.Invoke();
        }
    }

    public async Task RefreshAsync()
    {
        ActionFeedback = null;
        BlockedExternalUri = null;
        BlockedNetworkCount = 0;
        if (!IsRuntimeAvailable)
        {
            var probe = WebPreviewRuntime.Probe();
            if (probe.IsAvailable)
            {
                IsRuntimeAvailable = true;
                RuntimeVersion = probe.Version;
                RuntimeFallbackNotice = null;
            }
        }

        if (target.Kind == WebPreviewKind.VerifiedDirectory
            || target is SingleHtmlPreviewTarget { Files: null }
            || materialized is null
            || HasError)
        {
            await LoadAsync().ConfigureAwait(true);
            return;
        }

        LoadSelectedFileSource();
        if (ShowWebViewSurface)
        {
            PreviewReloadRequested?.Invoke();
        }
    }

    public void ReportRuntimeInitializationFailure(string reason)
    {
        IsRuntimeAvailable = false;
        RuntimeFallbackNotice = string.IsNullOrWhiteSpace(reason)
            ? Loc.T("Preview.0094")
            : reason;
        if (CanShowSourceSurface)
        {
            ActiveTab = WebPreviewTab.Source;
        }

        NotifyTabProperties();
    }

    public void ReportBlockedExternalNavigation(string rawUri)
    {
        BlockedExternalUri = rawUri;
    }

    public void ReportBlockedNetworkRequest()
    {
        BlockedNetworkCount++;
    }

    public void ResetNavigationNotices()
    {
        BlockedExternalUri = null;
        BlockedNetworkCount = 0;
    }

    public string? SavePrimary(Window? owner)
    {
        ActionFeedback = null;
        string? saved = null;
        try
        {
            saved = target switch
            {
                SingleHtmlPreviewTarget single when resolvedPackageOrFilePath is not null
                    => AttachmentExport.SaveFileAs(resolvedPackageOrFilePath, single.FileName, owner),
                WebArtifactPackagePreviewTarget when parsedArtifact is not null
                    => AttachmentExport.SaveParsedArtifactFolder(parsedArtifact, Title, owner),
                WebArtifactPackagePreviewTarget when materialized is not null
                    => AttachmentExport.SaveMaterializedDirectory(materialized, owner),
                VerifiedDirectoryPreviewTarget when materialized is not null
                    => AttachmentExport.SaveMaterializedDirectory(materialized, owner),
                _ => null
            };
        }
        catch (WebArtifactException exception)
        {
            ActionFeedback = Loc.F("Chat.0348", exception.Message);
            return null;
        }

        if (!string.IsNullOrWhiteSpace(saved))
        {
            ActionFeedback = target.Kind == WebPreviewKind.SingleHtml
                ? Loc.F("Preview.0095", Path.GetFileName(saved))
                : Loc.F("Preview.0096", saved);
        }

        return saved;
    }

    public void CancelPending()
    {
        loadCts?.Cancel();
        loadCts?.Dispose();
        loadCts = null;
    }

    public void CleanupTransientResources()
    {
        cleanedUp = true;
        var dir = transientDirectoryToDelete;
        transientDirectoryToDelete = null;
        materialized = null;
        if (!string.IsNullOrWhiteSpace(dir))
        {
            WebArtifactPackage.TryDeleteTransientDirectory(dir);
        }
    }

    private void ApplyInitialRuntimeProbe()
    {
        var probe = WebPreviewRuntime.Probe();
        IsRuntimeAvailable = probe.IsAvailable;
        RuntimeVersion = probe.Version;
        if (!probe.IsAvailable)
        {
            RuntimeFallbackNotice = probe.UnavailableReason ?? Loc.T("Preview.0097");
            if (CanShowSourceSurface)
            {
                activeTab = WebPreviewTab.Source;
            }
        }
    }

    private async Task LoadSingleHtmlAsync(SingleHtmlPreviewTarget single, CancellationToken token)
    {
        var path = single.Files is null
            ? single.LocalPath
            : await single.Files.EnsureLocalAsync(single.LocalPath).ConfigureAwait(true);
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            throw new WebArtifactException(Loc.T("Preview.0098"));
        }

        resolvedPackageOrFilePath = path;
        var preview = await Task.Run(() => WebArtifactPackage.MaterializeSingleHtml(path, single.FileName), token).ConfigureAwait(true);
        token.ThrowIfCancellationRequested();

        var actualSize = preview.Files.Count > 0 ? preview.Files[0].ByteSize : single.ByteSize;
        ApplyMaterializedPreview(preview, subtitle: $"{single.FileName} · {ComposerAttachmentReader.FormatSize(actualSize)}");
    }

    private async Task LoadTransientHtmlAsync(TransientHtmlPreviewTarget transient, CancellationToken token)
    {
        var previousTransientDir = transientDirectoryToDelete;
        var preview = await Task.Run(
            () => WebArtifactPackage.MaterializeTransientHtmlBytes(transient.Bytes, transient.FileName, transient.MaxBytes),
            token).ConfigureAwait(true);

        if (token.IsCancellationRequested || cleanedUp)
        {
            WebArtifactPackage.TryDeleteTransientDirectory(preview.RootDirectory);
            token.ThrowIfCancellationRequested();
            return;
        }

        transientDirectoryToDelete = preview.RootDirectory;
        if (!string.IsNullOrWhiteSpace(previousTransientDir)
            && !string.Equals(previousTransientDir, preview.RootDirectory, StringComparison.OrdinalIgnoreCase))
        {
            WebArtifactPackage.TryDeleteTransientDirectory(previousTransientDir);
        }

        var subtitle = string.IsNullOrWhiteSpace(transient.DisplayPath)
            ? Loc.F("Preview.0099", transient.FileName, ComposerAttachmentReader.FormatSize(transient.Bytes.LongLength))
            : Loc.F("Preview.0099", transient.DisplayPath, ComposerAttachmentReader.FormatSize(transient.Bytes.LongLength));
        ApplyMaterializedPreview(preview, subtitle);
    }

    private async Task LoadPackageAsync(WebArtifactPackagePreviewTarget package, CancellationToken token)
    {
        var path = package.Files is null
            ? package.LocalPath
            : await package.Files.EnsureLocalAsync(package.LocalPath).ConfigureAwait(true);
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            throw new WebArtifactException(Loc.T("Preview.0100"));
        }

        resolvedPackageOrFilePath = path;
        var (parsed, preview) = await Task.Run(() =>
        {
            var p = WebArtifactPackage.ParseFile(path);
            var m = WebArtifactPackage.MaterializeArtifact(p);
            return (p, m);
        }, token).ConfigureAwait(true);
        token.ThrowIfCancellationRequested();

        parsedArtifact = parsed;
        var subtitle = Loc.F("Preview.0101", parsed.Files.Count, parsed.Entry, ComposerAttachmentReader.FormatSize(parsed.TotalBytes));
        ApplyMaterializedPreview(preview, subtitle);
    }

    private async Task LoadVerifiedDirectoryAsync(VerifiedDirectoryPreviewTarget directory, CancellationToken token)
    {
        var preview = await Task.Run(() => WebArtifactPackage.ValidateExistingDirectory(
            directory.RootDirectory,
            directory.RelativeEntryPath,
            directory.Title,
            directory.Revision,
            directory.ParentRevision), token).ConfigureAwait(true);
        token.ThrowIfCancellationRequested();

        var subtitle = !string.IsNullOrWhiteSpace(directory.Subtitle)
            ? directory.Subtitle!
            : Loc.F("Preview.0102", preview.Files.Count, preview.EntryRelativePath);
        ApplyMaterializedPreview(preview, subtitle);
    }

    private void ApplyMaterializedPreview(MaterializedWebPreview preview, string subtitle)
    {
        materialized = preview;
        currentEntryRelativePath = preview.EntryRelativePath;
        Title = preview.Title;
        RevisionBadge = preview.Revision is { Length: >= 8 } rev ? $"v{rev[..8]}" : preview.Revision;
        SubtitleText = subtitle;
        Files = preview.Files;
        SelectedFile = preview.Files.FirstOrDefault(f => string.Equals(f.RelativePath, preview.EntryRelativePath, StringComparison.Ordinal))
            ?? preview.Files.FirstOrDefault();
    }

    private void LoadSelectedFileSource()
    {
        if (SelectedFile is null)
        {
            SourceText = string.Empty;
            SourceNotice = null;
            SourceSummaryText = string.Empty;
            return;
        }

        var (text, notice) = WebArtifactPackage.ReadSourceForDisplay(SelectedFile.FullPath);
        SourceText = text ?? string.Empty;
        SourceNotice = notice;
        if (text is not null)
        {
            var lines = text.Length == 0 ? 0 : text.Count(ch => ch == '\n') + 1;
            SourceSummaryText = Loc.F("Chat.0317", SelectedFile.RelativePath, lines, SelectedFile.SizeText);
        }
        else
        {
            SourceSummaryText = $"{SelectedFile.RelativePath} · {SelectedFile.SizeText}";
        }
    }

    private void ToggleInteractiveMode()
    {
        if (!CanToggleInteractive) return;
        IsInteractiveMode = !IsInteractiveMode;
        ActionFeedback = IsInteractiveMode
            ? Loc.T("Preview.0103")
            : Loc.T("Preview.0104");
        if (ShowWebViewSurface)
        {
            PreviewReloadRequested?.Invoke();
        }
    }

    private void CopySource()
    {
        if (string.IsNullOrEmpty(SourceText)) return;
        if (ClipboardText.TrySet(SourceText))
        {
            ActionFeedback = SelectedFile is null ? Loc.T("Chat.0312") : Loc.F("Chat.0313", SelectedFile.RelativePath);
        }
    }

    private void OpenExternal()
    {
        if (!CanOpenExternal || resolvedPackageOrFilePath is null) return;
        WorkspaceIndex.OpenWithDefaultApp(resolvedPackageOrFilePath);
    }

    private void OpenBlockedUri()
    {
        if (!WebPreviewRuntime.IsSafeExternalHttpUri(BlockedExternalUri, out var uri) || uri is null) return;
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            BlockedExternalUri = null;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            ActionFeedback = Loc.T("Preview.0105");
        }
    }

    private void CopyBlockedUri()
    {
        if (string.IsNullOrWhiteSpace(BlockedExternalUri)) return;
        if (ClipboardText.TrySet(BlockedExternalUri))
        {
            ActionFeedback = Loc.T("Preview.0106");
        }
    }

    private void NotifyTabProperties()
    {
        OnPropertyChanged(nameof(ActiveTab));
        OnPropertyChanged(nameof(IsPreviewTab));
        OnPropertyChanged(nameof(IsSourceTab));
        OnPropertyChanged(nameof(ShowWebViewSurface));
        OnPropertyChanged(nameof(ShowSourceSurface));
    }

    private static void RaiseCommandStates() => CommandManager.InvalidateRequerySuggested();
}
