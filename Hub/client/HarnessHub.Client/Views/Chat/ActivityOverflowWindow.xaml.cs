using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// The “+N” all-member window: a normal, non-modal, movable window that can be resized from every edge and corner.
/// It reuses <see cref="ActivityOverflowView"/> and stays open while its profile / detail / invite buttons, context menu
/// or another window takes focus. The member panel provides its own title and close button.
/// Opening the same conversation’s “+N” again activates the existing window instead of toggling it shut.
/// One window per opener window: the main window and each popped-out chat window keep their own all-member window.
/// </summary>
public partial class ActivityOverflowWindow : Window
{
    private const double DefaultWidth = 520;
    private const double DefaultHeight = 660;
    private const double ScreenGap = 20;

    private static readonly Dictionary<Window, ActivityOverflowWindow> windows = [];

    private readonly Window opener;

    private ActivityOverflowWindow(Window owner, IChatHost host, GroupViewModel group, ActivityBarLayout layout, FrameworkElement? anchor)
    {
        InitializeComponent();
        HubWindowChrome.EnableEscapeClose(this);
        opener = owner;
        if (owner.IsLoaded) Owner = owner;
        OverflowView.CloseRequested += OnContentCloseRequested;
        Closed += OnClosed;
        Place(owner, anchor);
        Update(host, group, layout);
    }

    /// <summary>The conversation currently shown, or null while closing.</summary>
    public GroupViewModel? Group => OverflowView.Group;

    /// <summary>The opener window’s own pill capacity / member collection, or null while closing.</summary>
    public ActivityBarLayout? Layout => OverflowView.Layout;

    /// <summary>
    /// Opens the all-member window for <paramref name="owner"/> or brings the existing one forward. The optional
    /// <paramref name="anchor"/> is the “+N” button; the window is placed beside it inside the owner monitor’s work area.
    /// </summary>
    public static ActivityOverflowWindow Open(Window owner, IChatHost host, GroupViewModel group, ActivityBarLayout layout,
        FrameworkElement? anchor = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (windows.TryGetValue(owner, out var existing))
        {
            if (existing.IsLoaded)
            {
                existing.Update(host, group, layout);
                existing.BringForward();
                return existing;
            }

            windows.Remove(owner);
        }

        var window = new ActivityOverflowWindow(owner, host, group, layout, anchor);
        windows[owner] = window;
        window.Show();
        window.BringForward();
        window.Dispatcher.BeginInvoke(DispatcherPriority.Input, window.OverflowView.FocusFirst);
        return window;
    }

    /// <summary>Opens the in-card 「后台任务」 view directly (reusing the original background-tasks panel entry).</summary>
    public void ShowBackgroundTasks(ViewModels.Background.BackgroundTaskItemViewModel? focusTask = null,
        Func<GroupViewModel, Guid, CancellationToken, Task>? navigateToMessage = null)
    {
        if (navigateToMessage is not null) OverflowView.NavigateToMessage = navigateToMessage;
        OverflowView.ShowBackgroundTasks(focusFirst: focusTask is null);
        if (focusTask is not null) OverflowView.FocusTask(focusTask);
    }

    /// <summary>Rebinds an already open window after the opener’s group or its own activity layout changed.</summary>
    internal void Update(IChatHost? host, GroupViewModel? group, ActivityBarLayout? layout)
    {
        OverflowView.Host = host;
        OverflowView.Group = group;
        OverflowView.Layout = layout;
    }

    private void BringForward()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (!IsVisible) Show();
        Activate();
    }

    private void OnContentCloseRequested() => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel) OwnedWindowFocus.ReturnToOwner(this);
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        OverflowView.CloseRequested -= OnContentCloseRequested;
        Update(null, null, null);
        if (windows.TryGetValue(opener, out var current) && ReferenceEquals(current, this)) windows.Remove(opener);
    }

    /// <summary>Bottom-aligns the window beside the “+N” anchor, or beside the owner, then clamps it to the monitor work area.</summary>
    private void Place(Window owner, FrameworkElement? anchor)
    {
        var work = WorkArea(owner);
        var maxWidth = Math.Max(1, work.Width - ScreenGap * 2);
        var maxHeight = Math.Max(1, work.Height - ScreenGap * 2);
        MinWidth = Math.Min(MinWidth, maxWidth);
        MinHeight = Math.Min(MinHeight, maxHeight);
        Width = Math.Clamp(DefaultWidth, MinWidth, maxWidth);
        Height = Math.Clamp(DefaultHeight, MinHeight, maxHeight);

        var target = anchor is { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0 } ? ElementRect(anchor) : WindowRect(owner);
        var left = target.Right + ScreenGap;
        if (left + Width > work.Right - ScreenGap) left = target.Left - Width - ScreenGap;
        if (left < work.Left + ScreenGap) left = work.Right - Width - ScreenGap;
        var top = target.Bottom - Height;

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
