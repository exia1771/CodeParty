using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Members;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.Views.Preview;

/// <summary>Data source abstraction for <see cref="BrowserPreviewWindow"/> (wraps <see cref="ServiceGateway"/> in production).</summary>
internal interface IBrowserPreviewSource
{
    object ScopeIdentity { get; }
    long Generation { get; }
    bool SupportsStreaming => false;
    bool SupportsBrowserSites => false;
    bool SupportsWebsiteSettings => false;
    IBrowserSitesSource? CreateBrowserSitesSource() => null;
    IReadOnlyList<BrowserSiteMemberChoice> GetBrowserSiteMembers() => [];
    Task<IReadOnlyList<BrowserSiteMemberChoice>> LoadBrowserSiteMembersAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken) =>
        Task.FromResult(GetBrowserSiteMembers());
    void OpenWebsiteSettings(string? siteOrigin) { }
    Task<IReadOnlyList<BrowserPreviewView>> ListAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken);
    Task<BrowserPreviewFrameView?> ReadAsync(Guid projectId, Guid branchId, Guid previewId, long afterSequence, CancellationToken cancellationToken);
    Task<IBrowserPreviewStreamConnection?> ConnectStreamAsync(Guid projectId, Guid branchId, Guid previewId, CancellationToken cancellationToken) =>
        Task.FromResult<IBrowserPreviewStreamConnection?>(null);
}

