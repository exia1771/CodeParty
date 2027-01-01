using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Client.Appearance;

/// <summary>
/// 2026-11-04 composer attachments and resizable windows: inline thumbnails / file link chips in the real
/// ChatView composer (paste rule, mixed drop through the whole conversation, keyboard removal, UIA names,
/// limits, IME-safe Enter, the unchanged messages.send attachment mapping) and the main window's responsive
/// layout (minimum size without clipping, rail / right-panel collapse thresholds, the removed header toggle and existing
/// persisted choice). Synthetic files under %TEMP% only; never the user's data or clipboard.
/// </summary>
internal static class WindowComposerChecks
{
    public static void Run(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var folder = Path.Combine(Path.GetTempPath(), "HarnessHub-window-composer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        ComposerAttachmentReader.StagingDirectory = Path.Combine(folder, "staged");
        try
        {
            CheckPlan();
            CheckPanoramaThumbnail(folder, screenshots);
            CheckMessageImageBudget(folder);
            CheckComposer(folder, screenshots);
            CheckComposerAttachmentStrip(folder, screenshots);
            CheckDirectSendScroll(folder);
            CheckBubbleWidth(screenshots);
            CheckReplyReference(screenshots);
            CheckEmojiLayoutStress(screenshots);
            CheckEmoji(screenshots);
            CheckUserCallName(screenshots);
            CheckWindow(folder, screenshots);
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        Console.WriteLine("PASS: composer attachments, message focus styles, window work area and horizontal resize, responsive and persisted panel layout (synthetic data)");
    }

    private static void CheckMessageImageBudget(string folder)
    {
        // A 1×50000 panorama must be bounded in height, not only width.
        var tallPath = Path.Combine(folder, "tall.png");
        using (var stream = File.Create(tallPath))
        {
            var pixels = new byte[1 * 50_000 * 4];
            var source = BitmapSource.Create(1, 50_000, 96, 96, PixelFormats.Bgra32, null, pixels, 4);
            new PngBitmapEncoder { Frames = { BitmapFrame.Create(source) } }.Save(stream);
        }

        var files = new AttachmentFiles(folder);
        var tall = new MessageAttachmentViewModel("image", "tall.png", "image/png", 4, 1, 50_000, tallPath, files);
        _ = tall.Thumbnail;
        WaitFor(() => tall.HasThumbnail);
        Assert(tall.Thumbnail is BitmapSource tallPixels && tallPixels.PixelHeight <= 1_600 && tallPixels.PixelWidth == 1,
            $"a 1×50000 image was not height-bounded ({((BitmapSource?)tall.Thumbnail)?.PixelWidth}×{((BitmapSource?)tall.Thumbnail)?.PixelHeight})");

        // Two 2×2 images at a 16-byte budget: the cache must evict down to one, not stay at 2.
        var cache = new AttachmentFiles(folder, 16);
        for (var index = 0; index < 2; index++)
        {
            var path = Path.Combine(folder, $"cache-{index}.png");
            using var stream = File.Create(path);
            var pixels = new byte[2 * 2 * 4];
            var source = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, pixels, 8);
            new PngBitmapEncoder { Frames = { BitmapFrame.Create(source) } }.Save(stream);
        }

        _ = cache.LoadImageAsync(Path.Combine(folder, "cache-0.png"), 760, 800).GetAwaiter().GetResult();
        _ = cache.LoadImageAsync(Path.Combine(folder, "cache-1.png"), 760, 800).GetAwaiter().GetResult();
        WaitFor(() => cache.CachedImageCount == 1 && cache.CachedImageBytes <= 16);
        Assert(cache.CachedImageCount == 1 && cache.CachedImageBytes <= 16,
            $"image cache kept {cache.CachedImageCount} entries / {cache.CachedImageBytes} bytes over a 16-byte budget");
    }

    /// <summary>
    /// 2026-11-08: a 1419×68 screenshot used to decode to 160×8 and stretch ~8× inside the 62×62 chip. The decode now covers
    /// the chip at the window DPI (capped at the source's own pixels), and the sent bubble still re-decodes at its own size.
    /// </summary>
    private static void CheckPanoramaThumbnail(string folder, string? screenshots)
    {
        var path = Path.Combine(folder, "panorama.png");
        File.WriteAllBytes(path, Panorama(1419, 68));
        var payload = ComposerAttachmentReader.ReadFileAsync(path, 2.0).GetAwaiter().GetResult();
        var panorama = payload.Thumbnail as BitmapSource;
        Assert(payload.IsImage && payload.Width == 1419 && payload.Height == 68 && panorama is not null,
            "the panorama was not read as an image");
        Assert(panorama!.PixelWidth >= 1000 && panorama.PixelHeight >= 40,
            $"the panorama thumbnail shrank its short edge again ({panorama.PixelWidth}×{panorama.PixelHeight})");
        Assert(payload.ByteSize == new FileInfo(path).Length, "the send bytes were re-encoded or resized");

        // Per-request DPI, not a shared static: 100% and 200% windows (or two screens) decode independently and neither
        // carries over to the next request.
        var atOne = ComposerAttachmentReader.ReadFileAsync(path, 1.0).GetAwaiter().GetResult().Thumbnail as BitmapSource;
        var atTwoAgain = ComposerAttachmentReader.ReadFileAsync(path, 2.0).GetAwaiter().GetResult().Thumbnail as BitmapSource;
        var atOneAgain = ComposerAttachmentReader.ReadFileAsync(path, 1.0).GetAwaiter().GetResult().Thumbnail as BitmapSource;
        Assert(atOne is { PixelWidth: >= 1000 and < 1419 } && atTwoAgain is { PixelWidth: 1419 } && atOneAgain is { PixelWidth: >= 1000 and < 1419 }
            && atOne.PixelWidth == atOneAgain.PixelWidth,
            $"thumbnail DPI leaked between requests ({atOne?.PixelWidth}, {atTwoAgain?.PixelWidth}, {atOneAgain?.PixelWidth})");

        // 2026-11-08 review: a conversation's composer is shared by every window showing it, so a chip decoded for a 100%
        // window would be stretched by a 200% window. Chips are therefore decoded once at the highest supported DPI.
        var sharedGroup = new GroupViewModel("合成共享附件群", "群聊", [Colors.CadetBlue, Colors.SteelBlue], [], new CapturingChannel());
        var lowChat = new ChatView { DataContext = new ChatFixture(sharedGroup) };
        var highChat = new ChatView { DataContext = new ChatFixture(sharedGroup) };
        var lowWindow = new Window { Content = lowChat, Width = 420, Height = 480, ShowActivated = false, ShowInTaskbar = false, Title = "HarnessHub synthetic low DPI composer" };
        var highWindow = new Window { Content = highChat, Width = 900, Height = 560, ShowActivated = false, ShowInTaskbar = false, Title = "HarnessHub synthetic high DPI composer" };
        lowWindow.Show();
        highWindow.Show();
        try
        {
            Drain();
            sharedGroup.Composer.AddFiles([path]);
            WaitFor(() => sharedGroup.Composer.Items.Count == 1 && sharedGroup.Composer.Items[0].IsReady);
            var shared = sharedGroup.Composer.Items[0].Thumbnail as BitmapSource;
            Assert(shared is { PixelWidth: 1419 } && shared.PixelHeight == 68,
                $"the shared composer chip was not decoded at full chip DPI ({shared?.PixelWidth}×{shared?.PixelHeight})");
            Assert(ReferenceEquals(sharedGroup.Composer, ((ChatFixture)lowChat.DataContext).SelectedGroup.Composer)
                && ReferenceEquals(sharedGroup.Composer, ((ChatFixture)highChat.DataContext).SelectedGroup.Composer),
                "two windows on one conversation did not share the composer");
            var lowCards = (ItemsControl)lowChat.FindName("ComposerAttachments");
            var highCards = (ItemsControl)highChat.FindName("ComposerAttachments");
            Drain();
            var lowImage = Descendants<Image>(lowCards).SingleOrDefault(image => image.Name != "ImageGlyph" && image.Source is not null);
            var highImage = Descendants<Image>(highCards).SingleOrDefault(image => image.Name != "ImageGlyph" && image.Source is not null);
            Assert(lowImage is not null && highImage is not null && ReferenceEquals(lowImage.Source, highImage.Source),
                "the two windows did not render the same shared chip thumbnail");
            // A 320×200 picture at the 62 DIP chip needs 124 physical pixels on its short edge at 200%.
            sharedGroup.Composer.Remove(sharedGroup.Composer.Items[0]);
            var regularPath = Path.Combine(folder, "shared-normal.png");
            var sharedNormalBitmap = Bitmap(Colors.SeaGreen);
            using (var stream = new MemoryStream())
            {
                new PngBitmapEncoder { Frames = { BitmapFrame.Create(sharedNormalBitmap) } }.Save(stream);
                File.WriteAllBytes(regularPath, stream.ToArray());
            }

            sharedGroup.Composer.AddFiles([regularPath]);
            WaitFor(() => sharedGroup.Composer.Items.Count == 1 && sharedGroup.Composer.Items[0].IsReady);
            var sharedNormal = sharedGroup.Composer.Items[0].Thumbnail as BitmapSource;
            Assert(sharedNormal is { PixelHeight: 124 } or { PixelWidth: 124 },
                $"a low-DPI add did not cover the highest supported chip size ({sharedNormal?.PixelWidth}×{sharedNormal?.PixelHeight})");
            Save(lowWindow, screenshots, "composer-shared-chip-low.png");
            Save(highWindow, screenshots, "composer-shared-chip-high.png");
        }
        finally
        {
            lowWindow.Close();
            highWindow.Close();
            Drain();
        }

        var normal = Bitmap(Colors.SeaGreen);
        using (var stream = new MemoryStream())
        {
            new PngBitmapEncoder { Frames = { BitmapFrame.Create(normal) } }.Save(stream);
            File.WriteAllBytes(Path.Combine(folder, "normal.png"), stream.ToArray());
        }

        var regular = ComposerAttachmentReader.ReadFileAsync(Path.Combine(folder, "normal.png"), 1.0).GetAwaiter().GetResult();
        Assert(regular.Thumbnail is BitmapSource regularPixels && regularPixels.PixelWidth <= 124 && regularPixels.PixelHeight <= 124,
            $"a normal picture decoded far past the chip at 100% DPI ({((BitmapSource)regular.Thumbnail!).PixelWidth}×{((BitmapSource)regular.Thumbnail!).PixelHeight})");

        var bubble = new MessageAttachmentViewModel("image", "panorama.png", "image/png", payload.ByteSize,
            payload.Width, payload.Height, path, null) { Preview = payload.Thumbnail };
        _ = bubble.Thumbnail;
        WaitFor(() => bubble.HasThumbnail && bubble.Thumbnail is BitmapSource { PixelWidth: 1419 });
        Assert(bubble.Thumbnail is BitmapSource { PixelWidth: 1419, PixelHeight: 68 } bubblePixels
            && bubble.DisplayWidth == MessageAttachmentViewModel.DisplayWidthBudget
            && bubble.DisplayHeight is >= 35 and <= 37,
            "the sent bubble kept the chip preview instead of the source-pixel image at its display size");
        var small = new MessageAttachmentViewModel("image", "small.png", "image/png", 100, 100, 50, null, null);
        Assert(small.DisplayWidth == 100 && small.DisplayHeight == 50, "a small image was upscaled");
        var huge = new MessageAttachmentViewModel("image", "huge.png", "image/png", 100, 20_000, 1_000, null, null);
        Assert(huge.DisplayWidth == MessageAttachmentViewModel.DisplayWidthBudget && huge.DisplayHeight <= MessageAttachmentViewModel.DisplayHeightBudget,
            "an oversized image escaped the display budget");

        // Extreme panorama: the decoded area must stay inside the budget even when the short edge clamps to 1.
        var sizeMethod = typeof(ComposerAttachmentReader).GetMethod("ThumbnailSize", BindingFlags.Static | BindingFlags.NonPublic)!;
        var extreme = ((int Width, int Height))sizeMethod.Invoke(null, [3_000_000, 1, 2.0])!;
        Assert((long)extreme.Width * extreme.Height <= 2_000_000,
            $"the extreme panorama broke the decoded-pixel budget ({extreme.Width}×{extreme.Height})");

        // The real chip, so the 62×62 cover crop can be checked by eye as well as by pixel count.
        var group = new GroupViewModel("合成附件群", "群聊", [Colors.CadetBlue, Colors.SteelBlue], [], new CapturingChannel());
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window
        {
            Content = chat, Width = 700, Height = 480, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic panorama chip"
        };
        window.Show();
        try
        {
            group.Composer.AddFiles([path]);
            WaitFor(() => group.Composer.Items.Count == 1 && group.Composer.Items[0].IsReady);
            Drain();
            Save(window, screenshots, "composer-panorama-chip.png");
        }
        finally { window.Close(); }
    }

    private static byte[] Panorama(int width, int height)
    {
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(new SolidColorBrush(Colors.MidnightBlue), null, new Rect(0, 0, width, height));
            for (var x = 0; x < width; x += 40)
            {
                drawing.DrawRectangle(new SolidColorBrush(Colors.Goldenrod), null, new Rect(x, 0, 18, height));
            }
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    // ---- Pure thresholds -------------------------------------------------------------------------------

    private static void CheckPlan()
    {
        var wide = ShellLayout.Plan(2560, railExpanded: true, 290, rightPreferred: true, 340);
        Assert(wide is { RailDocked: true, RightDocked: false, RightWidth: 0, IsCompact: false } && 2560 - wide.RailWidth >= ShellLayout.ChatMinWidth,
            "wide plan must dock details and float overview tiles without taking a docked right column");
        var narrowRail = ShellLayout.Plan(880, true, 290, true, 340);
        Assert(!narrowRail.RailDocked && narrowRail.RailOverlay && narrowRail.RailWidth == ShellLayout.RailCollapsedWidth,
            "an insufficient preferred-width budget must float the expanded list");
        var compact = ShellLayout.Plan(ShellLayout.RightPanelCompactWidth - 1, false, 290, true, 340);
        Assert(compact is { IsCompact: true, RightDocked: false, RightWidth: 0 }, "compact plan must keep RightDocked false");
        var hidden = ShellLayout.Plan(2560, false, 290, rightPreferred: false, 340);
        Assert(!hidden.RightDocked && hidden.RightWidth == 0 && !hidden.IsCompact, "hiding floating tiles keeps full chat width");
        foreach (var width in new[] { ShellLayout.WindowMinWidth, 700d, 879d, 880d, 896d, 897d, 900d, 987d, 988d, 1000d, 1040d, 1200d, 1600d })
        foreach (var rail in new[] { false, true })
        foreach (var right in new[] { false, true })
        {
            var plan = ShellLayout.Plan(width, rail, 420, right, 520);
            Assert(width - plan.RailWidth - plan.RightWidth >= ShellLayout.ChatMinWidth - 0.5, $"chat below minimum at {width} rail={rail} right={right}");
            Assert(width - plan.RailWidth - plan.RightWidth >= ShellLayout.ChatWidthBudget(width) - .5,
                $"optional panels consumed the activity band and gutter budget at {width}");
            Assert(!plan.RightDocked || plan.RightWidth >= 300, "a docked panel received less than its 300-DIP minimum");
        }
        Assert(ChatView.ColumnFor(679) == 631 && ChatView.ColumnFor(680) == 552
            && ChatView.ColumnFor(900) == 772 && ChatView.ColumnFor(1400) == ShellLayout.ChatColumnMaxWidth,
            "reading width did not make room for navigation at its visibility threshold");
        Assert(ChatView.ColumnFor(560) == 512 && ChatView.ColumnFor(432) == 384
            && ChatView.ColumnFor(400) == 352 && ChatView.ColumnFor(320) == 272,
            "narrow reading width did not preserve 24px gutters");
        Assert(ChatView.ColumnFor(1600, 2400) == ShellLayout.ChatColumnMaxWidth && ChatView.ColumnFor(2200, 2400) == ShellLayout.ChatColumnMaxWidth,
            $"wide reading width did not stay pinned at {ShellLayout.ChatColumnMaxWidth}px across sidebar toggles");
    }

    // ---- Single-line horizontal attachment preview & independent scrolling -------------------------------

    private static void CheckComposerAttachmentStrip(string folder, string? screenshots)
    {
        var channel = new CapturingChannel();
        var group = new GroupViewModel("合成单行附件群", "单行预览与双窗滚动", [Colors.CadetBlue, Colors.SteelBlue], [], channel);
        var pngBytes = Picture(Colors.RoyalBlue, Colors.Gold);

        var wideChat = new ChatView { DataContext = new ChatFixture(group) };
        var narrowChat = new ChatView { DataContext = new ChatFixture(group) };
        var wideWindow = new Window { Content = wideChat, Width = 1120, Height = 560, ShowActivated = false, ShowInTaskbar = false, Title = "Strip wide" };
        var narrowWindow = new Window { Content = narrowChat, Width = 560, Height = 560, ShowActivated = false, ShowInTaskbar = false, Title = "Strip narrow" };
        wideWindow.Show();
        narrowWindow.Show();
        try
        {
            Drain();
            var wideTray = (ItemsControl)wideChat.FindName("ComposerAttachments");
            var narrowTray = (ItemsControl)narrowChat.FindName("ComposerAttachments");
            var wideLeft = (Button)wideChat.FindName("ComposerAttachmentsLeftButton");
            var wideRight = (Button)wideChat.FindName("ComposerAttachmentsRightButton");
            var narrowLeft = (Button)narrowChat.FindName("ComposerAttachmentsLeftButton");
            var narrowRight = (Button)narrowChat.FindName("ComposerAttachmentsRightButton");

            // 1. Few items fit in both windows: arrows stay hidden and items lie on one horizontal line.
            group.Composer.Restore(Enumerable.Range(0, 2).Select(i => new OutgoingAttachment($"small-{i}.png", "image/png", true, pngBytes)).ToArray());
            WaitFor(() => group.Composer.Items.Count == 2 && group.Composer.Items.All(item => item.IsReady));
            Drain();
            Assert(!wideLeft.IsVisible && !wideRight.IsVisible && !narrowLeft.IsVisible && !narrowRight.IsVisible,
                "arrows appeared even though 2 chips fit horizontally");

            // 2. 12 items overflow on one horizontal row (all chips aligned at same Y, ScrollableHeight == 0).
            var tenMore = Enumerable.Range(2, 10).Select(i => new OutgoingAttachment($"att-{i}.png", "image/png", true, pngBytes)).ToArray();
            group.Composer.Restore(tenMore);
            WaitFor(() => group.Composer.Items.Count == 12 && group.Composer.Items.All(item => item.IsReady));
            Drain();

            var wideScroll = Descendants<ScrollViewer>(wideTray).Single();
            var narrowScroll = Descendants<ScrollViewer>(narrowTray).Single();
            Assert(wideScroll.ScrollableHeight < 0.5 && narrowScroll.ScrollableHeight < 0.5,
                "12 attachments wrapped vertically instead of staying single-line");
            var ys = Containers(wideTray).Select(c => c.TranslatePoint(new Point(), wideTray).Y).ToArray();
            Assert(ys.Length == 12 && ys.Max() - ys.Min() < 2.0, "12 attachment chips are not aligned on a single horizontal row");

            Assert(wideLeft.IsVisible && wideRight.IsVisible && !wideLeft.IsEnabled && wideRight.IsEnabled,
                "wide window at left boundary did not show disabled left / enabled right arrows for 12 items");
            Assert(narrowLeft.IsVisible && narrowRight.IsVisible && !narrowLeft.IsEnabled && narrowRight.IsEnabled,
                "narrow window at left boundary did not show disabled left / enabled right arrows for 12 items");
            Save(wideWindow, screenshots, "composer-strip-12-start.png");

            // 3. Dual-window independent scrolling: scrolling narrowWindow leaves wideWindow at offset 0.
            narrowRight.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Drain();
            Assert(narrowScroll.HorizontalOffset > 0 && narrowLeft.IsEnabled
                && wideScroll.HorizontalOffset < 0.5 && !wideLeft.IsEnabled,
                $"dual windows did not scroll independently (narrow={narrowScroll.HorizontalOffset:F1}, wide={wideScroll.HorizontalOffset:F1})");

            // Scroll narrow window to right boundary -> right arrow disables, left arrow enables.
            for (var step = 0; step < 12 && narrowRight.IsEnabled; step++)
            {
                narrowRight.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Drain();
            }
            Assert(narrowLeft.IsEnabled && !narrowRight.IsEnabled && narrowScroll.HorizontalOffset >= narrowScroll.ScrollableWidth - 1,
                "right arrow remained enabled at right scroll boundary");
            Save(narrowWindow, screenshots, "composer-strip-12-end.png");

            // 4. Resize / DPI zoom recalculates overflow independently.
            wideScroll.ScrollToHorizontalOffset(0);
            Drain();
            while (group.Composer.Items.Count > 8)
            {
                group.Composer.Remove(group.Composer.Items[^1]);
            }
            Drain();
            // 8 chips fit comfortably in wideWindow (~1120 -> column 1056) but overflow in narrowWindow (~560 -> column 512).
            if (wideScroll.ExtentWidth <= wideTray.ActualWidth + wideLeft.ActualWidth + wideRight.ActualWidth)
            {
                Assert(!wideLeft.IsVisible && !wideRight.IsVisible && narrowLeft.IsVisible && narrowRight.IsVisible,
                    "different window widths did not recalculate overflow arrows independently");
            }

            // Zoom / scaling (e.g. 175% DPI or LayoutTransform) reduces logical width and shows arrows; returning to 100% hides them.
            if (!wideLeft.IsVisible)
            {
                wideChat.LayoutTransform = new ScaleTransform(1.75, 1.75);
                Drain();
                Assert(wideLeft.IsVisible && wideRight.IsVisible, "zooming layout did not recalculate horizontal overflow arrows");
                wideChat.LayoutTransform = Transform.Identity;
                Drain();
                Assert(!wideLeft.IsVisible && !wideRight.IsVisible, "restoring 100% zoom did not hide overflow arrows");
            }
            var dropLimit = (TextBlock)wideChat.FindName("DropLimitText");
            Assert(dropLimit.Text.Contains(group.Composer.Items.Count > 0 ? "最多" : "最多", StringComparison.Ordinal)
                && dropLimit.Text.Contains("10 MB", StringComparison.Ordinal),
                "drop overlay limit text missing expected format");

            // 5. Removing down to 1 item collapses arrows cleanly and focus falls back via Delete.
            while (group.Composer.Items.Count > 2)
            {
                group.Composer.Remove(group.Composer.Items[^1]);
            }
            Drain();
            Assert(!wideLeft.IsVisible && !wideRight.IsVisible && !narrowLeft.IsVisible && !narrowRight.IsVisible,
                "deleting attachments below overflow did not hide arrow buttons");
            var lastCard = Card(narrowTray, 1);
            lastCard.Focus();
            RaiseKey(lastCard, Key.Delete);
            Drain();
            Assert(group.Composer.Items.Count == 1, "Delete did not remove attachment in strip");
            group.Composer.Items.Clear();
            group.Composer.Notice = null;

            // 6. Combo verification with attachments-12: DropLimitText + drag/drop + 12 <-> 4 handshake switch + 12-item send.
            Assert(group.Composer.MaxCount == 4 && dropLimit.Text.Contains("最多 4 个", StringComparison.Ordinal),
                $"legacy handshake DropLimitText mismatch: {dropLimit.Text}");
            var twelveFiles = Enumerable.Range(0, 12).Select(i =>
            {
                var p = Path.Combine(folder, $"combo-{i}.png");
                if (!File.Exists(p)) File.WriteAllBytes(p, pngBytes);
                return p;
            }).ToArray();
            var thirteenthFile = Path.Combine(folder, "combo-13.png");
            if (!File.Exists(thirteenthFile)) File.WriteAllBytes(thirteenthFile, pngBytes);

            var legacyFiveDrop = new DataObject(DataFormats.FileDrop, twelveFiles.Take(5).ToArray());
            Assert(ComposerAttachmentInput.Add(group.Composer, legacyFiveDrop) == 4, "legacy 4-item limit did not stop a 5-file drop at 4");
            WaitFor(() => group.Composer.Items.Count == 4 && !group.Composer.IsReading);
            Assert(group.Composer.Notice?.Contains("最多 4 个", StringComparison.Ordinal) == true, "legacy 5-file drop notice mismatch");

            group.Composer.Items.Clear();
            group.Composer.Notice = null;
            group.Composer.ApplyLimit(12);
            Drain();
            Assert(group.Composer.MaxCount == 12 && dropLimit.Text.Contains("最多 12 个", StringComparison.Ordinal),
                $"12-item handshake DropLimitText did not update in ChatView: {dropLimit.Text}");

            var twelveDrop = new DataObject(DataFormats.FileDrop, twelveFiles);
            Assert(ComposerAttachmentInput.Add(group.Composer, twelveDrop) == 12, "12-item drop did not stage all 12 files");
            WaitFor(() => group.Composer.Items.Count == 12 && group.Composer.Items.All(item => item.IsReady));
            Drain();
            Assert(wideScroll.ScrollableHeight < 0.5 && narrowScroll.ScrollableHeight < 0.5, "12 dropped chips wrapped vertically");
            Assert(narrowLeft.IsVisible && narrowRight.IsVisible, "12 dropped chips did not show overflow arrows in narrow window");
            Assert(ComposerAttachmentInput.Add(group.Composer, new DataObject(DataFormats.FileDrop, new[] { thirteenthFile })) == 0
                && group.Composer.Items.Count == 12 && group.Composer.Notice?.Contains("最多 12 个", StringComparison.Ordinal) == true,
                "13th dropped file was not refused at 12-item limit");

            var wideSend = (Button)wideChat.FindName("SendButton");
            group.Composer.ApplyLimit(4);
            Drain();
            Assert(dropLimit.Text.Contains("最多 4 个", StringComparison.Ordinal)
                && group.Composer.Items.Count == 12
                && group.Composer.Notice?.Contains("已保留全部附件", StringComparison.Ordinal) == true
                && !wideSend.IsEnabled,
                "downgrading limit to 4 with 12 chips did not preserve chips, update DropLimitText, and block send");

            group.Composer.ApplyLimit(12);
            Drain();
            Assert(dropLimit.Text.Contains("最多 12 个", StringComparison.Ordinal)
                && group.Composer.Notice is null
                && wideSend.IsEnabled,
                "restoring limit to 12 did not clear limit notice and re-enable send");

            group.SendCommand.Execute(null);
            WaitFor(() => channel.Sent.Count == 1);
            Drain();
            Assert(channel.Sent[0].Attachments.Count == 12 && group.Composer.Items.Count == 0
                && !wideLeft.IsVisible && !wideRight.IsVisible && !narrowLeft.IsVisible && !narrowRight.IsVisible,
                "sending 12 attachments did not transmit all 12 and reset strip");
        }
        finally
        {
            wideWindow.Close();
            narrowWindow.Close();
            Drain();
        }
    }

    // ---- Bubble width ----------------------------------------------------------------------------------

    private static void CheckDirectSendScroll(string folder)
    {
        var channel = new CapturingChannel();
        var member = new MemberViewModel("合成滚动", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []) { AgentId = Guid.NewGuid() };
        var group = new GroupViewModel("合成滚动会话", "滚动检查", [Colors.CadetBlue, Colors.SteelBlue], [member], channel);
        // A newly confirmed send must sort after the fixture's history.
        for (var index = 0; index < 30; index++) group.Append(new MessageItemViewModel(member, $"固定滚动消息 {index}", DateTimeOffset.Now.AddMinutes(index - 30)));
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 640, Height = 520, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            Drain();
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var list = history.ActiveList!;
            var viewer = Descendants<ScrollViewer>(list).First();
            viewer.ScrollToTop();
            Drain();
            Assert(viewer.VerticalOffset < viewer.ScrollableHeight - 1, "scroll fixture did not start above the end");
            group.Draft = "直接发送";
            group.SendCommand.Execute(null);
            WaitFor(() => channel.Sent.Count == 1 && viewer.VerticalOffset >= viewer.ScrollableHeight - 2);
            Drain();
            Assert(channel.Sent.Count == 1 && group.Items.LastOrDefault() is MessageItemViewModel { Body: "直接发送" }
                && viewer.VerticalOffset >= viewer.ScrollableHeight - 2,
                "text top-level send did not settle at the bottom");

            // Attachment-only top-level send while reading history also scrolls to the bottom after chip insertion/bar collapse.
            var attachmentPath = Path.Combine(folder, "direct-send-only-attachment.png");
            File.WriteAllBytes(attachmentPath, Picture(Colors.DarkCyan, Colors.White));
            // The reader's Home gesture cancels any outstanding reveal of the preceding send.
            var source = PresentationSource.FromVisual(list)!;
            list.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Home)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent
            });
            viewer.ScrollToTop();
            Drain();
            WaitFor(() => !ChatScroll.FollowsEnd(list));
            group.Composer.AddFiles([attachmentPath]);
            WaitFor(() => group.Composer.Items.Count == 1 && group.Composer.HasReady);
            Drain();
            Assert(viewer.VerticalOffset < viewer.ScrollableHeight - 20, "attaching image unexpectedly jumped to bottom before send");
            group.Draft = string.Empty;
            group.SendCommand.Execute(null);
            WaitFor(() => channel.Sent.Count == 2 && viewer.VerticalOffset >= viewer.ScrollableHeight - 2);
            Drain();
            Assert(channel.Sent[1] is { HasBody: false, Attachments.Count: 1 }
                && group.Items.LastOrDefault() is MessageItemViewModel { HasBody: false, Attachments.Count: 1 }
                && viewer.VerticalOffset >= viewer.ScrollableHeight - 2,
                "attachment-only top-level send did not settle at the bottom");

