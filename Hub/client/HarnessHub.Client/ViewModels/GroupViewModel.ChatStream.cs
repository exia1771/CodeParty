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

    /// <summary>Locates the index span of an expanded flat thread inside <see cref="ChatItems"/>.</summary>
    internal bool TryGetExpandedChatThreadSpan(ThreadViewModel thread, out int rootIndex, out int lastIndex)
    {
        rootIndex = -1;
        lastIndex = -1;
        if (!thread.Root.IsThreadExpanded || thread.Replies.Count == 0) return false;
        var items = ChatItems;
        rootIndex = items.IndexOf(thread.TimelineRoot);
        if (rootIndex < 0 && thread.Root.MessageId is { } rootMsgId
            && ChatStream.ResolveDisplayItem(rootMsgId) is { } hostedRoot)
        {
            rootIndex = items.IndexOf(hostedRoot);
        }
        if (rootIndex < 0) return false;
        var last = -1;
        for (var i = thread.Replies.Count - 1; i >= 0; i--)
        {
            var reply = thread.Replies[i];
            var idx = items.IndexOf(reply);
            if (idx < 0 && reply is MessageItemViewModel { MessageId: { } replyId }
                && ChatStream.ResolveDisplayItem(replyId) is { } hosted)
            {
                idx = items.IndexOf(hosted);
            }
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
}
