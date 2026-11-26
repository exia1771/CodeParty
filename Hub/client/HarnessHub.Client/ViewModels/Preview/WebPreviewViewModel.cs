using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.Views.Preview;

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
        ? $"{Title} - 网页预览"
        : $"{Title} ({RevisionBadge}) - 网页预览";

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

    public string SecurityModeLabel => IsInteractiveMode ? "交互模式（本作品脚本）" : "静态隔离（禁脚本）";

    public string SecurityModeButtonText => IsInteractiveMode ? "交互模式" : "静态隔离";

    public string SecurityModeTooltip => IsInteractiveMode
        ? "当前仅允许本作品运行本地脚本，外部网络请求与新窗口跳转仍受拦截。点击切回静态隔离。"
        : "默认静态隔离：禁用脚本与外部网络请求。点击可针对当前作品切换为本地交互模式。";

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
        ? $"已拦截外部跳转：{BlockedExternalUri}"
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

    public string BlockedNetworkBadgeText => BlockedNetworkCount > 0 ? $"已拦截 {BlockedNetworkCount} 项外连" : string.Empty;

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

    public string SavePrimaryLabel => target.Kind == WebPreviewKind.SingleHtml ? "另存为" : "另存完整作品";

    public string SavePrimaryTooltip => target.Kind == WebPreviewKind.SingleHtml
        ? "将当前 HTML 文件另存到本地"
        : "将作品内的全部目录和文件完整保存到本地文件夹";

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
            ErrorMessage = $"无法准备预览内容：{exception.Message}";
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
            ? "WebView2 运行时初始化失败，已切换为只读源码查看。"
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
            ActionFeedback = $"保存失败：{exception.Message}";
            return null;
        }

        if (!string.IsNullOrWhiteSpace(saved))
        {
            ActionFeedback = target.Kind == WebPreviewKind.SingleHtml
                ? $"已保存文件：{Path.GetFileName(saved)}"
                : $"已保存完整作品：{saved}";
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
            RuntimeFallbackNotice = probe.UnavailableReason ?? "未检测到 WebView2 运行时，已切换为只读源码查看。";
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
            throw new WebArtifactException("无法获取该 HTML 附件，请确认网络连接或稍后重试。");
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
            ? $"远端只读 · {transient.FileName} · {ComposerAttachmentReader.FormatSize(transient.Bytes.LongLength)}"
            : $"远端只读 · {transient.DisplayPath} · {ComposerAttachmentReader.FormatSize(transient.Bytes.LongLength)}";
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
            throw new WebArtifactException("无法获取该网页作品附件，请确认网络连接或稍后重试。");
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
        var subtitle = $"{parsed.Files.Count} 个文件 · 入口 {parsed.Entry} · {ComposerAttachmentReader.FormatSize(parsed.TotalBytes)}";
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
            : $"{preview.Files.Count} 个文件 · 入口 {preview.EntryRelativePath}";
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
            SourceSummaryText = $"{SelectedFile.RelativePath} · {lines} 行 · {SelectedFile.SizeText}";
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
            ? "已切换为本地交互模式（仅允许当前作品脚本，外部网络仍受拦截）"
            : "已恢复静态隔离模式（脚本与外连均已禁用）";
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
            ActionFeedback = SelectedFile is null ? "已复制源码" : $"已复制 {SelectedFile.RelativePath}";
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
            ActionFeedback = "无法打开默认浏览器";
        }
    }

    private void CopyBlockedUri()
    {
        if (string.IsNullOrWhiteSpace(BlockedExternalUri)) return;
        if (ClipboardText.TrySet(BlockedExternalUri))
        {
            ActionFeedback = "已复制外部链接";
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
