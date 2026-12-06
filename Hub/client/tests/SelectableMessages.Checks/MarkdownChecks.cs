using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Contracts.Queries;

internal static class MarkdownChecks
{
    public static async Task RunAsync(string folder)
    {
        CheckSourceMapping();
        await CheckBlocksAsync();
        await CheckLocalLinksAsync(folder);
        await CheckWindowsPathsAsync(folder);
        await CheckAutoLinksAsync();
        await CheckPrivateDestinationsAsync(folder);
        await CheckUntrustedMarkupAsync();
        await CheckNarrowLayoutAsync();
        CheckMultilineWidth();
        CheckLargeMessage();
        await CheckBodyExpansionAsync();
        await CheckLargeContainersAsync();
        Console.WriteLine("PASS: native Markdown blocks, nested formatting, code order/folding, cross-block selection, async paths, safe links, literal HTML, narrow layout and exact source mapping");
    }

    private static void CheckSourceMapping()
    {
        const string source = "  \r\n# 原始标题\r\n\r\n```csharp\r\n  first();  \r\n```\r\n\r\n中间 **粗体**\r\n\r\n~~~text\r\nsecond\r\n~~~\r\n  ";
        var message = ContractMapping.ToMessage(new MessageView
        {
            MessageId = Guid.NewGuid(), ProjectId = Guid.NewGuid(), ThreadId = Guid.NewGuid(),
            AuthorPrincipalId = "synthetic-user", Kind = "text", Body = source,
            Mentions = [], CreatedAt = DateTimeOffset.UtcNow,
            Attachments =
            [
                new MessageAttachmentView
                {
                    AttachmentId = Guid.NewGuid(), Kind = "image", Name = "synthetic-image.png",
                    MediaType = "image/png", ByteSize = 1234, Width = 180, Height = 90,
                    StorageRef = "attachments/fixed-image-ref"
                },
                new MessageAttachmentView
                {
                    AttachmentId = Guid.NewGuid(), Kind = "file", Name = "synthetic-report.txt",
                    MediaType = "text/plain", ByteSize = 5678, StorageRef = "attachments/fixed-file-ref"
                }
            ]
        }, _ => null);
        Assert(message.Body == source && message.CodeBlock is null,
            "contract mapping split, trimmed or reordered the original Markdown source");
        Assert(message.HasAttachments && message.Attachments.Count == 2 &&
            message.Attachments[0] is { IsImage: true, Name: "synthetic-image.png", MediaType: "image/png", ByteSize: 1234, Width: 180, Height: 90 } &&
            message.Attachments[1] is { IsImage: false, Name: "synthetic-report.txt", MediaType: "text/plain", ByteSize: 5678 },
            "Markdown body mapping dropped, reordered or changed attachment metadata");
        var rendered = new SelectableMessage();
        RichText.SetText(rendered, message.Body);
        rendered.Measure(new Size(400, double.PositiveInfinity));
        Assert(RichText.GetText(rendered) == source, "rendering changed the authority of the original Markdown source");
    }

