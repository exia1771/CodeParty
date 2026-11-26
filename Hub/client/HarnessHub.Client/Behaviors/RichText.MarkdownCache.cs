using Markdig;
using Markdig.Syntax;

namespace HarnessHub.Client.Behaviors;

public static partial class RichText
{
    // Only immutable parser results are shared. WPF elements, expansion choices, names and file tokens never enter this cache.
    private sealed record ParsedMarkdown(string Source, MarkdownDocument Document, HtmlDisplay? Html, MarkdownPart[] Parts);
    private sealed class MarkdownCacheEntry(string source, bool background)
    {
        public string Source { get; } = source;
        public long Weight = source.Length * 4L + 512;
        public Lazy<Task<ParsedMarkdown>> Work { get; } = new(() => background
            ? Task.Run(() => ParseMarkdown(source)) : Task.FromResult(ParseMarkdown(source)));
    }
    private const int MarkdownCacheLimit = 512;
    private const long MarkdownCacheBudget = 16 * 1024 * 1024;
    private static readonly object MarkdownCacheGate = new();
    private static readonly Dictionary<string, LinkedListNode<MarkdownCacheEntry>> MarkdownCache = new(StringComparer.Ordinal);
    private static readonly LinkedList<MarkdownCacheEntry> MarkdownCacheLru = new();
    private static long markdownCacheWeight;
    private static long markdownParseCount;
    internal static long MarkdownParseCount => Interlocked.Read(ref markdownParseCount);

    private static Task<ParsedMarkdown> GetParsedMarkdown(string source, bool background)
    {
        MarkdownCacheEntry entry;
        lock (MarkdownCacheGate)
        {
            if (MarkdownCache.TryGetValue(source, out var existing))
            {
                MarkdownCacheLru.Remove(existing);
                MarkdownCacheLru.AddFirst(existing);
                entry = existing.Value;
            }
            else
            {
                entry = new MarkdownCacheEntry(source, background);
                if (entry.Weight <= MarkdownCacheBudget)
                {
                    MarkdownCache[source] = MarkdownCacheLru.AddFirst(entry);
                    markdownCacheWeight += entry.Weight;
                    TrimMarkdownCache();
                }
            }
        }
        // A shared parse is not cancelled when one recycled control leaves. Its awaiting caller is cancelled independently.
        return entry.Work.Value;
    }

    private static ParsedMarkdown ParseMarkdown(string source)
    {
        var diagnostic = BeginRenderDiagnostic(source.Length);
        try { return ParseMarkdownCore(source); }
        finally { EndRenderDiagnostic(RenderMetric.Parse, diagnostic); }
    }

    private static ParsedMarkdown ParseMarkdownCore(string source)
    {
        Interlocked.Increment(ref markdownParseCount);
        var document = Markdown.Parse(source, MessagePipeline);
        var html = BuildHtmlDisplay(document);
        var parts = MarkdownParts(document, html).Distinct().ToArray();
        var weight = source.Length * 4L + Walk(document).LongCount() * 128 + (html?.Keys.Count ?? 0) * 128L + 512;
        lock (MarkdownCacheGate)
        {
            if (MarkdownCache.TryGetValue(source, out var entry))
            {
                markdownCacheWeight += weight - entry.Value.Weight;
                entry.Value.Weight = weight;
                TrimMarkdownCache();
            }
        }
        return new ParsedMarkdown(source, document, html, parts);
    }

    private static void TrimMarkdownCache()
    {
        while ((MarkdownCache.Count > MarkdownCacheLimit || markdownCacheWeight > MarkdownCacheBudget) && MarkdownCacheLru.Last is { } last)
        {
            MarkdownCache.Remove(last.Value.Source);
            MarkdownCacheLru.RemoveLast();
            markdownCacheWeight -= last.Value.Weight;
        }
    }
}
