using HarnessHub.Client.Localization;
namespace HarnessHub.Client.ViewModels;

/// <summary>
/// What a chat view's code-behind needs from whoever hosts it: the main window or a pop-out
/// conversation window (<see cref="ChatWindowViewModel"/>).
/// </summary>
public interface IChatHost
{
    GroupViewModel? SelectedGroup { get; }
    UsageDashboardViewModel? UsageDashboard => null;

    Chat.ConversationSearchViewModel? Search => null;

    Task<MessageNavigationTarget> NavigateToMessageAsync(Guid messageId, CancellationToken cancellationToken) =>
        Task.FromException<MessageNavigationTarget>(new InvalidOperationException(Loc.T("Chat.0067")));

    /// <summary>True when the host renders the floating overview tiles toggle in the chat header.</summary>
    bool ShowsTilesToggle => false;

    /// <summary>True while the floating overview tiles are shown over this host's chat area.</summary>
    bool IsTilesVisible => false;

    bool IsWorkspaceTileVisible => IsTilesVisible;
    bool IsMembersTileVisible => IsTilesVisible;
    void HideWorkspaceTile() { }
    void HideMembersTile() { }
    void ShowMembersTile() { if (!IsTilesVisible) ToggleTiles(); }

    /// <summary>True when Browser Use live observation is enabled in Labs and supported by the connected Hub.</summary>
    bool IsBrowserUseEnabled => false;

    /// <summary>True when website account settings can be opened directly from preview or chat surfaces.</summary>
    bool CanOpenWebsiteSettings => false;

    /// <summary>Opens All Settings positioned on website accounts, optionally focusing a site origin or account display label.</summary>
    void OpenWebsiteSettings(string? siteOrigin = null, string? accountLabel = null) { }

    /// <summary>True when the host can delete the global friend represented by <paramref name="member"/>.</summary>
    bool CanDeleteFriend(Members.MemberViewModel? member) => false;

    /// <summary>Starts the existing global friend delete confirmation flow for <paramref name="member"/>.</summary>
    void RequestDeleteFriend(Members.MemberViewModel member) { }

    /// <summary>True when the host can open the global friend editor for <paramref name="member"/>.</summary>
    bool CanEditFriend(Members.MemberViewModel? member) => false;

    /// <summary>Opens the existing friend editor for <paramref name="member"/> in the window that asked for it.</summary>
    void RequestEditFriend(Members.MemberViewModel member) { }

    /// <summary>Hide all when any tile is visible; otherwise show all, without changing chat width.</summary>
    void ToggleTiles() { }
}