internal sealed class GatewayBrowserPreviewSource(
    ServiceGateway gateway,
    IReadOnlyList<BrowserSiteMemberChoice>? fallbackSiteMembers = null,
    Window? owner = null,
    Func<bool>? canOpenWebsiteSettings = null,
    Action<string?>? openWebsiteSettings = null) : IBrowserPreviewSource
{
    public object ScopeIdentity => gateway;
    public long Generation => gateway.Generation;
    public bool SupportsStreaming => gateway.SupportsBrowserPreviewStream;
    public bool SupportsBrowserSites => gateway.SupportsBrowserInteractive;
    public bool SupportsWebsiteSettings =>
        gateway.SupportsKeyVaultWebsiteAccounts
        && (canOpenWebsiteSettings?.Invoke() ?? ResolveWebsiteSettingsHost()?.CanOpenWebsiteSettings == true);
    public IBrowserSitesSource? CreateBrowserSitesSource() =>
        gateway.SupportsBrowserInteractive ? new GatewayBrowserSitesSource(gateway) : null;
    public IReadOnlyList<BrowserSiteMemberChoice> GetBrowserSiteMembers() =>
        fallbackSiteMembers ?? [];
    public void OpenWebsiteSettings(string? siteOrigin)
    {
        if (openWebsiteSettings is not null)
        {
            openWebsiteSettings(siteOrigin);
            return;
        }

        ResolveWebsiteSettingsHost()?.OpenWebsiteSettings(siteOrigin);
    }

    private IChatHost? ResolveWebsiteSettingsHost() =>
        owner?.DataContext as IChatHost
        ?? Application.Current?.MainWindow?.DataContext as IChatHost;

    public async Task<IReadOnlyList<BrowserSiteMemberChoice>> LoadBrowserSiteMembersAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken)
    {
        if (fallbackSiteMembers is { Count: > 0 }) return fallbackSiteMembers;
        if (!gateway.SupportsBrowserInteractive) return [];

        var result = await gateway.QueryAsync((queries, ct) => queries.GetMembersAsync(projectId, ct), cancellationToken);
        return result.Members
            .Where(member => !member.Archived && member.AgentId != Guid.Empty && member.MembershipId != Guid.Empty && member.ScopeBranchId is null)
            .Select(member => new BrowserSiteMemberChoice(member.MembershipId, member.Name, AgentId: member.AgentId))
            .ToArray();
    }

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

    private IBrowserPreviewSource source;
    private readonly BrowserPreviewPreferencesStore? preferencesStore;
    private readonly Guid projectId;
    private readonly Guid branchId;
    private readonly string conversationName;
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
    private BrowserPreviewView[] latestRows = [];
    private IReadOnlyList<BrowserSiteMemberChoice> queriedSiteMembers = [];
    private bool siteMembersLoadInFlight;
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
        conversationName = conversation;
        preferredPreviewId = initialPreviewId;
        currentPreferences = (this.preferencesStore?.Current ?? new()).Normalize();

        Title = $"Browser Use · {conversation}";
        ConversationText.Text = conversation;
        StatusText.Text = Loc.T("Preview.0124");
        UpdateModeBadge();
        UpdatePauseButtonAvailability();
        UpdateFooterVisibility();

        WindowMonitor.PlaceIndependentWindow(this, owner, 28 * (cascadeIndex % 6));
        if (owner is { IsLoaded: true })
        {
            FollowCaller(owner);
            ShowActivated = activateOnShow && owner.ShowActivated;
        }
        else
        {
            ShowActivated = activateOnShow;
        }

        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => _ = RefreshAsync();

        streamListTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        streamListTimer.Tick += (_, _) => _ = RefreshListOnlyAsync();

        statusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        statusTimer.Tick += (_, _) => UpdateStatusBar();

        SyncSettingsRadios(currentPreferences.Fps, currentPreferences.Height, currentPreferences.Quality);
        UpdateSettingsUiAvailability();
        UpdateWebsiteAccountsButtonAvailability();
        UpdateSitesButtonAvailability();
        InitializeControlHost();

        decodeWorker = Task.Run(DecodeLoopAsync);

        StateChanged += (_, _) => UpdateCaptionMaximizeButtons();
        SizeChanged += (_, _) => ApplyResponsiveLayout();
        ToolbarActionsPanel.SizeChanged += (_, _) => UpdateToolbarDividers();
        ViewportSurface.SizeChanged += (_, _) => UpdateEmptyStateCompactLayout();
        ZoomSegment.SizeChanged += (_, _) => ApplyResponsiveLayout();
        WebsiteAccountsButton.SizeChanged += (_, _) => ApplyResponsiveLayout();
        SitesButton.SizeChanged += (_, _) => ApplyResponsiveLayout();
        TakeoverToggleButton.SizeChanged += (_, _) => ApplyResponsiveLayout();
        Activated += (_, _) => ShowActivated = true;
        SourceInitialized += OnSourceInitialized;
        PreviewKeyDown += OnPreviewKeyDown;
        Loaded += (_, _) =>
        {
            ApplyResponsiveLayout();
            UpdateEmptyStateCompactLayout();
            UpdateToolbarDividers();
            UpdateCaptionMaximizeButtons();
            if (autoPollEnabled && !isPaused && !isInvalidated && !isStreamMode) timer.Start();
            statusTimer.Start();
            EnsureFallbackSiteMembersLoaded();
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

    internal bool IsWebsiteAccountsButtonVisibleForTest => WebsiteAccountsButton.Visibility == Visibility.Visible;

    internal bool IsWebsiteAccountsButtonEnabledForTest => WebsiteAccountsButton.IsEnabled;

    internal void OpenWebsiteAccountsForTest() => OnOpenWebsiteAccounts(WebsiteAccountsButton, new RoutedEventArgs());

    internal bool IsSitesButtonVisibleForTest => SitesButton.Visibility == Visibility.Visible;

    internal bool IsSitesButtonEnabledForTest => SitesButton.IsEnabled;

    internal void OpenSitesWindowForTest() => OnOpenBrowserSites(SitesButton, new RoutedEventArgs());

    internal string NoticeBannerTextForTest => NoticeBanner.Visibility == Visibility.Visible ? NoticeBannerText.Text : string.Empty;

    internal string EmptyTitleTextForTest => EmptyState.Visibility == Visibility.Visible ? EmptyTitleText.Text : string.Empty;

    public static void Open(ServiceGateway gateway, Guid projectId, Guid branchId, string conversation, Window? owner)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        OpenWithSource(new GatewayBrowserPreviewSource(gateway, owner: owner), projectId, branchId, conversation, owner);
    }

    internal static void Toggle(
        ServiceGateway gateway,
        Guid projectId,
        Guid branchId,
        string conversation,
        Window? owner,
        IReadOnlyList<BrowserSiteMemberChoice>? fallbackSiteMembers,
        Func<bool>? canOpenWebsiteSettings = null,
        Action<string?>? openWebsiteSettings = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        var source = new GatewayBrowserPreviewSource(gateway, fallbackSiteMembers, owner, canOpenWebsiteSettings, openWebsiteSettings);
        if (FindExisting(source, projectId, branchId) is { } existing)
        {
            if (owner is { IsLoaded: true }) existing.FollowCaller(owner);
            existing.Close();
            return;
        }
        OpenWithSource(source, projectId, branchId, conversation, owner);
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
        return OpenAutoPopupWithSource(
            new GatewayBrowserPreviewSource(gateway, owner: owner),
            projectId,
            branchId,
            conversation,
            previewId,
            owner);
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
            // An explicit reopen can come from another chat window, unlike a passive preview update.
            if (owner is { IsLoaded: true })
            {
                if (OwnedWindowFocus.GetReturnTarget(existing) != owner) existing.source = source;
                existing.FollowCaller(owner);
            }
            existing.ShowActivated = true;
            OwnedWindowFocus.ActivateAndFocus(existing, owner);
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
        OwnedWindowFocus.ActivateAndFocus(window, owner);
        return window;
    }

    // The preview still ends with its chat, but activating either window must not raise the other.
    private void FollowCaller(Window caller)
    {
        if (OwnedWindowFocus.GetReturnTarget(this) is { } previous) previous.Closed -= OnCallerClosed;
        OwnedWindowFocus.SetReturnTarget(this, caller);
        caller.Closed += OnCallerClosed;
    }

    private void OnCallerClosed(object? sender, EventArgs e) => Close();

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
        if (!ShouldWindowHandleKeyDown(args))
        {
            return;
        }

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
        if (!SettingsPopup.IsOpen && SettingsButton.IsLoaded && ActualWidth > 0)
        {
            var buttonTopLeft = SettingsButton.TranslatePoint(new Point(0, 0), this);
            const double popupWidth = 292;
            const double margin = 12;
            var desiredOffset = SettingsButton.ActualWidth - popupWidth;
            var minOffset = margin - buttonTopLeft.X;
            var maxOffset = Math.Max(minOffset, ActualWidth - margin - popupWidth - buttonTopLeft.X);
            SettingsPopup.HorizontalOffset = Math.Clamp(desiredOffset, minOffset, maxOffset);
        }
        SettingsPopup.IsOpen = !SettingsPopup.IsOpen;
    }

    private void OnSettingsPopupOpenedOrClosed(object? sender, EventArgs args)
    {
        SettingsButton.Tag = SettingsPopup.IsOpen ? "active" : null;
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
            var req = next.ToRequest(SupportsOriginalQuality);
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
        QualityOriginalRadio.IsChecked == true ? BrowserPreviewPreferencesStore.OriginalQuality
        : QualitySharpRadio.IsChecked == true ? BrowserPreviewStreamQuality.Sharp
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

            var allowOriginal = SupportsOriginalQuality;
            var useOriginal = allowOriginal && string.Equals(quality, BrowserPreviewPreferencesStore.OriginalQuality, StringComparison.Ordinal);
            QualityOriginalRadio.IsChecked = useOriginal;
            QualitySharpRadio.IsChecked = quality == BrowserPreviewStreamQuality.Sharp;
            QualitySmoothRadio.IsChecked = quality == BrowserPreviewStreamQuality.Smooth;
            QualityAutoRadio.IsChecked = !useOriginal && quality is not (BrowserPreviewStreamQuality.Sharp or BrowserPreviewStreamQuality.Smooth);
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
        var originalSupported = streamingSupported && !isInvalidated && SupportsOriginalQuality;
        QualityOriginalRadio.IsEnabled = originalSupported;
        QualityOriginalRadio.ToolTip = Loc.T(originalSupported ? "Preview.0231" : "Preview.0230");

        if (!source.SupportsStreaming || (currentPreview is not null && currentStreamState is { Capable: false }))
        {
            SettingsStatusText.ToolTip = null;
            SettingsStatusText.Text = Loc.T("Preview.0210");
            return;
        }

        if (!streamingSupported)
        {
            SettingsStatusText.ToolTip = null;
            SettingsStatusText.Text = Loc.T("Preview.0210");
            return;
        }

        var state = currentStreamState!;
        SettingsStatusText.ToolTip = state.EffectiveMaxFrameBytes is > 0 and var capBytes
            ? Loc.F("Preview.0253", FormatByteLimit(capBytes))
            : null;
        if (state.Applied is { } applied && state.AppliedRevision >= state.Requested.Revision)
        {
            SettingsStatusText.Text = FormatAppliedSummary(state, applied);
        }
        else if (state.Applied is { } partial)
        {
            SettingsStatusText.Text = Loc.T("Preview.0209") + " (" + FormatAppliedSummary(state, partial) + ")";
        }
        else
        {
            SettingsStatusText.Text = Loc.T("Preview.0220");
        }
    }

    private string FormatAppliedSummary(BrowserPreviewStreamState state, BrowserPreviewStreamActual applied)
    {
        var effectiveEncoding = !string.IsNullOrWhiteSpace(state.Stats?.Encoding)
            ? state.Stats!.Encoding
            : !string.IsNullOrWhiteSpace(applied.Encoding)
                ? applied.Encoding
                : lastFrameEncoding;
        var encodingTag = effectiveEncoding switch
        {
            "image/png" => " · PNG",
            "image/jpeg" => " · JPEG",
            _ => string.Empty
        };
        var effectiveQuality = !string.IsNullOrWhiteSpace(state.Stats?.Quality)
            ? state.Stats!.Quality
            : applied.Quality;
        var baseSummary = (applied.Fps > 0
            ? Loc.F("Preview.0208", applied.Width, applied.Height, Math.Round(applied.Fps, 1), QualityLabel(effectiveQuality))
            : Loc.F("Preview.0221", applied.Width, applied.Height, QualityLabel(effectiveQuality))) + encodingTag;

        var capText = state.EffectiveMaxFrameBytes is > 0 and var effectiveCapBytes
            ? Loc.F("Preview.0253", FormatByteLimit(effectiveCapBytes))
            : null;

        if (string.Equals(state.Requested.Quality, BrowserPreviewPreferencesStore.OriginalQuality, StringComparison.Ordinal))
        {
            var isLegacyDowngrade = string.Equals(state.DowngradeReason, "legacy_viewer", StringComparison.Ordinal) ||
                (string.IsNullOrWhiteSpace(state.DowngradeReason) &&
                 !string.Equals(effectiveQuality, BrowserPreviewPreferencesStore.OriginalQuality, StringComparison.Ordinal) &&
                 state.ViewerCount > 1);
            if (isLegacyDowngrade)
            {
                var notice = Loc.F("Preview.0251", baseSummary);
                return capText is not null ? notice + " · " + capText : notice;
            }

            if (string.Equals(effectiveEncoding, "image/jpeg", StringComparison.Ordinal))
            {
                var notice = Loc.F("Preview.0252", baseSummary);
                return capText is not null && state.EffectiveMaxFrameBytes < BrowserPreviewStreamProtocol.MaxLargePayloadBytes
                    ? notice + " · " + capText
                    : notice;
            }
        }

        if (capText is not null && state.EffectiveMaxFrameBytes < BrowserPreviewStreamProtocol.MaxLargePayloadBytes)
        {
            return baseSummary + " · " + capText;
        }

        return baseSummary;
    }

    private static string FormatByteLimit(int bytes)
    {
        if (bytes >= 1024 * 1024 && bytes % (1024 * 1024) == 0)
        {
            return $"{bytes / (1024 * 1024)} MiB";
        }

        if (bytes >= 1024)
        {
            return $"{Math.Round(bytes / 1024d)} KiB";
        }

        return $"{bytes} B";
    }

    private static string QualityLabel(string quality) => quality switch
    {
        BrowserPreviewPreferencesStore.OriginalQuality => Loc.T("Preview.0229"),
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
            if (controlSession.Phase == BrowserControlPhase.Controlling)
            {
                _ = HandbackControlWithReleaseAsync("takeover_released");
            }
            else
            {
                ReleaseControlInputs(emitRemoteReleases: false);
            }
            timer.Stop();
            presentedTimestamps.Clear();
            PauseToggleIcon.Kind = "Play";
            PauseToggleButton.Tag = "active";
            PauseToggleButton.ToolTip = Loc.T("Preview.0125");
            System.Windows.Automation.AutomationProperties.SetName(PauseToggleButton, Loc.T("Preview.0125"));
            ShowNotice(Loc.T("Preview.0126"));
            if (activeStreamConnection is { } connection)
                _ = SendPauseSafeAsync(connection, paused: true);
            UpdateControlUi();
            UpdateStatusBar();
        }
        else
        {
            PauseToggleIcon.Kind = "Pause";
            PauseToggleButton.Tag = null;
            PauseToggleButton.ToolTip = Loc.T("Preview.0114");
            System.Windows.Automation.AutomationProperties.SetName(PauseToggleButton, Loc.T("Preview.0115"));
            ClearTransientStreamNotice();
            if (isStreamMode && activeStreamConnection is { } connection)
            {
                _ = SendPauseSafeAsync(connection, paused: false);
            }
            else if (autoPollEnabled)
            {
                timer.Start();
            }
            UpdateControlUi();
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
        SetEmptyStateVisible(false);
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
        logicalViewportWidth = 0;
        logicalViewportHeight = 0;
        lastFrameEncoding = null;
        currentStreamState = null;
        isStreamReconnecting = false;
        presentedTimestamps.Clear();
        BrowserFrame.Source = null;
        BrowserFrameActual.Source = null;
        BrowserFrame.Visibility = Visibility.Collapsed;
        ActualSizeScroll.Visibility = Visibility.Collapsed;
        SequenceText.Text = string.Empty;
        SetEmptyStateVisible(true);
        ResetControlContextOnStreamStop();
        UpdateSettingsUiAvailability();
        UpdatePauseButtonAvailability();
        UpdateFooterVisibility();
    }

    private long AdvanceTransportEpochAndClearPendingFrames()
    {
        var next = Interlocked.Increment(ref transportEpoch);
        lock (decodeGate)
        {
            Volatile.Write(ref receivedTabEpoch, 0);
            pendingRawFrame = null;
            pendingDecodedFrame = null;
        }
        return next;
    }

    private void ShowEmpty(
        string title,
        string subtitle,
        string dotBrushKey = "Brush.Presence.Working",
        string iconBrushKey = "Brush.AccentStrong",
        string? listenText = null)
    {
        EmptyTitleText.Text = title;
        EmptySubtitleText.Text = subtitle;
        EmptySubtitleText.Visibility = string.IsNullOrWhiteSpace(subtitle) ? Visibility.Collapsed : Visibility.Visible;
        EmptyStateIcon.SetResourceReference(ForegroundProperty, iconBrushKey);
        if (string.IsNullOrWhiteSpace(listenText))
        {
            EmptyListenPill.Visibility = Visibility.Collapsed;
        }
        else
        {
            EmptyListenText.Text = listenText;
            EmptyListenDot.SetResourceReference(Shape.FillProperty, dotBrushKey);
            EmptyListenHalo.SetResourceReference(Shape.FillProperty, dotBrushKey);
            EmptyListenPill.Visibility = Visibility.Visible;
        }
        SetEmptyStateVisible(true);
        SetLiveDot(dotBrushKey);
    }

    private void SetEmptyStateVisible(bool visible)
    {
        var visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        EmptyStateScroll.Visibility = visibility;
        EmptyState.Visibility = visibility;
        if (visible)
        {
            UpdateEmptyStateCompactLayout();
        }
    }

    private void UpdateEmptyStateCompactLayout()
    {
        if (EmptyState.Visibility != Visibility.Visible)
        {
            return;
        }

        var viewportHeight = ViewportSurface.ActualHeight;
        if (viewportHeight <= 0)
        {
            return;
        }

        if (viewportHeight < 180)
        {
            // Ultra-compact mode for minimum 380px height with NoticeBanner/Tabs: prioritize full text + status pill.
            EmptyState.Margin = new Thickness(14, 4, 14, 4);
            EmptyIconTile.Visibility = Visibility.Collapsed;
            EmptyTitleText.Margin = new Thickness(0);
            EmptyTitleText.FontSize = 13.5;
            EmptySubtitleText.Margin = new Thickness(0, 4, 0, 0);
            EmptySubtitleText.FontSize = 11.5;
            EmptySubtitleText.LineHeight = 15.5;
            EmptyListenPill.Margin = new Thickness(0, 6, 0, 0);
            EmptyListenPill.Height = 24;
            EmptyListenPill.CornerRadius = new CornerRadius(12);
            EmptyListenText.FontSize = 11.5;
        }
        else if (viewportHeight < 250)
        {
            // Compact mode for 380px empty height: keep reduced icon tile, title, subtitle, and listen pill unclipped.
            EmptyState.Margin = new Thickness(16, 8, 16, 8);
            EmptyIconTile.Visibility = Visibility.Visible;
            EmptyIconTile.Width = 36;
            EmptyIconTile.Height = 36;
            EmptyIconTile.CornerRadius = new CornerRadius(10);
            EmptyStateIcon.Width = 18;
            EmptyStateIcon.Height = 18;
            EmptyTitleText.Margin = new Thickness(0, 8, 0, 0);
            EmptyTitleText.FontSize = 14;
            EmptySubtitleText.Margin = new Thickness(0, 4, 0, 0);
            EmptySubtitleText.FontSize = 12;
            EmptySubtitleText.LineHeight = 17;
            EmptyListenPill.Margin = new Thickness(0, 8, 0, 0);
            EmptyListenPill.Height = 24;
            EmptyListenPill.CornerRadius = new CornerRadius(12);
            EmptyListenText.FontSize = 11.5;
        }
        else
        {
            EmptyState.Margin = new Thickness(28);
            EmptyIconTile.Visibility = Visibility.Visible;
            EmptyIconTile.Width = 56;
            EmptyIconTile.Height = 56;
            EmptyIconTile.CornerRadius = new CornerRadius(16);
            EmptyStateIcon.Width = 24;
            EmptyStateIcon.Height = 24;
            EmptyTitleText.Margin = new Thickness(0, 16, 0, 0);
            EmptyTitleText.FontSize = 15;
            EmptySubtitleText.Margin = new Thickness(0, 6, 0, 0);
            EmptySubtitleText.FontSize = 12.5;
            EmptySubtitleText.LineHeight = 20;
            EmptyListenPill.Margin = new Thickness(0, 16, 0, 0);
            EmptyListenPill.Height = 28;
            EmptyListenPill.CornerRadius = new CornerRadius(14);
            EmptyListenText.FontSize = 12;
        }
    }

    private void UpdatePauseButtonAvailability()
    {
        PauseToggleButton.IsEnabled = !closed && !isInvalidated && (currentPreview is not null || isPaused);
    }

    private void UpdateFooterVisibility()
    {
        FooterBar.Visibility = currentPreview is not null && !isInvalidated ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateEntryTextVisibility()
    {
        var width = ActualWidth > 0 ? ActualWidth : Width;
        var narrow = width > 0 && width < NarrowHeaderThreshold;
        EntryText.Visibility = narrow || string.IsNullOrWhiteSpace(EntryText.Text)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void ShowNotice(string text) => ShowStyledNotice(text, isAccent: false);

    private void ClearNotice()
    {
        NoticeBannerText.Text = string.Empty;
        NoticeBanner.Visibility = Visibility.Collapsed;
    }

    private void ClearTransientStreamNotice()
    {
        if (!string.IsNullOrWhiteSpace(controlFeedbackNotice))
        {
            ApplyActiveNoticeState();
        }
        else
        {
            ClearNotice();
        }
    }

    private void SetLiveDot(string brushKey)
    {
        LiveIndicatorDot.SetResourceReference(Shape.FillProperty, brushKey);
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
        latestRows = rows;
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

        UpdateWebsiteAccountsButtonAvailability();
        UpdateSitesButtonAvailability();
        EnsureFallbackSiteMembersLoaded();
    }

    private IReadOnlyList<BrowserSiteMemberChoice> GetAvailableSiteMembers()
    {
        var seen = new HashSet<Guid>();
        var result = new List<BrowserSiteMemberChoice>();
        foreach (var row in latestRows)
        {
            if (row.MembershipId != Guid.Empty && seen.Add(row.MembershipId))
            {
                result.Add(new BrowserSiteMemberChoice(row.MembershipId, row.AgentName, AgentId: row.AgentId));
            }
        }

        foreach (var fallback in source.GetBrowserSiteMembers())
        {
            if (fallback.MembershipId != Guid.Empty && seen.Add(fallback.MembershipId))
            {
                result.Add(fallback);
            }
        }

        foreach (var queried in queriedSiteMembers)
        {
            if (queried.MembershipId != Guid.Empty && seen.Add(queried.MembershipId))
            {
                result.Add(queried);
            }
        }

        return result;
    }

    private void EnsureFallbackSiteMembersLoaded()
    {
        if (closed || isInvalidated || !source.SupportsBrowserSites || siteMembersLoadInFlight || GetAvailableSiteMembers().Count > 0)
            return;

        siteMembersLoadInFlight = true;
        _ = LoadFallbackSiteMembersCoreAsync();
    }

    private async Task LoadFallbackSiteMembersCoreAsync()
    {
        try
        {
            var loaded = await source.LoadBrowserSiteMembersAsync(projectId, branchId, lifetime.Token);
            if (closed || isInvalidated || source.Generation != connectionGeneration) return;
            queriedSiteMembers = loaded;
            UpdateSitesButtonAvailability();
        }
        catch (OperationCanceledException) when (closed || lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (!closed && IsAuthorizationFailure(exception))
        {
            EnterConnectionInvalidatedState();
        }
        catch { }
        finally
        {
            siteMembersLoadInFlight = false;
        }
    }

    private void UpdateWebsiteAccountsButtonAvailability()
    {
        var supported = source.SupportsWebsiteSettings;
        WebsiteAccountsButton.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        WebsiteAccountsButton.IsEnabled = supported && !isInvalidated;
        ApplyResponsiveLayout();
    }

    private void OnOpenWebsiteAccounts(object sender, RoutedEventArgs args)
    {
        if (closed || isInvalidated || !source.SupportsWebsiteSettings) return;

        ShowActivated = true;
        Settings.AllSettingsWindow.SetPendingReturnFocusWindow(this);
        var activeSiteOrigin = latestRows.FirstOrDefault(row => row.PreviewId == currentPreview)?.SiteOrigin;
        source.OpenWebsiteSettings(activeSiteOrigin);
    }

    private void UpdateSitesButtonAvailability()
    {
        var supported = source.SupportsBrowserSites;
        SitesButton.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        SitesButton.IsEnabled = supported && !isInvalidated && GetAvailableSiteMembers().Count > 0;
        ApplyResponsiveLayout();
    }

    private void OnOpenBrowserSites(object sender, RoutedEventArgs args)
    {
        if (closed || isInvalidated || !source.SupportsBrowserSites) return;
        if (source.CreateBrowserSitesSource() is not { IsSupported: true } sitesSource) return;

        var choices = GetAvailableSiteMembers();
        if (choices.Count == 0) return;

        ShowActivated = true;
        var preferredMembershipId = latestRows.FirstOrDefault(row => row.PreviewId == currentPreview)?.MembershipId
            ?? choices[0].MembershipId;
        var model = new BrowserSitesViewModel(
            sitesSource,
            projectId,
            branchId,
            conversationName,
            choices,
            preferredMembershipId,
            () => !closed && !isInvalidated && source.Generation == connectionGeneration);
        BrowserSitesWindow.Open(this, model);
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
                UpdateEntryTextVisibility();
                if (hadObservedSession || activeSessionDisappeared)
                {
                    var who = string.IsNullOrWhiteSpace(lastObservedAgentName) ? Loc.T("Preview.0127") : Loc.F("Preview.0128", lastObservedAgentName);
                    ShowEmpty(Loc.T("Preview.0129"), Loc.F("Preview.0130", who), "Brush.Warning", "Brush.Warning", Loc.T("Preview.0335"));
                    ShowNotice(Loc.T("Preview.0131"));
                    StatusText.Text = Loc.T("Preview.0132");
                }
                else
                {
                    ClearNotice();
                    ShowEmpty(Loc.T("Preview.0122"), Loc.T("Preview.0123"), "Brush.Presence.Working", "Brush.AccentStrong", Loc.T("Preview.0334"));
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
                UpdatePauseButtonAvailability();
                UpdateFooterVisibility();
            }

            observedPreviewIds.Add(row.PreviewId);
            ApplyPreviewMetadata(row);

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
                    UpdateModeBadge();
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
                ShowEmpty(Loc.T("Preview.0129"), Loc.F("Preview.0134", row.AgentName), "Brush.Warning", "Brush.Warning", Loc.T("Preview.0335"));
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
                    UpdateModeBadge();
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
        DetachControlChannel(subscribedControlChannel);
        isStreamMode = false;
        isStreamFallbackToHttp = false;
        isStreamReconnecting = false;
        AdvanceTransportEpochAndClearPendingFrames();
        ResetControlContextOnStreamStop();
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
        ResetControlContextOnStreamStop();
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
            IBrowserPreviewControlChannel? controlChannel = null;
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
                    var streamControlAdapter = connection is IBrowserPreviewControlChannel
                        ? null
                        : new StreamBrowserPreviewControlChannel(previewId, connection);
                    controlChannel = (connection as IBrowserPreviewControlChannel) ?? streamControlAdapter!;
                    AttachControlChannel(controlChannel, previewId, connectionEpoch);

                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (closed || isInvalidated || activeStreamCts != streamCts || currentPreview != previewId) return;
                        isStreamFallbackToHttp = false;
                        isStreamMode = true;
                        isStreamReconnecting = false;
                        ResetTabsState();
                        controlSession.BindContext(previewId, connectionEpoch);
                        timer.Stop();
                        if (autoPollEnabled) streamListTimer.Start();
                        UpdateControlUi();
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
                                streamControlAdapter?.OnStateMessage(preview, stream);
                                var initialReq = currentPreferences.ToRequest(controlChannel.SupportsOriginalQuality);
                                BrowserPreviewStreamSettingsRequest? pendingInitialOverride = null;
                                if (!sentInitialPreferences && stream is { Capable: true, Requested.Revision: <= 1 } &&
                                    (stream.Requested.Fps != initialReq.Fps ||
                                     stream.Requested.Height != initialReq.Height ||
                                     !string.Equals(stream.Requested.Quality, initialReq.Quality, StringComparison.Ordinal)))
                                {
                                    sentInitialPreferences = true;
                                    pendingInitialOverride = initialReq;
                                    _ = SendStreamSettingsSafeAsync(connection, initialReq);
                                }
                                else if (stream is { Capable: true })
                                {
                                    sentInitialPreferences = true;
                                }

                                _ = Dispatcher.BeginInvoke(() => ApplyStreamState(previewId, streamCts, preview, stream, pendingInitialOverride));
                                break;
                            }
                            case "stats":
                            {
                                if (message.Stats is { } stats)
                                {
                                    streamControlAdapter?.OnStatsMessage(stats);
                                    _ = Dispatcher.BeginInvoke(() =>
                                    {
                                        if (closed || activeStreamCts != streamCts || currentStreamState is null) return;
                                        currentStreamState = currentStreamState with { Stats = stats };
                                        UpdateSettingsUiAvailability();
                                    });
                                }
                                break;
                            }
                            case "control":
                            {
                                streamControlAdapter?.OnControlMessage(message.Control);
                                break;
                            }
                            case "navigation_notice":
                            {
                                _ = Dispatcher.BeginInvoke(() =>
                                {
                                    if (!closed && !isInvalidated && activeStreamCts == streamCts && currentPreview == previewId)
                                        ShowNavigationNotice(message.NavigationNotice);
                                });
                                break;
                            }
                            case "control_rejected":
                            {
                                streamControlAdapter?.OnControlRejectedMessage(message.ControlRejected);
                                break;
                            }
                            case "input_ack":
                            {
                                streamControlAdapter?.OnInputAckMessage(message.InputAck);
                                break;
                            }
                            case "error":
                            {
                                var errorCode = message.ErrorCode;
                                var errorMessage = message.ErrorMessage;
                                _ = Dispatcher.BeginInvoke(() => ApplyStreamError(previewId, streamCts, errorCode, errorMessage));
                                break;
                            }
                            case "tabs_state":
                            {
                                if (message.TabsState is { } tabs && ReceiveTabEpoch(connectionEpoch, tabs))
                                {
                                    await Dispatcher.InvokeAsync(() =>
                                    {
                                        if (!closed && !isInvalidated && activeStreamCts == streamCts && currentPreview == previewId
                                            && connectionEpoch == Volatile.Read(ref transportEpoch))
                                            ApplyTabsState(tabs);
                                    });
                                }
                                break;
                            }
                            case "tab_action_ack":
                            {
                                if (message.TabActionAck is { } ack)
                                    _ = Dispatcher.BeginInvoke(() => ApplyTabActionAck(connectionEpoch, ack));
                                break;
                            }
                            case "frame":
                            {
                                if (message.FramePayload is { Length: > 0 } payload && !isPaused
                                    && message.FrameHeader.Reserved == Volatile.Read(ref receivedTabEpoch))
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
                DetachControlChannel(controlChannel);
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

    private void ApplyStreamState(
        Guid previewId,
        CancellationTokenSource streamCts,
        BrowserPreviewView? preview,
        BrowserPreviewStreamState? stream,
        BrowserPreviewStreamSettingsRequest? pendingInitialOverride = null)
    {
        if (closed || activeStreamCts != streamCts || currentPreview != previewId) return;
        isStreamFallbackToHttp = false;
        isStreamMode = true;
        isStreamReconnecting = false;
        timer.Stop();
        if (autoPollEnabled && !streamListTimer.IsEnabled) streamListTimer.Start();
        if (preview is not null)
        {
            ApplyPreviewMetadata(preview);
            displayedSequence = Math.Max(displayedSequence, preview.Sequence);
            if (displayedWidth == 0 && preview.Width > 0)
            {
                displayedWidth = preview.Width;
                displayedHeight = preview.Height;
            }
        }
        if (stream is not null)
        {
            if (!string.IsNullOrWhiteSpace(stream.Stats?.Encoding))
            {
                lastFrameEncoding = stream.Stats!.Encoding;
            }
            else if (!string.IsNullOrWhiteSpace(stream.Applied?.Encoding))
            {
                lastFrameEncoding = stream.Applied!.Encoding;
            }

            currentStreamState = pendingInitialOverride is not null
                ? stream with
                {
                    Requested = new BrowserPreviewStreamSettings
                    {
                        Revision = stream.Requested.Revision,
                        Fps = pendingInitialOverride.Fps,
                        Height = pendingInitialOverride.Height,
                        Quality = pendingInitialOverride.Quality
                    }
                }
                : stream;
            if (stream.Capable)
            {
                var effectiveRequested = currentStreamState.Requested;
                SyncSettingsRadios(effectiveRequested.Fps, effectiveRequested.Height, effectiveRequested.Quality);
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
                    ClearTransientStreamNotice();
                }
            }
        }
        UpdateSettingsUiAvailability();
        UpdateControlUi();
        UpdateStatusBar();
    }

    private void ApplyPreviewMetadata(BrowserPreviewView preview)
    {
        lastObservedAgentName = preview.AgentName;
        lastObservedAction = preview.Action;
        EntryText.Text = preview.Entry;
        EntryText.ToolTip = !string.IsNullOrWhiteSpace(preview.SiteOrigin) &&
            !string.Equals(preview.SiteOrigin, preview.Entry, StringComparison.Ordinal)
            ? $"{preview.SiteOrigin}\n{preview.Entry}"
            : preview.Entry;
        UpdateEntryTextVisibility();
    }

    private void ApplyStreamError(Guid previewId, CancellationTokenSource streamCts, string? errorCode, string? errorMessage)
    {
        if (closed || isInvalidated || activeStreamCts != streamCts || currentPreview != previewId) return;
        if (!isPaused)
        {
            SetLiveDot("Brush.Warning");
            var text = !string.IsNullOrWhiteSpace(errorMessage)
                ? errorMessage
                : (!string.IsNullOrWhiteSpace(errorCode) ? errorCode : Loc.T("Preview.0136"));
            ShowNotice(text);
        }
        if (currentStreamState is { Capable: true } state)
        {
            SyncSettingsRadios(state.Requested.Fps, state.Requested.Height, state.Requested.Quality);
        }
        UpdateSettingsUiAvailability();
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
        if (ready is null || ready.PreviewId != currentPreview || ready.TransportEpoch != Volatile.Read(ref transportEpoch)
            || ready.Header.Reserved != Volatile.Read(ref receivedTabEpoch)
            || ready.Header.Reserved != (tabsState?.Epoch ?? 0)) return;

        var resolutionChanged = displayedWidth != ready.Header.Width || displayedHeight != ready.Header.Height;
        var encodingChanged = !string.Equals(lastFrameEncoding, ready.Header.MediaType, StringComparison.Ordinal);
        ApplyFrameImage(ready.Image);
        RecordPresentedFrame();
        hadObservedSession = true;
        displayedWidth = ready.Header.Width;
        displayedHeight = ready.Header.Height;
        if (tabsState is not null)
        {
            // Receiver tab-stream frames are captured at the active page's CSS viewport.
            logicalViewportWidth = ready.Header.Width;
            logicalViewportHeight = ready.Header.Height;
            presentedTabEpoch = ready.Header.Reserved;
            UpdateTabAvailability();
        }
        lastFrameEncoding = ready.Header.MediaType;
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
            ClearTransientStreamNotice();
            UpdateModeBadge();
        }
        if (encodingChanged) UpdateSettingsUiAvailability();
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
        var baseStatus = displayedWidth > 0 && displayedHeight > 0
            ? Loc.F("Preview.0217", connectionLabel, fps, displayedWidth, displayedHeight, who)
            : Loc.F("Preview.0218", connectionLabel, displayedWidth, displayedHeight, who);
        if (logicalViewportWidth > 0 && logicalViewportHeight > 0 &&
            (logicalViewportWidth != displayedWidth || logicalViewportHeight != displayedHeight))
        {
            baseStatus += " · " + Loc.F("Preview.0239", logicalViewportWidth, logicalViewportHeight);
        }
        StatusText.Text = baseStatus;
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
        TakeoverToggleButton.IsEnabled = false;
        PauseToggleButton.IsEnabled = false;
        SettingsButton.IsEnabled = false;
        RefreshButton.IsEnabled = false;
        UpdateWebsiteAccountsButtonAvailability();
        UpdateSitesButtonAvailability();
        EntryText.Text = string.Empty;
        UpdateEntryTextVisibility();
        UpdatePauseButtonAvailability();
        UpdateFooterVisibility();
        UpdateModeBadge();
        ShowEmpty(Loc.T("Preview.0138"), Loc.T("Preview.0139"), "Brush.Danger", "Brush.Danger");
        ShowNotice(Loc.T("Preview.0140"));
        StatusText.Text = Loc.T("Preview.0140");
    }

    private void ApplyResponsiveLayout()
    {
        var width = ActualWidth > 0 ? ActualWidth : Width;
        var height = ActualHeight > 0 ? ActualHeight : Height;
        var narrow = width > 0 && width < NarrowHeaderThreshold;
        var compactHeight = height > 0 && height < 440;

        ToolbarPanel.Padding = compactHeight ? new Thickness(12, 6, 12, 6) : new Thickness(16, 8, 16, 8);
        NoticeBanner.Margin = compactHeight ? new Thickness(12, 6, 12, 0) : new Thickness(16, 10, 16, 0);
        ViewportContainer.Margin = compactHeight ? new Thickness(12, 8, 12, 12) : new Thickness(16, 14, 16, 16);

        ConversationSubtitlePanel.Visibility = narrow || string.IsNullOrWhiteSpace(conversationName)
            ? Visibility.Collapsed
            : Visibility.Visible;
        UpdateEntryTextVisibility();

        var horizontalPad = ToolbarPanel.Padding.Left + ToolbarPanel.Padding.Right
            + WindowSurface.Padding.Left + WindowSurface.Padding.Right;
        var availableToolbarWidth = ToolbarGrid.ActualWidth > 0
            ? ToolbarGrid.ActualWidth
            : (width > 0 ? Math.Max(0, width - horizontalPad) : 0);

        const double minPickerSingleRowWidth = 220;
        const double leftSlotRightMargin = 12;
        var actionsWidth = ComputeSingleRowActionsWidth();
        var wrapToolbar = availableToolbarWidth > 0
            && availableToolbarWidth < (minPickerSingleRowWidth + leftSlotRightMargin + actionsWidth + 2);
        if (wrapToolbar)
        {
            ToolbarActionsColumn.Width = new GridLength(0);
            Grid.SetRow(ToolbarLeftSlot, 0);
            Grid.SetColumn(ToolbarLeftSlot, 0);
            ToolbarLeftSlot.Margin = compactHeight ? new Thickness(0, 0, 0, 4) : new Thickness(0, 0, 0, 8);

            PreviewPicker.MinWidth = width < 520 ? 160 : minPickerSingleRowWidth;
            PreviewPicker.MaxWidth = Math.Max(160, Math.Min(340, availableToolbarWidth));

            Grid.SetRow(ToolbarActionsPanel, 1);
            Grid.SetColumn(ToolbarActionsPanel, 0);
            ToolbarActionsPanel.HorizontalAlignment = HorizontalAlignment.Left;
        }
        else
        {
            ToolbarActionsColumn.Width = GridLength.Auto;
            Grid.SetRow(ToolbarLeftSlot, 0);
            Grid.SetColumn(ToolbarLeftSlot, 0);
            ToolbarLeftSlot.Margin = new Thickness(0, 0, leftSlotRightMargin, 0);

            var maxLeftWidth = availableToolbarWidth > 0
                ? Math.Max(minPickerSingleRowWidth, availableToolbarWidth - leftSlotRightMargin - actionsWidth)
                : 340;
            PreviewPicker.MinWidth = minPickerSingleRowWidth;
            PreviewPicker.MaxWidth = Math.Min(340, maxLeftWidth);

            Grid.SetRow(ToolbarActionsPanel, 0);
            Grid.SetColumn(ToolbarActionsPanel, 1);
            ToolbarActionsPanel.HorizontalAlignment = HorizontalAlignment.Right;
        }
        UpdateToolbarDividers();
        UpdateEmptyStateCompactLayout();
    }

    private static double MeasuredElementWidth(FrameworkElement element)
    {
        if (element.Visibility != Visibility.Visible)
        {
            return 0;
        }

        var width = element.ActualWidth;
        if (width <= 0 || !element.IsMeasureValid)
        {
            element.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            width = element.DesiredSize.Width;
        }

        return width > 0 ? width + element.Margin.Left + element.Margin.Right : 0;
    }

    private double ComputeSingleRowActionsWidth()
    {
        const double dividerWidth = 13; // Width=1 + Margin=6,0
        var group1 = MeasuredElementWidth(ZoomSegment) + MeasuredElementWidth(PauseToggleButton);
        var group2 = MeasuredElementWidth(WebsiteAccountsButton)
            + MeasuredElementWidth(SitesButton)
            + MeasuredElementWidth(SettingsButton)
            + MeasuredElementWidth(RefreshButton);
        var group3 = MeasuredElementWidth(TakeoverToggleButton);

        var total = group1 + group2 + group3;
        if (group1 > 0 && group2 > 0) total += dividerWidth;
        if (group2 > 0 && group3 > 0) total += dividerWidth;
        else if (group1 > 0 && group3 > 0) total += dividerWidth;
        return total;
    }

    private void UpdateToolbarDividers()
    {
        var available = ToolbarActionsPanel.ActualWidth;
        if (available <= 0 || ZoomSegment.ActualWidth <= 0 || TakeoverToggleButton.ActualWidth <= 0)
        {
            return;
        }

        const double dividerWidth = 13; // Width=1 + Margin=6,0
        var group1 = MeasuredElementWidth(ZoomSegment) + MeasuredElementWidth(PauseToggleButton);
        var group2Items = new FrameworkElement[] { WebsiteAccountsButton, SitesButton, SettingsButton, RefreshButton };
        var firstGroup2 = group2Items.FirstOrDefault(item => item.Visibility == Visibility.Visible);
        var firstGroup2Width = firstGroup2 is not null ? MeasuredElementWidth(firstGroup2) : 0;
        var group2 = group2Items.Sum(MeasuredElementWidth);
        var group3 = MeasuredElementWidth(TakeoverToggleButton);

        ToolbarGroup1Divider.Visibility = firstGroup2Width > 0 && group1 + dividerWidth + firstGroup2Width <= available + 0.5
            ? Visibility.Visible
            : Visibility.Collapsed;
        var g1Divider = ToolbarGroup1Divider.Visibility == Visibility.Visible ? dividerWidth : 0;
        ToolbarGroup2Divider.Visibility = group3 > 0 && group1 + g1Divider + group2 + dividerWidth + group3 <= available + 0.5
            ? Visibility.Visible
            : Visibility.Collapsed;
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
        "navigate" => Loc.T("Preview.0240"),
        "back" => Loc.T("Preview.0241"),
        "forward" => Loc.T("Preview.0242"),
        "hover" => Loc.T("Preview.0243"),
        "type" => Loc.T("Preview.0244"),
        "press" => Loc.T("Preview.0245"),
        "select" => Loc.T("Preview.0246"),
        "drag" => Loc.T("Preview.0247"),
        "wait" => Loc.T("Preview.0248"),
        "control_acquired" => Loc.T("Preview.0249"),
        "control_released" => Loc.T("Preview.0250"),
        _ => Loc.T("Preview.0146")
    };

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        if (OwnedWindowFocus.GetReturnTarget(this) is { } caller) caller.Closed -= OnCallerClosed;
        SettingsPopup.IsOpen = false;
        DisposeControlHost();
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
