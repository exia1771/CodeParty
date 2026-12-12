using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>One pending message quote shown as an independent preview card above the composer; formatted into Markdown only when sent.</summary>
public sealed class ComposerQuoteViewModel : ObservableObject
{
    private const int MaxToolTipBodyLength = 320;

    public ComposerQuoteViewModel(Guid? sourceMessageId, string authorName, string rawBody, string formattedMarkdown)
    {
        QuoteId = Guid.NewGuid();
        SourceMessageId = sourceMessageId;
        AuthorName = authorName.Replace('\r', ' ').Replace('\n', ' ').Trim();
        RawBody = rawBody;
        FormattedMarkdown = formattedMarkdown;
        PreviewText = Preview(rawBody);
        ToolTipText = BuildToolTip(AuthorName, rawBody);
        ObserveLanguage<ComposerQuoteViewModel>(static self =>
        {
            self.OnPropertyChanged(nameof(AccessibleName));
            self.OnPropertyChanged(nameof(RemoveAccessibleName));
        });
    }

    private bool isExpanded;
    public bool IsExpanded
    {
        get => isExpanded;
        set => SetProperty(ref isExpanded, value);
    }

    public Guid QuoteId { get; }

    public Guid? SourceMessageId { get; }

    public string AuthorName { get; }

    public string RawBody { get; }

    /// <summary>Full Markdown blockquote produced by <see cref="GroupViewModel.FormatQuote"/>; never truncated.</summary>
    public string FormattedMarkdown { get; }

    public string PreviewText { get; }

    public string ToolTipText { get; }

    public bool HasAuthor => AuthorName.Length > 0;

    public string AccessibleName => Loc.F("Chat.ComposerQuoteAccessible", AuthorName, PreviewText);

    public string RemoveAccessibleName => Loc.F("Chat.ComposerQuoteRemoveName", AuthorName);

    // A nested composer quote stays a single preview, while RawBody keeps every level.
    private static string Preview(string text)
    {
        if (!text.StartsWith("> ", StringComparison.Ordinal)) return MessageItemViewModel.OneLine(text);
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        if (!HasAuthorHeader(lines)) return MessageItemViewModel.OneLine(text);
        return MessageItemViewModel.OneLine(string.Join(" ", lines.Select(line => line == ">" ? "" :
            line.StartsWith("> ", StringComparison.Ordinal) ? line[2..] : line)));
    }

    private static bool HasAuthorHeader(string[] lines) => lines.Length >= 2 && lines[0].Length > 3
        && lines[0].StartsWith("> ", StringComparison.Ordinal) && lines[0][^1] is ':' or '\uff1a'
        && lines[0][2] != '>' && !char.IsWhiteSpace(lines[0][2]) && !char.IsWhiteSpace(lines[0][^2]);

    // Legacy local sends persisted only FormatQuote blocks followed by an optional draft.
    // Only consume complete, author-prefixed blocks. There is no source ID to navigate to.
    internal static (IReadOnlyList<ComposerQuoteViewModel> Quotes, string Text) RestoreDisplay(string body)
    {
        if (!body.StartsWith("> ", StringComparison.Ordinal)) return ([], body);
        var quotes = new List<ComposerQuoteViewModel>();
        var offset = 0;
        while (body.AsSpan(offset).StartsWith("> ", StringComparison.Ordinal))
        {
            var end = body.IndexOf("\n\n", offset, StringComparison.Ordinal);
            var block = body[offset..(end < 0 ? body.Length : end)];
            var lines = block.Split('\n');
            if (!HasAuthorHeader(lines) || lines[1] == ">" || lines[^1] == ">"
                || lines.Skip(1).Any(line => line != ">" && (!line.StartsWith("> ", StringComparison.Ordinal) || line.Length == 2)))
                break;
            var text = string.Join("\n", lines.Skip(1).Select(line => line == ">" ? "" : line[2..]));
            if (string.IsNullOrWhiteSpace(text)) break;
            quotes.Add(new ComposerQuoteViewModel(null, lines[0][2..^1], text, block + "\n\n"));
            offset = end < 0 ? body.Length : end + 2;
        }
        return (quotes, body[offset..]);
    }

    private static string BuildToolTip(string authorName, string rawBody)
    {
        var normalized = rawBody.Replace("\r\n", "\n").Replace('\r', '\n').Trim('\n');
        var snippet = normalized.Length <= MaxToolTipBodyLength
            ? normalized
            : normalized[..MaxToolTipBodyLength] + "…";
        return string.IsNullOrEmpty(authorName) ? snippet : $"{authorName}\n{snippet}";
    }
}
