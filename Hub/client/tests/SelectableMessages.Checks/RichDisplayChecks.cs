using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;

/// <summary>Code highlighting, sanitized SVG, media cards, callouts, details and progress. Fixed fake text only.</summary>
internal static class RichDisplayChecks
{
    public static async Task RunAsync(string folder)
    {
        CheckHighlighter();
        CheckSvgConverter();
        await CheckCodeBlockAsync();
        await CheckSvgMessagesAsync();
        await CheckMediaCardsAsync(folder);
        await CheckCalloutsAsync();
        await CheckDetailsAndProgressAsync();
        Console.WriteLine("PASS: code highlighting tokens/header/copy name/folding, sanitized SVG (script, external refs, limits, fallback, narrow), media cards, callouts, details and progress");
    }

    private static void CheckHighlighter()
    {
        static string Of(string code, CodeToken token) => code.Substring(token.Start, token.Length);
        void Expect(string language, string code, params (string Text, CodeTokenKind Kind)[] expected)
        {
            var tokens = CodeHighlighter.Tokenize(code, language);
            var position = 0;
            foreach (var token in tokens)
            {
                Assert(token.Start >= position && token.Length > 0 && token.Start + token.Length <= code.Length,
                    $"{language} tokens overlap, are unordered or leave the source");
                position = token.Start + token.Length;
            }
            foreach (var (text, kind) in expected)
                Assert(tokens.Any(token => Of(code, token) == text && token.Kind == kind), $"{language}: '{text}' was not classified as {kind}");
        }
        Expect("csharp", "public class Fixture { // fixed note\n string s = \"text\"; int n = 42; var v = @\"a\"\"b\"; }",
            ("public", CodeTokenKind.Keyword), ("class", CodeTokenKind.Keyword), ("// fixed note", CodeTokenKind.Comment),
            ("\"text\"", CodeTokenKind.String), ("42", CodeTokenKind.Number), ("string", CodeTokenKind.Type), ("@\"a\"\"b\"", CodeTokenKind.String));
        Expect("ts", "const value: number = 0x1F; /* block */ `tpl`", ("const", CodeTokenKind.Keyword), ("number", CodeTokenKind.Type),
            ("0x1F", CodeTokenKind.Number), ("/* block */", CodeTokenKind.Comment), ("`tpl`", CodeTokenKind.String));
        Expect("json", "{ \"name\": \"fixed\", \"ok\": true, \"n\": -1.5e3 }", ("\"name\"", CodeTokenKind.Attribute),
            ("\"fixed\"", CodeTokenKind.String), ("true", CodeTokenKind.Keyword), ("1.5e3", CodeTokenKind.Number));
        Expect("python", "@decorator\ndef run(): # comment\n    return None", ("@decorator", CodeTokenKind.Type), ("def", CodeTokenKind.Keyword),
            ("# comment", CodeTokenKind.Comment), ("None", CodeTokenKind.Keyword));
        Expect("bash", "export NAME=\"x\" # note\necho $HOME ${PATH}", ("export", CodeTokenKind.Keyword), ("# note", CodeTokenKind.Comment),
            ("$HOME", CodeTokenKind.Attribute), ("${PATH}", CodeTokenKind.Attribute));
        Expect("powershell", "Get-ChildItem -Path $env:TEMP | Where-Object { $_ -eq 'x' } <# block #>", ("Get-ChildItem", CodeTokenKind.Type),
            ("$env:TEMP", CodeTokenKind.Attribute), ("-eq", CodeTokenKind.Keyword), ("'x'", CodeTokenKind.String), ("<# block #>", CodeTokenKind.Comment));
        Expect("html", "<!-- c --><div class=\"box\">文字</div>", ("<!-- c -->", CodeTokenKind.Comment), ("<div", CodeTokenKind.Tag),
            ("class", CodeTokenKind.Attribute), ("\"box\"", CodeTokenKind.String), ("</div", CodeTokenKind.Tag));
        Expect("sql", "select id from t where name = 'a''b' -- tail", ("select", CodeTokenKind.Keyword), ("from", CodeTokenKind.Keyword),
            ("'a''b'", CodeTokenKind.String), ("-- tail", CodeTokenKind.Comment));
        Expect("yaml", "name: fixed\nitems:\n  - key: 3 # c\nflag: true", ("name", CodeTokenKind.Attribute), ("items", CodeTokenKind.Attribute),
            ("key", CodeTokenKind.Attribute), ("3", CodeTokenKind.Number), ("# c", CodeTokenKind.Comment), ("true", CodeTokenKind.Keyword));
        Assert(CodeHighlighter.Tokenize("public class X", "text").Count == 0 && CodeHighlighter.Normalize("unknownlang") is null,
            "unknown languages were highlighted");
        Assert(CodeHighlighter.Label("csharp {.line-numbers}") == "csharp" && CodeHighlighter.Label(null) == "代码", "code label was not the author's language word");
        var huge = string.Concat(Enumerable.Repeat("int x = 1;\n", 6000));
        Assert(CodeHighlighter.Tokenize(huge, "csharp").All(token => token.Start + token.Length <= CodeHighlighter.MaxHighlightedChars),
            "highlighting was not bounded for very long code");
    }

