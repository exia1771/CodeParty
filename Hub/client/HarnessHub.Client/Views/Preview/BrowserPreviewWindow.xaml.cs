using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Preview;

/// <summary>Data source abstraction for <see cref="BrowserPreviewWindow"/> (wraps <see cref="ServiceGateway"/> in production).</summary>
internal interface IBrowserPreviewSource
{
    object ScopeIdentity { get; }
    long Generation { get; }
    Task<IReadOnlyList<BrowserPreviewView>> ListAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken);
    Task<BrowserPreviewFrameView?> ReadAsync(Guid projectId, Guid branchId, Guid previewId, long afterSequence, CancellationToken cancellationToken);
}

internal sealed class GatewayBrowserPreviewSource(ServiceGateway gateway) : IBrowserPreviewSource
{
    public object ScopeIdentity => gateway;
    public long Generation => gateway.Generation;

    public Task<IReadOnlyList<BrowserPreviewView>> ListAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken) =>
        gateway.AdminAsync(admin => admin.ListBrowserPreviewsAsync(projectId, branchId, cancellationToken));

    public Task<BrowserPreviewFrameView?> ReadAsync(Guid projectId, Guid branchId, Guid previewId, long afterSequence, CancellationToken cancellationToken) =>
        gateway.AdminAsync(admin => admin.ReadBrowserPreviewAsync(projectId, branchId, previewId, afterSequence, cancellationToken));
}

/// <summary>
/// Standalone non-modal read-only observer for live Receiver-managed Browser Use sessions.
/// Deduplicates by <c>(source, connectionGeneration, projectId, branchId)</c>, supports Fit / 1:1 zoom,
/// pause/resume polling, explicit closed/stale/error states, Esc close, owner focus restoration, and multi-monitor maximize.
/// Never executes browser operations on the Hub server and never resizes the chat pane.
/// </summary>
public partial class BrowserPreviewWindow : Window
{
    private const double NarrowHeaderThreshold = 680;
    private static readonly List<BrowserPreviewWindow> OpenWindows = [];

    private sealed record Option(Guid Id, string Label);

    private readonly IBrowserPreviewSource source;
    private readonly Guid projectId;
    private readonly Guid branchId;
    private readonly long connectionGeneration;
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer timer;
    private Option[] options = [];
    private Guid? currentPreview;
    private string? lastObservedAgentName;
    private long displayedSequence;
    private bool hadObservedSession;
    private bool isPaused;
    private bool isActualSize;
    private bool isInvalidated;
    private bool refreshing;
    private bool changingSelection;
    private bool closed;

    private BrowserPreviewWindow(IBrowserPreviewSource source, Guid projectId, Guid branchId, string conversation, Window? owner, int cascadeIndex)
    {
        InitializeComponent();
        this.source = source;
        this.projectId = projectId;
        this.branchId = branchId;
        connectionGeneration = source.Generation;

        Title = $"Browser Use · {conversation}";
        ConversationText.Text = conversation;
        StatusText.Text = Loc.T("Preview.0124");

        if (owner is { IsLoaded: true })
        {
            Owner = owner;
            ShowActivated = owner.ShowActivated;
            ShowInTaskbar = true;
        }
        else
        {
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

        StateChanged += (_, _) => UpdateCaptionMaximizeButtons();
        SizeChanged += (_, _) => ApplyResponsiveLayout();
        SourceInitialized += OnSourceInitialized;
        PreviewKeyDown += OnPreviewKeyDown;
        Loaded += (_, _) =>
        {
            ApplyResponsiveLayout();
            UpdateCaptionMaximizeButtons();
            if (!isPaused && !isInvalidated) timer.Start();
            _ = RefreshAsync();
        };

        UpdateCaptionMaximizeButtons();
    }

    internal static int OpenCount => OpenWindows.Count;

    internal long DisplayedSequenceForTest => displayedSequence;

    internal bool HasFrameForTest => BrowserFrame.Source is not null;

    internal bool IsInvalidatedForTest => isInvalidated;

    internal bool IsPausedForTest => isPaused;

    internal bool IsActualSizeForTest => isActualSize;

    internal string StatusTextForTest => StatusText.Text;

    internal string NoticeBannerTextForTest => NoticeBanner.Visibility == Visibility.Visible ? NoticeBannerText.Text : string.Empty;

    internal string EmptyTitleTextForTest => EmptyState.Visibility == Visibility.Visible ? EmptyTitleText.Text : string.Empty;

    public static void Open(ServiceGateway gateway, Guid projectId, Guid branchId, string conversation, Window? owner)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        _ = OpenWithSource(new GatewayBrowserPreviewSource(gateway), projectId, branchId, conversation, owner);
    }

    internal static BrowserPreviewWindow OpenWithSource(
        IBrowserPreviewSource source,
        Guid projectId,
        Guid branchId,
        string conversation,
        Window? owner = null,
        bool autoPoll = true)
    {
        ArgumentNullException.ThrowIfNull(source);
        var existing = OpenWindows.FirstOrDefault(window =>
            ReferenceEquals(window.source.ScopeIdentity, source.ScopeIdentity)
            && window.connectionGeneration == source.Generation
            && window.projectId == projectId
            && window.branchId == branchId
            && !window.closed);
        if (existing is not null)
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return existing;
        }

