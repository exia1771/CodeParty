using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// Non-modal, movable, resizable host window for <see cref="ModelPickerPopupView"/>.
/// Keeps a stable window frame and left rail position when switching friends with long model lists,
/// while letting the user drag the header to move, resize any edge/corner, and drag the internal pane splitter.
/// Remembers user-adjusted width/height in <see cref="ShellLayoutStore"/> across openings and restarts,
/// clamped to the current monitor's available work area.
/// </summary>
public partial class ModelPickerWindow : Window
{
    private const double DefaultWidth = 640;
    private const double DefaultHeight = 500;
    private const double DefaultMinWidth = 460;
    private const double DefaultMinHeight = 360;
    private const double AnchorGap = 8;
    private const double ScreenGap = 20;

    private readonly ShellLayoutStore? store;
    private readonly DispatcherTimer saveSizeLater;
    private ModelPickerPopupViewModel? viewModel;
    private double initialPlacedWidth;
    private double initialPlacedHeight;
    private bool userResized;

    public ModelPickerWindow(Window owner, GroupViewModel group, FrameworkElement? anchor = null)
        : this(owner, group, anchor, ShellLayoutStore.Shared, workAreaOverride: null)
    {
    }

    internal ModelPickerWindow(Window owner, GroupViewModel group, FrameworkElement? anchor, ShellLayoutStore? layoutStore, Rect? workAreaOverride)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(group);
        Group = group;
        store = layoutStore;

        InitializeComponent();
        if (owner.IsLoaded) Owner = owner;
        ShowActivated = owner.ShowActivated;

        viewModel = new ModelPickerPopupViewModel(group)
        {
            Confirm = request => Shell.ConfirmWindow.AskAsync(this, request)
        };
        viewModel.ApplyCompleted += OnContentCloseRequested;
        PickerView.DataContext = viewModel;
        PickerView.CloseRequested += OnContentCloseRequested;
        PickerView.LeftPaneWidthCommitted += OnLeftPaneWidthCommitted;