    private const string GoodSvg = """
        <svg xmlns="http://www.w3.org/2000/svg" width="120" height="60" viewBox="0 0 240 120">
          <title>固定示意图</title>
          <defs><linearGradient id="g1"><stop offset="0" stop-color="#4a8"/><stop offset="100%" stop-color="#28c"/></linearGradient></defs>
          <rect x="0" y="0" width="240" height="120" rx="8" fill="url(#g1)"/>
          <g transform="translate(10,10) scale(2) rotate(15 5 5)" opacity=".8" style="stroke:#333;stroke-width:1.5">
            <path d="M0 0L10 0l0 10h-10zM2,2 C3 3 4 4 5 5 S7 7 8 8 Q9 9 9 2 T4 4 A2 2 0 01 6 6z" fill-rule="evenodd" fill="#fc0"/>
            <circle cx="30" cy="10" r="6" fill="none"/>
            <ellipse cx="50" cy="10" rx="8" ry="4"/>
            <line x1="0" y1="20" x2="40" y2="20"/>
            <polyline points="0,30 10,25 20,30" fill="none"/>
            <polygon points="30 30 40 25 50 30"/>
          </g>
          <text x="120" y="110" text-anchor="middle" font-size="14" fill="#123">固定标签</text>
        </svg>
        """;

    private const string MaliciousSvg = """
        <svg viewBox="0 0 10 10" onload="NEVER_SVG_ONLOAD()">
          <script>NEVER_SVG_SCRIPT()</script>
          <style>rect { fill: url(https://example.com/no-css-fetch) }</style>
          <image href="https://example.com/no-image-fetch.png" width="10" height="10"/>
          <use href="https://example.com/remote.svg#shape" xlink:href="file:///C:/synthetic.svg#x"/>
          <rect width="10" height="10" fill="url(https://example.com/no-paint-fetch#p)"/>
          <foreignObject width="10" height="10"><p>NEVER_FOREIGN</p></foreignObject>
          <a href="javascript:NEVER_LINK()"><circle cx="5" cy="5" r="3" fill="red" onclick="NEVER_CLICK()"/></a>
          <animate attributeName="r" to="100"/>
        </svg>
        """;

