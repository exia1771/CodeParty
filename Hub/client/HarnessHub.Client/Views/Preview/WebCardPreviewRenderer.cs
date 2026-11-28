using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using Microsoft.Web.WebView2.Core;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Preview;

/// <summary>Result of capturing an isolated static preview image for a chat web card.</summary>
public sealed record WebCardSnapshotResult(
    BitmapSource? Image,
    bool RuntimeUnavailable = false,
    string? ErrorMessage = null);

/// <summary>Test seam allowing synthetic card preview rendering without spawning a native WebView2 host.</summary>
internal interface IWebCardSnapshotRenderer
{
    Task<WebCardSnapshotResult> RenderAsync(MaterializedWebPreview preview, string cacheKey, CancellationToken cancellationToken);
}

/// <summary>
/// Bounded, lazy, single-concurrency static snapshot renderer and cache for inline chat HTML / <c>.hhweb</c> cards.
/// Uses at most ONE shared offscreen <see cref="CoreWebView2Controller"/> hosted on a non-activating hidden
/// <see cref="HwndSource"/> (never one WebView2 HWND per chat message), enforces strict static isolation
/// (<c>IsScriptEnabled = false</c>, external network/navigation blocked, unique per-render virtual host),
/// caches frozen bitmaps in a bounded LRU memory cache + content-addressed disk PNG cache, and auto-disposes
/// the shared host when idle.
/// </summary>
public static class WebCardPreviewRenderer
{
    public const int CaptureWidth = 920;
    public const int CaptureHeight = 520;
    public const int DefaultMaxMemoryCacheEntries = 24;
    private const int MaxDiskCacheFiles = 120;
    private const int NavigationTimeoutMs = 6000;
    private const int PaintSettleDelayMs = 60;
    private const int IdleDisposeSeconds = 20;

    private const int WsPopup = unchecked((int)0x80000000);
    private const int WsVisible = 0x10000000;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExTransparent = 0x00000020;

