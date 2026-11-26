using System.Runtime.InteropServices;
using System.Windows;

namespace HarnessHub.Client.Views;

/// <summary>Monitor bounds in physical screen coordinates, including monitors left of or above the primary display.</summary>
internal readonly record struct WindowMonitor(Rect Screen, Rect WorkArea)
{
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
