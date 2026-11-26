using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace HarnessHub.Client.Views.Overview;

/// <summary>
/// Wraps one floating overview tile (combined workspace+files or friends) with independent drag-to-move
/// and eight-edge/corner resize handles, delegating bounds clamping and persistence to its parent
/// <see cref="OverviewTileLayout"/>.
/// </summary>
public sealed class FloatingTile : ContentControl
{
    public static readonly DependencyProperty IsDragHandleProperty = DependencyProperty.RegisterAttached(
        "IsDragHandle", typeof(bool), typeof(FloatingTile), new PropertyMetadata(false));

    /// <summary>
    /// Marks a surface (such as the combined tile's folder row) whose non-button area directly drags the tile —
    /// including drags starting on read-only text boxes — without intercepting double-clicks (no double-click reset).
    /// </summary>
    public static readonly DependencyProperty IsDragSurfaceProperty = DependencyProperty.RegisterAttached(
        "IsDragSurface", typeof(bool), typeof(FloatingTile), new PropertyMetadata(false));

    /// <summary>Reserves double-click for content with its own action, while still allowing tile drag.</summary>
    public static readonly DependencyProperty BlocksHeaderResetProperty = DependencyProperty.RegisterAttached(
        "BlocksHeaderReset", typeof(bool), typeof(FloatingTile), new PropertyMetadata(false));

    public static readonly DependencyProperty CanResizeVerticalProperty = DependencyProperty.Register(
        nameof(CanResizeVertical), typeof(bool), typeof(FloatingTile),
        new PropertyMetadata(true, (target, _) => ((FloatingTile)target).UpdateResizeEdgeVisibility()));

    public static bool GetIsDragHandle(DependencyObject element) => (bool)element.GetValue(IsDragHandleProperty);

    public static void SetIsDragHandle(DependencyObject element, bool value) => element.SetValue(IsDragHandleProperty, value);

    public static bool GetIsDragSurface(DependencyObject element) => (bool)element.GetValue(IsDragSurfaceProperty);

    public static void SetIsDragSurface(DependencyObject element, bool value) => element.SetValue(IsDragSurfaceProperty, value);

    public static bool GetBlocksHeaderReset(DependencyObject element) => (bool)element.GetValue(BlocksHeaderResetProperty);

    public static void SetBlocksHeaderReset(DependencyObject element, bool value) => element.SetValue(BlocksHeaderResetProperty, value);

    public bool CanResizeVertical
    {
        get => (bool)GetValue(CanResizeVerticalProperty);
        set => SetValue(CanResizeVerticalProperty, value);
    }

    /// <summary>Optional top header element (e.g. folder row) measured separately by <see cref="OverviewTileLayout"/>.</summary>
    public FrameworkElement? HeaderElement { get; set; }

    private readonly List<Thumb> hookedThumbs = [];
    private bool pendingDrag;
    private bool dragging;
    private Point dragStartPoint;
    private Rect dragStartRect;
    private TextBoxBase? dragSourceTextBox;

    private bool resizing;
    private TileResizeEdge resizeEdge;
    private Point resizeStartPoint;
    private Rect resizeStartRect;
    private double syntheticResizeDx;
    private double syntheticResizeDy;

    public FloatingTile()
    {
        PreviewMouseLeftButtonDown += OnTileMouseDown;
        PreviewMouseMove += OnTileMouseMove;
        PreviewMouseLeftButtonUp += OnTileMouseUp;
        LostMouseCapture += OnTileLostCapture;
        PreviewKeyDown += OnTileKeyDown;
    }

    private OverviewTileLayout? Layout => VisualTreeHelper.GetParent(this) as OverviewTileLayout;

