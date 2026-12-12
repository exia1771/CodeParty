using System.Collections.ObjectModel;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Queries;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

/// <summary>A friend's reply to some message that the user has not looked at yet (2026-11-10 一期 R6 chat navigator).</summary>
public sealed record FriendReplyCue(Guid RootId, MemberViewModel Friend, DateTimeOffset At, Guid? ReplyMessageId = null)
{
    public string AccessibleName => Loc.F("Shell.0024", Friend.Name);
}

/// <summary>
/// Reply cues for the chat's right-hand navigator: “由于好友可能会回复其他好友信息，现在没有好的定位方式……增加一个好友回复提示的小气泡”.
/// A cue lives until its root message has been on screen (the navigator calls <see cref="DismissReplyCue"/>), and the list
/// is cleared with the timeline (conversation / branch switch).
/// </summary>
public sealed partial class GroupViewModel
{
    public ObservableCollection<FriendReplyCue> ReplyCues { get; } = [];

    internal Func<IReadOnlyList<Guid>, CancellationToken, Task<IReadOnlyList<MessageMarkerView>>>? ReadMessageMarkers { get; set; }
    internal event Action<Guid?>? MessageMarkersInvalidated;
    internal void InvalidateMessageMarkers(Guid? rootId = null) => MessageMarkersInvalidated?.Invoke(rootId);

    internal void NoteFriendReply(Guid rootId, MemberViewModel friend, Guid? replyMessageId = null)
    {
        var existing = ReplyCues.FirstOrDefault(cue => cue.RootId == rootId);
        if (existing is not null) ReplyCues.Remove(existing);
        ReplyCues.Add(new FriendReplyCue(rootId, friend, DateTimeOffset.UtcNow, replyMessageId));
        // Keep the newest few; older ones are still reachable through the thread chips.
        while (ReplyCues.Count > 12) ReplyCues.RemoveAt(0);
    }

    public void DismissReplyCue(Guid rootId)
    {
        foreach (var cue in ReplyCues.Where(cue => cue.RootId == rootId).ToArray()) ReplyCues.Remove(cue);
    }

    /// <summary>Removes exactly this cue, so a newer reply on the same root keeps its own bubble.</summary>
    public void DismissReplyCue(FriendReplyCue cue)
    {
        if (ReplyCues.Contains(cue)) ReplyCues.Remove(cue);
    }

    public void ClearReplyCues() => ReplyCues.Clear();
}
