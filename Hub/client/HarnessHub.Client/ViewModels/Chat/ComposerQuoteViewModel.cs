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
        PreviewText = MessageItemViewModel.OneLine(rawBody);
        ToolTipText = BuildToolTip(AuthorName, rawBody);
        ObserveLanguage<ComposerQuoteViewModel>(static self =>
        {
            self.OnPropertyChanged(nameof(AccessibleName));
            self.OnPropertyChanged(nameof(RemoveAccessibleName));
        });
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

    private static string BuildToolTip(string authorName, string rawBody)
    {
        var normalized = rawBody.Replace("\r\n", "\n").Replace('\r', '\n').Trim('\n');
        var snippet = normalized.Length <= MaxToolTipBodyLength
            ? normalized
            : normalized[..MaxToolTipBodyLength] + "…";
        return string.IsNullOrEmpty(authorName) ? snippet : $"{authorName}\n{snippet}";
    }
}
