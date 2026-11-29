using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Preview;

/// <summary>Data source abstraction for <see cref="BrowserPreviewWindow"/> (wraps <see cref="ServiceGateway"/> in production).</summary>
internal interface IBrowserPreviewSource
{
    object ScopeIdentity { get; }
    long Generation { get; }
    bool SupportsStreaming => false;
    Task<IReadOnlyList<BrowserPreviewView>> ListAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken);
    Task<BrowserPreviewFrameView?> ReadAsync(Guid projectId, Guid branchId, Guid previewId, long afterSequence, CancellationToken cancellationToken);
    Task<IBrowserPreviewStreamConnection?> ConnectStreamAsync(Guid projectId, Guid branchId, Guid previewId, CancellationToken cancellationToken) =>
        Task.FromResult<IBrowserPreviewStreamConnection?>(null);
}

internal sealed class GatewayBrowserPreviewSource(ServiceGateway gateway) : IBrowserPreviewSource
{
    public object ScopeIdentity => gateway;
    public long Generation => gateway.Generation;
    public bool SupportsStreaming => gateway.SupportsBrowserPreviewStream;

    public Task<IReadOnlyList<BrowserPreviewView>> ListAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken) =>
        gateway.AdminAsync(admin => admin.ListBrowserPreviewsAsync(projectId, branchId, cancellationToken));

    public Task<BrowserPreviewFrameView?> ReadAsync(Guid projectId, Guid branchId, Guid previewId, long afterSequence, CancellationToken cancellationToken) =>
        gateway.AdminAsync(admin => admin.ReadBrowserPreviewAsync(projectId, branchId, previewId, afterSequence, cancellationToken));

    public async Task<IBrowserPreviewStreamConnection?> ConnectStreamAsync(Guid projectId, Guid branchId, Guid previewId, CancellationToken cancellationToken) =>
        gateway.SupportsBrowserPreviewStream
            ? await gateway.ConnectBrowserPreviewStreamAsync(projectId, branchId, previewId, cancellationToken)
            : null;
}

