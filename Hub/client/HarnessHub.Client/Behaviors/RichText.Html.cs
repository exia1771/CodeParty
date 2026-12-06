using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using HarnessHub.Client.Controls;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Block = System.Windows.Documents.Block;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Behaviors;

public static partial class RichText
{
    [GeneratedRegex(@"&(?:#[0-9]{1,8}|#[xX][0-9a-fA-F]{1,8}|[A-Za-z][A-Za-z0-9]{1,31});", RegexOptions.CultureInvariant)]
    private static partial Regex EntityReference();

    [GeneratedRegex(@"[\t\n\f\r ]+", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlWhitespace();

    private sealed record HtmlDisplay(INode[] Nodes, Dictionary<INode, int> Keys);

    private static HtmlDisplay? BuildHtmlDisplay(MarkdownDocument document)
    {
        if (!Walk(document).Any(node => node is HtmlBlock or HtmlInline or HtmlEntityInline)) return null;
        // A parser alone has no resource loader, browsing context, script engine or CSS
        // engine. DOM nodes never reach WPF: only the constructors below are permitted.
        var parser = new HtmlParser(new HtmlParserOptions { IsScripting = false });
        var dom = parser.ParseDocument(Markdown.ToHtml(document, MessagePipeline));
        var pending = new Stack<(INode Node, int Depth)>(dom.ChildNodes.Select(node => (node, 0)));
        while (pending.TryPop(out var entry))
        {
            if (entry.Node is IElement element && DropHtml(element))
            {
                element.Parent?.RemoveChild(element);
                continue;
            }
            if (entry.Depth >= 32 && entry.Node is IElement)
            {
                // Bound native layout nesting without throwing away readable text. The
                // source remains intact, and decoded text is never reparsed as markup.
                entry.Node.Parent?.ReplaceChild(dom.CreateTextNode(HtmlCodeText(entry.Node)), entry.Node);
                continue;
            }
            foreach (var child in entry.Node.ChildNodes) pending.Push((child, entry.Depth + 1));
        }
        var nodes = (dom.Body?.ChildNodes ?? dom.ChildNodes).Where(IsHtmlFlowContent).ToArray();
        var keys = new Dictionary<INode, int>();
        var stack = new Stack<INode>(nodes.Reverse());
        while (stack.TryPop(out var node))
        {
            keys[node] = keys.Count + 1;
            foreach (var child in node.ChildNodes.Reverse()) stack.Push(child);
        }
        return new HtmlDisplay(nodes, keys);
    }

    private static bool IsHtmlContent(INode node) => node switch
    {
        IText text => !IsHtmlSpace(text.Data),
        IElement element when DropHtml(element) => false,
        IElement { LocalName: "br" or "hr" or "img" or "table" or "svg" or "video" or "audio" or "progress" or "meter" } => true,
        IElement { LocalName: "pre" or "code" } code => HtmlCodeText(code).Length > 0,
        IElement element => element.ChildNodes.Any(IsHtmlContent),
        _ => false
    };

    private static bool IsHtmlSpace(string text) => text.All(character => character is ' ' or '\t' or '\n' or '\r' or '\f');

    private static bool IsHtmlFlowContent(INode node)
    {
        if (IsHtmlContent(node)) return true;
        // Indentation between blocks contributes no visible text and must not consume a
        // page slot. A space between inline siblings remains meaningful ("A B").
        return node is IText && node.PreviousSibling is { } previous && node.NextSibling is { } next &&
            !(previous is IElement before && IsHtmlBlock(before)) &&
            !(next is IElement after && IsHtmlBlock(after));
    }

    private static bool DropHtml(IElement element) => element.LocalName is
        "script" or "style" or "iframe" or "object" or "embed" or "math" or
        "template" or "head" or "noscript" or "link" or "meta" or "base" or "form" or
        "input" or "button" or "select" or "textarea" or "canvas" or
        "frame" or "frameset" or "foreignObject" or "foreignobject";

    private static bool IsHtmlBlock(IElement element) => !IsHtmlEmbedded(element) && (element.LocalName is
        "p" or "div" or "section" or "article" or "header" or "footer" or "main" or
        "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "blockquote" or "pre" or
        "ul" or "ol" or "li" or "table" or "hr" or "details" or "summary" or
        "aside" or "figure" or "figcaption" or "address" or "nav" or "dl" or "dt" or "dd" ||
        element.Children.Any(IsHtmlBlock));

    /// <summary>Elements rendered as one native unit; their children are never laid out as text.</summary>
    private static bool IsHtmlEmbedded(IElement element) => element.LocalName is "svg" or "video" or "audio" or "progress" or "meter";

    private static string HtmlText(string text) => HtmlWhitespace().Replace(text, " ");

    private static string HtmlCodeText(INode node)
    {
        var result = new StringBuilder();
        var pending = new Stack<INode>();
        pending.Push(node);
        while (pending.TryPop(out var current))
        {
            if (current is IText text) { result.Append(text.Data); continue; }
            if (current is IElement element && DropHtml(element)) continue;
            if (current is IElement { LocalName: "br" }) { result.Append('\n'); continue; }
            foreach (var child in current.ChildNodes.Reverse()) pending.Push(child);
        }
        return result.ToString();
    }

    private static IEnumerable<MarkdownPart> HtmlParts(IEnumerable<INode> nodes, bool inQuote = false)
    {
        foreach (var node in nodes)
        {
            if (node is IText text)
            {
                var normalized = HtmlText(text.Data);
                yield return new MarkdownPart(normalized, InQuote: inQuote);
                if (normalized.StartsWith(' ')) yield return new MarkdownPart(normalized.TrimStart(' '), InQuote: inQuote);
                continue;
            }
            if (node is not IElement element || DropHtml(element)) continue;
            switch (element.LocalName)
            {
                case "pre":
                case "code":
                    yield return new MarkdownPart(element.LocalName == "pre" ? HtmlCodeText(element).TrimEnd('\n') : HtmlCodeText(element), Code: true);
                    continue;
                case "img":
                case "svg":
                case "progress":
                case "meter":
                    continue;
                case "video":
                case "audio":
                    if (HtmlMediaSource(element) is { } media) yield return new MarkdownPart(media, Destination: true);
                    continue;
                case "a" when element.GetAttribute("href") is { } href:
                    yield return new MarkdownPart(href, Destination: true);
                    break;
            }
            var childQuote = inQuote || element.LocalName == "blockquote";
            foreach (var part in HtmlParts(element.ChildNodes, childQuote)) yield return part;
        }
    }

    private static void RenderHtmlDocument(SelectableMessage target, MarkdownRender markdown,
        Dictionary<string, List<Token>> tokens, string brush, bool preserve)
    {
        var html = markdown.Html!;
        if (html.Nodes.Length == 1 && html.Nodes[0] is IElement { LocalName: "p" } paragraph &&
            !paragraph.Children.Any(IsHtmlBlock) && ReadHtmlAlignment(paragraph) is null)
        {
            target.ReplaceInlines(inlines =>
            {
                var span = new Span();
                ApplyHtmlColors(paragraph, span);
                ApplyHtmlTextStyles(paragraph, span);
                RenderHtmlInlines(paragraph.ChildNodes, span.Inlines, tokens, brush);
                inlines.Add(span);
            }, preserve);
            return;
        }
        target.ReplaceBlocks(blocks =>
        {
            RenderHtmlBlocks(html.Nodes.Take(markdown.VisibleBlocks), blocks, markdown, tokens, brush);
            if (html.Nodes.Length <= markdown.VisibleBlocks) return;
            var more = MoreButton(Loc.T("Chat.0049"));
            more.Click += (_, _) =>
            {
                markdown.VisibleBlocks += 40;
                RenderHtmlDocument(target, markdown, markdown.Applied ?? tokens, markdown.Brush ?? brush, preserve: true);
            };
            blocks.Add(new BlockUIContainer(more) { Margin = new Thickness(0, 5, 0, 7) });
        }, preserve);
    }

    private static void RenderHtmlBlocks(IEnumerable<INode> nodes, BlockCollection blocks, MarkdownRender markdown,
        Dictionary<string, List<Token>> tokens, string brush, bool inQuote = false)
    {
        Paragraph? pending = null;
        foreach (var node in nodes)
        {
            if (node is IElement dropped && DropHtml(dropped)) continue;
            if (node is not IElement element || !IsHtmlBlock(element))
            {
                if (node is IText whitespace && IsHtmlSpace(whitespace.Data) && pending is null) continue;
                if (node is not (IElement or IText)) continue;
                if (pending is null) { pending = MarkdownParagraph(); blocks.Add(pending); }
                RenderHtmlInlines([node], pending.Inlines, tokens, brush, inQuote: inQuote);
                continue;
            }
            pending = null;
            switch (element.LocalName)
            {
                case "p":
                case "h1": case "h2": case "h3": case "h4": case "h5": case "h6":
                case "summary":
                    var paragraph = MarkdownParagraph();
                    if (element.LocalName.StartsWith('h') && element.LocalName.Length == 2)
                    {
                        paragraph.FontSize = element.LocalName switch { "h1" => 23, "h2" => 20, "h3" => 17, _ => 15 };
                        paragraph.FontWeight = FontWeights.SemiBold;
                        paragraph.LineHeight = double.NaN;
                        paragraph.Margin = new Thickness(0, 5, 0, 8);
                    }
                    ApplyHtmlColors(element, paragraph);
                    ApplyHtmlBlockStyles(element, paragraph);
                    RenderHtmlInlines(element.ChildNodes, paragraph.Inlines, tokens, brush, inQuote: inQuote);
                    blocks.Add(paragraph);
                    break;
                case "pre":
                    var info = HtmlLanguage(element.Children.FirstOrDefault(child => child.LocalName == "code")) ?? HtmlLanguage(element);
                    var codeText = HtmlCodeText(element).TrimEnd('\n');
                    string? svgError = null;
                    if (IsSvgInfo(info) && TryAddSvgBlock(blocks, codeText, out svgError)) break;
                    var codeParagraph = AddCode(blocks, codeText, htmlKey(element), markdown, info,
                        IsSvgInfo(info) ? Loc.F("Chat.0050", svgError) : null);
                    ApplyHtmlColors(element, codeParagraph);
                    ApplyHtmlBlockStyles(element, codeParagraph);
                    break;
                case "details":
                    blocks.Add(RenderHtmlDetails(element, markdown, tokens, brush, inQuote));
                    break;
                case "ul": case "ol":
                    blocks.Add(RenderHtmlList(element, markdown, tokens, brush, inQuote));
                    break;
                case "table":
                    blocks.Add(RenderHtmlTable(element, markdown, tokens, brush, inQuote));
                    break;
                case "hr":
                    var rule = new Paragraph { FontSize = 1, LineHeight = 1, Margin = new Thickness(0, 6, 0, 9), BorderThickness = new Thickness(0, 0, 0, 1) };
                    SetThemeResource(rule, Block.BorderBrushProperty, "Brush.Border");
                    blocks.Add(rule);
                    break;
                case "blockquote" when HtmlCallout(element) is { } callout:
                    blocks.Add(RenderHtmlCallout(element, callout, markdown, tokens, brush, inQuote: true));
                    break;
                default:
                    var section = new Section();
                    var childQuote = inQuote || element.LocalName == "blockquote";
                    if (element.LocalName == "blockquote")
                    {
                        section.Margin = new Thickness(0, 4, 0, 8);
                        section.Padding = new Thickness(10, 0, 0, 0);
                        section.BorderThickness = new Thickness(3, 0, 0, 0);
                        SetThemeResource(section, Block.BorderBrushProperty, "Brush.Border");
                    }
                    ApplyHtmlColors(element, section);
                    ApplyHtmlBlockStyles(element, section);
                    AddHtmlPaged(element, section.Blocks, markdown, tokens, brush, inQuote: childQuote);
                    blocks.Add(section);
                    break;
            }
        }
        if (blocks.Count == 0) blocks.Add(new Paragraph { Margin = new Thickness(0) });
        int htmlKey(INode node) => markdown.Html!.Keys[node];
    }

    private static void AddHtmlPaged(IElement element, BlockCollection blocks, MarkdownRender markdown,
        Dictionary<string, List<Token>> tokens, string brush, INode? skip = null, bool inQuote = false)
    {
        var children = element.ChildNodes.Where(node => node != skip && IsHtmlFlowContent(node)).ToArray();
        var key = markdown.Html!.Keys[element];
        var visible = markdown.ContainerPages.GetValueOrDefault(key, 40);
        RenderHtmlBlocks(children.Take(visible), blocks, markdown, tokens, brush, inQuote);
        if (visible >= children.Length) return;
        var more = MoreButton(Loc.T("Chat.0049"));
        var tail = new BlockUIContainer(more);
        blocks.Add(tail);
        more.Click += (_, _) =>
        {
            blocks.Remove(tail);
            RenderHtmlBlocks(children.Skip(visible).Take(40), blocks, markdown, tokens, brush, inQuote);
            visible += 40;
            markdown.ContainerPages[key] = visible;
            if (visible < children.Length) blocks.Add(tail);
        };
    }

    private static System.Windows.Documents.List RenderHtmlList(IElement element, MarkdownRender markdown,
        Dictionary<string, List<Token>> tokens, string brush, bool inQuote = false)
    {
        var result = new System.Windows.Documents.List
        {
            Margin = new Thickness(0, 0, 0, 7), Padding = new Thickness(23, 0, 0, 0),
            MarkerStyle = element.LocalName == "ol" ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
            StartIndex = int.TryParse(element.GetAttribute("start"), out var start) ? Math.Clamp(start, 1, 1_000_000_000) : 1
        };
        ApplyHtmlColors(element, result);
        ApplyHtmlBlockStyles(element, result);
        var children = element.Children.Where(child => child.LocalName == "li").ToArray();
        var key = markdown.Html!.Keys[element];
        var visible = markdown.ContainerPages.GetValueOrDefault(key, 40);
        void AddItems(int from)
        {
            foreach (var child in children.Skip(from).Take(40))
            {
                var item = new ListItem { Margin = new Thickness(0, 0, 0, 3) };
                ApplyHtmlColors(child, item);
                ApplyHtmlBlockStyles(child, item);
                RenderHtmlBlocks(child.ChildNodes, item.Blocks, markdown, tokens, brush, inQuote);
                result.ListItems.Add(item);
            }
        }
        for (var from = 0; from < visible; from += 40) AddItems(from);
        if (visible >= children.Length) return result;
        var more = MoreButton(Loc.T("Chat.0051"));
        var tail = new ListItem();
        tail.Blocks.Add(new BlockUIContainer(more));
        result.ListItems.Add(tail);
        more.Click += (_, _) =>
        {
            result.ListItems.Remove(tail);
            AddItems(visible);
            visible += 40;
            markdown.ContainerPages[key] = visible;
            if (visible < children.Length) result.ListItems.Add(tail);
        };
        return result;
    }

    private static Block RenderHtmlTable(IElement element, MarkdownRender markdown, Dictionary<string, List<Token>> tokens, string brush,
        bool inQuote = false)
    {
        var result = new System.Windows.Documents.Table { CellSpacing = 0, Margin = new Thickness(0, 4, 0, 10) };
        ApplyHtmlColors(element, result);
        ApplyHtmlBlockStyles(element, result);
        var sourceRows = element.Children.SelectMany(child => child.LocalName is "thead" or "tbody" or "tfoot" ? child.Children.AsEnumerable() : new[] { child })
            .Where(row => row.LocalName == "tr").ToArray();
        var columns = sourceRows.Select(row => row.Children.Count(child => child.LocalName is "th" or "td")).DefaultIfEmpty(1).Max();
        for (var i = 0; i < columns; i++) result.Columns.Add(new TableColumn { Width = new GridLength(1, GridUnitType.Star) });
        var rows = new TableRowGroup();
        result.RowGroups.Add(rows);
        var key = markdown.Html!.Keys[element];
        var visible = markdown.ContainerPages.GetValueOrDefault(key, 40);
        var htmlTableOwner = SelectableMessage.CurrentThemeTarget;
        void AddRows(int from)
        {
            using var _ = SelectableMessage.UseThemeTarget(htmlTableOwner);
            foreach (var row in sourceRows.Skip(from).Take(40))
            {
                var targetRow = new TableRow();
                ApplyHtmlColors(row, targetRow);
                ApplyHtmlBlockStyles(row, targetRow);
                foreach (var cell in row.Children.Where(child => child.LocalName is "th" or "td"))
                {
                    var target = new TableCell { Padding = new Thickness(6, 4, 6, 4), BorderThickness = new Thickness(.5), FontWeight = cell.LocalName == "th" ? FontWeights.SemiBold : FontWeights.Normal };
                    SetThemeResource(target, TextElement.BackgroundProperty, "Brush.Surface.Sunken");
                    SetThemeResource(target, TextElement.ForegroundProperty, "Brush.Text");
                    SetThemeResource(target, TableCell.BorderBrushProperty, "Brush.Border");
                    ApplyHtmlColors(cell, target);
                    ApplyHtmlBlockStyles(cell, target);
                    RenderHtmlBlocks(cell.ChildNodes, target.Blocks, markdown, tokens, brush, inQuote);
                    targetRow.Cells.Add(target);
                }
                rows.Rows.Add(targetRow);
            }
        }
        for (var from = 0; from < visible; from += 40) AddRows(from);
        if (visible >= sourceRows.Length) return result;
        var section = new Section(result);
        var more = MoreButton(Loc.T("Chat.0052"));
        var tail = new BlockUIContainer(more);
        section.Blocks.Add(tail);
        more.Click += (_, _) =>
        {
            AddRows(visible);
            visible += 40;
            markdown.ContainerPages[key] = visible;
            if (visible >= sourceRows.Length) section.Blocks.Remove(tail);
        };
        return section;
    }

    private static void RenderHtmlInlines(IEnumerable<INode> nodes, InlineCollection target,
        Dictionary<string, List<Token>> tokens, string brush, bool allowLinks = true, bool inQuote = false)
    {
        foreach (var node in nodes)
        {
            if (node is IText text)
            {
                var value = HtmlText(text.Data);
                if (target.Count == 0 || target.LastInline is LineBreak) value = value.TrimStart(' ');
                AppendMarkdownText(target, value, tokens, brush, allowLinks, inQuote);
                continue;
            }
            if (node is not IElement element || DropHtml(element)) continue;
            switch (element.LocalName)
            {
                case "br": target.Add(new LineBreak()); continue;
                case "svg": target.Add(SvgInline(element)); continue;
                case "video": case "audio": target.Add(HtmlMediaCard(element, tokens)); continue;
                case "progress": case "meter": target.Add(ProgressInline(element)); continue;
                case "img":
                    var alternative = new Run(Loc.T("Chat.0053") + (element.GetAttribute("alt") ?? string.Empty));
                    ApplyHtmlColors(element, alternative);
                    ApplyHtmlTextStyles(element, alternative);
                    target.Add(alternative);
                    continue;
                case "code":
                    var code = HtmlCodeText(element);
                    var path = allowLinks && tokens.TryGetValue("c:" + code, out var files) ? files.FirstOrDefault().FullPath : null;
                    var codeInline = Code(code, path);
                    ApplyHtmlColors(element, codeInline);
                    ApplyHtmlTextStyles(element, codeInline);
                    if (codeInline is Hyperlink codeLink)
                        foreach (var run in codeLink.Inlines.OfType<Run>())
                        {
                            ApplyHtmlColors(element, run);
                            ApplyHtmlTextStyles(element, run);
                        }
                    target.Add(codeInline);
                    continue;
            }
            var span = new Span();
            ApplyHtmlColors(element, span);
            switch (element.LocalName)
            {
                case "b": case "strong": span.FontWeight = FontWeights.Bold; break;
                case "i": case "em": span.FontStyle = FontStyles.Italic; break;
                case "u": case "ins": span.TextDecorations = TextDecorations.Underline; break;
                case "s": case "del": case "strike": span.TextDecorations = TextDecorations.Strikethrough; break;
                case "sub": span.BaselineAlignment = BaselineAlignment.Subscript; span.FontSize = 11; break;
                case "sup": span.BaselineAlignment = BaselineAlignment.Superscript; span.FontSize = 11; break;
            }
            ApplyHtmlTextStyles(element, span);
            RenderHtmlInlines(element.ChildNodes, span.Inlines, tokens, brush, allowLinks && element.LocalName != "a",
                inQuote || element.LocalName == "blockquote");
            DecorateHtmlInline(element, span);
            if (element.LocalName == "a" && allowLinks && element.GetAttribute("href") is { } href)
            {
                if (TryWebUri(href, out var uri)) { target.Add(WebLink(span, uri!, brush)); continue; }
                if (tokens.TryGetValue("u:" + href, out var paths) && paths.FirstOrDefault().FullPath is { } file)
                {
                    var link = Link(new Run(), file, brush);
                    link.Inlines.Clear();
                    link.Inlines.Add(span);
                    target.Add(link);
                    continue;
                }
            }
            target.Add(span);
        }
    }
}
