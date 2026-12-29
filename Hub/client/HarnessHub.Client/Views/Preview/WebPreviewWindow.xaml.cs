using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels.Preview;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Preview;

/// <summary>
/// Standalone non-modal preview window for single HTML files, verified <c>.hhweb</c> multi-file web artifacts,
/// pre-verified artifact directories + relative entry paths, and future live Receiver browser sessions.
/// Deduplicates by <see cref="WebPreviewTarget.Key"/>, supports side-by-side windows, enforces static isolation by
/// default, allows per-artifact interactive mode, and degrades gracefully to source view when WebView2 is absent.
/// </summary>
public partial class WebPreviewWindow : Window
{
    private const double NarrowRailThreshold = 680;
    private static readonly Dictionary<string, WebPreviewWindow> windows = new(StringComparer.OrdinalIgnoreCase);

    private readonly WebPreviewViewModel model;
    private WebView2? webView;
    private bool webViewInitializing;
    private bool webViewReady;
    private string? mappedRootDirectory;
    private bool? lastAppliedInteractive;
    private string? lastCompletedUri;
    private bool? lastNavigationSucceeded;
    private int navigationCompletedCount;
    private HwndSource? frameSource;
    private bool frameUpdatePending;
    private bool closed;

    static WebPreviewWindow()
    {
        WebPreviewLauncher.RegisterDefault(static (target, options, opener) => Open(target, options, opener));
    }

    private WebPreviewWindow(WebPreviewTarget target, WebPreviewOpenOptions options, Window? opener, int cascadeIndex)
    {
        InitializeComponent();
        model = new WebPreviewViewModel(target, options);
        DataContext = model;

        WindowMonitor.PlaceIndependentWindow(this, opener, 28 * (cascadeIndex % 6));
        FollowCaller(opener);

        model.PropertyChanged += OnModelPropertyChanged;
        model.PreviewReloadRequested += OnPreviewReloadRequested;

        StateChanged += (_, _) =>
        {
            UpdateCaptionMaximizeButtons();
            ApplyViewportChrome();
            if (WindowState == WindowState.Maximized)
            {
                ScheduleWindowFrame();
            }
        };
        SizeChanged += (_, _) => ApplyResponsiveLayout();
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        PreviewKeyDown += OnPreviewKeyDown;
        Closed += OnWindowClosed;

        UpdateCaptionMaximizeButtons();
        ApplyViewportChrome();
    }

    public WebPreviewViewModel ViewModel => model;

    internal static int OpenCount => windows.Count;

    internal static WebPreviewWindow? FindOpen(string key) =>
        windows.TryGetValue(key, out var window) ? window : null;

    internal bool IsWebViewReadyForTest => webViewReady && webView?.CoreWebView2 is not null;

    internal int NavigationCompletedCountForTest => navigationCompletedCount;

    internal string? LastCompletedUriForTest => lastCompletedUri;

    internal bool? LastNavigationSucceededForTest => lastNavigationSucceeded;

    internal bool? EffectiveScriptEnabledForTest => webView?.CoreWebView2?.Settings.IsScriptEnabled;

    internal async Task<string?> ExecuteScriptForTestAsync(string script)
    {
        if (webView?.CoreWebView2 is not { } core) return null;
        return await core.ExecuteScriptAsync(script);
    }

    /// <summary>Opens a standalone non-modal preview window for <paramref name="target"/> or activates its existing window.</summary>
    public static WebPreviewWindow Open(WebPreviewTarget target, WebPreviewOpenOptions? options = null, Window? opener = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        var resolvedOptions = options ?? new WebPreviewOpenOptions();
        if (windows.TryGetValue(target.Key, out var existing))
        {
            existing.model.ApplyOpenOptions(resolvedOptions);
            existing.FollowCaller(opener);
            OwnedWindowFocus.ActivateAndFocus(existing, opener);
            return existing;
        }

        var window = new WebPreviewWindow(target, resolvedOptions, opener, windows.Count);
        windows[target.Key] = window;
        window.Show();
        OwnedWindowFocus.ActivateAndFocus(window, opener);
        return window;
    }

