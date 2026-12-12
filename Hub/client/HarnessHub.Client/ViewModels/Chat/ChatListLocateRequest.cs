namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// The lightweight identity both modes use to find the same record: a message, an interaction card, an
/// observed activity or a session task. Anything the list cannot resolve stays null instead of being
/// guessed from time or position.
/// </summary>
public sealed record ChatListLocateRequest(
    Guid? MessageId = null,
    Guid? InteractionId = null,
    string? ActivityId = null,
    Guid? SessionTaskId = null,
    Guid? AgentId = null)
{
    public bool IsEmpty => MessageId is null && InteractionId is null && ActivityId is null && SessionTaskId is null;

    /// <summary>Builds the request from a real list row; unknown kinds yield an empty request.</summary>
    public static ChatListLocateRequest FromRow(object row) => row switch
    {
        MessageItemViewModel message => new ChatListLocateRequest(MessageId: message.MessageId),
        DecisionCardViewModel decision => new ChatListLocateRequest(MessageId: decision.MessageId),
        InteractionCardViewModel card => new ChatListLocateRequest(InteractionId: card.InteractionId),
        ApprovalRunViewModel run when run.Cards.Count > 0 => new ChatListLocateRequest(InteractionId: run.Cards[0].InteractionId),
        ChatListActivityRowViewModel activity => new ChatListLocateRequest(
            MessageId: activity.UserAnchorMessageId,
            ActivityId: activity.View.ActivityId,
            SessionTaskId: activity.View.SessionTaskId,
            AgentId: activity.View.AgentId),
        ChatListBackgroundRowViewModel background when background.UserAnchorMessageId is { } anchor =>
            new ChatListLocateRequest(MessageId: anchor, AgentId: background.Item.Row.Source.AgentId),
        ChatListActivityGroupViewModel group => group.Items.Select(FromRow)
            .FirstOrDefault(target => target.MessageId is not null) ?? new ChatListLocateRequest(),
        ChatListPhaseRowViewModel phase => new ChatListLocateRequest(SessionTaskId: phase.TaskId),
        _ => new ChatListLocateRequest()
    };
}

/// <summary>
/// What a cross-tab locate actually achieved. The caller can tell the reader why nothing was shown
/// instead of silently landing on some other row.
/// </summary>
public enum ChatListLocateResult
{
    /// <summary>The record is on screen now; folded phases or aggregated rows were expanded first.</summary>
    Revealed,

    /// <summary>The branch holds the record, but the current filter hides it. The filter was left alone.</summary>
    HiddenByFilter,

    /// <summary>Nothing loaded holds the record, and older history is still available to load.</summary>
    NotLoaded,

    /// <summary>This branch does not hold the record at all.</summary>
    NotFound
}
