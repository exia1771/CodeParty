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
        StatusText.Text = "正在监听此会话分支。";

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
            PauseToggleText.Text = "继续";
            System.Windows.Automation.AutomationProperties.SetName(PauseToggleButton, "恢复画面更新");
            LiveModeBadgeText.Text = "已暂停";
            SetLiveDot("Brush.Warning");
            ShowNotice("已暂停自动刷新画面，不影响好友接收端浏览器继续运行；点击「继续」或按 F5 恢复。");
        }
        else
        {
            PauseToggleIcon.Kind = "Pause";
            PauseToggleText.Text = "暂停";
            System.Windows.Automation.AutomationProperties.SetName(PauseToggleButton, "暂停画面更新");
            LiveModeBadgeText.Text = "实时只读";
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
                    var who = string.IsNullOrWhiteSpace(lastObservedAgentName) ? "好友的浏览器会话" : $"{lastObservedAgentName} 的浏览器会话";
                    ShowEmpty("浏览器会话已关闭或已断开", $"{who}已结束或接收端断开连接。若好友重新打开页面，画面会自动恢复。", "Brush.Warning");
                    ShowNotice("浏览器已关闭或接收端已断开，正在继续监听新的浏览器会话。");
                    StatusText.Text = "浏览器已关闭或接收端已断开。";
                }
                else
                {
                    ClearNotice();
                    ShowEmpty("暂无运行中的浏览器会话", "好友通过接收端 Browser Use 打开网页项目后，实时画面将在此只读显示。");
                    StatusText.Text = "正在监听此会话分支。";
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
            StatusText.Text = $"{row.AgentName} · {ActionText(row.Action)} · {row.Width} × {row.Height} · 更新于 {row.UpdatedAt.ToLocalTime():HH:mm:ss}";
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
                ShowEmpty("浏览器会话已关闭或已断开", $"{row.AgentName} 的浏览器已关闭或接收端已断开连接。", "Brush.Warning");
                ShowNotice("当前浏览器会话已关闭或接收端已断开。");
                StatusText.Text = "浏览器已关闭或接收端已断开。";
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
            StatusText.Text = $"{frame.Preview.AgentName} · {ActionText(frame.Preview.Action)} · {frame.Preview.Width} × {frame.Preview.Height} · 更新于 {frame.Preview.UpdatedAt.ToLocalTime():HH:mm:ss}";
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
            ShowNotice("暂时无法获取最新浏览器画面，正在自动重试。");
            StatusText.Text = "暂时无法获取浏览器画面，正在重试。";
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
        LiveModeBadgeText.Text = "连接已失效";
        ShowEmpty("连接已切换", "当前服务连接已发生变化，请关闭此窗口并从当前会话重新打开 Browser Use。", "Brush.Danger");
        ShowNotice("连接已切换，请从当前会话重新打开浏览器窗口。");
        StatusText.Text = "连接已切换，请从当前会话重新打开浏览器窗口。";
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
        "open" => "已打开",
        "reload" => "刷新页面",
        "click" => "点击",
        "fill" => "输入",
        "scroll" => "滚动",
        "snapshot" => "读取页面",
        "idle" => "运行中",
        _ => "浏览器"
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
