using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

/// <summary>Opt-in desktop checks only. Send a click only to a verified visual in our own HWND.</summary>
internal sealed class CheckMouse : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Pixel { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Pixel point);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Pixel point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int x, int y, int data, UIntPtr extra);
    private readonly Pixel origin;
    private Pixel last;

    public CheckMouse()
    {
        if (!GetCursorPos(out origin)) throw new InvalidOperationException("An interactive Windows desktop is required");
        last = origin;
    }

    private bool AtLastPosition() => GetCursorPos(out var now) && now.X == last.X && now.Y == last.Y;

    public void Dispose()
    {
        if (AtLastPosition()) SetCursorPos(origin.X, origin.Y);
    }

    public static void Pump(int milliseconds)
    {
        var deadline = Environment.TickCount64 + milliseconds;
        do
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            if (Environment.TickCount64 >= deadline) return;
            Thread.Sleep(8);
        } while (true);
    }

    private static Point Center(FrameworkElement target) =>
        target.PointToScreen(new Point(target.ActualWidth / 2, target.ActualHeight / 2));

    public void Move(FrameworkElement target) => Move(Center(target), target);

    public void Move(Point screen, FrameworkElement target)
    {
        var pixel = new Pixel { X = (int)Math.Round(screen.X), Y = (int)Math.Round(screen.Y) };
        VerifyTarget(target, pixel);
        if (!AtLastPosition()) throw new InvalidOperationException("Pointer moved outside this check");
        if (!SetCursorPos(pixel.X, pixel.Y)) throw new InvalidOperationException("Failed to move test pointer");
        last = pixel;
        Pump(65);
        VerifyCursor(target);
    }

    private static void VerifyTarget(FrameworkElement target, Pixel pixel)
    {
        if (!target.IsVisible || PresentationSource.FromVisual(target) is not HwndSource source
            || GetAncestor(WindowFromPoint(pixel), 2) != source.Handle || source.RootVisual is not UIElement root)
            throw new InvalidOperationException($"Test target obscured: {target.Name} visible={target.IsVisible}, " +
                $"point={pixel.X},{pixel.Y}, top={HwndSource.FromHwnd(WindowFromPoint(pixel))?.RootVisual?.GetType().Name ?? "external"}");
        var hit = root.InputHitTest(root.PointFromScreen(new Point(pixel.X, pixel.Y))) as DependencyObject;
        if (hit is null || (hit != target && !target.IsAncestorOf(hit)))
            throw new InvalidOperationException($"Test target not hit: {target.Name}, hit={hit?.GetType().Name}");
    }

    private void VerifyCursor(FrameworkElement target)
    {
        if (!AtLastPosition()) throw new InvalidOperationException("Pointer moved outside this check");
        VerifyTarget(target, last);
    }

    public void Click(FrameworkElement target, Point? screen = null)
    {
        Move(screen ?? Center(target), target);
        VerifyCursor(target);
        mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
        try { Pump(30); }
        finally { mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero); }
        Pump(180);
    }
}
