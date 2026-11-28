using System.Globalization;
using System.Windows.Input;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// The folded "思考过程" under a friend's reply (acp-participation §15.2). Only the size is known until
/// the reader expands it; the text is then read once off the UI thread and kept for this session. The
/// text is display data for this desktop only: it never goes into errors, logs or accessible names.
/// </summary>
public sealed class MessageThoughtViewModel : ObservableObject
{
    private readonly Func<Guid, Task<MessageThoughtView>> load;
    private int charCount;
    private bool truncated;
    private DateTimeOffset updatedAt;
    private bool isExpanded;
    private bool isLoading;
    private string? text;
    private string? error;
    private int loadSequence;

    public MessageThoughtViewModel(Guid messageId, MessageThoughtSummary summary, Func<Guid, Task<MessageThoughtView>> load)
    {
        MessageId = messageId;
        this.load = load;
        charCount = summary.CharCount;
        truncated = summary.Truncated;
        updatedAt = summary.UpdatedAt;
        ToggleCommand = new RelayCommand(Toggle);
        CopyCommand = new RelayCommand(Copy);
    }

    public Guid MessageId { get; }

    public ICommand ToggleCommand { get; }

    /// <summary>Copies the loaded text (keyboard path; the text itself is also selectable).</summary>
    public ICommand CopyCommand { get; }

    /// <summary>Menu wording for the message's context menu.</summary>
    public string MenuText => IsExpanded ? Loc.T("Chat.0332") : Loc.T("Chat.0333");

    public bool IsExpanded
    {
        get => isExpanded;
        private set
        {
            if (SetProperty(ref isExpanded, value))
            {
                OnPropertyChanged(nameof(AccessibleName));
                OnPropertyChanged(nameof(Chevron));
                OnPropertyChanged(nameof(MenuText));
            }
        }
    }

    public bool IsLoading
    {
        get => isLoading;
        private set
        {
            if (SetProperty(ref isLoading, value))
            {
                OnPropertyChanged(nameof(PlaceholderText));
            }
        }
    }

    /// <summary>The thinking text once loaded; null until then.</summary>
    public string? Text
    {
        get => text;
        private set
        {
            if (SetProperty(ref text, value))
            {
                OnPropertyChanged(nameof(HasText));
            }
        }
    }

    public bool HasText => Text is not null;

    /// <summary>Fixed wording only (never the text or a raw service message).</summary>
    public string? Error
    {
        get => error;
        private set
        {
            if (SetProperty(ref error, value))
            {
                OnPropertyChanged(nameof(PlaceholderText));
            }
        }
    }

    /// <summary>Shown in the fold while there is no text: loading or why it failed.</summary>
    public string? PlaceholderText => IsLoading ? Loc.T("Chat.0334") : Error;

    public string SizeText => Loc.F("Chat.0335", Presentation.MetricText.Readable(charCount));

    /// <summary>"思考过程 · 约 1,234 字 · 已截断".</summary>
    public string ToggleText => truncated ? Loc.F("Chat.0336", SizeText) : Loc.F("Chat.0337", SizeText);

    public string Chevron => IsExpanded ? "" : "";

    public string AccessibleName => Loc.F("Chat.0339", SizeText, (truncated ? Loc.T("Chat.0338") : string.Empty), (IsExpanded ? Loc.T("Settings.0100") : Loc.T("Settings.0101")));

    /// <summary>A newer summary (the receiver re-submitted the same turn): drop a stale text so it is read again.</summary>
    public void Apply(MessageThoughtSummary summary)
    {
        if (summary.UpdatedAt == updatedAt && summary.CharCount == charCount && summary.Truncated == truncated)
        {
            return;
        }

        charCount = summary.CharCount;
        truncated = summary.Truncated;
        updatedAt = summary.UpdatedAt;
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(ToggleText));
        OnPropertyChanged(nameof(AccessibleName));
        Text = null;
        if (IsExpanded)
        {
            _ = LoadAsync();
        }
    }

    private void Toggle()
    {
        IsExpanded = !IsExpanded;
        if (IsExpanded && Text is null && !IsLoading)
        {
            _ = LoadAsync();
        }
    }

    private void Copy()
    {
        if (Text is not { } value)
        {
            return;
        }

        // Another process may hold the clipboard briefly; a failed copy must never crash the app.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                System.Windows.Clipboard.SetText(value);
                return;
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                Thread.Sleep(30);
            }
        }
    }

    private async Task LoadAsync()
    {
        var sequence = ++loadSequence;
        IsLoading = true;
        Error = null;
        try
        {
            var view = await load(MessageId);
            if (sequence == loadSequence)
            {
                Text = view.Text;
            }
        }
        catch (Exception exception)
        {
            if (sequence == loadSequence)
            {
                // Only fixed wording: a failure must never echo the thinking text.
                Error = exception is HarnessHubBusinessException { Code: BusinessErrorCodes.NotFound }
                    ? Loc.T("Chat.0340")
                    : Loc.T("Chat.0341");
            }
        }
        finally
        {
            if (sequence == loadSequence)
            {
                IsLoading = false;
            }
        }
    }
}
