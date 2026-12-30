using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using HarnessHub.Client.Data;

namespace HarnessHub.Client.Views;

/// <summary>Monitor bounds in physical screen coordinates, including monitors left of or above the primary display.</summary>
internal readonly record struct WindowMonitor(Rect Screen, Rect WorkArea)
{
    /// <summary>Restore the window's own size, then center it over its caller without linking their z-order.</summary>
    public static void PlaceIndependentWindow(Window window, Window? caller, double offset = 0)
    {
        if (caller is not { IsVisible: true } || caller.WindowState == WindowState.Minimized ||
            PresentationSource.FromVisual(caller) is not HwndSource { CompositionTarget: { } target } source ||
            FromHandle(source.Handle) is not { } monitor)
        {
            RememberSize(window, SystemParameters.WorkArea);
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            return;
        }

        var transform = target.TransformFromDevice;
        var center = transform.Transform(caller.PointToScreen(new Point(caller.ActualWidth / 2, caller.ActualHeight / 2)));
        var work = Rect.Transform(monitor.WorkArea, transform);
        RememberSize(window, work);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = Math.Clamp(center.X - window.Width / 2 + offset, work.Left, Math.Max(work.Left, work.Right - window.Width));
        window.Top = Math.Clamp(center.Y - window.Height / 2 + offset, work.Top, Math.Max(work.Top, work.Bottom - window.Height));
    }

    private static void RememberSize(Window window, Rect work)
    {
        if (ShellLayoutStore.Shared is not { } store) return;
        var key = window.GetType().Name;
        if (store.Current.WindowSizes?.GetValueOrDefault(key) is { Width: > 0, Height: > 0 } size)
        {
            window.Width = Math.Max(window.MinWidth, Math.Min(size.Width, work.Width));
            window.Height = Math.Max(window.MinHeight, Math.Min(size.Height, work.Height));
        }

        // An untouched second Browser Use window should not overwrite a resize in another one.
        var initial = new Size(window.Width, window.Height);
        window.Closing += (_, args) =>
        {
            if (args.Cancel || !window.IsLoaded) return;
            var normal = window.WindowState == WindowState.Normal ? new Size(window.ActualWidth, window.ActualHeight) : window.RestoreBounds.Size;
            if (normal.Width > 0 && normal.Height > 0 && normal != initial)
                _ = store.SaveWindowSizeAsync(key, normal.Width, normal.Height);
        };
    }

    public static WindowMonitor? FromHandle(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return null;
        return ReadInfo(MonitorFromWindow(handle, NearestMonitor));
    }

    public static WindowMonitor? FromPoint(Point point)
    {
        var native = new NativePoint { X = ToInt32(point.X), Y = ToInt32(point.Y) };
        return ReadInfo(MonitorFromPoint(native, NearestMonitor));
    }

    public static WindowMonitor? FromRect(Rect rect)
    {
        var left = ToInt32(rect.Left);
        var top = ToInt32(rect.Top);
        var right = ToInt32(rect.Left + Math.Max(1, rect.Width));
        var bottom = ToInt32(rect.Top + Math.Max(1, rect.Height));
        var native = new NativeRect
        {
            Left = left,
            Top = top,
            Right = Math.Max(left + 1, right),
            Bottom = Math.Max(top + 1, bottom)
        };
        return ReadInfo(MonitorFromRect(ref native, NearestMonitor));
    }

    private const uint NearestMonitor = 2;

    private static WindowMonitor? ReadInfo(IntPtr monitor)
    {
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return null;
        return new WindowMonitor(ToRect(info.Screen), ToRect(info.Work));
    }

    private static int ToInt32(double value) =>
        double.IsFinite(value) ? (int)Math.Clamp(Math.Round(value), -1_000_000, 1_000_000) : 0;

    private static Rect ToRect(NativeRect rect) =>
        new(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X, Y;
    }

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

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(ref NativeRect rect, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
