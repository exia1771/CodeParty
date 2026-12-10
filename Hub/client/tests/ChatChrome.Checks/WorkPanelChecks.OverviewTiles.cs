using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Overview;

/// <summary>
/// Floating overview tiles (2026-11-24 Exia): two independent floating tiles over the chat area —
/// (1) combined workspace + changed-files tile (collapses to folder row only with zero placeholder when file count is 0,
/// and restores the last remembered expanded size when files appear) and (2) full friends list tile.
/// Covers default height split (top ≤ 50 %, friends target 35 % and ≤ 40 % in short windows), independent drag &amp;
/// eight-edge resize, independent persistence (<c>overview-tiles.json</c>), shrink clamping, click-through empty space,
/// internal scrolling, and workspace marquee. Synthetic data only.
/// </summary>
internal static partial class WorkPanelChecks
{
    public static void CheckOverviewTiles(string? screenshots)
    {
        CheckTilePlan();
        CheckFloatingTileGeometryAndStore();
        CheckMarquee();
        CheckTilePanel(screenshots);
        CheckFolderRowBorderlessAndDirectDrag();
        CheckFloatingTileDragResizePersistClampAndClickThrough();
        CheckOverlayWatchesWorkWhenPillsOffAndZeroFiles(screenshots);
        CheckTileDragBoundaryThroughComposerToBottom(screenshots);
        Console.WriteLine("PASS: overview tiles — two floating tiles (combined folder+files without divider, direct folder-row drag incl. FolderNameText, double-click open preserved, zero-file collapse & expanded-size restore, plus friends list), click-through empty space, independent drag/8-edge resize/persistence, shrink clamping, work-watch with pills off + zero files, top ≤ 50 %, friends ≈ 35 % (≤ 40 % in short windows), workspace marquee, full-canvas drag over composer to bottom edge with local +N toggle");
    }

