using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace HarnessHub.Client.Views;

/// <summary>Monitor bounds in physical screen coordinates, including monitors left of or above the primary display.</summary>
internal readonly record struct WindowMonitor(Rect Screen, Rect WorkArea)
{
    /// <summary>Place an independent window over its caller without linking their z-order.</summary>
    public static void CenterOn(Window window, Window caller, double offset = 0)
    {
        if (!caller.IsVisible || caller.WindowState == WindowState.Minimized ||
            PresentationSource.FromVisual(caller) is not HwndSource { CompositionTarget: { } target } source ||
            FromHandle(source.Handle) is not { } monitor)
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            return;
        }

        var transform = target.TransformFromDevice;
        var center = transform.Transform(caller.PointToScreen(new Point(caller.ActualWidth / 2, caller.ActualHeight / 2)));
        var work = Rect.Transform(monitor.WorkArea, transform);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = Math.Clamp(center.X - window.Width / 2 + offset, work.Left, Math.Max(work.Left, work.Right - window.Width));
        window.Top = Math.Clamp(center.Y - window.Height / 2 + offset, work.Top, Math.Max(work.Top, work.Bottom - window.Height));
    }

    public static WindowMonitor? FromHandle(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return null;
        const uint nearestMonitor = 2;
        var monitor = MonitorFromWindow(handle, nearestMonitor);
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return null;
        return new WindowMonitor(ToRect(info.Screen), ToRect(info.Work));
    }

    private static Rect ToRect(NativeRect rect) =>
        new(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint Size;
        public NativeRect Screen, Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
