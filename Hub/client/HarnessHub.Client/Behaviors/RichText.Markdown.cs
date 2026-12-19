using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Inline = System.Windows.Documents.Inline;
using Block = System.Windows.Documents.Block;
using WpfTable = System.Windows.Documents.Table;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Behaviors;

public static partial class RichText
{
    // Parse Markdown to an AST, then construct only our own WPF objects. Never load supplied
    // HTML/XAML, fetch images, or enable document-controlled parser extensions.
    private static readonly MarkdownPipeline MessagePipeline = CreateMessagePipeline();

    private static MarkdownPipeline CreateMessagePipeline()
    {
        var builder = new MarkdownPipelineBuilder().UsePipeTables()
            .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough).UseAutoLinks().UseSoftlineBreakAsHardlineBreak();
        builder.InlineParsers.Insert(0, new ResourcePathParser());
        return builder.Build();
    }

    private sealed class ResourcePathParser : InlineParser
    {
        public ResourcePathParser() => OpeningCharacters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz./\\@\"".ToCharArray();

        public override bool Match(InlineProcessor processor, ref StringSlice slice)
        {
            if (slice.Start > 0 && (char.IsLetterOrDigit(slice.Text[slice.Start - 1]) ||
                slice.Text[slice.Start - 1] is '_' or '@' or '/' or '\\' or '.' or '-')) return false;
            var match = PathPattern().Match(slice.Text, slice.Start);
            if (!match.Success || match.Index != slice.Start || match.Index + match.Length > slice.End + 1) return false;
            var value = match.Value;
            if (EntityReference().IsMatch(value)) return false;
            // Preserve path separators and underscores before Markdown treats them as
            // escapes/emphasis. Existence is still checked exclusively by the async probe.
            if (!value.Contains('/') && !value.Contains('\\')) return false;
            processor.Inline = new LiteralInline(value);
            slice.Start += value.Length;
            return true;
        }
    }

    private sealed class MarkdownRender(ParsedMarkdown parsed)
    {
        public string Source { get; } = parsed.Source;
        public MarkdownDocument Document { get; } = parsed.Document;
        public HtmlDisplay? Html { get; } = parsed.Html;
        public MarkdownPart[] Parts { get; } = parsed.Parts;
        public HashSet<int> ExpandedCode { get; } = [];
        public Dictionary<int, bool> ExpandedDetails { get; } = [];
        public Dictionary<int, int> ContainerPages { get; } = [];
        public Dictionary<int, ViewModels.Chat.MessageAttachmentViewModel> InlineWebCards { get; } = [];
        public int VisibleBlocks = 40;
        public Dictionary<string, List<Token>>? Applied;
        public string? Brush;
    }

    private static void StartMarkdown(SelectableMessage target, RenderState state, RenderRequest request, int version)
    {
        if (request.Text.Length > ProgressiveFirstCharacters)
        {
            StartLongRenderDiagnostic(state);
            SetPreparing(target, state.AppliedText != request.Text);
            if (state.AppliedText != request.Text)
                using (ChatScroll.HoldContentUpdate(target)) target.ReplaceInlines(_ => { }, false);
            state.Probe = new CancellationTokenSource();
            _ = PrepareLongMarkdownAsync(new WeakReference<SelectableMessage>(target), state, request, version, state.Probe.Token);
            return;
        }
        var markdown = state.Markdown;
        if (markdown?.Source != request.Text)
        {
            markdown = new MarkdownRender(GetParsedMarkdown(request.Text, background: false).GetAwaiter().GetResult());
            state.Markdown = markdown;
        }
        var parts = markdown.Parts;
        var tokens = BuildMarkdownTokens(parts, request.Names, null, false, default);
        ApplyMarkdown(target, state, request, markdown, tokens);
        if (CanSkipFileProbe(request))
        {
            state.Enriched = true;
            return;
        }
        state.Probe = new CancellationTokenSource();
        _ = EnrichMarkdownAsync(new WeakReference<SelectableMessage>(target), state, request,
            markdown, parts, version, state.Probe.Token);
    }

    private readonly record struct MarkdownPart(string Text, bool Code = false, bool Destination = false, bool InQuote = false)
    {
        public string Key => (Code ? "c:" : Destination ? "u:" : InQuote ? "q:" : "t:") + Text;
    }

    private static IEnumerable<MarkdownPart> MarkdownParts(MarkdownDocument document, HtmlDisplay? html)
    {
        if (html is not null)
        {
            foreach (var part in HtmlParts(html.Nodes)) yield return part;
            yield break;
        }
        foreach (var (node, inQuote) in WalkParts(document))
        {
            switch (node)
            {
                case LiteralInline literal: yield return new(literal.Content.ToString(), InQuote: inQuote); break;
                case CodeInline code: yield return new(code.Content, Code: true); break;
                case CodeBlock code: yield return new(code.Lines.ToString(), Code: true); break;
                case LinkInline { Url: { } url }: yield return new(url, Destination: true); break;
            }
        }
    }

    private static IEnumerable<MarkdownObject> Walk(MarkdownObject node)
    {
        yield return node;
        if (node is ContainerBlock blocks)
            foreach (var block in blocks)
                foreach (var child in Walk(block)) yield return child;
        else if (node is LeafBlock { Inline: { } inlines })
            foreach (var child in Walk(inlines)) yield return child;
        else if (node is ContainerInline container)
            for (var inline = container.FirstChild; inline is not null; inline = inline.NextSibling)
                foreach (var child in Walk(inline)) yield return child;
    }

    private static IEnumerable<(MarkdownObject Node, bool InQuote)> WalkParts(MarkdownObject node, bool inQuote = false)
    {
        yield return (node, inQuote);
        var nextQuote = inQuote || node is QuoteBlock;
        if (node is ContainerBlock blocks)
            foreach (var block in blocks)
                foreach (var child in WalkParts(block, nextQuote)) yield return child;
        else if (node is LeafBlock { Inline: { } inlines })
            foreach (var child in WalkParts(inlines, nextQuote)) yield return child;
        else if (node is ContainerInline container)
            for (var inline = container.FirstChild; inline is not null; inline = inline.NextSibling)
                foreach (var child in WalkParts(inline, nextQuote)) yield return child;
    }

    private static Dictionary<string, List<Token>> BuildMarkdownTokens(MarkdownPart[] parts,
        IReadOnlyList<string> names, WorkspaceIndex? index, bool resolveFiles, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, List<Token>>(StringComparer.Ordinal);
        if (!resolveFiles && names.Count == 0) return result;
        foreach (var part in parts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tokens = new List<Token>();
            if (part.Code || part.Destination)
            {
                // Code blocks are never scanned for clickable commands/mentions. Only a code
                // span consisting entirely of a real path retains the existing path action.
                var path = resolveFiles && !part.Text.Contains('\n') ? ResolveFile(index, DecodeDestination(part.Text, part.Destination)) : null;
                if (path is not null) tokens.Add(new Token(0, part.Text.Length, TokenKind.File, path));
            }
            else
            {
                AddInline(tokens, part.Text, 0, part.Text.Length, names, index, resolveFiles, cancellationToken,
                    allowMentions: !part.InQuote, checkQuotedLines: false);
            }
            if (tokens.Count != 0) result[part.Key] = tokens;
        }
        return result;
    }

    private static string DecodeDestination(string value, bool decode)
    {
        if (!decode) return value;
        try { return Uri.UnescapeDataString(value); }
        catch (UriFormatException) { return value; }
    }

    private static async Task EnrichMarkdownAsync(WeakReference<SelectableMessage> reference, RenderState state,
        RenderRequest request, MarkdownRender markdown, MarkdownPart[] parts, int version, CancellationToken cancellationToken)
    {
        try
        {
            var tokens = await Task.Run(() => BuildMarkdownTokens(parts, request.Names,
                WorkspaceIndex.For(request.Folder), true, cancellationToken), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!reference.TryGetTarget(out var target) || target.Dispatcher.HasShutdownStarted) return;
            await target.Dispatcher.InvokeAsync(() =>
            {
                if (cancellationToken.IsCancellationRequested || state.Unloaded ||
                    (int)target.GetValue(RenderVersionProperty) != version) return;
                ApplyMarkdown(target, state, request, markdown, tokens);
                state.Enriched = true;
                state.Probe?.Dispose();
                state.Probe = null;
            }, DispatcherPriority.Background, cancellationToken);
        }
        catch (OperationCanceledException) { }
    }

    private static void ApplyMarkdown(SelectableMessage target, RenderState state, RenderRequest request,
        MarkdownRender markdown, Dictionary<string, List<Token>> tokens)
    {
        if (markdown.Brush == request.Brush && markdown.Applied is { } previous &&
            tokens.Count == previous.Count && tokens.All(pair => previous.TryGetValue(pair.Key, out var old) && old.SequenceEqual(pair.Value))) return;

        var preserve = state.AppliedText == request.Text;
        if (markdown.Html is not null)
        {
            RenderHtmlDocument(target, markdown, tokens, request.Brush, preserve);
        }
        else if (markdown.Document.Count == 1 && markdown.Document[0] is ParagraphBlock paragraph)
        {
            target.ReplaceInlines(inlines => RenderMarkdownInlines(paragraph.Inline, inlines, tokens, request.Brush), preserve, request.Text);
        }
        else
        {
            RenderMarkdownDocument(target, markdown, tokens, request.Brush, preserve);
        }
        state.AppliedText = request.Text;
        markdown.Applied = tokens;
        markdown.Brush = request.Brush;
    }

    private static Paragraph MarkdownParagraph() => new() { Margin = new Thickness(0, 0, 0, 7) };

    private static void RenderMarkdownDocument(SelectableMessage target, MarkdownRender markdown,
        Dictionary<string, List<Token>> tokens, string brush, bool preserve)
    {
        target.ReplaceBlocks(blocks =>
        {
            RenderMarkdownBlocks(markdown.Document, blocks, markdown, tokens, brush, count: markdown.VisibleBlocks);
            if (markdown.Document.Count <= markdown.VisibleBlocks) return;
            // Keep first layout bounded for long reports. Expanding is explicit and never
            // changes the source used by message-level copy or the persisted message body.
            var button = MoreButton(Loc.T("Chat.0049"));
            System.Windows.Automation.AutomationProperties.SetName(button, Loc.T("Chat.0054"));
            button.Click += (_, _) =>
            {
                markdown.VisibleBlocks += 40;
                RenderMarkdownDocument(target, markdown, markdown.Applied ?? tokens, markdown.Brush ?? brush, preserve: true);
            };
            blocks.Add(new BlockUIContainer(button) { Margin = new Thickness(0, 5, 0, 7) });
        }, preserve, markdown.Source);
    }

    private static void RenderMarkdownBlocks(IEnumerable<Markdig.Syntax.Block> source, BlockCollection blocks, MarkdownRender markdown,
        Dictionary<string, List<Token>> tokens, string brush, int count = int.MaxValue, bool inQuote = false)
    {
        foreach (var block in source.Take(count))
        {
            switch (block)
            {
                case Markdig.Extensions.Tables.Table table:
                    blocks.Add(RenderMarkdownTable(table, markdown, tokens, brush, inQuote));
                    break;
                case HeadingBlock heading:
                    var title = MarkdownParagraph();
                    title.FontSize = heading.Level switch { 1 => 23, 2 => 20, 3 => 17, _ => 15 };
                    title.FontWeight = FontWeights.SemiBold;
                    title.LineHeight = double.NaN;
                    title.Margin = new Thickness(0, 5, 0, 8);
                    RenderMarkdownInlines(heading.Inline, title.Inlines, tokens, brush, inQuote: inQuote);
                    blocks.Add(title);
                    break;
                case ParagraphBlock paragraph:
                    var text = MarkdownParagraph();
                    RenderMarkdownInlines(paragraph.Inline, text.Inlines, tokens, brush, inQuote: inQuote);
                    blocks.Add(text);
                    break;
                case CodeBlock code:
                    AddMarkdownCode(blocks, code, markdown);
                    break;
                case QuoteBlock quote when MarkdownCallout(quote, markdown.Source) is { } callout:
                    var calloutSection = CalloutSection(callout.Kind);
                    if (callout.Remainder is not null)
                    {
                        var calloutText = MarkdownParagraph();
                        RenderMarkdownInlineSequence(callout.Remainder, calloutText.Inlines, tokens, brush, inQuote: true);
                        calloutSection.Blocks.Add(calloutText);
                    }
                    RenderMarkdownBlocks(quote.Skip(1), calloutSection.Blocks, markdown, tokens, brush, inQuote: true);
                    blocks.Add(calloutSection);
                    break;
                case QuoteBlock quote:
                    var section = new Section { Margin = new Thickness(0, 4, 0, 8), Padding = new Thickness(10, 0, 0, 0), BorderThickness = new Thickness(3, 0, 0, 0) };
                    SetThemeResource(section, Block.BorderBrushProperty, "Brush.Border");
                    RenderMarkdownBlocks(quote, section.Blocks, markdown, tokens, brush, inQuote: true);
                    blocks.Add(section);
                    break;
                case ListBlock list:
                    var items = new System.Windows.Documents.List
                    {
                        Margin = new Thickness(0, 0, 0, 7), Padding = new Thickness(23, 0, 0, 0),
                        MarkerStyle = list.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                        StartIndex = list.IsOrdered && int.TryParse(list.OrderedStart, out var start) ? Math.Max(1, start) : 1
                    };
                    var children = list.OfType<ListItemBlock>().ToArray();
                    var visibleItems = markdown.ContainerPages.GetValueOrDefault(list.Span.Start, 40);
                    var listThemeOwner = SelectableMessage.CurrentThemeTarget;
                    void AddItems(int from, int to)
                    {
                        using var _ = SelectableMessage.UseThemeTarget(listThemeOwner);
                        foreach (var child in children.Skip(from).Take(to - from))
                        {
                            var item = new ListItem { Margin = new Thickness(0, 0, 0, 3) };
                            RenderMarkdownBlocks(child, item.Blocks, markdown, tokens, brush, inQuote: inQuote);
                            items.ListItems.Add(item);
                        }
                    }
                    AddItems(0, visibleItems);
                    if (children.Length > visibleItems)
                    {
                        var more = MoreButton(Loc.T("Chat.0051"));
                        var tail = new ListItem();
                        tail.Blocks.Add(new BlockUIContainer(more));
                        items.ListItems.Add(tail);
                        more.Click += (_, _) =>
                        {
                            items.ListItems.Remove(tail);
                            AddItems(visibleItems, visibleItems + 40);
                            visibleItems += 40;
                            markdown.ContainerPages[list.Span.Start] = visibleItems;
                            if (visibleItems < children.Length) items.ListItems.Add(tail);
                        };
                    }
                    blocks.Add(items);
                    break;
                case ThematicBreakBlock:
                    var separator = new Paragraph { Margin = new Thickness(0, 6, 0, 9), BorderThickness = new Thickness(0, 0, 0, 1), FontSize = 1, LineHeight = 1 };
                    SetThemeResource(separator, Block.BorderBrushProperty, "Brush.Border");
                    blocks.Add(separator);
                    break;
                case ContainerBlock container:
                    RenderMarkdownBlocks(container, blocks, markdown, tokens, brush, inQuote: inQuote);
                    break;
            }
        }
        if (blocks.Count == 0) blocks.Add(new Paragraph { Margin = new Thickness(0) });
    }

    private static Block RenderMarkdownTable(Markdig.Extensions.Tables.Table table, MarkdownRender markdown,
        Dictionary<string, List<Token>> tokens, string brush, bool inQuote = false)
    {
        var result = new WpfTable { CellSpacing = 0, Margin = new Thickness(0, 4, 0, 10) };
        // Star columns wrap long cell text inside the bubble instead of widening the chat.
        var columnCount = table.OfType<Markdig.Extensions.Tables.TableRow>()
            .Select(row => row.Count).DefaultIfEmpty(1).Max();
        for (var i = 0; i < columnCount; i++) result.Columns.Add(new TableColumn { Width = new GridLength(1, GridUnitType.Star) });
        var rows = new TableRowGroup();
        var sourceRows = table.OfType<Markdig.Extensions.Tables.TableRow>().ToArray();
        var visibleRows = markdown.ContainerPages.GetValueOrDefault(table.Span.Start, 40);
        var tableThemeOwner = SelectableMessage.CurrentThemeTarget;
        void AddRows(int from, int to)
        {
            using var _ = SelectableMessage.UseThemeTarget(tableThemeOwner);
            foreach (var row in sourceRows.Skip(from).Take(to - from))
            {
                var targetRow = new System.Windows.Documents.TableRow();
                foreach (var cell in row.OfType<Markdig.Extensions.Tables.TableCell>())
                {
                    var targetCell = new System.Windows.Documents.TableCell { Padding = new Thickness(6, 4, 6, 4), BorderThickness = new Thickness(.5), FontWeight = row.IsHeader ? FontWeights.SemiBold : FontWeights.Normal };
                    SetThemeResource(targetCell, TextElement.BackgroundProperty, "Brush.Surface.Sunken");
                    SetThemeResource(targetCell, TextElement.ForegroundProperty, "Brush.Text");
                    SetThemeResource(targetCell, System.Windows.Documents.TableCell.BorderBrushProperty, "Brush.Border");
                    var columnIndex = targetRow.Cells.Count;
                    if (columnIndex < table.ColumnDefinitions.Count)
                        targetCell.TextAlignment = table.ColumnDefinitions[columnIndex].Alignment switch
                        {
                            TableColumnAlign.Center => TextAlignment.Center,
                            TableColumnAlign.Right => TextAlignment.Right,
                            _ => TextAlignment.Left
                        };
                    RenderMarkdownBlocks(cell, targetCell.Blocks, markdown, tokens, brush, inQuote: inQuote);
                    targetRow.Cells.Add(targetCell);
                }
                rows.Rows.Add(targetRow);
            }
        }
        AddRows(0, visibleRows);
        result.RowGroups.Add(rows);
        if (sourceRows.Length <= visibleRows) return result;
        var section = new Section(result);
        var more = MoreButton(Loc.T("Chat.0052"));
        var tail = new BlockUIContainer(more);
        section.Blocks.Add(tail);
        more.Click += (_, _) =>
        {
            AddRows(visibleRows, visibleRows + 40);
            visibleRows += 40;
            markdown.ContainerPages[table.Span.Start] = visibleRows;
            if (visibleRows >= sourceRows.Length) section.Blocks.Remove(tail);
        };
        return section;
    }

    private static Button MoreButton(string label)
    {
        var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(7, 3, 7, 3) };
        button.SetResourceReference(FrameworkElement.StyleProperty, "GhostButton");
        System.Windows.Automation.AutomationProperties.SetName(button, label);
        return button;
    }

    private static void AddMarkdownCode(BlockCollection blocks, CodeBlock code, MarkdownRender markdown)
    {
        var info = (code as FencedCodeBlock)?.Info;
        var source = code.Lines.ToString();
        string? error = null;
        if (IsSvgInfo(info) && TryAddSvgBlock(blocks, source, out error)) return;
        if (IsHtmlFenceInfo(info) && TryAddHtmlCardBlock(blocks, source, code.Span.Start, markdown)) return;
        AddCode(blocks, source, code.Span.Start, markdown, info, IsSvgInfo(info) ? Loc.F("Chat.0050", error) : null);
    }

    private static void RenderMarkdownInlines(ContainerInline? source, InlineCollection target,
        Dictionary<string, List<Token>> tokens, string brush, bool allowLinks = true, bool inQuote = false)
    {
        if (source is null) return;
        RenderMarkdownInlineSequence(source.FirstChild, target, tokens, brush, allowLinks, inQuote);
    }

    private static void RenderMarkdownInlineSequence(Markdig.Syntax.Inlines.Inline? first, InlineCollection target,
        Dictionary<string, List<Token>> tokens, string brush, bool allowLinks = true, bool inQuote = false)
    {
        for (var inline = first; inline is not null; inline = inline.NextSibling)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    AppendMarkdownText(target, literal.Content.ToString(), tokens, brush, allowLinks, inQuote);
                    break;
                case CodeInline code:
                    var path = allowLinks && tokens.TryGetValue("c:" + code.Content, out var paths) ? paths.FirstOrDefault().FullPath : null;
                    target.Add(Code(code.Content, path));
                    break;
                case LineBreakInline:
                    target.Add(new LineBreak());
                    break;
                case EmphasisInline emphasis:
                    var span = new Span();
                    if (emphasis.DelimiterChar == '~') span.TextDecorations = TextDecorations.Strikethrough;
                    else if (emphasis.DelimiterCount >= 2) span.FontWeight = FontWeights.Bold;
                    else span.FontStyle = FontStyles.Italic;
                    RenderMarkdownInlines(emphasis, span.Inlines, tokens, brush, allowLinks, inQuote);
                    target.Add(span);
                    break;
                case LinkInline media when allowLinks && IsVideoMedia(media.Url) is { } mediaIsVideo:
                    var mediaUrl = media.Url!;
                    var mediaFile = tokens.TryGetValue("u:" + mediaUrl, out var mediaFiles) ? mediaFiles.FirstOrDefault().FullPath : null;
                    target.Add(MediaCard(mediaUrl, mediaIsVideo, mediaFile, MarkdownPlainText(media)));
                    break;
                case LinkInline link:
                    var destination = link.Url ?? string.Empty;
                    Inline? renderedLink = null;
                    var label = new Span();
                    RenderMarkdownInlines(link, label.Inlines, tokens, brush, allowLinks: false, inQuote: inQuote);
                    if (!link.IsImage && allowLinks)
                    {
                        if (TryWebUri(destination, out var uri)) renderedLink = WebLink(label, uri!, brush);
                        else if (tokens.TryGetValue("u:" + destination, out var files) && files.FirstOrDefault().FullPath is { } file)
                        {
                            var fileLink = Link(new Run(), file, brush);
                            fileLink.Inlines.Clear();
                            fileLink.Inlines.Add(label);
                            renderedLink = fileLink;
                        }
                    }
                    if (link.IsImage) target.Add(new Run(Loc.T("Chat.0053")));
                    target.Add(renderedLink ?? label);
                    break;
                case AutolinkInline auto:
                    var url = auto.IsEmail ? "mailto:" + auto.Url : auto.Url;
                    target.Add(allowLinks && TryWebUri(url, out var autoUri) ? WebLink(new Run(auto.Url), autoUri!, brush) : new Run(auto.Url));
                    break;
                case HtmlEntityInline entity:
                    target.Add(new Run(entity.Transcoded.ToString()));
                    break;
                case ContainerInline container:
                    RenderMarkdownInlines(container, target, tokens, brush, allowLinks, inQuote);
                    break;
            }
        }
    }

    private static void AppendMarkdownText(InlineCollection target, string text, Dictionary<string, List<Token>> segments, string brush,
        bool allowLinks, bool inQuote = false)
    {
        var position = 0;
        if (segments.TryGetValue((inQuote ? "q:" : "t:") + text, out var tokens))
            foreach (var token in tokens)
            {
                if (token.Kind == TokenKind.File && !allowLinks) continue;
                if (token.Start > position) target.Add(new Run(text[position..token.Start]));
                var value = text.Substring(token.Start, token.Length);
                target.Add(token.Kind == TokenKind.File ? FileLink(value, token.FullPath!, brush) : Mention(value, brush));
                position = token.Start + token.Length;
            }
        if (position < text.Length) target.Add(new Run(text[position..]));
    }

    private static bool TryWebUri(string destination, out Uri? uri)
    {
        uri = null;
        if (destination.Any(char.IsControl) || !Uri.TryCreate(destination, UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme is not ("http" or "https" or "mailto")) return false;
        uri = parsed;
        return true;
    }

    private static Hyperlink WebLink(Inline label, Uri uri, string brush)
    {
        var result = new Hyperlink(label) { Cursor = Cursors.Hand, Focusable = true, TextDecorations = null };
        SetThemeResource(result, TextElement.ForegroundProperty, brush);
        result.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        };
        result.MouseEnter += (_, _) => result.TextDecorations = TextDecorations.Underline;
        result.MouseLeave += (_, _) => result.TextDecorations = null;
        System.Windows.Automation.AutomationProperties.SetName(result, Loc.F("Chat.0055", uri.AbsoluteUri));
        return result;
    }
}