    private OverviewTileRole Role => OverviewTileLayout.GetRole(this);

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        DetachThumbs();
        if (GetTemplateChild("PART_ResizeEdges") is not DependencyObject edges) return;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(edges); i++)
        {
            if (VisualTreeHelper.GetChild(edges, i) is not Thumb thumb) continue;
            thumb.DragStarted += OnResizeStarted;
            thumb.DragDelta += OnResizeDelta;
            thumb.DragCompleted += OnResizeCompleted;
            hookedThumbs.Add(thumb);
        }

        UpdateResizeEdgeVisibility();
    }

    private void UpdateResizeEdgeVisibility()
    {
        var allowVertical = CanResizeVertical;
        foreach (var thumb in hookedThumbs)
        {
            if (thumb.Tag is not string tag || !Enum.TryParse<TileResizeEdge>(tag, out var edge)) continue;
            var verticalEdge = edge is not (TileResizeEdge.Left or TileResizeEdge.Right);
            thumb.Visibility = !verticalEdge || allowVertical ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void DetachThumbs()
    {
        foreach (var thumb in hookedThumbs)
        {
            thumb.DragStarted -= OnResizeStarted;
            thumb.DragDelta -= OnResizeDelta;
            thumb.DragCompleted -= OnResizeCompleted;
        }

        hookedThumbs.Clear();
    }

    private void OnTileMouseDown(object sender, MouseButtonEventArgs args)
    {
        if (Layout is not { } layout) return;
        layout.BringToFront(Role);

        var source = args.OriginalSource as DependencyObject;
        if (args.ClickCount == 2 && TryResetFromHeader(source))
        {
            args.Handled = true;
            return;
        }

        if (args.ClickCount > 1 || !CanStartDrag(source)) return;
        pendingDrag = true;
        dragging = false;
        dragSourceTextBox = FindAncestor<TextBoxBase>(source);
        dragStartPoint = args.GetPosition(layout);
        dragStartRect = layout.BeginInteraction(Role);
    }

    private void OnTileMouseMove(object sender, MouseEventArgs args)
    {
        if ((!pendingDrag && !dragging) || Layout is not { } layout) return;
        if (args.LeftButton != MouseButtonState.Pressed)
        {
            FinishDrag(commit: dragging);
            return;
        }

        if (StepDrag(layout, args.GetPosition(layout), requireCapture: true))
        {
            args.Handled = true;
        }
    }

    /// <summary>Shared threshold + preview drag step (also exercised by synthetic checks after real MouseDown).</summary>
    internal bool TryStepDrag(Point currentInLayout, bool requireCapture = true) =>
        Layout is { } layout && StepDrag(layout, currentInLayout, requireCapture);

    internal bool HasPendingDrag => pendingDrag;

    private bool StepDrag(OverviewTileLayout layout, Point current, bool requireCapture)
    {
        if (!pendingDrag && !dragging) return false;
        var dx = current.X - dragStartPoint.X;
        var dy = current.Y - dragStartPoint.Y;

        if (!dragging)
        {
            if (Math.Abs(dx) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(dy) < SystemParameters.MinimumVerticalDragDistance)
            {
                return false;
            }

            if (requireCapture && !CaptureMouse())
            {
                pendingDrag = false;
                dragSourceTextBox = null;
                return false;
            }

            if (dragSourceTextBox is TextBox box && box.SelectionLength > 0)
            {
                box.SelectionLength = 0;
            }

            pendingDrag = false;
            dragging = true;
        }

        layout.PreviewDrag(Role, dragStartRect, dx, dy);
        return true;
    }

    private void OnTileMouseUp(object sender, MouseButtonEventArgs args)
    {
        if (!pendingDrag && !dragging) return;
        var wasDragging = dragging;
        FinishDrag(commit: wasDragging);
        if (wasDragging) args.Handled = true;
    }

    private void OnTileLostCapture(object sender, MouseEventArgs args)
    {
        if (!ReferenceEquals(args.OriginalSource, this)) return;
        if (dragging) FinishDrag(commit: true);
        pendingDrag = false;
    }

    private void OnTileKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape || (!dragging && !resizing)) return;
        if (dragging) FinishDrag(commit: false);
        if (resizing)
        {
            resizing = false;
            Layout?.CancelInteraction(Role);
        }

        args.Handled = true;
    }

    private void FinishDrag(bool commit)
    {
        var wasDragging = dragging;
        pendingDrag = false;
        dragging = false;
        dragSourceTextBox = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (!wasDragging || Layout is not { } layout) return;
        if (commit) _ = layout.CommitInteractionAsync(Role);
        else layout.CancelInteraction(Role);
    }

    private void OnResizeStarted(object sender, DragStartedEventArgs args)
    {
        if (sender is not Thumb { Tag: string tag } || !Enum.TryParse<TileResizeEdge>(tag, out var edge)) return;
        if (!CanResizeVertical && edge is not (TileResizeEdge.Left or TileResizeEdge.Right)) return;
        if (Layout is not { } layout) return;

        resizing = true;
        resizeEdge = edge;
        resizeStartRect = layout.BeginInteraction(Role);
        resizeStartPoint = Mouse.GetPosition(layout);
        syntheticResizeDx = 0;
        syntheticResizeDy = 0;
        args.Handled = true;
    }

    private void OnResizeDelta(object sender, DragDeltaEventArgs args)
    {
        if (!resizing || Layout is not { } layout) return;

        double dx;
        double dy;
        if (Mouse.LeftButton == MouseButtonState.Pressed)
        {
            var current = Mouse.GetPosition(layout);
            dx = current.X - resizeStartPoint.X;
            dy = current.Y - resizeStartPoint.Y;
        }
        else
        {
            syntheticResizeDx += args.HorizontalChange;
            syntheticResizeDy += args.VerticalChange;
            dx = syntheticResizeDx;
            dy = syntheticResizeDy;
        }

        layout.PreviewResize(Role, resizeStartRect, resizeEdge, dx, dy);
        args.Handled = true;
    }

    private void OnResizeCompleted(object sender, DragCompletedEventArgs args)
    {
        if (!resizing) return;
        resizing = false;
        if (Layout is not { } layout) return;
        if (args.Canceled) layout.CancelInteraction(Role);
        else _ = layout.CommitInteractionAsync(Role);
        args.Handled = true;
    }

    internal bool TryResetFromHeader(DependencyObject? source)
    {
        if (Layout is not { } layout || !IsInsideExplicitDragHandle(source)) return false;
        FinishDrag(commit: false);
        _ = layout.ResetTileAsync(Role);
        return true;
    }

    internal bool IsInsideExplicitDragHandle(DependencyObject? source)
    {
        var current = source;
        while (current is not null && !ReferenceEquals(current, this))
        {
            if (current is ButtonBase or Thumb or TextBoxBase || GetBlocksHeaderReset(current)) return false;
            if (GetIsDragHandle(current)) return true;
            current = ParentOf(current);
        }

        return false;
    }

    internal bool CanStartDrag(DependencyObject? source)
    {
        var sawTextBox = false;
        var current = source;
        while (current is not null && !ReferenceEquals(current, this))
        {
            if (current is ButtonBase or Thumb or ScrollBar or ComboBox or ComboBoxItem
                or ListBoxItem or MenuItem or Slider or Hyperlink)
            {
                return false;
            }

            if (current is TextBoxBase)
            {
                sawTextBox = true;
            }

            if (GetIsDragHandle(current) || GetIsDragSurface(current)) return true;
            current = ParentOf(current);
        }

        return !sawTextBox;
    }

    private T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        var current = source;
        while (current is not null && !ReferenceEquals(current, this))
        {
            if (current is T match) return match;
            current = ParentOf(current);
        }

        return null;
    }

    private static DependencyObject? ParentOf(DependencyObject node) =>
        node is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetParent(node)
            : LogicalTreeHelper.GetParent(node);
}
