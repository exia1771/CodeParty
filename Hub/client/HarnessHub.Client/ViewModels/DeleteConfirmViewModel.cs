using HarnessHub.Client.Localization;
namespace HarnessHub.Client.ViewModels;

/// <summary>
/// A confirmation shown in its own popup window (2026-11-06 用户：“以后所有的确认框都是弹出窗口确认而不是内联”).
/// <paramref name="Submit"/> runs after the user confirms; null closes the window, a message keeps it open with the reason.
/// </summary>
public sealed record ConfirmRequest(string Title, string Message, string ConfirmText, Func<Task<string?>> Submit, string? BusyText = null);

/// <summary>
/// The small "really delete?" box before a friend, group or conversation goes away. It states what
/// happens to the history; the item stays in its list until the service confirms.
/// </summary>
public sealed class DeleteConfirmViewModel : FormViewModel
{
    private string title = string.Empty;
    private string message = string.Empty;
    private string confirmText = Loc.T("Common.Delete");

    public string Title
    {
        get => title;
        private set => SetProperty(ref title, value);
    }

    public string Message
    {
        get => message;
        private set => SetProperty(ref message, value);
    }

    public string ConfirmText
    {
        get => confirmText;
        private set => SetProperty(ref confirmText, value);
    }

    /// <summary>What is being deleted (a group or a friend), so a repeated open for the same target keeps its key.</summary>
    public object? Target { get; private set; }

    protected override bool IsValid => Target is not null;

    public void Start(object target, string newTitle, string newMessage, string newConfirmText, Func<Task<string?>> submit)
    {
        if (IsBusy)
        {
            return;
        }

        if (!ReferenceEquals(Target, target))
        {
            Reset();
        }

        Target = target;
        Title = newTitle;
        Message = newMessage;
        ConfirmText = newConfirmText;
        Submit = submit;
        Error = null;
    }
}