    private static void CheckSvgConverter()
    {
        var good = SvgDrawing.FromSource(GoodSvg, Colors.Black, out var error);
        Assert(good is not null && error is null, "a valid SVG failed to convert: " + error);
        Assert(good!.Width == 120 && good.Height == 60 && good.Title == "固定示意图" && good.Image.IsFrozen,
            "SVG size, title or frozen drawing was wrong");
        Assert(good.Shapes == 8, $"expected 8 drawable SVG shapes, got {good.Shapes}");
        Assert(Math.Abs(good.Image.Width - 120) < 0.01 && Math.Abs(good.Image.Height - 60) < 0.01, "SVG drawing bounds did not match its viewport");

        var malicious = SvgDrawing.FromSource(MaliciousSvg, Colors.Black, out error);
        Assert(malicious is not null, "sanitizable SVG was rejected instead of rendering its safe shapes");
        Assert(malicious!.Shapes == 1, $"script/image/use/external paint/foreign content produced drawings ({malicious.Shapes} shapes, expected only the circle)");

        var tooMany = "<svg viewBox=\"0 0 10 10\">" + string.Concat(Enumerable.Repeat("<rect width=\"1\" height=\"1\"/>", SvgDrawing.MaxElements + 5)) + "</svg>";
        Assert(SvgDrawing.FromSource(tooMany, Colors.Black, out error) is null && error is not null, "SVG element cap was not enforced");
        Assert(SvgDrawing.FromSource(new string(' ', SvgDrawing.MaxSourceLength + 1) + "<svg/>", Colors.Black, out error) is null, "SVG size cap was not enforced");
        Assert(SvgDrawing.FromSource("<p>没有 svg</p>", Colors.Black, out error) is null, "non-SVG input was accepted");
        var partial = SvgDrawing.FromSource("<svg width=\"10\" height=\"10\"><path d=\"M0 0 L5 5 L garbage 9\"/><path d=\"M1e400 0 L1 1\"/></svg>", Colors.Black, out error);
        Assert(partial is not null, "malformed path data broke the whole SVG instead of being truncated");
        var huge = SvgDrawing.FromSource("<svg width=\"100000\" height=\"50000\"><rect width=\"10\" height=\"10\"/></svg>", Colors.Black, out _);
        Assert(huge is not null && huge.Width <= SvgDrawing.MaxCanvas && huge.Height <= SvgDrawing.MaxCanvas, "oversized SVG canvas was not scaled down");
    }

