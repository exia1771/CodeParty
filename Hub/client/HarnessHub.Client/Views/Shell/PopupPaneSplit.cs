using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using HarnessHub.Client.Data;

namespace HarnessHub.Client.Views.Shell;

/// <summary>Resizable boundary over two columns. Only user gestures change the preferred left share.</summary>
internal sealed class PopupPaneSplit : Thumb
{
    private readonly Grid panes;
    private readonly string key;
    private readonly double defaultFraction;
    private readonly double minLeft;
    private readonly double minRight;
    private double preferred;
    private Drag? drag;

    internal Func<double> Pointer { get; set; }

    internal PopupPaneSplit(Grid panes, string key, double defaultFraction, double minLeft, double minRight)
    {
        this.panes = panes;
        this.key = key;
        this.defaultFraction = defaultFraction;
        this.minLeft = minLeft;
        this.minRight = minRight;
        preferred = ShellLayoutStore.Shared?.PopupPaneFraction(key) ?? defaultFraction;
        Pointer = () => Mouse.GetPosition(panes).X;

        SetResourceReference(StyleProperty, "Popup.PaneSplitter");
        // Keep Tab order between the two panes, with the hit area above both.
        panes.Children.Insert(Math.Min(1, panes.Children.Count), this);
        panes.SizeChanged += (_, args) =>
        {
            if (args.WidthChanged && Visibility == Visibility.Visible && !TryCancel()) ShowSplit(preferred);
        };
        IsVisibleChanged += (_, _) => { if (!IsVisible) TryCancel(); };
        IsEnabledChanged += (_, _) => { if (!IsEnabled) TryCancel(); };
        DragStarted += (_, _) =>
        {
            if (CanResize) drag = new Drag(Pointer(), Clamp(preferred));
        };
        DragDelta += (_, _) =>
        {
            if (drag is { } start) ShowSplit(AtPointer(start));
        };
        DragCompleted += (_, args) =>
        {
            if (drag is not { } start) return;
            drag = null;
            // Sample the release even if the final mouse move never reached the thumb.
            var end = args.Canceled ? start.Fraction : AtPointer(start);
            if (end == start.Fraction) ShowSplit(preferred);
            else Commit(end);
        };
        PreviewMouseDoubleClick += (_, args) =>
        {
            if (args.ChangedButton != MouseButton.Left || !CanResize) return;
            args.Handled = true;
            Commit(defaultFraction);
        };
        KeyDown += OnSplitterKey;
        Apply(true, true);
    }

    internal void Apply(bool showLeft, bool showRight)
    {
        if (showLeft && showRight)
        {
            Visibility = Visibility.Visible;
            if (drag is null) ShowSplit(preferred);
            return;
        }
        TryCancel();
        Visibility = Visibility.Collapsed;
        panes.ColumnDefinitions[0].Width = showLeft ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        panes.ColumnDefinitions[1].Width = showRight ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    }

    internal bool TryCancel()
    {
        if (drag is null) return false;
        drag = null;
        CancelDrag();
        ShowSplit(preferred);
        return true;
    }

    private bool CanResize => Visibility == Visibility.Visible && IsEnabled && panes.ActualWidth > minLeft + minRight;

    private double Clamp(double fraction)
    {
        var width = panes.ActualWidth;
        if (width <= 0) return fraction;
        return width > minLeft + minRight
            ? Math.Clamp(fraction, minLeft / width, 1 - minRight / width)
            : minLeft / (minLeft + minRight);
    }

    private double AtPointer(Drag start) => Clamp(start.Fraction + (Pointer() - start.Pointer) / panes.ActualWidth);

    private void ShowSplit(double fraction)
    {
        var left = Clamp(fraction);
        panes.ColumnDefinitions[0].Width = new GridLength(left, GridUnitType.Star);
        panes.ColumnDefinitions[1].Width = new GridLength(1 - left, GridUnitType.Star);
    }

    private void Commit(double fraction)
    {
        ShowSplit(fraction);
        if (preferred == fraction) return;
        preferred = fraction;
        _ = ShellLayoutStore.Shared?.SavePopupPaneFractionAsync(key, fraction == defaultFraction ? null : fraction);
    }

    private void OnSplitterKey(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape && TryCancel()) { args.Handled = true; return; }
        if (!CanResize || drag is not null || Keyboard.Modifiers != ModifierKeys.None
            || args.Key is not (Key.Left or Key.Right)) return;
        args.Handled = true;
        var current = Clamp(preferred);
        var next = Clamp(current + (args.Key == Key.Left ? -10 : 10) / panes.ActualWidth);
        if (next != current) Commit(next);
    }

    private sealed record Drag(double Pointer, double Fraction);
}
