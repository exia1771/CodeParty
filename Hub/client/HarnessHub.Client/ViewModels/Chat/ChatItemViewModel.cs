using System.Collections.ObjectModel;
using System.Windows.Input;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Chat;

public abstract class ChatItemViewModel : ObservableObject
{
    private const long HandBackTransitionWindowMs = 350;
    private bool isNew;
    private bool isChatChild;
    private long handBackTransitionExpiresAt;

    /// <summary>
    /// True briefly when this row was just handed back from an activity bubble to the ordinary
    /// message stream, so the view plays a short settle transition once and scroll tracking does
    /// not count the already-visible message as newly arrived unseen content.
    /// </summary>
    internal bool IsReturnedFromActivity =>
        handBackTransitionExpiresAt != 0 && Environment.TickCount64 <= handBackTransitionExpiresAt;

    internal void MarkReturnedFromActivity()
    {
        IsNew = false;
        handBackTransitionExpiresAt = Environment.TickCount64 + HandBackTransitionWindowMs;
    }

    internal bool ConsumeReturnedFromActivity()
    {
        var expiresAt = handBackTransitionExpiresAt;
        handBackTransitionExpiresAt = 0;
        return expiresAt != 0 && Environment.TickCount64 <= expiresAt;
    }

    internal void ClearReturnedFromActivity() => handBackTransitionExpiresAt = 0;

    // Projection only. The list and wire thread still use the original parent.
    public bool IsChatChild
    {
        get => isChatChild;
        internal set => SetProperty(ref isChatChild, value);
    }
    public bool IsChatCard => this is InteractionCardViewModel or DecisionCardViewModel or ApprovalRunViewModel;

    private ObservableCollection<MessageItemViewModel>? cardThreadRoots;

    public ObservableCollection<MessageItemViewModel>? CardThreadRoots => cardThreadRoots;

    internal void AddCardThread(MessageItemViewModel root)
    {
        if (cardThreadRoots is null)
        {
            cardThreadRoots = [];
            OnPropertyChanged(nameof(CardThreadRoots));
        }
        cardThreadRoots.Add(root);
    }

    internal void RemoveCardThread(MessageItemViewModel root) => cardThreadRoots?.Remove(root);

    /// <summary>Set for items that arrive while the view is open; the view plays the entrance once and clears it.</summary>
    public bool IsNew
    {
        get => isNew;
        set => SetProperty(ref isNew, value);
    }

    private bool isListExpanded;

    /// <summary>
    /// List presentation: the compact row is unfolded in place. Kept on the item, like
    /// <see cref="IsCardExpanded"/>, so it survives container recycling and a switch back to bubbles.
    /// </summary>
    public bool IsListExpanded
    {
        get => isListExpanded;
        set => SetProperty(ref isListExpanded, value);
    }

    /// <summary>Whether the item offers reply / copy actions.</summary>
    public virtual bool CanReply => false;

    /// <summary>False for items with nothing to read or do right now, so keyboard focus skips them.</summary>
    public virtual bool IsInteractive => true;

    /// <summary>Name read by screen readers for the list item.</summary>
    public abstract string AccessibleText { get; }

    private bool? cardExpandedChoice;
    private ICommand? toggleCardCommand;

    /// <summary>
    /// What a card shows when the user has not opened or closed it: cards waiting on the user stay open,
    /// settled ones fold down to their title bar so they stop taking the screen. Cards override this.
    /// </summary>
    protected virtual bool CardExpandedByDefault => true;

    /// <summary>
    /// Whether a timeline card shows its body. The user's own toggle wins over the default and lives here,
    /// not in the view, so it survives container recycling while scrolling.
    /// </summary>
    public bool IsCardExpanded => cardExpandedChoice ?? CardExpandedByDefault;

    public string CardToggleText => IsCardExpanded ? Loc.T("Chat.0107") : Loc.T("Chat.0108");

    public ICommand ToggleCardCommand => toggleCardCommand ??= new RelayCommand(ToggleCard);

    public void ToggleCard()
    {
        cardExpandedChoice = !IsCardExpanded;
        OnPropertyChanged(nameof(IsCardExpanded));
        OnPropertyChanged(nameof(CardToggleText));
        OnPropertyChanged(nameof(AccessibleText));
    }

