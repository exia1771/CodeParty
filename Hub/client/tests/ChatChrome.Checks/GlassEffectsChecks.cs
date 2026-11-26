using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Controls;

/// <summary>
/// 2026-11-09 Exia: the session-card crystal badge and the switchable see-through glass. Checks the palette tokens,
/// that toggling see-through flips the DWM frame / window background and back, and exports badge shots.
/// The blurred content behind the window is composed by DWM and cannot be captured here; it needs a desktop look.
/// Mutates application resources, so it runs only with --glass-only.
/// </summary>
internal static class GlassEffectsChecks
{
    private const string ThemeFolder = "pack://application:,,,/HarnessHub.Client;component/Themes/";

    private static readonly string[] SeeThroughKeys =
    [
        "Brush.Backdrop.SeeThrough", "Brush.Glass.Fill.SeeThrough", "Brush.Chat.Base.SeeThrough", "Brush.Aurora.SeeThrough",
        "Brush.Bubble.Other.SeeThrough", "Brush.Composer.Fill.SeeThrough",
        "Brush.Card.Rim.SeeThrough", "Brush.Card.Sheen.SeeThrough", "Brush.Card.Underlay.SeeThrough"
    ];

    private static readonly string[] CommonKeys =
    [
        "Brush.Badge.Fill", "Brush.Badge.Glyph", "Effect.BadgeGlow", "Brush.Card.Rim", "Brush.Card.Sheen", "Brush.Card.Underlay",
        "Brush.Chat.Base", "Brush.Composer.Fill",
        "Brush.Liquid.Panel", "Brush.Liquid.Floating", "Brush.Liquid.Rim", "Brush.Liquid.InnerRim",
        "Brush.Liquid.Sheen", "Brush.Liquid.Lens", "Brush.Liquid.Caustic", "Brush.Liquid.Solid",
        "Brush.Liquid.Row", "Brush.Liquid.RowRim", "Brush.Liquid.RowSheen", "Brush.Liquid.RowSlab", "Brush.Liquid.RowEdge",
        "Brush.Liquid.Track", "Brush.Liquid.Gloss"
    ];

    public static void Run(string? screenshots)
    {
        CheckPalettes();
        CheckBadge(screenshots);
        CheckScopedTooltip(screenshots);
        CheckToggle();
        CheckSurfaceModes(screenshots);
        Console.WriteLine("PASS: glass tokens in every palette (see-through layers translucent, high contrast without glow), crystal badge renders in light / dark / high contrast, see-through toggles the DWM frame, window background and resources and restores them");
    }

