using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Views.Preview;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// One image, HTML/web-artifact card, or ordinary file under a message bubble. Images show a thumbnail (decoded off the
/// Dispatcher); HTML and <c>.hhweb</c> web artifacts render as lightweight preview cards that open the standalone
/// <c>WebPreviewWindow</c>; other files open with the default program. Every attachment supports Save As.
/// </summary>
public sealed class MessageAttachmentViewModel : ObservableObject
{
    /// <summary>Upper display budget for a message image; the bubble's own width can make it narrower.</summary>
    public const double DisplayWidthBudget = 760;
    public const double DisplayHeightBudget = 800;

    /// <summary>Decode previews at 2× the DIP budget so a 200% window does not upscale them again.</summary>
    public const int DecodeScale = 2;

    private ImageSource? thumbnail;
    private bool thumbnailFailed;
    private bool loadStarted;
    private bool webMetadataStarted;
    private string? webTitle;
    private string? webRevisionShort;
    private int? webFileCount;
    private string? webEntry;
    private bool webMetadataInvalid;

    // Inline embedded web card state (lazy on visible attachment, bounded LRU/disk snapshot cache).
    private readonly byte[]? inlineHtmlSourceBytes;
    private readonly string? inlineHtmlSourceSha;
    private readonly HashSet<object> inlineOwners = new(ReferenceEqualityComparer.Instance);
    private CancellationTokenSource? inlineCts;
    private bool isInlineSourceMode;
    private bool isCardExpanded = true;
    private ImageSource? inlinePreviewImage;
    private bool isInlinePreviewLoading;
    private string? inlinePreviewNotice;
    private bool inlineRuntimeUnavailable;
    private string? inlineCacheKey;
    private MaterializedWebPreview? inlineMaterialized;
    private IReadOnlyList<WebPreviewSourceFile> inlineSourceFiles = [];
    private WebPreviewSourceFile? selectedInlineSourceFile;
    private string inlineSourceText = string.Empty;
    private string? inlineSourceNotice;
    private string inlineSourceSummary = string.Empty;
    private bool isInlineSourceLoading;
    private string? inlineCopyFeedback;

    public MessageAttachmentViewModel(string kind, string name, string mediaType, long byteSize, int? width, int? height, string? fullPath, AttachmentFiles? files)
        : this(kind, name, mediaType, byteSize, width, height, fullPath, files, inlineHtmlBytes: null)
    {
    }

    private MessageAttachmentViewModel(
        string kind,
        string name,
        string mediaType,
        long byteSize,
        int? width,
        int? height,
        string? fullPath,
        AttachmentFiles? files,
        byte[]? inlineHtmlBytes)
    {
        inlineHtmlSourceBytes = inlineHtmlBytes;
        inlineHtmlSourceSha = inlineHtmlBytes is null ? null : Convert.ToHexStringLower(SHA256.HashData(inlineHtmlBytes));
        IsImage = kind == "image";
        Name = name;
        MediaType = mediaType;
        ByteSize = byteSize;
        Width = width;
        Height = height;
        FullPath = fullPath;
        Files = files;
        IsWebArtifact = !IsImage && WebArtifactPackage.IsWebArtifactAttachment(name, mediaType);
        IsHtml = !IsImage && !IsWebArtifact && (inlineHtmlBytes is not null || WebArtifactPackage.IsHtmlAttachment(name, mediaType));

        OpenCommand = new RelayCommand(() => _ = OpenAsync(), () => HasContentSource);
        RevealCommand = new RelayCommand(() => _ = RevealAsync(), () => FullPath is not null);
        CopyPathCommand = new RelayCommand(() => Presentation.ClipboardText.TrySet(FullPath!), () => FullPath is not null);
        SaveAsCommand = new RelayCommand(() => _ = SaveAsAsync(null), () => HasContentSource);
        PreviewCommand = new RelayCommand(() => OpenPreview(WebPreviewTab.Preview, null), () => HasContentSource && IsWebPreviewable);
        ViewSourceCommand = new RelayCommand(() => OpenPreview(WebPreviewTab.Source, null), () => HasContentSource && IsWebPreviewable);
        OpenExternalCommand = new RelayCommand(() => _ = OpenExternalAsync(), () => HasContentSource && CanOpenExternal);
        SaveArtifactFolderCommand = new RelayCommand(() => _ = SaveArtifactFolderAsync(null), () => FullPath is not null && IsWebArtifact);
        ShowInlinePreviewCommand = new RelayCommand(SwitchToInlinePreview, () => IsWebPreviewable && CanShowInlinePreview);
        ShowInlineSourceCommand = new RelayCommand(SwitchToInlineSource, () => IsWebPreviewable);
        CopyInlineSourceCommand = new RelayCommand(CopyInlineSource, () => !string.IsNullOrEmpty(InlineSourceText));
        RetryInlinePreviewCommand = new RelayCommand(RetryInlinePreview, () => IsWebPreviewable && HasContentSource);
        ToggleCardCommand = new RelayCommand(() => IsCardExpanded = !IsCardExpanded, () => IsWebPreviewable);
    }

