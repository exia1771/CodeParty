using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace HarnessHub.Client.Views;

internal static class OwnedWindowFocus
{
    public static void ReturnToOwner(Window child)
    {
        if (!child.IsActive || child.Dispatcher.HasShutdownStarted
            || child.Owner is not { IsVisible: true, IsEnabled: true, WindowState: not WindowState.Minimized } owner)
            return;

        // Switch within this UI thread before Windows destroys the active child.
        // SetActiveWindow leaves another application's foreground alone.
        var handle = new WindowInteropHelper(owner).Handle;
        if (handle != IntPtr.Zero) _ = SetActiveWindow(handle);
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr SetActiveWindow(IntPtr handle);
}