    private static readonly object CacheLock = new();
    private static readonly LinkedList<(string Key, BitmapSource Image)> LruList = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, BitmapSource Image)>> LruMap = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim RenderGate = new(1, 1);

    private static HwndSource? hostHwnd;
    private static CoreWebView2Controller? sharedController;
    private static CoreWebView2? sharedCore;
    private static DispatcherTimer? idleTimer;
    private static Dispatcher? hostDispatcher;
    private static bool exitHooked;
    private static string? activeVirtualHost;
    private static long renderSequence;
    private static int activeRenders;
    private static int maxConcurrentObserved;
    private static int totalRenderCalls;
    private static int cancelledRenderCount;

    /// <summary>Test seam: overrides native offscreen WebView2 rendering while preserving cache &amp; concurrency limits.</summary>
    internal static IWebCardSnapshotRenderer? RendererOverride { get; set; }

    /// <summary>Test seam: overrides the bounded in-memory LRU capacity.</summary>
    internal static int? MaxMemoryCacheEntriesOverride { get; set; }

    internal static int ActiveHostCount => sharedController is not null ? 1 : 0;

    internal static int MaxConcurrentRendersObserved => Volatile.Read(ref maxConcurrentObserved);

    internal static int TotalRenderCalls => Volatile.Read(ref totalRenderCalls);

    internal static int CancelledRenderCount => Volatile.Read(ref cancelledRenderCount);

    internal static int MemoryCacheCount
    {
        get
        {
            lock (CacheLock)
            {
                return LruMap.Count;
            }
        }
    }

    /// <summary>Builds a deterministic content-addressed snapshot cache key for a materialized preview.</summary>
    public static string BuildCacheKey(MaterializedWebPreview preview, bool isWebArtifact)
    {
        ArgumentNullException.ThrowIfNull(preview);
        string identity;
        if (isWebArtifact && !string.IsNullOrWhiteSpace(preview.Revision))
        {
            identity = $"hhweb-{preview.Revision}";
        }
        else
        {
            var entrySha = preview.Files
                .FirstOrDefault(f => string.Equals(f.RelativePath, preview.EntryRelativePath, StringComparison.Ordinal))
                ?.Sha256;
            if (string.IsNullOrWhiteSpace(entrySha))
            {
                entrySha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{preview.RootDirectory}|{preview.EntryRelativePath}")));
            }

            identity = $"html-{entrySha}";
        }

        return $"{identity}-{CaptureWidth}x{CaptureHeight}-v1";
    }

    /// <summary>Fast O(1) memory cache lookup for instant scroll-back restoration without touching disk or WebView2.</summary>
    public static bool TryGetMemoryCached(string? cacheKey, out BitmapSource? image)
    {
        image = null;
        if (string.IsNullOrWhiteSpace(cacheKey)) return false;

        lock (CacheLock)
        {
            if (LruMap.TryGetValue(cacheKey, out var node))
            {
                LruList.Remove(node);
                LruList.AddFirst(node);
                image = node.Value.Image;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns a frozen static preview bitmap for <paramref name="preview"/> from the bounded memory LRU,
    /// the isolated disk PNG cache, or the single shared offscreen WebView2 renderer (strictly serialized).
    /// Honors <paramref name="cancellationToken"/> before acquiring the render slot and throughout rendering.
    /// </summary>
    public static async Task<WebCardSnapshotResult> GetOrRenderAsync(
        MaterializedWebPreview preview,
        string cacheKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheKey);

        if (TryGetMemoryCached(cacheKey, out var cached) && cached is not null)
        {
            return new WebCardSnapshotResult(cached);
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Check isolated disk PNG cache before probing or waking WebView2.
        var diskBitmap = await Task.Run(() => TryLoadDiskSnapshot(cacheKey), cancellationToken).ConfigureAwait(false);
        if (diskBitmap is not null)
        {
            StoreMemoryCached(cacheKey, diskBitmap);
            return new WebCardSnapshotResult(diskBitmap);
        }

        if (RendererOverride is null)
        {
            var probe = WebPreviewRuntime.Probe();
            if (!probe.IsAvailable)
            {
                return new WebCardSnapshotResult(
                    null,
                    RuntimeUnavailable: true,
                    ErrorMessage: probe.UnavailableReason ?? Loc.T("Chat.0315"));
            }

            if (WebPreviewRuntime.SkipNativeHostCreationForTests)
            {
                return new WebCardSnapshotResult(
                    null,
                    RuntimeUnavailable: false,
                    ErrorMessage: Loc.T("Preview.0155"));
            }
        }

        var acquired = false;
        try
        {
            await RenderGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            cancellationToken.ThrowIfCancellationRequested();

            // Re-check caches after waiting in queue in case an identical card finished first.
            if (TryGetMemoryCached(cacheKey, out cached) && cached is not null)
            {
                return new WebCardSnapshotResult(cached);
            }

            diskBitmap = await Task.Run(() => TryLoadDiskSnapshot(cacheKey), cancellationToken).ConfigureAwait(false);
            if (diskBitmap is not null)
            {
                StoreMemoryCached(cacheKey, diskBitmap);
                return new WebCardSnapshotResult(diskBitmap);
            }

            var current = Interlocked.Increment(ref activeRenders);
            RecordMaxConcurrency(current);
            Interlocked.Increment(ref totalRenderCalls);
            try
            {
                WebCardSnapshotResult result;
                if (RendererOverride is { } custom)
                {
                    result = await custom.RenderAsync(preview, cacheKey, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    result = await RenderWithOffscreenWebViewAsync(preview, cacheKey, cancellationToken).ConfigureAwait(false);
                }

                if (result.Image is { } bitmap)
                {
                    if (bitmap.CanFreeze && !bitmap.IsFrozen)
                    {
                        bitmap.Freeze();
                    }

                    StoreMemoryCached(cacheKey, bitmap);
                }

                return result;
            }
            finally
            {
                Interlocked.Decrement(ref activeRenders);
            }
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref cancelledRenderCount);
            throw;
        }
        finally
        {
            if (acquired)
            {
                RenderGate.Release();
            }
        }
    }

    /// <summary>Disposes the shared offscreen WebView2 host immediately (called on app exit or test cleanup).</summary>
    public static void Shutdown()
    {
        var dispatcher = hostDispatcher ?? Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            DisposeControllerUnsafe();
            return;
        }

        if (dispatcher.CheckAccess())
        {
            DisposeControllerUnsafe();
        }
        else
        {
            try
            {
                dispatcher.Invoke(DisposeControllerUnsafe);
            }
            catch (Exception exception) when (exception is TaskCanceledException or OperationCanceledException or InvalidOperationException)
            {
            }
        }
    }

    /// <summary>Test helper: tears down offscreen host, clears LRU memory cache and resets diagnostic counters.</summary>
    internal static void ResetForTests()
    {
        Shutdown();
        lock (CacheLock)
        {
            LruList.Clear();
            LruMap.Clear();
        }

        Interlocked.Exchange(ref maxConcurrentObserved, 0);
        Interlocked.Exchange(ref totalRenderCalls, 0);
        Interlocked.Exchange(ref cancelledRenderCount, 0);
    }

    private static async Task<WebCardSnapshotResult> RenderWithOffscreenWebViewAsync(
        MaterializedWebPreview preview,
        string cacheKey,
        CancellationToken cancellationToken)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return new WebCardSnapshotResult(null, ErrorMessage: Loc.T("Preview.0156"));
        }

        byte[]? pngBytes;
        string? error;
        bool runtimeUnavailable;
        try
        {
            (pngBytes, runtimeUnavailable, error) = await dispatcher
                .InvokeAsync(() => RenderOnUiThreadAsync(preview, cancellationToken))
                .Task.Unwrap()
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new WebCardSnapshotResult(null, ErrorMessage: Loc.F("Preview.0157", exception.GetType().Name));
        }

        if (pngBytes is null || pngBytes.Length == 0)
        {
            return new WebCardSnapshotResult(null, runtimeUnavailable, error ?? Loc.T("Preview.0158"));
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Persist PNG to isolated snapshot cache and decode a frozen BitmapSource off the UI thread.
        var bitmap = await Task.Run(() =>
        {
            TrySaveDiskSnapshot(cacheKey, pngBytes);
            return DecodeFrozenPng(pngBytes);
        }, cancellationToken).ConfigureAwait(false);

        return bitmap is not null
            ? new WebCardSnapshotResult(bitmap)
            : new WebCardSnapshotResult(null, ErrorMessage: Loc.T("Preview.0159"));
    }

    private static async Task<(byte[]? PngBytes, bool RuntimeUnavailable, string? Error)> RenderOnUiThreadAsync(
        MaterializedWebPreview preview,
        CancellationToken cancellationToken)
    {
        StopIdleTimer();
        var (core, runtimeUnavailable, initError) = await EnsureControllerOnUiThreadAsync().ConfigureAwait(true);
        if (core is null)
        {
            return (null, runtimeUnavailable, initError);
        }

        var host = $"hhcard-{Interlocked.Increment(ref renderSequence)}.invalid";
        var hostPrefix = $"https://{host}/";
        var entryUri = WebPreviewRuntime.BuildVirtualEntryUri(preview.EntryRelativePath, host);
        ulong? expectedNavigationId = null;
        var navTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnNavStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
        {
            if (args.Uri.StartsWith(hostPrefix, StringComparison.OrdinalIgnoreCase))
            {
                expectedNavigationId ??= args.NavigationId;
            }
        }

        void OnNavCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (expectedNavigationId is { } id && args.NavigationId == id)
            {
                navTcs.TrySetResult(args.IsSuccess);
            }
            else if (expectedNavigationId is null
                     && sharedCore?.Source is { } currentSource
                     && currentSource.StartsWith(hostPrefix, StringComparison.OrdinalIgnoreCase))
            {
                navTcs.TrySetResult(args.IsSuccess);
            }
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(NavigationTimeoutMs);
        using var cancelReg = timeoutCts.Token.Register(() => navTcs.TrySetCanceled(timeoutCts.Token));

        activeVirtualHost = host;
        core.NavigationStarting += OnNavStarting;
        core.NavigationCompleted += OnNavCompleted;
        try
        {
            core.SetVirtualHostNameToFolderMapping(host, preview.RootDirectory, CoreWebView2HostResourceAccessKind.DenyCors);
            core.Navigate(entryUri.AbsoluteUri);

            var succeeded = await navTcs.Task.ConfigureAwait(true);
            if (!succeeded)
            {
                return (null, false, Loc.T("Preview.0160"));
            }

            await Task.Delay(PaintSettleDelayMs, cancellationToken).ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();

            using var stream = new MemoryStream();
            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream).ConfigureAwait(true);
            return (stream.ToArray(), false, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, false, Loc.T("Preview.0161"));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            DisposeControllerUnsafe();
            return (null, false, Loc.F("Preview.0162", exception.GetType().Name));
        }
        finally
        {
            if (sharedCore is not null)
            {
                sharedCore.NavigationStarting -= OnNavStarting;
                sharedCore.NavigationCompleted -= OnNavCompleted;
                try
                {
                    sharedCore.ClearVirtualHostNameToFolderMapping(host);
                    sharedCore.Navigate("about:blank");
                }
                catch (Exception)
                {
                }
            }

            activeVirtualHost = null;
            ScheduleIdleDisposeOnUiThread();
        }
    }

    private static async Task<(CoreWebView2? Core, bool RuntimeUnavailable, string? Error)> EnsureControllerOnUiThreadAsync()
    {
        if (sharedCore is not null && sharedController is not null && hostHwnd is not null && !hostHwnd.IsDisposed)
        {
            return (sharedCore, false, null);
        }

        DisposeControllerUnsafe();

        try
        {
            hostDispatcher = Dispatcher.CurrentDispatcher;
            if (!exitHooked && Application.Current is { } app)
            {
                exitHooked = true;
                app.Exit += (_, _) => DisposeControllerUnsafe();
            }

            var parameters = new HwndSourceParameters("HarnessHubWebCardOffscreenHost")
            {
                WindowStyle = WsPopup | WsVisible,
                ExtendedWindowStyle = WsExToolWindow | WsExNoActivate | WsExTransparent,
                PositionX = -32000,
                PositionY = -32000,
                Width = CaptureWidth,
                Height = CaptureHeight,
                UsesPerPixelOpacity = false
            };
            hostHwnd = new HwndSource(parameters);

            var userDataFolder = WebPreviewRuntime.ResolveUserDataFolder();
            var environment = await CoreWebView2Environment.CreateAsync(browserExecutableFolder: null, userDataFolder: userDataFolder).ConfigureAwait(true);
            if (hostHwnd is null || hostHwnd.IsDisposed)
            {
                return (null, false, Loc.T("Preview.0163"));
            }

            var controller = await environment.CreateCoreWebView2ControllerAsync(hostHwnd.Handle).ConfigureAwait(true);
            controller.Bounds = new Rectangle(0, 0, CaptureWidth, CaptureHeight);
            controller.IsVisible = true;

            var core = controller.CoreWebView2;
            ApplyStrictStaticSettings(core);
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnSharedWebResourceRequested;
            core.NavigationStarting += OnSharedNavigationStarting;
            core.NewWindowRequested += OnSharedNewWindowRequested;
            core.ProcessFailed += OnSharedProcessFailed;

            sharedController = controller;
            sharedCore = core;
            return (core, false, null);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            DisposeControllerUnsafe();
            return (null, true, Loc.T("Preview.0164"));
        }
        catch (Exception exception)
        {
            DisposeControllerUnsafe();
            return (null, false, Loc.F("Preview.0165", exception.GetType().Name));
        }
    }

    private static void ApplyStrictStaticSettings(CoreWebView2 core)
    {
        var settings = core.Settings;
        settings.IsScriptEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.IsWebMessageEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.AreHostObjectsAllowed = false;
        settings.IsStatusBarEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsZoomControlEnabled = false;
    }

    private static void OnSharedWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        var host = activeVirtualHost;
        if (host is not null && WebPreviewRuntime.IsAllowedPreviewUri(args.Request.Uri, host))
        {
            return;
        }

        if (args.Request.Uri.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (sender is CoreWebView2 core)
        {
            args.Response = core.Environment.CreateWebResourceResponse(
                Content: null,
                StatusCode: 403,
                ReasonPhrase: "Blocked by HarnessHub Card Preview Sandbox",
                Headers: "Content-Type: text/plain; charset=utf-8");
        }
    }

    private static void OnSharedNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (args.Uri.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var host = activeVirtualHost;
        if (host is null || !WebPreviewRuntime.IsAllowedPreviewUri(args.Uri, host))
        {
            args.Cancel = true;
        }
    }

    private static void OnSharedNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;
    }

    private static void OnSharedProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs args)
    {
        if (args.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited
            or CoreWebView2ProcessFailedKind.RenderProcessExited)
        {
            DisposeControllerUnsafe();
        }
    }

    private static void ScheduleIdleDisposeOnUiThread()
    {
        if (hostDispatcher is null || hostDispatcher.HasShutdownStarted) return;
        idleTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(IdleDisposeSeconds), DispatcherPriority.Background, (_, _) =>
        {
            if (Volatile.Read(ref activeRenders) == 0)
            {
                DisposeControllerUnsafe();
            }
        }, hostDispatcher);
        idleTimer.Stop();
        idleTimer.Start();
    }

    private static void StopIdleTimer()
    {
        idleTimer?.Stop();
    }

    private static void DisposeControllerUnsafe()
    {
        try { idleTimer?.Stop(); } catch (Exception) { }
        idleTimer = null;

        if (sharedCore is { } core)
        {
            try
            {
                core.WebResourceRequested -= OnSharedWebResourceRequested;
                core.NavigationStarting -= OnSharedNavigationStarting;
                core.NewWindowRequested -= OnSharedNewWindowRequested;
                core.ProcessFailed -= OnSharedProcessFailed;
            }
            catch (Exception)
            {
            }
        }

        sharedCore = null;

        if (sharedController is { } controller)
        {
            try { controller.Close(); } catch (Exception) { }
        }

        sharedController = null;

        if (hostHwnd is { } hwnd)
        {
            try { hwnd.Dispose(); } catch (Exception) { }
        }

        hostHwnd = null;
        activeVirtualHost = null;
    }

    private static void StoreMemoryCached(string cacheKey, BitmapSource bitmap)
    {
        var capacity = Math.Max(1, MaxMemoryCacheEntriesOverride ?? DefaultMaxMemoryCacheEntries);
        lock (CacheLock)
        {
            if (LruMap.TryGetValue(cacheKey, out var existing))
            {
                LruList.Remove(existing);
                LruMap.Remove(cacheKey);
            }

            var node = LruList.AddFirst((cacheKey, bitmap));
            LruMap[cacheKey] = node;
            while (LruMap.Count > capacity && LruList.Last is { } oldest)
            {
                LruList.RemoveLast();
                LruMap.Remove(oldest.Value.Key);
            }
        }
    }

    private static string ResolveSnapshotDirectory()
    {
        var dir = Path.GetFullPath(Path.Combine(WebArtifactPackage.ResolvePreviewCacheRoot(), "snapshots"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string SnapshotFilePath(string cacheKey)
    {
        var safe = new string(cacheKey.Where(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_').ToArray());
        if (string.IsNullOrWhiteSpace(safe)) safe = "snapshot";
        return Path.Combine(ResolveSnapshotDirectory(), safe + ".png");
    }

    private static BitmapSource? TryLoadDiskSnapshot(string cacheKey)
    {
        try
        {
            var path = SnapshotFilePath(cacheKey);
            if (!File.Exists(path)) return null;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
            var bytes = File.ReadAllBytes(path);
            return bytes.Length > 0 ? DecodeFrozenPng(bytes) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static void TrySaveDiskSnapshot(string cacheKey, byte[] pngBytes)
    {
        try
        {
            var path = SnapshotFilePath(cacheKey);
            var tempPath = path + $".tmp.{Guid.NewGuid():N}";
            File.WriteAllBytes(tempPath, pngBytes);
            File.Move(tempPath, path, overwrite: true);
            TrimDiskCacheBestEffort(Path.GetDirectoryName(path)!);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TrimDiskCacheBestEffort(string directory)
    {
        try
        {
            var files = new DirectoryInfo(directory).GetFiles("*.png");
            if (files.Length <= MaxDiskCacheFiles) return;
            foreach (var stale in files.OrderBy(f => f.LastWriteTimeUtc).Take(files.Length - MaxDiskCacheFiles))
            {
                try { stale.Delete(); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static BitmapSource? DecodeFrozenPng(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception exception) when (exception is IOException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static void RecordMaxConcurrency(int observed)
    {
        while (true)
        {
            var current = Volatile.Read(ref maxConcurrentObserved);
            if (observed <= current) return;
            if (Interlocked.CompareExchange(ref maxConcurrentObserved, observed, current) == current) return;
        }
    }
}