    /// <summary>Creates an in-memory web card ViewModel for a complete fenced <c>```html</c> document (no disk IO at construct time).</summary>
    public static MessageAttachmentViewModel CreateInlineHtmlDocument(string htmlSource, string fileName = "page.html")
    {
        ArgumentNullException.ThrowIfNull(htmlSource);
        var bytes = Encoding.UTF8.GetBytes(htmlSource);
        return new MessageAttachmentViewModel(
            kind: "file",
            name: fileName,
            mediaType: "text/html",
            byteSize: bytes.LongLength,
            width: null,
            height: null,
            fullPath: null,
            files: null,
            inlineHtmlBytes: bytes);
    }

    private bool HasContentSource => FullPath is not null || inlineHtmlSourceBytes is not null;

    public bool IsImage { get; }

    public bool IsHtml { get; }

    public bool IsWebArtifact { get; }

    public bool IsWebPreviewable => IsHtml || IsWebArtifact;

    public bool CanOpenExternal => !IsWebArtifact;

    public string Name { get; }

    public string MediaType { get; }

    public long ByteSize { get; }

    public int? Width { get; }

    public int? Height { get; }

    /// <summary>Where the bytes are (or will be, once fetched) in the client's attachment cache; null when the ref is malformed.</summary>
    public string? FullPath { get; }

    private AttachmentFiles? Files { get; }

    /// <summary>
    /// The composer's thumbnail of a picture the user just sent: shown at once, then replaced by the
    /// bubble-size decode of the same local file (works without the service's attachment folder, e.g. demo).
    /// </summary>
    public ImageSource? Preview
    {
        get => thumbnail;
        init => thumbnail = value;
    }

    public string SizeText => ByteSize switch
    {
        < 1024 => $"{ByteSize} B",
        < 1024 * 1024 => $"{ByteSize / 1024.0:0.#} KB",
        _ => $"{ByteSize / (1024.0 * 1024.0):0.#} MB"
    };

    public string Detail => Width is { } w && Height is { } h ? $"{w} × {h} · {SizeText}" : SizeText;

    public string WebKindBadgeText => Loc.T("Chat.0303");

    public string WebKindIconKind => IsWebArtifact ? "Globe" : "Code";

    public bool IsCardExpanded
    {
        get => isCardExpanded;
        set
        {
            if (SetProperty(ref isCardExpanded, value))
            {
                OnPropertyChanged(nameof(CardToggleText));
            }
        }
    }

    public string CardToggleText => IsCardExpanded ? Loc.T("Chat.0324") : Loc.T("Work.0164");

    public ICommand ToggleCardCommand { get; }

    public bool IsInlineAttached => inlineOwners.Count > 0;

    public bool IsInlinePreviewMode => !isInlineSourceMode;

    public bool IsInlineSourceMode => isInlineSourceMode;

    public WebPreviewTab ActiveInlineTab => isInlineSourceMode ? WebPreviewTab.Source : WebPreviewTab.Preview;

    public bool CanShowInlinePreview => !inlineRuntimeUnavailable || inlinePreviewImage is not null;

    public ImageSource? InlinePreviewImage => inlinePreviewImage;

    public bool HasInlinePreviewImage => inlinePreviewImage is not null;

    public bool IsInlinePreviewLoading => isInlinePreviewLoading;

    public bool ShowInlinePreviewPlaceholder => IsInlinePreviewMode && !HasInlinePreviewImage;

    public string? InlinePreviewNotice => inlinePreviewNotice;

    public bool HasInlinePreviewNotice => !string.IsNullOrWhiteSpace(inlinePreviewNotice);

