using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Members;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// Filter state for the list presentation. It filters the real timeline in place, so message and card
/// identities stay with the group and the list can be switched back without rebuilding history.
/// Activity kinds that only exist once the receiver timeline contract is connected stay out of this
/// filter instead of being represented by invented rows.
/// </summary>
public enum ChatListAggregation
{
    Phase,
    Day,
    None
}

public sealed class ChatListFilterViewModel : ObservableObject, IDisposable
{
    private readonly GroupViewModel group;
    private readonly HashSet<INotifyPropertyChanged> tracked = [];
    private bool mentionsMe;
    private bool pendingOnly;
    private bool showMessages = true;
    private bool showCards = true;
    private bool showTasks = true;
    private bool showDecisions = true;
    private bool showSystem = true;
    private bool showDayDividers = true;
    private bool showPhases = true;
    private bool showBackground = true;
    private bool showTools = true;
    private bool showSkills = true;
    private bool showPlanChanges = true;
    private bool showSubagents = true;
    private ChatListAggregation aggregation = ChatListAggregation.Phase;
    private int pendingCount;
    private int mentionCount;
    private int visibleContentCount;
    private bool inCollectionChange;

    public ChatListFilterViewModel(GroupViewModel group)
    {
        this.group = group;
        View = new ListCollectionView(group.TimelineItems) { Filter = Matches };
        group.TimelineItems.CollectionChanged += OnItemsChanged;
        Retrack();
        RefreshCounts();
    }

    /// <summary>The filtered projection of the group's own timeline items.</summary>
    public ListCollectionView View { get; }

    public bool MentionsMe
    {
        get => mentionsMe;
        set => SetFilter(ref mentionsMe, value);
    }

    public bool PendingOnly
    {
        get => pendingOnly;
        set => SetFilter(ref pendingOnly, value);
    }

    public bool ShowMessages
    {
        get => showMessages;
        set => SetFilter(ref showMessages, value);
    }

    public bool ShowCards
    {
        get => showCards;
        set => SetFilter(ref showCards, value);
    }

    public bool ShowTasks
    {
        get => showTasks;
        set => SetFilter(ref showTasks, value);
    }

    public bool ShowDecisions
    {
        get => showDecisions;
        set => SetFilter(ref showDecisions, value);
    }

    public bool ShowSystem
    {
        get => showSystem;
        set => SetFilter(ref showSystem, value);
    }

    /// <summary>Date separators are the only aggregation currently backed by real timeline data.</summary>
    public bool ShowDayDividers
    {
        get => showDayDividers;
        set => SetFilter(ref showDayDividers, value);
    }

    public bool ShowPhases
    {
        get => showPhases;
        set => SetFilter(ref showPhases, value);
    }

    public bool ShowBackground
    {
        get => showBackground;
        set => SetFilter(ref showBackground, value);
    }

    public bool ShowTools
    {
        get => showTools;
        set => SetFilter(ref showTools, value);
    }

    public bool ShowSkills
    {
        get => showSkills;
        set => SetFilter(ref showSkills, value);
    }

    public bool ShowSubagents
    {
        get => showSubagents;
        set => SetFilter(ref showSubagents, value);
    }

    public bool ShowPlanChanges
    {
        get => showPlanChanges;
        set => SetFilter(ref showPlanChanges, value);
    }

    public ChatListAggregation Aggregation
    {
        get => aggregation;
        set => SetAggregation(value);
    }

    public bool AggregateByPhase
    {
        get => aggregation == ChatListAggregation.Phase;
        set { if (value) Aggregation = ChatListAggregation.Phase; }
    }

    public bool AggregateByDay
    {
        get => aggregation == ChatListAggregation.Day;
        set { if (value) Aggregation = ChatListAggregation.Day; }
    }

    public bool NoAggregation
    {
        get => aggregation == ChatListAggregation.None;
        set { if (value) Aggregation = ChatListAggregation.None; }
    }

