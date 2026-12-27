using System.Collections.ObjectModel;
using System.ComponentModel;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Contracts.Branches;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// Branch rows under the selected conversation in the second-level rail (2026-11-10 一期：“左侧会话列表展开之后，会话头像下会一次性展开分支列表”).
/// An open conversation shows its live <see cref="ConversationBranchesViewModel.Branches"/> (session state, unread, viewed);
/// any other conversation shows a list read once by <see cref="MainWindowViewModel"/> when the rail expands
/// (<see cref="ApplyRailBranches"/>), so the rows are available without opening the conversation.
/// 2026-11-17 Exia：平铺展示，不再手动收起；列表装得下就全部显示，超出视口才用“显示更多”每次加一批并允许滚动。
/// </summary>
public sealed partial class GroupViewModel
{
    private readonly ObservableCollection<ConversationBranchItemViewModel> railRead = [];
    private readonly HashSet<ConversationBranchItemViewModel> observedRailItems = [];
    private DateTimeOffset? railReadAt;

    /// <summary>The rows the rail shows: live when this conversation is open and its list is read, else the last standalone read.</summary>
    public IEnumerable<ConversationBranchItemViewModel> RailBranches =>
        (branches is { IsSupported: true, IsListLoaded: true } live ? live.Branches : railRead)
            .Where(item => !item.IsSideQuestion);

    public bool HasRailBranches => RailBranches.Any();

    /// <summary>Rows the current details viewport fits; measured by <c>GroupRailDetails</c> from its scroll viewport.</summary>
    private int railVisibleCapacity;

    /// <summary>Rows the reader asked for beyond the viewport with “显示更多”. Reset whenever the list is reopened.</summary>
    private int railExtraRows;

    /// <summary>“显示更多” reveals one batch, never the whole list at once.</summary>
    public const int RailBranchBatch = 5;

    /// <summary>The rows drawn: what the viewport fits, plus what the reader revealed with 显示更多.</summary>
    public ObservableCollection<ConversationBranchItemViewModel> RailBranchesShown { get; } = [];

    /// <summary>Keeps <see cref="RailBranchesShown"/> in step in place (insert / move / remove), so row containers and their animations survive refreshes.</summary>
    private void SyncRailShown()
    {
        var all = RailBranches.Where(item => item is not null).ToList();
        ObserveRailItems(all);

        // Prioritise the complete candidate set before the viewport truncates it. Sorting only the
        // already-truncated projection leaves a waiting branch hidden behind 显示更多.
        var ordered = all
            .OrderByDescending(RailAttention)
            .ThenByDescending(item => item.HasUnread)
            .ToList();

        List<ConversationBranchItemViewModel> wanted;
        if (railVisibleCapacity <= 0)
        {
            // Not measured yet (for example a list built before its window exists): keep the old five-row seed.
            var limit = Math.Min(ordered.Count, RailBranchBatch + railExtraRows);
            wanted = ordered.Take(limit).ToList();
            if (limit < ordered.Count && ordered.FirstOrDefault(item => item.IsViewed) is { } viewed && !wanted.Contains(viewed))
                wanted[^1] = viewed;
        }
        else if (ordered.Count <= railVisibleCapacity)
        {
            wanted = ordered;
        }
        else
        {
            // Leave one row for the 显示更多 button while any rows remain hidden.
            var rowsBeforeButton = Math.Max(1, railVisibleCapacity - 1);
            var limit = Math.Min(ordered.Count, rowsBeforeButton + railExtraRows);
            wanted = ordered.Take(limit).ToList();
            if (limit < ordered.Count && ordered.FirstOrDefault(item => item.IsViewed) is { } viewed && !wanted.Contains(viewed))
                wanted[^1] = viewed;
        }

        SyncRailRows(RailBranchesShown, wanted);
        RaiseRailMore();
    }

    private static void SyncRailRows(ObservableCollection<ConversationBranchItemViewModel> rows,
        IReadOnlyList<ConversationBranchItemViewModel> wanted)
    {
        for (var index = rows.Count - 1; index >= 0; index--)
            if (!wanted.Contains(rows[index])) rows.RemoveAt(index);
        for (var index = 0; index < wanted.Count; index++)
        {
            var at = rows.IndexOf(wanted[index]);
            if (at < 0) rows.Insert(index, wanted[index]);
            else if (at != index) rows.Move(at, index);
        }
    }

    private static int RailAttention(ConversationBranchItemViewModel item) => item.Session switch
    {
        { Waiting: > 0 } => 4,
        { Retrying: > 0 } or { Blocked: > 0 } or { ModelUnavailable: > 0 } => 3,
        { Working: > 0 } => 2,
        { ProcessingUnconfirmed: > 0 } => 1,
        _ => 0
    };

