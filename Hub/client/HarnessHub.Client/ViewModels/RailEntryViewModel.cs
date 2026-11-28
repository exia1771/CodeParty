using System.ComponentModel;
using System.Windows.Media;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// One identity in the persistent avatar rail: a group, or a friend (the friend's direct conversation is attached
/// to the friend, never shown as a second avatar). The rail is an identity list, not a conversation list; the
/// second-level <c>GroupRailDetails</c> shows the group's branches or the friend's direct conversation.
/// </summary>
public sealed class RailEntryViewModel : ObservableObject
{
    private GroupViewModel? group;
    private MemberViewModel? friend;
    private GroupViewModel? direct;
    private bool bound;
    private bool sortInitialized;
    private bool lastHidden;
    private DateTimeOffset? lastPinned;
    private string lastName = string.Empty;

    /// <summary>Raised when only the values that can reorder the rail change (pin, hidden/list state, name).</summary>
    public event Action<RailEntryViewModel>? SortKeyChanged;

    public RailEntryViewModel(string key, GroupViewModel? group = null, MemberViewModel? friend = null, GroupViewModel? direct = null)
    {
        Key = key;
        Bind(group, friend, direct);
    }

    public string Key { get; }
    public GroupViewModel? Group => group;
    public MemberViewModel? Friend => friend;
    public GroupViewModel? DirectGroup => direct;
    public bool IsFriend => friend is not null;
    public bool IsGroup => group is not null;
    public bool HasDirectConversation => direct is not null;

    public string Name => group?.Name ?? friend?.Name ?? string.Empty;
    public string Initial => group?.Initial ?? friend?.Initial ?? "?";
    public Color StartColor => friend?.StartColor ?? group?.StartColor ?? Colors.CadetBlue;
    public Color EndColor => friend?.EndColor ?? group?.EndColor ?? Colors.SteelBlue;
    public ImageSource? AvatarImage => friend?.AvatarImage ?? group?.AvatarImage;
    public IReadOnlyList<GroupAvatarCell> AvatarCells => group?.AvatarCells ?? Array.Empty<GroupAvatarCell>();

    /// <summary>The direct conversation (or the group itself) that owns pin/unread/activity.</summary>
    public GroupViewModel? Conversation => direct ?? group;

    public DateTimeOffset? PinnedAt => Conversation?.PinnedAt;
    public bool IsPinned => PinnedAt is not null;
    public DateTimeOffset LastActivityAt => Conversation?.LastActivityAt ?? DateTimeOffset.MinValue;
    public bool IsHidden => Conversation is { IsListed: false };
    public int UnreadCount => Conversation?.UnreadCount ?? 0;
    public bool HasUnread => UnreadCount > 0;
    public string UnreadText => UnreadCount > 99 ? "99+" : UnreadCount.ToString();

    public string AccessibleName =>
        (IsFriend ? Loc.F("Ui.0192", Name) : Name)
        + (IsHidden ? Loc.T("Ui.0193") : string.Empty)
        + (IsPinned ? Loc.T("Shell.0047") : string.Empty)
        + (HasUnread ? Loc.F("Shell.0048", UnreadCount) : string.Empty);

    public string ToolTipText => IsFriend
        ? $"{Name} · {friend?.RailSubtitle ?? Loc.T("Ui.0153")}"
        : $"{Name} · {Conversation?.LastPreview ?? Loc.T("Ui.0154")}";

    internal void Bind(GroupViewModel? valueGroup, MemberViewModel? valueFriend, GroupViewModel? valueDirect)
    {
        if (bound && ReferenceEquals(group, valueGroup) && ReferenceEquals(friend, valueFriend) && ReferenceEquals(direct, valueDirect))
        {
            return;
        }

        bound = true;
        Detach();
        group = valueGroup;
        friend = valueFriend;
        direct = valueDirect;
        if (group is not null) group.PropertyChanged += OnSourceChanged;
        if (friend is not null) friend.PropertyChanged += OnSourceChanged;
        if (direct is not null) direct.PropertyChanged += OnSourceChanged;
        OnPropertyChanged(nameof(Group));
        OnPropertyChanged(nameof(Friend));
        OnPropertyChanged(nameof(DirectGroup));
        RaiseAll();
    }

    internal void Detach()
    {
        if (group is not null) group.PropertyChanged -= OnSourceChanged;
        if (friend is not null) friend.PropertyChanged -= OnSourceChanged;
        if (direct is not null) direct.PropertyChanged -= OnSourceChanged;
    }

    private void OnSourceChanged(object? sender, PropertyChangedEventArgs args)
    {
        // Values the rail renders or sorts by; unrelated runtime churn is ignored.
        if (args.PropertyName is nameof(GroupViewModel.Name) or nameof(GroupViewModel.UnreadCount) or nameof(GroupViewModel.HasUnread)
            or nameof(GroupViewModel.PinnedAt) or nameof(GroupViewModel.HiddenAt) or nameof(GroupViewModel.LastActivityAt)
            or nameof(GroupViewModel.AvatarImage) or nameof(GroupViewModel.AvatarCells)
            or nameof(MemberViewModel.Name) or nameof(MemberViewModel.AvatarImage) or nameof(MemberViewModel.RailSubtitle)
            or null or "")
        {
            RaiseAll();
        }
    }

    private void RaiseAll()
    {
        foreach (var name in new[]
                 {
                     nameof(Name), nameof(Initial), nameof(StartColor), nameof(EndColor), nameof(AvatarImage), nameof(AvatarCells),
                     nameof(PinnedAt), nameof(IsPinned), nameof(LastActivityAt), nameof(IsHidden), nameof(UnreadCount),
                     nameof(HasUnread), nameof(UnreadText), nameof(AccessibleName), nameof(ToolTipText), nameof(Conversation),
                     nameof(HasDirectConversation), nameof(IsFriend), nameof(IsGroup)
                 })
        {
            OnPropertyChanged(name);
        }

        var hidden = IsHidden;
        var pinned = PinnedAt;
        var nameValue = Name;
        if (sortInitialized && hidden == lastHidden && pinned == lastPinned && nameValue == lastName) return;
        sortInitialized = true;
        lastHidden = hidden;
        lastPinned = pinned;
        lastName = nameValue;
        SortKeyChanged?.Invoke(this);
    }
}