    public bool InlineRuntimeUnavailable => inlineRuntimeUnavailable;

    public IReadOnlyList<WebPreviewSourceFile> InlineSourceFiles => inlineSourceFiles;

    public bool HasMultipleInlineSourceFiles => inlineSourceFiles.Count > 1;

    public WebPreviewSourceFile? SelectedInlineSourceFile
    {
        get => selectedInlineSourceFile;
        set
        {
            if (SetProperty(ref selectedInlineSourceFile, value))
            {
                inlineCopyFeedback = null;
                OnPropertyChanged(nameof(InlineCopyFeedback));
                OnPropertyChanged(nameof(HasInlineCopyFeedback));
                LoadSelectedInlineSource();
            }
        }
    }

    public string InlineSourceText => inlineSourceText;

    public string? InlineSourceNotice => inlineSourceNotice;

    public bool HasInlineSourceNotice => !string.IsNullOrWhiteSpace(inlineSourceNotice);

    public string InlineSourceSummary => inlineSourceSummary;

    public bool IsInlineSourceLoading => isInlineSourceLoading;

    public string? InlineCopyFeedback => inlineCopyFeedback;

    public bool HasInlineCopyFeedback => !string.IsNullOrWhiteSpace(inlineCopyFeedback);

    /// <summary>Card headline: extracted artifact title / HTML title when cached locally, otherwise the attachment name.</summary>
    public string WebCardTitle
    {
        get
        {
            EnsureLocalWebMetadata();
            return !string.IsNullOrWhiteSpace(webTitle) ? webTitle! : Name;
        }
    }

    public string? WebRevisionText
    {
        get
        {
            EnsureLocalWebMetadata();
            return webRevisionShort;
        }
    }

    public bool HasWebRevision => !string.IsNullOrWhiteSpace(WebRevisionText);

    public string WebCardSubtitle
    {
        get
        {
            EnsureLocalWebMetadata();
            if (IsWebArtifact)
            {
                if (webMetadataInvalid)
                {
                    return Loc.F("Chat.0304", SizeText);
                }

                var parts = new List<string>(4);
                if (!string.IsNullOrWhiteSpace(webRevisionShort)) parts.Add($"v{webRevisionShort}");
                if (webFileCount is > 0) parts.Add(Loc.F("Background.0003", webFileCount));
                if (!string.IsNullOrWhiteSpace(webEntry)) parts.Add(webEntry!);
                parts.Add(SizeText);
                return string.Join(" · ", parts);
            }

            if (!string.IsNullOrWhiteSpace(webTitle) && !string.Equals(webTitle, Name, StringComparison.OrdinalIgnoreCase))
            {
                return $"{Name} · {SizeText}";
            }

            return Loc.F("Chat.0305", SizeText);
        }
    }

    public string Tooltip => !HasContentSource
        ? $"{Name} · {Detail}"
        : IsWebPreviewable
            ? Loc.F("Chat.0306", WebCardTitle, WebCardSubtitle)
            : Loc.F("Chat.0307", Name, Detail, FullPath);

    public string AccessibleName => IsImage
        ? Loc.F("Chat.0308", Name, Detail)
        : IsWebArtifact
            ? Loc.F("Chat.0309", WebCardTitle, WebCardSubtitle)
            : IsHtml
                ? Loc.F("Chat.0310", WebCardTitle, WebCardSubtitle)
                : Loc.F("Chat.0311", Name, Detail);

    /// <summary>
    /// The image's display width/height: source dimensions scaled to fit the message budget, never
    /// upscaled. The surrounding bubble/WrapPanel can constrain it further in a narrow window.
    /// </summary>
    public double DisplayWidth => DisplaySize().Width;

    public double DisplayHeight => DisplaySize().Height;

    public double MaxDisplayWidth => DisplayWidthBudget;

    public double MaxDisplayHeight => DisplayHeightBudget;

    /// <summary>Placeholder box size before the picture arrives, from the stored or decoded dimensions.</summary>
    public double PlaceholderWidth => DisplayWidth;

    public double PlaceholderHeight => DisplayHeight;

