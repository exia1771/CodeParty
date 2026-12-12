namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// Stable cross-tab navigation target shared between chat and list presentations.
/// Callers supply whichever authoritative identity they actually hold (never guessed, never transient display objects).
/// <see cref="AgentId"/> is auxiliary context only and cannot locate a record on its own.
/// </summary>
public sealed record ChatNavigationTarget(
    Guid? BranchId = null,
    Guid? MessageId = null,
    Guid? InteractionId = null,
    string? ActivityId = null,
    Guid? SessionTaskId = null,
    Guid? AgentId = null)
{
    public bool HasStableIdentity => MessageId is not null
        || InteractionId is not null
        || ActivityId is not null
        || SessionTaskId is not null;

    public bool HasTarget => HasStableIdentity;
}