    private static async Task CheckBlocksAsync()
    {
        const string source = "# 合成 Markdown 标题\n\n正文 **粗体中的 *斜体*** 和 `inline code`。\n\n- 第一项\n- 第二项\n  - 嵌套项\n\n> 固定引用文字\n\n| 名称 | 数值 |\n| --- | ---: |\n| 固定项目 | 42 |\n\n```csharp\nfirst_block();\n```\n\n代码中间文字\n\n~~~text\nsecond_block\n~~~\n\n[安全网页](https://example.com/synthetic) 与 [邮件](mailto:synthetic@example.com)";
        var message = NewMessage(source);
        var window = Show(message, 700, 720);
        try
        {
            await ReadyAsync(message, "second_block");
            var elements = Content(message.Document).ToArray();
            var heading = elements.OfType<Paragraph>().First(p => Text(p).Contains("合成 Markdown 标题", StringComparison.Ordinal));
            Assert(heading.FontSize > message.FontSize, "Markdown heading has no heading typography");
            Assert(elements.OfType<System.Windows.Documents.List>().Count() >= 2, "nested Markdown lists were flattened");
            Assert(elements.OfType<Section>().Any(), "blockquote was not rendered as a native block");
            Assert(elements.OfType<Table>().Single().RowGroups.SelectMany(g => g.Rows).Count() == 2,
                "Markdown table header or data row was lost");
            var nested = elements.OfType<Run>().FirstOrDefault(r => r.Text.Contains("斜体", StringComparison.Ordinal));
            Assert(nested is not null && nested.FontWeight.ToOpenTypeWeight() >= 600 && nested.FontStyle == FontStyles.Italic,
                "nested bold and italic formatting was not inherited by the same text");
            Assert(elements.OfType<Run>().Any(r => r.Text.Contains("inline code", StringComparison.Ordinal)),
                "inline code disappeared from selectable document text");
            var visible = Text(message.Document);
            Assert(visible.IndexOf("first_block", StringComparison.Ordinal) < visible.IndexOf("代码中间文字", StringComparison.Ordinal) &&
                visible.IndexOf("代码中间文字", StringComparison.Ordinal) < visible.IndexOf("second_block", StringComparison.Ordinal),
                "multiple fenced blocks were moved out of their source order");
            var links = elements.OfType<Hyperlink>().ToArray();
            Assert(links.Any(l => Text(l).Contains("安全网页", StringComparison.Ordinal)) &&
                links.Any(l => Text(l).Contains("邮件", StringComparison.Ordinal)), "safe web or mail link did not remain interactive");

            // Select through native paragraph/list/table boundaries without touching the user's clipboard.
            message.Selection.Select(heading.ContentStart, message.Document.ContentEnd);
            var selected = message.Selection.Text;
            Assert(selected.Contains("第一项", StringComparison.Ordinal) && selected.Contains("固定项目", StringComparison.Ordinal) &&
                selected.Contains("second_block", StringComparison.Ordinal) && ApplicationCommands.Copy.CanExecute(null, message),
                "selection or copy availability did not cross native Markdown block boundaries");
            var document = message.Document;
            var first = document.Blocks.FirstBlock;
            RichText.SetNames(message, new object[0]);
            RichText.SetText(message, source);
            await Task.Delay(100);
            Assert(ReferenceEquals(document, message.Document) && ReferenceEquals(first, document.Blocks.FirstBlock),
                "equivalent Markdown bindings rebuilt an unchanged native document");
            Assert(message.Selection.Text == selected, "equivalent Markdown bindings reset a cross-block selection");
            message.Selection.Select(message.Document.ContentStart, message.Document.ContentStart);
            Save(window, "markdown-blocks-light.png");
            var dark = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Palette.Dark.xaml")
            };
            Application.Current.Resources.MergedDictionaries.Add(dark);
            try
            {
                window.UpdateLayout();
                Save(window, "markdown-blocks-dark.png");
            }
            finally { Application.Current.Resources.MergedDictionaries.Remove(dark); }
        }
        finally { window.Close(); }
    }

    private static async Task CheckLocalLinksAsync(string folder)
    {
        var root = Directory.CreateDirectory(Path.Combine(folder, "markdown-links")).FullName;
        File.WriteAllText(Path.Combine(root, "fixture.cs"), "fixed synthetic file");
        Directory.CreateDirectory(Path.Combine(root, "folder"));
        var empty = Directory.CreateDirectory(Path.Combine(root, "empty")).FullName;
        const string source = "# 跨块选区\n\n开头文字 [本地文件](fixture.cs)\n\n> 后一块 `fixture.cs` 与 [本地目录](folder/)\n\n末尾固定文字";
        var message = new SelectableMessage();
        RichText.SetFolder(message, root);
        RichText.SetText(message, source);
        var window = Show(message, 500, 500);
        try
        {
            window.UpdateLayout();
            message.Selection.Select(message.Document.ContentStart, message.Document.ContentEnd);
            var selected = message.Selection.Text;
            Assert(selected.Contains("跨块选区", StringComparison.Ordinal) && selected.Contains("末尾固定文字", StringComparison.Ordinal),
                "local-link fixture was not selectable before its async file probe");
            await UntilAsync(() => Links(message).Any(l => Text(l).Contains("本地文件", StringComparison.Ordinal)) &&
                Links(message).Any(l => Text(l).Contains("本地目录", StringComparison.Ordinal)), "local Markdown file and directory links were not resolved");
            Assert(message.Selection.Text == selected, "async Markdown local links changed a cross-block selection");
            Assert(Links(message).All(l => l.ContextMenu?.Items.Count == 3), "local Markdown links lost their existing path actions");
            var firstRun = Content(message.Document).OfType<Run>().First(r => r.Text.Contains("跨块选区", StringComparison.Ordinal));
            var lastRun = Content(message.Document).OfType<Run>().First(r => r.Text.Contains("末尾固定文字", StringComparison.Ordinal));
            message.Selection.Select(firstRun.ContentStart.GetPositionAtOffset(1)!, lastRun.ContentEnd.GetPositionAtOffset(-2)!);
            var partial = message.Selection.Text;
            Assert(partial.StartsWith("块选区", StringComparison.Ordinal) && partial.EndsWith("末尾固定", StringComparison.Ordinal),
                "partial selection fixture did not end inside text runs in different blocks");
            RichText.SetMentionBrushKey(message, "Brush.Bubble.MineMention");
            await UntilAsync(() => !ReferenceEquals(firstRun, Content(message.Document).OfType<Run>().First()),
                "Markdown brush change did not redraw the partial-selection fixture");
            Assert(message.Selection.Text == partial, "Markdown brush redraw changed a selection ending inside runs in different blocks");
            RichText.SetFolder(message, empty);
            await Task.Delay(250);
            Assert(!Links(message).Any(), "folder rebind retained Markdown links from the previous folder");
            Assert(message.Selection.Text == partial, "folder rebind changed the selected Markdown text");
            RichText.SetFolder(message, root);
            RichText.SetText(message, "# 已经换成另一条消息\n\n[不存在文件](missing.cs)");
            await ReadyAsync(message, "已经换成另一条消息");
            await Task.Delay(250);
            Assert(!Links(message).Any(), "an obsolete Markdown file probe attached a link to a different message");
        }
        finally { window.Close(); }
    }

    private static async Task CheckWindowsPathsAsync(string folder)
    {
        var root = Directory.CreateDirectory(Path.Combine(folder, "markdown-windows-paths")).FullName;
        var underscored = Path.Combine(root, "_fixture.cs");
        var config = Path.Combine(Directory.CreateDirectory(Path.Combine(root, ".config")).FullName, "file.cs");
        var quoted = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "folder with spaces")).FullName, "_fixture.cs");
        File.WriteAllText(underscored, "fixed synthetic source");
        File.WriteAllText(config, "fixed synthetic source");
        File.WriteAllText(quoted, "fixed synthetic source");
        var source = $"Windows路径保持原样：\n{underscored}\n{config}\n.config/file.cs\n\"{quoted}\"";
        var message = NewMessage(source);
        RichText.SetFolder(message, root);
        var window = Show(message, 560, 480);
        try
        {
            await ReadyAsync(message, "Windows路径保持原样");
            await UntilAsync(() => Links(message).Count() == 4, "unformatted Windows, dot-directory or quoted paths did not all resolve as Markdown resource links");
            var visible = Text(message.Document);
            foreach (var path in new[] { underscored, config, ".config/file.cs", $"\"{quoted}\"" })
            {
                Assert(visible.Contains(path, StringComparison.Ordinal), "Markdown consumed separators or punctuation in an unformatted resource path");
                Assert(Links(message).Any(l => Text(l).Contains(path, StringComparison.Ordinal)),
                    "an unformatted resource path lost its link or changed its visible characters");
            }
        }
        finally { window.Close(); }

        // Percent-encoded Windows separator (%5C) without a workspace folder must still probe real file links,
        // while ordinary slashless prose stays fast-skipped.
        var encodedDestination = underscored.Replace("\\", "%5C", StringComparison.Ordinal);
        var encodedMessage = NewMessage($"无工作目录编码路径：[编码目标]({encodedDestination})");
        var encodedWindow = Show(encodedMessage, 560, 240);
        try
        {
            await ReadyAsync(encodedMessage, "编码目标");
            await UntilAsync(() => Links(encodedMessage).Any(l => Text(l).Contains("编码目标", StringComparison.Ordinal)),
                "percent-encoded Windows file link (%5C) failed to resolve without a workspace folder");
        }
        finally { encodedWindow.Close(); }
    }

    private static async Task CheckAutoLinksAsync()
    {
        const string source = "裸网址 https://example.com/synthetic\n\n尖括号网址 <https://example.com/synthetic>";
        var message = NewMessage(source);
        var window = Show(message, 500, 300);
        try
        {
            await ReadyAsync(message, "尖括号网址");
            Assert(Links(message).Count() == 2 && Links(message).All(l => Text(l) == "https://example.com/synthetic"),
                "resource-path parsing stole bare or angle-bracketed HTTPS autolinks");
        }
        finally { window.Close(); }
    }

    private static async Task CheckPrivateDestinationsAsync(string folder)
    {
        var root = Directory.CreateDirectory(Path.Combine(folder, "markdown-private-paths")).FullName;
        var privateFile = Path.Combine(Directory.CreateDirectory(Path.Combine(root, ".harness")).FullName, "fixture.cs");
        File.WriteAllText(privateFile, "fixed private synthetic source");
        const string source = "[私有直接目标](.harness/fixture.cs)\n\n[私有编码目标](%2eharness%2ffixture.cs)\n\n.harness/fixture.cs";
        var message = NewMessage(source);
        RichText.SetFolder(message, root);
        var window = Show(message, 500, 300);
        try
        {
            await ReadyAsync(message, "私有编码目标");
            await Task.Delay(250);
            Assert(!Links(message).Any(), "literal or percent-encoded Markdown targets bypassed the private .harness path exclusion");
            Assert(Text(message.Document).Contains("私有直接目标", StringComparison.Ordinal) && RichText.GetText(message) == source,
                "rejecting private links discarded their readable label or original source");
        }
        finally { window.Close(); }
    }

    private static async Task CheckUntrustedMarkupAsync()
    {
        const string source = "<script>synthetic_no_execute()</script>\n\n<iframe src=\"https://example.com/synthetic\"></iframe>\n\n<Window xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" />\n\n[坏脚本](javascript:synthetic_no_execute) [坏数据](data:text/plain,fixture) [坏文件](file:///C:/fixture.exe) [坏协议](synthetic:fixture)\n\n![固定替代文字](https://example.com/must-not-be-downloaded.png)";
        var message = NewMessage(source);
        var window = Show(message, 540, 500);
        try
        {
            await ReadyAsync(message, "固定替代文字");
            await Task.Delay(150);
            var elements = Content(message.Document).ToArray();
            var plain = Text(message.Document);
            Assert(!plain.Contains("synthetic_no_execute()", StringComparison.Ordinal),
                "HTML script content was rendered instead of being ignored");
            Assert(RichText.GetText(message) == source, "filtering unsupported markup changed the original source");
            Assert(!elements.OfType<Hyperlink>().Any(), "an unsafe URI or remote Markdown image became an actionable link");
            Assert(!Visuals<Image>(message).Any() && !elements.OfType<BlockUIContainer>().Any(b => b.Child is Image) &&
                !elements.OfType<InlineUIContainer>().Any(b => b.Child is Image), "Markdown image source created a network-backed image control");
        }
        finally { window.Close(); }
    }

    private static async Task CheckNarrowLayoutAsync()
    {
        var source = "## 窄窗口表格与代码\n\n| 名称 | 长内容 |\n| --- | --- |\n| 固定 | " + new string('x', 150) + " |\n\n```text\n" +
            string.Join('\n', Enumerable.Range(1, 20).Select(i => $"fixed_line_{i:D2}: " + new string('w', 140))) + "\n```\n\n代码之后。";
        var message = NewMessage(source);
        var window = Show(message, 320, 640);
        try
        {
            await ReadyAsync(message, "代码之后");
            window.UpdateLayout();
            Assert(double.IsFinite(message.ActualWidth) && message.ActualWidth <= 300,
                "wide Markdown table or code escaped the narrow message viewport");
            Assert(Content(message.Document).OfType<Table>().Any(), "narrow table was not kept as native document content");
            // The code header's copy button comes first; pick the fold toggle by its label.
            var button = Content(message.Document).OfType<BlockUIContainer>().Select(b => b.Child).OfType<Button>()
                .FirstOrDefault(b => b.Content is string label && label.StartsWith("展开全部", StringComparison.Ordinal));
            Assert(button is not null, "long Markdown code block did not expose an expand/collapse control");
            Save(window, "markdown-narrow-collapsed.png");
            var before = Text(message.Document);
            button!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
            window.UpdateLayout();
            await Task.Delay(30);
            var after = Text(message.Document);
            Assert(after.Contains("fixed_line_20", StringComparison.Ordinal), "expanding a Markdown code block did not expose its last source line");
            Assert(!before.Contains("fixed_line_20", StringComparison.Ordinal), "long Markdown code was fully laid out before expansion");
            Assert(message.ActualWidth <= 300, "expanded code block overflowed a narrow message viewport");
            Save(window, "markdown-narrow-expanded.png");
        }
        finally { window.Close(); }
    }

    private static void CheckLargeMessage()
    {
        var source = string.Join("\n\n", Enumerable.Range(0, 160).Select(i =>
            $"### 固定段落 {i}\n\n这是合成性能数据 **粗体** 与 `inline`，用于检查重复测量不会重建正文。\n\n- 第一条固定项\n- 第二条固定项"));
        var message = NewMessage(source);
        var stopwatch = Stopwatch.StartNew();
        message.Measure(new Size(520, double.PositiveInfinity));
        stopwatch.Stop();
        var initial = stopwatch.Elapsed.TotalMilliseconds;
        var document = message.Document;
        var first = document.Blocks.FirstBlock;
        stopwatch.Restart();
        for (var i = 0; i < 12; i++)
        {
            message.InvalidateMeasure();
            message.Measure(new Size(360 + i * 12, double.PositiveInfinity));
        }
        stopwatch.Stop();
        Assert(ReferenceEquals(document, message.Document) && ReferenceEquals(first, document.Blocks.FirstBlock),
            "repeated width-only Markdown measures rebuilt the document");
        Console.WriteLine($"Markdown performance: source_chars={source.Length}, sections=160, initial_measure_ms={initial:F2}, repeat_measures=12, repeat_total_ms={stopwatch.Elapsed.TotalMilliseconds:F2}");
    }

    private static void CheckMultilineWidth()
    {
        var multiline = NewMessage("短行甲乙\n短行丙丁");
        var flattened = NewMessage("短行甲乙短行丙丁");
        multiline.Measure(new Size(600, double.PositiveInfinity));
        flattened.Measure(new Size(600, double.PositiveInfinity));
        Assert(Content(multiline.Document).OfType<LineBreak>().Any(), "multiline width fixture did not contain a native line break");
        Assert(multiline.DesiredSize.Width + 20 < flattened.DesiredSize.Width,
            "single-paragraph Markdown measured native line breaks as concatenated text");
    }

    private static async Task CheckBodyExpansionAsync()
    {
        var source = string.Join("\n\n", Enumerable.Range(0, 125).Select(i => $"固定延后段落 {i:D3}：正文分段展开验证。"));
        var message = NewMessage(source);
        var window = Show(message, 500, 420);
        try
        {
            await ReadyAsync(message, "固定延后段落 000");
            Assert(!Text(message.Document).Contains("固定延后段落 124", StringComparison.Ordinal),
                "a long Markdown report laid out its final block before explicit expansion");
            var count = 0;
            while (!Text(message.Document).Contains("固定延后段落 124", StringComparison.Ordinal) && count++ < 10)
            {
                Assert(RichText.GetText(message) == source, "folding Markdown report blocks shortened the stored source");
                var button = Content(message.Document).OfType<BlockUIContainer>().Select(b => b.Child).OfType<Button>()
                    .SingleOrDefault(b => Equals(b.Content, "展开后续正文"));
                Assert(button is not null, "partially rendered Markdown report lost its continuation button");
                button!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
                window.UpdateLayout();
                await Task.Delay(10);
            }
            Assert(Text(message.Document).Contains("固定延后段落 124", StringComparison.Ordinal) && RichText.GetText(message) == source,
                "expanding every report segment lost the last block or changed the original source");
            Assert(!Content(message.Document).OfType<BlockUIContainer>().Select(b => b.Child).OfType<Button>()
                .Any(b => Equals(b.Content, "展开后续正文")), "fully expanded report retained a redundant continuation button");
        }
        finally { window.Close(); }
    }

    private static async Task CheckLargeContainersAsync()
    {
        foreach (var table in new[] { false, true })
        {
            var prefix = table ? "table_row_" : "list_item_";
            var source = table
                ? "| 名称 | 数值 |\n| --- | ---: |\n" + string.Join('\n', Enumerable.Range(0, 85).Select(i => $"| {prefix}{i:D3} | {i} |"))
                : string.Join('\n', Enumerable.Range(0, 85).Select(i => $"- {prefix}{i:D3} 固定合成列表项"));
            var message = NewMessage(source);
            var stopwatch = Stopwatch.StartNew();
            message.Measure(new Size(520, double.PositiveInfinity));
            stopwatch.Stop();
            Console.WriteLine($"Markdown container performance: kind={(table ? "table" : "list")}, source_chars={source.Length}, data_rows=85, initial_measure_ms={stopwatch.Elapsed.TotalMilliseconds:F2}");

            IEnumerable<string> Labels() => (table
                ? Content(message.Document).OfType<TableRow>().Select(Text)
                : Content(message.Document).OfType<ListItem>().Select(Text))
                .Where(text => text.Contains(prefix, StringComparison.Ordinal));

            void CheckVisible(int expected)
            {
                var labels = Labels().ToArray();
                Assert(labels.Length == expected && labels.Distinct(StringComparer.Ordinal).Count() == expected,
                    "paged Markdown container lost or duplicated native data rows");
                Assert(RichText.GetText(message) == source, "paging a native Markdown container shortened its authoritative source");
            }

            // The table's header occupies one of the initial forty native rows.
            CheckVisible(table ? 39 : 40);
            Assert(!Text(message.Document).Contains(prefix + "084", StringComparison.Ordinal),
                "a large list or table rendered its last row before explicit expansion");
            var window = Show(message, 540, 400);
            try
            {
                var label = table ? "展开后续表格行" : "展开后续列表项";
                for (var expansion = 0; expansion < 2; expansion++)
                {
                    var button = Content(message.Document).OfType<BlockUIContainer>().Select(block => block.Child).OfType<Button>()
                        .SingleOrDefault(candidate => Equals(candidate.Content, label));
                    Assert(button is not null, "partially rendered native container lost its next-page button");
                    button!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
                    window.UpdateLayout();
                    CheckVisible(expansion == 0 ? (table ? 79 : 80) : 85);
                    if (expansion != 0) continue;

                    // A normal asynchronous reformat must retain the already expanded page.
                    var first = message.Document.Blocks.FirstBlock;
                    RichText.SetMentionBrushKey(message, "Brush.Bubble.MineMention");
                    await UntilAsync(() => !ReferenceEquals(first, message.Document.Blocks.FirstBlock),
                        "container paging fixture did not receive its brush redraw");
                    CheckVisible(table ? 79 : 80);
                }
                Assert(Text(message.Document).Contains(prefix + "084", StringComparison.Ordinal),
                    "two explicit container expansions did not reveal the final native row");
                Assert(!Content(message.Document).OfType<BlockUIContainer>().Select(block => block.Child).OfType<Button>()
                    .Any(candidate => Equals(candidate.Content, label)), "fully expanded native container retained a redundant next-page button");
            }
            finally { window.Close(); }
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
            Width = width, Height = height, ShowInTaskbar = false, ShowActivated = false,
            Title = "固定合成 Markdown 验证"
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.Surface.ReadingSolid");
        window.Show();
        window.UpdateLayout();
        return window;
    }

    private static Task ReadyAsync(SelectableMessage message, string value)
        => UntilAsync(() => Text(message.Document).Contains(value, StringComparison.Ordinal), "Markdown fixture did not render its expected final block");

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
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var descendant in Visuals<T>(child)) yield return descendant;
        }
    }

    private static void Save(Window window, string name)
    {
        var folder = Environment.GetEnvironmentVariable("HARNESSHUB_MARKDOWN_SCREENSHOTS");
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
