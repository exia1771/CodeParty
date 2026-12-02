using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Block = System.Windows.Documents.Block;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Behaviors;

public static partial class RichText
{
    private const int ProgressiveFirstCharacters = 4096;
    private const int ProgressiveSliceCharacters = 512;

    private static async Task PrepareLongMarkdownAsync(WeakReference<SelectableMessage> reference, RenderState state,
        RenderRequest request, int version, CancellationToken token)
    {
        try
        {
            var parsed = await GetParsedMarkdown(request.Text, background: true).WaitAsync(token).ConfigureAwait(false);
            // Resolve paths and mentions before constructing the long document, rather than rebuilding it a second time.
            var tokens = await Task.Run(() =>
            {
                var diagnostic = BeginRenderDiagnostic(request.Text.Length);
                try { return BuildMarkdownTokens(parsed.Parts, request.Names, WorkspaceIndex.For(request.Folder), true, token); }
                finally { EndRenderDiagnostic(RenderMetric.Tokens, diagnostic); }
            }, token).ConfigureAwait(false);
            if (!reference.TryGetTarget(out var target) || target.Dispatcher.HasShutdownStarted) return;
            await target.Dispatcher.InvokeAsync(() =>
            {
                if (!CurrentMarkdown(target, state, version, token)) return;
                var diagnostic = BeginRenderDiagnostic(request.Text.Length);
                try
                {
                var markdown = state.Markdown?.Source == request.Text ? state.Markdown : new MarkdownRender(parsed);
                state.Markdown = markdown;
                var preserve = state.AppliedText == request.Text;
                var selection = preserve ? target.CaptureSelectionOffsets() : ((int Start, int End, int Revision)?)null;
                using var initialHold = ChatScroll.HoldContentUpdate(target);
                if (markdown.Html is not null)
                {
                    // The sanitized HTML renderer retains its native embedded controls and per-element semantics.
                    RenderHtmlDocument(target, markdown, tokens, request.Brush, preserve);
                    FinishMarkdown(target, state, request, markdown, tokens);
                    return;
                }
                target.ReplaceBlocks(_ => { }, preserveSelection: false);
                var blocks = target.Document.Blocks;
                // ReplaceBlocks supplies a safe empty paragraph. Reuse it for one-paragraph messages so no extra CRLF appears.
                if (markdown.Document.Count == 1 && markdown.Document[0] is ParagraphBlock paragraph)
                    state.Chunks = MarkdownInlineSteps(paragraph.Inline?.FirstChild,
                        ((Paragraph)blocks.FirstBlock).Inlines, tokens, request.Brush).GetEnumerator();
                else
                {
                    blocks.Clear();
                    state.Chunks = MarkdownBlockSteps(markdown.Document, blocks, markdown, tokens, request.Brush).GetEnumerator();
                }
                state.AppliedText = request.Text;
                RunMarkdownChunk(target, state, request, markdown, tokens, version, token, first: true, selection);
                }
                finally { EndRenderDiagnostic(RenderMetric.InitialChunk, diagnostic); }
            }, DispatcherPriority.Background, token);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!reference.TryGetTarget(out var target) || target.Dispatcher.HasShutdownStarted) return;
            try
            {
                await target.Dispatcher.InvokeAsync(() =>
                {
                    if (CurrentMarkdown(target, state, version, token)) FailMarkdown(target, state, request);
                }, DispatcherPriority.Background, token);
            }
            catch (OperationCanceledException) { }
        }
    }

    private static bool CurrentMarkdown(SelectableMessage target, RenderState state, int version, CancellationToken token) =>
        !token.IsCancellationRequested && !state.Unloaded && (int)target.GetValue(RenderVersionProperty) == version;

    private static void RunMarkdownChunk(SelectableMessage target, RenderState state, RenderRequest request,
        MarkdownRender markdown, Dictionary<string, List<Token>> tokens, int version, CancellationToken token,
        bool first, (int Start, int End, int Revision)? selection)
    {
        if (!CurrentMarkdown(target, state, version, token)) return;
        var diagnostic = first ? default : BeginRenderDiagnostic(request.Text.Length);
        try { RunMarkdownChunkCore(target, state, request, markdown, tokens, version, token, first, selection); }
        catch (Exception)
        {
            if (CurrentMarkdown(target, state, version, token)) FailMarkdown(target, state, request);
        }
        finally { EndRenderDiagnostic(RenderMetric.AppendChunk, diagnostic); }
    }

    private static void FailMarkdown(SelectableMessage target, RenderState state, RenderRequest request)
    {
        state.Progress?.Abort();
        state.Progress = null;
        state.Chunks?.Dispose();
        state.Chunks = null;
        try
        {
            // A failed formatter must not leave the conversation covered indefinitely. Literal native text remains
            // selectable and safe; no source, exception text or file contents are logged or executed.
            using (ChatScroll.HoldContentUpdate(target))
                target.ReplaceInlines(inlines => inlines.Add(new Run(request.Text)), state.AppliedText == request.Text);
            state.AppliedText = request.Text;
            state.Enriched = true;
        }
        finally
        {
            state.Probe?.Dispose();
            state.Probe = null;
            StopLongRenderDiagnostic(state, failed: true);
            SetPreparing(target, false);
        }
    }

    private static void RunMarkdownChunkCore(SelectableMessage target, RenderState state, RenderRequest request,
        MarkdownRender markdown, Dictionary<string, List<Token>> tokens, int version, CancellationToken token,
        bool first, (int Start, int End, int Revision)? selection)
    {
        state.Progress = null;
        if (!CurrentMarkdown(target, state, version, token) || state.Chunks is not { } chunks) return;
        if (ChatInput.GetIsComposing(target))
        {
            state.Progress = target.Dispatcher.BeginInvoke(DispatcherPriority.Background,
                () => RunMarkdownChunk(target, state, request, markdown, tokens, version, token, first, selection));
            return;
        }
        var complete = false;
        using (ChatScroll.HoldContentUpdate(target))
        {
            target.AppendDocumentContent(() =>
            {
                var timer = Stopwatch.StartNew();
                var characters = 0;
                // At least one semantic step makes progress. Initial display is approximately 4k; later batches are smaller
                // and bounded by elapsed construction time so input/rendering gets a turn between additions.
                var budget = first ? ProgressiveFirstCharacters : 1024;
                while (characters < budget && (first || timer.Elapsed.TotalMilliseconds < 6))
                {
                    if (!chunks.MoveNext()) { complete = true; break; }
                    characters += Math.Max(1, chunks.Current);
                }
            });
            SetPreparing(target, false);
            FirstChunkDiagnostic(state);
        }
        if (complete)
        {
            chunks.Dispose();
            state.Chunks = null;
            if (selection is { } saved && target.SelectionRevision == saved.Revision)
                target.RestoreSelectionOffsets(saved.Start, saved.End);
            FinishMarkdown(target, state, request, markdown, tokens);
            return;
        }
        state.Progress = target.Dispatcher.BeginInvoke(DispatcherPriority.Background,
            () => RunMarkdownChunk(target, state, request, markdown, tokens, version, token, false, selection));
    }

    private static void FinishMarkdown(SelectableMessage target, RenderState state, RenderRequest request,
        MarkdownRender markdown, Dictionary<string, List<Token>> tokens)
    {
        state.AppliedText = request.Text;
        markdown.Applied = tokens;
        markdown.Brush = request.Brush;
        state.Enriched = true;
        state.Probe?.Dispose();
        state.Probe = null;
        StopLongRenderDiagnostic(state, completed: true);
        SetPreparing(target, false);
    }

    private static IEnumerable<int> MarkdownInlineSteps(Markdig.Syntax.Inlines.Inline? first, InlineCollection target,
        Dictionary<string, List<Token>> tokens, string brush, bool allowLinks = true, bool inQuote = false)
    {
        for (var inline = first; inline is not null; inline = inline.NextSibling)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    foreach (var work in MarkdownTextSteps(target, literal.Content.ToString(), tokens, brush, allowLinks, inQuote)) yield return work;
                    break;
                case CodeInline code:
                    var path = allowLinks && tokens.TryGetValue("c:" + code.Content, out var paths) ? paths.FirstOrDefault().FullPath : null;
                    if (path is not null) { target.Add(Code(code.Content, path)); yield return code.Content.Length; break; }
                    foreach (var (start, length) in TextSlices(code.Content, 0, code.Content.Length))
                    {
                        target.Add(Code(code.Content.Substring(start, length), null));
                        yield return length;
                    }
                    break;
                case LineBreakInline:
                    target.Add(new LineBreak());
                    yield return 1;
                    break;
                case EmphasisInline emphasis:
                    var span = new Span();
                    if (emphasis.DelimiterChar == '~') span.TextDecorations = TextDecorations.Strikethrough;
                    else if (emphasis.DelimiterCount >= 2) span.FontWeight = FontWeights.Bold;
                    else span.FontStyle = FontStyles.Italic;
                    target.Add(span);
                    foreach (var work in MarkdownInlineSteps(emphasis.FirstChild, span.Inlines, tokens, brush, allowLinks, inQuote)) yield return work;
                    break;
                case LinkInline media when allowLinks && IsVideoMedia(media.Url) is { } mediaIsVideo:
                    var mediaUrl = media.Url!;
                    var mediaFile = tokens.TryGetValue("u:" + mediaUrl, out var mediaFiles) ? mediaFiles.FirstOrDefault().FullPath : null;
                    target.Add(MediaCard(mediaUrl, mediaIsVideo, mediaFile, MarkdownPlainText(media)));
                    yield return 1;
                    break;
                case LinkInline link:
                    var destination = link.Url ?? string.Empty;
                    var label = new Span();
                    System.Windows.Documents.Inline rendered = label;
                    if (!link.IsImage && allowLinks)
                    {
                        if (TryWebUri(destination, out var uri)) rendered = WebLink(label, uri!, brush);
                        else if (tokens.TryGetValue("u:" + destination, out var files) && files.FirstOrDefault().FullPath is { } file)
                        {
                            var fileLink = Link(new Run(), file, brush);
                            fileLink.Inlines.Clear();
                            fileLink.Inlines.Add(label);
                            rendered = fileLink;
                        }
                    }
                    if (link.IsImage) target.Add(new Run(Loc.T("Chat.0053")));
                    target.Add(rendered);
                    foreach (var work in MarkdownInlineSteps(link.FirstChild, label.Inlines, tokens, brush, allowLinks: false, inQuote)) yield return work;
                    break;
                case AutolinkInline auto:
                    var url = auto.IsEmail ? "mailto:" + auto.Url : auto.Url;
                    target.Add(allowLinks && TryWebUri(url, out var autoUri) ? WebLink(new Run(auto.Url), autoUri!, brush) : new Run(auto.Url));
                    yield return auto.Url.Length;
                    break;
                case HtmlEntityInline entity:
                    target.Add(new Run(entity.Transcoded.ToString()));
                    yield return entity.Transcoded.Length;
                    break;
                case ContainerInline container:
                    foreach (var work in MarkdownInlineSteps(container.FirstChild, target, tokens, brush, allowLinks)) yield return work;
                    break;
            }
        }
    }

    private static IEnumerable<int> MarkdownTextSteps(InlineCollection target, string text,
        Dictionary<string, List<Token>> segments, string brush, bool allowLinks, bool inQuote = false)
    {
        var position = 0;
        if (segments.TryGetValue((inQuote ? "q:" : "t:") + text, out var tokens))
            foreach (var token in tokens)
            {
                if (token.Kind == TokenKind.File && !allowLinks) continue;
                foreach (var (start, length) in TextSlices(text, position, token.Start - position))
                {
                    target.Add(new Run(text.Substring(start, length)));
                    yield return length;
                }
                var value = text.Substring(token.Start, token.Length);
                target.Add(token.Kind == TokenKind.File ? FileLink(value, token.FullPath!, brush) : Mention(value, brush));
                yield return token.Length;
                position = token.Start + token.Length;
            }
        foreach (var (start, length) in TextSlices(text, position, text.Length - position))
        {
            target.Add(new Run(text.Substring(start, length)));
            yield return length;
        }
    }

    private static IEnumerable<(int Start, int Length)> TextSlices(string text, int start, int length)
    {
        var end = start + length;
        while (start < end)
        {
            var limit = Math.Min(start + ProgressiveSliceCharacters, end);
            var boundary = start;
            // Preserve whole graphemes (including combining marks and emoji ZWJ sequences) at native Run boundaries.
            while (boundary < limit)
            {
                var next = boundary + StringInfo.GetNextTextElementLength(text.AsSpan(boundary, end - boundary));
                if (next > limit && boundary > start) break;
                boundary = next;
            }
            var take = boundary - start;
            yield return (start, take);
            start += take;
        }
    }

    private static IEnumerable<int> MarkdownBlockSteps(IEnumerable<Markdig.Syntax.Block> source, BlockCollection blocks,
        MarkdownRender markdown, Dictionary<string, List<Token>> tokens, string brush, bool inQuote = false)
    {
        foreach (var block in source)
        {
            if (block is ParagraphBlock paragraph)
            {
                var text = MarkdownParagraph();
                blocks.Add(text);
                foreach (var work in MarkdownInlineSteps(paragraph.Inline?.FirstChild, text.Inlines, tokens, brush, inQuote: inQuote)) yield return work;
            }
            else if (block is HeadingBlock heading)
            {
                var title = MarkdownParagraph();
                title.FontSize = heading.Level switch { 1 => 23, 2 => 20, 3 => 17, _ => 15 };
                title.FontWeight = FontWeights.SemiBold;
                title.LineHeight = double.NaN;
                title.Margin = new Thickness(0, 5, 0, 8);
                blocks.Add(title);
                foreach (var work in MarkdownInlineSteps(heading.Inline?.FirstChild, title.Inlines, tokens, brush, inQuote: inQuote)) yield return work;
            }
            else if (block is QuoteBlock quote)
            {
                var callout = MarkdownCallout(quote, markdown.Source);
                var section = callout is not null ? CalloutSection(callout.Value.Kind)
                    : new Section { Margin = new Thickness(0, 4, 0, 8), Padding = new Thickness(10, 0, 0, 0), BorderThickness = new Thickness(3, 0, 0, 0) };
                if (callout is null) section.SetResourceReference(Block.BorderBrushProperty, "Brush.Border");
                blocks.Add(section);
                if (callout is { } notice && notice.Remainder is { } remainder)
                {
                    var text = MarkdownParagraph();
                    section.Blocks.Add(text);
                    foreach (var work in MarkdownInlineSteps(remainder, text.Inlines, tokens, brush, inQuote: true)) yield return work;
                }
                foreach (var work in MarkdownBlockSteps(callout is not null ? quote.Skip(1) : quote, section.Blocks, markdown, tokens, brush, inQuote: true)) yield return work;
            }
            else if (block is ListBlock list)
            {
                var items = new System.Windows.Documents.List
                {
                    Margin = new Thickness(0, 0, 0, 7), Padding = new Thickness(23, 0, 0, 0),
                    MarkerStyle = list.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                    StartIndex = list.IsOrdered && int.TryParse(list.OrderedStart, out var start) ? Math.Max(1, start) : 1
                };
                blocks.Add(items);
                foreach (var child in list.OfType<ListItemBlock>())
                {
                    var item = new ListItem { Margin = new Thickness(0, 0, 0, 3) };
                    items.ListItems.Add(item);
                    foreach (var work in MarkdownBlockSteps(child, item.Blocks, markdown, tokens, brush, inQuote)) yield return work;
                    yield return 1;
                }
            }
            else if (block is Markdig.Extensions.Tables.Table table)
            {
                var result = new System.Windows.Documents.Table { CellSpacing = 0, Margin = new Thickness(0, 4, 0, 10) };
                var columnCount = table.OfType<Markdig.Extensions.Tables.TableRow>().Select(row => row.Count).DefaultIfEmpty(1).Max();
                for (var i = 0; i < columnCount; i++) result.Columns.Add(new TableColumn { Width = new GridLength(1, GridUnitType.Star) });
                var rows = new TableRowGroup();
                result.RowGroups.Add(rows);
                blocks.Add(result);
                foreach (var row in table.OfType<Markdig.Extensions.Tables.TableRow>())
                {
                    var targetRow = new TableRow();
                    rows.Rows.Add(targetRow);
                    foreach (var cell in row.OfType<Markdig.Extensions.Tables.TableCell>())
                    {
                        var targetCell = new TableCell { Padding = new Thickness(6, 4, 6, 4), BorderThickness = new Thickness(.5), FontWeight = row.IsHeader ? FontWeights.SemiBold : FontWeights.Normal };
                        targetCell.SetResourceReference(TextElement.BackgroundProperty, "Brush.Surface.Sunken");
                        targetCell.SetResourceReference(TextElement.ForegroundProperty, "Brush.Text");
                        targetCell.SetResourceReference(TableCell.BorderBrushProperty, "Brush.Border");
                        var index = targetRow.Cells.Count;
                        if (index < table.ColumnDefinitions.Count) targetCell.TextAlignment = table.ColumnDefinitions[index].Alignment switch
                        {
                            Markdig.Extensions.Tables.TableColumnAlign.Center => TextAlignment.Center,
                            Markdig.Extensions.Tables.TableColumnAlign.Right => TextAlignment.Right,
                            _ => TextAlignment.Left
                        };
                        targetRow.Cells.Add(targetCell);
                        foreach (var work in MarkdownBlockSteps(cell, targetCell.Blocks, markdown, tokens, brush, inQuote)) yield return work;
                        yield return 1;
                    }
                }
            }
            else if (block is ContainerBlock container)
            {
                foreach (var work in MarkdownBlockSteps(container, blocks, markdown, tokens, brush)) yield return work;
            }
            else
            {
                // Fenced code/SVG and separators retain their established semantic renderer and explicit code controls.
                RenderMarkdownBlocks([block], blocks, markdown, tokens, brush, inQuote: inQuote);
                yield return Math.Max(1, block.Span.Length);
            }
        }
    }
}