    private static void CheckPalettes()
    {
        foreach (var name in new[] { "Light", "Dark", "HighContrast" })
        {
            var palette = new ResourceDictionary { Source = new Uri(ThemeFolder + $"Palette.{name}.xaml") };
            foreach (var key in CommonKeys)
            {
                Assert(palette.Contains(key), $"{name} palette lacks {key}");
            }

            if (name == "HighContrast")
            {
                Assert(((System.Windows.Media.Effects.DropShadowEffect)palette["Effect.BadgeGlow"]).Opacity == 0, "high contrast badge still glows");
                Assert(new[] { "Brush.Liquid.Sheen", "Brush.Liquid.Lens", "Brush.Liquid.Caustic", "Brush.Liquid.InnerRim",
                        "Brush.Liquid.RowSheen", "Brush.Liquid.RowSlab", "Brush.Liquid.RowEdge", "Brush.Liquid.Gloss" }
                    .All(key => palette[key] is SolidColorBrush { Color.A: 0 }), "high contrast liquid surfaces still draw optical highlights");
                continue;
            }

            Assert(new[] { "Brush.Liquid.Panel", "Brush.Liquid.Floating", "Brush.Liquid.Rim" }
                .All(key => palette[key] is SolidColorBrush { Color.A: 0xFF }), "ordinary palette still has a glass fill or rim");
            Assert(new[] { "Brush.Liquid.Sheen", "Brush.Liquid.Lens", "Brush.Liquid.Caustic", "Brush.Liquid.InnerRim", "Brush.Work.Sheen", "Brush.Work.Bevel" }
                .All(key => palette[key] is SolidColorBrush { Color.A: 0 }), "ordinary palette still has optical highlights");
            // 2026-11-10 third round: rows and progress tracks. Ordinary mode keeps the old flat look (rows that had no border
            // still have none: slab / edge / gloss are transparent); see-through rows are brighter and more solid than the panel
            // around them and end in a visible hairline, so neighbouring rows stay distinguishable.
            Assert(new[] { "Brush.Liquid.Row", "Brush.Liquid.RowRim", "Brush.Liquid.Track" }.All(key => palette[key] is SolidColorBrush { Color.A: 0xFF })
                && new[] { "Brush.Liquid.RowSheen", "Brush.Liquid.RowSlab", "Brush.Liquid.RowEdge", "Brush.Liquid.Gloss" }.All(key => palette[key] is SolidColorBrush { Color.A: 0 }),
                "ordinary rows or tracks gained glass paint");
            var rowFill = (LinearGradientBrush)palette["Brush.Liquid.Row.SeeThrough"];
            var panelFill = (LinearGradientBrush)palette["Brush.Liquid.Panel.SeeThrough"];
            Assert(rowFill.GradientStops.All(stop => stop.Color.A >= 0xD0) && rowFill.GradientStops.Min(stop => stop.Color.A) > panelFill.GradientStops.Max(stop => stop.Color.A),
                $"{name} see-through rows are not more solid than their panel");
            Assert(panelFill.GradientStops.All(stop => stop.Color.A is >= 0x80 and <= 0xC8), $"{name} see-through panel is either opaque grey or unreadably thin");
            Assert(((LinearGradientBrush)palette["Brush.Liquid.RowEdge.SeeThrough"]).GradientStops.Last().Color.A >= 0x80,
                $"{name} see-through rows lost the hairline that separates them");
            Assert(palette["Brush.Liquid.Floating.SeeThrough"] is LinearGradientBrush floating
                && floating.GradientStops.All(stop => stop.Color.A == 0xFF), "a liquid popup has lost its opaque reading base");
            if (name == "Dark")
            {
                Assert(((LinearGradientBrush)palette["Brush.Liquid.Panel.SeeThrough"]).GradientStops.All(stop =>
                    Math.Max(stop.Color.R, Math.Max(stop.Color.G, stop.Color.B)) - Math.Min(stop.Color.R, Math.Min(stop.Color.G, stop.Color.B)) <= 16),
                    "the liquid panel replaced the neutral dark theme with the reference's blue/purple palette");
            }

            foreach (var key in SeeThroughKeys)
            {
                Assert(palette.Contains(key), $"{name} palette lacks {key}");
            }

            // 2026-11-09 second round ("肉眼几乎看不出来"): large surfaces keep only a thin haze so the blur is obvious…
            foreach (var key in new[] { "Brush.Backdrop.SeeThrough", "Brush.Glass.Fill.SeeThrough", "Brush.Chat.Base.SeeThrough" })
            {
                var alpha = ((SolidColorBrush)palette[key]).Color.A;
                Assert(alpha is > 0 and <= 0x40, $"{name} {key} alpha {alpha:X2} hides the acrylic");
            }
            var aurora = (LinearGradientBrush)palette["Brush.Aurora.SeeThrough"];
            Assert(aurora.GradientStops.All(stop => stop.Color.A is > 0 and <= 0x50), $"{name} see-through aurora hides the acrylic");
            // …while message bubbles and the composer stay solid enough to read.
            foreach (var key in new[] { "Brush.Bubble.Other.SeeThrough", "Brush.Composer.Fill.SeeThrough" })
            {
                var alpha = ((SolidColorBrush)palette[key]).Color.A;
                Assert(alpha is >= 0xB0 and < 0xFF, $"{name} {key} alpha {alpha:X2} is not a readable frosted surface");
            }
        }
    }

    private static void CheckBadge(string? screenshots)
    {
        foreach (var name in new[] { "Light", "Dark", "HighContrast" })
        {
            var resources = new ResourceDictionary { Source = new Uri(ThemeFolder + $"Palette.{name}.xaml") };
            var badge = new CrystalBadge { Width = 24, Height = 24, Margin = new Thickness(10) };
            var host = new Border { Child = badge, Resources = resources, Padding = new Thickness(6) };
            host.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.Card");
            var window = new Window { Content = host, SizeToContent = SizeToContent.WidthAndHeight, ShowActivated = false, ShowInTaskbar = false, Title = "HarnessHub synthetic badge" };
            window.Show();
            Drain();
            try
            {
                Assert(badge.ActualWidth == 24 && badge.Fill is not null && badge.Glyph is not null, $"{name} badge did not pick up its palette brushes");
                Assert(name == "HighContrast" ? badge.Sheen.A == 0 : badge.Sheen.A > 0, $"{name} badge gloss does not follow the palette");
                badge.Sweep = 0.5;
                Save(host, screenshots, $"crystal-badge-{name.ToLowerInvariant()}-sweep.png");
                badge.Sweep = -1;
                badge.Twinkle = 1;
                Save(host, screenshots, $"crystal-badge-{name.ToLowerInvariant()}.png");
            }
            finally
            {
                window.Close();
            }
        }
    }