    private static async Task CheckCodeBlockAsync()
    {
        var code = string.Join('\n', Enumerable.Range(1, 9).Select(i => $"public int Fixed{i} = {i}; // fixed comment {i}"));
        var source = "代码前文\n\n```csharp\n" + code + "\n```\n\n代码后文";
        var message = NewMessage(source);
        var window = Show(message, 560, 600);
        try
        {
            await ReadyAsync(message, "代码后文");
            var runs = Content(message.Document).OfType<Run>().ToArray();
            var keyword = runs.First(run => run.Text == "public");
            var expected = (SolidColorBrush)Application.Current.FindResource(RichTextKey(CodeTokenKind.Keyword));
            Assert(keyword.Foreground is SolidColorBrush brush && brush.Color == expected.Color, "keyword run did not use the Brush.Code.Keyword palette color");
            Assert(runs.Any(run => run.Text.StartsWith("// fixed comment", StringComparison.Ordinal) && run.FontStyle == FontStyles.Italic),
                "comment tokens were not distinguished by style as well as color");
            var buttons = UiElements(message).OfType<Button>().ToArray();
            var copy = buttons.SingleOrDefault(button => AutomationProperties.GetName(button) == "复制代码");
            Assert(copy is not null && copy.Content as string == "复制", "code header lacks the 复制 button with the 复制代码 automation name");
            Assert(copy!.ToolTip is null && AutomationProperties.GetHelpText(copy).Contains("复制", StringComparison.Ordinal),
                "code copy kept a redundant tooltip instead of UIA help (P6)");
            Assert(UiElements(message).OfType<TextBlock>().Any(text => text.Text == "csharp"), "code header did not show the fenced language");
            var plain = Text(message.Document);
            Assert(plain.Contains("Fixed6", StringComparison.Ordinal) && !plain.Contains("Fixed9", StringComparison.Ordinal), "long highlighted code was not folded");
            var expand = buttons.Single(button => button.Content is string label && label.StartsWith("展开全部", StringComparison.Ordinal));
            expand.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, expand));
            await Task.Delay(30);
            plain = Text(message.Document);
            Assert(plain.Contains(code.Replace("\n", Environment.NewLine), StringComparison.Ordinal) || plain.Contains(code, StringComparison.Ordinal),
                "expanded highlighted code changed its selectable characters");
            message.Selection.Select(message.Document.ContentStart, message.Document.ContentEnd);
            Assert(message.Selection.Text.Contains("public int Fixed9 = 9; // fixed comment 9", StringComparison.Ordinal),
                "highlighted code text was not selectable as one continuous line");
            Assert(RichText.GetText(message) == source, "highlighting changed the message source");
        }
        finally { window.Close(); }
    }

    private static string RichTextKey(CodeTokenKind kind) => "Brush.Code." + kind;

    private static async Task CheckSvgMessagesAsync()
    {
        var message = NewMessage("SVG 前文\n\n```svg\n" + GoodSvg + "\n```\n\nSVG 后文");
        var window = Show(message, 560, 600);
        try
        {
            await ReadyAsync(message, "SVG 后文");
            window.UpdateLayout();
            var image = Visuals<Image>(message).SingleOrDefault();
            Assert(image?.Source is DrawingImage && image.ActualWidth > 0 && image.ActualWidth <= 121, "fenced SVG did not render as a native drawing at its size");
            Assert(UiElements(message).OfType<Border>().Any(border => AutomationProperties.GetName(border) == "SVG 图像：固定示意图"),
                "SVG picture lacks an automation name");
            Assert(UiElements(message).OfType<Button>().Any(button => AutomationProperties.GetName(button) == "复制 SVG 源码"), "SVG source cannot be copied");
            Assert(!Text(message.Document).Contains("<svg", StringComparison.Ordinal), "rendered SVG still showed its source as text");

            var html = $"<p>内联图前文 <b>粗</b></p>\n\n{MaliciousSvg.Replace("\n\n", "\n")}\n\n<p>内联图后文</p>";
            RichText.SetText(message, html);
            await ReadyAsync(message, "内联图后文");
            await Task.Delay(60);
            window.UpdateLayout();
            Assert(!Text(message.Document).Contains("NEVER_", StringComparison.Ordinal), "SVG script, foreign content or event text reached the document");
            Assert(Visuals<Image>(message).Any(img => img.Source is DrawingImage) && !Content(message.Document).OfType<Hyperlink>().Any(),
                "inline HTML SVG did not render, or its javascript: link became actionable");

            var failed = "<svg viewBox=\"0 0 10 10\">" + string.Concat(Enumerable.Repeat("<rect width=\"1\" height=\"1\"/>", SvgDrawing.MaxElements + 1)) + "</svg>";
            RichText.SetText(message, "```svg\n" + failed + "\n```\n\n失败后文");
            await ReadyAsync(message, "失败后文");
            window.UpdateLayout();
            Assert(Text(message.Document).Contains("<rect width=\"1\"", StringComparison.Ordinal) && !Visuals<Image>(message).Any(),
                "an SVG over the limit did not fall back to its source code");
            Assert(UiElements(message).OfType<TextBlock>().Any(text => text.Text.Contains("未能显示", StringComparison.Ordinal)), "SVG fallback did not say why");

            RichText.SetText(message, "宽图\n\n```svg\n<svg width=\"900\" height=\"300\"><rect width=\"900\" height=\"300\" fill=\"#8ac\"/></svg>\n```");
            window.Width = 320;
            await ReadyAsync(message, "宽图");
            await Task.Delay(30);
            window.UpdateLayout();
            var wide = Visuals<Image>(message).Single();
            Assert(wide.ActualWidth <= 300 && wide.ActualWidth > 100 && Math.Abs(wide.ActualWidth / wide.ActualHeight - 3) < 0.05,
                "a wide SVG overflowed the narrow bubble or lost its aspect ratio");
        }
        finally { window.Close(); }
    }

    private static async Task CheckMediaCardsAsync(string folder)
    {
        var root = Directory.CreateDirectory(Path.Combine(folder, "rich-media")).FullName;
        File.WriteAllText(Path.Combine(root, "fixture-clip.mp4"), "not a real video");
        const string source = "媒体前文 [固定视频](fixture-clip.mp4) 与 [缺失音频](missing-track.mp3)\n\n网络 [远程音频](https://example.com/fixed.mp3)\n\n媒体后文";
        var message = new SelectableMessage();
        RichText.SetFolder(message, root);
        RichText.SetText(message, source);
        var window = Show(message, 600, 500);
        try
        {
            await ReadyAsync(message, "媒体后文");
            Button Play(string name) => UiElements(message).OfType<Button>().Single(button => AutomationProperties.GetName(button) == "播放 " + name);
            await UntilAsync(() => Play("固定视频").IsEnabled, "a resolved local media file did not enable its play button");
            Assert(!Play("缺失音频").IsEnabled, "a missing media file looked playable");
            Assert(Play("缺失音频").ToolTip is string reason && reason.Contains("无法打开", StringComparison.Ordinal),
                "a missing media file lost its disabled reason (P6)");
            Assert(Play("固定视频").ToolTip is null, "a resolved media file kept a redundant path tooltip (P6)");
            Assert(Play("远程音频").IsEnabled, "an https media address was not playable via the browser");
            Assert(UiElements(message).OfType<Border>().Any(border => AutomationProperties.GetName(border) == "视频 固定视频"), "media card lacks an automation name");
            Assert(Text(message.Document).Contains("媒体前文", StringComparison.Ordinal) && RichText.GetText(message) == source, "media card changed text or source");

            RichText.SetText(message, "<p>HTML 媒体</p><video src=\"fixture-clip.mp4\" controls autoplay onplay=\"NEVER_PLAY()\">NEVER_FALLBACK</video><audio><source src=\"https://example.com/b.ogg\"></audio><p>HTML 媒体后文</p>");
            await ReadyAsync(message, "HTML 媒体后文");
            await UntilAsync(() => Play("fixture-clip.mp4").IsEnabled, "HTML video src was not resolved like other file paths");
            Assert(Play("b.ogg").IsEnabled && !Text(message.Document).Contains("NEVER_", StringComparison.Ordinal),
                "HTML audio source was not used or fallback/event text was rendered");
            Assert(!Visuals<MediaElement>(message).Any(), "a media element was instantiated instead of a card");
        }
        finally { window.Close(); }
    }

    private static async Task CheckCalloutsAsync()
    {
        const string source = "> [!WARNING]\n> 固定警告正文\n\n> [!tip]\n> 固定提示正文\n\n> 普通引用 [!NOTE] 不是标记\n\n提示后文";
        var message = NewMessage(source);
        var window = Show(message, 560, 500);
        try
        {
            await ReadyAsync(message, "提示后文");
            var plain = Text(message.Document);
            Assert(plain.Contains("警告", StringComparison.Ordinal) && plain.Contains("固定警告正文", StringComparison.Ordinal) &&
                plain.Contains("提示", StringComparison.Ordinal) && !plain.Contains("[!WARNING]", StringComparison.Ordinal) && !plain.Contains("[!tip]", StringComparison.Ordinal),
                "GitHub-style callouts were not converted to labelled blocks");
            Assert(plain.Contains("普通引用 [!NOTE] 不是标记", StringComparison.Ordinal), "an inline [!NOTE] in an ordinary quote was treated as a callout");
            var warning = Content(message.Document).OfType<Section>().First(section => Text(section).Contains("固定警告正文", StringComparison.Ordinal));
            var soft = (SolidColorBrush)Application.Current.FindResource("Brush.Callout.WarningSoft");
            Assert(warning.Background is SolidColorBrush fill && fill.Color == soft.Color && fill.Color.A == 255, "callout was not on its opaque tinted background");

            RichText.SetText(message, "<b>混合 HTML</b>\n\n> [!CAUTION]\n> 固定当心正文\n\nHTML 提示后文");
            await ReadyAsync(message, "HTML 提示后文");
            plain = Text(message.Document);
            Assert(plain.Contains("当心", StringComparison.Ordinal) && plain.Contains("固定当心正文", StringComparison.Ordinal) && !plain.Contains("[!CAUTION]", StringComparison.Ordinal),
                "callouts in HTML-mode messages were not converted");
        }
        finally { window.Close(); }
    }

    private static async Task CheckDetailsAndProgressAsync()
    {
        const string source = """
            <details><summary>固定摘要</summary>

            折叠内正文

            </details>
            <details open><summary>默认展开</summary><p>展开内正文</p></details>
            <p>进度 <progress value="45" max="100"></progress> 未知 <progress></progress> 计量 <meter value="3" min="0" max="4"></meter> <kbd>Ctrl</kbd></p>
            <p>组件后文</p>
            """;
        var message = NewMessage(source);
        var window = Show(message, 600, 600);
        try
        {
            await ReadyAsync(message, "组件后文");
            var plain = Text(message.Document);
            Assert(!plain.Contains("折叠内正文", StringComparison.Ordinal) && plain.Contains("展开内正文", StringComparison.Ordinal),
                "details did not respect closed/open state");
            var toggle = UiElements(message).OfType<ToggleButton>().Single(button => AutomationProperties.GetName(button) == "固定摘要");
            toggle.IsChecked = true;
            await Task.Delay(30);
            Assert(Text(message.Document).Contains("折叠内正文", StringComparison.Ordinal), "expanding details did not show its selectable content");
            toggle.IsChecked = false;
            await Task.Delay(30);
            Assert(!Text(message.Document).Contains("折叠内正文", StringComparison.Ordinal), "collapsing details left its content laid out");

            var bars = UiElements(message).OfType<ProgressBar>().ToArray();
            Assert(bars.Length == 2 && Math.Abs(bars[0].Value - 0.45) < 0.001 && AutomationProperties.GetName(bars[0]) == "进度 45%" &&
                Math.Abs(bars[1].Value - 0.75) < 0.001, "progress/meter values or automation names were wrong: " + string.Join(";", bars.Select(b => b.Value + "|" + AutomationProperties.GetName(b))));
            Assert(UiElements(message).OfType<TextBlock>().Any(text => text.Text == "进度未知"), "a progress without value was not shown as unknown");
            Assert(RichText.GetText(message) == source, "components changed the message source");
        }
        finally { window.Close(); }
    }

    private static IEnumerable<DependencyObject> UiElements(SelectableMessage message)
    {
        foreach (var node in Content(message.Document))
        {
            var child = node switch { BlockUIContainer block => block.Child, InlineUIContainer inline => inline.Child, _ => null };
            if (child is null) continue;
            foreach (var descendant in Logical(child)) yield return descendant;
        }
        static IEnumerable<DependencyObject> Logical(DependencyObject root)
        {
            yield return root;
            foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
                foreach (var descendant in Logical(child)) yield return descendant;
        }
    }

    private static SelectableMessage NewMessage(string source)
    {
        var message = new SelectableMessage();
        RichText.SetText(message, source);
        return message;
    }

    private static Window Show(SelectableMessage message, double width, double height)
    {
        var window = new Window
        {
            Content = new ScrollViewer { Content = message, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(10) },
            Width = width, Height = height, ShowInTaskbar = false, ShowActivated = false, Title = "固定合成富展示验证"
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.Surface.ReadingSolid");
        window.Show();
        window.UpdateLayout();
        return window;
    }

    private static Task ReadyAsync(SelectableMessage message, string value)
        => UntilAsync(() => Text(message.Document).Contains(value, StringComparison.Ordinal), "rich display fixture did not render: " + value);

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

    private static IEnumerable<T> Visuals<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var descendant in Visuals<T>(child)) yield return descendant;
        }
    }

    private static void Assert(bool value, string error)
    {
        if (!value) throw new InvalidOperationException(error);
    }
}
