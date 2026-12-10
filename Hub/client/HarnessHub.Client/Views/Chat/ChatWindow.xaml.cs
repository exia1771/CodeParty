using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// A conversation (or one of its branches) in its own window; the main window owns its lifetime and live connection.
/// It carries the same 全景 / 群资源 side panel as the main window (2026-11-06), docked while the window is wide enough
/// for the chat's minimum width plus the panel's, collapsed otherwise. Showing, minimizing, hiding and closing are
/// reported so the shown branch counts as foreground only while visible.
/// Since 2026-11-08 it uses the main window's chrome (no system title bar, own caption buttons, header drag) and shows
/// friend details in its own overlay instead of activating the main window.
/// </summary>
public partial class ChatWindow : Window
{
    private readonly Action<Window>? applyTitleBar;
    private HwndSource? frameSource;
    private bool frameUpdatePending;
    private bool isClosed;
    private IInputElement? focusBeforeDetail;
    private Decisions.DecisionProjectRulesWindow? decisionRulesWindow;

    public ChatWindow(ChatWindowViewModel viewModel, Action<Window>? applyTitleBar = null)
    {
        InitializeComponent();
        this.applyTitleBar = applyTitleBar;
        // 2026-11-24: focus inside hidden floating tiles goes back to the chat composer.
        OverviewPane.FocusStranded += (_, _) => Chat.FocusComposer();
        OverviewPane.TileLayoutStore = viewModel.TileLayoutStore;
        OverviewPane.HostWindow = this;
        OverviewPane.EnsureHostVisible = () =>
        {
            viewModel.ShowMembersTile();
        };
        OverviewPane.NavigateToMessage = (group, messageId, token) => Chat.JumpToMessageAsync(group, messageId, token);
        ViewModel = viewModel;
        DataContext = viewModel;
        SourceInitialized += (_, _) =>
        {
            frameSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            frameSource?.AddHook(OnWindowFrameMessage);
            FitWindowFrame();
            Behaviors.WindowCorners.Apply(this);
        };
        Loaded += (_, _) =>
        {
            Chat.FocusComposer();
            ApplyLayout();
            ReportOnScreen();
            viewModel.LoadRightTab();
        };
        StateChanged += (_, _) =>
        {
            FitWindowFrame();
            ScheduleWindowFrame();
            ReportOnScreen();
        };
        IsVisibleChanged += (_, _) => ReportOnScreen();
        Closing += (_, _) =>
        {
            ViewModel.SetOnScreen(false);
            ViewModel.TileLayoutStore.Flush();
        };
        Closed += (_, _) =>
        {
            isClosed = true;
            OverviewPane.TileLayoutStore = null;
            if (frameSource is { IsDisposed: false } source) source.RemoveHook(OnWindowFrameMessage);
            viewModel.PropertyChanged -= OnViewModelChanged;
            viewModel.DecisionRulesRequested -= ShowDecisionProjectRules;
            decisionRulesWindow?.Close();
            decisionRulesWindow = null;
        };
        Root.SizeChanged += (_, _) => ApplyLayout();
        Root.LayoutUpdated += (_, _) => UpdateChatInset();
        OverviewSplitter.DragCompleted += (_, _) => RememberWidth();
        OverviewSplitter.KeyUp += (_, _) => RememberWidth();
        // 搜索聊天记录 (2026-11-10): Ctrl+F anywhere in this window, side panel included, opens its chat's search palette.
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.F || Keyboard.Modifiers != ModifierKeys.Control || viewModel.Search.CanOpen != true) return;
            Chat.OpenSearchPalette();
            args.Handled = true;
        };
        PreviewKeyDown += OnPreviewKeyDown;
        viewModel.PropertyChanged += OnViewModelChanged;
        viewModel.DecisionRulesRequested += ShowDecisionProjectRules;
    }

    private void ShowDecisionProjectRules(ViewModels.Decisions.DecisionProjectRulesViewModel model)
    {
        if (decisionRulesWindow is not null)
        {
            if (decisionRulesWindow.WindowState == WindowState.Minimized) decisionRulesWindow.WindowState = WindowState.Normal;
            decisionRulesWindow.Activate();
            return;
        }

        var window = new Decisions.DecisionProjectRulesWindow(model, w => applyTitleBar?.Invoke(w)) { Owner = this };
        window.SourceInitialized += (_, _) => applyTitleBar?.Invoke(window);
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(decisionRulesWindow, window)) decisionRulesWindow = null;
        };
        decisionRulesWindow = window;
        window.Show();
    }

    public ChatWindowViewModel ViewModel { get; }

    internal bool IsClosed => isClosed;

    /// <summary>Floating tiles overlay the chat instead of docking a separate column.</summary>
    public bool IsOverviewDocked => false;

    /// <summary>True while the floating overview tiles overlay is shown over this chat window.</summary>
    public bool IsTilesVisible => OverviewPane.Visibility == Visibility.Visible;

    /// <summary>Follows the main window's material: the group-colored backdrop shows only while material is active.</summary>
    public void ApplyMaterial(bool materialActive, bool isDark, bool seeThrough = false)
    {
        FrameRoot.SetResourceReference(System.Windows.Controls.Panel.BackgroundProperty, seeThrough ? "Brush.Backdrop" : "Brush.BackdropSolid");
        CaptionButtons.Visibility = seeThrough ? Visibility.Collapsed : Visibility.Visible;
        Backdrop.Visibility = materialActive ? Visibility.Visible : Visibility.Collapsed;
        Backdrop.Intensity = seeThrough ? isDark ? (byte)0x26 : (byte)0x34 : isDark ? (byte)0x12 : (byte)0x18;
        Backdrop.Refresh();
        ApplyLayout();
    }

    private void ReportOnScreen() => ViewModel.SetOnScreen(IsVisible && WindowState != WindowState.Minimized);

    private void ApplyLayout()
    {
        OverviewPane.Visibility = ViewModel.IsTilesVisible ? Visibility.Visible : Visibility.Collapsed;
        OverviewSplitter.Visibility = Visibility.Collapsed;
        OverviewColumn.MinWidth = 0;
        OverviewColumn.MaxWidth = 0;
        OverviewColumn.Width = new GridLength(0);
        SplitterColumn.Width = new GridLength(0);

        // The chat header spans the whole row, so it always keeps the slot for the caption buttons.
        var captionWidth = Appearance.AppearanceManager.SystemCaptionButtonsWidth(this) ?? CaptionArea.ButtonsWidth;
        CaptionArea.SetInset(Chat, captionWidth);
        CaptionArea.SetInset(OverviewPane, 0);
        UpdateChatInset();
    }

    /// <summary>Floating tiles overlay the chat below its header without reducing chat width.</summary>
    private void UpdateChatInset()
    {
        Chat.BodyInsetRight = 0;
        var top = Chat.Header.IsVisible ? Chat.Header.ActualHeight + Chat.Header.Margin.Top + Chat.Header.Margin.Bottom : 0;
        var bottom = Chat.ActivityOverflowBottomInset();
        if (Math.Abs(OverviewPane.Margin.Top - top) > 0.25 || Math.Abs(OverviewPane.Margin.Bottom - bottom) > 0.25)
        {
            OverviewPane.Margin = new Thickness(0, top, 0, bottom);
        }
    }

    private void RememberWidth()
    {
    }

    private Shell.DialogHostWindow? memberDetailWindow;

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName == nameof(ChatWindowViewModel.IsTilesVisible))
        {
            ApplyLayout();
            return;
        }

        if (eventArgs.PropertyName != nameof(ChatWindowViewModel.IsMemberDetailOpen)) return;
        if (ViewModel.IsMemberDetailOpen)
        {
            if (memberDetailWindow is not null)
            {
                if (memberDetailWindow.WindowState == WindowState.Minimized)
                {
                    memberDetailWindow.WindowState = WindowState.Normal;
                }

                memberDetailWindow.Activate();
                return;
            }

            focusBeforeDetail = Keyboard.FocusedElement;
            var view = new Members.MemberDetailView();
            var window = new Shell.DialogHostWindow(this, Loc.T("Shell.0119"), view, ViewModel, 640, 680, 460, 420,
                canClose: null,
                onUserClose: () => ViewModel.DetailMember = null,
                focusInitial: view.FocusFirst);
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(memberDetailWindow, window)) memberDetailWindow = null;
                var target = focusBeforeDetail;
                focusBeforeDetail = null;
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    if (!IsActive) return;
                    if (target is UIElement { IsVisible: true } element) element.Focus();
                    else Chat.FocusComposer();
                });
            };
            memberDetailWindow = window;
            window.Show();
            return;
        }

        if (memberDetailWindow is { } open)
        {
            memberDetailWindow = null;
            open.ForceClose();
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs eventArgs)
    {
        if (eventArgs.Key != Key.Escape || !ViewModel.IsMemberDetailOpen) return;
        ViewModel.DetailMember = null;
        eventArgs.Handled = true;
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs args) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs args) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs args) => Close();

    private IntPtr OnWindowFrameMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int windowPosChanged = 0x0047, settingChange = 0x001a, displayChange = 0x007e, dpiChanged = 0x02e0;
        if (WindowState == WindowState.Maximized && message is (windowPosChanged or settingChange or displayChange or dpiChanged))
            ScheduleWindowFrame();
        return IntPtr.Zero;
    }

    private void ScheduleWindowFrame()
    {
        if (frameUpdatePending) return;
        frameUpdatePending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!isClosed) FitWindowFrame();
            frameUpdatePending = false;
        });
    }

    /// <summary>Without a system frame a maximized window overhangs the monitor; pull the content back inside (same as the main window).</summary>
    private void FitWindowFrame()
    {
        if (WindowState == WindowState.Minimized) return;
        MaximizedWindowFrame.UpdateLegacyGlassFrame(this);
        var margin = WindowState == WindowState.Maximized && frameSource is { } source
            ? MaximizedWindowFrame.Fit(source)
            : new Thickness(0);
        if (FrameRoot.Margin != margin) FrameRoot.Margin = margin;
    }
}
