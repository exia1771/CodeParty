using System.Collections.ObjectModel;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Localization;
using HarnessHub.Contracts.Branches;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// Hover metadata for <see cref="GroupViewModel"/>: retains lazy member lists for the group management popup
/// (<see cref="DetailMembers"/> / <see cref="RailTipSummary"/>) and supplies the rail avatar hover card's
/// recent-branches quick switcher (<see cref="RailTipBranches"/>, at most 5 sorted by last activity).
/// </summary>
public sealed partial class GroupViewModel
{
    /// <summary>Rows the legacy member summary lists; the rest are counted in <see cref="RailTipMoreText"/>.</summary>
    public const int RailTipLimit = 8;

    /// <summary>Maximum number of recent branches shown in a rail avatar hover card.</summary>
    public const int RailTipBranchLimit = 5;

    internal static readonly TimeSpan RailTipFreshFor = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan RailTipBranchFreshFor = TimeSpan.FromSeconds(20);

    private IReadOnlyList<MemberViewModel>? railTipRead;
    private DateTimeOffset? railTipReadAt;
    private int railTipReadVersion;
    private bool railTipLoading;
    private bool railTipFailed;

    private DateTimeOffset? railBranchTipReadAt;
    private bool railBranchTipLoading;
    private bool railBranchTipFailed;
    private bool railBranchTipUnsupported;
    private bool railBranchTipPreferStandalone;
    private int railBranchTipReadVersion;

    /// <summary>The direct conversation's friend: the open snapshot's instance, else the team's.</summary>
    public MemberViewModel? RailTipPeer => DirectFriend ?? DirectPeer;

    private IReadOnlyList<MemberViewModel> RailTipSource => OrdinaryFriends(Members.Count > 0 ? Members : railTipRead ?? []);

    /// <summary>Busy friends first, at most <see cref="RailTipLimit"/>.</summary>
    public IReadOnlyList<MemberViewModel> RailTipMembers => RailTipSource.OrderBy(member => member.Presence).Take(RailTipLimit).ToArray();

    /// <summary>Every friend in the group, busy first, for group management.</summary>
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

    internal int BeginRailTipRead()
    {
        var version = ++railTipReadVersion;
        railTipLoading = true;
        RaiseRailTip();
        return version;
    }