    public bool HasFilters => mentionsMe || pendingOnly || !showMessages || !showCards || !showTasks || !showDecisions || !showSystem
        || !showDayDividers || !showPhases || !showBackground || !showTools || !showSkills || !showSubagents || !showPlanChanges
        || aggregation != ChatListAggregation.Phase;

    public bool HasPending => pendingCount > 0;

    public int PendingCount
    {
        get => pendingCount;
        private set
        {
            if (!SetProperty(ref pendingCount, value)) return;
            OnPropertyChanged(nameof(HasPending));
        }
    }

    public int MentionCount
    {
        get => mentionCount;
        private set => SetProperty(ref mentionCount, value);
    }

    /// <summary>Rows that carry conversation content; dividers and the paging edge do not count.</summary>
    public int VisibleContentCount
    {
        get => visibleContentCount;
        private set
        {
            if (!SetProperty(ref visibleContentCount, value)) return;
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    public bool IsEmpty => visibleContentCount == 0;

    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (mentionsMe) parts.Add(Loc.T("Chat.List.MentionsMe"));
            if (pendingOnly) parts.Add(Loc.T("Chat.List.Pending"));
            if (!showMessages) parts.Add($"−{Loc.T("Chat.List.Messages")}");
            if (!showCards) parts.Add($"−{Loc.T("Chat.List.Cards")}");
            if (!showTasks) parts.Add($"−{Loc.T("Chat.List.Tasks")}");
            if (!showDecisions) parts.Add($"−{Loc.T("Chat.List.Decisions")}");
            if (!showSystem) parts.Add($"−{Loc.T("Chat.List.System")}");
            if (!showDayDividers) parts.Add($"−{Loc.T("Chat.List.ByDay")}");
            if (!showPhases) parts.Add($"−{Loc.T("Chat.List.Phases")}");
            if (!showBackground) parts.Add($"−{Loc.T("Chat.List.Background")}");
            if (!showTools) parts.Add($"−{Loc.T("Chat.List.Tools")}");
            if (!showSkills) parts.Add($"−{Loc.T("Chat.List.Skills")}");
            if (!showSubagents) parts.Add($"−{Loc.T("Chat.List.Subagents")}");
            if (!showPlanChanges) parts.Add($"−{Loc.T("Chat.List.Plans")}");
            if (aggregation != ChatListAggregation.Phase) parts.Add(Loc.T(aggregation == ChatListAggregation.Day ? "Chat.List.ByDay" : "Chat.List.NoAggregation"));
            return string.Join(" · ", parts);
        }
    }

    public void Clear()
    {
        mentionsMe = false;
        pendingOnly = false;
        showMessages = true;
        showCards = true;
        showTasks = true;
        showDecisions = true;
        showSystem = true;
        showDayDividers = true;
        showPhases = true;
        showBackground = true;
        showTools = true;
        showSkills = true;
        showSubagents = true;
        showPlanChanges = true;
        aggregation = ChatListAggregation.Phase;
        OnPropertyChanged(string.Empty);
        View.Refresh();
        RefreshCounts();
        Changed?.Invoke();
    }

    /// <summary>Re-evaluate mentions after the user's call name or a message body changes.</summary>
    public void Refresh()
    {
        View.Refresh();
        RefreshCounts();
        OnPropertyChanged(nameof(MentionCount));
        OnPropertyChanged(nameof(IsEmpty));
        Changed?.Invoke();
    }

    public event Action? Changed;

    public string EmptyText => Loc.T("Chat.List.Empty");

    public string EmptyHint => Loc.T("Chat.List.EmptyHint");

    public bool Matches(object item)
    {
        if (item is HistoryEdgeViewModel) return true;
        if (item is DayDividerViewModel) return showDayDividers;
        if (mentionsMe && !IsMention(item)) return false;
        if (pendingOnly && !IsPending(item)) return false;
        return item switch
        {
            MessageItemViewModel => showMessages,
            InteractionCardViewModel or ApprovalRunViewModel => showCards,
            TaskCardViewModel => showTasks,
            DecisionCardViewModel => showDecisions,
            SystemEventViewModel => showSystem,
            _ => true
        };
    }

