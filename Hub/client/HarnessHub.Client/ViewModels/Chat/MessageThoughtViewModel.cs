using System.Globalization;
using System.Windows.Input;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;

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
    public string MenuText => IsExpanded ? "收起思考过程" : "展开思考过程";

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
    public string? PlaceholderText => IsLoading ? "正在读取思考过程…" : Error;

    public string SizeText => $"约 {Presentation.MetricText.Readable(charCount)} 字";

    /// <summary>"思考过程 · 约 1,234 字 · 已截断".</summary>
    public string ToggleText => truncated ? $"思考过程 · {SizeText} · 已截断" : $"思考过程 · {SizeText}";

    public string Chevron => IsExpanded ? "" : "";

    public string AccessibleName => $"思考过程，{SizeText}{(truncated ? "，已截断" : string.Empty)}，{(IsExpanded ? "已展开" : "已收起")}";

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
                    ? "这段思考过程已被清除"
                    : "读取失败，收起后再展开可以重试";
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