/// <summary>
/// Standalone non-modal read-only observer for live Receiver-managed Browser Use sessions.
/// Supports low-latency WebSocket binary frame streaming with background decoding, UI-thread coalescing,
/// live FPS/resolution/quality settings with persisted preferences, measured received FPS,
/// legacy HTTP snapshot fallback, and non-intrusive auto-popup coordination.
/// </summary>
public partial class BrowserPreviewWindow : Window
{
    private const double NarrowHeaderThreshold = 680;
    private static readonly TimeSpan[] DefaultStreamReconnectDelays =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(20),
        TimeSpan.FromSeconds(30)
    ];
    internal static TimeSpan[]? StreamReconnectDelaysOverride { get; set; }
    private static readonly List<BrowserPreviewWindow> OpenWindows = [];

    private sealed record Option(Guid Id, string Label);
    private sealed record PendingRawFrame(Guid PreviewId, long TransportEpoch, BrowserPreviewFrameHeader Header, byte[] Payload);
    private sealed record PendingDecodedFrame(Guid PreviewId, long TransportEpoch, BrowserPreviewFrameHeader Header, BitmapSource Image);

    private readonly IBrowserPreviewSource source;
    private readonly BrowserPreviewPreferencesStore? preferencesStore;
    private readonly Guid projectId;
    private readonly Guid branchId;
    private readonly long connectionGeneration;
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer timer;
    private readonly DispatcherTimer streamListTimer;
    private readonly DispatcherTimer statusTimer;

    private readonly object decodeGate = new();
    private readonly SemaphoreSlim decodeSignal = new(0, 1);
    private readonly Queue<long> presentedTimestamps = new();
    private readonly HashSet<Guid> observedPreviewIds = [];

    private Option[] options = [];
    private Guid? currentPreview;
    private Guid? preferredPreviewId;
    private string? lastObservedAgentName;
    private string lastObservedAction = "open";
    private long displayedSequence;
    private uint displayedFrameSeq;
    private int displayedWidth;
    private int displayedHeight;
    private bool hadObservedSession;
    private bool isPaused;
    private bool isActualSize;
    private bool isInvalidated;
    private bool refreshing;
    private bool changingSelection;
    private bool syncingSettingsUi;
    private bool closed;

    // Streaming state
    private bool isStreamMode;
    private bool isStreamFallbackToHttp;
    private bool isStreamReconnecting;
    private long transportEpoch;
    private BrowserPreviewStreamState? currentStreamState;
    private CancellationTokenSource? activeStreamCts;
    private IBrowserPreviewStreamConnection? activeStreamConnection;
    private PendingRawFrame? pendingRawFrame;
    private PendingDecodedFrame? pendingDecodedFrame;
    private int uiFrameDispatchScheduled;
    private readonly Task decodeWorker;
    private BrowserPreviewPreferencesStore.Preferences currentPreferences;
    private bool autoPollEnabled = true;

    private BrowserPreviewWindow(
        IBrowserPreviewSource source,
        Guid projectId,
        Guid branchId,
        string conversation,
        Window? owner,
        int cascadeIndex,
        bool activateOnShow,
        Guid? initialPreviewId,
        BrowserPreviewPreferencesStore? preferencesStore)
    {
        InitializeComponent();
        this.source = source;
        this.preferencesStore = preferencesStore ?? BrowserPreviewPreferencesStore.Shared;
        this.projectId = projectId;
        this.branchId = branchId;
        connectionGeneration = source.Generation;
        preferredPreviewId = initialPreviewId;
        currentPreferences = (this.preferencesStore?.Current ?? new()).Normalize();

        Title = $"Browser Use · {conversation}";
        ConversationText.Text = conversation;
        StatusText.Text = Loc.T("Preview.0124");

        if (owner is { IsLoaded: true })
        {
            Owner = owner;
            ShowActivated = activateOnShow && owner.ShowActivated;
            ShowInTaskbar = true;
        }
        else
        {
            ShowActivated = activateOnShow;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        if (cascadeIndex > 0 && Owner is { IsLoaded: true } resolvedOwner)
        {
            var step = 28 * (cascadeIndex % 6);
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = Math.Max(SystemParameters.VirtualScreenLeft + 16, resolvedOwner.Left + (resolvedOwner.ActualWidth - Width) / 2 + step);
            Top = Math.Max(SystemParameters.VirtualScreenTop + 16, resolvedOwner.Top + (resolvedOwner.ActualHeight - Height) / 2 + step);
        }

        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => _ = RefreshAsync();

        streamListTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        streamListTimer.Tick += (_, _) => _ = RefreshListOnlyAsync();

        statusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        statusTimer.Tick += (_, _) => UpdateStatusBar();

        SyncSettingsRadios(currentPreferences.Fps, currentPreferences.Height, currentPreferences.Quality);
        UpdateSettingsUiAvailability();

        decodeWorker = Task.Run(DecodeLoopAsync);

        StateChanged += (_, _) => UpdateCaptionMaximizeButtons();
        SizeChanged += (_, _) => ApplyResponsiveLayout();
        SourceInitialized += OnSourceInitialized;
        PreviewKeyDown += OnPreviewKeyDown;
        Loaded += (_, _) =>
        {
            ApplyResponsiveLayout();
            UpdateCaptionMaximizeButtons();
            if (autoPollEnabled && !isPaused && !isInvalidated && !isStreamMode) timer.Start();
            statusTimer.Start();
            _ = RefreshAsync();
        };

        UpdateCaptionMaximizeButtons();
    }

    internal static int OpenCount => OpenWindows.Count;

    internal long DisplayedSequenceForTest => displayedSequence;

    internal uint DisplayedFrameSeqForTest => displayedFrameSeq;

    internal int DisplayedWidthForTest => displayedWidth;

    internal int DisplayedHeightForTest => displayedHeight;

    internal bool HasFrameForTest => BrowserFrame.Source is not null;

    internal bool IsInvalidatedForTest => isInvalidated;

    internal bool IsPausedForTest => isPaused;

    internal bool IsActualSizeForTest => isActualSize;

    internal bool IsStreamModeForTest => isStreamMode;

    internal bool IsStreamFallbackToHttpForTest => isStreamFallbackToHttp;

    internal bool IsSettingsEnabledForTest => SettingsControlsPanel.IsEnabled;

    internal double MeasuredFpsForTest => ComputeMeasuredFps();

    internal Guid? CurrentPreviewIdForTest => currentPreview;

    internal string StatusTextForTest => StatusText.Text;

    internal string SettingsStatusTextForTest => SettingsStatusText.Text;

    internal string NoticeBannerTextForTest => NoticeBanner.Visibility == Visibility.Visible ? NoticeBannerText.Text : string.Empty;

    internal string EmptyTitleTextForTest => EmptyState.Visibility == Visibility.Visible ? EmptyTitleText.Text : string.Empty;

    public static void Open(ServiceGateway gateway, Guid projectId, Guid branchId, string conversation, Window? owner)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        _ = OpenWithSource(new GatewayBrowserPreviewSource(gateway), projectId, branchId, conversation, owner);
    }

    internal static BrowserPreviewWindow OpenAutoPopup(
        ServiceGateway gateway,
        Guid projectId,
        Guid branchId,
        string conversation,
        Guid previewId,
        Window? owner)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        return OpenAutoPopupWithSource(new GatewayBrowserPreviewSource(gateway), projectId, branchId, conversation, previewId, owner);
    }

    internal static BrowserPreviewWindow OpenAutoPopupWithSource(
        IBrowserPreviewSource source,
        Guid projectId,
        Guid branchId,
        string conversation,
        Guid previewId,
        Window? owner = null,
        bool autoPoll = true,
        BrowserPreviewPreferencesStore? preferencesStore = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var existing = FindExisting(source, projectId, branchId);
        if (existing is not null)
        {
            existing.SwitchToPreviewWithoutFocusSteal(previewId);
            return existing;
        }

        var window = new BrowserPreviewWindow(
            source, projectId, branchId, conversation, owner, OpenWindows.Count,
            activateOnShow: false, initialPreviewId: previewId, preferencesStore: preferencesStore);
        window.autoPollEnabled = autoPoll;
        if (!autoPoll)
        {
            window.timer.Stop();
            window.timer.Interval = TimeSpan.FromMinutes(10);
        }

        OpenWindows.Add(window);
        window.Show();
        return window;
    }

    internal static BrowserPreviewWindow OpenWithSource(
        IBrowserPreviewSource source,
        Guid projectId,
        Guid branchId,
        string conversation,
        Window? owner = null,
        bool autoPoll = true,
        BrowserPreviewPreferencesStore? preferencesStore = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var existing = FindExisting(source, projectId, branchId);
        if (existing is not null)
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return existing;
        }

        var window = new BrowserPreviewWindow(
            source, projectId, branchId, conversation, owner, OpenWindows.Count,
            activateOnShow: true, initialPreviewId: null, preferencesStore: preferencesStore);
        window.autoPollEnabled = autoPoll;
        if (!autoPoll)
        {
            window.timer.Stop();
            window.timer.Interval = TimeSpan.FromMinutes(10);
        }

        OpenWindows.Add(window);
        window.Show();
        return window;
    }

    private static BrowserPreviewWindow? FindExisting(IBrowserPreviewSource source, Guid projectId, Guid branchId) =>
        OpenWindows.FirstOrDefault(window =>
            ReferenceEquals(window.source.ScopeIdentity, source.ScopeIdentity)
            && window.connectionGeneration == source.Generation
            && window.projectId == projectId
            && window.branchId == branchId
            && !window.closed);

    internal static void CloseFor(object scopeIdentity)
    {
        foreach (var window in OpenWindows.Where(item => ReferenceEquals(item.source.ScopeIdentity, scopeIdentity)).ToArray())
        {
            window.Close();
        }
    }

    internal static void CloseAll()
    {
        foreach (var window in OpenWindows.ToArray())
        {
            window.Close();
        }
    }

    internal Task RefreshNowForTestAsync() => RefreshAsync(ignorePause: true);

    internal void SelectStreamSettingsForTest(int fps, int height, string quality)
    {
        SyncSettingsRadios(fps, height, quality);
        ApplyUserSettingsSelection(fps, height, quality);
    }

    internal void SwitchToPreviewWithoutFocusSteal(Guid previewId)
    {
        if (closed || isInvalidated || previewId == Guid.Empty) return;
        preferredPreviewId = previewId;
        if (currentPreview == previewId) return;
        _ = RefreshAsync(ignorePause: true);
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
        if (PresentationSource.FromVisual(this) is HwndSource hwndSource)
        {
            hwndSource.AddHook(WndProc);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg is 0x0047 or 0x001A or 0x007E or 0x02E0)
        {
            if (WindowState == WindowState.Maximized && HwndSource.FromHwnd(hwnd) is { } hwndSource)
            {
                Behaviors.HubWindowChrome.SetFrameMargin(this, MaximizedWindowFrame.Fit(hwndSource));
            }
        }

        return IntPtr.Zero;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape)
        {
            if (SettingsPopup.IsOpen)
            {
                SettingsPopup.IsOpen = false;
                args.Handled = true;
                return;
            }
            Close();
            args.Handled = true;
            return;
        }

        if (args.Key == Key.F5 || (args.Key == Key.R && Keyboard.Modifiers == ModifierKeys.Control))
        {
            _ = RefreshAsync(ignorePause: true);
            args.Handled = true;
        }
    }

    private void OnToggleSettingsPopup(object sender, RoutedEventArgs args)
    {
        if (closed || isInvalidated) return;
        UpdateSettingsUiAvailability();
        SettingsPopup.IsOpen = !SettingsPopup.IsOpen;
    }

    private void OnStreamSettingChanged(object sender, RoutedEventArgs args)
    {
        if (syncingSettingsUi || !IsLoaded || closed || isInvalidated) return;
        var fps = SelectedFps();
        var height = SelectedHeight();
        var quality = SelectedQuality();
        ApplyUserSettingsSelection(fps, height, quality);
    }

    private void ApplyUserSettingsSelection(int fps, int height, string quality)
    {
        var next = new BrowserPreviewPreferencesStore.Preferences(fps, height, quality).Normalize();
        currentPreferences = next;
        _ = preferencesStore?.SaveAsync(next);

        if (activeStreamConnection is { } connection && currentStreamState?.Capable == true)
        {
            var req = next.ToRequest();
            SettingsStatusText.Text = Loc.T("Preview.0209");
            _ = SendStreamSettingsSafeAsync(connection, req);
        }
        else
        {
            UpdateSettingsUiAvailability();
        }
    }

    private async Task SendStreamSettingsSafeAsync(IBrowserPreviewStreamConnection connection, BrowserPreviewStreamSettingsRequest request)
    {
        try
        {
            await connection.SendSettingsAsync(request, lifetime.Token);
        }
        catch (Exception) when (!closed)
        {
            // Next reconnect / state refresh reconciles the requested settings.
        }
    }

    private int SelectedFps() =>
        Fps5Radio.IsChecked == true ? 5
        : Fps10Radio.IsChecked == true ? 10
        : Fps30Radio.IsChecked == true ? 30
        : 15;

    private int SelectedHeight() =>
        Res1080Radio.IsChecked == true ? 1080 : 720;

    private string SelectedQuality() =>
        QualitySharpRadio.IsChecked == true ? BrowserPreviewStreamQuality.Sharp
        : QualitySmoothRadio.IsChecked == true ? BrowserPreviewStreamQuality.Smooth
        : BrowserPreviewStreamQuality.Auto;

    private void SyncSettingsRadios(int fps, int height, string quality)
    {
        syncingSettingsUi = true;
        try
        {
            Fps5Radio.IsChecked = fps == 5;
            Fps10Radio.IsChecked = fps == 10;
            Fps15Radio.IsChecked = fps is not (5 or 10 or 30);
            Fps30Radio.IsChecked = fps == 30;

            Res720Radio.IsChecked = height != 1080;
            Res1080Radio.IsChecked = height == 1080;

            QualityAutoRadio.IsChecked = quality is not (BrowserPreviewStreamQuality.Sharp or BrowserPreviewStreamQuality.Smooth);
            QualitySharpRadio.IsChecked = quality == BrowserPreviewStreamQuality.Sharp;
            QualitySmoothRadio.IsChecked = quality == BrowserPreviewStreamQuality.Smooth;
        }
        finally
        {
            syncingSettingsUi = false;
        }
    }

    private void UpdateSettingsUiAvailability()
    {
        var streamingSupported = source.SupportsStreaming && currentStreamState?.Capable == true;
        SettingsControlsPanel.IsEnabled = streamingSupported && !isInvalidated;

        if (!source.SupportsStreaming || (currentPreview is not null && currentStreamState is { Capable: false }))
        {
            SettingsStatusText.Text = Loc.T("Preview.0210");
            return;
        }

        if (!streamingSupported)
        {
            SettingsStatusText.Text = Loc.T("Preview.0210");
            return;
        }

        var state = currentStreamState!;
        if (state.Applied is { } applied && state.AppliedRevision >= state.Requested.Revision)
        {
            SettingsStatusText.Text = FormatAppliedSummary(applied);
        }
        else if (state.Applied is { } partial)
        {
            SettingsStatusText.Text = Loc.T("Preview.0209") + " (" + FormatAppliedSummary(partial) + ")";
        }
        else
        {
            SettingsStatusText.Text = Loc.T("Preview.0220");
        }
    }

    private static string FormatAppliedSummary(BrowserPreviewStreamActual applied) =>
        applied.Fps > 0
            ? Loc.F("Preview.0208", applied.Width, applied.Height, Math.Round(applied.Fps, 1), QualityLabel(applied.Quality))
            : Loc.F("Preview.0221", applied.Width, applied.Height, QualityLabel(applied.Quality));

    private static string QualityLabel(string quality) => quality switch
    {
        BrowserPreviewStreamQuality.Sharp => Loc.T("Preview.0206"),
        BrowserPreviewStreamQuality.Smooth => Loc.T("Preview.0207"),
        _ => Loc.T("Preview.0205")
    };

    private void OnRefresh(object sender, RoutedEventArgs args) => _ = RefreshAsync(ignorePause: true);

    private void OnTogglePause(object sender, RoutedEventArgs args)
    {
        if (closed || isInvalidated) return;
        isPaused = !isPaused;
        if (isPaused)
        {
            timer.Stop();
            presentedTimestamps.Clear();
            PauseToggleIcon.Kind = "Play";
            PauseToggleText.Text = Loc.T("Chat.0665");
            System.Windows.Automation.AutomationProperties.SetName(PauseToggleButton, Loc.T("Preview.0125"));
            LiveModeBadgeText.Text = Loc.T("Member.0063");
            SetLiveDot("Brush.Warning");
            ShowNotice(Loc.T("Preview.0126"));
            if (activeStreamConnection is { } connection)
                _ = SendPauseSafeAsync(connection, paused: true);
            UpdateStatusBar();
        }
        else
        {
            PauseToggleIcon.Kind = "Pause";
            PauseToggleText.Text = Loc.T("Preview.0116");
            System.Windows.Automation.AutomationProperties.SetName(PauseToggleButton, Loc.T("Preview.0115"));
            LiveModeBadgeText.Text = Loc.T("Preview.0109");
            SetLiveDot(BrowserFrame.Source is not null ? "Brush.AccentStrong" : "Brush.TextSubtle");
            ClearNotice();
            if (isStreamMode && activeStreamConnection is { } connection)
            {
                _ = SendPauseSafeAsync(connection, paused: false);
            }
            else if (autoPollEnabled)
            {
                timer.Start();
            }
            _ = RefreshAsync(ignorePause: true);
        }
    }

    private async Task SendPauseSafeAsync(IBrowserPreviewStreamConnection connection, bool paused)
    {
        try { await connection.SetPausedAsync(paused, lifetime.Token); }
        catch (Exception) when (!closed) { }
    }

    private void OnZoomModeChanged(object sender, RoutedEventArgs args)
    {
        if (!IsLoaded) return;
        isActualSize = ActualZoomRadio.IsChecked == true;
        ApplyZoomSurfaceVisibility();
    }

    private void OnPreviewSelected(object sender, SelectionChangedEventArgs args)
    {
        if (changingSelection || closed || isInvalidated) return;
        StopActiveStream();
        ClearFrameOnly();
        hadObservedSession = false;
        lastObservedAgentName = null;
        ClearNotice();
        _ = RefreshAsync(ignorePause: true);
    }

    private void ApplyZoomSurfaceVisibility()
    {
        var hasFrame = BrowserFrame.Source is not null;
        BrowserFrame.Visibility = hasFrame && !isActualSize ? Visibility.Visible : Visibility.Collapsed;
        ActualSizeScroll.Visibility = hasFrame && isActualSize ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyFrameImage(BitmapSource image)
    {
        BrowserFrame.Source = image;
        BrowserFrameActual.Source = image;
        EmptyState.Visibility = Visibility.Collapsed;
        ApplyZoomSurfaceVisibility();
    }

    private void ClearFrameOnly()
    {
        AdvanceTransportEpochAndClearPendingFrames();
        currentPreview = null;
        displayedSequence = 0;
        displayedFrameSeq = 0;
        displayedWidth = 0;
        displayedHeight = 0;
        currentStreamState = null;
        isStreamReconnecting = false;
        presentedTimestamps.Clear();
        BrowserFrame.Source = null;
        BrowserFrameActual.Source = null;
        BrowserFrame.Visibility = Visibility.Collapsed;
        ActualSizeScroll.Visibility = Visibility.Collapsed;
        SequenceText.Text = string.Empty;
        EmptyState.Visibility = Visibility.Visible;
        UpdateSettingsUiAvailability();
    }

    private long AdvanceTransportEpochAndClearPendingFrames()
    {
        var next = Interlocked.Increment(ref transportEpoch);
        lock (decodeGate)
        {
            pendingRawFrame = null;
            pendingDecodedFrame = null;
        }
        return next;
    }

    private void ShowEmpty(string title, string subtitle, string dotBrushKey = "Brush.TextSubtle")
    {
        EmptyTitleText.Text = title;
        EmptySubtitleText.Text = subtitle;
        EmptyState.Visibility = Visibility.Visible;
        SetLiveDot(dotBrushKey);
    }

    private void ShowNotice(string text)
    {
        NoticeBannerText.Text = text;
        NoticeBanner.Visibility = Visibility.Visible;
    }

    private void ClearNotice()
    {
        NoticeBannerText.Text = string.Empty;
        NoticeBanner.Visibility = Visibility.Collapsed;
    }

    private void SetLiveDot(string brushKey)
    {
        if (TryFindResource(brushKey) is Brush brush)
        {
            LiveIndicatorDot.Fill = brush;
        }
    }

    private async Task RefreshListOnlyAsync()
    {
        if (closed || isInvalidated || refreshing) return;
        if (source.Generation != connectionGeneration)
        {
            EnterConnectionInvalidatedState();
            return;
        }
        try
        {
            var reportedRows = await source.ListAsync(projectId, branchId, lifetime.Token);
            if (closed) return;
            var rows = reportedRows.Where(row => row.Kind == "browser" && row.BranchId == branchId).ToArray();
            UpdatePickerOptions(rows);
            if (currentPreview is { } watched && rows.All(row => row.PreviewId != watched))
            {
                StopActiveStream();
                _ = RefreshAsync(ignorePause: true);
            }
        }
        catch (OperationCanceledException) when (closed || lifetime.IsCancellationRequested) { }
        catch { }
    }

    private void UpdatePickerOptions(BrowserPreviewView[] rows)
    {
        var nextOptions = rows.Select(row => new Option(row.PreviewId, $"{row.AgentName} · {row.Title}")).ToArray();
        var desiredId = preferredPreviewId is { } pref && rows.Any(r => r.PreviewId == pref)
            ? pref
            : (PreviewPicker.SelectedItem as Option)?.Id;

        if (!options.SequenceEqual(nextOptions) || (preferredPreviewId is { } p && (PreviewPicker.SelectedItem as Option)?.Id != p && rows.Any(r => r.PreviewId == p)))
        {
            changingSelection = true;
            try
            {
                options = nextOptions;
                PreviewPicker.ItemsSource = options;
                PreviewPicker.IsEnabled = options.Length > 0;
                PreviewPicker.SelectedItem = options.FirstOrDefault(option => option.Id == desiredId)
                    ?? options.FirstOrDefault();
            }
            finally
            {
                changingSelection = false;
            }
        }
        else
        {
            PreviewPicker.IsEnabled = options.Length > 0;
        }
        if (preferredPreviewId is { } consumed && (PreviewPicker.SelectedItem as Option)?.Id == consumed)
            preferredPreviewId = null;
    }

    private async Task RefreshAsync(bool ignorePause = false)
    {
        if (closed || refreshing || isInvalidated || (isPaused && !ignorePause)) return;
        if (source.Generation != connectionGeneration)
        {
            EnterConnectionInvalidatedState();
            return;
        }

        refreshing = true;
        try
        {
            var reportedRows = await source.ListAsync(projectId, branchId, lifetime.Token);
            if (closed) return;
            if (source.Generation != connectionGeneration)
            {
                EnterConnectionInvalidatedState();
                return;
            }

            // Web drafts belong to the transient in-chat cards, never the independent Browser Use observer.
            var rows = reportedRows.Where(row => row.Kind == "browser" && row.BranchId == branchId).ToArray();
            var activeSessionDisappeared = currentPreview is { } watchedId
                && rows.All(row => row.PreviewId != watchedId);

            UpdatePickerOptions(rows);

            if (PreviewPicker.SelectedItem is not Option option
                || rows.FirstOrDefault(row => row.PreviewId == option.Id) is not { } row)
            {
                StopActiveStream();
                ClearFrameOnly();
                EntryText.Text = string.Empty;
                EntryText.ToolTip = null;
                if (hadObservedSession || activeSessionDisappeared)
                {
                    var who = string.IsNullOrWhiteSpace(lastObservedAgentName) ? Loc.T("Preview.0127") : Loc.F("Preview.0128", lastObservedAgentName);
                    ShowEmpty(Loc.T("Preview.0129"), Loc.F("Preview.0130", who), "Brush.Warning");
                    ShowNotice(Loc.T("Preview.0131"));
                    StatusText.Text = Loc.T("Preview.0132");
                }
                else
                {
                    ClearNotice();
                    ShowEmpty(Loc.T("Preview.0122"), Loc.T("Preview.0123"));
                    StatusText.Text = Loc.T("Preview.0124");
                }

                return;
            }

            var previewChanged = currentPreview != row.PreviewId;
            if (previewChanged)
            {
                StopActiveStream();
                ClearFrameOnly();
                currentPreview = row.PreviewId;
            }

            observedPreviewIds.Add(row.PreviewId);
            lastObservedAgentName = row.AgentName;
            lastObservedAction = row.Action;
            EntryText.Text = row.Entry;
            EntryText.ToolTip = row.Entry;

            if (source.SupportsStreaming)
            {
                if (activeStreamCts is null)
                {
                    StartStreamFor(row);
                }
                if (!isStreamFallbackToHttp)
                {
                    UpdateStatusBar();
                    return;
                }
            }

            // Legacy HTTP snapshot mode or WS-blocked HTTP fallback (2s polling)
            isStreamMode = false;
            currentStreamState = new BrowserPreviewStreamState { Capable = false, Connected = false };
            UpdateSettingsUiAvailability();

            if (row.Width > 0 && row.Height > 0)
            {
                displayedWidth = row.Width;
                displayedHeight = row.Height;
            }
            StatusText.Text = Loc.F("Preview.0133", row.AgentName, ActionText(row.Action), row.Width, row.Height, row.UpdatedAt.ToLocalTime());
            SequenceText.Text = $"#{row.Sequence}";

            if (row.Sequence <= displayedSequence)
            {
                if (!isPaused && !isStreamFallbackToHttp)
                {
                    ClearNotice();
                    SetLiveDot(BrowserFrame.Source is not null ? "Brush.AccentStrong" : "Brush.TextSubtle");
                }
                return;
            }

            var capturedEpoch = Volatile.Read(ref transportEpoch);
            var frame = await source.ReadAsync(projectId, branchId, row.PreviewId, displayedSequence, lifetime.Token);
            if (closed) return;
            if (source.Generation != connectionGeneration)
            {
                EnterConnectionInvalidatedState();
                return;
            }

            // Fence late HTTP snapshot responses: if WS recovered or preview/transport changed while ReadAsync was in flight, discard.
            if (Volatile.Read(ref transportEpoch) != capturedEpoch || isStreamMode || currentPreview != row.PreviewId)
                return;

            if ((PreviewPicker.SelectedItem as Option)?.Id != row.PreviewId) return;

            if (frame is null || frame.Preview.Kind != "browser" || frame.Preview.PreviewId != row.PreviewId
                || frame.Preview.BranchId != branchId)
            {
                ClearFrameOnly();
                ShowEmpty(Loc.T("Preview.0129"), Loc.F("Preview.0134", row.AgentName), "Brush.Warning");
                ShowNotice(Loc.T("Preview.0135"));
                StatusText.Text = Loc.T("Preview.0132");
                return;
            }

            if (frame.FrameBase64 is not { Length: > 0 } base64)
            {
                return;
            }

            var rawBytes = Convert.FromBase64String(base64);
            var image = DecodeBitmap(rawBytes, frame.Preview.Width, frame.Preview.Height);
            if (closed || currentPreview != row.PreviewId || Volatile.Read(ref transportEpoch) != capturedEpoch || isStreamMode) return;

            ApplyFrameImage(image);
            RecordPresentedFrame();
            displayedSequence = frame.Preview.Sequence;
            displayedWidth = frame.Preview.Width;
            displayedHeight = frame.Preview.Height;
            hadObservedSession = true;
            SequenceText.Text = $"#{displayedSequence}";
            StatusText.Text = Loc.F("Preview.0133", frame.Preview.AgentName, ActionText(frame.Preview.Action), frame.Preview.Width, frame.Preview.Height, frame.Preview.UpdatedAt.ToLocalTime());
            if (!isPaused)
            {
                if (isStreamFallbackToHttp)
                {
                    SetLiveDot("Brush.Warning");
                    ShowNotice(Loc.T("Preview.0219"));
                }
                else
                {
                    ClearNotice();
                    SetLiveDot("Brush.AccentStrong");
                }
            }
        }
        catch (OperationCanceledException) when (closed || lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (!closed && IsAuthorizationFailure(exception))
        {
            EnterConnectionInvalidatedState();
        }
        catch (Exception) when (!closed)
        {
            SetLiveDot("Brush.Warning");
            ShowNotice(Loc.T("Preview.0136"));
            StatusText.Text = Loc.T("Preview.0137");
        }
        finally
        {
            refreshing = false;
        }
    }

    private void StartStreamFor(BrowserPreviewView initialRow)
    {
        StopActiveStream();
        isStreamMode = true;
        isStreamFallbackToHttp = false;
        isStreamReconnecting = false;
        timer.Stop();
        if (autoPollEnabled) streamListTimer.Start();

        currentStreamState = new BrowserPreviewStreamState
        {
            Capable = initialRow.StreamCapable,
            Connected = initialRow.StreamConnected
        };
        UpdateSettingsUiAvailability();

        var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        activeStreamCts = cts;
        _ = RunStreamLoopAsync(initialRow.PreviewId, cts);
    }

    private void StopActiveStream()
    {
        var cts = activeStreamCts;
        activeStreamCts = null;
        activeStreamConnection = null;
        isStreamMode = false;
        isStreamFallbackToHttp = false;
        isStreamReconnecting = false;
        AdvanceTransportEpochAndClearPendingFrames();
        streamListTimer.Stop();
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }
    }

    private void EnterStreamHttpFallback(Guid previewId, CancellationTokenSource streamCts)
    {
        if (closed || isInvalidated || activeStreamCts != streamCts || currentPreview != previewId) return;
        AdvanceTransportEpochAndClearPendingFrames();
        isStreamMode = false;
        isStreamFallbackToHttp = true;
        isStreamReconnecting = true;
        presentedTimestamps.Clear();
        streamListTimer.Stop();
        currentStreamState = new BrowserPreviewStreamState { Capable = false, Connected = false };
        UpdateSettingsUiAvailability();
        if (autoPollEnabled && !isPaused && !timer.IsEnabled) timer.Start();
        if (!isPaused)
        {
            SetLiveDot("Brush.Warning");
            ShowNotice(Loc.T("Preview.0219"));
        }
        _ = RefreshAsync(ignorePause: true);
    }

    private static bool IsAuthorizationFailure(Exception exception)
    {
        if (exception is AggregateException { InnerException: { } inner })
            return IsAuthorizationFailure(inner);
        return exception is HarnessHubBusinessException
        {
            Code: BusinessErrorCodes.DesktopUnauthorized
                or BusinessErrorCodes.Unauthenticated
                or BusinessErrorCodes.Forbidden
                or BusinessErrorCodes.TokenRevoked
                or BusinessErrorCodes.UnsupportedContractVersion
        };
    }

    private async Task RunStreamLoopAsync(Guid previewId, CancellationTokenSource streamCts)
    {
        var token = streamCts.Token;
        var attempt = 0;

        while (!token.IsCancellationRequested && !closed && !isInvalidated)
        {
            if (source.Generation != connectionGeneration)
            {
                _ = Dispatcher.BeginInvoke(EnterConnectionInvalidatedState);
                return;
            }

            IBrowserPreviewStreamConnection? connection = null;
            try
            {
                connection = await source.ConnectStreamAsync(projectId, branchId, previewId, token);
                if (connection is null)
                {
                    // Stream unavailable (e.g. proxy/client declined WS); use HTTP List/Read snapshots while probing WS at low frequency.
                    _ = Dispatcher.BeginInvoke(() => EnterStreamHttpFallback(previewId, streamCts));
                }
                else
                {
                    activeStreamConnection = connection;
                    attempt = 0;
                    var sentInitialPreferences = false;
                    var connectionEpoch = AdvanceTransportEpochAndClearPendingFrames();

                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (closed || isInvalidated || activeStreamCts != streamCts || currentPreview != previewId) return;
                        isStreamFallbackToHttp = false;
                        isStreamMode = true;
                        isStreamReconnecting = false;
                        timer.Stop();
                        if (autoPollEnabled) streamListTimer.Start();
                    });

                    if (isPaused) await connection.SetPausedAsync(true, token);

                    await foreach (var message in connection.ReadAsync(token))
                    {
                        if (token.IsCancellationRequested || closed) break;
                        switch (message.Type)
                        {
                            case "state":
                            {
                                var preview = message.Preview;
                                var stream = message.Stream;
                                if (!sentInitialPreferences && stream is { Capable: true, Requested.Revision: <= 1 } &&
                                    (stream.Requested.Fps != currentPreferences.Fps ||
                                     stream.Requested.Height != currentPreferences.Height ||
                                     !string.Equals(stream.Requested.Quality, currentPreferences.Quality, StringComparison.Ordinal)))
                                {
                                    sentInitialPreferences = true;
                                    _ = SendStreamSettingsSafeAsync(connection, currentPreferences.ToRequest());
                                }
                                else if (stream is { Capable: true })
                                {
                                    sentInitialPreferences = true;
                                }

                                _ = Dispatcher.BeginInvoke(() => ApplyStreamState(previewId, streamCts, preview, stream));
                                break;
                            }
                            case "stats":
                            {
                                if (message.Stats is { } stats)
                                {
                                    _ = Dispatcher.BeginInvoke(() =>
                                    {
                                        if (closed || activeStreamCts != streamCts || currentStreamState is null) return;
                                        currentStreamState = currentStreamState with { Stats = stats };
                                    });
                                }
                                break;
                            }
                            case "frame":
                            {
                                if (message.FramePayload is { Length: > 0 } payload && !isPaused)
                                {
                                    EnqueueRawFrame(new PendingRawFrame(previewId, connectionEpoch, message.FrameHeader, payload));
                                }
                                break;
                            }
                            case "closed":
                            {
                                _ = Dispatcher.BeginInvoke(() =>
                                {
                                    if (closed || activeStreamCts != streamCts) return;
                                    StopActiveStream();
                                    _ = RefreshAsync(ignorePause: true);
                                });
                                return;
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || closed)
            {
                return;
            }
            catch (Exception exception) when (!token.IsCancellationRequested && !closed && IsAuthorizationFailure(exception))
            {
                _ = Dispatcher.BeginInvoke(EnterConnectionInvalidatedState);
                return;
            }
            catch (Exception) when (!token.IsCancellationRequested && !closed)
            {
                // Ordinary WS transport drop / proxy block; fall back to HTTP snapshots while retrying WS with backoff.
            }
            finally
            {
                if (ReferenceEquals(activeStreamConnection, connection)) activeStreamConnection = null;
                if (connection is not null)
                {
                    try { await connection.DisposeAsync(); } catch { }
                }
            }

            if (token.IsCancellationRequested || closed || isInvalidated) return;

            _ = Dispatcher.BeginInvoke(() => EnterStreamHttpFallback(previewId, streamCts));

            var delays = StreamReconnectDelaysOverride ?? DefaultStreamReconnectDelays;
            var delay = delays[Math.Min(attempt++, delays.Length - 1)];
            try { await Task.Delay(delay, token); }
            catch (OperationCanceledException) { return; }

            // Confirm the preview still exists before retrying the WebSocket.
            try
            {
                var rows = await source.ListAsync(projectId, branchId, token);
                if (rows.All(row => row.Kind != "browser" || row.PreviewId != previewId))
                {
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (closed || activeStreamCts != streamCts) return;
                        StopActiveStream();
                        _ = RefreshAsync(ignorePause: true);
                    });
                    return;
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception exception) when (IsAuthorizationFailure(exception))
            {
                _ = Dispatcher.BeginInvoke(EnterConnectionInvalidatedState);
                return;
            }
            catch { }
        }
    }

    private void ApplyStreamState(Guid previewId, CancellationTokenSource streamCts, BrowserPreviewView? preview, BrowserPreviewStreamState? stream)
    {
        if (closed || activeStreamCts != streamCts || currentPreview != previewId) return;
        isStreamFallbackToHttp = false;
        isStreamMode = true;
        isStreamReconnecting = false;
        timer.Stop();
        if (autoPollEnabled && !streamListTimer.IsEnabled) streamListTimer.Start();
        if (preview is not null)
        {
            lastObservedAgentName = preview.AgentName;
            lastObservedAction = preview.Action;
            EntryText.Text = preview.Entry;
            EntryText.ToolTip = preview.Entry;
            displayedSequence = Math.Max(displayedSequence, preview.Sequence);
            if (displayedWidth == 0 && preview.Width > 0)
            {
                displayedWidth = preview.Width;
                displayedHeight = preview.Height;
            }
        }
        if (stream is not null)
        {
            currentStreamState = stream;
            if (stream.Capable)
            {
                SyncSettingsRadios(stream.Requested.Fps, stream.Requested.Height, stream.Requested.Quality);
            }
            if (!isPaused)
            {
                if (stream.Capable && !stream.Connected)
                {
                    SetLiveDot("Brush.Warning");
                    ShowNotice(Loc.T("Preview.0219"));
                }
                else
                {
                    ClearNotice();
                    SetLiveDot(BrowserFrame.Source is not null || stream.Connected ? "Brush.AccentStrong" : "Brush.TextSubtle");
                }
            }
        }
        UpdateSettingsUiAvailability();
        UpdateStatusBar();
    }

    private void EnqueueRawFrame(PendingRawFrame raw)
    {
        lock (decodeGate)
        {
            pendingRawFrame = raw;
        }
        if (decodeSignal.CurrentCount == 0)
        {
            try { decodeSignal.Release(); } catch (SemaphoreFullException) { }
        }
    }

    private async Task DecodeLoopAsync()
    {
        while (!lifetime.IsCancellationRequested)
        {
            try { await decodeSignal.WaitAsync(lifetime.Token); }
            catch (OperationCanceledException) { break; }

            PendingRawFrame? raw;
            lock (decodeGate)
            {
                raw = pendingRawFrame;
                pendingRawFrame = null;
            }
            if (raw is null || raw.TransportEpoch != Volatile.Read(ref transportEpoch)) continue;

            try
            {
                var image = DecodeBitmap(raw.Payload, raw.Header.Width, raw.Header.Height);
                if (raw.TransportEpoch != Volatile.Read(ref transportEpoch)) continue;
                lock (decodeGate)
                {
                    if (raw.TransportEpoch != Volatile.Read(ref transportEpoch)) continue;
                    pendingDecodedFrame = new PendingDecodedFrame(raw.PreviewId, raw.TransportEpoch, raw.Header, image);
                }
                if (Interlocked.Exchange(ref uiFrameDispatchScheduled, 1) == 0)
                {
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.Render, ApplyPendingDecodedFrame);
                }
            }
            catch
            {
                // Ignore malformed transient frames without tearing down the window.
            }
        }
    }

    private static BitmapSource DecodeBitmap(byte[] payload, int expectedWidth, int expectedHeight)
    {
        using var stream = new MemoryStream(payload, writable: false);
        var image = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (image.PixelWidth != expectedWidth || image.PixelHeight != expectedHeight)
            throw new InvalidDataException("Unexpected frame dimensions.");
        image.Freeze();
        return image;
    }

    private void ApplyPendingDecodedFrame()
    {
        Interlocked.Exchange(ref uiFrameDispatchScheduled, 0);
        if (closed || isPaused || !isStreamMode) return;

        PendingDecodedFrame? ready;
        lock (decodeGate)
        {
            ready = pendingDecodedFrame;
            pendingDecodedFrame = null;
        }
        if (ready is null || ready.PreviewId != currentPreview || ready.TransportEpoch != Volatile.Read(ref transportEpoch)) return;

        var resolutionChanged = displayedWidth != ready.Header.Width || displayedHeight != ready.Header.Height;
        ApplyFrameImage(ready.Image);
        RecordPresentedFrame();
        hadObservedSession = true;
        displayedWidth = ready.Header.Width;
        displayedHeight = ready.Header.Height;
        if (ready.Header.FrameSequence > 0)
        {
            displayedFrameSeq = ready.Header.FrameSequence;
            SequenceText.Text = $"#{displayedFrameSeq}";
        }
        else if (displayedSequence > 0)
        {
            SequenceText.Text = $"#{displayedSequence}";
        }

        if (!isPaused && !isStreamReconnecting && currentStreamState is not { Capable: true, Connected: false })
        {
            ClearNotice();
            SetLiveDot("Brush.AccentStrong");
        }
        if (resolutionChanged) UpdateStatusBar();
    }

    private void RecordPresentedFrame()
    {
        var now = Stopwatch.GetTimestamp();
        presentedTimestamps.Enqueue(now);
        PrunePresentedTimestamps(now);
    }

    private void PrunePresentedTimestamps(long now)
    {
        var cutoff = now - Stopwatch.Frequency;
        while (presentedTimestamps.Count > 0 && presentedTimestamps.Peek() < cutoff)
            presentedTimestamps.Dequeue();
    }

    private double ComputeMeasuredFps()
    {
        var now = Stopwatch.GetTimestamp();
        PrunePresentedTimestamps(now);
        return presentedTimestamps.Count;
    }

    private void UpdateStatusBar()
    {
        if (closed || isInvalidated || currentPreview is null) return;
        if (!isStreamMode) return;

        var connectionLabel = isPaused
            ? Loc.T("Preview.0214")
            : isStreamReconnecting || currentStreamState is { Capable: true, Connected: false }
                ? Loc.T("Preview.0212")
                : currentStreamState is { Capable: false }
                    ? Loc.T("Preview.0213")
                    : currentStreamState is { Capable: true, Connected: true }
                        ? Loc.T("Preview.0211")
                        : Loc.T("Preview.0216");

        var who = string.IsNullOrWhiteSpace(lastObservedAgentName) ? Loc.T("Preview.0146") : lastObservedAgentName;
        var fps = ComputeMeasuredFps();
        StatusText.Text = displayedWidth > 0 && displayedHeight > 0
            ? Loc.F("Preview.0217", connectionLabel, fps, displayedWidth, displayedHeight, who)
            : Loc.F("Preview.0218", connectionLabel, displayedWidth, displayedHeight, who);
    }

    private void EnterConnectionInvalidatedState()
    {
        isInvalidated = true;
        StopActiveStream();
        timer.Stop();
        statusTimer.Stop();
        SettingsPopup.IsOpen = false;
        ClearFrameOnly();
        PreviewPicker.ItemsSource = null;
        PreviewPicker.IsEnabled = false;
        PauseToggleButton.IsEnabled = false;
        SettingsButton.IsEnabled = false;
        RefreshButton.IsEnabled = false;
        EntryText.Text = string.Empty;
        LiveModeBadgeText.Text = Loc.T("Settings.0042");
        ShowEmpty(Loc.T("Preview.0138"), Loc.T("Preview.0139"), "Brush.Danger");
        ShowNotice(Loc.T("Preview.0140"));
        StatusText.Text = Loc.T("Preview.0140");
    }

    private void ApplyResponsiveLayout()
    {
        var narrow = ActualWidth > 0 && ActualWidth < NarrowHeaderThreshold;
        ConversationText.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        EntryText.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateCaptionMaximizeButtons()
    {
        var maximized = WindowState == WindowState.Maximized;
        MaximizeButton.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
        RestoreButton.Visibility = maximized ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string ActionText(string action) => action switch
    {
        "open" => Loc.T("Preview.0141"),
        "reload" => Loc.T("Preview.0142"),
        "click" => Loc.T("Preview.0143"),
        "fill" => Loc.T("Usage.0002"),
        "scroll" => Loc.T("Preview.0144"),
        "snapshot" => Loc.T("Preview.0145"),
        "idle" => Loc.T("Background.0027"),
        _ => Loc.T("Preview.0146")
    };

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        SettingsPopup.IsOpen = false;
        StopActiveStream();
        timer.Stop();
        statusTimer.Stop();
        if (currentPreview is { } activeId) observedPreviewIds.Add(activeId);
        BrowserPreviewAutoPopupCoordinator.MarkDismissed(source.ScopeIdentity, connectionGeneration, projectId, branchId, observedPreviewIds);
        lifetime.Cancel();
        BrowserFrame.Source = null;
        BrowserFrameActual.Source = null;
        OpenWindows.Remove(this);
        lifetime.Dispose();
        decodeSignal.Dispose();
        base.OnClosed(e);
    }
}
