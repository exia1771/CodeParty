namespace HarnessHub.Client.ViewModels;

/// <summary>
/// What a chat view's code-behind needs from whoever hosts it: the main window or a pop-out
/// conversation window (<see cref="ChatWindowViewModel"/>).
/// </summary>
public interface IChatHost
{
    GroupViewModel? SelectedGroup { get; }

    Chat.ConversationSearchViewModel? Search => null;

    Task<MessageNavigationTarget> NavigateToMessageAsync(Guid messageId, CancellationToken cancellationToken) =>
        Task.FromException<MessageNavigationTarget>(new InvalidOperationException("当前会话无法跳转"));

    /// <summary>True when the host renders the floating overview tiles toggle in the chat header.</summary>
    bool ShowsTilesToggle => false;

    /// <summary>True while the floating overview tiles are shown over this host's chat area.</summary>
    bool IsTilesVisible => false;

    /// <summary>Shows or hides the floating overview tiles without changing the chat area's width.</summary>
    void ToggleTiles() { }
}