        saveSizeLater = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(400)
        };
        saveSizeLater.Tick += (_, _) =>
        {
            saveSizeLater.Stop();
            _ = SaveSizeNowAsync();
        };

        Place(owner, anchor, workAreaOverride);

        SizeChanged += OnWindowSizeChanged;
        Closing += OnWindowClosing;
        Closed += OnClosed;
    }

    public ModelPickerPopupView PickerContent => PickerView;

    public ModelPickerPopupViewModel? ViewModel => viewModel;

    private GroupViewModel Group { get; }

    internal static ModelPickerWindow? FindOpen(Window owner, GroupViewModel group) =>
        owner.OwnedWindows.OfType<ModelPickerWindow>()
            .FirstOrDefault(item => ReferenceEquals(item.Group, group) && item.IsVisible);

    internal static void OpenForMember(Window owner, GroupViewModel group, MemberViewModel member, FrameworkElement anchor)
    {
        var window = FindOpen(owner, group);
        if (window is null)
        {
            window = new ModelPickerWindow(owner, group, anchor);
            window.SelectMember(member);
            window.Show();
        }
        else
        {
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.SelectMember(member);
        }
        OwnedWindowFocus.ActivateAndFocus(window, owner, window.PickerContent.FocusDefault);
    }

    internal void SelectMember(MemberViewModel member)
    {
        if (viewModel is null) return;
        var resolved = Group.ResolveCurrentMember(member);
        var selected = viewModel.Members.FirstOrDefault(item => ReferenceEquals(item.Member, resolved))
            ?? (resolved.MembershipId is { } mid && mid != Guid.Empty
                ? viewModel.Members.FirstOrDefault(item => item.Picker.MembershipId == mid)
                : null)
            ?? (resolved.AgentId is { } aid && aid != Guid.Empty
                ? viewModel.Members.FirstOrDefault(item => item.Member.AgentId == aid)
                : null);
        if (selected is not null)
            viewModel.SelectedMember = selected;
    }

    /// <summary>Persists the current normal window width/height immediately (also used by checks).</summary>
    public Task SaveSizeNowAsync()
    {
        saveSizeLater.Stop();
        if (store is null || !IsLoaded) return Task.CompletedTask;
        var normal = WindowState == WindowState.Normal ? new Size(ActualWidth, ActualHeight) : RestoreBounds.Size;
        if (normal.IsEmpty || normal.Width <= 0 || normal.Height <= 0
            || !double.IsFinite(normal.Width) || !double.IsFinite(normal.Height))
        {
            return Task.CompletedTask;
        }
        return store.SaveModelPickerSizeAsync(Math.Round(normal.Width), Math.Round(normal.Height));
    }

    private void OnLeftPaneWidthCommitted(double width)
    {
        if (store is null || !double.IsFinite(width) || width <= 0) return;
        _ = store.SaveModelPickerLeftWidthAsync(Math.Round(width));
    }

    internal static (double Width, double Height, double MinWidth, double MinHeight) FitSizeToWorkArea(Rect work, (double Width, double Height)? saved)
    {
        var maxWidth = Math.Max(1, work.Width - ScreenGap * 2);
        var maxHeight = Math.Max(1, work.Height - ScreenGap * 2);
        var minWidth = Math.Min(DefaultMinWidth, maxWidth);
        var minHeight = Math.Min(DefaultMinHeight, maxHeight);
        var preferredWidth = saved is { Width: > 0 } sW && double.IsFinite(sW.Width) ? sW.Width : DefaultWidth;
        var preferredHeight = saved is { Height: > 0 } sH && double.IsFinite(sH.Height) ? sH.Height : DefaultHeight;
        return (
            Math.Clamp(preferredWidth, minWidth, maxWidth),
            Math.Clamp(preferredHeight, minHeight, maxHeight),
            minWidth,
            minHeight);
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!IsLoaded || WindowState != WindowState.Normal) return;
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0) return;
        if (!userResized && Math.Abs(width - initialPlacedWidth) < 1 && Math.Abs(height - initialPlacedHeight) < 1)
        {
            return;
        }

        userResized = true;
        if (store is null) return;
        saveSizeLater.Stop();
        saveSizeLater.Start();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (viewModel?.IsApplyingAll == true)
        {
            e.Cancel = true;
            return;
        }
        saveSizeLater.Stop();
        if (userResized)
        {
            _ = SaveSizeNowAsync();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel) OwnedWindowFocus.ReturnToOwner(this);
    }

    private void OnContentCloseRequested()
    {
        if (viewModel?.IsApplyingAll != true) Close();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        OnContentCloseRequested();
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        saveSizeLater.Stop();
        SizeChanged -= OnWindowSizeChanged;
        Closing -= OnWindowClosing;
        PickerView.CloseRequested -= OnContentCloseRequested;
        PickerView.LeftPaneWidthCommitted -= OnLeftPaneWidthCommitted;
        PickerView.DataContext = null;
        if (viewModel is { } model)
        {
            model.ApplyCompleted -= OnContentCloseRequested;
            model.Dispose();
        }
        viewModel = null;
    }

    /// <summary>Restores the remembered size and left splitter width (clamped to the current monitor work area) and places the window beside the anchor.</summary>
    private void Place(Window owner, FrameworkElement? anchor, Rect? workAreaOverride)
    {
        var work = workAreaOverride ?? WorkArea(owner);
        var (width, height, minWidth, minHeight) = FitSizeToWorkArea(work, store?.ModelPickerSize);
        MinWidth = minWidth;
        MinHeight = minHeight;
        Width = width;
        Height = height;
        initialPlacedWidth = width;
        initialPlacedHeight = height;
        PickerView.RestoreLeftColumnWidth(store?.ModelPickerLeftWidth, width);

        double left;
        double top;
        if (anchor is { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0 } && PresentationSource.FromVisual(anchor) is not null)
        {
            var target = ElementRect(anchor);
            left = target.Left;
            top = target.Top - Height - AnchorGap;
            if (top < work.Top + ScreenGap)
            {
                var below = target.Bottom + AnchorGap;
                top = below + Height <= work.Bottom - ScreenGap ? below : work.Top + ScreenGap;
            }
        }
        else
        {
            var ownerRect = WindowRect(owner);
            left = ownerRect.Left + (ownerRect.Width - Width) / 2;
            top = ownerRect.Top + (ownerRect.Height - Height) / 2;
        }

        Left = Math.Clamp(left, work.Left + ScreenGap, Math.Max(work.Left + ScreenGap, work.Right - Width - ScreenGap));
        Top = Math.Clamp(top, work.Top + ScreenGap, Math.Max(work.Top + ScreenGap, work.Bottom - Height - ScreenGap));
    }

    private static Rect WorkArea(Window owner)
    {
        var dpi = VisualTreeHelper.GetDpi(owner);
        var hwnd = new WindowInteropHelper(owner).Handle;
        if (WindowMonitor.FromHandle(hwnd) is { WorkArea: var work })
        {
            return new Rect(
                work.Left / dpi.DpiScaleX, work.Top / dpi.DpiScaleY,
                work.Width / dpi.DpiScaleX, work.Height / dpi.DpiScaleY);
        }

        var fallback = SystemParameters.WorkArea;
        return fallback.IsEmpty
            ? new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight)
            : fallback;
    }

    private static Rect WindowRect(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var bounds))
        {
            var dpi = VisualTreeHelper.GetDpi(window);
            return new Rect(
                bounds.Left / dpi.DpiScaleX, bounds.Top / dpi.DpiScaleY,
                (bounds.Right - bounds.Left) / dpi.DpiScaleX, (bounds.Bottom - bounds.Top) / dpi.DpiScaleY);
        }

        var width = window.ActualWidth > 0 ? window.ActualWidth : window.Width;
        var height = window.ActualHeight > 0 ? window.ActualHeight : window.Height;
        return new Rect(window.Left, window.Top, width, height);
    }

    private static Rect ElementRect(FrameworkElement element)
    {
        var origin = element.PointToScreen(new Point(0, 0));
        var end = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
        var dpi = VisualTreeHelper.GetDpi(element);
        return new Rect(
            origin.X / dpi.DpiScaleX, origin.Y / dpi.DpiScaleY,
            Math.Max(1, (end.X - origin.X) / dpi.DpiScaleX), Math.Max(1, (end.Y - origin.Y) / dpi.DpiScaleY));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect bounds);
}