    private (double Width, double Height) DisplaySize()
    {
        var w = Width;
        var h = Height;
        if ((w is not > 0 || h is not > 0) && thumbnail is BitmapSource bitmap)
        {
            w = bitmap.PixelWidth;
            h = bitmap.PixelHeight;
        }

        if (w is not > 0 || h is not > 0)
        {
            return (320, 240);
        }

        var scale = Math.Min(1d, Math.Min(DisplayWidthBudget / w.Value, DisplayHeightBudget / h.Value));
        return (Math.Max(1, w.Value * scale), Math.Max(1, h.Value * scale));
    }

    /// <summary>Starts decoding on first read; the UI binds here, so off-screen bubbles never decode.</summary>
    public ImageSource? Thumbnail
    {
        get
        {
            if (!loadStarted && IsImage && FullPath is not null && (Files is not null || thumbnail is not null))
            {
                loadStarted = true;
                _ = LoadAsync();
            }

            return thumbnail;
        }
    }

    public bool HasThumbnail => thumbnail is not null;

    /// <summary>Image that could not be decoded or whose file is gone: show the name instead of an empty box.</summary>
    public bool ThumbnailFailed => thumbnailFailed || (IsImage && (FullPath is null || (Files is null && thumbnail is null)));

    public ICommand OpenCommand { get; }

    public ICommand RevealCommand { get; }

    public ICommand CopyPathCommand { get; }

    public ICommand SaveAsCommand { get; }

    public ICommand PreviewCommand { get; }

    public ICommand ViewSourceCommand { get; }

    public ICommand OpenExternalCommand { get; }

    public ICommand SaveArtifactFolderCommand { get; }

    public ICommand ShowInlinePreviewCommand { get; }

    public ICommand ShowInlineSourceCommand { get; }

    public ICommand CopyInlineSourceCommand { get; }

    public ICommand RetryInlinePreviewCommand { get; }

    /// <summary>
    /// Attaches a visible <see cref="Views.Chat.AttachmentGallery"/> to this web card so isolated preview rendering
    /// or cached bitmap restoration runs lazily only for realized visible chat cards.
    /// </summary>
    public void AttachInlinePreview(object owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (!IsWebPreviewable || !HasContentSource) return;
        inlineOwners.Add(owner);
        EnsureLocalWebMetadata();

        if (isInlineSourceMode)
        {
            if (inlineMaterialized is not null)
            {
                if (string.IsNullOrEmpty(inlineSourceText) && string.IsNullOrEmpty(inlineSourceNotice))
                {
                    LoadSelectedInlineSource();
                }
            }
            else if (!isInlineSourceLoading)
            {
                _ = LoadInlineAsync(renderSnapshot: false);
            }

            return;
        }

        if (inlinePreviewImage is not null) return;
        if (inlineCacheKey is not null && WebCardPreviewRenderer.TryGetMemoryCached(inlineCacheKey, out var cached) && cached is not null)
        {
            ApplyInlinePreviewImage(cached);
            return;
        }

        if (!isInlinePreviewLoading && !inlineRuntimeUnavailable)
        {
            _ = LoadInlineAsync(renderSnapshot: true);
        }
    }

    /// <summary>
    /// Detaches a recycled or scrolled-off <see cref="Views.Chat.AttachmentGallery"/>. Cancels any pending render
    /// and releases strong in-VM references while keeping warm entries in the bounded LRU/disk snapshot cache.
    /// </summary>
    public void DetachInlinePreview(object owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (!inlineOwners.Remove(owner) || inlineOwners.Count > 0) return;

        CancelInlineWork();
        isInlinePreviewLoading = false;
        isInlineSourceLoading = false;
        inlinePreviewImage = null;
        inlineSourceText = string.Empty;
        inlineCopyFeedback = null;
        NotifyInlinePreviewChanged();
        NotifyInlineSourceChanged();
    }

    /// <summary>Builds the reusable <see cref="WebPreviewTarget"/> for this HTML or <c>.hhweb</c> attachment.</summary>
    public WebPreviewTarget? CreateWebPreviewTarget()
    {
        if (!IsWebPreviewable || !HasContentSource) return null;
        if (inlineHtmlSourceBytes is not null)
        {
            var inlineKey = $"fenced-html:{inlineHtmlSourceSha}";
            if (inlineMaterialized is { EntryFullPath: var materializedPath } && File.Exists(materializedPath))
            {
                return new SingleHtmlPreviewTarget(inlineKey, WebCardTitle, Name, materializedPath, null, ByteSize, MediaType);
            }

            return new TransientHtmlPreviewTarget(inlineKey, WebCardTitle, Name, Name, inlineHtmlSourceBytes);
        }

        var key = $"{(IsWebArtifact ? "hhweb" : "html")}:{FullPath!.ToLowerInvariant()}";
        if (IsWebArtifact)
        {
            return new WebArtifactPackagePreviewTarget(key, WebCardTitle, Name, FullPath!, Files, ByteSize);
        }

        return new SingleHtmlPreviewTarget(key, WebCardTitle, Name, FullPath!, Files, ByteSize, MediaType);
    }

