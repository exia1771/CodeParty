using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace HarnessHub.Client.Behaviors;

/// <summary>
/// Windows 11 rounded corners for our own-chrome windows (2026-11-08 Exia：“给窗口化的界面增加圆角和边框阴影”).
/// The WindowChrome templates remove the system frame; DWM still rounds the window and draws its shadow when asked and
/// when the DWM frame is not empty (GlassFrameThickness="0,0,0,1" in each WindowChrome, a 1 px edge hidden under our
/// opaque background). A maximized window is square by itself. On Windows 10 the attribute is ignored.
/// </summary>
public static class WindowCorners
{
    private const int DwmWindowCornerPreference = 33;
    private const int DwmCornerRound = 2;

    /// <summary>Call once the window handle exists (SourceInitialized).</summary>
    public static void Apply(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var preference = DwmCornerRound;
        _ = DwmSetWindowAttribute(handle, DwmWindowCornerPreference, ref preference, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
