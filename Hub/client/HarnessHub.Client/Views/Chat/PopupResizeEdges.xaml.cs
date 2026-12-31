using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace HarnessHub.Client.Views.Chat;

/// <summary>Window-like resizing for a card inside a WPF Popup, keeping the opposite edges stationary.</summary>
public partial class PopupResizeEdges : Grid
{
    private FrameworkElement Card => (FrameworkElement)Parent;
    internal event Action? Resizing;
    internal event Action? SizeCommitted;
    internal event Action<Rect, bool>? BoundsCommitted;

    private ResizeDrag? resizeDrag;
    private Rect resizeBounds;
    private Point pinnedPopupOrigin;
    private DispatcherOperation? resizeFrame;

    public PopupResizeEdges()
    {
        InitializeComponent();
        Unloaded += (_, _) =>
        {
            resizeFrame?.Abort();
            resizeFrame = null;
            resizeDrag = null;
        };
    }

    // In-window cards live on a Canvas. Their pointer and bounds stay in host DIP.
    private Point Pointer() => Card.Parent is Canvas canvas
        ? Mouse.GetPosition(canvas) : PointToScreen(Mouse.GetPosition(this));

    private void OnResizeStarted(object sender, DragStartedEventArgs args)
    {
        if (sender is Thumb { Tag: string edge })
            BeginResize(edge, Pointer());
    }

    private void OnResizeDrag(object sender, DragDeltaEventArgs args)
    {
        if (resizeDrag is not null)
            ResizeTo(Pointer());
    }

    internal void BeginResize(string edge, Point pointer)
    {
        var horizontal = edge.EndsWith("Left", StringComparison.Ordinal) ? -1
            : edge.EndsWith("Right", StringComparison.Ordinal) ? 1 : 0;
        var vertical = edge.StartsWith("Top", StringComparison.Ordinal) ? -1
            : edge.StartsWith("Bottom", StringComparison.Ordinal) ? 1 : 0;
        if (Card.Parent is Canvas canvas)
        {
            resizeBounds = new Rect(Canvas.GetLeft(Card), Canvas.GetTop(Card), Card.Width, Card.Height);
            var area = new Rect(canvas.RenderSize);
            area.Union(resizeBounds);
            resizeDrag = new ResizeDrag(resizeBounds, pointer, area, new Size(Card.MinWidth, Card.MinHeight),
                new Size(), new DpiScale(1, 1), double.PositiveInfinity, horizontal, vertical);
            return;
        }
        if (Card.Parent is not UserControl { Parent: Popup { PlacementTarget: FrameworkElement anchor } popup } view
            || PresentationSource.FromVisual(this) is not HwndSource source)
        {
            return;
        }

        var bounds = new Rect(view.PointToScreen(new Point()), view.PointToScreen(new Point(view.ActualWidth, view.ActualHeight)));
        var dpi = VisualTreeHelper.GetDpi(this);
        var padding = new Size(Math.Max(0, view.ActualWidth - Card.ActualWidth), Math.Max(0, view.ActualHeight - Card.ActualHeight));
        var minimum = new Size(
            Math.Min(bounds.Width, Math.Ceiling((Card.MinWidth + padding.Width) * dpi.DpiScaleX)),
            Math.Min(bounds.Height, Math.Ceiling((Card.MinHeight + padding.Height) * dpi.DpiScaleY)));
        var monitor = WindowMonitor.FromHandle(source.Handle);
        var fallback = SystemParameters.WorkArea;
        var workArea = monitor?.WorkArea ?? new Rect(fallback.X * dpi.DpiScaleX, fallback.Y * dpi.DpiScaleY,
            fallback.Width * dpi.DpiScaleX, fallback.Height * dpi.DpiScaleY);
        workArea.Union(bounds);
        // The picker is kept within its chat host. The activity flyout uses the monitor.
        if (Card.Parent is ModelPickerPopupView && Window.GetWindow(anchor) is { } host)
        {
            var hostArea = new Rect(host.PointToScreen(new Point(4, 4)),
                host.PointToScreen(new Point(host.ActualWidth - 4, host.ActualHeight - 4)));
            workArea.Intersect(hostArea);
            workArea.Union(bounds);
        }
        // WPF also limits popups to 75% of the monitor area. Apply that limit to the moving edges here.
        var maximumArea = monitor is { Screen: var screen }
            ? Math.Max(bounds.Width * bounds.Height, Math.Floor(screen.Width * screen.Height * 0.75))
            : double.PositiveInfinity;
        resizeDrag = new ResizeDrag(bounds, pointer, workArea, minimum, padding, dpi, maximumArea, horizontal, vertical);
        resizeBounds = bounds;
        pinnedPopupOrigin = bounds.TopLeft;

        // One placement candidate in screen pixels. WPF calls it after measuring the new size,
        // so an edge drag never asks the anchored placement algorithm to pick a different side.
        var dragOffset = new Vector(popup.HorizontalOffset, popup.VerticalOffset);
        popup.CustomPopupPlacementCallback = (_, _, _) =>
        {
            var targetPoint = popup.PlacementRectangle.IsEmpty ? new Point() : popup.PlacementRectangle.Location;
            var reference = anchor.PointToScreen(targetPoint + dragOffset);
            var offset = pinnedPopupOrigin - reference;
            return [new CustomPopupPlacement(new Point(offset.X, offset.Y), PopupPrimaryAxis.None)];
        };
        popup.Placement = PlacementMode.Custom;
        popup.PlacementRectangle = new Rect(anchor.PointFromScreen(bounds.TopLeft) - dragOffset, new Size());
    }

