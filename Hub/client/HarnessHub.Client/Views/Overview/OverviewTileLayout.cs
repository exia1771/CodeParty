using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.Data;

namespace HarnessHub.Client.Views.Overview;

/// <summary>Which floating tile slot of <see cref="OverviewTileLayout"/> a child fills.</summary>
public enum OverviewTileRole
{
    WorkspaceFiles,
    Friends
}

/// <summary>Which edge or corner of a floating tile is being resized.</summary>
public enum TileResizeEdge
{
    Left,
    Right,
    Top,
    Bottom,
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight
}

/// <summary>Default vertical heights chosen for one pass of <see cref="OverviewTileLayout"/>.</summary>
internal readonly record struct OverviewTilePlan(double Workspace, double Files, double Friends, bool FilesCollapsed)
{
    /// <summary>Combined height of the folder row and (when present) the changed-files area.</summary>
    public double WorkspaceFiles => Workspace + Files;
}

/// <summary>
/// Floating tiles overlay canvas (2026-11-24 Exia): hosts two independent floating tiles directly over
/// the chat area without reserving a docked column or altering chat width:
/// <list type="bullet">
/// <item>a combined <b>Workspace + Changed Files</b> tile: when changed files count is 0 (<see cref="HasFiles"/> is false),
/// only the single-row folder bar is shown and the files section collapses with zero placeholder; when changed files
/// appear, the files section returns at the user's last remembered expanded height (or the default budget);</item>
/// <item>a <b>Friends</b> list tile: targets 35 % and stays within 40 % in short windows by default, scrolling internally.</item>
/// <item>Empty overlay space has <see cref="Panel.Background"/> = null so clicks, text selection and wheel scrolling
/// pass straight through to the chat underneath.</item>
/// <item>Each tile can be dragged and resized (width &amp; height) independently, persisting to <c>overview-tiles.json</c>
/// (<see cref="OverviewTileLayoutStore"/>); shrinking the window clamps effective bounds into the operable host area
/// without overwriting saved user intent.</item>
/// </list>
/// </summary>
public sealed class OverviewTileLayout : Panel
{
    public static readonly DependencyProperty RoleProperty = DependencyProperty.RegisterAttached(
        "Role", typeof(OverviewTileRole), typeof(OverviewTileLayout),
        new FrameworkPropertyMetadata(OverviewTileRole.WorkspaceFiles, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    public static readonly DependencyProperty SpacingProperty = Register(nameof(Spacing), 12d);
    public static readonly DependencyProperty EdgeMarginProperty = Register(nameof(EdgeMargin), 12d);
    public static readonly DependencyProperty ClampMarginProperty = Register(nameof(ClampMargin), 8d);
    public static readonly DependencyProperty DefaultTileWidthProperty = Register(nameof(DefaultTileWidth), 336d);
    public static readonly DependencyProperty TopShareProperty = Register(nameof(TopShare), 0.5d);
    public static readonly DependencyProperty FriendsShareProperty = Register(nameof(FriendsShare), 0.35d);
    public static readonly DependencyProperty FriendsMaxShareProperty = Register(nameof(FriendsMaxShare), 0.4d);
    public static readonly DependencyProperty FilesTargetHeightProperty = Register(nameof(FilesTargetHeight), 320d);
    public static readonly DependencyProperty FilesMinExpandedHeightProperty = Register(nameof(FilesMinExpandedHeight), 132d);
    public static readonly DependencyProperty FilesCollapsedHeightProperty = Register(nameof(FilesCollapsedHeight), 52d);
    public static readonly DependencyProperty FriendsMinHeightProperty = Register(nameof(FriendsMinHeight), 180d);
    public static readonly DependencyProperty CollapseHysteresisProperty = Register(nameof(CollapseHysteresis), 20d);

    /// <summary>
    /// True while the conversation has changed files to display in the combined workspace+files tile.
    /// When false, the files area and its placeholder collapse completely and only the folder row remains.
    /// </summary>
    public static readonly DependencyProperty HasFilesProperty = DependencyProperty.Register(
        nameof(HasFiles), typeof(bool), typeof(OverviewTileLayout),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));

    private static readonly DependencyPropertyKey FilesCollapsedKey = DependencyProperty.RegisterReadOnly(
        nameof(FilesCollapsed), typeof(bool), typeof(OverviewTileLayout), new FrameworkPropertyMetadata(false));

    /// <summary>True while the files section inside the combined tile is folded to its header row.</summary>
    public static readonly DependencyProperty FilesCollapsedProperty = FilesCollapsedKey.DependencyProperty;

    private OverviewTilePlan plan;
    private OverviewTileLayoutStore? store;
    private double lastFolderRowHeight = 46d;
    private double? defaultFriendsDesiredHeight;
    private Rect defaultAvoidRect = Rect.Empty;
    private readonly Dictionary<OverviewTileRole, OverviewTileLayoutStore.TilePlacement> savedPlacements = [];
    private readonly Dictionary<OverviewTileRole, Rect> activeOverrides = [];
    private readonly Dictionary<OverviewTileRole, Rect> arrangedRects = [];
    private readonly Dictionary<OverviewTileRole, int> zIndices = new()
    {
        [OverviewTileRole.WorkspaceFiles] = 1,
        [OverviewTileRole.Friends] = 2
    };
    private int nextZIndex = 3;

    public static OverviewTileRole GetRole(DependencyObject element) => (OverviewTileRole)element.GetValue(RoleProperty);

    public static void SetRole(DependencyObject element, OverviewTileRole value) => element.SetValue(RoleProperty, value);

    public double Spacing { get => (double)GetValue(SpacingProperty); set => SetValue(SpacingProperty, value); }
    public double EdgeMargin { get => (double)GetValue(EdgeMarginProperty); set => SetValue(EdgeMarginProperty, value); }
    public double ClampMargin { get => (double)GetValue(ClampMarginProperty); set => SetValue(ClampMarginProperty, value); }
    public double DefaultTileWidth { get => (double)GetValue(DefaultTileWidthProperty); set => SetValue(DefaultTileWidthProperty, value); }
    public double TopShare { get => (double)GetValue(TopShareProperty); set => SetValue(TopShareProperty, value); }
    public double FriendsShare { get => (double)GetValue(FriendsShareProperty); set => SetValue(FriendsShareProperty, value); }
    public double FriendsMaxShare { get => (double)GetValue(FriendsMaxShareProperty); set => SetValue(FriendsMaxShareProperty, value); }
    public double FilesTargetHeight { get => (double)GetValue(FilesTargetHeightProperty); set => SetValue(FilesTargetHeightProperty, value); }
    public double FilesMinExpandedHeight { get => (double)GetValue(FilesMinExpandedHeightProperty); set => SetValue(FilesMinExpandedHeightProperty, value); }
    public double FilesCollapsedHeight { get => (double)GetValue(FilesCollapsedHeightProperty); set => SetValue(FilesCollapsedHeightProperty, value); }
    public double FriendsMinHeight { get => (double)GetValue(FriendsMinHeightProperty); set => SetValue(FriendsMinHeightProperty, value); }
    public double CollapseHysteresis { get => (double)GetValue(CollapseHysteresisProperty); set => SetValue(CollapseHysteresisProperty, value); }
    public bool HasFiles { get => (bool)GetValue(HasFilesProperty); set => SetValue(HasFilesProperty, value); }
    public bool FilesCollapsed => (bool)GetValue(FilesCollapsedProperty);

    /// <summary>The heights of the last default plan pass (read by checks).</summary>
    internal OverviewTilePlan CurrentPlan => plan;

    /// <summary>Independent persistence store for tile rectangles; null keeps layouts in memory only.</summary>
    public OverviewTileLayoutStore? Store
    {
        get => store;
        set
        {
            if (ReferenceEquals(store, value)) return;
            if (store is not null) store.Changed -= OnStoreChanged;
            store = value;
            if (store is not null) store.Changed += OnStoreChanged;
            ReloadFromStore();
        }
    }

    public static Size MinSizeFor(OverviewTileRole role, bool hasFiles = true, double folderRowHeight = 46d) => role switch
    {
        OverviewTileRole.WorkspaceFiles => hasFiles
            ? new Size(200, Math.Max(44, folderRowHeight) + 52)
            : new Size(180, Math.Max(44, folderRowHeight)),
        OverviewTileRole.Friends => new Size(320, 120),
        _ => new Size(180, 48)
    };

    public static string SlotName(OverviewTileRole role) => role switch
    {
        OverviewTileRole.WorkspaceFiles => "workspace_files",
        OverviewTileRole.Friends => "friends",
        _ => "workspace_files"
    };

    /// <summary>Last arranged bounds of one tile inside this overlay (empty if not yet measured or collapsed).</summary>
    public Rect GetTileRect(OverviewTileRole role) =>
        arrangedRects.TryGetValue(role, out var rect) ? rect : Rect.Empty;

    /// <summary>True when the user has dragged or resized this tile away from its default slot.</summary>
    public bool HasCustomPlacement(OverviewTileRole role) => savedPlacements.ContainsKey(role);

    /// <summary>Saved (unclamped) user intent for a tile, if any.</summary>
    public OverviewTileLayoutStore.TilePlacement? GetSavedPlacement(OverviewTileRole role) =>
        savedPlacements.TryGetValue(role, out var placement) ? placement : null;

    public int GetTileZIndex(OverviewTileRole role) =>
        zIndices.TryGetValue(role, out var z) ? z : 0;

    /// <summary>Brings a tile above its sibling when interacted with.</summary>
    public void BringToFront(OverviewTileRole role)
    {
        zIndices[role] = ++nextZIndex;
        if (Child(role) is { } element) Panel.SetZIndex(element, zIndices[role]);
    }

    /// <summary>Starts a drag or resize interaction, returning the tile's current arranged bounds.</summary>
    public Rect BeginInteraction(OverviewTileRole role)
    {
        BringToFront(role);
        return GetTileRect(role);
    }

    /// <summary>Live-updates a tile's position during drag, clamped inside the host.</summary>
    public Rect PreviewDrag(OverviewTileRole role, Rect startRect, double dx, double dy)
    {
        var host = HostSize();
        var next = ApplyDrag(startRect, dx, dy, host, ClampMargin);
        activeOverrides[role] = next;
        InvalidateMeasure();
        return next;
    }

    /// <summary>Live-updates a tile's position and size during resize, clamped inside the host.</summary>
    public Rect PreviewResize(OverviewTileRole role, Rect startRect, TileResizeEdge edge, double dx, double dy)
    {
        var host = HostSize();
        var effectiveEdge = role == OverviewTileRole.WorkspaceFiles && !HasFiles
            && edge is not (TileResizeEdge.Left or TileResizeEdge.Right)
            ? TileResizeEdge.Right
            : edge;
        var minSize = MinSizeFor(role, HasFiles, lastFolderRowHeight);
        var next = ApplyResize(startRect, effectiveEdge, dx, dy, host, minSize, ClampMargin);
        if (role == OverviewTileRole.WorkspaceFiles && !HasFiles)
        {
            next = new Rect(next.X, startRect.Y, next.Width, startRect.Height);
        }

        if (!activeOverrides.TryGetValue(role, out var previous) || previous != next)
        {
            activeOverrides[role] = next;
            InvalidateMeasure();
        }
        return next;
    }

    /// <summary>
    /// Commits an active drag or resize into saved user state and persists to <see cref="Store"/>.
    /// When the combined workspace+files tile has zero files, its remembered expanded height is preserved.
    /// </summary>
    public Task CommitInteractionAsync(OverviewTileRole role)
    {
        if (!activeOverrides.Remove(role, out var finalRect))
        {
            return Task.CompletedTask;
        }

        double? rememberedHeight;
        if (role == OverviewTileRole.WorkspaceFiles && !HasFiles)
        {
            rememberedHeight = savedPlacements.TryGetValue(role, out var existing) ? existing.Height : null;
        }
        else
        {
            rememberedHeight = Math.Round(finalRect.Height, 1);
        }

        var placement = new OverviewTileLayoutStore.TilePlacement(
            Math.Round(finalRect.X, 1),
            Math.Round(finalRect.Y, 1),
            Math.Round(finalRect.Width, 1),
            rememberedHeight,
            GetTileZIndex(role));
        savedPlacements[role] = placement;
        arrangedRects[role] = finalRect;
        InvalidateMeasure();
        return store?.SaveTileAsync(SlotName(role), placement) ?? Task.CompletedTask;
    }

    /// <summary>Cancels an in-flight drag or resize without modifying saved state.</summary>
    public void CancelInteraction(OverviewTileRole role)
    {
        if (activeOverrides.Remove(role)) InvalidateMeasure();
    }

    /// <summary>Resets one tile back to the responsive default layout.</summary>
    public Task ResetTileAsync(OverviewTileRole role)
    {
        activeOverrides.Remove(role);
        savedPlacements.Remove(role);
        InvalidateMeasure();
        return store?.SaveTileAsync(SlotName(role), null) ?? Task.CompletedTask;
    }

    /// <summary>Resets both tiles back to the responsive default layout.</summary>
    public Task ResetAllTilesAsync()
    {
        activeOverrides.Clear();
        savedPlacements.Clear();
        InvalidateMeasure();
        return store?.ClearAllAsync() ?? Task.CompletedTask;
    }

    /// <summary>
    /// Sets an obstacle rectangle (such as the compact +N button) in this layout's coordinates that
    /// uncustomized default tile placement shifts around without restricting user drags or saved positions.
    /// </summary>
    internal void SetDefaultAvoidRect(Rect rect)
    {
        var normalized = rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0 ? Rect.Empty : rect;
        if (CloseRect(defaultAvoidRect, normalized)) return;
        defaultAvoidRect = normalized;
        if (!activeOverrides.ContainsKey(OverviewTileRole.Friends)
            && !savedPlacements.ContainsKey(OverviewTileRole.Friends))
        {
            InvalidateMeasure();
        }
    }

    /// <summary>Reloads saved placements from <see cref="Store"/> without dropping an in-flight drag/resize.</summary>
    public void ReloadFromStore()
    {
        savedPlacements.Clear();
        if (store is not null)
        {
            var snapshot = store.Current;
            LoadSlot(OverviewTileRole.WorkspaceFiles, snapshot.WorkspaceFiles);
            LoadSlot(OverviewTileRole.Friends, snapshot.Friends);
        }

        InvalidateMeasure();
    }

    private void LoadSlot(OverviewTileRole role, OverviewTileLayoutStore.TilePlacement? placement)
    {
        if (placement is not { IsValid: true }) return;
        savedPlacements[role] = placement;
        if (placement.ZIndex > 0)
        {
            zIndices[role] = placement.ZIndex;
            nextZIndex = Math.Max(nextZIndex, placement.ZIndex + 1);
        }
    }

    private void OnStoreChanged(object? sender, EventArgs args)
    {
        if (Dispatcher.CheckAccess()) ReloadFromStore();
        else Dispatcher.BeginInvoke(ReloadFromStore);
    }

    private Size HostSize() =>
        new(ActualWidth > 0 ? ActualWidth : DesiredSize.Width, ActualHeight > 0 ? ActualHeight : DesiredSize.Height);

    /// <summary>Clamps any tile rectangle into the host's operable bounds while preserving minimum usable size.</summary>
    public static Rect ClampRect(Rect rect, Size hostSize, Size minSize, double margin = 8d)
    {
        var hostW = double.IsFinite(hostSize.Width) && hostSize.Width > 0 ? hostSize.Width : Math.Max(rect.Width, minSize.Width);
        var hostH = double.IsFinite(hostSize.Height) && hostSize.Height > 0 ? hostSize.Height : Math.Max(rect.Height, minSize.Height);
        var effectiveMarginX = hostW > 2 * margin + 40 ? margin : Math.Max(0, Math.Min(margin, hostW / 8));
        var effectiveMarginY = hostH > 2 * margin + 40 ? margin : Math.Max(0, Math.Min(margin, hostH / 8));
        var maxW = Math.Max(1, hostW - 2 * effectiveMarginX);
        var maxH = Math.Max(1, hostH - 2 * effectiveMarginY);
        var minW = Math.Min(minSize.Width, maxW);
        var minH = Math.Min(minSize.Height, maxH);

        var width = Math.Clamp(double.IsFinite(rect.Width) ? rect.Width : minW, minW, maxW);
        var height = Math.Clamp(double.IsFinite(rect.Height) ? rect.Height : minH, minH, maxH);
        var maxX = Math.Max(effectiveMarginX, hostW - effectiveMarginX - width);
        var maxY = Math.Max(effectiveMarginY, hostH - effectiveMarginY - height);
        var x = Math.Clamp(double.IsFinite(rect.X) ? rect.X : maxX, effectiveMarginX, maxX);
        var y = Math.Clamp(double.IsFinite(rect.Y) ? rect.Y : effectiveMarginY, effectiveMarginY, maxY);
        return new Rect(x, y, width, height);
    }

    /// <summary>Moves a tile by (dx, dy) and clamps it inside the host's operable area.</summary>
    public static Rect ApplyDrag(Rect start, double dx, double dy, Size hostSize, double margin = 8d)
    {
        var moved = new Rect(start.X + dx, start.Y + dy, start.Width, start.Height);
        return ClampRect(moved, hostSize, new Size(start.Width, start.Height), margin);
    }

    /// <summary>Resizes a tile from one of the eight edges/corners while pinning opposite edges and staying in bounds.</summary>
    public static Rect ApplyResize(Rect start, TileResizeEdge edge, double dx, double dy, Size hostSize, Size minSize, double margin = 8d)
    {
        var hostW = double.IsFinite(hostSize.Width) && hostSize.Width > 0 ? hostSize.Width : start.Right + margin;
        var hostH = double.IsFinite(hostSize.Height) && hostSize.Height > 0 ? hostSize.Height : start.Bottom + margin;
        var marginX = hostW > 2 * margin + 40 ? margin : Math.Max(0, Math.Min(margin, hostW / 8));
        var marginY = hostH > 2 * margin + 40 ? margin : Math.Max(0, Math.Min(margin, hostH / 8));
        var maxW = Math.Max(1, hostW - 2 * marginX);
        var maxH = Math.Max(1, hostH - 2 * marginY);
        var minW = Math.Min(minSize.Width, maxW);
        var minH = Math.Min(minSize.Height, maxH);

        var left = start.Left;
        var right = start.Right;
        var top = start.Top;
        var bottom = start.Bottom;

        if (edge is TileResizeEdge.Left or TileResizeEdge.TopLeft or TileResizeEdge.BottomLeft)
        {
            left = Math.Clamp(start.Left + dx, marginX, right - minW);
        }
        else if (edge is TileResizeEdge.Right or TileResizeEdge.TopRight or TileResizeEdge.BottomRight)
        {
            right = Math.Clamp(start.Right + dx, left + minW, hostW - marginX);
        }

        if (edge is TileResizeEdge.Top or TileResizeEdge.TopLeft or TileResizeEdge.TopRight)
        {
            top = Math.Clamp(start.Top + dy, marginY, bottom - minH);
        }
        else if (edge is TileResizeEdge.Bottom or TileResizeEdge.BottomLeft or TileResizeEdge.BottomRight)
        {
            bottom = Math.Clamp(start.Bottom + dy, top + minH, hostH - marginY);
        }

        return ClampRect(new Rect(left, top, Math.Max(1, right - left), Math.Max(1, bottom - top)), hostSize, minSize, margin);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var combined = Child(OverviewTileRole.WorkspaceFiles);
        var friends = Child(OverviewTileRole.Friends);
        arrangedRects.Clear();

        var boundedWidth = !double.IsPositiveInfinity(availableSize.Width) && availableSize.Width > 0;
        var boundedHeight = !double.IsPositiveInfinity(availableSize.Height) && availableSize.Height > 0;
        var hostWidth = boundedWidth ? availableSize.Width : DefaultTileWidth + 2 * EdgeMargin;
        var marginX = boundedWidth && hostWidth > 2 * EdgeMargin + 80 ? EdgeMargin : Math.Min(EdgeMargin, Math.Max(0, (hostWidth - 180) / 2));
        var defaultWidth = Math.Clamp(DefaultTileWidth, 180d, Math.Max(180d, hostWidth - 2 * marginX));
        var defaultX = Math.Max(marginX, hostWidth - marginX - defaultWidth);

        var folderRowHeight = MeasureFolderRowHeight(combined, defaultWidth);
        if (folderRowHeight > 0) lastFolderRowHeight = folderRowHeight;

        // A bounded members-only overlay already has a fixed viewport. When both tiles are visible,
        // keep the sibling's default height budget from before the drag until the interaction ends.
        var needsNaturalFriendsHeight = !boundedHeight || combined is not null;
        if (friends is null)
        {
            defaultFriendsDesiredHeight = null;
        }
        else if (needsNaturalFriendsHeight && (!boundedHeight || defaultFriendsDesiredHeight is null
                 || !activeOverrides.ContainsKey(OverviewTileRole.Friends)))
        {
            friends.Measure(new Size(defaultWidth, double.PositiveInfinity));
            defaultFriendsDesiredHeight = friends.DesiredSize.Height;
        }
        var friendsDesired = needsNaturalFriendsHeight ? defaultFriendsDesiredHeight.GetValueOrDefault() : 0;

        bool filesCollapsed;
        if (!boundedHeight)
        {
            combined?.Measure(new Size(defaultWidth, double.PositiveInfinity));
            var combinedNatural = combined?.DesiredSize.Height ?? 0;
            var filesNatural = HasFiles ? Math.Max(0, combinedNatural - folderRowHeight) : 0;
            plan = new OverviewTilePlan(folderRowHeight, filesNatural, friendsDesired, false);
            filesCollapsed = false;

            var y = EdgeMargin;
            if (combined is not null)
            {
                arrangedRects[OverviewTileRole.WorkspaceFiles] = new Rect(defaultX, y, defaultWidth, HasFiles ? combinedNatural : folderRowHeight);
                y += arrangedRects[OverviewTileRole.WorkspaceFiles].Height + Spacing;
            }
            if (friends is not null)
            {
                arrangedRects[OverviewTileRole.Friends] = new Rect(defaultX, y, defaultWidth, friendsDesired);
            }
        }
        else
        {
            var hostSize = new Size(hostWidth, availableSize.Height);
            var marginY = availableSize.Height > 2 * EdgeMargin + 80 ? EdgeMargin : Math.Min(EdgeMargin, Math.Max(0, availableSize.Height / 10));
            var usableHeight = Math.Max(0, availableSize.Height - 2 * marginY);

            plan = Plan(usableHeight, folderRowHeight, friendsDesired,
                HasFiles && combined is not null ? cap => cap : null,
                FilesCollapsed, HasFiles);

            var defaultCombinedHeight = HasFiles ? plan.WorkspaceFiles : folderRowHeight;
            var defaultCombinedRect = new Rect(defaultX, marginY, defaultWidth, Math.Max(folderRowHeight, defaultCombinedHeight));
            var defaultFriendsRect = combined is null
                ? new Rect(defaultX, marginY, defaultWidth, Math.Min(usableHeight, 540))
                : new Rect(defaultX, Math.Max(marginY, availableSize.Height - marginY - plan.Friends), defaultWidth, Math.Max(0, plan.Friends));

            if (combined is not null)
            {
                var combinedRect = ResolveCombinedRect(combined, defaultCombinedRect, folderRowHeight, hostSize);
                arrangedRects[OverviewTileRole.WorkspaceFiles] = combinedRect;
                if (!HasFiles)
                {
                    filesCollapsed = false;
                }
                else
                {
                    var hasCustomExpandedHeight = activeOverrides.ContainsKey(OverviewTileRole.WorkspaceFiles)
                        || (savedPlacements.TryGetValue(OverviewTileRole.WorkspaceFiles, out var saved) && saved.Height is > 0);
                    var filesHeight = Math.Max(0, combinedRect.Height - folderRowHeight);
                    filesCollapsed = hasCustomExpandedHeight
                        ? filesHeight < FilesMinExpandedHeight + (FilesCollapsed ? CollapseHysteresis : 0)
                        : plan.FilesCollapsed;
                }
            }
            else
            {
                filesCollapsed = false;
            }

            if (friends is not null)
            {
                arrangedRects[OverviewTileRole.Friends] = ResolveFriendsRect(defaultFriendsRect, hostSize);
            }
        }

        if (FilesCollapsed != filesCollapsed) SetValue(FilesCollapsedKey, filesCollapsed);

        // Settle every child at its exact final bounds so internal ScrollViewers know their exact viewport.
        MeasureChild(combined, OverviewTileRole.WorkspaceFiles);
        MeasureChild(friends, OverviewTileRole.Friends);

        var maxRight = 0d;
        var maxBottom = 0d;
        foreach (var rect in arrangedRects.Values)
        {
            maxRight = Math.Max(maxRight, rect.Right + EdgeMargin);
            maxBottom = Math.Max(maxBottom, rect.Bottom + EdgeMargin);
        }

        return new Size(
            boundedWidth ? availableSize.Width : maxRight,
            boundedHeight ? availableSize.Height : maxBottom);
    }

    private double MeasureFolderRowHeight(UIElement? combined, double width)
    {
        if (combined is null) return 0;
        if (combined is FloatingTile { HeaderElement: { } header })
        {
            header.Measure(new Size(width, double.PositiveInfinity));
            if (header.DesiredSize.Height > 0) return header.DesiredSize.Height + 2; // +2 for card border
        }

        if (!HasFiles)
        {
            combined.Measure(new Size(width, double.PositiveInfinity));
            if (combined.DesiredSize.Height > 0) return combined.DesiredSize.Height;
        }

        return lastFolderRowHeight;
    }

    private Rect ResolveCombinedRect(UIElement combined, Rect defaultRect, double folderRowHeight, Size hostSize)
    {
        var baseMinWidth = MinSizeFor(OverviewTileRole.WorkspaceFiles, HasFiles).Width;
        var maxTileWidth = Math.Max(1, hostSize.Width - 2 * ClampMargin);
        var minTileWidth = Math.Min(baseMinWidth, maxTileWidth);
        double EffectiveFolderHeight(double width)
        {
            var clampedWidth = Math.Clamp(width, minTileWidth, maxTileWidth);
            var measured = MeasureFolderRowHeight(combined, clampedWidth);
            return measured > 0 ? measured : folderRowHeight;
        }

        if (activeOverrides.TryGetValue(OverviewTileRole.WorkspaceFiles, out var active))
        {
            var targetHeight = EffectiveFolderHeight(active.Width);
            var minSize = MinSizeFor(OverviewTileRole.WorkspaceFiles, HasFiles, targetHeight);
            var candidate = HasFiles ? active : new Rect(active.X, active.Y, active.Width, targetHeight);
            return ClampRect(candidate, hostSize, minSize, ClampMargin);
        }

        if (savedPlacements.TryGetValue(OverviewTileRole.WorkspaceFiles, out var saved))
        {
            var targetRowHeight = EffectiveFolderHeight(saved.Width);
            var minSize = MinSizeFor(OverviewTileRole.WorkspaceFiles, HasFiles, targetRowHeight);
            var targetHeight = HasFiles
                ? (saved.Height is > 0 and var remembered ? remembered : defaultRect.Height)
                : targetRowHeight;
            return ClampRect(new Rect(saved.X, saved.Y, saved.Width, targetHeight), hostSize, minSize, ClampMargin);
        }

        var defaultMin = MinSizeFor(OverviewTileRole.WorkspaceFiles, HasFiles, folderRowHeight);
        return ClampRect(defaultRect, hostSize, defaultMin, ClampMargin);
    }

    private Rect ResolveFriendsRect(Rect defaultRect, Size hostSize)
    {
        var minSize = MinSizeFor(OverviewTileRole.Friends);
        if (activeOverrides.TryGetValue(OverviewTileRole.Friends, out var active))
        {
            return ClampRect(active, hostSize, minSize, ClampMargin);
        }

        if (savedPlacements.TryGetValue(OverviewTileRole.Friends, out var saved))
        {
            var height = saved.Height is > 0 and var h ? h : defaultRect.Height;
            return ClampRect(new Rect(saved.X, saved.Y, saved.Width, height), hostSize, minSize, ClampMargin);
        }

        return AvoidDefaultObstacle(defaultRect, hostSize, minSize);
    }

    private Rect AvoidDefaultObstacle(Rect defaultRect, Size hostSize, Size minSize)
    {
        if (defaultAvoidRect.IsEmpty || hostSize.Width <= 0 || hostSize.Height <= 0)
        {
            return defaultRect;
        }

        var obstacle = Rect.Inflate(defaultAvoidRect, 4, 6);
        if (!defaultRect.IntersectsWith(obstacle))
        {
            return defaultRect;
        }

        var marginX = hostSize.Width > 2 * ClampMargin + 40
            ? ClampMargin
            : Math.Max(0, Math.Min(ClampMargin, hostSize.Width / 8));
        var marginY = hostSize.Height > 2 * ClampMargin + 40
            ? ClampMargin
            : Math.Max(0, Math.Min(ClampMargin, hostSize.Height / 8));

        var aboveY = obstacle.Top - defaultRect.Height;
        if (aboveY >= marginY)
        {
            return ClampRect(new Rect(defaultRect.X, aboveY, defaultRect.Width, defaultRect.Height), hostSize, minSize, ClampMargin);
        }

        var belowY = obstacle.Bottom;
        if (belowY + defaultRect.Height <= hostSize.Height - marginY)
        {
            return ClampRect(new Rect(defaultRect.X, belowY, defaultRect.Width, defaultRect.Height), hostSize, minSize, ClampMargin);
        }

        var leftX = obstacle.Left - defaultRect.Width;
        if (leftX >= marginX)
        {
            return ClampRect(new Rect(leftX, defaultRect.Y, defaultRect.Width, defaultRect.Height), hostSize, minSize, ClampMargin);
        }

        return defaultRect;
    }

    private static bool CloseRect(Rect a, Rect b)
    {
        if (a.IsEmpty || b.IsEmpty) return a.IsEmpty && b.IsEmpty;
        return Math.Abs(a.X - b.X) <= 0.25
            && Math.Abs(a.Y - b.Y) <= 0.25
            && Math.Abs(a.Width - b.Width) <= 0.25
            && Math.Abs(a.Height - b.Height) <= 0.25;
    }

    private void MeasureChild(UIElement? child, OverviewTileRole role)
    {
        if (child is null || !arrangedRects.TryGetValue(role, out var rect)) return;
        child.Measure(new Size(Math.Max(0, rect.Width), Math.Max(0, rect.Height)));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var combined = Child(OverviewTileRole.WorkspaceFiles);
        var friends = Child(OverviewTileRole.Friends);

        ArrangeChild(combined, OverviewTileRole.WorkspaceFiles);
        ArrangeChild(friends, OverviewTileRole.Friends);

        foreach (UIElement child in InternalChildren)
        {
            if (!ReferenceEquals(child, combined) && !ReferenceEquals(child, friends))
                child.Arrange(new Rect(0, 0, 0, 0));
        }

        return finalSize;
    }

    private void ArrangeChild(UIElement? child, OverviewTileRole role)
    {
        if (child is null) return;
        Panel.SetZIndex(child, GetTileZIndex(role));
        var rect = arrangedRects.TryGetValue(role, out var found) ? found : new Rect(0, 0, 0, 0);
        child.Arrange(rect);
    }

    /// <summary>The default vertical height split for a panel <paramref name="height"/> tall (pure; the checks call it directly).</summary>
    /// <param name="filesDesiredAt">The files area's desired height when offered at most the given height; null when there are 0 files.</param>
    /// <param name="filesFill">True when the files area fills its target / budget.</param>
    internal OverviewTilePlan Plan(double height, double workspace, double friendsDesired, Func<double, double>? filesDesiredAt, bool wasCollapsed,
        bool filesFill = false)
    {
        var spacing = Spacing;
        var gaps = friendsDesired > 0 ? spacing : 0;
        // Target FriendsShare (35%) of the height, keeping FriendsMinHeight while it fits inside FriendsMaxShare (40%);
        // in short windows the 40% cap wins so a longer friend list scrolls inside without crowding out the top tile.
        var friendsMax = Math.Max(0, height * Math.Max(FriendsShare, FriendsMaxShare));
        var friendsCap = Math.Min(friendsMax, Math.Max(FriendsMinHeight, Math.Max(0, height * FriendsShare)));
        var friends = Math.Min(friendsDesired, friendsCap);
        double files = 0;
        var collapsed = false;
        if (filesDesiredAt is not null)
        {
            var topBudget = Math.Max(0, height * TopShare - workspace);
            var budget = Math.Max(0, Math.Min(topBudget, height - workspace - friends - gaps));
            // Only the budget and the previous state decide folding; the tile's measured height does not (when folded it is
            // just the header, which would otherwise unfold it on the next pass).
            collapsed = budget < FilesMinExpandedHeight + (wasCollapsed ? CollapseHysteresis : 0);
            if (!collapsed)
            {
                var cap = Math.Min(FilesTargetHeight, budget);
                files = filesFill ? cap : Math.Min(cap, filesDesiredAt(cap));
            }
            else
            {
                // The header row stays inside the top half even in a very short window.
                var cap = Math.Min(FilesCollapsedHeight, topBudget);
                files = Math.Min(cap, filesDesiredAt(cap));
            }
        }

        var combinedHeight = workspace + files;
        friends = Math.Max(0, Math.Min(friends, height - combinedHeight - gaps));
        return new OverviewTilePlan(workspace, files, friends, collapsed);
    }

    private UIElement? Child(OverviewTileRole role)
    {
        foreach (UIElement child in InternalChildren)
        {
            if (child.Visibility != Visibility.Collapsed && GetRole(child) == role) return child;
        }

        return null;
    }

    private static DependencyProperty Register(string name, double value) => DependencyProperty.Register(
        name, typeof(double), typeof(OverviewTileLayout), new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsMeasure));
}