    public void OpenPreview(WebPreviewTab initialTab, Window? opener)
    {
        if (CreateWebPreviewTarget() is not { } target) return;
        WebPreviewLauncher.Open(target, new WebPreviewOpenOptions(InitialTab: initialTab), opener);
    }

    public async Task<string?> SaveAsAsync(Window? owner)
    {
        if (await EnsureMaterializedLocalFileAsync().ConfigureAwait(true) is not { } path)
        {
            return null;
        }

        return AttachmentExport.SaveFileAs(path, Name, owner);
    }

    public async Task<string?> SaveArtifactFolderAsync(Window? owner)
    {
        if (!IsWebArtifact || await LocalFileAsync().ConfigureAwait(true) is not { } path)
        {
            return null;
        }

        try
        {
            return AttachmentExport.SaveArtifactFolder(path, WebCardTitle, owner);
        }
        catch (WebArtifactException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads lightweight title/revision metadata only when the file is already present locally on disk;
    /// never triggers speculative network downloads while scrolling chat history.
    /// </summary>
    private void EnsureLocalWebMetadata()
    {
        if (webMetadataStarted || !IsWebPreviewable || FullPath is null || !File.Exists(FullPath))
        {
            return;
        }

        webMetadataStarted = true;
        _ = LoadLocalWebMetadataAsync(FullPath);
    }

    private async Task LoadLocalWebMetadataAsync(string path)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (IsWebArtifact)
        {
            var result = await Task.Run(() =>
            {
                try
                {
                    return (Summary: WebArtifactPackage.ParseFile(path).Summary, Invalid: false);
                }
                catch (Exception exception) when (exception is WebArtifactException or IOException or UnauthorizedAccessException)
                {
                    return (Summary: (WebArtifactSummary?)null, Invalid: true);
                }
            }).ConfigureAwait(false);

            void ApplyArtifact()
            {
                if (result.Summary is { } summary)
                {
                    webTitle = summary.Title;
                    webRevisionShort = summary.ShortRevision;
                    webFileCount = summary.FileCount;
                    webEntry = summary.Entry;
                    webMetadataInvalid = false;
                }
                else
                {
                    webMetadataInvalid = result.Invalid;
                }

                NotifyWebMetadataChanged();
            }

            if (dispatcher is not null && !dispatcher.CheckAccess())
            {
                _ = dispatcher.BeginInvoke(ApplyArtifact);
            }
            else
            {
                ApplyArtifact();
            }
        }
        else if (IsHtml)
        {
            var title = await Task.Run(() => WebArtifactPackage.TryExtractHtmlTitleFromFile(path)).ConfigureAwait(false);

            void ApplyHtml()
            {
                if (!string.IsNullOrWhiteSpace(title))
                {
                    webTitle = title;
                }

                NotifyWebMetadataChanged();
            }

            if (dispatcher is not null && !dispatcher.CheckAccess())
            {
                _ = dispatcher.BeginInvoke(ApplyHtml);
            }
            else
            {
                ApplyHtml();
            }
        }
    }

    private void NotifyWebMetadataChanged()
    {
        OnPropertyChanged(nameof(WebCardTitle));
        OnPropertyChanged(nameof(WebRevisionText));
        OnPropertyChanged(nameof(HasWebRevision));
        OnPropertyChanged(nameof(WebCardSubtitle));
        OnPropertyChanged(nameof(Tooltip));
        OnPropertyChanged(nameof(AccessibleName));
    }

    private void SwitchToInlinePreview()
    {
        if (!IsWebPreviewable || !CanShowInlinePreview) return;
        isInlineSourceMode = false;
        inlineCopyFeedback = null;
        NotifyInlineModeChanged();

        if (inlinePreviewImage is not null) return;
        if (inlineCacheKey is not null && WebCardPreviewRenderer.TryGetMemoryCached(inlineCacheKey, out var cached) && cached is not null)
        {
            ApplyInlinePreviewImage(cached);
            return;
        }

        if (HasContentSource)
        {
            _ = LoadInlineAsync(renderSnapshot: true);
        }
    }

    private void SwitchToInlineSource()
    {
        if (!IsWebPreviewable) return;
        isInlineSourceMode = true;
        inlineCopyFeedback = null;
        NotifyInlineModeChanged();

        if (inlineMaterialized is not null)
        {
            if (string.IsNullOrEmpty(inlineSourceText) && string.IsNullOrEmpty(inlineSourceNotice))
            {
                LoadSelectedInlineSource();
            }

            return;
        }

        if (HasContentSource)
        {
            _ = LoadInlineAsync(renderSnapshot: false);
        }
    }

    private void RetryInlinePreview()
    {
        if (!IsWebPreviewable || !HasContentSource) return;
        inlineRuntimeUnavailable = false;
        inlinePreviewNotice = null;
        isInlineSourceMode = false;
        NotifyInlineModeChanged();
        NotifyInlinePreviewChanged();
        _ = LoadInlineAsync(renderSnapshot: true);
    }

    private void CopyInlineSource()
    {
        if (string.IsNullOrEmpty(inlineSourceText)) return;
        if (Presentation.ClipboardText.TrySet(inlineSourceText))
        {
            inlineCopyFeedback = selectedInlineSourceFile is null ? Loc.T("Chat.0312") : Loc.F("Chat.0313", selectedInlineSourceFile.RelativePath);
            OnPropertyChanged(nameof(InlineCopyFeedback));
            OnPropertyChanged(nameof(HasInlineCopyFeedback));
        }
    }

    private void CancelInlineWork()
    {
        inlineCts?.Cancel();
        inlineCts?.Dispose();
        inlineCts = null;
    }

    private async Task LoadInlineAsync(bool renderSnapshot)
    {
        CancelInlineWork();
        var cts = new CancellationTokenSource();
        inlineCts = cts;
        var token = cts.Token;

        RunOnUi(() =>
        {
            if (!ReferenceEquals(inlineCts, cts)) return;
            isInlinePreviewLoading = renderSnapshot;
            isInlineSourceLoading = !renderSnapshot;
            if (renderSnapshot) inlinePreviewNotice = null;
            NotifyInlinePreviewChanged();
            NotifyInlineSourceChanged();
        });

        try
        {
            (MaterializedWebPreview Materialized, string CacheKey, WebArtifactSummary? Summary) prepared;
            if (inlineHtmlSourceBytes is not null)
            {
                prepared = await Task.Run(() =>
                {
                    var singlePreview = WebArtifactPackage.MaterializeSingleHtmlBytes(inlineHtmlSourceBytes, Name);
                    return (singlePreview, WebCardPreviewRenderer.BuildCacheKey(singlePreview, isWebArtifact: false), (WebArtifactSummary?)null);
                }, token).ConfigureAwait(false);
            }
            else
            {
                var path = await LocalFileAsync().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    throw new WebArtifactException(Loc.T("Chat.0314"));
                }

                prepared = await Task.Run(() =>
                {
                    if (IsWebArtifact)
                    {
                        var parsed = WebArtifactPackage.ParseFile(path);
                        var preview = WebArtifactPackage.MaterializeArtifact(parsed);
                        return (preview, WebCardPreviewRenderer.BuildCacheKey(preview, isWebArtifact: true), (WebArtifactSummary?)parsed.Summary);
                    }

                    var singlePreview = WebArtifactPackage.MaterializeSingleHtml(path, Name);
                    return (singlePreview, WebCardPreviewRenderer.BuildCacheKey(singlePreview, isWebArtifact: false), (WebArtifactSummary?)null);
                }, token).ConfigureAwait(false);
            }

            var (materialized, cacheKey, summary) = prepared;
            token.ThrowIfCancellationRequested();

            RunOnUi(() =>
            {
                if (!ReferenceEquals(inlineCts, cts) || token.IsCancellationRequested) return;
                inlineMaterialized = materialized;
                inlineCacheKey = cacheKey;
                inlineSourceFiles = materialized.Files;
                selectedInlineSourceFile = materialized.Files.FirstOrDefault(f => string.Equals(f.RelativePath, materialized.EntryRelativePath, StringComparison.Ordinal))
                    ?? materialized.Files.FirstOrDefault();

                if (summary is not null)
                {
                    webTitle = summary.Title;
                    webRevisionShort = summary.ShortRevision;
                    webFileCount = summary.FileCount;
                    webEntry = summary.Entry;
                    webMetadataInvalid = false;
                    NotifyWebMetadataChanged();
                }
                else if (!string.IsNullOrWhiteSpace(materialized.Title))
                {
                    webTitle = materialized.Title;
                    NotifyWebMetadataChanged();
                }

                OnPropertyChanged(nameof(InlineSourceFiles));
                OnPropertyChanged(nameof(HasMultipleInlineSourceFiles));
                OnPropertyChanged(nameof(SelectedInlineSourceFile));

                if (!renderSnapshot || isInlineSourceMode)
                {
                    LoadSelectedInlineSource();
                }
            });

            if (!renderSnapshot || isInlineSourceMode)
            {
                return;
            }

            var snapshot = await WebCardPreviewRenderer.GetOrRenderAsync(materialized, cacheKey, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            RunOnUi(() =>
            {
                if (!ReferenceEquals(inlineCts, cts) || token.IsCancellationRequested) return;
                if (snapshot.Image is not null)
                {
                    ApplyInlinePreviewImage(snapshot.Image);
                }
                else if (snapshot.RuntimeUnavailable)
                {
                    inlineRuntimeUnavailable = true;
                    inlinePreviewNotice = snapshot.ErrorMessage ?? Loc.T("Chat.0315");
                    isInlineSourceMode = true;
                    LoadSelectedInlineSource();
                    NotifyInlineModeChanged();
                    NotifyInlinePreviewChanged();
                }
                else
                {
                    inlinePreviewNotice = snapshot.ErrorMessage ?? Loc.T("Chat.0316");
                    NotifyInlinePreviewChanged();
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is WebArtifactException or IOException or UnauthorizedAccessException)
        {
            RunOnUi(() =>
            {
                if (!ReferenceEquals(inlineCts, cts)) return;
                if (IsWebArtifact)
                {
                    webMetadataInvalid = true;
                    NotifyWebMetadataChanged();
                }

                inlinePreviewNotice = exception.Message;
                inlineSourceNotice = exception.Message;
                inlineSourceText = string.Empty;
                NotifyInlinePreviewChanged();
                NotifyInlineSourceChanged();
            });
        }
        finally
        {
            RunOnUi(() =>
            {
                if (!ReferenceEquals(inlineCts, cts)) return;
                isInlinePreviewLoading = false;
                isInlineSourceLoading = false;
                NotifyInlinePreviewChanged();
                NotifyInlineSourceChanged();
                CommandManager.InvalidateRequerySuggested();
            });
        }
    }

    private void LoadSelectedInlineSource()
    {
        if (selectedInlineSourceFile is null)
        {
            inlineSourceText = string.Empty;
            inlineSourceNotice = null;
            inlineSourceSummary = string.Empty;
            NotifyInlineSourceChanged();
            return;
        }

        var (text, notice) = WebArtifactPackage.ReadSourceForDisplay(selectedInlineSourceFile.FullPath);
        inlineSourceText = text ?? string.Empty;
        inlineSourceNotice = notice;
        if (text is not null)
        {
            var lines = text.Length == 0 ? 0 : text.Count(ch => ch == '\n') + 1;
            inlineSourceSummary = Loc.F("Chat.0317", selectedInlineSourceFile.RelativePath, lines, selectedInlineSourceFile.SizeText);
        }
        else
        {
            inlineSourceSummary = $"{selectedInlineSourceFile.RelativePath} · {selectedInlineSourceFile.SizeText}";
        }

        NotifyInlineSourceChanged();
        CommandManager.InvalidateRequerySuggested();
    }

    private void ApplyInlinePreviewImage(BitmapSource image)
    {
        inlinePreviewImage = image;
        inlinePreviewNotice = null;
        inlineRuntimeUnavailable = false;
        isInlinePreviewLoading = false;
        NotifyInlineModeChanged();
        NotifyInlinePreviewChanged();
    }

    private void NotifyInlineModeChanged()
    {
        OnPropertyChanged(nameof(IsInlinePreviewMode));
        OnPropertyChanged(nameof(IsInlineSourceMode));
        OnPropertyChanged(nameof(ActiveInlineTab));
        OnPropertyChanged(nameof(CanShowInlinePreview));
        OnPropertyChanged(nameof(ShowInlinePreviewPlaceholder));
        OnPropertyChanged(nameof(InlineCopyFeedback));
        OnPropertyChanged(nameof(HasInlineCopyFeedback));
        CommandManager.InvalidateRequerySuggested();
    }

    private void NotifyInlinePreviewChanged()
    {
        OnPropertyChanged(nameof(InlinePreviewImage));
        OnPropertyChanged(nameof(HasInlinePreviewImage));
        OnPropertyChanged(nameof(IsInlinePreviewLoading));
        OnPropertyChanged(nameof(ShowInlinePreviewPlaceholder));
        OnPropertyChanged(nameof(InlinePreviewNotice));
        OnPropertyChanged(nameof(HasInlinePreviewNotice));
        OnPropertyChanged(nameof(InlineRuntimeUnavailable));
        OnPropertyChanged(nameof(CanShowInlinePreview));
    }

    private void NotifyInlineSourceChanged()
    {
        OnPropertyChanged(nameof(InlineSourceText));
        OnPropertyChanged(nameof(InlineSourceNotice));
        OnPropertyChanged(nameof(HasInlineSourceNotice));
        OnPropertyChanged(nameof(InlineSourceSummary));
        OnPropertyChanged(nameof(IsInlineSourceLoading));
        OnPropertyChanged(nameof(InlineCopyFeedback));
        OnPropertyChanged(nameof(HasInlineCopyFeedback));
    }

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(action);
        }
        else
        {
            action();
        }
    }

    private async Task LoadAsync()
    {
        var image = await (Files is not null
                ? Files.LoadImageAsync(FullPath!, (int)DisplayWidthBudget * DecodeScale, (int)DisplayHeightBudget * DecodeScale)
                : AttachmentFiles.LoadLocalImageAsync(FullPath!, (int)DisplayWidthBudget * DecodeScale, (int)DisplayHeightBudget * DecodeScale))
            .ConfigureAwait(true);
        // A local file that went away keeps the preview the composer already had.
        thumbnail = image ?? thumbnail;
        thumbnailFailed = thumbnail is null;
        OnPropertyChanged(nameof(Thumbnail));
        OnPropertyChanged(nameof(HasThumbnail));
        OnPropertyChanged(nameof(ThumbnailFailed));
        OnPropertyChanged(nameof(DisplayWidth));
        OnPropertyChanged(nameof(DisplayHeight));
        OnPropertyChanged(nameof(PlaceholderWidth));
        OnPropertyChanged(nameof(PlaceholderHeight));
    }

    /// <summary>The service's copy is fetched into the client cache first (it may live on another machine).</summary>
    private async Task OpenAsync()
    {
        if (IsWebPreviewable)
        {
            OpenPreview(WebPreviewTab.Preview, null);
            return;
        }

        if (await LocalFileAsync().ConfigureAwait(true) is { } path)
        {
            WorkspaceIndex.OpenWithDefaultApp(path);
        }
    }

    private async Task OpenExternalAsync()
    {
        if (!CanOpenExternal) return;
        if (await EnsureMaterializedLocalFileAsync().ConfigureAwait(true) is { } path)
        {
            WorkspaceIndex.OpenWithDefaultApp(path);
        }
    }

    private async Task RevealAsync()
    {
        if (await LocalFileAsync().ConfigureAwait(true) is { } path)
        {
            WorkspaceIndex.RevealInExplorer(path);
        }
    }

    private async Task<string?> EnsureMaterializedLocalFileAsync()
    {
        if (inlineHtmlSourceBytes is not null)
        {
            if (inlineMaterialized is { EntryFullPath: var existing } && File.Exists(existing))
            {
                return existing;
            }

            try
            {
                var preview = await Task.Run(() => WebArtifactPackage.MaterializeSingleHtmlBytes(inlineHtmlSourceBytes, Name)).ConfigureAwait(true);
                inlineMaterialized ??= preview;
                return preview.EntryFullPath;
            }
            catch (Exception exception) when (exception is WebArtifactException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        return await LocalFileAsync().ConfigureAwait(true);
    }

    private async Task<string?> LocalFileAsync()
    {
        if (FullPath is null)
        {
            return null;
        }

        return Files is null ? FullPath : await Files.EnsureLocalAsync(FullPath).ConfigureAwait(true);
    }
}