    internal void CompleteRailTipRead(IReadOnlyList<MemberViewModel>? read, DateTimeOffset now, int? version = null)
    {
        if (version is { } expected && expected != railTipReadVersion) return;
        railTipReadVersion++;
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

    public bool IsRailTipBranchesUnsupported => railBranchTipUnsupported || branches is { IsSupported: false };

    private bool UseStandaloneRailBranchTip => railBranchTipPreferStandalone || branches is not { IsSupported: true, IsListLoaded: true };

    private IEnumerable<ConversationBranchItemViewModel> RailTipBranchSource =>
        IsRailTipBranchesUnsupported
            ? []
            : UseStandaloneRailBranchTip ? railRead : branches!.Branches;

    private ObservableCollection<ConversationBranchItemViewModel>? railTipBranches;

    // Keep the ItemsSource stable so startup snapshots don't replace the button under the pointer.
    public IReadOnlyList<ConversationBranchItemViewModel> RailTipBranches =>
        railTipBranches ??= new ObservableCollection<ConversationBranchItemViewModel>(RecentRailBranches());

    private IEnumerable<ConversationBranchItemViewModel> RecentRailBranches() =>
        RailTipBranchSource
            .Where(item => !item.IsSideQuestion)
            .OrderByDescending(item => item.LastActiveAt)
            .ThenByDescending(item => item.Ordinal)
            .Take(RailTipBranchLimit);

    public bool HasRailTipBranches => RailTipBranches.Count > 0;

    public bool IsRailTipBranchesLoading => railBranchTipLoading;

    public bool HasRailTipBranchesError => railBranchTipFailed && !railBranchTipLoading;

    public string? RailTipBranchesEmptyText
    {
        get
        {
            if (HasRailTipBranches) return null;
            if (IsRailTipBranchesUnsupported) return Loc.T("Shell.0237");
            if (HasRailTipBranchesError) return Loc.T("Shell.0236");
            if (railBranchTipLoading || (railBranchTipReadAt is null && branches is not { IsListLoaded: true }))
            {
                return Loc.T("Branch.0196");
            }
            return Loc.T("Shell.0197");
        }
    }

    public string? RailTipBranchesNoticeText =>
        HasRailTipBranches && HasRailTipBranchesError
            ? Loc.T("Shell.0240")
            : null;

    internal bool NeedsRailBranchTipRead(DateTimeOffset now, bool isLiveConversation)
    {
        if (IsRailTipBranchesUnsupported) return false;
        if (isLiveConversation && branches is { IsSupported: true, IsListLoaded: true }) return false;
        return !railBranchTipLoading && (railBranchTipReadAt is not { } at || now - at >= RailTipBranchFreshFor);
    }

    internal int BeginRailBranchTipRead()
    {
        railBranchTipReadVersion++;
        railBranchTipLoading = true;
        railBranchTipFailed = false;
        railBranchTipUnsupported = false;
        RaiseRailBranchTip();
        return railBranchTipReadVersion;
    }

    internal void CompleteRailBranchTipRead(ConversationBranchesView view, int version, DateTimeOffset now)
    {
        if (version != railBranchTipReadVersion) return;
        railBranchTipLoading = false;
        railBranchTipFailed = false;
        railBranchTipUnsupported = false;
        ApplyRailBranches(view, now);
    }

    internal void FailRailBranchTipRead(int version)
    {
        if (version != railBranchTipReadVersion) return;
        railBranchTipLoading = false;
        railBranchTipFailed = true;
        railBranchTipUnsupported = false;
        RaiseRailBranchTip();
    }

    internal void CancelRailBranchTipRead(int? version = null)
    {
        if (version is { } expected && expected != railBranchTipReadVersion) return;
        if (!railBranchTipLoading && version is null) return;
        railBranchTipReadVersion++;
        railBranchTipLoading = false;
        RaiseRailBranchTip();
    }

    internal void MarkRailBranchTipUnsupported(int? version = null)
    {
        if (version is { } expected && expected != railBranchTipReadVersion) return;
        railBranchTipReadVersion++;
        railBranchTipLoading = false;
        railBranchTipFailed = false;
        railBranchTipUnsupported = true;
        railBranchTipPreferStandalone = false;
        RaiseRailBranchTip();
    }

    internal void RecordRailBranchTipStandaloneRead(DateTimeOffset now)
    {
        railBranchTipReadAt = now;
        railBranchTipFailed = false;
        railBranchTipUnsupported = false;
        railBranchTipPreferStandalone = true;
    }

    private void ResetRailBranchTipFromLive(ConversationBranchesViewModel? value)
    {
        railBranchTipPreferStandalone = false;
        if (value is { IsSupported: false })
        {
            railBranchTipUnsupported = true;
            railBranchTipLoading = false;
            railBranchTipFailed = false;
        }
        else if (value is not null || railBranchTipUnsupported)
        {
            railBranchTipUnsupported = false;
        }
    }

    internal void RaiseRailBranchTip()
    {
        if (railTipBranches is not null) SyncRailRows(railTipBranches, RecentRailBranches().ToArray());
        OnPropertyChanged(nameof(IsRailTipBranchesUnsupported));
        OnPropertyChanged(nameof(HasRailTipBranches));
        OnPropertyChanged(nameof(IsRailTipBranchesLoading));
        OnPropertyChanged(nameof(HasRailTipBranchesError));
        OnPropertyChanged(nameof(RailTipBranchesEmptyText));
        OnPropertyChanged(nameof(RailTipBranchesNoticeText));
    }
}
