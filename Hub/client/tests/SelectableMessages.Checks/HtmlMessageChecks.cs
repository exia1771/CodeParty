using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;

internal static class HtmlMessageChecks
{
    public static async Task RunAsync(string folder)
    {
        await CheckBlocksAndEntitiesAsync();
        await CheckInlineColorsAsync(folder);
        await CheckMarkdownMixAsync();
        await CheckEntityOnlyMarkdownAsync();
        await CheckCodeFilteringAndInlineSpacesAsync();
        await CheckInertMarkupAsync();
        await CheckLinksAndSelectionAsync(folder);
        await CheckNarrowLayoutAsync();
        await CheckDeepMarkupAsync();
        await CheckLargeContainersAsync();
        Console.WriteLine("PASS: native HTML blocks and inline formatting, entities decoded once, inert scripts/attributes, safe links, source preservation, cross-block selections and narrow/dark layout");
    }

    private static async Task CheckInlineColorsAsync(string folder)
    {
        const string source = """
            <div style="color:#224466">
            <h3>内联颜色验证</h3>
            <p><span style="color:red">命名红</span> <strong style="color:#0a8">短HEX</strong> <span style="color:#123456">六位HEX</span></p>
            <p><span style="color:#f008">四位透明红</span> <span style="color:#ff000080">八位透明红</span></p>
            <p><span style="color:rgb(10, 20, 30)">RGB整数</span> <span style="color:rgb(100% 0% 0% / 50%)">RGB百分比</span> <span style="color:rgba(0,128,255,.5)">RGBA蓝</span></p>
            <p><span style="color:rebeccapurple">紫色名</span> <font color="#abc">旧font</font> <font color="red" style="COLOR:blue">style优先</font></p>
            <p><span style="color:red !important;color:blue">重要优先</span> <span style="color:red;color:blue !important">后重要优先</span> <span style="color:red;color:invalid">无效不覆盖</span></p>
            <p>父级继承 <strong>粗体继承</strong> <code>代码继承</code> <span style="color:#ff8800;background-color:#123456">文字和背景</span></p>
            <p><a href="https://example.com/synthetic" style="color:green">有色链接</a> <code style="color:purple">显式代码色</code> <span style="color:transparent">透明色</span></p>
            <p><span style="color:url(https://example.com/no-fetch);background-image:url(https://example.com/no-fetch);width:10000px" onclick="NEVER_COLOR_EVENT">无效保持</span></p>
            <table style="color:orange"><tr><td>表格继承</td><td style="color:#ff00ff;background-color:#001122">表格覆盖</td></tr></table>
            <ul style="color:green"><li>列表继承</li><li style="color:blue">列表覆盖</li></ul>
            <pre style="color:#aabbcc">预格式颜色</pre>
            </div>
            """;
        var message = NewMessage(source);
        var window = Show(message, 700, 950);
        try
        {
            await ReadyAsync(message, "预格式颜色");
            Run Find(string text) => Content(message.Document).OfType<Run>().Single(run => run.Text.Trim() == text);
            Color Ink(string text) => ((SolidColorBrush)Find(text).Foreground).Color;
            foreach (var (text, expected) in new (string, Color)[]
            {
                ("命名红", Colors.Red), ("短HEX", Color.FromRgb(0, 170, 136)), ("六位HEX", Color.FromRgb(18, 52, 86)),
                ("四位透明红", Color.FromArgb(136, 255, 0, 0)), ("八位透明红", Color.FromArgb(128, 255, 0, 0)),
                ("RGB整数", Color.FromRgb(10, 20, 30)), ("RGB百分比", Color.FromArgb(128, 255, 0, 0)),
                ("RGBA蓝", Color.FromArgb(128, 0, 128, 255)), ("紫色名", Color.FromRgb(102, 51, 153)),
                ("旧font", Color.FromRgb(170, 187, 204)), ("style优先", Colors.Blue), ("重要优先", Colors.Red),
                ("后重要优先", Colors.Blue), ("无效不覆盖", Colors.Red), ("粗体继承", Color.FromRgb(34, 68, 102)),
                ("代码继承", Color.FromRgb(34, 68, 102)), ("有色链接", Colors.Green), ("显式代码色", Colors.Purple),
                ("无效保持", Color.FromRgb(34, 68, 102)), ("表格继承", Colors.Orange), ("表格覆盖", Colors.Magenta),
                ("列表继承", Colors.Green), ("列表覆盖", Colors.Blue), ("预格式颜色", Color.FromRgb(170, 187, 204))
            }) Assert(Ink(text) == expected, "inline HTML color mismatch for " + text);
            Assert(Ink("透明色").A == 0, "CSS transparent was not transparent");
            Assert(((SolidColorBrush)((TextElement)Find("文字和背景").Parent).Background).Color == Color.FromRgb(18, 52, 86), "inline background color was ignored");
            Assert(!Text(message.Document).Contains("NEVER_", StringComparison.Ordinal) && RichText.GetText(message) == source,
                "inline style handling executed content or changed copied source");
            var overrideCell = Content(message.Document).OfType<TableCell>()
                .Single(cell => Text(cell).Contains("表格覆盖", StringComparison.Ordinal));
            Assert(Ink("表格覆盖") == Colors.Magenta
                && ((SolidColorBrush)overrideCell.Foreground).Color == Colors.Magenta
                && ((SolidColorBrush)overrideCell.Background).Color == Color.FromRgb(0x00, 0x11, 0x22),
                "explicit TableCell CSS colors were not applied initially");
            Save(window, "html-colors-light.png");
            var dark = Palette("Dark");
            Application.Current.Resources.MergedDictionaries.Add(dark);
            try
            {
                window.UpdateLayout();
                Assert(Ink("命名红") == Colors.Red, "explicit colors changed with theme");
                Assert(Ink("表格覆盖") == Colors.Magenta
                    && ((SolidColorBrush)overrideCell.Foreground).Color == Colors.Magenta
                    && ((SolidColorBrush)overrideCell.Background).Color == Color.FromRgb(0x00, 0x11, 0x22),
                    "explicit TableCell CSS colors were overwritten on Dark theme switch");
                Save(window, "html-colors-dark.png");
            }
            finally { Application.Current.Resources.MergedDictionaries.Remove(dark); }
            window.UpdateLayout();
            Assert(((SolidColorBrush)overrideCell.Foreground).Color == Colors.Magenta
                && ((SolidColorBrush)overrideCell.Background).Color == Color.FromRgb(0x00, 0x11, 0x22),
                "explicit TableCell CSS colors drifted after restoring Light theme");

            var highContrast = (DependencyProperty)typeof(RichText).GetField("HtmlHighContrastProperty", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
            overrideCell.SetValue(highContrast, true);
            Assert(((SolidColorBrush)overrideCell.Foreground).Color == SystemColors.WindowTextColor
                && ((SolidColorBrush)overrideCell.Background).Color == SystemColors.WindowColor,
                "high contrast trigger stopped overriding explicit TableCell colors");
            overrideCell.SetResourceReference(highContrast, SystemParameters.HighContrastKey);
            var redOwner = (TextElement)Find("命名红").Parent;
            redOwner.SetValue(highContrast, true);
            Assert(Ink("命名红") == SystemColors.WindowTextColor, "high contrast did not replace inline colors with system text color");
            redOwner.SetResourceReference(highContrast, SystemParameters.HighContrastKey);

            RichText.SetText(message, "<p style='color:#123456'>单段颜色 <strong>单段继承</strong></p>");
            await ReadyAsync(message, "单段继承");
            Assert(Ink("单段颜色") == Color.FromRgb(18, 52, 86) && Ink("单段继承") == Color.FromRgb(18, 52, 86), "single-paragraph optimization discarded paragraph color");

            File.WriteAllText(Path.Combine(folder, "color-path.cs"), "fixed color path fixture");
            RichText.SetFolder(message, folder);
            const string linked = "<p><span style='color:blue'>蓝字 color-path.cs 后缀</span></p>";
            RichText.SetText(message, linked);
            message.InvalidateMeasure();
            window.UpdateLayout();
            message.SelectAll();
            var selected = message.Selection.Text;
            await UntilAsync(() => Links(message).Any(link => Text(link).Contains("color-path.cs", StringComparison.Ordinal)), "color path link was not enriched");
            Assert(message.Selection.Text == selected, "async colored path enrichment changed selected text");
            Assert(Ink("蓝字") == Colors.Blue && RichText.GetText(message) == linked,
                "async path enrichment lost inline color or exact source");
            RichText.SetMentionBrushKey(message, "Brush.Bubble.MineMention");
            await Task.Delay(80);
            Assert(Ink("蓝字") == Colors.Blue && message.Selection.Text == selected, "theme redraw lost inline colors or selection");
        }
        finally { window.Close(); }
    }

    private static async Task CheckBlocksAndEntitiesAsync()
    {
        const string source = """
            <h2>HTML 合成标题</h2>
            <p>普通段落 <strong>HTML粗体</strong> <em>HTML斜体</em> <u>HTML下划线</u> <del>HTML删除线</del><br>换行后的文字</p>
            <blockquote><p>固定引用</p></blockquote>
            <ul><li>列表一</li><li>列表二<ol><li>嵌套有序项</li></ol></li></ul>
            <table><thead><tr><th>名称</th><th>数值</th></tr></thead><tbody><tr><td>固定项目</td><td>42</td></tr></tbody></table>
            <p>实体：&lt;tag&gt; &amp; &quot;双引号&quot; &apos;单引号&apos; &nbsp; &#20013;&#x6587; &#x1F680; &copy;</p>
            <p>只解一次：&amp;lt;script&amp;gt; &lt;script&gt;escaped_script_literal&lt;/script&gt;</p>
            <p>未知实体：&syntheticunknown;</p>
            <pre><code>html_pre_line_1 &lt;tag&gt;
            html_pre_line_2 &amp;amp;</code></pre>
            <p>HTML末尾</p>
            """;
        var message = NewMessage(source);
        var window = Show(message, 660, 980);
        try
        {
            await ReadyAsync(message, "HTML末尾");
            var elements = Content(message.Document).ToArray();
            var plain = Text(message.Document);
            var heading = elements.OfType<Paragraph>().First(p => Text(p).Contains("HTML 合成标题", StringComparison.Ordinal));
            Assert(heading.FontSize > message.FontSize, "HTML heading remained ordinary text");
            CheckStyle(elements, "HTML粗体", run => run.FontWeight.ToOpenTypeWeight() >= 600);
            CheckStyle(elements, "HTML斜体", run => run.FontStyle == FontStyles.Italic);
            CheckStyle(elements, "HTML下划线", run => HasDecoration(run, TextDecorationLocation.Underline));
            CheckStyle(elements, "HTML删除线", run => HasDecoration(run, TextDecorationLocation.Strikethrough));
            Assert(elements.OfType<LineBreak>().Any(), "HTML br did not become a native selectable line break");
            Assert(elements.OfType<Section>().Any(section => Text(section).Contains("固定引用", StringComparison.Ordinal)),
                "HTML blockquote did not become a native block");
            Assert(elements.OfType<System.Windows.Documents.List>().Count() >= 2, "HTML nested lists were flattened or lost");
            Assert(elements.OfType<Table>().Any(table => table.RowGroups.SelectMany(group => group.Rows).Count() == 2),
                "HTML table header or data row was lost");
            Assert(plain.Contains("<tag> & \"双引号\" '单引号'", StringComparison.Ordinal) &&
                plain.Contains('\u00a0') && plain.Contains("中文 🚀 ©", StringComparison.Ordinal),
                "named, decimal, hexadecimal, astral or nonbreaking-space entities were not decoded");
            Assert(plain.Contains("&lt;script&gt;", StringComparison.Ordinal) &&
                plain.Contains("<script>escaped_script_literal</script>", StringComparison.Ordinal),
                "HTML entities were decoded more than once or reparsed into an element");
            Assert(plain.Contains("&syntheticunknown;", StringComparison.Ordinal), "unknown HTML entity text was discarded");
            Assert(plain.Contains("html_pre_line_1 <tag>", StringComparison.Ordinal) &&
                plain.Contains("html_pre_line_2 &amp;", StringComparison.Ordinal),
                "HTML pre/code text did not preserve line breaks and single-pass entity semantics");
            Assert(RichText.GetText(message) == source, "HTML rendering rewrote the source copied by message-level copy");
            message.SelectAll();
            Assert(ApplicationCommands.Copy.CanExecute(null, message) && message.Selection.Text.Contains("固定项目", StringComparison.Ordinal),
                "native HTML text cannot be selected across the table boundary");
            message.Selection.Select(message.Document.ContentStart, message.Document.ContentStart);
            Save(window, "html-blocks-light.png");
            var palette = Palette("Dark");
            Application.Current.Resources.MergedDictionaries.Add(palette);
            try { window.UpdateLayout(); Save(window, "html-blocks-dark.png"); }
            finally { Application.Current.Resources.MergedDictionaries.Remove(palette); }
        }
        finally { window.Close(); }
    }

    private static async Task CheckMarkdownMixAsync()
    {
        const string source = """
            # Markdown 标题

            **Markdown粗体** 和 <em>混合HTML斜体</em>，<strong>HTML中 *Markdown斜体*</strong>。

            "&lt;div&gt;A &amp; B&lt;/div&gt;"

            `inline &lt;code&gt; &amp;`

            ```html
            <script>code_fixture_only()</script>
            &lt;fenced&gt; &amp;
            ```

            <p>HTML段落 &lt;literal&gt;</p>

            最后的 **Markdown尾部**
            """;
        var message = NewMessage(source);
        var window = Show(message, 600, 700);
        try
        {
            await ReadyAsync(message, "Markdown尾部");
            var plain = Text(message.Document);
            var elements = Content(message.Document).ToArray();
            CheckStyle(elements, "Markdown粗体", run => run.FontWeight.ToOpenTypeWeight() >= 600);
            CheckStyle(elements, "混合HTML斜体", run => run.FontStyle == FontStyles.Italic);
            CheckStyle(elements, "Markdown斜体", run => run.FontStyle == FontStyles.Italic && run.FontWeight.ToOpenTypeWeight() >= 600);
            Assert(plain.Contains("\"<div>A & B</div>\"", StringComparison.Ordinal),
                "quoted escaped HTML was mistaken for a literal resource path");
            Assert(plain.Contains("inline &lt;code&gt; &amp;", StringComparison.Ordinal) &&
                plain.Contains("&lt;fenced&gt; &amp;", StringComparison.Ordinal) &&
                plain.Contains("<script>code_fixture_only()</script>", StringComparison.Ordinal),
                "Markdown code span or fenced literal entities/HTML were decoded or removed");
            Assert(plain.Contains("HTML段落 <literal>", StringComparison.Ordinal) && RichText.GetText(message) == source,
                "mixed HTML/Markdown rendering changed order or source");
            Save(window, "html-markdown-mixed.png");
        }
        finally { window.Close(); }
    }

    private static async Task CheckEntityOnlyMarkdownAsync()
    {
        const string source = """
            # 只有实体的 Markdown

            普通 &lt;标签&gt;、&amp;、&quot;引号&quot;、&#20013;&#x6587;、&#x1F680;、&nbsp;。

            实体前短行
            下一行 &amp;

            "&lt;div&gt;quoted &amp; source&lt;/div&gt;"

            只解一次 &amp;lt;span&amp;gt; 和未知 &syntheticunknown;。

            `实体代码 &lt;code&gt; &amp;`

            ```html
            <script>literal_fenced_source()</script>
            &lt;fenced&gt; &amp;
            ```

            实体末尾
            """;
        var message = NewMessage(source);
        var window = Show(message, 560, 600);
        try
        {
            await ReadyAsync(message, "实体末尾");
            var plain = Text(message.Document);
            Assert(plain.Contains("普通 <标签>、&、\"引号\"、中文、🚀、\u00a0。", StringComparison.Ordinal),
                "entity-only Markdown did not decode named/numeric/astral entities");
            Assert(plain.Contains("\"<div>quoted & source</div>\"", StringComparison.Ordinal),
                "quoted entities in otherwise ordinary Markdown were treated as a raw path");
            Assert(Content(message.Document).OfType<LineBreak>().Any() &&
                (plain.Contains("实体前短行\r\n下一行 &", StringComparison.Ordinal) ||
                    plain.Contains("实体前短行\n下一行 &", StringComparison.Ordinal)),
                "entity-only Markdown collapsed an existing soft line break into a space");
            Assert(plain.Contains("&lt;span&gt;", StringComparison.Ordinal) && plain.Contains("&syntheticunknown;", StringComparison.Ordinal),
                "entity-only Markdown decoded twice or dropped an unknown entity");
            Assert(plain.Contains("实体代码 &lt;code&gt; &amp;", StringComparison.Ordinal) &&
                plain.Contains("<script>literal_fenced_source()</script>", StringComparison.Ordinal) &&
                plain.Contains("&lt;fenced&gt; &amp;", StringComparison.Ordinal),
                "entity handling decoded or filtered literal Markdown code");
            Assert(RichText.GetText(message) == source, "entity-only Markdown changed its authoritative source");
        }
        finally { window.Close(); }
    }

    private static async Task CheckCodeFilteringAndInlineSpacesAsync()
    {
        const string source = """
            <pre><code>before_code <script>NEVER_SCRIPT_INSIDE_CODE</script> after_code
            &lt;script&gt;escaped_code_text&lt;/script&gt; &amp;lt;tag&amp;gt;</code></pre>
            <div><strong>间隔粗体</strong> <em>间隔斜体</em> <span>间隔普通</span></div>
            <p>代码过滤末尾</p>
            """;
        var message = NewMessage(source);
        var window = Show(message, 580, 500);
        try
        {
            await ReadyAsync(message, "代码过滤末尾");
            var plain = Text(message.Document);
            Assert(!plain.Contains("NEVER_SCRIPT_INSIDE_CODE", StringComparison.Ordinal),
                "a real script DOM node inside HTML code leaked into visible text");
            Assert(plain.Contains("before_code", StringComparison.Ordinal) && plain.Contains("after_code", StringComparison.Ordinal) &&
                plain.Contains("<script>escaped_code_text</script> &lt;tag&gt;", StringComparison.Ordinal),
                "filtering script nodes removed escaped code text or decoded it twice");
            Assert(plain.Contains("间隔粗体 间隔斜体 间隔普通", StringComparison.Ordinal),
                "HTML inline tags inside a div lost their separating whitespace");
            Assert(RichText.GetText(message) == source, "HTML code filtering changed original source");
        }
        finally { window.Close(); }
    }

    private static async Task CheckLargeContainersAsync()
    {
        foreach (var kind in new[] { "paragraph", "nested-paragraph", "aside", "unknown-wrapper", "list", "table" })
        {
            var prefix = kind.Replace('-', '_') + "_html_row_";
            var paragraphs = string.Concat(Enumerable.Range(0, 85).Select(index => $"<p>{prefix}{index:D3}</p>"));
            var source = kind switch
            {
                "paragraph" => paragraphs,
                "nested-paragraph" => "<div>\n  " + paragraphs.Replace("</p>", "</p>\n  ", StringComparison.Ordinal) + "</div>",
                "aside" => "<aside>" + paragraphs + "</aside>",
                "unknown-wrapper" => "<custom-container>" + paragraphs + "</custom-container>",
                "list" => "<ul>" + string.Concat(Enumerable.Range(0, 85).Select(index => $"<li>{prefix}{index:D3}</li>")) + "</ul>",
                _ => "<table><tr><th>名称</th><th>数值</th></tr>" +
                    string.Concat(Enumerable.Range(0, 85).Select(index => $"<tr><td>{prefix}{index:D3}</td><td>{index}</td></tr>")) + "</table>"
            };
            var message = NewMessage(source);
            var window = Show(message, 540, 400);
            try
            {
                await ReadyAsync(message, prefix + "000");
                IEnumerable<string> Labels() => (kind switch
                {
                    "list" => Content(message.Document).OfType<ListItem>().Select(Text),
                    "table" => Content(message.Document).OfType<TableRow>().Select(Text),
                    _ => Content(message.Document).OfType<Paragraph>().Select(Text)
                }).Where(value => value.Contains(prefix, StringComparison.Ordinal));

                void CheckVisible(int expected)
                {
                    var labels = Labels().ToArray();
                    Assert(labels.Length == expected && labels.Distinct(StringComparer.Ordinal).Count() == expected,
                        $"HTML paging lost or duplicated visible rows for {kind}: expected={expected}, actual={labels.Length}");
                    Assert(RichText.GetText(message) == source, "HTML paging shortened its original source for " + kind);
                }

                CheckVisible(kind == "table" ? 39 : 40);
                Assert(!Text(message.Document).Contains(prefix + "084", StringComparison.Ordinal),
                    "large HTML content rendered its last row before expansion for " + kind);
                var label = kind switch { "list" => "展开后续列表项", "table" => "展开后续表格行", _ => "展开后续正文" };
                for (var expansion = 0; expansion < 2; expansion++)
                {
                    var more = Content(message.Document).OfType<BlockUIContainer>().Select(block => block.Child).OfType<Button>()
                        .SingleOrDefault(button => Equals(button.Content, label));
                    Assert(more is not null, "HTML paging lost its continuation action for " + kind);
                    more!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, more));
                    window.UpdateLayout();
                    CheckVisible(expansion == 0 ? (kind == "table" ? 79 : 80) : 85);
                    if (expansion != 0) continue;
                    var first = message.Document.Blocks.FirstBlock;
                    RichText.SetMentionBrushKey(message, "Brush.Bubble.MineMention");
                    await UntilAsync(() => !ReferenceEquals(first, message.Document.Blocks.FirstBlock),
                        "HTML paging brush fixture did not redraw for " + kind);
                    CheckVisible(kind == "table" ? 79 : 80);
                }
                Assert(Text(message.Document).Contains(prefix + "084", StringComparison.Ordinal), "HTML expansion lost its final row for " + kind);
                Assert(!Content(message.Document).OfType<BlockUIContainer>().Select(block => block.Child).OfType<Button>()
                    .Any(button => Equals(button.Content, label)), "fully expanded HTML retained its continuation action for " + kind);
            }
            finally { window.Close(); }
        }
    }

    private static async Task CheckDeepMarkupAsync()
    {
        var source = string.Concat(Enumerable.Repeat("<div><span>", 100)) +
            "深层固定文字<script>NEVER_DEEP_SCRIPT</script>深层末尾" +
            string.Concat(Enumerable.Repeat("</span></div>", 100));
        var message = NewMessage(source);
        var window = Show(message, 520, 400);
        try
        {
            await ReadyAsync(message, "深层末尾");
            var plain = Text(message.Document);
            Assert(plain.Contains("深层固定文字", StringComparison.Ordinal) && !plain.Contains("NEVER_DEEP_SCRIPT", StringComparison.Ordinal),
                "deep HTML fallback lost visible text or exposed a real script child");
            Assert(Content(message.Document).OfType<Section>().Count() <= 40,
                "deep HTML markup constructed an unbounded native section tree");
            Assert(RichText.GetText(message) == source && double.IsFinite(message.ActualHeight),
                "deep HTML fallback changed source or broke native layout");
        }
        finally { window.Close(); }
    }

    private static async Task CheckInertMarkupAsync()
    {
        const string source = """
            <p onclick="NEVER_EVENT" style="background-image:url(https://example.com/no-css-fetch)">可见安全正文</p>
            <ScRiPt src="https://example.com/no-script-fetch">NEVER_SCRIPT</ScRiPt>
            <style>NEVER_STYLE</style>
            <iframe src="https://example.com/no-frame-fetch">NEVER_FRAME</iframe>
            <svg><script>NEVER_SVG_SCRIPT</script><text>NEVER_SVG</text></svg>
            <p><a href="javascript:NEVER_LINK">坏脚本一</a> <a href="&#x6a;avascript:NEVER_ENTITY_LINK">坏脚本二</a>
            <a href="data:text/plain,NEVER_DATA">坏数据</a> <a href="file:///C:/synthetic.exe">坏文件</a>
            <a href="synthetic:NEVER_CUSTOM">坏协议</a></p>
            <img src="https://example.com/no-image-fetch.png" onerror="NEVER_IMAGE_EVENT" alt="仅替代文字">
            <p>过滤后的末尾</p>
            """;
        var message = NewMessage(source);
        var window = Show(message, 580, 500);
        try
        {
            await ReadyAsync(message, "过滤后的末尾");
            await Task.Delay(100);
            var plain = Text(message.Document);
            Assert(plain.Contains("可见安全正文", StringComparison.Ordinal) && plain.Contains("仅替代文字", StringComparison.Ordinal),
                "filtering active HTML removed allowed text or image alternative text");
            Assert(!plain.Contains("NEVER_", StringComparison.Ordinal), "script, iframe, style, SVG or event content reached visible document text");
            Assert(!Content(message.Document).OfType<Hyperlink>().Any(), "a forbidden HTML URI became an actionable hyperlink");
            // The sanitized SVG is a local vector drawing; any other image source could be network-backed.
            Assert(Visuals<Image>(message).All(image => image.Source is DrawingImage) &&
                !Content(message.Document).OfType<InlineUIContainer>().Any(container => container.Child is Image),
                "an HTML image created a potentially network-backed image control");
            Assert(RichText.GetText(message) == source, "filtering active markup modified original source");
            foreach (var malformed in new[]
            {
                "<p>未闭合前文</p><script>NEVER_UNCLOSED_SCRIPT",
                "前文 <script>NEVER_INLINE_SCRIPT</script> 安全后文"
            })
            {
                RichText.SetText(message, malformed);
                await ReadyAsync(message, "前文");
                await Task.Delay(60);
                Assert(!Text(message.Document).Contains("NEVER_", StringComparison.Ordinal), "unclosed or inline script content was rendered");
            }
        }
        finally { window.Close(); }
    }

    private static async Task CheckLinksAndSelectionAsync(string folder)
    {
        var root = Directory.CreateDirectory(Path.Combine(folder, "html-link-fixture")).FullName;
        File.WriteAllText(Path.Combine(root, "fixture.cs"), "fixed synthetic content");
        Directory.CreateDirectory(Path.Combine(root, "folder"));
        const string source = """
            <h3>HTML选区首段</h3>
            <p>开头文字 <a href="fixture.cs">本地HTML文件</a> <code>fixture.cs</code></p>
            <blockquote><p>中间一段 <a href="folder/">本地HTML目录</a></p></blockquote>
            <p><a href="https://example.com/synthetic?a=1&amp;b=2">安全HTML网页</a> <a href="http://example.com/synthetic">普通网页</a> <a href="mailto:synthetic@example.com">邮件</a></p>
            <p>HTML选区末段文字</p>
            """;
        var message = new SelectableMessage();
        RichText.SetFolder(message, root);
        RichText.SetText(message, source);
        var window = Show(message, 560, 600);
        try
        {
            var first = Content(message.Document).OfType<Run>().First(run => run.Text.Contains("HTML选区首段", StringComparison.Ordinal));
            var last = Content(message.Document).OfType<Run>().Last(run => run.Text.Contains("HTML选区末段文字", StringComparison.Ordinal));
            message.Selection.Select(first.ContentStart.GetPositionAtOffset(2)!, last.ContentEnd.GetPositionAtOffset(-2)!);
            var selected = message.Selection.Text;
            await UntilAsync(() => Links(message).Any(link => Text(link).Contains("本地HTML目录", StringComparison.Ordinal)),
                "local HTML file/directory destinations were not resolved by the background probe");
            Assert(message.Selection.Text == selected, "async HTML path enrichment changed a partial cross-block selection");
            var links = Links(message).ToArray();
            Assert(links.Count(link => link.ContextMenu?.Items.Count == 3) >= 3,
                "HTML local file, directory or inline-code path lost the existing resource actions");
            Assert(links.Any(link => Text(link).Contains("安全HTML网页", StringComparison.Ordinal)) &&
                links.Any(link => Text(link).Contains("普通网页", StringComparison.Ordinal)) &&
                links.Any(link => Text(link).Contains("邮件", StringComparison.Ordinal)), "safe HTML URI protocols were not enabled");
            var web = links.Single(link => Text(link).Contains("安全HTML网页", StringComparison.Ordinal));
            Assert(System.Windows.Automation.AutomationProperties.GetName(web).Contains("a=1&b=2", StringComparison.Ordinal),
                "HTML href entities were not decoded exactly once");
            Assert(web.ToolTip is null, "an ordinary web link kept its URI tooltip (P6)");
            RichText.SetMentionBrushKey(message, "Brush.Bubble.MineMention");
            await Task.Delay(150);
            Assert(message.Selection.Text == selected && RichText.GetText(message) == source,
                "HTML theme/path redraw lost partial selection or original source");
            var empty = Directory.CreateDirectory(Path.Combine(root, "empty")).FullName;
            RichText.SetFolder(message, empty);
            await UntilAsync(() => !Links(message).Any(link => link.ContextMenu?.Items.Count == 3),
                "rebinding HTML to a different workspace restored an obsolete file link");
            Assert(message.Selection.Text == selected, "HTML folder rebind changed cross-block selected text");
        }
        finally { window.Close(); }
    }

    private static async Task CheckNarrowLayoutAsync()
    {
        var source = "<h3>窄宽HTML</h3><table><tr><th>名称</th><th>长内容</th></tr><tr><td>固定</td><td>" +
            new string('x', 120) + "</td></tr></table><pre><code>" +
            string.Join('\n', Enumerable.Range(1, 18).Select(i => $"html_line_{i:D2} " + new string('w', 100))) +
            "</code></pre><p>窄宽HTML末尾</p>";
        var message = NewMessage(source);
        var window = Show(message, 340, 760);
        try
        {
            await ReadyAsync(message, "窄宽HTML末尾");
            Assert(message.ActualWidth <= 320 && double.IsFinite(message.ActualWidth), "HTML table or code escaped its narrow viewport");
            var expand = Content(message.Document).OfType<BlockUIContainer>().Select(container => container.Child).OfType<Button>()
                .FirstOrDefault(button => button.Content?.ToString()?.Contains("代码", StringComparison.Ordinal) == true);
            Assert(expand is not null, "long HTML pre/code has no expand/collapse action");
            Save(window, "html-narrow-light.png");
            expand!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, expand));
            window.UpdateLayout();
            Assert(Text(message.Document).Contains("html_line_18", StringComparison.Ordinal), "HTML code expansion did not reveal its last line");
            Assert(message.ActualWidth <= 320 && RichText.GetText(message) == source, "expanded HTML code overflowed or changed source");
            var dark = Palette("Dark");
            Application.Current.Resources.MergedDictionaries.Add(dark);
            try { window.UpdateLayout(); Save(window, "html-narrow-dark.png"); }
            finally { Application.Current.Resources.MergedDictionaries.Remove(dark); }
        }
        finally { window.Close(); }
    }

    private static bool HasDecoration(Run run, TextDecorationLocation location)
    {
        for (DependencyObject? current = run; current is TextElement element; current = element.Parent)
            if (element is Inline inline && inline.TextDecorations?.Any(decoration => decoration.Location == location) == true) return true;
        return false;
    }

    private static void CheckStyle(IEnumerable<DependencyObject> elements, string text, Func<Run, bool> predicate)
        => Assert(elements.OfType<Run>().Any(run => run.Text.Contains(text, StringComparison.Ordinal) && predicate(run)), "HTML/Markdown formatting lost for " + text);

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
            Title = "固定合成 HTML 验证", Width = width, Height = height, ShowInTaskbar = false, ShowActivated = false,
            Content = new ScrollViewer { Content = message, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(10) }
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.Surface.ReadingSolid");
        window.Show();
        window.UpdateLayout();
        return window;
    }

    private static ResourceDictionary Palette(string name) => new()
    {
        Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{name}.xaml")
    };

    private static Task ReadyAsync(SelectableMessage message, string value)
        => UntilAsync(() => Text(message.Document).Contains(value, StringComparison.Ordinal), "HTML fixture did not render its final content");

    private static async Task UntilAsync(Func<bool> ready, string error)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!ready() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert(ready(), error);
    }

    private static string Text(TextElement element) => new TextRange(element.ContentStart, element.ContentEnd).Text;
    private static string Text(FlowDocument document) => new TextRange(document.ContentStart, document.ContentEnd).Text;
    private static IEnumerable<Hyperlink> Links(SelectableMessage message) => Content(message.Document).OfType<Hyperlink>();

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
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var descendant in Visuals<T>(child)) yield return descendant;
        }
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
        using var stream = File.Create(Path.Combine(folder, name));
        encoder.Save(stream);
    }

    private static void Assert(bool value, string error)
    {
        if (!value) throw new InvalidOperationException(error);
    }
}
