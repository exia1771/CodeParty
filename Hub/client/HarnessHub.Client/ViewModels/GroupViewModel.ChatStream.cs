using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// Phase 1 chat-stream projection, pluggable turn-attribution resolver, and truthful header live status.
/// Keeps <see cref="TimelineItems"/> untouched for <see cref="Views.Chat.ChatListView"/>.
/// </summary>
public sealed partial class GroupViewModel
{
    private DefaultFriendTurnAnchorResolver? defaultTurnAnchorResolver;
    private IFriendTurnAnchorResolver? turnAnchorResolver;
    private TimelineActivitiesViewModel? timelineActivities;
    private ChatStreamProjection? chatStream;
    private bool observingHeaderStatus;

    /// <summary>Shared read-only timeline activity feed supplying real historical tool/plan observations to chat snapshots.</summary>
    public TimelineActivitiesViewModel? TimelineActivities => timelineActivities;

    /// <summary>Raised when the attached <see cref="TimelineActivities"/> feed applies a page or resets.</summary>
    internal event Action? TimelineActivitiesChanged;

    public void SetTimelineActivities(TimelineActivitiesViewModel? feed)
    {
        if (ReferenceEquals(timelineActivities, feed)) return;
        if (timelineActivities is not null)
            timelineActivities.Changed -= OnTimelineActivitiesChanged;
        timelineActivities = feed;
        if (timelineActivities is not null)
            timelineActivities.Changed += OnTimelineActivitiesChanged;
        OnPropertyChanged(nameof(TimelineActivities));
        OnTimelineActivitiesChanged();
    }

    private void OnTimelineActivitiesChanged()
    {
        TimelineActivitiesChanged?.Invoke();
        chatStream?.Refresh();
    }

    /// <summary>Default deterministic attribution store aligned with Sol's 4-map contract.</summary>
    public DefaultFriendTurnAnchorResolver DefaultTurnAnchorResolver =>
        defaultTurnAnchorResolver ??= new DefaultFriendTurnAnchorResolver();

    /// <summary>Active attribution resolver used by <see cref="ChatStream"/>.</summary>
    public IFriendTurnAnchorResolver TurnAnchorResolver
    {
        get => turnAnchorResolver ?? DefaultTurnAnchorResolver;
        set
        {
            var next = value ?? DefaultTurnAnchorResolver;
            if (ReferenceEquals(turnAnchorResolver, next)) return;
            turnAnchorResolver = next;
            OnPropertyChanged();
            chatStream?.Refresh();
        }
    }

    /// <summary>Phase 1 chat-stream projection (anchored friend bubbles + flat threads + old-round background activity).</summary>
    public ChatStreamProjection ChatStream
    {
        get
        {
            if (chatStream is null)
            {
                EnsureHeaderStatusObservation();
                chatStream = new ChatStreamProjection(this);
            }
            return chatStream;
        }
    }

    /// <summary>Items rendered by the Phase 1 chat <c>ListBox</c>.</summary>
    public ObservableCollection<ChatItemViewModel> ChatItems => ChatStream.Items;

    /// <summary>Rebuilds the Phase 1 chat projection (e.g., after backend turn attributions arrive).</summary>
    public void RefreshChatStream()
    {
        chatStream?.Refresh();
        RaiseHeaderStatus();
    }

    /// <summary>True while at least one friend in the current branch is actively working.</summary>
    public bool HasHeaderWorkingStatus
    {
        get
        {
            EnsureHeaderStatusObservation();
            return Activity.WorkingCount > 0;
        }
    }

    /// <summary>Truthful compact status meta shown beside the title in the unified page header.</summary>
    public string? HeaderStatusText
    {
        get
        {
            EnsureHeaderStatusObservation();
            var working = Activity.AllRows.Where(row => row.IsWorking).ToList();
            if (working.Count == 1)
                return Members.Count <= 1
                    ? Loc.F("Chat.Header.SoloWorking", working[0].Name)
                    : Loc.F("Chat.Header.WorkingMeta", working[0].Name, Members.Count);
            if (working.Count > 1)
                return Loc.F("Chat.Header.WorkingCountMeta", working.Count, Math.Max(Members.Count, working.Count));
            if (IsDirect && DirectFriend?.ChatRuntime is { } runtime
                && (runtime.Snapshot.Model.DisplayName ?? runtime.Snapshot.Model.Id) is { Length: > 0 })
                return runtime.ModelName;
            if (Members.Count > 0)
                return Members.Count == 1 ? Loc.T("Chat.Header.OneFriend") : Loc.F("Chat.Header.FriendsCount", Members.Count);
            return null;
        }
    }

    /// <summary>Locates the index span of an expanded flat thread inside <see cref="ChatItems"/>.</summary>
    internal bool TryGetExpandedChatThreadSpan(ThreadViewModel thread, out int rootIndex, out int lastIndex)
    {
        rootIndex = -1;
        lastIndex = -1;
        if (!thread.Root.IsThreadExpanded || thread.Replies.Count == 0) return false;
        var items = ChatItems;
        rootIndex = items.IndexOf(thread.TimelineRoot);
        if (rootIndex < 0) return false;
        var last = -1;
        for (var i = thread.Replies.Count - 1; i >= 0; i--)
        {
            var idx = items.IndexOf(thread.Replies[i]);
            if (idx > rootIndex)
            {
                last = idx;
                break;
            }
        }
        if (last <= rootIndex) return false;
        lastIndex = last;
        return true;
    }

    private void EnsureHeaderStatusObservation()
    {
        if (observingHeaderStatus) return;
        observingHeaderStatus = true;
        Activity.AllRows.CollectionChanged += OnHeaderActivityChanged;
        Activity.PropertyChanged += OnHeaderActivityPropertyChanged;
    }

    private void OnHeaderActivityChanged(object? sender, NotifyCollectionChangedEventArgs args) => RaiseHeaderStatus();

    private void OnHeaderActivityPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ActivityBarViewModel.WorkingCount) or nameof(ActivityBarViewModel.HasRows) or null or "")
            RaiseHeaderStatus();
    }

    private void RaiseHeaderStatus()
    {
        OnPropertyChanged(nameof(HasHeaderWorkingStatus));
        OnPropertyChanged(nameof(HeaderStatusText));
    }
}
