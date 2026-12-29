using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Input;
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

/// <summary>
/// How much the list folds: consecutive observations by one friend and earlier finished phases are
/// folded into single lines (<see cref="Aggregated"/>), or everything is shown expanded in place.
/// </summary>
public enum ChatListGranularity
{
    Aggregated,
    Expanded
}

/// <summary>
/// Top-level quick scope in the trajectory run-summary header: all entries, key milestones/results,
/// or failed entries only.
/// </summary>
public enum ChatListQuickFilter
{
    All,
    Key,
    Failed
}

public sealed class ChatListFilterViewModel : ObservableObject, IDisposable
{
    private readonly GroupViewModel group;
    private readonly HashSet<INotifyPropertyChanged> tracked = [];
    private HashSet<Guid>? myMessageIds;
    private bool mentionsMe;
    private bool pendingOnly;
    private bool showMessages = true;
    private bool showCards = true;
    private bool showTasks = true;
    private bool showDecisions = true;
    private bool showSystem = true;
    private bool showPhases = true;
    private bool showBackgroundTasks = true;
    private bool showTools = true;
    private bool showSkills = true;
    private bool showThoughts = true;
    private bool showPlanChanges = false;
    private bool showSubagents = true;
    private ChatListQuickFilter quickFilter = ChatListQuickFilter.All;
    private ChatListAggregation aggregation = ChatListAggregation.Phase;
    private ChatListGranularity granularity = ChatListGranularity.Aggregated;
    private int pendingCount;
    private int mentionCount;
    private int visibleContentCount;
    private bool inCollectionChange;
    private Func<Guid, bool?>? replyTargetIsMine;
    private bool scanPendingKnown;
    private bool scanPendingComplete;
    private int scanPendingCount;

    public ChatListFilterViewModel(GroupViewModel group)
    {
        this.group = group;
        View = new ListCollectionView(group.TimelineItems) { Filter = Matches };
        ClearCommand = new RelayCommand(Clear);
        group.TimelineItems.CollectionChanged += OnItemsChanged;
        Retrack();
        RefreshCounts();
    }

    /// <summary>Bound by the shell's filter surface so its reset button needs no code-behind.</summary>
    public ICommand ClearCommand { get; }

    /// <summary>The filtered projection of the group's own timeline items.</summary>
    public ListCollectionView View { get; }

    public bool MentionsMe
    {
        get => mentionsMe;
        set => SetFilter(ref mentionsMe, value);
    }