    private bool IsMention(object item) =>
        item is MessageItemViewModel message
        && message.Author is not null
        && MentionText.MentionsSelf(message.Body, group.UserCallName);

    private static bool IsPending(object item) => item switch
    {
        InteractionCardViewModel card => card.IsPending,
        ApprovalRunViewModel run => run.PendingCount > 0,
        DecisionCardViewModel decision => decision.IsPending,
        _ => false
    };

    private void SetFilter(ref bool field, bool value, [CallerMemberName] string? propertyName = null)
    {
        if (!SetProperty(ref field, value, propertyName)) return;
        View.Refresh();
        OnPropertyChanged(nameof(HasFilters));
        OnPropertyChanged(nameof(Summary));
        RefreshCounts();
        Changed?.Invoke();
    }

    private void SetAggregation(ChatListAggregation value)
    {
        if (aggregation == value) return;
        aggregation = value;
        OnPropertyChanged(nameof(Aggregation));
        OnPropertyChanged(nameof(AggregateByPhase));
        OnPropertyChanged(nameof(AggregateByDay));
        OnPropertyChanged(nameof(NoAggregation));
        OnPropertyChanged(nameof(HasFilters));
        OnPropertyChanged(nameof(Summary));
        Changed?.Invoke();
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        inCollectionChange = true;
        try
        {
            Retrack();
            // The collection view already applies the predicate to added items itself. Refreshing from
            // inside CollectionChanged throws, so only the derived counts and empty state are updated here.
            RefreshCounts();
        }
        finally
        {
            inCollectionChange = false;
        }
        Changed?.Invoke();
    }

    private void Retrack()
    {
        foreach (var item in tracked) item.PropertyChanged -= OnItemChanged;
        tracked.Clear();
        foreach (var item in group.TimelineItems)
        {
            if (item is not INotifyPropertyChanged observable) continue;
            tracked.Add(observable);
            observable.PropertyChanged += OnItemChanged;
        }
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (inCollectionChange) return;
        if (args.PropertyName is nameof(InteractionCardViewModel.IsPending)
            or nameof(ApprovalRunViewModel.PendingCount)
            or nameof(DecisionCardViewModel.IsPending) or null or "")
        {
            if (pendingOnly) View.Refresh();
            RefreshCounts();
        }
    }

    private void RefreshCounts()
    {
        var pending = 0;
        var mentions = 0;
        var content = 0;
        foreach (var item in group.TimelineItems)
        {
            switch (item)
            {
                case ApprovalRunViewModel run:
                    pending += run.PendingCount;
                    content++;
                    break;
                case InteractionCardViewModel card:
                    if (card.IsPending) pending++;
                    content++;
                    break;
                case DecisionCardViewModel decision:
                    if (decision.IsPending) pending++;
                    content++;
                    break;
                case MessageItemViewModel message:
                    if (message.Author is not null && MentionText.MentionsSelf(message.Body, group.UserCallName)) mentions++;
                    content++;
                    break;
                case TaskCardViewModel or SystemEventViewModel:
                    content++;
                    break;
                case DayDividerViewModel or HistoryEdgeViewModel:
                    break;
            }
        }

        PendingCount = pending;
        MentionCount = mentions;
        VisibleContentCount = mentionsMe || pendingOnly || !HasAllKinds
            ? View.Cast<object>().Count(item => item is not DayDividerViewModel and not HistoryEdgeViewModel)
            : content;
    }

    private bool HasAllKinds => showMessages && showCards && showTasks && showDecisions && showSystem;

    public void Dispose()
    {
        group.TimelineItems.CollectionChanged -= OnItemsChanged;
        foreach (var item in tracked) item.PropertyChanged -= OnItemChanged;
        tracked.Clear();
    }
}
