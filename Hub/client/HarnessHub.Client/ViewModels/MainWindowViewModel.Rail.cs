using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using HarnessHub.Client.ViewModels.Members;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// Persistent avatar rail: one entry per group or friend, with the friend's direct conversation attached to the
/// friend. The rail is deliberately conservative about ordering: it is rebuilt on list membership / pin / hidden
/// changes only, never on every message, so reading does not make rows jump.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private bool railTransitioning;
    private bool railPendingBranchRefresh;
    private bool railPendingFriendsRefresh;
    private bool railPendingRebuild;
    private bool railSortDirty = true;
    private bool railRebuilding;

    public ObservableCollection<RailEntryViewModel> RailEntries { get; } = [];

    /// <summary>Task conversations remain reachable as a historical compatibility section; they never get an avatar.</summary>
    public ObservableCollection<GroupViewModel> TaskConversations { get; } = [];

    public bool IsRailTransitioning => railTransitioning;

    public bool HasRailEntries => RailEntries.Count > 0;

    /// <summary>
    /// Called by the main window while the second-level list is moving. Branch reads and friend-list refreshes are
    /// folded into at most one trailing refresh so the animation never rebuilds rows on the UI thread.
    /// </summary>
    public void SetRailTransitioning(bool value)
    {
        if (railTransitioning == value) return;
        railTransitioning = value;
        OnPropertyChanged(nameof(IsRailTransitioning));
        if (value)
        {
            return;
        }

        if (railPendingFriendsRefresh)
        {
            railPendingFriendsRefresh = false;
            RefreshFriends();
        }

        if (railPendingBranchRefresh)
        {
            railPendingBranchRefresh = false;
            _ = RefreshRailBranchesAsync();
        }

        if (railPendingRebuild)
        {
            railPendingRebuild = false;
            RebuildRailEntries();
        }
    }

    /// <summary>The selected identity, not the selected conversation: friends resolve through their direct chat.</summary>
    public RailEntryViewModel? SelectedRailEntry
    {
        get
        {
            if (SelectedGroup is not { } group) return null;
            if (group.IsDirect && group.DirectAgentId is { } agentId)
            {
                return RailEntries.FirstOrDefault(entry => entry.Friend?.AgentId == agentId);
            }

            return RailEntries.FirstOrDefault(entry => ReferenceEquals(entry.Group, group));
        }
        set
        {
            if (value is not null) OpenRailEntry(value);
        }
    }

    /// <summary>Avatar click: open the group's last branch, or the friend's existing/new direct conversation.</summary>
    public void OpenRailEntry(RailEntryViewModel entry)
    {
        InvalidateRailBranchNavigation();
        if (entry.Group is { } group)
        {
            OpenConversation(group);
        }
        else if (entry.Friend is { } friend)
        {
            if (entry.DirectGroup is { IsListed: true } direct)
            {
                OpenConversation(direct);
            }
            else
            {
                // Hidden / absent: the existing server flow restores the conversation and clears HiddenAt.
                _ = OpenDirectChatAsync(friend);
            }
        }

        OnPropertyChanged(nameof(SelectedRailEntry));
    }

    public void ToggleRailExpanded() => IsRailExpanded = !IsRailExpanded;

    private void InitializeRail()
    {
        serviceGroups.CollectionChanged += OnRailGroupsChanged;
        PropertyChanged += OnRailShellPropertyChanged;
        RebuildRailEntries();
    }

    private void OnRailGroupsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        railSortDirty = true;
        RequestRailRebuild();
    }

    private void OnRailShellPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(Friends):
                // Identities usually did not change on the 30 s poll: keep the current order and only refresh values.
                RequestRailRebuild();
                break;
            case nameof(SelectedGroup):
                InvalidateRailBranchNavigation();
                OnPropertyChanged(nameof(SelectedRailEntry));
                break;
        }
    }

    private void OnRailEntrySortChanged(RailEntryViewModel entry)
    {
        if (railRebuilding) return;
        railSortDirty = true;
        RequestRailRebuild();
    }

    private void RequestRailRebuild()
    {
        if (railTransitioning)
        {
            railPendingRebuild = true;
            return;
        }

        RebuildRailEntries();
    }

    private void RebuildRailEntries()
    {
        if (railTransitioning)
        {
            railPendingRebuild = true;
            return;
        }

        if (railRebuilding) return;
        railRebuilding = true;
        try
        {
            var wanted = new List<DesiredRailEntry>();
            foreach (var group in serviceGroups)
            {
                if (group.IsDirect || group.IsTaskConversation) continue;
                wanted.Add(new DesiredRailEntry($"g:{group.ProjectId?.ToString("N") ?? group.Name}", group, null, null));
            }

            var friendsById = Friends
                .Where(friend => friend.AgentId is not null)
                .GroupBy(friend => friend.AgentId!.Value)
                .ToDictionary(items => items.Key, items => items.First());

            var seenDirectAgents = new HashSet<Guid>();
            foreach (var direct in serviceGroups.Where(group => group.IsDirect))
            {
                if (direct.DirectAgentId is { } agentId && friendsById.TryGetValue(agentId, out var friend) && seenDirectAgents.Add(agentId))
                {
                    // Preserve existing direct conversations in place; friends without an existing direct conversation
                    // no longer get a default private-chat slot on the rail.
                    wanted.Add(new DesiredRailEntry($"f:{agentId:N}", null, friend, direct));
                }
                else
                {
                    wanted.Add(new DesiredRailEntry($"g:{direct.ProjectId?.ToString("N") ?? direct.Name}", direct, null, null));
                }
            }

            var desiredKeys = wanted.Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
            var keysUnchanged = desiredKeys.SetEquals(RailEntries.Select(entry => entry.Key));
            var applyOrder = !keysUnchanged || railSortDirty;

            var sequence = applyOrder
                ? wanted
                    .OrderBy(entry => IsHidden(entry) ? 2 : 0)
                    .ThenBy(entry => Conversation(entry)?.PinnedAt is null ? 1 : 0)
                    .ThenByDescending(entry => Conversation(entry)?.PinnedAt)
                    .ThenByDescending(entry => Conversation(entry)?.LastActivityAt ?? DateTimeOffset.MinValue)
                    .ThenBy(entry => entry.Friend?.Name ?? entry.Group?.Name ?? string.Empty, StringComparer.CurrentCulture)
                    .ToArray()
                : wanted.ToArray();

            var existing = RailEntries.ToDictionary(entry => entry.Key);
            for (var index = RailEntries.Count - 1; index >= 0; index--)
            {
                if (desiredKeys.Contains(RailEntries[index].Key)) continue;
                RailEntries[index].SortKeyChanged -= OnRailEntrySortChanged;
                RailEntries[index].Detach();
                RailEntries.RemoveAt(index);
            }

            if (!applyOrder)
            {
                foreach (var target in sequence)
                {
                    if (existing.TryGetValue(target.Key, out var current)) current.Bind(target.Group, target.Friend, target.Direct);
                }
            }
            else
            {
                for (var index = 0; index < sequence.Length; index++)
                {
                    var target = sequence[index];
                    if (!existing.TryGetValue(target.Key, out var current))
                    {
                        current = new RailEntryViewModel(target.Key, target.Group, target.Friend, target.Direct);
                        current.SortKeyChanged += OnRailEntrySortChanged;
                        RailEntries.Insert(index, current);
                        continue;
                    }

                    current.Bind(target.Group, target.Friend, target.Direct);
                    var at = RailEntries.IndexOf(current);
                    if (at != index) RailEntries.Move(at, index);
                }
            }

            var tasks = serviceGroups
                .Where(group => group.IsTaskConversation)
                .OrderByDescending(group => group.LastActivityAt)
                .ThenBy(group => group.Name, StringComparer.CurrentCulture)
                .ToArray();
            if (!TaskConversations.SequenceEqual(tasks))
            {
                TaskConversations.Clear();
                foreach (var group in tasks) TaskConversations.Add(group);
            }

            railSortDirty = false;
            OnPropertyChanged(nameof(HasRailEntries));
            OnPropertyChanged(nameof(SelectedRailEntry));
        }
        finally
        {
            railRebuilding = false;
        }
    }

    private static GroupViewModel? Conversation(DesiredRailEntry entry) => entry.Direct ?? entry.Group;
    private static bool IsHidden(DesiredRailEntry entry) => Conversation(entry) is { IsListed: false };

    private readonly record struct DesiredRailEntry(string Key, GroupViewModel? Group, MemberViewModel? Friend, GroupViewModel? Direct);
}