    internal void ResizeTo(Point pointer)
    {
        if (resizeDrag is not { } drag) return;
        var bounds = drag.BoundsAt(pointer);
        if (bounds == resizeBounds) return;

        resizeBounds = bounds;
        resizeFrame ??= Dispatcher.BeginInvoke(DispatcherPriority.Render, ApplyResize);
    }

    private void ApplyResize()
    {
        resizeFrame = null;
        if (resizeDrag is not { } drag) return;

        if (Card.Parent is Canvas)
        {
            Canvas.SetLeft(Card, resizeBounds.Left);
            Canvas.SetTop(Card, resizeBounds.Top);
        }
        pinnedPopupOrigin = resizeBounds.TopLeft;
        Card.Width = resizeBounds.Width / drag.Dpi.DpiScaleX - drag.Padding.Width;
        Card.Height = resizeBounds.Height / drag.Dpi.DpiScaleY - drag.Padding.Height;
        Resizing?.Invoke();
    }

    /// <summary>Remember the size once, when the drag ends, instead of writing on every mouse move.</summary>
    private void OnResizeCompleted(object sender, DragCompletedEventArgs args)
    {
        if (resizeDrag is not null && Card.Parent is Canvas && !args.Canceled) ResizeTo(Pointer());
        CompleteResize();
    }

    internal void CompleteResize()
    {
        if (resizeDrag is not { } drag) return;
        if (resizeFrame is not null)
        {
            resizeFrame.Abort();
            ApplyResize();
        }
        resizeDrag = null;
        if (resizeBounds == drag.Bounds) return;

        var committed = resizeBounds;
        var originMoved = Math.Abs(committed.Left - drag.Bounds.Left) >= 0.5
            || Math.Abs(committed.Top - drag.Bounds.Top) >= 0.5;
        SizeCommitted?.Invoke();
        BoundsCommitted?.Invoke(committed, originMoved);
    }

    private sealed record ResizeDrag(Rect Bounds, Point Pointer, Rect WorkArea, Size Minimum, Size Padding, DpiScale Dpi,
        double MaximumArea, int Horizontal, int Vertical)
    {
        public Rect BoundsAt(Point pointer)
        {
            var delta = pointer - Pointer;
            var width = Bounds.Width;
            var height = Bounds.Height;
            if (Horizontal != 0)
            {
                var screenWidth = Horizontal < 0 ? Bounds.Right - WorkArea.Left : WorkArea.Right - Bounds.Left;
                var maxWidth = Math.Min(screenWidth, MaximumArea / (Vertical == 0 ? height : Minimum.Height));
                width = ClampExtent(width + delta.X * Horizontal, Minimum.Width, maxWidth);
            }
            if (Vertical != 0)
            {
                var screenHeight = Vertical < 0 ? Bounds.Bottom - WorkArea.Top : WorkArea.Bottom - Bounds.Top;
                height = ClampExtent(height + delta.Y * Vertical, Minimum.Height, Math.Min(screenHeight, MaximumArea / width));
            }

            return new Rect(Horizontal < 0 ? Bounds.Right - width : Bounds.Left,
                Vertical < 0 ? Bounds.Bottom - height : Bounds.Top, width, height);
        }

        private static double ClampExtent(double requested, double minimum, double maximum) =>
            Math.Clamp(Math.Round(requested), minimum, Math.Max(minimum, Math.Floor(maximum)));
    }
}