    private static void CheckFloatingTileGeometryAndStore()
    {
        // Pure clamp: a tile placed at bottom-right of a 1200x800 host stays fully operable when shrunk to 440x360.
        var big = new Rect(820, 520, 340, 260);
        var clamped = OverviewTileLayout.ClampRect(big, new Size(440, 360), OverviewTileLayout.MinSizeFor(OverviewTileRole.Friends));
        Assert(clamped.Left >= 0 && clamped.Top >= 0 && clamped.Right <= 440.5 && clamped.Bottom <= 360.5
                && clamped.Width >= 220 - 0.5 && clamped.Height >= 120 - 0.5,
            $"clamped tile escaped or lost operable size on shrink ({clamped})");

        // 8-edge resize math pins opposite edges and enforces min size and host bounds.
        var start = new Rect(300, 200, 300, 220);
        var host = new Size(1000, 800);
        var min = OverviewTileLayout.MinSizeFor(OverviewTileRole.WorkspaceFiles, hasFiles: true);
        var fromLeft = OverviewTileLayout.ApplyResize(start, TileResizeEdge.Left, -60, 0, host, min);
        Assert(Math.Abs(fromLeft.Right - start.Right) < 0.5 && Math.Abs(fromLeft.Width - 360) < 0.5,
            $"Left resize did not pin right edge ({fromLeft})");
        var fromTopLeft = OverviewTileLayout.ApplyResize(start, TileResizeEdge.TopLeft, 200, 200, host, min);
        Assert(Math.Abs(fromTopLeft.Right - start.Right) < 0.5 && Math.Abs(fromTopLeft.Bottom - start.Bottom) < 0.5
                && Math.Abs(fromTopLeft.Width - min.Width) < 0.5 && Math.Abs(fromTopLeft.Height - min.Height) < 0.5,
            $"TopLeft resize did not clamp to min size with pinned bottom-right ({fromTopLeft})");
        var fromBottomRight = OverviewTileLayout.ApplyResize(start, TileResizeEdge.BottomRight, 900, 900, host, min);
        Assert(fromBottomRight.Right <= host.Width - 7.5 && fromBottomRight.Bottom <= host.Height - 7.5,
            $"BottomRight resize escaped host bounds ({fromBottomRight})");

        // Independent file store: writes overview-tiles.json only, preserves null/expanded height, tolerates corrupt JSON.
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "HarnessHub-tiles-store-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new OverviewTileLayoutStore(dir);
            store.SaveTileAsync("workspace_files", new OverviewTileLayoutStore.TilePlacement(40, 24, 280, 310, 5))
                .GetAwaiter().GetResult();
            store.SaveTileAsync("friends", new OverviewTileLayoutStore.TilePlacement(600, 360, 320, 280, 6))
                .GetAwaiter().GetResult();
            store.WaitForPendingSavesAsync().GetAwaiter().GetResult();
            Assert(System.IO.File.Exists(System.IO.Path.Combine(dir, "overview-tiles.json")), "overview-tiles.json was not written");
            Assert(!System.IO.File.Exists(System.IO.Path.Combine(dir, "window-preferences.json"))
                    && !System.IO.File.Exists(System.IO.Path.Combine(dir, "client-layout.json")),
                "tile layout store touched global settings or shell layout files");
            var reloaded = new OverviewTileLayoutStore(dir).Load();
            Assert(reloaded.WorkspaceFiles is { X: 40, Y: 24, Width: 280, Height: 310, ZIndex: 5 }
                    && reloaded.Friends is { X: 600, Y: 360, Width: 320, Height: 280, ZIndex: 6 },
                "saved tile placements did not round-trip from overview-tiles.json");

            System.IO.File.WriteAllText(store.FilePath, "{ broken json");
            var fallback = new OverviewTileLayoutStore(dir).Load();
            Assert(fallback is { WorkspaceFiles: null, Friends: null }, "corrupt overview-tiles.json did not fall back cleanly");
        }
        finally
        {
            try { if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static void CheckTilePlan()
    {
        var layout = new OverviewTileLayout();
        static double Fill(double cap) => cap;
        var tall = layout.Plan(1000, 52, 2000, Fill, false, filesFill: true);
        Assert(tall is { Files: 320, FilesCollapsed: false } && tall.WorkspaceFiles <= 500 + 0.5,
            $"a tall panel did not give the files section its target height inside the top half ({tall})");
        Assert(Math.Abs(tall.Friends - 350) < 0.5, $"a long friend list did not stay at 35 % (it scrolls inside) ({tall})");

        var medium = layout.Plan(600, 52, 2000, Fill, false, filesFill: true);
        Assert(!medium.FilesCollapsed && medium.Files < 320 && medium.WorkspaceFiles <= 300 + 0.5 && medium.Friends >= 210 - 0.5,
            $"a medium panel did not shrink the files section first ({medium})");

        var shortPlan = layout.Plan(360, 52, 2000, Fill, false, filesFill: true);
        Assert(shortPlan.FilesCollapsed && shortPlan.Files <= layout.FilesCollapsedHeight + 0.5
                && shortPlan.Friends >= 360 * layout.FriendsShare - 0.5
                && shortPlan.Friends <= 360 * layout.FriendsMaxShare + 0.5,
            $"a short panel did not fold the files section to its header or exceeded the 40 % friends cap ({shortPlan})");

        // Mid-short height where FriendsMinHeight (180) still fits inside 40 % (180 / 480 = 37.5 %).
        var midShort = layout.Plan(480, 52, 2000, Fill, false, filesFill: true);
        Assert(Math.Abs(midShort.Friends - layout.FriendsMinHeight) < 0.5 && midShort.Friends <= 480 * layout.FriendsMaxShare + 0.5,
            $"a mid-short panel did not keep the floor within the 40 % cap ({midShort})");

        // Budget just above the fold threshold: unfolds when open, stays folded when folded (no flicker at the edge).
        var edge = (layout.FilesMinExpandedHeight + 8 + 52) / layout.TopShare;
        Assert(!layout.Plan(edge, 52, 2000, Fill, false, filesFill: true).FilesCollapsed
                && layout.Plan(edge, 52, 2000, Fill, true, filesFill: true).FilesCollapsed,
            "folding has no hysteresis at the threshold");

        // Zero changed files: files area collapses completely (0 height), only workspace row remains.
        var zeroFiles = layout.Plan(800, 52, 2000, null, false, filesFill: false);
        Assert(zeroFiles is { Files: 0, FilesCollapsed: false } && Math.Abs(zeroFiles.WorkspaceFiles - 52) < 0.5,
            $"zero files still reserved placeholder height ({zeroFiles})");

        // Many friends and few files: the friend list still keeps about 35 % instead of taking free height.
        var fewFiles = layout.Plan(1000, 52, 2000, _ => 70, false, filesFill: false);
        Assert(fewFiles is { Files: 70, Friends: 350, FilesCollapsed: false }, $"few files handed the free height to the friend list ({fewFiles})");

        // Folded header must stay folded until budget passes threshold + hysteresis.
        static double HeaderWhenSmall(double cap) => 48;
        var held = layout.Plan(edge, 52, 2000, HeaderWhenSmall, true, filesFill: true);
        Assert(held.FilesCollapsed && held.Files <= 48.5, $"a folded tile's header height unfolded it ({held})");
        var grown = layout.Plan(edge + 2 * layout.CollapseHysteresis, 52, 2000, HeaderWhenSmall, true, filesFill: true);
        Assert(!grown.FilesCollapsed, $"a folded tile did not unfold once the budget passed threshold + hysteresis ({grown})");

        // A very short panel: the folded header still fits inside the top half and the friend list stays within 40 %.
        var tiny = layout.Plan(200, 46, 2000, Fill, false, filesFill: true);
        Assert(tiny.FilesCollapsed && tiny.WorkspaceFiles <= 100 + 0.5
                && tiny.Friends >= 0 && tiny.Friends <= 200 * layout.FriendsMaxShare + 0.5,
            $"the folded header broke the top half or friends exceeded 40 % in a very short panel ({tiny})");
    }

    private static void CheckMarquee()
    {
        var text = new TextBox { Text = "a-very-long-workspace-folder-name-that-does-not-fit-in-the-right-panel", FontSize = 13.5, TextWrapping = TextWrapping.NoWrap, IsReadOnly = true };
        var marquee = new MarqueeText { Child = text };
        var other = new Button { Content = "other" };
        var host = new StackPanel { Width = 160 };
        host.Children.Add(marquee);
        host.Children.Add(other);
        var window = new Window { Content = host, Width = 220, Height = 140, ShowActivated = false, ShowInTaskbar = false, Title = "HarnessHub synthetic marquee" };
        window.Show();
        try
        {
            Drain();
            Assert(marquee.IsOverflowing && !marquee.IsScrolling && marquee.OpacityMask is not null && marquee.ActualWidth <= 160.5,
                "an overflowing name did not rest clipped with a fade");
            text.Focus(); Drain();
            if (!Motion.IsReduced)
            {
                Assert(marquee.IsScrolling && marquee.OpacityMask is null, "keyboard focus on an overflowing name did not start the marquee");
                Pause(1300);
                Assert(text.RenderTransform is TranslateTransform { X: < -1 }, "the marquee did not move the name");
            }
            other.Focus(); Drain();
            Assert(!marquee.IsScrolling && text.RenderTransform is TranslateTransform { X: 0 } && marquee.OpacityMask is not null,
                "leaving the name did not reset the marquee to the start");

            text.Text = "短名"; Drain();
            text.Focus(); Drain();
            Assert(!marquee.IsOverflowing && !marquee.IsScrolling && marquee.OpacityMask is null, "a name that fits scrolled or faded");
        }
        finally { window.Close(); }
    }

    private static void CheckTilePanel(string? screenshots)
    {
        var friends = Enumerable.Range(1, 12).Select(index => Friend($"磁贴好友{index:00}", Colors.CadetBlue, Colors.SteelBlue)).ToArray();
        var group = Group("合成磁贴群", friends);
        var many = Enumerable.Range(0, 60).Select(index => File($"src/tiles/part{index:00}/File{index:00}.cs", "modified", index % 9, index % 4, index * 5)).ToArray();
        group.Work.Apply(List(View(friends[0], "s1", 1, true, many, [], [])), Owners(friends));
        var fixture = new OverviewRingChecks.ShellFixture(group);
        var panel = new OverviewPanel { DataContext = fixture, TileLayoutStore = null };
        var backdrop = new Border { Child = panel };
        backdrop.SetResourceReference(Border.BackgroundProperty, "Brush.Chat.Base");
        var window = new Window { Content = backdrop, Width = 360, Height = 960, ShowActivated = false, ShowInTaskbar = false, Title = "HarnessHub synthetic overview tiles" };
        window.Show();
        try
        {
            Pause(200);
            var tiles = (OverviewTileLayout)panel.FindName("Tiles");
            var combinedTile = (FloatingTile)panel.FindName("WorkspaceFilesTile");
            var card = (FrameworkElement)panel.FindName("FolderBindingCard");
            var filesTile = (ScrollViewer)panel.FindName("OverviewScroll");
            var list = (ActivityOverflowView)panel.FindName("FriendsList");
            Rect Box(FrameworkElement element) => element.TransformToAncestor(tiles).TransformBounds(new Rect(element.RenderSize));

            void AssertSplit(string label)
            {
                Drain();
                var height = tiles.ActualHeight;
                var marginY = height > 2 * tiles.EdgeMargin + 80 ? tiles.EdgeMargin : Math.Min(tiles.EdgeMargin, Math.Max(0, height / 10));
                var usable = Math.Max(0, height - 2 * marginY);
                var top = Box(combinedTile).Bottom - marginY;
                Assert(card.ActualHeight < 56
                    && panel.FindName("FolderNameMarquee") is null
                    && panel.FindName("FolderNameText") is TextBox { TextWrapping: TextWrapping.Wrap }
                    && panel.FindName("FolderWorkspaceStatusText") is null
                    && panel.FindName("FolderReadError") is null,
                    $"{label}: the workspace row did not preserve complete wrapped name without second status row");
                Assert(top <= usable * tiles.TopShare + 1.5, $"{label}: combined workspace+files tile took more than half ({top:0} of {usable:0})");
                var friendsMax = usable * Math.Max(tiles.FriendsShare, tiles.FriendsMaxShare);
                var friendsTarget = Math.Min(friendsMax, Math.Max(tiles.FriendsMinHeight, usable * tiles.FriendsShare));
                Assert(Math.Abs(Box(list).Bottom - (height - marginY)) < 1 && Math.Abs(list.ActualHeight - friendsTarget) < 1
                        && list.ActualHeight <= friendsMax + 0.5
                        && Box(list).Top >= Box(combinedTile).Bottom - 0.5,
                    $"{label}: the friend list is not on the bottom within 35 %–40 % ({list.ActualHeight:0} of {usable:0})");
            }

            AssertSplit("tall");
            Assert(!tiles.FilesCollapsed && Math.Abs(filesTile.ActualHeight - tiles.FilesTargetHeight) < 3,
                $"tall: the files section missed its target height ({filesTile.ActualHeight:0}, {tiles.CurrentPlan}, panel {tiles.ActualHeight:0})");
            Save(backdrop, screenshots, "overview-tiles-960.png");

            // The friend list owns its scrolling: wheel inside it moves only it.
            var friendScroll = (ScrollViewer)list.FindName("OverflowScroll");
            Assert(friendScroll.ScrollableHeight > 1, "12 friends did not overflow the floating list into its own scroll area");
            var filesOffset = filesTile.VerticalOffset;
            friendScroll.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120) { RoutedEvent = UIElement.MouseWheelEvent });
            Drain();
            Assert(friendScroll.VerticalOffset > 0 && Math.Abs(filesTile.VerticalOffset - filesOffset) < 0.5, "the friend list did not scroll on its own");
            Assert(((Button)list.FindName("OverflowClose")).IsVisible
                    && !Descendants<TextBlock>(list).Any(text => text.IsVisible && text.Text.Contains("点头像看资料", StringComparison.Ordinal))
                    && Descendants<Button>(list).Any(button => button.IsVisible && System.Windows.Automation.AutomationProperties.GetName(button) == "邀请好友")
                    && KeyboardNavigation.GetTabNavigation((DependencyObject)list.FindName("OverflowRoot")) == KeyboardNavigationMode.Continue,
                "the floating friend list lacks its close button, retained the redundant hint, lost invite, or traps Tab");

            window.Height = 620;
            Pause(120);
            AssertSplit("medium");
            Assert(!tiles.FilesCollapsed && filesTile.ActualHeight < tiles.FilesTargetHeight - 1, "medium: the files section did not shrink first");
            Save(backdrop, screenshots, "overview-tiles-620.png");

            window.Height = 400;
            Pause(120);
            AssertSplit("short");
            Assert(tiles.FilesCollapsed && filesTile.ActualHeight <= tiles.FilesCollapsedHeight + 2, "short: the files section did not fold to its header");
            Assert(list.ActualHeight <= tiles.ActualHeight * tiles.FriendsMaxShare + 0.5 && friendScroll.ScrollableHeight > 1,
                $"short: the friend list exceeded 40 % or stopped scrolling inside ({list.ActualHeight:0} of {tiles.ActualHeight:0})");
            Save(backdrop, screenshots, "overview-tiles-400.png");

            window.Height = 960;
            Pause(120);
            Assert(!tiles.FilesCollapsed, "the files section stayed folded after the window grew back");

            // Around the fold threshold: step the height down and up a few DIP at a time; flips at most once each way.
            var flips = 0;
            var last = tiles.FilesCollapsed;
            foreach (var step in Enumerable.Range(0, 24).Select(index => 520d - index * 5).Concat(Enumerable.Range(0, 24).Select(index => 405d + index * 5)))
            {
                window.Height = step;
                Drain(); Drain();
                if (tiles.FilesCollapsed != last) { flips++; last = tiles.FilesCollapsed; }
                var marginY = tiles.ActualHeight > 2 * tiles.EdgeMargin + 80 ? tiles.EdgeMargin : Math.Min(tiles.EdgeMargin, Math.Max(0, tiles.ActualHeight / 10));
                var usable = Math.Max(0, tiles.ActualHeight - 2 * marginY);
                Assert(Box(combinedTile).Bottom - marginY <= usable * tiles.TopShare + 1.5, $"{step}: combined tile left the top half");
                Assert(list.ActualHeight <= usable * tiles.FriendsMaxShare + 0.5, $"{step}: the friend list exceeded 40 % ({list.ActualHeight:0} of {usable:0})");
            }
            Assert(flips == 2, $"the files section flipped {flips} times across the fold threshold (expected one fold and one unfold)");

            // Zero changed files collapses files area and placeholder completely, leaving only the folder row.
            window.Height = 960;
            group.Work.Apply(List(View(friends[0], "s1", 2, true, [], [], [])), Owners(friends));
            Pause(150);
            Drain();
            Assert(!filesTile.IsVisible && combinedTile.ActualHeight < 64 && !combinedTile.CanResizeVertical,
                $"zero files did not collapse the combined tile to folder row only (visible={filesTile.IsVisible}, height={combinedTile.ActualHeight:0})");
            Assert(list.ActualHeight <= tiles.ActualHeight * 0.4 && friendScroll.ScrollableHeight > 1,
                $"zero files: the friend list took more than 40 % or stopped scrolling ({list.ActualHeight:0} of {tiles.ActualHeight:0})");
            Save(backdrop, screenshots, "overview-tiles-zero-files.png");
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// 2026-11-24 Exia: combined tile drops the thin border under the folder row (no FilesDivider),
    /// allows dragging the entire tile directly from any non-button area of the folder row (including FolderNameText),
    /// and preserves ChooseFolderButton, double-click open on icon &amp; FolderNameText, and 8-edge resize thumbs.
    /// </summary>
    private static void CheckFolderRowBorderlessAndDirectDrag()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "HarnessHub-folder-drag-" + Guid.NewGuid().ToString("N"));
        try
        {
            var friends = new[] { Friend("拖拽好友", Colors.CadetBlue, Colors.SteelBlue) };
            var group = Group("合成文件夹拖拽群", friends);
            var files = new[] { File("src/drag/Demo.cs", "modified", 5, 2, 1) };
            group.Work.Apply(List(View(friends[0], "s1", 1, true, files, [], [])), Owners(friends));
            var fixture = new OverviewRingChecks.ShellFixture(group);
            var store = new OverviewTileLayoutStore(dir);

            var panel = new OverviewPanel { DataContext = fixture, TileLayoutStore = store };
            var window = new Window { Content = panel, Width = 1040, Height = 760, ShowActivated = false, ShowInTaskbar = false, Title = "HarnessHub synthetic folder row drag" };
            window.Show();
            try
            {
                Pause(150);
                Drain();
                var tiles = (OverviewTileLayout)panel.FindName("Tiles");
                var combinedTile = (FloatingTile)panel.FindName("WorkspaceFilesTile");
                var folderRow = (DockPanel)panel.FindName("FolderRow");
                var folderIcon = (Border)panel.FindName("FolderIcon");
                var folderName = (TextBox)panel.FindName("FolderNameText");
                var chooseButton = (Button)panel.FindName("ChooseFolderButton");
                var dragGrip = (Border)panel.FindName("WorkspaceDragGrip");

                // 1. Thin horizontal divider under the folder row is removed.
                Assert(panel.FindName("FilesDivider") is null, "FilesDivider was not removed from OverviewPanel");

                // 2. The folder area drags, while its nested name, icon and edit controls keep their own gestures.
                Assert(FloatingTile.GetIsDragSurface(folderRow) && !FloatingTile.GetIsDragHandle(folderRow),
                    "FolderRow must use IsDragSurface (not IsDragHandle)");
                Assert(combinedTile.CanStartDrag(folderRow) && combinedTile.CanStartDrag(folderIcon) && combinedTile.CanStartDrag(folderName),
                    "non-button areas of FolderRow (including FolderNameText and FolderIcon) must allow starting a tile drag");
                Assert(!combinedTile.CanStartDrag(chooseButton),
                    "ChooseFolderButton must remain excluded from tile drag");
                Assert(!combinedTile.IsInsideExplicitDragHandle(folderName) && !combinedTile.IsInsideExplicitDragHandle(folderIcon)
                    && combinedTile.IsInsideExplicitDragHandle(dragGrip) && combinedTile.IsInsideExplicitDragHandle(folderRow)
                    && !combinedTile.IsInsideExplicitDragHandle(chooseButton),
                    "header and grip must reset the tile without swallowing folder name, icon or edit actions");

                var resizeThumbs = Descendants<System.Windows.Controls.Primitives.Thumb>(combinedTile).ToArray();
                Assert(resizeThumbs.Length == 8 && resizeThumbs.All(thumb => !combinedTile.CanStartDrag(thumb)),
                    $"combined tile lost 8 resize thumbs or allowed dragging from a resize thumb (count={resizeThumbs.Length})");

                // 3. Drag starting on FolderNameText moves WorkspaceFilesTile cleanly and clears accidental text selection.
                var before = tiles.GetTileRect(OverviewTileRole.WorkspaceFiles);
                folderName.SelectAll();
                var textBoxSawDown = false;
                void TrackTextBoxDown(object s, MouseButtonEventArgs e) => textBoxSawDown = true;
                folderName.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(TrackTextBoxDown), handledEventsToo: false);
                var downOnName = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = Mouse.PreviewMouseDownEvent,
                    Source = folderName
                };
                folderName.RaiseEvent(downOnName);
                folderName.RemoveHandler(UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(TrackTextBoxDown));
                Assert(textBoxSawDown && combinedTile.HasPendingDrag,
                    $"single MouseDown on FolderNameText should arm pending drag without blocking FolderNameText from receiving MouseDown (saw={textBoxSawDown}, pending={combinedTile.HasPendingDrag})");

                // Child TextBox releasing capture during handoff bubbles LostMouseCapture up to FloatingTile; it must NOT cancel pending or active drag.
                folderName.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
                {
                    RoutedEvent = Mouse.LostMouseCaptureEvent,
                    Source = folderName
                });
                Assert(combinedTile.HasPendingDrag,
                    "bubbled LostMouseCapture from child FolderNameText cancelled pending drag");

