using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Shell;

namespace HarnessHub.Client.Views;

internal static class MaximizedWindowFrame
{
    private const uint NearestMonitor = 2;
    private const uint GetAutoHideBarEx = 0x0000000b;
    private const int RevealPixels = 2;
    private const uint KeepZOrderAndActivation = 0x0004 | 0x0010 | 0x0200;
    private static readonly Thickness ShadowFrame = new(0, 0, 0, 1);
    [ThreadStatic] private static bool fitting;

    internal static Thickness SolidGlassFrame(WindowState state) =>
        state == WindowState.Maximized && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
            ? new Thickness(0)
            : ShadowFrame;

    public static void UpdateLegacyGlassFrame(Window window)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ||
            WindowChrome.GetWindowChrome(window) is not { } chrome ||
            (chrome.GlassFrameThickness != ShadowFrame && chrome.GlassFrameThickness != new Thickness(0)))
        {
            return;
        }

        // On Windows 10 the extended bottom DWM frame can still paint into the taskbar.
        // Removing the extension on maximize lets WindowChrome clip to the work area.
        var frame = SolidGlassFrame(window.WindowState);
        if (frame == chrome.GlassFrameThickness) return;
        var next = chrome.IsFrozen ? (WindowChrome)chrome.Clone() : chrome;
        next.GlassFrameThickness = frame;
        if (!ReferenceEquals(next, chrome)) WindowChrome.SetWindowChrome(window, next);
    }

    /// <summary>Uses the current monitor's physical coordinates, then converts remaining client overhang to DIPs.</summary>
    public static Thickness Fit(HwndSource source)
    {
        var hwnd = source.Handle;
        var monitor = MonitorFromWindow(hwnd, NearestMonitor);
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
            return SystemParameters.WindowResizeBorderThickness;

        var work = info.Work;
        // The normal taskbar is already excluded by rcWork. Auto-hidden bars can
        // share the monitor edge with rcWork and still need a physical reveal strip.
        if (work.Left == info.Monitor.Left && HasAutoHideBar(info.Monitor, 0)) work.Left += RevealPixels;
        if (work.Top == info.Monitor.Top && HasAutoHideBar(info.Monitor, 1)) work.Top += RevealPixels;
        if (work.Right == info.Monitor.Right && HasAutoHideBar(info.Monitor, 2)) work.Right -= RevealPixels;
        if (work.Bottom == info.Monitor.Bottom && HasAutoHideBar(info.Monitor, 3)) work.Bottom -= RevealPixels;

        if (!fitting && GetWindowRect(hwnd, out var frame) && (frame.Left != work.Left || frame.Top != work.Top ||
            frame.Right != work.Right || frame.Bottom != work.Bottom))
        {
            // Constrain the actual HWND as well as its content so the shell can
            // receive a pointer at the auto-hidden taskbar edge. Guard against
            // synchronous WM_WINDOWPOSCHANGED re-entrancy into Fit().
            fitting = true;
            try
            {
                _ = SetWindowPos(hwnd, IntPtr.Zero, work.Left, work.Top, work.Right - work.Left, work.Bottom - work.Top,
                    KeepZOrderAndActivation);
            }
            finally
            {
                fitting = false;
            }
        }

        var origin = new NativePoint();
        if (!GetClientRect(hwnd, out var client) || !ClientToScreen(hwnd, ref origin) || source.CompositionTarget is not { } target)
            return new Thickness(0);
        var fromDevice = target.TransformFromDevice;
        return new Thickness(
            Math.Max(0, work.Left - origin.X) * fromDevice.M11,
            Math.Max(0, work.Top - origin.Y) * fromDevice.M22,
            Math.Max(0, origin.X + client.Right - work.Right) * fromDevice.M11,
            Math.Max(0, origin.Y + client.Bottom - work.Bottom) * fromDevice.M22);
    }

    private static bool HasAutoHideBar(NativeRect monitor, uint edge)
    {
        var data = new AppBarData { Size = (uint)Marshal.SizeOf<AppBarData>(), Edge = edge, Bounds = monitor };
        return SHAppBarMessage(GetAutoHideBarEx, ref data) != IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public uint Size; public NativeRect Monitor, Work; public uint Flags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct AppBarData
    {
        public uint Size;
        public IntPtr Window;
        public uint Callback, Edge;
        public NativeRect Bounds;
        public IntPtr Parameter;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("shell32.dll")]
    private static extern IntPtr SHAppBarMessage(uint message, ref AppBarData data);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect bounds);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hwnd, out NativeRect bounds);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hwnd, ref NativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}