        var window = new BrowserPreviewWindow(source, projectId, branchId, conversation, owner, OpenWindows.Count);
        if (!autoPoll)
        {
            window.timer.Stop();
            window.timer.Interval = TimeSpan.FromMinutes(10);
        }

        OpenWindows.Add(window);
        window.Show();
        return window;
    }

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

    private void OnRefresh(object sender, RoutedEventArgs args) => _ = RefreshAsync(ignorePause: true);

    private void OnTogglePause(object sender, RoutedEventArgs args)
    {
        if (closed || isInvalidated) return;
        isPaused = !isPaused;
        if (isPaused)
        {
            timer.Stop();
            PauseToggleIcon.Kind = "Play";
            PauseToggleText.Text = Loc.T("Chat.0665");
            System.Windows.Automation.AutomationProperties.SetName(PauseToggleButton, Loc.T("Preview.0125"));
            LiveModeBadgeText.Text = Loc.T("Member.0063");
            SetLiveDot("Brush.Warning");
            ShowNotice(Loc.T("Preview.0126"));
        }
        else
        {
            PauseToggleIcon.Kind = "Pause";
            PauseToggleText.Text = Loc.T("Preview.0116");
            System.Windows.Automation.AutomationProperties.SetName(PauseToggleButton, Loc.T("Preview.0115"));
            LiveModeBadgeText.Text = Loc.T("Preview.0109");
            SetLiveDot(BrowserFrame.Source is not null ? "Brush.AccentStrong" : "Brush.TextSubtle");
            ClearNotice();
            timer.Start();
            _ = RefreshAsync(ignorePause: true);
        }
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
        currentPreview = null;
        displayedSequence = 0;
        BrowserFrame.Source = null;
        BrowserFrameActual.Source = null;
        BrowserFrame.Visibility = Visibility.Collapsed;
        ActualSizeScroll.Visibility = Visibility.Collapsed;
        SequenceText.Text = string.Empty;
        EmptyState.Visibility = Visibility.Visible;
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
            var nextOptions = rows.Select(row => new Option(row.PreviewId, $"{row.AgentName} · {row.Title}")).ToArray();
            var previousSelectedId = (PreviewPicker.SelectedItem as Option)?.Id;
            var activeSessionDisappeared = currentPreview is { } watchedId
                && rows.All(row => row.PreviewId != watchedId);

            if (!options.SequenceEqual(nextOptions))
            {
                changingSelection = true;
                try
                {
                    options = nextOptions;
                    PreviewPicker.ItemsSource = options;
                    PreviewPicker.IsEnabled = options.Length > 0;
                    PreviewPicker.SelectedItem = options.FirstOrDefault(option => option.Id == previousSelectedId)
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

            if (PreviewPicker.SelectedItem is not Option option
                || rows.FirstOrDefault(row => row.PreviewId == option.Id) is not { } row)
            {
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

            if (currentPreview != row.PreviewId)
            {
                ClearFrameOnly();
                currentPreview = row.PreviewId;
            }

            lastObservedAgentName = row.AgentName;
            EntryText.Text = row.Entry;
            EntryText.ToolTip = row.Entry;
            StatusText.Text = Loc.F("Preview.0133", row.AgentName, ActionText(row.Action), row.Width, row.Height, row.UpdatedAt.ToLocalTime());
            SequenceText.Text = $"#{row.Sequence}";

            if (row.Sequence <= displayedSequence)
            {
                if (!isPaused)
                {
                    ClearNotice();
                    SetLiveDot(BrowserFrame.Source is not null ? "Brush.AccentStrong" : "Brush.TextSubtle");
                }
                return;
            }

            var frame = await source.ReadAsync(projectId, branchId, row.PreviewId, displayedSequence, lifetime.Token);
            if (closed) return;
            if (source.Generation != connectionGeneration)
            {
                EnterConnectionInvalidatedState();
                return;
            }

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

            using var stream = new MemoryStream(Convert.FromBase64String(base64), writable: false);
            var image = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (image.PixelWidth != frame.Preview.Width || image.PixelHeight != frame.Preview.Height)
            {
                throw new InvalidDataException("Unexpected frame dimensions.");
            }

            image.Freeze();
            ApplyFrameImage(image);
            displayedSequence = frame.Preview.Sequence;
            hadObservedSession = true;
            SequenceText.Text = $"#{displayedSequence}";
            StatusText.Text = Loc.F("Preview.0133", frame.Preview.AgentName, ActionText(frame.Preview.Action), frame.Preview.Width, frame.Preview.Height, frame.Preview.UpdatedAt.ToLocalTime());
            if (!isPaused)
            {
                ClearNotice();
                SetLiveDot("Brush.AccentStrong");
            }
        }
        catch (OperationCanceledException) when (closed || lifetime.IsCancellationRequested)
        {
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

    private void EnterConnectionInvalidatedState()
    {
        isInvalidated = true;
        timer.Stop();
        ClearFrameOnly();
        PreviewPicker.ItemsSource = null;
        PreviewPicker.IsEnabled = false;
        PauseToggleButton.IsEnabled = false;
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
        timer.Stop();
        lifetime.Cancel();
        BrowserFrame.Source = null;
        BrowserFrameActual.Source = null;
        OpenWindows.Remove(this);
        lifetime.Dispose();
        base.OnClosed(e);
    }
}