                var startPos = Mouse.GetPosition(tiles);
                Assert(combinedTile.TryStepDrag(new Point(startPos.X - 160, startPos.Y + 40), requireCapture: false),
                    "moving past drag threshold from FolderNameText did not activate tile drag");
                Assert(folderName.SelectionLength == 0,
                    "activating tile drag from FolderNameText left stale text selection");

                folderName.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
                {
                    RoutedEvent = Mouse.LostMouseCaptureEvent,
                    Source = folderName
                });
                Assert(combinedTile.TryStepDrag(new Point(startPos.X - 160, startPos.Y + 40), requireCapture: false),
                    "bubbled LostMouseCapture from child FolderNameText terminated active drag");

                var upOnName = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = Mouse.PreviewMouseUpEvent,
                    Source = folderName
                };
                folderName.RaiseEvent(upOnName);
                store.WaitForPendingSavesAsync().GetAwaiter().GetResult();
                Drain();

                var afterNameDrag = tiles.GetTileRect(OverviewTileRole.WorkspaceFiles);
                Assert(upOnName.Handled && Math.Abs(afterNameDrag.X - (before.X - 160)) < 2 && Math.Abs(afterNameDrag.Y - (before.Y + 40)) < 2,
                    $"dragging from FolderNameText did not move WorkspaceFilesTile ({afterNameDrag} vs {before})");

                // 4. Drag starting on FolderIcon also moves WorkspaceFilesTile.
                var downOnIcon = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = Mouse.PreviewMouseDownEvent,
                    Source = folderIcon
                };
                folderIcon.RaiseEvent(downOnIcon);
                Assert(!downOnIcon.Handled && combinedTile.HasPendingDrag,
                    "single MouseDown on FolderIcon did not arm pending drag");
                var iconStart = Mouse.GetPosition(tiles);
                Assert(combinedTile.TryStepDrag(new Point(iconStart.X - 40, iconStart.Y + 25), requireCapture: false),
                    "moving past drag threshold from FolderIcon did not activate tile drag");
                var upOnIcon = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = Mouse.PreviewMouseUpEvent,
                    Source = folderIcon
                };
                folderIcon.RaiseEvent(upOnIcon);
                store.WaitForPendingSavesAsync().GetAwaiter().GetResult();
                Drain();
                var afterIconDrag = tiles.GetTileRect(OverviewTileRole.WorkspaceFiles);
                Assert(Math.Abs(afterIconDrag.X - (afterNameDrag.X - 40)) < 2 && Math.Abs(afterIconDrag.Y - (afterNameDrag.Y + 25)) < 2,
                    $"dragging from FolderIcon did not move WorkspaceFilesTile ({afterIconDrag} vs {afterNameDrag})");

                // 5. Clicking ChooseFolderButton never arms a drag.
                var downOnChoose = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = Mouse.PreviewMouseDownEvent,
                    Source = chooseButton
                };
                chooseButton.RaiseEvent(downOnChoose);
                Assert(!combinedTile.HasPendingDrag, "MouseDown on ChooseFolderButton armed a tile drag");

                // 6. Double-clicking FolderNameText / FolderIcon is NOT swallowed by FloatingTile (does not reset custom placement).
                Assert(tiles.HasCustomPlacement(OverviewTileRole.WorkspaceFiles),
                    "expected custom placement before double-click open check");
                var dblOnName = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = Control.PreviewMouseDoubleClickEvent,
                    Source = folderName
                };
                folderName.RaiseEvent(dblOnName);
                Drain();
                Assert(!dblOnName.Handled && tiles.HasCustomPlacement(OverviewTileRole.WorkspaceFiles),
                    "double-clicking FolderNameText was swallowed or reset tile placement");

                var friendsTile = (FloatingTile)panel.FindName("FriendsTile");
                var friendsView = (ActivityOverflowView)panel.FindName("FriendsList");
                var friendsHeader = (DockPanel)friendsView.FindName("OverflowHeader");
                var invite = (Button)friendsView.FindName("InviteButton");
                var friendsStart = tiles.BeginInteraction(OverviewTileRole.Friends);
                tiles.PreviewDrag(OverviewTileRole.Friends, friendsStart, -80, -20);
                tiles.CommitInteractionAsync(OverviewTileRole.Friends).GetAwaiter().GetResult();

                Assert(combinedTile.TryResetFromHeader(folderRow) && !combinedTile.TryResetFromHeader(folderName)
                    && !combinedTile.TryResetFromHeader(folderIcon) && !friendsTile.TryResetFromHeader(invite),
                    "header reset did not distinguish the header from the controls");
                window.UpdateLayout();
                Assert(!tiles.HasCustomPlacement(OverviewTileRole.WorkspaceFiles) && tiles.HasCustomPlacement(OverviewTileRole.Friends)
                    && tiles.GetTileRect(OverviewTileRole.WorkspaceFiles) == before,
                    "resetting the workspace header did not restore its default placement independently");

                Assert(friendsTile.TryResetFromHeader(friendsHeader), "friends header did not activate tile reset");
                store.WaitForPendingSavesAsync().GetAwaiter().GetResult();
                var reopened = new OverviewTileLayoutStore(dir).Current;
                Assert(reopened.WorkspaceFiles is null && reopened.Friends is null && !tiles.HasCustomPlacement(OverviewTileRole.Friends),
                    "header reset left a custom position or size persisted on disk");
            }
            finally { window.Close(); }
        }
        finally
        {
            try { if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, recursive: true); } catch { }
        }
        Console.WriteLine("PASS: folder row borderless (no FilesDivider) + direct tile drag from FolderNameText/FolderIcon + ChooseFolderButton & double-click open preserved");
    }

    private static void CheckFloatingTileDragResizePersistClampAndClickThrough()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "HarnessHub-floating-tiles-" + Guid.NewGuid().ToString("N"));
        try
        {
            var friends = Enumerable.Range(1, 8).Select(index => Friend($"浮层好友{index:00}", Colors.CadetBlue, Colors.SteelBlue)).ToArray();
            var group = Group("合成浮层磁贴群", friends);
            var many = Enumerable.Range(0, 20).Select(index => File($"src/float/File{index:00}.cs", "modified", 3, 1, index * 5)).ToArray();
            group.Work.Apply(List(View(friends[0], "s1", 1, true, many, [], [])), Owners(friends));
            var fixture = new OverviewRingChecks.ShellFixture(group);
            var store = new OverviewTileLayoutStore(dir);

            var underlyingChat = new Border { Background = Brushes.White };
            var panel = new OverviewPanel { DataContext = fixture, TileLayoutStore = store };
            var hostGrid = new Grid();
            hostGrid.Children.Add(underlyingChat);
            hostGrid.Children.Add(panel);
            var window = new Window { Content = hostGrid, Width = 1040, Height = 780, ShowActivated = false, ShowInTaskbar = false, Title = "HarnessHub synthetic floating tiles overlay" };
            window.Show();
            try
            {
                Pause(150);
                var tiles = (OverviewTileLayout)panel.FindName("Tiles");
                var combinedTile = (FloatingTile)panel.FindName("WorkspaceFilesTile");
                var filesScroll = (ScrollViewer)panel.FindName("OverviewScroll");
                var wfRect = tiles.GetTileRect(OverviewTileRole.WorkspaceFiles);
                var friendsRect = tiles.GetTileRect(OverviewTileRole.Friends);
                Assert(wfRect.Left > 500 && friendsRect.Left > 500,
                    $"default floating tiles did not align on the right of a wide chat area ({wfRect}, {friendsRect})");

                // Click-through: empty overlay area to the left of the tiles hits underlyingChat, while hitting a tile lands inside panel.
                var emptyHit = VisualTreeHelper.HitTest(hostGrid, new Point(120, 320))?.VisualHit;
                Assert(emptyHit is not null && ReferenceEquals(emptyHit, underlyingChat),
                    $"empty overlay space blocked hit-testing to chat underneath ({emptyHit})");
                var tileHit = VisualTreeHelper.HitTest(hostGrid, new Point(friendsRect.Left + 40, friendsRect.Top + 20))?.VisualHit;
                Assert(tileHit is not null && panel.IsAncestorOf(tileHit),
                    $"hitting a floating tile did not target OverviewPanel ({tileHit})");

                // Independently drag and resize BOTH tiles, verify Z-order and persistence.
                var wfStart = tiles.BeginInteraction(OverviewTileRole.WorkspaceFiles);
                tiles.PreviewDrag(OverviewTileRole.WorkspaceFiles, wfStart, -420, 30);
                tiles.CommitInteractionAsync(OverviewTileRole.WorkspaceFiles).GetAwaiter().GetResult();
                Drain();
                var wfResizeStart = tiles.BeginInteraction(OverviewTileRole.WorkspaceFiles);
                tiles.PreviewResize(OverviewTileRole.WorkspaceFiles, wfResizeStart, TileResizeEdge.BottomRight, 40, -60);
                tiles.CommitInteractionAsync(OverviewTileRole.WorkspaceFiles).GetAwaiter().GetResult();

                var friendsStart = tiles.BeginInteraction(OverviewTileRole.Friends);
                tiles.PreviewDrag(OverviewTileRole.Friends, friendsStart, -120, -20);
                tiles.CommitInteractionAsync(OverviewTileRole.Friends).GetAwaiter().GetResult();
                Drain();
                var friendsResizeStart = tiles.BeginInteraction(OverviewTileRole.Friends);
                tiles.PreviewResize(OverviewTileRole.Friends, friendsResizeStart, TileResizeEdge.TopLeft, -50, -40);
                tiles.CommitInteractionAsync(OverviewTileRole.Friends).GetAwaiter().GetResult();
                store.WaitForPendingSavesAsync().GetAwaiter().GetResult();
                Drain();

                var wfSaved = tiles.GetTileRect(OverviewTileRole.WorkspaceFiles);
                var friendsSaved = tiles.GetTileRect(OverviewTileRole.Friends);
                Assert(Math.Abs(wfSaved.Width - (wfResizeStart.Width + 40)) < 2
                        && Math.Abs(wfSaved.Height - (wfResizeStart.Height - 60)) < 2,
                    $"combined workspace+files tile did not resize width/height ({wfSaved} from {wfResizeStart})");
                Assert(Math.Abs(friendsSaved.Width - (friendsResizeStart.Width + 50)) < 2
                        && Math.Abs(friendsSaved.Height - (friendsResizeStart.Height + 40)) < 2,
                    $"friends tile did not resize from TopLeft corner ({friendsSaved} from {friendsResizeStart})");
                Assert(tiles.GetTileZIndex(OverviewTileRole.Friends) > tiles.GetTileZIndex(OverviewTileRole.WorkspaceFiles),
                    "last interacted tile did not rise to top Z-index");

                // Zero files collapses combined tile to folder row only; moving/widening it while 0-file preserves expanded height.
                group.Work.Apply(List(View(friends[0], "s1", 2, true, [], [], [])), Owners(friends));
                Pause(120);
                Drain();
                var wfZero = tiles.GetTileRect(OverviewTileRole.WorkspaceFiles);
                Assert(!filesScroll.IsVisible && wfZero.Height < 64 && Math.Abs(wfZero.X - wfSaved.X) < 1.5 && Math.Abs(wfZero.Width - wfSaved.Width) < 1.5,
                    $"zero files did not collapse height while keeping X/Width ({wfZero} vs {wfSaved})");

                var zeroDragStart = tiles.BeginInteraction(OverviewTileRole.WorkspaceFiles);
                tiles.PreviewDrag(OverviewTileRole.WorkspaceFiles, zeroDragStart, 35, 15);
                tiles.CommitInteractionAsync(OverviewTileRole.WorkspaceFiles).GetAwaiter().GetResult();
                store.WaitForPendingSavesAsync().GetAwaiter().GetResult();
                Drain();

                // When changed files reappear, the files area returns at the last remembered expanded height at the moved X/Y.
                group.Work.Apply(List(View(friends[0], "s1", 3, true, many, [], [])), Owners(friends));
                Pause(120);
                Drain();
                var wfRestored = tiles.GetTileRect(OverviewTileRole.WorkspaceFiles);
                Assert(filesScroll.IsVisible
                        && Math.Abs(wfRestored.X - (wfSaved.X + 35)) < 2
                        && Math.Abs(wfRestored.Y - (wfSaved.Y + 15)) < 2
                        && Math.Abs(wfRestored.Width - wfSaved.Width) < 2
                        && Math.Abs(wfRestored.Height - wfSaved.Height) < 2,
                    $"restoring changed files did not restore remembered expanded height ({wfRestored} vs expected height {wfSaved.Height:0})");

                // Shrink window drastically: both tiles clamp inside operable host bounds without overwriting saved intent.
                window.Width = 460;
                window.Height = 420;
                Pause(120);
                Drain();
                foreach (var role in new[] { OverviewTileRole.WorkspaceFiles, OverviewTileRole.Friends })
                {
                    var r = tiles.GetTileRect(role);
                    var min = OverviewTileLayout.MinSizeFor(role, hasFiles: true);
                    Assert(r.Left >= 0 && r.Top >= 0 && r.Right <= tiles.ActualWidth + 0.5 && r.Bottom <= tiles.ActualHeight + 0.5
                            && r.Width >= Math.Min(min.Width, tiles.ActualWidth - 16) - 1
                            && r.Height >= Math.Min(min.Height, tiles.ActualHeight - 16) - 1,
                        $"tile {role} escaped operable bounds after shrinking window ({r} in {tiles.ActualWidth:0}x{tiles.ActualHeight:0})");
                }

                // Growing window back restores the saved user placements intact.
                window.Width = 1040;
                window.Height = 780;
                Pause(120);
                Drain();
                Assert(Math.Abs(tiles.GetTileRect(OverviewTileRole.WorkspaceFiles).Height - wfRestored.Height) < 1.5
                        && Math.Abs(tiles.GetTileRect(OverviewTileRole.Friends).Width - friendsSaved.Width) < 1.5,
                    "shrinking and re-expanding the window lost the user's saved tile placements");
            }
            finally { window.Close(); }

            // Reopen in a fresh window with a freshly loaded OverviewTileLayoutStore: both tiles restore.
            var reloadedStore = new OverviewTileLayoutStore(dir);
            var panel2 = new OverviewPanel { DataContext = fixture, TileLayoutStore = reloadedStore };
            var window2 = new Window { Content = panel2, Width = 1040, Height = 780, ShowActivated = false, ShowInTaskbar = false, Title = "HarnessHub synthetic floating tiles reopen" };
            window2.Show();
            try
            {
                Pause(150);
                var tiles2 = (OverviewTileLayout)panel2.FindName("Tiles");
                var snap = reloadedStore.Current;
                Assert(snap.WorkspaceFiles is { Height: > 0 } && snap.Friends is { Height: > 0 }, "reopened store missed saved tiles");
                Assert(Math.Abs(tiles2.GetTileRect(OverviewTileRole.WorkspaceFiles).X - snap.WorkspaceFiles!.X) < 1.5
                        && Math.Abs(tiles2.GetTileRect(OverviewTileRole.WorkspaceFiles).Height - snap.WorkspaceFiles.Height!.Value) < 1.5
                        && Math.Abs(tiles2.GetTileRect(OverviewTileRole.Friends).Width - snap.Friends!.Width) < 1.5
                        && Math.Abs(tiles2.GetTileRect(OverviewTileRole.Friends).Height - snap.Friends.Height!.Value) < 1.5,
                    "reopened window did not restore persisted floating tile positions and sizes");

                // Drag immediately followed by normal close/Flush() without manual awaiting must still survive reopen.
                var quickDragStart = tiles2.BeginInteraction(OverviewTileRole.Friends);
                tiles2.PreviewDrag(OverviewTileRole.Friends, quickDragStart, -180, -45);
                _ = tiles2.CommitInteractionAsync(OverviewTileRole.Friends);
                // Simulate MainWindow.Closing / MainWindowViewModel.Shutdown flushing before process exit.
                Assert(reloadedStore.Flush(), "Flush did not complete pending tile save before shutdown");
            }
            finally { window2.Close(); }

            var afterImmediateExit = new OverviewTileLayoutStore(dir).Load();
            Assert(afterImmediateExit.Friends is { } persistedFriends
                    && Math.Abs(persistedFriends.X - (reloadedStore.Current.Friends!.X)) < 1.5
                    && Math.Abs(persistedFriends.Y - (reloadedStore.Current.Friends!.Y)) < 1.5,
                "drag immediately followed by client shutdown did not persist friends tile position on disk");
        }
        finally
        {
            try { if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// Regression for the pills-off + zero-files watch gap: when global friend activity pills are disabled
    /// and the combined tile collapses WorkView at 0 files, a visible OverviewPanel must still independently
    /// watch SelectedGroup.Work so newly arriving changed files expand the tile, and release the watch on
    /// group switch, overlay hide, or window unload.
    /// </summary>
    private static void CheckOverlayWatchesWorkWhenPillsOffAndZeroFiles(string? screenshots)
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "HarnessHub-tiles-watch-" + Guid.NewGuid().ToString("N"));
        var friendA = Friend("订阅甲", Colors.CadetBlue, Colors.SteelBlue);
        var friendB = Friend("订阅乙", Colors.Coral, Colors.IndianRed);
        var groupA = Group("订阅群甲", [friendA]);
        var groupB = Group("订阅群乙", [friendB, Friend("Fixture C", Colors.Teal, Colors.CadetBlue), Friend("Fixture D", Colors.Gray, Colors.SlateGray), Friend("Fixture E", Colors.Coral, Colors.Goldenrod)]);
        var model = new MainWindowViewModel(
            new TileWatchAppInfo(),
            ContextMenuServiceProxy.Make<HarnessHub.Contracts.IQueryService>((method, _) => method.Name switch
            {
                nameof(HarnessHub.Contracts.IQueryService.GetProjectsAsync) => Task.FromResult(new HarnessHub.Contracts.Queries.ProjectsResult { Projects = [] }),
                _ => throw new NotSupportedException(method.Name)
            }),
            ContextMenuServiceProxy.Make<HarnessHub.Contracts.ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<HarnessHub.Contracts.IAdminService>((method, _) => method.Name switch
            {
                nameof(HarnessHub.Contracts.IAdminService.GetTeamsAsync) => Task.FromResult(new HarnessHub.Contracts.Admin.TeamsResult { Teams = [] }),
                _ => throw new NotSupportedException(method.Name)
            }),
            ContextMenuServiceProxy.Make<HarnessHub.Contracts.Events.IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(dir));
        model.Settings.IsMaterialEnabled = false;
        model.Settings.IsReducedMotion = true;
        model.Settings.ShowFriendActivity = false;
        model.IsRightPanelPreferred = true;

        var window = new HarnessHub.Client.Views.MainWindow(model)
        {
            ShowActivated = false,
            ShowInTaskbar = false,
            Width = 1280,
            Height = 760
        };
        try
        {
            window.Show();
            Pause(150);
            Drain();
            // Attach synthetic groups after MainWindow.Loaded's InitializeAsync finishes so GetProjectsAsync([]) does not clear them.
            model.Groups.Add(groupA);
            model.Groups.Add(groupB);
            model.SelectedGroup = groupA;
            Pause(100);
            Drain();
            var chat = (ChatView)window.FindName("ChatView");
            var overview = (OverviewPanel)window.FindName("OverviewPane");
            var filesScroll = (ScrollViewer)overview.FindName("OverviewScroll");
            var combinedTile = (FloatingTile)overview.FindName("WorkspaceFilesTile");
            var activityBar = (FrameworkElement)chat.FindName("ActivityBar");

            Assert(!activityBar.IsVisible, "global friend activity pills should be hidden");
            Assert(overview.IsVisible && combinedTile.IsVisible && !filesScroll.IsVisible && combinedTile.ActualHeight is >= 40 and < 64,
                $"zero-file overlay did not collapse files area to folder row (overview={overview.IsVisible}, tile={combinedTile.IsVisible}, files={filesScroll.IsVisible}, height={combinedTile.ActualHeight:0})");
            Assert(groupA.Work.IsWatched,
                "visible floating tiles overlay did not keep group.Work watched when pills are off and file count is 0");

            // New changed files arrive -> combined tile expands automatically.
            var arrived = new[] { File("src/new/Arrived.cs", "added", 18, 0, 1) };
            groupA.Work.Apply(List(View(friendA, "s1", 1, true, arrived, [], [])), Owners(friendA));
            Pause(100);
            Drain();
            Assert(filesScroll.IsVisible && combinedTile.ActualHeight > 120,
                $"combined tile did not expand when changed files arrived with pills off (files={filesScroll.IsVisible}, height={combinedTile.ActualHeight:0})");

            // Switching conversation releases groupA and watches groupB (even though groupB has 0 files).
            model.SelectedGroup = groupB;
            Pause(100);
            Drain();
            Assert(!groupA.Work.IsWatched && groupB.Work.IsWatched,
                $"switching conversation did not release old group or watch new group (A={groupA.Work.IsWatched}, B={groupB.Work.IsWatched})");

            // Each tile closes independently. The global toggle follows any visible tile, not the last command.
            var membersTile = (FloatingTile)overview.FindName("FriendsTile");
            var membersList = (ActivityOverflowView)overview.FindName("FriendsList");
            var closeWorkspace = (Button)overview.FindName("HideWorkspaceTileButton");
            var closeMembers = (Button)membersList.FindName("OverflowClose");
            var global = (System.Windows.Controls.Primitives.ToggleButton)chat.FindName("PanelToggleButton");
            void ClickTile(Button button) { button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); Drain(); }
            void ClickGlobal() { global.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); Drain(); }
            Assert(Equals(global.ToolTip, "隐藏全部磁贴") && global.IsChecked == true, "visible tiles should show hide-all action");
            ClickTile(closeWorkspace);
            Assert(!combinedTile.IsVisible && membersTile.IsVisible && model.IsTilesVisible && groupB.Work.IsWatched
                && Equals(global.ToolTip, "隐藏全部磁贴"), "closing workspace hid members or changed the next global action");
            ClickGlobal();
            Assert(!overview.IsVisible && !model.IsTilesVisible && global.IsChecked == false && Equals(global.ToolTip, "显示全部磁贴"),
                "partial visibility did not hide all on the global click");
            ClickGlobal();
            Assert(combinedTile.IsVisible && membersTile.IsVisible, "show-all did not restore both tiles");
            ClickTile(closeMembers);
            Assert(combinedTile.IsVisible && !membersTile.IsVisible && model.IsTilesVisible && Equals(global.ToolTip, "隐藏全部磁贴"),
                "closing members hid workspace or changed the next global action");
            model.ShowMembersTile(); Drain();
            Assert(combinedTile.IsVisible && membersTile.IsVisible, "member reveal did not restore the independently hidden tile");
            ClickTile(closeMembers);
            ClickTile(closeWorkspace);
            Assert(!overview.IsVisible && !groupB.Work.IsWatched && Equals(global.ToolTip, "显示全部磁贴"),
                "individually closing both tiles did not switch the global action to show-all");
            ClickGlobal();
            Assert(combinedTile.IsVisible && membersTile.IsVisible, "global action after two individual closes did not show all");
            Console.WriteLine("PASS: individual workspace/member tile close, partial hide-all, all-hidden show-all, and member reveal");

            // Hiding floating tiles releases the watch; showing them again re-subscribes.
            model.ToggleTiles();
            Pause(80);
            Drain();
            Assert(!overview.IsVisible && !groupB.Work.IsWatched,
                $"hiding floating tiles did not release group.Work watch (visible={overview.IsVisible}, watched={groupB.Work.IsWatched})");

            model.ToggleTiles();
            Pause(80);
            Drain();
            Assert(overview.IsVisible && groupB.Work.IsWatched,
                $"showing floating tiles again did not re-subscribe group.Work watch (visible={overview.IsVisible}, watched={groupB.Work.IsWatched})");

            // C15: use the real MainWindow host + its existing OverviewPanel, not a second list/window.
            model.Settings.ShowFriendActivity = true;
            window.Width = Math.Max(window.MinWidth, 950);
            Drain();
            Pause(150);
            var overflow = (Button)chat.FindName("ActivityOverflow");
            Assert(overflow.IsVisible && chat.ActivityLayout is { HasOverflow: true }, "narrow real MainWindow has no +N");
            ClickTile(closeMembers);
            Assert(!membersTile.IsVisible && combinedTile.IsVisible, "could not hide the existing member tile independently");
            void AssertNoMemberWindow() => Assert(!Application.Current.Windows.OfType<ActivityOverflowWindow>().Any(w => w.IsVisible),
                "+N opened a separate member window");
            void AssertPillHit(Button button, Window host)
            {
                var point = button.TranslatePoint(new Point(button.ActualWidth / 2, button.ActualHeight / 2), host);
                var hit = host.InputHitTest(point) as DependencyObject;
                while (hit is not null && !ReferenceEquals(hit, button))
                    hit = hit is System.Windows.Media.Visual || hit is System.Windows.Media.Media3D.Visual3D
                        ? VisualTreeHelper.GetParent(hit) : LogicalTreeHelper.GetParent(hit);
                Assert(ReferenceEquals(hit, button), "the member tile obscures the +N toggle");
            }
            AssertPillHit(overflow, window);
            ClickTile(overflow);
            Assert(membersTile.IsVisible && combinedTile.IsVisible && model.IsMembersTileVisible
                && ReferenceEquals(overview.FindName("FriendsList"), membersList) && membersList.MemberRows?.Cast<object>().Count() == groupB.Members.Count,
                "+N did not show the same complete member tile independently of workspace");
            AssertNoMemberWindow();
            Save(window, screenshots, "c15-member-tile-shown.png");
            AssertPillHit(overflow, window);
            ClickTile(overflow);
            Assert(!membersTile.IsVisible && combinedTile.IsVisible && !model.IsMembersTileVisible, "+N did not hide only the member tile");
            AssertNoMemberWindow();
            Save(window, screenshots, "c15-member-tile-hidden.png");
            ClickTile(closeWorkspace);
            Assert(!overview.IsVisible, "both closed tiles left the overview visible");
            ClickTile(overflow);
            Assert(membersTile.IsVisible && !combinedTile.IsVisible && model.IsMembersTileVisible, "+N did not open only the member tile from all-hidden");
            AssertNoMemberWindow();
            ClickTile(overflow);
            Assert(!overview.IsVisible, "+N did not return to all-hidden");

            var popContext = new ChatWindowViewModel(model, groupB);
            var pop = new ChatWindow(popContext) { ShowActivated = false, ShowInTaskbar = false, Width = 760, Height = 640 };
            pop.Show();
            try
            {
                Drain();
                Pause(150);
                var popChat = (ChatView)pop.FindName("Chat");
                var popPane = (OverviewPanel)pop.FindName("OverviewPane");
                var popMembers = (FloatingTile)popPane.FindName("FriendsTile");
                var popWorkspace = (FloatingTile)popPane.FindName("WorkspaceFilesTile");
                var popOverflow = (Button)popChat.FindName("ActivityOverflow");
                Assert(popOverflow.IsVisible && !popPane.IsVisible, "narrow pop-out could not start with hidden tiles");
                AssertPillHit(popOverflow, pop);
                ClickTile(popOverflow);
                Assert(popMembers.IsVisible && !popWorkspace.IsVisible && !model.IsMembersTileVisible,
                    "pop-out +N changed main host or opened workspace tile");
                AssertPillHit(popOverflow, pop);
                AssertNoMemberWindow();
                Save(pop, screenshots, "c15-popout-member-tile-shown.png");
                var popList = (ActivityOverflowView)popPane.FindName("FriendsList");
                var popScroll = (ScrollViewer)popList.FindName("OverflowScroll");
                Assert(popList.MemberRows?.Cast<object>().Count() == groupB.Members.Count && popScroll.ScrollableHeight > 0,
                    "narrow pop-out did not retain all members in its own scrollable tile");
                popScroll.ScrollToEnd();
                Drain();
                Assert(popScroll.VerticalOffset >= popScroll.ScrollableHeight - 1, "last members are unreachable in the narrow tile");
                Save(pop, screenshots, "c15-popout-member-tile-last.png");
                AssertPillHit(popOverflow, pop);
                ClickTile(popOverflow);
                Assert(!popPane.IsVisible && !popContext.IsMembersTileVisible, "pop-out +N did not hide the tile");
                Save(pop, screenshots, "c15-popout-member-tile-hidden.png");
            }
            finally { pop.Close(); popContext.Detach(); Drain(); }
            model.Settings.ShowFriendActivity = false;
            Drain();
            Console.WriteLine("PASS: real main and pop-out +N toggles the exact existing member tile in both directions at narrow width, including all-hidden, hit-test reachable, no second window");

            // Unloading / closing window releases the watch cleanly.
            window.Close();
            Drain();
            Assert(!groupA.Work.IsWatched && !groupB.Work.IsWatched,
                $"closing window leaked group.Work watch (A={groupA.Work.IsWatched}, B={groupB.Work.IsWatched})");
        }
        finally
        {
            if (window.IsVisible) window.Close();
            model.Shutdown();
            try { if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static void CheckTileDragBoundaryThroughComposerToBottom(string? screenshots)
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "HarnessHub-tiles-boundary-" + Guid.NewGuid().ToString("N"));
        var friends = Enumerable.Range(1, 5)
            .Select(index => Friend($"成员{index:00}", Colors.CadetBlue, Colors.SteelBlue))
            .ToArray();
        var group = Group("合成磁贴底边群", friends);
        var files = new[]
        {
            File("client/Views/Overview/OverviewPanel.xaml.cs", "modified", 14, 4, 1),
            File("client/Views/Chat/ChatView.xaml.cs", "modified", 8, 6, 2)
        };

        var model = new MainWindowViewModel(
            new TileWatchAppInfo(),
            ContextMenuServiceProxy.Make<HarnessHub.Contracts.IQueryService>((method, _) => method.Name switch
            {
                nameof(HarnessHub.Contracts.IQueryService.GetProjectsAsync) => Task.FromResult(new HarnessHub.Contracts.Queries.ProjectsResult { Projects = [] }),
                _ => throw new NotSupportedException(method.Name)
            }),
            ContextMenuServiceProxy.Make<HarnessHub.Contracts.ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<HarnessHub.Contracts.IAdminService>((method, _) => method.Name switch
            {
                nameof(HarnessHub.Contracts.IAdminService.GetTeamsAsync) => Task.FromResult(new HarnessHub.Contracts.Admin.TeamsResult { Teams = [] }),
                _ => throw new NotSupportedException(method.Name)
            }),
            ContextMenuServiceProxy.Make<HarnessHub.Contracts.Events.IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(dir));
        model.Settings.IsMaterialEnabled = false;
        model.Settings.IsReducedMotion = true;
        model.Settings.ShowFriendActivity = true;
        model.IsRightPanelPreferred = true;

        var window = new HarnessHub.Client.Views.MainWindow(model)
        {
            ShowActivated = false,
            ShowInTaskbar = false,
            Width = 950,
            Height = 760
        };
        try
        {
            window.Show();
            Pause(150);
            Drain();
            model.Groups.Add(group);
            model.SelectedGroup = group;
            Pause(150);
            Drain();
            group.Work.Apply(List(View(friends[0], "s1", 1, true, files, [], [])), Owners(friends));
            Pause(120);
            Drain();

            void AssertControlHit(FrameworkElement target, Window host, string message)
            {
                var point = target.TranslatePoint(new Point(target.ActualWidth / 2, target.ActualHeight / 2), host);
                var hit = host.InputHitTest(point) as DependencyObject;
                while (hit is not null && !ReferenceEquals(hit, target))
                {
                    hit = hit is Visual || hit is System.Windows.Media.Media3D.Visual3D
                        ? VisualTreeHelper.GetParent(hit)
                        : LogicalTreeHelper.GetParent(hit);
                }

                Assert(ReferenceEquals(hit, target), message);
            }

            void ClickControl(Button button)
            {
                button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Drain();
            }

            void AssertTileToolbarHits(OverviewPanel pane, Window host, string label)
            {
                var list = (ActivityOverflowView)pane.FindName("FriendsList");
                var invite = (Button)list.FindName("InviteButton");
                var close = (Button)list.FindName("OverflowClose");
                var backgroundBtn = (Button)list.FindName("BackgroundTasksOpenButton");
                AssertControlHit(invite, host, $"{label}: InviteButton (+) was obscured");
                AssertControlHit(close, host, $"{label}: OverflowClose (×) was obscured");
                AssertControlHit(backgroundBtn, host, $"{label}: BackgroundTasks button was obscured");
            }

            void AssertDragBottomMatches(
                Window host,
                ChatView chatView,
                OverviewPanel pane,
                string label,
                string screenshotPrefix)
            {
                var tiles = (OverviewTileLayout)pane.FindName("Tiles");
                var workspaceTile = (FloatingTile)pane.FindName("WorkspaceFilesTile");
                var filesScroll = (ScrollViewer)pane.FindName("OverviewScroll");
                var membersTile = (FloatingTile)pane.FindName("FriendsTile");
                var membersList = (ActivityOverflowView)pane.FindName("FriendsList");
                var overflow = (Button)chatView.FindName("ActivityOverflow");
                var inputField = (FrameworkElement)chatView.FindName("InputField");
                var folderHeader = (FrameworkElement)pane.FindName("FolderRow");
                var membersHeader = (FrameworkElement)membersList.FindName("OverflowHeader");
                var closeMembers = (Button)membersList.FindName("OverflowClose");
                var globalToggle = (FrameworkElement)chatView.FindName("PanelToggleButton");
                var chatWidthBefore = chatView.ActualWidth;

                Assert(filesScroll.IsVisible, $"{label}: WorkspaceFilesTile did not render changed files");
                Assert(overflow.IsVisible && chatView.ActivityLayout is { HasOverflow: true },
                    $"{label}: +N must be visible for drag boundary check");
                Assert(Math.Abs(pane.Margin.Bottom) < 0.5,
                    $"{label}: OverviewPane.Margin.Bottom truncated canvas ({pane.Margin.Bottom:0.0})");
                Assert(pane.Clip is null, $"{label}: OverviewPane must not clip the overlay");
                AssertControlHit(overflow, host, $"{label}: default tile placement did not avoid +N");
                AssertTileToolbarHits(pane, host, label);

                var chatBounds = new Rect(
                    chatView.TranslatePoint(new Point(0, 0), host),
                    chatView.TranslatePoint(new Point(chatView.ActualWidth, chatView.ActualHeight), host));
                var inputBounds = new Rect(
                    inputField.TranslatePoint(new Point(0, 0), host),
                    inputField.TranslatePoint(new Point(inputField.ActualWidth, inputField.ActualHeight), host));

                double DragTileTo(FloatingTile tile, FrameworkElement handle, OverviewTileRole role, double dx, double dy, bool requireInputOverlap, string shotName)
                {
                    var down = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    {
                        RoutedEvent = Mouse.PreviewMouseDownEvent,
                        Source = handle
                    };
                    handle.RaiseEvent(down);
                    Assert(tile.HasPendingDrag, $"{label}: {role} did not arm drag from header");
                    var startPos = Mouse.GetPosition(tiles);
                    Assert(tile.TryStepDrag(new Point(startPos.X + dx, startPos.Y + dy), requireCapture: false),
                        $"{label}: {role} drag step failed");
                    Drain();

                    var tileRect = new Rect(
                        tile.TranslatePoint(new Point(0, 0), host),
                        tile.TranslatePoint(new Point(tile.ActualWidth, tile.ActualHeight), host));
                    if (requireInputOverlap)
                    {
                        Assert(tileRect.IntersectsWith(inputBounds),
                            $"{label}: {role} did not cover composer InputField ({tileRect} vs {inputBounds})");
                    }
                    Assert(pane.Clip is null, $"{label}: {role} drag triggered an unexpected OverviewPane.Clip");

                    if (!string.IsNullOrEmpty(shotName)) Save(host, screenshots, shotName);

                    var up = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    {
                        RoutedEvent = Mouse.PreviewMouseUpEvent,
                        Source = handle
                    };
                    handle.RaiseEvent(up);
                    Drain();
                    pane.TileLayoutStore?.WaitForPendingSavesAsync().GetAwaiter().GetResult();
                    return tileRect.Bottom;
                }

                // Move WorkspaceFilesTile to bottom first (reset afterwards so FriendsTile starts cleanly).
                var workspaceBottom = DragTileTo(workspaceTile, folderHeader, OverviewTileRole.WorkspaceFiles, -40, 10000,
                    requireInputOverlap: true, $"{screenshotPrefix}-workspace-tile-drag-bottom.png");
                tiles.ResetTileAsync(OverviewTileRole.WorkspaceFiles).GetAwaiter().GetResult();
                pane.TileLayoutStore?.WaitForPendingSavesAsync().GetAwaiter().GetResult();
                Drain();

                // Now drag FriendsTile via its real OverflowHeader handle through InputField to window bottom.
                var membersBottom = DragTileTo(membersTile, membersHeader, OverviewTileRole.Friends, -40, 10000,
                    requireInputOverlap: true, $"{screenshotPrefix}-member-tile-drag-bottom.png");
                // Also verify dragging to left-bottom stays at the bottom edge with no clip.
                var membersLeftBottom = DragTileTo(membersTile, membersHeader, OverviewTileRole.Friends, -10000, 10000,
                    requireInputOverlap: true, string.Empty);

                var expectedBottom = chatBounds.Bottom - tiles.ClampMargin;
                Assert(Math.Abs(membersBottom - expectedBottom) <= 1.5
                        && Math.Abs(membersLeftBottom - expectedBottom) <= 1.5
                        && Math.Abs(workspaceBottom - expectedBottom) <= 1.5
                        && Math.Abs(membersBottom - workspaceBottom) <= 1.5,
                    $"{label}: bottom drag boundaries mismatch (chatBottom={chatBounds.Bottom:0.0}, expected={expectedBottom:0.0}, member={membersBottom:0.0}, memberLeft={membersLeftBottom:0.0}, workspace={workspaceBottom:0.0})");
                Assert(Math.Abs(chatView.ActualWidth - chatWidthBefore) < 0.5 && chatView.BodyInsetRight == 0,
                    $"{label}: dragging tiles altered chat width");

                // Saved placement persists on disk without changing chat width or snapping back to avoid +N.
                var saved = tiles.GetSavedPlacement(OverviewTileRole.Friends);
                Assert(saved is { Y: > 0 } && tiles.HasCustomPlacement(OverviewTileRole.Friends),
                    $"{label}: member tile drag position was not saved");

                // Explicitly drag FriendsTile directly over +N: acts like a normal floating card (no cutout, no snap-away,
                // member card's own controls + close + global toggle stay hit-testable).
                var overflowCenterInTiles = overflow.TranslatePoint(new Point(overflow.ActualWidth / 2, overflow.ActualHeight / 2), tiles);
                var currentMembersRect = tiles.GetTileRect(OverviewTileRole.Friends);
                var coverDx = (overflowCenterInTiles.X - currentMembersRect.Width / 2) - currentMembersRect.X;
                var coverDy = (overflowCenterInTiles.Y - currentMembersRect.Height / 2) - currentMembersRect.Y;
                DragTileTo(membersTile, membersHeader, OverviewTileRole.Friends, coverDx, coverDy,
                    requireInputOverlap: false, string.Empty);
                var coveredRect = tiles.GetTileRect(OverviewTileRole.Friends);
                Assert(coveredRect.Contains(overflowCenterInTiles), $"{label}: FriendsTile did not move onto +N");
                tiles.InvalidateMeasure();
                host.UpdateLayout();
                Drain();
                Assert(tiles.GetTileRect(OverviewTileRole.Friends) == coveredRect,
                    $"{label}: layout overrode user's saved tile placement over +N");
                Assert(pane.Clip is null, $"{label}: covering +N created a clip hole");
                AssertTileToolbarHits(pane, host, $"{label}-over-plus-n");
                AssertControlHit(globalToggle, host, $"{label}: global panel toggle was obscured");
                ClickControl(closeMembers);
                Assert(!membersTile.IsVisible, $"{label}: member card close button did not hide the card");
                AssertControlHit(overflow, host, $"{label}: +N did not recover after closing the covering member card");
                ClickControl(overflow);
                Assert(membersTile.IsVisible && tiles.GetTileRect(OverviewTileRole.Friends) == coveredRect,
                    $"{label}: +N reopen did not preserve user's saved placement");

                // Resetting returns FriendsTile to default placement cleanly avoiding +N again.
                tiles.ResetAllTilesAsync().GetAwaiter().GetResult();
                pane.TileLayoutStore?.WaitForPendingSavesAsync().GetAwaiter().GetResult();
                Drain();
                Assert(pane.Clip is null, $"{label}: OverviewPane.Clip non-null after reset");
                AssertControlHit(overflow, host, $"{label}: +N not hit-testable after tile reset");
            }

            var mainChat = (ChatView)window.FindName("ChatView");
            var mainPane = (OverviewPanel)window.FindName("OverviewPane");
            var mainTiles = (OverviewTileLayout)mainPane.FindName("Tiles");
            var mainOverflow = (Button)mainChat.FindName("ActivityOverflow");
            var mainMembers = (FloatingTile)mainPane.FindName("FriendsTile");
            var mainWorkspace = (FloatingTile)mainPane.FindName("WorkspaceFilesTile");

            AssertDragBottomMatches(window, mainChat, mainPane, "main-950x760", "c15-fix-main");

            // Main narrow window (560x640): default placement avoids +N cleanly without clipping InviteButton (+) or header.
            window.Width = window.MinWidth;
            window.Height = 640;
            Drain();
            Pause(100);
            Assert(mainPane.Clip is null, "narrow MainWindow OverviewPane.Clip must be null");
            AssertControlHit(mainOverflow, window, "narrow MainWindow +N was obscured in default layout");
            AssertTileToolbarHits(mainPane, window, "main-narrow-560x640");
            Save(window, screenshots, "c15-fix-main-narrow-shown.png");
            ClickControl(mainOverflow);
            Assert(!mainMembers.IsVisible && mainWorkspace.IsVisible && !model.IsMembersTileVisible,
                "narrow MainWindow +N did not hide only the member tile");
            AssertControlHit(mainOverflow, window, "narrow MainWindow +N was obscured after hiding member tile");
            ClickControl(mainOverflow);
            Assert(mainMembers.IsVisible && mainWorkspace.IsVisible && model.IsMembersTileVisible,
                "narrow MainWindow +N did not show the member tile again");
            Assert(!Application.Current.Windows.OfType<ActivityOverflowWindow>().Any(w => w.IsVisible),
                "narrow MainWindow +N opened a separate member window");

            window.Width = 950;
            window.Height = 760;
            Drain();
            mainTiles.ResetAllTilesAsync().GetAwaiter().GetResult();
            model.TileLayoutStore.WaitForPendingSavesAsync().GetAwaiter().GetResult();
            Drain();

            // Pop-out ChatWindow: 760x640 and minimum narrow width (480x560).
            var popContext = new ChatWindowViewModel(model, group);
            var pop = new ChatWindow(popContext) { ShowActivated = false, ShowInTaskbar = false, Width = 760, Height = 640 };
            pop.Show();
            try
            {
                Drain();
                Pause(150);
                var popChat = (ChatView)pop.FindName("Chat");
                var popPane = (OverviewPanel)pop.FindName("OverviewPane");
                var popOverflow = (Button)popChat.FindName("ActivityOverflow");
                var popMembers = (FloatingTile)popPane.FindName("FriendsTile");
                var popWorkspace = (FloatingTile)popPane.FindName("WorkspaceFilesTile");

                AssertDragBottomMatches(pop, popChat, popPane, "popout-760x640", "c15-fix-popout");

                // Narrow pop-out (480x560): verify default placement avoids +N cleanly without clipping InviteButton (+).
                pop.Width = pop.MinWidth;
                pop.Height = pop.MinHeight;
                Drain();
                Pause(100);
                Assert(Math.Abs(popPane.Margin.Bottom) < 0.5, "narrow popout OverviewPane.Margin.Bottom is non-zero");
                Assert(popPane.Clip is null, "narrow popout OverviewPane.Clip must be null");
                AssertControlHit(popOverflow, pop, "narrow popout +N was obscured in default layout");
                AssertTileToolbarHits(popPane, pop, "popout-narrow-480x560");
                Save(pop, screenshots, "c15-fix-popout-narrow-shown.png");
                ClickControl(popOverflow);
                Assert(!popMembers.IsVisible && popWorkspace.IsVisible && !popContext.IsMembersTileVisible,
                    "narrow popout +N did not hide only the member tile");
                AssertControlHit(popOverflow, pop, "narrow popout +N was obscured after hiding member tile");
                ClickControl(popOverflow);
                Assert(popMembers.IsVisible && popWorkspace.IsVisible && popContext.IsMembersTileVisible,
                    "narrow popout +N did not show the member tile again");
                Assert(!Application.Current.Windows.OfType<ActivityOverflowWindow>().Any(w => w.IsVisible),
                    "narrow popout +N opened a separate member window");
            }
            finally
            {
                pop.Close();
                popContext.Detach();
                Drain();
            }

            Console.WriteLine("PASS: full-canvas drag boundary matches between member and workspace tiles over composer to bottom edge in real MainWindow and ChatWindow, with local +N toggle and narrow windows");
        }
        finally
        {
            if (window.IsVisible) window.Close();
            model.Shutdown();
            try { if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private sealed class TileWatchAppInfo : HarnessHub.Contracts.IApplicationInfoQuery
    {
        public HarnessHub.Contracts.ApplicationInfo GetApplicationInfo() => new("Synthetic", "1.0");
    }
}
