using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;

internal static class ProgressiveMarkdownChecks
{
    public static async Task RunAsync(string folder)
    {
        await CheckLongPlainTextAsync(folder);
        await CheckSemanticParagraphAsync();
        await CheckBlocksAndRecycleAsync();
        Console.WriteLine("PASS: progressive native Markdown preserves full paragraph text, graphemes, formatting, links, selection, shared AST reuse and recycled-control cancellation");
    }

    private static async Task CheckLongPlainTextAsync(string folder)
    {
        const string file = "long-plain-fixture.txt";
        System.IO.File.WriteAllText(System.IO.Path.Combine(folder, file), "synthetic");
        var source = new string('a', 511) + "e\u0301" + new string('b', 4200)
            + " **literal** @TestFriend " + new string('c', 6000) + " " + file;
        var body = new SelectableMessage();
        RichText.SetIsPlainText(body, true);
        RichText.SetSelfName(body, "TestFriend");
        RichText.SetText(body, source);
        body.Measure(new Size(520, double.PositiveInfinity));
        var firstLength = Text(body).Length - 2; // TextRange includes the paragraph's final CRLF.
        Assert(firstLength is >= 4096 and < 4096 + 512 && !RichText.GetIsPreparing(body),
            $"the initial layout should stop at the first complete slice after 4K (length={firstLength})");
        var paragraph = (Paragraph)body.Document.Blocks.FirstBlock;
        Assert(paragraph.Inlines.FirstInline is Run { Text.Length: 511 }, "a chunk split a combining sequence");
        var first = (Run)paragraph.Inlines.FirstInline;
        body.Selection.Select(first.ContentStart.GetPositionAtOffset(4)!, first.ContentStart.GetPositionAtOffset(14)!);
        // Workspace bindings can arrive after the first measure, before queued appends run.
        RichText.SetFolder(body, folder);
        var window = Show(body);
        try
        {
            await UntilAsync(() => paragraph.Inlines.OfType<Hyperlink>().Any(), "long literal text lost file discovery");
            Assert(Text(body) == source + "\r\n" && body.Document.Blocks.Count == 1
                && body.Selection.Text == new string('a', 10), "literal markup, paragraph or selection changed");
            Assert(paragraph.Inlines.OfType<Run>().Any(run => run.Text == "@TestFriend" && run.FontWeight == FontWeights.SemiBold),
                "long literal text lost the mention");
            var all = new string('z', 14000);
            RichText.SetText(body, all);
            body.Measure(new Size(520, double.PositiveInfinity));
            ApplicationCommands.SelectAll.Execute(null, body);
            Assert(body.Selection.Text.TrimEnd('\r', '\n') == all, "Ctrl+A selected only the first literal chunk");
            RichText.SetText(body, new string('d', 16000));
            body.Measure(new Size(520, double.PositiveInfinity));
            RichText.SetText(body, "replacement");
            body.Measure(new Size(520, double.PositiveInfinity));
            await body.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Assert(Text(body) == "replacement\r\n", "a queued literal append wrote into a recycled body");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: progressive plain text, graphemes, literal markup, mentions, file links, selection and recycling");
    }

    private static async Task CheckSemanticParagraphAsync()
    {
        var prefix = new string('a', 511) + "👩‍💻e\u0301" + new string('b', 3800);
        var suffix = new string('c', 8500) + " FIXED_PROGRESSIVE_END";
        var source = prefix + " **STRONG** [safe link](https://example.com/fixed-progressive) `inline_value` " + suffix;
        var expected = prefix + " STRONG safe link inline_value " + suffix;
        var body = new SelectableMessage();
        var firstCharacters = -1;
        var firstChunkSkippedNaturalWidth = false;
        var descriptor = DependencyPropertyDescriptor.FromProperty(RichText.IsPreparingProperty, typeof(SelectableMessage))
            ?? throw new InvalidOperationException("Missing preparation state descriptor");
        void OnReady(object? sender, EventArgs args)
        {
            if (RichText.GetIsPreparing(body) || firstCharacters >= 0) return;
            firstCharacters = Text(body).Length;
            body.Measure(new Size(520, double.PositiveInfinity));
            firstChunkSkippedNaturalWidth = typeof(SelectableMessage).GetField("_widthCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(body) is null;
            // A selection made after the first visible chunk must survive every subsequent append.
            if (((Paragraph)body.Document.Blocks.FirstBlock).Inlines.FirstInline is Run run)
                body.Selection.Select(run.ContentStart.GetPositionAtOffset(10)!, run.ContentStart.GetPositionAtOffset(30)!);
        }
        descriptor.AddValueChanged(body, OnReady);
        RichText.SetText(body, source);
        body.Measure(new Size(520, double.PositiveInfinity));
        Assert(RichText.GetIsPreparing(body), "a cache miss exposed an empty long document as ready");
        var window = Show(body);
        try
        {
            await UntilAsync(() => Text(body).Contains("FIXED_PROGRESSIVE_END", StringComparison.Ordinal), "long paragraph never completed automatically");
            Assert(firstCharacters is >= 3500 and <= 4600 && firstCharacters < expected.Length,
                $"the first semantic chunk was not approximately 4k characters ({firstCharacters})");
            Assert(firstChunkSkippedNaturalWidth, "a known long source measured its first 4096-character chunk at unwrapped natural width");
            Assert(Text(body) == expected + "\r\n" && RichText.GetText(body) == source && body.Document.Blocks.Count == 1,
                "progressive rendering changed paragraph separators, decoded text or authoritative Markdown source");
            Assert(body.Selection.Text == new string('a', 20), "a progressive append changed the selected character range");
            var inlines = Inlines(((Paragraph)body.Document.Blocks.FirstBlock).Inlines).ToArray();
            Assert(inlines.OfType<Span>().Any(span => span.FontWeight == FontWeights.Bold && new TextRange(span.ContentStart, span.ContentEnd).Text == "STRONG")
                && inlines.OfType<Hyperlink>().Any(link => new TextRange(link.ContentStart, link.ContentEnd).Text == "safe link"),
                "semantic formatting or a Markdown link crossing later chunks was lost");
            var parsed = ParseCount();
            var second = new SelectableMessage();
            RichText.SetText(second, source);
            window.Content = second;
            await UntilAsync(() => Text(second).Contains("FIXED_PROGRESSIVE_END", StringComparison.Ordinal), "recycled Markdown cache hit never completed");
            Assert(ParseCount() == parsed && Text(second) == expected + "\r\n", "another control reparsed or mutated the shared AST");
            window.Content = body;
            body.Focusable = false;
            var originalBlock = body.Document.Blocks.FirstBlock;
            RichText.SetMentionBrushKey(body, "Brush.Bubble.MineMention");
            await UntilAsync(() => !ReferenceEquals(originalBlock, body.Document.Blocks.FirstBlock)
                && Text(body) == expected + "\r\n" && body.Selection.Text == new string('a', 20),
                "reformatting an unfocused long document failed to restore its nonempty character selection");
        }
        finally { descriptor.RemoveValueChanged(body, OnReady); window.Close(); }
    }

    private static async Task CheckBlocksAndRecycleAsync()
    {
        var source = "# Fixed heading\n\n" + string.Join("\n\n", Enumerable.Range(0, 12).Select(index =>
            new string((char)('a' + index), 1200) + " **fixed block**"))
            + "\n\n- first list item\n- second list item\n\n| left | right |\n| --- | ---: |\n| fixed cell | 2 |\n\nFIXED_BLOCK_END";
        var body = new SelectableMessage();
        RichText.SetText(body, source);
        var window = Show(body);
        try
        {
            await UntilAsync(() => Text(body).Contains("FIXED_BLOCK_END", StringComparison.Ordinal), "semantic blocks were truncated or required explicit expansion");
            Assert(body.Document.Blocks.OfType<System.Windows.Documents.List>().Single().ListItems.Count == 2
                && body.Document.Blocks.OfType<Table>().Single().RowGroups[0].Rows.Count == 2,
                "progressive native lists or tables changed their structure");
            Assert(RichText.GetText(body) == source, "progressive multi-block rendering changed source mapping");
            // Start a fresh background parse and recycle before it can apply its first chunk.
            var obsolete = new string('x', 28000) + " FIXED_OBSOLETE_END";
            RichText.SetText(body, obsolete);
            body.Measure(new Size(520, double.PositiveInfinity));
            RichText.SetText(body, "**FIXED_REPLACEMENT**");
            await UntilAsync(() => Text(body) == "FIXED_REPLACEMENT\r\n", "recycled control did not render the new source");
            await Task.Delay(120);
            Assert(Text(body) == "FIXED_REPLACEMENT\r\n" && !RichText.GetIsPreparing(body),
                "an obsolete parse or queued append wrote into a recycled control");
        }
        finally { window.Close(); }
    }

    private static IEnumerable<Inline> Inlines(InlineCollection source)
    {
        foreach (var inline in source)
        {
            yield return inline;
            if (inline is Span span) foreach (var nested in Inlines(span.Inlines)) yield return nested;
        }
    }
    private static long ParseCount() => (long)typeof(RichText).GetProperty("MarkdownParseCount", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
    private static string Text(SelectableMessage body) => new TextRange(body.Document.ContentStart, body.Document.ContentEnd).Text;
    private static Window Show(SelectableMessage body)
    {
        var window = new Window { Content = body, Width = 560, Height = 420, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        return window;
    }
    private static async Task UntilAsync(Func<bool> ready, string message)
    {
        var timeout = DateTime.UtcNow.AddSeconds(10);
        while (!ready() && DateTime.UtcNow < timeout) await Task.Delay(10);
        Assert(ready(), message);
    }
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + message);
    }
}
