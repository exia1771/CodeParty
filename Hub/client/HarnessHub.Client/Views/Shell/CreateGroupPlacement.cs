using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.Data;

namespace HarnessHub.Client.Views.Shell;

/// <summary>Moves and resizes the new-conversation card in host-relative DIPs.</summary>
internal sealed class CreateGroupPlacement
{
    private const double DefaultWidth = 948, DefaultHeight = 586;
    private const double MinimumWidth = 355, MinimumHeight = 335;
    private readonly FrameworkElement host;
    private readonly Grid card;
    private readonly TranslateTransform origin = new();
    private readonly Func<Point> pointer;
    private Rect? preferred;
    private Drag? drag;

    internal CreateGroupPlacement(FrameworkElement host, Grid card, params Thumb[] moveHandles)
        : this(host, card, () => Mouse.GetPosition(host), moveHandles) { }

    internal CreateGroupPlacement(FrameworkElement host, Grid card, Func<Point> pointer, params Thumb[] moveHandles)
    {
        this.host = host;
        this.card = card;
        this.pointer = pointer;
        card.RenderTransform = origin;
        foreach (var handle in moveHandles) Connect(handle, 0, 0);

        var hitArea = new FrameworkElementFactory(typeof(Border));
        hitArea.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        var template = new ControlTemplate(typeof(Thumb)) { VisualTree = hitArea };
        AddEdge("Left", -1, 0, Cursors.SizeWE);
        AddEdge("Right", 1, 0, Cursors.SizeWE);
        AddEdge("Top", 0, -1, Cursors.SizeNS);
        AddEdge("Bottom", 0, 1, Cursors.SizeNS);
        AddEdge("TopLeft", -1, -1, Cursors.SizeNWSE);
        AddEdge("TopRight", 1, -1, Cursors.SizeNESW);
        AddEdge("BottomLeft", -1, 1, Cursors.SizeNESW);
        AddEdge("BottomRight", 1, 1, Cursors.SizeNWSE);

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

        void AddEdge(string name, int x, int y, Cursor cursor)
        {
            // Match PopupResizeEdges: half the 8 DIP hit area extends outside the card.
            var thumb = new Thumb
            {
                Tag = name, Cursor = cursor, Focusable = false, Template = template,
                Width = x == 0 ? double.NaN : y == 0 ? 8 : 16,
                Height = y == 0 ? double.NaN : x == 0 ? 8 : 16,
                HorizontalAlignment = x < 0 ? HorizontalAlignment.Left : x > 0 ? HorizontalAlignment.Right : HorizontalAlignment.Stretch,
                VerticalAlignment = y < 0 ? VerticalAlignment.Top : y > 0 ? VerticalAlignment.Bottom : VerticalAlignment.Stretch,
                Margin = new Thickness(x < 0 ? -4 : x == 0 ? 12 : 0, y < 0 ? -4 : y == 0 ? 12 : 0,
                    x > 0 ? -4 : x == 0 ? 12 : 0, y > 0 ? -4 : y == 0 ? 12 : 0)
            };
            Grid.SetColumnSpan(thumb, Math.Max(1, card.ColumnDefinitions.Count));
            Grid.SetRowSpan(thumb, Math.Max(1, card.RowDefinitions.Count));
            Panel.SetZIndex(thumb, int.MaxValue);
            Connect(thumb, x, y);
            card.Children.Add(thumb);
        }
    }

    private Rect Area => new(10, 36, Math.Max(0, host.ActualWidth - 20), Math.Max(0, host.ActualHeight - 46));

    private void Restore()
    {
        if (ShellLayoutStore.Shared is { } store)
        {
            var saved = store.Current.CreateGroupBounds;
            preferred = saved is { Width: > 0, Height: > 0 } && double.IsFinite(saved.Left) && double.IsFinite(saved.Top)
                && double.IsFinite(saved.Width) && double.IsFinite(saved.Height)
                ? new Rect(saved.Left, saved.Top, saved.Width, saved.Height) : null;
        }
        Fit();
    }

    private void Fit()
    {
        TryCancel();
        if (host.ActualWidth <= 0 || host.ActualHeight <= 0) return;
        var area = Area;
        var width = Math.Min(area.Width, Math.Max(MinimumWidth, preferred?.Width ?? DefaultWidth));
        var height = Math.Min(area.Height, Math.Max(MinimumHeight, preferred?.Height ?? DefaultHeight));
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
        origin.X = bounds.Left;
        origin.Y = bounds.Top;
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
                drag = new Drag(handle, new Rect(origin.X, origin.Y, card.Width, card.Height), pointer(), x, y);
        };
        handle.DragDelta += (_, _) =>
        {
            if (drag is { } current && current.Handle == handle) Apply(current.At(pointer(), Area));
        };
        handle.DragCompleted += (_, args) =>
        {
            if (drag is not { } current || current.Handle != handle) return;
            drag = null;
            // Release can arrive before the last mouse-move or layout pass.
            var start = current.Start;
            var end = args.Canceled ? start : current.At(pointer(), Area);
            Apply(end);
            if (end == start) return;

            // A narrow host may have temporarily reduced one axis. Only commit the axes the user changed.
            var previous = preferred ?? new Rect(start.Left, start.Top, DefaultWidth, DefaultHeight);
            var bounds = new Rect(
                end.Left == start.Left && end.Width == start.Width ? previous.Left : end.Left,
                end.Top == start.Top && end.Height == start.Height ? previous.Top : end.Top,
                end.Width == start.Width ? previous.Width : end.Width,
                end.Height == start.Height ? previous.Height : end.Height);
            preferred = bounds;
            var saved = new ShellLayoutStore.WindowBounds(bounds.Left, bounds.Top, bounds.Width, bounds.Height, false, DateTimeOffset.UtcNow);
            _ = ShellLayoutStore.Shared?.UpdateAsync(p => p with { CreateGroupBounds = saved });
        };
    }

    private sealed record Drag(Thumb Handle, Rect Start, Point Pointer, int X, int Y)
    {
        public Rect At(Point point, Rect area)
        {
            var delta = point - Pointer;
            if (X == 0 && Y == 0)
                return new Rect(Clamp(Start.Left + delta.X, area.Left, area.Right - Start.Width),
                    Clamp(Start.Top + delta.Y, area.Top, area.Bottom - Start.Height), Start.Width, Start.Height);

            var width = X == 0 ? Start.Width : Clamp(Start.Width + X * delta.X, Math.Min(MinimumWidth, Start.Width),
                X < 0 ? Start.Right - area.Left : area.Right - Start.Left);
            var height = Y == 0 ? Start.Height : Clamp(Start.Height + Y * delta.Y, Math.Min(MinimumHeight, Start.Height),
                Y < 0 ? Start.Bottom - area.Top : area.Bottom - Start.Top);
            return new Rect(X < 0 ? Start.Right - width : Start.Left, Y < 0 ? Start.Bottom - height : Start.Top, width, height);
        }
    }
}
