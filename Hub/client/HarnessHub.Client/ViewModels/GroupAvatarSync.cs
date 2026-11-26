using HarnessHub.Client.ViewModels.Members;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// Applies one successful friends read to the default group avatars of groups that are not open
/// (2026-11-09 review). Two rules matter here:
/// <list type="bullet">
/// <item>An empty list is a real result: the team's last friend was archived, so the montage must clear.
/// Only a failed read keeps the previous avatars (the caller then never invokes this).</item>
/// <item>The list belongs to one team; groups of another team are never touched, otherwise team A's
/// names would look like "archived" friends in team B and remove them.</item>
/// </list>
/// </summary>
public static class GroupAvatarSync
{
    public static void Apply(
        IEnumerable<GroupViewModel> groups,
        Guid teamId,
        IReadOnlyList<MemberViewModel> friends,
        GroupViewModel? openGroup = null)
    {
        var byAgent = new Dictionary<Guid, MemberViewModel>();
        foreach (var friend in friends)
        {
            if (friend.AgentId is { } id)
            {
                byAgent[id] = friend;
            }
        }

        foreach (var group in groups)
        {
            // The open group follows its live members instead; direct conversations never draw a montage.
            if (group.TeamId != teamId || group.IsDirect || ReferenceEquals(group, openGroup))
            {
                continue;
            }

            group.SyncAvatarMembers(byAgent);
        }
    }
}