            // A quoted post that goes into the main timeline follows its own new bubble.
            list.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Home)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent
            });
            group.ReplyTarget = group.Items.OfType<MessageItemViewModel>().First();
            viewer.ScrollToTop();
            Drain();
            WaitFor(() => !ChatScroll.FollowsEnd(list));
            group.Draft = "回复气泡";
            group.SendCommand.Execute(null);
            WaitFor(() => channel.Sent.Count == 3 && viewer.VerticalOffset >= viewer.ScrollableHeight - 2);
            Drain();
            Assert(channel.Sent[2] is { ParentMessageId: null, ReplyToText: not null }
                && viewer.VerticalOffset >= viewer.ScrollableHeight - 2,
                "a quoted main-timeline post did not settle at the bottom");

            // A later reading gesture (Home or upward wheel) wins over the direct-send follow request.
            group.Draft = "发送后阅读历史";
            group.SendCommand.Execute(null);
            list.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Home)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent
            });
            viewer.ScrollToTop();
            Drain();
            Assert(viewer.VerticalOffset < 2, "a delayed send-follow request overrode the later Home gesture");

            group.Draft = "发送后立即向上滚轮";
            group.SendCommand.Execute(null);
            list.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, 120) { RoutedEvent = UIElement.PreviewMouseWheelEvent });
            viewer.ScrollToVerticalOffset(80);
            Drain();
            Assert(Math.Abs(viewer.VerticalOffset - 80) < 4, $"immediate upward wheel after send was overridden (offset={viewer.VerticalOffset:F1})");

            // In real ChatView, wheel/End revealing the latest friend bubble clears NewMessagesButton immediately.
            var newButton = (Button)chat.FindName("NewMessagesButton");
            group.Append(new MessageItemViewModel(member, "最后到达的新消息", DateTimeOffset.Now));
            Drain();
            Assert(history.ActiveUnseenCount == 1 && newButton.IsVisible, "new friend message did not raise unseen pill");
            list.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120) { RoutedEvent = UIElement.PreviewMouseWheelEvent });
            viewer.ScrollToEnd();
            Drain();
            WaitFor(() => history.ActiveUnseenCount == 0 && !newButton.IsVisible);
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// 2026-11-16 定稿（0706aa3e）：所有时间线条目共用居中阅读列 ChatView.ColumnWidth（聊天内容区的 50%，窄窗放宽到 520，留两侧 56 空白给导航）；
    /// 短气泡按内容收缩并在列内居中，文字左对齐；“我”的气泡采用同一规则，不左右分边；话题里的回复跟随缩进靠左。
    /// </summary>
    private static void CheckBubbleWidth(string? screenshots)
    {
        // The reading column is centered; incoming/outgoing bubbles align to its left/right edges.
        var member = new MemberViewModel("合成好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []) { AgentId = Guid.NewGuid() };
        // 2026-11-08 Exia：“这个回复悬浮框太大了，只需要显示一行就够了”: the pinned reply card shows the body on one line.
        Assert(new MessageItemViewModel(member, "  第一行\n\n第二行  \r\n\t第三行 ", DateTimeOffset.Now).BodyLine == "第一行 第二行 第三行",
            "the one-line preview kept line breaks");
        var group = new GroupViewModel("合成气泡宽度", "", [Colors.CadetBlue, Colors.SteelBlue], [member], new CapturingChannel());
        group.Append(new MessageItemViewModel(member, "短消息。", DateTimeOffset.Now.AddMinutes(-2)));
        group.Append(new MessageItemViewModel(null, "我的短消息。", DateTimeOffset.Now.AddMinutes(-1)));
        group.Append(new MessageItemViewModel(member, string.Concat(Enumerable.Repeat("这是一段固定的合成长消息，用来检查气泡最多占到居中阅读列宽度。", 12)), DateTimeOffset.Now));
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 1400, Height = 640, ShowActivated = false, ShowInTaskbar = false, Title = "Synthetic bubble width check" };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        try
        {
            Drain();
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            var list = history.ActiveList!;
            (double Width, double MaxWidth, double Left, double Right) Bubble(int index)
            {
                list.ScrollIntoView(list.Items[index]);
                Drain();
                WaitFor(() => list.ItemContainerGenerator.ContainerFromIndex(index) is ListBoxItem);
                var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(index);
                var bubble = Descendants<Border>(row).First(border => border.Name is "Bubble" or "BubbleSurface");
                bubble.UpdateLayout();
                var left = bubble.TranslatePoint(new Point(), list).X;
                return (bubble.ActualWidth, bubble.MaxWidth, left, left + bubble.ActualWidth);
            }
            foreach (var width in new[] { 2560d, 1400d, 900d, 560d, 400d })
            {
                window.Width = width;
                Drain();
                var column = chat.ChatColumnWidth;
                var expectedColumn = ChatView.ColumnFor(list.ActualWidth);
                Assert(Math.Abs(column - expectedColumn) <= 1 && column <= ShellLayout.ChatColumnMaxWidth,
                    $"reading column did not match the width available next to navigation (got {column}, expected {expectedColumn})");
                var listCentre = list.ActualWidth / 2;
                var shortBubble = Bubble(0);
                var mineBubble = Bubble(1);
                var longBubble = Bubble(2);
                var friendContentWidth = Math.Max(0, column - 60);
                Assert(Math.Abs(longBubble.MaxWidth - column) < 1 && longBubble.Width <= friendContentWidth + 1 && longBubble.Width >= friendContentWidth - 2
                    && shortBubble.Width <= friendContentWidth + 1 && (column < 600 || shortBubble.Width < column / 2)
                    && Math.Abs(shortBubble.Left - (listCentre - column / 2 + 60)) < 2
                    && mineBubble.Width <= column + .5 && (column < 600 || mineBubble.Width < column / 2)
                    && Math.Abs(mineBubble.Right - (listCentre + column / 2)) < 2,
                    $"left/right bubbles within the column at {width}: list {list.ActualWidth:0}, column {column:0}, max {longBubble.MaxWidth:0}, long {longBubble.Width:0}, short left {shortBubble.Left:0}, mine right {mineBubble.Right:0}");
            }
            Save(window, screenshots, "bubble-width-column.png");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: stable preferred reading width with narrow-window adaptation; incoming bubbles left and outgoing bubbles right");
    }

    /// <summary>
    /// 2026-11-08 Exia：“聊天气泡和输入区域顺带支持下 emoji”. Every text font chain ends in Segoe UI Emoji (no boxes in bubbles or
    /// the composer), and the composer's emoji button inserts at the caret, replaces a selection and closes on Esc.
    /// </summary>
    private static void CheckEmoji(string? screenshots)
    {
        var member = new MemberViewModel("合成好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []) { AgentId = Guid.NewGuid() };
        var group = new GroupViewModel("合成表情", "", [Colors.CadetBlue, Colors.SteelBlue], [member], new CapturingChannel());
        group.Append(new MessageItemViewModel(member, "固定表情消息 👍😀✅ 🐛 `代码 🚀`", DateTimeOffset.Now));
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 760, Height = 620, ShowActivated = false, ShowInTaskbar = false, Title = "Synthetic emoji check" };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        try
        {
            Drain();
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            var emojiFont = Fonts.SystemFontFamilies.FirstOrDefault(family => family.Source == "Segoe UI Emoji");
            GlyphTypeface? glyphs = null;
            Assert(emojiFont is not null && new Typeface(emojiFont, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal).TryGetGlyphTypeface(out glyphs)
                && glyphs.CharacterToGlyphMap.ContainsKey(0x1F600) && glyphs.CharacterToGlyphMap.ContainsKey(0x1F44D), "Segoe UI Emoji is missing on this machine");
            // WPF's own fallback must reach Segoe UI Emoji (no boxes) without naming it in our chains (naming it crashed layout on keycaps).
            foreach (var key in new[] { "Font.Ui", "Font.Display", "Font.Mention", "Font.Code" })
            {
                var family = (FontFamily)chat.FindResource(key);
                Assert(!family.Source.Contains("Segoe UI Emoji", StringComparison.Ordinal), $"{key} names Segoe UI Emoji explicitly");
                var width = new FormattedText("😀", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), 20, Brushes.Black, 1).WidthIncludingTrailingWhitespace;
                Assert(Math.Abs(width - glyphs!.AdvanceWidths[glyphs.CharacterToGlyphMap[0x1F600]] * 20) < 0.5, $"{key} does not fall back to Segoe UI Emoji (width {width:0.0})");
            }

            var composer = (TextBox)chat.FindName("Composer");
            // 2026-11-16 定稿（0706aa3e）：移除表情按钮，但保留彩色 emoji 渲染与系统 Win+. 输入能力。
            Assert(chat.FindName("EmojiButton") is null, "emoji button must be removed from the composer toolbar");
            group.Draft = "你好😀";
            Drain();
            Assert(composer.Text == "你好😀" && group.Draft == "你好😀", "composer did not retain inserted colour emoji");
            // Colour emoji in the composer are painted by an adorner over the TextBox; it needs an opaque surface to cover the outline glyph.
            var adorners = AdornerLayer.GetAdornerLayer(composer)?.GetAdorners(composer) ?? [];
            Assert(adorners.Any(item => item.GetType().Name == "ColorEmojiAdorner"), "the composer has no colour emoji overlay");
            // 2026-11-10 Exia: the mention underline floated above the quick settings panel. The overlays live in the
            // composer's own adorner layer (inside ComposerAdorners), so panels drawn above the composer cover them too.
            Assert(AdornerLayer.GetAdornerLayer(composer) is { } composerLayer && VisualTreeHelper.GetParent(composerLayer) is AdornerDecorator { Name: "ComposerAdorners" },
                "composer overlays are drawn in the window's top adorner layer, above every panel");
            Assert(MentionHighlightAdorner.OpaqueBackground(composer) is not null, "the composer surface is not opaque; colour emoji cannot cover the outline glyphs");
            var bubbleBody = Descendants<SelectableMessage>(chat).First(item => item.Name == "BodyText");
            // 2026-11-08 Exia “先在靠下的位置出现，然后再居中”: an adorner ignored the bubble's slide-in transform and fade.
            // The colour layer must be the bubble's own (last, non-hit-testable) visual child so it moves with it.
            var lastChild = VisualTreeHelper.GetChild(bubbleBody, VisualTreeHelper.GetChildrenCount(bubbleBody) - 1);
            Assert(lastChild is UIElement { IsHitTestVisible: false } layer && layer.GetType().Name == "EmojiLayer"
                && (AdornerLayer.GetAdornerLayer(bubbleBody)?.GetAdorners(bubbleBody) ?? []).Length == 0,
                "bubble colour emoji are not drawn by the bubble's own top visual child");
            // Colour: the font's own layers, joined sequences, and the text itself untouched (copy / selection read it).
            Assert(ColorEmoji.IsAvailable && ColorEmoji.Find("a👍🏻b👨‍💻c1️⃣d❤️‍🔥").Count == 4 && ColorEmoji.Find("🇨🇳 abc 123 ©").Count == 0
                && ColorEmoji.Find("☺︎").Count == 0, "colour emoji shaping covers the wrong clusters");
            bubbleBody.SelectAll();
            Assert(bubbleBody.Selection.Text.Contains("👍😀✅ 🐛", StringComparison.Ordinal) && bubbleBody.Selection.Text.Contains("🚀", StringComparison.Ordinal),
                "colour emoji changed the bubble's selectable text");
            bubbleBody.Selection.Select(bubbleBody.Document.ContentStart, bubbleBody.Document.ContentStart);
            if (screenshots is not null)
            {
                SaveElement(bubbleBody, screenshots, "emoji-bubble-zoom.png", 4);
                SaveElement((FrameworkElement)VisualTreeHelper.GetChild(window, 0), screenshots, "emoji-composer-zoom.png", 4, crop: composer);
            }
            // Window.Content excludes the window's adorner layer; capture the whole window visual so overlays are included.
            if (screenshots is not null) SaveElement((FrameworkElement)VisualTreeHelper.GetChild(window, 0), screenshots, "emoji-bubble-composer.png");

            // Resize the same rendered message, including the emoji inside inline code.
            static IEnumerable<ImageDrawing> Images(DrawingGroup drawing)
            {
                foreach (var child in drawing.Children)
                    if (child is ImageDrawing image) yield return image;
                    else if (child is DrawingGroup nested)
                        foreach (var nestedImage in Images(nested)) yield return nestedImage;
            }
            var expected = ColorEmoji.Find(new TextRange(bubbleBody.Document.ContentStart, bubbleBody.Document.ContentEnd).Text);
            foreach (var size in new[] { 32d, 12d })
            {
                window.Resources["Size.ChatBody"] = size;
                window.Resources["Line.ChatBody"] = Math.Round(size * 1.6);
                Drain();
                window.UpdateLayout();
                var images = Images(VisualTreeHelper.GetDrawing((Visual)lastChild)).ToArray();
                Assert(bubbleBody.FontSize == size && images.Length == expected.Count && images.Length >= 5
                    && images.Select((image, i) => Math.Abs(image.Rect.Height - expected[i].Glyph.HeightEm * size) < .1).All(ok => ok),
                    $"emoji resize: body={bubbleBody.FontSize}, expected={size}, drawn={string.Join(",", images.Select(image => image.Rect.Height))}");
                Save(window, screenshots, $"emoji-resize-{size}.png");
            }
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: colour emoji (COLR layers, ccmp sequences, text untouched for copy/selection, composer overlay on an opaque surface), system fallback to Segoe UI Emoji in every text font (emoji button removed)");
    }

    private static void CheckReplyReference(string? screenshots)
    {
        var member = new MemberViewModel("合成好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []);
        var group = new GroupViewModel("合成回复", "", [Colors.CadetBlue, Colors.SteelBlue], [member], new CapturingChannel());
        var root = new MessageItemViewModel(member, new string('长', 240), DateTimeOffset.Now)
            { MessageId = Guid.NewGuid(), ReplyCount = 1 };
        var reply = new MessageItemViewModel(member, "新回复", DateTimeOffset.Now.AddMinutes(1))
            { MessageId = Guid.NewGuid(), ParentMessageId = root.MessageId, ChatRoot = root, ReplyToMessageId = root.MessageId };
        group.Append(reply);
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 480, Height = 540, ShowActivated = false, ShowInTaskbar = false };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        try
        {
            ChatSwitchCoverChecks.WaitReady((HarnessHub.Client.Controls.ChatHistoryHost)chat.FindName("MessageHistory"));
            var link = Program.Descendants<Button>(chat).Single(button => button.Name == "ChatRootLink" && button.IsVisible);
            Assert(link.ActualHeight is > 0 and <= 46 && link.ActualWidth <= chat.ChatColumnWidth
                && link.TranslatePoint(new Point(link.ActualWidth, 0), chat).X <= chat.ActualWidth + 1,
                "the root reference must stay on one line inside the reading column");
            if (screenshots is not null) SaveElement((FrameworkElement)window.Content, screenshots, "chat-root-reference.png", 3, crop: link);
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: inline root preview remains a single line on narrow windows");
    }

    /// <summary>
    /// 2026-11-08 Exia: opening this conversation on the colour-emoji build failed fast inside WPF
    /// (TextParaClient.CreateLineVisual invariant). Real message shapes: Markdown lists, bold, code, ZWJ / keycap / skin-tone emoji.
    /// </summary>
    internal static void CheckEmojiLayoutStress(string? screenshots, int? caseIndex = null)
    {
        var member = new MemberViewModel("合成好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []) { AgentId = Guid.NewGuid() };
        var group = new GroupViewModel("合成表情排版", "", [Colors.CadetBlue, Colors.SteelBlue], [member], new CapturingChannel());
        string[] bodies =
        [
            "彩色 emoji 已经出来了。\n\n**效果**\n- 表情面板：按钮和分类页签都是彩色。\n- 组合 emoji：肤色（👍🏻）、职业组合（👨‍💻、🧑🏽‍🚀）、❤️‍🔥、🏳️‍🌈、1️⃣ 都能拼对。\n- 国旗：🇨🇳 仍显示两个字母。",
            "收到 ✅ 👍 😀😃😄 ✌️ ☝️ ✍️ ❤️ ⚠️ ☀️ ❄️ ⌨️ ⚙️ 👩‍👩‍👧‍👦 👨‍👩‍👧 🧔‍♂️ 🏃‍♀️ 😶‍🌫️",
            "`代码 🚀` 和 [链接 🔗](https://example.com) 还有 **加粗 🔥** *斜体 ✨* 以及 1️⃣2️⃣3️⃣ #️⃣ *️⃣",
            "| 列 | 值 |\n| --- | --- |\n| 表情 | 😀👍🏽 |\n| 组合 | 👨‍💻 |",
            "> 引用 💬\n\n1. 第一 🥇\n2. 第二 🥈\n\n```\n代码块 🐛\n```",
            string.Concat(Enumerable.Repeat("很长的一段文字用来换行测试😀，", 30)) + "👍🏻👍🏼👍🏽👍🏾👍🏿",
            "©️ ®️ ™️ ↔️ ▶️ ⏩ ⌚ ☕ ♈ ⚡ ⛔ ⭐ ⭕ 〰️ 〽️ ㊗️ ㊙️ 🅰️ 🆗 🈚",
            "零宽连接单独出现：a\u200Db 以及 孤立变体选择符\uFE0F 和 孤立肤色🏻",
            "# " + string.Concat(Enumerable.Repeat("大字号标题与异常选择符\uFE0F ", 8)) + "\n\n**加粗正文与异常选择符\uFE0F**\n\n`代码与异常选择符\uFE0F`"
        ];
        var at = DateTimeOffset.Now.AddMinutes(-bodies.Length);
        var selectedBodies = caseIndex is { } selected && selected < bodies.Length ? new[] { bodies[selected] } : bodies;
        foreach (var body in selectedBodies)
            group.Append(new MessageItemViewModel(member, body, at = at.AddSeconds(30)));
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 760, Height = 900, ShowActivated = false, ShowInTaskbar = false, Title = "Synthetic emoji layout stress" };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        try
        {
            Drain();
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            foreach (var width in new[] { 760d, 420d, 1200d, 560d })
            {
                window.Width = width;
                Drain();
            }
            if (caseIndex is null or 7)
            {
                var history = (ChatHistoryHost)chat.FindName("MessageHistory");
                var list = history.ActiveList!;
                var message = group.Items.OfType<MessageItemViewModel>().Single(item => item.Body == bodies[7]);
                list.ScrollIntoView(message);
                Drain();
                var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(message);
                var body = Descendants<SelectableMessage>(row).Single(item => item.Name == "BodyText");
                Assert(new TextRange(body.Document.ContentStart, body.Document.ContentEnd).Text.TrimEnd('\r', '\n') == bodies[7],
                    "unsupported-selector fallback changed copied/searchable characters");
                Assert(body.HorizontalScrollBarVisibility == ScrollBarVisibility.Auto
                    && body.ActualWidth <= chat.ChatColumnWidth && body.Document.PageWidth > body.ActualWidth,
                    "unsupported-selector fallback escaped the column or failed to preserve access to the full line");
                RichText.SetText(body, "普通短消息");
                Drain();
                WaitFor(() => body.HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled);
                Assert(double.IsNaN(body.Document.PageWidth), "a recycled ordinary message retained the exceptional page width");
            }
            if (screenshots is not null) SaveElement((FrameworkElement)VisualTreeHelper.GetChild(window, 0), screenshots, "emoji-layout-stress.png");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: colour emoji layout stress (Markdown lists/tables/quotes/code, links, ZWJ/keycap/skin-tone/flag sequences, stray ZWJ/FE0F/modifiers, rewrapping)");
    }

    internal static void SaveElement(FrameworkElement element, string folder, string name, double scale = 1, FrameworkElement? crop = null)
    {
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth * scale), (int)Math.Ceiling(element.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(element);
        BitmapSource result = bitmap;
        if (crop is not null)
        {
            var origin = crop.TranslatePoint(new Point(), element);
            result = new CroppedBitmap(bitmap, new Int32Rect((int)(origin.X * scale), (int)(origin.Y * scale),
                (int)Math.Min(crop.ActualWidth * scale, bitmap.PixelWidth - origin.X * scale), (int)Math.Min(crop.ActualHeight * scale, bitmap.PixelHeight - origin.Y * scale)));
        }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(result));
        using var stream = File.Create(Path.Combine(folder, name));
        encoder.Save(stream);
    }

    // ---- Composer ------------------------------------------------------------------------------------

    private static void CheckScreenshotPaste(ComposerAttachmentsViewModel tray, ItemsControl chips)
    {
        static byte[] Pixels(BitmapSource source)
        {
            var result = new byte[8];
            new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0).CopyPixels(result, 8, 0);
            return result;
        }

        void Check(DataObject data, byte[] expected, string scenario)
        {
            var index = tray.Items.Count;
            Assert(ComposerAttachmentInput.IsAttachable(data) && ComposerAttachmentInput.PasteData(tray, data) == 1,
                $"{scenario}: screenshot paste was ignored");
            WaitFor(() => !tray.IsReading);
            Drain();
            var item = tray.Items[index];
            Assert(tray.Items.Count == index + 1 && item.IsReady && item.HasThumbnail,
                $"{scenario}: expected one ready image with a thumbnail ({item.Error})");
            var preview = Descendants<Image>(Card(chips, index)).Single(image => image.IsVisible);
            using var file = File.OpenRead(item.FullPath!);
            var saved = BitmapFrame.Create(file, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            var actual = Pixels(saved);
            Assert(actual.SequenceEqual(expected) && Pixels((BitmapSource)preview.Source).SequenceEqual(expected),
                $"{scenario}: staged pixels {Convert.ToHexString(actual)} or preview differ from {Convert.ToHexString(expected)}");
            tray.Remove(item);
            Drain();
        }

        // A 32-bit screenshot can carry BGRX with every reserved byte zero, exposed as BGRA by WPF.
        byte[] bgrx = [33, 66, 99, 0, 200, 100, 50, 0];
        foreach (var format in new[] { PixelFormats.Bgra32, PixelFormats.Pbgra32 })
        {
            var bitmap = BitmapSource.Create(2, 1, 96, 96, format, null, bgrx, 8);
            Check(new DataObject(DataFormats.Bitmap, bitmap), [33, 66, 99, 255, 200, 100, 50, 255], format.ToString());
        }

        byte[] transparent = [0, 0, 0, 0, 200, 100, 50, 128];
        var alpha = BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null, transparent, 8);
        Check(new DataObject(DataFormats.Bitmap, alpha), transparent, "mixed alpha");

        // Encoded images have explicit alpha, even when every pixel is transparent.
        var encoded = new MemoryStream();
        var png = BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null, bgrx, 8);
        new PngBitmapEncoder { Frames = { BitmapFrame.Create(png) } }.Save(encoded);
        var multiple = new DataObject(DataFormats.Bitmap, alpha);
        multiple.SetData("FileContents", new byte[] { 1, 2, 3 });
        multiple.SetData("image/png", encoded);
        Check(multiple, bgrx, "explicit PNG transparency");
    }

    private static void CheckComposer(string folder, string? screenshots)
    {
        var png = Path.Combine(folder, "合成截图.png");
        File.WriteAllBytes(png, Picture(Colors.SteelBlue, Colors.Orange));
        var jpg = Path.Combine(folder, "second.jpg");
        File.WriteAllBytes(jpg, Picture(Colors.SeaGreen, Colors.White, jpeg: true));
        var text = Path.Combine(folder, "需求说明.txt");
        File.WriteAllText(text, "固定测试文本");
        var renamed = Path.Combine(folder, "not-really.png");
        File.WriteAllText(renamed, "plain text pretending");
        var empty = Path.Combine(folder, "empty.log");
        File.WriteAllBytes(empty, []);
        var huge = Path.Combine(folder, "huge.bin");
        using (var stream = File.Create(huge)) stream.SetLength(ComposerAttachmentReader.MaxBytes + 1);
        var directory = Path.Combine(folder, "a folder");
        Directory.CreateDirectory(directory);

        var channel = new CapturingChannel();
        var member = new MemberViewModel("合成好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []) { AgentId = Guid.NewGuid() };
        var group = new GroupViewModel("合成会话", "附件检查", [Colors.CadetBlue, Colors.SteelBlue], [member], channel);
        group.Append(new MessageItemViewModel(member, "这是一条固定的测试消息。", DateTimeOffset.Now));
        var host = new ChatFixture(group);
        var chat = new ChatView { DataContext = host };
        var window = new Window { Content = chat, Width = 760, Height = 760, ShowActivated = false, ShowInTaskbar = false, Title = "Synthetic composer check" };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        try
        {
            Drain();
            var messageHistory = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(messageHistory);
            var row = (ListBoxItem)messageHistory.ActiveList!.ItemContainerGenerator.ContainerFromIndex(0);
            var bubble = Descendants<Border>(row).Single(border => border.Name is "Bubble" or "BubbleSurface");
            var body = Descendants<SelectableMessage>(bubble).Single(message => message.Name == "BodyText");
            row.IsSelected = true;
            body.Focus();
            Drain();
            Assert(row.FocusVisualStyle is null && bubble.FocusVisualStyle is null && body.FocusVisualStyle is null
                && bubble.BorderThickness == new Thickness(1),
                $"message focus styles (row/bubble/body) must be null, got {row.FocusVisualStyle}/{bubble.FocusVisualStyle}/{body.FocusVisualStyle}, border {bubble.BorderThickness}");
            var composer = (TextBox)chat.FindName("Composer");
            var chips = (ItemsControl)chat.FindName("ComposerAttachments");
            var send = (Button)chat.FindName("SendButton");
            var inputField = (FrameworkElement)chat.FindName("InputField");
            var placeholder = (TextBlock)chat.FindName("ComposerPlaceholder");
            var replyBar = (FrameworkElement)chat.FindName("ComposerReply");
            // 2026-11-16 定稿（0706aa3e）：移除附件与表情按钮，保留简短附件入口提示、保留粘贴/拖入与拖高；按钮尺寸 +20%；宽列单行、窄列两行。
            Assert(chat.FindName("AttachButton") is null && chat.FindName("EmojiButton") is null, "attach/emoji buttons must be removed from the composer");
            Assert(!chips.IsVisible && !replyBar.IsVisible && placeholder.Text == "输入消息，@ 提及好友",
                "empty group composer must hide reply/chips and show the @ mention hint");
            Assert(send.ActualWidth >= 32 && send.ActualHeight >= 32, $"Phase 1 send button shrank below 34×34 target ({send.ActualWidth:0}×{send.ActualHeight:0})");
            var toolbar = (FrameworkElement)chat.FindName("ComposerToolbar");
            Assert(chat.FindName("ComposerLeftSlot") is Panel && chat.FindName("ComposerRightSlot") is Panel
                && IsInside(send, inputField) && IsInside(send, toolbar),
                "send button must sit in the input card's toolbar");
            Assert(!chat.IsComposerSingleLine
                && composer.TranslatePoint(new Point(0, composer.ActualHeight), chat).Y <= toolbar.TranslatePoint(new Point(), chat).Y + .5
                && composer.ActualWidth >= inputField.ActualWidth - 34,
                $"composer draft must span the input card above its own toolbar row (text {composer.ActualWidth:0}, card {inputField.ActualWidth:0})");
            var initialHeight = inputField.ActualHeight;
            // 2026-11-07 user: “修复输入框高亮出现的边框会造成输入区域高度变化的抖动”: the card's border never changes thickness; the
            // focus highlight is an overlay outside layout.
            var focusRing = (Border)chat.FindName("InputFocusRing");
            Assert(focusRing is { IsHitTestVisible: false } && ((Border)inputField).BorderThickness == new Thickness(1)
                && inputField.Style.Triggers.OfType<Trigger>().SelectMany(trigger => trigger.Setters.OfType<Setter>()).All(setter => setter.Property != Border.BorderThicknessProperty),
                "the composer card still changes its border thickness on focus");
            Keyboard.Focus(composer);
            composer.Focus();
            Drain();
            Assert(!composer.IsKeyboardFocusWithin || focusRing.IsVisible && Math.Abs(inputField.ActualHeight - initialHeight) < .01
                && ((Border)inputField).BorderThickness == new Thickness(1), $"focusing the composer changed its height ({initialHeight:0.##} → {inputField.ActualHeight:0.##})");
            body.Focus();
            Drain();
            var sendPosition = send.TranslatePoint(new Point(), chat);
            group.Draft = "第一行\n第二行\n第三行\n第四行";
            Drain();
            Assert(inputField.ActualHeight > initialHeight
                && (send.TranslatePoint(new Point(), chat) - sendPosition).Length < .5,
                "typing multiple lines moved the composer tools");
            group.Draft = "";
            Drain();

            // 2026-11-16 定稿：回复预览始终是输入框内第一行，有目标才占位。
            group.ReplyTarget = group.Items.OfType<MessageItemViewModel>().First();
            Drain();
            Assert(replyBar.IsVisible && IsInside(replyBar, inputField)
                && replyBar.TranslatePoint(new Point(0, replyBar.ActualHeight), inputField).Y <= composer.TranslatePoint(new Point(), inputField).Y + 2,
                "reply preview is not the first row inside the composer card");
            group.ReplyTarget = null;
            Drain();
            Assert(!replyBar.IsVisible && Math.Abs(inputField.ActualHeight - initialHeight) < .5,
                "clearing reply target did not collapse the first row");

            // 2026-11-07 user: “增强一下输入区域，允许拖拽改变高度，现在的作为最低高度”. Drag the card's top edge; the original is the minimum.
            var grip = (System.Windows.Controls.Primitives.Thumb)chat.FindName("ComposerResizeGrip");
            Assert(Math.Abs(inputField.ActualHeight - initialHeight) < .5 && chat.ComposerHeight is null, "empty composer did not return to its original height");
            Assert(grip.IsVisible && grip.Cursor == Cursors.SizeNS && Math.Abs(grip.TranslatePoint(new Point(0, grip.ActualHeight / 2), inputField).Y) < 1,
                "resize grip is missing or not on the card's top edge");
            var historyHeight = messageHistory.ActualHeight;
            grip.RaiseEvent(new System.Windows.Controls.Primitives.DragDeltaEventArgs(0, -120));
            Drain();
            Assert(inputField.ActualHeight >= initialHeight + 115 && chat.ComposerHeight is > 100 && messageHistory.ActualHeight <= historyHeight - 115
                && (send.TranslatePoint(new Point(), chat) - sendPosition).Length < .5,
                $"dragging up did not grow the card upward (card {initialHeight:0.#} → {inputField.ActualHeight:0.#}, history {historyHeight:0.#} → {messageHistory.ActualHeight:0.#})");
            Assert(composer.TranslatePoint(new Point(), inputField).Y < 20 && composer.ActualHeight >= 140, "a taller composer must start its text at the top and fill the space");
            group.Draft = string.Concat(Enumerable.Repeat("这是一段检查输入区域的合成文字，可以使用整行宽度；按钮独立放在下方。", 4));
            Drain();
            Save(window, screenshots, "composer-resized.png");
            group.Draft = string.Join("\n", Enumerable.Range(1, 30).Select(line => $"第 {line} 行"));
            Drain();
            var tall = inputField.ActualHeight;
            Assert(composer.ActualHeight <= Math.Max(ChatView.DefaultMaxHeight, chat.ComposerHeight!.Value) + 1 && tall < chat.ActualHeight * 0.75, "long text grew past the chosen height instead of scrolling");
            Save(window, screenshots, "composer-scrollbar.png");
            group.Draft = "";
            Drain();
            grip.RaiseEvent(new System.Windows.Controls.Primitives.DragDeltaEventArgs(0, 2000));
            Drain();
            Assert(chat.ComposerHeight is null && Math.Abs(inputField.ActualHeight - initialHeight) < .5, "dragging down went below the original height");
            grip.RaiseEvent(new System.Windows.Controls.Primitives.DragDeltaEventArgs(0, -5000));
            Drain();
            Assert(chat.ComposerHeight <= chat.ActualHeight * 0.5 + .5 && messageHistory.ActualHeight > 40, "the composer can be dragged over the whole timeline");
            grip.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
            Drain();
            Assert(chat.ComposerHeight is null && Math.Abs(inputField.ActualHeight - initialHeight) < .5, "double-clicking the grip did not restore the original height");

            // 2026-11-16 定稿：窄列自动折成“文字 + 工具栏”两行，附加行（回复预览）纳入半窗高度预算。
            var savedWidth = window.Width;
            window.Width = 300;
            Drain();
            Assert(!chat.IsComposerSingleLine
                && composer.TranslatePoint(new Point(0, composer.ActualHeight), chat).Y <= toolbar.TranslatePoint(new Point(), chat).Y + .5,
                $"narrow column did not wrap toolbar below text (single={chat.IsComposerSingleLine}, width={inputField.ActualWidth:0})");
            window.Width = savedWidth;
            Drain();
            Assert(!chat.IsComposerSingleLine && composer.ActualWidth >= inputField.ActualWidth - 34,
                "widening the column moved tools beside the draft or kept a reserved side strip");
            group.ReplyTarget = group.Items.OfType<MessageItemViewModel>().First();
            Drain();
            grip.RaiseEvent(new System.Windows.Controls.Primitives.DragDeltaEventArgs(0, -5000));
            Drain();
            Assert(inputField.ActualHeight <= chat.ActualHeight * 0.5 + 1.5,
                $"max dragged composer with reply preview exceeded half the chat ({inputField.ActualHeight:0} > {chat.ActualHeight * 0.5:0})");
            grip.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
            group.ReplyTarget = null;
            Drain();

            // Mixed drop anywhere on the conversation (here: onto the message list), through the real tunnel route.
            var drop = new DataObject(DataFormats.FileDrop, new[] { png, text });
            var history = (FrameworkElement)chat.FindName("MessageHistory");
            var dropRoot = (FrameworkElement)chat.FindName("DropRoot");
            var dropOverlay = (FrameworkElement)chat.FindName("DropOverlay");
            Assert(ComposerAttachmentInput.IsAttachable(drop), "file drops must be attachable");
            RaiseDrag(history, DragDrop.PreviewDragEnterEvent, drop);
            Assert(ComposerAttachmentInput.GetIsDragActive(dropRoot) && dropOverlay.IsVisible,
                "dragging files over the conversation must show the drop highlight");
            // 2026-11-09 Exia: dragging a picture in and then out left the mask behind. The final
            // DragLeave may carry the last in-target point, so leaving must reset the highlight even then.
            RaiseDrag(history, DragDrop.PreviewDragLeaveEvent, drop);
            Assert(!ComposerAttachmentInput.GetIsDragActive(dropRoot) && !dropOverlay.IsVisible,
                "leaving the drop area must clear the drop highlight");
            RaiseDrag(history, DragDrop.PreviewDragEnterEvent, drop);
            Save(window, screenshots, "composer-drop-overlay.png");
            RaiseDrag(history, DragDrop.PreviewDropEvent, drop);
            Assert(!ComposerAttachmentInput.GetIsDragActive(dropRoot), "drop must clear the highlight");
            WaitFor(() => group.Composer.Items.Count == 2 && group.Composer.Items.All(item => item.IsReady));
            var image = group.Composer.Items[0];
            var file = group.Composer.Items[1];
            Assert(image is { IsImage: true, HasThumbnail: true } && file is { IsImage: false, IsFile: true }, "drop did not make one image thumbnail and one file chip");
            Drain();
            Assert(chips.IsVisible && Containers(chips).Count == 2, "chips are not shown inside the input box");
            Assert(IsInside(chips, inputField), "thumbnails must render inside the input card");
            var imageCard = Card(chips, 0);
            var fileCard = Card(chips, 1);
            var imageBox = Descendants<Border>(imageCard).Single(border => border.Name == "ImageBox");
            var fileBox = Descendants<Border>(fileCard).Single(border => border.Name == "FileBox");
            Assert(imageBox.IsVisible && fileBox.IsVisible
                && !Descendants<Border>(imageCard).Single(border => border.Name == "FileBox").IsVisible,
                "mixed attachments must show the thumbnail and file boxes");
            Assert(imageBox.ActualHeight == 64 && fileBox.ActualHeight == imageBox.ActualHeight
                && Math.Abs(fileBox.TranslatePoint(default, chips).Y - imageBox.TranslatePoint(default, chips).Y) < 0.5,
                $"mixed attachment heights or alignment differ: image={imageBox.RenderSize}, file={fileBox.RenderSize}");
            var fileName = Descendants<TextBlock>(fileCard).First(block => block.Name == "FileName");
            Assert(fileName.TextDecorations is { Count: > 0 } decorations && decorations[0].Location == TextDecorationLocation.Underline && fileName.Text == "需求说明.txt", "file chip must look like a link with its name");
            Assert(AutomationProperties.GetName(imageCard).StartsWith("待发送图片 合成截图.png", StringComparison.Ordinal)
                && AutomationProperties.GetName(fileCard).StartsWith("待发送文件 需求说明.txt", StringComparison.Ordinal), "chip UIA names are missing");
            Assert(imageCard.Focusable && ComposerAttachmentInput.GetRemoveKeys(imageCard), "chips must be keyboard focusable");
            Save(window, screenshots, "composer-mixed-drop.png");

            // A resource-tree @ drag is not an attachment and still goes to the text box.
            var resource = new DataObject("HarnessHub.ResourceMention.Path", png);
            Assert(!ComposerAttachmentInput.IsAttachable(resource), "resource mention drags must not become attachments");

            // Paste rule: text wins (paste of text unchanged); a bitmap-only clipboard attaches.
            CheckScreenshotPaste(group.Composer, chips);
            var withText = new DataObject();
            withText.SetText("固定文本");
            withText.SetData(DataFormats.Bitmap, Bitmap(Colors.Purple));
            Assert(ComposerAttachmentInput.PasteData(group.Composer, withText) == 0 && group.Composer.Items.Count == 2, "text paste must stay a text paste");
            var pasteSettings = ComposerAttachmentInput.GetPasteSettings(composer)!;
            Assert(pasteSettings is { AttachLongPastes: true, PasteCharacterLimit: 1000, PasteLineLimit: 50 }, "default paste settings not bound to composer");
            DataObject TextData(string value) => new(DataFormats.UnicodeText, value);
            var longText = new string('x', 998) + "\r\n末尾";
            Assert(ComposerAttachmentInput.PasteData(group.Composer, TextData(new string('x', 1000)), pasteSettings) == 0,
                "exact character threshold should remain ordinary text");
            Assert(ComposerAttachmentInput.PasteData(group.Composer, TextData(string.Join("\r\n", Enumerable.Repeat("x", 50))), pasteSettings) == 0,
                "CRLF was counted as two lines or exact threshold converted");
            pasteSettings.AttachLongPastes = false;
            Assert(ComposerAttachmentInput.PasteData(group.Composer, TextData(longText), pasteSettings) == 0, "disabled long paste still converted");
            pasteSettings.AttachLongPastes = true;
            pasteSettings.PasteCharacterLimit = 2000;
            Assert(ComposerAttachmentInput.PasteData(group.Composer, TextData(longText), pasteSettings) == 0, "changed character limit was ignored");
            pasteSettings.PasteCharacterLimit = 1000;
            group.Draft = "请分析";
            var pasteEvent = new DataObjectPastingEventArgs(TextData(longText), false, DataFormats.UnicodeText);
            composer.RaiseEvent(pasteEvent);
            Assert(pasteEvent.CommandCancelled, "oversized text did not become an attachment through the real WPF paste route");
            WaitFor(() => group.Composer.Items.Count == 3 && group.Composer.Items[2].IsReady);
            var textChip = group.Composer.Items[2];
            Assert(textChip.IsPastedText && !textChip.IsImage && textChip.Name.EndsWith(".txt") && textChip.DetailText.Contains("1002")
                && File.ReadAllBytes(textChip.FullPath!).SequenceEqual(System.Text.Encoding.UTF8.GetBytes(longText)) && group.Draft == "请分析",
                "long pasted attachment was not losslessly staged as UTF-8 or changed the existing draft");
            Drain();
            var restore = Descendants<Button>(Containers(chips)[2]).Single(button => ReferenceEquals(button.Command, textChip.RestoreTextCommand));
            Assert(restore.IsVisible && restore.IsEnabled, "restore-as-text action is not keyboard/UI accessible");
            ((IInvokeProvider)new ButtonAutomationPeer(restore).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(group.Composer.Items.Count == 2 && group.Draft == "请分析\n" + longText, "restore changed or lost the pasted text/draft");
            group.Draft = string.Empty;
            var manyLines = string.Join("\n", Enumerable.Repeat("x", 51));
            Assert(ComposerAttachmentInput.PasteData(group.Composer, TextData(manyLines), pasteSettings) == 1, "line threshold failed to convert short text");
            WaitFor(() => group.Composer.Items.Count == 3 && group.Composer.Items[2].IsReady);
            group.Composer.Remove(group.Composer.Items[2]);
            var signatureText = "GIF89a" + new string('x', 1000);
            Assert(ComposerAttachmentInput.PasteData(group.Composer, TextData(signatureText), pasteSettings) == 1, "text beginning with image magic was not staged");
            WaitFor(() => group.Composer.Items.Count == 3 && group.Composer.Items[2].IsReady);
            Assert(!group.Composer.Items[2].IsImage && File.ReadAllText(group.Composer.Items[2].FullPath!) == signatureText,
                "text starting with image magic was mistaken for binary image content");
            group.Composer.Remove(group.Composer.Items[2]);
            var pngOnly = new DataObject();
            pngOnly.SetData("PNG", new MemoryStream(Picture(Colors.Goldenrod, Colors.Black)));
            Assert(ComposerAttachmentInput.PasteData(group.Composer, pngOnly) == 1, "a pasted picture must attach");
            WaitFor(() => group.Composer.Items.Count == 3 && group.Composer.Items[2].IsReady);
            Assert(group.Composer.Items[2] is { IsImage: true, HasThumbnail: true } pasted && File.Exists(pasted.FullPath)
                && pasted.FullPath!.StartsWith(ComposerAttachmentReader.StagingDirectory, StringComparison.OrdinalIgnoreCase),
                "pasted picture must be staged so it can be opened");

            // Errors are explained on the chip and block sending; the 4-item limit is explained too.
            group.Composer.AddFiles([huge, directory]);
            WaitFor(() => group.Composer.Items.Count == 4 && !group.Composer.IsReading);
            Assert(group.Composer.Notice?.Contains("最多 4 个") == true, "the fifth item must be refused with a reason");
            var failed = group.Composer.Items[3];
            Assert(ComposerAttachmentInput.PasteData(group.Composer, TextData(longText), pasteSettings) == 0,
                "full attachment strip swallowed long text instead of falling back to normal paste");
            Assert(failed is { IsFailed: true } && failed.Error!.Contains("10 MB"), "oversized file must fail with the size limit");
            group.Draft = "看图";
            Drain();
            Assert(!group.SendCommand.CanExecute(null) && !send.IsEnabled, "sending must wait while a chip cannot be sent");
            Save(window, screenshots, "composer-chip-error.png");

            // Keyboard: Delete on the focused failed chip removes it and focus stays in the chips / composer.
            var failedCard = Card(chips, 3);
            failedCard.Focus();
            RaiseKey(failedCard, Key.Delete);
            Drain();
            Assert(group.Composer.Items.Count == 3 && !group.Composer.Items.Contains(failed), "Delete did not remove the focused chip");
            var focused = FocusManager.GetFocusedElement(window);
            Assert(focused is Button { DataContext: ComposerAttachmentViewModel } || ReferenceEquals(focused, composer), "focus left the composer after Delete");
            Assert(group.SendCommand.CanExecute(null), "removing the failed chip must allow sending");
            group.Composer.AddFiles([empty, renamed]);
            WaitFor(() => group.Composer.Items.Count == 4 && !group.Composer.IsReading);
            Assert(group.Composer.Items[3].IsFailed && group.Composer.Items[3].Error!.Contains("空"), "empty file must be refused");
            Assert(group.Composer.Notice?.Contains("最多 4 个") == true, "the renamed text file beyond 4 items must be refused");
            // Backspace + the hover × (UIA invoke) both remove.
            var emptyCard = Card(chips, 3);
            RaiseKey(emptyCard, Key.Back);
            Drain();
            Assert(group.Composer.Items.Count == 3, "Backspace did not remove the focused chip");
            group.Composer.AddFiles([renamed]);
            WaitFor(() => group.Composer.Items.Count == 4 && !group.Composer.IsReading);
            Assert(group.Composer.Items[3] is { IsReady: true, IsImage: false }, "bytes, not the extension, decide image vs file");
            Drain();
            var removeButton = Descendants<Button>(Containers(chips)[3]).Single(button => button.Name == "RemoveButton");
            Assert(AutomationProperties.GetName(removeButton) == "移除 not-really.png", "remove button needs a UIA name");
            ((IInvokeProvider)new ButtonAutomationPeer(removeButton).GetPattern(PatternInterface.Invoke)!).Invoke();
            Drain();
            Assert(group.Composer.Items.Count == 3, "UIA invoke on × did not remove");

            // IME: Enter while composing never sends, and the send button is off.
            var composingKey = typeof(ChatInput).GetField("IsComposingPropertyKey", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            composer.SetValue((DependencyPropertyKey)composingKey, true);
            Drain();
            RaiseKey(composer, Key.Enter);
            Drain();
            Assert(channel.Sent.Count == 0 && group.Composer.Items.Count == 3 && group.Draft == "看图", "Enter during IME composition sent the message");
            Assert(!((FrameworkElement)send.Parent).IsEnabled, "send must be disabled during IME composition");
            composer.SetValue((DependencyPropertyKey)composingKey, false);
            Drain();

            // Send: text + 2 pictures + 1 file go out as one message; the composer empties; the bubble shows them.
            RaiseKey(composer, Key.Enter);
            WaitFor(() => channel.Sent.Count == 1);
            var sent = channel.Sent[0];
            var carried = channel.Carried[0];
            Assert(sent.Body == "看图" && carried.Count == 3 && sent.Attachments.Count == 3 && carried.Count(o => o.IsImage) == 2
                && carried.All(o => o.ByteSize > 0),
                "sent message lost its attachments");
            Assert(group.Composer.Items.Count == 0 && group.Draft.Length == 0, "composer did not empty after sending");
            WaitFor(() => sent.SendState == SendState.Received);
            Assert(sent.Outgoing.Count == 0, "stored message must release its outgoing snapshots");
            Assert(sent.Attachments[0] is { IsImage: true, ThumbnailFailed: false }, "sent bubble must show the picture");
            Save(window, screenshots, "composer-sent-bubble.png");

            // Picture only, no text, is a valid message.
            group.Composer.AddFiles([jpg]);
            WaitFor(() => group.Composer.HasReady);
            Assert(group.SendCommand.CanExecute(null), "a picture alone must be sendable");
            group.SendCommand.Execute(null);
            WaitFor(() => channel.Sent.Count == 2);
            Assert(channel.Sent[1] is { HasBody: false, Attachments.Count: 1 }, "picture-only message not sent as such");

            group.Draft = "请阅读附件";
            Assert(ComposerAttachmentInput.PasteData(group.Composer, TextData(manyLines), pasteSettings) == 1, "text paste did not create a sendable attachment");
            WaitFor(() => group.Composer.HasReady);
            group.SendCommand.Execute(null);
            WaitFor(() => channel.Sent.Count == 3);
            Assert(channel.Sent[2].Body == "请阅读附件" && channel.Carried[2].Single() is { IsImage: false, MediaType: "text/plain" } sentText
                && Convert.FromBase64String(sentText.EncodeInline()).SequenceEqual(System.Text.Encoding.UTF8.GetBytes(manyLines)),
                "text attachment did not travel through the ordinary send path with exact bytes");

            // Read-only conversations accept nothing.
            group.ApplyReadOnly(true, "只读的固定测试会话");
            Drain();
            Assert(!ComposerAttachmentInput.GetCanAttach(dropRoot), "read-only conversation must not take attachments");
            RaiseDrag(history, DragDrop.PreviewDropEvent, new DataObject(DataFormats.FileDrop, new[] { png }));
            Drain();
            Assert(group.Composer.Items.Count == 0, "read-only conversation took a dropped file");
            group.ApplyReadOnly(false, null);
        }
        finally
        {
            window.Close();
        }

        CheckSendMapping(png, text);
    }

    /// <summary>The existing pipeline: messages.send with inline data_base64, kind and name; no contract change.</summary>
    private static void CheckSendMapping(string png, string text)
    {
        SendMessageCommand? captured = null;
        var commands = ContextMenuServiceProxy.Make<ICommandService>((method, args) =>
        {
            if (method.Name != nameof(ICommandService.SendMessageAsync)) throw new NotSupportedException(method.Name);
            captured = (SendMessageCommand)args![1]!;
            return Task.FromResult(new CommandResult<SendMessageResult>
            {
                RequestId = "req-synthetic",
                CommandId = Guid.NewGuid(),
                Data = new SendMessageResult { MessageId = Guid.NewGuid(), ThreadId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow }
            });
        });
        var gateway = new ServiceGateway(
            ContextMenuServiceProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)), commands,
            ContextMenuServiceProxy.Make<IAdminService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)));
        var bytes = File.ReadAllBytes(png);
        var message = new MessageItemViewModel(null, "", DateTimeOffset.Now, SendState.Pending)
        {
            Outgoing = [new OutgoingAttachment("合成截图.png", "image/png", true, bytes), new OutgoingAttachment("需求说明.txt", "text/plain", false, File.ReadAllBytes(text))]
        };
        var outcome = Pump(new ProjectMessageChannel(gateway, Guid.NewGuid()).SendAsync(message));
        Assert(outcome.State == SendState.Received && captured is { Attachments.Count: 2, SteerActiveTurn: null },
            "attachments did not reach messages.send as ordinary queued input");
        var first = captured!.Attachments![0];
        Assert(first is { Kind: "image", Name: "合成截图.png", Path: null } && Convert.FromBase64String(first.DataBase64!).SequenceEqual(bytes),
            "image attachment must be sent inline with its bytes");
        Assert(captured.Attachments[1] is { Kind: "file", MediaType: "text/plain" }, "file attachment must be sent as a file");
        var plain = new MessageItemViewModel(null, "仅文字", DateTimeOffset.Now, SendState.Pending);
        Pump(new ProjectMessageChannel(gateway, Guid.NewGuid()).SendAsync(plain));
        Assert(captured is { Attachments: null, SteerActiveTurn: true }, "a plain-text send did not request active-turn delivery");
    }

    // ---- Main window layout --------------------------------------------------------------------------

    private static void CheckWindow(string folder, string? screenshots)
    {
        var data = Path.Combine(folder, "data");
        var model = NewModel(data);
        Assert(!model.IsRightPanelPreferred && !model.ShowsTilesToggle && !model.IsTilesVisible,
            "Phase 1 retired floating tiles must stay off");
        model.IsRailExpanded = true;
        var window = new MainWindow(model) { ShowActivated = false, ShowInTaskbar = false, Width = 2560, Height = 840 };
        window.Show();
        try
        {
            Drain();
            var chat = (ChatView)window.FindName("ChatView");
            ChatSwitchCoverChecks.WaitReady((ChatHistoryHost)chat.FindName("MessageHistory"));
            Assert(window.MinWidth == ShellLayout.WindowMinWidth && window.MinHeight == ShellLayout.WindowMinHeight
                && window.ResizeMode == ResizeMode.CanResize, "main window must be resizable with the documented minimum");
            var rail = (FrameworkElement)window.FindName("Rail");
            var details = (FrameworkElement)window.FindName("RailDetailsHost");
            var detailColumn = (ColumnDefinition)window.FindName("RailDetailColumn");
            var overview = (FrameworkElement)window.FindName("OverviewPane");
            Assert(Math.Abs(rail.ActualWidth - ShellLayout.RailCollapsedWidth) < 1
                && detailColumn.ActualWidth >= ShellLayout.RailExpandedMinWidth && !overview.IsVisible,
                "wide window must dock the detail list beside a permanent avatar track with retired OverviewPane collapsed");
            CheckHorizontalResize(window);
            var overviewColumn = (ColumnDefinition)window.FindName("OverviewColumn");
            Assert(overviewColumn.ActualWidth < 0.5 && chat.BodyInsetRight == 0,
                "retired right column must not inset the chat body");
            Assert(chat.FindName("RightPanelToggle") is null && chat.FindName("PanelToggleButton") is null,
                "removed panel/tile toggle is still present");

            Save(window, screenshots, "window-header-spans.png");
            var content = (FrameworkElement)window.Content;
            Assert(Math.Abs(chat.TranslatePoint(new Point(chat.ActualWidth, 0), content).X - content.ActualWidth) < 1,
                "chat header did not span to the right edge of the window");

            // A narrower window floats the details without changing the user's expanded preference.
            window.Width = 880;
            Drain();
            Assert(model.IsRailExpanded && detailColumn.ActualWidth < 1 && details.IsVisible
                && rail.ActualWidth <= ShellLayout.RailCollapsedWidth + 0.5 && !overview.IsVisible,
                "details did not leave the row while the avatar track stayed visible");
            Assert(chat.ActualWidth >= ShellLayout.ChatMinWidth - 0.5, "chat below its minimum at the rail threshold");
            window.Width = 2560;
            Drain();
            Assert(model.IsRailExpanded && detailColumn.ActualWidth >= ShellLayout.RailExpandedMinWidth,
                "details did not dock again after widening");

            // Opening the list by hand in a narrow window floats it over the chat instead of crushing the chat.
            window.Width = 880;
            Drain();
            model.IsRailExpanded = true;
            Drain();
            Assert(details.ActualWidth >= ShellLayout.RailExpandedMinWidth && rail.ActualWidth <= ShellLayout.RailCollapsedWidth + 0.5
                && ((FrameworkElement)window.FindName("RailScrim")).IsVisible
                && chat.ActualWidth >= ShellLayout.ChatMinWidth - 0.5,
                $"narrow manual expand must float over the chat (rail {rail.ActualWidth:0}, scrim {((FrameworkElement)window.FindName("RailScrim")).IsVisible}, chat {chat.ActualWidth:0}, expanded {model.IsRailExpanded})");
            Settle(TimeSpan.FromMilliseconds(600)); // let the list's own reveal finish before the picture
            Save(window, screenshots, "window-rail-overlay.png");
            model.IsRailExpanded = false;
            Drain();
            Assert(!((FrameworkElement)window.FindName("RailScrim")).IsVisible, "folding the floating list left its scrim");

            // Below the compact threshold retired floating tiles stay collapsed while explicit ToggleOverviewCommand still works.
            window.Width = ShellLayout.RightPanelCompactWidth - 20;
            Drain();
            Assert(model.IsCompact && !overview.IsVisible && chat.BodyInsetRight == 0,
                "retired floating tiles should remain collapsed in narrow windows");
            model.ToggleOverviewCommand.Execute(null);
            Drain();
            var overviewHost = window.OwnedWindows.OfType<HarnessHub.Client.Views.Shell.DialogHostWindow>()
                .FirstOrDefault(item => item.Title == "全景");
            Assert(model.IsOverviewOpen && overviewHost is { IsVisible: true, ResizeMode: ResizeMode.CanResize },
                "overview command must open the resizable dialog");
            model.CloseOverviewCommand.Execute(null);
            Drain();
            Assert(!overviewHost!.IsVisible, "closing overview did not close its host window");

            // Minimum size: header, messages and composer (with chips) all fit, nothing clipped.
            var group = model.SelectedGroup!;
            var png = Path.Combine(folder, "min-size.png");
            File.WriteAllBytes(png, Picture(Colors.MediumPurple, Colors.LightYellow));
            var txt = Path.Combine(folder, "min-size-notes.md");
            File.WriteAllText(txt, "# 固定");
            group.Composer.AddFiles([png, txt]);
            WaitFor(() => group.Composer.Items.All(item => item.IsReady));
            window.Width = 400;
            window.Height = 300;
            Drain();
            Assert(window.ActualWidth >= ShellLayout.WindowMinWidth - 0.5 && window.ActualHeight >= ShellLayout.WindowMinHeight - 0.5, "minimum size not enforced");
            AssertFits(window, chat, "SendButton", "min size");
            AssertFits(window, chat, "InputField", "min size");
            AssertFits(window, chat, "ComposerAttachments", "min size");
            var attachmentTray = (ItemsControl)chat.FindName("ComposerAttachments");
            var attachmentScroll = Descendants<ScrollViewer>(attachmentTray).Single();
            Assert(attachmentTray.Items.Count == 2 && attachmentScroll.ScrollableHeight < 0.5,
                "single-line attachment strip must stay on one row without vertical scroll");
            var history = (FrameworkElement)chat.FindName("MessageHistory");
            Console.WriteLine("MINIMUM LAYOUT " + string.Join(", ", new[] { "MessageHistory", "ComposerArea", "InputField", "Composer", "ComposerAttachments", "ActivityBar", "HeaderBar" }
                .Select(name => chat.FindName(name) is FrameworkElement part ? $"{name}={part.ActualHeight:0.#}" : name + "=?")));
            Save(window, screenshots, "window-min-size.png");
            Assert(history.ActualHeight >= 140, $"message list squeezed to {history.ActualHeight:0} at min size");
            Assert(chat.ActualWidth >= ShellLayout.ChatMinWidth - 0.5 && rail.ActualWidth <= ShellLayout.RailCollapsedWidth + 0.5, "min size must keep the chat column");
            AssertFits(window, chat, "ConversationTitle", "min size header");
            Save(window, screenshots, "window-min-size.png");
            group.Composer.Items.Clear();

            // Maximize / restore keep the plan.
            var normalSize = window.RenderSize;
            window.WindowState = WindowState.Maximized;
            Drain();
            Assert(chat.ActualWidth >= ShellLayout.ChatMinWidth, "maximized window lost the chat column");
            CheckWorkArea(window);
            window.WindowState = WindowState.Normal;
            Drain();
            Assert(window.RenderSize == normalSize, "maximizing must preserve the restored window size");
            CheckHorizontalResize(window);
            CheckVerticalResizeAndFrame(window, "main window");

            model.SelectedGroup!.Members = Enumerable.Range(1, 4)
                .Select(index => WorkPanelChecks.Friend($"Synthetic member {index}", Colors.SlateGray, Colors.Teal)).ToArray();
            Drain();
            var mainMembers = CheckOwnedActivityWindow(window, chat);
            CheckPopOut(model, screenshots);
            Assert(mainMembers.IsVisible, "opening and closing the detached chat closed the main member window");
            mainMembers.Close();
        }
        finally
        {
            window.Close();
            model.Shutdown();
        }
    }

    private static void CheckPopOut(MainWindowViewModel model, string? screenshots)
    {
        var group = model.SelectedGroup!;
        var context = new ChatWindowViewModel(model, group);
        var pop = new ChatWindow(context) { ShowActivated = false, ShowInTaskbar = false, Width = 300, Height = 300 };
        pop.Show();
        ActivityOverflowWindow? popOutMembers = null;
        try
        {
            Drain();
            Assert(pop.ActualWidth >= pop.MinWidth - 0.5 && pop.MinWidth <= 480 && pop.ResizeMode == ResizeMode.CanResize, "pop-out minimum not enforced");
            var chat = (ChatView)pop.FindName("Chat");
            Assert(chat.FindName("RightPanelToggle") is null, "pop-out still contains the removed panel toggle");
            AssertFits(pop, chat, "SendButton", "pop-out min size");
            AssertFits(pop, chat, "InputField", "pop-out min size");
            Assert(((FrameworkElement)chat.FindName("MessageHistory")).ActualHeight >= 140, "pop-out message list squeezed at min size");
            var pane = (FrameworkElement)pop.FindName("OverviewPane");
            Assert(!pane.IsVisible && !pop.IsOverviewDocked && chat.BodyInsetRight == 0 && !context.IsTilesVisible,
                "Phase 1 pop-out must keep retired floating tiles collapsed without docking or squeezing");
            Save(pop, screenshots, "popout-min-size.png");
            popOutMembers = CheckOwnedActivityWindow(pop, chat);

            foreach (var width in new[] { 880d, 900d, 920d, 960d, 988d })
            {
                pop.Width = width;
                Drain();
                Assert(chat.ChatColumnWidth <= ShellLayout.ChatColumnMaxWidth + .5,
                    $"a pop-out reading column exceeded the {ShellLayout.ChatColumnMaxWidth:0} DIP maximum");
                Assert(!pop.IsOverviewDocked && chat.BodyInsetRight == 0,
                    "pop-out retired tiles docked or inset the chat body");
            }

            pop.Width = 2120;
            pop.Height = 720;
            Drain();
            Assert(!pop.IsOverviewDocked && !pane.IsVisible && chat.BodyInsetRight == 0,
                "wide pop-out must keep retired tiles collapsed and full-width chat");
            Save(pop, screenshots, "popout-header-spans.png");
            context.ToggleTiles(); Drain();
            Assert(!pane.IsVisible && !context.IsTilesVisible, "retired pop-out ToggleTiles must stay a no-op");
            CheckHorizontalResize(pop);
            CheckVerticalResizeAndFrame(pop, "pop-out");
            Assert(context.IsOverviewTab && !context.IsResourcesTab, "pop-out side panel did not start on 全景 (2026-11-07 user: 右侧默认显示全景)");
            context.IsResourcesTab = true;
            Drain();
            Assert(context.IsResourcesTab && !context.IsOverviewTab && model.IsOverviewTab == !model.IsResourcesTab,
                "pop-out tab is not its own");
            context.IsOverviewTab = true;
            Drain();
            Save(pop, screenshots, "popout-side-panel.png");
        }
        finally
        {
            popOutMembers?.Close();
            pop.Close();
            context.Detach();
        }
        Drain();
        Assert(popOutMembers is null or { IsVisible: false }, "the detached chat left its member window open");
    }

    private static ActivityOverflowWindow CheckOwnedActivityWindow(Window owner, ChatView chat)
    {
        // 2026-11-24: the +N button is gone, but the owned member window (and its frame/ownership checks) still exists.
        var host = chat.DataContext as IChatHost ?? throw new InvalidOperationException("chat has no host");
        var layout = chat.ActivityLayout ?? throw new InvalidOperationException("chat has no activity layout");
        var group = layout.Group ?? throw new InvalidOperationException("chat has no group");
        var members = ActivityOverflowWindow.Open(owner, host, group, layout);
        Drain();
        Assert(members.IsVisible && members.Owner == owner && ReferenceEquals(members.Layout, layout),
            "the member window did not use its opening chat and activity layout");
        var overflow = (ActivityOverflowView)members.Content;
        CheckMemberWindowFrame(members, (LiquidBorder)overflow.FindName("OverflowSurface"));
        var minimize = (Button)overflow.FindName("OverflowMinimize");
        Assert(members.ShowInTaskbar && minimize.IsVisible && !ComponentDispatcher.IsThreadModal,
            "the standalone member window is not independently minimizable");
        SystemCommands.MinimizeWindowCommand.Execute(null, minimize);
        Assert(members.WindowState == WindowState.Minimized, "member window did not minimize");
        Assert(ReferenceEquals(ActivityOverflowWindow.Open(owner, host, group, layout), members)
            && members.WindowState == WindowState.Normal, "reopening the member window failed to restore the existing one");
        Drain();

        var hwnd = new WindowInteropHelper(members).Handle;
        Assert(GetWindowRect(hwnd, out var frame), "cannot read member window bounds");
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        Assert(GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref info) && frame.Left >= info.Work.Left && frame.Top >= info.Work.Top
            && frame.Right <= info.Work.Right && frame.Bottom <= info.Work.Bottom, "initial member window exceeded the monitor work area");
        return members;
    }

    internal static void CheckMemberWindowFrame(Window window, LiquidBorder surface)
    {
        Assert(window.IsVisible && window.WindowState == WindowState.Normal, "member panel must be visible and restored");
        Assert(window.WindowStyle == WindowStyle.SingleBorderWindow && window.ResizeMode == ResizeMode.CanResize
            && WindowChrome.GetWindowChrome(window) is { CaptionHeight: 0, UseAeroCaptionButtons: false } chrome
            && chrome.CornerRadius == new CornerRadius(0),
            "the member panel must leave its outer frame to DWM and keep its custom header");
        var fill = (SolidColorBrush)window.FindResource("Brush.Liquid.Floating");
        Assert(window.Background is SolidColorBrush { Color.A: byte.MaxValue } backing && backing.Color == fill.Color
            && surface.CornerRadius == new CornerRadius(0)
            && surface.Background is null or SolidColorBrush { Color.A: 0 }
            && surface.BorderBrush is null or SolidColorBrush { Color.A: 0 },
            "the hosted member surface painted a second edge over its window");

        CheckHorizontalResize(window);
        CheckVerticalResizeAndFrame(window, "member panel");

        var hwnd = new WindowInteropHelper(window).Handle;
        Assert(GetWindowRect(hwnd, out var frame), "cannot read member panel bounds");
        var width = frame.Right - frame.Left;
        var height = frame.Bottom - frame.Top;
        var dpi = VisualTreeHelper.GetDpi(window);
        // Each diagonal point sits within the 8 DIP window resize grip.
        var insetX = (int)Math.Round(6 * dpi.DpiScaleX);
        var insetY = (int)Math.Round(6 * dpi.DpiScaleY);
        int right = width - 1 - insetX, bottom = height - 1 - insetY;

        CheckDwmMemberCorners(hwnd);

        int Hit(int x, int y) => HitTest(hwnd, frame.Left + x, frame.Top + y);
        int[] corners = [Hit(insetX, insetY), Hit(right, insetY), Hit(insetX, bottom), Hit(right, bottom)];
        Assert(corners.SequenceEqual([13, 14, 16, 17]),
            $"all four corners of the member panel must support native resizing, got {string.Join("/", corners)}");
    }

    private static void CheckDwmMemberCorners(IntPtr hwnd)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
            || DwmIsCompositionEnabled(out var compositionEnabled) != 0 || !compositionEnabled)
            return;

        const int cornerPreference = 33;
        const int round = 2;
        Assert(DwmGetWindowAttribute(hwnd, cornerPreference, out var preference, sizeof(int)) == 0 && preference == round,
            "the member window did not opt in to DWM rounded corners");
        var region = CreateRectRgn(0, 0, 0, 0);
        Assert(region != IntPtr.Zero, "cannot allocate a region for the member panel check");
        try
        {
            Assert(GetWindowRgn(hwnd, region) == 0, "a custom HWND region prevents DWM from rounding the member window");
        }
        finally { DeleteObject(region); }
    }

    private static void CheckHorizontalResize(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        Assert(GetWindowRect(hwnd, out var frame), "cannot read window resize bounds");
        var y = (frame.Top + frame.Bottom) / 2;
        var left = HitTest(hwnd, frame.Left + 2, y);
        var right = HitTest(hwnd, frame.Right - 3, y);
        Assert(left == 10 && right == 11, $"both sides of the window must support native resizing, got {left}/{right}");
    }

    /// <summary>
    /// 2026-11-08 Exia：“独立窗口的会话只能调整宽度，调整不了高度”: the top and bottom edges must resize natively too, and the
    /// DWM frame must not be empty (otherwise Windows 11 draws no shadow / rounded corners: “增加圆角和边框阴影”).
    /// </summary>
    private static void CheckVerticalResizeAndFrame(Window window, string name)
    {
        CheckVerticalResize(window, name);
        Assert(WindowChrome.GetWindowChrome(window) is { GlassFrameThickness.Bottom: >= 1 },
            $"{name}: an empty DWM frame drops the Windows 11 shadow and rounded corners");
    }

    private static void CheckVerticalResize(Window window, string name)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        Assert(GetWindowRect(hwnd, out var frame), "cannot read window resize bounds");
        var x = (frame.Left + frame.Right) / 2;
        var top = HitTest(hwnd, x, frame.Top + 2);
        var bottom = HitTest(hwnd, x, frame.Bottom - 3);
        Assert(top == 12 && bottom == 15, $"{name}: top and bottom edges must support native resizing, got {top}/{bottom}");
    }

    private static int HitTest(IntPtr hwnd, int x, int y) =>
        (int)SendMessage(hwnd, 0x0084, IntPtr.Zero, new IntPtr((x & 0xffff) | (y << 16)));

    internal static void CheckWorkArea(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        Assert(GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref info), "cannot read the window's monitor work area");
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            Assert(System.Windows.Shell.WindowChrome.GetWindowChrome(window)?.GlassFrameThickness == new Thickness(0),
                "maximized Windows 10 window kept the extended DWM frame");
            Assert(GetWindowRect(hwnd, out var bounds) && GetWindowRgnBox(hwnd, out var clip) >= 2 &&
                bounds.Left + clip.Left >= info.Work.Left && bounds.Top + clip.Top >= info.Work.Top &&
                bounds.Left + clip.Right <= info.Work.Right && bounds.Top + clip.Bottom <= info.Work.Bottom,
                "the visible Windows 10 frame overlaps the taskbar or extends outside the work area");
        }
        var root = (FrameworkElement)window.Content;
        var start = root.PointToScreen(new Point());
        var end = root.PointToScreen(new Point(root.ActualWidth, root.ActualHeight));
        Assert(Math.Abs(start.X - info.Work.Left) <= 2 && Math.Abs(start.Y - info.Work.Top) <= 2
            && Math.Abs(end.X - info.Work.Right) <= 2 && Math.Abs(end.Y - info.Work.Bottom) <= 2,
            $"maximized content {start}–{end} does not fit the monitor work area");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public uint Size; public NativeRect Monitor, Work; public uint Flags; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect bounds);

    [DllImport("user32.dll")]
    private static extern int GetWindowRgn(IntPtr hwnd, IntPtr region);

    [DllImport("user32.dll")]
    private static extern int GetWindowRgnBox(IntPtr hwnd, out NativeRect bounds);

    [DllImport("dwmapi.dll")]
    private static extern int DwmIsCompositionEnabled([MarshalAs(UnmanagedType.Bool)] out bool enabled);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    private static MainWindowViewModel NewModel(string data)
    {
        var model = new MainWindowViewModel(new Info(),
            ContextMenuServiceProxy.Make<IQueryService>((method, _) => method.Name switch
            {
                nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new ProjectsResult { Projects = [] }),
                _ => throw new NotSupportedException(method.Name)
            }),
            ContextMenuServiceProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            ContextMenuServiceProxy.Make<IAdminService>((method, _) => method.Name switch
            {
                nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new TeamsResult { Teams = [] }),
                _ => throw new NotSupportedException(method.Name)
            }),
            ContextMenuServiceProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)),
            new AvatarStore(data));
        SyntheticShellData.AttachTo(model);
        model.Settings.IsMaterialEnabled = false;
        model.Settings.IsReducedMotion = true;
        model.Settings.Theme = ThemeChoice.Light;
        return model;
    }

    private static void AssertFits(Window window, FrameworkElement scope, string name, string where)
    {
        window.UpdateLayout();
        var element = (FrameworkElement)scope.FindName(name);
        Assert(element.IsVisible && element.ActualWidth > 0, $"{where}: {name} is not shown");
        var content = (FrameworkElement)window.Content;
        var rect = new Rect(element.TranslatePoint(new Point(), content), element.RenderSize);
        Assert(rect.Left >= -0.5 && rect.Top >= -0.5 && rect.Right <= content.ActualWidth + 0.5 && rect.Bottom <= content.ActualHeight + 0.5,
            $"{where}: {name} is clipped ({rect} in {content.ActualWidth:0}×{content.ActualHeight:0})");
    }

    // ---- Helpers ---------------------------------------------------------------------------------------

    private sealed class CapturingChannel : IMessageChannel
    {
        public List<MessageItemViewModel> Sent { get; } = [];

        /// <summary>What each send carried at the moment it went out (the message drops its bytes once stored).</summary>
        public List<IReadOnlyList<OutgoingAttachment>> Carried { get; } = [];

        public Task<SendOutcome> SendAsync(MessageItemViewModel message)
        {
            Sent.Add(message);
            Carried.Add(message.Outgoing);
            return Task.FromResult(new SendOutcome(SendState.Received));
        }
    }

    private sealed class Info : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new("Code Party", "1.0");
    }

    private static void RaiseDrag(UIElement target, RoutedEvent routed, IDataObject data)
    {
        // DragEventArgs has no public constructor; build the same args OLE drag-and-drop would deliver.
        var args = (DragEventArgs)Activator.CreateInstance(typeof(DragEventArgs), BindingFlags.NonPublic | BindingFlags.Instance, null,
            [data, DragDropKeyStates.LeftMouseButton, DragDropEffects.Copy | DragDropEffects.Move, target, new Point(20, 20)], null)!;
        args.RoutedEvent = routed;
        target.RaiseEvent(args);
    }

    private static void RaiseKey(UIElement target, Key key)
    {
        var source = PresentationSource.FromVisual((Visual)target)!;
        target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
    }

    private static List<FrameworkElement> Containers(ItemsControl items) =>
        Enumerable.Range(0, items.Items.Count).Select(index => (FrameworkElement)items.ItemContainerGenerator.ContainerFromIndex(index)).ToList();

    /// <summary>
    /// 2026-11-07 user: “我看好友不知道怎么@我，给设置加个新东西，怎么让好友称呼我，这样就能让好友@我了”: a friend's “@称呼”
    /// is highlighted like a mention and marked “提及你”, the user's own message and other names are not, and only a friend's
    /// new message raises the notification event. Unset → “@用户”. The settings page applies the Hub's rules before saving.
    /// </summary>
    private static void CheckUserCallName(string? screenshots)
    {
        Assert(MentionText.SelfName(null) == "用户" && MentionText.SelfName("  阿青 ") == "阿青"
            && MentionText.MentionsSelf("@阿青 看一下", "阿青") && MentionText.MentionsSelf("麻烦 @用户 确认", null)
            && !MentionText.MentionsSelf("a@阿青", "阿青") && !MentionText.MentionsSelf("没有提及", "阿青"), "the user's @name is not recognised by the friends' mention rule");
        Assert(UserProfileViewModel.Validate(null) is null && UserProfileViewModel.Validate("阿青") is null
            && UserProfileViewModel.Validate(new string('名', 25)) is not null && UserProfileViewModel.Validate("@阿青") is not null
            && UserProfileViewModel.Validate("阿\n青") is not null && UserProfileViewModel.Normalize("  ") is null,
            "the call name rules differ from the Hub's (≤ 24, no @, no line breaks; blank clears)");

        var friend = new MemberViewModel("合成好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []) { AgentId = Guid.NewGuid() };
        var group = new GroupViewModel("合成称呼群", "称呼检查", [Colors.CadetBlue, Colors.SteelBlue], [friend], new CapturingChannel());
        group.SetUserCallName(" 阿青 ");
        Assert(group.UserCallName == "阿青" && group.UserSelfName == "阿青", "the group did not keep the trimmed call name");
        var mentioning = new MessageItemViewModel(friend, "@阿青 这一步需要你在实机上确认。", DateTimeOffset.Now);
        var other = new MessageItemViewModel(friend, "我先继续推进，@合成好友 自己记一下。", DateTimeOffset.Now);
        var mine = new MessageItemViewModel(null, "@阿青 是我自己写的。", DateTimeOffset.Now);
        group.Append(mentioning);
        group.Append(other);
        group.Append(mine);
        var raised = new List<MessageItemViewModel>();
        group.UserMentioned += raised.Add;
        foreach (var message in new[] { mentioning, other, mine }) group.NoteIncoming(message);
        Assert(raised.Count == 1 && ReferenceEquals(raised[0], mentioning), "the mention event fired for the wrong messages");

        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Content = chat, Width = 760, Height = 620, ShowActivated = false, ShowInTaskbar = false, Title = "Synthetic call name check" };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        try
        {
            Drain();
            var history = (ChatHistoryHost)chat.FindName("MessageHistory");
            ChatSwitchCoverChecks.WaitReady(history);
            ListBoxItem Row(MessageItemViewModel message)
            {
                var list = history.ActiveList!;
                object item = list.Items.Contains(message)
                    ? message
                    : list.Items.OfType<FriendActivityBubbleViewModel>().Single(b => ReferenceEquals(b.CurrentMessage, message));
                return (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(item);
            }
            bool Chip(MessageItemViewModel message) => Descendants<Border>(Row(message)).Any(border => border.Name == "MentionsYou" && border.IsVisible);
            Assert(Chip(mentioning) && !Chip(other) && !Chip(mine), "“提及你” is not shown exactly on the friend's message that writes @称呼");
            var body = Descendants<SelectableMessage>(Row(mentioning)).Single(message => message.Name == "BodyText");
            WaitFor(() => body.Document.Blocks.OfType<System.Windows.Documents.Paragraph>().SelectMany(paragraph => paragraph.Inlines)
                .OfType<System.Windows.Documents.Run>().Any(run => run.Text == "@阿青" && run.FontWeight == FontWeights.SemiBold));
            Save(window, screenshots, "user-call-name-mention.png");
            group.SetUserCallName(null);
            Drain();
            Assert(!Chip(mentioning), "clearing the call name kept “提及你” on @old-name");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: user call name (self @name rule, settings validation, “提及你” only on a friend's @称呼, mention highlight, notification event only for friends)");
    }

    private static Button Card(ItemsControl items, int index) => Descendants<Button>(Containers(items)[index]).Single(button => button.Name == "Card");

    private static bool IsInside(FrameworkElement inner, FrameworkElement outer)
    {
        var rect = new Rect(inner.TranslatePoint(new Point(), outer), inner.RenderSize);
        return rect.Left >= -0.5 && rect.Top >= -0.5 && rect.Right <= outer.ActualWidth + 0.5 && rect.Bottom <= outer.ActualHeight + 0.5;
    }

    private static byte[] Picture(Color background, Color accent, bool jpeg = false)
    {
        var bitmap = Bitmap(background, accent);
        BitmapEncoder encoder = jpeg ? new JpegBitmapEncoder { QualityLevel = 90 } : new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static BitmapSource Bitmap(Color background, Color? accent = null)
    {
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(new SolidColorBrush(background), null, new Rect(0, 0, 320, 200));
            drawing.DrawEllipse(new SolidColorBrush(accent ?? Colors.White), null, new Point(220, 90), 60, 60);
            drawing.DrawRectangle(new SolidColorBrush(Colors.White), null, new Rect(24, 140, 140, 28));
        }

        var bitmap = new RenderTargetBitmap(320, 200, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T value) yield return value;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static T Pump<T>(Task<T> task)
    {
        var frame = new DispatcherFrame();
        task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        return task.GetAwaiter().GetResult();
    }

    private static void WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }

        Drain();
    }

    private static void Settle(TimeSpan duration)
    {
        var until = DateTime.UtcNow + duration;
        WaitFor(() => DateTime.UtcNow >= until);
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Save(Window window, string? folder, string name)
    {
        if (folder is null) return;
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(folder, name));
        encoder.Save(stream);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
