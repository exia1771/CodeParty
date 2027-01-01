using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Views.Shell;

internal static class PopupCardPlacementChecks
{
    internal static void Run()
    {
        var original = ShellLayoutStore.Shared;
        var folder = Directory.CreateTempSubdirectory("hh-create-group-layout-");
        try
        {
            var store = ShellLayoutStore.Shared = new ShellLayoutStore(folder.FullName);
            var view = new Surface();
            view.Expect(226, 157, 948, 586);
            Require(view.Card.Children.OfType<ResizeHandles>().Single().Children.Count == 8, "eight resize grips");
            Require(store.Current.CreateGroupBounds is null, "opening the card must not save a preference");

            foreach (var edge in new[] { "Left", "Right", "Top", "Bottom", "TopLeft", "TopRight", "BottomLeft", "BottomRight" })
            {
                var left = edge.EndsWith("Left", StringComparison.Ordinal);
                var right = edge.EndsWith("Right", StringComparison.Ordinal);
                var top = edge.StartsWith("Top", StringComparison.Ordinal);
                var bottom = edge.StartsWith("Bottom", StringComparison.Ordinal);
                view.Drag(view.Edge(edge), 12, 14);
                view.Expect(left ? 238 : 226, top ? 171 : 157, left ? 936 : right ? 960 : 948, top ? 572 : bottom ? 600 : 586);
                view.Drag(view.Edge(edge), -12, -14);
                view.Expect(226, 157, 948, 586);
            }
            view.Drag(view.LeftMove, 42, -27);
            view.Expect(268, 130, 948, 586);
            view.CancelMove();
            view.Expect(268, 130, 948, 586);
            view.Drag(view.Edge("TopLeft"), -50, -30);
            view.Expect(218, 100, 998, 616);
            view.Drag(view.Edge("BottomRight"), -2000, -2000, cancel: true);
            view.Expect(218, 100, 998, 616);

            store.WaitForPendingSavesAsync().GetAwaiter().GetResult();
            store = ShellLayoutStore.Shared = new ShellLayoutStore(folder.FullName);
            view = new Surface();
            view.Expect(218, 100, 998, 616);
            var saved = store.Current.CreateGroupBounds;
            view.Layout(330, 360);
            view.Expect(10, 36, 310, 314);
            view.Layout(1400, 900);
            view.Expect(218, 100, 998, 616);
            Require(saved == store.Current.CreateGroupBounds, "host resizing changed the stored bounds");

            view.Drag(view.Edge("BottomRight"), -2000, -2000);
            view.Expect(218, 100, 355, 335);
            view.Drag(view.RightMove, -2000, -2000);
            view.Expect(10, 36, 355, 335);
            view.Drag(view.Edge("BottomRight"), 2000, 2000);
            view.Expect(10, 36, 1380, 854);
            view.Layout(800, 900);
            view.Drag(view.Edge("Bottom"), 0, -54);
            view.Layout(1400, 900);
            view.Expect(10, 36, 1380, 800);
            store.WaitForPendingSavesAsync().GetAwaiter().GetResult();
            Require(store.Load().CreateGroupBounds is { Left: 10, Top: 36, Width: 1380, Height: 800 },
                "resizing one axis overwrote the temporarily constrained other axis");
        }
        finally
        {
            ShellLayoutStore.Shared?.WaitForPendingSavesAsync().GetAwaiter().GetResult();
            ShellLayoutStore.Shared = original;
            folder.Delete(recursive: true);
        }
    }

    private sealed class Surface
    {
        private readonly Canvas host = new();
        private readonly PopupCardPlacement placement;
        private Point pointer;
        public Grid Card { get; } = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        public Thumb LeftMove { get; } = new();
        public Thumb RightMove { get; } = new();

        public Surface()
        {
            var headers = new Grid();
            headers.Children.Add(LeftMove);
            headers.Children.Add(RightMove);
            Card.Children.Add(headers);
            host.Children.Add(Card);
            Layout(1400, 900);
            placement = new PopupCardPlacement(host, host, Card, CreateGroupDialog.CardLayout, LeftMove, RightMove) { Pointer = () => pointer };
        }

        public void Layout(double width, double height)
        {
            host.Width = width;
            host.Height = height;
            host.Measure(new Size(width, height));
            host.Arrange(new Rect(0, 0, width, height));
            host.UpdateLayout();
        }

        public Thumb Edge(string name) => Card.Children.OfType<ResizeHandles>().Single().Children.OfType<Thumb>().Single(thumb => Equals(thumb.Tag, name));

        public void CancelMove()
        {
            Require(!placement.TryCancel(), "a normal Escape should reach the dialog");
            RightMove.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            pointer += new Vector(-500, -500);
            RightMove.RaiseEvent(new DragDeltaEventArgs(-500, -500) { RoutedEvent = Thumb.DragDeltaEvent });
            Expect(10, 36, 948, 586);
            Require(placement.TryCancel() && !placement.TryCancel(), "Escape should cancel only the active drag");
        }

        public void Drag(Thumb handle, double dx, double dy, bool cancel = false)
        {
            pointer = new Point(480, 350);
            handle.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            pointer += new Vector(dx / 2, dy / 2);
            handle.RaiseEvent(new DragDeltaEventArgs(dx / 2, dy / 2) { RoutedEvent = Thumb.DragDeltaEvent });
            // A quick release changes the pointer again before the next render or DragDelta.
            pointer += new Vector(dx / 2, dy / 2);
            handle.RaiseEvent(new DragCompletedEventArgs(dx, dy, cancel) { RoutedEvent = Thumb.DragCompletedEvent });
        }

        public void Expect(double left, double top, double width, double height)
        {
            var actual = new Rect(Canvas.GetLeft(Card), Canvas.GetTop(Card), Card.Width, Card.Height);
            var expected = new Rect(left, top, width, height);
            Require(actual == expected, $"expected {expected}, got {actual}");
        }
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Create group placement: " + message);
    }
}
