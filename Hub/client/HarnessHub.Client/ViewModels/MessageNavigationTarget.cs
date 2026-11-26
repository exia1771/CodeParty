using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.ViewModels;

/// <summary>The existing item and collection to reveal in the requesting window only.</summary>
public sealed record MessageNavigationTarget(GroupViewModel Group, ChatItemViewModel Item, ThreadViewModel? Thread,
    ChatItemViewModel? OuterItem = null);
