using System.Collections.ObjectModel;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// Phase 1 chat-stream projection and pluggable turn-attribution resolver.
/// Keeps <see cref="TimelineItems"/> untouched for <see cref="Views.Chat.ChatListView"/>.
/// </summary>
public sealed partial class GroupViewModel
{
    private DefaultFriendTurnAnchorResolver? defaultTurnAnchorResolver;
    private IFriendTurnAnchorResolver? turnAnchorResolver;
    private TimelineActivitiesViewModel? timelineActivities;
    private ChatStreamProjection? chatStream;
    private int chatStreamRefreshDepth;

    // The loader reads Items independently of which rows are visible in ChatItems.
    internal Func<Guid, bool>? AwaitingMessageAttribution { get; set; }

    /// <summary>Shared read-only timeline activity feed supplying real historical tool/plan observations to chat snapshots.</summary>
    public TimelineActivitiesViewModel? TimelineActivities => timelineActivities;

    /// <summary>Raised when the attached <see cref="TimelineActivities"/> feed applies a page or resets.</summary>
    internal event Action? TimelineActivitiesChanged;

    public void SetTimelineActivities(TimelineActivitiesViewModel? feed)
    {
        if (ReferenceEquals(timelineActivities, feed)) return;
        if (timelineActivities is not null)
            timelineActivities.PageApplied -= OnTimelineActivitiesChanged;
        timelineActivities = feed;
        if (timelineActivities is not null)
            timelineActivities.PageApplied += OnTimelineActivitiesChanged;
        OnPropertyChanged(nameof(TimelineActivities));
        OnTimelineActivitiesChanged(null);
    }

    private void OnTimelineActivitiesChanged(IReadOnlyDictionary<TimelineActivityView, TimelineActivityView>? revisions)
    {
        TimelineActivitiesChanged?.Invoke();
        chatStream?.RefreshActivities(revisions);
        SyncViewedBranchLiveTraceSummary();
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
        }
    }

    /// <summary>Phase 1 chat-stream projection (anchored friend bubbles + flat threads + old-round background activity).</summary>
    public ChatStreamProjection ChatStream => chatStream ??= new ChatStreamProjection(this);

    /// <summary>Items rendered by the Phase 1 chat <c>ListBox</c>.</summary>
    public ObservableCollection<ChatItemViewModel> ChatItems => ChatStream.Items;

    /// <summary>Rebuilds the Phase 1 chat projection (e.g., after backend turn attributions arrive).</summary>
    public void RefreshChatStream() => chatStream?.Refresh();

    // Keep the source collections and ID index current while applying one synchronous page.
    // The projection is lazy, so a background conversation needs no extra stream to batch it.
    internal IDisposable DeferChatStreamRefresh()
    {
        chatStreamRefreshDepth++;
        return new ChatStreamRefreshScope(this);
    }

    internal bool IsChatStreamRefreshDeferred => chatStreamRefreshDepth > 0;

    private sealed class ChatStreamRefreshScope(GroupViewModel group) : IDisposable
    {
        public void Dispose()
        {
            if (--group.chatStreamRefreshDepth == 0) group.chatStream?.FlushDeferredRefresh();
        }
    }

    /// <summary>Locates the index span of an expanded flat thread inside <see cref="ChatItems"/>.</summary>
    internal bool TryGetExpandedChatThreadSpan(ThreadViewModel thread, out int rootIndex, out int lastIndex)
    {
        foreach (var span in ChatStream.ExpandedThreads)
        {
            if (!ReferenceEquals(span.Root, thread.Root)) continue;
            rootIndex = span.Start;
            lastIndex = span.End;
            return true;
        }
        rootIndex = lastIndex = -1;
        return false;
    }
}