    /// <summary>
    /// 2026-11-09 Exia: hovering a picture in "我" bubble showed an empty white box. The bubble scopes Brush.Text to
    /// white (Palette.Mine) and the tooltip looked its text color up through the bubble, so white text sat on the
    /// white tip background. Tooltips now use Brush.Tip.Text, which no scoped palette overrides.
    /// </summary>
    private static void CheckScopedTooltip(string? screenshots)
    {
        var tip = new ToolTip { Content = "示例图片.png · 1200 × 800 · 96 KB\nC:\\示例\\示例图片.png\n点击用默认程序打开" };
        var button = new Button { Content = "图片", Width = 120, Height = 60, ToolTip = tip };
        var probe = new TextBlock { Text = "正文" };
        probe.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
        var bubble = new StackPanel { Children = { probe, button }, Margin = new Thickness(20) };
        HarnessHub.Client.Behaviors.ScopedPalette.SetKey(bubble, "Palette.Mine");
        // The app's tooltip style lives in Implicit.xaml, which AppearanceManager appends at run time; the check host only
        // loads Theme.xaml, so add it here for the duration of the check.
        var implicitStyles = new ResourceDictionary { Source = new Uri(ThemeFolder + "Implicit.xaml") };
        Application.Current.Resources.MergedDictionaries.Add(implicitStyles);
        var window = new Window { Content = bubble, Width = 260, Height = 200, ShowActivated = false, ShowInTaskbar = false, Title = "HarnessHub synthetic scoped tooltip" };
        window.Show();
        Drain();
        try
        {
            Assert(tip.Style is not null || tip.TryFindResource(typeof(ToolTip)) is Style, "the app tooltip style is not in effect");
            var scopedText = ((SolidColorBrush)probe.Foreground).Color;
            var tipText = (SolidColorBrush)Application.Current.FindResource("Brush.Tip.Text");
            Assert(scopedText != tipText.Color, "the synthetic bubble did not apply the Mine palette, so the check proves nothing");
            tip.PlacementTarget = button;
            tip.IsOpen = true;
            Drain();
            Assert(Descendants<LiquidBorder>(tip).Any(), "a tooltip did not use the liquid shell");
            Assert(tip.Foreground is SolidColorBrush foreground && foreground.Color == tipText.Color
                && tip.Background is SolidColorBrush background && background.Color != foreground.Color,
                $"a tooltip inside the filled bubble still takes the bubble's text color (blank box on hover): text {tip.Foreground}, background {tip.Background}, expected {tipText.Color}");
            if (tip.Content is string && Descendants<TextBlock>(tip).FirstOrDefault() is { } text)
            {
                Assert(((SolidColorBrush)text.Foreground).Color == tipText.Color, "tooltip text does not inherit the tip text color");
            }
            Save(tip, screenshots, "scoped-tooltip.png");
            tip.IsOpen = false;
        }
        finally
        {
            window.Close();
            Application.Current.Resources.MergedDictionaries.Remove(implicitStyles);
        }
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

    private static void CheckToggle()
    {
        var root = new Grid();
        var window = new Window { Content = root, Width = 420, Height = 300, ShowActivated = false, ShowInTaskbar = false, Title = "HarnessHub synthetic see-through" };
        WindowChrome.SetWindowChrome(window, new WindowChrome { CaptionHeight = 0, GlassFrameThickness = new Thickness(0, 0, 0, 1), UseAeroCaptionButtons = false });
        var appearance = new AppearanceManager(window);
        var secondary = new Window { Width = 400, Height = 300, ShowActivated = false, ShowInTaskbar = false, Title = "HarnessHub synthetic secondary glass" };
        secondary.SetResourceReference(FrameworkElement.StyleProperty, "HubWindow");
        secondary.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        Drain();
        try
        {
            appearance.Apply(ThemeChoice.Light, materialRequested: true, seeThroughRequested: false);
            Drain();
            Assert(!appearance.SeeThroughActive && WindowChrome.GetWindowChrome(window).GlassFrameThickness == new Thickness(0, 0, 0, 1),
                "see-through off still extends the DWM frame");
            var opaqueAurora = (Brush)Application.Current.FindResource("Brush.Aurora");

            appearance.Apply(ThemeChoice.Light, materialRequested: true, seeThroughRequested: true);
            secondary.Show();
            Drain();
            if (appearance.SeeThroughActive)
            {
                Assert(WindowChrome.GetWindowChrome(window) is { GlassFrameThickness: { Left: -1, Top: -1, Right: -1, Bottom: -1 }, UseAeroCaptionButtons: true },
                    "see-through did not extend the DWM frame over the window or does not hand the caption buttons to DWM");
                Assert(window.Background is SolidColorBrush { Color.A: 0 }, "see-through window background still paints over the acrylic");
                Assert(WindowChrome.GetWindowChrome(secondary).GlassFrameThickness == new Thickness(-1)
                    && secondary.Background is SolidColorBrush { Color.A: 0 }
                    && secondary.Template.FindName("WindowCaptionButtons", secondary) is FrameworkElement { IsVisible: false }
                    && secondary.Template.FindName("WindowSurface", secondary) is Border { Background: SolidColorBrush { Color.A: <= 0x40 } },
                    "a newly opened secondary window did not join the acrylic or duplicated caption buttons");
                Assert(Application.Current.FindResource("Brush.Aurora") is LinearGradientBrush aurora && aurora.GradientStops.All(stop => stop.Color.A < 0xFF),
                    "see-through did not swap the reading aurora for the translucent one");
                Assert(new[] { "Brush.Glass.Fill", "Brush.Chat.Base" }.All(key => Application.Current.FindResource(key) is SolidColorBrush { Color.A: <= 0x40 }),
                    "see-through left the docked panes or the conversation opaque");
                // Quick settings floats over the conversation: it must stay a solid card (Exia: "快捷设置直接纯透明了").
                var settings = new HarnessHub.Client.Views.Shell.SettingsView();
                root.Children.Add(settings);
                Drain();
                Assert(settings.Content is GlassCard { Background: SolidColorBrush { Color.A: 0xFF } },
                    "quick settings turned see-through with the docked panes");
                root.Children.Remove(settings);
            }
            else
            {
                // Transparency off / older Windows on this machine: the request must leave everything solid.
                Console.WriteLine("NOTE: see-through not available on this machine (transparency off or Windows < 22H2); checked the fallback only");
                Assert(WindowChrome.GetWindowChrome(window).GlassFrameThickness == new Thickness(0, 0, 0, 1), "unavailable see-through changed the frame");
            }

            // Requires the glass material: turning that off wins even with see-through requested.
            appearance.Apply(ThemeChoice.Light, materialRequested: false, seeThroughRequested: true);
            Drain();
            Assert(!appearance.SeeThroughActive && WindowChrome.GetWindowChrome(window).GlassFrameThickness == new Thickness(0, 0, 0, 1),
                "see-through stayed on with the glass material off");
            Assert(Application.Current.FindResource("Brush.Liquid.Panel") is SolidColorBrush { Color.A: 0xFF }
                && Application.Current.FindResource("Brush.Liquid.Sheen") is SolidColorBrush { Color.A: 0 }
                && Application.Current.FindResource("Brush.Liquid.Caustic") is SolidColorBrush { Color.A: 0 },
                "disabled material did not remove liquid highlights and restore a solid base");
            Assert(WindowChrome.GetWindowChrome(secondary) is { UseAeroCaptionButtons: false, GlassFrameThickness.Bottom: 1 }
                && secondary.Background is SolidColorBrush { Color.A: 0xFF }
                && secondary.Template.FindName("WindowCaptionButtons", secondary) is FrameworkElement { IsVisible: true },
                "an already open secondary window did not restore its solid surface and custom caption");

            appearance.Apply(ThemeChoice.Light, materialRequested: true, seeThroughRequested: false);
            Drain();
            Assert(ReferenceEquals(Application.Current.FindResource("Brush.Aurora"), opaqueAurora)
                && WindowChrome.GetWindowChrome(window) is { GlassFrameThickness: { Left: 0, Top: 0, Right: 0, Bottom: 1 }, UseAeroCaptionButtons: false }
                && window.Background is SolidColorBrush { Color.A: > 0 },
                "turning see-through off did not restore the solid frame, background and resources");
        }
        finally
        {
            secondary.Close();
            window.Close();
        }
    }

    private static void CheckSurfaceModes(string? screenshots)
    {
        var usage = new UsageBar { Width = 240, Height = 24, InputShare = .7, CacheReadShare = .25 };
        var context = new ContextBar { Width = 240, Height = 20, FirstShare = .6 };
        var row = new LiquidBorder { Padding = new Thickness(12), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Child = new StackPanel { Children = { usage, context } } };
        row.SetResourceReference(Border.BackgroundProperty, "Brush.Liquid.Panel");
        row.SetResourceReference(Border.BorderBrushProperty, "Brush.Liquid.Rim");
        var floating = new LiquidBorder { Padding = new Thickness(12), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Child = row };
        floating.SetResourceReference(Border.BackgroundProperty, "Brush.Liquid.Floating");
        floating.SetResourceReference(Border.BorderBrushProperty, "Brush.Liquid.Rim");
        var window = new Window { Content = floating, Width = 320, Height = 160, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic surface modes" };
        var appearance = new AppearanceManager(window);
        window.Show();
        try
        {
            foreach (var theme in new[] { ThemeChoice.Light, ThemeChoice.Dark })
            {
                appearance.Apply(theme, materialRequested: true, seeThroughRequested: false);
                Drain();
                CheckFlat();
                var flatUsage = Pixels(usage);
                var flatContext = Pixels(context);
                var flatRow = Pixels(row);
                Save(floating, screenshots, $"ordinary-surfaces-{theme}.png");

                appearance.Apply(theme, materialRequested: true, seeThroughRequested: true);
                Drain();
                if (appearance.SeeThroughActive)
                {
                    Assert(row.Background is LinearGradientBrush && row.BorderBrush is LinearGradientBrush
                        && row.Sheen is LinearGradientBrush && row.InnerRim is LinearGradientBrush,
                        "an existing row did not acquire the opt-in glass brushes");
                    Assert(Application.Current.FindResource("Brush.Work.Bevel") is LinearGradientBrush
                        && Application.Current.FindResource("Brush.Work.Sheen") is LinearGradientBrush,
                        "see-through did not enable task-row bevel and sheen");
                    Assert(!flatUsage.SequenceEqual(Pixels(usage)),
                        "existing usage bar did not repaint its glass rim when see-through was enabled");
                    Assert(!flatContext.SequenceEqual(Pixels(context)),
                        "existing context bar did not repaint its glass rim when see-through was enabled");
                    Save(floating, screenshots, $"glass-surfaces-{theme}.png");
                }
                else CheckFlat();

                appearance.Apply(theme, materialRequested: true, seeThroughRequested: false);
                Drain();
                CheckFlat();
                Assert(flatUsage.SequenceEqual(Pixels(usage)) && flatContext.SequenceEqual(Pixels(context))
                    && flatRow.SequenceEqual(Pixels(row)), "turning see-through off did not restore existing rows and metric bars pixel for pixel");

                appearance.Apply(theme, materialRequested: false, seeThroughRequested: true);
                Drain();
                CheckFlat();
                Assert(flatUsage.SequenceEqual(Pixels(usage)) && flatContext.SequenceEqual(Pixels(context)),
                    "disabling materials left glass metric rims behind");
            }
            Console.WriteLine("PASS: light/dark ordinary rows and popups are opaque with one flat border; see-through toggles existing surface paint and metric rims and restores their pixels");
        }
        finally { window.Close(); }

        void CheckFlat()
        {
            Assert(row.Background is SolidColorBrush { Color.A: 0xFF }
                && floating.Background is SolidColorBrush { Color.A: 0xFF }
                && row.BorderBrush is SolidColorBrush { Color.A: 0xFF }, "see-through off left a translucent or gradient row/popup");
            Assert(new[] { row.Sheen, row.Caustic, row.Lens, row.InnerRim, floating.Sheen, floating.Caustic, floating.Lens, floating.InnerRim }
                .All(brush => brush is SolidColorBrush { Color.A: 0 }), "see-through off left optical highlights on an existing surface");
            Assert(new[] { "Brush.Work.Bevel", "Brush.Work.Sheen" }
                .All(key => Application.Current.FindResource(key) is SolidColorBrush { Color.A: 0 }),
                "see-through off left bevel or hover sheen on task rows and helper cards");
        }
    }

    private static byte[] Pixels(FrameworkElement view)
    {
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(view.ActualWidth), (int)Math.Ceiling(view.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
            drawing.DrawRectangle(new VisualBrush(view), null, new Rect(view.RenderSize));
        bitmap.Render(visual);
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        return pixels;
    }

    private static void Save(FrameworkElement view, string? directory, string name)
    {
        if (directory is null) return;
        view.UpdateLayout();
        const double scale = 4;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(view.ActualWidth * scale), (int)Math.Ceiling(view.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, name));
        encoder.Save(stream);
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