    // Follow the latest chat's lifetime without coupling the windows' z-order or minimization.
    private void FollowCaller(Window? caller)
    {
        if (caller is not { IsLoaded: true } || ReferenceEquals(caller, this)) return;
        if (OwnedWindowFocus.GetReturnTarget(this) is { } previous) previous.Closed -= OnCallerClosed;
        OwnedWindowFocus.SetReturnTarget(this, caller);
        ShowActivated = caller.ShowActivated;
        caller.Closed += OnCallerClosed;
    }

    private void OnCallerClosed(object? sender, EventArgs args) => Close();

    /// <summary>Closes all currently open preview windows (helper for shutdown or tests).</summary>
    public static void CloseAll()
    {
        foreach (var window in windows.Values.ToArray())
        {
            window.Close();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel)
        {
            OwnedWindowFocus.ReturnToOwner(this);
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        frameSource = PresentationSource.FromVisual(this) as HwndSource;
        frameSource?.AddHook(WndProc);
        if (WindowState == WindowState.Maximized)
        {
            ScheduleWindowFrame();
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg is 0x0047 or 0x001A or 0x007E or 0x02E0) // WM_WINDOWPOSCHANGED, WM_SETTINGCHANGE, WM_DISPLAYCHANGE, WM_DPICHANGED
        {
            if (WindowState == WindowState.Maximized && !closed)
            {
                ScheduleWindowFrame();
            }
        }

        return IntPtr.Zero;
    }

    private void ScheduleWindowFrame()
    {
        if (frameUpdatePending || closed) return;
        frameUpdatePending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            try
            {
                if (closed || WindowState == WindowState.Minimized) return;
                MaximizedWindowFrame.UpdateLegacyGlassFrame(this);
                var margin = WindowState == WindowState.Maximized && frameSource is { } source
                    ? MaximizedWindowFrame.Fit(source)
                    : new Thickness(0);
                if (Behaviors.HubWindowChrome.GetFrameMargin(this) != margin)
                {
                    Behaviors.HubWindowChrome.SetFrameMargin(this, margin);
                }
            }
            finally
            {
                frameUpdatePending = false;
            }
        });
    }

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        ApplyResponsiveLayout();
        ApplyViewportChrome();
        await model.LoadAsync();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape)
        {
            Close();
            args.Handled = true;
            return;
        }

        if (args.Key == Key.F5 || (args.Key == Key.R && Keyboard.Modifiers == ModifierKeys.Control))
        {
            _ = model.RefreshAsync();
            args.Handled = true;
        }
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(WebPreviewViewModel.Viewport) or nameof(WebPreviewViewModel.ViewportFrameWidth))
        {
            ApplyViewportChrome();
        }

        if (args.PropertyName is nameof(WebPreviewViewModel.HasMultipleFiles) or nameof(WebPreviewViewModel.ShowSourceSurface))
        {
            ApplyResponsiveLayout();
        }

        if (args.PropertyName == nameof(WebPreviewViewModel.ShowWebViewSurface))
        {
            UpdateWebViewVisibility();
        }
    }

    private void OnPreviewReloadRequested()
    {
        if (closed || !model.ShowWebViewSurface) return;
        _ = NavigateWebViewAsync();
    }

    private async Task NavigateWebViewAsync()
    {
        if (closed || !model.ShowWebViewSurface || model.Materialized is not { } preview)
        {
            return;
        }

        if (WebPreviewRuntime.SkipNativeHostCreationForTests)
        {
            return;
        }

        try
        {
            if (!await EnsureWebViewInitializedAsync())
            {
                return;
            }

            if (closed || webView?.CoreWebView2 is not { } core || model.Materialized is not { } current)
            {
                return;
            }

            var interactiveChanged = lastAppliedInteractive != model.IsInteractiveMode;
            ApplyCoreSettings(core, model.IsInteractiveMode);
            lastAppliedInteractive = model.IsInteractiveMode;

            if (!string.Equals(mappedRootDirectory, current.RootDirectory, StringComparison.OrdinalIgnoreCase))
            {
                core.SetVirtualHostNameToFolderMapping(
                    WebPreviewRuntime.VirtualHostName,
                    current.RootDirectory,
                    CoreWebView2HostResourceAccessKind.DenyCors);
                mappedRootDirectory = current.RootDirectory;
            }

            model.ResetNavigationNotices();
            var uri = WebPreviewRuntime.BuildVirtualEntryUri(current.EntryRelativePath);
            if (!interactiveChanged && string.Equals(core.Source, uri.AbsoluteUri, StringComparison.Ordinal))
            {
                core.Reload();
            }
            else
            {
                core.Navigate(uri.AbsoluteUri);
            }
        }
        catch (Exception exception)
        {
            if (!closed)
            {
                model.ReportRuntimeInitializationFailure(Loc.F("Preview.0191", exception.GetType().Name));
            }
        }
    }

    private async Task<bool> EnsureWebViewInitializedAsync()
    {
        if (webViewReady && webView?.CoreWebView2 is not null)
        {
            return true;
        }

        if (webViewInitializing)
        {
            return false;
        }

        webViewInitializing = true;
        try
        {
            if (webView is null)
            {
                webView = new WebView2
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch
                };
                WebViewHost.Children.Clear();
                WebViewHost.Children.Add(webView);
            }

            var userDataFolder = WebPreviewRuntime.ResolveUserDataFolder();
            var environment = await CoreWebView2Environment.CreateAsync(browserExecutableFolder: null, userDataFolder: userDataFolder);
            if (closed || webView is null) return false;

            await webView.EnsureCoreWebView2Async(environment);
            if (closed || webView?.CoreWebView2 is not { } core) return false;

            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnWebResourceRequested;
            core.NavigationStarting += OnNavigationStarting;
            core.NavigationCompleted += OnNavigationCompleted;
            core.NewWindowRequested += OnNewWindowRequested;
            core.ProcessFailed += OnWebViewProcessFailed;

            webViewReady = true;
            UpdateWebViewVisibility();
            return true;
        }
        catch (Exception exception)
        {
            DisposeWebView();
            if (!closed)
            {
                model.ReportRuntimeInitializationFailure(Loc.F("Preview.0192", exception.GetType().Name));
            }

            return false;
        }
        finally
        {
            webViewInitializing = false;
        }
    }

    private static void ApplyCoreSettings(CoreWebView2 core, bool interactive)
    {
        var settings = core.Settings;
        settings.IsScriptEnabled = interactive;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.IsWebMessageEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.AreHostObjectsAllowed = false;
        settings.IsStatusBarEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsZoomControlEnabled = true;
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        if (WebPreviewRuntime.IsAllowedPreviewUri(args.Request.Uri))
        {
            return;
        }

        if (sender is CoreWebView2 core)
        {
            args.Response = core.Environment.CreateWebResourceResponse(
                Content: null,
                StatusCode: 403,
                ReasonPhrase: "Blocked by HarnessHub Preview Sandbox",
                Headers: "Content-Type: text/plain; charset=utf-8");
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (!closed) model.ReportBlockedNetworkRequest();
        });
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (WebPreviewRuntime.IsAllowedPreviewUri(args.Uri))
        {
            return;
        }

        args.Cancel = true;
        var blocked = args.Uri;
        Dispatcher.BeginInvoke(() =>
        {
            if (!closed) model.ReportBlockedExternalNavigation(blocked);
        });
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        lastCompletedUri = webView?.CoreWebView2?.Source;
        lastNavigationSucceeded = args.IsSuccess;
        navigationCompletedCount++;
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;
        var blocked = args.Uri;
        Dispatcher.BeginInvoke(() =>
        {
            if (!closed) model.ReportBlockedExternalNavigation(blocked);
        });
    }

    private void OnWebViewProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs args)
    {
        if (args.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited
            or CoreWebView2ProcessFailedKind.RenderProcessExited)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (closed) return;
                DisposeWebView();
                model.ReportRuntimeInitializationFailure(Loc.T("Preview.0193"));
            });
        }
    }

    private void UpdateWebViewVisibility()
    {
        if (webView is null) return;
        webView.Visibility = model.ShowWebViewSurface ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyViewportChrome()
    {
        var normal = WindowState == WindowState.Normal;
        WindowSurface.BorderThickness = normal ? new Thickness(1) : new Thickness(0);
        // Keep WebView2's native HWND inset from the 6px WindowChrome resize edges in normal state so
        // left/right/bottom border drags and corner resizes always hit the parent WPF WindowChrome.
        PreviewSurface.Margin = normal ? new Thickness(6, 0, 6, 6) : new Thickness(0);

        if (model.IsNarrowViewport)
        {
            ViewportFrame.HorizontalAlignment = HorizontalAlignment.Center;
            ViewportFrame.Margin = new Thickness(0, 14, 0, 14);
            ViewportFrame.CornerRadius = new CornerRadius(10);
            ViewportFrame.BorderThickness = new Thickness(1);
        }
        else
        {
            ViewportFrame.HorizontalAlignment = HorizontalAlignment.Stretch;
            ViewportFrame.Margin = new Thickness(0);
            ViewportFrame.CornerRadius = new CornerRadius(0);
            ViewportFrame.BorderThickness = new Thickness(0);
        }
    }

    private void ApplyResponsiveLayout()
    {
        var narrow = ActualWidth > 0 && ActualWidth < NarrowRailThreshold;
        var showRail = model.HasMultipleFiles && !narrow;
        var showCombo = model.HasMultipleFiles && narrow;
        FileRailPanel.Visibility = showRail ? Visibility.Visible : Visibility.Collapsed;
        NarrowFilePickerBar.Visibility = showCombo ? Visibility.Visible : Visibility.Collapsed;
        SubtitleBarText.Visibility = !narrow && model.HasSubtitleText ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateCaptionMaximizeButtons()
    {
        var maximized = WindowState == WindowState.Maximized;
        MaximizeButton.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
        RestoreButton.Visibility = maximized ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSavePrimaryClick(object sender, RoutedEventArgs args) => _ = model.SavePrimary(this);

    private void DisposeWebView()
    {
        if (webView is null) return;
        try
        {
            if (webView.CoreWebView2 is { } core)
            {
                core.WebResourceRequested -= OnWebResourceRequested;
                core.NavigationStarting -= OnNavigationStarting;
                core.NavigationCompleted -= OnNavigationCompleted;
                core.NewWindowRequested -= OnNewWindowRequested;
                core.ProcessFailed -= OnWebViewProcessFailed;
                if (mappedRootDirectory is not null)
                {
                    core.ClearVirtualHostNameToFolderMapping(WebPreviewRuntime.VirtualHostName);
                }
            }

            WebViewHost.Children.Remove(webView);
            webView.Dispose();
        }
        catch (Exception)
        {
        }
        finally
        {
            webView = null;
            webViewReady = false;
            mappedRootDirectory = null;
            lastAppliedInteractive = null;
        }
    }

    private void OnWindowClosed(object? sender, EventArgs args)
    {
        closed = true;
        if (OwnedWindowFocus.GetReturnTarget(this) is { } caller) caller.Closed -= OnCallerClosed;
        frameSource?.RemoveHook(WndProc);
        frameSource = null;
        model.PropertyChanged -= OnModelPropertyChanged;
        model.PreviewReloadRequested -= OnPreviewReloadRequested;
        model.CancelPending();
        DisposeWebView();
        model.CleanupTransientResources();
        windows.Remove(model.Target.Key);
    }
}
