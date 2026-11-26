using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;

internal static class UserHtmlSampleChecks
{
    private const string Source = """
        ① 内联样式 / 文字颜色

        <span style="color:#1e90ff">蓝色 span</span>｜<span style="color:red;font-weight:bold">红色加粗 span</span>｜<font color="green">font 绿色</font>｜<mark>高亮 mark</mark>

        <b>加粗 b</b>　<i>斜体 i</i>　<u>下划线 u</u>　<s>删除线 s</s>　<sup>上标 sup</sup>　<sub>下标 sub</sub>　<code>行内 code</code>　<kbd>Ctrl+C</kbd>　<small>小字</small>　<big>大字</big>

        <span style="background-color:#ffe066;padding:2px 6px;border-radius:4px">黄底的 span（测 padding / border-radius）</span>

        第一行<br>第二行（用 br 换行）<br><br>空了一行

        <div align="center"><b>居中的 div</b></div>

        <p style="color:gray">带 style 的 p 段落</p>

        <a href="https://example.com">HTML a 链接</a>

        这是测试代码
        """;

    private const string YellowText = "黄底的 span（测 padding / border-radius）";

    public static async Task RunAsync()
    {
        foreach (var width in new[] { 680d, 340d, 240d })
        {
            var message = new SelectableMessage();
            RichText.SetText(message, Source);
            var window = Show(message, width, 860);
            try
            {
                await UntilAsync(() => Text(message.Document).Contains("这是测试代码", StringComparison.Ordinal), "user HTML sample did not render its final text");
                CheckSample(message);
                Save(window, width == 680 ? "user-html-sample-light.png" : width == 340 ? "user-html-sample-narrow.png" : "user-html-sample-wrapped.png");
                var yellow = RunFor(message, YellowText);
                message.Selection.Select(yellow.ContentStart, yellow.ContentEnd);
                var selected = message.Selection.Text;
                Assert(selected.Contains(YellowText, StringComparison.Ordinal) && ApplicationCommands.Copy.CanExecute(null, message),
                    "padded HTML span no longer contains selectable native document text");
                message.Selection.Select(RunFor(message, "行内 code").ContentStart, yellow.ContentEnd);
                selected = message.Selection.Text;
                Assert(selected.Contains("行内 code", StringComparison.Ordinal) && selected.Contains("Ctrl+C", StringComparison.Ordinal) &&
                    selected.Contains(YellowText, StringComparison.Ordinal) && !selected.Contains("InlineMessageSpacer", StringComparison.Ordinal),
                    "selection across code, keycap and padded span lost native text or copied a layout type name");
                RichText.SetMentionBrushKey(message, "Brush.Bubble.MineMention");
                await Task.Delay(180);
                Assert(message.Selection.Text == selected && RichText.GetText(message) == Source,
                    "redrawing the padded user sample changed selection or original source");
                message.Selection.Select(message.Document.ContentStart, message.Document.ContentStart);
                if (width != 680) continue;
                var dark = new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Palette.Dark.xaml")
                };
                Application.Current.Resources.MergedDictionaries.Add(dark);
                try { window.UpdateLayout(); CheckSample(message); Save(window, "user-html-sample-dark.png"); }
                finally { Application.Current.Resources.MergedDictionaries.Remove(dark); }
            }
            finally { window.Close(); }
        }
        await CheckStandaloneCenterAsync();
        Console.WriteLine("PASS: exact user HTML sample, literal colors, font styles/sizes, mark/kbd, selectable inline padding/radius, double br, alignment and narrow/dark redraw");
    }

    private static void CheckSample(SelectableMessage message)
    {
        var plain = Text(message.Document);
        Assert(RichText.GetText(message) == Source && plain.Contains("① 内联样式 / 文字颜色", StringComparison.Ordinal),
            "user sample source or original heading was changed");
        Assert(ColorOf(RunFor(message, "蓝色 span").Foreground) == Color.FromRgb(0x1e, 0x90, 0xff), "sample blue span color failed");
        var red = RunFor(message, "红色加粗 span");
        Assert(ColorOf(red.Foreground) == Colors.Red && red.FontWeight.ToOpenTypeWeight() >= 700,
            "sample inline font-weight or red color failed");
        Assert(ColorOf(RunFor(message, "font 绿色").Foreground) == Colors.Green, "legacy font color failed");
        Assert(ColorOf(RunFor(message, "带 style 的 p 段落").Foreground) == Colors.Gray, "paragraph inline color failed");
        Assert(RunFor(message, "加粗 b").FontWeight.ToOpenTypeWeight() >= 700 &&
            RunFor(message, "斜体 i").FontStyle == FontStyles.Italic, "sample b/i formatting failed");
        Assert(HasDecoration(RunFor(message, "下划线 u"), TextDecorationLocation.Underline) &&
            HasDecoration(RunFor(message, "删除线 s"), TextDecorationLocation.Strikethrough), "sample u/s formatting failed");
        Assert(HasBaseline(RunFor(message, "上标 sup"), BaselineAlignment.Superscript) &&
            HasBaseline(RunFor(message, "下标 sub"), BaselineAlignment.Subscript), "sample superscript/subscript failed");
        var normal = RunFor(message, "加粗 b").FontSize;
        Assert(RunFor(message, "小字").FontSize < normal && RunFor(message, "大字").FontSize > normal,
            "small/normal/big font-size order was not preserved");
        var code = RunFor(message, "行内 code");
        var keyboard = RunFor(message, "Ctrl+C");
        Assert(code.FontFamily.Source.Contains("Consolas", StringComparison.OrdinalIgnoreCase) &&
            keyboard.FontFamily.Source.Contains("Consolas", StringComparison.OrdinalIgnoreCase), "code/kbd lost native monospace typography");
        Assert(EffectiveBackground(code) is not null, "inline code lost its native theme background");
        var keyBox = InlineBoxFor(keyboard);
        Assert(keyboard.FontWeight.ToOpenTypeWeight() >= 600 && keyBox is not null &&
            Property(keyBox, "IsKeyboardKey") is true &&
            Property(keyBox, "Padding") is Thickness keyPadding && keyPadding.Left > 0 && keyPadding.Top > 0 &&
            Property(keyBox, "CornerRadius") is double keyRadius && keyRadius > 0,
            "kbd lost its native semibold keyboard-key padding/radius metadata");
        Assert(ColorOf(EffectiveBackground(RunFor(message, "高亮 mark"))) == Colors.Yellow, "mark did not receive a yellow highlight");

        var yellow = RunFor(message, YellowText);
        Assert(ColorOf(yellow.Foreground) == Colors.Black, "opaque yellow fill inherited unreadable default text in this theme");
        Assert(ColorOf(Property(InlineBoxFor(yellow), "Background") as Brush) == Color.FromRgb(0xff, 0xe0, 0x66),
            "sample padded span lost its literal yellow box background");
        CheckInlineBox(yellow);
        Assert(Content(message.Document).OfType<InlineUIContainer>().All(container => container.Child is not TextBlock and not TextBox and not RichTextBox),
            "padded sample replaced selectable text with a separate visual text control");
        var breaks = Content(message.Document).OfType<Paragraph>().Single(paragraph => Text(paragraph).Contains("第二行（用 br 换行）", StringComparison.Ordinal));
        Assert(breaks.Inlines.OfType<LineBreak>().Count() >= 3 &&
            (Text(breaks).Contains("第二行（用 br 换行）\r\n\r\n空了一行", StringComparison.Ordinal) ||
                Text(breaks).Contains("第二行（用 br 换行）\n\n空了一行", StringComparison.Ordinal)), "double br did not retain the blank line");
        var centered = Content(message.Document).OfType<Paragraph>().Single(paragraph => Text(paragraph).Contains("居中的 div", StringComparison.Ordinal));
        Assert(centered.TextAlignment == TextAlignment.Center, "div alignment was not inherited by its native paragraph");
        Assert(Content(message.Document).OfType<Hyperlink>().Any(link => Text(link).Contains("HTML a 链接", StringComparison.Ordinal)),
            "sample safe HTML link disappeared");
        Assert(double.IsFinite(message.ActualWidth) && message.ActualWidth <= 660,
            "user sample escaped its finite message viewport");
    }

    private static void CheckInlineBox(Run text)
    {
        var box = InlineBoxFor(text);
        Assert(box is not null, "sample padding/radius was ignored instead of creating a selectable native inline box");
        var padding = Property(box, "Padding");
        var radius = Property(box, "CornerRadius");
        Assert(padding is Thickness thickness && thickness == new Thickness(6, 2, 6, 2), "sample CSS padding 2px 6px was not mapped exactly");
        Assert(radius is double number && number == 4, "sample CSS border-radius 4px was not mapped exactly");
    }

    private static object? InlineBoxFor(Run text)
    {
        var getter = typeof(RichText).GetMethod("GetInlineBox", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("selectable HTML inline box API is missing");
        object? box = null;
        for (DependencyObject? current = text; current is TextElement element && box is null; current = element.Parent)
            if (current is Span) box = getter.Invoke(null, [current]);
        return box;
    }

    private static object? Property(object? owner, string property) => owner?.GetType().GetProperty(property)?.GetValue(owner);

    private static async Task CheckStandaloneCenterAsync()
    {
        const string source = "<div align=\"center\"><b>独立居中</b></div>";
        var message = new SelectableMessage();
        RichText.SetText(message, source);
        var window = Show(message, 440, 220);
        try
        {
            await UntilAsync(() => Text(message.Document).Contains("独立居中", StringComparison.Ordinal), "single centered HTML sample did not render");
            var paragraph = Content(message.Document).OfType<Paragraph>().Single();
            var run = RunFor(message, "独立居中");
            var left = run.ContentStart.GetCharacterRect(LogicalDirection.Forward).Left;
            var right = run.ContentEnd.GetCharacterRect(LogicalDirection.Backward).Right;
            Assert(paragraph.TextAlignment == TextAlignment.Center && message.ActualWidth > 300 &&
                Math.Abs((left + right) / 2 - message.ActualWidth / 2) < 12,
                "single centered message shrank to its text width so alignment was not visibly centered");
            Assert(RichText.GetText(message) == source, "center alignment rewrote source");
            RichText.SetText(message, "<h1 style='color:red'>仅标题</h1>");
            await UntilAsync(() => Text(message.Document).Contains("仅标题", StringComparison.Ordinal), "standalone heading did not render");
            RichText.SetText(message, "普通短句");
            await UntilAsync(() => Text(message.Document).Contains("普通短句", StringComparison.Ordinal), "plain recycled paragraph did not render");
            window.UpdateLayout();
            var plain = (Paragraph)message.Document.Blocks.FirstBlock;
            Assert(plain.TextAlignment == TextAlignment.Left && plain.FontSize == message.FontSize && plain.FontWeight == message.FontWeight && message.DesiredSize.Width < 100,
                $"plain reused paragraph retained old style: alignment={plain.TextAlignment}, paragraph_size={plain.FontSize}, control_size={message.FontSize}, paragraph_weight={plain.FontWeight}, control_weight={message.FontWeight}, desired_width={message.DesiredSize.Width}");
        }
        finally { window.Close(); }
    }

    private static Run RunFor(SelectableMessage message, string value) => Content(message.Document).OfType<Run>()
        .FirstOrDefault(run => run.Text.Contains(value, StringComparison.Ordinal))
        ?? throw new InvalidOperationException("missing user sample text: " + value);

    private static Brush? EffectiveBackground(Run run)
    {
        for (DependencyObject? current = run; current is TextElement element; current = element.Parent)
            if (element.Background is { } brush && brush is not SolidColorBrush { Color.A: 0 }) return brush;
        return null;
    }

    private static Color ColorOf(Brush? brush) => brush is SolidColorBrush solid ? solid.Color : Colors.Transparent;

    private static bool HasBaseline(Run run, BaselineAlignment expected)
    {
        for (DependencyObject? current = run; current is TextElement element; current = element.Parent)
            if (element is Inline inline && inline.BaselineAlignment == expected) return true;
        return false;
    }

    private static bool HasDecoration(Run run, TextDecorationLocation expected)
    {
        for (DependencyObject? current = run; current is TextElement element; current = element.Parent)
            if (element is Inline inline && inline.TextDecorations?.Any(decoration => decoration.Location == expected) == true) return true;
        return false;
    }

    private static Window Show(SelectableMessage message, double width, double height)
    {
        var window = new Window
        {
            Width = width, Height = height, ShowActivated = false, ShowInTaskbar = false, Title = "用户原样 HTML 测试",
            Content = new ScrollViewer { Content = message, Padding = new Thickness(10), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.Surface.ReadingSolid");
        window.Show();
        window.UpdateLayout();
        return window;
    }

    private static async Task UntilAsync(Func<bool> ready, string error)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!ready() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert(ready(), error);
    }

    private static string Text(TextElement element) => new TextRange(element.ContentStart, element.ContentEnd).Text;
    private static string Text(FlowDocument document) => new TextRange(document.ContentStart, document.ContentEnd).Text;

    private static IEnumerable<DependencyObject> Content(DependencyObject root)
    {
        yield return root;
        IEnumerable<DependencyObject> children = root switch
        {
            FlowDocument document => document.Blocks.Cast<DependencyObject>(),
            Section section => section.Blocks.Cast<DependencyObject>(),
            Paragraph paragraph => paragraph.Inlines.Cast<DependencyObject>(),
            Span span => span.Inlines.Cast<DependencyObject>(),
            System.Windows.Documents.List list => list.ListItems.Cast<DependencyObject>(),
            ListItem item => item.Blocks.Cast<DependencyObject>(),
            Table table => table.RowGroups.Cast<DependencyObject>(),
            TableRowGroup group => group.Rows.Cast<DependencyObject>(),
            TableRow row => row.Cells.Cast<DependencyObject>(),
            TableCell cell => cell.Blocks.Cast<DependencyObject>(),
            _ => []
        };
        foreach (var child in children)
            foreach (var descendant in Content(child)) yield return descendant;
    }

    private static void Save(Window window, string name)
    {
        var folder = Environment.GetEnvironmentVariable("HARNESSHUB_HTML_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder)) return;
        Directory.CreateDirectory(folder);
        window.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(folder, name));
        encoder.Save(output);
    }

    private static void Assert(bool value, string error)
    {
        if (!value) throw new InvalidOperationException(error);
    }
}