    /// <summary>
    /// Cards whose default depends on their state call this once, so the card opens or folds by itself when
    /// that state changes (e.g. answered → folds; a delivery problem or a live revoke control → opens again).
    /// </summary>
    protected void TrackCardDefault()
    {
        var shown = CardExpandedByDefault;
        PropertyChanged += (_, args) =>
        {
            if (cardExpandedChoice is not null || args.PropertyName is nameof(IsCardExpanded) or nameof(CardToggleText)) return;
            var now = CardExpandedByDefault;
            if (now == shown) return;
            shown = now;
            OnPropertyChanged(nameof(IsCardExpanded));
            OnPropertyChanged(nameof(CardToggleText));
        };
    }
}

/// <summary>Day label between messages; its wording ("今天" / "昨天" / date) is relative, so it is refreshed when the day turns.</summary>
public sealed class DayDividerViewModel(DateTime date) : ChatItemViewModel
{
    private string text = GroupViewModel.DayLabel(date);

    public DateTime Date { get; } = date.Date;

    public string Text
    {
        get => text;
        private set => SetProperty(ref text, value);
    }

    public override string AccessibleText => Text;

    public void Refresh() => Text = GroupViewModel.DayLabel(Date);
}

/// <summary>Low-key group notice, e.g. a handoff or a member joining.</summary>
public sealed class SystemEventViewModel(string glyph, string text, DateTimeOffset createdAt) : ChatItemViewModel
{
    public string Glyph { get; } = glyph;

    public string Text { get; } = text;

    public DateTimeOffset CreatedAt { get; } = createdAt;

    public string TimeText { get; } = createdAt.ToLocalTime().ToString("HH:mm");

    public override string AccessibleText => Loc.F("Chat.0109", TimeText, Text);
}

/// <summary>Top of the conversation: loads older history, or says the beginning was reached.</summary>
public sealed class HistoryEdgeViewModel : ChatItemViewModel
{
    private readonly Func<Task> loadOlder;
    private Task? pageLoad;
    private bool hasMore;
    private bool isLoading;
    private string? error;

    public HistoryEdgeViewModel(Func<Task> loadOlder)
    {
        this.loadOlder = loadOlder;
        LoadCommand = new RelayCommand(() => _ = LoadOlderAsync(), () => HasMore && !IsLoading);
    }

    internal Task LoadOlderAsync() => pageLoad is { IsCompleted: false } pending
        ? pending
        : pageLoad = loadOlder();

    public bool HasMore
    {
        get => hasMore;
        set
        {
            if (SetProperty(ref hasMore, value))
            {
                OnPropertyChanged(nameof(Text));
                OnPropertyChanged(nameof(IsVisible));
                OnPropertyChanged(nameof(IsInteractive));
            }
        }
    }

    public bool IsLoading
    {
        get => isLoading;
        set
        {
            if (SetProperty(ref isLoading, value))
            {
                OnPropertyChanged(nameof(Text));
                OnPropertyChanged(nameof(IsVisible));
                OnPropertyChanged(nameof(IsInteractive));
            }
        }
    }

    public string? Error
    {
        get => error;
        set
        {
            if (SetProperty(ref error, value))
            {
                OnPropertyChanged(nameof(Text));
                OnPropertyChanged(nameof(IsVisible));
                OnPropertyChanged(nameof(IsInteractive));
            }
        }
    }

    /// <summary>"已经是最早的消息了" only after the reader actually paged back; a fresh short chat shows nothing.</summary>
    public bool IsVisible => HasMore || IsLoading || Error is not null || HasPaged;

    /// <summary>True when this edge belongs to an inline thread rather than the main timeline.</summary>
    public bool IsThreadEdge { get; internal set; }

    public override bool IsInteractive => IsVisible;

    public bool HasPaged { get; set; }

    public string Text => IsLoading ? Loc.T("Chat.0110")
        : Error is not null ? Loc.F("Chat.0111", Error)
        : HasMore ? Loc.T("Chat.0112") : Loc.T("Chat.0113");

    public System.Windows.Input.ICommand LoadCommand { get; }

    public override string AccessibleText => Text;
}
