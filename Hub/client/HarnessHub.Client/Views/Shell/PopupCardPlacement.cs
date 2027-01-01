using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using PopupBounds = HarnessHub.Client.Data.ShellLayoutStore.PopupBounds;

namespace HarnessHub.Client.Views.Shell;

/// <summary>Each card keeps its own defaults and persisted coordinate system.</summary>
internal sealed record PopupCardLayout(Size Minimum, Func<Size> DefaultSize,
    Func<PopupBounds?> Load, Action<PopupBounds> Save, Thickness Insets = default);

/// <summary>Moves and resizes a card in a main-window canvas. Coordinates are device-independent.</summary>
internal sealed class PopupCardPlacement
{
    private readonly Canvas host;
    private readonly Grid card;
    private readonly PopupCardLayout layout;
    private readonly Thumb[] moveHandles;
    private Rect? preferred;
    private Drag? drag;

    internal Func<Point> Pointer { get; set; }

    internal PopupCardPlacement(UIElement layer, Canvas host, Grid card, PopupCardLayout layout, params Thumb[] moveHandles)
    {
        Motion.AttachPopupCard(layer, card);
        this.host = host;
        this.card = card;
        this.layout = layout;
        this.moveHandles = moveHandles;
        Pointer = () => Mouse.GetPosition(host);
        foreach (var handle in moveHandles) Connect(handle, 0, 0);

        var edges = new ResizeHandles();
        Grid.SetColumnSpan(edges, Math.Max(1, card.ColumnDefinitions.Count));
        Grid.SetRowSpan(edges, Math.Max(1, card.RowDefinitions.Count));
        Panel.SetZIndex(edges, int.MaxValue);
        card.Children.Add(edges);
        foreach (Thumb edge in edges.Children)
        {
            var (x, y) = ResizeHandles.Direction((string)edge.Tag);
            Connect(edge, x, y);
        }

        host.Loaded += (_, _) => Restore();
        host.SizeChanged += (_, _) => Fit();
        host.IsVisibleChanged += (_, args) =>
        {
            if ((bool)args.NewValue) Restore();
            else TryCancel();
        };
        host.Unloaded += (_, _) => TryCancel();
        host.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && TryCancel()) args.Handled = true;
        };
        Restore();
    }

    internal void EnableResetOnDoubleClick()
    {
        foreach (var handle in moveHandles)
        {
            handle.PreviewMouseLeftButtonDown += (_, args) =>
            {
                if (args.ClickCount != 2) return;
                args.Handled = true;
                preferred = null;
                Fit();
                layout.Save(new PopupBounds(Canvas.GetLeft(card), Canvas.GetTop(card), card.Width, card.Height));
            };
        }
    }

    private Rect Area
    {
        get
        {
            var inset = layout.Insets;
            return new Rect(inset.Left, inset.Top, Math.Max(0, host.ActualWidth - inset.Left - inset.Right),
                Math.Max(0, host.ActualHeight - inset.Top - inset.Bottom));
        }
    }

    internal void Restore()
    {
        var saved = layout.Load();
        preferred = saved is { Width: > 0, Height: > 0 } && double.IsFinite(saved.Left) && double.IsFinite(saved.Top)
            && double.IsFinite(saved.Width) && double.IsFinite(saved.Height)
            ? new Rect(saved.Left, saved.Top, saved.Width, saved.Height) : null;
        Fit();
    }

    private void Fit()
    {
        TryCancel();
        if (host.ActualWidth <= 0 || host.ActualHeight <= 0) return;
        var area = Area;
        var size = preferred?.Size ?? layout.DefaultSize();
        var width = Math.Min(area.Width, Math.Max(layout.Minimum.Width, size.Width));
        var height = Math.Min(area.Height, Math.Max(layout.Minimum.Height, size.Height));
        var left = preferred?.Left ?? (host.ActualWidth - width) / 2;
        var top = preferred?.Top ?? (host.ActualHeight - height) / 2;
        Apply(new Rect(Clamp(left, area.Left, area.Right - width),
            Clamp(top, area.Top, area.Bottom - height), width, height));
    }

    // With fractional DIPs, subtracting a full-size card can undershoot the minimum by one rounding error.
    private static double Clamp(double value, double min, double max) => Math.Clamp(value, min, Math.Max(min, max));

    private void Apply(Rect bounds)
    {
        card.Width = bounds.Width;
        card.Height = bounds.Height;
        Canvas.SetLeft(card, bounds.Left);
        Canvas.SetTop(card, bounds.Top);
    }

    internal bool TryCancel()
    {
        if (drag is not { } current) return false;
        drag = null;
        current.Handle.CancelDrag();
        Apply(current.Start);
        return true;
    }

    private void Connect(Thumb handle, int x, int y)
    {
        handle.DragStarted += (_, _) =>
        {
            if (card.Width > 0 && card.Height > 0)
                drag = new Drag(handle, new Rect(Canvas.GetLeft(card), Canvas.GetTop(card), card.Width, card.Height),
                    Pointer(), layout.Minimum, x, y);
        };
        handle.DragDelta += (_, _) =>
        {
            if (drag is { } current && current.Handle == handle) Apply(current.At(Pointer(), Area));
        };
        handle.DragCompleted += (_, args) =>
        {
            if (drag is not { } current || current.Handle != handle) return;
            drag = null;
            // Release can arrive before the last mouse-move or layout pass.
            var start = current.Start;
            var end = args.Canceled ? start : current.At(Pointer(), Area);
            Apply(end);
            if (end == start) return;

            // A narrow host may have temporarily reduced one axis. Only commit the axes the user changed.
            var previous = preferred ?? new Rect(start.TopLeft, layout.DefaultSize());
            var bounds = new Rect(
                end.Left == start.Left && end.Width == start.Width ? previous.Left : end.Left,
                end.Top == start.Top && end.Height == start.Height ? previous.Top : end.Top,
                end.Width == start.Width ? previous.Width : end.Width,
                end.Height == start.Height ? previous.Height : end.Height);
            preferred = bounds;
            layout.Save(new PopupBounds(bounds.Left, bounds.Top, bounds.Width, bounds.Height));
        };
    }

    private sealed record Drag(Thumb Handle, Rect Start, Point Pointer, Size Minimum, int X, int Y)
    {
        public Rect At(Point point, Rect area)
        {
            var delta = point - Pointer;
            if (X == 0 && Y == 0)
                return new Rect(Clamp(Start.Left + delta.X, area.Left, area.Right - Start.Width),
                    Clamp(Start.Top + delta.Y, area.Top, area.Bottom - Start.Height), Start.Width, Start.Height);

            var width = X == 0 ? Start.Width : Clamp(Start.Width + X * delta.X, Math.Min(Minimum.Width, Start.Width),
                X < 0 ? Start.Right - area.Left : area.Right - Start.Left);
            var height = Y == 0 ? Start.Height : Clamp(Start.Height + Y * delta.Y, Math.Min(Minimum.Height, Start.Height),
                Y < 0 ? Start.Bottom - area.Top : area.Bottom - Start.Top);
            return new Rect(X < 0 ? Start.Right - width : Start.Left, Y < 0 ? Start.Bottom - height : Start.Top, width, height);
        }
    }
}