    /// <summary>Session and unread changes re-order the complete projection without changing the source list.</summary>
    private void ObserveRailItems(IReadOnlyList<ConversationBranchItemViewModel> items)
    {
        foreach (var stale in observedRailItems.Where(item => item is not null && !items.Contains(item)).ToArray())
        {
            stale.PropertyChanged -= OnRailItemChanged;
            observedRailItems.Remove(stale);
        }
        foreach (var item in items)
        {
            if (item is not null && observedRailItems.Add(item)) item.PropertyChanged += OnRailItemChanged;
        }
    }

    private void OnRailItemChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName is nameof(ConversationBranchItemViewModel.Session)
            or nameof(ConversationBranchItemViewModel.HasUnread))
            SyncRailShown();
    }

    private void OnLiveRailBranchesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
    {
        railBranchTipPreferStandalone = false;
        RaiseRailBranches();
    }

    private ObservableCollection<ConversationBranchItemViewModel>? observedLiveBranches;

    /// <summary>Follows the open conversation's live branch collection (adds / removes / reorders).</summary>
    private void ObserveLiveRailBranches(ConversationBranchesViewModel? value)
    {
        if (observedLiveBranches is not null) observedLiveBranches.CollectionChanged -= OnLiveRailBranchesChanged;
        observedLiveBranches = value?.Branches;
        if (observedLiveBranches is not null) observedLiveBranches.CollectionChanged += OnLiveRailBranchesChanged;
    }

    public int RailHiddenCount => Math.Max(0, RailBranches.Count() - RailBranchesShown.Count);

    public bool ShowsRailMore => RailBranchesShown.Count < RailBranches.Count();

    public string RailMoreText => Loc.T("Branch.0002");

    public string RailMoreHint => ShowsRailMore ? Loc.F("Branch.0003", RailHiddenCount) : string.Empty;

    /// <summary>Called by the details view after it measures its scroll viewport; 0 means “not measured yet”.</summary>
    internal void SetRailVisibleCapacity(int rows)
    {
        rows = Math.Max(1, rows);
        if (railVisibleCapacity == rows) return;
        railVisibleCapacity = rows;
        SyncRailShown();
    }

    /// <summary>Reveal one more batch of rows; the rest stays reachable by scrolling.</summary>
    public void ShowMoreRailBranches(int count = RailBranchBatch)
    {
        if (!ShowsRailMore) return;
        railExtraRows += Math.Max(1, count);
        SyncRailShown();
    }

    /// <summary>Starts the next opening of the details list from the viewport capacity again.</summary>
    internal void ResetRailExpansion()
    {
        if (railExtraRows == 0) return;
        railExtraRows = 0;
        SyncRailShown();
    }

    /// <summary>The standalone read is older than this when the rail expands again.</summary>
    internal bool RailBranchesStale(DateTimeOffset now) => railReadAt is not { } at || now - at > TimeSpan.FromSeconds(30);

    /// <summary>Stores a standalone read of the branch list (for a conversation that is not open here).</summary>
    internal void ApplyRailBranches(ConversationBranchesView view, DateTimeOffset now)
    {
        railReadAt = now;
        var ordered = view.Branches
            .OrderByDescending(item => item.LastActiveAt)
            .ThenByDescending(item => item.Ordinal)
            .ToArray();
        // Keep rows in place where possible so the list does not flash on refresh.
        for (var index = railRead.Count - 1; index >= 0; index--)
        {
            if (ordered.All(item => item.BranchId != railRead[index].BranchId)) railRead.RemoveAt(index);
        }
        for (var index = 0; index < ordered.Length; index++)
        {
            var existing = railRead.FirstOrDefault(item => item.BranchId == ordered[index].BranchId);
            if (existing is null) railRead.Insert(Math.Min(index, railRead.Count), new ConversationBranchItemViewModel(ordered[index]));
            else
            {
                existing.Apply(ordered[index]);
                var at = railRead.IndexOf(existing);
                if (at != index && index < railRead.Count) railRead.Move(at, index);
            }
        }
        RegisterUnreadBranches(ordered.Select(item => item.BranchId));
        RecordRailBranchTipStandaloneRead(now);
        RaiseRailBranches();
    }

    internal void RaiseRailBranches()
    {
        OnPropertyChanged(nameof(RailBranches));
        OnPropertyChanged(nameof(HasRailBranches));
        SyncRailShown();
        RaiseRailBranchTip();
    }

    private void RaiseRailMore()
    {
        OnPropertyChanged(nameof(RailHiddenCount));
        OnPropertyChanged(nameof(ShowsRailMore));
        OnPropertyChanged(nameof(RailMoreText));
        OnPropertyChanged(nameof(RailMoreHint));
    }
}
