using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace HarnessHub.Client.Views;

internal static class OwnedWindowFocus
{
    // Independent windows can outlive their caller. A weak target carries no native ownership.
    private static readonly DependencyProperty ReturnTargetProperty = DependencyProperty.RegisterAttached(
        "ReturnTarget", typeof(WeakReference<Window>), typeof(OwnedWindowFocus));

    public static void SetReturnTarget(Window window, Window caller) =>
        window.SetValue(ReturnTargetProperty, new WeakReference<Window>(caller));

    public static Window? GetReturnTarget(Window window) =>
        window.GetValue(ReturnTargetProperty) is WeakReference<Window> reference && reference.TryGetTarget(out var target)
            ? target : window.Owner;

    /// <summary>An explicitly reopened conversation window follows its latest caller.</summary>
    public static void Reopen(Window window, Window? caller)
    {
        if (caller is { IsLoaded: true } && window.Owner != caller)
        {
            window.Owner = caller;
            window.ShowActivated = caller.ShowActivated;
        }
        ActivateAndFocus(window, caller);
    }

    public static void ReturnToOwner(Window child)
    {
        if (!child.IsActive || child.Dispatcher.HasShutdownStarted)
            return;

        var resolved = GetReturnTarget(child);
        if (resolved is not { IsLoaded: true, IsVisible: true, IsEnabled: true, WindowState: not WindowState.Minimized }
            || ReferenceEquals(resolved, child)) return;

        // Switch within this UI thread before Windows destroys the active child.
        // SetActiveWindow leaves another application's foreground alone.
        var handle = new WindowInteropHelper(resolved).Handle;
        if (handle != IntPtr.Zero) _ = SetActiveWindow(handle);
    }

    /// <summary>
    /// Restores, activates and focuses a child window cleanly across direct clicks, keyboard invocation,
    /// rapid close/reopen, and ContextMenu launches (where menu teardown can momentarily pull focus
    /// back to the owner right after Show()). Never steals foreground from another application.
    /// </summary>
    public static void ActivateAndFocus(Window window, Window? owner = null, Action? focusInitial = null)
    {
        if (window.Dispatcher.HasShutdownStarted) return;
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        var resolvedOwner = owner ?? window.Owner;
        var allowActivate = resolvedOwner is not { ShowActivated: false } && window.ShowActivated;
        if (allowActivate) window.Activate();

        window.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!window.IsVisible || window.WindowState == WindowState.Minimized || window.Dispatcher.HasShutdownStarted)
                return;
            var currentOwner = owner ?? window.Owner;
            if (allowActivate && !window.IsActive && currentOwner is { IsActive: true })
            {
                window.Activate();
            }
            if (window.IsActive) focusInitial?.Invoke();
        });
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr SetActiveWindow(IntPtr handle);
}
