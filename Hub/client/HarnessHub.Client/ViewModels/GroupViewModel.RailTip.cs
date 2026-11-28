using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// The left rail's avatar hover card (2026-11-07): a direct conversation shows its friend's runtime like the
/// chat avatar tooltip; a group lists the friends in it. An open group supplies its live members; any other
/// group reads them once on hover (<see cref="MainWindowViewModel.PrepareRailTip"/>) and refreshes after
/// <see cref="RailTipFreshFor"/>. Until a read lands the card says so instead of claiming "no friends".
/// </summary>
public sealed partial class GroupViewModel
{
    /// <summary>Rows the card lists; the rest are counted in <see cref="RailTipMoreText"/>.</summary>
    public const int RailTipLimit = 8;

    internal static readonly TimeSpan RailTipFreshFor = TimeSpan.FromSeconds(20);

    private IReadOnlyList<MemberViewModel>? railTipRead;
    private DateTimeOffset? railTipReadAt;
    private bool railTipLoading;
    private bool railTipFailed;

    /// <summary>The direct conversation's friend: the open snapshot's instance, else the team's.</summary>
    public MemberViewModel? RailTipPeer => DirectFriend ?? DirectPeer;

    private IReadOnlyList<MemberViewModel> RailTipSource => OrdinaryFriends(Members.Count > 0 ? Members : railTipRead ?? []);

    /// <summary>Busy friends first, at most <see cref="RailTipLimit"/>.</summary>
    public IReadOnlyList<MemberViewModel> RailTipMembers => RailTipSource.OrderBy(member => member.Presence).Take(RailTipLimit).ToArray();

    /// <summary>Every friend in the group, busy first, for the group detail window (2026-11-07).</summary>
    public IReadOnlyList<MemberViewModel> DetailMembers => RailTipSource.OrderBy(member => member.Presence).ToArray();

    public string? RailTipMoreText => RailTipSource.Count > RailTipLimit ? Loc.F("Shell.0025", RailTipSource.Count - RailTipLimit) : null;

    public string RailTipSummary
    {
        get
        {
            var source = RailTipSource;
            if (source.Count > 0)
            {
                var busy = source.Count(member => member.IsBusy);
                return busy == 0 ? Loc.F("Chat.0014", source.Count) : Loc.F("Shell.0026", source.Count, busy);
            }

            if (railTipFailed)
            {
                return Loc.T("Shell.0027");
            }

            return Members.Count > 0 ? Loc.T("Shell.0028")
                : railTipReadAt is null || railTipLoading ? Loc.T("Shell.0029") : Loc.T("Shell.0028");
        }
    }

    /// <summary>True when a hover should (re)read the members: the group is not open and the last read is missing or old.</summary>
    internal bool NeedsRailTipRead(DateTimeOffset now) =>
        !IsDirect && Members.Count == 0 && !railTipLoading && (railTipReadAt is not { } at || now - at >= RailTipFreshFor);

    internal void BeginRailTipRead()
    {
        railTipLoading = true;
        RaiseRailTip();
    }

    internal void CompleteRailTipRead(IReadOnlyList<MemberViewModel>? read, DateTimeOffset now)
    {
        railTipLoading = false;
        railTipFailed = read is null;
        if (read is not null)
        {
            railTipRead = OrdinaryFriends(read);
            railTipReadAt = now;
        }

        RaiseRailTip();
    }

    private void RaiseRailTip()
    {
        OnPropertyChanged(nameof(RailTipMembers));
        OnPropertyChanged(nameof(DetailMembers));
        OnPropertyChanged(nameof(RailTipMoreText));
        OnPropertyChanged(nameof(RailTipSummary));
    }
}