    /// <summary>Same switch as <see cref="MentionsMe"/>; the list shows it as "涉及我".</summary>
    public bool InvolvesMe
    {
        get => mentionsMe;
        set => MentionsMe = value;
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

    /// <summary>The date chip toggles separators independently of phase visibility.</summary>
    public bool ShowDayDividers
    {
        get => aggregation == ChatListAggregation.Day;
        set => Aggregation = value ? ChatListAggregation.Day : ChatListAggregation.Phase;
    }

    public bool ShowPhases
    {
        get => showPhases;
        set => SetFilter(ref showPhases, value);
    }

    /// <summary>Background commands; subagents have their own switch.</summary>
    public bool ShowBackground
    {
        get => showBackgroundTasks;
        set => SetFilter(ref showBackgroundTasks, value);
    }

    public bool ShowTools
    {
        get => showTools;
        set => SetFilter(ref showTools, value);
    }

    public bool ShowThoughts
    {
        get => showThoughts;
        set => SetFilter(ref showThoughts, value);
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

    // 组合筛选面板用的内容类型分组：与附件 3 的六类一一对应，底层仍是上面这些真实开关。

    /// <summary>消息与回复。</summary>
    public bool ShowConversation
    {
        get => showMessages;
        set => SetGroup(() => showMessages = value, nameof(ShowConversation), nameof(ShowMessages));
    }

    /// <summary>工具与 Skill。</summary>
    public bool ShowToolsAndSkills
    {
        get => showTools && showSkills;
        set => SetGroup(() => { showTools = value; showSkills = value; },
            nameof(ShowToolsAndSkills), nameof(ShowTools), nameof(ShowSkills));
    }

    /// <summary>后台任务（命令类后台行）。</summary>
    public bool ShowBackgroundTasks
    {
        get => showBackgroundTasks;
        set => SetGroup(() => showBackgroundTasks = value, nameof(ShowBackgroundTasks), nameof(ShowBackground));
    }

    /// <summary>待用户确认（审批与表单卡片）。</summary>
    public bool ShowApprovals
    {
        get => showCards;
        set => SetGroup(() => showCards = value, nameof(ShowApprovals), nameof(ShowCards));
    }

    public ChatListAggregation Aggregation
    {
        get => aggregation;
        set => SetAggregation(value);
    }

    public ChatListGranularity Granularity
    {
        get => granularity;
        set => SetGranularity(value);
    }

    /// <summary>按好友聚合。</summary>
    public bool IsAggregated
    {
        get => granularity == ChatListGranularity.Aggregated;
        set { if (value) Granularity = ChatListGranularity.Aggregated; }
    }

    /// <summary>全部展开。</summary>
    public bool IsExpandedAll
    {
        get => granularity == ChatListGranularity.Expanded;
        set { if (value) Granularity = ChatListGranularity.Expanded; }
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

    public ChatListQuickFilter QuickFilter
    {
        get => quickFilter;
        set => SetQuickFilter(value);
    }

    public bool IsQuickAll
    {
        get => quickFilter == ChatListQuickFilter.All;
        set { if (value) QuickFilter = ChatListQuickFilter.All; }
    }

    public bool IsQuickKey
    {
        get => quickFilter == ChatListQuickFilter.Key;
        set { if (value) QuickFilter = ChatListQuickFilter.Key; }
    }

    public bool IsQuickFailed
    {
        get => quickFilter == ChatListQuickFilter.Failed;
        set { if (value) QuickFilter = ChatListQuickFilter.Failed; }
    }

    public bool HasFilters => mentionsMe || pendingOnly || quickFilter != ChatListQuickFilter.All
        || !showMessages || !showCards || !showTasks || !showDecisions || !showSystem
        || !showPhases || !showBackgroundTasks || !showTools || !showSkills || !showThoughts || !showSubagents || showPlanChanges
        || aggregation != ChatListAggregation.Phase || granularity != ChatListGranularity.Aggregated;

    /// <summary>
    /// Whether anything is waiting on the user. With a scan result this is the verified state of the whole
    /// branch — including cards that are still outside the loaded history — so the header badge and the filter
    /// panel always agree; without a scan it falls back to the loaded rows.
    /// </summary>
    public bool HasPending => scanPendingKnown
        ? !scanPendingComplete || scanPendingCount > 0
        : pendingCount > 0;

    /// <summary>
    /// The panel's pending number. With a scan result it is the verified count for the whole branch; a scan
    /// that did not finish, or cards whose branch could not be verified, are marked partial or unknown
    /// instead of being shown as a total. Without a scan it falls back to the loaded rows.
    /// </summary>
    public string PendingChipText => scanPendingKnown
        ? scanPendingComplete
            ? scanPendingCount.ToString()
            : scanPendingCount > 0
                ? $"{scanPendingCount} · {Loc.T("Chat.List.PendingPartial")}"
                : Loc.T("Chat.List.PendingUnknown")
        : pendingCount.ToString();

    public bool HasPendingScan => scanPendingKnown;

    public bool IsPendingScanComplete => scanPendingComplete;

    public int PendingScanCount => scanPendingCount;

    /// <summary>Publishes the full-scan result; an incomplete scan is never shown as a total.</summary>
    public void SetPendingScanResult(int confirmed, int unverified, bool complete)
    {
        scanPendingKnown = true;
        scanPendingComplete = complete;
        scanPendingCount = confirmed;
        RaisePendingScanChanged();
    }

    /// <summary>Drops the scan number so a value from another branch or an earlier state is never reused.</summary>
    public void ClearPendingScanResult()
    {
        if (!scanPendingKnown && !scanPendingComplete && scanPendingCount == 0) return;
        scanPendingKnown = false;
        scanPendingComplete = false;
        scanPendingCount = 0;
        RaisePendingScanChanged();
    }

    private void RaisePendingScanChanged()
    {
        OnPropertyChanged(nameof(PendingChipText));
        OnPropertyChanged(nameof(HasPending));
        OnPropertyChanged(nameof(HasPendingScan));
        OnPropertyChanged(nameof(IsPendingScanComplete));
        OnPropertyChanged(nameof(PendingScanCount));
    }

    /// <summary>Out-of-page reply targets count as "mine" only when their author was really verified.</summary>
    public void UseReplyTargetLookup(Func<Guid, bool?>? lookup)
    {
        replyTargetIsMine = lookup;
        myMessageIds = null;
        View.Refresh();
        RefreshCounts();
    }

    /// <summary>A card's pending state changed; the list re-reads the whole pending set.</summary>
    public event Action? PendingStateChanged;

    public int PendingCount
    {
        get => pendingCount;
        private set
        {
            if (!SetProperty(ref pendingCount, value)) return;
            OnPropertyChanged(nameof(HasPending));
            OnPropertyChanged(nameof(PendingChipText));
        }
    }

    public int MentionCount
    {
        get => mentionCount;
        private set => SetProperty(ref mentionCount, value);
    }

    /// <summary>Rows that involve the user: @me, a reply to one of my messages, or a card waiting on me.</summary>
    public int InvolvesMeCount => mentionCount + pendingCount;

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
            if (quickFilter == ChatListQuickFilter.Key) parts.Add(Loc.T("Trace.Filter.Key"));
            else if (quickFilter == ChatListQuickFilter.Failed) parts.Add(Loc.T("Trace.Filter.Failed"));
            if (mentionsMe) parts.Add(Loc.T("Chat.List.MentionsMe"));
            if (pendingOnly) parts.Add(Loc.T("Chat.List.Pending"));
            if (!showMessages) parts.Add($"−{Loc.T("Chat.List.Messages")}");
            if (!showCards) parts.Add($"−{Loc.T("Chat.List.Cards")}");
            if (!showTasks) parts.Add($"−{Loc.T("Chat.List.Tasks")}");
            if (!showDecisions) parts.Add($"−{Loc.T("Chat.List.Decisions")}");
            if (!showSystem) parts.Add($"−{Loc.T("Chat.List.System")}");
            if (!showPhases) parts.Add($"−{Loc.T("Chat.List.Phases")}");
            if (!showBackgroundTasks) parts.Add($"−{Loc.T("Chat.List.Background")}");
            if (!showTools) parts.Add($"−{Loc.T("Chat.List.Tools")}");
            if (!showThoughts) parts.Add($"−{Loc.T("Work.0168")}");
            if (!showSkills) parts.Add($"−{Loc.T("Chat.List.Skills")}");
            if (!showSubagents) parts.Add($"−{Loc.T("Chat.List.Subagents")}");
            if (showPlanChanges) parts.Add(Loc.T("Chat.List.Plans"));
            if (aggregation != ChatListAggregation.Phase) parts.Add(Loc.T(aggregation == ChatListAggregation.Day ? "Chat.List.ByDay" : "Chat.List.NoAggregation"));
            if (granularity != ChatListGranularity.Aggregated) parts.Add(Loc.T("Chat.List.Granularity.Expanded"));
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
        showPhases = true;
        showBackgroundTasks = true;
        showTools = true;
        showSkills = true;
        showThoughts = true;
        showPlanChanges = false;
        showSubagents = true;
        quickFilter = ChatListQuickFilter.All;
        aggregation = ChatListAggregation.Phase;
        granularity = ChatListGranularity.Aggregated;
        myMessageIds = null;
        OnPropertyChanged(string.Empty);
        View.Refresh();
        RefreshCounts();
        Changed?.Invoke();
    }

    /// <summary>Re-evaluate mentions after the user's call name or a message body changes.</summary>
    public void Refresh()
    {
        myMessageIds = null;
        View.Refresh();
        RefreshCounts();
        OnPropertyChanged(nameof(MentionCount));
        OnPropertyChanged(nameof(InvolvesMeCount));
        OnPropertyChanged(nameof(IsEmpty));
        Changed?.Invoke();
    }

    public event Action? Changed;

    public string EmptyText => Loc.T("Chat.List.Empty");

    public string EmptyHint => Loc.T("Chat.List.EmptyHint");

    public bool Matches(object item)
    {
        if (item is HistoryEdgeViewModel) return true;
        if (item is DayDividerViewModel) return ShowDayDividers;
        if (mentionsMe && !Involves(item)) return false;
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

    /// <summary>
    /// "涉及我": the body @mentions me, the message answers one of my messages, or the card is waiting on me.
    /// A reply target that is not loaded counts only when its author was really verified for this branch;
    /// an unverified target is never assumed to be mine.
    /// A loaded reply is its own row, so a root no longer stands in for the replies under it.
    /// </summary>
    public bool Involves(object item) => IsMention(item) || IsReplyToMe(item) || IsPending(item);

    private bool IsMention(object item) =>
        item is MessageItemViewModel message
        && message.Author is not null
        && MentionText.MentionsSelf(message.Body, group.UserCallName);

    private bool IsReplyToMe(object item)
    {
        if (item is not MessageItemViewModel message) return false;
        // 只有 ReplyToMessageId 是实际直接回复目标；ParentMessageId 只是扁平 thread root，不能当作回复主楼作者。
        if (message.IsMine || message.ReplyToMessageId is not { } replyTo) return false;
        if (MyMessageIds().Contains(replyTo)) return true;
        // 页外目标：只有核实过作者是我的才算；未知一律不算。
        return replyTargetIsMine?.Invoke(replyTo) == true;
    }

    /// <summary>
    /// The threads that are really open under this branch's rows: a message's own inline thread and the
    /// threads a card carries. Nothing is opened or guessed here; only what is already loaded is listed.
    /// </summary>
    public IEnumerable<ThreadViewModel> LoadedThreads()
    {
        if (group.FlatMessageTimeline) yield break;
        foreach (var item in group.TimelineItems)
        {
            if (item is MessageItemViewModel message && message.InlineThread is { } thread) yield return thread;
            if (item is not ChatItemViewModel card || card.CardThreadRoots is not { } roots) continue;
            foreach (var root in roots)
                if (root.InlineThread is { } cardThread) yield return cardThread;
        }
    }

    /// <summary>
    /// The replies that are really loaded, de-duplicated by their real identity: a stored reply by its
    /// MessageId, a not yet confirmed local reply by its object. The "load older replies" edge is not a
    /// message and never becomes a row.
    /// </summary>
    public IReadOnlyList<MessageItemViewModel> LoadedReplies()
    {
        var byId = new HashSet<Guid>();
        var byReference = new HashSet<MessageItemViewModel>();
        var replies = new List<MessageItemViewModel>();
        foreach (var thread in LoadedThreads())
        {
            foreach (var reply in thread.Replies.OfType<MessageItemViewModel>())
            {
                if (reply.MessageId is { } id)
                {
                    if (!byId.Add(id)) continue;
                }
                else if (!byReference.Add(reply))
                {
                    continue;
                }

                replies.Add(reply);
            }
        }

        return replies;
    }

    /// <summary>
    /// Ids of the loaded messages that are really mine. A reply target that is not loaded cannot be verified
    /// (its author kind and agent live on the target itself), so it counts as unknown and is never assumed.
    /// </summary>
    private HashSet<Guid> MyMessageIds()
    {
        if (myMessageIds is not null) return myMessageIds;
        var ids = new HashSet<Guid>();
        foreach (var item in group.TimelineItems)
        {
            if (item is not MessageItemViewModel message) continue;
            if (message.IsMine && message.MessageId is { } id) ids.Add(id);
            if (message.InlineThread?.Replies is not { } replies) continue;
            foreach (var reply in replies.OfType<MessageItemViewModel>())
                if (reply.IsMine && reply.MessageId is { } replyId) ids.Add(replyId);
        }
        myMessageIds = ids;
        return ids;
    }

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

    /// <summary>One grouped switch in the combined panel sets several real switches with a single refresh.</summary>
    private void SetGroup(Action apply, params string[] propertyNames)
    {
        apply();
        myMessageIds = null;
        View.Refresh();
        foreach (var name in propertyNames) OnPropertyChanged(name);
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
        OnPropertyChanged(nameof(ShowDayDividers));
        View.Refresh();
        OnPropertyChanged(nameof(AggregateByPhase));
        OnPropertyChanged(nameof(AggregateByDay));
        OnPropertyChanged(nameof(NoAggregation));
        OnPropertyChanged(nameof(HasFilters));
        OnPropertyChanged(nameof(Summary));
        Changed?.Invoke();
    }

    private void SetGranularity(ChatListGranularity value)
    {
        if (granularity == value) return;
        granularity = value;
        OnPropertyChanged(nameof(Granularity));
        OnPropertyChanged(nameof(IsAggregated));
        OnPropertyChanged(nameof(IsExpandedAll));
        OnPropertyChanged(nameof(HasFilters));
        OnPropertyChanged(nameof(Summary));
        Changed?.Invoke();
    }

    private void SetQuickFilter(ChatListQuickFilter value)
    {
        if (quickFilter == value) return;
        quickFilter = value;
        OnPropertyChanged(nameof(QuickFilter));
        OnPropertyChanged(nameof(IsQuickAll));
        OnPropertyChanged(nameof(IsQuickKey));
        OnPropertyChanged(nameof(IsQuickFailed));
        OnPropertyChanged(nameof(HasFilters));
        OnPropertyChanged(nameof(Summary));
        Changed?.Invoke();
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        inCollectionChange = true;
        try
        {
            if (args.Action == NotifyCollectionChangedAction.Add && args.NewItems is not null)
            {
                foreach (var item in args.NewItems)
                {
                    if (item is INotifyPropertyChanged observable && tracked.Add(observable))
                        observable.PropertyChanged += OnItemChanged;
                }
            }
            else if (args.Action != NotifyCollectionChangedAction.Move)
            {
                Retrack();
            }
            myMessageIds = null;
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
            myMessageIds = null;
            var filterAffected = pendingOnly || mentionsMe;
            if (filterAffected) View.Refresh();
            RefreshCounts();
            if (filterAffected) Changed?.Invoke();
            PendingStateChanged?.Invoke();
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
                    if (Involves(message)) mentions++;
                    content++;
                    break;
                case TaskCardViewModel or SystemEventViewModel:
                    content++;
                    break;
                case DayDividerViewModel or HistoryEdgeViewModel:
                    break;
            }
        }

        // 已加载的回复各自成行，所以它们也计入内容与「涉及我」。
        var roots = group.TimelineItems.OfType<MessageItemViewModel>().Select(message => message.MessageId).OfType<Guid>().ToHashSet();
        var replies = LoadedReplies().Where(reply => reply.MessageId is not { } id || !roots.Contains(id)).ToArray();
        foreach (var reply in replies)
        {
            if (Involves(reply)) mentions++;
            content++;
        }

        var previousInvolved = InvolvesMeCount;
        PendingCount = pending;
        MentionCount = mentions;
        if (previousInvolved != InvolvesMeCount) OnPropertyChanged(nameof(InvolvesMeCount));
        VisibleContentCount = mentionsMe || pendingOnly || !HasAllKinds
            ? View.Cast<object>().Count(item => item is not DayDividerViewModel and not HistoryEdgeViewModel)
              + replies.Count(reply => Matches(reply))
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
